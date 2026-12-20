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
    /// <summary>The least a block may be, so its name can be read and it can be clicked.</summary>
    internal const double MinGroupWidth = 120, MinGroupHeight = 64, MinTileWidth = 66, MinTileHeight = 34;
    private const double GroupGap = 10, TileGap = 3, HeaderHeight = 20;

    private readonly record struct Project(string Id, long Bytes, List<AiChat> Chats);

    /// <param name="focus">Only this group, over the whole area. Everything when it isn't there any more.</param>
    public static List<Group> Layout(IEnumerable<AiChat> chats, double width, double height, string? focus = null)
    {
        var all = chats.Where(c => c.Session.Bytes > 0).GroupBy(c => c.GroupId)
            .Select(g => new Project(g.Key, g.Sum(c => c.Session.Bytes), g.ToList()))
            .OrderByDescending(p => p.Bytes).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        if (all.Count == 0 || !(width > 0) || !(height > 0)) return [];

        var (kept, rects) = Fit(all.Select(p => p.Bytes).ToList(), new DmRect(0, 0, width, height), GroupGap, MinGroupWidth, MinGroupHeight);
        var small = all[kept..];
        List<Project> shown = small.Count == 0 ? all
            : [.. all[..kept], new Project(SmallProjects, small.Sum(p => p.Bytes), small.SelectMany(p => p.Chats).ToList())];
        if (focus is not null)
        {
            // A project folded on the whole map is found under its own id too.
            var only = shown.Concat(all).Where(p => p.Id == focus).Take(1).ToList();
            if (only.Count > 0) (shown, rects) = (only, [new DmRect(0, 0, width, height)]);
        }
        return shown.Zip(rects, (project, rect) =>
        {
            var own = project.Chats;
            bool folded = project.Id == SmallProjects;
            double header = rect.Height >= HeaderHeight * 2 ? HeaderHeight : 0;
            return new Group(project.Id, folded ? null : own[0].ProjectName, own[0].AppName, folded ? own.Select(c => c.GroupId).Distinct().Count() : 1,
                !folded && own[0].FolderGone, project.Bytes, rect, header, Tiles(own, new DmRect(rect.X, rect.Y + header, rect.Width, rect.Height - header)));
        }).ToList();
    }

    private static List<Tile> Tiles(List<AiChat> chats, DmRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return [];
        var sorted = AiAppsSummary.BiggestFirst(chats).ToList();
        var (kept, rects) = Fit(sorted.Select(c => c.Session.Bytes).ToList(), rect, TileGap, MinTileWidth, MinTileHeight);
        return rects.Select((place, i) => new Tile(i == kept ? sorted[kept..] : [sorted[i]], i == kept, place)).ToList();
    }

    /// <summary>
    /// Places as many of <paramref name="sizes"/> (biggest first) as fit without any being smaller than
    /// the least, and the others together as one more at the end. Small ones are drawn a little bigger
    /// than they are: next to one huge chat their true share is a strip nobody can read. With no room
    /// even for two, everything is one block (Kept 0).
    /// </summary>
    private static (int Kept, List<DmRect> Rects) Fit(List<long> sizes, DmRect rect, double gap, double leastWidth, double leastHeight)
    {
        if (sizes.Count == 1) return (1, [rect]);
        double total = sizes.Sum(s => (double)s), area = rect.Width * rect.Height;
        // No point in trying more than could fit side by side.
        int kept = (int)Math.Min(sizes.Count, Math.Max(1, area / (leastWidth * leastHeight)));
        while (kept >= 1)
        {
            var wanted = sizes.Take(kept).Select(s => s / total * area).ToList();
            if (kept < sizes.Count) wanted.Add(sizes.Skip(kept).Sum(s => (double)s) / total * area);
            // The small ones may grow, but not at the biggest one's cost: fold more instead.
            if (Roomy(wanted, rect, gap, leastWidth, leastHeight) is { } rects
                && (kept == 1 || sizes.Count == 2 || rects[0].Width * rects[0].Height >= wanted[0] * 0.85)) return (kept, rects);
            kept -= Math.Max(1, kept / 6);
            if (kept == sizes.Count - 1) kept--;   // one left over is never folded alone
        }
        return (0, [rect]);
    }

    /// <summary>The layout with every block at least the least size, growing the small ones; null when there's no room.</summary>
    private static List<DmRect>? Roomy(List<double> wanted, DmRect rect, double gap, double leastWidth, double leastHeight)
    {
        var full = new DmRect(rect.X, rect.Y, rect.Width + gap, rect.Height + gap);
        double floor = (leastWidth + gap) * (leastHeight + gap);
        if (floor * wanted.Count > full.Width * full.Height) return null;   // more than there is room for
        var areas = wanted.Select(a => Math.Max(a, floor)).ToArray();
        for (int round = 0; round < 40; round++)
        {
            var rects = new DmRect[areas.Length];
            foreach (var place in SquarifiedTreemap.Layout(areas.Select((a, i) => (i, (long)(a * 1_000))).ToList(), full))
                rects[place.Id] = new DmRect(place.Rect.X, place.Rect.Y, Math.Max(0, place.Rect.Width - gap), Math.Max(0, place.Rect.Height - gap));
            bool fits = true;
            for (int i = 0; i < rects.Length; i++)
            {
                double shortBy = Math.Max((leastWidth + gap) / Math.Max(1, rects[i].Width + gap), (leastHeight + gap) / Math.Max(1, rects[i].Height + gap));
                if (shortBy > 1.0001) { areas[i] *= Math.Min(shortBy, 3) * 1.02; fits = false; }
            }
            if (fits) return [.. rects];
        }
        return wanted.Count <= 3 ? Strip(wanted, rect, gap, leastWidth, leastHeight) : null;
    }

    /// <summary>Two or three in one row or column, for a block that is too narrow for them the usual way.</summary>
    private static List<DmRect>? Strip(List<double> wanted, DmRect rect, double gap, double leastWidth, double leastHeight)
    {
        int count = wanted.Count;
        double total = wanted.Sum();
        foreach (bool stacked in new[] { rect.Height > rect.Width, rect.Height <= rect.Width })
        {
            double length = (stacked ? rect.Height : rect.Width) - gap * (count - 1), shortest = stacked ? leastHeight : leastWidth;
            double spare = length - shortest * count;
            if (spare < 0 || (stacked ? rect.Width < leastWidth : rect.Height < leastHeight)) continue;
            double at = stacked ? rect.Y : rect.X;
            var rects = new List<DmRect>(count);
            foreach (double area in wanted)
            {
                double own = shortest + spare * (area / total);
                rects.Add(stacked ? new DmRect(rect.X, at, rect.Width, own) : new DmRect(at, rect.Y, own, rect.Height));
                at += own + gap;
            }
            return rects;
        }
        return null;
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
