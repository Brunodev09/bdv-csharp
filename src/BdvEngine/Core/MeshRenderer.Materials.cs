using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// The colour of the opaque scene, sampled by refracting (transmissive) materials. The pipeline's generic scene-colour
/// texture can stand in for <see cref="SceneColorGrab"/> through this interface (docs/native/materials.md, "Merge notes").
/// </summary>
public interface ISceneColorSource
{
    /// <summary>The captured colour (linear HDR when rendering under post-fx), with a mip chain for rough refraction; null
    /// before the first capture.</summary>
    Texture? Texture
    {
        get;
    }
    /// <summary>[integration] Mip levels the capture holds this frame (1 = level 0 only: nothing refracting needed them).</summary>
    int MipLevels => 1;
    /// <summary>[integration] Size of the captured image (0 = the texture's).</summary>
    int Width => 0;
    int Height => 0;
}

/// <summary>[integration] Opaque-scene captures since start (gates): the frame pipeline's opaque grabs (<see cref="PipelineGrabs"/>,
/// feeding transmissive materials too), the renderer's own grabs for transmission when the pipeline does not grab
/// (<see cref="TransmissionGrabs"/>), mip chains built (<see cref="MipChains"/>) and pipeline grabs skipped because nothing
/// read them (<see cref="Skipped"/>).</summary>
public static class SceneCaptureStats
{
    public static int PipelineGrabs, TransmissionGrabs, MipChains, Skipped;
    public static string Summary() => $"pipeline={PipelineGrabs} transmission={TransmissionGrabs} mips={MipChains} skipped={Skipped}";
}

/// <summary>[materials] Minimal internal opaque-scene capture: one blit of the bound framebuffer's colour into a half-float
/// texture (MSAA resolved by the blit) and, when a refracting material samples blurred levels, its mip chain — taken once per
/// frame, only when a transmissive material is visible and the frame pipeline is not capturing the opaque scene itself
/// (<see cref="MeshRenderer"/>.CaptureOpaqueScene: one capture feeds both).</summary>
internal sealed class SceneColorGrab : ISceneColorSource, IDisposable
{
    private RenderTexture? _rt;
    private static readonly TextureOptions Sampling = new() { Srgb = false, Smooth = true, Mipmaps = true, Anisotropy = 1, Wrap = TextureWrap.Clamp };
    private static readonly TextureOptions SamplingBase = new() { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
    public Texture? Texture => _rt?.Texture;
    public int Captures
    {
        get; private set;
    }
    public int MipLevels { get; private set; } = 1;
    public int Width => _rt?.Width ?? 0;
    public int Height => _rt?.Height ?? 0;

    public void Capture(GfxContext gl, int w, int h, bool mips)
    {
        gl.GetInteger((GetPName)0x8CA6, out int drawFbo);   // GL_DRAW_FRAMEBUFFER_BINDING
        if (_rt == null)
            _rt = new RenderTexture("bdv_scene_color", w, h, RenderTextureFormat.Rgba16f);
        else if (_rt.Width != w || _rt.Height != h)
            _rt.Resize(w, h);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)drawFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _rt.Fbo);
        gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)drawFbo);
        _rt.Texture.ApplySampling(mips ? Sampling : SamplingBase);   // rebuilds the mips (rough refraction blurs from them)
        MipLevels = mips ? SceneTextures.FullMips(w, h) : 1;
        Captures++;
    }

    public void Dispose()
    {
        _rt?.Dispose();
        _rt = null;
    }
}

internal sealed partial class MeshRenderer
{
    /// <summary>[materials] [pipeline] Render linear HDR whatever the environment's post-fx says, with no in-shader output
    /// transform: environment-probe captures and the frame pipeline's scene targets.</summary>
    internal bool ForceHdr;

    /// <summary>[materials] Pipeline hand-off: when set, transmissive materials refract this instead of the internal grab
    /// (the pipeline's generic scene-colour texture must be current when the transparent pass starts).</summary>
    internal ISceneColorSource? ExternalSceneColor;

    private SceneColorGrab? _sceneGrab;
    private readonly JointPaletteBuffer _jointBuf = new();

    /// <summary>Every collected skinned mesh writes its palette into the frame's joint buffer once (before the shadow pass).</summary>
    private void PrepareSkinPalettes()
    {
        _jointBuf.Begin();
        foreach (var (world, smc) in _skinned)
        {
            AppendPalette(smc, world);
            if (TrackMotion)
                NoteMotion(smc, world);   // [upscale]
        }
        _jointBuf.Upload(_gl);
    }

    private void AppendPalette(SkinnedMeshComponent smc, in Matrix4x4 meshWorld)
    {
        smc.Skin.UpdatePalette(meshWorld, _frame);
        smc.PaletteBase = _jointBuf.Append(smc.Skin.JointMatrices, smc.Skin.JointCount);
        smc.PaletteFrame = _frame;
    }

    /// <summary>Bind a skinned draw's palette: the joint buffer for engine programs, the uniform array for programs that
    /// declare their own (three.js layer).</summary>
    private void BindPalette(Shader shader, SkinnedMeshComponent smc)
    {
        _jointBuf.BindUnit(_gl);
        switch (shader)
        {
            case SkinnedMeshShader sk when sk.UsesJointBuffer && smc.PaletteFrame == _frame:
                sk.SetJointBase(smc.PaletteBase);
                break;
            case SkinnedMeshShader sk:
                sk.SetJoints(smc.Skin.JointMatrices, smc.Skin.JointCount);
                break;
            case ShadowVariantShader sv when sv.UsesJointBuffer && smc.PaletteFrame == _frame:
                sv.SetJointBase(smc.PaletteBase);
                break;
            case ShadowVariantShader sv:
                sv.SetJoints(smc.Skin.JointMatrices, smc.Skin.JointCount);
                break;
            case SkinnedDepthShader sd:
                sd.SetJointBase(smc.PaletteBase);
                break;
        }
    }
    private int _transmissive;
    private int _grabW, _grabH;

    private void DisposeMaterials()
    {
        DisposeMotion();   // [upscale]
        _sceneGrab?.Dispose();
        _sceneGrab = null;
        _jointBuf.Dispose();
        if (_spriteVao != 0)
        {
            _gl.DeleteVertexArray(_spriteVao);
            _spriteVao = 0;
        }
    }

    /// <summary>The scene-colour source frame params carry (the external one, or the internal grab).</summary>
    private ISceneColorSource? SceneColorFor() => ExternalSceneColor ?? (_sceneGrab ??= new SceneColorGrab());

    /// <summary>[integration] A transmissive draw is visible (<see cref="Material.NeedsSceneColor"/>); <c>_transMips</c>: one
    /// of them refracts (IOR &gt; 1: its lookup reads blurred levels at every roughness, as three's transmission does).</summary>
    private bool _transMips;
    private bool CountTransmissive(Material m)
    {
        if (!m.NeedsSceneColor)
            return false;
        _transmissive++;
        if (m.Ior > 1f)
            _transMips = true;
        return true;
    }

    /// <summary>[integration] Between the opaque and the transparent lanes: capture the opaque scene ONCE for everything
    /// that reads it this frame, and not at all when nothing does.
    /// <list type="bullet">
    /// <item>The frame pipeline's opaque grab (<see cref="AfterOpaque"/>, <c>RenderPipelineSettings.OpaqueGrab</c>: colour +
    /// depth into <see cref="SceneTextures"/>) runs when a transmissive material or a transparent material sampling
    /// <see cref="SceneTextures.Color"/> / <see cref="SceneTextures.Depth"/> is drawn; transmissive materials then refract
    /// that same capture (<see cref="ExternalSceneColor"/> = <see cref="SceneTextures"/>' opaque source), whose mip chain is
    /// built only when a refracting material reads blurred levels.</item>
    /// <item>Otherwise the renderer's own grab (<see cref="SceneColorGrab"/>) runs for transmissive draws only.</item>
    /// </list></summary>
    private void CaptureOpaqueScene()
    {
        CaptureOpaqueSceneCore();
        // [wyrdmark-ocean] the pipeline's TransparentAfterResolve: the transparent lane continues single-sampled. With an opaque
        // grab the pipeline already resolved (first: the grab copies the resolved images, GTAO composites onto the resolved
        // colour); without one it resolves here
        BeforeTransparent?.Invoke();
    }

    private void CaptureOpaqueSceneCore()
    {
        bool trans = _transmissive > 0;
        if (AfterOpaque != null)
        {
            if (!trans && !AfterOpaqueAlways && !TransparentReadsSceneTextures())
            {
                SceneCaptureStats.Skipped++;
                return;
            }   // nothing samples the grab this frame ([wyrdmark-post] unless an after-opaque effect reads it)
            RestoreCullFace();
            if (_passLab)
                Gfx.Rhi!.SetPassLabel("world: opaque grab");   // [wyrdmark-ocean] BDV_GPU_PASSES
            AfterOpaque();
            if (_passLab)
                Gfx.Rhi!.SetPassLabel("world: transparent");   // [wyrdmark-ocean] BDV_GPU_PASSES
            SceneCaptureStats.PipelineGrabs++;
            if (ExternalSceneColor is SceneTextures.OpaqueSource src)
            {
                src.Finish(_gl, trans && _transMips);
                if (trans && _transMips)
                    SceneCaptureStats.MipChains++;
            }
            return;
        }
        if (!trans || ExternalSceneColor != null)
            return;
        RestoreCullFace();
        (_sceneGrab ??= new SceneColorGrab()).Capture(_gl, _grabW, _grabH, _transMips);
        SceneCaptureStats.TransmissionGrabs++;
        if (_transMips)
            SceneCaptureStats.MipChains++;
    }

    /// <summary>A transparent draw of this frame samples the pipeline's scene textures through a material uniform.</summary>
    private bool TransparentReadsSceneTextures()
    {
        if (!SceneTextures.Exists)
            return false;
        var c = SceneTextures.Color;
        var d = SceneTextures.Depth;
        foreach (ref readonly var t in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_transparent))
            if (t.Mat.UsesTexture(c) || t.Mat.UsesTexture(d))
                return true;
        foreach (var (_, pc) in _prims)
            if (pc.Material.IsTransparent && (pc.Material.UsesTexture(c) || pc.Material.UsesTexture(d)))
                return true;
        return false;
    }
}

/// <summary>
/// [materials] The frame's skinning palettes in one GPU buffer (GL buffer texture / WebGPU read-only storage buffer): every
/// skinned mesh collected this frame appends its joint matrices once (shared by its shadow and colour draws), the buffer is
/// uploaded once, and each draw only sets <c>u_jointBase</c>. Replaces a 64-matrix uniform array upload per draw (and
/// per shadow draw) and lifts the GPU-side joint cap.
/// </summary>
internal sealed class JointPaletteBuffer : IDisposable
{
    private float[] _data = new float[64 * 16 * 32];
    private int _joints, _uploaded;
    private uint _buf, _tex;
    private int _gpuFloats;
    public int JointsThisFrame => _joints;

    public void Begin()
    {
        _joints = 0;
        _uploaded = 0;
    }

    public int Append(Matrix4x4[] palette, int count)
    {
        int need = (_joints + count) * 16;
        if (need > _data.Length)
            Array.Resize(ref _data, Math.Max(need, _data.Length * 2));
        System.Runtime.InteropServices.MemoryMarshal.Cast<Matrix4x4, float>(palette.AsSpan(0, count)).CopyTo(_data.AsSpan(_joints * 16));
        int b = _joints;
        _joints += count;
        return b;
    }

    /// <summary>Upload what was appended since the last upload.</summary>
    public unsafe void Upload(GfxContext gl)
    {
        if (_joints == _uploaded)
            return;
        if (_buf == 0)
        {
            _buf = gl.GenBuffer();
            _tex = gl.GenTexture();
        }
        gl.BindBuffer(BufferTargetARB.TextureBuffer, _buf);
        int floats = _joints * 16;
        fixed (float* p = _data)
        {
            if (floats > _gpuFloats)
            {
                int cap = Math.Max(floats, _gpuFloats * 2);
                gl.BufferData(BufferTargetARB.TextureBuffer, (nuint)(cap * sizeof(float)), null, BufferUsageARB.DynamicDraw);
                gl.BufferSubData(BufferTargetARB.TextureBuffer, 0, (nuint)(floats * sizeof(float)), p);
                gl.BindTexture(TextureTarget.TextureBuffer, _tex);
                gl.TexBuffer(TextureTarget.TextureBuffer, SizedInternalFormat.Rgba32f, _buf);
                gl.BindTexture(TextureTarget.TextureBuffer, 0);
                _gpuFloats = cap;
            }
            else
            {
                int from = _uploaded * 16;
                gl.BufferSubData(BufferTargetARB.TextureBuffer, (nint)(from * sizeof(float)), (nuint)((floats - from) * sizeof(float)), p + from);
            }
        }
        RenderStats.Upload((_joints - _uploaded) * 64L);
        gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);
        _uploaded = _joints;
    }

    public void BindUnit(GfxContext gl)
    {
        gl.ActiveTexture(TextureUnit.Texture0 + SurfaceGlsl.UnitJointBuffer);
        gl.BindTexture(TextureTarget.TextureBuffer, _tex);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        if (_buf != 0)
        {
            gl.DeleteBuffer(_buf);
            gl.DeleteTexture(_tex);
            _buf = _tex = 0;
            _gpuFloats = 0;
        }
    }

    /// <summary>Per-program locations of <c>u_jointBuf</c> / <c>u_jointBase</c>.</summary>
    internal sealed class Binding
    {
        private Shader.Location _buf, _base;
        private bool _resolved, _present;
        public bool Present(Shader s)
        {
            Resolve(s);
            return _present;
        }
        private void Resolve(Shader s)
        {
            if (_resolved)
                return;
            _resolved = true;
            _buf = s.UniformIfPresent("u_jointBuf");
            _base = s.UniformIfPresent("u_jointBase");
            _present = Shader.IsPresent(_base);
        }
        public void Bind(Shader s, int jointBase)
        {
            Resolve(s);
            if (!_present)
                return;
            s.SetUniform(_buf, SurfaceGlsl.UnitJointBuffer);
            s.SetUniform(_base, jointBase);
        }
    }
}
