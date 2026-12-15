using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using Silk.NET.Input;
using SKey = Silk.NET.Input.Key;   // (BdvEngine.Key would win inside this namespace)

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Dear ImGui on the RHI (either backend; the engine's GL path keeps Silk's ImGuiController, which is
/// GL-only): a complete renderer + platform backend, so the docked editor runs on WebGPU.
/// <para><b>Platform</b> (what Silk's controller does, so ImGui behaves the same on both backends): key down / up events
/// through Silk's key table (<see cref="TranslateKey"/>), typed characters queued and handed over at the next frame, mouse
/// buttons / position (whole pixels) / wheel sampled once per frame, display size and pixel ratio from the engine. Unlike
/// Silk 2.23's controller it also sends ImGui 1.91's modifier keys (<see cref="ImGuiModifierKeys"/>): writing
/// <c>io.KeyCtrl</c> — what Silk does — is overwritten by <c>NewFrame</c> since ImGui 1.87, so Ctrl/Cmd shortcuts only
/// work with the events (on macOS ImGui swaps Cmd and Ctrl: Cmd+S arrives as Ctrl+S).</para>
/// <para><b>Renderer</b>: draw lists into a GL-oriented colour target (scissors converted to the RHI's bottom-left
/// convention), one pass, empty frames skipped, no per-frame allocations. <b>Texture IDs</b> are engine texture names
/// (<c>Texture.GlHandle</c>, the editor's raw textures): <see cref="ResolveTexture"/> maps one to its current view and
/// sampler (the engine passes RhiGl's lookup: the texture's own sampling state, as GL binds a texture with its own
/// parameters); a bind group per texture is cached and rebuilt when the texture is re-created or its sampling changes,
/// and dropped once unused. The font atlas has <see cref="FontTextureId"/>, above every 32-bit texture name.</para>
/// </summary>
public sealed unsafe class RhiImGui : IDisposable
{
    /// <summary>The font atlas's ImGui texture ID: above every 32-bit GL / RhiGl texture name, so it never collides.</summary>
    public static readonly IntPtr FontTextureId = (IntPtr)(1L << 40);

    /// <summary>Maps an ImGui texture ID (an engine texture name) to the view and sampler to draw it with; false = not a
    /// drawable 2D texture (the draw command is skipped).</summary>
    public delegate bool TextureResolver(IntPtr id, out GpuTextureView? view, out GpuSampler? sampler);

    /// <summary>Resolves the IDs of <c>ImGui.Image</c> / <c>AddImage</c> calls (null: only the font atlas draws).</summary>
    public TextureResolver? ResolveTexture
    {
        get; set;
    }

    private readonly GpuDevice _d;
    private readonly IntPtr _ctx;
    private GpuTexture? _font;
    private GpuSampler _fontSampler = null!;
    private GpuBindGroupLayout _bglFrame = null!, _bglTex = null!;
    private GpuPipelineLayout _pl = null!;
    private GpuRenderPipeline? _pipe;
    private GpuFormat _pipeFmt;
    private GpuShaderModule _vs = null!, _fs = null!;
    private GpuBuffer? _vb, _ib;
    private byte[] _vtx = Array.Empty<byte>(), _idx = Array.Empty<byte>();
    private readonly UniformRing _ring;
    private readonly Dictionary<GpuBuffer, GpuBindGroup> _frameGroups = new(ReferenceEqualityComparer.Instance);   // per ring buffer
    private int _ringVersion;

    private sealed class TexGroup
    {
        public GpuTextureView View = null!;
        public GpuSampler Sampler = null!;
        public GpuBindGroup Group = null!;
        public int LastFrame;
    }
    private readonly Dictionary<IntPtr, TexGroup> _texGroups = new();
    private GpuBindGroup? _fontGroup;
    private int _frame;
    private readonly List<IntPtr> _drop = new();
    private readonly List<IDisposable> _retired = new();   // objects the last recorded frame may still use
    private readonly RenderPassDesc _passDesc = new() { Color = new ColorAttachment[1] };

    // ── platform ──
    private readonly IMouse? _mouse;
    private readonly IKeyboard? _keyboard;
    private readonly Action<IKeyboard, SKey, int>? _onKeyDown, _onKeyUp;
    private readonly Action<IKeyboard, char>? _onKeyChar;
    private readonly List<char> _chars = new();
    private readonly ImGuiModifierKeys _mods = new();
    private bool _frameBegun;

    /// <summary>Draws issued by the last <see cref="Render"/> (0 for an empty frame).</summary>
    public int DrawCalls
    {
        get; private set;
    }

    private const string Wgsl = BdvEngine.Rhi.WebGpu.WgpuDevice.WgslClip + @"
struct U { proj: mat4x4<f32>, nudge: vec4<f32> };
@group(0) @binding(0) var<uniform> u: U;
@group(1) @binding(0) var tex: texture_2d<f32>;
@group(1) @binding(1) var smp: sampler;
struct VO { @builtin(position) pos: vec4<f32>, @location(0) uv: vec2<f32>, @location(1) col: vec4<f32> };
@vertex fn vs(@location(0) p: vec2<f32>, @location(1) uv: vec2<f32>, @location(2) c: vec4<f32>) -> VO {
    // RasterNudge for ImGui: the image is drawn y-flipped (GL-oriented targets), which mirrors GL's tie rule for an edge
    // exactly on a row of pixel centres (a .5 coordinate under FontGlobalScale 0.5 at 1×): such a vertex moves 1/32 px up
    var q = p;
    if (u.nudge.z != 0.0) {
        let fy = (p.y - u.nudge.y) * u.nudge.x;
        if (abs(fract(fy) - 0.5) < 1.0 / 256.0) { q.y = p.y - (1.0 / 32.0) / u.nudge.x; }
    }
    var o: VO; o.pos = bdv_clip(u.proj * vec4<f32>(q, 0.0, 1.0)); o.uv = uv; o.col = c; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { return v.col * textureSample(tex, smp, v.uv); }";
    private const string GlslV = @"#version 410 core
layout(location = 0) in vec2 p; layout(location = 1) in vec2 uv; layout(location = 2) in vec4 c;
layout(std140) uniform U { mat4 proj; vec4 nudge; };
out vec2 v_uv; out vec4 v_col;
void main() { gl_Position = proj * vec4(p, 0.0, 1.0); v_uv = uv; v_col = c; }";
    private const string GlslF = @"#version 410 core
uniform sampler2D tex; in vec2 v_uv; in vec4 v_col; out vec4 o;
void main() { o = v_col * texture(tex, v_uv); }";

    /// <param name="configureIo">Called once the context exists and before the font atlas is built (Silk's
    /// <c>onConfigureIO</c>): io flags, the editor's fonts.</param>
    /// <param name="initialSize">The display size of the context's first (empty) frame.</param>
    public RhiImGui(GpuDevice d, IInputContext? input, Action? configureIo = null, Vector2? initialSize = null)
    {
        _d = d;
        _ctx = ImGui.CreateContext();
        ImGui.SetCurrentContext(_ctx);
        ImGui.StyleColorsDark();
        var io = ImGui.GetIO();
        configureIo?.Invoke();
        io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset;
        _ring = new UniformRing(d, 1 << 14);
        CreateDeviceObjects();
        RebuildFontTexture();

        _mouse = input?.Mice.Count > 0 ? input.Mice[0] : null;
        _keyboard = input?.Keyboards.Count > 0 ? input.Keyboards[0] : null;
        if (_keyboard != null)
        {
            _onKeyDown = (kb, k, sc) => OnKey(kb, k, sc, true);
            _onKeyUp = (kb, k, sc) => OnKey(kb, k, sc, false);
            _onKeyChar = (_, c) => { if (global::BdvEngine.Engine.ImGuiTakesInput) _chars.Add(c); };   // [malleus-procleak] (cleared only by NewFrame)
            _keyboard.KeyDown += _onKeyDown;
            _keyboard.KeyUp += _onKeyUp;
            _keyboard.KeyChar += _onKeyChar;
        }

        // Silk's controller begins a frame in its constructor (its first Update ends it undrawn): the same frame sequence
        // keeps ImGui's frame count / clock in step with the GL path.
        var s = initialSize is { X: > 0, Y: > 0 } sz ? sz : new Vector2(1, 1);
        io.DisplaySize = s;
        io.DeltaTime = 1f / 60f;
        ImGui.NewFrame();
        _frameBegun = true;
    }

    /// <summary>The ImGui context this backend owns.</summary>
    public IntPtr Context => _ctx;

    private void CreateDeviceObjects()
    {
        _fontSampler = _d.CreateSampler(SamplerDesc.Linear(AddressMode.Repeat, mips: false));   // Silk: linear, GL_REPEAT, base level only
        bool gl = _d.Backend == GraphicsBackend.Gl;
        _vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = gl ? null : Wgsl, Glsl = GlslV, EntryPoint = "vs", Label = "imgui.vs" });
        _fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = gl ? null : Wgsl, Glsl = GlslF, EntryPoint = "fs", Label = "imgui.fs" });
        _bglFrame = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[] { BindGroupLayoutEntry.Uniform(0, ShaderStage.Vertex, dynamic: true, minSize: 80, glName: "U") },
        });
        _bglTex = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[]
            {
                BindGroupLayoutEntry.Texture(0, ShaderStage.Fragment, glName: "tex"),
                BindGroupLayoutEntry.Sampler(1, ShaderStage.Fragment, glName: "tex"),
            },
        });
        _pl = _d.CreatePipelineLayout(_bglFrame, _bglTex);
    }

    /// <summary>(Re)build the font atlas texture from <c>io.Fonts</c> — after fonts were added / the atlas was cleared
    /// between frames (the editor's DPR-scaled fonts). Silk's <c>RecreateFontDeviceTexture</c>.</summary>
    public void RebuildFontTexture()
    {
        var prev = ImGui.GetCurrentContext();
        if (prev != _ctx)
            ImGui.SetCurrentContext(_ctx);
        var io = ImGui.GetIO();
        io.Fonts.GetTexDataAsRGBA32(out byte* pixels, out int w, out int h, out _);
        // the old atlas may be drawn by this frame's recorded (not yet submitted) ImGui pass: released at the next frame
        if (_fontGroup != null)
            _retired.Add(_fontGroup);
        if (_font != null)
            _retired.Add(_font);
        _fontGroup = null;
        _font = _d.CreateTexture(TextureDesc.D2(w, h, GpuFormat.Rgba8Unorm, TextureUsage.Sampled | TextureUsage.CopyDst, label: "imgui.font"));
        _d.WriteTexture(_font, new ReadOnlySpan<byte>(pixels, w * h * 4), w * 4, 0, 0, w, h);
        io.Fonts.SetTexID(FontTextureId);
        io.Fonts.ClearTexData();   // the pixels live on the GPU now
        if (prev != _ctx && prev != IntPtr.Zero)
            ImGui.SetCurrentContext(prev);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  platform
    // ═════════════════════════════════════════════════════════════════════

    private void OnKey(IKeyboard kb, SKey key, int scancode, bool down)
    {
        if (ImGui.GetCurrentContext() != _ctx)
            return;
        if (!global::BdvEngine.Engine.ImGuiTakesInput)
            return;   // [malleus-procleak] no ImGui frame will drain it: not queued
        var io = ImGui.GetIO();
        var k = TranslateKey(key);
        io.AddKeyEvent(k, down);
        io.SetKeyEventNativeData(k, (int)key, scancode);
        _mods.OnKey(io, key, down);
    }

    /// <summary>Start an ImGui frame for a <paramref name="w"/>×<paramref name="h"/> logical display (Silk's
    /// <c>Update</c>: a begun frame that was never rendered is ended first).</summary>
    public void NewFrame(float dt, int w, int h, float pixelRatio = 1f)
    {
        ImGui.SetCurrentContext(_ctx);
        if (_frameBegun)
            ImGui.Render();
        if (_retired.Count > 0)
        {
            foreach (var o in _retired)
                o.Dispose();
            _retired.Clear();
        }   // the last frame was submitted
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(w, h);
        io.DisplayFramebufferScale = new Vector2(pixelRatio, pixelRatio);
        io.DeltaTime = dt > 1e-6f ? dt : 1e-6f;
        if (_mouse != null)
        {
            io.MouseDown[0] = _mouse.IsButtonPressed(Silk.NET.Input.MouseButton.Left);
            io.MouseDown[1] = _mouse.IsButtonPressed(Silk.NET.Input.MouseButton.Right);
            io.MouseDown[2] = _mouse.IsButtonPressed(Silk.NET.Input.MouseButton.Middle);
            var p = _mouse.Position;
            io.MousePos = new Vector2((int)p.X, (int)p.Y);   // whole pixels, as Silk's controller
            var wheels = _mouse.ScrollWheels;
            if (wheels.Count > 0)
            {
                var wh = wheels[0];
                io.MouseWheel = wh.Y;
                io.MouseWheelH = wh.X;
            }
        }
        for (int i = 0; i < _chars.Count; i++)
            io.AddInputCharacter(_chars[i]);
        _chars.Clear();
        ImGui.NewFrame();
        _frameBegun = true;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  renderer
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Finish the ImGui frame and draw it over <paramref name="target"/> (loads, doesn't clear). An empty frame
    /// records nothing.</summary>
    public void Render(GpuCommandEncoder enc, GpuTexture target) => Render(enc, target.View, target.Format, target.Width, target.Height);

    /// <summary>Finish the ImGui frame and draw it over <paramref name="targetView"/> (a <paramref name="fbW"/>×<paramref name="fbH"/>
    /// GL-oriented colour target).</summary>
    public void Render(GpuCommandEncoder enc, GpuTextureView targetView, GpuFormat format, int fbW, int fbH)
    {
        ImGui.SetCurrentContext(_ctx);
        DrawCalls = 0;
        if (!_frameBegun)
            return;
        _frameBegun = false;
        ImGui.Render();
        var dd = ImGui.GetDrawData();
        _frame++;
        if (dd.CmdListsCount == 0 || dd.TotalVtxCount == 0)
        {
            _ring.NextFrame();
            PruneTextures();
            return;
        }
        if (_pipe == null || _pipeFmt != format)
        {
            _pipe?.Dispose();
            _pipe = _d.CreateRenderPipeline(new RenderPipelineDesc
            {
                Layout = _pl,
                Vertex = _vs,
                Fragment = _fs,
                Cull = CullMode.None,
                VertexBuffers = new[] { new VertexBufferLayout { Stride = 20, Attributes = new[] { new VertexAttribute(0, VertexFormat.Float32x2, 0), new VertexAttribute(1, VertexFormat.Float32x2, 8), new VertexAttribute(2, VertexFormat.Unorm8x4, 16) } } },
                ColorTargets = new[] { new ColorTargetState(format, GpuBlendState.AlphaBlend) },   // Silk: SrcAlpha/1-SrcAlpha, One/1-SrcAlpha
                Label = "imgui",
            });
            _pipeFmt = format;
        }
        int vbytes = dd.TotalVtxCount * 20, ibytes = (dd.TotalIdxCount * 2 + 3) & ~3;
        if (_vb == null || (int)_vb.Size < vbytes)
        {
            _vb?.Dispose();
            _vb = _d.CreateBuffer(new BufferDesc((ulong)(vbytes * 2), BufferUsage.Vertex | BufferUsage.CopyDst, "imgui.vb"));
        }
        if (_ib == null || (int)_ib.Size < ibytes)
        {
            _ib?.Dispose();
            _ib = _d.CreateBuffer(new BufferDesc((ulong)(ibytes * 2), BufferUsage.Index | BufferUsage.CopyDst, "imgui.ib"));
        }
        if (_vtx.Length < vbytes)
            _vtx = new byte[vbytes * 2];
        if (_idx.Length < ibytes)
            _idx = new byte[ibytes * 2];
        int vo = 0, io2 = 0;
        for (int n = 0; n < dd.CmdListsCount; n++)
        {
            var cl = dd.CmdLists[n];
            new ReadOnlySpan<byte>((void*)cl.VtxBuffer.Data, cl.VtxBuffer.Size * 20).CopyTo(_vtx.AsSpan(vo));
            new ReadOnlySpan<byte>((void*)cl.IdxBuffer.Data, cl.IdxBuffer.Size * 2).CopyTo(_idx.AsSpan(io2));
            vo += cl.VtxBuffer.Size * 20;
            io2 += cl.IdxBuffer.Size * 2;
        }
        _d.WriteBuffer(_vb, 0, _vtx.AsSpan(0, vbytes));
        _d.WriteBuffer(_ib, 0, _idx.AsSpan(0, ibytes));

        float L = dd.DisplayPos.X, R = L + dd.DisplaySize.X, T = dd.DisplayPos.Y, B = T + dd.DisplaySize.Y;
        var proj = Matrix4x4.CreateOrthographicOffCenter(L, R, B, T, -1, 1);
        // (proj, nudge = (fb px per display unit in y, display top, on (WebGPU only: GL rasterises unflipped), 0))
        var uni = new ImGuiUniforms { Proj = proj, Nudge = new Vector4(dd.FramebufferScale.Y, T, _d.Backend == GraphicsBackend.WebGpu ? 1 : 0, 0) };
        uint uoff = _ring.Push(uni);
        if (_ringVersion != _ring.Version)
        {
            foreach (var g in _frameGroups.Values)
                g.Dispose();
            _frameGroups.Clear();
            _ringVersion = _ring.Version;
        }
        if (!_frameGroups.TryGetValue(_ring.Buffer, out var frameGroup))
            _frameGroups[_ring.Buffer] = frameGroup = _d.CreateBindGroup(new BindGroupDesc { Layout = _bglFrame, Entries = new[] { BindGroupEntry.Buf(0, _ring.Buffer, 0, 80) } });
        _ring.Flush();

        _passDesc.Color[0] = new ColorAttachment(targetView, LoadAction.Load);   // (desc + array reused: no per-frame garbage)
        var pass = enc.BeginRenderPass(_passDesc);
        pass.SetPipeline(_pipe);
        pass.SetVertexBuffer(0, _vb);
        pass.SetIndexBuffer(_ib, IndexFormat.Uint16);
        pass.SetBindGroup(0, frameGroup, uoff);
        var scale = dd.FramebufferScale;
        int vtxBase = 0, idxBase = 0, draws = 0;
        IntPtr bound = IntPtr.Zero;
        bool haveBound = false;
        for (int n = 0; n < dd.CmdListsCount; n++)
        {
            var cl = dd.CmdLists[n];
            for (int c = 0; c < cl.CmdBuffer.Size; c++)
            {
                var cmd = cl.CmdBuffer[c];
                if (cmd.UserCallback != IntPtr.Zero)
                    continue;
                var clip = cmd.ClipRect;
                float x1 = (clip.X - L) * scale.X, y1 = (clip.Y - T) * scale.Y, x2 = (clip.Z - L) * scale.X, y2 = (clip.W - T) * scale.Y;
                int sx = Math.Max(0, (int)x1), sw = Math.Min(fbW, (int)x2) - sx;
                int sTop = Math.Max(0, (int)y1), sBottom = Math.Min(fbH, (int)y2);
                if (sw <= 0 || sBottom <= sTop)
                    continue;
                var tid = cmd.TextureId;
                if (!haveBound || tid != bound)
                {
                    var g = GroupFor(tid);
                    if (g == null)
                        continue;   // not a drawable texture (deleted, an array, depth …)
                    pass.SetBindGroup(1, g);
                    bound = tid;
                    haveBound = true;
                }
                pass.SetScissor(sx, fbH - sBottom, sw, sBottom - sTop);   // GL convention: y from the bottom
                pass.DrawIndexed((int)cmd.ElemCount, 1, idxBase + (int)cmd.IdxOffset, vtxBase + (int)cmd.VtxOffset);
                draws++;
            }
            vtxBase += cl.VtxBuffer.Size;
            idxBase += cl.IdxBuffer.Size;
        }
        pass.End();
        DrawCalls = draws;
        _ring.NextFrame();
        PruneTextures();
    }

    private GpuBindGroup? GroupFor(IntPtr id)
    {
        if (id == FontTextureId)
            return _fontGroup ??= _d.CreateBindGroup(new BindGroupDesc { Layout = _bglTex, Entries = new[] { BindGroupEntry.Tex(0, _font!.View), BindGroupEntry.Samp(1, _fontSampler) } });
        if (ResolveTexture == null || !ResolveTexture(id, out var view, out var sampler) || view == null || sampler == null)
            return null;
        if (_texGroups.TryGetValue(id, out var e))
        {
            e.LastFrame = _frame;
            if (ReferenceEquals(e.View, view) && ReferenceEquals(e.Sampler, sampler))
                return e.Group;
            e.Group.Dispose();   // re-created texture / new sampling state (in-flight work keeps the old group alive)
        }
        else
            _texGroups[id] = e = new TexGroup { LastFrame = _frame };
        e.View = view;
        e.Sampler = sampler;
        e.Group = _d.CreateBindGroup(new BindGroupDesc { Layout = _bglTex, Entries = new[] { BindGroupEntry.Tex(0, view), BindGroupEntry.Samp(1, sampler) } });
        return e.Group;
    }

    /// <summary>Drop the groups of textures not drawn for a while (deleted thumbnails, closed previews): a group keeps
    /// its texture's memory alive.</summary>
    private void PruneTextures()
    {
        if ((_frame & 31) != 0 || _texGroups.Count == 0)
            return;
        foreach (var (id, e) in _texGroups)
        if (_frame - e.LastFrame > 90)
            _drop.Add(id);
        foreach (var id in _drop)
        {
            _texGroups[id].Group.Dispose();
            _texGroups.Remove(id);
        }
        _drop.Clear();
    }

    /// <summary>Forget every cached texture group (the texture namespace is going away: device teardown).</summary>
    public void ForgetTextures()
    {
        foreach (var e in _texGroups.Values)
            e.Group.Dispose();
        _texGroups.Clear();
    }

    public void Dispose()
    {
        if (_keyboard != null)
        {
            _keyboard.KeyDown -= _onKeyDown;
            _keyboard.KeyUp -= _onKeyUp;
            _keyboard.KeyChar -= _onKeyChar;
        }
        ForgetTextures();
        foreach (var o in _retired)
            o.Dispose();
        _retired.Clear();
        _pipe?.Dispose();
        foreach (var g in _frameGroups.Values)
            g.Dispose();
        _frameGroups.Clear();
        _fontGroup?.Dispose();
        _vb?.Dispose();
        _ib?.Dispose();
        _ring.Dispose();
        _font?.Dispose();
        _fontSampler.Dispose();
        _pl.Dispose();
        _bglFrame.Dispose();
        _bglTex.Dispose();
        _vs.Dispose();
        _fs.Dispose();
        if (ImGui.GetCurrentContext() == _ctx)
            ImGui.SetCurrentContext(IntPtr.Zero);
        ImGui.DestroyContext(_ctx);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ImGuiUniforms
    {
        public Matrix4x4 Proj; public Vector4 Nudge;
    }

    /// <summary>Silk.NET's key → ImGuiKey table (Silk.NET.OpenGL.Extensions.ImGui 2.23, <c>TranslateInputKeyToImGuiKey</c>).</summary>
    public static ImGuiKey TranslateKey(SKey key) => key switch
    {
        SKey.Tab => ImGuiKey.Tab,
        SKey.Left => ImGuiKey.LeftArrow,
        SKey.Right => ImGuiKey.RightArrow,
        SKey.Up => ImGuiKey.UpArrow,
        SKey.Down => ImGuiKey.DownArrow,
        SKey.PageUp => ImGuiKey.PageUp,
        SKey.PageDown => ImGuiKey.PageDown,
        SKey.Home => ImGuiKey.Home,
        SKey.End => ImGuiKey.End,
        SKey.Insert => ImGuiKey.Insert,
        SKey.Delete => ImGuiKey.Delete,
        SKey.Backspace => ImGuiKey.Backspace,
        SKey.Space => ImGuiKey.Space,
        SKey.Enter => ImGuiKey.Enter,
        SKey.Escape => ImGuiKey.Escape,
        SKey.Apostrophe => ImGuiKey.Apostrophe,
        SKey.Comma => ImGuiKey.Comma,
        SKey.Minus => ImGuiKey.Minus,
        SKey.Period => ImGuiKey.Period,
        SKey.Slash => ImGuiKey.Slash,
        SKey.Semicolon => ImGuiKey.Semicolon,
        SKey.Equal => ImGuiKey.Equal,
        SKey.LeftBracket => ImGuiKey.LeftBracket,
        SKey.BackSlash => ImGuiKey.Backslash,
        SKey.RightBracket => ImGuiKey.RightBracket,
        SKey.GraveAccent => ImGuiKey.GraveAccent,
        SKey.CapsLock => ImGuiKey.CapsLock,
        SKey.ScrollLock => ImGuiKey.ScrollLock,
        SKey.NumLock => ImGuiKey.NumLock,
        SKey.PrintScreen => ImGuiKey.PrintScreen,
        SKey.Pause => ImGuiKey.Pause,
        >= SKey.Keypad0 and <= SKey.Keypad9 => ImGuiKey.Keypad0 + (key - SKey.Keypad0),
        SKey.KeypadDecimal => ImGuiKey.KeypadDecimal,
        SKey.KeypadDivide => ImGuiKey.KeypadDivide,
        SKey.KeypadMultiply => ImGuiKey.KeypadMultiply,
        SKey.KeypadSubtract => ImGuiKey.KeypadSubtract,
        SKey.KeypadAdd => ImGuiKey.KeypadAdd,
        SKey.KeypadEnter => ImGuiKey.KeypadEnter,
        SKey.KeypadEqual => ImGuiKey.KeypadEqual,
        SKey.ShiftLeft => ImGuiKey.LeftShift,
        SKey.ControlLeft => ImGuiKey.LeftCtrl,
        SKey.AltLeft => ImGuiKey.LeftAlt,
        SKey.SuperLeft => ImGuiKey.LeftSuper,
        SKey.ShiftRight => ImGuiKey.RightShift,
        SKey.ControlRight => ImGuiKey.RightCtrl,
        SKey.AltRight => ImGuiKey.RightAlt,
        SKey.SuperRight => ImGuiKey.RightSuper,
        SKey.Menu => ImGuiKey.Menu,
        >= SKey.Number0 and <= SKey.Number9 => ImGuiKey._0 + (key - SKey.Number0),
        >= SKey.A and <= SKey.Z => ImGuiKey.A + (key - SKey.A),
        >= SKey.F1 and <= SKey.F24 => ImGuiKey.F1 + (key - SKey.F1),
        _ => ImGuiKey.None,
    };
}

/// <summary>ImGui 1.87+ modifier keys (<c>ImGuiMod_Ctrl / Shift / Alt / Super</c>), from which ImGui derives
/// <c>io.KeyCtrl</c> / <c>KeyShift</c> / <c>KeyAlt</c> / <c>KeySuper</c> at every NewFrame (writing those directly, as Silk.NET
/// 2.23's ImGuiController does, is overwritten). Fed with the keyboard's key down / up events (GLFW sends the releases of
/// held keys when the window loses focus, so the state can't stick); a mod event is sent only when a modifier changes.</summary>
public sealed class ImGuiModifierKeys
{
    private bool _lc, _rc, _ls, _rs, _la, _ra, _lw, _rw;

    public void OnKey(ImGuiIOPtr io, SKey key, bool down)
    {
        switch (key)
        {
            case SKey.ControlLeft:
                _lc = down;
                break;
            case SKey.ControlRight:
                _rc = down;
                break;
            case SKey.ShiftLeft:
                _ls = down;
                break;
            case SKey.ShiftRight:
                _rs = down;
                break;
            case SKey.AltLeft:
                _la = down;
                break;
            case SKey.AltRight:
                _ra = down;
                break;
            case SKey.SuperLeft:
                _lw = down;
                break;
            case SKey.SuperRight:
                _rw = down;
                break;
            default:
                return;
        }
        io.AddKeyEvent(ImGuiKey.ModCtrl, _lc || _rc);
        io.AddKeyEvent(ImGuiKey.ModShift, _ls || _rs);
        io.AddKeyEvent(ImGuiKey.ModAlt, _la || _ra);
        io.AddKeyEvent(ImGuiKey.ModSuper, _lw || _rw);
    }
}
