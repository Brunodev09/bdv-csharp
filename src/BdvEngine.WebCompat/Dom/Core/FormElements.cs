using System.Globalization;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

public sealed class HTMLButtonElement : HTMLElement
{
    internal HTMLButtonElement(Document d) : base(d, "button") { }
    public string type
    {
        get
        {
            var t = getAttribute("type")?.ToLowerInvariant();
            return t is "button" or "reset" ? t : "submit";
        }
        set => setAttribute("type", value);
    }
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public string value
    {
        get => getAttribute("value") ?? ""; set => setAttribute("value", value);
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public bool formNoValidate
    {
        get => hasAttribute("formnovalidate"); set => toggleAttribute("formnovalidate", value);
    }
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");
    internal override bool IsFocusable => !FormControls.Disabled(this);
    internal override bool IsDisabled => FormControls.Disabled(this);
    internal override int DefaultTabIndex => 0;
}

/// <summary><c>&lt;input&gt;</c>: text / number / password / search / range / checkbox / radio (value, checked, min, max,
/// step, selection). The engine edits text fields (caret, selection, typing, clipboard keys) and drags range thumbs,
/// firing <c>input</c> / <c>change</c> like Chrome.</summary>
public sealed class HTMLInputElement : HTMLElement
{
    internal HTMLInputElement(Document d) : base(d, "input") { }

    internal string? _value;            // dirty value (null = the value attribute)
    internal bool? _checked;            // dirty checkedness (null = the checked attribute)
    internal int _selStart, _selEnd;
    internal string _selDir = "none";
    internal float _textScroll;         // horizontal scroll of a text field (caret kept visible)
    internal bool _userEdited;          // the value was last changed by a user edit (tooLong / tooShort apply) [dom-fixes]
    internal double _selX, _selY;       // an image button's selected coordinate [dom-fixes]

    /// <summary><c>"text"</c> (default), <c>"number"</c>, <c>"range"</c>, <c>"checkbox"</c>, <c>"radio"</c>, <c>"password"</c>, …</summary>
    public string type
    {
        get
        {
            var t = getAttribute("type")?.ToLowerInvariant() ?? "text";
            return t is "text" or "number" or "range" or "checkbox" or "radio" or "password" or "search" or "email" or "url" or "tel"
                or "button" or "submit" or "reset" or "hidden" or "color" or "date" or "file" or "image" ? t : "text";
        }
        set => setAttribute("type", value);
    }

    internal bool IsTextLike => type is "text" or "number" or "password" or "search" or "email" or "url" or "tel";

    public string value
    {
        get
        {
            var t = type;
            if (t is "checkbox" or "radio")
                return getAttribute("value") ?? "on";
            var v = _value ?? getAttribute("value") ?? "";
            return Sanitize(v);
        }
        set
        {
            var t = type;
            if (t is "checkbox" or "radio")
            {
                setAttribute("value", value ?? "");
                return;
            }
            var nv = Sanitize(value ?? "");
            _userEdited = false;
            if (nv == _value)
                return;
            _value = nv;
            _selStart = _selEnd = nv.Length;
            DOM.OnFormStateChanged(this);
        }
    }

    public string defaultValue
    {
        get => getAttribute("value") ?? ""; set => setAttribute("value", value);
    }

    public double valueAsNumber
    {
        get => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
        set => this.value = double.IsNaN(value) ? "" : BdvEngine.Three.JsMath.NumberToString(value);
    }

    public bool @checked
    {
        get => _checked ?? hasAttribute("checked");
        set
        {
            if (@checked == value && _checked != null)
                return;
            _checked = value;
            if (value && type == "radio")
                UncheckGroup();
            DOM.OnFormStateChanged(this);
        }
    }
    public bool defaultChecked
    {
        get => hasAttribute("checked"); set => toggleAttribute("checked", value);
    }
    public bool indeterminate
    {
        get => _indeterminate; set
        {
            _indeterminate = value;
            DOM.OnFormStateChanged(this);
        }
    }
    private bool _indeterminate;

    public string min
    {
        get => getAttribute("min") ?? ""; set => setAttribute("min", value);
    }
    public string max
    {
        get => getAttribute("max") ?? ""; set => setAttribute("max", value);
    }
    public string step
    {
        get => getAttribute("step") ?? ""; set => setAttribute("step", value);
    }
    public string placeholder
    {
        get => getAttribute("placeholder") ?? ""; set => setAttribute("placeholder", value);
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public bool readOnly
    {
        get => hasAttribute("readonly"); set => toggleAttribute("readonly", value);
    }
    public bool required
    {
        get => hasAttribute("required"); set => toggleAttribute("required", value);
    }
    public int maxLength
    {
        get => int.TryParse(getAttribute("maxlength"), out var v) ? v : -1; set => setAttribute("maxlength", value.ToString(CultureInfo.InvariantCulture));
    }
    public int size
    {
        get => int.TryParse(getAttribute("size"), out var v) && v > 0 ? v : 20; set => setAttribute("size", value.ToString(CultureInfo.InvariantCulture));
    }
    public string autocomplete
    {
        get => getAttribute("autocomplete") ?? ""; set => setAttribute("autocomplete", value);
    }
    public int minLength
    {
        get => int.TryParse(getAttribute("minlength"), out var v) && v >= 0 ? v : -1; set => setAttribute("minlength", value.ToString(CultureInfo.InvariantCulture));
    }
    public string pattern
    {
        get => getAttribute("pattern") ?? ""; set => setAttribute("pattern", value);
    }
    public bool multiple
    {
        get => hasAttribute("multiple"); set => toggleAttribute("multiple", value);
    }
    public bool formNoValidate
    {
        get => hasAttribute("formnovalidate"); set => toggleAttribute("formnovalidate", value);
    }
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");

    public int? selectionStart
    {
        get => IsTextLike ? Math.Min(_selStart, value.Length) : null; set
        {
            if (value is int v)
                setSelectionRange(v, Math.Max(v, _selEnd));
        }
    }
    public int? selectionEnd
    {
        get => IsTextLike ? Math.Min(_selEnd, value.Length) : null; set
        {
            if (value is int v)
                setSelectionRange(Math.Min(_selStart, v), v);
        }
    }
    public string selectionDirection
    {
        get => _selDir; set => _selDir = value;
    }
    public void setSelectionRange(int start, int end, string direction = "none")
    {
        int n = value.Length;
        int a = Math.Clamp(start, 0, n), b = Math.Clamp(Math.Max(end, start), 0, n);
        if (a != _selStart || b != _selEnd)
        {
            InputDispatcher.FieldSelectEvent(this);
            _selVersion++;
        }   // [dom-text] (collapsed changes too, like Chrome)
        _selStart = a;
        _selEnd = b;
        _selDir = direction;
        DOM.OnFormStateChanged(this);
    }
    public void select()
    {
        if (_selStart != 0 || _selEnd != value.Length)
        {
            InputDispatcher.FieldSelectEvent(this);
            _selVersion++;
        }
        _selStart = 0;
        _selEnd = value.Length;
        DOM.OnFormStateChanged(this);
    }
    /// <summary>[dom-text] Bumped by every API selection change (select(), setSelectionRange, selectionStart / End).</summary>
    internal int _selVersion;
    public void setRangeText(string replacement)
    {
        var v = value;
        int s = Math.Min(_selStart, v.Length), e = Math.Min(_selEnd, v.Length);
        this.value = v[..s] + replacement + v[e..];
    }

    public void stepUp(int n = 1) => StepBy(n);
    public void stepDown(int n = 1) => StepBy(-n);
    private void StepBy(int n)
    {
        double st = StepValue, v = double.IsNaN(valueAsNumber) ? 0 : valueAsNumber;
        valueAsNumber = ClampToRange(v + n * st);
    }

    internal double MinValue => double.TryParse(min, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : type == "range" ? 0 : double.NegativeInfinity;
    internal double MaxValue => double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : type == "range" ? 100 : double.PositiveInfinity;
    internal double StepValue => step == "any" ? 0 : double.TryParse(step, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 1;

    internal double ClampToRange(double v)
    {
        double lo = MinValue, hi = MaxValue;
        if (hi < lo)
            hi = lo;
        double st = StepValue;
        if (st > 0)
        {
            double b = double.IsInfinity(lo) ? 0 : lo;
            v = b + Math.Round((v - b) / st) * st;
            // keep decimals of the step (0.05 → 2 places) to avoid 0.30000000000000004
            int dec = Decimals(st);
            v = Math.Round(v, Math.Min(15, dec + (double.IsInfinity(lo) ? 0 : Decimals(lo))));
        }
        if (v > hi && st > 0 && !double.IsInfinity(hi))
        {
            double b = double.IsInfinity(lo) ? 0 : lo;
            v = b + Math.Floor((hi - b) / st + 1e-9) * st;
        }
        return Math.Clamp(v, lo, Math.Max(lo, hi));
    }

    private static int Decimals(double d)
    {
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        int i = s.IndexOf('.');
        return i < 0 ? 0 : s.Length - i - 1;
    }

    private string Sanitize(string v)
    {
        switch (type)
        {
            case "text" or "search" or "password" or "tel":
                return v.Replace("\r", "").Replace("\n", "");
            case "number":
                return v.Length == 0 || double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? v : "";
            case "range":
                {
                    double d = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : (MinValue + MaxValue) / 2;
                    return BdvEngine.Three.JsMath.NumberToString(ClampToRange(d));
                }
            default:
                return v;
        }
    }

    private void UncheckGroup()
    {
        var nm = name;
        if (string.IsNullOrEmpty(nm))
            return;
        var root = getRootNode();
        foreach (var n in DOM.Walk(root))
            if (n is HTMLInputElement i && i != this && i.type == "radio" && i.name == nm && i.@checked)
            {
                i._checked = false;
                DOM.OnFormStateChanged(i);
            }
    }

    internal override bool IsFocusable => !FormControls.Disabled(this) && type != "hidden";
    internal override bool IsDisabled => FormControls.Disabled(this);
    internal override int DefaultTabIndex => 0;

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name is "type" or "value" or "checked" or "min" or "max" or "step" or "placeholder" or "disabled")
            DOM.OnFormStateChanged(this);
    }

    internal override void CopyStateTo(Element clone)
    {
        base.CopyStateTo(clone);
        if (clone is HTMLInputElement i)
        {
            i._value = _value;
            i._checked = _checked;
            i._userEdited = _userEdited;
        }
    }
}

public sealed class HTMLTextAreaElement : HTMLElement
{
    internal HTMLTextAreaElement(Document d) : base(d, "textarea") { }
    internal string? _value;
    internal int _selStart, _selEnd;
    internal bool _userEdited;          // [dom-fixes] tooLong / tooShort apply after a user edit
    public string value
    {
        get => _value ?? textContent ?? "";
        set
        {
            _value = (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            _userEdited = false;
            _selStart = _selEnd = _value.Length;
            DOM.OnFormStateChanged(this);
        }
    }
    public string type => "textarea";
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public bool required
    {
        get => hasAttribute("required"); set => toggleAttribute("required", value);
    }
    public int maxLength
    {
        get => int.TryParse(getAttribute("maxlength"), out var v) && v >= 0 ? v : -1; set => setAttribute("maxlength", value.ToString(CultureInfo.InvariantCulture));
    }
    public int minLength
    {
        get => int.TryParse(getAttribute("minlength"), out var v) && v >= 0 ? v : -1; set => setAttribute("minlength", value.ToString(CultureInfo.InvariantCulture));
    }
    public int textLength => value.Length;
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");

    public string defaultValue
    {
        get => textContent ?? ""; set => textContent = value;
    }
    public string placeholder
    {
        get => getAttribute("placeholder") ?? ""; set => setAttribute("placeholder", value);
    }
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public bool readOnly
    {
        get => hasAttribute("readonly"); set => toggleAttribute("readonly", value);
    }
    public int rows
    {
        get => int.TryParse(getAttribute("rows"), out var v) && v > 0 ? v : 2; set => setAttribute("rows", value.ToString(CultureInfo.InvariantCulture));
    }
    public int cols
    {
        get => int.TryParse(getAttribute("cols"), out var v) && v > 0 ? v : 20; set => setAttribute("cols", value.ToString(CultureInfo.InvariantCulture));
    }
    public int selectionStart
    {
        get => Math.Min(_selStart, value.Length); set => setSelectionRange(value, Math.Max(value, _selEnd));
    }
    public int selectionEnd
    {
        get => Math.Min(_selEnd, value.Length); set => setSelectionRange(Math.Min(_selStart, value), value);
    }
    public void setSelectionRange(int start, int end, string direction = "none")
    {
        int n = value.Length, a = Math.Clamp(start, 0, n), b = Math.Clamp(end, a, n);
        if (a != _selStart || b != _selEnd)
        {
            InputDispatcher.FieldSelectEvent(this);
            _selVersion++;
        }   // [dom-text]
        _selStart = a;
        _selEnd = b;
        DOM.OnFormStateChanged(this);
    }
    public void select()
    {
        if (_selStart != 0 || _selEnd != value.Length)
        {
            InputDispatcher.FieldSelectEvent(this);
            _selVersion++;
        }
        _selStart = 0;
        _selEnd = value.Length;
        DOM.OnFormStateChanged(this);
    }
    /// <summary>[dom-text] Bumped by every API selection change (select(), setSelectionRange, selectionStart / End).</summary>
    internal int _selVersion;
    internal override bool IsFocusable => !FormControls.Disabled(this);
    internal override bool IsDisabled => FormControls.Disabled(this);
    internal override int DefaultTabIndex => 0;
}

/// <summary><c>&lt;select&gt;</c>: <c>value</c>, <c>selectedIndex</c>, <c>options</c>; clicking opens a dropdown list.</summary>
public sealed class HTMLSelectElement : HTMLElement
{
    internal HTMLSelectElement(Document d) : base(d, "select") { }

    /// <summary>The option elements (including those inside <c>&lt;optgroup&gt;</c>).</summary>
    public List<HTMLOptionElement> options
    {
        get
        {
            var l = new List<HTMLOptionElement>();
            for (var n = _first; n != null; n = n._next)
            {
                if (n is HTMLOptionElement o)
                    l.Add(o);
                else if (n is HTMLElement g && g._local == "optgroup")
                    for (var m = g._first; m != null; m = m._next)
                    if (m is HTMLOptionElement o2)
                        l.Add(o2);
            }
            return l;
        }
    }

    public int length => options.Count;

    public int selectedIndex
    {
        get
        {
            var os = options;
            for (int i = 0; i < os.Count; i++)
            if (os[i].selected)
                return i;
            return -1;
        }
        set
        {
            var os = options;
            for (int i = 0; i < os.Count; i++)
                os[i].SetSelectedness(i == value);
            DOM.OnFormStateChanged(this);
        }
    }

    public string value
    {
        get
        {
            var os = options;
            int i = selectedIndex;
            return i >= 0 ? os[i].value : "";
        }
        set
        {
            var os = options;
            int k = os.FindIndex(o => o.value == value);
            for (int i = 0; i < os.Count; i++)
                os[i].SetSelectedness(i == k);
            DOM.OnFormStateChanged(this);
        }
    }

    public HTMLOptionElement? selectedOptions => selectedIndex >= 0 ? options[selectedIndex] : null;
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public bool multiple
    {
        get => hasAttribute("multiple"); set => toggleAttribute("multiple", value);
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public bool required
    {
        get => hasAttribute("required"); set => toggleAttribute("required", value);
    }
    public string type => multiple ? "select-multiple" : "select-one";
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");
    public HTMLOptionElement? item(int i)
    {
        var os = options;
        return i >= 0 && i < os.Count ? os[i] : null;
    }
    public void add(HTMLOptionElement option, object? before = null)
    {
        if (before is HTMLElement b && b._parent == this)
            insertBefore(option, b);
        else if (before is int idx && item(idx) is { } bi)
            insertBefore(option, bi);
        else
            appendChild(option);
    }
    public void remove(int index)
    {
        item(index)?.remove();
    }

    internal override bool IsFocusable => !FormControls.Disabled(this);
    internal override bool IsDisabled => FormControls.Disabled(this);
    internal override int DefaultTabIndex => 0;

    /// <summary>Selectedness algorithm: when no option is selected, the first non-disabled one is.</summary>
    internal void EnsureSelection()
    {
        if (multiple)
            return;
        var os = options;
        bool any = false;
        foreach (var o in os)
        if (o._selected)
        {
            if (any)
                o._selected = false;
            any = true;
        }
        if (!any)
            foreach (var o in os)
            if (!o.disabled)
            {
                o._selected = true;
                break;
            }
    }

    internal override void OnChildListChanged()
    {
        EnsureSelection();
        DOM.OnFormStateChanged(this);
    }
}

public sealed class HTMLOptionElement : HTMLElement
{
    internal HTMLOptionElement(Document d) : base(d, "option") { }
    /// <summary>JS <c>new Option(text?, value?, defaultSelected?, selected?)</c>: an <c>&lt;option&gt;</c> of the document, not
    /// yet attached (the HTML standard's Option constructor steps).</summary>
    public HTMLOptionElement() : this(DOM.document) { }
    public HTMLOptionElement(string? text, string? value = null, bool defaultSelected = false, bool selected = false) : this(DOM.document)
    {
        if (!string.IsNullOrEmpty(text))
            textContent = text;
        if (value != null)
            setAttribute("value", value);
        if (defaultSelected)
            setAttribute("selected", "");
        _selected = selected;
        if (selected)
            _dirty = true;
    }
    internal bool _selected, _dirty;
    public string value
    {
        get => getAttribute("value") ?? text; set => setAttribute("value", value);
    }
    /// <summary>The option's text with white space collapsed.</summary>
    public string text
    {
        get => string.Join(' ', (textContent ?? "").Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries));
        set => textContent = value;
    }
    public string label
    {
        get => getAttribute("label") ?? text; set => setAttribute("label", value);
    }
    public bool selected
    {
        get
        {
            Select?.EnsureSelection();
            return _selected;
        }
        set
        {
            _dirty = true;
            if (value && Select is { multiple: false } s)
            foreach (var o in s.options)
                o._selected = false;
            _selected = value;
            if (Select != null)
                DOM.OnFormStateChanged(Select);
        }
    }
    public bool defaultSelected
    {
        get => hasAttribute("selected"); set => toggleAttribute("selected", value);
    }
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public int index
    {
        get
        {
            var s = Select;
            return s == null ? 0 : s.options.IndexOf(this);
        }
    }
    public HTMLFormElement? form => Select is { } s ? FormControls.FormOwner(s) : null;
    internal HTMLSelectElement? Select => _parent as HTMLSelectElement ?? (_parent as HTMLElement)?._parent as HTMLSelectElement;
    internal void SetSelectedness(bool on)
    {
        _selected = on;
        _dirty = true;
    }

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name == "selected" && !_dirty)
        {
            if (newValue != null && Select is { multiple: false } s)
            foreach (var o in s.options)
                o._selected = false;
            _selected = newValue != null;
        }
    }
}

/// <summary><c>&lt;form&gt;</c>: submission (a submit button's click, Enter in a field — implicit submission —,
/// <c>requestSubmit()</c>, <c>submit()</c>), <c>reset()</c> + reset buttons, <c>elements</c>, constraint validation, like
/// Chrome. The engine has no page navigation: a submission nobody cancelled ends in <see cref="onnavigate"/>.</summary>
public sealed class HTMLFormElement : HTMLElement
{
    internal HTMLFormElement(Document d) : base(d, "form") { }

    /// <summary>Where a submission that was not cancelled goes (the browser would navigate to the form's action): the form,
    /// its submitter (null: none) and the entry list. Default: nothing.</summary>
    public static Action<HTMLFormElement, HTMLElement?, FormData>? onnavigate;

    /// <summary><c>form.submit()</c>: submits without validation and without a <c>submit</c> event (<c>formdata</c> fires).</summary>
    public void submit() => FormControls.Submit(this, this, fromMethod: true);
    /// <summary><c>form.requestSubmit(submitter?)</c>: like clicking <paramref name="submitter"/> (a submit button of this form)
    /// — validation, then a cancelable <c>submit</c> event.</summary>
    public void requestSubmit(HTMLElement? submitter = null)
    {
        if (submitter != null)
        {
            if (!FormControls.IsSubmitButton(submitter))
                throw new BdvEngine.Js.JsError.TypeError("Failed to execute 'requestSubmit' on 'HTMLFormElement': The specified element is not a submit button.");
            if (FormControls.FormOwner(submitter) != this)
                throw new DOMException("Failed to execute 'requestSubmit' on 'HTMLFormElement': The specified element is not owned by this form element.", "NotFoundError");
        }
        FormControls.Submit(this, submitter ?? this, fromMethod: false);
    }
    /// <summary><c>form.reset()</c>: a cancelable <c>reset</c> event, then every control back to its default.</summary>
    public void reset() => FormControls.Reset(this);
    public bool checkValidity() => FormControls.StaticallyValidate(this, out _);
    public bool reportValidity() => FormControls.InteractivelyValidate(this);

    /// <summary>The form's listed controls (live).</summary>
    public HTMLFormControlsCollection elements => _elements ??= new HTMLFormControlsCollection(this);
    private HTMLFormControlsCollection? _elements;
    public int length => elements.length;
    public HTMLElement this[int i] => elements[i];
    /// <summary><c>form[name]</c>: the control (or RadioNodeList) with that id / name.</summary>
    public object? this[string name] => elements.namedItem(name);

    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public string action
    {
        get
        {
            var a = getAttribute("action");
            return string.IsNullOrEmpty(a) ? DOM.window.location.href : URL.canParse(a, DOM.window.location.href) ? new URL(a, DOM.window.location.href).href : a;
        }
        set => setAttribute("action", value);
    }
    public string method
    {
        get => getAttribute("method")?.ToLowerInvariant() switch { "post" => "post", "dialog" => "dialog", _ => "get" }; set => setAttribute("method", value);
    }
    public string enctype
    {
        get => getAttribute("enctype")?.ToLowerInvariant() switch { "multipart/form-data" => "multipart/form-data", "text/plain" => "text/plain", _ => "application/x-www-form-urlencoded" };
        set => setAttribute("enctype", value);
    }
    public string target
    {
        get => getAttribute("target") ?? ""; set => setAttribute("target", value);
    }
    public string autocomplete
    {
        get => getAttribute("autocomplete")?.ToLowerInvariant() == "off" ? "off" : "on"; set => setAttribute("autocomplete", value);
    }
    public bool noValidate
    {
        get => hasAttribute("novalidate"); set => toggleAttribute("novalidate", value);
    }
}

/// <summary><c>&lt;fieldset&gt;</c>: <c>disabled</c> disables its controls (except those in its first <c>&lt;legend&gt;</c>).</summary>
public sealed class HTMLFieldSetElement : HTMLElement
{
    internal HTMLFieldSetElement(Document d) : base(d, "fieldset") { }
    public bool disabled
    {
        get => hasAttribute("disabled"); set => toggleAttribute("disabled", value);
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public string type => "fieldset";
    /// <summary>The listed elements inside it.</summary>
    public List<HTMLElement> elements => DOM.Walk(this).Skip(1).OfType<HTMLElement>().Where(FormControls.IsListed).ToList();
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");
    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name == "disabled")
            foreach (var n in DOM.Walk(this))
            if (n is Element e && n != this && FormControls.IsListed(e))
                DOM.OnFormStateChanged(e);
    }
}

/// <summary><c>&lt;legend&gt;</c>: <c>form</c> is its fieldset's.</summary>
public sealed class HTMLLegendElement : HTMLElement
{
    internal HTMLLegendElement(Document d) : base(d, "legend") { }
    public HTMLFormElement? form => _parent is HTMLFieldSetElement f ? f.form : null;
}

/// <summary><c>&lt;output&gt;</c>: <c>value</c> (its text), <c>defaultValue</c> (restored by a form reset).</summary>
public sealed class HTMLOutputElement : HTMLElement
{
    internal HTMLOutputElement(Document d) : base(d, "output") { }
    private string? _default;   // the default value override (null = the text content)
    public string value
    {
        get => textContent ?? "";
        set
        {
            _default ??= textContent ?? "";
            textContent = value;
        }
    }
    public string defaultValue
    {
        get => _default ?? textContent ?? "";
        set
        {
            if (_default == null)
                textContent = value;
            else
                _default = value;
        }
    }
    public string name
    {
        get => getAttribute("name") ?? ""; set => setAttribute("name", value);
    }
    public string htmlFor
    {
        get => getAttribute("for") ?? ""; set => setAttribute("for", value);
    }
    public string type => "output";
    // form association + constraint validation [dom-fixes]
    public HTMLFormElement? form => FormControls.FormOwner(this);
    public bool willValidate => FormControls.WillValidate(this);
    public ValidityState validity => FormControls.Validity(this);
    public string validationMessage => FormControls.ValidationMessage(this);
    public bool checkValidity() => FormControls.CheckValidity(this, out _);
    public bool reportValidity() => FormControls.ReportValidity(this);
    public void setCustomValidity(string error) => FormControls.SetCustomValidity(this, error ?? "");
    internal void ResetValue()
    {
        var d = defaultValue;
        _default = null;
        textContent = d;
    }
}
