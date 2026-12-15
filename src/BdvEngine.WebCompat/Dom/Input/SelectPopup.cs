using BdvEngine.Dom.Css;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>The open list of a <c>&lt;select&gt;</c>: built from DOM elements (a fixed-position box under the select, one row
/// per option, macOS-menu-like highlight). Clicking a row (or Enter) selects it and fires input + change.</summary>
internal sealed class SelectPopup
{
    public readonly HTMLSelectElement Select;
    public readonly HTMLElement Root;
    public bool Open
    {
        get; private set;
    }
    private readonly InputDispatcher _owner;
    private readonly List<HTMLElement> _rows = new();
    private int _hi;

    public SelectPopup(HTMLSelectElement sel, InputDispatcher owner)
    {
        Select = sel;
        _owner = owner;
        var doc = sel.OwnerDocOrSelf();
        Root = doc.createElement("div");
        var r = sel.getBoundingClientRect();
        var cs = StyleEngine.Of(sel);
        string family = cs != null ? string.Join(",", cs.FontFamily.Select(f => f.Contains(' ') ? "\"" + f + "\"" : f)) : "system-ui";
        float size = cs?.FontSize ?? 13;
        Root.style.cssText = $"position:fixed;left:{Fmt(r.x)}px;top:{Fmt(r.bottom)}px;min-width:{Fmt(r.width)}px;max-height:320px;overflow-y:auto;" +
                             $"background:#fff;color:#000;border:1px solid #a6a6a6;border-radius:4px;box-shadow:0 4px 14px rgba(0,0,0,.28);" +
                             $"padding:3px 0;z-index:2147483647;font-family:{family};font-size:{Fmt(size)}px;line-height:normal;box-sizing:border-box;pointer-events:auto;user-select:none";
        var opts = sel.options;
        _hi = Math.Max(0, sel.selectedIndex);
        for (int i = 0; i < opts.Count; i++)
        {
            var o = opts[i];
            var row = doc.createElement("div");
            row.textContent = o.text.Length > 0 ? o.text : " ";
            row.style.cssText = "padding:2px 14px 2px 10px;white-space:pre;cursor:default" + (o.disabled ? ";color:#a0a0a0" : "");
            int idx = i;
            row.addEventListener("mouseenter", () => Highlight(idx));
            row.addEventListener("mouseup", () => Choose(idx));
            row.addEventListener("mousedown", (Event e) => e.preventDefault());
            _rows.Add(row);
            Root.appendChild(row);
        }
        doc.documentElement.appendChild(Root);
        Open = true;
        Highlight(_hi);
        // keep it on screen
        var pr = Root.getBoundingClientRect();
        if (pr.bottom > DOM.ViewportHeight && r.y - pr.height >= 0)
            Root.style.top = Fmt(r.y - pr.height) + "px";
        if (pr.right > DOM.ViewportWidth)
            Root.style.left = Fmt(Math.Max(0, DOM.ViewportWidth - pr.width)) + "px";
    }

    private static string Fmt(double v) => Math.Round(v, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Highlight(int i)
    {
        if (i < 0 || i >= _rows.Count)
            return;
        _hi = i;
        for (int k = 0; k < _rows.Count; k++)
        {
            bool on = k == i;
            _rows[k].style.background = on ? "#0a63d8" : "";
            _rows[k].style.color = on ? "#fff" : (Select.options[k].disabled ? "#a0a0a0" : "");
        }
        _rows[i].scrollIntoView(new
        {
            block = "nearest"
        });
    }

    private void Choose(int i)
    {
        var opts = Select.options;
        if (i < 0 || i >= opts.Count || opts[i].disabled)
            return;
        bool changed = Select.selectedIndex != i;
        Close();
        if (changed)
        {
            Select.selectedIndex = i;
            InputDispatcher.FireSelectChange(Select);
        }
    }

    public void Close()
    {
        if (!Open)
            return;
        Open = false;
        Root.remove();
        _owner.PopupClosed(this);
    }

    /// <summary>Keyboard while open: arrows move, Enter / Space choose, Escape / Tab close. True = handled.</summary>
    public bool KeyDown(Key k)
    {
        switch (k)
        {
            case Key.Down:
                Highlight(Math.Min(_rows.Count - 1, _hi + 1));
                return true;
            case Key.Up:
                Highlight(Math.Max(0, _hi - 1));
                return true;
            case Key.Home:
                Highlight(0);
                return true;
            case Key.End:
                Highlight(_rows.Count - 1);
                return true;
            case Key.Enter or Key.KeypadEnter or Key.Space:
                Choose(_hi);
                return true;
            case Key.Escape or Key.Tab:
                Close();
                return true;
        }
        return false;
    }
}
