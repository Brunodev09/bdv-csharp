using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [underhock] Where the parts of a slider styled by the page are, in CSS px of its box, as Chrome's shadow tree lays them out:
/// the track (<c>::-webkit-slider-runnable-track</c>) as wide as the content box and centred in its height, the thumb inside
/// the track's borders, from their top on, moved by its margins. Both sizes include the borders.
/// </summary>
internal readonly struct SliderParts
{
    public readonly ComputedStyle? TrackStyle;
    public readonly float TrackX, TrackY, TrackW, TrackH;
    public readonly float RoomX, RoomW;   // where the thumb goes to and fro
    public readonly float ThumbY, ThumbW, ThumbH;

    private SliderParts(LayoutBox b, ComputedStyle? track, ComputedStyle thumb)
    {
        TrackStyle = track;
        float contentX = b.BorderL + b.PadL;
        float contentY = b.BorderT + b.PadT;
        float contentH = b.H - contentY - b.BorderB - b.PadB;
        TrackX = contentX;
        TrackW = b.ContentW;
        ThumbW = Size(thumb.Width, TrackW);
        ThumbH = Size(thumb.Height, contentH);
        float marginTop = Size(thumb.MarginTop, TrackW);
        float marginBottom = Size(thumb.MarginBottom, TrackW);
        float top = track == null ? 0 : track.BorderTopWidth + Size(track.PaddingTop, TrackW);
        float bottom = track == null ? 0 : track.BorderBottomWidth + Size(track.PaddingBottom, TrackW);
        float left = track == null ? 0 : track.BorderLeftWidth + Size(track.PaddingLeft, TrackW);
        float right = track == null ? 0 : track.BorderRightWidth + Size(track.PaddingRight, TrackW);
        TrackH = track == null || track.Height.IsAuto
            ? MathF.Max(0, marginTop + ThumbH + marginBottom) + top + bottom
            : Size(track.Height, contentH);
        TrackY = contentY + (contentH - TrackH) / 2;
        RoomX = TrackX + left;
        RoomW = MathF.Max(0, TrackW - left - right);
        ThumbY = TrackY + top + marginTop;
    }

    public static SliderParts Of(LayoutBox b, HTMLInputElement input, ComputedStyle thumb)
    {
        ComputedStyle? track = null;
        input._st?.Pseudo?.TryGetValue("-webkit-slider-runnable-track", out track);
        return new SliderParts(b, track, thumb);
    }

    private static float Size(Len length, float whole) => length.IsAuto ? 0 : length.Resolve(whole);
}
