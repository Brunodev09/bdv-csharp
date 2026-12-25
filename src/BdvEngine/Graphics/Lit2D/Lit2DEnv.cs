// [rr-lit2d] Lit2D lighting / weather / grading state, and the default day cycle (hour + weather → light).
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>
/// Everything the frame needs about light and weather: ambient + sun colour (linear), the sun's floor direction and
/// shadow
/// length, clouds, fog, wind, ground wetness / snow, night factor (lamps, windows) and the colour grade. Fill it by
/// hand or
/// from <see cref="DayCycle(float, in Weather2D, float)"/> (the RYE &amp; RUIN storybook day: a low sun all day for
/// long
/// readable shadows, warm dusk, a dark blue-grey night).
/// </summary>
public sealed class Lit2DEnv
{
    public float Hour = 10f;
    /// <summary>Animation time, seconds (water, wind, rain rings, clouds).</summary>
    public float Time;
    public Vector3 Ambient = new(0.4f, 0.42f, 0.46f);
    public Vector3 SunColor = new(1f, 0.94f, 0.84f);
    /// <summary>Unit floor vector toward the sun (shadows fall the other way).</summary>
    public Vector2 ToSun = new(0f, -1f);
    /// <summary>Toward the sun in 3D (z up), for hill shading.</summary>
    public Vector3 SunDir3 = new(0f, -0.7f, 0.7f);
    /// <summary>Shadow length per px of caster height.</summary>
    public float ShadowLen = 1.4f;
    /// <summary>How much the sun shadow removes of the sun light (0..1).</summary>
    public float SunShadow = 0.75f;
    /// <summary>0 day … 1 night: lamps, fires, windows.</summary>
    public float Night;
    /// <summary>[rr-lit2d] Light (linear) added where <see cref="Terrain2D.Indoor"/> marks an open interior:
    /// candlelight in cutaway rooms that have no lamp of their own. An input the game sets (DayCycle leaves
    /// it).</summary>
    public Vector3 IndoorLight;
    public float WindowGlow;
    /// <summary>[rr-lit2d] The least light (linear) a moonlit standing sprite (<see cref="Sprite2D.Moonlit"/>) gets
    /// at full night, scaled by <see cref="Night"/>: people, animals and trees keep a readable silhouette and
    /// clothing colour away from every lamp, a step brighter than the ground and roofs (lit by the night ambient
    /// alone). A cool moon, above the night ambient in every channel.</summary>
    public Vector3 Moonlight = new(0.21f, 0.24f, 0.36f);

    /// <summary>[rr-atmos] Per-channel scale of <see cref="Moonlight"/> (a look's colder or warmer, brighter or dimmer
    /// moon). Reset to 1 by <see cref="DayCycle(float, in Weather2D, float)"/>; a <see cref="Look"/> scales it.
    /// </summary>
    public Vector3 MoonTint = Vector3.One;

    /// <summary>[rr-atmos] Per-channel scale of every point light's colour (lamp warmth and level: a night look's
    /// warmer, stronger lamplight). Reset to 1 by the day cycle; a <see cref="Look"/> scales it.</summary>
    public Vector3 LampTint = Vector3.One;
    public float Wind = 0.6f;
    public float Gust = 0.4f;
    public Vector2 WindDir = new(1f, 0f);
    public float CloudCover = 0.35f;
    public Vector2 CloudOffset;
    public float Fog;
    public Vector3 FogColor = new(0.86f, 0.88f, 0.9f);
    public Weather2D Weather;
    /// <summary>Grade: exposure, contrast, saturation, vignette.</summary>
    public Vector4 Grade = new(0.76f, 1.1f, 0.85f, 0.4f);
    public Vector3 Tint = Vector3.One;
    public Vector3 Lift = new(0.012f, 0.014f, 0.016f);

    /// <summary>[rr-atmos] A look preset (a season's or a weather's light and grade) that
    /// <see cref="DayCycle(float, in Weather2D, float)"/> applies after the default day; an input like the weather
    /// (the day cycle never overwrites it). Neutral by default.</summary>
    public EnvLook2D Look;

    /// <summary>[rr-atmos] Strength of the grade's screen-space weather veils (the blizzard's snow haze, the dust
    /// storm's ochre one): 1 = as the weather gives them; lower keeps the town readable in a storm. Reset to 1 by
    /// <see cref="DayCycle(float, in Weather2D, float)"/>; a <see cref="Look"/> scales it.</summary>
    public float VeilScale = 1f;

    /// <summary>[rr-atmos] 0..1: how much thinner the weather veils are in the middle of the screen than at its edges
    /// (0 = even; 0.5 = half as thick in the middle), so a storm closes in round the view while what the player looks
    /// at keeps its contrast. Reset to 0 by the day cycle; a <see cref="Look"/> adds to it.</summary>
    public float VeilEdge;

    // hour → (ambient, sun) keyframes, linear light (sun already × intensity)
    private static readonly (float Hour, Vector3 Ambient, Vector3 Sun)[] Keys =
    {
        // [rr-lit2d] night ambient (0:00, 4:30, 19:30, 24:00) lifted ≈3×, nearly neutral: with the deep-night cool
        // lift below, the ground and roofs away from lamps read as dim cool shapes (≈ #1a2028–#222a36 after the
        // grade) and the town reads at zoom 0.35 (Norland's nights: dark, never black), while lamp-lit floors and
        // cutaway rooms stay warm (a blue ambient turned them grey); 5:30 keeps dawn from dipping below the night
        (0f, new Vector3(0.16f, 0.17f, 0.2f), Vector3.Zero),
        (4.5f, new Vector3(0.165f, 0.175f, 0.21f), Vector3.Zero),
        (5.5f, new Vector3(0.2f, 0.18f, 0.23f), new Vector3(0.28f, 0.15f, 0.13f)),
        (6.5f, new Vector3(0.32f, 0.28f, 0.32f), new Vector3(0.82f, 0.5f, 0.38f)),
        (8f, new Vector3(0.38f, 0.38f, 0.42f), new Vector3(0.92f, 0.78f, 0.6f)),
        (12f, new Vector3(0.4f, 0.42f, 0.46f), new Vector3(1f, 0.94f, 0.84f)),
        (16f, new Vector3(0.39f, 0.39f, 0.42f), new Vector3(0.98f, 0.84f, 0.66f)),
        (17.5f, new Vector3(0.34f, 0.28f, 0.28f), new Vector3(0.98f, 0.6f, 0.32f)),
        (18.5f, new Vector3(0.22f, 0.17f, 0.2f), new Vector3(0.52f, 0.24f, 0.11f)),
        (19.5f, new Vector3(0.18f, 0.18f, 0.22f), Vector3.Zero),
        (24f, new Vector3(0.16f, 0.17f, 0.2f), Vector3.Zero),
    };

    private static float Smooth(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>
    /// [rr-lit2d] The default day for a calendar whose sun rises at <paramref name="dawnHour"/> and sets at
    /// <paramref name="duskHour"/> (long summer days, short winter ones): the clock is mapped so dawn looks like the
    /// default day's 6:00 and dusk like its 19:00, then <see cref="DayCycle(float, in Weather2D, float)"/> runs.
    /// </summary>
    public void DayCycle(float hour, float dawnHour, float duskHour, in Weather2D weather, float time)
    {
        DayCycle(CycleHour(hour, dawnHour, duskHour), weather, time);
        Hour = ((hour % 24f) + 24f) % 24f;
    }

    /// <summary>The default day's hour that looks like <paramref name="hour"/> of a dawn..dusk calendar.</summary>
    public static float CycleHour(float hour, float dawnHour, float duskHour)
    {
        const float defaultDawn = 6f;
        const float defaultDusk = 19f;
        float h = ((hour % 24f) + 24f) % 24f;
        float dawn = Math.Clamp(dawnHour, 1f, 11f);
        float dusk = Math.Clamp(duskHour, dawn + 2f, 23f);
        if (h >= dawn && h <= dusk)
            return defaultDawn + (h - dawn) / (dusk - dawn) * (defaultDusk - defaultDawn);
        // night: dusk → next dawn onto 19:00 → 30:00 (6:00 the next day)
        float night = h > dusk ? h - dusk : h + 24f - dusk;
        float length = dawn + 24f - dusk;
        return (defaultDusk + night / length * (defaultDawn + 24f - defaultDusk)) % 24f;
    }

    /// <summary>
    /// The default day: sets every field from the hour (0..24), the weather and the animation time. Same formulas as
    /// the
    /// browser reference (ref/lit2d/env.js), so one hour + weather gives the same picture on both.
    /// </summary>
    public void DayCycle(float hour, in Weather2D weather, float time)
    {
        float h = ((hour % 24f) + 24f) % 24f;
        Hour = h;
        Time = time;
        Weather = weather;
        Vector3 amb = Keys[0].Ambient;
        Vector3 sun = Keys[0].Sun;
        for (int i = 0; i + 1 < Keys.Length; i++)
        {
            if (h >= Keys[i].Hour && h <= Keys[i + 1].Hour)
            {
                float t = Smooth(0f, 1f, (h - Keys[i].Hour) / (Keys[i + 1].Hour - Keys[i].Hour));
                amb = Vector3.Lerp(Keys[i].Ambient, Keys[i + 1].Ambient, t);
                sun = Vector3.Lerp(Keys[i].Sun, Keys[i + 1].Sun, t);
                break;
            }
        }
        float dayT = (h - 6f) / 12f;
        float theta = Math.Clamp(dayT, -0.1f, 1.1f) * MathF.PI;
        // the sun arcs east → west through the BACK of the view, so shadows fall toward the viewer, below their casters
        float tx = MathF.Cos(theta);
        float ty = -(0.42f + 0.48f * MathF.Sin(theta));
        float tl = MathF.Sqrt(tx * tx + ty * ty);
        tx /= tl;
        ty /= tl;
        // a lowish sun all day: long shadows (≈1.4 heights at noon, ≈2.6 at 8:00)
        float elev = MathF.Max(0.06f, 0.12f + MathF.Sin(Math.Clamp(dayT, 0f, 1f) * MathF.PI) * 0.5f);
        ShadowLen = Math.Clamp(1f / MathF.Tan(elev), 0.55f, 3.4f);
        float overcast = Math.Clamp(weather.Rain * 0.75f + weather.Snow * 0.7f + weather.Fog * 0.45f
            + weather.Blizzard * 0.9f + weather.Dust * 0.5f, 0f, 0.92f);
        float sunK = 1f - overcast;
        float ambK = 1f - overcast * 0.12f;
        float coolK = weather.Rain * 0.08f + weather.Snow * 0.06f;
        Ambient = new Vector3(amb.X * ambK * (1f - coolK), amb.Y * ambK, amb.Z * ambK * (1f + coolK));
        SunColor = sun * sunK;
        float sunUp = sun.X + sun.Y > 0.01f ? 1f : 0f;
        Night = Math.Clamp(1f - Smooth(5.2f, 7.2f, h) + Smooth(17.3f, 19.4f, h), 0f, 1f);
        WindowGlow = Night;
        ToSun = new Vector2(tx, ty);
        SunDir3 = new Vector3(tx * MathF.Cos(elev), ty * MathF.Cos(elev), MathF.Sin(elev));
        // 0.75: shadows end up ≈38–40 % darker than sunlit ground in the finished picture (STYLE.md: 35–45 %)
        SunShadow = sunUp * 0.75f * (1f - overcast * 0.85f);
        Wind = 0.6f + weather.Rain * 0.5f + weather.Blizzard * 2.2f + weather.Dust * 1.6f;
        float wx = MathF.Cos(time * 0.03f) * 0.8f + 0.6f;
        float wy = MathF.Sin(time * 0.021f) * 0.3f;
        float wl = MathF.Sqrt(wx * wx + wy * wy);
        WindDir = new Vector2(wx / wl, wy / wl);
        Gust = 0.4f + 0.3f * MathF.Sin(time * 0.17f);
        CloudCover = Math.Clamp(weather.Clouds + overcast * 0.5f, 0f, 0.95f);
        CloudOffset = new Vector2(time * 0.004f * WindDir.X, time * 0.004f * WindDir.Y);
        Fog = Math.Clamp(weather.Fog * 1.1f + weather.Rain * 0.12f + weather.Blizzard * 0.5f + weather.Dust * 0.35f,
            0f, 1.2f);
        FogColor = weather.Dust > 0f ? new Vector3(1.05f, 0.82f, 0.55f) : new Vector3(0.86f, 0.88f, 0.9f);
        // grade: storybook (low saturation, warm), cooler at night and in rain
        float warm = Smooth(16f, 18f, h) * (1f - Smooth(19f, 20f, h)) + (1f - Smooth(6.5f, 8f, h)) * Smooth(5f, 6f, h);
        Tint = new Vector3(
            Lerp(Lerp(1.02f, 0.9f, Night), 1.06f, warm) - coolK * 0.3f,
            Lerp(1f, 0.97f, Night),
            Lerp(Lerp(0.95f, 1.1f, Night), 0.9f, warm) + coolK * 0.4f);
        float sat = Lerp(0.9f, 0.8f, Night) * (1f - weather.Rain * 0.15f - weather.Fog * 0.1f);
        Grade = new Vector4(0.76f, 1.1f, sat * 0.95f, 0.4f);
        // [rr-lit2d] a cool lift in the deep night only (olive grass reflects almost no blue, so the night's cool
        // comes from here); dusk keeps its warm grade
        float deep = Night * (1f - warm);
        Lift = new Vector3(0.012f, Lerp(0.014f, 0.02f, deep), Lerp(0.016f, 0.115f, deep));
        VeilScale = 1f;
        VeilEdge = 0f;
        MoonTint = Vector3.One;
        LampTint = Vector3.One;
        // [rr-atmos] the season's / weather's look, on the same constants (one grade pass)
        if (!Look.IsNeutral)
            Look.ApplyTo(this);
    }
}
