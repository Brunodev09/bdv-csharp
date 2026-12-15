using System.Numerics;
using BdvEngine;

namespace SdfModels;

/// <summary>
/// MALLEUS's "Crouching Shadow" (malleus/src/session/shadowmodel.ts, 2026-11-05) on the native SDF kit: the same
/// primitives, parameters, blends, noise and colours, written with the C# API. The test case for the kit's fidelity
/// (same shapes as the TS build) and speed (the TS build takes seconds in one JS worker).
/// </summary>
public static class ShadowModel
{
    static Vector3 V(double x, double y, double z) => new((float)x, (float)y, (float)z);
    static Vector3 Mix(Vector3 a, Vector3 b, float t) => a + (b - a) * t;

    static readonly Vector3 Skin = V(0.03, 0.03, 0.034), SkinHi = V(0.1, 0.095, 0.092), Bruise = V(0.045, 0.022, 0.032);

    /// <summary>Mottled corpse skin: blotches and a faint bruise-purple in the low places.</summary>
    public static Vector3 SkinColor(Vector3 p, Vector3 _)
    {
        float n = ValueNoise.Sample(p.X * 18, p.Y * 18, p.Z * 18, 11), m = ValueNoise.Sample(p.X * 55, p.Y * 55, p.Z * 55, 23);
        var c = Mix(Skin, SkinHi, MathF.Max(0, n - 0.42f) * 1.5f + m * 0.3f);
        if (n < 0.3f) c = Mix(c, Bruise, (0.3f - n) * 2);
        return c;
    }

    // ── the body ──
    public static Sdf Body()
    {
        var P = new List<Sdf>();
        // the spine, knobbed: hips → hunched shoulders
        P.Add(Sdf.Capsule(V(0, 0.5, -0.05), V(0, 0.78, 0.03), 0.085f, 0.07f));
        P.Add(Sdf.Capsule(V(0, 0.78, 0.03), V(0, 0.97, 0.19), 0.07f, 0.085f));
        for (int i = 0; i < 11; i++)
        {
            double t = i / 10.0, y = 0.52 + t * 0.47, z = -0.11 + t * 0.2 + Math.Sin(t * Math.PI) * 0.05;
            P.Add(Sdf.Sphere(V(0, y, z), 0.022f));
        }
        // the ribcage: a barrel of ribs, each a curve from the spine round to the breastbone
        for (int i = 0; i < 7; i++)
        {
            double y = 0.72 + i * 0.038, zc = 0.06 + i * 0.022, w = 0.09 + Math.Sin((i + 1) / 8.0 * Math.PI) * 0.05;
            foreach (int sx in new[] { -1, 1 })
            {
                P.Add(Sdf.Capsule(V(0, y + 0.01, zc - 0.07), V(sx * w, y, zc - 0.03), 0.011f));
                P.Add(Sdf.Capsule(V(sx * w, y, zc - 0.03), V(sx * w * 0.85, y - 0.02, zc + 0.04), 0.011f));
                P.Add(Sdf.Capsule(V(sx * w * 0.85, y - 0.02, zc + 0.04), V(sx * 0.015, y - 0.035, zc + 0.07), 0.009f));
            }
        }
        P.Add(Sdf.Capsule(V(0, 0.76, 0.12), V(0, 0.97, 0.22), 0.016f));   // breastbone
        // the belly drawn in under the ribs, the pelvis bones standing out
        P.Add(Sdf.Ellipsoid(V(0, 0.64, 0.01), V(0.075, 0.08, 0.06)));
        foreach (int sx in new[] { -1, 1 }) P.Add(Sdf.Ellipsoid(V(sx * 0.085, 0.6, 0.0), V(0.035, 0.05, 0.05), Sdf.Euler(0, 0, sx * 20)));
        // the neck: cords and the windpipe
        P.Add(Sdf.Capsule(V(0, 0.98, 0.2), V(0, 1.07, 0.29), 0.035f));
        P.Add(Sdf.Capsule(V(0.02, 0.97, 0.22), V(0.012, 1.06, 0.31), 0.012f));
        P.Add(Sdf.Capsule(V(-0.02, 0.97, 0.22), V(-0.012, 1.06, 0.31), 0.012f));
        foreach (int sx in new[] { -1, 1 })
        {
            // shoulder blades and collarbones
            P.Add(Sdf.Ellipsoid(V(sx * 0.08, 0.92, 0.1), V(0.06, 0.08, 0.02), Sdf.Euler(30, 0, sx * -15)));
            P.Add(Sdf.Capsule(V(sx * 0.02, 0.98, 0.25), V(sx * 0.15, 0.98, 0.18), 0.014f));
            // long arms reaching down to the ground, elbows out like a spider's; knobbed joints
            var sh = V(sx * 0.15, 0.97, 0.18); var el = V(sx * 0.42, 0.72, 0.42); var wr = V(sx * 0.3, 0.06, 0.58);
            P.Add(Sdf.Sphere(sh, 0.037f)); P.Add(Sdf.Capsule(sh, el, 0.034f, 0.024f)); P.Add(Sdf.Sphere(el, 0.026f));
            P.Add(Sdf.Capsule(el, wr, 0.024f, 0.017f)); P.Add(Sdf.Sphere(wr, 0.0185f));
            // the hand: a knuckled palm and five long jointed fingers ending in claws
            var palm = V(wr.X + sx * 0.01, 0.035, wr.Z + 0.05);
            P.Add(Sdf.Ellipsoid(palm, V(0.035, 0.014, 0.04)));
            for (int f = 0; f < 5; f++)
            {
                double a = (f - 2) * 0.3 * sx, L = f == 0 ? 0.11 : 0.17 + (f == 2 ? 0.03 : 0) - (f == 4 ? 0.04 : 0);
                double sa = Math.Sin(a), ca = Math.Cos(a);
                var k0 = V(palm.X + sa * 0.035, 0.03, palm.Z + ca * 0.035);
                var k1 = V(k0.X + sa * L * 0.42, 0.055, k0.Z + ca * L * 0.42);   // the first knuckle raised
                var k2 = V(k1.X + sa * L * 0.33, 0.03, k1.Z + ca * L * 0.33);
                var tip = V(k2.X + sa * L * 0.25, 0.004, k2.Z + ca * L * 0.25);
                P.Add(Sdf.Capsule(k0, k1, 0.0095f, 0.008f)); P.Add(Sdf.Sphere(k1, 0.0092f)); P.Add(Sdf.Capsule(k1, k2, 0.008f, 0.0065f));
                P.Add(Sdf.Sphere(k2, 0.0072f)); P.Add(Sdf.Capsule(k2, tip, 0.0065f, 0.0015f));
            }
            // crouched legs: knees high and knobbed, long feet with splayed toes
            var hip = V(sx * 0.11, 0.52, -0.04); var kn = V(sx * 0.33, 0.82, 0.24); var an = V(sx * 0.24, 0.07, 0.02);
            P.Add(Sdf.Capsule(hip, kn, 0.052f, 0.034f)); P.Add(Sdf.Sphere(kn, 0.036f)); P.Add(Sdf.Capsule(kn, an, 0.033f, 0.022f)); P.Add(Sdf.Sphere(an, 0.023f));
            for (int t = 0; t < 4; t++)
            {
                double a = (t - 1.5) * 0.25 * sx;
                P.Add(Sdf.Capsule(an, V(an.X + Math.Sin(a) * 0.17, 0.012, an.Z + 0.06 + Math.Cos(a) * 0.15), 0.012f, 0.004f));
            }
        }
        return Sdf.SmoothUnion(0.022f, P).Noisy(0.0035f, 30, seed: 3, octaves: 2);
    }

    // ── the head ──
    public static Sdf Head()
    {
        var cranium = Sdf.SmoothUnion(0.07f, Sdf.Ellipsoid(V(0, 0.135, -0.015), V(0.068, 0.13, 0.1), Sdf.Euler(-18, 0, 0)),
                                             Sdf.Ellipsoid(V(0, 0.175, -0.065), V(0.058, 0.105, 0.085), Sdf.Euler(-30, 0, 0)));   // one long, narrow dome, swept back
        var brow = Sdf.SmoothUnion(0.02f, Sdf.Capsule(V(-0.044, 0.148, 0.08), V(0.044, 0.148, 0.08), 0.014f), Sdf.Ellipsoid(V(0, 0.15, 0.07), V(0.05, 0.02, 0.02)));
        var cheekbones = Sdf.SmoothUnion(0.02f, Sdf.Ellipsoid(V(0.058, 0.088, 0.062), V(0.026, 0.017, 0.03)), Sdf.Ellipsoid(V(-0.058, 0.088, 0.062), V(0.026, 0.017, 0.03)));
        var maxilla = Sdf.Ellipsoid(V(0, 0.035, 0.064), V(0.05, 0.032, 0.042));
        // the jaw, hanging from its hinges far too low, and twisted to one side
        var jaw = Sdf.SmoothUnion(0.025f,
            Sdf.Capsule(V(0.064, 0.05, 0.0), V(0.05, -0.1, 0.05), 0.018f, 0.014f), Sdf.Capsule(V(-0.064, 0.05, 0.0), V(-0.034, -0.125, 0.056), 0.018f, 0.014f),
            Sdf.Ellipsoid(V(0.026, -0.148, 0.074), V(0.04, 0.026, 0.032), Sdf.Euler(10, 18, 14)));
        // strings of cheek skin stretched across the gape
        var strands = Sdf.SmoothUnion(0.006f, Sdf.Capsule(V(0.052, 0.02, 0.048), V(0.046, -0.105, 0.065), 0.006f, 0.004f),
            Sdf.Capsule(V(-0.054, 0.018, 0.046), V(-0.02, -0.12, 0.072), 0.005f, 0.003f),
            Sdf.Capsule(V(0.045, 0.01, 0.055), V(0.03, -0.11, 0.075), 0.0035f, 0.0025f));
        var neckCords = Sdf.SmoothUnion(0.01f, Sdf.Capsule(V(0.022, -0.02, 0.02), V(0.03, -0.1, -0.02), 0.012f, 0.009f),
                                               Sdf.Capsule(V(-0.022, -0.02, 0.02), V(-0.03, -0.1, -0.02), 0.012f, 0.009f));
        var solid = Sdf.SmoothUnion(0.03f, cranium, brow, cheekbones, maxilla, jaw, neckCords);
        var carved = solid.SmoothSubtract(0.012f,
            Sdf.Ellipsoid(V(0.078, 0.12, 0.03), V(0.014, 0.03, 0.028)), Sdf.Ellipsoid(V(-0.078, 0.12, 0.03), V(0.014, 0.03, 0.028)),   // temples sunk
            Sdf.Ellipsoid(V(0.066, 0.04, 0.062), V(0.024, 0.034, 0.028)), Sdf.Ellipsoid(V(-0.066, 0.04, 0.062), V(0.024, 0.034, 0.028)), // cheeks sunk to the bone
            Sdf.Ellipsoid(V(0.034, 0.116, 0.088), V(0.024, 0.019, 0.032), Sdf.Euler(0, 0, -12)), Sdf.Ellipsoid(V(-0.034, 0.116, 0.088), V(0.024, 0.019, 0.032), Sdf.Euler(0, 0, 12)), // the sockets
            Sdf.Ellipsoid(V(0.008, 0.074, 0.1), V(0.006, 0.016, 0.02), Sdf.Euler(0, 0, -14)), Sdf.Ellipsoid(V(-0.008, 0.074, 0.1), V(0.006, 0.016, 0.02), Sdf.Euler(0, 0, 14)), // nasal slits
            Sdf.Ellipsoid(V(0.012, -0.055, 0.075), V(0.038, 0.088, 0.05), Sdf.Euler(0, 0, 8)));                                          // the gape and the throat
        // wrinkled: fine creases over the brow (broken and uneven), a coarser lumpiness everywhere
        var wrinkled = carved.Displace(0.0009f, p =>
        {
            float band = p.Y > 0.13f && p.Y < 0.2f && p.Z > 0.02f ? MathF.Min(1, MathF.Min((p.Y - 0.13f) / 0.02f, (0.2f - p.Y) / 0.02f)) : 0;
            if (band == 0) return 0;
            // the TS adds the crease to the distance: displacement outward is its negative
            return -(0.0009f * band * MathF.Sin(p.Y * 300 + ValueNoise.Sample(p.X * 30, p.Y * 30, p.Z * 30, 5) * 9) * ValueNoise.Sample(p.X * 25, p.Y * 12, p.Z * 25, 9));
        });
        return Sdf.SmoothUnion(0.004f, wrinkled.Noisy(0.0016f, 60, seed: 7, octaves: 2).Noisy(0.004f, 14, seed: 13, octaves: 2), strands);
    }

    static readonly Vector3 Gum = V(0.16, 0.025, 0.028), Throat = V(0.012, 0.004, 0.005);
    public static Vector3 HeadColor(Vector3 p, Vector3 n)
    {
        // inside the gape: black throat, red-black gums along the jaws
        bool inMouth = p.Z > 0.008f && p.Y < 0.035f && p.Y > -0.15f && MathF.Abs(p.X - 0.012f) < 0.044f;
        if (inMouth)
        {
            bool nearGum = p.Y > 0.006f || p.Y < -0.115f;
            return nearGum ? Mix(Gum, Throat, ValueNoise.Sample(p.X * 90, p.Y * 90, p.Z * 90, 3) * 0.5f) : Throat;
        }
        return SkinColor(p, n);
    }

    // ── the teeth: needles along both gums ──
    public static Geometry Teeth()
    {
        var parts = new List<Geometry>();
        long seed = 7;
        double Rnd() => (seed = seed * 16807 % 2147483647) / 2147483647.0;
        void Tooth(Vector3 b, Vector3 dir, double len, double r)
        {
            var g = Geometry.Cone((float)r, (float)len, 6, 1).Translate(0, (float)len / 2, 0);
            var d = Vector3.Normalize(dir);
            g.Rotate(Sdf.FromTo(Vector3.UnitY, d)).Translate(b);
            // yellowed, darker at the root
            g.ColorBy((p, _) =>
            {
                float along = Vector3.Dot(p - b, d) / (float)len;
                var c = Mix(V(0.16, 0.1, 0.05), V(0.62, 0.55, 0.38), MathF.Min(1, along * 1.4f));
                return new Vector4(c, 1);
            });
            parts.Add(g);
        }
        // upper: an arc under the maxilla, pointing down and a little in
        for (int i = 0; i < 15; i++)
        {
            if (Rnd() < 0.15) continue;   // some gone
            double a = -1.25 + (i / 14.0) * 2.5, x = Math.Sin(a) * 0.044, z = 0.06 + Math.Cos(a) * 0.03;
            double len = 0.018 + Rnd() * 0.02 + (Math.Abs(a) > 0.8 ? 0.008 : 0);
            Tooth(V(x, 0.012, z), V(x * -0.4, -1, -0.15), len, 0.0028 + Rnd() * 0.0016);
        }
        // lower: along the hanging, twisted jaw, pointing up
        for (int i = 0; i < 13; i++)
        {
            if (Rnd() < 0.18) continue;
            double t = i / 12.0, a = -1.1 + t * 2.2, x = 0.022 + Math.Sin(a) * 0.036, z = 0.07 + Math.Cos(a) * 0.026;
            double y = -0.122 + Math.Abs(a) * 0.012 + (x > 0.02 ? 0.006 : 0);
            double len = 0.014 + Rnd() * 0.022;
            Tooth(V(x, y, z), V(x * 0.3 - 0.006, 1, 0.12), len, 0.0026 + Rnd() * 0.0016);
        }
        return Geometry.Merge(parts.ToArray());
    }

    public static readonly Vector3 BodyMin = V(-0.72, -0.04, -0.22), BodyMax = V(0.72, 1.18, 0.95);
    public static readonly Vector3 HeadMin = V(-0.12, -0.2, -0.12), HeadMax = V(0.12, 0.31, 0.15);

    public static SdfMeshOptions BodyOptions() => new() { Color = SkinColor, AmbientOcclusion = true, AoDistance = 0.03f, AoStrength = 1.2f };
    public static SdfMeshOptions HeadOptions() => new() { Color = HeadColor, AmbientOcclusion = true, AoDistance = 0.012f, AoStrength = 1.4f };

    /// <summary>The three parts (res: the body's grid in metres; the head is meshed at 0.4 of it), as in shadowParts(res).</summary>
    public static (SdfMeshData Body, SdfMeshData Head, Geometry Teeth) Parts(float res = 0.01f, Action<SdfMeshOptions>? tweak = null)
    {
        var bo = BodyOptions(); var ho = HeadOptions();
        tweak?.Invoke(bo); tweak?.Invoke(ho);
        var body = SdfMesher.Build(Body(), BodyMin, BodyMax, res, bo);
        var head = SdfMesher.Build(Head(), HeadMin, HeadMax, res * 0.4f, ho);
        return (body, head, Teeth());
    }

    /// <summary><see cref="Parts"/> with body and head meshed concurrently, off the calling thread.</summary>
    public static async Task<(SdfMeshData Body, SdfMeshData Head, Geometry Teeth)> PartsAsync(float res = 0.01f)
    {
        var body = SdfMesher.BuildAsync(Body(), BodyMin, BodyMax, res, BodyOptions());
        var head = SdfMesher.BuildAsync(Head(), HeadMin, HeadMax, res * 0.4f, HeadOptions());
        var teeth = Task.Run(Teeth);
        return (await body, await head, await teeth);
    }
}
