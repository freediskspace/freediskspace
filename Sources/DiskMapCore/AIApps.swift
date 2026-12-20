import Foundation

/// One named share of an AI app's storage, as tree nodes (never paths) so a
/// large result stays small.
public struct AIPart: Sendable, Equatable, Identifiable {
    public var name: String
    public var bytes: Int64
    public var advice: CleanupAdvice
    /// What removing it costs, in one sentence.
    public var lose: String
    public var nodes: [Int32]
    public var id: String { name }
}

/// One conversation with everything that belongs to it, its helpers included.
public struct AISession: Sendable, Equatable, Identifiable {
    public var id: String
    /// The user's own words: shown on screen only, never logged or exported.
    public var title: String?
    public var lastUsed: Date?
    public var helperCount: Int
    public var parts: [AIPart]
    public var bytes: Int64 { parts.reduce(0) { $0 + $1.bytes } }
}

public struct AIProject: Sendable, Equatable, Identifiable {
    public enum Place: Sendable, Equatable { case folder, missing, unknown }
    /// The real folder, read from inside the session files; nil when none said.
    public var path: String?
    public var place: Place
    public var sessions: [AISession]
    /// What belongs to the project rather than one session: memory, worktrees.
    public var parts: [AIPart]
    public var bytes: Int64 { sessions.reduce(0) { $0 + $1.bytes } + parts.reduce(0) { $0 + $1.bytes } }
    public var id: String { path ?? "?" }
    public var name: String {
        guard let path else { return "Project not known" }
        return (path as NSString).lastPathComponent
    }
}

public struct AIAppStorage: Sendable, Equatable, Identifiable {
    public var id: String
    public var name: String
    public var projects: [AIProject]
    /// Not tied to a session: virtual machines, caches, runtimes, temp files.
    public var shared: [AIPart]
    /// Folders the app has that this scan didn't cover.
    public var outsideScan: [String]
    /// The app's session files are there but their format wasn't understood:
    /// folder sizes only, no session list.
    public var sessionsNotRecognised: Bool
    /// Whether freedisk.space can list this app's sessions at all.
    public var listsSessions: Bool
    public var bytes: Int64 { projects.reduce(0) { $0 + $1.bytes } + shared.reduce(0) { $0 + $1.bytes } }
    public var sessionCount: Int { projects.reduce(0) { $0 + $1.sessions.count } }
}

/// Where each app keeps its data: `ai-apps.json` (issue #59).
struct AIAppRules: Decodable {
    struct App: Decodable {
        struct Part: Decodable {
            var pattern: String
            var name: String
            var advice: CleanupAdvice
            var lose: String
            /// The folder holds one entry per session id; the value names that
            /// share of the session.
            var joins: String?
        }
        var id: String
        var name: String
        var roots: [String]
        var reader: String?
        var parts: [Part]
        var verified: String?
    }

    /// A broken entry is skipped and the rest are kept.
    private struct Lenient: Decodable {
        var app: App?
        init(from decoder: Decoder) throws { app = try? App(from: decoder) }
    }
    private enum Keys: String, CodingKey { case apps }

    var apps: [App] = []

    init(from decoder: Decoder) throws {
        apps = try decoder.container(keyedBy: Keys.self).decode([Lenient].self, forKey: .apps).compactMap(\.app)
    }

    static func load(from data: Data? = nil) -> [App] {
        let bytes = data ?? DiskMapResources.url(forResource: "ai-apps", withExtension: "json").flatMap { try? Data(contentsOf: $0) }
        return bytes.flatMap { try? JSONDecoder().decode(AIAppRules.self, from: $0) }?.apps ?? []
    }
}

/// App → project → session, grouped from a finished scan (issue #61).
///
/// Nothing is scanned again: sizes come from the tree, and only the ends of
/// session files are read. Every byte is counted once, so an app's total is
/// the sum of what is under it.
public enum AIAppCatalog {

    public static func build(tree: FileTree, root: URL, totals: [Int64], home: String = NSHomeDirectory()) -> [AIAppStorage] {
        build(tree: tree, root: root, totals: totals, home: home, rules: AIAppRules.load())
    }

    static func build(tree: FileTree, root: URL, totals: [Int64], home: String, rules: [AIAppRules.App]) -> [AIAppStorage] {
        guard tree.count > 0, totals.count == tree.count else { return [] }
        let index = TreeIndex(tree: tree, root: root, totals: totals, home: home)
        return rules.compactMap { rule in
            Task.isCancelled ? nil : AppBuilder(rule: rule, index: index).build()
        }
        .filter { $0.bytes > 0 || !$0.outsideScan.isEmpty }
        .sorted { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.name < $1.name }
    }
}

/// Finds paths in the tree.
struct TreeIndex {
    let tree: FileTree
    let root: URL
    let totals: [Int64]
    let home: String
    private let rootSegments: [String]

    init(tree: FileTree, root: URL, totals: [Int64], home: String) {
        self.tree = tree; self.root = root; self.totals = totals; self.home = home
        rootSegments = NeverStage.segments(of: root.path).map { $0.lowercased() }
    }

    func bytes(_ node: Int32) -> Int64 { totals[Int(node)] }
    func name(_ node: Int32) -> String { tree.name(of: node) }
    func isFolder(_ node: Int32) -> Bool { tree.isDirectory[Int(node)] }
    func path(_ node: Int32) -> String { tree.path(of: node, root: root).path }

    func children(_ node: Int32) -> [Int32] {
        var out: [Int32] = []
        var child = tree.firstChild[Int(node)]
        while child != -1 { out.append(child); child = tree.nextSibling[Int(child)] }
        return out
    }

    func child(_ node: Int32, named wanted: String) -> Int32? {
        children(node).first { name($0) == wanted }
    }

    /// Lower-cased pattern segments from the disk root.
    func globs(_ pattern: String) -> [StorageClassifier.Glob] {
        let full = pattern.hasPrefix("~/") ? home + String(pattern.dropFirst(1)) : pattern
        return NeverStage.segments(of: full).map { StorageClassifier.Glob($0.lowercased()) }
    }

    /// Nodes at a pattern. Empty when nothing is there; nil when the scan
    /// doesn't reach that place.
    func nodes(at pattern: [StorageClassifier.Glob]) -> [Int32]? {
        guard pattern.count >= rootSegments.count,
              zip(pattern, rootSegments).allSatisfy({ $0.matches($1) }) else { return nil }
        var found: [Int32] = [0]
        for glob in pattern.dropFirst(rootSegments.count) {
            found = found.flatMap { children($0).filter { glob.matches(name($0).lowercased()) } }
        }
        return found
    }

    func node(atPath path: String) -> Int32? {
        // Built without globs: a real folder name may hold a "*".
        let wanted = NeverStage.segments(of: path).map { $0.lowercased() }
        guard wanted.count >= rootSegments.count, wanted.starts(with: rootSegments) else { return nil }
        var node: Int32 = 0
        for segment in wanted.dropFirst(rootSegments.count) {
            guard let next = children(node).first(where: { name($0).lowercased() == segment }) else { return nil }
            node = next
        }
        return node
    }
}

/// What a session reader found in one app's folders.
struct AISessionsFound {
    struct Found {
        var id: String
        var title: String?
        var lastUsed: Date?
        var projectPath: String?
        /// The session that started this one, when it is a helper.
        var parent: String?
        var helperCount = 0
        var parts: [AIPart]
    }
    /// One entry per session id.
    var sessions: [Found] = []
    /// Per project: memory notes and files no session owns.
    var projectParts: [(path: String?, part: AIPart)] = []
    var shared: [AIPart] = []
    /// Folders the reader accounted for completely.
    var claimed: Set<Int32> = []
    /// Session files read, and how many of them made sense.
    var files = 0
    var understood = 0
}

private struct AppBuilder {
    let rule: AIAppRules.App
    let index: TreeIndex

    private struct CompiledPart {
        let globs: [StorageClassifier.Glob]
        let rule: AIAppRules.App.Part
    }

    func build() -> AIAppStorage {
        var roots: [Int32] = []
        var outside: [String] = []
        for pattern in rule.roots {
            if let nodes = index.nodes(at: index.globs(pattern)) {
                for node in nodes where !roots.contains(node) { roots.append(node) }
            } else {
                outside += Self.existing(pattern, home: index.home)
            }
        }

        var found: AISessionsFound
        switch rule.reader {
        case "claudeCode": found = ClaudeSessionReader(index: index).read()
        case "codex": found = CodexSessionReader(index: index).read()
        default: found = AISessionsFound()
        }
        let notRecognised = found.files > 0 && found.understood == 0
        if notRecognised { found = Self.folderSizesOnly(found, index: index) }

        // Everything the reader didn't claim, by named part.
        var shared = PartTotals()
        found.shared.forEach { shared.add($0) }
        var joined: [String: PartTotals] = [:]
        let known = Set(found.sessions.map(\.id))
        let parts = rule.parts.map { CompiledPart(globs: index.globs($0.pattern), rule: $0) }
        for root in roots {
            place(root, path: NeverStage.segments(of: index.path(root)).map { $0.lowercased() }, parts: parts,
                  claimed: found.claimed, known: known, shared: &shared, joined: &joined)
        }

        return AIAppStorage(
            id: rule.id, name: rule.name,
            projects: projects(from: found, joined: joined, roots: roots),
            shared: shared.sorted, outsideScan: outside,
            sessionsNotRecognised: notRecognised, listsSessions: rule.reader != nil)
    }

    private static func existing(_ pattern: String, home: String) -> [String] {
        let full = pattern.hasPrefix("~/") ? home + String(pattern.dropFirst(1)) : pattern
        var info = stat()
        guard full.contains("*") else { return lstat(full, &info) == 0 ? [full] : [] }
        let parent = (full as NSString).deletingLastPathComponent
        let glob = StorageClassifier.Glob((full as NSString).lastPathComponent.lowercased())
        let names = (try? FileManager.default.contentsOfDirectory(atPath: parent)) ?? []
        return names.filter { glob.matches($0.lowercased()) }.sorted().map { parent + "/" + $0 }
    }

    /// Credits `node` to the first part that matches it, or to the part of
    /// the folder above, or to "Other files". When a part is deeper, what
    /// matches that one goes there and only the rest stays here.
    private func place(_ node: Int32, path: [String], parts: [CompiledPart], claimed: Set<Int32>, known: Set<String>,
                       above: AIAppRules.App.Part? = nil, shared: inout PartTotals, joined: inout [String: PartTotals]) {
        if claimed.contains(node) { return }
        let part = parts.first { $0.globs.count == path.count && Self.starts($0.globs, path) }?.rule ?? above
        func credit(_ bytes: Int64) {
            shared.add(part?.name ?? "Other files", part?.advice ?? .review,
                       part?.lose ?? "Not known. Look inside before removing anything.", bytes, node)
        }
        if let part, let share = part.joins, index.isFolder(node) {
            var rest = index.bytes(node)
            for child in index.children(node) {
                let id = (index.name(child) as NSString).deletingPathExtension.lowercased()
                guard known.contains(id) else { continue }
                joined[id, default: PartTotals()].add(share, part.advice, part.lose, index.bytes(child), child)
                rest -= index.bytes(child)
            }
            if rest > 0 { shared.add(part.name + " of removed sessions", part.advice, part.lose, rest, node) }
            return
        }
        let leadsDeeper = parts.contains { $0.globs.count > path.count && Self.starts($0.globs, path) }
        let holdsClaimed = claimed.contains { index.tree.ancestorIDs(of: $0).contains(node) }
        guard index.isFolder(node), leadsDeeper || holdsClaimed else {
            credit(index.bytes(node))
            return
        }
        var own = index.bytes(node)
        for child in index.children(node) {
            own -= index.bytes(child)
            place(child, path: path + [index.name(child).lowercased()], parts: parts, claimed: claimed, known: known,
                  above: part, shared: &shared, joined: &joined)
        }
        if own > 0 { credit(own) }
    }

    /// `path` agrees with the start of `globs`.
    private static func starts(_ globs: [StorageClassifier.Glob], _ path: [String]) -> Bool {
        zip(globs, path).allSatisfy { $0.matches($1) }
    }

    /// A format nobody understood: the sizes stay, the list goes.
    private static func folderSizesOnly(_ found: AISessionsFound, index: TreeIndex) -> AISessionsFound {
        var out = AISessionsFound()
        out.files = found.files
        out.claimed = found.claimed
        let bytes = found.claimed.reduce(Int64(0)) { $0 + index.bytes($1) }
        out.shared = [AIPart(name: "Sessions", bytes: bytes, advice: .warn,
                             lose: "Your conversations. Their format isn't recognised, so they aren't listed one by one.",
                             nodes: found.claimed.sorted())]
        return out
    }

    private func projects(from found: AISessionsFound, joined: [String: PartTotals], roots: [Int32]) -> [AIProject] {
        // Helpers go under the session that started them, however deep.
        let parents = Dictionary(found.sessions.compactMap { s in s.parent.map { (s.id, $0) } }, uniquingKeysWith: { a, _ in a })
        let known = Set(found.sessions.map(\.id))
        func top(_ id: String) -> String {
            var current = id
            var seen: Set<String> = [id]
            while let next = parents[current], known.contains(next), seen.insert(next).inserted { current = next }
            return current
        }
        var order: [String] = []
        var sessions: [String: (found: AISessionsFound.Found, parts: PartTotals, helpers: Int)] = [:]
        for session in found.sessions where top(session.id) == session.id {
            var parts = PartTotals()
            session.parts.forEach { parts.add($0) }
            joined[session.id]?.sorted.forEach { parts.add($0) }
            if sessions[session.id] == nil { order.append(session.id) }
            sessions[session.id] = (session, parts, session.helperCount)
        }
        for helper in found.sessions {
            let owner = top(helper.id)
            guard owner != helper.id, var entry = sessions[owner] else { continue }
            let all = helper.parts + (joined[helper.id]?.sorted ?? [])
            for part in all { entry.parts.add(AIPart.helpers, part.advice, "Work done by helper agents in this session.", part.bytes, part.nodes) }
            entry.helpers += 1
            if let date = helper.lastUsed, date > (entry.found.lastUsed ?? .distantPast) { entry.found.lastUsed = date }
            sessions[owner] = entry
        }

        var groups: [String: AIProject] = [:]
        func group(_ path: String?) -> String {
            let key = path ?? "?"
            if groups[key] == nil {
                var info = stat()
                let place: AIProject.Place = path.map { lstat($0, &info) == 0 ? .folder : .missing } ?? .unknown
                groups[key] = AIProject(path: path, place: place, sessions: [], parts: [])
            }
            return key
        }
        for id in order {
            guard let entry = sessions[id] else { continue }
            groups[group(entry.found.projectPath)]?.sessions.append(
                AISession(id: id, title: entry.found.title, lastUsed: entry.found.lastUsed, helperCount: entry.helpers, parts: entry.parts.sorted))
        }
        var projectParts: [String: PartTotals] = [:]
        for (path, part) in found.projectParts { projectParts[group(path), default: PartTotals()].add(part) }
        // Worktrees live in the user's own project, outside the app's folders.
        if rule.reader == "claudeCode" {
            for (key, project) in groups {
                guard let path = project.path, let node = index.node(atPath: path + "/.claude/worktrees"),
                      index.bytes(node) > 0, !roots.contains(where: { $0 == node || index.tree.ancestorIDs(of: node).contains($0) }) else { continue }
                projectParts[key, default: PartTotals()].add(
                    "Worktrees", .warn, "Copies of this project that sessions worked in. They can hold work saved nowhere else.", index.bytes(node), node)
            }
        }
        return groups.map { key, project in
            var project = project
            project.sessions.sort { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.id < $1.id }
            project.parts = projectParts[key]?.sorted ?? []
            return project
        }
        .filter { $0.bytes > 0 || !$0.sessions.isEmpty }
        .sorted { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.id < $1.id }
    }
}

extension AIPart {
    static let helpers = "Helpers"
}

/// Adds up parts that share a name.
struct PartTotals {
    private var parts: [String: AIPart] = [:]

    mutating func add(_ name: String, _ advice: CleanupAdvice, _ lose: String, _ bytes: Int64, _ node: Int32) {
        add(name, advice, lose, bytes, [node])
    }

    mutating func add(_ name: String, _ advice: CleanupAdvice, _ lose: String, _ bytes: Int64, _ nodes: [Int32]) {
        if var part = parts[name] {
            part.bytes += bytes
            part.nodes += nodes
            // Mixed advice: the more careful one speaks for the whole.
            if Self.rank(advice) > Self.rank(part.advice) { part.advice = advice; part.lose = lose }
            parts[name] = part
        } else {
            parts[name] = AIPart(name: name, bytes: bytes, advice: advice, lose: lose, nodes: nodes)
        }
    }

    mutating func add(_ part: AIPart) { add(part.name, part.advice, part.lose, part.bytes, part.nodes) }

    private static func rank(_ advice: CleanupAdvice) -> Int {
        switch advice { case .fine: return 0; case .review: return 1; case .warn: return 2; case .never: return 3 }
    }

    /// Biggest first; empty ones are dropped.
    var sorted: [AIPart] {
        parts.values.filter { $0.bytes > 0 }.sorted { $0.bytes != $1.bytes ? $0.bytes > $1.bytes : $0.name < $1.name }
    }
}
