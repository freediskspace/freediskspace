using System.Globalization;

namespace DiskMap.Core;

/// <summary>
/// Codex chats that another chat still needs (issue #81; Mac: CodexSessions.swift).
///
/// A forked chat's file holds only its own new messages. Its first line names
/// the chat it came from (<c>history_base.thread_id</c>), and Codex reads everything
/// earlier from that chat's file. With that file in the Recycle Bin the fork
/// doesn't open ("missing source rollout"), nor does a fork of the fork. Codex's
/// own <c>delete</c> refuses in the same case. Tested on the Mac with CLI 0.179.0-alpha.
///
/// Only that first line says it, not Codex's databases, and Windows can't read
/// the older files Codex has compressed. One of those that could be a fork
/// counts as "can't tell", and that is a no.
/// </summary>
internal static class CodexSessions
{
    internal const string Needed = "Another Codex chat was forked from this one and can’t open without it. Remove that one first.";
    internal const string NeededInside = "Holds a Codex chat that another one was forked from. That one can’t open without it.";
    internal const string Unclear = "freedisk.space can’t tell whether another Codex chat still needs this one. Delete it in Codex instead.";
    internal const string UnclearInside = "freedisk.space can’t tell whether other Codex chats still need the ones in here. Delete them in Codex instead.";

    private static readonly string[] Places = ["~/.codex/sessions", "~/.codex/archived_sessions"];

    private static List<string[]> Roots(AiHome home) => Places.Select(p => RealPath.OfFolderRecently(home.PathOf(p))).ToList();

    private static bool Touches(string[] target, List<string[]> roots) =>
        roots.Any(r => RealPath.IsAtOrBelow(target, r) || RealPath.IsAtOrBelow(r, target));

    /// <summary>A Codex chat, or a folder holding some: never deleted permanently.</summary>
    internal static bool Holds(string path, AiHome home) => Touches(RealPath.OfItem(path), Roots(home));

    /// <summary>
    /// Why this path can't move because of a chat that stays behind; null for
    /// everything that isn't a Codex chat or a folder holding some.
    /// </summary>
    internal static string? Refusal(string path, AiHome home, string[]? real = null)
    {
        var target = real ?? RealPath.OfItem(path);
        var roots = Roots(home);
        if (!Touches(target, roots)) return null;

        var leaving = new HashSet<string>();
        var staying = new List<(string Path, string? Id)>();
        bool complete = true;
        foreach (var root in roots)
        {
            if (Files(RealPath.Join(root)) is not { } files) { complete = false; continue; }
            foreach (var file in files)
                if (!RealPath.IsAtOrBelow(RealPath.Segments(file.Path), target)) staying.Add(file);
                else if (file.Id is { } id) leaving.Add(id);
        }
        if (leaving.Count == 0) return null;
        bool one = leaving.Count == 1;
        // The oldest one leaving: a fork is always newer than its parent.
        DateTimeOffset? oldest = leaving.Any(id => Started(id) is null) ? null : leaving.Min(Started);
        foreach (var file in staying)
        {
            var (kind, parent) = ParentOf(file.Path);
            if (kind == Parent.Chat && leaving.Contains(parent!)) return one ? Needed : NeededInside;
            if (kind != Parent.Unknown) continue;
            // A day to spare, in case the clock was set back in between.
            if (oldest is { } first && file.Id is { } id && Started(id) is { } start && start < first.AddDays(-1)) continue;
            complete = false;
        }
        return complete ? null : one ? Unclear : UnclearInside;
    }

    // ---- Files ----

    /// <summary><c>rollout-&lt;time&gt;-&lt;id&gt;.jsonl</c>, or <c>.jsonl.zst</c> once Codex compressed it.</summary>
    internal static string? IdInName(string name)
    {
        if (!IsChatFile(name)) return null;
        int dot = name.IndexOf(".jsonl", StringComparison.OrdinalIgnoreCase);
        if (dot < 36) return null;
        string id = name[(dot - 36)..dot].ToLowerInvariant();
        return AiPaths.IsSessionId(id) ? id : null;
    }

    private static bool IsChatFile(string name) =>
        name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) && name.Contains(".jsonl", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every chat file below <paramref name="folder"/>, links not followed; null when part of it can't be read.</summary>
    private static List<(string Path, string? Id)>? Files(string folder)
    {
        var found = new List<(string, string?)>();
        var open = new Stack<string>([folder]);
        try
        {
            if (!Directory.Exists(folder)) return found;
            while (open.TryPop(out var next))
                foreach (var entry in new DirectoryInfo(next).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                    if ((entry.Attributes & FileAttributes.Directory) == 0) { if (IsChatFile(entry.Name)) found.Add((entry.FullName, IdInName(entry.Name))); }
                    else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) open.Push(entry.FullName);
            return found;
        }
        catch { return null; }
    }

    /// <summary>
    /// When a chat was started: Codex's ids begin with the time in milliseconds
    /// (UUID version 7). Null for any other kind of id.
    /// </summary>
    internal static DateTimeOffset? Started(string id)
    {
        string digits = id.Replace("-", "");
        if (digits.Length != 32 || digits[12] != '7' || !long.TryParse(digits.AsSpan(0, 12), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long time)) return null;
        try { return DateTimeOffset.FromUnixTimeMilliseconds(time); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // ---- The first line ----

    internal enum Parent { None, Chat, Unknown }

    internal const int LongestLine = 4_000_000;

    /// <summary>Which chat's file this one builds on.</summary>
    internal static (Parent Kind, string? Id) ParentOf(string path)
    {
        if (FirstLine(path) is not { } line) return (Parent.Unknown, null);
        // An empty file is no chat, so it needs nothing.
        if (line.Length == 0) return (Parent.None, null);
        if (!TranscriptEnds.Mentions(line, "\"session_meta\""u8)) return (Parent.Unknown, null);
        if (!TranscriptEnds.Mentions(line, "\"history_base\""u8)) return (Parent.None, null);
        if (TranscriptEnds.Object(line)?.Child("payload") is not { ValueKind: System.Text.Json.JsonValueKind.Object } payload) return (Parent.Unknown, null);
        if (payload.Child("history_base") is not { } from) return (Parent.None, null);
        return from.Text("thread_id")?.ToLowerInvariant() is { } id && AiPaths.IsSessionId(id) ? (Parent.Chat, id) : (Parent.Unknown, null);
    }

    /// <summary>
    /// The whole first line (Codex puts its instructions there, 30 KB), or null
    /// when it can't be read: compressed, not downloaded, a link, or endless.
    /// </summary>
    private static byte[]? FirstLine(string path)
    {
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var file = TranscriptEnds.OpenShared(path);
            if (file is null) return null;
            using var line = new MemoryStream();
            var chunk = new byte[65_536];
            while (line.Length < LongestLine)
            {
                int got = file.Read(chunk);
                if (got == 0) return line.ToArray();
                int end = Array.IndexOf(chunk, (byte)'\n', 0, got);
                line.Write(chunk, 0, end < 0 ? got : end);
                if (end >= 0) return line.ToArray();
            }
            return null;
        }
        catch { return null; }
    }
}
