import Foundation

/// Reads the ends of many files at once. Order is kept; a file that can't be
/// read is nil.
private func readEnds(_ paths: [String]) -> [TranscriptEnds?] {
    var results = [TranscriptEnds?](repeating: nil, count: paths.count)
    results.withUnsafeMutableBufferPointer { buffer in
        // Each iteration writes only its own slot.
        nonisolated(unsafe) let slots = buffer
        DispatchQueue.concurrentPerform(iterations: paths.count) { slots[$0] = TranscriptEnds(path: paths[$0]) }
    }
    return results
}

/// One line, trimmed and short enough for a row.
private func tidyTitle(_ raw: Any?) -> String? {
    guard let text = raw as? String else { return nil }
    let line = text.split(whereSeparator: \.isNewline).first.map { $0.trimmingCharacters(in: .whitespaces) } ?? ""
    // Commands and notices that the app wraps in tags are not titles.
    guard !line.isEmpty, !line.hasPrefix("<") else { return nil }
    return line.count > 120 ? String(line.prefix(119)) + "…" : line
}

private func isSessionID(_ text: String) -> Bool { text.count == 36 && UUID(uuidString: text) != nil }

/// Claude Code's sessions, the desktop app's Code tab included (issue #66):
/// `~/.claude/projects/<folder>/<id>.jsonl` and a folder with the same id.
///
/// The folder name can't be turned back into a path (every symbol became a
/// dash), so the project is read from inside the file.
struct ClaudeSessionReader {
    let index: TreeIndex

    private static let chat = AIPart(name: "Chat", bytes: 0, advice: .warn, lose: "The conversation.", nodes: [])
    private static let memoryLose = "What Claude remembers about this project. freedisk.space won't move it."

    private struct Draft {
        var parts = PartTotals()
        var folder: Int32
        var transcript: Int32?
        var helperCount = 0
    }

    private struct DesktopEntry { var title: String?; var project: String? }

    func read() -> AISessionsFound {
        var out = AISessionsFound()
        guard let projects = index.nodes(at: index.globs("~/.claude/projects"))?.first else { return out }
        out.claimed = [projects]

        var drafts: [String: Draft] = [:]
        var order: [String] = []
        /// Files in a project folder that no session owns.
        var loose: [(folder: Int32, part: AIPart)] = []
        var direct = index.bytes(projects)

        for folder in index.children(projects) {
            direct -= index.bytes(folder)
            guard index.isFolder(folder) else {
                out.shared.append(other(index.bytes(folder), folder))
                continue
            }
            var own = index.bytes(folder)
            for child in index.children(folder) {
                own -= index.bytes(child)
                let name = index.name(child)
                if name == "memory" {
                    loose.append((folder, AIPart(name: "Memory", bytes: index.bytes(child), advice: .never, lose: Self.memoryLose, nodes: [child])))
                    continue
                }
                let id = String(name.prefix(36)).lowercased()
                guard isSessionID(id) else { loose.append((folder, other(index.bytes(child), child))); continue }
                if drafts[id] == nil { drafts[id] = Draft(folder: folder); order.append(id) }
                if index.isFolder(child) {
                    addSessionFolder(child, to: &drafts[id, default: Draft(folder: folder)])
                } else if name.lowercased() == id + ".jsonl" {
                    drafts[id]?.parts.add("Chat", .warn, Self.chat.lose, index.bytes(child), child)
                    // The same id in two folders: the bigger file speaks for it.
                    if let old = drafts[id]?.transcript, index.bytes(old) >= index.bytes(child) { continue }
                    drafts[id]?.transcript = child
                    drafts[id]?.folder = folder
                } else {
                    drafts[id]?.parts.add("Set-aside copies", .review, "Older copies that Claude no longer shows.", index.bytes(child), child)
                }
            }
            if own > 0 { loose.append((folder, other(own, folder))) }
        }
        if direct > 0 { out.shared.append(other(direct, projects)) }
        guard !Task.isCancelled else { return AISessionsFound() }

        let desktop = desktopEntries()
        let withFile = order.filter { drafts[$0]?.transcript != nil }
        let ends = readEnds(withFile.map { drafts[$0]?.transcript.map(index.path) ?? "" })
        var facts: [String: Facts] = [:]
        for (id, end) in zip(withFile, ends) {
            guard let end else { continue }
            out.files += 1
            let found = Self.facts(end)
            if found.recognised { out.understood += 1 }
            facts[id] = found
        }

        // A session without a usable file belongs where its neighbours do.
        var folderProject: [Int32: [String: Int]] = [:]
        for id in order {
            guard let folder = drafts[id]?.folder, let project = desktop[id]?.project ?? facts[id]?.project else { continue }
            folderProject[folder, default: [:]][project, default: 0] += 1
        }
        func usual(_ folder: Int32) -> String? {
            folderProject[folder]?.max { $0.value != $1.value ? $0.value < $1.value : $0.key > $1.key }?.key
        }

        for id in order {
            guard let draft = drafts[id] else { continue }
            let fact = facts[id]
            out.sessions.append(.init(
                id: id, title: desktop[id]?.title ?? fact?.title, lastUsed: fact?.modified,
                projectPath: fact?.project ?? desktop[id]?.project ?? usual(draft.folder),
                parent: nil, helperCount: draft.helperCount, parts: draft.parts.sorted))
        }
        out.projectParts = loose.filter { $0.part.bytes > 0 }.map { (usual($0.folder), $0.part) }
        return out
    }

    private func other(_ bytes: Int64, _ node: Int32) -> AIPart {
        AIPart(name: "Other files", bytes: bytes, advice: .review, lose: "Not known. Look inside before removing anything.", nodes: [node])
    }

    private func addSessionFolder(_ folder: Int32, to draft: inout Draft) {
        var own = index.bytes(folder)
        for child in index.children(folder) {
            let bytes = index.bytes(child)
            own -= bytes
            switch index.name(child) {
            case "subagents":
                draft.parts.add(AIPart.helpers, .warn, "Work done by helper agents in this session.", bytes, child)
                draft.helperCount += countTranscripts(child)
            case "tool-results":
                draft.parts.add("Tool output", .review, "Long results Claude saved beside the chat.", bytes, child)
            default:
                draft.parts.add("Session files", .review, "Small files that belong to this session.", bytes, child)
            }
        }
        if own > 0 { draft.parts.add("Session files", .review, "Small files that belong to this session.", own, folder) }
    }

    private func countTranscripts(_ folder: Int32) -> Int {
        index.children(folder).reduce(0) { count, child in
            count + (index.isFolder(child) ? countTranscripts(child) : index.name(child).hasSuffix(".jsonl") ? 1 : 0)
        }
    }

    // MARK: Inside a transcript

    struct Facts {
        var project: String?
        var title: String?
        var modified: Date
        var recognised: Bool
    }

    static func facts(_ ends: TranscriptEnds) -> Facts {
        var started: String?, moved: String?
        var custom: String?, automatic: String?, last: String?, summary: String?, firstPrompt: String?
        var recognised = false

        for line in ends.head + ends.tail {
            let wantsProject = started == nil && TranscriptEnds.mentions(line, "\"cwd\"")
            let wantsPrompt = firstPrompt == nil && TranscriptEnds.mentions(line, "\"user\"")
            guard wantsProject || wantsPrompt || TranscriptEnds.mentions(line, "\"relocatedCwd\"")
                    || TranscriptEnds.mentions(line, "\"customTitle\"") || TranscriptEnds.mentions(line, "\"aiTitle\"")
                    || TranscriptEnds.mentions(line, "\"lastPrompt\"") || TranscriptEnds.mentions(line, "\"summary\""),
                  let object = TranscriptEnds.object(line), let type = object["type"] as? String else { continue }
            if object["sessionId"] is String { recognised = true }
            if started == nil, let cwd = object["cwd"] as? String, cwd.hasPrefix("/") { started = cwd }
            switch type {
            case "relocated": if let path = object["relocatedCwd"] as? String, path.hasPrefix("/") { moved = path }
            case "custom-title": custom = tidyTitle(object["customTitle"]) ?? custom
            case "ai-title": automatic = tidyTitle(object["aiTitle"]) ?? automatic
            case "last-prompt": last = tidyTitle(object["lastPrompt"]) ?? last
            case "summary": summary = tidyTitle(object["summary"]) ?? summary
            case "user":
                guard firstPrompt == nil, object["isMeta"] as? Bool != true, let message = object["message"] as? [String: Any] else { break }
                if let text = message["content"] as? String { firstPrompt = tidyTitle(text) }
                else if let blocks = message["content"] as? [[String: Any]] {
                    firstPrompt = blocks.lazy.compactMap { tidyTitle($0["text"]) }.first
                }
            default: break
            }
        }
        return Facts(project: (moved ?? started).map(projectFolder), title: custom ?? automatic ?? last ?? summary ?? firstPrompt,
                     modified: ends.modified, recognised: recognised || started != nil)
    }

    /// The project a working folder belongs to. A session in one of Claude's
    /// own worktrees belongs to the project the worktree was made from.
    static func projectFolder(_ cwd: String) -> String {
        var path = cwd
        if let range = path.range(of: "/.claude/worktrees/") { path = String(path[..<range.lowerBound]) }
        while path.count > 1, path.hasSuffix("/") { path.removeLast() }
        return path.isEmpty ? "/" : path
    }

    // MARK: The desktop app's own list

    /// Titles and folders the desktop app keeps per session.
    private func desktopEntries() -> [String: DesktopEntry] {
        guard let root = index.nodes(at: index.globs("~/Library/Application Support/Claude/claude-code-sessions"))?.first else { return [:] }
        var files: [String] = []
        func collect(_ node: Int32, depth: Int) {
            for child in index.children(node) {
                if index.isFolder(child) { if depth < 3 { collect(child, depth: depth + 1) } }
                // One entry is a few hundred KB at most; anything bigger isn't one.
                else if index.name(child).hasPrefix("local_"), index.name(child).hasSuffix(".json"),
                        index.tree.logicalSize[Int(child)] < 4_000_000 { files.append(index.path(child)) }
            }
        }
        collect(root, depth: 0)
        var entries: [String: DesktopEntry] = [:]
        for path in files {
            guard let data = try? Data(contentsOf: URL(fileURLWithPath: path)), let object = TranscriptEnds.object(data),
                  let id = object["cliSessionId"] as? String else { continue }
            let folder = (object["originCwd"] as? String) ?? (object["cwd"] as? String)
            entries[id.lowercased()] = DesktopEntry(title: tidyTitle(object["title"]), project: folder.map(Self.projectFolder))
        }
        return entries
    }
}

/// Codex's sessions (issue #69): `~/.codex/sessions/<y>/<m>/<d>/rollout-<time>-<id>.jsonl`.
/// The first line names the folder and, for a helper, the session that started
/// it. Older sessions are compressed (`.jsonl.zst`), so for those the folder, the
/// title and the starting session come from Codex's own index database.
struct CodexSessionReader {
    let index: TreeIndex

    func read() -> AISessionsFound {
        var out = AISessionsFound()
        var files: [(id: String, node: Int32, label: String)] = []
        var rest: [AIPart] = []
        for (pattern, label) in [("~/.codex/sessions", "Chat"), ("~/.codex/archived_sessions", "Archived chat")] {
            guard let folder = index.nodes(at: index.globs(pattern))?.first else { continue }
            out.claimed.insert(folder)
            var listed: Int64 = 0
            collect(folder) { id, node in
                files.append((id, node, label))
                listed += index.bytes(node)
            }
            if index.bytes(folder) > listed {
                rest.append(AIPart(name: "Other session files", bytes: index.bytes(folder) - listed, advice: .review,
                                   lose: "Files beside the sessions that aren't sessions.", nodes: [folder]))
            }
        }
        out.shared = rest
        guard !files.isEmpty, !Task.isCancelled else { return out }

        let titles = indexTitles()
        let threads = threads()
        let ends = readEnds(files.map { index.path($0.node) })
        var position: [String: Int] = [:]
        for (file, end) in zip(files, ends) {
            var project: String?, parent: String?, helper: Bool?
            if let end, !index.name(file.node).hasSuffix(".zst") {
                out.files += 1
                if let meta = Self.meta(end) {
                    out.understood += 1
                    project = (meta["cwd"] as? String).map(ClaudeSessionReader.projectFolder)
                    parent = Self.parent(meta, id: file.id)
                    helper = (meta["source"] as? [String: Any])?["subagent"] != nil
                }
            }
            let thread = threads[file.id]
            project = project ?? thread?.project
            parent = parent ?? thread?.parent
            let part = AIPart(name: file.label, bytes: index.bytes(file.node), advice: .warn, lose: "The conversation.", nodes: [file.node])
            // Codex starts sessions of its own: helpers, and automatic reviews
            // of what it is about to do. Older compressed ones no longer say
            // who started them; they are not conversations the user had.
            if parent == nil, helper ?? thread?.isHelper ?? false {
                out.projectParts.append((project, AIPart(name: "Automatic reviews and helpers", bytes: index.bytes(file.node), advice: .warn,
                                                         lose: "Sessions Codex started by itself. It no longer says for which chat.", nodes: [file.node])))
                continue
            }
            if let at = position[file.id] {
                out.sessions[at].parts.append(part)
            } else {
                position[file.id] = out.sessions.count
                out.sessions.append(.init(id: file.id, title: titles[file.id] ?? thread?.title, lastUsed: end?.modified, projectPath: project, parent: parent, parts: [part]))
            }
        }
        return out
    }

    private func collect(_ folder: Int32, _ found: (String, Int32) -> Void) {
        for child in index.children(folder) {
            if index.isFolder(child) { collect(child, found); continue }
            let name = index.name(child)
            guard name.hasPrefix("rollout-"), let dot = name.range(of: ".jsonl") else { continue }
            let id = String(name[..<dot.lowerBound].suffix(36)).lowercased()
            if isSessionID(id) { found(id, child) }
        }
    }

    private static func meta(_ ends: TranscriptEnds) -> [String: Any]? {
        for line in ends.head.prefix(5) where TranscriptEnds.mentions(line, "\"session_meta\"") {
            if let object = TranscriptEnds.object(line), let payload = object["payload"] as? [String: Any], payload["cwd"] is String { return payload }
        }
        return nil
    }

    private static func parent(_ meta: [String: Any], id: String) -> String? {
        for key in ["parent_thread_id", "session_id"] {
            if let other = (meta[key] as? String)?.lowercased(), other != id, isSessionID(other) { return other }
        }
        return nil
    }

    private struct Thread { var project: String?; var title: String?; var parent: String?; var isHelper: Bool }

    /// The newest `state_<n>.sqlite`: the number is a layout version.
    private func threads() -> [String: Thread] {
        let files = (index.nodes(at: index.globs("~/.codex/state_*.sqlite")) ?? []).filter { !index.isFolder($0) }
        func version(_ node: Int32) -> Int { Int(index.name(node).filter(\.isNumber)) ?? 0 }
        guard let newest = files.max(by: { version($0) < version($1) }),
              let database = ReadOnlyDatabase(path: index.path(newest)),
              database.has(["id", "cwd", "title"], in: "threads") else { return [:] }
        let name = database.has(["name"], in: "threads") ? "name" : "NULL"
        let source = database.has(["source"], in: "threads") ? "source" : "NULL"
        // A title can be a whole first message: take only what a row shows.
        guard let rows = database.rows("SELECT id, cwd, substr(\(name), 1, 400), substr(title, 1, 400), substr(\(source), 1, 40) FROM threads") else { return [:] }
        var out: [String: Thread] = [:]
        for row in rows where row.count == 5 {
            guard let id = row[0]?.lowercased() else { continue }
            let folder = row[1].flatMap { $0.hasPrefix("/") ? ClaudeSessionReader.projectFolder($0) : nil }
            out[id] = Thread(project: folder, title: tidyTitle(row[2]) ?? tidyTitle(row[3]), parent: nil,
                             isHelper: row[4]?.contains("\"subagent\"") == true)
        }
        if database.has(["parent_thread_id", "child_thread_id"], in: "thread_spawn_edges") {
            for row in database.rows("SELECT child_thread_id, parent_thread_id FROM thread_spawn_edges") ?? [] where row.count == 2 {
                if let child = row[0]?.lowercased(), let parent = row[1]?.lowercased(), child != parent { out[child]?.parent = parent }
            }
        }
        return out
    }

    /// Codex appends a line per rename, so the last one wins.
    private func indexTitles() -> [String: String] {
        guard let node = index.nodes(at: index.globs("~/.codex/session_index.jsonl"))?.first, !index.isFolder(node),
              index.tree.logicalSize[Int(node)] < 16_000_000,
              let data = try? Data(contentsOf: URL(fileURLWithPath: index.path(node))) else { return [:] }
        var titles: [String: String] = [:]
        for line in data.split(separator: 0x0A) {
            guard let object = TranscriptEnds.object(line), let id = object["id"] as? String, let title = tidyTitle(object["thread_name"]) else { continue }
            titles[id.lowercased()] = title
        }
        return titles
    }
}
