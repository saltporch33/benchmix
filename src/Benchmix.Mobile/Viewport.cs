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
    }

    /// <summary>Moves what is on screen by <paramref name="dx"/> pixels: positive drags the timeline to the right.</summary>
    public void ScrollByPixels(double dx)
    {
        ScrollSeconds -= dx / PixelsPerSecond;
        ClampScroll();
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
