using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

internal sealed class EditorProgram : Shader
{
    public EditorProgram(string name, string vs, string fs) : base(name) { LenientUniforms = true; Load(vs, fs); }
}

/// <summary>Passes (Gfx.Ctx: GL or WebGPU) the editor draws into the viewport after the game: the ground grid and the selection outline
/// (a mask of the selected meshes — static, skinned, instanced — edge-detected and composited over the picture).</summary>
internal sealed class EditorOverlays : IDisposable
{
    private GfxContext Gl => Gfx.Ctx;   // [wave 3 editor] backend-neutral (GL: the same calls)
    private EditorProgram? _grid, _mask, _maskSkinned, _outline;
    private uint _gridVao, _gridVbo, _emptyVao;
    private int _gridVerts;
    private uint _maskFbo, _maskTex;
    private int _maskW, _maskH;
    private readonly Matrix4x4[] _palette = new Matrix4x4[Skin.MaxJoints];

    private const string GridVs = """
        #version 410 core
        layout(location = 0) in vec3 a_pos;
        uniform mat4 u_vp; uniform float u_scale; uniform vec3 u_offset;
        out vec3 v_world;
        void main() { vec3 w = a_pos * u_scale + u_offset; v_world = w; gl_Position = u_vp * vec4(w, 1.0); }
        """;
    private const string GridFs = """
        #version 410 core
        in vec3 v_world; out vec4 o_color;
        uniform vec4 u_color; uniform vec3 u_center; uniform float u_fade;
        void main() {
            float d = distance(v_world.xz, u_center.xz);
            float a = u_color.a * (1.0 - smoothstep(u_fade * 0.35, u_fade, d));
            if (a <= 0.002) discard;
            o_color = vec4(u_color.rgb, a);
        }
        """;
    private const string MaskVs = """
        #version 410 core
        layout(location = 0) in vec3 a_pos;
        uniform mat4 u_vp; uniform mat4 u_model;
        void main() { gl_Position = u_vp * u_model * vec4(a_pos, 1.0); }
        """;
    private const string MaskSkinnedVs = """
        #version 410 core
        layout(location = 0) in vec3 a_pos;
        layout(location = 3) in vec4 a_joints;
        layout(location = 4) in vec4 a_weights;
        uniform mat4 u_vp; uniform mat4 u_joints[64];
        void main() {
            float ws = a_weights.x + a_weights.y + a_weights.z + a_weights.w;
            vec4 p = vec4(a_pos, 1.0);
            vec4 s = ws > 1e-5 ? (a_weights.x * (u_joints[int(a_joints.x)] * p) + a_weights.y * (u_joints[int(a_joints.y)] * p)
                                + a_weights.z * (u_joints[int(a_joints.z)] * p) + a_weights.w * (u_joints[int(a_joints.w)] * p)) / ws : p;
            gl_Position = u_vp * vec4(s.xyz, 1.0);
        }
        """;
    private const string MaskFs = """
        #version 410 core
        out vec4 o_color;
        void main() { o_color = vec4(1.0); }
        """;
    private const string FullVs = """
        #version 410 core
        out vec2 v_uv;
        void main() {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            v_uv = p; gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;
    private const string OutlineFs = """
        #version 410 core
        in vec2 v_uv; out vec4 o_color;
        uniform sampler2D u_mask; uniform vec2 u_texel; uniform float u_width; uniform vec4 u_color; uniform float u_fill;
        void main() {
            float c = texture(u_mask, v_uv).r;
            float m = 0.0;
            for (int i = 0; i < 12; i++) {
                float a = float(i) * 0.5235988;
                m = max(m, texture(u_mask, v_uv + vec2(cos(a), sin(a)) * u_texel * u_width).r);
                m = max(m, texture(u_mask, v_uv + vec2(cos(a), sin(a)) * u_texel * u_width * 0.5).r);
            }
            if (c > 0.5) { if (u_fill <= 0.0) discard; o_color = vec4(u_color.rgb, u_fill); return; }
            if (m < 0.5) discard;
            o_color = u_color;
        }
        """;

    private void Ensure()
    {
        if (_grid != null)
            return;
        _grid = new EditorProgram("editor_grid", GridVs, GridFs);
        _mask = new EditorProgram("editor_mask", MaskVs, MaskFs);
        _maskSkinned = new EditorProgram("editor_mask_skinned", MaskSkinnedVs, MaskFs);
        _outline = new EditorProgram("editor_outline", FullVs, OutlineFs);
        _emptyVao = Gl.GenVertexArray();
        // grid: 201 lines each way over [-100, 100], unit spacing (scaled per frame)
        var v = new List<float>();
        for (int i = -100; i <= 100; i++)
        {
            v.AddRange(new float[] { i, 0, -100, i, 0, 100 });
            v.AddRange(new float[] { -100, 0, i, 100, 0, i });
        }
        _gridVerts = v.Count / 3;
        _gridVao = Gl.GenVertexArray();
        _gridVbo = Gl.GenBuffer();
        Gl.BindVertexArray(_gridVao);
        Gl.BindBuffer(BufferTargetARB.ArrayBuffer, _gridVbo);
        var arr = v.ToArray();
        unsafe
        {
            fixed (float* p = arr)
                Gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(arr.Length * 4), p, BufferUsageARB.StaticDraw);
            Gl.EnableVertexAttribArray(0);
            Gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 12, (void*)0);
        }
        Gl.BindVertexArray(0);
    }

    /// <summary>XZ grid around the camera's focus, two densities, fading out with distance.</summary>
    public void DrawGrid(Camera cam, Vector3 focus, float distance, int fbw, int fbh, bool depthAware)
    {
        Ensure();
        var vp = cam.ViewMatrix * cam.ProjectionMatrix(Math.Max(1, (int)(fbw)), Math.Max(1, (int)(fbh)));
        float step = MathF.Pow(10f, MathF.Floor(MathF.Log10(MathF.Max(distance, 0.5f) / 4f)));
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.Enable(EnableCap.Blend);
        Gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        Gl.Disable(EnableCap.CullFace);
        if (depthAware)
        {
            Gl.Enable(EnableCap.DepthTest);
            Gl.DepthFunc(DepthFunction.Lequal);
        }
        else
            Gl.Disable(EnableCap.DepthTest);
        Gl.DepthMask(false);
        _grid!.Use();
        _grid.SetUniform("u_vp", vp);
        _grid.SetUniform("u_center", focus);
        float alpha = depthAware ? 1f : 0.55f;
        foreach (var (s, a) in new[] { (step, 0.16f), (step * 10f, 0.30f) })
        {
            var off = new Vector3(MathF.Round(focus.X / (s * 10)) * s * 10, 0, MathF.Round(focus.Z / (s * 10)) * s * 10);
            _grid.SetUniform("u_scale", s);
            _grid.SetUniform("u_offset", off);
            _grid.SetUniform("u_fade", MathF.Max(s * 60f, distance * 3f));
            _grid.SetUniform("u_color", new Vector4(0.75f, 0.78f, 0.85f, a * alpha));
            Gl.BindVertexArray(_gridVao);
            Gl.DrawArrays(PrimitiveType.Lines, 0, (uint)_gridVerts);
        }
        Gl.BindVertexArray(0);
        Gl.DepthMask(true);
        Gl.Disable(EnableCap.DepthTest);
    }

    // ── [wyrdmark-editor] world debug lines (EditorDebugLines): one dynamic buffer, two draws (visible + hidden ghost) ──
    private EditorProgram? _lines;
    private uint _linesVao, _linesVbo;
    private int _linesCapBytes;
    private const string LinesVs = """
        #version 410 core
        layout(location = 0) in vec3 a_pos;
        layout(location = 1) in vec4 a_col;
        uniform mat4 u_vp;
        out vec4 v_col;
        void main() { v_col = a_col; gl_Position = u_vp * vec4(a_pos, 1.0); }
        """;
    private const string LinesFs = """
        #version 410 core
        in vec4 v_col; out vec4 o_color;
        uniform float u_alpha;
        void main() { o_color = vec4(v_col.rgb, v_col.a * u_alpha); }
        """;

    /// <summary>[wyrdmark-editor] Draw the frame's debug lines over the current framebuffer (the viewport's). Depth-aware: the
    /// visible parts at full strength, the parts behind the scene at <paramref name="hiddenAlpha"/>; otherwise everything at
    /// <paramref name="flatAlpha"/>.</summary>
    public unsafe void DrawLines(EditorDebugLines lines, Camera cam, int vw, int vh, int fbw, int fbh, bool depthAware, float hiddenAlpha = 0.22f, float flatAlpha = 0.85f)
    {
        if (lines.Vertices == 0)
            return;
        Ensure();
        if (_lines == null)
        {
            _lines = new EditorProgram("editor_world_lines", LinesVs, LinesFs);
            _linesVao = Gl.GenVertexArray();
            _linesVbo = Gl.GenBuffer();
        }
        int bytes = lines.Vertices * 7 * 4;
        Gl.BindVertexArray(_linesVao);
        Gl.BindBuffer(BufferTargetARB.ArrayBuffer, _linesVbo);
        fixed (float* p = lines.V)
        {
            if (bytes > _linesCapBytes)
            {
                _linesCapBytes = Math.Max(bytes, Math.Max(64 * 1024, _linesCapBytes * 2));
                Gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)_linesCapBytes, null, BufferUsageARB.DynamicDraw);
            }
            Gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)bytes, p);
        }
        Gl.EnableVertexAttribArray(0);
        Gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 28, (void*)0);
        Gl.EnableVertexAttribArray(1);
        Gl.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 28, (void*)12);
        var vp = cam.ViewMatrix * cam.ProjectionMatrix(Math.Max(1, vw), Math.Max(1, vh));
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.Enable(EnableCap.Blend);
        Gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        Gl.Disable(EnableCap.CullFace);
        Gl.DepthMask(false);
        _lines.Use();
        _lines.SetUniform("u_vp", vp);
        if (depthAware)
        {
            Gl.Enable(EnableCap.DepthTest);
            Gl.DepthFunc(DepthFunction.Greater);                  // behind the scene: a faint ghost
            _lines.SetUniform("u_alpha", hiddenAlpha);
            Gl.DrawArrays(PrimitiveType.Lines, 0, (uint)lines.Vertices);
            Gl.DepthFunc(DepthFunction.Lequal);                   // in front: full strength
            _lines.SetUniform("u_alpha", 1f);
            Gl.DrawArrays(PrimitiveType.Lines, 0, (uint)lines.Vertices);
        }
        else
        {
            Gl.Disable(EnableCap.DepthTest);
            _lines.SetUniform("u_alpha", flatAlpha);
            Gl.DrawArrays(PrimitiveType.Lines, 0, (uint)lines.Vertices);
        }
        Gl.BindVertexArray(0);
        Gl.DepthMask(true);
        Gl.DepthFunc(DepthFunction.Lequal);
        Gl.Disable(EnableCap.DepthTest);
    }

    /// <summary>Outline everything <paramref name="node"/> draws (or one instance of it) over the current framebuffer.</summary>
    public void DrawOutline(SimObject node, int instance, Camera cam, int vw, int vh, int fbw, int fbh, uint targetFbo, Vector4 color, float widthPx)
    {
        Ensure();
        EnsureMask(fbw, fbh);
        var vp = cam.ViewMatrix * cam.ProjectionMatrix(vw, vh);
        Gl.BindFramebuffer(FramebufferTarget.Framebuffer, _maskFbo);
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.ClearColor(0, 0, 0, 0);
        Gl.Clear(ClearBufferMask.ColorBufferBit);
        Gl.Disable(EnableCap.DepthTest);
        Gl.Disable(EnableCap.CullFace);
        Gl.Disable(EnableCap.Blend);
        int drawn = 0;
        DrawMask(node, instance, vp, ref drawn, 0);
        Gl.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        if (drawn == 0)
            return;
        Gl.Enable(EnableCap.Blend);
        Gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _outline!.Use();
        Gl.ActiveTexture(TextureUnit.Texture0);
        Gl.BindTexture(TextureTarget.Texture2D, _maskTex);
        _outline.SetUniform("u_mask", 0);
        _outline.SetUniform("u_texel", new Vector2(1f / fbw, 1f / fbh));
        _outline.SetUniform("u_width", widthPx);
        _outline.SetUniform("u_color", color);
        _outline.SetUniform("u_fill", 0.10f);
        Gl.BindVertexArray(_emptyVao);
        Gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        Gl.BindVertexArray(0);
        Gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Outline a list of meshes (each with its world matrix) seen through <paramref name="vp"/> — the three.js bridge's
    /// selection on a web page, whose objects are not nodes (<paramref name="vp"/> maps world → this framebuffer's clip space).</summary>
    public void DrawOutlineItems(IReadOnlyList<(Mesh Mesh, Matrix4x4 World)> items, Matrix4x4 vp, int fbw, int fbh, uint targetFbo, Vector4 color, float widthPx)
    {
        if (items.Count == 0)
            return;
        Ensure();
        EnsureMask(fbw, fbh);
        Gl.BindFramebuffer(FramebufferTarget.Framebuffer, _maskFbo);
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.ClearColor(0, 0, 0, 0);
        Gl.Clear(ClearBufferMask.ColorBufferBit);
        Gl.Disable(EnableCap.DepthTest);
        Gl.Disable(EnableCap.CullFace);
        Gl.Disable(EnableCap.Blend);
        foreach (var (mesh, world) in items)
            DrawStatic(mesh, world, vp);
        Gl.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.Enable(EnableCap.Blend);
        Gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _outline!.Use();
        Gl.ActiveTexture(TextureUnit.Texture0);
        Gl.BindTexture(TextureTarget.Texture2D, _maskTex);
        _outline.SetUniform("u_mask", 0);
        _outline.SetUniform("u_texel", new Vector2(1f / fbw, 1f / fbh));
        _outline.SetUniform("u_width", widthPx);
        _outline.SetUniform("u_color", color);
        _outline.SetUniform("u_fill", 0.10f);
        Gl.BindVertexArray(_emptyVao);
        Gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        Gl.BindVertexArray(0);
        Gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    private void DrawMask(SimObject o, int instance, in Matrix4x4 vp, ref int drawn, int depth)
    {
        if (depth > 0 && !o.Visible)
            return;
        if (drawn > 20000)
            return;
        foreach (var c in o.Components)
        {
            switch (c)
            {
                case MeshComponent mc:
                    DrawStatic(mc.Mesh, o.WorldMatrix, vp);
                    drawn++;
                    break;
                case LodComponent lod when lod.Levels.Count > 0:
                    DrawStatic(lod.Levels[Math.Clamp(lod.CurrentLevel, 0, lod.Levels.Count - 1)].Mesh, o.WorldMatrix, vp);
                    drawn++;
                    break;
                case SkinnedMeshComponent smc:
                    DrawSkinned(smc, vp);
                    drawn++;
                    break;
                case InstancedMeshComponent imc:
                    {
                        int n = Math.Min(imc.Count, imc.Capacity);
                        var mats = MemoryMarshal.Cast<float, Matrix4x4>(imc.MatrixData.AsSpan(0, n * 16));
                        var owner = o.WorldMatrix;
                        if (instance >= 0 && instance < n)
                        {
                            DrawStatic(imc.Mesh, mats[instance] * owner, vp);
                            drawn++;
                        }
                        else
                        for (int i = 0; i < n && i < 4096; i++)
                        {
                            DrawStatic(imc.Mesh, mats[i] * owner, vp);
                            drawn++;
                        }
                        break;
                    }
            }
        }
        if (instance >= 0)
            return;
        foreach (var ch in o.Children)
            DrawMask(ch, -1, vp, ref drawn, depth + 1);
    }

    private void DrawStatic(Mesh mesh, in Matrix4x4 world, in Matrix4x4 vp)
    {
        if (mesh.VertexCount == 0 || mesh.IsSkinned)
            return;
        _mask!.Use();
        _mask.SetUniform("u_vp", vp);
        _mask.SetUniform("u_model", world);
        mesh.Draw();
    }

    private void DrawSkinned(SkinnedMeshComponent smc, in Matrix4x4 vp)
    {
        var skin = smc.Skin;
        int n = Math.Min(skin.JointCount, Skin.MaxJoints);
        {
            var mw = smc.Owner?.WorldMatrix ?? Matrix4x4.Identity;
            for (int j = 0; j < n; j++)
                _palette[j] = skin.WorldPalette(j, mw);
        }   // [malleus-people] pose-buffer skins
        _maskSkinned!.Use();
        _maskSkinned.SetUniform("u_vp", vp);
        _maskSkinned.SetUniformArray("u_joints[0]", _palette, n);
        smc.Mesh.Draw();
    }

    private void EnsureMask(int w, int h)
    {
        if (_maskFbo != 0 && _maskW == w && _maskH == h)
            return;
        if (_maskFbo != 0)
        {
            Gl.DeleteFramebuffer(_maskFbo);
            Gl.DeleteTexture(_maskTex);
        }
        _maskW = w;
        _maskH = h;
        _maskTex = Gl.GenTexture();
        Gl.BindTexture(TextureTarget.Texture2D, _maskTex);
        unsafe
        {
            Gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, (uint)w, (uint)h, 0, PixelFormat.Red, PixelType.UnsignedByte, null);
        }
        Gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        Gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        Gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        Gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _maskFbo = Gl.GenFramebuffer();
        Gl.BindFramebuffer(FramebufferTarget.Framebuffer, _maskFbo);
        Gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _maskTex, 0);
        Gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Force the viewport image opaque (some passes write alpha &lt; 1, which ImGui would blend with the panel).</summary>
    public void MakeOpaque(int fbw, int fbh)
    {
        Gl.Viewport(0, 0, (uint)fbw, (uint)fbh);
        Gl.ColorMask(false, false, false, true);
        Gl.ClearColor(0, 0, 0, 1);
        Gl.Clear(ClearBufferMask.ColorBufferBit);
        Gl.ColorMask(true, true, true, true);
    }

    public void Dispose()
    {
        try
        {
            _grid?.Dispose();
            _mask?.Dispose();
            _maskSkinned?.Dispose();
            _outline?.Dispose();
            if (_lines != null)
            {
                _lines.Dispose();
                Gl.DeleteVertexArray(_linesVao);
                Gl.DeleteBuffer(_linesVbo);
                _lines = null;
            }   // [wyrdmark-editor]
            if (_gridVao != 0)
            {
                Gl.DeleteVertexArray(_gridVao);
                Gl.DeleteBuffer(_gridVbo);
                Gl.DeleteVertexArray(_emptyVao);
            }
            if (_maskFbo != 0)
            {
                Gl.DeleteFramebuffer(_maskFbo);
                Gl.DeleteTexture(_maskTex);
            }
        }
        catch { }
        _grid = null;
    }
}
