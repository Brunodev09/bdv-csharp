using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>How a <see cref="Snapshot"/> turns linear light into the pixels it returns.</summary>
public enum SnapshotOutput
{
    /// <summary>What <see cref="Snapshot.Render(Scene, Camera, WorldEnvironment, int, int, bool, int)"/> always did:
    /// PBR materials Reinhard + gamma 2.2 in the shader, Lit/Unlit materials written unencoded.</summary>
    Legacy,
    /// <summary>three.js <c>WebGLRenderer</c> drawing to a canvas: every material shades linearly, then tonemaps
    /// (<see cref="SnapshotOptions.Tonemap"/> × <see cref="SnapshotOptions.Exposure"/>) and sRGB-encodes in its own
    /// shader — Unlit, Lit, PBR, hooked and custom-GLSL materials alike — so translucent surfaces blend in display
    /// space, exactly like a three.js portrait / icon renderer.</summary>
    Display,
    /// <summary>The environment's whole post stack (HDR target, bloom, grade, <see cref="PostFxSettings.Tonemap"/>,
    /// <see cref="PostFxSettings.SrgbOutput"/>/gamma) with the alpha kept — three.js <c>EffectComposer</c> +
    /// <c>OutputPass</c> into a transparent target. Uses <c>env.PostFx</c> settings even when it is disabled.</summary>
    PostFx,
}

/// <summary>Options for <see cref="Snapshot.Render(Scene, Camera, WorldEnvironment, int, int, SnapshotOptions)"/>.
/// The defaults are the three.js-faithful ones; <c>new SnapshotOptions { Output = SnapshotOutput.Legacy,
/// ThreeAlpha = false }</c> reproduces the original overload.</summary>
public sealed class SnapshotOptions
{
    /// <summary>Clear to transparent (alpha 0) instead of the environment's <see cref="WorldEnvironment.Sky"/>.</summary>
    public bool TransparentBackground = true;
    /// <summary>Render N× larger and box-filter down (1..4). 1 = no supersampling.</summary>
    public int Supersample = 2;
    /// <summary>Colour pipeline (default <see cref="SnapshotOutput.Display"/>).</summary>
    public SnapshotOutput Output = SnapshotOutput.Display;
    /// <summary>Tone mapping for <see cref="SnapshotOutput.Display"/> (three <c>renderer.toneMapping</c>). Null = the
    /// environment's <see cref="PostFxSettings.Tonemap"/> when post-fx is enabled, else none (three's default).</summary>
    public TonemapMode? Tonemap;
    /// <summary>Exposure for <see cref="SnapshotOutput.Display"/> (three <c>toneMappingExposure</c>). Null = <c>env.PostFx.Exposure</c>.</summary>
    public float? Exposure;
    /// <summary><see cref="SnapshotOutput.Display"/>: exact sRGB encoding (three <c>SRGBColorSpace</c>, default) or,
    /// when false, the <c>env.PostFx.Gamma</c> power curve.</summary>
    public bool SrgbOutput = true;
    /// <summary>three.js alpha: separate alpha blend (a 50 % pane over nothing gives alpha 0.5, not 0.25), opaque
    /// surfaces alpha 1, a transparent clear of (0, 0, 0, 0), and a premultiplied-correct downsample.</summary>
    public bool ThreeAlpha = true;
    /// <summary>Return premultiplied RGBA (what a WebGL canvas holds) instead of straight alpha (what
    /// <c>getImageData</c> / PNG files hold). Only with <see cref="ThreeAlpha"/>.</summary>
    public bool Premultiplied;
}

/// <summary>
/// Offscreen rendering (three.js WebGLRenderTarget + readPixels): render any scene — or just one
/// model, auto-framed under a studio light rig — into an RGBA image, a <see cref="Texture"/> or a
/// PNG. For inventory icons, portraits, minimaps, thumbnails and headless checks.
///
/// <code>
/// var sword = GlbLoader.Load("assets/sword.glb", w.NextId);
/// Texture icon = Snapshot.IconTexture("icon_sword", sword, 128, 384);   // transparent background
/// Snapshot.SavePng("shots/sword.png", Snapshot.Icon(sword, 256, 256), 256, 256);
/// </code>
///
/// <para>Call from <c>setup</c>/<c>update</c> (needs the GL context). The original overloads render with
/// the legacy display output (no post-fx stack): PBR materials are tonemapped + gamma-encoded in the
/// shader, unlit/lit as usual. The <see cref="SnapshotOptions"/> overload renders like three.js (in-shader
/// tonemap + sRGB, correct alpha) or through the post stack. Rows of returned images start at the TOP.</para>
/// </summary>
public static class Snapshot
{
    private static MeshRenderer? _renderer;
    private static PostProcess? _post;

    /// <summary>
    /// Render <paramref name="scene"/> through <paramref name="cam"/> with explicit options — the three.js-faithful
    /// path for portraits and icons:
    /// <code>
    /// var px = Snapshot.Render(scene, cam, env, 256, 256, new SnapshotOptions { Tonemap = TonemapMode.Neutral });
    /// </code>
    /// Returns top-down RGBA8, straight alpha unless <see cref="SnapshotOptions.Premultiplied"/>.
    /// </summary>
    public static byte[] Render(Scene scene, Camera cam, WorldEnvironment env, int width, int height, SnapshotOptions options)
    {
        Gfx.Rhi?.BeginSync();   // [malleus-perf] a capture: never deferred by RhiGl.AsyncPipelines
        try
        {
            return RenderCore(scene, cam, env, width, height, options);
        }
        finally { Gfx.Rhi?.EndSync(); }
    }

    private static byte[] RenderCore(Scene scene, Camera cam, WorldEnvironment env, int width, int height, SnapshotOptions options)
    {
        var o = options ?? new SnapshotOptions();
        if (o.Output == SnapshotOutput.Legacy && !o.ThreeAlpha)
            return Render(scene, cam, env, width, height, o.TransparentBackground, o.Supersample);

        var gl = Gfx.Ctx;
        int ss = Math.Clamp(o.Supersample, 1, 4);
        int W = width * ss, H = height * ss;
        _renderer ??= new MeshRenderer();

        gl.GetInteger((GetPName)0x8CA6, out int prevFbo);   // GL_DRAW_FRAMEBUFFER_BINDING
        Span<int> prevViewport = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, prevViewport);

        using var fb = new Framebuffer(W, H, InternalFormat.Rgba8, withDepth: true);
        bool post = env.PostFx.Enabled;
        var r = _renderer;
        r.ForceThreeAlpha = o.ThreeAlpha;
        try
        {
            scene.RebakeMatrices();
            if (o.Output == SnapshotOutput.PostFx && !env.PostFx.InShader)
            {
                _post ??= new PostProcess();
                env.PostFx.Enabled = true;
                gl.Enable(EnableCap.DepthTest);
                gl.DepthFunc(DepthFunction.Lequal);
                _post.Begin(env, W, H, o.TransparentBackground ? 0f : 1f);
                r.Render(scene, cam, env, W, H);
                _post.SceneProjection = cam.ProjectionMatrix(W, H);
                _post.SceneView = cam.ViewMatrix;
                _post.End(env, W, H, fb.Fbo, keepAlpha: true);
            }
            else
            {
                fb.Bind();
                var sky = env.Sky;
                if (o.TransparentBackground)
                    gl.ClearColor(o.ThreeAlpha ? 0f : sky.X, o.ThreeAlpha ? 0f : sky.Y, o.ThreeAlpha ? 0f : sky.Z, 0f);
                else if (o.Output != SnapshotOutput.Legacy)
                {
                    // three converts a background colour to the output colour space (no tone mapping).
                    bool srgbClear = o.Output == SnapshotOutput.Display ? o.SrgbOutput : env.PostFx.SrgbOutput;
                    var c = srgbClear ? new Vector3(Srgb(sky.X), Srgb(sky.Y), Srgb(sky.Z))
                                         : new Vector3(MathF.Pow(sky.X, 1f / env.PostFx.Gamma), MathF.Pow(sky.Y, 1f / env.PostFx.Gamma), MathF.Pow(sky.Z, 1f / env.PostFx.Gamma));
                    gl.ClearColor(c.X, c.Y, c.Z, 1f);
                }
                else
                    gl.ClearColor(sky.X, sky.Y, sky.Z, 1f);
                gl.DepthMask(true);
                gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                gl.Enable(EnableCap.DepthTest);
                gl.DepthFunc(DepthFunction.Lequal);
                gl.Enable(EnableCap.Blend);
                gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                env.PostFx.Enabled = false;
                if (o.Output == SnapshotOutput.Display)
                {
                    r.OutTransform = true;
                    r.OutTonemap = o.Tonemap ?? (post ? env.PostFx.Tonemap : TonemapMode.None);
                    r.OutExposure = o.Exposure ?? env.PostFx.Exposure;
                    r.OutSrgb = o.SrgbOutput;
                    r.OutGamma = env.PostFx.Gamma;
                }
                else if (o.Output == SnapshotOutput.PostFx)   // an InShader environment: its post stack IS the shader output
                {
                    r.OutTransform = true;
                    r.OutTonemap = env.PostFx.Tonemap;
                    r.OutExposure = env.PostFx.Exposure;
                    r.OutSrgb = env.PostFx.SrgbOutput;
                    r.OutGamma = env.PostFx.Gamma;
                }
                r.Render(scene, cam, env, W, H);
            }
        }
        finally
        {
            env.PostFx.Enabled = post;
            r.OutTransform = false;
            r.ForceThreeAlpha = false;
        }

        var big = new byte[W * H * 4];
        fb.Bind();
        unsafe
        {
            fixed (byte* p = big)
                gl.ReadPixels(0, 0, (uint)W, (uint)H, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        gl.Viewport(prevViewport[0], prevViewport[1], (uint)prevViewport[2], (uint)prevViewport[3]);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        gl.Enable(EnableCap.Blend);
        gl.Enable(EnableCap.CullFace);
        gl.Enable(EnableCap.DepthTest);

        return o.ThreeAlpha ? ResolvePremultiplied(big, W, H, width, height, ss, o.Premultiplied)
                            : ResolveLegacy(big, W, H, width, height, ss);
    }

    /// <summary><see cref="Render(Scene, Camera, WorldEnvironment, int, int, SnapshotOptions)"/> into a texture.
    /// Pass the texture from the previous call as <paramref name="reuse"/> to update it in place (same size: no new
    /// GL texture). Straight alpha, sRGB-sampled unless <paramref name="srgb"/> is false (the Gui draws texels as-is).</summary>
    public static Texture RenderTexture(string name, Scene scene, Camera cam, WorldEnvironment env, int width, int height,
                                        SnapshotOptions? options = null, Texture? reuse = null, bool srgb = true)
    {
        var px = Render(scene, cam, env, width, height, options ?? new SnapshotOptions());
        if (reuse != null && reuse.Width == width && reuse.Height == height && reuse.IsSrgb == srgb)
        {
            reuse.Update(px);
            return reuse;
        }
        return Texture.Create(name, width, height, px,
            new TextureOptions { Srgb = srgb, Wrap = TextureWrap.Clamp, Mipmaps = false, Anisotropy = 1 }, register: false);
    }

    private static float Srgb(float c) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;

    /// <summary>Box-filter a premultiplied buffer (what three.js / a WebGL canvas holds): average the premultiplied
    /// colour and the alpha, then un-premultiply (straight = ΣC / ΣA) unless premultiplied output is asked for.</summary>
    private static byte[] ResolvePremultiplied(byte[] big, int W, int H, int width, int height, int ss, bool premultiplied)
    {
        var outp = new byte[width * height * 4];
        int n = ss * ss;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    int srcY = H - 1 - (y * ss + sy);
                    int o = (srcY * W + x * ss) * 4;
                    for (int sx = 0; sx < ss; sx++, o += 4)
                    {
                        r += big[o];
                        g += big[o + 1];
                        b += big[o + 2];
                        a += big[o + 3];
                    }
                }
                int d = (y * width + x) * 4;
                if (premultiplied || a >= 255 * n)
                {
                    outp[d] = (byte)((r + n / 2) / n);
                    outp[d + 1] = (byte)((g + n / 2) / n);
                    outp[d + 2] = (byte)((b + n / 2) / n);
                }
                else if (a > 0)
                {
                    outp[d] = (byte)Math.Min(255, (r * 255 + a / 2) / a);
                    outp[d + 1] = (byte)Math.Min(255, (g * 255 + a / 2) / a);
                    outp[d + 2] = (byte)Math.Min(255, (b * 255 + a / 2) / a);
                }
                outp[d + 3] = (byte)((a + n / 2) / n);
            }
        return outp;
    }

    /// <summary>Render <paramref name="scene"/> through <paramref name="cam"/>. Supersampled
    /// <paramref name="supersample"/>× then box-filtered down for clean edges.</summary>
    public static byte[] Render(Scene scene, Camera cam, WorldEnvironment env, int width, int height,
                                bool transparentBackground = true, int supersample = 2)
    {
        var gl = Gfx.Ctx;
        int ss = Math.Clamp(supersample, 1, 4);
        int W = width * ss, H = height * ss;
        _renderer ??= new MeshRenderer();

        gl.GetInteger((GetPName)0x8CA6, out int prevFbo);   // GL_DRAW_FRAMEBUFFER_BINDING
        Span<int> prevViewport = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, prevViewport);

        using var fb = new Framebuffer(W, H, InternalFormat.Rgba8, withDepth: true);
        fb.Bind();
        var sky = env.Sky;
        gl.ClearColor(sky.X, sky.Y, sky.Z, transparentBackground ? 0f : 1f);
        gl.DepthMask(true);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.Blend);
        // Premultiplied-friendly alpha accumulation so a transparent background stays clean.
        gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);

        bool post = env.PostFx.Enabled;
        env.PostFx.Enabled = false;   // display-space output: there is no post stack here
        scene.RebakeMatrices();
        _renderer.Render(scene, cam, env, W, H);
        env.PostFx.Enabled = post;

        var big = new byte[W * H * 4];
        unsafe
        {
            fixed (byte* p = big)
                gl.ReadPixels(0, 0, (uint)W, (uint)H, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        gl.Viewport(prevViewport[0], prevViewport[1], (uint)prevViewport[2], (uint)prevViewport[3]);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        return ResolveLegacy(big, W, H, width, height, ss);
    }

    /// <summary>The original downsample: flip to top-down rows and box-filter the supersampled image
    /// (alpha-weighted, so edges against a transparent background don't pick up the clear colour).</summary>
    private static byte[] ResolveLegacy(byte[] big, int W, int H, int width, int height, int ss)
    {
        var outp = new byte[width * height * 4];
        int n = ss * ss;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (int sy = 0; sy < ss; sy++)
                    for (int sx = 0; sx < ss; sx++)
                    {
                        int srcY = H - 1 - (y * ss + sy);
                        int o = (srcY * W + x * ss + sx) * 4;
                        float al = big[o + 3] / 255f;
                        r += big[o] * al;
                        g += big[o + 1] * al;
                        b += big[o + 2] * al;
                        a += al;
                    }
                int d = (y * width + x) * 4;
                if (a > 1e-4f)
                {
                    outp[d] = (byte)(r / a);
                    outp[d + 1] = (byte)(g / a);
                    outp[d + 2] = (byte)(b / a);
                }
                outp[d + 3] = (byte)Math.Clamp(a / n * 255f + 0.5f, 0, 255);
            }
        return outp;
    }

    /// <summary>
    /// Render one object (e.g. a loaded .glb or a procedural model) auto-framed to fill
    /// <paramref name="fill"/> of the image, under a warm key / cool rim / fill studio rig, on a
    /// transparent background. The object is temporarily parented into a private scene and returned
    /// to its previous parent afterwards.
    /// </summary>
    public static byte[] Icon(SimObject subject, int width, int height, Vector3? viewDir = null, float fill = 0.88f,
                              float fovDegrees = 18f, Vector3? ambient = null, int supersample = 2, SnapshotOptions? options = null)
    {
        var scene = new Scene();
        var prevParent = subject.Parent;
        prevParent?.RemoveChild(subject);
        scene.AddObject(subject);
        scene.RebakeMatrices();

        // World bounds of every mesh under the subject.
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        void Walk(SimObject o)
        {
            foreach (var c in o.Components)
            {
                Mesh? m = c switch
                {
                    MeshComponent mc => mc.Mesh,
                    SkinnedMeshComponent sk => sk.Mesh,
                    _ => null
                };
                if (m == null)
                    continue;
                var b = Frustum.TransformBounds(new Bounds(m.BoundsMin, m.BoundsMax), o.WorldMatrix);
                min = Vector3.Min(min, b.Min);
                max = Vector3.Max(max, b.Max);
            }
            foreach (var ch in o.Children)
                Walk(ch);
        }
        Walk(subject);
        if (min.X > max.X)
        {
            min = -Vector3.One * 0.5f;
            max = Vector3.One * 0.5f;
        }
        var center = (min + max) * 0.5f;
        float radius = MathF.Max((max - min).Length() * 0.5f, 1e-3f);

        var dir = Vector3.Normalize(viewDir ?? new Vector3(0.45f, 0.35f, 1f));
        var cam = new Camera();
        cam.Perspective(fovDegrees);
        float aspect = width / (float)height;
        float tanY = MathF.Tan(fovDegrees * 0.5f * MathF.PI / 180f), tanX = tanY * aspect;
        // Fit the projected box, not a bounding sphere: tall swords and wide shields fill their cells.
        var upHint = MathF.Abs(dir.Y) > 0.95f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(upHint, dir));
        var up = Vector3.Cross(dir, right);
        float minR = float.MaxValue, maxR = float.MinValue, minU = float.MaxValue, maxU = float.MinValue, maxD = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z) - center;
            float r = Vector3.Dot(c, right), u = Vector3.Dot(c, up), d = Vector3.Dot(c, dir);
            minR = MathF.Min(minR, r);
            maxR = MathF.Max(maxR, r);
            minU = MathF.Min(minU, u);
            maxU = MathF.Max(maxU, u);
            maxD = MathF.Max(maxD, d);
        }
        var aim = center + right * (minR + maxR) * 0.5f + up * (minU + maxU) * 0.5f;
        float ex = (maxR - minR) * 0.5f, ey = (maxU - minU) * 0.5f;
        float f = MathF.Max(fill, 0.1f);
        float dist = MathF.Max(ex / (tanX * f), ey / (tanY * f)) + maxD;
        cam.Position = aim + dir * dist;
        cam.Target = aim;
        cam.Up = up;
        cam.Near = MathF.Max(0.005f, dist - radius * 2.5f);
        cam.Far = dist + radius * 4f;

        var env = new WorldEnvironment
        {
            Ambient = ambient ?? new Vector3(0.35f, 0.36f, 0.42f),
            AmbientGround = new Vector3(0.12f, 0.1f, 0.08f),
            Sky = Vector3.Zero,
        };
        env.Shadows.Enabled = false;
        env.Reflections.Intensity = 0.8f;
        env.Reflections.Sky = new Vector3(0.9f, 0.88f, 0.85f);
        env.Reflections.Ground = new Vector3(0.12f, 0.1f, 0.09f);
        // Key light = the environment sun from upper front-left, warm.
        env.Sun = new DirectionalLight(Vector3.Normalize(new Vector3(0.5f, -0.8f, -0.6f)), new Vector3(2.4f, 2.2f, 1.95f));
        var rim = new SimObject(-100, "__rim");
        rim.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(-0.6f, -0.3f, 0.8f)), Color = new Vector3(0.75f, 0.85f, 1.1f), Intensity = 1.4f });
        scene.AddObject(rim);
        var fillL = new SimObject(-101, "__fill");
        fillL.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(0.7f, 0.1f, -0.5f)), Color = new Vector3(1f, 0.75f, 0.55f), Intensity = 0.5f });
        scene.AddObject(fillL);

        try
        {
            return options != null ? Render(scene, cam, env, width, height, options)
                                   : Render(scene, cam, env, width, height, transparentBackground: true, supersample);
        }
        finally
        {
            scene.RemoveObject(subject);
            prevParent?.AddChild(subject);
        }
    }

    /// <summary><see cref="Icon"/> uploaded straight into a registered texture (sRGB, smooth).</summary>
    public static Texture IconTexture(string name, SimObject subject, int width, int height, Vector3? viewDir = null, float fill = 0.88f,
                                      SnapshotOptions? options = null)
        => Texture.Create(name, width, height, Icon(subject, width, height, viewDir, fill, options: options),
                          new TextureOptions { Srgb = true, Wrap = TextureWrap.Clamp, Mipmaps = false, Anisotropy = 1 });

    /// <summary>Write a top-down RGBA image to PNG.</summary>
    public static void SavePng(string path, byte[] rgba, int width, int height)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        PngWriter.SavePng(path, width, height, rgba);
    }
}
