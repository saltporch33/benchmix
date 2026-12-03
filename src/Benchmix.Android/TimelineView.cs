using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Benchmix.Mobile;

namespace Benchmix.Phone;

/// <summary>
/// The timeline: one view, drawn by hand. A ruler along the top, a lane for each track under it,
/// each clip with its waveform, the playhead over everything.
///
/// <para>
/// It decides nothing. What a touch means is <see cref="TimelineGestures"/>'s, what is on the
/// tracks is <see cref="PhoneEditor"/>'s, and both are tested on the PC. This class turns Android's
/// touch events into theirs and paints what they hold.
/// </para>
/// </summary>
internal sealed class TimelineView : View
{
    private PhoneEditor? _editor;
    private TimelineGestures? _gestures;
    private readonly Viewport _view = new();
    private readonly TimelineLayout _layout = new();
    private readonly TouchSettings _touch = new();

    private readonly Paint _fill = new(PaintFlags.AntiAlias);
    private readonly Paint _line = new(PaintFlags.AntiAlias);
    private readonly Paint _wave = new();
    private readonly Paint _text = new(PaintFlags.AntiAlias);
    private readonly RectF _rect = new();

    private float[] _min = new float[2048], _max = new float[2048], _points = new float[8192];
    private bool _fitWhenSized;

    public TimelineView(Context context) : base(context)
    {
        var config = ViewConfiguration.Get(context)!;
        _touch.SlopPixels = config.ScaledTouchSlop;
        _touch.LongPressMilliseconds = ViewConfiguration.LongPressTimeout;         // the phone's own touch-and-hold delay
        _touch.DoubleTapMilliseconds = ViewConfiguration.DoubleTapTimeout;
        _touch.DoubleTapSlopPixels = config.ScaledDoubleTapSlop;
        _touch.SnapRadiusPixels = Ui.Dp(context, 14);
        _touch.MinFlingPixelsPerSecond = config.ScaledMinimumFlingVelocity * 4;
        _touch.EdgeScrollPixels = Ui.Dp(context, 28);
        _view.LeftPadPixels = Ui.Dp(context, 10);
        _wave.StrokeWidth = 1;
        _text.TextSize = Ui.Dp(context, 11);
        HapticFeedbackEnabled = true;
    }

    public Viewport Viewport => _view;

    /// <summary>What the editor screen shows beside the timeline needs to follow: the clock, the buttons.</summary>
    public Action? Moved { get; set; }

    /// <summary>Shows a project, at the zoom and place it was left at.</summary>
    public void Show(PhoneEditor? editor)
    {
        _editor = editor;
        _gestures = null;
        if (editor is not null)
        {
            _gestures = new TimelineGestures(editor, _view, () => _layout, _touch)
            {
                Invalidate = Invalidate,
                Haptics = Feel,
            };
            editor.Changed += OnEditorChanged;
            if (Width > 0) { Arrange(); editor.RestoreView(_view); }
            else _fitWhenSized = true;
        }
        Invalidate();
    }

    public void Detach()
    {
        if (_editor is not null) _editor.Changed -= OnEditorChanged;
        _gestures?.Cancel();
        _editor = null;
        _gestures = null;
    }

    public void Fit()
    {
        if (_editor is null) return;
        _view.LengthSeconds = _editor.LengthSeconds;
        _view.Fit();
        Invalidate();
    }

    /// <summary>Zooms about the playhead when it is on screen, else about the middle: the buttons' way in and out.</summary>
    public void ZoomBy(double factor)
    {
        if (_editor is null) return;
        double x = _view.XOf(_editor.PlayheadSeconds);
        if (x < 0 || x > Width) x = Width / 2.0;
        _view.ZoomAbout(x, factor);
        Moved?.Invoke();
        Invalidate();
    }

    private void OnEditorChanged()
    {
        if (Looper.MyLooper() == Looper.MainLooper) { Arrange(); Invalidate(); }
        else Post(() => { Arrange(); Invalidate(); });
    }

    private void Feel(Haptic haptic)
    {
        PerformHapticFeedback(haptic switch
        {
            Haptic.PickUp => FeedbackConstants.LongPress,
            Haptic.Snap => FeedbackConstants.ClockTick,
            _ => FeedbackConstants.ContextClick,
        });
    }

    // ---------------------------------------------------------------- layout

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        Arrange();
        if (_editor is not null && _fitWhenSized) { _fitWhenSized = false; _editor.RestoreView(_view); }
    }

    /// <summary>Ruler on top, then one lane a track, sharing what height there is.</summary>
    private void Arrange()
    {
        _view.WidthPixels = Math.Max(1, Width);
        if (_editor is not null) _view.LengthSeconds = _editor.LengthSeconds;
        float ruler = Ui.Dp(Context!, 52), gap = Ui.Dp(Context!, 8);
        _layout.RulerTop = 0;
        _layout.RulerBottom = ruler;
        _layout.Lanes.Clear();
        int tracks = Math.Max(1, _editor?.TrackCount ?? 1);
        float room = Height - ruler - gap * (tracks + 1);
        float lane = Math.Clamp(room / tracks, Ui.Dp(Context!, 72), Ui.Dp(Context!, 260));
        float top = ruler + gap;
        for (int i = 0; i < tracks; i++)
        {
            _layout.Lanes.Add((top, top + lane));
            top += lane + gap;
        }

        // A drag that starts at the very edge of the screen is the system's Back swipe unless the
        // app says otherwise; over the ruler and the tracks it is a scrub, a scroll or a carry.
        if (Width > 0)
            SystemGestureExclusionRects = new List<Rect> { new Rect(0, 0, Width, (int)Math.Min(Height, top)) };
    }

    /// <summary>Where everything is, for the script that drives the hidden test phone by touch.</summary>
    public string Describe()
    {
        var lanes = string.Join(",", _layout.Lanes.Select(l => $"{l.Top:0}-{l.Bottom:0}"));
        int[] at = new int[2];
        GetLocationOnScreen(at);
        return $"view={at[0]},{at[1]},{Width}x{Height} ruler=0-{_layout.RulerBottom:0} lanes={lanes} "
             + System.FormattableString.Invariant($"pps={_view.PixelsPerSecond:0.###} scroll={_view.ScrollSeconds:0.#####}");
    }

    // ---------------------------------------------------------------- touch

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || _gestures is null) return false;
        long at = e.EventTime;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
                Parent?.RequestDisallowInterceptTouchEvent(true);
                _gestures.Down(e.GetPointerId(e.ActionIndex), e.GetX(e.ActionIndex), e.GetY(e.ActionIndex), at);
                break;
            case MotionEventActions.Move:
                for (int i = 0; i < e.PointerCount; i++)
                    _gestures.Move(e.GetPointerId(i), e.GetX(i), e.GetY(i), at);
                break;
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
                _gestures.Up(e.GetPointerId(e.ActionIndex), e.GetX(e.ActionIndex), e.GetY(e.ActionIndex), at);
                break;
            case MotionEventActions.Cancel:
                _gestures.Cancel();
                break;
        }
        Moved?.Invoke();
        Invalidate();
        return true;
    }

    // ---------------------------------------------------------------- drawing

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(Ui.Background);
        var editor = _editor;
        if (editor is null) return;

        long now = SystemClock.UptimeMillis();
        if (_gestures is { WantsTicks: true }) _gestures.Tick(now);

        double playhead = editor.PlayheadSeconds;
        if (editor.IsPlaying && _gestures is { IsCarrying: false })
        {
            // Follow the playhead a page at a time: when it reaches the right-hand edge it comes back to the left.
            double x = _view.XOf(playhead);
            if (x > Width * 0.92 || x < 0) _view.Place(playhead, Width * 0.12);
        }

        DrawRuler(canvas);
        for (int i = 0; i < _layout.Lanes.Count; i++) DrawLane(canvas, editor, i);

        if (editor.SnapLineSeconds is { } snap)
        {
            _line.Color = Ui.Snap;
            _line.StrokeWidth = Ui.Dp(Context!, 2);
            float sx = (float)_view.XOf(snap);
            canvas.DrawLine(sx, (float)_layout.RulerBottom, sx, Height, _line);
        }

        // The playhead, over everything, with a tab in the ruler to see it by.
        float px = (float)_view.XOf(playhead);
        _line.Color = Ui.Playhead;
        _line.StrokeWidth = Ui.Dp(Context!, 2);
        canvas.DrawLine(px, 0, px, Height, _line);
        _fill.Color = Ui.Playhead;
        float tab = Ui.Dp(Context!, 7);
        _rect.Set(px - tab, 0, px + tab, tab * 1.6f);
        canvas.DrawRoundRect(_rect, tab * 0.4f, tab * 0.4f, _fill);

        if (editor.IsPlaying || _gestures is { WantsTicks: true })
        {
            Moved?.Invoke();
            PostInvalidateOnAnimation();
        }
    }

    private static readonly double[] Steps = { 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600 };

    private void DrawRuler(Canvas canvas)
    {
        _fill.Color = Ui.Panel;
        canvas.DrawRect(0, 0, Width, (float)_layout.RulerBottom, _fill);

        double wanted = Ui.Dp(Context!, 84) / _view.PixelsPerSecond;       // seconds between labels, about a thumb's width apart
        double step = Steps[^1];
        foreach (double s in Steps) if (s >= wanted) { step = s; break; }
        int decimals = step < 0.1 ? 2 : step < 1 ? 1 : 0;

        _line.Color = Ui.Dim;
        _line.StrokeWidth = 1;
        _text.Color = Ui.Dim;
        float bottom = (float)_layout.RulerBottom;
        double first = Math.Max(0, Math.Floor(_view.SecondsAt(0) / step) * step);
        for (double t = first; _view.XOf(t) < Width; t += step)
        {
            float x = (float)_view.XOf(t);
            if (x < -200) continue;
            canvas.DrawLine(x, bottom - Ui.Dp(Context!, 12), x, bottom, _line);
            canvas.DrawText(Ui.Clock(t, decimals), x + Ui.Dp(Context!, 4), bottom - Ui.Dp(Context!, 16), _text);
        }
    }

    private void DrawLane(Canvas canvas, PhoneEditor editor, int index)
    {
        var (top, bottom) = _layout.Lanes[index];
        _fill.Color = Ui.Lane;
        canvas.DrawRect(0, (float)top, Width, (float)bottom, _fill);

        float mid = (float)((top + bottom) / 2), half = (float)((bottom - top) / 2) * 0.92f;
        float corner = Ui.Dp(Context!, 4);
        int rate = editor.Session.SampleRate;

        foreach (var clip in editor.ClipsOn(index))
        {
            double x0 = _view.XOf(clip.StartSeconds), x1 = _view.XOf(clip.EndSeconds);
            if (x1 < 0 || x0 > Width) continue;

            _rect.Set((float)x0, (float)top, (float)x1, (float)bottom);
            _fill.Color = Ui.ClipFill;
            canvas.DrawRoundRect(_rect, corner, corner, _fill);

            if (clip.Audio is not null) DrawWave(canvas, clip, x0, x1, mid, half, rate);

            bool held = clip.Selected && _gestures is { IsCarrying: true };
            _line.SetStyle(Paint.Style.Stroke);
            _line.Color = held ? Ui.Playhead : clip.Selected ? Ui.Selected : Ui.ClipEdge;
            _line.StrokeWidth = held ? Ui.Dp(Context!, 3) : clip.Selected ? Ui.Dp(Context!, 2) : 1;
            canvas.DrawRoundRect(_rect, corner, corner, _line);
            _line.SetStyle(Paint.Style.Fill);

            if (clip.CrossfadeSeconds > 0)
            {
                // The crossfade, as on the desktop: an X from the join forward, over the incoming clip's
                // first frames, never narrower than a few pixels.
                float w = Math.Max(Ui.Dp(Context!, 6), (float)(clip.CrossfadeSeconds * _view.PixelsPerSecond));
                float inset = (float)(bottom - top) * 0.08f;
                _line.Color = Ui.Text;
                _line.StrokeWidth = Ui.Dp(Context!, 1.5f);
                canvas.DrawLine((float)x0, (float)top + inset, (float)x0 + w, (float)bottom - inset, _line);
                canvas.DrawLine((float)x0, (float)bottom - inset, (float)x0 + w, (float)top + inset, _line);
            }
        }
    }

    private void DrawWave(Canvas canvas, ClipVisual clip, double x0, double x1, float mid, float half, int rate)
    {
        // Whole pixel columns inside the clip, each drawn down its centre: a line between two columns
        // is smeared over both and the waveform goes pale.
        int from = (int)Math.Max(0, Math.Ceiling(x0)), to = (int)Math.Min(Width, Math.Floor(x1));
        int columns = to - from;
        if (columns <= 0) return;
        if (_min.Length < columns) { _min = new float[columns]; _max = new float[columns]; _points = new float[columns * 4]; }

        double framesPerPixel = rate / _view.PixelsPerSecond;
        long firstColumn = (long)Math.Floor(from - x0 + 1e-6);
        if (firstColumn < 0) firstColumn = 0;
        int filled = WaveColumns.Compute(clip.Audio!, clip.SourceStartFrame, clip.LengthFrames, framesPerPixel,
                                         firstColumn, _min.AsSpan(0, columns), _max.AsSpan(0, columns));
        if (filled <= 0) return;

        // Each column reaches back to the one before it, so that zoomed right in — a frame or less a
        // pixel — the waveform is a line and not a row of dots.
        float prevLow = _min[0], prevHigh = _max[0];
        int n = 0;
        float startX = from + 0.5f;
        for (int k = 0; k < filled; k++)
        {
            float low = Math.Min(_min[k], prevHigh), high = Math.Max(_max[k], prevLow);
            prevLow = _min[k];
            prevHigh = _max[k];
            float x = startX + k;
            float y1 = mid - Math.Clamp(high, -1f, 1f) * half, y2 = mid - Math.Clamp(low, -1f, 1f) * half;
            if (y2 - y1 < 1) { y1 -= 0.5f; y2 += 0.5f; }
            _points[n++] = x; _points[n++] = y1; _points[n++] = x; _points[n++] = y2;
        }
        _wave.Color = clip.Muted ? Ui.WaveMuted : Ui.Wave;
        canvas.DrawLines(_points, 0, n, _wave);
    }
}
