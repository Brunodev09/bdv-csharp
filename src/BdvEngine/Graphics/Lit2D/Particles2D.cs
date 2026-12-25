// [rr-lit2d] Lit2D particles: weather that keeps the view filled (rain streaks + splashes, snow), fire, flames, smoke,
// embers and blood sprays. Structure-of-arrays, swap-remove, zero allocation per frame; packed into one instance
// stream for a single instanced draw. [rr-war] Water droplets for buckets thrown on a fire (Particles2D.War.cs: blood
// sprays along a blow, kicked dust, droplets, one-shot emits, test probes).
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>Kinds of <see cref="Particles2D"/>.</summary>
public enum Particle2DKind : byte
{
    Rain,
    Splash,
    Snow,
    Fire,
    Smoke,
    Ember,
    Blood,
    Flame,

    /// <summary>[rr-war] A water droplet (a bucket thrown on a fire, a splash): falls and rings on the ground.
    /// Before <see cref="Dust"/>: the ambient kinds from there on are steered by atmos.</summary>
    Water,

    /// <summary>[rr-atmos] Wind-blown grit kept at a density over the view like rain (<see cref="Weather2D.Dust"/>).</summary>
    Dust,

    /// <summary>[rr-atmos] A falling leaf: flutters and tumbles down, lies a while, fades (tint = its colour).</summary>
    Leaf,

    /// <summary>[rr-atmos] A soft puff (breath in the cold, a cough, steam, dust kicked up): rises a little, swells,
    /// fades (tint = its colour, default white).</summary>
    Puff,

    /// <summary>[rr-atmos] A glowing mote that wanders and pulses (fireflies, drifting sparks; tint = its colour).</summary>
    Mote,

    /// <summary>[rr-homes] Chimney smoke (tint = its colour, pale by default): rises slowing, swells to ≈ 3.8×,
    /// drifts with the wind like <see cref="Smoke"/>, and keeps its body most of its life before it thins, so a
    /// lived-in roof trails a broad soft plume.</summary>
    Plume,

    /// <summary>[hallowdeep] Described by the game: <see cref="ParticleStyle2D"/>.</summary>
    Styled,
}

/// <summary>A continuous source: fire / flame / smoke / embers at a floor point, <see cref="Rate"/> per
/// second.</summary>
public struct Emitter2D
{
    public Particle2DKind Kind;
    public float X;
    public float Y;
    public float Z;
    public float Rate;
    public float Spread;
}

/// <summary>
/// The particle pool of a <see cref="Lit2DWorld"/> (capacity fixed at construction). Weather is driven by
/// <see cref="Lit2DEnv.Weather"/>: rain and snow are kept at a density over the light frame around the view.
/// Add continuous sources to <see cref="Emitters"/>, one-shot bursts with <see cref="Burst"/>.
/// </summary>
public sealed partial class Particles2D
{
    public const int FloatsPer = 16;
    public readonly int Capacity;
    public readonly List<Emitter2D> Emitters = new();
    private readonly Particle2DKind[] _kind;
    private readonly float[] _x;
    private readonly float[] _y;
    private readonly float[] _z;
    private readonly float[] _vx;
    private readonly float[] _vy;
    private readonly float[] _vz;
    private readonly float[] _age;
    private readonly float[] _life;
    private readonly float[] _size;
    private readonly float[] _seed;
    // [rr-atmos] per-particle colour (straight sRGB 0xRRGGBBAA, 0 = the kind's own) and spin (leaves)
    private readonly uint[] _tint;
    private readonly float[] _rot;
    private float[] _carry = new float[64];
    internal readonly float[] Packed;
    private uint _rng = 1234u;
    private int _count;

    public int Count => _count;

    // sprites the particles draw with (resolved from the atlas by key)
    internal int SpriteStreak = -1;
    internal int SpriteRing = -1;
    internal int SpriteFlake = -1;
    internal int SpriteFlame = -1;
    internal int SpriteSmoke = -1;
    internal int SpriteDot = -1;
    internal int SpriteLeaf = -1;

    public Particles2D(int capacity = 16384)
    {
        Capacity = capacity;
        _kind = new Particle2DKind[capacity];
        _x = new float[capacity];
        _y = new float[capacity];
        _z = new float[capacity];
        _vx = new float[capacity];
        _vy = new float[capacity];
        _vz = new float[capacity];
        _age = new float[capacity];
        _life = new float[capacity];
        _size = new float[capacity];
        _seed = new float[capacity];
        _tint = new uint[capacity];
        _rot = new float[capacity];
        _style = new ParticleStyle2D?[capacity];
        Packed = new float[capacity * FloatsPer];
    }

    /// <summary>Uses the atlas sprites p_streak, p_ring, p_flake, p_flame, p_smoke, p_dot (any missing →
    /// p_dot).</summary>
    public void BindSprites(SpriteAtlas2D atlas)
    {
        SpriteDot = Math.Max(0, atlas.IndexOf("p_dot"));
        SpriteStreak = Pick(atlas, "p_streak");
        SpriteRing = Pick(atlas, "p_ring");
        SpriteFlake = Pick(atlas, "p_flake");
        SpriteFlame = Pick(atlas, "p_flame");
        SpriteSmoke = Pick(atlas, "p_smoke");
        SpriteLeaf = Pick(atlas, "p_leaf");
    }

    private int Pick(SpriteAtlas2D atlas, string key)
    {
        int index = atlas.IndexOf(key);
        return index >= 0 ? index : SpriteDot;
    }

    // mulberry32: the browser reference's generator (same seed → same stream)
    private float Rand()
    {
        unchecked
        {
            _rng += 0x6D2B79F5u;
            uint t = _rng;
            t = (t ^ (t >> 15)) * (t | 1u);
            t ^= t + (t ^ (t >> 7)) * (t | 61u);
            return ((t ^ (t >> 14)) >> 0) / 4294967296f;
        }
    }

    /// <summary>Spawns one particle (dropped when the pool is full).</summary>
    public void Spawn(Particle2DKind kind, float x, float y, float z, float vx, float vy, float vz, float life,
        float size)
    {
        if (_count >= Capacity)
            return;
        int i = _count++;
        _kind[i] = kind;
        _x[i] = x;
        _y[i] = y;
        _z[i] = z;
        _vx[i] = vx;
        _vy[i] = vy;
        _vz[i] = vz;
        _age[i] = 0f;
        _life[i] = life;
        _size[i] = size;
        _seed[i] = Rand();
        _tint[i] = 0;
        _rot[i] = 0;
    }

    /// <summary>A blood spray (14 drops) at a floor point.</summary>
    public void Burst(float x, float y)
    {
        float a = Rand() * MathF.PI * 2f;
        for (int k = 0; k < 14; k++)
        {
            float sp = 30f + Rand() * 50f;
            float da = a + (Rand() - 0.5f);
            float db = a + (Rand() - 0.5f);
            Spawn(Particle2DKind.Blood, x + MathF.Cos(a) * 8f, y + MathF.Sin(a) * 4f, 14f, MathF.Cos(da) * sp,
                MathF.Sin(db) * sp * 0.5f, 40f + Rand() * 50f, 2f, 1.4f + Rand());
        }
    }

    private void Kill(int i)
    {
        int j = --_count;
        _kind[i] = _kind[j];
        _x[i] = _x[j];
        _y[i] = _y[j];
        _z[i] = _z[j];
        _vx[i] = _vx[j];
        _vy[i] = _vy[j];
        _vz[i] = _vz[j];
        _age[i] = _age[j];
        _life[i] = _life[j];
        _size[i] = _size[j];
        _seed[i] = _seed[j];
        _tint[i] = _tint[j];
        _rot[i] = _rot[j];
        _style[i] = _style[j];
        _style[j] = null;
    }

    // [hallowdeep] tiles under rock or roof (Terrain2D.Covered): rain, snow and their splashes are not drawn there
    private byte[]? _cover;
    private int _coverW;
    private int _coverH;
    private float _coverTile = 1f;

    internal void Shelter(byte[]? cover, int w, int h, float tile)
    {
        _cover = cover;
        _coverW = w;
        _coverH = h;
        _coverTile = tile;
    }

    private bool Under(float x, float y)
    {
        int tx = (int)MathF.Floor(x / _coverTile);
        int ty = (int)MathF.Floor(y / _coverTile);
        return tx >= 0 && ty >= 0 && tx < _coverW && ty < _coverH && _cover![tx + ty * _coverW] > 127;
    }

    private int EmitCount(int id, float rate, float dt)
    {
        if (id >= _carry.Length)
            Array.Resize(ref _carry, Math.Max(id + 1, _carry.Length * 2));
        float a = _carry[id] + rate * dt;
        int n = (int)MathF.Floor(a);
        _carry[id] = a - n;
        return n;
    }

    private Vector3 _rainTint = Vector3.One;

    /// <summary>Advances the pool by <paramref name="dt"/> seconds; weather fills the floor rect (x, y, w,
    /// h).</summary>
    public void Step(float dt, Lit2DEnv env, Vector4 frame)
    {
        float wind = env.WindDir.X * env.Wind;
        float windY = env.WindDir.Y * env.Wind;
        var weather = env.Weather;
        _rainTint = weather.RainTint == Vector3.Zero ? Vector3.One : weather.RainTint;
        float area = frame.Z * frame.W;
        int rainTarget = (int)MathF.Floor(area * 0.0011f * weather.Rain);
        int snowTarget = (int)MathF.Floor(area * 0.0008f * weather.Snow * (1f + weather.Blizzard * 1.5f));
        int rain = 0;
        int snow = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] == Particle2DKind.Rain)
                rain++;
            else if (_kind[i] == Particle2DKind.Snow)
                snow++;
        }
        for (int k = rain; k < rainTarget; k++)
        {
            Spawn(Particle2DKind.Rain, frame.X + Rand() * frame.Z, frame.Y + Rand() * frame.W, 40f + Rand() * 280f,
                wind * 90f, windY * 40f, -520f - Rand() * 120f, 9f, 1.1f);
        }
        float snowWind = wind * (30f + weather.Blizzard * 140f);
        for (int k = snow; k < snowTarget; k++)
        {
            Spawn(Particle2DKind.Snow, frame.X + Rand() * frame.Z, frame.Y + Rand() * frame.W, 20f + Rand() * 260f,
                snowWind, windY * 20f, -38f - Rand() * 26f, 30f, 2.2f + Rand() * 2.2f);
        }
        FillDust(weather, frame, wind, windY);
        for (int e = 0; e < Emitters.Count; e++)
            Emit(Emitters[e], EmitCount(e, Emitters[e].Rate, dt), wind, windY);
        Integrate(dt, env, frame, wind, windY, snowWind);
    }

    private void Emit(in Emitter2D em, int n, float wind, float windY)
    {
        for (int k = 0; k < n; k++)
        {
            float ox = (Rand() - 0.5f) * em.Spread;
            float oy = (Rand() - 0.5f) * em.Spread * 0.5f;
            switch (em.Kind)
            {
                case Particle2DKind.Fire:
                    Spawn(Particle2DKind.Fire, em.X + ox, em.Y + oy, em.Z + Rand() * 4f, ox * 0.6f, 0f,
                        40f + Rand() * 40f, 0.5f + Rand() * 0.5f, 9f + Rand() * 7f);
                    break;
                case Particle2DKind.Flame:
                    Spawn(Particle2DKind.Flame, em.X + ox, em.Y + oy, em.Z, ox * 0.4f, 0f, 22f + Rand() * 18f,
                        0.35f + Rand() * 0.3f, 5f + Rand() * 3f);
                    break;
                case Particle2DKind.Smoke:
                    Spawn(Particle2DKind.Smoke, em.X + ox, em.Y + oy, em.Z, wind * 6f, windY * 4f, 16f + Rand() * 12f,
                        3f + Rand() * 3f, 8f + Rand() * 6f);
                    break;
                case Particle2DKind.Ember:
                    Spawn(Particle2DKind.Ember, em.X + ox, em.Y + oy, em.Z, (Rand() - 0.5f) * 20f, (Rand() - 0.5f) * 8f,
                        30f + Rand() * 40f, 1.4f + Rand() * 1.6f, 1.6f);
                    break;
            }
        }
    }

    private void Integrate(float dt, Lit2DEnv env, Vector4 frame, float wind, float windY, float snowWind)
    {
        float time = env.Time;
        for (int i = _count - 1; i >= 0; i--)
        {
            var k = _kind[i];
            _age[i] += dt;
            if (_age[i] >= _life[i])
            {
                Kill(i);
                continue;
            }
            if (k == Particle2DKind.Smoke)
            {
                _vx[i] += (wind * 14f - _vx[i]) * dt * 0.5f;
                _vy[i] += (windY * 8f - _vy[i]) * dt * 0.5f;
            }
            else if (k == Particle2DKind.Snow)
                _vx[i] = snowWind + MathF.Sin(time * 1.3f + _seed[i] * 40f) * 10f;
            else if (k == Particle2DKind.Blood)
                _vz[i] -= 260f * dt;
            else if (k == Particle2DKind.Water)
                _vz[i] -= 300f * dt; // [rr-war]
            else if (k == Particle2DKind.Ember)
                _vx[i] += MathF.Sin(time * 6f + _seed[i] * 50f) * 30f * dt + wind * 10f * dt;
            else if (k == Particle2DKind.Styled)
                SteerStyled(i, dt, time, wind, windY);
            else if (k >= Particle2DKind.Dust)
                SteerAmbient(i, k, dt, time, wind, windY);
            _x[i] += _vx[i] * dt;
            _y[i] += _vy[i] * dt;
            _z[i] += _vz[i] * dt;
            if (k == Particle2DKind.Styled)
            {
                LandStyled(i);
                continue;
            }
            bool falls = k == Particle2DKind.Rain || k == Particle2DKind.Snow || k == Particle2DKind.Blood
                || k == Particle2DKind.Water;
            if (_z[i] <= 0f && falls)
            {
                float sx = _x[i];
                float sy = _y[i];
                Kill(i);
                if (k == Particle2DKind.Rain && Rand() < 0.35f)
                    Spawn(Particle2DKind.Splash, sx, sy, 0f, 0f, 0f, 0f, 0.28f, 5f);
                else if (k == Particle2DKind.Water && Rand() < 0.5f)
                    Spawn(Particle2DKind.Splash, sx, sy, 0f, 0f, 0f, 0f, 0.35f, 5f); // [rr-war]
                continue;
            }
            if (k == Particle2DKind.Leaf && _z[i] <= 0f)
                Land(i);
            bool weather = k == Particle2DKind.Rain || k == Particle2DKind.Snow || k == Particle2DKind.Dust;
            bool outside = _x[i] < frame.X || _x[i] >= frame.X + frame.Z || _y[i] < frame.Y
                || _y[i] >= frame.Y + frame.W;
            if (weather && outside)
                Kill(i);
        }
    }

    /// <summary>Writes the draw records (16 floats each: pos+size, rgba, uv rect, page/rot/stretch/lit); returns
    /// count.</summary>
    internal int Pack(SpriteAtlas2D atlas)
    {
        var o = Packed;
        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            var k = _kind[i];
            if (k == Particle2DKind.Styled)
                continue;
            // where it will land, and what it is seen in front of
            if (_cover != null && (k is Particle2DKind.Rain or Particle2DKind.Snow or Particle2DKind.Splash)
                && (Under(_x[i], _y[i]) || Under(_x[i], _y[i] - _z[i])))
                continue;
            float t = _age[i] / _life[i];
            int sprite;
            float size = _size[i];
            float cr = 1f;
            float cg = 1f;
            float cb = 1f;
            float ca;
            float rot = 0f;
            float stretch = 1f;
            float lit = 1f;
            switch (k)
            {
                case Particle2DKind.Rain:
                    sprite = SpriteStreak;
                    size = 1.8f;
                    stretch = 12f;
                    rot = MathF.Atan2(_vx[i], -_vz[i]) * 0.9f;
                    cr = 0.9f * _rainTint.X;
                    cg = 0.95f * _rainTint.Y;
                    cb = 1.05f * _rainTint.Z;
                    ca = 0.62f;
                    break;
                case Particle2DKind.Splash:
                    sprite = SpriteRing;
                    size = 3f + t * 7f;
                    stretch = 0.6f;
                    cr = 0.8f * _rainTint.X;
                    cg = 0.86f * _rainTint.Y;
                    cb = 0.92f * _rainTint.Z;
                    ca = 0.5f * (1f - t);
                    break;
                case Particle2DKind.Snow:
                    sprite = SpriteFlake;
                    cr = 0.95f;
                    cg = 0.97f;
                    ca = 0.9f;
                    break;
                case Particle2DKind.Fire:
                    // [rr-homes] Norland's fire is orange with a small yellow core, never white: green stays under
                    // red so the emissive boost keeps the hue (trailer 48/122 s, 2026-12-20)
                    sprite = SpriteFlame;
                    size *= 1f - t * 0.6f;
                    stretch = 1.4f;
                    cr = 1.9f;
                    cg = (0.6f - t * 0.38f) * 1.9f;
                    cb = (0.16f - t * 0.14f) * 1.9f;
                    ca = MathF.Min(1f, (1f - t) * 1.6f) * 0.8f;
                    lit = 2f;
                    break;
                case Particle2DKind.Flame:
                    sprite = SpriteFlame;
                    size *= 1f - t * 0.5f;
                    stretch = 1.4f;
                    cr = 1.9f;
                    cg = (0.66f - t * 0.4f) * 1.9f;
                    cb = (0.2f - t * 0.17f) * 1.9f;
                    ca = (1f - t) * 0.85f;
                    lit = 2f;
                    break;
                case Particle2DKind.Smoke:
                    sprite = SpriteSmoke;
                    size *= 1f + t * 3.2f;
                    cr = 0.42f;
                    cg = 0.41f;
                    cb = 0.4f;
                    ca = MathF.Min(1f, t * 6f) * (1f - t) * 0.55f;
                    rot = _seed[i] * 6f + t * 0.8f;
                    break;
                case Particle2DKind.Dust:
                case Particle2DKind.Leaf:
                case Particle2DKind.Puff:
                case Particle2DKind.Mote:
                case Particle2DKind.Plume:
                    sprite = AmbientLook(i, k, t, ref size, out cr, out cg, out cb, out ca, out rot, out stretch,
                        out lit);
                    break;
                case Particle2DKind.Water:
                    // [rr-war] a pale blue droplet
                    sprite = SpriteDot;
                    size = 1.9f;
                    cr = 0.78f;
                    cg = 0.88f;
                    cb = 0.98f;
                    ca = 0.85f;
                    break;
                case Particle2DKind.Ember:
                    sprite = SpriteDot;
                    size = 2.4f;
                    cr = 2.6f;
                    cg = 1.3f;
                    cb = 0.4f;
                    ca = (1f - t) * (0.6f + 0.4f * MathF.Sin(_age[i] * 25f + _seed[i] * 9f));
                    lit = 2f;
                    break;
                default:
                    sprite = SpriteDot;
                    cr = 0.42f;
                    cg = 0.05f;
                    cb = 0.04f;
                    ca = 0.95f;
                    size = 2.2f;
                    break;
            }
            if (_tint[i] != 0 && k < Particle2DKind.Dust)
                TintOther(_tint[i], ref cr, ref cg, ref cb, ref ca); // [rr-atmos]
            var s = atlas[Math.Max(0, sprite)];
            int b = n * FloatsPer;
            o[b] = _x[i];
            o[b + 1] = _y[i];
            o[b + 2] = MathF.Max(0f, _z[i]);
            o[b + 3] = size;
            o[b + 4] = cr;
            o[b + 5] = cg;
            o[b + 6] = cb;
            o[b + 7] = ca;
            o[b + 8] = s.U0;
            o[b + 9] = s.V0;
            o[b + 10] = s.U1;
            o[b + 11] = s.V1;
            o[b + 12] = s.Page;
            o[b + 13] = rot;
            o[b + 14] = stretch;
            o[b + 15] = lit;
            n++;
        }
        return PackStyled(atlas, n);
    }
}
