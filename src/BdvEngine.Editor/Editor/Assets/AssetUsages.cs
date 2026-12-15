using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

/// <summary>One place an asset is mentioned.</summary>
internal readonly record struct AssetUsage(string File, int Line, string Text, string Match, bool Strong);

/// <summary>
/// "Find usages" for an asset: a background text search of the project's C# sources and its JSON (scenes, prefabs,
/// resources, data, meta) for the file's res:// path, relative path, file name and quoted name — and, marked weak,
/// its stem without a variant suffix (<c>nat_oak_v1</c> → <c>nat_oak</c>) for names a game builds at runtime.
/// </summary>
internal static partial class AssetUsages
{
    [GeneratedRegex(@"(_?v?\d+)+$")]
    private static partial Regex VariantSuffix();

    public static string? Stem(string name)
    {
        var s = VariantSuffix().Replace(name, "");
        return s.Length >= 4 && s != name ? s : null;
    }

    public static List<AssetUsage> Find(EditorShell s, AssetEntry e, IEnumerable<AssetEntry> catalog, int limit = 500)
    {
        var strong = new List<string> { e.ResPath, e.Rel, e.FileName };
        if (e.Rel.StartsWith("assets/", StringComparison.Ordinal))
            strong.Add(e.Rel[7..]);
        strong = strong.Distinct().ToList();
        string quoted = $"\"{e.Name}\"";
        var stem = Stem(e.Name);
        var wordRx = new Regex($@"(?<![A-Za-z0-9_]){Regex.Escape(e.Name)}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
        var files = SourceIndex.EnumerateCode(s.ProjectRoot)   // C# and TypeScript scripts
            .Concat(catalog.Where(c => c.Ext.EndsWith(".json", StringComparison.Ordinal) && c.Path != e.Path && c.Size < 4_000_000).Select(c => c.Path))
            .Distinct().ToList();
        var results = new System.Collections.Concurrent.ConcurrentBag<AssetUsage>();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 3) }, f =>
        {
            string text;
            try
            {
                text = File.ReadAllText(f);
            }
            catch { return; }
            bool any = text.Contains(e.Name, StringComparison.Ordinal) || (stem != null && text.Contains(stem, StringComparison.Ordinal));
            if (!any && !strong.Any(x => text.Contains(x, StringComparison.Ordinal)))
                return;
            bool cs = f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".ts", StringComparison.Ordinal);
            int lineNo = 0;
            foreach (var line in text.Split('\n'))
            {
                lineNo++;
                string? match = null;
                bool isStrong = true;
                foreach (var x in strong)
                if (line.Contains(x, StringComparison.Ordinal))
                {
                    match = x;
                    break;
                }
                if (match == null && line.Contains(quoted, StringComparison.Ordinal))
                    match = quoted;
                if (match == null && cs && line.Contains($"'{e.Name}'", StringComparison.Ordinal))
                    match = $"'{e.Name}'";   // TypeScript quotes
                if (match == null && cs && wordRx.IsMatch(line))
                    match = e.Name;
                if (match == null && stem != null && line.Contains(stem, StringComparison.Ordinal))
                {
                    match = stem;
                    isStrong = false;
                }
                if (match == null)
                    continue;
                var t = line.Trim();
                results.Add(new AssetUsage(f, lineNo, t.Length > 200 ? t[..200] + "…" : t, match, isStrong));
            }
        });
        return results.OrderByDescending(r => r.Strong).ThenByDescending(r => r.File.EndsWith(".cs", StringComparison.Ordinal) || r.File.EndsWith(".ts", StringComparison.Ordinal))
                      .ThenBy(r => r.File, StringComparer.Ordinal).ThenBy(r => r.Line).Take(limit).ToList();
    }
}
