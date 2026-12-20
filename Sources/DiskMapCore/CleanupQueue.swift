import Foundation

/// The safety layer DiskBuddy's "never deletes in the background" promise
/// depends on. Items are staged here first; nothing leaves disk until the
/// user explicitly confirms, and even then it goes to the Trash (via
/// `FileManager.trashItem`), never `unlink`/`removeItem` directly, so any
/// mistake is recoverable exactly like a normal Finder delete.
public actor CleanupQueue {

    public struct StagedItem: Identifiable, Sendable {
        public let id: UUID = UUID()
        public let url: URL
        /// Size of this file, not the bytes deleting it will free.
        /// Shared clones keep `size` so the row can show the file, and
        /// `reclaimEstimate()` is what a confirm would actually free.
        public let size: Int64
        public let reason: String // "duplicate", "app leftover", "big & untouched", etc.
        /// Set when this file shares physical extents with the other
        /// staged items of the same key. Nil for ordinary copies.
        /// Only consulted when `sharing` is nil (the path could not be
        /// examined) — see `reclaimEstimate()`.
        public let sharesStorageGroup: String?
        /// Copies in the duplicate group this item came from. Shared
        /// extents count as reclaimable only when this many copies of
        /// the group are still staged.
        public let groupCopyCount: Int
        /// What the filesystem says this path shares, derived by the queue
        /// itself (TASK-038) so every staging surface gets correct reclaim
        /// math, not just the Duplicates screen. Nil while measuring, or when
        /// the path could not be examined.
        public internal(set) var sharing: StorageSharing.Profile?
        /// True until the background measurement finishes. A large folder
        /// takes seconds (a 325k-file ~/Library/Caches: ~9.6 s), so staging
        /// returns at once and the figure fills in afterwards.
        public internal(set) var isMeasuring: Bool
        /// Where `sharing` came from: the last scan's tree (instant), or a
        /// walk of the path (TASK-082). Nil while measuring.
        public internal(set) var measurementSource: MeasurementSource? = nil
        /// Why the last Move to Trash left this item here, in plain words.
        /// Nil until a commit fails on it. The item stays staged — nothing
        /// is ever deleted permanently instead (AGENTS.md rule 1).
        public internal(set) var lastFailure: String? = nil
        /// Where the item really was when it was added, with links above it
        /// resolved. A commit refuses it if that has changed since.
        var realPath: String
        /// Set when this path is one part of something that moves as a whole.
        public internal(set) var group: Group? = nil
    }

    /// Several paths that move together and come back together, such as one
    /// Claude session (issue #79). The list shows it as one entry.
    public struct Group: Sendable, Equatable, Identifiable {
        public let id: UUID
        /// The user's own words: for the screen only, never saved or logged.
        public let title: String?
        /// What History keeps: "Claude session 1a2b3c4d".
        public let name: String
        /// What the user should know before it moves.
        public let note: String

        public init(id: UUID = UUID(), title: String?, name: String, note: String) {
            self.id = id
            self.title = title
            self.name = name
            self.note = note
        }
    }

    /// One line of the cleanup list: a single item, or a whole group.
    public struct Entry: Sendable, Identifiable {
        public let items: [StagedItem]
        public var group: Group? { items.first?.group }
        public var id: UUID { group?.id ?? items[0].id }
    }

    /// Staged items as the user sees them, in the order they were added.
    public static func entries(_ items: [StagedItem]) -> [Entry] {
        var order: [UUID] = []
        var members: [UUID: [StagedItem]] = [:]
        for item in items {
            let key = item.group?.id ?? item.id
            if members[key] == nil { order.append(key) }
            members[key, default: []].append(item)
        }
        return order.compactMap { members[$0].map(Entry.init(items:)) }
    }

    /// A move-to-Trash error as one sentence a person can act on.
    public static func plainReason(_ error: Error) -> String {
        let ns = error as NSError
        if ns.domain == NSCocoaErrorDomain {
            switch ns.code {
            case NSFileNoSuchFileError, NSFileReadNoSuchFileError:
                return "It’s no longer there — it was moved or deleted since the scan."
            case NSFileWriteNoPermissionError, NSFileReadNoPermissionError:
                return "No permission to move it. Grant Full Disk Access, or check who owns it."
            case NSFileWriteVolumeReadOnlyError:
                return "Its volume is read-only."
            case NSFeatureUnsupportedError:
                return "This volume has no Trash, so it can’t be moved there. Remove it in Finder if you’re sure."
            default: break
            }
        }
        if ns.domain == NSPOSIXErrorDomain {
            switch Int32(ns.code) {
            case EPERM, EACCES: return "No permission to move it. Grant Full Disk Access, or check who owns it."
            case EBUSY: return "It’s in use. Quit the app using it and try again."
            case ENOENT: return "It’s no longer there — it was moved or deleted since the scan."
            case EROFS: return "Its volume is read-only."
            default: break
            }
        }
        if let underlying = ns.userInfo[NSUnderlyingErrorKey] as? Error { return plainReason(underlying) }
        return ns.localizedDescription
    }

    public enum MeasurementSource: Sendable, Equatable {
        /// From the scan finished at this time, checked unchanged since.
        case scan(Date)
        case walk
    }

    /// What confirming would free, and why the rest would not.
    public struct ReclaimEstimate: Sendable, Equatable {
        /// Bytes freed once the Trash is emptied. Moving to the Trash alone
        /// frees nothing.
        public var bytes: Int64
        /// Hard-linked or cloned data that stays in use because some of its
        /// names or clones are not queued.
        public var heldByUnqueuedCopies: Int64
        /// Blocks shared with something the filesystem cannot identify
        /// (partially edited clones, local snapshots). Not counted.
        public var sharedUnattributed: Int64
        /// True when the real figure may be higher than `bytes`: unattributed
        /// sharing, a folder that could not be fully read, or a path that
        /// could not be examined at all.
        public var isLowerBound: Bool
        /// `bytes` split across items, so a row and the commit receipt can
        /// show their share. Items inside a queued folder get 0 here — the
        /// folder carries them. Always sums to `bytes`.
        public var perItem: [UUID: Int64]
        /// True while any item is still being measured; `bytes` then uses the
        /// caller-supplied size for those items and is provisional. The UI
        /// must not offer the destructive action on a provisional figure.
        public var isCalculating: Bool = false

        public static let empty = ReclaimEstimate(
            bytes: 0, heldByUnqueuedCopies: 0, sharedUnattributed: 0, isLowerBound: false, perItem: [:]
        )
    }

    /// One row of a commit's outcome.
    public struct CommitEntry: Sendable {
        public let item: StagedItem
        public let error: Error?
        /// True when this item was inside a folder that was moved to the
        /// Trash in the same commit, so it went with its folder.
        public let movedWithFolder: Bool
        /// This item's share of `CommitReport.freedWhenTrashEmptied`.
        public let freedBytes: Int64
        /// Where the Trash put it (TASK-080), so it can be put back.
        public let trashedURL: URL?
    }

    public struct CommitReport: Sendable {
        public let entries: [CommitEntry]
        /// Recomputed over what actually moved, so a partial failure never
        /// reports space from an item that is still on disk.
        public let freedWhenTrashEmptied: Int64
        public let isLowerBound: Bool
    }

    private var items: [StagedItem] = []
    /// The latest scan, for measuring staged folders without walking them.
    private var scanContext: StorageSharing.ScanContext?
    private var measurementWaiters: [CheckedContinuation<Void, Never>] = []

    /// Places that must never be staged, regardless of what a scan or
    /// heuristic suggests. This is a second, independent safety net on
    /// top of relying on SIP/permissions to fail the delete — belt and
    /// suspenders, since a permission failure is a worse UX than never
    /// offering the item at all.
    ///
    /// `NeverStage` applies it: the place itself, anything inside it and any
    /// folder that contains it are refused, on the real path, when an item is
    /// added and again right before it moves.
    static let neverStage: [NeverStage.Place] = [
        .init("/System", keeps: "macOS itself"),
        .init("/Library/Apple", keeps: "macOS itself"),
        .init("/private/var/db", keeps: "macOS's own databases"),
        .init("~/Library/Keychains", keeps: "your saved passwords"),
        // Aerial wallpaper and screen saver videos (macOS 26 and earlier
        // locations) and the wallpaper agent's cache: macOS manages them and
        // Apple calls deleting the cache risky. Added 2026-10-22 at the
        // maintainer's request (rule 3); "What macOS keeps" guides instead.
        .init("~/Library/Application Support/com.apple.wallpaper/aerials", keeps: "wallpapers macOS manages"),
        .init("/Library/Application Support/com.apple.idleassetsd", keeps: "wallpapers macOS manages"),
        .init("~/Library/Containers/com.apple.wallpaper.agent/Data/Library/Caches/com.apple.wallpaper.caches", keeps: "wallpapers macOS manages"),
    ] + aiAppPlaces

    /// What AI apps can't give back: memory notes, settings, sign-ins and live
    /// databases (issue #57, added 2026-12-20, rule 3). Another cleaner once
    /// erased people's Claude memory folders. Sessions, caches and downloads
    /// are not listed, so each of those can still be staged by itself.
    static let aiAppPlaces: [NeverStage.Place] = {
        func places(_ app: String, _ folder: String, _ groups: [(keeps: String, names: [String])]) -> [NeverStage.Place] {
            groups.flatMap { group in
                group.names.map { .init("\(folder)/\($0)", keeps: "\(app)'s \(group.keeps)", refusesParentsAlways: false) }
            }
        }
        let support = "~/Library/Application Support"
        let editorFiles = [
            (keeps: "chats and settings database", names: ["User/globalStorage/state.vscdb", "User/globalStorage/state.vscdb-wal", "User/globalStorage/state.vscdb-shm"]),
            (keeps: "settings", names: ["User/settings.json"]),
            (keeps: "unsaved files", names: ["Backups"]),
        ]
        return [
            places("Claude", "~", [("settings and sign-in", [".claude.json"])]),
            places("Claude", "~/.claude", [
                ("memory", ["projects/*/memory", "agent-memory", "CLAUDE.md"]),
                ("settings and sign-in", [".claude.json", ".credentials.json", "settings*.json"]),
                ("running sessions and jobs", ["sessions", "jobs", "daemon"]),
            ]),
            places("Claude", "\(support)/Claude", [
                ("settings and sign-in", ["config.json", "claude_desktop_config.json", "Cookies", "Local State", ".audit-key",
                                          "cli-session-handles.key", "buddy-tokens.json"]),
                ("workspaces", ["spaces-present"]),
                ("files inside its virtual machine", ["vm_bundles/*/sessiondata.img"]),
            ]),
            places("Codex", "~/.codex", [
                ("memory", ["memories", "AGENTS.md"]),
                ("settings and sign-in", ["auth.json", "config.toml"]),
                ("databases", ["*.sqlite", "*.sqlite-wal", "*.sqlite-shm", "sqlite"]),
            ]),
            places("Cursor", "\(support)/Cursor", editorFiles),
            places("VS Code", "\(support)/Code", editorFiles),
            places("Gemini", "~/.gemini", [
                ("memory", ["GEMINI.md", "tmp/*/memory"]),
                ("settings and sign-in", ["oauth_creds.json", "google_accounts.json", "mcp-oauth-tokens.json", "settings.json",
                                          "trustedFolders.json", "projects.json"]),
            ]),
            places("Antigravity", "~/.gemini", [
                ("sign-in", ["*oauth-token", "*/*oauth-token", "*/plugin_data/*/token.json"]),
            ]),
            places("Copilot", "~/.copilot", [
                ("settings and sign-in", ["config.json", "settings.json", "mcp-*", "permissions-config.json", "providers.json"]),
            ]),
            places("Ollama", "~/.ollama", [("sign-in key", ["id_ed25519"])]),
            places("Hugging Face", "~/.cache/huggingface", [("sign-in", ["token"])]),
        ].flatMap { $0 }
    }()

    /// Whose home folder `~` means in the list. Tests use a fake one.
    private let home: String

    public init() { self.init(home: NSHomeDirectory()) }

    init(home: String) { self.home = home }

    /// Why this item would be refused, as a sentence for the user, or nil
    /// when it can be added to the cleanup list.
    public static func refusal(for url: URL) -> String? {
        refusal(for: url.standardizedFileURL.path, home: NSHomeDirectory())
    }

    /// The never-stage list, then the classifier on the path as given and on
    /// the real one, then whether a running AI app is using it, then whether
    /// another Codex chat needs it.
    static func refusal(for path: String, home: String) -> String? {
        if let reason = NeverStage.refusal(for: path, places: neverStage, home: home) { return reason }
        for spelling in Set([path, NeverStage.realPath(path)]) {
            let preflight = CleanupPreflight.evaluate(url: URL(fileURLWithPath: spelling))
            if !preflight.allowed { return preflight.assessment.reason }
        }
        return ClaudeSessions.refusal(for: path, home: home) ?? RunningAIApps.refusal(for: path, home: home)
            ?? CodexSessions.refusal(for: path, home: home)
    }

    /// Called after every scan (and with nil when the tree is gone), so
    /// staging can measure from the tree when that is exact (TASK-082).
    public func setScanContext(_ context: StorageSharing.ScanContext?) {
        scanContext = context
    }

    public func stage(
        _ url: URL,
        size: Int64,
        reason: String,
        sharesStorageGroup: String? = nil,
        groupCopyCount: Int = 1
    ) async -> Bool {
        // Standardized first: what is checked is exactly what would be moved.
        let standardized = url.standardizedFileURL
        guard !isCommitting, Self.refusal(for: standardized.path, home: home) == nil else { return false }
        guard !items.contains(where: { $0.url.standardizedFileURL == standardized }) else { return false }

        let item = StagedItem(
            url: standardized,
            size: size,
            reason: reason,
            sharesStorageGroup: sharesStorageGroup,
            groupCopyCount: max(groupCopyCount, 1),
            sharing: nil,
            isMeasuring: true,
            realPath: NeverStage.realPath(standardized.path)
        )
        add(item)
        return true
    }

    /// Adds every path of `group` or none. Nil when added; otherwise why not,
    /// as a sentence for the user. A path that no longer exists is left out,
    /// and one that was already in the list by itself joins the group.
    public func stageGroup(_ group: Group, paths: [(url: URL, size: Int64)], reason: String) -> String? {
        if isCommitting { return "Still moving the last cleanup. Try again in a moment." }
        if items.contains(where: { $0.group?.name == group.name }) { return "Already in the basket" }
        var parts: [StagedItem] = []
        for (url, size) in paths {
            let standardized = url.standardizedFileURL
            guard Self.isThere(standardized.path) else { continue }
            if let refused = Self.refusal(for: standardized.path, home: home) { return refused }
            parts.append(StagedItem(url: standardized, size: size, reason: reason, sharesStorageGroup: nil, groupCopyCount: 1,
                                    sharing: nil, isMeasuring: true, realPath: NeverStage.realPath(standardized.path), group: group))
        }
        guard !parts.isEmpty else { return "It’s no longer there — it was moved or deleted since the scan." }
        let joining = Set(parts.map(\.url))
        items.removeAll { $0.group == nil && joining.contains($0.url) }
        parts.forEach(add)
        return nil
    }

    static func isThere(_ path: String) -> Bool {
        var info = stat()
        return lstat(path, &info) == 0
    }

    private func add(_ item: StagedItem) {
        items.append(item)
        // Measure off the actor and off Swift's cooperative pool, so staging
        // a huge folder returns immediately and never parks a thread.
        let id = item.id
        let measuredPath = item.url.path
        let context = scanContext
        Task {
            // At most `measurementLimit` walks at once: each is a thread, and
            // staging 200 folders used to start 200 (MAC-FIXES-FROM-WINDOWS §2.3).
            await self.acquireMeasurementSlot()
            // The tree first: exact when it can be, nil otherwise.
            if let context, let seeded = await StorageSharing.seededProfileOffPool(context: context, path: measuredPath) {
                self.recordMeasurement(seeded, source: .scan(context.capturedAt), for: id)
            } else {
                let sharing = await StorageSharing.profileOffPool(atPath: measuredPath)
                self.recordMeasurement(sharing, source: .walk, for: id)
            }
            self.releaseMeasurementSlot()
        }
    }

    static let measurementLimit = 8
    private var activeMeasurements = 0
    private var measurementSlotWaiters: [CheckedContinuation<Void, Never>] = []
    /// The most measurements that ever ran at once (tests check the limit).
    private(set) var peakActiveMeasurements = 0

    private func acquireMeasurementSlot() async {
        if activeMeasurements >= Self.measurementLimit {
            await withCheckedContinuation { measurementSlotWaiters.append($0) }
        } else {
            activeMeasurements += 1
        }
        peakActiveMeasurements = max(peakActiveMeasurements, activeMeasurements)
    }

    private func releaseMeasurementSlot() {
        if measurementSlotWaiters.isEmpty {
            activeMeasurements -= 1
        } else {
            // Hand the slot straight to the next waiter.
            measurementSlotWaiters.removeFirst().resume()
        }
    }

    /// How many staged items still have their size being measured.
    public func measuringCount() -> Int { items.filter(\.isMeasuring).count }

    private func recordMeasurement(_ sharing: StorageSharing.Profile?, source: MeasurementSource, for id: UUID) {
        if let index = items.firstIndex(where: { $0.id == id }) {
            items[index].sharing = sharing
            items[index].isMeasuring = false
            items[index].measurementSource = source
        }
        resumeWaitersIfSettled()
    }

    private func resumeWaitersIfSettled() {
        guard !items.contains(where: \.isMeasuring) else { return }
        let waiters = measurementWaiters
        measurementWaiters.removeAll()
        waiters.forEach { $0.resume() }
    }

    /// Suspends until every staged item has been measured.
    public func waitForMeasurements() async {
        guard items.contains(where: \.isMeasuring) else { return }
        await withCheckedContinuation { measurementWaiters.append($0) }
    }

    /// Takes an item out. Taking out one part takes out its whole group.
    public func unstage(id: UUID) {
        let group = items.first { $0.id == id }?.group?.id ?? id
        items.removeAll { $0.id == id || $0.group?.id == group }
        resumeWaitersIfSettled()
    }

    public func allItems() -> [StagedItem] { items }

    /// Bytes a confirm would free once the Trash is emptied.
    public func totalSize() -> Int64 {
        Self.estimate(for: items).bytes
    }

    public func reclaimEstimate() -> ReclaimEstimate {
        Self.estimate(for: items)
    }

    /// Reclaim math across a set of staged items (TASK-038).
    ///
    /// - An item inside another queued item's folder is skipped: the folder's
    ///   profile already contains it, and counting both was a double count.
    /// - Ordinary data counts in full (its PRIVATESIZE on APFS).
    /// - A hard-linked inode counts once, and only when every one of its names
    ///   is queued — pnpm's `node_modules`, hard-linked into a global store,
    ///   frees almost nothing on its own.
    /// - A pure-clone family counts its shared blocks once, and only when the
    ///   whole family is queued.
    /// - Items that could not be examined fall back to the size the caller
    ///   gave, plus the caller's shared-storage hint (the pre-TASK-038 rule).
    static func estimate(for items: [StagedItem]) -> ReclaimEstimate {
        var result = ReclaimEstimate.empty
        let ordered = items.sorted { $0.url.path < $1.url.path }
        let covered = coveredItemIDs(in: ordered)

        var hardLinks: [StorageSharing.InodeKey: (share: StorageSharing.HardLinkShare, owner: UUID)] = [:]
        var clones: [StorageSharing.CloneKey: (share: StorageSharing.CloneShare, owner: UUID)] = [:]
        var hinted: [String: (staged: Int, copyCount: Int, fileSize: Int64, owner: UUID)] = [:]

        for item in ordered {
            result.perItem[item.id] = 0
            guard !covered.contains(item.id) else { continue }

            if item.isMeasuring {
                // Provisional until measured: the caller's size, flagged.
                result.isCalculating = true
                result.perItem[item.id, default: 0] += item.size
                continue
            }
            guard let profile = item.sharing else {
                result.isLowerBound = true
                if let key = item.sharesStorageGroup {
                    var entry = hinted[key]
                        ?? (staged: 0, copyCount: item.groupCopyCount, fileSize: item.size, owner: item.id)
                    entry.staged += 1
                    entry.copyCount = max(entry.copyCount, item.groupCopyCount)
                    hinted[key] = entry
                } else {
                    result.perItem[item.id, default: 0] += item.size
                }
                continue
            }

            result.perItem[item.id, default: 0] += profile.ownedBytes
            result.sharedUnattributed += profile.sharedUnattributedBytes
            if profile.sharedUnattributedBytes > 0 || !profile.isComplete {
                result.isLowerBound = true
            }
            for (key, share) in profile.hardLinks {
                if var existing = hardLinks[key] {
                    existing.share.namesStaged += share.namesStaged
                    hardLinks[key] = existing
                } else {
                    hardLinks[key] = (share, item.id)
                }
            }
            for (key, share) in profile.clones {
                if var existing = clones[key] {
                    existing.share.membersStaged += share.membersStaged
                    existing.share.familySize = max(existing.share.familySize, share.familySize)
                    existing.share.sharedBytes = max(existing.share.sharedBytes, share.sharedBytes)
                    clones[key] = existing
                } else {
                    clones[key] = (share, item.id)
                }
            }
        }

        for (_, entry) in hardLinks {
            if entry.share.namesStaged >= entry.share.linkCount {
                result.perItem[entry.owner, default: 0] += entry.share.bytes
            } else {
                result.heldByUnqueuedCopies += entry.share.bytes
            }
        }
        for (_, entry) in clones {
            if entry.share.membersStaged >= entry.share.familySize {
                result.perItem[entry.owner, default: 0] += entry.share.sharedBytes
            } else {
                result.heldByUnqueuedCopies += entry.share.sharedBytes
            }
        }
        for (_, entry) in hinted where entry.copyCount > 0 {
            if entry.staged >= entry.copyCount {
                result.perItem[entry.owner, default: 0] += entry.fileSize
            } else {
                result.heldByUnqueuedCopies += entry.fileSize
            }
        }

        result.bytes = result.perItem.values.reduce(0, +)
        return result
    }

    /// Items whose path lies inside another queued item's folder.
    static func coveredItemIDs(in items: [StagedItem]) -> Set<UUID> {
        let folders = items.map { $0.url.path.hasSuffix("/") ? $0.url.path : $0.url.path + "/" }
        var covered = Set<UUID>()
        for (index, item) in items.enumerated() {
            let path = item.url.path
            for (otherIndex, folder) in folders.enumerated() where otherIndex != index {
                if path.hasPrefix(folder) {
                    covered.insert(item.id)
                    break
                }
            }
        }
        return covered
    }

    /// Executes the staged cleanup: moves every item to the Trash. Returns
    /// per-item results so the UI can report partial failures (e.g. a
    /// TCC-protected path) without losing track of what did succeed.
    @discardableResult
    public func commit() async -> [(item: StagedItem, error: Error?)] {
        await commitReport().entries.map { ($0.item, $0.error) }
    }

    /// `commit()` plus what it freed. Folders go first; an item inside a
    /// folder that moved successfully went with it, so it is reported as
    /// moved rather than retried and shown as a failure.
    ///
    /// `only` limits it to the items the user confirmed. `moved` is called
    /// after every single move with everything moved so far, before the next
    /// one starts: saving it there means quitting or a crash halfway can't
    /// lose the way back (issue #36).
    public func commitReport(only: Set<UUID>? = nil, moved: (@Sendable ([CleanupRecord.Item]) -> Void)? = nil,
                             progress: (@Sendable (CommitProgress) -> Void)? = nil) async -> CommitReport {
        await commitReport(movingToTrash: Self.moveToTrash, only: only, moved: moved, progress: progress)
    }

    private var isCommitting = false

    /// What a commit is doing, for a progress bar (MAC-FIXES-FROM-WINDOWS §2.3).
    public enum CommitProgress: Sendable, Equatable {
        /// Finishing size measurements before anything moves.
        case verifying(done: Int, total: Int)
        case moving(done: Int, total: Int)
    }

    /// The only function in the app that removes anything from its place on
    /// disk, and it only ever moves to the Trash. Returns where it went.
    private static func moveToTrash(_ url: URL) throws -> URL? {
        var trashedURL: NSURL?
        try FileManager.default.trashItem(at: url, resultingItemURL: &trashedURL)
        return trashedURL as URL?
    }

    /// Seam for tests only, so the commit ordering can be checked without
    /// filling the developer's real Trash. Production code must go through
    /// `commitReport()`, whose mover is `moveToTrash` — never pass a deleting
    /// function here.
    func commitReport(movingToTrash move: (URL) throws -> URL?,
                      movingBack: (URL, URL) throws -> Void = { try FileManager.default.moveItem(at: $0, to: $1) },
                      only: Set<UUID>? = nil,
                      moved report: (@Sendable ([CleanupRecord.Item]) -> Void)? = nil,
                      progress: (@Sendable (CommitProgress) -> Void)? = nil) async -> CommitReport {
        // The receipt must be computed from real measurements, and a moved
        // item can no longer be measured — so finish measuring first, and
        // say so while it happens.
        guard !isCommitting else { return CommitReport(entries: [], freedWhenTrashEmptied: 0, isLowerBound: false) }
        isCommitting = true
        defer { isCommitting = false }
        let total = items.count
        if let progress {
            while items.contains(where: \.isMeasuring) {
                progress(.verifying(done: total - measuringCount(), total: total))
                try? await Task.sleep(nanoseconds: 150_000_000)
            }
            progress(.verifying(done: total, total: total))
        }
        await waitForMeasurements()
        let ordered = items.filter { only?.contains($0.id) ?? true }.sorted {
            $0.url.pathComponents.count == $1.url.pathComponents.count
                ? $0.url.path < $1.url.path
                : $0.url.pathComponents.count < $1.url.pathComponents.count
        }
        // Moving to the Trash is a rename — measured 0.6 ms a file and 3 ms for
        // an 8k-file folder — so items go one at a time (the Windows build had
        // to batch its shell calls; MAC-FIXES-FROM-WINDOWS §2.1). What was
        // slow was this check scanning every moved path per item; a set and
        // the item's own ancestors make it O(depth).
        var moved = Set<String>()
        func insideMovedFolder(_ path: String) -> Bool {
            var parent = (path as NSString).deletingLastPathComponent
            while !parent.isEmpty, parent != "/" {
                if moved.contains(parent) { return true }
                parent = (parent as NSString).deletingLastPathComponent
            }
            return false
        }
        var outcomes: [(item: StagedItem, error: Error?, withFolder: Bool, trashed: URL?)] = []
        /// What is in the Trash now, for the Put Back record.
        var inTrash: [CleanupRecord.Item] = []
        func noteMoved(_ item: StagedItem, _ trashed: URL?) {
            guard let trashed else { return }
            inTrash.append(.init(originalPath: item.url.path, trashedPath: trashed.path, bytes: item.size, group: item.group?.name))
            report?(inTrash)
        }
        /// Checked again now: the folder above may have been swapped for a
        /// link, protected files may have appeared, or a session may have been
        /// opened since the item was added (issues #27 and #65).
        func check(_ item: StagedItem) throws {
            let path = item.url.path
            if let reason = Self.refusal(for: path, home: home) { throw CleanupRefusal(reason: reason) }
            guard item.realPath == NeverStage.realPath(path) else {
                throw CleanupRefusal(reason: "The folder it’s in now points somewhere else. Remove it from the list and add it again if you’re sure.")
            }
        }
        func markMoved(_ path: String) { moved.insert(path.hasSuffix("/") && path.count > 1 ? String(path.dropLast()) : path) }

        /// All parts or none: when one can't move, the ones that did go back.
        func moveGroup(_ parts: [StagedItem]) {
            let waiting = parts.filter { !insideMovedFolder($0.url.path) && Self.isThere($0.url.path) }
            var done: [(item: StagedItem, trashed: URL?)] = []
            var failure: (item: StagedItem, error: Error)?
            do {
                guard !waiting.isEmpty || parts.contains(where: { insideMovedFolder($0.url.path) }) else {
                    throw CleanupRefusal(reason: "It’s no longer there — it was moved or deleted since the scan.")
                }
                // Every part is checked before the first one moves.
                for item in waiting { failure = (item, CleanupRefusal(reason: "")); try check(item) }
                for item in waiting {
                    failure = (item, CleanupRefusal(reason: ""))
                    let trashed = try move(item.url)
                    done.append((item, trashed))
                    noteMoved(item, trashed)
                }
                failure = nil
            } catch {
                failure = (failure?.item ?? parts[0], error)
            }
            guard let failure else {
                for part in parts {
                    let trashed = done.first { $0.item.id == part.id }
                    if trashed != nil { markMoved(part.url.path) }
                    // Gone already, or it went with its folder: nothing left to do.
                    outcomes.append((part, nil, trashed == nil, trashed?.trashed))
                }
                return
            }
            var stuck: [UUID: URL] = [:]
            for (item, trashed) in done.reversed() {
                guard let trashed else { continue }
                do {
                    try movingBack(trashed, item.url)
                    inTrash.removeAll { $0.trashedPath == trashed.path }
                } catch { stuck[item.id] = trashed }
            }
            if !done.isEmpty { report?(inTrash) }
            let why = Self.plainReason(failure.error)
            let reason = failure.error is CleanupRefusal ? why
                : "“\(failure.item.url.lastPathComponent)” couldn’t be moved, so " + (stuck.isEmpty ? "nothing was. " : "only part of it was. ") + why
            for part in parts {
                if let trashed = stuck[part.id] {
                    markMoved(part.url.path)
                    outcomes.append((part, nil, false, trashed))
                } else {
                    outcomes.append((part, CleanupRefusal(reason: reason), false, nil))
                }
            }
        }

        var groupsDone = Set<UUID>()
        for item in ordered {
            defer { progress?(.moving(done: outcomes.count, total: ordered.count)) }
            if let group = item.group {
                if groupsDone.insert(group.id).inserted { moveGroup(ordered.filter { $0.group?.id == group.id }) }
                continue
            }
            let path = item.url.path
            if insideMovedFolder(path) {
                outcomes.append((item, nil, true, nil))
                continue
            }
            do {
                try check(item)
                let trashed = try move(item.url)
                markMoved(path)
                noteMoved(item, trashed)
                outcomes.append((item, nil, false, trashed))
            } catch {
                outcomes.append((item, error, false, nil))
            }
        }

        let succeeded = outcomes.filter { $0.error == nil }.map(\.item)
        let freed = Self.estimate(for: succeeded)
        let entries = outcomes.map { outcome in
            CommitEntry(
                item: outcome.item,
                error: outcome.error,
                movedWithFolder: outcome.withFolder,
                freedBytes: outcome.error == nil ? (freed.perItem[outcome.item.id] ?? 0) : 0,
                trashedURL: outcome.trashed
            )
        }

        // Clear only the items that succeeded, so failures stay staged
        // for the user to retry (e.g. after granting Full Disk Access).
        var failures: [UUID: String] = [:]
        for outcome in outcomes { if let error = outcome.error { failures[outcome.item.id] = Self.plainReason(error) } }
        let handled = Set(outcomes.map(\.item.id))
        items = items.compactMap { item in
            guard handled.contains(item.id) else { return item }
            guard let reason = failures[item.id] else { return nil }
            var kept = item
            kept.lastFailure = reason
            return kept
        }
        return CommitReport(entries: entries, freedWhenTrashEmptied: freed.bytes, isLowerBound: freed.isLowerBound)
    }
}
