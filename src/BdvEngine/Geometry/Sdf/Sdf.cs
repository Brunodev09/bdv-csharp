using System.Numerics;

namespace BdvEngine;

/// <summary>Per-point field delegate for <see cref="Sdf.Field"/> / <see cref="Sdf.Displace(float, Func{Vector3, float})"/>.</summary>
public delegate float SdfPointFn(Vector3 p);

/// <summary>Batched field delegate (structure-of-arrays, SIMD-friendly): write one value per point into <c>result</c>.</summary>
public delegate void SdfBatchFn(ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> z, Span<float> result);

/// <summary>
/// A signed distance field you sculpt with: negative inside, positive outside, zero on the surface. Build one from
/// primitives and combine them with smooth unions, subtractions, mirrors, noise and transforms, then turn it into a
/// mesh with <see cref="SdfMesher"/> (surface nets) or <see cref="SdfWrap"/> (radial shrink-wrap):
/// <code>
/// var body = Sdf.SmoothUnion(0.02f,
///     Sdf.Capsule(new(0, 0.5f, 0), new(0, 0.8f, 0.05f), 0.085f, 0.07f),
///     Sdf.Sphere(new(0, 1, 0.1f), 0.06f),
///     Sdf.Ellipsoid(new(0.08f, 0.6f, 0), new(0.035f, 0.05f, 0.05f), Sdf.Euler(0, 0, 20)))
///   .MirrorX()
///   .SmoothSubtract(0.01f, Sdf.Sphere(new(0, 1, 0.16f), 0.02f))
///   .Noisy(0.0035f, 30, seed: 3);
/// var mesh = SdfMesher.Build(body, new(-0.5f, 0, -0.3f), new(0.5f, 1.2f, 0.4f), 0.01f).ToMesh();
/// </code>
///
/// <para><b>Design.</b> A field is an immutable tree of nodes. Every node evaluates a whole batch of points with SIMD
/// (<see cref="Evaluate(in SdfBatch, Span{float})"/>), reports a conservative value interval over a box
/// (<see cref="Range"/>) and can <see cref="Prune"/> itself for a box: children of a smooth union that cannot reach the
/// box are dropped, and a child that dominates erases everything folded before it. Both rewrites are exact (the
/// polynomial smooth min returns exactly min(a, b) once |a − b| ≥ k), so a pruned tree gives bit-identical values inside
/// its box. The mesher uses this to cull empty space and evaluate only a few nearby primitives per block.</para>
///
/// <para>Operators: <c>a | b</c> union, <c>a &amp; b</c> intersection, <c>a - b</c> subtraction, <c>-a</c> complement.
/// Shapes are the same as MALLEUS's TypeScript kit (kit/geo/sdf.ts); <see cref="ValueNoise"/> is its noise.</para>
/// </summary>
public abstract class Sdf
{
    // ── evaluation ─────────────────────────────────────────────────────────────────────────────

    /// <summary>The field at <paramref name="p"/> (scalar path).</summary>
    public abstract float Distance(Vector3 p);

    /// <summary>The field at <paramref name="p"/>.</summary>
    public float this[Vector3 p] => Distance(p);

    /// <summary>Evaluate a padded batch with SIMD: <c>d[i] = field(X[i], Y[i], Z[i])</c>. <c>d.Length == b.Count</c>,
    /// a multiple of <c>Vector&lt;float&gt;.Count</c>.</summary>
    public abstract void Evaluate(in SdfBatch b, Span<float> d);

    /// <summary>A conservative interval of the field over <paramref name="box"/>.</summary>
    public abstract SdfRange Range(in SdfBox box);

    /// <summary>A field equal to this one everywhere inside <paramref name="box"/> (bit for bit), usually much cheaper;
    /// <paramref name="range"/> bounds it there. Leaves return themselves.</summary>
    public virtual Sdf Prune(in SdfBox box, out SdfRange range)
    {
        range = Range(box);
        return this;
    }

    /// <summary>Number of nodes in this tree (a cost measure: compare a tree with its <see cref="Prune"/>d copy).</summary>
    public virtual int NodeCount => 1;

    /// <summary>Evaluate any number of points (pads internally; no allocation after warm-up).</summary>
    public void Evaluate(ReadOnlySpan<Vector3> points, Span<float> distances)
    {
        var s = SdfScratch.Local;
        var mark = s.Mark;
        try
        {
            const int Chunk = 1024;
            for (int start = 0; start < points.Length; start += Chunk)
            {
                int n = Math.Min(Chunk, points.Length - start), np = SdfBatch.Pad(n);
                var x = s.Rent(np);
                var y = s.Rent(np);
                var z = s.Rent(np);
                var d = s.Rent(np);
                for (int i = 0; i < np; i++)
                {
                    var p = points[start + Math.Min(i, n - 1)];
                    x[i] = p.X;
                    y[i] = p.Y;
                    z[i] = p.Z;
                }
                Evaluate(new SdfBatch(x, y, z, s), d);
                d[..n].CopyTo(distances.Slice(start, n));
                s.Release(mark);
                mark = s.Mark;
            }
        }
        finally { s.Release(mark); }
    }

    /// <summary>Unit gradient (the surface normal near the surface) by central differences of step <paramref name="h"/>.</summary>
    public Vector3 Normal(Vector3 p, float h = 0.0006f)
    {
        var g = new Vector3(
            Distance(p + new Vector3(h, 0, 0)) - Distance(p - new Vector3(h, 0, 0)),
            Distance(p + new Vector3(0, h, 0)) - Distance(p - new Vector3(0, h, 0)),
            Distance(p + new Vector3(0, 0, h)) - Distance(p - new Vector3(0, 0, h)));
        float l = g.Length();
        return l > 0 ? g / l : Vector3.UnitY;
    }

    // ── primitives ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Sphere (exact).</summary>
    public static Sdf Sphere(Vector3 center, float radius) => new OrientedSdf<SphereK>(new SphereK(radius), center, null);

    /// <summary>Ellipsoid with semi-axes <paramref name="radii"/>, optionally rotated about its centre (iq's bound
    /// approximation — same field as the TS kit's <c>ellipsoid</c>).</summary>
    public static Sdf Ellipsoid(Vector3 center, Vector3 radii, Quaternion? rotation = null)
        => new OrientedSdf<EllipsoidK>(new EllipsoidK(radii), center, rotation);

    /// <summary>Tapered capsule from <paramref name="a"/> (radius <paramref name="ra"/>) to <paramref name="b"/>
    /// (radius <paramref name="rb"/>, default = ra): an exact round cone. Degenerate segments become a sphere.</summary>
    public static Sdf Capsule(Vector3 a, Vector3 b, float ra, float rb = float.NaN)
    {
        if (float.IsNaN(rb))
            rb = ra;
        var ba = b - a;
        if (ba.LengthSquared() < 1e-10f)
            return Sphere(a, MathF.Max(ra, rb));
        return new OrientedSdf<RoundConeK>(new RoundConeK(ba, ra, rb), a, null);
    }

    /// <summary>Capsule with an elliptical cross-section: the space perpendicular to a mostly-vertical axis is squashed
    /// by <paramref name="sx"/> / <paramref name="sz"/> about the segment's midpoint (TS kit <c>capsuleXZ</c>).</summary>
    public static Sdf CapsuleXZ(Vector3 a, Vector3 b, float ra, float rb, float sx, float sz)
    {
        float mx = (a.X + b.X) / 2, mz = (a.Z + b.Z) / 2;
        var la = new Vector3((a.X - mx) / sx + mx, a.Y, (a.Z - mz) / sz + mz);
        var lb = new Vector3((b.X - mx) / sx + mx, b.Y, (b.Z - mz) / sz + mz);
        return new StretchSdf(Capsule(la, lb, ra, rb), new Vector3(sx, 1, sz), new Vector3(mx, 0, mz), MathF.Min(sx, sz));
    }

    /// <summary>Box with half extents <paramref name="half"/> and rounded edges of <paramref name="radius"/> (exact).</summary>
    public static Sdf RoundBox(Vector3 center, Vector3 half, float radius, Quaternion? rotation = null)
        => new OrientedSdf<RoundBoxK>(new RoundBoxK(half, radius), center, rotation);

    /// <summary>Sharp box (exact).</summary>
    public static Sdf Box(Vector3 center, Vector3 half, Quaternion? rotation = null) => RoundBox(center, half, 0, rotation);

    /// <summary>Torus in the XZ plane (ring radius <paramref name="major"/>, tube radius <paramref name="minor"/>), exact.</summary>
    public static Sdf Torus(Vector3 center, float major, float minor, Quaternion? rotation = null)
        => new OrientedSdf<TorusK>(new TorusK(major, minor), center, rotation);

    /// <summary>Capped cylinder from <paramref name="a"/> to <paramref name="b"/> with optional edge rounding (exact).</summary>
    public static Sdf Cylinder(Vector3 a, Vector3 b, float radius, float rounding = 0)
    {
        var ax = b - a;
        float len = ax.Length();
        var q = FromTo(Vector3.UnitY, len > 1e-9f ? ax / len : Vector3.UnitY);
        return new OrientedSdf<CylinderK>(new CylinderK(radius - rounding, len / 2 - rounding, rounding), (a + b) / 2, q);
    }

    /// <summary>Half-space below the plane <c>dot(n, p) = d</c> (negative on the side opposite the normal).</summary>
    public static Sdf Plane(Vector3 normal, float d) => new OrientedSdf<PlaneK>(new PlaneK(Vector3.Normalize(normal), d), Vector3.Zero, null);

    /// <summary>Any field from a function, with a bound on its gradient (<paramref name="lipschitz"/> = 1 for a true distance)
    /// used to cull empty space. Evaluated per point (no SIMD): prefer built-in nodes for heavy use.</summary>
    public static Sdf Field(SdfPointFn f, float lipschitz = 1) => new FieldSdf(f, null, lipschitz);

    /// <summary><see cref="Field(SdfPointFn, float)"/> with a batched (SIMD-capable) implementation as well.</summary>
    public static Sdf Field(SdfPointFn f, SdfBatchFn batch, float lipschitz = 1) => new FieldSdf(f, batch, lipschitz);

    // ── combinations ───────────────────────────────────────────────────────────────────────────

    /// <summary>Smooth union of <paramref name="parts"/> folded in order with blend width <paramref name="k"/>
    /// (k ≤ 0 = hard union). TS kit <c>U(k, ...)</c>.</summary>
    public static Sdf SmoothUnion(float k, params Sdf[] parts) => parts.Length == 1 ? parts[0] : new FoldSdf((Sdf[])parts.Clone(), k, max: false);
    public static Sdf SmoothUnion(float k, IEnumerable<Sdf> parts) => SmoothUnion(k, parts.ToArray());
    /// <summary>Hard union (minimum).</summary>
    public static Sdf Union(params Sdf[] parts) => SmoothUnion(0, parts);
    /// <summary>Hard intersection (maximum).</summary>
    public static Sdf Intersection(params Sdf[] parts) => parts.Length == 1 ? parts[0] : new FoldSdf((Sdf[])parts.Clone(), 0, max: true);

    /// <summary>This shape minus each of <paramref name="cuts"/>, blended over <paramref name="k"/> (TS kit <c>Sub</c>).</summary>
    public Sdf SmoothSubtract(float k, params Sdf[] cuts)
    {
        if (cuts.Length == 0)
            return this;
        var items = new Sdf[cuts.Length + 1];
        items[0] = this;
        for (int i = 0; i < cuts.Length; i++)
            items[i + 1] = new NegateSdf(cuts[i]);
        return new FoldSdf(items, k, max: true);
    }
    public Sdf SmoothSubtract(float k, IEnumerable<Sdf> cuts) => SmoothSubtract(k, cuts.ToArray());

    /// <summary>Smooth intersection with <paramref name="other"/> (TS kit <c>Inter</c>).</summary>
    public Sdf SmoothIntersect(Sdf other, float k) => new FoldSdf(new[] { this, other }, k, max: true);
    /// <summary>Smooth union with <paramref name="other"/>.</summary>
    public Sdf SmoothUnion(Sdf other, float k) => new FoldSdf(new[] { this, other }, k, max: false);

    public static Sdf operator |(Sdf a, Sdf b) => Flatten(a, b, max: false);
    public static Sdf operator &(Sdf a, Sdf b) => Flatten(a, b, max: true);
    public static Sdf operator -(Sdf a, Sdf b) => new FoldSdf(new[] { a, new NegateSdf(b) }, 0, max: true);
    public static Sdf operator -(Sdf a) => a is NegateSdf n ? n.Child : new NegateSdf(a);

    private static Sdf Flatten(Sdf a, Sdf b, bool max)
    {
        // hard min / max are associative: keep one flat fold
        var list = new List<Sdf>();
        void Add(Sdf s)
        {
            if (s is FoldSdf f && f.IsMax == max && f.K <= 0)
                list.AddRange(f.Items);
            else
                list.Add(s);
        }
        Add(a);
        Add(b);
        return new FoldSdf(list.ToArray(), 0, max);
    }

    // ── modifiers ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Symmetric across x = 0: sculpt the +X side only (TS kit <c>mirrorX</c>).</summary>
    public Sdf MirrorX() => new MirrorSdf(this, true, false, false);
    /// <summary>Mirror across any of the three coordinate planes.</summary>
    public Sdf Mirror(bool x, bool y = false, bool z = false) => x || y || z ? new MirrorSdf(this, x, y, z) : this;

    /// <summary>Inflate (positive) or shrink the surface by <paramref name="d"/> metres; also rounds edges.</summary>
    public Sdf Offset(float d) => new OffsetSdf(this, d);

    /// <summary>Value-noise displacement (positive <paramref name="amplitude"/> pushes outward by up to that many metres):
    /// <paramref name="octaves"/> octaves from <paramref name="frequency"/>, ×2.03 each, seeds stepping by 13 (TS kit <c>noisy</c>).</summary>
    public Sdf Noisy(float amplitude, float frequency, int seed = 0, int octaves = 2) => new NoiseSdf(this, amplitude, frequency, seed, Math.Max(1, octaves));

    /// <summary>Outside the box [<paramref name="min"/>, <paramref name="max"/>] (further than <paramref name="margin"/>)
    /// return the distance to the box instead of evaluating this field (TS kit <c>bounded</c>). Empty-space culling is
    /// automatic in this engine; use it only where the TS model did, to keep the same field.</summary>
    public Sdf Bounded(Vector3 min, Vector3 max, float margin = 0.02f) => new BoundedSdf(this, min, max, margin);

    /// <summary>Move the surface outward by <paramref name="displacement"/>(p) metres, where |displacement| never exceeds
    /// <paramref name="maxAmount"/> (the bound keeps culling exact).</summary>
    public Sdf Displace(float maxAmount, SdfPointFn displacement) => new DisplaceSdf(this, MathF.Abs(maxAmount), displacement, null);
    /// <summary><see cref="Displace(float, SdfPointFn)"/> with a batched implementation.</summary>
    public Sdf Displace(float maxAmount, SdfPointFn displacement, SdfBatchFn batch) => new DisplaceSdf(this, MathF.Abs(maxAmount), displacement, batch);

    /// <summary>Move the shape by <paramref name="offset"/>.</summary>
    public Sdf Translate(Vector3 offset) => new TransformSdf(this, Quaternion.Identity, offset, 1);
    public Sdf Translate(float x, float y, float z) => Translate(new Vector3(x, y, z));
    /// <summary>Rotate the shape about the origin.</summary>
    public Sdf Rotate(Quaternion rotation) => new TransformSdf(this, rotation, Vector3.Zero, 1);
    /// <summary>Rotate the shape about <paramref name="pivot"/>.</summary>
    public Sdf Rotate(Quaternion rotation, Vector3 pivot) => new TransformSdf(this, rotation, pivot - Vector3.Transform(pivot, rotation), 1);
    /// <summary>Uniform scale about the origin (distances scale with it, so the field stays exact).</summary>
    public Sdf Scale(float s) => new TransformSdf(this, Quaternion.Identity, Vector3.Zero, s);
    /// <summary>Non-uniform scale about <paramref name="pivot"/>; the field is multiplied by the smallest factor so it
    /// stays a distance bound.</summary>
    public Sdf Stretch(Vector3 scale, Vector3 pivot = default) => new StretchSdf(this, scale, pivot, MathF.Min(scale.X, MathF.Min(scale.Y, scale.Z)));

    // ── helpers ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The rotation of an XYZ Euler triple in DEGREES, applied X then Y then Z in the rotating frame (three.js
    /// <c>Euler(x, y, z, 'XYZ')</c>; the TS kit's <c>rot</c> arguments).</summary>
    public static Quaternion Euler(float xDeg, float yDeg, float zDeg)
    {
        const float D = MathF.PI / 180;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitX, xDeg * D)
             * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yDeg * D)
             * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, zDeg * D);
    }

    /// <summary>The shortest rotation taking unit vector <paramref name="from"/> to unit vector <paramref name="to"/>.</summary>
    public static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        float r = Vector3.Dot(from, to) + 1;
        Vector3 axis;
        if (r < 1e-6f)
        {
            axis = MathF.Abs(from.X) > MathF.Abs(from.Z) ? new Vector3(-from.Y, from.X, 0) : new Vector3(0, -from.Z, from.Y);
            return Quaternion.Normalize(new Quaternion(axis, 0));
        }
        axis = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(axis, r));
    }
}
