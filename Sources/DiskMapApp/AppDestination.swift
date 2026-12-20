import Foundation

enum AppDestination: Hashable, Identifiable {
    case overview
    case find
    case biggestFiles
    case biggestFolders
    case forgottenFiles
    case duplicates
    case cleanSafe
    case cleanCaches
    case cleanDownloads
    case cleanMedia
    case fileBrowser
    case visualize
    case developerStorage
    /// What Claude, Codex and Cursor keep, chat by chat.
    case aiApps
    /// PR #16's ecosystem-grouped Quick Wins page, kept beside Developer Storage.
    case applications
    case snapshots
    /// Every past cleanup, with Put Back (redesign).
    case history

    var id: String { label }

    /// Destinations that need a completed scan before they show useful content.
    var requiresScan: Bool {
        self != .overview
    }

    var label: String {
        switch self {
        case .overview: return "Overview"
        case .find: return "Find"
        case .biggestFiles: return "Biggest Files"
        case .biggestFolders: return "Biggest Folders"
        case .forgottenFiles: return "Forgotten Files"
        case .duplicates: return "Duplicates"
        case .cleanSafe: return "Safe to Review"
        case .cleanCaches: return "Caches"
        case .cleanDownloads: return "Old Downloads"
        case .cleanMedia: return "Large Media"
        case .fileBrowser: return "File Browser"
        case .visualize: return "Visualize"
        case .developerStorage: return "Developer Storage"
        case .aiApps: return "AI apps"
        case .applications: return "Applications"
        case .snapshots: return "Snapshots"
        case .history: return "History & Put Back"
        }
    }

    var symbol: String {
        switch self {
        case .overview: return "square.grid.2x2"
        case .find: return "magnifyingglass"
        case .biggestFiles: return "doc.fill"
        case .biggestFolders: return "folder.fill"
        case .forgottenFiles: return "clock.arrow.circlepath"
        case .duplicates: return "doc.on.doc"
        case .cleanSafe: return "leaf"
        case .cleanCaches: return "internaldrive"
        case .cleanDownloads: return "arrow.down.circle"
        case .cleanMedia: return "film"
        case .fileBrowser: return "list.bullet.rectangle"
        case .visualize: return "square.grid.3x3"
        case .developerStorage: return "chevron.left.forwardslash.chevron.right"
        case .aiApps: return "bubble.left.and.bubble.right"
        case .applications: return "app"
        case .snapshots: return "camera"
        case .history: return "arrow.uturn.backward.circle"
        }
    }
}

extension AppDestination {
    /// The redesign's sidebar: seven pages, then More. Pages that moved inside
    /// these (Find, Biggest Files, Caches…) stay reachable from ⌘K and links.
    static let primaryNav: [AppDestination] = [.overview, .cleanSafe, .visualize, .developerStorage, .aiApps, .duplicates, .snapshots]
    static let moreNav: [AppDestination] = [.applications, .history]

    /// The sidebar's name for a page.
    var navTitle: String {
        switch self {
        case .cleanSafe: return "Clean up"
        case .visualize: return "Explore"
        case .developerStorage: return "Developer"
        case .snapshots: return "What changed"
        default: return label
        }
    }

    /// The sidebar's line icon.
    var navSymbol: String {
        switch self {
        case .overview: return "house"
        case .cleanSafe: return "trash"
        case .visualize: return "square.split.2x2"
        case .developerStorage: return "chevron.left.forwardslash.chevron.right"
        case .duplicates: return "square.on.square"
        case .snapshots: return "chart.line.uptrend.xyaxis"
        case .applications: return "square.grid.2x2"
        case .history: return "clock.arrow.circlepath"
        default: return symbol
        }
    }

    /// The sidebar row that should look selected for this page (pages folded
    /// into Clean up and Explore light up their parent).
    var navParent: AppDestination {
        switch self {
        case .cleanCaches, .cleanDownloads, .cleanMedia: return .cleanSafe
        case .find, .biggestFiles, .biggestFolders, .fileBrowser, .forgottenFiles: return .visualize
        default: return self
        }
    }
}

enum AppNavSection: String, CaseIterable, Identifiable {
    case main = "Main"
    case find = "Find"
    case clean = "Clean"
    case explore = "Explore"
    var id: String { rawValue }

    var items: [AppDestination] {
        switch self {
        case .main: return [.overview]
        case .find: return [.find, .biggestFiles, .biggestFolders, .forgottenFiles, .duplicates]
        case .clean: return [.cleanSafe, .cleanCaches, .cleanDownloads, .cleanMedia]
        case .explore: return [.fileBrowser, .visualize, .developerStorage, .aiApps, .applications, .snapshots]
        }
    }
}
