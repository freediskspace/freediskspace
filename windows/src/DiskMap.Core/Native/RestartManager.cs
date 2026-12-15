using System.Runtime.InteropServices;
using System.Text;

namespace DiskMap.Core.Native;

/// <summary>
/// Which running apps hold a file or folder open — the Restart Manager
/// query Explorer uses for its "file in use by …" box. Read-only: it asks,
/// it never closes or restarts anything.
/// </summary>
internal static class RestartManager
{
    // shortcut: only the first 4096 files of a folder are asked about; a lock deeper in a huge folder goes unnamed.
    private const int MaxFiles = 4096;

    /// <summary>App names holding <paramref name="path"/> (or any file under it) open; empty when none or unknown.</summary>
    public static IReadOnlyList<string> AppsUsing(string path)
    {
        try
        {
            string[] files = Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", new EnumerationOptions
                    { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Take(MaxFiles).ToArray()
                : [path];
            if (files.Length == 0) return [];
            if (RmStartSession(out uint session, 0, new StringBuilder(33)) != 0) return [];
            try
            {
                if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0) return [];
                uint needed, count = 0;
                int rc = RmGetList(session, out needed, ref count, null, out _);
                if (rc != ERROR_MORE_DATA || needed == 0) return [];
                var info = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(session, out _, ref count, info, out _) != 0) return [];
                return info.Take((int)count).Select(p => p.strAppName).Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            finally { RmEndSession(session); }
        }
        catch { return []; }
    }

    /// <summary>
    /// Running apps whose process name is a folder on <paramref name="path"/>
    /// (…\Spotify\Data → Spotify) — for locks Restart Manager can't attribute,
    /// such as a mapped file.
    /// </summary>
    public static IReadOnlyList<string> RunningAppsAlong(string path)
    {
        var segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
            using (p)
                if (segments.Contains(p.ProcessName) && !found.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                    found.Add(p.ProcessName);
        return found;
    }

    private const int ERROR_MORE_DATA = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);
}
