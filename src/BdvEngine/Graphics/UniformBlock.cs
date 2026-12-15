using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A set of named uniform values stored unboxed (animating one every frame allocates nothing), plus sampler
/// bindings. Backs <see cref="Material"/>'s custom uniforms and a <see cref="SurfaceHook"/>'s shared ones.
/// </summary>
internal sealed class UniformBlock
{
    private struct Value
    {
        public byte Kind;        // 1 float, 2 int, 3 vec2, 4 vec3, 5 vec4, 6 mat4, 7 vec4[] ([malleus-environment])
        public int I;
        public Vector4 V;
        public Matrix4x4 M;
        public Vector4[]? A;     // [malleus-environment] vec4 array (owned by the caller; edited in place, uploaded every Apply)
        public string? A0;       // [malleus-environment] "name[0]" (resolved once, no per-draw string building)
    }

    private readonly Dictionary<string, Value> _values = new();
    private Dictionary<string, Texture>? _textures;

    public bool IsEmpty => _values.Count == 0 && (_textures == null || _textures.Count == 0);

    public void Set(string name, float v) => _values[name] = new Value { Kind = 1, V = new Vector4(v, 0, 0, 0) };
    public void Set(string name, int v) => _values[name] = new Value { Kind = 2, I = v };
    public void Set(string name, Vector2 v) => _values[name] = new Value { Kind = 3, V = new Vector4(v, 0, 0) };
    public void Set(string name, Vector3 v) => _values[name] = new Value { Kind = 4, V = new Vector4(v, 0) };
    public void Set(string name, Vector4 v) => _values[name] = new Value { Kind = 5, V = v };
    public void Set(string name, Matrix4x4 v) => _values[name] = new Value { Kind = 6, M = v };
    public void Set(string name, Texture t)
    {
        _textures ??= new();
        _textures[name] = t;
    }
    /// <summary>[malleus-environment] A <c>uniform vec4 name[N]</c> array (three.js uniform arrays): the block keeps the
    /// caller's array and uploads <paramref name="count"/> elements (all when −1) on every Apply, so editing the array in
    /// place each frame allocates nothing.</summary>
    public void Set(string name, Vector4[] values, int count = -1)
    {
        string a0 = _values.TryGetValue(name, out var old) && old.A0 != null ? old.A0 : name + "[0]";
        _values[name] = new Value { Kind = 7, A = values, I = count < 0 ? values.Length : Math.Min(count, values.Length), A0 = a0 };
    }

    /// <summary>[integration] True when one of the block's textures is <paramref name="t"/> (no allocation).</summary>
    internal bool HasTexture(Texture t)
    {
        if (_textures == null)
            return false;
        foreach (var v in _textures.Values)
        if (ReferenceEquals(v, t))
            return true;
        return false;
    }

    public bool TryGet(string name, out float value)
    {
        value = 0;
        if (!_values.TryGetValue(name, out var u))
            return false;
        value = u.Kind == 2 ? u.I : u.V.X;
        return u.Kind != 6 && u.Kind != 7;
    }

    public bool TryGet(string name, out Vector4 value)
    {
        value = default;
        if (!_values.TryGetValue(name, out var u) || u.Kind == 6 || u.Kind == 7)
            return false;
        value = u.Kind == 2 ? new Vector4(u.I, 0, 0, 0) : u.V;
        return true;
    }

    public void CopyFrom(UniformBlock src)
    {
        foreach (var (k, v) in src._values)
            _values[k] = v;
        if (src._textures != null)
        {
            _textures ??= new();
            foreach (var (k, t) in src._textures)
                _textures[k] = t;
        }
    }

    /// <summary>[malleus-environment] Upload a vec4 array through the program's cached location of "name[0]" (both backends:
    /// <see cref="Shader.SetUniformFloats"/>); an array the program does not use is skipped.</summary>
    private static unsafe void SetArray(Shader shader, in Value u)
    {
        if (u.A == null || u.I <= 0)
            return;
        var loc = shader.UniformIfPresent(u.A0!);
        if (!Shader.IsPresent(loc))
            return;
        fixed (Vector4* p = u.A)
            shader.SetUniformFloats(loc, (float*)p, 4, u.I);
    }

    /// <summary>[materials] Units the engine binds itself are skipped: 9–15 (environment probe, BRDF table, scene colour, spot
    /// shadow array, sun cascades, joint buffer, alpha map / batch items), 16–23 (physical-layer maps) and 31 (point-light
    /// cubes). Custom textures take 5–8, then 24–30.</summary>
    internal static int NextUnit(int u) => u is >= 9 and <= 23 ? 24 : u is 30 or 31 ? 32 : u;   // [wyrdmark-post] 30 = the volumetric fog

    /// <summary>Upload to <paramref name="shader"/>. Samplers take texture units from <paramref name="unit"/>
    /// upward (5+: the surface shader owns 0-4).</summary>
    public void Apply(Shader shader, ref int unit)
    {
        if (_textures != null && _textures.Count > 0)
        {
            foreach (var (name, tex) in _textures)
            {
                unit = NextUnit(unit);   // [materials] skip the units the engine binds itself
                tex.Activate(unit);
                shader.SetUniform(name, unit);
                unit++;
            }
            Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        }
        foreach (var (name, u) in _values)
        {
            try
            {
                switch (u.Kind)
                {
                    case 1:
                        shader.SetUniform(name, u.V.X);
                        break;
                    case 2:
                        shader.SetUniform(name, u.I);
                        break;
                    case 3:
                        shader.SetUniform(name, new Vector2(u.V.X, u.V.Y));
                        break;
                    case 4:
                        shader.SetUniform(name, new Vector3(u.V.X, u.V.Y, u.V.Z));
                        break;
                    case 5:
                        shader.SetUniform(name, u.V);
                        break;
                    case 6:
                        shader.SetUniform(name, u.M);
                        break;
                    case 7:
                        SetArray(shader, u);
                        break;   // [malleus-environment]
                }
            }
            catch
            {
                // uniform not active in this (non-lenient) shader; skip
            }
        }
    }
}
