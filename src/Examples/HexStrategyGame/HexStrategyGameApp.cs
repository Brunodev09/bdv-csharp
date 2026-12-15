using BdvEngine;

namespace HexStrategyGameApp;

public sealed class HexStrategyGame : Game, IMessageHandler
{
    // ── Map dimensions ────────────────────────────────────────────────────
    // 160×160 = 25,600 tiles — 4× the area of the previous 80×80 (6,400).
    // Renderer culls to the viewport so draw cost scales with what's on
    // screen, not total tiles; world-gen passes are O(W·H) and fine here.
    private const int MAP_W = 160;
    private const int MAP_H = 160;
    /// <summary>Soft-cap on non-corrupted realms — actual count is sum of every
    /// race's StartingRealms in races.json. Cap is here for renderer/UI safety.</summary>
    private const int NATION_COUNT = 9;
    private static readonly string[] RANK_NAMES = { "Village", "City", "Castle", "Fortress" };

    // ── Per-frame state ──────────────────────────────────────────────────
    private Material _sheet = null!;
    /// <summary>Decoupled animator for all animated mob sprites (assets/mobs):
    /// per-race heroes + caravan donkeys. Owns its materials + per-mob state,
    /// state machine, and death queue.</summary>
    private readonly MobAnimator _mobAnim = new();
    /// <summary>All per-tile arrays (tiles, height, moisture, water/lava masks,
    /// civ map, dom map) live on the world generator. App reads them through
    /// _world.* — no more parallel field copies in the orchestrator.</summary>
    private WorldGenerator _world = null!;

    private enum FilterMode { None, Civilization, Trade, Corruption }
    private FilterMode _filter = FilterMode.None;

    /// <summary>Which world layer the renderer is currently showing. The
    /// simulation always ticks BOTH layers in lockstep — this only affects
    /// what the player sees.</summary>
    private enum RenderLayer { Surface, Underworld }
    private RenderLayer _renderLayer = RenderLayer.Surface;
    private bool IsUnderworldView => _renderLayer == RenderLayer.Underworld;

    private int _seed = 1337;
    private string _seedInput = "1337";
    private float _camSpeed = 800f;
    // Smooth camera glide (realm-row click → fly to capital). Active until
    // the camera is within snap distance or the player pans/zooms manually.
    private bool _camGlide;
    private float _camTargetX, _camTargetY, _camTargetZoom;
    private int _hoverCol = -1, _hoverRow = -1;
    private int _selCol = -1, _selRow = -1;

    private Font? _font;
    private BdvEngine.Gui.Root _gui = null!;
    private PanelService _panels = null!;
    private Sim _sim = new();
    /// <summary>Recent Sim.OnLog messages (newest first) for the in-UI events readout.</summary>
    private readonly List<string> _eventLog = new();
    /// <summary>Total-population time series for the sidebar plot. Appended
    /// after every End Turn click. (turn, populationCount).</summary>
    private readonly List<(float X, float Y)> _popHistory = new();

    // ── Multi-presence alternation (per-frame) ────────────────────────────
    // When >1 renderable thing (city OR entity) shares a hex, the renderer
    // alternates which one draws so each gets a clear moment in the spotlight.
    // BuildPresenceMap counts presences per (col,row) on the current view
    // layer; PresenceSlot() is called once per renderable thing during the
    // render walk and returns whether to draw it this frame plus whether it's
    // the "active" (pulsing) slot.
    private readonly Dictionary<(int, int), int> _tilePresenceCount  = new();
    private readonly Dictionary<(int, int), int> _tilePresenceCursor = new();
    /// <summary>Seconds each presence holds the spotlight before yielding to
    /// the next. Lower = faster flicker, higher = calmer rotation.</summary>
    private const float MULTI_PRESENCE_PERIOD = 0.9f;
    private BdvEngine.Gui.Label _previewLabel = null!;
    private BdvEngine.Gui.Image _previewImage = null!;
    private int _previewTile;

    /// <summary>Left-side realms sidebar — toggleable via the Realms button on
    /// the top-left HUD or by re-clicking that button. Contents live-update
    /// every render via LiveLabel.</summary>
    private BdvEngine.Gui.Sidebar? _realmsSidebar;
    /// <summary>HUD panels — hidden while the realms sidebar is open. Text
    /// flushes on the global text layer after all panel backgrounds, so HUD
    /// labels would otherwise draw over the (opaque) sidebar; hiding the HUD
    /// removes that bleed entirely.</summary>
    private BdvEngine.Gui.Element? _hudInfo, _hudFilters;

    public override void Init()
    {
        // New Zeshio sheet: 960×11616, 10×121 cells of 96² (flat-top hexes).
        _sheet = new Material("hex_sheet", "spritesheet.png", Color.White);
        MaterialManager.Register(_sheet);
        _mobAnim.Load();

        // Trees atlas + decoration catalog (worldgen reads the catalog when
        // scattering trees over former-forest tiles).
        _decorationCatalog = DecorationCatalog.Load(
            Path.Combine(AppContext.BaseDirectory, "assets", "data", "decorations.json"),
            s => Console.WriteLine(s));
        _treesMat = new Material("trees", _decorationCatalog.TreeAtlasFile, Color.White);
        MaterialManager.Register(_treesMat);
        // Tile→cell indices come from assets/Mapping.ini (name-keyed) so the
        // mapping can be corrected without a recompile. Falls back to the
        // raw enum index for any biome the ini doesn't name yet.
        var mappingPath = System.IO.Path.Combine(
            AppContext.BaseDirectory, "assets", "Mapping.ini");
        TileSheet.Load(mappingPath, s => Console.WriteLine(s));
        // Richer categorized DB drives world rendering (base variations,
        // land blends, directional water edges, roads, entities).
        TileDb.Load(mappingPath, s => Console.WriteLine(s));

        // Try a project-local font first, then fall back to a system font so the demo
        // shows real text out of the box. Drop your own TTF at assets/font.ttf to use it.
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "assets", "font.ttf"),
            "/System/Library/Fonts/Supplemental/Andale Mono.ttf",
            "/System/Library/Fonts/Supplemental/Arial.ttf",
        };
        foreach (var p in candidates)
        {
            if (!File.Exists(p)) continue;
            _font = new Font("ui", p, 64);
            FontManager.Register(_font);
            break;
        }

        _world = new WorldGenerator(MAP_W, MAP_H);

        // Load races + cards before world gen so CarveCivilizations can read
        // _sim.TotalStartingRealms (sum of every race's StartingRealms) and carve
        // the right number of capitals on the map.
        _sim.OnLog = msg =>
        {
            Console.WriteLine(msg);
            _eventLog.Insert(0, msg);
            while (_eventLog.Count > 6) _eventLog.RemoveAt(_eventLog.Count - 1);
        };
        _sim.LoadRaces(Path.Combine(AppContext.BaseDirectory, "assets", "data", "races.json"));
        // All data libraries are JSON-driven — modders edit the JSON files in
        // assets/data/ without recompiling. Cards bias-roll per turn; actions fill
        // entity queues; sim_config tunes every rate/cost/threshold.
        var dataDir = Path.Combine(AppContext.BaseDirectory, "assets", "data");
        CardLibrary.LoadFromJson  (Path.Combine(dataDir, "cards.json"),       _sim.OnLog);
        ActionLibrary.LoadFromJson(Path.Combine(dataDir, "actions.json"),     _sim.OnLog);
        SimConfig.Apply           (_sim, Path.Combine(dataDir, "sim_config.json"), _sim.OnLog);
        _world.Generate(_seed, _sim.TotalStartingRealms, NATION_COUNT, StrictAffinityForNation);
        // Hand the sim its map callbacks so the expansion AI can scan terrain
        // affinity + passability when picking caravan targets.
        _sim.TileNameAt = (col, row) => _world.Tiles[row * MAP_W + col].ToString();
        // Passable = not water (including open ocean — Height < sea level —
        // which is NOT in WaterMask), not lava. Used by evil-civ placement,
        // caravan pathing, expansion AI. Rejecting open ocean here is what
        // keeps any system that calls IsPassable from putting cities or
        // routing armies across the sea.
        _sim.IsPassable = (col, row) =>
        {
            int i = row * MAP_W + col;
            return !_world.WaterMask[i] && !_world.LavaMask[i] && _world.Height[i] >= 0.30f;
        };
        _sim.BuildFromCivMap(_world.CivMap, MAP_W, MAP_H, _seed,
            underCivMap: _world.UnderCivMap);
        _sim.SpawnEvilCiv(_world.CivMap, MAP_W, MAP_H, _sim.TileNameAt, _sim.IsPassable);
        _sim.SeedResources(_seed);
        RecomputeBothDominions();
        RebuildFarms();
        RebuildForestDecorations();
        // Seed turn-1 population sample so the plot has at least one point
        // before the first End Turn click.
        _popHistory.Clear();
        _popHistory.Add((_sim.Turn, _sim.Civs.Sum(c => c.TotalPopulation)));

        BuildGui();
        // Modal panel service (City / Entity / Person / TileSelector). Built after
        // BuildGui so _gui is non-null. Re-entrant — panels open each other via
        // sibling methods on this same instance.
        _panels = new PanelService(_sim, _font, _gui);
        // Let the city panel's avatar use the same settlement art the map
        // draws (the mapping lives here, not in PanelService).
        _panels.CitySheetCell = c => TileDb.Entity(SettlementEntityName(c));

        // Flat-top odd-q world extent: columns step by COL_STEP (+ one HEX_W
        // for the final column's right point), rows by ROW_STEP (+ the odd-
        // column half-shift and a hex of headroom).
        float worldW = MAP_W * HexLayout.COL_STEP + HexLayout.HEX_W;
        float worldH = MAP_H * HexLayout.ROW_STEP + HexLayout.ODD_COL_Y + HexLayout.HEX_H;
        Camera.Orthographic();
        Camera.X = worldW / 2f;
        Camera.Y = worldH / 2f;
        // Default zoom scaled down to compensate for the bigger TILE_W
        // (150 → 320). Net effect: on-screen tiles are noticeably larger
        // than before, with the same world area visible at startup.
        Camera.Zoom = 0.07f;

        BuildUI();
        Message.Subscribe("MOUSE_DOWN", this);
    }

    public void OnMessage(Message msg)
    {
        if (msg.Code != "MOUSE_DOWN" || _hoverCol < 0) return;
        // Don't propagate map clicks when the cursor is over a Gui panel/button/etc.
        if (_gui != null && _gui.IsCursorOverUI) return;

        _selCol = _hoverCol;
        _selRow = _hoverRow;

        // Wrap in try/catch — if any panel-build throws (orphaned Owner ref,
        // missing race, etc.) the click was dropping silently. Now it logs to
        // the in-UI events readout so we can see what's happening.
        try
        {
            var viewLayer = IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface;
            var entitiesHere = _sim.EntitiesAt(_selCol, _selRow)
                .Where(e => e.Layer == viewLayer
                         && (e.Type == EntityType.Hero
                          || e.Type == EntityType.Army
                          || e.Type == EntityType.Caravan
                          || e.Type == EntityType.TradeCaravan
                          || e.Type == EntityType.VampireHorde))
                .ToList();
            var city = _sim.CityAt(_selCol, _selRow);
            // Click only registers a city if it matches the current view layer.
            if (city != null && city.Layer != viewLayer) city = null;
            int totalChoices = (city != null ? 1 : 0) + entitiesHere.Count;
            // Empty-tile click → open the terrain-info panel (biome description,
            // resource, owning realm). Every clickable hex now shows *something*.
            var layerTiles2 = IsUnderworldView ? _world.UnderTiles : _world.Tiles;
            var tileHere = layerTiles2[_selRow * MAP_W + _selCol];
            // The exact sheet cell the map drew here, so the panel avatar
            // matches what the player clicked.
            int groundCell = ResolveGroundCell(_selCol, _selRow, layerTiles2);
            // A farm on this hex (surface only) → always go through the
            // selector so the player can pick the farm, any entities/city,
            // OR the terrain underneath, same as every other multi-thing hex.
            City? farmCity = null;
            bool farmHere = !IsUnderworldView
                && _farms.TryGetValue((_selCol, _selRow), out farmCity);
            if (farmHere && farmCity != null)
            {
                var (fname, fcell) = FarmStageAt(_selCol, _selRow);
                _panels.OpenTileSelector(city, entitiesHere, _selCol, _selRow,
                    tileHere, MAP_W, viewLayer, groundCell, farmCity, fname, fcell);
                return;
            }
            if (totalChoices == 0)
            {
                _panels.OpenTilePanel(_selCol, _selRow, tileHere, MAP_W, viewLayer, groundCell);
                return;
            }
            if (totalChoices == 1)
            {
                if (city != null) _panels.OpenCityPanel(city);
                else _panels.OpenEntityPanel(entitiesHere[0]);
                return;
            }
            // 2+ things on this hex — show the picker so the player can
            // choose between every entity, the city (if any), AND the
            // terrain itself.
            _panels.OpenTileSelector(city, entitiesHere, _selCol, _selRow, tileHere, MAP_W, viewLayer, groundCell);
        }
        catch (Exception ex)
        {
            _sim.OnLog?.Invoke($"Click error ({_selCol},{_selRow}): {ex.GetType().Name} — {ex.Message}");
            Console.Error.WriteLine(ex);
        }
    }

    // BuildUI is now empty — all panels live under _gui (built in BuildGui).
    private void BuildUI() { }

    // Tiny helpers so VerticalLayout demos stay readable — auto-set Width = container's
    // inner width via Stretch alignment isn't used here so children keep explicit Height.
    private static BdvEngine.Gui.Label Label(BdvEngine.Gui.Element parent, string text, float scale, Color color, float h)
    {
        var l = parent.Add(new BdvEngine.Gui.Label(0, 0, text));
        l.WithScale(scale).WithColor(color);
        l.Width = 0; l.Height = h;
        return l;
    }
    private static BdvEngine.Gui.LiveLabel LiveLabel(BdvEngine.Gui.Element parent, Func<string> p, float scale, Color color, float h)
    {
        var l = parent.Add(new BdvEngine.Gui.LiveLabel(0, 0, p));
        l.WithScale(scale).WithColor(color);
        l.Width = 0; l.Height = h;
        return l;
    }

    public override void Update(double deltaTime)
    {
        // Hide the HUD while the realms sidebar is open so HUD text (which
        // flushes on the global text layer above all panel backgrounds)
        // can't bleed over the opaque sidebar.
        bool sb = _realmsSidebar?.IsOpen ?? false;
        if (_hudInfo    != null) _hudInfo.Visible    = !sb;
        if (_hudFilters != null) _hudFilters.Visible = !sb;

        float dt = (float)deltaTime;
        float move = _camSpeed * dt / Camera.Zoom;
        bool panKey = InputManager.IsKeyDown(Key.W) || InputManager.IsKeyDown(Key.Up)
                   || InputManager.IsKeyDown(Key.S) || InputManager.IsKeyDown(Key.Down)
                   || InputManager.IsKeyDown(Key.A) || InputManager.IsKeyDown(Key.Left)
                   || InputManager.IsKeyDown(Key.D) || InputManager.IsKeyDown(Key.Right);
        if (InputManager.IsKeyDown(Key.W) || InputManager.IsKeyDown(Key.Up))    Camera.Y -= move;
        if (InputManager.IsKeyDown(Key.S) || InputManager.IsKeyDown(Key.Down))  Camera.Y += move;
        if (InputManager.IsKeyDown(Key.A) || InputManager.IsKeyDown(Key.Left))  Camera.X -= move;
        if (InputManager.IsKeyDown(Key.D) || InputManager.IsKeyDown(Key.Right)) Camera.X += move;
        if (panKey) _camGlide = false;   // manual pan cancels a glide

        // Don't eat the wheel when the cursor is over the GUI — otherwise scroll
        // views (citizens list, etc.) never get a chance to consume it.
        if (_gui == null || !_gui.IsCursorOverUI)
        {
            float wheel = InputManager.ConsumeWheelDelta();
            if (wheel != 0)
            {
                float factor = wheel > 0 ? 1.15f : 1f / 1.15f;
                Camera.Zoom = Math.Clamp(Camera.Zoom * factor, 0.05f, 6f);
                _camGlide = false;       // manual zoom cancels a glide
            }
        }

        // Smooth glide toward a clicked realm's capital. Frame-rate-independent
        // ease; snap + stop when close so it settles cleanly.
        if (_camGlide)
        {
            float k = 1f - MathF.Exp(-9f * dt);
            Camera.X    += (_camTargetX    - Camera.X)    * k;
            Camera.Y    += (_camTargetY    - Camera.Y)    * k;
            Camera.Zoom += (_camTargetZoom - Camera.Zoom) * k;
            if (MathF.Abs(_camTargetX - Camera.X) < 2f
             && MathF.Abs(_camTargetY - Camera.Y) < 2f
             && MathF.Abs(_camTargetZoom - Camera.Zoom) < 0.005f)
            {
                Camera.X = _camTargetX; Camera.Y = _camTargetY;
                Camera.Zoom = _camTargetZoom;
                _camGlide = false;
            }
        }

        // Flat-top odd-q world extent: columns step by COL_STEP (+ one HEX_W
        // for the final column's right point), rows by ROW_STEP (+ the odd-
        // column half-shift and a hex of headroom).
        float worldW = MAP_W * HexLayout.COL_STEP + HexLayout.HEX_W;
        float worldH = MAP_H * HexLayout.ROW_STEP + HexLayout.ODD_COL_Y + HexLayout.HEX_H;
        Camera.X = Math.Clamp(Camera.X, 0, worldW);
        Camera.Y = Math.Clamp(Camera.Y, 0, worldH);

        // "Breathing" preview tile — pulse the Image's W/H around its center each frame
        // using the stateless Anim helper. Pure read; no behavior plumbing required.
        // const float PREVIEW_BASE_W = 130f, PREVIEW_BASE_H = 132f;
        // const float PREVIEW_BASE_X = 14f,  PREVIEW_BASE_Y = 50f;
        // float pk = Anim.Pulse(0.92f, 1.06f, period: 1.6f);
        // _previewImage.Width  = PREVIEW_BASE_W * pk;
        // _previewImage.Height = PREVIEW_BASE_H * pk;
        // _previewImage.X = PREVIEW_BASE_X + (PREVIEW_BASE_W - _previewImage.Width)  * 0.5f;
        // _previewImage.Y = PREVIEW_BASE_Y + (PREVIEW_BASE_H - _previewImage.Height) * 0.5f;

        _gui.Update(Camera, ViewportWidth, ViewportHeight);

        var mouse = InputManager.GetMousePosition();
        var w = Camera.ScreenToWorld(mouse.X, mouse.Y, ViewportWidth, ViewportHeight);
        var (c, r) = HexLayout.PixelToHex(w.X, w.Y);
        if ((uint)c < MAP_W && (uint)r < MAP_H) { _hoverCol = c; _hoverRow = r; }
        else { _hoverCol = _hoverRow = -1; }
    }

    public override void Render(Shader shader)
    {
        if (_sheet.DiffuseTexture == null || !_sheet.DiffuseTexture.IsLoaded) return;

        // Map drawing is wrapped so ANY exception (bad mapping cell, stale
        // sim ref, etc.) can only drop the map for a frame — the GUI
        // (sidebar/toggle, HUD, event log) renders unconditionally in the
        // finally, and the error is surfaced in the in-UI log instead of
        // silently aborting the whole frame.
        try
        {
        float halfW = ViewportWidth  / 2f / Camera.Zoom;
        float halfH = ViewportHeight / 2f / Camera.Zoom;
        float minX = Camera.X - halfW - HexLayout.TILE_W;
        float minY = Camera.Y - halfH - HexLayout.TILE_H;
        float maxX = Camera.X + halfW + HexLayout.TILE_W;
        float maxY = Camera.Y + halfH + HexLayout.TILE_H;

        // Bound visible col/row range — wider span than strictly needed but cheap to over-cull.
        int colStart = Math.Max(0, (int)MathF.Floor(minX / HexLayout.COL_STEP) - 1);
        int colEnd   = Math.Min(MAP_W, (int)MathF.Ceiling(maxX / HexLayout.COL_STEP) + 1);
        int rowStart = Math.Max(0, (int)MathF.Floor(minY / HexLayout.ROW_STEP) - 1);
        int rowEnd   = Math.Min(MAP_H, (int)MathF.Ceiling(maxY / HexLayout.ROW_STEP) + 1);

        bool civFilter        = _filter == FilterMode.Civilization;
        bool corruptionFilter = _filter == FilterMode.Corruption;
        // Pick the layer's array set up front so the inner loop stays branch-free.
        // The underworld view reads UnderTiles/UnderDomMap; surface uses the
        // original Tiles/DomMap. Filters and corruption tint work on whichever
        // dominance map matches the visible layer.
        Tile[]  tilesL = IsUnderworldView ? _world.UnderTiles  : _world.Tiles;
        sbyte[] domL   = IsUnderworldView ? _world.UnderDomMap : _world.DomMap;
        for (int col = colStart; col < colEnd; col++)
        for (int row = rowStart; row < rowEnd; row++)
        {
            // Flat-top odd-q: hex center + sprite top-left both come from
            // HexLayout so the upward overhang is handled in one place.
            var (hexCx, hexCy) = HexLayout.HexCenter(col, row);
            HexLayout.GetCellRect(col, row, out float cellX, out float cellY);
            if (cellX > maxX || cellY > maxY || cellX + HexLayout.TILE_W < minX || cellY + HexLayout.TILE_H < minY) continue;
            int mapIdx = row * MAP_W + col;

            // Always draw the biome tile so the world map stays readable. The civ
            // filter is now an *overlay tint*, not a replacement.
            int idx = ResolveGroundCell(col, row, tilesL);
            int srcCol = idx % HexLayout.SHEET_COLS;
            int srcRow = idx / HexLayout.SHEET_COLS;
            SpriteBatcher.DrawTexture(_sheet, srcCol, srcRow, HexLayout.SHEET_COLS, HexLayout.SHEET_ROWS,
                cellX, cellY, HexLayout.TILE_W, HexLayout.TILE_H);

            // Underworld base ambience — a strong dark overlay so the layer
            // reads as deep cave gloom regardless of the warm desert/arid
            // palette underneath. Filter tints draw on top of this so the
            // civ-color overlay still reads clearly.
            if (IsUnderworldView)
                DrawHex(hexCx, hexCy, new Color(8, 10, 22, 175));

            // Civ filter overlay: owned tiles get the owning civ's color;
            // unowned tiles get a translucent white wash so the biome reads
            // muted and the civ-colored territory pops against it.
            if (civFilter)
            {
                sbyte dom = domL[mapIdx];
                if (dom >= 0 && dom < _sim.Civs.Count)
                {
                    var rgb = _sim.Civs[dom].Color;
                    DrawHex(hexCx, hexCy,
                        new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], 130));
                }
                else
                {
                    DrawHex(hexCx, hexCy, new Color(255, 255, 255, 150));
                }
            }

            // (Permanent corruption tint removed — Shadow/evil land now reads
            // as an arid-plains waste via ResolveGroundCell, no dark overlay.)

            // Corruption filter — alignment view: evil-aligned realms get a
            // sinister red tint; mortal/non-evil realms get a cool teal.
            if (corruptionFilter)
            {
                sbyte dom = domL[mapIdx];
                if (dom >= 0 && dom < _sim.Civs.Count)
                {
                    var owner = _sim.Civs[dom];
                    Color tint = owner.IsEvil
                        ? new Color(190,  35,  55, 160)
                        : new Color( 80, 180, 230, 130);
                    DrawHex(hexCx, hexCy, tint);
                }
            }

            // Always-on civ border outline (any filter, any layer). Edges are
            // recomputed from the dom map every frame so they grow/shrink with
            // the realm automatically.
            DrawCivBorders(col, row, hexCx, hexCy, domL, mapIdx);

            // Portal glyph — a small contrast-colored hex on every PortalMask
            // tile. Gold (warm) on the surface to read as "stairs down into
            // glow"; pale cyan on the underworld to read as "stairs up to
            // daylight". Pulses gently so portals catch the eye at any zoom.
            if (_world.PortalMask[mapIdx])
            {
                float pulse = Anim.Pulse(0.78f, 1.05f, period: 1.8f);
                float pw = HexLayout.HEX_W * 0.22f * pulse;
                float ph = HexLayout.HEX_H * 0.22f * pulse;
                Color portalCore = IsUnderworldView
                    ? new Color(170, 220, 255, 240)
                    : new Color(255, 200,  90, 240);
                SpriteBatcher.DrawHexPointyTop(hexCx, hexCy, pw * 1.35f, ph * 1.35f,
                    new Color(15, 18, 30, 230), SpriteLayer.Ground);
                SpriteBatcher.DrawHexPointyTop(hexCx, hexCy, pw, ph,
                    portalCore, SpriteLayer.Ground);
            }

            // Resource deposit — drawn as its own entity tile (terrain-matched
            // cave entrance, or a gold mine for the richest deposits) instead
            // of a colored hex. Skips depleted tiles so exhausted mines vanish.
            // Surface-only for now; underworld gets its own pass later.
            if (!IsUnderworldView
                && _sim.HasCave(col, row)
                && _sim.TileResourceAmount![mapIdx] > 0)
            {
                int rcell = TileDb.Entity(
                    ResourceEntityName(_sim.TileResource![mapIdx], TileDb.Family(tilesL[mapIdx])));
                if (rcell >= 0) DrawEntityCell(col, row, rcell, 1f, 255);
                else
                {
                    // Fallback: original mineral-colored hex marker.
                    var (cr, cg, cb) = ResourceInfo.Color(_sim.TileResource![mapIdx]);
                    float cw = HexLayout.HEX_W * 0.30f, ch = HexLayout.HEX_H * 0.30f;
                    SpriteBatcher.DrawHexPointyTop(hexCx, hexCy, cw, ch,
                        new Color(15, 15, 20, 240), SpriteLayer.Ground);
                    SpriteBatcher.DrawHexPointyTop(hexCx, hexCy, cw * 0.65f, ch * 0.65f,
                        new Color(cr, cg, cb, 255), SpriteLayer.Ground);
                }
            }
        }

        // Map overlays. Wrapped so a single bad datum (a stale trade-route
        // endpoint, etc.) can only drop the overlay for a frame — it must
        // never abort Render and take the whole GUI (sidebar/HUD) down with it.
        try
        {
            // Trade roads first so they sit under everything that travels on them.
            if (!IsUnderworldView) RenderTradeRoads();

            // Multi-presence prep: rotate which icon is "active" per shared tile.
            BuildPresenceMap(IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface);

            RenderFarms();
            RenderDecorations(IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface);
            RenderSettlementIcons();
            RenderEntityIcons();
            RenderBattleBadges();
        }
        catch (Exception ex)
        {
            _sim.OnLog?.Invoke($"Overlay render error: {ex.GetType().Name} — {ex.Message}");
        }

        // Hover: static white outline.
        if (_hoverCol >= 0)
        {
            HexLayout.GetCellRect(_hoverCol, _hoverRow, out float hx, out float hy);
            Draw.RectOutline(hx, hy, HexLayout.TILE_W, HexLayout.TILE_H, new Color(255, 255, 255, 180));
        }
        // Selection: "breathing" highlight via Anim.Pulse.
        if (_selCol >= 0)
        {
            HexLayout.GetCellRect(_selCol, _selRow, out float sx, out float sy);
            float k     = Anim.Pulse(0.94f, 1.10f, period: 1.2f);
            float alpha = Anim.Pulse(170f,   255f, period: 1.2f, phase: 0.5f);
            float w = HexLayout.TILE_W * k, h = HexLayout.TILE_H * k;
            float cx = sx + HexLayout.TILE_W * 0.5f, cy = sy + HexLayout.TILE_H * 0.5f;
            Draw.RectOutline(cx - w * 0.5f, cy - h * 0.5f, w, h,
                new Color(255, 230, 60, (byte)alpha));
        }

        // Connector line: selected → hovered.
        if (_selCol >= 0 && _hoverCol >= 0 && (_selCol != _hoverCol || _selRow != _hoverRow))
        {
            var (x1, y1) = HexLayout.HexCenter(_selCol,   _selRow);
            var (x2, y2) = HexLayout.HexCenter(_hoverCol, _hoverRow);
            Draw.Line(x1, y1, x2, y2, new Color(255, 230, 60, 220));
        }

        DrawTextDemo();
        }
        catch (Exception ex)
        {
            _sim.OnLog?.Invoke($"Render error: {ex.GetType().Name} — {ex.Message}");
            Console.Error.WriteLine(ex);
        }
        finally
        {
            // GUI renders no matter what — and its OWN exceptions (a bad
            // sidebar widget, etc.) are caught here too so one faulty widget
            // can't take the whole HUD/sidebar/toggle down.
            try { _gui?.Render(Camera, ViewportWidth, ViewportHeight); }
            catch (Exception gex)
            {
                Console.Error.WriteLine("GUI render error: " + gex);
            }
        }
    }

    private void DrawTextDemo()
    {
        if (_font == null) return;

        var banner = new TextAnim
        {
            WaveAmplitude = 8f, WaveSpeed = 6f,
            PopAmount = 0.18f, PopSpeed = 7f,
            Rainbow = true, RainbowSpeed = 4f,
            Stagger = 0.08f,
        };
        TextRenderer.DrawScreen(_font, "BDV HEX STRATEGY",
            ViewportWidth * 0.5f, 80f, 0.9f, Color.White,
            Camera, ViewportWidth, ViewportHeight, banner, TextAlign.Center);

        TextRenderer.DrawScreen(_font, "WASD to pan  ·  scroll to zoom  ·  click to select",
            ViewportWidth * 0.5f, 140f, 0.32f, new Color(220, 220, 230, 255),
            Camera, ViewportWidth, ViewportHeight, TextAnim.None, TextAlign.Center);

        if (_hoverCol >= 0)
        {
            HexLayout.GetCellRect(_hoverCol, _hoverRow, out float hx, out float hy);
            var layerTiles = IsUnderworldView ? _world.UnderTiles : _world.Tiles;
            TextRenderer.Draw(_font, layerTiles[_hoverRow * MAP_W + _hoverCol].ToString(),
                hx + HexLayout.TILE_W * 0.5f, hy - 8f, 0.6f, new Color(255, 240, 180, 255),
                TextAnim.Shaky(1.2f), TextAlign.Center);
        }
    }

    // Filled pointy-top hex through SpriteBatcher's hex-mask material on the Ground
    // layer — Ground flushes before UIBack/UI, so faction-colored hexes sit on top of
    // the world tiles but BELOW any Gui panel/label/image.
    private static void DrawHex(float cx, float cy, Color color)
        => SpriteBatcher.DrawHexPointyTop(cx, cy, HexLayout.HEX_W, HexLayout.HEX_H, color, SpriteLayer.Ground);

    /// <summary>Outline a hex's dominion border: for every edge whose
    /// neighbour belongs to a *different* civ (or is unowned / off-map), draw
    /// that edge in the owning civ's colour. Computed straight from the
    /// (per-layer) dom map each frame, so borders track expansion/retraction
    /// automatically as the Sim recomputes dominion each End Turn. Always
    /// drawn — independent of the active filter.</summary>
    private void DrawCivBorders(int col, int row, float cx, float cy, sbyte[] domL, int mapIdx)
    {
        sbyte dom = domL[mapIdx];
        if (dom < 0 || dom >= _sim.Civs.Count) return;
        var rgb = _sim.Civs[dom].Color;
        var color = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], (byte)235);

        // Flat-top hex (point left/right, flat top/bottom) corner coords.
        float hw = HexLayout.HEX_W * 0.5f, qw = HexLayout.HEX_W * 0.25f, hh = HexLayout.HEX_H * 0.5f;
        float Lx = cx - hw, Rx = cx + hw;
        float Sx = cx - qw, Ex = cx + qw;          // side x for top/bottom corners
        float Ty = cy - hh, By = cy + hh;

        // Zoom-constant thickness (~5 px on screen at any zoom). A small inset
        // toward the hex centre keeps each civ's outline inside its own land,
        // so a contested frontier shows both neighbours' colours side by side.
        float halfW  = 2.5f / MathF.Max(Camera.Zoom, 0.0001f);
        const float INSET = 0.07f;

        void Edge(float ax, float ay, float bx, float by)
        {
            // Pull endpoints slightly toward the hex centre.
            ax += (cx - ax) * INSET; ay += (cy - ay) * INSET;
            bx += (cx - bx) * INSET; by += (cy - by) * INSET;
            float dx = bx - ax, dy = by - ay;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 0.0001f) return;
            float nx = -dy / len * halfW, ny = dx / len * halfW;   // edge normal
            // Band quad a1→b1→b2→a2, pushed on the Ground layer so the GUI
            // (UIBack/UI) draws over it — Draw.* would flush last and bleed
            // the borders over panels.
            float a1x = ax + nx, a1y = ay + ny, a2x = ax - nx, a2y = ay - ny;
            float b1x = bx + nx, b1y = by + ny, b2x = bx - nx, b2y = by - ny;
            SpriteBatcher.DrawQuad(a1x, a1y, b1x, b1y, b2x, b2y, a2x, a2y,
                color, SpriteLayer.Ground);
        }

        for (int k = 0; k < 6; k++)
        {
            var (nc, nr) = HexLayout.Neighbor(col, row, k);
            sbyte other = ((uint)nc < MAP_W && (uint)nr < MAP_H)
                ? domL[nr * MAP_W + nc] : (sbyte)-1;
            if (other == dom) continue;            // interior edge — skip
            switch (TileDb.DirOfK[k])              // k → flat-top edge bit
            {
                case TileDb.TOP:          Edge(Sx, Ty, Ex, Ty); break;
                case TileDb.TOP_RIGHT:    Edge(Ex, Ty, Rx, cy); break;
                case TileDb.BOTTOM_RIGHT: Edge(Rx, cy, Ex, By); break;
                case TileDb.BOTTOM:       Edge(Ex, By, Sx, By); break;
                case TileDb.BOTTOM_LEFT:  Edge(Sx, By, Lx, cy); break;
                default:                  Edge(Lx, cy, Sx, Ty); break; // TOP_LEFT
            }
        }
    }

    /// <summary>Draw the Trade filter overlay: every active route gets a dotted
    /// bullet line between From and To city centers. Voluntary = gold, forceful
    /// (tribute) = crimson. Bullets are small hex sprites on the Ground layer so
    /// they correctly sit below UI. Pulse animates each bullet to suggest flow.</summary>
    private void RenderTradeRouteLines()
    {
        if (_sim.TradeRoutes.Count == 0) return;
        float pulse = Anim.PingPong(0.6f, 1.0f, period: 1.4f);
        float bulletW = HexLayout.HEX_W * 0.16f * pulse;
        float bulletH = HexLayout.HEX_H * 0.16f * pulse;
        const float SPACING = 50f;
        foreach (var r in _sim.TradeRoutes)
        {
            var (ax, ay) = HexLayout.HexCenter(r.From.Col, r.From.Row);
            var (bx, by) = HexLayout.HexCenter(r.To.Col,   r.To.Row);
            float dx = bx - ax, dy = by - ay;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < 1f) continue;
            int steps = Math.Max(2, (int)MathF.Ceiling(dist / SPACING));
            Color color = r.IsForceful
                ? new Color(220,  60,  60, 235)
                : new Color(255, 215,  90, 230);
            for (int i = 1; i < steps; i++)
            {
                float t = i / (float)steps;
                float x = ax + dx * t;
                float y = ay + dy * t;
                SpriteBatcher.DrawHexPointyTop(x, y, bulletW, bulletH,
                    color, SpriteLayer.Ground);
            }
        }
    }

    /// <summary>Returns true if this entity type participates in tile-icon
    /// rendering. Kept here so RenderEntityIcons and BuildPresenceMap use the
    /// exact same filter — otherwise the per-tile count would drift from the
    /// actual drawn icons and the rotation would skip empty slots.</summary>
    private static bool IsRenderableEntity(Entity e)
        => e.Type == EntityType.Hero || e.Type == EntityType.Army
        || e.Type == EntityType.Caravan || e.Type == EntityType.TradeCaravan
        || e.Type == EntityType.VampireHorde;

    /// <summary>Count cities + renderable entities per tile on the visible
    /// layer. Cleared and rebuilt each frame so removed entities don't leak
    /// stale counts. Cursor map is reset to zero for the upcoming render pass
    /// — each presence-aware draw call bumps it to claim a slot.</summary>
    private void BuildPresenceMap(WorldLayer viewLayer)
    {
        _tilePresenceCount.Clear();
        _tilePresenceCursor.Clear();
        foreach (var civ in _sim.Civs)
            foreach (var c in civ.Cities)
            {
                if (c.Layer != viewLayer) continue;
                var key = (c.Col, c.Row);
                _tilePresenceCount[key] = _tilePresenceCount.GetValueOrDefault(key) + 1;
            }
        foreach (var e in _sim.Entities)
        {
            if (e.Layer != viewLayer) continue;
            if (!IsRenderableEntity(e)) continue;
            var key = (e.Col, e.Row);
            _tilePresenceCount[key] = _tilePresenceCount.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>Called once by each presence (city/entity) at draw time. For
    /// solo-presence tiles returns <c>(true, false)</c> — draw normally, no
    /// alternation needed. For multi-presence tiles, advances a per-tile
    /// cursor: returns <c>(true, true)</c> only for the slot currently in the
    /// spotlight (decided by <see cref="Time.TotalF"/>), <c>(false, false)</c>
    /// otherwise. The <c>isActive</c> flag tells the caller to add extra
    /// pulse/flash so the rotating element is unmistakable.</summary>
    private (bool draw, bool isActive) PresenceSlot(int col, int row)
    {
        var key = (col, row);
        if (!_tilePresenceCount.TryGetValue(key, out int count) || count <= 1)
            return (true, false);
        int mySlot = _tilePresenceCursor.GetValueOrDefault(key);
        _tilePresenceCursor[key] = mySlot + 1;
        int activeSlot = ((int)(Time.TotalF / MULTI_PRESENCE_PERIOD)) % count;
        return (mySlot == activeSlot, mySlot == activeSlot);
    }

    private void RenderEntityIcons()
    {
        if (_sim.Civs.Count == 0) return;
        var viewLayer = IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface;
        // Reconcile animated-mob state across BOTH layers (death detection)
        // before the layer-filtered draw pass.
        _mobAnim.Sync(_sim.Entities);
        float idlePulse = Anim.Pulse(0.94f, 1.08f, period: 1.5f);
        float spike = Anim.Pulse(0.90f, 1.18f, period: 0.7f);
        float bob = Anim.PingPong(-0.12f, 0.12f, period: 1.8f);
        // Strong "spotlight" pulse for the active slot when this entity is on
        // a multi-presence tile.
        float spotPulse = Anim.Pulse(0.85f, 1.32f, period: 0.55f);
        foreach (var e in _sim.Entities)
        {
            // Only render entities on the currently visible layer.
            if (e.Layer != viewLayer) continue;
            if (!IsRenderableEntity(e)) continue;
            var (draw, isActive) = PresenceSlot(e.Col, e.Row);
            if (!draw) continue;
            bool selected = (_selCol == e.Col && _selRow == e.Row);
            bool hovered  = (_hoverCol == e.Col && _hoverRow == e.Row);

            // Animated mobs (per-race heroes + caravan donkeys) use the
            // dedicated sprite sheets. Armies / vampire hordes / art-less
            // races fall through to the static cell / colored-hex marker.
            if (_mobAnim.Handles(e))
            {
                bool battled = _sim.RecentBattles.Contains((e.Col, e.Row, e.Layer));
                _mobAnim.Draw(e, selected, hovered, isActive, battled);
                continue;
            }
            if (e.Type == EntityType.Hero)
            {
                int eCell = TileDb.Entity("HERO" + (StableHash(e.FirstName + e.Surname) % 18));
                if (eCell >= 0)
                {
                    float es = isActive ? Anim.Pulse(1.0f, 1.16f, period: 0.55f)
                             : (selected || hovered) ? 1.09f : 1f;
                    DrawEntityCell(e.Col, e.Row, eCell, es, 255);
                    continue;
                }
            }

            float baseScale = e.Type switch
            {
                EntityType.Hero         => 0.50f,
                EntityType.Caravan      => 0.46f,
                EntityType.TradeCaravan => 0.42f,
                EntityType.VampireHorde => 0.58f + Math.Min(0.25f, e.Strength / 350f),
                _                       => 0.55f + Math.Min(0.30f, e.Strength / 400f),
            };
            float scale = baseScale * (isActive ? spotPulse
                                       : (selected || hovered) ? spike : idlePulse);
            float wOuter = HexLayout.HEX_W * scale, hOuter = HexLayout.HEX_H * scale;
            const float innerRatio = 0.65f;
            float wInner = wOuter * innerRatio, hInner = hOuter * innerRatio;
            var (cx, cy) = HexLayout.HexCenter(e.Col, e.Row);

            bool isCaravan      = e.Type == EntityType.Caravan;
            bool isTradeCaravan = e.Type == EntityType.TradeCaravan;
            bool isVampire      = e.Type == EntityType.VampireHorde;
            Color outlineColor;
            Color coreColor;
            if (isVampire)
            {
                outlineColor = new Color(180,  60, 200, (byte)(selected ? 255 : 230));
                coreColor    = new Color( 18,   8,  20, 255);
            }
            else if (isTradeCaravan)
            {
                bool tribute = e.Route?.IsForceful == true;
                outlineColor = tribute
                    ? new Color(220,  60,  60, (byte)(selected ? 255 : 235))
                    : new Color(255, 215,  90, (byte)(selected ? 255 : 235));
                var col = e.Owner.Color;
                coreColor = new Color((byte)col[0], (byte)col[1], (byte)col[2], 255);
            }
            else if (isCaravan)
            {
                outlineColor = new Color(245, 200, 120, (byte)(selected ? 255 : 235));
                var col = e.Owner.Color;
                coreColor = new Color((byte)col[0], (byte)col[1], (byte)col[2], 255);
            }
            else
            {
                outlineColor = new Color(255, 255, 255, (byte)(selected ? 255 : 240));
                var col = e.Owner.Color;
                coreColor = new Color((byte)col[0], (byte)col[1], (byte)col[2], 255);
            }
            float drawCx = cx + ((isCaravan || isTradeCaravan) ? bob * HexLayout.HEX_W * 0.12f : 0f);

            SpriteBatcher.DrawHexPointyTop(drawCx, cy, wOuter, hOuter,
                outlineColor, SpriteLayer.Ground);
            SpriteBatcher.DrawHexPointyTop(drawCx, cy, wInner, hInner,
                coreColor, SpriteLayer.Ground);
        }
        // Hero death animations play at the last hex after the sim removes
        // them (on the visible layer only).
        _mobAnim.RenderDeaths(viewLayer);
    }

    /// <summary>Lay directional road tiles along every active trade route.
    /// The path is sampled in pixel space (robust to the odd-q layout) into an
    /// ordered list of hexes; each interior hex gets a road cell whose edge
    /// mask connects toward its previous and next path hex. Endpoints are
    /// skipped (the settlement tile sits there). Deduped per frame so crossing
    /// routes don't double-draw a tile.</summary>
    private void RenderTradeRoads()
    {
        if (_sim.TradeRoutes.Count == 0) return;
        var done = new HashSet<(int, int)>();
        foreach (var r in _sim.TradeRoutes)
        {
            // From/To are `null!` and can be stale (endpoint city destroyed).
            // Skip such routes — never dereference a null endpoint (doing so
            // every frame here would abort Render and take the GUI with it).
            if (r.From == null || r.To == null) continue;
            // Lay roads along the route's actual land path (already routed
            // around water at establishment). Skip routes without one.
            if (r.Path == null || r.Path.Count < 2) continue;
            var path = new List<(int c, int r)>(r.Path.Count);
            foreach (var n in r.Path) path.Add((n.Col, n.Row));

            // Interior hexes only — connect toward neighbours on the path.
            for (int i = 1; i < path.Count - 1; i++)
            {
                var (cc, rr) = path[i];
                if (!done.Add((cc, rr))) continue;
                // Roads never cross water/ocean/lava — only passable land.
                if (_sim.IsPassable != null && !_sim.IsPassable(cc, rr)) continue;
                if (_sim.CityAt(cc, rr) != null) continue;   // don't pave a settlement
                var prev = path[i - 1];
                var next = path[i + 1];
                int mask = 0;
                for (int k = 0; k < 6; k++)
                {
                    var nb = HexLayout.Neighbor(cc, rr, k);
                    if (nb == prev || nb == next) mask |= 1 << TileDb.DirOfK[k];
                }
                int cell = TileDb.Road(mask);
                if (cell < 0) continue;     // no road art for this exact joint
                DrawEntityCell(cc, rr, cell, 1f, 255);
            }
        }
    }

    /// <summary>Flash the battle badge on every hex where combat resolved
    /// last turn (Sim.RecentBattles). Smaller than a full tile and pulsing in
    /// size + alpha so it reads as an alert; drawn last so it sits above
    /// terrain, settlements and units.</summary>
    private void RenderBattleBadges()
    {
        if (_sim.RecentBattles.Count == 0) return;
        int cell = TileDb.Entity("BADGE_BATTLE");
        if (cell < 0) return;
        var viewLayer = IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface;
        float s = Anim.Pulse(0.55f, 0.78f, period: 0.4f);
        byte a = (byte)Math.Clamp(255f * Anim.Pulse(0.6f, 1.0f, period: 0.4f), 0f, 255f);
        foreach (var (col, row, layer) in _sim.RecentBattles)
        {
            if (layer != viewLayer) continue;
            DrawEntityCell(col, row, cell, s, a);
        }
    }

    /// <summary>Farm-stage entity names, indexed by cycle phase. Each derived
    /// farm tile advances through these every turn: planted-wet → wet →
    /// grown → ready-to-harvest, then loops.</summary>
    private static readonly string[] FarmStages =
        { "WET_WHEAT_FARM", "CROP_FARM", "HARVEST_WHEAT_FARM", "HARVEST_FARM" };

    /// <summary>Persistent farm hexes → owning city. Built once per world
    /// (and on End Turn so it tracks founded/lost cities) instead of being
    /// re-derived every frame, so farms are stable AND clickable. Every race
    /// gets farms — a 2-ring search means even tightly-packed dwarven holds
    /// find farmland on their mountain neighbors.</summary>
    private readonly Dictionary<(int Col, int Row), City> _farms = new();

    /// <summary>Trees atlas (assets/trees.png) — separate material from the
    /// main hex spritesheet so the batcher keeps them in their own batch.</summary>
    private Material _treesMat = null!;
    private DecorationCatalog _decorationCatalog = null!;
    private readonly DecorationLayer _decorations = new();
    private const int FARMS_PER_CITY = 3;

    /// <summary>(Re)build the farm map: for each surface city, claim up to
    /// FARMS_PER_CITY passable non-city tiles from its 1st then 2nd hex ring,
    /// deduped globally. Deterministic ordering → stable farm layout.</summary>
    private void RebuildFarms()
    {
        _farms.Clear();
        if (_sim.Civs.Count == 0) return;
        foreach (var civ in _sim.Civs)
        foreach (var city in civ.Cities)
        {
            if (city.Layer != WorldLayer.Surface) continue;
            // The Shadow (and any evil/corrupted realm) does not farm — it
            // enslaves and extracts via tribute. No farms in its dominion.
            if (civ.IsEvil) continue;
            // Dwarves mine, they don't farm — no farms around dwarven holds.
            if (((city.Race ?? civ.Race)?.Name ?? "").Contains("Dwarf")) continue;
            int placed = 0;
            // Ring 1, then ring 2 (neighbors of neighbors), in fixed order.
            for (int ring = 0; ring < 2 && placed < FARMS_PER_CITY; ring++)
            for (int k = 0; k < 6 && placed < FARMS_PER_CITY; k++)
            {
                var (mc, mr) = HexLayout.Neighbor(city.Col, city.Row, k);
                int cnt = ring == 0 ? 1 : 6;
                for (int kk = 0; kk < cnt && placed < FARMS_PER_CITY; kk++)
                {
                    var (fc, fr) = ring == 0 ? (mc, mr)
                                             : HexLayout.Neighbor(mc, mr, kk);
                    if ((uint)fc >= MAP_W || (uint)fr >= MAP_H) continue;
                    var key = (fc, fr);
                    if (_farms.ContainsKey(key)) continue;
                    if (_sim.IsPassable != null && !_sim.IsPassable(fc, fr)) continue;
                    if (_sim.CityAt(fc, fr) != null) continue;
                    _farms[key] = city;
                    placed++;
                }
            }
        }
    }

    /// <summary>Current farm-stage name + sheet cell for a farm hex (stage
    /// advances with Turn; staggered by tile hash so neighbours aren't in
    /// lock-step).</summary>
    private (string name, int cell) FarmStageAt(int col, int row)
    {
        int s = (_sim.Turn + StableHash($"{col},{row}")) % FarmStages.Length;
        return (FarmStages[s], TileDb.Entity(FarmStages[s]));
    }

    /// <summary>Up to 2 farm tiles per surface settlement, on deterministic
    /// passable land neighbors (never water, never another settlement). Each
    /// farm's stage = (Turn + tileHash) % FarmStages.Length, so they progress
    /// through wet→harvest with every End Turn and neighboring farms aren't
    /// all in lock-step. Surface-only; deduped so two cities never double a
    /// shared neighbor.</summary>
    private void RenderFarms()
    {
        if (IsUnderworldView || _farms.Count == 0) return;
        foreach (var ((fc, fr), _) in _farms)
        {
            int cell = FarmStageAt(fc, fr).cell;
            if (cell >= 0) DrawEntityCell(fc, fr, cell, 1f, 255);
        }
    }

    /// <summary>Scan every surface + underworld tile; for each whose biome
    /// family appears in the decoration catalog (forests stripped of their
    /// baked-in tree sprites), scatter N tree decorations at jittered
    /// sub-tile positions. Deterministic via <see cref="StableHash"/> so a
    /// regen with the same seed lands trees in the same places. Called once
    /// after world build / regen — trees don't move (yet); when effects
    /// (growth / fire / cutting) ship, they'll mutate this layer in place.</summary>
    private void RebuildForestDecorations()
    {
        _decorations.Clear();
        if (_decorationCatalog == null) return;
        for (int layerIdx = 0; layerIdx < 2; layerIdx++)
        {
            var layer = layerIdx == 0 ? WorldLayer.Surface : WorldLayer.Underworld;
            var tiles = layer == WorldLayer.Surface ? _world.Tiles : _world.UnderTiles;
            for (int row = 0; row < MAP_H; row++)
                for (int col = 0; col < MAP_W; col++)
                {
                    string fam = TileDb.Family(tiles[row * MAP_W + col]);
                    if (!_decorationCatalog.TryGetForest(fam, out var rule)) continue;
                    if (rule.TreeRows.Length == 0 || rule.MaxTrees <= 0) continue;
                    ScatterTrees(col, row, layer, rule);
                }
        }
    }

    /// <summary>Place [MinTrees,MaxTrees] tree decorations on one hex,
    /// sampled from the rule's atlas rows. Position + atlas-cell + size
    /// jitter are all derived from <see cref="StableHash"/> of (col,row,i)
    /// so re-running gives the same layout — the world looks identical
    /// every regen.</summary>
    private void ScatterTrees(int col, int row, WorldLayer layer, DecorationCatalog.ForestRule rule)
    {
        int seed = StableHash($"{col},{row},{(int)layer}");
        int span = rule.MaxTrees - rule.MinTrees + 1;
        int n = rule.MinTrees + (span > 0 ? seed % span : 0);
        // Trees clustered within ~70% of the hex radius so they don't spill
        // visually onto neighbour hexes (some overflow is fine — that's how
        // Worldbox gets the lush look — but a tight cap keeps clusters
        // readable as belonging to one tile).
        float rMax = HexLayout.HEX_W * 0.35f;
        for (int i = 0; i < n; i++)
        {
            int h = StableHash($"{col},{row},{(int)layer},{i}");
            int rowIdx = rule.TreeRows[h % rule.TreeRows.Length];
            int colIdx = (h / 7) % _decorationCatalog.TreeCols;
            // Polar jitter so trees cluster near center, edges feather out.
            float ang = ((h / 31) % 360) * (MathF.PI / 180f);
            float rad = (((h / 53) % 1000) / 1000f) * rMax;
            float ox  = MathF.Cos(ang) * rad;
            float oy  = MathF.Sin(ang) * rad;
            // ±15% size jitter so the cluster doesn't look rubber-stamped.
            float scale = 0.85f + (((h / 97) % 100) / 100f) * 0.30f;
            _decorations.Add(new Decoration(col, row, layer, colIdx, rowIdx, ox, oy, scale));
        }
    }

    /// <summary>Paint the decoration overlay layer for the visible world
    /// layer. Each decoration draws on <see cref="SpriteLayer.Object"/> with
    /// its world Y as sortY, so trees Y-sort correctly amongst themselves
    /// (a southern tree draws over a northern one). Called after the ground
    /// pass and before settlement/entity icons.</summary>
    private void RenderDecorations(WorldLayer viewLayer)
    {
        if (_decorationCatalog == null || _decorations.Count == 0) return;
        float worldPerSrc = _decorationCatalog.TreeWorldPerSrcPx;
        float baseSize    = _decorationCatalog.TreeCellSize * worldPerSrc;
        int atlasCols     = _decorationCatalog.TreeCols;
        int atlasRows     = _decorationCatalog.TreeRows;
        foreach (var d in _decorations.OnLayer(viewLayer))
        {
            var (cx, cy) = HexLayout.HexCenter(d.Col, d.Row);
            float size = baseSize * d.Scale;
            float px = cx + d.OffsetX - size * 0.5f;
            // Anchor the tree at the bottom of its sprite (so taller trees
            // grow upward from the same ground line as shorter ones).
            float py = cy + d.OffsetY - size;
            SpriteBatcher.DrawTexture(_treesMat, d.AtlasCol, d.AtlasRow,
                atlasCols, atlasRows, px, py, size, size,
                Color.White, SpriteLayer.Object, sortY: cy + d.OffsetY);
        }
    }

    /// <summary>Resource deposit → entity-art name. The richest deposits
    /// (Diamond) are a gold mine; everything else is a cave entrance matched
    /// to the tile's terrain family (snow/desert/swamp/hills/dirt/mountain,
    /// else a grass cave).</summary>
    private static string ResourceEntityName(ResourceType rt, string fam)
    {
        if (rt == ResourceType.Diamond)   return "GOLD_MINE";
        if (fam.Contains("SNOW"))         return "CAVE_SNOW_ENTITY";
        if (fam.Contains("SWAMP"))        return "CAVE_SWAMP_ENTITY";
        if (fam.Contains("HOT_DESERT"))   return "CAVE_HOT_DESERT_ENTITY";
        if (fam.Contains("DESERT"))       return "CAVE_DESERT_ENTITY";
        if (fam.Contains("HILLS"))        return "CAVE_HILLS_ENTITY";
        if (fam.Contains("DIRT"))         return "CAVE_DIRT_ENTITY";
        if (fam.Contains("MOUNTAIN"))     return "MOUNTAIN_ENTRANCE_ENTITY";
        return "CAVE_GRASS_ENTITY";
    }

    /// <summary>The entity-art name for a settlement: race/evil-specific tile
    /// for capitals, otherwise a civ-colored tiered settlement
    /// (town→city→city-2→city-3 by tier). Falls back across the 5 color sets
    /// by civ index so realms read distinctly.</summary>
    // Only the colors with a COMPLETE town/city/city-2/city-3 set in the ini
    // (purple has just town+tower, so it's excluded from the rotation —
    // purple realms still get a proper capital via the race/evil branch).
    private static readonly string[] CivColorNames = { "BLUE", "BROWN", "GREEN", "RED" };
    private static string SettlementEntityName(City c)
    {
        var civ = c.Owner;
        string race = (c.Race ?? civ.Race)?.Name ?? "";
        if (c.IsCapital)
        {
            if (civ.IsEvil) return "EVIL_CAPITAL";
            if (race.Contains("Elf"))   return "ELVEN_CAPITAL";
            if (race.Contains("Dwarf")) return "DWARVEN_CAPITAL";
            // Human (and any other non-special race) → the dedicated
            // human-capital tile (the ini's [101,3], relabeled from
            // elven-castle per design).
            return "HUMAN_CAPITAL";
        }
        // Non-capital dwarven holds are always mountain structures — bigger
        // tiers (castle/fortress) = mountain castle, smaller (village/city)
        // = a mountain entrance/gate. The capital keeps DWARVEN_CAPITAL above.
        if (race.Contains("Dwarf"))
            return c.Tier >= 2 ? "MOUNTAIN_CASTLE" : "MOUNTAIN_ENTRANCE_ENTITY";

        string col = CivColorNames[Math.Abs(civ.Index) % CivColorNames.Length];
        return c.Tier switch
        {
            0 => $"{col}_TOWN_ENTITY",
            1 => $"{col}_CITY_ENTITY",
            2 => $"{col}_CITY_2_ENTITY",
            _ => $"{col}_CITY_3_ENTITY",
        };
    }


    /// <summary>Draw a full entity sheet-cell over a hex, biome-agnostic
    /// (drawn after the ground pass on the same layer → on top, the sprite's
    /// own transparency lets the biome show at the edges). Scale 1 = perfectly
    /// tiled; hover/select/spotlight nudge it slightly for feedback.</summary>
    /// <summary>Order-independent non-negative string hash — stable across
    /// frames and runs, so a given hero/army always picks the same sprite.</summary>
    private static int StableHash(string s)
    {
        int h = 17;
        foreach (char c in s) h = unchecked(h * 31 + c);
        return h & 0x7fffffff;
    }

    private void DrawEntityCell(int col, int row, int cell, float scale, byte alpha)
    {
        if (cell < 0) return;
        int sc = cell % HexLayout.SHEET_COLS, sr = cell / HexLayout.SHEET_COLS;
        HexLayout.GetCellRect(col, row, out float x, out float y);
        float w = HexLayout.TILE_W * scale, h = HexLayout.TILE_H * scale;
        x += (HexLayout.TILE_W - w) * 0.5f;
        y += (HexLayout.TILE_H - h) * 0.5f;
        SpriteBatcher.DrawTexture(_sheet, sc, sr, HexLayout.SHEET_COLS, HexLayout.SHEET_ROWS,
            x, y, w, h, new Color(255, 255, 255, alpha), SpriteLayer.Ground);
    }

    /// <summary>Settlements as full tiled entity sprites on the overlay
    /// (replaces the old white-hex markers). Capitals/villages/cities pick
    /// their art from <see cref="SettlementEntityName"/>; if the ini has no
    /// matching entity cell the old marker is used so nothing vanishes.</summary>
    private void RenderSettlementIcons()
    {
        if (_sim.Civs.Count == 0) return;
        var viewLayer = IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface;
        float pulse     = Anim.Pulse(1.00f, 1.07f, period: 1.5f);
        float spotPulse = Anim.Pulse(1.00f, 1.16f, period: 0.55f);
        float spotFlashA = Anim.Pulse(0.6f, 1.0f, period: 0.55f);
        foreach (var civ in _sim.Civs)
        {
            foreach (var city in civ.Cities)
            {
                if (city.Layer != viewLayer) continue;
                var (draw, isActive) = PresenceSlot(city.Col, city.Row);
                if (!draw) continue;
                bool selected = (_selCol == city.Col && _selRow == city.Row);
                bool hovered  = (_hoverCol == city.Col && _hoverRow == city.Row);
                int cell = TileDb.Entity(SettlementEntityName(city));
                if (cell < 0)
                {
                    // Fallback: original white-hex marker.
                    float bs = city.IsCapital ? 0.50f : 0.32f;
                    var (mcx, mcy) = HexLayout.HexCenter(city.Col, city.Row);
                    SpriteBatcher.DrawHexPointyTop(mcx, mcy,
                        HexLayout.HEX_W * bs, HexLayout.HEX_H * bs,
                        new Color(255, 255, 255, 220), SpriteLayer.Ground);
                    continue;
                }
                float scale = isActive ? spotPulse
                            : (selected || hovered) ? pulse : 1f;
                byte alpha = isActive
                    ? (byte)Math.Clamp(255f * spotFlashA, 0f, 255f)
                    : (byte)255;
                DrawEntityCell(city.Col, city.Row, cell, scale, alpha);
            }
        }
    }

    /// <summary>Resolve the ground spritesheet cell for a hex via the
    /// categorized <see cref="TileDb"/>: directional water-edge tile when a
    /// water hex borders land, a random land blend when a land hex borders a
    /// different land family, otherwise a deterministic base-biome variation.
    /// Falls back to the flat <see cref="TileSheet"/> map if the DB has no art
    /// for that family yet.</summary>
    /// <summary>Enchanted-forest families a 0%-corruption realm's forest
    /// domain converts to (cherry + yellow). All present in the ini's base
    /// set; previously the yellow variants went unused.</summary>
    private static readonly string[] EnchantedForestFamily =
        { "CHERRY_FOREST", "DENSE_YELLOW_FOREST", "SPARSE_YELLOW_FOREST" };

    private int ResolveGroundCell(int col, int row, Tile[] layer)
    {
        int self = row * MAP_W + col;
        if (!TileDb.Loaded) return TileSheet.SheetIndex(layer[self]);
        string fam = TileDb.Family(layer[self]);

        // The Shadow's blight: any tile inside an evil civ's dominion (the
        // main Shadow or a Darkness-corrupted realm) is a dead, arid waste —
        // the biome family is hard-replaced with arid plains regardless of
        // the underlying terrain. Checked first so it wins over enchanting.
        {
            var dmE = IsUnderworldView ? _world.UnderDomMap : _world.DomMap;
            sbyte ow = dmE[self];
            if (ow >= 0 && ow < _sim.Civs.Count && _sim.Civs[ow].IsEvil)
                return TileDb.HasBase("ARID_PLAINS_WITH_DIRT")
                    ? TileDb.Base("ARID_PLAINS_WITH_DIRT", col, row)
                    : TileSheet.SheetIndex(layer[self]);
        }

        // Forest biome stripping: if the decoration catalog claims this
        // forest family, render the underlying ground biome (grass / snow)
        // and let the overlay pass paint the trees on top. This is what
        // gives the Worldbox look — clean ground tile + scattered tree
        // sprites, instead of one big "forest" sprite per hex.
        if (_decorationCatalog != null
            && _decorationCatalog.TryGetForest(fam, out var fr)
            && TileDb.HasBase(fr.Ground))
            return TileDb.Base(fr.Ground, col, row);

        // Enchanted forests: a non-snow forest tile inside the domain of a
        // fully-pure realm (0% Darkness) becomes an enchanted cherry/yellow
        // forest. The whole family is swapped so base + blends all enchant.
        if (fam.Contains("FOREST") && !fam.Contains("SNOW"))
        {
            var dm = IsUnderworldView ? _world.UnderDomMap : _world.DomMap;
            sbyte o = dm[self];
            if (o >= 0 && o < _sim.Civs.Count && _sim.Civs[o].Darkness <= 0f)
                fam = EnchantedForestFamily[
                    StableHash($"{col},{row}") % EnchantedForestFamily.Length];
        }

        if (TileDb.IsWater(fam))
        {
            // Build a mask of EVERY edge that touches land (water-edge art is
            // "biome on the named edges, water on the rest"). Pick the
            // dominant coast biome group among those land neighbors — the
            // group is what the art is keyed on (CoastBiome folds every land
            // family into a connector biome that actually has water art).
            int mask = 0;
            var grp = new Dictionary<string, int>();
            string? best = null; int bestC = 0;
            for (int k = 0; k < 6; k++)
            {
                var nf = NeighborFamily(col, row, k, layer);
                if (nf == null || TileDb.IsWater(nf)) continue;
                mask |= 1 << TileDb.DirOfK[k];
                string g = TileDb.CoastBiome(nf);
                grp.TryGetValue(g, out int c); grp[g] = c + 1;
                if (c + 1 > bestC) { bestC = c + 1; best = g; }
            }
            if (best != null && mask != 0)
            {
                int cell = TileDb.WaterTransition(best, mask, col, row);
                if (cell >= 0) return cell;
                // No directional snow water art — frozen-shore stand-in.
                if (best == "SNOW" && TileDb.HasBase("WATER_WITH_ICE"))
                    return TileDb.Base("WATER_WITH_ICE", col, row);
            }
            int wb = TileDb.Base("WATER", col, row);
            return TileDb.HasBase("WATER") ? wb : TileSheet.SheetIndex(layer[self]);
        }

        // Land: a hex that touches water always renders as its CONNECTOR
        // biome (your rule — "before water always have biomes that have
        // connectors") so both sides of the shoreline agree with the
        // water-edge art.
        for (int k = 0; k < 6; k++)
        {
            var wn = NeighborFamily(col, row, k, layer);
            if (wn != null && TileDb.IsWater(wn))
            {
                string coast = TileDb.CoastBiome(fam);
                if (TileDb.HasBase(coast)) return TileDb.Base(coast, col, row);
                break;
            }
        }

        // Otherwise blend toward the dominant *different land* family.
        {
            string? best = null; int bestCount = 0;
            var count = new Dictionary<string, int>();
            for (int k = 0; k < 6; k++)
            {
                var nf = NeighborFamily(col, row, k, layer);
                if (nf == null || nf == fam || TileDb.IsWater(nf)) continue;
                count.TryGetValue(nf, out int c); count[nf] = c + 1;
                if (c + 1 > bestCount) { bestCount = c + 1; best = nf; }
            }
            if (best != null)
            {
                int t = TileDb.LandTransition(fam, best, col, row);
                if (t >= 0) return t;
            }
            int b = TileDb.Base(fam, col, row);
            return TileDb.HasBase(fam) ? b : TileSheet.SheetIndex(layer[self]);
        }
    }

    /// <summary>Family of the k-th flat-top neighbor, or null if off-map
    /// (off-map = no transition, treated as "same" by callers).</summary>
    private string? NeighborFamily(int col, int row, int k, Tile[] layer)
    {
        var (nc, nr) = HexLayout.Neighbor(col, row, k);
        if ((uint)nc >= MAP_W || (uint)nr >= MAP_H) return null;
        return TileDb.Family(layer[nr * MAP_W + nc]);
    }

    private string TileAt(int col, int row)
    {
        var layerTiles = IsUnderworldView ? _world.UnderTiles : _world.Tiles;
        return layerTiles[row * MAP_W + col].ToString();
    }

    // ── HUD GUI build ─────────────────────────────────────────────────────

    private void BuildGui()
    {
        var root = new BdvEngine.Gui.Root();
        if (_font != null) root.WithFont(_font);
        // Assign _gui IMMEDIATELY so a later throw in BuildGui can't leave it
        // null (which would NPE every Update/Render and kill the whole HUD).
        _gui = root;

        // ── Top-left: world info & seed controls. ──
        var info = new BdvEngine.Gui.VerticalLayout(16, 16, 460, 560)
            .WithSpacing(6f)
            .WithPadding(new BdvEngine.Gui.Padding(14, 12, 14, 12));
        info.WithBackground(new Color(18, 22, 32, 255))
            .WithBorder(new Color(95, 115, 160, 255), 2f);

        Label(info, "Bdv Hex Strategy", 0.46f, Color.White, h: 30);

        LiveLabel(info, () => $"<color=#ffd87a>Turn {_sim.Turn}</color>", 0.40f, Color.White, h: 28).Rich();
        info.Add(new BdvEngine.Gui.Button(0, 0, 200, 32, "End Turn")
            .WithFont(_font!, 0.34f)
            .OnClick(() =>
            {
                _sim.EndTurn();
                RecomputeBothDominions();
                RebuildFarms();
                _popHistory.Add((_sim.Turn, _sim.Civs.Sum(c => c.TotalPopulation)));
                // Cap history so the plot stays readable on long games.
                if (_popHistory.Count > 200) _popHistory.RemoveAt(0);
            })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior())
            .AddBehavior(new BdvEngine.Gui.TooltipBehavior("Advance the simulation one turn.")));

        LiveLabel(info, () =>
            _sim.Civs.Count == 0 ? "(no civilizations loaded)" :
            string.Join("   ", _sim.Civs.Select(c =>
                $"<color=#{c.Color[0]:x2}{c.Color[1]:x2}{c.Color[2]:x2}>" +
                $"{(c.IsEvil ? c.Name : c.Race.Name)}: {c.Cities.Count}c {c.Economy.Gold:F0}g D{c.Darkness:F0}</color>")),
            0.22f, Color.White, h: 18).Rich();

        Label(info, "Recent events", 0.24f, new Color(180, 190, 210, 255), h: 14);
        for (int i = 0; i < 6; i++)
        {
            int idx = i;
            LiveLabel(info, () => idx < _eventLog.Count ? _eventLog[idx] : "—",
                0.20f, new Color(220, 225, 240, 255), h: 12);
        }

        Label(info, " ", 0.20f, Color.White, h: 6);
        Label(info, $"{MAP_W}x{MAP_H} hex world", 0.26f, new Color(180, 190, 210, 255), h: 16);
        Label(info, "WASD pan · scroll zoom · click selects", 0.24f, new Color(170, 180, 200, 255), h: 14);

        var seedInput = new BdvEngine.Gui.TextInput(0, 0, 220, 28, _seedInput)
            .WithFont(_font!, 0.30f)
            .WithPlaceholder("Seed (Enter to apply)")
            .OnChange(s => _seedInput = s)
            .OnSubmit(s =>
            {
                if (int.TryParse(s, out int v) && v != 0) RegenerateWorld(v);
            });
        info.Add(seedInput);
        info.Add(new BdvEngine.Gui.Button(0, 0, 130, 28, "Random Seed")
            .WithFont(_font!, 0.30f)
            .OnClick(() =>
            {
                int v = new Random().Next(1, 999_999);
                _seedInput = v.ToString();
                seedInput.Text = _seedInput;
                RegenerateWorld(v);
            })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior())
            .AddBehavior(new BdvEngine.Gui.TooltipBehavior("Roll a fresh seed and regenerate the world.")));

        info.Add(new BdvEngine.Gui.Button(0, 0, 130, 28, "Help")
            .WithFont(_font!, 0.30f)
            .OnClick(() => OpenHelpPopup(root))
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior())
            .AddBehavior(new BdvEngine.Gui.TooltipBehavior("Show controls and credits.")));

        // Explicit Realms toggle in the HUD (in addition to the sidebar's
        // edge tab, which is a thin 24px strip easy to miss). Deterministic —
        // toggles the sidebar regardless of tab visibility/positioning.
        info.Add(new BdvEngine.Gui.Button(0, 0, 180, 28, "Realms ▤")
            .WithFont(_font!, 0.30f)
            .OnClick(() => _realmsSidebar?.Toggle())
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior())
            .AddBehavior(new BdvEngine.Gui.TooltipBehavior("Open/close the realms sidebar.")));

        // World-layer toggle: surface ↔ underworld. The sim still ticks both
        // layers every turn; this only flips what the renderer reads.
        var layerBtn = new BdvEngine.Gui.Button(0, 0, 180, 28, "View: Surface ▲")
            .WithFont(_font!, 0.30f);
        layerBtn.OnClick(() =>
        {
            _renderLayer = IsUnderworldView ? RenderLayer.Surface : RenderLayer.Underworld;
            layerBtn.Label = IsUnderworldView ? "View: Underworld ▼" : "View: Surface ▲";
        });
        layerBtn.AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior());
        layerBtn.AddBehavior(new BdvEngine.Gui.TooltipBehavior(
            "Flip between the surface map and the underworld caves. Both layers tick on the same turn."));
        info.Add(layerBtn);
        LiveLabel(info, () => $"Seed: {_seed}   Zoom: {Camera.Zoom:F3}x",
            0.30f, new Color(220, 225, 240, 255), h: 18);
        LiveLabel(info, () =>
            _hoverCol < 0 ? "Hover: —"
                          : $"Hover: ({_hoverCol},{_hoverRow}) {TileAt(_hoverCol, _hoverRow)}{CivLabel(_hoverCol, _hoverRow)}",
            0.26f, Color.White, h: 16);
        LiveLabel(info, () =>
            _selCol < 0 ? "Selected: —"
                        : $"Selected: ({_selCol},{_selRow}) {TileAt(_selCol, _selRow)}{CivLabel(_selCol, _selRow)}",
            0.26f, Color.White, h: 16);
        root.Add(info);
        _hudInfo = info;

        // ── Top-right: filters as a ToggleGroup (radio buttons). ──
        var filters = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(-16, 110, 230, 240)
            .AnchorTo(BdvEngine.Gui.Anchor.TopRight);
        filters.WithBackground(new Color(18, 22, 32, 230))
               .WithBorder(new Color(95, 115, 160, 255), 2f);
        filters.Add(new BdvEngine.Gui.Label(14, 10, "Filters").WithScale(0.40f));

        var filterGroup = new BdvEngine.Gui.ToggleGroup();
        filters.Add(new BdvEngine.Gui.Toggle(14, 44, 200, 22, "None", _filter == FilterMode.None)
            .WithFont(_font!, 0.30f)
            .OnChange(v => { if (v) _filter = FilterMode.None; })
            .InGroup(filterGroup));
        filters.Add(new BdvEngine.Gui.Toggle(14, 70, 200, 22, "Civilization", _filter == FilterMode.Civilization)
            .WithFont(_font!, 0.30f)
            .OnChange(v => { if (v) _filter = FilterMode.Civilization; })
            .InGroup(filterGroup));
        filters.Add(new BdvEngine.Gui.Toggle(14, 96, 200, 22, "Trade routes", _filter == FilterMode.Trade)
            .WithFont(_font!, 0.30f)
            .OnChange(v => { if (v) _filter = FilterMode.Trade; })
            .InGroup(filterGroup));
        filters.Add(new BdvEngine.Gui.Toggle(14, 122, 200, 22, "Corruption", _filter == FilterMode.Corruption)
            .WithFont(_font!, 0.30f)
            .OnChange(v => { if (v) _filter = FilterMode.Corruption; })
            .InGroup(filterGroup));
        filters.Add(new BdvEngine.Gui.LiveLabel(14, 156, () => $"Active: <color=#ffd87a>{_filter}</color>")
            .WithScale(0.28f).WithColor(new Color(220, 225, 240, 255)).Rich());
        filters.Add(new BdvEngine.Gui.LiveLabel(14, 184, () =>
        {
            if (_hoverCol < 0) return "Owner: —";
            var dom = IsUnderworldView ? _world.UnderDomMap : _world.DomMap;
            sbyte d = dom[_hoverRow * MAP_W + _hoverCol];
            if (d < 0) return "Owner: unowned";
            if (d >= _sim.Civs.Count) return "Owner: unknown";
            var civ = _sim.Civs[d];
            string hex = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
            return $"Owner: <color={hex}>{civ.Name}</color>";
        }).WithScale(0.26f).Rich());
        root.Add(filters);
        _hudFilters = filters;

        // ── Bottom-left: tile preview with sheet stepper ──
        // var preview = new BdvEngine.Gui.Panel(20, 540, 280, 280)
        //     .WithBackground(new Color(18, 22, 32, 230))
        //     .WithBorder(new Color(95, 115, 160, 255), 2f);
        // preview.Add(new BdvEngine.Gui.Label(14, 12, "Tile Preview").WithScale(0.42f).WithColor(new Color(220, 225, 240, 255)));
        // _previewImage = preview.Add(new BdvEngine.Gui.Image(14, 50, 130, 132, _sheet)
        //     .WithSubRect(0, 0, HexLayout.SHEET_COLS, HexLayout.SHEET_ROWS));
        // _previewLabel = preview.Add(new BdvEngine.Gui.Label(160, 60, "Grass")
        //     .WithScale(0.36f).WithColor(new Color(255, 240, 200, 255))
        //     .WithAnim(new TextAnim { WaveAmplitude = 2f, WaveSpeed = 4f, Stagger = 0.12f }));
        // preview.Add(new BdvEngine.Gui.Arrow(160, 100, 28, BdvEngine.Gui.ArrowDirection.Left)
        //     .OnClick(() => StepPreview(-1))
        //     .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior(0.92f, 1.12f, 0.7f)));
        // preview.Add(new BdvEngine.Gui.Arrow(196, 100, 28, BdvEngine.Gui.ArrowDirection.Right)
        //     .OnClick(() => StepPreview(+1))
        //     .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior(0.92f, 1.12f, 0.7f)));
        // preview.Add(new BdvEngine.Gui.Label(14, 195, "Camera Speed").WithScale(0.30f).WithColor(new Color(180, 190, 210, 255)));
        // preview.Add(new BdvEngine.Gui.Slider(14, 220, 250, 14, 100f, 2000f, _camSpeed).OnChange(v => _camSpeed = v));
        // root.Add(preview);

        // ── Left-edge Realms sidebar ──
        // Full-height anchored panel with two sections: the realms overview
        // (one row per civ with color swatch + live stats) and a "selected
        // tile" info pane that updates with whatever the player has clicked.
        // Toggleable via the "Realms ◀" button above; starts closed.
        _realmsSidebar = new BdvEngine.Gui.Sidebar(BdvEngine.Gui.SidebarSide.Left, 340);

        var realmsSection = new BdvEngine.Gui.SidebarSection("Realms of the World", 340, 540);
        // One LiveLabel per civ slot (rebuilt every render). Capped at 12 so
        // the section stays a fixed size even as civs collapse / spawn.
        const int MAX_REALM_ROWS = 12;
        for (int i = 0; i < MAX_REALM_ROWS; i++)
        {
            int slot = i;  // capture
            // Color swatch — small panel painted with the civ's color, no border.
            var row = new BdvEngine.Gui.HorizontalLayout(0, 0, 320, 32)
                .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(0, 4, 0, 4));
            // Swatch + label are non-pickable so the whole row is the single
            // click target — clicking anywhere on a realm flies to its capital.
            var swatch = new BdvEngine.Gui.Panel(0, 0, 18, 18).NotPickable();
            row.Add(swatch);
            var info2 = new BdvEngine.Gui.LiveLabel(0, 0, () =>
            {
                if (slot >= _sim.Civs.Count) return "";
                var civ = _sim.Civs[slot];
                string evilTag = civ.IsEvil ? "  <color=#ff5566>EVIL</color>" : "";
                string col = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
                return $"<color={col}>{civ.Name}</color>{evilTag}\n" +
                       $"  {civ.Cities.Count}c · {civ.Economy.Gold:F0}g · D{civ.Darkness:F0} · {civ.TotalPopulation:N0}";
            });
            info2.WithScale(0.22f).WithColor(Color.White);
            info2.Rich();
            row.Add(info2);
            // Clickable: subtle hover pulse + fly-to-capital on click.
            row.AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior(0.98f, 1.045f, 0.9f));
            row.AddBehavior(new ClickBehavior(() => TravelToCivCapital(slot)));
            realmsSection.Add(row);

            // Hook each row's swatch to track its civ's color live.
            int slotRef = slot;
            swatch.AddBehavior(new LiveBackgroundBehavior(() =>
            {
                if (slotRef >= _sim.Civs.Count) return null;
                var c = _sim.Civs[slotRef].Color;
                return new Color((byte)c[0], (byte)c[1], (byte)c[2], (byte)255);
            }));
        }
        _realmsSidebar.Add(realmsSection);

        // Population-over-time plot. Live series — getter is the App's running
        // _popHistory list, so the plot tracks sim state turn-by-turn. Auto Y
        // range; X range pinned to the actual recorded turn span. Demonstrates
        // the new BdvEngine Plot widget plus the WithModulate fluent setter
        // (for a subtle warm tint).
        var plotSection = new BdvEngine.Gui.SidebarSection("Population (live)", 340, 180);
        var popPlot = new BdvEngine.Gui.Plot(0, 0, 320, 160)
            .WithBackground(new Color(14, 18, 28, 220))
            .WithBorder(new Color(70, 85, 120, 200), 1f)
            .WithFont(_font!, labelScale: 0.18f)
            .WithGrid(4, 4)
            .WithAxisColor(new Color(180, 190, 210, 220));
        popPlot.AddLine("Total Pop",
            () => _popHistory,
            new Color(120, 220, 255, 255),
            width: 1.5f);
        plotSection.Add(popPlot);
        _realmsSidebar.Add(plotSection);

        var selectedSection = new BdvEngine.Gui.SidebarSection("Selected Tile", 340, 200);
        selectedSection.Add(new BdvEngine.Gui.LiveLabel(0, 0, () =>
        {
            if (_selCol < 0) return "Click a tile to inspect.";
            // Layer-aware: read the dom map matching the currently visible
            // world layer so a selected cave tile reports its dwarven owner,
            // not whichever surface kingdom happens to be overhead.
            var dom = IsUnderworldView ? _world.UnderDomMap : _world.DomMap;
            sbyte d = dom[_selRow * MAP_W + _selCol];
            string owner = (d >= 0 && d < _sim.Civs.Count) ? _sim.Civs[d].Name : "unowned";
            return $"Hex ({_selCol}, {_selRow}) — {(IsUnderworldView ? "Underworld" : "Surface")}\n" +
                   $"Tile: {TileAt(_selCol, _selRow)}\n" +
                   $"Owner: {owner}";
        }).WithScale(0.24f).WithColor(Color.White));
        _realmsSidebar.Add(selectedSection);

        // Sidebar belongs in the Panels layer — above the HUD info/filters
        // panels, below any modal. Layer order dominates sibling-order so
        // we no longer need BringToFront.
        root.Add(_realmsSidebar, BdvEngine.Gui.UiLayer.Panels);

        _gui = root;
        UpdatePreview();
    }

    // RealmSwatchSync moved to Ui/LiveBackgroundBehavior.cs — generic enough
    // to be useful for any live-color swatch.

    /// <summary>Re-run world generation with the given seed and re-build the
    /// simulation on top. Pulled out of the Random/Submit handlers so they share
    /// one body — same flow as initial OnLoad world build.</summary>
    /// <summary>The nation's HARD terrain whitelist, or null if unrestricted.
    /// Strict-terrain races (dwarves → mountains, elves → forests) may only
    /// spawn/expand on the biomes in their <see cref="RaceDef.TerrainAffinity"/>;
    /// mountain-locked races additionally get the underworld expansion.</summary>
    private string[]? StrictAffinityForNation(int n)
    {
        var race = _sim.RaceForNation(n);
        if (race == null || !race.StrictTerrain) return null;
        return race.TerrainAffinity;
    }

    private void RegenerateWorld(int seed)
    {
        _seed = seed;
        // Fresh world — drop mob anim state so the rebuild isn't read as a
        // mass death (every old entity vanishing at once).
        _mobAnim.Reset();
        _world.Generate(seed, _sim.TotalStartingRealms, NATION_COUNT, StrictAffinityForNation);
        _sim.BuildFromCivMap(_world.CivMap, MAP_W, MAP_H, _seed,
            underCivMap: _world.UnderCivMap);
        _sim.SpawnEvilCiv(_world.CivMap, MAP_W, MAP_H, _sim.TileNameAt!, _sim.IsPassable!);
        _sim.SeedResources(_seed);
        RecomputeBothDominions();
        RebuildFarms();
        RebuildForestDecorations();
        _popHistory.Clear();
        _popHistory.Add((_sim.Turn, _sim.Civs.Sum(c => c.TotalPopulation)));
    }

    /// <summary>Refresh both layer's dominion maps. Each pass filters Sim.Civs
    /// cities by Layer (see Sim.ComputeDominion), so a surface-only civ shows
    /// up only in DomMap and a dwarven realm with deep cavern holds shows up
    /// in BOTH (its surface mountain hold contributes to DomMap, its
    /// underground colonies to UnderDomMap). Terrain affinity uses the right
    /// tile array per layer.</summary>
    private void RecomputeBothDominions()
    {
        // Surface: a tile is "water" if it's a carved river/lake (WaterMask)
        // or open ocean (Height < sea-level). Civs cannot hold either.
        _sim.ComputeDominion(_world.DomMap, MAP_W, MAP_H,
            (col, row) => _world.Tiles[row * MAP_W + col].ToString(),
            WorldLayer.Surface,
            (col, row) =>
            {
                int i = row * MAP_W + col;
                return _world.WaterMask[i] || _world.Height[i] < 0.30f;
            });
        // Underworld: UnderWaterMask already includes both the mirrored
        // rivers/lakes AND the sea-level mirror, so a single mask check
        // covers everything.
        _sim.ComputeDominion(_world.UnderDomMap, MAP_W, MAP_H,
            (col, row) => _world.UnderTiles[row * MAP_W + col].ToString(),
            WorldLayer.Underworld,
            (col, row) => _world.UnderWaterMask[row * MAP_W + col]);
    }

    /// <summary>Demo: spawn a centered modal panel at runtime when a button is clicked.</summary>
    private void OpenHelpPopup(BdvEngine.Gui.Root root)
    {
        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        const float W = 420, H = 230;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, W, H)
            .WithSpacing(10f)
            .WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        Label(modal, "Bdv Hex Strategy — Help", 0.46f, Color.White, 32);
        // Label(modal, "WASD or arrow keys: pan camera", 0.28f, new Color(220, 225, 240, 255), 18);
        // Label(modal, "Scroll wheel: zoom in/out", 0.28f, new Color(220, 225, 240, 255), 18);
        // Label(modal, "Click a hex: select it (yellow pulse)", 0.28f, new Color(220, 225, 240, 255), 18);
        Label(modal, "Type a number + Enter into the seed field to regenerate.",
            0.26f, new Color(170, 180, 200, 255), 18);

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 30, "Close")
            .WithFont(_font!, 0.30f)
            .OnClick(() => backdrop.RemoveFromParent())
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        // Modals layer guarantees the popup sits above the HUD and Panels
        // layers regardless of sibling order — no BringToFront needed.
        root.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
    }

    /// <summary>Closes the parent backdrop when the backdrop itself receives a click
    /// (i.e., the user clicked outside the modal). Used by the Help popup; the
    /// modal-panel service has its own private copy.</summary>
    private sealed class BackdropDismissBehavior : BdvEngine.Gui.IElementBehavior
    {
        private readonly BdvEngine.Gui.Element _backdrop;
        public BackdropDismissBehavior(BdvEngine.Gui.Element backdrop)
        { _backdrop = backdrop; }
        public void OnPointerClick(BdvEngine.Gui.Element owner, BdvEngine.Gui.PointerEvent e)
            => _backdrop.RemoveFromParent();
    }

    /// <summary>Fires an action when the owning element is clicked. Lets
    /// non-Button elements (e.g. the realm rows) act as buttons.</summary>
    private sealed class ClickBehavior : BdvEngine.Gui.IElementBehavior
    {
        private readonly Action _cb;
        public ClickBehavior(Action cb) { _cb = cb; }
        public void OnPointerClick(BdvEngine.Gui.Element owner, BdvEngine.Gui.PointerEvent e)
            => _cb();
    }

    /// <summary>Fly the camera to a realm's capital (falls back to its first
    /// city), select that hex, and zoom in if we're zoomed far out so the
    /// capital is actually visible. Triggered from the Realms sidebar rows.</summary>
    private void TravelToCivCapital(int slot)
    {
        if (slot < 0 || slot >= _sim.Civs.Count) return;
        var civ = _sim.Civs[slot];
        var cap = civ.Capitals.FirstOrDefault() ?? civ.Cities.FirstOrDefault();
        if (cap == null) return;
        // Show the layer the capital lives on so it's not hidden underground.
        _renderLayer = cap.Layer == WorldLayer.Underworld
            ? RenderLayer.Underworld : RenderLayer.Surface;
        var (cx, cy) = HexLayout.HexCenter(cap.Col, cap.Row);
        // Smooth glide instead of an instant jump (see Update()).
        _camTargetX = cx;
        _camTargetY = cy;
        _camTargetZoom = Camera.Zoom < 0.18f ? 0.30f : Camera.Zoom;
        _camGlide = true;
        _selCol = cap.Col;
        _selRow = cap.Row;
    }

    private void StepPreview(int delta)
    {
        // Step through the spritesheet, skipping placeholder cells.
        int total = HexLayout.SHEET_COLS * HexLayout.SHEET_ROWS;
        for (int i = 0; i < total; i++)
        {
            _previewTile = (_previewTile + delta + total) % total;
            if (Enum.IsDefined(typeof(Tile), (byte)_previewTile)) break;
        }
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        int col = _previewTile % HexLayout.SHEET_COLS;
        int row = _previewTile / HexLayout.SHEET_COLS;
        // _previewImage.WithSubRect(col, row, HexLayout.SHEET_COLS, HexLayout.SHEET_ROWS);
        // _previewLabel.Text = ((Tile)_previewTile).ToString();
    }

    private string CivLabel(int col, int row)
    {
        // Prefer Sim (covers 4+ civs including the evil one); fall back to the
        // layer's CivMap for any tile not yet wrapped in a City. Both lookups
        // need to be layer-correct — clicking on an underworld tile should
        // never report a surface kingdom as the owner.
        var viewLayer = IsUnderworldView ? WorldLayer.Underworld : WorldLayer.Surface;
        var city = _sim.CityAt(col, row);
        if (city != null && city.Layer == viewLayer) return $" — {city.Owner.Name} {city.TierName}";
        byte v = (IsUnderworldView ? _world.UnderCivMap : _world.CivMap)[row * MAP_W + col];
        if (v == 0) return "";
        int packed = v - 1;
        int nation = packed / 4;
        int rank = packed % 4;
        if (nation >= _sim.Civs.Count || rank >= RANK_NAMES.Length) return "";
        return $" — {_sim.Civs[nation].Name} {RANK_NAMES[rank]}";
    }
}
