using System.Runtime.InteropServices;
using System.Text;

namespace DiskMap.Core;

/// <summary>
/// Reads another app's SQLite database without changing anything (issue #63;
/// Mac: ReadOnlyDatabase.swift). The only file that uses SQLite, and only the
/// winsqlite3.dll that ships with Windows 10 and 11: no package, so nothing new
/// to trust or update. Opened read-only, every statement must be one SQLite
/// itself calls read-only, nothing is copied, and no -wal or -shm file is
/// created beside it. Busy, locked, damaged or an unexpected layout all mean
/// "unknown": the caller shows the file's size.
/// </summary>
internal sealed class ReadOnlyDatabase : IDisposable
{
    private const string Library = "winsqlite3";
    private const int Ok = 0, Row = 100, Done = 101;
    private const int ReadOnly = 0x1, Uri = 0x40, NoMutex = 0x8000;

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close(IntPtr db);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_stmt_readonly(IntPtr statement);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] text, int bytes, IntPtr destructor);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr statement);

    private IntPtr _handle;

    private ReadOnlyDatabase(IntPtr handle) => _handle = handle;

    public static ReadOnlyDatabase? Open(string path)
    {
        try
        {
            static bool IsThere(string p) => new FileInfo(p) is { Exists: true, Length: > 0 };
            if (!IsThere(path)) return null;
            // With recent changes in a -wal file SQLite also needs the -shm index
            // and would create a missing one, so that case is left alone. With no
            // -wal there is nothing newer than the file: read it as it stands.
            bool hasLog = IsThere(path + "-wal");
            if (hasLog && !IsThere(path + "-shm")) return null;
            string address = FileAddress(path) + (hasLog ? "?mode=ro" : "?immutable=1");
            int result = sqlite3_open_v2(Utf8(address), out var handle, ReadOnly | Uri | NoMutex, IntPtr.Zero);
            if (result != Ok)
            {
                if (handle != IntPtr.Zero) sqlite3_close(handle);
                return null;
            }
            sqlite3_busy_timeout(handle, 250);
            return new ReadOnlyDatabase(handle);
        }
        catch { return null; }   // no such library, or the file went away
    }

    /// <summary>"C:\Users\a b\x.db" → "file:///C:/Users/a%20b/x.db", as SQLite wants it.</summary>
    internal static string FileAddress(string path)
    {
        string slashes = path.Replace('\\', '/');
        string escaped = string.Join('/', slashes.Split('/').Select((part, i) => i == 0 && part is [_, ':'] ? part : System.Uri.EscapeDataString(part)));
        return "file://" + (escaped.StartsWith('/') ? "" : "/") + escaped;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) sqlite3_close(_handle);
        _handle = IntPtr.Zero;
    }

    /// <summary>True when the table has every one of these columns.</summary>
    public bool Has(string[] columns, string table) =>
        Rows("SELECT name FROM pragma_table_info(?1)", table) is { } rows
        && columns.All(c => rows.Any(r => r[0] == c));

    /// <summary>Every row as text; null when the query couldn't be run to its end.</summary>
    public List<string?[]>? Rows(string query, params string[] arguments)
    {
        if (_handle == IntPtr.Zero || sqlite3_prepare_v2(_handle, Utf8(query), -1, out var statement, IntPtr.Zero) != Ok || statement == IntPtr.Zero)
            return null;
        try
        {
            if (sqlite3_stmt_readonly(statement) == 0) return null;
            for (int i = 0; i < arguments.Length; i++)
                if (sqlite3_bind_text(statement, i + 1, Utf8(arguments[i]), -1, new IntPtr(-1)) != Ok) return null;   // SQLITE_TRANSIENT
            var rows = new List<string?[]>();
            while (true)
            {
                switch (sqlite3_step(statement))
                {
                    case Row:
                        var row = new string?[sqlite3_column_count(statement)];
                        for (int c = 0; c < row.Length; c++) row[c] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, c));
                        rows.Add(row);
                        break;
                    case Done: return rows;
                    default: return null;
                }
            }
        }
        finally { sqlite3_finalize(statement); }
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");
}
