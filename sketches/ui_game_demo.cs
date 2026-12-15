#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Game UI toolkit showcase: a dark-fantasy ARPG screen built from styled boxes + game widgets.
//
//   dotnet run sketches/ui_game_demo.cs                                   # interactive
//   dotnet run sketches/ui_game_demo.cs -- --shot shots/ui_game_demo.png --size 1600x900
//
// --state picks what the screenshot shows (input is scripted so every state is reproducible):
//   tooltip   (default) HUD + inventory + item tooltip + toast + damage numbers
//   modal     a confirmation modal over everything
//   drag-ok   mid-drag: ghost over a free spot, green footprint
//   drag-bad  mid-drag: ghost over two items, red footprint
//   drag-swap mid-drag over one item that will swap
//   message   cinematic big message, inventory closed
//   gate      a fixed test card for tools/check_ui.cs pixel checks (+ UIPERF numbers)
// --perf prints UIPERF update/render timings, allocations and draw calls every second.
using BdvEngine;
using BdvEngine.Gui;
using System;
using System.Collections.Generic;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string state = Arg("--state") ?? "tooltip";
bool shot = Arg("--shot") != null;
bool perf = Has("--perf") || state == "gate";
bool scripted = shot || Has("--scripted");

var ui = new Root();
InventoryGrid bag = null!, stash = null!;
ResourceBar hp = null!, mana = null!, boss = null!, cast = null!, xp = null!;
FloatingNumbers numbers = null!;
ToastQueue toasts = null!;
ScreenFade fade = null!;
KillFeed feed = null!;
Box window = null!;
SkillSlot[] skills = null!;
InventoryItem ashbringer = null!;
var enemies = new List<Vector3>();
int frame = 0;
float time = 0;

// perf accounting
double updAcc = 0, renAcc = 0; long allocAcc = 0; int perfFrames = 0, dcAcc = 0, instAcc = 0;
var sw = new System.Diagnostics.Stopwatch();

Sketch.Run(
    title: "BdvEngine — game UI toolkit",
    width: 1600, height: 900,
    setup: w =>
    {
        if (state == "gate") w.Environment.Sky = new Vector3(0.1f, 0.1f, 0.1f);   // flat, known background
        else BuildScene(w);
        // lay out against a 1600×900 reference and scale to whatever the window really is
        ui.ScaleMode = CanvasScaleMode.ScaleWithScreenSize;
        ui.ReferenceWidth = 1600; ui.ReferenceHeight = 900;
        if (scripted) ui.Tooltips.Delay = 0.02f;   // shots are ~30 frames: show the tooltip at once
        Fonts.Load("display", "Luminari");
        Fonts.Load("body", "Avenir Next");
        Fonts.Load("body", "Avenir Next", 600);
        Fonts.Load("body", "Avenir Next", 700);
        Fonts.Load("body", "Avenir Next", 800);
        UiTheme.DisplayFont = "display";
        UiTheme.BodyFont = "body";
        ui.Styles.AddCss(UiTheme.DarkFantasyCss);
        ui.Styles.AddCss(@"
            Box { font-family: body; }
            .stat-name { font-size: 12px; color: #9a8a70; letter-spacing: 1px; text-transform: uppercase; }
            .stat-val  { font-size: 13px; color: #f0e2c0; font-weight: 700; text-align: right; }
        ");
        if (state == "gate") { BuildGateCard(); return; }
        BuildHud(w);
        BuildInventory();
        SetupState(w);
    },
    update: (w, dt) =>
    {
        frame++;
        time += (float)dt;
        if (state != "gate") Simulate(w, (float)dt);
        if (!scripted && state != "gate") Hotkeys(w);
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        if (scripted) ui.Update(Script(), (float)dt, Vw(), Vh(), w.Camera);
        else ui.Update(w, dt);
        sw.Stop();
        updAcc += sw.Elapsed.TotalMilliseconds;
        allocAcc += GC.GetAllocatedBytesForCurrentThread() - a0;
    },
    hud: w =>
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        UiDraw.ResetStats();
        sw.Restart();
        ui.Render(w);
        sw.Stop();
        renAcc += sw.Elapsed.TotalMilliseconds;
        allocAcc += GC.GetAllocatedBytesForCurrentThread() - a0;
        dcAcc += UiDraw.DrawCalls; instAcc += UiDraw.Instances;
        perfFrames++;
        // the first frames include font baking / texture uploads: measure steady state only
        if (frame == 12) { updAcc = renAcc = 0; allocAcc = 0; perfFrames = 0; dcAcc = instAcc = 0; }
        if (state.StartsWith("drag") && frame == FramesArg() - 1 && bag.TryGetPreview(out var pcx, out var pcy, out var pact))
        {
            int x0 = Math.Max(0, pcx), y0 = Math.Max(0, pcy);
            int x1 = Math.Min(bag.Columns, pcx + ashbringer.W), y1 = Math.Min(bag.Rows, pcy + ashbringer.H);
            var pr = bag.CellRect(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
            float k = ui.CurrentScale * Gfx.FramebufferWidth / (float)Math.Max(1, Gfx.WindowWidth);
            Console.WriteLine($"UIDRAG action={pact} cell={pcx},{pcy} rect={pr.X * k:F0},{pr.Y * k:F0},{pr.W * k:F0},{pr.H * k:F0} " +
                              $"dragging={ui.Drag.IsDragging}");
        }
        if (state == "gate" && frame == FramesArg() - 1)
            Console.WriteLine($"UIGATE px_per_unit={ui.CurrentScale * Gfx.FramebufferWidth / (float)Math.Max(1, Gfx.WindowWidth):F4} " +
                              $"cooldown_left={(ui.Layer(UiLayer.HUD).Children[^1] as SkillSlot)?.Cooldown:F2}");
        if (perf && perfFrames > 0 && (frame % 60 == 0 || (shot && frame == FramesArg() - 1)))
        {
            Console.WriteLine($"UIPERF frames={perfFrames} update_ms={updAcc / perfFrames:F3} render_ms={renAcc / perfFrames:F3} " +
                              $"alloc_bytes_per_frame={allocAcc / perfFrames} drawcalls={dcAcc / perfFrames} instances={instAcc / perfFrames} " +
                              $"elements={CountElements(ui)}");
            updAcc = renAcc = 0; allocAcc = 0; perfFrames = 0; dcAcc = instAcc = 0;
        }
    });

// ═════════════════════════════════════════════════════════════════════════════
// 3D scene: a torch-lit crypt courtyard with a few skeletons and a boss
// ═════════════════════════════════════════════════════════════════════════════
void BuildScene(World w)
{
    w.Camera.Perspective(46, 0.3f, 200f);
    w.Camera.Position = new Vector3(7.4f, 9.5f, 13.5f);
    w.Camera.Target = new Vector3(5.6f, 0.8f, -1.2f);
    w.Environment.Sky = new Vector3(0.035f, 0.03f, 0.028f);
    w.Environment.Ambient = new Vector3(0.16f, 0.14f, 0.15f);
    w.Add(new DirectionalLight(new Vector3(-0.35f, -1f, -0.5f), new Vector3(0.35f, 0.33f, 0.42f)));
    var fog = w.Environment.Fog; fog.Enabled = true; fog.Density = 0.022f; fog.Color = new Vector3(0.05f, 0.045f, 0.04f);

    w.Add(Primitives.Plane(70)).Material(Materials.Standard(new Color(58, 52, 48)));
    // flagstone pattern
    for (int i = -6; i <= 6; i++)
        for (int j = -6; j <= 6; j++)
            if (((i * 7 + j * 13) & 3) == 0)
                w.Add(Primitives.Cube()).At(i * 2.2f, 0.01f, j * 2.2f).Scale(2.05f, 0.04f, 2.05f).Material(Materials.Standard(new Color(70, 64, 58)));
    var stone = Materials.Standard(new Color(96, 88, 80));
    foreach (var (x, z) in new[] { (-6f, -4f), (12f, -4f), (-6f, 6f), (12f, 6f), (3f, -9f) })
    {
        w.Add(Primitives.Cube()).At(x, 3f, z).Scale(1.3f, 6f, 1.3f).Material(stone);
        w.Add(Primitives.Cube()).At(x, 6.2f, z).Scale(1.8f, 0.5f, 1.8f).Material(stone);
    }
    // braziers
    foreach (var (x, z) in new[] { (-3f, -2f), (9f, -2f), (3f, 5f) })
    {
        w.Add(Primitives.Cube()).At(x, 0.5f, z).Scale(0.7f, 1f, 0.7f).Material(Materials.Standard(new Color(40, 34, 30)));
        w.Add(Primitives.Sphere()).At(x, 1.25f, z).Scale(0.55f).Material(Materials.Unlit(new Color(255, 150, 50)));
        w.AddPointLight(new Vector3(x, 2f, z), new Color(255, 140, 60), 5, 10);
    }
    // player
    w.Add(Primitives.Sphere()).At(0.5f, 0.9f, 3f).Scale(0.8f, 1.6f, 0.8f).Material(Materials.Standard(new Color(70, 90, 140)));
    w.Add(Primitives.Sphere()).At(0.5f, 2.05f, 3f).Scale(0.5f).Material(Materials.Standard(new Color(200, 170, 140)));
    // skeletons
    var bone = Materials.Standard(new Color(214, 204, 180));
    foreach (var p in new[] { new Vector3(-1.5f, 0, -1f), new Vector3(2.5f, 0, -2.5f) })
    {
        w.Add(Primitives.Cube()).At(p.X, 0.85f, p.Z).Scale(0.5f, 1.4f, 0.35f).Material(bone);
        w.Add(Primitives.Sphere()).At(p.X, 1.85f, p.Z).Scale(0.42f).Material(bone);
        enemies.Add(p + new Vector3(0, 2.4f, 0));
    }
    // boss
    var bossPos = new Vector3(5.2f, 0, -5.5f);
    w.Add(Primitives.Sphere()).At(bossPos.X, 1.7f, bossPos.Z).Scale(1.9f, 2.6f, 1.6f).Material(Materials.Standard(new Color(90, 30, 26)));
    w.Add(Primitives.Sphere()).At(bossPos.X, 3.6f, bossPos.Z + 0.2f).Scale(1.1f).Material(Materials.Standard(new Color(200, 190, 170)));
    w.Add(Primitives.Sphere()).At(bossPos.X - 0.3f, 3.7f, bossPos.Z + 0.75f).Scale(0.18f).Material(Materials.Unlit(new Color(255, 80, 30)));
    w.Add(Primitives.Sphere()).At(bossPos.X + 0.3f, 3.7f, bossPos.Z + 0.75f).Scale(0.18f).Material(Materials.Unlit(new Color(255, 80, 30)));
    w.AddPointLight(bossPos + new Vector3(0, 4.5f, 2f), new Color(255, 70, 40), 6, 8);
    enemies.Add(bossPos + new Vector3(0, 4.8f, 0));
}

// ═════════════════════════════════════════════════════════════════════════════
// HUD
// ═════════════════════════════════════════════════════════════════════════════
void BuildHud(World w)
{
    bool invOpen = state != "message";
    float topShift = invOpen ? -292 : 0;   // keep the top HUD centred over the visible game area

    // compass + boss bar
    var compass = ui.Add(new CompassStrip(440, 40)).At(Anchor.TopCenter, topShift, 10);
    compass.AddMarker("Crypt Gate", new Vector3(-30, 0, -40), UiTheme.GoldBright);
    compass.AddMarker("Merchant", new Vector3(40, 0, 20), new Color(120, 200, 255));
    compass.AddMarker("Vorthak", new Vector3(5.2f, 0, -5.5f), UiTheme.Bad);

    var bossBox = ui.Add(new Box().Column(4).Align(FlexAlign.Center).At(Anchor.TopCenter, topShift, 64).NoPointer());
    var bossName = bossBox.Add(new Box().Row(10).Align(FlexAlign.Center));
    bossName.Add(new Box().Size(6, 6).Css("background: #c9403a; rotate: 45deg"));
    bossName.Add(new Box("Vorthak, the Bone Warden").Font("display", 19).TextColor(new Color(236, 214, 170))
        .LetterSpacing(1).TextShadow(0, 2, 4, new Color(0, 0, 0, 230)).TextGlow(new Color(255, 80, 40, 70), 10));
    bossName.Add(new Box().Size(6, 6).Css("background: #c9403a; rotate: 45deg"));
    boss = bossBox.Add(new ResourceBar(500, 18) { Max = 12000, Segments = 4, TextMode = BarText.Percent, TextSize = 12 });
    boss.Fill = Paint.Linear(180, new Color(196, 40, 30), new Color(120, 16, 14), new Color(70, 8, 8), 0.5f);
    boss.Css("border-color: #7a3020; box-shadow: 0 0 18px rgba(200,40,20,.25), 0 2px 6px rgba(0,0,0,.8)");
    boss.Set(12000, instant: true);

    // kill feed (top-left)
    feed = ui.Add(new KillFeed()).At(Anchor.TopLeft, 20, 18);
    feed.Style.AlignItems = FlexAlign.Start;

    // toasts: under the kill feed while the inventory covers the right side
    toasts = invOpen ? ui.Add(new ToastQueue()).At(Anchor.TopLeft, 20, 150) : ui.Add(new ToastQueue()).At(Anchor.TopRight, -20, 128);
    if (invOpen) { toasts.Style.AlignItems = FlexAlign.Start; toasts.SlideFromX = -50; }

    // bottom-left: unit frame with bars + status effects
    var frameBox = ui.Add(new Box().Column(6).At(Anchor.BottomLeft, 22, -26).Css(
        "padding: 12px 14px; border-radius: 6px; background: linear-gradient(180deg, rgba(26,20,15,.92), rgba(10,8,6,.94));" +
        "border: 1px solid #4e3d26; box-shadow: 0 10px 30px rgba(0,0,0,.6), inset 0 0 16px rgba(201,161,74,.08)"));
    var nameRow = frameBox.Add(new Box().Row(8).Align(FlexAlign.End));
    nameRow.Add(new Box("Aldric").Font("display", 20).TextColor(UiTheme.GoldBright).TextShadow(0, 2, 3, new Color(0, 0, 0, 220)));
    nameRow.Add(new Box("Level 34 Paladin").FontSize(12).TextColor(UiTheme.TextMuted).Uppercase().LetterSpacing(1).Margin(0, 0, 3, 0));
    hp = frameBox.Add(new ResourceBar(250, 24) { Max = 1840, Label = "HP" });
    hp.Set(1840, instant: true);
    mana = frameBox.Add(new ResourceBar(250, 15) { Max = 620, TextSize = 11 });
    mana.Fill = Paint.Linear(180, new Color(90, 150, 255), new Color(30, 70, 200), new Color(14, 30, 110), 0.5f);
    mana.GhostColor = new Color(170, 210, 255, 200);
    mana.Set(620, instant: true);
    var statuses = frameBox.Add(new Box().Row(5).Margin(4, 0, 0, 0));
    foreach (var (k, dur, debuff, tip) in new[] {
        (IconKind.Regen, 18f, false, "<c=#7aff9a>Rejuvenation</c>\nRestores 24 health per second."),
        (IconKind.Haste, 7f, false, "<c=#ffe06a>Haste</c>\n+30% movement speed."),
        (IconKind.Poison, 9f, true, "<c=#9aff6a>Deathcap Venom</c>\nTaking 41 poison damage per second."),
        (IconKind.Bleed, 4f, true, "<c=#ff6a5a>Bleeding</c>\nTaking 18 physical damage per second.") })
    {
        var s = statuses.Add(new SkillSlot(PlaceholderIcons.Get(k), null, 30) { Small = true, Debuff = debuff }).Tooltip(tip);
        s.Trigger(dur);
        s.Cooldown = dur * 0.62f;
    }

    // bottom-centre: skill bar + XP + cast bar
    var barArea = ui.Add(new Box().Column(8).Align(FlexAlign.Center).At(Anchor.BottomCenter, invOpen ? -232 : 0, -22).NoPointer());
    cast = barArea.Add(ResourceBar.Cast("Frost Nova", 1.6f, 300, 18));
    var bar = barArea.Add(new Box().Row(6).Css(
        "padding: 8px; border-radius: 6px; background: linear-gradient(180deg, rgba(30,23,17,.94), rgba(10,8,6,.96));" +
        "border: 1px solid #5a4630; box-shadow: 0 10px 30px rgba(0,0,0,.6), inset 0 1px 0 rgba(255,220,150,.08)"));
    var kinds = new[] { IconKind.Fireball, IconKind.Frost, IconKind.Lightning, IconKind.Heal, IconKind.Dash, IconKind.Bash };
    var names = new[] { "Fireball", "Frost Nova", "Chain Lightning", "Mend", "Shadow Step", "Shield Bash" };
    skills = new SkillSlot[kinds.Length];
    for (int i = 0; i < kinds.Length; i++)
    {
        int idx = i;
        var s = bar.Add(new SkillSlot(PlaceholderIcons.Get(kinds[i]), (i + 1).ToString(), 54));
        s.Tooltip($"<c=#f2d58e>{names[i]}</c>\n<c=#9a8a70>Cooldown {4 + i * 2}s · {20 + i * 15} mana</c>");
        s.OnClick(() => { if (skills[idx].Ready) skills[idx].Trigger(4 + idx * 2); });
        skills[i] = s;
    }
    skills[0].Trigger(6); skills[0].Cooldown = 2.4f;
    skills[2].Trigger(10); skills[2].Cooldown = 7.8f;
    skills[3].Unusable = true;
    skills[4].Charges = 2;
    skills[5].Highlight = true;
    xp = barArea.Add(new ResourceBar(366, 6) { Max = 1, TextMode = BarText.None, ShowGhost = false });
    xp.Css("padding: 1px; border-radius: 3px");
    xp.Fill = Paint.Linear(90, new Color(140, 90, 220), new Color(220, 170, 255));
    xp.Set(0.64f, instant: true);

    numbers = ui.Add(new FloatingNumbers());
    fade = ui.Add(new ScreenFade(), UiLayer.Tooltips);
}

// ═════════════════════════════════════════════════════════════════════════════
// Inventory window: header, tabs, paper doll + stats, grid, footer
// ═════════════════════════════════════════════════════════════════════════════
void BuildInventory()
{
    window = ui.Add(new Box().Class("panel").At(Anchor.TopRight, -20, 92).W(544), UiLayer.Panels);
    window.Style.Gap = 8;
    window.Style.Padding = new Insets(12, 16, 14, 16);
    if (state == "message") window.Visible = false;

    var header = window.Add(new Box().Row().Align(FlexAlign.Center).Justify(FlexJustify.SpaceBetween));
    header.Add(new Box("Inventory").Class("title").Font("display", 24));
    header.Add(new Box("×").Size(28, 28).Center().FontSize(20).TextColor(UiTheme.TextMuted)
        .Css("border-radius: 14px; border: 1px solid #4a3c2a; transition: .1s")
        .Hover("color: #ffffff; border-color: #c9a14a; background: rgba(214,178,106,.12)")
        .Tooltip("Close <c=#9a8a70>(I)</c>").OnClick(() => window.Visible = false));

    var tabs = window.Add(new TabView());
    tabs.Style.Gap = 10;
    var invPage = tabs.AddPage("Equipment", new Box().Column(10));
    var stashPage = tabs.AddPage("Stash", new Box().Column(10));
    tabs.AddPage("Merchant", new Box("The merchant has packed up for the night.").FontSize(14).TextColor(UiTheme.TextMuted).Pad(20));

    // paper doll + stats
    var doll = invPage.Add(new Box().H(232));
    var stats = doll.Add(new Box().Column(4).At(0, 2).W(150));
    stats.Add(new Box("Attributes").Class("subtitle").Margin(0, 0, 4, 0));
    foreach (var (n, v) in new[] { ("Strength", "142"), ("Dexterity", "88"), ("Vitality", "210"), ("Willpower", "64"),
                                   ("Armor", "1,204"), ("Damage", "312–488"), ("Crit", "18.5%"), ("Block", "24%") })
    {
        var row = stats.Add(new Box().Row().Justify(FlexJustify.SpaceBetween).Pad(2, 0));
        row.Add(new Box(n).Class("stat-name"));
        row.Add(new Box(v).Class("stat-val"));
    }
    EquipmentSlot Slot(string kind, string label, float x, float y, float w2, float h2, IconKind? ghost = null)
    {
        var s = doll.Add(new EquipmentSlot(kind, w2, h2) { Placeholder = label }.At(x, y));
        if (ghost.HasValue) s.PlaceholderIcon = PlaceholderIcons.Get(ghost.Value);
        s.ItemTooltip = ItemTooltip;
        return s;
    }
    var helm = Slot("helm", "Helm", 293, 0, 72, 72, IconKind.Helm);
    Slot("amulet", "Neck", 373, 14, 44, 44, IconKind.Amulet);
    var weapon = Slot("weapon", "Weapon", 205, 30, 72, 144, IconKind.Sword);
    var chest = Slot("chest", "Chest", 293, 80, 72, 100, IconKind.Chest);
    Slot("offhand", "Off-hand", 381, 74, 72, 100, IconKind.Shield);
    Slot("gloves", "Hands", 205, 182, 54, 54, IconKind.Gloves);
    Slot("ring", "Ring", 289, 190, 40, 40, IconKind.Ring);
    Slot("ring", "Ring", 331, 190, 40, 40, IconKind.Ring);
    var bootsSlot = Slot("boots", "Feet", 399, 182, 54, 54, IconKind.Boots);
    helm.TryEquip(Item("Crown of the Fallen", IconKind.Helm, ItemRarity.Epic, "helm"));
    chest.TryEquip(Item("Warden's Cuirass", IconKind.Chest, ItemRarity.Rare, "chest"));
    weapon.TryEquip(Item("Gorefang", IconKind.Axe, ItemRarity.Rare, "weapon"));
    bootsSlot.TryEquip(Item("Treads of Ash", IconKind.Boots, ItemRarity.Uncommon, "boots"));

    invPage.Add(new Box().Class("divider"));
    bag = invPage.Add(new InventoryGrid(10, 6, 48, 2));
    bag.ItemTooltip = ItemTooltip;
    bag.ItemRightClicked = (it, e) => { bag.Remove(it); if (!stash.TryAdd(it)) bag.TryAdd(it); };

    ashbringer = Item("Ashbringer", IconKind.Sword, ItemRarity.Legendary, "weapon");
    bag.TryPlace(ashbringer, 0, 0);
    bag.TryPlace(Item("Ironwood Staff", IconKind.Staff, ItemRarity.Epic, "weapon"), 1, 0);
    bag.TryPlace(Item("Bulwark of Embers", IconKind.Shield, ItemRarity.Uncommon, "offhand"), 2, 0);
    bag.TryPlace(Item("Gauntlets of Grit", IconKind.Gloves, ItemRarity.Common, "gloves"), 4, 0);
    bag.TryPlace(Stack("Healing Draught", IconKind.PotionRed, 7, 20), 6, 0);
    bag.TryPlace(Stack("Mana Tonic", IconKind.PotionBlue, 4, 20), 7, 0);
    bag.TryPlace(Stack("Antidote", IconKind.PotionGreen, 2, 20), 8, 0);
    bag.TryPlace(Item("Band of Embers", IconKind.Ring, ItemRarity.Rare, "ring"), 9, 0);
    bag.TryPlace(Item("Heart of the Grove", IconKind.Amulet, ItemRarity.Epic, "amulet"), 6, 1);
    bag.TryPlace(Stack("Sapphire", IconKind.Gem, 3, 10, ItemRarity.Rare), 7, 1);
    bag.TryPlace(Stack("Scroll of Recall", IconKind.Scroll, 2, 10), 8, 1);
    bag.TryPlace(Item("Crypt Key", IconKind.Key, ItemRarity.Unique, "key"), 9, 1);
    bag.TryPlace(Item("Plate of the Vigil", IconKind.Chest, ItemRarity.Common, "chest"), 2, 2);
    bag.TryPlace(Stack("Bone Fragment", IconKind.Skull, 12, 50), 4, 2);
    bag.TryPlace(Stack("Stale Bread", IconKind.Bread, 3, 10), 5, 2);
    bag.TryPlace(Item("Gorehide Boots", IconKind.Boots, ItemRarity.Rare, "boots"), 6, 3);

    // footer
    var footer = invPage.Add(new Box().Row(10).Align(FlexAlign.Center));
    footer.Add(new ItemIcon(PlaceholderIcons.Get(IconKind.Coins)) { ShowRarityFrame = false }.Size(26, 26));
    footer.Add(new Box("12,480").Font("body", 16, 700).TextColor(UiTheme.GoldBright).TextShadow(0, 1, 2, new Color(0, 0, 0, 200)));
    footer.Add(new Box().Grow());
    footer.Add(new UiButton("Sort").Size(84, 32).Tooltip("Sort by type and rarity"));
    footer.Add(new UiButton("Salvage", primary: true).Size(110, 32).Tooltip("Destroy junk for materials")
        .OnClick(() => OpenSalvage()));

    stash = stashPage.Add(new InventoryGrid(10, 8, 48, 2));
    stash.ItemTooltip = ItemTooltip;
    stash.ItemRightClicked = (it, e) => { stash.Remove(it); if (!bag.TryAdd(it)) stash.TryAdd(it); };
    stash.TryAdd(Stack("Iron Ore", IconKind.Gem, 40, 50));
}

InventoryItem Item(string name, IconKind k, ItemRarity r, string kind)
{
    var (fw, fh) = PlaceholderIcons.Footprint(k);
    return new InventoryItem(name, PlaceholderIcons.Get(k)) { W = fw, H = fh, Rarity = r, Kind = kind };
}

InventoryItem Stack(string name, IconKind k, int count, int max, ItemRarity r = ItemRarity.Common)
    => new(name, PlaceholderIcons.Get(k)) { Count = count, MaxStack = max, Rarity = r, Kind = "consumable" };

// Rich item tooltip: name, type line, stats, affixes, flavour, price, hint
Element ItemTooltip(InventoryItem it)
{
    var rc = it.Rarity == ItemRarity.Common ? UiTheme.Text : it.RarityColor;
    var tip = new TooltipPanel().Column(6).W(330);
    tip.Style.Padding = new Insets(12, 14, 12, 14);
    tip.Style.BorderColor = UiColor.Lerp(new Color(107, 84, 50), rc, 0.45f);
    tip.Style.Shadows = new[] { new Shadow(0, 10, 30, new Color(0, 0, 0, 190)), Shadow.Inner(UiColor.WithAlpha(rc, 34), 22) };
    var head = tip.Add(new Box().Row(12).Align(FlexAlign.Center));
    head.Add(new ItemIcon(it) { ShowCount = false }.Size(52, 52));
    var hcol = head.Add(new Box().Column(2).Grow());
    hcol.Add(new Box(it.Name).Font("display", 21).TextColor(rc).TextShadow(0, 2, 3, new Color(0, 0, 0, 220))
        .TextGlow(UiColor.WithAlpha(rc, it.Rarity >= ItemRarity.Epic ? (byte)90 : (byte)0), 12));
    string type = it.Kind switch
    {
        "weapon" => it.W == 1 ? "Two-Handed Sword" : "Battle Axe", "helm" => "Helm", "chest" => "Chest Armor", "boots" => "Boots",
        "gloves" => "Gloves", "ring" => "Ring", "amulet" => "Amulet", "offhand" => "Shield", "key" => "Quest Item", _ => "Consumable",
    };
    hcol.Add(new Box($"{it.Rarity} {type}").FontSize(12).Uppercase().LetterSpacing(1.2f).TextColor(UiColor.Lerp(UiTheme.TextMuted, rc, 0.35f)));
    tip.Add(new Box().Class("divider"));
    if (it.Kind == "weapon")
    {
        tip.Add(new Box("<c=#ffffff>412–586</c> Fire Damage").Rich().FontSize(18).Font("body", 18, 700).TextColor(UiTheme.TextMuted));
        tip.Add(new Box("1.15 Attacks per Second").FontSize(13).TextColor(UiTheme.TextMuted));
        var aff = tip.Add(new Box().Column(3).Margin(4, 0, 2, 0));
        foreach (var line in new[] { "+148 Strength", "+12% Critical Hit Chance", "Attacks ignite enemies for 240% weapon damage", "+2 to <c=#f2d58e>Consecration</c>" })
            aff.Add(new Box("<c=#7aa8ff>◆</c>  " + line).Rich().FontSize(14).TextColor(new Color(150, 186, 255)));
        tip.Add(new Box("“Forged in the last ember of the Sunken Forge, it still remembers the heat.”")
            .FontSize(13).TextColor(new Color(214, 166, 92)).Css("line-height: 1.35").Margin(4, 0, 0, 0));
    }
    else if (it.Stackable)
    {
        tip.Add(new Box(it.Name.Contains("Heal") ? "Restores <c=#ff7a6a>620 health</c> over 3 seconds." : "Use: restores a portion of your power.").Rich().FontSize(14));
        tip.Add(new Box($"Stack: {it.Count} / {it.MaxStack}").FontSize(12).TextColor(UiTheme.TextMuted));
    }
    else
    {
        tip.Add(new Box("<c=#ffffff>+386</c> Armor").Rich().Font("body", 16, 700).TextColor(UiTheme.TextMuted));
        tip.Add(new Box("<c=#7aa8ff>◆</c>  +64 Vitality\n<c=#7aa8ff>◆</c>  +9% Damage Reduction").Rich().FontSize(14).TextColor(new Color(150, 186, 255)).Css("line-height: 1.5"));
    }
    var foot = tip.Add(new Box().Row(6).Align(FlexAlign.Center).Margin(6, 0, 0, 0));
    foot.Add(new Box("Sell value").FontSize(12).TextColor(UiTheme.TextDim));
    foot.Add(new Box().Grow());
    foot.Add(new Box().Size(16, 16).Image(PlaceholderIcons.Get(IconKind.Coins)));
    foot.Add(new Box(it.Rarity >= ItemRarity.Legendary ? "2,450" : "86").Font("body", 13, 700).TextColor(UiTheme.GoldBright));
    tip.Add(new Box("Right-click to stash  ·  Shift-drag to split").FontSize(11).TextColor(UiTheme.TextDim).Margin(2, 0, 0, 0));
    return tip;
}

void OpenSalvage()
    => Modal.Show(ui, "Salvage Ashbringer?",
        "This <c=#ff8c1e>legendary</c> item will be destroyed.\nYou will receive <c=#f2d58e>3 Forgotten Souls</c>.",
        new ModalButton("Salvage", () => toasts.Show("Salvaged", "Received 3 Forgotten Souls", ToastKind.Success), primary: true),
        new ModalButton("Keep"));

// ═════════════════════════════════════════════════════════════════════════════
// state setup + simulation
// ═════════════════════════════════════════════════════════════════════════════
void SetupState(World w)
{
    toasts.Show("Legendary Item Found", "<c=#ff8c1e>Ashbringer</c> dropped from Vorthak", ToastKind.Loot, PlaceholderIcons.Get(IconKind.Sword));
    toasts.Show("Quest Updated", "Silence the Bone Warden  <c=#9a8a70>(1/3)</c>", ToastKind.Info);
    feed.Add("Aldric", "Bone Archer", PlaceholderIcons.Get(IconKind.Axe));
    feed.Add("Seraphine", "Crypt Ghoul", PlaceholderIcons.Get(IconKind.Lightning), new Color(220, 150, 255));
    feed.Add("Vorthak", "Brother Cael", null, new Color(240, 110, 90), new Color(130, 190, 255), headshot: true);
    hp.Set(1840 * 0.58f); hp.Set(1840 * 0.58f);
    mana.Set(620 * 0.71f);
    boss.Set(12000 * 0.47f);
    if (state == "modal") OpenSalvage();
    if (state == "message")
    {
        var m = BigMessage.Show(ui, "The Crypt Falls Silent", "Area Cleared", UiTheme.GoldBright);
    }
}

void Simulate(World w, float dt)
{
    // a little life: damage numbers, bar hits, cast bar progress
    if (frame == 2 || frame % 50 == 0)
    {
        numbers.Damage(enemies[2] + new Vector3(-0.6f, -0.9f, 0), 1287, crit: true);
        numbers.Damage(enemies[0], 214);
        numbers.Damage(enemies[1] + new Vector3(0.3f, 0, 0), 187);
        numbers.Spawn(enemies[1] + new Vector3(-0.5f, 0.6f, 0), "Frozen", new Color(140, 210, 255), 15);
    }
    if (frame == 12) { hp.Set(hp.Value - 260); boss.Set(boss.Value - 900); }
    cast.Set(Math.Min(cast.Max, (time * 0.6f) % cast.Max), instant: true);
    if (frame == 3 && state == "message")
        foreach (var c in ui.Layer(UiLayer.Modals).Children) if (c is BigMessage bm) bm.Settle();
}

// Interactive: I inventory, M message, F fade, T toast, H hit, K kill feed, C cast skills
void Hotkeys(World w)
{
    if (InputManager.WasKeyPressed(Key.I)) { window.Visible = !window.Visible; if (window.Visible) Tweens.PopIn(window, 0.96f, 0.2f); }
    if (InputManager.WasKeyPressed(Key.M)) BigMessage.Show(ui, "The Crypt Falls Silent", "Area Cleared");
    if (InputManager.WasKeyPressed(Key.F)) fade.Through(0.5f, () => toasts.Show("A new day", "The crypt resets", ToastKind.Info));
    if (InputManager.WasKeyPressed(Key.T)) toasts.Show("Loot", "Picked up <c=#4a8cff>Sapphire</c>", ToastKind.Loot, PlaceholderIcons.Get(IconKind.Gem));
    if (InputManager.WasKeyPressed(Key.H)) { hp.Set(hp.Value - 180); numbers.Damage(enemies[0], 180); }
    if (InputManager.WasKeyPressed(Key.K)) feed.Add("Aldric", "Skeleton", PlaceholderIcons.Get(IconKind.Sword));
    for (int i = 0; i < skills.Length; i++)
        if (InputManager.WasKeyPressed(Key.Number1 + i) && skills[i].Ready) skills[i].Trigger(4 + i * 2);
}

// Scripted pointer for reproducible screenshots
UiInput Script()
{
    var inp = new UiInput(-100, -100);
    if (bag == null) return inp;
    var swordCell = bag.CellRect(0, 1);
    switch (state)
    {
        case "tooltip":
            inp = new UiInput(swordCell.CenterX, swordCell.CenterY);
            break;
        case "message":
            inp = new UiInput(swordCell.CenterX, swordCell.CenterY);
            break;
        case "drag-ok":
        case "drag-bad":
        case "drag-swap":
        {
            // press on Ashbringer (0,0..2), drag to the target cell
            var target = state switch
            {
                "drag-ok" => bag.CellRect(8, 3),       // free column
                "drag-bad" => bag.CellRect(6, 1),      // overlaps two items
                _ => bag.CellRect(5, 3),               // overlaps only the bread → swap
            };
            float t = Math.Clamp((frame - 8) / 12f, 0, 1);
            var a = new Vector2(swordCell.CenterX, swordCell.CenterY);
            var b = new Vector2(target.CenterX, target.CenterY);
            var p = Vector2.Lerp(a, b, t);
            inp = new UiInput(p.X, p.Y, left: frame >= 6);
            break;
        }
        case "modal":
            inp = new UiInput(-50, -50);
            break;
    }
    // layout is in logical (1600×900 reference) px; input is window px
    inp.MouseX *= ui.CurrentScale; inp.MouseY *= ui.CurrentScale;
    return inp;
}

// ═════════════════════════════════════════════════════════════════════════════
// Gate test card: known shapes at known places for pixel assertions
// ═════════════════════════════════════════════════════════════════════════════
void BuildGateCard()
{
    // Coordinates are logical (1600×900 reference); the gate converts with the printed UIGATE px factor.
    // 1. vertical gradient red → blue, 200×200 at (100,100)
    ui.Add(new Box(100, 100, 200, 200).Bg(Paint.Vertical(new Color(255, 0, 0), new Color(0, 0, 255))));
    // 2. bordered box: green fill, 6px white border
    ui.Add(new Box(350, 100, 200, 200).Bg(new Color(0, 160, 0)).Border(6, Color.White));
    // 3. rounded box radius 40: the corner pixel must stay background
    ui.Add(new Box(600, 100, 200, 200).Bg(new Color(255, 255, 0)).Radius(40));
    // 4. a dark box with a big red glow
    ui.Add(new Box(900, 150, 100, 100).Bg(new Color(30, 30, 30)).Glow(new Color(255, 0, 0, 255), 30, 4));
    // 5. nine-slice of a generated 30×30 texture (10px magenta corners, cyan edges, white centre)
    //    at scale 2 into two very different boxes: corners must be 20px in both
    var tex = NineSliceTexture();
    ui.Add(new Box(100, 400, 300, 160).NineSlice(tex, 10, 2f));
    ui.Add(new Box(450, 400, 120, 300).NineSlice(tex, 10, 2f));
    // 6. text, ellipsis and a radial cooldown over a white icon (75% remaining)
    ui.Add(new Box("GATE").At(650, 420).Font("body", 64, 700).TextColor(Color.White));
    ui.Add(new Box(650, 520, 220, 0).SetText("A sentence far too long to fit in this box").Ellipsis().Font("body", 18).TextColor(Color.White));
    var cd = ui.Add(new SkillSlot(SolidTexture(), null, 120).At(1000, 400));
    cd.Trigger(10); cd.Cooldown = 7.5f;
    cd.Style.Transition = 0;
}

Texture SolidTexture()
{
    var px = new byte[4 * 4 * 4];
    Array.Fill(px, (byte)255);
    var t = Texture.CreateBlank("__gate_white", 4, 4);
    t.UploadRgba(4, 4, px);
    return t;
}

Texture NineSliceTexture()
{
    var px = new byte[30 * 30 * 4];
    for (int y = 0; y < 30; y++)
        for (int x = 0; x < 30; x++)
        {
            bool cx = x < 10 || x >= 20, cy = y < 10 || y >= 20;
            (byte r, byte g, byte b) = cx && cy ? ((byte)255, (byte)0, (byte)255) : cx || cy ? ((byte)0, (byte)255, (byte)255) : ((byte)255, (byte)255, (byte)255);
            int o = (y * 30 + x) * 4;
            px[o] = r; px[o + 1] = g; px[o + 2] = b; px[o + 3] = 255;
        }
    var t = Texture.CreateBlank("__gate_nineslice", 30, 30);
    t.UploadRgba(30, 30, px);
    return t;
}

// ═════════════════════════════════════════════════════════════════════════════
int Vw() => Gfx.WindowWidth > 0 ? Gfx.WindowWidth : 1600;
int Vh() => Gfx.WindowHeight > 0 ? Gfx.WindowHeight : 900;
int FramesArg() => int.TryParse(Arg("--frames"), out var f) ? f : 30;
int CountElements(Element e) { int n = 1; foreach (var c in e.Children) n += CountElements(c); return n; }
string? Arg(string name) { for (int i = 0; i < cli.Length - 1; i++) if (cli[i] == name) return cli[i + 1]; return null; }
bool Has(string name) => Array.IndexOf(cli, name) >= 0;
