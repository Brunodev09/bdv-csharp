# Nova Roma — how to keep developing it

A Romestead-like: a Roman colonist in a pixel-art 3D world gathers, crafts, builds a town, recruits citizens, makes
offerings to the gods, follows quests and clears dungeons. It is a **code-first** game: a C# port of the
TypeScript original (`bdv-architect/nova-roma/src`). The world is generated in C#; the editor shows it while it runs.

Paths are relative to `src/Examples/NovaRoma/` unless they start with `tools/` or `docs/`. `assets/` is a symlink to
the shared art and data.

## Open it in the editor

```bash
tools/bdv-editor src/Examples/NovaRoma -- --quick --seed 1234                  # skip the menus (legionary, seed 1234)
tools/bdv-editor src/Examples/NovaRoma -- --quick --class <id> --seed 7
tools/bdv-editor src/Examples/NovaRoma -- --view game_quick --spawn wolf,boar    # a dev view (see below)
```

`--quick` dispatches a `new_game` with `GameApp.QuickOpts` (`Game/NovaRomaGame.cs:26-27`).

What you get in the editor:

- **Click the player, a citizen, a creature or a building.** Actors are `[Inspectable]` (`Game/Actor.cs:33`, covers
  `Player`, `Citizen`, `Creature`) and linked to their model root where it is made (`Game/Player.cs:85`,
  `Game/Citizens.cs:101`, `Game/Creature.cs:105`); so are buildings (`Game/Buildings.cs:109`), heavy items, drops
  and carts (`Game/Items.cs:61`, `:147`, `:175`), placed points of interest and their NPCs (`Game/Pois.cs:142`,
  `:367`). Select a model and **Linked objects** shows the game object: HP, AI state, inventory, job.
- **Game panel** (`EditorExt/NovaRomaEditor.cs`): status (day, hour, scene, HP, counts); lists — Player, Creatures,
  Citizens, Buildings, Points of interest, Dropped items, Game state (the save data); commands — **Give item**,
  **Spawn creature**, **Build here** (instant), **Recruit citizen**, **Set hour**, **Simulate seconds**,
  **Teleport player here**, **Heal player**. "Here" is the last ground point you clicked in the viewport.
- The game camera follows the player; to look elsewhere use the editor camera (**C**, **F** frames the selection).

## Module map (C# ← TypeScript)

| Folder | What | TS origin |
|---|---|---|
| `Contracts/` | types (`Contracts/Types.cs`: item, recipe, building, creature, god, quest defs) | `src/types.ts` |
| `Core/` | RNG, `Assets` (JSON + files), `Three` helpers, dev views, `Models.Create` | `src/core`, `src/gfx`, `src/models/index.ts` |
| `Data/` | `GameData.Load()` (`Data/GameData.cs:82`) | `src/data/*.ts` (exported) |
| `Game/` | the game: `GameApp` (state, systems, frame), `Player`, `Citizens`, `Creature`, `Buildings`, `Items`, `Pois`, `GodsQuests`, `Spawner`, `State`, self-tests | `src/game/*`, `src/main.ts` |
| `World/` | terrain and environment generation | `src/world` |
| `Nature/`, `Buildings/`, `Settlement/`, `Structures/`, `Characters/`, `Creatures/`, `Bosses/`, `Items/`, `Dungeon/` | models and generators (`Creatures/Creatures.cs:25`, `Buildings/Buildings.cs:22`, `Items/ItemModels.cs:185`) | `src/models/*` |
| `Vfx/`, `Audio/`, `Ui/` | effects, sound, UI panels | `src/vfx`, `src/audio`, `src/ui` |
| `EditorExt/` | the editor's Game panel | — |

**Boot** (`Program.cs`): `GameData.Load()` (`:19`), a dev view with `--view` (`:35`) or `new NovaRomaGame(cli)`
(`:38`). `NovaRomaGame.Init` runs a self-test (`--selftest`), or creates `GameApp` and calls `Start()`
(`Game/GameApp.cs:141`). A new game is `StartGame` (`Game/GameApp.cs:486`), which runs `StartGameSteps` over several
frames: world, nodes, player, items, buildings, settlement, quests (`Game/GameApp.cs:514-524`).

**Each frame**: `GameApp.Frame` (`Game/GameApp.cs:1263`) → `Update(dt)` (`:1349`, the systems in order) → camera.
`Simulate(dt)` (`:1340`) runs the same update without input or rendering (what the self-tests use).

## Data, and how to tweak it

`GameData.Load()` reads `assets/data/*.json` (exported from TS by `view=port&what=data`):

| File | Holds |
|---|---|
| `items.json` | `ITEMS` (+ `ITEM_IDS`): stack, value, tool/weapon stats |
| `recipes.json` | `RECIPES` (by id) and `RECIPE_LIST` (menu order) |
| `buildings.json` | `BUILDINGS` (levels, cost, job), `BUILDING_KINDS`, footprints, `STATION_OF` |
| `creatures.json` | `CREATURES`, `SPAWN_TABLES`, `BIOME_LEVEL` |
| `gods.json`, `quests.json`, `classes.json` | gods and offerings, quests, player classes |

Examples: wolf HP is `"hp": 45` in `"wolf"` (`assets/data/creatures.json:429`, scaled by level at spawn); the flint
axe is `assets/data/items.json:766`; the campfire's cost is in `"campfire"` → `levels[0].cost`
(`assets/data/buildings.json:3`). A recipe lives in both `RECIPES` and `RECIPE_LIST` (`assets/data/recipes.json:3`):
crafting reads the first, menus the second — edit both. Restart the run (Ctrl+R) to reload data.

The determinism self-test compares stats, loot and prices against `assets/meta/game_selftest.json` (recorded from
TS): balance changes fail it by design. The smoke view checks content counts (`Core/SmokeView.cs:30`: 166 items…) —
update them when you add content.

## How to add…

### A creature

1. A `CREATURES` entry in `assets/data/creatures.json` (copy `"wolf"`, `:429`), optionally in `SPAWN_TABLES` for
   a biome (read by `Game/Spawner.cs:49`).
2. Its model: `Creatures.CreateCreature` (`Creatures/Creatures.cs:25`); unknown kinds fall back to a wolf.
   Humanoids use `meta/char_kinds.json`; bosses are in `Bosses/`.
3. AI is data-driven: `Creature.OnActive` (`Game/Creature.cs:493`) dispatches the attack kinds (melee, aoe, ranged,
   summon, special).
4. In the editor: **Spawn creature** in the Game panel; `GameApp.SpawnCreature` (`Game/GameApp.cs:334`) in code.

### A building

1. `BUILDINGS` + `BUILDING_KINDS` (menu order) + footprint in `buildings.json`; `STATION_OF` if it crafts.
2. Its model: `Buildings.CreateBuilding` (`Buildings/Buildings.cs:22`) from `meta/bld_<kind>.json` GLBs, else a
   placeholder.
3. Placement and rules: `BuildingSystem.Place` (`Game/Buildings.cs:365`), `GameApp.StartBuild` (`Game/GameApp.cs:1021`).
4. In the editor: **Build here** (instant) places and finishes it at the clicked point.

### An item, a recipe, a quest, a god

- Item: `ITEMS` + `ITEM_IDS` (copy `flint_axe`), an icon `icons/<id>.png`, a model `models/item_<id>.glb` (else a
  fallback, `Items/ItemModels.cs:185`). **Give item** puts it in the inventory.
- Recipe: both `RECIPES` and `RECIPE_LIST`, with its station and unlock flags; crafting is `GameApp.Craft`
  (`Game/GameApp.cs:766`).
- Quest: a `QUESTS` entry (`next`/`requires`, objectives build/craft/gather/kill/recruit/offer/reach…); events and
  rewards in `Game/GodsQuests.cs`.
- God: a `GODS` entry plus the id lists in `Contracts/Types.cs`; offerings are `GodSystem.Offer` (`Game/GodsQuests.cs:19`).

## How to test it

```bash
cd src/Examples/NovaRoma
dotnet run -- --selftest all --shot /tmp/x.png --frames 100000   # determinism flow saveload combat progress economy town
dotnet run -- --selftest flow --shot /tmp/x.png --frames 100000  # one suite
dotnet run -- --view smoke --shot /tmp/s.png                     # data, models, bit-exact RNG → SMOKE PASS
```

Each suite prints `SELFTEST <name> PASS (N checks, 0 failed)` (`Game/SelfTests.cs:101`) and the run ends with
`SELFTEST ALL PASS — …`. `--shot` is required (the runner exits by itself; big `--frames` just keeps the window
alive until it does).

Dev views: `game_quick` (`--script chop|gather|walk|fight`, `--spawn k,k`, `--time`, `--zoom`), `cr_view --only wolf`,
`bld_buildings --only house --level 2`, `item_all`, `ui_game --panel build_menu`, and a `*_selftest` per module.

**Rules:** keep RNG call order (seeded `Rngs.Make` is bit-exact with TS); `Js.Random` is only where TS used
`Math.random` (creature yaw, model seeds), so live runs differ. Editor-only code never draws from game RNGs.

## Asking Claude effectively

- Select the model and press **Ctrl+Shift+C**; the context has the creation site with code and the linked
  `Creature`/`Citizen`/`BuildingInst` values.
- For balance, name the JSON entry and whether the determinism test may change.
- Claude can drive it headless: `tools/bdv-editor src/Examples/NovaRoma --offscreen -- --quick --seed 1234`, then

```bash
E=localhost:5330/editor
curl "$E/ext/run?cmd=Give%20item&item=flint_axe&count=1"
curl "$E/ext/run?cmd=Spawn%20creature&creature=wolf&level=3"
curl "$E/ext/list?list=Creatures&values=1"
curl "$E/screenshot?what=viewport&out=/tmp/nova.png"
```
