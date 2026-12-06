using Benchmix.Core;
using Benchmix.Core.Model;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Xunit;
using Xunit.Abstractions;

namespace Benchmix.Mobile.Tests;

/// <summary>
/// The phone's self-check, run here against the desktop's engine. It must pass where the engine is
/// known to be right, and each of its measurements must be able to fail: a check that cannot fail
/// says nothing when it passes on the phone.
/// </summary>
public class SelfCheckTests : IDisposable
{
    private readonly Scratch _s = new();
    private readonly ITestOutputHelper _out;
    public SelfCheckTests(ITestOutputHelper output) => _out = output;
    public void Dispose() => _s.Dispose();

    /// <summary>
    /// The fixture as scripts/android/make-fixtures.ps1 makes it for the app: four seconds at
    /// 44.1 kHz, 431 Hz at half scale from 0.5 s to 3.5 s with 10 ms ramps, encoded by Windows.
    /// </summary>
    async Task<string> Mp3FixtureAsync()
    {
        const int rate = 44100;
        var pcm = new short[rate * 4 * 2];
        int from = rate / 2, to = rate * 7 / 2, ramp = rate / 100;
        for (int f = from; f < to; f++)
        {
            double env = Math.Min(1, Math.Min(f - from, to - 1 - f) / (double)ramp);
            short v = (short)Math.Round(0.5 * 32767 * env * Math.Sin(2 * Math.PI * 431 * (f - from) / rate));
            pcm[f * 2] = pcm[f * 2 + 1] = v;
        }
        string wav = Path.Combine(_s.Folder, "fixture.wav");
        SelfCheck.WritePcm16(wav, pcm, rate, 2);

        using var s = ProjectSession.CreateOffline(rate);
        var t = s.AddEmptyTrack();
        t.SourcePath = wav;
        t.Clips.Add(new ClipModel { SourcePath = wav });
        await s.LoadAudioAsync(t);
        s.ApplyAll();
        string mp3 = Path.Combine(_s.Folder, "fixture.mp3");
        Renderer.Render(s.Graph, mp3, new RenderOptions { Format = RenderFormat.Mp3, ApplyLimiter = false, TailSeconds = 0 });
        return mp3;
    }

    [Fact]
    public async Task Every_check_passes_on_the_desktops_engine_and_the_sound_check_says_it_did_not_run()
    {
        var lines = await SelfCheck.RunAsync(new SelfCheck.Options
        {
            WorkFolder = Path.Combine(_s.Folder, "check"),
            Mp3Fixture = await Mp3FixtureAsync(),
        });
        foreach (var l in lines) _out.WriteLine(l.ToString());

        Assert.Equal(9, lines.Count);
        var sound = lines.Single(l => l.Name == "Sound keeps time and pause holds");
        Assert.Equal(lines[^1], sound);                                      // the one that plays comes last
        foreach (var l in lines.Where(l => l != sound)) Assert.True(l.Outcome == SelfCheck.Outcome.Pass, l.ToString());
        Assert.Equal(SelfCheck.Outcome.NotRun, sound.Outcome);               // no sound output here, and it says so rather than passing
        Assert.True(SelfCheck.Passed(lines));
    }

    [Fact]
    public async Task With_a_sound_output_the_timing_check_runs_and_fails_one_that_does_not_keep_time()
    {
        // A fake output nobody pulls from: the engine's position never moves. That is not real time.
        var lines = await SelfCheck.RunAsync(new SelfCheck.Options
        {
            WorkFolder = Path.Combine(_s.Folder, "check"),
            Output = rate => new FakePhone(rate),
        });
        var timing = lines.Single(l => l.Name == "Sound keeps time and pause holds");
        _out.WriteLine(timing.ToString());
        Assert.Equal(SelfCheck.Outcome.Fail, timing.Outcome);
        Assert.Contains("0.000x real time", timing.Detail);
        Assert.False(SelfCheck.Passed(lines));
        Assert.Equal(SelfCheck.Outcome.NotRun, lines.Single(l => l.Name == "An MP3 decodes as it should").Outcome);   // no fixture given: not run, not passed
    }

    [Fact]
    public void A_ramp_that_arrives_one_frame_late_is_caught()
    {
        var ramp = SelfCheck.Ramp();
        var exact = ramp.Select(v => v / 32768f).ToArray();
        Assert.Equal(0, SelfCheck.WrongSamples(exact, ramp, out long none));
        Assert.Equal(-1, none);

        var late = new float[exact.Length];
        Array.Copy(exact, 0, late, 2, exact.Length - 2);                      // every frame one frame late
        long wrong = SelfCheck.WrongSamples(late, ramp, out long first);
        Assert.True(wrong > ramp.Length * 0.99, $"only {wrong} of {ramp.Length} samples were reported wrong for audio a whole frame late");
        Assert.Equal(0, first);

        var short1 = exact.Take(exact.Length - 2).ToArray();                  // one frame missing from the end
        Assert.Equal(2, SelfCheck.WrongSamples(short1, ramp, out _));
    }

    [Fact]
    public void A_single_altered_sample_is_caught()
    {
        var ramp = SelfCheck.Ramp();
        var got = ramp.Select(v => v / 32768f).ToArray();
        got[70_001] = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(got[70_001]) + 1);   // the next float up
        Assert.Equal(1, SelfCheck.WrongSamples(got, ramp, out long first));
        Assert.Equal(70_001, first);
    }

    [Fact]
    public void The_step_measure_sees_a_cut_that_was_not_crossfaded()
    {
        // The tone with 0.7 s taken out and nothing done at the join: the measure must see the jump.
        var pcm = SelfCheck.Tone(SelfCheck.ToneRate, 4.0);
        int join = SelfCheck.ToneRate, skip = (int)(0.7 * SelfCheck.ToneRate);
        var cut = new float[(pcm.Length / 2 - skip) * 2];
        for (int f = 0; f < cut.Length / 2; f++)
        {
            int source = f < join ? f : f + skip;
            cut[f * 2] = cut[f * 2 + 1] = pcm[source * 2] / 32768f;
        }
        float atJoin = SelfCheck.WorstStep(cut, join - 32, join + 272);
        float steady = SelfCheck.WorstStep(cut, 2400, 40000);
        Assert.True(atJoin > steady * 1.5f, $"a bare cut stepping {atJoin} was not told from the tone's own {steady}");
        Assert.InRange(steady, 0.027f, 0.029f);                               // 2π × 431 / 48000 × 0.5
    }

    [Fact]
    public void The_delay_measure_finds_a_tone_moved_by_a_known_number_of_frames_and_the_residual_sees_a_wrong_one()
    {
        const int rate = SelfCheck.Mp3Rate;
        var pcm = SelfCheck.LongTone(rate, 4);
        var early = pcm.Select(v => v / 32768f).ToArray();
        const int moved = 1105;                                                // LAME's own encoder delay, as it happens
        var late = new float[early.Length + moved * 2];
        Array.Copy(early, 0, late, moved * 2, early.Length);

        Assert.Equal(moved, SelfCheck.DelayOf(early, late, rate));
        Assert.True(SelfCheck.ResidualDb(early, late, moved, rate, 3 * rate) < -200, "the same tone, lined up, left something behind");
        // One frame out, a 431 Hz tone differs by about -21 dB: the measure must see that as wrong.
        double off = SelfCheck.ResidualDb(early, late, moved + 1, rate, 3 * rate);
        Assert.True(off > -30, $"a tone a frame out of line measured {off:0.0} dB, which the check would pass");
    }

    [Fact]
    public void The_silence_measure_sees_one_sample_that_is_not_silent()
    {
        var x = new float[96_000];
        Assert.Equal(0f, SelfCheck.Loudest(x, 0, 48_000));
        x[2 * 30_000 + 1] = 1e-6f;                                               // the right channel, at frame 30,000
        Assert.Equal(1e-6f, SelfCheck.Loudest(x, 0, 48_000));
        Assert.Equal(0f, SelfCheck.Loudest(x, 30_001, 48_000));
    }

    [Fact]
    public void Two_files_that_differ_by_one_byte_or_in_length_are_told_apart()
    {
        string a = Path.Combine(_s.Folder, "a.bin"), b = Path.Combine(_s.Folder, "b.bin"), c = Path.Combine(_s.Folder, "c.bin");
        File.WriteAllBytes(a, new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(b, new byte[] { 1, 2, 9, 4 });
        File.WriteAllBytes(c, new byte[] { 1, 2, 3, 4, 5, 6 });
        Assert.Equal(0, SelfCheck.DifferingBytes(a, a));
        Assert.Equal(1, SelfCheck.DifferingBytes(a, b));
        Assert.Equal(2, SelfCheck.DifferingBytes(a, c));
    }
}
