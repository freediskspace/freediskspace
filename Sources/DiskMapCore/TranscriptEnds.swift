import Foundation

/// The start and the end of a session file, never the whole of it (issue #62).
///
/// Transcripts grow to gigabytes, and a project folder and a title sit in the
/// first or last few lines. At most 128 KB of one file is read, whatever its
/// size. Links, folders, pipes and cloud files that aren't downloaded are not
/// opened (reading one would start a download).
struct TranscriptEnds {
    static let window = 65_536

    /// Complete lines from the start, and from the end when the file is
    /// longer than one window. A line cut by the window is dropped.
    var head: [Data]
    var tail: [Data]
    var size: Int64
    var modified: Date

    init?(path: String) {
        var info = stat()
        guard lstat(path, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              info.st_flags & UInt32(SF_DATALESS) == 0 else { return nil }
        // Non-blocking, and no link at the last step: the file may have been
        // swapped since the check above.
        let descriptor = open(path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard descriptor >= 0 else { return nil }
        defer { close(descriptor) }
        guard fstat(descriptor, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { return nil }
        size = Int64(info.st_size)
        modified = Date(timeIntervalSince1970: Double(info.st_mtimespec.tv_sec))
        guard size > 0 else { head = []; tail = []; return }

        let first = Self.read(descriptor, at: 0, count: Self.window)
        head = Self.lines(first, startsAtLine: true, endsAtLine: Int64(first.count) >= size)
        guard size > Int64(Self.window) else { tail = []; return }
        // The two windows never overlap, so no line is seen twice.
        let start = max(Int64(Self.window), size - Int64(Self.window))
        tail = Self.lines(Self.read(descriptor, at: start, count: Self.window), startsAtLine: false, endsAtLine: true)
    }

    private static func read(_ descriptor: Int32, at offset: Int64, count: Int) -> Data {
        var data = Data(count: count)
        let got = data.withUnsafeMutableBytes { buffer -> Int in
            guard let base = buffer.baseAddress else { return 0 }
            return pread(descriptor, base, count, off_t(offset))
        }
        return got > 0 ? data.prefix(got) : Data()
    }

    private static func lines(_ data: Data, startsAtLine: Bool, endsAtLine: Bool) -> [Data] {
        var parts = data.split(separator: 0x0A, omittingEmptySubsequences: false)
        if !startsAtLine, !parts.isEmpty { parts.removeFirst() }
        if !endsAtLine, !parts.isEmpty { parts.removeLast() }
        return parts.filter { !$0.isEmpty }
    }

    /// A line as a JSON object, or nil for anything else.
    static func object(_ line: Data) -> [String: Any]? {
        (try? JSONSerialization.jsonObject(with: line)) as? [String: Any]
    }

    /// Lines that mention `text`, so only those need parsing.
    static func mentions(_ line: Data, _ text: StaticString) -> Bool {
        line.withUnsafeBytes { buffer in
            guard let base = buffer.baseAddress else { return false }
            return memmem(base, buffer.count, text.utf8Start, text.utf8CodeUnitCount) != nil
        }
    }
}
