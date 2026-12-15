using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Owner of every modal-dialog panel — City, Entity, Person, and the multi-thing
/// Tile Selector. Pulled out of HexStrategyGameApp so the orchestrator stays
/// orchestration-only; this service holds its own "active backdrop" state and
/// the shared widget helpers (Label/LiveLabel/BackdropDismissBehavior).
///
/// Re-entrant by design: panels open each other (city → entity → person → back
/// to city) by calling sibling methods on the same service instance, with
/// _activeBackdrop tracking which one is currently up so subsequent opens close
/// the previous one cleanly.
/// </summary>
public sealed class PanelService
{
    private readonly Sim _sim;
    private readonly Font? _font;
    private readonly BdvEngine.Gui.Root _gui;

    /// <summary>Currently-open modal backdrop, or null. Used so opening a new
    /// panel automatically closes the previous one — modals never stack.</summary>
    private BdvEngine.Gui.Panel? _activeBackdrop;

    public PanelService(Sim sim, Font? font, BdvEngine.Gui.Root gui)
    {
        _sim = sim;
        _font = font;
        _gui = gui;
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    /// <summary>Clamp a modal's size to the window so a tall panel (e.g. the
    /// city panel) never draws past the top/bottom of the screen. Modals are
    /// MiddleCenter-anchored, so capping ≤ viewport keeps them fully on-screen;
    /// overflow is clipped inside the modal (long lists have their own
    /// ScrollView).</summary>
    private static float FitW(float w)
    { int vw = Gfx.WindowWidth; return vw > 0 ? MathF.Min(w, vw - 24f) : w; }
    private static float FitH(float h)
    { int vh = Gfx.WindowHeight; return vh > 0 ? MathF.Min(h, vh - 24f) : h; }

    private static BdvEngine.Gui.Label Label(BdvEngine.Gui.Element parent, string text, float scale, Color color, float h)
    {
        var l = parent.Add(new BdvEngine.Gui.Label(0, 0, text));
        l.WithScale(scale).WithColor(color);
        l.Width = 0; l.Height = h;
        return l;
    }

    private sealed class BackdropDismissBehavior : BdvEngine.Gui.IElementBehavior
    {
        private readonly BdvEngine.Gui.Element _backdrop;
        public BackdropDismissBehavior(BdvEngine.Gui.Element backdrop) { _backdrop = backdrop; }
        public void OnPointerClick(BdvEngine.Gui.Element owner, BdvEngine.Gui.PointerEvent e)
            => _backdrop.RemoveFromParent();
    }

    // ── Avatar header ──────────────────────────────────────────────────────
    /// <summary>Standard size for the avatar square at the top of every panel.
    /// Big enough to read at a glance, small enough not to dominate.</summary>
    private const float AVATAR_SIZE = 96f;

    /// <summary>Add the avatar square + a single-line caption to the top of a
    /// modal. Wraps both in a horizontal row so the square is left-aligned
    /// and the caption sits beside it. Caller adds further content (sections,
    /// buttons, labels) below the returned row.</summary>
    private void AddAvatarHeader(BdvEngine.Gui.VerticalLayout modal,
        Action<BdvEngine.Gui.Panel> paintAvatar,
        string caption, Color captionColor)
    {
        var row = new BdvEngine.Gui.HorizontalLayout(0, 0, modal.Width - 40, AVATAR_SIZE)
            .WithSpacing(12f)
            .WithPadding(new BdvEngine.Gui.Padding(0));
        var square = new BdvEngine.Gui.Panel(0, 0, AVATAR_SIZE, AVATAR_SIZE)
            .WithBackground(new Color(8, 12, 22, 255))
            .WithBorder(new Color(140, 160, 200, 255), 1.5f);
        paintAvatar(square);
        row.Add(square);

        // Caption — centered vertically inside the row, scales modestly so
        // even long names fit. Multi-line wrap on so race/role overflow gracefully.
        var label = new BdvEngine.Gui.Label(0, AVATAR_SIZE * 0.5f - 12f, caption)
            .WithScale(0.34f).WithColor(captionColor);
        label.Width = modal.Width - 40 - AVATAR_SIZE - 24;
        label.Height = AVATAR_SIZE;
        label.Wrap();
        row.Add(label);
        modal.Add(row);
    }

    /// <summary>Avatar source = a hex spritesheet cell (terrain, settlement
    /// sprite). Uses the registered "hex_sheet" material — the App registers
    /// this at startup so it's always available.</summary>
    private void PaintSheetAvatar(BdvEngine.Gui.Panel square, int sheetIndex, Color tint)
    {
        var mat = MaterialManager.Get("hex_sheet");
        // Image fills the square with a small inset so the border still shows.
        const float INSET = 4f;
        var img = new BdvEngine.Gui.Image(INSET, INSET,
                AVATAR_SIZE - INSET * 2f, AVATAR_SIZE - INSET * 2f, mat)
            .WithSubRect(sheetIndex % HexLayout.SHEET_COLS,
                         sheetIndex / HexLayout.SHEET_COLS,
                         HexLayout.SHEET_COLS, HexLayout.SHEET_ROWS)
            .WithTint(tint);
        square.Add(img);
    }

    /// <summary>Avatar source = a flat color swatch with a glyph centered on
    /// top. Used for entities and persons that don't have dedicated sprite
    /// art — the swatch reads as "the thing's color identity" (civ color or
    /// race color), the glyph gives a hint of what type it is.</summary>
    private void PaintColorAvatar(BdvEngine.Gui.Panel square, Color swatch, string glyph)
    {
        const float INSET = 4f;
        var fill = new BdvEngine.Gui.Panel(INSET, INSET,
                AVATAR_SIZE - INSET * 2f, AVATAR_SIZE - INSET * 2f)
            .WithBackground(swatch);
        square.Add(fill);
        // Glyph centered in the swatch.
        var g = new BdvEngine.Gui.Label(0, AVATAR_SIZE * 0.5f - 24f, glyph)
            .WithScale(0.95f).WithColor(new Color(245, 248, 255, 255))
            .WithAlign(TextAlign.Center);
        g.Width = AVATAR_SIZE; g.Height = AVATAR_SIZE;
        square.Add(g);
    }

    private static Color CivColor(Civilization civ)
        => new((byte)civ.Color[0], (byte)civ.Color[1], (byte)civ.Color[2], 255);

    /// <summary>Pick a single-character glyph that hints at an entity's kind.</summary>
    private static string EntityGlyph(Entity e) => e.Type switch
    {
        EntityType.Hero         => "★",
        EntityType.Lord         => "♛",
        EntityType.Lady         => "♛",
        EntityType.Army         => "⚔",
        EntityType.Caravan      => "▣",
        EntityType.TradeCaravan => "▣",
        EntityType.VampireHorde => "☠",
        _                       => "?",
    };

    // ── Tile-info panel (empty hex click) ──────────────────────────────────

    /// <summary>Modal info panel for a hex with no city/entity on it. Shows the
    /// biome name + flavor description, coordinates, controlling civ (or
    /// "unowned"), per-tile resource type + remaining amount, and cave / siege
    /// callouts. Reachable from any empty-tile click.</summary>
    /// <summary>Resolves a settlement to the same sheet cell the world
    /// renderer draws (set by the App, since the mapping lives there). Lets
    /// the city panel's avatar match what's on the map. Null → fall back.</summary>
    public Func<City, int>? CitySheetCell;

    /// <summary><paramref name="groundCell"/> is the exact sheet cell the map
    /// renderer drew for this hex (from the App's TileDb resolver). Pass it so
    /// the panel avatar matches the map; -1 falls back to the flat lookup.</summary>
    public void OpenTilePanel(int col, int row, Tile tile, int mapW,
        WorldLayer layer = WorldLayer.Surface, int groundCell = -1)
    {
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        // +AVATAR_SIZE for the new avatar header at top.
        const float W = 460, H = 460;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, FitW(W), FitH(H))
            .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        // Avatar: the exact cell the map drew for this hex (matches what the
        // player clicked); fall back to the flat lookup only if not supplied.
        int avatarCell = groundCell >= 0 ? groundCell : TileSheet.SheetIndex(tile);
        AddAvatarHeader(modal,
            sq => PaintSheetAvatar(sq, avatarCell, Color.White),
            $"{tile}\n({col}, {row})  ·  " +
                (TileInfo.IsImpassable(tile) ? "impassable" : "passable"),
            Color.White);
        Label(modal, TileInfo.Description(tile),
            0.24f, new Color(220, 225, 240, 255), 18);

        // ── Owner / dominion ──
        Label(modal, "— Control —", 0.26f, new Color(180, 190, 210, 255), 16);
        int idx = row * mapW + col;
        // Pick the layer's dominion map. The surface map and underworld map
        // are independent — an unowned cave tile under a surface kingdom
        // shouldn't be labeled with that kingdom's name.
        sbyte[]? domL = layer == WorldLayer.Underworld ? _sim.UnderDomMap : _sim.DomMap;
        if (domL != null && idx >= 0 && idx < domL.Length && domL[idx] >= 0
            && domL[idx] < _sim.Civs.Count)
        {
            var civ = _sim.Civs[domL[idx]];
            string civHex = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
            string evilTag = civ.IsEvil ? "  ·  <color=#ff5566>EVIL</color>" : "";
            Label(modal,
                $"Within the dominion of <color={civHex}>{civ.Name}</color>{evilTag}",
                0.24f, Color.White, 16).Rich();
            Label(modal, $"Race: {civ.Race.Name}  ·  Cities: {civ.Cities.Count}  ·  Darkness {civ.Darkness:F0}",
                0.22f, new Color(200, 210, 230, 255), 14);
        }
        else
        {
            Label(modal, "Unclaimed wilds — no realm projects influence here.",
                0.24f, new Color(200, 210, 230, 255), 16);
        }

        // ── Resource ──
        Label(modal, "— Resource —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (_sim.TileResource != null && _sim.TileResourceAmount != null
            && idx < _sim.TileResource.Length)
        {
            var rt = _sim.TileResource[idx];
            int rem = _sim.TileResourceAmount[idx];
            if (rt == ResourceType.None || rem <= 0)
            {
                Label(modal, rt == ResourceType.None
                        ? "(no harvestable resource on this tile)"
                        : "(this deposit has been depleted)",
                    0.22f, new Color(160, 170, 190, 255), 14);
            }
            else
            {
                var (cr, cg, cb) = ResourceInfo.Color(rt);
                string hex = $"#{cr:x2}{cg:x2}{cb:x2}";
                int initial = ResourceInfo.InitialAmount(rt);
                int harvest = ResourceInfo.HarvestPerTurn(rt);
                Label(modal,
                    $"<color={hex}>{rt}</color>  ·  {rem}/{initial} remaining  ·  yields {harvest}/turn per harvesting city",
                    0.22f, Color.White, 14).Rich();
                if (_sim.HasCave(col, row))
                    Label(modal, "<color=#a8a8c0>Cave overlay — mineral vein, not a biome resource.</color>",
                        0.20f, Color.White, 12).Rich();
            }
        }
        else
        {
            Label(modal, "(resource map not yet seeded)",
                0.22f, new Color(160, 170, 190, 255), 14);
        }

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 30, "Close")
            .WithFont(_font!, 0.30f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }

    // ── Farm panel ─────────────────────────────────────────────────────────

    /// <summary>Info panel for a farm hex: which realm works it and its
    /// current growth stage (the avatar is the live stage sprite — wet →
    /// crop → harvest).</summary>
    public void OpenFarmPanel(City owner, int col, int row, string stageCode, int stageCell)
    {
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        const float W = 420, H = 360;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, FitW(W), FitH(H))
            .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        var civ = owner.Owner;
        string civHex = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
        string stagePretty = stageCode.Replace('_', ' ').ToLowerInvariant();

        AddAvatarHeader(modal,
            sq => PaintSheetAvatar(sq, stageCell, Color.White),
            $"Farm\n({col}, {row})",
            Color.White);
        Label(modal, $"Stage: <color=#cfe0a8>{stagePretty}</color>",
            0.28f, Color.White, 20).Rich();
        Label(modal, $"Worked by <color={civHex}>{civ.Name}</color>",
            0.26f, Color.White, 18).Rich();
        Label(modal, $"Tends from {owner.TierName}: {owner.Name}",
            0.24f, new Color(200, 210, 230, 255), 16);
        Label(modal, "Farms cycle wet → crop → harvest each turn.",
            0.22f, new Color(170, 180, 200, 255), 14);

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 30, "Close")
            .WithFont(_font!, 0.30f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }

    // ── Person panel ───────────────────────────────────────────────────────

    /// <summary>Modal detail view for a single citizen (Person). Reachable from any
    /// citizens-list row. Shows full identity, life status, and home city.</summary>
    public void OpenPersonPanel(Person person, City home)
    {
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        const float W = 420, H = 440;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, FitW(W), FitH(H))
            .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        var civ = home.Owner;
        string raceHex = $"#{person.Race.Color[0]:x2}{person.Race.Color[1]:x2}{person.Race.Color[2]:x2}";
        string civHex  = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
        string statusHex = person.IsAlive ? "#90d8a8" : "#a8a0b0";
        string statusTxt = person.IsAlive ? "Alive" : $"Dead — {person.CauseOfDeath} (turn {person.DeathTurn})";

        // Avatar: race-color swatch with a gender glyph. Closest "portrait"
        // we can do without per-race art.
        var personSwatch = new Color((byte)person.Race.Color[0],
            (byte)person.Race.Color[1], (byte)person.Race.Color[2], 255);
        string personGlyph = person.Gender == Gender.Male ? "♂" : "♀";
        AddAvatarHeader(modal,
            sq => PaintColorAvatar(sq, personSwatch, personGlyph),
            $"{person.FullName}\n{person.Race.Name} · age {person.Age}",
            Color.White);
        Label(modal, $"Occupation: {person.Occupation}",
            0.26f, new Color(210, 220, 235, 255), 18);
        Label(modal, $"Status: <color={statusHex}>{statusTxt}</color>",
            0.26f, Color.White, 18).Rich();

        Label(modal, "— Home —", 0.24f, new Color(180, 190, 210, 255), 16);
        Label(modal, $"<color={raceHex}>{home.Name}</color> ({home.TierName})",
            0.26f, Color.White, 18).Rich();
        Label(modal, $"Realm: <color={civHex}>{civ.Name}</color>",
            0.24f, new Color(200, 210, 230, 255), 16).Rich();

        if (Demographics.IsImmortal(person.Race))
            Label(modal, "<color=#a8c8ff>Immortal — does not die of old age.</color>",
                0.22f, Color.White, 14).Rich();
        else
        {
            int life = Demographics.ExpectedLifespan(person.Race);
            Label(modal, $"Expected lifespan: ~{life} years (shortened by realm Darkness)",
                0.22f, new Color(180, 190, 210, 255), 14);
        }

        modal.Add(new BdvEngine.Gui.Button(0, 0, 140, 28, "Back to City")
            .WithFont(_font!, 0.28f)
            .OnClick(() =>
            {
                backdrop.RemoveFromParent();
                _activeBackdrop = null;
                OpenCityPanel(home);
            })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 28, "Close")
            .WithFont(_font!, 0.28f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }

    // ── Tile selector (multi-thing disambiguator) ──────────────────────────

    public void OpenTileSelector(City? city, List<Entity> entities,
        int col, int row, Tile terrain, int mapW, WorldLayer layer = WorldLayer.Surface,
        int groundCell = -1,
        City? farmOwner = null, string farmStage = "", int farmCell = -1)
    {
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        // Rows = city (if any) + entities + farm (if any) + 1 (terrain) + cancel.
        int rows = (city != null ? 1 : 0) + entities.Count
                 + (farmOwner != null ? 1 : 0) + 1;
        // +AVATAR_SIZE+24 for the header row added by AddAvatarHeader.
        float W = 380, H = 90 + rows * 40 + AVATAR_SIZE + 24;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, FitW(W), FitH(H))
            .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        // Avatar: the terrain tile of the contested hex — the selector's
        // "subject" is the hex itself. Bigger H to make room for the header
        // row is already baked into the size calc above.
        int selAvatar = groundCell >= 0 ? groundCell : TileSheet.SheetIndex(terrain);
        AddAvatarHeader(modal,
            sq => PaintSheetAvatar(sq, selAvatar, Color.White),
            $"Hex ({col}, {row})\n{terrain}",
            Color.White);
        Label(modal, "What do you want to inspect?", 0.32f, Color.White, 24);

        if (city != null)
        {
            var thisCity = city;
            modal.Add(new BdvEngine.Gui.Button(0, 0, 320, 32,
                    $"{thisCity.TierName}: {thisCity.Name}")
                .WithFont(_font!, 0.28f)
                .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null;
                                 OpenCityPanel(thisCity); })
                .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
        }
        foreach (var e in entities)
        {
            var captured = e;
            string label = e.Type == EntityType.Army
                ? $"Army: Capt. {e.FullName} ({e.Strength})"
                : $"{e.TypeLabel}: {e.FullName}";
            modal.Add(new BdvEngine.Gui.Button(0, 0, 320, 32, label)
                .WithFont(_font!, 0.26f)
                .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null;
                                 OpenEntityPanel(captured); })
                .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
        }
        // Farm row — present when a farm works this hex.
        if (farmOwner != null)
        {
            var fo = farmOwner; int fcl = farmCell, fc2 = col, fr2 = row;
            string fst = farmStage;
            modal.Add(new BdvEngine.Gui.Button(0, 0, 320, 32,
                    $"Farm: {fst.Replace('_', ' ').ToLowerInvariant()}")
                .WithFont(_font!, 0.26f)
                .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null;
                                 OpenFarmPanel(fo, fc2, fr2, fst, fcl); })
                .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
        }
        // Terrain row — always present so the player can still inspect the
        // biome even when the tile has entities/cities sharing it.
        var terrainCapture = terrain;
        int colCapture = col, rowCapture = row, mapWCapture = mapW;
        var layerCapture = layer;
        int groundCellCapture = groundCell;
        modal.Add(new BdvEngine.Gui.Button(0, 0, 320, 32,
                $"Terrain: {terrainCapture}")
            .WithFont(_font!, 0.26f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null;
                             OpenTilePanel(colCapture, rowCapture, terrainCapture, mapWCapture, layerCapture, groundCellCapture); })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 28, "Cancel")
            .WithFont(_font!, 0.28f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }

    // ── Entity panel (Hero / Army / Caravan / TradeCaravan / VampireHorde) ─

    public void OpenEntityPanel(Entity ent)
    {
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        const float W = 460, H = 470;
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, FitW(W), FitH(H))
            .WithSpacing(6f).WithPadding(new BdvEngine.Gui.Padding(20));
        modal.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        modal.WithBackground(new Color(22, 28, 42, 255))
             .WithBorder(new Color(140, 160, 200, 255), 2f);

        // Defensive: ent.Owner can be a stale ref to a civ that collapsed and
        // emptied. ent.Race should be set by spawn but we tolerate a missing one
        // too — just default to neutral colors and skip evil tagging.
        var ownerColor = ent.Owner?.Color ?? new[] { 200, 200, 200 };
        var raceColor  = ent.Race?.Color  ?? new[] { 200, 200, 200 };
        string raceHex = $"#{raceColor[0]:x2}{raceColor[1]:x2}{raceColor[2]:x2}";
        string civHex  = $"#{ownerColor[0]:x2}{ownerColor[1]:x2}{ownerColor[2]:x2}";
        string evilTag = (ent.Owner?.IsEvil == true) ? "  ·  <color=#ff5566>EVIL</color>" : "";

        // Avatar: civ-color swatch + entity-kind glyph. Closest we can get to
        // a portrait without dedicated sprite art.
        var swatch = new Color((byte)ownerColor[0], (byte)ownerColor[1], (byte)ownerColor[2], 255);
        AddAvatarHeader(modal,
            sq => PaintColorAvatar(sq, swatch, EntityGlyph(ent)),
            $"{ent.TypeLabel}\n{ent.FullName}",
            Color.White);
        string raceName = ent.Race?.Name ?? "Unknown";
        Label(modal,
            $"<color={raceHex}>{raceName}</color> · {ent.Gender}" +
            (ent.Type == EntityType.Army ? $" · <color=#ffd87a>{ent.Strength} strong</color>" : "") +
            evilTag,
            0.28f, new Color(220, 225, 240, 255), 20).Rich();

        if (ent.Traits.Count > 0)
        {
            string traitList = string.Join(", ", ent.Traits.Select(t => t.ToString()));
            Label(modal, $"Traits: <color=#cfa8ff>{traitList}</color>",
                0.24f, Color.White, 16).Rich();
        }
        if (ent.BattlesWon + ent.CitiesConquered + ent.CitiesFounded + ent.PeopleEnslaved > 0)
        {
            var deeds = new System.Text.StringBuilder("Deeds: ");
            if (ent.BattlesWon > 0)      deeds.Append($"<color=#ffd87a>{ent.BattlesWon} battles</color>  ");
            if (ent.CitiesConquered > 0) deeds.Append($"<color=#ff8866>{ent.CitiesConquered} conquered</color>  ");
            if (ent.CitiesFounded > 0)   deeds.Append($"<color=#90d8a8>{ent.CitiesFounded} founded</color>  ");
            if (ent.PeopleEnslaved > 0)  deeds.Append($"<color=#a8a0b0>{ent.PeopleEnslaved} enslaved</color>");
            Label(modal, deeds.ToString(), 0.22f, Color.White, 14).Rich();
        }
        string ownerName = ent.Owner?.Name ?? "(no realm)";
        Label(modal, $"Realm: <color={civHex}>{ownerName}</color>",
            0.26f, new Color(200, 210, 230, 255), 18).Rich();
        Label(modal, $"Hex ({ent.Col}, {ent.Row})",
            0.22f, new Color(150, 160, 180, 255), 14);

        if (ent.Type == EntityType.TradeCaravan && ent.Route != null)
        {
            var r = ent.Route;
            var other = r.Other(ent.Owner);
            string oCivHex = $"#{other.Color[0]:x2}{other.Color[1]:x2}{other.Color[2]:x2}";
            string flag = r.IsForceful
                ? "<color=#ff5566>FORCEFUL TRIBUTE</color>"
                : "<color=#90d8a8>Voluntary trade</color>";
            Label(modal, $"{flag} ↔ <color={oCivHex}>{other.Name}</color>",
                0.26f, Color.White, 18).Rich();
            Label(modal,
                $"Endpoints: <color=#cfd5e6>{r.From.Name}</color> ↔ <color=#cfd5e6>{r.To.Name}</color>",
                0.22f, Color.White, 14).Rich();
            Label(modal,
                $"Lifetime: +{r.LifetimeGold:F0}g delivered  ·  {r.LifetimeSlaves} enslaved  ·  est. T{r.TurnEstablished}",
                0.22f, new Color(200, 210, 230, 255), 14);
        }

        if (ent.Type == EntityType.Caravan)
        {
            int passengers = ent.Passengers?.Count ?? ent.Strength;
            Label(modal, $"<color=#f5c878>Settlers aboard:</color> {passengers}",
                0.26f, Color.White, 18).Rich();
            if (ent.TargetCol.HasValue && ent.TargetRow.HasValue)
            {
                int dc = ent.TargetCol.Value - ent.Col;
                int dr = ent.TargetRow.Value - ent.Row;
                int eta = System.Math.Max(System.Math.Abs(dc), System.Math.Abs(dr));
                Label(modal,
                    $"Target: ({ent.TargetCol},{ent.TargetRow})   ·   ETA ~{eta} turn(s)",
                    0.24f, new Color(200, 210, 230, 255), 16);
            }
        }

        Label(modal, "— Action queue —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (ent.ActionQueue.Count == 0)
            Label(modal, "(idle)", 0.24f, new Color(140, 150, 170, 255), 14);
        else
            for (int i = 0; i < ent.ActionQueue.Count; i++)
            {
                var act = ent.ActionQueue[i];
                string colorTag = i == 0 ? "#ffd87a" : "#9aa6c0";
                string lead = i == 0 ? "►" : "•";
                Label(modal, $"  <color={colorTag}>{lead}</color> {act.Display}",
                    0.22f, Color.White, 14).Rich();
            }

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 30, "Close")
            .WithFont(_font!, 0.30f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(modal);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }

    // ── City panel ─────────────────────────────────────────────────────────

    public void OpenCityPanel(City city)
    {
        // Dismiss any existing modal — same dual-cleanup the other Open*
        // methods do, but expressed via the tracked field rather than
        // walking root.Children. Layer system keeps the backdrop reachable
        // regardless of where it ended up in the tree.
        if (_activeBackdrop != null) _activeBackdrop.RemoveFromParent();

        var backdrop = (BdvEngine.Gui.Panel)new BdvEngine.Gui.Panel(0, 0, 0, 0)
            .AnchorTo(BdvEngine.Gui.Anchor.StretchAll);
        backdrop.WithBackground(new Color(0, 0, 0, 140));
        backdrop.NoClip();

        bool hasCitizens = city.UseRealCitizens;
        float W = 540, H = (hasCitizens ? 720 : 460) + AVATAR_SIZE;
        // The city panel is the tallest one. Build its content into an
        // UNBOUNDED VerticalLayout and host that in a ScrollView so a short
        // window scrolls the whole panel instead of clipping its top/bottom.
        // The ScrollView is the on-screen box (capped + centered + framed);
        // the VerticalLayout grows to its natural height.
        float boxW = FitW(W), boxH = FitH(H);
        var box = new BdvEngine.Gui.ScrollView(0, 0, boxW, boxH);
        box.AnchorTo(BdvEngine.Gui.Anchor.MiddleCenter);
        box.WithBackground(new Color(22, 28, 42, 255))
           .WithBorder(new Color(140, 160, 200, 255), 2f);
        var modal = new BdvEngine.Gui.VerticalLayout(0, 0, boxW - 14f, 10f)
            .WithSpacing(6f)
            .WithPadding(new BdvEngine.Gui.Padding(20));

        var civ = city.Owner;
        var rR = city.Race ?? civ.Race;
        string raceHex = $"#{rR.Color[0]:x2}{rR.Color[1]:x2}{rR.Color[2]:x2}";
        string civHex  = $"#{civ.Color[0]:x2}{civ.Color[1]:x2}{civ.Color[2]:x2}";
        string evilTag = civ.IsEvil ? "  ·  <color=#ff5566>EVIL</color>" : "";

        // Avatar: the exact settlement entity cell the map renderer draws
        // (via the App's resolver), so the panel matches the map. Untinted
        // (the entity art is already colored). Falls back to the old flat
        // lookup only if the resolver isn't wired.
        int citySheetIdx = CitySheetCell?.Invoke(city) ?? -1;
        Color cityTint = Color.White;
        if (citySheetIdx < 0)
        {
            citySheetIdx = TileSheet.SheetIndex(city.Tier switch
            {
                0 => Tile.BlueVillage,
                1 => Tile.BlueCity,
                2 => Tile.BlueCastle,
                _ => Tile.BlueFortress,
            });
            cityTint = CivColor(civ);
        }
        AddAvatarHeader(modal,
            sq => PaintSheetAvatar(sq, citySheetIdx, cityTint),
            $"{city.Name}\n{rR.Name} {city.TierName}" +
                (city.IsCapital ? " · CAPITAL" : ""),
            Color.White);
        Label(modal, $"Realm: <color={civHex}>{civ.Name}</color>",
            0.26f, new Color(200, 210, 230, 255), 18).Rich();
        Label(modal, $"Population: {city.Population:N0}",
            0.28f, new Color(200, 210, 230, 255), 18);
        Label(modal, $"Hex ({city.Col}, {city.Row})",
            0.24f, new Color(150, 160, 180, 255), 16);

        if (city.SiegeBy != null && city.SiegeTurns > 0)
        {
            string sCivHex = $"#{city.SiegeBy.Color[0]:x2}{city.SiegeBy.Color[1]:x2}{city.SiegeBy.Color[2]:x2}";
            Label(modal,
                $"<color=#ff5566>UNDER SIEGE</color>  by  <color={sCivHex}>{city.SiegeBy.Name}</color>"
                + $"   ({city.SiegeTurns}/{_sim.SiegeTurnsToCapture} turns)",
                0.26f, Color.White, 18).Rich();
        }

        var ruler = _sim.Entities.FirstOrDefault(e => e.AnchorCity == city);
        Label(modal, "— Ruler —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (ruler == null)
            Label(modal, "(no ruler)", 0.24f, new Color(140, 150, 170, 255), 14);
        else
        {
            var capturedRuler = ruler;
            modal.Add(new BdvEngine.Gui.Button(0, 0, W - 40, 28,
                    $"{capturedRuler.TypeLabel} {capturedRuler.FullName}")
                .WithFont(_font!, 0.28f)
                .WithAlign(TextAlign.Left)
                .WithColors(new Color(28, 36, 56, 220), new Color(50, 64, 96, 240),
                            new Color(70, 88, 130, 245))
                .OnClick(() =>
                {
                    backdrop.RemoveFromParent();
                    _activeBackdrop = null;
                    OpenEntityPanel(capturedRuler);
                })
                .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
            for (int i = 0; i < Math.Min(3, ruler.ActionQueue.Count); i++)
            {
                var act = ruler.ActionQueue[i];
                string colorTag = i == 0 ? "#ffd87a" : "#9aa6c0";
                Label(modal, $"  <color={colorTag}>•</color> {act.Display}",
                    0.22f, Color.White, 14).Rich();
            }
        }

        Label(modal, "— Realm —", 0.26f, new Color(180, 190, 210, 255), 16);
        Label(modal,
            $"Gold {civ.Economy.Gold:F0} (+{civ.Economy.GoldPerTurn:F1}/turn)   Darkness <color=#ff8866>{civ.Darkness:F0}</color>/100",
            0.26f, Color.White, 18).Rich();

        var resourceLine = new System.Text.StringBuilder();
        foreach (var kv in civ.Stockpile)
        {
            if (kv.Value <= 0) continue;
            var (cr, cg, cb) = ResourceInfo.Color(kv.Key);
            string hex = $"#{cr:x2}{cg:x2}{cb:x2}";
            resourceLine.Append($"<color={hex}>{kv.Key}</color> {kv.Value:F0}    ");
        }
        if (resourceLine.Length == 0) resourceLine.Append("(no stockpile yet — harvest from tiles in dominion)");
        Label(modal, "Stockpile: " + resourceLine.ToString(),
            0.24f, new Color(220, 225, 240, 255), 16).Rich();

        Label(modal, "— Diplomacy —", 0.26f, new Color(180, 190, 210, 255), 16);
        bool anyOther = false;
        foreach (var other in _sim.Civs)
        {
            if (other == civ) continue;
            anyOther = true;
            var rel = _sim.Diplomacy.Get(civ, other);
            if (rel == null) continue;
            var sc = RelationState.StanceColor(rel.Stance);
            string stanceHex = $"#{sc.R:x2}{sc.G:x2}{sc.B:x2}";
            string oCivHex   = $"#{other.Color[0]:x2}{other.Color[1]:x2}{other.Color[2]:x2}";
            string lockTag   = rel.Locked ? "  <color=#ff5566>LOCKED</color>" : "";
            string warTag = "";
            if (rel.Stance == Stance.War && rel.TurnWarStarted >= 0)
            {
                bool civIsA = civ.Index < other.Index;
                int ourLost   = civIsA ? rel.CasualtiesA : rel.CasualtiesB;
                int theirLost = civIsA ? rel.CasualtiesB : rel.CasualtiesA;
                int ourCities = civIsA ? rel.CitiesLostA : rel.CitiesLostB;
                int theirCities = civIsA ? rel.CitiesLostB : rel.CitiesLostA;
                int dur = _sim.Turn - rel.TurnWarStarted;
                warTag = $"  <color=#ff8866>⚔ {dur}t</color>  losses {ourLost}/{theirLost}"
                       + (ourCities + theirCities > 0 ? $"  cities {ourCities}/{theirCities}" : "");
            }
            else if (rel.RecentlySettled)
            {
                warTag = "  <color=#90d8a8>🕊 ARMISTICE</color>";
            }
            Label(modal,
                $"<color={oCivHex}>{other.Name}</color>  ·  <color={stanceHex}>{rel.Stance}</color>"
                + $"  ({rel.Opinion:+0;-0;0}){lockTag}{warTag}",
                0.22f, Color.White, 14).Rich();
        }
        if (!anyOther)
            Label(modal, "(this realm stands alone in the world)",
                0.22f, new Color(140, 150, 170, 255), 14);

        var civRoutes = _sim.TradeRoutes.Where(r => r.Involves(civ)).ToList();
        if (civRoutes.Count > 0)
        {
            Label(modal, "— Trade routes —", 0.26f, new Color(180, 190, 210, 255), 16);
            foreach (var r in civRoutes)
            {
                var other = r.Other(civ);
                string oCivHex = $"#{other.Color[0]:x2}{other.Color[1]:x2}{other.Color[2]:x2}";
                string flag = r.IsForceful ? "<color=#ff5566>TRIBUTE</color> " : "<color=#90d8a8>Trade</color> ";
                string slaveTag = r.LifetimeSlaves > 0
                    ? $"  ·  <color=#ff8866>{r.LifetimeSlaves} enslaved</color>"
                    : "";
                Label(modal,
                    $"{flag}↔ <color={oCivHex}>{other.Name}</color>"
                    + $"  ·  +{r.LifetimeGold:F0}g lifetime{slaveTag}",
                    0.22f, Color.White, 14).Rich();
            }
        }

        bool showSlavery = civ.IsEvil || (city.Slaves != null && city.Slaves.Count > 0);
        if (showSlavery)
        {
            Label(modal, "— Slavery —", 0.26f, new Color(180, 190, 210, 255), 16);
            int slaveCount = city.Slaves?.Count ?? 0;
            string status = city.UseSlaveLabor
                ? $"<color=#ff8866>Slave labor active</color>  ·  +{(int)((_sim.SlaveHarvestMultiplier - 1f) * 100)}% harvest"
                : "<color=#a8a0b0>Slave labor not in use</color>";
            Label(modal, status, 0.24f, Color.White, 16).Rich();
            Label(modal, $"Captives held here: {slaveCount}",
                0.22f, new Color(200, 210, 230, 255), 14);
        }

        Label(modal, "— Citizens —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (!hasCitizens)
        {
            Label(modal,
                $"<color=#ff8866>An abstract horde of {city.Population:N0} souls — individuals unrecorded.</color>",
                0.24f, Color.White, 14).Rich();
        }
        else
        {
            var alive = city.Inhabitants!;
            var dead  = city.Deceased ?? new List<Person>();
            Label(modal,
                $"<color=#90d8a8>{alive.Count:N0} alive</color>   ·   <color=#a8a0b0>{dead.Count:N0} deceased</color>",
                0.26f, Color.White, 16).Rich();

            var topOcc = alive.GroupBy(p => p.Occupation)
                              .OrderByDescending(g => g.Count())
                              .Take(5)
                              .Select(g => $"{g.Key}: {g.Count()}")
                              .ToList();
            if (topOcc.Count > 0)
                Label(modal, string.Join("   ·   ", topOcc), 0.22f,
                    new Color(190, 200, 220, 255), 14);

            const int MAX_ROWS = 400;
            const float ROW_H = 22f;
            float rowW = W - 40;
            var scroll = new BdvEngine.Gui.ScrollView(0, 0, rowW, 280);
            scroll.WithBackground(new Color(14, 18, 28, 255))
                  .WithBorder(new Color(70, 80, 100, 255), 1f);

            var aliveIdle    = new Color(20, 26, 38, 0);
            var aliveHover   = new Color(50, 70, 110, 220);
            var alivePressed = new Color(70, 90, 140, 240);
            var deadIdle     = new Color(20, 26, 38, 0);
            var deadHover    = new Color(60, 50, 60, 220);
            var deadPressed  = new Color(85, 70, 80, 240);

            int shown = 0; float y = 4f;
            foreach (var p in alive)
            {
                if (shown >= MAX_ROWS) break;
                var captured = p;
                var capturedHome = city;
                string vampTag = captured.IsVampire ? "  🦇 VAMPIRE" : "";
                string text = captured.FullName + "  ·  " + captured.Race.Name
                            + "  ·  age " + captured.Age + "  ·  " + captured.Occupation
                            + vampTag;
                var rowColor = captured.IsVampire
                    ? new Color(255, 130, 160, 255)
                    : new Color(220, 225, 240, 255);
                scroll.Add(new BdvEngine.Gui.Button(0, y, rowW - 16, ROW_H - 2, text)
                    .WithFont(_font!, 0.22f)
                    .WithAlign(TextAlign.Left)
                    .WithTextPadding(6f)
                    .WithTextColor(rowColor)
                    .WithColors(aliveIdle, aliveHover, alivePressed)
                    .OnClick(() =>
                    {
                        backdrop.RemoveFromParent();
                        _activeBackdrop = null;
                        OpenPersonPanel(captured, capturedHome);
                    }));
                y += ROW_H; shown++;
            }
            if (dead.Count > 0 && shown < MAX_ROWS)
            {
                var divider = new BdvEngine.Gui.Label(8, y + 4, "— Deceased —");
                divider.WithFont(_font!).WithScale(0.22f).WithColor(new Color(160, 140, 150, 255));
                scroll.Add(divider);
                y += ROW_H + 6;
                foreach (var p in dead)
                {
                    if (shown >= MAX_ROWS) break;
                    var captured = p;
                    var capturedHome = city;
                    string text = captured.FullName + "  ·  " + captured.Race.Name
                                + "  ·  age " + captured.Age + "  ·  " + captured.Occupation
                                + "  ·  † T" + captured.DeathTurn + " (" + captured.CauseOfDeath + ")";
                    scroll.Add(new BdvEngine.Gui.Button(0, y, rowW - 16, ROW_H - 2, text)
                        .WithFont(_font!, 0.22f)
                        .WithAlign(TextAlign.Left)
                        .WithTextPadding(6f)
                        .WithTextColor(new Color(150, 140, 150, 255))
                        .WithColors(deadIdle, deadHover, deadPressed)
                        .OnClick(() =>
                        {
                            backdrop.RemoveFromParent();
                            _activeBackdrop = null;
                            OpenPersonPanel(captured, capturedHome);
                        }));
                    y += ROW_H; shown++;
                }
            }
            scroll.ContentHeight = y + 4;
            modal.Add(scroll);

            int hidden = (alive.Count + dead.Count) - shown;
            if (hidden > 0)
                Label(modal, $"  (+{hidden:N0} more not shown — list capped at {MAX_ROWS})",
                    0.20f, new Color(140, 150, 170, 255), 12);
        }

        Label(modal, "— Addons —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (city.Addons.Count == 0)
            Label(modal, "(none discovered)", 0.24f, new Color(140, 150, 170, 255), 14);
        else
            foreach (var a in city.Addons)
                Label(modal, $"• {a.Name}", 0.24f, new Color(220, 225, 240, 255), 14);

        if (city.Infestations.Count > 0)
        {
            Label(modal, "— Infestations —", 0.26f, new Color(255, 100, 130, 255), 16);
            foreach (var inf in city.Infestations.ToList())
            {
                var (cr, cg, cb) = InfestationInfo.Color(inf.Type);
                string hex = $"#{cr:x2}{cg:x2}{cb:x2}";
                int filled = inf.Severity / 5;
                string bar = new string('█', filled) + new string('░', 20 - filled);
                Label(modal,
                    $"<color={hex}>{InfestationInfo.DisplayName(inf.Type)}</color>"
                    + $"  [{bar}]  {inf.Severity}/100  ·  since T{inf.TurnAppeared}",
                    0.22f, Color.White, 14).Rich();
                var capturedCity = city;
                var capturedInf  = inf;
                float cost = _sim.CleanseGoldCostPerStep * (inf.Severity / 20f + 1f);
                modal.Add(new BdvEngine.Gui.Button(0, 0, 220, 24,
                        $"Cleanse  (-{cost:F0}g, -25 sev)")
                    .WithFont(_font!, 0.24f)
                    .WithAlign(TextAlign.Left)
                    .OnClick(() =>
                    {
                        if (_sim.CleanseInfestation(capturedCity, capturedInf))
                        {
                            backdrop.RemoveFromParent();
                            _activeBackdrop = null;
                            OpenCityPanel(capturedCity);
                        }
                    })
                    .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));
            }
        }

        Label(modal, "— Active status cards —", 0.26f, new Color(180, 190, 210, 255), 16);
        if (city.Cards.Count == 0)
            Label(modal, "(no active effects — peaceful)", 0.24f, new Color(140, 150, 170, 255), 14);
        else
            foreach (var c in city.Cards)
            {
                string kindHex = c.Kind switch
                {
                    CardKind.Positive => "#90d8a8",
                    CardKind.Negative => "#ff8866",
                    _                 => "#cfd5e6",
                };
                Label(modal,
                    $"<color={kindHex}>{c.Type}</color>  <color=#999>({c.TurnsRemaining}t)</color>  {c.Description}",
                    0.22f, Color.White, 14).Rich();
            }

        modal.Add(new BdvEngine.Gui.Button(0, 0, 200, 30, "Recruit Army (-50 pop)")
            .WithFont(_font!, 0.28f)
            .OnClick(() =>
            {
                if (_sim.RecruitArmy(city, 50) != null)
                {
                    backdrop.RemoveFromParent();
                    _activeBackdrop = null;
                    OpenCityPanel(city);
                }
            })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior())
            .AddBehavior(new BdvEngine.Gui.TooltipBehavior(
                "Conscript 50 population into a wandering army. Cap: half the city's pop.")));

        modal.Add(new BdvEngine.Gui.Button(0, 0, 100, 30, "Close")
            .WithFont(_font!, 0.30f)
            .OnClick(() => { backdrop.RemoveFromParent(); _activeBackdrop = null; })
            .AddBehavior(new BdvEngine.Gui.PulseOnHoverBehavior()));

        // Measure the stacked content height (VerticalLayout: padding + Σ child
        // heights + inter-child spacing) so the ScrollView knows its range.
        float contentH = modal.Padding.Vertical;
        foreach (var ch in modal.Children) contentH += ch.Height;
        if (modal.Children.Count > 1)
            contentH += (modal.Children.Count - 1) * modal.Spacing;
        modal.Height = contentH;
        box.ContentHeight = contentH;
        box.Add(modal);

        backdrop.AddBehavior(new BackdropDismissBehavior(backdrop));
        backdrop.Add(box);
        _gui.Add(backdrop, BdvEngine.Gui.UiLayer.Modals);
        _gui.SuppressNextClick = true;
        _activeBackdrop = backdrop;
    }
}
