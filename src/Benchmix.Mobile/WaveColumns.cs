using Benchmix.Engine.Audio;

namespace Benchmix.Mobile;

/// <summary>
/// What a clip's waveform is at each pixel column: the lowest and the highest sample the column
/// covers. Zoomed out, that is read from the song's peak envelope (<see cref="PeakData"/>, as the
/// desktop draws it); zoomed in past the envelope's grain, from the samples themselves, so a cut
/// can be placed on the consonant rather than somewhere in its twelve milliseconds.
/// </summary>
public static class WaveColumns
{
    /// <summary>
    /// Fills <paramref name="min"/> and <paramref name="max"/> for the columns <paramref name="firstColumn"/>
    /// onward. Column <c>k</c> covers the clip's frames from <c>k × framesPerPixel</c> to
    /// <c>(k + 1) × framesPerPixel</c>, counted from the clip's own start.
    /// </summary>
    /// <returns>How many columns were filled: fewer than asked when the clip ends first.</returns>
    public static int Compute(AudioClip audio, long sourceStartFrame, long lengthFrames, double framesPerPixel,
                              long firstColumn, Span<float> min, Span<float> max)
    {
        int count = Math.Min(min.Length, max.Length);
        if (count == 0 || lengthFrames <= 0 || !(framesPerPixel > 0)) return 0;

        var peaks = audio.EnsurePeaks();
        bool fromPeaks = framesPerPixel >= peaks.SamplesPerBucket;
        var samples = audio.Samples;
        int channels = audio.Channels;
        long fileFrames = audio.FrameCount;

        int filled = 0;
        for (int k = 0; k < count; k++)
        {
            long from = (long)Math.Floor((firstColumn + k) * framesPerPixel);
            long to = (long)Math.Floor((firstColumn + k + 1) * framesPerPixel);
            if (from >= lengthFrames) break;
            if (to <= from) to = from + 1;                       // closer in than a frame a pixel: the one frame under it
            to = Math.Min(to, lengthFrames);

            long a = sourceStartFrame + from, b = sourceStartFrame + to;
            float lo = 0, hi = 0;
            if (fromPeaks)
            {
                int first = (int)Math.Min(peaks.BucketCount - 1, a / peaks.SamplesPerBucket);
                int last = (int)Math.Min(peaks.BucketCount - 1, (b - 1) / peaks.SamplesPerBucket);
                lo = float.MaxValue;
                hi = float.MinValue;
                for (int i = first; i <= last; i++)
                {
                    if (peaks.Min[i] < lo) lo = peaks.Min[i];
                    if (peaks.Max[i] > hi) hi = peaks.Max[i];
                }
            }
            else
            {
                lo = float.MaxValue;
                hi = float.MinValue;
                for (long f = a; f < b && f < fileFrames; f++)
                {
                    // The mono sum the peak envelope is made of, so the picture does not change character at the switch.
                    float v = 0;
                    for (int c = 0; c < channels; c++) v += samples[f * channels + c];
                    v /= channels;
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                if (lo > hi) { lo = 0; hi = 0; }
            }
            min[k] = lo;
            max[k] = hi;
            filled++;
        }
        return filled;
    }
}
