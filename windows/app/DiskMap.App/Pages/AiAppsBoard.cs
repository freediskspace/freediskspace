using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DiskMap.Core;

namespace DiskMap.App.Pages;

/// <summary>
/// One line of the AI apps list (Mac: AIAppRow). The tree is flattened so the list stays
/// virtualized with thousands of sessions, and arrows can walk it.
/// </summary>
internal sealed class AiAppRow
{
    internal enum Sort { Size, LastUsed, Name }

    internal static readonly Sort[] Sorts = [Sort.Size, Sort.LastUsed, Sort.Name];
    internal static string SortTitle(Sort sort) => sort switch { Sort.Size => "Biggest first", Sort.LastUsed => "Last used", _ => "Name" };

    public required string Id { get; init; }
    public required int Level { get; init; }
    public required AiAppStorage App { get; init; }
    public AiProject? Project { get; init; }
    public AiSession? Session { get; init; }
    public AiPart? Part { get; init; }
    /// <summary>"Not tied to a session".</summary>
    public bool IsShared { get; init; }
    public bool CanOpen { get; init; }
    public bool IsOpen { get; init; }

    public long Bytes => Part?.Bytes ?? Session?.Bytes ?? Project?.Bytes ?? (IsShared ? App.Shared.Sum(p => p.Bytes) : App.Bytes);

    /// <summary>The visible rows. A search opens whatever holds a match.</summary>
    internal static List<AiAppRow> Rows(IReadOnlyList<AiAppStorage> apps, IReadOnlySet<string> open, string query = "", Sort sort = Sort.Size)
    {
        string wanted = query.Trim();
        bool hit(string? text) => text?.Contains(wanted, StringComparison.CurrentCultureIgnoreCase) == true;
        var rows = new List<AiAppRow>();
        foreach (var app in apps)
        {
            bool searching = wanted.Length > 0 && !hit(app.Name);
            var projects = new List<(AiProject Project, IReadOnlyList<AiSession> Sessions, IReadOnlyList<AiPart> Parts)>();
            foreach (var project in app.Projects)
            {
                if (!searching || hit(project.Name) || hit(project.Path)) { projects.Add((project, project.Sessions, project.Parts)); continue; }
                var sessions = project.Sessions.Where(s => hit(s.Title) || s.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                var parts = project.Parts.Where(p => hit(p.Name)).ToList();
                if (sessions.Count + parts.Count > 0) projects.Add((project, sessions, parts));
            }
            var shared = searching ? app.Shared.Where(p => hit(p.Name)).ToList() : app.Shared;
            if (searching && projects.Count == 0 && shared.Count == 0) continue;

            bool appOpen = open.Contains(app.Id) || searching;
            rows.Add(new AiAppRow { Id = app.Id, Level = 0, App = app, CanOpen = app.Projects.Count + app.Shared.Count > 0, IsOpen = appOpen });
            if (!appOpen) continue;

            // Groups under the app. Sorted by size, "Not tied to a session" takes its place
            // among the projects; otherwise it comes last.
            var groups = new List<(long Bytes, List<AiAppRow> Rows)>();
            foreach (var (project, sessions, parts) in Ordered(projects, sort, p => p.Project.Bytes, p => p.Project.LastUsedUtc, p => p.Project.Name))
            {
                string id = $"{app.Id}/p/{project.Id}";
                bool isOpen = open.Contains(id) || searching;
                List<AiAppRow> group = [new() { Id = id, Level = 1, App = app, Project = project, CanOpen = true, IsOpen = isOpen }];
                if (isOpen)
                {
                    var inside = Ordered(sessions, sort, s => s.Bytes, s => s.LastUsedUtc, s => s.Title ?? "~")
                        .Select(s => new AiAppRow { Id = $"{app.Id}/s/{s.Id}", Level = 2, App = app, Project = project, Session = s })
                        .Concat(parts.Select(p => new AiAppRow { Id = $"{id}/{p.Name}", Level = 2, App = app, Project = project, Part = p }));
                    group.AddRange(sort == Sort.Size ? inside.OrderByDescending(r => r.Bytes) : inside);
                }
                groups.Add((project.Bytes, group));
            }
            if (shared.Count > 0)
            {
                // With no projects to set them apart from, the parts sit right under the app.
                bool alone = app.Projects.Count == 0;
                string id = $"{app.Id}/shared";
                bool isOpen = alone || open.Contains(id) || searching;
                List<AiAppRow> group = alone ? [] : [new() { Id = id, Level = 1, App = app, IsShared = true, CanOpen = true, IsOpen = isOpen }];
                if (isOpen) group.AddRange(shared.Select(p => new AiAppRow { Id = $"{id}/{p.Name}", Level = alone ? 1 : 2, App = app, Part = p }));
                long bytes = shared.Sum(p => p.Bytes);
                int at = sort == Sort.Size ? groups.FindIndex(g => g.Bytes < bytes) : -1;
                groups.Insert(at < 0 ? groups.Count : at, (bytes, group));
            }
            foreach (var group in groups) rows.AddRange(group.Rows);
        }
        return rows;
    }

    private static IEnumerable<T> Ordered<T>(IEnumerable<T> items, Sort sort, Func<T, long> bytes, Func<T, DateTime?> used, Func<T, string> name) => sort switch
    {
        Sort.Size => items.OrderByDescending(bytes),
        Sort.LastUsed => items.OrderByDescending(i => used(i) ?? DateTime.MinValue),
        _ => items.OrderBy(name, StringComparer.CurrentCultureIgnoreCase),
    };

    // ---- Words ----

    /// <summary>A session's name on screen. Hidden titles show the start of the id.</summary>
    internal static string Title(AiSession session, bool hidden) =>
        hidden || session.Title is not { } title ? $"Session {session.Id[..8]}" : Dialogs.SafeDisplay(title);

    internal static string ProjectName(AiProject project, string? home = null) =>
        string.Equals(project.Path, home ?? UserFolders.Home, StringComparison.OrdinalIgnoreCase) ? "Home folder" : Dialogs.SafeDisplay(project.Name);

    internal string Name(bool hidden) => Part?.Name ?? (Session is { } s ? Title(s, hidden) : Project is { } p ? ProjectName(p) : IsShared ? "Not tied to a session" : App.Name);

    internal string Detail
    {
        get
        {
            if (Part is not null || IsShared) return "";
            if (Session is { } session) return session.HelperCount > 0 ? Count(session.HelperCount, "helper") : "";
            if (Project is { } project)
                return Count(project.Sessions.Count, "session") + (project.Place == AiProjectPlace.Missing ? " · project folder is gone" : "");
            if (App.SessionsNotRecognised) return "Session format not recognised";
            return App.ListsSessions ? $"{Count(App.SessionCount, "session")} in {Count(App.Projects.Count, "project")}" : "By folder";
        }
    }

    internal string Trailing => Part is { } part ? Advice(part.Advice)
        : Session is { } session ? Age(session.LastUsedUtc) : Project is { } project ? Age(project.LastUsedUtc) : "";

    internal static string Advice(CleanupAdvice advice) => advice switch
    {
        CleanupAdvice.Fine => "Safe to remove",
        CleanupAdvice.Review => "Check first",
        CleanupAdvice.Warn => "Can’t be recreated",
        _ => "Never moved",
    };

    internal static int Day(DateTime? utc) => utc is { } date ? (int)(date - DateTime.UnixEpoch).TotalDays : 0;

    /// <summary>RelativeAge.short: "Today", "Yesterday", "12 d", "3 mo", "2 y".</summary>
    internal static string Age(DateTime? utc, int? today = null)
    {
        if (utc is null) return "";
        int days = (today ?? AgeMap.Today()) - Day(utc);
        return days <= 0 ? "Today" : days == 1 ? "Yesterday" : days < 31 ? $"{days} d" : days < 365 ? $"{days / 30} mo" : $"{days / 365} y";
    }

    internal static string Count(int n, string noun) => $"{n:N0} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>A project's sessions as one line each kind, then what belongs to the project.</summary>
    internal static List<AiPart> Combined(AiProject project) => project.Sessions.SelectMany(s => s.Parts).Concat(project.Parts)
        .GroupBy(p => p.Name).Select(g => g.First() with { Bytes = g.Sum(p => p.Bytes), Nodes = g.SelectMany(p => p.Nodes).ToList() })
        .OrderByDescending(p => p.Bytes).ToList();

    /// <summary>The node "Show in File Explorer" opens for a row; a project opens its own folder instead.</summary>
    internal int? MainNode => Session is { } session
        ? (session.Parts.FirstOrDefault(p => p.Name.EndsWith("chat", StringComparison.OrdinalIgnoreCase)) ?? session.Parts.FirstOrDefault())?.Nodes.FirstOrDefault()
        : Part?.Nodes.FirstOrDefault();
}

/// <summary>
/// Developer › AI apps (issue #96; Mac: AIAppsList and AIAppsInspector): what Claude, Codex and
/// Cursor keep, by project and session. Only a Claude session can be added to the basket, one at
/// a time and never by itself.
/// </summary>
internal sealed class AiAppsBoard(Action rebuild, Action showInspector)
{
    private static ScanModel Model => ScanModel.Shared;

    private readonly HashSet<string> _open = [];
    private readonly ScrollMemory _scroll = new();
    private AiAppRow.Sort _sort = AiAppRow.Sort.Size;
    private object? _openedFor;
    private LazyRows? _list;
    private List<AiAppRow> _rows = [];

    public string Query { get; set; } = "";
    public string? Selection { get; private set; }
    public bool HidesTitles { get; private set; } = AppSettings.Load().HideAiTitles;

    /// <summary>The biggest app starts open, and it is selected.</summary>
    private void OpenBiggest(IReadOnlyList<AiAppStorage> apps)
    {
        if (ReferenceEquals(_openedFor, apps) || apps.Count == 0) return;
        bool first = _openedFor is null;
        _openedFor = apps;
        if (!first) return;   // a rescan keeps what was open
        _open.Add(apps[0].Id);
        Selection = apps[0].Id;
        if (Harness.AiState != "open" || apps[0].Projects.FirstOrDefault() is not { } project) return;
        _open.UnionWith([$"{apps[0].Id}/p/{project.Id}", $"{apps[0].Id}/shared"]);
        if (project.Sessions.FirstOrDefault() is { } session) Selection = $"{apps[0].Id}/s/{session.Id}";
    }

    // ---- The list ----

    public FrameworkElement List(IReadOnlyList<AiAppStorage>? apps, Rd.WidthClass width)
    {
        _list = null;
        if (apps is null) return DeveloperBoardPage.LoadingState("Reading AI apps…", "");
        if (apps.Count == 0)
            return DeveloperBoardPage.EmptyState("bubble.left", "No AI apps in this scan", "freedisk.space looks for Claude, Codex and Cursor in your home folder.", dusty: true);
        OpenBiggest(apps);
        _rows = AiAppRow.Rows(apps, _open, Query, _sort);
        bool compact = width == Rd.WidthClass.Compact;
        var dock = new DockPanel();
        var controls = Controls(apps, compact);
        controls.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(controls, Dock.Top);
        dock.Children.Add(controls);
        if (_rows.Count == 0)
        {
            dock.Children.Add(DeveloperBoardPage.EmptyState("magnifyingglass", "Nothing matches", "Search looks at project names, session titles and folders."));
            return dock;
        }
        double largest = Math.Max(1, apps[0].Bytes);
        _list = new LazyRows(_rows, r => ((AiAppRow)r).Id == Selection, (r, selected) => Row((AiAppRow)r, selected, compact, largest), "AI apps", _scroll, "ai-apps");
        _list.PreviewKeyDown += OnKey;
        System.Windows.Automation.AutomationProperties.SetAutomationId(_list, "ai-apps-list");
        var card = Rd.Surface(_list, "RdCard", 12);
        card.VerticalAlignment = VerticalAlignment.Top;   // as tall as its rows, up to the page
        dock.Children.Add(card);
        return dock;
    }

    private FrameworkElement Controls(IReadOnlyList<AiAppStorage> apps, bool compact)
    {
        var dock = new DockPanel();
        var sort = ListKit.Dropdown("Sort", AiAppRow.Sorts, _sort, AiAppRow.SortTitle, s => { _sort = s; rebuild(); });
        DockPanel.SetDock(sort, Dock.Left);
        dock.Children.Add(sort);
        var hide = new CheckBox { IsChecked = HidesTitles, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
        System.Windows.Automation.AutomationProperties.SetName(hide, "Hide titles");
        System.Windows.Automation.AutomationProperties.SetAutomationId(hide, "ai-hide-titles");
        hide.Click += (_, _) => SetHidden(!HidesTitles);
        var label = Rd.Text("Hide titles", 12, null, "RdInk2");
        label.Margin = new Thickness(6, 0, 0, 0);
        label.Cursor = Cursors.Hand;
        label.MouseLeftButtonUp += (_, _) => SetHidden(!HidesTitles);
        var both = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Shows session numbers instead of titles, for screenshots and shared screens.",
        };
        both.Children.Add(hide);
        both.Children.Add(label);
        DockPanel.SetDock(both, Dock.Left);
        dock.Children.Add(both);
        var outside = apps.SelectMany(a => a.OutsideScan).ToList();
        if (!compact && outside.Count > 0)
        {
            var missing = Rd.Text(outside.Count == 1 ? "Not in this scan: " + CanonicalPath.DisplayPath(outside[0]) : $"{outside.Count} AI folders are outside this scan", 12, null, "RdInk3");
            missing.HorizontalAlignment = HorizontalAlignment.Right;
            missing.Margin = new Thickness(8, 0, 0, 0);
            missing.ToolTip = string.Join("\n", outside);
            dock.Children.Add(missing);
        }
        else dock.Children.Add(new Border());
        return dock;
    }

    private void SetHidden(bool hidden)
    {
        HidesTitles = hidden;
        var settings = AppSettings.Load();
        settings.HideAiTitles = hidden;
        settings.Save();
        rebuild();
    }

    private static bool IsRunning(AiAppRow row) => row is { Session: { } session, App.Id: "claude" } && Model.LiveClaudeSessions.Ids.Contains(session.Id);

    private static string Icon(AiAppRow row) => row switch
    {
        { Part: { } part } => part.Advice == CleanupAdvice.Never ? "BsLock" : "BsBox",
        { Session: not null } => "BsChatLeft",
        { Project: not null } => Icons.Folder,
        { IsShared: true } => "BsBoxSeam",
        { App.Id: "codex" } => Icons.OpenAi,
        { App.Id: "cursor" } => Icons.Code,
        _ => "BsTerminal",
    };

    private ListRow Row(AiAppRow row, bool selected, bool compact, double largest)
    {
        bool running = IsRunning(row);
        string name = row.Name(HidesTitles), size = ByteFormat.Format(row.Bytes);
        var grid = new Grid { Margin = new Thickness(10 + row.Level * 22, 0, 18, 0) };
        int columns = 0;
        void put(FrameworkElement element, GridLength width, double left = 10)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            element.VerticalAlignment = VerticalAlignment.Center;
            element.Margin = new Thickness(columns == 0 ? 0 : left, 0, 0, 0);
            Grid.SetColumn(element, columns++);
            grid.Children.Add(element);
        }
        var chevron = Ui.Glyph(row.IsOpen ? Icons.ChevronDown : Icons.ChevronRight, 10, Ui.Brush("RdInk3"));
        var toggle = new Border { Width = 18, Height = 28, Background = Brushes.Transparent, Child = chevron, Visibility = row.CanOpen ? Visibility.Visible : Visibility.Hidden };
        chevron.HorizontalAlignment = HorizontalAlignment.Center;
        // Pressed on the triangle: it opens, and the row isn't also selected.
        toggle.PreviewMouseLeftButtonDown += (_, e) => { Toggle(row); e.Handled = true; };
        put(toggle, GridLength.Auto);
        var icon = Ui.Glyph(Icon(row), row.Level == 0 ? 14 : 12, Ui.Brush(row.Level == 0 ? "RdInk" : "RdInk3"));
        icon.Width = 18;
        put(icon, GridLength.Auto);
        var words = new Grid();
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var title = row.Level == 0 ? Rd.Text(name, 15, FontWeights.SemiBold) : Rd.Text(name, 13, row.Level == 1 ? FontWeights.Medium : null);
        words.Children.Add(title);
        if (row.Detail.Length > 0)
        {
            var detail = Rd.Text(row.Detail, 12, null, "RdInk3");
            detail.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(detail, 1);
            words.Children.Add(detail);
        }
        // The name keeps its width before the detail does, up to the whole line.
        words.SizeChanged += (_, e) => title.MaxWidth = Math.Max(40, e.NewSize.Width);
        put(words, new GridLength(1, GridUnitType.Star));
        if (running) put(Rd.Tag("Open now", Rd.TagTone.Accent), GridLength.Auto);
        if (row.Trailing.Length > 0) put(Rd.Figure(row.Trailing, 11, null, row.Part?.Advice == CleanupAdvice.Fine ? "RdAccentDeep" : "RdInk3"), GridLength.Auto);
        if (!compact && row.Level < 2)
        {
            var bar = new Grid { Width = 64, Height = 4 };
            bar.Children.Add(new Border { Background = Ui.Brush("RdLine"), CornerRadius = new CornerRadius(2) });
            bar.Children.Add(new Border
            {
                Background = Ui.Brush("AppAccent"), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Max(2, 64 * Math.Min(1, row.Bytes / largest)),
            });
            put(bar, GridLength.Auto);
        }
        var figure = Rd.Figure(size, row.Level == 0 ? 13 : 12, row.Level == 0 ? FontWeights.SemiBold : null);
        figure.MinWidth = 72;
        figure.TextAlignment = TextAlignment.Right;
        put(figure, GridLength.Auto);

        var edge = Rd.InBasketEdge();
        var layers = new Grid();
        layers.Children.Add(grid);
        layers.Children.Add(edge);
        string state = row.CanOpen ? row.IsOpen ? "expanded" : "collapsed" : "";
        string spoken = string.Join(", ", new[] { name, running ? "open now" : "", size, row.Detail, row.Trailing, state }.Where(t => t.Length > 0));
        var host = new ListRow(layers, spoken, () => Select(row), row.CanOpen ? () => Toggle(row) : null)
        {
            // The whole row is its face: no theme margin or border around the selection.
            Height = row.Level == 0 ? 48 : 36, MinHeight = 0, Margin = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            BorderBrush = Ui.Brush("RdLine"), BorderThickness = new Thickness(0, 0, 0, 1),
            Hover = Rd.WithOpacity(Ui.Brush("RdSoft"), 0.6),
        };
        host.Paint = on =>
        {
            edge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            host.Rest = on ? Ui.Brush("RdAccentWash") : Brushes.Transparent;
            host.Hover = on ? Ui.Brush("RdAccentWash") : Rd.WithOpacity(Ui.Brush("RdSoft"), 0.6);
        };
        host.Selected = selected;
        if (MainPath(row) is { } path)
        {
            var menu = new ContextMenu();
            var show = new MenuItem { Header = "Show in File Explorer" };
            show.Click += (_, _) => Explorer.Reveal(path);
            menu.Items.Add(show);
            host.ContextMenu = menu;
        }
        return host;
    }

    private void Select(AiAppRow row)
    {
        if (Selection == row.Id) return;
        Selection = row.Id;
        _list?.Refresh(row);
        showInspector();
    }

    private void Toggle(AiAppRow row)
    {
        if (!row.CanOpen) return;
        if (!_open.Remove(row.Id)) _open.Add(row.Id);
        Selection = row.Id;
        rebuild();
        FocusSelected();
    }

    private void FocusSelected() => _list?.Dispatcher.InvokeAsync(() =>
    {
        if (_rows.Find(r => r.Id == Selection) is { } row) _list?.Refresh(row);
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (!ListKit.TakesListKeys(e.OriginalSource) || _rows.Count == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        int index = _rows.FindIndex(r => r.Id == Selection);
        var row = index >= 0 ? _rows[index] : null;
        switch (e.Key)
        {
            case Key.Down or Key.J: Select(_rows[Math.Min(_rows.Count - 1, index + 1)]); break;
            case Key.Up or Key.K: Select(_rows[Math.Max(0, index - 1)]); break;
            case Key.Right when row is { CanOpen: true, IsOpen: false }: Toggle(row); break;
            case Key.Left when row is { CanOpen: true, IsOpen: true }: Toggle(row); break;
            case Key.Left when row is not null && _rows.Take(index).LastOrDefault(r => r.Level < row.Level) is { } parent: Select(parent); break;
            case Key.Enter when row is not null && MainPath(row) is { } path: Explorer.Reveal(path); break;
            case Key.Enter when row is { CanOpen: true }: Toggle(row); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---- The side panel ----

    public FrameworkElement Inspector(IReadOnlyList<AiAppStorage>? apps)
    {
        var everything = (apps ?? []).SelectMany(a => a.Projects.Select(p => $"{a.Id}/p/{p.Id}").Append(a.Id).Append($"{a.Id}/shared")).ToHashSet();
        if (Selection is null || AiAppRow.Rows(apps ?? [], everything).Find(r => r.Id == Selection) is not { } row)
            return DeveloperBoardPage.EmptyState("bubble.left", "Select something", "See what fills it and where it lives.", background: "RdSidebar");
        var parts = new List<FrameworkElement>();
        var app = row.App;
        string name = row.Name(HidesTitles);
        if (row.Part is { } part)
        {
            Head(parts, row.Project is { } owner ? AiAppRow.ProjectName(owner) : app.Name, name, null, row.Bytes);
            parts.Add(Note(AiAppRow.Advice(part.Advice), part.Lose));
            var places = new StackPanel();
            foreach (int node in part.Nodes.OrderByDescending(Size).Take(8)) places.Children.Add(PathLine(Model.PathOf(node), places.Children.Count > 0));
            parts.Add(Section(part.Nodes.Count == 1 ? "Where it is" : $"Where it is · {part.Nodes.Count:N0} places", places));
        }
        else if (row.Session is { } session)
        {
            Head(parts, $"Session in {app.Name}", name, row.Project?.Path, row.Bytes);
            parts.Add(DeveloperBoardPage.Facts([("Last used", LastUsed(session.LastUsedUtc)), ("Helpers", session.HelperCount.ToString("N0")), ("Session", session.Id[..8])]));
            parts.Add(Fills(session.Parts));
            parts.Add(Note("If you remove it", app.Id == "claude"
                ? "It goes to the Recycle Bin with all its parts, and Put Back brings it back. Once the Recycle Bin is emptied, the conversation is gone. Your project’s own files are not in here."
                : $"The conversation would be gone and {app.Name} couldn’t continue it. Your project’s own files are not in here."));
        }
        else if (row.Project is { } project)
        {
            Head(parts, $"Project in {app.Name}", name, project.Path, row.Bytes);
            parts.Add(DeveloperBoardPage.Facts([("Sessions", project.Sessions.Count.ToString("N0")), ("Last used", LastUsed(project.LastUsedUtc))]));
            parts.Add(Fills(AiAppRow.Combined(project)));
            if (project.Place == AiProjectPlace.Missing)
                parts.Add(Note("The project folder is gone", "It was moved, renamed or deleted, or its disk isn’t connected. The conversations are still here."));
        }
        else if (row.IsShared)
        {
            Head(parts, name, app.Name, null, row.Bytes);
            parts.Add(Fills(app.Shared));
        }
        else
        {
            Head(parts, "AI app", name, null, row.Bytes);
            parts.Add(DeveloperBoardPage.Facts(app is { ListsSessions: true, SessionsNotRecognised: false }
                ? [("Sessions", app.SessionCount.ToString("N0")), ("Projects", app.Projects.Count.ToString("N0")),
                   ("Sessions hold", ByteFormat.Format(app.Projects.SelectMany(p => p.Sessions).Sum(s => s.Bytes)))]
                : [("Sessions", "Not listed")]));
            var (title, body) = AppNote(app);
            parts.Add(Note(title, body));
            if (app.OutsideScan.Count > 0)
            {
                var missing = new StackPanel();
                foreach (string path in app.OutsideScan) missing.Children.Add(PathLine(path, missing.Children.Count > 0));
                parts.Add(Section("Not in this scan", missing));
            }
        }

        var actions = new StackPanel();
        if (MainPath(row) is { } main) actions.Children.Add(Rd.SecondaryButton("Show in File Explorer", () => Explorer.Reveal(main), fullWidth: true));
        if (row is { Session: { } mine, App.Id: "claude" })
        {
            var add = AddButton(mine);
            add.Margin = new Thickness(0, actions.Children.Count > 0 ? 10 : 0, 0, 0);
            actions.Children.Add(add);
        }
        return DeveloperBoardPage.PanelFrame(parts, actions, name);
    }

    internal static (string Title, string Body) AppNote(AiAppStorage app) =>
        app.SessionsNotRecognised
            ? ("This version isn’t recognised yet", "The session files look different from what freedisk.space knows, so only folder sizes are shown.")
        : app.Id == "claude"
            ? ("One session at a time", "Choose a session to add it to the basket. Worktrees, memory and everything else here only show their size.")
        : app.ListsSessions
            ? ("Only showing", "Codex keeps its own list of sessions, and moving a file away would leave that list wrong. Delete sessions in Codex itself.")
            : ("Chats share one file", $"{app.Name} keeps every chat in one database, so they can’t be sized one by one. Removing chats there doesn’t shrink the file.");

    /// <summary>Only Claude's: Codex keeps rows in its databases that moving a file would leave behind (issue #81).</summary>
    private static Button AddButton(AiSession session)
    {
        bool running = Model.LiveClaudeSessions.Ids.Contains(session.Id);
        bool staged = Model.StagedItems.Any(i => i.Group?.Name == ScanModel.SessionName(session.Id));
        Button button;
        if (running || staged)
        {
            button = Rd.SecondaryButton(running ? "Open in Claude" : "In the basket", null, fullWidth: true);
            button.IsEnabled = false;
            button.ToolTip = running ? "Close this session in Claude first." : "Open the basket to review it.";
            ToolTipService.SetShowOnDisabled(button, true);
        }
        else
        {
            button = Rd.AccentButton($"Add {ShellFormat.HeroBytes(session.Bytes)} to basket", () => _ = Model.StageSessionAsync(session), large: true, fullWidth: true);
            button.ToolTip = "Adds every part of this session. Nothing moves until you confirm in the basket.";
        }
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, "ai-add-session");
        return button;
    }

    // ---- Pieces ----

    private static void Head(List<FrameworkElement> parts, string label, string name, string? path, long bytes)
    {
        var stack = new StackPanel();
        stack.Children.Add(Rd.Text(label, 12, null, "RdInk3"));
        var title = Rd.Text(name, 20, FontWeights.SemiBold, "RdInk", wrap: true);
        title.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(ExploreInspector.Fitted(title, 3, middle: false));
        if (path is not null) stack.Children.Add(PathLine(path, spaced: true, "RdInk3"));
        var hero = Rd.Hero(ShellFormat.HeroBytes(bytes), 40);
        stack.Children.Add(new Viewbox
        {
            Child = hero, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0),
        });
        parts.Add(stack);
    }

    private static FrameworkElement Section(string title, FrameworkElement content)
    {
        var stack = new StackPanel();
        stack.Children.Add(Rd.Text(title, 12, null, "RdInk3"));
        content.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(content);
        return stack;
    }

    private static FrameworkElement Fills(IReadOnlyList<AiPart> parts)
    {
        var list = new StackPanel();
        foreach (var part in parts)
        {
            var row = new DockPanel { Height = 35, Margin = new Thickness(12, 0, 12, 0) };
            var arrow = Ui.Glyph(Icons.Open, 9, Ui.Brush("RdInk3"));
            arrow.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(arrow, Dock.Right);
            row.Children.Add(arrow);
            var size = Rd.Figure(ByteFormat.Format(part.Bytes), 12, null, "RdInk2");
            size.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(size, Dock.Right);
            row.Children.Add(size);
            row.Children.Add(Rd.Text(part.Name, 13));
            // The biggest of its places: File Explorer shows one at a time.
            var button = Rd.Pressable(row, $"{part.Name}, {ByteFormat.Format(part.Bytes)}", () => Explorer.Reveal(Model.PathOf(part.Nodes.MaxBy(Size))), 0, stretch: true);
            button.ToolTip = part.Lose + " Click to show it in File Explorer.";
            list.Children.Add(new Border { Child = button, BorderBrush = Ui.Brush("RdLine"), BorderThickness = new Thickness(0, list.Children.Count > 0 ? 1 : 0, 0, 0) });
        }
        return Section("What fills it", Rd.Surface(list, "RdCard", 10));
    }

    private static TextBlock PathLine(string path, bool spaced, string ink = "RdInk2")
    {
        var line = Rd.Figure(Dialogs.SafeDisplay(CanonicalPath.DisplayPath(path)), 11, null, ink);
        line.TextWrapping = TextWrapping.Wrap;
        line.MaxHeight = Ui.Scaled(11) * 2.9;
        line.ToolTip = Dialogs.SafeDisplay(path);
        line.Margin = new Thickness(0, spaced ? 6 : 0, 0, 0);
        return line;
    }

    private static FrameworkElement Note(string title, string body)
    {
        var stack = new StackPanel { Margin = new Thickness(14) };
        stack.Children.Add(Rd.Text(title, 13, FontWeights.Medium));
        var text = Rd.Text(body, 13, null, "RdInk2", wrap: true);
        text.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(text);
        var card = Rd.Surface(stack, "RdCard", 10);
        System.Windows.Automation.AutomationProperties.SetName(card, $"{title}. {body}");
        return card;
    }

    private static string LastUsed(DateTime? utc) => ExploreInspector.RelativeAgeLong(AiAppRow.Day(utc), AgeMap.Today());

    private static long Size(int node) => node >= 0 && node < Model.Totals.Length ? Model.Totals[node] : 0;

    private static string? MainPath(AiAppRow row) => row.MainNode is { } node ? Model.PathOf(node)
        : row is { Project: { Place: AiProjectPlace.Folder, Path: { } path } } ? path : null;
}
