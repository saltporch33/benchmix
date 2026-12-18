using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Benchmix.Mobile;

namespace Benchmix.Phone;

/// <summary>
/// The timeline: one view, drawn by hand. The whole song in a strip along the top (the overview),
/// a ruler under it, a lane for each track under that — each with its name, M and S in a header,
/// each clip with its waveform — and the playhead over everything.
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
    private readonly Paint _label = new(PaintFlags.AntiAlias);
    private readonly RectF _rect = new();
    private readonly RectF _band = new();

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
        _touch.HandlePixels = Ui.Dp(context, 18);
        _view.LeftPadPixels = Ui.Dp(context, 10);
        _view.OverviewPadPixels = Ui.Dp(context, 10);
        _wave.StrokeWidth = 1;
        _text.TextSize = Ui.Dp(context, 11);
        _label.TextSize = Ui.Dp(context, 13);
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

    /// <summary>The overview on top, the ruler, then one lane a track, sharing what height there is.</summary>
    private void Arrange()
    {
        var context = Context!;
        _view.WidthPixels = Math.Max(1, Width);
        if (_editor is not null) _view.LengthSeconds = _editor.LengthSeconds;
        float overview = Ui.Dp(context, 44), ruler = Ui.Dp(context, 40), gap = Ui.Dp(context, 8);
        _layout.OverviewTop = 0;
        _layout.OverviewBottom = overview;
        _layout.RulerTop = overview;
        _layout.RulerBottom = overview + ruler;
        _layout.HeaderHeight = Ui.Dp(context, 36);
        _layout.ButtonLeft = Ui.Dp(context, 6);
        _layout.ButtonWidth = Ui.Dp(context, 46);
        _layout.ButtonGap = Ui.Dp(context, 6);
        _layout.Lanes.Clear();
        int tracks = Math.Max(1, _editor?.TrackCount ?? 1);
        float top = (float)_layout.RulerBottom + gap;
        float room = Height - top - gap * tracks;
        // The lanes share all of the height there is: on a tall screen, a tablet's, the waves are as
        // big as the room allows; on a short one, a phone on its side, they are thinner, and both
        // tracks still show. The timeline does not scroll up and down, so a lane given more than
        // its share would put the other track out of reach (as a floor of 110 dp did on its side).
        float lane = Math.Max(room / tracks, 1);
        for (int i = 0; i < tracks; i++)
        {
            _layout.Lanes.Add((top, top + lane));
            top += lane + gap;
        }

        // A drag that starts at the very edge of the screen is the system's Back swipe unless the
        // app says otherwise; over the overview, the ruler and the tracks it is the app's.
        if (Width > 0)
            SystemGestureExclusionRects = new List<Rect> { new Rect(0, 0, Width, (int)Math.Min(Height, top)) };
    }

    /// <summary>Where everything is, for the script that drives the hidden test phone by touch.</summary>
    public string Describe()
    {
        var lanes = string.Join(",", _layout.Lanes.Select(l => $"{l.Top:0}-{l.Bottom:0}"));
        int[] at = new int[2];
        GetLocationOnScreen(at);
        string buttons = _layout.Lanes.Count == 0 ? "" : string.Join(",", Enumerable.Range(0, _layout.Lanes.Count).Select(i =>
        {
            var m = _layout.ButtonRect(i, LaneButton.Mute);
            var s = _layout.ButtonRect(i, LaneButton.Solo);
            return $"{(m.Left + m.Right) / 2:0}:{(m.Top + m.Bottom) / 2:0}:{(s.Left + s.Right) / 2:0}";
        }));
        return $"view={at[0]},{at[1]},{Width}x{Height} overview=0-{_layout.OverviewBottom:0} ruler={_layout.RulerTop:0}-{_layout.RulerBottom:0} "
             + $"lanes={lanes} header={_layout.HeaderHeight:0} ms={buttons} "
             + System.FormattableString.Invariant($"pps={_view.PixelsPerSecond:0.###} scroll={_view.ScrollSeconds:0.#####} ovlen={_view.OverviewSeconds:0.#####} ovpad={_view.OverviewPadPixels:0.###}");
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
        _view.Follow(playhead, editor.IsPlaying, holding: _gestures is { IsHolding: true });

        DrawOverview(canvas, editor, playhead);
        DrawRuler(canvas);
        for (int i = 0; i < _layout.Lanes.Count; i++) DrawLane(canvas, editor, i);

        if (editor.SnapLineSeconds is { } snap)
        {
            _line.Color = Ui.Snap;
            _line.StrokeWidth = Ui.Dp(Context!, 2);
            float sx = (float)_view.XOf(snap);
            canvas.DrawLine(sx, (float)_layout.RulerBottom, sx, Height, _line);
        }

        // The playhead, over the ruler and the tracks, with a tab in the ruler to see it by.
        float px = (float)_view.XOf(playhead);
        float rulerTop = (float)_layout.RulerTop;
        _line.Color = Ui.Playhead;
        _line.StrokeWidth = Ui.Dp(Context!, 2);
        canvas.DrawLine(px, rulerTop, px, Height, _line);
        _fill.Color = Ui.Playhead;
        float tab = Ui.Dp(Context!, 7);
        _rect.Set(px - tab, rulerTop, px + tab, rulerTop + tab * 1.6f);
        canvas.DrawRoundRect(_rect, tab * 0.4f, tab * 0.4f, _fill);

        if (editor.IsPlaying || _gestures is { WantsTicks: true })
        {
            Moved?.Invoke();
            PostInvalidateOnAnimation();
        }
    }

    /// <summary>
    /// The whole project in one strip: each track's clips as a bar in its own row, the stretch on
    /// screen as a light box, the playhead as a line, and the length at the right.
    /// </summary>
    private void DrawOverview(Canvas canvas, PhoneEditor editor, double playhead)
    {
        var context = Context!;
        float top = (float)_layout.OverviewTop, bottom = (float)_layout.OverviewBottom;
        _fill.Color = Ui.Panel;
        canvas.DrawRect(0, top, Width, bottom, _fill);

        float pad = Ui.Dp(context, 6);
        int tracks = Math.Max(1, editor.TrackCount);
        float rowGap = Ui.Dp(context, 3);
        float rowHeight = (bottom - top - 2 * pad - rowGap * (tracks - 1)) / tracks;
        for (int t = 0; t < editor.TrackCount; t++)
        {
            float rowTop = top + pad + t * (rowHeight + rowGap);
            bool heard = editor.TrackInfo(t).Heard;
            foreach (var clip in editor.ClipsOn(t))
            {
                float x0 = (float)_view.OverviewXOf(clip.StartSeconds), x1 = (float)_view.OverviewXOf(clip.EndSeconds);
                _fill.Color = heard && !clip.Muted ? Ui.Wave : Ui.WaveMuted;
                _rect.Set(x0, rowTop, Math.Max(x0 + 1, x1 - 1), rowTop + rowHeight);
                canvas.DrawRect(_rect, _fill);
            }
        }

        // What is on screen now.
        float w0 = (float)_view.OverviewXOf(Math.Max(0, _view.SecondsAt(0)));
        float w1 = (float)_view.OverviewXOf(Math.Min(_view.OverviewSeconds, _view.SecondsAt(Width)));
        _fill.Color = Ui.Window;
        _rect.Set(w0, top + 1, Math.Max(w0 + Ui.Dp(context, 3), w1), bottom - 1);
        canvas.DrawRoundRect(_rect, Ui.Dp(context, 3), Ui.Dp(context, 3), _fill);

        float px = (float)_view.OverviewXOf(playhead);
        _line.Color = Ui.Playhead;
        _line.StrokeWidth = Ui.Dp(context, 2);
        canvas.DrawLine(px, top, px, bottom, _line);

        _text.Color = Ui.Dim;
        string length = Ui.Clock(editor.LengthSeconds, 0);
        canvas.DrawText(length, Width - _text.MeasureText(length) - Ui.Dp(context, 4), bottom - Ui.Dp(context, 4), _text);
    }

    private static readonly double[] Steps = { 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600 };

    private void DrawRuler(Canvas canvas)
    {
        float top = (float)_layout.RulerTop, bottom = (float)_layout.RulerBottom;
        _fill.Color = Ui.Background;
        canvas.DrawRect(0, top, Width, bottom, _fill);

        double wanted = Ui.Dp(Context!, 84) / _view.PixelsPerSecond;       // seconds between labels, about a thumb's width apart
        double step = Steps[^1];
        foreach (double s in Steps) if (s >= wanted) { step = s; break; }
        int decimals = step < 0.1 ? 2 : step < 1 ? 1 : 0;

        _line.Color = Ui.Dim;
        _line.StrokeWidth = 1;
        _text.Color = Ui.Dim;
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
        var context = Context!;
        var (top, bottom) = _layout.Lanes[index];
        var track = editor.TrackInfo(index);
        _fill.Color = track.Heard ? Ui.Lane : Ui.LaneSilent;
        canvas.DrawRect(0, (float)top, Width, (float)bottom, _fill);

        // The track last touched — where Split cuts and Paste pastes — has a bar down its left edge.
        if (index == editor.ActiveTrack)
        {
            _fill.Color = Ui.ButtonOn;
            canvas.DrawRect(0, (float)top, Ui.Dp(context, 3), (float)bottom, _fill);
        }

        double bodyTop = top + _layout.HeaderHeight;
        float mid = (float)((bodyTop + bottom) / 2), half = (float)((bottom - bodyTop) / 2) * 0.92f;
        float corner = Ui.Dp(context, 4);
        int rate = editor.Session.SampleRate;
        bool holding = _gestures is { IsHolding: true };
        bool trimHandles = editor.SelectedIds.Count == 1 && !editor.LoopMode;

        foreach (var clip in editor.ClipsOn(index))
        {
            double x0 = _view.XOf(clip.StartSeconds), x1 = _view.XOf(clip.EndSeconds);
            if (x1 < 0 || x0 > Width) continue;

            _rect.Set((float)x0, (float)bodyTop, (float)x1, (float)bottom);
            _fill.Color = Ui.ClipFill;
            canvas.DrawRoundRect(_rect, corner, corner, _fill);

            if (clip.Audio is not null) DrawWave(canvas, clip, x0, x1, mid, half, rate, track.Heard && !clip.Muted);

            if (clip.Censor != CensorKind.None)
            {
                // A censored clip (milestone 4): washed in red, with a solid red band along its top
                // that shows on a clip as narrow as one word at Fit, and says how where there is room.
                _fill.Color = Color.Argb(64, Ui.Censor.R, Ui.Censor.G, Ui.Censor.B);
                canvas.DrawRoundRect(_rect, corner, corner, _fill);
                _band.Set(_rect.Left, _rect.Top, _rect.Right, _rect.Top + Ui.Dp(context, 5));
                _fill.Color = Ui.Censor;
                canvas.DrawRoundRect(_band, corner, corner, _fill);
                string how = clip.Censor == CensorKind.Reverse ? "Reversed" : "Muffled";
                float pad = Ui.Dp(context, 5);
                float shown = (float)Math.Max(x0, 0);      // the word goes where the clip is on screen, and only if it fits there
                if (x1 - shown > _text.MeasureText(how) + 2 * pad)
                {
                    _text.Color = Ui.Text;
                    canvas.DrawText(how, shown + pad, _band.Bottom + _text.TextSize + pad / 2, _text);
                    _text.Color = Ui.Dim;
                }
            }

            bool held = clip.Selected && holding;
            _line.SetStyle(Paint.Style.Stroke);
            _line.Color = held ? Ui.Playhead : clip.Selected ? Ui.Selected : Ui.ClipEdge;
            _line.StrokeWidth = held ? Ui.Dp(context, 3) : clip.Selected ? Ui.Dp(context, 2) : 1;
            canvas.DrawRoundRect(_rect, corner, corner, _line);
            _line.SetStyle(Paint.Style.Fill);

            if (clip.CrossfadeSeconds > 0)
            {
                // The crossfade, as on the desktop: an X from the join forward, over the incoming clip's
                // first frames, never narrower than a few pixels.
                float w = Math.Max(Ui.Dp(context, 6), (float)(clip.CrossfadeSeconds * _view.PixelsPerSecond));
                float inset = (float)(bottom - bodyTop) * 0.08f;
                _line.Color = Ui.Text;
                _line.StrokeWidth = Ui.Dp(context, 1.5f);
                canvas.DrawLine((float)x0, (float)bodyTop + inset, (float)x0 + w, (float)bottom - inset, _line);
                canvas.DrawLine((float)x0, (float)bottom - inset, (float)x0 + w, (float)bodyTop + inset, _line);
            }

            // The selected clip's handles: a tab at each end, to take hold of and drag.
            if (clip.Selected && trimHandles && !(_gestures is { IsCarrying: true }))
            {
                float tabW = Ui.Dp(context, 8), tabH = Math.Min((float)(bottom - bodyTop) * 0.5f, Ui.Dp(context, 56));
                _fill.Color = held ? Ui.Playhead : Ui.Selected;
                _rect.Set((float)x0, mid - tabH / 2, (float)x0 + tabW, mid + tabH / 2);
                canvas.DrawRoundRect(_rect, tabW / 2, tabW / 2, _fill);
                _rect.Set((float)x1 - tabW, mid - tabH / 2, (float)x1, mid + tabH / 2);
                canvas.DrawRoundRect(_rect, tabW / 2, tabW / 2, _fill);
            }
        }

        // With Loop on, the handles are at the two outer ends of the loop the selected clip is in,
        // in the loop's own colour, with a line along the top of what the loop spans.
        if (editor.LoopHandles() is { } ends && ends.TrackIndex == index && !(_gestures is { IsCarrying: true }))
        {
            float lx0 = (float)_view.XOf(ends.StartSeconds), lx1 = (float)_view.XOf(ends.EndSeconds);
            float tabW = Ui.Dp(context, 10), tabH = Math.Min((float)(bottom - bodyTop) * 0.6f, Ui.Dp(context, 64));
            _fill.Color = Ui.Loop;
            canvas.DrawRect(lx0, (float)bodyTop, lx1, (float)bodyTop + Ui.Dp(context, 3), _fill);
            _rect.Set(lx0, mid - tabH / 2, lx0 + tabW, mid + tabH / 2);
            canvas.DrawRoundRect(_rect, tabW / 2, tabW / 2, _fill);
            _rect.Set(lx1 - tabW, mid - tabH / 2, lx1, mid + tabH / 2);
            canvas.DrawRoundRect(_rect, tabW / 2, tabW / 2, _fill);
        }

        DrawHeader(canvas, track, index, (float)top);
    }

    /// <summary>A lane's header: M and S at the left, then the track's name.</summary>
    private void DrawHeader(Canvas canvas, TrackVisual track, int index, float top)
    {
        var context = Context!;
        var pressed = _gestures?.PressedButton ?? (-1, LaneButton.None);
        float inset = Ui.Dp(context, 4);
        foreach (var which in new[] { LaneButton.Mute, LaneButton.Solo })
        {
            var r = _layout.ButtonRect(index, which);
            bool on = which == LaneButton.Mute ? track.Muted : track.Soloed;
            bool down = pressed.Item1 == index && pressed.Item2 == which;
            _fill.Color = on ? (which == LaneButton.Mute ? Ui.MuteOn : Ui.SoloOn) : down ? Ui.ClipEdge : Ui.Button;
            _rect.Set((float)r.Left, (float)r.Top + inset, (float)r.Right, (float)r.Bottom - inset);
            canvas.DrawRoundRect(_rect, Ui.Dp(context, 6), Ui.Dp(context, 6), _fill);
            string letter = which == LaneButton.Mute ? "M" : "S";
            _label.Color = Ui.Text;
            _label.FakeBoldText = true;
            float tw = _label.MeasureText(letter);
            canvas.DrawText(letter, (float)(r.Left + r.Right) / 2 - tw / 2, (float)(r.Top + r.Bottom) / 2 + _label.TextSize * 0.35f, _label);
        }
        var solo = _layout.ButtonRect(index, LaneButton.Solo);
        _label.FakeBoldText = false;
        _label.Color = track.Heard ? Ui.Text : Ui.Dim;
        string name = track.Name;
        float room = Width - (float)solo.Right - Ui.Dp(context, 16);
        if (_label.MeasureText(name) > room)
        {
            while (name.Length > 1 && _label.MeasureText(name + "…") > room) name = name[..^1];
            name += "…";
        }
        canvas.DrawText(name, (float)solo.Right + Ui.Dp(context, 10), top + (float)_layout.HeaderHeight / 2 + _label.TextSize * 0.35f, _label);
    }

    private void DrawWave(Canvas canvas, ClipVisual clip, double x0, double x1, float mid, float half, int rate, bool heard)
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
        _wave.Color = heard ? Ui.Wave : Ui.WaveMuted;
        canvas.DrawLines(_points, 0, n, _wave);
    }
}
