using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// "Hand-painted battlemap" post mode (Ruinarch / Dungeondraft look) for a straight top-down
/// orthographic camera. Port of the Netherreign three.js <c>MapRenderer</c> composite:
/// <list type="bullet">
/// <item>ink outlines on the LOWER side of every height step (+ faint crease lines),</item>
/// <item>top-down ambient occlusion: ground darkens next to taller things,</item>
/// <item>a painterly grade (saturation lift, tint, vignette),</item>
/// <item>the night overlay: colour × mix(1, nightAmbient + lightMap, darkness), where the light map
/// comes from a <see cref="LightPool2D"/> (thousands of additive light circles at quarter res),</item>
/// <item>an HDR sanitize/clamp so a single overflowing emissive pixel can't be smeared by bloom.</item>
/// </list>
/// <code>
/// var bm = env.PostFx.Battlemap;
/// bm.Enabled = true;
/// bm.FrameCamera(w.Camera, focusX, focusZ, pxPerUnit: 56 * dpr, Gfx.FramebufferWidth, Gfx.FramebufferHeight);
/// var light = bm.Lights.Add(x, z, radius: 3.2f, Hex.Linear(0xffc070), intensity: 1f, flicker: 0.3f);
/// bm.Darkness = clock.Darkness;
/// </code>
/// </summary>
public sealed class BattlemapSettings
{
    public bool Enabled;
    /// <summary>Outline strength 0..1 (the game fades it out when zoomed far away).</summary>
    [Range(0f, 1f)] public float Outline = 1f;
    /// <summary>Top-down AO strength 0..1.</summary>
    [Range(0f, 1f)] public float Ao = 1f;
    /// <summary>Ink colour (linear). three: 0x120c08.</summary>
    public Vector3 Ink = new(0.0060f, 0.0037f, 0.0024f);
    /// <summary>Framebuffer pixels per world unit (tile). Drives outline width and AO radius. Set by
    /// <see cref="FrameCamera"/>.</summary>
    public float PxPerUnit = 112f;
    /// <summary>0 = day, 1 = deep night.</summary>
    [Range(0f, 1f)] public float Darkness;
    /// <summary>Ambient multiplier at full darkness (linear).</summary>
    public Vector3 NightAmbient = new(0.075f, 0.09f, 0.17f);
    /// <summary>Overall tint (dusk warmth).</summary>
    public Vector3 Tint = Vector3.One;
    /// <summary>Saturation lift of the painterly grade (three: 1.08).</summary>
    public float Saturation = 1.08f;
    /// <summary>Vignette strength (three: 0.28).</summary>
    public float Vignette = 0.28f;
    /// <summary>HDR clamp before bloom (three: 8).</summary>
    public float Clamp = 8f;
    /// <summary>Night light circles.</summary>
    public LightPool2D Lights { get; } = new();

    // camera framing state (FrameCamera)
    public float FocusX, FocusZ;
    public float CameraHeight = 60f, Near = 1f, Far = 120f;

    /// <summary>Straight-down orthographic camera, north (−Z) up on screen, snapped to framebuffer
    /// pixels so painted textures never shimmer while panning.</summary>
    public void FrameCamera(Camera cam, float focusX, float focusZ, float pxPerUnit, int fbW, int fbH)
    {
        PxPerUnit = pxPerUnit;
        float hw = fbW / 2f / pxPerUnit, hh = fbH / 2f / pxPerUnit;
        float snap = 1f / pxPerUnit;
        float fx = MathF.Round(focusX / snap) * snap, fz = MathF.Round(focusZ / snap) * snap;
        FocusX = focusX;
        FocusZ = focusZ;
        cam.Position = new Vector3(fx, CameraHeight, fz);
        cam.Target = new Vector3(fx, 0f, fz);
        cam.Up = new Vector3(0f, 0f, -1f);
        cam.OrthoView(hw, hh, Near, Far);
    }

    /// <summary>World ground point → framebuffer pixel (y down).</summary>
    public Vector2 WorldToScreen(float x, float z, int fbW, int fbH) =>
        new((x - FocusX) * PxPerUnit + fbW / 2f, (z - FocusZ) * PxPerUnit + fbH / 2f);

    /// <summary>Framebuffer pixel → world ground point (x, z).</summary>
    public Vector2 ScreenToWorld(float sx, float sy, int fbW, int fbH) =>
        new(FocusX + (sx - fbW / 2f) / PxPerUnit, FocusZ + (sy - fbH / 2f) / PxPerUnit);

    /// <summary>Visible world rect (x0, z0, x1, z1).</summary>
    public Vector4 ViewRect(int fbW, int fbH)
    {
        float hw = fbW / 2f / PxPerUnit, hh = fbH / 2f / PxPerUnit;
        return new Vector4(FocusX - hw, FocusZ - hh, FocusX + hw, FocusZ + hh);
    }
}

/// <summary>A light circle of the <see cref="LightPool2D"/>. Mutate the fields freely.</summary>
public sealed class LightHandle2D
{
    public float X, Z, Radius = 4f, Intensity = 1f, Flicker;
    public Vector3 Color = new(1f, 0.72f, 0.42f);
    public bool On = true;
    internal int Slot = -1;
}

/// <summary>
/// Cheap 2D light circles for the battlemap night overlay — NOT engine lights (no per-light cost in
/// the material shaders). Each is an instanced radial-gradient quad rendered additively into a
/// quarter-resolution light map with the scene camera.
/// </summary>
public sealed class LightPool2D
{
    private readonly List<LightHandle2D?> _slots = new();
    private readonly Stack<int> _free = new();
    private float[] _data = new float[8 * 256];
    private uint _vao, _quad, _inst;
    private int _cap;
    private LightPoolShader? _shader;

    public int Count => _slots.Count - _free.Count;

    public LightHandle2D Add(float x, float z, float radius, Vector3 color, float intensity = 1f, float flicker = 0f)
    {
        var h = new LightHandle2D { X = x, Z = z, Radius = radius, Color = color, Intensity = intensity, Flicker = flicker };
        if (_free.Count > 0)
        {
            h.Slot = _free.Pop();
            _slots[h.Slot] = h;
        }
        else
        {
            h.Slot = _slots.Count;
            _slots.Add(h);
        }
        return h;
    }

    public void Remove(LightHandle2D? h)
    {
        if (h == null || h.Slot < 0 || h.Slot >= _slots.Count || _slots[h.Slot] != h)
            return;
        _slots[h.Slot] = null;
        _free.Push(h.Slot);
        h.Slot = -1;
    }

    public void Clear()
    {
        _slots.Clear();
        _free.Clear();
    }

    /// <summary>Render every light into the bound target (additive). Called by the post stack.</summary>
    internal void Render(GfxContext gl, Matrix4x4 viewProj, float time)
    {
        int n = 0;
        if (_data.Length < _slots.Count * 8)
            Array.Resize(ref _data, Math.Max(_slots.Count * 8, _data.Length * 2));
        for (int i = 0; i < _slots.Count; i++)
        {
            var h = _slots[i];
            if (h == null || !h.On || h.Intensity <= 0f || h.Radius <= 0f)
                continue;
            int o = n * 8;
            _data[o] = h.X;
            _data[o + 1] = h.Z;
            _data[o + 2] = h.Radius;
            _data[o + 3] = h.Flicker;
            _data[o + 4] = h.Color.X * h.Intensity;
            _data[o + 5] = h.Color.Y * h.Intensity;
            _data[o + 6] = h.Color.Z * h.Intensity;
            _data[o + 7] = i * 0.618f;
            n++;
        }
        if (n == 0)
            return;
        Ensure(gl, n);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _inst);
        unsafe
        {
            fixed (float* p = _data)
                gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(n * 8 * sizeof(float)), p);
        }
        _shader!.Use();
        _shader.SetUniform("u_vp", viewProj);
        _shader.SetUniform("u_time", time);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
        gl.BindVertexArray(_vao);
        gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)n);
        GLStats.IncDrawCalls(4 * n);
        gl.BindVertexArray(0);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        gl.Disable(EnableCap.Blend);
    }

    private unsafe void Ensure(GfxContext gl, int n)
    {
        _shader ??= new LightPoolShader();
        if (_vao == 0)
        {
            _vao = gl.GenVertexArray();
            gl.BindVertexArray(_vao);
            _quad = gl.GenBuffer();
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _quad);
            float[] q = { -1, -1, 1, -1, -1, 1, 1, 1 };
            fixed (float* p = q)
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(q.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
            gl.EnableVertexAttribArray(0);
            gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);
            _inst = gl.GenBuffer();
            gl.BindVertexArray(0);
        }
        if (n > _cap)
        {
            _cap = Math.Max(n, Math.Max(256, _cap * 2));
            gl.BindVertexArray(_vao);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _inst);
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_cap * 8 * sizeof(float)), null, BufferUsageARB.DynamicDraw);
            gl.EnableVertexAttribArray(1);
            gl.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 8 * sizeof(float), (void*)0);
            gl.VertexAttribDivisor(1, 1);
            gl.EnableVertexAttribArray(2);
            gl.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, 8 * sizeof(float), (void*)(4 * sizeof(float)));
            gl.VertexAttribDivisor(2, 1);
            gl.BindVertexArray(0);
        }
    }
}

internal sealed class LightPoolShader : Shader
{
    public LightPoolShader() : base("postfx_lightpool2d") => Load(Vert, Frag);
    private const string Vert = @"#version 410 core
layout(location = 0) in vec2 a_corner;
layout(location = 1) in vec4 a_posRad;   // x, z, radius, flicker
layout(location = 2) in vec4 a_color;    // rgb * intensity, seed
uniform mat4 u_vp;
uniform float u_time;
out vec2 v_uv;
out vec3 v_color;
void main() {
    v_uv = a_corner;
    float fl = a_posRad.w, s = a_color.w;
    float f = 1.0 - fl * (0.18 * sin(u_time * 9.0 + s * 37.0) * sin(u_time * 4.3 + s * 11.0) + 0.08 * sin(u_time * 23.0 + s));
    v_color = a_color.rgb * f;
    vec3 wp = vec3(a_posRad.x + a_corner.x * a_posRad.z, 0.0, a_posRad.y + a_corner.y * a_posRad.z);
    gl_Position = u_vp * vec4(wp, 1.0);
}";
    private const string Frag = @"#version 410 core
in vec2 v_uv;
in vec3 v_color;
out vec4 fragColor;
void main() {
    float d = length(v_uv);
    if (d > 1.0) discard;
    float a = pow(1.0 - d, 1.6) * 0.85 + smoothstep(1.0, 0.0, d) * 0.15;
    fragColor = vec4(v_color * a, 1.0);
}";
}

/// <summary>The battlemap composite (see <see cref="BattlemapSettings"/>).</summary>
internal sealed class BattlemapShader : Shader
{
    public BattlemapShader() : base("postfx_battlemap") => Load(FullscreenVert.Source, Frag);
    private const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_color, u_depth, u_light;
uniform mat4 u_invProj;
uniform vec2 u_texel;
uniform float u_pxPerUnit, u_outline, u_ao, u_dark, u_sat, u_vig, u_clamp;
uniform vec3 u_nightAmb, u_tint, u_ink;
uniform int u_hasLight;
out vec4 fragColor;
float height(vec2 uv) {
    float d = texture(u_depth, uv).r;
    if (d >= 0.9999) return -50.0;
    vec4 p = u_invProj * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    return p.z / p.w;          // view-space z: larger = closer to the camera = higher
}
void main() {
    vec3 col = texture(u_color, v_uv).rgb;
    if (any(isnan(col)) || any(isinf(col))) col = vec3(4.0, 3.2, 2.4);
    col = min(col, vec3(u_clamp));
    float h0 = height(v_uv);
    // ink outline: max height step to the 8 neighbours (~1.4 device px, wider when zoomed in)
    float wpx = clamp(u_pxPerUnit / 40.0, 0.9, 2.2);
    vec2 o = u_texel * wpx;
    float hN = height(v_uv + vec2(0.0, o.y)), hS = height(v_uv - vec2(0.0, o.y));
    float hE = height(v_uv + vec2(o.x, 0.0)), hW = height(v_uv - vec2(o.x, 0.0));
    float hNE = height(v_uv + o), hSW = height(v_uv - o);
    float hNW = height(v_uv + vec2(-o.x, o.y)), hSE = height(v_uv + vec2(o.x, -o.y));
    float step1 = max(max(max(hN, hS), max(hE, hW)), max(max(hNE, hSW), max(hNW, hSE))) - h0;
    float ink = smoothstep(0.035, 0.12, step1);
    float lap = abs(hN + hS + hE + hW - 4.0 * h0);
    ink = max(ink, smoothstep(0.05, 0.22, lap) * 0.55);
    // top-down AO (radius ~0.38 tile)
    float r = 0.38 * u_pxPerUnit;
    float occ = 0.0;
    for (int i = 0; i < 12; i++) {
        float a = float(i) * 0.5236 + 0.3;
        float rr = r * (0.45 + 0.55 * fract(float(i) * 0.618));
        vec2 so = vec2(cos(a), sin(a)) * rr * u_texel;
        float hd = height(v_uv + so) - h0;
        occ += clamp(hd * 3.0, 0.0, 1.0) * (1.0 - rr / (r * 1.1));
    }
    occ = clamp(occ / 6.0, 0.0, 1.0);
    col *= 1.0 - occ * 0.42 * u_ao;
    col = mix(col, u_ink * col * 0.6 + u_ink * 0.4, ink * 0.9 * u_outline);
    // painterly grade
    float l = dot(col, vec3(0.2126, 0.7152, 0.0722));
    col = mix(vec3(l), col, u_sat) * u_tint;
    // night overlay
    if (u_dark > 0.001) {
        vec3 lm = u_hasLight == 1 ? texture(u_light, v_uv).rgb : vec3(0.0);
        if (any(isnan(lm)) || any(isinf(lm))) lm = vec3(0.0);
        lm = min(lm, vec3(4.0));
        float lmL = max(lm.r, max(lm.g, lm.b));
        float l2 = dot(col, vec3(0.2126, 0.7152, 0.0722));
        col = mix(col, vec3(l2), u_dark * 0.55 * (1.0 - clamp(lmL, 0.0, 1.0)));
        col *= mix(vec3(1.0), u_nightAmb + lm, u_dark);
    }
    vec2 q = v_uv - 0.5;
    col *= 1.0 - dot(q, q) * u_vig;
    fragColor = vec4(col, 1.0);
}";
}
