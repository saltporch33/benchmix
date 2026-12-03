namespace Benchmix.Mobile;

/// <summary>A tick to give through the phone's vibration motor, so a hold and a snap are felt.</summary>
public enum Haptic { PickUp, Snap, Drop }

/// <summary>Where the ruler and the tracks are on the screen, top to bottom, in pixels.</summary>
public sealed class TimelineLayout
{
    public double RulerTop { get; set; }
    public double RulerBottom { get; set; }

    /// <summary>Each track's lane, in the project's order.</summary>
    public List<(double Top, double Bottom)> Lanes { get; } = new();

    public bool InRuler(double y) => y >= RulerTop && y < RulerBottom;

    /// <summary>The lane under a point, or -1 when it is on the ruler or below the last track.</summary>
    public int LaneAt(double y)
    {
        for (int i = 0; i < Lanes.Count; i++)
            if (y >= Lanes[i].Top && y < Lanes[i].Bottom) return i;
        return -1;
    }
}

/// <summary>
/// How a finger differs from a mouse, in pixels and milliseconds. The app fills these in from the
/// phone's own settings (its touch slop, its touch-and-hold delay) and its screen density.
/// </summary>
public sealed class TouchSettings
{
    /// <summary>How far a finger may wander and still be a tap or a hold rather than a drag.</summary>
    public double SlopPixels { get; set; } = 24;

    /// <summary>How long a finger rests on a clip before the clip is picked up.</summary>
    public int LongPressMilliseconds { get; set; } = 400;

    public int DoubleTapMilliseconds { get; set; } = 300;
    public double DoubleTapSlopPixels { get; set; } = 80;

    /// <summary>How near a dragged clip's edge has to come to another edge, or the playhead, before it pulls.</summary>
    public double SnapRadiusPixels { get; set; } = 36;

    /// <summary>A lifted finger moving slower than this stops the scroll dead rather than letting it coast.</summary>
    public double MinFlingPixelsPerSecond { get; set; } = 400;

    /// <summary>Holding a clip this near the left or right edge scrolls the timeline under it.</summary>
    public double EdgeScrollPixels { get; set; } = 72;
}

/// <summary>
/// What a touch on the timeline means (2026-12-02). The desktop has a mouse with two buttons, a
/// wheel and a keyboard's Ctrl beside it; a phone has fingers. The rules:
///
/// <list type="bullet">
/// <item>One finger on the <b>ruler</b> moves the playhead, down and dragged. A double-tap plays from there.</item>
/// <item>One finger dragged along the <b>tracks</b> scrolls, and coasts when flicked.</item>
/// <item>A <b>tap</b> on a clip selects it; a tap in a gap clears the selection. A double-tap plays from there.</item>
/// <item><b>Press and hold</b> a clip and it is picked up; from then the finger carries it, onto
/// another track too, snapping as it goes. Lifting drops it.</item>
/// <item><b>Two fingers</b> zoom about the point between them, and scroll as that point moves.</item>
/// </list>
///
/// <para>
/// A clip never moves without the hold. On a phone the same finger scrolls, and a scroll that
/// knocked a clip out of place would also trim whatever it landed on, for good.
/// </para>
/// <para>
/// This class has no screen and no clock: the app's view feeds it each touch with the time it
/// happened, and calls <see cref="Tick"/> while <see cref="WantsTicks"/>. The tests feed it the same.
/// </para>
/// </summary>
public sealed class TimelineGestures
{
    private enum Mode { Idle, Scrub, Press, Pan, Carry, Pinch, Spent }

    private readonly PhoneEditor _editor;
    private readonly Viewport _view;
    private readonly Func<TimelineLayout> _layout;
    private readonly TouchSettings _touch;

    private readonly Dictionary<int, (double X, double Y)> _fingers = new();
    private Mode _mode = Mode.Idle;
    private int _first = -1;                    // the finger a one-finger gesture follows
    private double _downX, _downY;
    private long _downAt;
    private int _lane = -1;
    private ClipVisual? _pressed;
    private long? _holdAt;                      // when a resting finger becomes a hold
    private double _lastX;
    private double _grabSeconds;                // from the carried clip's start to the finger, in timeline seconds

    private long _lastTapAt = long.MinValue / 2;
    private double _lastTapX, _lastTapY;

    private double _pinchDistance, _pinchMiddle;

    // The last few places of a scrolling finger, to tell how fast it was going when it lifted.
    private readonly Queue<(long At, double X)> _trail = new();
    private double _flingVelocity;              // pixels a second, signed
    private long _flingAt;
    private long _edgeAt;

    public TimelineGestures(PhoneEditor editor, Viewport view, Func<TimelineLayout> layout, TouchSettings touch)
    {
        _editor = editor;
        _view = view;
        _layout = layout;
        _touch = touch;
    }

    /// <summary>The view should feel this.</summary>
    public Action<Haptic>? Haptics { get; set; }

    /// <summary>The view should draw again.</summary>
    public Action? Invalidate { get; set; }

    /// <summary>True while a clip is held under a finger.</summary>
    public bool IsCarrying => _mode == Mode.Carry;

    /// <summary>True while <see cref="Tick"/> has something to do: a hold to time, a scroll to coast, an edge to scroll at.</summary>
    public bool WantsTicks => _holdAt is not null || _flingVelocity != 0 || _mode == Mode.Carry;

    public void Down(int finger, double x, double y, long at)
    {
        _fingers[finger] = (x, y);
        if (_fingers.Count == 1)
        {
            _flingVelocity = 0;
            _first = finger;
            _downX = x;
            _downY = y;
            _downAt = at;
            _lastX = x;
            _trail.Clear();
            var layout = _layout();
            if (layout.InRuler(y))
            {
                _mode = Mode.Scrub;
                _editor.SeekTo(_view.SecondsAt(x));
            }
            else
            {
                _mode = Mode.Press;
                _lane = layout.LaneAt(y);
                _pressed = _lane >= 0 ? _editor.ClipAt(_lane, _view.SecondsAt(x)) : null;
                _holdAt = _pressed is not null ? at + _touch.LongPressMilliseconds : null;
            }
        }
        else if (_fingers.Count == 2 && _mode != Mode.Carry)
        {
            // A second finger turns whatever the first was doing into a zoom. A held clip stays held.
            _holdAt = null;
            _mode = Mode.Pinch;
            (_pinchDistance, _pinchMiddle) = Pinch();
        }
        Invalidate?.Invoke();
    }

    public void Move(int finger, double x, double y, long at)
    {
        if (!_fingers.ContainsKey(finger)) return;
        _fingers[finger] = (x, y);

        switch (_mode)
        {
            case Mode.Scrub when finger == _first:
                _editor.SeekTo(_view.SecondsAt(x));
                break;

            case Mode.Press when finger == _first:
                if (Distance(x, y, _downX, _downY) > _touch.SlopPixels)
                {
                    // Now it is a scroll. The timeline trails the finger by the slop and no more,
                    // however far the finger had got when that became clear.
                    _holdAt = null;
                    _mode = Mode.Pan;
                    _lastX = _downX + Math.Sign(x - _downX) * Math.Min(_touch.SlopPixels, Math.Abs(x - _downX));
                    _view.ScrollByPixels(x - _lastX);
                    _lastX = x;
                    _trail.Clear();
                    _trail.Enqueue((_downAt, _downX));
                    _trail.Enqueue((at, x));
                }
                else if (_holdAt is { } due && at >= due)
                {
                    PickUp();               // the hold came due while the view was busy: do not make it wait for a tick
                }
                break;

            case Mode.Pan when finger == _first:
                _view.ScrollByPixels(x - _lastX);
                _lastX = x;
                _trail.Enqueue((at, x));
                while (_trail.Count > 1 && at - _trail.Peek().At > 100) _trail.Dequeue();
                break;

            case Mode.Carry when finger == _first:
                Carry(x, y);
                break;

            case Mode.Pinch when _fingers.Count >= 2:
                // The moment that was between the fingers stays between them: zoom about where the
                // middle was, then follow it to where it is now.
                var (distance, middle) = Pinch();
                if (_pinchDistance > 1 && distance > 1) _view.ZoomAbout(_pinchMiddle, distance / _pinchDistance);
                _view.ScrollByPixels(middle - _pinchMiddle);
                _pinchDistance = distance;
                _pinchMiddle = middle;
                break;
        }
        Invalidate?.Invoke();
    }

    public void Up(int finger, double x, double y, long at)
    {
        if (!_fingers.Remove(finger)) return;

        switch (_mode)
        {
            case Mode.Scrub when finger == _first:
                if (WasTap(x, y, at) && IsSecondTap(x, y, at)) _editor.Play();    // the first tap put the playhead here already
                RememberTap(x, y, at, WasTap(x, y, at));
                _mode = Mode.Idle;
                break;

            case Mode.Press when finger == _first:
                _holdAt = null;
                double seconds = _view.SecondsAt(x);
                if (IsSecondTap(x, y, at)) _editor.PlayFrom(seconds);
                else _editor.Tap(_lane, seconds);
                RememberTap(x, y, at, true);
                _mode = Mode.Idle;
                break;

            case Mode.Pan when finger == _first:
                _flingVelocity = Velocity(at);
                if (Math.Abs(_flingVelocity) < _touch.MinFlingPixelsPerSecond) _flingVelocity = 0;
                _flingAt = at;
                _mode = Mode.Idle;
                break;

            case Mode.Carry when finger == _first:
                _editor.EndMove();
                Haptics?.Invoke(Haptic.Drop);
                _mode = _fingers.Count == 0 ? Mode.Idle : Mode.Spent;
                break;

            case Mode.Pinch:
                // One finger left of two: wait for it to lift too, rather than turn the tail of a
                // zoom into a scroll that jumps.
                _mode = _fingers.Count == 0 ? Mode.Idle : Mode.Spent;
                break;

            default:
                if (_fingers.Count == 0) _mode = Mode.Idle;
                break;
        }
        Invalidate?.Invoke();
    }

    /// <summary>Android took the touch away (a system gesture, a dialog). A held clip is dropped where it is.</summary>
    public void Cancel()
    {
        if (_mode == Mode.Carry) _editor.EndMove();
        _fingers.Clear();
        _holdAt = null;
        _flingVelocity = 0;
        _mode = Mode.Idle;
        Invalidate?.Invoke();
    }

    /// <summary>
    /// Lets time pass: a finger resting on a clip becomes a hold, a flicked scroll coasts and
    /// slows, and a clip held at the edge of the screen scrolls the timeline under it.
    /// </summary>
    public void Tick(long at)
    {
        if (_mode == Mode.Press && _holdAt is { } due && at >= due) PickUp();

        if (_flingVelocity != 0)
        {
            double dt = Math.Max(0, at - _flingAt) / 1000.0;
            _flingAt = at;
            _view.ScrollByPixels(_flingVelocity * dt);
            _flingVelocity *= Math.Exp(-dt / 0.325);                      // loses about two thirds of its speed every third of a second
            bool stuck = _flingVelocity > 0 ? _view.AtLeftEnd : _view.AtRightEnd;
            if (Math.Abs(_flingVelocity) < 40 || stuck) _flingVelocity = 0;
            Invalidate?.Invoke();
        }

        if (_mode == Mode.Carry && _fingers.TryGetValue(_first, out var finger))
        {
            double dt = Math.Clamp((at - _edgeAt) / 1000.0, 0, 0.1);
            _edgeAt = at;
            double edge = _touch.EdgeScrollPixels;
            double into = finger.X < edge ? edge - finger.X : finger.X > _view.WidthPixels - edge ? -(finger.X - (_view.WidthPixels - edge)) : 0;
            if (into != 0 && dt > 0)
            {
                // Deeper into the edge scrolls faster: up to about two screen widths a second.
                _view.ScrollByPixels(into / edge * _view.WidthPixels * 2 * dt);
                Carry(finger.X, finger.Y);
                Invalidate?.Invoke();
            }
        }
    }

    private void PickUp()
    {
        _holdAt = null;
        if (_pressed is null || !_editor.BeginMove(_pressed.Id)) { _mode = Mode.Pan; return; }
        _mode = Mode.Carry;
        _grabSeconds = _view.SecondsAt(_downX) - _pressed.StartSeconds;
        _edgeAt = _downAt;
        Haptics?.Invoke(Haptic.PickUp);
        Invalidate?.Invoke();
    }

    private void Carry(double x, double y)
    {
        int lane = _layout().LaneAt(y);
        bool snapped = _editor.DragMoveTo(lane, _view.SecondsAt(x) - _grabSeconds, _view.PixelsPerSecond, _touch.SnapRadiusPixels);
        if (snapped) Haptics?.Invoke(Haptic.Snap);
    }

    private (double Distance, double Middle) Pinch()
    {
        var two = _fingers.Values.Take(2).ToArray();
        return (Distance(two[0].X, two[0].Y, two[1].X, two[1].Y), (two[0].X + two[1].X) / 2);
    }

    private bool WasTap(double x, double y, long at)
        => Distance(x, y, _downX, _downY) <= _touch.SlopPixels && at - _downAt < _touch.LongPressMilliseconds;

    private bool IsSecondTap(double x, double y, long at)
        => at - _lastTapAt <= _touch.DoubleTapMilliseconds && Distance(x, y, _lastTapX, _lastTapY) <= _touch.DoubleTapSlopPixels;

    private void RememberTap(double x, double y, long at, bool tap)
    {
        // A second tap is spent: a third in a row starts over, rather than play, play again.
        if (!tap || IsSecondTap(x, y, at)) { _lastTapAt = long.MinValue / 2; return; }
        _lastTapAt = at;
        _lastTapX = x;
        _lastTapY = y;
    }

    private double Velocity(long at)
    {
        if (_trail.Count < 2) return 0;
        var oldest = _trail.Peek();
        var newest = _trail.Last();
        if (at - newest.At > 80) return 0;                      // the finger had stopped before it lifted
        double seconds = (newest.At - oldest.At) / 1000.0;
        return seconds <= 0 ? 0 : (newest.X - oldest.X) / seconds;
    }

    private static double Distance(double x1, double y1, double x2, double y2)
        => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));
}
