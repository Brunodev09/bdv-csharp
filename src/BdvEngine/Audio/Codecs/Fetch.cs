using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// A <c>fetch()</c>-shaped file read for game data: manifests, audio, anything a web build fetches from its server.
/// A URL like <c>/vo/demon/manifest.json</c> is looked up under each of <see cref="Roots"/> (a web game's
/// <c>public/</c> folder, the app folder, the working folder), the read runs on the thread pool, and the response
/// reads like the browser's — so a port keeps its loading code:
/// <code>
/// var man = await Fetch.fetch("/vo/demon/manifest.json").then(r => r.ok ? r.json() : null);
/// var buf = await ctx.decodeAudioData(await (await Fetch.fetch("/vo/demon/x.mp3")).arrayBuffer());
/// </code>
/// Missing files answer <c>ok = false, status = 404</c> (no exception), like a server would.
/// </summary>
public static class Fetch
{
    /// <summary>Folders a URL path resolves against, in order. Defaults: <see cref="ContentPath.AppRoot"/>, then the
    /// working directory; add a web game's <c>public/</c> folder first.</summary>
    public static readonly List<string> Roots = new() { ContentPath.AppRoot, Environment.CurrentDirectory };

    /// <summary>Where <paramref name="url"/> lives on disk, or null.</summary>
    public static string? Resolve(string url)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        string u = url;
        int q = u.IndexOfAny(new[] { '?', '#' });
        if (q >= 0)
            u = u[..q];
        if (u.StartsWith("file://", StringComparison.Ordinal))
            u = new Uri(u).LocalPath;
        else if (u.StartsWith("http://", StringComparison.Ordinal) || u.StartsWith("https://", StringComparison.Ordinal))
            u = new Uri(u).AbsolutePath;
        u = Uri.UnescapeDataString(u);
        if (Path.IsPathRooted(u) && File.Exists(u))
            return u;
        string rel = u.TrimStart('/', '\\');
        foreach (var root in Roots)
        {
            var p = Path.GetFullPath(Path.Combine(root, rel));
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    /// <summary>Read <paramref name="url"/> (see <see cref="Resolve"/>) on the thread pool.</summary>
    public static Task<FetchResponse> fetch(string url) => Task.Run(() => Get(url));

    /// <summary>The same read, synchronously.</summary>
    public static FetchResponse Get(string url)
    {
        var path = Resolve(url);
        if (path == null)
            return new FetchResponse(url, 404, null);
        try
        {
            return new FetchResponse(url, 200, File.ReadAllBytes(path));
        }
        catch (Exception) { return new FetchResponse(url, 500, null); }
    }

    /// <summary>Bytes of a file (null when missing).</summary>
    public static async Task<byte[]?> BytesAsync(string url)
    {
        var r = await fetch(url);
        return r.ok ? r.Bytes : null;
    }

    /// <summary>Parsed JSON of a file (null when missing or invalid).</summary>
    public static async Task<JsonNode?> JsonAsync(string url)
    {
        var r = await fetch(url);
        return r.ok ? await r.json() : null;
    }
}

/// <summary>What <see cref="Fetch.fetch"/> answers (the browser's <c>Response</c>, for local files).</summary>
public sealed class FetchResponse
{
    public readonly string url;
    public readonly int status;
    public bool ok => status >= 200 && status < 300;
    /// <summary>The file's bytes (null when not ok).</summary>
    public readonly byte[]? Bytes;
    internal FetchResponse(string url, int status, byte[]? bytes)
    {
        this.url = url;
        this.status = status;
        Bytes = bytes;
    }
    /// <summary>The body as bytes (what <c>decodeAudioData</c> takes).</summary>
    public Task<byte[]> arrayBuffer() => Task.FromResult(Bytes ?? Array.Empty<byte>());
    public Task<string> text() => Task.FromResult(Bytes == null ? "" : System.Text.Encoding.UTF8.GetString(Bytes));
    /// <summary>The body parsed as JSON (null when empty or invalid).</summary>
    public Task<JsonNode?> json()
    {
        if (Bytes == null || Bytes.Length == 0)
            return Task.FromResult<JsonNode?>(null);
        try
        {
            return Task.FromResult(JsonNode.Parse(Bytes));
        }
        catch { return Task.FromResult<JsonNode?>(null); }
    }
}
