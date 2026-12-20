namespace DiskMap.Core;

/// <summary>
/// How the AI-app part of the never-stage list is applied (Mac: NeverStage.swift).
/// The list itself lives in CleanupQueue.cs (AGENTS.md rule 3); this only matches
/// against it.
///
/// A path is refused when it <b>is</b> a listed place, is <b>inside</b> one, or
/// <b>contains</b> one (issue #50). A folder above a place is refused only while
/// something matching is really there, so an old project folder without any
/// memory notes can still be cleaned up.
/// </summary>
internal static class NeverStage
{
    /// <param name="Pattern">"~/…", "%APPDATA%/…" or "%LOCALAPPDATA%/…"; a name may hold "*".</param>
    /// <param name="Keeps">What is kept there, for "Holds … freedisk.space won't move it."</param>
    internal sealed record Place(string Pattern, string Keeps);

    private sealed record Row(string[] Pattern, NameGlob[] Globs, string Keeps);

    /// <summary>What the first listed place this path touches keeps; null when the list has nothing against it.</summary>
    internal static string? Keeps(string path, IReadOnlyList<Place> places, IReadOnlyList<AiHome> homes)
    {
        var candidate = RealPath.Segments(path);
        foreach (var home in homes)
            foreach (var row in Rows(places, home))
                if (Matches(row.Globs, candidate) && (candidate.Length >= row.Globs.Length
                        || Holds(RealPath.Join(candidate), row.Globs.AsSpan(candidate.Length), row.Pattern.AsSpan(candidate.Length))))
                    return row.Keeps;
        return null;
    }

    private static (IReadOnlyList<Place> Places, AiHome Home, long Read, Row[] Rows)[] _rows = [];

    /// <summary>
    /// The list for one profile, worked out again every few seconds: <c>~\.claude</c> may itself be a
    /// link into a dotfiles folder, and then the folder it points to is protected as well. Catalogs
    /// ask about thousands of paths, so this isn't done for each.
    /// </summary>
    private static Row[] Rows(IReadOnlyList<Place> places, AiHome home)
    {
        long now = Environment.TickCount64;
        foreach (var known in _rows)
            if (ReferenceEquals(known.Places, places) && known.Home == home && now - known.Read < 3_000) return known.Rows;
        var rows = new List<Row>();
        foreach (var place in places)
        {
            var pattern = home.Expand(place.Pattern);
            rows.Add(new Row(pattern, NameGlob.All(pattern), place.Keeps));
            // The folders before the first "*", and never the last name.
            var folder = pattern[..^1].TakeWhile(name => !name.Contains('*')).ToArray();
            if (folder.Length == 0) continue;
            var real = RealPath.OfFolderRecently(RealPath.Join(folder));
            if (RealPath.Same(real, folder)) continue;
            string[] moved = [.. real, .. pattern[folder.Length..]];
            rows.Add(new Row(moved, NameGlob.All(moved), place.Keeps));
        }
        // Replaced whole, so a reader on another thread sees the old array or the new one.
        _rows = [.. _rows.Where(r => r.Home != home || !ReferenceEquals(r.Places, places)).TakeLast(7), (places, home, now, rows.ToArray())];
        return rows.ToArray();
    }

    /// <summary>The path and the pattern agree for as long as both go on.</summary>
    private static bool Matches(NameGlob[] globs, string[] candidate)
    {
        for (int i = 0; i < Math.Min(globs.Length, candidate.Length); i++)
            if (!globs[i].Matches(candidate[i])) return false;
        return true;
    }

    /// <summary>
    /// Whether something matching the rest is inside <paramref name="folder"/> right now. When that
    /// can't be read the answer is yes: refusing is the safe mistake.
    /// </summary>
    private static bool Holds(string folder, ReadOnlySpan<NameGlob> rest, ReadOnlySpan<string> names)
    {
        if (rest.Length == 0) return true;
        try
        {
            if (rest[0].IsPlain)
            {
                string next = Path.Combine(folder, names[0]);
                try { File.GetAttributes(next); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
                return Holds(next, rest[1..], names[1..]);
            }
            if (!Directory.Exists(folder)) return false;
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                if (rest[0].Matches(Path.GetFileName(entry)) && Holds(entry, rest[1..], names[1..])) return true;
            return false;
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return Directory.Exists(folder); }   // a file on the way, not a folder
        catch { return true; }
    }
}
