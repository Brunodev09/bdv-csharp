// [wyrdmark-ocean] Under the surface: absorption + scattering along every view ray, caustics on what lies under water, a
// waterline across the lens when the camera is half in — one Color stage fused into the post chain (no extra pass).
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] The ocean's under-water look as a post effect (<see cref="EffectStage.Color"/>, reads the world's depth):
/// fused with the grade / tonemap pass, so it costs a few ALU per pixel and no pass of its own. Off (weight 0, skipped inside
/// the pass) while the camera is above the water. <see cref="OceanComponent"/> creates it and puts it first in the post
/// chain (<see cref="OceanComponent.AutoUnderwaterEffect"/>).
/// </summary>
internal static class OceanUnderwater
{
    public const string Glsl = @"
uniform vec4 $fog;      // in-scattered colour rgb, scattering per metre
uniform vec4 $sigma;    // absorption per metre rgb, on
uniform vec4 $cam;      // camera xyz, its depth under the surface
uniform vec4 $right;    // camera right × tan(half fov x)
uniform vec4 $up;       // camera up × tan(half fov y)
uniform vec4 $fwd;      // camera forward, near plane
uniform vec4 $sun;      // direction to the sun xyz, caustics × sun
uniform vec4 $scr;      // caustic scrolls
uniform vec4 $wave;     // surface plane at the camera: height, ∂h/∂x, ∂h/∂z, time
uniform sampler2DArray $art;
vec3 $apply(vec3 c, vec2 uv) {
    if ($sigma.w < 0.5) return c;
    vec2 ndc = uv * 2.0 - 1.0;
    vec3 dir = normalize($fwd.xyz + $right.xyz * ndc.x + $up.xyz * ndc.y);
    float cosF = max(dot(dir, $fwd.xyz), 1e-3);
    // the waterline across the lens: where the near plane is above the surface the view is dry
    vec3 nearP = $cam.xyz + dir * ($fwd.w / cosF);
    float surfY = $wave.x + $wave.y * (nearP.x - $cam.x) + $wave.z * (nearP.z - $cam.z);
    float wet = smoothstep(0.004, -0.004, nearP.y - surfY);
    if (wet <= 0.0) return c;
    float d = bdvDepth(uv);
    bool sky = d >= 0.99999;
    float len = sky ? 4000.0 : bdvViewDistance(d) / cosF;
    vec3 P = $cam.xyz + dir * len;
    float below = $wave.x - P.y;
    vec3 col = c;
    // caustics on geometry under the surface
    if (!sky && below > 0.05 && $sun.w > 0.0) {
        vec2 cp = P.xz;
        float c1 = texture($art, vec3(cp / 6.0 + $scr.xy, 1.0)).r;
        float c2 = texture($art, vec3(mat2(0.6, 0.8, -0.8, 0.6) * cp / 7.3 + $scr.zw, 1.0)).r;
        col *= 1.0 + min(c1, c2) * 2.4 * exp(-below * 0.12) * $sun.w * smoothstep(0.0, 0.4, below);
    }
    vec3 T = exp(-$sigma.rgb * len);
    float f = 1.0 - exp(-$fog.w * len);
    float fwdScatter = 1.0 + 1.5 * pow(max(dot(dir, $sun.xyz), 0.0), 6.0);
    vec3 uw = col * T * (1.0 - f) + $fog.rgb * fwdScatter * f;
    return mix(c, uw, wet);
}
";

    public static ShaderEffect Create(Texture art)
    {
        var e = new ShaderEffect("ocean.underwater", EffectStage.Color, Glsl) { UsesDepth = true };
        e.SetTexture("art", art);
        e.Set("sigma", Vector4.Zero);
        return e;
    }

    /// <summary>Per frame: off above water, else the camera basis, the water's optics and the surface plane at the camera.</summary>
    public static void Update(ShaderEffect e, Camera cam, int vw, int vh, OceanWaves waves, OceanLook look, Vector3 toSun, float sunLight, Vector4 scroll, Vector3 fogLight)
    {
        waves.Sample(cam.Position.X, cam.Position.Z, out var s);
        float depth = s.Height - cam.Position.Y;
        // also on just above the surface: the lens dips through the waves
        bool on = depth > -0.6f;
        e.Weight = on ? 1f : 0f;
        e.Set("sigma", new Vector4(look.Absorption * 0.12f, on ? 1 : 0));
        if (!on)
            return;
        var view = cam.ViewMatrix;
        var right = new Vector3(view.M11, view.M21, view.M31);
        var up = new Vector3(view.M12, view.M22, view.M32);
        var fwd = -new Vector3(view.M13, view.M23, view.M33);
        float ty = MathF.Tan(cam.FieldOfView * 0.5f), tx = ty * vw / Math.Max(1f, vh);
        e.Set("right", new Vector4(right * tx, 0)).Set("up", new Vector4(up * ty, 0)).Set("fwd", new Vector4(fwd, cam.Near));
        e.Set("cam", new Vector4(cam.Position, MathF.Max(0, depth)));
        float ny = MathF.Max(s.Normal.Y, 0.2f);
        e.Set("wave", new Vector4(s.Height, -s.Normal.X / ny, -s.Normal.Z / ny, 0));
        // the colour light gives the water: darker deeper down
        float dim = MathF.Exp(-MathF.Max(0, depth) * 0.022f);
        e.Set("fog", new Vector4(look.UnderwaterColor * fogLight * dim, look.UnderwaterDensity));
        e.Set("sun", new Vector4(toSun, sunLight));
        e.Set("scr", scroll);
    }
}
