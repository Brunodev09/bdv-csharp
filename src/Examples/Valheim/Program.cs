using BdvEngine;
using ValheimLike;

// Migrated to the unified engine. Fully qualified only during the transition, while the old
// BdvEngine.Engine still exists.
var engine = new Engine(new ValheimGame(), new EngineConfig
{
    Title = "BdvEngine — Valheim-like (vertical slice)",
    Width = 1280,
    Height = 720,
    ShowStats = true,
});
engine.Run();
