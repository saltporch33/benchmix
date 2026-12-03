using System.Runtime.InteropServices;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using NAudio.Wave;

namespace Benchmix.Mobile.Tests;

/// <summary>A folder of its own for one test, with the songs the tests use, removed afterwards.</summary>
public sealed class Scratch : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "benchmix-mobile", Guid.NewGuid().ToString("N"));

    public Scratch() => Directory.CreateDirectory(Folder);

    public const int Rate = SelfCheck.RampRate;

    /// <summary>Three seconds whose left channel is its own position: where a frame lands is readable from its value.</summary>
    public string Ramp()
    {
        string path = Path.Combine(Folder, "ramp.wav");
        if (!File.Exists(path)) SelfCheck.WritePcm16(path, SelfCheck.Ramp(), Rate, 2);
        return path;
    }

    /// <summary>The frame a time falls on, as the engine rounds it.</summary>
    public static long Frame(double seconds) => (long)Math.Round(seconds * Rate);

    public async Task<PhoneEditor> EditorAsync(FakePhone? phone = null, string name = "song")
        => await PhoneEditor.CreateAsync(Path.Combine(Folder, name, name + ".benchmix"), Ramp(), "Ramp", Rate,
                                         phone is null ? null : _ => phone);

    public void Dispose()
    {
        try { Directory.Delete(Folder, true); } catch { }
    }
}

/// <summary>
/// A phone's sound output that plays nothing: the test pulls blocks from it as the device would,
/// says how far behind the listener is, and counts how often it was told to drop what it held.
/// </summary>
public sealed class FakePhone : IOutputDevices, IPhoneOutput
{
    private readonly int _rate;
    public FakePhone(int rate) => _rate = rate;

    public FakePlayer? Player { get; private set; }
    public double LatencySeconds { get; set; }
    public int Dropped { get; private set; }
    public int Underruns => 0;
    public void DropQueued() => Dropped++;

#pragma warning disable CS0067
    public event EventHandler? Changed;
#pragma warning restore CS0067
    public OutputEndpoint? Current() => new OutputEndpoint("fake", "Fake phone", _rate);
    public IWavePlayer Open(OutputEndpoint output) => Player = new FakePlayer(output.SampleRate);
    public void Dispose() { }

    /// <summary>The device asks for the next <paramref name="frames"/> frames, as its sound thread does.</summary>
    public float[] Pull(int frames) => Player!.Pull(frames);
}

public sealed class FakePlayer(int rate) : IWavePlayer
{
    private IWaveProvider? _feed;
    public void Init(IWaveProvider waveProvider) { _feed = waveProvider; OutputWaveFormat = waveProvider.WaveFormat; }
    public void Play() => PlaybackState = PlaybackState.Playing;
    public void Stop() => PlaybackState = PlaybackState.Stopped;
    public void Pause() => PlaybackState = PlaybackState.Paused;
    public void Dispose() => PlaybackState = PlaybackState.Stopped;
    public float Volume { get; set; } = 1;
    public PlaybackState PlaybackState { get; private set; }
    public WaveFormat OutputWaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
#pragma warning disable CS0067
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;
#pragma warning restore CS0067

    public float[] Pull(int frames)
    {
        var bytes = new byte[frames * 2 * sizeof(float)];
        _feed!.Read(bytes);
        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }
}
