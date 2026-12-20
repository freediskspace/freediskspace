import CoreGraphics
import Foundation
import Testing
@testable import DiskMapCore

/// The AI apps page's summary, buttons and map. All data here is made up.
@Suite("AI apps map")
struct AIAppsMapTests {
    private static let now = Date(timeIntervalSince1970: 1_000 * 86_400)

    private func part(_ name: String, _ bytes: Int64, _ advice: CleanupAdvice) -> AIPart {
        AIPart(name: name, bytes: bytes, advice: advice, lose: "x.", nodes: [1])
    }
    private func session(_ id: String, _ bytes: Int64, age: Double? = 1) -> AISession {
        AISession(id: id, title: id, lastUsed: age.map { Self.now.addingTimeInterval(-$0 * 86_400) }, helperCount: 0, parts: [part("Chat", bytes, .warn)])
    }
    private func app(_ id: String, _ name: String, _ projects: [AIProject], _ shared: [AIPart] = []) -> AIAppStorage {
        AIAppStorage(id: id, name: name, projects: projects, shared: shared, outsideScan: [], sessionsNotRecognised: false, listsSessions: true)
    }
    private func project(_ name: String, _ sessions: [AISession], place: AIProject.Place = .folder, _ parts: [AIPart] = []) -> AIProject {
        AIProject(path: "/Users/me/" + name, place: place, sessions: sessions, parts: parts)
    }
    private var apps: [AIAppStorage] {
        [app("claude", "Claude", [project("garden", [session("a", 900), session("b", 100, age: 40)], [part("Worktrees", 70, .warn)]),
                                  project("shop", [session("c", 300, age: 400), session("d", 5, age: nil)], place: .missing)],
             [part("Virtual machine", 2_000, .review), part("Caches", 30, .fine)]),
         app("cursor", "Cursor", [], [part("Chat database", 500, .never), part("Caches", 10, .fine), part("Web storage", 4, .review)])]
    }

    @Test func theSummaryCountsEveryByteOnce() {
        let segments = AIAppsSummary.segments(apps)
        #expect(segments.map(\.name) == ["Chats", "Claude’s virtual machine", "Cursor’s chat database", "Rebuilds by itself", "Everything else"])
        #expect(segments.map(\.bytes) == [1_305, 2_000, 500, 40, 74])
        #expect(segments.reduce(0) { $0 + $1.bytes } == apps.reduce(0) { $0 + $1.bytes })
        #expect(AIAppsSummary.segments([]).isEmpty)
    }

    @Test func eachButtonFindsItsChats() {
        let chats = AIChat.all(in: apps)
        func ids(_ filter: AIAppsSummary.Filter) -> [String] { AIAppsSummary.matches(filter, in: chats, now: Self.now).map(\.session.id) }
        #expect(ids(.unopened) == ["c", "b"], "a chat with no date isn't called old")
        #expect(ids(.biggest) == ["a", "c", "b"])
        #expect(ids(.folderGone) == ["c", "d"])
        #expect(AIAppsSummary.matches(.biggest, in: Array(chats.prefix(3)), now: Self.now).isEmpty)
        #expect(chats[0].id == "claude/s/a" && chats[0].groupID == "claude/p//Users/me/garden", "the list's row ids")
    }

    /// Like a real home: a few big projects, a hundred small ones, some with many chats.
    private var many: [AIChat] {
        var projects: [AIProject] = []
        for p in 0..<100 {
            let count = p % 7 == 0 ? 40 : 2
            let sessions: [AISession] = (0..<count).map { n in session("\(p)-\(n)", Int64(4_000_000 / ((p + 1) * (n + 1)))) }
            projects.append(project("p\(p)", sessions))
        }
        return AIChat.all(in: [app("claude", "Claude", projects)])
    }

    @Test(arguments: [CGSize(width: 1_000, height: 600), CGSize(width: 520, height: 380), CGSize(width: 300, height: 900), CGSize(width: 90, height: 50)])
    func everyChatIsOnTheMapOnceAndNothingOverlaps(size: CGSize) {
        let groups = AIAppsMap.layout(many, in: size)
        let shown = groups.flatMap(\.tiles).flatMap(\.chats)
        #expect(shown.count == many.count && Set(shown.map(\.id)) == Set(many.map(\.id)))
        let bounds = CGRect(origin: .zero, size: size).insetBy(dx: -0.01, dy: -0.01)
        for group in groups {
            #expect(bounds.contains(group.rect))
            for tile in group.tiles { #expect(group.rect.insetBy(dx: -0.01, dy: -0.01).contains(tile.rect)) }
        }
        let tiles = groups.flatMap(\.tiles).map { $0.rect.insetBy(dx: 0.01, dy: 0.01) }
        for i in tiles.indices { for j in tiles.indices.dropFirst(i + 1) { #expect(!tiles[i].intersects(tiles[j])) } }
        #expect(Set(groups.flatMap(\.tiles).map(\.id)).count == tiles.count)
    }

    @Test func smallOnesAreFoldedAndOpenOnTheirOwn() throws {
        let size = CGSize(width: 900, height: 560)
        let groups = AIAppsMap.layout(many, in: size)
        #expect(groups.count < 40)
        let small = try #require(groups.first { $0.id == AIAppsMap.smallProjects })
        #expect(small.projectName == nil && small.projectCount + groups.count - 1 == 100)
        #expect(groups[0].projectName == "p0" && groups[0].tiles.contains(where: \.isFolded))
        let alone = AIAppsMap.layout(many, in: size, focus: groups[0].id)
        #expect(alone.count == 1 && alone[0].rect.size == size)
        #expect(alone[0].tiles.count > groups[0].tiles.count, "more of its chats fit")
        #expect(AIAppsMap.layout(many, in: size, focus: "gone") == groups, "never an empty map")
    }

    /// One huge chat beside tiny ones, in a small window: the tiny ones were strips a few points wide.
    @Test(arguments: [CGSize(width: 563, height: 304), CGSize(width: 760, height: 420), CGSize(width: 1_100, height: 700)])
    func nothingIsTooThinToRead(size: CGSize) {
        let lopsided = AIChat.all(in: [app("claude", "Claude", [project("garden", [session("huge", 410_000_000)] + (0..<8).map { session("g\($0)", 4_096) })]
            + (0..<19).map { project("p\($0)", [session("s\($0)", 4_096)]) })])
        for chats in [lopsided, many] {
            for focus in [nil, "claude/p//Users/me/garden", AIAppsMap.smallProjects] {
                let groups = AIAppsMap.layout(chats, in: size, focus: focus)
                for group in groups {
                    #expect(group.rect.width >= 119.9 && group.rect.height >= 63.9)
                    #expect(group.header > 0)
                    for tile in group.tiles { #expect(tile.rect.width >= 65.9 && tile.rect.height >= 33.9) }
                }
            }
        }
        let groups = AIAppsMap.layout(lopsided, in: size)
        #expect(groups.first?.tiles.first?.id == "claude/s/huge")
        #expect(groups[0].rect.width * groups[0].rect.height > size.width * size.height * 0.5, "still by far the biggest")
    }

    /// Two chats in a narrow block stand above each other: "2 more" in their place says nothing.
    @Test func twoChatsAreBothShown() {
        for (big, small) in [(370, 220), (640, 80)] as [(Int64, Int64)] {
            let pair = AIChat.all(in: [app("codex", "Codex", [project("robot", [session("a", big), session("b", small)])])])
            for size in [CGSize(width: 122, height: 130), CGSize(width: 200, height: 70)] {
                let tiles = AIAppsMap.layout(pair, in: size)[0].tiles
                #expect(tiles.map(\.id) == ["codex/s/a", "codex/s/b"])
                #expect(tiles[0].rect.width * tiles[0].rect.height > tiles[1].rect.width * tiles[1].rect.height)
                #expect(!tiles[0].rect.intersects(tiles[1].rect))
            }
        }
    }

    @Test func oddSizesAreSafe() {
        #expect(AIAppsMap.layout([], in: CGSize(width: 100, height: 100)).isEmpty)
        #expect(AIAppsMap.layout(many, in: .zero).isEmpty)
        let one = AIChat.all(in: [app("claude", "Claude", [project("x", [session("a", 5), session("empty", 0)])])])
        let groups = AIAppsMap.layout(one, in: CGSize(width: 400, height: 300))
        #expect(groups.flatMap(\.tiles).map(\.id) == ["claude/s/a"])
    }

    @Test func arrowKeysMoveToTheTileThatWay() throws {
        let groups = AIAppsMap.layout(many, in: CGSize(width: 900, height: 560))
        let tiles = groups.flatMap(\.tiles)
        let first = try #require(AIAppsMap.neighbour(of: nil, .right, in: groups))
        for direction in [AIAppsMap.Direction.left, .right, .up, .down] {
            var at = first, steps = 0
            while steps < 200 {
                let next = try #require(AIAppsMap.neighbour(of: at, direction, in: groups))
                if next == at { break }
                let a = try #require(tiles.first { $0.id == at }).rect, b = try #require(tiles.first { $0.id == next }).rect
                switch direction {
                case .left: #expect(b.midX < a.midX)
                case .right: #expect(b.midX > a.midX)
                case .up: #expect(b.midY < a.midY)
                case .down: #expect(b.midY > a.midY)
                }
                at = next; steps += 1
            }
            #expect(steps < 200, "it ends at the edge")
        }
        #expect(AIAppsMap.neighbour(of: nil, .left, in: []) == nil)
    }
}
