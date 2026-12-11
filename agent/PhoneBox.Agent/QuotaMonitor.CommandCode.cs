namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>The Command Code app's state file (read only). Tests point it at a file of their own.</summary>
    internal string CommandCodeStatePath { get; init; } = CommandCodeQuota.DefaultStatePath;

    private volatile QuotaProvider? _commandCode;
    private long _commandCodeNextAt;

    /// <summary>How often the app's state file is read. The app refreshes it itself, so this only has to keep up.</summary>
    internal const long CommandCodeIntervalMs = 60_000;

    /// <summary>Command Code is read only while an enabled page shows Command Code quotas.</summary>
    internal bool IsCommandCodeEnabled() => config is null || config.Get().ShowCommandCodeQuota();

    /// <summary>
    /// One pass of the usage loop for Command Code. The account summary is a file on this computer and nothing is sent
    /// anywhere: it is read as the app wrote it.
    /// </summary>
    internal async Task CommandCodeTickAsync(long nowMs, CancellationToken ct)
    {
        if (!IsCommandCodeEnabled())
        {
            _commandCode = null;
            // Turned off: the next read is due at once, so turning it back on shows the account without waiting a minute.
            _commandCodeNextAt = 0;
            return;
        }
        if (nowMs < _commandCodeNextAt) return;
        _commandCodeNextAt = nowMs + CommandCodeIntervalMs;

        string? json = null;
        long written = 0;
        try
        {
            if (File.Exists(CommandCodeStatePath))
            {
                json = await File.ReadAllTextAsync(CommandCodeStatePath, ct);
                written = new DateTimeOffset(File.GetLastWriteTimeUtc(CommandCodeStatePath)).ToUnixTimeMilliseconds();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the app may be writing the file; the next pass reads it
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            _commandCode = KeepCommandCode("Command Code is not installed here, or has not run yet");
            return;
        }
        if (CommandCodeQuota.Parse(json) is not { } reading)
        {
            _commandCode = KeepCommandCode("Command Code wrote an account summary this version doesn't recognize");
            return;
        }
        _commandCode = new QuotaProvider("commandcode", "Command Code", reading.Plan ?? "Command Code",
            reading.Limits, reading.Extra, reading.FetchedAt > 0 ? reading.FetchedAt : written, null);
    }

    /// <summary>
    /// The last good reading stays on the card with the error beside it; with none, a card with only the error.
    /// </summary>
    private QuotaProvider KeepCommandCode(string error) =>
        _commandCode is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("commandcode", "Command Code", "Command Code", [], null, null, error);
}
