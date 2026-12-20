using System.Text.Json;

namespace DiskMap.Core;

/// <summary>
/// The start and the end of a session file, never the whole of it (issue #62;
/// Mac: TranscriptEnds.swift). Transcripts grow to gigabytes, and a project
/// folder and a title sit in the first or last few lines. At most 128 KB of one
/// file is read. Links, folders and cloud files that aren't downloaded are not
/// opened (reading one would start a download). Opened with full sharing, so a
/// running app isn't blocked.
/// </summary>
internal sealed class TranscriptEnds
{
    public const int Window = 65_536;

    /// <summary>Complete lines from the start, and from the end when the file is longer than one window.</summary>
    public List<byte[]> Head { get; } = [];
    public List<byte[]> Tail { get; } = [];
    public long Size { get; }
    public DateTime ModifiedUtc { get; }

    private TranscriptEnds(FileStream file, DateTime modifiedUtc)
    {
        Size = file.Length;
        ModifiedUtc = modifiedUtc;
        if (Size == 0) return;
        var first = Read(file, 0);
        AddLines(Head, first, startsAtLine: true, endsAtLine: first.Length >= Size);
        if (Size <= Window) return;
        // The two windows never overlap, so no line is seen twice.
        long start = Math.Max(Window, Size - Window);
        AddLines(Tail, Read(file, start), startsAtLine: false, endsAtLine: true);
    }

    public static TranscriptEnds? Open(string path)
    {
        try
        {
            using var file = OpenShared(path);
            return file is null ? null : new TranscriptEnds(file, File.GetLastWriteTimeUtc(path));
        }
        catch { return null; }
    }

    /// <summary>The file opened for reading beside whoever is using it; null for a link, a folder or a cloud placeholder.</summary>
    public static FileStream? OpenShared(string path)
    {
        const FileAttributes notHere = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
            | (FileAttributes)Native.Win32.FILE_ATTRIBUTE_RECALL_ON_OPEN | (FileAttributes)Native.Win32.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;
        if ((File.GetAttributes(path) & notHere) != 0) return null;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
    }

    private static byte[] Read(FileStream file, long offset)
    {
        var data = new byte[Window];
        file.Position = offset;
        int got = file.ReadAtLeast(data, Window, throwOnEndOfStream: false);
        return got == Window ? data : data[..got];
    }

    private static void AddLines(List<byte[]> into, byte[] data, bool startsAtLine, bool endsAtLine)
    {
        int at = 0;
        if (!startsAtLine)
        {
            int cut = Array.IndexOf(data, (byte)'\n');
            if (cut < 0) return;
            at = cut + 1;
        }
        while (at < data.Length)
        {
            int end = Array.IndexOf(data, (byte)'\n', at);
            if (end < 0)
            {
                if (endsAtLine) into.Add(data[at..]);
                return;
            }
            if (end > at) into.Add(data[at..end]);
            at = end + 1;
        }
    }

    /// <summary>A line as a JSON object, or null for anything else.</summary>
    public static JsonElement? Object(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch { return null; }
    }

    /// <summary>Lines that mention <paramref name="text"/>, so only those need parsing.</summary>
    public static bool Mentions(ReadOnlySpan<byte> line, ReadOnlySpan<byte> text) => line.IndexOf(text) >= 0;
}

internal static class JsonReading
{
    public static string? Text(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    public static JsonElement? Child(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
}
