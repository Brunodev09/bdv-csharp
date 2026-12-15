// [wyrdmark-ocean] The hull-shape buoyancy model (BuoyancyDesc.HullShape): strip theory over the hull's cross-sections.
//
// Per section (station), each physics step:
//   * the water line across it — the surface heights at its port and starboard waterline ends (one SampleMany for every
//     buoyant body), linear between them — clips the section's outer outline: the submerged area, its centroid, the
//     waterline beam;
//   * lift = ρ·V·(g + a_w) at the centroid (Froude–Krylov: the pressure under a wave grows with depth as ρ(g + a_w), a_w =
//     the water's vertical acceleration — lighter under crests, heavier in troughs), so the real hull's shape gives the
//     righting moments (a beamy karve is stiff in roll, its ends lift it in pitch) and the lift grows with the immersion
//     instead of saturating at probe points;
//   * added mass (2D free-surface value Ca·ρπb²/2 per metre) and radiation damping (a damping ratio on each section's
//     hydrostatic spring), integrated IMPLICITLY per degree of freedom (heave, pitch, roll): the body answers the water
//     with its mass + the water it has to push away, and follows the water's acceleration (Morison) — a light, beamy hull
//     no longer rings like a stiff spring and is no longer flung off crests (the probe model's failure in storms);
//   * horizontal drag and the keel's lateral drag relative to the moving water, on the displaced water's mass.
// Out of the water a section gives nothing; the whole hull out of the water is ballistic like any body.
using System.Numerics;

namespace BdvEngine.Physics3D;

/// <summary>[wyrdmark-ocean] A hull's cross-sections in its body frame (bow along +Z, beam along X, up Y): per station its
/// centre Z, length, and the outer outline as starboard half-breadths <see cref="X"/> at heights <see cref="Y"/> from the keel
/// to the gunwale (port mirrored). Built by <see cref="OpenHull.FromMesh"/> from the hull mesh; any hull can supply its own.</summary>
public sealed class HullSections
{
    /// <summary>Stations and outline points per side.</summary>
    public int Count, Heights;
    /// <summary>Per station: centre along the length, length, half-breadth at the design waterline (where the water is sampled).</summary>
    public float[] Z = Array.Empty<float>(), Dz = Array.Empty<float>(), WaterlineHalf = Array.Empty<float>();
    /// <summary>[station · Heights + j]: height and outer half-breadth (j = 0 the keel … Heights − 1 the gunwale).</summary>
    public float[] Y = Array.Empty<float>(), X = Array.Empty<float>();
    /// <summary>Height (body frame) of the water samples: the design waterline.</summary>
    public float SampleY;
    /// <summary>A multiplier on the measured volumes so the hull floats at its design draft with its design mass (the mesh's outer
    /// surface is planks + ribs + trim; 1 = as measured).</summary>
    public float VolumeScale = 1;
    /// <summary>Displaced volume (m³, scaled) at the design waterline, level.</summary>
    public float DesignVolume;
    /// <summary>Length of the hull the stations cover (m).</summary>
    public float Length;

    /// <summary>Submerged area and centroid of station <paramref name="i"/> under the level line y = <paramref name="level"/>
    /// (body frame; unscaled).</summary>
    public float AreaBelow(int i, float level, out float cy)
    {
        float a = 0, m = 0;
        int b = i * Heights;
        for (int j = 0; j + 1 < Heights; j++)
        {
            float y0 = Y[b + j], y1 = Y[b + j + 1];
            if (y0 >= level)
                break;
            float x0 = X[b + j], x1 = X[b + j + 1];
            if (y1 > level)
            {
                float t = (level - y0) / MathF.Max(1e-6f, y1 - y0);
                x1 = x0 + (x1 - x0) * t;
                y1 = level;
            }
            float da = (x0 + x1) * (y1 - y0);   // both sides: 2 · trapezoid
            a += da;
            m += da * (y0 + y1) * 0.5f;
        }
        cy = a > 0 ? m / a : level;
        return a;
    }
}

public sealed partial class PhysicsWorld3D
{
    private void InertiaOf(ref Buoy b)
    {
        var shape = Rec[b.Body.Index].Shape;
        float mass = GetMass(b.Body);
        if (Rec[b.Body.Index].Inertia is { X: > 0, Z: > 0 } given)
        {
            b.Ixx = given.X;
            b.Izz = given.Z;
            return;
        }
        if (shape == null || !(mass > 0) || float.IsInfinity(mass))
        {
            b.Ixx = b.Izz = 1;
            return;
        }
        var mp = shape.Native.MassProperties;
        mp.ScaleToMass(mass);
        object inertia = mp.Inertia;
        if (inertia is Matrix4x4 I)
        {
            b.Ixx = MathF.Max(1e-3f, I.M11);
            b.Izz = MathF.Max(1e-3f, I.M33);
            return;
        }
        // (a binding without a Matrix4x4 inertia: the hull's bounds as a solid box)
        var (mn, mx) = GetBounds(b.Body);
        var e = mx - mn;
        b.Ixx = mass * (e.Y * e.Y + e.Z * e.Z) / 12f;
        b.Izz = mass * (e.X * e.X + e.Y * e.Y) / 12f;
    }

    private unsafe void ApplySections(ref Buoy b, float dt, float gm)
    {
        var id = b.Body;
        var hs = b.D.Sections!;
        float mass = GetMass(id);
        if (!(mass > 0) || float.IsInfinity(mass))
            return;
        var q = GetRotation(id);
        var pos = GetPosition(id);
        var com = GetCenterOfMass(id);
        var ex = Vector3.Transform(Vector3.UnitX, q);
        var ey = Vector3.Transform(Vector3.UnitY, q);
        var ez = Vector3.Transform(Vector3.UnitZ, q);
        var w = GetAngularVelocity(id);
        float rho = b.D.Density, vs = hs.VolumeScale * b.D.Scale, ca = b.D.AddedMass, zeta = b.D.DampingRatio, cdq = b.D.CrossFlowDrag, zr = b.D.RollDamping;
        float ch = MathF.Min(1 / dt, b.D.Drag), cl = MathF.Min(1 / dt, b.D.Lateral);
        float restV = MathF.Max(1e-3f, mass / rho);
        // ω about the body's own roll axis (local Z): the roll damping of each section's distributed waterline
        float wRoll = Vector3.Dot(w, ez);
        Vector3 F = default, T = default;
        float ma = 0, iaPitch = 0, iaRoll = 0, vSum = 0;
        int J = hs.Heights;
        for (int i = 0; i < hs.Count; i++)
        {
            ref var sp = ref _bSamples[b.First + 2 * i];
            ref var ss = ref _bSamples[b.First + 2 * i + 1];
            if (!sp.Wet && !ss.Wet)
                continue;
            float hp = sp.Wet ? sp.Height : ss.Height, hsT = ss.Wet ? ss.Height : sp.Height;
            Vector3 pp = _bPts[b.First + 2 * i], ps = _bPts[b.First + 2 * i + 1];
            var dh = new Vector3(ps.X - pp.X, 0, ps.Z - pp.Z);
            float l2 = dh.LengthSquared();
            if (l2 < 1e-6f)
            {
                dh = new Vector3(ex.X, 0, ex.Z);
                l2 = MathF.Max(1e-6f, dh.LengthSquared());
                hsT = hp;
            }
            float zi = hs.Z[i];
            var c = pos + ez * zi;
            // the water line across the hull is never steeper than the steepest wave that stays solid water (Stokes' limit:
            // 30° faces around the 120° crest); beyond, the crest is breaking, aerated water — and a folded FFT crest can put
            // the two ends on different sheets of the surface (a vertical "wall" the hull must not feel)
            float maxDh = b.D.MaxWaterSlope * MathF.Sqrt(l2);
            if (MathF.Abs(hsT - hp) > maxDh)
            {
                float mid = 0.5f * (hp + hsT), half = 0.5f * maxDh * MathF.Sign(hsT - hp);
                hp = mid - half;
                hsT = mid + half;
            }
            float inv = 1f / l2, dH = hsT - hp;
            float t0 = Vector3.Dot(c - pp, dh) * inv, tx = Vector3.Dot(ex, dh) * inv, ty = Vector3.Dot(ey, dh) * inv;
            // depth below the water line, affine in the section's local (x, y)
            float d0 = hp + t0 * dH - c.Y, dx = tx * dH - ex.Y, dy = ty * dH - ey.Y;
            // clip the outline (starboard keel → gunwale, port gunwale → keel) to depth > 0: area, first moments, waterline ends
            int bi = i * J, n = 2 * J;
            float area2 = 0, sx = 0, sy = 0;
            float fx = 0, fy = 0, prx = 0, pry = 0;
            bool have = false;
            int cross = 0;
            float c0x = 0, c0y = 0, c1x = 0, c1y = 0;
            for (int k = 0; k < n; k++)
            {
                VertexOf(hs, bi, J, k, out float ax, out float ay);
                VertexOf(hs, bi, J, (k + 1) % n, out float bx, out float by);
                float da = d0 + dx * ax + dy * ay, db = d0 + dx * bx + dy * by;
                if (da > 0)
                    Emit(ax, ay, ref have, ref fx, ref fy, ref prx, ref pry, ref area2, ref sx, ref sy);
                if ((da > 0) != (db > 0))
                {
                    float t = da / (da - db);
                    float ix = ax + (bx - ax) * t, iy = ay + (by - ay) * t;
                    Emit(ix, iy, ref have, ref fx, ref fy, ref prx, ref pry, ref area2, ref sx, ref sy);
                    if (cross == 0)
                    {
                        c0x = ix;
                        c0y = iy;
                    }
                    else if (cross == 1)
                    {
                        c1x = ix;
                        c1y = iy;
                    }
                    cross++;
                }
            }
            if (!have)
                continue;
            // close the polygon
            {
                float cr = prx * fy - fx * pry;
                area2 += cr;
                sx += (prx + fx) * cr;
                sy += (pry + fy) * cr;
            }
            if (area2 <= 1e-8f)
                continue;
            float area = area2 * 0.5f;
            float cx = sx / (3 * area2), cy = sy / (3 * area2);
            float dz = hs.Dz[i];
            float vol = area * dz * vs;
            vSum += vol;
            var C = c + ex * cx + ey * cy;
            float tc = Math.Clamp(t0 + tx * cx + ty * cy, -0.5f, 1.5f);
            var vwat = Vector3.Lerp(sp.Wet ? sp.Velocity : ss.Velocity, ss.Wet ? ss.Velocity : sp.Velocity, tc);
            // breaking crests: aerated water lifts less (foam ~0.5–0.7 of water's density)
            float aer = Math.Clamp(float.Lerp(sp.Wet ? sp.Aeration : ss.Aeration, ss.Wet ? ss.Aeration : sp.Aeration, tc), 0, 1);
            float rhoL = rho * (1 - (1 - b.D.AeratedDensity) * aer);
            float aw = Math.Clamp(float.Lerp(sp.Wet ? sp.Acceleration.Y : ss.Acceleration.Y, ss.Wet ? ss.Acceleration.Y : sp.Acceleration.Y, tc), -b.D.MaxWaterAcceleration * gm, b.D.MaxWaterAcceleration * gm);
            // waterline beam (both crossings found: a section cut by the water line; else fully under → its widest point)
            float bw = cross >= 2 ? 0.5f * MathF.Sqrt((c1x - c0x) * (c1x - c0x) + (c1y - c0y) * (c1y - c0y)) : hs.WaterlineHalf[i];
            float ai = ca * rho * MathF.PI * bw * bw * 0.5f * dz * vs;   // added mass of the slice (kg)
            float kz = rho * gm * 2 * bw * dz * vs;                        // its hydrostatic heave stiffness (N/m)
            float mi = mass * vol / restV;                                 // the hull's mass it carries at this immersion
            float cz = 2 * zeta * MathF.Sqrt(kz * MathF.Max(1, mi + ai));  // radiation damping (N·s/m)
            var vb = GetPointVelocity(id, C);
            var vr = vb - vwat;
            // Froude–Krylov lift + the damping of the relative heave at the centroid + drag on the displaced water's mass
            float share = rho * vol;
            var fs = new Vector3(-ch * share * vr.X, rhoL * vol * (gm + aw) - cz * vr.Y, -ch * share * vr.Z);
            // horizontal Froude–Krylov: the rest of the same pressure field's integral. The pressure under the section's water
            // line (the line the lift above uses, Stokes-capped) has a horizontal gradient: −ρ(g + a_w)·slope over the
            // submerged area, acting at its centroid — down the wave's face (linear waves: the water's own horizontal
            // acceleration is −g∇η), so a hull lying along a crest is carried with the water instead of undercut by it.
            // Across the hull from the water line's chord; along it from the surface normal (capped like the chord)
            if (b.D.HorizontalFroudeKrylov)
            {
                float push = rhoL * vol * (gm + aw);
                fs -= dh * (push * dH * inv);                                   // across: −push · (dH/|dh|) · dh/|dh|
                if (b.D.SurgeFroudeKrylov > 0)
                {
                    var nw = Vector3.Lerp(sp.Wet ? sp.Normal : ss.Normal, ss.Wet ? ss.Normal : sp.Normal, tc);
                    var ah = new Vector3(ez.X, 0, ez.Z);
                    float al = ah.Length();
                    if (nw.Y > 0.2f && al > 1e-3f)
                    {
                        ah /= al;
                        float sl = Math.Clamp((nw.X * ah.X + nw.Z * ah.Z) / nw.Y, -b.D.MaxWaterSlope, b.D.MaxWaterSlope);   // −∂η/∂s along the hull
                        fs += ah * (push * sl * b.D.SurgeFroudeKrylov);
                    }
                }
            }
            if (cl > 0)
            {
                var exh = new Vector3(ex.X, 0, ex.Z);
                float lat = Vector3.Dot(vr, exh);
                fs -= exh * (cl * share * lat);
            }
            // the added mass also follows the water's acceleration (Morison: Ca·ρV·a_w) — implicit below with the body's inertia
            fs.Y += ai * aw;
            F += fs;
            var r = C - com;
            T += Vector3.Cross(r, fs);
            T -= ez * (cz * bw * bw / 3f * wRoll);   // roll damping of the damping spread across the waterline
            // roll damping of the hull's bilges and keel (eddies: what keeps a beamy boat from rolling up in a beam sea), as a
            // damping ratio on the section's own roll spring (waterplane stiffness ⅔ρg·b³ per metre) and its share of the inertia
            if (zr > 0)
            {
                float kr = 2f / 3f * rho * gm * bw * bw * bw * dz * vs;
                float ir = b.Izz * dz / MathF.Max(0.1f, hs.Length) + ca * rho * MathF.PI * bw * bw * bw * bw / 16f * dz * vs;
                T -= ez * (2 * zr * MathF.Sqrt(kr * ir) * wRoll);
            }
            // cross-flow drag (Morison's drag term on the section's bottom, port and starboard halves): ½ρ·Cd·A·|v|·v on the
            // relative heave there — quadratic, so it is weak in a calm sea's small motions and strong when a steep sea flings
            // the hull (heave, pitch and roll alike)
            if (cdq > 0)
            {
                float halfA = 0.5f * bw * dz * vs;
                for (int sd = -1; sd <= 1; sd += 2)
                {
                    var P = C + ex * (sd * 0.5f * bw);
                    float vy = GetPointVelocity(id, P).Y - vwat.Y;
                    float fq = -0.5f * rho * cdq * halfA * MathF.Abs(vy) * vy;
                    var fv = new Vector3(0, fq, 0);
                    F += fv;
                    T += Vector3.Cross(P - com, fv);
                }
            }
            float lz = Vector3.Dot(r, ez);
            ma += ai;
            iaPitch += ai * lz * lz;
            iaRoll += ca * rho * MathF.PI * bw * bw * bw * bw / 16f * dz * vs;
        }
        b.Submerged = Math.Clamp(vSum / MathF.Max(1e-4f, hs.DesignVolume * b.D.Scale), 0, 4);
        if (vSum <= 0)
            return;
        // implicit added mass: heave with m + m_a (Jolt adds m·g·dt itself), pitch / roll torques with I + I_a
        float k3 = mass / (mass + ma);
        var imp = new Vector3(F.X * dt, (k3 * (F.Y - mass * gm) + mass * gm) * dt, F.Z * dt);
        var tl = Vector3.Transform(T, Quaternion.Conjugate(q));
        tl.X *= b.Ixx / (b.Ixx + iaPitch);
        tl.Z *= b.Izz / (b.Izz + iaRoll);
        var ang = Vector3.Transform(tl, q) * dt;
        Wake(id);
        AddImpulse(id, imp);
        AddAngularImpulse(id, ang);
    }

    private static void VertexOf(HullSections hs, int bi, int j, int k, out float x, out float y)
    {
        if (k < j)
        {
            x = hs.X[bi + k];
            y = hs.Y[bi + k];
        }
        else
        {
            int m = 2 * j - 1 - k;
            x = -hs.X[bi + m];
            y = hs.Y[bi + m];
        }
    }

    private static void Emit(float x, float y, ref bool have, ref float fx, ref float fy, ref float px, ref float py, ref float area2, ref float sx, ref float sy)
    {
        if (!have)
        {
            have = true;
            fx = x;
            fy = y;
            px = x;
            py = y;
            return;
        }
        float cr = px * y - x * py;
        area2 += cr;
        sx += (px + x) * cr;
        sy += (py + y) * cr;
        px = x;
        py = y;
    }
}
