// [rr-lit2d] Lit2D world: the public API. Static sprites go in once (chunked for culling), dynamic sprites / discs /
// lights are submitted every frame, then Render draws the lit picture into the bound framebuffer.
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>
/// A lit 2D top-down world (3/4 view): ground with hills and water (<see cref="Terrain2D"/>), y-sorted sprites from one
/// <see cref="SpriteAtlas2D"/>, soft-shadowed point lights (walls, people and trunks block them), long sun shadows from
/// every standing sprite plus the static volumes of <see cref="Occluders2D"/>, cloud shadows, weather, particles and a
/// storybook grade with FXAA.
/// <para>Per frame: <see cref="Draw(in Sprite2D)"/> the moving sprites, <see cref="DrawDisc"/> their light occluders,
/// <see cref="AddLight"/> the lights, set <see cref="Camera"/> and <see cref="Env"/>, then <see cref="Render"/> (inside
/// a
/// draw hook: it composites into whatever framebuffer is bound and restores the blend / depth state).</para>
/// </summary>
public sealed partial class Lit2DWorld : IDisposable
{
    public const int ChunkSize = 256;
    public const int MaxLights = 512;
    public const int PolarAngles = 1024;
    // [rr-lit2d] 8 texels: the 6 of a sprite + the four free corners of a quad
    private const int InstFloats = 32;

    public readonly SpriteAtlas2D Atlas;
    public readonly Terrain2D Terrain;
    public readonly Occluders2D Occluders;
    public readonly Particles2D Particles;
    public readonly Lit2DEnv Env = new();
    public readonly Lit2DStats Stats = new();
    public Camera2D Camera = new(0f, 0f, 1f);
    /// <summary>Edge smoothing of the final picture (FXAA 3.11 quality on the graded luma).</summary>
    public bool Fxaa = true;
    /// <summary>Soft shadows of point lights (walls, discs). Off: lights shine through everything (cheaper).</summary>
    public bool PointLightShadows = true;

    // static sprites: slot = id in the instance stream
    private Sprite2D[] _statics = new Sprite2D[1024];
    private bool[] _alive = new bool[1024];
    private int _staticCount;
    private readonly Stack<int> _freeStatics = new();
    private List<int>[] _chunkStanding = Array.Empty<List<int>>();
    private List<int>[] _chunkFlat = Array.Empty<List<int>>();
    private int _chunksW;
    private int _chunksH;
    private bool _staticDirty = true;
    // how far a static sprite can draw from its anchor's chunk (culling margins)
    private float _flatReach;
    private float _standReachX;
    private float _standReachUp;
    private float _standReachDown;
    private bool _chunksDirty = true;
    private readonly List<Vector4> _staticDiscs = new();

    // per frame
    private Sprite2D[] _dynamic = new Sprite2D[1024];
    private int _dynamicCount;
    private Vector4[] _discs = new Vector4[1024];
    private int _discCount;
    private Light2D[] _lights = new Light2D[256];
    private int _lightCount;

    // CPU staging (grown, never shrunk: no per-frame allocation)
    private float[] _inst = new float[1024 * InstFloats];
    private ulong[] _sortKeys = new ulong[4096];
    private float[] _index = new float[8192];
    private readonly float[] _lightData = new float[MaxLights * 8];
    private int _shadowedLights;

    public Lit2DWorld(SpriteAtlas2D atlas, Terrain2D terrain, Occluders2D occluders, int particleCapacity = 16384)
    {
        Atlas = atlas;
        Terrain = terrain;
        Occluders = occluders;
        Particles = new Particles2D(particleCapacity);
        Particles.BindSprites(atlas);
    }

    /// <summary>Adds a sprite that stays (wall, tree, floor, prop); returns its id for <see cref="UpdateStatic"/> /
    /// <see cref="RemoveStatic"/>.</summary>
    public int AddStatic(in Sprite2D sprite)
    {
        int id;
        if (_freeStatics.Count > 0)
            id = _freeStatics.Pop();
        else
        {
            if (_staticCount == _statics.Length)
            {
                Array.Resize(ref _statics, _statics.Length * 2);
                Array.Resize(ref _alive, _alive.Length * 2);
            }
            id = _staticCount++;
        }
        _statics[id] = sprite;
        _alive[id] = true;
        _staticDirty = true;
        _chunksDirty = true;
        return id;
    }

    /// <summary>Replaces a static sprite (a door that opened, a field that grew).</summary>
    public void UpdateStatic(int id, in Sprite2D sprite)
    {
        ref var old = ref _statics[id];
        // anything that changes where it lands or how far it reaches re-buckets (a tree turning as it falls widens the
        // chunk reach the culling uses)
        bool moved = old.X != sprite.X || old.Y != sprite.Y || old.Z != sprite.Z || old.Flags != sprite.Flags
            || old.Sprite != sprite.Sprite || old.Scale != sprite.Scale || old.Rotation != sprite.Rotation
            || old.HasOrigin != sprite.HasOrigin || old.OriginX != sprite.OriginX || old.OriginY != sprite.OriginY
            || old.ScaleX != sprite.ScaleX || old.ScaleY != sprite.ScaleY || old.FlipX != sprite.FlipX
            || old.CornersAB != sprite.CornersAB || old.CornersCD != sprite.CornersCD;
        _statics[id] = sprite;
        _staticDirty = true;
        _chunksDirty |= moved;
    }

    public void RemoveStatic(int id)
    {
        if (!_alive[id])
            return;
        _alive[id] = false;
        _freeStatics.Push(id);
        _staticDirty = true;
        _chunksDirty = true;
    }

    /// <summary>Removes every static sprite and disc.</summary>
    public void ClearStatics()
    {
        _staticCount = 0;
        _freeStatics.Clear();
        _staticDiscs.Clear();
        _staticDirty = true;
        _chunksDirty = true;
    }

    /// <summary>A static light occluder: a disc (trunk, barrel, well) of radius px and height px at a floor
    /// point.</summary>
    public void AddDisc(float x, float y, float radius, float height) =>
        _staticDiscs.Add(new Vector4(x, y, radius, height));

    /// <summary>Draws a sprite this frame only (people, animals, carried things, effects).</summary>
    public void Draw(in Sprite2D sprite)
    {
        if (_dynamicCount == _dynamic.Length)
            Array.Resize(ref _dynamic, _dynamic.Length * 2);
        _dynamic[_dynamicCount++] = sprite;
    }

    /// <summary>A light occluder this frame only (a person's body: radius ≈ 6, height ≈ 36).</summary>
    public void DrawDisc(float x, float y, float radius, float height)
    {
        if (_discCount == _discs.Length)
            Array.Resize(ref _discs, _discs.Length * 2);
        _discs[_discCount++] = new Vector4(x, y, radius, height);
    }

    /// <summary>A point light this frame (colour already × intensity × night factor as wanted).</summary>
    public void AddLight(in Light2D light)
    {
        if (_lightCount == _lights.Length)
            Array.Resize(ref _lights, _lights.Length * 2);
        _lights[_lightCount++] = light;
    }

    /// <summary>Size in px of the last rendered view (the framebuffer viewport).</summary>
    public int ViewWidth => _viewW;
    public int ViewHeight => _viewH;

    /// <summary>The visible floor rect of the last frame (x0, y0, x1, y1 in screen-world px).</summary>
    public Vector4 ViewRect
    {
        get; private set;
    }

    /// <summary>Screen px (top-left origin, view of <paramref name="viewW"/> × <paramref name="viewH"/>) → floor point,
    /// inverting the terrain lift.</summary>
    public Vector2 ScreenToFloor(float px, float py, int viewW, int viewH)
    {
        float sx = Camera.Center.X + (px - viewW * 0.5f) / Camera.Zoom;
        float sy = Camera.Center.Y + (py - viewH * 0.5f) / Camera.Zoom;
        float y = sy;
        for (int i = 0; i < 6; i++)
            y = sy + MathF.Max(Terrain.HeightAt(sx, y), Terrain.WaterLevel);
        return new Vector2(sx, y);
    }

    /// <summary>Floor point (+ height above the ground) → screen px (top-left origin): where to put a name
    /// tag.</summary>
    public Vector2 FloorToScreen(float x, float y, float z, int viewW, int viewH)
    {
        float h = MathF.Max(Terrain.HeightAt(x, y), Terrain.WaterLevel);
        float sx = (x - Camera.Center.X) * Camera.Zoom + viewW * 0.5f;
        float sy = (y - z - h - Camera.Center.Y) * Camera.Zoom + viewH * 0.5f;
        return new Vector2(sx, sy);
    }

    private void RebuildChunks()
    {
        float worldW = Terrain.TilesW * Terrain.Tile;
        float worldH = Terrain.TilesH * Terrain.Tile;
        int cw = Math.Max(1, (int)MathF.Ceiling(worldW / ChunkSize));
        int ch = Math.Max(1, (int)MathF.Ceiling(worldH / ChunkSize));
        if (cw != _chunksW || ch != _chunksH)
        {
            _chunksW = cw;
            _chunksH = ch;
            _chunkStanding = new List<int>[cw * ch];
            _chunkFlat = new List<int>[cw * ch];
            for (int i = 0; i < cw * ch; i++)
            {
                _chunkStanding[i] = new List<int>();
                _chunkFlat[i] = new List<int>();
            }
        }
        for (int i = 0; i < cw * ch; i++)
        {
            _chunkStanding[i].Clear();
            _chunkFlat[i].Clear();
        }
        _flatReach = 0f;
        _standReachX = 0f;
        _standReachUp = 0f;
        _standReachDown = 0f;
        for (int id = 0; id < _staticCount; id++)
        {
            if (!_alive[id])
                continue;
            ref var s = ref _statics[id];
            var info = Atlas[s.Sprite];
            if ((s.Flags & Sprite2DFlags.Flat) != 0)
                _flatReach = MathF.Max(_flatReach, s.Radius(info));
            else if (s.Rotation != 0f)
            {
                // turned: any direction up to the farthest corner
                float r = s.Radius(info);
                _standReachX = MathF.Max(_standReachX, r + 8f);
                _standReachUp = MathF.Max(_standReachUp, r + s.Z);
                _standReachDown = MathF.Max(_standReachDown, r);
            }
            else
            {
                var reach = s.Reach(info);
                _standReachX = MathF.Max(_standReachX, MathF.Max(reach.X, reach.Y) + 8f);
                _standReachUp = MathF.Max(_standReachUp, reach.Z + s.Z);
                _standReachDown = MathF.Max(_standReachDown, reach.W);
            }
            int cx = Math.Clamp((int)MathF.Floor(s.X / ChunkSize), 0, cw - 1);
            int cy = Math.Clamp((int)MathF.Floor(s.Y / ChunkSize), 0, ch - 1);
            bool flat = (s.Flags & Sprite2DFlags.Flat) != 0;
            (flat ? _chunkFlat : _chunkStanding)[cy * cw + cx].Add(id);
        }
        _chunksDirty = false;
    }

    private void WriteInst(int slot, in Sprite2D s)
    {
        int need = (slot + 1) * InstFloats;
        if (need > _inst.Length)
            Array.Resize(ref _inst, Math.Max(need, _inst.Length * 2));
        var info = Atlas[s.Sprite];
        var tint = s.Tint == Vector4.Zero ? Vector4.One : s.Tint;
        var scales = s.Scales();
        var pivot = s.PivotIn(info);
        float u0 = info.U0;
        float v0 = info.V0;
        float u1 = info.U1;
        float v1 = info.V1;
        if (s.Uv != Vector4.Zero)
        {
            // [rr-lit2d] a part of the sprite: its fractions of the atlas region
            float du = info.U1 - info.U0;
            float dv = info.V1 - info.V0;
            u0 = info.U0 + du * s.Uv.X;
            v0 = info.V0 + dv * s.Uv.Y;
            u1 = info.U0 + du * s.Uv.Z;
            v1 = info.V0 + dv * s.Uv.W;
        }
        int o = slot * InstFloats;
        var d = _inst;
        d[o] = s.X;
        d[o + 1] = s.Y;
        d[o + 2] = s.Z;
        d[o + 3] = info.Page;
        d[o + 4] = u0;
        d[o + 5] = v0;
        d[o + 6] = u1;
        d[o + 7] = v1;
        // [rr-lit2d] box and pivot already scaled (non-uniform scale); the sign of the width flips the image
        d[o + 8] = s.FlipX ? -info.W * scales.X : info.W * scales.X;
        d[o + 9] = info.H * scales.Y;
        d[o + 10] = pivot.X * scales.X;
        d[o + 11] = pivot.Y * scales.Y;
        d[o + 12] = s.Sway;
        d[o + 13] = s.Caster;
        d[o + 14] = (float)(int)s.Flags;
        d[o + 15] = s.Rotation;
        d[o + 16] = tint.X;
        d[o + 17] = tint.Y;
        d[o + 18] = tint.Z;
        d[o + 19] = tint.W;
        d[o + 20] = s.Flash;
        d[o + 21] = s.Emissive;
        // [rr-lit2d] a sorted flat sprite is never moonlit: the slot carries its sort line (lit no further north)
        bool sortedFlat = (s.Flags & (Sprite2DFlags.Flat | Sprite2DFlags.Sorted))
            == (Sprite2DFlags.Flat | Sprite2DFlags.Sorted);
        d[o + 22] = sortedFlat ? s.Y + s.SortOffset : s.Moonlit;
        d[o + 23] = s.FlashWhite;
        d[o + 24] = s.CornersAB.X;
        d[o + 25] = s.CornersAB.Y;
        d[o + 26] = s.CornersAB.Z;
        d[o + 27] = s.CornersAB.W;
        d[o + 28] = s.CornersCD.X;
        d[o + 29] = s.CornersCD.Y;
        d[o + 30] = s.CornersCD.Z;
        d[o + 31] = s.CornersCD.W;
    }

    public void Dispose()
    {
        FreeTargets();
        FreeGpu();
        Particles.Emitters.Clear();
    }
}
