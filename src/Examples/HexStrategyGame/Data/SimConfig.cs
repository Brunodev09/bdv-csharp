using System.Text.Json;

namespace HexStrategyGameApp;

/// <summary>
/// Loads <c>assets/data/sim_config.json</c> and applies its values onto a
/// <see cref="Sim"/> instance. Every field is optional — null means "keep the
/// hardcoded default". This is the modder's main rebalancing knob: war pace,
/// expansion frequency, growth rates, infestation severity, vampire spawn rate,
/// trade economics, etc., all live in one JSON.
/// </summary>
public static class SimConfig
{
    public static int Apply(Sim sim, string jsonPath, Action<string>? log = null)
    {
        if (!File.Exists(jsonPath)) { log?.Invoke($"SimConfig: file not found at {jsonPath}"); return 0; }
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };
            var raw = JsonSerializer.Deserialize<RawConfig>(File.ReadAllText(jsonPath), opts);
            if (raw == null) return 0;
            int applied = 0;
            applied += Set(raw.DefaultQueueDepth, v => sim.DefaultQueueDepth = v);

            applied += Set(raw.HeroSpawnRate,    v => sim.HeroSpawnRate    = v);
            applied += Set(raw.MaxHeroesPerCiv,  v => sim.MaxHeroesPerCiv  = v);

            applied += Set(raw.CityCardSpawnRate, v => sim.CityCardSpawnRate = v);
            applied += Set(raw.CivCardSpawnRate,  v => sim.CivCardSpawnRate  = v);
            applied += Set(raw.MaxCardsPerCity,   v => sim.MaxCardsPerCity   = v);
            applied += Set(raw.MaxCardsPerCiv,    v => sim.MaxCardsPerCiv    = v);
            applied += Set(raw.DarknessDriftRate, v => sim.DarknessDriftRate = v);

            applied += Set(raw.ExpansionRate,           v => sim.ExpansionRate           = v);
            applied += Set(raw.EvilExpansionMultiplier, v => sim.EvilExpansionMultiplier = v);
            applied += Set(raw.CaravanMinPassengers,    v => sim.CaravanMinPassengers    = v);
            applied += Set(raw.CaravanGoldCost,         v => sim.CaravanGoldCost         = v);
            applied += Set(raw.ExpansionScanRadius,     v => sim.ExpansionScanRadius     = v);

            applied += Set(raw.CaveDensity,         v => sim.CaveDensity         = v);
            applied += Set(raw.GrowthFoodCost,      v => sim.GrowthFoodCost      = v);
            applied += Set(raw.GrowthGoldCost,      v => sim.GrowthGoldCost      = v);
            applied += Set(raw.GrowthBaseRate,      v => sim.GrowthBaseRate      = v);
            applied += Set(raw.GrowthMaxPercent,    v => sim.GrowthMaxPercent    = v);

            applied += Set(raw.SlaveHarvestMultiplier, v => sim.SlaveHarvestMultiplier = v);

            applied += Set(raw.InfestationSpawnChance,    v => sim.InfestationSpawnChance    = v);
            applied += Set(raw.VampireSeverityGrowth,     v => sim.VampireSeverityGrowth     = v);
            applied += Set(raw.VampireConvertsBase,       v => sim.VampireConvertsBase       = v);
            applied += Set(raw.OrcUndercityGrowth,        v => sim.OrcUndercityGrowth        = v);
            applied += Set(raw.OrcUndercityDarknessTick,  v => sim.OrcUndercityDarknessTick  = v);
            applied += Set(raw.CleanseGoldCostPerStep,    v => sim.CleanseGoldCostPerStep    = v);
            applied += Set(raw.InitialVampireHordes,      v => sim.InitialVampireHordes      = v);
            applied += Set(raw.VampireHordeSpawnChance,   v => sim.VampireHordeSpawnChance   = v);
            applied += Set(raw.VampireHordeStartStrength, v => sim.VampireHordeStartStrength = v);
            applied += Set(raw.VampireRisenHordeMaxStrength, v => sim.VampireRisenHordeMaxStrength = v);

            applied += Set(raw.CollapsePopBleedRatio, v => sim.CollapsePopBleedRatio = v);
            applied += Set(raw.CollapseGoldDrain,     v => sim.CollapseGoldDrain     = v);
            applied += Set(raw.CollapseGracePeriod,   v => sim.CollapseGracePeriod   = v);

            applied += Set(raw.BorderTensionPerTile,   v => sim.BorderTensionPerTile   = v);
            applied += Set(raw.WartimeRecruitChance,   v => sim.WartimeRecruitChance   = v);
            applied += Set(raw.WartimeArmyMinSize,     v => sim.WartimeArmyMinSize     = v);
            applied += Set(raw.WartimeArmyMaxSize,     v => sim.WartimeArmyMaxSize     = v);
            applied += Set(raw.SiegeTurnsToCapture,    v => sim.SiegeTurnsToCapture    = v);
            applied += Set(raw.WinnerCasualtyFraction, v => sim.WinnerCasualtyFraction = v);
            applied += Set(raw.PeaceCasualtyThreshold, v => sim.PeaceCasualtyThreshold = v);

            applied += Set(raw.TradeGoldPerDelivery,     v => sim.TradeGoldPerDelivery     = v);
            applied += Set(raw.TradeResourcePerDelivery, v => sim.TradeResourcePerDelivery = v);
            applied += Set(raw.TributeSlavesPerArrival,  v => sim.TributeSlavesPerArrival  = v);
            applied += Set(raw.TradeRouteChance,         v => sim.TradeRouteChance         = v);

            log?.Invoke($"SimConfig: applied {applied} override(s) from {Path.GetFileName(jsonPath)}");
            return applied;
        }
        catch (Exception ex)
        {
            log?.Invoke($"SimConfig: failed to load: {ex.Message}");
            return 0;
        }
    }

    private static int Set<T>(T? nullable, Action<T> apply) where T : struct
    {
        if (!nullable.HasValue) return 0;
        apply(nullable.Value);
        return 1;
    }

    // Optional-everything DTO. Nullable types so omitted JSON fields stay null
    // and the corresponding Sim default is preserved.
    private sealed class RawConfig
    {
        public int?   DefaultQueueDepth { get; set; }
        public float? HeroSpawnRate { get; set; }
        public int?   MaxHeroesPerCiv { get; set; }
        public float? CityCardSpawnRate { get; set; }
        public float? CivCardSpawnRate { get; set; }
        public int?   MaxCardsPerCity { get; set; }
        public int?   MaxCardsPerCiv { get; set; }
        public float? DarknessDriftRate { get; set; }
        public float? ExpansionRate { get; set; }
        public float? EvilExpansionMultiplier { get; set; }
        public int?   CaravanMinPassengers { get; set; }
        public float? CaravanGoldCost { get; set; }
        public int?   ExpansionScanRadius { get; set; }
        public float? CaveDensity { get; set; }
        public float? GrowthFoodCost { get; set; }
        public float? GrowthGoldCost { get; set; }
        public float? GrowthBaseRate { get; set; }
        public float? GrowthMaxPercent { get; set; }
        public float? SlaveHarvestMultiplier { get; set; }
        public float? InfestationSpawnChance { get; set; }
        public int?   VampireSeverityGrowth { get; set; }
        public int?   VampireConvertsBase { get; set; }
        public int?   OrcUndercityGrowth { get; set; }
        public float? OrcUndercityDarknessTick { get; set; }
        public float? CleanseGoldCostPerStep { get; set; }
        public int?   InitialVampireHordes { get; set; }
        public float? VampireHordeSpawnChance { get; set; }
        public int?   VampireHordeStartStrength { get; set; }
        public int?   VampireRisenHordeMaxStrength { get; set; }
        public float? CollapsePopBleedRatio { get; set; }
        public float? CollapseGoldDrain { get; set; }
        public int?   CollapseGracePeriod { get; set; }
        public float? BorderTensionPerTile { get; set; }
        public float? WartimeRecruitChance { get; set; }
        public int?   WartimeArmyMinSize { get; set; }
        public int?   WartimeArmyMaxSize { get; set; }
        public int?   SiegeTurnsToCapture { get; set; }
        public float? WinnerCasualtyFraction { get; set; }
        public float? PeaceCasualtyThreshold { get; set; }
        public float? TradeGoldPerDelivery { get; set; }
        public float? TradeResourcePerDelivery { get; set; }
        public int?   TributeSlavesPerArrival { get; set; }
        public float? TradeRouteChance { get; set; }
    }
}
