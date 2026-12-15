using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [malleus-faces] Strand hair: a groom (thousands of strands, each a polyline from root to tip) drawn as real strands — every
/// segment a camera-facing ribbon expanded in the vertex shader, never thinner than ~1.2 pixels, its true width carried as
/// coverage in alpha — the way strand renderers (UE Groom's strands, TressFX) draw a close-up head instead of cards.
///
/// <para>Mesh layout (<see cref="BuildMesh"/>, a static mesh with colours): two vertices per strand point, the strand's
/// TANGENT in the normal slot (skinning / the model matrix carries it), uv = (side ±k, t root → tip) where k ≥ 1 is the
/// strand's slot for the hook to interpret (MALLEUS: 1 bends with the chest, 2 with the jaw, 3 a brow / lash hair), colour = (strand id 0..1, occlusion 0..1, radius in 0.1 mm, bend weight). Indices: two triangles per
/// segment.</para>
///
/// <para>GLSL (<see cref="VertexGlsl"/> in a hook's WorldVertex, <see cref="FragmentGlsl"/> helpers): <c>bdvHairExpand</c>
/// widens the ribbon across the strand and the view by max(radius, ½·pixel·<c>minPx</c>) and returns the coverage (radius /
/// half-width) the fragment turns into alpha; <c>bdvHairKK</c> is Kajiya-Kay with two shifted lobes (R toward the root,
/// white; TRT toward the tip, the hair's colour, broader) and the strand diffuse. Drawn as an opaque cut-out core (alpha ≥ ½,
/// alpha-to-coverage under MSAA, casting shadows) and a blended pass for the thin rest (alpha &lt; ½, depth-tested, not
/// written): no shimmer without a temporal resolve.</para>
/// Gate: <c>tools/check_hair_strands.cs</c>.
/// </summary>
public sealed class HairGroom
{
    /// <summary>Points per strand (every strand the same, root first).</summary>
    public readonly int PointsPerStrand;
    public readonly int StrandCount;
    /// <summary>Positions, StrandCount × PointsPerStrand.</summary>
    public readonly Vector3[] P;
    /// <summary>Per point: occlusion 0 (deep in the hair) .. 1 (on its surface).</summary>
    public readonly float[] Occ;
    /// <summary>Per point: bend weight 0..1 (toward the bend matrix: the chest under long hair, the jaw under a beard).</summary>
    public readonly float[] Bend;
    /// <summary>Per strand: id 0..1 (tint, highlight shift), root radius (m), slot ≥ 1 (the hook's: a bend matrix, a palette…).</summary>
    public readonly float[] Id, Radius;
    public readonly byte[] BendSlot;
    public HairGroom(int strands, int pointsPerStrand)
    {
        if (pointsPerStrand < 2)
            throw new ArgumentOutOfRangeException(nameof(pointsPerStrand));
        StrandCount = strands;
        PointsPerStrand = pointsPerStrand;
        P = new Vector3[strands * pointsPerStrand];
        Occ = new float[strands * pointsPerStrand];
        Bend = new float[strands * pointsPerStrand];
        Id = new float[strands];
        Radius = new float[strands];
        BendSlot = new byte[strands];
        Array.Fill(Occ, 1f);
        Array.Fill(BendSlot, (byte)1);
    }
    public int Index(int strand, int point) => strand * PointsPerStrand + point;
}

public static class HairStrands
{
    /// <summary>Vertex floats of the ribbon mesh (pos 3, normal 3, uv 2, rgba 4).</summary>
    public const int Stride = 12;

    /// <summary>The ribbon arrays of a groom (pure data, any thread): vertices (<see cref="Stride"/> floats each) and indices.</summary>
    public static (float[] V, uint[] I) BuildArrays(HairGroom g)
    {
        int S = g.PointsPerStrand, n = g.StrandCount;
        var v = new float[n * S * 2 * Stride];
        var idx = new uint[n * (S - 1) * 6];
        int ii = 0;
        for (int s = 0; s < n; s++)
        {
            float slot = Math.Max((byte)1, g.BendSlot[s]), rad = g.Radius[s] * 1e4f;
            for (int k = 0; k < S; k++)
            {
                int pi = g.Index(s, k);
                var p = g.P[pi];
                var t = k < S - 1 ? g.P[pi + 1] - p : p - g.P[pi - 1];
                if (k > 0 && k < S - 1)
                    t = g.P[pi + 1] - g.P[pi - 1];   // central difference: a smooth tangent along the strand
                float l = t.Length();
                t = l > 1e-9f ? t / l : Vector3.UnitY;
                float tt = k / (float)(S - 1);
                for (int e = 0; e < 2; e++)
                {
                    int o = ((s * S + k) * 2 + e) * Stride;
                    v[o] = p.X;
                    v[o + 1] = p.Y;
                    v[o + 2] = p.Z;
                    v[o + 3] = t.X;
                    v[o + 4] = t.Y;
                    v[o + 5] = t.Z;
                    v[o + 6] = e == 0 ? -slot : slot;
                    v[o + 7] = tt;
                    v[o + 8] = g.Id[s];
                    v[o + 9] = g.Occ[pi];
                    v[o + 10] = rad;
                    v[o + 11] = g.Bend[pi];
                }
                if (k < S - 1)
                {
                    uint b = (uint)((s * S + k) * 2);
                    idx[ii++] = b;
                    idx[ii++] = b + 1;
                    idx[ii++] = b + 2;
                    idx[ii++] = b + 1;
                    idx[ii++] = b + 3;
                    idx[ii++] = b + 2;
                }
            }
        }
        return (v, idx);
    }

    /// <summary>[malleus-faces] Strands that follow sparse morphs (brows lifting, lashes closing with the lid, a moustache with
    /// the lips): <paramref name="perStrand"/> holds one run per STRAND — the face's displacement at its root — and every
    /// ribbon vertex of that strand points at it (the strand moves rigidly with its root; one run per strand, not per vertex).
    /// Set the result as <see cref="SparseMorphs.Attribute"/> (2 floats per vertex) on the mesh of <see cref="BuildArrays"/>.</summary>
    public static float[] StrandRanges(SparseMorphs perStrand, int pointsPerStrand)
    {
        int n = perStrand.VertexCount, per = pointsPerStrand * 2;
        var r = new float[n * per * 2];
        for (int s = 0; s < n; s++)
        {
            float a = perStrand.Ranges[s * 2], b = perStrand.Ranges[s * 2 + 1];
            for (int v = 0; v < per; v++)
            {
                int o = (s * per + v) * 2;
                r[o] = a;
                r[o + 1] = b;
            }
        }
        return r;
    }

    /// <summary>The ribbon mesh (main thread).</summary>
    public static Mesh BuildMesh(HairGroom g)
    {
        var (v, i) = BuildArrays(g);
        return new Mesh(v, i, skinned: false, colors: true);
    }

    /// <summary>CPU mirror of <c>bdvHairExpand</c> (the gate checks the shader's maths against it): the offset of a ribbon
    /// vertex and the coverage, for a strand point at <paramref name="p"/> with tangent <paramref name="t"/>, side ±1, radius
    /// (m), seen from <paramref name="cam"/> with <paramref name="pxAt1m"/> = one pixel's width at 1 m.</summary>
    public static (Vector3 Offset, float Coverage) Expand(Vector3 p, Vector3 t, float side, float radius, Vector3 cam, float pxAt1m, float minPx = 1.2f)
    {
        var vd = cam - p;
        float dist = vd.Length();
        vd /= MathF.Max(dist, 1e-6f);
        var sd = Vector3.Cross(Vector3.Normalize(t), vd);
        float sl = sd.Length();
        sd = sl > 1e-5f ? sd / sl : Vector3.UnitY;
        float half = MathF.Max(radius, pxAt1m * dist * minPx * 0.5f);
        return (sd * (side * half), Math.Clamp(radius / half, 0, 1));
    }

    /// <summary>WorldVertex GLSL: expand the ribbon (reads <c>world worldNormal uv</c>, <c>u_cameraPos</c>); returns coverage.</summary>
    public const string VertexGlsl = @"
// [malleus-faces] strand ribbons (BdvEngine HairStrands)
float bdvHairExpand(inout vec4 world, vec3 tangent, float side, float radius, float pxAt1m, float minPx) {
    vec3 vd = u_cameraPos - world.xyz; float dist = length(vd); vd /= max(dist, 1e-6);
    vec3 sd = cross(normalize(tangent), vd); float sl = length(sd);
    sd = sl > 1e-5 ? sd / sl : vec3(0.0, 1.0, 0.0);
    float halfW = max(radius, pxAt1m * dist * minPx * 0.5);
    world.xyz += sd * (side * halfW);
    return clamp(radius / halfW, 0.0, 1.0);
}
";

    /// <summary>Fragment GLSL helpers: Kajiya-Kay with two shifted lobes and the strand diffuse.</summary>
    public const string FragmentGlsl = @"
// [malleus-faces] strand shading (BdvEngine HairStrands): T the strand tangent, N the normal across it facing the eye
float bdvHairLobe(vec3 T, vec3 N, vec3 H, float shift, float expo) {
    vec3 Ts = normalize(T + N * shift); float th = dot(Ts, H);
    return pow(sqrt(max(0.0, 1.0 - th * th)), expo);
}
// diffuse along the strand (sin of strand to light), R lobe (white, toward the root), TRT lobe (tinted, toward the tip)
vec3 bdvHairKK(vec3 T, vec3 N, vec3 L, vec3 V, vec3 color, float shiftNoise, float specR, float specTRT) {
    vec3 H = normalize(L + V);
    float tl = dot(T, L); float diff = mix(0.25, 1.0, sqrt(max(0.0, 1.0 - tl * tl))) * 0.75;
    float r = bdvHairLobe(T, N, H, -0.08 + shiftNoise, 120.0) * specR;
    float trt = bdvHairLobe(T, N, H, 0.14 + shiftNoise, 28.0) * specTRT;
    return color * diff * (1.0 / 3.14159265) + vec3(r) + color * trt;
}
";
}
