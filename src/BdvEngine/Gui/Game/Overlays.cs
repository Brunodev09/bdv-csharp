using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>A button in a <see cref="Modal"/>.</summary>
public readonly struct ModalButton
{
    public readonly string Label;
    public readonly Action? OnClick;
    public readonly bool Primary;
    /// <summary>Close the modal after the click (default true).</summary>
    public readonly bool Closes;
    public ModalButton(string label, Action? onClick = null, bool primary = false, bool closes = true)
    {
        Label = label;
        OnClick = onClick;
        Primary = primary;
        Closes = closes;
    }
    public static implicit operator ModalButton(string label) => new(label);
}

/// <summary>
/// Modal dialog: dimmed backdrop (fades in), a framed panel that pops in, title, body, buttons.
/// Escape or a backdrop click closes it (unless <see cref="Dismissable"/> is false); keyboard
/// focus is trapped inside and starts on the primary button.
/// <code>
/// Modal.Show(ui, "Salvage Ashbringer?", "This legendary item will be destroyed.",
///     new ModalButton("Salvage", DoSalvage, primary: true), "Cancel");
/// var m = Modal.Show(ui, "Merchant", null); m.Body.Add(myCustomContent);
/// </code>
/// </summary>
public class Modal : Box
{
    /// <summary>The framed dialog box (child of the backdrop).</summary>
    public readonly Box Panel;
    /// <summary>Content area between title and buttons — add custom content here.</summary>
    public readonly Box Body;
    public readonly Box Buttons;
    public bool Dismissable = true;
    public Action? Closed;
    public bool IsOpen
    {
        get; private set;
    }

    private Root? _root;
    private Element? _prevScope;
    private readonly Func<bool> _escape;

    public Modal(string title, string? body = null, float width = 440)
    {
        AnchorTo(Anchor.StretchAll);
        Style.Background = new Color(4, 3, 2, 150);
        Style.PointerEvents = true;
        Click = _ => { if (Dismissable) Close(); };
        Panel = Add(new ModalPanel().At(Anchor.MiddleCenter).W(width));
        Panel.Click = _ => { };   // swallow clicks so they don't reach the backdrop
        Panel.Add(new Box(title).Font(UiTheme.DisplayFont, 24).Center().TextColor(UiTheme.GoldBright).LetterSpacing(1.5f)
            .TextShadow(0, 2, 6, new Color(0, 0, 0, 220)).TextGlow(new Color(255, 180, 80, 60), 10));
        Panel.Add(new Box().H(1).Margin(0, 24, 2, 24).Bg(Paint.Linear(90, new Color(150, 118, 60, 0), new Color(214, 178, 106, 210), new Color(150, 118, 60, 0))));
        Body = Panel.Add(new Box().Column(8));
        if (!string.IsNullOrEmpty(body))
            Body.Add(new Box(body).Font(UiTheme.BodyFont, 15).Center().TextColor(UiTheme.Text).Rich().Css("line-height: 1.4"));
        Buttons = Panel.Add(new Box().Row(12).Justify(FlexJustify.Center).Margin(6, 0, 0, 0));
        _escape = () => { if (!IsOpen || !Dismissable) return false; Close(); return true; };
    }

    /// <summary>Create, open and return a modal on the root's Modals layer.</summary>
    public static Modal Show(Root root, string title, string? body, params ModalButton[] buttons)
    {
        var m = new Modal(title, body);
        foreach (var b in buttons)
            m.AddButton(b);
        m.Open(root);
        return m;
    }

    public Box AddButton(ModalButton b)
    {
        var btn = Buttons.Add(new UiButton(b.Label, b.Primary).MinSize(110, 0));
        btn.Click = _ => { b.OnClick?.Invoke(); if (b.Closes) Close(); };
        return btn;
    }

    public void Open(Root root)
    {
        _root = root;
        root.Add(this, UiLayer.Modals);
        IsOpen = true;
        Tweens.FadeIn(this, 0.2f);
        Tweens.PopIn(Panel, 0.9f, 0.32f);
        root.PushEscape(_escape);
        _prevScope = root.FocusScope;
        root.FocusScope = Panel;
        root.Tooltips.Hide();
        Box? first = null;
        foreach (var c in Buttons.Children)
        if (c is Box bb)
        {
            if (first == null || bb.HasClass("primary"))
                first = bb;
        }
        if (first != null)
            root.Focus(first, visible: false);
    }

    public void Close()
    {
        if (!IsOpen)
            return;
        IsOpen = false;
        if (_root != null)
        {
            _root.PopEscape(_escape);
            if (_root.FocusScope == Panel)
                _root.FocusScope = _prevScope;
            if (_root.Focused != null && _root.Focused.IsInside(this))
                _root.Focus(null);
        }
        Tweens.To(Panel, TweenProp.Scale, 0.94f, 0.15f, Ease.InQuad);
        Tweens.FadeOut(this, 0.18f, remove: true);
        Closed?.Invoke();
    }
}

/// <summary>
/// Full-screen colour fade (scene transitions, death, loading). Put it on the top layer.
/// <code>
/// var fade = ui.Add(new ScreenFade(), UiLayer.Tooltips);
/// fade.Through(0.4f, () => LoadNextLevel());     // out → callback → in
/// fade.Out(1.2f, new Color(60, 0, 0));          // fade to dark red and stay
/// </code>
/// </summary>
public class ScreenFade : Box
{
    public Color FadeColor = Color.Black;
    private float _level;

    public ScreenFade()
    {
        AnchorTo(Anchor.StretchAll);
        Style.PointerEvents = false;
    }

    /// <summary>Current opacity 0..1.</summary>
    public float Level
    {
        get => _level; set => _level = Math.Clamp(value, 0, 1);
    }

    public Tween Out(float seconds = 0.4f, Color? color = null)
    {
        if (color.HasValue)
            FadeColor = color.Value;
        return Tweens.Value(_level, 1, seconds, v => Level = v, Ease.InOutQuad);
    }

    public Tween In(float seconds = 0.4f) => Tweens.Value(_level, 0, seconds, v => Level = v, Ease.InOutQuad);

    /// <summary>Fade out, run <paramref name="atBlack"/>, hold, fade back in.</summary>
    public void Through(float seconds, Action? atBlack = null, float hold = 0.1f, Color? color = null)
        => Out(seconds, color).Then(() => { atBlack?.Invoke(); Tweens.Delay(hold, () => In(seconds)); });

    protected override void OnStyleComputed(ComputedStyle c)
    {
        c.PointerEvents = _level > 0.5f;   // block input while mostly opaque
    }

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        if (_level <= 0.001f)
            return;
        UiDraw.Rect(rect.X, rect.Y, rect.W, rect.H, UiColor.MulAlpha(FadeColor, _level * alpha));
    }
}

/// <summary>
/// Cinematic centre-screen message ("ZONE CLEARED", "YOU DIED", boss intros): scales and fades
/// in with ornamental lines growing out from the subtitle, holds, then fades away and removes
/// itself.
/// <code>
/// BigMessage.Show(ui, "The Crypt Falls Silent", "Area cleared", UiTheme.GoldBright);
/// </code>
/// </summary>
public class BigMessage : Box
{
    private float _lines;
    public Color Accent;

    public BigMessage(string title, string? subtitle, Color? color = null)
    {
        Accent = color ?? UiTheme.GoldBright;
        this.At(Anchor.TopCenter, 0, 0);
        Style.Layout = UiLayout.Column;
        Style.AlignItems = FlexAlign.Center;
        Style.Gap = 6;
        Style.PointerEvents = false;
        Add(new Box(title).Font(UiTheme.DisplayFont, 58).Uppercase().LetterSpacing(7).TextColor(Accent).NoWrap()
            .TextShadow(0, 4, 10, new Color(0, 0, 0, 230)).TextGlow(UiColor.WithAlpha(UiColor.Shade(Accent, -0.1f), 120), 22)
            .TextOutline(1.2f, new Color(30, 16, 6, 220)));
        if (!string.IsNullOrEmpty(subtitle))
            Add(new Box(subtitle).Font(UiTheme.BodyFont, 17).Uppercase().LetterSpacing(4).TextColor(UiTheme.Text).NoWrap()
                .TextShadow(0, 2, 4, new Color(0, 0, 0, 220)).Margin(4, 0, 0, 0));
    }

    public static BigMessage Show(Root root, string title, string? subtitle = null, Color? color = null, float hold = 2.4f)
    {
        var m = new BigMessage(title, subtitle, color);
        m.Y = root.Context.LogicalH > 0 ? root.Context.LogicalH * 0.28f : 240;
        root.Add(m, UiLayer.Modals);
        m.Style.PointerEvents = false;
        Tweens.FromTo(m, TweenProp.Alpha, 0, 1, 0.5f, Ease.OutQuad);
        Tweens.FromTo(m, TweenProp.Scale, 1.18f, 1f, 0.7f, Ease.OutCubic);
        Tweens.Value(0, 1, 0.8f, v => m._lines = v, Ease.OutCubic, 0.25f);
        Tweens.Delay(0.7f + hold, () => Tweens.FadeOut(m, 0.8f, remove: true));
        return m;
    }

    /// <summary>Show fully formed (no animation) — for screenshots.</summary>
    public void Settle()
    {
        Alpha = 1;
        Scale = 1;
        _lines = 1;
    }

    protected override void DrawOverlay(Context ctx, in UiRect rect, float alpha)
    {
        if (Children.Count < 2 || _lines <= 0)
            return;
        var sub = Children[1];
        var (sx, sy, sw, sh) = sub.AbsoluteRect();
        float cy = sy + sh * 0.5f + 1;
        float len = 160 * _lines;
        var c = UiColor.MulAlpha(Accent, alpha);
        var clear = UiColor.WithAlpha(Accent, 0);
        UiDraw.Box(new UiRect(sx - 18 - len, cy - 0.75f, len, 1.5f), Paint.Linear(90, clear, c), 0, 0, default);
        UiDraw.Box(new UiRect(sx + sw + 18, cy - 0.75f, len, 1.5f), Paint.Linear(90, c, clear), 0, 0, default);
        UiDraw.Diamond(sx - 10, cy, 7, c);
        UiDraw.Diamond(sx + sw + 10, cy, 7, c);
    }
}

/// <summary>
/// Row of tabs with a sliding gold underline; <see cref="Changed"/> fires with the new index.
/// <see cref="TabView"/> pairs it with pages.
/// <code>
/// var tabs = new TabBar("Inventory", "Stash", "Merchant");
/// tabs.Changed += i => ShowPage(i);
/// </code>
/// </summary>
public class TabBar : Box
{
    public int SelectedIndex
    {
        get; private set;
    }
    public event Action<int>? Changed;
    private float _ux = float.NaN, _uw;

    public TabBar(params string[] labels)
    {
        Style.Layout = UiLayout.Row;
        Style.Gap = 4;
        Style.AlignItems = FlexAlign.End;
        foreach (var l in labels)
            AddTab(l);
        Select(0, notify: false);
    }

    public Box AddTab(string label)
    {
        int index = Children.Count;
        var tab = Add(new TabButton(label));
        tab.Click = _ => Select(index);
        return tab;
    }

    public void Select(int index, bool notify = true)
    {
        if (index < 0 || index >= Children.Count)
            return;
        SelectedIndex = index;
        for (int i = 0; i < Children.Count; i++)
        if (Children[i] is Box b)
            b.Selected = i == index;
        if (notify)
            Changed?.Invoke(index);
    }

    protected override void DrawOverlay(Context ctx, in UiRect rect, float alpha)
    {
        // rail
        UiDraw.Box(new UiRect(rect.X, rect.Bottom - 1, rect.W, 1),
            Paint.Linear(90, new Color(214, 178, 106, 0), new Color(214, 178, 106, (byte)(90 * alpha)), new Color(214, 178, 106, 0)), 0, 0, default);
        if (SelectedIndex >= Children.Count)
            return;
        var (tx, _, tw, _) = Children[SelectedIndex].AbsoluteRect();
        if (float.IsNaN(_ux))
        {
            _ux = tx;
            _uw = tw;
        }
        float k = 1f - MathF.Exp(-ctx.Dt * 14f);
        _ux += (tx - _ux) * k;
        _uw += (tw - _uw) * k;
        var line = new UiRect(_ux + 6, rect.Bottom - 2, _uw - 12, 2);
        UiDraw.Shadow(line, 1, 0, 0, 8, 0, new Color(255, 190, 90, (byte)(150 * alpha)));
        UiDraw.Box(line, Paint.Linear(90, new Color(214, 178, 106, (byte)(80 * alpha)), new Color(255, 226, 150, (byte)(255 * alpha)), new Color(214, 178, 106, (byte)(80 * alpha))), 1, 0, default);
    }
}

/// <summary>A <see cref="TabBar"/> over a stack of pages; only the selected page is visible.</summary>
public class TabView : Box
{
    public readonly TabBar Bar;
    public readonly Box Pages;

    public TabView()
    {
        Style.Layout = UiLayout.Column;
        Style.Gap = 10;
        Bar = Add(new TabBar());
        Pages = Add(new Box().Stack());
        Bar.Changed += Show;
    }

    /// <summary>Add a tab with its page; returns the page.</summary>
    public T AddPage<T>(string label, T page) where T : Element
    {
        Bar.AddTab(label);
        Pages.Add(page);
        page.Visible = Pages.Children.Count == 1;
        if (Pages.Children.Count == 1)
            Bar.Select(0, notify: false);
        return page;
    }

    public void Show(int index)
    {
        for (int i = 0; i < Pages.Children.Count; i++)
        {
            var p = Pages.Children[i];
            bool on = i == index;
            if (on && !p.Visible)
                Tweens.FadeIn(p, 0.15f);
            p.Visible = on;
        }
        if (Bar.SelectedIndex != index)
            Bar.Select(index, notify: false);
    }
}

/// <summary>The framed dialog box of a <see cref="Modal"/> (restyle with a <c>ModalPanel</c> rule).</summary>
public class ModalPanel : Box
{
    public ModalPanel()
    {
        Classes = "modal";
    }
    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "layout: column; gap: 12px; align-items: stretch; padding: 20px 24px; border-radius: 6px;" +
        "background: linear-gradient(180deg, rgba(40,31,23,.985) 0%, rgba(22,17,13,.985) 55%, rgba(13,10,8,.99) 100%);" +
        "border: 1px solid #6e5630; box-shadow: 0 18px 50px rgba(0,0,0,.8), inset 0 1px 0 rgba(255,220,150,.10), inset 0 0 24px rgba(201,161,74,.12);" +
        "outline: 1px solid rgba(0,0,0,.7)");
}

/// <summary>A themed push button (classes <c>btn</c> / <c>primary</c>; works without a stylesheet).
/// Focusable, clicks with Enter/Space.</summary>
public class UiButton : Box
{
    public UiButton(string label, bool primary = false)
    {
        Text = label;
        Classes = primary ? "btn primary" : "btn";
        Focusable = true;
        _primary = primary;
    }

    private readonly bool _primary;
    protected override UiStyle? DefaultStyle => _primary ? _primaryStyle : _default;

    private static readonly UiStyle _default = UiStyle.Css(
        "padding: 9px 18px; border-radius: 4px; text-align: center; vertical-align: middle; font-size: 14px; font-weight: 700;" +
        "letter-spacing: 1.5px; text-transform: uppercase; color: #ead8b0; white-space: nowrap;" +
        "background: linear-gradient(180deg, #3a2c1d, #1f170f); border: 1px solid #7a5f34;" +
        "box-shadow: 0 3px 8px rgba(0,0,0,.6), inset 0 1px 0 rgba(255,225,160,.15); transition: .12s")
        .Merge(new UiStyle
        {
            Hover = UiStyle.Css("color: #fff1cf; border-color: #d6b26a; background: linear-gradient(180deg, #4a3822, #281d12);" +
                                "box-shadow: 0 3px 8px rgba(0,0,0,.6), 0 0 14px rgba(214,178,106,.35), inset 0 1px 0 rgba(255,225,160,.25)"),
            Active = UiStyle.Css("scale: 0.97; background: linear-gradient(180deg, #21180f, #3a2c1d)"),
            Disabled = UiStyle.Css("color: #6d6252; border-color: #3a3126; background: #1a1511; box-shadow: none"),
        });
    private static readonly UiStyle _primaryStyle = _default.Clone().Merge(UiStyle.Css(
        "background: linear-gradient(180deg, #7a2a14, #3e120a); border-color: #c9653a; color: #ffe7c4").Merge(new UiStyle
        {
            Hover = UiStyle.Css("background: linear-gradient(180deg, #943419, #4d170c); border-color: #f0905a;" +
                                "box-shadow: 0 3px 8px rgba(0,0,0,.6), 0 0 16px rgba(240,120,60,.45)"),
        }));
}

/// <summary>One tab of a <see cref="TabBar"/> (restyle with a <c>TabButton</c> rule; <c>:selected</c> is the active tab).</summary>
public class TabButton : Box
{
    public TabButton(string label)
    {
        Text = label;
        Focusable = true;
    }
    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "padding: 8px 16px 9px 16px; font-size: 15px; text-transform: uppercase; letter-spacing: 1.6px; color: #a0927a;" +
        "white-space: nowrap; border-radius: 4px 4px 0 0; transition: .15s")
        .Merge(new UiStyle
        {
            Hover = UiStyle.Css("color: #f0e2c0; background: linear-gradient(180deg, rgba(214,178,106,0), rgba(214,178,106,.10))"),
            Selected = UiStyle.Css("color: #f2d58e; text-shadow: 0 0 10px rgba(255,190,90,.55);" +
                                   "background: linear-gradient(180deg, rgba(214,178,106,0), rgba(214,178,106,.16))"),
        });
    protected override void OnStyleComputed(ComputedStyle c)
    {
        c.FontFamily ??= UiTheme.DisplayFont;
    }
}
