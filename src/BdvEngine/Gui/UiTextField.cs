using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>
/// [malleus-hud] A single-line text field styled entirely by CSS (the styled-toolkit counterpart of an HTML
/// <c>&lt;input type="text"&gt;</c>): its box, border, padding and font come from its classes / inline style; the text is
/// drawn with the computed text style, the caret blinks in the text colour, a selection (Shift + arrows, Cmd/Ctrl-A)
/// is tinted. Click to focus; typing claims the keyboard (game hotkeys stand down, <see cref="InputManager.UiWantsKeyboard"/>);
/// Enter fires <see cref="Submitted"/>; Escape / a click elsewhere blurs.
/// <code>
/// var f = panel.Add(new UiTextField { Classes = "hud-input", Value = "", MaxLength = 80, Placeholder = "a note…" });
/// f.Submitted = v => Save(v); f.Changed = v => …; f.Focus();
/// </code>
/// </summary>
public sealed class UiTextField : Box
{
    private string _value = "";
    public string Value
    {
        get => _value; set
        {
            _value = value ?? "";
            _cursor = Math.Min(_cursor, _value.Length);
            if (_cursor < 0 || _sel > _value.Length)
            {
                _cursor = _value.Length;
                _sel = -1;
            }
        }
    }
    public string Placeholder = "";
    public int MaxLength = 256;
    public Action<string>? Submitted, Changed;
    /// <summary>[wyrdmark-fp-ui] DOM <c>&lt;input type="password"&gt;</c>: the value is drawn (and measured for the caret) as this character
    /// once per letter (the browser's •), and Cmd/Ctrl-C / X copy nothing. Null (the default) = a text field, unchanged.</summary>
    public char? Mask;
    /// <summary>[wyrdmark-fp-ui] What the field draws: the value, or the mask repeated (<see cref="Mask"/>).</summary>
    public string DisplayText => Shown();
    private string _masked = "";
    private string Shown()
    {
        if (Mask is not char m)
            return _value;
        if (_masked.Length != _value.Length || (_masked.Length > 0 && _masked[0] != m))
            _masked = new string(m, _value.Length);
        return _masked;
    }
    public bool IsFocused => FindRoot() is { } r && r.Focused == this;
    private int _cursor = int.MaxValue, _sel = -1;
    private float _blink, _scroll;
    private readonly TextLayout _lay = new();

    public UiTextField()
    {
        TagName = "input";
        Focusable = true;
        CapturesKeyboard = true;
    }

    /// <summary>Take the keyboard (DOM <c>input.focus()</c>).</summary>
    public void Focus()
    {
        if (FindRoot() is { } r)
        {
            r.Focus(this);
            _cursor = _value.Length;
            _sel = -1;
            _blink = 0;
        }
    }
    public void Blur()
    {
        if (FindRoot() is { } r && r.Focused == this)
            r.Focus(null);
    }

    protected override void OnUpdate(Context ctx)
    {
        if (Click == null)
            Click = _ => Focus();
        if (!IsFocused)
            return;
        _blink += ctx.Dt;
        InputManager.ClaimKeyboard();
        bool shift = InputManager.IsKeyDown(Key.ShiftLeft) || InputManager.IsKeyDown(Key.ShiftRight);
        bool mod = InputManager.IsKeyDown(Key.SuperLeft) || InputManager.IsKeyDown(Key.SuperRight) || InputManager.IsKeyDown(Key.ControlLeft) || InputManager.IsKeyDown(Key.ControlRight);
        bool changed = false;
        string typed = InputManager.ConsumeTypedString();
        foreach (char c in typed)
        {
            if (c < 32 || c == 127 || mod)
                continue;
            Insert(c.ToString());
            changed = true;
        }
        if (InputManager.WasKeyPressed(Key.Left))
            Move(_cursor - 1, shift);
        if (InputManager.WasKeyPressed(Key.Right))
            Move(_cursor + 1, shift);
        if (InputManager.WasKeyPressed(Key.Home))
            Move(0, shift);
        if (InputManager.WasKeyPressed(Key.End))
            Move(_value.Length, shift);
        if (InputManager.WasKeyPressed(Key.Backspace))
        {
            if (HasSel)
                Insert("");
            else if (_cursor > 0)
            {
                _value = _value.Remove(_cursor - 1, 1);
                _cursor--;
            }
            changed = true;
        }
        if (InputManager.WasKeyPressed(Key.Delete))
        {
            if (HasSel)
                Insert("");
            else if (_cursor < _value.Length)
                _value = _value.Remove(_cursor, 1);
            changed = true;
        }
        if (mod && InputManager.WasKeyPressed(Key.A))
        {
            _sel = 0;
            _cursor = _value.Length;
        }
        if (mod && InputManager.WasKeyPressed(Key.C) && HasSel && Mask == null)
            Clipboard.SetText(SelText());
        if (mod && InputManager.WasKeyPressed(Key.X) && HasSel && Mask == null)
        {
            Clipboard.SetText(SelText());
            Insert("");
            changed = true;
        }
        if (mod && InputManager.WasKeyPressed(Key.V))
        {
            var p = Clipboard.GetText() ?? "";
            p = p.Replace("\n", " ").Replace("\r", "");
            Insert(p);
            changed = true;
        }
        if (changed)
        {
            _blink = 0;
            Changed?.Invoke(_value);
        }
        if (InputManager.WasKeyPressed(Key.Enter) || InputManager.WasKeyPressed(Key.KeypadEnter))
            Submitted?.Invoke(_value);
    }

    private bool HasSel => _sel >= 0 && _sel != _cursor;
    private string SelText()
    {
        int a = Math.Min(_sel, _cursor), b = Math.Max(_sel, _cursor);
        return _value[a..b];
    }
    private void Move(int to, bool shift)
    {
        to = Math.Clamp(to, 0, _value.Length);
        if (shift)
        {
            if (_sel < 0)
                _sel = _cursor;
        }
        else
            _sel = -1;
        _cursor = to;
        _blink = 0;
    }
    private void Insert(string s)
    {
        _cursor = Math.Clamp(_cursor, 0, _value.Length);
        if (HasSel)
        {
            int a = Math.Min(_sel, _cursor), b = Math.Max(_sel, _cursor);
            _value = _value.Remove(a, b - a);
            _cursor = a;
        }
        _sel = -1;
        int room = MaxLength - _value.Length;
        if (room <= 0)
            return;
        if (s.Length > room)
            s = s[..room];
        _value = _value.Insert(_cursor, s);
        _cursor += s.Length;
    }

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth)
    {
        var ts = Computed.ToTextStyle();
        float size = ts.Size > 0 ? ts.Size : 16f;
        var face = ts.Font ?? Fonts.Default;
        float lh = size * (ts.LineHeight > 0 ? ts.LineHeight : face.NormalLineHeight);
        return new Vector2(autoWidth ? size * 10 : innerW, lh);
    }

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var c = Computed;
        var ts = c.ToTextStyle();
        ts.Wrap = false;
        ts.Align = TextAlign.Left;
        ts.VAlign = TextVAlign.Middle;
        var content = rect.Inset(c.Padding).Inset(c.BorderWidth);
        string shown = _value.Length > 0 ? _value : Placeholder;
        if (_value.Length == 0)
            ts.Color = UiColor.MulAlpha(ts.Color, 0.45f);
        _lay.Set(_value.Length > 0 ? Shown() : "", ts);   // [wyrdmark-fp-ui] (masked: the same length, so the caret / selection indices hold)
        _cursor = Math.Clamp(_cursor, 0, _value.Length);
        float caretX = _value.Length > 0 ? _lay.CaretX(_cursor) : 0;
        if (caretX - _scroll > content.W - 2)
            _scroll = caretX - content.W + 2;
        if (caretX - _scroll < 0)
            _scroll = MathF.Max(0, caretX);
        // [wyrdmark-ui] never scrolled further than the text needs: a field first drawn before its layout (0 px wide) kept its
        // whole value scrolled out of view once it got its width (a world name showed only the caret)
        float full = _value.Length > 0 ? _lay.CaretX(_value.Length) : 0;
        _scroll = MathF.Min(_scroll, MathF.Max(0, full - content.W + 2));
        UiDraw.PushClip(content);
        if (HasSel && IsFocused)
        {
            float x0 = _lay.CaretX(Math.Min(_sel, _cursor)), x1 = _lay.CaretX(Math.Max(_sel, _cursor));
            UiDraw.Rect(content.X + x0 - _scroll, content.Y + 1, x1 - x0, content.H - 2, UiColor.MulAlpha(new Color(80, 110, 200, 120), alpha));
        }
        if (shown.Length > 0)
        {
            if (_value.Length == 0)
                _lay.Set(Placeholder, ts);
            _lay.Draw(content.X - _scroll, content.Y, 0, content.H, ts, alpha);
        }
        if (IsFocused && (_blink % 1.06f) < 0.53f)
        {
            float size = ts.Size > 0 ? ts.Size : 16f;
            float h = size * 1.15f;
            UiDraw.Rect(content.X + caretX - _scroll, content.Y + (content.H - h) * 0.5f, 1.2f, h, UiColor.MulAlpha(c.Color, alpha));
        }
        UiDraw.PopClip();
    }
}
