using NAudio.CoreAudioApi;

namespace Benchmix.Engine.Audio;

// The Windows half of PlaybackEngine (2026-12-02): which outputs there are. Moved here unchanged
// from PlaybackEngine.cs. Files named *.Windows.cs are compiled by the desktop only.
public sealed partial class PlaybackEngine
{
    private static partial IOutputDevices DefaultDevices() => new WasapiDevices();

    public static IReadOnlyList<OutputDeviceInfo> ListDevices()
    {
        var list = new List<OutputDeviceInfo>();
        try
        {
            var en = new MMDeviceEnumerator();
            string? defaultId = null;
            try { defaultId = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                list.Add(new OutputDeviceInfo(d.ID, d.FriendlyName, d.ID == defaultId));
        }
        catch { /* no audio hardware is a survivable state for an offline editor */ }
        return list;
    }
}
