import CoreGraphics
import Foundation

/// One chat on the AI apps page, with where it belongs.
public struct AIChat: Sendable, Equatable, Identifiable {
    public var appID: String
    public var appName: String
    public var projectID: String
    public var projectName: String
    /// The project's folder was moved, renamed or deleted.
    public var folderGone: Bool
    public var session: AISession
    /// The same id the list's row has.
    public var id: String { "\(appID)/s/\(session.id)" }
    /// The same id the list's project row has.
    public var groupID: String { "\(appID)/p/\(projectID)" }

    public static func all(in apps: [AIAppStorage]) -> [AIChat] {
        apps.flatMap { app in
            app.projects.flatMap { project in
                project.sessions.map {
                    AIChat(appID: app.id, appName: app.name, projectID: project.id, projectName: project.name,
                           folderGone: project.place == .missing, session: $0)
                }
            }
        }
    }
}

/// The line above the map: what the AI apps' storage is made of.
public enum AIAppsSummary {
    public struct Segment: Sendable, Equatable, Identifiable {
        public enum Kind: Sendable, Equatable { case chats, part, rebuilds, rest }
        public var kind: Kind
        public var name: String
        public var bytes: Int64
        public var id: String { name }
    }

    /// Chats, the two biggest other things by name, what rebuilds by itself,
    /// and the rest. Every byte is in exactly one of them.
    public static func segments(_ apps: [AIAppStorage]) -> [Segment] {
        let chats = apps.flatMap(\.projects).flatMap(\.sessions).reduce(Int64(0)) { $0 + $1.bytes }
        var rebuilds: Int64 = 0
        var named: [(name: String, bytes: Int64)] = []
        for app in apps {
            for part in app.projects.flatMap(\.parts) + app.shared {
                if part.advice == .fine { rebuilds += part.bytes; continue }
                let name = "\(app.name)’s \(part.name.prefix(1).lowercased())\(part.name.dropFirst())"
                if let index = named.firstIndex(where: { $0.name == name }) { named[index].bytes += part.bytes } else { named.append((name, part.bytes)) }
            }
        }
        named.sort { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.name < $1.name }
        let segments = [Segment(kind: .chats, name: "Chats", bytes: chats)]
            + named.prefix(2).map { Segment(kind: .part, name: $0.name, bytes: $0.bytes) }
            + [Segment(kind: .rebuilds, name: "Rebuilds by itself", bytes: rebuilds),
               Segment(kind: .rest, name: "Everything else", bytes: named.dropFirst(2).reduce(0) { $0 + $1.bytes })]
        return segments.filter { $0.bytes > 0 }
    }

    /// What the buttons above the map light up.
    public enum Filter: String, CaseIterable, Sendable, Identifiable {
        case unopened, biggest, folderGone
        public var id: String { rawValue }
        public var title: String {
            switch self {
            case .unopened: return "Not opened in a month"
            case .biggest: return "Biggest"
            case .folderGone: return "Project folder is gone"
            }
        }
    }

    /// Claude deletes chats it hasn't touched for 30 days unless told
    /// otherwise, so a longer limit would often find nothing.
    public static let unopenedDays = 30.0

    /// The chats a button stands for, biggest first. "Biggest" is three, and
    /// nothing when there are too few for that to say anything.
    public static func matches(_ filter: Filter, in chats: [AIChat], now: Date = Date()) -> [AIChat] {
        let sorted = chats.sorted { $0.session.bytes != $1.session.bytes ? $0.session.bytes > $1.session.bytes : $0.id < $1.id }
        switch filter {
        case .unopened:
            let limit = now.addingTimeInterval(-unopenedDays * 86_400)
            return sorted.filter { $0.session.lastUsed.map { $0 < limit } ?? false }
        case .biggest: return sorted.count > 3 ? Array(sorted.prefix(3)) : []
        case .folderGone: return sorted.filter(\.folderGone)
        }
    }
}

/// The map of every chat: a block per chat, sized by what it takes, inside a
/// block per project. Real homes have a hundred projects and hundreds of
/// chats, so what would be too small to read or click is folded together.
public enum AIAppsMap {
    public struct Tile: Sendable, Equatable, Identifiable {
        /// One chat, or the small ones of its project folded together.
        public var chats: [AIChat]
        public var isFolded: Bool
        public var rect: CGRect
        public var bytes: Int64 { chats.reduce(0) { $0 + $1.session.bytes } }
        public var id: String { isFolded ? "more/\(chats.first?.id ?? "")" : chats.first?.id ?? "" }
    }
    public struct Group: Sendable, Equatable, Identifiable {
        public var id: String
        /// nil when small projects are folded into this group.
        public var projectName: String?
        public var appName: String
        public var projectCount: Int
        public var folderGone: Bool
        public var bytes: Int64
        public var rect: CGRect
        /// Height kept free for the name at the top of `rect`; 0 when the group is too low for one.
        public var header: CGFloat
        public var tiles: [Tile]
    }

    public static let smallProjects = "small-projects"
    static let minGroup = CGSize(width: 96, height: 64)
    static let minTile = CGSize(width: 66, height: 34)
    static let groupGap: CGFloat = 10, tileGap: CGFloat = 3, headerHeight: CGFloat = 20

    /// `focus`: only this group, over the whole area.
    public static func layout(_ chats: [AIChat], in size: CGSize, focus: String? = nil) -> [Group] {
        let chats = chats.filter { $0.session.bytes > 0 }
        guard !chats.isEmpty, size.width > 0, size.height > 0 else { return [] }
        var projects: [(id: String, bytes: Int64, chats: [AIChat])] = Dictionary(grouping: chats, by: \.groupID)
            .map { ($0.key, $0.value.reduce(0) { $0 + $1.session.bytes }, $0.value) }
            .sorted { $0.1 != $1.1 ? $0.1 > $1.1 : $0.0 < $1.0 }

        // Projects too small for a block of their own share one.
        let total = projects.reduce(Int64(0)) { $0 + $1.bytes }
        let area = Double(size.width * size.height), least = Double(minGroup.width * minGroup.height)
        let kept = projects.prefix { Double($0.bytes) / Double(total) * area >= least }.count
        if projects.count - kept > 1 {
            let small = projects[kept...]
            projects = projects.prefix(kept) + [(smallProjects, small.reduce(0) { $0 + $1.bytes }, small.flatMap(\.chats))]
        }
        if let focus { projects = projects.filter { $0.id == focus } }
        guard !projects.isEmpty else { return [] }

        // The shared block never gets less than the smallest a block may be.
        let shown = Double(projects.reduce(Int64(0)) { $0 + $1.bytes })
        let floor = Int64((shown * least / area).rounded(.up))
        let full = CGRect(origin: .zero, size: CGSize(width: size.width + groupGap, height: size.height + groupGap))
        let placed = SquarifiedTreemap.layout(items: projects.indices.map { (Int32($0), max(projects[$0].bytes, floor)) }, in: full)
        return placed.map { place in
            let project = projects[Int(place.id)], first = project.chats[0]
            let folded = project.id == smallProjects
            let rect = CGRect(x: place.rect.minX, y: place.rect.minY, width: max(0, place.rect.width - groupGap), height: max(0, place.rect.height - groupGap))
            let header = rect.height >= headerHeight * 2 ? headerHeight : 0
            return Group(id: project.id, projectName: folded ? nil : first.projectName, appName: first.appName,
                         projectCount: folded ? Set(project.chats.map(\.groupID)).count : 1,
                         folderGone: !folded && first.folderGone, bytes: project.bytes, rect: rect, header: header,
                         tiles: tiles(project.chats, in: CGRect(x: rect.minX, y: rect.minY + header, width: rect.width, height: rect.height - header)))
        }
        .sorted { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.id < $1.id }
    }

    private static func tiles(_ chats: [AIChat], in rect: CGRect) -> [Tile] {
        guard rect.width > 0, rect.height > 0 else { return [] }
        let sorted = chats.sorted { $0.session.bytes != $1.session.bytes ? $0.session.bytes > $1.session.bytes : $0.id < $1.id }
        let total = Double(sorted.reduce(Int64(0)) { $0 + $1.session.bytes })
        let area = Double(rect.width * rect.height), least = Double(minTile.width * minTile.height)
        var kept = sorted.prefix { Double($0.session.bytes) / total * area >= least }.count
        if sorted.count - kept == 1 { kept += 1 }   // one left over is shown as itself
        kept = max(1, kept)
        let rest = Array(sorted[kept...])
        let floor = Int64((total * least / area).rounded(.up))
        var items = (0..<kept).map { (id: Int32($0), size: sorted[$0].session.bytes) }
        if !rest.isEmpty { items.append((Int32(kept), max(rest.reduce(0) { $0 + $1.session.bytes }, floor))) }
        let full = CGRect(x: rect.minX, y: rect.minY, width: rect.width + tileGap, height: rect.height + tileGap)
        return SquarifiedTreemap.layout(items: items, in: full).map { place in
            let folded = Int(place.id) == kept
            return Tile(chats: folded ? rest : [sorted[Int(place.id)]], isFolded: folded,
                        rect: CGRect(x: place.rect.minX, y: place.rect.minY,
                                     width: max(0, place.rect.width - tileGap), height: max(0, place.rect.height - tileGap)))
        }
    }

    public enum Direction: Sendable { case left, right, up, down }

    /// The tile an arrow key goes to: the nearest one whose middle lies that way.
    public static func neighbour(of id: String?, _ direction: Direction, in groups: [Group]) -> String? {
        let tiles = groups.flatMap(\.tiles)
        guard let id, let from = tiles.first(where: { $0.id == id })?.rect else { return tiles.first?.id }
        func distance(_ to: CGRect) -> CGFloat? {
            let dx = to.midX - from.midX, dy = to.midY - from.midY
            let (along, across): (CGFloat, CGFloat)
            switch direction {
            case .left: (along, across) = (-dx, gap(from.minY, from.maxY, to.minY, to.maxY))
            case .right: (along, across) = (dx, gap(from.minY, from.maxY, to.minY, to.maxY))
            case .up: (along, across) = (-dy, gap(from.minX, from.maxX, to.minX, to.maxX))
            case .down: (along, across) = (dy, gap(from.minX, from.maxX, to.minX, to.maxX))
            }
            return along > 0.5 ? along + across * 3 : nil   // straight ahead beats a nearer one to the side
        }
        return tiles.compactMap { tile in distance(tile.rect).map { (tile.id, $0) } }.min { $0.1 < $1.1 }?.0 ?? id
    }

    /// How far two spans are apart; 0 when they overlap.
    private static func gap(_ a0: CGFloat, _ a1: CGFloat, _ b0: CGFloat, _ b1: CGFloat) -> CGFloat { max(0, max(b0 - a1, a0 - b1)) }
}
