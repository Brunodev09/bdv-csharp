// [wyrdmark-physics] An open boat hull's collision and buoyancy from its MESH: what WYRDMARK's sailing/ship.ts builds from its
// hull-line functions (floor boards, sloped inner sides up to the gunwale, rails, a keel, bilge + keel probe points, the volume
// that floats it at its design draft), measured here from any hull mesh (the exported karve, longship, drakkar, a raft).
// A crew walks INSIDE it (a convex hull would fill it), it beaches on terrain (a mesh shape on a dynamic body would not).
using System.Numerics;

namespace BdvEngine.Physics3D;

/// <summary>Options for <see cref="OpenHull.FromMesh"/> (the hull's length along Z, beam along X, up Y, in the mesh's frame).</summary>
public sealed class OpenHullOptions
{
    /// <summary>Height of the floor boards (where the crew stands), in the mesh's frame.</summary>
    public float DeckY = 0.5f;
    /// <summary>Vertices above this are not hull (mast, sail, prow ornaments); default: the deck + 2 m.</summary>
    public float MaxHullY = float.NaN;
    /// <summary>Sections along the length (more = closer to the curved hull).</summary>
    public int Sections = 10;
    /// <summary>Plank thickness kept inside the outer surface (m).</summary>
    public float Thickness = 0.04f;
    /// <summary>Rails above the gunwale (m; 0 = none).</summary>
    public float RailHeight = 0.05f;
    /// <summary>Total mass (kg) — the compound's mass is set to it by the body (<see cref="RigidBodyDesc.Mass"/>).</summary>
    public float Mass = 1800;
    /// <summary>Design draft (keel → waterline at rest, mesh Y) and the submersion at which a probe gives full lift.</summary>
    public float Draft = 0.42f, FullDepth = 0.85f;
    /// <summary>Centre of mass height (mesh Y; NaN = 0.55 × deck, as WYRDMARK's ships).</summary>
    public float CenterOfMassY = float.NaN;
    /// <summary>[wyrdmark-ocean] Cross-sections measured for the hull-shape buoyancy model (<see cref="OpenHull.Sections"/>)
    /// and outline points per side.</summary>
    public int StripSections = 16, StripHeights = 12;
}

/// <summary>The result of <see cref="OpenHull.FromMesh"/>: the shape (a compound, centre of mass moved low), the body-local probe
/// points and the displaced volume that float it at its design draft (<see cref="BuoyancyDesc.Hull"/>).</summary>
public sealed class OpenHull
{
    public required PhysicsShape Shape;
    public required Vector3[] ProbePoints;
    public float Volume;
    public int Parts;
    public float KeelY, GunwaleY, Length, Beam;
    /// <summary>[wyrdmark-ocean] The hull's cross-sections (outer outline) for <see cref="ShapeBuoyancy"/>.</summary>
    public HullSections? Sections;
    /// <summary>[wyrdmark-ocean] The water the hull's mesh displaces at its design draft (kg): the mass that floats it there in
    /// real water. A different design mass (WYRDMARK's karve: 1.8 t against 6.8 t) floats it at the draft through
    /// <see cref="HullSections.VolumeScale"/>: the same motion (mass and water scale together, ship.ts's forces are all × the
    /// mass); only against other bodies (collisions, a crew's weight) does the mass itself show.</summary>
    public float DisplacedMass;

    /// <summary>[wyrdmark-ocean] The hull-shape buoyancy model (strip theory over <see cref="Sections"/>: the real hull's
    /// displaced volume under the local water line, Froude–Krylov lift, added mass, radiation damping) — the karve stays in a
    /// storm sea where the probe model (<see cref="Buoyancy"/>) flings it off crests.</summary>
    public BuoyancyDesc ShapeBuoyancy(float drag = 0.015f, float lateral = 0f, float addedMass = 0.4f, float dampingRatio = 0.3f, float crossFlowDrag = 0.8f, float rollDamping = 0.3f)
        => BuoyancyDesc.HullShape(Sections ?? throw new InvalidOperationException("[physics3d] OpenHull: no sections"), drag, lateral, addedMass, dampingRatio, crossFlowDrag, rollDamping);

    public BuoyancyDesc Buoyancy(float damping = 2.4f, float drag = 0.06f, float lateral = 1.6f, float fullDepth = 0.85f)
        => BuoyancyDesc.Hull(ProbePoints, Volume, fullDepth, damping, drag, lateral);

    /// <summary>[wyrdmark-ocean] The outer outline of the hull at <see cref="OpenHullOptions.StripSections"/> stations: per
    /// station the keel and gunwale heights, and the widest |x| of the hull's vertices in bands between them.</summary>
    private static HullSections MeasureSections(ReadOnlySpan<Vector3> positions, OpenHullOptions o, float maxY, float zMin, float zMax)
    {
        int n = Math.Max(4, o.StripSections), J = Math.Max(4, o.StripHeights);
        float dz = (zMax - zMin) / n;
        var keel = new float[n];
        var gun = new float[n];
        var wide = new float[n];
        for (int i = 0; i < n; i++)
        {
            keel[i] = float.MaxValue;
            gun[i] = float.MinValue;
        }
        foreach (var p in positions)
        {
            if (p.Y > maxY)
                continue;
            int i = Math.Clamp((int)((p.Z - zMin) / dz), 0, n - 1);
            keel[i] = MathF.Min(keel[i], p.Y);
            wide[i] = MathF.Max(wide[i], MathF.Abs(p.X));
        }
        // the gunwale: the top of what stands out at the side (not the stem posts on the centre line)
        foreach (var p in positions)
        {
            if (p.Y > maxY)
                continue;
            int i = Math.Clamp((int)((p.Z - zMin) / dz), 0, n - 1);
            if (MathF.Abs(p.X) >= wide[i] * 0.6f)
                gun[i] = MathF.Max(gun[i], p.Y);
        }
        var hs = new HullSections { Count = n, Heights = J, Z = new float[n], Dz = new float[n], WaterlineHalf = new float[n], Y = new float[n * J], X = new float[n * J], SampleY = o.Draft };
        for (int i = 0; i < n; i++)
        {
            hs.Z[i] = zMin + (i + 0.5f) * dz;
            hs.Dz[i] = dz;
            if (keel[i] == float.MaxValue)
            {
                keel[i] = 0;
                gun[i] = 0.01f;
            }
            if (gun[i] <= keel[i] + 0.05f)
                gun[i] = keel[i] + 0.05f;
            float k = keel[i], g = gun[i], band = MathF.Max(0.05f, (g - k) / (J - 1) * 0.6f);
            for (int j = 0; j < J; j++)
            {
                hs.Y[i * J + j] = k + (g - k) * j / (J - 1);
                hs.X[i * J + j] = -1;
            }
            foreach (var p in positions)
            {
                if (p.Y > g + band || p.Y < k - band)
                    continue;
                int ii = Math.Clamp((int)((p.Z - zMin) / dz), 0, n - 1);
                if (ii != i)
                    continue;
                for (int j = 0; j < J; j++)
                    if (MathF.Abs(p.Y - hs.Y[i * J + j]) <= band)
                        hs.X[i * J + j] = MathF.Max(hs.X[i * J + j], MathF.Abs(p.X));
            }
            // gaps: the neighbours' values (a band without vertices between two planks)
            for (int j = 0; j < J; j++)
                if (hs.X[i * J + j] < 0)
                {
                    int a = j - 1;
                    while (a >= 0 && hs.X[i * J + a] < 0)
                        a--;
                    int b = j + 1;
                    while (b < J && hs.X[i * J + b] < 0)
                        b++;
                    float xa = a >= 0 ? hs.X[i * J + a] : -1, xb = b < J ? hs.X[i * J + b] : -1;
                    hs.X[i * J + j] = xa >= 0 && xb >= 0 ? xa + (xb - xa) * (j - a) / (float)(b - a) : MathF.Max(0.02f, MathF.Max(xa, xb));
                }
            for (int j = 0; j < J; j++)
                hs.X[i * J + j] = MathF.Max(0.02f, hs.X[i * J + j]);
            hs.WaterlineHalf[i] = MathF.Max(0.05f, HalfAtY(hs, i, o.Draft));
        }
        float v = 0;
        for (int i = 0; i < n; i++)
            v += hs.AreaBelow(i, o.Draft, out _) * hs.Dz[i];
        // float at the design draft with the design mass (the mesh is planks, ribs and trim: its outer surface is close, not exact)
        hs.VolumeScale = v > 1e-4f ? Math.Clamp(o.Mass / 1000f / v, 0.25f, 4f) : 1;
        hs.DesignVolume = v * hs.VolumeScale;
        hs.Length = zMax - zMin;
        return hs;
    }

    private static float HalfAtY(HullSections hs, int i, float y)
    {
        int J = hs.Heights, b = i * J;
        if (y <= hs.Y[b])
            return hs.X[b];
        for (int j = 0; j + 1 < J; j++)
            if (y <= hs.Y[b + j + 1])
            {
                float t = (y - hs.Y[b + j]) / MathF.Max(1e-6f, hs.Y[b + j + 1] - hs.Y[b + j]);
                return hs.X[b + j] + (hs.X[b + j + 1] - hs.X[b + j]) * t;
            }
        return hs.X[b + J - 1];
    }

    /// <summary>Measure a hull mesh (positions in its own frame) section by section and build its collision + buoyancy.</summary>
    public static OpenHull FromMesh(ReadOnlySpan<Vector3> positions, OpenHullOptions o)
    {
        float maxY = float.IsNaN(o.MaxHullY) ? o.DeckY + 2 : o.MaxHullY;
        float zMin = float.MaxValue, zMax = float.MinValue, xMax = 0;
        foreach (var p in positions)
        if (p.Y <= maxY)
        {
            zMin = MathF.Min(zMin, p.Z);
            zMax = MathF.Max(zMax, p.Z);
            xMax = MathF.Max(xMax, MathF.Abs(p.X));
        }
        if (zMax <= zMin)
            throw new ArgumentException("[physics3d] OpenHull: no hull vertices under MaxHullY");
        int n = Math.Max(3, o.Sections);
        float len = zMax - zMin, dz = len / n;
        var keel = new float[n];
        var gun = new float[n];
        var bins = new List<Vector3>[n];
        for (int i = 0; i < n; i++)
        {
            keel[i] = float.MaxValue;
            gun[i] = float.MinValue;
            bins[i] = new List<Vector3>();
        }
        foreach (var p in positions)
        {
            if (p.Y > maxY)
                continue;
            int i = Math.Clamp((int)((p.Z - zMin) / dz), 0, n - 1);
            bins[i].Add(p);
            keel[i] = MathF.Min(keel[i], p.Y);
        }
        // the gunwale: the top of the side planking (vertices out at the side, not the centre line's posts)
        var half = new float[n];
        for (int i = 0; i < n; i++)
        {
            float hw = 0;
            foreach (var p in bins[i])
                hw = MathF.Max(hw, MathF.Abs(p.X));
            half[i] = hw;
            foreach (var p in bins[i])
            if (MathF.Abs(p.X) >= hw * 0.6f)
                gun[i] = MathF.Max(gun[i], p.Y);
            if (gun[i] == float.MinValue)
                gun[i] = keel[i] + 0.5f;
        }
        // inner half-width at a height in section i (the outer surface minus the planks)
        float HalfAt(int i, float y)
        {
            float best = 0;
            foreach (var p in bins[i])
            if (MathF.Abs(p.Y - y) < 0.12f)
                best = MathF.Max(best, MathF.Abs(p.X));
            return MathF.Max(0, best - o.Thickness);
        }
        var cb = PhysicsShape.Compound();
        int parts = 0;
        var probes = new List<Vector3>();
        float deck = o.DeckY;
        for (int i = 0; i < n; i++)
        {
            if (bins[i].Count == 0)
                continue;
            float zc = zMin + (i + 0.5f) * dz;
            float k = keel[i], g = gun[i];
            // floor boards (raised where the hull bottom rises above the deck towards the ends)
            float fy = MathF.Max(deck, k + 0.18f);
            float fw = HalfAt(i, fy);
            if (fw > 0.12f && fy < g - 0.1f)
            {
                cb.Box(new Vector3(fw - 0.02f, 0.12f, dz * 0.5f + 0.02f), new Vector3(0, fy - 0.12f, zc), Quaternion.Identity, 400);
                parts++;
            }
            // below the floor: the bottom (a keel box down to the keel: beaching, the terrain under a hull)
            float by0 = k, by1 = MathF.Max(k + 0.05f, fy - 0.24f);
            float bw = MathF.Max(0.1f, HalfAt(i, (by0 + by1) * 0.5f) * 0.85f);
            if (by1 - by0 > 0.04f)
            {
                cb.Box(new Vector3(bw, (by1 - by0) * 0.5f, dz * 0.5f), new Vector3(0, (by0 + by1) * 0.5f, zc), Quaternion.Identity, 400);
                parts++;
            }
            // inner sides: sloped slabs from the floor edge up to the gunwale (nobody falls between floor and rail)
            float xl = MathF.Max(0.05f, fw * 0.9f), xh = HalfAt(i, g - 0.03f), yl = fy, yh = g;
            if (xh > 0.05f && yh - yl > 0.08f)
                for (int s = -1; s <= 1; s += 2)
                {
                    float dx = xh - xl, dy = yh - yl, l = MathF.Sqrt(dx * dx + dy * dy) + 0.06f;
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(dy, dx) * s);
                    cb.Box(new Vector3(l * 0.5f, 0.07f, dz * 0.5f + 0.03f), new Vector3(s * (xl + dx * 0.5f), (yl + yh) * 0.5f - 0.04f, zc), q, 400);
                    parts++;
                }
            // rails along the gunwale
            if (o.RailHeight > 0 && xh > 0.05f)
                for (int s = -1; s <= 1; s += 2)
                {
                    float top = g + o.RailHeight, bot = g - 0.25f;
                    cb.Box(new Vector3(0.06f, (top - bot) * 0.5f, dz * 0.5f + 0.02f), new Vector3(s * (xh + 0.03f), (top + bot) * 0.5f, zc), Quaternion.Identity, 400);
                    parts++;
                }
            // probes: the bilges (a quarter of the way up the side) on both sides, every other section; the keel line
            if (i % 2 == 0 || i == n - 1)
            {
                float yb = k + 0.25f * (g - k);
                float xb = HalfAt(i, yb) * 0.85f;
                if (xb > 0.1f)
                {
                    probes.Add(new Vector3(xb, MathF.Max(k + 0.02f, yb - 0.05f), zc));
                    probes.Add(new Vector3(-xb, MathF.Max(k + 0.02f, yb - 0.05f), zc));
                }
            }
            if (i == 0 || i == n / 2 || i == n - 1)
                probes.Add(new Vector3(0, k + 0.02f, zc));
        }
        float comY = float.IsNaN(o.CenterOfMassY) ? deck * 0.55f : o.CenterOfMassY;
        var compound = cb.Build();
        var shape = PhysicsShape.WithCenterOfMass(compound, new Vector3(0, comY, 0) - compound.CenterOfMass, disposeInner: false);
        // the volume that floats it at its design draft (WYRDMARK's rule: mass / (ρ · mean submersion of the probes))
        float f = 0;
        foreach (var p in probes)
            f += Math.Clamp((o.Draft - p.Y) / o.FullDepth, 0, 1);
        f /= Math.Max(1, probes.Count);
        float kMin = float.MaxValue, gMax = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            if (bins[i].Count == 0)
                continue;
            kMin = MathF.Min(kMin, keel[i]);
            gMax = MathF.Max(gMax, gun[i]);
        }
        var result = new OpenHull
        {
            Shape = shape,
            ProbePoints = probes.ToArray(),
            Volume = o.Mass / (1000 * MathF.Max(0.05f, f)),
            Parts = parts,
            KeelY = kMin,
            GunwaleY = gMax,
            Length = len,
            Beam = xMax * 2,
            Sections = MeasureSections(positions, o, maxY, zMin, zMax),
        };
        if (result.Sections is { } hs)
            result.DisplacedMass = 1000f * hs.DesignVolume / hs.VolumeScale;
        return result;
    }
}
