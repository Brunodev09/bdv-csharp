#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine.Core/BdvEngine.Core.csproj
// [wyrdmark-nav] Streamed navigation gate (BdvEngine.Navigation in BdvEngine.Core: what a dedicated server links).
//
//   dotnet run -c Release tools/check_nav.cs            (-- --only build,edit,crowd …  to run sections)
//
// In-process, CPU only. The scene: a synthetic rolling terrain (TerrainData + a provider — ENGINE TEST RIG ground), WYRDMARK's
// EXPORTED building pieces as obstacles (the collider boxes of src/Examples/Wyrdmark/Data/pieces.json — the data the TS game
// collides with; cross-checked against the port-assets GLB bounds), agent classes from WYRDMARK's 87 creature sizes
// (Data/creatures.json radius / height / walk / run / turn), Jolt characters (BdvEngine.Physics3D) walking the paths.
//   classes   the 87 creatures mapped onto 8 agent types (5 land sizes, villager, 2 swimmers, 1 amphibious)
//   build     tile build time per chunk (per cell-size group), memory, polygons; determinism (two builds, job vs inline)
//   pieces    a walled base (stakewalls + a wood gate) and a house: paths go round / through the gate, never through a collider
//   multi     stairs to an upper floor (multi-level columns), a troll that does not fit under the gate lintel
//   links     auto jump / drop links off a platform; a door link: a villager opens it, a monster does not; disabled = closed
//   water     a lake: land types go round the deep water and wade the shallows, a fish stays in it, a shore creature crosses
//   edit      dig a trench through a raised ridge → only the touched tiles rebuild, latency, main-thread cost, the new route;
//             place / demolish a wall → the route closes / reopens
//   hier      1.2 km paths: hierarchical vs flat search (expansions, µs), an unreachable goal refused by the coarse graph
//   threads   10 000 path queries from the job workers == serial, µs per query
//   crowd     200 agents (8 creature kinds in 4 classes, Jolt characters) round the walled base and through the dug trench (dug while
//             they walk: corridors rebuilt, replanned): arrivals, no agent stuck > 2 s, crowd ms, 0 B per update
//   alloc     path queries and crowd updates allocate nothing once warm; crowd determinism (two integrated runs)
using GateKit;
using BdvEngine;
using BdvEngine.Navigation;
using BdvEngine.Physics3D;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (int i = 0; i < args.Length; i++) if (args[i] == "--only" && i + 1 < args.Length) foreach (var s in args[++i].Split(',')) only.Add(s.Trim());
bool Run(string name) => only.Count == 0 || only.Contains(name);
const float DT = 1 / 60f;
string dataDir = Path.Combine(Gate.Root, "src/Examples/Wyrdmark/Data");
string portAssets = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    + "/Desktop/Work/bdv-architect/wyrdmark/port-assets";
var pieces = Rig.LoadPieces(Path.Combine(dataDir, "pieces.json"));
var creatures = Rig.LoadCreatures(Path.Combine(dataDir, "creatures.json"));
Gate.Info($"data        : {pieces.Count} piece collider sets, {creatures.Count} creatures (WYRDMARK Data/, exported from the TS registries)");

// ─────────────────────────────── classes ───────────────────────────────
if (Run("classes") || Run("crowd"))
{
    using var w = Rig.NewWorld(out var nav, out _); using var navLife = nav;
    var counts = new Dictionary<string, int>();
    int mapped = 0, flyers = 0, still = 0, fits = 0;
    foreach (var c in creatures)
    {
        if (c.Flies) { flyers++; continue; }
        if (c.Walk <= 0 && c.Run <= 0) { still++; continue; }
        var medium = c.Swims ? (c.MaxDepth >= 30 && c.Id.StartsWith("fish") || c.Ai == "swimmer" || c.Id is "sea_wyrm" or "cinder_eel" ? NavMedium.Water : NavMedium.Amphibious) : NavMedium.Land;
        int t = nav.TypeFor(c.Radius, c.Height, medium);
        var ty = nav.Types[t];
        counts[ty.Name] = counts.GetValueOrDefault(ty.Name) + 1; mapped++;
        if (ty.Radius + 1e-4f >= c.Radius && ty.Height + 1e-4f >= c.Height) fits++;
    }
    Gate.Info($"classes     : {mapped} walking/swimming creatures → " + string.Join(", ", counts.OrderBy(k => nav.Types.First(t => t.Name == k.Key).Index).Select(k => $"{k.Key} {k.Value}")) + $" ({flyers} flyers steer freely, {still} stationary)");
    foreach (var t in nav.Types) Gate.Info($"              type {t.Index}: {t}");
    Gate.Check("every walking creature fits its class (radius and height)", fits == mapped, $"{fits}/{mapped}");
}

// ─────────────────────────────── build ───────────────────────────────
if (Run("build"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    Rig.Base(w, pieces, new Vector3(0, 0, 0), terrain);
    Rig.Forest(w, terrain, new Vector2(-40, 40), 24, seed: 7);
    int n = nav.RequestArea(new Vector3(0, 0, 0), 60);
    var sw = Stopwatch.StartNew();
    nav.BuildNow();
    double wall = sw.Elapsed.TotalMilliseconds;
    var perGroup = new List<double>[nav.CellGroups.Count]; var perGroupWall = new List<double>[nav.CellGroups.Count];
    for (int g = 0; g < perGroup.Length; g++) { perGroup[g] = new(); perGroupWall[g] = new(); }
    var raster = new List<double>();
    foreach (var t in nav.Types)
        foreach (var tile in nav.TilesOf(t.Index))
            if (t.Group >= 0 && nav.CellGroups[t.Group].Types[0] == t.Index) { perGroup[t.Group].Add(tile.GroupBuildCpuMs); perGroupWall[t.Group].Add(tile.GroupBuildMs); raster.Add(tile.RasterMs); }
    int polys = 0, links = 0; long bytes = nav.Stats.Bytes;
    foreach (var t in nav.Types) foreach (var tile in nav.TilesOf(t.Index)) { polys += tile.PolyCount; links += tile.LinkCount; }
    Gate.Info($"build       : {n} tiles × {nav.Types.Count} types ({nav.CellGroups.Count} cell sizes) in {wall:F0} ms wall on {Jobs.GraphWorkers} workers; {polys} polys, {links} links, {bytes / 1024} KB");
    for (int g = 0; g < perGroup.Length; g++)
        if (perGroup[g].Count > 0)
            Gate.Info($"              cell {nav.CellGroups[g].CellSize:0.##} m ({nav.CellGroups[g].Types.Length} types, margin {nav.CellGroups[g].Border} cells): CPU {Rig.Range(perGroup[g])} ms per 32 m tile on its worker (wall {Rig.Range(perGroupWall[g])}){(ThreadCpu.Available ? "" : " [no thread CPU clock: wall]")}");
    Gate.Info($"              rasterisation share: {Rig.Range(raster)} ms");
    Gate.Check("all requested tiles built", nav.Stats.Tiles == n * nav.Types.Count, $"{nav.Stats.Tiles}/{n * nav.Types.Count}");
    Gate.Check("a 32 m tile costs < 50 ms of worker CPU per cell-size group (median; CPU time, not wall: the machine's load does not count)", perGroup.Where(p => p.Count > 0).All(p => Rig.Median(p) < 50), string.Join(" / ", perGroup.Where(p => p.Count > 0).Select(p => $"{Rig.Median(p):F1}")));
    // determinism: a second world, built inline on this thread (no jobs) → identical tile hashes
    using var w2 = Rig.NewWorld(out var nav2, out var terrain2);
    Rig.Base(w2, pieces, new Vector3(0, 0, 0), terrain2);
    Rig.Forest(w2, terrain2, new Vector2(-40, 40), 24, seed: 7);
    nav2.RequestArea(new Vector3(0, 0, 0), 60); nav2.BuildNow();
    int same = 0, total = 0;
    foreach (var t in nav.Types)
        foreach (var tile in nav.TilesOf(t.Index))
        {
            total++;
            if (nav2.TryGetTile(t.Index, tile.Tx, tile.Tz, out var t2) && Rig.Hash(tile) == Rig.Hash(t2)) same++;
        }
    Gate.Check("tile builds are deterministic (two worlds, same inputs → identical tiles)", same == total, $"{same}/{total}");
}

// ─────────────────────────────── pieces ───────────────────────────────
if (Run("pieces"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var gate = Rig.Base(w, pieces, Vector3.Zero, terrain);
    nav.RequestArea(Vector3.Zero, 50); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index;
    var path = new NavPathResult();
    var outside = Rig.Ground(terrain, -30, 0); var inside = Rig.Ground(terrain, 0, 0);
    bool ok = nav.FindPath(med, outside, inside, path);
    float len = path.Length();
    bool viaGate = path.Points.Any(p => Vector3.Distance(p.Position with { Y = 0 }, gate with { Y = 0 }) < 4f);
    int through = Rig.PathThroughColliders(w, path, 0.5f);
    Gate.Info($"pieces      : walled base 24 × 24 m of stakewalls (48 + gate), path outside → inside {path.Status} {len:F1} m, {path.Count} points, via the gate {viaGate}");
    Gate.Info($"              GLB bounds vs collider boxes: {Rig.BoundsReport(portAssets, pieces, ["stakewall", "wood_gate", "wood_wall_2x2", "wood_floor_2x2", "wood_stair", "wood_door"])}");
    Gate.Check("into the walled base only through its gate", ok && path.Status == NavPathStatus.Complete && viaGate, $"{path.Status}, {len:F1} m");
    Gate.Check("the path never passes through a collider (rays at 0.5 m along every segment)", through == 0, $"{through} blocked segments");
    var around = new NavPathResult();
    nav.FindPath(med, Rig.Ground(terrain, -30, 0), Rig.Ground(terrain, 30, 5), around);
    Gate.Check("round the base outside the walls", around.Status == NavPathStatus.Complete && Rig.PathThroughColliders(w, around, 0.5f) == 0, $"{around.Length():F1} m");
}

// ─────────────────────────────── multi ───────────────────────────────
if (Run("multi"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var deck = Rig.Deck(w, pieces, new Vector3(200, 0, 200), terrain, out var stairFoot);
    var gate = Rig.Base(w, pieces, new Vector3(260, 0, 200), terrain);
    nav.RequestArea(new Vector3(230, 0, 200), 60); nav.BuildNow();
    int small = nav.Types.First(t => t.Name == "small").Index, med = nav.Types.First(t => t.Name == "medium").Index, huge = nav.Types.First(t => t.Name == "huge").Index;
    var p = new NavPathResult();
    bool up = nav.FindPath(med, stairFoot + new Vector3(0, 0, 4), deck, p);
    float topY = p.Count > 0 ? p.Points[^1].Position.Y : 0;
    Gate.Info($"multi       : ground → upper deck {p.Status} {p.Length():F1} m, end y {topY:F2} (deck {deck.Y:F2})");
    Gate.Check("up the exported stairs onto the upper floor", up && p.Status == NavPathStatus.Complete && MathF.Abs(topY - deck.Y) < 0.3f, $"y {topY:F2}");
    // under the deck: 1.8 m headroom — a small creature walks there, the deck above is another layer of the same columns
    bool lowFound = nav.FindNearest(small, deck with { Y = deck.Y - 2 }, out var lowRef, out var lowPt, 0.5f, 0.6f);
    bool hiFound = nav.FindNearest(small, deck, out var hiRef, out var hiPt, 0.5f, 0.6f);
    Gate.Check("multi-level columns: under the deck and on it are different polygons", lowFound && hiFound && lowRef != hiRef && hiPt.Y - lowPt.Y > 1.5f, $"{lowPt.Y:F2} / {hiPt.Y:F2}");
    // the gate lintel (3.93 m): a troll (4.6 m) goes round to nowhere — the base is closed for it; a medium goes through
    var pin = new NavPathResult(); var tin = new NavPathResult();
    nav.FindPath(med, Rig.Ground(terrain, 230, 200), Rig.Ground(terrain, 260, 200), pin);
    nav.FindPath(huge, Rig.Ground(terrain, 230, 200), Rig.Ground(terrain, 260, 200), tin);
    Gate.Check("a troll does not fit under the gate (height), a medium does", pin.Status == NavPathStatus.Complete && tin.Status != NavPathStatus.Complete, $"medium {pin.Status}, troll {tin.Status}");
}

// ─────────────────────────────── links ───────────────────────────────
if (Run("links"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var c = new Vector3(-200, 0, 200);
    Rig.Platforms(w, terrain, c, out var top1, out var top2, out var below);
    var (doorOut, doorIn) = Rig.House(w, pieces, c + new Vector3(0, 0, 30), terrain, out var leaf);
    nav.RequestArea(c + new Vector3(0, 0, 15), 50); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index, vil = nav.Types.First(t => t.Name == "villager").Index;
    int autoLinks = 0; foreach (var tile in nav.TilesOf(med)) autoLinks += tile.LinkCount;
    var p = new NavPathResult();
    nav.FindPath(med, top1, top2, p);
    bool jumped = p.Points.Any(x => x.IsLinkStart && x.LinkType == NavLinkType.Jump);
    var d = new NavPathResult();
    nav.FindPath(med, top1, below, d);
    bool dropped = d.Points.Any(x => x.IsLinkStart && x.LinkType == NavLinkType.Drop);
    Gate.Info($"links       : {autoLinks} auto links (medium); platform → platform {p.Status} jump {jumped}; platform → ground {d.Status} drop {dropped}");
    Gate.Check("auto jump link across the 0.6 m gap between the 2 m platforms", p.Status == NavPathStatus.Complete && jumped, p.Status.ToString());
    Gate.Check("auto drop link off the 2 m platform", d.Status == NavPathStatus.Complete && dropped, d.Status.ToString());
    var door = nav.AddLink(NavLinkDesc.Make(doorOut, doorIn, NavLinkType.Door, bidirectional: true, flags: NavLinkFlags.Doors));
    var v = new NavPathResult(); var m = new NavPathResult();
    nav.FindPath(vil, doorOut + new Vector3(0, 0, -6), doorIn, v, new NavQueryOptions { LinkFlags = NavLinkFlags.All });
    nav.FindPath(vil, doorOut + new Vector3(0, 0, -6), doorIn, m, new NavQueryOptions { LinkFlags = NavLinkFlags.All & ~NavLinkFlags.Doors });
    bool viaDoor = v.Points.Any(x => x.IsLinkStart && x.GameLink && x.LinkType == NavLinkType.Door);
    nav.SetLinkEnabled(door, false);
    var closed = new NavPathResult();
    nav.FindPath(vil, doorOut + new Vector3(0, 0, -6), doorIn, closed, new NavQueryOptions { LinkFlags = NavLinkFlags.All });
    Gate.Info($"              closed house (exported walls + door, the leaf a static collider): villager {v.Status} via door {viaDoor}; monster {m.Status}; door disabled {closed.Status}");
    Gate.Check("a door link: the villager opens it", v.Status == NavPathStatus.Complete && viaDoor, v.Status.ToString());
    Gate.Check("monsters do not open doors (partial path to the door)", m.Status == NavPathStatus.Partial, m.Status.ToString());
    Gate.Check("a disabled door is closed for everyone", closed.Status == NavPathStatus.Partial, closed.Status.ToString());
}

// ─────────────────────────────── water ───────────────────────────────
if (Run("water"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var lake = Rig.LakeCenter;
    nav.RequestArea(lake, 80); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index, fish = nav.Types.First(t => t.Name == "fish").Index, amph = nav.Types.First(t => t.Name == "shore").Index;
    var a = lake + new Vector3(-60, 0, 0); var b = lake + new Vector3(60, 0, 0);
    a.Y = terrain.HeightAt(a.X, a.Z); b.Y = terrain.HeightAt(b.X, b.Z);
    var land = new NavPathResult(); nav.FindPath(med, a, b, land);
    float deepest = 0, shallowLen = 0;
    for (int i = 0; i + 1 < land.Count; i++)
        for (float s = 0; s < 1; s += 0.05f)
        {
            var q = Vector3.Lerp(land[i].Position, land[i + 1].Position, s);
            float depth = 0 - terrain.HeightAt(q.X, q.Z);
            deepest = MathF.Max(deepest, depth);
            if (depth > 0) shallowLen += Vector3.Distance(land[i].Position, land[i + 1].Position) * 0.05f;
        }
    var swim = new NavPathResult(); nav.FindPath(fish, lake + new Vector3(-15, 0, 0), lake + new Vector3(15, 0, 5), swim);
    float shallowest = float.MaxValue;
    foreach (var pt in swim.Points) shallowest = MathF.Min(shallowest, 0 - terrain.HeightAt(pt.Position.X, pt.Position.Z));
    var fishOut = new NavPathResult(); nav.FindPath(fish, lake, a, fishOut);
    var cross = new NavPathResult(); nav.FindPath(amph, a, b, cross);
    float maxDepth = 0; for (int i = -40; i <= 40; i += 2) for (int j = -40; j <= 40; j += 2) maxDepth = MathF.Max(maxDepth, -terrain.HeightAt(lake.X + i, lake.Z + j));
    Gate.Info($"water       : lake (sea level 0, {maxDepth:F1} m deep): land {land.Status} {land.Length():F0} m (straight 120), deepest water crossed {deepest:F2} m, wading {shallowLen:F1} m");
    Gate.Info($"              fish {swim.Status} {swim.Length():F0} m, shallowest point {shallowest:F2} m; fish to land {fishOut.Status}; shore creature across {cross.Status} {cross.Length():F0} m");
    Gate.Check("land types never enter water deeper than their wade depth (1.2 m)", land.Status == NavPathStatus.Complete && deepest <= 1.25f, $"{deepest:F2} m");
    Gate.Check("a fish stays in water deeper than 0.8 m", swim.Status == NavPathStatus.Complete && shallowest >= 0.75f, $"{shallowest:F2} m");
    Gate.Check("a fish cannot leave the water", fishOut.Status != NavPathStatus.Complete, fishOut.Status.ToString());
    Gate.Check("a shore creature swims straight across", cross.Status == NavPathStatus.Complete && cross.Length() < land.Length() - 10, $"{cross.Length():F0} vs {land.Length():F0} m");
}

if (only.Contains("waterdbg"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var lake = Rig.LakeCenter;
    nav.RequestArea(lake, 80); nav.BuildNow();
    foreach (var name in new[] { "fish", "shore", "medium" })
    {
        int ty = nav.Types.First(t => t.Name == name).Index;
        var byArea = new Dictionary<byte, int>(); int comps = 0, tiles = 0;
        foreach (var tile in nav.TilesOf(ty)) { tiles++; comps += tile.ComponentCount; for (int p = 0; p < tile.PolyCount; p++) byArea[tile.PolyArea(p)] = byArea.GetValueOrDefault(tile.PolyArea(p)) + 1; }
        Console.WriteLine($"  {name}: {tiles} tiles, {comps} comps, polys by area " + string.Join(", ", byArea.Select(k => $"{NavArea.Name(k.Key)} {k.Value}")));
    }
    for (int dx = -40; dx <= 40; dx += 8) Console.Write($"{dx}:{-terrain.HeightAt(lake.X + dx, lake.Z):F1} ");
    Console.WriteLine();
    int f = nav.Types.First(t => t.Name == "fish").Index;
    foreach (var q in new[] { lake + new Vector3(-15, 0, 0), lake + new Vector3(15, 0, 5), lake, lake + new Vector3(-8, 0, 0) })
    {
        bool ok = nav.FindNearest(f, q, out var r, out var pt, 2, 3);
        nav.TryGetTile(f, r.TileKey, out var tl);
        Console.WriteLine($"  fish nearest {q.X - lake.X},{q.Z - lake.Z} depth {-terrain.HeightAt(q.X, q.Z):F2}: {ok} {r} y {pt.Y:F2} comp {(ok ? tl.PolyComponent(r.Poly) : -1)}");
    }
}

// ─────────────────────────────── edit ───────────────────────────────
if (Run("edit"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    Rig.Ridge(terrain, 48);
    var hf = Rig.Heightfields(w, terrain, -96, -64, 128, 64);
    nav.RequestArea(new Vector3(0, 0, 0), 70); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index;
    var from = Rig.Ground(terrain, 20, 0); var to = Rig.Ground(terrain, 70, 0);
    var before = new NavPathResult(); nav.FindPath(med, from, to, before);
    long builds0 = nav.Stats.Builds;
    int resident = nav.Stats.ResidentTiles;
    // dig the trench (5 m wide, level brushes along the ridge) — what a player's hoe does
    var sw = Stopwatch.StartNew();
    Rig.DigTrench(terrain, 48, 0, 2.5f);
    double editMs = sw.Elapsed.TotalMilliseconds;
    Rig.RefreshHeightfields(w, terrain, hf);
    // run ticks until the rebuild is installed; measure each Update's main-thread CPU and the gaps between Updates
    var updates = new List<double>(); int frames = 0; double maxGap = 0; long lastU = Stopwatch.GetTimestamp();
    nav.Stats.InstallDelayMaxMs = 0; nav.Stats.RebuildCpuMaxMs = 0;
    double lat = 0; sw.Restart();
    do
    {
        long nowU = Stopwatch.GetTimestamp(); maxGap = Math.Max(maxGap, (nowU - lastU) * 1000.0 / Stopwatch.Frequency); lastU = nowU;
        nav.Update(); updates.Add(nav.Stats.UpdateCpuMs); frames++; if (!nav.Idle) Thread.Sleep(1);
    } while (!nav.Idle && frames < 20000);
    lat = sw.Elapsed.TotalMilliseconds;
    long rebuilt = (nav.Stats.Builds - builds0) / nav.CellGroups.Count;
    var after = new NavPathResult(); nav.FindPath(med, from, to, after);
    Gate.Info($"edit        : trench dug ({editMs:F2} ms brush): {rebuilt} of {resident} tiles rebuilt, installed {lat:F1} ms after the edit (wall; latency stat {nav.Stats.RebuildLatencyMs:F1} ms); " +
              $"rebuild CPU {nav.Stats.RebuildCpuMaxMs:F1} ms per tile group on its worker; picked up {nav.Stats.InstallDelayMaxMs:F2} ms after it finished (Updates every ≤ {maxGap:F1} ms); main thread {updates.Max() * 1000:F0} µs CPU max per Update");
    Gate.Info($"              route before {before.Status} (ridge closed), after {after.Status} {after.Length():F1} m through the trench");
    Gate.Check("only the tiles the edit touches are rebuilt", rebuilt > 0 && rebuilt <= 4, $"{rebuilt} tiles");
    Gate.Check("rebuild on the main thread ≤ 1 frame budget (< 1 ms of CPU per Update, a 60 Hz frame is 16.7)", updates.Max() < 1.0, $"{updates.Max() * 1000:F0} µs");
    // (the build stamps its finish just before the job graph marks it complete: picked up by the next Update, or the one after when
    //  that hand-off straddles an Update)
    Gate.Check("the edit is navigable as soon as its rebuild finishes (navigation adds ≤ 2 Update intervals)", nav.Stats.InstallDelayMaxMs <= 2 * maxGap + 1, $"{nav.Stats.InstallDelayMaxMs:F2} ms, Updates every ≤ {maxGap:F1} ms");
    Gate.Check("a rebuild costs < 50 ms of worker CPU (navigable within 3 frames on a machine with a core free)", nav.Stats.RebuildCpuMaxMs < 50, $"{nav.Stats.RebuildCpuMaxMs:F1} ms CPU (wall {lat:F1} ms)");
    Gate.Check("the ridge blocked the way, the dug trench opens it", before.Status != NavPathStatus.Complete && after.Status == NavPathStatus.Complete, $"{before.Status} → {after.Status}");
    // build a wall across the trench mouth, then demolish it
    var wall = Rig.Place(w, pieces, "stone_wall_2x2", Rig.Ground(terrain, 48, -1.5f) - new Vector3(0, 0.2f, 0), MathF.PI / 2);
    var wall2 = Rig.Place(w, pieces, "stone_wall_2x2", Rig.Ground(terrain, 48, 0.5f) - new Vector3(0, 0.2f, 0), MathF.PI / 2);
    var wall3 = Rig.Place(w, pieces, "stone_wall_2x2", Rig.Ground(terrain, 48, 2.5f) - new Vector3(0, 0.2f, 0), MathF.PI / 2);
    long b1 = nav.Stats.Builds;
    nav.BuildNow();
    var blocked = new NavPathResult(); nav.FindPath(med, from, to, blocked);
    long wallTiles = (nav.Stats.Builds - b1) / nav.CellGroups.Count;
    w.RemoveBody(wall); w.RemoveBody(wall2); w.RemoveBody(wall3);
    nav.BuildNow();
    var reopened = new NavPathResult(); nav.FindPath(med, from, to, reopened);
    Gate.Info($"              stone walls (exported colliders) across the trench: {wallTiles} tiles rebuilt, route {blocked.Status}; demolished: {reopened.Status}");
    Gate.Check("building a wall closes the route, demolishing reopens it", blocked.Status != NavPathStatus.Complete && reopened.Status == NavPathStatus.Complete && wallTiles <= 4, $"{blocked.Status} → {reopened.Status}, {wallTiles} tiles");
}

// ─────────────────────────────── stream ───────────────────────────────
if (Run("stream"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    var streamer = new BdvEngine.Streaming.WorldStreamer("nav-gate") { BudgetMs = 2 };
    var layer = nav.StreamLayer("nav", radius: 80);
    streamer.Add(layer);
    int med = nav.Types.First(t => t.Name == "medium").Index;
    var frameMs = new List<double>(); int pathsOk = 0, pathsTried = 0, maxResident = 0, notYet = 0; double waitedMs = 0;
    var res = new NavPathResult();
    var wait = new Stopwatch();
    void Tick(Vector3 p)
    {
        double c0 = ThreadCpu.Ms();
        streamer.SetFocus(p, Vector3.UnitX, new Vector3(10, 0, 0));
        streamer.Update(DT);
        nav.Update();
        Jobs.PumpMain();
        frameMs.Add(ThreadCpu.Ms() - c0);
    }
    for (int f = 0; f < 60 * 40; f++)
    {
        var p = new Vector3(-300 + f * (10f / 60f), 0, 0);            // 10 m/s along +x for 40 s: 400 m of simulated travel
        Tick(p);
        maxResident = Math.Max(maxResident, nav.Stats.ResidentTiles);
        if (f > 300 && f % 30 == 0)
        {
            // the simulation runs faster than real time (and the workers may be starved by other processes): a query waits until
            // the streamer reports the area around the focus built — what is tested is that streamed tiles path correctly
            if (!streamer.Ready(45)) notYet++;
            wait.Restart();
            while (!streamer.Ready(45) && wait.Elapsed.TotalSeconds < 60) { Tick(p); Thread.Sleep(1); }
            waitedMs += wait.Elapsed.TotalMilliseconds;
            var a = Rig.Ground(terrain, p.X - 30, p.Z - 20); var b = Rig.Ground(terrain, p.X + 30, p.Z + 25);
            pathsTried++;
            if (nav.FindPath(med, a, b, res) && res.Status == NavPathStatus.Complete) pathsOk++;
        }
        if (f % 4 == 0) Thread.Sleep(1);   // let the workers breathe (a real frame is 16 ms)
    }
    int behind = nav.TilesOf(med).Count(t => t.OriginX + t.Size < -300 + 2400 * (10f / 60f) - 140);
    Gate.Info($"stream      : focus 400 m at 10 m/s through a WorldStreamer layer (radius 80 m): resident ≤ {maxResident} tiles, {nav.Stats.Builds} tile builds, " +
              $"{pathsOk}/{pathsTried} 60 m paths around the focus complete ({notYet} of them waited {waitedMs:F0} ms in all for the tiles ahead: the loop runs faster than real time); main thread CPU (streamer + nav.Update) {Rig.Range(frameMs)} ms; {behind} stale tiles left behind");
    Gate.Check("tiles stream with the focus (paths near it always complete, nothing left behind)", pathsOk == pathsTried && pathsTried > 0 && behind == 0, $"{pathsOk}/{pathsTried}, {behind} stale");
    Gate.Check("streaming navigation costs < 1 ms of main-thread CPU (p95)", frameMs.OrderBy(x => x).ElementAt((int)(frameMs.Count * 0.95)) < 1.0, Rig.Range(frameMs));
    streamer.Clear();   // waits for running prepares (they query the physics world disposed next)
}

// ─────────────────────────────── hier ───────────────────────────────
if (Run("hier"))
{
    var terrain = new TerrainData(new Rig.Hills());
    using var nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = float.NaN }) { Terrain = terrain };
    var med = nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f, CellSize = 0.5f });
    for (int tx = -20; tx < 20; tx++) for (int tz = -2; tz < 2; tz++) nav.Request(tx, tz);
    var sw = Stopwatch.StartNew(); nav.BuildNow(); double bt = sw.Elapsed.TotalMilliseconds;
    var a = Rig.Ground(terrain, -600, 0); var b = Rig.Ground(terrain, 600, 10);
    var ph = new NavPathResult(); var pf = new NavPathResult();
    nav.FindPath(med.Index, a, b, ph, new NavQueryOptions { Hierarchical = true }); nav.FindPath(med.Index, a, b, pf, new NavQueryOptions { Hierarchical = false, MaxNodes = 200000 });
    double th = Rig.TimeUs(() => nav.FindPath(med.Index, a, b, ph, new NavQueryOptions { Hierarchical = true }), 20);
    double tf = Rig.TimeUs(() => nav.FindPath(med.Index, a, b, pf, new NavQueryOptions { Hierarchical = false, MaxNodes = 200000 }), 20);
    // an island: the far end walled off by a moat dug all round (unreachable)
    Rig.Moat(terrain, new Vector2(500, 0), 14);
    nav.BuildNow();
    var island = Rig.Ground(terrain, 500, 0);
    var pu = new NavPathResult();
    double tu = Rig.TimeUs(() => nav.FindPath(med.Index, a, island, pu, new NavQueryOptions { Hierarchical = true }), 10);
    double treach = Rig.TimeUs(() => nav.IsReachable(med.Index, a, island), 50);
    Gate.Info($"hier        : 160 tiles built in {bt:F0} ms; 1.2 km path: hierarchical {ph.Expanded} + {ph.CoarseExpanded} coarse nodes, {th:F0} µs, {ph.Length():F0} m | flat {pf.Expanded} nodes, {tf:F0} µs, {pf.Length():F0} m");
    Gate.Info($"              unreachable island (moat dug round it): path {pu.Status} in {tu:F0} µs; IsReachable {nav.IsReachable(med.Index, a, island)} in {treach:F1} µs");
    Gate.Check("hierarchical paths cross tiles and stay near-optimal (≤ 5 % longer than flat)", ph.Status == NavPathStatus.Complete && pf.Status == NavPathStatus.Complete && ph.Length() <= pf.Length() * 1.05f, $"{ph.Length():F0} vs {pf.Length():F0} m");
    Gate.Check("hierarchical search expands fewer polygons than flat", ph.Expanded < pf.Expanded, $"{ph.Expanded} vs {pf.Expanded}");
    Gate.Check("an unreachable goal is refused by the coarse graph", pu.Status == NavPathStatus.Partial && !nav.IsReachable(med.Index, a, island), pu.Status.ToString());
}

// ─────────────────────────────── threads ───────────────────────────────
if (Run("threads"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    Rig.Base(w, pieces, Vector3.Zero, terrain);
    Rig.Forest(w, terrain, new Vector2(-40, 40), 24, seed: 3);
    nav.RequestArea(Vector3.Zero, 80); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index;
    const int N = 10000;
    var rng = new Random(11);
    var qa = new Vector3[N]; var qb = new Vector3[N];
    for (int i = 0; i < N; i++) { qa[i] = Rig.Ground(terrain, rng.Next(-70, 70), rng.Next(-70, 70)); qb[i] = Rig.Ground(terrain, rng.Next(-70, 70), rng.Next(-70, 70)); }
    var serial = new ulong[N]; var par = new ulong[N];
    var res = new NavPathResult();
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < N; i++) { nav.FindPath(med, qa[i], qb[i], res); serial[i] = Rig.Hash(res); }
    double ts = sw.Elapsed.TotalMilliseconds;
    var tls = new ThreadLocal<NavPathResult>(() => new NavPathResult());
    sw.Restart();
    Jobs.For(N, 32, (s, e) => { var r = tls.Value!; for (int i = s; i < e; i++) { nav.FindPath(med, qa[i], qb[i], r); par[i] = Rig.Hash(r); } });
    double tp = sw.Elapsed.TotalMilliseconds;
    int diff = 0; for (int i = 0; i < N; i++) if (serial[i] != par[i]) diff++;
    Gate.Info($"threads     : {N} paths: serial {ts:F0} ms ({ts * 1000 / N:F1} µs each), on {Jobs.Workers + 1} threads {tp:F0} ms ({tp * 1000 / N:F2} µs each wall)");
    Gate.Check("parallel path queries from the job workers == serial", diff == 0, $"{diff} differ");
}

// ─────────────────────────────── crowd ───────────────────────────────
if (Run("crowd"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    Rig.Ridge(terrain, 48);
    var hf = Rig.Heightfields(w, terrain, -128, -96, 160, 96);
    Rig.Base(w, pieces, Vector3.Zero, terrain);
    nav.RequestArea(new Vector3(0, 0, 0), 120); nav.BuildNow();
    var crowd = new NavCrowd(nav);
    var chars = new Dictionary<int, PhysicsCharacter>();
    // 200 creatures of four WYRDMARK classes (eight creature kinds), their own radius / height / run speed / turn rate
    string[] roster = ["grimling", "wight", "frostwolf", "bloodtick", "barkbrute", "gloamtroll", "drowned", "skorn_strawman"];
    var rng = new Random(5);
    int made = 0;
    var byClass = new Dictionary<string, int>();
    for (int gz = 0; gz < 20 && made < 200; gz++)
        for (int gx = 0; gx < 10 && made < 200; gx++)
        {
            var c = creatures.First(x => x.Id == roster[(gx + gz * 3) % roster.Length]);
            int type = nav.TypeFor(c.Radius, c.Height);
            var spawn = Rig.Ground(terrain, -90 + gx * 3.2f, -32 + gz * 3.3f);
            var prm = NavCrowdParams.For(nav.Types[type], speed: c.Run, turnDegrees: c.Turn, radius: c.Radius, height: c.Height);
            prm.StopDistance = MathF.Max(1.5f, c.Radius + 0.5f);   // TS creature.ts: wander arrives within 1.5 m (search 2, return 3)
            int id = crowd.Add(spawn, 0, prm);
            crowd.SetTarget(id, Rig.Ground(terrain, 66 + (made % 10) * 4.5f, -45 + (made / 10) * 4.5f));
            chars[id] = w.CreateCharacter(new CharacterDesc { Radius = c.Radius, Height = MathF.Max(c.Height, 2 * c.Radius + 0.1f), Mass = 80 }, spawn + new Vector3(0, 0.05f, 0));
            byClass[nav.Types[type].Name] = byClass.GetValueOrDefault(nav.Types[type].Name) + 1;
            made++;
        }
    Gate.Info($"crowd       : {made} agents ({string.Join(", ", byClass.Select(k => $"{k.Key} {k.Value}"))}) west of the walled base; goals east of a ridge (no way through yet)");
    var steer = new List<double>(); var waits = new List<double>(); var allocs = new List<long>(); var stepMs = new List<double>();
    bool dug = false; int arrivedAt = -1; double digAt = 0; int replansAfterDig = 0;
    int steps = 60 * 180;
    var arrivedT = new Dictionary<int, float>();
    int stuckLogs = 0; var stuckLogged = new HashSet<int>();
    for (int s = 0; s < steps; s++)
    {
        if (!dug && s == 60 * 6)
        {
            Rig.DigTrench(terrain, 48, 0, 2.5f); Rig.RefreshHeightfields(w, terrain, hf); dug = true; digAt = s * DT;
            nav.BuildNow();   // reproducible runs: the rebuild lands on this tick (its asynchronous latency is the edit section's)
            replansAfterDig = (int)crowd.Stats.Replans;
        }
        foreach (var (id, ch) in chars) crowd.SetPosition(id, ch.Position);
        crowd.Update(DT);
        if (s > 120) { steer.Add(crowd.Stats.UpdateMs - crowd.Stats.PathWaitMs); waits.Add(crowd.Stats.PathWaitMs); allocs.Add(crowd.Stats.AllocatedBytes); }
        foreach (var (id, ch) in chars)
        {
            var a = crowd[id];
            if (a.State == NavAgentState.OnLink) ch.Teleport(a.LinkPosition, resetVelocity: false);
            else if (a.Landed) ch.Teleport(a.LinkTo, resetVelocity: false);
            else ch.Move(a.Wish, a.WantsHop && ch.Grounded ? 6 : 0);
        }
        var st = Stopwatch.StartNew();
        w.Step(DT);
        stepMs.Add(st.Elapsed.TotalMilliseconds);
        nav.Update();
        foreach (var a in crowd.Agents) if (a.State == NavAgentState.Arrived && a.Path.Status == NavPathStatus.Complete && !arrivedT.ContainsKey(a.Id)) arrivedT[a.Id] = s * DT;
        foreach (var a in crowd.Agents)
            if (a.StuckClearTime > 1.8f && stuckLogs < 4 && !stuckLogged.Contains(a.Id))
            {
                stuckLogged.Add(a.Id); stuckLogs++;
                var nx = a.Corner < a.Path.Count ? a.Path[a.Corner].Position : default;
                int near = crowd.Agents.Count(o => o != a && Vector2.Distance(new(o.Position.X, o.Position.Z), new(a.Position.X, a.Position.Z)) < a.Params.Radius + o.Params.Radius + 1.5f);
                Gate.Info($"                [t {s * DT:F1}] agent {a.Id} {nav.Types[a.Params.Type].Name} at {a.Position.X:F1},{a.Position.Z:F1} {a.State} corner {a.Corner}/{a.Path.Count} → {nx.X:F1},{nx.Z:F1} (target {Vector3.Distance(a.Position, a.Target):F1} m) wish {a.Wish.Length():F2} yaw {a.Yaw:F2} near {near} walls {a.Walls2D} stuckClear {a.StuckClearTime:F2}");
            }
        if (crowd.Stats.Arrived == made && arrivedAt < 0) { arrivedAt = s; break; }
    }
    int arrived = crowd.Stats.Arrived;
    int stuck2 = crowd.Agents.Count(a => a.MaxStuckClear > 2f);
    float maxImm = crowd.Agents.Max(a => a.MaxImmobile), maxClear = crowd.Agents.Max(a => a.MaxStuckClear);
    var worst = crowd.Agents.OrderByDescending(a => a.MaxStuckClear).First();
    float simT = (arrivedAt < 0 ? steps : arrivedAt) * DT;
    var at = arrivedT.Values.OrderBy(x => x).ToList();
    string Pct(double q) => at.Count == 0 ? "-" : $"{at[Math.Min(at.Count - 1, (int)(at.Count * q))]:F0}";
    Gate.Info($"              trench dug at {digAt:F0} s; {arrived}/{made} arrived by {simT:F0} s (arrival times: half by {Pct(0.5)} s, 90 % by {Pct(0.9)} s, last {Pct(1)} s); replans {crowd.Stats.Replans} ({crowd.Stats.Replans - replansAfterDig} after the dig)");
    Gate.Info($"              longest immobile with the way clear (stuck) {maxClear:F2} s (agent {worst.Id} {nav.Types[worst.Params.Type].Name} at {worst.Position.X:F0},{worst.Position.Z:F0}); longest wait in the crowd {maxImm:F2} s ({crowd.Agents.Count(a => a.MaxImmobile > 2f)} agents queued > 2 s)");
    Gate.Info($"              crowd update on the main thread {Rig.Range(steer)} ms for {made} agents ({Rig.Median(steer) * 1000 / made:F1} µs each; replans run on the workers between updates, waited for {Rig.Range(waits)} ms — the gate's loop has no 16 ms render frame to hide them in); physics step {Rig.Range(stepMs)} ms");
    if (arrived < made || stuck2 > 0)
        foreach (var a in crowd.Agents.Where(a => a.MaxStuckClear > 2).Concat(crowd.Agents.Where(a => a.State != NavAgentState.Arrived && a.MaxStuckClear <= 2)).Take(12))
        {
            var nx = a.Corner < a.Path.Count ? a.Path[a.Corner].Position : default;
            if (a.MaxStuckClear > 2)
            {
                var ch = chars[a.Id]; Span<BodyHandle> hits = stackalloc BodyHandle[16];
                int nh = w.OverlapSphere(ch.Position + new Vector3(0, a.Params.Radius + 0.05f, 0), a.Params.Radius + 0.15f, hits);
                var desc = new List<string>();
                for (int i = 0; i < nh; i++) { var (mn, mx) = w.GetBounds(hits[i]); desc.Add($"{(w.IsCharacter(hits[i]) ? "char" : w.MotionOf(hits[i]).ToString())} [{mn.X:F1},{mn.Y:F1},{mn.Z:F1}]-[{mx.X:F1},{mx.Y:F1},{mx.Z:F1}]"); }
                var dirw = a.Wish.LengthSquared() > 1e-4f ? Vector3.Normalize(a.Wish) : Vector3.UnitX;
                bool ahead = w.SphereCast(ch.Position + new Vector3(0, a.Params.Radius + 0.1f, 0), a.Params.Radius * 0.9f, dirw, 1f, out var sh);
                nav.FindNearest(a.Params.Type, a.Position, out var pr, out var pp, 1, 2);
                Gate.Info($"                  on mesh {pr} at {pp.X:F2},{pp.Z:F2}; walls: " + string.Join(" ", Enumerable.Range(0, a.Walls2D).Select(i => { var (wa, wb, wo) = a.Wall(i); return $"[{wa.X:F2},{wa.Y:F2}→{wb.X:F2},{wb.Y:F2} out {wo.X:F0},{wo.Y:F0}]"; })));
                if (nav.TryGetTile(a.Params.Type, pr.TileKey, out var tt))
                {
                    tt.PolyRect(pr.Poly, out var x0, out var z0, out var x1, out var z1);
                    var (fe, ec) = tt.PolyEdges(pr.Poly);
                    Gate.Info($"                  its poly rect [{x0:F2},{z0:F2}]-[{x1:F2},{z1:F2}] edges: " + string.Join(" ", Enumerable.Range(fe, ec).Select(e => { tt.EdgeWorld(pr.Poly, e, out var ea, out var eb); return $"{tt.EdgeKind(e)}:[{ea.X:F2},{ea.Z:F2}→{eb.X:F2},{eb.Z:F2}]"; })));
                    for (int k = 0; k < a.Path.Count; k++) Gate.Info($"                  path[{k}] {a.Path[k].Position.X:F2},{a.Path[k].Position.Y:F2},{a.Path[k].Position.Z:F2} link {a.Path[k].Link}");
                }
                Gate.Info($"                  physics at it: {string.Join("; ", desc)} | ahead {(ahead ? $"{(w.IsCharacter(sh.Body) ? "char" : w.MotionOf(sh.Body).ToString())} at {sh.Distance:F2} m n=({sh.Normal.X:F2},{sh.Normal.Y:F2},{sh.Normal.Z:F2})" : "clear")} vel {ch.Velocity.Length():F2} mode {ch.Mode}");
            }
            Gate.Info($"                agent {a.Id} {nav.Types[a.Params.Type].Name} r {a.Params.Radius:F2} at {a.Position.X:F1},{a.Position.Y:F1},{a.Position.Z:F1} {a.State} path {a.Path.Status} {a.Path.Count} pts corner {a.Corner} → {nx.X:F1},{nx.Y:F1},{nx.Z:F1} wish {a.Wish.Length():F2} yaw {a.Yaw:F2} stuck {a.MaxStuckClear:F1}/{a.MaxImmobile:F1} replans {a.Replans} target {a.Target.X:F0},{a.Target.Z:F0} grounded {chars[a.Id].Grounded}");
        }
    Gate.Check("all 200 agents arrive (round the base, through the dug trench)", arrived == made, $"{arrived}/{made}");
    Gate.Check("no agent stuck for more than 2 s (immobile with no agent ahead)", stuck2 == 0, $"{stuck2} agents, longest {maxClear:F2} s");
    Gate.Check("the crowd update allocates nothing once warm", allocs.Skip(60).All(b => b == 0), $"max {allocs.Skip(60).DefaultIfEmpty().Max()} B, {allocs.Skip(60).Count(b => b > 0)} of {allocs.Count - 60} updates allocated, {allocs.Skip(60).Sum()} B total");
}

// ─────────────────────────────── alloc ───────────────────────────────
if (Run("alloc"))
{
    using var w = Rig.NewWorld(out var nav, out var terrain); using var navLife = nav;   // nav first (waits for its builds), then physics
    Rig.Base(w, pieces, Vector3.Zero, terrain);
    nav.RequestArea(Vector3.Zero, 60); nav.BuildNow();
    int med = nav.Types.First(t => t.Name == "medium").Index;
    var r = new NavPathResult();
    var a = Rig.Ground(terrain, -40, -10); var b = Rig.Ground(terrain, 30, 20);
    for (int i = 0; i < 50; i++) nav.FindPath(med, a, b, r);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) nav.FindPath(med, a, b, r);
    long per = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
    Gate.Check("a path query allocates nothing once warm", per == 0, $"{per} B per query");
    // crowd determinism: two integrated runs (no physics) of 150 agents → identical positions
    ulong RunCrowd()
    {
        var crowd = new NavCrowd(nav) { Integrate = true };
        var rr = new Random(9);
        for (int i = 0; i < 150; i++)
        {
            var p = Rig.Ground(terrain, -55 + (i % 15) * 2.2f, -20 + (i / 15) * 2.2f);
            int id = crowd.Add(p, 0, NavCrowdParams.For(nav.Types[med], 4f));
            crowd.SetTarget(id, Rig.Ground(terrain, 40 + (i % 10) * 2, -15 + (i / 10) * 2));
        }
        for (int s = 0; s < 600; s++) crowd.Update(DT);
        ulong h = 1469598103934665603UL;
        foreach (var ag in crowd.Agents) { h = (h ^ (ulong)BitConverter.SingleToInt32Bits(ag.Position.X)) * 1099511628211UL; h = (h ^ (ulong)BitConverter.SingleToInt32Bits(ag.Position.Z)) * 1099511628211UL; }
        return h;
    }
    ulong h1 = RunCrowd(), h2 = RunCrowd();
    Gate.Check("crowd steering is deterministic (two runs, parallel workers)", h1 == h2, $"{h1:x16} / {h2:x16}");
}

// ─────────────────────────────── visual (the debug view, on the gate's backend: GL by default, --webgpu) ───────────────────────────────
if (only.Contains("visual"))
{
    string shot = Gate.TempFile($"nav_{Gate.Backend}.png");
    string run = Gate.RunSketch("sketches/nav_world.cs", "--shot", shot, "--frames", "120", "--size", "1280x720", "--view", "top", "--agents", "60", "--nostats");
    bool saved = File.Exists(shot);
    int fill = 0, walls = 0, crossings = 0, agents = 0, n = 0;
    if (saved)
    {
        var img = GateImage.Load(shot);
        for (int y = 0; y < img.Height; y += 2)
            for (int x = 0; x < img.Width; x += 2)
            {
                var (r, g, b) = img[x, y]; n++;
                if (b > r + 25 && b > g - 10) fill++;                  // the polygon tint (blue ground)
                if (r > 170 && g < 90 && b < 90) walls++;              // walls / ledges (red)
                if (r > 170 && g > 150 && b < 90) crossings++;         // tile crossings (yellow)
                if (g > 170 && r < 120 && b < 140) agents++;           // walking agents (green)
            }
    }
    int tiles = Gate.Int(run, @"(\d+) tiles resident");
    Gate.Info($"visual      : {Gate.Backend}: shot {(saved ? shot : "missing")}; polygon tint {100.0 * fill / Math.Max(1, n):F0} % of the frame, wall px {walls}, crossing px {crossings}, agent px {agents}; {tiles} tiles");
    Gate.Check($"the debug view draws the mesh, walls, tile crossings and agents ({Gate.Backend})", saved && fill > n / 5 && walls > 50 && crossings > 50 && agents > 20, $"{fill}/{n} {walls} {crossings} {agents}");
    if (saved)
    {
        string kept = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            + "/Desktop/Work/bdv-architect/wyrdmark/shots/engine-nav";
        File.Copy(shot, Path.Combine(kept, $"nav_gate_top_{Gate.Backend}.png"), true);
    }
}

return Gate.Report("NAV PASS — streamed tiles from terrain + Physics3D, incremental rebuilds, classes, links, water, hierarchical paths, ORCA crowds",
                   "NAV FAIL");

// ═════════════════════════════════════════ the rig ═════════════════════════════════════════
static class Rig
{
    public sealed class Hills : ITerrainProvider
    {
        public int MaskLayers => 0;
        public TerrainBounds Bounds => new(-4096, -4096, 4096, 4096, -20, 40);
        public void Sample(in TerrainGrid g, Span<float> h, Span<byte> m) { for (int j = 0; j < g.Nz; j++) for (int i = 0; i < g.Nx; i++) h[j * g.Nx + i] = Height(g.X(i), g.Z(j)); }
        public float Height(double x, double z)
        {
            double h = 4 + 1.2 * Math.Sin(x / 23) * Math.Cos(z / 31) + 0.6 * Math.Sin((x - z) / 11);
            // the lake: a basin about 4.5 m below sea level at its centre (the hills ripple its bed)
            double dx = x - LakeCenter.X, dz = z - LakeCenter.Z, d = Math.Sqrt(dx * dx + dz * dz);
            if (d < 50) { double t = 1 - d / 50; h -= 10 * (t * t * (3 - 2 * t)); }
            return (float)h;
        }
    }
    public static readonly Vector3 LakeCenter = new(400, 0, -300);

    public static PhysicsWorld3D NewWorld(out NavWorld nav, out TerrainData terrain)
    {
        terrain = new TerrainData(new Hills());
        var w = new PhysicsWorld3D(new Physics3DSettings { TickRate = 60, Deterministic = true });   // reproducible crowd runs
        nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = 0 }) { Terrain = terrain, Physics = w };
        // WYRDMARK creature classes (radius / height cover Data/creatures.json; climb 0.45 + slope 52° = its character)
        nav.AddType(new NavAgentType { Name = "small", Radius = 0.3f, Height = 1.0f, CellSize = 0.25f, JumpUp = 0.5f });
        nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f, CellSize = 0.25f });
        nav.AddType(new NavAgentType { Name = "villager", Radius = 0.4f, Height = 1.8f, CellSize = 0.25f, LinkFlags = NavLinkFlags.All, Selectable = false });
        nav.AddType(new NavAgentType { Name = "large", Radius = 0.75f, Height = 2.8f, CellSize = 0.5f });
        nav.AddType(new NavAgentType { Name = "huge", Radius = 1.4f, Height = 4.6f, CellSize = 0.5f, JumpDistance = 1.5f, JumpUp = 0.6f });
        nav.AddType(new NavAgentType { Name = "boss", Radius = 3.4f, Height = 12.5f, CellSize = 1f, AutoLinks = false });
        nav.AddType(new NavAgentType { Name = "fish", Radius = 0.45f, Height = 0.6f, CellSize = 0.5f, Medium = NavMedium.Water, AutoLinks = false });
        nav.AddType(new NavAgentType { Name = "sea", Radius = 1.6f, Height = 2.5f, CellSize = 1f, Medium = NavMedium.Water, AutoLinks = false });
        var shore = nav.AddType(new NavAgentType { Name = "shore", Radius = 0.35f, Height = 0.6f, CellSize = 0.25f, Medium = NavMedium.Amphibious, MaxWadeDepth = 40 });
        shore.AreaCost[NavArea.Shallow] = 1f;   // a shore creature does not mind the shallows
        return w;
    }

    public static Vector3 Ground(TerrainData t, float x, float z) => new(x, t.HeightAt(x, z), z);

    // ── WYRDMARK data ──
    public sealed record Box(Vector3 C, Vector3 S, float R);
    public static Dictionary<string, List<Box>> LoadPieces(string path)
    {
        var d = new Dictionary<string, List<Box>>();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var p in doc.RootElement.GetProperty("pieces").EnumerateArray())
        {
            var list = new List<Box>();
            if (p.TryGetProperty("colliders", out var cs))
                foreach (var c in cs.EnumerateArray())
                {
                    if (c.TryGetProperty("sensor", out var sn) && sn.ValueKind == JsonValueKind.True) continue;
                    var cc = c.GetProperty("c"); var ss = c.GetProperty("s");
                    list.Add(new Box(new Vector3(cc[0].GetSingle(), cc[1].GetSingle(), cc[2].GetSingle()), new Vector3(ss[0].GetSingle(), ss[1].GetSingle(), ss[2].GetSingle()),
                                     c.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetSingle() : 0));
                }
            d[p.GetProperty("id").GetString()!] = list;
        }
        return d;
    }
    public sealed record Creature(string Id, string Ai, float Radius, float Height, float Walk, float Run, float Turn, bool Swims, bool Flies, float MaxDepth);
    public static List<Creature> LoadCreatures(string path)
    {
        var l = new List<Creature>();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var c in doc.RootElement.GetProperty("creatures").EnumerateArray())
        {
            float F(string k, float def = 0) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : def;
            bool swims = false, flies = false; float maxDepth = 1.2f;
            if (c.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                if (d.TryGetProperty("swims", out var s) && s.ValueKind == JsonValueKind.True) swims = true;
                if (d.TryGetProperty("flies", out var f) && f.ValueKind == JsonValueKind.True) flies = true;
                if (d.TryGetProperty("maxDepth", out var md) && md.ValueKind == JsonValueKind.Number) maxDepth = md.GetSingle();
            }
            if (c.TryGetProperty("swims", out var s2) && s2.ValueKind == JsonValueKind.True) swims = true;
            if (c.TryGetProperty("flies", out var f2) && f2.ValueKind == JsonValueKind.True) flies = true;
            if (c.TryGetProperty("maxDepth", out var md2) && md2.ValueKind == JsonValueKind.Number) maxDepth = md2.GetSingle();
            l.Add(new Creature(c.GetProperty("id").GetString()!, c.TryGetProperty("ai", out var ai) ? ai.GetString() ?? "" : "", F("radius", 0.4f), F("height", 1.8f), F("walk", 1.5f), F("run", 4f), F("turn", 300), swims, flies, maxDepth));
        }
        return l;
    }

    /// <summary>A piece as ONE static body: a compound of its exported collider boxes, at a position (feet) and yaw.</summary>
    public static BodyHandle Place(PhysicsWorld3D w, Dictionary<string, List<Box>> pieces, string id, Vector3 at, float yaw)
    {
        var boxes = pieces[id];
        var cb = PhysicsShape.Compound();
        foreach (var b in boxes) cb.Box(b.S * 0.5f, b.C, Quaternion.CreateFromAxisAngle(Vector3.UnitY, b.R));
        var shape = cb.Build();
        return w.CreateBody(RigidBodyDesc.Static(shape, at, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)));
    }

    /// <summary>The walled base: a 24 × 24 m ring of exported stakewalls (2 m each) with a wood gate (4 m) in the east side. Returns the gate centre.</summary>
    public static Vector3 Base(PhysicsWorld3D w, Dictionary<string, List<Box>> pieces, Vector3 c, TerrainData t)
    {
        const float half = 12;
        for (int i = 0; i < 12; i++)
        {
            float u = -half + 1 + i * 2;
            Place(w, pieces, "stakewall", Ground(t, c.X + u, c.Z - half) - new Vector3(0, 0.2f, 0), 0);                  // north side, facing out
            Place(w, pieces, "stakewall", Ground(t, c.X + u, c.Z + half) - new Vector3(0, 0.2f, 0), MathF.PI);
            Place(w, pieces, "stakewall", Ground(t, c.X - half, c.Z + u) - new Vector3(0, 0.2f, 0), MathF.PI / 2);
            if (i == 5 || i == 6) continue;   // the gate's 4 m
            Place(w, pieces, "stakewall", Ground(t, c.X + half, c.Z + u) - new Vector3(0, 0.2f, 0), -MathF.PI / 2);
        }
        var g = Ground(t, c.X + half, c.Z);
        Place(w, pieces, "wood_gate", g - new Vector3(0, 0.1f, 0), MathF.PI / 2);
        return g;
    }

    /// <summary>Exported stairs up to a 4 × 4 m deck of floor pieces on posts (2 m). Returns the deck's centre (top).</summary>
    public static Vector3 Deck(PhysicsWorld3D w, Dictionary<string, List<Box>> pieces, Vector3 c, TerrainData t, out Vector3 stairFoot)
    {
        float gy = t.HeightAt(c.X - 1, c.Z + 3);   // the stairs stand on the ground; the deck is level with their top step
        float top = gy + 2;
        for (int i = 0; i < 2; i++) for (int j = 0; j < 2; j++) Place(w, pieces, "wood_floor_2x2", new Vector3(c.X - 1 + i * 2, top, c.Z - 1 + j * 2), 0);
        foreach (var (px, pz) in new[] { (-1.9f, -1.9f), (1.9f, -1.9f), (-1.9f, 1.9f), (1.9f, 1.9f) })
            w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(0.1f, 2, 0.1f)), new Vector3(c.X + px, top - 2, c.Z + pz)));
        // stairs rising towards −z (their local), placed south of the deck so the top step meets its edge
        Place(w, pieces, "wood_stair", new Vector3(c.X - 1, gy, c.Z + 3), 0);
        stairFoot = Ground(t, c.X - 1, c.Z + 4.2f);
        return new Vector3(c.X, top, c.Z);
    }

    /// <summary>Two 2 m platforms (placeholder boxes) 0.6 m apart.</summary>
    public static void Platforms(PhysicsWorld3D w, TerrainData t, Vector3 c, out Vector3 top1, out Vector3 top2, out Vector3 below)
    {
        float gy = t.HeightAt(c.X, c.Z);
        float y = gy + 2;
        w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(3, (y + 3 - gy) / 2, 3)), new Vector3(c.X - 3.3f, (y + gy - 3) / 2, c.Z)));
        w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(3, (y + 3 - gy) / 2, 3)), new Vector3(c.X + 3.3f, (y + gy - 3) / 2, c.Z)));
        top1 = new Vector3(c.X - 4.5f, y, c.Z); top2 = new Vector3(c.X + 4.5f, y, c.Z);
        below = Ground(t, c.X - 3.6f, c.Z - 7);
    }

    /// <summary>A closed 6 × 6 m house of exported wood walls with an exported door; the door leaf (closed) a static box.
    /// Returns points 1.2 m outside / inside the door.</summary>
    public static (Vector3 Out, Vector3 In) House(PhysicsWorld3D w, Dictionary<string, List<Box>> pieces, Vector3 c, TerrainData t, out BodyHandle leaf)
    {
        float gy = MathF.Min(MathF.Min(t.HeightAt(c.X - 3, c.Z - 3), t.HeightAt(c.X + 3, c.Z + 3)), MathF.Min(t.HeightAt(c.X - 3, c.Z + 3), t.HeightAt(c.X + 3, c.Z - 3))) - 0.1f;
        for (int i = 0; i < 3; i++)
        {
            float u = -2 + i * 2;
            Place(w, pieces, "wood_wall_2x2", new Vector3(c.X + u, gy, c.Z + 3), 0);
            Place(w, pieces, "wood_wall_2x2", new Vector3(c.X - 3, gy, c.Z + u), MathF.PI / 2);
            Place(w, pieces, "wood_wall_2x2", new Vector3(c.X + 3, gy, c.Z + u), MathF.PI / 2);
            if (i == 1) Place(w, pieces, "wood_door", new Vector3(c.X + u, gy, c.Z - 3), 0);
            else Place(w, pieces, "wood_wall_2x2", new Vector3(c.X + u, gy, c.Z - 3), 0);
        }
        leaf = w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(0.72f, 0.985f, 0.05f)), new Vector3(c.X, gy + 0.985f, c.Z - 3)));
        return (Ground(t, c.X, c.Z - 4.3f), new Vector3(c.X, t.HeightAt(c.X, c.Z - 1.5f), c.Z - 1.5f));
    }

    public static void Forest(PhysicsWorld3D w, TerrainData t, Vector2 c, int n, int seed)
    {
        var r = new Random(seed);
        for (int i = 0; i < n; i++)
        {
            float x = c.X + (float)(r.NextDouble() * 40 - 20), z = c.Y + (float)(r.NextDouble() * 40 - 20);
            float rad = 0.2f + (float)r.NextDouble() * 0.6f;   // WYRDMARK trunk capsules: 0.12 – 0.83 m
            w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Capsule(3, rad), new Vector3(x, t.HeightAt(x, z) + 3, z)));
        }
    }

    /// <summary>A raised earthen ridge (+5 m, 5 m wide, steep) along x = <paramref name="x"/>, across the whole test area.</summary>
    public static void Ridge(TerrainData t, float x)
        => t.Modify(new TerrainRect((int)x - 3, -400, (int)x + 3, 400), (int ix, int iz, ref float d, Span<byte> paint) => { d = MathF.Abs(ix - x) <= 2.5f ? 5f : 0f; return true; });

    /// <summary>Dig a 5 m trench through the ridge at z = <paramref name="z"/>: level brushes back to the ground (the hoe's level tool).</summary>
    public static void DigTrench(TerrainData t, float x, float z, float half)
    {
        for (float xx = x - 5; xx <= x + 5; xx += 1f)
            for (float zz = z - half + 1; zz <= z + half - 1; zz += 1f)
            {
                var gen = t.Provider.Height(xx, zz);
                t.Edit(new TerrainEdit(xx, zz, 1.0, TerrainEditMode.Level) { Target = gen, Square = true });
            }
    }

    /// <summary>A moat 3 m deep and 6 m wide round a disc (an island the far side cannot reach).</summary>
    public static void Moat(TerrainData t, Vector2 c, float r)
        => t.Modify(new TerrainRect((int)(c.X - r - 8), (int)(c.Y - r - 8), (int)(c.X + r + 8), (int)(c.Y + r + 8)), (int ix, int iz, ref float d, Span<byte> p) =>
        {
            float dd = MathF.Sqrt((ix - c.X) * (ix - c.X) + (iz - c.Y) * (iz - c.Y));
            d = dd > r && dd < r + 6 ? -6f : 0f; return true;
        });

    // ── physics ground: heightfield chunks from the terrain (what the characters walk on) ──
    public static Dictionary<(int, int), HeightfieldHandle> Heightfields(PhysicsWorld3D w, TerrainData t, int x0, int z0, int x1, int z1)
    {
        var d = new Dictionary<(int, int), HeightfieldHandle>();
        for (int cz = (int)MathF.Floor(z0 / 32f); cz <= (int)MathF.Floor(z1 / 32f); cz++)
            for (int cx = (int)MathF.Floor(x0 / 32f); cx <= (int)MathF.Floor(x1 / 32f); cx++)
                d[(cx, cz)] = w.AddHeightfield(HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, 33, t.Chunk(cx, cz).H));
        return d;
    }
    /// <summary>Re-prepare the physics heightfields of the chunks an edit changed (what a game's terrain → physics glue does on
    /// <see cref="TerrainData.ChunkChanged"/>; the gate collects the changed chunks itself).</summary>
    public static void RefreshHeightfields(PhysicsWorld3D w, TerrainData t, Dictionary<(int, int), HeightfieldHandle> d)
    {
        foreach (var ((cx, cz), h) in d)
        {
            var hd = w.GetHeightfield(h); var ch = t.Chunk(cx, cz);
            if (hd != null && hd.Heights.AsSpan().SequenceEqual(ch.H)) continue;
            w.ReplaceHeightfield(h, HeightfieldData.Prepare(new Vector2(cx * 32, cz * 32), 1, 33, ch.H));
        }
    }

    /// <summary>Segments of a path that a physics ray (at <paramref name="lift"/> above the path) hits: a path through a collider.</summary>
    public static int PathThroughColliders(PhysicsWorld3D w, NavPathResult p, float lift)
    {
        int n = 0;
        for (int i = 0; i + 1 < p.Count; i++)
        {
            if (p[i].IsLinkStart) continue;
            var a = p[i].Position + new Vector3(0, lift, 0); var b = p[i + 1].Position + new Vector3(0, lift, 0);
            var d = b - a; float l = d.Length(); if (l < 1e-3f) continue;
            if (w.RayBlocked(a, d / l, l, QueryFilter.Only(CollisionGroups.Static))) n++;
        }
        return n;
    }

    public static string BoundsReport(string portAssets, Dictionary<string, List<Box>> pieces, string[] ids)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(portAssets, "manifests/pieces.json")));
            var root = doc.RootElement.GetProperty("pieces");
            var parts = new List<string>();
            foreach (var id in ids)
            {
                if (!root.TryGetProperty(id, out var e)) { parts.Add($"{id} (no glb)"); continue; }
                var b = e.GetProperty("bounds");
                var gmin = new Vector3(b[0].GetSingle(), b[1].GetSingle(), b[2].GetSingle()); var gmax = new Vector3(b[3].GetSingle(), b[4].GetSingle(), b[5].GetSingle());
                var cmin = new Vector3(float.MaxValue); var cmax = new Vector3(float.MinValue);
                foreach (var bx in pieces[id]) { cmin = Vector3.Min(cmin, bx.C - bx.S / 2); cmax = Vector3.Max(cmax, bx.C + bx.S / 2); }
                var gs = gmax - gmin; var csz = cmax - cmin;
                parts.Add($"{id} glb {gs.X:F2}×{gs.Y:F2}×{gs.Z:F2} / col {csz.X:F2}×{csz.Y:F2}×{csz.Z:F2}");
            }
            return string.Join("; ", parts);
        }
        catch (Exception ex) { return "port-assets unavailable: " + ex.Message; }
    }

    // ── numbers ──
    public static double Median(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 2]; }
    public static string Range(List<double> l)
    {
        if (l.Count == 0) return "-";
        var s = l.OrderBy(x => x).ToList();
        return $"{s[0]:F2}–{s[^1]:F2} (median {s[s.Count / 2]:F2}, p95 {s[(int)(s.Count * 0.95)]:F2})";
    }
    public static double TimeUs(Action a, int n)
    {
        a();
        var sw = Stopwatch.StartNew(); for (int i = 0; i < n; i++) a();
        return sw.Elapsed.TotalMilliseconds * 1000 / n;
    }
    public static ulong Hash(NavTile t)
    {
        ulong h = 1469598103934665603UL;
        void Mix(float v) { h = (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL; }
        Mix(t.PolyCount); Mix(t.EdgeCount); Mix(t.LinkCount); Mix(t.ComponentCount);
        for (int i = 0; i < t.PolyCount; i++) { t.PolyRect(i, out var a, out var b, out var c, out var d); Mix(a); Mix(b); Mix(c); Mix(d); Mix(t.PolyArea(i)); var (y0, y1) = t.PolyHeight(i); Mix(y0); Mix(y1); }
        for (int i = 0; i < t.LinkCount; i++) { var (s, e, ty, fp) = t.LinkInfo(i); Mix(s.X); Mix(s.Z); Mix(e.X); Mix(e.Y); Mix((int)ty); Mix(fp); }
        return h;
    }
    public static ulong Hash(NavPathResult p)
    {
        ulong h = 1469598103934665603UL;
        h = (h ^ (ulong)p.Status) * 1099511628211UL;
        foreach (var pt in p.Points) { h = (h ^ (uint)BitConverter.SingleToInt32Bits(pt.Position.X)) * 1099511628211UL; h = (h ^ (uint)BitConverter.SingleToInt32Bits(pt.Position.Z)) * 1099511628211UL; }
        return h;
    }
}
