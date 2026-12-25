// [rr-lit2d] Lit2D frame: cull + sort on the CPU (chunked, 64-bit keys), then occluders → polar shadow maps → point
// lights, sun silhouettes + static sun field, the lit scene (terrain, floors, y-sorted sprites, particles), grade,
// FXAA.
using System.Diagnostics;
using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

public sealed partial class Lit2DWorld
{
    private int _groundCount;
    private int _visibleCount;
    private int _casterCount;
    private Vector4 _frame;
    private float _texel;
    private float _depthY0;
    private float _depthScale;
    private long _probeMark;

    /// <summary>[rr-lit2d] Dev probe: when on, <see cref="AllocByStep"/> holds the bytes each step of the last
    /// <see cref="Render"/> allocated on the calling thread (gates name the step that allocated).</summary>
    public static bool AllocProbe;

    /// <summary>The steps <see cref="AllocByStep"/> counts, in frame order.</summary>
    public static readonly string[] AllocSteps =
        ["prepare", "cull", "particles", "occluders", "lights", "sun shadows", "sun field", "scene", "post"];

    /// <summary>Bytes allocated by each of <see cref="AllocSteps"/> in the last frame (with
    /// <see cref="AllocProbe"/>).</summary>
    public readonly long[] AllocByStep = new long[9];

    private void Probe(int step)
    {
        if (!AllocProbe)
            return;
        long now = GC.GetAllocatedBytesForCurrentThread();
        AllocByStep[step] = now - _probeMark;
        _probeMark = now;
    }

    /// <summary>
    /// Draws the world for <see cref="Camera"/> over the bound framebuffer's viewport (its size in px is the view; the
    /// camera zoom is view px per world px), steps particles by <paramref name="dt"/> s, then clears this frame's
    /// dynamic sprites, discs and lights. Leaves blending on (SrcAlpha, OneMinusSrcAlpha) and depth testing off, like
    /// the 2D batcher wants.
    /// </summary>
    public void Render(float dt)
    {
        long t0 = Stopwatch.GetTimestamp();
        _probeMark = AllocProbe ? GC.GetAllocatedBytesForCurrentThread() : 0;
        var gl = Gfx.Ctx;
        Span<int> vp = stackalloc int[4];
        gl.GetInteger(GLEnum.Viewport, vp);
        gl.GetInteger(GLEnum.DrawFramebufferBinding, out int outFbo);
        int viewW = Math.Max(1, vp[2]);
        int viewH = Math.Max(1, vp[3]);
        EnsureGpu();
        EnsureTargets(viewW, viewH);
        bool srgb = gl.IsEnabled(EnableCap.FramebufferSrgb);
        if (_chunksDirty)
            RebuildChunks();
        if (Occluders.Version != _occVersion)
        {
            Occluders.Upload();
            _occVersion = Occluders.Version;
            _sunFieldValid = false;
        }
        Terrain.SyncIndoor(); // [rr-lit2d]
        PrepareFrame(viewW, viewH);
        int staticSlots = _staticCount;
        bool staticChanged = _staticDirty;
        if (_staticDirty)
        {
            for (int id = 0; id < _staticCount; id++)
                WriteInst(id, _statics[id]);
            _staticDirty = false;
        }
        for (int i = 0; i < _dynamicCount; i++)
            WriteInst(staticSlots + i, _dynamic[i]);
        UploadInstances(staticSlots, staticSlots + _dynamicCount, staticChanged);
        Probe(0);
        CullAndSort();
        int discCount = GatherDiscs();
        int lightCount = GatherLights();
        Probe(1);
        Particles.Step(dt, Env, _frame);
        int particleCount = UploadParticles();
        Probe(2);

        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.ScissorTest);
        gl.Disable(EnableCap.FramebufferSrgb);
        Label("lit2d: occluders");
        PassOccluders(discCount);
        Probe(3);
        Label("lit2d: lights");
        PassLights(lightCount);
        Probe(4);
        Label("lit2d: sun shadows");
        PassSunShadows();
        Probe(5);
        PassSunField();
        Probe(6);
        Label("lit2d: scene");
        PassScene(particleCount);
        Probe(7);
        Label("lit2d: post");
        PassPost(outFbo, vp);
        Probe(8);
        Label("frame");

        gl.Enable(EnableCap.Blend);
        gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        gl.BindVertexArray(0);
        gl.ActiveTexture(TextureUnit.Texture0);
        if (srgb)
            gl.Enable(EnableCap.FramebufferSrgb);

        Stats.Sprites = _visibleCount + _groundCount;
        Stats.GroundSprites = _groundCount;
        Stats.Lights = lightCount;
        Stats.Discs = discCount;
        Stats.Casters = _casterCount;
        Stats.Particles = particleCount;
        Stats.GpuBytes = GpuBytes();
        _dynamicCount = 0;
        _discCount = 0;
        _lightCount = 0;
        Stats.CpuMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>
    /// [rr-lit2d] A frame the world is not drawn (full-screen UI covers it): particles step on by <paramref name="dt"/>
    /// s (smoke, leaves and rain keep their lives, so nothing piles up for the next shown frame) and this frame's
    /// dynamic sprites, discs and lights are dropped. The next <see cref="Render"/> is an ordinary frame: every pass
    /// is drawn afresh each frame and the cached sun field is keyed on the sun.
    /// </summary>
    public void Skip(float dt)
    {
        Particles.Step(dt, Env, _frame);
        _dynamicCount = 0;
        _discCount = 0;
        _lightCount = 0;
    }

    /// <summary>Names the GPU passes that follow (BDV_GPU_PASSES=1 per-pass timings on WebGPU).</summary>
    private static void Label(string label)
    {
        if (BdvEngine.Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel(label);
    }

    private void PrepareFrame(int viewW, int viewH)
    {
        float zoom = Camera.Zoom;
        float sx0 = Camera.Center.X - viewW * 0.5f / zoom;
        float sx1 = Camera.Center.X + viewW * 0.5f / zoom;
        float sy0 = Camera.Center.Y - viewH * 0.5f / zoom;
        float sy1 = Camera.Center.Y + viewH * 0.5f / zoom;
        ViewRect = new Vector4(sx0, sy0, sx1, sy1);
        // light frame (floor space), snapped to its texel grid so shadows don't swim while panning
        float ts = MathF.Max(0.75f, 2f / zoom);
        float fx = MathF.Floor((sx0 - Margin * ts) / ts) * ts;
        float fy = MathF.Floor((sy0 - Margin * ts) / ts) * ts;
        _texel = ts;
        _frame = new Vector4(fx, fy, _frameW * ts, _frameH * ts);
        _depthY0 = sy0 - 40f;
        _depthScale = 1f / (sy1 - sy0 + Terrain.MaxHeight + 120f);
    }

    private void EnsureKeys(int n)
    {
        if (n > _sortKeys.Length)
            Array.Resize(ref _sortKeys, Math.Max(n, _sortKeys.Length * 2));
    }

    private void EnsureIndex(int n)
    {
        if (n > _index.Length)
            Array.Resize(ref _index, Math.Max(n, _index.Length * 2));
    }

    // [rr-lit2d] 1/256 px rows: a head drawn at its body's y + 0.01 still sorts after the body, as on the 2D batcher
    private const float SortRows = 256f;
    private const float SortLimit = (1 << 30) - 1;

    private static ulong SortKey(float sortY, int slot)
    {
        float row = Math.Clamp(MathF.Floor(sortY * SortRows), -SortLimit, SortLimit);
        uint key = (uint)((int)row + (1 << 30));
        return ((ulong)key << 24) | (uint)slot;
    }

    /// <summary>A standing sprite overlaps the view: its screen extent over every terrain lift it could have.</summary>
    private bool VisibleStanding(in Sprite2D s, Vector4 view)
    {
        var info = Atlas[s.Sprite];
        float lo = (s.Flags & Sprite2DFlags.Lift) != 0 ? Terrain.MinHeight : 0f;
        float hi = (s.Flags & Sprite2DFlags.Lift) != 0 ? Terrain.MaxHeight : 0f;
        float top;
        float bottom;
        float left;
        float right;
        if (s.Rotation != 0f)
        {
            float r = s.Radius(info);
            top = s.Y - s.Z - hi - r;
            bottom = s.Y - s.Z - lo + r;
            left = s.X - r - 8f;
            right = s.X + r + 8f;
        }
        else
        {
            var reach = s.Reach(info);
            top = s.Y - s.Z - hi - reach.Z;
            bottom = s.Y - s.Z - lo + reach.W;
            left = s.X - reach.X - 8f;
            right = s.X + reach.Y + 8f;
        }
        return bottom >= view.Y && top <= view.W && right >= view.X && left <= view.Z;
    }

    /// <summary>A flat sprite overlaps the view (conservative radius: rotation included).</summary>
    private bool VisibleFlat(in Sprite2D s, Vector4 view)
    {
        float reach = s.Radius(Atlas[s.Sprite]);
        float lo = MathF.Min(Terrain.MinHeight, Terrain.WaterLevel);
        return s.Y + reach - lo >= view.Y && s.Y - reach - Terrain.MaxHeight <= view.W && s.X + reach >= view.X
            && s.X - reach <= view.Z;
    }

    /// <summary>Visible sprites → painter-sorted index list; flat sprites → ground list; shadow casters → caster list.
    /// All three go to the GPU in one upload (no mid-frame buffer hazards).</summary>
    private unsafe void CullAndSort()
    {
        var view = ViewRect;
        int total = _staticCount + _dynamicCount;
        EnsureIndex(total * 2 + 16);
        EnsureKeys(total + 16);
        // chunk ranges: anchors can sit a sprite's extent (and the terrain lift) away from what they draw
        float lo = MathF.Min(Terrain.MinHeight, Terrain.WaterLevel);
        int fx0 = ChunkX(view.X - _flatReach);
        int fx1 = ChunkX(view.Z + _flatReach);
        int fy0 = ChunkY(view.Y + lo - _flatReach);
        int fy1 = ChunkY(view.W + Terrain.MaxHeight + _flatReach);
        int sx0 = ChunkX(view.X - _standReachX);
        int sx1 = ChunkX(view.Z + _standReachX);
        int sy0 = ChunkY(view.Y + lo - _standReachDown);
        int sy1 = ChunkY(view.W + Terrain.MaxHeight + _standReachUp);
        // ground (flat) sprites: in submission order (floors under rugs under decals)
        int g = 0;
        for (int cy = fy0; cy <= fy1; cy++)
        {
            for (int cx = fx0; cx <= fx1; cx++)
            {
                var list = _chunkFlat[cy * _chunksW + cx];
                for (int k = 0; k < list.Count; k++)
                {
                    int id = list[k];
                    if ((_statics[id].Flags & Sprite2DFlags.Sorted) == 0 && VisibleFlat(_statics[id], view))
                        _sortKeys[g++] = (ulong)id;
                }
            }
        }
        for (int i = 0; i < _dynamicCount; i++)
        {
            var flags = _dynamic[i].Flags;
            bool ground = (flags & Sprite2DFlags.Flat) != 0 && (flags & Sprite2DFlags.Sorted) == 0;
            if (ground && VisibleFlat(_dynamic[i], view))
                _sortKeys[g++] = (ulong)(_staticCount + i);
        }
        _sortKeys.AsSpan(0, g).Sort();
        for (int i = 0; i < g; i++)
            _index[i] = _sortKeys[i];
        _groundCount = g;
        // standing sprites: chunks → 64-bit (sortY, slot) keys → one sort
        int n = 0;
        for (int cy = sy0; cy <= sy1; cy++)
        {
            for (int cx = sx0; cx <= sx1; cx++)
            {
                var list = _chunkStanding[cy * _chunksW + cx];
                for (int k = 0; k < list.Count; k++)
                {
                    int id = list[k];
                    ref var s = ref _statics[id];
                    if (VisibleStanding(s, view))
                        _sortKeys[n++] = SortKey(s.Y + s.SortOffset, id);
                }
            }
        }
        // [rr-lit2d] flat-but-sorted statics live in the flat chunks
        for (int cy = fy0; cy <= fy1; cy++)
        {
            for (int cx = fx0; cx <= fx1; cx++)
            {
                var list = _chunkFlat[cy * _chunksW + cx];
                for (int k = 0; k < list.Count; k++)
                {
                    int id = list[k];
                    ref var s = ref _statics[id];
                    if ((s.Flags & Sprite2DFlags.Sorted) != 0 && VisibleFlat(s, view))
                        _sortKeys[n++] = SortKey(s.Y + s.SortOffset, id);
                }
            }
        }
        for (int i = 0; i < _dynamicCount; i++)
        {
            ref var s = ref _dynamic[i];
            bool flat = (s.Flags & Sprite2DFlags.Flat) != 0;
            bool sorted = (s.Flags & Sprite2DFlags.Sorted) != 0;
            if (!flat && VisibleStanding(s, view) || flat && sorted && VisibleFlat(s, view))
                _sortKeys[n++] = SortKey(s.Y + s.SortOffset, _staticCount + i);
        }
        _sortKeys.AsSpan(0, n).Sort();
        for (int i = 0; i < n; i++)
            _index[g + i] = (float)(_sortKeys[i] & 0xFFFFFF);
        _visibleCount = n;
        GatherCasters(g + n);
        UploadIndex(g + n + _casterCount);
    }

    private int ChunkX(float x) => Math.Clamp((int)MathF.Floor(x / ChunkSize), 0, _chunksW - 1);

    private int ChunkY(float y) => Math.Clamp((int)MathF.Floor(y / ChunkSize), 0, _chunksH - 1);

    /// <summary>Casters: visible objects plus those whose shadow reaches into view (the view grown by the
    /// shadow).</summary>
    private void GatherCasters(int start)
    {
        int c = 0;
        if (Env.SunShadow > 0.001f)
        {
            var view = ViewRect;
            // a caster's shadow reaches (its height × shadow length) away from its base, opposite the sun
            float reach = (_standReachUp + 40f) * Env.ShadowLen;
            int cx0 = ChunkX(view.X - reach - _standReachX);
            int cx1 = ChunkX(view.Z + reach + _standReachX);
            int cy0 = ChunkY(view.Y + MathF.Min(Terrain.MinHeight, 0f) - reach - _standReachDown);
            int cy1 = ChunkY(view.W + Terrain.MaxHeight + reach + _standReachUp);
            EnsureIndex(start + _staticCount + _dynamicCount + 16);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    var list = _chunkStanding[cy * _chunksW + cx];
                    for (int k = 0; k < list.Count; k++)
                    {
                        int id = list[k];
                        if (_statics[id].Caster > 0f)
                            _index[start + c++] = id;
                    }
                }
            }
            for (int i = 0; i < _dynamicCount; i++)
            {
                if (_dynamic[i].Caster > 0f && (_dynamic[i].Flags & Sprite2DFlags.Flat) == 0)
                    _index[start + c++] = _staticCount + i;
            }
        }
        _casterCount = c;
    }

    private unsafe void UploadIndex(int count)
    {
        if (count > _idxCapFloats)
            GrowIndex(Math.Max(count, _idxCapFloats * 2));
        if (count == 0)
            return;
        var gl = Gfx.Ctx;
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _idxBuf);
        fixed (float* p = _index)
            gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(count * 4), p);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    private unsafe int GatherDiscs()
    {
        var f = _frame;
        int total = _staticDiscs.Count + _discCount;
        if (_discs.Length < total + _discCount)
            Array.Resize(ref _discs, total + _discCount + 64);
        // pack static discs in frame after this frame's dynamic ones (same array, no allocation)
        int n = _discCount;
        for (int i = 0; i < _staticDiscs.Count; i++)
        {
            var d = _staticDiscs[i];
            if (d.X > f.X - 10f && d.X < f.X + f.Z + 10f && d.Y > f.Y - 10f && d.Y < f.Y + f.W + 10f)
                _discs[n++] = d;
        }
        if (n > _discCap)
            GrowDiscs(Math.Max(n, _discCap * 2));
        if (n > 0)
        {
            var gl = Gfx.Ctx;
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _discBuf);
            fixed (Vector4* p = _discs)
                gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(n * 16), p);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        }
        return n;
    }

    private unsafe int GatherLights()
    {
        var f = _frame;
        int n = 0;
        for (int i = 0; i < _lightCount && n < MaxLights; i++)
        {
            ref var l = ref _lights[i];
            bool outX = l.X + l.Radius < f.X || l.X - l.Radius > f.X + f.Z;
            bool outY = l.Y + l.Radius < f.Y || l.Y - l.Radius > f.Y + f.W;
            if (outX || outY)
                continue;
            if (l.Color.X + l.Color.Y + l.Color.Z <= 0.002f)
                continue;
            int o = n * 8;
            // [rr-atmos] the look's lamp tint (warmth and level of every lamp, e.g. at night)
            var lamp = Env.LampTint;
            _lightData[o] = l.X;
            _lightData[o + 1] = l.Y;
            _lightData[o + 2] = l.Z;
            _lightData[o + 3] = l.Radius;
            _lightData[o + 4] = l.Color.X * lamp.X;
            _lightData[o + 5] = l.Color.Y * lamp.Y;
            _lightData[o + 6] = l.Color.Z * lamp.Z;
            _lightData[o + 7] = l.Size;
            n++;
        }
        if (n > 0)
        {
            var gl = Gfx.Ctx;
            gl.BindBuffer(BufferTargetARB.TextureBuffer, _lightBuf);
            fixed (float* p = _lightData)
                gl.BufferSubData(BufferTargetARB.TextureBuffer, 0, (nuint)(n * 32), p);
            gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);
        }
        _shadowedLights = n;
        return n;
    }

    private unsafe int UploadParticles()
    {
        Particles.Shelter(Terrain?.CoveredOrNone, Terrain?.TilesW ?? 0, Terrain?.TilesH ?? 0, Terrain?.Tile ?? 1f);
        int n = Particles.Pack(Atlas);
        if (n == 0)
            return 0;
        var gl = Gfx.Ctx;
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _partBuf);
        fixed (float* p = Particles.Packed)
            gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(n * Particles2D.FloatsPer * 4), p);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        return n;
    }
}
