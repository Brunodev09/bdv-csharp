# Netherreign — how to keep developing it

A Ruinarch-like: you are a demon lord on a living map of villages, villagers with needs and relations, beasts and
monsters; you corrupt it with spells, afflictions, demonic structures and minions. It is a **code-first** game:
a C# port of the TypeScript original (`bdv-architect/netherreign/src`), bit-exact with it. The world is built in
C#, not in scene files, so the editor shows it while it runs rather than as files to edit.

Everything below is relative to `src/Examples/Netherreign/` unless it starts with `tools/` or `docs/`.

## Open it in the editor

```bash
tools/bdv-editor src/Examples/Netherreign -- --quick --seed 7          # a quick game, seed 7 (what the gates use)
tools/bdv-editor src/Examples/Netherreign -- --quick --arch lich --size large
dotnet run --project src/Examples/Netherreign -- --quick --seed 7 --editor   # no host: F1 toggles, no hot reload
```

- `--quick` skips the menu (`Game/NetherreignGame.cs:48`, settings from `QuickSettings`, `Game/NetherreignGame.cs:53`):
  `--arch`, `--mode`, `--size small|medium|large`, `--seed`, `--omni`. Without `--seed` the world is random.
- Capture flags for shots: `--hours N --hour H --fire x,z --at x,z --zoom Z --paused --nohud` (`ApplyCaptureFlags`,
  `Game/NetherreignGame.cs:110`).

What you get in the editor:

- **Click a villager, monster, building or item** on the map. The first click selects its view
  (`views/chars/villager#12`); the Inspector shows *Created at `Characters/VillagerView.cs:216`* and, under
  **Linked objects**, the `Character` behind it (`Alys#2356`: needs, statuses, relations, task, memory). Every
  entity class is `[Inspectable]` (`Kernel/Entities.cs:65`, `:238`, `:301`, `:352`, `:379`, `:400`) and every view is
  linked to its entity where it is built (`Game/GameViews.cs:92` characters, `:197` items/decor, `:285` structures,
  `:387` chaos orbs).
- **Game panel** (`EditorExt/NetherreignEditor.cs`): the status line (day, clock, speed, villagers, creatures, mana),
  lists — Villagers, Creatures, Dead, Settlements, Factions, Structures, Items & decor, Chaos orbs, Powers — and
  commands: **Step hours**, **Set speed**, **Grant power**, **Max mana**, **Cast power here** (on the inspected
  entity, else the last ground tile you clicked), **Spawn creature** (at the clicked point). Double-clicking a list
  item moves the game's own map camera to it (`Dbg.Focus`, `Game/NetherreignGame.cs:193`).
- The map camera is the game's; for free orbiting press **C** (editor camera) or **T** (top-down).

## Module map (C# ← TypeScript)

| Folder | What | TS origin |
|---|---|---|
| `Contracts/` | shared types: `CreatureKinds` (`Contracts/Types.cs:237`), `PowerDef` (`:583`), `EntityRef` (`:612`) | `src/types.ts` |
| `Data/` | `GameData.Load()` (`Data/GameData.cs:98`) reads `assets/data/*.json` | `src/data/*.ts` (exported) |
| `Core/` | RNG (`Rng.cs`), `Models` registry (`Core/Models.cs:29` `CreaturesFor`), dev views | `src/core`, `src/models/index.ts`, `src/viewer` |
| `Kernel/` | the simulation: `Sim` (`Kernel/Sim.cs`), `GameSession` (`Kernel/GameSession.cs`), entities, tasks, brain, status, combat, fire, save | `src/game/*`, `src/core/clock.ts` |
| `Sim/Life`, `Sim/Social`, `Sim/Powers`, `Sim/Beasts` | the four sim modules (`GameSession.DefaultModules`, `Kernel/GameSession.cs:28`) | `src/sim/*` |
| `Game/` | the app: `NetherreignGame` (boot), `NetherApp` (frame loop), `GameViews` (entities → nodes), `MapCamera` | `src/main.ts`, `src/game/game.ts`, `src/game/views.ts` |
| `World/`, `Nature/`, `Village/`, `Demonic/`, `Landmarks/`, `Characters/`, `Beasts/`, `Fiends/`, `Monsters/` | the 3D models | `src/models/*` |
| `Vfx/`, `Audio/`, `Ui/` | effects, sound, HUD | `src/vfx`, `src/audio`, `src/ui` |
| `EditorExt/` | the editor's Game panel | — |

The port's rules and history are in `PORT.md` and `Kernel/KERNEL.md`.

**Boot** (`Program.cs`): `GameData.Load()` (`:19`), a dev view with `--view` (`:39`) or `new NetherreignGame(cli)`
(`:42`). `NetherreignGame.Init` (`Game/NetherreignGame.cs:26`) runs the kernel/integration self-tests and exits
(`:30-31`), or creates the app and starts a quick game. A new game is `GameSession.NewGame`
(`Kernel/GameSession.cs:48`): generate the world, create the `Sim`, install the four modules and the core powers,
place the portal, then `OnWorldReady` builds the views (`Game/NetherApp.cs:110`).

**Each frame**: `NetherApp.Frame` (`Game/NetherApp.cs:329`) → `Sim.Update` (`Kernel/Sim.cs:220`, at most 1.5 game
minutes per call) → `Sim.Step` (`Kernel/Sim.cs:234`: hour/day events, player, each character's statuses, task and
brain, then the systems) → views, VFX, camera. One game hour is 15 real seconds at 1×.

## Data, and how to tweak it

All balance lives in `assets/data/*.json`, loaded once by `GameData.Load()` (`Data/GameData.cs:98`):

| File | Holds |
|---|---|
| `powers.json` | every power (`POWER_LIST`: kind, targeting, 4 levels of mana/charges/damage…), demon structure stats |
| `actors.json` | villager classes, creatures (`CREATURE_DEFS`: hp, damage, speed…), talents |
| `traits.json` | traits and statuses |
| `world.json` | village structures, items, crops/trees per biome, landmark spawns, goals |
| `archetypes.json` | the demon lord archetypes and their starting powers |

Examples: Meteor's level-1 mana is `levels[0].mana` of the `"id": "meteor"` entry (`assets/data/powers.json:4`,
`"mana": 150`); a wolf's HP is `"hp"` in `"wolf"` (`assets/data/actors.json:591`). Restart the run (Ctrl+R in the
editor) to load the new values — data loads once per process start.

**Careful:** these numbers are exported from the TypeScript game. The determinism and parity self-tests compare
against recordings of the TS game, so a balance change makes them fail by design. Re-record the references from
TS (`src/viewer/views/port_game.ts`, `port_integration.ts`) or accept the failure for that suite.

Try values live first: inspect a `Character` and drag its `Hp`; inspect `GameData.Powers` in the **Objects** panel, or edit `powers.json` in **Data Tables**.

## How to add…

### A power (spell)

1. Data: add an entry to `POWER_LIST` in `assets/data/powers.json` (copy `meteor`, `:4`) and its id to the spell
   list (`SPELL_IDS` in the same file → `GameData.SpellIds`, `Data/GameData.cs:113`). Afflictions go in the affliction ids.
2. Behaviour: register a handler in one of `Sim/Powers/Powers*.cs`, e.g. next to Meteor
   (`Sim/Powers/PowersSpells.cs:94`): `R.Register(PowerHandler.Do("my_spell", ctx => { … }));`. Installed by
   `PowersSim.InstallAll` (`Sim/Powers/PowersModule.cs:109`). Without a handler the kernel answers *Not implemented
   yet.* (`Kernel/Sim.cs:579`).
3. Grant it: an archetype's start list (`assets/data/archetypes.json`) or `Player.Grant` (`Kernel/Player.cs:94`).
4. Test it in the editor: **Grant power** → **Cast power here** in the Game panel.

### A creature

1. Data: a `CREATURE_DEFS` entry in `assets/data/actors.json` (copy `"wolf"`, `:591`) and its kind in
   `CreatureKinds` (`Contracts/Types.cs:237`: beasts, demon fiends or monster fiends).
2. Model: `Models.CreaturesFor` (`Core/Models.cs:29`) picks the model family; beasts in `Beasts/`, monsters in
   `Monsters/`, fiends in `Fiends/`.
3. AI: beasts and monsters are dispatched by kind in `BeastsModule.Dispatch` (`Sim/Beasts/BeastsModule.cs:51`).
4. Spawn: `K.CreateCreature` (`Kernel/Spawn.cs:107`) + `GameWorld.AddChar` (`Kernel/GameWorld.cs:68`), or the bridge
   `beasts.spawnCreature` (initialises the AI). In the editor: **Spawn creature**.

### A status or trait

Add it to `traits.json` and register its behaviour with `K.StatusHooks.Register(id, new StatusHook { … })`
(`Kernel/Status.cs:5`); see `PowersElements.cs` for examples.

### A behaviour (what villagers decide to do)

`K.Brain.Register(new Behavior("module.id", applies, propose))` (`Kernel/Brain.cs:42`). Tasks are built from steps
in `Kernel/Tasks.cs`. Registries reset with every new `Sim`: register in a module's `Install`.

## How to test it

```bash
cd src/Examples/Netherreign
dotnet run -- --selftest kernel        # determinism vs TS, boot, soak, economy → "SELFTEST KERNEL PASS"
dotnet run -- --selftest int:replay    # all four modules vs the TS recording → "SELFTEST INT PASS"
dotnet run -- --selftest flow          # the real app: boot → views → powers → save/load → game over → "SELFTEST GAME PASS"
dotnet run -- --selftest parity        # the real app stays bit-exact with TS for the seed-7 quick game
```

(`Kernel/KernelSelfTest.cs:33`, `Game/IntegrationSelfTest.cs:26`, `Game/GameSelfTests.cs:86`.) Kernel and int tests
exit with 0/1; the app tests exit with 0/1 when run without `--shot`.

Dev views (`dotnet run -- --view <name>`): `smoke`, `game_kernel --seed 7 --hours 48`, `powers_demo --demo spells`,
`bst_lineup`, `mon_gallery`, `vil_town`, `ui_hud`… `--views` lists them all. With the live host:
`tools/bdv-shot src/Examples/Netherreign out.png -- --view vil_town`.

**Bit-exactness rules** (`Kernel/KERNEL.md`, `PORT.md`): one `w.Rng()` per TS call in the same order, stable
`OrderBy` (never `List.Sort`), `JsMap` insertion order, `JsMath` for JS number semantics. Editor-only code (the
extension, `[Inspectable]`, `Inspectables.Link`) never touches the RNG — that is why the suites stay green.

## Asking Claude effectively

- Select the thing and press **Ctrl+Shift+C**: the markdown has the node path, creation site with code, values,
  and (after **Find owners**) the `Character` behind it. Paste it with your question ("why does this villager
  idle?").
- Name the data file and key for balance changes ("meteor level 1 mana in `assets/data/powers.json:4`").
- Say whether parity must hold. "Keep `--selftest kernel` and `parity` passing" makes Claude keep RNG order.
- Claude can drive the editor itself (`tools/bdv-editor src/Examples/Netherreign --offscreen -- --quick --seed 7`):

```bash
E=localhost:5330/editor
curl "$E/ext/list?list=Villagers&limit=5"                 # the extension's lists
curl "$E/ext/run?cmd=Step%20hours&hours=6"                # its commands
curl "$E/ext/inspect?list=Villagers&index=0"              # a Character's values
curl "$E/tree?path=views/chars&depth=1"; curl "$E/inspect?path=views/chars/villager%230"
curl "$E/screenshot?what=viewport&out=/tmp/nr.png"
```
