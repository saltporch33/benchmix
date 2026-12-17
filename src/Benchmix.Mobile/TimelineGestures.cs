namespace Benchmix.Mobile;

/// <summary>A tick to give through the phone's vibration motor, so a hold and a snap are felt.</summary>
public enum Haptic { PickUp, Snap, Drop }

/// <summary>The two buttons on a track's header.</summary>
public enum LaneButton { None, Mute, Solo }

/// <summary>Where the overview, the ruler and the tracks are on the screen, top to bottom, in pixels.</summary>
public sealed class TimelineLayout
{
    /// <summary>
    /// The whole song in one strip, above the ruler (2026-12-05): a touch there moves the playhead
    /// to that moment and brings it into view, however far in the timeline is zoomed.
    /// </summary>
    public double OverviewTop { get; set; }
    public double OverviewBottom { get; set; }

    public double RulerTop { get; set; }
    public double RulerBottom { get; set; }

    /// <summary>Each track's lane, in the project's order. Its header strip is the top <see cref="HeaderHeight"/> of it.</summary>
    public List<(double Top, double Bottom)> Lanes { get; } = new();

    /// <summary>The strip along the top of each lane holding the track's name, M and S. No clip is drawn there.</summary>
    public double HeaderHeight { get; set; }

    /// <summary>Where M starts from the left edge, how wide M and S are, and the room between them.</summary>
    public double ButtonLeft { get; set; }
    public double ButtonWidth { get; set; }
    public double ButtonGap { get; set; }

    public bool InOverview(double y) => OverviewBottom > OverviewTop && y >= OverviewTop && y < OverviewBottom;

    public bool InRuler(double y) => y >= RulerTop && y < RulerBottom;

    /// <summary>The lane under a point, or -1 when it is on the ruler or below the last track.</summary>
    public int LaneAt(double y)
    {
        for (int i = 0; i < Lanes.Count; i++)
            if (y >= Lanes[i].Top && y < Lanes[i].Bottom) return i;
        return -1;
    }

    /// <summary>True when the point is in a lane's header strip rather than where its clips are.</summary>
    public bool InHeader(int lane, double y)
        => lane >= 0 && lane < Lanes.Count && y < Lanes[lane].Top + HeaderHeight;

    /// <summary>Where a lane's M or S is: left, top, right, bottom.</summary>
    public (double Left, double Top, double Right, double Bottom) ButtonRect(int lane, LaneButton which)
    {
        double left = ButtonLeft + (which == LaneButton.Solo ? ButtonWidth + ButtonGap : 0);
        double top = Lanes[lane].Top;
        return (left, top, left + ButtonWidth, top + HeaderHeight);
    }

    /// <summary>The button under a point, if the point is on a lane's M or S.</summary>
    public LaneButton ButtonAt(int lane, double x, double y)
    {
        if (!InHeader(lane, y) || ButtonWidth <= 0) return LaneButton.None;
        foreach (var which in new[] { LaneButton.Mute, LaneButton.Solo })
        {
            var r = ButtonRect(lane, which);
            if (x >= r.Left && x < r.Right) return which;
        }
        return LaneButton.None;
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

    /// <summary>How far either side of a selected clip's end a finger takes hold of that end, never more than a third of the clip.</summary>
    public double HandlePixels { get; set; } = 40;
}

/// <summary>
/// What a touch on the timeline means (2026-12-02; milestone 2, 2026-12-05). The desktop has a
/// mouse with two buttons, a wheel and a keyboard's Ctrl beside it; a phone has fingers. The rules:
///
/// <list type="bullet">
/// <item>One finger on the <b>overview</b> (the whole song in a strip on top) moves the playhead
/// there and brings it into view. A double-tap plays from there.</item>
/// <item>One finger on the <b>ruler</b> moves the playhead, down and dragged. A double-tap plays from there.</item>
/// <item>One finger dragged along the <b>tracks</b> scrolls, and coasts when flicked.</item>
/// <item>A <b>tap</b> on a clip selects it; a tap in a gap clears the selection. A double-tap plays from there.</item>
/// <item>A selected clip has a <b>handle</b> at each end: a finger that takes one and drags trims
/// the clip at that end. A tap on a handle is still a tap.</item>
/// <item>With <b>Loop</b> on (milestone 3) the handles sit at the outer ends of the loop the clip
/// belongs to, and a drag repeats the clip instead: out for more repeats, back for fewer.</item>
/// <item>With <b>Select</b> on (milestone 3) a tap adds a clip to the selection or takes it out.</item>
/// <item><b>Press and hold</b> a clip and it is picked up; from then the finger carries it, onto
/// the other track too, snapping as it goes. Lifting drops it. Held when it is one of several
/// selected, it carries them all.</item>
/// <item><b>M</b> and <b>S</b> on a track's header mute it and solo it.</item>
/// <item><b>Two fingers</b> zoom about the point between them, and scroll as that point moves.</item>
/// </list>
///
/// <para>
/// A clip never moves without the hold. On a phone the same finger scrolls, and a scroll that
/// knocked a clip out of place would also trim whatever it landed on, for good. A trim needs the
/// handle of a clip already selected, for the same reason.
/// </para>
/// <para>
/// This class has no screen and no clock: the app's view feeds it each touch with the time it
/// happened, and calls <see cref="Tick"/> while <see cref="WantsTicks"/>. The tests feed it the same.
/// </para>
/// </summary>
public sealed class TimelineGestures
{
    private enum Mode { Idle, Overview, Scrub, Press, Pan, Carry, Pinch, Button, HandlePress, Trim, Loop, Spent }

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
    private double _grabSeconds;                // from the carried clip's start, or the held end, to the finger, in timeline seconds
    private LaneButton _button;
    private Guid _handleClip;                   // the clip whose end a handle press took
    private bool _trimStart;                    // which end of it: true for the left
    private bool _handleLoops;                  // a loop handle (Loop on) rather than a trim handle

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

    /// <summary>True while one end of a clip is held under a finger.</summary>
    public bool IsTrimming => _mode == Mode.Trim;

    /// <summary>True while one end of a loop is held under a finger.</summary>
    public bool IsLooping => _mode == Mode.Loop;

    /// <summary>True while anything is held under a finger: a clip carried, or an end dragged.</summary>
    public bool IsHolding => _mode is Mode.Carry or Mode.Trim or Mode.Loop;

    /// <summary>The M or S a finger is on, for drawing it pressed; None otherwise.</summary>
    public (int Lane, LaneButton Button) PressedButton => _mode == Mode.Button ? (_lane, _button) : (-1, LaneButton.None);

    /// <summary>True while <see cref="Tick"/> has something to do: a hold to time, a scroll to coast, an edge to scroll at.</summary>
    public bool WantsTicks => _holdAt is not null || _flingVelocity != 0 || IsHolding;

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
            _pressed = null;
            var layout = _layout();
            if (layout.InOverview(y))
            {
                _mode = Mode.Overview;
                SeekFromOverview(x);
            }
            else if (layout.InRuler(y))
            {
                _mode = Mode.Scrub;
                _editor.SeekTo(_view.SecondsAt(x));
            }
            else
            {
                _lane = layout.LaneAt(y);
                _button = layout.ButtonAt(_lane, x, y);
                if (_button != LaneButton.None)
                {
                    _mode = Mode.Button;
                }
                else if (HandleAt(_lane, x, y) is { } handle)
                {
                    // A handle of the selected clip: a drag from here trims that end, or with Loop on
                    // pulls the loop out. Nothing moves until the finger does, so a tap here is still a tap.
                    _mode = Mode.HandlePress;
                    _handleClip = handle.Id;
                    _trimStart = handle.Start;
                    _handleLoops = handle.Loops;
                    _grabSeconds = _view.SecondsAt(x) - handle.EdgeSeconds;
                }
                else
                {
                    _mode = Mode.Press;
                    _pressed = _lane >= 0 && !layout.InHeader(_lane, y) ? _editor.ClipAt(_lane, _view.SecondsAt(x)) : null;
                    _holdAt = _pressed is not null ? at + _touch.LongPressMilliseconds : null;
                }
            }
        }
        else if (_fingers.Count == 2 && !IsHolding)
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
            case Mode.Overview when finger == _first:
                SeekFromOverview(x);
                break;

            case Mode.Scrub when finger == _first:
                _editor.SeekTo(_view.SecondsAt(x));
                break;

            case Mode.Button when finger == _first:
                // A finger that slides off the button has changed its mind.
                if (Distance(x, y, _downX, _downY) > _touch.SlopPixels) _mode = Mode.Spent;
                break;

            case Mode.HandlePress when finger == _first:
                if (Distance(x, y, _downX, _downY) > _touch.SlopPixels)
                {
                    if (_handleLoops ? _editor.BeginLoop(_handleClip, _trimStart) : _editor.BeginTrim(_handleClip, _trimStart))
                    {
                        _mode = _handleLoops ? Mode.Loop : Mode.Trim;
                        _edgeAt = at;
                        Drag(x);
                    }
                    else _mode = Mode.Spent;
                }
                break;

            case Mode.Trim when finger == _first:
            case Mode.Loop when finger == _first:
                Drag(x);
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
            case Mode.Overview when finger == _first:
            case Mode.Scrub when finger == _first:
                if (WasTap(x, y, at) && IsSecondTap(x, y, at)) _editor.Play();    // the first tap put the playhead here already
                RememberTap(x, y, at, WasTap(x, y, at));
                _mode = Mode.Idle;
                break;

            case Mode.Button when finger == _first:
                if (_button == LaneButton.Mute) _editor.ToggleMute(_lane);
                else if (_button == LaneButton.Solo) _editor.ToggleSolo(_lane);
                _mode = Mode.Idle;
                break;

            case Mode.HandlePress when finger == _first:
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

            // Where the finger lifts is where it is let go: the last move before the lift is not
            // always at the same place (found 2026-12-05: a trim let go 4 px short of the finger).
            case Mode.Carry when finger == _first:
                Carry(x, y);
                _editor.EndMove();
                Haptics?.Invoke(Haptic.Drop);
                _mode = _fingers.Count == 0 ? Mode.Idle : Mode.Spent;
                break;

            case Mode.Trim when finger == _first:
                Trim(x);
                _editor.EndTrim();
                _mode = _fingers.Count == 0 ? Mode.Idle : Mode.Spent;
                break;

            case Mode.Loop when finger == _first:
                Loop(x);
                _editor.EndLoop();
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

    /// <summary>Android took the touch away (a system gesture, a dialog). A held clip, or a held end, is let go where it is.</summary>
    public void Cancel()
    {
        if (IsHolding) _editor.LetGo();
        _fingers.Clear();
        _holdAt = null;
        _flingVelocity = 0;
        _mode = Mode.Idle;
        Invalidate?.Invoke();
    }

    /// <summary>
    /// Lets time pass: a finger resting on a clip becomes a hold, a flicked scroll coasts and
    /// slows, and a clip or an end held at the edge of the screen scrolls the timeline under it.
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

        if (IsHolding && _fingers.TryGetValue(_first, out var finger))
        {
            double dt = Math.Clamp((at - _edgeAt) / 1000.0, 0, 0.1);
            _edgeAt = at;
            double edge = _touch.EdgeScrollPixels;
            double into = finger.X < edge ? edge - finger.X : finger.X > _view.WidthPixels - edge ? -(finger.X - (_view.WidthPixels - edge)) : 0;
            if (into != 0 && dt > 0)
            {
                // Deeper into the edge scrolls faster: up to about two screen widths a second.
                _view.ScrollByPixels(into / edge * _view.WidthPixels * 2 * dt);
                if (_mode == Mode.Carry) Carry(finger.X, finger.Y); else Drag(finger.X);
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

    /// <summary>The held end stays under the finger, where it was taken hold of.</summary>
    private void Trim(double x)
    {
        double edge = _view.SecondsAt(x) - _grabSeconds;
        bool snapped = _editor.DragTrimTo(edge, _view.PixelsPerSecond, _touch.SnapRadiusPixels);
        if (snapped) Haptics?.Invoke(Haptic.Snap);
    }

    /// <summary>The held end of the loop stays under the finger; each repeat gained or lost ticks.</summary>
    private void Loop(double x)
    {
        if (_editor.DragLoopTo(_view.SecondsAt(x) - _grabSeconds)) Haptics?.Invoke(Haptic.Snap);
    }

    private void Drag(double x)
    {
        if (_mode == Mode.Loop) Loop(x); else Trim(x);
    }

    /// <summary>
    /// The handle under a point: one end of the one clip selected on that lane — or, with Loop on,
    /// one outer end of the loop it belongs to. Each reaches <see cref="TouchSettings.HandlePixels"/>
    /// either side of its end, but no further in than a third of what it spans, so the middle of a
    /// short clip is still the clip.
    /// </summary>
    private (Guid Id, bool Start, double EdgeSeconds, bool Loops)? HandleAt(int lane, double x, double y)
    {
        if (lane < 0 || _layout().InHeader(lane, y) || _editor.SelectedIds.Count != 1) return null;
        if (_editor.LoopMode)
        {
            if (_editor.LoopHandles() is not { } ends || ends.TrackIndex != lane) return null;
            return Nearer(x, ends.StartSeconds, ends.EndSeconds) switch
            {
                true => (ends.FirstId, true, ends.StartSeconds, true),
                false => (ends.LastId, false, ends.EndSeconds, true),
                null => null,
            };
        }
        foreach (var clip in _editor.ClipsOn(lane))
        {
            if (!clip.Selected) continue;
            return Nearer(x, clip.StartSeconds, clip.EndSeconds) switch
            {
                true => (clip.Id, true, clip.StartSeconds, false),
                false => (clip.Id, false, clip.EndSeconds, false),
                null => null,
            };
        }
        return null;
    }

    /// <summary>True when a point takes hold of the start of a span, false the end, null neither.</summary>
    private bool? Nearer(double x, double startSeconds, double endSeconds)
    {
        double x0 = _view.XOf(startSeconds), x1 = _view.XOf(endSeconds);
        double reach = Math.Min(_touch.HandlePixels, (x1 - x0) / 3);
        double toStart = Math.Abs(x - x0), toEnd = Math.Abs(x - x1);
        bool nearStart = toStart <= _touch.HandlePixels && x <= x0 + reach;
        bool nearEnd = toEnd <= _touch.HandlePixels && x >= x1 - reach;
        if (nearStart && (!nearEnd || toStart <= toEnd)) return true;
        if (nearEnd) return false;
        return null;
    }

    private void SeekFromOverview(double x)
    {
        double at = _view.OverviewSecondsAt(x);
        _view.CenterOn(at);                 // the view first: the seek tells the screen, and it should find both done
        _editor.SeekTo(at);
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
