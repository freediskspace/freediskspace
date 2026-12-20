using System.Diagnostics;
using DiskMap.Core.Native;

namespace DiskMap.Core.Tests;

/// <summary>
/// Where a quick rescan spends its time on a real drive. Opt-in, as administrator: FREEDISK_SPEED=&lt;file&gt;,
/// DISKMAP_STATE_DIR=&lt;a folder of its own&gt; and <c>dotnet test --filter RescanStepsOnThisPc</c>. Only times and counts.
/// </summary>
public class RescanSpeedTests
{
    [Fact]
    public async Task RescanStepsOnThisPc()
    {
        if (Environment.GetEnvironmentVariable("FREEDISK_SPEED") is not { Length: > 0 } output) return;
        Assert.NotNull(Environment.GetEnvironmentVariable(UserFolders.StateVariable));
        const string root = @"C:\";
        var lines = new List<string>();
        var watch = Stopwatch.StartNew();
        void step(string name) { lines.Add($"{name}: {watch.ElapsedMilliseconds:N0} ms"); File.WriteAllLines(output, lines); watch.Restart(); }

        var first = await new ScanEngine().ScanAsync(root, null, CancellationToken.None, false);
        step($"full scan ({first.Backend}, {first.ItemCount:N0} items)");
        ScanCache.WaitForPendingSaves();
        step("saving it");
        await Task.Delay(TimeSpan.FromSeconds(60));
        watch.Restart();
        var baseline = ScanCache.Load(root)!;
        step("reading the saved scan");
        Assert.True(Win32.EnableBackupPrivileges());
        using var volume = MftScanner.OpenVolume(@"\\?\C:");
        Assert.True(MftScanner.GetVolumeData(volume, out var data));
        var geometry = MftScanner.GeometryOf(data)!.Value;
        var extents = MftScanner.ReadMftExtents(volume, geometry.RecordSize, geometry.ClusterSize, data.MftStartLcn, data.MftValidDataLength)!;
        step("layout");
        var changes = UsnJournal.ReadAll(volume, baseline.Marker, CancellationToken.None)!;
        var changed = changes.Entries.Select(e => e.Frn).ToHashSet();
        step($"journal ({changed.Count:N0} changed files)");
        foreach (long frn in changed) MftScanner.ReadRecordAt(volume, extents, geometry.RecordSize, geometry.ClusterSize, frn);
        step("their records, one at a time");
        Parallel.ForEach(changed, new ParallelOptions { MaxDegreeOfParallelism = 12 }, () => MftScanner.OpenVolume(@"\\?\C:"),
            (frn, _, own) => { MftScanner.ReadRecordAt(own, extents, geometry.RecordSize, geometry.ClusterSize, frn); return own; }, own => own.Dispose());
        step("their records, twelve at a time");
        var again = await new ScanEngine().ScanAsync(root, null, CancellationToken.None, false);
        step($"the whole rescan ({again.Backend}, {again.ChangedRecords:N0} changed)");
        ScanCache.WaitForPendingSaves();
        GC.Collect();
        lines.Add($"live objects {GC.GetTotalMemory(true) / 1_000_000:N0} MB with two trees");
        File.WriteAllLines(output, lines);
        GC.KeepAlive(first); GC.KeepAlive(baseline);
    }
}
