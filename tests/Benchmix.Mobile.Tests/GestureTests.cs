using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// Touches, as the phone's view hands them over: finger down, moved, lifted, each with its time.
/// This is the control he uses, driven the way he drives it; the methods behind it have tests of
/// their own (<see cref="PhoneEditorTests"/>), and a gesture that never reached them would pass
/// those and do nothing on the phone.
/// </summary>
public class GestureTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    const double Ruler = 40, Track = 250;           // a y on the ruler, a y on the one track

    sealed class Rig
    {
        public required PhoneEditor Editor;
        public required Viewport View;
        public required TimelineGestures Touch;
        public List<Haptic> Felt = new();
        public double X(double seconds) => View.XOf(seconds);
        public long Frame(double seconds) => (long)Math.Round(seconds * Editor.Session.SampleRate);
        public long StartFrame(int clip) => (long)Math.Round(Editor.ClipsOn(0)[clip].StartSeconds * Editor.Session.SampleRate);
        public long EndFrame(int clip) => (long)Math.Round(Editor.ClipsOn(0)[clip].EndSeconds * Editor.Session.SampleRate);
    }

    /// <summary>The three-second ramp at 400 px a second on a 1000 px screen: 1200 px of song, so it scrolls.</summary>
    async Task<Rig> RigAsync(bool gap = false)
    {
        var editor = await _s.EditorAsync();
        if (gap)
        {
            editor.SeekTo(1.0); editor.SplitAtPlayhead();
            editor.SeekTo(2.0); editor.SplitAtPlayhead();
            editor.Tap(0, 1.5);
            editor.DeleteSelection();                           // clips at 0-1 s and 2-3 s, a gap between
            editor.ClearSelection();
            editor.SeekTo(0);
        }
        var view = new Viewport { WidthPixels = 1000, LeftPadPixels = 0, LengthSeconds = editor.LengthSeconds };
        view.Restore(400, 0);
        var layout = new TimelineLayout { RulerTop = 0, RulerBottom = 80 };
        layout.Lanes.Add((100, 400));
        var touch = new TouchSettings { SlopPixels = 20, LongPressMilliseconds = 400, DoubleTapMilliseconds = 300, SnapRadiusPixels = 36, EdgeScrollPixels = 72 };
        var rig = new Rig { Editor = editor, View = view, Touch = new TimelineGestures(editor, view, () => layout, touch) };
        rig.Touch.Haptics = rig.Felt.Add;
        return rig;
    }

    [Fact]
    public async Task A_tap_on_a_clip_selects_it_and_a_tap_in_a_gap_clears_the_selection()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;

        r.Touch.Down(1, r.X(0.5), Track, 0);
        r.Touch.Up(1, r.X(0.5), Track, 80);
        Assert.Equal(r.Editor.ClipsOn(0)[0].Id, Assert.Single(r.Editor.SelectedIds));

        r.Touch.Down(1, r.X(1.5), Track, 1000);
        r.Touch.Up(1, r.X(1.5), Track, 1080);
        Assert.Empty(r.Editor.SelectedIds);
        Assert.False(r.Editor.IsPlaying);                       // two taps a second apart are not a double-tap
    }

    [Fact]
    public async Task A_finger_dragged_along_the_track_scrolls_and_moves_no_clip()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        long startBefore = r.StartFrame(0);

        r.Touch.Down(1, 600, Track, 0);                         // on the clip itself
        r.Touch.Move(1, 500, Track, 40);
        r.Touch.Move(1, 300, Track, 300);
        r.Touch.Up(1, 300, Track, 500);                         // lifted at rest: no coasting

        // The timeline trails the finger by the 20 px slop and no more: 280 px of scroll for 300 px of finger.
        Assert.Equal(280 / 400.0, r.View.ScrollSeconds, 9);
        Assert.True(startBefore == r.StartFrame(0), "A scroll moved a clip. On a phone the same finger scrolls; it must never carry anything.");
        Assert.False(r.Editor.IsMoving);
        Assert.False(r.Editor.CanUndo, "A scroll left an undo step behind.");
        Assert.Empty(r.Editor.SelectedIds);
        Assert.Empty(r.Felt);
        Assert.False(r.Touch.WantsTicks);
    }

    [Fact]
    public async Task Press_and_hold_picks_a_clip_up_the_finger_carries_it_and_lifting_drops_it_snapped()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;

        r.Touch.Down(1, r.X(2.5), Track, 0);                    // the middle of the second clip
        Assert.True(r.Touch.WantsTicks);
        r.Touch.Tick(399);
        Assert.False(r.Touch.IsCarrying);
        r.Touch.Tick(400);
        Assert.True(r.Touch.IsCarrying);
        Assert.Equal(new[] { Haptic.PickUp }, r.Felt);

        // Carried left until its start is 20 ms past the first clip's end: 8 px at this zoom, inside the 36 px pull.
        r.Touch.Move(1, r.X(1.52), Track, 700);
        Assert.Equal(new[] { Haptic.PickUp, Haptic.Snap }, r.Felt);
        Assert.Equal(1.0, r.Editor.SnapLineSeconds);
        r.Touch.Move(1, r.X(1.51), Track, 720);                 // still snapped: one tick, not one a pixel
        Assert.Equal(2, r.Felt.Count);

        r.Touch.Up(1, r.X(1.51), Track, 900);
        Assert.Equal(new[] { Haptic.PickUp, Haptic.Snap, Haptic.Drop }, r.Felt);
        Assert.False(r.Editor.IsMoving);
        Assert.True(r.EndFrame(0) == r.StartFrame(1),
            "Dropped while snapped, the clip is not on the frame the other ends on: no splice, a gap with a click either side.");
        Assert.Equal(r.Editor.ClipsOn(0)[1].Id, Assert.Single(r.Editor.SelectedIds));
        Assert.Equal("move clip", r.Editor.UndoLabel);
    }

    [Fact]
    public async Task A_resting_finger_that_wanders_before_the_hold_is_due_scrolls_instead()
    {
        var r = await RigAsync();
        using var _ = r.Editor;

        r.Touch.Down(1, 600, Track, 0);
        r.Touch.Move(1, 570, Track, 150);                       // 30 px: past the 20 px slop
        r.Touch.Tick(500);
        Assert.False(r.Touch.IsCarrying);
        Assert.False(r.Editor.IsMoving);
        r.Touch.Move(1, 470, Track, 550);
        r.Touch.Up(1, 470, Track, 800);
        Assert.Equal(110 / 400.0, r.View.ScrollSeconds, 9);     // 130 px of finger, less the 20 px slop
        Assert.Empty(r.Felt);
    }

    [Fact]
    public async Task A_hold_in_a_gap_picks_nothing_up()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        r.Touch.Down(1, r.X(1.5), Track, 0);
        Assert.False(r.Touch.WantsTicks);
        r.Touch.Tick(600);
        Assert.False(r.Touch.IsCarrying);
        r.Touch.Up(1, r.X(1.5), Track, 700);
        Assert.False(r.Editor.CanUndo && r.Editor.UndoLabel == "move clip");
    }

    [Fact]
    public async Task A_finger_on_the_ruler_moves_the_playhead_and_a_double_tap_plays()
    {
        var r = await RigAsync();
        using var _ = r.Editor;

        r.Touch.Down(1, r.X(1.2), Ruler, 0);
        Assert.Equal(r.Frame(1.2), r.Editor.Session.Engine.PositionFrames);
        r.Touch.Move(1, r.X(1.8), Ruler, 200);
        Assert.Equal(r.Frame(1.8), r.Editor.Session.Engine.PositionFrames);
        r.Touch.Up(1, r.X(1.8), Ruler, 600);
        Assert.False(r.Editor.IsPlaying);
        Assert.Equal(0, r.View.ScrollSeconds);                  // the ruler does not scroll

        r.Touch.Down(1, r.X(0.9), Ruler, 2000);
        r.Touch.Up(1, r.X(0.9), Ruler, 2060);
        Assert.False(r.Editor.IsPlaying);
        r.Touch.Down(1, r.X(0.9), Ruler, 2200);
        r.Touch.Up(1, r.X(0.9), Ruler, 2260);
        Assert.True(r.Editor.IsPlaying);
        Assert.Equal(r.Frame(0.9), r.Editor.Session.Engine.PositionFrames);
    }

    [Fact]
    public async Task A_double_tap_on_a_track_plays_from_there()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        r.Touch.Down(1, r.X(0.75), Track, 0);
        r.Touch.Up(1, r.X(0.75), Track, 60);
        Assert.False(r.Editor.IsPlaying);
        r.Touch.Down(1, r.X(0.75), Track, 220);
        r.Touch.Up(1, r.X(0.75), Track, 280);
        Assert.True(r.Editor.IsPlaying);
        Assert.Equal(r.Frame(0.75), r.Editor.Session.Engine.PositionFrames);

        // A third tap straight after is a tap again, not another start.
        r.Editor.Pause();
        r.Touch.Down(1, r.X(0.75), Track, 400);
        r.Touch.Up(1, r.X(0.75), Track, 460);
        Assert.False(r.Editor.IsPlaying);
    }

    [Fact]
    public async Task Two_fingers_zoom_about_the_point_between_them()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        double under = r.View.SecondsAt(500);

        r.Touch.Down(1, 400, Track, 0);
        r.Touch.Down(2, 600, Track, 10);
        r.Touch.Move(1, 300, Track, 100);
        r.Touch.Move(2, 700, Track, 100);                       // twice as far apart
        Assert.Equal(800, r.View.PixelsPerSecond, 6);
        Assert.Equal(under, r.View.SecondsAt(500), 9);

        r.Touch.Up(2, 700, Track, 200);
        r.Touch.Move(1, 100, Track, 300);                       // the finger left over does not scroll the tail of a zoom
        Assert.Equal(under, r.View.SecondsAt(500), 9);
        r.Touch.Up(1, 100, Track, 400);
        Assert.Empty(r.Editor.SelectedIds);                     // and lifting it is not a tap
        Assert.False(r.Editor.CanUndo);
    }

    [Fact]
    public async Task A_flick_coasts_slows_and_stops()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        r.View.Restore(2000, 0);                                // zoomed in: plenty of room to coast

        r.Touch.Down(1, 800, Track, 0);
        r.Touch.Move(1, 700, Track, 20);
        r.Touch.Move(1, 600, Track, 40);
        r.Touch.Move(1, 500, Track, 60);
        r.Touch.Up(1, 500, Track, 62);                          // still moving at 5000 px a second
        double atLift = r.View.ScrollSeconds;
        Assert.True(r.Touch.WantsTicks);

        r.Touch.Tick(100);
        double afterOne = r.View.ScrollSeconds;
        Assert.True(afterOne > atLift, "The scroll stopped dead when the finger lifted.");

        long t = 100;
        while (r.Touch.WantsTicks && t < 10_000) { t += 16; r.Touch.Tick(t); }
        Assert.False(r.Touch.WantsTicks);
        Assert.True(t < 5_000, "The coast never came to rest.");
        Assert.True(r.View.ScrollSeconds > afterOne);

        // A finger put down stops a coast at once.
        r.Touch.Down(1, 800, Track, 20_000);
        r.Touch.Move(1, 600, Track, 20_020);
        r.Touch.Up(1, 600, Track, 20_022);
        Assert.True(r.Touch.WantsTicks);
        r.Touch.Down(1, 500, Track, 20_040);
        Assert.False(r.Touch.WantsTicks && !r.Touch.IsCarrying && r.Editor.ClipAt(0, r.View.SecondsAt(500)) is null);
        double held = r.View.ScrollSeconds;
        r.Touch.Tick(20_100);
        Assert.Equal(held, r.View.ScrollSeconds);
        r.Touch.Up(1, 500, Track, 20_120);
    }

    [Fact]
    public async Task A_second_finger_does_not_shake_a_held_clip_loose()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        r.Touch.Down(1, r.X(2.5), Track, 0);
        r.Touch.Tick(400);
        Assert.True(r.Touch.IsCarrying);

        r.Touch.Down(2, 100, Track, 500);
        r.Touch.Move(2, 150, Track, 550);
        Assert.True(r.Touch.IsCarrying);
        Assert.Equal(400, r.View.PixelsPerSecond);              // and it is not a zoom
        r.Touch.Up(2, 150, Track, 600);
        Assert.True(r.Touch.IsCarrying);
        r.Touch.Up(1, r.X(2.5), Track, 700);
        Assert.False(r.Editor.IsMoving);
    }

    [Fact]
    public async Task A_touch_taken_away_by_the_system_drops_the_clip_and_leaves_nothing_held()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        r.Touch.Down(1, r.X(2.5), Track, 0);
        r.Touch.Tick(400);
        r.Touch.Move(1, r.X(2.3), Track, 500);
        r.Touch.Cancel();
        Assert.False(r.Touch.IsCarrying);
        Assert.False(r.Editor.IsMoving, "A clip was left held after the touch ended: every edit would be refused until the app restarted.");
        Assert.True(r.Editor.SplitAtPlayhead().Changed || r.Editor.Status != "Let go of the clip first.");
    }

    [Fact]
    public async Task A_clip_held_at_the_edge_of_the_screen_scrolls_the_timeline_under_it()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        r.View.Restore(1000, 0);                                // 3 s of song is 3000 px: more than a screen
        r.Editor.SnapEnabled = false;

        r.Touch.Down(1, r.X(0.5), Track, 0);                    // the first clip, 0 to 1 s
        r.Touch.Tick(400);
        Assert.True(r.Touch.IsCarrying);
        r.Touch.Move(1, 990, Track, 500);                       // into the right-hand edge
        double scrollBefore = r.View.ScrollSeconds;
        long startBefore = r.StartFrame(0);
        r.Touch.Tick(600);
        r.Touch.Tick(700);
        Assert.True(r.View.ScrollSeconds > scrollBefore, "Holding a clip at the edge did not scroll: it can only ever be moved one screen.");
        r.Touch.Up(1, 990, Track, 800);

        var moved = r.Editor.ClipsOn(0).Single(c => r.Editor.SelectedIds.Contains(c.Id));
        Assert.True((long)Math.Round(moved.StartSeconds * 44100) > startBefore);
        // It stayed under the finger: the grab point, half a second in, is where the finger is.
        Assert.Equal(r.View.SecondsAt(990), moved.StartSeconds + 0.5, 2);
    }
}
