// [rr-atmos] A light/grade preset blended into Lit2DEnv's day cycle: a season's or a weather's look (cold winter
// light, golden autumn, dust haze, a storm's gloom, a lightning flash) on the one grading pass, never a second one.
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>
/// [rr-atmos] A look preset for <see cref="Lit2DEnv.Look"/>: every field is an OFFSET from "no change", so
/// <c>default</c> is neutral and presets add up (<see cref="Add"/>). <see cref="Lit2DEnv.DayCycle(float, in Weather2D,
/// float)"/> applies it after the default day: colours scale by (1 + offset), the lift and haze add, the haze colour
/// blends in by <see cref="HazeMix"/>. A game composes its presets (season × weather × time) once a frame and sets
/// the result; Lit2D keeps one grade pass and the same constants.
/// </summary>
public struct EnvLook2D
{
    /// <summary>Sun colour scale − 1 per channel (−0.2 = 20 % dimmer; (−0.1, 0, 0.12) = colder sun).</summary>
    public Vector3 Sun;

    /// <summary>Ambient (sky) light scale − 1 per channel.</summary>
    public Vector3 Ambient;

    /// <summary>Grade tint scale − 1 per channel (after the filmic curve and gamma: a colour cast).</summary>
    public Vector3 Tint;

    /// <summary>Grade exposure scale − 1.</summary>
    public float Exposure;

    /// <summary>Grade contrast scale − 1.</summary>
    public float Contrast;

    /// <summary>Grade saturation scale − 1 (−0.2 = a washed-out winter).</summary>
    public float Saturation;

    /// <summary>Added to the grade's lift (fills the darks by luminance).</summary>
    public Vector3 Lift;

    /// <summary>Added to the fog amount (a heat haze, a dust veil, a winter murk).</summary>
    public float Haze;

    /// <summary>The colour the fog takes (linear), mixed in by <see cref="HazeMix"/>.</summary>
    public Vector3 HazeColor;

    /// <summary>0..1: how much of <see cref="HazeColor"/> replaces the day's fog colour.</summary>
    public float HazeMix;

    /// <summary>Sun-shadow length scale − 1 (a low winter sun: +0.3).</summary>
    public float ShadowLength;

    /// <summary>Sun-shadow strength scale − 1.</summary>
    public float ShadowStrength;

    /// <summary>Weather-veil strength scale − 1 (<see cref="Lit2DEnv.VeilScale"/>: −0.3 = a blizzard's or dust storm's
    /// screen haze 30 % thinner).</summary>
    public float Veil;

    /// <summary>Added to <see cref="Lit2DEnv.VeilEdge"/> (clamped 0..1): the veil thinner in the middle of the screen
    /// than at the edges.</summary>
    public float VeilEdge;

    /// <summary>Moonlight scale − 1 per channel (<see cref="Lit2DEnv.MoonTint"/>: (0, 0, −0.2) = a less blue moon).
    /// </summary>
    public Vector3 Moon;

    /// <summary>Point-light scale − 1 per channel (<see cref="Lit2DEnv.LampTint"/>: (0.4, 0.2, 0) = warmer, stronger
    /// lamps).</summary>
    public Vector3 Lamps;

    /// <summary>The neutral look (no change).</summary>
    public static EnvLook2D Neutral => default;

    /// <summary>True when the look changes nothing (the day cycle skips it).</summary>
    public readonly bool IsNeutral =>
        Sun == Vector3.Zero && Ambient == Vector3.Zero && Tint == Vector3.Zero && Exposure == 0 && Contrast == 0
        && Saturation == 0 && Lift == Vector3.Zero && Haze == 0 && HazeMix == 0 && ShadowLength == 0
        && ShadowStrength == 0 && Veil == 0 && VeilEdge == 0 && Moon == Vector3.Zero && Lamps == Vector3.Zero;

    /// <summary><paramref name="a"/> plus <paramref name="weight"/> × <paramref name="b"/> (offsets add; the haze
    /// colours blend by their mix weights).</summary>
    public static EnvLook2D Add(in EnvLook2D a, in EnvLook2D b, float weight = 1)
    {
        float mixB = b.HazeMix * weight;
        float mix = a.HazeMix + mixB;
        var haze = mix > 1e-5f ? (a.HazeColor * a.HazeMix + b.HazeColor * mixB) / mix : a.HazeColor;
        return new EnvLook2D
        {
            Sun = a.Sun + b.Sun * weight,
            Ambient = a.Ambient + b.Ambient * weight,
            Tint = a.Tint + b.Tint * weight,
            Exposure = a.Exposure + b.Exposure * weight,
            Contrast = a.Contrast + b.Contrast * weight,
            Saturation = a.Saturation + b.Saturation * weight,
            Lift = a.Lift + b.Lift * weight,
            Haze = a.Haze + b.Haze * weight,
            HazeColor = haze,
            HazeMix = Math.Clamp(mix, 0f, 1f),
            ShadowLength = a.ShadowLength + b.ShadowLength * weight,
            ShadowStrength = a.ShadowStrength + b.ShadowStrength * weight,
            Veil = a.Veil + b.Veil * weight,
            VeilEdge = a.VeilEdge + b.VeilEdge * weight,
            Moon = a.Moon + b.Moon * weight,
            Lamps = a.Lamps + b.Lamps * weight,
        };
    }

    /// <summary>Applies the look to an environment the day cycle just filled.</summary>
    internal readonly void ApplyTo(Lit2DEnv env)
    {
        env.SunColor *= Vector3.One + Sun;
        env.Ambient *= Vector3.One + Ambient;
        env.Tint *= Vector3.One + Tint;
        env.Grade = new Vector4(env.Grade.X * (1f + Exposure), env.Grade.Y * (1f + Contrast),
            env.Grade.Z * (1f + Saturation), env.Grade.W);
        env.Lift += Lift;
        env.Fog = Math.Clamp(env.Fog + Haze, 0f, 1.2f);
        float mix = Math.Clamp(HazeMix, 0f, 1f);
        env.FogColor = Vector3.Lerp(env.FogColor, HazeColor, mix);
        env.ShadowLen = Math.Clamp(env.ShadowLen * (1f + ShadowLength), 0.4f, 4f);
        env.SunShadow = Math.Clamp(env.SunShadow * (1f + ShadowStrength), 0f, 1f);
        env.VeilScale = MathF.Max(0f, env.VeilScale * (1f + Veil));
        env.VeilEdge = Math.Clamp(env.VeilEdge + VeilEdge, 0f, 1f);
        env.MoonTint = Vector3.Max(Vector3.Zero, env.MoonTint * (Vector3.One + Moon));
        env.LampTint = Vector3.Max(Vector3.Zero, env.LampTint * (Vector3.One + Lamps));
    }
}
