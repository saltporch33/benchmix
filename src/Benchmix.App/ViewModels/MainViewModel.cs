using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Benchmix.Core;
using Benchmix.Core.Model;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Analysis;
using Benchmix.Engine.Audio;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace Benchmix.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _autosave;
    // One undo history per tab (2026-10-27): Ctrl+Z undoes the last thing done on the tab that is
    // open, never something on a tab that is not on screen. Keyed by the tab's id, so a tab taken
    // away and brought back keeps its history.
    private readonly Dictionary<Guid, UndoStack> _histories = new();

    private UndoStack HistoryOf(Guid tabId)
    {
        if (!_histories.TryGetValue(tabId, out var stack)) _histories[tabId] = stack = new UndoStack();
        return stack;
    }

    private UndoStack _undo => HistoryOf(Session.Project.CurrentTab.Id);
    private ProjectSession? _session;
    private string? _projectPath;
    private bool _dirty;

    // The renderer pulls blocks from the same MixGraph the audio device pulls from. Two threads
    // doing that at once would interleave their reads and corrupt both. Playback is therefore
    // locked out for the duration of a render.
    private bool _rendering;

    // Separation is GPU-bound and memory-hungry; two at once would fight for both.
    private bool _splitting;

    private readonly bool _useAudioDevice;
    private readonly bool _interactive;

    /// <param name="useAudioDevice">
    /// False for a scripted check that does not need to be heard: it runs on the offline engine
    /// and never opens the speakers. Play, pause, stop, seek and render go through the same
    /// transport and the same graph, but nothing pulls the graph in real time, so the playhead
    /// does not move on its own while playing. A check that needs it to move needs the device.
    /// </param>
    /// <param name="interactive">
    /// False for a scripted run: no dialog of any kind — no file pickers, no "discard changes?",
    /// no download prompt. Someone else is using the machine, and a dialog would land on their
    /// screen and wait for a click nobody is going to make.
    /// </param>
    public MainViewModel(bool useAudioDevice = true, bool interactive = true)
    {
        _useAudioDevice = useAudioDevice;
        _interactive = interactive;
        Tracks = new ObservableCollection<TrackViewModel>();

        // 30 Hz is enough for a playhead to look smooth and costs nothing.
        _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _tick.Tick += OnTick;
        // Autosave (the owner, 2026-10-29): two seconds after the last
        // edit, a project that has a file is written to it, silently. Off in a scripted run, where
        // the probes save when they mean to; --buttontest turns it on for its own check.
        _autosave = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _autosave.Tick += (_, _) => Autosave();
        AutosaveEnabled = interactive;
    }

    public ObservableCollection<TrackViewModel> Tracks { get; }

    public ProjectSession Session
    {
        get
        {
            if (_session is null)
            {
                _session = _useAudioDevice ? ProjectSession.CreateEmpty() : ProjectSession.CreateOffline();
                RebuildTabs();          // the tab row shows the one tab from the start, not from the first undo (2026-10-27)
            }
            return _session;
        }
    }

    [ObservableProperty] private TrackViewModel? _selectedTrack;
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _totalSeconds;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _pixelsPerSecond = 28;
    [ObservableProperty] private double _scrollSeconds;
    [ObservableProperty] private double _projectBpm;
    [ObservableProperty] private double _masterGain = 1.0;
    [ObservableProperty] private float _masterLevelLeft;
    [ObservableProperty] private float _masterLevelRight;
    [ObservableProperty] private bool _masterClipped;
    [ObservableProperty] private string _status = "Ready.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _busyProgress;
    [ObservableProperty] private double? _loopStart;
    [ObservableProperty] private double? _loopEnd;

    /// <summary>The first of two Shift+clicks on the ruler (2026-10-29): where the listening loop will start, until the second sets its end.</summary>
    [ObservableProperty] private double? _loopPendingStart;
    [ObservableProperty] private string _windowTitle = "Benchmix";

    /// <summary>The status bar's right-hand end: what Ctrl+Z would take back (the owner, 2026-10-28: "so I know what i'm about to take back"), or nothing.</summary>
    [ObservableProperty] private string _undoHint = "";

    /// <summary>
    /// Width of the lane area in pixels, pushed in by the window on layout. Zoom-to-fit and the
    /// horizontal scrollbar both need the real number: assuming 1000 makes Fit leave the tail of a
    /// mix off-screen on a small window, and makes the scrollbar claim most of the mix is hidden
    /// when all of it is visible.
    /// </summary>
    [ObservableProperty] private double _laneWidthPx = 1000;

    public double TimelineWidth => Math.Max(600, (TotalSeconds + 30) * PixelsPerSecond);

    /// <summary>Seconds currently visible in the lane.</summary>
    public double ViewportSeconds => LaneWidthPx / Math.Max(0.01, PixelsPerSecond);

    /// <summary>Furthest the view can scroll before it runs past the end of the mix.</summary>
    public double MaxScrollSeconds => Math.Max(0, TotalSeconds + 5 - ViewportSeconds);

    /// <summary>Starts audio. Called once the window is up, so a device failure can be shown, not thrown.</summary>
    public void Initialise()
    {
        try
        {
            _ = Session;                          // opens the device
            Session.TrackLoaded += (_, model) => OnUi(() =>
            {
                var vm = Tracks.FirstOrDefault(t => t.Id == model.Id);
                vm?.NotifyAudioLoaded();
                RecomputeLength();
            });
            Session.TrackFailed += (_, e) => OnUi(() =>
            {
                var vm = Tracks.FirstOrDefault(t => t.Id == e.Track.Id);
                if (vm is not null) { vm.LoadError = e.Message; vm.IsLoaded = false; }
                Status = e.Message;
            });
            Session.Engine.PlaybackStoppedUnexpectedly += (_, _) => OnUi(() =>
            {
                IsPlaying = false;
                // Since 2026-10-12 the engine follows Windows' output, so this is only when none is
                // left, or the one Windows names would not open (another program holding it, say).
                Status = "Playback stopped: there is no sound output, or it would not open. Connecting one brings sound back, "
                       + "or press Play to try again. Your project is fine, and you can still edit and render.";
            });
            Session.Engine.OutputChanged += (_, _) => OnUi(() =>
                Status = $"Sound now plays through {Session.Engine.DeviceName}.");

            ProjectBpm = Session.Project.ProjectBpm;
            Status = Session.Engine.IsOffline
                ? "No audio output available. You can still load, edit and render files — you just will not hear them."
                : $"Audio ready on {Session.Engine.DeviceName} at {Session.SampleRate / 1000.0:0.#} kHz.";
            _tick.Start();
        }
        catch (Exception ex)
        {
            Status = $"No audio output available ({ex.Message}). You can still load and render files.";
        }
    }

    /// <summary>Instant attack, ~8 dB/second decay at the 30 Hz tick.</summary>
    private static float Ballistic(float current, float peak)
        => peak >= current ? peak : Math.Max(peak, current * 0.90f);

    private static void OnUi(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) a();
        else d.BeginInvoke(a);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_session is null) return;

        PositionSeconds = Session.Engine.PositionSeconds;
        IsPlaying = Session.Engine.State == TransportState.Playing && !Session.Engine.DeviceLost;

        // Dispose any voice the render thread has finished with since a track was removed.
        Session.Graph.CollectRetired();

        // Meter ballistics: jump to a new peak instantly, fall away slowly. Showing the raw
        // per-block peak would flicker far too fast to read anything from.
        var m = Session.Graph.Meters;
        MasterLevelLeft = Ballistic(MasterLevelLeft, m.MasterPeakLeft);
        MasterLevelRight = Ballistic(MasterLevelRight, m.MasterPeakRight);
        MasterClipped = m.MasterClipped;

        // Read the peak off each track's own voice. Indexing TrackPeak by row number is wrong the
        // moment any track failed to load, because a failed track has no voice and every meter
        // after it shows a different track's audio.
        foreach (var t in Tracks)
        {
            float peak = Session.VoiceFor(t.Model)?.Peak ?? 0f;
            t.MeterLevel = Ballistic(t.MeterLevel, peak);
        }
    }

    // ---------------- transport ----------------

    [RelayCommand]
    private void PlayPause()
    {
        if (_session is null) return;
        if (_rendering) { Status = "Still rendering — playback resumes when it finishes."; return; }
        Session.Engine.TogglePlay();
        IsPlaying = Session.Engine.State == TransportState.Playing;
    }

    [RelayCommand]
    private void Stop()
    {
        if (_session is null) return;
        if (_rendering) { Status = "Still rendering — the transport resumes when it finishes."; return; }
        Session.Engine.Stop();
        Session.Engine.Seek(0);
        PositionSeconds = 0;
        IsPlaying = false;
    }

    // ---------------- moving a track up or down ----------------

    /// <summary>
    /// Moves a track to another place in the list (the owner, 2026-10-11): the row on screen and the
    /// project together, as one undo step. The engine is not touched — nothing is heard to change.
    /// </summary>
    public bool MoveTrack(TrackViewModel track, int toIndex)
    {
        if (_session is null) return false;
        int from = Tracks.IndexOf(track);
        if (from < 0) return false;                                // a row left over from before an undo
        if (DragInProgress) { Status = "Let go of the section first."; return false; }
        if (IsBusy) { Status = "Wait for that to finish, then move the track."; return false; }
        int to = Math.Clamp(toIndex, 0, Tracks.Count - 1);
        if (to == from) { Status = $"{track.Name} left where it was."; return false; }

        PushUndo($"move {track.Name}");
        var result = Session.MoveTrack(track.Model, to);
        if (!result.Changed) { Status = result.Message; return false; }
        Tracks.Move(from, to);
        MarkDirty();
        Status = result.Message;
        return true;
    }

    /// <summary>
    /// The strip menu's Duplicate track (the owner, 2026-10-27): see <see cref="ProjectSession.DuplicateTrack"/>.
    /// The copy appears right below the original, selected, as one undo step.
    /// </summary>
    public void DuplicateTrack(TrackViewModel track)
    {
        if (_session is null || !Tracks.Contains(track)) return;
        if (HeldUnderTheMouse()) return;
        if (IsBusy) { Status = "Wait for that to finish, then duplicate the track."; return; }
        PushUndo($"duplicate {track.Name}");
        var (copy, result) = Session.DuplicateTrack(track.Model);
        if (copy is null) { Status = result.Message; return; }
        var vm = NewTrackViewModel(copy);
        if (Session.HasAllAudio(copy)) vm.NotifyAudioLoaded();
        else vm.LoadError = $"Missing: {MissingFileOf(copy)}";
        Tracks.Insert(Tracks.IndexOf(track) + 1, vm);
        SelectedTrack = vm;
        SelectClip(null);
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
    }

    /// <summary>
    /// The S button: see <see cref="ProjectSession.Solo"/>. One undo step, however many tracks'
    /// solo it changes.
    /// </summary>
    public void Solo(TrackViewModel track, bool alongside)
    {
        if (_session is null || !Tracks.Contains(track)) return;
        PushUndo($"{track.Name}: solo");
        var result = Session.Solo(track.Model, alongside);
        Session.ApplyAll();
        foreach (var t in Tracks) t.RefreshFromModel();
        MarkDirty();
        Status = result.Message;
    }

    // ---------------- renaming a track ----------------

    /// <summary>
    /// Opens a track's name for typing (the owner, 2026-10-11): a double-click on the name, or the
    /// strip's right-click menu. One at a time — opening another keeps what was typed in the first.
    /// </summary>
    public bool BeginRename(TrackViewModel track)
    {
        if (_session is null || !Tracks.Contains(track)) return false;
        if (track.IsRenaming) return true;
        if (DragInProgress) { Status = "Let go of the section first."; return false; }
        if (IsBusy) { Status = "Wait for that to finish, then rename the track."; return false; }

        CommitOpenRenames();
        track.RenameDraft = track.Name;
        track.IsRenaming = true;
        Status = $"Type a new name for {track.Name}, then press Enter. Esc keeps the old one.";
        return true;
    }

    /// <summary>
    /// Keeps what was typed as the track's name: Enter, or clicking anywhere else. Found by id in
    /// the current project, so a box left over from before an undo writes nothing. A blank name, or
    /// the same one, changes nothing and costs no press of Ctrl+Z.
    /// </summary>
    public bool CommitRename(Guid trackId, string? typed)
    {
        var track = Tracks.FirstOrDefault(t => t.Id == trackId);
        if (track is null || !track.IsRenaming) return false;
        track.IsRenaming = false;

        string? name = ProjectSession.CleanTrackName(typed);
        if (name is null || name == track.Model.Name)
        {
            Status = name is null ? $"A track needs a name — kept \"{track.Name}\"." : $"Kept the name \"{track.Name}\".";
            return false;
        }

        PushUndo($"rename {track.Name}");
        var result = Session.RenameTrack(track.Model, typed);
        track.RefreshFromModel();
        MarkDirty();
        Status = result.Message;
        return result.Changed;
    }

    /// <summary>Esc: the name stays as it was.</summary>
    public void CancelRename(Guid trackId)
    {
        var track = Tracks.FirstOrDefault(t => t.Id == trackId);
        if (track is null || !track.IsRenaming) return;
        track.IsRenaming = false;
        Status = $"Name left as \"{track.Name}\".";
    }

    /// <summary>Keeps whatever is being typed in any track's name, as clicking elsewhere does.</summary>
    public void CommitOpenRenames()
    {
        foreach (var t in Tracks.Where(t => t.IsRenaming).ToList()) CommitRename(t.Id, t.RenameDraft);
    }

    /// <summary>
    /// What a click of the scroll wheel does (the owner, 2026-10-28): pause exactly where the playhead
    /// is — "the playhead should stop where the playhead currently is at the time of my clicking
    /// mouse wheel", so he can stop on the very moment he is listening for. Nothing moves, and
    /// Space plays on from there. From 2026-10-11 to 2026-10-28 a click stopped and went back to
    /// where play last started; that is the double-click now, <see cref="StopAndReturn"/>.
    /// </summary>
    /// <remarks>
    /// No status message, nor for a double-click, Stop, play-from or a playhead move (the owner,
    /// 2026-10-28: "remove these minor notifications. dont need a reminder that i hit play or
    /// pause."). The status bar is for edits, saves, renders, errors and the sound output — what
    /// he reads before Ctrl+Z. Leave these quiet.
    /// </remarks>
    public void WheelClick()
    {
        if (_session is null) return;
        if (_rendering) { Status = "Still rendering — the transport resumes when it finishes."; return; }
        if (Session.Engine.State == TransportState.Playing) Session.Engine.Pause();
        PositionSeconds = Session.Engine.PositionSeconds;
        IsPlaying = false;
    }

    /// <summary>
    /// A double-click of the scroll wheel: stop, and go back to where play last started — a
    /// double-click, a seek, or Space after a pause — so Space plays the same stretch again. Its
    /// first click has already paused in place, which moves nothing, so the second lands exactly
    /// there. The single click did this from 2026-10-11 to 2026-10-28 (and the double-click went to
    /// 0:00, which the Stop button still does).
    /// </summary>
    public void StopAndReturn()
    {
        if (_session is null) return;
        if (_rendering) { Status = "Still rendering — the transport resumes when it finishes."; return; }
        Session.Engine.Stop();
        PositionSeconds = Session.Engine.PositionSeconds;
        IsPlaying = false;
    }

    public void SeekTo(double seconds)
    {
        if (_session is null || _rendering) return;
        Session.Engine.SeekSeconds(Math.Max(0, seconds));
        PositionSeconds = Math.Max(0, seconds);
    }

    /// <summary>
    /// Moves the playhead and plays from there. Already playing means carry on from the new spot
    /// rather than stop — double-clicking around the timeline is how you audition, and pausing on
    /// every other double-click would make that useless.
    /// </summary>
    public void PlayFrom(double seconds)
    {
        if (_session is null) return;
        if (_rendering) { Status = "Still rendering — playback resumes when it finishes."; return; }

        SeekTo(seconds);
        if (Session.Engine.State != TransportState.Playing) Session.Engine.TogglePlay();
        IsPlaying = Session.Engine.State == TransportState.Playing;
        if (!IsPlaying) Status = "Nothing to play yet.";          // playing says nothing (2026-10-28, see WheelClick)
    }

    /// <summary>
    /// Shift+click on the ruler, the first of two (the owner, 2026-10-28: "click to set start and end
    /// points of loop"): where the listening loop will start. The next Shift+click sets the end.
    /// Nothing loops until then; Clear loop forgets it.
    /// </summary>
    public void SetLoopStartPending(double seconds)
    {
        LoopPendingStart = Math.Max(0, seconds);
        Status = $"Loop start at {LoopPendingStart:0.00}s. Shift+click the ruler where it should end (Clear loop forgets it).";
    }

    [RelayCommand]
    private void ClearLoop()
    {
        LoopStart = null;
        LoopEnd = null;
        LoopPendingStart = null;
        if (_session is null) return;
        Session.Project.LoopStartSeconds = null;
        Session.Project.LoopEndSeconds = null;
        Session.Engine.LoopRegion = null;
        Status = "Loop cleared.";
    }

    public void SetLoop(double a, double b)
    {
        double s = Math.Max(0, Math.Min(a, b)), e = Math.Max(a, b);
        if (e - s < 0.05) { ClearLoop(); return; }

        LoopStart = s;
        LoopEnd = e;
        LoopPendingStart = null;
        if (_session is null) return;
        Session.Project.LoopStartSeconds = s;
        Session.Project.LoopEndSeconds = e;
        Session.Engine.LoopRegion = (Session.SecondsToFrames(s), Session.SecondsToFrames(e));
        Status = $"Looping {s:0.0}s to {e:0.0}s.";
    }

    [RelayCommand]
    private void ZoomIn() => PixelsPerSecond = Math.Min(400, PixelsPerSecond * 1.35);

    [RelayCommand]
    private void ZoomOut() => PixelsPerSecond = Math.Max(2, PixelsPerSecond / 1.35);

    [RelayCommand]
    private void ZoomFit()
    {
        if (TotalSeconds <= 0) return;
        // Measure the lane rather than assuming one; "Fit" that leaves the last minute off the
        // right edge is worse than no Fit at all.
        double lane = LaneWidthPx > 50 ? LaneWidthPx : 1000;
        PixelsPerSecond = Math.Clamp(lane / (TotalSeconds * 1.02), 2, 400);
        ScrollSeconds = 0;
    }

    // ---------------- tracks ----------------

    [RelayCommand]
    private async Task AddTracksAsync()
    {
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }
        var dlg = new OpenFileDialog
        {
            Title = "Add audio",
            Multiselect = true,
            Filter = "Audio files|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.wma;*.ogg;*.opus;*.aiff;*.aif|All files|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        await AddFilesAsync(dlg.FileNames);
    }

    public async Task AddFilesAsync(IEnumerable<string> paths, double atSeconds = 0)
    {
        var list = paths.ToList();
        if (list.Count == 0) return;

        IsBusy = true;
        try
        {
            int i = 0;
            foreach (var path in list)
            {
                Status = $"Loading {Path.GetFileName(path)}...";
                BusyProgress = i / (double)list.Count;

                PushUndo($"add {Path.GetFileName(path)}");
                var model = await Session.AddTrackAsync(path, atSeconds);

                var vm = NewTrackViewModel(model);
                // The session raises TrackLoaded/TrackFailed while AddTrackAsync is still running —
                // before this row exists — so those handlers cannot find it and their state is lost.
                // Settle the row here instead, from what the session actually ended up holding.
                if (Session.HasAllAudio(model)) vm.NotifyAudioLoaded();
                else vm.LoadError = $"Could not load {Path.GetFileName(path)}.";

                Tracks.Add(vm);
                SelectedTrack ??= vm;

                if (ProjectBpm <= 0 && model.Bpm > 0) ProjectBpm = model.Bpm;
                i++;
            }

            RecomputeLength();

            double gb = Session.EstimatedMemoryBytes / (1024.0 * 1024 * 1024);
            string added = list.Count == 1 ? $"Added {Path.GetFileName(list[0])}." : $"Added {list.Count} tracks.";
            Status = gb >= 2.0
                ? $"{added} Heads up: {gb:0.1} GB of audio is loaded — Benchmix keeps whole songs in memory so scrubbing stays instant."
                : added;

            MarkDirty();
        }
        catch (Exception ex)
        {
            Status = $"Could not add that file: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            BusyProgress = 0;
        }
    }

    [RelayCommand]
    private void RemoveTrack(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null || _session is null) return;
        if (HeldUnderTheMouse()) return;

        if (_ramp?.TrackId == track.Id) ClearRampDraft();
        PushUndo($"remove {track.Name}");
        Session.RemoveTrack(track.Model);
        Tracks.Remove(track);
        if (SelectedTrack == track)
        {
            if (SelectedTracks.FirstOrDefault() is { } still) MakeTrackPrimary(still);     // the rest of a multi-selection stays
            else SelectedTrack = Tracks.FirstOrDefault();
        }
        RecomputeLength();
        MarkDirty();
        Status = $"Removed {track.Name}.";
    }

    /// <summary>Stretches a track to the project tempo and says by how much.</summary>
    [RelayCommand]
    private void MatchTempo(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null || _session is null) return;

        double target = ProjectBpm > 0 ? ProjectBpm : track.OriginalBpm;
        if (target <= 0 || track.OriginalBpm <= 0)
        {
            Status = "That track has no tempo to match — set one by hand.";
            return;
        }

        double speed = 1, from = 0;
        AsOneUndoStep($"match {track.Name} to {target:F1} BPM", () =>
        {
            (speed, from) = Session.MatchTempo(track.Model, target);
            track.Speed = speed;
        });
        RecomputeLength();
        MarkDirty();

        string folded = Math.Abs(from - track.OriginalBpm) > 0.01 ? $" (read as {from:F1}, half/double-time)" : "";
        // TEMPO is the tempo before the first ramp; the ramps keep where they go.
        int n = track.Model.Ramps.Count;
        string ramps = n == 0 ? ""
            : $" Its tempo ramp{(n > 1 ? "s" : "")} still go{(n > 1 ? "" : "es")} to {track.Model.Bpm * track.Model.Ramps[^1].ToSpeed:0.0} BPM.";
        // Warp markers are on the audio, counted in its tempo, so they ride along with their beats.
        int w = track.Model.Warps.Count;
        string warps = w == 0 ? ""
            : w == 1 ? " Its warp marker moved with its beat." : $" Its {w} warp markers moved with their beats.";
        Status = $"{track.Name}: {(speed - 1) * 100:+0.0;-0.0}% to hit {target:F1} BPM{folded}.{ramps}{warps}";
    }

    /// <summary>
    /// What a right-click on Match BPM offers (the owner, 2026-10-28: "matches all selected songs to
    /// the average bpm between them all"): the selected tracks that have a tempo — every track
    /// with one, when fewer than two are selected — and the average they would be matched to,
    /// each read in the octave of the track commands act on first (half/double-time folded, as
    /// Match BPM does). The average is null when there are not two tracks with a tempo.
    /// </summary>
    public (IReadOnlyList<TrackViewModel> Tracks, double? AverageBpm, bool FromSelection) AverageTempoTarget()
    {
        var selected = SelectedTracks;
        bool fromSelection = selected.Count >= 2;
        var picked = (fromSelection ? selected : Tracks.ToList()).Where(t => t.OriginalBpm > 0).ToList();
        if (picked.Count < 2) return (picked, null, fromSelection);
        var reference = SelectedTrack is { } s && picked.Contains(s) ? s : picked[0];
        return (picked, Analyzer.AverageBpm(picked.Select(t => t.OriginalBpm).ToList(), reference.OriginalBpm), fromSelection);
    }

    /// <summary>
    /// Match BPM's right-click (the owner, 2026-10-28): stretches every track in
    /// <see cref="AverageTempoTarget"/> to their average tempo and makes that PROJECT BPM, so a
    /// track matched later lands with them. One undo step for the lot.
    /// </summary>
    public void MatchTempoToAverage()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        var (picked, average, fromSelection) = AverageTempoTarget();
        if (average is not { } target)
        {
            Status = picked.Count == 1 ? "Only one track has a tempo — add another to average with."
                                       : "No track has a tempo to average.";
            return;
        }

        var parts = new List<string>();
        int ramps = 0, warps = 0;
        AsOneUndoStep($"match {picked.Count} tracks to their average tempo", () =>
        {
            foreach (var t in picked)
            {
                var (speed, from) = Session.MatchTempo(t.Model, target);
                t.Speed = speed;
                parts.Add($"{t.Name} {(speed - 1) * 100:+0.0;-0.0}%{(Math.Abs(from - t.OriginalBpm) > 0.01 ? " (read as half/double-time)" : "")}");
                ramps += t.Model.Ramps.Count;
                warps += t.Model.Warps.Count;
            }
            ProjectBpm = target;
        });
        RecomputeLength();
        MarkDirty();
        string kept = (ramps > 0, warps > 0) switch
        {
            (true, true) => " Tempo ramps keep where they go; warp markers moved with their beats.",
            (true, false) => " Tempo ramps keep where they go.",
            (false, true) => " Warp markers moved with their beats.",
            _ => "",
        };
        Status = $"Matched {(fromSelection ? "the selected" : "all")} {picked.Count} tracks to their average, {target:F1} BPM: "
               + $"{string.Join(", ", parts)}. PROJECT BPM is now {target:F1}.{kept}";
    }

    /// <summary>
    /// Sync (the owner, 2026-10-28: "after bpm matching, also an automated snap button that realigns
    /// to match peaks like kicks and snares… typically called 'sync'"): slides a track along the
    /// timeline so its beats land on another's, read near the playhead (<see cref="BeatSync"/>).
    /// Which track moves, and to what, follows Match key: on its own, the pressed track moves to
    /// the track at the top (for the top track, the one below it); with several tracks selected,
    /// the pressed track stays and the other selected tracks move to it. One undo step, and none
    /// when nothing moved.
    /// </summary>
    [RelayCommand]
    private void SyncBeats(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null || _session is null || HeldUnderTheMouse()) return;

        var selected = SelectedTracks;
        TrackViewModel reference;
        List<TrackViewModel> movers;
        if (selected.Count >= 2 && selected.Contains(track))
        {
            reference = track;
            movers = selected.Where(t => !ReferenceEquals(t, track)).ToList();
        }
        else
        {
            if (Tracks.FirstOrDefault(t => t != track) is not { } other) { Status = "Add a second track to sync with."; return; }
            reference = other;
            movers = new List<TrackViewModel> { track };
        }

        var plans = movers.Select(m => (Track: m, Plan: BeatSync.Plan(m.Model, reference.Model, PositionSeconds, Session))).ToList();
        var moving = plans.Where(p => p.Plan.Frames != 0).ToList();
        if (moving.Count > 0)
        {
            AsOneUndoStep(moving.Count == 1 ? $"sync {moving[0].Track.Name} to {reference.Name}" : $"sync {moving.Count} tracks to {reference.Name}", () =>
            {
                foreach (var (t, plan) in moving)
                {
                    BeatSync.Slide(t.Model, plan.Frames, Session);
                    t.RefreshFromModel();
                    t.RebuildClips();
                }
            });
            RecomputeLength();
            MarkDirty();
        }
        Status = string.Join(" ", plans.Select(p => p.Plan.Message));
    }

    /// <summary>Suggests and applies a pitch shift so a track sits with the project's key reference.</summary>
    [RelayCommand]
    private void MatchKey(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null || _session is null) return;

        // Several tracks selected (the owner, 2026-10-28): the one whose button was pressed stays as
        // it is, and the other selected tracks are shifted to sit with its key.
        var selected = SelectedTracks;
        if (selected.Count >= 2 && selected.Contains(track))
        {
            MatchKeysTo(track, selected.Where(t => !ReferenceEquals(t, track)).ToList());
            return;
        }

        var reference = Tracks.FirstOrDefault(t => t != track);
        if (reference is null) { Status = "Add a second track to match against."; return; }

        var semis = Session.SuggestSemitones(track.Model, reference.Model);
        if (semis is null)
        {
            Status = $"Can't suggest a shift — {(track.Model.Key is null ? track.Name : reference.Name)} has no key.";
            return;
        }

        AsOneUndoStep($"match {track.Name} key", () =>
        {
            track.LinkPitchToTempo = false;
            track.Semitones = semis.Value;
        });
        MarkDirty();

        string caveat = track.KeyIsEstimate || reference.KeyIsEstimate
            ? "  Both keys aren't confirmed, so trust your ears over this number."
            : "";
        Status = $"{track.Name}: {Keys.Describe(track.Model.Key, reference.Model.Key)} — shifted {semis.Value:+0;-0;0}.{caveat}";
    }

    /// <summary>
    /// Match key with several tracks selected: every track in <paramref name="others"/> is shifted
    /// to sit with <paramref name="reference"/>'s key, as one undo step. A track without a key is
    /// left alone and named.
    /// </summary>
    private void MatchKeysTo(TrackViewModel reference, IReadOnlyList<TrackViewModel> others)
    {
        if (reference.Model.Key is null) { Status = $"{reference.Name} has no key for the others to sit with."; return; }
        var shifts = new List<(TrackViewModel Track, int Semitones)>();
        var noKey = new List<string>();
        foreach (var other in others)
        {
            var semis = Session.SuggestSemitones(other.Model, reference.Model);
            if (semis is null) noKey.Add(other.Name);
            else shifts.Add((other, semis.Value));
        }
        if (shifts.Count == 0) { Status = $"No key on {string.Join(", ", noKey)} — nothing to shift."; return; }

        AsOneUndoStep($"match {shifts.Count} track{(shifts.Count == 1 ? "" : "s")} to {reference.Name}'s key", () =>
        {
            foreach (var (t, semis) in shifts)
            {
                t.LinkPitchToTempo = false;
                t.Semitones = semis;
            }
        });
        MarkDirty();

        string list = string.Join("; ", shifts.Select(x => x.Semitones == 0
            ? $"{x.Track.Name} 0 ({Keys.Describe(x.Track.Model.Key, reference.Model.Key)})"
            : $"{x.Track.Name} {x.Semitones:+0;-0}"));
        string skipped = noKey.Count == 0 ? "" : $" No key on {string.Join(", ", noKey)}, left alone.";
        string caveat = reference.KeyIsEstimate || shifts.Any(x => x.Track.KeyIsEstimate)
            ? "  A key in this is an estimate, so trust your ears over these numbers."
            : "";
        Status = $"Shifted to sit with {reference.Name}'s key ({reference.Model.Key}): {list}.{skipped}{caveat}";
    }

    /// <summary>
    /// Splits a track into vocals and instrumental, adding both as new tracks and muting the
    /// original. Runs on the GPU, takes roughly twenty seconds per song, and downloads a 64 MB
    /// model the first time only.
    /// </summary>
    [RelayCommand]
    private async Task SplitStemsAsync(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null || _session is null) return;
        if (track.Model.Clips.Count == 0 || Session.ClipFor(track.Model) is null)
        {
            Status = "There is no song on this track to split.";
            return;
        }
        if (!track.IsLoaded) { Status = "That track's audio has not finished loading."; return; }
        if (_splitting) { Status = "Already separating a track — one at a time."; return; }

        bool firstRun = !Benchmix.Engine.Stems.StemSeparator.IsModelInstalled;
        if (firstRun)
        {
            if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }
            var ok = MessageBox.Show(
                """
                Splitting a song into vocals and instrumental needs a 64 MB model, downloaded once.

                It runs on your GPU, on this machine. Nothing is uploaded anywhere.

                Download it now?
                """,
                "Benchmix", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (ok != MessageBoxResult.OK) { Status = "Stem separation cancelled."; return; }
        }

        _splitting = true;
        IsBusy = true;
        PushUndo($"split {track.Name}");
        Status = firstRun ? "Downloading the separation model..." : $"Separating {track.Name}...";

        try
        {
            var progress = new Progress<double>(p => BusyProgress = p);
            var (vocals, instrumental) = await Session.SplitStemsAsync(track.Model, progress);

            foreach (var m in new[] { vocals, instrumental })
            {
                var vm = NewTrackViewModel(m);
                vm.NotifyAudioLoaded();
                Tracks.Add(vm);
            }
            track.RefreshFromModel();          // it was muted by the split

            var r = Session.LastStemResult;
            Status = r is null
                ? $"Split {track.Name} into vocals and instrumental."
                : $"Split {track.Name} in {r.Seconds:0.0}s on {r.ExecutionProvider}. "
                  + $"The vocal stem is band-limited to {r.BandLimitHz / 1000:0.0} kHz — that is the model, not a bug.";

            RecomputeLength();
            MarkDirty();
        }
        catch (Exception ex)
        {
            Status = $"Separation failed: {ex.Message}";
        }
        finally
        {
            _splitting = false;
            IsBusy = false;
            BusyProgress = 0;
        }
    }

    [RelayCommand]
    private void ResetTrack(TrackViewModel? track)
    {
        track ??= SelectedTrack;
        if (track is null) return;

        if (_ramp?.TrackId == track.Id) ClearRampDraft();
        bool hadRamps = track.Model.Ramps.Count > 0, hadWarps = track.Model.Warps.Count > 0;
        AsOneUndoStep($"reset {track.Name}", () =>
        {
            track.Model.Ramps.Clear();
            track.Model.Warps.Clear();                // in the same step: one Ctrl+Z puts the lot back
            track.Speed = 1;
            track.Semitones = 0;
            track.EqLow = track.EqMid = track.EqHigh = 1;
            track.Gain = 1;
        });
        if (hadRamps || hadWarps) Redraw(track);    // TEMPO may already have been 1, and then nothing pushed the ramps or markers away
        MarkDirty();
        string removed = (hadRamps, hadWarps) switch
        {
            (true, true) => ", with its tempo ramps and warp markers removed",
            (true, false) => ", with its tempo ramps removed",
            (false, true) => ", with its warp markers removed",
            _ => "",
        };
        Status = $"{track.Name} back to its original tempo, pitch and EQ{removed}.";
    }

    // ---------------- project ----------------

    [RelayCommand]
    private async Task NewAsync()
    {
        CommitOpenRenames();
        if (!ConfirmDiscard()) return;
        if (_session is null) return;
        EndRampEntry();
        EndWarpPress();

        // Go through OpenAsync so the graph, the voices, the decoded clips and the loop region are
        // all released. Clearing the collections in place leaves the audio in memory and the old
        // loop still wrapping playback in a project that no longer has one.
        await Session.OpenAsync(new BenchmixProject { SampleRate = Session.SampleRate });
        Tracks.Clear();
        // The selection goes with the tracks. Left behind, it pointed at a track no longer on
        // screen: Ctrl+V and Ctrl+I reported success on it while nothing appeared, and songs added
        // afterwards never became selected because something already was.
        SelectClip(null);
        SelectedTrack = null;
        LoopStart = null;
        LoopEnd = null;
        MasterGain = 1.0;
        ProjectBpm = 0;                 // before _dirty is cleared: setting it marks the project changed
        _projectPath = null;
        _autosave.Stop();
        _histories.Clear();
        _tabPositions.Clear();
        RebuildTabs();
        _dirty = false;
        RecomputeLength();
        UpdateTitle();
        Status = "New project.";
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        CommitOpenRenames();
        if (!ConfirmDiscard()) return;
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }

        var dlg = new OpenFileDialog { Title = "Open project", Filter = ProjectStore.FileFilter };
        if (dlg.ShowDialog() != true) return;
        await OpenProjectFileAsync(dlg.FileName);
    }

    /// <summary>
    /// Opens a saved project — from the Open box, or a .benchmix file double-clicked in Explorer
    /// (the owner, 2026-10-12), which Windows hands to Benchmix as it starts. True when it opened.
    /// </summary>
    public async Task<bool> OpenProjectFileAsync(string path)
    {
        EndRampEntry();
        EndWarpPress();
        IsBusy = true;
        try
        {
            var result = ProjectStore.Load(path);
            // A project that moved with its songs (the owner, 2026-10-28): a song that is not where the
            // project says is looked for next to the project, under its folder, and by fingerprint,
            // before anything loads. What is found is written back on the next save.
            var relinks = SourceRelinker.Resolve(result.Project, path);
            await Session.OpenAsync(result.Project);

            Tracks.Clear();
            int missing = 0;
            foreach (var m in result.Project.Tracks)
            {
                var vm = NewTrackViewModel(m);
                if (Session.HasAllAudio(m)) vm.NotifyAudioLoaded();
                else
                {
                    // The file moved or was deleted. Say so on the track rather than presenting an
                    // empty lane as if the project opened cleanly.
                    vm.LoadError = $"Missing: {MissingFileOf(m)}";
                    missing++;
                }
                Tracks.Add(vm);
            }

            _projectPath = path;
            ProjectBpm = result.Project.ProjectBpm;
            MasterGain = result.Project.MasterGain;
            LoopStart = result.Project.LoopStartSeconds;
            LoopEnd = result.Project.LoopEndSeconds;
            SelectedTrack = Tracks.FirstOrDefault();

            _histories.Clear();
            _tabPositions.Clear();
            RebuildTabs();
            if (relinks.Count > 0) MarkDirty(); else _dirty = false;      // the found places are worth a save; autosave makes it
            RecomputeLength();
            UpdateTitle();
            string found = relinks.Count == 0 ? ""
                : $" Found {relinks.Count} song{(relinks.Count == 1 ? "" : "s")} that had moved — "
                  + string.Join(", ", relinks.GroupBy(r => r.How).Select(g => $"{g.Count()} {g.Key}"))
                  + $". {(AutosaveEnabled ? "Autosave keeps" : "Save keeps")} the new place{(relinks.Count == 1 ? "" : "s")}.";
            Status = (missing > 0
                ? $"Opened {Path.GetFileName(path)}, but {missing} track{(missing == 1 ? "'s audio is" : "s' audio is")} missing — those lanes are empty and will render as silence. Right-click the track's controls → Find missing file…"
                : result.UsedFallback ? result.Note! : $"Opened {Path.GetFileName(path)}.") + found;
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Could not open that project: {ex.Message}";
            return false;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Save()
    {
        if (_projectPath is null) { SaveAs(); return; }
        SaveTo(_projectPath);
    }

    [RelayCommand]
    private void SaveAs()
    {
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }
        var dlg = new SaveFileDialog
        {
            Title = "Save project",
            Filter = ProjectStore.FileFilter,
            FileName = (Session.Project.Name is { Length: > 0 } n ? n : "Mashup") + ProjectStore.Extension,
        };
        if (dlg.ShowDialog() != true) return;
        SaveTo(dlg.FileName);
    }

    internal void SaveTo(string path)
    {
        try
        {
            _autosave.Stop();
            WriteProject(path, keepVersion: true);
            _projectPath = path;
            _dirty = false;
            UpdateTitle();
            Status = $"Saved {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            Status = $"Could not save: {ex.Message}";
        }
    }

    /// <summary>The project as it stands into <paramref name="path"/>, and a dated version beside it when asked.</summary>
    private void WriteProject(string path, bool keepVersion)
    {
        Session.Project.Name = Path.GetFileNameWithoutExtension(path);
        Session.Project.ProjectBpm = ProjectBpm;
        Session.Project.MasterGain = MasterGain;
        Session.Project.LoopStartSeconds = LoopStart;
        Session.Project.LoopEndSeconds = LoopEnd;
        SourceRelinker.RememberAll(Session.Project);     // every song's fingerprint, so a rename is recognised (2026-10-28)
        ProjectStore.Save(Session.Project, path, keepVersion ? ProjectStore.Stamp(DateTime.Now) : null);
    }

    /// <summary>
    /// Autosave (the owner, 2026-10-29): on in the real app, off in a
    /// scripted run. Two seconds after the last edit, a project that has a file is written to it,
    /// silently — the status bar keeps the edit's message and the title's star goes — and a dated
    /// version is kept beside it every <see cref="ProjectStore.VersionEvery"/>. A project never saved
    /// is not autosaved, there being nowhere to put it, until Save as gives it a file.
    /// </summary>
    public bool AutosaveEnabled { get; set; }

    internal bool IsDirty => _dirty;
    internal string? ProjectPath => _projectPath;

    /// <summary>Writes the project to its file now, if it has one and has changed. True when it wrote.</summary>
    internal bool Autosave()
    {
        _autosave.Stop();
        if (_session is null || _projectPath is null || !_dirty) return false;
        try
        {
            WriteProject(_projectPath, keepVersion: ProjectStore.VersionDue(_projectPath, DateTime.Now));
            _dirty = false;
            UpdateTitle();
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Autosave failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// The versions kept beside the project, to go back to (the owner, row 46: "version history"). The
    /// list is a window, so a scripted run refuses; the probe restores through <see cref="RestoreVersionAsync"/>.
    /// </summary>
    [RelayCommand]
    private async Task VersionsAsync()
    {
        if (_session is null) return;
        if (_projectPath is null) { Status = "Save the project first: its versions are kept beside its file."; return; }
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }
        Autosave();                                             // so the list holds what is on screen
        var versions = ProjectStore.Versions(_projectPath);
        if (versions.Count == 0) { Status = "No versions yet: one is kept at every Save, and every ten minutes while you work."; return; }
        var picked = VersionsWindow.Pick(Path.GetFileNameWithoutExtension(_projectPath), versions);
        if (picked is not null) await RestoreVersionAsync(picked.Path);
    }

    /// <summary>
    /// Puts the project back as the version at <paramref name="versionPath"/> had it. What is on
    /// screen is kept first as a version of its own, and one Ctrl+Z also brings it back. True when it did.
    /// </summary>
    public async Task<bool> RestoreVersionAsync(string versionPath)
    {
        if (_session is null || _projectPath is null) return false;
        if (!ProjectStore.TryRead(versionPath, out var version) || version is null)
        {
            Status = $"Could not read the version {Path.GetFileName(versionPath)}.";
            return false;
        }
        string when = ProjectStore.StampOf(versionPath) is { } t ? VersionsWindow.LabelFor(t) : Path.GetFileName(versionPath);
        try { WriteProject(_projectPath, keepVersion: true); }           // what he had, kept
        catch (Exception ex) { Status = $"Could not keep the current version first: {ex.Message}"; return false; }
        SourceRelinker.Resolve(version, _projectPath);                  // its songs may have moved since
        var touched = Session.Project.Tabs.Select(x => x.Id).Concat(version.Tabs.Select(x => x.Id)).Distinct().ToList();
        _undo.Push(Session.Project, $"restore the version from {when}", touched, order: true);
        await ReloadFromProjectAsync(version, $"Restored the version from {when}. What you had is kept as a version too, and Ctrl+Z puts it back.");
        return true;
    }

    /// <summary>
    /// Whether the strip menu offers writing tempo and key into this track's song (the owner, Features
    /// List row 52; 2026-10-29): an MP3 that is there and lacks a tempo or a key Benchmix has.
    /// </summary>
    public bool CanWriteTagsFor(TrackViewModel track)
    {
        var m = track.Model;
        if (string.IsNullOrEmpty(m.SourcePath) || !File.Exists(m.SourcePath) || !Benchmix.Engine.Analysis.TagWriter.CanWrite(m.SourcePath)) return false;
        var (bpm, key) = Benchmix.Engine.Analysis.TagWriter.Blanks(m.SourcePath, m.Bpm > 0 ? m.Bpm : null, m.Key);
        return bpm is not null || key is not null;
    }

    /// <summary>
    /// Write tempo and key into the song file (the owner, row 52: "Only with your yes, per file"): the
    /// strip menu's item, for a track whose tempo or key Benchmix worked out itself. Fills only what
    /// the file lacks, never overwriting. The box is the yes — nothing touches his music files without
    /// one — so a scripted run refuses; the probe gives its yes through <paramref name="confirmed"/>.
    /// Not an undo step: the file itself changed, and Ctrl+Z cannot change it back.
    /// </summary>
    public async Task<bool> WriteTagsIntoSongAsync(TrackViewModel track, bool confirmed = false)
    {
        if (_session is null) return false;
        var m = track.Model;
        string? path = m.SourcePath;
        string name = Path.GetFileName(path ?? "");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { Status = $"{track.Name} has no song file to write into."; return false; }
        if (!Benchmix.Engine.Analysis.TagWriter.CanWrite(path)) { Status = $"{name} is not an MP3; Benchmix writes tags into MP3 files only, for now."; return false; }
        var (bpm, key) = Benchmix.Engine.Analysis.TagWriter.Blanks(path, m.Bpm > 0 ? m.Bpm : null, m.Key);
        if (bpm is null && key is null) { Status = $"{name} already has its tempo and key in its tags; nothing to write."; return false; }
        string what = bpm is { } b && key is { } k ? $"{Benchmix.Engine.Analysis.TagWriter.BpmText(b)} BPM and the key {k}"
                    : bpm is { } b2 ? $"{Benchmix.Engine.Analysis.TagWriter.BpmText(b2)} BPM"
                    : $"the key {key}";
        if (!confirmed)
        {
            if (!_interactive) { Status = "A scripted run shows no dialogs."; return false; }
            var r = MessageBox.Show(
                $"Write {what} into {name}?\n\nOnly tags the file lacks are filled in; the music and every other tag stay exactly as they are. Ctrl+Z cannot take this back.",
                "Benchmix", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) { Status = $"Nothing written into {name}."; return false; }
        }

        IsBusy = true;
        try
        {
            var result = await Task.Run(() => Benchmix.Engine.Analysis.TagWriter.Write(path, bpm, key));
            // The values are the file's own now, on this track and on every other track reading the same song.
            foreach (var t in Tracks.Where(t => string.Equals(t.Model.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                if (result.WroteBpm) t.Model.BpmSource = nameof(Benchmix.Engine.Analysis.ValueSource.Tag);
                if (result.WroteKey) t.Model.KeySource = nameof(Benchmix.Engine.Analysis.ValueSource.Tag);
                t.RefreshFromModel();
            }
            MarkDirty();
            Status = $"Wrote {what} into {name}'s tags. The music and its other tags are as they were; Ctrl+Z cannot take this back.";
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Could not write into {name}: {ex.Message} The file is as it was.";
            return false;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RenderAsync()
    {
        if (_session is null || Tracks.Count == 0) { Status = "Nothing to render yet."; return; }
        // A render holds what can be heard (the owner, 2026-10-27). With nothing audible there is no
        // file worth writing, and the reason is on screen: an M that is lit, or an S on another track.
        if (Session.Graph.AudibleLengthFrames == 0)
        {
            Status = Session.LeftOutOfRender().Count > 0
                ? "Nothing can be heard — every track with sound on it is muted, or silenced by a solo — so there is nothing to render."
                : "Nothing to render yet: the tracks are empty.";
            return;
        }
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }

        var dlg = new SaveFileDialog
        {
            Title = "Render mashup",
            Filter = RenderFilter,
            FileName = (Session.Project.Name is { Length: > 0 } n ? n : "Mashup") + ".wav",
        };
        if (dlg.ShowDialog() != true) return;

        var format = RenderFormatFor(dlg.FilterIndex);
        // Windows' box changes the extension with the type; should a name come back without the
        // type's, it gets it, so an MP3 is never written under .wav.
        string path = dlg.FileName;
        string extension = format == RenderFormat.Mp3 ? ".mp3" : ".wav";
        if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)) path += extension;
        await RenderToAsync(path, format);
    }

    /// <summary>
    /// The Render box's types: 32-bit float first, so it is what the box offers (the owner, 2026-10-27:
    /// "keep all options but make 32 default"), the other WAVs, then MP3 at 320 kbps (his Features
    /// List note: "please also add mp3 mixdown option to desktop version"; 2026-10-29).
    /// </summary>
    public const string RenderFilter =
        "WAV, 32-bit float (*.wav)|*.wav|WAV, 24-bit (*.wav)|*.wav|WAV, 16-bit (*.wav)|*.wav|MP3, 320 kbps (*.mp3)|*.mp3";

    /// <summary>The format behind the box's one-based type index.</summary>
    public static RenderFormat RenderFormatFor(int filterIndex) => filterIndex switch
    {
        2 => RenderFormat.Pcm24,
        3 => RenderFormat.Pcm16,
        4 => RenderFormat.Mp3,
        _ => RenderFormat.Float32,
    };

    /// <summary>
    /// The Render button's work once its dialog has a file name: renders what can be heard —
    /// muted tracks and, while anything is soloed, the tracks that are not, are left out, and the
    /// file ends where the last audible track ends. The status bar names what was left out and
    /// why. Public so a scripted run can render without the dialog.
    /// </summary>
    public async Task RenderToAsync(string path, RenderFormat format)
    {
        bool wasPlaying = IsPlaying;
        Session.Engine.Pause();
        // Pausing stops the next block; this waits out the one already in flight, so the renderer
        // never pulls the graph at the same moment the audio device is.
        Session.Engine.WaitForIdle();
        long resume = Session.Engine.PositionFrames;

        _rendering = true;
        IsBusy = true;
        Status = "Rendering...";
        try
        {
            var progress = new Progress<double>(p => BusyProgress = p);
            var options = new RenderOptions
            {
                Format = format,
                TailSeconds = 2.0,
                ApplyLimiter = Session.Project.LimiterEnabled,
            };
            var result = await Session.RenderAsync(path, options, progress);

            double peakDb = result.PeakBefore > 1e-6 ? 20 * Math.Log10(result.PeakBefore) : -120;
            var leftOut = Session.LeftOutOfRender();
            string without = leftOut.Count == 0 ? ""
                : $" Left out: {string.Join(", ", leftOut.Select(x => $"{x.Track.Name} ({x.Why})"))}.";
            Status = $"Rendered {result.Seconds:0.0}s to {Path.GetFileName(result.Path)} in {result.ElapsedSeconds:0.0}s, "
                   + $"peaking at {peakDb:+0.0;-0.0} dBFS"
                   + (result.Clipped
                        ? " — the limiter pulled that down. Lower the master if you would rather it did not."
                        : ".")
                   + (result.Note is null ? "" : $" {result.Note}.")
                   + without;
        }
        catch (Exception ex)
        {
            Status = $"Render failed: {ex.Message}";
        }
        finally
        {
            _rendering = false;
            IsBusy = false;
            BusyProgress = 0;
            Session.Engine.Seek(resume);
            if (wasPlaying) Session.Engine.Play();
        }
    }

    [RelayCommand]
    private void Undo()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        string? label = _undo.NextUndoLabel;
        var restored = _undo.Undo(Session.Project);
        if (restored is null) { Status = Tabs.Count > 1 ? $"Nothing to undo on {CurrentTab?.Name}." : "Nothing to undo."; return; }
        _ = ReloadFromProjectAsync(restored, label is null ? "Undone." : $"Undone: {label}.");
    }

    [RelayCommand]
    private void Redo()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        var restored = _undo.Redo(Session.Project);
        if (restored is null) { Status = Tabs.Count > 1 ? $"Nothing to redo on {CurrentTab?.Name}." : "Nothing to redo."; return; }
        _ = ReloadFromProjectAsync(restored, "Redone.");
    }

    /// <summary>
    /// Rebuilds the view after undo or redo.
    ///
    /// <para>
    /// The selected track and section are carried across by id. Dropping back to the first track
    /// made every undo quietly move the paste target: undo a paste on track three, press Ctrl+V
    /// again, and it landed on track one.
    /// </para>
    /// </summary>
    private async Task ReloadFromProjectAsync(BenchmixProject project, string message)
    {
        // Every row is about to be rebuilt; a name half-typed into one of them goes with it, rather
        // than being written later into a track that is no longer in the project.
        foreach (var t in Tracks) t.IsRenaming = false;
        EndRampEntry();                 // and so does a ramp being placed, or its tempo being typed
        EndWarpPress();                 // and a warp marker held, which could only be stale by now

        var keepTrack = SelectedTrack?.Id;
        var keepTracks = SelectedTracks.Select(t => t.Id).ToHashSet();
        var keepAnchor = _trackAnchorId;
        var keepClip = SelectedClip?.Id;
        var keepSelected = SelectedClips.Select(c => c.Id).ToHashSet();
        // The mark is not part of the project, so an undo leaves it where it is — on the same audio,
        // should the step undone have moved the track's origin.
        (Guid Id, (long Start, long End) Span, double Origin)? keepMark =
            MarkedTrack is { Mark: { } span } marked ? (marked.Id, span, marked.MarkOrigin) : null;

        // Undo changes the edit, not where you are listening: the playhead and the listening loop
        // stay as they are. Reloading rewinds to 0:00, so until 2026-10-03 every Ctrl+Z sent the
        // next split or paste to the start of the song, and a loop changed since the step being
        // undone came back in the engine while the band on screen still showed the new one.
        double at = PositionSeconds;
        long returnTo = Session.Engine.StopReturnFrame;     // re-seeking below would move it to here
        // The loop is the open tab's; a step that opens another tab (one brought back) keeps that
        // tab's own loop instead.
        if (project.CurrentTab.Id == Session.Project.CurrentTab.Id)
        {
            project.LoopStartSeconds = Session.Project.LoopStartSeconds;
            project.LoopEndSeconds = Session.Project.LoopEndSeconds;
        }

        IsBusy = true;
        try
        {
            await Session.OpenAsync(project);
            SeekTo(at);
            Session.Engine.StopReturnFrame = returnTo;
            RebuildTabs();
            Tracks.Clear();
            foreach (var m in project.Tracks)
            {
                var vm = NewTrackViewModel(m);
                if (Session.HasAllAudio(m)) vm.NotifyAudioLoaded();
                else vm.LoadError = $"Missing: {MissingFileOf(m)}";
                Tracks.Add(vm);
            }
            SelectedTrack = Tracks.FirstOrDefault(t => t.Id == keepTrack) ?? Tracks.FirstOrDefault();
            foreach (var t in Tracks)
                if (keepTracks.Contains(t.Id)) t.IsSelected = true;         // the rest of a track multi-selection (2026-10-29)
            _trackAnchorId = keepAnchor;
            SelectClip(Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == keepClip));
            foreach (var c in Tracks.SelectMany(t => t.Clips))
                if (keepSelected.Contains(c.Id)) c.IsSelected = true;      // the rest of a multi-selection
            if (keepMark is { } km && MarkMode)
                Tracks.FirstOrDefault(t => t.Id == km.Id)?.RestoreMark(km.Span, km.Origin);
            foreach (var t in Tracks) t.NotifyClipsChanged();
            ProjectBpm = project.ProjectBpm;
            MasterGain = project.MasterGain;
            RecomputeLength();
            MarkDirty();                // an undo after saving is a change from what was saved
            Status = message;
        }
        finally { IsBusy = false; }
    }

    // ---------------- sections: split, cut, copy, paste ----------------

    /// <summary>
    /// The section commands act on one selected section — or, in MARK MODE, on the stretch marked
    /// on a track (the owner, 2026-10-12), which wins while there is one.
    ///
    /// <para>
    /// Never on the listening loop, which is a <i>transport</i> gesture: shift-dragging the ruler to
    /// audition a passage must not also be arming a destructive one. A mark is made only in MARK
    /// MODE, on one track, and goes when the mode does.
    /// </para>
    /// </summary>
    [ObservableProperty] private ClipViewModel? _selectedClip;

    /// <summary>What Ctrl+V puts down: one section, or a marked stretch with the gaps in it.</summary>
    private Piece? _clipboard;

    /// <summary>
    /// The track the clipboard's section was copied off, as it was then. Pasted onto an empty
    /// track, the section takes this track's tempo and pitch, so it plays exactly as it did.
    /// </summary>
    private TrackModel? _clipboardFrom;

    /// <summary>Several sections copied at once, as they lay (2026-10-29); null while the clipboard holds a piece.</summary>
    private SectionGroup? _clipboardGroup;

    /// <summary>
    /// Windows' clipboard counter at the moment of the last copy. If it has moved on and Windows
    /// now holds audio files, those were copied more recently than our section, so Ctrl+V pastes
    /// them — the most recent copy wins, wherever it was made.
    /// </summary>
    private uint _clipboardSequenceAtCopy;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    /// <summary>Windows' clipboard counter, exposed so the gesture test can prove it resolves in the published exe.</summary>
    public static uint ClipboardSequence() => GetClipboardSequenceNumber();

    /// <summary>True when something has been copied and can be pasted.</summary>
    public bool HasClipboard => _clipboard is not null || _clipboardGroup is not null;

    private void Remember(ClipViewModel clip) => Remember(Piece.Of(clip.Model, Session), clip.Track);

    private void Remember(Piece piece, TrackViewModel from)
    {
        _clipboard = piece;
        _clipboardFrom = from.Model.Clone();
        _clipboardGroup = null;
        try { _clipboardSequenceAtCopy = GetClipboardSequenceNumber(); } catch { _clipboardSequenceAtCopy = 0; }
        OnPropertyChanged(nameof(HasClipboard));
    }

    /// <summary>Several sections: held with their tracks as they were, so an empty track can take a row's tempo and pitch later.</summary>
    private void RememberGroup(SectionGroup group)
    {
        _clipboard = null;
        _clipboardFrom = null;
        _clipboardGroup = new SectionGroup(group.Rows.Select(r => r with { From = r.From.Clone() }).ToList());
        try { _clipboardSequenceAtCopy = GetClipboardSequenceNumber(); } catch { _clipboardSequenceAtCopy = 0; }
        OnPropertyChanged(nameof(HasClipboard));
    }

    // ---------------- several sections at once (the owner, 2026-10-27: "MUST be able to select multiple clips to copy/paste them") ----------------

    /// <summary>
    /// The selected sections, as (track, section) pairs, when two or more are selected on the open
    /// tab's tracks; otherwise null, and the one-section commands apply.
    /// </summary>
    private List<(TrackModel Track, ClipModel Clip)>? SelectedGroup()
    {
        var selected = SelectedClips.Where(c => Tracks.Contains(c.Track)).ToList();
        return selected.Count >= 2 ? selected.Select(c => (c.Track.Model, c.Model)).ToList() : null;
    }

    /// <summary>The open tab's tracks in the order on screen, which is the project's order.</summary>
    private IList<TrackModel> TrackModels => Tracks.Select(t => t.Model).ToList();

    /// <summary>Ctrl+C with several sections selected: all of them, as they lie.</summary>
    private void CopyGroup(List<(TrackModel Track, ClipModel Clip)> several)
    {
        var group = SectionSelection.Copy(TrackModels, several, Session);
        if (group.Count == 0) { Status = "Nothing to copy: the selected sections' songs are missing."; return; }
        RememberGroup(group);
        int rows = group.Rows.Count;
        Status = $"Copied {group.Count} sections on {rows} track{(rows == 1 ? "" : "s")}, {TimelineEditor.SecondsOf(group.LengthFrames, Session):0.0}s end to end. "
               + $"Click a track, then Ctrl+V drops them there at the playhead{(rows > 1 ? ", the top row on that track and the rest on the tracks below" : "")}.";
    }

    /// <summary>
    /// Ctrl+V with several sections on the clipboard: the top row onto the selected track at the
    /// playhead, each further row on the track that many below. A row that would fall off the
    /// bottom gets an empty track added for it, in the same undo step, so a group copied off three
    /// tracks can be dropped onto the last one.
    /// </summary>
    private void PasteGroup(TrackViewModel track, SectionGroup group)
    {
        if (SectionSelection.PasteProblem(TrackModels, track.Model, group, Session) is { } why) { Status = why; return; }
        int missing = SectionSelection.MissingRows(TrackModels, track.Model, group);
        PushUndo($"paste {group.Count} sections");
        var added = new List<string>();
        for (int i = 0; i < missing; i++)
        {
            var model = Session.AddEmptyTrack();
            var vm = NewTrackViewModel(model);
            vm.NotifyAudioLoaded();
            Tracks.Add(vm);
            added.Add(model.Name);
        }
        var result = SectionSelection.Paste(TrackModels, track.Model, group, PositionSeconds, Session);
        if (result.Changed && added.Count > 0)
            result = result with { Message = result.Message + $" Added {string.Join(" and ", added)} to hold the lower row{(added.Count == 1 ? "" : "s")}." };
        AfterGroupEdit(result);
    }

    /// <summary>Redraws every track a group edit put sections on, and selects what it put down — the first of them the one commands act on.</summary>
    private void AfterGroupEdit(EditResult result)
    {
        if (!result.Changed) { Status = result.Message; return; }
        var ids = result.Placed.Select(c => c.Id).ToHashSet();
        foreach (var t in Tracks.Where(t => t.Model.Clips.Any(c => ids.Contains(c.Id))).ToList())
        {
            Session.Apply(t.Model);
            t.RefreshFromModel();
            t.RebuildClips();
        }
        ClipViewModel? first = null;
        foreach (var t in Tracks)
            foreach (var c in t.Clips)
            {
                c.IsSelected = ids.Contains(c.Id);
                if (result.Placed.Count > 0 && c.Id == result.Placed[0].Id) first = c;
            }
        SelectedClip = first;
        _rangeAnchorId = first?.Id;
        foreach (var t in Tracks) t.NotifyClipsChanged();
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
    }

    /// <summary>Selects one section, clearing any other. Null clears the selection entirely.</summary>
    public void SelectClip(ClipViewModel? clip)
    {
        foreach (var t in Tracks)
            foreach (var c in t.Clips)
                if (c.IsSelected && !ReferenceEquals(c, clip)) c.IsSelected = false;

        if (clip is not null) clip.IsSelected = true;
        SelectedClip = clip;
        _rangeAnchorId = clip?.Id;
        foreach (var t in Tracks) t.NotifyClipsChanged();
    }

    /// <summary>Every selected section, on every track. Usually one; Ctrl+click and Shift+click make more.</summary>
    public IReadOnlyList<ClipViewModel> SelectedClips
        => Tracks.SelectMany(t => t.Clips).Where(c => c.IsSelected).ToList();

    /// <summary>
    /// Where a Shift+click measures from: the section last selected by a plain click, a Ctrl+click
    /// or a right-click. Kept by id, because the view-models are rebuilt after every edit.
    /// <see cref="SelectedClip"/> is a different thing — the section commands act on, which a
    /// Shift+click moves to the section just clicked while the anchor stays put.
    /// </summary>
    private Guid? _rangeAnchorId;

    /// <summary>
    /// Ctrl+click: flips one section in or out of the selection, leaving the rest as they are.
    /// The section just added becomes the target and the anchor; taking the target out hands both
    /// to another selected section.
    /// </summary>
    public void ToggleClipSelection(ClipViewModel clip)
    {
        clip.IsSelected = !clip.IsSelected;
        if (clip.IsSelected) { SelectedClip = clip; _rangeAnchorId = clip.Id; }
        else if (ReferenceEquals(SelectedClip, clip))
        {
            SelectedClip = SelectedClips.LastOrDefault();
            _rangeAnchorId = SelectedClip?.Id;
        }
        foreach (var t in Tracks) t.NotifyClipsChanged();
        ReportSelection();
    }

    /// <summary>
    /// Shift+click: selects every section between the anchor and this one — on every track from
    /// the one to the other, and only sections wholly inside the time they span, so a whole song
    /// on a neighbouring track is not swept up by two short pieces. The anchor stays where it was,
    /// so a further Shift+click measures from the same place; the section just clicked becomes
    /// the one commands act on. With nothing to measure from it is a plain click.
    /// </summary>
    public void SelectClipRange(ClipViewModel target)
    {
        var anchor = Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == _rangeAnchorId)
                     ?? (SelectedClip is { } s && Tracks.Contains(s.Track) ? SelectedClip : null);
        if (anchor is null) { SelectClip(target); return; }

        var range = SectionSelection.Range(Session.Project.Tracks,
                                           anchor.Track.Model, anchor.Model,
                                           target.Track.Model, target.Model, Session);
        var ids = range.Select(r => r.Clip.Id).ToHashSet();
        foreach (var t in Tracks)
            foreach (var c in t.Clips)
                c.IsSelected = ids.Contains(c.Id);
        SelectedClip = target;
        foreach (var t in Tracks) t.NotifyClipsChanged();
        ReportSelection();
    }

    /// <summary>Makes an already-selected section the one commands act on, keeping the rest selected.</summary>
    public void MakePrimary(ClipViewModel clip)
    {
        if (!clip.IsSelected) { SelectClip(clip); return; }
        SelectedClip = clip;
        _rangeAnchorId = clip.Id;
    }

    /// <summary>The sections a selection box over these rows and times touches, topmost track first.</summary>
    public IReadOnlyList<(TrackModel Track, ClipModel Clip)> SectionsInBox(int firstRow, int lastRow, double fromSeconds, double toSeconds)
        => SectionSelection.Touching(Tracks.Select(t => t.Model).ToList(), firstRow, lastRow, fromSeconds, toSeconds, Session);

    /// <summary>
    /// A selection box (the owner, 2026-10-11): exactly what it touches, plus <paramref name="keep"/> —
    /// what was selected already, when Ctrl or Shift was held as it started. The first section it
    /// touches, earliest on the topmost track, becomes the one commands act on and where the next
    /// Shift+click measures from.
    /// </summary>
    public void SelectBand(IReadOnlySet<Guid> keep, IReadOnlyList<(TrackModel Track, ClipModel Clip)> touched)
    {
        var ids = new HashSet<Guid>(keep);
        foreach (var (_, c) in touched) ids.Add(c.Id);
        var all = Tracks.SelectMany(t => t.Clips).ToList();
        foreach (var c in all) c.IsSelected = ids.Contains(c.Id);

        var first = touched.Count > 0 ? all.FirstOrDefault(c => c.Id == touched[0].Clip.Id) : null;
        SelectedClip = first ?? (SelectedClip is { IsSelected: true } current && all.Contains(current)
                                     ? current : all.LastOrDefault(c => c.IsSelected));
        _rangeAnchorId = SelectedClip?.Id;
        foreach (var t in Tracks) t.NotifyClipsChanged();
    }

    /// <summary>The box was let go: say what it selected.</summary>
    public void FinishBand() => ReportSelection();

    private void ReportSelection()
    {
        var selected = SelectedClips;
        int tracks = selected.Select(c => c.Track).Distinct().Count();
        Status = selected.Count switch
        {
            0 => "Nothing selected.",
            1 => "1 section selected. Ctrl+click adds another; Shift+click selects a range.",
            _ => $"{selected.Count} sections selected on {tracks} track{(tracks == 1 ? "" : "s")}. Drag any one to move them all; Ctrl+C, Ctrl+X and Ctrl+D act on them all; Delete removes them; Ctrl+click adds or removes one.",
        };
    }

    /// <summary>The section a command should act on, falling back to the one under the playhead.</summary>
    private ClipViewModel? TargetClip()
    {
        if (SelectedClip is not null && Tracks.Contains(SelectedClip.Track)) return SelectedClip;
        if (SelectedTrack is null) return null;
        return SelectedTrack.Clips.FirstOrDefault(
            c => PositionSeconds >= c.TimelineStartSeconds && PositionSeconds < c.TimelineEndSeconds);
    }

    /// <summary>Republishes a track after its sections changed, and reports what happened.</summary>
    private void AfterClipEdit(TrackViewModel track, EditResult result, ClipModel? select = null)
        => AfterClipEdit(track, result, select is null ? Array.Empty<ClipModel>() : new[] { select });

    /// <summary>The same, selecting several: the first is the one commands act on.</summary>
    private void AfterClipEdit(TrackViewModel track, EditResult result, IReadOnlyList<ClipModel> select)
    {
        if (!result.Changed) { Status = result.Message; return; }

        Session.Apply(track.Model);
        track.RefreshFromModel();
        track.RebuildClips();
        RecomputeLength();
        MarkDirty();

        var chosen = select.Count == 0 ? null : track.Clips.FirstOrDefault(c => c.Id == select[0].Id);
        SelectClip(chosen);
        if (select.Count > 1)
        {
            var ids = select.Select(c => c.Id).ToHashSet();
            foreach (var c in track.Clips) if (ids.Contains(c.Id)) c.IsSelected = true;
            track.NotifyClipsChanged();
        }
        Status = result.Message;
    }

    [RelayCommand]
    private void SplitAtPlayhead()
    {
        if (_session is null || SelectedTrack is not { } track) { Status = "Select a track first."; return; }
        if (HeldUnderTheMouse()) return;

        PushUndo($"{track.Name}: split");
        var result = TimelineEditor.Split(track.Model, PositionSeconds, Session);
        AfterClipEdit(track, result, result.Clip);
    }

    /// <summary>
    /// Joins sections of one song back into one (the owner, 2026-10-12), filling any gap between them
    /// with the song again. Several selected on one track: those. One selected: it and the section
    /// next to it that lines up with it in the song.
    /// </summary>
    [RelayCommand]
    private void JoinSections()
    {
        if (_session is null) return;
        if (HeldUnderTheMouse()) return;

        var selected = SelectedClips.Where(c => Tracks.Contains(c.Track)).ToList();
        TrackViewModel track;
        List<ClipModel> parts;
        if (selected.Count >= 2)
        {
            var tracks = selected.Select(c => c.Track).Distinct().ToList();
            if (tracks.Count > 1) { Status = "Select sections on one track to join them."; return; }
            track = tracks[0];
            parts = selected.Select(c => c.Model).ToList();
        }
        else if (TargetClip() is { } one)
        {
            track = one.Track;
            if (TimelineEditor.JoinPartner(track.Model, one.Model, Session) is not { } partner)
            {
                Status = "Nothing next to this section lines up with it in the song, so there is nothing to join it to. Select the pieces to join with Ctrl+click.";
                return;
            }
            parts = new() { one.Model, partner };
        }
        else { Status = "Click one of the pieces to join, or Ctrl+click them all."; return; }

        if (TimelineEditor.JoinProblem(track.Model, parts, Session) is { } why) { Status = why; return; }
        PushUndo($"{track.Name}: join sections");
        var result = TimelineEditor.Join(track.Model, parts, Session);
        AfterClipEdit(track, result, result.Clip);
    }

    [RelayCommand]
    private void CopyClip()
    {
        if (MarkedTrack is { } marked) { CopyMark(marked, cut: false); return; }
        if (SelectedGroup() is { } several) { CopyGroup(several); return; }
        if (TargetClip() is not { } clip) { Status = "Click a section to copy it."; return; }
        Remember(clip);
        Status = $"Copied {clip.LengthSeconds:0.0}s. Click a track, then Ctrl+V drops it there at the playhead.";
    }

    [RelayCommand]
    private void CutClip()
    {
        if (HeldUnderTheMouse()) return;
        if (MarkedTrack is { } marked) { CopyMark(marked, cut: true); return; }
        if (SelectedGroup() is { } several)
        {
            // Ctrl+X with several selected: copied as they lie, then every one removed, its gap left.
            var group = SectionSelection.Copy(TrackModels, several, Session);
            if (group.Count == 0) { Status = "Nothing to cut: the selected sections' songs are missing."; return; }
            RememberGroup(group);
            PushUndo($"cut {several.Count} sections");
            var cut = SectionSelection.DeleteAll(several);
            if (!cut.Changed) { Status = cut.Message; return; }
            foreach (var t in Tracks.Where(t => several.Any(x => ReferenceEquals(x.Track, t.Model))).ToList())
            {
                Session.Apply(t.Model);
                t.RefreshFromModel();
                t.RebuildClips();
            }
            SelectedClip = null;
            foreach (var t in Tracks) t.NotifyClipsChanged();
            RecomputeLength();
            MarkDirty();
            Status = $"Cut {several.Count} sections, {TimelineEditor.SecondsOf(group.LengthFrames, Session):0.0}s end to end. The gaps are left as they are. Click a track, then Ctrl+V drops them there at the playhead.";
            return;
        }
        if (TargetClip() is not { } clip) { Status = "Click a section to cut it."; return; }

        Remember(clip);

        var track = clip.Track;
        PushUndo($"{track.Name}: cut section");
        var result = TimelineEditor.Delete(track.Model, clip.Model);
        AfterClipEdit(track, result with { Message = $"Cut {clip.LengthSeconds:0.0}s. The gap is left as it is." });
    }

    [RelayCommand]
    private void DeleteClip() => DeleteSelection(fallBackToPlayhead: true);

    /// <summary>
    /// Deletes every selected section, as one undo step, leaving the gaps. The menu item falls
    /// back to the section under the playhead when nothing is selected; the Delete key does not,
    /// so a stray press with nothing selected removes nothing.
    /// </summary>
    public bool DeleteSelection(bool fallBackToPlayhead)
    {
        if (_session is null) return false;
        if (HeldUnderTheMouse()) return false;
        if (MarkedTrack is { } marked) return ClearMarkedStretch(marked);

        var selected = SelectedClips.Where(c => Tracks.Contains(c.Track)).ToList();
        if (selected.Count == 0)
        {
            if (!fallBackToPlayhead || TargetClip() is not { } under) { Status = "Click a section to delete it."; return false; }
            selected.Add(under);
        }

        PushUndo(selected.Count == 1 ? $"{selected[0].Track.Name}: delete section" : $"delete {selected.Count} sections");
        var result = SectionSelection.DeleteAll(selected.Select(c => (c.Track.Model, c.Model)));
        if (!result.Changed) { Status = result.Message; return false; }

        foreach (var track in selected.Select(c => c.Track).Distinct())
        {
            Session.Apply(track.Model);
            track.RefreshFromModel();
            track.RebuildClips();
        }
        SelectedClip = null;
        foreach (var t in Tracks) t.NotifyClipsChanged();
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
        return true;
    }

    /// <summary>
    /// Pastes onto the <b>selected track</b> at the <b>playhead</b> — always both, whatever section
    /// happens to be selected and wherever it came from.
    ///
    /// <para>
    /// If audio files were copied in Explorer more recently than anything was copied here, those
    /// are what gets pasted, each whole file end to end from the playhead.
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task PasteClipAsync()
    {
        if (_session is null || HeldUnderTheMouse()) return;

        var files = NewerAudioFilesOnClipboard();
        var track = SelectedTrack;
        if (track is null && Tracks.Count == 0 && (HasClipboard || files.Count > 0))
        {
            AddEmptyTrack();
            track = SelectedTrack;
        }
        if (track is null) { Status = "Click a track to paste onto."; return; }

        if (files.Count > 0) { await PlaceFilesAsync(track, files, PositionSeconds); return; }

        if (_clipboardGroup is { } group) { PasteGroup(track, group); return; }
        if (_clipboard is null) { Status = "Nothing has been copied yet."; return; }

        PushUndo($"{track.Name}: paste section");
        var result = TimelineEditor.Paste(track.Model, _clipboard, PositionSeconds, Session, _clipboardFrom);
        result = result with { Message = $"{track.Name}: {result.Message}" };

        // In MARK MODE the mark moves onto what landed, so it shows exactly what was put down and
        // Ctrl+X takes it straight back out; otherwise what landed is selected, to drag as one.
        if (MarkMode && result.Changed && result.Span is { } span)
        {
            AfterClipEdit(track, result);
            SetMark(track, span.Start, span.End);
            Status = result.Message;
        }
        else AfterClipEdit(track, result, result.Placed);
    }

    private static readonly string[] AudioExtensions =
        { ".mp3", ".m4a", ".aac", ".wav", ".flac", ".wma", ".ogg", ".opus", ".aif", ".aiff", ".mp4", ".m4b" };

    public static bool IsAudioFile(string path)
        => AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Audio files on Windows' clipboard that were put there after our last copy.</summary>
    private List<string> NewerAudioFilesOnClipboard()
    {
        try
        {
            if (HasClipboard && GetClipboardSequenceNumber() == _clipboardSequenceAtCopy) return new();
            if (!Clipboard.ContainsFileDropList()) return new();
            return Clipboard.GetFileDropList().Cast<string>().Where(IsAudioFile).Where(File.Exists).ToList();
        }
        catch
        {
            // Another program can hold the clipboard open for a moment. That is not worth an error;
            // the section copied here is still there to paste.
            return new();
        }
    }

    /// <summary>
    /// Puts whole audio files on one existing track, end to end from <paramref name="at"/> — a
    /// paste of files copied in Explorer, or files dropped onto an empty track's lane.
    /// </summary>
    public async Task PlaceFilesAsync(TrackViewModel track, IReadOnlyList<string> files, double at)
    {
        if (files.Count == 0) return;
        double from = at;
        IsBusy = true;
        try
        {
            // Decode everything before changing anything, so a file that will not open fails
            // cleanly: nothing half-placed, and no undo step that undoes nothing.
            foreach (var path in files)
            {
                Status = $"Loading {Path.GetFileName(path)}...";
                await Session.EnsureAudioAsync(path);
            }
        }
        catch (Exception ex)
        {
            Status = $"Could not open that file: {ex.Message}";
            IsBusy = false;
            return;
        }

        // A file too short to place is left out here, before anything is recorded for undo.
        files = files.Where(p => (Session.AudioFor(new ClipModel { SourcePath = p })?.DurationSeconds ?? 0)
                                 >= TimelineEditor.MinimumSectionSeconds).ToList();
        if (files.Count == 0)
        {
            Status = "That file is too short to place.";
            IsBusy = false;
            return;
        }

        PushUndo($"{track.Name}: add {files.Count} file{(files.Count == 1 ? "" : "s")}");
        EditResult? last = null;
        long? firstFrame = null;
        int placedCount = 0;
        try
        {
            foreach (var path in files)
            {
                last = await Session.PlaceFileAsync(track.Model, path, at);
                if (!last.Changed) break;
                placedCount++;
                firstFrame ??= last.Span?.Start;
                if (last.Clip is { } placed)
                    at = TimelineEditor.TimelineSecondsOfFrame(track.Model, TimelineEditor.EndFrameOf(placed, Session), Session);
            }
        }
        catch (Exception ex)
        {
            last = EditResult.No($"Could not place that file: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }

        if (!Tracks.Contains(track)) { Status = last?.Message ?? "That track went away while the file was loading."; return; }
        if (ProjectBpm <= 0 && track.Model.Bpm > 0) ProjectBpm = track.Model.Bpm;

        // Whatever did land is drawn and counted as a change, even if a later file failed.
        string what = files.Count == 1 ? Path.GetFileName(files[0]) : $"{placedCount} of {files.Count} files";
        var message = placedCount == files.Count
            ? $"{track.Name}: put {what} at {from:0.00}s."
            : $"{track.Name}: put {what} at {from:0.00}s — {last?.Message}";
        if (placedCount == 0) { Status = last?.Message ?? "Nothing was placed."; return; }
        // In MARK MODE the mark moves onto what landed, as for a pasted section (review, 2026-10-12):
        // left where it was, Delete and Ctrl+X would act on that, not on the file just put down.
        if (MarkMode && firstFrame is long firstStart && last?.Span is { } lastSpan)
        {
            AfterClipEdit(track, new EditResult(true, message));
            SetMark(track, firstStart, lastSpan.End);
            Status = message;
        }
        else AfterClipEdit(track, new EditResult(true, message, last?.Clip), last?.Clip);
    }

    [RelayCommand]
    private void DuplicateClip()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        if (MarkedTrack is { } marked) { RepeatMark(marked); return; }
        if (SelectedGroup() is { } several)
        {
            // Ctrl+D with several selected: the group again, straight after itself. The copies become
            // the selection, so holding the keys walks the group along, as it does one section.
            PushUndo($"repeat {several.Count} sections");
            AfterGroupEdit(SectionSelection.Repeat(TrackModels, several, Session));
            return;
        }
        if (TargetClip() is not { } clip) { Status = "Click a section to repeat it."; return; }

        var track = clip.Track;
        PushUndo($"{track.Name}: repeat section");
        var result = TimelineEditor.Duplicate(track.Model, clip.Model, Session);

        // The copy becomes the selection, so holding Ctrl+D walks a loop along the timeline
        // instead of stacking every repeat on the same spot.
        AfterClipEdit(track, result, result.Clip);
    }

    // ---------------- muting a section in place (the owner, 2026-10-28: "gray them out to temporarily deactivate them") ----------------

    /// <summary>What Mute section on the lane menu would act on: the selected sections, or the one under the playhead; and whether every one of them is muted already, so the item reads Unmute.</summary>
    public (int Count, bool AllMuted) MuteTargets()
    {
        var picked = SelectedClips.Where(c => Tracks.Contains(c.Track)).ToList();
        if (picked.Count == 0 && TargetClip() is { } one) picked.Add(one);
        return (picked.Count, picked.Count > 0 && picked.All(c => c.Model.Muted));
    }

    /// <summary>
    /// Mute section: the selected sections — or the one under the playhead — are silenced where
    /// they are, drawn faded, until unmuted the same way; every one of them already muted, they are
    /// unmuted. The engine plays a gap there (<see cref="ProjectSession"/> leaves a muted section out
    /// of the voice's timeline), so the sections either side are declicked as at any gap. One undo
    /// step, and the selection stays on them.
    /// </summary>
    [RelayCommand]
    private void ToggleMuteSections()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        var picked = SelectedClips.Where(c => Tracks.Contains(c.Track)).ToList();
        if (picked.Count == 0 && TargetClip() is { } one) picked.Add(one);
        if (picked.Count == 0) { Status = "Click a section to mute it."; return; }

        bool mute = picked.Any(c => !c.Model.Muted);
        int n = picked.Count;
        string what = n == 1 ? "section" : $"{n} sections";
        PushUndo(n == 1 ? $"{picked[0].Track.Name}: {(mute ? "mute" : "unmute")} section" : $"{(mute ? "mute" : "unmute")} {n} sections");
        var ids = picked.Select(c => c.Id).ToHashSet();
        foreach (var c in picked) c.Model.Muted = mute;
        foreach (var t in picked.Select(c => c.Track).Distinct().ToList())
        {
            Session.Apply(t.Model);
            t.RefreshFromModel();
            t.RebuildClips();
        }
        foreach (var t in Tracks)
            foreach (var c in t.Clips)
                if (ids.Contains(c.Id)) c.IsSelected = true;
        SelectedClip = Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => ids.Contains(c.Id));
        _rangeAnchorId = SelectedClip?.Id;
        foreach (var t in Tracks) t.NotifyClipsChanged();
        RecomputeLength();
        MarkDirty();
        Status = mute
            ? $"Muted {(n == 1 ? "the" : n.ToString())} {(n == 1 ? "section" : "sections")}: silent, in place, until you unmute {(n == 1 ? "it" : "them")} from the right-click menu."
            : $"Unmuted {(n == 1 ? "the" : n.ToString())} {(n == 1 ? "section" : "sections")}.";
    }

    // ---------------- empty tracks and loop mode ----------------

    /// <summary>Adds a track with nothing on it, selects it, and says what to do with it.</summary>
    [RelayCommand]
    private void AddEmptyTrack()
    {
        PushUndo("add empty track");
        var model = Session.AddEmptyTrack();
        var vm = NewTrackViewModel(model);
        vm.NotifyAudioLoaded();
        Tracks.Add(vm);
        SelectedTrack = vm;
        SelectClip(null);
        RecomputeLength();
        MarkDirty();
        Status = $"Added {model.Name}. Ctrl+V pastes onto it at the playhead, or drag a section onto it.";
    }

    /// <summary>
    /// While on, dragging either end of a section repeats it rather than trimming it. These are
    /// the same repeats Ctrl+D makes — sections on the track — not the Shift-drag listening loop.
    /// </summary>
    [ObservableProperty] private bool _loopMode;

    [RelayCommand]
    private void ToggleLoopMode()
    {
        if (HeldUnderTheMouse()) return;
        LoopMode = !LoopMode;
    }

    partial void OnLoopModeChanged(bool value)
    {
        if (value)
        {
            RampMode = false;
            MarkMode = false;
            WarpMode = false;
        }
        Status = value
            ? "Loop mode on: drag either end of a section to repeat it. Hold Ctrl for part of a repeat."
            : "Loop mode off: dragging the end of a section trims it again.";
    }

    // ---------------- marking a stretch (the owner, 2026-10-12) ----------------
    //
    // His words: "visually demarcate a start and end point within a track and copy, or cut, and
    // then paste that chunk elsewhere". What a stretch does to the project lives in Core
    // (TimelineEditor.CopyStretch, ClearStretch, RepeatStretch and Paste); this is the glue, one
    // undo step per edit. The mark itself is not part of the project: it is not saved and not undone.

    /// <summary>
    /// While on, a drag across a track marks a stretch of it instead of moving sections, and a click
    /// puts the playhead there. Never on together with LOOP MODE, RAMP MODE or WARP MODE: all four
    /// change what a press in a lane does.
    /// </summary>
    [ObservableProperty] private bool _markMode;

    [RelayCommand]
    private void ToggleMarkMode()
    {
        if (HeldUnderTheMouse()) return;
        MarkMode = !MarkMode;
    }

    partial void OnMarkModeChanged(bool value)
    {
        if (value)
        {
            LoopMode = false;
            RampMode = false;
            WarpMode = false;
            Status = "Mark mode on: drag across a track to mark a stretch of it. Then Ctrl+C copies it, Ctrl+X cuts it, Delete removes it and Ctrl+D repeats it; a click puts the playhead there for Ctrl+V (Ctrl+M turns it off).";
            return;
        }
        _markDrag = null;
        bool had = MarkedTrack is not null;
        ClearMark();
        SnapLineSeconds = null;
        Status = had ? "Mark mode off, and the mark with it: clicking and dragging sections works again."
                     : "Mark mode off: clicking and dragging sections works again.";
    }

    /// <summary>The track with a stretch marked on it, if any. There is only ever one.</summary>
    public TrackViewModel? MarkedTrack => Tracks.FirstOrDefault(t => t.Mark is not null);

    /// <summary>Marks a stretch of a track, in its own frames, either way round, taking any other mark away.</summary>
    public void SetMark(TrackViewModel t, long a, long b)
    {
        foreach (var other in Tracks)
            if (!ReferenceEquals(other, t) && other.Mark is not null) other.SetMark(null);
        t.SetMark((Math.Min(a, b), Math.Max(a, b)));
    }

    public void ClearMark()
    {
        foreach (var t in Tracks)
            if (t.Mark is not null) t.SetMark(null);
    }

    /// <summary>A stretch being marked, or one end of it being moved: the end that stays put, in the track's frames.</summary>
    private sealed record MarkDragState(TrackViewModel Track, long Anchor);
    private MarkDragState? _markDrag;

    private long MinimumMarkFrames => Session.SecondsToFrames(TimelineEditor.MinimumSectionSeconds);

    /// <summary>A stretch of a track as the status bar says it: where it starts and ends on the timeline, and how long that is.</summary>
    private string Describe(TrackViewModel t, long start, long end)
    {
        double a = TimelineEditor.TimelineSecondsOfFrame(t.Model, start, Session);
        double b = TimelineEditor.TimelineSecondsOfFrame(t.Model, end, Session);
        return $"{b - a:0.00}s on {t.Name}, {a:0.00}s to {b:0.00}s";
    }

    /// <summary>
    /// A press that has become a drag, in MARK MODE: a new stretch, from where it was pressed —
    /// snapped to a section edge or the playhead nearby — to wherever the drag goes. The selected
    /// sections are let go, so the mark is the one thing the section commands act on.
    /// </summary>
    public void BeginMark(TrackViewModel t, double pressedSeconds, bool free)
    {
        long anchor = TimelineEditor.SnapStretchEnd(t.Model, pressedSeconds, SnapFor(free), Session, out _);
        _markDrag = new MarkDragState(t, anchor);
        SelectClip(null);
    }

    /// <summary>Grabs one end of the marked stretch to move it; the other end stays where it is.</summary>
    public void BeginMarkEdge(TrackViewModel t, bool startEnd)
    {
        if (t.Mark is not { } m) return;
        _markDrag = new MarkDragState(t, startEnd ? m.End : m.Start);
        SelectClip(null);
    }

    public void DragMarkTo(double seconds, bool free)
    {
        if (_markDrag is not { } d || !Tracks.Contains(d.Track)) return;
        var snap = SnapFor(free);
        long at = TimelineEditor.SnapStretchEnd(d.Track.Model, seconds, snap, Session, out var snapped);
        SnapLineSeconds = snapped;
        SetMark(d.Track, d.Anchor, at);
        var m = d.Track.Mark!.Value;
        Status = $"Marking {Describe(d.Track, m.Start, m.End)}{(snapped is null ? "" : snapped == snap.PlayheadSeconds ? " — on the playhead" : " — on an edge")}";
    }

    /// <summary>The drag let go: a stretch too short to be meant is taken away again.</summary>
    public void EndMarkDrag()
    {
        var d = _markDrag;
        _markDrag = null;
        SnapLineSeconds = null;
        if (d is null || !Tracks.Contains(d.Track) || d.Track.Mark is not { } m) return;
        if (m.End - m.Start < MinimumMarkFrames)
        {
            d.Track.SetMark(null);
            Status = "That is too short to mark. Drag further along the track.";
            return;
        }
        // An end a hair past a section's edge goes onto it: what the mark shows is what is acted on.
        var tidy = TimelineEditor.TidyStretch(d.Track.Model, m.Start, m.End, Session);
        if (tidy != m) SetMark(d.Track, tidy.Start, tidy.End);
        m = d.Track.Mark!.Value;
        Status = $"Marked {Describe(d.Track, m.Start, m.End)}. Ctrl+C copies it, Ctrl+X cuts it, Delete removes it, Ctrl+D repeats it.";
    }

    /// <summary>
    /// A click in MARK MODE: the playhead goes there, ready for Ctrl+V on that track. The mark
    /// stays. Quietly — a playhead move is not worth a status message (2026-10-28, see
    /// <see cref="WheelClick"/>).
    /// </summary>
    public void MarkModeClick(TrackViewModel t, double seconds) => SeekTo(seconds);

    /// <summary>A Shift+click in MARK MODE: marks from the playhead to there, on that track.</summary>
    public void MarkFromPlayhead(TrackViewModel t, double seconds, bool free)
    {
        long from = TimelineEditor.TrackFrameAt(t.Model, PositionSeconds, Session);
        // The mark runs from the playhead, so its far end must not snap back onto it.
        long to = TimelineEditor.SnapStretchEnd(t.Model, seconds, SnapFor(free) with { PlayheadSeconds = null }, Session, out _);
        if (Math.Abs(to - from) < MinimumMarkFrames)
        {
            Status = "That is where the playhead is. Shift+click further along to mark from the playhead to there.";
            return;
        }
        SelectClip(null);
        var tidy = TimelineEditor.TidyStretch(t.Model, Math.Min(from, to), Math.Max(from, to), Session);
        SetMark(t, tidy.Start, tidy.End);
        var m = t.Mark!.Value;
        Status = $"Marked {Describe(t, m.Start, m.End)}. Ctrl+C copies it, Ctrl+X cuts it, Delete removes it, Ctrl+D repeats it.";
    }

    /// <summary>Ctrl+C or Ctrl+X with a stretch marked: what is in it goes on the clipboard, gaps and all; a cut leaves the gap.</summary>
    private void CopyMark(TrackViewModel t, bool cut)
    {
        var (start, end) = t.Mark!.Value;
        var piece = TimelineEditor.CopyStretch(t.Model, start, end, Session);
        if (piece.Clips.Count == 0) { Status = $"There is nothing in the marked stretch to {(cut ? "cut" : "copy")}: it is all gap."; return; }

        Remember(piece, t);
        string what = Describe(t, start, end) + (piece.Clips.Count > 1 ? $" ({piece.Clips.Count} sections)" : "");
        if (!cut)
        {
            Status = $"Copied {what}. Click where it should go, on any track, then Ctrl+V.";
            return;
        }
        PushUndo($"{t.Name}: cut marked stretch");
        var result = TimelineEditor.ClearStretch(t.Model, start, end, Session);
        AfterClipEdit(t, result with { Message = $"Cut {what}. The gap is left as it is. Click where it should go, then Ctrl+V." });
    }

    /// <summary>Delete with a stretch marked: what is in it goes, leaving the gap. The mark stays on the gap.</summary>
    private bool ClearMarkedStretch(TrackViewModel t)
    {
        var (start, end) = t.Mark!.Value;
        if (TimelineEditor.CopyStretch(t.Model, start, end, Session).Clips.Count == 0)
        {
            Status = "There is nothing in the marked stretch to delete: it is all gap.";
            return false;
        }
        PushUndo($"{t.Name}: delete marked stretch");
        var result = TimelineEditor.ClearStretch(t.Model, start, end, Session);
        AfterClipEdit(t, result with { Message = $"Removed {Describe(t, start, end)}. The gap is left as it is." });
        return result.Changed;
    }

    /// <summary>
    /// Ctrl+D with a stretch marked: a copy straight after it, and the mark moves onto the copy, so
    /// pressing again adds another — as the repeat of a section becomes the selection.
    /// </summary>
    private void RepeatMark(TrackViewModel t)
    {
        var (start, end) = t.Mark!.Value;
        if (TimelineEditor.CopyStretch(t.Model, start, end, Session).Clips.Count == 0)
        {
            Status = "There is nothing in the marked stretch to repeat: it is all gap.";
            return;
        }
        PushUndo($"{t.Name}: repeat marked stretch");
        var result = TimelineEditor.RepeatStretch(t.Model, start, end, Session);
        AfterClipEdit(t, result);
        if (result.Span is { } span)
        {
            SetMark(t, span.Start, span.End);
            Status = $"Repeated it: {Describe(t, span.Start, span.End)}. The mark moved onto the repeat, so Ctrl+D again adds another.";
        }
    }

    // ---------------- tempo ramps (the owner, 2026-10-11) ----------------
    //
    // His words: "first click puts a dot indicating start of ramp, second click puts the end point,
    // and a yellow line connects them indicating up or down. Setting bpm should have my type it in.
    // Whatever the current bpm of the clip is will be filled in automatically at the start point of
    // the ramp. Then I'll type in the bpm for the end point." What a ramp does to the project lives
    // in Core (TempoRamps, RampEdgeDrag); this is the glue, one undo step per edit.

    /// <summary>
    /// While on, a click on a track places a tempo ramp's dots instead of selecting or dragging
    /// sections. Never on together with LOOP MODE, MARK MODE or WARP MODE: all four change what a
    /// press in a lane does.
    /// </summary>
    [ObservableProperty] private bool _rampMode;

    [RelayCommand]
    private void ToggleRampMode()
    {
        if (HeldUnderTheMouse()) return;
        RampMode = !RampMode;
    }

    partial void OnRampModeChanged(bool value)
    {
        if (value)
        {
            LoopMode = false;
            MarkMode = false;
            WarpMode = false;
            Status = "Ramp mode on: click a track where its tempo should start changing, then where the change should be complete, then type the tempo. Sections stay put while it is on (Ctrl+R turns it off).";
            return;
        }
        bool onlyStarted = _ramp is { End: null, Retype: null };
        string? finished = FinishRampEntry(applyIfValid: true);
        if (_rampDrag is not null) EndDrag();
        Status = onlyStarted ? "Ramp mode off — the ramp that was started was not placed."
               : finished is not null ? $"{finished} Ramp mode off."
               : "Ramp mode off: clicking and dragging sections works again.";
    }

    /// <param name="Raw">Where the first click really was, before it snapped — to snap it again as an end if the ramp is drawn right to left.</param>
    /// <param name="Prefill">What the box was filled in with. Left as it is, it means the exact tempo behind it, not that rounded number.</param>
    private sealed record RampDraftState(Guid TrackId, double Start, double FromBpm, double? End, int? Retype, double Raw = 0, string Prefill = "");

    private RampDraftState? _ramp;
    private RampEdgeDrag? _rampDrag;
    private TrackViewModel? _rampDragTrack;

    /// <summary>A ramp is being placed or retyped: a first dot down, or the box for its end tempo open.</summary>
    public bool RampPending => _ramp is not null;

    /// <summary>The box for a ramp's end tempo is open.</summary>
    public bool RampEntryOpen => _ramp is { End: not null } or { Retype: not null };

    /// <summary>
    /// A click on a track in ramp mode: the first puts the ramp's start dot down, at the tempo the
    /// track plays there; the second, on the same track, its end, and opens the box for the tempo
    /// to reach. True when it did something.
    /// </summary>
    public bool PlaceRampPoint(TrackViewModel t, double seconds, bool free)
    {
        if (HeldUnderTheMouse()) return false;
        if (t.Model.Bpm <= 0) { Status = $"{t.Name}'s tempo is unknown, so a ramp has no BPM to start from."; return false; }

        bool second = _ramp is { End: null, Retype: null } d0 && d0.TrackId == t.Id;
        // A ramp runs forward in time, so a second click before the first is the ramp's start, and
        // the first click its end: each is snapped for the end it will be. An end must not snap to
        // its own track's sections, which move as soon as the ramp changes the tempo.
        bool backwards = second && seconds < _ramp!.Start;
        double at = TempoRamps.SnapPoint(t.Model, seconds, isEnd: second && !backwards, except: -1, SnapFor(free), Session, out var snapped);
        SnapLineSeconds = snapped;

        if (!second)
        {
            if (TempoRamps.IndexInside(t.Model, at) >= 0)
            {
                Status = "That is inside a tempo ramp. Drag its dots to move it, click its end dot to change its tempo, or right-click it to remove it.";
                return false;
            }
            bool moved = _ramp is not null;
            ClearRampDraft();
            double from = TempoRamps.BpmAt(t.Model, at);
            _ramp = new RampDraftState(t.Id, at, from, null, null, Raw: seconds);
            ShowRampDraft(t);
            Status = (moved ? $"Started the ramp on {t.Name} instead. " : "")
                   + $"Ramp starts at {at:0.00}s at {from:0.0} BPM, the tempo {t.Name} is playing there. Now click where it should arrive.";
            return true;
        }

        double a = _ramp!.Start, b = at;
        if (Math.Abs(b - a) < TempoRamps.MinimumSeconds || Math.Abs(b - a) * PixelsPerSecond < 4)
        {
            Status = "Click further along — a ramp needs some length.";
            return false;
        }
        if (backwards)
        {
            a = at;
            b = TempoRamps.SnapPoint(t.Model, _ramp.Raw, isEnd: true, except: -1, SnapFor(free), Session, out var asEnd);
            SnapLineSeconds = snapped ?? asEnd;
            if (b - a < TempoRamps.MinimumSeconds) { Status = "Click further along — a ramp needs some length."; return false; }
        }
        var (lo, hi) = TempoRamps.RoomAround(t.Model, _ramp.Start);
        string clamped = b > hi || a < lo ? " It stops where the next ramp begins." : "";
        a = Math.Max(a, lo);
        b = Math.Min(b, hi);
        if (b - a < TempoRamps.MinimumSeconds) { Status = "There is no room for a ramp there: it would run into the next one."; return false; }

        double fromBpm = TempoRamps.BpmAt(t.Model, a);
        string prefill = fromBpm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        _ramp = new RampDraftState(t.Id, a, fromBpm, b, null, Prefill: prefill);
        t.RampBpmDraft = prefill;
        t.RampBoxSeconds = b;
        t.IsTypingRampBpm = true;
        ShowRampDraft(t);
        Status = $"Type the tempo {t.Name} should reach at {b:0.00}s, then press Enter (it starts at {fromBpm:0.0} BPM). Esc cancels.{clamped}";
        return true;
    }

    /// <summary>
    /// Enter in the box: places the new ramp, or changes the tempo an existing one reaches. A tempo
    /// it cannot reach leaves the box open and says why. True when the box closed.
    /// </summary>
    public bool CommitRampEntry(Guid trackId, string? typed)
    {
        if (_ramp is not { } d || d.TrackId != trackId || (d.End is null && d.Retype is null)) return false;     // a stale box
        var t = Tracks.FirstOrDefault(x => x.Id == trackId);
        if (t is null) { ClearRampDraft(); return false; }
        if (HeldUnderTheMouse()) return false;

        var (ok, speed, why) = TempoRamps.ParseBpm(t.Model, typed);
        if (!ok) { Status = why; return false; }
        // Left as it was filled in, the box means the exact tempo behind that rounded number: the
        // one the ramp already reaches, or for a new ramp the one it starts at. Taken literally, a
        // look at a ramp and a click away would move everything after it by the rounding.
        if ((typed ?? "").Trim() == d.Prefill)
            speed = d.Retype is int k && k < t.Model.Ramps.Count ? t.Model.Ramps[k].ToSpeed : TimelineEditor.TempoSpeedAt(t.Model, d.Start);

        EditResult result;
        if (d.Retype is int i)
        {
            if (i >= t.Model.Ramps.Count) { ClearRampDraft(); Status = "That tempo ramp is no longer there."; return true; }
            if (t.Model.Ramps[i].ToSpeed == speed)
            {
                ClearRampDraft();
                Status = $"Kept {t.Model.Bpm * speed:0.0} BPM.";
                return true;
            }
            PushUndo($"{t.Name}: tempo ramp's end");
            result = TempoRamps.SetEndSpeed(t.Model, i, speed, Session);
        }
        else
        {
            PushUndo($"{t.Name}: tempo ramp");
            result = TempoRamps.Add(t.Model, d.Start, d.End!.Value, speed, Session);
            if (!result.Changed) { Status = result.Message; return false; }
        }

        ClearRampDraft();
        Redraw(t);
        RecomputeLength();
        MarkDirty();
        EndGesture();
        SnapLineSeconds = null;
        Status = result.Message;
        return true;
    }

    /// <summary>Esc: drops the ramp being placed, or keeps the tempo a retyped one already had.</summary>
    public void CancelRamp()
    {
        if (_ramp is not { } d) return;
        var t = Tracks.FirstOrDefault(x => x.Id == d.TrackId);
        ClearRampDraft();
        Status = d.Retype is int i && t is not null && i < t.Model.Ramps.Count
            ? $"Kept {t.Model.Bpm * t.Model.Ramps[i].ToSpeed:0.0} BPM."
            : "Ramp cancelled.";
    }

    /// <summary>
    /// A click somewhere else while the box is open: what was typed is kept if it is a tempo the
    /// track can reach, and the ramp is cancelled if not. A first dot on its own is dropped. Returns
    /// the status it set, or null when there was nothing to finish.
    /// </summary>
    public string? FinishRampEntry(bool applyIfValid)
    {
        if (_ramp is not { } d) return null;
        var t = Tracks.FirstOrDefault(x => x.Id == d.TrackId);
        if (t is null || (d.End is null && d.Retype is null)) { ClearRampDraft(); return null; }
        if (applyIfValid && TempoRamps.ParseBpm(t.Model, t.RampBpmDraft).Ok && CommitRampEntry(d.TrackId, t.RampBpmDraft)) return Status;

        string draft = t.RampBpmDraft;
        CancelRamp();
        if (d.Retype is null) Status = $"Ramp cancelled: \"{draft}\" is not a tempo it can reach.";
        return Status;
    }

    /// <summary>Drops a ramp being placed without a word: the project is being replaced or rebuilt.</summary>
    public void EndRampEntry() => ClearRampDraft();

    /// <summary>A click on a ramp's end dot: opens the box with the tempo it reaches, to type another.</summary>
    public void BeginRetypeRamp(TrackViewModel t, int i)
    {
        if (HeldUnderTheMouse()) return;
        if (i < 0 || i >= t.Model.Ramps.Count) return;
        ClearRampDraft();
        var r = t.Model.Ramps[i];
        double to = t.Model.Bpm * r.ToSpeed;
        string prefill = to.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        _ramp = new RampDraftState(t.Id, r.StartSeconds, TempoRamps.BpmAt(t.Model, r.StartSeconds), r.EndSeconds, i, Prefill: prefill);
        t.RampBpmDraft = prefill;
        t.RampBoxSeconds = r.EndSeconds;
        t.IsTypingRampBpm = true;
        ShowRampDraft(t);
        Status = $"Type the tempo this ramp should reach, then press Enter. Esc keeps {to:0.0} BPM.";
    }

    /// <summary>Starts dragging one end of a ramp. One undo step for the whole drag.</summary>
    public void BeginRampDotDrag(TrackViewModel t, int i, bool end)
    {
        EndDrag();
        ClearRampDraft();
        if (i < 0 || i >= t.Model.Ramps.Count) return;
        PushUndo($"{t.Name}: move tempo ramp");
        _rampDrag = new RampEdgeDrag(Session, t.Model, i, end);
        _rampDragTrack = t;
    }

    public void DragRampDotTo(double seconds, bool free)
    {
        if (_rampDrag is null || _rampDragTrack is null) return;
        _rampDrag.DragTo(seconds, SnapFor(free));
        Redraw(_rampDragTrack);
        RecomputeLength();
        SnapLineSeconds = _rampDrag.SnapLineSeconds;
        var r = _rampDrag.Ramp;
        Status = $"{_rampDragTrack.Name}: ramp {r.StartSeconds:0.00}s → {r.EndSeconds:0.00}s{(_rampDrag.SnappedTo is { } on ? " — on " + on : "")}";
    }

    /// <summary>The lane menu's "Remove tempo ramp". Ctrl+Z puts it back.</summary>
    public void RemoveRamp(TrackViewModel t, int i)
    {
        if (HeldUnderTheMouse()) return;
        if (i < 0 || i >= t.Model.Ramps.Count) { Status = "That tempo ramp is no longer there."; return; }
        if (_ramp?.TrackId == t.Id) ClearRampDraft();
        PushUndo($"{t.Name}: remove tempo ramp");
        var result = TempoRamps.Remove(t.Model, i, Session);
        Redraw(t);
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
    }

    private void ShowRampDraft(TrackViewModel t)
    {
        if (_ramp is not { } d) return;
        t.RampDraft = (d.Start, d.FromBpm, d.End, d.Retype);
        t.NotifyRampsChanged();
    }

    private void ClearRampDraft()
    {
        var d = _ramp;
        _ramp = null;
        if (d is null) return;
        if (Tracks.FirstOrDefault(x => x.Id == d.TrackId) is { } t)
        {
            t.RampDraft = null;
            t.IsTypingRampBpm = false;
            t.NotifyRampsChanged();
        }
        SnapLineSeconds = null;
    }

    // ---------------- warp markers (the owner, 2026-10-18) ----------------
    //
    // His words: "you basically match the bpm as closely as possible for starters, then you flag the
    // beats that start to drift apart, and then you click warp to match them up." What a marker does
    // to the project lives in Core (WarpMarkers, WarpDrag); this is the glue, one undo step per press.

    /// <summary>
    /// While on, a press on a track puts a warp marker down there, or grabs the one under it, and a
    /// drag moves the beat it is on, instead of selecting or dragging sections. Never on together with
    /// LOOP MODE, RAMP MODE or MARK MODE: all four change what a press in a lane does.
    /// </summary>
    [ObservableProperty] private bool _warpMode;

    [RelayCommand]
    private void ToggleWarpMode()
    {
        if (HeldUnderTheMouse()) return;
        WarpMode = !WarpMode;
    }

    partial void OnWarpModeChanged(bool value)
    {
        if (value)
        {
            LoopMode = false;
            RampMode = false;
            MarkMode = false;
            Status = "Warp mode on: click a track on a beat that is still in time to pin it, then drag a beat that has drifted onto where it should be. The audio between two markers is evened out; nothing before the one on the left moves. Ctrl+W turns it off.";
            return;
        }
        if (_warpDrag is not null) EndDrag();
        _warpPress = null;
        SnapLineSeconds = null;
        Status = "Warp mode off: clicking and dragging sections works again.";
    }

    /// <summary>
    /// A press in warp mode that holds a marker: the one it was on, or the one it put down — and then
    /// the message that said so, which a release without moving leaves in the status bar.
    /// </summary>
    private sealed record WarpPressState(TrackViewModel Track, int Index, string? Placed);

    private WarpPressState? _warpPress;
    private WarpDrag? _warpDrag;

    /// <summary>
    /// A press on a track in warp mode. On a marker (within <see cref="Controls.WarpLayout.GrabPixels"/>)
    /// it holds that one, to drag. Anywhere else it puts a marker down there and holds that: it changes
    /// nothing that is heard, and a drag on from there moves the beat it is on. The place and the move
    /// are one undo step. Returns where the held marker's beat is heard, for the drag to count from,
    /// or null when nothing is held — the status bar then says why.
    /// </summary>
    public double? PressWarp(TrackViewModel t, double seconds)
    {
        if (HeldUnderTheMouse()) return null;
        _warpPress = null;

        int near = WarpMarkers.IndexNear(t.Model, seconds, Controls.WarpLayout.GrabPixels / Math.Max(0.01, PixelsPerSecond));
        if (near >= 0)
        {
            _warpPress = new WarpPressState(t, near, null);
            return WarpMarkers.TimelineSecondsOf(t.Model, near);
        }

        // Before the change, as every edit. A refused one leaves a step identical to the project,
        // which Ctrl+Z steps over (UndoStack.Undo), as a refused tempo ramp does.
        PushUndo($"{t.Name}: warp marker");
        var result = WarpMarkers.Add(t.Model, seconds, Session, out int index);
        Status = result.Message;
        if (!result.Changed) return null;

        _warpPress = new WarpPressState(t, index, result.Message);
        Redraw(t);                  // the engine is handed the same map — nothing moved — and the lane draws the marker
        MarkDirty();
        return WarpMarkers.TimelineSecondsOf(t.Model, index);
    }

    /// <summary>
    /// The held marker starts to move: the press has gone 4 px. One undo step for the whole drag of a
    /// marker that was already there; a marker this press put down is covered by the step it took.
    /// </summary>
    public void BeginWarpDrag()
    {
        if (_warpPress is not { } p || _warpDrag is not null) return;
        if (p.Index < 0 || p.Index >= p.Track.Model.Warps.Count) { _warpPress = null; return; }
        if (p.Placed is null) PushUndo($"{p.Track.Name}: move warp marker");
        _warpDrag = new WarpDrag(Session, p.Track.Model, p.Index);
    }

    /// <summary>Hears the held marker's beat at <paramref name="seconds"/>, snapped unless <paramref name="free"/>, and redraws the lane through the new warp.</summary>
    public void DragWarpTo(double seconds, bool free)
    {
        if (_warpDrag is null || _warpPress is not { } p) return;
        _warpDrag.DragTo(seconds, SnapFor(free));
        Redraw(p.Track);
        RecomputeLength();
        SnapLineSeconds = _warpDrag.SnapLineSeconds;
        Status = _warpDrag.Describe();
    }

    /// <summary>
    /// The press is let go. After a drag it is settled as any drag is (<see cref="EndDrag"/>). Without
    /// one, a marker the press put down stays where it is, changing nothing heard, and a press on a
    /// marker already there did nothing at all — not even an undo step.
    /// </summary>
    public void ReleaseWarp()
    {
        if (_warpPress is not { } p) return;
        if (_warpDrag is not null) { EndDrag(); return; }
        _warpPress = null;
        Status = p.Placed ?? $"{p.Track.Name}: drag a warp marker to move the beat it is on; right-click it to remove it.";
        EndGesture();
    }

    /// <summary>Drops a held marker without a word: the project is being replaced or rebuilt.</summary>
    public void EndWarpPress()
    {
        _warpPress = null;
        _warpDrag = null;
    }

    /// <summary>The lane menu's "Remove warp marker". Ctrl+Z puts it back.</summary>
    public void RemoveWarp(TrackViewModel t, int i)
    {
        if (HeldUnderTheMouse()) return;
        if (i < 0 || i >= t.Model.Warps.Count) { Status = "That warp marker is no longer there."; return; }
        PushUndo($"{t.Name}: remove warp marker");
        var result = WarpMarkers.Remove(t.Model, i, Session);
        Redraw(t);
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
    }

    // ---------------- dragging sections ----------------
    //
    // The window turns the pointer into timeline positions and target tracks; everything about
    // what that does to the project lives in Core (SectionMove, SectionTrim, LoopDrag), where the
    // test project can reach it. This is the glue: one undo step per gesture, and keeping the
    // lanes drawn from the model as it changes underneath them.

    private SectionMove? _move;
    private SectionTrim? _trim;
    private LoopDrag? _loopDrag;

    /// <summary>
    /// True while a section is being dragged. Removing a section then would leave the drag holding
    /// one that is no longer on the track, and its drop would clear what is under the ghost.
    /// </summary>
    public bool DragInProgress => _move is not null || _trim is not null || _loopDrag is not null || _group is not null || _rampDrag is not null || _markDrag is not null || _warpDrag is not null;
    private TrackViewModel? _dragHome;
    private Guid _dragClipId;

    private GroupMove? _group;
    private HashSet<Guid> _groupIds = new();

    /// <summary>True when the group being dragged is all on one track, so it may go onto another.</summary>
    public bool GroupCanChangeTrack => _group?.CanChangeTrack ?? false;

    /// <summary>
    /// Set by the window while the left button holds something on the timeline — a section, a
    /// box, a track's name — from the press, before any drag has started.
    /// </summary>
    public bool PointerHeld { get; set; }

    /// <summary>
    /// Refuses an edit while something is held under the mouse. A group drag puts the picture back
    /// before every pointer move, so an edit made meanwhile would be undone by the next one; and an
    /// undo would rebuild every row under a press that is about to become a drag.
    /// </summary>
    private bool HeldUnderTheMouse()
    {
        if (!DragInProgress && !PointerHeld) return false;
        Status = "Let go of the section first.";
        return true;
    }

    /// <summary>Where a drag is lined up against another section's edge or the playhead, for the guide line.</summary>
    [ObservableProperty] private double? _snapLineSeconds;

    /// <summary>
    /// How this pointer move snaps: off with Ctrl held, and to the playhead only while stopped
    /// (the owner, 2026-10-27) — playing, it is moving, and a section would jump as it swept past.
    /// </summary>
    private SnapSettings SnapFor(bool free) => new(!free, PixelsPerSecond, IsPlaying ? null : PositionSeconds);

    /// <summary>The track a section is currently on during a move.</summary>
    public TrackViewModel? MovingOn => _move is null ? null : Tracks.FirstOrDefault(t => ReferenceEquals(t.Model, _move.Current));

    public void BeginMove(ClipViewModel clip)
    {
        EndDrag();
        if (!clip.Track.Model.Clips.Contains(clip.Model)) { Status = "That section is no longer there."; return; }
        PushUndo($"{clip.Track.Name}: move section");
        _move = new SectionMove(Session, clip.Track.Model, clip.Model);
        _dragClipId = clip.Id;
    }

    /// <summary>
    /// Starts dragging every selected section, by the one grabbed (the owner, 2026-10-11). One undo
    /// step for the whole drag. False when there is only the one to drag: then it is a plain move.
    /// </summary>
    public bool BeginGroupMove(ClipViewModel grabbed)
    {
        EndDrag();
        var members = SelectedClips.Where(c => Tracks.Contains(c.Track) && c.TimelineLengthSeconds > 0
                                               && c.Track.Model.Clips.Contains(c.Model)).ToList();
        if (members.Count < 2 || !members.Contains(grabbed)) { BeginMove(grabbed); return false; }
        // A group puts the picture back on every pointer move, so a file still landing on one of its
        // tracks, or a reload, would be wiped by the next one.
        if (IsBusy) { Status = "Wait for that to finish, then move the sections."; return true; }

        PushUndo($"move {members.Count} sections");
        _group = new GroupMove(Session, members.Select(c => (c.Track.Model, c.Model)), grabbed.Model);
        _groupIds = members.Select(c => c.Id).ToHashSet();
        _dragClipId = grabbed.Id;
        return true;
    }

    /// <summary>Moves the group being dragged. A null target keeps a one-track group where it is.</summary>
    public void DragGroupTo(TrackViewModel? target, double proposedStart, bool free)
    {
        if (_group is null) return;
        _group.DragTo(target?.Model, proposedStart, SnapFor(free));
        foreach (var t in Tracks.Where(t => _group.Touched.Contains(t.Model)).ToList()) Redraw(t);
        SelectIds(_groupIds, _dragClipId);
        SnapLineSeconds = _group.SnapLineSeconds;

        var g = Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == _dragClipId);
        Status = $"{_group.Count} sections: the one you grabbed at {g?.TimelineStartSeconds ?? 0:0.00}s"
               + (_group.SnappedTo is { } s ? $" — on {s}" : "");
    }

    /// <summary>Selects exactly these, and makes one of them the one commands act on.</summary>
    private void SelectIds(IReadOnlySet<Guid> ids, Guid primary)
    {
        var all = Tracks.SelectMany(t => t.Clips).ToList();
        foreach (var c in all) c.IsSelected = ids.Contains(c.Id);
        SelectedClip = all.FirstOrDefault(c => c.Id == primary);
        foreach (var t in Tracks) t.NotifyClipsChanged();
    }

    /// <summary>What was selected, so a double-click can put back what its first click's release changed.</summary>
    public readonly record struct SelectionMemo(IReadOnlySet<Guid> Ids, Guid? Primary, Guid? Anchor);

    public SelectionMemo CaptureSelection() => new(SelectedClips.Select(c => c.Id).ToHashSet(), SelectedClip?.Id, _rangeAnchorId);

    public void RestoreSelection(SelectionMemo memo)
    {
        var all = Tracks.SelectMany(t => t.Clips).ToList();
        foreach (var c in all) c.IsSelected = memo.Ids.Contains(c.Id);
        SelectedClip = all.FirstOrDefault(c => c.Id == memo.Primary);
        _rangeAnchorId = memo.Anchor;
        foreach (var t in Tracks) t.NotifyClipsChanged();
    }

    /// <summary>Moves the section being dragged. A null target keeps it on the track it is on.</summary>
    public void DragMoveTo(TrackViewModel? target, double proposedStart, bool free)
    {
        if (_move is null) return;
        var from = MovingOn;
        var to = target ?? from;
        if (from is null || to is null) return;

        _move.DragTo(to.Model, proposedStart, SnapFor(free));
        Redraw(from);
        if (!ReferenceEquals(from, to)) Redraw(to);
        SelectById(_dragClipId);
        SnapLineSeconds = _move.SnapLineSeconds;

        double at = TimelineEditor.TimelineSecondsAt(to.Model, _move.Clip.TrackStartSeconds);
        Status = $"{to.Name}: section at {at:0.00}s{(_move.SnappedTo is { } s ? $" — on {s}" : "")}";
    }

    /// <summary>
    /// The menu's "Clear trim": uncovers the section's song as far as dragging each end outward
    /// could, as one undo step. See <see cref="SectionTrim.Clear"/> for what it used to do.
    /// </summary>
    public void ClearTrim(ClipViewModel clip)
    {
        if (HeldUnderTheMouse()) return;
        var track = clip.Track;
        PushUndo($"{track.Name}: clear trim");
        SectionTrim.Clear(Session, track.Model, clip.Model);
        Redraw(track);
        SelectById(clip.Id);
        RecomputeLength();
        MarkDirty();
        Status = $"{track.Name}: trim cleared, as far as the sections either side allow — the section is {SelectedClip?.LengthSeconds ?? 0:0.0}s.";
    }

    public void BeginTrim(ClipViewModel clip, bool start)
    {
        EndDrag();
        PushUndo($"{clip.Track.Name}: trim section");
        _trim = new SectionTrim(Session, clip.Track.Model, clip.Model, start);
        _dragHome = clip.Track;
        _dragClipId = clip.Id;
    }

    public void DragTrimTo(double proposedEdge, bool free)
    {
        if (_trim is null || _dragHome is null) return;
        _trim.DragTo(proposedEdge, SnapFor(free));
        Redraw(_dragHome);
        SelectById(_dragClipId);
        SnapLineSeconds = _trim.SnapLineSeconds;
        Status = $"{_dragHome.Name}: section {SelectedClip?.LengthSeconds ?? 0:0.0}s{(_trim.SnappedTo is { } s ? $" — on {s}" : "")}";
    }

    /// <summary>
    /// Whether dragging this end of this section in loop mode repeats it. The edge between two
    /// repeats of an existing loop does not — it is inside the loop — so that is a plain move.
    /// </summary>
    public bool CanLoopFrom(ClipViewModel clip, bool left)
        => LoopRun.Of(clip.Track.Model, clip.Model, Session).IsOuterEdge(clip.Model, left);

    public void BeginLoop(ClipViewModel clip, bool left)
    {
        EndDrag();
        PushUndo($"{clip.Track.Name}: loop section");
        _loopDrag = new LoopDrag(Session, clip.Track.Model, clip.Model, left);
        _dragHome = clip.Track;
        _dragClipId = _loopDrag.Base.Id;
    }

    public void DragLoopTo(double proposedEdge, bool free)
    {
        if (_loopDrag is null || _dragHome is null) return;
        var result = _loopDrag.DragTo(proposedEdge, wholeRepeats: !free);
        Redraw(_dragHome);
        SelectById(_dragClipId);
        Status = $"{_dragHome.Name}: {result.Message}";
    }

    /// <summary>Ends whichever drag is running and settles it.</summary>
    public void EndDrag()
    {
        if (_move is not null)
        {
            var origin = Tracks.FirstOrDefault(t => ReferenceEquals(t.Model, _move.Origin));
            var result = _move.Commit();
            var home = MovingOn;
            if (origin is not null) Redraw(origin);
            if (home is not null)
            {
                Redraw(home);
                SelectedTrack = home;
            }
            SelectById(_dragClipId);
            Status = result.Message;
        }
        else if (_group is not null)
        {
            var result = _group.Commit();
            foreach (var t in Tracks.Where(t => _group.Touched.Contains(t.Model)).ToList()) Redraw(t);
            var grabbed = Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == _dragClipId);
            if (grabbed is not null) SelectedTrack = grabbed.Track;
            SelectIds(_groupIds, _dragClipId);
            Status = result.Message;
        }
        else if (_trim is not null && _dragHome is not null)
        {
            Status = $"{_dragHome.Name}: section is {SelectedClip?.LengthSeconds ?? 0:0.0}s.";
        }
        else if (_loopDrag is not null && _dragHome is not null)
        {
            Status = _loopDrag.Repeats == 0 && !_loopDrag.Partial
                ? $"{_dragHome.Name}: loop left as the one section."
                : $"{_dragHome.Name}: looped {_loopDrag.Repeats + 1}×{(_loopDrag.Partial ? " and a part" : "")}. Each repeat is its own section now.";
        }
        else if (_rampDrag is not null)
        {
            Status = _rampDrag.Finish().Message;
            if (_rampDragTrack is not null) Redraw(_rampDragTrack);
        }

        bool warped = false;
        if (_warpDrag is not null)
        {
            // A marker dragged back to where it was is unmoved again. One this press put down is
            // still there, as a click would have left it; one already there is just as it was, and
            // the undo step taken for its drag is identical to the project, so Ctrl+Z steps over it.
            var result = _warpDrag.Finish();
            var placed = _warpPress?.Placed;
            Status = result.Changed || placed is null ? result.Message : placed;
            warped = result.Changed || placed is not null;
            if (_warpPress is { } p) Redraw(p.Track);
        }

        bool changed = _move is not null || _trim is not null || _loopDrag is not null || _group is not null || _rampDrag is not null || warped;
        _move = null;
        _trim = null;
        _loopDrag = null;
        _group = null;
        _rampDrag = null;
        _rampDragTrack = null;
        _warpDrag = null;
        _warpPress = null;
        _groupIds = new();
        _dragHome = null;
        SnapLineSeconds = null;
        EndGesture();
        if (changed)
        {
            RecomputeLength();
            MarkDirty();
        }
    }

    /// <summary>Pushes a track to the engine and redraws it from the model.</summary>
    private void Redraw(TrackViewModel track)
    {
        Session.Apply(track.Model);
        track.RefreshFromModel();
        track.RebuildClips();
    }

    private void SelectById(Guid id)
        => SelectClip(Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == id));

    /// <summary>The first file a track needs that is not loaded, for the "missing" message.</summary>
    private string MissingFileOf(TrackModel track)
        => ProjectSession.SourcePathsOf(track).FirstOrDefault(p => Session.AudioFor(new ClipModel { SourcePath = p }) is null)
           ?? track.SourcePath;

    /// <summary>
    /// Find missing file (the owner, 2026-10-28): points the project at a song that moved somewhere the
    /// open could not find it — a box to pick the file, then <see cref="RelinkAsync"/>.
    /// </summary>
    public async Task FindMissingFileAsync(TrackViewModel track)
    {
        if (_session is null || !Tracks.Contains(track)) return;
        string? missing = ProjectSession.SourcePathsOf(track.Model).FirstOrDefault(p => Session.AudioFor(new ClipModel { SourcePath = p }) is null);
        if (missing is null) { Status = $"{track.Name}: every file it uses is where the project says."; return; }
        if (!_interactive) { Status = "A scripted run shows no dialogs."; return; }

        var dlg = new OpenFileDialog
        {
            Title = $"Find {Path.GetFileName(missing)}",
            Filter = "Audio files|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.wma;*.ogg;*.opus;*.aiff;*.aif|All files|*.*",
            FileName = Path.GetFileName(missing),
            InitialDirectory = _projectPath is null ? "" : Path.GetDirectoryName(_projectPath) ?? "",
        };
        if (dlg.ShowDialog() != true) return;
        await RelinkAsync(missing, dlg.FileName);
    }

    /// <summary>
    /// Points every track and section that read from <paramref name="from"/> at <paramref name="to"/>,
    /// on every tab, loads it, and brings the rows back to life. One undo step.
    /// </summary>
    public async Task RelinkAsync(string from, string to)
    {
        if (_session is null) return;
        if (!File.Exists(to)) { Status = $"There is no file at {to}."; return; }
        PushUndo("find missing file");
        int changed = SourceRelinker.Relink(Session.Project, from, to);
        if (changed == 0) { Status = $"Nothing in this project reads from {Path.GetFileName(from)}."; return; }

        IsBusy = true;
        try
        {
            foreach (var model in Session.Project.AllTracks.Where(t => ProjectSession.SourcePathsOf(t).Contains(to, StringComparer.OrdinalIgnoreCase)).ToList())
                await Session.LoadAudioAsync(model, default, wireVoice: Session.Project.Tracks.Contains(model));
            foreach (var vm in Tracks)
                if (Session.HasAllAudio(vm.Model)) vm.NotifyAudioLoaded();
            Session.ApplyAll();
            RecomputeLength();
            MarkDirty();
            Status = $"Found {Path.GetFileName(to)}: {changed} place{(changed == 1 ? "" : "s")} now read from it. Save keeps it.";
        }
        catch (Exception ex) { Status = $"Could not load {Path.GetFileName(to)}: {ex.Message}"; }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Records the project state before a gesture. Continuous gestures — a knob drag, a clip drag —
    /// coalesce into one step: pass the same <paramref name="coalesceKey"/> for every event of the
    /// gesture and only the first takes a snapshot.
    /// </summary>
    public void PushUndo(string label, string? coalesceKey = null)
    {
        if (_session is null || _oneUndoStep) return;
        if (coalesceKey is not null && coalesceKey == _lastCoalesceKey) return;

        _lastCoalesceKey = coalesceKey;
        _undo.Push(Session.Project, label);
    }

    /// <summary>
    /// An undo step that reaches beyond the open tab (2026-10-27): onto the history of
    /// <paramref name="onTab"/>, touching <paramref name="touched"/> tabs, and the tab row itself
    /// when <paramref name="order"/>. See <see cref="UndoStack.Push"/>.
    /// </summary>
    private void PushUndoAcrossTabs(Guid onTab, string label, IEnumerable<Guid> touched, bool order)
    {
        if (_session is null) return;
        _lastCoalesceKey = null;
        HistoryOf(onTab).Push(Session.Project, label, touched, order);
    }

    /// <summary>Ends a gesture, so the next one of the same kind starts a fresh undo step.</summary>
    public void EndGesture() => _lastCoalesceKey = null;

    private bool _oneUndoStep;

    /// <summary>
    /// Runs a command that turns several knobs as one undo step. Each knob snapshots itself before
    /// it moves, so until 2026-10-03 Reset left six steps behind and Match key two: one Ctrl+Z put
    /// back only the last knob touched, and undoing Match key left LINK off.
    /// </summary>
    private void AsOneUndoStep(string label, Action change)
    {
        PushUndo(label);
        _oneUndoStep = true;
        try { change(); }
        finally { _oneUndoStep = false; }
        EndGesture();
    }

    private string? _lastCoalesceKey;

    /// <summary>Builds a track view-model wired to undo, so knob moves are undoable like everything else.</summary>
    private TrackViewModel NewTrackViewModel(TrackModel model)
        => new(Session, model, MarkDirty, (label, key) => PushUndo(label, key));

    // ---------------- plumbing ----------------

    partial void OnMasterGainChanged(double value)
    {
        if (_session is null) return;
        Session.Graph.MasterGain = value;
        Session.Project.MasterGain = value;
        MarkDirty();
    }

    partial void OnProjectBpmChanged(double value)
    {
        // NaN or infinity here would propagate into the ruler's tick loop, where the loop bound
        // never terminates and the window hangs for good.
        if (!double.IsFinite(value) || value < 0)
        {
            Status = "That tempo is not a number.";
            ProjectBpm = 0;
            return;
        }
        if (value > 400) { ProjectBpm = 400; return; }

        if (_session is null || _switchingTab) return;
        Session.Project.ProjectBpm = value;
        MarkDirty();
    }

    // ---------------- tabs (the owner, 2026-10-27: "like an excel workbook", each its own arrangement) ----------------

    /// <summary>The tabs in the row above the tracks, in the project's order.</summary>
    public ObservableCollection<TabViewModel> Tabs { get; } = new();

    [ObservableProperty] private TabViewModel? _currentTab;

    /// <summary>Each tab has its own history, so the Ctrl+Z hint follows the tab (2026-10-29).</summary>
    partial void OnCurrentTabChanged(TabViewModel? value)
    {
        if (_session is not null) UpdateTitle();
    }

    /// <summary>Where the playhead was on each tab, so switching back lands where he left (not saved).</summary>
    private readonly Dictionary<Guid, double> _tabPositions = new();

    /// <summary>True while a switch fills PROJECT BPM and the loop from the tab opened: that is not an edit.</summary>
    private bool _switchingTab;

    /// <summary>Rebuilds the tab row from the project; the open tab is the project's.</summary>
    private void RebuildTabs()
    {
        if (_session is null) return;
        Tabs.Clear();
        var open = Session.Project.CurrentTab;
        foreach (var tab in Session.Project.Tabs)
            Tabs.Add(new TabViewModel(tab) { IsCurrent = ReferenceEquals(tab, open) });
        CurrentTab = Tabs.FirstOrDefault(t => t.IsCurrent);
    }

    private void RefreshTabs()
    {
        foreach (var t in Tabs) t.RefreshFromModel();
    }

    /// <summary>
    /// Opens a tab: the tracks on screen, in the engine and in a render become that tab's. Playback
    /// stops; the playhead goes where it last was on that tab. Not an undo step.
    /// </summary>
    public async Task SwitchToTabAsync(TabViewModel tab)
    {
        if (_session is null || !Tabs.Contains(tab) || tab.IsCurrent) return;
        if (HeldUnderTheMouse()) return;
        if (IsBusy) { Status = "Wait for that to finish, then switch tabs."; return; }
        CommitOpenRenames();
        CommitOpenTabRenames();
        EndRampEntry();
        EndWarpPress();
        ClearMark();
        int index = Session.Project.Tabs.IndexOf(tab.Model);
        if (index < 0) return;

        _tabPositions[Session.Project.CurrentTab.Id] = PositionSeconds;
        IsBusy = true;
        _switchingTab = true;
        try
        {
            await Session.SwitchTabAsync(index);
            IsPlaying = false;
            Tracks.Clear();
            foreach (var m in Session.Project.Tracks)
            {
                var vm = NewTrackViewModel(m);
                if (Session.HasAllAudio(m)) vm.NotifyAudioLoaded();
                else vm.LoadError = $"Missing: {MissingFileOf(m)}";
                Tracks.Add(vm);
            }
            foreach (var t in Tabs) t.IsCurrent = ReferenceEquals(t, tab);
            CurrentTab = tab;
            ProjectBpm = Session.Project.ProjectBpm;
            LoopStart = Session.Project.LoopStartSeconds;
            LoopEnd = Session.Project.LoopEndSeconds;
            SelectClip(null);
            SelectedTrack = Tracks.FirstOrDefault();
            RecomputeLength();
            SeekTo(_tabPositions.TryGetValue(tab.Id, out double at) ? at : 0);
        }
        finally
        {
            _switchingTab = false;
            IsBusy = false;
        }
        int n = Tracks.Count;
        Status = $"Tab {tab.Name}: {(n == 0 ? "nothing on it yet" : n == 1 ? "1 track" : $"{n} tracks")}. Only this tab plays and renders.";
    }

    /// <summary>Ctrl+Tab and Ctrl+Shift+Tab: the next tab along, or the one before, round the end.</summary>
    [RelayCommand]
    private async Task NextTabAsync() => await StepTabAsync(+1);

    [RelayCommand]
    private async Task PreviousTabAsync() => await StepTabAsync(-1);

    private async Task StepTabAsync(int step)
    {
        if (Tabs.Count < 2 || CurrentTab is null) return;
        int i = (Tabs.IndexOf(CurrentTab) + step + Tabs.Count) % Tabs.Count;
        await SwitchToTabAsync(Tabs[i]);
    }

    /// <summary>
    /// The + at the end of the tab row: a new, empty tab, opened. Not an undo step: Ctrl+Z on the
    /// new tab must never take the tab away with whatever has been put on it since — Remove tab on
    /// its menu does that, and is itself undone from the tab landed on.
    /// </summary>
    [RelayCommand]
    private async Task AddTabAsync()
    {
        if (_session is null || HeldUnderTheMouse()) return;
        if (IsBusy) { Status = "Wait for that to finish, then add a tab."; return; }
        CommitOpenRenames();
        CommitOpenTabRenames();
        var tab = Session.AddTab();
        var vm = new TabViewModel(tab);
        Tabs.Add(vm);
        MarkDirty();
        await SwitchToTabAsync(vm);
        Status = $"Added tab {tab.Name}, empty. Paste or drag sections onto it, or send a track here with Move to tab. Right-click the tab to rename or remove it.";
    }

    /// <summary>
    /// Takes a tab away with its tracks: the tab's right-click menu. Undone from the tab he lands
    /// on, it comes back. The only tab stays.
    /// </summary>
    public async Task RemoveTabAsync(TabViewModel tab)
    {
        if (_session is null || !Tabs.Contains(tab) || HeldUnderTheMouse()) return;
        if (IsBusy) { Status = "Wait for that to finish, then remove the tab."; return; }
        if (Tabs.Count <= 1) { Status = "The only tab stays. Make another tab first, or remove this one's tracks."; return; }
        CommitOpenRenames();
        CommitOpenTabRenames();
        int index = Tabs.IndexOf(tab);
        var landing = tab.IsCurrent ? Tabs[index == 0 ? 1 : index - 1] : CurrentTab!;
        PushUndoAcrossTabs(landing.Id, $"remove tab {tab.Name}", new[] { tab.Id }, order: true);
        if (tab.IsCurrent) await SwitchToTabAsync(landing);
        var result = await Session.RemoveTabAsync(Session.Project.Tabs.IndexOf(tab.Model));
        if (!result.Changed) { Status = result.Message; return; }
        Tabs.Remove(tab);
        _tabPositions.Remove(tab.Id);
        MarkDirty();
        Status = result.Message;
    }

    /// <summary>Moves a tab one place along the row. One undo step, on that tab.</summary>
    public void MoveTab(TabViewModel tab, int step)
    {
        if (_session is null || !Tabs.Contains(tab) || HeldUnderTheMouse()) return;
        int from = Session.Project.Tabs.IndexOf(tab.Model), to = from + step;
        if (to < 0 || to >= Tabs.Count) { Status = $"{tab.Name} is already at the {(step < 0 ? "left" : "right")} end."; return; }
        PushUndoAcrossTabs(Session.Project.CurrentTab.Id, $"move tab {tab.Name}", Array.Empty<Guid>(), order: true);
        var result = Session.MoveTab(from, to);
        if (!result.Changed) { Status = result.Message; return; }
        Tabs.Move(from, to);
        MarkDirty();
        Status = result.Message;
    }

    /// <summary>
    /// Sends a track from the open tab to another: the strip menu's Move to tab. Undone from this
    /// tab, it comes back, and whatever was done on the other tab since stays.
    /// </summary>
    public void MoveTrackToTab(TrackViewModel track, TabViewModel tab)
    {
        if (_session is null || !Tracks.Contains(track) || !Tabs.Contains(tab)) return;
        if (HeldUnderTheMouse()) return;
        if (IsBusy) { Status = "Wait for that to finish, then move the track."; return; }
        if (tab.IsCurrent) { Status = $"{track.Name} is on this tab already."; return; }
        CommitOpenRenames();
        PushUndoAcrossTabs(Session.Project.CurrentTab.Id, $"move {track.Name} to tab {tab.Name}",
                           new[] { Session.Project.CurrentTab.Id, tab.Id }, order: false);
        var result = Session.MoveTrackToTab(track.Model, Session.Project.Tabs.IndexOf(tab.Model));
        if (!result.Changed) { Status = result.Message; return; }
        bool wasSelected = ReferenceEquals(SelectedTrack, track);
        Tracks.Remove(track);
        if (wasSelected) { SelectClip(null); SelectedTrack = Tracks.FirstOrDefault(); }
        RefreshTabs();
        RecomputeLength();
        MarkDirty();
        Status = result.Message;
    }

    // ---- renaming a tab: as a track, a draft in a box, kept on Enter or a click elsewhere ----

    public bool BeginTabRename(TabViewModel tab)
    {
        if (_session is null || !Tabs.Contains(tab)) return false;
        if (tab.IsRenaming) return true;
        if (IsBusy) { Status = "Wait for that to finish, then rename the tab."; return false; }
        CommitOpenRenames();
        CommitOpenTabRenames();
        tab.RenameDraft = tab.Name;
        tab.IsRenaming = true;
        Status = $"Type a new name for tab {tab.Name}, then press Enter. Esc keeps the old one.";
        return true;
    }

    public bool CommitTabRename(Guid tabId, string? typed)
    {
        var tab = Tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null || !tab.IsRenaming) return false;
        tab.IsRenaming = false;
        string? name = ProjectSession.CleanTrackName(typed);
        if (name is null || name == tab.Model.Name)
        {
            Status = name is null ? $"A tab needs a name — kept \"{tab.Name}\"." : $"Kept the name \"{tab.Name}\".";
            return false;
        }
        // On the open tab's history: the row of names is in sight from every tab.
        PushUndoAcrossTabs(Session.Project.CurrentTab.Id, $"rename tab {tab.Name}", new[] { tab.Id }, order: false);
        string old = tab.Model.Name;
        tab.Model.Name = name;
        tab.RefreshFromModel();
        MarkDirty();
        Status = $"Renamed tab \"{old}\" to \"{name}\".";
        return true;
    }

    public void CancelTabRename(Guid tabId)
    {
        var tab = Tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null || !tab.IsRenaming) return;
        tab.IsRenaming = false;
        Status = $"Name left as \"{tab.Name}\".";
    }

    public void CommitOpenTabRenames()
    {
        foreach (var t in Tabs.Where(t => t.IsRenaming).ToList()) CommitTabRename(t.Id, t.RenameDraft);
    }

    partial void OnPixelsPerSecondChanged(double value) => NotifyViewportChanged();
    partial void OnTotalSecondsChanged(double value) => NotifyViewportChanged();
    partial void OnLaneWidthPxChanged(double value) => NotifyViewportChanged();

    partial void OnScrollSecondsChanged(double value)
    {
        double max = MaxScrollSeconds;
        if (value < 0) ScrollSeconds = 0;
        else if (value > max) ScrollSeconds = max;
    }

    private void NotifyViewportChanged()
    {
        OnPropertyChanged(nameof(TimelineWidth));
        OnPropertyChanged(nameof(ViewportSeconds));
        OnPropertyChanged(nameof(MaxScrollSeconds));
        if (ScrollSeconds > MaxScrollSeconds) ScrollSeconds = MaxScrollSeconds;
    }

    // ---------------- which tracks are selected (the owner, 2026-10-28: "must be able to select multiple tracks") ----------------

    /// <summary>
    /// Where a Shift+click on a strip measures from: the track last selected by a plain click, a
    /// Ctrl+click or a press on one of its buttons. Kept by id, because the rows are rebuilt after
    /// every edit. <see cref="SelectedTrack"/> is a different thing — the track commands act on
    /// and Ctrl+V pastes to — which a Shift+click moves to the track just clicked while the anchor
    /// stays put.
    /// </summary>
    private Guid? _trackAnchorId;

    /// <summary>True while <see cref="SelectedTrack"/> moves within a selection rather than replacing it.</summary>
    private bool _keepingTrackSelection;

    /// <summary>
    /// Setting <see cref="SelectedTrack"/> is a plain click: that track alone is selected and the
    /// rest are let go — every lane press, undo and tab switch goes through here. The other ways in
    /// (<see cref="ToggleTrackSelection"/>, <see cref="SelectTrackRange"/>, <see cref="MakeTrackPrimary"/>)
    /// keep the rest and only move which track commands act on.
    /// </summary>
    partial void OnSelectedTrackChanged(TrackViewModel? oldValue, TrackViewModel? newValue)
    {
        if (!_keepingTrackSelection)
        {
            foreach (var t in Tracks)
                if (t.IsSelected && !ReferenceEquals(t, newValue)) t.IsSelected = false;
            if (oldValue is not null) oldValue.IsSelected = false;        // a track already gone from the rows
            _trackAnchorId = newValue?.Id;
        }
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>
    /// A plain press on a strip's background or in a lane: that track alone, whatever was selected.
    /// Setting <see cref="SelectedTrack"/> would do it — except when the track pressed is already
    /// the one commands act on, where the set is a no-op and the rest of a multi-selection stayed
    /// (caught by `--gesturetest`, 2026-10-29).
    /// </summary>
    public void SelectTrackAlone(TrackViewModel track)
    {
        if (!ReferenceEquals(SelectedTrack, track)) { SelectedTrack = track; return; }
        foreach (var t in Tracks)
            if (t.IsSelected && !ReferenceEquals(t, track)) t.IsSelected = false;
        _trackAnchorId = track.Id;
    }

    /// <summary>Every selected track, in the order on screen. Usually one; Ctrl+click and Shift+click on the strips make more.</summary>
    public IReadOnlyList<TrackViewModel> SelectedTracks => Tracks.Where(t => t.IsSelected).ToList();

    private void SetPrimaryKeepingSelection(TrackViewModel? track)
    {
        _keepingTrackSelection = true;
        try { SelectedTrack = track; }
        finally { _keepingTrackSelection = false; }
    }

    /// <summary>
    /// A press on one of a track's buttons or knobs, or a right-click on its strip: the track
    /// becomes the one commands act on. A selection it is part of is kept, so Match key and Match
    /// BPM's menu can act on the lot; a track outside the selection is selected alone.
    /// </summary>
    public void MakeTrackPrimary(TrackViewModel track)
    {
        if (!track.IsSelected) { SelectedTrack = track; return; }
        SetPrimaryKeepingSelection(track);
        _trackAnchorId = track.Id;
    }

    /// <summary>
    /// Ctrl+click on a strip: flips that track in or out of the selection, leaving the rest as they
    /// are. The track just added becomes the one commands act on and the anchor; taking that one
    /// out hands both to another selected track, or to none.
    /// </summary>
    public void ToggleTrackSelection(TrackViewModel track)
    {
        if (track.IsSelected)
        {
            track.IsSelected = false;
            if (ReferenceEquals(SelectedTrack, track))
            {
                var next = SelectedTracks.LastOrDefault();
                SetPrimaryKeepingSelection(next);
                _trackAnchorId = next?.Id;
            }
        }
        else
        {
            track.IsSelected = true;
            SetPrimaryKeepingSelection(track);
            _trackAnchorId = track.Id;
        }
        ReportTrackSelection();
    }

    /// <summary>
    /// Shift+click on a strip: selects every track from the anchor to this one, in the order on
    /// screen. The anchor stays where it was, so a further Shift+click measures from the same
    /// place; the track just clicked becomes the one commands act on. With nothing to measure from
    /// it is a plain click.
    /// </summary>
    public void SelectTrackRange(TrackViewModel target)
    {
        var anchor = Tracks.FirstOrDefault(t => t.Id == _trackAnchorId)
                     ?? (SelectedTrack is { } s && Tracks.Contains(s) ? s : null);
        if (anchor is null || !Tracks.Contains(target)) { SelectedTrack = target; return; }

        int a = Tracks.IndexOf(anchor), b = Tracks.IndexOf(target);
        int first = Math.Min(a, b), last = Math.Max(a, b);
        for (int i = 0; i < Tracks.Count; i++) Tracks[i].IsSelected = i >= first && i <= last;
        SetPrimaryKeepingSelection(target);
        ReportTrackSelection();
    }

    /// <summary>Two or more tracks selected: say which, and what the selection is for.</summary>
    private void ReportTrackSelection()
    {
        var selected = SelectedTracks;
        if (selected.Count < 2) return;
        Status = $"{selected.Count} tracks selected: {string.Join(", ", selected.Select(t => t.Name))}. "
               + "Right-click Match BPM to match them to their average tempo; Match key on one shifts the others to its key.";
    }

    public void RecomputeLength()
    {
        double max = 0;
        foreach (var t in Tracks)
            max = Math.Max(max, t.TimelineEndSeconds);
        TotalSeconds = max;
    }

    private void MarkDirty()
    {
        _dirty = true;
        UpdateTitle();
        RecomputeLength();
        if (AutosaveEnabled && _projectPath is not null) { _autosave.Stop(); _autosave.Start(); }   // two seconds after the last edit
    }

    private void UpdateTitle()
    {
        string name = _projectPath is null ? "Untitled" : Path.GetFileNameWithoutExtension(_projectPath);
        WindowTitle = $"Benchmix — {name}{(_dirty ? " *" : "")}";
        // Every edit ends here (MarkDirty), as does an undo, a redo, New, Open and Save: the hint is always current.
        UndoHint = _session is not null && _undo.NextUndoLabel is { } next ? $"Ctrl+Z: {next}" : "";
    }

    private bool ConfirmDiscard()
    {
        if (!_dirty || !_interactive) return true;
        if (AutosaveEnabled && _projectPath is not null && Autosave()) return true;   // nothing to discard: the file has it
        var r = MessageBox.Show("This project has unsaved changes. Discard them?", "Benchmix",
                                MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        return r == MessageBoxResult.OK;
    }

    public bool CanClose() => ConfirmDiscard();

    public void Dispose()
    {
        _tick.Stop();
        _autosave.Stop();
        _session?.Dispose();
    }
}
