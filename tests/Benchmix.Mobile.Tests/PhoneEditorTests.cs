using Benchmix.Core;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// The phone's editor against the desktop's engine. Every position is checked in whole frames and
/// with <c>==</c>: a join is a join only when two frame numbers are the same, and a tolerance here
/// would pass the very near-misses that put a gap and two declicks where a splice should be.
/// </summary>
public class PhoneEditorTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    static long StartFrame(PhoneEditor e, ClipVisual v) => (long)Math.Round(v.StartSeconds * e.Session.SampleRate);
    static long EndFrame(PhoneEditor e, ClipVisual v) => (long)Math.Round(v.EndSeconds * e.Session.SampleRate);

    /// <summary>The ramp cut at 1.0 s and 2.0 s: three one-second clips.</summary>
    async Task<PhoneEditor> ThreePiecesAsync()
    {
        var e = await _s.EditorAsync();
        e.SeekTo(1.0); Assert.True(e.SplitAtPlayhead().Changed);
        e.SeekTo(2.0); Assert.True(e.SplitAtPlayhead().Changed);
        Assert.Equal(3, e.ClipsOn(0).Count);
        return e;
    }

    [Fact]
    public async Task A_new_project_runs_at_the_songs_own_rate_and_is_saved_at_once()
    {
        using var e = await _s.EditorAsync();
        Assert.Equal(44100, e.Session.SampleRate);
        Assert.Equal(44100, e.Session.Project.SampleRate);
        var clip = Assert.Single(e.ClipsOn(0));
        Assert.Equal(0, StartFrame(e, clip));
        Assert.Equal(SelfCheck.RampFrames, EndFrame(e, clip));
        Assert.True(File.Exists(e.ProjectPath), "A new project that is not on disk is lost if the app is closed before the first edit.");
        Assert.False(e.Dirty);
        Assert.Equal("Ramp", e.Session.Project.Tracks[0].Name);
        Assert.Equal(0, e.Session.Project.Tracks[0].Bpm);        // no tempo analysis on the phone
    }

    [Fact]
    public async Task Split_cuts_at_the_playhead_and_undo_and_redo_go_back_and_forth()
    {
        using var e = await _s.EditorAsync();
        e.SeekTo(1.25);
        var result = e.SplitAtPlayhead();
        Assert.True(result.Changed);
        var clips = e.ClipsOn(0);
        Assert.Equal(2, clips.Count);
        Assert.Equal(Scratch.Frame(1.25), EndFrame(e, clips[0]));
        Assert.Equal(EndFrame(e, clips[0]), StartFrame(e, clips[1]));
        Assert.Equal(0, clips[1].CrossfadeSeconds);              // a seam: nothing is done at it
        Assert.Equal("split", e.UndoLabel);
        Assert.True(e.Dirty);

        Assert.True(await e.UndoAsync());
        Assert.Single(e.ClipsOn(0));
        Assert.True(await e.RedoAsync());
        Assert.Equal(2, e.ClipsOn(0).Count);
    }

    [Fact]
    public async Task Split_with_nothing_under_the_playhead_changes_nothing_and_leaves_no_undo_step_to_trip_over()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 1.5);
        e.DeleteSelection();
        e.SeekTo(1.5);                                           // in the gap
        var result = e.SplitAtPlayhead();
        Assert.False(result.Changed);
        Assert.Equal(2, e.ClipsOn(0).Count);

        // The refused split took a snapshot; Undo must step over it and take back the delete.
        Assert.True(await e.UndoAsync());
        Assert.Equal(3, e.ClipsOn(0).Count);
    }

    [Fact]
    public async Task Delete_leaves_the_gap_and_moves_nothing()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 1.5);
        Assert.Single(e.SelectedIds);
        Assert.True(e.DeleteSelection().Changed);

        var clips = e.ClipsOn(0);
        Assert.Equal(2, clips.Count);
        Assert.True(Scratch.Frame(2.0) == StartFrame(e, clips[1]),
            "Deleting a clip moved the one after it. Nothing ripples: it would pull the rest of the song out of place.");
        Assert.Null(e.ClipAt(0, 1.5));
        Assert.Empty(e.SelectedIds);
        Assert.Contains("Clip deleted", e.Status);               // the phone says clip, not section
    }

    [Fact]
    public async Task Delete_with_nothing_selected_says_what_to_do()
    {
        using var e = await _s.EditorAsync();
        Assert.False(e.DeleteSelection().Changed);
        Assert.Equal("Tap a clip first, then Delete.", e.Status);
        Assert.False(e.CanUndo);
    }

    [Fact]
    public async Task A_dragged_clip_snaps_onto_the_end_of_the_one_before_and_that_join_is_crossfaded()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 1.5);
        e.DeleteSelection();
        var last = e.ClipsOn(0)[1];

        Assert.True(e.BeginMove(last.Id));
        // Proposed 20 ms after the first clip's end; at 100 px a second and a 36 px touch radius that is well inside the pull.
        bool ticked = e.DragMoveTo(0, 1.02, pixelsPerSecond: 100, snapRadiusPixels: 36);
        Assert.True(ticked, "The move snapped but did not report it: the phone would not tick.");
        Assert.Equal(1.0, e.SnapLineSeconds);
        Assert.True(e.EndMove().Changed);

        var clips = e.ClipsOn(0);
        Assert.True(EndFrame(e, clips[0]) == StartFrame(e, clips[1]),
            "The snapped clip is not on the very frame the first ends on: the engine sees a gap, with a declick either side, not a splice.");
        Assert.Equal(TimelineEditor.StandardCrossfadeSeconds, clips[1].CrossfadeSeconds);
        Assert.Null(e.SnapLineSeconds);
    }

    [Fact]
    public async Task With_snap_off_a_clip_lands_exactly_where_it_is_dropped()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 1.5);
        e.DeleteSelection();
        var last = e.ClipsOn(0)[1];

        e.SnapEnabled = false;
        e.BeginMove(last.Id);
        Assert.False(e.DragMoveTo(0, 1.02, 100, 36));
        e.EndMove();
        Assert.Equal(Scratch.Frame(1.02), StartFrame(e, e.ClipsOn(0)[1]));
        Assert.Equal(0, e.ClipsOn(0)[1].CrossfadeSeconds);       // a gap of 20 ms: no join
    }

    [Fact]
    public async Task A_finger_needs_a_wider_snap_than_a_mouse_and_gets_it()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 1.5);
        e.DeleteSelection();
        var last = e.ClipsOn(0)[1];

        // 0.25 s away at 100 px a second is 25 px: outside the desktop's 10 px, inside a 36 px touch radius.
        e.BeginMove(last.Id);
        Assert.True(e.DragMoveTo(0, 1.25, 100, 36));
        e.EndMove();
        Assert.Equal(Scratch.Frame(1.0), StartFrame(e, e.ClipsOn(0)[1]));

        await e.UndoAsync();
        last = e.ClipsOn(0)[1];
        e.BeginMove(last.Id);
        Assert.False(e.DragMoveTo(0, 1.25, 100, 10));           // the mouse's radius: too far to pull
        e.EndMove();
        Assert.Equal(Scratch.Frame(1.25), StartFrame(e, e.ClipsOn(0)[1]));
    }

    [Fact]
    public async Task A_clip_dropped_onto_another_trims_what_it_covered_for_good()
    {
        using var e = await _s.EditorAsync();
        e.SeekTo(1.0);
        e.SplitAtPlayhead();
        e.SnapEnabled = false;
        var second = e.ClipsOn(0)[1];

        e.BeginMove(second.Id);
        e.DragMoveTo(0, 0.5, 100, 36);
        e.EndMove();
        Assert.Equal(Scratch.Frame(0.5), EndFrame(e, e.ClipsOn(0)[0]));

        // Dragged off again, the covered half second stays gone, as on the desktop. He wants exactly this.
        second = e.ClipsOn(0)[1];
        e.BeginMove(second.Id);
        e.DragMoveTo(0, 1.0, 100, 36);
        e.EndMove();
        Assert.Equal(Scratch.Frame(0.5), EndFrame(e, e.ClipsOn(0)[0]));
        Assert.Null(e.ClipAt(0, 0.75));

        // Undo is the way back, one step per drop.
        await e.UndoAsync();
        await e.UndoAsync();
        Assert.Equal(Scratch.Frame(1.0), EndFrame(e, e.ClipsOn(0)[0]));
    }

    [Fact]
    public async Task Edits_and_undo_are_refused_while_a_clip_is_held()
    {
        using var e = await ThreePiecesAsync();
        var first = e.ClipsOn(0)[0];
        e.BeginMove(first.Id);

        e.SeekTo(1.5);
        Assert.False(e.SplitAtPlayhead().Changed);
        Assert.Equal("Let go of the clip first.", e.Status);
        Assert.False(e.DeleteSelection().Changed);
        Assert.False(await e.UndoAsync());
        Assert.Equal(3, e.ClipsOn(0).Count);
        e.EndMove();
    }

    [Fact]
    public async Task Autosave_waits_two_seconds_after_an_edit_and_never_runs_while_a_clip_is_held()
    {
        using var e = await _s.EditorAsync();
        var now = new DateTime(2026, 12, 2, 20, 0, 0, DateTimeKind.Utc);
        e.UtcNow = () => now;

        e.SeekTo(1.0);
        e.SplitAtPlayhead();
        Assert.False(e.AutosaveIfDue());
        now = now.AddSeconds(1.9);
        Assert.False(e.AutosaveIfDue());
        Assert.Single(ProjectStore.Load(e.ProjectPath).Project.Tracks[0].Clips);

        now = now.AddSeconds(0.1);
        Assert.True(e.AutosaveIfDue());
        Assert.False(e.Dirty);
        Assert.Equal(2, ProjectStore.Load(e.ProjectPath).Project.Tracks[0].Clips.Count);
        Assert.False(e.AutosaveIfDue());                        // nothing new to write

        // An edit, then a clip picked up before the two seconds are out: the project is mid-gesture.
        e.SeekTo(2.0);
        e.SplitAtPlayhead();
        e.BeginMove(e.ClipsOn(0)[2].Id);
        now = now.AddSeconds(10);
        Assert.False(e.AutosaveIfDue(), "The project was written while a clip was held: a half-finished drag is on disk.");
        e.EndMove();
        now = now.AddSeconds(2);
        Assert.True(e.AutosaveIfDue());
        Assert.Equal(3, ProjectStore.Load(e.ProjectPath).Project.Tracks[0].Clips.Count);
    }

    [Fact]
    public async Task A_version_is_kept_at_the_first_save_and_then_every_ten_minutes_not_at_every_autosave()
    {
        using var e = await _s.EditorAsync();
        // The project was made a moment ago by the real clock, with its first version; time is taken on from there.
        var now = DateTime.UtcNow.AddSeconds(5);
        e.UtcNow = () => now;
        Assert.Single(ProjectStore.Versions(e.ProjectPath));

        e.SeekTo(1.0); e.SplitAtPlayhead();
        now = now.AddSeconds(3);
        Assert.True(e.AutosaveIfDue());
        Assert.True(1 == ProjectStore.Versions(e.ProjectPath).Count,
            "An autosave a few seconds after the last version kept another: forty of them would push out a day's real versions in two minutes.");

        e.SeekTo(2.0); e.SplitAtPlayhead();
        now = now.AddMinutes(11);
        Assert.True(e.AutosaveIfDue());
        Assert.Equal(2, ProjectStore.Versions(e.ProjectPath).Count);
    }

    [Fact]
    public async Task Undo_changes_the_edit_and_not_where_one_is_listening()
    {
        using var e = await _s.EditorAsync();
        e.SeekTo(2.0);
        e.SplitAtPlayhead();
        e.SeekTo(0.7);
        Assert.True(await e.UndoAsync());
        Assert.True(Scratch.Frame(0.7) == e.Session.Engine.PositionFrames,
            "Undo moved the playhead: the next split would land somewhere other than where he is looking.");
        Assert.StartsWith("Undone: split", e.Status);
    }

    [Fact]
    public async Task What_was_selected_stays_selected_across_an_undo_when_it_is_still_there()
    {
        using var e = await ThreePiecesAsync();
        e.Tap(0, 0.5);
        var id = Assert.Single(e.SelectedIds);
        await e.UndoAsync();                                     // takes back the second split; the first clip is untouched
        Assert.Equal(id, Assert.Single(e.SelectedIds));
    }

    [Fact]
    public async Task Pause_stops_on_what_was_heard_drops_what_was_queued_and_keeps_where_play_started()
    {
        var phone = new FakePhone(Scratch.Rate) { LatencySeconds = 0.1 };
        using var e = await _s.EditorAsync(phone);
        Assert.False(e.Session.Engine.IsOffline);
        Assert.Same(phone, e.Output);

        e.PlayFrom(0.5);
        for (int i = 0; i < 40; i++) phone.Pull(1024);          // the device takes 40 blocks: 0.93 s
        long engineAt = e.Session.Engine.PositionFrames;
        Assert.Equal(Scratch.Frame(0.5) + 40 * 1024, engineAt);
        double heard = e.PlayheadSeconds;
        Assert.Equal(engineAt / (double)Scratch.Rate - 0.1, heard, 9);

        int droppedBefore = phone.Dropped;
        e.Pause();
        Assert.False(e.IsPlaying);
        Assert.True(Scratch.Frame(heard) == e.Session.Engine.PositionFrames,
            "Pause left the engine ahead of what was heard: Play would skip the tenth of a second the output still held.");
        Assert.Equal(droppedBefore + 1, phone.Dropped);

        e.ReturnToPlayStart();
        Assert.True(Scratch.Frame(0.5) == e.Session.Engine.PositionFrames,
            "The pause moved the place ↩ goes back to. It is where play started, not where it was paused.");
    }

    [Fact]
    public async Task Export_writes_what_can_be_heard_ends_two_seconds_after_it_and_puts_the_playhead_back()
    {
        using var e = await _s.EditorAsync();
        e.SeekTo(1.0);
        string path = Path.Combine(_s.Folder, "out.wav");
        var result = await e.RenderAsync(path, RenderFormat.Float32);

        Assert.True(File.Exists(path));
        Assert.Equal(SelfCheck.RampFrames + 2 * Scratch.Rate, result.Frames);
        Assert.Equal(Scratch.Frame(1.0), e.Session.Engine.PositionFrames);
        Assert.StartsWith("Exported 5.0s", e.Status);

        // Untouched and with the limiter off, the file is the song, sample for sample.
        e.LimiterEnabled = false;
        string exact = Path.Combine(_s.Folder, "exact.wav");
        await e.RenderAsync(exact, RenderFormat.Float32);
        var back = AudioClip.Load(exact, Scratch.Rate).Samples;
        var ramp = SelfCheck.Ramp();
        long wrong = 0;
        for (int i = 0; i < ramp.Length; i++) if (back[i] != ramp[i] / 32768f) wrong++;
        Assert.Equal(0, wrong);
    }

    [Fact]
    public async Task Export_refuses_when_there_is_nothing_to_hear()
    {
        using var e = await _s.EditorAsync();
        e.Tap(0, 1.0);
        e.DeleteSelection();
        Assert.Equal("Nothing to export yet: the tracks are empty.", e.NothingToExport());
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.RenderAsync(Path.Combine(_s.Folder, "none.wav"), RenderFormat.Pcm16));
        Assert.False(File.Exists(Path.Combine(_s.Folder, "none.wav")));
    }

    [Fact]
    public async Task The_limiter_switch_reaches_the_engine_and_is_one_undo_step()
    {
        using var e = await _s.EditorAsync();
        Assert.True(e.LimiterEnabled);                           // on by default, as on the desktop
        Assert.True(e.Session.Graph.LimiterEnabled);
        e.LimiterEnabled = false;
        Assert.False(e.Session.Graph.LimiterEnabled);
        Assert.True(e.Dirty);
        await e.UndoAsync();
        Assert.True(e.LimiterEnabled);
        Assert.True(e.Session.Graph.LimiterEnabled);
    }

    [Fact]
    public async Task A_project_reopens_as_it_was_left_with_its_zoom_scroll_and_playhead()
    {
        string path;
        using (var e = await _s.EditorAsync())
        {
            path = e.ProjectPath;
            e.SeekTo(1.0);
            e.SplitAtPlayhead();
            e.SeekTo(2.25);
            var view = new Viewport { WidthPixels = 1000, LengthSeconds = e.LengthSeconds };
            view.Restore(800, 0.5);
            e.SaveView(view);
            Assert.True(e.SaveNow());
        }

        using var again = await PhoneEditor.OpenAsync(path);
        Assert.Equal(2, again.ClipsOn(0).Count);
        Assert.Equal(44100, again.Session.SampleRate);
        var restored = new Viewport { WidthPixels = 1000 };
        again.RestoreView(restored);
        Assert.Equal(800, restored.PixelsPerSecond);
        Assert.Equal(0.5, restored.ScrollSeconds);
        Assert.Equal(Scratch.Frame(2.25), again.Session.Engine.PositionFrames);
        Assert.False(again.CanUndo);                             // history is not kept between visits, as on the desktop
    }

    [Fact]
    public async Task A_file_that_is_not_sound_is_refused_and_leaves_no_track_behind()
    {
        string junk = Path.Combine(_s.Folder, "notes.wav");
        File.WriteAllText(junk, "this is not a wave file");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PhoneEditor.CreateAsync(Path.Combine(_s.Folder, "junk", "junk.benchmix"), junk, null, 44100));
        Assert.Contains("notes.wav", ex.Message);
        Assert.False(File.Exists(Path.Combine(_s.Folder, "junk", "junk.benchmix")));
    }

    [Fact]
    public void The_status_line_speaks_of_clips_and_Undo_not_sections_and_Ctrl_Z()
    {
        Assert.Equal("Clip deleted. The gap is left as it is.", PhoneWords.Of("Section deleted. The gap is left as it is."));
        Assert.Equal("Deleted 3 clips. Undo puts them back.", PhoneWords.Of("Deleted 3 sections. Ctrl+Z puts them back."));
    }
}
