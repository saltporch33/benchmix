using System.Diagnostics;
using Benchmix.Core;
using Benchmix.Core.Model;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Audio;

namespace Benchmix.Mobile;

/// <summary>
/// The checks Benchmix runs on itself, on the phone (2026-12-02): the phone's counterpart of the
/// desktop's verification switches. Nobody can watch a phone from the PC, so the app carries its
/// own probes and reports a verdict; the tests run the very same code against the desktop's
/// engine, where it must pass as well.
///
/// <para>
/// Every check is a measurement against something known, in the tests' house style: a source whose
/// value is its own position, never a constant tone, for anything about where audio lands; 431 Hz
/// rather than 440; a processed result against an unprocessed one; <c>==</c> where exactness is the
/// claim. They prove what they measure and no more. None of them is someone listening.
/// </para>
/// <para>
/// It makes no sound: the one check that plays does so with the master at zero.
/// </para>
/// </summary>
public static class SelfCheck
{
    public enum Outcome { Pass, Fail, NotRun }

    public sealed record Line(string Name, Outcome Outcome, string Detail)
    {
        public override string ToString() => $"{(Outcome == Outcome.NotRun ? "NOT RUN" : Outcome.ToString().ToUpperInvariant())}  {Name}: {Detail}";
    }

    public sealed class Options
    {
        /// <summary>A folder the checks may fill and that is theirs alone.</summary>
        public required string WorkFolder { get; init; }

        /// <summary>The phone's sound output for a given rate. Null where there is none (the tests): the timing check then says it did not run.</summary>
        public Func<int, IOutputDevices?>? Output { get; init; }

        /// <summary>The MP3 of the known tone that ships with the app, or null: the decode check then says it did not run.</summary>
        public string? Mp3Fixture { get; init; }

        /// <summary>Called as each check finishes, so a screen can fill in line by line.</summary>
        public Action<Line>? OnLine { get; init; }

        /// <summary>
        /// Where the platform keeps a song's decoded copy (the phone, since 2026-12-05), or null
        /// where it keeps none (the desktop): the opening check then says nothing about a copy.
        /// </summary>
        public Func<string, string>? DecodedCopyOf { get; init; }
    }

    /// <summary>True when nothing failed and something ran.</summary>
    public static bool Passed(IReadOnlyCollection<Line> lines)
        => lines.Count > 0 && lines.All(l => l.Outcome != Outcome.Fail) && lines.Any(l => l.Outcome == Outcome.Pass);

    public static async Task<IReadOnlyList<Line>> RunAsync(Options o)
    {
        var lines = new List<Line>();
        Directory.CreateDirectory(o.WorkFolder);

        async Task Run(string name, Func<Task<(Outcome Outcome, string Detail)>> check)
        {
            Line line;
            try
            {
                var (outcome, detail) = await check();
                line = new Line(name, outcome, detail);
            }
            catch (Exception ex)
            {
                line = new Line(name, Outcome.Fail, $"{ex.GetType().Name}: {ex.Message}");
            }
            lines.Add(line);
            o.OnLine?.Invoke(line);
        }

        string ramp = Path.Combine(o.WorkFolder, "ramp.wav");
        string through = Path.Combine(o.WorkFolder, "ramp-through.wav");
        await Run("A song comes through unchanged", () => UntouchedAsync(ramp, through));
        await Run("A split left alone changes nothing", () => SplitLeftAloneAsync(ramp, through, o.WorkFolder));
        await Run("A splice is crossfaded", () => SpliceAsync(o.WorkFolder));
        await Run("It saves by itself and reopens", () => SavingAsync(ramp, o.WorkFolder));
        await Run("An MP3 decodes as it should", () => DecodeAsync(o.Mp3Fixture));
        await Run("An export holds only what is heard", () => MixdownAsync(o.WorkFolder));
        string mp3 = Path.Combine(o.WorkFolder, "mp3", "export.mp3");
        await Run("An MP3 export is the mix", () => Mp3ExportAsync(o.WorkFolder, mp3));
        await Run("A song opens quickly", () => OpeningAsync(mp3, o.DecodedCopyOf));
        await Run("Sound keeps time and pause holds", () => OutputAsync(o));
        return lines;
    }

    // ---------------------------------------------------------------- 1: untouched is exact

    public const int RampRate = 44100;
    public const int RampFrames = RampRate * 3;

    /// <summary>
    /// Three seconds whose left channel is its own position (a 16-bit ramp, wrapping) and whose
    /// right is a fixed pseudo-random sequence: any frame that is moved, dropped, repeated or
    /// altered shows as a wrong sample.
    /// </summary>
    internal static short[] Ramp()
    {
        var pcm = new short[RampFrames * 2];
        uint lcg = 12345;
        for (int f = 0; f < RampFrames; f++)
        {
            pcm[f * 2] = (short)((f % 65536) - 32768);
            lcg = lcg * 1664525u + 1013904223u;
            pcm[f * 2 + 1] = (short)(lcg >> 16);
        }
        return pcm;
    }

    private static void EnsureRamp(string path)
    {
        if (!File.Exists(path)) WritePcm16(path, Ramp(), RampRate, 2);
    }

    private static async Task<(Outcome, string)> UntouchedAsync(string ramp, string through)
    {
        EnsureRamp(ramp);
        var pcm = Ramp();
        using var s = ProjectSession.CreateOffline(RampRate);
        await AddSongAsync(s, ramp);
        s.Project.LimiterEnabled = false;
        s.ApplyAll();
        Renderer.Render(s.Graph, through, new RenderOptions { Format = RenderFormat.Float32, ApplyLimiter = false, TailSeconds = 0 });

        var back = AudioClip.Load(through, RampRate);
        long wrong = WrongSamples(back.Samples, pcm, out long firstWrong);
        bool ok = back.FrameCount == RampFrames && wrong == 0;
        return (ok ? Outcome.Pass : Outcome.Fail,
                ok ? $"{RampFrames:N0} frames decoded, mixed and written; every sample is the one that went in"
                   : $"{wrong:N0} of {pcm.Length:N0} samples differ (the first at {firstWrong:N0}); {back.FrameCount:N0} frames came out of {RampFrames:N0}");
    }

    /// <summary>How many samples are not exactly the 16-bit value that was written, as the reader scales it.</summary>
    internal static long WrongSamples(float[] got, short[] expected, out long firstWrong)
    {
        firstWrong = -1;
        long wrong = Math.Abs((long)got.Length - expected.Length);
        int n = Math.Min(got.Length, expected.Length);
        for (int i = 0; i < n; i++)
        {
            if (got[i] == expected[i] / 32768f) continue;
            if (firstWrong < 0) firstWrong = i;
            wrong++;
        }
        return wrong;
    }

    // ---------------------------------------------------------------- 2: the seam rule

    private static async Task<(Outcome, string)> SplitLeftAloneAsync(string ramp, string through, string work)
    {
        EnsureRamp(ramp);
        if (!File.Exists(through)) return (Outcome.Fail, "there is no unsplit render to compare with: the first check did not finish");
        using var s = ProjectSession.CreateOffline(RampRate);
        var track = await AddSongAsync(s, ramp);
        s.Project.LimiterEnabled = false;
        foreach (double at in new[] { 0.7, 1.3, 2.2 }) TimelineEditor.Split(track, at, s);
        s.ApplyAll();
        int pieces = track.Clips.Count;

        string split = Path.Combine(work, "ramp-split.wav");
        Renderer.Render(s.Graph, split, new RenderOptions { Format = RenderFormat.Float32, ApplyLimiter = false, TailSeconds = 0 });
        long differing = DifferingBytes(through, split);
        bool ok = pieces == 4 && differing == 0;
        return (ok ? Outcome.Pass : Outcome.Fail,
                ok ? "cut in three places and left alone: the file is the same, byte for byte, as with no cut"
                   : $"{pieces} pieces (4 expected); {differing:N0} bytes differ from the uncut render");
    }

    internal static long DifferingBytes(string a, string b)
    {
        var x = File.ReadAllBytes(a);
        var y = File.ReadAllBytes(b);
        long differing = Math.Abs((long)x.Length - y.Length);
        int n = Math.Min(x.Length, y.Length);
        for (int i = 0; i < n; i++) if (x[i] != y[i]) differing++;
        return differing;
    }

    // ---------------------------------------------------------------- 3: a butt join

    public const int ToneRate = 48000;
    public const double ToneHz = 431;            // not 440: see the tests' house style

    internal static short[] Tone(int rate, double seconds)
    {
        int frames = (int)(rate * seconds);
        var pcm = new short[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            short v = (short)Math.Round(0.5 * 32767 * Math.Sin(2 * Math.PI * ToneHz * f / rate));
            pcm[f * 2] = v;
            pcm[f * 2 + 1] = v;
        }
        return pcm;
    }

    private static async Task<(Outcome, string)> SpliceAsync(string work)
    {
        string tone = Path.Combine(work, "tone.wav");
        var pcm = Tone(ToneRate, 4.0);
        WritePcm16(tone, pcm, ToneRate, 2);

        using var s = ProjectSession.CreateOffline(ToneRate);
        var track = await AddSongAsync(s, tone);
        s.Project.LimiterEnabled = false;
        TimelineEditor.Split(track, 1.0, s);
        TimelineEditor.Split(track, 1.7, s);
        if (track.Clips.Count != 3) return (Outcome.Fail, $"two cuts made {track.Clips.Count} pieces, not 3");
        TimelineEditor.Delete(track, track.Clips[1]);                 // 0.7 s goes: the tone's phase jumps by most of a cycle

        // The rest is dragged back until it snaps to the end of the first piece, as a finger would.
        var first = track.Clips[0];
        var rest = track.Clips[1];
        var move = new SectionMove(s, track, rest);
        move.DragTo(track, 1.03, new SnapSettings(true, 100));
        move.Commit();
        s.ApplyAll();

        bool butted = TimelineEditor.StartFrameOf(rest, s) == TimelineEditor.EndFrameOf(first, s);
        double crossfade = TimelineEditor.CrossfadeAt(track, rest, s);

        string spliced = Path.Combine(work, "tone-spliced.wav");
        Renderer.Render(s.Graph, spliced, new RenderOptions { Format = RenderFormat.Float32, ApplyLimiter = false, TailSeconds = 0 });
        var back = AudioClip.Load(spliced, ToneRate).Samples;

        int join = ToneRate;                                          // 1.0 s
        int fade = (int)(TimelineEditor.StandardCrossfadeSeconds * ToneRate);
        float atJoin = WorstStep(back, join - 32, join + fade + 32);
        float steady = WorstStep(back, 2400, 40000);
        // What the two cut ends would step by with nothing done about it.
        float bare = Math.Abs(pcm[(int)(1.7 * ToneRate) * 2] - pcm[(join - 1) * 2]) / 32768f;

        bool ok = butted && crossfade > 0 && atJoin <= steady * 1.5f;
        string detail = $"largest step at the join {atJoin:0.0000}, in the steady tone {steady:0.0000}; the cut ends bare would step {bare:0.0000}";
        if (!butted) detail = "the dragged piece did not land on the very frame the first ends on: " + detail;
        else if (crossfade <= 0) detail = "the join was not recognised as one to crossfade: " + detail;
        return (ok ? Outcome.Pass : Outcome.Fail, detail);
    }

    /// <summary>The largest jump between neighbouring samples of the left channel, between two frames.</summary>
    internal static float WorstStep(float[] interleavedStereo, int fromFrame, int toFrame)
    {
        float worst = 0;
        int frames = interleavedStereo.Length / 2;
        for (int f = Math.Max(1, fromFrame); f < Math.Min(frames, toFrame); f++)
        {
            float step = Math.Abs(interleavedStereo[f * 2] - interleavedStereo[(f - 1) * 2]);
            if (step > worst) worst = step;
        }
        return worst;
    }

    // ---------------------------------------------------------------- 4: saving

    private static async Task<(Outcome, string)> SavingAsync(string ramp, string work)
    {
        EnsureRamp(ramp);
        string folder = Path.Combine(work, "saving");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "check" + ProjectStore.Extension);

        var now = DateTime.UtcNow;                            // carried forward by hand below: the check does not wait two seconds
        string saved;
        bool early, due;
        using (var editor = await PhoneEditor.CreateAsync(path, ramp, "check", RampRate))
        {
            editor.UtcNow = () => now;
            editor.SeekTo(1.0);
            if (!editor.SplitAtPlayhead().Changed) return (Outcome.Fail, "the split that was to be saved did not happen");
            early = editor.AutosaveIfDue();                  // no time has passed: not yet
            now = now.AddSeconds(2.5);
            due = editor.AutosaveIfDue();                    // two seconds on: now
            saved = File.ReadAllText(path);
        }

        using var again = await PhoneEditor.OpenAsync(path);
        int clips = again.ClipsOn(0).Count;
        again.UtcNow = () => now;
        again.SaveNow();
        bool same = File.ReadAllText(path) == saved;
        int versions = ProjectStore.Versions(path).Count;

        bool ok = !early && due && clips == 2 && same && versions >= 1;
        return (ok ? Outcome.Pass : Outcome.Fail,
                ok ? $"an edit was written two seconds later, not before; reopened with its {clips} clips; saved again identical; {versions} version kept"
                   : $"saved at once: {early}; saved after two seconds: {due}; clips on reopening: {clips} (2 expected); identical when saved again: {same}; versions: {versions}");
    }

    // ---------------------------------------------------------------- 5: the platform's decoder

    /// <summary>
    /// The fixture is the tests' own tone made into an MP3 on the PC: four seconds at 44.1 kHz,
    /// 431 Hz at half scale from 0.5 s to 3.5 s. What comes out of this device's decoder is
    /// measured against that: how long, where the tone starts, how loud, what note.
    /// </summary>
    private static Task<(Outcome, string)> DecodeAsync(string? fixture)
    {
        if (fixture is null || !File.Exists(fixture)) return Task.FromResult((Outcome.NotRun, "no MP3 fixture came with this build"));
        const int rate = 44100;
        var clip = AudioClip.Load(fixture, rate);
        var x = clip.Samples;
        int frames = (int)clip.FrameCount;
        double seconds = frames / (double)rate;

        int onset = -1;
        for (int f = 0; f < frames; f++)
            if (Math.Abs(x[f * 2]) > 0.05f) { onset = f; break; }
        double onsetSeconds = onset / (double)rate;

        int from = rate, to = Math.Min(frames, rate * 3);                 // 1.0 s to 3.0 s: well inside the tone
        double sum = 0;
        int crossings = 0;
        for (int f = from; f < to; f++)
        {
            double v = x[f * 2];
            sum += v * v;
            if (f > from && x[(f - 1) * 2] < 0 && v >= 0) crossings++;
        }
        double span = Math.Max(1, to - from);
        double rms = Math.Sqrt(sum / span);
        double hz = crossings / (span / rate);

        bool ok = seconds is > 3.95 and < 4.15 && onsetSeconds is > 0.44 and < 0.60
               && rms is > 0.33 and < 0.375 && Math.Abs(hz - ToneHz) < 1.0;
        return Task.FromResult((ok ? Outcome.Pass : Outcome.Fail,
            $"{seconds:0.000}s long (4.000 went in), tone from {onsetSeconds:0.000}s (0.500), level {rms:0.0000} (0.3536), {hz:0.0} Hz (431.0)"));
    }

    // ---------------------------------------------------------------- 6: the mixdown rules (milestone 2)

    /// <summary>
    /// His rule for a mixdown (2026-12-02: "mixdown of only the solo'd tracks (and ends at last
    /// audible track)"), through the phone's own buttons: a 431 Hz tone split at 1 s and 3 s, its
    /// last second carried to track 2. With track 2 muted the file must stop being the tone at 3 s
    /// and end two seconds of tail later; with track 2 soloed it must hold only that last second.
    /// </summary>
    private static async Task<(Outcome, string)> MixdownAsync(string work)
    {
        string folder = Path.Combine(work, "mixdown");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        string tone = Path.Combine(folder, "tone.wav");
        WritePcm16(tone, Tone(ToneRate, 4.0), ToneRate, 2);

        using var editor = await PhoneEditor.CreateAsync(Path.Combine(folder, "mix" + ProjectStore.Extension), tone, "mix", ToneRate);
        editor.LimiterEnabled = false;
        editor.SeekTo(1.0);
        editor.SplitAtPlayhead();
        editor.SeekTo(3.0);
        editor.SplitAtPlayhead();
        var last = editor.ClipsOn(0).LastOrDefault();
        if (editor.TrackCount != PhoneEditor.TrackLanes || last is null || editor.ClipsOn(0).Count != 3)
            return (Outcome.Fail, $"{editor.TrackCount} tracks and {editor.ClipsOn(0).Count} clips on the first: 2 tracks and 3 clips expected");
        editor.SeekTo(0);                                                  // so the drag cannot snap to the playhead
        editor.BeginMove(last.Id);
        editor.DragMoveTo(1, 3.0, 100, 36);
        editor.EndMove();
        if (editor.ClipsOn(1).Count != 1 || editor.ClipsOn(1)[0].StartSeconds != 3.0)
            return (Outcome.Fail, "the last second did not land on track 2 at 3.000 s");

        editor.ToggleMute(1);
        string muted = Path.Combine(folder, "muted.wav");
        await editor.RenderAsync(muted, RenderFormat.Float32);
        editor.ToggleMute(1);
        editor.ToggleSolo(1);
        string soloed = Path.Combine(folder, "soloed.wav");
        await editor.RenderAsync(soloed, RenderFormat.Float32);

        var a = AudioClip.Load(muted, ToneRate);
        var b = AudioClip.Load(soloed, ToneRate);
        long tail = (long)(2.0 * ToneRate);
        bool mutedLength = a.FrameCount == 3L * ToneRate + tail;            // ends at 3 s, the last clip that can be heard
        bool mutedQuiet = Loudest(a.Samples, 3 * ToneRate, (int)a.FrameCount) == 0;
        bool mutedTone = Loudest(a.Samples, ToneRate / 2, 3 * ToneRate - ToneRate / 2) > 0.45f;
        bool soloLength = b.FrameCount == 4L * ToneRate + tail;             // ends at 4 s: track 2's clip
        bool soloQuiet = Loudest(b.Samples, 0, 3 * ToneRate) == 0;
        bool soloTone = Loudest(b.Samples, 3 * ToneRate + 2400, 4 * ToneRate - 2400) > 0.45f;

        bool ok = mutedLength && mutedQuiet && mutedTone && soloLength && soloQuiet && soloTone;
        return (ok ? Outcome.Pass : Outcome.Fail,
            $"track 2 muted: {a.FrameCount / (double)ToneRate:0.000}s (5.000: the tone to 3 s, then the tail), "
          + $"{(mutedQuiet ? "silent" : "NOT silent")} after 3 s{(mutedTone ? "" : ", and the tone MISSING before it")}; "
          + $"track 2 soloed: {b.FrameCount / (double)ToneRate:0.000}s (6.000), {(soloQuiet ? "silent" : "NOT silent")} before 3 s"
          + $"{(soloTone ? "" : ", and its second of tone MISSING")}");
    }

    /// <summary>The loudest sample of either channel between two frames.</summary>
    internal static float Loudest(float[] interleavedStereo, int fromFrame, int toFrame)
    {
        float most = 0;
        int frames = interleavedStereo.Length / 2;
        for (int f = Math.Max(0, fromFrame); f < Math.Min(frames, toFrame); f++)
            most = Math.Max(most, Math.Max(Math.Abs(interleavedStereo[f * 2]), Math.Abs(interleavedStereo[f * 2 + 1])));
        return most;
    }

    // ---------------------------------------------------------------- 7: an MP3 export (milestone 2)

    public const int Mp3Rate = 44100;
    public const double Mp3Seconds = 30;

    /// <summary>
    /// Thirty seconds of the 431 Hz tone at half scale, from 0.5 s to 29.5 s with 10 ms ramps, made
    /// into a project and exported twice through the editor: as a 32-bit WAV and as an MP3. The MP3
    /// is decoded by this device's own decoder and measured against the WAV: how late it starts,
    /// how long it is, its level and its note, and what is left when the two are subtracted.
    /// </summary>
    private static async Task<(Outcome, string)> Mp3ExportAsync(string work, string mp3)
    {
        string folder = Path.GetDirectoryName(mp3)!;
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        string song = Path.Combine(folder, "tone.wav");
        WritePcm16(song, LongTone(Mp3Rate, Mp3Seconds), Mp3Rate, 2);

        string wav = Path.Combine(folder, "export.wav");
        double encodeSeconds;
        string? note;
        using (var editor = await PhoneEditor.CreateAsync(Path.Combine(folder, "mp3" + ProjectStore.Extension), song, "mp3", Mp3Rate))
        {
            editor.LimiterEnabled = false;
            await editor.RenderAsync(wav, RenderFormat.Float32);
            var clock = Stopwatch.StartNew();
            var result = await editor.RenderAsync(mp3, RenderFormat.Mp3);
            encodeSeconds = clock.Elapsed.TotalSeconds;
            note = result.Note;
        }

        var a = AudioClip.Load(wav, Mp3Rate).Samples;
        var b = AudioClip.Load(mp3, Mp3Rate).Samples;
        int delay = DelayOf(a, b, Mp3Rate);
        double residualDb = ResidualDb(a, b, delay, 2 * Mp3Rate, (int)((Mp3Seconds - 2) * Mp3Rate));
        double levelDb = 20 * Math.Log10(Rms(b, 2 * Mp3Rate + delay, (int)((Mp3Seconds - 2) * Mp3Rate) + delay) / Rms(a, 2 * Mp3Rate, (int)((Mp3Seconds - 2) * Mp3Rate)));
        double hz = Hz(b, 2 * Mp3Rate + delay, (int)((Mp3Seconds - 2) * Mp3Rate) + delay, Mp3Rate);
        double longer = (b.Length - a.Length) / 2 / (double)Mp3Rate;
        long bytes = new FileInfo(mp3).Length;
        double kbps = bytes * 8 / (a.Length / 2.0 / Mp3Rate) / 1000;

        bool ok = residualDb < -30 && Math.Abs(levelDb) < 0.5 && Math.Abs(hz - ToneHz) < 1.0
               && delay is >= 0 and < 4410 && longer is > -0.01 and < 0.15;
        return (ok ? Outcome.Pass : Outcome.Fail,
            $"decoded {delay * 1000.0 / Mp3Rate:0.0} ms later and {longer * 1000:0} ms longer than the WAV of the same mix; "
          + $"what differs is {residualDb:0.0} dB below the tone; level {Math.Round(levelDb, 2):+0.00;-0.00;0.00} dB, {hz:0.0} Hz; "
          + $"about {kbps:0} kbps; encoded at {(Mp3Seconds + 2) / Math.Max(0.001, encodeSeconds):0}x real time"
          + (note is null ? "" : $" ({note})"));
    }

    /// <summary>The tone with silence either side: 0.5 s in, 0.5 s out, 10 ms ramps.</summary>
    internal static short[] LongTone(int rate, double seconds)
    {
        int frames = (int)(rate * seconds), from = rate / 2, to = frames - rate / 2, ramp = rate / 100;
        var pcm = new short[frames * 2];
        for (int f = from; f < to; f++)
        {
            double env = Math.Min(1, Math.Min(f - from, to - 1 - f) / (double)ramp);
            short v = (short)Math.Round(0.5 * 32767 * env * Math.Sin(2 * Math.PI * ToneHz * (f - from) / rate));
            pcm[f * 2] = pcm[f * 2 + 1] = v;
        }
        return pcm;
    }

    /// <summary>
    /// How many frames later <paramref name="late"/> carries <paramref name="early"/>: first by
    /// where each crosses a twentieth of full scale, then to the frame by the best match close by.
    /// </summary>
    internal static int DelayOf(float[] early, float[] late, int rate)
    {
        int Onset(float[] x)
        {
            for (int f = 0; f < x.Length / 2; f++) if (Math.Abs(x[f * 2]) > 0.05f) return f;
            return -1;
        }
        int a = Onset(early), b = Onset(late);
        if (a < 0 || b < 0) return -1;
        int guess = b - a, best = guess;
        double bestError = double.MaxValue;
        int from = rate, to = Math.Min(early.Length / 2, rate + rate / 10);          // a tenth of a second, a second in
        for (int lag = guess - 64; lag <= guess + 64; lag++)
        {
            if (lag < 0) continue;
            double error = 0;
            for (int f = from; f < to && f + lag < late.Length / 2; f++)
            {
                double d = late[(f + lag) * 2] - early[f * 2];
                error += d * d;
            }
            if (error < bestError) { bestError = error; best = lag; }
        }
        return best;
    }

    /// <summary>What is left of the left channel when <paramref name="early"/> is taken from <paramref name="late"/>, <paramref name="delay"/> frames on, in dB below the signal.</summary>
    internal static double ResidualDb(float[] early, float[] late, int delay, int fromFrame, int toFrame)
    {
        double signal = 0, rest = 0;
        for (int f = fromFrame; f < toFrame && f + delay < late.Length / 2 && f < early.Length / 2; f++)
        {
            double s = early[f * 2];
            double d = late[(f + delay) * 2] - s;
            signal += s * s;
            rest += d * d;
        }
        return signal <= 0 ? 0 : 10 * Math.Log10(Math.Max(1e-30, rest) / signal);
    }

    internal static double Rms(float[] x, int fromFrame, int toFrame)
    {
        double sum = 0;
        int n = 0;
        for (int f = Math.Max(0, fromFrame); f < Math.Min(x.Length / 2, toFrame); f++, n++) sum += x[f * 2] * x[f * 2];
        return n == 0 ? 0 : Math.Sqrt(sum / n);
    }

    internal static double Hz(float[] x, int fromFrame, int toFrame, int rate)
    {
        int crossings = 0;
        int from = Math.Max(1, fromFrame), to = Math.Min(x.Length / 2, toFrame);
        for (int f = from; f < to; f++)
            if (x[(f - 1) * 2] < 0 && x[f * 2] >= 0) crossings++;
        return crossings / (Math.Max(1, to - from) / (double)rate);
    }

    // ---------------------------------------------------------------- 8: opening a song (2026-12-05)

    /// <summary>
    /// The MP3 the last check wrote, opened twice the way a project opens its song. The first
    /// opening decodes it; on the phone that also writes the decoded copy. The second reads the
    /// copy, and must give the very same samples. Both are timed: a four-minute song took about
    /// twenty seconds to open on his phone before the decoder was changed (his report, 2026-12-05).
    /// </summary>
    private static Task<(Outcome, string)> OpeningAsync(string mp3, Func<string, string>? copyOf)
    {
        if (!File.Exists(mp3)) return Task.FromResult((Outcome.Fail, "there is no MP3 to open: the export check did not finish"));
        string? copy = copyOf?.Invoke(mp3);
        if (copy is not null && File.Exists(copy)) File.Delete(copy);

        var clock = Stopwatch.StartNew();
        var first = AudioClip.Load(mp3, Mp3Rate);
        double decodeSeconds = clock.Elapsed.TotalSeconds;
        bool kept = copy is null || File.Exists(copy);
        clock.Restart();
        var second = AudioClip.Load(mp3, Mp3Rate);
        double againSeconds = clock.Elapsed.TotalSeconds;

        bool same = first.Samples.Length == second.Samples.Length && first.Samples.AsSpan().SequenceEqual(second.Samples);
        double seconds = first.DurationSeconds;
        double speed = seconds / Math.Max(0.001, decodeSeconds);
        bool ok = same && kept && speed >= MinimumDecodeSpeed;
        string how = copy is null ? "decoded again" : kept ? "from its decoded copy" : "with NO decoded copy kept";
        return Task.FromResult((ok ? Outcome.Pass : Outcome.Fail,
            $"{seconds:0.0}s of MP3 decoded in {decodeSeconds:0.00}s ({speed:0}x real time, {MinimumDecodeSpeed}x needed); "
          + $"opened again {how} in {againSeconds:0.00}s, {(same ? "sample for sample the same" : "and it DIFFERS")}"));
    }

    /// <summary>
    /// The slowest decoding that passes: twenty-five times real time, a four-minute song in under
    /// ten seconds, twice what the decoder as first shipped managed on his phone (about twelve
    /// times: four minutes in twenty seconds). The test phone's own speed varies a lot from run to
    /// run (47 to 205 times on 2026-12-05), so the bar is set to catch the old way, not to grade.
    /// </summary>
    public const int MinimumDecodeSpeed = 25;

    // ---------------------------------------------------------------- 9: the sound output, silently

    private static async Task<(Outcome, string)> OutputAsync(Options o)
    {
        if (o.Output is null) return (Outcome.NotRun, "there is no sound output in this run");
        string folder = Path.Combine(o.WorkFolder, "output");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        string tone = Path.Combine(folder, "tone.wav");
        WritePcm16(tone, Tone(ToneRate, 6.0), ToneRate, 2);

        using var editor = await PhoneEditor.CreateAsync(Path.Combine(folder, "output" + ProjectStore.Extension), tone, "output", ToneRate, o.Output);
        var engine = editor.Session.Engine;
        if (engine.IsOffline) return (Outcome.Fail, "the sound output could not be opened");

        editor.Session.Project.MasterGain = 0;                // silent: nothing may come out of the speaker
        editor.Session.ApplyAll();
        long start = editor.Session.SecondsToFrames(0.5);
        editor.PlayFrom(0.5);

        await Task.Delay(800);                                // let it settle
        var clock = Stopwatch.StartNew();
        long p1 = engine.PositionFrames;
        int u1 = editor.Output?.Underruns ?? 0;
        await Task.Delay(3000);
        double elapsed = clock.Elapsed.TotalSeconds;
        long p2 = engine.PositionFrames;
        int dropouts = (editor.Output?.Underruns ?? 0) - u1;
        double ratio = (p2 - p1) / (elapsed * ToneRate);
        double behind = editor.Output?.LatencySeconds ?? 0;

        double shown = editor.PlayheadSeconds;
        editor.Pause();
        double held = editor.PlayheadSeconds;
        await Task.Delay(300);
        bool still = editor.PlayheadSeconds == held && !editor.IsPlaying;
        bool near = Math.Abs(held - shown) < 0.06;

        editor.ReturnToPlayStart();
        bool back = engine.PositionFrames == start;

        bool ok = ratio is > 0.95 and < 1.05 && dropouts == 0 && still && near && back;
        return (ok ? Outcome.Pass : Outcome.Fail,
            $"{ratio:0.000}x real time over {elapsed:0.0}s with {dropouts} dropouts, heard {behind * 1000:0} ms behind; "
          + $"pause held at {held:0.000}s, {(held - shown) * 1000:+0;-0;0} ms from the playhead{(still ? "" : ", and then MOVED")}; "
          + $"back to where play started: {(back ? "on the frame" : "NOT on the frame")}");
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<TrackModel> AddSongAsync(ProjectSession s, string path)
    {
        var track = s.AddEmptyTrack();
        track.SourcePath = path;
        track.Clips.Add(new ClipModel { SourcePath = path });
        await s.LoadAudioAsync(track);
        if (!s.HasAllAudio(track)) throw new InvalidOperationException($"could not read {Path.GetFileName(path)}");
        s.ApplyAll();
        return track;
    }

    /// <summary>A 16-bit PCM WAV, written here so the check owns every byte it compares against.</summary>
    internal static void WritePcm16(string path, short[] interleaved, int rate, int channels)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        int dataBytes = interleaved.Length * 2;
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);                                    // PCM
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * channels * 2);
        w.Write((short)(channels * 2));
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(dataBytes);
        foreach (short v in interleaved) w.Write(v);
    }
}
