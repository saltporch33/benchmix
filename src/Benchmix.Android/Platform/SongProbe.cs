using NAudio.Wave;

namespace Benchmix.Phone.Platform;

/// <summary>
/// What rate a song is at and how long it is, read the way it will be decoded: a project takes its
/// first song's rate and keeps it. The decoder's own answer is used rather than the file's header,
/// because for some files (HE-AAC) the header names half the rate the decoder puts out.
/// </summary>
internal static class SongProbe
{
    /// <summary>
    /// The longest file opened. A song is held decoded in memory, about 21 MB a minute; an hour-long
    /// set would be over a gigabyte, and Android would close the app rather than say so.
    /// </summary>
    public const double LongestMinutes = 20;

    public static (int Rate, double Seconds) Of(string path)
    {
        using WaveStream reader = string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new MediaCodecStream(path);
        int rate = reader.WaveFormat.SampleRate;
        if (rate is < 8000 or > 192000) throw new InvalidDataException($"That file is at {rate} Hz, which the phone's sound output cannot play.");
        double seconds = reader.TotalTime.TotalSeconds;
        if (seconds > LongestMinutes * 60)
            throw new InvalidDataException($"That file is {seconds / 60:0} minutes long. Benchmix on the phone holds the whole song in memory, and stops at {LongestMinutes:0} minutes.");
        return (rate, seconds);
    }
}
