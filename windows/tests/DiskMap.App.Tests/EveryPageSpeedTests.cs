using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DiskMap.App.Pages;
using DiskMap.Core;

namespace DiskMap.App.Tests;

/// <summary>
/// How fast every page is on a real drive: the time until it stops changing, and the longest moment
/// in which the window would not have answered a click. Opt-in, because it needs a process of its own
/// and minutes: FREEDISK_SPEED=&lt;file&gt;, FREEDISK_SPEED_ROOT=&lt;folder or drive&gt; and
/// <c>dotnet test --filter EveryPageOnThisPc</c>. Only times are written, never a name or a path.
/// </summary>
public class EveryPageSpeedTests
{
    [Fact]
    public void EveryPageOnThisPc()
    {
        if (Environment.GetEnvironmentVariable("FREEDISK_SPEED") is not { Length: > 0 } output) return;
        string root = Environment.GetEnvironmentVariable("FREEDISK_SPEED_ROOT") is { Length: > 0 } r ? r : @"C:\";
        File.WriteAllText(output, "");
        ExceptionDispatchInfo? failure = null;
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try { Run(root, line => File.AppendAllText(output, line + "\n"), Path.GetDirectoryName(Path.GetFullPath(output))!); }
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
        Assert.True(done.Wait(TimeSpan.FromMinutes(20)), "never finished");
        failure?.Throw();
    }

    private static void Run(string root, Action<string> log, string folder)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Pump(TimeSpan.FromSeconds(1));   // startup first: an administrator's drops every DISKMAP_ switch
        app.Resources = new ResourceDictionary();
        app.InitializeComponent();
        // Never the real settings, history or scan cache of whoever runs this.
        string state = Path.Combine(folder, "speed-state");
        Environment.SetEnvironmentVariable("DISKMAP_STATE_DIR", state);
        Assert.Equal(state, UserFolders.StateDirectory, ignoreCase: true);
        App.ApplyTheme(true);
        using var beat = new Heartbeat(Dispatcher.CurrentDispatcher);
        var model = ScanModel.Shared;

        void scan(string name, Func<Task> work)
        {
            beat.Reset();
            var watch = Stopwatch.StartNew();
            var task = work();
            while (!task.IsCompleted) Pump(TimeSpan.FromMilliseconds(20));
            task.GetAwaiter().GetResult();
            log($"{name}: {watch.ElapsedMilliseconds:N0} ms, longest freeze {beat.Worst:N0} ms, memory {Memory():N0} MB");
        }
        scan("scan", () => model.ScanAsync(root));
        Pump(TimeSpan.FromSeconds(5));
        log($"items {model.Tree!.Count:N0}");

        (string, Func<FrameworkElement>)[] pages =
        [
            ("Overview", () => new OverviewPage()), ("Clean up", () => new CleanUpPage()), ("Explore map", () => new ExplorePage()),
            ("Biggest files", () => new BiggestFilesExplorePage()), ("Biggest folders", () => new BiggestFoldersExplorePage()), ("Find", () => new FindExplorePage()),
            ("Forgotten files", () => new ForgottenExplorePage()), ("Developer", () => new DeveloperBoardPage()), ("AI apps", () => new AiAppsPage()),
            ("Duplicates (not started)", () => new DuplicatesBoardPage()), ("Applications", () => new AppsBoardPage()), ("What changed", () => new WhatChangedPage()),
            ("History", () => new HistoryPage()), ("Caches", () => new CleanCachesPage()), ("Old downloads", () => new CleanDownloadsPage()), ("Large media", () => new CleanMediaPage()),
            ("Overview again", () => new OverviewPage()), ("Clean up again", () => new CleanUpPage()), ("Explore map again", () => new ExplorePage()),
            ("Large media again", () => new CleanMediaPage()), ("Developer again", () => new DeveloperBoardPage()), ("AI apps again", () => new AiAppsPage()),
        ];
        foreach (var (name, make) in pages) Measure(name, make, beat, log);
        scan("rescan", model.RescanAsync);
        beat.Reset();
        Pump(TimeSpan.FromSeconds(20));
        log($"longest freeze in the 20 s after it {beat.Worst:N0} ms");
        log($"memory 20 s after the rescan {Memory():N0} MB, live objects {GC.GetTotalMemory(false) / 1_000_000:N0} MB");
        app.Shutdown();
    }

    private static long Memory() { using var me = Process.GetCurrentProcess(); return me.PrivateMemorySize64 / 1_000_000; }

    /// <summary>Settled: what the page says hasn't changed for two seconds.</summary>
    private static void Measure(string name, Func<FrameworkElement> make, Heartbeat beat, Action<string> log)
    {
        beat.Reset();
        var watch = Stopwatch.StartNew();
        try
        {
            var page = make();
            page.Width = 1440;
            page.Height = 900;
            using var window = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("speed", 1440, 900)
                { PositionX = -10_000, PositionY = 0, WindowStyle = unchecked((int)0x90000000) }) { RootVisual = page };
            page.UpdateLayout();
            long first = watch.ElapsedMilliseconds, changed = first;
            int seen = 0;
            while (watch.ElapsedMilliseconds - changed < 2_000 && watch.Elapsed < TimeSpan.FromSeconds(90))
            {
                Pump(TimeSpan.FromMilliseconds(50));
                var hash = new HashCode();
                foreach (string text in Texts(page)) hash.Add(text);
                int now = hash.ToHashCode();
                if (now != seen) { seen = now; changed = watch.ElapsedMilliseconds; }
            }
            long opening = beat.Worst;
            // A click or an arrow key on a list only changes the selection.
            beat.Reset();
            ScanModel.Shared.Select(1);
            Pump(TimeSpan.FromMilliseconds(700));
            log($"{name}: first picture {first:N0} ms, complete {changed:N0} ms, longest freeze {opening:N0} ms, freeze on a selection {beat.Worst:N0} ms");
            ScanModel.Shared.Select(2);
        }
        catch (Exception ex) { log($"{name}: FAILED {ex.GetType().Name} {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); }
    }

    private static IEnumerable<string> Texts(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock { Text.Length: > 0 } text) yield return text.Text;
            foreach (string deeper in Texts(child)) yield return deeper;
        }
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    /// <summary>Asks the window's thread for an answer again and again, as a click would, and keeps the slowest.</summary>
    private sealed class Heartbeat : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private long _worst;
        public long Worst => Interlocked.Read(ref _worst);
        public void Reset() => Interlocked.Exchange(ref _worst, 0);
        public Heartbeat(Dispatcher dispatcher) => new Thread(() =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var asked = Stopwatch.StartNew();
                using var answered = new ManualResetEventSlim();
                var signal = answered;
                dispatcher.BeginInvoke(DispatcherPriority.Input, () => { try { signal.Set(); } catch (ObjectDisposedException) { } });
                while (!answered.Wait(20)) if (_stop.IsCancellationRequested) return;
                long took = asked.ElapsedMilliseconds;
                if (took > Interlocked.Read(ref _worst)) Interlocked.Exchange(ref _worst, took);
                Thread.Sleep(5);
            }
        }) { IsBackground = true }.Start();
        public void Dispose() => _stop.Cancel();
    }
}
