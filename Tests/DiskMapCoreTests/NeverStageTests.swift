import Foundation
import Testing
@testable import DiskMapCore

/// Issues #27, #50 and #57 — the never-stage list, on a fake home with real
/// files and links. Nothing here touches the real Trash.
@Suite("Never stage")
struct NeverStageTests {

    final class FakeHome {
        let base: URL
        var home: String { base.appendingPathComponent("me").path }
        init() throws {
            base = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("diskmap-never-\(UUID().uuidString)")
            try FileManager.default.createDirectory(atPath: home, withIntermediateDirectories: true)
        }
        deinit { try? FileManager.default.removeItem(at: base) }

        func url(_ rel: String) -> URL { URL(fileURLWithPath: home + "/" + rel) }

        func put(_ rel: String) throws {
            try FileManager.default.createDirectory(at: url(rel).deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data("x".utf8).write(to: url(rel))
        }
        func folder(_ rel: String) throws {
            try FileManager.default.createDirectory(at: url(rel), withIntermediateDirectories: true)
        }
        func link(_ rel: String, to target: URL) throws {
            try FileManager.default.createSymbolicLink(at: url(rel), withDestinationURL: target)
        }
        func queue() -> CleanupQueue { CleanupQueue(home: home) }
        func stages(_ rel: String) async -> Bool { await queue().stage(url(rel), size: 1, reason: "test") }
    }

    /// Written out by hand on purpose: if a line is dropped from the list in
    /// CleanupQueue.swift, this fails.
    static let protected: [String] = [
        ".claude.json", ".claude/.claude.json", ".claude/.credentials.json", ".claude/settings.json", ".claude/settings.local.json",
        ".claude/CLAUDE.md", ".claude/projects/-p-one/memory/note.md", ".claude/agent-memory/a.md",
        ".claude/sessions/1.json", ".claude/jobs/j", ".claude/daemon/d",
        "Library/Application Support/Claude/config.json", "Library/Application Support/Claude/claude_desktop_config.json",
        "Library/Application Support/Claude/Cookies", "Library/Application Support/Claude/Local State",
        "Library/Application Support/Claude/.audit-key", "Library/Application Support/Claude/spaces-present",
        "Library/Application Support/Claude/cli-session-handles.key", "Library/Application Support/Claude/buddy-tokens.json",
        "Library/Application Support/Claude/vm_bundles/claudevm.bundle/sessiondata.img",
        ".codex/auth.json", ".codex/config.toml", ".codex/AGENTS.md", ".codex/memories/m.md", ".codex/sqlite/codex.db",
        ".codex/state_5.sqlite", ".codex/state_5.sqlite-wal", ".codex/state_5.sqlite-shm", ".codex/.codex-global-state.sqlite",
        "Library/Application Support/Cursor/User/globalStorage/state.vscdb",
        "Library/Application Support/Cursor/User/globalStorage/state.vscdb-wal",
        "Library/Application Support/Cursor/User/globalStorage/state.vscdb-shm",
        "Library/Application Support/Cursor/User/settings.json", "Library/Application Support/Cursor/Backups/b",
        "Library/Application Support/Code/User/globalStorage/state.vscdb",
        "Library/Application Support/Code/User/globalStorage/state.vscdb-wal",
        "Library/Application Support/Code/User/globalStorage/state.vscdb-shm",
        "Library/Application Support/Code/User/settings.json", "Library/Application Support/Code/Backups/b",
        ".gemini/oauth_creds.json", ".gemini/google_accounts.json", ".gemini/mcp-oauth-tokens.json", ".gemini/settings.json",
        ".gemini/trustedFolders.json", ".gemini/projects.json", ".gemini/GEMINI.md", ".gemini/tmp/h/memory/m.md",
        ".gemini/jetski-standalone-oauth-token", ".gemini/antigravity/antigravity-oauth-token",
        ".gemini/antigravity/plugin_data/p/token.json",
        ".copilot/config.json", ".copilot/settings.json", ".copilot/mcp-config.json", ".copilot/permissions-config.json",
        ".copilot/providers.json",
        ".ollama/id_ed25519", ".cache/huggingface/token",
    ]

    @Test func aiMemorySettingsAndSignInAreRefusedDirectlyAndThroughEveryParent() async throws {
        let f = try FakeHome()
        for rel in Self.protected { try f.put(rel) }
        for rel in Self.protected {
            var path = rel
            while !path.isEmpty {
                #expect(await f.stages(path) == false, "\(path)")
                path = (path as NSString).deletingLastPathComponent
            }
        }
    }

    @Test func sessionsCachesAndModelsCanStillBeStaged() async throws {
        let f = try FakeHome()
        for rel in Self.protected { try f.put(rel) }
        for rel in [".claude/projects/-p-one/abc.jsonl", ".claude/projects/-p-one/abc/subagents/a.jsonl",
                    ".claude/file-history/abc/v1", ".claude/projects/-p-two/def.jsonl",
                    "Library/Application Support/Claude/vm_bundles/claudevm.bundle/rootfs.img",
                    "Library/Application Support/Claude/Cache/c", ".codex/sessions/2026/12/20/r.jsonl",
                    ".cursor/extensions/e/package.json", "Library/Application Support/Cursor/CachedData/c",
                    ".ollama/models/blobs/b", ".cache/huggingface/hub/models--a/b"] { try f.put(rel) }
        for rel in [".claude/projects/-p-one/abc.jsonl", ".claude/projects/-p-one/abc", ".claude/file-history/abc",
                    ".claude/projects/-p-two",   // a project without memory notes
                    "Library/Application Support/Claude/vm_bundles/claudevm.bundle/rootfs.img",
                    "Library/Application Support/Claude/Cache", ".codex/sessions", ".cursor/extensions",
                    "Library/Application Support/Cursor/CachedData", ".ollama/models", ".cache/huggingface/hub"] {
            // Not about the list: Codex or Cursor may be open on this Mac.
            let path = f.home + "/" + rel
            if RunningAIApps.refusal(for: path, home: f.home) != nil { continue }
            #expect(await f.stages(rel), "\(rel)")
        }
        // A folder called .claude in someone's repository is not the home one.
        try f.put("code/app/.claude/settings.json")
        #expect(await f.stages("code/app/.claude"))
    }

    @Test func theRefusalSaysWhatIsThere() throws {
        let f = try FakeHome()
        try f.put(".claude/projects/-p/memory/a.md")
        #expect(CleanupQueue.refusal(for: f.home + "/.claude/projects/-p", home: f.home)
                == "Holds Claude's memory. freedisk.space won't move it.")
    }

    /// #50: a folder that contains a listed place, whether or not it exists.
    @Test func foldersContainingAListedPlaceAreRefused() async throws {
        let f = try FakeHome()
        try f.folder("Library/Application Support/Something")
        for rel in ["Library", "Library/Application Support", "Library/Application Support/com.apple.wallpaper",
                    "Library/Containers/com.apple.wallpaper.agent", "Library/Containers"] {
            #expect(await f.stages(rel) == false, "\(rel)")
        }
        #expect(await f.stages("Library/Application Support/Something"))
        for path in ["/", "/private", "/private/var", "/Library", f.home, f.base.path] {
            #expect(await f.queue().stage(URL(fileURLWithPath: path), size: 1, reason: "test") == false, "\(path)")
        }
        // With the real home folder, checked only: nothing is staged.
        #expect(CleanupQueue.refusal(for: URL(fileURLWithPath: "/Users")) != nil)
        #expect(CleanupQueue.refusal(for: URL(fileURLWithPath: NSHomeDirectory())) != nil)
    }

    /// #27: other spellings of the same place.
    @Test func otherSpellingsAreRefused() async throws {
        let f = try FakeHome()
        try f.folder("Library/Keychains")
        try f.folder("ordinary")
        try f.put(".claude/CLAUDE.md")
        let up = String(repeating: "../", count: f.home.split(separator: "/").count + 1)
        let spellings = [f.home + "/" + up + "System/Library/Fonts", "/system/library/fonts", "/var/db/receipts", "/PRIVATE/var/db",
                         f.home + "/ordinary/../Library/Keychains", f.home + "/library/KEYCHAINS/login.keychain-db",
                         f.home + "/.CLAUDE/claude.md"]
        for path in spellings {
            #expect(CleanupQueue.refusal(for: path, home: f.home) != nil, "\(path)")
            #expect(await f.queue().stage(URL(fileURLWithPath: path), size: 1, reason: "test") == false, "\(path)")
        }
        // Names that only start the same are fine.
        try f.put(".claude.json.old/x")
        #expect(await f.stages(".claude.json.old"))
    }

    @Test func linksAboveTheItemAreFollowedAndALinkItselfIsNot() async throws {
        let f = try FakeHome()
        try f.put("Library/Application Support/com.apple.wallpaper/aerials/a.mov")
        try f.link("wall", to: f.url("Library/Application Support/com.apple.wallpaper"))
        #expect(await f.stages("wall/aerials") == false)
        #expect(await f.stages("wall/aerials/a.mov") == false)
        #expect(await f.stages("wall"), "moving a link moves only the link")

        // ~/.claude kept in a dotfiles folder is protected there too.
        try f.put("dotfiles/claude/CLAUDE.md")
        try f.link(".claude", to: f.url("dotfiles/claude"))
        for rel in [".claude", "dotfiles/claude/CLAUDE.md", "dotfiles/claude", "dotfiles"] {
            #expect(await f.stages(rel) == false, "\(rel)")
        }
    }

    /// The check runs again at the moment of moving.
    @Test func aSwappedParentOrNewMemoryStopsTheMove() async throws {
        let f = try FakeHome()
        try f.put("work/cache/c.bin")
        try f.put("elsewhere/cache/keep.bin")
        try f.put(".claude/projects/-p/s.jsonl")
        let queue = f.queue()
        #expect(await queue.stage(f.url("work/cache"), size: 1, reason: "test"))
        #expect(await queue.stage(f.url(".claude/projects/-p"), size: 1, reason: "test"))

        try FileManager.default.moveItem(at: f.url("work"), to: f.url("work-old"))
        try f.link("work", to: f.url("elsewhere"))
        try f.put(".claude/projects/-p/memory/new.md")

        final class Moves: @unchecked Sendable { var urls: [URL] = [] }
        let moves = Moves()
        let report = await queue.commitReport(movingToTrash: { moves.urls.append($0); return nil })
        #expect(moves.urls.isEmpty)
        #expect(report.entries.allSatisfy { $0.error != nil })
        let left = await queue.allItems()
        #expect(left.count == 2)
        #expect(left.contains { $0.lastFailure?.contains("points somewhere else") == true })
        #expect(left.contains { $0.lastFailure?.contains("Claude's memory") == true })
    }

    @Test func putBackDoesNotTrustItsRecord() throws {
        let f = try FakeHome()
        func item(_ from: String, _ to: String) -> CleanupRecord.Item {
            .init(originalPath: f.home + "/" + to, trashedPath: f.home + "/" + from, bytes: 1)
        }
        try f.put("Documents/mine.txt")
        try f.put(".Trash/a.txt")
        try f.put(".Trash/b.txt")
        try f.put(".Trash/c.txt")
        try f.folder("target")
        try f.link("gone", to: f.url("target"))
        let record = CleanupRecord(date: Date(), items: [
            item("Documents/mine.txt", "x/mine.txt"),                // never was in a Trash
            item(".Trash/../Documents/mine.txt", "x/mine2.txt"),
            .init(originalPath: "/System/Library/a.txt", trashedPath: f.home + "/.Trash/a.txt", bytes: 1),
            item(".Trash/b.txt", "gone/deeper/b.txt"),               // a link where the parent was
            item(".Trash/c.txt", "back/deeper/c.txt"),
        ])
        let report = CleanupQueue.putBack(record)
        #expect(report.restored.map(\.originalPath) == [f.home + "/back/deeper/c.txt"])
        #expect(report.skipped.count == 4)
        #expect(FileManager.default.fileExists(atPath: f.url("Documents/mine.txt").path))
        #expect(!FileManager.default.fileExists(atPath: f.url("target/deeper").path))
    }
}
