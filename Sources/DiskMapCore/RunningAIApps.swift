import Foundation

/// Whether Codex or Cursor is open (issue #65). Both write to their folders
/// the whole time they run: one Codex user lost hundreds of chats when its
/// folders were moved away under it. Neither says which chat is open, so while
/// the app runs nothing in its folders can be moved.
enum RunningAIApps {

    struct App: Sendable {
        let name: String
        let folders: [String]
        /// Parts of the path of its program files. Paths, not names: another
        /// program may be called the same.
        let programs: [String]
        /// File names of a command line version, wherever it is installed.
        let commands: [String]
    }

    static let apps = [
        // Codex lives inside the ChatGPT app since they were merged.
        App(name: "Codex", folders: [".codex", "Library/Application Support/Codex"],
            programs: ["/ChatGPT.app/Contents/", "/Codex.app/Contents/"], commands: ["codex"]),
        App(name: "Cursor", folders: [".cursor", "Library/Application Support/Cursor"],
            programs: ["/Cursor.app/Contents/", "/Grok Build.app/Contents/"], commands: ["cursor-agent"]),
    ]

    /// Why this path can't move right now; nil when it belongs to neither app
    /// or the app is closed.
    static func refusal(for path: String, home: String, running: () -> [String]? = { programPaths() }) -> String? {
        let real = NeverStage.segments(of: NeverStage.realPath(path)).map { $0.lowercased() }
        let app = apps.first { app in
            app.folders.contains { folder in
                let root = NeverStage.segments(of: NeverStage.realPath(home + "/" + folder + "/x")).dropLast().map { $0.lowercased() }
                return real.starts(with: root)
            }
        }
        guard let app else { return nil }
        guard let programs = running() else { return "freedisk.space can’t tell whether \(app.name) is open. Try again in a moment." }
        return programs.contains { isProgram($0, of: app) } ? "\(app.name) is open. Quit it first." : nil
    }

    static func isProgram(_ path: String, of app: App) -> Bool {
        app.programs.contains { path.contains($0) } || app.commands.contains((path as NSString).lastPathComponent)
    }

    /// The program file of every process; nil when the list can't be read.
    static func programPaths() -> [String]? {
        let count = proc_listallpids(nil, 0)
        guard count > 0 else { return nil }
        var pids = [pid_t](repeating: 0, count: Int(count) + 64)
        let got = proc_listallpids(&pids, Int32(pids.count * MemoryLayout<pid_t>.size))
        guard got > 0 else { return nil }
        var buffer = [CChar](repeating: 0, count: 4_096)
        return pids.prefix(Int(got)).compactMap { pid in
            proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 ? String(cString: buffer) : nil
        }
    }
}
