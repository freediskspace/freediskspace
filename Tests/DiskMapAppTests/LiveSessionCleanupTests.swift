import Foundation
import Testing
@testable import DiskMapApp
@testable import DiskMapCore

/// A real Claude session through the app's own steps: found on the AI apps
/// page, added to the basket, moved to the real Trash, put back. Opt-in, and
/// only for the throwaway session whose id is given, so nothing else is
/// touched: DISKMAP_SESSION_TEST=<id> DISKMAP_SESSION_STEP=ask|move|back.
/// For a Codex file: DISKMAP_SESSION_FILE=<path> and codex-move or back.
@Suite("Live session cleanup")
@MainActor
struct LiveSessionCleanupTests {
    nonisolated static let id = ProcessInfo.processInfo.environment["DISKMAP_SESSION_TEST"] ?? ""
    nonisolated static let step = ProcessInfo.processInfo.environment["DISKMAP_SESSION_STEP"] ?? ""
    nonisolated static let record = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("diskmap-live-session-\(id).json")

    @Test(.enabled(if: !id.isEmpty && step == "move"))
    func moveOneRealSession() async throws {
        let before = ClaudeSessions.files(of: Self.id)
        print("parts on disk: \(before.count)")
        #expect(!before.isEmpty)
        let model = ScanModel()
        await model.scan(URL(fileURLWithPath: NSHomeDirectory() + "/.claude"), mode: .full)
        await model.ensureCatalog(.aiApps)
        let session = try #require(model.cachedAIApps.first { $0.id == "claude" }?.projects.flatMap(\.sessions).first { $0.id == Self.id })
        print("found on the page: \(session.bytes) bytes, title: \(session.title == nil ? "none" : "yes")")

        await model.stageSession(session)
        let staged = model.stagedItems.filter { $0.group != nil }
        print("in the basket: \(model.basket.count) entry, \(staged.count) parts")
        #expect(model.basket.count == 1)
        #expect(Set(staged.map(\.url.path)) == Set(before))

        await model.commitCleanup(only: Set(staged.map(\.id)))
        let moved = try #require(model.lastCleanup)
        print("moved: \(moved.items.count) parts, all in the Trash: \(moved.items.allSatisfy { $0.trashedPath.contains("/.Trash/") })")
        #expect(moved.rows.count == 1)
        #expect(ClaudeSessions.files(of: Self.id).isEmpty)
        try moved.save(to: Self.record)
    }

    @Test(.enabled(if: !id.isEmpty && step == "back"))
    func putTheRealSessionBack() throws {
        let record = try #require(CleanupRecord.load(from: Self.record))
        let report = CleanupQueue.putBack(record)
        print("put back: \(report.restored.count) of \(record.items.count), skipped: \(report.skipped.map(\.reason))")
        #expect(report.skipped.isEmpty)
        #expect(ClaudeSessions.files(of: Self.id).count == record.items.count)
        try? FileManager.default.removeItem(at: Self.record)
    }
}

extension LiveSessionCleanupTests {
    /// Says what the cleanup list answers for the session right now.
    @Test(.enabled(if: !id.isEmpty && step == "ask"))
    func askAboutTheRealSession() {
        let first = ClaudeSessions.files(of: Self.id).first
        let answer = first.flatMap { CleanupQueue.refusal(for: URL(fileURLWithPath: $0)) }
        print("answer: \(answer ?? "can be added")")
    }
}

extension LiveSessionCleanupTests {
    nonisolated static let file = ProcessInfo.processInfo.environment["DISKMAP_SESSION_FILE"] ?? ""

    /// One Codex session file by itself, to see what Codex makes of it (#81).
    @Test(.enabled(if: !file.isEmpty && step == "codex-move"))
    func moveOneRealCodexFile() async throws {
        let url = URL(fileURLWithPath: Self.file)
        try #require(url.lastPathComponent.contains(Self.id) && Self.file.contains("/.codex/sessions/"))
        let queue = CleanupQueue()
        print("answer: \(CleanupQueue.refusal(for: url) ?? "can be added")")
        #expect(await queue.stage(url, size: 1, reason: "test"))
        let record = CleanupRecord(report: await queue.commitReport())
        print("moved: \(record.items.count) file")
        try record.save(to: Self.record)
    }

    @Test(.enabled(if: !file.isEmpty && step == "codex-back"))
    func putTheRealCodexFileBack() throws {
        let record = try #require(CleanupRecord.load(from: Self.record))
        let report = CleanupQueue.putBack(record)
        print("put back: \(report.restored.count) of \(record.items.count)")
        #expect(report.skipped.isEmpty)
        try? FileManager.default.removeItem(at: Self.record)
    }
}

extension LiveSessionCleanupTests {
    /// What the cleanup list answers for real Codex and Cursor paths, one per
    /// line in the file named by DISKMAP_SESSION_FILE. Asks only.
    @Test(.enabled(if: !file.isEmpty && step == "ask-paths"))
    func askAboutRealPaths() throws {
        for path in try String(contentsOfFile: Self.file, encoding: .utf8).split(separator: "\n") {
            let answer = CleanupQueue.refusal(for: URL(fileURLWithPath: String(path)))
            print("answer: \(answer ?? "can be added")  <- \((String(path) as NSString).lastPathComponent)")
        }
    }
}
