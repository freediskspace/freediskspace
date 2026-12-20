import Foundation
import Testing
@testable import DiskMapApp
@testable import DiskMapCore

/// A real Claude session through the app's own steps: found on the AI apps
/// page, added to the basket, moved to the real Trash, put back. Opt-in, and
/// only for the throwaway session whose id is given, so nothing else is
/// touched: DISKMAP_SESSION_TEST=<id> DISKMAP_SESSION_STEP=move|back.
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
