using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// Reads files that another program owns and rewrites (Claude Code's sign-in and settings, other tools' config and
/// session files). They are opened with FileShare.ReadWrite | FileShare.Delete and closed as soon as they are read, so
/// the owner can still write or delete the file, and move a new one into its place, while PhoneBox reads it.
/// File.ReadAllText shares Read only: on Windows the owner's delete then fails while the file is open, and a save
/// through a temp file can leave Claude Code's renewed token behind in that temp file (#1559). A plain rename over a
/// file that is open still fails on Windows whatever the reader shares, so reads stay short as well.
/// The exceptions are those of File.ReadAllText: FileNotFoundException,
/// DirectoryNotFoundException, IOException, UnauthorizedAccessException.
/// </summary>
internal static class SharedFile
{
    internal const FileShare Share = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>Opens the file for reading without stopping its owner from writing, deleting, or replacing it.</summary>
    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, Share);

    /// <summary>Like File.ReadAllText: UTF-8, with a byte order mark detected and dropped.</summary>
    internal static string ReadAllText(string path)
    {
        using var fs = OpenRead(path);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Like File.ReadAllTextAsync: UTF-8, with a byte order mark detected and dropped.</summary>
    internal static async Task<string> ReadAllTextAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, Share, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>Like File.ReadAllBytes.</summary>
    internal static byte[] ReadAllBytes(string path)
    {
        using var fs = OpenRead(path);
        return ReadAllBytes(fs);
    }

    /// <summary>
    /// Like File.ReadAllBytes: the length seen at the start is read, so a file that grows meanwhile gives that many bytes
    /// and one that got shorter throws EndOfStreamException. A stream with no length (a /proc file) is read to its end.
    /// </summary>
    internal static byte[] ReadAllBytes(Stream stream)
    {
        var length = stream.CanSeek ? stream.Length : 0;
        if (length > Array.MaxLength) throw new IOException($"The file is larger than {Array.MaxLength} bytes.");
        if (length == 0)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Like File.ReadAllLines: lines split on \r\n, \n or \r.</summary>
    internal static string[] ReadAllLines(string path)
    {
        using var fs = OpenRead(path);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return [.. lines];
    }
}

/// <summary>
/// The last text read from each file, kept with the file's last write time and length. A read whose file still has
/// both answers from memory without opening it, so a file checked on a timer is not held open each time its owner may
/// be saving it: on Windows even FileShare.Delete does not let the owner rename a new file over one that is open
/// (#1559). The time and length come from metadata calls that hold no handle; any save changes the time, so a new
/// sign-in is read on the next check. A file that changes between those calls and the read is read again next time.
/// A file written in the last few seconds is not remembered: timestamps can be coarse (a few milliseconds on Linux, two
/// seconds on FAT), and a second save of the same length within one tick would otherwise go unseen. A remembered text
/// is used for at most 10 minutes, so a save that kept both the time and the length (a restored backup, a tool that
/// sets the time back) is read within that time.
/// </summary>
internal sealed class SharedFileTextCache
{
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTime Written, long Length, DateTime ReadAt, string Text)> _texts = new(StringComparer.Ordinal);

    /// <summary>How many times a file was opened: a hook for tests.</summary>
    internal int Opens;

    /// <summary>The clock for MaxAge and the settled check: a hook for tests.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>Like SharedFile.ReadAllTextAsync, with the same exceptions, but an unchanged file is not opened.</summary>
    internal async Task<string> ReadAllTextAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); // a remembered text is no reason to finish a cancelled read
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            // forgotten, and the read itself says why (no file, no folder, no access), or reads one that just appeared
            lock (_gate) _texts.Remove(path);
            Interlocked.Increment(ref Opens);
            return await SharedFile.ReadAllTextAsync(path, ct);
        }
        var key = (info.LastWriteTimeUtc, info.Length);
        var now = UtcNow();
        lock (_gate)
            if (_texts.TryGetValue(path, out var known) && (known.Written, known.Length) == key
                && now >= known.ReadAt && now - known.ReadAt < MaxAge) // a clock set back reads again too
                return known.Text;
        var readAt = now;
        Interlocked.Increment(ref Opens);
        var text = await SharedFile.ReadAllTextAsync(path, ct);
        lock (_gate)
        {
            if (readAt - key.LastWriteTimeUtc > Settled) _texts[path] = (key.LastWriteTimeUtc, key.Length, readAt, text);
            else _texts.Remove(path);
        }
        return text;
    }
}
