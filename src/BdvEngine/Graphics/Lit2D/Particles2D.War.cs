using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>[rr-war] Combat particles (docs/native/lit2d.md "Combat particles"): a blood spray thrown along a blow,
/// dust kicked up where an arrow lands or someone falls (atmos's <see cref="Particle2DKind.Puff"/>, tinted ochre and
/// thrown outward low), water droplets from a bucket, one-shot emits for sources that come and go, and test probes
/// (where a kind's particles are, how far they spread).</summary>
public sealed partial class Particles2D
{
    /// <summary>[rr-war] The ochre of trampled earth (straight sRGB 0xRRGGBBAA) for kicked dust.</summary>
    public const uint EarthDust = 0x9e8562a0;

    /// <summary>[rr-war] A blood spray of <paramref name="count"/> drops at a floor point, thrown along
    /// (<paramref name="dirX"/>, <paramref name="dirY"/>) (a blow's direction; zero = any way) from
    /// <paramref name="z"/> px up (a chest is ~14).</summary>
    public void Burst(float x, float y, float dirX, float dirY, int count, float z = 14f)
    {
        float length = MathF.Sqrt(dirX * dirX + dirY * dirY);
        float a = length > 1e-4f ? MathF.Atan2(dirY, dirX) : Rand() * MathF.PI * 2f;
        float spread = length > 1e-4f ? 0.7f : MathF.PI;
        for (int k = 0; k < count; k++)
        {
            float da = a + (Rand() - 0.5f) * 2f * spread;
            float sp = 34f + Rand() * 60f;
            Spawn(Particle2DKind.Blood, x + MathF.Cos(a) * 4f, y + MathF.Sin(a) * 2f, z, MathF.Cos(da) * sp,
                MathF.Sin(da) * sp * 0.5f, 30f + Rand() * 60f, 2f, 1.4f + Rand());
        }
    }

    /// <summary>[rr-war] <paramref name="count"/> puffs of dust kicked up at a floor point (an arrow landing, a fall,
    /// a stamp): scattered over <paramref name="radius"/> px, thrown out low at up to <paramref name="speed"/> px/s,
    /// then they swell, drift with the wind and fade (<see cref="Particle2DKind.Puff"/>).</summary>
    public void KickDust(float x, float y, int count, float radius, float speed, uint rgba = EarthDust)
    {
        for (int k = 0; k < count; k++)
        {
            float a = Rand() * MathF.PI * 2f;
            float r = Rand() * radius;
            float sp = speed * (0.4f + Rand() * 0.6f);
            SpawnTinted(Particle2DKind.Puff, x + MathF.Cos(a) * r, y + MathF.Sin(a) * r * 0.5f, 1f + Rand() * 3f,
                MathF.Cos(a) * sp, MathF.Sin(a) * sp * 0.5f, 2f + Rand() * 3f, 0.7f + Rand() * 0.6f,
                5f + Rand() * 4f, rgba);
        }
    }

    /// <summary>[rr-war] <paramref name="count"/> water droplets at a floor point (a bucket on a fire): thrown up and
    /// out at up to <paramref name="speed"/> px/s over <paramref name="radius"/> px; they fall and ring.</summary>
    public void Droplets(float x, float y, int count, float radius, float speed)
    {
        for (int k = 0; k < count; k++)
        {
            float a = Rand() * MathF.PI * 2f;
            float r = Rand() * radius;
            float sp = speed * (0.4f + Rand() * 0.6f);
            Spawn(Particle2DKind.Water, x + MathF.Cos(a) * r, y + MathF.Sin(a) * r * 0.5f, 6f + Rand() * 10f,
                MathF.Cos(a) * sp, MathF.Sin(a) * sp * 0.5f, 50f + Rand() * 70f, 1.6f, 1.4f + Rand() * 0.8f);
        }
    }

    /// <summary>[rr-war] Spawns <paramref name="count"/> particles from a source now, with the same look as a
    /// continuous <see cref="Emitters"/> entry. For sources that come and go every frame (burning buildings, torches
    /// in flight): the caller keeps its own rate carry, so nothing is indexed in the shared list.</summary>
    public void Emit(in Emitter2D source, int count) => Emit(source, count, 0f, 0f);

    /// <summary>[rr-war] The mean floor position and height of the live particles of <paramref name="kind"/>
    /// (zero when none): tests check where a spray went.</summary>
    public Vector3 MeanOf(Particle2DKind kind)
    {
        var sum = Vector3.Zero;
        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] != kind)
                continue;
            sum += new Vector3(_x[i], _y[i], _z[i]);
            n++;
        }
        return n > 0 ? sum / n : Vector3.Zero;
    }

    /// <summary>[rr-war] The mean floor distance of the live particles of <paramref name="kind"/> from their own
    /// mean position (zero when none): how far a puff has spread.</summary>
    public float SpreadOf(Particle2DKind kind)
    {
        var mean = MeanOf(kind);
        float sum = 0f;
        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            if (_kind[i] != kind)
                continue;
            float dx = _x[i] - mean.X;
            float dy = _y[i] - mean.Y;
            sum += MathF.Sqrt(dx * dx + dy * dy);
            n++;
        }
        return n > 0 ? sum / n : 0f;
    }
}
