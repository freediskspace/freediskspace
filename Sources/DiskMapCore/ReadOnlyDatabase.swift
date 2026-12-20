import Foundation
import SQLite3

/// Reads another app's SQLite database without changing anything (issue #63).
///
/// Only the SQLite that ships with macOS. It is opened read-only, every
/// statement must be one SQLite itself calls read-only, and nothing is copied
/// and no `-wal` or `-shm` file is created beside it. (Reading can refresh the
/// date of an existing `-shm`, SQLite's lock page; its data never changes.) Busy, locked, damaged or
/// an unexpected layout all mean "unknown": the caller shows the file's size.
final class ReadOnlyDatabase {
    private var handle: OpaquePointer?

    init?(path: String) {
        func isThere(_ suffix: String) -> Bool {
            var info = stat()
            return lstat(path + suffix, &info) == 0 && info.st_size > 0
        }
        guard isThere("") else { return nil }
        // With recent changes in a -wal file SQLite also needs the -shm index
        // and would create a missing one, so that case is left alone. With no
        // -wal there is nothing newer than the file: read it as it stands.
        let hasLog = isThere("-wal")
        if hasLog, !isThere("-shm") { return nil }
        guard let escaped = path.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) else { return nil }
        let uri = "file:" + escaped + (hasLog ? "?mode=ro" : "?immutable=1")
        let flags = SQLITE_OPEN_READONLY | SQLITE_OPEN_URI | SQLITE_OPEN_NOMUTEX
        guard sqlite3_open_v2(uri, &handle, flags, nil) == SQLITE_OK else {
            sqlite3_close(handle)
            return nil
        }
        sqlite3_busy_timeout(handle, 250)
        // Stops a long query when the page that asked for it is gone.
        sqlite3_progress_handler(handle, 20_000, { _ in Task.isCancelled ? 1 : 0 }, nil)
    }

    deinit { sqlite3_close(handle) }

    /// True when the table has every one of these columns.
    func has(_ columns: [String], in table: String) -> Bool {
        guard let rows = rows("SELECT name FROM pragma_table_info(?1)", [table]) else { return false }
        return Set(columns).isSubset(of: Set(rows.compactMap { $0.first ?? nil }))
    }

    /// Every row as text; nil when the query couldn't be run to its end.
    func rows(_ query: String, _ arguments: [String] = []) -> [[String?]]? {
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(handle, query, -1, &statement, nil) == SQLITE_OK, let statement else { return nil }
        defer { sqlite3_finalize(statement) }
        guard sqlite3_stmt_readonly(statement) != 0 else { return nil }
        let copy = unsafeBitCast(-1, to: sqlite3_destructor_type.self)   // SQLITE_TRANSIENT
        for (index, argument) in arguments.enumerated() {
            guard sqlite3_bind_text(statement, Int32(index + 1), argument, -1, copy) == SQLITE_OK else { return nil }
        }
        var out: [[String?]] = []
        while true {
            switch sqlite3_step(statement) {
            case SQLITE_ROW:
                out.append((0..<sqlite3_column_count(statement)).map { column in
                    sqlite3_column_text(statement, column).map { String(cString: $0) }
                })
            case SQLITE_DONE: return out
            default: return nil
            }
        }
    }
}
