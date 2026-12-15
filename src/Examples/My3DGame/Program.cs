using BdvEngine;
using My3DGameApp;

// Migrated to the unified engine. `Engine` is fully qualified only because the
// old `BdvEngine.Engine` still exists during the transition; it drops the qualifier once the old
// engines are deleted.
var engine = new Engine(
    new My3DGame(),
    new EngineConfig { Title = "BdvEngine 3D", ShowStats = true });
engine.Run();
