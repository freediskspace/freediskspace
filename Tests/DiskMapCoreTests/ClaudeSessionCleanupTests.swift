import Foundation
import Testing
@testable import DiskMapCore

/// Issues #65 and #79 — one Claude session moves to the Trash as a whole and
/// comes back as a whole, and never while it is open. Invented sessions in a
/// fake home; the real Trash is never touched.
@Suite("Claude session cleanup")
struct ClaudeSessionCleanupTests {

    static let a = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa"
    static let b = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb"

    final class FakeHome: @unchecked Sendable {
        let base: URL
        var home: String { base.appendingPathComponent("me").path }
        init() throws {
            base = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("diskmap-session-\(UUID().uuidString)")
            try FileManager.default.createDirectory(atPath: home + "/.Trash", withIntermediateDirectories: true)
            // An empty folder here means "Claude says nothing is open".
            try FileManager.default.createDirectory(atPath: home + "/.claude/sessions", withIntermediateDirectories: true)
        }
        deinit { try? FileManager.default.removeItem(at: base) }

        func path(_ rel: String) -> String { home + "/" + rel }
        func exists(_ rel: String) -> Bool { CleanupQueue.isThere(path(rel)) }

        /// Files are an hour old unless a test says otherwise.
        func put(_ rel: String, _ text: String = "x", age: TimeInterval = 3_600) throws {
            let url = URL(fileURLWithPath: path(rel))
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(text.utf8).write(to: url)
            try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -age)], ofItemAtPath: url.path)
        }

        func session(_ id: String) throws {
            try put(".claude/projects/-p/\(id).jsonl", "chat " + id)
            try put(".claude/projects/-p/\(id)/subagents/agent-1.jsonl")
            try put(".claude/projects/-p/\(id).jsonl.superseded-1")
            try put(".claude/file-history/\(id)/v1")
            try put(".claude/debug/\(id).txt")
            try put(".claude/session-env/\(id)/env")
        }

        /// The file Claude writes for a running process.
        func open(_ id: String, pid: pid_t = getpid(), started: Date? = nil) throws {
            let format = DateFormatter()
            format.locale = Locale(identifier: "en_US_POSIX")
            format.timeZone = TimeZone(identifier: "UTC")
            format.dateFormat = "EEE MMM d HH:mm:ss yyyy"
            let start = started ?? ClaudeSessions.startTime(of: pid) ?? Date()
            try put(".claude/sessions/\(pid).json", "{\"pid\":\(pid),\"sessionId\":\"\(id)\",\"procStart\":\"\(format.string(from: start))\"}")
        }

        func trash(_ url: URL) throws -> URL? {
            let to = URL(fileURLWithPath: path(".Trash/\(UUID().uuidString)-\(url.lastPathComponent)"))
            try FileManager.default.moveItem(at: url, to: to)
            return to
        }

        func stage(_ id: String, in queue: CleanupQueue) async -> String? {
            let files = ClaudeSessions.files(of: id, home: home)
            return await queue.stageGroup(.init(title: "Private words", name: "Claude session \(id.prefix(8))", note: "n"),
                                          paths: files.map { (URL(fileURLWithPath: $0), 10) }, reason: "Claude sessions")
        }
    }

    @Test func aSessionMovesAndComesBackWhole() async throws {
        let f = try FakeHome()
        try f.session(Self.a); try f.session(Self.b)
        try f.put(".claude/projects/-p/memory/note.md")
        let files = ClaudeSessions.files(of: Self.a, home: f.home)
        #expect(files.count == 6)
        #expect(files.first?.hasSuffix("/\(Self.a).jsonl") == true, "the conversation comes first")
        #expect(!files.contains { $0.contains("memory") || $0.contains(Self.b) })

        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue) == nil)
        #expect(await f.stage(Self.a, in: queue) == "Already in the basket")
        let items = await queue.allItems()
        #expect(CleanupQueue.entries(items).count == 1, "one entry for the user")

        let report = await queue.commitReport(movingToTrash: f.trash)
        #expect(report.entries.allSatisfy { $0.error == nil })
        #expect(await queue.allItems().isEmpty)
        #expect(ClaudeSessions.files(of: Self.a, home: f.home).isEmpty)
        #expect(ClaudeSessions.files(of: Self.b, home: f.home).count == 6, "the other session is untouched")
        #expect(f.exists(".claude/projects/-p/memory/note.md"))

        let record = CleanupRecord(report: report)
        #expect(record.rows.map(\.name) == ["Claude session aaaaaaaa"])
        let saved = String(decoding: try JSONEncoder().encode(record), as: UTF8.self)
        #expect(!saved.contains("Private words"), "titles are never saved")

        let back = CleanupQueue.putBack(record)
        #expect(back.skipped.isEmpty)
        #expect(ClaudeSessions.files(of: Self.a, home: f.home) == files)
        #expect(try String(contentsOfFile: files[0], encoding: .utf8) == "chat " + Self.a)
    }

    @Test func anOpenSessionIsRefusedFromAnyPage() async throws {
        let f = try FakeHome()
        try f.session(Self.a); try f.session(Self.b)
        try f.open(Self.a)
        #expect(ClaudeSessions.live(home: f.home) == .init(ids: [Self.a]))
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue)?.contains("open in Claude") == true)
        #expect(await queue.allItems().isEmpty)
        // One of its files by itself, or a folder that holds it.
        for rel in [".claude/projects/-p/\(Self.a).jsonl", ".claude/projects/-p/\(Self.a)/subagents", ".claude/file-history/\(Self.a)/v1",
                    ".claude/projects/-p", ".claude/projects", ".claude/file-history"] {
            #expect(await queue.stage(URL(fileURLWithPath: f.path(rel)), size: 1, reason: "test") == false, "\(rel)")
        }
        #expect(await f.stage(Self.b, in: queue) == nil, "a closed one is fine")
    }

    @Test func aSessionOpenedAfterAddingStays() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue) == nil)
        try f.open(Self.a)
        let report = await queue.commitReport(movingToTrash: f.trash)
        #expect(report.entries.allSatisfy { $0.error != nil })
        #expect(ClaudeSessions.files(of: Self.a, home: f.home).count == 6)
        #expect(await queue.allItems().first?.lastFailure == "This session is open in Claude. Close it first.")
    }

    @Test func staleAndUnclearFiles() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        // Left by a crash: no such process, or the number belongs to another one now.
        try f.open(Self.a, pid: 99_999_999)
        try f.open(Self.a, started: Date(timeIntervalSinceNow: -900_000))
        #expect(ClaudeSessions.live(home: f.home) == .init())
        // A running process whose file can't be read: not sure, so no.
        try f.put(".claude/sessions/\(getpid()).json", "{half")
        #expect(!ClaudeSessions.live(home: f.home).isCertain)
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue)?.contains("can’t tell") == true)
    }

    @Test func aSessionWrittenAMomentAgoWaits() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        try f.put(".claude/projects/-p/\(Self.a).jsonl", age: 5)
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue)?.contains("a moment ago") == true)
    }

    @Test func whenOnePartFailsTheOthersGoBack() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue) == nil)
        final class Count: @unchecked Sendable { var n = 0; var records: [[CleanupRecord.Item]] = [] }
        let count = Count()
        let report = await queue.commitReport(movingToTrash: { url in
            count.n += 1
            if count.n == 3 { throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError) }
            return try f.trash(url)
        }, moved: { count.records.append($0) })
        #expect(report.entries.allSatisfy { $0.error != nil })
        #expect(report.freedWhenTrashEmptied == 0)
        #expect(ClaudeSessions.files(of: Self.a, home: f.home).count == 6, "everything is where it was")
        #expect(count.records.last?.isEmpty == true, "nothing left to put back")
        let left = await queue.allItems()
        #expect(left.count == 6)
        #expect(left.first?.lastFailure?.contains("nothing was") == true)
        #expect(left.first?.lastFailure?.contains("No permission") == true)
    }

    @Test func partsThatCannotGoBackStayInTheRecord() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        let queue = CleanupQueue(home: f.home)
        #expect(await f.stage(Self.a, in: queue) == nil)
        final class Count: @unchecked Sendable { var n = 0 }
        let count = Count()
        struct No: Error {}
        let report = await queue.commitReport(movingToTrash: { url in
            count.n += 1
            if count.n == 2 { throw No() }
            return try f.trash(url)
        }, movingBack: { _, _ in throw No() })
        let record = CleanupRecord(report: report)
        #expect(record.items.count == 1)
        #expect(CleanupQueue.putBack(record).restored.count == 1, "Put Back still can")
        #expect(ClaudeSessions.files(of: Self.a, home: f.home).count == 6)
    }

    /// #36: the record is complete after every single move.
    @Test func theRecordGrowsWithEveryMove() async throws {
        let f = try FakeHome()
        for name in ["one", "two", "three"] { try f.put("things/\(name)") }
        let queue = CleanupQueue(home: f.home)
        for name in ["one", "two", "three"] { #expect(await queue.stage(URL(fileURLWithPath: f.path("things/\(name)")), size: 1, reason: "t")) }
        let confirmed = Set(await queue.allItems().prefix(2).map(\.id))
        final class Log: @unchecked Sendable { var seen: [Int] = [] }
        let log = Log()
        _ = await queue.commitReport(movingToTrash: f.trash, only: confirmed, moved: { items in
            log.seen.append(items.count)
            #expect(items.allSatisfy { CleanupQueue.isThere($0.trashedPath) })
        })
        #expect(log.seen == [1, 2])
        #expect(await queue.allItems().count == 1, "what wasn't confirmed stays in the basket")

        var history = CleanupHistory()
        let crashed = CleanupRecord(date: Date(), items: [.init(originalPath: "/a", trashedPath: "/b", bytes: 1)])
        history.adopt(crashed); history.adopt(crashed)
        #expect(history.entries.count == 1)
    }

    @Test func takingOnePartOutTakesOutTheSession() async throws {
        let f = try FakeHome()
        try f.session(Self.a)
        let queue = CleanupQueue(home: f.home)
        // Added by itself first, from Biggest Files: it joins the session.
        #expect(await queue.stage(URL(fileURLWithPath: f.path(".claude/projects/-p/\(Self.a).jsonl")), size: 1, reason: "Biggest file"))
        #expect(await f.stage(Self.a, in: queue) == nil)
        #expect(await queue.allItems().count == 6)
        let second = await queue.allItems()[1]
        await queue.unstage(id: second.id)
        #expect(await queue.allItems().isEmpty)
    }

    /// Records saved by older versions still load.
    @Test func oldRecordsStillLoad() throws {
        let json = "{\"date\":\"2026-10-01T10:00:00Z\",\"items\":[{\"originalPath\":\"/a/b.zip\",\"trashedPath\":\"/t/b.zip\",\"bytes\":3}]}"
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        let record = try decoder.decode(CleanupRecord.self, from: Data(json.utf8))
        #expect(record.rows.map(\.name) == ["b.zip"])
    }

    /// Codex and Cursor don't say which chat is open, so nothing of theirs
    /// moves while they run.
    @Test func codexAndCursorFilesWaitUntilTheAppIsClosed() throws {
        let f = try FakeHome()
        let codex = "/Applications/ChatGPT.app/Contents/MacOS/ChatGPT"
        let cursor = "/Applications/Cursor.app/Contents/Frameworks/Cursor Helper.app/Contents/MacOS/Cursor Helper"
        func answer(_ rel: String, _ running: [String]?) -> String? { RunningAIApps.refusal(for: f.path(rel), home: f.home) { running } }

        for rel in [".codex/sessions", ".codex/sessions/2026/12/01/r.jsonl", ".codex/cache", "Library/Application Support/Codex/x"] {
            #expect(answer(rel, [codex]) == "Codex is open. Quit it first.", "\(rel)")
            #expect(answer(rel, ["/opt/homebrew/bin/codex"]) != nil)
            #expect(answer(rel, [cursor, "/usr/bin/zsh"]) == nil)
            #expect(answer(rel, nil)?.contains("can’t tell") == true)
        }
        for rel in [".cursor/extensions", "Library/Application Support/Cursor/CachedData", ".CURSOR/projects"] {
            #expect(answer(rel, [cursor]) == "Cursor is open. Quit it first.", "\(rel)")
            #expect(answer(rel, [codex]) == nil)
        }
        // Anything else, and lookalikes, are none of its business.
        for rel in ["Downloads/codex", ".codexx/a", "code/app/.cursor/rules"] { #expect(answer(rel, [codex, cursor]) == nil, "\(rel)") }
        #expect(RunningAIApps.programPaths()?.isEmpty == false)
        // macOS's own CursorUIViewService is not Cursor.
        #expect(answer(".cursor/x", ["/System/Library/PrivateFrameworks/X.framework/XPCServices/CursorUIViewService.xpc/Contents/MacOS/CursorUIViewService"]) == nil)
    }
}
