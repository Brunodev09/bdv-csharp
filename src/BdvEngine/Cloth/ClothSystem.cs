// [wyrdmark-cloth] Steps every loaded ClothComponent once per frame: after the game's update and the scene's animators,
// before rendering (EngineFrame.End). Main thread: the wind, LOD (distance, view, visibility), anchor + collider poses;
// job workers: the solves and vertex writes; main thread: the uploads. GPU-batched cloths go to ClothGpu instead.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine;

/// <summary>[wyrdmark-cloth] What the cloth system did this frame.</summary>
public struct ClothSystemStats
{
    /// <summary>Cloths loaded / stepped on the CPU / on the GPU / frozen (far, hidden, off-screen) / asleep.</summary>
    public int Cloths, Cpu, Gpu, Frozen, Sleeping;
    /// <summary>Main-thread wall time of the whole cloth frame (gather + jobs + uploads), ms.</summary>
    public double MainMs;
    /// <summary>Sum of the per-cloth solve times on every thread (the CPU the cloth cost), ms.</summary>
    public double SolveMs;
    /// <summary>Particles simulated this frame.</summary>
    public int Particles;
    /// <summary>GPU time of the cloth batch's dispatches (ms, mean; while <see cref="ClothGpu.TimeGpu"/>).</summary>
    public double GpuMs;
    /// <summary>Bytes the main thread allocated in the cloth frame (0 in the steady state), and of those in the GPU batch's
    /// submission (the RHI's compute pass / upload calls included).</summary>
    public long AllocBytes, AllocGpuBytes;
    public override readonly string ToString() => FormattableString.Invariant($"cloth: {Cloths} ({Cpu} cpu, {Gpu} gpu, {Frozen} frozen, {Sleeping} asleep), {Particles} particles, main {MainMs:F3} ms, solve {SolveMs:F3} ms, gpu {GpuMs:F3} ms, alloc {AllocBytes} B (gpu batch {AllocGpuBytes} B)");
}

/// <summary>
/// [wyrdmark-cloth] The engine's cloth scheduler (docs/native/cloth.md). Automatic: every loaded <see cref="ClothComponent"/>
/// is stepped once per frame by the time the game clock advanced (paused game = still cloth). It also steps
/// <see cref="WindField.Default"/> unless <see cref="StepWind"/> is off (a game whose weather owns the wind).
/// </summary>
public static class ClothSystem
{
    private static readonly List<ClothComponent> _all = new();
    private static ClothComponent[] _cpu = new ClothComponent[16];
    private static Matrix4x4[] _inv = new Matrix4x4[16];
    private static int _cpuCount;
    private static readonly Dictionary<SimObject, Matrix4x4> _fresh = new(ReferenceEqualityComparer.Instance);
    private static bool _hooked;
    private static double _lastTotal = double.NaN;
    private static float _stepDt;
    private static readonly Action<int, int> _body = Body;

    /// <summary>Step automatically at the end of every frame's update (default). Off: call <see cref="Step"/> yourself (a game
    /// with its own order: after its animation, before its render).</summary>
    public static bool AutoStep = true;
    /// <summary>Advance <see cref="WindField.Default"/> each frame (around the camera). Off when the game's weather steps it.</summary>
    public static bool StepWind = true;
    /// <summary>The camera LOD distances and the off-screen test use (null = the running engine's world camera).</summary>
    public static Camera? Camera;
    /// <summary>Solve the CPU cloths on the job workers (false = serially on the main thread).</summary>
    public static bool Parallel = true;
    /// <summary>Cloths on the GPU batch when compute exists (<see cref="ClothDevice.Auto"/> cloths). Default on.</summary>
    public static bool UseGpu = true;
    public static ClothSystemStats Stats;
    /// <summary>Loaded cloths.</summary>
    public static IReadOnlyList<ClothComponent> All => _all;

    internal static void Register(ClothComponent c)
    {
        if (!_hooked)
        {
            _hooked = true;
            EngineFrame.End += OnFrameEnd;
        }
        if (!_all.Contains(c))
            _all.Add(c);
    }
    internal static void Unregister(ClothComponent c)
    {
        _all.Remove(c);
        ClothGpu.Remove(c, backToCpu: false);
    }

    private static void OnFrameEnd()
    {
        if (!AutoStep)
            return;
        double t = Time.Total;
        if (double.IsNaN(_lastTotal))
        {
            _lastTotal = t;
            Step(1f / 60f);
            return;
        }
        double dt = t - _lastTotal;
        _lastTotal = t;
        if (dt <= 0)
            return;   // paused
        Step((float)dt);
    }

    /// <summary>Step every loaded cloth by <paramref name="dt"/> (main thread). Called automatically unless <see cref="AutoStep"/>
    /// is off.</summary>
    public static void Step(float dt)
    {
        long t0 = Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread();
        var cam = Camera ?? Engine.Current?.World.Camera;
        var camPos = cam?.Position ?? Vector3.Zero;
        if (StepWind)
            WindField.Default.Step(dt, camPos);
        if (WindShader.Installed)
            WindShader.Push(WindField.Default, camPos);
        _fresh.Clear();
        Frustum? fr = null;
        if (cam != null && Gfx.WindowWidth > 0 && Gfx.WindowHeight > 0)
            fr = new Frustum(cam.ViewMatrix * cam.GetProjection(Gfx.WindowWidth, Gfx.WindowHeight));
        var st = new ClothSystemStats { Cloths = _all.Count };
        _cpuCount = 0;
        bool gpuOn = UseGpu && ClothGpu.Available;
        for (int i = 0; i < _all.Count; i++)
        {
            var c = _all[i];
            if (!c.Simulate || c.Owner == null)
                continue;
            c._frame++;
            // LOD: hidden → frozen; far → frozen; off-screen → frozen; then by distance
            var anchor = c.Anchors[0] ?? c.Owner;
            var aw = FreshWorldCached(anchor).Translation;
            float d = cam != null ? Vector3.Distance(aw, camPos) : 0;
            int lod = d < c.NearDistance ? 0 : d < c.MidDistance ? 1 : d < c.FarDistance ? 2 : 3;
            if (!VisibleInTree(c.Owner))
                lod = 3;
            else if (lod < 3 && c.FreezeOffscreen && fr is { } f && c.Sim.IsPlaced)
            {
                var pad = new Vector3(0.75f);
                var mn = Vector3.Min(c._lastWorldMin, aw) - pad;
                var mx = Vector3.Max(c._lastWorldMax, aw) + pad;
                if (!f.Intersects(new Bounds(mn, mx)))
                    lod = 3;
            }
            c.Lod = lod;
            c.Gather();
            if (lod == 3)
                st.Frozen++;
            bool gpu = gpuOn && c.Device != ClothDevice.Cpu && (c.Device == ClothDevice.Gpu || ClothGpu.Accepts(c));
            if (gpu)
            {
                ClothGpu.Queue(c, dt);
                continue;
            }   // (every LOD: the batch carries frozen ones itself)
            if (c._gpuSlot >= 0)
                ClothGpu.Remove(c);
            if (_cpuCount == _cpu.Length)
            {
                Array.Resize(ref _cpu, _cpu.Length * 2);
                Array.Resize(ref _inv, _inv.Length * 2);
            }
            Matrix4x4.Invert(FreshWorldCached(c.Owner), out _inv[_cpuCount]);
            _cpu[_cpuCount++] = c;
        }
        // solve (workers): each cloth is independent — one chunk per cloth (64 "items" each so Jobs.For goes parallel)
        _stepDt = dt;
        if (Parallel && _cpuCount > 1)
            Jobs.For(_cpuCount * 64, 64, _body);
        else
            _body(0, _cpuCount * 64);
        for (int i = 0; i < _cpuCount; i++)
        {
            var c = _cpu[i];
            c.Upload();
            st.SolveMs += c.Stats.Ms;
            if (c.Lod < 3)
            {
                st.Cpu++;
                st.Particles += c.OnCoarse ? c.Asset.Coarse!.ParticleCount : c.Asset.ParticleCount;
            }
            if (c.Stats.Slept)
                st.Sleeping++;
            _cpu[i] = null!;
        }
        long ag = GC.GetAllocatedBytesForCurrentThread();
        ClothGpu.Run(dt, ref st);
        st.AllocGpuBytes = GC.GetAllocatedBytesForCurrentThread() - ag;
        st.MainMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        st.AllocBytes = GC.GetAllocatedBytesForCurrentThread() - a0;
        Stats = st;
    }

    private static void Body(int i0, int i1)
    {
        for (int k = i0 / 64; k < (i1 + 63) / 64 && k < _cpuCount; k++)
            _cpu[k].StepAndWrite(_stepDt, _inv[k]);
    }

    private static bool VisibleInTree(SimObject n)
    {
        for (var p = n; p != null; p = p.Parent)
        if (!p.Visible)
            return false;
        return true;
    }

    /// <summary>A node's world matrix computed now from the local transforms up its parent chain (exact this frame, whatever
    /// order the scene's update walk and the animators ran in).</summary>
    public static Matrix4x4 FreshWorld(SimObject n)
    {
        var m = n.Transform.GetMatrix();
        return n.Parent != null ? m * FreshWorld(n.Parent) : m;
    }
    /// <summary><see cref="FreshWorld"/> memoised for this cloth frame (main thread).</summary>
    internal static Matrix4x4 FreshWorldCached(SimObject n)
    {
        if (_fresh.TryGetValue(n, out var m))
            return m;
        m = n.Transform.GetMatrix();
        if (n.Parent != null)
            m *= FreshWorldCached(n.Parent);
        _fresh[n] = m;
        return m;
    }
}
