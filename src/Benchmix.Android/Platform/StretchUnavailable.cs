// The phone has no time-stretcher (2026-12-02): it changes neither tempo nor pitch, and the
// stretcher's package has no Android library. TrackVoice.cs names the stretcher's type, so this
// stand-in carries the name and the members TrackVoice uses, and nothing else.
//
// It is never reached while a track's tempo is 1.0 and its pitch 0, which is all the phone ever
// sets: TrackVoice copies such a track straight through (IsUnprocessed) and builds no stretcher.
// If something ever does ask for one, it is told so, on the spot, instead of playing wrong sound.
namespace Signalsmith;

internal sealed unsafe class Stretch : IDisposable
{
    private static PlatformNotSupportedException No()
        => new("Benchmix on the phone has no time-stretcher: a track's tempo and pitch stay as the song's.");

    public Stretch() => throw No();

    public void PresetDefault(int channels, double sampleRate, bool splitComputation) => throw No();
    public int InputLatency() => throw No();
    public int OutputLatency() => throw No();
    public int SeekLength() => throw No();
    public int OutputSeekLength(double playbackRate) => throw No();
    public void Reset() => throw No();
    public void Seek(ReadOnlySpan<float> input, int frames, double playbackRate) => throw No();
    public void OutputSeek(float* input, int frames) => throw No();
    public void Process(ReadOnlySpan<float> input, int inputFrames, Span<float> output, int outputFrames) => throw No();
    public void SetTransposeSemitones(float semitones, float tonalityLimit) => throw No();
    public void SetFormantSemitones(float semitones, bool compensatePitch) => throw No();
    public void Dispose() { }
}
