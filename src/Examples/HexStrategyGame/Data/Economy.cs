namespace HexStrategyGameApp;

/// <summary>
/// Per-civ economic state. Phase A: just gold and a per-turn delta. Phase C/D will
/// expand to trade routes, per-resource stockpiles, expense lines (army upkeep, etc.).
/// Tick() is called once per turn during EndTurn.
/// </summary>
public sealed class Economy
{
    public float Gold;
    public float GoldPerTurn;
    public float TradeVolume;

    public void Tick()
    {
        Gold += GoldPerTurn;
        if (Gold < 0) Gold = 0;
    }
}
