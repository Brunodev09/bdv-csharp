// [wyrdmark-cloth] The engine's wind: one field every system samples — cloth (capes, sails, banners), foliage sway, particles,
// sailing drive, sound. A prevailing wind (direction + strength), gust FRONTS that travel across the land with the wind
// (promoted from MALLEUS's weather: Malleus.Sim/WeatherSim/WeatherController.cs GustAt / SpawnGust and the uMalGust front the
// grass and trees bend to), frozen turbulence advected with the mean flow (spatially coherent flutter: neighbouring cloth
// panels and trees move together, far ones don't), and sheltered zones (interiors, lee of a wall). BdvEngine.Core: no GPU, so
// the dedicated server answers the same wind (sailing drive) — the renderer publishes the same field to every shader
// (BdvEngine/Cloth/WindShader.cs: the GLSL twin of Sample).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>[wyrdmark-cloth] The wind at one point (<see cref="WindField.Sample(Vector3)"/>).</summary>
public struct WindSample
{
    /// <summary>Air velocity, m/s (world; y = vertical gusting, small).</summary>
    public Vector3 Velocity;
    /// <summary>Gust strength 0..1 there (the travelling fronts plus the field's global <see cref="WindField.Gust"/>).</summary>
    public float Gust;
    /// <summary>Shelter factor applied (1 = open air, 0 = fully sheltered).</summary>
    public float Exposure;
    public readonly float Speed => Velocity.Length();
}

/// <summary>[wyrdmark-cloth] One gust front: a band of stronger wind travelling down-wind (MALLEUS's <c>Gust</c>). Its profile
/// along the wind is asymmetric — a steep leading edge (width·√0.12) and a long tail (width) — and it fades over its lateral
/// half-length.</summary>
public struct GustFront
{
    /// <summary>Where the front started (x, z), m.</summary>
    public Vector2 Origin;
    /// <summary>Unit direction it travels (the wind's, when spawned).</summary>
    public Vector2 Direction;
    /// <summary>Travel speed m/s, profile width m, lateral half-length m, strength 0..1.</summary>
    public float Speed, Width, HalfLength, Strength;
    /// <summary>Seconds since spawn, and its lifetime.</summary>
    public float Age, Life;
    /// <summary>Position of the front along its direction from <see cref="Origin"/>, m.</summary>
    public readonly float Travelled => Speed * Age;
}

/// <summary>[wyrdmark-cloth] A sheltered volume: inside it the wind is scaled by <see cref="Scale"/> (an interior = 0, a
/// palisade's lee = 0.4), feathered over <see cref="Feather"/> metres at its faces.</summary>
public struct WindZone
{
    public Vector3 Min, Max;
    public float Scale, Feather;
    public WindZone(Vector3 min, Vector3 max, float scale, float feather = 1f)
    {
        Min = min;
        Max = max;
        Scale = scale;
        Feather = feather;
    }
}

/// <summary>
/// [wyrdmark-cloth] The engine's wind field (docs/native/cloth.md "Wind"). Plain public fields (the inspector edits them);
/// <see cref="Step"/> once per frame on the main thread (advances its clock, moves and spawns the gust fronts, publishes a
/// snapshot); <see cref="Sample(Vector3)"/> from ANY thread at any time (it reads the last published snapshot — lock-free,
/// allocation-free). Deterministic: the fronts come from a seeded counter-based generator, so a server and its clients that
/// share <see cref="Seed"/> and the clock see the same gusts.
/// <code>
/// var wind = WindField.Default;                      // the engine's shared field (cloth, foliage, particles use it)
/// wind.Direction = MathF.PI * 1.5f; wind.Strength = 0.55f; wind.GustRate = 2;   // fronts per minute
/// wind.Step(dt, playerPos);                          // (ClothSystem steps WindField.Default itself when nobody else does)
/// WindSample s = wind.Sample(new Vector3(x, 1.5f, z)); // m/s at a point
/// wind.SpawnGust(0.9f, near: playerPos, leadSeconds: 2);   // scripted gust that reaches the player in ~2 s
/// </code>
/// Speed (m/s) = <see cref="BaseSpeed"/> + <see cref="Strength"/>·<see cref="SpeedPerStrength"/> + gust·<see cref="SpeedPerGust"/>
/// (WYRDMARK: 0.6 + wind·18 + gust·10; MALLEUS: 0.8 + wind·17 + gust·9), times the shelter, plus turbulence.
/// </summary>
public sealed class WindField
{
    /// <summary>The engine's shared field: cloth, foliage sway (<c>bdvWind</c> in shaders) and particles read it unless given
    /// another one.</summary>
    public static readonly WindField Default = new();

    // ── prevailing wind (plain fields) ──
    /// <summary>Direction the wind blows TOWARDS, radians in the xz plane (x = cos, z = sin) — WYRDMARK's <c>ENV.windDir</c>,
    /// MALLEUS's <c>WindDir</c>.</summary>
    public float Direction;
    /// <summary>Prevailing strength 0..1 (calm … storm).</summary>
    public float Strength = 0.3f;
    /// <summary>A global gust 0..1 added everywhere (WYRDMARK's synthetic <c>ENV.gust</c>); the travelling fronts add to it.</summary>
    public float Gust;
    /// <summary>m/s at strength 0, per unit strength, per unit gust.</summary>
    public float BaseSpeed = 0.6f, SpeedPerStrength = 18f, SpeedPerGust = 10f;

    // ── turbulence ──
    /// <summary>Turbulent velocity relative to the mean speed (0.25 = ±25 %, per axis; vertical half of that).</summary>
    public float Turbulence = 0.22f;
    /// <summary>Turbulence floor in still air, m/s (flags still stir).</summary>
    public float TurbulenceFloor = 0.25f;
    /// <summary>Eddy size, m (spatial coherence: cloth panels closer than this move together).</summary>
    public float TurbulenceScale = 5f;
    /// <summary>How fast the eddies evolve while they are carried (1/s, relative to their size).</summary>
    public float TurbulenceRate = 0.6f;

    // ── gust fronts ──
    /// <summary>Random fronts per minute (0 = only scripted ones); their strength ≈ U(0.35, 1)·<see cref="GustMax"/>.</summary>
    public float GustRate;
    public float GustMax = 0.8f;
    /// <summary>Seed of the front generator (deterministic: same seed + same steps = same fronts).</summary>
    public ulong Seed = 0x5EEDF00Dul;
    /// <summary>Sheltered volumes (interiors). Edit between frames; <see cref="Step"/> publishes them.</summary>
    public readonly List<WindZone> Zones = new();

    /// <summary>Clock, s (advanced by <see cref="Step"/>).</summary>
    public double Time;
    public const int MaxFronts = 8;
    private readonly GustFront[] _fronts = new GustFront[MaxFronts];
    private int _frontCount;
    private ulong _rngState;
    private double _gustClock = -1;
    private float _advX, _advY, _advZ;   // frozen-turbulence advection, noise units mod 256 (the lattice is 256-periodic)
    /// <summary>Number of live gust fronts.</summary>
    public int FrontCount => _frontCount;
    /// <summary>A live gust front (0 ≤ i &lt; <see cref="FrontCount"/>).</summary>
    public GustFront Front(int i) => _fronts[i];

    /// <summary>The state samplers read: immutable once published (a ring of three, reused — no allocation per step).</summary>
    public sealed class Snapshot
    {
        public Vector2 Dir; public float MeanSpeed, Gust, Turb, TurbFloor, InvScale, SpeedPerGust; public double Time;
        /// <summary>Turbulence advection (noise units, wrapped to the lattice period: seamless).</summary>
        public float AdvX, AdvY, AdvZ;
        public readonly GustFront[] Fronts = new GustFront[MaxFronts]; public int FrontCount;
        public WindZone[] Zones = Array.Empty<WindZone>(); public int ZoneCount;
        /// <summary>Odd while the field rewrites this snapshot (a seqlock: <see cref="Sample(Vector3)"/> retries on a change).</summary>
        internal int Seq;
    }
    private const int Ring = 8;
    private readonly Snapshot[] _ring = { new(), new(), new(), new(), new(), new(), new(), new() };
    private int _ringAt;
    private Snapshot _pub;
    /// <summary>Bumped by every <see cref="Step"/>/<see cref="Publish"/> (consumers can tell a new frame of wind).</summary>
    public int Version
    {
        get; private set;
    }

    public WindField()
    {
        _pub = _ring[0];
        Publish();
    }

    /// <summary>Mean wind speed now (m/s) without fronts or turbulence.</summary>
    public float MeanSpeed => BaseSpeed + Strength * SpeedPerStrength + Gust * SpeedPerGust;
    /// <summary>Unit direction the wind blows towards (x, z).</summary>
    public Vector2 DirectionXZ => new(MathF.Cos(Direction), MathF.Sin(Direction));

    /// <summary>Advance the field by <paramref name="dt"/>: the clock, the fronts (moved, expired, and — at
    /// <see cref="GustRate"/> — spawned up-wind of <paramref name="observer"/> so they sweep past it), then publish. Main
    /// thread, once per frame; allocation-free.</summary>
    public void Step(float dt, Vector3 observer)
    {
        if (dt > 0 && float.IsFinite(dt))
        {
            Time += dt;
            float inv = 1f / MathF.Max(0.1f, TurbulenceScale), ms = MeanSpeed;
            var dir = DirectionXZ;
            _advX = Wrap(_advX + dir.X * ms * dt * inv);
            _advZ = Wrap(_advZ + dir.Y * ms * dt * inv);
            _advY = Wrap(_advY + TurbulenceRate * dt);
            for (int i = 0; i < _frontCount; i++)
                _fronts[i].Age += dt;
            for (int i = _frontCount - 1; i >= 0; i--)
            if (_fronts[i].Age > _fronts[i].Life)
                RemoveFront(i);
            if (GustRate > 0)
            {
                if (_gustClock < 0)
                    _gustClock = Exp1();
                // fronts per second, faster in strong wind (MALLEUS: rate·(0.3 + wind))
                _gustClock -= dt * GustRate / 60.0 * (0.3 + Strength) / 0.8;
                if (_gustClock <= 0)
                {
                    _gustClock = Exp1();
                    float s = (float)(0.35 + 0.65 * Rand()) * GustMax * (0.55f + Strength * 0.6f);
                    SpawnGust(Math.Clamp(s, 0, 1), observer, leadSeconds: -1);
                }
            }
        }
        Publish();
    }

    /// <summary>Start a gust front of <paramref name="strength"/> 0..1 up-wind of <paramref name="near"/>. With
    /// <paramref name="leadSeconds"/> ≥ 0 it is placed so its leading edge reaches <paramref name="near"/> in that many seconds
    /// (scripted: demons, story, tests); otherwise 140–240 m up-wind (random, deterministic).</summary>
    public void SpawnGust(float strength, Vector3 near, float leadSeconds = 2f)
    {
        var d = DirectionXZ;
        float speed = 6 + Strength * 15 + strength * 4;
        float back = leadSeconds >= 0 ? speed * leadSeconds + 6 : (float)(140 + 100 * Rand());
        float side = leadSeconds >= 0 ? 0 : (float)(-70 + 140 * Rand());
        var o = new Vector2(near.X, near.Z) - d * back + new Vector2(-d.Y, d.X) * side;
        var g = new GustFront
        {
            Origin = o,
            Direction = d,
            Speed = speed,
            Strength = Math.Clamp(strength, 0, 1),
            Width = (float)(14 + 20 * Rand()) * (0.7f + strength * 0.6f),
            HalfLength = (float)(90 + 130 * Rand()),
            Age = 0,
            Life = (back + 260) / speed,
        };
        if (_frontCount == MaxFronts)
            RemoveFront(0);
        _fronts[_frontCount++] = g;
    }

    /// <summary>Add a front exactly as given (replays, network).</summary>
    public void AddFront(in GustFront g)
    {
        if (_frontCount == MaxFronts)
            RemoveFront(0);
        _fronts[_frontCount++] = g;
    }
    public void ClearFronts() => _frontCount = 0;
    private void RemoveFront(int i)
    {
        for (int k = i + 1; k < _frontCount; k++)
            _fronts[k - 1] = _fronts[k];
        _frontCount--;
    }

    /// <summary>Publish the fields as they are now (also done by <see cref="Step"/>): samplers see edits from then on.</summary>
    public void Publish()
    {
        var s = _ring[_ringAt = (_ringAt + 1) % Ring];
        Interlocked.Increment(ref s.Seq);   // odd: being rewritten
        s.Dir = DirectionXZ;
        s.MeanSpeed = MeanSpeed;
        s.Gust = Gust;
        s.Turb = Turbulence;
        s.TurbFloor = TurbulenceFloor;
        s.InvScale = 1f / MathF.Max(0.1f, TurbulenceScale);
        s.SpeedPerGust = SpeedPerGust;
        s.Time = Time;
        s.AdvX = _advX;
        s.AdvY = _advY;
        s.AdvZ = _advZ;
        Array.Copy(_fronts, s.Fronts, _frontCount);
        s.FrontCount = _frontCount;
        if (s.Zones.Length < Zones.Count)
            s.Zones = new WindZone[Math.Max(4, Zones.Count * 2)];   // (grows once, rarely)
        for (int i = 0; i < Zones.Count; i++)
            s.Zones[i] = Zones[i];
        s.ZoneCount = Zones.Count;
        Interlocked.Increment(ref s.Seq);   // even: stable
        Volatile.Write(ref _pub, s);
        Version++;
    }

    /// <summary>The snapshot samplers read now — hold it for one batch of samples (one consistent field); it stays valid for
    /// the next 7 <see cref="Step"/>s (a ring of 8, reused: no allocation), i.e. never hold it across frames.</summary>
    public Snapshot Current => Volatile.Read(ref _pub);

    /// <summary>The wind at <paramref name="p"/> (any thread, any time: a seqlock retries a sample that raced a publish).</summary>
    public WindSample Sample(Vector3 p)
    {
        while (true)
        {
            var s = Current;
            int q = Volatile.Read(ref s.Seq);
            if ((q & 1) != 0)
                continue;
            var r = Sample(s, p);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref s.Seq) == q)
                return r;
        }
    }

    /// <summary>Gust strength 0..1 of the travelling fronts (plus the global gust) at (x, z).</summary>
    public float GustAt(float x, float z)
    {
        while (true)
        {
            var s = Current;
            int q = Volatile.Read(ref s.Seq);
            if ((q & 1) != 0)
                continue;
            float g = GustAt(s, x, z);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref s.Seq) == q)
                return g;
        }
    }

    /// <summary>The wind at <paramref name="p"/> in <paramref name="s"/>.</summary>
    public static WindSample Sample(Snapshot s, Vector3 p)
    {
        float gust = GustAt(s, p.X, p.Z);
        float exposure = Exposure(s, p);
        float mean = (s.MeanSpeed + (gust - s.Gust) * s.SpeedPerGust) * exposure;
        var v = new Vector3(s.Dir.X * mean, 0, s.Dir.Y * mean);
        // frozen turbulence: value noise carried with the mean flow, evolving slowly; amplitude ∝ the local speed
        float amp = (s.Turb * mean + s.TurbFloor * exposure);
        if (amp > 1e-5f)
        {
            float qx = p.X * s.InvScale - s.AdvX, qy = p.Y * s.InvScale + s.AdvY, qz = p.Z * s.InvScale - s.AdvZ;
            v.X += amp * (2 * Noise(qx, qy, qz, 0x68E31DA4u) - 1);
            v.Y += amp * 0.5f * (2 * Noise(qx, qy, qz, 0xB5297A4Du) - 1);
            v.Z += amp * (2 * Noise(qx, qy, qz, 0x1B56C4E9u) - 1);
        }
        return new WindSample { Velocity = v, Gust = gust, Exposure = exposure };
    }

    /// <summary>Front gust 0..1 at (x, z): MALLEUS's GustAt (steep leading edge, long tail, lateral fade) summed, plus the
    /// global gust, clamped to 1.</summary>
    public static float GustAt(Snapshot s, float x, float z)
    {
        float g = s.Gust;
        for (int i = 0; i < s.FrontCount; i++)
        {
            ref readonly var f = ref s.Fronts[i];
            float rx = x - f.Origin.X, rz = z - f.Origin.Y;
            float along = rx * f.Direction.X + rz * f.Direction.Y - f.Speed * f.Age;   // > 0 ahead of the front
            float lat = MathF.Abs(-rx * f.Direction.Y + rz * f.Direction.X);
            if (lat > f.HalfLength)
                continue;
            float w2 = f.Width * f.Width;
            float prof = along > 0 ? MathF.Exp(-along * along / (0.12f * w2)) : MathF.Exp(-along * along / w2);
            g += f.Strength * prof * Smoothstep(f.HalfLength, f.HalfLength * 0.55f, lat);
        }
        return MathF.Min(1, g);
    }

    private static float Exposure(Snapshot s, Vector3 p)
    {
        float e = 1;
        for (int i = 0; i < s.ZoneCount; i++)
        {
            ref readonly var z = ref s.Zones[i];
            // distance inside the box (≤ 0 outside): the smallest distance to a face
            float d = MathF.Min(MathF.Min(MathF.Min(p.X - z.Min.X, z.Max.X - p.X), MathF.Min(p.Y - z.Min.Y, z.Max.Y - p.Y)), MathF.Min(p.Z - z.Min.Z, z.Max.Z - p.Z));
            if (d <= 0)
                continue;
            float k = z.Feather > 1e-4f ? MathF.Min(1, d / z.Feather) : 1;
            e = MathF.Min(e, 1 + (z.Scale - 1) * k);
        }
        return MathF.Max(0, e);
    }

    private static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    // ── value noise (the GLSL twin in WindShader.Glsl uses the same integer hash and interpolation) ──
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Lattice(int x, int y, int z, uint seed) => Hash((uint)(x & 255) * 0x8DA6B343u ^ (uint)(y & 255) * 0xD8163841u ^ (uint)(z & 255) * 0xCB1AB31Fu ^ seed) * (1f / 4294967296f);
    private static float Wrap(float a)
    {
        a %= 256f;
        return a < 0 ? a + 256f : a;
    }
    /// <summary>Smooth value noise in [0, 1] (trilinear over a hashed lattice, 256-periodic, smoothstep fade).</summary>
    public static float Noise(float x, float y, float z, uint seed)
    {
        float fx = MathF.Floor(x), fy = MathF.Floor(y), fz = MathF.Floor(z);
        int ix = (int)fx, iy = (int)fy, iz = (int)fz;
        float tx = x - fx, ty = y - fy, tz = z - fz;
        tx = tx * tx * (3 - 2 * tx);
        ty = ty * ty * (3 - 2 * ty);
        tz = tz * tz * (3 - 2 * tz);
        float c000 = Lattice(ix, iy, iz, seed), c100 = Lattice(ix + 1, iy, iz, seed), c010 = Lattice(ix, iy + 1, iz, seed), c110 = Lattice(ix + 1, iy + 1, iz, seed);
        float c001 = Lattice(ix, iy, iz + 1, seed), c101 = Lattice(ix + 1, iy, iz + 1, seed), c011 = Lattice(ix, iy + 1, iz + 1, seed), c111 = Lattice(ix + 1, iy + 1, iz + 1, seed);
        float a = c000 + (c100 - c000) * tx, b = c010 + (c110 - c010) * tx, c = c001 + (c101 - c001) * tx, d = c011 + (c111 - c011) * tx;
        float e = a + (b - a) * ty, f = c + (d - c) * ty;
        return e + (f - e) * tz;
    }

    // ── deterministic generator (SplitMix64 over a counter) ──
    private double Rand()
    {
        ulong z = (_rngState += 0x9E3779B97F4A7C15ul) ^ Seed;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ul;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBul;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / 9007199254740992.0);
    }
    private double Exp1() => -Math.Log(Math.Max(1e-3, Rand()));

    /// <summary>Restart the front generator (with <see cref="Seed"/>), clear the fronts, reset the clock.</summary>
    public void Reset(double time = 0)
    {
        _rngState = 0;
        _gustClock = -1;
        _frontCount = 0;
        Time = time;
        _advX = _advY = _advZ = 0;
        Publish();
    }

    /// <summary>Pack the snapshot for shaders and compute kernels (the layout <c>bdvWind</c> reads): 2 + 2·<see cref="MaxFronts"/>
    /// vec4s — [0] dir.xy, mean speed, global gust · [1] turbulence, floor, 1/scale, speed per gust · [2] advection x, y, z,
    /// front count · then per front: origin.xy, dir.xy · travelled, width, half-length, strength. (Zones are CPU-only.)</summary>
    public static void Pack(Snapshot s, Span<Vector4> dst)
    {
        if (dst.Length < 3 + 2 * MaxFronts)
            throw new ArgumentException($"WindField.Pack needs {3 + 2 * MaxFronts} vec4s");
        dst[0] = new Vector4(s.Dir.X, s.Dir.Y, s.MeanSpeed, s.Gust);
        dst[1] = new Vector4(s.Turb, s.TurbFloor, s.InvScale, s.SpeedPerGust);
        dst[2] = new Vector4(s.AdvX, s.AdvY, s.AdvZ, s.FrontCount);
        for (int i = 0; i < MaxFronts; i++)
        {
            if (i < s.FrontCount)
            {
                ref readonly var f = ref s.Fronts[i];
                dst[3 + i * 2] = new Vector4(f.Origin.X, f.Origin.Y, f.Direction.X, f.Direction.Y);
                dst[4 + i * 2] = new Vector4(f.Speed * f.Age, f.Width, f.HalfLength, f.Strength);
            }
            else
            {
                dst[3 + i * 2] = default;
                dst[4 + i * 2] = default;
            }
        }
    }
    /// <summary>vec4s <see cref="Pack"/> writes.</summary>
    public const int PackedVec4s = 3 + 2 * MaxFronts;
}
