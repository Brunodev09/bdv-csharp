using System.Diagnostics;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [pipeline] The frame graph (docs/native/pipeline.md).
//
// Each frame the pipeline DECLARES its passes and the textures they read and write; the graph then
//   1. culls passes nothing observable depends on (a bloom whose result no effect samples, a grab nobody reads),
//   2. computes every transient texture's lifetime (first … last live pass touching it),
//   3. assigns physical GPU textures from a pool: a transient takes a free physical texture of the same description whose
//      previous holder is dead by then (memory aliasing — the bloom's half-resolution scratch can be the bright-pass
//      target's memory, a grab can live where a dead blur was), creating one only when none is free,
//   4. runs the live passes in order (raster passes through Gfx.Ctx on both backends; compute passes on WebGPU), timing
//      each one (CPU always, GPU when Stats.GpuTiming is on).
// Physical textures unused for a while are released, so a resize or a quality change doesn't leak.
// Steady state allocates nothing: declarations go into arrays reused frame to frame, passes are long-lived objects.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Texel format of a frame-graph texture.</summary>
public enum RgFormat
{
    Rgba8, Rgba16f, Rgba32f, R16f, R32f, Rg16f, Depth24, Depth32f
}

/// <summary>Description of a frame-graph texture. Two transients alias the same memory only when their descriptions are equal.</summary>
public struct RgTextureDesc : IEquatable<RgTextureDesc>
{
    public int Width, Height;
    public RgFormat Format;
    /// <summary>MSAA samples (1 = a sampleable texture; &gt; 1 = a multisampled render target, resolved by a resolve pass).</summary>
    public int Samples;
    /// <summary>[webgpu] Written by compute passes (storage usage).</summary>
    public bool Storage;
    /// <summary>Nearest filtering instead of linear.</summary>
    public bool Nearest;

    public RgTextureDesc(int w, int h, RgFormat f, int samples = 1, bool storage = false)
    {
        Width = Math.Max(1, w);
        Height = Math.Max(1, h);
        Format = f;
        Samples = Math.Max(1, samples);
        Storage = storage;
        Nearest = false;
    }

    public readonly bool IsDepth => Format is RgFormat.Depth24 or RgFormat.Depth32f;
    public readonly int BytesPerTexel => Format switch
    {
        RgFormat.Rgba8 => 4,
        RgFormat.Rgba16f => 8,
        RgFormat.Rgba32f => 16,
        RgFormat.R16f => 2,
        RgFormat.R32f => 4,
        RgFormat.Rg16f => 4,
        RgFormat.Depth24 => 4,
        _ => 4,
    };
    public readonly long Bytes => (long)Width * Height * BytesPerTexel * Samples;
    public readonly bool Equals(RgTextureDesc o) => Width == o.Width && Height == o.Height && Format == o.Format && Samples == o.Samples && Storage == o.Storage && Nearest == o.Nearest;
    public override readonly bool Equals(object? o) => o is RgTextureDesc d && Equals(d);
    public override readonly int GetHashCode() => HashCode.Combine(Width, Height, Format, Samples, Storage, Nearest);
}

/// <summary>A texture handle inside one frame's graph (valid until the frame's <c>Execute</c> returns).</summary>
public readonly struct RgTexture
{
    internal readonly int Id;
    internal RgTexture(int id)
    {
        Id = id;
    }
    public bool IsValid => Id > 0;
    public static readonly RgTexture None = default;
}

/// <summary>What a pass does (for the stats and for backend checks).</summary>
public enum RgPassKind
{
    Raster, Compute, Transfer
}

/// <summary>A pass of the frame graph: long-lived, declared again every frame it runs.</summary>
public abstract class RgPass
{
    protected RgPass(string name, RgPassKind kind = RgPassKind.Raster)
    {
        Name = name;
        Kind = kind;
    }
    public string Name
    {
        get; set;
    }
    public RgPassKind Kind
    {
        get; set;
    }
    /// <summary>Declare reads / writes for this frame (called by <see cref="RenderGraph.Add"/>).</summary>
    protected internal abstract void Setup(RgBuilder b);
    /// <summary>Record the pass. Only called when the pass survived culling.</summary>
    protected internal abstract void Execute(RgContext ctx);

    // stats (last executed frame)
    internal GpuTimer? Timer;
    internal double CpuMs;
    internal int LastFrame;
}

/// <summary>A pass from two delegates (cached by the caller: no closure per frame).</summary>
public sealed class RgLambdaPass : RgPass
{
    public Action<RgBuilder>? OnSetup;
    public Action<RgContext>? OnExecute;
    public RgLambdaPass(string name, RgPassKind kind = RgPassKind.Raster) : base(name, kind) { }
    protected internal override void Setup(RgBuilder b) => OnSetup?.Invoke(b);
    protected internal override void Execute(RgContext ctx) => OnExecute?.Invoke(ctx);
}

/// <summary>Declares a pass's resources (handed to <see cref="RgPass.Setup"/>).</summary>
public readonly struct RgBuilder
{
    private readonly RenderGraph _g;
    private readonly int _pass;
    internal RgBuilder(RenderGraph g, int pass)
    {
        _g = g;
        _pass = pass;
    }
    /// <summary>A new transient texture of this frame (the pass writes it).</summary>
    public RgTexture Create(string name, in RgTextureDesc desc)
    {
        var t = _g.CreateTransient(name, desc);
        _g.Use(_pass, t.Id, write: true);
        return t;
    }
    public RgTexture Read(RgTexture t)
    {
        if (t.IsValid)
            _g.Use(_pass, t.Id, write: false);
        return t;
    }
    public RgTexture Write(RgTexture t)
    {
        if (t.IsValid)
            _g.Use(_pass, t.Id, write: true);
        return t;
    }
    /// <summary>Read and write (draw over / blend into).</summary>
    public RgTexture ReadWrite(RgTexture t)
    {
        if (t.IsValid)
        {
            _g.Use(_pass, t.Id, write: false);
            _g.Use(_pass, t.Id, write: true);
        }
        return t;
    }
    /// <summary>Keep the pass even when nothing reads what it writes (it draws into something outside the graph).</summary>
    public void SideEffect() => _g.MarkSideEffect(_pass);
    public RgTextureDesc Desc(RgTexture t) => _g.DescOf(t);
}

/// <summary>A pass's view of the graph while it records (handed to <see cref="RgPass.Execute"/>).</summary>
public sealed class RgContext
{
    private readonly RenderGraph _g;
    internal RgContext(RenderGraph g)
    {
        _g = g;
    }
    /// <summary>The GL texture (or renderbuffer, for multisampled targets) name behind a handle.</summary>
    public uint Gl(RgTexture t) => _g.PhysicalName(t);
    public RgTextureDesc Desc(RgTexture t) => _g.DescOf(t);
    /// <summary>Bind <paramref name="color"/> (+ <paramref name="depth"/>) as the draw framebuffer and set the viewport to its size.
    /// The backbuffer handle binds the default framebuffer.</summary>
    public void BindTarget(RgTexture color, RgTexture depth = default) => _g.BindTarget(color, depth);
    /// <summary>[webgpu] The GPU texture behind a handle (compute passes).</summary>
    public Rhi.GpuTexture? GpuTexture(RgTexture t) => Gfx.Rhi?.TextureOf(_g.PhysicalName(t));
    public RenderGraph Graph => _g;
    /// <summary>Run <paramref name="pass"/> over the whole of <paramref name="target"/> (its graph textures set with
    /// <see cref="FullscreenPass.SetTexture(string, RgContext, RgTexture)"/>).</summary>
    public void Draw(FullscreenPass pass, RgTexture target)
    {
        var d = _g.DescOf(target);
        uint fbo = _g.FramebufferOf(target, RgTexture.None);
        pass.DrawInto(fbo, d.Width, d.Height);
    }
}

/// <summary>The frame graph: declare passes (<see cref="Add"/>), then <see cref="Execute"/>.</summary>
public sealed class RenderGraph : IDisposable
{
    private sealed class Res
    {
        public string Name = "";
        public RgTextureDesc Desc;
        public bool Imported, Backbuffer;
        public uint ImportedName;
        public bool ImportedIsRb;
        public int First, Last;
        public Phys? Phys;
    }

    private sealed class Phys
    {
        public RgTextureDesc Desc;
        public uint Name;
        public bool Renderbuffer;
        public int FreeAfter;      // pass index after which it is free this frame (-1 = free)
        public int LastFrame;
        public string Label = "";
    }

    private struct PassRec
    {
        public RgPass Pass; public int UseStart, UseCount; public bool SideEffect, Live;
    }
    private struct UseRec
    {
        public int Res; public bool Write;
    }

    private readonly GfxContext _gl = Gfx.Ctx;
    private Res[] _res = new Res[64];
    private int _resCount;
    private PassRec[] _passes = new PassRec[64];
    private int _passCount;
    private UseRec[] _uses = new UseRec[256];
    private int _useCount;
    private readonly List<Phys> _pool = new();
    private readonly Dictionary<(uint c, bool crb, uint d, bool drb), uint> _fbos = new();
    private readonly List<(uint c, bool crb, uint d, bool drb)> _deadFbos = new();
    private int _frame;
    private bool[] _needed = new bool[64];
    private readonly RgContext _ctx;

    public RenderGraph()
    {
        _ctx = new RgContext(this);
        for (int i = 0; i < _res.Length; i++)
            _res[i] = new Res();
    }

    internal static readonly bool AllocProbe = Environment.GetEnvironmentVariable("BDV_PIPE_ALLOC") == "1";

    /// <summary>Measure each pass's GPU time (GL timer queries / WebGPU pass timestamps). Off: CPU times only.</summary>
    public bool GpuTiming;

    /// <summary>Bytes held by the pool's physical textures (after the last <see cref="Execute"/>).</summary>
    public long PoolBytes
    {
        get; private set;
    }
    /// <summary>Bytes the frame's transients would need without aliasing (each its own texture).</summary>
    public long UnaliasedBytes
    {
        get; private set;
    }
    /// <summary>Physical textures in the pool.</summary>
    public int PoolCount => _pool.Count;
    /// <summary>Passes declared / executed last frame.</summary>
    public int DeclaredPasses
    {
        get; private set;
    }
    public int ExecutedPasses
    {
        get; private set;
    }

    /// <summary>Start a frame's declarations.</summary>
    public void Begin()
    {
        _frame++;
        for (int i = 1; i < _resCount; i++)
        {
            var r = _res[i];
            r.Phys = null;
            r.Imported = r.Backbuffer = false;
        }
        _resCount = 1;   // id 0 = none
        _passCount = 0;
        _useCount = 0;
    }

    /// <summary>An existing texture (not owned by the graph): a material-visible grab, a render texture.</summary>
    public RgTexture Import(string name, uint glName, in RgTextureDesc desc, bool renderbuffer = false)
    {
        var r = Alloc(name, desc);
        r.Imported = true;
        r.ImportedName = glName;
        r.ImportedIsRb = renderbuffer;
        return new RgTexture(_resCount - 1);
    }

    /// <summary>The default framebuffer (window or capture target) of size <paramref name="w"/> × <paramref name="h"/>.</summary>
    public RgTexture ImportBackbuffer(int w, int h)
    {
        var r = Alloc("backbuffer", new RgTextureDesc(w, h, RgFormat.Rgba8));
        r.Imported = true;
        r.Backbuffer = true;
        return new RgTexture(_resCount - 1);
    }

    /// <summary>Declare <paramref name="pass"/> for this frame (its <see cref="RgPass.Setup"/> runs now).</summary>
    public void Add(RgPass pass)
    {
        if (_passCount == _passes.Length)
            Array.Resize(ref _passes, _passes.Length * 2);
        int i = _passCount++;
        _passes[i] = new PassRec { Pass = pass, UseStart = _useCount };
        pass.Setup(new RgBuilder(this, i));
        _passes[i].UseCount = _useCount - _passes[i].UseStart;
    }

    internal RgTexture CreateTransient(string name, in RgTextureDesc d)
    {
        Alloc(name, d);
        return new RgTexture(_resCount - 1);
    }

    private Res Alloc(string name, in RgTextureDesc d)
    {
        if (_resCount == _res.Length)
        {
            int n = _res.Length;
            Array.Resize(ref _res, n * 2);
            for (int i = n; i < _res.Length; i++)
                _res[i] = new Res();
        }
        var r = _res[_resCount++];
        r.Name = name;
        r.Desc = d;
        r.Imported = r.Backbuffer = false;
        r.ImportedName = 0;
        r.Phys = null;
        r.First = int.MaxValue;
        r.Last = -1;
        return r;
    }

    internal void Use(int pass, int res, bool write)
    {
        if (_useCount == _uses.Length)
            Array.Resize(ref _uses, _uses.Length * 2);
        _uses[_useCount++] = new UseRec { Res = res, Write = write };
    }

    internal void MarkSideEffect(int pass) => _passes[pass].SideEffect = true;
    internal RgTextureDesc DescOf(RgTexture t) => t.Id > 0 && t.Id < _resCount ? _res[t.Id].Desc : default;

    /// <summary>Cull, allocate, run. Every handle of this frame is invalid afterwards.</summary>
    public void Execute()
    {
        DeclaredPasses = _passCount;
        // ── 1. cull: walk backwards; a pass lives when it has a side effect or writes something a live pass reads
        if (_needed.Length < _resCount)
            _needed = new bool[_resCount * 2];
        Array.Clear(_needed, 0, _resCount);
        for (int i = 1; i < _resCount; i++)
        if (_res[i].Backbuffer)
            _needed[i] = true;
        for (int p = _passCount - 1; p >= 0; p--)
        {
            ref var pr = ref _passes[p];
            bool live = pr.SideEffect;
            for (int u = pr.UseStart; u < pr.UseStart + pr.UseCount && !live; u++)
                if (_uses[u].Write && (_needed[_uses[u].Res] || _res[_uses[u].Res].Imported))
                    live = true;
            pr.Live = live;
            if (!live)
                continue;
            for (int u = pr.UseStart; u < pr.UseStart + pr.UseCount; u++)
                if (!_uses[u].Write)
                    _needed[_uses[u].Res] = true;
        }
        // ── 2. lifetimes over live passes
        for (int i = 1; i < _resCount; i++)
        {
            _res[i].First = int.MaxValue;
            _res[i].Last = -1;
        }
        long unaliased = 0;
        for (int p = 0; p < _passCount; p++)
        {
            if (!_passes[p].Live)
                continue;
            for (int u = _passes[p].UseStart; u < _passes[p].UseStart + _passes[p].UseCount; u++)
            {
                var r = _res[_uses[u].Res];
                if (p < r.First)
                    r.First = p;
                if (p > r.Last)
                    r.Last = p;
            }
        }
        foreach (var ph in _pool)
            ph.FreeAfter = -1;
        // ── 3+4. allocate as passes begin, release as lifetimes end, run
        int executed = 0;
        bool timing = GpuTiming;
        for (int p = 0; p < _passCount; p++)
        {
            ref var pr = ref _passes[p];
            if (!pr.Live)
                continue;
            for (int u = pr.UseStart; u < pr.UseStart + pr.UseCount; u++)
            {
                var r = _res[_uses[u].Res];
                if (r.Imported || r.Phys != null || r.First != p)
                    continue;
                r.Phys = Acquire(r.Desc, p, r.Last, r.Name);
                unaliased += r.Desc.Bytes;
            }
            var pass = pr.Pass;
            long t0 = Stopwatch.GetTimestamp();
            if (Rhi.RhiGl.PassLabels)
                Gfx.Rhi?.SetPassLabel(pass.Name);   // [malleus-perf2] BDV_GPU_PASSES
            if (timing)
                (pass.Timer ??= new GpuTimer(30)).Begin();
            long a0 = AllocProbe ? GC.GetAllocatedBytesForCurrentThread() : 0;
            pass.Execute(_ctx);
            if (AllocProbe)
            {
                long da = GC.GetAllocatedBytesForCurrentThread() - a0;
                if (da > 0)
                    Console.WriteLine($"[alloc] {pass.Name}: {da} B");
            }
            if (timing)
                pass.Timer!.End();
            pass.CpuMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            pass.LastFrame = _frame;
            executed++;
        }
        ExecutedPasses = executed;
        UnaliasedBytes = unaliased;
        Trim();
        long bytes = 0;
        foreach (var ph in _pool)
            bytes += ph.Desc.Bytes;
        PoolBytes = bytes;
        Gfx.Ctx.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
    }

    /// <summary>The passes of the last frame (live ones have <c>LastFrame</c> = the frame): name, kind, CPU ms, GPU ms.</summary>
    public void ForEachPass(Action<RgPass, bool> f)
    {
        for (int p = 0; p < _passCount; p++)
            f(_passes[p].Pass, _passes[p].Live);
    }

    private Phys Acquire(in RgTextureDesc d, int pass, int lastUse, string label)
    {
        foreach (var ph in _pool)
        {
            if (!ph.Desc.Equals(d))
                continue;
            if (ph.LastFrame == _frame && ph.FreeAfter >= pass)
                continue;   // its holder still lives at this pass
            ph.FreeAfter = lastUse;
            ph.LastFrame = _frame;
            ph.Label = label;
            return ph;
        }
        var n = CreatePhysical(d, label);
        n.FreeAfter = lastUse;
        n.LastFrame = _frame;
        _pool.Add(n);
        return n;
    }

    private unsafe Phys CreatePhysical(in RgTextureDesc d, string label)
    {
        var gl = _gl;
        var ph = new Phys { Desc = d, Label = label };
        var (ifmt, pfmt, ptype) = Formats(d.Format);
        if (d.Samples > 1)
        {
            ph.Renderbuffer = true;
            ph.Name = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, ph.Name);
            gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)d.Samples, ifmt, (uint)d.Width, (uint)d.Height);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
            return ph;
        }
        ph.Name = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, ph.Name);
        gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)d.Width, (uint)d.Height, 0, pfmt, ptype, (void*)0);
        int f = d.Nearest || d.IsDepth ? (int)TextureMinFilter.Nearest : (int)TextureMinFilter.Linear;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        if (d.IsDepth)
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        if (d.Storage && Gfx.Rhi is { } rhi)
            rhi.AddStorageUsage(ph.Name);
        FullscreenPass.ForgetBindings();
        return ph;
    }

    internal static (InternalFormat, PixelFormat, PixelType) Formats(RgFormat f) => f switch
    {
        RgFormat.Rgba8 => (InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte),
        RgFormat.Rgba32f => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float),
        RgFormat.R16f => (InternalFormat.R16f, PixelFormat.Red, PixelType.HalfFloat),
        RgFormat.R32f => (InternalFormat.R32f, PixelFormat.Red, PixelType.Float),
        RgFormat.Rg16f => (InternalFormat.RG16f, PixelFormat.RG, PixelType.HalfFloat),
        RgFormat.Depth24 => (InternalFormat.DepthComponent24, PixelFormat.DepthComponent, PixelType.UnsignedInt),
        RgFormat.Depth32f => (InternalFormat.DepthComponent32f, PixelFormat.DepthComponent, PixelType.Float),
        _ => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat),
    };

    /// <summary>Release physical textures no frame has used for a while (resizes, quality changes).</summary>
    private void Trim()
    {
        for (int i = _pool.Count - 1; i >= 0; i--)
        {
            var ph = _pool[i];
            if (_frame - ph.LastFrame < 8)
                continue;
            Destroy(ph);
            _pool.RemoveAt(i);
        }
    }

    private void Destroy(Phys ph)
    {
        _deadFbos.Clear();
        foreach (var k in _fbos.Keys)
            if ((k.c == ph.Name && k.crb == ph.Renderbuffer) || (k.d == ph.Name && k.drb == ph.Renderbuffer))
                _deadFbos.Add(k);
        foreach (var k in _deadFbos)
        {
            _gl.DeleteFramebuffer(_fbos[k]);
            _fbos.Remove(k);
        }
        if (ph.Renderbuffer)
            _gl.DeleteRenderbuffer(ph.Name);
        else
            _gl.DeleteTexture(ph.Name);
        ph.Name = 0;
    }

    internal uint PhysicalName(RgTexture t)
    {
        if (t.Id <= 0 || t.Id >= _resCount)
            return 0;
        var r = _res[t.Id];
        return r.Imported ? r.ImportedName : r.Phys?.Name ?? 0;
    }

    private bool IsRb(Res r) => r.Imported ? r.ImportedIsRb : r.Phys?.Renderbuffer ?? false;

    internal void BindTarget(RgTexture color, RgTexture depth)
    {
        var gl = _gl;
        if (color.IsValid && _res[color.Id].Backbuffer)
        {
            var bb = _res[color.Id].Desc;
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
            gl.Viewport(0, 0, (uint)bb.Width, (uint)bb.Height);
            return;
        }
        var cr = color.IsValid ? _res[color.Id] : null;
        var dr = depth.IsValid ? _res[depth.Id] : null;
        uint cn = cr != null ? PhysicalName(color) : 0, dn = dr != null ? PhysicalName(depth) : 0;
        bool crb = cr != null && IsRb(cr), drb = dr != null && IsRb(dr);
        var key = (cn, crb, dn, drb);
        if (!_fbos.TryGetValue(key, out uint fbo))
        {
            fbo = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
            if (cn != 0)
            {
                if (crb)
                    gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, cn);
                else
                    gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, cn, 0);
            }
            else
                gl.DrawBuffer(DrawBufferMode.None);
            if (dn != 0)
            {
                if (drb)
                    gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, dn);
                else
                    gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, dn, 0);
            }
            var st = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (st != GLEnum.FramebufferComplete)
                Console.Error.WriteLine($"[pipeline] framebuffer incomplete ({st}): {cr?.Name} / {dr?.Name}");
            _fbos[key] = fbo;
        }
        else
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        var d = (cr ?? dr)!.Desc;
        gl.Viewport(0, 0, (uint)d.Width, (uint)d.Height);
    }

    /// <summary>The framebuffer object of an attachment pair (for blits), created like <see cref="BindTarget"/>.</summary>
    internal uint FramebufferOf(RgTexture color, RgTexture depth)
    {
        BindTarget(color, depth);
        _gl.GetInteger(GetPName.DrawFramebufferBinding, out int fbo);
        return (uint)fbo;
    }

    public void Dispose()
    {
        foreach (var f in _fbos.Values)
            _gl.DeleteFramebuffer(f);
        _fbos.Clear();
        foreach (var ph in _pool)
        if (ph.Name != 0)
        {
            if (ph.Renderbuffer)
                _gl.DeleteRenderbuffer(ph.Name);
            else
                _gl.DeleteTexture(ph.Name);
        }
        _pool.Clear();
    }
}
