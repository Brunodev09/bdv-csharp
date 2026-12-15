// [malleus-demons] BdvEngine.AI — utility selection (docs/native/ai.md). Options are scored by considerations (each a 0..1
// reading through a response curve); the scores multiply (with the usual compensation, so an option with more considerations
// is not punished for having them), times the option's weight; cooldowns, a repeat penalty and commitment keep the choice from
// flickering. Allocation-free per Choose; Explain() allocates and is for logs.
namespace BdvEngine.AI;

/// <summary>Response curves for considerations: x in 0..1 (clamped) → 0..1.</summary>
public enum CurveKind
{
    Linear, Quadratic, InverseQuadratic, Logistic, Step, Bell, Constant
}

/// <summary>A response curve: y = f(x) with shape parameters (Linear: m·x + b · Quadratic: x^k · Logistic: 1/(1+e^(−k(x−c))) ·
/// Step: x ≥ c · Bell: e^(−((x−c)/k)²) · Constant: b).</summary>
public readonly struct Curve
{
    public readonly CurveKind Kind; public readonly float M, K, B, C;
    public Curve(CurveKind kind, float m = 1, float k = 1, float b = 0, float c = 0.5f)
    {
        Kind = kind;
        M = m;
        K = k;
        B = b;
        C = c;
    }
    public static Curve Linear(float m = 1, float b = 0) => new(CurveKind.Linear, m: m, b: b);
    public static Curve Rising(float k = 2) => new(CurveKind.Quadratic, k: k);
    public static Curve Falling(float k = 2) => new(CurveKind.InverseQuadratic, k: k);
    public static Curve Logistic(float k = 10, float c = 0.5f) => new(CurveKind.Logistic, k: k, c: c);
    public static Curve Step(float c) => new(CurveKind.Step, c: c);
    public static Curve Bell(float c, float width) => new(CurveKind.Bell, k: width, c: c);
    public static Curve Const(float v) => new(CurveKind.Constant, b: v);
    public float Eval(float x)
    {
        x = Math.Clamp(x, 0, 1);
        float y = Kind switch
        {
            CurveKind.Linear => M * x + B,
            CurveKind.Quadratic => MathF.Pow(x, K),
            CurveKind.InverseQuadratic => 1 - MathF.Pow(x, K),
            CurveKind.Logistic => 1 / (1 + MathF.Exp(-K * (x - C))),
            CurveKind.Step => x >= C ? 1 : 0,
            CurveKind.Bell => MathF.Exp(-((x - C) / Math.Max(1e-4f, K)) * ((x - C) / Math.Max(1e-4f, K))),
            _ => B,
        };
        return Math.Clamp(y, 0, 1);
    }
}

/// <summary>One consideration: a reading of the context (0..1) through a curve.</summary>
public sealed class Consideration<TCtx>
{
    public readonly string Name; public readonly Func<TCtx, float> Input; public readonly Curve Curve;
    public Consideration(string name, Func<TCtx, float> input, Curve curve)
    {
        Name = name;
        Input = input;
        Curve = curve;
    }
    public float Score(TCtx ctx) => Curve.Eval(Input(ctx));
}

/// <summary>An option the selector may choose: a weight, considerations, a cooldown (host seconds) and its bookkeeping.</summary>
public sealed class UtilityOption<TCtx>
{
    public readonly string Name; public float Weight; public double Cooldown; public bool Enabled = true;
    /// <summary>An extra gate (false = not possible now; cheaper than a zero consideration and never scored).</summary>
    public Func<TCtx, bool>? Can;
    public readonly List<Consideration<TCtx>> Considerations = new();
    public double LastPicked = double.NegativeInfinity; public int Picks;
    /// <summary>The last score it got (0 when skipped): for logs and the dev panel.</summary>
    public float LastScore;
    public object? Tag;
    public UtilityOption(string name, float weight = 1, double cooldown = 0)
    {
        Name = name;
        Weight = weight;
        Cooldown = cooldown;
    }
    public UtilityOption<TCtx> With(string name, Func<TCtx, float> input, Curve curve)
    {
        Considerations.Add(new Consideration<TCtx>(name, input, curve));
        return this;
    }
    public UtilityOption<TCtx> When(Func<TCtx, bool> can)
    {
        Can = can;
        return this;
    }
    /// <summary>The score: weight × the considerations' product, compensated for their number (Dave Mark's make-up factor).</summary>
    public float Score(TCtx ctx)
    {
        int n = Considerations.Count;
        float s = 1;
        if (n > 0)
        {
            float mod = 1 - 1f / n;
            for (int i = 0; i < n; i++)
            {
                float c = Considerations[i].Score(ctx);
                c += (1 - c) * mod * c;   // compensation
                s *= c;
                if (s <= 0)
                    break;
            }
        }
        return s * Weight;
    }
}

/// <summary>
/// Chooses among <see cref="UtilityOption{TCtx}"/>s. <see cref="Temperature"/> 0 = the best; above 0 = a weighted draw among
/// those within <see cref="Band"/> of the best (proportional to score^(1/T)), so a choice is reasoned and still not
/// predictable. <see cref="RepeatPenalty"/> scales the option chosen last; <see cref="Commitment"/> adds to the current one
/// while it is held (inertia). Every random number comes from <see cref="Rand"/> (seed it for determinism).
/// </summary>
public sealed class UtilitySelector<TCtx>
{
    public readonly List<UtilityOption<TCtx>> Options = new();
    public float Temperature = 0.35f, Band = 0.6f, RepeatPenalty = 0.6f, Commitment = 0f;
    public Func<double> Rand = Random.Shared.NextDouble;
    public UtilityOption<TCtx>? Last
    {
        get; private set;
    }
    private float[] _s = new float[8];

    public UtilityOption<TCtx> Add(string name, float weight = 1, double cooldown = 0)
    {
        var o = new UtilityOption<TCtx>(name, weight, cooldown);
        Options.Add(o);
        return o;
    }
    public UtilityOption<TCtx>? Find(string name)
    {
        foreach (var o in Options)
        if (o.Name == name)
            return o;
        return null;
    }

    /// <summary>Score every option and choose one (null: none scores above <paramref name="min"/>). Marks it picked at
    /// <paramref name="now"/> unless <paramref name="mark"/> is false.</summary>
    public UtilityOption<TCtx>? Choose(TCtx ctx, double now, float min = 1e-4f, bool mark = true)
    {
        int n = Options.Count;
        if (_s.Length < n)
            _s = new float[n * 2];
        float best = 0;
        for (int i = 0; i < n; i++)
        {
            var o = Options[i];
            float s = 0;
            if (o.Enabled && now - o.LastPicked >= o.Cooldown && (o.Can == null || o.Can(ctx)))
            {
                s = o.Score(ctx);
                if (ReferenceEquals(o, Last))
                    s = s * RepeatPenalty + Commitment;
            }
            o.LastScore = s;
            _s[i] = s;
            if (s > best)
                best = s;
        }
        if (best < min)
            return null;
        UtilityOption<TCtx>? pick = null;
        if (Temperature <= 0)
        {
            for (int i = 0; i < n; i++)
            if (_s[i] == best)
            {
                pick = Options[i];
                break;
            }
        }
        else
        {
            double sum = 0, inv = 1.0 / Temperature, floor = best * Band;
            for (int i = 0; i < n; i++)
            {
                double w = _s[i] >= floor && _s[i] >= min ? Math.Pow(_s[i] / best, inv) : 0;
                _s[i] = (float)w;
                sum += w;
            }
            double r = Rand() * sum;
            for (int i = 0; i < n; i++)
            {
                if (_s[i] <= 0)
                    continue;
                r -= _s[i];
                if (r <= 0)
                {
                    pick = Options[i];
                    break;
                }
            }
            pick ??= Options[n - 1];
        }
        if (mark && pick != null)
        {
            pick.LastPicked = now;
            pick.Picks++;
            Last = pick;
        }
        return pick;
    }
    /// <summary>The options' last scores, best first (allocates: logs, dev panels).</summary>
    public string Explain(int top = 6) => string.Join(" · ", Options.Where(o => o.LastScore > 0).OrderByDescending(o => o.LastScore).Take(top).Select(o => $"{o.Name} {o.LastScore:F2}"));
}
