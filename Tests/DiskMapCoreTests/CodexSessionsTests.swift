import Foundation
import Testing
@testable import DiskMapCore

/// Issue #81 — a Codex chat that another one was forked from stays where it
/// is. Invented chats in a fake home, with first lines shaped like the ones
/// CLI 0.179.0-alpha writes. These ask `CodexSessions` directly, because Codex
/// may be open on the Mac that runs them and would be the reason first.
@Suite("Codex forks")
struct CodexSessionsTests {

    final class FakeHome: @unchecked Sendable {
        let home: String
        init() throws {
            home = NSTemporaryDirectory() + "diskmap-codex-\(UUID().uuidString)"
            try FileManager.default.createDirectory(atPath: home, withIntermediateDirectories: true)
        }
        deinit { try? FileManager.default.removeItem(atPath: home) }

        /// An id as Codex makes them: the time first. `n` keeps them apart.
        static func id(day: Int, _ n: Int) -> String {
            let time = String(1_790_000_000_000 + day * 86_400_000, radix: 16)
            let twelve = String(repeating: "0", count: 12 - time.count) + time
            return "\(twelve.prefix(8))-\(twelve.suffix(4))-7000-8000-" + String(format: "%012d", n)
        }

        func place(_ id: String, _ folder: String = "sessions/2026/12/20", compressed: Bool = false) -> String {
            home + "/.codex/\(folder)/rollout-2026-12-20T10-00-00-\(id).jsonl" + (compressed ? ".zst" : "")
        }

        @discardableResult
        func put(_ text: String, at path: String) throws -> String {
            try FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
            try Data(text.utf8).write(to: URL(fileURLWithPath: path))
            return path
        }

        @discardableResult
        func chat(_ id: String, extra: String = "", in folder: String = "sessions/2026/12/20", instructions: Int = 30_000) throws -> String {
            let text = String(repeating: "i", count: instructions)
            return try put("{\"type\":\"session_meta\",\"payload\":{\"id\":\"\(id)\",\"cwd\":\"/p\",\"base_instructions\":{\"text\":\"\(text)\"}\(extra)}}\n"
                           + "{\"type\":\"event_msg\",\"payload\":{\"history_base\":{\"thread_id\":\"not the first line\"}}}\n", at: place(id, folder))
        }

        @discardableResult
        func fork(_ id: String, of parent: String, in folder: String = "sessions/2026/12/20", instructions: Int = 30_000) throws -> String {
            try chat(id, extra: ",\"forked_from_id\":\"\(parent)\",\"history_base\":{\"thread_id\":\"\(parent)\",\"end_ordinal_exclusive\":20,\"end_byte_offset\":9}",
                     in: folder, instructions: instructions)
        }

        func refusal(_ path: String) -> String? { CodexSessions.refusal(for: path, home: home) }
    }

    static let a = FakeHome.id(day: 10, 1), b = FakeHome.id(day: 10, 2), c = FakeHome.id(day: 10, 3), other = FakeHome.id(day: 10, 4)

    @Test func aChatWithAForkStaysAndTheLastForkCanGo() throws {
        let f = try FakeHome()
        let first = try f.chat(Self.a), second = try f.fork(Self.b, of: Self.a), third = try f.fork(Self.c, of: Self.b)
        let alone = try f.chat(Self.other)
        #expect(f.refusal(first) == CodexSessions.needed)
        #expect(f.refusal(second) == CodexSessions.needed, "the fork of the fork needs it")
        #expect(f.refusal(third) == nil)
        #expect(f.refusal(alone) == nil)
        // Once the forks are gone, the next one up is free.
        try FileManager.default.removeItem(atPath: third)
        #expect(f.refusal(second) == nil)
        try FileManager.default.removeItem(atPath: second)
        #expect(f.refusal(first) == nil)
    }

    @Test func theCleanupListUsesIt() async throws {
        let f = try FakeHome()
        let first = try f.chat(Self.a), second = try f.fork(Self.b, of: Self.a)
        #expect(CleanupQueue.refusal(for: first, home: f.home) != nil)
        let queue = CleanupQueue(home: f.home)
        #expect(await queue.stage(URL(fileURLWithPath: first), size: 1, reason: "test") == false)
        // Codex open on this Mac is the reason first; CI has no Codex.
        if RunningAIApps.refusal(for: first, home: f.home) == nil {
            #expect(CleanupQueue.refusal(for: first, home: f.home) == CodexSessions.needed)
            #expect(await queue.stage(URL(fileURLWithPath: second), size: 1, reason: "test"))
        }
    }

    /// Forked after it was added: the list asks again right before it moves.
    @Test func aChatForkedAfterAddingStays() async throws {
        let f = try FakeHome()
        let first = try f.chat(Self.a)
        guard RunningAIApps.refusal(for: first, home: f.home) == nil else { return }
        let queue = CleanupQueue(home: f.home)
        #expect(await queue.stage(URL(fileURLWithPath: first), size: 1, reason: "test"))
        try f.fork(Self.b, of: Self.a)
        let report = await queue.commitReport(movingToTrash: { _ in Issue.record("nothing may move"); return nil })
        #expect(report.entries.allSatisfy { $0.error != nil })
        #expect(await queue.allItems().first?.lastFailure == CodexSessions.needed)
    }

    @Test func foldersCountWhatStaysBehind() throws {
        let f = try FakeHome()
        try f.chat(Self.a, in: "sessions/2026/12/19")
        try f.fork(Self.b, of: Self.a, in: "sessions/2026/12/20")
        #expect(f.refusal(f.home + "/.codex/sessions/2026/12/19") == CodexSessions.needed)
        try f.chat(Self.other, in: "sessions/2026/12/19")
        #expect(f.refusal(f.home + "/.codex/sessions/2026/12/19") == CodexSessions.neededInside)
        #expect(f.refusal(f.home + "/.CODEX/Sessions/2026/12/19") == CodexSessions.neededInside, "another spelling")
        // Both go together: nothing is left that needs them.
        #expect(f.refusal(f.home + "/.codex/sessions/2026/12") == nil)
        #expect(f.refusal(f.home + "/.codex/sessions") == nil)
        // An archived fork is still a fork.
        try f.fork(Self.c, of: Self.other, in: "archived_sessions")
        #expect(f.refusal(f.home + "/.codex/sessions") == CodexSessions.neededInside)
    }

    /// Older files are compressed and macOS can't read those.
    @Test func aCompressedChatCountsUnlessItIsOlder() throws {
        let f = try FakeHome()
        let chat = try f.chat(Self.a)
        let older = f.place(FakeHome.id(day: 8, 5), compressed: true)
        try f.put("zst", at: older)
        #expect(f.refusal(chat) == nil, "started days before, so it can't be a fork of this one")
        let newer = f.place(FakeHome.id(day: 12, 6), compressed: true)
        try f.put("zst", at: newer)
        #expect(f.refusal(chat) == CodexSessions.unclear)
        #expect(f.refusal(older) == CodexSessions.unclear)
        #expect(f.refusal(newer) == nil, "nothing is newer")
        try f.fork(Self.b, of: Self.a)
        #expect(f.refusal(chat) == CodexSessions.needed, "the certain answer wins")
    }

    @Test func idsWithoutATimeAreNotRuledOut() throws {
        let f = try FakeHome()
        let chat = try f.chat(Self.a)
        try f.put("zst", at: f.place("aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa", compressed: true))
        #expect(f.refusal(chat) == CodexSessions.unclear)
        #expect(CodexSessions.started("aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa") == nil)
        #expect(CodexSessions.started(FakeHome.id(day: 0, 1)) == 1_790_000_000)
    }

    @Test func oddFirstLines() throws {
        let f = try FakeHome()
        let chat = try f.chat(Self.a)
        // Helpers copy the history, so they need nobody; nor does an empty file.
        try f.chat(Self.b, extra: ",\"forked_from_id\":\"\(Self.a)\",\"parent_thread_id\":\"\(Self.a)\",\"history_base\":null")
        try f.put("", at: f.place(Self.c))
        #expect(f.refusal(chat) == nil)
        // Not what we know: can't tell.
        for text in ["{\"type\":\"something_new\"}\n", "{\"type\":\"session_meta\",\"payload\":{\"history_base\":\"x\"", "half a li",
                     "{\"type\":\"session_meta\",\"payload\":{\"history_base\":{\"file\":\"x\"}}}\n"] {
            try f.put(text, at: f.place(Self.c))
            #expect(f.refusal(chat) == CodexSessions.unclear, "\(text)")
        }
        // Longer than one read.
        try f.fork(Self.c, of: Self.a, instructions: 200_000)
        #expect(f.refusal(chat) == CodexSessions.needed)
        try f.put(String(repeating: "x", count: CodexSessions.longestLine + 100_000), at: f.place(Self.c))
        #expect(f.refusal(chat) == CodexSessions.unclear)
        // A link is not opened.
        try FileManager.default.removeItem(atPath: f.place(Self.c))
        try FileManager.default.createSymbolicLink(atPath: f.place(Self.c), withDestinationPath: chat)
        #expect(f.refusal(chat) == CodexSessions.unclear)
    }

    @Test func aFolderThatCannotBeReadCounts() throws {
        let f = try FakeHome()
        let chat = try f.chat(Self.a)
        let locked = f.home + "/.codex/archived_sessions"
        try f.fork(Self.b, of: Self.a, in: "archived_sessions")
        try FileManager.default.setAttributes([.posixPermissions: 0], ofItemAtPath: locked)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: locked) }
        #expect(f.refusal(chat) == CodexSessions.unclear)
    }

    @Test func aLinkedCodexFolder() throws {
        let f = try FakeHome()
        let chat = try f.chat(Self.a)
        try f.fork(Self.b, of: Self.a)
        try FileManager.default.moveItem(atPath: f.home + "/.codex", toPath: f.home + "/dotfiles")
        try FileManager.default.createSymbolicLink(atPath: f.home + "/.codex", withDestinationPath: f.home + "/dotfiles")
        #expect(f.refusal(chat) == CodexSessions.needed)
        #expect(f.refusal(chat.replacingOccurrences(of: "/.codex/", with: "/dotfiles/")) == CodexSessions.needed)
    }

    @Test func everythingElseIsNoneOfItsBusiness() throws {
        let f = try FakeHome()
        try f.chat(Self.a); try f.fork(Self.b, of: Self.a)
        try f.put("x", at: f.home + "/.codex/sessions/2026/12/20/notes.txt")
        for rel in ["Downloads/x", ".codex/cache", ".codex/sessions/2026/12/20/notes.txt", ".codexx/sessions", ".claude/projects/-p"] {
            #expect(f.refusal(f.home + "/" + rel) == nil, "\(rel)")
        }
    }
}
