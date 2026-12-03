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
/// </summary>
internal sealed class MediaCodecStream : WaveStream
{
    private const int EncodingPcm16 = 2, EncodingPcm8 = 3, EncodingPcmFloat = 4, EncodingPcm24Packed = 21, EncodingPcm32 = 22;
    private const long TimeoutMicroseconds = 10_000;

    private readonly MediaExtractor _extractor = new();
    private readonly MediaCodec.BufferInfo _info = new();
    private MediaCodec? _codec;
    private Java.Nio.ByteBuffer? _rawBuffer;        // for a file that is already PCM: read straight from the extractor
    private WaveFormat? _format;
    private bool _inputDone, _outputDone;

    private byte[] _pending = new byte[1 << 16];
    private int _pendingAt, _pendingCount;
    private long _position;
    private readonly long _length;

    public MediaCodecStream(string path)
    {
        try
        {
            _extractor.SetDataSource(path);
            MediaFormat? format = null;
            string mime = "";
            for (int i = 0; i < _extractor.TrackCount; i++)
            {
                var candidate = _extractor.GetTrackFormat(i);
                string? m = candidate.GetString(MediaFormat.KeyMime);
                if (m is null || !m.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) continue;
                _extractor.SelectTrack(i);
                format = candidate;
                mime = m;
                break;
            }
            if (format is null) throw new InvalidDataException("There is no sound in that file.");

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
        return done;
    }

    /// <summary>One turn of the decoder: feed it a packet if it will take one, collect what it has ready.</summary>
    private void Pump()
    {
        var codec = _codec!;
        if (!_inputDone)
        {
            int inIndex = codec.DequeueInputBuffer(TimeoutMicroseconds);
            if (inIndex >= 0)
            {
                var input = codec.GetInputBuffer(inIndex)!;
                int size = _extractor.ReadSampleData(input, 0);
                if (size < 0)
                {
                    codec.QueueInputBuffer(inIndex, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                    _inputDone = true;
                }
                else
                {
                    codec.QueueInputBuffer(inIndex, 0, size, _extractor.SampleTime, MediaCodecBufferFlags.None);
                    _extractor.Advance();
                }
            }
        }

        int outIndex = codec.DequeueOutputBuffer(_info, TimeoutMicroseconds);
        if (outIndex >= 0)
        {
            _format ??= FormatOf(codec.OutputFormat);
            if (_info.Size > 0)
            {
                var output = codec.GetOutputBuffer(outIndex)!;
                Append(output, _info.Offset, _info.Size);
            }
            codec.ReleaseOutputBuffer(outIndex, false);
            if ((_info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) _outputDone = true;
            _idleTurns = 0;
        }
        else if (outIndex == (int)MediaCodecInfoState.OutputFormatChanged)
        {
            _format = FormatOf(codec.OutputFormat);
            _idleTurns = 0;
        }
        else if (_inputDone && ++_idleTurns > 300)
        {
            // Everything has been fed in and the decoder has had three seconds to finish, without
            // saying it has. Some never do. What it gave is the song; waiting longer would be a hang.
            _outputDone = true;
        }
    }

    private int _idleTurns;

    /// <summary>A file that is PCM already: the extractor hands its bytes over as they are.</summary>
    private void PumpRaw()
    {
        var buffer = _rawBuffer!;
        buffer.Clear();
        int size = _extractor.ReadSampleData(buffer, 0);
        if (size < 0) { _outputDone = true; return; }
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
        IntPtr address = from.GetDirectBufferAddress();
        if (address != IntPtr.Zero)
        {
            Marshal.Copy(address + offset, _pending, _pendingAt + _pendingCount, size);
        }
        else
        {
            from.Position(offset);
            from.Get(_pending, _pendingAt + _pendingCount, size);
        }
        _pendingCount += size;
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
        if (disposing) Release();
        base.Dispose(disposing);
    }
}
