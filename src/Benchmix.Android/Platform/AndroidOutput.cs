using System.Runtime.InteropServices;
using Android.Media;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using NAudio.Wave;

namespace Benchmix.Phone.Platform;

/// <summary>
/// The phone's sound output, behind the engine's own <see cref="IOutputDevices"/>: one AudioTrack,
/// opened at the project's rate. Android converts if the speaker or the headphones run at another
/// rate, and moves the sound itself when headphones come or go, so there is never a change of
/// output for the engine to follow.
/// </summary>
internal sealed class AndroidOutput : IOutputDevices, IPhoneOutput
{
    private readonly int _rate;
    private TrackPlayer? _player;

    public AndroidOutput(int rate) => _rate = rate;

    /// <summary>Never raised: see the class comment.</summary>
#pragma warning disable CS0067
    public event EventHandler? Changed;
#pragma warning restore CS0067

    public OutputEndpoint? Current() => new OutputEndpoint("android", "Phone", _rate);

    public IWavePlayer Open(OutputEndpoint output) => _player = new TrackPlayer(output.SampleRate);

    public double LatencySeconds => _player?.LatencySeconds ?? 0;
    public void DropQueued() => _player?.DropQueued();
    public int Underruns => _player?.Underruns ?? 0;

    public void Dispose() { }
}

/// <summary>
/// Feeds an AudioTrack from the engine on a thread of its own, as float, in blocks of about 20 ms.
/// The engine keeps the stream running and hands over silence while stopped, as it does on the
/// desktop; <see cref="DropQueued"/> empties what the track still holds so that a pause is heard at
/// once and a play starts at once.
/// </summary>
internal sealed class TrackPlayer : IWavePlayer
{
    private const int BlockFrames = 1024;

    private readonly int _rate;
    private IWaveProvider? _source;
    private AudioTrack? _track;
    private Thread? _thread;
    private volatile bool _running;
    private long _written;                       // frames handed to the track since it was last emptied
    private int _epoch;                          // bumped by DropQueued, so a block in flight is not counted
    private int _channels = 2;

    // What is heard lags what was written by what the track and everything after it still hold.
    private double _latencySeconds;
    private long _latencyReadAt;

    public TrackPlayer(int rate) => _rate = rate;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public PlaybackState PlaybackState => _running ? PlaybackState.Playing : PlaybackState.Stopped;
    public float Volume { get; set; } = 1f;
    public WaveFormat OutputWaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(_rate, _channels);

    public void Init(IWaveProvider waveProvider)
    {
        var format = waveProvider.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.IeeeFloat || format.SampleRate != _rate)
            throw new ArgumentException($"The phone's output takes float at {_rate} Hz; it was given {format}.");
        _source = waveProvider;
        _channels = format.Channels;
    }

    public void Play()
    {
        if (_running || _source is null) return;

        var channelMask = _channels == 1 ? ChannelOut.Mono : ChannelOut.Stereo;
        int minimum = AudioTrack.GetMinBufferSize(_rate, channelMask, Encoding.PcmFloat);
        int frameBytes = _channels * sizeof(float);
        int wanted = Math.Max(minimum * 2, (int)(_rate * 0.080) * frameBytes);         // at least 80 ms: room for a short pause in this thread
        wanted = (wanted + frameBytes - 1) / frameBytes * frameBytes;

        var attributes = new AudioAttributes.Builder()!
            .SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Music)!
            .Build()!;
        var audioFormat = new AudioFormat.Builder()!
            .SetEncoding(Encoding.PcmFloat)!
            .SetSampleRate(_rate)!
            .SetChannelMask(channelMask)!
            .Build()!;
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(attributes)
            .SetAudioFormat(audioFormat)
            .SetBufferSizeInBytes(wanted)
            .SetTransferMode(AudioTrackMode.Stream)
            .Build();
        if (_track.State != AudioTrackState.Initialized)
        {
            _track.Release();
            _track = null;
            throw new InvalidOperationException("Android would not open a sound output.");
        }

        _running = true;
        _track.Play();
        _thread = new Thread(Feed) { IsBackground = true, Name = "Benchmix sound" };
        _thread.Start();
    }

    private unsafe void Feed()
    {
        Exception? failure = null;
        try
        {
            Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.UrgentAudio);
            int bytes = BlockFrames * _channels * sizeof(float);
            var managed = new byte[bytes];
            using var direct = Java.Nio.ByteBuffer.AllocateDirect(bytes)!;
            direct.Order(Java.Nio.ByteOrder.NativeOrder()!);
            IntPtr address = direct.GetDirectBufferAddress();
            var track = _track!;
            var source = _source!;

            while (_running)
            {
                int epoch = Volatile.Read(ref _epoch);
                int got = source.Read(managed.AsSpan());
                if (got <= 0) { Array.Clear(managed); got = bytes; }
                Marshal.Copy(managed, 0, address, got);
                direct.Clear();
                int wrote = track.Write(direct, got, WriteMode.Blocking);
                if (wrote < 0)
                {
                    if (!_running) break;
                    throw new InvalidOperationException($"The sound output refused a block ({wrote}).");
                }
                if (Volatile.Read(ref _epoch) == epoch) Interlocked.Add(ref _written, wrote / (_channels * sizeof(float)));
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            _running = false;
        }
        if (failure is not null) PlaybackStopped?.Invoke(this, new StoppedEventArgs(failure));
    }

    /// <summary>Empties what the track holds. The stream keeps running; the next block written is the next heard.</summary>
    public void DropQueued()
    {
        var track = _track;
        if (track is null || !_running) return;
        try
        {
            Interlocked.Increment(ref _epoch);
            track.Pause();
            track.Flush();
            Interlocked.Exchange(ref _written, 0);
            _latencyReadAt = 0;
            _latencySeconds = 0;
            track.Play();
        }
        catch { /* a track that is being let go has nothing to drop */ }
    }

    /// <summary>
    /// How far what is heard runs behind what was written. Read from the track at most four times a
    /// second — it is drawn sixty — and held in between.
    /// </summary>
    public double LatencySeconds
    {
        get
        {
            var track = _track;
            if (track is null || !_running) return 0;
            long now = Environment.TickCount64;
            if (now - _latencyReadAt < 250) return _latencySeconds;
            _latencyReadAt = now;
            try
            {
                long written = Interlocked.Read(ref _written);
                long heard = (uint)track.PlaybackHeadPosition;
                using var stamp = new AudioTimestamp();
                if (track.GetTimestamp(stamp) && stamp.FramePosition > 0)
                {
                    // The frame presented at stamp.NanoTime, carried forward to now.
                    double since = (Java.Lang.JavaSystem.NanoTime() - stamp.NanoTime) / 1e9;
                    heard = stamp.FramePosition + (long)(since * _rate);
                }
                double seconds = (written - heard) / (double)_rate;
                _latencySeconds = Math.Clamp(seconds, 0, 1.0);
            }
            catch { /* keep the last reading */ }
            return _latencySeconds;
        }
    }

    public int Underruns
    {
        get
        {
            try { return _track?.UnderrunCount ?? 0; }
            catch { return 0; }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _track?.Pause(); } catch { }           // lets a blocked write return
        try { _track?.Flush(); } catch { }
        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join(1000);
        _thread = null;
        try { _track?.Stop(); } catch { }
    }

    public void Pause() => Stop();

    public void Dispose()
    {
        Stop();
        try { _track?.Release(); } catch { }
        _track = null;
    }
}
