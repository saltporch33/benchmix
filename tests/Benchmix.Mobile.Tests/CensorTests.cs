using Benchmix.Core;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// Milestone 4, censoring. His list, 2026-12-02: "add censorship to obscure foul language without
/// having to go totally silent". A clip is reversed or muffled from the song's own words, and the
/// words can be put back. Measured on the ramp, whose left channel is its own position, so where a
/// frame came from is read off its value; and on two tones for the muffle.
///
/// A censored sound is written as a 24-bit WAV (the engine's <c>SaveWav</c>), so a censored sample
/// can be one 24-bit step from the 16-bit value it came from. That is 1/8388608; a frame out of
/// place on the ramp is 1/32768 out, 256 times more. Everything outside the censored clip, and a
/// clip whose words are put back, is compared with ==.
/// </summary>
public class CensorTests : IDisposable
{
    private readonly Scratch _s = new();
    public void Dispose() => _s.Dispose();

    private static readonly short[] Ramp = SelfCheck.Ramp();
    static float Song(long frame) => Ramp[frame * 2] / 32768f;
    const float Step24 = 1f / 8388608f;
    static readonly long Declick = (long)Math.Ceiling(TrackVoice.DeclickSeconds * Scratch.Rate) + 2;

    async Task<float[]> ExportAsync(PhoneEditor e, string name, int channel = 0)
    {
        string path = Path.Combine(_s.Folder, name);
        await e.RenderAsync(path, RenderFormat.Float32);
        var both = AudioClip.Load(path, Scratch.Rate).Samples;
        var one = new float[both.Length / 2];
        for (int i = 0; i < one.Length; i++) one[i] = both[i * 2 + channel];
        return one;
    }

    /// <summary>The ramp cut at <paramref name="from"/> and <paramref name="to"/>, the middle clip selected.</summary>
    async Task<PhoneEditor> EditorWithWordAsync(double from, double to, string name = "song")
    {
        var e = await _s.EditorAsync(name: name);
        e.LimiterEnabled = false;
        e.SeekTo(from); e.SplitAtPlayhead();
        e.SeekTo(to); e.SplitAtPlayhead();
        e.Tap(0, (from + to) / 2);
        e.SeekTo(0);
        return e;
    }

    static (long Wrong, long First) Untouched(float[] left, long from, long to)
    {
        long wrong = 0, first = -1;
        for (long f = from; f < to; f++)
            if (left[f] != Song(f)) { wrong++; if (first < 0) first = f; }
        return (wrong, first);
    }

    // ---------------------------------------------------------------- reverse

    [Fact]
    public async Task Reverse_plays_the_clips_own_words_backwards_on_its_own_frames_and_nothing_else_changes()
    {
        using var e = await EditorWithWordAsync(1.0, 1.5);
        var done = await e.CensorSelectionAsync(CensorKind.Reverse);
        Assert.True(done.Changed, e.Status);
        Assert.Equal("reverse clip", e.UndoLabel);
        Assert.StartsWith("Reversed the clip.", e.Status);
        var clips = e.ClipsOn(0);
        Assert.Equal(3, clips.Count);
        Assert.Equal(CensorKind.Reverse, clips[1].Censor);
        Assert.Equal(Scratch.Frame(1.0), Scratch.Frame(clips[1].StartSeconds));
        Assert.Equal(Scratch.Frame(1.5), Scratch.Frame(clips[1].EndSeconds));
        Assert.True(clips[1].Selected, "the censored clip stays selected, so Censor can be pressed again");

        var left = await ExportAsync(e, "reversed.wav");
        long a = Scratch.Frame(1.0), b = Scratch.Frame(1.5);

        var before = Untouched(left, 0, a);
        Assert.True(before.Wrong == 0, $"{before.Wrong} samples before the word changed, the first at {before.First}: censoring a word reached the music before it.");
        var after = Untouched(left, b + Declick, SelfCheck.RampFrames);
        Assert.True(after.Wrong == 0, $"{after.Wrong} samples after the word changed, the first at {after.First}: censoring a word reached the music after it.");

        long wrong = 0, firstWrong = -1;
        for (long f = a + Declick; f < b; f++)
        {
            float expected = Song(b - 1 - (f - a));
            if (Math.Abs(left[f] - expected) > Step24) { wrong++; if (firstWrong < 0) firstWrong = f; }
        }
        Assert.True(wrong == 0,
            $"{wrong} frames of the word are not the word backwards, the first at {firstWrong}: the reversed sound is misplaced, so the censored stretch is not where the word was.");
    }

    [Fact]
    public async Task Undo_of_a_censor_brings_the_words_back_sample_for_sample_and_redo_censors_again()
    {
        using var e = await EditorWithWordAsync(1.0, 1.5);
        await e.CensorSelectionAsync(CensorKind.Reverse);
        var censored = await ExportAsync(e, "censored.wav");

        Assert.True(await e.UndoAsync());
        Assert.Equal(CensorKind.None, e.ClipsOn(0)[1].Censor);
        var back = Untouched(await ExportAsync(e, "undone.wav"), 0, SelfCheck.RampFrames);
        Assert.True(back.Wrong == 0, $"{back.Wrong} samples differ after Undo, the first at {back.First}: Undo left part of the censored sound in the song.");

        Assert.True(await e.RedoAsync());
        Assert.Equal(CensorKind.Reverse, e.ClipsOn(0)[1].Censor);
        Assert.Equal(censored, await ExportAsync(e, "redone.wav"));
    }

    [Fact]
    public async Task Put_the_words_back_restores_the_song_sample_for_sample_after_either_censor()
    {
        foreach (var kind in new[] { CensorKind.Reverse, CensorKind.Muffle })
        {
            using var e = await EditorWithWordAsync(1.0, 1.5, name: kind.ToString());
            await e.CensorSelectionAsync(kind);
            Assert.True(e.SelectionHasCensored);
            var back = await e.CensorSelectionAsync(CensorKind.None);
            Assert.True(back.Changed, e.Status);
            Assert.Equal("Put the words back in the clip.", e.Status);
            Assert.Equal(CensorKind.None, e.ClipsOn(0)[1].Censor);

            var left = Untouched(await ExportAsync(e, kind + ".wav"), 0, SelfCheck.RampFrames);
            Assert.True(left.Wrong == 0,
                $"{left.Wrong} samples differ after {kind} and put back, the first at {left.First}: the words came back from the wrong place, or the splits either side are no longer seams and click.");
        }
    }

    [Fact]
    public async Task Half_of_a_reversed_clip_put_back_plays_that_halfs_own_words_not_the_other_ends()
    {
        using var e = await EditorWithWordAsync(1.0, 2.0);
        await e.CensorSelectionAsync(CensorKind.Reverse);
        e.SeekTo(1.5); e.SplitAtPlayhead();
        e.Tap(0, 1.25);
        Assert.Equal(CensorKind.Reverse, e.ClipsOn(0)[1].Censor);
        await e.CensorSelectionAsync(CensorKind.None);
        Assert.Equal(CensorKind.None, e.ClipsOn(0)[1].Censor);
        Assert.Equal(CensorKind.Reverse, e.ClipsOn(0)[2].Censor);

        var left = await ExportAsync(e, "half.wav");
        var first = Untouched(left, 0, Scratch.Frame(1.5));
        Assert.True(first.Wrong == 0,
            $"{first.Wrong} samples differ up to 1.5 s, the first at {first.First}: the half put back does not play the words that were there before it was reversed.");
    }

    [Fact]
    public async Task A_reversed_word_from_the_songs_start_trimmed_outwards_and_put_back_keeps_its_words_on_their_frames()
    {
        // A reversed file's handles are the other way round: the room left of a reversed word is
        // the song AFTER it. Taken place for place, a trim out into it reaches before the song's
        // first frame when the word was at 0:00. There is no song there.
        using var e = await _s.EditorAsync(name: "start");
        e.LimiterEnabled = false;
        e.SnapEnabled = false;
        e.SeekTo(0.4); e.SplitAtPlayhead();
        e.Tap(0, 0.2);
        Assert.True((await e.CensorSelectionAsync(CensorKind.Reverse)).Changed, e.Status);

        Assert.True(e.BeginMove(e.ClipsOn(0)[0].Id));
        e.DragMoveTo(1, 2.0, 100, 0);
        e.EndMove();
        var moved = Assert.Single(e.ClipsOn(1));
        Assert.Equal(Scratch.Frame(2.0), Scratch.Frame(moved.StartSeconds));

        Assert.True(e.BeginTrim(moved.Id, start: true));
        e.DragTrimTo(1.75, 100, 0);
        e.EndTrim();
        Assert.Equal(Scratch.Frame(1.75), Scratch.Frame(Assert.Single(e.ClipsOn(1)).StartSeconds));

        var back = await e.CensorSelectionAsync(CensorKind.None);
        Assert.True(back.Changed, e.Status);
        var word = Assert.Single(e.ClipsOn(1));
        Assert.Equal(CensorKind.None, word.Censor);
        Assert.True(word.SourceStartFrame == 0,
            $"the clip reads the song from frame {word.SourceStartFrame}: a clip put back read from before the song began, so its words came early and its end was cut short.");
        Assert.Equal(Scratch.Frame(2.0), Scratch.Frame(word.StartSeconds));
        Assert.Equal(Scratch.Frame(2.4), Scratch.Frame(word.EndSeconds));

        e.ToggleSolo(1);
        var left = await ExportAsync(e, "start.wav");
        long at = Scratch.Frame(2.0), wrong = 0, firstWrong = -1;
        for (long f = at + Declick; f < Scratch.Frame(2.4) - Declick; f++)
            if (left[f] != Song(f - at)) { wrong++; if (firstWrong < 0) firstWrong = f; }
        Assert.True(wrong == 0,
            $"{wrong} frames of the word put back are not the song's own from 0:00, the first at {firstWrong}: the words landed off the frames they were on before they were reversed.");
    }

    [Fact]
    public async Task A_reversed_word_at_the_songs_end_trimmed_outwards_can_still_be_put_back()
    {
        using var e = await _s.EditorAsync(name: "end");
        e.LimiterEnabled = false;
        e.SnapEnabled = false;
        e.SeekTo(2.5); e.SplitAtPlayhead();
        e.Tap(0, 2.75);
        Assert.True((await e.CensorSelectionAsync(CensorKind.Reverse)).Changed, e.Status);

        var reversed = e.ClipsOn(0)[1];
        Assert.True(e.BeginTrim(reversed.Id, start: false));
        e.DragTrimTo(3.25, 100, 0);
        e.EndTrim();
        Assert.True(e.ClipsOn(0)[1].EndSeconds > 3.1, "the reversed word's end could not be pulled out into its handle, so this test proves nothing");

        var back = await e.CensorSelectionAsync(CensorKind.None);
        Assert.True(back.Changed, $"Put the words back was refused: {e.Status}");
        var word = e.ClipsOn(0)[1];
        Assert.Equal(CensorKind.None, word.Censor);
        Assert.Equal(Scratch.Frame(2.5), Scratch.Frame(word.StartSeconds));
        Assert.Equal(SelfCheck.RampFrames, Scratch.Frame(word.EndSeconds));

        var left = Untouched(await ExportAsync(e, "end.wav"), 0, SelfCheck.RampFrames);
        Assert.True(left.Wrong == 0, $"{left.Wrong} samples differ after the word was put back, the first at {left.First}: the words came back from the wrong place.");
    }

    [Fact]
    public async Task Muffling_a_reversed_clip_muffles_the_songs_own_words_not_the_reversed_sound()
    {
        using var straight = await EditorWithWordAsync(1.0, 1.5, name: "straight");
        await straight.CensorSelectionAsync(CensorKind.Muffle);

        using var e = await EditorWithWordAsync(1.0, 1.5, name: "via");
        await e.CensorSelectionAsync(CensorKind.Reverse);
        var again = await e.CensorSelectionAsync(CensorKind.Muffle);
        Assert.True(again.Changed, e.Status);
        Assert.Equal(CensorKind.Muffle, e.ClipsOn(0)[1].Censor);

        Assert.Equal(await ExportAsync(straight, "straight.wav"), await ExportAsync(e, "via.wav"));
    }

    // ---------------------------------------------------------------- muffle

    [Fact]
    public async Task Muffle_takes_the_highs_out_of_the_word_and_leaves_the_bass()
    {
        // Left: 3 kHz, where words are understood. Right: 100 Hz, the beat and the bass.
        const int rate = Scratch.Rate;
        var pcm = new short[SelfCheck.RampFrames * 2];
        for (int f = 0; f < SelfCheck.RampFrames; f++)
        {
            pcm[f * 2] = (short)Math.Round(16000 * Math.Sin(2 * Math.PI * 3000 * f / rate));
            pcm[f * 2 + 1] = (short)Math.Round(16000 * Math.Sin(2 * Math.PI * 100 * f / rate));
        }
        string song = Path.Combine(_s.Folder, "tones.wav");
        SelfCheck.WritePcm16(song, pcm, rate, 2);
        using var e = await PhoneEditor.CreateAsync(Path.Combine(_s.Folder, "tones", "tones.benchmix"), song, "Tones", rate);
        e.LimiterEnabled = false;
        e.SeekTo(1.0); e.SplitAtPlayhead();
        e.SeekTo(2.0); e.SplitAtPlayhead();
        e.Tap(0, 1.5);
        await e.CensorSelectionAsync(CensorKind.Muffle);
        Assert.Equal("muffle clip", e.UndoLabel);

        var high = await ExportAsync(e, "m.wav", 0);
        var low = await ExportAsync(e, "m.wav", 1);
        long a = Scratch.Frame(1.1), b = Scratch.Frame(1.9);
        double Rms(float[] x, long from, long to) { double s = 0; for (long f = from; f < to; f++) s += x[f] * x[f]; return Math.Sqrt(s / (to - from)); }
        double Db(double r, double reference) => 20 * Math.Log10(r / reference);

        double highDrop = Db(Rms(high, a, b), Rms(high, Scratch.Frame(0.1), Scratch.Frame(0.9)));
        double lowDrop = Db(Rms(low, a, b), Rms(low, Scratch.Frame(0.1), Scratch.Frame(0.9)));
        Assert.True(highDrop < -50, $"3 kHz is only {highDrop:0.0} dB down in the muffled word: the words would still be understood.");
        Assert.True(Math.Abs(lowDrop) < 0.5, $"100 Hz moved {lowDrop:0.00} dB in the muffled word: the bass would dip under every censored word.");
    }

    // ---------------------------------------------------------------- the rest

    [Fact]
    public async Task A_censored_project_saved_and_opened_again_still_plays_the_censored_word()
    {
        string project;
        float[] before;
        using (var e = await EditorWithWordAsync(1.0, 1.5))
        {
            await e.CensorSelectionAsync(CensorKind.Reverse);
            before = await ExportAsync(e, "before.wav");
            Assert.True(e.SaveNow());
            project = e.ProjectPath;
        }
        using var again = await PhoneEditor.OpenAsync(project);
        again.LimiterEnabled = false;
        Assert.Equal(CensorKind.Reverse, again.ClipsOn(0)[1].Censor);
        Assert.Equal(before, await ExportAsync(again, "after.wav"));
    }

    [Fact]
    public async Task Clips_on_both_tracks_are_censored_in_one_undo_step_and_Censor_says_why_when_it_does_nothing()
    {
        using var e = await EditorWithWordAsync(1.0, 1.5);
        var none = await e.CensorSelectionAsync(CensorKind.None);
        Assert.False(none.Changed);
        Assert.Equal("Those words are not censored.", e.Status);

        e.ClearSelection();
        var nothing = await e.CensorSelectionAsync(CensorKind.Reverse);
        Assert.False(nothing.Changed);
        Assert.StartsWith("Tap a clip first, then Censor.", e.Status);

        e.Tap(0, 1.25);
        e.CopySelection();
        e.Tap(1, 2.0);
        e.SeekTo(2.0);
        Assert.True(e.Paste().Changed, e.Status);
        e.SelectMode = true;
        e.Tap(0, 1.25);
        Assert.Equal(2, e.SelectedIds.Count);
        var both = await e.CensorSelectionAsync(CensorKind.Muffle);
        Assert.True(both.Changed, e.Status);
        Assert.Equal("muffle 2 clips", e.UndoLabel);
        Assert.Equal(CensorKind.Muffle, e.ClipsOn(0)[1].Censor);
        Assert.Equal(CensorKind.Muffle, e.ClipsOn(1)[0].Censor);

        var again = await e.CensorSelectionAsync(CensorKind.Muffle);
        Assert.False(again.Changed);
        Assert.Equal("Already muffled.", e.Status);
    }
}
