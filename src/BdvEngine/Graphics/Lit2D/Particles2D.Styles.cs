// [hallowdeep] Lit2D particles a game describes itself: any sprites, played over a life, with colours, size, weight, drag,
// wind, wander and what becomes of them on the ground. Same pool, same single instanced draw.
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>What a <see cref="ParticleStyle2D"/> particle does when it comes down to the ground.</summary>
public enum ParticleLanding2D : byte
{
    /// <summary>Nothing: it goes on (flames, smoke).</summary>
    None,

    /// <summary>It is gone.</summary>
    Die,

    /// <summary>It lies where it fell until its life is over.</summary>
    Stay,

    /// <summary>It springs up again, lower each time (<see cref="ParticleStyle2D.Bounce"/>).</summary>
    Bounce,
}

/// <summary>
/// A kind of particle described by the game (<see cref="Particles2D.Spawn(ParticleStyle2D, float, float, float, float,
/// float, float, float, uint)"/>). Everything "over life" runs from birth to death. Styles are plain data: make each once
/// and keep it.
/// </summary>
public sealed class ParticleStyle2D
{
    /// <summary>Atlas sprites. With <see cref="Play"/> they are shown one after the other over the life; otherwise each
    /// particle takes one by lot.</summary>
    public int[] Sprites = [];
    public bool Play = true;

    /// <summary>Colours over life, linear light, straight alpha; empty = white.</summary>
    public Vector4[] Colors = [];

    /// <summary>With steps the colours do not blend into each other: pixel art keeps to its palette.</summary>
    public bool Stepped;
    public float ScaleFrom = 1f;
    public float ScaleTo = 1f;

    /// <summary>Seconds, and how much of that may be missing (0–1).</summary>
    public float Life = 1f;
    public float LifeVary = 0.4f;

    /// <summary>px/s², up. Heat rises (+), drops fall (−).</summary>
    public float Lift;

    /// <summary>How fast it loses its speed (1/s).</summary>
    public float Drag;

    /// <summary>px/s it is carried at in full wind (reached as fast as it drags, at least 1/s).</summary>
    public float Wind;

    /// <summary>px/s² it is pushed about sideways, and how many times a second that turns.</summary>
    public float Wander;
    public float WanderRate = 3f;
    public ParticleLanding2D Landing;
    public float Bounce = 0.35f;

    /// <summary>What it becomes where it lands (a drop → its ring). Once.</summary>
    public ParticleStyle2D? Lands;

    /// <summary>What it leaves behind on its way, so many a second.</summary>
    public ParticleStyle2D? Trail;
    public float TrailRate;
    public ParticleLight2D Light;

    /// <summary>Drawn in order of layer; within one, the youngest last (a fire is hottest where it is new).</summary>
    public int Layer;

    /// <summary>Whole pixels, no turning: for pixel art.</summary>
    public bool Snap;
}

/// <summary>How a particle takes the light.</summary>
public enum ParticleLight2D : byte
{
    /// <summary>It shines by itself.</summary>
    Glows,

    /// <summary>Lit like everything else.</summary>
    Lit,

    /// <summary>Added to what is behind it.</summary>
    Adds,
}

public sealed partial class Particles2D
{
    private readonly ParticleStyle2D?[] _style;
    private float[] _keys = [];
    private int[] _order = [];

    /// <summary>One particle of a style at a floor point, <paramref name="z"/> px up. <paramref name="life"/> multiplies
    /// the style's; <paramref name="rgba"/> (0xRRGGBBAA, 0 = none) multiplies its colours.</summary>
    public void Spawn(ParticleStyle2D style, float x, float y, float z, float vx, float vy, float vz, float life = 1f,
        uint rgba = 0)
    {
        if (_count >= Capacity || style.Sprites.Length == 0)
            return;
        Spawn(Particle2DKind.Styled, x, y, z, vx, vy, vz, style.Life * life * (1f - Rand() * style.LifeVary), 1f);
        _style[_count - 1] = style;
        _tint[_count - 1] = rgba;
    }

    /// <summary>How many to make this step to keep up a rate: the fraction is left to chance, so a source needs no memory
    /// of its own.</summary>
    public int Many(float rate, float dt) => (int)(rate * dt + Rand());

    /// <summary>A number 0–1 from the particles' own dice.</summary>
    public float Chance() => Rand();

    private void SteerStyled(int i, float dt, float time, float wind, float windY)
    {
        var style = _style[i]!;
        _vz[i] += style.Lift * dt;
        if (style.Drag > 0f)
        {
            float keep = MathF.Exp(-style.Drag * dt);
            _vx[i] *= keep;
            _vy[i] *= keep;
            _vz[i] *= keep;
        }
        if (style.Wind != 0f)
        {
            float pull = MathF.Min(1f, MathF.Max(1f, style.Drag) * dt);
            _vx[i] += wind * style.Wind * pull;
            _vy[i] += windY * style.Wind * 0.5f * pull;
        }
        if (style.Wander != 0f)
        {
            float a = time * style.WanderRate * MathF.Tau * (0.7f + _seed[i] * 0.6f) + _seed[i] * 61f;
            _vx[i] += MathF.Sin(a) * style.Wander * dt;
            _vy[i] += MathF.Cos(a * 0.83f) * style.Wander * 0.4f * dt;
        }
        if (style.Trail is { } trail && (_vx[i] != 0f || _vz[i] != 0f) && Rand() < style.TrailRate * dt)
            Spawn(trail, _x[i], _y[i], _z[i], _vx[i] * 0.15f, _vy[i] * 0.15f, _vz[i] * 0.15f);
    }

    private void LandStyled(int i)
    {
        var style = _style[i]!;
        if (style.Landing == ParticleLanding2D.None || _z[i] > 0f || _vz[i] > 0f || _vz[i] == 0f)
            return;
        float x = _x[i];
        float y = _y[i];
        if (style.Landing == ParticleLanding2D.Die)
        {
            Kill(i);
            if (style.Lands is { } ring)
                Spawn(ring, x, y, 0f, 0f, 0f, 0f);
            return;
        }
        _z[i] = 0f;
        if (style.Landing == ParticleLanding2D.Bounce && _vz[i] < -24f)
        {
            _vz[i] *= -style.Bounce;
            _vx[i] *= 0.6f;
            _vy[i] *= 0.6f;
            return;
        }
        _vx[i] = _vy[i] = _vz[i] = 0f;
        if (style.Lands is { } mark)
            Spawn(mark, x, y, 0f, 0f, 0f, 0f);
    }

    /// <summary>The styled ones, after the rest, in their layers.</summary>
    private int PackStyled(SpriteAtlas2D atlas, int n)
    {
        if (_keys.Length < Capacity)
        {
            _keys = new float[Capacity];
            _order = new int[Capacity];
        }
        int many = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] != Particle2DKind.Styled)
                continue;
            _keys[many] = _style[i]!.Layer * 2f + 1f - _age[i] / _life[i];
            _order[many++] = i;
        }
        Array.Sort(_keys, _order, 0, many);
        var o = Packed;
        for (int k = 0; k < many; k++)
        {
            int i = _order[k];
            var style = _style[i]!;
            float t = MathF.Min(0.9999f, _age[i] / _life[i]);
            int which = (int)((style.Play ? t : _seed[i] * 0.9999f) * style.Sprites.Length);
            var s = atlas[Math.Max(0, style.Sprites[which])];
            float scale = style.ScaleFrom + (style.ScaleTo - style.ScaleFrom) * t;
            float w = s.W * scale;
            float h = s.H * scale;
            var color = Vector4.One;
            if (style.Colors.Length > 0)
            {
                float at = t * (style.Stepped ? style.Colors.Length : style.Colors.Length - 1);
                int a = Math.Min(style.Colors.Length - 1, (int)at);
                color = style.Stepped || a + 1 >= style.Colors.Length ? style.Colors[a]
                    : Vector4.Lerp(style.Colors[a], style.Colors[a + 1], at - a);
            }
            if (_tint[i] != 0)
            {
                uint c = _tint[i];
                color *= new Vector4(Linear[c >> 24], Linear[c >> 16 & 255], Linear[c >> 8 & 255], (c & 255) / 255f);
            }
            float x = _x[i];
            float y = _y[i];
            float z = MathF.Max(0f, _z[i]);
            if (style.Snap)
            {
                // the middle of an odd sprite lies on half a pixel
                x = MathF.Floor(x) + w * 0.5f % 1f;
                float up = MathF.Floor(y - z) + h * 0.5f % 1f;
                z = y - up;
            }
            int b = n++ * FloatsPer;
            o[b] = x;
            o[b + 1] = y;
            o[b + 2] = z;
            o[b + 3] = w;
            o[b + 4] = color.X;
            o[b + 5] = color.Y;
            o[b + 6] = color.Z;
            o[b + 7] = color.W;
            o[b + 8] = s.U0;
            o[b + 9] = s.V0;
            o[b + 10] = s.U1;
            o[b + 11] = s.V1;
            o[b + 12] = s.Page;
            o[b + 13] = 0f;
            o[b + 14] = h / MathF.Max(0.001f, w);
            o[b + 15] = style.Light switch { ParticleLight2D.Lit => 11f, ParticleLight2D.Adds => 13f, _ => 10f };
        }
        return n;
    }
}
