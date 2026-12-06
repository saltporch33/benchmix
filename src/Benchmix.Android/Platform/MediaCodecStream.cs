using System.Runtime.InteropServices;
using Android.Media;
using NAudio.Wave;

namespace Benchmix.Phone.Platform;

/// <summary>
/// A song file decoded by Android — MediaExtractor finds the audio in it, MediaCodec decodes it —
/// as the stream <c>AudioClip.Load</c> reads to the end. It is the phone's counterpart of the
/// desktop's Media Foundation reader, and only the opening differs: folding to stereo, converting
/// the rate and collecting the samples are the shared code's, as on the desktop.
///
/// <para>
/// It reads forward only, once. The format it reports is whatever the decoder puts out (16-bit for
/// MP3 on most phones, float where a decoder offers it), known before the first read: the
/// constructor runs the decoder until it has said.
/// </para>
/// <para>
/// An MP3 goes to the decoder many frames to a packet (2026-12-05). Since Android 10 the decoders
/// run in a process of their own, and every packet goes there and back; the decoder takes one
/// packet at a time, so one MP3 frame a packet meant one round trip for every 26 ms of song. A
/// four-minute MP3 took about twenty seconds to open on a Galaxy A54 (his report, 2026-12-05), and
/// 32 s of MP3 decoded at 7 times real time on the test phone. Keeping several packets queued did
/// not change that; 48 frames to a packet made it 150 to 200 times. A phone whose decoder does not
/// decode every frame of such a packet is found out first, on the file itself, and is fed one
/// frame a packet as before (<see cref="TakesSeveralFrames"/>). Other formats are one access unit
/// a packet, as their decoders require.
/// </para>
/// <para>
/// What it decodes can be written, as it goes, into a WAV beside the song (<see cref="DecodedCopy"/>):
/// the same bytes the decoder gave, so the song reads back sample for sample the same, and the next
/// opening reads that file instead of decoding again.
/// </para>
/// </summary>
internal sealed class MediaCodecStream : WaveStream
{
    private const int EncodingPcm16 = 2, EncodingPcm8 = 3, EncodingPcmFloat = 4, EncodingPcm24Packed = 21, EncodingPcm32 = 22;

    /// <summary>How long a turn that moved nothing waits for the decoder: 10 ms.</summary>
    private const long WaitMicroseconds = 10_000;

    /// <summary>Turns in a row that moved nothing, after every packet went in, before the decoder is taken to have finished: three seconds.</summary>
    private const int GiveUpAfterIdleTurns = 300;

    /// <summary>MP3 frames packed into one packet when the decoder takes several at once (see <see cref="TakesSeveralFrames"/>).</summary>
    private const int Mp3FramesPerPacket = 48;

    private readonly MediaExtractor _extractor = new();
    private readonly MediaCodec.BufferInfo _info = new();
    private MediaCodec? _codec;
    private int _framesPerPacket = 1;
    private long _framesFed, _framesOut;
    private int _samplesPerFrame;               // an MP3 frame's samples a channel, for the check at the end; 0 when not packing
    private Java.Nio.ByteBuffer? _rawBuffer;        // for a file that is already PCM: read straight from the extractor
    private WaveFormat? _format;
    private bool _inputDone, _outputDone, _endOfStream;
    private int _idleTurns;

    private byte[] _pending = new byte[1 << 16];
    private int _pendingAt, _pendingCount;
    private long _position;
    private readonly long _length;

    // The decoded copy being written, when one was asked for.
    private readonly string? _copyPath;
    private WaveFileWriter? _copy;

    /// <param name="path">The song.</param>
    /// <param name="copyPath">Where to keep what is decoded, or null not to keep it.</param>
    public MediaCodecStream(string path, string? copyPath = null)
    {
        _copyPath = copyPath;
        try
        {
            _extractor.SetDataSource(path);
            MediaFormat? format = null;
            string mime = "";
            int track = -1;
            for (int i = 0; i < _extractor.TrackCount; i++)
            {
                var candidate = _extractor.GetTrackFormat(i);
                string? m = candidate.GetString(MediaFormat.KeyMime);
                if (m is null || !m.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) continue;
                _extractor.SelectTrack(i);
                format = candidate;
                mime = m;
                track = i;
                break;
            }
            if (format is null) throw new InvalidDataException("There is no sound in that file.");

            // MP3 frames carry their own headers, so several can go to the decoder in one packet,
            // if this phone's decoder decodes them all: tried first, on this very file.
            if (string.Equals(mime, "audio/mpeg", StringComparison.OrdinalIgnoreCase) && TakesSeveralFrames(path, track, mime))
            {
                _framesPerPacket = Mp3FramesPerPacket;
                format.SetInteger(MediaFormat.KeyMaxInputSize, Mp3FramesPerPacket * MaxMp3FrameBytes);
                _samplesPerFrame = format.GetInteger(MediaFormat.KeySampleRate) >= 32000 ? 1152 : 576;
            }

            long durationUs = format.ContainsKey(MediaFormat.KeyDuration) ? format.GetLong(MediaFormat.KeyDuration) : 0;
            int rate = format.GetInteger(MediaFormat.KeySampleRate);
            int channels = format.GetInteger(MediaFormat.KeyChannelCount);

            if (string.Equals(mime, "audio/raw", StringComparison.OrdinalIgnoreCase))
            {
                int encoding = format.ContainsKey(MediaFormat.KeyPcmEncoding) ? format.GetInteger(MediaFormat.KeyPcmEncoding) : EncodingPcm16;
                _format = FormatFor(rate, channels, encoding);
                _rawBuffer = Java.Nio.ByteBuffer.AllocateDirect(1 << 18);
            }
            else
            {
                // Ask for float. A decoder that only makes 16-bit usually ignores the request and says
                // so in its output format, which is what is read; one that refuses the request outright
                // (a phone maker's own decoder may) is asked again without it.
                try
                {
                    format.SetInteger(MediaFormat.KeyPcmEncoding, EncodingPcmFloat);
                    _codec = Start(mime, format);
                }
                catch
                {
                    try { _codec?.Release(); } catch { }
                    _codec = null;
                    format.RemoveKey(MediaFormat.KeyPcmEncoding);
                    _codec = Start(mime, format);
                }
                while (_format is null && !_outputDone) Pump();
                if (_format is null) throw new InvalidDataException("The decoder produced no sound.");
            }
            _length = (long)(durationUs / 1e6 * _format.AverageBytesPerSecond);
        }
        catch
        {
            Release();
            throw;
        }
    }

    private static MediaCodec Start(string mime, MediaFormat format)
    {
        var codec = MediaCodec.CreateDecoderByType(mime);
        try
        {
            codec.Configure(format, null, null, MediaCodecConfigFlags.None);
            codec.Start();
            return codec;
        }
        catch
        {
            try { codec.Release(); } catch { }
            throw;
        }
    }

    public override WaveFormat WaveFormat => _format!;

    /// <summary>Estimated from the file's stated duration: enough for a progress bar and a first buffer size.</summary>
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException("A decoded song is read once, start to end.");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            if (_pendingCount == 0)
            {
                if (_outputDone) break;
                if (_codec is not null) Pump(); else PumpRaw();
                continue;
            }
            int n = Math.Min(_pendingCount, buffer.Length - done);
            _pending.AsSpan(_pendingAt, n).CopyTo(buffer.Slice(done));
            _pendingAt += n;
            _pendingCount -= n;
            done += n;
        }
        // Whole frames only: the sample provider on top divides by the frame size.
        int block = _format!.BlockAlign;
        int odd = done % block;
        if (odd != 0)
        {
            // Hand the incomplete frame back to the front of what is pending.
            done -= odd;
            Prepend(buffer.Slice(done, odd));
        }
        _position += done;
        if (_outputDone && _pendingCount == 0) FinishCopy();
        return done;
    }

    /// <summary>
    /// One turn of the decoder: hand over every packet it has room for, then collect every buffer
    /// of sound it has ready. Only a turn in which neither happened waits, and then briefly.
    /// </summary>
    private void Pump()
    {
        var codec = _codec!;
        bool moved = false;

        while (!_inputDone)
        {
            int inIndex = codec.DequeueInputBuffer(0);
            if (inIndex < 0) break;
            var input = codec.GetInputBuffer(inIndex)!;
            var (size, time) = Fill(input);
            if (size == 0)
            {
                codec.QueueInputBuffer(inIndex, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                _inputDone = true;
            }
            else codec.QueueInputBuffer(inIndex, 0, size, time, MediaCodecBufferFlags.None);
            moved = true;
        }

        long wait = moved ? 0 : WaitMicroseconds;
        while (!_outputDone)
        {
            int outIndex = codec.DequeueOutputBuffer(_info, wait);
            if (outIndex >= 0)
            {
                _format ??= FormatOf(codec.OutputFormat);
                if (_info.Size > 0)
                {
                    var output = codec.GetOutputBuffer(outIndex)!;
                    Append(output, _info.Offset, _info.Size);
                    _framesOut += _info.Size / _format.BlockAlign;
                }
                codec.ReleaseOutputBuffer(outIndex, false);
                if ((_info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) { _outputDone = true; _endOfStream = true; }
                moved = true;
            }
            else if (outIndex == (int)MediaCodecInfoState.OutputFormatChanged)
            {
                var changed = FormatOf(codec.OutputFormat);
                if (_copy is not null && !changed.Equals(_format)) AbandonCopy();      // a copy is one format throughout
                _format = changed;
                moved = true;
            }
            else break;                     // nothing more ready this turn
            wait = 0;
        }

        if (moved) _idleTurns = 0;
        else if (_inputDone && ++_idleTurns > GiveUpAfterIdleTurns)
        {
            // Everything has been fed in and the decoder has had three seconds to finish, without
            // saying it has. Some never do. What it gave is the song; waiting longer would be a hang.
            _outputDone = true;
        }
    }

    /// <summary>The longest an MP3 frame can be: 320 kbps at 32 kHz, padded, is 1441 bytes.</summary>
    private const int MaxMp3FrameBytes = 1500;

    /// <summary>
    /// Fills one packet for the decoder: one sample from the file, or for an MP3 on a phone whose
    /// decoder takes them, up to <see cref="Mp3FramesPerPacket"/> frames back to back.
    /// </summary>
    /// <returns>The bytes put in, 0 at the end of the file, and the time of the first.</returns>
    private (int Size, long Time) Fill(Java.Nio.ByteBuffer input)
    {
        int size = 0, frames = 0;
        long time = 0;
        int room = input.Capacity();
        while (frames < _framesPerPacket)
        {
            if (frames > 0 && size + MaxMp3FrameBytes > room) break;     // the next might not fit: send what there is
            int got = _extractor.ReadSampleData(input, size);
            if (got < 0) break;
            if (frames == 0) time = _extractor.SampleTime;
            size += got;
            frames++;
            _extractor.Advance();
        }
        _framesFed += frames;
        return (size, time);
    }

    /// <summary>
    /// Whether this phone's MP3 decoder decodes every frame of a packet that holds several, tried on
    /// the first frames of the file itself: the same twelve frames are decoded twice, a frame a
    /// packet and then all in one, and the second must give as much sound as the first, give or
    /// take half a frame. A decoder that took only the first frame of a packet would lose the rest
    /// of the song, silently; that one is fed a frame at a time.
    ///
    /// <para>
    /// The comparison is like with like because a decoder holds back a different amount at the start
    /// of different files (found 2026-12-05: six frames of a Windows-made MP3 gave 3,360 frames of
    /// sound, of a LAME-made one about 5,800). A fixed bar refused packing to the first, and a
    /// four-minute song opened in twenty seconds.
    /// </para>
    /// </summary>
    private static bool TakesSeveralFrames(string path, int track, string mime)
    {
        const int Frames = 12;
        long one = DecodeStart(path, track, mime, Frames, together: false, out int rate, out int bytes);
        long all = DecodeStart(path, track, mime, Frames, together: true, out _, out _);
        int samplesPerFrame = rate >= 32000 ? 1152 : 576;
        bool takes = one > 0 && all >= one - samplesPerFrame / 2;
        Android.Util.Log.Info("BenchmixCheck", $"decoder try: {Frames} MP3 frames ({bytes} bytes) gave {one} frames of sound fed one a packet, "
                                             + $"{all} fed in one packet: {(takes ? "packing" : "one frame a packet")}");
        return takes;
    }

    /// <summary>
    /// Decodes the first <paramref name="frames"/> MP3 frames of a file, one a packet or all in one,
    /// and says how many frames of sound came out: -1 when it could not be done.
    /// </summary>
    private static long DecodeStart(string path, int track, string mime, int frames, bool together, out int rate, out int bytes)
    {
        rate = 0;
        bytes = 0;
        var extractor = new MediaExtractor();
        MediaCodec? codec = null;
        try
        {
            extractor.SetDataSource(path);
            extractor.SelectTrack(track);
            var format = extractor.GetTrackFormat(track);
            rate = format.GetInteger(MediaFormat.KeySampleRate);
            format.SetInteger(MediaFormat.KeyMaxInputSize, frames * MaxMp3FrameBytes * 2);
            codec = Start(mime, format);

            var info = new MediaCodec.BufferInfo();
            long sound = 0;
            WaveFormat? output = null;
            int fed = 0;
            bool sentEnd = false;
            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until)
            {
                if (!sentEnd)
                {
                    int inIndex = codec.DequeueInputBuffer(10_000);
                    if (inIndex >= 0)
                    {
                        var input = codec.GetInputBuffer(inIndex)!;
                        int size = 0;
                        long time = 0;
                        int inThis = 0;
                        while (fed < frames && (together || inThis == 0))
                        {
                            int got = extractor.ReadSampleData(input, size);
                            if (got < 0) break;
                            if (inThis == 0) time = extractor.SampleTime;
                            size += got;
                            inThis++;
                            fed++;
                            extractor.Advance();
                        }
                        bytes += size;
                        if (inThis == 0)
                        {
                            if (fed < frames) return -1;                     // too short to tell
                            codec.QueueInputBuffer(inIndex, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                            sentEnd = true;
                        }
                        else codec.QueueInputBuffer(inIndex, 0, size, time, MediaCodecBufferFlags.None);
                    }
                }
                int outIndex = codec.DequeueOutputBuffer(info, 10_000);
                if (outIndex >= 0)
                {
                    output ??= FormatOf(codec.OutputFormat);
                    sound += info.Size;
                    codec.ReleaseOutputBuffer(outIndex, false);
                    if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) return sound / output.BlockAlign;
                }
                else if (outIndex == (int)MediaCodecInfoState.OutputFormatChanged) output = FormatOf(codec.OutputFormat);
            }
            return -1;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info("BenchmixCheck", $"decoder try failed: {ex.GetType().Name}: {ex.Message}");
            return -1;
        }
        finally
        {
            try { codec?.Stop(); } catch { }
            try { codec?.Release(); } catch { }
            try { extractor.Release(); } catch { }
        }
    }

    /// <summary>
    /// Packed, the decoder must have given a frame's worth of sound for every frame it was fed, less
    /// what it holds back at the start and the end: eight frames are allowed for that (found
    /// 2026-12-05: up to about three). A decoder that dropped even one frame a packet would be
    /// short by hundreds over a song. Then its copy is not kept, so the song is decoded again at the
    /// next opening rather than kept with holes in it.
    /// </summary>
    private bool GaveEveryFrame()
        => _samplesPerFrame == 0 || _framesOut >= (_framesFed - 8) * (long)_samplesPerFrame;

    /// <summary>A file that is PCM already: the extractor hands its bytes over as they are.</summary>
    private void PumpRaw()
    {
        var buffer = _rawBuffer!;
        buffer.Clear();
        int size = _extractor.ReadSampleData(buffer, 0);
        if (size < 0) { _outputDone = true; _endOfStream = true; return; }
        Append(buffer, 0, size);
        _extractor.Advance();
    }

    private void Append(Java.Nio.ByteBuffer from, int offset, int size)
    {
        if (_pendingCount == 0) _pendingAt = 0;
        int need = _pendingAt + _pendingCount + size;
        if (need > _pending.Length)
        {
            var bigger = new byte[Math.Max(need, _pending.Length * 2)];
            _pending.AsSpan(_pendingAt, _pendingCount).CopyTo(bigger);
            _pending = bigger;
            _pendingAt = 0;
        }
        int at = _pendingAt + _pendingCount;
        IntPtr address = from.GetDirectBufferAddress();
        if (address != IntPtr.Zero)
        {
            Marshal.Copy(address + offset, _pending, at, size);
        }
        else
        {
            from.Position(offset);
            from.Get(_pending, at, size);
        }
        _pendingCount += size;
        Keep(_pending.AsSpan(at, size));
    }

    // ---------------------------------------------------------------- the decoded copy

    /// <summary>Writes freshly decoded bytes into the copy. A copy that cannot be written is dropped, never the song.</summary>
    private void Keep(ReadOnlySpan<byte> bytes)
    {
        if (_copyPath is null || _format is null) return;
        try
        {
            _copy ??= new WaveFileWriter(_copyPath + ".part", _format);
            _copy.Write(bytes);
        }
        catch
        {
            AbandonCopy();
        }
    }

    /// <summary>
    /// The decoder said it reached the end: the copy holds the whole song and takes its name. A
    /// decoder that went quiet without saying so leaves no copy, so the next opening tries again.
    /// </summary>
    private void FinishCopy()
    {
        var copy = _copy;
        if (copy is null || _copyPath is null) return;
        _copy = null;
        try
        {
            copy.Dispose();
            if (!_endOfStream || !GaveEveryFrame())
            {
                if (_endOfStream)
                    Android.Util.Log.Warn("BenchmixCheck", $"decoder gave {_framesOut} frames for {_framesFed} MP3 frames: its copy is not kept");
                File.Delete(_copyPath + ".part");
                return;
            }
            File.Move(_copyPath + ".part", _copyPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(_copyPath + ".part"); } catch { }
        }
    }

    private void AbandonCopy()
    {
        try { _copy?.Dispose(); } catch { }
        _copy = null;
        if (_copyPath is not null) { try { File.Delete(_copyPath + ".part"); } catch { } }
    }

    private void Prepend(ReadOnlySpan<byte> bytes)
    {
        var joined = new byte[Math.Max(_pending.Length, bytes.Length + _pendingCount)];
        bytes.CopyTo(joined);
        _pending.AsSpan(_pendingAt, _pendingCount).CopyTo(joined.AsSpan(bytes.Length));
        _pending = joined;
        _pendingAt = 0;
        _pendingCount += bytes.Length;
    }

    private static WaveFormat FormatOf(MediaFormat output)
    {
        int rate = output.GetInteger(MediaFormat.KeySampleRate);
        int channels = output.GetInteger(MediaFormat.KeyChannelCount);
        int encoding = output.ContainsKey(MediaFormat.KeyPcmEncoding) ? output.GetInteger(MediaFormat.KeyPcmEncoding) : EncodingPcm16;
        return FormatFor(rate, channels, encoding);
    }

    private static WaveFormat FormatFor(int rate, int channels, int encoding) => encoding switch
    {
        EncodingPcmFloat => WaveFormat.CreateIeeeFloatWaveFormat(rate, channels),
        EncodingPcm8 => new WaveFormat(rate, 8, channels),
        EncodingPcm24Packed => new WaveFormat(rate, 24, channels),
        EncodingPcm32 => new WaveFormat(rate, 32, channels),
        _ => new WaveFormat(rate, 16, channels),
    };

    private void Release()
    {
        try { _codec?.Stop(); } catch { }
        try { _codec?.Release(); } catch { }
        _codec = null;
        try { _extractor.Release(); } catch { }
        try { _rawBuffer?.Dispose(); } catch { }
        _rawBuffer = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Read to the end, the copy was finished there. Anything else: no copy.
            if (_outputDone && _pendingCount == 0) FinishCopy(); else AbandonCopy();
            Release();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// The decoded copy of a song (2026-12-05): a WAV beside it holding exactly what the phone's
/// decoder made of it, written the first time the song is opened. Every later opening reads that
/// instead of decoding again, which is what made a project slow to reopen.
///
/// <para>
/// The copy is the decoder's own bytes, in the decoder's own format, so the song reads back sample
/// for sample as it did the first time (the self-check compares the two). It lives in the
/// project's folder, so deleting the project deletes it; a copy older than its song, or one that
/// cannot be read, is ignored and made again.
/// </para>
/// </summary>
internal static class DecodedCopy
{
    public const string Suffix = ".decoded.wav";

    public static string PathFor(string song) => song + Suffix;

    /// <summary>The song as a stream to decode: its copy when there is a good one, else the decoder, keeping a copy as it goes.</summary>
    public static WaveStream Open(string song)
    {
        string copy = PathFor(song);
        if (File.Exists(copy) && File.GetLastWriteTimeUtc(copy) >= File.GetLastWriteTimeUtc(song))
        {
            WaveFileReader? reader = null;
            try
            {
                reader = new WaveFileReader(copy);
                if (reader.Length > 0 && reader.Length % reader.WaveFormat.BlockAlign == 0) return reader;
            }
            catch { }
            try { reader?.Dispose(); } catch { }
            try { File.Delete(copy); } catch { }
        }
        return new MediaCodecStream(song, copy);
    }
}
