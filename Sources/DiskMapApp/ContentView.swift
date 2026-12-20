import SwiftUI
import AppKit
import DiskMapCore

private struct PreparedScan: Sendable {
    var allocated: [Int64]
    var logical: [Int64]
    var fileCounts: [Int]
    var folderCounts: [Int]
    var quickWins: [QuickWins.Hit]
    var fileTypes: [FileTypeTotals]
    var analysis: AnalysisSnapshot
    // Per-screen catalogs are NOT here: they are built on first visit
    // (TASK-043). Everything in this struct is what first paint needs.
}

struct CleanupStageRequest: Sendable {
    var url: URL
    var size: Int64
    var reason: String
    var sharesStorageGroup: String? = nil
    var groupCopyCount: Int = 1
}

struct CleanupStageSummary: Sendable {
    var added = 0
    var alreadyPresent = 0
    var rejected = 0
    var wasBusy = false
    var addedURLs: [URL] = []
    var rejectedURLs: [URL] = []
}

/// Shared so launch-argument scans start from `applicationDidFinishLaunching`
/// (the window may not be on screen yet) and the view still shows live
/// `scannedCount` updates.
@MainActor
final class ScanModel: ObservableObject {
    /// In `--deterministic` harness runs (TASK-084) the model keeps no cache
    /// and writes nothing, so every render starts from the same state.
    static let shared = SnapshotHarness.isDeterministic
        ? ScanModel()
        : ScanModel(scanCache: ScanCache(directory: ScanCache.defaultDirectory(), slot: "app"), recordsLastScan: true)

    @Published var tree: FileTree?
    /// What grew since about a week ago, from the storage history (TASK-079).
    @Published var weekComparison: StorageHistory.Comparison?
    @Published var allocatedTotals: [Int64] = []
    @Published var logicalTotals: [Int64] = []
    @Published var isScanning = false
    @Published var scannedCount = 0
    /// What the walk has found so far, a few times a second (TASK-044).
    @Published var liveProgress: ScanProgress?
    enum ScanPhase: Equatable { case idle, checkingChanges, walking, summarizing }

    /// Quick: start from the cached last scan and re-read only what changed
    /// (TASK-061), falling back to a full walk when that can't be trusted.
    enum ScanMode { case quick, full }

    /// How the tree on screen was produced — shown on Overview so a quick
    /// update is never mistaken for a fresh walk.
    enum ScanKind: Equatable {
        case full(seconds: Double, fallbackReason: String?)
        case quick(seconds: Double, changedFolders: Int, walkedFolders: Int)
    }
    @Published var lastScanKind: ScanKind?

    /// Where quick rescans start from. Nil for models made in tests, so they
    /// never write into the user's Application Support.
    let scanCache: ScanCache?
    private var cacheSave: Task<Void, Never>?
    /// The baseline that describes `tree`, so a Rescan can update the tree
    /// in memory instead of reading the cache back from disk.
    private var treeBaseline: ScanCache.Baseline?

    /// Only the app's own model remembers the last scan for the menu bar;
    /// models made in tests never write to the user's preferences.
    let recordsLastScan: Bool

    init(scanCache: ScanCache? = nil, recordsLastScan: Bool = false) {
        self.scanCache = scanCache
        self.recordsLastScan = recordsLastScan
        // The app's own model remembers the last cleanup across launches.
        if recordsLastScan, let record = CleanupRecord.load(from: CleanupRecord.defaultURL()), !record.items.isEmpty {
            lastCleanup = record
        }
        // Every cleanup, for History & Put Back; the first run after updating
        // starts from the one cleanup the app already remembered.
        if recordsLastScan {
            cleanupHistory = CleanupHistory.load(from: CleanupHistory.defaultURL()) ?? CleanupHistory.seeded(from: lastCleanup)
            // Quit or crashed halfway through a move: it belongs in History too.
            cleanupHistory.adopt(lastCleanup)
        }
        if recordsLastScan {
            savedSearches = SavedSearches.decode(UserDefaults.standard.string(forKey: Self.savedSearchesKey))
        }
    }

    /// What the last Move to Trash moved, and where to, for Put Back (TASK-080).
    @Published var lastCleanup: CleanupRecord?

    /// Every cleanup and what has been put back since (History & Put Back).
    @Published var cleanupHistory = CleanupHistory()

    private func persistHistory() {
        guard recordsLastScan else { return }
        do { try cleanupHistory.save(to: CleanupHistory.defaultURL()) } catch {
            ScanModel.appendLog("cleanup history write failed: \(error.localizedDescription)")
        }
    }

    /// Puts some items of one cleanup back from the Trash, with the same rules
    /// as Put Back for the last cleanup: skipped, with the reason, when they
    /// are gone from the Trash or something new sits at the old path.
    func putBack(_ items: [CleanupRecord.Item], fromCleanup number: Int) async {
        guard !items.isEmpty, let entry = cleanupHistory.entries.first(where: { $0.number == number }) else { return }
        let record = CleanupRecord(date: entry.record.date, items: items)
        let report = await Task.detached(priority: .userInitiated) { CleanupQueue.putBack(record) }.value
        cleanupHistory.markRestored(report.restored, in: number)
        persistHistory()
        // The last cleanup's Put Back no longer offers what came back.
        if let last = lastCleanup, last.date == entry.record.date {
            let back = Set(report.restored.map(\.trashedPath))
            let rest = last.items.filter { !back.contains($0.trashedPath) }
            lastCleanup = rest.isEmpty ? nil : CleanupRecord(date: last.date, items: rest)
            persistLastCleanup()
        }
        showToast(report.skipped.isEmpty
                  ? "Put back \(report.restored.count) item\(report.restored.count == 1 ? "" : "s")"
                  : "Put back \(report.restored.count) of \(items.count) — \(report.skipped.first?.reason ?? "")")
        if !report.restored.isEmpty, let root = rootURL, !isScanning {
            await scan(root, mode: .quick)
        }
    }

    /// Find queries kept in the sidebar, and their live totals (TASK-081).
    @Published var savedSearches: [SavedSearch] = []
    @Published var savedSearchTotals: [UUID: SavedSearches.Total] = [:]
    var savedSearchTotalsTask: Task<Void, Never>?

    private func persistLastCleanup() {
        guard recordsLastScan else { return }
        let record = lastCleanup ?? CleanupRecord(date: Date(), items: [])
        do { try record.save(to: CleanupRecord.defaultURL()) } catch {
            ScanModel.appendLog("last cleanup record write failed: \(error.localizedDescription)")
        }
    }

    /// Moves the last cleanup's items back from the Trash, skipping (and
    /// saying why) anything emptied from the Trash or replaced since; then a
    /// quick rescan so the numbers include them again.
    func putBackLastCleanup() async {
        guard let record = lastCleanup, !record.items.isEmpty else { return }
        let report = await Task.detached(priority: .userInitiated) { CleanupQueue.putBack(record) }.value
        lastCleanup = nil
        persistLastCleanup()
        if let entry = cleanupHistory.entries.first(where: { $0.record.date == record.date }) {
            cleanupHistory.markRestored(report.restored, in: entry.number)
            persistHistory()
        }
        let total = record.items.count
        showToast(report.skipped.isEmpty
                  ? "Put back \(report.restored.count) item\(report.restored.count == 1 ? "" : "s")"
                  : "Put back \(report.restored.count) of \(total)")
        lastCommitLines = report.restored.map { "Put back: \(CanonicalPath.displayPath(absolutePath: $0.originalPath))" }
            + report.skipped.map { "Not put back: \(CanonicalPath.displayPath(absolutePath: $0.item.originalPath)) — \($0.reason)" }
        if !report.restored.isEmpty, let root = rootURL, !isScanning {
            await scan(root, mode: .quick)
        }
    }
    /// Walking the disk, or turning the walk into the first screen (TASK-046).
    @Published var scanPhase: ScanPhase = .idle
    @Published var rootURL: URL?
    @Published var pendingRootURL: URL?
    @Published var duplicateGroups: [DuplicateGroup] = []
    @Published var isFindingDuplicates = false
    @Published var duplicatePhase: DuplicateScanPhase = .idle
    @Published var duplicateProgressDone = 0
    @Published var duplicateProgressTotal = 0
    @Published var duplicateFilesExamined = 0
    @Published var duplicateCandidateCount = 0
    @Published var duplicateStartedAt: Date?
    @Published var duplicateLastProgressAt: Date?
    @Published var duplicateError: String?
    @Published var duplicateDidRun = false
    private var duplicateTask: Task<Void, Never>?
    private var duplicateOperationID: UUID?
    @Published var stagedItems: [CleanupQueue.StagedItem] = []
    @Published var reclaimableBytes: Int64 = 0
    /// Full breakdown behind `reclaimableBytes`: what stays in use because
    /// other copies are not queued, and whether the figure is a lower bound.
    @Published var reclaimEstimate: CleanupQueue.ReclaimEstimate = .empty
    @Published var isStagingCleanup = false
    @Published var lastCommitLines: [String] = []
    @Published var sizeBasis: SizeBasis = .allocated
    @Published var currentNode: Int32 = 0
    @Published var selectedNode: Int32 = 0
    @Published var recentRoots: [URL] = ScanModel.loadRecentRoots()
    @Published var lastScanSeconds: Double?
    /// When the last scan finished (the page bar's "Scanned 2 minutes ago").
    @Published var lastScanFinishedAt: Date?
    /// Directories the last scan could not open for lack of permission
    /// (TASK-039). Every total above them is short by what they hold.
    @Published var deniedDirectoryIDs: [Int32] = []
    @Published var descendantFileCounts: [Int] = []
    @Published var descendantFolderCounts: [Int] = []
    @Published var cachedQuickWins: [QuickWins.Hit] = []
    @Published var cachedFileTypes: [FileTypeTotals] = []
    @Published var toastMessage: String?
    @Published var exploreMode: ExploreViewMode = .treemap
    @Published var colorMode: ExploreColorMode = .freeable
    @Published var depthLevel: Double = 7
    @Published var topNav: TopNavTab = .explore
    @Published var destination: AppDestination = .overview
    /// New value per committed scan — views key one-shot work (the Search
    /// page's name index) to it instead of recomputing on every render (PR #16).
    @Published var scanID = UUID()
    /// The Find screen's query text (TASK-060). Lives here so ⌘K can hand a
    /// query over, and so it survives switching screens.
    @Published var findQuery = ""
    @Published var findSort: FileQuery.Sort = .largest
    /// The cleanup queue sheet; published so ⇧⌘⌫ can open it from the menu.
    @Published var isCleanupQueuePresented = false
    /// A bulk add or a risky single add waiting for an answer (StageConfirmation.swift).
    @Published var pendingBulkStage: BulkStageProposal?
    @Published var pendingRiskyStage: RiskyStageProposal?
    /// What Move to Trash is doing, while it runs.
    @Published var commitProgress: CleanupQueue.CommitProgress?
    /// Nodes ⌘/⇧-selected together (MultiSelection.swift).
    @Published var multiSelection: Set<Int32> = []
    var selectionAnchor: Int32?
    @Published var analysis: AnalysisSnapshot = .empty
    /// "Where's the rest?" for the last scan: the disk's used space split
    /// into parts that add up. Nil until read (it runs diskutil, off the
    /// main thread) and on disks that aren't APFS.
    @Published var spaceAccount: SpaceAccount?
    @Published var isSpaceAccountPresented = false
    /// Storage macOS fills by itself (P2), measured where it lives. Nil
    /// until read; read with the space account after each scan.
    @Published var systemStorage: [SystemStorageCatalog.Item]?
    /// Xcode and simulator storage (P3), measured where it lives.
    /// AI apps by project and session. Holds session titles, so it is never
    /// saved, exported or logged.
    @Published private(set) var cachedAIApps: [AIAppStorage] = []
    /// The Developer tab to open next, set from ⌘K.
    @Published var requestedDeveloperTab: String?
    @Published var xcodeStorage: [SystemStorageCatalog.Item]?
    /// Time Machine snapshot deletion from "Where's the rest?" (decision D1).
    enum SnapshotDeletion: Equatable {
        case idle, running
        case finished(deleted: Int, alreadyGone: Int = 0, failed: [String])
    }
    @Published var snapshotDeletion: SnapshotDeletion = .idle
    /// With clone accounting off (the default): where cloned copies probably
    /// inflate the totals, sampled after each scan. Allocated bytes.
    @Published var cloneSurvey: CloneSurvey = .empty
    private var cloneSurveyTask: Task<Void, Never>?
    /// When set, Biggest Files filters to files under this absolute path prefix.
    @Published var folderFilterPath: String? = nil
    /// When set, Biggest Files shows one storage category (a StorageClass id);
    /// Overview's category rows set it (MAC-FIXES-FROM-WINDOWS §4.5).
    @Published var categoryFilter: String? = nil
    /// Precomputed after scan — Forgotten Files must not re-walk the tree on every click.
    @Published var cachedForgotten: [ForgottenCandidate] = []
    @Published var cachedForgottenSummary: ForgottenSummary = .empty
    @Published var cachedReviewables: [ReviewableTarget] = []
    @Published var cachedReviewableSummary: ReviewableSummary = .empty
    @Published var cachedDeveloper: DeveloperCatalogResult = .empty
    @Published var cachedOldDownloads: OldDownloadsCatalogResult = .empty
    @Published var cachedLargeMedia: MediaCatalogResult = .empty

    let cleanupQueue = CleanupQueue()
    let fileTypeCategories = FileTypeCatalog.loadBundled()

    var selectedTotals: [Int64] {
        sizeBasis == .logical ? logicalTotals : allocatedTotals
    }

    private var didStartLaunchScan = false
    private let logURL = URL(fileURLWithPath: "/tmp/diskmap-scan.log")
    /// Bumped on cancel / new scan so a finished walk can discard stale results.
    private var scanGeneration = 0

    func startIfRequested() {
        guard !didStartLaunchScan else { return }
        let args = CommandLine.arguments
        log("launch args: \(args.joined(separator: " | "))")
        guard let index = args.firstIndex(of: "--scan"), args.indices.contains(index + 1) else { return }
        didStartLaunchScan = true
        let url = URL(fileURLWithPath: args[index + 1], isDirectory: true)
        Task { await scan(url) }
    }

    func cancelScan() {
        scanGeneration += 1
        isScanning = false
        scanPhase = .idle
        liveProgress = nil
        pendingRootURL = nil
        if tree == nil {
            rootURL = nil
            scannedCount = 0
        }
        log("scan cancelled")
    }

    func scan(_ url: URL, mode: ScanMode = .quick) async {
        // PR #16 guarded against a second concurrent scan. Here a different
        // folder still supersedes the running scan (the generation check
        // drops the old result), but a repeat request for the folder already
        // being scanned is ignored rather than starting a duplicate walk.
        if isScanning, let current = pendingRootURL ?? rootURL,
           current.standardizedFileURL.path == url.standardizedFileURL.path {
            log("scan ignored: already scanning \(url.path)")
            return
        }
        scanGeneration += 1
        let generation = scanGeneration
        let hasCommittedScan = tree != nil
        pendingRootURL = url
        if !hasCommittedScan { rootURL = url }
        isScanning = true
        scannedCount = 0
        liveProgress = nil
        scanPhase = .walking
        cancelDuplicateSearch()
        if !hasCommittedScan {
            currentNode = 0
            allocatedTotals = []
            logicalTotals = []
            descendantFileCounts = []
            descendantFolderCounts = []
            cachedQuickWins = []
            cachedFileTypes = []
            folderFilterPath = nil
            cachedForgotten = []
            cachedForgottenSummary = .empty
            cachedReviewables = []
            cachedReviewableSummary = .empty
            cachedDeveloper = .empty
            cachedOldDownloads = .empty
            cachedLargeMedia = .empty
        }
        log("scan start \(url.path)")

        let before = ProcessMemory.current()
        log("rss_before_scan=\(before?.residentBytes ?? 0)")

        var quickUpdate: IncrementalScan.Update?
        var fallbackReason: String?
        if mode == .quick, let scanCache, !CanonicalPath.mayContainFirmlinkTwins(scanRootPath: url.path) {
            scanPhase = .checkingChanges
            let base = tree.flatMap { current in
                treeBaseline.map { IncrementalScan.Base(tree: current, baseline: $0) }
            }
            // Without an in-memory base the update reads the cache from disk:
            // let a save still writing it finish first, so it never reads a
            // new tree with an old baseline (MAC-FIXES-FROM-WINDOWS §1.1).
            if base == nil { await cacheSave?.value }
            guard generation == scanGeneration else { return }
            switch await IncrementalScan.update(root: url, cache: scanCache, base: base, sharing: CloneAccounting.mode) {
            case .updated(let update): quickUpdate = update
            case .fullScanNeeded(let reason): fallbackReason = reason
            }
            guard generation == scanGeneration else { return }
            log("quick rescan: \(quickUpdate.map { "updated, \($0.changedDirectories) folders re-read" } ?? "full walk — \(fallbackReason ?? "")")")
            if quickUpdate == nil { scanPhase = .walking }
        }

        let engine = ScanEngine()
        let live: @Sendable (ScanProgress) -> Void = { [weak self] progress in
            Task { @MainActor in self?.deliverLive(progress, generation: generation) }
        }
        let counted: @Sendable (Int) -> Void = { [weak self] count in
            ScanModel.appendLog("scannedCount=\(count)")
            print("scannedCount=\(count)")
            fflush(stdout)
            Task { @MainActor in
                guard let self, self.scanGeneration == generation else { return }
                self.scannedCount = count
            }
        }
        let result: ScanEngine.Result
        if let quickUpdate {
            result = quickUpdate.scanResult
        } else {
            result = await engine.scan(root: url, sharing: CloneAccounting.mode, progress: counted, live: live)
        }
        guard generation == scanGeneration else {
            log("scan discarded (cancelled) path=\(url.path)")
            return
        }
        // Immediately after scan() returns: tree is retained, the
        // enumerator is not. Do this before rollUpSizes, which allocates
        // another array and would blend into the steady-state number.
        let afterReturn = ProcessMemory.current()
        let footprint = result.tree.storageFootprint()
        let summary = """
        DiskMap rss_before_scan=\(before?.residentBytes ?? 0)
        DiskMap rss_during_walk_peak=\(result.peakResidentBytesDuringWalk)
        DiskMap rss_after_scan_returns=\(afterReturn?.residentBytes ?? 0)
        DiskMap filetree_nodes=\(footprint.nodeCount) unique_names=\(footprint.uniqueNameCount) stride=\(FileTree.packedNodeStride)
        DiskMap filetree_packed_exact=\(footprint.packedNodeBytesExact)
        DiskMap filetree_packed_reserved=\(footprint.packedNodeBytesReserved)
        DiskMap filetree_name_headers=\(footprint.nameTableHeaderBytes)
        DiskMap filetree_name_utf8=\(footprint.nameUTF8Bytes)
        """
        print(summary)
        fflush(stdout)
        log(summary)

        scanPhase = .summarizing
        let scannedTree = result.tree
        let categories = fileTypeCategories
        let basis = sizeBasis
        let postWalkStarted = ContinuousClock.now
        let prepared = await Task.detached(priority: .userInitiated) {
            let both = scannedTree.rollUpBoth()
            let counts = scannedTree.rollUpDescendantCounts()
            let quickWins = QuickWins.find(in: scannedTree, root: url, patterns: QuickWins.bundledPatterns())
            // Same basis as everything else on screen (was always allocated,
            // so File Types disagreed with sizes after a logical rescan).
            let fileTypes = FileTypeCatalog.totals(in: scannedTree, sizes: basis == .logical ? both.logical : both.allocated,
                                                   categories: categories)
            let analysis = AnalysisSnapshot.build(
                tree: scannedTree, root: url, allocated: both.allocated, logical: both.logical,
                basis: basis, quickWins: quickWins, fileTypes: fileTypes
            )
            return PreparedScan(
                allocated: both.allocated, logical: both.logical,
                fileCounts: counts.files, folderCounts: counts.folders,
                quickWins: quickWins, fileTypes: fileTypes, analysis: analysis
            )
        }.value
        guard generation == scanGeneration else {
            log("prepared scan discarded (cancelled) path=\(url.path)")
            return
        }
        logNotDownloadedContrast(tree: scannedTree, logical: prepared.logical, allocated: prepared.allocated)
        tree = scannedTree
        scanID = UUID()
        rootURL = url
        allocatedTotals = prepared.allocated
        logicalTotals = prepared.logical
        descendantFileCounts = prepared.fileCounts
        descendantFolderCounts = prepared.folderCounts
        cachedQuickWins = prepared.quickWins
        cachedFileTypes = prepared.fileTypes
        analysis = prepared.analysis
        startCloneSurvey(tree: scannedTree, root: url, allocated: prepared.allocated)
        // New tree: every per-screen catalog is stale. Screens rebuild theirs
        // on first visit (and any open screen immediately, via the generation).
        invalidateCatalogs()
        duplicateGroups = []
        duplicatePhase = .idle
        duplicateProgressDone = 0
        duplicateProgressTotal = 0
        duplicateError = nil
        duplicateDidRun = false
        folderFilterPath = nil
        categoryFilter = nil
        selectedNode = 0
        currentNode = 0
        clearMultiSelection()   // node ids from the old tree mean nothing now
        lastScanSeconds = result.elapsedSeconds
        lastScanFinishedAt = SnapshotHarness.isDeterministic ? Date(timeIntervalSinceNow: -120) : Date()
        if let quickUpdate {
            lastScanKind = .quick(seconds: quickUpdate.elapsedSeconds, changedFolders: quickUpdate.changedDirectories,
                                  walkedFolders: quickUpdate.rewalkedSubtrees)
            saveScanCache(tree: scannedTree, baseline: quickUpdate.baseline)
        } else {
            lastScanKind = .full(seconds: result.elapsedSeconds, fallbackReason: mode == .quick ? fallbackReason : nil)
            if let baseline = IncrementalScan.baselineAfterFullScan(
                root: url, eventIDAtStart: result.eventIDAtStart,
                deniedPaths: result.deniedDirectoryIDs.map { scannedTree.path(of: $0, root: url).path }) {
                saveScanCache(tree: scannedTree, baseline: baseline)
            } else {
                treeBaseline = nil   // nothing describes this tree; the next Rescan walks
            }
        }
        deniedDirectoryIDs = result.deniedDirectoryIDs
        startSpaceAccount(root: url, generation: generation)
        // Staging a folder from this tree can skip the walk when exact (TASK-082).
        let context = StorageSharing.ScanContext(
            tree: scannedTree, rootPath: url.path, eventID: result.eventIDAtStart,
            volumeUUID: FSEventHistory.volumeUUID(forPath: FSEventHistory.realPath(url.path)),
            deniedIDs: Set(result.deniedDirectoryIDs),
            barrierMarker: scanCache?.directory.appendingPathComponent(".event-barrier"),
            capturedAt: Date())
        Task { await cleanupQueue.setScanContext(context) }
        if recordsLastScan {
            recordHistory(root: url, tree: scannedTree, allocated: prepared.allocated,
                          deniedCount: result.deniedDirectoryIDs.count)
        }
        refreshSavedSearchTotals()
        if recordsLastScan, let volume = VolumeStats.forPath(url.path) {
            LastScanRecord(rootPath: url.path, scannedAt: Date(), freeBytes: volume.freeBytes,
                           scannedBytes: prepared.allocated.first ?? 0).save()
        }
        rememberRecent(url)
        pendingRootURL = nil
        scanPhase = .idle
        liveProgress = nil
        isScanning = false
        let postWalk = postWalkStarted.duration(to: .now).components
        let postWalkSeconds = Double(postWalk.seconds) + Double(postWalk.attoseconds) / 1e18
        log("scan finished items=\(result.itemCount) walk_seconds=\(String(format: "%.3f", result.elapsedSeconds)) post_walk_seconds=\(String(format: "%.3f", postWalkSeconds))")
    }

    static let keepHistoryKey = "KeepStorageHistory"

    /// The app's history store. `-StorageHistoryDirectory <dir>` on the
    /// command line (argument domain, never persisted) points the snapshot
    /// harness at a scratch folder instead of the user's.
    nonisolated static func appHistory() -> StorageHistory {
        UserDefaults.standard.string(forKey: "StorageHistoryDirectory")
            .map { StorageHistory(directory: URL(fileURLWithPath: $0, isDirectory: true)) } ?? StorageHistory()
    }

    /// One small history entry per completed scan (TASK-079), written off the
    /// main thread; then the week's comparison for Overview and the menu bar.
    /// With history off nothing is written, but what is there still compares.
    private func recordHistory(root: URL, tree: FileTree, allocated: [Int64], deniedCount: Int) {
        let keep = UserDefaults.standard.object(forKey: Self.keepHistoryKey) as? Bool ?? true
        let volume = VolumeStats.forPath(root.path)
        Task { [weak self] in
            let comparison = await Task.detached(priority: .utility) { () -> StorageHistory.Comparison? in
                let entry = StorageHistory.Entry(
                    date: Date(), freeBytes: Int64(volume?.freeBytes ?? 0), totalBytes: Int64(volume?.totalBytes ?? 0),
                    scannedBytes: allocated.first ?? 0, deniedCount: deniedCount, sharingMode: tree.sharingMode.rawValue,
                    folders: StorageHistory.folders(tree: tree, totals: allocated))
                let history = ScanModel.appHistory()
                var entries = history.entries(for: root.path)
                if keep {
                    do { entries = try history.record(entry, rootPath: root.path) } catch {
                        ScanModel.appendLog("storage history write failed: \(error.localizedDescription)")
                    }
                }
                return StorageHistory.compare(entries, latest: entry)
            }.value
            guard let self, self.rootURL == root else { return }
            self.weekComparison = comparison
        }
    }

    /// Writes the cache off the main thread, one save at a time, so the
    /// first screen never waits on a 100+ MB write.
    private func saveScanCache(tree: FileTree, baseline: ScanCache.Baseline) {
        treeBaseline = baseline
        guard let scanCache else { return }
        let previous = cacheSave
        cacheSave = Task.detached(priority: .utility) {
            await previous?.value
            do {
                try scanCache.save(tree: tree, baseline: baseline)
            } catch {
                ScanModel.appendLog("scan cache save failed: \(error.localizedDescription)")
            }
        }
    }

    /// For tests and the harness: the cache write started by the last scan.
    func waitForCacheSave() async {
        await cacheSave?.value
    }

    /// Drops reports from a scan that was cancelled or superseded.
    private func deliverLive(_ progress: ScanProgress, generation: Int) {
        guard scanGeneration == generation, isScanning else { return }
        liveProgress = progress
    }

    /// Display paths for a few unreadable directories, for the notice.
    func deniedDirectoryExamples(limit: Int = 3) -> [String] {
        guard let tree, let rootURL else { return [] }
        return deniedDirectoryIDs.prefix(limit).map {
            CanonicalPath.displayPath(absolutePath: tree.path(of: $0, root: rootURL).path)
        }
    }

    /// System Settings → Privacy & Security → Full Disk Access. Only opens
    /// the pane; granting access is the user's decision.
    func openFullDiskAccessSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles") {
            NSWorkspace.shared.open(url)
        }
    }

    func isStaged(_ url: URL) -> Bool {
        stagedItems.contains { $0.url.standardizedFileURL == url.standardizedFileURL }
    }

    func showToast(_ message: String) {
        toastMessage = message
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 2_400_000_000)
            if toastMessage == message { toastMessage = nil }
        }
    }

    private func rememberRecent(_ url: URL) {
        var next = recentRoots.filter { $0.standardizedFileURL != url.standardizedFileURL }
        next.insert(url, at: 0)
        if next.count > 8 { next = Array(next.prefix(8)) }
        recentRoots = next
        Self.saveRecentRoots(next)
    }

    private static let recentKey = "diskmap.recentRoots"

    static func loadRecentRoots() -> [URL] {
        let paths = UserDefaults.standard.stringArray(forKey: recentKey) ?? []
        return paths.map { URL(fileURLWithPath: $0, isDirectory: true) }
    }

    static func saveRecentRoots(_ urls: [URL]) {
        UserDefaults.standard.set(urls.map(\.path), forKey: recentKey)
    }

    func findDuplicates() async {
        guard tree != nil, rootURL != nil else { return }
        cancelDuplicateSearch()
        let operationID = UUID()
        duplicateOperationID = operationID
        duplicateError = nil
        duplicateDidRun = false
        isFindingDuplicates = true
        duplicatePhase = .preparing
        duplicateProgressDone = 0
        duplicateProgressTotal = 0
        duplicateFilesExamined = 0
        duplicateCandidateCount = 0
        duplicateStartedAt = Date()
        duplicateLastProgressAt = Date()

        let task = Task { @MainActor in
            guard let tree = self.tree, let rootURL = self.rootURL else {
                self.isFindingDuplicates = false
                self.duplicatePhase = .idle
                return
            }
            do {
                self.duplicatePhase = .collecting
                let files = try await DuplicateFinder.candidatesAsync(in: tree, root: rootURL) { examined, candidates in
                    Task { @MainActor in
                        guard self.duplicateOperationID == operationID else { return }
                        self.duplicateFilesExamined = examined
                        self.duplicateCandidateCount = candidates
                        self.duplicateLastProgressAt = Date()
                    }
                }
                try Task.checkCancellation()
                guard self.duplicateOperationID == operationID else { return }
                self.duplicatePhase = .grouping
                let groups = try await DuplicateFinder.findDuplicates(candidates: files) { phase, done, total in
                    Task { @MainActor in
                        guard self.duplicateOperationID == operationID else { return }
                        self.duplicatePhase = phase
                        self.duplicateProgressDone = done
                        self.duplicateProgressTotal = total
                        self.duplicateLastProgressAt = Date()
                    }
                }
                try Task.checkCancellation()
                guard self.duplicateOperationID == operationID else { return }
                self.duplicatePhase = .assembling
                self.duplicateGroups = groups
                self.duplicatePhase = groups.isEmpty ? .noResults : .complete
                self.duplicateDidRun = true
                self.isFindingDuplicates = false
                self.duplicateOperationID = nil
            } catch is CancellationError {
                guard self.duplicateOperationID == operationID else { return }
                self.duplicatePhase = .cancelled
                self.isFindingDuplicates = false
                self.duplicateDidRun = true
                self.duplicateOperationID = nil
            } catch {
                guard self.duplicateOperationID == operationID else { return }
                self.duplicateError = error.localizedDescription
                self.duplicatePhase = .failed
                self.isFindingDuplicates = false
                self.duplicateDidRun = true
                self.duplicateOperationID = nil
            }
        }
        duplicateTask = task
        await task.value
    }

    func cancelDuplicateSearch() {
        duplicateOperationID = nil
        duplicateTask?.cancel()
        duplicateTask = nil
        if isFindingDuplicates {
            isFindingDuplicates = false
            duplicatePhase = .cancelled
            duplicateDidRun = true
        }
    }

    /// Samples the new tree for cloned copies when the scan didn't read clone
    /// facts. Off the main actor, after the first screen is up; ~1 s on a home.
    private func startCloneSurvey(tree: FileTree, root: URL, allocated: [Int64]) {
        cloneSurveyTask?.cancel()
        cloneSurvey = .empty
        // Deterministic harness runs skip it (it reads the live disk) unless
        // `--clone-survey` asks for it.
        guard !tree.hasSharingInfo,
              !SnapshotHarness.isDeterministic || CommandLine.arguments.contains("--clone-survey") else { return }
        let scan = scanID
        cloneSurveyTask = Task { [weak self] in
            let worker = Task.detached(priority: .utility) {
                CloneSurvey.run(tree: tree, root: root, allocated: allocated, isCancelled: { Task.isCancelled })
            }
            let survey = await withTaskCancellationHandler { await worker.value } onCancel: { worker.cancel() }
            guard let self, !Task.isCancelled, self.scanID == scan else { return }
            self.cloneSurvey = survey
            if let shared = survey.sharedBytes(of: 0, total: allocated.first ?? 0) {
                self.log("clone survey: about \(shared) bytes counted again, \(survey.filesChecked) files sampled")
            }
        }
    }

    /// Bytes `id` counts in full but probably occupies once (cloned copies),
    /// or nil when the survey has nothing worth saying about it.
    func cloneSharedBytes(of id: Int32) -> Int64? {
        guard Int(id) < allocatedTotals.count else { return nil }
        return cloneSurvey.sharedBytes(of: id, total: allocatedTotals[Int(id)])
    }

    /// Turns on counting each clone family once and rescans in full, so the
    /// estimate is replaced by exact figures.
    func countClonesOnce() {
        UserDefaults.standard.set(SharingMode.refcount.rawValue, forKey: CloneAccounting.key)
        guard let root = rootURL, !isScanning else { return }
        Task { await scan(root, mode: .full) }
    }

    /// Reads the volume split and local snapshots for the scan just
    /// finished. A newer scan discards the result.
    private func startSpaceAccount(root: URL, generation: Int) {
        spaceAccount = nil
        systemStorage = nil
        xcodeStorage = nil
        isSpaceAccountPresented = false
        if snapshotDeletion != .running { snapshotDeletion = .idle }
        let scanned = analysis.scannedOnDiskBytes
        let purgeable = Int64(clamping: analysis.volume?.purgeableBytes ?? 0)
        let denied = deniedDirectoryIDs.count
        if SnapshotHarness.isDeterministic {
            spaceAccount = SpaceAccount.build(
                breakdown: SnapshotHarness.fixedBreakdown, scanRootPath: root.path,
                // Demo renders (scripts/make-demo-fixture.sh) are sparse and
                // drawn with logical sizes; account with the same basis.
                scanRootMountPoint: "/System/Volumes/Data",
                scannedOnDiskBytes: CommandLine.arguments.contains("logical") ? (logicalTotals.first ?? scanned) : scanned,
                purgeableBytes: 6_400_000_000, snapshots: SnapshotHarness.fixedSnapshots, unreadableFolders: denied)
            systemStorage = SnapshotHarness.fixedSystemStorage
            xcodeStorage = SnapshotHarness.fixedXcodeStorage
            switch SnapshotHarness.restState {
            case "running": snapshotDeletion = .running
            case "deleted": snapshotDeletion = .finished(deleted: 2, failed: [])
            case "failed": snapshotDeletion = .finished(deleted: 1, failed: ["Failed to delete local snapshot '2026-10-21-101500'"])
            default: break
            }
            return
        }
        Task {
            let account = await Task.detached(priority: .utility) {
                SpaceAccount.read(scanRootPath: root.path, scannedOnDiskBytes: scanned,
                                  purgeableBytes: purgeable, unreadableFolders: denied)
            }.value
            guard generation == scanGeneration else { return }
            spaceAccount = account
            let system = await Task.detached(priority: .utility) { SystemStorageCatalog.measure() }.value
            guard generation == scanGeneration else { return }
            systemStorage = system
            let xcode = await Task.detached(priority: .utility) {
                SystemStorageCatalog.measure(entries: SystemStorageCatalog.loadEntries(resource: "developer-storage"))
            }.value
            guard generation == scanGeneration else { return }
            xcodeStorage = xcode
        }
    }

    /// Deletes the account's Apple Time Machine local snapshots, then
    /// re-reads the account so the freed space shows. The only direct
    /// deletion in the app (AGENTS.md rule 1); the confirmation is the
    /// caller's.
    func deleteTimeMachineSnapshots() {
        guard let account = spaceAccount, !account.timeMachineSnapshotNames.isEmpty,
              snapshotDeletion != .running, let root = rootURL else { return }
        let names = account.timeMachineSnapshotNames
        snapshotDeletion = .running
        let generation = scanGeneration
        let scanned = analysis.scannedOnDiskBytes
        let denied = deniedDirectoryIDs.count
        Task {
            let (results, refreshed) = await Task.detached(priority: .userInitiated) { () -> ([TimeMachineSnapshotRemoval.Result], SpaceAccount?) in
                let results = TimeMachineSnapshotRemoval.delete(names: names, volume: "/")
                let purgeable = Int64(clamping: VolumeStats.forPath(root.path, includePurgeable: true)?.purgeableBytes ?? 0)
                let account = SpaceAccount.read(scanRootPath: root.path, scannedOnDiskBytes: scanned,
                                                purgeableBytes: purgeable, unreadableFolders: denied)
                return (results, account)
            }.value
            let deleted = results.filter { $0.outcome == .deleted }.count
            let alreadyGone = results.filter { $0.outcome == .alreadyGone }.count
            let failed = results.compactMap { result -> String? in
                if case .failed(let reason) = result.outcome { return reason }
                return nil
            }
            log("time machine snapshots: deleted=\(deleted) gone=\(alreadyGone) failed=\(failed.count)")
            snapshotDeletion = .finished(deleted: deleted, alreadyGone: alreadyGone, failed: failed)
            guard generation == scanGeneration else { return }
            if let refreshed { spaceAccount = refreshed }
        }
    }

    func rebuildAnalysis() {
        guard let tree, let rootURL,
              allocatedTotals.count == tree.count,
              logicalTotals.count == tree.count else {
            analysis = .empty
            return
        }
        analysis = AnalysisSnapshot.build(
            tree: tree,
            root: rootURL,
            allocated: allocatedTotals,
            logical: logicalTotals,
            basis: sizeBasis,
            quickWins: cachedQuickWins
        )
    }

    // MARK: - Per-screen catalogs, built on first visit (TASK-043)

    /// A catalog that backs one screen. Built only when that screen asks,
    /// off the main actor, and rebuilt when the tree or size basis changes.
    /// Measured before this (TASK-042): building all five eagerly held first
    /// paint for ~7.7 s on a home scan.
    enum Catalog: Hashable, CaseIterable, Sendable {
        case forgotten, reviewables, developer, oldDownloads, largeMedia, aiApps
    }

    /// Catalogs whose cache matches the current tree and basis. Distinguishes
    /// "not built yet" from "built and genuinely empty" — the old `isEmpty`
    /// check rebuilt an empty catalog on every visit.
    @Published private(set) var readyCatalogs: Set<Catalog> = []
    /// Bumped whenever cached catalogs go stale; screens key their build
    /// request on it so an open screen refreshes by itself.
    @Published private(set) var catalogGeneration = 0
    private var catalogBuilds: [Catalog: Task<Void, Never>] = [:]

    func isCatalogReady(_ catalog: Catalog) -> Bool { readyCatalogs.contains(catalog) }

    /// Drop every per-screen catalog: new tree, or new size basis.
    func invalidateCatalogs() {
        catalogBuilds.values.forEach { $0.cancel() }
        catalogBuilds = [:]
        readyCatalogs = []
        cachedForgotten = []
        cachedForgottenSummary = .empty
        cachedReviewables = []
        cachedReviewableSummary = .empty
        cachedDeveloper = .empty
        cachedOldDownloads = .empty
        cachedLargeMedia = .empty
        cachedAIApps = []
        catalogGeneration += 1
    }

    private enum BuiltCatalog: Sendable {
        case forgotten([ForgottenCandidate])
        case reviewables([ReviewableTarget], ReviewableSummary)
        case developer(DeveloperCatalogResult)
        case oldDownloads(OldDownloadsCatalogResult)
        case largeMedia(MediaCatalogResult)
        case aiApps([AIAppStorage])
    }

    /// Builds `catalog` if it is not ready, or waits for the build already in
    /// flight. Safe to call from every `.task` that shows the screen.
    func ensureCatalog(_ catalog: Catalog) async {
        if readyCatalogs.contains(catalog) { return }
        if let running = catalogBuilds[catalog] {
            await running.value
            return
        }
        guard let tree, let rootURL, selectedTotals.count == tree.count else { return }
        let generation = catalogGeneration
        let totals = selectedTotals
        let quickWins = cachedQuickWins
        let build = Task { [weak self] in
            let built = await Task.detached(priority: .userInitiated) {
                Self.build(catalog, tree: tree, root: rootURL, totals: totals, quickWins: quickWins)
            }.value
            guard let self, !Task.isCancelled, self.catalogGeneration == generation else { return }
            self.apply(built)
            self.readyCatalogs.insert(catalog)
            self.catalogBuilds[catalog] = nil
        }
        catalogBuilds[catalog] = build
        await build.value
    }

    /// Force a rebuild of one catalog (a screen's own "Rescan" button).
    func rebuildCatalog(_ catalog: Catalog) async {
        catalogBuilds[catalog]?.cancel()
        catalogBuilds[catalog] = nil
        readyCatalogs.remove(catalog)
        await ensureCatalog(catalog)
    }

    nonisolated private static func build(
        _ catalog: Catalog, tree: FileTree, root: URL, totals: [Int64], quickWins: [QuickWins.Hit]
    ) -> BuiltCatalog {
        switch catalog {
        case .forgotten:
            return .forgotten(ForgottenFiles.candidates(tree: tree, root: root, totals: totals, limit: 400))
        case .reviewables:
            let built = ReviewableCatalog.build(tree: tree, root: root, totals: totals, quickWins: quickWins)
            return .reviewables(built.targets, built.summary)
        case .developer:
            return .developer(DeveloperCatalog.build(tree: tree, root: root, totals: totals))
        case .oldDownloads:
            return .oldDownloads(OldDownloadsCatalog.build(tree: tree, root: root, totals: totals))
        case .largeMedia:
            return .largeMedia(MediaCatalog.build(tree: tree, root: root, totals: totals))
        case .aiApps:
            return .aiApps(AIAppCatalog.build(tree: tree, root: root, totals: totals))
        }
    }

    private func apply(_ built: BuiltCatalog) {
        switch built {
        case .forgotten(let candidates):
            cachedForgotten = candidates
            cachedForgottenSummary = ForgottenFiles.summary(from: candidates)
        case .reviewables(let targets, let summary):
            cachedReviewables = targets
            cachedReviewableSummary = summary
        case .developer(let result):
            cachedDeveloper = result
        case .oldDownloads(let result):
            cachedOldDownloads = result
        case .largeMedia(let result):
            cachedLargeMedia = result
        case .aiApps(let apps):
            cachedAIApps = apps
        }
    }

    /// Kept for callers and tests. With no tree it clears only this screen's
    /// cache — the TASK-041 bug was clearing Old Downloads here too.
    func refreshDeveloperCache() {
        guard let tree, selectedTotals.count == tree.count else {
            cachedDeveloper = .empty
            readyCatalogs.remove(.developer)
            return
        }
        Task { await rebuildCatalog(.developer) }
    }

    func refreshQueue() async {
        stagedItems = await cleanupQueue.allItems()
        reclaimEstimate = await cleanupQueue.reclaimEstimate()
        reclaimableBytes = reclaimEstimate.bytes
        if reclaimEstimate.isCalculating { watchMeasurements() }
    }

    private var measurementWatch: Task<Void, Never>?

    /// Staged folders are measured in the background; refresh once they are,
    /// so the figure — and the Move to Trash button — update by themselves.
    private func watchMeasurements() {
        guard measurementWatch == nil else { return }
        measurementWatch = Task { [weak self] in
            guard let self else { return }
            await self.cleanupQueue.waitForMeasurements()
            self.measurementWatch = nil
            await self.refreshQueue()
        }
    }

    func stageForCleanup(_ requests: [CleanupStageRequest]) async -> CleanupStageSummary {
        guard !isStagingCleanup, commitProgress == nil else { return CleanupStageSummary(wasBusy: true) }
        isStagingCleanup = true
        defer { isStagingCleanup = false }
        var summary = CleanupStageSummary()
        for request in requests {
            let url = request.url.standardizedFileURL
            if isStaged(url) {
                summary.alreadyPresent += 1
                continue
            }
            let added = await cleanupQueue.stage(
                url,
                size: request.size,
                reason: request.reason,
                sharesStorageGroup: request.sharesStorageGroup,
                groupCopyCount: request.groupCopyCount
            )
            if added {
                summary.added += 1
                summary.addedURLs.append(url)
            } else {
                summary.rejected += 1
                summary.rejectedURLs.append(url)
            }
        }
        await refreshQueue()
        return summary
    }

    /// The basket as the user sees it: a Claude session is one entry.
    var basket: [CleanupQueue.Entry] { CleanupQueue.entries(stagedItems) }

    /// Adds one Claude session, all its parts as one entry. Nothing is ever
    /// added without the user pressing the button for that session.
    func stageSession(_ session: AISession) async {
        let id = session.id
        guard commitProgress == nil, let tree, let rootURL else { return }
        let totals = selectedTotals
        // Files are looked up on disk now; sizes come from the scan and are
        // measured again in the basket.
        let sizes = Dictionary(session.parts.flatMap(\.nodes).map { (tree.path(of: $0, root: rootURL).path, totals[Int($0)]) }, uniquingKeysWith: max)
        let paths = await Task.detached(priority: .userInitiated) {
            ClaudeSessions.files(of: id).map { path in
                (url: URL(fileURLWithPath: path),
                 size: sizes.filter { $0.key == path || $0.key.hasPrefix(path + "/") }.reduce(Int64(0)) { $0 + $1.value })
            }
        }.value
        let group = CleanupQueue.Group(
            title: session.title, name: "Claude session \(id.prefix(8))",
            note: "You can’t reopen this session once the Trash is emptied. The Claude app may still list it.")
        let refused = await cleanupQueue.stageGroup(group, paths: paths, reason: "Claude sessions")
        await refreshQueue()
        showToast(refused ?? "Added the session to the basket — ⇧⌘⌫ to review")
    }

    /// Claude sessions open right now, refreshed while the AI apps tab shows.
    @Published private(set) var liveClaudeSessions = ClaudeSessions.Live()

    func refreshLiveSessions() async {
        let live = await Task.detached(priority: .utility) { ClaudeSessions.live() }.value
        if live != liveClaudeSessions { liveClaudeSessions = live }
    }

    func unstageFromCleanup(_ item: CleanupQueue.StagedItem) async {
        await cleanupQueue.unstage(id: item.id)
        await refreshQueue()
    }

    /// Moves the confirmed items and nothing added since (`only`). The way
    /// back is saved after every single move, so quitting or a crash halfway
    /// leaves nothing in the Trash without a record.
    func commitCleanup(only: Set<UUID>? = nil) async {
        guard commitProgress == nil else { return }
        commitProgress = .verifying(done: 0, total: only?.count ?? stagedItems.count)
        defer { commitProgress = nil }
        let started = Date()
        let recordURL = recordsLastScan ? CleanupRecord.defaultURL() : nil
        let report = await cleanupQueue.commitReport(only: only, moved: { items in
            guard let recordURL else { return }
            do { try CleanupRecord(date: started, items: items).save(to: recordURL) } catch {
                ScanModel.appendLog("cleanup record write failed: \(error.localizedDescription)")
            }
        }) { [weak self] step in
            Task { @MainActor in if self?.commitProgress != nil { self?.commitProgress = step } }
        }
        let record = CleanupRecord(report: report, date: started)
        if !record.items.isEmpty {
            lastCleanup = record
            persistLastCleanup()
            cleanupHistory.append(record)
            persistHistory()
            // Pages shouldn't keep showing what just moved.
            if let root = rootURL, !isScanning { Task { await scan(root, mode: .quick) } }
        }
        let log = CleanupPreflight.logEntries(from: report)
        lastCommitLines = log.map { entry in
            if entry.succeeded {
                return "Moved to Trash: \(entry.path) (\(ByteFormat.string(entry.bytes))) — \(entry.reason)"
            }
            return "Failed \(entry.path): \(entry.errorDescription ?? "unknown error")"
        }
        if lastCommitLines.isEmpty {
            lastCommitLines = ["Nothing moved."]
        } else if log.contains(where: \.succeeded) {
            // Trash is not deletion: nothing is freed until it is emptied.
            let amount = ByteFormat.string(report.freedWhenTrashEmptied)
            lastCommitLines.append(
                "\(report.isLowerBound ? "At least " : "")\(amount) is freed when you empty the Trash."
            )
        }
        await refreshQueue()
    }

    /// Confirms the size toggle against evicted iCloud nodes: a file's
    /// logical total is its cloud size, its allocated total is the local
    /// footprint. Paths are not logged.
    private func logNotDownloadedContrast(tree: FileTree, logical: [Int64], allocated: [Int64]) {
        var files = 0
        var directories = 0
        var cloudOnly = 0
        var partial = 0
        var emptyLogical = 0
        var cloudOnlyLogicalTotal: Int64 = 0
        var example: String?
        var partialExample: String?
        for id in 0..<tree.count {
            guard tree.flags[id] & NodeFlags.notDownloaded != 0 else { continue }
            if tree.isDirectory[id] {
                directories += 1
                continue
            }
            files += 1
            if logical[id] == 0 {
                emptyLogical += 1
                if emptyLogical == 1 {
                    log("not_downloaded_empty_logical allocated=\(allocated[id])")
                }
            } else if allocated[id] == 0 {
                cloudOnly += 1
                cloudOnlyLogicalTotal += logical[id]
                if example == nil {
                    let parent = tree.parent[id]
                    let parentLogical = parent >= 0 ? logical[Int(parent)] : -1
                    let parentAllocated = parent >= 0 ? allocated[Int(parent)] : -1
                    example = "not_downloaded_example logical=\(logical[id]) allocated=\(allocated[id]) parent_logical=\(parentLogical) parent_allocated=\(parentAllocated)"
                }
            } else {
                partial += 1
                if partialExample == nil {
                    partialExample = "not_downloaded_partial logical=\(logical[id]) allocated=\(allocated[id])"
                }
            }
        }
        log("not_downloaded_files=\(files) not_downloaded_dirs=\(directories) files_logical_positive_allocated_zero=\(cloudOnly) files_partial=\(partial) files_logical_zero=\(emptyLogical) cloud_only_logical_total=\(cloudOnlyLogicalTotal)")
        if let example { log(example) }
        if let partialExample { log(partialExample) }
    }

    private func log(_ line: String) {
        Self.appendLog(line)
    }

    nonisolated static func appendLog(_ line: String) {
        let url = URL(fileURLWithPath: "/tmp/diskmap-scan.log")
        let data = Data((line + "\n").utf8)
        if FileManager.default.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
        } else {
            try? data.write(to: url)
        }
    }
}

enum TopNavTab: String, CaseIterable, Identifiable {
    case explore = "Explore"
    case duplicates = "Duplicates"
    case applications = "Applications"
    case monitor = "Monitor"
    case snapshots = "Snapshots"
    var id: String { rawValue }
}

enum ExploreViewMode: String, CaseIterable, Identifiable {
    case treemap = "Treemap"
    case sunburst = "Sunburst"
    case flame = "Flame"
    case bubbles = "Bubbles"
    case mindMap = "Mind Map"
    case ageMap = "Age Map"
    var id: String { rawValue }

    var symbol: String {
        switch self {
        case .treemap: return "square.grid.3x3.fill"
        case .sunburst: return "sun.max"
        case .flame: return "chart.bar.xaxis"
        case .bubbles: return "circle.grid.2x2"
        case .mindMap: return "point.3.connected.trianglepath.dotted"
        case .ageMap: return "calendar"
        }
    }

    var blurb: String {
        switch self {
        case .treemap: return "Compare storage by size"
        case .sunburst: return "See nested folder hierarchy"
        case .flame: return "Find deep storage-heavy paths"
        case .bubbles: return "Large items as proportional bubbles"
        case .ageMap: return "See storage by age"
        case .mindMap: return "Explore folder relationships"
        }
    }

    /// Modes shown in the Visualize workspace picker (not File Browser / Find lists).
    static var visualizeModes: [ExploreViewMode] {
        [.treemap, .sunburst, .flame, .bubbles, .mindMap, .ageMap]
    }
}

enum ExploreColorMode: String, CaseIterable, Identifiable {
    /// Outlined map with violet stripes on what can be freed (the redesign's default).
    case freeable = "Can be freed"
    case type = "By type"
    case folder = "By folder"
    case age = "By age"
    var id: String { rawValue }
}

struct ContentView: View {
    @ObservedObject private var model = ScanModel.shared

    var body: some View {
        AppShellView(model: model)
            .modifier(DropToScan(model: model))
            .task(id: model.sizeBasis) {
                guard let tree = model.tree, let root = model.rootURL,
                      model.allocatedTotals.count == tree.count else { return }
                let allocated = model.allocatedTotals
                let logical = model.logicalTotals
                let basis = model.sizeBasis
                let quickWins = model.cachedQuickWins
                let categories = model.fileTypeCategories
                // Every per-screen catalog was built from the other basis.
                // Before TASK-043 only Forgotten and Reviewables were rebuilt
                // here, so Developer, Old Downloads and Media went stale.
                model.invalidateCatalogs()
                let worker = Task.detached(priority: .userInitiated) {
                    let totals = basis == .logical ? logical : allocated
                    let types = FileTypeCatalog.totals(in: tree, sizes: totals, categories: categories)
                    let analysis = AnalysisSnapshot.build(tree: tree, root: root, allocated: allocated,
                        logical: logical, basis: basis, quickWins: quickWins, fileTypes: types)
                    return (analysis, types)
                }
                let result = await withTaskCancellationHandler {
                    await worker.value
                } onCancel: { worker.cancel() }
                guard !Task.isCancelled, model.rootURL == root, model.sizeBasis == basis else { return }
                model.analysis = result.0
                // Demo renders (scripts/make-demo-fixture.sh: sparse files at
                // logical size): the coverage line uses the same basis.
                if SnapshotHarness.isDeterministic, basis == .logical, let total = logical.first {
                    model.analysis.scannedOnDiskBytes = total
                }
                model.cachedFileTypes = result.1
            }
    }
}
