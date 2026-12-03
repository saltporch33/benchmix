using Benchmix.Core.Model;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Audio;
using Benchmix.Engine.Stems;

namespace Benchmix.Core;

// The desktop-only part of ProjectSession (2026-12-02): splitting a track into stems. Moved here
// unchanged from ProjectSession.cs. Files named *.Windows.cs are compiled by the desktop only; the
// phone's build has no stem splitter.
public sealed partial class ProjectSession
{
    /// <summary>Where separated stems are written, so they behave like any other source file.</summary>
    public static string StemDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Benchmix", "stems");

    /// <summary>
    /// Splits a track into vocals and instrumental and adds both as new tracks, inheriting the
    /// original's tempo, key, position and speed so they line up with it immediately.
    ///
    /// The stems are written to disk as WAVs rather than held only in memory: that way a saved
    /// project can reopen them, and they can be dragged into anything else.
    /// </summary>
    public async Task<(TrackModel Vocals, TrackModel Instrumental)> SplitStemsAsync(
        TrackModel source, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var clip = ClipFor(source) ?? throw new InvalidOperationException("That track's audio is not loaded.");

        var result = await StemSeparator.SeparateAsync(clip, useGpu: true, progress, cancel)
                                             ;

        string stem = SanitiseFileName(Path.GetFileNameWithoutExtension(source.SourcePath));
        var vocalsPath = Path.Combine(StemDirectory, $"{stem} - vocals.wav");
        var instPath = Path.Combine(StemDirectory, $"{stem} - instrumental.wav");

        await Task.Run(() =>
        {
            result.Primary.SaveWav(vocalsPath);
            result.Secondary.SaveWav(instPath);
        }, cancel);
        SourceRelinker.Remember(Project, vocalsPath);
        SourceRelinker.Remember(Project, instPath);

        var vocals = AddSeparatedTrack(source, vocalsPath, $"{source.Name} — vocals", "#E93D82");
        var instrumental = AddSeparatedTrack(source, instPath, $"{source.Name} — instrumental", "#12A594");

        // The stems are already decoded; reuse them rather than reading the WAVs back.
        _clips[vocalsPath] = AudioClip.FromSamples(vocalsPath, result.Primary.Samples, clip.SampleRate);
        _clips[instPath] = AudioClip.FromSamples(instPath, result.Secondary.Samples, clip.SampleRate);
        _clips[vocalsPath].EnsurePeaks();
        _clips[instPath].EnsurePeaks();

        EnsureVoice(vocals);
        EnsureVoice(instrumental);

        // The original is muted rather than removed: the stems replace it in the mix, but keeping
        // it means one click undoes the whole idea if the separation is not good enough.
        source.Muted = true;
        ApplyAll();

        TrackLoaded?.Invoke(this, vocals);
        TrackLoaded?.Invoke(this, instrumental);
        LastStemResult = result;
        return (vocals, instrumental);
    }

    /// <summary>Details of the most recent separation, for the UI to report.</summary>
    public StemResult? LastStemResult { get; private set; }
}
