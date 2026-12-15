using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>three.js <c>Uniform</c> (<c>{ value: ... }</c>). Values: double/int/bool, Vector2/3/4, Color, Matrix3/4,
/// Texture, and arrays (double[], float[], Vector2[]/Vector3[]/Vector4[], Color[], Matrix4[]).</summary>
public class Uniform
{
    // A number is kept unboxed: `number = t` (or the renderer reading it) allocates nothing. `value = t` still boxes at the
    // call site (C#), but the box is kept, so reading value back doesn't box again.
    private object? _value;
    private double _num;
    private bool _isNum;
    /// <summary>three's <c>uniform.value</c>.</summary>
    public object? value
    {
        get => _isNum ? (_value ??= _num) : _value;
        set
        {
            if (value is double d)
            {
                _num = d;
                _isNum = true;
            }
            else
                _isNum = false;
            _value = value;
        }
    }
    /// <summary>Allocation-free numeric value (the same slot as <see cref="value"/>): <c>u["uTime"].number = t</c> every frame.</summary>
    public double number
    {
        get => _isNum ? _num : TypedArray.ToNumber(_value);
        set
        {
            if (!_isNum || _num != value)
            {
                _num = value;
                _isNum = true;
                _value = null;
            }
        }
    }
    internal bool IsNumber => _isNum;
    internal double Number => _num;
    public Uniform()
    {
    }
    public Uniform(object? value) => this.value = value;
    public Uniform clone() => new(value switch
    {
        Vector2 v => v.clone(),
        Vector3 v => v.clone(),
        Vector4 v => v.clone(),
        Color c => c.clone(),
        Matrix3 m => m.clone(),
        Matrix4 m => m.clone(),
        Quaternion q => q.clone(),
        _ => value,
    });
}

/// <summary>
/// three's <c>uniforms</c> object. Indexable (<c>uniforms["time"].value = t</c>) and dynamic, so the JS spelling works
/// through a <c>dynamic</c> member: <c>material.uniforms.time.value = t</c>; <c>shader.uniforms.uTime = new Uniform(0.0)</c>.
/// </summary>
public class Uniforms : DynamicObject, IEnumerable<KeyValuePair<string, Uniform>>
{
    private readonly Dictionary<string, Uniform> _map = new();
    internal int _structVersion;
    public Uniform this[string name]
    {
        get => _map[name];
        set
        {
            if (!_map.ContainsKey(name))
                _structVersion++;
            _map[name] = value;
        }
    }
    public bool ContainsKey(string name) => _map.ContainsKey(name);
    public bool TryGetValue(string name, out Uniform u) => _map.TryGetValue(name, out u!);
    public void Add(string name, Uniform u) => this[name] = u;
    public bool Remove(string name)
    {
        _structVersion++;
        return _map.Remove(name);
    }
    public int Count => _map.Count;
    public IEnumerable<string> Keys => _map.Keys;
    internal Dictionary<string, Uniform> Map => _map;
    public override bool TryGetMember(GetMemberBinder binder, out object? result)
    {
        var ok = _map.TryGetValue(binder.Name, out var u);
        result = u;
        return ok;
    }
    public override bool TrySetMember(SetMemberBinder binder, object? value)
    {
        this[binder.Name] = ToUniform(value);
        return true;
    }
    /// <summary>A <see cref="Uniform"/>, or an anonymous <c>new { value = ... }</c> (three's <c>{ value: ... }</c>), or a raw value.</summary>
    internal static Uniform ToUniform(object? v)
    {
        if (v is Uniform u)
            return u;
        if (OptionBag.IsValueBox(v, out var boxed))
            return new Uniform(boxed);
        return new Uniform(v);
    }
    /// <summary>Build from an anonymous object: <c>new { time = new { value = 0.0 }, map = new { value = tex } }</c>.</summary>
    public static Uniforms From(object? bag)
    {
        if (bag is Uniforms us)
            return us;
        var r = new Uniforms();
        foreach (var (k, v) in OptionBag.Pairs(bag))
            r[k] = ToUniform(v);
        return r;
    }
    /// <summary>JS <c>Object.assign(shader.uniforms, u)</c> → <c>shader.uniforms.assign(u)</c>: copies the entries by
    /// reference (the same <see cref="Uniform"/> objects, so later <c>u.uTime.value = t</c> reaches the shader).</summary>
    public Uniforms assign(object? bag)
    {
        foreach (var (k, v) in From(bag).ToList())
            this[k] = v;
        return this;
    }
    public override IEnumerable<string> GetDynamicMemberNames() => _map.Keys;
    public IEnumerator<KeyValuePair<string, Uniform>> GetEnumerator() => _map.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _map.GetEnumerator();
    /// <summary>three's <c>UniformsUtils.clone</c>.</summary>
    public Uniforms clone()
    {
        var u = new Uniforms();
        foreach (var (k, v) in _map)
            u[k] = v.clone();
        return u;
    }
}

/// <summary>three.js <c>UniformsUtils</c>.</summary>
public static class UniformsUtils
{
    public static Uniforms clone(Uniforms src) => src.clone();
    public static Uniforms merge(params Uniforms[] uniforms)
    {
        var m = new Uniforms();
        foreach (var u in uniforms)
        foreach (var (k, v) in u)
            m[k] = v.clone();
        return m;
    }
}

/// <summary>
/// three.js <c>ShaderMaterial</c>: your GLSL with three's prefix — built-in uniforms <c>projectionMatrix modelViewMatrix
/// modelMatrix viewMatrix normalMatrix cameraPosition isOrthographic</c>, attributes <c>position normal uv</c> (+<c>color</c>
/// with <see cref="Material.vertexColors"/>), any custom <c>attribute</c> the geometry provides, <c>varying</c>,
/// <c>gl_FragColor</c>, <c>texture2D</c>, and three's <c>#include &lt;chunk&gt;</c>s. Compiled to the engine's GLSL 4.1
/// pipeline (static / instanced / skinned variants).
/// </summary>
public class ShaderMaterial : Material
{
    private Uniforms _uniforms = new();
    /// <summary>three's <c>uniforms: { time: { value: 0 } }</c> → <c>uniforms = new { time = new { value = 0.0 } }</c> (or a
    /// <see cref="Uniforms"/>); dynamic access as in JS: <c>material.uniforms.time.value = t</c>.</summary>
    public dynamic uniforms
    {
        get => _uniforms; set => _uniforms = Uniforms.From((object?)value);
    }
    internal Uniforms UniformsObject => _uniforms;
    public string vertexShader = DefaultVertex, fragmentShader = DefaultFragment;
    public double linewidth = 1;
    public bool lights, clipping;
    public string? glslVersion;
    public bool uniformsNeedUpdate;
    public string? index0AttributeName;
    public readonly Dictionary<string, object?> extensions = new() { ["clipCullDistance"] = false, ["multiDraw"] = false };
    public virtual bool isShaderMaterial => true;
    public virtual bool isRawShaderMaterial => false;

    public ShaderMaterial()
    {
        type = "ShaderMaterial";
        defines = new();
        fog = false;
        forceSinglePass = true;
    }
    public ShaderMaterial(object? parameters) : this() { setValues(parameters); }

    protected override Material Detach()
    {
        var c = (ShaderMaterial)base.Detach();
        c._uniforms = _uniforms.clone();
        return c;
    }

    public const string DefaultVertex = "void main() {\n\tgl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );\n}";
    public const string DefaultFragment = "void main() {\n\tgl_FragColor = vec4( 1.0, 0.0, 0.0, 1.0 );\n}";
}

/// <summary>three.js <c>RawShaderMaterial</c>: no prefix — declare your own attributes/uniforms (three's names are
/// recognised and bound: <c>position normal uv color</c>, <c>projectionMatrix modelViewMatrix ...</c>). <c>#version</c> and
/// <c>precision</c> lines are accepted and replaced.</summary>
public class RawShaderMaterial : ShaderMaterial
{
    public override bool isRawShaderMaterial => true;
    public RawShaderMaterial()
    {
        type = "RawShaderMaterial";
    }
    public RawShaderMaterial(object? parameters) : this() { setValues(parameters); }
}
