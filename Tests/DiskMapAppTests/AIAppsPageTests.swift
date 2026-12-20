import Foundation
import Testing
@testable import DiskMapApp
@testable import DiskMapCore

/// The AI apps page (issue #73): what is listed, in which order, and that
/// hidden titles stay hidden. All data here is made up.
@Suite("AI apps page")
@MainActor
struct AIAppsPageTests {

    private func part(_ name: String, _ bytes: Int64, _ advice: CleanupAdvice = .warn) -> AIPart {
        AIPart(name: name, bytes: bytes, advice: advice, lose: "x.", nodes: [1])
    }
    private func session(_ id: String, _ title: String?, _ bytes: Int64, day: Double) -> AISession {
        AISession(id: id, title: title, lastUsed: Date(timeIntervalSince1970: day * 86_400), helperCount: 0, parts: [part("Chat", bytes)])
    }
    private var apps: [AIAppStorage] {
        let kite = AIProject(path: "/Users/me/kite", place: .folder,
                             sessions: [session("aaaaaaaa-1", "Longer tail", 500, day: 10), session("bbbbbbbb-2", nil, 900, day: 2)],
                             parts: [part("Worktrees", 700), part("Memory", 1, .never)])
        let shed = AIProject(path: "/Users/me/shed", place: .missing, sessions: [session("cccccccc-3", "Roof", 50, day: 20)], parts: [])
        return [AIAppStorage(id: "claude", name: "Claude", projects: [kite, shed], shared: [part("Virtual machine", 1_000, .review)],
                             outsideScan: [], sessionsNotRecognised: false, listsSessions: true),
                AIAppStorage(id: "cursor", name: "Cursor", projects: [], shared: [part("Chat database", 400, .never)],
                             outsideScan: [], sessionsNotRecognised: false, listsSessions: false)]
    }
    private func ids(_ rows: [AIAppRow]) -> [String] { rows.map(\.id) }

    @Test func rowsOpenLevelByLevelBiggestFirst() {
        #expect(ids(AIAppRow.rows(apps, open: [])) == ["claude", "cursor"])
        #expect(ids(AIAppRow.rows(apps, open: ["claude", "cursor"])) == [
            "claude", "claude/p//Users/me/kite", "claude/shared", "claude/p//Users/me/shed", "cursor", "cursor/shared/Chat database"])
        let open = AIAppRow.rows(apps, open: ["claude", "claude/p//Users/me/kite"])
        #expect(open.filter { $0.level == 2 }.map(\.bytes) == [900, 700, 500, 1], "worktrees rank among the sessions")
        #expect(Set(open.map(\.id)).count == open.count)
    }

    @Test func sortingByDateAndName() {
        let byDate = AIAppRow.rows(apps, open: ["claude", "claude/p//Users/me/kite"], sort: .lastUsed)
        #expect(ids(byDate).prefix(2) == ["claude", "claude/p//Users/me/shed"])
        #expect(ids(byDate).contains("claude/shared"))
        #expect(byDate.filter { $0.level == 2 }.map(\.bytes) == [500, 900, 700, 1])
    }

    @Test func searchFindsASessionInsideClosedGroups() {
        let found = AIAppRow.rows(apps, open: [], query: "roof")
        #expect(ids(found) == ["claude", "claude/p//Users/me/shed", "claude/s/cccccccc-3"])
        #expect(AIAppRow.rows(apps, open: [], query: "nothing like this").isEmpty)
    }

    /// A button above the list leaves only its chats, opened, without the other parts.
    @Test func aButtonLeavesOnlyItsChatsInTheList() {
        let rows = AIAppRow.rows(apps, open: [], only: ["claude/s/cccccccc-3"])
        #expect(ids(rows) == ["claude", "claude/p//Users/me/shed", "claude/s/cccccccc-3"])
        #expect(AIAppRow.rows(apps, open: [], query: "kite", only: ["claude/s/cccccccc-3"]).isEmpty)
        #expect(AIAppRow.rows(apps, open: [], only: []).isEmpty)
    }

    /// The map's search finds what the list's does, and its ids are the list's.
    @Test func theMapSearchesLikeTheList() {
        let chats = AIChat.all(in: apps)
        for query in ["", "roof", "kite", "claude", "BBBB", "/users/me/shed", "nothing like this"] {
            let onMap = Set(chats.filter { AIAppRow.hit($0, query) }.map(\.id))
            let everything = Set(apps.flatMap { app in [app.id] + app.projects.map { "\(app.id)/p/\($0.id)" } })
            let inList = Set(ids(AIAppRow.rows(apps, open: everything, query: query)).filter { $0.contains("/s/") })
            #expect(onMap == inList, "\(query)")
        }
    }

    @Test func hiddenTitlesShowOnlyTheSessionNumber() {
        let one = session("aaaaaaaa-1", "Private words", 1, day: 1)
        #expect(AIAppRow.title(one, hidden: false) == "Private words")
        #expect(AIAppRow.title(one, hidden: true) == "Chat aaaaaaaa")
    }
}
