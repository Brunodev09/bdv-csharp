using BdvEngine.Dom.Layout;
using BdvEngine.Dom.Paint;

namespace BdvEngine.Dom;

using Geometry = BdvEngine.Dom.Layout.Geometry;

/// <summary>The left button is down on a styled scroll bar: the thumb follows the pointer; on the track the content moves page
/// by page towards the pointer, again and again while the button is held. As in a browser the page hears of the press and the
/// release, but of no move and no click.</summary>
internal sealed class ScrollbarPress
{
    /// <summary>A page is this share of what is in view, so that a few lines stay to hold on to.</summary>
    private const float PageShare = .875f;
    private const double FirstRepeat = 250;
    private const double NextRepeat = 50;

    private readonly bool _isVertical;
    /// <summary>Where the pointer holds the thumb, from the thumb's start. NaN = it is on the track.</summary>
    private readonly float _grip;
    private float _pointer;
    private double _nextPage;

    private ScrollbarPress(Element element, bool isVertical, float pointer, ScrollThumb thumb)
    {
        Element = element;
        _isVertical = isVertical;
        _pointer = pointer;
        bool isOnThumb = pointer >= thumb.Position && pointer < thumb.Position + thumb.Length;
        _grip = isOnThumb ? pointer - thumb.Position : float.NaN;
        if (isOnThumb)
            return;
        TurnPage();
        _nextPage = DOM.Now + FirstRepeat;
    }

    /// <summary>The box that scrolls.</summary>
    public Element Element { get; }

    /// <param name="target">What the pointer hit: a scroll bar belongs to its box.</param>
    /// <returns>Null: there is no scroll bar at this place.</returns>
    public static ScrollbarPress? At(Element target, float viewportX, float viewportY)
    {
        if (target._box is not { } box || !box.IsScroller)
            return null;
        var (x, y) = ToLocal(box, viewportX, viewportY);
        // the layout counts the bars as part of the right and the bottom border
        float barX = box.W - box.BorderR;
        float barY = box.H - box.BorderB;
        bool onVertical = x >= barX && x < barX + box.SbW && y >= box.BorderT && y < barY;
        bool onHorizontal = y >= barY && y < barY + box.SbH && x >= box.BorderL && x < barX;
        if (!onVertical && !onHorizontal)
            return null;
        float pointer = onVertical ? y - box.BorderT : x - box.BorderL;
        return new ScrollbarPress(target, onVertical, pointer, ThumbOf(target, box, onVertical));
    }

    public void MoveTo(float viewportX, float viewportY)
    {
        if (Element._box is not { } box)
            return;
        var (x, y) = ToLocal(box, viewportX, viewportY);
        _pointer = _isVertical ? y - box.BorderT : x - box.BorderL;
        if (float.IsNaN(_grip))
            return;
        var thumb = ThumbOf(Element, box, _isVertical);
        if (thumb.Room > 0)
            ScrollTo((_pointer - _grip) / thumb.Room * thumb.MaxScroll);
    }

    /// <summary>Once a frame: a held track goes on turning pages.</summary>
    public void Update()
    {
        if (!float.IsNaN(_grip) || DOM.Now < _nextPage)
            return;
        _nextPage = DOM.Now + NextRepeat;
        TurnPage();
    }

    // one page towards the pointer; the thumb stops under it
    private void TurnPage()
    {
        if (Element._box is not { } box)
            return;
        var thumb = ThumbOf(Element, box, _isVertical);
        if (thumb.MaxScroll <= 0)
            return;
        float page = ViewOf(box, _isVertical) * PageShare;
        if (_pointer < thumb.Position)
            ScrollTo(ScrolledOf(Element) - page);
        else if (_pointer >= thumb.Position + thumb.Length)
            ScrollTo(ScrolledOf(Element) + page);
    }

    private void ScrollTo(float scrolled)
    {
        if (_isVertical)
            Geometry.SetScroll(Element, null, scrolled);
        else
            Geometry.SetScroll(Element, scrolled, null);
    }

    private float ScrolledOf(Element element) => _isVertical ? element._scrollY : element._scrollX;

    private static ScrollThumb ThumbOf(Element element, LayoutBox box, bool isVertical)
    {
        // the track is as long as what is seen
        float view = ViewOf(box, isVertical);
        return isVertical
            ? ScrollThumb.Of(view, box.ScrollH, view, box.SbW, element._scrollY)
            : ScrollThumb.Of(view, box.ScrollW, view, box.SbH, element._scrollX);
    }

    private static float ViewOf(LayoutBox box, bool isVertical)
        => isVertical ? box.H - box.BorderT - box.BorderB : box.W - box.BorderL - box.BorderR;

    private static (float X, float Y) ToLocal(LayoutBox box, float x, float y) => Geometry.ToViewport(box).Invert().Map(x, y);
}
