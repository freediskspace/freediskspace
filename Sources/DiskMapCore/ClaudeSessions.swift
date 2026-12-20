import Foundation

/// Which Claude sessions are open right now, and which files belong to one
/// (issues #65 and #79). Moving a session while Claude writes to it can lose
/// work, so "can't tell" counts as running.
public enum ClaudeSessions {

    public struct Live: Sendable, Equatable {
        public var ids: Set<String> = []
        /// False when something is running that couldn't be matched to a session.
        public var isCertain = true

        public init(ids: Set<String> = [], isCertain: Bool = true) {
            self.ids = ids
            self.isCertain = isCertain
        }
    }

    static func isID(_ text: String) -> Bool { text.count == 36 && UUID(uuidString: text) != nil }

    /// The session a file or folder name belongs to: `<id>`, `<id>.jsonl`,
    /// `<id>.jsonl.superseded-…`.
    static func id(inName name: String) -> String? {
        let id = String(name.prefix(36)).lowercased()
        guard isID(id) else { return nil }
        let rest = name.dropFirst(36)
        return rest.isEmpty || rest.hasPrefix(".") ? id : nil
    }

    // MARK: What is running

    public static func live(home: String = NSHomeDirectory()) -> Live {
        let folder = home + "/.claude/sessions"
        var info = stat()
        guard lstat(folder, &info) == 0 else {
            // Versions before this folder existed: no way to say which one.
            return Live(isCertain: errno == ENOENT && !anyClaudeProcess())
        }
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: folder) else { return Live(isCertain: false) }
        var live = Live()
        // The folder also holds connection keys: only the .json files are
        // opened, and only these fields are taken from them.
        for name in names where name.hasSuffix(".json") {
            let file = read(folder + "/" + name)
            guard let pid = file?.pid ?? pid_t(name.dropLast(5)) else { continue }
            guard isRunning(pid, since: file?.started) else { continue }
            if let id = file?.sessionID { live.ids.insert(id) } else { live.isCertain = false }
        }
        return live
    }

    private struct Entry { var pid: pid_t?; var sessionID: String?; var started: [Date] }

    private static func read(_ path: String) -> Entry? {
        var info = stat()
        guard lstat(path, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_size < 1_000_000,
              let data = try? Data(contentsOf: URL(fileURLWithPath: path)), let object = TranscriptEnds.object(data) else { return nil }
        var started: [Date] = []
        if let text = object["procStart"] as? String {
            // "Sun Dec 20 07:51:25 2026", in UTC; read as local time too in
            // case a version writes it that way.
            for zone in [TimeZone(identifier: "UTC"), TimeZone.current] {
                let format = DateFormatter()
                format.locale = Locale(identifier: "en_US_POSIX")
                format.timeZone = zone
                format.dateFormat = "EEE MMM d HH:mm:ss yyyy"
                if let date = format.date(from: text.split(separator: " ").joined(separator: " ")) { started.append(date) }
            }
        }
        let id = (object["sessionId"] as? String)?.lowercased()
        return Entry(pid: (object["pid"] as? NSNumber)?.int32Value, sessionID: id.flatMap { isID($0) ? $0 : nil }, started: started)
    }

    /// The process exists and is the one the file was written for. Process
    /// numbers are reused, so a file left by a crash must not block its
    /// session for good. Unknown start times count as running.
    static func isRunning(_ pid: pid_t, since started: [Date]?) -> Bool {
        guard pid > 0 else { return false }
        guard kill(pid, 0) == 0 || errno == EPERM else { return false }
        guard let started, !started.isEmpty, let actual = startTime(of: pid) else { return true }
        return started.contains { abs($0.timeIntervalSince(actual)) < 5 }
    }

    static func startTime(of pid: pid_t) -> Date? {
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size else { return nil }
        return Date(timeIntervalSince1970: Double(info.pbi_start_tvsec))
    }

    /// Any process started from a Claude Code program file.
    private static func anyClaudeProcess() -> Bool {
        let count = proc_listallpids(nil, 0)
        guard count > 0 else { return true }
        var pids = [pid_t](repeating: 0, count: Int(count) + 64)
        let got = proc_listallpids(&pids, Int32(pids.count * MemoryLayout<pid_t>.size))
        guard got > 0 else { return true }
        var buffer = [CChar](repeating: 0, count: 4_096)
        return pids.prefix(Int(got)).contains { pid in
            guard proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 else { return false }
            let path = String(cString: buffer)
            return path.contains("/claude/versions/") || path.contains("/claude-code/") || path.hasSuffix("/claude")
        }
    }

    // MARK: A session's files

    /// Folders in `~/.claude` that hold one entry per session id.
    private static let perSession = ["file-history", "uploads", "tasks", "debug", "session-env"]

    /// Everything that belongs to a session, read from disk now rather than
    /// from the scan, so a part made since isn't left behind. The conversation
    /// comes first. Memory and worktrees are never part of it.
    public static func files(of id: String, home: String = NSHomeDirectory()) -> [String] {
        let id = id.lowercased()
        guard isID(id) else { return [] }
        let base = home + "/.claude/"
        func names(_ folder: String) -> [String] { (try? FileManager.default.contentsOfDirectory(atPath: folder)) ?? [] }
        var found: [String] = []
        for project in names(base + "projects").sorted() {
            let folder = base + "projects/" + project
            found += names(folder).filter { Self.id(inName: $0) == id }.sorted().map { folder + "/" + $0 }
        }
        for folder in perSession {
            found += names(base + folder).filter { Self.id(inName: $0) == id }.sorted().map { base + folder + "/" + $0 }
        }
        return found.filter { $0.hasSuffix("/\(id).jsonl") } + found.filter { !$0.hasSuffix("/\(id).jsonl") }
    }

    // MARK: Refusing

    /// Changed this recently means something is still writing to it.
    static let recent: TimeInterval = 120

    /// Why this path can't move because of a running session; nil for
    /// everything that isn't a session's file or a folder holding some.
    static func refusal(for path: String, home: String) -> String? {
        let root = NeverStage.segments(of: NeverStage.realPath(home + "/.claude/x")).dropLast().map { $0.lowercased() }
        let real = NeverStage.segments(of: NeverStage.realPath(path))
        guard real.count > root.count, real.prefix(root.count).map({ $0.lowercased() }) == Array(root) else { return nil }
        let inside = Array(real.dropFirst(root.count))
        let kind = inside[0].lowercased()
        let depth = kind == "projects" ? 2 : 1
        guard kind == "projects" || perSession.contains(kind) else { return nil }

        let ids: Set<String>
        if inside.count > depth {
            guard let id = id(inName: inside[depth]) else { return nil }
            ids = [id]
        } else {
            ids = sessions(in: "/" + real.joined(separator: "/"), levels: depth - inside.count)
        }
        guard !ids.isEmpty else { return nil }
        let many = ids.count > 1
        let live = live(home: home)
        if !ids.isDisjoint(with: live.ids) {
            return many ? "Holds a session that is open in Claude. Close it first." : "This session is open in Claude. Close it first."
        }
        if !live.isCertain { return "Claude is running and freedisk.space can’t tell which session is open. Quit Claude first." }
        let now = Date().timeIntervalSince1970
        for id in ids {
            for file in files(of: id, home: home).prefix(while: { $0.hasSuffix("/\(id).jsonl") }) {
                var info = stat()
                if lstat(file, &info) == 0, now - Double(info.st_mtimespec.tv_sec) < recent {
                    return "This session changed a moment ago. Try again in a few minutes."
                }
            }
        }
        return nil
    }

    private static func sessions(in folder: String, levels: Int) -> Set<String> {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: folder)) ?? []
        if levels > 0 { return names.reduce(into: Set()) { $0.formUnion(sessions(in: folder + "/" + $1, levels: levels - 1)) } }
        return Set(names.compactMap(id(inName:)))
    }
}
