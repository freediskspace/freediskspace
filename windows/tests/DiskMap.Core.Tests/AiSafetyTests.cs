using System.Diagnostics;
using DiskMap.Core;
using static DiskMap.Core.Tests.AiFakeHome;

namespace DiskMap.Core.Tests;

/// <summary>
/// Issues #58, #65, #79, #81 — what AI apps can't give back is never staged, an open
/// session never moves, and a Codex chat a fork needs stays (Mac: NeverStageTests,
/// ClaudeSessionCleanupTests, CodexSessionsTests). Made-up profiles only.
/// </summary>
public class AiSafetyTests
{
    private static string? Keeps(AiFakeHome f, string relative) => NeverStage.Keeps(f.At(relative), CleanupQueue.AiAppPlaces, [f.Home]);

    // ---- The never-stage list ----

    [Theory]
    [InlineData(".claude.json", "Claude's settings and sign-in")]
    [InlineData(".claude/.credentials.json", "Claude's settings and sign-in")]
    [InlineData(".claude/settings.local.json", "Claude's settings and sign-in")]
    [InlineData(".claude/CLAUDE.md", "Claude's memory")]
    [InlineData(".claude/projects/-p/memory", "Claude's memory")]
    [InlineData(".claude/projects/-p/memory/note.md", "Claude's memory")]
    [InlineData(".claude/sessions/1.json", "Claude's running sessions and jobs")]
    [InlineData("AppData/Roaming/Claude/config.json", "Claude's settings and sign-in")]
    [InlineData("AppData/Local/Claude-Data/claude_abc/Local State", "Claude's settings, sign-in and Cowork files")]
    [InlineData("AppData/Local/Claude-Data/claude_abc/vm_bundles/claudevm.bundle/rootfs.vhdx", "Claude's settings, sign-in and Cowork files")]
    [InlineData("AppData/Local/Packages/Claude_abc/LocalCache/Roaming/Claude/Network/Cookies", "Claude's settings and sign-in")]
    [InlineData("AppData/Roaming/Claude/vm_bundles/claudevm.bundle/sessiondata.vhdx", "Claude's files inside its virtual machine")]
    [InlineData(".codex/auth.json", "Codex's settings and sign-in")]
    [InlineData(".codex/state_5.sqlite-wal", "Codex's databases")]
    [InlineData(".codex/memories/a.md", "Codex's memory")]
    [InlineData("AppData/Roaming/Cursor/User/globalStorage/state.vscdb", "Cursor's chats and settings database")]
    [InlineData("AppData/Roaming/Code/Backups/x", "VS Code's unsaved files")]
    [InlineData(".gemini/oauth_creds.json", "Gemini's settings and sign-in")]
    [InlineData(".gemini/antigravity/x-oauth-token", "Antigravity's sign-in")]
    [InlineData(".copilot/mcp-config.json", "Copilot's settings and sign-in")]
    [InlineData(".ollama/id_ed25519", "Ollama's sign-in key")]
    [InlineData(".cache/huggingface/token", "Hugging Face's sign-in")]
    public void WhatCannotComeBackIsListed(string relative, string keeps)
    {
        using var f = new AiFakeHome();
        f.Put(relative);
        Assert.Equal(keeps, Keeps(f, relative));
        Assert.Equal(keeps, Keeps(f, relative.ToUpperInvariant()));   // another letter case
        // Every folder above it, up to the profile, holds it.
        for (string? above = relative; above.Contains('/');)
        {
            above = above[..above.LastIndexOf('/')];
            Assert.True(Keeps(f, above) is not null, above);
        }
    }

    [Fact]
    public void WhatCanBeRemovedIsNotListed()
    {
        using var f = new AiFakeHome();
        string[] fine =
        [
            $".claude/projects/-p/{A}.jsonl", $".claude/projects/-p/{A}/subagents/a.jsonl", $".claude/file-history/{A}/v1", $".claude/projects/-old/{B}.jsonl",
            "AppData/Roaming/Claude/vm_bundles/claudevm.bundle/rootfs.vhdx", "AppData/Roaming/Claude/Cache/c", ".codex/sessions/2026/12/20/r.jsonl",
            ".cursor/extensions/e/package.json", "AppData/Roaming/Cursor/CachedData/c", ".ollama/models/blobs/b", ".cache/huggingface/hub/models--a/b",
            "code/app/.claude/settings.json", ".claude.json.old/x",
        ];
        foreach (string path in fine) f.Put(path);
        foreach (string path in fine) Assert.True(Keeps(f, path) is null, path);
        // A folder is refused only while something listed is really in it.
        Assert.Null(Keeps(f, ".claude/projects/-old"));
        Assert.Null(Keeps(f, ".claude/projects"));
        f.Put(".claude/projects/-p/memory/note.md");
        Assert.Null(Keeps(f, ".claude/projects/-old"));
        Assert.Equal("Claude's memory", Keeps(f, ".claude/projects"));
        Assert.Null(Keeps(f, ".ollama/models"));
    }

    private static void Junction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        mklink.WaitForExit();
        Assert.True(Directory.Exists(link), "fixture junction");
    }

    /// <summary>`.claude` kept in a dotfiles folder: both names are protected.</summary>
    [WindowsFact]
    public void AJunctionedFolderIsProtectedUnderBothNames()
    {
        using var f = new AiFakeHome();
        f.Put("dotfiles/claude/CLAUDE.md");
        f.Put($"dotfiles/claude/projects/-p/{A}.jsonl");
        Junction(f.At(".claude"), f.At("dotfiles/claude"));
        Assert.Equal("Claude's memory", Keeps(f, ".claude/CLAUDE.md"));
        Assert.Equal("Claude's memory", Keeps(f, "dotfiles/claude/CLAUDE.md"));
        Assert.Equal("Claude's memory", Keeps(f, "dotfiles/claude"));
        Assert.Null(Keeps(f, $"dotfiles/claude/projects/-p/{A}.jsonl"));
        // The open-session check follows it too.
        f.Folder("dotfiles/claude/sessions");
        f.Open(A);
        Assert.Contains("open in Claude", ClaudeSessions.Refusal(f.At($"dotfiles/claude/projects/-p/{A}.jsonl"), f.Home));
    }

    /// <summary>The real profile's own list, asked only: nothing is staged and nothing is read but names.</summary>
    [WindowsFact]
    public void TheRealProfileIsCovered()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string path in new[] { @"\.claude.json", @"\.claude\CLAUDE.md", @"\.codex\auth.json", @"\AppData\Roaming\Cursor\User\globalStorage\state.vscdb" })
        {
            Assert.True(CleanupQueue.IsExcludedPath(home + path), path);
            Assert.False(CleanupQueue.IsRegenerable(home + path), path);
            Assert.StartsWith("Holds ", CleanupQueue.Refusal(home + path));
            Assert.False(new CleanupQueue().Stage(home + path, 1, "test"));
        }
        Assert.False(CleanupQueue.IsRegenerable(home + $@"\.claude\projects\-p\{A}.jsonl"));
        Assert.False(CleanupQueue.IsRegenerable(home + $@"\.codex\sessions\2026\node_modules"));
    }

    // ---- Open Claude sessions ----

    [Fact]
    public void ASessionsFilesAreAllOfItsFiles()
    {
        using var f = new AiFakeHome();
        f.Session(A); f.Session(B);
        f.Put(".claude/projects/-p/memory/note.md");
        var files = ClaudeSessions.FilesOf(A, f.Home);
        Assert.Equal(6, files.Count);
        Assert.EndsWith(A + ".jsonl", files[0]);   // the conversation comes first
        Assert.DoesNotContain(files, p => p.Contains("memory") || p.Contains(B));
        Assert.Empty(ClaudeSessions.FilesOf("../..", f.Home));
    }

    [Fact]
    public void AnOpenSessionIsRefusedFromAnyPage()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A); f.Session(B);
        string? answer(string path) => ClaudeSessions.Refusal(f.At(path), f.Home);
        Assert.Null(answer($".claude/projects/-p/{A}.jsonl"));
        f.Open(A);
        Assert.Equal([A], ClaudeSessions.WhatIsOpen(f.Home).Ids);
        foreach (string path in new[] { $".claude/projects/-p/{A}.jsonl", $".claude/projects/-p/{A}/subagents", $".claude/file-history/{A}/v1" })
            Assert.Equal("This session is open in Claude. Close it first.", answer(path));
        foreach (string path in new[] { ".claude/projects/-p", ".claude/projects", ".claude/file-history", ".CLAUDE/Projects" })
            Assert.Equal("Holds a session that is open in Claude. Close it first.", answer(path));
        foreach (string path in new[] { $".claude/projects/-p/{B}.jsonl", ".claude/cache", "Downloads/x" }) Assert.Null(answer(path));
    }

    [Fact]
    public void StaleAndUnclearFiles()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A);
        // Left by a crash: no such process, or the number belongs to another one now.
        f.Open(A, pid: 99_999_999);
        f.Open(A, startedUtc: DateTime.UtcNow.AddDays(-10));
        Assert.True(ClaudeSessions.WhatIsOpen(f.Home).SameAs(ClaudeSessions.Live.Nothing));
        // Windows' own form of the start time.
        var mine = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        Assert.True(ClaudeSessions.IsRunning(Environment.ProcessId, mine.ToFileTimeUtc().ToString(), DateTime.UtcNow));
        Assert.False(ClaudeSessions.IsRunning(Environment.ProcessId, mine.AddHours(-3).ToFileTimeUtc().ToString(), DateTime.UtcNow));
        // Written before the process with that number even started.
        Assert.False(ClaudeSessions.IsRunning(Environment.ProcessId, null, DateTime.UtcNow.AddDays(-10)));
        Assert.True(ClaudeSessions.IsRunning(Environment.ProcessId, "something new", DateTime.UtcNow));
        // A running process whose file can't be read: not sure, so no.
        f.Put($".claude/sessions/{Environment.ProcessId}.json", "{half", ageSeconds: 0);
        Assert.False(ClaudeSessions.WhatIsOpen(f.Home).IsCertain);
        Assert.Contains("can’t tell", ClaudeSessions.Refusal(f.At($".claude/projects/-p/{A}.jsonl"), f.Home));
    }

    [Fact]
    public void ASessionThatJustChangedWaits()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Put($".claude/projects/-p/{A}.jsonl", "x", ageSeconds: 20);
        f.Put($".claude/file-history/{A}/v1");
        Assert.Contains("changed a moment ago", ClaudeSessions.Refusal(f.At($".claude/file-history/{A}"), f.Home));
        f.Put($".claude/projects/-p/{A}.jsonl", "x", ageSeconds: 300);
        Assert.Null(ClaudeSessions.Refusal(f.At($".claude/file-history/{A}"), f.Home));
    }

    /// <summary>Connection keys sit beside those files: only .json ones are opened.</summary>
    [Fact]
    public void KeysAreNeverOpened()
    {
        using var f = new AiFakeHome().NothingOpen();
        string key = f.Put($".claude/sessions/{Environment.ProcessId}.key", "secret", ageSeconds: 0);
        using var held = new FileStream(key, FileMode.Open, FileAccess.ReadWrite, FileShare.None);   // opening it would throw
        Assert.True(ClaudeSessions.WhatIsOpen(f.Home).SameAs(ClaudeSessions.Live.Nothing));
    }

    // ---- Codex and Cursor ----

    [Fact]
    public void CodexAndCursorFilesWaitUntilTheAppIsClosed()
    {
        using var f = new AiFakeHome();
        const string codex = @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1_x64__2p2nqsd0c76g0\app\Codex.exe", cursor = @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe";
        const string service = @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1_x64__2p2nqsd0c76g0\app\resources\codex-windows-sandbox-service.exe";
        string? answer(string path, params string[]? running) => RunningAiApps.Refusal(f.At(path), f.Home, () => running);
        foreach (string path in new[] { ".codex/sessions", ".codex/sessions/2026/12/01/r.jsonl", "AppData/Roaming/Codex/x", "AppData/Local/Packages/OpenAI.Codex_abc/LocalCache" })
        {
            Assert.Equal("Codex is open. Quit it first.", answer(path, codex));
            Assert.NotNull(answer(path, @"C:\Users\me\AppData\Roaming\npm\codex.exe"));
            Assert.NotNull(answer(path, "ChatGPT"));   // Windows gave only its name
            Assert.Null(answer(path, cursor, @"C:\Windows\explorer.exe"));
            Assert.Contains("can’t tell", answer(path, null));
            // Its service starts with Windows and runs while Codex is closed; with the app open it's still open.
            Assert.Null(answer(path, service));
            Assert.Equal("Codex is open. Quit it first.", answer(path, service, codex));
        }
        foreach (string path in new[] { ".cursor/extensions", "AppData/Roaming/Cursor/CachedData", ".CURSOR/projects" })
        {
            Assert.Equal("Cursor is open. Quit it first.", answer(path, cursor));
            Assert.Null(answer(path, codex));
        }
        foreach (string path in new[] { "Downloads/codex", ".codexx/a", "code/app/.cursor/rules" }) Assert.Null(answer(path, codex, cursor));
        Assert.NotEmpty(RunningAiApps.ProgramPaths()!);
    }

    // ---- Codex forks ----

    /// <summary>An id as Codex makes them: the time first.</summary>
    private static string Id(int day, int n)
    {
        string time = (1_790_000_000_000 + day * 86_400_000L).ToString("x12");
        return $"{time[..8]}-{time[8..]}-7000-8000-{n:D12}";
    }

    private static string Place(string id, string folder = "sessions/2026/12/20", bool compressed = false) =>
        $".codex/{folder}/rollout-2026-12-20T10-00-00-{id}.jsonl{(compressed ? ".zst" : "")}";

    private static string Chat(AiFakeHome f, string id, string? of = null, string folder = "sessions/2026/12/20", int instructions = 30_000) =>
        f.Put(Place(id, folder), Json(new
        {
            type = "session_meta",
            payload = new
            {
                id, cwd = "/p", base_instructions = new { text = new string('i', instructions) }, forked_from_id = of,
                history_base = of is null ? null : new { thread_id = of, end_ordinal_exclusive = 20, end_byte_offset = 9 },
            },
        }) + "\n" + Json(new { type = "event_msg", payload = new { history_base = new { thread_id = "not the first line" } } }) + "\n");

    private static readonly string One = Id(10, 1), Two = Id(10, 2), Three = Id(10, 3), Alone = Id(10, 4);

    [Fact]
    public void AChatWithAForkStaysAndTheLastForkCanGo()
    {
        using var f = new AiFakeHome();
        string first = Chat(f, One), second = Chat(f, Two, of: One), third = Chat(f, Three, of: Two), alone = Chat(f, Alone);
        Assert.Equal(CodexSessions.Needed, CodexSessions.Refusal(first, f.Home));
        Assert.Equal(CodexSessions.Needed, CodexSessions.Refusal(second, f.Home));
        Assert.Null(CodexSessions.Refusal(third, f.Home));
        Assert.Null(CodexSessions.Refusal(alone, f.Home));
        File.Delete(third);
        Assert.Null(CodexSessions.Refusal(second, f.Home));
        File.Delete(second);
        Assert.Null(CodexSessions.Refusal(first, f.Home));
    }

    [Fact]
    public void FoldersCountWhatStaysBehind()
    {
        using var f = new AiFakeHome();
        string? answer(string path) => CodexSessions.Refusal(f.At(path), f.Home);
        Chat(f, One, folder: "sessions/2026/12/19");
        Chat(f, Two, of: One);
        Assert.Equal(CodexSessions.Needed, answer(".codex/sessions/2026/12/19"));
        Chat(f, Alone, folder: "sessions/2026/12/19");
        Assert.Equal(CodexSessions.NeededInside, answer(".codex/sessions/2026/12/19"));
        Assert.Null(answer(".codex/sessions/2026/12"));   // both go together
        Assert.Null(answer(".codex/sessions"));
        Chat(f, Three, of: Alone, folder: "archived_sessions");
        Assert.Equal(CodexSessions.NeededInside, answer(".codex/sessions"));
        foreach (string path in new[] { "Downloads/x", ".codex/cache", ".codexx/sessions" }) Assert.Null(answer(path));
    }

    /// <summary>Older files are compressed and Windows can't read those.</summary>
    [Fact]
    public void ACompressedChatCountsUnlessItIsOlder()
    {
        using var f = new AiFakeHome();
        string chat = Chat(f, One);
        string older = f.Put(Place(Id(8, 5), compressed: true));
        Assert.Null(CodexSessions.Refusal(chat, f.Home));
        string newer = f.Put(Place(Id(12, 6), compressed: true));
        Assert.Equal(CodexSessions.Unclear, CodexSessions.Refusal(chat, f.Home));
        Assert.Equal(CodexSessions.Unclear, CodexSessions.Refusal(older, f.Home));
        Assert.Null(CodexSessions.Refusal(newer, f.Home));
        Chat(f, Two, of: One);
        Assert.Equal(CodexSessions.Needed, CodexSessions.Refusal(chat, f.Home));   // the certain answer wins
    }

    [Fact]
    public void OddFirstLines()
    {
        using var f = new AiFakeHome();
        string chat = Chat(f, One);
        f.Put(Place(Three), "");
        Assert.Null(CodexSessions.Refusal(chat, f.Home));
        foreach (string text in new[] { "{\"type\":\"something_new\"}\n", "{\"type\":\"session_meta\",\"payload\":{\"history_base\":\"x\"", "half a li",
                     "{\"type\":\"session_meta\",\"payload\":{\"history_base\":{\"file\":\"x\"}}}\n", new string('x', CodexSessions.LongestLine + 100_000) })
        {
            f.Put(Place(Three), text);
            Assert.Equal(CodexSessions.Unclear, CodexSessions.Refusal(chat, f.Home));
        }
        Chat(f, Three, of: One, instructions: 200_000);   // longer than one read
        Assert.Equal(CodexSessions.Needed, CodexSessions.Refusal(chat, f.Home));
        // An id that doesn't hold a time can't be ruled out.
        File.Delete(f.At(Place(Three)));
        f.Put(Place(A, compressed: true));
        Assert.Equal(CodexSessions.Unclear, CodexSessions.Refusal(chat, f.Home));
        Assert.Null(CodexSessions.Started(A));
        Assert.Equal(1_790_000_000, CodexSessions.Started(Id(0, 1))!.Value.ToUnixTimeSeconds());
    }
}

/// <summary>A Claude session in the basket: one entry, all parts or none. Alone: commits write the shared Put Back record.</summary>
[Collection("ProcessEnvironment")]
public class AiSessionCleanupTests
{
    private static string? Stage(CleanupQueue queue, AiFakeHome f, string id) =>
        queue.StageGroup(new CleanupQueue.Group("Private words", $"Claude session {id[..8]}", "n"),
            ClaudeSessions.FilesOf(id, f.Home).Select(p => (p, 10L)).ToList(), "Claude sessions");

    /// <summary>A folder that stands in for the bin, which can refuse one part.</summary>
    private static CleanupQueue.Mover FakeBin(AiFakeHome f, string? refuse = null, bool canReturn = true)
    {
        var bin = new Dictionary<string, RecycleBinStore.Entry>(StringComparer.OrdinalIgnoreCase);
        static void move(string from, string to) { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); }
        return new CleanupQueue.Mover(
            path =>
            {
                if (refuse is not null && path.Contains(refuse)) return new DiskMap.Core.Native.RecycleRefusedException(path);
                string to = Path.Combine(f.Folder("bin"), "$R" + Guid.NewGuid().ToString("N"));
                move(path, to);
                bin[RecycleBinStore.Normalize(path)] = new RecycleBinStore.Entry(path, to, to + "i", 1, 1);
                return null;
            },
            (paths, _) => paths.Where(p => bin.ContainsKey(p)).ToDictionary(p => p, p => bin[p], StringComparer.OrdinalIgnoreCase),
            record =>
            {
                if (!canReturn) return new PutBackReport([], []);
                foreach (var item in record.Items) move(item.TrashedPath, item.OriginalPath);
                return new PutBackReport(record.Items, []);
            });
    }

    [WindowsFact]
    public void ASessionMovesAndComesBackWhole()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A); f.Session(B);
        var files = ClaudeSessions.FilesOf(A, f.Home);
        var queue = new CleanupQueue(f.Home);
        // Added by itself earlier, from Biggest files: it joins the session.
        Assert.True(queue.Stage(files[0], 1, "Biggest file"));
        Assert.True(queue.Stage(f.At($".claude/projects/-p/{A}/subagents/agent-1.jsonl"), 1, "Biggest file"));
        Assert.Null(Stage(queue, f, A));
        Assert.Equal("Already in the basket", Stage(queue, f, A));
        Assert.Equal(6, queue.AllItems().Count);
        Assert.Equal("Private words", CleanupQueue.Entries(queue.AllItems()).Single().Group!.Title);

        // The real Recycle Bin, with invented files.
        var report = queue.Commit();
        Assert.All(report.Entries, e => Assert.Null(e.Error));
        Assert.Empty(queue.AllItems());
        Assert.Empty(ClaudeSessions.FilesOf(A, f.Home));
        Assert.Equal(6, ClaudeSessions.FilesOf(B, f.Home).Count);

        var record = CleanupRecord.Load()!;
        Assert.Equal($"Claude session {A[..8]}", record.Rows.Single().Name);
        Assert.Equal(6, record.Items.Count);
        Assert.DoesNotContain("Private words", File.ReadAllText(CleanupRecord.DefaultPath()));
        Assert.DoesNotContain("Private words", File.ReadAllText(CleanupHistory.DefaultPath()));

        Assert.Empty(PutBack.Run(record).Skipped);
        Assert.Equal(files, ClaudeSessions.FilesOf(A, f.Home));
        Assert.Equal("chat " + A, File.ReadAllText(files[0]));
    }

    [WindowsFact]
    public void OnePartThatCannotMoveKeepsThemAll()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A);
        var files = ClaudeSessions.FilesOf(A, f.Home);
        var queue = new CleanupQueue(f.Home);
        Assert.Null(Stage(queue, f, A));
        // Too big for the bin: never a permanent delete instead.
        var report = queue.Commit(null, null, FakeBin(f, refuse: "file-history"));
        Assert.All(report.Entries, e => Assert.Contains("nothing was", e.Error!.Message));
        Assert.DoesNotContain(report.Entries, e => e.Error is DiskMap.Core.Native.RecycleRefusedException);
        Assert.Equal(files, ClaudeSessions.FilesOf(A, f.Home));
        Assert.Equal(6, queue.AllItems().Count);
        var deleted = queue.DeletePermanently(queue.AllItems().Select(i => i.Id).ToList());
        Assert.All(deleted.Entries, e => Assert.NotNull(e.Error));
        Assert.Equal(files, ClaudeSessions.FilesOf(A, f.Home));
    }

    [WindowsFact]
    public void PartsThatCannotComeBackStayInTheRecord()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A);
        var queue = new CleanupQueue(f.Home);
        Assert.Null(Stage(queue, f, A));
        var report = queue.Commit(null, null, FakeBin(f, refuse: "session-env", canReturn: false));
        int moved = report.Entries.Count(e => e.Error is null);
        Assert.InRange(moved, 1, 5);
        Assert.Equal(moved, CleanupRecord.Load()!.Items.Count);   // the way back isn't lost
        Assert.Contains("only part of it was", report.Entries.First(e => e.Error is not null).Error!.Message);
    }

    [WindowsFact]
    public void ASessionOpenedAfterAddingStays()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A); f.Session(B);
        var queue = new CleanupQueue(f.Home);
        Assert.Null(Stage(queue, f, A));
        Assert.True(queue.Stage(f.At($".claude/projects/-p/{B}.jsonl"), 1, "Biggest file"));
        f.Open(A);
        // B's file by itself, opened too.
        f.Put(".claude/sessions/note.json", Json(new { pid = Environment.ProcessId, sessionId = B }), ageSeconds: 0);
        var report = queue.Commit(null, null, FakeBin(f));
        Assert.All(report.Entries, e => Assert.Equal("This session is open in Claude. Close it first.", e.Error!.Message));
        Assert.Equal(6, ClaudeSessions.FilesOf(A, f.Home).Count);
        Assert.Contains("open in Claude", new CleanupQueue(f.Home).StageGroup(new("t", "n", "n"), [(f.At($".claude/projects/-p/{A}.jsonl"), 1)], "r"));
    }

    [WindowsFact]
    public void OnlyWhatWasConfirmedMovesAndOnePartTakesOutAll()
    {
        using var f = new AiFakeHome().NothingOpen();
        f.Session(A); f.Session(B);
        var queue = new CleanupQueue(f.Home);
        Assert.Null(Stage(queue, f, A));
        var confirmed = queue.AllItems().Select(i => i.Id).ToHashSet();
        Assert.Null(Stage(queue, f, B));
        queue.Commit(null, confirmed, FakeBin(f));
        Assert.Empty(ClaudeSessions.FilesOf(A, f.Home));
        Assert.Equal(6, ClaudeSessions.FilesOf(B, f.Home).Count);
        Assert.Equal(6, queue.AllItems().Count);
        queue.Unstage(queue.AllItems()[3].Id);
        Assert.Empty(queue.AllItems());
        Assert.Contains("no longer there", Stage(queue, f, A));
    }

    [Fact]
    public void RecordsOfOlderVersionsStillLoadAndACrashIsAdopted()
    {
        using var f = new AiFakeHome();
        string path = f.Put("last.json", "{\"Date\":\"2026-10-01T10:00:00+00:00\",\"Items\":[{\"OriginalPath\":\"/a/b.zip\",\"TrashedPath\":\"/t/b.zip\",\"Bytes\":3}]}");
        var old = CleanupRecord.Load(path)!;
        Assert.Equal("b.zip", old.Rows.Single().Name);

        var record = new CleanupRecord(DateTimeOffset.Now, [new("/a/1", "/t/1", 5, "Claude session x"), new("/a/2", "/t/2", 1), new("/a/3", "/t/3", 7, "Claude session x")]);
        record.Save(path);
        record = CleanupRecord.Load(path)!;
        Assert.Equal([("Claude session x", 12L), ("2", 1L)], record.Rows.Select(r => (r.Name, r.Bytes)));
        Assert.DoesNotContain("Rows", File.ReadAllText(path));

        var history = new CleanupHistory();
        Assert.True(history.Adopt(record));
        Assert.False(history.Adopt(record));
        var row = record.Rows[0];
        Assert.Equal(CleanupHistory.ItemState.InTrash, CleanupHistory.State(row, history.Entries[0], p => p == "/t/3"));
        history.MarkRestored(row.Items, 1);
        Assert.Equal(CleanupHistory.ItemState.PutBack, CleanupHistory.State(row, history.Entries[0], _ => false));
    }
}
