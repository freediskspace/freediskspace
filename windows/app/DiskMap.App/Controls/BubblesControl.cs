using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskMap.Core;

namespace DiskMap.App.Controls;

/// <summary>
/// Bubble chart from CirclePack — radius ∝ sqrt(size) so area tracks
/// bytes. Nested circles draw their children inside. Same layout engine
/// as the macOS bubbles view.
/// </summary>
public sealed class BubblesControl : FrameworkElement
{
    private readonly List<(int? NodeId, double X, double Y, double R)> _circles = [];
    private readonly Dictionary<string, ChartSlice> _slicesById = new();
    private List<(ChartSlice Slice, ChartSlice? Parent)> _nav = [];
    private ToolTip? _tooltip;
    private Pen? _multiPen;

    /// <summary>WIN-061: announces itself + its biggest slices to UIA.</summary>
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new ChartPeer(this, "Bubble chart", () => ChartNavigation.AccessibleIds(_nav, ScanModel.Shared), BoundsOf);

    private Rect? BoundsOf(int id)
    {
        foreach (var (nid, x, y, r) in _circles) if (nid == id) return new Rect(x - r, y - r, 2 * r, 2 * r);
        return null;
    }

    /// <summary>WIN-061: arrow keys move the selection (siblings/parent/child); Enter drills.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ChartNavigation.OnKey(e, _nav, ScanModel.Shared))
        {
            e.Handled = true;
            InvalidateVisual();
            if (ChartNavigation.IsMove(e.Key)) ChartPeer.Announce(this, ScanModel.Shared.SelectedNode);
        }
        base.OnKeyDown(e);
    }

    public BubblesControl()
    {
        ModelEvents.WhileLoaded(this, InvalidateVisual);
        MouseLeftButtonDown += OnClick;
        MouseMove += OnMove;
        MouseLeave += (_, _) => { if (_tooltip is not null) _tooltip.IsOpen = false; };
        ContextMenu = new ContextMenu();   // filled as it opens: a right-click, Shift+F10 or the menu key
        Focusable = true;   // WIN-061: arrow-key chart navigation
    }

    protected override void OnRender(DrawingContext dc)
    {
        _circles.Clear();
        _slicesById.Clear();
        var model = ScanModel.Shared;
        var tree = model.Tree;
        if (tree is null || model.Totals.Length == 0) { _nav = []; return; }
        _multiPen = model.MultiSelection.Count > 0 ? NodeColors.MultiPen() : null;

        var slices = ChartLayout.SlicesOf(model.ZoomedNode, tree, model.Totals, model.ChartDepth);
        _nav = ChartNavigation.Flatten(slices);
        var packed = CirclePack.Pack(slices);
        if (packed.Count == 0) return;
        foreach (var s in slices) IndexSlice(s);

        double maxR = packed.Max(c => Math.Sqrt(c.X * c.X + c.Y * c.Y) + c.Radius);
        if (maxR <= 0) return;
        double scale = Math.Min(ActualWidth, ActualHeight) / 2 / maxR * 0.95;
        double cx = ActualWidth / 2, cy = ActualHeight / 2;

        foreach (var c in packed)
        {
            double r = c.Radius * scale;
            var center = new Point(cx + c.X * scale, cy + c.Y * scale);
            var slice = _slicesById.GetValueOrDefault(c.Id);
            var fill = slice?.NodeID is { } id ? NodeColors.BrushFor(id, model) : NodeColors.OtherBrush;
            dc.DrawEllipse(fill, NodeColors.StrokePen, center, r, r);
            _circles.Add((slice?.NodeID, center.X, center.Y, r));
            // Selection rings — multi in accent, focused cell in white.
            if (slice?.NodeID is { } sid)
            {
                if (sid == model.SelectedNode)
                    dc.DrawEllipse(null, NodeColors.SelectionPen, center, r - 1, r - 1);
                else if (_multiPen is { } mp && model.MultiSelection.Contains(sid))
                    dc.DrawEllipse(null, mp, center, r - 1, r - 1);
            }

            if (slice?.NodeID is { } nid && r > 26)
            {
                var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var text = new FormattedText(
                    $"{tree.NameOf(nid)}\n{ByteFormat.Format(slice.Size)}",
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface(AppFonts.Text, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 11,
                    Brushes.White, dpi);
                text.TextAlignment = TextAlignment.Center;
                text.MaxTextWidth = r * 1.6;
                dc.DrawText(text, new Point(center.X - r * 0.8, center.Y - text.Height / 2));
            }
        }
    }

    private void IndexSlice(ChartSlice slice)
    {
        _slicesById[slice.Id] = slice;
        foreach (var c in slice.Children) IndexSlice(c);
    }

    private int? HitAt(Point p)
    {
        int? best = null;
        double bestR = double.MaxValue;
        foreach (var (id, x, y, r) in _circles)
        {
            double dx = p.X - x, dy = p.Y - y;
            if (dx * dx + dy * dy <= r * r && r < bestR) { best = id; bestR = r; }
        }
        return best;
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (HitAt(e.GetPosition(this)) is not { } id) return;
        var model = ScanModel.Shared;
        if (e.ClickCount >= 2)
        {
            if (model.Tree?.IsDirectory[id] == true) model.DrillTo(id);
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            model.ToggleMulti(id);
            InvalidateVisual();
            return;
        }
        model.ClearMulti();
        model.Select(id);
        InvalidateVisual();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var model = ScanModel.Shared;
        if (HitAt(e.GetPosition(this)) is { } id && model.Tree is { } tree)
        {
            _tooltip ??= new ToolTip();
            _tooltip.Content = $"{tree.NameOf(id)} — {ByteFormat.Format(model.Totals[id])}";
            _tooltip.IsOpen = true;
            ToolTip = _tooltip;
        }
        else if (_tooltip is not null) _tooltip.IsOpen = false;
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs e)
    {
        base.OnContextMenuOpening(e);
        ChartNavigation.FillMenu(this, e, HitAt(Mouse.GetPosition(this)), _nav, "from bubbles");
    }
}
