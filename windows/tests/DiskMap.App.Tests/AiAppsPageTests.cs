using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DiskMap.App.Pages;
using DiskMap.Core;

namespace DiskMap.App.Tests;

/// <summary>
/// The AI apps page (issue #96; Mac: AIAppsPageTests.swift): what is listed, in which order, and that
/// hidden titles stay hidden, in the basket too. All data here is made up.
/// </summary>
public class AiAppsPageTests
{
    private static AiPart Part(string name, long bytes, CleanupAdvice advice = CleanupAdvice.Warn) => new(name, bytes, advice, "x.", [1]);

    private static AiSession Session(string id, string? title, long bytes, double day) =>
        new(id, title, DateTime.UnixEpoch.AddDays(day), 0, [Part("Chat", bytes)]);

    private static List<AiAppStorage> Apps()
    {
        var kite = new AiProject(@"C:\Users\me\kite", AiProjectPlace.Folder,
            [Session("aaaaaaaa-1", "Longer tail", 500, 10), Session("bbbbbbbb-2", null, 900, 2)], [Part("Worktrees", 700), Part("Memory", 1, CleanupAdvice.Never)]);
        var shed = new AiProject(@"C:\Users\me\shed", AiProjectPlace.Missing, [Session("cccccccc-3", "Roof", 50, 20)], []);
        return
        [
            new("claude", "Claude", [kite, shed], [Part("Virtual machine", 1_000, CleanupAdvice.Review)], [], false, true),
            new("cursor", "Cursor", [], [Part("Chat database", 400, CleanupAdvice.Never)], [], false, false),
        ];
    }

    private const string Kite = @"claude/p/c:\users\me\kite", Shed = @"claude/p/c:\users\me\shed";

    private static List<AiAppRow> Rows(string[] open, string query = "", AiAppRow.Sort sort = AiAppRow.Sort.Size) => AiAppRow.Rows(Apps(), open.ToHashSet(), query, sort);

    [Fact]
    public void RowsOpenLevelByLevelBiggestFirst()
    {
        Assert.Equal(["claude", "cursor"], Rows([]).Select(r => r.Id));
        Assert.Equal(["claude", Kite, "claude/shared", Shed, "cursor", "cursor/shared/Chat database"], Rows(["claude", "cursor"]).Select(r => r.Id));
        var open = Rows(["claude", Kite]);
        Assert.Equal([900L, 700L, 500L, 1L], open.Where(r => r.Level == 2).Select(r => r.Bytes));   // worktrees rank among the sessions
        Assert.Equal(open.Count, open.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void SortingByDateAndName()
    {
        var byDate = Rows(["claude", Kite], sort: AiAppRow.Sort.LastUsed);
        Assert.Equal(["claude", Shed], byDate.Take(2).Select(r => r.Id));
        Assert.Contains(byDate, r => r.Id == "claude/shared");
        Assert.Equal([500L, 900L, 700L, 1L], byDate.Where(r => r.Level == 2).Select(r => r.Bytes));
    }

    [Fact]
    public void SearchFindsASessionInsideClosedGroups()
    {
        Assert.Equal(["claude", Shed, "claude/s/cccccccc-3"], Rows([], "roof").Select(r => r.Id));
        Assert.Empty(Rows([], "nothing like this"));
    }

    [Fact]
    public void HiddenTitlesShowOnlyTheSessionNumber()
    {
        var one = Session("aaaaaaaa-1", "Private words", 1, 1);
        Assert.Equal("Private words", AiAppRow.Title(one, hidden: false));
        Assert.Equal("Chat aaaaaaaa", AiAppRow.Title(one, hidden: true));
        // The basket says the same, and its records never have the title.
        CleanupQueue.StagedItem item(string path) => new() { Path = path, Size = 10, Reason = "Claude chats", Group = Group };
        var entry = CleanupQueue.Entries([item(@"C:\a\1"), item(@"C:\a\2"), new() { Path = @"C:\b.iso", Size = 1, Reason = "x" }]);
        Assert.Equal(2, entry.Count);
        Assert.Equal("Private words", BasketWindow.NameOf(entry[0], hidesTitles: false));
        Assert.Equal("Claude chat aaaaaaaa", BasketWindow.NameOf(entry[0], hidesTitles: true));
        Assert.Equal("b.iso", BasketWindow.NameOf(entry[1], hidesTitles: true));
        string words = BasketWindow.ConfirmMessage(entry.SelectMany(e => e.Items).ToList(), CleanupQueue.ReclaimEstimate.Empty);
        Assert.StartsWith("Moves 2 items to the Recycle Bin", words);
        Assert.Contains("can’t reopen", words);
        Assert.DoesNotContain("Private words", words);
        var outcome = BasketWindow.DescribeCommit(new CleanupQueue.CommitReport(
            entry[0].Items.Select(i => new CleanupQueue.CommitEntry(i, null, false, 10)).ToList(), 20, false), null, 0);
        Assert.Equal("1 item moved to the Recycle Bin", outcome.Headline);
        Assert.Equal(["Moved Claude chat aaaaaaaa"], outcome.Details);
    }

    private static readonly CleanupQueue.Group Group = new("Private words", "Claude chat aaaaaaaa", "You can’t reopen this chat.");

    [Fact]
    public void WordsForEachRow()
    {
        var rows = Rows(["claude", Kite, "cursor"]);
        Assert.Equal("3 chats in 2 projects", rows[0].Detail);
        Assert.Equal("1 chat · project folder is gone", rows.Single(r => r.Id == Shed).Detail);
        Assert.Equal("By folder", rows.Single(r => r.Id == "cursor").Detail);
        Assert.Equal("Never moved", rows.Single(r => r.Part?.Name == "Chat database").Trailing);
        Assert.Equal("Home folder", AiAppRow.ProjectName(new AiProject(@"c:\users\ME", AiProjectPlace.Folder, [], []), home: @"C:\Users\me"));
        Assert.Equal(["Today", "Yesterday", "12 d", "2 mo", "1 y", ""],
            new int?[] { 0, 1, 12, 70, 400, null }.Select(age => AiAppRow.Age(age is { } a ? DateTime.UnixEpoch.AddDays(1_000 - a) : null, today: 1_000)));
        Assert.Equal([1_400L, 700L, 1L], AiAppRow.Combined(Apps()[0].Projects[0]).Select(p => p.Bytes));
        Assert.Equal("Chats share one file", AiAppsBoard.AppNote(Apps()[1]).Title);
    }

    /// <summary>A button above the list leaves only its chats, opened, without the other parts.</summary>
    [Fact]
    public void AButtonLeavesOnlyItsChatsInTheList()
    {
        var only = new HashSet<string> { "claude/s/cccccccc-3" };
        Assert.Equal(["claude", Shed, "claude/s/cccccccc-3"], AiAppRow.Rows(Apps(), new HashSet<string>(), only: only).Select(r => r.Id));
        Assert.Empty(AiAppRow.Rows(Apps(), new HashSet<string>(), "kite", only: only));
        Assert.Empty(AiAppRow.Rows(Apps(), new HashSet<string>(), only: new HashSet<string>()));
    }

    /// <summary>The map's search finds what the list's does, and its ids are the list's.</summary>
    [Fact]
    public void TheMapSearchesLikeTheList()
    {
        var chats = AiChat.All(Apps());
        foreach (string query in new[] { "", "roof", "kite", "claude", "BBBB", @"users\me\shed", "nothing like this" })
        {
            var onMap = chats.Where(c => AiAppRow.Hit(c, query)).Select(c => c.Id).Order();
            Assert.Equal(onMap, Rows(["claude", "cursor", Kite, Shed], query).Where(r => r.Session is not null).Select(r => r.Id).Order());
        }
    }

    // ---- The real page ----

    /// <summary>
    /// Opens the real page on a made-up profile and saves pictures of it: light and dark, closed and
    /// open, a narrow window, and the basket with two sessions. Opt-in, because it needs a process of
    /// its own (one WPF application per process): FREEDISK_RENDER_DIR=&lt;folder&gt; and
    /// <c>dotnet test --filter RenderTheRealPage</c>. CI runs it and keeps the pictures.
    /// </summary>
    [Fact]
    public void RenderTheRealPage()
    {
        if (Environment.GetEnvironmentVariable("FREEDISK_RENDER_DIR") is not { Length: > 0 } output) return;
        Directory.CreateDirectory(output);
        string home = Path.Combine(output, "demo", "you");
        MakeDemo(home);
        ExceptionDispatchInfo? failure = null;
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try { Render(home, output); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            done.Set();
            // As in the app, the window thread lives as long as the process. WPF reads embedded fonts
            // through managed code, and Windows calls it once more as a thread that drew with them ends:
            // that took the whole test process down on CI, every time.
            Thread.Sleep(Timeout.Infinite);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromMinutes(3)), "the page never finished");
        failure?.Throw();
    }

    private static void Render(string home, string output)
    {
        // What Application.Run does in the app: awaits come back to this thread.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Startup first, before App.xaml names a first window: none opens, and an administrator's
        // startup drops every DISKMAP_ switch, so ours are set after it.
        Settle();
        app.Resources = new ResourceDictionary();   // startup's colours; App.xaml brings its own
        app.InitializeComponent();
        Environment.SetEnvironmentVariable("DISKMAP_HOME", home);
        Environment.SetEnvironmentVariable("DISKMAP_STATE_DIR", Path.Combine(output, "state"));
        Environment.SetEnvironmentVariable("DISKMAP_SHOT", "on");
        Environment.SetEnvironmentVariable("DISKMAP_DETERMINISTIC", "1");
        Environment.SetEnvironmentVariable("DISKMAP_SIZE_BASIS", "logical");
        // Never the real settings, history or scan cache of whoever runs this.
        Assert.StartsWith(output, UserFolders.StateDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(home, UserFolders.Home);
        var model = ScanModel.Shared;
        App.ApplyTheme(false);
        // The embedded fonts are found, with their own weights: a wrong name would silently fall back to Segoe.
        foreach (var (family, weight, wanted) in new[]
                 { (AppFonts.Text, FontWeights.Normal, "Inter"), (AppFonts.Text, FontWeights.Medium, "Inter"), (AppFonts.Display, FontWeights.SemiBold, "Inter Display"), (AppFonts.Mono, FontWeights.Medium, "Geist Mono") })
        {
            Assert.True(new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal).TryGetGlyphTypeface(out var glyphs));
            Assert.Contains(wanted, glyphs.Win32FamilyNames.Values.Concat(glyphs.FamilyNames.Values));
            Assert.Equal((weight, StyleSimulations.None), (glyphs.Weight, glyphs.StyleSimulations));
        }
        Wait(model.ScanAsync(home));
        foreach (var (name, dark, size, list) in new[]
                 { ("ai-map-light", false, "1280x800", false), ("ai-map-dark", true, "1440x900", false), ("ai-map-narrow", false, "900x640", false), ("ai-list-dark", true, "1280x800", true) })
        {
            App.ApplyTheme(dark);
            Environment.SetEnvironmentVariable("DISKMAP_SIZE", size);
            Environment.SetEnvironmentVariable("DISKMAP_AI_STATE", list ? "list" : null);
            var page = new AiAppsPage();
            var window = Show(page, size);
            _texts = () => Descendants(page).OfType<TextBlock>().Select(t => t.Text).Take(30);
            Until(() => Find(page, list ? "ai-apps-list" : "ai-apps-map") is not null, "the page");
            Settle();
            Save(page, Path.Combine(output, name + ".png"));
            Assert.NotNull(Find(page, "ai-filter-unopened"));
            Assert.NotNull(Find(page, "ai-add-session"));
            var names = Descendants(page).OfType<Button>().Select(AutomationProperties.GetName).ToList();
            Assert.Contains(names, n => n.StartsWith("Water the plants, "));
            // Windows' own control styles name Segoe: nothing on the page may fall back to it.
            Assert.DoesNotContain(Descendants(page).OfType<TextBlock>(), t => t.Text.Length > 0 && t.FontFamily.Source.StartsWith("Segoe UI"));
            if (!list) WalkTheMap(page);
            window.Dispose();
        }

        App.ApplyTheme(false);
        var claude = model.AiApps!.Single(a => a.Id == "claude");
        foreach (var session in claude.Projects.SelectMany(p => p.Sessions).OrderByDescending(s => s.Bytes).Take(2)) Wait(model.StageSessionAsync(session));
        Wait(model.Cleanup.WaitForMeasurements());
        model.RefreshStaged();
        Assert.Equal(2, model.Basket.Count);
        var basket = BasketWindow.ForShot(null!);
        basket.Left = -10_000;
        basket.ShowActivated = false;
        basket.WindowStartupLocation = WindowStartupLocation.Manual;
        basket.Show();
        Settle();
        Save((FrameworkElement)basket.Content, Path.Combine(output, "basket-light.png"));
        basket.Close();
        app.Shutdown();
    }

    /// <summary>Presses what a person would: a button, a chat, a project, back, and a block of folded chats.</summary>
    private static void WalkTheMap(AiAppsPage page)
    {
        static void press(DependencyObject? button)
        {
            Assert.NotNull(button);
            ((Button)button).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Settle();
        }
        Button? named(string start) => Descendants(page).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b).StartsWith(start));
        string panel() => string.Join(" ", Descendants(page).OfType<TextBlock>().Select(t => t.Text));

        press(named("Count the bees, "));
        Assert.Contains("Chat in Claude", panel());
        Assert.Equal("Selected", AutomationProperties.GetItemStatus(named("Count the bees, ")!));
        press(Find(page, "ai-filter-biggest"));
        Assert.Equal("On", AutomationProperties.GetItemStatus(Find(page, "ai-filter-biggest")!));
        Assert.EndsWith(", lit up", AutomationProperties.GetName(named("Water the plants, ")!));
        press(named("garden · Claude, "));
        Assert.Null(named("webapp · Claude, "));
        press(named("All projects"));
        Assert.NotNull(named("webapp · Claude, "));
        // Searching while one project is shown looks at all of them.
        press(named("garden · Claude, "));
        TextBox search() => Descendants(page).OfType<TextBox>().First(b => AutomationProperties.GetName(b) == "Find a project or title");
        search().Text = "router";
        Until(() => named("Move to the new router, ") is not null && named("All projects") is null, "the search to cover every project");
        Assert.Equal("router", search().Text);
        search().Text = "";
        Until(() => named("garden · Claude, ") is not null, "the whole map again");
        press(Find(page, "ai-filter-biggest"));   // off again: nothing is lit
        Assert.DoesNotContain("lit up", AutomationProperties.GetName(named("Water the plants, ")!));
    }

    /// <summary>The page in a bare window of its own: an ordinary one is cut to the screen, and CI's is small.</summary>
    private static System.Windows.Interop.HwndSource Show(FrameworkElement page, string size)
    {
        var parts = size.Split('x').Select(double.Parse).ToArray();
        page.Width = parts[0];
        page.Height = parts[1];
        return new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("render", (int)parts[0], (int)parts[1])
            { PositionX = -10_000, PositionY = 0, WindowStyle = unchecked((int)0x90000000) }) { RootVisual = page };   // WS_POPUP | WS_VISIBLE
    }

    private static void Save(FrameworkElement element, string path)
    {
        var picture = new RenderTargetBitmap((int)(element.ActualWidth * 2), (int)(element.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        picture.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        Thread.Sleep(10);
    }

    private static void Settle() { for (int i = 0; i < 40; i++) Pump(); }

    private static Func<IEnumerable<string>> _texts = () => [];

    private static void Until(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!done()) { Assert.True(DateTime.UtcNow < deadline, "waited too long for " + what + "; on screen: " + string.Join(" | ", _texts())); Pump(); }
    }

    private static void Wait(Task task)
    {
        Until(() => task.IsCompleted, "a task");
        task.GetAwaiter().GetResult();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static DependencyObject? Find(DependencyObject root, string automationId) =>
        Descendants(root).FirstOrDefault(d => AutomationProperties.GetAutomationId(d) == automationId);

    /// <summary>An invented person with a garden: the Mac renders use the same one.</summary>
    private static void MakeDemo(string home)
    {
        if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
        string at(string relative) => Path.Combine([home, .. relative.Split('/')]);
        void sized(string relative, double megabytes, int days, string text = "")
        {
            string path = at(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            using (var file = new FileStream(path, FileMode.Open)) file.SetLength(Math.Max(file.Length, (long)(megabytes * 1_000)));   // MB shown as KB: small on disk
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
        }
        static string json(object value) => JsonSerializer.Serialize(value) + "\n";
        string id(int n) => $"{n:x8}-1111-4111-8111-{n:x12}";
        int next = 1;
        void claude(string project, string title, double megabytes, int days, double helpers = 0)
        {
            string folder = at("Projects/" + project), session = id(next++);
            if (project != "old-shop") Directory.CreateDirectory(folder);
            string place = ".claude/projects/-Projects-" + project;
            sized($"{place}/{session}.jsonl", megabytes, days,
                json(new { type = "user", sessionId = session, cwd = folder, message = new { role = "user", content = "hi" } }) + json(new { type = "custom-title", customTitle = title, sessionId = session }));
            if (helpers > 0) sized($"{place}/{session}/subagents/agent-1.jsonl", helpers, days);
            sized($".claude/file-history/{session}/v1", megabytes / 6, days);
        }
        Directory.CreateDirectory(at(".claude/sessions"));
        claude("garden", "Water the plants", 820, 1, helpers: 410);
        claude("garden", "Prune the roses", 240, 12);
        claude("garden", "Count the bees", 96, 40);
        claude("webapp", "Fix the checkout button", 610, 3, helpers: 120);
        claude("webapp", "Move to the new router", 180, 20);
        claude("old-shop", "Print the receipts", 75, 400);
        sized(".claude/projects/-Projects-garden/memory/notes.md", 2, 5);
        sized("Projects/garden/.claude/worktrees/one/build.bin", 300, 8);
        sized(".claude/settings.json", 0.01, 5);
        sized("AppData/Roaming/Claude/vm_bundles/claudevm.bundle/rootfs.vhdx", 9_400, 6);
        sized("AppData/Roaming/Claude/Cache/data_0", 420, 1);
        void codex(string title, double megabytes, int day)
        {
            string session = id(next++);
            Directory.CreateDirectory(at("Projects/robot"));
            sized($".codex/sessions/2026/12/{day:00}/rollout-2026-12-{day:00}T10-00-00-{session}.jsonl", megabytes, 20 - day,
                json(new { type = "session_meta", payload = new { id = session, cwd = at("Projects/robot") } }));
            File.AppendAllText(at(".codex/session_index.jsonl"), json(new { id = session, thread_name = title }));
        }
        codex("Teach it to wave", 260, 18);
        codex("Find the loose wire", 90, 9);
        sized(".codex/state_5.sqlite", 380, 1);
        sized(".cache/codex-runtimes/python/python.zip", 700, 30);
        sized("AppData/Roaming/Cursor/User/globalStorage/state.vscdb", 1_750, 1);
        sized("AppData/Roaming/Cursor/CachedData/c", 460, 1);
        sized(".cursor/extensions/one/package.json", 1_020, 60);
    }
}
