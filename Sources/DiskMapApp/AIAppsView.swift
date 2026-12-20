import AppKit
import DiskMapCore
import SwiftUI

/// One line of the AI apps list. The tree is flattened so the list stays lazy
/// with thousands of sessions, and arrows can walk it.
struct AIAppRow: Identifiable, Equatable {
    enum Kind: Equatable {
        case app(AIAppStorage)
        case project(AIProject, app: String)
        case session(AISession, project: AIProject, app: String)
        /// "Not tied to a session".
        case shared(AIAppStorage)
        case part(AIPart, owner: String)
    }
    var id: String
    var level: Int
    var kind: Kind
    var canOpen: Bool
    var isOpen: Bool

    var bytes: Int64 {
        switch kind {
        case .app(let app): return app.bytes
        case .project(let project, _): return project.bytes
        case .session(let session, _, _): return session.bytes
        case .shared(let app): return app.shared.reduce(0) { $0 + $1.bytes }
        case .part(let part, _): return part.bytes
        }
    }

    enum Sort: String, CaseIterable, Identifiable {
        case size, lastUsed, name
        var id: String { rawValue }
        var title: String {
            switch self {
            case .size: return "Biggest first"
            case .lastUsed: return "Last used"
            case .name: return "Name"
            }
        }
    }

    /// The visible rows. A search opens whatever holds a match.
    static func rows(_ apps: [AIAppStorage], open: Set<String>, query: String = "", sort: Sort = .size) -> [AIAppRow] {
        let wanted = query.trimmingCharacters(in: .whitespaces)
        func hit(_ text: String?) -> Bool { text?.localizedCaseInsensitiveContains(wanted) == true }
        var rows: [AIAppRow] = []
        for app in apps {
            let searching = !wanted.isEmpty && !hit(app.name)
            let projects: [(project: AIProject, sessions: [AISession], parts: [AIPart])] = app.projects.compactMap { project in
                guard searching, !hit(project.name), !hit(project.path) else { return (project, project.sessions, project.parts) }
                let sessions = project.sessions.filter { hit($0.title) || $0.id.hasPrefix(wanted.lowercased()) }
                let parts = project.parts.filter { hit($0.name) }
                return sessions.isEmpty && parts.isEmpty ? nil : (project, sessions, parts)
            }
            let shared = searching ? app.shared.filter { hit($0.name) } : app.shared
            if searching, projects.isEmpty, shared.isEmpty { continue }

            let appOpen = open.contains(app.id) || searching
            rows.append(AIAppRow(id: app.id, level: 0, kind: .app(app), canOpen: !(app.projects.isEmpty && app.shared.isEmpty), isOpen: appOpen))
            guard appOpen else { continue }

            // Groups under the app. Sorted by size, "Not tied to a session"
            // takes its place among the projects; otherwise it comes last.
            var groups: [(bytes: Int64, rows: [AIAppRow])] = []
            for (project, sessions, parts) in projects.sorted(by: { ordered($0.project, $1.project, sort) }) {
                let id = "\(app.id)/p/\(project.id)"
                let isOpen = open.contains(id) || searching
                var group = [AIAppRow(id: id, level: 1, kind: .project(project, app: app.name), canOpen: true, isOpen: isOpen)]
                if isOpen {
                    group += sessions.sorted(by: { ordered($0, $1, sort) }).map {
                        AIAppRow(id: "\(app.id)/s/\($0.id)", level: 2, kind: .session($0, project: project, app: app.name), canOpen: false, isOpen: false)
                    }
                    let own = parts.map { AIAppRow(id: "\(id)/\($0.name)", level: 2, kind: .part($0, owner: project.name), canOpen: false, isOpen: false) }
                    group = [group[0]] + (sort == .size ? merged(Array(group.dropFirst()), own) : group.dropFirst() + own)
                }
                groups.append((project.bytes, group))
            }
            if !shared.isEmpty {
                // With no projects to set them apart from, the parts sit right
                // under the app.
                let alone = app.projects.isEmpty
                let id = "\(app.id)/shared"
                let isOpen = alone || open.contains(id) || searching
                var group = alone ? [] : [AIAppRow(id: id, level: 1, kind: .shared(app), canOpen: true, isOpen: isOpen)]
                if isOpen {
                    group += shared.map { AIAppRow(id: "\(id)/\($0.name)", level: alone ? 1 : 2, kind: .part($0, owner: app.name), canOpen: false, isOpen: false) }
                }
                let bytes = shared.reduce(Int64(0)) { $0 + $1.bytes }
                let at = sort == .size ? groups.firstIndex { $0.bytes < bytes } ?? groups.endIndex : groups.endIndex
                groups.insert((bytes, group), at: at)
            }
            rows += groups.flatMap(\.rows)
        }
        return rows
    }

    /// Two lists that are each biggest first, as one.
    private static func merged(_ a: [AIAppRow], _ b: [AIAppRow]) -> [AIAppRow] {
        var out: [AIAppRow] = []
        var i = 0, j = 0
        while i < a.count || j < b.count {
            if j >= b.count || (i < a.count && a[i].bytes >= b[j].bytes) { out.append(a[i]); i += 1 } else { out.append(b[j]); j += 1 }
        }
        return out
    }

    private static func ordered(_ a: AIProject, _ b: AIProject, _ sort: Sort) -> Bool {
        switch sort {
        case .size: return a.bytes > b.bytes
        case .lastUsed: return lastUsed(a) > lastUsed(b)
        case .name: return a.name.localizedStandardCompare(b.name) == .orderedAscending
        }
    }

    private static func ordered(_ a: AISession, _ b: AISession, _ sort: Sort) -> Bool {
        switch sort {
        case .size: return a.bytes > b.bytes
        case .lastUsed: return (a.lastUsed ?? .distantPast) > (b.lastUsed ?? .distantPast)
        case .name: return (a.title ?? "~").localizedStandardCompare(b.title ?? "~") == .orderedAscending
        }
    }

    static func lastUsed(_ project: AIProject) -> Date { project.sessions.compactMap(\.lastUsed).max() ?? .distantPast }

    /// A session's name on screen. Hidden titles show the start of the id.
    static func title(_ session: AISession, hidden: Bool) -> String {
        guard !hidden, let title = session.title else { return "Session \(session.id.prefix(8))" }
        return title
    }

    static func projectName(_ project: AIProject, home: String = NSHomeDirectory()) -> String {
        project.path == home ? "Home folder" : project.name
    }

    static func age(_ date: Date?) -> String {
        guard let date, date > .distantPast else { return "" }
        return RelativeAge.short(day: Int32(date.timeIntervalSince1970 / 86_400))
    }

    static func advice(_ advice: CleanupAdvice) -> String {
        switch advice {
        case .fine: return "Safe to remove"
        case .review: return "Check first"
        case .warn: return "Can’t be recreated"
        case .never: return "Never moved"
        }
    }
}

/// Developer › AI apps (issue #73): what Claude, Codex and Cursor keep, by
/// project and session. Only a Claude session can be added to the basket, one
/// at a time and never by itself (issue #79).
struct AIAppsList: View {
    @ObservedObject var model: ScanModel
    @Binding var selection: String?
    @Binding var query: String
    @Binding var hidesTitles: Bool
    var compact: Bool

    @State private var open: Set<String> = []
    @State private var openedOnce = false
    @State private var sort: AIAppRow.Sort = .size

    private var apps: [AIAppStorage] { model.cachedAIApps }

    var body: some View {
        Group {
            if apps.isEmpty {
                DiskMapEmptyState(symbol: "sparkles", title: "No AI apps in this scan",
                                  message: "freedisk.space looks for Claude, Codex and Cursor in your home folder.", dusty: .curious)
            } else {
                let rows = AIAppRow.rows(apps, open: open, query: query, sort: sort)
                VStack(alignment: .leading, spacing: 10) {
                    controls
                    if rows.isEmpty {
                        DiskMapEmptyState(symbol: "magnifyingglass", title: "Nothing matches",
                                          message: "Search looks at project names, session titles and folders.")
                    } else {
                        list(rows)
                    }
                }
            }
        }
        .catalogGate(.aiApps, model: model, title: "Reading AI apps…")
        .onAppear(perform: openBiggest)
        .task {
            // Sessions open and close while the page is up.
            while !Task.isCancelled {
                await model.refreshLiveSessions()
                try? await Task.sleep(nanoseconds: 5_000_000_000)
            }
        }
        .onChange(of: model.cachedAIApps) { _, _ in openBiggest() }
    }

    /// The biggest app starts open, and its biggest project is selected.
    private func openBiggest() {
        guard !openedOnce, let first = apps.first else { return }
        openedOnce = true
        open = [first.id]
        if SnapshotHarness.restState == "ai-open", let project = first.projects.first {
            open.formUnion(["\(first.id)/p/\(project.id)", "\(first.id)/shared"])
            selection = project.sessions.first.map { "\(first.id)/s/\($0.id)" } ?? first.id
        } else {
            selection = first.id
        }
    }

    private var controls: some View {
        HStack(spacing: 10) {
            ListDropdown(label: "Sort", options: AIAppRow.Sort.allCases, selection: $sort, title: \.title)
            Toggle("Hide titles", isOn: $hidesTitles)
                .toggleStyle(.checkbox)
                .font(DiskMapType.secondary)
                .help("Shows session numbers instead of titles, for screenshots and shared screens.")
                .accessibilityIdentifier("ai-hide-titles")
            Spacer(minLength: 8)
            if !compact, let missing = outsideLine {
                Text(missing).font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3).lineLimit(1).truncationMode(.middle)
                    .help(apps.flatMap(\.outsideScan).joined(separator: "\n"))
            }
        }
    }

    private var outsideLine: String? {
        let folders = apps.flatMap(\.outsideScan)
        guard let first = folders.first else { return nil }
        return folders.count == 1 ? "Not in this scan: \(CanonicalPath.displayPath(absolutePath: first))"
            : "\(folders.count) AI folders are outside this scan"
    }

    private func list(_ rows: [AIAppRow]) -> some View {
        let largest = max(1, apps.first?.bytes ?? 1)
        return ScrollView {
            LazyVStack(spacing: 0) {
                ForEach(rows) { row in
                    AIAppRowView(row: row, isRunning: isRunning(row), share: Double(row.bytes) / Double(largest), selected: selection == row.id,
                                 hidesTitles: hidesTitles, compact: compact) {
                        selection = row.id
                    } toggle: {
                        toggle(row)
                    }
                    .id(row.id)
                }
            }
            .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(DiskMapTheme.card))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
            .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
        }
        .listKeyboard(ids: rows.map(\.id), selection: $selection, path: { id in
            rows.first { $0.id == id }.flatMap { AIAppsInspector.mainPath($0, model: model) }
        })
        .onKeyPress(keys: [.leftArrow, .rightArrow], phases: .down) { press in
            guard let id = selection, let row = rows.first(where: { $0.id == id }) else { return .ignored }
            if row.canOpen, row.isOpen != (press.key == .rightArrow) { toggle(row); return .handled }
            guard press.key == .leftArrow, let index = rows.firstIndex(of: row),
                  let parent = rows[..<index].last(where: { $0.level < row.level }) else { return .ignored }
            selection = parent.id
            return .handled
        }
        .accessibilityIdentifier("ai-apps-list")
    }

    private func isRunning(_ row: AIAppRow) -> Bool {
        if case .session(let session, _, "Claude") = row.kind { return model.liveClaudeSessions.ids.contains(session.id) }
        return false
    }

    private func toggle(_ row: AIAppRow) {
        guard row.canOpen else { return }
        if open.contains(row.id) { open.remove(row.id) } else { open.insert(row.id) }
    }
}

private struct AIAppRowView: View {
    var row: AIAppRow
    var isRunning: Bool
    var share: Double
    var selected: Bool
    var hidesTitles: Bool
    var compact: Bool
    var select: () -> Void
    var toggle: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            Button(action: toggle) {
                Image(systemName: "chevron.right")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(DiskMapTheme.ink3)
                    .rotationEffect(.degrees(row.isOpen ? 90 : 0))
                    .frame(width: 18, height: 28)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .opacity(row.canOpen ? 1 : 0)
            .disabled(!row.canOpen)
            .accessibilityHidden(true)
            Image(systemName: symbol)
                .font(.system(size: row.level == 0 ? 14 : 12, weight: .medium))
                .foregroundStyle(row.level == 0 ? DiskMapTheme.ink : DiskMapTheme.ink3)
                .frame(width: 18)
            Text(name)
                .font(row.level == 0 ? DiskMapType.heading : row.level == 1 ? DiskMapType.bodyEmphasis : DiskMapType.body)
                .foregroundStyle(DiskMapTheme.ink)
                .lineLimit(1).truncationMode(.tail)
                .layoutPriority(1)
            if !detail.isEmpty {
                Text(detail).font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3).lineLimit(1).truncationMode(.middle)
            }
            Spacer(minLength: 8)
            if isRunning { BoardTag(text: "Open now", tone: .accent) }
            if !trailing.isEmpty {
                Text(trailing).font(DiskMapType.figureSmall).foregroundStyle(tint).lineLimit(1).fixedSize()
            }
            if !compact, row.level < 2 {
                Capsule().fill(DiskMapTheme.line).frame(width: 64, height: 4)
                    .overlay(alignment: .leading) {
                        Capsule().fill(DiskMapTheme.accent).frame(width: max(2, 64 * min(1, share)), height: 4)
                    }
                    .accessibilityHidden(true)
            }
            Text(ByteFormat.string(row.bytes))
                .font(row.level == 0 ? DiskMapType.figureStrong : DiskMapType.figure)
                .foregroundStyle(DiskMapTheme.ink)
                .lineLimit(1).fixedSize()
                .frame(minWidth: 72, alignment: .trailing)
        }
        .padding(.leading, 10 + CGFloat(row.level) * 22)
        .padding(.trailing, 18)
        .frame(height: row.level == 0 ? 48 : 36)
        .background(selected ? DiskMapTheme.accentWash : Color.clear)
        .overlay(alignment: .leading) { if selected { Rectangle().fill(DiskMapTheme.accent).frame(width: 3) } }
        .overlay(alignment: .bottom) { Rectangle().fill(DiskMapTheme.line).frame(height: 1) }
        .contentShape(Rectangle())
        .onTapGesture(perform: select)
        .simultaneousGesture(TapGesture(count: 2).onEnded { if row.canOpen { toggle() } })
        .accessibilityElement(children: .ignore)
        .accessibilityLabel([name, isRunning ? "open now" : "", ByteFormat.string(row.bytes), detail, trailing].filter { !$0.isEmpty }.joined(separator: ", "))
        .accessibilityValue(row.canOpen ? (row.isOpen ? "Open" : "Closed") : "")
        .accessibilityAddTraits(selected ? [.isSelected, .isButton] : .isButton)
        .accessibilityAction(named: row.isOpen ? "Close" : "Open") { toggle() }
    }

    private var symbol: String {
        switch row.kind {
        case .app(let app): return app.id == "cursor" ? "cursorarrow" : app.id == "codex" ? "terminal" : "sparkles"
        case .project(let project, _): return project.place == .missing ? "questionmark.folder" : "folder"
        case .session: return "bubble.left"
        case .shared: return "tray.full"
        case .part(let part, _): return part.advice == .never ? "lock" : "shippingbox"
        }
    }

    private var name: String {
        switch row.kind {
        case .app(let app): return app.name
        case .project(let project, _): return AIAppRow.projectName(project)
        case .session(let session, _, _): return AIAppRow.title(session, hidden: hidesTitles)
        case .shared: return "Not tied to a session"
        case .part(let part, _): return part.name
        }
    }

    private var detail: String {
        switch row.kind {
        case .app(let app):
            if app.sessionsNotRecognised { return "Session format not recognised" }
            return app.listsSessions ? "\(countLabel(app.sessionCount, "session")) in \(countLabel(app.projects.count, "project"))" : "By folder"
        case .project(let project, _):
            let count = countLabel(project.sessions.count, "session")
            return project.place == .missing ? "\(count) · project folder is gone" : count
        case .session(let session, _, _):
            return session.helperCount > 0 ? countLabel(session.helperCount, "helper") : ""
        case .shared, .part: return ""
        }
    }

    private var trailing: String {
        switch row.kind {
        case .project(let project, _): return AIAppRow.age(AIAppRow.lastUsed(project))
        case .session(let session, _, _): return AIAppRow.age(session.lastUsed)
        case .part(let part, _): return AIAppRow.advice(part.advice)
        case .app, .shared: return ""
        }
    }

    private var tint: Color {
        if case .part(let part, _) = row.kind, part.advice == .fine { return DiskMapTheme.accentDeep }
        return DiskMapTheme.ink3
    }
}

/// The side panel: where the selected thing lives, what fills it and what
/// losing it would mean.
struct AIAppsInspector: View {
    @ObservedObject var model: ScanModel
    var selection: String?
    var hidesTitles: Bool

    private var row: AIAppRow? {
        guard let selection else { return nil }
        let everything = Set(model.cachedAIApps.flatMap { app in
            [app.id, "\(app.id)/shared"] + app.projects.map { "\(app.id)/p/\($0.id)" }
        })
        return AIAppRow.rows(model.cachedAIApps, open: everything).first { $0.id == selection }
    }

    var body: some View {
        if let row {
            VStack(alignment: .leading, spacing: 0) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 16) { content(row) }.padding(20)
                }
                VStack(spacing: 10) {
                    if let path = Self.mainPath(row, model: model) {
                        Button("Show in Finder") { Self.reveal([path]) }
                            .buttonStyle(SecondaryButtonStyle(fullWidth: true))
                    }
                    if case .session(let session, _, "Claude") = row.kind { addButton(session) }
                }
                .padding(20)
            }
            .accessibilityIdentifier("ai-apps-inspector")
        } else {
            DiskMapEmptyState(symbol: "sparkles", title: "Select something", message: "See what fills it and where it lives.")
        }
    }

    @ViewBuilder
    private func content(_ row: AIAppRow) -> some View {
        switch row.kind {
        case .app(let app):
            head("AI app", app.name, nil, app.bytes)
            facts(app.listsSessions && !app.sessionsNotRecognised
                  ? [("Sessions", app.sessionCount.formatted()), ("Projects", app.projects.count.formatted()),
                     ("Sessions hold", ByteFormat.string(app.projects.flatMap(\.sessions).reduce(0) { $0 + $1.bytes }))]
                  : [("Sessions", "Not listed")])
            note(app.sessionsNotRecognised ? "This version isn’t recognised yet" : app.id == "claude" ? "One session at a time" : app.listsSessions ? "Only showing" : "Chats share one file",
                 app.sessionsNotRecognised ? "The session files look different from what freedisk.space knows, so only folder sizes are shown."
                 : app.id == "claude" ? "Choose a session to add it to the basket. Worktrees, memory and everything else here only show their size."
                 : app.listsSessions ? "Codex keeps its own list of sessions, and moving a file away would leave that list wrong. Delete sessions in Codex itself."
                 : "\(app.name) keeps every chat in one database, so they can’t be sized one by one. Removing chats there doesn’t shrink the file.")
            if !app.outsideScan.isEmpty {
                section("Not in this scan") {
                    ForEach(app.outsideScan, id: \.self) { pathLine($0) }
                }
            }
        case .project(let project, let app):
            head("Project in \(app)", AIAppRow.projectName(project), project.path, project.bytes)
            facts([("Sessions", project.sessions.count.formatted()), ("Last used", lastUsed(AIAppRow.lastUsed(project)))])
            fills(Self.combined(project))
            if project.place == .missing {
                note("The project folder is gone", "It was moved, renamed or deleted, or its disk isn’t connected. The conversations are still here.")
            }
        case .session(let session, let project, let app):
            head("Session in \(app)", AIAppRow.title(session, hidden: hidesTitles), project.path, session.bytes)
            facts([("Last used", lastUsed(session.lastUsed)), ("Helpers", session.helperCount.formatted()), ("Session", String(session.id.prefix(8)))])
            fills(session.parts)
            note("If you remove it", app == "Claude"
                 ? "It goes to the Trash with all its parts, and Put Back brings it back. Once the Trash is emptied, the conversation is gone. Your project’s own files are not in here."
                 : "The conversation would be gone and \(app) couldn’t continue it. Your project’s own files are not in here.")
        case .shared(let app):
            head("Not tied to a session", app.name, nil, row.bytes)
            fills(app.shared)
        case .part(let part, let owner):
            head(owner, part.name, nil, part.bytes)
            note(AIAppRow.advice(part.advice), part.lose)
            section(part.nodes.count == 1 ? "Where it is" : "Where it is · \(part.nodes.count) places") {
                ForEach(part.nodes.sorted { bytes($0) > bytes($1) }.prefix(8), id: \.self) { node in
                    if let path = Self.path(node, model: model) { pathLine(path) }
                }
            }
        }
    }

    // MARK: Pieces

    private func isStaged(_ session: AISession) -> Bool {
        model.stagedItems.contains { $0.group?.name == "Claude session \(session.id.prefix(8))" }
    }

    /// Only Claude's: Codex keeps rows in its databases that moving a file
    /// would leave behind (issue #81).
    @ViewBuilder
    private func addButton(_ session: AISession) -> some View {
        let running = model.liveClaudeSessions.ids.contains(session.id)
        let staged = isStaged(session)
        Group {
            if running || staged {
                Button(running ? "Open in Claude" : "In the basket") {}
                    .buttonStyle(SecondaryButtonStyle(fullWidth: true))
                    .disabled(true)
                    .help(running ? "Close this session in Claude first." : "Open the basket to review it.")
            } else {
                Button("Add \(ByteFormat.hero(session.bytes)) to basket") { Task { await model.stageSession(session) } }
                    .buttonStyle(AccentButtonStyle(large: true, fullWidth: true, hard: true))
                    .help("Adds every part of this session. Nothing moves until you confirm in the basket.")
            }
        }
        .accessibilityIdentifier("ai-add-session")
    }

    private func head(_ label: String, _ name: String, _ path: String?, _ bytes: Int64) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(label).font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3)
            Text(name).font(.system(size: DiskMapType.scaled(20), weight: .semibold)).foregroundStyle(DiskMapTheme.ink)
                .lineLimit(3).fixedSize(horizontal: false, vertical: true)
            if let path {
                Text(CanonicalPath.displayPath(absolutePath: path)).font(DiskMapType.figureSmall).foregroundStyle(DiskMapTheme.ink3)
                    .lineLimit(2).truncationMode(.middle).textSelection(.enabled)
            }
            Text(ByteFormat.hero(bytes)).font(DiskMapType.hero(40)).foregroundStyle(DiskMapTheme.ink)
                .lineLimit(1).minimumScaleFactor(0.6).padding(.top, 6)
        }
    }

    private func facts(_ rows: [(String, String)]) -> some View {
        VStack(spacing: 8) {
            ForEach(rows, id: \.0) { fact in
                HStack {
                    Text(fact.0).foregroundStyle(DiskMapTheme.ink2)
                    Spacer(minLength: 8)
                    Text(fact.1).font(DiskMapType.figure).foregroundStyle(DiskMapTheme.ink).lineLimit(1)
                }
                .font(DiskMapType.body)
            }
        }
    }

    private func section<Content: View>(_ title: String, @ViewBuilder _ content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(title).font(DiskMapType.secondary).foregroundStyle(DiskMapTheme.ink3)
            content()
        }
    }

    private func fills(_ parts: [AIPart]) -> some View {
        section("What fills it") {
            VStack(spacing: 0) {
                ForEach(Array(parts.enumerated()), id: \.element.id) { index, part in
                    Button { Self.reveal(part.nodes.prefix(20).compactMap { Self.path($0, model: model) }) } label: {
                        HStack(spacing: 8) {
                            Text(part.name).font(DiskMapType.body).foregroundStyle(DiskMapTheme.ink).lineLimit(1)
                            Spacer(minLength: 6)
                            Text(ByteFormat.string(part.bytes)).font(DiskMapType.figure).foregroundStyle(DiskMapTheme.ink2)
                            Image(systemName: "arrow.up.right").font(.system(size: 9, weight: .semibold)).foregroundStyle(DiskMapTheme.ink3)
                        }
                        .padding(.horizontal, 12)
                        .frame(height: 36)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("\(part.lose) Click to show it in Finder.")
                    .accessibilityHint("Shows it in Finder")
                    .overlay(alignment: .top) { if index > 0 { Rectangle().fill(DiskMapTheme.line).frame(height: 1) } }
                }
            }
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(DiskMapTheme.card))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
        }
    }

    private func pathLine(_ path: String) -> some View {
        Text(CanonicalPath.displayPath(absolutePath: path)).font(DiskMapType.figureSmall).foregroundStyle(DiskMapTheme.ink2)
            .lineLimit(2).truncationMode(.middle).textSelection(.enabled)
    }

    private func note(_ title: String, _ body: String) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(DiskMapType.bodyEmphasis).foregroundStyle(DiskMapTheme.ink)
            Text(body).font(DiskMapType.body).foregroundStyle(DiskMapTheme.ink2).fixedSize(horizontal: false, vertical: true)
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(DiskMapTheme.card))
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(DiskMapTheme.line, lineWidth: 1))
    }

    private func lastUsed(_ date: Date?) -> String {
        guard let date, date > .distantPast else { return "Unknown" }
        return RelativeAge.long(day: Int32(date.timeIntervalSince1970 / 86_400))
    }

    private func bytes(_ node: Int32) -> Int64 {
        Int(node) < model.selectedTotals.count ? model.selectedTotals[Int(node)] : 0
    }

    /// A project's sessions as one line, then what belongs to the project.
    static func combined(_ project: AIProject) -> [AIPart] {
        var out: [AIPart] = []
        for part in project.sessions.flatMap(\.parts) + project.parts {
            if let index = out.firstIndex(where: { $0.name == part.name }) {
                out[index].bytes += part.bytes
                out[index].nodes += part.nodes
            } else {
                out.append(part)
            }
        }
        return out.sorted { $0.bytes > $1.bytes }
    }

    // MARK: Paths

    static func path(_ node: Int32, model: ScanModel) -> String? {
        guard let tree = model.tree, let root = model.rootURL, Int(node) < tree.count else { return nil }
        return tree.path(of: node, root: root).path
    }

    /// What "Show in Finder" and Quick Look open for a row.
    static func mainPath(_ row: AIAppRow, model: ScanModel) -> String? {
        switch row.kind {
        case .app, .shared: return nil
        case .project(let project, _): return project.place == .folder ? project.path : nil
        case .session(let session, _, _):
            return (session.parts.first { $0.name.lowercased().hasSuffix("chat") } ?? session.parts.first)?.nodes.first.flatMap { path($0, model: model) }
        case .part(let part, _): return part.nodes.first.flatMap { path($0, model: model) }
        }
    }

    static func reveal(_ paths: [String]) {
        guard !paths.isEmpty else { return }
        NSWorkspace.shared.activateFileViewerSelecting(paths.map { URL(fileURLWithPath: $0) })
    }
}
