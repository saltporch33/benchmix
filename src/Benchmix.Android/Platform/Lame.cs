using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Benchmix.Phone.Platform;

/// <summary>
/// LAME's MP3 encoder (2026-12-05, milestone 2): libmp3lame 3.100, built from the unmodified
/// official source by scripts/android/build-lame.ps1 and packed in the APK as its own library,
/// libmp3lame.so. It is under the GNU Library General Public License, version 2 or later; the
/// About box says so. Android has no MP3 encoder of its own.
/// </summary>
internal static class Lame
{
    private const string Library = "libmp3lame";

    // MPEG_mode and vbr_mode, from lame.h.
    public const int JointStereo = 1;
    public const int VbrOff = 0;

    [DllImport(Library)] public static extern IntPtr lame_init();
    [DllImport(Library)] public static extern int lame_set_num_channels(IntPtr gf, int channels);
    [DllImport(Library)] public static extern int lame_set_in_samplerate(IntPtr gf, int rate);
    [DllImport(Library)] public static extern int lame_set_out_samplerate(IntPtr gf, int rate);
    [DllImport(Library)] public static extern int lame_set_brate(IntPtr gf, int kbps);
    [DllImport(Library)] public static extern int lame_set_mode(IntPtr gf, int mode);
    [DllImport(Library)] public static extern int lame_set_VBR(IntPtr gf, int mode);
    [DllImport(Library)] public static extern int lame_set_quality(IntPtr gf, int quality);
    [DllImport(Library)] public static extern int lame_set_bWriteVbrTag(IntPtr gf, int write);
    [DllImport(Library)] public static extern void lame_set_write_id3tag_automatic(IntPtr gf, int automatic);
    [DllImport(Library)] public static extern int lame_init_params(IntPtr gf);
    [DllImport(Library)] public static extern unsafe int lame_encode_buffer_interleaved_ieee_float(IntPtr gf, float* pcm, int frames, byte* mp3, int mp3Size);
    [DllImport(Library)] public static extern unsafe int lame_encode_flush(IntPtr gf, byte* mp3, int size);
    [DllImport(Library)] public static extern unsafe nuint lame_get_lametag_frame(IntPtr gf, byte* buffer, nuint size);
    [DllImport(Library)] public static extern int lame_close(IntPtr gf);
    [DllImport(Library)] public static extern IntPtr get_lame_version();

    /// <summary>LAME's own version string ("3.100"), or null when the library cannot be loaded.</summary>
    public static string? Version()
    {
        try { return Marshal.PtrToStringAnsi(get_lame_version()); }
        catch { return null; }
    }

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="path"/> as an MP3: constant
    /// <paramref name="kbps"/>, joint stereo, LAME's quality 2 (its recommended high quality). The
    /// file starts with LAME's own header frame, which tells a player that reads it how much of the
    /// start and the end is the encoder's padding. No ID3 tag is written.
    /// </summary>
    /// <param name="source">Stereo float, as the mix is pulled: -1 to 1 is full scale.</param>
    public static unsafe void Encode(ISampleProvider source, string path, int kbps, CancellationToken cancel)
    {
        int channels = source.WaveFormat.Channels, rate = source.WaveFormat.SampleRate;
        if (channels != 2) throw new InvalidOperationException($"The MP3 encoder is fed stereo; this is {channels} channels.");

        IntPtr gf = lame_init();
        if (gf == IntPtr.Zero) throw new InvalidOperationException("The MP3 encoder could not be started.");
        try
        {
            lame_set_num_channels(gf, channels);
            lame_set_in_samplerate(gf, rate);
            lame_set_out_samplerate(gf, rate);           // never LAME's own rate conversion: the rate is chosen before this
            lame_set_VBR(gf, VbrOff);
            lame_set_brate(gf, kbps);
            lame_set_mode(gf, JointStereo);
            lame_set_quality(gf, 2);
            lame_set_bWriteVbrTag(gf, 1);
            lame_set_write_id3tag_automatic(gf, 0);
            if (lame_init_params(gf) < 0) throw new InvalidOperationException($"The MP3 encoder will not take {kbps} kbps at {rate} Hz.");

            const int frames = 4096;
            var pcm = new float[frames * channels];
            var mp3 = new byte[frames * 5 / 4 + 7200];      // LAME's worst case for a block of this many frames
            using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            int got;
            while ((got = source.Read(pcm.AsSpan())) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int n;
                fixed (float* p = pcm)
                fixed (byte* m = mp3)
                    n = lame_encode_buffer_interleaved_ieee_float(gf, p, got / channels, m, mp3.Length);
                if (n < 0) throw new InvalidOperationException($"The MP3 encoder failed ({n}).");
                file.Write(mp3, 0, n);
            }
            int last;
            fixed (byte* m = mp3) last = lame_encode_flush(gf, m, mp3.Length);
            if (last < 0) throw new InvalidOperationException($"The MP3 encoder failed at the end ({last}).");
            file.Write(mp3, 0, last);

            // The header frame LAME left room for at the start, now that it knows the length.
            var tag = new byte[8192];
            nuint size;
            fixed (byte* t = tag) size = lame_get_lametag_frame(gf, t, (nuint)tag.Length);
            if (size > 0 && size <= (nuint)tag.Length && (long)size <= file.Length)
            {
                file.Position = 0;
                file.Write(tag, 0, (int)size);
            }
        }
        finally
        {
            lame_close(gf);
        }
    }
}
