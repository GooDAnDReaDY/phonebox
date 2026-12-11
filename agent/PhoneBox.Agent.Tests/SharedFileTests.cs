using System.Text;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// #1559: Claude Code saves ~/.claude/.credentials.json through a temp file. A reader that holds the file without
/// FileShare.Delete makes Windows refuse to delete it (EBUSY in Node and Bun), so a save that removes the old file
/// before moving the new one into place fails and the renewed token stays in the temp file. A plain rename over an open
/// file fails on Windows whatever the reader shares, so that case is not asserted here.
/// </summary>
public sealed class SharedFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-shared-file-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private (string Path, string Tmp) Credentials()
    {
        var path = Path.Combine(_dir, ".credentials.json");
        File.WriteAllText(path, """{"claudeAiOauth":{"refreshToken":"old"}}""");
        var tmp = path + ".tmp.1234";
        File.WriteAllText(tmp, """{"claudeAiOauth":{"refreshToken":"new"}}""");
        return (path, tmp);
    }

    [Fact]
    public void TheOwnerCanDeleteAndReplaceTheFileWhileItIsBeingRead()
    {
        var (path, tmp) = Credentials();
        using (var reading = SharedFile.OpenRead(path))
        {
            var first = new byte[8];
            reading.ReadExactly(first); // the read is under way when the owner saves

            File.Delete(path);
            File.Move(tmp, path);

            // the open read goes on with the file it opened; the name already holds the new one
            var rest = new StreamReader(reading).ReadToEnd();
            Assert.Equal("""{"claudeAiOauth":{"refreshToken":"old"}}""", Encoding.UTF8.GetString(first) + rest);
            Assert.Contains("\"new\"", SharedFile.ReadAllText(path));
        }
        Assert.False(File.Exists(tmp));
        Assert.Contains("\"new\"", SharedFile.ReadAllText(path));
    }

    [Fact]
    public void AReadWithoutDeleteSharingBlocksTheDeleteOnWindows()
    {
        // the control: without it the test above would pass on Windows for the wrong reason
        if (!OperatingSystem.IsWindows()) return;
        var (path, _) = Credentials();
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Record.Exception(() => File.Delete(path));
            Assert.True(ex is IOException or UnauthorizedAccessException, $"expected the delete to be refused, got {ex?.GetType().Name ?? "no error"}");
        }
        Assert.Contains("\"old\"", File.ReadAllText(path));
    }

    [Fact]
    public async Task TheAsyncReadLeavesTheFileFreeAndMatchesFileReadAllText()
    {
        var (path, tmp) = Credentials();
        Assert.Equal(await File.ReadAllTextAsync(path), await SharedFile.ReadAllTextAsync(path));
        File.Move(tmp, path, overwrite: true); // nothing is left open after the read
        Assert.Contains("\"new\"", await SharedFile.ReadAllTextAsync(path));
    }

    [Fact]
    public void AByteOrderMarkIsDroppedLikeFileReadAllText()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{\"hooks\":{}}\r\nsecond\nthird", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(File.ReadAllText(path), SharedFile.ReadAllText(path));
        Assert.Equal(File.ReadAllLines(path), SharedFile.ReadAllLines(path));
        Assert.Equal(File.ReadAllBytes(path), SharedFile.ReadAllBytes(path));
        Assert.StartsWith("{", SharedFile.ReadAllText(path));
    }

    [Fact]
    public void ReadAllBytesReadsTheLengthSeenAtTheStartLikeFileReadAllBytes()
    {
        // a file that got shorter while it was read: File.ReadAllBytes throws instead of returning a short array
        Assert.Throws<EndOfStreamException>(() => SharedFile.ReadAllBytes(new LengthOf(10, [1, 2, 3])));
        // one that grew: the bytes up to the length seen first
        Assert.Equal([1, 2], SharedFile.ReadAllBytes(new LengthOf(2, [1, 2, 3])));
        // no length (a /proc file): read to the end
        Assert.Equal([1, 2, 3], SharedFile.ReadAllBytes(new LengthOf(0, [1, 2, 3])));
    }

    /// <summary>A stream whose length is what the file said when it was opened, not what it holds now.</summary>
    private sealed class LengthOf(long length, byte[] bytes) : MemoryStream(bytes)
    {
        public override long Length => length;
    }

    [Fact]
    public void AMissingFileThrowsLikeFileReadAllText()
    {
        Assert.Throws<FileNotFoundException>(() => SharedFile.ReadAllText(Path.Combine(_dir, "none.json")));
        Assert.Throws<DirectoryNotFoundException>(() => SharedFile.ReadAllText(Path.Combine(_dir, "no", "none.json")));
    }
}

public sealed class SharedFileTextCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-shared-cache-").FullName;
    private string File1 => Path.Combine(_dir, ".credentials.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Save(string text, DateTime writtenUtc)
    {
        File.WriteAllText(File1, text);
        File.SetLastWriteTimeUtc(File1, writtenUtc);
    }

    [Fact]
    public async Task AnUnchangedFileIsNotOpenedAndAChangedOneIsReadAgain()
    {
        var cache = new SharedFileTextCache();
        Save("token-1", DateTime.UtcNow.AddMinutes(-10));
        Assert.Equal("token-1", await cache.ReadAllTextAsync(File1));
        Assert.Equal("token-1", await cache.ReadAllTextAsync(File1));
        Assert.Equal(1, cache.Opens);

        Save("token-2", DateTime.UtcNow.AddMinutes(-5)); // same length, new time
        Assert.Equal("token-2", await cache.ReadAllTextAsync(File1));
        Assert.Equal(2, cache.Opens);

        Save("token-22", DateTime.UtcNow.AddMinutes(-5)); // same time, new length
        Assert.Equal("token-22", await cache.ReadAllTextAsync(File1));
        Assert.Equal(3, cache.Opens);
    }

    [Fact]
    public async Task ARememberedTextIsUsedForAtMostMaxAge()
    {
        // a save that keeps both the time and the length is still read within MaxAge
        var now = DateTime.UtcNow;
        var cache = new SharedFileTextCache { UtcNow = () => now };
        var written = now.AddMinutes(-30);
        Save("token-1", written);
        await cache.ReadAllTextAsync(File1);

        now += SharedFileTextCache.MaxAge - TimeSpan.FromSeconds(1);
        Save("token-2", written);
        Assert.Equal("token-1", await cache.ReadAllTextAsync(File1));
        Assert.Equal(1, cache.Opens);

        now += TimeSpan.FromSeconds(1);
        Assert.Equal("token-2", await cache.ReadAllTextAsync(File1));
        Assert.Equal(2, cache.Opens);

        now -= TimeSpan.FromMinutes(1); // a clock set back reads again as well
        await cache.ReadAllTextAsync(File1);
        Assert.Equal(3, cache.Opens);
    }

    [Fact]
    public async Task AFileWrittenJustNowIsReadEachTime()
    {
        // a coarse timestamp could hide a second save of the same length within the same tick
        var cache = new SharedFileTextCache();
        Save("token-1", DateTime.UtcNow);
        await cache.ReadAllTextAsync(File1);
        await cache.ReadAllTextAsync(File1);
        Assert.Equal(2, cache.Opens);
    }

    [Fact]
    public async Task AMissingFileThrowsAndIsForgotten()
    {
        var cache = new SharedFileTextCache();
        Save("token-1", DateTime.UtcNow.AddMinutes(-10));
        await cache.ReadAllTextAsync(File1);
        File.Delete(File1);
        await Assert.ThrowsAsync<FileNotFoundException>(() => cache.ReadAllTextAsync(File1));
        Save("token-1", DateTime.UtcNow.AddMinutes(-10)); // back with the same time and length: read, not remembered
        Assert.Equal("token-1", await cache.ReadAllTextAsync(File1));
        Assert.Equal(3, cache.Opens); // the failed read tried the file too
    }

    [Fact]
    public async Task AMissingFolderThrowsDirectoryNotFoundLikeTheSharedRead()
    {
        var cache = new SharedFileTextCache();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => cache.ReadAllTextAsync(Path.Combine(_dir, "no", ".credentials.json")));
    }

    [Fact]
    public async Task ACancelledReadThrowsEvenWithARememberedText()
    {
        var cache = new SharedFileTextCache();
        Save("token-1", DateTime.UtcNow.AddMinutes(-10));
        await cache.ReadAllTextAsync(File1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ReadAllTextAsync(File1, new CancellationToken(canceled: true)));
        Assert.Equal(1, cache.Opens);
    }
}
