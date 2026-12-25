// [rr-atmos] Lit2D ambient particles: blowing dust (weather, like rain and snow), falling leaves, soft puffs (breath,
// coughs, steam, kicked-up dust) and glowing motes (fireflies), with a per-particle colour. Same structure-of-arrays
// pool, zero allocation per frame, one instanced draw with the rest.
using System.Numerics;

namespace BdvEngine.Lit2D;

public sealed partial class Particles2D
{
    /// <summary>Dust particles per square world px at full <see cref="Weather2D.Dust"/>.</summary>
    private const float DustDensity = 0.00042f;

    /// <summary>sRGB byte → linear light (tints are given as painted colours).</summary>
    private static readonly float[] Linear = BuildLinear();

    private static float[] BuildLinear()
    {
        var table = new float[256];
        for (int i = 0; i < 256; i++)
            table[i] = MathF.Pow(i / 255f, 2.2f);
        return table;
    }

    /// <summary>
    /// [rr-atmos] Spawns one particle with its own colour <paramref name="rgba"/> (straight sRGB 0xRRGGBBAA; the
    /// alpha scales the kind's opacity). Leaves, puffs and motes read it; other kinds multiply it in.
    /// </summary>
    public void SpawnTinted(Particle2DKind kind, float x, float y, float z, float vx, float vy, float vz, float life,
        float size, uint rgba)
    {
        if (_count >= Capacity)
            return;
        Spawn(kind, x, y, z, vx, vy, vz, life, size);
        _tint[_count - 1] = rgba;
    }

    /// <summary>[rr-atmos] A falling leaf from a crown at height <paramref name="z"/> (it drifts with the wind,
    /// tumbles down, lies <paramref name="lie"/> s and fades).</summary>
    public void Leaf(float x, float y, float z, uint rgba, float lie = 6f)
    {
        float fall = z / 18f;
        SpawnTinted(Particle2DKind.Leaf, x, y, z, (Rand() - 0.5f) * 10f, (Rand() - 0.5f) * 4f, -14f - Rand() * 8f,
            fall + lie, 3.2f + Rand() * 1.6f, rgba);
        _rot[_count - 1] = Rand() * MathF.Tau;
    }

    /// <summary>[rr-atmos] A soft puff at a floor point, <paramref name="z"/> px up (breath, a cough, steam);
    /// <paramref name="vx"/>/<paramref name="vy"/> push it (a breath leaves the mouth forward).</summary>
    public void Puff(float x, float y, float z, float vx, float vy, float size, float life, uint rgba = 0xf2f4f6c0)
    {
        SpawnTinted(Particle2DKind.Puff, x, y, z, vx, vy, 5f + Rand() * 4f, life, size, rgba);
    }

    /// <summary>[rr-atmos] A glowing mote (a firefly) that wanders near a floor point for <paramref name="life"/>
    /// s; <paramref name="size"/> is its glow's diameter in world px.</summary>
    public void Mote(float x, float y, float z, float life, uint rgba = 0xd8ff7aff, float size = 2.2f)
    {
        SpawnTinted(Particle2DKind.Mote, x, y, z, 0f, 0f, 0f, life, size, rgba);
    }

    /// <summary>[rr-atmos] Adds p_leaf (a white leaf, tinted per particle) to <paramref name="atlas"/> if it lacks
    /// it.</summary>
    public static void AddAmbientSprites(SpriteAtlas2D atlas, int texelsPerPx = 2)
    {
        Make(atlas, "p_leaf", 8, 8, texelsPerPx, g =>
        {
            g.fillStyle = "#ffffff";
            g.beginPath();
            g.moveTo(4, 0.5);
            g.quadraticCurveTo(7.6, 3.6, 4, 7.5);
            g.quadraticCurveTo(0.4, 3.6, 4, 0.5);
            g.fill();
            // the midrib: a little darker so the leaf reads at 4 px
            g.strokeStyle = "rgba(150,150,150,0.8)";
            g.lineWidth = 0.6;
            g.beginPath();
            g.moveTo(4, 1.2);
            g.lineTo(4, 7.2);
            g.stroke();
        });
    }

    /// <summary>[rr-atmos] Lets every particle of a kind end within <paramref name="seconds"/> through its own
    /// fade (fireflies at dawn, a scene's motes when it ends): nothing pops, nothing lingers.</summary>
    public void FadeOutKind(Particle2DKind kind, float seconds)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] == kind && _life[i] - _age[i] > seconds)
                _life[i] = _age[i] + seconds;
        }
    }

    /// <summary>Every particle gone at once: another world is on the screen, and nothing of the last one hangs in its air.</summary>
    public void Clear() => _count = 0;

    /// <summary>[rr-atmos] How many particles of a kind are alive (stats, gates).</summary>
    public int CountOf(Particle2DKind kind)
    {
        int count = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] == kind)
                count++;
        }
        return count;
    }

    /// <summary>[rr-atmos] How many particles of a kind lie on the ground (z ≤ 0: landed leaves).</summary>
    public int GroundedOf(Particle2DKind kind)
    {
        int count = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] == kind && _z[i] <= 0f)
                count++;
        }
        return count;
    }

    /// <summary>Keeps blowing grit at its density over the light frame (like rain and snow).</summary>
    private void FillDust(in Weather2D weather, Vector4 frame, float wind, float windY)
    {
        if (weather.Dust <= 0f)
            return;
        int target = (int)MathF.Floor(frame.Z * frame.W * DustDensity * weather.Dust);
        int have = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] == Particle2DKind.Dust)
                have++;
        }
        float push = MathF.Max(0.6f, MathF.Abs(wind)) * MathF.Sign(wind == 0f ? 1f : wind);
        for (int k = have; k < target; k++)
        {
            float speed = 120f + Rand() * 110f;
            Spawn(Particle2DKind.Dust, frame.X + Rand() * frame.Z, frame.Y + Rand() * frame.W, 2f + Rand() * 70f,
                push * speed, windY * 50f + (Rand() - 0.5f) * 20f, (Rand() - 0.5f) * 14f, 1.6f + Rand() * 2.2f,
                1.4f + Rand() * 1.8f);
        }
    }

    /// <summary>Motion of the ambient kinds (after the generic integration's velocity, before positions
    /// move).</summary>
    private void SteerAmbient(int i, Particle2DKind kind, float dt, float time, float wind, float windY)
    {
        float seed = _seed[i];
        switch (kind)
        {
            case Particle2DKind.Leaf:
                if (_z[i] > 0f)
                {
                    // a flutter across the fall, carried by the wind, spinning as it goes
                    float sway = MathF.Sin(time * 2.6f + seed * 40f) * 34f;
                    _vx[i] += (sway + wind * 22f - _vx[i]) * MathF.Min(1f, dt * 2.5f);
                    _vy[i] += (windY * 10f - _vy[i]) * MathF.Min(1f, dt * 2f);
                    _rot[i] += (2.2f + seed * 3f) * dt * (seed > 0.5f ? 1f : -1f);
                }
                break;
            case Particle2DKind.Puff:
                _vx[i] += (wind * 8f - _vx[i]) * MathF.Min(1f, dt * 1.2f);
                _vy[i] += (windY * 4f - _vy[i]) * MathF.Min(1f, dt * 1.2f);
                break;
            case Particle2DKind.Plume:
                _vx[i] += (wind * 14f + MathF.Sin(time * 0.7f + seed * 20f) * 3f - _vx[i]) * MathF.Min(1f, dt * 0.5f);
                _vy[i] += (windY * 8f - _vy[i]) * MathF.Min(1f, dt * 0.5f);
                _vz[i] *= 1f - MathF.Min(1f, dt * 0.12f);
                break;
            case Particle2DKind.Mote:
                _vx[i] = MathF.Sin(time * 0.9f + seed * 31f) * 9f + MathF.Sin(time * 2.3f + seed * 7f) * 4f;
                _vy[i] = MathF.Cos(time * 0.7f + seed * 17f) * 6f;
                _vz[i] = MathF.Sin(time * 1.3f + seed * 13f) * 5f + (14f - _z[i]) * 0.4f;
                break;
            case Particle2DKind.Dust:
                _vz[i] += MathF.Sin(time * 4f + seed * 60f) * 18f * dt;
                if (_z[i] < 1f && _vz[i] < 0f)
                    _vz[i] = -_vz[i] * 0.5f;
                break;
        }
    }

    /// <summary>A leaf reached the ground: it lies flat and still until it fades.</summary>
    private void Land(int i)
    {
        _z[i] = 0f;
        _vx[i] = 0f;
        _vy[i] = 0f;
        _vz[i] = 0f;
    }

    /// <summary>A per-particle colour on the built-in kinds: multiplies the kind's colour and opacity.</summary>
    private static void TintOther(uint tint, ref float cr, ref float cg, ref float cb, ref float ca)
    {
        cr *= Linear[(tint >> 24) & 255];
        cg *= Linear[(tint >> 16) & 255];
        cb *= Linear[(tint >> 8) & 255];
        ca *= (tint & 255) / 255f;
    }

    /// <summary>The draw record of an ambient particle (sprite, size, colour, rotation, stretch, lit).</summary>
    private int AmbientLook(int i, Particle2DKind kind, float t, ref float size, out float cr, out float cg,
        out float cb, out float ca, out float rot, out float stretch, out float lit)
    {
        uint tint = _tint[i];
        float alpha = tint == 0 ? 1f : (tint & 255) / 255f;
        cr = tint == 0 ? 1f : Linear[(tint >> 24) & 255];
        cg = tint == 0 ? 1f : Linear[(tint >> 16) & 255];
        cb = tint == 0 ? 1f : Linear[(tint >> 8) & 255];
        rot = 0f;
        stretch = 1f;
        lit = 1f;
        switch (kind)
        {
            case Particle2DKind.Dust:
                if (tint == 0)
                {
                    cr = 0.62f;
                    cg = 0.42f;
                    cb = 0.24f;
                }
                // the sprite stretches along its y axis; rotating (0, 1) by θ gives (−sin θ, cos θ) on the floor
                // (y down), so θ = atan2(−vx, screen vy) lays the streak along the motion
                rot = MathF.Atan2(-_vx[i], _vy[i] - _vz[i]);
                stretch = 2.6f;
                ca = MathF.Min(1f, t * 5f) * (1f - t) * 0.55f * alpha;
                return SpriteDot;
            case Particle2DKind.Leaf:
                bool falling = _z[i] > 0f;
                // tumbling: the leaf turns edge-on and back as it falls; flat once down
                stretch = falling ? 0.3f + 0.7f * MathF.Abs(MathF.Cos(_age[i] * 4.2f + _seed[i] * 9f)) : 0.8f;
                rot = _rot[i];
                float fade = MathF.Min(1f, (1f - t) * 4f);
                ca = fade * alpha;
                return SpriteLeaf;
            case Particle2DKind.Plume:
                if (tint == 0)
                {
                    cr = Linear[0xd8];
                    cg = Linear[0xd4];
                    cb = Linear[0xcc];
                }
                size *= 1f + t * 2.8f;
                ca = MathF.Min(1f, t * 6f) * (1f - t * t) * alpha;
                rot = _seed[i] * 6f + t * 0.5f;
                return SpriteSmoke;
            case Particle2DKind.Puff:
                size *= 1f + t * 1.7f;
                ca = MathF.Min(1f, t * 8f) * (1f - t) * alpha * 0.8f;
                rot = _seed[i] * 6f + t * 0.6f;
                return SpriteSmoke;
            default:
                // a firefly: emissive, pulsing
                float pulse = 0.5f + 0.5f * MathF.Sin(_age[i] * 3.1f + _seed[i] * 20f);
                float edge = MathF.Min(1f, MathF.Min(t * 6f, (1f - t) * 6f));
                cr *= 2.4f;
                cg *= 2.4f;
                cb *= 2.4f;
                ca = pulse * pulse * edge * alpha;
                lit = 2f;
                return SpriteDot;
        }
    }
}
