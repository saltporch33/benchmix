using Benchmix.Core;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// Milestone 3 (2026-12-17), "several at once": the Select button, Copy, Cut, Paste and Repeat,
/// carrying several clips with one hold, and the Loop button's handles. His list, 2026-12-02:
/// "looping chunks" and "copy/pasting chunks including multi-select". The rules are the desktop's,
/// run through its own code; what these tests prove is that the phone's buttons and touches reach
/// that code and land clips on the frames it says. Positions are whole frames, compared with ==.
/// </summary>
public class SeveralAtOnceTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    // The ruler under the overview, then two lanes with 40 px headers; the bodies are where clips are touched.
    const double Body1 = 300, Body2 = 600, Gap1 = 160;

    sealed class Rig
    {
        public required PhoneEditor Editor;
        public required Viewport View;
        public required TimelineGestures Touch;
        public List<Haptic> Felt = new();
        public double X(double seconds) => View.XOf(seconds);
        public long Frame(double seconds) => (long)Math.Round(seconds * Editor.Session.SampleRate);
        public long StartFrame(int track, int clip) => Frame(Editor.ClipsOn(track)[clip].StartSeconds);
        public long EndFrame(int track, int clip) => Frame(Editor.ClipsOn(track)[clip].EndSeconds);
        public string Starts(int track) => string.Join(" ", Editor.ClipsOn(track).Select(c => $"{Frame(c.StartSeconds)}-{Frame(c.EndSeconds)}"));
    }

    /// <summary>The three-second ramp at 400 px a second on a 1000 px screen; with <paramref name="gap"/>, cut to 0-1 s and 2-3 s.</summary>
    async Task<Rig> RigAsync(bool gap = false)
    {
        var editor = await _s.EditorAsync();
        if (gap)
        {
            editor.SeekTo(1.0); editor.SplitAtPlayhead();
            editor.SeekTo(2.0); editor.SplitAtPlayhead();
            editor.Tap(0, 1.5);
            editor.DeleteSelection();
            editor.ClearSelection();
        }
        editor.SeekTo(0);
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
        var rig = new Rig { Editor = editor, View = view, Touch = new TimelineGestures(editor, view, () => layout, touch) };
        rig.Touch.Haptics = rig.Felt.Add;
        return rig;
    }

    static void Tap(Rig r, double x, double y, long at)
    {
        r.Touch.Down(1, x, y, at);
        r.Touch.Up(1, x, y, at + 60);
    }

    /// <summary>The export's left channel, which on the ramp is the song frame each output frame came from.</summary>
    async Task<float[]> ExportAsync(PhoneEditor e, string name)
    {
        string path = Path.Combine(_s.Folder, name);
        await e.RenderAsync(path, RenderFormat.Float32);
        var both = AudioClip.Load(path, Scratch.Rate).Samples;
        var left = new float[both.Length / 2];
        for (int i = 0; i < left.Length; i++) left[i] = both[i * 2];
        return left;
    }

    private static readonly short[] Ramp = SelfCheck.Ramp();
    static float Song(long frame) => Ramp[frame * 2] / 32768f;

    // ---------------------------------------------------------------- the Select button

    [Fact]
    public async Task With_Select_on_a_tap_adds_a_clip_or_takes_it_out_and_a_tap_in_a_gap_keeps_the_selection()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        var a = r.Editor.ClipsOn(0)[0];
        var c = r.Editor.ClipsOn(0)[1];

        r.Editor.SelectMode = true;
        Tap(r, r.X(0.5), Body1, 0);
        Tap(r, r.X(2.5), Body1, 1000);
        Assert.Equal(new[] { a.Id, c.Id }.OrderBy(g => g), r.Editor.SelectedIds.OrderBy(g => g));
        Assert.Equal("2 clips selected.", r.Editor.Status);

        Tap(r, r.X(1.5), Body1, 2000);                           // the gap between them
        Assert.Equal(2, r.Editor.SelectedIds.Count);
        Tap(r, r.X(1.5), Body2, 3000);                           // the empty track: it becomes the one Paste pastes onto
        Assert.Equal(2, r.Editor.SelectedIds.Count);
        Assert.Equal(1, r.Editor.ActiveTrack);

        Tap(r, r.X(0.5), Body1, 4000);                           // tapped again: out
        Assert.Equal(c.Id, Assert.Single(r.Editor.SelectedIds));

        // Off, a tap is a plain tap again: the clip under it, and only it.
        r.Editor.SelectMode = false;
        Tap(r, r.X(0.5), Body1, 5000);
        Assert.Equal(a.Id, Assert.Single(r.Editor.SelectedIds));
        Assert.False(r.Editor.CanUndo && r.Editor.UndoLabel != "delete clip", "Selecting left an undo step: selecting is not an edit.");
    }

    // ---------------------------------------------------------------- copy, cut, paste

    [Fact]
    public async Task A_clip_cut_and_pasted_back_where_it_was_changes_not_one_sample()
    {
        using var e = await _s.EditorAsync();
        e.LimiterEnabled = false;
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(2.0); e.SplitAtPlayhead();
        e.Tap(0, 1.5);
        e.CutSelection();
        Assert.Equal(2, e.ClipsOn(0).Count);
        Assert.Equal("cut clip", e.UndoLabel);
        Assert.StartsWith("Cut 1.0s. The gap is left as it is.", e.Status);

        e.SeekTo(1.0);
        var pasted = e.Paste();
        Assert.True(pasted.Changed, e.Status);
        Assert.Equal(3, e.ClipsOn(0).Count);

        var left = await ExportAsync(e, "back.wav");
        long wrong = 0, first = -1;
        for (long f = 0; f < SelfCheck.RampFrames; f++)
            if (left[f] != Song(f)) { wrong++; if (first < 0) first = f; }
        Assert.True(wrong == 0,
            $"{wrong} samples differ, the first at frame {first}: a clip cut and pasted back on the playhead is not a seam again, so the joins either side of it are heard.");
    }

    [Fact]
    public async Task A_clip_copied_and_pasted_on_track_2_plays_the_same_frames_from_the_playhead()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.LimiterEnabled = false;
        Assert.False(e.CopySelection().Changed);
        Assert.Equal("Tap a clip first, then Copy.", e.Status);
        Assert.Equal("Nothing has been copied yet. Tap a clip, then Copy or Cut.", e.Paste().Message);

        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(2.0); e.SplitAtPlayhead();
        Tap(r, r.X(1.5), Body1, 0);
        string? before = e.UndoLabel;
        e.CopySelection();
        Assert.Equal(before, e.UndoLabel);                       // a copy changes nothing on the tracks
        Assert.StartsWith("Copied 1.0s.", e.Status);

        Tap(r, r.X(0.2), Body2, 1000);                           // track 2, where it goes
        e.SeekTo(0.5);
        Assert.True(e.Paste().Changed, e.Status);
        var landed = Assert.Single(e.ClipsOn(1));
        Assert.True(r.Frame(0.5) == r.StartFrame(1, 0) && r.Frame(1.5) == r.EndFrame(1, 0),
            $"The pasted clip is not on the playhead's frames ({r.Starts(1)}): it would be out of time with the song it came out of.");
        Assert.Equal(r.Frame(1.0), landed.SourceStartFrame);
        Assert.Equal(landed.Id, Assert.Single(e.SelectedIds));
        Assert.Equal("paste clip", e.UndoLabel);
        Assert.DoesNotContain("tempo", e.Status);
        Assert.DoesNotContain("pitch", e.Status);
        Assert.DoesNotContain("section", e.Status);
        Assert.Equal(3, e.ClipsOn(0).Count);                     // the song's track is as it was

        // Heard alone, track 2 is the song's second second, from half a second in. Its two ends are
        // declicked (it is next to silence there), so the 5 ms at each are left out.
        e.ToggleMute(0);
        var left = await ExportAsync(e, "pasted.wav");
        int edge = (int)r.Frame(0.01);
        long wrong = 0;
        for (long f = r.Frame(0.5) + edge; f < r.Frame(1.5) - edge; f++)
            if (left[f] != Song(f - r.Frame(0.5) + r.Frame(1.0))) wrong++;
        Assert.True(wrong == 0, $"{wrong} samples of the pasted clip are not the song's frames from 1 s: it plays something other than what was copied.");

        await e.UndoAsync();                                     // the mute
        await e.UndoAsync();                                     // the paste
        Assert.Empty(e.ClipsOn(1));
        await e.RedoAsync();
        Assert.Single(e.ClipsOn(1));
    }

    [Fact]
    public async Task Several_clips_pasted_each_clear_only_their_own_span_and_what_lies_under_the_gap_stays()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(2.0); e.SplitAtPlayhead();
        e.SelectMode = true;
        Tap(r, r.X(0.5), Body1, 0);
        Tap(r, r.X(2.5), Body1, 1000);
        e.CopySelection();
        Assert.StartsWith("Copied 2 clips, 3.0s end to end.", e.Status);

        e.SeekTo(0.5);
        Assert.True(e.Paste().Changed, e.Status);
        Assert.Equal("paste 2 clips", e.UndoLabel);

        // The first lands on 0.5-1.5 and the last on 2.5-3.5; between them, 1.5-2.5, the song stays.
        string want = string.Join(" ", new[] { (0.0, 0.5), (0.5, 1.5), (1.5, 2.0), (2.0, 2.5), (2.5, 3.5) }
            .Select(p => $"{r.Frame(p.Item1)}-{r.Frame(p.Item2)}"));
        Assert.True(want == r.Starts(0),
            $"After pasting two clips at 0.5 s the track is {r.Starts(0)}, not {want}: a pasted group must overwrite only under its own clips.");
        var after = e.ClipsOn(0);
        Assert.Equal(new[] { after[1].Id, after[4].Id }.OrderBy(g => g), e.SelectedIds.OrderBy(g => g));
        Assert.Equal(r.Frame(1.5), after[2].SourceStartFrame);   // what was under the gap is the song, where it was
    }

    [Fact]
    public async Task Clips_copied_off_both_tracks_paste_onto_the_top_one_and_are_refused_on_the_bottom_one()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(2.0); e.SplitAtPlayhead();
        e.SeekTo(0);
        var middle = e.ClipsOn(0)[1];
        e.BeginMove(middle.Id);
        e.DragMoveTo(1, 1.0, 400, 36);
        e.EndMove();
        Assert.Single(e.ClipsOn(1));

        e.SelectMode = true;
        e.ClearSelection();
        Tap(r, r.X(0.5), Body1, 0);
        Tap(r, r.X(1.5), Body2, 1000);
        e.CopySelection();
        Assert.Contains("on both tracks", e.Status);

        string? before = e.UndoLabel;
        var refused = e.Paste();                                 // track 2 was touched last
        Assert.False(refused.Changed);
        Assert.Equal("Those clips came off both tracks, so they paste onto Ramp. Tap it, then Paste.", e.Status);
        Assert.Equal(before, e.UndoLabel);

        Tap(r, r.X(1.5), Body1, 2000);                           // the gap on the song's track
        e.SeekTo(3.0);
        Assert.True(e.Paste().Changed, e.Status);
        Assert.Equal(r.Frame(3.0), r.StartFrame(0, 2));
        Assert.Equal(r.Frame(4.0), r.StartFrame(1, 1));          // its row kept its second's distance below
        Assert.Equal(0, e.ClipsOn(0)[2].SourceStartFrame);
        Assert.Equal(r.Frame(1.0), e.ClipsOn(1)[1].SourceStartFrame);
    }

    // ---------------------------------------------------------------- repeat

    [Fact]
    public async Task Repeat_puts_the_copy_on_the_very_frame_the_clip_ends_and_pressing_again_walks_the_loop_along()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(0);
        Assert.Equal("Tap a clip first, then Repeat.", e.RepeatSelection().Message);
        Tap(r, r.X(0.5), Body1, 1000);

        e.RepeatSelection();
        e.RepeatSelection();
        var clips = e.ClipsOn(0);
        Assert.Equal(3, clips.Count);
        for (int k = 0; k < 3; k++)
        {
            Assert.True(r.Frame(k) == r.StartFrame(0, k) && r.Frame(k + 1) == r.EndFrame(0, k),
                $"Repeat {k} is not on whole-second frames ({r.Starts(0)}): a gap or an overlap between repeats is heard at every turn of the loop.");
            Assert.Equal(0, clips[k].SourceStartFrame);
        }
        Assert.True(clips[1].CrossfadeSeconds > 0 && clips[2].CrossfadeSeconds > 0, "A repeat's join has no crossfade X: every turn of the loop would click.");
        Assert.Equal(clips[2].Id, Assert.Single(e.SelectedIds));
        Assert.Equal("repeat clip", e.UndoLabel);
        await e.UndoAsync();
        Assert.Equal(r.Frame(2), r.EndFrame(0, 1));
        Assert.Equal(r.Frame(2), e.ClipsOn(0)[2].SourceStartFrame);     // what the second press overwrote is back
    }

    [Fact]
    public async Task Several_selected_repeat_as_a_group_straight_after_themselves()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.SeekTo(0.5); e.SplitAtPlayhead();
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(0);
        e.SelectMode = true;
        Tap(r, r.X(0.25), Body1, 0);
        Tap(r, r.X(0.75), Body1, 1000);
        e.RepeatSelection();
        Assert.Equal("repeat 2 clips", e.UndoLabel);
        var clips = e.ClipsOn(0);
        Assert.True(r.Frame(1.0) == r.StartFrame(0, 2) && r.Frame(1.5) == r.StartFrame(0, 3) && r.Frame(2.0) == r.EndFrame(0, 3),
            $"The group's copy is not straight after it ({r.Starts(0)}).");
        Assert.Equal(0, clips[2].SourceStartFrame);
        Assert.Equal(r.Frame(0.5), clips[3].SourceStartFrame);
        Assert.Equal(new[] { clips[2].Id, clips[3].Id }.OrderBy(g => g), e.SelectedIds.OrderBy(g => g));
    }

    // ---------------------------------------------------------------- carrying several

    [Fact]
    public async Task Holding_one_of_several_selected_carries_them_all_by_the_same_whole_frames()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        var e = r.Editor;
        e.SelectMode = true;
        Tap(r, r.X(0.5), Body1, 0);
        Tap(r, r.X(2.5), Body1, 1000);
        e.SelectMode = false;                                    // off, a hold on one of them still carries both

        r.Touch.Down(1, r.X(2.5), Body1, 2000);
        r.Touch.Tick(2400);
        Assert.True(r.Touch.IsCarrying);
        Assert.Equal("move 2 clips", e.UndoLabel);
        r.Touch.Move(1, r.X(2.75), Body1, 2500);
        r.Touch.Up(1, r.X(2.75), Body1, 2600);

        Assert.True(r.Frame(0.25) == r.StartFrame(0, 0) && r.Frame(1.25) == r.EndFrame(0, 0)
                    && r.Frame(2.25) == r.StartFrame(0, 1) && r.Frame(3.25) == r.EndFrame(0, 1),
            $"Carried together, the two clips did not move by the same frames ({r.Starts(0)}): what was lined up by ear is no longer.");
        Assert.Equal(2, e.SelectedIds.Count);
        Assert.Contains("2 clips moved 0.25s later", e.Status);

        // Held again and carried straight down, both go onto track 2.
        r.Touch.Down(1, r.X(0.75), Body1, 4000);
        r.Touch.Tick(4400);
        r.Touch.Move(1, r.X(0.75), Body2, 4500);
        r.Touch.Up(1, r.X(0.75), Body2, 4600);
        Assert.Empty(e.ClipsOn(0));
        Assert.Equal(2, e.ClipsOn(1).Count);
        Assert.True(r.Frame(0.25) == r.StartFrame(1, 0) && r.Frame(2.25) == r.StartFrame(1, 1), $"On track 2 they are at {r.Starts(1)}.");
        Assert.DoesNotContain("tempo", e.Status);

        await e.UndoAsync();
        await e.UndoAsync();
        Assert.Equal(r.Frame(0.0), r.StartFrame(0, 0));
        Assert.Equal(r.Frame(2.0), r.StartFrame(0, 1));
    }

    [Fact]
    public async Task With_Select_on_holding_a_clip_not_yet_selected_adds_it_and_carries_the_lot()
    {
        var r = await RigAsync(gap: true);
        using var _ = r.Editor;
        var e = r.Editor;
        e.SelectMode = true;
        Tap(r, r.X(0.5), Body1, 0);
        r.Touch.Down(1, r.X(2.5), Body1, 1000);
        r.Touch.Tick(1400);
        r.Touch.Move(1, r.X(2.6), Body1, 1500);
        r.Touch.Up(1, r.X(2.6), Body1, 1600);
        Assert.Equal(2, e.SelectedIds.Count);
        Assert.Equal(r.Frame(0.1), r.StartFrame(0, 0));
        Assert.Equal(r.Frame(2.1), r.StartFrame(0, 1));
    }

    // ---------------------------------------------------------------- the Loop button

    /// <summary>The song cut to its first half second, alone on the track.</summary>
    static async Task<Rig> HalfSecondAsync(SeveralAtOnceTests t)
    {
        var r = await t.RigAsync();
        var e = r.Editor;
        e.SeekTo(0.5); e.SplitAtPlayhead();
        e.Tap(0, 1.0); e.DeleteSelection();
        e.SeekTo(0);
        return r;
    }

    [Fact]
    public async Task With_Loop_on_a_clips_end_pulled_out_repeats_it_in_whole_repeats_on_exact_frames_as_one_undo_step()
    {
        var r = await HalfSecondAsync(this);
        using var _ = r.Editor;
        var e = r.Editor;
        e.LoopMode = true;
        Tap(r, r.X(0.25), Body1, 0);
        var ends = e.LoopHandles();
        Assert.NotNull(ends);
        Assert.Equal((0, 0.0, 0.5), (ends!.TrackIndex, ends.StartSeconds, ends.EndSeconds));

        // Taken 5 px inside the end and pulled to 1.6 s: 1.6 / 0.5 rounds to three plays, ending at 1.5 s.
        r.Touch.Down(1, r.X(0.5) - 5, Body1, 1000);
        r.Touch.Move(1, r.X(1.0) - 5, Body1, 1100);
        Assert.True(r.Touch.IsLooping);
        Assert.True(e.IsMoving, "While a loop's end is held, other edits must wait.");
        r.Touch.Move(1, r.X(1.6) - 5, Body1, 1200);
        r.Touch.Up(1, r.X(1.6) - 5, Body1, 1300);

        var clips = e.ClipsOn(0);
        Assert.Equal(3, clips.Count);
        for (int k = 0; k < 3; k++)
            Assert.True(r.Frame(0.5 * k) == r.StartFrame(0, k) && r.Frame(0.5 * (k + 1)) == r.EndFrame(0, k) && clips[k].SourceStartFrame == 0,
                $"The loop's repeats are not on exact half-second frames ({r.Starts(0)}).");
        Assert.Equal("loop clip", e.UndoLabel);
        Assert.Equal("Looped 3×. Each repeat is a clip of its own now.", e.Status);
        Assert.Contains(Haptic.Snap, r.Felt);                    // each repeat gained ticks
        Assert.Equal(0d, r.View.ScrollSeconds);

        // The handles are now the loop's outer ends; the edge between two repeats is not one.
        ends = e.LoopHandles();
        Assert.Equal((0.0, 1.5), (ends!.StartSeconds, ends.EndSeconds));
        r.Touch.Down(1, r.X(0.5), Body1, 3000);
        Assert.False(r.Touch.IsLooping);
        r.Touch.Move(1, r.X(0.9), Body1, 3100);
        Assert.False(e.IsMoving);
        r.Touch.Up(1, r.X(0.9), Body1, 3200);

        await e.UndoAsync();
        Assert.Single(e.ClipsOn(0));
    }

    [Fact]
    public async Task With_Snap_off_a_loop_goes_exactly_where_it_is_let_go_and_the_last_repeat_is_cut_part_way()
    {
        var r = await HalfSecondAsync(this);
        using var _ = r.Editor;
        var e = r.Editor;
        e.LoopMode = true;
        e.SnapEnabled = false;
        Tap(r, r.X(0.25), Body1, 0);
        r.Touch.Down(1, r.X(0.5) - 5, Body1, 1000);
        r.Touch.Move(1, r.X(1.6) - 5, Body1, 1100);
        r.Touch.Up(1, r.X(1.6) - 5, Body1, 1200);

        var clips = e.ClipsOn(0);
        Assert.Equal(4, clips.Count);
        Assert.Equal(r.Frame(1.5), r.StartFrame(0, 3));
        Assert.Equal(r.Frame(1.6), r.EndFrame(0, 3));
        Assert.Equal(0, clips[3].SourceStartFrame);              // the part is the start of the clip, in phase with the rest
        Assert.Equal("Looped 3× and a part. Each repeat is a clip of its own now.", e.Status);
    }

    [Fact]
    public async Task With_Loop_on_the_left_handle_repeats_the_clip_back_towards_the_start()
    {
        var r = await RigAsync();
        using var _ = r.Editor;
        var e = r.Editor;
        e.SeekTo(2.0); e.SplitAtPlayhead();
        e.SeekTo(2.5); e.SplitAtPlayhead();
        e.SelectMode = true;
        Tap(r, r.X(1.0), Body1, 0);
        Tap(r, r.X(2.75), Body1, 500);
        e.DeleteSelection();                                     // leaves 2.0-2.5 alone
        e.SelectMode = false;
        e.LoopMode = true;
        e.SeekTo(0);
        Tap(r, r.X(2.25), Body1, 1000);

        r.Touch.Down(1, r.X(2.0) + 5, Body1, 2000);
        r.Touch.Move(1, r.X(1.0) + 5, Body1, 2100);
        r.Touch.Up(1, r.X(1.0) + 5, Body1, 2200);
        Assert.True(r.Starts(0) == $"{r.Frame(1.0)}-{r.Frame(1.5)} {r.Frame(1.5)}-{r.Frame(2.0)} {r.Frame(2.0)}-{r.Frame(2.5)}",
            $"Pulled left to 1 s, the loop is {r.Starts(0)}.");
        Assert.All(e.ClipsOn(0), c => Assert.Equal(r.Frame(2.0), c.SourceStartFrame));
    }
}
