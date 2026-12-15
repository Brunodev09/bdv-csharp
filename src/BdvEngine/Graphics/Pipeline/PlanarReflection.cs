using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// A planar mirror: the owner node's mesh shows the scene reflected in the node's local XY plane (its +Z axis is the
/// mirror's normal, facing the viewer). Requires <see cref="RenderPipelineSettings.Enabled"/>.
/// <code>
/// var mirror = w.Add(Primitives.Plane(1).Mesh, PlanarReflection.SurfaceMaterial("hall_mirror")).At(0, 1.3f, -1.5f);
/// mirror.Object.AddComponent(new PlanarReflection { Tint = new Vector3(0.72f, 0.70f, 0.65f), Msaa = 4 });
/// </code>
/// <para><b>How it renders.</b> Each frame the mirror is visible and faces the camera, the world pass renders the scene
/// from the camera mirrored in the plane — after the world's shadow passes, sharing their maps and lights — with an
/// oblique near plane on the mirror (nothing behind it leaks in). The projection is cropped to the mirror's footprint on
/// screen, so the reflection's pixels map about 1:1 to the screen pixels the mirror covers (<see cref="ResolutionScale"/>,
/// capped at <see cref="MaxResolution"/>): a small hand mirror costs a small render, a large one gets full detail.
/// The surface material projects the reflection (<see cref="SurfaceMaterial"/>, or your own shader with
/// <see cref="Texture"/> and <see cref="TextureMatrixColumns"/>).</para>
/// </summary>
public sealed class PlanarReflection : BaseComponent
{
    public PlanarReflection() : base(new ReflectionData()) { }
    private sealed class ReflectionData : IComponentData
    {
        public string Name { get; set; } = "planar_reflection"; public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }

    /// <summary>Colour the reflection is overlay-blended with (three.js Reflector's <c>color</c>; 0.5 grey = neutral).</summary>
    public Vector3 Tint = new(0.5f, 0.5f, 0.5f);
    /// <summary>Distance (metres) the clip plane is pushed behind the surface (hides seams where objects touch the mirror).</summary>
    public float ClipBias = 0.003f;
    /// <summary>MSAA samples of the reflection render (rounded to the device).</summary>
    [Range(0, 8)] public int Msaa = 4;
    /// <summary>Reflection pixels per screen pixel of the mirror's footprint.</summary>
    [Range(0.1f, 2f)] public float ResolutionScale = 1f;
    /// <summary>&gt; 0: a fixed square target of this size over the camera's whole view (no footprint crop) — three.js
    /// Reflector's <c>textureWidth</c> / <c>textureHeight</c>. 0 (default): fitted to the mirror's footprint.</summary>
    public int FixedResolution;
    /// <summary>Largest reflection target side, in pixels.</summary>
    public int MaxResolution = 2048;
    /// <summary>Layers the reflection sees in addition to the world camera's (a true-form layer only mirrors show).</summary>
    public uint ExtraLayers;
    /// <summary>Render even when the camera is behind the mirror (it is never seen from there otherwise).</summary>
    public bool RenderBackFacing;

    /// <summary>The reflection (linear HDR). Sample it at <c>TextureMatrix × world position</c> (projective).</summary>
    public Texture? Texture => _resolved?.Texture;
    /// <summary>World → reflection texture (projective: divide by w) as four columns for <c>dot(col, vec4(world, 1))</c>.</summary>
    public Vector4[] TextureMatrixColumns { get; } = new Vector4[4];
    /// <summary>Rendered this frame (false: last image kept — off screen, facing away).</summary>
    public bool RenderedThisFrame
    {
        get; private set;
    }
    /// <summary>Size of the last reflection render.</summary>
    public int Width
    {
        get; private set;
    }
    public int Height
    {
        get; private set;
    }

    internal static readonly List<PlanarReflection> Active = new();
    private static MeshRenderer? _renderer;
    private readonly Camera _cam = new();
    private RenderTexture? _resolved;
    private uint _msFbo, _msColor, _msDepth, _depthTex, _depthFbo;
    private int _msW, _msH, _msSamples;

    public override void Load()
    {
        if (!Active.Contains(this))
            Active.Add(this);
    }
    public override void Unload()
    {
        Active.Remove(this);
    }

    /// <summary>The built-in mirror surface material: projects the reflection of the <see cref="PlanarReflection"/> on the same
    /// node, overlay-blended with its <see cref="Tint"/> (three.js Reflector's look). Unique per <paramref name="name"/>.</summary>
    public static Material SurfaceMaterial(string name)
    {
        var m = Materials.Shader(name, Frag, Vert);
        m.ShadowUsesShader = false;
        m.CastShadows = false;
        return m;
    }

    private const string Vert = @"
uniform vec4 u_rc0, u_rc1, u_rc2, u_rc3;
out vec4 v_refl;
void main() {
    standardVertex();
    vec4 p = vec4(v_worldPos, 1.0);
    v_refl = vec4(dot(u_rc0, p), dot(u_rc1, p), dot(u_rc2, p), dot(u_rc3, p));
}";

    private const string Frag = @"
uniform sampler2D u_reflTex;
uniform vec3 u_reflTint;
in vec4 v_refl;
float overlay1(float b, float t) { return b < 0.5 ? 2.0 * b * t : 1.0 - 2.0 * (1.0 - b) * (1.0 - t); }
void main() {
    vec3 base = textureProj(u_reflTex, v_refl).rgb;
    fragColor = vec4(overlay1(base.r, u_reflTint.r), overlay1(base.g, u_reflTint.g), overlay1(base.b, u_reflTint.b), 1.0);
}";

    private static readonly string[] ColNames = { "u_rc0", "u_rc1", "u_rc2", "u_rc3" };

    /// <summary>Render every active, visible, camera-facing reflection (inside the world pass, after its shadows).</summary>
    internal static void RenderAll(FramePipeline pipe, MeshRenderer world, Scene scene, Camera cam, WorldEnvironment env, int vw, int vh)
    {
        for (int i = 0; i < Active.Count; i++)
        {
            var r = Active[i];
            r.RenderedThisFrame = false;
            if (r.Owner == null || !VisibleInTree(r.Owner))
                continue;
            long a0 = RenderGraph.AllocProbe ? GC.GetAllocatedBytesForCurrentThread() : 0;
            r.Render(world, scene, cam, env, vw, vh);
            if (RenderGraph.AllocProbe)
                Console.WriteLine($"[alloc] reflection total: {GC.GetAllocatedBytesForCurrentThread() - a0} B");
        }
    }

    private static bool VisibleInTree(SimObject o)
    {
        for (var p = o; p != null; p = p.Parent)
        if (!p.Visible)
            return false;
        return true;
    }

    private void Render(MeshRenderer world, Scene scene, Camera cam, WorldEnvironment env, int vw, int vh)
    {
        var mc = FindMesh(Owner);
        var M = Owner.WorldMatrix;
        var pos = M.Translation;
        var normal = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, M));
        var camPos = cam.Position;
        if (!RenderBackFacing && Vector3.Dot(pos - camPos, normal) > 0)
            return;   // facing away

        // the mirrored camera (a proper camera at the reflected eye: no winding flip)
        var view = cam.ViewMatrix;
        Matrix4x4.Invert(view, out var camWorld);
        var fwd = -new Vector3(camWorld.M31, camWorld.M32, camWorld.M33);
        var up = new Vector3(camWorld.M21, camWorld.M22, camWorld.M23);
        Vector3 Reflect(Vector3 p) => p - 2f * Vector3.Dot(p - pos, normal) * normal;
        Vector3 ReflectDir(Vector3 d) => d - 2f * Vector3.Dot(d, normal) * normal;
        var rc = _cam;
        rc.Mode = ProjectionMode.Perspective;
        rc.Position = Reflect(camPos);
        rc.Target = rc.Position + ReflectDir(fwd);
        rc.Up = ReflectDir(up);
        rc.FieldOfView = cam.FieldOfView;
        rc.Near = cam.Near;
        rc.Far = cam.Far;
        rc.LayerMask = cam.LayerMask | ExtraLayers;
        rc.ViewOverride = null;
        var rview = rc.ViewMatrix;
        var proj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);

        // crop the projection to the mirror's footprint (its world bounds through the reflected camera)
        var vp = rview * proj;
        float x0 = 1, y0 = 1, x1 = -1, y1 = -1;
        bool any = false;
        if (mc != null)
        {
            var bmin = mc.Mesh.BoundsMin;
            var bmax = mc.Mesh.BoundsMax;
            for (int k = 0; k < 8; k++)
            {
                var corner = new Vector3((k & 1) != 0 ? bmax.X : bmin.X, (k & 2) != 0 ? bmax.Y : bmin.Y, (k & 4) != 0 ? bmax.Z : bmin.Z);
                var cw = Vector4.Transform(new Vector4(Vector3.Transform(corner, M), 1f), vp);
                if (cw.W <= 1e-5f)
                {
                    x0 = y0 = -1;
                    x1 = y1 = 1;
                    any = true;
                    break;
                }
                float nx = cw.X / cw.W, ny = cw.Y / cw.W;
                x0 = MathF.Min(x0, nx);
                x1 = MathF.Max(x1, nx);
                y0 = MathF.Min(y0, ny);
                y1 = MathF.Max(y1, ny);
                any = true;
            }
        }
        if (!any || FixedResolution > 0)
        {
            x0 = y0 = -1;
            x1 = y1 = 1;
        }
        x0 = MathF.Max(x0, -1);
        y0 = MathF.Max(y0, -1);
        x1 = MathF.Min(x1, 1);
        y1 = MathF.Min(y1, 1);
        if (x1 <= x0 || y1 <= y0)
            return;   // off screen
        int fbW = Math.Max(1, Gfx.FramebufferWidth), fbH = Math.Max(1, Gfx.FramebufferHeight);
        int w = Math.Clamp((int)MathF.Ceiling((x1 - x0) * 0.5f * fbW * ResolutionScale), 8, MaxResolution);
        int h = Math.Clamp((int)MathF.Ceiling((y1 - y0) * 0.5f * fbH * ResolutionScale), 8, MaxResolution);
        if (FixedResolution > 0)
            w = h = FixedResolution;
        // crop: NDC [x0,x1]×[y0,y1] → [-1,1]²  (clip' = clip × S)
        float sx = 2f / (x1 - x0), sy = 2f / (y1 - y0);
        var S = new Matrix4x4(sx, 0, 0, 0, 0, sy, 0, 0, 0, 0, 1, 0, -(x0 + x1) / (x1 - x0), -(y0 + y1) / (y1 - y0), 0, 1);
        var cropped = proj * S;

        // oblique near plane on the mirror (view space of the reflected camera), pushed ClipBias behind the surface
        var planeW = new Vector4(normal, -Vector3.Dot(normal, pos - normal * ClipBias));
        Matrix4x4.Invert(rview, out var rviewInv);
        // a plane transforms by the inverse transpose: view-space plane = planeW × (view⁻¹)ᵀ … in row-vector form: C = (V⁻¹ · planeᵀ)
        var C = new Vector4(
            planeW.X * rviewInv.M11 + planeW.Y * rviewInv.M12 + planeW.Z * rviewInv.M13 + planeW.W * rviewInv.M14,
            planeW.X * rviewInv.M21 + planeW.Y * rviewInv.M22 + planeW.Z * rviewInv.M23 + planeW.W * rviewInv.M24,
            planeW.X * rviewInv.M31 + planeW.Y * rviewInv.M32 + planeW.Z * rviewInv.M33 + planeW.W * rviewInv.M34,
            planeW.X * rviewInv.M41 + planeW.Y * rviewInv.M42 + planeW.Z * rviewInv.M43 + planeW.W * rviewInv.M44);
        var oblique = Oblique(cropped, C);

        rc.ProjectionOverride = oblique;
        int samples = FramePipeline.EffectiveSamples(Msaa);
        EnsureTargets(w, h, samples);
        // world → reflection texture: view × projection (x, y, w: the oblique z doesn't matter) × bias into the w×h corner
        float fx = w / (float)_msW, fy = h / (float)_msH;
        var tm = rview * oblique * new Matrix4x4(0.5f * fx, 0, 0, 0, 0, 0.5f * fy, 0, 0, 0, 0, 1, 0, 0.5f * fx, 0.5f * fy, 0, 1);
        TextureMatrixColumns[0] = new Vector4(tm.M11, tm.M21, tm.M31, tm.M41);
        TextureMatrixColumns[1] = new Vector4(tm.M12, tm.M22, tm.M32, tm.M42);
        TextureMatrixColumns[2] = new Vector4(tm.M13, tm.M23, tm.M33, tm.M43);
        TextureMatrixColumns[3] = new Vector4(tm.M14, tm.M24, tm.M34, tm.M44);

        var gl = Gfx.Ctx;
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prevFbo);
        Span<int> prevVp = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, prevVp);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, samples > 1 ? _msFbo : _depthFbo);
        gl.Viewport(0, 0, (uint)w, (uint)h);
        gl.Disable(EnableCap.ScissorTest);
        gl.DepthMask(true);
        var sky = env.Sky;
        gl.ClearColor(sky.X, sky.Y, sky.Z, 1f);
        gl.ClearDepth(1.0);
        gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Back);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        var r = _renderer ??= new MeshRenderer();
        r.SharedFrame = world;
        r.NoGpuScene = true;
        r.ForceHdr = true;
        r.LayerMaskOverride = rc.LayerMask;
        bool was = Owner.Visible;
        Owner.Visible = false;   // the mirror is not in its own reflection
        try
        {
            r.RenderRoot(scene.Root, null, rc, env, vw, vh);
        }
        finally { Owner.Visible = was; r.SharedFrame = null; }

        if (samples > 1)
        {
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _msFbo);
            gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _resolved!.Fbo);
            // the whole target, not the w × h corner: a whole-image resolve is one resolve pass on WebGPU (a sub-rectangle
            // goes through a temporary image and a shader blit)
            gl.BlitFramebuffer(0, 0, _msW, _msH, 0, 0, _msW, _msH, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        gl.Viewport(prevVp[0], prevVp[1], (uint)prevVp[2], (uint)prevVp[3]);
        FullscreenPass.ForgetBindings();
        Width = w;
        Height = h;
        RenderedThisFrame = true;

        // the surface material (built-in or any material declaring these uniforms)
        var mat = mc?.Material;
        if (mat != null)
        {
            mat.Set("u_reflTex", _resolved!.Texture).Set("u_reflTint", Tint);
            for (int k = 0; k < 4; k++)
                mat.Set(ColNames[k], TextureMatrixColumns[k]);
        }
    }

    /// <summary>Lengyel's oblique near plane. The engine's projections are 0..1-depth matrices, but both backends clip at
    /// −w ≤ z ≤ w (GL's rule; WebGPU's translated epilogue maps it the same way), so the near plane is z + w = 0: the third
    /// clip column becomes a·C − column 4 (row-vector projection <paramref name="P"/>, view-space plane C with C·v &gt; 0 on
    /// the visible side), with a chosen so the far plane still passes through the frustum corner opposite the plane.</summary>
    internal static Matrix4x4 Oblique(in Matrix4x4 P, Vector4 C)
    {
        Matrix4x4.Invert(P, out var inv);
        var corner = new Vector4(MathF.Sign(C.X), MathF.Sign(C.Y), 1f, 1f);
        var q = Vector4.Transform(corner, inv);
        var col4 = new Vector4(P.M14, P.M24, P.M34, P.M44);
        float a = 2f * Vector4.Dot(col4, q) / Vector4.Dot(C, q);
        var r = P;
        r.M13 = a * C.X - P.M14;
        r.M23 = a * C.Y - P.M24;
        r.M33 = a * C.Z - P.M34;
        r.M43 = a * C.W - P.M44;
        return r;
    }

    private static MeshComponent? FindMesh(SimObject o)
    {
        var comps = o.Components;
        for (int i = 0; i < comps.Count; i++)
        if (comps[i] is MeshComponent m)
            return m;   // (indexed: no boxed enumerator)
        return null;
    }

    /// <summary>Targets of at least w × h (grown in 64-pixel steps, shrunk when less than half is used): the footprint of a
    /// moving mirror changes every frame, its targets don't — the render uses the w × h corner.</summary>
    private unsafe void EnsureTargets(int w, int h, int samples)
    {
        static int Up64(int v) => (v + 63) & ~63;
        int W = _msW, H = _msH;
        if (_resolved == null || samples != _msSamples || w > W || h > H || w * 2 < W || h * 2 < H)
        {
            W = Math.Min(Up64(w), Math.Max(w, MaxResolution));
            H = Math.Min(Up64(h), Math.Max(h, MaxResolution));
        }
        if (_resolved != null && W == _msW && H == _msH && samples == _msSamples)
            return;
        var gl = Gfx.Ctx;
        _resolved ??= new RenderTexture("planar_reflection", W, H);
        _resolved.Resize(W, H);
        if (_msFbo == 0)
            _msFbo = gl.GenFramebuffer();
        if (_depthFbo == 0)
            _depthFbo = gl.GenFramebuffer();
        if (samples > 1)
        {
            if (_msColor == 0)
                _msColor = gl.GenRenderbuffer();
            if (_msDepth == 0)
                _msDepth = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msColor);
            gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)samples, InternalFormat.Rgba16f, (uint)W, (uint)H);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msDepth);
            gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)samples, InternalFormat.DepthComponent32f, (uint)W, (uint)H);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _msFbo);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _msColor);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _msDepth);
        }
        else
        {
            if (_depthTex == 0)
                _depthTex = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depthTex);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent32f, (uint)W, (uint)H);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _depthFbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _resolved.Texture.GlHandle, 0);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _depthTex);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        _msW = W;
        _msH = H;
        _msSamples = samples;
    }

    /// <summary>Bytes of this reflection's targets.</summary>
    public long TargetBytes => _resolved == null ? 0 : (long)_msW * _msH * (8 + (_msSamples > 1 ? _msSamples * (8 + 4) : 4));

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        _resolved?.Dispose();
        _resolved = null;
        if (_msFbo != 0)
            gl.DeleteFramebuffer(_msFbo);
        if (_depthFbo != 0)
            gl.DeleteFramebuffer(_depthFbo);
        if (_msColor != 0)
            gl.DeleteRenderbuffer(_msColor);
        if (_msDepth != 0)
            gl.DeleteRenderbuffer(_msDepth);
        if (_depthTex != 0)
            gl.DeleteRenderbuffer(_depthTex);
        _msFbo = _depthFbo = _msColor = _msDepth = _depthTex = 0;
    }
}
