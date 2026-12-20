using System.Collections.Concurrent;
using DiskMap.Core.Native;

namespace DiskMap.Core;

/// <summary>
/// The folders the AI-app patterns start from: "~/", "%APPDATA%/",
/// "%LOCALAPPDATA%/" and "%TEMP%/". Tests use a made-up profile.
/// </summary>
public sealed record AiHome(string Home, string Roaming, string Local, string Temp)
{
    public static AiHome Current => UserFolders.Override is { } fake ? At(fake) : Real;

    /// <summary>The signed-in user's own folders, whatever DISKMAP_HOME says.</summary>
    private static readonly AiHome Real = new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.TrimEndingDirectorySeparator(Path.GetTempPath()));

    /// <summary>Every profile the never-stage list covers: the real one always, and a stand-in beside it.</summary>
    internal static IReadOnlyList<AiHome> Protected => UserFolders.Override is { } fake ? [Real, At(fake)] : [Real];

    /// <summary>A profile with the usual layout below <paramref name="home"/>.</summary>
    public static AiHome At(string home) => new(home,
        Path.Combine(home, "AppData", "Roaming"), Path.Combine(home, "AppData", "Local"), Path.Combine(home, "AppData", "Local", "Temp"));

    /// <summary>A pattern's segments from the drive, as written. Unknown starts are taken literally.</summary>
    public string[] Expand(string pattern)
    {
        foreach (var (prefix, folder) in new[] { ("~/", Home), ("%APPDATA%/", Roaming), ("%LOCALAPPDATA%/", Local), ("%TEMP%/", Temp) })
            if (pattern.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return [.. RealPath.Segments(folder), .. RealPath.Segments(pattern[prefix.Length..])];
        return RealPath.Segments(pattern);
    }

    public string PathOf(string pattern) => RealPath.Join(Expand(pattern));
}

/// <summary>One name of a pattern: "*" matches any run of characters. Case never matters.</summary>
internal readonly struct NameGlob
{
    private readonly string[] _parts;
    public bool IsPlain => _parts.Length == 1;

    public NameGlob(string pattern) => _parts = pattern.Split('*');

    public bool Matches(string name)
    {
        const StringComparison any = StringComparison.OrdinalIgnoreCase;
        if (IsPlain) return name.Equals(_parts[0], any);
        string first = _parts[0], last = _parts[^1];
        if (name.Length < first.Length + last.Length || !name.StartsWith(first, any) || !name.EndsWith(last, any)) return false;
        int at = first.Length, end = name.Length - last.Length;
        for (int i = 1; i < _parts.Length - 1; i++)
        {
            int hit = name.IndexOf(_parts[i], at, end - at, any);
            if (hit < 0) return false;
            at = hit + _parts[i].Length;
        }
        return true;
    }

    public static NameGlob[] All(IEnumerable<string> segments) => segments.Select(s => new NameGlob(s)).ToArray();
}

/// <summary>Paths compared by their segments, on where they really are.</summary>
internal static class RealPath
{
    /// <summary>The names between the separators; a \\?\ prefix is dropped.</summary>
    public static string[] Segments(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = path[8..];
        else if (path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\")) path = path[4..];
        return path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
    }

    public static string Join(IEnumerable<string> segments)
    {
        string joined = string.Join(Path.DirectorySeparatorChar, segments);
        if (joined is [_, ':']) return joined + Path.DirectorySeparatorChar;
        return joined is [_, ':', ..] ? joined : Path.DirectorySeparatorChar + joined;
    }

    public static bool Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Count == b.Count && IsAtOrBelow(a, b);

    /// <summary><paramref name="path"/> is <paramref name="folder"/> or something inside it.</summary>
    public static bool IsAtOrBelow(IReadOnlyList<string> path, IReadOnlyList<string> folder)
    {
        if (path.Count < folder.Count) return false;
        for (int i = 0; i < folder.Count; i++)
            if (!path[i].Equals(folder[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// Where the item is with every junction, mount point and subst drive above
    /// it worked out; the item itself is not followed. As spelled when it can't
    /// be opened, or on a network drive (the server resolves its own links).
    /// </summary>
    public static string[] OfItem(string path) => Resolve(path, follow: false) ?? Segments(Path.GetFullPath(path));

    /// <summary>The folder itself, also when it is a link: <c>.claude</c> may live in a dotfiles folder.</summary>
    public static string[] OfFolder(string path) => Resolve(path, follow: true) ?? Segments(Path.GetFullPath(path));

    private static string[]? Resolve(string path, bool follow)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\")) return null;
        try
        {
            string full = Path.GetFullPath(path);
            if (Path.GetPathRoot(full) is not { Length: > 0 } root || new DriveInfo(root).DriveType == DriveType.Network) return null;
            return Win32.FinalPath(full, follow) is { } real ? Segments(real) : null;
        }
        catch { return null; }
    }

    private static readonly ConcurrentDictionary<string, (long Read, string[] Real)> Folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><see cref="OfFolder"/>, asked of the disk at most every few seconds: the never-stage list asks for every path.</summary>
    public static string[] OfFolderRecently(string path)
    {
        long now = Environment.TickCount64;
        if (Folders.TryGetValue(path, out var known) && now - known.Read < 3_000) return known.Real;
        var real = OfFolder(path);
        Folders[path] = (now, real);
        return real;
    }
}
