using System.Text.Json;
using DiskMap.Core;
using static DiskMap.Core.Tests.AiFakeHome;

namespace DiskMap.Core.Tests;

/// <summary>
/// Issues #95, #61, #62, #66, #69 — AI apps by project and session, on a made-up
/// profile (Mac: AIAppCatalogTests.swift, same cases).
/// </summary>
public class AiAppCatalogTests
{
    private static AiFakeHome ClaudeHome()
    {
        var f = new AiFakeHome();
        string garden = f.Folder("code/garden");
        // A normal session with helpers, tool output, undo history and a set-aside copy.
        f.Lines($".claude/projects/-garden/{A}.jsonl", 40_000, Json(new { type = "mode", mode = "x", sessionId = A }), User(A, garden, "first words"),
            Json(new { type = "custom-title", customTitle = "Old name", sessionId = A }), Json(new { type = "custom-title", customTitle = "Water the plants", sessionId = A }));
        f.Lines($".claude/projects/-garden/{A}/subagents/agent-1.jsonl", 60_000);
        f.Lines($".claude/projects/-garden/{A}/subagents/workflows/w/agent-2.jsonl", 9_000);
        f.Lines($".claude/projects/-garden/{A}/tool-results/r.txt", 9_000);
        f.Lines($".claude/projects/-garden/{A}.jsonl.superseded-1", 5_000);
        f.Lines($".claude/file-history/{A}/v1", 9_000);
        f.Lines($".claude/file-history/{Removed}/v1", 9_000);
        f.Lines(".claude/projects/-garden/memory/note.md", 5_000);
        // Started in a worktree of the same project, and no title at all.
        f.Lines($".claude/projects/-garden-wt/{B}.jsonl", 20_000,
            User(B, Path.Combine(garden, ".claude", "worktrees", "one"), "<command-name>x"), User(B, garden, "prune the roses"));
        f.Lines("code/garden/.claude/worktrees/one/big.bin", 50_000);
        // Moved to a folder that no longer exists; the project is only at the end.
        f.Lines($".claude/projects/-x/{C}.jsonl", 0, User(C, garden, "hello"), Json(new { type = "pad", x = new string('p', 200_000) }),
            Json(new { type = "relocated", relocatedCwd = f.At("code/shed"), sessionId = C }));
        // The desktop app's title wins.
        f.Put("AppData/Roaming/Claude/claude-code-sessions/o/p/local_1.json", Json(new { sessionId = "local_1", cliSessionId = C, title = "Build a shed", cwd = garden }));
        f.Lines("AppData/Roaming/Claude/vm_bundles/v.bundle/rootfs.vhdx", 90_000);
        f.Lines("AppData/Roaming/Claude/GPUCache/c", 9_000);
        f.Put(".claude/settings.json");
        return f;
    }

    [Fact]
    public void ClaudeSessionsAreGroupedByTheirRealProject()
    {
        using var f = ClaudeHome();
        var claude = f.App("claude");
        Assert.False(claude.SessionsNotRecognised);
        Assert.Equal(["garden", "shed"], claude.Projects.Select(p => p.Name).Order());

        var garden = claude.Projects.Single(p => p.Name == "garden");
        Assert.Equal(AiProjectPlace.Folder, garden.Place);
        Assert.Equal([A, B], garden.Sessions.Select(s => s.Id).Order());
        Assert.Equal(["Memory", "Worktrees"], garden.Parts.Select(p => p.Name).Order());
        Assert.Equal(CleanupAdvice.Never, garden.Parts.Single(p => p.Name == "Memory").Advice);

        var first = garden.Sessions.Single(s => s.Id == A);
        Assert.Equal("Water the plants", first.Title);   // the last rename wins
        Assert.Equal(2, first.HelperCount);
        Assert.Equal(["Chat", "Helpers", "Set-aside copies", "Tool output", "Undo history"], first.Parts.Select(p => p.Name).Order());
        Assert.NotNull(first.LastUsedUtc);
        Assert.Equal("prune the roses", garden.Sessions.Single(s => s.Id == B).Title);   // a wrapped command is not a title

        var shed = claude.Projects.Single(p => p.Name == "shed");
        Assert.Equal(AiProjectPlace.Missing, shed.Place);
        Assert.Equal("Build a shed", shed.Sessions.Single().Title);
        Assert.Superset(new HashSet<string> { "Virtual machine", "Caches", "Undo history of removed sessions", "Other files" }, claude.Shared.Select(p => p.Name).ToHashSet());
    }

    /// <summary>Every byte once: the app's total is exactly its folders in the scan plus the worktrees it made.</summary>
    [Fact]
    public void TotalsMatchTheScanExactly()
    {
        using var f = ClaudeHome();
        var (tree, root, totals) = f.Scan();
        var index = new TreeIndex(tree, root, totals, f.Home);
        var claude = AiAppCatalog.Build(tree, root, totals, f.Home).Single(a => a.Id == "claude");
        long expected = new[] { ".claude", "AppData/Roaming/Claude", "code/garden/.claude/worktrees" }
            .Sum(p => totals[index.NodeAt(RealPath.Segments(f.At(p)))!.Value]);
        Assert.Equal(expected, claude.Bytes);
        Assert.True(claude.Bytes > 0);
    }

    /// <summary>The Store package holds the same data folder deeper down; nothing is counted twice.</summary>
    [Fact]
    public void TheStorePackageIsReadAndCountedOnce()
    {
        using var f = new AiFakeHome();
        const string data = "AppData/Local/Packages/Claude_abc/LocalCache/Roaming/Claude";
        f.Lines(data + "/vm_bundles/claudevm.bundle/rootfs.vhdx", 90_000);
        f.Lines(data + "/Cache/c", 9_000);
        f.Lines("AppData/Local/Packages/Claude_abc/Settings/settings.dat", 5_000);
        f.Lines("AppData/Local/Packages/Other_abc/x", 5_000);
        f.Put(data + "/claude-code-sessions/o/p/local_1.json", Json(new { cliSessionId = A, title = "Build a shed", cwd = f.Folder("p") }));
        f.Lines($".claude/projects/-p/{A}.jsonl", 0, User(A, f.At("p"), "hi"));
        var (tree, root, totals) = f.Scan();
        var index = new TreeIndex(tree, root, totals, f.Home);
        var claude = AiAppCatalog.Build(tree, root, totals, f.Home).Single(a => a.Id == "claude");
        long expected = new[] { ".claude", "AppData/Local/Packages/Claude_abc" }.Sum(p => totals[index.NodeAt(RealPath.Segments(f.At(p)))!.Value]);
        Assert.Equal(expected, claude.Bytes);
        Assert.Equal("Build a shed", claude.Projects.Single().Sessions.Single().Title);
        Assert.Superset(new HashSet<string> { "Virtual machine", "Caches", "Session list", "App data" }, claude.Shared.Select(p => p.Name).ToHashSet());
    }

    /// <summary>The layout found on a real PC: one folder per package inside Claude-Data, with a note beside it.</summary>
    [Fact]
    public void TheNewerDataFolderIsReadByItsParts()
    {
        using var f = new AiFakeHome();
        const string data = "AppData/Local/Claude-Data/claude_abc";
        f.Put("AppData/Local/Claude-Data/README.txt", "note");
        f.Lines(data + "/vm_bundles/claudevm.bundle/rootfs.vhdx.deltabase.tmp", 90_000);
        f.Lines(data + "/claude-code/2.1.1/claude.exe", 20_000);
        f.Lines(data + "/Code Cache/c", 9_000);
        f.Lines(data + "/logs/main.log", 9_000);
        f.Put(data + "/claude-code-sessions/o/p/local_1.json", Json(new { cliSessionId = A, title = "Build a shed", cwd = f.Folder("p") }));
        f.Lines($".claude/projects/-p/{A}.jsonl", 0, User(A, f.At("p"), "hi"));
        var claude = f.App("claude");
        Assert.Equal("Build a shed", claude.Projects.Single().Sessions.Single().Title);
        Assert.Superset(new HashSet<string> { "Virtual machine", "App versions", "Caches", "Logs", "Session list" }, claude.Shared.Select(p => p.Name).ToHashSet());
        Assert.InRange(claude.Shared.SingleOrDefault(p => p.Name == "Other files")?.Bytes ?? 0, 0, 100);
    }

    [Fact]
    public void AnUnknownFormatShowsSizesAndNoSessions()
    {
        using var f = new AiFakeHome();
        f.Lines($".claude/projects/-p/{A}.jsonl", 30_000, "{\"kind\":\"v9\",\"where\":\"/x\"}");
        var claude = f.App("claude");
        Assert.True(claude.SessionsNotRecognised);
        Assert.Equal(0, claude.SessionCount);
        Assert.Equal("Sessions", claude.Shared[0].Name);
        Assert.True(claude.Bytes > 30_000);
    }

    [Fact]
    public void BrokenFilesDoNotStopTheRest()
    {
        using var f = new AiFakeHome();
        f.Lines($".claude/projects/-p/{A}.jsonl", 0, User(A, f.Folder("p"), "ok"));
        f.Lines($".claude/projects/-p/{B}.jsonl", 0, "{not json \"cwd\"", "\0\u0001");
        f.Folder($".claude/projects/-p/{C}.jsonl");
        var claude = f.App("claude");
        Assert.True(claude.SessionCount >= 2);
        Assert.Equal(["p"], claude.Projects.Select(p => p.Name));   // a file that says nothing belongs with its neighbours
    }

    [Fact]
    public void CodexHelpersGoUnderTheSessionThatStartedThem()
    {
        using var f = new AiFakeHome();
        string kite = f.Folder("code/kite");
        string meta(string id, string? parent) => Json(new { type = "session_meta", payload = new { id, cwd = kite, parent_thread_id = parent } });
        f.Lines($".codex/sessions/2026/12/01/rollout-2026-12-01T10-00-00-{A}.jsonl", 9_000, meta(A, null));
        f.Lines($".codex/sessions/2026/12/01/rollout-2026-12-01T10-01-00-{B}.jsonl", 60_000, meta(B, A));
        f.Lines($".codex/sessions/2026/12/02/rollout-2026-12-02T10-01-00-{C}.jsonl", 9_000, meta(C, B));
        f.Lines(".codex/session_index.jsonl", 0, Json(new { id = A, thread_name = "one" }), Json(new { id = A, thread_name = "Fly a kite" }));
        f.Lines(".codex/state_5.sqlite", 20_000);
        var codex = f.App("codex");
        var session = codex.Projects.Single().Sessions.Single();
        Assert.Equal("Fly a kite", session.Title);
        Assert.Equal(2, session.HelperCount);
        Assert.Equal(["Chat", "Helpers"], session.Parts.Select(p => p.Name).Order());
        Assert.Equal(CleanupAdvice.Never, codex.Shared.Single(p => p.Name == "Databases").Advice);
    }

    /// <summary>Compressed sessions say nothing themselves; Codex's index does.</summary>
    [Fact]
    public void CompressedCodexSessionsUseItsOwnIndex()
    {
        using var f = new AiFakeHome();
        string kite = f.Folder("code/kite");
        foreach (string id in new[] { A, B }) f.Lines($".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-{id}.jsonl.zst", 9_000);
        TestSqlite.Run(f.At(".codex/state_4.sqlite"), "CREATE TABLE threads(id, cwd, title)");
        TestSqlite.Run(f.At(".codex/state_12.sqlite"), $"""
            CREATE TABLE threads(id, cwd, title, name); CREATE TABLE thread_spawn_edges(parent_thread_id, child_thread_id);
            INSERT INTO threads VALUES('{A}', '{kite}', 'long first message', 'Kite tail');
            INSERT INTO threads VALUES('{B}', '{kite}', 'helper', NULL);
            INSERT INTO thread_spawn_edges VALUES('{A}', '{B}');
            """);
        var codex = f.App("codex");
        Assert.False(codex.SessionsNotRecognised);
        Assert.Equal("kite", codex.Projects.Single().Name);
        var session = codex.Projects[0].Sessions.Single();
        Assert.Equal("Kite tail", session.Title);
        Assert.Equal(1, session.HelperCount);
    }

    /// <summary>Reviews Codex runs by itself are not the user's sessions.</summary>
    [Fact]
    public void AutomaticCodexReviewsAreNotListedAsSessions()
    {
        using var f = new AiFakeHome();
        string kite = f.Folder("code/kite");
        foreach (string id in new[] { A, B }) f.Lines($".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-{id}.jsonl.zst", 9_000);
        f.Lines($".codex/sessions/2026/12/01/rollout-2026-12-01T10-00-00-{C}.jsonl", 0,
            Json(new { type = "session_meta", payload = new { id = C, cwd = kite, parent_thread_id = A, source = new { subagent = new { other = "guardian" } } } }));
        TestSqlite.Run(f.At(".codex/state_5.sqlite"), $$$"""
            CREATE TABLE threads(id, cwd, title, name, source);
            INSERT INTO threads VALUES('{{{A}}}', '{{{kite}}}', 'Fly a kite', NULL, 'vscode');
            INSERT INTO threads VALUES('{{{B}}}', '{{{kite}}}', 'Check this command', NULL, '{"subagent":{"other":"guardian"}}');
            """);
        var project = f.App("codex").Projects.Single();
        Assert.Equal("Fly a kite", project.Sessions.Single().Title);
        Assert.Equal(1, project.Sessions[0].HelperCount);
        Assert.Equal("Automatic reviews and helpers", project.Parts.Single().Name);
        Assert.True(project.Bytes >= 18_000, "still counted");
    }

    /// <summary>The way Windows apps write one folder: \\?\, either drive letter case, either separator.</summary>
    [Theory]
    [InlineData(@"C:\code\kite", @"C:\code\kite")]
    [InlineData(@"c:\code\kite\", @"C:\code\kite")]
    [InlineData(@"\\?\C:\code\kite", @"C:\code\kite")]
    [InlineData(@"\\?\UNC\box\share\kite", @"\\box\share\kite")]
    [InlineData(@"C:\code\kite\.claude\worktrees\one", @"C:\code\kite")]
    [InlineData("C:/code/kite/.claude/worktrees/one/deep", "C:/code/kite")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData("/home/me/kite/", "/home/me/kite")]
    public void OneProjectHasOneFolder(string written, string folder) => Assert.Equal(folder, AiPaths.ProjectFolder(written));

    [Fact]
    public void SpellingsOfOneFolderAreOneProject()
    {
        Assert.Equal(AiPaths.Key(@"C:\Code\Kite"), AiPaths.Key("c:/code/kite"));
        Assert.NotEqual(AiPaths.Key("/home/me/Kite"), AiPaths.Key("/home/me/kite"));
        Assert.Equal("kite", new AiProject(@"C:\code\kite", AiProjectPlace.Folder, [], []).Name);
        Assert.Equal("Project not known", new AiProject(null, AiProjectPlace.Unknown, [], []).Name);
        Assert.Equal(AiProjectPlace.Unknown, AiPaths.PlaceOf(@"\\box\share"));
    }

    [Fact]
    public void ReadingADatabaseChangesNothing()
    {
        using var f = new AiFakeHome();
        string path = f.At("a b/ä#1.sqlite");   // needs escaping in the address
        // The -shm index is SQLite's shared lock page, not data.
        string listing() => string.Join("\n", new DirectoryInfo(f.At("a b")).EnumerateFiles().OrderBy(i => i.Name)
            .Select(i => i.Name + (i.Name.EndsWith("-shm") ? "" : $" {i.Length} {i.LastWriteTimeUtc.Ticks}")));
        TestSqlite.Run(path, "PRAGMA journal_mode=WAL; CREATE TABLE t(x); INSERT INTO t VALUES('one')");
        string closed = listing();
        using (var database = ReadOnlyDatabase.Open(path)!)
        {
            Assert.Equal("one", database.Rows("SELECT x FROM t")!.Single()[0]);
            Assert.Null(database.Rows("DELETE FROM t"));
            Assert.Null(database.Rows("INSERT INTO t VALUES('two')"));
            Assert.True(database.Has(["x"], "t"));
            Assert.False(database.Has(["y"], "t"));
            Assert.False(database.Has(["x"], "nope"));
        }
        Assert.Equal(closed, listing());

        // While its app has it open, recent changes are seen too.
        var app = TestSqlite.Run(path, "INSERT INTO t VALUES('fresh')", keepOpen: true);
        string live = listing();
        using (var database = ReadOnlyDatabase.Open(path)!)
            Assert.Equal(["one", "fresh"], database.Rows("SELECT x FROM t")!.Select(r => r[0]));
        Assert.Equal(live, listing());
        TestSqlite.Close(app);

        // A leftover log with no index would need a new file: left alone.
        f.Put("b.sqlite"); f.Put("b.sqlite-wal");
        Assert.Null(ReadOnlyDatabase.Open(f.At("b.sqlite")));
        using (var broken = ReadOnlyDatabase.Open(f.Put("c.sqlite", new string('n', 5_000)))) Assert.Null(broken?.Rows("SELECT 1 FROM t"));
        Assert.Null(ReadOnlyDatabase.Open(f.At("missing.sqlite")));
    }

    [Fact]
    public void DatabaseAddressesAreEscaped()
    {
        Assert.Equal("file:///C:/Users/a%20b/x%231.db", ReadOnlyDatabase.FileAddress(@"C:\Users\a b\x#1.db"));
        Assert.Equal("file:///me/x.db", ReadOnlyDatabase.FileAddress("/me/x.db"));
    }

    /// <summary>SQLite is used in one file, and never through the call that can run anything.</summary>
    [Fact]
    public void OnlyOneFileTalksToSqlite()
    {
        string windows = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var users = new[] { "src", "app" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(windows, d), "*.cs", SearchOption.AllDirectories))
            .Where(p => !p.Split(Path.DirectorySeparatorChar).Any(s => s is "obj" or "bin"))
            .Where(p => File.ReadAllText(p) is var text && (text.Contains("sqlite3_") || text.Contains("winsqlite3"))).ToList();
        Assert.Equal("ReadOnlyDatabase.cs", Path.GetFileName(users.Single()));
        Assert.DoesNotContain("sqlite3_exec", File.ReadAllText(users[0]));
    }

    [Fact]
    public void AScanThatMissesAFolderSaysSo()
    {
        using var f = ClaudeHome();
        var claude = f.Apps(f.At(".claude")).Single(a => a.Id == "claude");
        Assert.Contains(f.At("AppData/Roaming/Claude"), claude.OutsideScan);
        Assert.Equal(3, claude.SessionCount);
    }

    // ---- The ends of a file ----

    [Fact]
    public void OnlyTheEndsOfABigFileAreRead()
    {
        using var f = new AiFakeHome();
        string path = f.Put("big.jsonl", "{\"first\":1}\n" + new string('x', 5_000_000) + "\n{\"last\":1}\n");
        var ends = TranscriptEnds.Open(path)!;
        Assert.Single(ends.Head);
        Assert.Contains(ends.Tail, l => TranscriptEnds.Object(l)?.Child("last") is not null);
        Assert.True(ends.Head.Concat(ends.Tail).Sum(l => l.Length) <= 2 * TranscriptEnds.Window);
    }

    [Fact]
    public void OddFilesAreSafe()
    {
        using var f = new AiFakeHome();
        Assert.Null(TranscriptEnds.Open(f.Folder("folder.jsonl")));
        Assert.Null(TranscriptEnds.Open(f.At("missing.jsonl")));
        Assert.Empty(TranscriptEnds.Open(f.Put("empty.jsonl", ""))!.Head);
        var one = TranscriptEnds.Open(f.Put("oneline.jsonl", new string('a', 300_000)))!;
        Assert.Empty(one.Head.Concat(one.Tail));
        Assert.Equal(2, TranscriptEnds.Open(f.Put("noend.jsonl", "{\"a\":1}\n{\"b\":2}"))!.Head.Count);
        // Its app has it open for writing: still read, and the app isn't blocked.
        using var writing = new FileStream(f.Put("busy.jsonl", "{\"a\":1}\n"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Single(TranscriptEnds.Open(f.At("busy.jsonl"))!.Head);
    }

    // ---- The rules file ----

    [Fact]
    public void TheRulesFileIsComplete()
    {
        var rules = AiAppRule.Load();
        Assert.Equal(["claude", "codex", "cursor"], rules.Select(r => r.Id));
        foreach (var app in rules)
        {
            foreach (string pattern in app.Roots.Concat(app.Parts.Select(p => p.Pattern)).Concat(app.Data).SelectMany(app.Spell))
                Assert.Matches("^(~|%APPDATA%|%LOCALAPPDATA%|%TEMP%)/.+", pattern);
            Assert.All(app.Parts, p => Assert.EndsWith(".", p.Lose));
        }
        // One broken app doesn't take the others with it.
        Assert.Equal(["ok"], AiAppRule.Parse("{\"apps\":[{\"id\":\"bad\"},{\"id\":\"ok\",\"name\":\"OK\",\"roots\":[\"~/.ok\"],\"parts\":[]}]}").Select(r => r.Id));
        Assert.Empty(AiAppRule.Parse("nope"));
    }

    /// <summary>Both apps describe the same AI apps with the same readers, and shared names mean the same thing (#59).</summary>
    [Fact]
    public void TheMacAndWindowsRulesAgree()
    {
        string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        var mac = AiAppRule.Parse(File.ReadAllText(Path.Combine(repo, "Sources", "DiskMapCore", "ai-apps.json")));
        var windows = AiAppRule.Load();
        Assert.Equal(mac.Select(a => (a.Id, a.Name, a.Reader)), windows.Select(a => (a.Id, a.Name, a.Reader)));
        foreach (var (m, w) in mac.Zip(windows))
            foreach (var part in w.Parts.Where(p => m.Parts.Any(q => q.Name == p.Name)))
                Assert.Contains(m.Parts, q => q.Name == part.Name && q.Advice == part.Advice && q.Joins == part.Joins);
    }

    /// <summary>
    /// The readers on your own PC, printing counts only, never a title, name or path (Mac:
    /// scripts/check-ai-apps.sh). Run it when Claude, Codex or Cursor has had a big update:
    /// FREEDISK_AI_CHECK=&lt;file&gt; and <c>dotnet test --filter CountsOnThisPc</c>.
    /// </summary>
    [Fact]
    public async Task CountsOnThisPc()
    {
        if (Environment.GetEnvironmentVariable("FREEDISK_AI_CHECK") is not { Length: > 0 } output) return;
        string home = AiHome.Current.Home;
        var scan = await new ScanEngine().ScanAsync(home, null, CancellationToken.None, false);
        var totals = scan.Tree.RollUpSizes();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var apps = AiAppCatalog.Build(scan.Tree, home, totals);
        var lines = new List<string> { $"grouped in {watch.ElapsedMilliseconds} ms from {scan.Tree.Count:N0} items" };
        foreach (var app in apps)
        {
            var sessions = app.Projects.SelectMany(p => p.Sessions).ToList();
            lines.Add($"{app.Name}: {app.Bytes / 1_000_000} MB, {sessions.Count} sessions, {sessions.Count(s => s.Title is not null)} titled, {app.Projects.Count} projects"
                + $" ({app.Projects.Count(p => p.Place == AiProjectPlace.Missing)} gone, {app.Projects.Count(p => p.Path is null)} not known), recognised {!app.SessionsNotRecognised}, {app.OutsideScan.Count} folders outside");
            lines.AddRange(app.Shared.Concat(app.Projects.SelectMany(p => p.Parts)).GroupBy(p => p.Name).OrderByDescending(g => g.Sum(p => p.Bytes))
                .Select(g => $"   {g.Key}: {g.Sum(p => p.Bytes) / 1_000_000} MB, {g.First().Advice}"));
        }
        var live = ClaudeSessions.WhatIsOpen();
        lines.Add($"open Claude sessions: {live.Ids.Count}, certain {live.IsCertain}");
        foreach (string folder in new[] { "~/.codex/sessions", "%APPDATA%/Cursor/CachedData" })
            lines.Add($"{folder}: {RunningAiApps.Refusal(AiHome.Current.PathOf(folder), AiHome.Current) ?? "its app is closed"}");
        var claude = apps.FirstOrDefault(a => a.Id == "claude")?.Projects.SelectMany(p => p.Sessions).Select(s => ClaudeSessions.FilesOf(s.Id).FirstOrDefault()).OfType<string>() ?? [];
        lines.AddRange(claude.GroupBy(p => CleanupQueue.Refusal(p) ?? "can be added").Select(g => $"Claude {g.Count()}: {g.Key}"));
        var codex = Directory.Exists(AiHome.Current.PathOf("~/.codex/sessions"))
            ? Directory.EnumerateFiles(AiHome.Current.PathOf("~/.codex/sessions"), "rollout-*", SearchOption.AllDirectories) : [];
        lines.AddRange(codex.GroupBy(p => CodexSessions.Refusal(p, AiHome.Current) ?? "can be added").Select(g => $"Codex {g.Count()}: {g.Key}"));
        File.WriteAllLines(output, lines);
    }
}
