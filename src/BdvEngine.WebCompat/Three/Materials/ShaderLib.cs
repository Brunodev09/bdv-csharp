namespace BdvEngine.Three;

/// <summary>three's <c>ShaderLibShader</c>: one entry of <see cref="THREE.ShaderLib"/> — the uniforms a built-in material's
/// program is created with (cloned per material, three's <c>cloneUniforms</c>), and its GLSL.</summary>
public sealed class ShaderLibShader
{
    public Uniforms uniforms;
    public string vertexShader, fragmentShader;
    /// <summary>The uniform names r186 defines for this entry: the renderer fills those from the material
    /// (<c>refreshMaterialUniforms</c>); any other name a program declares (one added to the entry, e.g. a game's shared
    /// globals) is uploaded from the material's clone of the entry's uniforms, like three uploads every uniform it has.</summary>
    internal readonly HashSet<string> BuiltinNames;
    public ShaderLibShader(Uniforms uniforms, string vertexShader, string fragmentShader)
    {
        this.uniforms = uniforms;
        this.vertexShader = vertexShader;
        this.fragmentShader = fragmentShader;
        BuiltinNames = new HashSet<string>(uniforms.Keys);
    }
}

/// <summary>three's <c>THREE.ShaderLib</c>: <c>basic lambert phong standard toon matcap points dashed depth normal sprite
/// background backgroundCube cube equirect distance shadow physical</c>, built like r186's ShaderLib.js (merged clones of
/// <see cref="THREE.UniformsLib"/> groups, the program sources of <see cref="THREE.ShaderChunk"/> at creation). Writable:
/// uniforms added to an entry reach every built-in material using it compiled afterwards (by reference for non-math values,
/// three's clone rule), and replaced <c>vertexShader</c> / <c>fragmentShader</c> texts compile for new programs.</summary>
public sealed class ShaderLibrary : Dictionary<string, ShaderLibShader>
{
    public ShaderLibShader basic
    {
        get => this["basic"]; set => this["basic"] = value;
    }
    public ShaderLibShader lambert
    {
        get => this["lambert"]; set => this["lambert"] = value;
    }
    public ShaderLibShader phong
    {
        get => this["phong"]; set => this["phong"] = value;
    }
    public ShaderLibShader standard
    {
        get => this["standard"]; set => this["standard"] = value;
    }
    public ShaderLibShader toon
    {
        get => this["toon"]; set => this["toon"] = value;
    }
    public ShaderLibShader matcap
    {
        get => this["matcap"]; set => this["matcap"] = value;
    }
    public ShaderLibShader points
    {
        get => this["points"]; set => this["points"] = value;
    }
    public ShaderLibShader dashed
    {
        get => this["dashed"]; set => this["dashed"] = value;
    }
    public ShaderLibShader depth
    {
        get => this["depth"]; set => this["depth"] = value;
    }
    public ShaderLibShader normal
    {
        get => this["normal"]; set => this["normal"] = value;
    }
    public ShaderLibShader sprite
    {
        get => this["sprite"]; set => this["sprite"] = value;
    }
    public ShaderLibShader background
    {
        get => this["background"]; set => this["background"] = value;
    }
    public ShaderLibShader backgroundCube
    {
        get => this["backgroundCube"]; set => this["backgroundCube"] = value;
    }
    public ShaderLibShader cube
    {
        get => this["cube"]; set => this["cube"] = value;
    }
    public ShaderLibShader equirect
    {
        get => this["equirect"]; set => this["equirect"] = value;
    }
    public ShaderLibShader distance
    {
        get => this["distance"]; set => this["distance"] = value;
    }
    public ShaderLibShader shadow
    {
        get => this["shadow"]; set => this["shadow"] = value;
    }
    public ShaderLibShader physical
    {
        get => this["physical"]; set => this["physical"] = value;
    }

    /// <summary>r186 ShaderLib.js.</summary>
    internal static ShaderLibrary Create()
    {
        var L = new ShaderLibrary();
        static Uniforms U(params (string name, object? value)[] items)
        {
            var u = new Uniforms();
            foreach (var (n, v) in items)
                u[n] = new Uniform(v);
            return u;
        }
        static Uniforms M(params Uniforms[] groups) => UniformsUtils.merge(groups);
        static ShaderLibShader E(Uniforms u, string program)
        {
            var s = Renderers.ShaderChunkSource.Lib[program];
            return new ShaderLibShader(u, s.Vertex, s.Fragment);
        }
        Uniforms common = THREE.UniformsLib.common, specularmap = THREE.UniformsLib.specularmap, envmap = THREE.UniformsLib.envmap, aomap = THREE.UniformsLib.aomap,
            lightmap = THREE.UniformsLib.lightmap, emissivemap = THREE.UniformsLib.emissivemap, bumpmap = THREE.UniformsLib.bumpmap, normalmap = THREE.UniformsLib.normalmap,
            displacementmap = THREE.UniformsLib.displacementmap, roughnessmap = THREE.UniformsLib.roughnessmap, metalnessmap = THREE.UniformsLib.metalnessmap,
            gradientmap = THREE.UniformsLib.gradientmap, fog = THREE.UniformsLib.fog, lights = THREE.UniformsLib.lights;
        L["basic"] = E(M(common, specularmap, envmap, aomap, lightmap, fog), "meshbasic");
        L["lambert"] = E(M(common, specularmap, envmap, aomap, lightmap, emissivemap, bumpmap, normalmap, displacementmap, fog, lights,
            U(("emissive", new Color(0x000000)), ("envMapIntensity", 1.0))), "meshlambert");
        L["phong"] = E(M(common, specularmap, envmap, aomap, lightmap, emissivemap, bumpmap, normalmap, displacementmap, fog, lights,
            U(("emissive", new Color(0x000000)), ("specular", new Color(0x111111)), ("shininess", 30.0), ("envMapIntensity", 1.0))), "meshphong");
        L["standard"] = E(M(common, envmap, aomap, lightmap, emissivemap, bumpmap, normalmap, displacementmap, roughnessmap, metalnessmap, fog, lights,
            U(("emissive", new Color(0x000000)), ("roughness", 1.0), ("metalness", 0.0), ("envMapIntensity", 1.0))), "meshphysical");
        L["toon"] = E(M(common, aomap, lightmap, emissivemap, bumpmap, normalmap, displacementmap, gradientmap, fog, lights,
            U(("emissive", new Color(0x000000)))), "meshtoon");
        L["matcap"] = E(M(common, bumpmap, normalmap, displacementmap, fog, U(("matcap", null))), "meshmatcap");
        L["points"] = E(M(THREE.UniformsLib.points, fog), "points");
        L["dashed"] = E(M(common, fog, U(("scale", 1.0), ("dashSize", 1.0), ("totalSize", 2.0))), "linedashed");
        L["depth"] = E(M(common, displacementmap), "depth");
        L["normal"] = E(M(common, bumpmap, normalmap, displacementmap, U(("opacity", 1.0))), "meshnormal");
        L["sprite"] = E(M(THREE.UniformsLib.sprite, fog), "sprite");
        L["background"] = E(U(("uvTransform", new Matrix3()), ("t2D", null), ("backgroundIntensity", 1.0)), "background");
        L["backgroundCube"] = E(U(("envMap", null), ("backgroundBlurriness", 0.0), ("backgroundIntensity", 1.0), ("backgroundRotation", new Matrix3())), "backgroundCube");
        L["cube"] = E(U(("tCube", null), ("tFlip", -1.0), ("opacity", 1.0)), "cube");
        L["equirect"] = E(U(("tEquirect", null)), "equirect");
        L["distance"] = E(M(common, displacementmap, U(("referencePosition", new Vector3()), ("nearDistance", 1.0), ("farDistance", 1000.0))), "distance");
        L["shadow"] = E(M(lights, fog, U(("color", new Color(0x00000)), ("opacity", 1.0))), "shadow");
        L["physical"] = E(M(L["standard"].uniforms, U(
            ("clearcoat", 0.0), ("clearcoatMap", null), ("clearcoatMapTransform", new Matrix3()), ("clearcoatNormalMap", null),
            ("clearcoatNormalMapTransform", new Matrix3()), ("clearcoatNormalScale", new Vector2(1, 1)), ("clearcoatRoughness", 0.0),
            ("clearcoatRoughnessMap", null), ("clearcoatRoughnessMapTransform", new Matrix3()), ("dispersion", 0.0), ("retroreflectivity", 0.0),
            ("iridescence", 0.0), ("iridescenceMap", null), ("iridescenceMapTransform", new Matrix3()), ("iridescenceIOR", 1.3),
            ("iridescenceThicknessMinimum", 100.0), ("iridescenceThicknessMaximum", 400.0), ("iridescenceThicknessMap", null),
            ("iridescenceThicknessMapTransform", new Matrix3()), ("sheen", 0.0), ("sheenColor", new Color(0x000000)), ("sheenColorMap", null),
            ("sheenColorMapTransform", new Matrix3()), ("sheenRoughness", 1.0), ("sheenRoughnessMap", null), ("sheenRoughnessMapTransform", new Matrix3()),
            ("transmission", 0.0), ("transmissionMap", null), ("transmissionMapTransform", new Matrix3()), ("transmissionSamplerSize", new Vector2()),
            ("transmissionSamplerMap", null), ("thickness", 0.0), ("thicknessMap", null), ("thicknessMapTransform", new Matrix3()),
            ("attenuationDistance", 0.0), ("attenuationColor", new Color(0x000000)), ("specularColor", new Color(1, 1, 1)), ("specularColorMap", null),
            ("specularColorMapTransform", new Matrix3()), ("specularIntensity", 1.0), ("specularIntensityMap", null),
            ("specularIntensityMapTransform", new Matrix3()), ("anisotropyVector", new Vector2()), ("anisotropyMap", null),
            ("anisotropyMapTransform", new Matrix3()))), "meshphysical");
        return L;
    }

    /// <summary>three's <c>shaderIDs[material.type]</c>: the entry a built-in material's program comes from (null for
    /// ShaderMaterial).</summary>
    internal static string? KeyFor(Material m) => m switch
    {
        ShaderMaterial => null,
        MeshStandardMaterial => "physical",   // three: MeshStandardMaterial → 'physical' too
        MeshBasicMaterial => "basic",
        MeshLambertMaterial => "lambert",
        MeshPhongMaterial => "phong",
        MeshToonMaterial => "toon",
        MeshNormalMaterial => "normal",
        MeshMatcapMaterial => "matcap",
        MeshDepthMaterial => "depth",
        MeshDistanceMaterial => "distance",
        LineDashedMaterial => "dashed",
        LineBasicMaterial => "basic",
        PointsMaterial => "points",
        SpriteMaterial => "sprite",
        ShadowMaterial => "shadow",
        _ => "basic",
    };
}

public static partial class THREE
{
    /// <summary>three's <c>THREE.ShaderLib</c> (see <see cref="ShaderLibrary"/>). Created with <see cref="UniformsLib"/> (from
    /// its pristine groups, like r186's module evaluation).</summary>
    public static ShaderLibrary ShaderLib => UniformsLib.ShaderLibInstance;
}
