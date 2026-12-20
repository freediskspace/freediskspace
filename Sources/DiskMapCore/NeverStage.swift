import Foundation

/// How the never-stage list is applied. The list itself lives in
/// `CleanupQueue.swift` (AGENTS.md rule 3); this file only matches against it.
///
/// A path is refused when it **is** a listed place, is **inside** one, or
/// **contains** one (issue #50). Both the path as given and its real path are
/// checked, so `..`, a different letter case, `/var` for `/private/var` or a
/// symlinked parent can't get round the list (issue #27).
enum NeverStage {

    struct Place: Sendable {
        /// Absolute, or `~/…` for the home folder. A segment may hold `*`.
        let pattern: String
        /// What is kept there, for "Holds <keeps>. freedisk.space won't move it."
        let keeps: String
        /// False: a folder above this place is refused only while something
        /// matching is really there, so an old project folder without any
        /// memory notes can still be cleaned up.
        let refusesParentsAlways: Bool

        init(_ pattern: String, keeps: String, refusesParentsAlways: Bool = true) {
            self.pattern = pattern
            self.keeps = keeps
            self.refusesParentsAlways = refusesParentsAlways
        }
    }

    /// Why `path` must not be moved, as a sentence for the user; nil when the
    /// list has nothing against it.
    static func refusal(for path: String, places: [Place], home: String) -> String? {
        let given = segments(of: path)
        let real = segments(of: realPath(path))
        let homeSegments = [segments(of: home), segments(of: realPath(home))]
        for candidate in real == given ? [given] : [given, real] {
            if candidate.isEmpty { return "This is the whole disk. freedisk.space won't move it." }
            if homeSegments.contains(where: { same($0, candidate) || isInside($0, candidate) }) {
                return "This holds your whole home folder. freedisk.space won't move it."
            }
            for place in places where hits(place, candidate, home: home) {
                return "Holds \(place.keeps). freedisk.space won't move it."
            }
        }
        return nil
    }

    /// For Put Back: the path is a listed place or inside one. A folder that
    /// merely contains one may come back.
    static func isInside(listedPlace path: String, places: [Place], home: String) -> Bool {
        [segments(of: path), segments(of: realPath(path))].contains { candidate in
            places.contains { place in
                candidate.count >= expand(place.pattern, home: home).count && hits(place, candidate, home: home)
            }
        }
    }

    /// Whether the part of `path` that still exists goes through a link.
    static func passesThroughLink(_ path: String) -> Bool {
        !same(segments(of: path), segments(of: realPath(path + "/x")).dropLast())
    }

    // MARK: Paths

    /// Path segments with `.` and `..` worked out and the `/var`, `/tmp` and
    /// `/etc` links spelled as the `/private` folders they point to.
    static func segments(of path: String) -> [String] {
        var out: [String] = []
        for part in path.split(separator: "/") {
            if part == "." { continue }
            if part == ".." { _ = out.popLast(); continue }
            out.append(String(part))
        }
        if let first = out.first?.lowercased(), ["var", "tmp", "etc"].contains(first) { out.insert("private", at: 0) }
        return out
    }

    /// The path with every link **above** the item resolved. The item itself
    /// stays a link if it is one: moving a link moves only the link. Parents
    /// that no longer exist are kept as written.
    static func realPath(_ path: String) -> String {
        let parts = segments(of: path)
        guard let last = parts.last else { return "/" }
        var parents = Array(parts.dropLast())
        var missing: [String] = []
        while !parents.isEmpty {
            if let resolved = resolve("/" + parents.joined(separator: "/")) {
                return "/" + (segments(of: resolved) + missing + [last]).joined(separator: "/")
            }
            missing.insert(parents.removeLast(), at: 0)
        }
        return "/" + (missing + [last]).joined(separator: "/")
    }

    private static func resolve(_ path: String) -> String? {
        guard let buffer = realpath(path, nil) else { return nil }
        defer { free(buffer) }
        return String(cString: buffer)
    }

    // MARK: Matching

    private static func hits(_ place: Place, _ candidate: [String], home: String) -> Bool {
        let pattern = expand(place.pattern, home: home)
        if matches(pattern, candidate, place) { return true }
        // ~/.claude may itself be a link into a dotfiles folder: protect the
        // folder it points to as well.
        guard let moved = withRealFolder(pattern) else { return false }
        return matches(moved, candidate, place)
    }

    private static func expand(_ pattern: String, home: String) -> [String] {
        pattern.hasPrefix("~/") ? segments(of: home) + segments(of: String(pattern.dropFirst(2))) : segments(of: pattern)
    }

    /// The pattern with its leading folders (up to the first `*`, and never
    /// the last segment) resolved, or nil when that changes nothing.
    private static func withRealFolder(_ pattern: [String]) -> [String]? {
        let plain = pattern.dropLast().prefix { !$0.contains("*") }
        guard !plain.isEmpty, let resolved = resolve("/" + plain.joined(separator: "/")) else { return nil }
        let real = segments(of: resolved)
        return same(real, plain) ? nil : real + pattern.dropFirst(plain.count)
    }

    private static func matches(_ pattern: [String], _ candidate: [String], _ place: Place) -> Bool {
        guard zip(pattern, candidate).allSatisfy({ matches(segment: $0, name: $1) }) else { return false }
        if candidate.count >= pattern.count { return true }
        return place.refusesParentsAlways || holds(candidate, rest: pattern.dropFirst(candidate.count))
    }

    private static func matches(segment: String, name: String) -> Bool {
        StorageClassifier.Glob(segment.lowercased()).matches(name.lowercased())
    }

    /// Whether something matching `rest` is inside `folder` right now. When
    /// that can't be read the answer is yes: refusing is the safe mistake.
    private static func holds(_ folder: [String], rest: ArraySlice<String>) -> Bool {
        guard let next = rest.first else { return true }
        let path = "/" + folder.joined(separator: "/")
        if !next.contains("*") {
            var info = stat()
            guard lstat(path + "/" + next, &info) == 0 else { return errno != ENOENT && errno != ENOTDIR }
            return holds(folder + [next], rest: rest.dropFirst())
        }
        guard let directory = opendir(path) else { return errno != ENOENT && errno != ENOTDIR }
        closedir(directory)
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: path) else { return true }
        return names.contains { matches(segment: next, name: $0) && holds(folder + [$0], rest: rest.dropFirst()) }
    }

    private static func same<A: Collection, B: Collection>(_ a: A, _ b: B) -> Bool where A.Element == String, B.Element == String {
        a.count == b.count && zip(a, b).allSatisfy { $0.lowercased() == $1.lowercased() }
    }

    /// `inner` is somewhere below `outer`.
    private static func isInside(_ inner: [String], _ outer: [String]) -> Bool {
        inner.count > outer.count && same(inner.prefix(outer.count), outer)
    }
}

/// Thrown for an item the never-stage list refuses at the moment of moving.
struct CleanupRefusal: LocalizedError {
    let reason: String
    var errorDescription: String? { reason }
}
