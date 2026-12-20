import Foundation
import SQLite3
import Testing
@testable import DiskMapCore

/// Issues #59, #61, #62, #66, #69 — AI apps by project and session, on a fake
/// home with invented sessions. Every name, id and title here is made up.
@Suite("AI apps")
struct AIAppCatalogTests {

    final class FakeHome {
        let base: URL
        var home: String { base.appendingPathComponent("me").path }
        init() throws {
            // The real path: /var is a link, and the scan reports real paths.
            let temp = URL(fileURLWithPath: NeverStage.realPath(NSTemporaryDirectory() + "x")).deletingLastPathComponent()
            base = temp.appendingPathComponent("diskmap-ai-\(UUID().uuidString)")
            try FileManager.default.createDirectory(atPath: home, withIntermediateDirectories: true)
        }
        deinit { try? FileManager.default.removeItem(at: base) }

        func put(_ rel: String, _ lines: [String] = ["x"], pad: Int = 0) throws {
            let url = URL(fileURLWithPath: home + "/" + rel)
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            var text = lines.joined(separator: "\n") + "\n"
            if pad > 0 { text += "{\"type\":\"pad\",\"x\":\"" + String(repeating: "p", count: pad) + "\"}\n" }
            try Data(text.utf8).write(to: url)
        }
        func folder(_ rel: String) throws {
            try FileManager.default.createDirectory(atPath: home + "/" + rel, withIntermediateDirectories: true)
        }

        func apps(root: String? = nil) async -> [AIAppStorage] {
            let url = URL(fileURLWithPath: root ?? home)
            let tree = await ScanEngine().scan(root: url).tree
            return AIAppCatalog.build(tree: tree, root: url, totals: tree.rollUpSizes(), home: home)
        }
        func app(_ id: String) async throws -> AIAppStorage { try #require(await apps().first { $0.id == id }) }
    }

    static let a = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa"
    static let b = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb"
    static let c = "cccccccc-3333-4333-8333-cccccccccccc"
    static let gone = "dddddddd-4444-4444-8444-dddddddddddd"

    static func user(_ id: String, cwd: String, _ text: String) -> String {
        "{\"type\":\"user\",\"sessionId\":\"\(id)\",\"cwd\":\"\(cwd)\",\"message\":{\"role\":\"user\",\"content\":\"\(text)\"}}"
    }

    func claudeHome() throws -> FakeHome {
        let f = try FakeHome()
        try f.folder("code/garden")
        let garden = f.home + "/code/garden"
        // A normal session with helpers, tool output, undo history and a set-aside copy.
        try f.put(".claude/projects/-garden/\(Self.a).jsonl",
                  ["{\"type\":\"mode\",\"mode\":\"x\",\"sessionId\":\"\(Self.a)\"}", Self.user(Self.a, cwd: garden, "first words"),
                   "{\"type\":\"custom-title\",\"customTitle\":\"Old name\",\"sessionId\":\"\(Self.a)\"}",
                   "{\"type\":\"custom-title\",\"customTitle\":\"Water the plants\",\"sessionId\":\"\(Self.a)\"}"], pad: 40_000)
        try f.put(".claude/projects/-garden/\(Self.a)/subagents/agent-1.jsonl", pad: 60_000)
        try f.put(".claude/projects/-garden/\(Self.a)/subagents/workflows/w/agent-2.jsonl", pad: 9_000)
        try f.put(".claude/projects/-garden/\(Self.a)/tool-results/r.txt", pad: 9_000)
        try f.put(".claude/projects/-garden/\(Self.a).jsonl.superseded-1", pad: 5_000)
        try f.put(".claude/file-history/\(Self.a)/v1", pad: 9_000)
        try f.put(".claude/file-history/\(Self.gone)/v1", pad: 9_000)
        try f.put(".claude/projects/-garden/memory/note.md", pad: 5_000)
        // Started in a worktree of the same project, and no title at all.
        try f.put(".claude/projects/-garden-wt/\(Self.b).jsonl",
                  [Self.user(Self.b, cwd: garden + "/.claude/worktrees/one", "<command-name>x"), Self.user(Self.b, cwd: garden, "prune the roses")], pad: 20_000)
        try f.put("code/garden/.claude/worktrees/one/big.bin", pad: 50_000)
        // Moved to a folder that no longer exists; the project is only at the end.
        try f.put(".claude/projects/-x/\(Self.c).jsonl",
                  [Self.user(Self.c, cwd: garden, "hello"), "{\"type\":\"pad\",\"x\":\"\(String(repeating: "p", count: 200_000))\"}",
                   "{\"type\":\"relocated\",\"relocatedCwd\":\"\(f.home)/code/shed\",\"sessionId\":\"\(Self.c)\"}"])
        // The desktop app's title wins.
        try f.put("Library/Application Support/Claude/claude-code-sessions/o/p/local_1.json",
                  ["{\"sessionId\":\"local_1\",\"cliSessionId\":\"\(Self.c)\",\"title\":\"Build a shed\",\"cwd\":\"\(garden)\"}"])
        try f.put("Library/Application Support/Claude/vm_bundles/v.bundle/rootfs.img", pad: 90_000)
        try f.put("Library/Application Support/Claude/GPUCache/c", pad: 9_000)
        try f.put(".claude/settings.json")
        return f
    }

    @Test func claudeSessionsAreGroupedByTheirRealProject() async throws {
        let f = try claudeHome()
        let claude = try await f.app("claude")
        #expect(!claude.sessionsNotRecognised)
        #expect(Set(claude.projects.map(\.name)) == ["garden", "shed"])

        let garden = try #require(claude.projects.first { $0.name == "garden" })
        #expect(garden.place == .folder)
        #expect(Set(garden.sessions.map(\.id)) == [Self.a, Self.b])
        #expect(Set(garden.parts.map(\.name)) == ["Memory", "Worktrees"])
        #expect(garden.parts.first { $0.name == "Memory" }?.advice == .never)

        let first = try #require(garden.sessions.first { $0.id == Self.a })
        #expect(first.title == "Water the plants", "the last rename wins")
        #expect(first.helperCount == 2)
        #expect(Set(first.parts.map(\.name)) == ["Chat", "Helpers", "Tool output", "Undo history", "Set-aside copies"])
        #expect(first.lastUsed != nil)
        #expect(garden.sessions.first { $0.id == Self.b }?.title == "prune the roses", "a wrapped command is not a title")

        let shed = try #require(claude.projects.first { $0.name == "shed" })
        #expect(shed.place == .missing)
        #expect(shed.sessions.first?.title == "Build a shed")

        let shared = Set(claude.shared.map(\.name))
        #expect(shared.isSuperset(of: ["Virtual machine", "Caches", "Session list", "Undo history of removed sessions", "Other files"]))
    }

    /// Every byte once: the app's total is exactly its folders in the scan
    /// plus the worktrees it made in projects, and no file appears twice.
    @Test func totalsMatchTheScanExactly() async throws {
        let f = try claudeHome()
        let root = URL(fileURLWithPath: f.home)
        let tree = await ScanEngine().scan(root: root).tree
        let totals = tree.rollUpSizes()
        let index = TreeIndex(tree: tree, root: root, totals: totals, home: f.home)
        let claude = try #require(AIAppCatalog.build(tree: tree, root: root, totals: totals, home: f.home).first { $0.id == "claude" })
        let expected = [".claude", "Library/Application Support/Claude", "code/garden/.claude/worktrees"]
            .compactMap { index.node(atPath: f.home + "/" + $0) }.reduce(Int64(0)) { $0 + totals[Int($1)] }
        #expect(claude.bytes == expected)
        #expect(claude.bytes > 0)
    }

    @Test func anUnknownFormatShowsSizesAndNoSessions() async throws {
        let f = try FakeHome()
        try f.put(".claude/projects/-p/\(Self.a).jsonl", ["{\"kind\":\"v9\",\"where\":\"/x\"}"], pad: 30_000)
        let claude = try await f.app("claude")
        #expect(claude.sessionsNotRecognised)
        #expect(claude.sessionCount == 0)
        #expect(claude.shared.first?.name == "Sessions")
        #expect(claude.bytes > 30_000)
    }

    @Test func brokenFilesDoNotStopTheRest() async throws {
        let f = try FakeHome()
        try f.folder("p")
        try f.put(".claude/projects/-p/\(Self.a).jsonl", [Self.user(Self.a, cwd: f.home + "/p", "ok")])
        try f.put(".claude/projects/-p/\(Self.b).jsonl", ["{not json \"cwd\"", "\u{0}\u{1}"])
        try f.folder(".claude/projects/-p/\(Self.c).jsonl")
        let claude = try await f.app("claude")
        #expect(claude.sessionCount >= 2)
        #expect(claude.projects.map(\.name) == ["p"], "a file that says nothing belongs with its neighbours")
    }

    @Test func codexHelpersGoUnderTheSessionThatStartedThem() async throws {
        let f = try FakeHome()
        try f.folder("code/kite")
        func meta(_ id: String, parent: String?) -> String {
            let up = parent.map { ",\"parent_thread_id\":\"\($0)\"" } ?? ""
            return "{\"type\":\"session_meta\",\"payload\":{\"id\":\"\(id)\",\"cwd\":\"\(f.home)/code/kite\"\(up)}}"
        }
        try f.put(".codex/sessions/2026/12/01/rollout-2026-12-01T10-00-00-\(Self.a).jsonl", [meta(Self.a, parent: nil)], pad: 9_000)
        try f.put(".codex/sessions/2026/12/01/rollout-2026-12-01T10-01-00-\(Self.b).jsonl", [meta(Self.b, parent: Self.a)], pad: 60_000)
        try f.put(".codex/sessions/2026/12/02/rollout-2026-12-02T10-01-00-\(Self.c).jsonl", [meta(Self.c, parent: Self.b)], pad: 9_000)
        try f.put(".codex/session_index.jsonl", ["{\"id\":\"\(Self.a)\",\"thread_name\":\"one\"}", "{\"id\":\"\(Self.a)\",\"thread_name\":\"Fly a kite\"}"])
        try f.put(".codex/state_5.sqlite", pad: 20_000)
        let codex = try await f.app("codex")
        #expect(codex.sessionCount == 1)
        let session = try #require(codex.projects.first?.sessions.first)
        #expect(session.title == "Fly a kite")
        #expect(session.helperCount == 2)
        #expect(Set(session.parts.map(\.name)) == ["Chat", "Helpers"])
        #expect(codex.shared.first { $0.name == "Databases" }?.advice == .never)
    }

    private func sql(_ path: String, _ statements: String, keepOpen: Bool = false) -> OpaquePointer? {
        var handle: OpaquePointer?
        #expect(sqlite3_open(path, &handle) == SQLITE_OK)
        #expect(sqlite3_exec(handle, statements, nil, nil, nil) == SQLITE_OK)
        if keepOpen { return handle }
        sqlite3_close(handle)
        return nil
    }

    /// Compressed sessions say nothing themselves; Codex's index does.
    @Test func compressedCodexSessionsUseItsOwnIndex() async throws {
        let f = try FakeHome()
        try f.folder("code/kite")
        try f.put(".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-\(Self.a).jsonl.zst", pad: 9_000)
        try f.put(".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-\(Self.b).jsonl.zst", pad: 9_000)
        _ = sql(f.home + "/.codex/state_4.sqlite", "CREATE TABLE threads(id, cwd, title)")
        _ = sql(f.home + "/.codex/state_12.sqlite", """
            CREATE TABLE threads(id, cwd, title, name); CREATE TABLE thread_spawn_edges(parent_thread_id, child_thread_id);
            INSERT INTO threads VALUES('\(Self.a)', '\(f.home)/code/kite', 'long first message', 'Kite tail');
            INSERT INTO threads VALUES('\(Self.b)', '\(f.home)/code/kite', 'helper', NULL);
            INSERT INTO thread_spawn_edges VALUES('\(Self.a)', '\(Self.b)');
            """)
        let codex = try await f.app("codex")
        #expect(!codex.sessionsNotRecognised)
        #expect(codex.projects.map(\.name) == ["kite"])
        #expect(codex.projects.first?.sessions.map(\.title) == ["Kite tail"])
        #expect(codex.projects.first?.sessions.first?.helperCount == 1)
    }

    /// Reviews Codex runs by itself are not the user's sessions. Newer files
    /// name the chat they belong to; older compressed ones don't.
    @Test func automaticCodexReviewsAreNotListedAsSessions() async throws {
        let f = try FakeHome()
        try f.folder("code/kite")
        try f.put(".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-\(Self.a).jsonl.zst", pad: 9_000)
        try f.put(".codex/sessions/2026/11/01/rollout-2026-11-01T10-00-00-\(Self.b).jsonl.zst", pad: 9_000)
        try f.put(".codex/sessions/2026/12/01/rollout-2026-12-01T10-00-00-\(Self.c).jsonl",
                  ["{\"type\":\"session_meta\",\"payload\":{\"id\":\"\(Self.c)\",\"cwd\":\"\(f.home)/code/kite\",\"parent_thread_id\":\"\(Self.a)\",\"source\":{\"subagent\":{\"other\":\"guardian\"}}}}"])
        _ = sql(f.home + "/.codex/state_5.sqlite", """
            CREATE TABLE threads(id, cwd, title, name, source);
            INSERT INTO threads VALUES('\(Self.a)', '\(f.home)/code/kite', 'Fly a kite', NULL, 'vscode');
            INSERT INTO threads VALUES('\(Self.b)', '\(f.home)/code/kite', 'Check this command', NULL, '{"subagent":{"other":"guardian"}}');
            """)
        let codex = try await f.app("codex")
        let kite = try #require(codex.projects.first)
        #expect(kite.sessions.map(\.title) == ["Fly a kite"])
        #expect(kite.sessions.first?.helperCount == 1)
        #expect(kite.parts.map(\.name) == ["Automatic reviews and helpers"])
        let index = kite.bytes
        #expect(index >= 18_000, "still counted")
    }

    @Test func readingADatabaseChangesNothing() throws {
        let f = try FakeHome()
        let path = f.home + "/a.sqlite"
        func listing() throws -> [String: String] {
            var out: [String: String] = [:]
            for name in try FileManager.default.contentsOfDirectory(atPath: f.home) {
                var info = stat()
                lstat(f.home + "/" + name, &info)
                // The -shm index is SQLite's shared lock page, not data.
                out[name] = name.hasSuffix("-shm") ? "" : "\(info.st_size) \(info.st_mtimespec.tv_sec).\(info.st_mtimespec.tv_nsec)"
            }
            return out
        }
        _ = sql(path, "PRAGMA journal_mode=WAL; CREATE TABLE t(x); INSERT INTO t VALUES('one')")
        let closed = try listing()
        var database = try #require(ReadOnlyDatabase(path: path))
        #expect(database.rows("SELECT x FROM t") == [["one"]])
        #expect(database.rows("DELETE FROM t") == nil)
        #expect(database.rows("INSERT INTO t VALUES('two')") == nil)
        #expect(database.has(["x"], in: "t") && !database.has(["y"], in: "t") && !database.has(["x"], in: "nope"))
        #expect(try listing() == closed, "no file changed or appeared")

        // While its app has it open, recent changes are seen too.
        let app = sql(path, "INSERT INTO t VALUES('fresh')", keepOpen: true)
        let live = try listing()
        database = try #require(ReadOnlyDatabase(path: path))
        #expect(database.rows("SELECT x FROM t") == [["one"], ["fresh"]])
        #expect(try listing() == live)
        sqlite3_close(app)

        // A leftover log with no index would need a new file: left alone.
        try f.put("b.sqlite"); try f.put("b.sqlite-wal")
        #expect(ReadOnlyDatabase(path: f.home + "/b.sqlite") == nil)
        try f.put("c.sqlite", ["this is not a database"], pad: 5_000)
        #expect(ReadOnlyDatabase(path: f.home + "/c.sqlite")?.rows("SELECT 1 FROM t") == nil)
        #expect(ReadOnlyDatabase(path: f.home + "/missing.sqlite") == nil)
    }

    /// SQLite is used in one file, and never through the call that can run
    /// anything.
    @Test func onlyOneFileTalksToSQLite() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("Sources")
        let files = try #require(FileManager.default.enumerator(at: sources, includingPropertiesForKeys: nil))
        var users: [String] = []
        for case let file as URL in files where file.pathExtension == "swift" {
            let text = try String(contentsOf: file, encoding: .utf8)
            if text.contains("sqlite3_") || text.contains("import SQLite3") { users.append(file.lastPathComponent) }
            #expect(!text.contains("sqlite3_exec"))
        }
        #expect(users == ["ReadOnlyDatabase.swift"])
    }

    @Test func aScanThatMissesAFolderSaysSo() async throws {
        let f = try claudeHome()
        let apps = await f.apps(root: f.home + "/.claude")
        let claude = try #require(apps.first { $0.id == "claude" })
        #expect(claude.outsideScan.contains(f.home + "/Library/Application Support/Claude"))
        #expect(claude.sessionCount == 3)
    }

    // MARK: The ends of a file

    @Test func onlyTheEndsOfAHugeFileAreRead() throws {
        let f = try FakeHome()
        let path = f.home + "/huge.jsonl"
        try Data("{\"first\":1}\n".utf8).write(to: URL(fileURLWithPath: path))
        let handle = try #require(FileHandle(forWritingAtPath: path))
        try handle.truncate(atOffset: 20_000_000_000)   // sparse: takes no space
        try handle.seekToEnd()
        try handle.write(contentsOf: Data("\n{\"last\":1}\n".utf8))
        try handle.close()
        let start = Date()
        let ends = try #require(TranscriptEnds(path: path))
        #expect(Date().timeIntervalSince(start) < 0.5)
        #expect(ends.head.count == 1)
        #expect(ends.tail.compactMap(TranscriptEnds.object).first?["last"] as? Int == 1)
        #expect((ends.head + ends.tail).reduce(0) { $0 + $1.count } <= 2 * TranscriptEnds.window)
    }

    @Test func oddFilesAreSafe() throws {
        let f = try FakeHome()
        try f.put("real.jsonl", ["{\"a\":1}"])
        try f.folder("folder.jsonl")
        try FileManager.default.createSymbolicLink(atPath: f.home + "/link.jsonl", withDestinationPath: f.home + "/real.jsonl")
        FileManager.default.createFile(atPath: f.home + "/empty.jsonl", contents: nil)
        try Data(repeating: 0x61, count: 300_000).write(to: URL(fileURLWithPath: f.home + "/oneline.jsonl"))
        try Data("{\"a\":1}\n{\"b\":2}".utf8).write(to: URL(fileURLWithPath: f.home + "/noend.jsonl"))
        #expect(mkfifo(f.home + "/pipe.jsonl", 0o600) == 0)
        for name in ["folder", "link", "pipe", "missing"] { #expect(TranscriptEnds(path: f.home + "/\(name).jsonl") == nil, "\(name)") }
        #expect(TranscriptEnds(path: f.home + "/empty.jsonl")?.head.isEmpty == true)
        let one = try #require(TranscriptEnds(path: f.home + "/oneline.jsonl"))
        #expect(one.head.isEmpty && one.tail.isEmpty)
        #expect(TranscriptEnds(path: f.home + "/noend.jsonl")?.head.count == 2)
    }

    // MARK: The rules file

    @Test func theRulesFileIsComplete() {
        let rules = AIAppRules.load()
        #expect(rules.map(\.id) == ["claude", "codex", "cursor"])
        for app in rules {
            for pattern in app.roots + app.parts.map(\.pattern) {
                #expect(pattern.hasPrefix("~/") || pattern.hasPrefix("/private/tmp/"), "\(pattern)")
            }
            #expect(app.parts.allSatisfy { !$0.lose.isEmpty && $0.lose.hasSuffix(".") })
        }
        // One broken app doesn't take the others with it.
        let json = "{\"apps\":[{\"id\":\"bad\"},{\"id\":\"ok\",\"name\":\"OK\",\"roots\":[\"~/.ok\"],\"parts\":[]}]}"
        #expect(AIAppRules.load(from: Data(json.utf8)).map(\.id) == ["ok"])
        #expect(AIAppRules.load(from: Data("nope".utf8)).isEmpty)
    }

    /// What the page calls "never" must be refused by the cleanup list too.
    @Test func everyNeverPartIsRefusedByTheQueue() async throws {
        let f = try claudeHome()
        try f.put(".codex/state_5.sqlite")
        try f.put(".codex/sqlite/codex.db")
        try f.put("Library/Application Support/Cursor/User/globalStorage/state.vscdb")
        let root = URL(fileURLWithPath: f.home)
        let tree = await ScanEngine().scan(root: root).tree
        let apps = AIAppCatalog.build(tree: tree, root: root, totals: tree.rollUpSizes(), home: f.home)
        let never = apps.flatMap { $0.shared + $0.projects.flatMap(\.parts) }.filter { $0.advice == .never }
        #expect(never.count >= 3)
        for node in never.flatMap(\.nodes) {
            let path = tree.path(of: node, root: root).path
            #expect(CleanupQueue.refusal(for: path, home: f.home) != nil, "\(path)")
        }
    }

    @Test func fiveThousandSessionsTakeAboutASecond() async throws {
        let f = try FakeHome()
        try f.folder("code/p")
        for n in 0..<5_000 {
            let id = String(format: "%08x-0000-4000-8000-000000000000", n)
            try f.put(".claude/projects/-p\(n % 100)/\(id).jsonl", [Self.user(id, cwd: f.home + "/code/p", "t\(n)")])
        }
        let root = URL(fileURLWithPath: f.home)
        let tree = await ScanEngine().scan(root: root).tree
        let totals = tree.rollUpSizes()
        let start = Date()
        let apps = AIAppCatalog.build(tree: tree, root: root, totals: totals, home: f.home)
        let seconds = Date().timeIntervalSince(start)
        #expect(apps.first?.sessionCount == 5_000)
        print("5,000 sessions in \(String(format: "%.2f", seconds)) s")
        #expect(seconds < 5, "debug build; about 1 s in release")
    }

    /// scripts/check-ai-apps.sh: the readers on this Mac, counts only. Never
    /// prints a title, a project name or a path.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["DISKMAP_AI_CHECK"] == "1"))
    func liveCountsOnly() async {
        let root = URL(fileURLWithPath: NSHomeDirectory())
        let tree = await ScanEngine().scan(root: root).tree
        let start = Date()
        let apps = AIAppCatalog.build(tree: tree, root: root, totals: tree.rollUpSizes())
        print(String(format: "AI apps grouped in %.2f s", Date().timeIntervalSince(start)))
        let live = ClaudeSessions.live()
        print("AI apps: \(live.ids.count) Claude sessions open now, certain: \(live.isCertain), "
              + "\(live.ids.filter { id in ClaudeSessions.files(of: id).allSatisfy { CleanupQueue.refusal(for: URL(fileURLWithPath: $0)) != nil } }.count) of them refused by the cleanup list")
        for app in apps {
            let sessions = app.projects.flatMap(\.sessions)
            print("\(app.name): \(app.bytes / 1_000_000) MB, \(sessions.count) sessions, \(sessions.filter { $0.title != nil }.count) titled, "
                  + "\(app.projects.count) projects (\(app.projects.filter { $0.place == .missing }.count) gone, "
                  + "\(app.projects.first { $0.path == nil }?.sessions.count ?? 0) sessions with no project), "
                  + "sessions \(sessions.reduce(0) { $0 + $1.bytes } / 1_000_000) MB, recognised: \(!app.sessionsNotRecognised), "
                  + "\(app.outsideScan.count) folders outside the scan")
            for part in app.shared { print("   \(part.name): \(part.bytes / 1_000_000) MB (\(part.advice.rawValue))") }
            for name in ["Worktrees", "Memory"] {
                print("   in projects, \(name): \(app.projects.flatMap(\.parts).filter { $0.name == name }.reduce(0) { $0 + $1.bytes } / 1_000_000) MB")
            }
        }
    }
}
