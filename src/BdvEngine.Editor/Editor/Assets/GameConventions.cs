using System.Reflection;

namespace BdvEngine.Editor;

/// <summary>
/// What the asset tools can borrow from the running game, found by reflection (no per-game code). The code-first
/// example games share a convention: a static <c>Assets</c> class with <c>Model(string name, Func&lt;int&gt; ids)</c>,
/// <c>Material(string id)</c>, <c>Texture(string id, bool srgb, …)</c>, <c>Root</c>, a glTF material resolver
/// <c>ResolveGltfMaterial(string)</c> ("M:&lt;id&gt;" → the shared library material) and <c>Ids.Gen</c>. When a game
/// has them, thumbnails and drag-and-drop use the game's own materials and factories, and snippets are written in
/// the game's style; otherwise the engine's loaders (<see cref="GlbLoader"/>, <see cref="Resources"/>) are used.
/// </summary>
internal sealed class GameConventions
{
    public Assembly? Game
    {
        get;
    }
    public Type? AssetsType
    {
        get;
    }
    public MethodInfo? ModelFactory
    {
        get;
    }       // static SimObject Model(string, Func<int>)
    public MethodInfo? MaterialFactory
    {
        get;
    }    // static Material Material(string)
    public MethodInfo? TextureFactory
    {
        get;
    }     // static Texture Texture(string, bool, …)
    public Func<string, Material?>? GltfMaterialResolver
    {
        get;
    }
    public string? IdGenExpr
    {
        get;
    }              // "Ids.Gen"
    public Func<int>? IdGen
    {
        get;
    }
    public string? AssetsRoot
    {
        get;
    }

    public bool CodeFirstStyle => ModelFactory != null;

    public GameConventions(EditorShell s)
    {
        try
        {
            Game = s.Game.GameAssembly;
        }
        catch { }
        if (Game == null || Game == typeof(Engine).Assembly)
            return;
        Type[] types;
        try
        {
            types = Game.GetTypes();
        }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        const BindingFlags St = BindingFlags.Public | BindingFlags.Static;
        foreach (var t in types)
        {
            if (!t.IsClass || !t.IsAbstract || !t.IsSealed)
                continue;   // static classes
            if (GltfMaterialResolver == null && t.GetMethod("ResolveGltfMaterial", St, new[] { typeof(string) }) is { } rm && rm.ReturnType == typeof(Material))
                GltfMaterialResolver = (Func<string, Material?>)Delegate.CreateDelegate(typeof(Func<string, Material?>), rm);
            if (t.Name == "Assets")
            {
                AssetsType = t;
                ModelFactory = t.GetMethod("Model", St, new[] { typeof(string), typeof(Func<int>) }) is { } mm && typeof(SimObject).IsAssignableFrom(mm.ReturnType) ? mm : null;
                MaterialFactory = t.GetMethod("Material", St, new[] { typeof(string) }) is { } mf && mf.ReturnType == typeof(Material) ? mf : null;
                TextureFactory = t.GetMethods(St).FirstOrDefault(m => m.Name == "Texture" && m.ReturnType == typeof(Texture) && m.GetParameters() is { Length: >= 2 } ps
                                                                     && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(bool));
                try
                {
                    AssetsRoot = t.GetProperty("Root", St)?.GetValue(null) as string;
                }
                catch { }
            }
            if (t.Name == "Ids" && t.GetField("Gen", St) is { } gf && gf.FieldType == typeof(Func<int>))
            {
                IdGen = gf.GetValue(null) as Func<int>;
                IdGenExpr = "Ids.Gen";
            }
        }
        if (AssetsRoot != null)
            AssetsRoot = Path.GetFullPath(AssetsRoot).TrimEnd('/');
    }

    /// <summary>Path of <paramref name="e"/> relative to the game's assets root (null when outside it).</summary>
    public string? AssetsRel(AssetEntry e)
    {
        if (AssetsRoot == null)
            return null;
        var root = AssetsRoot + "/";
        var full = Path.GetFullPath(e.Path);
        if (full.StartsWith(root, StringComparison.Ordinal))
            return full[root.Length..];
        // the project's assets/ may be a symlink to the shared originals: compare relative to the project instead
        var i = e.Rel.IndexOf("assets/", StringComparison.Ordinal);
        return i == 0 ? e.Rel[7..] : null;
    }

    /// <summary>The model's name for the game's <c>Assets.Model</c> (models/&lt;name&gt;.glb), or null.</summary>
    public string? ModelName(AssetEntry e)
        => ModelFactory != null && e.Kind == "model" && AssetsRel(e) is { } r && r.StartsWith("models/", StringComparison.Ordinal) && r.Count(c => c == '/') == 1
            ? e.Name : null;

    /// <summary>The exported material id (materials/&lt;id&gt;.json), or null.</summary>
    public string? MaterialId(AssetEntry e)
        => e.Kind == "material" && e.Ext == ".json" && AssetsRel(e) is { } r && r.StartsWith("materials/", StringComparison.Ordinal) ? e.Name : null;

    public string? TextureId(AssetEntry e)
        => TextureFactory != null && e.Kind == "texture" && AssetsRel(e) is { } r && r.StartsWith("textures/", StringComparison.Ordinal) && r.Count(c => c == '/') == 1 ? e.Name : null;

    /// <summary>A material for an asset: the game's library material for exported ids, a <c>.material.json</c>
    /// through <see cref="Resources"/>, else a plain PBR material from the file's colour/metal/roughness.</summary>
    public Material? MaterialFor(AssetEntry e)
    {
        if (MaterialId(e) is { } id)
        {
            if (GltfMaterialResolver?.Invoke("M:" + id) is { } m)
                return m;
            if (MaterialFactory?.Invoke(null, new object[] { id }) is Material m2)
                return m2;
            return MatDescFallback(e);
        }
        if (e.Ext == ".material.json")
        {
            try
            {
                return Resources.LoadMaterial(e.ResPath);
            }
            catch { return MatDescFallback(e); }
        }
        return null;
    }

    private static int _fallbackSeq;
    private static Material? MatDescFallback(AssetEntry e)
    {
        try
        {
            var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(e.Path)) as System.Text.Json.Nodes.JsonObject;
            if (j == null)
                return null;
            float F(string k, float d) => j[k] is System.Text.Json.Nodes.JsonValue v && float.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : d;
            var c = j["color"] as System.Text.Json.Nodes.JsonArray;
            float r = c?.Count > 0 ? (float)c[0]!.GetValue<double>() : 0.8f, g = c?.Count > 1 ? (float)c[1]!.GetValue<double>() : 0.8f, b = c?.Count > 2 ? (float)c[2]!.GetValue<double>() : 0.8f;
            var m = Materials.New($"__editor_matdesc_{_fallbackSeq++}", Color.FromFloats(r, g, b, F("opacity", 1)));
            m.WithPbr(F("metalness", F("metallic", 0)), F("roughness", 0.8f));
            return m;
        }
        catch { return null; }
    }

    /// <summary>A fresh instance of a model or scene for the viewport: the game's own factory when it has one (its
    /// materials, its id space), else the editor model's instancing (<c>.glb</c>, <c>.scene.json</c>, <c>.prefab.json</c>).</summary>
    public SimObject? Instantiate(EditorShell s, AssetEntry e, SimObject parent, out string message)
    {
        if (ModelName(e) is { } name)
        {
            try
            {
                var node = (SimObject)ModelFactory!.Invoke(null, new object[] { name, IdGen ?? s.World.NextId })!;
                node.Source = e.Path;
                node.SourceKind = AssetKind.Model;
                message = $"Instanced {name} (Assets.Model)";
                return node;
            }
            catch (Exception ex) { message = $"Assets.Model(\"{name}\") failed: {(ex.InnerException ?? ex).Message}"; return null; }
        }
        var rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), e.Path);
        var n = s.Model.InstanceScene(s.World, rel, parent, out message);
        n?.Parent?.RemoveChild(n);
        return n;
    }

    /// <summary>The C# a programmer would write to use this asset in this project.</summary>
    public string Snippet(AssetEntry e, string? resourceType = null)
    {
        var res = e.ResPath;
        switch (e.Kind)
        {
            case "model":
                if (ModelName(e) is { } mn)
                    return $"Assets.Model(\"{mn}\", {IdGenExpr ?? "World.NextId"})";
                return $"GlbLoader.Load(ProjectPaths.ToFilePath(\"{res}\"), World.NextId)";
            case "scene" or "prefab":
                return $"PackedScene.Load(\"{res}\").Instantiate()";
            case "resource":
                if (e.Ext == ".env.json")
                    return $"Resources.Load<EnvironmentPreset>(\"{res}\")";
                return $"Resources.Load<{resourceType ?? "Resource"}>(\"{res}\")";
            case "material":
                if (MaterialId(e) is { } mid && MaterialFactory != null)
                    return $"Assets.Material(\"{mid}\")";
                return $"Resources.LoadMaterial(\"{res}\")";
            case "texture":
                if (TextureId(e) is { } tid)
                    return $"Assets.Texture(\"{tid}\", srgb: true)";
                return $"TextureManager.Get(ProjectPaths.ToFilePath(\"{res}\"))";
            case "audio":
                return $"AudioManager.Load(\"{e.Name}\", ProjectPaths.ToFilePath(\"{res}\"));\nAudioManager.Play(\"{e.Name}\");";
            case "data":
                if (AssetsType?.GetMethod("JsonNode", BindingFlags.Public | BindingFlags.Static) != null && AssetsRel(e) is { } dr)
                    return $"Assets.JsonNode(\"{dr}\")";
                return $"JsonNode.Parse(File.ReadAllText(ProjectPaths.ToFilePath(\"{res}\")))";
            case "ui":
                return $"new HotReloadableUi(ProjectPaths.ToFilePath(\"{res}\"), null, events, styles)";
            default:
                return $"\"{res}\"";
        }
    }
}
