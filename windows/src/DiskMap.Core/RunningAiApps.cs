using System.Diagnostics;
using DiskMap.Core.Native;

namespace DiskMap.Core;

/// <summary>
/// Whether Codex or Cursor is open (issue #65; Mac: RunningAIApps.swift). Both
/// write to their folders the whole time they run: one Codex user lost hundreds
/// of chats when its folders were moved away under it. Neither says which chat
/// is open, so while the app runs nothing in its folders can be moved.
/// </summary>
internal static class RunningAiApps
{
    /// <param name="Programs">Parts of the path of its program files.</param>
    /// <param name="Names">File names of its programs, wherever they are installed.</param>
    private sealed record App(string Name, string[] Folders, string[] Programs, string[] Names);

    private static readonly App[] Apps =
    [
        // Codex also runs inside the ChatGPT app since they were merged.
        new("Codex", ["~/.codex", "%APPDATA%/Codex", "%LOCALAPPDATA%/OpenAI/Codex", "%LOCALAPPDATA%/Packages/OpenAI.Codex_*"],
            [@"\OpenAI.Codex_", @"\OpenAI.ChatGPT"], ["codex", "chatgpt"]),
        new("Cursor", ["~/.cursor", "%APPDATA%/Cursor", "%LOCALAPPDATA%/Cursor"], [@"\Programs\cursor\"], ["cursor", "cursor-agent"]),
    ];

    /// <summary>Why this path can't move right now; null when it belongs to neither app or the app is closed.</summary>
    internal static string? Refusal(string path, AiHome home, Func<IReadOnlyList<string>?>? running = null, string[]? real = null)
    {
        real ??= RealPath.OfItem(path);
        if (Apps.FirstOrDefault(a => a.Folders.Any(f => IsIn(real, f, home))) is not { } app) return null;
        if ((running ?? ProgramPaths)() is not { } programs) return $"freedisk.space can’t tell whether {app.Name} is open. Try again in a moment.";
        return programs.Any(p => IsProgram(p, app)) ? $"{app.Name} is open. Quit it first." : null;
    }

    private static bool IsIn(string[] real, string folder, AiHome home)
    {
        var pattern = home.Expand(folder);
        if (folder.Contains('*')) return real.Length >= pattern.Length && pattern.Zip(real).All(p => new NameGlob(p.First).Matches(p.Second));
        return RealPath.IsAtOrBelow(real, RealPath.OfFolderRecently(RealPath.Join(pattern)));
    }

    /// <summary>
    /// A Windows service that comes with Codex, starts with the PC and never ends (seen on a PC,
    /// 2026-12-20). It runs with Codex closed, so it says nothing about the app.
    /// </summary>
    private const string CodexService = "codex-windows-sandbox-service";

    private static bool IsProgram(string path, App app)
    {
        string name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Equals(CodexService, StringComparison.OrdinalIgnoreCase)) return false;
        return app.Programs.Any(p => path.Contains(p, StringComparison.OrdinalIgnoreCase)) || app.Names.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Lock Gate = new();
    private static (long Read, IReadOnlyList<string>? Programs) _latest = (long.MinValue / 2, null);

    /// <summary>
    /// The program file of every process, or its bare name when Windows won't
    /// give the path; null when the list can't be read. Read at most once a
    /// second: a big cleanup asks before every move.
    /// </summary>
    internal static IReadOnlyList<string>? ProgramPaths()
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (now - _latest.Read < 1_000 && _latest.Programs is not null) return _latest.Programs;
            IReadOnlyList<string>? programs = null;
            try
            {
                var found = new List<string>();
                foreach (var process in Process.GetProcesses())
                    using (process)
                    {
                        string? path = null;
                        try { path = OperatingSystem.IsWindows() ? Win32.ProgramPath(process.Id) : process.MainModule?.FileName; }
                        catch { /* its name will do */ }
                        try { found.Add(path ?? process.ProcessName); }
                        catch { /* it just ended */ }
                    }
                if (found.Count > 0) programs = found;
            }
            catch { /* can't tell */ }
            _latest = (now, programs);
            return programs;
        }
    }
}
