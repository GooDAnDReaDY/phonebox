using System.Net;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>A pull request as the phone gets it: the repository, its number, title, author, whether it is a draft, its CI state and when it changed.</summary>
public sealed record GiteaPr(string Repo, int Number, string Title, string? Author, bool Draft, string? Ci, long Updated);

/// <summary>An unread Gitea notification: what it is about and when it changed.</summary>
public sealed record GiteaNote(string Repo, string Title, string Type, long Updated);

/// <summary>
/// The Gitea widget's answer: the account, the number of unread notifications, the pull requests waiting for the user's
/// review, the user's own open pull requests and when they were read. The notification titles are only there while a
/// widget asks for them: they can name a private repository.
/// </summary>
public sealed record GiteaSnapshot(string? User, int Notifications, IReadOnlyList<GiteaPr> ReviewRequests,
    IReadOnlyList<GiteaPr> MyPrs, long? UpdatedAt, string? Error)
{
    /// <summary>The newest unread notifications themselves (the bell only counts them).</summary>
    public IReadOnlyList<GiteaNote> NotificationItems { get; init; } = [];
}

/// <summary>An error from Gitea itself, with a message the phone can show and no secret in it.</summary>
internal sealed class GiteaErrorException(string message, bool auth = false) : Exception(message)
{
    /// <summary>Gitea refused the token: nothing is asked until the token changes.</summary>
    public bool Auth { get; } = auth;
}

/// <summary>
/// Reads the user's own Gitea server, read-only, with the access token in Settings › General › Gitea: only while a Gitea
/// widget is on an enabled page, every <see cref="PollEvery"/>, one reading however many phones ask. Four requests a
/// reading (the account, the two pull request lists, the unread notifications) and two more for each pull request whose CI
/// state is wanted. Nothing is created, changed or commented on. Everything stays in memory; a phone request only reads
/// the last snapshot.
/// </summary>
public sealed class GiteaMonitor : BackgroundService
{
    internal const string WidgetType = "gitea";
    /// <summary>How many pull requests each list may hold.</summary>
    internal const int MaxPrs = 8;
    /// <summary>How many unread notifications the phone may see.</summary>
    internal const int MaxNotes = 12;
    /// <summary>How many pull requests get a CI state: each one costs two more requests.</summary>
    internal const int MaxCi = 4;
    internal static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(5);

    private sealed record Published(GiteaSnapshot Value, string? Account, IReadOnlyList<GiteaNote>? Notes = null);

    private readonly ConfigStore _config;
    private readonly ILogger<GiteaMonitor> _log;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private volatile Published _published = new(Empty(null), null);
    private string? _account;
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    private int _failures;
    private volatile bool _rejected; // Gitea refused the token: no call until it changes or Gitea is off and on

    public GiteaMonitor(ConfigStore config, ILogger<GiteaMonitor> log)
        : this(config, log, new HttpClientHandler { AllowAutoRedirect = false }, TimeProvider.System) { }

    /// <summary>No redirects: the token goes to the server the user named and nowhere else.</summary>
    internal GiteaMonitor(ConfigStore config, ILogger<GiteaMonitor> log, HttpMessageHandler handler, TimeProvider time)
    {
        _config = config;
        _log = log;
        _time = time;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
    }

    internal static GiteaSnapshot Empty(string? error) => new(null, 0, [], [], null, error);

    /// <summary>A Gitea widget on an enabled page.</summary>
    internal static bool Wanted(AgentConfig c) =>
        c.Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType);

    /// <summary>A Gitea widget on an enabled page has "List the unread notifications" on (off by default).</summary>
    internal static bool NotesWanted(AgentConfig c) =>
        c.Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType && w.Bool("notifications") == true);

    private static string AccountOf(AgentConfig c) => (c.Gitea.Host ?? "") + ":" + (c.Gitea.Token ?? "");

    private static bool IsActive(AgentConfig c, string account) => c.Gitea.Enabled && Wanted(c) && AccountOf(c) == account;

    /// <summary>The cached snapshot for the phone; never calls Gitea. Empty while Gitea is off or unused, or after the address or token changed.</summary>
    public GiteaSnapshot Snapshot()
    {
        var c = _config.Get();
        var published = _published;
        if (!c.Gitea.Enabled || !Wanted(c) || published.Account != AccountOf(c)) return Empty(null);
        // the notification titles only travel while a widget asks for them
        return NotesWanted(c) ? published.Value : published.Value with { NotificationItems = [] };
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Tick(ct);
            try { await Task.Delay(TimeSpan.FromSeconds(5), _time, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One turn of the loop: start, stop or switch server, and read when a reading is due.</summary>
    internal async Task Tick(CancellationToken ct)
    {
        var c = _config.Get();
        if (!c.Gitea.Enabled || !Wanted(c))
        {
            Reset(null);
            return;
        }
        var account = AccountOf(c);
        if (account != _account) Reset(account);
        if (c.Gitea.Host is not { } host || !GiteaConfig.ValidToken(c.Gitea.Token))
        {
            _published = new(Empty(c.Gitea.Host is null || c.Gitea.Token is null
                ? "Paste your Gitea server address and access token in Settings › General › Gitea."
                : "The Gitea address or access token does not look right. See docs/GITEA.md."), account);
            return;
        }
        if (_rejected || _time.GetUtcNow() < _nextPoll) return;
        try
        {
            var notes = NotesWanted(_config.Get());
            var snapshot = await Read(host, c.Gitea.Token!, notes, ct);
            // Gitea was turned off, or the token changed, while it read: the next turn starts over
            if (!IsActive(_config.Get(), account)) return;
            var end = _time.GetUtcNow();
            _published = new(snapshot with { UpdatedAt = end.ToUnixTimeMilliseconds() }, account, snapshot.NotificationItems);
            _failures = 0;
            _nextPoll = end + PollEvery;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (!IsActive(_config.Get(), account)) return;
            var end = _time.GetUtcNow();
            if (ex is GiteaErrorException { Auth: true })
            {
                Reset(account); // the pull requests leave the phone
                _rejected = true;
            }
            _failures++;
            _nextPoll = end + SteamMonitor.RateLimitDelay(_failures, null);
            var message = UserError(ex);
            var kept = _published.Account == account ? _published.Value : Empty(null);
            _published = new(kept with { Error = message }, account, _published.Account == account ? _published.Notes : null);
            _log.LogInformation("gitea: {Msg}", message); // never the address or the token
        }
    }

    private void Reset(string? account)
    {
        _account = account;
        _rejected = false;
        _failures = 0;
        _nextPoll = DateTimeOffset.MinValue;
        _published = new(Empty(null), account);
    }

    /// <summary>One reading: the account, the pull requests waiting for a review, the user's own open pull requests and the unread notifications.</summary>
    private async Task<GiteaSnapshot> Read(string host, string token, bool withNotes, CancellationToken ct)
    {
        var (user, _) = await Get("/api/v1/user", host, token, ct);
        string? login = null;
        using (user) login = Str(user.RootElement, "login");

        var reviews = await Search(host, token, "state=open&type=pulls&review_requested=true", ct);
        // Gitea's issue search has no created_by parameter, so the answer is checked here: only the pull requests the
        // signed-in user wrote are "my" ones.
        List<GiteaPr> mine = login is null ? [] : await Search(host, token, "state=open&type=pulls&created=true", ct, login);

        var (list, total) = await Get("/api/v1/notifications?status-types=unread&page=1&limit=1", host, token, ct);
        int notifications;
        using (list) notifications = total >= 0 ? (int)Math.Min(total, int.MaxValue) : list.RootElement.GetArrayLength();

        IReadOnlyList<GiteaNote> notes = [];
        if (withNotes)
        {
            var (threads, _) = await Get("/api/v1/notifications?status-types=unread&page=1&limit=" + MaxNotes, host, token, ct);
            using (threads) notes = ParseNotes(threads.RootElement);
        }

        // the CI state of the newest of the user's own pull requests: two more requests each, and a failure there is
        // only a blank icon. The budget goes to the user's own pull requests, the ones whose CI they watch.
        var cis = new Dictionary<(string Repo, int Number), string>();
        foreach (var pr in mine.Take(MaxCi))
            if (await CiState(host, token, pr, ct) is { } ci) cis[(pr.Repo, pr.Number)] = ci;
        reviews = reviews.Select(pr => cis.TryGetValue((pr.Repo, pr.Number), out var ci) ? pr with { Ci = ci } : pr).ToList();
        mine = mine.Select(pr => cis.TryGetValue((pr.Repo, pr.Number), out var ci) ? pr with { Ci = ci } : pr).ToList();

        return new GiteaSnapshot(login, notifications, reviews, mine, null, null) { NotificationItems = notes };
    }

    /// <summary>The pull requests a search returns, newest first.</summary>
    /// <param name="onlyAuthor">When given, only the pull requests of that user are returned: the server's answer is
    /// checked, because the search itself cannot ask for "mine".</param>
    private async Task<List<GiteaPr>> Search(string host, string token, string query, CancellationToken ct, string? onlyAuthor = null)
    {
        var (doc, _) = await Get("/api/v1/repos/issues/search?" + query + "&page=1&limit=" + MaxPrs, host, token, ct);
        using (doc)
        {
            var list = new List<GiteaPr>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (list.Count >= MaxPrs) break;
                var pr = Pr(item);
                if (pr is null) continue;
                if (onlyAuthor is not null && !string.Equals(pr.Author, onlyAuthor, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(pr);
            }
            return list;
        }
    }

    /// <summary>A pull request as the phone gets it, or null when the answer is not one.</summary>
    internal static GiteaPr? Pr(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number) return null;
        var repo = item.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "full_name") : null;
        if (repo is null || repo.Length == 0) return null;
        var draft = item.TryGetProperty("pull_request", out var pull) && pull.ValueKind == JsonValueKind.Object && pull.TryGetProperty("draft", out var d)
            && d.ValueKind == JsonValueKind.True;
        var author = item.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? Str(u, "login") : null;
        return new GiteaPr(repo, number.GetInt32(), Str(item, "title") ?? "", author, draft, null,
            DateTimeOffset.TryParse(Str(item, "updated_at"), out var when) ? when.ToUnixTimeMilliseconds() : 0);
    }

    /// <summary>The unread notifications as widget rows.</summary>
    internal static List<GiteaNote> ParseNotes(JsonElement list)
    {
        var notes = new List<GiteaNote>();
        if (list.ValueKind != JsonValueKind.Array) return notes;
        foreach (var n in list.EnumerateArray())
        {
            if (notes.Count >= MaxNotes) break;
            if (n.ValueKind != JsonValueKind.Object) continue;
            var subject = n.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
            var repo = n.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "full_name") ?? "" : "";
            notes.Add(new GiteaNote(repo, subject.ValueKind == JsonValueKind.Object ? Str(subject, "title") ?? "" : "",
                subject.ValueKind == JsonValueKind.Object ? Str(subject, "type") ?? "" : "",
                DateTimeOffset.TryParse(Str(n, "updated_at"), out var when) ? when.ToUnixTimeMilliseconds() : 0));
        }
        return notes;
    }

    /// <summary>
    /// The CI state of a pull request: the pull request gives the head commit, the commit's status the state. Gitea's
    /// names are the ones the GitHub widget uses, so the phone shows them the same way.
    /// </summary>
    private async Task<string?> CiState(string host, string token, GiteaPr pr, CancellationToken ct)
    {
        try
        {
            var (pull, _) = await Get("/api/v1/repos/" + Repo(pr.Repo) + "/pulls/" + pr.Number, host, token, ct);
            string? sha;
            using (pull)
            {
                if (pull.RootElement.ValueKind != JsonValueKind.Object) return null;
                sha = pull.RootElement.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object ? Str(head, "sha") : null;
            }
            if (string.IsNullOrEmpty(sha)) return null;
            var (status, _) = await Get("/api/v1/repos/" + Repo(pr.Repo) + "/commits/" + sha + "/status", host, token, ct);
            using (status)
            {
                if (status.RootElement.ValueKind != JsonValueKind.Object) return null;
                return CiName(Str(status.RootElement, "state"));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (GiteaErrorException ex) when (ex.Auth) { throw; } // a refused token is an error, not a blank icon
        catch { return null; } // a pull request without a CI state shows a blank icon, not an error
    }

    /// <summary>Gitea's own names, as the widget's classes.</summary>
    internal static string? CiName(string? state) => state?.Trim().ToUpperInvariant() switch
    {
        "SUCCESS" => "SUCCESS",
        "FAILURE" => "FAILURE",
        "ERROR" => "ERROR",
        "PENDING" => "PENDING",
        "WARNING" => "WARNING",
        "SKIPPED" => "SKIPPED",
        _ => null,
    };

    /// <summary>The repository's owner and name, ready for an address.</summary>
    private static string Repo(string full) => string.Join("/", full.Split('/').Take(2).Select(Uri.EscapeDataString));

    /// <summary>One GET to Gitea: the answer as JSON, and the number of results the server counted (Gitea's own header).</summary>
    private async Task<(JsonDocument Doc, long Total)> Get(string path, string host, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, host + path);
        // in a header, never in the address: an address can end up in a proxy's or a crash report's log
        request.Headers.TryAddWithoutValidation("Authorization", "token " + token);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http.SendAsync(request, ct);
        long total = -1;
        if (response.Headers.TryGetValues("X-Total-Count", out var counts) && long.TryParse(counts.FirstOrDefault(), out var n)) total = n;
        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new GiteaErrorException("Gitea refused the access token. Make a new one in Gitea (Settings › Applications) and paste it in Settings › General › Gitea.", auth: true);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new GiteaErrorException("Gitea refused the request. The token may not have the read permission.");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GiteaErrorException("Gitea has no answer at that address. Check the server address in Settings › General › Gitea.");
        if (code is >= 300 and < 400)
            throw new GiteaErrorException("Gitea sent the request somewhere else. Use the address the server answers on.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new GiteaErrorException("Gitea is rate limiting requests. The agent will retry automatically.");
        if (!response.IsSuccessStatusCode)
            throw new GiteaErrorException($"Gitea is temporarily unavailable (HTTP {code}).");
        try { return (JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)), total); }
        catch (JsonException) { throw new GiteaErrorException("Gitea returned an unreadable answer."); }
    }

    internal static string UserError(Exception ex) => ex switch
    {
        GiteaErrorException safe => safe.Message,
        HttpRequestException => "Could not reach Gitea. Check the server address and the network, and try again.",
        OperationCanceledException => "Gitea did not respond in time. Try again later.",
        _ => "Could not read Gitea. Check the Gitea settings and try again.",
    };

    private static string? Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
