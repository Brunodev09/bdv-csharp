using System.Net;

namespace BdvEngine.Dev;

/// <summary>
/// Who may use the development ports (the live host, the editor, a page's status port): programs on this computer,
/// never a web page. These ports run code (<c>/eval</c>, <c>/run</c>) and write files, and a browser lets any page you
/// visit send requests to localhost, so without this check a page could take over the computer while the editor is
/// open.
///
/// <para>A page's request gives itself away: the browser adds <c>Origin</c>, <c>Referer</c> or <c>Sec-Fetch-Site</c>,
/// which the page cannot remove. An address you type yourself carries none of them (<c>Sec-Fetch-Site: none</c>) and is
/// answered. The host name is checked too, for a page whose own name was pointed at 127.0.0.1 (DNS rebinding).</para>
/// </summary>
internal static class LocalOnly
{
    /// <summary>Why this request is not answered, or null when it may be.</summary>
    public static string? Refusal(HttpListenerRequest request)
    {
        if (!request.IsLocal)
            return "this port answers programs on this computer only";
        if (!IsLoopback(request.Url?.Host))
            return "ask for localhost or 127.0.0.1";
        bool fromPage = request.Headers["Origin"] != null || request.Headers["Referer"] != null;
        string? site = request.Headers["Sec-Fetch-Site"];
        bool browser = request.UserAgent?.StartsWith("Mozilla/", StringComparison.Ordinal) == true;
        bool typed = site == "none";
        bool refused = fromPage || (site != null && !typed) || (browser && !typed);
        return refused ? "this port does not answer web pages" : null;
    }

    private static bool IsLoopback(string? host)
        => host == "localhost"
            || (IPAddress.TryParse(host?.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}
