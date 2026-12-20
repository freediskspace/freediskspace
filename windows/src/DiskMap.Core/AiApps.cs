using System.Text.Json;

namespace DiskMap.Core;

/// <summary>
/// One named share of an AI app's storage, as tree nodes (never paths) so a
/// large result stays small. <see cref="Lose"/> says what removing it costs.
/// </summary>
public sealed record AiPart(string Name, long Bytes, CleanupAdvice Advice, string Lose, IReadOnlyList<int> Nodes)
{
    internal const string Helpers = "Helpers";
}

/// <summary>One conversation with everything that belongs to it, its helpers included.</summary>
public sealed record AiSession(
    string Id,
    /// <summary>The user's own words: shown on screen only, never logged or exported.</summary>
    string? Title,
    DateTime? LastUsedUtc, int HelperCount, IReadOnlyList<AiPart> Parts)
{
    public long Bytes { get; } = Parts.Sum(p => p.Bytes);
}

public enum AiProjectPlace { Folder, Missing, Unknown }

public sealed record AiProject(
    /// <summary>The real folder, read from inside the session files; null when none said.</summary>
    string? Path,
    AiProjectPlace Place,
    IReadOnlyList<AiSession> Sessions,
    /// <summary>What belongs to the project rather than one session: memory, worktrees.</summary>
    IReadOnlyList<AiPart> Parts)
{
    public long Bytes { get; } = Sessions.Sum(s => s.Bytes) + Parts.Sum(p => p.Bytes);
    public string Id => Path is null ? "?" : AiPaths.Key(Path);
    public string Name => Path is null ? "Project not known" : RealPath.Segments(Path) is [.., var last] ? last : Path;
    public DateTime? LastUsedUtc => Sessions.Max(s => s.LastUsedUtc);
}

public sealed record AiAppStorage(
    string Id, string Name, IReadOnlyList<AiProject> Projects,
    /// <summary>Not tied to a session: virtual machines, caches, runtimes, temp files.</summary>
    IReadOnlyList<AiPart> Shared,
    /// <summary>Folders the app has that this scan didn't cover.</summary>
    IReadOnlyList<string> OutsideScan,
    /// <summary>The session files are there but their format wasn't understood: folder sizes only.</summary>
    bool SessionsNotRecognised,
    /// <summary>Whether freedisk.space can list this app's sessions at all.</summary>
    bool ListsSessions)
{
    public long Bytes { get; } = Projects.Sum(p => p.Bytes) + Shared.Sum(p => p.Bytes);
    public int SessionCount => Projects.Sum(p => p.Sessions.Count);
}

/// <summary>Where each app keeps its data: <c>ai-apps.json</c> (issue #59).</summary>
internal sealed record AiAppRule(string Id, string Name, string? Reader, string[] Roots, AiAppRule.Part[] Parts, string[] Data)
{
    /// <param name="Joins">The folder holds one entry per session id; the value names that share of the session.</param>
    public sealed record Part(string Pattern, string Name, CleanupAdvice Advice, string Lose, string? Joins);

    /// <summary>A "{data}/…" pattern stands for that place in each of the app's data folders.</summary>
    public IEnumerable<string> Spell(string pattern) =>
        pattern.StartsWith("{data}") ? Data.Select(d => d + pattern["{data}".Length..]) : [pattern];

    private static readonly Lazy<List<AiAppRule>> Bundled = new(() =>
    {
        var assembly = typeof(AiAppRule).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("ai-apps.json", StringComparison.OrdinalIgnoreCase));
        using var stream = name is null ? null : assembly.GetManifestResourceStream(name);
        if (stream is null) return [];
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    public static IReadOnlyList<AiAppRule> Load() => Bundled.Value;

    /// <summary>A broken entry is skipped and the rest are kept.</summary>
    public static List<AiAppRule> Parse(string json)
    {
        var rules = new List<AiAppRule>();
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var app in document.RootElement.GetProperty("apps").EnumerateArray())
                try
                {
                    string[] list(string name) => app.Child(name) is { } l ? l.EnumerateArray().Select(e => e.GetString()!).ToArray() : [];
                    string need(JsonElement e, string name) => e.Text(name) ?? throw new FormatException(name);
                    var parts = app.GetProperty("parts").EnumerateArray().Select(p => new Part(
                        need(p, "pattern"), need(p, "name"), Enum.Parse<CleanupAdvice>(need(p, "advice"), ignoreCase: true), need(p, "lose"), p.Text("joins"))).ToArray();
                    var roots = list("roots");
                    if (roots.Length == 0) throw new FormatException("roots");
                    rules.Add(new AiAppRule(need(app, "id"), need(app, "name"), app.Text("reader"), roots, parts, list("data")));
                }
                catch { /* this one entry */ }
        }
        catch { /* not a rules file */ }
        return rules;
    }
}

/// <summary>Paths as the AI apps write them into their files.</summary>
internal static class AiPaths
{
    /// <summary>"C:\…", "\\server\…" or, from WSL, "/…".</summary>
    public static bool IsAbsolute(string path) => path is [_, ':', '\\' or '/', ..] || path.StartsWith('/') || path.StartsWith(@"\\");

    public static bool IsUnix(string path) => path.StartsWith('/');

    /// <summary>One spelling per folder: Windows paths ignore case and take both separators.</summary>
    public static string Key(string path) => IsUnix(path) ? path : path.Replace('/', '\\').ToLowerInvariant();

    /// <summary>
    /// The project a working folder belongs to. A session in one of Claude's own
    /// worktrees belongs to the project the worktree was made from. Codex writes
    /// "\\?\C:\…", and the drive letter comes in both cases.
    /// </summary>
    public static string ProjectFolder(string cwd)
    {
        string path = cwd;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\")) path = path[4..];
        if (path is [var drive, ':', ..]) path = char.ToUpperInvariant(drive) + path[1..];
        int worktree = path.Replace('\\', '/').IndexOf("/.claude/worktrees/", StringComparison.OrdinalIgnoreCase);
        if (worktree >= 0) path = path[..worktree];
        string trimmed = path.TrimEnd('\\', '/');
        if (trimmed is [_, ':']) return trimmed + "\\";
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    public static AiProjectPlace PlaceOf(string? path)
    {
        // A WSL or network folder can't be asked about quickly, or at all.
        if (path is null || path.StartsWith(@"\\") || (OperatingSystem.IsWindows() && IsUnix(path))) return AiProjectPlace.Unknown;
        return Path.Exists(path) ? AiProjectPlace.Folder : AiProjectPlace.Missing;
    }

    /// <summary>One line, trimmed and short enough for a row.</summary>
    public static string? TidyTitle(string? text)
    {
        if (text is null) return null;
        string line = (text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "").Trim();
        // Commands and notices that the app wraps in tags are not titles.
        if (line.Length == 0 || line.StartsWith('<')) return null;
        if (line.Length <= 120) return line;
        int cut = char.IsHighSurrogate(line[118]) ? 118 : 119;
        return line[..cut] + "…";
    }

    public static bool IsSessionId(string text) => text.Length == 36 && Guid.TryParseExact(text, "D", out _);
}

/// <summary>
/// App → project → session, grouped from a finished scan (issue #61; Mac:
/// AIApps.swift). Nothing is scanned again: sizes come from the tree, and only
/// the ends of session files are read. Every byte is counted once, so an app's
/// total is the sum of what is under it.
/// </summary>
public static class AiAppCatalog
{
    public static List<AiAppStorage> Build(FileTree tree, string root, long[] totals, AiHome? home = null) =>
        Build(tree, root, totals, home ?? AiHome.Current, AiAppRule.Load());

    internal static List<AiAppStorage> Build(FileTree tree, string root, long[] totals, AiHome home, IReadOnlyList<AiAppRule> rules)
    {
        if (tree.Count == 0 || totals.Length != tree.Count) return [];
        var index = new TreeIndex(tree, root, totals, home);
        return rules.Select(rule => new AiAppBuilder(rule, index).Build())
            .Where(a => a.Bytes > 0 || a.OutsideScan.Count > 0)
            .OrderByDescending(a => a.Bytes).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
    }
}

/// <summary>Finds paths in the tree.</summary>
internal sealed class TreeIndex(FileTree tree, string root, long[] totals, AiHome home)
{
    public FileTree Tree { get; } = tree;
    public AiHome Home { get; } = home;
    private readonly string[] _root = RealPath.Segments(root);

    public long Bytes(int node) => totals[node];
    public string Name(int node) => Tree.NameOf(node);
    public bool IsFolder(int node) => Tree.IsDirectory[node];
    public string PathOf(int node) => Tree.PathOf(node, root);

    public IEnumerable<int> Children(int node)
    {
        for (int child = Tree.FirstChild[node]; child != -1; child = Tree.NextSibling[child]) yield return child;
    }

    public NameGlob[] Globs(string pattern) => NameGlob.All(Home.Expand(pattern));

    /// <summary>Nodes at a pattern. Empty when nothing is there; null when the scan doesn't reach that place.</summary>
    public List<int>? Nodes(NameGlob[] pattern)
    {
        if (pattern.Length < _root.Length) return null;
        for (int i = 0; i < _root.Length; i++)
            if (!pattern[i].Matches(_root[i])) return null;
        List<int> found = [0];
        foreach (var glob in pattern.Skip(_root.Length))
            found = found.SelectMany(n => Children(n).Where(c => glob.Matches(Name(c)))).ToList();
        return found;
    }

    public int? Node(string pattern) => Nodes(Globs(pattern)) is [var first, ..] ? first : null;

    /// <summary>A real path, which may hold a "*" of its own outside Windows.</summary>
    public int? NodeAt(string[] path)
    {
        if (!RealPath.IsAtOrBelow(path, _root)) return null;
        int node = 0;
        foreach (string segment in path.Skip(_root.Length))
        {
            int next = -1;
            foreach (int child in Children(node))
                if (Name(child).Equals(segment, StringComparison.OrdinalIgnoreCase)) { next = child; break; }
            if (next < 0) return null;
            node = next;
        }
        return node;
    }

    public string[] Segments(int node) => [.. _root, .. Tree.AncestorIds(node).Skip(1).Select(Name)];
}

/// <summary>What a session reader found in one app's folders.</summary>
internal sealed class AiSessionsFound
{
    public sealed class Found
    {
        public required string Id;
        public string? Title;
        public DateTime? LastUsedUtc;
        public string? ProjectPath;
        /// <summary>The session that started this one, when it is a helper.</summary>
        public string? Parent;
        public int HelperCount;
        public List<AiPart> Parts = [];
    }
    /// <summary>One entry per session id.</summary>
    public List<Found> Sessions = [];
    /// <summary>Per project: memory notes and files no session owns.</summary>
    public List<(string? Path, AiPart Part)> ProjectParts = [];
    public List<AiPart> Shared = [];
    /// <summary>Folders the reader accounted for completely.</summary>
    public HashSet<int> Claimed = [];
    /// <summary>Session files read, and how many of them made sense.</summary>
    public int Files, Understood;
}

internal sealed class AiAppBuilder(AiAppRule rule, TreeIndex index)
{
    private readonly record struct CompiledPart(NameGlob[] Globs, AiAppRule.Part Rule);

    private const string NotKnown = "Not known. Look inside before removing anything.";

    private CompiledPart[] _parts = [];
    private AiSessionsFound _found = new();
    private HashSet<int> _aboveClaimed = [];
    private HashSet<string> _known = [];
    private readonly PartTotals _shared = new();
    private readonly Dictionary<string, PartTotals> _joined = [];

    public AiAppStorage Build()
    {
        var roots = new List<int>();
        var outside = new List<string>();
        foreach (string pattern in rule.Roots.SelectMany(rule.Spell))
        {
            if (index.Nodes(index.Globs(pattern)) is { } nodes) roots.AddRange(nodes.Where(n => !roots.Contains(n)));
            else outside.AddRange(Existing(index.Home.Expand(pattern)));
        }
        // A data folder can sit inside another one (the Store package): counted there.
        roots = roots.Where(r => !index.Tree.AncestorIds(r).SkipLast(1).Any(roots.Contains)).ToList();

        _found = rule.Reader switch
        {
            "claudeCode" => new ClaudeSessionReader(index, rule.Data).Read(),
            "codex" => new CodexSessionReader(index).Read(),
            _ => new AiSessionsFound(),
        };
        bool notRecognised = _found.Files > 0 && _found.Understood == 0;
        if (notRecognised) _found = FolderSizesOnly(_found);

        // Everything the reader didn't claim, by named part.
        foreach (var part in _found.Shared) _shared.Add(part);
        _known = _found.Sessions.Select(s => s.Id).ToHashSet();
        _aboveClaimed = _found.Claimed.SelectMany(c => index.Tree.AncestorIds(c)).ToHashSet();
        _parts = rule.Parts.SelectMany(p => rule.Spell(p.Pattern).Select(s => new CompiledPart(index.Globs(s), p))).ToArray();
        foreach (int root in roots) Place(root, [.. index.Segments(root)], above: null);

        return new AiAppStorage(rule.Id, rule.Name, Projects(roots), _shared.Sorted(), outside.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            notRecognised, ListsSessions: rule.Reader is not null);
    }

    /// <summary>What is really on disk at a pattern the scan didn't cover.</summary>
    private static List<string> Existing(string[] pattern)
    {
        List<string> found = [RealPath.Join(pattern.TakeWhile(s => !s.Contains('*')))];
        foreach (string segment in pattern.SkipWhile(s => !s.Contains('*')))
        {
            var glob = new NameGlob(segment);
            found = found.SelectMany(f =>
            {
                if (glob.IsPlain) return [Path.Combine(f, segment)];
                try { return Directory.EnumerateFileSystemEntries(f).Where(e => glob.Matches(Path.GetFileName(e))).ToList(); }
                catch { return []; }
            }).ToList();
        }
        return found.Where(Path.Exists).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Credits <paramref name="node"/> to the first part that matches it, or to the part of the
    /// folder above, or to "Other files". When a part is deeper, what matches that one goes there
    /// and only the rest stays here.
    /// </summary>
    private void Place(int node, List<string> path, AiAppRule.Part? above)
    {
        if (_found.Claimed.Contains(node)) return;
        var part = above;
        bool leadsDeeper = false;
        foreach (var candidate in _parts)
        {
            if (candidate.Globs.Length < path.Count || !Starts(candidate.Globs, path)) continue;
            if (candidate.Globs.Length > path.Count) leadsDeeper = true;
            else if (ReferenceEquals(part, above)) part = candidate.Rule;
        }
        void credit(long bytes) => _shared.Add(part?.Name ?? "Other files", part?.Advice ?? CleanupAdvice.Review, part?.Lose ?? NotKnown, bytes, [node]);

        if (part is { Joins: { } share } && index.IsFolder(node))
        {
            long rest = index.Bytes(node);
            foreach (int child in index.Children(node))
            {
                string id = Path.GetFileNameWithoutExtension(index.Name(child)).ToLowerInvariant();
                if (!_known.Contains(id)) continue;
                if (!_joined.TryGetValue(id, out var totals)) _joined[id] = totals = new PartTotals();
                totals.Add(share, part.Advice, part.Lose, index.Bytes(child), [child]);
                rest -= index.Bytes(child);
            }
            if (rest > 0) _shared.Add(part.Name + " of removed sessions", part.Advice, part.Lose, rest, [node]);
            return;
        }
        if (!index.IsFolder(node) || !(leadsDeeper || _aboveClaimed.Contains(node)))
        {
            credit(index.Bytes(node));
            return;
        }
        long own = index.Bytes(node);
        foreach (int child in index.Children(node))
        {
            own -= index.Bytes(child);
            path.Add(index.Name(child));
            Place(child, path, part);
            path.RemoveAt(path.Count - 1);
        }
        if (own > 0) credit(own);
    }

    /// <summary><paramref name="path"/> agrees with the start of <paramref name="globs"/>.</summary>
    private static bool Starts(NameGlob[] globs, List<string> path)
    {
        // From the end: the profile's folders are the same for every pattern.
        for (int i = path.Count - 1; i >= 0; i--)
            if (!globs[i].Matches(path[i])) return false;
        return true;
    }

    /// <summary>A format nobody understood: the sizes stay, the list goes.</summary>
    private AiSessionsFound FolderSizesOnly(AiSessionsFound found) => new()
    {
        Files = found.Files,
        Claimed = found.Claimed,
        Shared = [new AiPart("Sessions", found.Claimed.Sum(index.Bytes), CleanupAdvice.Warn,
            "Your conversations. Their format isn't recognised, so they aren't listed one by one.", found.Claimed.Order().ToList())],
    };

    private List<AiProject> Projects(List<int> roots)
    {
        // Helpers go under the session that started them, however deep.
        var parents = new Dictionary<string, string>();
        foreach (var s in _found.Sessions) if (s.Parent is { } parent) parents.TryAdd(s.Id, parent);
        string top(string id)
        {
            var seen = new HashSet<string> { id };
            while (parents.TryGetValue(id, out var next) && _known.Contains(next) && seen.Add(next)) id = next;
            return id;
        }
        var owners = new Dictionary<string, (AiSessionsFound.Found Found, PartTotals Parts, int Helpers, DateTime? Last)>();
        foreach (var session in _found.Sessions.Where(s => top(s.Id) == s.Id))
        {
            var parts = new PartTotals();
            foreach (var part in session.Parts) parts.Add(part);
            if (_joined.TryGetValue(session.Id, out var joined)) foreach (var part in joined.Sorted()) parts.Add(part);
            owners[session.Id] = (session, parts, session.HelperCount, session.LastUsedUtc);
        }
        foreach (var helper in _found.Sessions)
        {
            string owner = top(helper.Id);
            if (owner == helper.Id || !owners.TryGetValue(owner, out var entry)) continue;
            foreach (var part in helper.Parts.Concat(_joined.TryGetValue(helper.Id, out var joined) ? joined.Sorted() : []))
                entry.Parts.Add(AiPart.Helpers, part.Advice, "Work done by helper agents in this session.", part.Bytes, part.Nodes);
            entry.Helpers++;
            if (helper.LastUsedUtc is { } date && (entry.Last is not { } last || date > last)) entry.Last = date;
            owners[owner] = entry;
        }

        var groups = new Dictionary<string, (string? Path, List<AiSession> Sessions, PartTotals Parts)>();
        (string? Path, List<AiSession> Sessions, PartTotals Parts) group(string? path)
        {
            string key = path is null ? "?" : AiPaths.Key(path);
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = (path, [], new PartTotals());
            return g;
        }
        foreach (var (id, entry) in owners)
            group(entry.Found.ProjectPath).Sessions.Add(new AiSession(id, entry.Found.Title, entry.Last, entry.Helpers, entry.Parts.Sorted()));
        foreach (var (path, part) in _found.ProjectParts) group(path).Parts.Add(part);
        // Worktrees live in the user's own project, outside the app's folders.
        if (rule.Reader == "claudeCode")
            foreach (var g in groups.Values)
                if (g.Path is { } path && index.NodeAt([.. RealPath.Segments(path), ".claude", "worktrees"]) is { } node && index.Bytes(node) > 0
                    && !index.Tree.AncestorIds(node).Any(roots.Contains))
                    g.Parts.Add("Worktrees", CleanupAdvice.Warn, "Copies of this project that sessions worked in. They can hold work saved nowhere else.", index.Bytes(node), [node]);
        return groups.Values
            .Select(g => new AiProject(g.Path, AiPaths.PlaceOf(g.Path),
                g.Sessions.OrderByDescending(s => s.Bytes).ThenBy(s => s.Id, StringComparer.Ordinal).ToList(), g.Parts.Sorted()))
            .Where(p => p.Bytes > 0 || p.Sessions.Count > 0)
            .OrderByDescending(p => p.Bytes).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
    }
}

/// <summary>Adds up parts that share a name.</summary>
internal sealed class PartTotals
{
    private sealed class Sum
    {
        public long Bytes;
        public CleanupAdvice Advice;
        public string Lose = "";
        public readonly List<int> Nodes = [];
    }
    private readonly Dictionary<string, Sum> _parts = [];

    public void Add(string name, CleanupAdvice advice, string lose, long bytes, IReadOnlyList<int> nodes)
    {
        if (!_parts.TryGetValue(name, out var sum)) _parts[name] = sum = new Sum { Advice = advice, Lose = lose };
        sum.Bytes += bytes;
        sum.Nodes.AddRange(nodes);
        // Mixed advice: the more careful one speaks for the whole.
        if (advice > sum.Advice) (sum.Advice, sum.Lose) = (advice, lose);
    }

    public void Add(AiPart part) => Add(part.Name, part.Advice, part.Lose, part.Bytes, part.Nodes);

    /// <summary>Biggest first; empty ones are dropped.</summary>
    public List<AiPart> Sorted() => _parts.Where(p => p.Value.Bytes > 0)
        .Select(p => new AiPart(p.Key, p.Value.Bytes, p.Value.Advice, p.Value.Lose, p.Value.Nodes))
        .OrderByDescending(p => p.Bytes).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
}
