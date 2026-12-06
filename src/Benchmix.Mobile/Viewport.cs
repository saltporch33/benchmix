namespace Benchmix.Mobile;

/// <summary>
/// Which part of the timeline is on the screen: how many pixels a second takes, and the moment at
/// the left edge. Pure arithmetic, so a pinch and a scroll can be tested without a screen.
/// </summary>
public sealed class Viewport
{
    /// <summary>The closest zoom: about a third of a second across a phone's width, enough to see a consonant.</summary>
    public const double MaxPixelsPerSecond = 4000;

    /// <summary>Room left of 0:00, in pixels, so the start of the song is not hard against the edge of the glass.</summary>
    public double LeftPadPixels { get; set; } = 24;

    /// <summary>The width the timeline is drawn in.</summary>
    public double WidthPixels { get; set; } = 1080;

    /// <summary>How long the project is, so a scroll stops near its end and Fit knows what to show.</summary>
    public double LengthSeconds { get; set; }

    public double PixelsPerSecond { get; private set; } = 60;

    /// <summary>The moment at x = 0. Slightly before 0:00 when scrolled fully left (<see cref="LeftPadPixels"/>).</summary>
    public double ScrollSeconds { get; private set; }

    public double XOf(double seconds) => (seconds - ScrollSeconds) * PixelsPerSecond;

    public double SecondsAt(double x) => ScrollSeconds + x / PixelsPerSecond;

    /// <summary>The farthest out it zooms: the whole project in view, with a little room after it.</summary>
    public double MinPixelsPerSecond
    {
        get
        {
            double room = Math.Max(1, WidthPixels - 2 * LeftPadPixels);
            return Math.Min(MaxPixelsPerSecond, room / Math.Max(1, LengthSeconds * 1.05));
        }
    }

    /// <summary>Zooms by <paramref name="factor"/>, keeping the moment under <paramref name="x"/> where it is.</summary>
    public void ZoomAbout(double x, double factor)
    {
        if (!(factor > 0) || double.IsInfinity(factor)) return;
        double at = SecondsAt(x);
        PixelsPerSecond = Math.Clamp(PixelsPerSecond * factor, MinPixelsPerSecond, MaxPixelsPerSecond);
        ScrollSeconds = at - x / PixelsPerSecond;
        ClampScroll();
        _following = false;
    }

    /// <summary>Moves what is on screen by <paramref name="dx"/> pixels: positive drags the timeline to the right.</summary>
    public void ScrollByPixels(double dx)
    {
        ScrollSeconds -= dx / PixelsPerSecond;
        ClampScroll();
        _following = false;
    }

    // ---------------------------------------------------------------- the overview (2026-12-05)

    /// <summary>Room either side of the overview strip, so its ends can be touched.</summary>
    public double OverviewPadPixels { get; set; } = 24;

    /// <summary>How much time the overview strip spans: the whole project, a little more, and never less than a second.</summary>
    public double OverviewSeconds => Math.Max(1, LengthSeconds * 1.02);

    /// <summary>Where a moment is in the overview strip.</summary>
    public double OverviewXOf(double seconds)
        => OverviewPadPixels + seconds / OverviewSeconds * Math.Max(1, WidthPixels - 2 * OverviewPadPixels);

    /// <summary>The moment at a point of the overview strip, kept within the project.</summary>
    public double OverviewSecondsAt(double x)
        => Math.Clamp((x - OverviewPadPixels) / Math.Max(1, WidthPixels - 2 * OverviewPadPixels) * OverviewSeconds, 0, Math.Max(0, LengthSeconds));

    /// <summary>Brings a moment to the middle of the screen at the zoom there is: where a touch on the overview goes.</summary>
    public void CenterOn(double seconds)
    {
        Place(seconds, WidthPixels / 2);
        _following = false;
    }

    // ---------------------------------------------------------------- following the playhead

    private bool _wasPlaying, _following;

    /// <summary>
    /// Keeps the playhead in view while playing, a page at a time: when it reaches the right-hand
    /// edge it comes back to the left. Pressing play with it out of view brings it in. A scroll,
    /// a zoom or the overview while playing is left alone (2026-12-05): before, the next frame
    /// pulled the view straight back to the playhead, so nothing could be looked at while
    /// listening. Following starts again once the playhead is back in view.
    /// </summary>
    /// <param name="holding">A clip or a clip's end is under a finger: the view stays put, or it would slide under the clip.</param>
    /// <returns>True when the view moved.</returns>
    public bool Follow(double playheadSeconds, bool playing, bool holding = false)
    {
        if (!playing) { _wasPlaying = false; return false; }
        if (holding) { _wasPlaying = true; _following = false; return false; }
        double x = XOf(playheadSeconds), right = WidthPixels * 0.92;
        bool moved = false;
        if (!_wasPlaying)
        {
            _wasPlaying = true;
            if (x < 0 || x > right) { Place(playheadSeconds, WidthPixels * 0.12); moved = true; }
        }
        else if (_following && x > right)
        {
            Place(playheadSeconds, WidthPixels * 0.12);
            moved = true;
        }
        x = XOf(playheadSeconds);
        _following = x >= 0 && x <= right;
        return moved;
    }

    /// <summary>Puts <paramref name="seconds"/> at <paramref name="x"/>.</summary>
    public void Place(double seconds, double x)
    {
        ScrollSeconds = seconds - x / PixelsPerSecond;
        ClampScroll();
    }

    /// <summary>Shows the whole project.</summary>
    public void Fit()
    {
        PixelsPerSecond = MinPixelsPerSecond;
        ScrollSeconds = -LeftPadPixels / PixelsPerSecond;
    }

    /// <summary>Restores a zoom and place saved earlier, kept inside what is allowed now.</summary>
    public void Restore(double pixelsPerSecond, double scrollSeconds)
    {
        if (pixelsPerSecond > 0) PixelsPerSecond = Math.Clamp(pixelsPerSecond, MinPixelsPerSecond, MaxPixelsPerSecond);
        ScrollSeconds = scrollSeconds;
        ClampScroll();
    }

    /// <summary>True when a scroll in that direction has nowhere left to go, so a fling can stop.</summary>
    public bool AtLeftEnd => ScrollSeconds <= LowestScroll + 1e-9;
    public bool AtRightEnd => ScrollSeconds >= HighestScroll - 1e-9;

    private double LowestScroll => -LeftPadPixels / PixelsPerSecond;

    // The end of the project can be brought to a fifth of the way across, no further: there is
    // always something of the song left on screen to grab.
    private double HighestScroll => Math.Max(LowestScroll, LengthSeconds - 0.2 * WidthPixels / PixelsPerSecond);

    private void ClampScroll() => ScrollSeconds = Math.Clamp(ScrollSeconds, LowestScroll, HighestScroll);
}
