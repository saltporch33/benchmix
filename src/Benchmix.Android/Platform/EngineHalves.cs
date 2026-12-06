using NAudio.Wave;

// The phone's halves of the three engine classes whose Windows halves are in *.Windows.cs files:
// how a song file is opened, which sound output there is, and the MP3 encoder.
namespace Benchmix.Engine.Audio;

public sealed partial class AudioClip
{
    /// <summary>
    /// A WAV goes through the same reader as on the desktop, so it is read sample for sample.
    /// Anything else — MP3, M4A, FLAC, OGG — goes through Android's own decoders the first time,
    /// and from the decoded copy kept beside it after that (2026-12-05).
    /// </summary>
    private static partial WaveStream OpenReader(string path)
        => string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : Benchmix.Phone.Platform.DecodedCopy.Open(path);
}

public sealed partial class PlaybackEngine
{
    // The phone's output is opened at the project's own rate, so it is always handed over
    // (ProjectSession.CreateOn): there is no "whatever is there" to fall back on.
    private static partial IOutputDevices DefaultDevices()
        => throw new InvalidOperationException("On the phone the sound output is given, at the project's rate.");
}

public static partial class Renderer
{
    /// <summary>
    /// The phone's MP3 (2026-12-05): LAME, fed the mix exactly as the WAV loop pulls it — the same
    /// blocks through <see cref="GraphSource"/>, through the same rate conversion when MP3 cannot
    /// hold the mix's rate. LAME takes the float mix as it is; the desktop's encoder needs 16-bit,
    /// and is given the WAV's dither first.
    /// </summary>
    private static partial long RenderMp3(MixGraph graph, string tmp, long total, IProgress<double>? progress,
                                          CancellationToken cancel, out string? note)
    {
        var source = new GraphSource(graph, total, progress, cancel);
        ISampleProvider feed = source;
        int rate = Mp3RateFor(graph.SampleRate);
        note = null;
        if (rate != graph.SampleRate)
        {
            long frames = (long)Math.Ceiling(total * (double)rate / graph.SampleRate);
            feed = new FramesOf(new DeviceRateConverter(source, rate), frames);
            note = $"The MP3 was converted from {graph.SampleRate / 1000.0:0.#} kHz to {rate / 1000.0:0.#} kHz, which MP3 can hold";
        }
        Benchmix.Phone.Platform.Lame.Encode(feed, tmp, Mp3BitRate / 1000, cancel);
        return source.Done;
    }
}
