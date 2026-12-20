namespace DiskMap.Core.Tests;

/// <summary>The AI apps page's summary, buttons and map (Mac: AIAppsMapTests.swift). All data here is made up.</summary>
public class AiAppsMapTests
{
    private static readonly DateTime Now = DateTime.UnixEpoch.AddDays(1_000);

    private static AiPart Part(string name, long bytes, CleanupAdvice advice) => new(name, bytes, advice, "x.", [1]);

    private static AiSession Session(string id, long bytes, double? age = 1) =>
        new(id, id, age is { } days ? Now.AddDays(-days) : null, 0, [Part("Chat", bytes, CleanupAdvice.Warn)]);

    private static AiAppStorage App(string id, string name, AiProject[] projects, params AiPart[] shared) => new(id, name, projects, shared, [], false, true);

    private static AiProject Project(string name, AiSession[] sessions, AiProjectPlace place = AiProjectPlace.Folder, params AiPart[] parts) =>
        new(@"C:\Users\me\" + name, place, sessions, parts);

    private static List<AiAppStorage> Apps() =>
    [
        App("claude", "Claude",
            [Project("garden", [Session("a", 900), Session("b", 100, 40)], AiProjectPlace.Folder, Part("Worktrees", 70, CleanupAdvice.Warn)),
             Project("shop", [Session("c", 300, 400), Session("d", 5, null)], AiProjectPlace.Missing)],
            Part("Virtual machine", 2_000, CleanupAdvice.Review), Part("Caches", 30, CleanupAdvice.Fine)),
        App("cursor", "Cursor", [], Part("Chat database", 500, CleanupAdvice.Never), Part("Caches", 10, CleanupAdvice.Fine), Part("Web storage", 4, CleanupAdvice.Review)),
    ];

    [Fact]
    public void TheSummaryCountsEveryByteOnce()
    {
        var segments = AiAppsSummary.Segments(Apps());
        Assert.Equal(["Chats", "Claude’s virtual machine", "Cursor’s chat database", "Rebuilds by itself", "Everything else"], segments.Select(s => s.Name));
        Assert.Equal([1_305L, 2_000, 500, 40, 74], segments.Select(s => s.Bytes));
        Assert.Equal(Apps().Sum(a => a.Bytes), segments.Sum(s => s.Bytes));
        Assert.Empty(AiAppsSummary.Segments([]));
    }

    [Fact]
    public void EachButtonFindsItsChats()
    {
        var chats = AiChat.All(Apps());
        IEnumerable<string> ids(AiAppsSummary.Filter filter) => AiAppsSummary.Matches(filter, chats, Now).Select(c => c.Session.Id);
        Assert.Equal(["c", "b"], ids(AiAppsSummary.Filter.Unopened));   // a chat with no date isn't called old
        Assert.Equal(["a", "c", "b"], ids(AiAppsSummary.Filter.Biggest));
        Assert.Equal(["c", "d"], ids(AiAppsSummary.Filter.FolderGone));
        Assert.Empty(AiAppsSummary.Matches(AiAppsSummary.Filter.Biggest, chats[..3], Now));
        Assert.Equal(("claude/s/a", $"claude/p/{Apps()[0].Projects[0].Id}"), (chats[0].Id, chats[0].GroupId));   // the list's row ids
    }

    /// <summary>Like a real home: a few big projects, a hundred small ones, some with many chats.</summary>
    private static List<AiChat> Many() => AiChat.All([App("claude", "Claude", [.. Enumerable.Range(0, 100).Select(p =>
        Project("p" + p, [.. Enumerable.Range(0, p % 7 == 0 ? 40 : 2).Select(n => Session($"{p}-{n}", 4_000_000 / ((p + 1) * (n + 1))))]))])]);

    [Theory]
    [InlineData(1_000, 600)]
    [InlineData(520, 380)]
    [InlineData(300, 900)]
    [InlineData(90, 50)]
    public void EveryChatIsOnTheMapOnceAndNothingOverlaps(double width, double height)
    {
        var many = Many();
        var groups = AiAppsMap.Layout(many, width, height);
        var tiles = groups.SelectMany(g => g.Tiles).ToList();
        Assert.Equal(many.Select(c => c.Id).Order(), tiles.SelectMany(t => t.Chats).Select(c => c.Id).Order());
        static bool within(DmRect a, DmRect b) => a.MinX >= b.MinX - .01 && a.MinY >= b.MinY - .01 && a.MaxX <= b.MaxX + .01 && a.MaxY <= b.MaxY + .01;
        foreach (var group in groups)
        {
            Assert.True(within(group.Rect, new DmRect(0, 0, width, height)));
            Assert.All(group.Tiles, t => Assert.True(within(t.Rect, group.Rect)));
        }
        for (int i = 0; i < tiles.Count; i++)
            for (int j = i + 1; j < tiles.Count; j++)
            {
                var both = tiles[i].Rect.Intersection(tiles[j].Rect);
                Assert.False(both is { Width: > .01, Height: > .01 });
            }
        Assert.Equal(tiles.Count, tiles.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public void SmallOnesAreFoldedAndOpenOnTheirOwn()
    {
        var groups = AiAppsMap.Layout(Many(), 900, 560);
        Assert.True(groups.Count < 40);
        var small = groups.Single(g => g.Id == AiAppsMap.SmallProjects);
        Assert.Null(small.ProjectName);
        Assert.Equal(100, small.ProjectCount + groups.Count - 1);
        Assert.Equal("p0", groups[0].ProjectName);
        Assert.Contains(groups[0].Tiles, t => t.IsFolded);
        var alone = Assert.Single(AiAppsMap.Layout(Many(), 900, 560, groups[0].Id));
        Assert.Equal((900d, 560d), (alone.Rect.Width, alone.Rect.Height));
        Assert.True(alone.Tiles.Count > groups[0].Tiles.Count);   // more of its chats fit
        Assert.Equal(groups.Select(g => g.Id), AiAppsMap.Layout(Many(), 900, 560, "gone").Select(g => g.Id));   // never an empty map
    }

    /// <summary>One huge chat beside tiny ones, in a small window: the tiny ones were strips a few pixels wide.</summary>
    [Theory]
    [InlineData(563, 304)]
    [InlineData(760, 420)]
    [InlineData(1_100, 700)]
    public void NothingIsTooThinToRead(double width, double height)
    {
        List<AiAppStorage> apps =
        [
            App("claude", "Claude",
            [
                Project("garden", [Session("huge", 410_000_000), .. Enumerable.Range(0, 8).Select(i => Session($"g{i}", 4_096))]),
                .. Enumerable.Range(0, 19).Select(i => Project($"p{i}", [Session($"s{i}", 4_096)])),
            ]),
        ];
        var lopsided = AiChat.All(apps);
        foreach (var chats in new[] { lopsided, Many() })
        {
            string biggest = AiAppsMap.Layout(chats, width, height)[0].Id;
            foreach (string? focus in new[] { null, biggest, AiAppsMap.SmallProjects })
                foreach (var group in AiAppsMap.Layout(chats, width, height, focus))
                {
                    Assert.True(group.Rect.Width >= 119.9 && group.Rect.Height >= 63.9, group.Rect.ToString());
                    Assert.True(group.Header > 0);
                    Assert.All(group.Tiles, t => Assert.True(t.Rect.Width >= 65.9 && t.Rect.Height >= 33.9, t.Rect.ToString()));
                }
        }
        var groups = AiAppsMap.Layout(lopsided, width, height);
        Assert.Equal("claude/s/huge", groups[0].Tiles[0].Id);
        Assert.True(groups[0].Rect.Width * groups[0].Rect.Height > width * height * 0.5, "still by far the biggest");
    }

    /// <summary>Two chats in a narrow block stand above each other: "2 more" in their place says nothing.</summary>
    [Theory]
    [InlineData(370, 220, 122, 130)]
    [InlineData(640, 80, 122, 130)]
    [InlineData(370, 220, 200, 70)]
    [InlineData(640, 80, 200, 70)]
    public void TwoChatsAreBothShown(long big, long small, double width, double height)
    {
        var tiles = AiAppsMap.Layout(AiChat.All([App("codex", "Codex", [Project("robot", [Session("a", big), Session("b", small)])])]), width, height)[0].Tiles;
        Assert.Equal(["codex/s/a", "codex/s/b"], tiles.Select(t => t.Id));
        Assert.True(tiles[0].Rect.Width * tiles[0].Rect.Height > tiles[1].Rect.Width * tiles[1].Rect.Height);
        Assert.True(tiles[0].Rect.MaxX <= tiles[1].Rect.MinX || tiles[0].Rect.MaxY <= tiles[1].Rect.MinY);
    }

    [Fact]
    public void OddSizesAreSafe()
    {
        Assert.Empty(AiAppsMap.Layout([], 100, 100));
        Assert.Empty(AiAppsMap.Layout(Many(), 0, 0));
        var one = AiChat.All([App("claude", "Claude", [Project("x", [Session("a", 5), Session("empty", 0)])])]);
        Assert.Equal(["claude/s/a"], AiAppsMap.Layout(one, 400, 300).SelectMany(g => g.Tiles).Select(t => t.Id));
    }

    [Fact]
    public void ArrowKeysMoveToTheTileThatWay()
    {
        var groups = AiAppsMap.Layout(Many(), 900, 560);
        var tiles = groups.SelectMany(g => g.Tiles).ToDictionary(t => t.Id, t => t.Rect);
        foreach (var direction in Enum.GetValues<AiAppsMap.Direction>())
        {
            string at = AiAppsMap.Neighbour(null, direction, groups)!;
            int steps = 0;
            for (; steps < 200; steps++)
            {
                string next = AiAppsMap.Neighbour(at, direction, groups)!;
                if (next == at) break;
                var (a, b) = (tiles[at], tiles[next]);
                Assert.True(direction switch
                {
                    AiAppsMap.Direction.Left => b.MidX < a.MidX, AiAppsMap.Direction.Right => b.MidX > a.MidX,
                    AiAppsMap.Direction.Up => b.MidY < a.MidY, _ => b.MidY > a.MidY,
                });
                at = next;
            }
            Assert.True(steps < 200);   // it ends at the edge
        }
        Assert.Null(AiAppsMap.Neighbour(null, AiAppsMap.Direction.Left, []));
    }
}
