using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// Ready-made TILEABLE procedural surfaces — each returns a <see cref="SurfaceMaps"/> (albedo,
/// height → normal, roughness, occlusion). All parameters are optional; sizes are pixels, other
/// lengths are fractions of the tile. Deterministic per seed, generated in parallel (512² in
/// roughly 10–40 ms on a laptop).
/// <code>
/// string crate = Patterns.Planks(512, planks: 5, seed: 4).CreateMaterial("crate_wood");
/// string wall  = Patterns.Bricks(512).CreateMaterial("bricks");
/// </code>
/// </summary>
public static class Patterns
{
    // ── Bricks ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Running-bond brick wall. <paramref name="rows"/> is forced even so the offset rows
    /// tile; one tile is rows × columns bricks.</summary>
    public static SurfaceMaps Bricks(int size = 512, int rows = 8, int columns = 4, float mortar = 0.018f,
                                     Vector4? brick = null, Vector4? mortarColor = null, float variation = 0.18f,
                                     float bevel = 0.012f, int seed = 1)
    {
        rows = Math.Max(2, rows + (rows & 1));
        columns = Math.Max(1, columns);
        var baseCol = brick ?? Rgba.Hex("#9a4b33");
        var alt = Vector4.Lerp(baseCol, Rgba.Hex("#6e3a2a"), 0.7f);
        var mCol = mortarColor ?? Rgba.Hex("#b5ab9b");
        var n = new Noise(seed);
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            int row = (int)MathF.Floor(v * rows);
            float fy = v * rows - row;
            float colF = u * columns + ((row & 1) != 0 ? 0.5f : 0f);
            int col = (int)MathF.Floor(colF);
            float fx = colF - col;
            int colW = ((col % columns) + columns) % columns;
            float id = n.Random01(colW, row), id2 = n.Random01(colW, row, 1);

            float wob = n.TileFbm(u, v, 12, 3) * 0.003f;
            float px = (fx - 0.5f) / columns + wob, py = (fy - 0.5f) / rows - wob;
            float sd = SdRoundBox(px, py, 0.5f / columns - mortar / 2, 0.5f / rows - mortar / 2, 0.006f);
            float mask = SmoothStep(0f, bevel, -sd);

            float grain = n.TileFbm(u, v, 24, 4) * 0.5f + 0.5f;
            float spots = MathF.Max(0f, n.TileFbm(u + 0.37f, v, 6, 4)) * 0.6f;
            float chip = SmoothStep(0.55f, 0.75f, n.TileRidged(u, v, 10, 3)) * (1 - SmoothStep(0f, bevel * 3, -sd));
            var bc = Vector4.Lerp(baseCol, alt, id2 * 0.8f) * (1f + (id - 0.5f) * 2f * variation);
            bc *= 0.82f + 0.36f * grain - spots * 0.25f;
            var mc = mCol * (0.8f + 0.3f * (n.TileFbm(u, v, 32, 3) * 0.5f + 0.5f));
            var c = Vector4.Lerp(mc, bc, mask * (1 - chip * 0.6f));

            maps.Albedo.Pixels[i] = Opaque(c);
            maps.Height.Data[i] = mask * (0.85f + 0.15f * id) + (grain - 0.5f) * 0.06f * mask - chip * 0.25f
                                  + (1 - mask) * 0.05f * grain;
            maps.Roughness.Data[i] = Lerp(0.95f, 0.72f + 0.2f * grain, mask);
        });
        return Finish(maps, depth: 0.025f, aoRadius: size / 96f, aoStrength: 3f, albedoAo: 0.45f);
    }

    // ── Ashlar ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Dressed stone blocks of irregular width in courses of irregular height (castle
    /// walls, plinths, dungeon floors).</summary>
    public static SurfaceMaps Ashlar(int size = 512, int rows = 5, int minBlocks = 2, int maxBlocks = 4, float mortar = 0.012f,
                                     Vector4? stone = null, Vector4? mortarColor = null, float variation = 0.15f, int seed = 1)
    {
        rows = Math.Max(1, rows);
        var sCol = stone ?? Rgba.Hex("#8f8a80");
        var mCol = mortarColor ?? Rgba.Hex("#5d574e");
        var n = new Noise(seed);
        // Course heights (sum to 1) and per-course joint positions (circular, so rows wrap).
        var rowY = new float[rows + 1];
        float total = 0;
        for (int r = 0; r < rows; r++)
            total += 0.7f + 0.6f * n.Random01(r, 0, 3);
        for (int r = 0; r < rows; r++)
            rowY[r + 1] = rowY[r] + (0.7f + 0.6f * n.Random01(r, 0, 3)) / total;
        rowY[rows] = 1f;
        var joints = new float[rows][];
        for (int r = 0; r < rows; r++)
        {
            int k = minBlocks + (int)(n.Random01(r, 0, 4) * (maxBlocks - minBlocks + 1));
            k = Math.Clamp(k, Math.Max(1, minBlocks), Math.Max(minBlocks, maxBlocks));
            float shift = n.Random01(r, 0, 5);
            joints[r] = Enumerable.Range(0, k).Select(i => Frac((i + 0.5f + (n.Random01(r, i, 6) - 0.5f) * 0.55f) / k + shift)).OrderBy(x => x).ToArray();
        }
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            int r = 0;
            while (r < rows - 1 && v >= rowY[r + 1])
                r++;
            float y0 = rowY[r], y1 = rowY[r + 1];
            var js = joints[r];
            // block between joint b-1 and joint b (circular)
            int b = 0;
            while (b < js.Length && js[b] <= u)
                b++;
            float left = b == 0 ? js[^1] - 1f : js[b - 1];
            float right = b == js.Length ? js[0] + 1f : js[b];
            int blockId = b == js.Length ? 0 : b;
            float cx = (left + right) / 2, hw = (right - left) / 2;
            float cy = (y0 + y1) / 2, hh = (y1 - y0) / 2;
            float wobX = n.TileFbm(u, v, 10, 3) * 0.004f, wobY = n.TileFbm(v, u, 10, 3) * 0.004f;
            float sd = SdRoundBox(u - cx + wobX, v - cy + wobY, hw - mortar / 2, hh - mortar / 2, 0.01f);
            float mask = SmoothStep(0f, 0.02f, -sd);
            float id = n.Random01(blockId, r, 7);
            float grain = n.TileFbm(u, v, 16, 5, 0.55f) * 0.5f + 0.5f;
            float pores = SmoothStep(0.62f, 0.8f, n.TileTurbulence(u, v, 24, 2));
            float chips = SmoothStep(0.6f, 0.85f, n.TileRidged(u, v, 8, 3)) * (1 - SmoothStep(0f, 0.05f, -sd));
            float dome = 1f - MathF.Pow(MathF.Max(MathF.Abs(u - cx) / MathF.Max(hw, 1e-4f), MathF.Abs(v - cy) / MathF.Max(hh, 1e-4f)), 4f);
            var sc = sCol * (1f + (id - 0.5f) * 2f * variation) * (0.78f + 0.4f * grain) - new Vector4(pores * 0.12f);
            sc = Vector4.Lerp(sc, sc * new Vector4(1.08f, 1.0f, 0.88f, 1f), n.Random01(blockId, r, 8));
            var c = Vector4.Lerp(mCol * (0.8f + 0.3f * grain), sc, mask * (1 - chips * 0.5f));
            maps.Albedo.Pixels[i] = Opaque(c);
            maps.Height.Data[i] = mask * (0.75f + 0.12f * dome + 0.13f * id) + (grain - 0.5f) * 0.12f * mask - chips * 0.3f - pores * 0.04f;
            maps.Roughness.Data[i] = Lerp(0.95f, 0.78f + 0.15f * grain, mask);
        });
        return Finish(maps, depth: 0.03f, aoRadius: size / 80f, aoStrength: 2.5f, albedoAo: 0.4f);
    }

    // ── Planks ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Wooden boards with grain, growth rings, butt joints, gaps and the odd knot. Boards
    /// run horizontally (along u) unless <paramref name="vertical"/>. <paramref name="maxJoints"/>
    /// butt joints per board per tile (0 = continuous boards, e.g. a crate side or a door).</summary>
    public static SurfaceMaps Planks(int size = 512, int planks = 6, bool vertical = false, float gap = 0.008f,
                                     Vector4? light = null, Vector4? dark = null, float variation = 0.12f,
                                     float knots = 0.35f, int maxJoints = 2, int seed = 1)
    {
        planks = Math.Max(1, planks);
        var lCol = light ?? Rgba.Hex("#b07a45");
        var dCol = dark ?? Rgba.Hex("#5b3a22");
        var n = new Noise(seed);
        // 1–2 butt joints per board, circular so each board row wraps.
        var joints = new float[planks][];
        for (int p = 0; p < planks; p++)
        {
            int k = Math.Min(Math.Max(0, maxJoints), n.Random01(p, 0, 1) < 0.5f ? 1 : 2);
            float s0 = n.Random01(p, 0, 2);
            joints[p] = k switch
            {
                0 => Array.Empty<float>(),
                1 => new[] { s0 },
                _ => new[] { s0, Frac(s0 + 0.35f + 0.3f * n.Random01(p, 0, 3)) }.OrderBy(x => x).ToArray(),
            };
        }
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u0, v0, i) =>
        {
            float s = vertical ? v0 : u0, t = vertical ? u0 : v0;     // s along the board, t across
            int p = (int)MathF.Floor(t * planks);
            float ft = t * planks - p;
            var js = joints[p];
            int seg = 0;
            while (seg < js.Length && js[seg] <= s)
                seg++;
            if (seg == js.Length)
                seg = 0;
            float ds = float.MaxValue;                                 // stays huge with no joints
            foreach (var j in js)
            {
                float d = MathF.Abs(s - j);
                ds = MathF.Min(ds, MathF.Min(d, 1 - d));
            }
            float dt = MathF.Min(ft, 1 - ft) / planks;
            float edge = MathF.Min(ds, dt);
            float mask = SmoothStep(gap / 2, gap / 2 + 0.006f, edge);
            float id = n.Random01(p, seg, 4), id2 = n.Random01(p, seg, 5);

            // Grain: noise stretched along the board (low frequency along s, high across t).
            float warp = AnisoFbm(n, s, t, 2, planks * 2, 4) * 1.2f;
            float fibers = AnisoFbm(n, s + 0.13f, t, 3, planks * 24, 3);
            // Knot: one per segment for some segments — rings swirl around it, wood darkens.
            float knot = 0;
            if (id2 < knots)
            {
                float kx = js.Length switch
                {
                    0 => n.Random01(p, 0, 8),
                    1 => Frac(js[0] + 0.5f),
                    _ => Frac((js[0] + js[1]) / 2 + (seg == 0 ? 0.5f : 0f)),
                };
                kx = Frac(kx + (n.Random01(p, seg, 6) - 0.5f) * 0.2f);
                float ky = (p + 0.3f + 0.4f * n.Random01(p, seg, 7)) / planks;
                float dx = WrapDist(s, kx) * 4f, dy = (t - ky) * planks * 1.2f;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                knot = MathF.Exp(-r * r * 18f);
                warp += 0.6f / (r * 6f + 0.6f);
            }
            float ringCoord = t * planks * 5f + id * 7f + warp * 2.2f;
            float ring = 0.5f + 0.5f * MathF.Cos(ringCoord * MathF.Tau);
            ring = MathF.Pow(ring, 3f);                                    // thin dark latewood lines
            float tone = Math.Clamp(0.55f + 0.35f * fibers - 0.45f * ring - 0.6f * knot, 0f, 1f);
            var wood = Vector4.Lerp(dCol, lCol, tone) * (1f + (id - 0.5f) * 2f * variation);
            var c = Vector4.Lerp(dCol * 0.35f, wood, mask);
            maps.Albedo.Pixels[i] = Opaque(c);
            maps.Height.Data[i] = mask * (0.9f + 0.06f * fibers - 0.04f * ring) + id * 0.04f * mask;
            maps.Roughness.Data[i] = Lerp(0.95f, 0.62f + 0.18f * ring + 0.1f * fibers, mask);
        });
        return Finish(maps, depth: 0.015f, aoRadius: size / 128f, aoStrength: 3f, albedoAo: 0.35f);
    }

    // ── Cobbles ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Rounded cobblestones on Voronoi cells (<paramref name="cells"/> across the tile),
    /// with dirt in the gaps.</summary>
    public static SurfaceMaps Cobbles(int size = 512, int cells = 7, float gap = 0.1f, Vector4? stone = null,
                                      Vector4? dirt = null, float variation = 0.2f, int seed = 1)
    {
        var sCol = stone ?? Rgba.Hex("#7d7a74");
        var gCol = dirt ?? Rgba.Hex("#4a3f33");
        var n = new Noise(seed);
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            float wu = u + n.TileFbm(u, v, 4, 3) * 0.015f, wv = v + n.TileFbm(v, u, 4, 3) * 0.015f;
            var vor = n.TileVoronoi(wu, wv, cells, 0.85f);
            float mask = SmoothStep(gap / 2, gap / 2 + 0.14f, vor.Edge);
            float dome = MathF.Sqrt(Math.Clamp(vor.Edge * 2.2f, 0f, 1f));
            float grain = n.TileFbm(u, v, 20, 4) * 0.5f + 0.5f;
            var sc = sCol * (1f + (vor.Id - 0.5f) * 2f * variation) * (0.8f + 0.35f * grain);
            sc = Vector4.Lerp(sc, sc * new Vector4(1.1f, 1.02f, 0.9f, 1), n.Random01(vor.CellX, vor.CellY, 9));
            var gc = gCol * (0.75f + 0.5f * (n.TileFbm(u, v, 32, 3) * 0.5f + 0.5f));
            maps.Albedo.Pixels[i] = Opaque(Vector4.Lerp(gc, sc, mask));
            maps.Height.Data[i] = mask * (0.45f + 0.45f * dome + 0.1f * vor.Id) + (grain - 0.5f) * 0.05f + (1 - mask) * 0.08f * grain;
            maps.Roughness.Data[i] = Lerp(1f, 0.68f + 0.2f * grain, mask);
        });
        return Finish(maps, depth: 0.04f, aoRadius: size / 64f, aoStrength: 2f, albedoAo: 0.4f);
    }

    // ── Tiles ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Square glazed tiles (<paramref name="count"/>² per tile) with grout — bathrooms,
    /// kitchens, sci-fi panels with a dark grout.</summary>
    public static SurfaceMaps Tiles(int size = 512, int count = 4, float grout = 0.012f, Vector4? tile = null,
                                    Vector4? groutColor = null, float variation = 0.06f, float roughness = 0.25f, int seed = 1)
    {
        count = Math.Max(1, count);
        var tCol = tile ?? Rgba.Hex("#d9d4c7");
        var gCol = groutColor ?? Rgba.Hex("#8e877a");
        var n = new Noise(seed);
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            int cx = (int)MathF.Floor(u * count), cy = (int)MathF.Floor(v * count);
            float px = (u * count - cx - 0.5f) / count, py = (v * count - cy - 0.5f) / count;
            float sd = SdRoundBox(px, py, 0.5f / count - grout / 2, 0.5f / count - grout / 2, 0.004f);
            float mask = SmoothStep(0f, 0.006f, -sd);
            float id = n.Random01(cx, cy, 2);
            float cloud = n.TileFbm(u, v, 3, 4) * 0.5f + 0.5f;
            var tc = tCol * (1f + (id - 0.5f) * 2f * variation) * (0.94f + 0.08f * cloud);
            var gc = gCol * (0.85f + 0.25f * (n.TileFbm(u, v, 40, 2) * 0.5f + 0.5f));
            maps.Albedo.Pixels[i] = Opaque(Vector4.Lerp(gc, tc, mask));
            maps.Height.Data[i] = mask * (0.9f + 0.02f * cloud);
            maps.Roughness.Data[i] = Lerp(0.95f, roughness + 0.08f * cloud, mask);
        });
        return Finish(maps, depth: 0.02f, aoRadius: size / 128f, aoStrength: 2f, albedoAo: 0.3f);
    }

    // ── Ground ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Organic ground: two colours mixed by fBm with pebbly detail — grass/dirt, sand,
    /// moss. <paramref name="mix"/> 0..1 shifts the balance toward <paramref name="b"/>.</summary>
    public static SurfaceMaps Ground(int size = 512, Vector4? a = null, Vector4? b = null, float mix = 0.5f,
                                     int frequency = 4, int seed = 1)
    {
        var ca = a ?? Rgba.Hex("#4d6b2f");
        var cb = b ?? Rgba.Hex("#6b5338");
        var n = new Noise(seed);
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            // fBm sits mostly within ±0.35, so the threshold moves over that band: mix 0 → all a, 1 → all b.
            float big = n.TileFbm(u, v, frequency, 5);
            float thr = (0.5f - mix) * 0.7f;
            float t = 1f - SmoothStep(thr - 0.04f, thr + 0.04f, big);
            float fine = n.TileFbm(u, v, frequency * 8, 3) * 0.5f + 0.5f;
            float pebbles = SmoothStep(0.25f, 0.05f, n.TileVoronoi(u, v, frequency * 6, 0.9f).F1) * t;
            var c = Vector4.Lerp(ca, cb, t) * (0.8f + 0.4f * fine);
            c = Vector4.Lerp(c, Rgba.Hex("#8a8174") * (0.8f + 0.3f * fine), pebbles * 0.7f);
            maps.Albedo.Pixels[i] = Opaque(c);
            maps.Height.Data[i] = (big * 0.5f + 0.5f) * 0.3f + fine * 0.15f + pebbles * 0.4f;
            maps.Roughness.Data[i] = 0.85f + 0.1f * fine - pebbles * 0.1f;
        });
        return Finish(maps, depth: 0.03f, aoRadius: size / 96f, aoStrength: 1.5f, albedoAo: 0.3f);
    }

    // ── Metal ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Brushed metal with faint scratches and edge-free tiling — blades, plates, trims.
    /// Metalness 1, roughness around <paramref name="roughness"/>.</summary>
    public static SurfaceMaps Metal(int size = 512, Vector4? color = null, float roughness = 0.35f, float scratches = 0.5f, int seed = 1)
    {
        var mc = color ?? Rgba.Hex("#b8bcc2");
        var n = new Noise(seed);
        var maps = Make(size);
        Run(size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (u, v, i) =>
        {
            float brush = AnisoFbm(n, u, v, 2, 96, 3) * 0.5f + 0.5f;
            float blotch = n.TileFbm(u, v, 3, 4) * 0.5f + 0.5f;
            float scr = SmoothStep(0.93f, 0.99f, n.TileRidged(u * 1f, v, 6, 2)) * scratches;
            maps.Albedo.Pixels[i] = Opaque(mc * (0.9f + 0.1f * brush - 0.08f * blotch + 0.1f * scr));
            maps.Height.Data[i] = 0.5f + 0.05f * brush - 0.3f * scr;
            maps.Roughness.Data[i] = Math.Clamp(roughness + 0.15f * (blotch - 0.5f) + 0.08f * (brush - 0.5f) - 0.15f * scr, 0.02f, 1f);
        });
        var s = Finish(maps, depth: 0.006f, aoRadius: 0, aoStrength: 0, albedoAo: 0);
        s.Metalness = new FloatMap(size, size, 1f);
        return s;
    }

    // ── shared plumbing ─────────────────────────────────────────────────────────────────────

    private static SurfaceMaps Make(int size)
    {
        size = Math.Max(8, size);
        return new SurfaceMaps(new TexturePainter(size), new FloatMap(size), new FloatMap(size));
    }

    private static void Run(int size, Action<float, float, int> pixel)
    {
        float inv = 1f / size;
        Parallel.For(0, size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (int y) =>
        {
            float v = (y + 0.5f) * inv;
            int o = y * size;
            for (int x = 0; x < size; x++)
                pixel((x + 0.5f) * inv, v, o + x);
        });
    }

    private static SurfaceMaps Finish(SurfaceMaps m, float depth, float aoRadius, float aoStrength, float albedoAo)
    {
        m.NormalDepth = depth;
        if (aoStrength > 0)
        {
            m.Occlusion = m.Height.ToOcclusion(MathF.Max(1f, aoRadius), aoStrength);
            if (albedoAo > 0)
            {
                // A little of the cavity darkening goes into the albedo too: ambient occlusion alone
                // only darkens the ambient term, and grime collects in the same places.
                var px = m.Albedo.Pixels;
                var ao = m.Occlusion.Data;
                for (int i = 0; i < px.Length; i++)
                {
                    float k = 1f - albedoAo * (1f - ao[i]);
                    px[i] = new Vector4(px[i].X * k, px[i].Y * k, px[i].Z * k, px[i].W);
                }
            }
        }
        return m;
    }

    /// <summary>fBm stretched per axis yet still tileable: integer frequencies per axis.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float AnisoFbm(Noise n, float u, float v, int fu, int fv, int octaves, float gain = 0.5f)
    {
        float sum = 0, amp = 1, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            sum += n.PerlinPeriodic(u * fu + o * 17, v * fv + o * 31, fu, fv) * amp;
            norm += amp;
            amp *= gain;
            fu *= 2;
            fv *= 2;
        }
        return sum / norm;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float SdRoundBox(float px, float py, float hx, float hy, float r)
    {
        r = MathF.Min(r, MathF.Min(hx, hy));
        float qx = MathF.Abs(px) - hx + r, qy = MathF.Abs(py) - hy + r;
        return MathF.Sqrt(MathF.Max(qx, 0) * MathF.Max(qx, 0) + MathF.Max(qy, 0) * MathF.Max(qy, 0)) + MathF.Min(MathF.Max(qx, qy), 0) - r;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float Frac(float x) => x - MathF.Floor(x);
    private static float WrapDist(float a, float b)
    {
        float d = a - b;
        return d - MathF.Round(d);
    }
    private static Vector4 Opaque(Vector4 c) => new(Math.Clamp(c.X, 0f, 1f), Math.Clamp(c.Y, 0f, 1f), Math.Clamp(c.Z, 0f, 1f), 1f);
}
