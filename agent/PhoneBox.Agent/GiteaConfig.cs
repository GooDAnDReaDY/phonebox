using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The user's own Gitea server for the Gitea widget (off by default): the server's address and an access token. The token
/// is write-only, like the Slack token: the settings page never gets it back, it never reaches the phone or the log, and
/// it goes only to that server, in a header. The phone gets the pull requests' repository, number, title, author and CI
/// state, never the address, the token or a link.
/// </summary>
public sealed partial class GiteaConfig
{
    /// <summary>The longest address kept.</summary>
    internal const int MaxHost = 300;
    /// <summary>The longest token kept.</summary>
    internal const int MaxToken = 255;

    public bool Enabled { get; set; }
    /// <summary>The server's address, such as https://gitea.example.com. Settings may write it; the phone never gets it.</summary>
    public string? Host { get; set; }
    /// <summary>The access token the user made in Gitea (Settings › Applications). Write-only: Settings may write it but never read it.</summary>
    public string? Token { get; set; }

    /// <summary>Ready to read: on, with an address and a token.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Configured => Enabled && Host is not null && Token is not null;

    // a token goes into a header, so only letters and digits with a few separators are taken; a quote or a comma could
    // never end the header early, and a newline would not be a header at all
    [GeneratedRegex("^[A-Za-z0-9._~+/=-]{20,255}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenShape();

    internal static bool ValidToken(string? token) => token is not null && TokenShape().IsMatch(token);

    /// <summary>
    /// An absolute http or https address with a host, a path allowed (a Gitea under a subfolder), and no user name, query
    /// or fragment; null for anything else.
    /// </summary>
    internal static string? CleanHost(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length is 0 or > MaxHost || t.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0) return null;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        // the token goes to the server in a header: plain http is only for a server on this computer or in the local network
        if (uri.Scheme == Uri.UriSchemeHttp && !LocalAddress(uri.Host)) return null;
        return t.TrimEnd('/');
    }

    /// <summary>Whether the host names this computer or the local network, where plain http is allowed.</summary>
    internal static bool LocalAddress(string host)
    {
        // The trailing dot of a fully written address is trimmed first: without it the address is no IP address any
        // more, and a public one would pass as the local network.
        host = host.TrimEnd('.');
        if (System.Net.IPAddress.TryParse(host, out var ip)) return System.Net.IPAddress.IsLoopback(ip) || FeedHttp.IsPrivate(ip);
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || FeedHttp.IsLocalName(host);
    }

    /// <summary>Trimmed, with an empty address or token as none.</summary>
    internal static GiteaConfig Normalized(GiteaConfig? c)
    {
        c ??= new();
        c.Host = CleanHost(c.Host);
        var token = c.Token?.Trim();
        c.Token = string.IsNullOrWhiteSpace(token) ? null : token!.Length > MaxToken ? token[..MaxToken] : token;
        return c;
    }

    /// <summary>The settings page's copy: "tokenSet" instead of the token.</summary>
    internal static void Redact(JsonObject config)
    {
        if (config["gitea"] is not JsonObject gitea) return;
        var set = gitea["token"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0;
        gitea.Remove("token");
        gitea["tokenSet"] = set;
    }

    /// <summary>A save without the token (the page never had it) keeps the stored one; "" clears it.</summary>
    internal static bool KeepSecrets(AgentConfig? proposed, GiteaConfig stored)
    {
        if (proposed?.Gitea is not { } gitea) return false;
        // A token typed in the save belongs to the server that is written down now, and stays.
        if (gitea.Token is not null) return false;
        // A token belongs to one server: when the address changes, the stored token is not kept, or it would be sent
        // to the new server.
        if (stored.Token is null) return false;
        if (!SameHost(gitea.Host, stored.Host)) { gitea.Token = null; return false; }
        gitea.Token = stored.Token;
        return true;
    }

    /// <summary>Whether the two addresses name the same server.</summary>
    internal static bool SameHost(string? one, string? two) =>
        string.Equals(CleanHost(one), CleanHost(two), StringComparison.OrdinalIgnoreCase);
}
