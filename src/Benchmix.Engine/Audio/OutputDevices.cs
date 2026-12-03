using NAudio.Wave;

namespace Benchmix.Engine.Audio;

/// <summary>A sound output the engine can play through, and the rate Windows mixes it at.</summary>
public sealed record OutputEndpoint(string Id, string Name, int SampleRate);

/// <summary>
/// What the engine needs from Windows' sound outputs: which one Windows is playing through now, a
/// stream on it, and word when that changes. A seam, so that following a change — headphones
/// unplugged mid-song, Bluetooth connecting — can be tested without touching anyone's speakers.
/// </summary>
public interface IOutputDevices : IDisposable
{
    /// <summary>The output Windows plays through now, or null when there is none.</summary>
    OutputEndpoint? Current();

    /// <summary>A shared-mode stream on that output, not yet started.</summary>
    IWavePlayer Open(OutputEndpoint output);

    /// <summary>
    /// Windows' choice of output changed, or an output came or went. Raised on the thread that made
    /// this object when it has a synchronisation context (the UI's), and must not be acted on from
    /// Windows' own notification thread, which holds an audio-system lock while it calls.
    /// </summary>
    event EventHandler? Changed;
}

// The real outputs on Windows, WasapiDevices, are in OutputDevices.Windows.cs (2026-12-02), so the
// phone's build can leave them out and put its own output behind the same interface.
