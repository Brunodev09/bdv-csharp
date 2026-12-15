using System.Numerics;
using System.Text;

namespace BdvEngine;

/// <summary>
/// Scene-wide shader state shared by EVERY surface program (all built-in shading models, hooked or not) and every
/// <see cref="Materials.Shader"/> program: global uniforms (a clock, wind, weather, the player position …), global GLSL
/// helper functions, a global <see cref="SurfaceHook"/> composed before each material's own (a wet / snow pass on every
/// surface, opted out per material with a define), and a global fog replacement.
///
/// <code>
/// ShaderGlobals.Declare("uWind", Vector4.Zero);                     // uniform vec4 uWind; in every program
/// ShaderGlobals.Declarations = "vec3 windSway(vec3 p, float h) { … }";
/// ShaderGlobals.Hook = new SurfaceHook("wet") { Fragment = "#ifndef NO_WET\n rough *= mix(1.0, 0.35, uWeather.y);\n#endif" };
/// ShaderGlobals.Fog = "return engineFog(color, fragPos, viewPos) * 0.5 + …;";   // body of applyFog
/// ShaderGlobals.Set("uWind", wind);                                  // per frame: no allocation
/// m.Define("NO_WET");                                                // this material skips the global hook's wet code
/// </code>
///
/// <para>Declare globals (and set the source properties) before the first frame: changing them later recompiles every
/// affected program. Values set with <see cref="Set(string, Vector4)"/> reach every program once per frame (uploaded with
/// the frame uniforms). With nothing declared the engine's programs are exactly the hookless ones.</para>
/// </summary>
public static class ShaderGlobals
{
    private struct Value
    {
        public byte Kind; public Vector4 V; public Matrix4x4 M;
    }   // 1 float, 4 vec4, 6 mat4
    private static readonly Dictionary<string, Value> _values = new(StringComparer.Ordinal);
    private static readonly List<string> _order = new();
    private static string? _decls, _fog;
    private static SurfaceHook? _hook;
    private static string? _uniformDecls;

    /// <summary>Bumped by every change that alters generated source (declaring a global, the helpers, the hook, the fog).</summary>
    public static int Version
    {
        get; private set;
    }

    /// <summary>True when anything global is in effect (programs then route through the generated surface programs).</summary>
    public static bool Active => _order.Count > 0 || _decls != null || _hook != null || _fog != null || _engineFeatures;   // [wyrdmark-post]

    // [wyrdmark-post] an engine feature that every surface program must be (re)built with (the volumetric fog's BDV_VOLFOG):
    // routes every material through the generated programs and rebuilds them
    private static bool _engineFeatures;
    internal static void EngineFeatureChanged(bool on)
    {
        if (on)
            _engineFeatures = true;
        Version++;
    }

    /// <summary>GLSL visible in both stages of every program (helpers, constants); may read the declared globals.</summary>
    public static string? Declarations
    {
        get => _decls; set
        {
            if (_decls == value)
                return;
            _decls = string.IsNullOrWhiteSpace(value) ? null : value;
            Version++;
        }
    }

    /// <summary>A hook applied to every built-in surface material before its own hook (compose order: global, material).</summary>
    public static SurfaceHook? Hook
    {
        get => _hook; set
        {
            if (ReferenceEquals(_hook, value))
                return;
            _hook = value;
            Version++;
        }
    }

    /// <summary>The body of <c>vec3 applyFog(vec3 color, vec3 fragPos, vec3 viewPos)</c> for every surface material (a
    /// material's own <see cref="SurfaceHook.Fog"/> wins); <c>engineFog(...)</c> is the engine's fog.</summary>
    public static string? Fog
    {
        get => _fog; set
        {
            if (_fog == value)
                return;
            _fog = string.IsNullOrWhiteSpace(value) ? null : value;
            Version++;
        }
    }

    /// <summary>Declare a global <c>uniform vec4</c> (once; recompiles programs built before).</summary>
    public static void Declare(string name, Vector4 initial) => Add(name, 4, initial, default);
    /// <summary>Declare a global <c>uniform float</c>.</summary>
    public static void Declare(string name, float initial) => Add(name, 1, new Vector4(initial, 0, 0, 0), default);
    /// <summary>Declare a global <c>uniform mat4</c>.</summary>
    public static void Declare(string name, Matrix4x4 initial) => Add(name, 6, default, initial);

    private static void Add(string name, byte kind, Vector4 v, Matrix4x4 m)
    {
        if (_values.TryGetValue(name, out var old))
        {
            if (old.Kind != kind)
                throw new InvalidOperationException($"ShaderGlobals: '{name}' is already declared with another type");
            _values[name] = new Value { Kind = kind, V = v, M = m };
            return;
        }
        _values[name] = new Value { Kind = kind, V = v, M = m };
        _order.Add(name);
        _revision++;
        _uniformDecls = null;
        Version++;
    }

    /// <summary>Set a declared vec4 global (no allocation).</summary>
    public static void Set(string name, Vector4 v)
    {
        ref var e = ref Ref(name, 4);
        e.V = v;
        _revision++;
    }
    /// <summary>Set a declared float global.</summary>
    public static void Set(string name, float v)
    {
        ref var e = ref Ref(name, 1);
        e.V = new Vector4(v, 0, 0, 0);
        _revision++;
    }
    /// <summary>Set a declared mat4 global.</summary>
    public static void Set(string name, Matrix4x4 v)
    {
        ref var e = ref Ref(name, 6);
        e.M = v;
        _revision++;
    }

    // values changed since a program last took them (programs keep their uniform values: a program is only re-sent the
    // globals when one changed, through locations resolved once)
    private static int _revision;
    private sealed class ProgramState
    {
        public Shader.Location[] Locs = Array.Empty<Shader.Location>(); public int Version = -1, Revision = -1;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Shader, ProgramState> _programs = new();

    private static ref Value Ref(string name, byte kind)
    {
        ref var e = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_values, name);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref e))
            throw new InvalidOperationException($"ShaderGlobals: '{name}' was never declared (ShaderGlobals.Declare)");
        if (e.Kind != kind)
            throw new InvalidOperationException($"ShaderGlobals: '{name}' has another type");
        return ref e;
    }

    /// <summary>Read back a vec4 / float global (tests, tools).</summary>
    public static bool TryGet(string name, out Vector4 v)
    {
        v = default;
        if (!_values.TryGetValue(name, out var e))
            return false;
        v = e.V;
        return true;
    }

    /// <summary>Remove every global (tests; recompiles).</summary>
    public static void Clear()
    {
        _values.Clear();
        _order.Clear();
        _decls = null;
        _hook = null;
        _fog = null;
        _uniformDecls = null;
        Version++;
    }

    /// <summary>The GLSL every program gets: global uniform declarations, then <see cref="Declarations"/>.</summary>
    internal static string Glsl
    {
        get
        {
            if (!Active)
                return "";
            if (_uniformDecls == null)
            {
                var sb = new StringBuilder("// ── ShaderGlobals ──\n");
                foreach (var n in _order)
                    sb.Append("uniform ").Append(_values[n].Kind switch
                    {
                        1 => "float",
                        6 => "mat4",
                        _ => "vec4"
                    }).Append(' ').Append(n).Append(";\n");
                _uniformDecls = sb.ToString();
            }
            return _decls == null ? _uniformDecls : _uniformDecls + _decls + "\n";
        }
    }

    /// <summary>Upload every global to <paramref name="s"/> (called with the frame uniforms; names a program doesn't use are skipped).</summary>
    internal static void Apply(Shader s)
    {
        if (_order.Count == 0)
            return;
        var st = _programs.GetValue(s, static _ => new ProgramState());
        if (st.Version != Version)
        {
            if (st.Locs.Length != _order.Count)
                st.Locs = new Shader.Location[_order.Count];
            for (int i = 0; i < _order.Count; i++)
                st.Locs[i] = s.UniformIfPresent(_order[i]);
            st.Version = Version;
            st.Revision = -1;
        }
        if (st.Revision == _revision)
            return;
        st.Revision = _revision;
        for (int i = 0; i < _order.Count; i++)
        {
            ref readonly var loc = ref st.Locs[i];
            if (!Shader.IsPresent(loc))
                continue;
            var e = _values[_order[i]];
            switch (e.Kind)
            {
                case 1:
                    s.SetUniform(loc, e.V.X);
                    break;
                case 6:
                    s.SetUniform(loc, e.M);
                    break;
                default:
                    s.SetUniform(loc, e.V);
                    break;
            }
        }
    }
}
