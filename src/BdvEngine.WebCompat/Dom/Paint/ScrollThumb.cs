namespace BdvEngine.Dom.Paint;

/// <summary>The thumb of a styled scroll bar: how long it is and where it lies on its track. Painting it and dragging it use
/// the same numbers.</summary>
/// <param name="Length">Along the track, in CSS pixels.</param>
/// <param name="Position">From the start of the track.</param>
/// <param name="Room">How far it can move.</param>
/// <param name="MaxScroll">How far the content can be scrolled; 0 = everything is in view.</param>
internal readonly record struct ScrollThumb(float Length, float Position, float Room, float MaxScroll)
{
    /// <summary>The shortest thumb in Chrome.</summary>
    private const float ShortestInChrome = 20;

    /// <param name="view">What is seen of the content, along the track.</param>
    /// <param name="content">The whole content.</param>
    /// <param name="track">The length of the track.</param>
    /// <param name="thickness">The width of the bar: without the newer browser rules the thumb is never shorter.</param>
    public static ScrollThumb Of(float view, float content, float track, float thickness, float scrolled)
    {
        float seen = content > 0 ? Math.Clamp(view / content, 0, 1) : 1;
        float length = DOM.newerBrowserRules
            ? MathF.Max(MathF.Round(track * seen), MathF.Min(track, ShortestInChrome))
            : MathF.Max(track * seen, MathF.Min(track, thickness));
        float maxScroll = MathF.Max(0, content - view);
        float room = track - length;
        float position = maxScroll > 0 ? room * Math.Clamp(scrolled / maxScroll, 0, 1) : 0;
        return new ScrollThumb(length, position, room, maxScroll);
    }
}
