using System.Windows.Media;

namespace DiskMap.App;

/// <summary>
/// The app's type. Apple's SF can't be shipped with a Windows app, so this is Inter, a free font drawn
/// to look much like it, and Geist Mono for figures, both embedded (Assets/Fonts; the maintainer found
/// Segoe UI and Cascadia Mono too thin beside the Mac). Segoe stays behind them for other scripts.
/// </summary>
internal static class AppFonts
{
    private static readonly Uri Here = new("pack://application:,,,/Freedisk;component/");

    public static readonly FontFamily Text = new(Here, "./Assets/Fonts/#Inter, Segoe UI Variable Text, Segoe UI");
    /// <summary>The cut for big type (SF switches to Display at 20 pt).</summary>
    public static readonly FontFamily Display = new(Here, "./Assets/Fonts/#Inter Display, Segoe UI Variable Display, Segoe UI");
    public static readonly FontFamily Mono = new(Here, "./Assets/Fonts/#Geist Mono, Cascadia Mono, Consolas");
}
