using NAudio.Wave;

// The phone's halves of the three engine classes whose Windows halves are in *.Windows.cs files:
// how a song file is opened, which sound output there is, and the MP3 encoder.
namespace Benchmix.Engine.Audio;

public sealed partial class AudioClip
{
    /// <summary>
    /// A WAV goes through the same reader as on the desktop, so it is read sample for sample.
    /// Anything else — MP3, M4A, FLAC, OGG — goes through Android's own decoders.
    /// </summary>
    private static partial WaveStream OpenReader(string path)
        => string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new Benchmix.Phone.Platform.MediaCodecStream(path);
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
    private static partial long RenderMp3(MixGraph graph, string tmp, long total, IProgress<double>? progress,
                                          CancellationToken cancel, out string? note)
    {
        note = null;
        throw new NotSupportedException("MP3 export is not in this build of Benchmix for the phone yet.");
    }
}
