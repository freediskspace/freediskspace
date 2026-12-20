using System.ComponentModel;
using System.Runtime.InteropServices;
using DiskMap.Core.Native;
using Microsoft.Win32.SafeHandles;

namespace DiskMap.Core;

/// <summary>
/// The safety layer: items are staged here first; nothing leaves disk
/// until the user explicitly confirms, and even then it goes to the
/// Recycle Bin via SHFileOperation(FOF_ALLOWUNDO) — never a direct delete —
/// so any mistake is recoverable exactly like a normal Explorer delete.
///
/// Mirrors the macOS CleanupQueue actor (TASK-038). The queue measures
/// each staged path itself (StorageSharing.ProfileAt, background) so
/// every staging surface gets correct reclaim math — a hard-linked file
/// frees its bytes only when every name of the inode is queued; a staged
/// folder's children staged separately count once.
///
/// Windows honesty rule (see StorageSharing): there is no clone-refcount
/// API, so extent sharing is never treated as reclaimable — only
/// hard-link groups, whose member count the filesystem reports exactly.
/// </summary>
public sealed class CleanupQueue
{
    public sealed class StagedItem
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required string Path { get; init; }
        /// <summary>Size of this file, not the bytes deleting it will free.</summary>
        public required long Size { get; init; }
        public required string Reason { get; init; }
        /// <summary>Caller hint: shares extents with other staged items of the same key (used only when the path couldn't be examined).</summary>
        public string? SharesStorageGroup { get; init; }
        /// <summary>Copies in the duplicate group this item came from.</summary>
        public int GroupCopyCount { get; init; } = 1;
        /// <summary>What the filesystem says this path shares — measured by the queue itself. Null while measuring or on failure.</summary>
        public StorageSharing.Profile? Sharing { get; internal set; }
        /// <summary>True until the background measurement finishes.</summary>
        public bool IsMeasuring { get; internal set; }
        /// <summary>Set when several paths are one thing to the user, such as a Claude session: they move and come back together.</summary>
        public Group? Group { get; init; }
    }

    /// <summary>Several paths that are one entry in the basket (issue #79).</summary>
    /// <param name="Title">The user's own words: on screen only, never saved or logged.</param>
    /// <param name="Name">A neutral name, for History and the saved record.</param>
    /// <param name="Note">What losing it means.</param>
    public sealed record Group(string? Title, string Name, string Note)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    /// <summary>One entry of the basket as the user sees it: a single item, or every part of a group.</summary>
    public sealed record Entry(Group? Group, IReadOnlyList<StagedItem> Items)
    {
        public Guid Id => Group?.Id ?? Items[0].Id;
    }

    /// <summary>Items as the user sees them, in order.</summary>
    public static List<Entry> Entries(IEnumerable<StagedItem> items)
    {
        var entries = new List<Entry>();
        var groups = new Dictionary<Guid, List<StagedItem>>();
        foreach (var item in items)
        {
            if (item.Group is not { } group) { entries.Add(new Entry(null, [item])); continue; }
            if (groups.TryGetValue(group.Id, out var parts)) { parts.Add(item); continue; }
            groups[group.Id] = parts = [item];
            entries.Add(new Entry(group, parts));
        }
        return entries;
    }

    /// <summary>What confirming would free, and why the rest would not.</summary>
    public sealed class ReclaimEstimate
    {
        /// <summary>Bytes freed once the Recycle Bin is emptied — recycling alone frees nothing.</summary>
        public long Bytes { get; init; }
        /// <summary>Hard-linked data that stays in use because some of its names are not queued.</summary>
        public long HeldByUnqueuedCopies { get; init; }
        /// <summary>Blocks shared with something unidentifiable. Not counted.</summary>
        public long SharedUnattributed { get; init; }
        /// <summary>True when the real figure may be higher than <see cref="Bytes"/>.</summary>
        public bool IsLowerBound { get; init; }
        /// <summary>Bytes attributed per item — items inside a queued folder get 0 (the folder carries them).</summary>
        public IReadOnlyDictionary<Guid, long> PerItem { get; init; } =
            new Dictionary<Guid, long>();
        /// <summary>
        /// True while any item is still being measured — the UI must not
        /// offer the destructive action on a provisional figure.
        /// </summary>
        public bool IsCalculating { get; init; }
        public static readonly ReclaimEstimate Empty = new();
    }

    /// <summary>One row of a commit's outcome.</summary>
    public sealed record CommitEntry(
        StagedItem Item,
        Exception? Error,
        /// <summary>True when this item sat inside a folder that was recycled in the same commit, so it went with its folder.</summary>
        bool MovedWithFolder,
        /// <summary>This item's share of <see cref="CommitReport.FreedWhenEmptied"/>.</summary>
        long FreedBytes);

    public sealed record CommitReport(
        IReadOnlyList<CommitEntry> Entries,
        /// <summary>Recomputed over what actually moved, so a partial failure never reports space from an item still on disk.</summary>
        long FreedWhenEmptied,
        bool IsLowerBound);

    private readonly List<StagedItem> _items = [];
    /// <summary>The staged paths, kept beside <see cref="_items"/> so a bulk add checks each one in O(1).</summary>
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly List<TaskCompletionSource> _measurementWaiters = [];

    /// <summary>Fired when a background measurement lands — the staged figures changed.</summary>
    public event EventHandler? Measured;

    // ---- Seeded staging (WIN-013) ----
    // After a scan, staging a folder inside the scan root can measure from
    // the tree instead of re-walking the disk — but only when the journal
    // proves nothing under it changed since the scan's marker.
    private FileTree? _scanTree;
    private string? _scanRoot;
    private UsnJournal.Marker? _scanMarker;
    private HashSet<int>? _scanDenied;
    private readonly object _seedCacheGate = new();
    private bool _scanChangesLoaded;
    private HashSet<long>? _scanChangedFrns;
    private Dictionary<long, List<int>>? _scanHardLinkNames;
    private FileTree? _seedCacheTree;
    private UsnJournal.Marker? _seedCacheMarker;
    // Folder walks for staged items run this many at once — 2 made a big
    // staging wave (Select all on a cache list) verify for minutes.
    private static readonly int WalkSlots = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    private readonly SemaphoreSlim _walkMeasurementSlots = new(WalkSlots, WalkSlots);

    /// <summary>
    /// The scan's context for instant staging measurement. Called by the
    /// model after each scan completes; a walk-backend tree without file
    /// ids or a missing marker simply means every stage walks, like today.
    /// </summary>
    public void SetScanContext(
        FileTree tree, string rootPath, UsnJournal.Marker? marker,
        IReadOnlyCollection<int> deniedDirectoryIds)
    {
        lock (_gate)
        {
            _scanTree = tree;
            _scanRoot = rootPath.TrimEnd('\\', '/');
            _scanMarker = marker;
            _scanDenied = deniedDirectoryIds.Count > 0 ? new HashSet<int>(deniedDirectoryIds) : null;
        }
        lock (_seedCacheGate)
        {
            _seedCacheTree = tree;
            _seedCacheMarker = marker;
            _scanChangesLoaded = false;
            _scanChangedFrns = null;
            _scanHardLinkNames = null;
        }
    }

    /// <summary>Test seam: replaces the journal read (returns its entries since the marker).</summary>
    internal Func<UsnJournal.Marker, IReadOnlyList<UsnJournal.Entry>?>? JournalChangesForTest;

    /// <summary>
    /// Staging measurement straight from the scan tree (TASK-082 port):
    /// the journal confirms nothing under the path changed since the
    /// scan's marker, so the tree's own rows are the measurement. Null
    /// unless every check passes — the caller then walks the real path.
    /// </summary>
    internal StorageSharing.Profile? TrySeededProfile(string path)
    {
        FileTree tree; UsnJournal.Marker marker; HashSet<int>? denied;
        string root;
        lock (_gate)
        {
            if (_scanTree is null || _scanRoot is null || _scanMarker is null) return null;
            tree = _scanTree; marker = _scanMarker.Value;
            denied = _scanDenied; root = _scanRoot;
        }
        string normalized = Path.GetFullPath(path).TrimEnd('\\', '/');
        if (!normalized.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase)) return null;

        // Path → node: descend the tree by name.
        int node = 0;
        foreach (var part in normalized[(root.Length + 1)..].Split('\\'))
        {
            int child = tree.FirstChild[node];
            int found = -1;
            while (child != -1)
            {
                if (tree.NameOf(child).Equals(part, StringComparison.OrdinalIgnoreCase)) { found = child; break; }
                child = tree.NextSibling[child];
            }
            if (found < 0) return null;
            node = found;
        }

        // Change check: every file id under the staged dir must be absent
        // from the journal's delta since the scan's marker. The journal names
        // a file by its 48-bit record number; the walk's ids carry the
        // sequence number above it, so the tree's side is masked the same way.
        var subtreeFrns = new HashSet<long>();
        var stack = new Stack<int>([node]);
        while (stack.TryPop(out int id))
        {
            long frn = tree.FileId[id] & Win32.UsnRecordMask;
            if (frn != 0) subtreeFrns.Add(frn);
            int c = tree.FirstChild[id];
            while (c != -1) { stack.Push(c); c = tree.NextSibling[c]; }
        }
        HashSet<long>? changed = CachedChanges(tree, marker, root);
        if (changed is null) return null;      // can't verify → walk
        if (subtreeFrns.Overlaps(changed)) return null;

        // Build the profile from the tree; hard-linked files still get a
        // real link count (the tree flags the fact but not the number).
        var namesByFrn = CachedHardLinkNames(tree, marker);
        var profile = new StorageSharing.Profile();
        var walk = new Stack<int>([node]);
        while (walk.TryPop(out int id))
        {
            if (tree.IsDirectory[id])
            {
                if (denied is not null && denied.Contains(id)) profile.IsComplete = false;
                int c = tree.FirstChild[id];
                while (c != -1) { walk.Push(c); c = tree.NextSibling[c]; }
                continue;
            }
            long frn = tree.FileId[id];
            if (frn == 0 || (tree.Flags[id] & NodeFlags.HardLink) == 0)
            {
                profile.Add(new StorageSharing.FileFacts(0, frn, false, 1, tree.AllocatedSize[id]));
                continue;
            }
            // Hard-linked: the link count must be real, so ask the file —
            // these are rare, one open each.
            string filePath = tree.PathOf(id, root);
            var facts = StorageSharing.FactsOfPublic(filePath);
            if (facts is null) { profile.IsComplete = false; continue; }
            // NamesStaged = the share of this inode's names inside the
            // staged subtree — names elsewhere stay outside.
            int inside = namesByFrn.TryGetValue(frn, out var sibs)
                ? sibs.Count(s => IsUnder(tree, s, node)) : 1;
            profile.Add(facts.Value with { LinkCount = facts.Value.LinkCount },
                namesStaged: inside);
        }
        return profile;
    }

    private HashSet<long>? CachedChanges(FileTree tree, UsnJournal.Marker marker, string root)
    {
        lock (_seedCacheGate)
        {
            EnsureSeedCache(tree, marker);
            if (_scanChangesLoaded) return _scanChangedFrns;
            var entries = JournalChangesForTest is { } probe
                ? probe(marker)
                : JournalChangesSince(marker, root);
            _scanChangedFrns = entries is null ? null : ChangedFrns(entries);
            _scanChangesLoaded = true;
            return _scanChangedFrns;
        }
    }

    /// <summary>
    /// Every record a change touched, masked to the record number — the parent's
    /// too: a file created inside a staged folder has an id the scan never saw,
    /// so only its parent's id shows the folder changed.
    /// </summary>
    private static HashSet<long> ChangedFrns(IReadOnlyList<UsnJournal.Entry> entries)
    {
        var frns = new HashSet<long>(entries.Count * 2);
        foreach (var e in entries)
        {
            frns.Add(e.Frn & Win32.UsnRecordMask);
            frns.Add(e.ParentFrn & Win32.UsnRecordMask);
        }
        return frns;
    }

    private Dictionary<long, List<int>> CachedHardLinkNames(FileTree tree, UsnJournal.Marker marker)
    {
        lock (_seedCacheGate)
        {
            EnsureSeedCache(tree, marker);
            if (_scanHardLinkNames is not null) return _scanHardLinkNames;
            var names = new Dictionary<long, List<int>>();
            for (int i = 0; i < tree.Count; i++)
            {
                if ((tree.Flags[i] & NodeFlags.HardLink) == 0) continue;
                long frn = tree.FileId[i];
                if (frn == 0) continue;
                (names.TryGetValue(frn, out var list) ? list : names[frn] = []).Add(i);
            }
            return _scanHardLinkNames = names;
        }
    }

    private void EnsureSeedCache(FileTree tree, UsnJournal.Marker marker)
    {
        if (ReferenceEquals(_seedCacheTree, tree) && _seedCacheMarker == marker) return;
        _seedCacheTree = tree;
        _seedCacheMarker = marker;
        _scanChangesLoaded = false;
        _scanChangedFrns = null;
        _scanHardLinkNames = null;
    }

    private static bool IsUnder(FileTree tree, int id, int ancestor)
    {
        for (int p = tree.Parent[id]; p >= 0; p = tree.Parent[p])
            if (p == ancestor) return true;
        return false;
    }

    /// <summary>The journal's entries since <paramref name="marker"/> on <paramref name="path"/>'s volume; null when unreadable.</summary>
    private static List<UsnJournal.Entry>? JournalChangesSince(UsnJournal.Marker marker, string path)
    {
        try
        {
            string? volumeRoot = Path.GetPathRoot(path);
            if (volumeRoot is null || volumeRoot.Length < 3 || volumeRoot[1] != ':') return null;
            if (!Win32.EnableBackupPrivileges()) return null;
            string volumePath = @"\\?\" + char.ToUpperInvariant(volumeRoot[0]) + ":";
            using var volume = MftScanner.OpenVolume(volumePath);
            if (volume.IsInvalid) return null;
            if (UsnJournal.Query(volume) is not { } current
                || current.JournalId != marker.JournalId)
                return null;
            var changes = UsnJournal.ReadAll(volume, marker, CancellationToken.None);
            return changes is null || changes.Wrapped ? null : changes.Entries;
        }
        catch { return null; }
    }

    /// <summary>
    /// Paths that must never be staged, regardless of what a scan or
    /// heuristic suggests. Second, independent safety net on top of
    /// ACL/TrustedInstaller protections failing the delete — belt and
    /// suspenders, since a permission failure is a worse UX than never
    /// offering the item at all. Case-insensitive: Windows paths are.
    /// </summary>
    private static readonly string[] ExcludedPrefixes = BuildExcludedPrefixes();

    private static string[] BuildExcludedPrefixes()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            windows,                                                // C:\Windows (covers WinSxS)
            programFiles,                                           // C:\Program Files
            programFilesX86,                                        // C:\Program Files (x86)
            Path.Combine(programData, "Microsoft"),                 // C:\ProgramData\Microsoft
            Path.Combine(localAppData, "Microsoft", "Windows"),     // per-user OS state
            // WIN-069 audit: user-package execution aliases — reparse-
            // point-heavy, and not under Microsoft\Windows. Never stage.
            Path.Combine(localAppData, "Microsoft", "WindowsApps"),
            // 2026-10-21, maintainer decision D2: Recall's encrypted
            // snapshot store. Removed only through Settings › Privacy &
            // security › Recall & snapshots; staging its files would break
            // Recall rather than free space cleanly.
            Path.Combine(localAppData, "CoreAIPlatform.00"),
            // The bin, restore points, Recovery and the memory files are
            // refused at every drive's root: DriveRootSystemNames.
        ];
    }

    /// <summary>
    /// Never staged at the root of any drive, the item or anything inside it:
    /// the bin itself, restore points and the USN journal, Recovery, and the
    /// memory and dump files (WIN-069: locked at best, corrupting at worst).
    /// </summary>
    private static readonly HashSet<string> DriveRootSystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "Recovery",
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp",
    };

    /// <summary>
    /// What AI apps can't give back: memory notes, settings, sign-ins and live
    /// databases (issue #58, added 2026-12-20, rule 3; Mac: aiAppPlaces). Another
    /// cleaner once erased people's Claude memory folders. Sessions, caches and
    /// downloads are not listed, so each of those can still be staged by itself.
    /// </summary>
    internal static readonly IReadOnlyList<NeverStage.Place> AiAppPlaces = BuildAiAppPlaces();

    private static List<NeverStage.Place> BuildAiAppPlaces()
    {
        var places = new List<NeverStage.Place>();
        void add(string app, string folder, string keeps, params string[] names) =>
            places.AddRange(names.Select(n => new NeverStage.Place($"{folder}/{n}", $"{app}'s {keeps}")));
        add("Claude", "~", "settings and sign-in", ".claude.json");
        add("Claude", "~/.claude", "memory", "projects/*/memory", "agent-memory", "CLAUDE.md");
        add("Claude", "~/.claude", "settings and sign-in", ".claude.json", ".credentials.json", "settings*.json");
        add("Claude", "~/.claude", "running sessions and jobs", "sessions", "jobs", "daemon");
        // The desktop app's data folder. Where newer installs keep it, Claude's own note beside it
        // says to move or delete nothing inside (checked on a PC, 2026-12-20), so all of it stays.
        add("Claude", "%LOCALAPPDATA%", "settings, sign-in and Cowork files", "Claude-Data");
        // Older installs, and the Store package.
        foreach (string data in new[] { "%APPDATA%/Claude", "%LOCALAPPDATA%/Packages/Claude_*/LocalCache/Roaming/Claude" })
        {
            add("Claude", data, "settings and sign-in", "config.json", "claude_desktop_config.json", "Cookies", "Network/Cookies", "Local State", ".audit-key",
                "cli-session-handles.key", "buddy-tokens.json");
            add("Claude", data, "workspaces", "spaces-present");
            add("Claude", data, "files inside its virtual machine", "vm_bundles/*/sessiondata.*");
        }
        add("Codex", "~/.codex", "memory", "memories", "AGENTS.md");
        add("Codex", "~/.codex", "settings and sign-in", "auth.json", "config.toml");
        add("Codex", "~/.codex", "databases", "*.sqlite", "*.sqlite-wal", "*.sqlite-shm", "sqlite");
        foreach (var (app, folder) in new[] { ("Cursor", "%APPDATA%/Cursor"), ("VS Code", "%APPDATA%/Code") })
        {
            add(app, folder, "chats and settings database", "User/globalStorage/state.vscdb", "User/globalStorage/state.vscdb-wal", "User/globalStorage/state.vscdb-shm");
            add(app, folder, "settings", "User/settings.json");
            add(app, folder, "unsaved files", "Backups");
        }
        add("Gemini", "~/.gemini", "memory", "GEMINI.md", "tmp/*/memory");
        add("Gemini", "~/.gemini", "settings and sign-in", "oauth_creds.json", "google_accounts.json", "mcp-oauth-tokens.json", "settings.json",
            "trustedFolders.json", "projects.json");
        add("Antigravity", "~/.gemini", "sign-in", "*oauth-token", "*/*oauth-token", "*/plugin_data/*/token.json");
        add("Copilot", "~/.copilot", "settings and sign-in", "config.json", "settings.json", "mcp-*", "permissions-config.json", "providers.json");
        add("Ollama", "~/.ollama", "sign-in key", "id_ed25519");
        add("Hugging Face", "~/.cache/huggingface", "sign-in", "token");
        return places;
    }

    /// <summary>
    /// The real known folders themselves, wherever they were moved (D:\Documents):
    /// never staged as a whole, while what is inside them still can be.
    /// </summary>
    private static readonly HashSet<string> KnownFolders = BuildKnownFolders();

    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static HashSet<string> BuildKnownFolders()
    {
        string?[] folders =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.Favorites),
            OperatingSystem.IsWindows() ? Win32.DownloadsFolder() : null,
        ];
        return folders.Where(f => !string.IsNullOrEmpty(f)).Select(f => NormalizePath(f!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when <paramref name="path"/>, as spelled, is never stageable —
    /// the test <see cref="Stage"/> applies first, before
    /// <see cref="LandsInExcludedPlace"/> checks where the item really is.
    /// Catalogs use this to demote hits to "keep" — and skip them entirely —
    /// instead of offering a location the queue would refuse anyway.
    /// </summary>
    public static bool IsExcludedPath(string path) => IsExcludedPath(path, KnownFolders);

    /// <param name="knownFolders">The folders refused as a whole — a seam for testing a moved Documents.</param>
    internal static bool IsExcludedPath(string path, IReadOnlySet<string> knownFolders)
    {
        if (ComparablePath(path) is not { } normalized) return true;
        foreach (var prefix in ExcludedPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (normalized.Length == prefix.Length || normalized[prefix.Length] is '\\' or '/'))
            {
                return true;
            }
        }
        // Exact folders only: the drive root and the known folders themselves
        // are never staged — what is inside them still can be.
        if (IsDriveRoot(normalized) || knownFolders.Contains(normalized)
            || DriveRootSystemNames.Contains(FirstNameUnderRoot(normalized))
            || NeverStage.Keeps(normalized, AiAppPlaces, AiHome.Protected) is not null)
            return true;
        // Whatever the classifier calls Windows-managed or secret, as a folder
        // or as a file: .ssh, .gnupg, .aws, .azure, boot, $WinREAgent, and the
        // profile's own folders (a "Select all" on Biggest Folders once offered
        // all of AppData).
        return StorageClassifier.Classify(normalized, isDirectory: true).Advice == CleanupAdvice.Never
            || StorageClassifier.Classify(normalized, isDirectory: false).Advice == CleanupAdvice.Never;
    }

    /// <summary>
    /// <see cref="NormalizePath"/> with the other spellings of a local path
    /// folded onto it, so none slips past the never-stage list: \\?\ and \\.\
    /// dropped, and an admin share read as what it exposes (\\host\C$\x → C:\x,
    /// \\host\ADMIN$\x → the Windows folder). Null for any other device path.
    /// </summary>
    private static string? ComparablePath(string path)
    {
        string p = path.Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\") || p.StartsWith(@"\\.\"))
        {
            p = p[4..];
            if (p is not [_, ':', ..]) return null;   // a volume GUID, GLOBALROOT, a device
        }
        if (p.StartsWith(@"\\"))
        {
            var parts = p[2..].Split('\\', 3);   // host, share, rest
            string rest = parts.Length == 3 ? parts[2] : "";
            if (parts.Length >= 2 && parts[1] is [var letter, '$'] && char.IsAsciiLetter(letter))
                p = letter + @":\" + rest;
            else if (parts.Length >= 2 && parts[1].Equals("ADMIN$", StringComparison.OrdinalIgnoreCase))
                p = Path.Combine(WindowsFolder, rest);
        }
        return NormalizePath(p);
    }

    /// <summary>The first name below the root: D:\$RECYCLE.BIN\x → $RECYCLE.BIN; empty at the root.</summary>
    private static string FirstNameUnderRoot(string normalized)
    {
        var rest = normalized.AsSpan(Path.GetPathRoot(normalized)?.Length ?? 0).TrimStart('\\');
        int separator = rest.IndexOf('\\');
        return (separator < 0 ? rest : rest[..separator]).ToString();
    }

    private static bool IsDriveRoot(string normalized) =>
        Path.GetPathRoot(normalized) is { } root && root.Equals(normalized, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="path"/> really lives somewhere other than its
    /// spelling says, and that place is on the never-stage list: a junction or
    /// mount point above it, or a subst drive. (8.3 names never get this far:
    /// GetFullPath expands them.) The item itself isn't followed — a staged
    /// link goes as the link.
    /// </summary>
    internal static bool LandsInExcludedPlace(string path)
    {
        // shortcut: network paths skip this — the server resolves its own links, and a
        // user-level program can't map drives into the elevated session; revisit if the
        // app ever maps drives itself.
        if (path.StartsWith(@"\\") || Path.GetPathRoot(path) is not { Length: > 0 } root
            || new DriveInfo(root).DriveType == DriveType.Network)
            return false;
        // Fails open when it can't be opened (gone): its spelling was checked already.
        if (Win32.FinalPath(path) is not { } real) return false;
        return !string.Equals(ComparablePath(real), ComparablePath(path), StringComparison.OrdinalIgnoreCase)
            && IsExcludedPath(real);
    }

    /// <summary>
    /// Why this item would be refused, as a sentence for the user, or null when it
    /// can be added: the never-stage list, then whether an AI app is using it or
    /// another chat needs it (issues #58, #65 and #81).
    /// </summary>
    public static string? Refusal(string path) => Refusal(path, AiHome.Current);

    internal static string? Refusal(string path, AiHome home)
    {
        string normalized = NormalizePath(path);
        if (IsExcludedPath(normalized) || LandsInExcludedPlace(normalized))
        {
            string? keeps = NeverStage.Keeps(normalized, AiAppPlaces, AiHome.Protected)
                ?? NeverStage.Keeps(RealPath.Join(RealPath.OfItem(normalized)), AiAppPlaces, AiHome.Protected);
            return keeps is null ? Protected : $"Holds {keeps}. freedisk.space won't move it.";
        }
        return InUse(normalized, home);
    }

    private const string Protected = "Windows or an app needs this. freedisk.space won't move it.";

    /// <summary>An AI app has it open, or another Codex chat needs it.</summary>
    internal static string? InUse(string path, AiHome home)
    {
        var real = RealPath.OfItem(path);   // asked of the disk once for all three
        return ClaudeSessions.Refusal(path, home, real) ?? RunningAiApps.Refusal(path, home, real: real) ?? CodexSessions.Refusal(path, home, real);
    }

    /// <summary>Whose profile the AI-app checks look in. Tests use a made-up one.</summary>
    private readonly AiHome? _home;
    private AiHome Home => _home ?? AiHome.Current;

    public CleanupQueue() { }

    internal CleanupQueue(AiHome home) => _home = home;

    /// <summary>
    /// Full path without a trailing separator — except on a root, which keeps
    /// it. A bare "C:" is a trimmed drive root to every caller here; left
    /// alone, GetFullPath would read it as the working folder on C:.
    /// </summary>
    public static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            path is [_, ':'] ? path + Path.DirectorySeparatorChar : path));

    /// <summary>
    /// True when <paramref name="path"/> belongs to an installed app —
    /// the Windows counterpart of the macOS "inside a .app bundle" guard:
    /// a node_modules inside an installed app's folder is part of that
    /// app, not a developer artifact, and removing it breaks the app.
    /// </summary>
    public static bool IsInsideInstalledApp(string path)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string normalized = Path.GetFullPath(path).TrimEnd('\\');
        foreach (var prefix in new[] { programFiles, programFilesX86 })
        {
            if (prefix.Length > 0
                && normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (normalized.Length == prefix.Length || normalized[prefix.Length] == '\\'))
            {
                return true;
            }
        }
        // Packaged apps (MSIX / Store) live in WindowsApps.
        return normalized.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Stages a path. Returns immediately; the real measurement runs on a
    /// background thread and lands on the item's <see cref="StagedItem.Sharing"/>
    /// (IsMeasuring flips false, <see cref="Measured"/> fires).
    /// </summary>
    public bool Stage(
        string path,
        long size,
        string reason,
        string? sharesStorageGroup = null,
        int groupCopyCount = 1)
    {
        if (Addable(path) is not { } normalized || InUse(normalized, Home) is not null) return false;
        lock (_gate)
        {
            if (!_paths.Add(normalized)) return false;   // already staged
            Add(new StagedItem
            {
                Path = normalized, Size = size, Reason = reason,
                SharesStorageGroup = sharesStorageGroup,
                GroupCopyCount = Math.Max(groupCopyCount, 1),
                IsMeasuring = true,
            });
        }
        return true;
    }

    /// <summary>The path as it would be moved; null when it can never be staged.</summary>
    private static string? Addable(string path)
    {
        // Only a path that already names exactly one item. \\?\ and \\.\ skip
        // Windows' name rules, and a path normalizing changes would act on a
        // different item than the one shown: "cache." and "cache " both mean
        // "cache", so a decoy planted beside a real folder would move the real one.
        string input = path.Replace('/', '\\');
        if (input.StartsWith(@"\\?\") || input.StartsWith(@"\\.\")) return null;
        string normalized = NormalizePath(path);
        if (!normalized.Equals(Path.TrimEndingDirectorySeparator(input), StringComparison.Ordinal)) return null;
        return IsExcludedPath(normalized) || LandsInExcludedPlace(normalized) ? null : normalized;
    }

    /// <summary>
    /// Adds every path of <paramref name="group"/> or none (issue #79). Null when added; otherwise why
    /// not, as a sentence for the user. A path that no longer exists is left out, and one that was
    /// already in the basket by itself, or sits inside one of these, joins the group.
    /// </summary>
    public string? StageGroup(Group group, IReadOnlyList<(string Path, long Size)> paths, string reason)
    {
        lock (_gate) if (_items.Any(i => i.Group?.Name == group.Name)) return "Already in the basket";
        var parts = new List<StagedItem>();
        foreach (var (path, size) in paths)
        {
            if (!Path.Exists(path)) continue;
            if (Addable(path) is not { } normalized) return Refusal(path, Home) ?? Protected;
            if (InUse(normalized, Home) is { } refused) return refused;
            parts.Add(new StagedItem { Path = normalized, Size = size, Reason = reason, IsMeasuring = true, Group = group });
        }
        if (parts.Count == 0) return Gone;
        lock (_gate)
        {
            var joining = parts.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            RemoveItems(i => i.Group is null && (joining.Contains(i.Path) || joining.Any(p => i.Path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase))));
            foreach (var part in parts)
            {
                _paths.Add(part.Path);
                Add(part);
            }
        }
        return null;
    }

    private const string Gone = "It’s no longer there — it was moved or deleted since the scan.";

    /// <summary>Puts the item in the list and starts measuring it; call under <see cref="_gate"/>, its path already in <see cref="_paths"/>.</summary>
    private void Add(StagedItem item)
    {
        _items.Add(item);
        string normalized = item.Path;
        // Measure off the gate and off the UI thread: a huge folder takes
        // seconds, so staging returns at once and the figure fills in.
        var id = item.Id;
        _ = Task.Run(async () =>
        {
            // WIN-013: a folder inside the last scan measures instantly
            // when the journal proves its subtree is unchanged. Only two
            // fallback walks run at once so a batch does not thrash the disk.
            var sharing = TrySeededProfile(normalized);
            if (sharing is null)
            {
                await _walkMeasurementSlots.WaitAsync().ConfigureAwait(false);
                try { sharing = StorageSharing.ProfileAt(normalized); }
                finally { _walkMeasurementSlots.Release(); }
            }
            lock (_gate)
            {
                var idx = _items.FindIndex(i => i.Id == id);
                if (idx < 0) return;
                _items[idx].Sharing = sharing;
                _items[idx].IsMeasuring = false;
                ResumeWaitersIfSettled();
            }
            Measured?.Invoke(this, EventArgs.Empty);
        });
    }

    private void ResumeWaitersIfSettled()
    {
        if (_items.Any(i => i.IsMeasuring)) return;
        lock (_seedCacheGate)
        {
            // One staging wave shares the expensive journal delta. The next
            // wave reads it again so changes made meanwhile cannot be missed.
            _scanChangesLoaded = false;
            _scanChangedFrns = null;
        }
        var waiters = _measurementWaiters.ToArray();
        _measurementWaiters.Clear();
        foreach (var w in waiters) w.TrySetResult();
    }

    /// <summary>Suspends until every staged item has been measured.</summary>
    public Task WaitForMeasurements()
    {
        lock (_gate)
        {
            if (!_items.Any(i => i.IsMeasuring)) return Task.CompletedTask;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _measurementWaiters.Add(tcs);
            return tcs.Task;
        }
    }

    /// <summary>Takes an item out. Taking out one part takes out its whole group.</summary>
    public void Unstage(Guid id)
    {
        lock (_gate)
        {
            var group = _items.Find(i => i.Id == id)?.Group;
            RemoveItems(i => i.Id == id || (group is not null && i.Group?.Id == group.Id));
            ResumeWaitersIfSettled();
        }
    }

    /// <summary>Removes matching items and their paths; call under <see cref="_gate"/>.</summary>
    private void RemoveItems(Predicate<StagedItem> match)
    {
        foreach (var item in _items)
            if (match(item)) _paths.Remove(item.Path);
        _items.RemoveAll(match);
    }

    public IReadOnlyList<StagedItem> AllItems()
    {
        lock (_gate) return _items.ToArray();
    }

    public (int Measured, int Total) MeasurementProgress()
    {
        lock (_gate) return (_items.Count(item => !item.IsMeasuring), _items.Count);
    }

    /// <summary>Bytes a confirm would free once the bin is emptied.</summary>
    public long TotalSize() => Estimate().Bytes;

    /// <summary>What a commit would free — see <see cref="Estimate(IReadOnlyList{StagedItem})"/>.</summary>
    public ReclaimEstimate Estimate()
    {
        lock (_gate) return Estimate(_items);
    }

    /// <summary>
    /// Reclaim math across a set of staged items (TASK-038 port):
    /// - An item inside another queued item's folder is skipped: the
    ///   folder's profile already contains it.
    /// - Ordinary data counts in full.
    /// - A hard-linked inode counts once, and only when every one of its
    ///   names is queued — <c>nNumberOfLinks</c> is authoritative.
    /// - Items that could not be examined fall back to the caller's size
    ///   plus the caller's shared-storage hint (the pre-TASK-038 rule).
    /// </summary>
    internal static ReclaimEstimate Estimate(IReadOnlyList<StagedItem> items)
    {
        var perItem = new Dictionary<Guid, long>();
        long heldByUnqueued = 0, sharedUnattributed = 0;
        bool isLowerBound = false, isCalculating = false;
        var ordered = items.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var covered = CoveredItemIds(ordered);

        var hardLinks = new Dictionary<StorageSharing.InodeKey,
            (long Bytes, uint LinkCount, int NamesStaged, Guid Owner)>();
        var hinted = new Dictionary<string, (int Staged, int CopyCount, long FileSize, Guid Owner)>();

        foreach (var item in ordered)
        {
            perItem[item.Id] = 0;
            if (covered.Contains(item.Id)) continue;

            if (item.IsMeasuring)
            {
                // Provisional until measured: the caller's size, flagged.
                isCalculating = true;
                perItem[item.Id] += item.Size;
                continue;
            }
            if (item.Sharing is not { } profile)
            {
                isLowerBound = true;
                if (item.SharesStorageGroup is { } key)
                {
                    hinted.TryGetValue(key, out var entry);
                    entry.Staged++;
                    entry.CopyCount = Math.Max(entry.CopyCount, item.GroupCopyCount);
                    entry.FileSize = item.Size;
                    if (entry.Staged == 1) entry.Owner = item.Id;
                    hinted[key] = entry;
                }
                else
                {
                    perItem[item.Id] += item.Size;
                }
                continue;
            }

            perItem[item.Id] += profile.OwnedBytes;
            sharedUnattributed += profile.SharedUnattributedBytes;
            if (profile.SharedUnattributedBytes > 0 || !profile.IsComplete)
                isLowerBound = true;
            foreach (var (key, share) in profile.HardLinks)
            {
                if (hardLinks.TryGetValue(key, out var existing))
                    hardLinks[key] = (existing.Bytes, existing.LinkCount,
                        existing.NamesStaged + share.NamesStaged, existing.Owner);
                else
                    hardLinks[key] = (share.Bytes, share.LinkCount, share.NamesStaged, item.Id);
            }
        }

        foreach (var (_, entry) in hardLinks)
        {
            if (entry.NamesStaged >= entry.LinkCount) perItem[entry.Owner] += entry.Bytes;
            else heldByUnqueued += entry.Bytes;
        }
        foreach (var (_, entry) in hinted)
        {
            if (entry.CopyCount > 0 && entry.Staged >= entry.CopyCount) perItem[entry.Owner] += entry.FileSize;
            else heldByUnqueued += entry.FileSize;
        }

        return new ReclaimEstimate
        {
            Bytes = perItem.Values.Sum(),
            HeldByUnqueuedCopies = heldByUnqueued,
            SharedUnattributed = sharedUnattributed,
            IsLowerBound = isLowerBound,
            PerItem = perItem,
            IsCalculating = isCalculating,
        };
    }

    /// <summary>
    /// Items whose path lies inside another queued item's folder. Each item
    /// walks its own parent folders against a set of every queued path, so a
    /// basket of thousands costs items × depth, not items².
    /// </summary>
    public static HashSet<Guid> CoveredItemIds(IReadOnlyList<StagedItem> items)
    {
        var paths = new HashSet<string>(items.Select(i => i.Path.TrimEnd('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var covered = new HashSet<Guid>();
        foreach (var item in items)
        {
            for (string? dir = Path.GetDirectoryName(item.Path.TrimEnd('\\', '/')); !string.IsNullOrEmpty(dir);
                 dir = Path.GetDirectoryName(dir))
            {
                if (paths.Contains(dir.TrimEnd('\\', '/')))
                {
                    covered.Add(item.Id);
                    break;
                }
            }
        }
        return covered;
    }

    /// <summary>
    /// Executes the staged cleanup: moves every item to the Recycle Bin.
    /// Folders go first; an item inside a folder that moved successfully
    /// went with it, so it is reported as moved-with-folder rather than
    /// retried and failed. The report carries the freed figure recomputed
    /// over what actually moved, so a partial failure never claims bytes
    /// still on disk. Items that failed stay staged for retry.
    /// </summary>
    /// <summary>Where a commit is: verifying sizes, then moving items.</summary>
    public sealed record CommitProgress(string Phase, int Done, int Total);

    /// <param name="only">The items the user confirmed; null means everything in the basket.</param>
    public CommitReport Commit(IProgress<CommitProgress>? progress = null, IReadOnlySet<Guid>? only = null) => Commit(progress, only, null);

    /// <summary>What a commit does to the disk: a seam so a group's all-or-nothing can be tested without the real bin.</summary>
    internal sealed record Mover(
        /// <summary>Moves one path to the Recycle Bin; the reason when it couldn't.</summary>
        Func<string, Exception?> Recycle,
        /// <summary>Where these paths landed in the bin.</summary>
        Func<IReadOnlyList<string>, DateTime, Dictionary<string, RecycleBinStore.Entry>> Find,
        /// <summary>Puts them back where they were.</summary>
        Func<CleanupRecord, PutBackReport> PutBack);

    private static readonly Mover RealMover = new(Shell32.RecycleItem, (paths, since) => RecycleBinStore.ResolveAll(paths, since), PutBack.Run);

    internal CommitReport Commit(IProgress<CommitProgress>? progress, IReadOnlySet<Guid>? only, Mover? groupMover)
    {
        var mover = groupMover ?? RealMover;
        // The receipt must be computed from real measurements, and a moved
        // item can no longer be measured — so finish measuring first,
        // reporting how far along that is.
        var measured = WaitForMeasurements();
        var reported = (Measured: -1, Total: -1);
        while (!measured.Wait(150))
        {
            // Each report redraws the basket on the UI thread: only when it moved.
            var now = MeasurementProgress();
            if (now == reported) continue;
            reported = now;
            progress?.Report(new CommitProgress("Verifying sizes", now.Measured, now.Total));
        }
        StagedItem[] snapshot;
        lock (_gate) snapshot = _items.Where(i => only?.Contains(i.Id) ?? true).ToArray();

        // Folders first, in rounds: each round recycles every item with no
        // still-pending staged ancestor together — parallel shell
        // operations, folders apart, files batched (see RecycleItemsParallel).
        // Items under a folder that moved went with it; items under a
        // folder that failed become top-level in the next round.
        string Key(string p) => p.TrimEnd('\\', '/');
        // A group's parts move together, after everything else: MoveGroup below.
        var pending = snapshot.Where(i => i.Group is null).ToDictionary(i => Key(i.Path), StringComparer.OrdinalIgnoreCase);
        int movedCount = 0;
        progress?.Report(new CommitProgress("Moving to the Recycle Bin", 0, snapshot.Length));
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outcomes = new List<(StagedItem Item, Exception? Error, bool WithFolder)>();
        // Where each moved item landed in the bin: Put Back's record.
        var date = DateTimeOffset.Now;
        var bin = new Dictionary<string, RecycleBinStore.Entry>(StringComparer.OrdinalIgnoreCase);
        bool UnderAny(string path, ICollection<string> set)
        {
            for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                if (set.Contains(Key(dir))) return true;
            return false;
        }
        while (pending.Count > 0)
        {
            foreach (var key in pending.Keys.Where(k => UnderAny(k, moved)).ToList())
            {
                outcomes.Add((pending[key], null, true));
                pending.Remove(key);
            }
            var top = pending.Keys.Where(k => !UnderAny(k, pending.Keys)).ToList();
            if (top.Count == 0) break;
            // Clock slack: $I creation times are what ResolveAll filters on.
            var roundStartedUtc = DateTime.UtcNow.AddSeconds(-5);
            // Checked again right before the move: a folder above an item may
            // have been swapped for a junction into a protected place since it
            // was staged.
            // Or protected files appeared in it, or a session was opened since (issue #65).
            var nowProtected = top.Where(LandsInExcludedPlace).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nowRefused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in top.Where(k => !nowProtected.Contains(k)))
                if (RefusalNow(key) is { } reason) nowRefused[key] = reason;
            // Only paths that exist go in the batch — "gone afterwards" is
            // how batch success is read, so a vanished path must not count.
            var batch = top.Where(k => !nowProtected.Contains(k) && !nowRefused.ContainsKey(k) && (File.Exists(k) || Directory.Exists(k))).ToList();
            var refused = Shell32.RecycleItemsParallel(batch, n =>
                progress?.Report(new CommitProgress("Moving to the Recycle Bin",
                    Interlocked.Add(ref movedCount, n), snapshot.Length)));
            var inBatch = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in top)
            {
                var item = pending[key];
                pending.Remove(key);
                Exception? error = null;
                bool gone = inBatch.Contains(key) && !File.Exists(key) && !Directory.Exists(key);
                if (nowProtected.Contains(key))
                    error = new IOException($"It now leads into a protected location — nothing was moved: {item.Path}");
                else if (nowRefused.TryGetValue(key, out var reason))
                    error = new CleanupRefusedException(reason);
                else if (!inBatch.Contains(key))
                    error = new FileNotFoundException($"It's no longer there — nothing was moved: {item.Path}", item.Path);
                else if (refused.Contains(key))
                    error = new RecycleRefusedException(item.Path);   // the bin wouldn't take it — untouched
                else if (!gone)
                    error = Shell32.RecycleItem(item.Path);  // real per-item error, or a retry that works
                if (error is null) moved.Add(key);
                outcomes.Add((item, error, false));
            }
            // Put Back's record after every round, so a forced quit mid-move
            // still leaves what already moved restorable.
            var movedNow = top.Where(moved.Contains).ToList();
            if (movedNow.Count == 0) continue;
            try
            {
                foreach (var (path, entry) in RecycleBinStore.ResolveAll(movedNow, roundStartedUtc)) bin[path] = entry;
                RecordOf(Report(outcomes), bin, date).Save();
            }
            catch { /* a failed receipt write never fails the commit */ }
        }

        // All parts of a group or none: when one can't move, the ones that did go back.
        foreach (var group in snapshot.Where(i => i.Group is not null).GroupBy(i => i.Group!.Id))
        {
            var parts = group.ToList();
            var waiting = parts.Where(p => !UnderAny(p.Path, moved) && Path.Exists(p.Path)).ToList();
            var startedUtc = DateTime.UtcNow.AddSeconds(-5);
            var done = new List<StagedItem>();
            (StagedItem Item, Exception Error)? failure = null;
            if (waiting.Count == 0 && !parts.Any(p => UnderAny(p.Path, moved))) failure = (parts[0], new CleanupRefusedException(Gone));
            // Every part is checked before the first one moves.
            foreach (var part in waiting)
                if (failure is null && RefusalNow(part.Path) is { } reason) failure = (part, new CleanupRefusedException(reason));
            foreach (var part in failure is null ? waiting : [])
            {
                // Too big for the bin counts as a failure like any other: a session
                // can't be recreated, so it is never deleted permanently instead.
                if (mover.Recycle(part.Path) is { } error) { failure = (part, error); break; }
                done.Add(part);
                // Saved after every part, so a forced quit can't lose the way back.
                try
                {
                    foreach (var (path, entry) in mover.Find([part.Path], startedUtc)) bin[path] = entry;
                    RecordOf(Report([.. outcomes, .. done.Select(d => (d, (Exception?)null, false))]), bin, date).Save();
                }
                catch { /* a failed receipt write never fails the commit */ }
            }
            progress?.Report(new CommitProgress("Moving to the Recycle Bin", Interlocked.Add(ref movedCount, parts.Count), snapshot.Length));
            if (failure is not { } failed)
            {
                foreach (var part in parts)
                {
                    bool itself = done.Contains(part);
                    if (itself) moved.Add(Key(part.Path));
                    // Gone already, or it went with its folder: nothing left to do.
                    outcomes.Add((part, null, !itself));
                }
                continue;
            }
            var stuck = new HashSet<StagedItem>();
            if (done.Count > 0)
            {
                var back = new CleanupRecord(date, done.AsEnumerable().Reverse().Where(d => bin.ContainsKey(RecycleBinStore.Normalize(d.Path)))
                    .Select(d => new CleanupRecord.Item(d.Path, bin[RecycleBinStore.Normalize(d.Path)].DataPath, d.Size)).ToList());
                var returned = mover.PutBack(back).Restored.Select(i => i.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                stuck = done.Where(d => !returned.Contains(d.Path)).ToHashSet();
                foreach (var part in done.Except(stuck)) bin.Remove(RecycleBinStore.Normalize(part.Path));
            }
            string why = failed.Error is CleanupRefusedException ? failed.Error.Message
                : $"“{Path.GetFileName(failed.Item.Path)}” couldn’t be moved, so {(stuck.Count == 0 ? "nothing was" : "only part of it was")}. {failed.Error.Message}";
            foreach (var part in parts)
            {
                if (stuck.Contains(part)) moved.Add(Key(part.Path));
                outcomes.Add((part, stuck.Contains(part) ? null : new CleanupRefusedException(why), false));
            }
            if (done.Count > 0) try { RecordOf(Report(outcomes), bin, date).Save(); } catch { /* as above */ }
        }

        var report = Report(outcomes);
        lock (_gate)
        {
            // Only snapshot items that moved leave the basket: one staged
            // while this ran was never offered to the bin.
            var movedIds = outcomes.Where(o => o.Error is null).Select(o => o.Item.Id).ToHashSet();
            RemoveItems(i => movedIds.Contains(i.Id));
        }
        // A commit that moved nothing keeps the previous cleanup's Put Back record.
        if (report.Entries.Any(e => e.Error is null))
        {
            try
            {
                var record = RecordOf(report, bin, date);
                record.Save();
                CleanupHistory.RecordCommit(record);   // once per commit
            }
            catch { /* a failed receipt write never fails the commit */ }
        }
        return report;
    }

    /// <summary>What is against moving this right now; only AI apps' places can change after staging.</summary>
    private string? RefusalNow(string path)
    {
        string? keeps = NeverStage.Keeps(path, AiAppPlaces, AiHome.Protected);
        return keeps is null ? InUse(path, Home) : $"Holds {keeps}. freedisk.space won't move it.";
    }

    /// <summary>
    /// The report over what actually moved — the freed figure recomputed so a
    /// partial failure never claims bytes still on disk.
    /// </summary>
    private static CommitReport Report(List<(StagedItem Item, Exception? Error, bool WithFolder)> outcomes)
    {
        var freed = Estimate(outcomes.Where(o => o.Error is null).Select(o => o.Item).ToList());
        return new CommitReport(
            outcomes.Select(o => new CommitEntry(o.Item, o.Error, o.WithFolder,
                o.Error is null ? freed.PerItem.GetValueOrDefault(o.Item.Id) : 0)).ToList(),
            freed.Bytes, freed.IsLowerBound);
    }

    /// <summary>
    /// True when <paramref name="path"/> is regenerable developer output —
    /// dependencies (node_modules, virtualenvs, build output), package
    /// caches or temp caches the classifier calls Fine — the only things
    /// <see cref="DeletePermanently"/> will touch. Never anything excluded,
    /// anything marked Review (a design backup, Revit's collaboration cache or
    /// a waveform dump may be someone's only copy), anything reached through a
    /// link or cloud placeholder, or a venv folder without a pyvenv.cfg.
    /// </summary>
    public static bool IsRegenerable(string path)
    {
        if (IsExcludedPath(path) || LandsInExcludedPlace(path)) return false;
        // Nothing can recreate a conversation.
        if (ClaudeSessions.Holds(path, AiHome.Current) || CodexSessions.Holds(path, AiHome.Current)) return false;
        var verdict = StorageClassifier.Classify(path, Directory.Exists(path));
        var c = verdict.Class;
        return verdict.Advice == CleanupAdvice.Fine
            && (c == StorageClassifier.Dependencies || c == StorageClassifier.PackageCaches || c == StorageClassifier.Caches)
            && !ReachedThroughLink(path)
            && VenvFoldersAreVirtualenvs(path);
    }

    /// <summary>
    /// True when <paramref name="path"/> or any existing folder above it is a
    /// link (junction, symlink, mount point) or a cloud placeholder: deleting
    /// there could reach outside what was shown. Unreadable counts too.
    /// </summary>
    private static bool ReachedThroughLink(string path)
    {
        const FileAttributes linkLike = FileAttributes.ReparsePoint | FileAttributes.Offline
            | (FileAttributes)Win32.FILE_ATTRIBUTE_RECALL_ON_OPEN | (FileAttributes)Win32.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;
        for (string? p = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            try { if ((File.GetAttributes(p) & linkLike) != 0) return true; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }   // not there: nothing to follow
            catch { return true; }
        }
        return false;
    }

    /// <summary>A folder named venv or .venv is a virtualenv only with its pyvenv.cfg — otherwise it's someone's folder.</summary>
    private static bool VenvFoldersAreVirtualenvs(string path)
    {
        for (string? p = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            string name = Path.GetFileName(p);
            if ((name.Equals("venv", StringComparison.OrdinalIgnoreCase) || name.Equals(".venv", StringComparison.OrdinalIgnoreCase))
                && !File.Exists(Path.Combine(p, "pyvenv.cfg")))
                return false;
        }
        return true;
    }

    /// <summary>
    /// THE ONE EXCEPTION TO "NEVER DELETE DIRECTLY" (AGENTS.md rule #1, chosen
    /// by the maintainer): permanently deletes staged items the Recycle Bin
    /// refused as too big — only after the user confirms them in one dialog,
    /// and only when <see cref="IsRegenerable"/> (node_modules, build output,
    /// package caches: things the tools recreate). Anything else is refused
    /// here and stays staged. Read-only attributes are cleared first (npm
    /// and git leave them); long paths go through \\?\.
    /// </summary>
    public CommitReport DeletePermanently(IReadOnlyCollection<Guid> ids, IProgress<CommitProgress>? progress = null)
    {
        StagedItem[] chosen;
        lock (_gate) chosen = _items.Where(i => ids.Contains(i.Id)).ToArray();
        var outcomes = new List<(StagedItem Item, Exception? Error, bool WithFolder)>();
        int done = 0;
        foreach (var item in chosen)
        {
            progress?.Report(new CommitProgress("Deleting permanently", done, chosen.Length));
            Exception? error = null;
            if (item.Group is not null || InUse(item.Path, Home) is not null)
            {
                error = new IOException($"A session, or in use by an AI app — never deleted permanently: {item.Path}");
            }
            else if (!IsRegenerable(item.Path))
            {
                error = new IOException($"Not regenerable — only node_modules, build output and caches, never through a link, can be deleted permanently: {item.Path}");
            }
            else
            {
                try { DeleteTree(item.Path); }
                catch (Exception ex) { error = ex; }
            }
            outcomes.Add((item, error, false));
            done++;
        }
        progress?.Report(new CommitProgress("Deleting permanently", done, chosen.Length));
        var report = Report(outcomes);
        var deleted = outcomes.Where(o => o.Error is null).Select(o => o.Item.Id).ToHashSet();
        CleanupHistory.RecordPermanentDelete(deleted.Count, report.FreedWhenEmptied);
        lock (_gate) RemoveItems(i => deleted.Contains(i.Id));
        return report;
    }

    /// <summary>
    /// Deletes <paramref name="path"/> for <see cref="DeletePermanently"/> without
    /// ever reaching outside it. A link (junction, symlink, mount point) goes as
    /// the link alone, at the root or inside: its target is never listed. Each
    /// folder is pinned while it is emptied (<see cref="PinFolder"/>), and NTFS
    /// refuses to rename any folder above an open one, so nothing on the way
    /// down can be swapped for a junction mid-delete; the root's parent is
    /// pinned too, for the root's own removal. Files lose read-only first (npm
    /// and git set it); folders go bottom-up.
    /// </summary>
    internal static void DeleteTree(string path)
    {
        string full = Win32.ExtendedPath(Path.GetFullPath(path));
        string? parent = Path.GetDirectoryName(full);
        if (parent is null || !Path.Exists(full)) return;   // a drive root never gets here; gone is done
        using var parentPin = PinFolder(parent);
        // Pinned, nothing above can change any more, so this can't go stale.
        if (ReachedThroughLink(parent)) throw new IOException($"Reached through a link — nothing was deleted: {path}");
        var attributes = File.GetAttributes(full);   // the entry itself, never a link's target
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(full, recursive: false);   // the link only
            else File.Delete(full);
            return;
        }
        if ((attributes & FileAttributes.Directory) == 0)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, attributes & ~FileAttributes.ReadOnly);
            File.Delete(full);
            return;
        }

        var open = new Stack<(string Dir, SafeFileHandle Pin, IEnumerator<FileSystemInfo> Entries)>();
        try
        {
            open.Push(OpenPinned(full));
            while (open.TryPeek(out var folder))
            {
                if (!folder.Entries.MoveNext())
                {
                    open.Pop();
                    folder.Entries.Dispose();
                    folder.Pin.Dispose();
                    Directory.Delete(folder.Dir, recursive: false);   // empty now; its parent is still pinned
                    continue;
                }
                var entry = folder.Entries.Current;
                var a = entry.Attributes;
                bool isLink = (a & FileAttributes.ReparsePoint) != 0, isDir = (a & FileAttributes.Directory) != 0;
                if (isDir && !isLink)
                {
                    open.Push(OpenPinned(entry.FullName));
                    continue;
                }
                if ((a & FileAttributes.ReadOnly) != 0 && !isLink) entry.Attributes = a & ~FileAttributes.ReadOnly;
                if (isDir) Directory.Delete(entry.FullName, recursive: false);   // the link only
                else File.Delete(entry.FullName);
            }
        }
        finally
        {
            foreach (var folder in open)
            {
                folder.Entries.Dispose();
                folder.Pin.Dispose();
            }
        }
    }

    private static (string, SafeFileHandle, IEnumerator<FileSystemInfo>) OpenPinned(string dir)
    {
        var pin = PinFolder(dir);
        try
        {
            return (dir, pin, new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions
                { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false }).GetEnumerator());
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Holds <paramref name="dir"/> open as itself, never through a link, and
    /// without FILE_SHARE_DELETE, so nobody can rename or replace it while the
    /// handle lives (and NTFS refuses to rename any folder above an open one).
    /// Re-checked here, just before listing: throws unless it is still a plain folder.
    /// </summary>
    internal static SafeFileHandle PinFolder(string dir)
    {
        // FILE_LIST_DIRECTORY, not attributes alone: a share mode only binds an open that asks for data access.
        var pin = Win32.CreateFileW(dir, Win32.FILE_LIST_DIRECTORY | Win32.FILE_READ_ATTRIBUTES,
            Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, IntPtr.Zero, Win32.OPEN_EXISTING,
            Win32.FILE_FLAG_BACKUP_SEMANTICS | Win32.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (pin.IsInvalid)
            throw new IOException($"Couldn't hold {dir} open — {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        if (!Win32.GetFileInformationByHandle(pin, out var info)
            || (info.dwFileAttributes & (Win32.FILE_ATTRIBUTE_DIRECTORY | Win32.FILE_ATTRIBUTE_REPARSE_POINT)) != Win32.FILE_ATTRIBUTE_DIRECTORY)
        {
            pin.Dispose();
            throw new IOException($"{dir} became a link or a file while it was being deleted — stopped there");
        }
        return pin;
    }

    /// <summary>
    /// Put Back's record (WIN-012): where each top-level moved item landed in
    /// the bin. An item recycled inside its folder comes back with the folder.
    /// </summary>
    private static CleanupRecord RecordOf(CommitReport report, Dictionary<string, RecycleBinStore.Entry> bin, DateTimeOffset date)
    {
        var items = new List<CleanupRecord.Item>();
        foreach (var entry in report.Entries.Where(e => e.Error is null && !e.MovedWithFolder))
            if (bin.TryGetValue(RecycleBinStore.Normalize(entry.Item.Path), out var copy))
                items.Add(new CleanupRecord.Item(entry.Item.Path, copy.DataPath, entry.FreedBytes, entry.Item.Group?.Name));
        return new CleanupRecord(date, items);
    }
}

/// <summary>An item the cleanup list refuses at the moment of moving; the message is for the user.</summary>
public sealed class CleanupRefusedException(string reason) : IOException(reason);
