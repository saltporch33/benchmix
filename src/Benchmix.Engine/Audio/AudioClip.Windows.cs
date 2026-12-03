using NAudio.Wave;

namespace Benchmix.Engine.Audio;

// The Windows half of AudioClip (2026-12-02): how a file is opened. Moved here unchanged from
// AudioClip.Load so that the phone's build, which has no Media Foundation, can leave this file out
// and supply its own. Files named *.Windows.cs are compiled by the desktop only.
public sealed partial class AudioClip
{
    private static partial WaveStream OpenReader(string path)
        => string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings
            {
                RequestFloatOutput = true,
                SingleReaderObject = true,
            });
}
