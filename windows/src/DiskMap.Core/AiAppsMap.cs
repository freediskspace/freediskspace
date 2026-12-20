namespace DiskMap.Core;

/// <summary>One chat on the AI apps page, with where it belongs (Mac: AIAppsMap.swift).</summary>
public sealed record AiChat(string AppId, string AppName, string ProjectId, string ProjectName,
    /// <summary>The project's folder was moved, renamed or deleted.</summary>
    bool FolderGone, string? ProjectPath, AiSession Session)
{
    /// <summary>The same id the list's row has.</summary>
    public string Id { get; } = $"{AppId}/s/{Session.Id}";
    /// <summary>The same id the list's project row has.</summary>
    public string GroupId { get; } = $"{AppId}/p/{ProjectId}";

    public static List<AiChat> All(IEnumerable<AiAppStorage> apps) =>
        [.. from app in apps
            from project in app.Projects
            from session in project.Sessions
            select new AiChat(app.Id, app.Name, project.Id, project.Name, project.Place == AiProjectPlace.Missing, project.Path, session)];
}

/// <summary>The line above the map: what the AI apps' storage is made of.</summary>
public static class AiAppsSummary
{
    public enum Kind { Chats, Part, Rebuilds, Rest }
    public sealed record Segment(Kind Kind, string Name, long Bytes);

    /// <summary>
    /// Chats, the two biggest other things by name, what rebuilds by itself, and the rest. Every
    /// byte is in exactly one of them.
    /// </summary>
    public static List<Segment> Segments(IReadOnlyList<AiAppStorage> apps)
    {
        long chats = apps.SelectMany(a => a.Projects).SelectMany(p => p.Sessions).Sum(s => s.Bytes);
        var parts = apps.SelectMany(a => a.Projects.SelectMany(p => p.Parts).Concat(a.Shared).Select(p => (App: a.Name, Part: p))).ToList();
        long rebuilds = parts.Where(p => p.Part.Advice == CleanupAdvice.Fine).Sum(p => p.Part.Bytes);
        var named = parts.Where(p => p.Part.Advice != CleanupAdvice.Fine)
            .GroupBy(p => $"{p.App}’s {char.ToLowerInvariant(p.Part.Name[0])}{p.Part.Name[1..]}")
            .Select(g => (Name: g.Key, Bytes: g.Sum(p => p.Part.Bytes)))
            .OrderByDescending(p => p.Bytes).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        List<Segment> segments = [new(Kind.Chats, "Chats", chats), .. named.Take(2).Select(n => new Segment(Kind.Part, n.Name, n.Bytes)),
            new(Kind.Rebuilds, "Rebuilds by itself", rebuilds), new(Kind.Rest, "Everything else", named.Skip(2).Sum(n => n.Bytes))];
        return segments.Where(s => s.Bytes > 0).ToList();
    }

    /// <summary>What the buttons above the map light up.</summary>
    public enum Filter { Unopened, Biggest, FolderGone }

    public static string Title(this Filter filter) => filter switch
    {
        Filter.Unopened => "Not opened in a month",
        Filter.Biggest => "Biggest",
        _ => "Project folder is gone",
    };

    /// <summary>
    /// Claude deletes chats it hasn't touched for 30 days unless told otherwise, so a longer limit
    /// would often find nothing.
    /// </summary>
    public const int UnopenedDays = 30;

    internal static IEnumerable<AiChat> BiggestFirst(IEnumerable<AiChat> chats) =>
        chats.OrderByDescending(c => c.Session.Bytes).ThenBy(c => c.Id, StringComparer.Ordinal);

    /// <summary>
    /// The chats a button stands for, biggest first. "Biggest" is three, and nothing when there are
    /// too few for that to say anything.
    /// </summary>
    public static List<AiChat> Matches(Filter filter, IReadOnlyCollection<AiChat> chats, DateTime? now = null)
    {
        var sorted = BiggestFirst(chats);
        switch (filter)
        {
            case Filter.Unopened:
                var limit = (now ?? DateTime.UtcNow).AddDays(-UnopenedDays);
                return sorted.Where(c => c.Session.LastUsedUtc < limit).ToList();   // no date: not called old
            case Filter.Biggest: return chats.Count > 3 ? sorted.Take(3).ToList() : [];
            default: return sorted.Where(c => c.FolderGone).ToList();
        }
    }
}

/// <summary>
/// The map of every chat: a block per chat, sized by what it takes, inside a block per project. Real
/// homes have a hundred projects and hundreds of chats, so what would be too small to read or click
/// is folded together.
/// </summary>
public static class AiAppsMap
{
    /// <summary>One chat, or the small ones of its project folded together.</summary>
    public sealed record Tile(IReadOnlyList<AiChat> Chats, bool IsFolded, DmRect Rect)
    {
        public long Bytes { get; } = Chats.Sum(c => c.Session.Bytes);
        public string Id { get; } = IsFolded ? "more/" + Chats[0].Id : Chats[0].Id;
    }

    /// <param name="ProjectName">Null when small projects are folded into this group.</param>
    /// <param name="Header">Height kept free for the name at the top; 0 when the group is too low for one.</param>
    public sealed record Group(string Id, string? ProjectName, string AppName, int ProjectCount, bool FolderGone, long Bytes,
        DmRect Rect, double Header, IReadOnlyList<Tile> Tiles);

    public const string SmallProjects = "small-projects";
    private const double MinGroupWidth = 96, MinGroupHeight = 64, MinTileWidth = 66, MinTileHeight = 34;
    private const double GroupGap = 10, TileGap = 3, HeaderHeight = 20;

    /// <param name="focus">Only this group, over the whole area.</param>
    public static List<Group> Layout(IEnumerable<AiChat> chats, double width, double height, string? focus = null)
    {
        var projects = chats.Where(c => c.Session.Bytes > 0).GroupBy(c => c.GroupId)
            .Select(g => (Id: g.Key, Bytes: g.Sum(c => c.Session.Bytes), Chats: g.ToList()))
            .OrderByDescending(p => p.Bytes).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        if (projects.Count == 0 || width <= 0 || height <= 0) return [];

        // Projects too small for a block of their own share one.
        double total = projects.Sum(p => p.Bytes), area = width * height;
        const double least = MinGroupWidth * MinGroupHeight;
        int kept = projects.TakeWhile(p => p.Bytes / total * area >= least).Count();
        if (projects.Count - kept > 1)
        {
            var small = projects[kept..];
            projects = [.. projects[..kept], (SmallProjects, small.Sum(p => p.Bytes), small.SelectMany(p => p.Chats).ToList())];
        }
        if (focus is not null) projects = projects.Where(p => p.Id == focus).ToList();
        if (projects.Count == 0) return [];

        // The shared block never gets less than the smallest a block may be.
        long floor = (long)Math.Ceiling(projects.Sum(p => p.Bytes) * least / area);
        var placed = SquarifiedTreemap.Layout(projects.Select((p, i) => (i, Math.Max(p.Bytes, floor))).ToList(),
            new DmRect(0, 0, width + GroupGap, height + GroupGap));
        return placed.Select(place =>
        {
            var (id, bytes, own) = projects[place.Id];
            bool folded = id == SmallProjects;
            var rect = new DmRect(place.Rect.X, place.Rect.Y, Math.Max(0, place.Rect.Width - GroupGap), Math.Max(0, place.Rect.Height - GroupGap));
            double header = rect.Height >= HeaderHeight * 2 ? HeaderHeight : 0;
            return new Group(id, folded ? null : own[0].ProjectName, own[0].AppName, folded ? own.Select(c => c.GroupId).Distinct().Count() : 1,
                !folded && own[0].FolderGone, bytes, rect, header, Tiles(own, new DmRect(rect.X, rect.Y + header, rect.Width, rect.Height - header)));
        }).OrderByDescending(g => g.Bytes).ThenBy(g => g.Id, StringComparer.Ordinal).ToList();
    }

    private static List<Tile> Tiles(List<AiChat> chats, DmRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return [];
        var sorted = AiAppsSummary.BiggestFirst(chats).ToList();
        double total = sorted.Sum(c => c.Session.Bytes), area = rect.Width * rect.Height;
        const double least = MinTileWidth * MinTileHeight;
        int kept = sorted.TakeWhile(c => c.Session.Bytes / total * area >= least).Count();
        if (sorted.Count - kept == 1) kept++;   // one left over is shown as itself
        kept = Math.Max(1, kept);
        var rest = sorted[kept..];
        var items = sorted.Take(kept).Select((c, i) => (i, c.Session.Bytes)).ToList();
        if (rest.Count > 0) items.Add((kept, Math.Max(rest.Sum(c => c.Session.Bytes), (long)Math.Ceiling(total * least / area))));
        return SquarifiedTreemap.Layout(items, new DmRect(rect.X, rect.Y, rect.Width + TileGap, rect.Height + TileGap))
            .Select(place => new Tile(place.Id == kept ? rest : [sorted[place.Id]], place.Id == kept,
                new DmRect(place.Rect.X, place.Rect.Y, Math.Max(0, place.Rect.Width - TileGap), Math.Max(0, place.Rect.Height - TileGap))))
            .ToList();
    }

    public enum Direction { Left, Right, Up, Down }

    /// <summary>The tile an arrow key goes to: the nearest one whose middle lies that way.</summary>
    public static string? Neighbour(string? id, Direction direction, IReadOnlyList<Group> groups)
    {
        var tiles = groups.SelectMany(g => g.Tiles).ToList();
        if (tiles.Find(t => t.Id == id) is not { } at) return tiles.FirstOrDefault()?.Id;
        var from = at.Rect;
        double? distance(DmRect to)
        {
            double dx = to.MidX - from.MidX, dy = to.MidY - from.MidY;
            bool level = direction is Direction.Left or Direction.Right;
            double along = direction switch { Direction.Left => -dx, Direction.Right => dx, Direction.Up => -dy, _ => dy };
            double across = level ? Gap(from.MinY, from.MaxY, to.MinY, to.MaxY) : Gap(from.MinX, from.MaxX, to.MinX, to.MaxX);
            return along > 0.5 ? along + across * 3 : null;   // straight ahead beats a nearer one to the side
        }
        return tiles.Select(t => (t.Id, Distance: distance(t.Rect))).Where(t => t.Distance is not null).OrderBy(t => t.Distance).Select(t => t.Id).FirstOrDefault() ?? id;
    }

    /// <summary>How far two spans are apart; 0 when they overlap.</summary>
    private static double Gap(double a0, double a1, double b0, double b1) => Math.Max(0, Math.Max(b0 - a1, a0 - b1));
}
