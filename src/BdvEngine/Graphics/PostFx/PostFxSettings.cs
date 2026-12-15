using System.Numerics;

namespace BdvEngine;

/// <summary>Curve used to bring unbounded HDR light into the 0..1 a display can show.</summary>
public enum TonemapMode
{
    /// <summary>Clip anything above 1. Everything bright turns into a flat white blob, which is
    /// exactly what makes un-tonemapped renders look cheap.</summary>
    None,
    /// <summary>x/(1+x). Cheap, never clips, but desaturates highlights and lifts the whole image
    /// slightly. Fine for stylised work.</summary>
    Reinhard,
    /// <summary>Filmic ACES approximation. Keeps colour in bright regions and holds contrast in the
    /// shadows — the default, and the single biggest reason a render stops looking flat.</summary>
    Aces,
    /// <summary>three.js <c>ACESFilmicToneMapping</c>, exactly: the RRT+ODT fit with ACES input/output
    /// matrices and three's exposure scale (÷0.6). Highlights desaturate toward white the way
    /// three renders them — use it when matching a three.js look (emissives read white-hot).</summary>
    AcesFilmic,
    /// <summary>Khronos PBR Neutral (three.js <c>NeutralToneMapping</c>): keeps base colours' hue and
    /// saturation almost untouched up to ~0.8 and only compresses highlights. Right for stylised /
    /// pixel-art palettes where a filmic curve would desaturate the art direction.</summary>
    Neutral,
    /// <summary>three.js <c>AgXToneMapping</c> (Filament's AgX in Rec.2020 primaries, base look): gentle highlight
    /// roll-off that keeps saturated lights from going flat; a little lower contrast than ACES.</summary>
    AgX,
    /// <summary>three.js <c>CineonToneMapping</c> (Hejl–Burgess-Dawson filmic curve): punchy, crushes darks a little.</summary>
    Cineon,
}

/// <summary>Where a <see cref="PostPass"/> runs in the post stack.</summary>
public enum PostPassStage
{
    /// <summary>On the linear HDR scene (bloom already added), before exposure / tonemap / grading — three.js passes
    /// between <c>RenderPass</c>/<c>UnrealBloomPass</c> and <c>OutputPass</c>.</summary>
    Hdr,
    /// <summary>On the final display-encoded image (after tonemap, grading and the sRGB encode) — three.js passes after
    /// <c>OutputPass</c> (FXAA, colour LUT on display values, scanlines).</summary>
    Display,
}

/// <summary>
/// A custom full-screen pass in the post stack (three.js <c>ShaderPass</c>):
/// <code>
/// var pass = new PostPass(new FullscreenShader("scanlines", @"
///     uniform sampler2D u_input; uniform float u_strength; in vec2 v_uv; out vec4 fragColor;
///     void main() { vec4 c = texture(u_input, v_uv); fragColor = vec4(c.rgb * (1.0 - u_strength * step(0.5, fract(gl_FragCoord.y * 0.5))), c.a); }"),
///     PostPassStage.Display) { OnBind = sh => sh.SetUniform("u_strength", 0.2f) };
/// w.Environment.PostFx.Passes.Add(pass);
/// </code>
/// The input image is bound to <see cref="InputUniform"/> on texture unit 0; <see cref="OnBind"/> sets your uniforms
/// (units 1+ are free for your own textures). Passes of a stage run in list order, each reading the previous one's output.
/// </summary>
public sealed class PostPass
{
    public PostPass(Shader shader, PostPassStage stage = PostPassStage.Hdr, string inputUniform = "u_input")
    {
        Shader = shader;
        Stage = stage;
        InputUniform = inputUniform;
    }
    public Shader Shader
    {
        get; set;
    }
    public PostPassStage Stage
    {
        get; set;
    }
    public bool Enabled { get; set; } = true;
    /// <summary>Sampler uniform that receives the input image (three.js ShaderPass's <c>textureID</c>, <c>tDiffuse</c>).</summary>
    public string InputUniform
    {
        get; set;
    }
    /// <summary>Called after the program is bound, before the draw: set uniforms (and bind extra textures on units ≥ 1).
    /// The arguments are the shader and the target size in pixels.</summary>
    public Action<Shader, int, int>? OnBind
    {
        get; set;
    }
    /// <summary>Sampler uniform that receives the 3D scene's depth texture (window depth 0..1 of the camera's projection,
    /// <see cref="DepthTextureUnit"/>) — depth of field, fog, outlines. Null (default) = none, and no depth texture is
    /// kept for it. The post stack then renders the scene into a target with a sampleable depth attachment.</summary>
    public string? DepthUniform
    {
        get; set;
    }
    /// <summary>Texture unit of <see cref="DepthUniform"/> (units 1.. are free for <see cref="OnBind"/> otherwise).</summary>
    public const int DepthTextureUnit = 7;
}

/// <summary>A <see cref="Shader"/> over the post stack's full-screen triangle: your fragment source gets
/// <c>in vec2 v_uv</c> (0..1 across the target); pass a vertex source to replace <see cref="VertexSource"/>.</summary>
public sealed class FullscreenShader : Shader
{
    /// <summary>The default vertex stage: <c>out vec2 v_uv</c> from <c>gl_VertexID</c> (one triangle, no buffers).</summary>
    public const string VertexSource = @"#version 410 core
out vec2 v_uv;
void main() {
    v_uv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
    gl_Position = vec4(v_uv * 2.0 - 1.0, 0.0, 1.0);
}";
    public FullscreenShader(string name, string fragment, string? vertex = null) : base(name)
    {
        LenientUniforms = true;   // a uniform the GLSL compiler stripped (or never declared) is a silent no-op
        Load(vertex ?? VertexSource, fragment.TrimStart().StartsWith("#version") ? fragment : "#version 410 core\n" + fragment);
    }
}

/// <summary>
/// Post-processing for the 3D path: render the scene to an HDR buffer, then bloom, tonemap and
/// grade it on the way to the screen.
///
/// <para>Reached through <c>World.Environment.PostFx</c>, alongside <c>Shadows</c> and
/// <c>Fog</c>:</para>
/// <code>
/// w.Environment.PostFx.Enabled = true;
/// w.Environment.PostFx.Exposure = 1.2f;
/// w.Environment.PostFx.Bloom.Threshold = 1.1f;
/// w.Environment.PostFx.Vignette = 0.3f;
/// </code>
///
/// <para><b>This is distinct from the 2D <see cref="Bloom"/> class</b>, which stays as it is.
/// That one takes emissive content the game draws explicitly; this one finds bright pixels in the
/// rendered scene by luminance. Neither can do the other's job, and merging them would give both a
/// worse API.</para>
/// </summary>
public sealed class PostFxSettings
{
    /// <summary>Master switch. Off means the scene renders straight to the window exactly as it did
    /// before this existed — no HDR buffer allocated, no extra passes, no cost.</summary>
    public bool Enabled;

    /// <summary>Linear multiplier applied before tonemapping. Above 1 brightens, below darkens.
    /// This is the knob to reach for first: it is what makes a scene feel lit rather than
    /// illuminated.</summary>
    [Range(0.05f, 8f)] public float Exposure = 1f;

    public TonemapMode Tonemap = TonemapMode.Aces;

    public BloomSettings Bloom { get; } = new();

    /// <summary>Render the 3D scene as crisp pixel art: low internal resolution, depth outlines,
    /// nearest-neighbour upscale. See <see cref="PixelArtSettings"/>.</summary>
    public PixelArtSettings PixelArt { get; } = new();

    /// <summary>Hand-painted top-down battlemap mode (ink outlines, top-down AO, night light pool).
    /// See <see cref="BattlemapSettings"/>. Ignored while <see cref="PixelArt"/> is enabled.</summary>
    public BattlemapSettings Battlemap { get; } = new();

    // ── grading, applied after the tonemap ──────────────────────────────────
    /// <summary>1 is neutral. Pivots around mid-grey, so raising it darkens shadows and brightens
    /// highlights rather than just scaling everything.</summary>
    [Range(0f, 3f)] public float Contrast = 1f;

    /// <summary>1 is neutral, 0 is greyscale, above 1 pushes colour. Useful in small doses; a
    /// desaturated scene reads as cold or bleak without touching a single light.</summary>
    [Range(0f, 3f)] public float Saturation = 1f;

    /// <summary>Per-channel multiplier. Warm firelight is roughly (1.05, 1.0, 0.92); a cold night
    /// is the inverse.</summary>
    public Vector3 Tint = Vector3.One;

    /// <summary>Corner darkening, 0..1. Subtle values (0.2-0.4) pull the eye to the centre; it is
    /// the cheapest way to make a frame feel composed rather than merely rendered.</summary>
    [Range(0f, 1f)] public float Vignette;

    /// <summary>Output gamma. 2.2 is the standard sRGB-ish encode. Change only if the whole image
    /// looks washed out or crushed.</summary>
    [Range(1f, 3f)] public float Gamma = 2.2f;

    /// <summary>Encode the output with the exact piecewise sRGB transfer function instead of
    /// <see cref="Gamma"/> (three.js OutputPass / <c>SRGBColorSpace</c> parity). The two agree in
    /// mid-tones but a 2.2 power curve lifts very dark values by several /255, which shows in night
    /// scenes. Off by default to keep existing looks.</summary>
    public bool SrgbOutput;

    /// <summary>
    /// three.js <c>WebGLRenderer</c> WITHOUT a composer (<c>renderer.toneMapping</c> + <c>outputColorSpace</c>): with
    /// <see cref="Enabled"/> and this on, there is no HDR target and no resolve pass — every material applies
    /// <see cref="Exposure"/>, <see cref="Tonemap"/> and the output encoding (<see cref="SrgbOutput"/>, else
    /// <see cref="Gamma"/>) in its own shader, and the clear colour is encoded too. Translucent surfaces then blend in
    /// display space exactly like three.js drawing to its canvas (the post stack blends them in linear light).
    /// Bloom, grading, vignette, pixel art and battlemap are skipped; particles and billboards are not tonemapped.
    /// Default false.
    /// </summary>
    public bool InShader;

    /// <summary>Custom full-screen passes (three.js <c>ShaderPass</c>), run in list order within their
    /// <see cref="PostPass.Stage"/>. Empty by default (no extra targets, no cost).</summary>
    public List<PostPass> Passes { get; } = new();

    /// <summary>Append a custom pass (<c>Passes.Add</c>) and return it. TypeScript scripts see engine lists as copies,
    /// so they add and remove passes through these two methods.</summary>
    public PostPass AddPass(PostPass pass)
    {
        Passes.Add(pass);
        return pass;
    }

    /// <summary>Remove a custom pass added with <see cref="AddPass"/> (<c>Passes.Remove</c>).</summary>
    public bool RemovePass(PostPass pass) => Passes.Remove(pass);

    // ── game-feel effects (all default off) ─────────────────────────────────
    /// <summary>Animated film grain amount (0..0.1). 0.02–0.04 gives a gritty, filmic frame.</summary>
    [Range(0f, 0.2f)] public float Grain;

    /// <summary>Radial chromatic aberration in UV units at the frame edge (0..0.02). Spikes nicely on
    /// damage.</summary>
    [Range(0f, 0.05f)] public float ChromaticAberration;

    /// <summary>Colour of the vignette (black by default; deep red for low health).</summary>
    public Vector3 VignetteColor = Vector3.Zero;

    /// <summary>Full-screen colour wash toward <see cref="FlashColor"/> weighted to the edges by
    /// <see cref="FlashEdge"/> (0 = uniform, 1 = edges only) — damage flashes, heals, poison.
    /// Animate <see cref="FlashAmount"/> back to 0 yourself.</summary>
    [Range(0f, 1f)] public float FlashAmount;
    public Vector3 FlashColor = new(0.6f, 0f, 0f);
    [Range(0f, 1f)] public float FlashEdge = 0.7f;

    /// <summary>Fade to <see cref="FadeColor"/> (0 = none, 1 = solid) — scene transitions, death.</summary>
    [Range(0f, 1f)] public float Fade;
    public Vector3 FadeColor = Vector3.Zero;
}

/// <summary>Luminance-driven bloom over the rendered scene.</summary>
/// <summary>Bloom algorithm.</summary>
public enum BloomMode
{
    /// <summary>Soft-knee threshold subtract + a separable blur chain at one resolution. Tight halo.</summary>
    Classic,
    /// <summary>three.js <c>UnrealBloomPass</c>, exactly: full colour above the threshold, blurred over a
    /// 5-level mip pyramid (Gaussian kernels 3..11) and recombined with <see cref="BloomSettings.Radius"/>.
    /// Wide, soft halos — use it when matching a three.js look. <see cref="BloomSettings.Intensity"/> is
    /// three's <c>strength</c>; <see cref="BloomSettings.Knee"/>, Iterations and Downsample are ignored.</summary>
    Unreal,
}

public sealed class BloomSettings
{
    public bool Enabled = true;

    /// <summary>Which bloom to run (see <see cref="BloomMode"/>).</summary>
    public BloomMode Mode = BloomMode.Classic;

    /// <summary>Unreal mode only: three's <c>radius</c> (0 = tight, favours the fine mips; 1 = wide).</summary>
    [Range(0f, 1f)] public float Radius = 0.4f;

    /// <summary>Luminance above which a pixel starts to glow. Meaningful only because the scene is
    /// rendered in HDR: with an 8-bit buffer nothing can exceed 1, so no threshold above 1 would
    /// ever be crossed and bloom could only ever smear things that were already visible.</summary>
    [Range(0f, 10f)] public float Threshold = 1.0f;

    /// <summary>Width of the soft ramp below <see cref="Threshold"/>. A hard cut makes bloom pop on
    /// and off as a highlight drifts across the threshold; the knee is what stops that flickering.
    /// </summary>
    [Range(0f, 2f)] public float Knee = 0.5f;

    /// <summary>How much of the blurred result is added back. 0 is off.</summary>
    [Range(0f, 5f)] public float Intensity = 0.6f;

    /// <summary>Blur ping-pong pairs. Each one roughly doubles the halo width. 1-4 is sane; beyond
    /// that use a bigger <see cref="Downsample"/> instead, which is far cheaper per unit of blur.
    /// </summary>
    [Range(1, 6)] public int Iterations = 3;

    /// <summary>Resolution divisor for the blur chain. 2 is a crisp halo, 4 is soft and a quarter
    /// of the cost.</summary>
    [Range(1, 8)] public int Downsample = 2;
}

/// <summary>
/// Pixel-art presentation of the 3D scene ("2D pixel art built on 3D scenes"): the scene renders into
/// a low-resolution HDR target (~<see cref="ArtHeight"/> art pixels tall), every depth discontinuity
/// gets a 1-px outline in a darker shade of the object's own colour (plus subtle highlights on convex
/// creases, normals reconstructed from depth), bloom runs at art resolution, and the result is upscaled
/// to the window with nearest-neighbour sampling. Pair with an orthographic camera snapped to the
/// art-pixel grid (<see cref="FrameCamera"/>) so the picture never shimmers while scrolling, and with
/// <see cref="WorldEnvironment.ToonBands"/> for cel-shaded light. UI/HUD stays full resolution.
/// </summary>
public sealed class PixelArtSettings
{
    public bool Enabled;
    /// <summary>Target art-pixel rows; the pixel size is round(framebufferHeight / ArtHeight), min 2.</summary>
    [Range(90, 1080)] public int ArtHeight = 360;
    /// <summary>Fixed screen pixels per art pixel (0 = derive from <see cref="ArtHeight"/>).</summary>
    [Range(0, 12)] public int PixelSize;
    /// <summary>Outline strength (0 = off, 1 = full).</summary>
    [Range(0f, 1f)] public float Outline = 1f;
    /// <summary>Colour multiplier for outlined pixels (a darker shade of the object's own colour).</summary>
    public Vector3 OutlineShade = new(0.32f, 0.28f, 0.30f);
    /// <summary>View-space depth jump (metres) where the outline starts / is full.</summary>
    public float OutlineDepthMin = 0.18f, OutlineDepthMax = 0.45f;
    /// <summary>Convex-crease highlight strength (0 = off).</summary>
    [Range(0f, 1f)] public float Highlight = 0.18f;
    /// <summary>View-space direction toward the key light (for crease highlights); set from the sun.</summary>
    public Vector3 LightDirView = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
    /// <summary>Sub-art-pixel remainder of the camera snap (art px, +x right / +y up). Written by
    /// <see cref="FrameCamera"/>; the resolve shifts the image by it so scrolling stays smooth.</summary>
    public Vector2 SubPixel;
    /// <summary>Art-space grade applied BEFORE the tonemap, exactly like a three.js pixel pass's output shader:
    /// saturation around Rec.601 luma, then <c>col *= 1 - PreVignette·|uv-0.5|²·1.6</c>. 1 / 0 = off. (The
    /// post stack's own <see cref="PostFxSettings.Saturation"/>/<see cref="PostFxSettings.Vignette"/> grade after it.)</summary>
    [Range(0f, 2f)] public float PreSaturation = 1f;
    [Range(0f, 1f)] public float PreVignette;

    /// <summary>Pixel size and art-target size (including a 1-px margin on each side) for a framebuffer.</summary>
    public (int pixelSize, int artW, int artH) Layout(int fbW, int fbH)
    {
        // JS Math.round (half up), like the three.js pixel pass these settings mirror: MathF.Round's banker's rounding
        // made 900 / 360 = 2.5 → 2 instead of 3, i.e. 2.25× the art pixels to shade (NovaRoma at 1600×900)
        int ps = PixelSize > 0 ? PixelSize : Math.Max(2, (int)MathF.Floor(fbH / (float)Math.Max(1, ArtHeight) + 0.5f));
        return (ps, (int)MathF.Ceiling(fbW / (float)ps) + 2, (int)MathF.Ceiling(fbH / (float)ps) + 2);
    }

    /// <summary>
    /// Frame an oblique orthographic pixel-art camera on <paramref name="focus"/>: north-up (looking
    /// toward −Z), pitched <paramref name="pitch"/> radians down, <paramref name="metersPerPixel"/>
    /// world metres per art pixel. The vertical extent is scaled by sin(pitch), so 1 m of ground AND
    /// 1 m of south-facing wall both span 1/metersPerPixel art pixels (square ground tiles, full-height
    /// facades — the classic top-down pixel-art projection). The camera is snapped to the art-pixel
    /// grid and the remainder is written to <see cref="SubPixel"/>.
    /// </summary>
    public void FrameCamera(Camera cam, Vector3 focus, float metersPerPixel, float pitch, int fbW, int fbH, float distance = 120f)
    {
        var (_, artW, artH) = Layout(fbW, fbH);
        float s = MathF.Sin(pitch), c = MathF.Cos(pitch);
        var up = new Vector3(0, c, -s);            // camera up
        var back = new Vector3(0, s, c);           // from target toward the camera
        float vpp = metersPerPixel * s;            // vertical world metres per art pixel
        float x = focus.X, y = focus.Y * up.Y + focus.Z * up.Z;
        float sx = MathF.Round(x / metersPerPixel) * metersPerPixel, sy = MathF.Round(y / vpp) * vpp;
        SubPixel = new Vector2((x - sx) / metersPerPixel, (y - sy) / vpp);
        var t = focus;
        t.X -= x - sx;
        t -= up * (y - sy);
        cam.Target = t;
        cam.Position = t + back * distance;
        cam.Up = Vector3.UnitY;
        cam.OrthoView(artW * metersPerPixel / 2f, artH * vpp / 2f, 1f, distance + 260f);
    }

    /// <summary>World point → window pixel (top-left origin, framebuffer pixels) consistent with the
    /// sub-pixel resolve. Use for labels / damage numbers anchored to the pixel-art view.</summary>
    public Vector2 WorldToScreen(Camera cam, Vector3 world, int fbW, int fbH)
    {
        var (ps, artW, artH) = Layout(fbW, fbH);
        var clip = Vector4.Transform(new Vector4(world, 1f), cam.ViewMatrix * cam.ProjectionMatrix(fbW, fbH));
        float ax = (clip.X / clip.W * 0.5f + 0.5f) * artW, ay = (clip.Y / clip.W * 0.5f + 0.5f) * artH;
        return new Vector2((ax - 1f - SubPixel.X) * ps, fbH - (ay - 1f - SubPixel.Y) * ps);
    }

    /// <summary>Window pixel (framebuffer pixels, top-left origin) → world ray along the view direction.</summary>
    public Ray ScreenRay(Camera cam, float px, float py, int fbW, int fbH)
    {
        var (ps, artW, artH) = Layout(fbW, fbH);
        float ax = px / ps + 1f + SubPixel.X, ay = (fbH - py) / ps + 1f + SubPixel.Y;
        float nx = ax / artW * 2f - 1f, ny = ay / artH * 2f - 1f;
        Matrix4x4.Invert(cam.ViewMatrix * cam.ProjectionMatrix(fbW, fbH), out var inv);
        var a = Vector4.Transform(new Vector4(nx, ny, -1f, 1f), inv);
        var b = Vector4.Transform(new Vector4(nx, ny, 1f, 1f), inv);
        var pa = new Vector3(a.X, a.Y, a.Z) / a.W;
        var pb = new Vector3(b.X, b.Y, b.Z) / b.W;
        return new Ray(pa, Vector3.Normalize(pb - pa));
    }
}
