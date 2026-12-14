namespace PhoneBox.Agent;

/// <summary>
/// The other accounts of the plans that are read with an API key (Z.ai, Ollama Cloud, the MiniMax Token Plan).
/// <para>
/// Each account is read by a monitor of its own (its own key, schedule, back-off and reading), so that one account
/// that is refused or rate limited never stands in for another. Its card is the provider's card with the account's
/// label on it: "Z.ai · work". The widget shows every account of a provider when it is set to that provider, the
/// way it shows every Claude Code account.
/// </para>
/// </summary>
public sealed partial class QuotaMonitor
{
    private readonly Dictionary<string, QuotaMonitor> _extraAccounts = [];
    private volatile IReadOnlyList<QuotaProvider> _extraAccountView = [];

    /// <summary>
    /// One pass of the usage loop for the other accounts. Nothing is asked for a provider that no enabled page
    /// shows, and an account without a key gets a card that says so, like a Claude Code folder without a sign-in.
    /// </summary>
    internal async Task ExtraAccountsTickAsync(IReadOnlyList<QuotaAccount> accounts, long nowMs, CancellationToken ct)
    {
        var view = new List<QuotaProvider>();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in accounts)
        {
            if (!QuotaAccount.Providers.Contains(a.Provider)) continue;
            if (!IsProviderEnabled(a.Provider)) continue;
            // one reader per account, so that a new key or a new label starts a reader of its own
            var key = Fingerprint(a.Provider + "|" + a.Label + "|" + (a.ApiKey ?? ""));
            keep.Add(key);
            if (!_extraAccounts.TryGetValue(key, out var m))
            {
                // each reader asks its own provider with the key of this account
                m = a.Provider switch
                {
                    "zai" => new QuotaMonitor(log) { HttpHandler = HttpHandler, ZaiKeySource = () => a.ApiKey },
                    "ollama" => new QuotaMonitor(log) { HttpHandler = HttpHandler, OllamaKeySource = () => a.ApiKey },
                    "minimax" => new QuotaMonitor(log)
                    {
                        HttpHandler = HttpHandler,
                        MiniMaxKeySource = () => string.IsNullOrWhiteSpace(a.ApiKey)
                            ? null
                            : new MiniMaxQuota.KeyInfo(a.ApiKey.Trim(), false),
                    },
                    _ => new QuotaMonitor(log) { HttpHandler = HttpHandler },
                };
                _extraAccounts[key] = m;
            }
            if (string.IsNullOrWhiteSpace(a.ApiKey))
            {
                // an account without a key is asked nothing: its card says so
                view.Add(new QuotaProvider(a.Provider, QuotaAccount.NameOf(a.Provider), "", [], null, null,
                    "This account has no API key. Add one in Settings › AI quotas & CodexBar.")
                { Id = a.Provider + "@" + a.Label, Name = QuotaAccount.NameOf(a.Provider) + " · " + a.Label });
                continue;
            }
            try { await TickAccountAsync(m, a.Provider, nowMs, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { log.LogWarning("quota ({Provider} {Label}): {Msg}", a.Provider, a.Label, ex.Message); }
            if (AccountReading(m, a.Provider) is not { } reading) continue;
            view.Add(reading with { Id = a.Provider + "@" + a.Label, Name = reading.Name + " · " + a.Label });
        }
        foreach (var gone in _extraAccounts.Keys.Where(k => !keep.Contains(k)).ToList()) _extraAccounts.Remove(gone);
        _extraAccountView = view;
    }

    /// <summary>Asks the provider of this account for its quota.</summary>
    private static Task TickAccountAsync(QuotaMonitor m, string provider, long nowMs, CancellationToken ct) => provider switch
    {
        "zai" => m.ZaiTickAsync(nowMs, ct),
        "ollama" => m.OllamaTickAsync(nowMs, ct),
        "minimax" => m.MiniMaxTickAsync(nowMs, ct),
        _ => Task.CompletedTask,
    };

    /// <summary>The reading of this account's provider, or null when there is none yet.</summary>
    private static QuotaProvider? AccountReading(QuotaMonitor m, string provider) => provider switch
    {
        "zai" => m._zai,
        "ollama" => m._ollama,
        "minimax" => m._minimax,
        _ => null,
    };

    /// <summary>Whether an enabled page shows this provider's quotas: nothing is asked for the others.</summary>
    private bool IsProviderEnabled(string provider) => provider switch
    {
        "zai" => IsZaiEnabled(),
        "ollama" => IsOllamaEnabled(),
        "minimax" => IsMiniMaxEnabled(),
        _ => false,
    };
}