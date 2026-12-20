import Foundation

/// Codex chats that another chat still needs (issue #81).
///
/// A forked chat's file holds only its own new messages. Its first line names
/// the chat it came from (`history_base.thread_id`), and Codex reads everything
/// earlier from that chat's file. With that file in the Trash the fork doesn't
/// open ("missing source rollout"), nor does a fork of the fork. Codex's own
/// `delete` refuses in the same case. Tested with CLI 0.179.0-alpha.
///
/// Only that first line says it, not Codex's databases, and macOS can't read
/// the older files Codex has compressed. One of those that could be a fork
/// counts as "can't tell", and that is a no.
enum CodexSessions {

    static let needed = "Another Codex chat was forked from this one and can’t open without it. Remove that one first."
    static let neededInside = "Holds a Codex chat that another one was forked from. That one can’t open without it."
    static let unclear = "freedisk.space can’t tell whether another Codex chat still needs this one. Delete it in Codex instead."
    static let unclearInside = "freedisk.space can’t tell whether other Codex chats still need the ones in here. Delete them in Codex instead."

    /// Why this path can't move because of a chat that stays behind; nil for
    /// everything that isn't a Codex chat or a folder holding some.
    static func refusal(for path: String, home: String) -> String? {
        let target = lowered(NeverStage.realPath(path))
        let roots = ["sessions", "archived_sessions"].map { folder(home + "/.codex/" + $0) }
        guard roots.contains(where: { target.starts(with: lowered($0)) || lowered($0).starts(with: target) }) else { return nil }

        var leaving: [String] = [], staying: [File] = []
        var isComplete = true
        for root in roots {
            guard let files = files(in: root) else { isComplete = false; continue }
            for file in files {
                if !lowered(file.path).starts(with: target) { staying.append(file) } else if let id = file.id { leaving.append(id) }
            }
        }
        guard !leaving.isEmpty else { return nil }
        let ids = Set(leaving)
        let isOne = ids.count == 1
        // The oldest one leaving: a fork is always newer than its parent.
        let oldest = leaving.contains { started($0) == nil } ? nil : leaving.compactMap(started).min()
        for file in staying {
            switch parent(of: file.path) {
            case .none: continue
            case .chat(let id): if ids.contains(id) { return isOne ? needed : neededInside }
            case .unknown:
                // A day to spare, in case the clock was set back in between.
                if let oldest, let start = file.id.flatMap(started), start < oldest - 86_400 { continue }
                isComplete = false
            }
        }
        return isComplete ? nil : isOne ? unclear : unclearInside
    }

    // MARK: Files

    struct File { var path: String; var id: String? }

    /// `rollout-<time>-<id>.jsonl`, or `.jsonl.zst` once Codex compressed it.
    static func id(inName name: String) -> String? {
        guard name.hasPrefix("rollout-"), let dot = name.range(of: ".jsonl") else { return nil }
        let id = String(name[..<dot.lowerBound].suffix(36)).lowercased()
        return ClaudeSessions.isID(id) ? id : nil
    }

    /// Every chat file below `folder`; nil when part of it can't be read.
    private static func files(in folder: String) -> [File]? {
        var info = stat()
        guard lstat(folder, &info) == 0 else { return errno == ENOENT ? [] : nil }
        var failed = false
        guard let walk = FileManager.default.enumerator(at: URL(fileURLWithPath: folder), includingPropertiesForKeys: nil,
                                                        errorHandler: { _, _ in failed = true; return true }) else { return nil }
        var found: [File] = []
        for case let url as URL in walk where url.lastPathComponent.hasPrefix("rollout-") && url.lastPathComponent.contains(".jsonl") {
            found.append(File(path: url.path, id: id(inName: url.lastPathComponent)))
        }
        return failed ? nil : found
    }

    /// When a chat was started: Codex's ids begin with the time in
    /// milliseconds (UUID version 7). Nil for any other kind of id.
    static func started(_ id: String) -> TimeInterval? {
        let digits = id.filter { $0 != "-" }
        guard digits.count == 32, digits.dropFirst(12).first == "7", let time = UInt64(digits.prefix(12), radix: 16) else { return nil }
        return Double(time) / 1_000
    }

    // MARK: The first line

    enum Parent: Equatable { case none, chat(String), unknown }

    static let longestLine = 4_000_000

    /// Which chat's file this one builds on.
    static func parent(of path: String) -> Parent {
        guard let line = firstLine(of: path) else { return .unknown }
        // An empty file is no chat, so it needs nothing.
        if line.isEmpty { return .none }
        guard TranscriptEnds.mentions(line, "\"session_meta\"") else { return .unknown }
        guard TranscriptEnds.mentions(line, "\"history_base\"") else { return .none }
        guard let payload = TranscriptEnds.object(line)?["payload"] as? [String: Any] else { return .unknown }
        guard let base = payload["history_base"], !(base is NSNull) else { return .none }
        guard let id = (base as? [String: Any])?["thread_id"] as? String, ClaudeSessions.isID(id) else { return .unknown }
        return .chat(id.lowercased())
    }

    /// The whole first line (Codex puts its instructions there, 30 KB), or nil
    /// when it can't be read: compressed, not downloaded, a link, or endless.
    private static func firstLine(of path: String) -> Data? {
        var info = stat()
        guard path.hasSuffix(".jsonl"), lstat(path, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              info.st_flags & UInt32(SF_DATALESS) == 0 else { return nil }
        let descriptor = open(path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard descriptor >= 0 else { return nil }
        defer { close(descriptor) }
        var line = Data()
        var chunk = [UInt8](repeating: 0, count: 65_536)
        while line.count < longestLine {
            let got = read(descriptor, &chunk, chunk.count)
            if got < 0 { return nil }
            if got == 0 { return line }
            if let end = chunk[..<got].firstIndex(of: 0x0A) { return line + chunk[..<end] }
            line += chunk[..<got]
        }
        return nil
    }

    // MARK: Paths

    /// The folder itself, also when it or a folder above it is a link.
    private static func folder(_ path: String) -> String { (NeverStage.realPath(path + "/x") as NSString).deletingLastPathComponent }

    private static func lowered(_ path: String) -> [String] { NeverStage.segments(of: path).map { $0.lowercased() } }
}
