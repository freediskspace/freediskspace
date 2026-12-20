using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DiskMap.Core;

namespace DiskMap.App.Pages;

/// <summary>
/// AI apps (issue #96; Mac: AIAppsPage.swift): a line of what their storage is made of, buttons that
/// light chats up, and a map of every chat. The list of everything else is one switch away. Only a
/// Claude chat can be added to the basket, one at a time and never by itself.
/// </summary>
public sealed class AiAppsPage : UserControl
{
    private static ScanModel Model => ScanModel.Shared;

    private readonly Grid _layout = new();
    private readonly ContentControl _body = new() { Focusable = false };
    private readonly Border _inspectorHost = new();
    private readonly AiAppsBoard _board;
    private readonly DispatcherTimer _filterDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    // Chats open and close while the page is up.
    private readonly DispatcherTimer _live = new() { Interval = TimeSpan.FromSeconds(5) };

    private Rd.WidthClass _class = Rd.WidthClass.Regular;
    private string _query = "";
    private FrameworkElement? _search;
    private bool _showsList = AppSettings.Load().AiAppsList;
    private AiAppsSummary.Filter? _filter;
    /// <summary>The project shown on its own on the map.</summary>
    private string? _focus;
    private AiAppRow.Sort _sort = AiAppRow.Sort.Size;
    private bool _started;
    private AiAppsMapView? _map;

    public AiAppsPage()
    {
        _board = new AiAppsBoard(Rebuild, ShowInspector);
        Background = Ui.Brush("RdPage");
        Content = _layout;
        Focusable = false;
        ModelEvents.WhileLoaded(this, Rebuild);
        Loaded += (_, _) => { Model.StagedChanged += OnStaged; _live.Start(); LookForOpenChats(); };
        Unloaded += (_, _) => { Model.StagedChanged -= OnStaged; _live.Stop(); _filterDelay.Stop(); };
        _live.Tick += (_, _) => LookForOpenChats();
        _filterDelay.Tick += (_, _) =>
        {
            _filterDelay.Stop();
            // Search looks at every project, not only the one shown.
            if (_focus is not null && _query.Length > 0) { _focus = null; Rebuild(); }
            else if (Model.AiApps is { } apps) RenderBody(apps);
        };
        SizeChanged += (_, _) => { if (Rd.ClassFor(WindowWidth) != _class) Rebuild(); };
    }

    private void OnStaged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(ShowInspector);

    private async void LookForOpenChats()
    {
        if (!await Model.RefreshLiveSessionsAsync() || !IsLoaded || Model.AiApps is not { } apps) return;
        RenderBody(apps);
        ShowInspector();
    }

    private double WindowWidth =>
        Harness.ContentSize is { } pinned ? pinned.Width
        : Window.GetWindow(this)?.Content is FrameworkElement root && root.ActualWidth > 0 ? root.ActualWidth
        : 1280;

    // ---- Build ----

    private void Rebuild()
    {
        _class = Rd.ClassFor(WindowWidth);
        if (Model.Tree is null) { Model.ShowPage("Overview"); return; }   // the first launch lives on Overview
        bool hadMap = _map?.IsKeyboardFocusWithin == true, hadSearch = _search?.IsKeyboardFocusWithin == true;
        _layout.Children.Clear();
        _layout.ColumnDefinitions.Clear();
        if (Model.AiApps is not { } apps)
        {
            Model.BuildAiApps(() => { if (IsLoaded) Rebuild(); });
            _layout.Children.Add(DeveloperBoardPage.LoadingState("Reading AI apps…", "Working from the scan you already ran — nothing is read from disk again."));
            return;
        }
        if (apps.Count == 0)
        {
            _layout.Children.Add(DeveloperBoardPage.EmptyState("bubble.left", "No AI apps in this scan",
                "freedisk.space looks for Claude, Codex and Cursor in your home folder.", dusty: true));
            return;
        }
        var chats = AiChat.All(apps);
        Start(apps, chats);
        if (_focus is { } focus && focus != AiAppsMap.SmallProjects && chats.TrueForAll(c => c.GroupId != focus)) _focus = null;

        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _layout.Children.Add(Main(apps, chats));
        if (_class != Rd.WidthClass.Compact || _board.Selection is not null)
        {
            _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(DeveloperBoardPage.InspectorWidth(_class)) });
            var line = new Border { Background = Ui.Brush("RdLine") };
            Grid.SetColumn(line, 1);
            _layout.Children.Add(line);
            _inspectorHost.Background = Ui.Brush("RdSidebar");
            Grid.SetColumn(_inspectorHost, 2);
            _layout.Children.Add(_inspectorHost);
        }
        RenderBody(apps);
        _inspectorHost.Child = _board.Inspector(apps);
        if (hadMap) _map?.FocusSelected();
        if (hadSearch) Dispatcher.InvokeAsync(() =>
        {
            if (TextBoxIn(_search) is not { } box) return;
            box.Focus();
            box.CaretIndex = box.Text.Length;
        }, DispatcherPriority.Loaded);
    }

    private static TextBox? TextBoxIn(DependencyObject? from) =>
        from is null or TextBox ? from as TextBox
        : LogicalTreeHelper.GetChildren(from).OfType<DependencyObject>().Select(TextBoxIn).FirstOrDefault(box => box is not null);

    /// <summary>The oldest chats start lit, and the biggest of them is selected.</summary>
    private void Start(IReadOnlyList<AiAppStorage> apps, List<AiChat> chats)
    {
        if (_started) return;
        _started = true;
        _board.Open.Add(apps[0].Id);
        _filter = AiAppsSummary.Matches(AiAppsSummary.Filter.Unopened, chats).Count > 0 ? AiAppsSummary.Filter.Unopened : null;
        // Renders only: the list, with the biggest project open.
        if (Harness.AiState == "list")
        {
            _showsList = true;
            _filter = null;
            if (apps[0].Projects.FirstOrDefault() is { } project) _board.Open.UnionWith([$"{apps[0].Id}/p/{project.Id}", $"{apps[0].Id}/shared"]);
        }
        var from = _filter is { } f ? AiAppsSummary.Matches(f, chats) : chats;
        _board.Selection = from.MaxBy(c => c.Session.Bytes)?.Id ?? apps[0].Id;
    }

    private FrameworkElement Main(IReadOnlyList<AiAppStorage> apps, List<AiChat> chats)
    {
        double pad = _class.PagePadding(), gap = _class.Gap();
        var grid = new Grid { Margin = new Thickness(pad, _class == Rd.WidthClass.Compact ? 14 : 20, pad, pad) };
        void add(FrameworkElement e, GridLength height, double top)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
            e.Margin = new Thickness(e.Margin.Left, top, e.Margin.Right, e.Margin.Bottom);
            Grid.SetRow(e, grid.RowDefinitions.Count - 1);
            grid.Children.Add(e);
        }
        var title = Rd.PageTitle("");
        string total = ShellFormat.HeroBytes(apps.Sum(a => a.Bytes));
        title.Inlines.Add(new Run("AI apps") { Foreground = Ui.Brush("RdInk") });
        title.Inlines.Add(new Run(" · ") { Foreground = Ui.Brush("RdInk3") });
        title.Inlines.Add(new Run(total) { Foreground = Ui.Brush("RdInk") });
        System.Windows.Automation.AutomationProperties.SetName(title, $"AI apps, {total}");
        add(title, GridLength.Auto, 0);
        add(SummaryBar(AiAppsSummary.Segments(apps)), GridLength.Auto, gap);
        if (chats.Count > 0) add(Filters(chats), GridLength.Auto, gap);
        add(Controls(chats), GridLength.Auto, gap);
        if (_body.Parent is Panel old) old.Children.Remove(_body);
        add(_body, new GridLength(1, GridUnitType.Star), 10);
        return grid;
    }

    /// <summary>Cursor alone: its chats share one file, so there is nothing to map.</summary>
    private bool ShowsList(List<AiChat> chats) => _showsList || chats.Count == 0;

    /// <summary>The map or the list; search and selection redraw only this, so the field keeps the keyboard.</summary>
    private void RenderBody(IReadOnlyList<AiAppStorage> apps)
    {
        var chats = AiChat.All(apps);
        var lit = _filter is { } f ? AiAppsSummary.Matches(f, chats).Select(c => c.Id).ToHashSet() : null;
        _map = null;
        if (ShowsList(chats)) { _body.Content = _board.List(apps, _class, _query, _sort, lit); return; }
        var shown = chats.Where(c => AiAppRow.Hit(c, _query)).ToList();
        if (shown.Count == 0)
        {
            _body.Content = DeveloperBoardPage.EmptyState("magnifyingglass", "Nothing matches", "Search looks at project names, chat titles and folders.");
            return;
        }
        _map = new AiAppsMapView(shown, lit, Model.LiveClaudeSessions.Ids, _board.HidesTitles, shown.Select(c => c.AppId).Distinct().Count() > 1, _focus, _board.Selection)
        {
            Selected = id => { _board.Selection = id; ShowInspector(); },
            Focused = group => { _focus = group; Rebuild(); },
            OpenList = tile =>
            {
                // Still too many for the map: the list has them all.
                _board.Open.UnionWith(tile.Chats.Select(c => c.GroupId).Append(tile.Chats[0].AppId));
                _board.Selection = tile.Chats[0].Id;
                _filter = null;
                SwitchTo(list: true);
            },
            Reveal = id => _board.Reveal(apps, id),
        };
        _body.Content = _map;
    }

    /// <summary>The selection moved: only the side panel changes, unless it wasn't there yet.</summary>
    private void ShowInspector()
    {
        if (Model.AiApps is { } apps && _layout.Children.Contains(_inspectorHost)) _inspectorHost.Child = _board.Inspector(apps);
        else Dispatcher.InvokeAsync(Rebuild);
    }

    private void SwitchTo(bool list)
    {
        _showsList = list;
        var settings = AppSettings.Load();
        settings.AiAppsList = list;
        settings.Save();
        Rebuild();
    }

    // ---- The line above ----

    /// <summary>One thin bar and its legend: chats are violet, everything else is a grey.</summary>
    private static FrameworkElement SummaryBar(List<AiAppsSummary.Segment> segments)
    {
        double[] greys = [0.5, 0.36, 0.24, 0.14];
        int other = 0;
        var bar = new Grid { Height = 8, Clip = null };
        var legend = new WrapPanel { Margin = new Thickness(0, 8, 0, -4) };
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            bool chats = segment.Kind == AiAppsSummary.Kind.Chats;
            var brush = chats ? Ui.Brush("AppAccent") : Rd.WithOpacity(Ui.Brush("RdInk"), greys[Math.Min(other++, greys.Length - 1)]);
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(segment.Bytes, GridUnitType.Star), MinWidth = 3 });
            double left = i == 0 ? 3 : 0, right = i == segments.Count - 1 ? 3 : 0;
            var piece = new Border { Background = brush, CornerRadius = new CornerRadius(left, right, right, left), Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0) };
            Grid.SetColumn(piece, i);
            bar.Children.Add(piece);

            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 4) };
            item.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = brush, VerticalAlignment = VerticalAlignment.Center });
            var name = Rd.Text(segment.Name, 12, null, chats ? "RdAccentDeep" : "RdInk2");
            name.Margin = new Thickness(6, 0, 6, 0);
            item.Children.Add(name);
            item.Children.Add(Rd.Figure(ByteFormat.Format(segment.Bytes), 11));
            System.Windows.Automation.AutomationProperties.SetName(item, $"{segment.Name}, {ByteFormat.Format(segment.Bytes)}");
            legend.Children.Add(item);
        }
        return new StackPanel { Children = { bar, legend } };
    }

    /// <summary>"Not opened in a month / 5 chats · 2.4 GB": each lights its chats up.</summary>
    private FrameworkElement Filters(List<AiChat> chats)
    {
        var grid = new Grid();
        foreach (var filter in Enum.GetValues<AiAppsSummary.Filter>())
        {
            var matches = AiAppsSummary.Matches(filter, chats);
            if (matches.Count == 0) continue;
            string detail = $"{AiAppRow.Count(matches.Count, "chat")} · {ByteFormat.Format(matches.Sum(c => c.Session.Bytes))}";
            bool on = _filter == filter;
            var words = new StackPanel { Margin = new Thickness(12, 9, 12, 9) };
            words.Children.Add(Rd.Text(filter.Title(), 13, FontWeights.Medium));
            var figure = Rd.Figure(detail, 11, null, "RdInk2");
            figure.Margin = new Thickness(0, 3, 0, 0);
            words.Children.Add(figure);
            var button = Rd.Pressable(words, $"{filter.Title()}, {detail}", () =>
            {
                _filter = on ? null : filter;
                if (_filter is not null) _board.Selection = matches[0].Id;
                Rebuild();
            }, 9, stretch: true);
            var rest = Ui.Brush(on ? "RdAccentWash" : "RdCard");
            button.Background = rest;
            button.BorderBrush = Ui.Brush(on ? "AppAccent" : "RdLine");
            button.BorderThickness = new Thickness(1);
            button.Margin = new Thickness(grid.ColumnDefinitions.Count == 0 ? 0 : 8, 0, 0, 0);
            if (!on)
            {
                button.MouseEnter += (_, _) => button.Background = Ui.Brush("RdHover");
                button.MouseLeave += (_, _) => button.Background = rest;
            }
            System.Windows.Automation.AutomationProperties.SetAutomationId(button, "ai-filter-" + filter.ToString().ToLowerInvariant());
            if (on) System.Windows.Automation.AutomationProperties.SetItemStatus(button, "On");
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = grid.ColumnDefinitions.Count == 0 ? 260 : 268 });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }
        return grid;
    }

    private FrameworkElement Controls(List<AiChat> chats)
    {
        bool list = ShowsList(chats);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        void add(FrameworkElement e, double before = 10)
        {
            e.Margin = new Thickness(left.Children.Count == 0 ? 0 : before, 0, 0, 0);
            e.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(e);
        }
        if (chats.Count > 0)
        {
            var view = Rd.SegmentSwitch([new Rd.Segment("Map", !list, () => SwitchTo(list: false)), new Rd.Segment("List", list, () => SwitchTo(list: true))]);
            System.Windows.Automation.AutomationProperties.SetAutomationId(view, "ai-view");
            add(view);
        }
        if (!list && _focus is { } focus)
        {
            add(Rd.SecondaryButton("All projects", () => { _focus = null; Rebuild(); }));
            string name = focus == AiAppsMap.SmallProjects ? "Smaller projects" : chats.Find(c => c.GroupId == focus)?.ProjectName ?? "";
            var label = Rd.Text(Dialogs.SafeDisplay(name), 13, FontWeights.Medium);
            label.MaxWidth = 220;
            add(label);
        }
        if (list) add(ListKit.Dropdown("Sort", AiAppRow.Sorts, _sort, AiAppRow.SortTitle, s => { _sort = s; Rebuild(); }));
        add(_board.HideTitles());

        var dock = new DockPanel();
        bool compact = _class == Rd.WidthClass.Compact;
        double wanted = compact ? 180 : 260;
        var field = DeveloperBoardPage.SearchField("Find a project or title", wanted, _query, q => { _query = q; _filterDelay.Stop(); _filterDelay.Start(); });
        field.HorizontalAlignment = HorizontalAlignment.Right;
        _search = field;
        // A narrow window: the field gives way, never the switch.
        var room = new Grid { Margin = new Thickness(8, 0, 0, 0), Children = { field } };
        room.SizeChanged += (_, e) => field.Width = Math.Clamp(e.NewSize.Width, 60, wanted);
        DockPanel.SetDock(left, Dock.Left);
        dock.Children.Add(left);
        if (list && _filter is { } on)
        {
            // The list leaves the others out, so it says so. On its own line in a small window.
            var note = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = compact ? new Thickness(0, 10, 0, 0) : new Thickness(12, 0, 0, 0) };
            note.Children.Add(Rd.Text($"{AiAppsSummary.Matches(on, chats).Count} of {AiAppRow.Count(chats.Count, "chat")}", 12, null, "RdInk3"));
            var all = Rd.Link("Show all", () => { _filter = null; Rebuild(); }, 12);
            all.Margin = new Thickness(8, 0, 0, 0);
            note.Children.Add(all);
            if (compact)
            {
                dock.Children.Add(room);
                return new StackPanel { Children = { dock, note } };
            }
            DockPanel.SetDock(note, Dock.Left);
            dock.Children.Add(note);
        }
        dock.Children.Add(room);
        return dock;
    }
}

/// <summary>The map itself: AiAppsMap lays it out, every block is a button (Mac: AIAppsMapView).</summary>
internal sealed class AiAppsMapView : Border
{
    private readonly List<AiChat> _chats;
    /// <summary>What a button lit up; null when none is on.</summary>
    private readonly HashSet<string>? _lit;
    private readonly IReadOnlySet<string> _running;
    private readonly bool _hidesTitles, _namesApps;
    private readonly string? _focus;
    private readonly Canvas _canvas = new() { ClipToBounds = true };
    private readonly Dictionary<string, (Button Button, State State)> _tiles = [];
    private List<AiAppsMap.Group> _groups = [];
    /// <summary>The block the keyboard is on: a chat, or small ones folded together (which the page doesn't know).</summary>
    private string? _at;

    public required Action<string> Selected { get; init; }
    public required Action<string?> Focused { get; init; }
    public required Action<AiAppsMap.Tile> OpenList { get; init; }
    public required Action<string> Reveal { get; init; }

    private enum State { Plain, Lit, PartlyLit, Dimmed }

    public AiAppsMapView(List<AiChat> chats, HashSet<string>? lit, IReadOnlySet<string> running, bool hidesTitles, bool namesApps, string? focus, string? selection)
    {
        (_chats, _lit, _running, _hidesTitles, _namesApps, _focus, _at) = (chats, lit, running, hidesTitles, namesApps, focus, selection);
        Background = Brushes.Transparent;
        Child = _canvas;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        System.Windows.Automation.AutomationProperties.SetName(this, "Map of your chats");
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, "ai-apps-map");
        SizeChanged += (_, _) => Draw();
        PreviewKeyDown += OnKey;
    }

    private void Draw()
    {
        bool keyboard = IsKeyboardFocusWithin;
        _canvas.Children.Clear();
        _tiles.Clear();
        _groups = AiAppsMap.Layout(_chats, ActualWidth, ActualHeight, _focus);
        foreach (var group in _groups)
        {
            if (group.Header > 0) Place(Header(group), new DmRect(group.Rect.X, group.Rect.Y, group.Rect.Width, group.Header - 2));
            foreach (var tile in group.Tiles)
            {
                var state = StateOf(tile);
                var button = Block(tile, group.Id, state);
                _tiles[tile.Id] = (button, state);
                Paint(tile.Id);
                Place(button, tile.Rect);
            }
        }
        if (keyboard) FocusSelected();
    }

    private void Place(FrameworkElement element, DmRect rect)
    {
        element.Width = rect.Width;
        element.Height = rect.Height;
        Canvas.SetLeft(element, rect.X);
        Canvas.SetTop(element, rect.Y);
        _canvas.Children.Add(element);
    }

    private FrameworkElement Header(AiAppsMap.Group group)
    {
        string name = group.ProjectName is { } project ? Dialogs.SafeDisplay(project) + (_namesApps ? $" · {group.AppName}" : "")
            : AiAppRow.Count(group.ProjectCount, "smaller project");
        var words = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontFamily = Rd.FontFor(12), FontSize = Ui.Scaled(12) };
        words.Inlines.Add(new Run(name) { Foreground = Ui.Brush("RdInk2") });
        if (group.FolderGone) words.Inlines.Add(new Run("  folder is gone") { Foreground = Ui.Brush("RdInk3") });
        var button = Rd.Pressable(words, $"{name}, {ByteFormat.Format(group.Bytes)}", () => { if (_focus is null) Focused(group.Id); }, 4, stretch: true);
        button.IsTabStop = false;   // the arrow keys walk the chats; a folded block opens with Enter
        button.Cursor = _focus is null ? Cursors.Hand : Cursors.Arrow;
        button.ToolTip = _focus is null ? "Show only " + (group.ProjectName is null ? "the smaller projects" : Dialogs.SafeDisplay(group.ProjectName)) : name;
        return button;
    }

    private State StateOf(AiAppsMap.Tile tile)
    {
        if (_lit is null) return State.Plain;
        int matching = tile.Chats.Count(c => _lit.Contains(c.Id));
        return matching == tile.Chats.Count ? State.Lit : matching > 0 ? State.PartlyLit : State.Dimmed;
    }

    private Button Block(AiAppsMap.Tile tile, string group, State state)
    {
        bool running = !tile.IsFolded && tile.Chats[0].AppId == "claude" && _running.Contains(tile.Chats[0].Session.Id);
        string title = tile.IsFolded ? $"{tile.Chats.Count:N0} more" : AiAppRow.Title(tile.Chats[0].Session, _hidesTitles);
        string size = ByteFormat.Format(tile.Bytes), age = tile.IsFolded ? "" : AiAppRow.Age(tile.Chats[0].Session.LastUsedUtc);
        string ink = state switch { State.Lit => "RdOnLitTile", State.Dimmed => "RdInk2", _ => "RdInk" };
        var face = new Grid();
        if (tile.Rect is { Width: >= 36, Height: >= 18 })
        {
            var words = new StackPanel { Margin = new Thickness(7, tile.Rect.Height >= 24 ? 4 : 1, running ? 14 : 5, 0), VerticalAlignment = VerticalAlignment.Top };
            var name = Rd.Text(title, 12, null, ink);
            if (tile.Rect.Height >= 62)
            {
                name.TextWrapping = TextWrapping.Wrap;
                name.MaxHeight = (double.IsNaN(name.LineHeight) ? Ui.Scaled(16) : name.LineHeight) * 2 + 1;
            }
            words.Children.Add(name);
            if (tile.Rect.Height >= 40)
            {
                var figure = Rd.Figure(size, 11, null, ink);
                figure.Opacity = 0.85;
                figure.HorizontalAlignment = HorizontalAlignment.Left;
                words.Children.Add(figure);
            }
            face.Children.Add(words);
        }
        if (running)
            face.Children.Add(new Ellipse
            {
                Width = 6, Height = 6, Fill = Ui.Brush(state == State.Lit ? "RdOnLitTile" : "AppAccent"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 7, 0),
            });
        string spoken = string.Join(", ", new[] { title, tile.IsFolded ? tile.Chats[0].ProjectName : "", size, age, running ? "open now" : "",
            state == State.Lit ? "lit up" : state == State.PartlyLit ? "some lit up" : "" }.Where(t => t.Length > 0));
        var button = Rd.Pressable(face, spoken, () => Press(tile, group), 6, stretch: true);
        button.ToolTip = tile.IsFolded ? $"{title}, {size} together. Click to see them." : $"{title}, {size}{(age.Length > 0 ? ", " + age : "")}{(running ? ". Open now." : "")}";
        button.MouseEnter += (_, _) => button.Opacity = 0.88;
        button.MouseLeave += (_, _) => button.Opacity = 1;
        button.IsTabStop = tile.Id == _at;
        return button;
    }

    private void Paint(string id)
    {
        var (button, state) = _tiles[id];
        bool selected = id == _at;
        button.Background = Ui.Brush(state switch { State.Lit => "AppAccent", State.PartlyLit => "RdAccentWash", State.Dimmed => "RdCard", _ => "RdSoft" });
        button.BorderBrush = selected ? Ui.Brush("RdInk") : state == State.Lit ? Ui.Brush("AppAccent") : Ui.Brush(state == State.PartlyLit ? "AppAccent" : "RdLine");
        button.BorderThickness = new Thickness(selected ? 2 : 1);
        button.IsTabStop = selected;
        System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
    }

    private void MoveTo(AiAppsMap.Tile tile)
    {
        string? before = _at;
        _at = tile.Id;
        if (before is not null && _tiles.ContainsKey(before)) Paint(before);
        Paint(tile.Id);
        _tiles[tile.Id].Button.Focus();
        if (!tile.IsFolded) Selected(tile.Id);
    }

    private void Press(AiAppsMap.Tile tile, string group)
    {
        if (!tile.IsFolded) MoveTo(tile);
        // More of a project's chats fit when it has the map to itself.
        else if (_focus is null) Focused(group);
        else OpenList(tile);
    }

    /// <summary>Gives the selected block the keyboard; the first one when it isn't on this map.</summary>
    public void FocusSelected() => Dispatcher.InvokeAsync(() =>
    {
        if (_at is not null && _tiles.TryGetValue(_at, out var tile)) tile.Button.Focus();
        else _tiles.Values.FirstOrDefault().Button?.Focus();
    }, DispatcherPriority.Loaded);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        AiAppsMap.Direction? way = e.Key switch
        {
            Key.Left => AiAppsMap.Direction.Left, Key.Right => AiAppsMap.Direction.Right, Key.Up => AiAppsMap.Direction.Up, Key.Down => AiAppsMap.Direction.Down, _ => null,
        };
        if (way is { } direction)
        {
            if (AiAppsMap.Neighbour(_at, direction, _groups) is { } next && _groups.SelectMany(g => g.Tiles).FirstOrDefault(t => t.Id == next) is { } tile) MoveTo(tile);
        }
        else if (e.Key == Key.Escape && _focus is not null) Focused(null);
        else if (e.Key == Key.Enter && _groups.FirstOrDefault(g => g.Tiles.Any(t => t.Id == _at)) is { } group)
        {
            var at = group.Tiles.First(t => t.Id == _at);
            if (at.IsFolded) Press(at, group.Id); else Reveal(at.Id);
        }
        else return;
        e.Handled = true;
    }
}
