namespace BdvEngine.Gui;

/// <summary>
/// Default palette and fonts the game widgets use (a dark-fantasy look: near-black warm panels,
/// thin antique-gold borders, parchment text). Change the fields before building widgets, or
/// restyle any widget with CSS rules on its type / class name.
/// <code>
/// UiTheme.DisplayFont = "display";   // a name registered with Fonts.Load
/// UiTheme.BodyFont = "body";
/// UiTheme.Gold = UiColor.Parse("#d8b46a");
/// ui.Styles.AddCss(UiTheme.DarkFantasyCss);   // .panel .btn .title .subtitle .muted .divider .tooltip
/// </code>
/// </summary>
public static class UiTheme
{
    /// <summary>Font name (or family) for titles, big messages, tab labels. Null = default font.</summary>
    public static string? DisplayFont;
    /// <summary>Font name (or family) for body text, numbers, tooltips. Null = default font.</summary>
    public static string? BodyFont;

    public static Color Text = new(232, 220, 196);
    public static Color TextMuted = new(160, 146, 122);
    public static Color TextDim = new(110, 100, 86);
    public static Color Gold = new(214, 178, 106);
    public static Color GoldBright = new(246, 216, 146);
    public static Color GoldDim = new(122, 96, 56);
    public static Color PanelTop = new(36, 28, 21, 245);
    public static Color PanelBottom = new(15, 12, 10, 245);
    public static Color Slot = new(12, 10, 9, 230);
    public static Color SlotBorder = new(58, 48, 36);
    public static Color FocusRing = new(240, 210, 140, 220);
    public static Color Ok = new(96, 210, 120);
    public static Color Bad = new(225, 72, 60);
    public static Color Health = new(196, 34, 30);
    public static Color Mana = new(46, 104, 214);
    public static Color Stamina = new(196, 164, 60);

    /// <summary>Item rarity colours (Diablo convention).</summary>
    public static Color Common = new(200, 200, 200);
    public static Color Uncommon = new(80, 200, 90);
    public static Color Rare = new(80, 140, 255);
    public static Color Epic = new(176, 92, 240);
    public static Color Legendary = new(255, 140, 30);
    public static Color Unique = new(214, 178, 106);

    public static Color RarityColor(ItemRarity r) => r switch
    {
        ItemRarity.Uncommon => Uncommon,
        ItemRarity.Rare => Rare,
        ItemRarity.Epic => Epic,
        ItemRarity.Legendary => Legendary,
        ItemRarity.Unique => Unique,
        ItemRarity.None => default,
        _ => Common,
    };

    /// <summary>A ready-made stylesheet for the classes the demo and docs use. Add it with
    /// <c>ui.Styles.AddCss(UiTheme.DarkFantasyCss)</c>.</summary>
    public static string DarkFantasyCss => @"
.panel {
  layout: column; padding: 14px; gap: 10px; border-radius: 6px;
  background: linear-gradient(180deg, rgba(38,30,23,.97) 0%, rgba(22,17,13,.97) 55%, rgba(13,10,8,.98) 100%);
  border: 1px solid #5e4a2c;
  box-shadow: 0 14px 40px rgba(0,0,0,.7), inset 0 1px 0 rgba(255,220,150,.08), inset 0 0 24px rgba(201,161,74,.07);
  outline: 1px solid rgba(0,0,0,.6); outline-offset: 0px;
}
.title {
  font-size: 22px; color: #e7c886; letter-spacing: 2px; text-transform: uppercase;
  text-shadow: 0 2px 4px rgba(0,0,0,.9);
}
.subtitle { font-size: 13px; color: #9a8a70; letter-spacing: 1px; text-transform: uppercase; }
.muted { color: #8f8068; font-size: 13px; }
.divider {
  height: 1px; margin: 2px 0;
  background: linear-gradient(90deg, rgba(150,118,60,0), rgba(214,178,106,.8) 50%, rgba(150,118,60,0));
}
.btn {
  padding: 8px 18px; border-radius: 4px; text-align: center; vertical-align: middle;
  font-size: 14px; letter-spacing: 1.5px; text-transform: uppercase; color: #e8d6ae;
  background: linear-gradient(180deg, #3a2c1d, #1f170f);
  border: 1px solid #7a5f34;
  box-shadow: 0 3px 8px rgba(0,0,0,.6), inset 0 1px 0 rgba(255,225,160,.15);
  transition: 0.12s;
}
.btn:hover {
  color: #fff1cf; border-color: #d6b26a;
  background: linear-gradient(180deg, #4a3822, #281d12);
  box-shadow: 0 3px 8px rgba(0,0,0,.6), 0 0 14px rgba(214,178,106,.35), inset 0 1px 0 rgba(255,225,160,.25);
}
.btn:active { scale: 0.97; background: linear-gradient(180deg, #21180f, #3a2c1d); }
.btn:disabled { color: #6d6252; border-color: #3a3126; background: #1a1511; box-shadow: none; }
.primary {
  background: linear-gradient(180deg, #7a2a14, #3e120a); border-color: #c9653a; color: #ffe7c4;
}
.primary:hover { background: linear-gradient(180deg, #943419, #4d170c); border-color: #f0905a;
  box-shadow: 0 3px 8px rgba(0,0,0,.6), 0 0 16px rgba(240,120,60,.45); }
";
}
