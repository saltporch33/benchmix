using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Benchmix.Engine.Audio;

// The Windows half of Renderer (2026-12-02): Windows' own MP3 encoder. Moved here unchanged from
// Renderer.cs. Files named *.Windows.cs are compiled by the desktop only; the phone's build has
// no Media Foundation and supplies its own encoder.
public static partial class Renderer
{
    private static partial long RenderMp3(MixGraph graph, string tmp, long total, IProgress<double>? progress,
                                          CancellationToken cancel, out string? note)
    {
        MediaFoundationApi.Startup();          // once per process; a session that opened a song has done it already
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

        var pcm = new Pcm16Of(feed);
        var type = MediaFoundationEncoder.SelectMediaType(AudioSubtypes.MFAudioFormat_MP3, pcm.WaveFormat, Mp3BitRate)
                   ?? throw new InvalidOperationException($"Windows offers no MP3 encoder for {pcm.WaveFormat.Channels} channels at {rate} Hz.");
        int kbps = type.AverageBytesPerSecond * 8 / 1000;      // read first: the encoder releases the type with itself
        using (var encoder = new MediaFoundationEncoder(type)) encoder.Encode(tmp, pcm);

        if (kbps != Mp3BitRate / 1000)
            note = (note is null ? "" : note + ". ") + $"The encoder offered {kbps} kbps, not {Mp3BitRate / 1000}";
        return source.Done;
    }
}
