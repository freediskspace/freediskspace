using System.Text.Json;

namespace DiskMap.Core;

/// <summary>
/// Claude Code's sessions, the desktop app's Code tab included (issue #66):
/// <c>~\.claude\projects\&lt;folder&gt;\&lt;id&gt;.jsonl</c> and a folder with the same id.
/// The folder name can't be turned back into a path (every symbol became a
/// dash), so the project is read from inside the file.
/// </summary>
internal sealed class ClaudeSessionReader(TreeIndex index, string[] dataFolders)
{
    private sealed class Draft
    {
        public readonly PartTotals Parts = new();
        public int Folder;
        public int Transcript = -1;
        public int HelperCount;
    }

    public AiSessionsFound Read()
    {
        var found = new AiSessionsFound();
        if (index.Node("~/.claude/projects") is not { } projects) return found;
        found.Claimed.Add(projects);

        var drafts = new Dictionary<string, Draft>();
        // Files in a project folder that no session owns.
        var loose = new List<(int Folder, AiPart Part)>();
        long direct = index.Bytes(projects);
        foreach (int folder in index.Children(projects))
        {
            direct -= index.Bytes(folder);
            if (!index.IsFolder(folder)) { found.Shared.Add(Other(index.Bytes(folder), folder)); continue; }
            long own = index.Bytes(folder);
            foreach (int child in index.Children(folder))
            {
                long bytes = index.Bytes(child);
                own -= bytes;
                string name = index.Name(child);
                if (name.Equals("memory", StringComparison.OrdinalIgnoreCase))
                {
                    loose.Add((folder, new AiPart("Memory", bytes, CleanupAdvice.Never,
                        "What Claude remembers about this project. freedisk.space won't move it.", [child])));
                    continue;
                }
                string id = (name.Length > 36 ? name[..36] : name).ToLowerInvariant();
                if (!AiPaths.IsSessionId(id)) { loose.Add((folder, Other(bytes, child))); continue; }
                if (!drafts.TryGetValue(id, out var draft)) drafts[id] = draft = new Draft { Folder = folder };
                if (index.IsFolder(child)) AddSessionFolder(child, draft);
                else if (name.Equals(id + ".jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    draft.Parts.Add("Chat", CleanupAdvice.Warn, "The conversation.", bytes, [child]);
                    // The same id in two folders: the bigger file speaks for it.
                    if (draft.Transcript >= 0 && index.Bytes(draft.Transcript) >= bytes) continue;
                    draft.Transcript = child;
                    draft.Folder = folder;
                }
                else draft.Parts.Add("Set-aside copies", CleanupAdvice.Review, "Older copies that Claude no longer shows.", bytes, [child]);
            }
            if (own > 0) loose.Add((folder, Other(own, folder)));
        }
        if (direct > 0) found.Shared.Add(Other(direct, projects));

        var desktop = DesktopEntries();
        var withFile = drafts.Where(d => d.Value.Transcript >= 0).ToList();
        var ends = ReadEnds(withFile.Select(d => index.PathOf(d.Value.Transcript)).ToList());
        var facts = new Dictionary<string, Facts>();
        for (int i = 0; i < withFile.Count; i++)
        {
            if (ends[i] is not { } end) continue;
            found.Files++;
            var fact = FactsOf(end);
            if (fact.Recognised) found.Understood++;
            facts[withFile[i].Key] = fact;
        }

        // A session without a usable file belongs where its neighbours do.
        var folderProjects = new Dictionary<int, List<string>>();
        foreach (var (id, draft) in drafts)
            if ((desktop.GetValueOrDefault(id).Project ?? facts.GetValueOrDefault(id)?.Project) is { } project)
                (folderProjects.TryGetValue(draft.Folder, out var list) ? list : folderProjects[draft.Folder] = []).Add(project);
        string? usual(int folder) => folderProjects.GetValueOrDefault(folder)?.GroupBy(AiPaths.Key)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().First();

        foreach (var (id, draft) in drafts)
        {
            var fact = facts.GetValueOrDefault(id);
            var entry = desktop.GetValueOrDefault(id);
            found.Sessions.Add(new AiSessionsFound.Found
            {
                Id = id, Title = entry.Title ?? fact?.Title, LastUsedUtc = fact?.ModifiedUtc,
                ProjectPath = fact?.Project ?? entry.Project ?? usual(draft.Folder),
                HelperCount = draft.HelperCount, Parts = draft.Parts.Sorted(),
            });
        }
        found.ProjectParts = loose.Where(l => l.Part.Bytes > 0).Select(l => (usual(l.Folder), l.Part)).ToList();
        return found;
    }

    /// <summary>Reads the ends of many files at once. Order is kept; one that can't be read is null.</summary>
    internal static TranscriptEnds?[] ReadEnds(List<string> paths)
    {
        var results = new TranscriptEnds?[paths.Count];
        Parallel.For(0, paths.Count, i => results[i] = TranscriptEnds.Open(paths[i]));
        return results;
    }

    private static AiPart Other(long bytes, int node) =>
        new("Other files", bytes, CleanupAdvice.Review, "Not known. Look inside before removing anything.", [node]);

    private void AddSessionFolder(int folder, Draft draft)
    {
        const string small = "Small files that belong to this session.";
        long own = index.Bytes(folder);
        foreach (int child in index.Children(folder))
        {
            long bytes = index.Bytes(child);
            own -= bytes;
            switch (index.Name(child).ToLowerInvariant())
            {
                case "subagents":
                    draft.Parts.Add(AiPart.Helpers, CleanupAdvice.Warn, "Work done by helper agents in this session.", bytes, [child]);
                    draft.HelperCount += CountTranscripts(child);
                    break;
                case "tool-results":
                    draft.Parts.Add("Tool output", CleanupAdvice.Review, "Long results Claude saved beside the chat.", bytes, [child]);
                    break;
                default:
                    draft.Parts.Add("Session files", CleanupAdvice.Review, small, bytes, [child]);
                    break;
            }
        }
        if (own > 0) draft.Parts.Add("Session files", CleanupAdvice.Review, small, own, [folder]);
    }

    private int CountTranscripts(int folder) => index.Children(folder).Sum(child =>
        index.IsFolder(child) ? CountTranscripts(child) : index.Name(child).EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

    // ---- Inside a transcript ----

    internal sealed record Facts(string? Project, string? Title, DateTime ModifiedUtc, bool Recognised);

    internal static Facts FactsOf(TranscriptEnds ends)
    {
        string? started = null, moved = null, custom = null, automatic = null, last = null, summary = null, firstPrompt = null;
        bool recognised = false;
        foreach (byte[] line in ends.Head.Concat(ends.Tail))
        {
            bool wantsProject = started is null && TranscriptEnds.Mentions(line, "\"cwd\""u8);
            bool wantsPrompt = firstPrompt is null && TranscriptEnds.Mentions(line, "\"user\""u8);
            if (!wantsProject && !wantsPrompt && !TranscriptEnds.Mentions(line, "\"relocatedCwd\""u8)
                && !TranscriptEnds.Mentions(line, "\"customTitle\""u8) && !TranscriptEnds.Mentions(line, "\"aiTitle\""u8)
                && !TranscriptEnds.Mentions(line, "\"lastPrompt\""u8) && !TranscriptEnds.Mentions(line, "\"summary\""u8)) continue;
            if (TranscriptEnds.Object(line) is not { } entry || entry.Text("type") is not { } type) continue;
            if (entry.Text("sessionId") is not null) recognised = true;
            if (started is null && entry.Text("cwd") is { } cwd && AiPaths.IsAbsolute(cwd)) started = cwd;
            switch (type)
            {
                case "relocated": if (entry.Text("relocatedCwd") is { } to && AiPaths.IsAbsolute(to)) moved = to; break;
                case "custom-title": custom = AiPaths.TidyTitle(entry.Text("customTitle")) ?? custom; break;
                case "ai-title": automatic = AiPaths.TidyTitle(entry.Text("aiTitle")) ?? automatic; break;
                case "last-prompt": last = AiPaths.TidyTitle(entry.Text("lastPrompt")) ?? last; break;
                case "summary": summary = AiPaths.TidyTitle(entry.Text("summary")) ?? summary; break;
                case "user":
                    if (firstPrompt is not null || entry.Child("isMeta") is { ValueKind: JsonValueKind.True }
                        || entry.Child("message")?.Child("content") is not { } content) break;
                    firstPrompt = content.ValueKind switch
                    {
                        JsonValueKind.String => AiPaths.TidyTitle(content.GetString()),
                        JsonValueKind.Array => content.EnumerateArray().Select(b => AiPaths.TidyTitle(b.Text("text"))).FirstOrDefault(t => t is not null),
                        _ => null,
                    };
                    break;
            }
        }
        return new Facts((moved ?? started) is { } path ? AiPaths.ProjectFolder(path) : null,
            custom ?? automatic ?? last ?? summary ?? firstPrompt, ends.ModifiedUtc, recognised || started is not null);
    }

    // ---- The desktop app's own list ----

    /// <summary>Titles and folders the desktop app keeps per session.</summary>
    private Dictionary<string, (string? Title, string? Project)> DesktopEntries()
    {
        var files = new List<string>();
        void collect(int node, int depth)
        {
            foreach (int child in index.Children(node))
            {
                string name = index.Name(child);
                if (index.IsFolder(child)) { if (depth < 3) collect(child, depth + 1); }
                // One entry is a few hundred KB at most; anything bigger isn't one.
                else if (name.StartsWith("local_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    && index.Tree.LogicalSize[child] < 4_000_000) files.Add(index.PathOf(child));
            }
        }
        foreach (string data in dataFolders)
            foreach (int list in index.Nodes(index.Globs(data + "/claude-code-sessions")) ?? []) collect(list, 0);
        var entries = new Dictionary<string, (string?, string?)>();
        foreach (string path in files)
        {
            if (SmallFile.Read(path, 4_000_000) is not { } data || TranscriptEnds.Object(data) is not { } entry || entry.Text("cliSessionId") is not { } id) continue;
            string? folder = entry.Text("originCwd") ?? entry.Text("cwd");
            entries[id.ToLowerInvariant()] = (AiPaths.TidyTitle(entry.Text("title")), folder is null ? null : AiPaths.ProjectFolder(folder));
        }
        return entries;
    }
}

internal static class SmallFile
{
    /// <summary>A whole small file, read beside whoever is writing it; null when it isn't a plain file, or too big.</summary>
    public static byte[]? Read(string path, int limit)
    {
        try
        {
            using var file = TranscriptEnds.OpenShared(path);
            if (file is null || file.Length > limit) return null;
            var data = new byte[file.Length];
            return data[..file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)];
        }
        catch { return null; }
    }
}

/// <summary>
/// Codex's sessions (issue #69): <c>~\.codex\sessions\&lt;y&gt;\&lt;m&gt;\&lt;d&gt;\rollout-&lt;time&gt;-&lt;id&gt;.jsonl</c>.
/// The first line names the folder and, for a helper, the session that started
/// it. Older sessions are compressed (<c>.jsonl.zst</c>), so for those the folder,
/// the title and the starting session come from Codex's own index database.
/// </summary>
internal sealed class CodexSessionReader(TreeIndex index)
{
    public AiSessionsFound Read()
    {
        var found = new AiSessionsFound();
        var files = new List<(string Id, int Node, string Label)>();
        foreach (var (pattern, label) in new[] { ("~/.codex/sessions", "Chat"), ("~/.codex/archived_sessions", "Archived chat") })
        {
            if (index.Node(pattern) is not { } folder) continue;
            found.Claimed.Add(folder);
            long listed = 0;
            void collect(int at)
            {
                foreach (int child in index.Children(at))
                    if (index.IsFolder(child)) collect(child);
                    else if (CodexSessions.IdInName(index.Name(child)) is { } id) { files.Add((id, child, label)); listed += index.Bytes(child); }
            }
            collect(folder);
            if (index.Bytes(folder) > listed)
                found.Shared.Add(new AiPart("Other session files", index.Bytes(folder) - listed, CleanupAdvice.Review,
                    "Files beside the sessions that aren't sessions.", [folder]));
        }
        if (files.Count == 0) return found;

        var titles = IndexTitles();
        var threads = Threads();
        var ends = ClaudeSessionReader.ReadEnds(files.Select(f => index.PathOf(f.Node)).ToList());
        var sessions = new Dictionary<string, AiSessionsFound.Found>();
        for (int i = 0; i < files.Count; i++)
        {
            var (id, node, label) = files[i];
            string? project = null, parent = null;
            bool? helper = null;
            if (ends[i] is { } end && !index.Name(node).EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
            {
                found.Files++;
                if (Meta(end) is { } meta)
                {
                    found.Understood++;
                    project = meta.Text("cwd") is { } cwd ? AiPaths.ProjectFolder(cwd) : null;
                    parent = ParentOf(meta, id);
                    helper = meta.Child("source")?.Child("subagent") is not null;
                }
            }
            var thread = threads.GetValueOrDefault(id);
            project ??= thread?.Project;
            parent ??= thread?.Parent;
            var part = new AiPart(label, index.Bytes(node), CleanupAdvice.Warn, "The conversation.", [node]);
            // Codex starts sessions of its own: helpers, and automatic reviews
            // of what it is about to do. Older compressed ones no longer say
            // who started them; they are not conversations the user had.
            if (parent is null && (helper ?? thread?.IsHelper ?? false))
            {
                found.ProjectParts.Add((project, part with { Name = "Automatic reviews and helpers", Lose = "Sessions Codex started by itself. It no longer says for which chat." }));
                continue;
            }
            if (sessions.TryGetValue(id, out var known)) { known.Parts.Add(part); continue; }
            var session = new AiSessionsFound.Found
            {
                Id = id, Title = titles.GetValueOrDefault(id) ?? thread?.Title, LastUsedUtc = ends[i]?.ModifiedUtc, ProjectPath = project, Parent = parent, Parts = [part],
            };
            sessions[id] = session;
            found.Sessions.Add(session);
        }
        return found;
    }

    private static JsonElement? Meta(TranscriptEnds ends)
    {
        foreach (byte[] line in ends.Head.Take(5))
            if (TranscriptEnds.Mentions(line, "\"session_meta\""u8) && TranscriptEnds.Object(line)?.Child("payload") is { } payload && payload.Text("cwd") is not null)
                return payload;
        return null;
    }

    private static string? ParentOf(JsonElement meta, string id)
    {
        foreach (string key in new[] { "parent_thread_id", "session_id" })
            if (meta.Text(key)?.ToLowerInvariant() is { } other && other != id && AiPaths.IsSessionId(other)) return other;
        return null;
    }

    private sealed record Thread(string? Project, string? Title, string? Parent, bool IsHelper);

    /// <summary>The newest <c>state_&lt;n&gt;.sqlite</c>: the number is a layout version.</summary>
    private Dictionary<string, Thread> Threads()
    {
        var found = new Dictionary<string, Thread>();
        static int version(string name) => int.TryParse(string.Concat(name.Where(char.IsAsciiDigit)), out int n) ? n : 0;
        var files = (index.Nodes(index.Globs("~/.codex/state_*.sqlite")) ?? []).Where(n => !index.IsFolder(n)).ToList();
        if (files.Count == 0) return found;
        using var database = ReadOnlyDatabase.Open(index.PathOf(files.MaxBy(n => version(index.Name(n)))));
        if (database is null || !database.Has(["id", "cwd", "title"], "threads")) return found;
        string name = database.Has(["name"], "threads") ? "name" : "NULL", source = database.Has(["source"], "threads") ? "source" : "NULL";
        // A title can be a whole first message: take only what a row shows.
        foreach (var row in database.Rows($"SELECT id, cwd, substr({name}, 1, 400), substr(title, 1, 400), substr({source}, 1, 40) FROM threads") ?? [])
            if (row[0] is { } id)
                found[id.ToLowerInvariant()] = new Thread(row[1] is { } cwd && AiPaths.IsAbsolute(cwd) ? AiPaths.ProjectFolder(cwd) : null,
                    AiPaths.TidyTitle(row[2]) ?? AiPaths.TidyTitle(row[3]), null, row[4]?.Contains("\"subagent\"") == true);
        if (database.Has(["parent_thread_id", "child_thread_id"], "thread_spawn_edges"))
            foreach (var row in database.Rows("SELECT child_thread_id, parent_thread_id FROM thread_spawn_edges") ?? [])
                if (row[0]?.ToLowerInvariant() is { } child && row[1]?.ToLowerInvariant() is { } parent && child != parent && found.TryGetValue(child, out var thread))
                    found[child] = thread with { Parent = parent };
        return found;
    }

    /// <summary>Codex appends a line per rename, so the last one wins.</summary>
    private Dictionary<string, string> IndexTitles()
    {
        var titles = new Dictionary<string, string>();
        if (index.Node("~/.codex/session_index.jsonl") is not { } node || SmallFile.Read(index.PathOf(node), 16_000_000) is not { } data) return titles;
        foreach (var range in data.AsSpan().Split((byte)'\n'))
            if (TranscriptEnds.Object(data.AsMemory(range)) is { } entry && entry.Text("id") is { } id && AiPaths.TidyTitle(entry.Text("thread_name")) is { } title)
                titles[id.ToLowerInvariant()] = title;
        return titles;
    }
}
