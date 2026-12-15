using System.Globalization;
using System.Numerics;
using System.Text;

namespace BdvEngine;

/// <summary>
/// [malleus-perf2] <c>BDV_CENSUS=N</c> (diagnostics, off by default): on the N-th measured <c>--bench</c> frame (default 60) the
/// world pass of the frame pipeline records every draw it was given — owner path, lane, triangles, instances, world bounds,
/// shadow casting — and, right after it, reads the frame's depth back and answers per draw:
/// <list type="bullet">
/// <item>in the view frustum (what the GPU / CPU culls draw), hidden behind nearer geometry (its bounds lie behind the frame's
/// depth everywhere it would cover: an exact-depth Hi-Z test, conservative — "hidden" is never wrong, some hidden draws may
/// be missed), its projected size in pixels;</item>
/// <item>for each sun cascade it is drawn into: whether its shadow can land on anything visible (its bounds swept along the
/// sun direction, grown by the filter's reach, against the view frustum up to the shadow distance and against the depth).</item>
/// </list>
/// Writes <c>census.jsonl</c> (one row per draw / instanced component) and <c>census_summary.txt</c> to <c>BDV_CENSUS_OUT</c>
/// (default ./census) and prints the summary after the bench report. <c>BDV_CENSUS_SKIP=hidden|shadow|both</c> (measurement
/// only): from the census frame on, the draws it found hidden (colour) / casting into nothing (cascades) are left out — the
/// GPU time a perfect occlusion / caster cull would save on a still camera.
/// </summary>
public static class RenderCensus
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_CENSUS") is { Length: > 0 };
    public static readonly int AtFrame = int.TryParse(Environment.GetEnvironmentVariable("BDV_CENSUS"), out var n) && n > 0 ? n : 60;
    public static readonly string OutDir = Environment.GetEnvironmentVariable("BDV_CENSUS_OUT") is { Length: > 0 } d ? d : Path.Combine(Environment.CurrentDirectory, "census");
    internal static readonly string Skip = Environment.GetEnvironmentVariable("BDV_CENSUS_SKIP") ?? "";
    internal static bool Armed;
    internal static string? Summary;
    /// <summary>Components the census found hidden (colour) / casting into nothing (all cascades), for BDV_CENSUS_SKIP.</summary>
    internal static readonly HashSet<object> SkipColour = new(ReferenceEqualityComparer.Instance), SkipShadow = new(ReferenceEqualityComparer.Instance),
                                             NoCast = new(ReferenceEqualityComparer.Instance), SkipSet = new(ReferenceEqualityComparer.Instance);
    internal static bool SkipActive;
}

internal sealed partial class MeshRenderer
{
    private sealed class CensusItem
    {
        public SimObject? Owner; public string Lane = ""; public Matrix4x4 World; public Mesh Mesh = null!; public Material Mat = null!;
        public bool Casts; public object? Key; public InstancedMeshComponent? Imc; public SkinnedMeshComponent? Smc;
    }
    private bool _census;
    private readonly List<CensusItem> _cItems = new();
    private Matrix4x4 _cViewProj; private Vector3 _cCamPos, _cSunDir; private int _cVw, _cVh, _cParticles, _cPrims, _cBillboards;
    private readonly Matrix4x4[] _cCascVp = new Matrix4x4[CascadedShadowMap.MaxCascades];
    private readonly float[] _cCascTexel = new float[CascadedShadowMap.MaxCascades];
    private readonly bool[] _cCascRendered = new bool[CascadedShadowMap.MaxCascades];
    private int _cCascCount; private float _cShadowFar, _cFilterTexels;
    /// <summary>The census frame's world render finished: <see cref="FramePipeline"/> reads the depth and calls <see cref="CensusFinish"/>.</summary>
    internal bool CensusPending;

    private void CensusBegin()
    {
        _census = RenderCensus.Armed && SharedFrame == null && RecordStamp != 0 && !_collectingOverlay;
        if (!_census)
            return;
        RenderCensus.Armed = false;
        _cItems.Clear();
        _cParticles = _cPrims = _cBillboards = 0;
    }

    private void CensusAdd(SimObject o, string lane, in Matrix4x4 world, Mesh mesh, Material mat, bool casts, object? key, InstancedMeshComponent? imc = null, SkinnedMeshComponent? smc = null)
        => _cItems.Add(new CensusItem { Owner = o, Lane = lane, World = world, Mesh = mesh, Mat = mat, Casts = casts, Key = key, Imc = imc, Smc = smc });

    /// <summary>BDV_CENSUS_SKIP (measurement only): leave this component out of the frame (colour and shadows). Modes:
    /// <c>hidden</c> = hidden in colour and casting nothing useful (removing them changes no pixel: a lower bound of what
    /// occlusion culling saves), <c>hiddenall</c> = every hidden component (an upper bound: their shadow work goes too),
    /// <c>shadow</c> = components whose shadows land on nothing visible and that are not visible themselves.</summary>
    private static bool CensusSkips(object key) => RenderCensus.SkipActive && RenderCensus.SkipSet.Contains(key);

    private void CensusEndRender(Camera cam, WorldEnvironment env, int vw, int vh)
    {
        if (!_census)
            return;
        _census = false;
        CensusPending = true;
        _cViewProj = View(cam) * Projection(cam, vw, vh);
        _cCamPos = cam.Position;
        _cVw = vw;
        _cVh = vh;
        _cSunDir = Vector3.Normalize(env.Sun.Direction);
        _cParticles = _particleSystems.Count;
        _cPrims = _prims.Count;
        _cBillboards = _billboards.Count;
        _cCascCount = _csmCount;
        var sc = env.Shadows;
        _cShadowFar = _csmCount > 0 ? _csm!.Splits[_csmCount] : sc.MaxDistance;
        _cFilterTexels = (sc.Filter == ShadowFilter.Pcss ? MathF.Max(sc.MaxSoftnessTexels, sc.SoftnessTexels) : sc.SoftnessTexels) + 2f;
        for (int i = 0; i < _csmCount; i++)
        {
            _cCascVp[i] = _csm!.ViewProj[i];
            _cCascTexel[i] = _csm.Info[i].X;
            _cCascRendered[i] = _csm.RenderedFrame[i] == _frame;
        }
    }

    // ── analysis ──

    private sealed class HiZ
    {
        public readonly List<float[]> Max = new();
        public readonly List<(int w, int h)> Size = new();
        public HiZ(float[] depth, int w, int h)
        {
            Max.Add(depth);
            Size.Add((w, h));
            while (w > 1 || h > 1)
            {
                int nw = Math.Max(1, (w + 1) / 2), nh = Math.Max(1, (h + 1) / 2);
                var src = Max[^1];
                var dst = new float[nw * nh];
                for (int y = 0; y < nh; y++)
                    for (int x = 0; x < nw; x++)
                    {
                        float m = 0;
                        for (int dy = 0; dy < 2; dy++)
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int sx = Math.Min(w - 1, x * 2 + dx), sy = Math.Min(h - 1, y * 2 + dy);
                            m = MathF.Max(m, src[sy * w + sx]);
                        }
                        dst[y * nw + x] = m;
                    }
                Max.Add(dst);
                Size.Add((nw, nh));
                w = nw;
                h = nh;
            }
        }
        /// <summary>Max depth over the pixel rect [x0, x1] × [y0, y1] (inclusive), at the finest level whose texel span
        /// covers it with at most 16 × 16 texels (coarser texels only raise the max: conservative).</summary>
        public float MaxOver(int x0, int y0, int x1, int y1)
        {
            int lvl = 0;
            while (lvl < Max.Count - 1 && ((x1 >> lvl) - (x0 >> lvl) > 15 || (y1 >> lvl) - (y0 >> lvl) > 15))
                lvl++;
            var (w, h) = Size[lvl];
            var m = Max[lvl];
            float r = 0;
            for (int y = y0 >> lvl; y <= Math.Min(h - 1, y1 >> lvl); y++)
                for (int x = x0 >> lvl; x <= Math.Min(w - 1, x1 >> lvl); x++)
                    r = MathF.Max(r, m[y * w + x]);
            return r;
        }
    }

    /// <summary>Project world bounds: false when it crosses the near plane (treated as visible / big). Window depth with the
    /// engine's GL clip remap ((z/w + 1) / 2) and the render target's rows (bottom-up).</summary>
    private static bool ProjectRect(in Bounds b, in Matrix4x4 vp, int w, int h, out int x0, out int y0, out int x1, out int y1, out float zmin, out bool offscreen)
    {
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        zmin = float.MaxValue;
        x0 = y0 = 0;
        x1 = w - 1;
        y1 = h - 1;
        offscreen = false;
        for (int i = 0; i < 8; i++)
        {
            var p = new Vector3((i & 1) != 0 ? b.Max.X : b.Min.X, (i & 2) != 0 ? b.Max.Y : b.Min.Y, (i & 4) != 0 ? b.Max.Z : b.Min.Z);
            var c = Vector4.Transform(new Vector4(p, 1), vp);
            if (c.W <= 1e-4f)
            {
                zmin = 0;
                return false;
            }
            float nx = c.X / c.W, ny = c.Y / c.W, nz = c.Z / c.W;
            if (nz < 0f)
            {
                zmin = 0;
                return false;
            }   // in front of the near plane (System.Numerics: z/w in [0, 1])
            minX = MathF.Min(minX, nx);
            maxX = MathF.Max(maxX, nx);
            minY = MathF.Min(minY, ny);
            maxY = MathF.Max(maxY, ny);
            zmin = MathF.Min(zmin, (nz + 1f) * 0.5f);
        }
        if (maxX < -1 || minX > 1 || maxY < -1 || minY > 1)
        {
            offscreen = true;
            return true;
        }
        x0 = Math.Clamp((int)MathF.Floor((minX * 0.5f + 0.5f) * w), 0, w - 1);
        x1 = Math.Clamp((int)MathF.Floor((maxX * 0.5f + 0.5f) * w), 0, w - 1);
        y0 = Math.Clamp((int)MathF.Floor((minY * 0.5f + 0.5f) * h), 0, h - 1);
        y1 = Math.Clamp((int)MathF.Floor((maxY * 0.5f + 0.5f) * h), 0, h - 1);
        return true;
    }

    private static Bounds Swept(in Bounds b, Vector3 dir, float len, float grow)
    {
        var e = dir * len;
        var mn = Vector3.Min(b.Min, b.Min + e) - new Vector3(grow);
        var mx = Vector3.Max(b.Max, b.Max + e) + new Vector3(grow);
        return new Bounds(mn, mx);
    }

    private static string PathOf(SimObject? o)
    {
        var names = new List<string>();
        for (var p = o; p != null && p.Parent != null; p = p.Parent)
            names.Add(p.Name);
        names.Reverse();
        return string.Join("/", names.Take(6));
    }

    private static long TrisOf(Mesh m) => m.Primitive == Silk.NET.OpenGL.PrimitiveType.Triangles ? (m.Indexed ? m.IndexCount : m.VertexCount) / 3 * Math.Max(1, m.InstanceCount) : 0;

    /// <summary>After the census frame's world render: depth read back, every recorded draw tested; files written.</summary>
    internal void CensusFinish(Rhi.GpuTexture? depthTex)
    {
        CensusPending = false;
        try
        {
            CensusAnalyse(depthTex);
        }
        catch (Exception e) { Console.WriteLine("[census] failed: " + e); }
    }

    private void CensusAnalyse(Rhi.GpuTexture? depthTex)
    {
        if (depthTex == null || Gfx.Rhi is not { } rhi)
        {
            Console.WriteLine("[census] no depth texture");
            return;
        }
        if (depthTex.SampleCount > 1)
        {
            Console.WriteLine("[census] MSAA depth: not supported");
            return;
        }
        rhi.Flush();
        rhi.FinishPending();
        var raw = rhi.Device.ReadTexture(depthTex);
        int W = depthTex.Width, H = depthTex.Height;
        var depth = new float[W * H];
        Buffer.BlockCopy(raw, 0, depth, 0, Math.Min(raw.Length, depth.Length * 4));
        var hz = new HiZ(depth, W, H);
        var camF = new Frustum(_cViewProj);
        // the view frustum limited to the shadow distance (receivers beyond it get no sun shadow)
        var pr = _cViewProj;
        Directory.CreateDirectory(RenderCensus.OutDir);
        var rows = new StringBuilder();
        var cascF = new Frustum[_cCascCount];
        for (int c = 0; c < _cCascCount; c++)
            cascF[c] = new Frustum(_cCascVp[c]);
        // per-category accumulators: items, tris drawn, tris hidden, draws hidden, offscreen instance tris, shadow tris useless per cascade
        var cats = new Dictionary<string, double[]>();
        var lanes = new Dictionary<string, double[]>();
        const int K = 12;   // [items, inView, hidden, trisView, trisHidden, inst, instView, instHidden, casc0Tris, casc0Useless, casc1Tris, casc1Useless]
        double[] Acc(Dictionary<string, double[]> d, string k)
        {
            if (!d.TryGetValue(k, out var a))
                d[k] = a = new double[K];
            return a;
        }
        float sweep = MathF.Max(_cShadowFar * 2f, 200f);
        int hiddenKeys = 0, uselessKeys = 0;
        RenderCensus.SkipColour.Clear();
        RenderCensus.SkipShadow.Clear();
        RenderCensus.NoCast.Clear();
        RenderCensus.SkipSet.Clear();
        long pixTotal = 0;

        bool Hidden(in Bounds b, out int px, out bool inView)
        {
            px = 0;
            inView = camF.Intersects(b);
            if (!inView)
                return false;
            if (!ProjectRect(b, pr, W, H, out int x0, out int y0, out int x1, out int y1, out float zmin, out bool off))
            {
                px = W * H;
                return false;
            }
            if (off)
            {
                inView = false;
                return false;
            }
            px = (x1 - x0 + 1) * (y1 - y0 + 1);
            return hz.MaxOver(x0, y0, x1, y1) < zmin;
        }
        // shadow of b (in cascade c) can land on something visible?
        bool ShadowUseful(in Bounds b, int c)
        {
            var s = Swept(b, _cSunDir, sweep, _cCascTexel[c] * _cFilterTexels);
            if (!camF.Intersects(s))
                return false;
            if (!ProjectRect(s, pr, W, H, out int x0, out int y0, out int x1, out int y1, out float zmin, out bool off))
                return true;
            if (off)
                return false;
            // nearest point of the swept box beyond the shadow distance: nothing it shades is in range
            return !(hz.MaxOver(x0, y0, x1, y1) < zmin) && Vector3.Distance(s.ClosestPoint(_cCamPos), _cCamPos) <= _cShadowFar;
        }

        foreach (var it in _cItems)
        {
            string path = PathOf(it.Owner);
            var parts = path.Split('/');
            string cat = parts.Length >= 2 ? parts[0] + "/" + parts[1] : path;
            var a = Acc(cats, cat);
            var l = Acc(lanes, it.Lane);
            long tris = TrisOf(it.Mesh);
            bool transparent = it.Mat.IsTransparent;
            var sb = rows;
            if (it.Imc is { } c)
            {
                // per instance: world = local × owner
                int n = c.Count, sn = Math.Max(0, c.ShadowInstances);
                var lb = new Bounds(c.Mesh.BoundsMin, c.Mesh.BoundsMax);
                int iv = 0, ih = 0;
                long pix = 0;
                bool compView = !_cullingEnabled || !c.FrustumCulled || !c.HasBounds || camF.Intersects(c.WorldBounds);
                var cTris = new long[_cCascCount];
                var cUse = new long[_cCascCount];
                int nmax = Math.Max(n, sn);
                for (int i = 0; i < nmax; i++)
                {
                    var wb = Frustum.TransformBounds(lb, c.GetMatrixAt(i) * it.World);
                    if (i < n && compView)
                    {
                        bool h = Hidden(wb, out int px, out bool v);
                        if (v)
                        {
                            iv++;
                            pix += px;
                            if (h)
                                ih++;
                        }
                    }
                    if (i < sn && c.Material.CastShadows)
                        for (int k = 0; k < _cCascCount; k++)
                        {
                            if (!_cCascRendered[k] || !(c.HasBounds && cascF[k].Intersects(c.WorldBounds)))
                                continue;
                            if (i >= c.ShadowInstancesFor(k))
                                continue;
                            var sm = c.ShadowMeshFor(k);
                            long st = TrisOf(sm);
                            cTris[k] += st;
                            if (!ShadowUseful(wb, k))
                                cUse[k] += st;
                        }
                }
                a[0]++;
                l[0]++;
                if (compView && n > 0)
                {
                    a[1]++;
                    l[1]++;
                    a[3] += tris * n;
                    l[3] += tris * n;
                    a[4] += tris * ih;
                    l[4] += tris * ih;
                }
                a[5] += n;
                l[5] += n;
                a[6] += iv;
                l[6] += iv;
                a[7] += ih;
                l[7] += ih;
                for (int k = 0; k < Math.Min(2, _cCascCount); k++)
                {
                    a[8 + k * 2] += cTris[k];
                    a[9 + k * 2] += cUse[k];
                    l[8 + k * 2] += cTris[k];
                    l[9 + k * 2] += cUse[k];
                }
                pixTotal += pix;
                sb.Append(CultureInfo.InvariantCulture, $"{{\"path\":\"{Esc(path)}\",\"lane\":\"{it.Lane}\",\"mat\":\"{Esc(it.Mat.Name)}\",\"tris\":{tris},\"inst\":{n},\"drawnWhole\":{(compView && n > 0 ? 1 : 0)},\"instView\":{iv},\"instHidden\":{ih},\"px\":{pix},\"transparent\":{(transparent ? 1 : 0)},\"cutout\":{(it.Mat.EffectiveCutoff > 0 ? 1 : 0)},\"cascTris\":[{string.Join(",", cTris)}],\"cascUseless\":[{string.Join(",", cUse)}]}}\n");
                continue;
            }
            var wbx = Frustum.TransformBounds(new Bounds(it.Mesh.BoundsMin, it.Mesh.BoundsMax), it.World);
            if (it.Smc != null)
                wbx = wbx.Expanded(wbx.Size.Length() * 0.5f);
            bool culledAlways = !_cullingEnabled || !it.Mesh.FrustumCulled;
            bool hid = Hidden(wbx, out int pxi, out bool vis);
            if (culledAlways)
                vis = true;
            a[0]++;
            l[0]++;
            a[5]++;
            l[5]++;
            if (vis)
            {
                a[1]++;
                l[1]++;
                a[3] += tris;
                l[3] += tris;
                a[6]++;
                l[6]++;
                pixTotal += pxi;
                if (hid)
                {
                    a[2]++;
                    l[2]++;
                    a[4] += tris;
                    l[4] += tris;
                    a[7]++;
                    l[7]++;
                }
            }
            var casc = new int[_cCascCount];
            var useful = new int[_cCascCount];
            bool anyUseful = false, anyCast = false;
            if (it.Casts)
                for (int k = 0; k < _cCascCount; k++)
                {
                    if (!_cCascRendered[k] || !(culledAlways || cascF[k].Intersects(wbx)))
                        continue;
                    casc[k] = 1;
                    anyCast = true;
                    bool u = ShadowUseful(wbx, k);
                    useful[k] = u ? 1 : 0;
                    anyUseful |= u;
                    if (k < 2)
                    {
                        a[8 + k * 2] += tris;
                        l[8 + k * 2] += tris;
                        if (!u)
                        {
                            a[9 + k * 2] += tris;
                            l[9 + k * 2] += tris;
                        }
                    }
                }
            if (it.Key != null && vis && hid)
            {
                RenderCensus.SkipColour.Add(it.Key);
                hiddenKeys++;
            }
            if (it.Key != null && anyCast && !anyUseful && !(vis && !hid))
            {
                RenderCensus.SkipShadow.Add(it.Key);
                uselessKeys++;
            }
            if (it.Key != null && !anyCast)
                RenderCensus.NoCast.Add(it.Key);
            sb.Append(CultureInfo.InvariantCulture, $"{{\"path\":\"{Esc(path)}\",\"lane\":\"{it.Lane}\",\"mat\":\"{Esc(it.Mat.Name)}\",\"tris\":{tris},\"inView\":{(vis ? 1 : 0)},\"hidden\":{(hid ? 1 : 0)},\"px\":{pxi},\"transparent\":{(transparent ? 1 : 0)},\"cutout\":{(it.Mat.EffectiveCutoff > 0 ? 1 : 0)},\"casts\":{(it.Casts ? 1 : 0)},\"casc\":[{string.Join(",", casc)}],\"useful\":[{string.Join(",", useful)}],\"min\":[{wbx.Min.X:F1},{wbx.Min.Y:F1},{wbx.Min.Z:F1}],\"max\":[{wbx.Max.X:F1},{wbx.Max.Y:F1},{wbx.Max.Z:F1}]}}\n");
        }
        File.WriteAllText(Path.Combine(RenderCensus.OutDir, "census.jsonl"), rows.ToString());

        // summary
        var s = new StringBuilder();
        int sky = 0;
        foreach (var d in depth)
        if (d >= 1f)
            sky++;
        s.Append(CultureInfo.InvariantCulture, $"[census] frame {_frame}: {_cItems.Count} draw records, depth {W}x{H} (background {100.0 * sky / depth.Length:F1} %), particles {_cParticles}, prims {_cPrims}, billboards {_cBillboards}; cascades {_cCascCount} (rendered this frame: {string.Join(",", _cCascRendered.Take(_cCascCount).Select(b => b ? 1 : 0))}), shadow far {_cShadowFar:F0} m\n");
        s.Append($"[census] hidden components (skip set) {hiddenKeys}, casting into nothing {uselessKeys}\n");
        void Table(string title, Dictionary<string, double[]> d)
        {
            s.Append($"[census] {title,-36} {"items",6} {"inView",6} {"hidden",6} {"trisView",10} {"trisHid",10} {"hid%",5} {"inst",8} {"instV",7} {"instH",7} {"c0Tris",10} {"c0Usel",10} {"c1Tris",10} {"c1Usel",10}\n");
            double[] tot = new double[K];
            foreach (var (k, a) in d.OrderByDescending(kv => kv.Value[3] + kv.Value[8] + kv.Value[10]))
            {
                for (int i = 0; i < K; i++)
                    tot[i] += a[i];
                s.Append(CultureInfo.InvariantCulture, $"[census] {Trunc(k, 36),-36} {a[0],6:F0} {a[1],6:F0} {a[2],6:F0} {a[3],10:F0} {a[4],10:F0} {(a[3] > 0 ? 100 * a[4] / a[3] : 0),5:F1} {a[5],8:F0} {a[6],7:F0} {a[7],7:F0} {a[8],10:F0} {a[9],10:F0} {a[10],10:F0} {a[11],10:F0}\n");
            }
            s.Append(CultureInfo.InvariantCulture, $"[census] {"TOTAL",-36} {tot[0],6:F0} {tot[1],6:F0} {tot[2],6:F0} {tot[3],10:F0} {tot[4],10:F0} {(tot[3] > 0 ? 100 * tot[4] / tot[3] : 0),5:F1} {tot[5],8:F0} {tot[6],7:F0} {tot[7],7:F0} {tot[8],10:F0} {tot[9],10:F0} {tot[10],10:F0} {tot[11],10:F0}\n");
        }
        Table("lane", lanes);
        Table("category (first two levels)", cats);
        RenderCensus.Summary = s.ToString();
        File.WriteAllText(Path.Combine(RenderCensus.OutDir, "census_summary.txt"), s.ToString());
        // the depth as an image (near = bright) for the record
        var img = new byte[W * H * 4];
        for (int i = 0; i < depth.Length; i++)
        {
            float d = depth[i];
            byte v = d >= 1f ? (byte)0 : (byte)Math.Clamp(255 * MathF.Pow(1 - (d - 0.5f) * 2f, 0.05f), 0, 255);
            img[i * 4] = img[i * 4 + 1] = img[i * 4 + 2] = v;
            img[i * 4 + 3] = 255;
        }
        Dev.FrameCapture.WritePng(Path.Combine(RenderCensus.OutDir, "census_depth.png"), img, W, H, true);
        switch (RenderCensus.Skip)
        {
            case "hidden":
                foreach (var k in RenderCensus.SkipColour)
                if (RenderCensus.SkipShadow.Contains(k) || RenderCensus.NoCast.Contains(k))
                    RenderCensus.SkipSet.Add(k);
                break;
            case "hiddenall":
                RenderCensus.SkipSet.UnionWith(RenderCensus.SkipColour);
                break;
            case "shadow":
                RenderCensus.SkipSet.UnionWith(RenderCensus.SkipShadow);
                break;
        }
        RenderCensus.SkipActive = RenderCensus.SkipSet.Count > 0;
        if (RenderCensus.SkipActive)
            Console.WriteLine($"[census] skipping {RenderCensus.SkipSet.Count} components from now on ({RenderCensus.Skip})");
        Console.WriteLine(RenderCensus.Summary);
    }

    /// <summary>[malleus-perf2] BDV_GPUTIME=3: an instanced component's lane label — its owner's path (two levels) and
    /// material (the same strings every frame: interned per component).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<InstancedMeshComponent, string> _laneLabels = new();
    private static string CensusLabel(InstancedMeshComponent c)
    {
        if (_laneLabels.TryGetValue(c, out var l))
            return l;
        var p = PathOf(c.Owner).Split('/');
        l = (p.Length >= 2 ? p[0] + "/" + p[1] : string.Join("/", p)) + " [" + c.Material.Name + "]";
        _laneLabels.AddOrUpdate(c, l);
        return l;
    }

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
