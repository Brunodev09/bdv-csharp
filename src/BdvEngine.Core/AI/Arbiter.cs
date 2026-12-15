// [malleus-demons] BdvEngine.AI — the arbiter (docs/native/ai.md): one owner of pacing for everything that wants the player's
// attention. Acts ask before they start; the arbiter grants or refuses (and says why), keeps exclusive channels (one voice,
// one big scene, one sting …), cooldowns per act and per actor, caps per window (a night, a day), a minimum gap between
// onsets, an intensity budget, and a tier ceiling the host supplies (its own sawtooth, or anything else). Allocation-free.
namespace BdvEngine.AI;

/// <summary>Why the arbiter refused.</summary>
public enum ArbiterDeny : byte
{
    None, Disabled, Tier, Budget, Channel, Cooldown, ActorCooldown, Gap, Cap, Unknown
}

/// <summary>An act the arbiter knows (made once with <see cref="Arbiter.Define"/>).</summary>
public sealed class ArbiterAct
{
    public readonly int Id; public readonly string Name;
    /// <summary>The channels it holds while it runs (bit mask of the host's channels).</summary>
    public uint Channels;
    /// <summary>Its intensity (1 small … 5 the worst): the tier ceiling and the onset gap read it.</summary>
    public int Tier = 1;
    /// <summary>What it spends from the budget.</summary>
    public float Cost;
    /// <summary>Seconds after it began before the same act may begin again (any actor) · for the same actor.</summary>
    public double Cooldown, ActorCooldown;
    /// <summary>At most this many per window (0 = no cap); the window is the host's number (a night, a day).</summary>
    public int CapPerWindow;
    /// <summary>Counts as an onset (a scare that begins): the minimum gap between onsets applies to it.</summary>
    public bool Onset = true;
    /// <summary>Waives the onset gap and the tier ceiling (a scripted beat that must happen: the host decides those).</summary>
    public bool Forced;
    public bool Enabled = true;
    internal double Last = double.NegativeInfinity; internal int WinCount, WinKey = int.MinValue;
    public int Granted, Refused;
    internal ArbiterAct(int id, string name)
    {
        Id = id;
        Name = name;
    }
}

/// <summary>
/// The pacing arbiter. Typical use, every frame: <c>arb.Now = t;</c> then for an act that wants to start:
/// <c>if (arb.Begin(act, actor, hold: 6)) Start();</c>. <see cref="Ask"/> only asks. Channels are the host's bits (voice,
/// sting, scene …): an act holding a channel keeps every other act wanting that channel out until it ends or its hold runs out.
/// </summary>
public sealed class Arbiter
{
    public string Name;
    /// <summary>The host's clock (seconds). Set it every frame (or pass now to the calls).</summary>
    public double Now;
    /// <summary>The window caps count in (a night's number, a day's …), set by the host.</summary>
    public int Window;
    /// <summary>The highest tier allowed now (the host's pacing: quiet → 1, peak → 5 …); null = no ceiling.</summary>
    public Func<int>? TierCap;
    /// <summary>Minimum seconds between two onsets of tier ≥ <see cref="GapTier"/> (any acts): nothing stacks.</summary>
    public double OnsetGap = 6; public int GapTier = 2;
    /// <summary>The budget: it fills at <see cref="Rate"/>/s up to <see cref="Max"/>; an act spends its cost.</summary>
    public float Budget, Max = 12, Rate;
    public double LastOnset = double.NegativeInfinity; public int LastOnsetTier;
    private readonly List<ArbiterAct> _acts = new();
    private readonly double[] _chanUntil = new double[32];
    private readonly int[] _chanAct = new int[32];
    private double _lastFeed = double.NaN;
    /// <summary>Per act, per actor: when it last began (actors are the host's small ints).</summary>
    private double[]?[] _actorLast = new double[]?[16];
    public ArbiterDeny LastDeny
    {
        get; private set;
    }
    public ArbiterAct? LastDenied
    {
        get; private set;
    }

    public Arbiter(string name = "")
    {
        Name = name;
        for (int i = 0; i < 32; i++)
        {
            _chanAct[i] = -1;
            _chanUntil[i] = double.NegativeInfinity;
        }
    }

    public ArbiterAct Define(string name, uint channels, int tier = 1, float cost = 0, double cooldown = 0, double actorCooldown = 0, int capPerWindow = 0, bool onset = true)
    {
        foreach (var a in _acts)
        if (a.Name == name)
        {
            a.Channels = channels;
            a.Tier = tier;
            a.Cost = cost;
            a.Cooldown = cooldown;
            a.ActorCooldown = actorCooldown;
            a.CapPerWindow = capPerWindow;
            a.Onset = onset;
            return a;
        }
        var n = new ArbiterAct(_acts.Count, name) { Channels = channels, Tier = tier, Cost = cost, Cooldown = cooldown, ActorCooldown = actorCooldown, CapPerWindow = capPerWindow, Onset = onset };
        _acts.Add(n);
        return n;
    }
    public ArbiterAct? Act(string name)
    {
        foreach (var a in _acts)
        if (a.Name == name)
            return a;
        return null;
    }
    public IReadOnlyList<ArbiterAct> Acts => _acts;

    /// <summary>Fill the budget for the time since the last feed (call once a frame; or let Ask do it).</summary>
    public void Feed(double now)
    {
        if (!double.IsNaN(_lastFeed) && now > _lastFeed)
            Budget = MathF.Min(Max, Budget + Rate * (float)(now - _lastFeed));
        _lastFeed = now;
        Now = now;
    }

    private ref double ActorLast(int actor, int act)
    {
        if (actor < 0)
            actor = 0;
        if (act >= _actorLast.Length)
            Array.Resize(ref _actorLast, Math.Max(act + 1, _actorLast.Length * 2));
        var row = _actorLast[act];
        if (row == null || actor >= row.Length)
        {
            var n = new double[Math.Max(actor + 1, Math.Max(8, (row?.Length ?? 0) * 2))];
            Array.Fill(n, double.NegativeInfinity);
            if (row != null)
                Array.Copy(row, n, row.Length);
            _actorLast[act] = row = n;
        }
        return ref row[actor];
    }

    /// <summary>Would this act be allowed now? (Nothing is spent or held.)</summary>
    public bool Ask(ArbiterAct a, int actor = 0) => Check(a, actor, Now) == ArbiterDeny.None;
    public ArbiterDeny Check(ArbiterAct a, int actor, double now)
    {
        if (!a.Enabled)
            return ArbiterDeny.Disabled;
        if (!a.Forced && TierCap != null && a.Tier > TierCap())
            return ArbiterDeny.Tier;
        if (a.Cost > 0 && Budget < a.Cost && !a.Forced)
            return ArbiterDeny.Budget;
        for (int c = 0; c < 32; c++)
        if ((a.Channels & (1u << c)) != 0 && _chanUntil[c] > now)
            return ArbiterDeny.Channel;
        if (now - a.Last < a.Cooldown)
            return ArbiterDeny.Cooldown;
        if (a.ActorCooldown > 0 && now - ActorLast(actor, a.Id) < a.ActorCooldown)
            return ArbiterDeny.ActorCooldown;
        if (a.Onset && !a.Forced && a.Tier >= GapTier && now - LastOnset < OnsetGap)
            return ArbiterDeny.Gap;
        if (a.CapPerWindow > 0 && a.WinKey == Window && a.WinCount >= a.CapPerWindow)
            return ArbiterDeny.Cap;
        return ArbiterDeny.None;
    }
    /// <summary>Ask, and if allowed begin: spend its cost, hold its channels for <paramref name="hold"/> s, note the onset.</summary>
    public bool Begin(ArbiterAct a, int actor = 0, double hold = 0, double? now = null)
    {
        double t = now ?? Now;
        var d = Check(a, actor, t);
        if (d != ArbiterDeny.None)
        {
            LastDeny = d;
            LastDenied = a;
            a.Refused++;
            return false;
        }
        Mark(a, actor, hold, t);
        return true;
    }
    /// <summary>It began without asking (a beat the host must play): note it all the same, so the others keep their distance.</summary>
    public void Mark(ArbiterAct a, int actor = 0, double hold = 0, double? now = null)
    {
        double t = now ?? Now;
        a.Last = t;
        a.Granted++;
        ActorLast(actor, a.Id) = t;
        if (a.WinKey != Window)
        {
            a.WinKey = Window;
            a.WinCount = 0;
        }
        a.WinCount++;
        if (a.Cost > 0)
            Budget = MathF.Max(0, Budget - a.Cost);
        if (a.Onset && a.Tier >= GapTier)
        {
            LastOnset = t;
            LastOnsetTier = a.Tier;
        }
        if (hold > 0)
        for (int c = 0; c < 32; c++)
        if ((a.Channels & (1u << c)) != 0 && _chanUntil[c] < t + hold)
        {
            _chanUntil[c] = t + hold;
            _chanAct[c] = a.Id;
        }
    }
    /// <summary>Hold channels (bit mask) until now + secs without an act (a cutscene, a dialogue).</summary>
    public void Hold(uint channels, double secs, double? now = null)
    {
        double t = now ?? Now;
        for (int c = 0; c < 32; c++)
        if ((channels & (1u << c)) != 0 && _chanUntil[c] < t + secs)
        {
            _chanUntil[c] = t + secs;
            _chanAct[c] = -1;
        }
    }
    /// <summary>Free what an act holds (it ended early).</summary>
    public void End(ArbiterAct a)
    {
        for (int c = 0; c < 32; c++)
        if ((a.Channels & (1u << c)) != 0 && _chanAct[c] == a.Id)
        {
            _chanUntil[c] = double.NegativeInfinity;
            _chanAct[c] = -1;
        }
    }
    /// <summary>Seconds until the channel is free (0 = free).</summary>
    public double Busy(int channel, double? now = null) => Math.Max(0, _chanUntil[channel] - (now ?? Now));
    /// <summary>The act holding a channel (null: free, or held without one).</summary>
    public ArbiterAct? Holder(int channel, double? now = null) => _chanUntil[channel] > (now ?? Now) && _chanAct[channel] >= 0 ? _acts[_chanAct[channel]] : null;
    public double SinceOnset(double? now = null) => (now ?? Now) - LastOnset;
    public double SinceAct(ArbiterAct a, double? now = null) => (now ?? Now) - a.Last;
    public int CountThisWindow(ArbiterAct a) => a.WinKey == Window ? a.WinCount : 0;
    public void Reset()
    {
        foreach (var a in _acts)
        {
            a.Last = double.NegativeInfinity;
            a.WinCount = 0;
            a.WinKey = int.MinValue;
            a.Granted = a.Refused = 0;
        }
        Array.Fill(_chanUntil, double.NegativeInfinity);
        Array.Fill(_chanAct, -1);
        foreach (var r in _actorLast)
        if (r != null)
            Array.Fill(r, double.NegativeInfinity);
        Budget = 0;
        LastOnset = double.NegativeInfinity;
        _lastFeed = double.NaN;
    }
}
