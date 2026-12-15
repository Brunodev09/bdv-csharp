using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [shadows] Cascaded sun shadows (<see cref="ShadowSettings.Cascades"/> &gt; 0): one depth texture ARRAY (Depth32F, a layer
/// per cascade, no colour attachment), the per-cascade light view-projections and the fitting that produces them.
///
/// <para><b>Fitting.</b> The view frustum from the camera's near plane to <see cref="ShadowSettings.MaxDistance"/> is split
/// with the practical scheme (<see cref="ShadowSettings.SplitLambda"/>). Each slice is enclosed by its minimal bounding
/// sphere, whose radius depends only on the camera's field of view, aspect and the split distances — not on where it looks
/// — so the cascade's footprint never changes size while the camera turns. The sphere centre is snapped to whole texels
/// in the light's own basis (which depends on the sun direction only): moving or turning the camera shifts the box by
/// whole texels and static shadow edges stay exactly where they are (no shimmer). The box's near plane is pulled
/// <see cref="ShadowSettings.CasterReach"/> toward the sun so casters outside the view still cast into it.</para>
///
/// <para><b>Selection</b> happens in the shader by containment: a fragment reads the finest cascade whose box holds it
/// (inset by the filter's reach), and cross-fades into the next one over the outer <see cref="ShadowSettings.CascadeBlend"/>
/// of the box. Because the shader uses each cascade's own matrix from the frame it was rendered, a cascade rendered a few
/// frames ago (<see cref="ShadowSettings.FarCascadeInterval"/>) is still exact for what it covers.</para>
/// </summary>
public sealed class CascadedShadowMap : IDisposable
{
    public const int MaxCascades = 4;
    /// <summary>Texture unit of the cascade array in the lit / PBR / hooked shaders. [integration] 13 (the second spot-map
    /// unit, free since the spot maps are one array): 16–23 are the physical model's maps, which the cascades collided
    /// with on unit 16 after the merge.</summary>
    public const int TextureUnit = 13;

    public uint DepthTexture
    {
        get; private set;
    }
    public int Resolution
    {
        get; private set;
    }
    public int Layers
    {
        get; private set;
    }

    /// <summary>World → light clip space (GL depth: window depth 0..1 over the box) of each cascade, as last rendered.</summary>
    public readonly Matrix4x4[] ViewProj = new Matrix4x4[MaxCascades];
    /// <summary>Per cascade, as last rendered: x = world size of one texel, y = depth range of the box (world units),
    /// z = edge inset of the containment test (in box units, 0..1 = centre..edge), w = the sphere radius.</summary>
    public readonly Vector4[] Info = new Vector4[MaxCascades];
    /// <summary>Frame (renderer counter) each cascade was last rendered in.</summary>
    public readonly int[] RenderedFrame = new int[MaxCascades];
    /// <summary>The fitted cascades of the current frame (the candidates; a staggered cascade keeps its last one).</summary>
    internal readonly CascadeFit[] Fit = new CascadeFit[MaxCascades];
    /// <summary>Split distances of the current fit (view depth): Splits[i] .. Splits[i + 1] is cascade i's slice.</summary>
    public readonly float[] Splits = new float[MaxCascades + 1];

    private readonly GfxContext _gl = Gfx.Ctx;
    private readonly uint[] _fbo = new uint[MaxCascades];
    private readonly ShadowPassTarget _target = new();

    internal struct CascadeFit
    {
        public Matrix4x4 ViewProj;
        public Vector3 Center;        // snapped sphere centre (world)
        public float Radius, Texel, DepthRange;
        public float Inset;           // containment inset (box units)
        public float Slack;           // world distance the camera may move the sphere before a staggered cascade re-renders
    }

    /// <summary>Fraction of a staggered cascade's box kept free so it stays valid while the camera moves.</summary>
    private const float StaggerSlack = 0.08f;

    /// <summary>[check] Skip the texel snapping (tools/check_shadows.cs proves its stability check sees the shimmer).</summary>
    public static bool DebugNoSnap;

    public CascadedShadowMap()
    {
        for (int i = 0; i < MaxCascades; i++)
            RenderedFrame[i] = int.MinValue;
    }

    /// <summary>(Re)allocate for <paramref name="resolution"/>² × <paramref name="layers"/>; a no-op when unchanged.</summary>
    public unsafe void Ensure(int resolution, int layers)
    {
        resolution = Math.Clamp(resolution, 64, 8192);
        layers = Math.Clamp(layers, 1, MaxCascades);
        if (DepthTexture != 0 && resolution == Resolution && layers == Layers)
            return;
        _gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        if (DepthTexture == 0)
            DepthTexture = _gl.GenTexture();
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2DArray, DepthTexture);
        _gl.TexImage3D(TextureTarget.Texture2DArray, 0, InternalFormat.DepthComponent32f, (uint)resolution, (uint)resolution, (uint)layers, 0,
                       PixelFormat.DepthComponent, PixelType.Float, null);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        _gl.BindTexture(TextureTarget.Texture2DArray, 0);
        for (int i = 0; i < MaxCascades; i++)
        {
            if (i >= layers)
            {
                if (_fbo[i] != 0)
                {
                    _gl.DeleteFramebuffer(_fbo[i]);
                    _fbo[i] = 0;
                }
                continue;
            }
            if (_fbo[i] == 0)
                _fbo[i] = _gl.GenFramebuffer();
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[i]);
            _gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, DepthTexture, 0, i);
            _gl.DrawBuffer(DrawBufferMode.None);
            _gl.ReadBuffer(ReadBufferMode.None);
            var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != GLEnum.FramebufferComplete)
                Console.Error.WriteLine($"[shadow] cascade framebuffer {i} incomplete: {status}");
        }
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        Resolution = resolution;
        Layers = layers;
        for (int i = 0; i < MaxCascades; i++)
            RenderedFrame[i] = int.MinValue;   // new storage: everything re-renders
    }

    /// <summary>Make cascade <paramref name="i"/> the depth target (cleared, front faces culled); <see cref="EndPass"/> restores.</summary>
    public void BeginPass(int i) => _target.Begin(_gl, _fbo[i], Resolution);
    public void EndPass() => _target.End(_gl);

    /// <summary>Bind the array for sampling on <see cref="TextureUnit"/>; leaves unit 0 active.</summary>
    public void BindForReading()
    {
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + TextureUnit);
        _gl.BindTexture(TextureTarget.Texture2DArray, DepthTexture);
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>Bytes of GPU memory the array holds.</summary>
    public long Bytes => DepthTexture == 0 ? 0 : (long)Resolution * Resolution * 4 * Layers;

    /// <summary>
    /// Fit every cascade to the view (<paramref name="view"/>, <paramref name="proj"/> are the camera's matrices this frame).
    /// Allocation-free; fills <see cref="Fit"/> and <see cref="Splits"/>.
    /// </summary>
    internal void FitCascades(in Matrix4x4 view, in Matrix4x4 proj, Vector3 sunDirection, ShadowSettings s, int count, float insetTexels)
    {
        count = Math.Clamp(count, 1, MaxCascades);
        Matrix4x4.Invert(view, out var camWorld);
        bool persp = MathF.Abs(proj.M34) > 1e-6f;
        // the camera's near / far (System.Numerics conventions: right-handed, clip z 0..1, looking down −Z)
        Matrix4x4.Invert(proj, out var invProj);
        var nTL = Unproject(invProj, -1, 1, 0);
        var nBR = Unproject(invProj, 1, -1, 0);
        var fTL = Unproject(invProj, -1, 1, 1);
        float camNear = MathF.Max(-nTL.Z, 1e-3f), camFar = MathF.Max(-fTL.Z, camNear * 1.001f);
        float far = Math.Clamp(s.MaxDistance, camNear * 1.01f, camFar);
        // corner offsets per unit of view depth (perspective) or absolute (ortho)
        float hx, hy, ox = 0, oy = 0;
        if (persp)
        {
            hx = MathF.Max(MathF.Abs(nTL.X), MathF.Abs(nBR.X)) / camNear;
            hy = MathF.Max(MathF.Abs(nTL.Y), MathF.Abs(nBR.Y)) / camNear;
        }
        else
        {
            hx = (nBR.X - nTL.X) * 0.5f;
            hy = (nTL.Y - nBR.Y) * 0.5f;
            ox = (nBR.X + nTL.X) * 0.5f;
            oy = (nTL.Y + nBR.Y) * 0.5f;
        }

        // practical split scheme
        float lambda = Math.Clamp(s.SplitLambda, 0f, 1f);
        Splits[0] = camNear;
        for (int i = 1; i < count; i++)
        {
            float f = i / (float)count;
            float uni = camNear + (far - camNear) * f;
            float log = camNear * MathF.Pow(far / camNear, f);
            Splits[i] = lambda * log + (1 - lambda) * uni;
        }
        Splits[count] = far;

        // the light's basis depends on the sun direction only (rotation invariance)
        var dir = sunDirection.LengthSquared() < 1e-8f ? new Vector3(0, -1, 0) : Vector3.Normalize(sunDirection);
        var up = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(up, dir));
        var lup = Vector3.Cross(dir, right);
        float reach = s.CasterReach > 0f ? s.CasterReach : MathF.Max(s.MaxDistance, 1f);
        int res = Resolution > 0 ? Resolution : Math.Clamp(s.Resolution, 64, 8192);
        float blend = Math.Clamp(s.CascadeBlend, 0f, 0.5f);

        for (int i = 0; i < count; i++)
        {
            // each slice starts where the previous cascade's blend band begins, so the band is covered by both
            float a = i == 0 ? Splits[0] : Splits[i] - blend * (Splits[i] - Splits[i - 1]);
            float b = Splits[i + 1];
            Vector3 centerView;
            float radius;
            if (persp)
            {
                // minimal sphere of the slice: on the view axis, equidistant from the near and far corner rings
                float k2 = hx * hx + hy * hy;
                float zc = 0.5f * (a + b) * (1 + k2);
                if (zc >= b)
                {
                    zc = b;
                    radius = b * MathF.Sqrt(k2);
                }
                else
                    radius = MathF.Sqrt((b - zc) * (b - zc) + b * b * k2);
                centerView = new Vector3(0, 0, -zc);
            }
            else
            {
                centerView = new Vector3(ox, oy, -0.5f * (a + b));
                radius = MathF.Sqrt(hx * hx + hy * hy + 0.25f * (b - a) * (b - a));
            }
            // quantise the radius (float noise must never resize the box), then grow the box so the sphere stays inside
            // the part the shader reads (inset by the filter's reach, half a texel for the snap) plus, for a staggered
            // cascade, the slack that lets it be reused while the camera moves
            radius = MathF.Ceiling(radius * 32f) / 32f;
            float inset = 2f * (insetTexels + 0.5f) / res;
            float slack = i > 0 && s.FarCascadeInterval > 1 ? StaggerSlack : 0f;
            float sphere = radius;
            radius = sphere / MathF.Max(0.25f, 1f - inset - slack);
            float texel = 2f * radius / res;
            var c = Vector3.Transform(centerView, camWorld);
            float cx = Vector3.Dot(c, right), cy = Vector3.Dot(c, lup);
            if (!DebugNoSnap)
            {
                cx = MathF.Round(cx / texel) * texel;
                cy = MathF.Round(cy / texel) * texel;
            }
            float cz = Vector3.Dot(c, dir);
            var snapped = right * cx + lup * cy + dir * cz;
            var eye = snapped - dir * (radius + reach);
            var lv = Matrix4x4.CreateLookAt(eye, snapped, up);
            float depth = 2f * radius + reach;
            Fit[i].Inset = inset;
            Fit[i].Slack = slack * radius;
            var lp = Matrix4x4.CreateOrthographic(2f * radius, 2f * radius, 0f, depth);
            ref var fit = ref Fit[i];
            fit.ViewProj = lv * lp * GlDepth;
            fit.Center = snapped;
            fit.Radius = radius;
            fit.Texel = texel;
            fit.DepthRange = depth;
        }
    }

    /// <summary>System.Numerics' clip z (0..1) → GL's (−1..1): window depth spans the whole 0..1 range on both backends.</summary>
    internal static readonly Matrix4x4 GlDepth = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, -1, 1);

    private static Vector3 Unproject(in Matrix4x4 invProj, float x, float y, float z)
    {
        var v = Vector4.Transform(new Vector4(x, y, z, 1), invProj);
        return new Vector3(v.X, v.Y, v.Z) / v.W;
    }

    /// <summary>Does cascade <paramref name="i"/> as last rendered still hold the sphere this frame's fit asks it to cover?
    /// (A staggered cascade is only kept while it does.)</summary>
    internal bool StillCovers(int i)
    {
        ref var f = ref Fit[i];
        if (RenderedFrame[i] == int.MinValue || MathF.Abs(Info[i].W - f.Radius) > 1e-4f * f.Radius)
            return false;
        // the current sphere centre in the last-rendered box: |x|, |y| (box units) and z (window depth) must leave room
        var lp = Vector4.Transform(new Vector4(f.Center, 1), ViewProj[i]);
        float sx = MathF.Abs(lp.X) * f.Radius, sy = MathF.Abs(lp.Y) * f.Radius;   // world offsets in the light plane
        float zOld = (lp.Z * 0.5f + 0.5f) * f.DepthRange;                             // distance from the box's near plane
        float zNew = f.DepthRange - f.Radius;                                          // where a fresh fit puts the centre
        return MathF.Max(sx, sy) <= f.Slack && zOld - zNew <= f.Slack;
    }

    public void Dispose()
    {
        for (int i = 0; i < MaxCascades; i++)
        if (_fbo[i] != 0)
        {
            _gl.DeleteFramebuffer(_fbo[i]);
            _fbo[i] = 0;
        }
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        DepthTexture = 0;
    }
}

/// <summary>[shadows] Shared render-target handling of the array shadow maps (cascades, point cubes): remembers the target,
/// viewport and scissor it interrupts and restores them; depth cleared, front faces culled (the cheap half of the acne fix).</summary>
internal sealed class ShadowPassTarget
{
    private int _restoreFbo, _x, _y, _w, _h;
    private bool _scissor;
    private readonly int[] _vp = new int[4];

    public void Begin(GfxContext gl, uint fbo, int size)
    {
        gl.GetInteger(GLEnum.FramebufferBinding, out _restoreFbo);
        _x = 0;
        _y = 0;
        _w = Gfx.FramebufferWidth;
        _h = Gfx.FramebufferHeight;
        if (_restoreFbo != 0)
        {
            gl.GetInteger(GLEnum.Viewport, _vp.AsSpan());
            _x = _vp[0];
            _y = _vp[1];
            _w = _vp[2];
            _h = _vp[3];
        }
        _scissor = gl.IsEnabled(EnableCap.ScissorTest);
        if (_scissor)
            gl.Disable(EnableCap.ScissorTest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.Viewport(0, 0, (uint)size, (uint)size);
        gl.DepthMask(true);   // before the clear: a depth clear honours the write mask (a transparent pass may have left it off)
        gl.Clear(ClearBufferMask.DepthBufferBit);
        gl.Enable(EnableCap.DepthTest);
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Front);
    }

    public void End(GfxContext gl)
    {
        gl.CullFace(TriangleFace.Back);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_restoreFbo);
        gl.Viewport(_x, _y, (uint)_w, (uint)_h);
        if (_scissor)
            gl.Enable(EnableCap.ScissorTest);
    }
}
