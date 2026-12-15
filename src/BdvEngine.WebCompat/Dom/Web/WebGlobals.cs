using BdvEngine.Js;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>The size of one box fragment in <see cref="ResizeObserverEntry"/> (<c>inlineSize</c> = width,
/// <c>blockSize</c> = height in horizontal writing mode).</summary>
public sealed class ResizeObserverSize
{
    public double inlineSize
    {
        get;
    }
    public double blockSize
    {
        get;
    }
    public ResizeObserverSize(double inlineSize, double blockSize)
    {
        this.inlineSize = inlineSize;
        this.blockSize = blockSize;
    }
}

/// <summary>One observation delivered to a <see cref="ResizeObserver"/> callback.</summary>
public sealed class ResizeObserverEntry
{
    public Element target
    {
        get;
    }
    /// <summary>The content box (x / y = padding-left / padding-top), like the browser.</summary>
    public DOMRect contentRect
    {
        get;
    }
    public JsArray<ResizeObserverSize> contentBoxSize
    {
        get;
    }
    public JsArray<ResizeObserverSize> borderBoxSize
    {
        get;
    }
    public JsArray<ResizeObserverSize> devicePixelContentBoxSize
    {
        get;
    }
    internal ResizeObserverEntry(Element t, DOMRect cr, ResizeObserverSize content, ResizeObserverSize border, ResizeObserverSize device)
    {
        target = t;
        contentRect = cr;
        contentBoxSize = JsArray<ResizeObserverSize>.Of(content);
        borderBoxSize = JsArray<ResizeObserverSize>.Of(border);
        devicePixelContentBoxSize = JsArray<ResizeObserverSize>.Of(device);
    }
}

/// <summary>
/// <c>ResizeObserver</c>: after each DOM frame's layout, every observed element whose observed box (content-box by default,
/// <c>{ box: 'border-box' }</c> / <c>'device-pixel-content-box'</c>) changed size is reported, once per frame, in
/// observation order; the first report comes on the frame after <c>observe()</c> (for any size other than 0×0, like the
/// spec's initial 0×0 last size). Callbacks that change sizes again are re-run up to 4 times in the same frame (the
/// browser's depth loop, simplified: deeper-level rules are not tracked).
/// </summary>
public sealed class ResizeObserver
{
    private sealed class Obs
    {
        public Element Target = null!; public string Box = "content-box"; public double W, H;
    }
    private static readonly List<ResizeObserver> _all = new();
    private readonly Action<JsArray<ResizeObserverEntry>, ResizeObserver> _cb;
    private readonly List<Obs> _obs = new();

    public ResizeObserver(Action<JsArray<ResizeObserverEntry>, ResizeObserver> callback)
    {
        _cb = callback;
    }
    public ResizeObserver(Action<JsArray<ResizeObserverEntry>> callback)
    {
        _cb = (e, _) => callback(e);
    }
    public ResizeObserver(Action callback)
    {
        _cb = (_, _) => callback();
    }

    public void observe(Element target, object? options = null)
    {
        var box = EventInitReader.Get(options, "box") as string ?? "content-box";
        _obs.RemoveAll(o => o.Target == target);
        _obs.Add(new Obs { Target = target, Box = box });
        if (!_all.Contains(this))
            _all.Add(this);
        DOM.EnsureHooked();
    }
    public void unobserve(Element target)
    {
        _obs.RemoveAll(o => o.Target == target);
        if (_obs.Count == 0)
            _all.Remove(this);
    }
    public void disconnect()
    {
        _obs.Clear();
        _all.Remove(this);
    }

    /// <summary>Gather and broadcast active observations (called by the DOM tick after animations).</summary>
    internal static void Deliver(Document doc)
    {
        if (_all.Count == 0)
            return;
        for (int depth = 0; depth < 4; depth++)
        {
            Layout.LayoutEngine.Flush(doc);
            bool any = false;
            foreach (var ro in _all.ToArray())
            {
                JsArray<ResizeObserverEntry>? entries = null;
                foreach (var o in ro._obs)
                {
                    var (cw, ch, bw, bh, px, py) = Measure(o.Target);
                    double w = o.Box == "border-box" ? bw : cw, h = o.Box == "border-box" ? bh : ch;
                    if (o.Box == "device-pixel-content-box")
                    {
                        w = Math.Round(cw * DOM.DevicePixelRatio);
                        h = Math.Round(ch * DOM.DevicePixelRatio);
                    }
                    if (w == o.W && h == o.H)
                        continue;
                    o.W = w;
                    o.H = h;
                    entries ??= new JsArray<ResizeObserverEntry>();
                    entries.push(new ResizeObserverEntry(o.Target, new DOMRect(px, py, cw, ch), new ResizeObserverSize(cw, ch), new ResizeObserverSize(bw, bh),
                        new ResizeObserverSize(Math.Round(cw * DOM.DevicePixelRatio), Math.Round(ch * DOM.DevicePixelRatio))));
                }
                if (entries == null)
                    continue;
                any = true;
                try
                {
                    ro._cb(entries, ro);
                }
                catch (Exception e) { DOM.ReportListenerError("ResizeObserver", e); }
                JsEventLoop.RunMicrotasks();
            }
            if (!any)
                return;
        }
    }

    private static (double cw, double ch, double bw, double bh, double px, double py) Measure(Element e)
    {
        var b = e._connected ? Layout.Geometry.RenderedBox(e) : null;
        if (b == null || !b.Rendered)
            return (0, 0, 0, 0, 0, 0);
        return (b.ContentW, b.ContentH, b.W, b.H, b.PadL, b.PadT);
    }
}

/// <summary><c>&lt;template&gt;</c>: its parsed markup lives in <see cref="content"/> (a document fragment), not in the
/// element's children — <c>tpl.innerHTML = html; tpl.content.firstElementChild</c>.</summary>
public sealed class HTMLTemplateElement : HTMLElement
{
    internal HTMLTemplateElement(Document d) : base(d, "template") { content = new DocumentFragment(d) { _templateHost = this }; }
    public DocumentFragment content
    {
        get;
    }
}

/// <summary>Options of <c>removeEventListener</c> / the base of <see cref="AddEventListenerOptions"/>.</summary>
public class EventListenerOptions
{
    public bool capture;
}

/// <summary><c>canvas.getContext('2d', { willReadFrequently, alpha, colorSpace, desynchronized })</c>. The engine's
/// canvas is CPU-side, so reads are always cheap; <c>willReadFrequently</c> (true / false / unset) picks how a web page's
/// canvas blends — Chrome's software or GPU canvas (<see cref="Canvas2D.EmulateChromeGpuCanvas"/>). (<c>alpha: false</c>
/// is accepted, but the canvas keeps its alpha channel — fill it opaque first for the browser's look.)</summary>
public sealed class CanvasRenderingContext2DSettings
{
    public bool alpha = true, desynchronized;
    public bool? willReadFrequently;
    public string colorSpace = "srgb";
}

/// <summary>SVG element types (<c>document.createElementNS(SVG_NS, 'circle')</c> returns one): the same attribute-driven
/// element, typed so TS casts (<c>as SVGCircleElement</c>) and tsnet's type mapping work.</summary>
public class SVGGraphicsElement : SVGElement
{
    internal SVGGraphicsElement(Document d, string tag) : base(d, tag) { }
}
public class SVGGeometryElement : SVGGraphicsElement
{
    internal SVGGeometryElement(Document d, string tag) : base(d, tag) { }
    /// <summary>The path length the browser computes (the outline length of the shape).</summary>
    public double getTotalLength() => Paint.SvgRaster.TotalLength(this);
}
public sealed class SVGCircleElement : SVGGeometryElement
{
    internal SVGCircleElement(Document d) : base(d, "circle") { }
}
public sealed class SVGEllipseElement : SVGGeometryElement
{
    internal SVGEllipseElement(Document d) : base(d, "ellipse") { }
}
public sealed class SVGRectElement : SVGGeometryElement
{
    internal SVGRectElement(Document d) : base(d, "rect") { }
}
public sealed class SVGPathElement : SVGGeometryElement
{
    internal SVGPathElement(Document d) : base(d, "path") { }
}
public sealed class SVGLineElement : SVGGeometryElement
{
    internal SVGLineElement(Document d) : base(d, "line") { }
}
public sealed class SVGPolylineElement : SVGGeometryElement
{
    internal SVGPolylineElement(Document d) : base(d, "polyline") { }
}
public sealed class SVGPolygonElement : SVGGeometryElement
{
    internal SVGPolygonElement(Document d) : base(d, "polygon") { }
}
public sealed class SVGGElement : SVGGraphicsElement
{
    internal SVGGElement(Document d) : base(d, "g") { }
}
public sealed class SVGTextElement : SVGGraphicsElement
{
    internal SVGTextElement(Document d) : base(d, "text") { }
}
public sealed class SVGUseElement : SVGGraphicsElement
{
    internal SVGUseElement(Document d) : base(d, "use") { }
}
public sealed class SVGDefsElement : SVGGraphicsElement
{
    internal SVGDefsElement(Document d) : base(d, "defs") { }
}
