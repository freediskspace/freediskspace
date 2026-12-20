using System.Diagnostics;
using System.Globalization;

namespace DiskMap.Core;

/// <summary>
/// Which Claude sessions are open right now, and which files belong to one
/// (issues #65 and #79; Mac: ClaudeSessions.swift). Moving a session while
/// Claude writes to it can lose work, so "can't tell" counts as running.
/// </summary>
public static class ClaudeSessions
{
    /// <param name="IsCertain">False when something is running that couldn't be matched to a session.</param>
    public sealed record Live(IReadOnlySet<string> Ids, bool IsCertain = true)
    {
        public static readonly Live Nothing = new(new HashSet<string>());
        public bool SameAs(Live other) => IsCertain == other.IsCertain && Ids.SetEquals(other.Ids);
    }

    /// <summary>
    /// The session a file or folder name belongs to: <c>&lt;id&gt;</c>, <c>&lt;id&gt;.jsonl</c>,
    /// <c>&lt;id&gt;.jsonl.superseded-…</c>.
    /// </summary>
    internal static string? IdInName(string name)
    {
        if (name.Length < 36) return null;
        string id = name[..36].ToLowerInvariant();
        return AiPaths.IsSessionId(id) && (name.Length == 36 || name[36] == '.') ? id : null;
    }

    // ---- What is running ----

    public static Live WhatIsOpen(AiHome? home = null)
    {
        string folder = (home ?? AiHome.Current).PathOf("~/.claude/sessions");
        var ids = new HashSet<string>();
        try
        {
            // Versions before this folder existed: no way to say which one.
            if (!Directory.Exists(folder)) return new Live(ids, !AnyClaudeProcess());
            bool certain = true;
            // The folder also holds connection keys: only the .json files are
            // opened, and only these fields are taken from them.
            foreach (string path in Directory.EnumerateFiles(folder))
            {
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var entry = SmallFile.Read(path, 1_000_000) is { } data ? TranscriptEnds.Object(data) : null;
                int pid = entry?.Child("pid") is { } number && number.ValueKind == System.Text.Json.JsonValueKind.Number && number.TryGetInt32(out int p) ? p
                    : int.TryParse(Path.GetFileNameWithoutExtension(path), out int named) ? named : 0;
                if (!IsRunning(pid, entry?.Text("procStart"), File.GetLastWriteTimeUtc(path))) continue;
                if (entry?.Text("sessionId")?.ToLowerInvariant() is { } id && AiPaths.IsSessionId(id)) ids.Add(id);
                else certain = false;
            }
            return new Live(ids, certain);
        }
        catch { return new Live(ids, false); }
    }

    /// <summary>
    /// The process exists and is the one the file was written for. Process
    /// numbers are reused, so a file left by a crash must not block its session
    /// for good. Anything unclear counts as running.
    /// </summary>
    internal static bool IsRunning(int pid, string? started, DateTime writtenUtc)
    {
        if (pid <= 0) return false;
        DateTime actual;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            actual = process.StartTime.ToUniversalTime();
        }
        catch (ArgumentException) { return false; }   // no such process
        catch (InvalidOperationException) { return false; }   // it just ended
        catch { return true; }   // Windows won't say when it started
        // Written by a process that came before this one.
        if (actual > writtenUtc.AddSeconds(5)) return false;
        var times = StartTimes(started);
        return times.Count == 0 || times.Any(t => Math.Abs((t - actual).TotalSeconds) < 5);
    }

    /// <summary>
    /// On Windows a FILETIME, "134422421070664442" (seen with 2.1.308). The Mac's form, "Sun Dec 20
    /// 07:51:25 2026" in UTC, is read as well, and as local time too in case a version writes it that way.
    /// </summary>
    private static List<DateTime> StartTimes(string? text)
    {
        if (text is null) return [];
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks))
        {
            try { return [DateTime.FromFileTimeUtc(ticks)]; }
            catch (ArgumentOutOfRangeException) { return []; }
        }
        string tidy = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!DateTime.TryParseExact(tidy, "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return [];
        return [DateTime.SpecifyKind(time, DateTimeKind.Utc), DateTime.SpecifyKind(time, DateTimeKind.Local).ToUniversalTime()];
    }

    /// <summary>Any process started from a Claude program file.</summary>
    private static bool AnyClaudeProcess() => RunningAiApps.ProgramPaths() is not { } programs
        || programs.Any(p => p.Contains(@"\claude\versions\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\claude-code\", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(p).Equals("claude", StringComparison.OrdinalIgnoreCase));

    // ---- A session's files ----

    /// <summary>Folders in <c>~\.claude</c> that hold one entry per session id.</summary>
    private static readonly string[] PerSession = ["file-history", "uploads", "tasks", "debug", "session-env"];

    /// <summary>
    /// Everything that belongs to a session, read from disk now rather than from
    /// the scan, so a part made since isn't left behind. The conversation comes
    /// first. Memory and worktrees are never part of it.
    /// </summary>
    public static List<string> FilesOf(string id, AiHome? home = null)
    {
        id = id.ToLowerInvariant();
        if (!AiPaths.IsSessionId(id)) return [];
        string root = (home ?? AiHome.Current).PathOf("~/.claude");
        var found = new List<string>();
        foreach (string project in Entries(Path.Combine(root, "projects"))) found.AddRange(Entries(project).Where(p => IdInName(Path.GetFileName(p)) == id));
        foreach (string folder in PerSession) found.AddRange(Entries(Path.Combine(root, folder)).Where(p => IdInName(Path.GetFileName(p)) == id));
        return found.OrderBy(p => IsChat(p, id) ? 0 : 1).ToList();
    }

    private static bool IsChat(string path, string id) => Path.GetFileName(path).Equals(id + ".jsonl", StringComparison.OrdinalIgnoreCase);

    private static List<string> Entries(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.OrdinalIgnoreCase).ToList() : []; }
        catch { return []; }
    }

    // ---- Refusing ----

    /// <summary>Changed this recently means something is still writing to it.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(120);

    /// <summary>The sessions at, around or inside <paramref name="real"/>; empty for everything else.</summary>
    private static HashSet<string> SessionsAt(string[] real, AiHome home)
    {
        var root = RealPath.OfFolderRecently(home.PathOf("~/.claude"));
        if (real.Length <= root.Length || !RealPath.IsAtOrBelow(real, root)) return [];
        var inside = real[root.Length..];
        bool isProject = inside[0].Equals("projects", StringComparison.OrdinalIgnoreCase);
        if (!isProject && !PerSession.Contains(inside[0], StringComparer.OrdinalIgnoreCase)) return [];
        int depth = isProject ? 2 : 1;
        if (inside.Length > depth) return IdInName(inside[depth]) is { } id ? [id] : [];
        List<string> folders = [RealPath.Join(real)];
        for (int level = inside.Length; level < depth; level++) folders = folders.SelectMany(Entries).ToList();
        return folders.SelectMany(Entries).Select(p => IdInName(Path.GetFileName(p))).OfType<string>().ToHashSet();
    }

    /// <summary>
    /// Why this path can't move because of a running session; null for everything
    /// that isn't a session's file or a folder holding some.
    /// </summary>
    internal static string? Refusal(string path, AiHome home, string[]? real = null)
    {
        var ids = SessionsAt(real ?? RealPath.OfItem(path), home);
        if (ids.Count == 0) return null;
        var live = WhatIsOpen(home);
        if (ids.Overlaps(live.Ids))
            return ids.Count > 1 ? "Holds a session that is open in Claude. Close it first." : "This session is open in Claude. Close it first.";
        if (!live.IsCertain) return "Claude is running and freedisk.space can’t tell which session is open. Quit Claude first.";
        foreach (string id in ids)
            foreach (string chat in FilesOf(id, home).TakeWhile(p => IsChat(p, id)))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(chat) < Recent)
                    return "This session changed a moment ago. Try again in a few minutes.";
        return null;
    }

    /// <summary>A Claude session's file, or a folder holding some: never deleted permanently, nothing can recreate it.</summary>
    internal static bool Holds(string path, AiHome home) => SessionsAt(RealPath.OfItem(path), home).Count > 0;
}
