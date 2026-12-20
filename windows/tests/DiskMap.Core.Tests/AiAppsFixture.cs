using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DiskMap.Core;

namespace DiskMap.Core.Tests;

/// <summary>Needs the real shell, junctions or Windows paths: skipped anywhere else, and said so.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Needs Windows"; }
}

/// <summary>
/// A made-up profile with invented AI sessions (issues #95, #97). Every name, id and
/// title is fictional. Not below %TEMP%: there everything counts as a cache.
/// </summary>
internal sealed class AiFakeHome : IDisposable
{
    public const string A = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa", B = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb",
        C = "cccccccc-3333-4333-8333-cccccccccccc", Removed = "dddddddd-4444-4444-8444-dddddddddddd";

    private readonly string _base = Path.Combine(AppContext.BaseDirectory, "ai-homes", Guid.NewGuid().ToString("N")[..8]);
    public string Root => Path.Combine(_base, "me");
    public AiHome Home => AiHome.At(Root);

    public AiFakeHome() => Directory.CreateDirectory(Root);

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch { /* a leftover folder in bin */ }
    }

    public string At(string relative) => Path.Combine([Root, .. relative.Split('/')]);

    /// <summary>An hour old unless a test says otherwise.</summary>
    public string Put(string relative, string text = "x", double ageSeconds = 3_600)
    {
        string path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-ageSeconds));
        return path;
    }

    public string Lines(string relative, int pad, params string[] lines) =>
        Put(relative, string.Join("\n", lines) + "\n" + (pad > 0 ? Json(new { type = "pad", x = new string('p', pad) }) + "\n" : ""));

    public string Folder(string relative) => Directory.CreateDirectory(At(relative)).FullName;

    public bool Has(string relative) => Path.Exists(At(relative));

    public static string Json(object value) => JsonSerializer.Serialize(value);

    public static string User(string id, string cwd, string text) =>
        Json(new { type = "user", sessionId = id, cwd, message = new { role = "user", content = text } });

    /// <summary>The folder as the scanner would report it.</summary>
    public (FileTree Tree, string Root, long[] Totals) Scan(string? root = null)
    {
        root ??= Root;
        var tree = new FileTree();
        tree.AddNode(Path.GetFileName(root), -1, true, 0, 0, 0);
        var open = new Queue<(string Path, int Id)>([(root, 0)]);
        while (open.TryDequeue(out var next))
            foreach (var entry in new DirectoryInfo(next.Path).EnumerateFileSystemInfos())
            {
                bool folder = (entry.Attributes & FileAttributes.Directory) != 0;
                long size = folder ? 0 : ((FileInfo)entry).Length;
                int id = tree.AddNode(entry.Name, next.Id, folder, size, size, 0);
                if (folder) open.Enqueue((entry.FullName, id));
            }
        return (tree, root, tree.RollUpSizes());
    }

    public List<AiAppStorage> Apps(string? root = null)
    {
        var (tree, at, totals) = Scan(root);
        return AiAppCatalog.Build(tree, at, totals, Home);
    }

    public AiAppStorage App(string id) => Apps().Single(a => a.Id == id);

    /// <summary>One Claude session with every kind of part.</summary>
    public void Session(string id)
    {
        Put($".claude/projects/-p/{id}.jsonl", "chat " + id);
        Put($".claude/projects/-p/{id}/subagents/agent-1.jsonl");
        Put($".claude/projects/-p/{id}.jsonl.superseded-1");
        Put($".claude/file-history/{id}/v1");
        Put($".claude/debug/{id}.txt");
        Put($".claude/session-env/{id}/env");
    }

    /// <summary>The folder where Claude says what is open, empty: nothing is.</summary>
    public AiFakeHome NothingOpen() { Folder(".claude/sessions"); return this; }

    /// <summary>The file Claude writes for a running process.</summary>
    public void Open(string id, int? pid = null, DateTime? startedUtc = null, double ageSeconds = 0)
    {
        int process = pid ?? Environment.ProcessId;
        var started = startedUtc ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        Put($".claude/sessions/{process}.json", Json(new
        {
            pid = process, sessionId = id, procStart = started.ToString("ddd MMM d HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture),
        }), ageSeconds);
    }
}

/// <summary>Writes test databases with the same SQLite the app reads with.</summary>
internal static class TestSqlite
{
    private const string Library = "winsqlite3";
    [DllImport(Library)] private static extern int sqlite3_open(byte[] path, out IntPtr db);
    [DllImport(Library)] private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr argument, IntPtr error);
    [DllImport(Library)] private static extern int sqlite3_close(IntPtr db);

    /// <summary>Away from Windows the system's own SQLite stands in, so these tests run there too.</summary>
    [ModuleInitializer]
    internal static void Resolve()
    {
        if (OperatingSystem.IsWindows()) return;
        static IntPtr load(string name, Assembly assembly, DllImportSearchPath? path) =>
            name == Library && NativeLibrary.TryLoad(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0", out var handle) ? handle : IntPtr.Zero;
        NativeLibrary.SetDllImportResolver(typeof(CleanupQueue).Assembly, load);
        NativeLibrary.SetDllImportResolver(typeof(TestSqlite).Assembly, load);
    }

    public static IntPtr Run(string path, string sql, bool keepOpen = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.Equal(0, sqlite3_open(Encoding.UTF8.GetBytes(path + "\0"), out var db));
        Assert.Equal(0, sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
        if (!keepOpen) Close(db);
        return db;
    }

    public static void Close(IntPtr db) => sqlite3_close(db);
}
