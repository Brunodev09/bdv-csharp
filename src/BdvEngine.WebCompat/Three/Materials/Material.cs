using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>The object three passes to <c>onBeforeCompile</c>: edit <see cref="vertexShader"/> /
/// <see cref="fragmentShader"/> (they still contain three's <c>#include &lt;chunk&gt;</c> markers, resolved after your
/// callback) and add <see cref="uniforms"/>.</summary>
public class ShaderObject
{
    public string shaderName = "";
    public dynamic uniforms;
    public string vertexShader, fragmentShader;
    public Dictionary<string, object?> defines;
    internal ShaderObject(Uniforms u, string vs, string fs, Dictionary<string, object?> d)
    {
        uniforms = u;
        vertexShader = vs;
        fragmentShader = fs;
        defines = d;
    }
}

/// <summary>
/// three.js <c>Material</c> base. The fields every three material uses live here so ported JS that writes
/// <c>mesh.material.color.set(...)</c> needs no cast; each subclass sets three's defaults. Rendered by a program
/// built from three's own ShaderLib/ShaderChunk GLSL on top of the engine (see AGENTS.md "three.js API").
/// </summary>
public class Material : EventDispatcher
{
    private static int _materialId;
    /// <summary>[editor] "Created at" for materials (one folded static test when the editor is off).</summary>
    public Material()
    {
        CoreHooks.TrackObject?.Invoke(this);
    }
    public readonly int id = _quiet ? --_quietIds : _materialId++;
    public string uuid = _quiet ? "" : MathUtils.generateUUID();
    [ThreadStatic] private static bool _quiet;
    private static int _quietIds;
    /// <summary>A renderer-internal material made without touching three's id / uuid streams (ids from a private negative
    /// range, no uuid drawn): materials the engine needs where three has a single shared one, so the game's ids and
    /// uuids stay the ones it has in a browser.</summary>
    internal static T Quiet<T>(Func<T> make) where T : Material
    {
        _quiet = true;
        try
        {
            return make();
        }
        finally { _quiet = false; }
    }
    public string name = "";
    public string type = "Material";

    public int blending = THREE.NormalBlending;
    public int side = THREE.FrontSide;
    public bool vertexColors;
    public double opacity = 1;
    public bool transparent;
    public bool alphaHash;
    public int blendSrc = THREE.SrcAlphaFactor, blendDst = THREE.OneMinusSrcAlphaFactor, blendEquation = THREE.AddEquation;
    public int? blendSrcAlpha, blendDstAlpha, blendEquationAlpha;
    public Color blendColor = new(0, 0, 0);
    public double blendAlpha;
    public int depthFunc = THREE.LessEqualDepth;
    public bool depthTest = true;
    public bool depthWrite = true;
    public bool stencilWrite;
    public List<Plane>? clippingPlanes;
    public bool clipIntersection, clipShadows;
    public int? shadowSide;
    public bool colorWrite = true;
    public string? precision;
    public bool polygonOffset;
    public double polygonOffsetFactor, polygonOffsetUnits;
    public bool dithering;
    public bool alphaToCoverage;
    public bool premultipliedAlpha;
    public bool forceSinglePass;
    public bool allowOverride = true;
    public bool visible = true;
    public bool toneMapped = true;
    public dynamic userData = new ExpandoObject();
    public int version;
    private double _alphaTest;
    public double alphaTest
    {
        get => _alphaTest; set
        {
            if (_alphaTest > 0 != value > 0)
                version++;
            _alphaTest = value;
        }
    }
    public bool needsUpdate
    {
        set
        {
            if (value)
                version++;
        }
    }

    /// <summary>three's <c>onBeforeCompile(shader, renderer)</c>: edit the shader text/uniforms before compilation.</summary>
    public Action<ShaderObject, WebGLRenderer?>? onBeforeCompile;
    /// <summary>Distinguishes programs of materials whose <see cref="onBeforeCompile"/> differ (three's
    /// <c>customProgramCacheKey()</c>). Defaults to the callback identity.</summary>
    public Func<string>? customProgramCacheKey;
    public Action<WebGLRenderer?, Scene?, Camera?, BufferGeometry?, Object3D?, GeometryGroup?>? onBeforeRender;
    public Dictionary<string, object?>? defines;

    // ── fields shared by the mesh materials (three keeps them per class; here so ports need no casts) ──
    private readonly Color _color = new(), _emissive = new(0, 0, 0), _specular = new(0x111111);
    public Color color
    {
        get => _color; set => _color.copy(value);
    }
    public Color emissive
    {
        get => _emissive; set => _emissive.copy(value);
    }
    public Color specular
    {
        get => _specular; set => _specular.copy(value);
    }
    public double emissiveIntensity = 1;
    public double roughness = 1, metalness;
    public double shininess = 30;
    public Texture? map, lightMap, aoMap, emissiveMap, bumpMap, normalMap, displacementMap, roughnessMap, metalnessMap, alphaMap, envMap, specularMap, gradientMap, matcap;
    public double lightMapIntensity = 1, aoMapIntensity = 1, bumpScale = 1, displacementScale = 1, displacementBias, envMapIntensity = 1, reflectivity = 1, refractionRatio = 0.98;
    public int normalMapType = THREE.TangentSpaceNormalMap;
    public Vector2 normalScale = new(1, 1);
    public Euler envMapRotation = new();
    public int combine = THREE.MultiplyOperation;
    public bool wireframe;
    public double wireframeLinewidth = 1;
    public string wireframeLinecap = "round", wireframeLinejoin = "round";
    public bool flatShading;
    public bool fog = true;

    public virtual bool isMaterial => true;

    /// <summary>three's <c>setValues({...})</c> from a property bag (anonymous object, dictionary, tsnet object literal / JsObject).</summary>
    public Material setValues(object? values)
    {
        if (values == null)
            return this;
        foreach (var (key, v) in OptionBag.Pairs(values))
        {
            var t = GetType();
            var f = t.GetField(key);
            var p = t.GetProperty(key);
            if (f == null && p == null)
            {
                System.Console.WriteLine($"THREE.Material: '{key}' is not a property of THREE.{type}.");
                continue;
            }
            object? cur = f != null ? f.GetValue(this) : p!.GetValue(this);
            if (cur is Color c)
            {
                if (v is Color vc)
                    c.copy(vc);
                else if (v is string s)
                    c.setStyle(s);
                else
                    c.setHex(TypedArray.ToNumber(v));
                continue;
            }
            if (cur is Vector2 v2 && v is Vector2 n2)
            {
                v2.copy(n2);
                continue;
            }
            if (cur is Vector3 v3 && v is Vector3 n3)
            {
                v3.copy(n3);
                continue;
            }
            if (cur is Euler e && v is Euler ne)
            {
                e.copy(ne);
                continue;
            }
            var target = f?.FieldType ?? p!.PropertyType;
            if (target == typeof(Dictionary<string, object?>) && v != null && v is not Dictionary<string, object?>)
            {
                // defines: { A: 1 } as an anonymous object / JS object literal
                var dict = new Dictionary<string, object?>();
                foreach (var (dk, dv) in OptionBag.Pairs(v))
                    dict[dk] = dv;
                if (f != null)
                    f.SetValue(this, dict);
                else
                    p!.SetValue(this, dict);
                continue;
            }
            if (target.IsArray && v is System.Collections.IEnumerable seq && v is not string && !target.IsInstanceOfType(v))
            {
                // a JS array (iridescenceThicknessRange: [260, 400]) into a typed array field
                var et = target.GetElementType()!;
                var items = seq.Cast<object?>().Select(x => x == null ? null : et.IsInstanceOfType(x) ? x : Convert.ChangeType(x, et, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                var arr = Array.CreateInstance(et, items.Length);
                for (int k = 0; k < items.Length; k++)
                    arr.SetValue(items[k], k);
                if (f != null)
                    f.SetValue(this, arr);
                else
                    p!.SetValue(this, arr);
                continue;
            }
            object? conv = v == null ? null : target.IsInstanceOfType(v) ? v : Convert.ChangeType(v, Nullable.GetUnderlyingType(target) ?? target, System.Globalization.CultureInfo.InvariantCulture);
            if (f != null)
                f.SetValue(this, conv);
            else
                p!.SetValue(this, conv);
        }
        return this;
    }

    public virtual Material clone() => Detach();
    /// <summary>Deep-copies the mutable members after a shallow clone (colours, vectors, user data, new id).</summary>
    protected virtual Material Detach()
    {
        var c = (Material)MemberwiseClone();
        typeof(Material).GetField("id")!.SetValue(c, _materialId++);
        c.uuid = MathUtils.generateUUID();
        typeof(Material).GetField("_color", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(c, new Color(_color));
        typeof(Material).GetField("_emissive", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(c, new Color(_emissive));
        typeof(Material).GetField("_specular", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(c, new Color(_specular));
        c.blendColor = new Color(blendColor);
        c.normalScale = normalScale.clone();
        c.envMapRotation = envMapRotation.clone();
        c.clippingPlanes = clippingPlanes?.Select(p => p.clone()).ToList();
        c.defines = defines != null ? new Dictionary<string, object?>(defines) : null;
        c.userData = UserData.Clone((object?)userData);
        c._bridge = null;
        // three's clone() is new Ctor().copy(this): callbacks assigned on the instance are NOT carried over
        c.onBeforeCompile = null;
        c.customProgramCacheKey = null;
        c.onBeforeRender = null;
        return c;
    }
    public Material copy(Material source)
    {
        foreach (var f in typeof(Material).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
        {
            if (f.Name is "id" or "uuid" or "_bridge" or "_color" or "_emissive" or "_specular" || f.IsInitOnly)
                continue;
            f.SetValue(this, f.GetValue(source));
        }
        color = source.color;
        emissive = source.emissive;
        specular = source.specular;
        return this;
    }

    public void dispose()
    {
        dispatchEvent(new Event("dispose"));
        Renderers.MaterialBridge.Dispose(this);
    }

    internal Renderers.MaterialBridge? _bridge;
    public override string ToString() => $"{type}('{name}')";
}

/// <summary>three.js <c>MeshStandardMaterial</c> (metal/roughness PBR, three's exact BRDF incl. r186 multi-scattering
/// compensation).</summary>
public class MeshStandardMaterial : Material
{
    public MeshStandardMaterial()
    {
        type = "MeshStandardMaterial";
        defines = new()
        {
            ["STANDARD"] = ""
        };
        roughness = 1;
        metalness = 0;
    }
    public MeshStandardMaterial(object? parameters) : this() { setValues(parameters); }
    public virtual bool isMeshStandardMaterial => true;
}

/// <summary>three.js <c>MeshPhysicalMaterial</c>. Supported on top of Standard: <see cref="ior"/>, specularIntensity /
/// specularColor (+maps), clearcoat (+roughness), sheen (+roughness), iridescence (no maps). Transmission, dispersion
/// and anisotropy are accepted but not rendered (no transmission pass).</summary>
public class MeshPhysicalMaterial : MeshStandardMaterial
{
    public double anisotropyRotation, clearcoatRoughness, ior = 1.5, iridescenceIOR = 1.3, sheenRoughness = 1, thickness, attenuationDistance = double.PositiveInfinity, specularIntensity = 1;
    public double[] iridescenceThicknessRange = { 100, 400 };
    public Texture? anisotropyMap, clearcoatMap, clearcoatRoughnessMap, clearcoatNormalMap, iridescenceMap, iridescenceThicknessMap, sheenColorMap, sheenRoughnessMap, transmissionMap, thicknessMap, specularIntensityMap, specularColorMap;
    public Vector2 clearcoatNormalScale = new(1, 1);
    private readonly Color _sheenColor = new(0x000000), _attenuationColor = new(1, 1, 1), _specularColor = new(1, 1, 1);
    public Color sheenColor
    {
        get => _sheenColor; set => _sheenColor.copy(value);
    }
    public Color attenuationColor
    {
        get => _attenuationColor; set => _attenuationColor.copy(value);
    }
    public Color specularColor
    {
        get => _specularColor; set => _specularColor.copy(value);
    }
    private double _anisotropy, _clearcoat, _dispersion, _iridescence, _sheen, _transmission;
    public double anisotropy
    {
        get => _anisotropy; set
        {
            if (_anisotropy > 0 != value > 0)
                version++;
            _anisotropy = value;
        }
    }
    public double clearcoat
    {
        get => _clearcoat; set
        {
            if (_clearcoat > 0 != value > 0)
                version++;
            _clearcoat = value;
        }
    }
    public double dispersion
    {
        get => _dispersion; set
        {
            if (_dispersion > 0 != value > 0)
                version++;
            _dispersion = value;
        }
    }
    public double iridescence
    {
        get => _iridescence; set
        {
            if (_iridescence > 0 != value > 0)
                version++;
            _iridescence = value;
        }
    }
    public double sheen
    {
        get => _sheen; set
        {
            if (_sheen > 0 != value > 0)
                version++;
            _sheen = value;
        }
    }
    public double transmission
    {
        get => _transmission; set
        {
            if (_transmission > 0 != value > 0)
                version++;
            _transmission = value;
        }
    }
    public new double reflectivity
    {
        get => MathUtils.clamp(2.5 * (ior - 1) / (ior + 1), 0, 1); set => ior = (1 + 0.4 * value) / (1 - 0.4 * value);
    }
    public MeshPhysicalMaterial()
    {
        type = "MeshPhysicalMaterial";
        defines = new()
        {
            ["STANDARD"] = "",
            ["PHYSICAL"] = ""
        };
    }
    public MeshPhysicalMaterial(object? parameters) : this() { setValues(parameters); }
    public bool isMeshPhysicalMaterial => true;
}

/// <summary>three.js <c>MeshBasicMaterial</c> (unlit).</summary>
public class MeshBasicMaterial : Material
{
    public bool isMeshBasicMaterial => true; public MeshBasicMaterial()
    {
        type = "MeshBasicMaterial";
    }
    public MeshBasicMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshLambertMaterial</c> (per-fragment Lambert, r155+).</summary>
public class MeshLambertMaterial : Material
{
    public bool isMeshLambertMaterial => true; public MeshLambertMaterial()
    {
        type = "MeshLambertMaterial";
    }
    public MeshLambertMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshPhongMaterial</c> (Blinn-Phong: <see cref="Material.specular"/>, <see cref="Material.shininess"/>).</summary>
public class MeshPhongMaterial : Material
{
    public bool isMeshPhongMaterial => true; public MeshPhongMaterial()
    {
        type = "MeshPhongMaterial";
    }
    public MeshPhongMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshToonMaterial</c> (<see cref="Material.gradientMap"/> bands; without one, three's 2-tone ramp).</summary>
public class MeshToonMaterial : Material
{
    public bool isMeshToonMaterial => true; public MeshToonMaterial()
    {
        type = "MeshToonMaterial";
        defines = new()
        {
            ["TOON"] = ""
        };
    }
    public MeshToonMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshNormalMaterial</c> (view-space normals as colour).</summary>
public class MeshNormalMaterial : Material
{
    public bool isMeshNormalMaterial => true; public MeshNormalMaterial()
    {
        type = "MeshNormalMaterial";
        fog = false;
    }
    public MeshNormalMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshMatcapMaterial</c>.</summary>
public class MeshMatcapMaterial : Material
{
    public bool isMeshMatcapMaterial => true; public MeshMatcapMaterial()
    {
        type = "MeshMatcapMaterial";
        defines = new()
        {
            ["MATCAP"] = ""
        };
    }
    public MeshMatcapMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshDepthMaterial</c> (BasicDepthPacking: white near → black far; RGBADepthPacking supported).</summary>
public class MeshDepthMaterial : Material
{
    public bool isMeshDepthMaterial => true;
    public int depthPacking = THREE.BasicDepthPacking;
    public MeshDepthMaterial()
    {
        type = "MeshDepthMaterial";
        fog = false;
    }
    public MeshDepthMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>MeshDistanceMaterial</c>: what point-light shadow maps are rendered with (three's <c>distance</c>
/// program: the fragment's distance to the light, normalised to the shadow camera's near … far; <c>map</c> / <c>alphaMap</c> +
/// <c>alphaTest</c> cut it, <c>displacementMap</c> moves it). Use as <c>object.customDistanceMaterial</c>.</summary>
public class MeshDistanceMaterial : Material
{
    public bool isMeshDistanceMaterial => true;
    public MeshDistanceMaterial()
    {
        type = "MeshDistanceMaterial";
        fog = false;
    }
    public MeshDistanceMaterial(object? parameters) : this() { setValues(parameters); }
    /// <summary>The point light of the shadow pass drawing with it (three's <c>materialProperties.light</c>):
    /// <c>referencePosition</c> / <c>nearDistance</c> / <c>farDistance</c> come from it.</summary>
    internal PointLight? _light;
}

/// <summary>three.js <c>PointsMaterial</c> (<see cref="size"/> in pixels at distance 1 with <see cref="sizeAttenuation"/>).</summary>
public class PointsMaterial : Material
{
    public bool isPointsMaterial => true;
    public double size = 1;
    public bool sizeAttenuation = true;
    public PointsMaterial()
    {
        type = "PointsMaterial";
    }
    public PointsMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>LineBasicMaterial</c> (GL lines; <see cref="linewidth"/> is always 1, as on WebGL).</summary>
public class LineBasicMaterial : Material
{
    public bool isLineBasicMaterial => true;
    public double linewidth = 1;
    public string linecap = "round", linejoin = "round";
    public LineBasicMaterial()
    {
        type = "LineBasicMaterial";
    }
    public LineBasicMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>LineDashedMaterial</c> (needs <c>line.computeLineDistances()</c>).</summary>
public class LineDashedMaterial : LineBasicMaterial
{
    public bool isLineDashedMaterial => true;
    public double scale = 1, dashSize = 3, gapSize = 1;
    public LineDashedMaterial()
    {
        type = "LineDashedMaterial";
    }
    public LineDashedMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>SpriteMaterial</c> (transparent by default).</summary>
public class SpriteMaterial : Material
{
    public bool isSpriteMaterial => true;
    public double rotation;
    public bool sizeAttenuation = true;
    public SpriteMaterial()
    {
        type = "SpriteMaterial";
        transparent = true;
    }
    public SpriteMaterial(object? parameters) : this() { setValues(parameters); }
}

/// <summary>three.js <c>ShadowMaterial</c>: transparent, shows only received shadow (<see cref="Material.color"/> ×
/// <see cref="Material.opacity"/>).</summary>
public class ShadowMaterial : Material
{
    public bool isShadowMaterial => true;
    public ShadowMaterial()
    {
        type = "ShadowMaterial";
        color = new Color(0x000000);
        transparent = true;
    }
    public ShadowMaterial(object? parameters) : this() { setValues(parameters); }
}
