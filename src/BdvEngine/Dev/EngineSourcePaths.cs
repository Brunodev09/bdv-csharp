namespace BdvEngine;

/// <summary>
/// Engine source files as the engine and its editor name them: "BdvEngine/…" for a file of the engine or of one of its
/// plugins. The plugins' folders keep the engine's layout (src/BdvEngine.WebCompat/Three/… was src/BdvEngine/Three/…
/// before the 2026-12-14 split, src/BdvEngine.Editor/Editor/… was src/BdvEngine/Editor/…), so a name — and every saved
/// authoring override keyed by one — is the same as before the split.
/// </summary>
internal static class EngineSourcePaths
{
    /// <summary>The engine's source folders under the repository's src/, the engine first.</summary>
    public static readonly string[] FolderNames = { "BdvEngine", "BdvEngine.WebCompat", "BdvEngine.Editor" };

    /// <summary>"BdvEngine/Three/Core/Object3D.cs" for a path inside an engine source folder, else null.</summary>
    public static string? Relative(string path)
    {
        var normalized = path.Replace('\\', '/');
        foreach (var folderName in FolderNames)
        {
            var folder = "/src/" + folderName + "/";
            int at = normalized.IndexOf(folder, StringComparison.Ordinal);
            if (at >= 0)
                return "BdvEngine/" + normalized[(at + folder.Length)..];
        }
        return null;
    }

    /// <summary>Is <paramref name="path"/> a file of the engine's own sources (the engine or a plugin)?</summary>
    public static bool IsEngineSource(string path) => Relative(path) != null;

    /// <summary>The engine's source folders next to <paramref name="engineSourceDir"/> (src/BdvEngine) that exist, the
    /// engine itself first.</summary>
    public static IEnumerable<string> FoldersBeside(string engineSourceDir)
    {
        var srcDir = Path.GetDirectoryName(Path.GetFullPath(engineSourceDir).TrimEnd('/', '\\'));
        if (srcDir == null)
            yield break;
        foreach (var folderName in FolderNames)
        {
            var folder = Path.Combine(srcDir, folderName);
            if (Directory.Exists(folder))
                yield return folder;
        }
    }
}
