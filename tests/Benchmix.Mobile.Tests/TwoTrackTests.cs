using Benchmix.Core;
using Benchmix.Core.Model;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// Milestone 2 (2026-12-05) and the fixes from his report on milestone 1, through the touches he
/// makes: the second track, M and S on each lane, a clip carried onto the other track, trimming a
/// clip by its handles, the overview, and ↩ tapped twice.
/// </summary>
public class TwoTrackTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    // The overview on top, the ruler under it, then two lanes, each with a 40 px header: M at 10-60, S at 70-120.
    const double Overview = 30, Ruler = 90, Header1 = 160, Body1 = 300, Header2 = 480, Body2 = 600;
    const double M = 35, S = 95;

    sealed class Rig
    {
        public required PhoneEditor Editor;
        public required Viewport View;
        public required TimelineLayout Layout;
        public required TimelineGestures Touch;
        public List<Haptic> Felt = new();
        public double X(double seconds) => View.XOf(seconds);
        public long Frame(double seconds) => (long)Math.Round(seconds * Editor.Session.SampleRate);
        public long StartFrame(int track, int clip) => (long)Math.Round(Editor.ClipsOn(track)[clip].StartSeconds * Editor.Session.SampleRate);
        public long EndFrame(int track, int clip) => (long)Math.Round(Editor.ClipsOn(track)[clip].EndSeconds * Editor.Session.SampleRate);
        public long Playhead => Editor.Session.Engine.PositionFrames;
    }

    /// <summary>The three-second ramp at 400 px a second on a 1000 px screen, optionally cut to 0-1 s and 2-3 s.</summary>
    async Task<Rig> RigAsync(bool gap = false, FakePhone? phone = null)
    {
        var editor = await _s.EditorAsync(phone);
        if (gap)
        {
            editor.SeekTo(1.0); editor.SplitAtPlayhead();
            editor.SeekTo(2.0); editor.SplitAtPlayhead();
            editor.Tap(0, 1.5);
            editor.DeleteSelection();
            editor.ClearSelection();
            editor.SeekTo(0);
        }
        var view = new Viewport { WidthPixels = 1000, LeftPadPixels = 0, OverviewPadPixels = 0, LengthSeconds = editor.LengthSeconds };
        view.Restore(400, 0);
        var layout = new TimelineLayout
        {
            OverviewTop = 0, OverviewBottom = 60, RulerTop = 60, RulerBottom = 120,
            HeaderHeight = 40, ButtonLeft = 10, ButtonWidth = 50, ButtonGap = 10,
        };
        layout.Lanes.Add((140, 440));
        layout.Lanes.Add((460, 760));
        var touch = new TouchSettings { SlopPixels = 20, LongPressMilliseconds = 400, DoubleTapMilliseconds = 300, SnapRadiusPixels = 36, EdgeScrollPixels = 72, HandlePixels = 30 };
        var rig = new Rig { Editor = editor, View = view, Layout = layout, Touch = new TimelineGestures(editor, view, () => layout, touch) };
        rig.Touch.Haptics = rig.Felt.Add;
        return rig;
    }

    void Tap(Rig r, double x, double y, long at)
    {
        r.Touch.Down(1, x, y, at);
        r.Touch.Up(1, x, y, at + 60);
    }

    // ---------------------------------------------------------------- the second track

    [Fact]
    public async Task A_new_project_has_a_second_empty_track_and_one_made_before_milestone_2_gets_it_when_opened()
    {
        using (var e = await _s.EditorAsync())
        {
            Assert.Equal(PhoneEditor.TrackLanes, e.TrackCount);
            Assert.Equal("Ramp", e.TrackInfo(0).Name);
            Assert.Equal("Track 2", e.TrackInfo(1).Name);
            Assert.Empty(e.ClipsOn(1));
            Assert.False(e.CanUndo);
            Assert.Equal(2, ProjectStore.Load(e.ProjectPath).Project.Tracks.Count);
        }

        // A project as milestone 1 wrote it: the song's track and nothing else.
        string old = Path.Combine(_s.Folder, "old", "old" + ProjectStore.Extension);
        using (var s = ProjectSession.CreateOffline(Scratch.Rate))
        {
            var t = s.AddEmptyTrack();
            t.Name = "Ramp";
            t.SourcePath = _s.Ramp();
            t.Clips.Add(new ClipModel { SourcePath = t.SourcePath });
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            ProjectStore.Save(s.Project, old);
        }
        using var opened = await PhoneEditor.OpenAsync(old);
        Assert.Equal(2, opened.TrackCount);
        Assert.Empty(opened.ClipsOn(1));
        Assert.Single(opened.ClipsOn(0));
        Assert.False(opened.CanUndo, "Opening a project left an undo step: the second track is not an edit.");
    }

    [Fact]
    public async Task A_clip_held_and_carried_onto_track_2_lands_there_on_the_same_frames_and_undo_brings_it_back()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        r.Editor.SeekTo(1.0); r.Editor.SplitAtPlayhead();
        r.Editor.SeekTo(2.0); r.Editor.SplitAtPlayhead();
        r.Editor.SeekTo(0);
        long start = r.StartFrame(0, 1), end = r.EndFrame(0, 1);

        r.Touch.Down(1, r.X(1.5), Body1, 0);
        r.Touch.Tick(400);
        Assert.True(r.Touch.IsCarrying);
        r.Touch.Move(1, r.X(1.5), Body2, 500);                  // straight down onto track 2
        r.Touch.Up(1, r.X(1.5), Body2, 700);

        Assert.Equal(2, r.Editor.ClipsOn(0).Count);
        var moved = Assert.Single(r.Editor.ClipsOn(1));
        Assert.True(start == r.StartFrame(1, 0) && end == r.EndFrame(1, 0),
            "Carried straight down, the clip moved in time: it no longer lines up with the song it came out of.");
        Assert.Equal(moved.Id, Assert.Single(r.Editor.SelectedIds));
        Assert.Equal(1, r.Editor.ActiveTrack);
        Assert.Contains("Track 2", r.Editor.Status);
        Assert.DoesNotContain("tempo", r.Editor.Status);         // the desktop's words: the phone has no tempo to take

        await r.Editor.UndoAsync();
        Assert.Equal(3, r.Editor.ClipsOn(0).Count);
        Assert.Empty(r.Editor.ClipsOn(1));
    }

    // ---------------------------------------------------------------- M and S

    [Fact]
    public async Task M_on_a_lane_mutes_its_track_in_the_engine_and_in_an_export_and_is_one_undo_step()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var song = r.Editor.Session.Project.Tracks[0];

        Tap(r, M, Header1, 0);
        Assert.True(song.Muted);
        Assert.True(r.Editor.Session.VoiceFor(song)!.Muted, "M lit up but the engine still plays the track: what is heard is not what is shown.");
        Assert.False(r.Editor.TrackInfo(0).Heard);
        Assert.NotNull(r.Editor.NothingToExport());             // the only clip is on the muted track
        Assert.Equal("mute Ramp", r.Editor.UndoLabel);
        Assert.Empty(r.Editor.SelectedIds);
        Assert.Equal(0d, r.View.ScrollSeconds);                 // the press scrolled nothing

        // A finger that slides off the button changes its mind.
        r.Touch.Down(1, M, Header1, 1000);
        r.Touch.Move(1, M + 100, Header1, 1050);
        r.Touch.Up(1, M + 100, Header1, 1100);
        Assert.True(song.Muted);

        await r.Editor.UndoAsync();
        Assert.False(r.Editor.Session.Project.Tracks[0].Muted);
        Assert.False(r.Editor.Session.VoiceFor(r.Editor.Session.Project.Tracks[0])!.Muted);
    }

    [Fact]
    public async Task S_hears_only_its_track_S_on_the_other_moves_the_solo_and_S_again_ends_it()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var tracks = r.Editor.Session.Project.Tracks;

        Tap(r, S, Header2, 0);
        Assert.True(tracks[1].Soloed);
        Assert.False(r.Editor.TrackInfo(0).Heard);
        Assert.True(r.Editor.Session.VoiceFor(tracks[0])!.Muted);
        Assert.DoesNotContain("Ctrl", r.Editor.Status);

        Tap(r, S, Header1, 1000);
        Assert.True(tracks[0].Soloed);
        Assert.False(tracks[1].Soloed);
        Assert.True(r.Editor.TrackInfo(0).Heard);

        Tap(r, S, Header1, 2000);
        Assert.False(tracks[0].Soloed || tracks[1].Soloed);
        Assert.True(r.Editor.TrackInfo(0).Heard && r.Editor.TrackInfo(1).Heard);
    }

    [Fact]
    public async Task An_export_with_the_second_track_muted_ends_where_the_first_does()
    {
        using var e = await _s.EditorAsync();
        e.LimiterEnabled = false;
        e.SeekTo(2.0);
        e.SplitAtPlayhead();
        var last = e.ClipsOn(0)[1];
        e.SeekTo(0);
        e.BeginMove(last.Id);
        e.DragMoveTo(1, 2.0, 400, 36);
        e.EndMove();
        Assert.Single(e.ClipsOn(1));

        e.ToggleMute(1);
        string path = Path.Combine(_s.Folder, "muted.wav");
        var result = await e.RenderAsync(path, RenderFormat.Float32);
        Assert.Equal(Scratch.Frame(2.0) + Scratch.Frame(2.0), result.Frames);   // to 2 s, where track 1 ends, and the 2 s tail
        Assert.Contains("Left out: Track 2 (muted)", e.Status);
    }

    // ---------------------------------------------------------------- trimming by the handles

    [Fact]
    public async Task A_selected_clips_handle_dragged_trims_that_end_and_a_tap_on_it_is_still_a_tap()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        Tap(r, r.X(2.5), Body1, 0);                              // select the clip from 2 s to 3 s
        var clip = r.Editor.ClipsOn(0)[1];
        Assert.True(clip.Selected);

        // A tap on its handle: still selected, nothing trimmed, no undo step.
        string? before = r.Editor.UndoLabel;
        Tap(r, r.X(2.0) + 5, Body1, 1000);
        Assert.Equal(clip.Id, Assert.Single(r.Editor.SelectedIds));
        Assert.Equal(before, r.Editor.UndoLabel);

        // Taken from 5 px inside its start and dragged to 2.5 s: the start follows the finger.
        r.Touch.Down(1, r.X(2.0) + 5, Body1, 2000);
        r.Touch.Move(1, r.X(2.5) + 5, Body1, 2100);
        Assert.True(r.Touch.IsTrimming);
        Assert.True(r.Editor.IsMoving, "While an end is held, other edits must wait, as while a clip is carried.");
        r.Touch.Up(1, r.X(2.5) + 5, Body1, 2200);
        Assert.False(r.Editor.IsMoving);
        Assert.Equal(r.Frame(2.5), r.StartFrame(0, 1));
        Assert.Equal(r.Frame(3.0), r.EndFrame(0, 1));
        Assert.Equal(0d, r.View.ScrollSeconds);                  // a trim is not a scroll
        Assert.Equal("trim clip start", r.Editor.UndoLabel);

        // The end it plays from moved with it: the audio stays where it was in time.
        var model = r.Editor.Session.Project.Tracks[0].Clips.Single(c => c.Id == clip.Id);
        Assert.Equal(r.Frame(2.5), r.Editor.Session.SecondsToFrames(model.SourceStartSeconds));

        await r.Editor.UndoAsync();
        Assert.Equal(r.Frame(2.0), r.StartFrame(0, 1));
    }

    [Fact]
    public async Task A_trimmed_end_snaps_to_the_playhead_and_stops_at_the_clip_beside_it()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        Tap(r, r.X(2.5), Body1, 0);
        r.Editor.SeekTo(2.7);                                    // stopped: the playhead pulls

        r.Touch.Down(1, r.X(3.0) - 5, Body1, 1000);              // the right-hand handle
        r.Touch.Move(1, r.X(2.71) - 5, Body1, 1100);             // 4 px from the playhead
        Assert.Equal(2.7, r.Editor.SnapLineSeconds);
        Assert.Contains(Haptic.Snap, r.Felt);
        r.Touch.Up(1, r.X(2.71) - 5, Body1, 1200);
        Assert.True(r.Frame(2.7) == r.EndFrame(0, 1), "Let go while snapped, the end is not on the playhead's frame.");
        Assert.Contains("snapped to the playhead", r.Editor.Status);

        // Its start dragged far to the left stops where the clip before it ends: it never eats into it.
        r.Touch.Down(1, r.X(2.0) + 5, Body1, 2000);
        r.Touch.Move(1, r.X(0.2), Body1, 2100);
        r.Touch.Up(1, r.X(0.2), Body1, 2200);
        Assert.True(r.EndFrame(0, 0) == r.StartFrame(0, 1), "The trim ran into the clip before it, or stopped short of it.");
        Assert.Equal(r.Frame(1.0), r.EndFrame(0, 0));
        Assert.Equal(2, r.Editor.ClipsOn(0).Count);
    }

    [Fact]
    public async Task A_trim_and_a_carried_clip_are_let_go_where_the_finger_lifts_not_where_it_last_moved()
    {
        // Found on the test phone, 2026-12-05: the last move before the lift was 4 px short of it,
        // and the trim was left there.
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        Tap(r, r.X(2.5), Body1, 0);
        r.Touch.Down(1, r.X(3.0) - 5, Body1, 1000);
        r.Touch.Move(1, r.X(2.8) - 5, Body1, 1100);
        r.Touch.Up(1, r.X(2.6) - 5, Body1, 1200);                 // lifted further on, with no move there
        Assert.True(r.Frame(2.6) == r.EndFrame(0, 1), "The trim was let go where the finger last moved, not where it lifted.");

        r.Touch.Down(1, r.X(0.5), Body1, 3000);
        r.Touch.Tick(3400);
        Assert.True(r.Touch.IsCarrying);
        r.Touch.Move(1, r.X(0.5), Body2, 3500);
        r.Touch.Up(1, r.X(0.75), Body2, 3600);                     // lifted a quarter second to the right
        Assert.Equal(r.Frame(0.25), r.StartFrame(1, 0));
    }

    [Fact]
    public async Task The_edge_of_a_clip_that_is_not_selected_has_no_handle_and_a_drag_there_scrolls()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        r.Touch.Down(1, r.X(2.0) + 5, Body1, 0);                 // where the handle would be, had the clip been tapped first
        r.Touch.Move(1, r.X(2.0) - 95, Body1, 100);
        r.Touch.Up(1, r.X(2.0) - 95, Body1, 400);
        Assert.Equal(r.Frame(2.0), r.StartFrame(0, 1));
        Assert.Equal(80 / 400.0, r.View.ScrollSeconds, 9);       // 100 px of finger, less the 20 px slop
        Assert.Equal("delete clip", r.Editor.UndoLabel);         // the rig's own last edit: no trim was made
    }

    // ---------------------------------------------------------------- the overview

    [Fact]
    public async Task A_touch_on_the_overview_moves_the_playhead_there_and_brings_it_to_the_middle_and_a_double_tap_plays()
    {
        var r = await RigAsync(phone: new FakePhone(Scratch.Rate));
        using var _ = r.Editor;
        double x = r.View.OverviewXOf(2.0);
        Assert.Equal(2.0 / (3 * 1.02) * 1000, x, 9);

        r.Touch.Down(1, x, Overview, 0);
        Assert.Equal(2.0, r.Editor.PlayheadSeconds, 6);
        Assert.Equal(500, r.View.XOf(2.0), 6);
        r.Touch.Move(1, r.View.OverviewXOf(1.0), Overview, 50);
        Assert.Equal(1.0, r.Editor.PlayheadSeconds, 6);
        r.Touch.Up(1, r.View.OverviewXOf(1.0), Overview, 80);
        Assert.False(r.Editor.IsPlaying);
        Assert.Empty(r.Editor.SelectedIds);

        Tap(r, r.View.OverviewXOf(1.0), Overview, 1000);
        Tap(r, r.View.OverviewXOf(1.0), Overview, 1150);
        Assert.True(r.Editor.IsPlaying);
        r.Editor.Pause();
    }

    [Fact]
    public void The_overview_spans_the_whole_project_and_a_touch_past_either_end_stays_inside_it()
    {
        var v = new Viewport { WidthPixels = 1000, OverviewPadPixels = 20, LengthSeconds = 100 };
        Assert.Equal(20, v.OverviewXOf(0), 9);
        Assert.Equal(20 + 960 / 1.02, v.OverviewXOf(100), 9);
        Assert.Equal(50, v.OverviewSecondsAt(v.OverviewXOf(50)), 9);
        Assert.Equal(0, v.OverviewSecondsAt(0));
        Assert.Equal(100, v.OverviewSecondsAt(1000));
    }

    // ---------------------------------------------------------------- following the playhead

    [Fact]
    public void While_playing_the_view_turns_the_page_at_the_right_edge_and_leaves_a_scroll_alone()
    {
        var v = new Viewport { WidthPixels = 1000, LeftPadPixels = 0, LengthSeconds = 60 };
        v.Restore(100, 0);

        Assert.False(v.Follow(1, playing: true));                // play starts with the playhead in view
        Assert.False(v.Follow(9.1, playing: true));              // 910 px: not yet
        Assert.True(v.Follow(9.3, playing: true));               // 930 px: past 92 %, the page turns
        Assert.Equal(120, v.XOf(9.3), 9);

        // A scroll while playing puts the playhead off the right of the screen: it is left there.
        v.ScrollByPixels(-200);                                  // the timeline moves 2 s on: 9.4 s is off the left edge
        double x = v.XOf(9.4);
        Assert.True(x < 0 || x > 920, $"the set-up did not put the playhead out of view (x = {x})");
        Assert.False(v.Follow(9.4, playing: true));
        Assert.Equal(x, v.XOf(9.4), 9);

        // Back in view, following starts again.
        v.Restore(100, 5);
        Assert.False(v.Follow(9.5, playing: true));
        Assert.True(v.Follow(14.3, playing: true));
        Assert.Equal(120, v.XOf(14.3), 9);
    }

    [Fact]
    public void Play_with_the_playhead_out_of_view_brings_it_in_and_a_held_clip_keeps_the_view_still()
    {
        var v = new Viewport { WidthPixels = 1000, LeftPadPixels = 0, LengthSeconds = 60 };
        v.Restore(100, 0);
        Assert.True(v.Follow(30, playing: true));
        Assert.Equal(120, v.XOf(30), 9);

        Assert.False(v.Follow(39.9, playing: true, holding: true));
        Assert.Equal(120, v.XOf(30), 9);

        Assert.False(v.Follow(40, playing: false));
        Assert.True(v.Follow(50, playing: true));                // a new play: out of view, so brought in
    }

    // ---------------------------------------------------------------- ↩ twice

    [Fact]
    public async Task Return_goes_back_to_where_play_started_and_a_second_tap_goes_to_0_00()
    {
        var phone = new FakePhone(Scratch.Rate);
        using var e = await _s.EditorAsync(phone);
        e.PlayFrom(1.0);
        for (int i = 0; i < 20; i++) phone.Pull(1024);
        e.Pause();
        Assert.True(e.Session.Engine.PositionFrames > Scratch.Frame(1.0));

        e.ReturnToPlayStart();
        Assert.Equal(Scratch.Frame(1.0), e.Session.Engine.PositionFrames);
        e.ReturnToPlayStart();
        Assert.True(e.Session.Engine.PositionFrames == 0, "A second ↩ did not go to 0:00 (his suggestion, 2026-12-05).");
        e.ReturnToPlayStart();
        Assert.Equal(0, e.Session.Engine.PositionFrames);

        // While playing, ↩ goes back to where play started, however near the start that was.
        e.PlayFrom(0.5);
        for (int i = 0; i < 5; i++) phone.Pull(1024);
        e.ReturnToPlayStart();
        Assert.False(e.IsPlaying);
        Assert.Equal(Scratch.Frame(0.5), e.Session.Engine.PositionFrames);
    }
}
