namespace BdvEngine.Js;

/// <summary>Page-level facts compiled web code asks for (tsnet's <c>import.meta.url</c>); the web host configures them.</summary>
public static class JsWeb
{
    /// <summary>The page origin, e.g. <c>http://localhost:5173</c> (the web host sets it to match <c>location</c>).</summary>
    public static string Origin = "http://localhost";
    /// <summary>Maps a module's project-relative path (<c>src/audio/bank.ts</c>) to its URL (<c>import.meta.url</c>).</summary>
    public static Func<string, string> ModuleUrlResolver = rel => Origin.TrimEnd('/') + "/" + rel.TrimStart('/');
    public static string ModuleUrl(string projectRelativePath) => ModuleUrlResolver(projectRelativePath);
}
