using System.Globalization;
using System.Runtime.CompilerServices;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary><c>&lt;img&gt;</c>. <c>src</c> takes <c>canvas.toDataURL()</c> results (a cheap registry handle — the canvas
/// pixels at that moment), real <c>data:</c> URLs (PNG / JPEG / GIF / BMP base64, SVG text) and file paths. Loading is
/// synchronous; <c>load</c> / <c>error</c> fire on the next tick, like a cached image in the browser.</summary>
public sealed class HTMLImageElement : HTMLElement, ICanvasImageSource
{
    internal HTMLImageElement(Document d) : base(d, "img") { }
    /// <summary>JS <c>new Image()</c> / <c>new Image(width, height)</c> (an <c>&lt;img&gt;</c> of the document, not yet attached).</summary>
    public HTMLImageElement() : this(DOM.document) { }
    public HTMLImageElement(double width, double? height = null) : this(DOM.document)
    {
        this.width = (int)width;
        if (height is double h)
            this.height = (int)h;
    }
    internal Paint.ImageResource? _res;
    private string _src = "";

    public string src
    {
        get => _src;
        set
        {
            value ??= "";
            if (DOM.AttributeFilter != null && _connected)
                value = DOM.FilterAttr(this, "src", value);   // [content filters]
            if (value == _src && _res != null)
                return;
            _src = value;
            SetAttrRawSilently("src", value);
            Load();
        }
    }

    private bool _settingSrc;
    private void SetAttrRawSilently(string name, string v)
    {
        _settingSrc = true;
        try
        {
            setAttribute(name, v);
        }
        finally { _settingSrc = false; }
    }

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (name == "src" && !_settingSrc)
        {
            _src = newValue ?? "";
            Load();
        }
        if (name is "width" or "height")
            DOM.OnFormStateChanged(this);
    }

    private void Load()
    {
        var old = _res;
        _res = string.IsNullOrEmpty(_src) ? null : Paint.ImageRegistry.Resolve(_src, OwnerDocOrSelf());
        DOM.OnReplacedContentChanged(this, old?.Width != _res?.Width || old?.Height != _res?.Height);
        if (!string.IsNullOrEmpty(_src))
        {
            bool ok = _res is { Failed: false };
            DOM.Timers.Queue(() => dispatchEvent(new DomEvent(ok ? "load" : "error")));
        }
    }

    public string alt
    {
        get => getAttribute("alt") ?? ""; set => setAttribute("alt", value);
    }
    public string currentSrc => _res != null ? _src : "";
    public bool complete => true;
    public int naturalWidth => _res is { Failed: false } r ? r.Width : 0;
    public int naturalHeight => _res is { Failed: false } r ? r.Height : 0;
    /// <summary>The <c>width</c> attribute, else the rendered width (natural width when not rendered).</summary>
    public int width
    {
        get => int.TryParse(getAttribute("width"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? w : (int)(_box != null ? Layout.Geometry.ContentSize(this).w : naturalWidth);
        set => setAttribute("width", value.ToString(CultureInfo.InvariantCulture));
    }
    public int height
    {
        get => int.TryParse(getAttribute("height"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : (int)(_box != null ? Layout.Geometry.ContentSize(this).h : naturalHeight);
        set => setAttribute("height", value.ToString(CultureInfo.InvariantCulture));
    }
    public string crossOrigin
    {
        get => getAttribute("crossorigin") ?? ""; set => setAttribute("crossorigin", value);
    }
    public string loading
    {
        get => getAttribute("loading") ?? "eager"; set => setAttribute("loading", value);
    }
    public string decoding
    {
        get => getAttribute("decoding") ?? "auto"; set => setAttribute("decoding", value);
    }
    public Task decode() => Task.CompletedTask;
    internal override bool DefaultDraggable => true;

    /// <summary>The pixels this image shows (a canvas snapshot / decoded file), or null when empty / broken.</summary>
    internal Canvas2D? Pixels => _res is { Failed: false } r ? r.CanvasFor(r.Width, r.Height) : null;

    // drawImage(img): not loaded / broken draws nothing
    (int width, int height) ICanvasImageSource.ImageSize
        => Pixels is { } pixels ? (pixels.Width, pixels.Height) : (0, 0);
    Canvas2D? ICanvasImageSource.CurrentPixels() => Pixels;
    Canvas2D? ICanvasImageSource.GpuSource(Canvas2D target) => Pixels;

    internal override void CopyStateTo(Element clone)
    {
        base.CopyStateTo(clone);
        if (clone is HTMLImageElement i)
        {
            i._src = _src;
            i._res = _res;
        }
    }
}

/// <summary><c>&lt;canvas&gt;</c> element of the DOM, wrapping a <see cref="BdvEngine.Canvas2D"/> (the HTML canvas 2D API).
/// Any Canvas2D can be used as a node (<c>el.appendChild(canvas)</c> — implicit conversion); repaints show on the next
/// frame. <c>getContext('2d')</c> returns the Canvas2D.</summary>
public sealed partial class HTMLCanvasElement : HTMLElement, ICanvasImageSource
{
    private static readonly ConditionalWeakTable<Canvas2D, HTMLCanvasElement> _map = new();
    internal readonly Canvas2D _canvas;
    /// <summary>[web] The GPU drawing surface this element shows instead of a Canvas2D (a WebGL renderer's window canvas
    /// under <c>BdvEngine.Web.WebApp</c>); <see cref="_canvas"/> is then an empty placeholder whose content version is
    /// bumped when the surface's texture changes.</summary>
    internal ICanvasSurface? _surface;
    private int _surfW, _surfH;

    /// <summary>[web] A canvas element standing for a GPU surface (drawing buffer <paramref name="width"/>×<paramref name="height"/>).</summary>
    internal static HTMLCanvasElement ForSurface(ICanvasSurface surface, int width, int height)
        => new(DOM.document, new Canvas2D(0, 0))
        {
            _surface = surface,
            _surfW = Math.Max(0, width),
            _surfH = Math.Max(0, height)
        };

    /// <summary>True when this canvas shows a WebGL renderer's drawing buffer (the page's 3D view), not a 2D canvas (nor a
    /// [dom-gpu] GPU canvas: <see cref="getGpuContext"/>, an element like any other).</summary>
    public bool isWebGLSurface => _surface != null && _surface is not GpuCanvasContext;

    /// <summary>[web] The surface's texture was (re)allocated: repaint the element.</summary>
    internal void SurfaceChanged()
    {
        if (_surface != null)
            _canvas.width = 0;
    }

    internal HTMLCanvasElement(Document d, Canvas2D canvas) : base(d, "canvas")
    {
        _canvas = canvas;
        lock (_map)
            _map.AddOrUpdate(canvas, this);
    }

    /// <summary>The DOM element of a canvas (created on first use).</summary>
    public static HTMLCanvasElement For(Canvas2D canvas)
    {
        lock (_map)
        {
            if (_map.TryGetValue(canvas, out var e))
                return e;
        }
        return new HTMLCanvasElement(DOM.document, canvas);
    }

    /// <summary>The canvas (its 2D API is the canvas itself).</summary>
    public Canvas2D canvas => _canvas;
    public int width
    {
        get => _surface != null ? _surfW : _canvas.width;
        set
        {
            Reflect("width", value);
            if (_surface != null)
            {
                value = Math.Max(0, value);
                if (value != _surfW)
                {
                    _surfW = value;
                    _surface.Resized(_surfW, _surfH);
                    DOM.OnReplacedContentChanged(this, true);
                }
                return;
            }
            _canvas.width = value;
            DOM.OnReplacedContentChanged(this, true);
        }
    }
    public int height
    {
        get => _surface != null ? _surfH : _canvas.height;
        set
        {
            Reflect("height", value);
            if (_surface != null)
            {
                value = Math.Max(0, value);
                if (value != _surfH)
                {
                    _surfH = value;
                    _surface.Resized(_surfW, _surfH);
                    DOM.OnReplacedContentChanged(this, true);
                }
                return;
            }
            _canvas.height = value;
            DOM.OnReplacedContentChanged(this, true);
        }
    }
    public Canvas2D getContext(string contextId = "2d", object? options = null)
    {
        _canvas.ChooseRasterMode(options, offscreen: false);
        return _canvas;
    }
    /// <summary>A PNG snapshot handle of the pixels (a WebGL surface: its drawing buffer now, like
    /// <c>preserveDrawingBuffer: true</c>).</summary>
    public string toDataURL(string type = "image/png", double quality = 0.92) => (SurfacePixels() ?? _canvas).toDataURL(type, quality);
    public void toBlob(Action<Blob?> callback, string type = "image/png", double quality = 0.92) => (SurfacePixels() ?? _canvas).toBlob(callback, type, quality);
    /// <summary>[web] The surface's drawing buffer as a Canvas2D (read back now), or null for a 2D canvas.</summary>
    internal Canvas2D? SurfacePixels() => _surface?.Snapshot(_surfW, _surfH);

    // drawImage(canvasElement): a GPU / WebGL surface draws its drawing buffer (read back; the GPU path does not sample
    // it)
    (int width, int height) ICanvasImageSource.ImageSize
        => _surface != null ? (width, height) : (_canvas.Width, _canvas.Height);
    Canvas2D? ICanvasImageSource.CurrentPixels() => SurfacePixels() ?? _canvas;
    Canvas2D? ICanvasImageSource.GpuSource(Canvas2D target) =>
        _surface == null && !ReferenceEquals(_canvas, target) ? _canvas : null;
    Canvas2D? ICanvasImageSource.ElementCanvas => canvas;

    // [dom-gpu] the width / height IDL attributes reflect to the content attributes, like Chrome (outerHTML,
    // canvas[width] selectors); the reflected write does not resize a second time
    private bool _reflecting;
    private void Reflect(string name, int v)
    {
        if (_reflecting)
            return;
        _reflecting = true;
        try
        {
            setAttribute(name, Math.Max(0, v).ToString(CultureInfo.InvariantCulture));
        }
        finally { _reflecting = false; }
    }

    internal override void OnAttributeChanged(string name, string? oldValue, string? newValue)
    {
        base.OnAttributeChanged(name, oldValue, newValue);
        if (_reflecting)
            return;
        if (name is "width" or "height" && newValue == null)
            newValue = name == "width" ? "300" : "150";   // removed: the default size
        if (name is "width" or "height" && int.TryParse(newValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0)
        {
            if (_surface != null)
            {
                _reflecting = true;
                try
                {
                    if (name == "width")
                        width = v;
                    else
                        height = v;
                }
                finally { _reflecting = false; }
                return;
            }
            if (name == "width" && _canvas.width != v)
                _canvas.width = v;
            if (name == "height" && _canvas.height != v)
                _canvas.height = v;
            DOM.OnReplacedContentChanged(this, true);
        }
    }

    public static implicit operator Canvas2D(HTMLCanvasElement e) => e._canvas;
    internal override Node CloneSelf(Document doc) => new HTMLCanvasElement(doc, new Canvas2D(width, height));
}

/// <summary>Minimal <c>Blob</c> (what <c>canvas.toBlob</c> hands out): PNG bytes and the type.</summary>
public sealed class Blob
{
    public readonly byte[] bytes;
    public string type
    {
        get;
    }
    public long size => bytes.Length;
    public Blob(byte[] bytes, string type = "")
    {
        this.bytes = bytes;
        this.type = type;
    }

    /// <summary>JS <c>new Blob(parts, { type })</c>: parts are strings (UTF-8), other Blobs, typed arrays / ArrayBuffers
    /// (tsnet: the typed array owning the storage; views and subarrays copy just their bytes), Uint8ClampedArrays and
    /// byte arrays, concatenated in order. <c>type</c> is lower-cased (File API: invalid when not printable ASCII → "").</summary>
    public Blob(IEnumerable<object?>? parts, object? options = null)
    {
        using var ms = new MemoryStream();
        if (parts != null)
            foreach (var p in parts)
            {
                switch (p)
                {
                    case null:
                        break;
                    case string str:
                        {
                            var b = System.Text.Encoding.UTF8.GetBytes(str);
                            ms.Write(b, 0, b.Length);
                            break;
                        }
                    case Blob blob:
                        ms.Write(blob.bytes, 0, blob.bytes.Length);
                        break;
                    case byte[] raw:
                        ms.Write(raw, 0, raw.Length);
                        break;
                    case BdvEngine.Uint8ClampedArray c:
                        ms.Write(c.Bytes, 0, c.Bytes.Length);
                        break;
                    case BdvEngine.Three.TypedArray ta:
                        {
                            var (store, offset, n) = BdvEngine.Three.TypedArray.StorageOf(ta);
                            var tmp = new byte[n];
                            Buffer.BlockCopy(store, offset, tmp, 0, n);
                            ms.Write(tmp, 0, n);
                            break;
                        }
                    default:
                        {
                            var b = System.Text.Encoding.UTF8.GetBytes(BdvEngine.Js.Js.ToStr(p));
                            ms.Write(b, 0, b.Length);
                            break;
                        }
                }
            }
        bytes = ms.ToArray();
        var t = EventInitReader.Get(options, "type") is { } tv ? BdvEngine.Js.Js.ToStr(tv) : "";
        type = t.All(ch => ch >= 0x20 && ch <= 0x7E) ? t.ToLowerInvariant() : "";
    }

    /// <summary>JS <c>blob.slice(start, end, type)</c>.</summary>
    public Blob slice(double start = 0, double end = double.NaN, string type = "")
    {
        int n = bytes.Length;
        int Rel(double v)
        {
            double d = double.IsNaN(v) ? 0 : Math.Truncate(v);
            return (int)(d < 0 ? Math.Max(n + d, 0) : Math.Min(d, n));
        }
        int a = Rel(start), b = double.IsNaN(end) ? n : Rel(end);
        return new Blob(bytes[a..Math.Max(a, b)], type);
    }
    public Task<byte[]> arrayBuffer() => Task.FromResult(bytes);
    public Task<string> text() => Task.FromResult(System.Text.Encoding.UTF8.GetString(bytes));
}
