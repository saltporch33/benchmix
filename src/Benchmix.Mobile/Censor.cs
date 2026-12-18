using System.Text.Json;
using Benchmix.Engine.Audio;
using Benchmix.Engine.Dsp;

namespace Benchmix.Mobile;

/// <summary>How a clip's words are hidden (milestone 4). None is the song as it is.</summary>
public enum CensorKind { None, Reverse, Muffle }

/// <summary>
/// Where a censored file came from: the stretch of the original song it was made from,
/// <c>[First, End)</c> in that song's frames, with the clip's own part <c>[ClipStart, ClipEnd)</c>
/// inside it and the rest the handles either side.
/// </summary>
public sealed record CensorInfo(CensorKind Kind, string OriginalPath, long First, long End, long ClipStart, long ClipEnd)
{
    /// <summary>Where the clip's own part starts in the censored file.</summary>
    public long MiddleStart => Kind == CensorKind.Reverse ? End - ClipEnd : ClipStart - First;

    /// <summary>A stretch of the censored file, as the stretch of the song that plays at the same place.</summary>
    /// <remarks>
    /// Positional, not mirrored, for a reversed file too: half of a reversed clip put back plays
    /// that half's own words, the ones that were there before, not the other end's.
    /// </remarks>
    public (long Start, long End) ToOriginal(long start, long end)
        => (ClipStart + (start - MiddleStart), ClipStart + (end - MiddleStart));
}

/// <summary>
/// Milestone 4, censoring (the owner's list, 2026-12-02: <i>"add censorship to obscure foul language
/// without having to go totally silent"</i>). A clip's stretch of the song is written once, reversed
/// or muffled, to a file of its own in the project's <c>censored</c> folder, and the clip is pointed
/// at it — as a clip pasted from another song points at that song. The engine plays it as it plays
/// anything else, so preview and export are the one signal path, and a censored clip splits,
/// moves, copies and loops like any other.
///
/// The file carries a quarter of a second of the same treatment either side of the clip. The
/// engine crossfades a splice from the outgoing clip's continuation (<c>CaptureHandle</c>), so the
/// splice out of a censored clip fades from more of the censored sound, not from silence, and a
/// clip trimmed outwards finds more of it.
/// </summary>
public static class Censor
{
    public const double HandleSeconds = 0.25;

    /// <summary>
    /// The muffle: a fourth-order low-pass at 350 Hz, two Butterworth sections. Speech is understood
    /// mostly from 1 to 4 kHz; above 350 Hz this falls 24 dB an octave, so the beat and the bass go
    /// on and the words are a murmur through a wall.
    /// </summary>
    public const double MuffleHz = 350;

    private static readonly double[] ButterworthQ = { 0.54119610, 1.30656296 };

    /// <summary>A censored clip is refused past this: censoring is for a word or a line.</summary>
    public const double LongestSeconds = 30;

    public const string FolderName = "censored";

    public static string FolderFor(string projectPath)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? ".", FolderName);

    private static string InfoPath(string wavPath) => wavPath + ".json";

    /// <summary>What a file is, if Censor wrote it; null for a song.</summary>
    public static CensorInfo? InfoOf(string sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath)) return null;
        var dir = Path.GetFileName(Path.GetDirectoryName(sourcePath) ?? "");
        if (!string.Equals(dir, FolderName, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var json = File.ReadAllText(InfoPath(sourcePath));
            return JsonSerializer.Deserialize<CensorInfo>(json);
        }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Writes <paramref name="kind"/> of <c>[clipStart, clipEnd)</c> of <paramref name="song"/>, with
    /// its handles, to a new file in <paramref name="folder"/>. Returns the file and what it is.
    /// </summary>
    public static (string Path, CensorInfo Info) Write(AudioClip song, long clipStart, long clipEnd, CensorKind kind, string folder)
    {
        if (kind == CensorKind.None) throw new ArgumentException("Nothing to write for None.", nameof(kind));
        long handle = (long)Math.Round(HandleSeconds * song.SampleRate);
        long first = Math.Max(0, clipStart - handle);
        long end = Math.Min(song.FrameCount, clipEnd + handle);
        int ch = song.Channels;

        var samples = new float[(end - first) * ch];
        Array.Copy(song.Samples, first * ch, samples, 0, samples.Length);
        if (kind == CensorKind.Reverse) Reverse(samples, ch);
        else Muffle(samples, ch, song.SampleRate);

        Directory.CreateDirectory(folder);
        string path = System.IO.Path.Combine(folder, $"{(kind == CensorKind.Reverse ? "reversed" : "muffled")}-{Guid.NewGuid():N}.wav");
        AudioClip.FromSamples(System.IO.Path.GetFileName(path), Stereo(samples, ch), song.SampleRate).SaveWav(path);
        var info = new CensorInfo(kind, song.SourcePath, first, end, clipStart, clipEnd);
        File.WriteAllText(InfoPath(path), JsonSerializer.Serialize(info));
        return (path, info);
    }

    /// <summary>Frames in reverse order, each frame's channels kept as they were.</summary>
    public static void Reverse(float[] interleaved, int channels)
    {
        long frames = interleaved.Length / channels;
        for (long i = 0, j = frames - 1; i < j; i++, j--)
            for (int c = 0; c < channels; c++)
                (interleaved[i * channels + c], interleaved[j * channels + c]) = (interleaved[j * channels + c], interleaved[i * channels + c]);
    }

    /// <summary>The muffle, run forward from the first frame: the handle before the clip settles it.</summary>
    public static void Muffle(float[] interleaved, int channels, int sampleRate)
    {
        for (int c = 0; c < channels; c++)
        {
            var sections = ButterworthQ.Select(q => Biquad.LowPass(MuffleHz, q, sampleRate)).ToArray();
            for (long i = c; i < interleaved.Length; i += channels)
            {
                double x = interleaved[i];
                for (int s = 0; s < sections.Length; s++) x = sections[s].Process(x);
                interleaved[i] = (float)x;
            }
        }
    }

    private static float[] Stereo(float[] interleaved, int channels)
    {
        if (channels == 2) return interleaved;
        long frames = interleaved.Length / channels;
        var stereo = new float[frames * 2];
        for (long f = 0; f < frames; f++)
        {
            stereo[f * 2] = interleaved[f * channels];
            stereo[f * 2 + 1] = interleaved[f * channels + Math.Min(1, channels - 1)];
        }
        return stereo;
    }
}
