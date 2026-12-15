// BdvEngine.Dom — forms: form owners, form submission (submit buttons, implicit submission, requestSubmit / submit),
// reset, FormData + the formdata event, HTMLFormControlsCollection / RadioNodeList and constraint validation. [dom-fixes]
//
// HTML Standard §4.10.17–4.10.22 as Blink implements it (HTMLFormElement::SubmitImplicitly / PrepareForSubmission /
// ScheduleFormSubmission, HTMLFormControlElement validation); the event order of every path is compared with Chrome by
// tools/check_dom_fixes.cs (forms.html, real mouse / keyboard input). The engine has no page navigation: a submission that
// is not cancelled ends in HTMLFormElement.onnavigate (the form, its submitter and its entry list).
using System.Collections;
using System.Globalization;
using System.Text;

namespace BdvEngine.Dom;

/// <summary>DOM <c>SubmitEvent</c> (<c>submit</c> at a form): <c>submitter</c> is the button that submitted it, null for
/// <c>requestSubmit()</c> without an argument and implicit submission without a submit button.</summary>
public class SubmitEvent : DomEvent
{
    public HTMLElement? submitter;
    public SubmitEvent(string type) : base(type) { }
    public SubmitEvent(string type, object? init) : base(type, init) { submitter = EventInitReader.Get(init, "submitter") as HTMLElement; }
}

/// <summary>DOM <c>FormDataEvent</c> (<c>formdata</c>, fired while a form's entry list is built): listeners may
/// <c>e.formData.append(…)</c> to add entries to the submission / <c>new FormData(form)</c>.</summary>
public class FormDataEvent : DomEvent
{
    public FormData formData;
    public FormDataEvent(string type, object? init) : base(type, init)
    {
        formData = EventInitReader.Get(init, "formData") as FormData
                   ?? throw new BdvEngine.Js.JsError.TypeError("Failed to construct 'FormDataEvent': required member formData is undefined.");
    }
    internal FormDataEvent(string type, FormData data) : base(type) { formData = data; }
}

/// <summary>DOM <c>FormData</c>: an ordered list of (name, value) entries. <c>new FormData(form, submitter?)</c> builds the
/// form's entry list (fires <c>formdata</c>); enumerate it as <c>foreach (var (name, value) in fd)</c>.</summary>
public sealed class FormData : IEnumerable<KeyValuePair<string, object>>
{
    internal readonly List<KeyValuePair<string, object>> _entries;
    public FormData()
    {
        _entries = new();
    }
    internal FormData(List<KeyValuePair<string, object>> entries)
    {
        _entries = entries;
    }
    public FormData(HTMLFormElement form, HTMLElement? submitter = null)
    {
        if (submitter != null)
        {
            if (!FormControls.IsSubmitButton(submitter))
                throw new BdvEngine.Js.JsError.TypeError("Failed to construct 'FormData': The specified element is not a submit button.");
            if (FormControls.FormOwner(submitter) != form)
                throw new DOMException("Failed to construct 'FormData': The specified element is not owned by this form element.", "NotFoundError");
        }
        _entries = FormControls.ConstructEntryList(form, submitter)
                   ?? throw new DOMException("Failed to construct 'FormData': The form is already constructing its entry list.", "InvalidStateError");
    }

    /// <summary>Line breaks normalised like the spec's "create an entry" (the value as a USVString: lone surrogates → U+FFFD).</summary>
    private static string Usv(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
                continue;
            }
            if (char.IsSurrogate(c))
            {
                var b = new StringBuilder(s);
                for (int k = i; k < b.Length; k++)
                {
                    if (char.IsHighSurrogate(b[k]) && k + 1 < b.Length && char.IsLowSurrogate(b[k + 1]))
                    {
                        k++;
                        continue;
                    }
                    if (char.IsSurrogate(b[k]))
                        b[k] = '�';
                }
                return b.ToString();
            }
        }
        return s;
    }
    private static object Val(object? value) => value is Blob ? value : Usv(BdvEngine.Js.Js.ToStr(value));

    public void append(string name, object? value) => _entries.Add(new(Usv(name), Val(value)));
    public void delete(string name) => _entries.RemoveAll(e => e.Key == name);
    /// <summary>The first value for <paramref name="name"/> (a string, or a <see cref="Blob"/>), or null.</summary>
    public object? get(string name)
    {
        foreach (var e in _entries)
        if (e.Key == name)
            return e.Value;
        return null;
    }
    public List<object> getAll(string name) => _entries.Where(e => e.Key == name).Select(e => e.Value).ToList();
    public bool has(string name) => _entries.Exists(e => e.Key == name);
    public void set(string name, object? value)
    {
        name = Usv(name);
        int i = _entries.FindIndex(e => e.Key == name);
        if (i < 0)
        {
            _entries.Add(new(name, Val(value)));
            return;
        }
        _entries[i] = new(name, Val(value));
        for (int k = _entries.Count - 1; k > i; k--)
        if (_entries[k].Key == name)
            _entries.RemoveAt(k);
    }
    public IEnumerable<KeyValuePair<string, object>> entries() => _entries.ToList();
    public IEnumerable<string> keys() => _entries.Select(e => e.Key).ToList();
    public IEnumerable<object> values() => _entries.Select(e => e.Value).ToList();
    public void forEach(Action<object, string> fn)
    {
        foreach (var e in _entries.ToList())
            fn(e.Value, e.Key);
    }
    public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _entries.ToList().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>DOM <c>HTMLFormControlsCollection</c> (<c>form.elements</c>): the form's listed elements in tree order (live;
/// <c>input type=image</c> excluded). <c>namedItem(name)</c> / <c>[name]</c> returns the element with that id or name, or a
/// <see cref="RadioNodeList"/> when several share it.</summary>
public sealed class HTMLFormControlsCollection : IReadOnlyList<HTMLElement>
{
    private readonly HTMLFormElement _form;
    internal HTMLFormControlsCollection(HTMLFormElement form)
    {
        _form = form;
    }
    private List<HTMLElement> Items => FormControls.Listed(_form, forElements: true);
    public int length => Items.Count;
    public int Count => length;
    public HTMLElement this[int i] => Items[i];
    public object? this[string name] => namedItem(name);
    public HTMLElement? item(int i)
    {
        var l = Items;
        return i >= 0 && i < l.Count ? l[i] : null;
    }
    /// <summary>The control whose id or name is <paramref name="name"/> (an <see cref="HTMLElement"/>), a
    /// <see cref="RadioNodeList"/> when several match, or null.</summary>
    public object? namedItem(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        var m = Items.Where(e => e.id == name || e.getAttribute("name") == name).ToList();
        return m.Count == 0 ? null : m.Count == 1 ? m[0] : new RadioNodeList(_form, name);
    }
    public IEnumerator<HTMLElement> GetEnumerator() => Items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>DOM <c>RadioNodeList</c>: the controls of a form sharing an id / name (live); <c>value</c> is the checked radio
/// button's value ("" when none), setting it checks the radio button with that value.</summary>
public sealed class RadioNodeList : IReadOnlyList<HTMLElement>
{
    private readonly HTMLFormElement _form;
    private readonly string _name;
    internal RadioNodeList(HTMLFormElement form, string name)
    {
        _form = form;
        _name = name;
    }
    private List<HTMLElement> Items => FormControls.Listed(_form, forElements: true).Where(e => e.id == _name || e.getAttribute("name") == _name).ToList();
    public int length => Items.Count;
    public int Count => length;
    public HTMLElement this[int i] => Items[i];
    public HTMLElement? item(int i)
    {
        var l = Items;
        return i >= 0 && i < l.Count ? l[i] : null;
    }
    public string value
    {
        get
        {
            foreach (var e in Items)
            if (e is HTMLInputElement { type: "radio" } r && r.@checked)
                return r.value;
            return "";
        }
        set
        {
            foreach (var e in Items)
                if (e is HTMLInputElement { type: "radio" } r && r.value == value)
                {
                    r.@checked = true;
                    return;
                }
        }
    }
    public void forEach(Action<HTMLElement, int> fn)
    {
        var l = Items;
        for (int i = 0; i < l.Count; i++)
            fn(l[i], i);
    }
    public IEnumerator<HTMLElement> GetEnumerator() => Items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>DOM <c>ValidityState</c> (<c>el.validity</c>): why a control does not satisfy its constraints (computed when read).</summary>
public sealed class ValidityState
{
    public bool valueMissing
    {
        get; init;
    }
    public bool typeMismatch
    {
        get; init;
    }
    public bool patternMismatch
    {
        get; init;
    }
    public bool tooLong
    {
        get; init;
    }
    public bool tooShort
    {
        get; init;
    }
    public bool rangeUnderflow
    {
        get; init;
    }
    public bool rangeOverflow
    {
        get; init;
    }
    public bool stepMismatch
    {
        get; init;
    }
    public bool badInput
    {
        get; init;
    }
    public bool customError
    {
        get; init;
    }
    public bool valid => !(valueMissing || typeMismatch || patternMismatch || tooLong || tooShort || rangeUnderflow || rangeOverflow || stepMismatch || badInput || customError);
}

/// <summary>The algorithms behind form-associated elements (form owner, listed / submittable / disabled, entry lists,
/// submission, reset, validation).</summary>
internal static class FormControls
{
    // ── categories ──────────────────────────────────────────────────────────────

    /// <summary>Listed elements: button, fieldset, input, object, output, select, textarea.</summary>
    internal static bool IsListed(Element e) => e is HTMLButtonElement or HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement
        || e is HTMLElement && e.IsHtml && e._local is "fieldset" or "output" or "object";

    /// <summary>A submit button: <c>&lt;button&gt;</c> of type submit, <c>&lt;input type=submit|image&gt;</c>.</summary>
    internal static bool IsSubmitButton(Element e) => e is HTMLButtonElement { type: "submit" } || e is HTMLInputElement { type: "submit" or "image" };

    /// <summary>Text-like input types that block implicit submission when there is no submit button (HTML: text, search, tel,
    /// url, email, password, the date / time types, number).</summary>
    internal static bool BlocksImplicitSubmission(Element e) => e is HTMLInputElement i
        && (i.getAttribute("type")?.ToLowerInvariant() ?? "text") is var t
        && (i.IsTextLike || t is "date" or "month" or "week" or "time" or "datetime-local");

    /// <summary>"Actually disabled": the disabled attribute, or a descendant of a disabled fieldset that is not inside that
    /// fieldset's first legend; an option in a disabled optgroup.</summary>
    internal static bool Disabled(Element e)
    {
        if (e.hasAttribute("disabled") && (IsListed(e) || e is HTMLOptionElement || e._local == "optgroup"))
            return true;
        if (e is HTMLOptionElement && e._parent is HTMLElement g && g._local == "optgroup" && g.hasAttribute("disabled"))
            return true;
        if (!IsListed(e))
            return false;
        Element child = e;
        for (var p = e._parent as Element; p != null; child = p, p = p._parent as Element)
            if (p._local == "fieldset" && p.hasAttribute("disabled") && p.IsHtml && !(child._local == "legend" && FirstLegend(p) == child))
                return true;
        return false;
    }

    private static Element? FirstLegend(Element fieldset)
    {
        for (var n = fieldset._first; n != null; n = n._next)
        if (n is Element c && c._local == "legend")
            return c;
        return null;
    }

    // ── form owner ──────────────────────────────────────────────────────────────

    /// <summary>HTML "reset the form owner": the form named by the <c>form</c> attribute (connected elements; no fallback when
    /// it names no form), else the nearest ancestor form.</summary>
    internal static HTMLFormElement? FormOwner(Element e)
    {
        if (e.getAttribute("form") is string fid && e._connected)
        {
            if (fid.Length == 0)
                return null;
            return e.OwnerDocOrSelf().getElementById(fid) as HTMLFormElement;
        }
        for (var p = e._parent; p != null; p = p._parent)
        if (p is HTMLFormElement f)
            return f;
        return null;
    }

    /// <summary>The listed elements whose form owner is <paramref name="form"/>, in tree order (<paramref name="forElements"/>:
    /// without image buttons, as <c>form.elements</c>).</summary>
    internal static List<HTMLElement> Listed(HTMLFormElement form, bool forElements)
    {
        var l = new List<HTMLElement>();
        // controls elsewhere in the tree can join a form by its id (form="…"); otherwise only its own subtree can
        Node scope = form._connected && form.id.Length > 0 ? form.getRootNode() : form;
        foreach (var n in DOM.Walk(scope))
            if (n is HTMLElement h && IsListed(h) && !(forElements && h is HTMLInputElement { type: "image" }) && FormOwner(h) == form)
                l.Add(h);
        return l;
    }

    // ── entry list (HTML "constructing the entry list") ─────────────────────────

    private static readonly HashSet<HTMLFormElement> _constructing = new();

    internal static List<KeyValuePair<string, object>>? ConstructEntryList(HTMLFormElement form, HTMLElement? submitter)
    {
        if (_constructing.Contains(form))
            return null;
        _constructing.Add(form);
        try
        {
            var list = new List<KeyValuePair<string, object>>();
            foreach (var field in Listed(form, forElements: false))
            {
                if (field is not (HTMLButtonElement or HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement))
                    continue;   // submittable (object: skipped)
                if (InDatalist(field) || Disabled(field))
                    continue;
                if (field is HTMLButtonElement && field != submitter)
                    continue;
                if (field is HTMLInputElement { type: "submit" or "image" or "reset" or "button" } bi && bi != submitter)
                    continue;
                if (field is HTMLInputElement { type: "checkbox" or "radio" } cb && !cb.@checked)
                    continue;
                string name = field.getAttribute("name") ?? "";
                if (field is HTMLInputElement { type: "image" } img)
                {
                    string px = name.Length > 0 ? name + "." : "";
                    list.Add(new(px + "x", Num(img._selX)));
                    list.Add(new(px + "y", Num(img._selY)));
                    continue;
                }
                if (name.Length == 0)
                    continue;
                switch (field)
                {
                    case HTMLSelectElement s:
                        foreach (var o in s.options)
                        if (o.selected && !Disabled(o))
                            list.Add(new(name, o.value));
                        break;
                    case HTMLInputElement { type: "checkbox" or "radio" } c:
                        list.Add(new(name, c.getAttribute("value") ?? "on"));
                        break;
                    case HTMLInputElement { type: "file" }:
                        break;   // no file picker in the engine: a file control has no selected files to send
                    case HTMLInputElement { type: "hidden" } h when name.Equals("_charset_", StringComparison.OrdinalIgnoreCase):
                        list.Add(new(name, "UTF-8"));
                        break;
                    case HTMLInputElement i:
                        list.Add(new(name, i.value));
                        break;
                    case HTMLTextAreaElement t:
                        list.Add(new(name, t.value));
                        break;
                    case HTMLButtonElement b:
                        list.Add(new(name, b.value));
                        break;
                }
                // dirname: the directionality of the text (the engine lays out left-to-right text only)
                if (field is HTMLInputElement { IsTextLike: true } or HTMLTextAreaElement && field.getAttribute("dirname") is { Length: > 0 } dn)
                    list.Add(new(dn, "ltr"));
            }
            // the formdata event: listeners can add entries
            var data = new FormData(list);
            form.dispatchEvent(new FormDataEvent("formdata", data) { bubbles = true, isTrusted = true });
            return list;
        }
        finally { _constructing.Remove(form); }
    }

    private static string Num(double v) => BdvEngine.Three.JsMath.NumberToString(v);

    private static bool InDatalist(Element e)
    {
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
        if (p._local == "datalist")
            return true;
        return false;
    }

    // ── submission ──────────────────────────────────────────────────────────────

    private static readonly HashSet<HTMLFormElement> _firing = new();

    /// <summary>HTML "submit" a form from <paramref name="submitter"/> (a submit button, or the form itself = no button).
    /// <paramref name="fromMethod"/>: <c>form.submit()</c> — no validation, no submit event.</summary>
    internal static void Submit(HTMLFormElement form, HTMLElement? submitter, bool fromMethod)
    {
        if (!form._connected)
            return;                     // "cannot navigate"
        if (_constructing.Contains(form))
            return;
        if (!fromMethod)
        {
            if (_firing.Contains(form))
                return;
            _firing.Add(form);
            bool proceed;
            try
            {
                bool noValidate = submitter is HTMLButtonElement or HTMLInputElement && submitter.hasAttribute("formnovalidate") || form.hasAttribute("novalidate");
                if (!noValidate && !InteractivelyValidate(form))
                    return;
                var ev = new SubmitEvent("submit") { bubbles = true, cancelable = true, isTrusted = true, submitter = submitter == form ? null : submitter };
                proceed = form.dispatchEvent(ev);
            }
            finally { _firing.Remove(form); }
            if (!proceed || !form._connected)
                return;
        }
        var entries = ConstructEntryList(form, submitter == form ? null : submitter);
        if (entries == null || !form._connected)
            return;
        HTMLFormElement.onnavigate?.Invoke(form, submitter == form ? null : submitter, new FormData(entries));
    }

    /// <summary>A submit / reset button was activated (its click was not cancelled).</summary>
    internal static void Activate(HTMLElement button, DomEvent click)
    {
        if (Disabled(button))
            return;
        var form = FormOwner(button);
        if (form == null)
            return;
        if (IsSubmitButton(button))
        {
            if (button is HTMLInputElement { type: "image" } img)
            {
                // the selected coordinate: where the image was clicked (0, 0 from the keyboard / click())
                bool pointer = click is MouseEvent { detail: > 0 } me && me.isTrusted;
                img._selX = pointer ? Math.Floor(((MouseEvent)click).offsetX) : 0;
                img._selY = pointer ? Math.Floor(((MouseEvent)click).offsetY) : 0;
            }
            Submit(form, button, fromMethod: false);
        }
        else if (button is HTMLButtonElement { type: "reset" } || button is HTMLInputElement { type: "reset" })
            Reset(form);
    }

    /// <summary>Blink HTMLFormElement::SubmitImplicitly: Enter in a field. The default button (the first submit button in tree
    /// order) is clicked; with no submit button, a form with exactly one field that blocks implicit submission is submitted
    /// (<paramref name="fromTrigger"/>: the key came from such a field).</summary>
    internal static void SubmitImplicitly(HTMLFormElement form, bool fromTrigger)
    {
        int triggers = 0;
        bool seenDefault = false;
        foreach (var c in Listed(form, forElements: false))
        {
            if (!seenDefault && IsSubmitButton(c))
            {
                if (fromTrigger)
                    seenDefault = true;
                if (!Disabled(c))
                {
                    DOM.Input.KeyboardClick(c);
                    return;
                }
                if (fromTrigger)
                    return;   // the default button is disabled: no implicit submission
            }
            else if (BlocksImplicitSubmission(c))
                triggers++;
        }
        if (fromTrigger && triggers == 1)
            Submit(form, form, fromMethod: false);
    }

    // ── reset ───────────────────────────────────────────────────────────────────

    internal static void Reset(HTMLFormElement form)
    {
        if (_resetting.Contains(form))
            return;
        _resetting.Add(form);
        try
        {
            if (!form.dispatchEvent(new DomEvent("reset") { bubbles = true, cancelable = true, isTrusted = true }))
                return;
            foreach (var c in Listed(form, forElements: false))
                ResetControl(c);
        }
        finally { _resetting.Remove(form); }
    }
    private static readonly HashSet<HTMLFormElement> _resetting = new();

    /// <summary>The reset algorithm of one control: back to its default value / checkedness / selectedness.</summary>
    internal static void ResetControl(HTMLElement c)
    {
        switch (c)
        {
            case HTMLInputElement i:
                i._value = null;
                i._checked = null;
                i._userEdited = false;
                int n = i.value.Length;
                i._selStart = i._selEnd = n;
                i._textScroll = 0;
                DOM.OnFormStateChanged(i);
                break;
            case HTMLTextAreaElement t:
                t._value = null;
                t._userEdited = false;
                t._selStart = t._selEnd = t.value.Length;
                DOM.OnFormStateChanged(t);
                break;
            case HTMLSelectElement s:
                foreach (var o in s.options)
                {
                    o._selected = o.hasAttribute("selected");
                    o._dirty = false;
                }
                s.EnsureSelection();
                DOM.OnFormStateChanged(s);
                break;
            case HTMLOutputElement o:
                o.ResetValue();
                break;
        }
    }

    // ── constraint validation ───────────────────────────────────────────────────

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HTMLElement, string> _custom = new();
    internal static string CustomValidity(HTMLElement e) => _custom.TryGetValue(e, out var m) ? m : "";
    internal static void SetCustomValidity(HTMLElement e, string message)
    {
        if (string.IsNullOrEmpty(message))
            _custom.Remove(e);
        else
            _custom.AddOrUpdate(e, message);
        DOM.OnFormStateChanged(e);
    }

    /// <summary>A candidate for constraint validation (<c>willValidate</c>): a submittable element not barred (disabled,
    /// readonly, hidden / reset / button types, in a datalist).</summary>
    internal static bool WillValidate(HTMLElement e)
    {
        if (e is not (HTMLButtonElement or HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement))
            return false;
        if (Disabled(e) || InDatalist(e))
            return false;
        return e switch
        {
            HTMLInputElement i => !(i.type is "hidden" or "reset" or "button") && !(i.readOnly && ReadonlyApplies(i)),
            HTMLTextAreaElement t => !t.readOnly,
            HTMLButtonElement b => b.type == "submit",
            _ => true,
        };
    }

    private static bool ReadonlyApplies(HTMLInputElement i) => i.IsTextLike || i.type is "date" or "file";

    internal static ValidityState Validity(HTMLElement e)
    {
        string custom = CustomValidity(e);
        bool customError = custom.Length > 0;
        if (!WillValidate(e))
            return new ValidityState { customError = customError };
        switch (e)
        {
            case HTMLInputElement i:
                {
                    string t = i.type, v = i.value;
                    bool missing = false, type = false, pattern = false, longer = false, shorter = false, under = false, over = false, step = false;
                    bool required = i.required && !(i.readOnly && ReadonlyApplies(i));
                    if (t == "checkbox")
                        missing = required && !i.@checked;
                    else if (t == "radio")
                        missing = RadioGroup(i).Any(r => r.required) && !RadioGroup(i).Any(r => r.@checked);
                    else if (t is "file")
                        missing = required;
                    else if (i.IsTextLike || t is "date" or "color" or "range")
                        missing = required && v.Length == 0 && t is not ("range" or "color");
                    if (v.Length > 0)
                    {
                        if (t == "email")
                            type = !(i.hasAttribute("multiple") ? v.Split(',').All(p => ValidEmail(p.Trim(' ', '\t', '\n', '\f', '\r'))) : ValidEmail(v));
                        if (t == "url")
                            type = !URL.canParse(v);
                        if (i.IsTextLike && t != "number" && i.getAttribute("pattern") is string pat && PatternMismatch(pat, v, i.hasAttribute("multiple") && t == "email"))
                            pattern = true;
                        if (i._userEdited && i.IsTextLike && t != "number")
                        {
                            int len = v.Length;
                            if (i.maxLength >= 0 && len > i.maxLength)
                                longer = true;
                            if (i.minLength > 0 && len < i.minLength)
                                shorter = true;
                        }
                        if (t is "number" or "range")
                        {
                            double x = i.valueAsNumber;
                            if (!double.IsNaN(x))
                            {
                                double lo = i.MinValue, hi = i.MaxValue;
                                if (x < lo)
                                    under = true;
                                if (x > hi)
                                    over = true;
                                if (StepOf(i) is double st && st > 0)
                                {
                                    double q = (x - StepBase(i)) / st;
                                    if (Math.Abs(q - Math.Round(q)) > 1e-9 * Math.Max(1, Math.Abs(q)))
                                        step = true;
                                }
                            }
                        }
                    }
                    return new ValidityState { valueMissing = missing, typeMismatch = type, patternMismatch = pattern, tooLong = longer, tooShort = shorter, rangeUnderflow = under, rangeOverflow = over, stepMismatch = step, customError = customError };
                }
            case HTMLTextAreaElement ta:
                {
                    string v = ta.value;
                    bool longer = false, shorter = false;
                    if (ta._userEdited && v.Length > 0)
                    {
                        int len = v.Replace("\n", "\r\n").Length;   // the API value's line breaks count as CRLF pairs
                        if (ta.maxLength >= 0 && len > ta.maxLength)
                            longer = true;
                        if (ta.minLength > 0 && len < ta.minLength)
                            shorter = true;
                    }
                    return new ValidityState { valueMissing = ta.required && v.Length == 0, tooLong = longer, tooShort = shorter, customError = customError };
                }
            case HTMLSelectElement s:
                {
                    bool missing = false;
                    if (s.required)
                    {
                        var sel = s.options.Where(o => o.selected).ToList();
                        var ph = PlaceholderOption(s);
                        missing = sel.Count == 0 || (ph != null && sel.Count == 1 && sel[0] == ph);
                    }
                    return new ValidityState { valueMissing = missing, customError = customError };
                }
        }
        return new ValidityState { customError = customError };
    }

    private static HTMLOptionElement? PlaceholderOption(HTMLSelectElement s)
    {
        if (s.multiple || (int.TryParse(s.getAttribute("size"), out var sz) && sz > 1))
            return null;
        var first = s.options.FirstOrDefault();
        return first != null && first._parent == s && first.value.Length == 0 ? first : null;
    }

    private static IEnumerable<HTMLInputElement> RadioGroup(HTMLInputElement r)
    {
        var name = r.name;
        if (name.Length == 0)
        {
            yield return r;
            yield break;
        }
        var owner = FormOwner(r);
        var root = owner != null ? (Node)(owner._connected ? owner.getRootNode() : owner) : r.getRootNode();
        foreach (var n in DOM.Walk(root))
            if (n is HTMLInputElement o && o.type == "radio" && o.name == name && FormOwner(o) == owner)
                yield return o;
    }

    private static double? StepOf(HTMLInputElement i)
    {
        if (i.step == "any")
            return null;
        return i.StepValue;
    }

    private static double StepBase(HTMLInputElement i)
    {
        if (double.TryParse(i.min, NumberStyles.Float, CultureInfo.InvariantCulture, out var m))
            return m;
        if (double.TryParse(i.defaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        return 0;
    }

    private static readonly System.Text.RegularExpressions.Regex EmailRe = new(
        @"^[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool ValidEmail(string v) => EmailRe.IsMatch(v);

    private static bool PatternMismatch(string pattern, string v, bool multiple)
    {
        BdvEngine.Js.JsRegExp re;
        try
        {
            re = new BdvEngine.Js.JsRegExp("^(?:" + pattern + ")$", "v");
        }
        catch
        {
            try
            {
                re = new BdvEngine.Js.JsRegExp("^(?:" + pattern + ")$", "u");
            }
            catch { return false; }   // an invalid pattern is ignored (Chrome logs it)
        }
        return multiple ? v.Split(',').Any(p => !re.test(p)) : !re.test(v);
    }

    /// <summary>Chrome's (en-US) validation message for the first failing constraint.</summary>
    internal static string ValidationMessage(HTMLElement e)
    {
        if (!WillValidate(e))
            return "";
        var v = Validity(e);
        if (v.valid)
            return "";
        if (v.customError)
            return CustomValidity(e);
        if (v.valueMissing)
            return e switch
            {
                HTMLInputElement { type: "checkbox" } => "Please check this box if you want to proceed.",
                HTMLInputElement { type: "radio" } => "Please select one of these options.",
                HTMLInputElement { type: "file" } => "Please select a file.",
                HTMLSelectElement => "Please select an item in the list.",
                _ => "Please fill out this field.",
            };
        var i = e as HTMLInputElement;
        if (v.typeMismatch && i != null)
        {
            if (i.type == "url")
                return "Please enter a URL.";
            string s = i.value;
            int at = s.IndexOf('@');
            if (at < 0)
                return $"Please include an '@' in the email address. '{s}' is missing an '@'.";
            if (at == 0)
                return $"Please enter a part followed by '@'. '{s}' is incomplete.";
            if (at == s.Length - 1)
                return $"Please enter a part following '@'. '{s}' is incomplete.";
            string local = s[..at], domain = s[(at + 1)..];
            foreach (char c in local)
            if (!(char.IsAsciiLetterOrDigit(c) || ".!#$%&'*+/=?^_`{|}~-".Contains(c)))
                return $"A part followed by '@' should not contain the symbol '{c}'.";
            foreach (char c in domain)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
                return $"A part following '@' should not contain the symbol '{c}'.";
            return $"'.' is used at a wrong position in '{domain}'.";
        }
        if (v.patternMismatch)
            return "Please match the requested format.";
        if (v.tooLong && i != null)
            return $"Please shorten this text to {i.maxLength} characters or less (you are currently using {i.value.Length} characters).";
        if (v.tooLong && e is HTMLTextAreaElement ta1)
            return $"Please shorten this text to {ta1.maxLength} characters or less (you are currently using {ta1.value.Replace("\n", "\r\n").Length} characters).";
        if (v.tooShort)
        {
            int min = i?.minLength ?? ((HTMLTextAreaElement)e).minLength, len = i?.value.Length ?? ((HTMLTextAreaElement)e).value.Replace("\n", "\r\n").Length;
            return $"Please lengthen this text to {min} characters or more (you are currently using {len} character{(len == 1 ? "" : "s")}).";
        }
        if (v.rangeUnderflow && i != null)
            return $"Value must be greater than or equal to {Num(i.MinValue)}.";
        if (v.rangeOverflow && i != null)
            return $"Value must be less than or equal to {Num(i.MaxValue)}.";
        if (v.stepMismatch && i != null)
        {
            double st = i.StepValue, b = StepBase(i), x = i.valueAsNumber;
            double lo = b + Math.Floor((x - b) / st) * st, hi = lo + st;
            bool loOk = lo >= i.MinValue, hiOk = hi <= i.MaxValue;
            if (loOk && hiOk)
                return $"Please enter a valid value. The two nearest valid values are {Num(lo)} and {Num(hi)}.";
            return $"Please enter a valid value. The nearest valid value is {Num(loOk ? lo : hi)}.";
        }
        return "";
    }

    /// <summary><c>checkValidity()</c> of one control: an invalid candidate fires <c>invalid</c> (cancelable) and returns false.
    /// <paramref name="unhandled"/>: the invalid event was not cancelled.</summary>
    internal static bool CheckValidity(HTMLElement e, out bool unhandled)
    {
        unhandled = false;
        if (!WillValidate(e) || Validity(e).valid)
            return true;
        unhandled = e.dispatchEvent(new DomEvent("invalid") { cancelable = true, isTrusted = true });
        return false;
    }

    /// <summary><c>reportValidity()</c> of one control: <c>checkValidity()</c>, and an unhandled invalid control is focused
    /// (Chrome also shows its validation bubble, which the engine does not draw).</summary>
    internal static bool ReportValidity(HTMLElement e)
    {
        if (CheckValidity(e, out bool unhandled))
            return true;
        if (unhandled && e._connected && e.IsFocusable && !Disabled(e))
            ReportProblem(e);
        return false;
    }

    /// <summary>HTML "statically validate the constraints": <c>invalid</c> at every invalid control (tree order); the controls
    /// whose event was not cancelled.</summary>
    internal static bool StaticallyValidate(HTMLFormElement form, out List<HTMLElement> unhandled)
    {
        unhandled = new();
        var invalid = Listed(form, forElements: false).Where(c => WillValidate(c) && !Validity(c).valid).ToList();
        if (invalid.Count == 0)
            return true;
        foreach (var c in invalid)
            if (c._connected && c.dispatchEvent(new DomEvent("invalid") { cancelable = true, isTrusted = true }))
                unhandled.Add(c);
        return false;
    }

    /// <summary>HTML "interactively validate the constraints": as above, then the first unhandled invalid control that can be
    /// focused is focused (Chrome also shows its validation bubble, which the engine does not draw).</summary>
    internal static bool InteractivelyValidate(HTMLFormElement form)
    {
        if (StaticallyValidate(form, out var unhandled))
            return true;
        foreach (var c in unhandled)
            if (c._connected && c.IsFocusable && !Disabled(c))
            {
                ReportProblem(c);
                break;
            }
        return false;
    }

    internal static void ReportProblem(HTMLElement c)
    {
        c.scrollIntoViewIfNeeded(false);
        DOM.Input.Focus(c, fromPointer: false);
    }
}
