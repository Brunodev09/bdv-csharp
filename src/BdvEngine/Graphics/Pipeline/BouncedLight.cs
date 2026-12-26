using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [bounce] Bounced light of a frame pipeline (<c>w.Environment.Pipeline.BouncedLight</c>): lit surfaces light the ones
/// around them. A sunlit patch of floor brightens the room, a red wall tints the floor beside it, and a glowing
/// material is a light. Every surface material receives it; nothing has to be baked or marked.
/// <code>
/// var pipeline = w.Environment.Pipeline;
/// pipeline.Enabled = true;
/// pipeline.BouncedLight.Enabled = true;
/// pipeline.BouncedLight.AmbientFromSky = 0.7f;   // the flat ambient light only reaches where the sky is seen
/// </code>
/// It learns the world from what the camera sees: a surface that was never on screen does not bounce light yet, and one
/// that left the screen is remembered for <see cref="Memory"/> seconds. Needs WebGPU (the default renderer); on
/// <c>--gl</c> it does nothing. How it works: docs/native/postfx2.md §9.
/// </summary>
public sealed class BouncedLightSettings
{
    public bool Enabled;
    /// <summary>Strength of the bounced light (1 = as measured).</summary>
    [Range(0f, 4f)] public float Intensity = 1f;
    /// <summary>Width of the area around the camera that bounces light (metres; its height is half of that). Smaller is
    /// finer: a voxel is <c>Range / Resolution</c> wide, and walls thinner than one voxel let some light
    /// through.</summary>
    [Range(4f, 400f)] public float Range = 32f;
    /// <summary>Voxels across the area: 32, 64 or 128 (2, 6 and 40 MB).</summary>
    [Range(32, 128)] public int Resolution = 64;
    /// <summary>Centre of the area; null = the camera. Set it to what the player looks at when the camera is far away
    /// (a map seen from above).</summary>
    public Vector3? Center;
    /// <summary>Seconds a surface that is off screen keeps bouncing the light it was last seen with.</summary>
    [Range(1f, 600f)] public float Memory = 30f;
    /// <summary>Weight of each new measurement: low is calm, high follows moving lights faster. A light that is
    /// switched on or off is followed quickly either way.</summary>
    [Range(0.02f, 1f)] public float Response = 0.06f;
    /// <summary>How much of the environment's ambient light is taken away where the sky is not seen (0 = none: the look
    /// without bounced light plus the bounces; 1 = a closed room is lit by its lights alone).</summary>
    [Range(0f, 1f)] public float AmbientFromSky;
    /// <summary>Rays each light probe sends per measurement, and in how many frames all probes had their
    /// turn.</summary>
    [Range(8, 128)] public int Rays = 32;
    [Range(1, 8)] public int Turns = 4;
    /// <summary>Brightest surface that is believed (a specular glint or a flame would otherwise flicker the
    /// room).</summary>
    [Range(0.5f, 100f)] public float MaxRadiance = 12f;

    /// <summary>Last frame: whether it ran, and the bytes it holds.</summary>
    public bool Running;
    public long Bytes;
}

/// <summary>[bounce] What the surface programs need of the bounced light: the switch, the frame state and the
/// GLSL.</summary>
internal static class BouncedLight
{
    /// <summary>Texture unit of the probes in every surface program (30 is the fog volume, 31 the point
    /// shadows).</summary>
    internal const int TextureUnit = 29;

    private const string Switch = "BDV_BOUNCE";
    private static bool _support;
    private static Texture? _nothing;

    /// <summary>On (1), intensity, offset along the normal (m), share of the ambient the sky decides.</summary>
    internal static Vector4 Look;
    /// <summary>World position of the first probe, 1 / probe spacing.</summary>
    internal static Vector4 Origin;
    /// <summary>Probes along x, y, z.</summary>
    internal static Vector4 Count;

    /// <summary>Surface programs built from now on can receive bounced light.</summary>
    internal static void EnableShaderSupport()
    {
        if (_support)
            return;
        _support = true;
        ShaderGlobals.EngineFeatureChanged(true);
        Off();
    }

    /// <summary>Nothing bounces until the next <see cref="Use"/>.</summary>
    internal static unsafe void Off()
    {
        Look = Vector4.Zero;
        if (!_support || !Gfx.HasGpu)
            return;
        if (_nothing == null)
        {
            float* black = stackalloc float[4];
            _nothing = Texture.Create3D("__bounce_nothing", 1, 1, 1, TextureFormat.RGBA, TexelType.Float, black,
                new TextureOptions { Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp },
                    register: false);
        }
        Bind(_nothing);
    }

    internal static void Use(Texture probes, Vector4 look, Vector4 origin, Vector4 count)
    {
        Look = look;
        Origin = origin;
        Count = count;
        Bind(probes);
    }

    private static void Bind(Texture probes)
    {
        var gl = Gfx.Ctx;
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + TextureUnit);
        gl.BindTexture(TextureTarget.Texture3D, probes.GlHandle);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    internal static string Define(string source) => _support ? EngineDefine.Insert(source, Switch) : source;

    internal static void Apply(Shader shader)
    {
        if (!_support)
            return;
        shader.SetUniform("u_bounce", TextureUnit);
        shader.SetUniform("u_bounceLook", Look);
        shader.SetUniform("u_bounceOrigin", Origin);
        shader.SetUniform("u_bounceCount", Count);
    }

    /// <summary><c>bdvBounced(p, n)</c>: light arriving at a surface from the surfaces around it, divided by π (rgb),
    /// and how much of the ambient light reaches it (a). The probes hold it as a mean and a slope per axis, in four
    /// layers stacked along y; the first layer's alpha is the probe's weight: 1 in the open, next to nothing inside a
    /// wall.</summary>
    internal const string Glsl = @"
#ifdef BDV_BOUNCE
uniform sampler3D u_bounce;
uniform vec4 u_bounceLook;
uniform vec4 u_bounceOrigin;
uniform vec4 u_bounceCount;
vec4 bdvBounced(vec3 p, vec3 n) {
    if (u_bounceLook.x < 0.5) return vec4(0.0, 0.0, 0.0, 1.0);
    vec3 at = (p + n * u_bounceLook.z - u_bounceOrigin.xyz) * u_bounceOrigin.w;
    vec3 edge = min(at, u_bounceCount.xyz - 1.0 - at);
    float fade = clamp(min(edge.x, min(edge.y, edge.z)) / 3.0, 0.0, 1.0);
    if (fade <= 0.0) return vec4(0.0, 0.0, 0.0, 1.0);
    vec3 texel = 1.0 / vec3(u_bounceCount.x, u_bounceCount.y * 4.0, u_bounceCount.z);
    vec3 uv = (at + 0.5) * texel;
    float layer = 0.25;
    vec4 mean = textureLod(u_bounce, uv, 0.0);
    if (mean.a < 0.001) return vec4(0.0, 0.0, 0.0, 1.0);
    vec4 alongX = textureLod(u_bounce, uv + vec3(0.0, layer, 0.0), 0.0);
    vec4 alongY = textureLod(u_bounce, uv + vec3(0.0, layer * 2.0, 0.0), 0.0);
    vec4 alongZ = textureLod(u_bounce, uv + vec3(0.0, layer * 3.0, 0.0), 0.0);
    vec3 light = max(mean.rgb + alongX.rgb * n.x + alongY.rgb * n.y + alongZ.rgb * n.z, vec3(0.0)) / mean.a;
    float sky = clamp(alongX.a / mean.a, 0.0, 1.0);
    return vec4(light * u_bounceLook.y * fade, mix(1.0, sky, u_bounceLook.w * fade));
}
#endif
";
}
