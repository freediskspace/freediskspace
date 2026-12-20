import DiskMapCore
import SwiftUI

/// AI apps (issue #73): a line of what their storage is made of, buttons that
/// light chats up, and a map of every chat. The list of everything else is one
/// switch away. Only a Claude chat can be added to the basket, one at a time
/// and never by itself (issue #79).
struct AIAppsPage: View {
    @ObservedObject var model: ScanModel
    @Environment(\.widthClass) private var widthClass
    @AppStorage("HideAISessionTitles") private var hidesTitles = false
    @AppStorage("AIAppsShowsList") private var showsList = false

    @State private var selection: String?
    @State private var query = ""
    @State private var filter: AIAppsSummary.Filter?
    /// The project shown on its own on the map.
    @State private var focus: String?
    @State private var open: Set<String> = []
    @State private var sort: AIAppRow.Sort = .size
    @State private var started = false
    /// A render shows the list without that becoming the person's choice.
    @State private var rendersList = false

    private var apps: [AIAppStorage] { model.cachedAIApps }

    var body: some View {
        HStack(spacing: 0) {
            main.frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            if widthClass != .compact || selection != nil {
                Rectangle().fill(DiskMapTheme.line).frame(width: 1)
                AIAppsInspector(model: model, selection: selection, hidesTitles: hidesTitles)
                    .frame(width: widthClass == .compact ? 300 : widthClass == .regular ? 320 : 360)
                    .frame(maxHeight: .infinity)
                    .background(DiskMapTheme.sidebar)
            }
        }
        .background(DiskMapTheme.page)
        .catalogGate(.aiApps, model: model, title: "Reading AI apps…")
        .onAppear(perform: start)
        // Search looks at every project, not only the one shown.
        .onChange(of: query) { _, query in if !query.isEmpty { focus = nil } }
        .onChange(of: apps) { _, _ in start(); if let focus, !chats.contains(where: { $0.groupID == focus }), focus != AIAppsMap.smallProjects { self.focus = nil } }
        .task {
            // Chats open and close while the page is up.
            while !Task.isCancelled {
                await model.refreshLiveSessions()
                try? await Task.sleep(nanoseconds: 5_000_000_000)
            }
        }
    }

    private var chats: [AIChat] { AIChat.all(in: apps) }

    @ViewBuilder
    private var main: some View {
        if apps.isEmpty {
            DiskMapEmptyState(symbol: "bubble.left.and.bubble.right", title: "No AI apps in this scan",
                              message: "freedisk.space looks for Claude, Codex and Cursor in your home folder.", dusty: .curious)
        } else {
            let chats = chats
            let lit = filter.map { Set(AIAppsSummary.matches($0, in: chats).map(\.id)) }
            let list = showsList || rendersList || chats.isEmpty   // Cursor alone: its chats share one file, so there is nothing to map
            VStack(alignment: .leading, spacing: widthClass.gap) {
                header
                AIAppsSummaryBar(segments: AIAppsSummary.segments(apps))
                if !chats.isEmpty { filters(chats) }
                VStack(alignment: .leading, spacing: 10) {
                    controls(list: list, hasChats: !chats.isEmpty, lit: lit?.count, of: chats.count)
                    if list, let lit, widthClass == .compact { shownCount(lit.count, of: chats.count) }
                    if list {
                        AIAppsList(model: model, selection: $selection, open: $open, sort: sort, query: query, only: lit,
                                   hidesTitles: hidesTitles, compact: widthClass == .compact)
                    } else {
                        map(chats.filter { AIAppRow.hit($0, query) }, lit: lit)
                    }
                }
            }
            .padding(.horizontal, widthClass.pagePadding)
            .padding(.top, widthClass == .compact ? 14 : 20)
            .padding(.bottom, widthClass.pagePadding)
        }
    }

    private var header: some View {
        (Text("AI apps").foregroundColor(DiskMapTheme.ink)
         + Text(" · ").foregroundColor(DiskMapTheme.ink3)
         + Text(ByteFormat.hero(apps.reduce(0) { $0 + $1.bytes })).foregroundColor(DiskMapTheme.ink))
            .font(DiskMapType.pageTitle)
            .lineLimit(1)
            .accessibilityAddTraits(.isHeader)
    }

    /// The oldest chats start lit, and the biggest of them is selected.
    private func start() {
        guard !started, let first = apps.first else { return }
        started = true
        let chats = chats
        open = [first.id]
        filter = AIAppsSummary.matches(.unopened, in: chats).isEmpty ? nil : .unopened
        selection = biggest(chats) ?? first.id
        // Renders only: the list, with the biggest project open.
        if SnapshotHarness.restState == "ai-list" {
            rendersList = true
            filter = nil
            if let project = first.projects.first { open.formUnion(["\(first.id)/p/\(project.id)", "\(first.id)/shared"]) }
            selection = biggest(chats)
        }
    }

    private func biggest(_ chats: [AIChat]) -> String? {
        (filter.map { AIAppsSummary.matches($0, in: chats) } ?? chats).max { $0.session.bytes < $1.session.bytes }?.id
    }

    // MARK: Buttons

    private func filters(_ chats: [AIChat]) -> some View {
        let found = AIAppsSummary.Filter.allCases.map { ($0, AIAppsSummary.matches($0, in: chats)) }.filter { !$0.1.isEmpty }
        return HStack(spacing: 8) {
            ForEach(found, id: \.0) { item, matches in
                FilterButton(title: item.title, detail: "\(countLabel(matches.count, "chat")) · \(ByteFormat.string(matches.reduce(0) { $0 + $1.session.bytes }))",
                             isOn: filter == item) {
                    filter = filter == item ? nil : item
                    if filter != nil { selection = matches.first?.id }
                }
                .accessibilityIdentifier("ai-filter-\(item.rawValue)")
            }
        }
    }

    private func controls(list: Bool, hasChats: Bool, lit: Int?, of count: Int) -> some View {
        HStack(spacing: 10) {
            if hasChats {
                SegmentSwitch(items: [.init(title: "Map", isOn: !list) { showsList = false }, .init(title: "List", isOn: list) { showsList = true }])
                    .accessibilityIdentifier("ai-view")
            }
            if !list, let focus {
                Button { self.focus = nil } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "chevron.left").font(.system(size: 10, weight: .semibold))
                        Text("All projects")
                    }
                }
                .buttonStyle(SecondaryButtonStyle())
                Text(focus == AIAppsMap.smallProjects ? "Smaller projects" : chats.first { $0.groupID == focus }?.projectName ?? "")
                    .font(DiskMapType.bodyEmphasis).foregroundStyle(DiskMapTheme.ink).lineLimit(1).truncationMode(.middle)
            }
            if list { ListDropdown(label: "Sort", options: AIAppRow.Sort.allCases, selection: $sort, title: \.title) }
            Toggle("Hide titles", isOn: $hidesTitles)
                .toggleStyle(.checkbox)
                .font(DiskMapType.secondary)
                .fixedSize()
                .help("Shows chat numbers instead of titles, for screenshots and shared screens.")
                .accessibilityIdentifier("ai-hide-titles")
            Spacer(minLength: 4)
            if list, let lit, widthClass != .compact { shownCount(lit, of: count) }
            DiskMapSearchField(placeholder: "Find a project or title", text: $query)
                .frame(maxWidth: widthClass == .compact ? 180 : 260)
        }
        .frame(minHeight: 32)
    }

    /// The list leaves the others out, so it says so. On its own line in a small window.
    private func shownCount(_ lit: Int, of count: Int) -> some View {
        HStack(spacing: 10) {
            Text("\(lit) of \(countLabel(count, "chat"))").font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3).lineLimit(1)
            Button("Show all") { filter = nil }.buttonStyle(LinkButtonStyle())
        }
        .fixedSize()
    }

    // MARK: Map

    @ViewBuilder
    private func map(_ chats: [AIChat], lit: Set<String>?) -> some View {
        if chats.isEmpty {
            DiskMapEmptyState(symbol: "magnifyingglass", title: "Nothing matches", message: "Search looks at project names, chat titles and folders.")
        } else {
            AIAppsMapView(chats: chats, lit: lit, running: model.liveClaudeSessions.ids, hidesTitles: hidesTitles,
                          namesApps: Set(chats.map(\.appID)).count > 1, selection: $selection, focus: $focus) { tile in
                // Still too many for the map: the list has them all.
                guard let chat = tile.chats.first else { return }
                open.formUnion([chat.appID] + tile.chats.map(\.groupID))
                selection = chat.id
                filter = nil
                showsList = true
            } reveal: { id in
                AIAppsInspector.reveal([AIAppsInspector.path(ofChat: id, model: model)].compactMap { $0 })
            }
            .frame(maxWidth: .infinity, minHeight: 160, maxHeight: .infinity)
        }
    }
}

/// "Not opened in a month / 5 chats · 2.4 GB": lights those chats up.
private struct FilterButton: View {
    var title: String
    var detail: String
    var isOn: Bool
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 9, style: .continuous)
        Button(action: action) {
            VStack(alignment: .leading, spacing: 3) {
                Text(title).font(DiskMapType.bodyEmphasis).foregroundStyle(DiskMapTheme.ink).lineLimit(1)
                Text(detail).font(DiskMapType.figureSmall).foregroundStyle(DiskMapTheme.ink2).lineLimit(1)
            }
            .padding(.horizontal, 12).padding(.vertical, 9)
            .frame(maxWidth: 260, alignment: .leading)
            .background(shape.fill(isOn ? DiskMapTheme.accentWash : DiskMapTheme.card).overlay(shape.fill(hovering && !isOn ? DiskMapTheme.hover : .clear)))
            .overlay(shape.stroke(isOn ? DiskMapTheme.accent : DiskMapTheme.line, lineWidth: 1))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .accessibilityLabel("\(title), \(detail)")
        .accessibilityAddTraits(isOn ? .isSelected : [])
        .accessibilityHint("Lights them up on the map")
    }
}

/// One thin bar and its legend.
struct AIAppsSummaryBar: View {
    var segments: [AIAppsSummary.Segment]

    var body: some View {
        let total = max(1, segments.reduce(Int64(0)) { $0 + $1.bytes })
        VStack(alignment: .leading, spacing: 8) {
            GeometryReader { geo in
                let room = max(0, geo.size.width - CGFloat(max(0, segments.count - 1)) * 2)
                HStack(spacing: 2) {
                    ForEach(segments) { segment in
                        Rectangle().fill(Self.color(segment, segments)).frame(width: max(2, room * CGFloat(Double(segment.bytes) / Double(total))))
                    }
                }
            }
            .frame(height: 8)
            .clipShape(RoundedRectangle(cornerRadius: 3, style: .continuous))
            .accessibilityHidden(true)
            FlowLayout(spacing: 18, lineSpacing: 4) {
                ForEach(segments) { segment in
                    HStack(spacing: 6) {
                        RoundedRectangle(cornerRadius: 2).fill(Self.color(segment, segments)).frame(width: 8, height: 8)
                        Text(segment.name).font(DiskMapType.secondary).foregroundStyle(segment.kind == .chats ? DiskMapTheme.accentDeep : DiskMapTheme.ink2)
                        Text(ByteFormat.string(segment.bytes)).font(DiskMapType.figureSmall).foregroundStyle(DiskMapTheme.ink)
                    }
                    .lineLimit(1)
                    .accessibilityElement(children: .combine)
                }
            }
        }
    }

    /// Chats are violet, everything else is a grey.
    private static func color(_ segment: AIAppsSummary.Segment, _ all: [AIAppsSummary.Segment]) -> Color {
        guard segment.kind != .chats else { return DiskMapTheme.accent }
        let others = all.filter { $0.kind != .chats }
        let index = others.firstIndex(of: segment) ?? 0
        return DiskMapTheme.ink.opacity([0.5, 0.36, 0.24, 0.14][min(index, 3)])
    }
}

/// The map itself (AIAppsMap lays it out).
private struct AIAppsMapView: View {
    var chats: [AIChat]
    /// What a button lit up; nil when none is on.
    var lit: Set<String>?
    var running: Set<String>
    var hidesTitles: Bool
    var namesApps: Bool
    @Binding var selection: String?
    @Binding var focus: String?
    /// The small chats of a project that is already shown on its own.
    var openList: (AIAppsMap.Tile) -> Void
    var reveal: (String) -> Void

    @FocusState private var focused: Bool
    /// A folded tile reached with the arrow keys: it isn't a chat, so the page doesn't know it.
    @State private var folded: String?

    var body: some View {
        GeometryReader { geo in
            let groups = AIAppsMap.layout(chats, in: geo.size, focus: focus)
            ZStack(alignment: .topLeading) {
                ForEach(groups) { group in
                    if group.header > 0 { header(group) }
                    ForEach(group.tiles) { tile in
                        TileView(tile: tile, title: title(tile), state: state(tile), isRunning: !tile.isFolded && running.contains(tile.chats[0].session.id),
                                 isSelected: isSelected(tile)) { press(tile, group.id) }
                            .frame(width: tile.rect.width, height: tile.rect.height)
                            .offset(x: tile.rect.minX, y: tile.rect.minY)
                    }
                }
            }
            .frame(width: geo.size.width, height: geo.size.height, alignment: .topLeading)
            .focusable()
            .focused($focused)
            .focusEffectDisabled()
            .onKeyPress(keys: [.leftArrow, .rightArrow, .upArrow, .downArrow, .return, .escape], phases: [.down, .repeat]) { key($0, groups) }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Map of your chats")
        .accessibilityIdentifier("ai-apps-map")
    }

    private func header(_ group: AIAppsMap.Group) -> some View {
        let name = group.projectName.map { $0 + (namesApps ? " · \(group.appName)" : "") } ?? countLabel(group.projectCount, "smaller project")
        return Button { if focus == nil { focus = group.id } } label: {
            HStack(spacing: 5) {
                Text(name).font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink2).lineLimit(1).truncationMode(.middle).layoutPriority(1)
                if group.folderGone, group.rect.width > 190 { Text("folder is gone").font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3).lineLimit(1) }
                Spacer(minLength: 0)
            }
            .frame(width: group.rect.width, height: group.header - 2)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .offset(x: group.rect.minX, y: group.rect.minY)
        .help(focus == nil ? "Show only \(group.projectName ?? "the smaller projects")" : name)
        .accessibilityLabel("\(name), \(ByteFormat.string(group.bytes))")
        .accessibilityHint(focus == nil ? "Shows only this project" : "")
    }

    private func title(_ tile: AIAppsMap.Tile) -> String {
        tile.isFolded ? "\(tile.chats.count) more" : AIAppRow.title(tile.chats[0].session, hidden: hidesTitles)
    }

    private func state(_ tile: AIAppsMap.Tile) -> TileView.State {
        guard let lit else { return .plain }
        let matching = tile.chats.filter { lit.contains($0.id) }.count
        return matching == tile.chats.count ? .lit : matching > 0 ? .partlyLit : .dimmed
    }

    private func isSelected(_ tile: AIAppsMap.Tile) -> Bool { folded.map { $0 == tile.id } ?? (tile.id == selection) }

    private func press(_ tile: AIAppsMap.Tile, _ group: String) {
        focused = true
        folded = nil
        guard tile.isFolded else { selection = tile.id; return }
        // More of a project's chats fit when it has the map to itself.
        if focus == nil { focus = group } else { openList(tile) }
    }

    private func key(_ press: KeyPress, _ groups: [AIAppsMap.Group]) -> KeyPress.Result {
        let tiles = groups.flatMap(\.tiles)
        let at = folded ?? selection
        func go(_ direction: AIAppsMap.Direction) -> KeyPress.Result {
            guard let next = AIAppsMap.neighbour(of: at, direction, in: groups), let tile = tiles.first(where: { $0.id == next }) else { return .ignored }
            if tile.isFolded { folded = next } else { folded = nil; selection = next }
            return .handled
        }
        switch press.key {
        case .leftArrow: return go(.left)
        case .rightArrow: return go(.right)
        case .upArrow: return go(.up)
        case .downArrow: return go(.down)
        case .escape:
            guard focus != nil else { return .ignored }
            focus = nil
            return .handled
        default:
            guard let tile = tiles.first(where: { $0.id == at }),
                  let group = groups.first(where: { $0.tiles.contains(tile) }) else { return .ignored }
            if tile.isFolded { self.press(tile, group.id) } else { reveal(tile.id) }
            return .handled
        }
    }
}

private struct TileView: View {
    /// Partly lit: some of the small chats folded into it.
    enum State { case plain, lit, partlyLit, dimmed }
    var tile: AIAppsMap.Tile
    var title: String
    var state: State
    var isRunning: Bool
    var isSelected: Bool
    var action: () -> Void
    @SwiftUI.State private var hovering = false

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 6, style: .continuous)
        let ink: Color = state == .lit ? DiskMapTheme.onLitTile : state == .dimmed ? DiskMapTheme.ink2 : DiskMapTheme.ink
        let fill: Color = switch state {
        case .lit: DiskMapTheme.accent
        case .partlyLit: DiskMapTheme.accentWash
        case .dimmed: DiskMapTheme.card
        case .plain: DiskMapTheme.soft
        }
        let edge: Color = isSelected ? DiskMapTheme.ink : state == .partlyLit ? DiskMapTheme.accent : state == .lit ? .clear : DiskMapTheme.line
        let size = ByteFormat.string(tile.bytes)
        Button(action: action) {
            ZStack(alignment: .topLeading) {
                shape.fill(fill)
                if hovering { shape.fill(state == .lit ? Color.white.opacity(0.14) : DiskMapTheme.hover) }
                if tile.rect.width >= 36, tile.rect.height >= 18 {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(title).font(DiskMapType.secondary).lineLimit(tile.rect.height >= 62 ? 2 : 1)
                        if tile.rect.height >= 40 { Text(size).font(DiskMapType.figureSmall).opacity(0.85).lineLimit(1) }
                    }
                    .foregroundStyle(ink)
                    .multilineTextAlignment(.leading)
                    .padding(.horizontal, 7).padding(.top, tile.rect.height >= 24 ? 4 : 1)
                    .padding(.trailing, isRunning ? 8 : 0)
                }
                shape.strokeBorder(edge, lineWidth: isSelected ? 2 : 1)
                if isRunning {
                    Circle().fill(state == .lit ? DiskMapTheme.onLitTile : DiskMapTheme.accent).frame(width: 6, height: 6)
                        .frame(maxWidth: .infinity, alignment: .trailing).padding(7)
                }
            }
            .contentShape(shape)
            .clipShape(shape)
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .help(tile.isFolded ? "\(title), \(size) together. Click to see them." : "\(title), \(size)\(age.isEmpty ? "" : ", \(age)")\(isRunning ? ". Open now." : "")")
        .accessibilityLabel(["\(title)", tile.isFolded ? tile.chats[0].projectName : "", size, age, isRunning ? "open now" : "", state == .lit ? "lit up" : state == .partlyLit ? "some lit up" : ""]
            .filter { !$0.isEmpty }.joined(separator: ", "))
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    private var age: String { tile.isFolded ? "" : AIAppRow.age(tile.chats[0].session.lastUsed) }
}
