using System.Numerics;
using System.Text;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>[materials] Drawing of <see cref="PointsComponent"/>, <see cref="LineComponent"/> and <see cref="Sprite3DComponent"/>:
/// opaque / cutout ones after the opaque meshes, blended ones as entries of the sorted transparent pass.</summary>
internal sealed partial class MeshRenderer
{
    private readonly List<(Matrix4x4 world, PrimitiveComponent pc)> _prims = new();
    private int _primVw = 1, _primVh = 1;
    private uint _spriteVao;

    private static readonly Dictionary<(int kind, string hook), PrimShader> _primPrograms = new();

    private static PrimShader PrimProgram(PrimitiveComponent pc)
    {
        int kind = pc.Kind;
        var h = pc.Hook;
        string key = h == null ? "" : h.Key + "\u0001" + h.Fingerprint;
        key += "\u0003" + ShaderGlobals.Version;
        if (_primPrograms.TryGetValue((kind, key), out var p))
            return p;
        p = new PrimShader(kind, h);
        _primPrograms[(kind, key)] = p;
        return p;
    }

    /// <summary>Opaque / cutout primitives, after the opaque meshes.</summary>
    private void DrawOpaquePrims(in FrameParams frame)
    {
        if (_prims.Count == 0)
            return;
        PrimShader? bound = null;
        foreach (var (world, pc) in _prims)
        {
            if (pc.Material.IsTransparent)
                continue;
            DrawPrim(pc, world, frame, ref bound);
        }
        RestoreState();
    }

    /// <summary>Blended primitives join the transparent list (sorted with the meshes by their centre).</summary>
    private void AddTransparentPrims(Vector3 camPos)
    {
        foreach (var (world, pc) in _prims)
        {
            if (!pc.Material.IsTransparent)
                continue;
            var c = Vector3.Transform(pc.SortCenter, world);
            var d = new TransparentDraw { World = world, Mat = pc.Material, Prim = pc, Recv = -1, Depth = Vector3.DistanceSquared(camPos, c) };
            if (_threeOrderActive)
            {
                d.MatId = pc.Material.SortId;
                d.Seq = _threeSeq++;
                d.Z = ThreeZ(c);
            }
            _transparent.Add(d);
        }
    }

    private void DrawPrim(PrimitiveComponent pc, in Matrix4x4 world, in FrameParams frame, ref PrimShader? bound)
    {
        var s = PrimProgram(pc);
        if (!ReferenceEquals(s, bound))
        {
            s.Use();
            s.Viewport = new Vector2(_primVw, _primVh);
            s.SetFrame(frame);
            bound = s;
        }
        var m = pc.Material;
        ApplyState(m);
        _gl.Disable(EnableCap.CullFace);
        s.SetPrim(pc, world, m);
        switch (pc)
        {
            case PointsComponent pts:
                DrawPoints(pts, s);
                break;
            case LineComponent ln:
                if (pc.Kind == 2)
                    DrawWideLine(ln, s);
                else
                    DrawThinLine(ln, s);
                break;
            case Sprite3DComponent:
                DrawSprite();
                break;
        }
        _gl.BindVertexArray(0);
    }

    // ── points: one instanced draw of camera-facing quads ──
    private unsafe void DrawPoints(PointsComponent p, PrimShader s)
    {
        const int F = 8;
        int n = Math.Min(p.Count, p.Positions.Length / 3);
        if (n <= 0)
            return;
        if (p.Vao == 0)
        {
            p.Vao = _gl.GenVertexArray();
            p.Vbo = _gl.GenBuffer();
        }
        if (p.UploadedVersion != p.Version || p.GpuCapacity < n)
        {
            var buf = System.Buffers.ArrayPool<float>.Shared.Rent(n * F);
            for (int i = 0; i < n; i++)
            {
                int o = i * F;
                buf[o] = p.Positions[i * 3];
                buf[o + 1] = p.Positions[i * 3 + 1];
                buf[o + 2] = p.Positions[i * 3 + 2];
                buf[o + 3] = p.Sizes != null && i < p.Sizes.Length ? p.Sizes[i] : 1f;
                if (p.Colors != null && p.Colors.Length >= (i + 1) * 4)
                {
                    buf[o + 4] = p.Colors[i * 4];
                    buf[o + 5] = p.Colors[i * 4 + 1];
                    buf[o + 6] = p.Colors[i * 4 + 2];
                    buf[o + 7] = p.Colors[i * 4 + 3];
                }
                else
                {
                    buf[o + 4] = buf[o + 5] = buf[o + 6] = buf[o + 7] = 1f;
                }
            }
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, p.Vbo);
            fixed (float* ptr = buf)
            {
                if (p.GpuCapacity < n)
                {
                    _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(n * F * 4), ptr, BufferUsageARB.DynamicDraw);
                    p.GpuCapacity = n;
                    p.BoundLayout = null;
                }
                else
                    _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(n * F * 4), ptr);
            }
            RenderStats.Upload(n * F * 4L);
            System.Buffers.ArrayPool<float>.Shared.Return(buf);
            p.UploadedVersion = p.Version;
        }
        _gl.BindVertexArray(p.Vao);
        if (!ReferenceEquals(p.BoundLayout, s.AttributeLayout) || p.BoundLayout == null)
        {
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, p.Vbo);
            Attrib(0, 3, F, 0, 1);
            Attrib(1, 1, F, 3, 1);
            Attrib(2, 4, F, 4, 1);
            BindCustom(p, s, divisor: 1);
            p.BoundLayout = s.AttributeLayout;
        }
        else
            RefreshCustom(p);
        _gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)n);
        GLStats.IncDrawCalls(4 * n);
    }

    // ── thin lines: hardware lines (1 px), dashes from the distance along the line ──
    private unsafe void DrawThinLine(LineComponent l, PrimShader s)
    {
        const int F = 8;
        int n = Math.Min(l.Count, l.Positions.Length / 3);
        if (n < 2)
            return;
        int verts = l.Mode == LineMode.Loop ? n + 1 : n;
        if (l.Vao == 0)
        {
            l.Vao = _gl.GenVertexArray();
            l.Vbo = _gl.GenBuffer();
        }
        if (l.UploadedVersion != l.Version || l.GpuCapacity < verts)
        {
            var d = l.LineDistances();
            var buf = System.Buffers.ArrayPool<float>.Shared.Rent(verts * F);
            for (int k = 0; k < verts; k++)
            {
                int i = k % n, o = k * F;
                buf[o] = l.Positions[i * 3];
                buf[o + 1] = l.Positions[i * 3 + 1];
                buf[o + 2] = l.Positions[i * 3 + 2];
                buf[o + 3] = d[k];
                if (l.Colors != null && l.Colors.Length >= (i + 1) * 4)
                {
                    buf[o + 4] = l.Colors[i * 4];
                    buf[o + 5] = l.Colors[i * 4 + 1];
                    buf[o + 6] = l.Colors[i * 4 + 2];
                    buf[o + 7] = l.Colors[i * 4 + 3];
                }
                else
                    buf[o + 4] = buf[o + 5] = buf[o + 6] = buf[o + 7] = 1f;
            }
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, l.Vbo);
            fixed (float* ptr = buf)
            {
                if (l.GpuCapacity < verts)
                {
                    _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(verts * F * 4), ptr, BufferUsageARB.DynamicDraw);
                    l.GpuCapacity = verts;
                    l.BoundLayout = null;
                }
                else
                    _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(verts * F * 4), ptr);
            }
            System.Buffers.ArrayPool<float>.Shared.Return(buf);
            l.UploadedVersion = l.Version;
        }
        _gl.BindVertexArray(l.Vao);
        if (l.BoundLayout == null || !ReferenceEquals(l.BoundLayout, s.AttributeLayout))
        {
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, l.Vbo);
            Attrib(0, 3, F, 0, 0);
            Attrib(1, 1, F, 3, 0);
            Attrib(2, 4, F, 4, 0);
            BindCustom(l, s, divisor: 0);
            l.BoundLayout = s.AttributeLayout ?? EmptyLayout;
        }
        else
            RefreshCustom(l);
        _gl.DrawArrays(l.Mode == LineMode.Segments ? PrimitiveType.Lines : PrimitiveType.LineStrip, 0, (uint)verts);
        GLStats.IncDrawCalls(verts);
    }

    // ── wide lines: one instanced quad (8-vertex strip with round caps) per segment ──
    private unsafe void DrawWideLine(LineComponent l, PrimShader s)
    {
        const int F = 16;
        int n = Math.Min(l.Count, l.Positions.Length / 3);
        int segs = l.Mode switch
        {
            LineMode.Segments => n / 2,
            LineMode.Strip => n - 1,
            _ => n
        };
        if (segs <= 0)
            return;
        if (l.Vao == 0)
        {
            l.Vao = _gl.GenVertexArray();
            l.Vbo = _gl.GenBuffer();
        }
        if (l.UploadedVersion != l.Version || l.GpuCapacity < segs)
        {
            var d = l.LineDistances();
            var buf = System.Buffers.ArrayPool<float>.Shared.Rent(segs * F);
            for (int k = 0; k < segs; k++)
            {
                int a = l.Mode == LineMode.Segments ? 2 * k : k, b = l.Mode == LineMode.Segments ? 2 * k + 1 : (k + 1) % n, o = k * F;
                float da = l.Mode == LineMode.Segments ? 0f : d[k], db = l.Mode == LineMode.Segments ? d[2 * k + 1] : d[k + 1];
                buf[o] = l.Positions[a * 3];
                buf[o + 1] = l.Positions[a * 3 + 1];
                buf[o + 2] = l.Positions[a * 3 + 2];
                buf[o + 3] = da;
                buf[o + 4] = l.Positions[b * 3];
                buf[o + 5] = l.Positions[b * 3 + 1];
                buf[o + 6] = l.Positions[b * 3 + 2];
                buf[o + 7] = db;
                for (int c = 0; c < 4; c++)
                {
                    buf[o + 8 + c] = l.Colors != null && l.Colors.Length >= (a + 1) * 4 ? l.Colors[a * 4 + c] : 1f;
                    buf[o + 12 + c] = l.Colors != null && l.Colors.Length >= (b + 1) * 4 ? l.Colors[b * 4 + c] : 1f;
                }
            }
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, l.Vbo);
            fixed (float* ptr = buf)
            {
                if (l.GpuCapacity < segs)
                {
                    _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(segs * F * 4), ptr, BufferUsageARB.DynamicDraw);
                    l.GpuCapacity = segs;
                    l.BoundLayout = null;
                }
                else
                    _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(segs * F * 4), ptr);
            }
            System.Buffers.ArrayPool<float>.Shared.Return(buf);
            l.UploadedVersion = l.Version;
        }
        _gl.BindVertexArray(l.Vao);
        if (l.BoundLayout == null)
        {
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, l.Vbo);
            Attrib(0, 4, F, 0, 1);
            Attrib(1, 4, F, 4, 1);
            Attrib(2, 4, F, 8, 1);
            Attrib(3, 4, F, 12, 1);
            l.BoundLayout = EmptyLayout;
        }
        _gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 8, (uint)segs);
        GLStats.IncDrawCalls(8 * segs);
    }

    private void DrawSprite()
    {
        if (_spriteVao == 0)
            _spriteVao = _gl.GenVertexArray();
        _gl.BindVertexArray(_spriteVao);
        _gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        GLStats.IncDrawCalls(4);
    }

    private static readonly AttributeLayout EmptyLayout = AttributeLayout.AssignPool(new List<(string, string)> { ("float", "_") }, new[] { 15 })!;

    private unsafe void Attrib(uint index, int size, int stride, int offset, uint divisor)
    {
        _gl.EnableVertexAttribArray(index);
        _gl.VertexAttribPointer(index, size, VertexAttribPointerType.Float, false, (uint)(stride * 4), (void*)(offset * 4));
        _gl.VertexAttribDivisor(index, divisor);
    }

    /// <summary>Custom attributes of a primitive's hook, at the program's locations (missing ones read 0, w = 1).</summary>
    private unsafe void BindCustom(PrimitiveComponent pc, PrimShader s, uint divisor)
    {
        if (s.AttributeLayout is not { } layout)
            return;
        foreach (var e in layout.Entries)
        {
            uint loc = (uint)e.Location;
            if (pc.CustomAttributes.TryGetValue(e.Name, out var a))
            {
                uint vbo = a.Ensure(_gl);
                _gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
                _gl.EnableVertexAttribArray(loc);
                _gl.VertexAttribPointer(loc, a.ItemSize, VertexAttribPointerType.Float, false, a.StrideBytes, (void*)a.OffsetBytes);
                _gl.VertexAttribDivisor(loc, divisor);
            }
            else
            {
                _gl.DisableVertexAttribArray(loc);
                _gl.VertexAttrib4(loc, 0f, 0f, 0f, 1f);
            }
        }
    }

    private void RefreshCustom(PrimitiveComponent pc)
    {
        foreach (var a in pc.CustomAttributes.Values)
            a.Ensure(_gl);
    }

    /// <summary>The program of one primitive kind (+ hook): unlit colour × vertex colour × map, alpha map, cutout, fog,
    /// HDR / in-shader output.</summary>
    internal sealed class PrimShader : MeshShader
    {
        public Vector2 Viewport;
        private readonly int _kind;
        private readonly Location _color, _flags, _cutoff, _model, _diffuse, _alphaMap, _size, _scale, _atten, _vp, _dash, _width, _world,
            _sCenter, _sRot, _sSize, _viewPos;

        public PrimShader(int kind, SurfaceHook? h) : base("prim" + kind + (h != null ? "_" + h.Key : ""))
        {
            _kind = kind;
            var attrs = AttributeLayout.ParseList(h?.Attributes);
            AttributeLayout = attrs.Count > 0 ? AttributeLayout.AssignPool(attrs, kind == 0 ? new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11 } : new[] { 3, 4, 5, 6, 7, 8 }) : null;
            string vs = BuildVs(kind, h, AttributeLayout), fs = BuildFs(kind, h);
            try
            {
                Load(vs, fs);
            }
            catch (Exception e) { throw HookShaderCommon.Annotate(e, Name, vs, fs); }
            _color = UniformIfPresent("u_color");
            _flags = UniformIfPresent("u_primFlags");
            _cutoff = UniformIfPresent("u_alphaCutoff");
            _model = UniformIfPresent("u_model");
            _diffuse = UniformIfPresent("u_diffuse");
            _alphaMap = UniformIfPresent("u_alphaMap");
            _size = UniformIfPresent("u_pointSize");
            _scale = UniformIfPresent("u_pointScale");
            _atten = UniformIfPresent("u_sizeAtten");
            _vp = UniformIfPresent("u_viewport");
            _dash = UniformIfPresent("u_dash");
            _width = UniformIfPresent("u_lineWidth");
            _world = UniformIfPresent("u_worldUnits");
            _sCenter = UniformIfPresent("u_spriteCenter");
            _sRot = UniformIfPresent("u_spriteRot");
            _sSize = UniformIfPresent("u_spriteSize");
            _viewPos = UniformIfPresent("u_viewPos");
        }

        public override void SetFrame(in FrameParams f)
        {
            SetUniform("u_proj", f.Proj);
            SetUniform("u_view", f.View);
            SetSkyFog(f);
            SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
            SetOutput(f);
            HookShaderCommon.SetHookFrame(this, f);
            if (IsPresent(_viewPos))
                SetUniform(_viewPos, f.ViewPos);
            if (IsPresent(_vp))
                SetUniform(_vp, Viewport);
            ShaderGlobals.Apply(this);
        }

        public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
        {
        }

        public void SetPrim(PrimitiveComponent pc, in Matrix4x4 world, Material m)
        {
            _ = Materials3D.White;
            SetUniform(_model, world);
            SetUniform(_color, m.ColorLinear);
            int flags = (m.DiffuseTexture != null ? 1 : 0) | (m.AlphaMap != null ? 2 : 0) | (pc.Fog ? 4 : 0) | (m.Blend is BlendMode.Opaque or BlendMode.Cutout ? 8 : 0);
            SetUniform(_flags, flags);
            SetUniform(_cutoff, m.EffectiveCutoff);
            (m.DiffuseTexture ?? Materials3D.White).Activate(0);
            SetUniform(_diffuse, 0);
            if (m.AlphaMap != null)
            {
                m.AlphaMap.Activate(SurfaceGlsl.UnitAlphaMap);
                SetUniform(_alphaMap, SurfaceGlsl.UnitAlphaMap);
            }
            else
            {
                Materials3D.White.Activate(SurfaceGlsl.UnitAlphaMap);
                SetUniform(_alphaMap, SurfaceGlsl.UnitAlphaMap);
            }
            switch (pc)
            {
                case PointsComponent p:
                    SetUniform(_size, p.Size);
                    SetUniform(_scale, Viewport.Y * 0.5f);
                    SetUniform(_atten, p.SizeAttenuation ? 1 : 0);
                    break;
                case LineComponent l:
                    SetUniform(_dash, l.Dashed ? new Vector3(l.DashSize, l.GapSize, l.DashScale) : new Vector3(0, 0, l.DashScale));
                    if (IsPresent(_width))
                    {
                        SetUniform(_width, l.Width);
                        SetUniform(_world, l.WorldUnits ? 1 : 0);
                    }
                    break;
                case Sprite3DComponent sp:
                    SetUniform(_sCenter, sp.Center);
                    SetUniform(_sRot, sp.Rotation);
                    SetUniform(_sSize, sp.Size);
                    SetUniform(_atten, sp.SizeAttenuation ? 1 : 0);
                    break;
            }
            m.ApplyUniforms(this);
            Gfx.Ctx.ActiveTexture(TextureUnit.Texture0);
        }

        private static string Block(string? code, string label) => string.IsNullOrWhiteSpace(code) ? "" : $"    // ── hook: {label} ──\n    {{\n{code}\n    }}\n";

        private static string HookVaryings(SurfaceHook? h, string q)
        {
            if (h == null || string.IsNullOrWhiteSpace(h.Varyings))
                return "";
            var sb = new StringBuilder();
            foreach (var raw in h.Varyings.Split(';'))
            {
                var d = raw.Trim();
                if (d.Length > 0)
                    sb.Append(q).Append(' ').Append(d).Append(";\n");
            }
            return sb.ToString();
        }

        private static string Common(SurfaceHook? h, bool fragment) =>
            "uniform float u_time;\nuniform vec3 u_cameraPos;\n" + ShaderGlobals.Glsl + HookVaryings(h, fragment ? "in" : "out") +
            (string.IsNullOrWhiteSpace(h?.Uniforms) ? "" : SurfaceGlsl.DedupUniforms("uniform float u_time;\nuniform vec3 u_cameraPos;\n" + ShaderGlobals.Glsl, h!.Uniforms!) + "\n") +
            (fragment ? (h?.FragmentHelpers ?? "") : (h?.VertexHelpers ?? "")) + "\n";

        private static string BuildVs(int kind, SurfaceHook? h, AttributeLayout? layout)
        {
            var sb = new StringBuilder("#version 410 core\n");
            sb.Append("uniform mat4 u_proj, u_view, u_model;\nuniform vec2 u_viewport;\n");
            sb.Append("out vec2 v_uv; out vec4 v_color; out vec3 v_worldPos; out float v_lineDist; out vec2 v_cap;\n");
            if (layout != null)
                sb.Append(layout.Declarations());
            switch (kind)
            {
                case 0:
                    sb.Append("layout(location = 0) in vec3 i_pos;\nlayout(location = 1) in float i_size;\nlayout(location = 2) in vec4 i_color;\nuniform float u_pointSize, u_pointScale;\nuniform int u_sizeAtten;\n");
                    sb.Append(Common(h, false));
                    sb.Append("void main() {\n    vec2 corner = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));\n    vec3 center = i_pos;\n    float size = u_pointSize * i_size;\n    vec4 vcolor = i_color;\n");
                    sb.Append(Block(h?.Vertex, "Vertex"));
                    sb.Append(@"    vec4 world = u_model * vec4(center, 1.0);
    vec4 view = u_view * world;
    bool persp = u_proj[2][3] != 0.0;
    float px = (u_sizeAtten != 0 && persp) ? size * u_pointScale / max(-view.z, 1e-4) : size;
    vec4 clip = u_proj * view;
    clip.xy += (corner - 0.5) * (px * 2.0 / u_viewport) * clip.w;
    gl_Position = clip;
    v_uv = vec2(corner.x, 1.0 - corner.y);
    v_color = vcolor; v_worldPos = world.xyz; v_lineDist = 0.0; v_cap = vec2(0.0);
}");
                    break;
                case 1:
                    sb.Append("layout(location = 0) in vec3 a_pos;\nlayout(location = 1) in float a_dist;\nlayout(location = 2) in vec4 a_color;\nuniform vec3 u_dash;\n");
                    sb.Append(Common(h, false));
                    sb.Append("void main() {\n    vec3 pos = a_pos;\n    vec4 vcolor = a_color;\n    float lineDist = a_dist * u_dash.z;\n");
                    sb.Append(Block(h?.Vertex, "Vertex"));
                    sb.Append(@"    vec4 world = u_model * vec4(pos, 1.0);
    gl_Position = u_proj * u_view * world;
    v_uv = vec2(0.0); v_color = vcolor; v_worldPos = world.xyz; v_lineDist = lineDist; v_cap = vec2(0.0);
}");
                    break;
                case 2:
                    sb.Append("layout(location = 0) in vec4 i_a;\nlayout(location = 1) in vec4 i_b;\nlayout(location = 2) in vec4 i_ca;\nlayout(location = 3) in vec4 i_cb;\nuniform vec3 u_dash;\nuniform float u_lineWidth;\nuniform int u_worldUnits;\n");
                    sb.Append(Common(h, false));
                    sb.Append(@"void main() {
    int id = gl_VertexID;
    vec2 q = vec2((id & 1) == 0 ? -1.0 : 1.0, 2.0 - float(id >> 1));   // 8-vertex strip: end cap, body, start cap
    vec4 wa = u_model * vec4(i_a.xyz, 1.0), wb = u_model * vec4(i_b.xyz, 1.0);
    vec4 ca = u_proj * u_view * wa, cb = u_proj * u_view * wb;
    // keep both ends in front of the camera
    const float eps = 1e-4;
    if (ca.w < eps && cb.w >= eps) ca = mix(ca, cb, (eps - ca.w) / (cb.w - ca.w));
    if (cb.w < eps && ca.w >= eps) cb = mix(cb, ca, (eps - cb.w) / (ca.w - cb.w));
    vec2 sa = ca.xy / ca.w * u_viewport * 0.5, sb = cb.xy / cb.w * u_viewport * 0.5;   // pixels
    vec2 dir = sb - sa; float len = length(dir); dir = len > 1e-6 ? dir / len : vec2(1.0, 0.0);
    vec2 perp = vec2(-dir.y, dir.x);
    bool atEnd = q.y > 0.5;
    vec4 c = atEnd ? cb : ca;
    vec2 off = perp * q.x;
    if (q.y > 1.5) off += dir;
    if (q.y < -0.5) off -= dir;
    float wpx = u_worldUnits != 0 ? u_lineWidth * u_proj[1][1] * u_viewport.y * 0.5 / max(c.w, eps) : u_lineWidth;
    c.xy += off * (wpx * 0.5) * 2.0 / u_viewport * c.w;
    gl_Position = c;
    v_color = atEnd ? i_cb : i_ca;
    v_lineDist = (atEnd ? i_b.w : i_a.w) * u_dash.z;
    v_cap = vec2(q.x, q.y > 1.5 ? q.y - 1.0 : (q.y < -0.5 ? q.y : 0.0));
    v_worldPos = (atEnd ? wb : wa).xyz; v_uv = vec2(0.0);
}");
                    break;
                default:
                    sb.Append("uniform vec2 u_spriteCenter, u_spriteSize;\nuniform float u_spriteRot;\nuniform int u_sizeAtten;\n");
                    sb.Append(Common(h, false));
                    sb.Append("void main() {\n    vec2 q = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1)) - 0.5;\n    vec4 mv = u_view * u_model * vec4(0.0, 0.0, 0.0, 1.0);\n" +
                              "    vec2 scale = vec2(length(u_model[0].xyz), length(u_model[1].xyz)) * u_spriteSize;\n    if (u_sizeAtten == 0 && u_proj[2][3] != 0.0) scale *= -mv.z;\n" +
                              "    vec2 corner = (q - (u_spriteCenter - 0.5)) * scale;\n    vec4 vcolor = vec4(1.0);\n");
                    sb.Append(Block(h?.Vertex, "Vertex"));
                    sb.Append(@"    float cr = cos(u_spriteRot), sr = sin(u_spriteRot);
    mv.xy += vec2(cr * corner.x - sr * corner.y, sr * corner.x + cr * corner.y);
    gl_Position = u_proj * mv;
    v_uv = vec2(q.x + 0.5, 0.5 - q.y);
    v_color = vcolor; v_worldPos = u_model[3].xyz; v_lineDist = 0.0; v_cap = vec2(0.0);
}");
                    break;
            }
            return sb.ToString();
        }

        private static string BuildFs(int kind, SurfaceHook? h)
        {
            var sb = new StringBuilder("#version 410 core\n");
            sb.Append("in vec2 v_uv; in vec4 v_color; in vec3 v_worldPos; in float v_lineDist; in vec2 v_cap;\nout vec4 fragColor;\n");
            sb.Append("uniform vec4 u_color;\nuniform sampler2D u_diffuse;\nuniform sampler2D u_alphaMap;\nuniform int u_primFlags;\nuniform float u_alphaCutoff;\nuniform int u_hdrOut;\nuniform vec3 u_viewPos;\nuniform vec3 u_dash;\n");
            sb.Append(SkyShader.SkyGlsl).Append(SkyShader.FogGlsl).Append(SurfaceGlsl.OutputGlsl);
            sb.Append(Common(h, true));
            sb.Append("void main() {\n    vec2 pointCoord = v_uv, spriteUv = v_uv;\n    float lineDist = v_lineDist;\n    vec4 color = u_color * v_color;\n");
            if (kind is 0 or 3)
                sb.Append("    if ((u_primFlags & 1) != 0) color *= texture(u_diffuse, v_uv);\n    if ((u_primFlags & 2) != 0) color.a *= texture(u_alphaMap, v_uv).g;\n");
            if (kind is 1 or 2)
                sb.Append("    if (u_dash.x > 0.0 && mod(lineDist, u_dash.x + u_dash.y) > u_dash.x) discard;\n");
            if (kind == 2)
                sb.Append("    if (u_dash.x <= 0.0 && abs(v_cap.y) > 0.0 && dot(v_cap, v_cap) > 1.0) discard;\n");
            sb.Append(Block(h?.Fragment, "Fragment"));
            sb.Append(@"    if (u_alphaCutoff > 0.0 && color.a < u_alphaCutoff) discard;
    vec3 c = color.rgb;
    if ((u_primFlags & 4) != 0) c = applyFog(c, v_worldPos, u_viewPos);
    if (u_hdrOut == 0) c = min(c, vec3(1.0));
    if (u_outMode != 0) c = outputTransform(c);
    fragColor = vec4(c, color.a);
    if (u_threeAlpha != 0 && (u_primFlags & 8) != 0) fragColor.a = 1.0;
}");
            return sb.ToString();
        }
    }
}
