using System.Globalization;
using System.Text.RegularExpressions;
using Benchmix.Core;
using Benchmix.Core.Model;
using Benchmix.Core.Persistence;
using Benchmix.Engine.Audio;

namespace Benchmix.Mobile;

/// <summary>What the phone's sound output can tell the editor, and the one thing it is asked to do.</summary>
public interface IPhoneOutput
{
    /// <summary>
    /// How far what is heard runs behind what the engine has handed over, in seconds. The desktop's
    /// output holds 30 ms and the difference is ignored there; a phone holds several times that.
    /// </summary>
    double LatencySeconds { get; }

    /// <summary>Throws away sound handed over but not yet played, so a pause is heard at once.</summary>
    void DropQueued();

    /// <summary>How many times the output has run dry since it opened: each one is a gap someone would hear.</summary>
    int Underruns { get; }
}

/// <summary>One clip as the timeline draws it and as a touch finds it.</summary>
public sealed record ClipVisual(
    Guid Id, int TrackIndex, double StartSeconds, double EndSeconds, long SourceStartFrame, long LengthFrames,
    AudioClip? Audio, bool Selected, bool Muted, double CrossfadeSeconds, CensorKind Censor = CensorKind.None);

/// <summary>
/// The two ends a loop is dragged by (milestone 3): the outer ends of the run of repeats the one
/// selected clip belongs to — the start of its first clip and the end of its last — on one track.
/// A clip on its own is a run of one.
/// </summary>
public sealed record LoopEnds(int TrackIndex, Guid FirstId, double StartSeconds, Guid LastId, double EndSeconds);

/// <summary>One track as its lane shows it: its name, its M and S, and whether it can be heard.</summary>
public sealed record TrackVisual(int Index, string Name, bool Muted, bool Soloed, bool Heard);

/// <summary>
/// The phone's editor (2026-12-02): one project, what is selected in it, the undo history, and when
/// to save. It is the phone's counterpart of the desktop window's view-model and, like it, changes
/// the project only through <see cref="TimelineEditor"/>, <see cref="SectionMove"/> and the rest of
/// Benchmix.Core. Nothing here places a clip, cuts one or decides what a join is: that is the
/// desktop's code, used as it is, so the rules are the desktop's — nothing ripples, a clip dropped
/// on another trims what it covers, and a split left alone changes no sample.
///
/// <para>
/// It has no screen and no Android in it. The app's view hands it touches through
/// <see cref="TimelineGestures"/>; the tests hand it the same.
/// </para>
/// </summary>
public sealed class PhoneEditor : IDisposable
{
    /// <summary>How long after the last edit the project is written, as on the desktop.</summary>
    public static readonly TimeSpan AutosaveAfter = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many tracks a phone project has (2026-12-05, milestone 2): the song's, and one to drag
    /// clips out onto. His words, 2026-12-02: "I need two audio tracks so I can easily drag splices
    /// out of the main track for experimentation".
    /// </summary>
    public const int TrackLanes = 2;

    private readonly UndoStack _undo = new();
    private readonly HashSet<Guid> _selected = new();
    private SectionMove? _move;
    private GroupMove? _group;
    private Guid _moveClipId;
    private SectionTrim? _trim;
    private TrackModel? _trimTrack;
    private LoopDrag? _loop;
    private TrackModel? _loopTrack;
    private int _loopRepeatsShown;
    private bool _selectMode, _loopMode;

    // What Copy and Cut hold (milestone 3): one clip as a piece, with the track it came off, or
    // several as a group. Never both. Kept for as long as the project is open.
    private Piece? _clipboard;
    private TrackModel? _clipboardFrom;
    private SectionGroup? _clipboardGroup;
    private DateTime _lastEditUtc;
    private bool _disposed;

    private PhoneEditor(ProjectSession session, string projectPath)
    {
        Session = session;
        ProjectPath = projectPath;
    }

    public ProjectSession Session { get; }

    /// <summary>The project's own file. Every save, timed or not, goes here.</summary>
    public string ProjectPath { get; }

    /// <summary>The phone's sound output, when there is one. Null in tests and when no output could be opened.</summary>
    public IPhoneOutput? Output { get; set; }

    /// <summary>The clock, so a test can let two seconds pass without waiting for them.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Something on screen is out of date: the clips, the selection or the status line.</summary>
    public event Action? Changed;

    /// <summary>What the last edit did, in words. Edits, saves and errors only: never play or pause.</summary>
    public string Status { get; private set; } = "";

    /// <summary>Snapping, on unless the Snap button turned it off: the phone's stand-in for holding Ctrl.</summary>
    public bool SnapEnabled { get; set; } = true;

    /// <summary>Where a clip being dragged is lined up, for the guide line; null when it is not.</summary>
    public double? SnapLineSeconds { get; private set; }

    /// <summary>The track last touched: where Split cuts.</summary>
    public int ActiveTrack { get; private set; }

    /// <summary>True from an edit until it has been written to the project's file.</summary>
    public bool Dirty { get; private set; }

    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;

    /// <summary>What Undo would take back, or null.</summary>
    public string? UndoLabel => _undo.NextUndoLabel;

    /// <summary>
    /// True while a clip is held: carried (alone or with the others selected), one of its ends
    /// dragged, or a loop's end pulled out. Every other edit waits until it is let go.
    /// </summary>
    public bool IsMoving => _move is not null || _group is not null || _trim is not null || _loop is not null;

    /// <summary>True while one end of a clip is being dragged.</summary>
    public bool IsTrimming => _trim is not null;

    /// <summary>True while a loop's end is being pulled out or pushed back.</summary>
    public bool IsLooping => _loop is not null;

    /// <summary>
    /// The Select button (milestone 3, 2026-12-17): while it is on, a tap adds a clip to the
    /// selection or takes it out again, and a tap in a gap leaves the selection as it is — the
    /// phone's Ctrl+click. Turning it off keeps what is selected.
    /// </summary>
    public bool SelectMode
    {
        get => _selectMode;
        set { if (_selectMode == value) return; _selectMode = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// The Loop button (milestone 3), the desktop's LOOP MODE: while it is on, the one selected
    /// clip's handles sit at the outer ends of the loop it belongs to, and dragging one repeats the
    /// clip instead of trimming it.
    /// </summary>
    public bool LoopMode
    {
        get => _loopMode;
        set { if (_loopMode == value) return; _loopMode = value; Changed?.Invoke(); }
    }

    /// <summary>True when Copy or Cut has put something where Paste can find it.</summary>
    public bool HasClipboard => _clipboard is not null || _clipboardGroup is not null;

    // ---------------------------------------------------------------- opening

    /// <summary>
    /// Starts a project around one song. The project runs at the song's own rate from here on
    /// (<paramref name="songRate"/>): every position in it is counted in those frames.
    /// </summary>
    public static async Task<PhoneEditor> CreateAsync(string projectPath, string songPath, string? title, int songRate,
                                                      Func<int, IOutputDevices?>? output = null)
    {
        var session = NewSession(songRate, output, out var phone);
        var editor = new PhoneEditor(session, projectPath) { Output = phone };
        try
        {
            session.Project.Name = Path.GetFileNameWithoutExtension(projectPath);
            await editor.AddSongAsync(songPath, title);
            editor.EnsureTrackLanes();
            if (!editor.SaveNow()) throw new IOException(editor.Status);
            editor.Status = "";
            return editor;
        }
        catch
        {
            editor.Dispose();
            throw;
        }
    }

    /// <summary>Opens a project the phone saved earlier, at the rate written in its file.</summary>
    public static async Task<PhoneEditor> OpenAsync(string projectPath, Func<int, IOutputDevices?>? output = null)
    {
        var loaded = ProjectStore.Load(projectPath);
        var project = loaded.Project;
        SourceRelinker.Resolve(project, projectPath);         // its songs sit beside it; follow them if the folder moved
        var session = NewSession(project.SampleRate, output, out var phone);
        var editor = new PhoneEditor(session, projectPath) { Output = phone };
        try
        {
            await session.OpenAsync(project);
            editor.EnsureTrackLanes();
            editor.Status = loaded.Note ?? "";
            return editor;
        }
        catch
        {
            editor.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A session at <paramref name="rate"/>, on the sound output <paramref name="output"/> makes for
    /// that rate, or with none. When the output is the phone's own it is also what the editor asks
    /// about latency and dropouts (<paramref name="phone"/>).
    /// </summary>
    private static ProjectSession NewSession(int rate, Func<int, IOutputDevices?>? output, out IPhoneOutput? phone)
    {
        var devices = output?.Invoke(rate);
        phone = devices as IPhoneOutput;
        var session = devices is null ? ProjectSession.CreateOffline(rate) : ProjectSession.CreateOn(devices, rate);
        if (session.SampleRate != rate)
        {
            // The output answered with another rate than it was asked for. A project's positions are
            // frames at its own rate, so playing it at another would move every join: go without sound.
            session.Dispose();
            session = ProjectSession.CreateOffline(rate);
        }
        if (session.Engine.IsOffline) phone = null;
        return session;
    }

    /// <summary>
    /// Gives the project its second track, empty, when it has only the song's: a new project, and
    /// every project made before milestone 2. It is not an edit — nothing to undo, nothing heard —
    /// and is written with the next save.
    /// </summary>
    private void EnsureTrackLanes()
    {
        while (Session.Project.Tracks.Count < TrackLanes) Session.AddEmptyTrack();
    }

    /// <summary>
    /// Puts a song on a track of its own, without the tempo and key analysis the desktop runs: the
    /// phone changes neither, and the analysis would decode the song a second time.
    /// </summary>
    public async Task<TrackModel> AddSongAsync(string path, string? title = null)
    {
        string? failure = null;
        void OnFailed(object? sender, (TrackModel Track, string Message) e) => failure = e.Message;

        var model = Session.AddEmptyTrack();
        model.SourcePath = path;
        model.Name = ProjectSession.CleanTrackName(title)
                     ?? ProjectSession.CleanTrackName(Path.GetFileNameWithoutExtension(path))
                     ?? model.Name;
        model.Clips.Add(new ClipModel { SourcePath = path });
        SourceRelinker.Remember(Session.Project, path);

        Session.TrackFailed += OnFailed;
        try { await Session.LoadAudioAsync(model); }
        finally { Session.TrackFailed -= OnFailed; }

        if (failure is not null || !Session.HasAllAudio(model))
        {
            Session.RemoveTrack(model);
            throw new InvalidOperationException(failure ?? "That file could not be read as sound.");
        }
        Session.ApplyAll();
        ActiveTrack = Session.Project.Tracks.IndexOf(model);
        Changed?.Invoke();
        return model;
    }

    // ---------------------------------------------------------------- the transport

    public bool IsPlaying => Session.Engine.State == TransportState.Playing;

    /// <summary>
    /// Where the playhead is drawn and where Split cuts: what is being heard, which while playing is
    /// the engine's count less what the output still holds.
    /// </summary>
    public double PlayheadSeconds
    {
        get
        {
            double at = Session.Engine.PositionSeconds;
            return IsPlaying ? Math.Max(0, at - (Output?.LatencySeconds ?? 0)) : at;
        }
    }

    /// <summary>How far the project reaches, whether it can be heard or not.</summary>
    public double LengthSeconds => Session.Graph.LengthFrames / (double)Session.SampleRate;

    /// <summary>
    /// Plays from the playhead. The output has been fed silence while stopped; that is dropped, so
    /// the song starts when the button is pressed rather than after the silence has played out.
    /// </summary>
    public void Play()
    {
        if (IsPlaying) return;
        Session.Engine.Play();
        Output?.DropQueued();
        Changed?.Invoke();
    }

    /// <summary>
    /// Stops where the playhead is: at what was being heard, not at what the engine had already
    /// handed to the output. The output's queue is dropped, so the sound stops at once, and the
    /// engine is put back on the heard frame, so Play carries on from the same spot. Where ↩ goes
    /// back to is left alone.
    /// </summary>
    public void Pause()
    {
        if (!IsPlaying) return;
        double heard = PlayheadSeconds;
        long returnTo = Session.Engine.StopReturnFrame;
        Session.Engine.Pause();
        Session.Engine.WaitForIdle();
        Output?.DropQueued();
        Session.Engine.Seek(Session.SecondsToFrames(heard));
        Session.Engine.StopReturnFrame = returnTo;
        Changed?.Invoke();
    }

    public void TogglePlay()
    {
        if (IsPlaying) Pause(); else Play();
    }

    /// <summary>Moves the playhead. While playing, playing carries on from there.</summary>
    public void SeekTo(double seconds)
    {
        Session.Engine.Seek(Session.SecondsToFrames(Math.Max(0, seconds)));
        if (IsPlaying) Output?.DropQueued();
        Changed?.Invoke();
    }

    /// <summary>Starts playing from a point: a double-tap on the ruler or a track.</summary>
    public void PlayFrom(double seconds)
    {
        SeekTo(seconds);
        Play();
    }

    /// <summary>
    /// ↩: stops and goes back to where play last started. Tapped again when already there, it goes
    /// to 0:00 (his suggestion, 2026-12-05: "Perhaps a second tap could return to 0:00"). "Already
    /// there" is where the playhead is, not how quickly the second tap came, so it works at any pace.
    /// </summary>
    public void ReturnToPlayStart()
    {
        var engine = Session.Engine;
        bool there = !IsPlaying && engine.PositionFrames == engine.StopReturnFrame;
        engine.Stop();
        if (there) engine.Seek(0);
        Output?.DropQueued();
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- what is on the tracks

    public int TrackCount => Session.Project.Tracks.Count;

    /// <summary>A track's name, its M and S, and whether it is heard: what its lane's header shows.</summary>
    public TrackVisual TrackInfo(int trackIndex)
    {
        var t = Session.Project.Tracks[trackIndex];
        return new TrackVisual(trackIndex, t.Name, t.Muted, t.Soloed, Session.IsHeard(t));
    }

    /// <summary>A track's clips as they lie on the timeline, in playing order.</summary>
    public IReadOnlyList<ClipVisual> ClipsOn(int trackIndex)
    {
        var tracks = Session.Project.Tracks;
        if (trackIndex < 0 || trackIndex >= tracks.Count) return Array.Empty<ClipVisual>();
        var track = tracks[trackIndex];
        var list = new List<ClipVisual>(track.Clips.Count);
        foreach (var c in track.Clips)
        {
            long length = TimelineEditor.LengthFramesOf(c, Session);
            if (length <= 0) continue;                      // its file is missing: nothing to draw or to touch
            long start = TimelineEditor.StartFrameOf(c, Session);
            list.Add(new ClipVisual(
                c.Id, trackIndex,
                TimelineEditor.TimelineSecondsOfFrame(track, start, Session),
                TimelineEditor.TimelineSecondsOfFrame(track, start + length, Session),
                TimelineEditor.SourceStartFrameOf(c, Session), length,
                Session.AudioFor(c), _selected.Contains(c.Id), c.Muted,
                TimelineEditor.CrossfadeAt(track, c, Session), CensorOf(c)));
        }
        return list;
    }

    /// <summary>The clip under a moment on a track, or null in a gap.</summary>
    public ClipVisual? ClipAt(int trackIndex, double timelineSeconds)
    {
        foreach (var v in ClipsOn(trackIndex))
            if (timelineSeconds >= v.StartSeconds && timelineSeconds < v.EndSeconds) return v;
        return null;
    }

    private (TrackModel Track, ClipModel Clip)? Find(Guid id)
    {
        foreach (var t in Session.Project.Tracks)
            foreach (var c in t.Clips)
                if (c.Id == id) return (t, c);
        return null;
    }

    // ---------------------------------------------------------------- selection

    public IReadOnlyCollection<Guid> SelectedIds => _selected;

    /// <summary>
    /// A tap on a track: the clip under it becomes the selection, or the selection is cleared when
    /// the tap lands in a gap. Either way that track is now the one Split cuts and Paste pastes onto.
    /// With <see cref="SelectMode"/> on, the clip is added to the selection or taken out of it
    /// instead, and a tap in a gap changes nothing but the track.
    /// </summary>
    public void Tap(int trackIndex, double timelineSeconds)
    {
        if (IsMoving) return;
        if (trackIndex >= 0 && trackIndex < TrackCount) ActiveTrack = trackIndex;
        var hit = ClipAt(trackIndex, timelineSeconds);
        if (SelectMode)
        {
            if (hit is not null)
            {
                if (!_selected.Remove(hit.Id)) _selected.Add(hit.Id);
                Status = _selected.Count switch { 0 => "Nothing selected.", 1 => "1 clip selected.", int n => $"{n} clips selected." };
            }
        }
        else
        {
            _selected.Clear();
            if (hit is not null) _selected.Add(hit.Id);
        }
        Changed?.Invoke();
    }

    public void ClearSelection()
    {
        if (_selected.Count == 0) return;
        _selected.Clear();
        Changed?.Invoke();
    }

    private List<(TrackModel Track, ClipModel Clip)> SelectedPairs()
    {
        var list = new List<(TrackModel, ClipModel)>();
        foreach (var id in _selected)
            if (Find(id) is { } found) list.Add(found);
        return list;
    }

    // ---------------------------------------------------------------- edits

    /// <summary>Cuts the clip under the playhead in two, on the track last touched.</summary>
    public EditResult SplitAtPlayhead()
    {
        if (Refused() is { } no) return no;
        var tracks = Session.Project.Tracks;
        if (ActiveTrack < 0 || ActiveTrack >= tracks.Count) return Say(EditResult.No("There is no track to split."));
        var track = tracks[ActiveTrack];

        PushUndo("split");
        var result = TimelineEditor.Split(track, PlayheadSeconds, Session);
        Session.Apply(track);
        return After(result);
    }

    /// <summary>Removes what is selected. The gap stays: nothing closes up.</summary>
    public EditResult DeleteSelection()
    {
        if (Refused() is { } no) return no;
        var picked = SelectedPairs();
        if (picked.Count == 0) return Say(EditResult.No("Tap a clip first, then Delete."));

        PushUndo(picked.Count == 1 ? "delete clip" : $"delete {picked.Count} clips");
        var result = SectionSelection.DeleteAll(picked);
        _selected.Clear();
        foreach (var track in picked.Select(p => p.Track).Distinct()) Session.Apply(track);
        return After(result);
    }

    /// <summary>
    /// M on a track's lane: the track is not heard, and an export leaves it out, as on the desktop.
    /// One undo step.
    /// </summary>
    public EditResult ToggleMute(int trackIndex)
    {
        if (Refused() is { } no) return no;
        if (trackIndex < 0 || trackIndex >= TrackCount) return Say(EditResult.No("There is no such track."));
        var track = Session.Project.Tracks[trackIndex];
        PushUndo(track.Muted ? $"unmute {track.Name}" : $"mute {track.Name}");
        track.Muted = !track.Muted;
        Session.ApplyAll();
        ActiveTrack = trackIndex;
        string soloNote = track.Muted && track.Soloed ? " It is soloed too, but a mute wins." : "";
        return After(new EditResult(true, track.Muted
            ? $"{track.Name} muted: it is not heard, and an export leaves it out.{soloNote}"
            : Session.IsHeard(track) ? $"{track.Name} heard again."
            : $"{track.Name} unmuted, but it stays silent while the other track is soloed."));
    }

    /// <summary>
    /// S on a track's lane: only that track is heard, as a plain click on the desktop's S does. S on
    /// the other track moves the solo there; S again on the soloed one ends it. One undo step.
    /// </summary>
    public EditResult ToggleSolo(int trackIndex)
    {
        if (Refused() is { } no) return no;
        if (trackIndex < 0 || trackIndex >= TrackCount) return Say(EditResult.No("There is no such track."));
        var track = Session.Project.Tracks[trackIndex];
        PushUndo($"solo {track.Name}");
        var result = Session.Solo(track, alongside: false);
        Session.ApplyAll();
        ActiveTrack = trackIndex;
        return After(result);
    }

    /// <summary>The limiter on the way out, on unless switched off. One undo step, as on the desktop.</summary>
    public bool LimiterEnabled
    {
        get => Session.Project.LimiterEnabled;
        set
        {
            if (value == Session.Project.LimiterEnabled || IsMoving) return;
            PushUndo(value ? "limiter on" : "limiter off");
            Session.Project.LimiterEnabled = value;
            Session.ApplyAll();
            MarkDirty();
            Status = value ? "Limiter on." : "Limiter off: a loud mix can clip.";
            Changed?.Invoke();
        }
    }

    // ---------------------------------------------------------------- moving a clip

    /// <summary>
    /// Picks a clip up, after a press and hold. It becomes the selection. From here until
    /// <see cref="EndMove"/> every other edit is refused, as the desktop refuses them while
    /// something is held under the mouse.
    ///
    /// <para>
    /// Held when it is one of several selected, it carries them all, as one, with the desktop's
    /// <see cref="GroupMove"/> (milestone 3). With <see cref="SelectMode"/> on, a clip held that
    /// was not selected joins the selection first and carries the rest with it.
    /// </para>
    /// </summary>
    public bool BeginMove(Guid clipId)
    {
        if (IsMoving || Find(clipId) is not { } found) return false;
        if (SelectMode && _selected.Count > 0) _selected.Add(clipId);
        if (_selected.Contains(clipId) && _selected.Count >= 2)
        {
            var pairs = SelectedPairs();
            PushUndo($"move {pairs.Count} clips");
            _group = new GroupMove(Session, pairs, found.Clip);
            _moveClipId = clipId;
            ActiveTrack = Session.Project.Tracks.IndexOf(found.Track);
            Changed?.Invoke();
            return true;
        }
        PushUndo("move clip");
        _move = new SectionMove(Session, found.Track, found.Clip);
        _moveClipId = clipId;
        _selected.Clear();
        _selected.Add(clipId);
        ActiveTrack = Session.Project.Tracks.IndexOf(found.Track);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Carries the held clip so that it starts at <paramref name="proposedStartSeconds"/> on track
    /// <paramref name="trackIndex"/>, snapped to clip edges and, when stopped, to the playhead.
    /// </summary>
    /// <param name="snapRadiusPixels">How near, on this screen, an edge has to come before it pulls: wider for a finger than for a mouse.</param>
    /// <returns>True when this move snapped and the one before it did not: the moment to tick.</returns>
    public bool DragMoveTo(int trackIndex, double proposedStartSeconds, double pixelsPerSecond, double snapRadiusPixels)
    {
        var tracks = Session.Project.Tracks;
        if (_group is { } group)
        {
            bool had = SnapLineSeconds is not null;
            // A group on one track may go onto the other; one across both stays on its tracks.
            var onto = trackIndex >= 0 && trackIndex < tracks.Count ? tracks[trackIndex] : null;
            group.DragTo(onto, proposedStartSeconds, SnapFor(pixelsPerSecond, snapRadiusPixels));
            foreach (var t in group.Touched) Session.Apply(t);
            if (group.Destination is { } d) ActiveTrack = tracks.IndexOf(d);
            SnapLineSeconds = group.SnapLineSeconds;
            Changed?.Invoke();
            return SnapLineSeconds is not null && !had;
        }
        if (_move is null) return false;
        var from = _move.Current;
        var target = trackIndex >= 0 && trackIndex < tracks.Count ? tracks[trackIndex] : from;
        bool was = SnapLineSeconds is not null;

        _move.DragTo(target, proposedStartSeconds, SnapFor(pixelsPerSecond, snapRadiusPixels));
        Session.Apply(from);
        if (!ReferenceEquals(from, _move.Current)) Session.Apply(_move.Current);
        ActiveTrack = tracks.IndexOf(_move.Current);
        SnapLineSeconds = _move.SnapLineSeconds;
        Changed?.Invoke();
        return SnapLineSeconds is not null && !was;
    }

    /// <summary>Drops the held clip, or clips, where they are. What they land on is trimmed away, as on the desktop.</summary>
    public EditResult EndMove()
    {
        if (_group is { } group)
        {
            var moved = group.Commit();
            _group = null;
            SnapLineSeconds = null;
            foreach (var t in group.Touched) Session.Apply(t);
            return After(moved);
        }
        if (_move is null) return EditResult.No("Nothing is being moved.");
        var move = _move;
        var result = move.Commit();
        _move = null;
        SnapLineSeconds = null;
        Session.Apply(move.Origin);
        if (!ReferenceEquals(move.Origin, move.Current)) Session.Apply(move.Current);
        return After(result);
    }

    // ---------------------------------------------------------------- trimming a clip by its ends

    /// <summary>
    /// Takes hold of one end of a clip, to drag it (2026-12-05, milestone 2): its handle, which
    /// shows on a selected clip. Desktop rules, through the desktop's <see cref="SectionTrim"/>: the
    /// end snaps to other clips' edges and to the playhead, uncovers no more of the song than there
    /// is, and stops at the clip beside it rather than eat into it.
    /// </summary>
    /// <param name="start">True for the left end, false for the right.</param>
    public bool BeginTrim(Guid clipId, bool start)
    {
        if (IsMoving || Find(clipId) is not { } found) return false;
        PushUndo(start ? "trim clip start" : "trim clip end");
        _trim = new SectionTrim(Session, found.Track, found.Clip, start);
        _trimTrack = found.Track;
        _selected.Clear();
        _selected.Add(clipId);
        ActiveTrack = Session.Project.Tracks.IndexOf(found.Track);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Puts the held end at <paramref name="edgeSeconds"/> on the timeline, snapped as a move snaps.</summary>
    /// <returns>True when this drag snapped and the one before it did not: the moment to tick.</returns>
    public bool DragTrimTo(double edgeSeconds, double pixelsPerSecond, double snapRadiusPixels)
    {
        if (_trim is null || _trimTrack is null) return false;
        bool was = SnapLineSeconds is not null;
        _trim.DragTo(edgeSeconds, SnapFor(pixelsPerSecond, snapRadiusPixels));
        Session.Apply(_trimTrack);
        SnapLineSeconds = _trim.SnapLineSeconds;
        Changed?.Invoke();
        return SnapLineSeconds is not null && !was;
    }

    /// <summary>Lets go of the end. The trim is one undo step; a trim that moved nothing leaves none to see.</summary>
    public EditResult EndTrim()
    {
        if (_trim is null) return EditResult.No("Nothing is being trimmed.");
        string? snapped = _trim.SnappedTo;
        _trim = null;
        _trimTrack = null;
        SnapLineSeconds = null;
        MarkDirty();
        return Say(new EditResult(true, snapped is null ? "Clip trimmed." : $"Clip trimmed, snapped to {snapped}."));
    }

    /// <summary>Lets go of whatever is held, a carried clip or a dragged end, where it is now.</summary>
    public void LetGo()
    {
        if (_move is not null || _group is not null) EndMove();
        if (_trim is not null) EndTrim();
        if (_loop is not null) EndLoop();
    }

    // ---------------------------------------------------------------- looping a clip (milestone 3)

    /// <summary>
    /// Where the loop handles are: with <see cref="LoopMode"/> on and one clip selected, the outer
    /// ends of the run of repeats it belongs to (<see cref="LoopRun"/>); otherwise null. The edge
    /// between two repeats is inside the loop and is not a handle, as on the desktop.
    /// </summary>
    public LoopEnds? LoopHandles()
    {
        if (!LoopMode || _selected.Count != 1 || Find(_selected.First()) is not { } found) return null;
        if (TimelineEditor.LengthFramesOf(found.Clip, Session) <= 0) return null;
        var run = LoopRun.Of(found.Track, found.Clip, Session);
        var first = run.All[0];
        var last = run.All[^1];
        var track = found.Track;
        return new LoopEnds(
            Session.Project.Tracks.IndexOf(track),
            first.Id, TimelineEditor.TimelineSecondsOfFrame(track, TimelineEditor.StartFrameOf(first, Session), Session),
            last.Id, TimelineEditor.TimelineSecondsOfFrame(track, TimelineEditor.EndFrameOf(last, Session), Session));
    }

    /// <summary>
    /// Takes hold of one outer end of a loop, to pull it out into more repeats or push it back
    /// into fewer: the desktop's <see cref="LoopDrag"/>. <paramref name="clipId"/> is the clip at
    /// that end (<see cref="LoopHandles"/>). The whole drag is one undo step.
    /// </summary>
    /// <param name="left">True for the loop's start, false for its end.</param>
    public bool BeginLoop(Guid clipId, bool left)
    {
        if (IsMoving || Find(clipId) is not { } found) return false;
        if (!LoopRun.Of(found.Track, found.Clip, Session).IsOuterEdge(found.Clip, left)) return false;
        PushUndo("loop clip");
        _loop = new LoopDrag(Session, found.Track, found.Clip, left);
        _loopTrack = found.Track;
        _loopRepeatsShown = 0;
        _selected.Clear();
        _selected.Add(_loop.Base.Id);
        ActiveTrack = Session.Project.Tracks.IndexOf(found.Track);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Puts the held end of the loop at <paramref name="edgeSeconds"/>. With Snap on it goes in
    /// whole repeats, as on the desktop; with Snap off (the desktop's Ctrl) it goes exactly there
    /// and the outermost repeat is cut part-way.
    /// </summary>
    /// <returns>True when the number of repeats has just changed: the moment to tick.</returns>
    public bool DragLoopTo(double edgeSeconds)
    {
        if (_loop is null || _loopTrack is null) return false;
        var result = _loop.DragTo(edgeSeconds, wholeRepeats: SnapEnabled);
        Session.Apply(_loopTrack);
        _selected.Clear();
        _selected.Add(_loop.Base.Id);
        Status = PhoneWords.Of(result.Message);
        int shown = _loop.Repeats * 2 + (_loop.Partial ? 1 : 0);
        bool changed = shown != _loopRepeatsShown;
        _loopRepeatsShown = shown;
        Changed?.Invoke();
        return changed;
    }

    /// <summary>Lets go of the loop's end. Each repeat is a clip of its own from here, to cut, move or delete.</summary>
    public EditResult EndLoop()
    {
        if (_loop is not { } loop) return EditResult.No("No loop is being pulled.");
        _loop = null;
        _loopTrack = null;
        MarkDirty();
        return Say(new EditResult(true, loop.Repeats == 0 && !loop.Partial
            ? "Loop left as the one clip."
            : $"Looped {loop.Repeats + 1}×{(loop.Partial ? " and a part" : "")}. Each repeat is a clip of its own now."));
    }

    // ---------------------------------------------------------------- copy, cut, paste, repeat (milestone 3)

    /// <summary>
    /// Copy: the selected clip, or every selected clip as they lie, onto the clipboard. Nothing on
    /// the tracks changes, so there is nothing to undo.
    /// </summary>
    public EditResult CopySelection()
    {
        if (Refused() is { } no) return no;
        var picked = SelectedPairs();
        if (picked.Count == 0) return Say(EditResult.No("Tap a clip first, then Copy."));
        if (!Remember(picked)) return Say(EditResult.No("Nothing to copy: the song those clips come from is missing."));
        return Say(new EditResult(false, $"Copied {ClipboardWords()}. {PasteHint()}"));
    }

    /// <summary>Cut: Copy, then the clips go. The gaps stay, as after Delete. One undo step.</summary>
    public EditResult CutSelection()
    {
        if (Refused() is { } no) return no;
        var picked = SelectedPairs();
        if (picked.Count == 0) return Say(EditResult.No("Tap a clip first, then Cut."));
        if (!Remember(picked)) return Say(EditResult.No("Nothing to cut: the song those clips come from is missing."));

        PushUndo(picked.Count == 1 ? "cut clip" : $"cut {picked.Count} clips");
        SectionSelection.DeleteAll(picked);
        _selected.Clear();
        foreach (var track in picked.Select(p => p.Track).Distinct()) Session.Apply(track);
        return After(new EditResult(true, $"Cut {ClipboardWords()}. The gap{(picked.Count == 1 ? " is" : "s are")} left as {(picked.Count == 1 ? "it is" : "they are")}. {PasteHint()}"));
    }

    /// <summary>
    /// Paste: what was copied, at the playhead, on the track last touched. It overwrites what is
    /// under it, as on the desktop. Clips copied off both tracks keep their rows, so they go onto
    /// the top track. What lands becomes the selection, to carry or repeat. One undo step.
    /// </summary>
    public EditResult Paste()
    {
        if (Refused() is { } no) return no;
        if (!HasClipboard) return Say(EditResult.No("Nothing has been copied yet. Tap a clip, then Copy or Cut."));
        var tracks = Session.Project.Tracks;
        if (ActiveTrack < 0 || ActiveTrack >= tracks.Count) return Say(EditResult.No("There is no track to paste onto."));
        var onto = tracks[ActiveTrack];
        double at = PlayheadSeconds;

        if (_clipboardGroup is { } group)
        {
            if (SectionSelection.PasteProblem(tracks, onto, group, Session) is { } why) return Say(EditResult.No(why));
            if (SectionSelection.MissingRows(tracks, onto, group) > 0)
                return Say(EditResult.No($"Those clips came off both tracks, so they paste onto {tracks[0].Name}. Tap it, then Paste."));
            PushUndo($"paste {group.Count} clips");
            return AfterPlaced(SectionSelection.Paste(tracks, onto, group, at, Session));
        }

        var piece = _clipboard!;
        if (piece.Clips.Any(c => Session.AudioFor(c) is null))
            return Say(EditResult.No("The song that was copied is no longer in the project, so there is nothing to paste."));
        PushUndo("paste clip");
        return AfterPlaced(TimelineEditor.Paste(onto, piece, at, Session, _clipboardFrom));
    }

    /// <summary>
    /// Repeat: a copy straight after itself, on the very frame it ends, so the two are a butt join
    /// and a loop goes on being one — the desktop's Ctrl+D. Several selected repeat as a group. The
    /// copy becomes the selection, so pressing again walks the loop along. One undo step a press.
    /// </summary>
    public EditResult RepeatSelection()
    {
        if (Refused() is { } no) return no;
        var picked = SelectedPairs();
        if (picked.Count == 0) return Say(EditResult.No("Tap a clip first, then Repeat."));
        if (picked.Count >= 2)
        {
            PushUndo($"repeat {picked.Count} clips");
            return AfterPlaced(SectionSelection.Repeat(Session.Project.Tracks, picked, Session));
        }
        var (track, clip) = picked[0];
        PushUndo("repeat clip");
        var result = TimelineEditor.Duplicate(track, clip, Session);
        Session.Apply(track);
        if (result.Changed && result.Clip is { } copy)
        {
            _selected.Clear();
            _selected.Add(copy.Id);
            ActiveTrack = Session.Project.Tracks.IndexOf(track);
        }
        return After(result);
    }

    // ---------------------------------------------------------------- censoring (milestone 4)

    private readonly Dictionary<string, CensorInfo?> _censorInfo = new(StringComparer.OrdinalIgnoreCase);

    private CensorInfo? CensorInfoOf(ClipModel clip)
    {
        if (!_censorInfo.TryGetValue(clip.SourcePath, out var info))
            _censorInfo[clip.SourcePath] = info = Censor.InfoOf(clip.SourcePath);
        return info;
    }

    /// <summary>How a clip's words are hidden, if they are.</summary>
    public CensorKind CensorOf(ClipModel clip) => CensorInfoOf(clip)?.Kind ?? CensorKind.None;

    /// <summary>True when one of the selected clips is censored, so Censor can offer to put the words back.</summary>
    public bool SelectionHasCensored => SelectedPairs().Any(p => CensorOf(p.Clip) != CensorKind.None);

    /// <summary>
    /// Censor on the selected clips: reverses or muffles each one's stretch of the song, or with
    /// <see cref="CensorKind.None"/> puts the song's own words back. A clip already censored the
    /// other way is redone from the song, never from the censored sound. One undo step; the clips
    /// stay where they are, and stay selected. Split either side of a word first to make it a clip.
    /// </summary>
    public async Task<EditResult> CensorSelectionAsync(CensorKind kind)
    {
        if (Refused() is { } no) return no;
        var picked = SelectedPairs();
        if (picked.Count == 0)
            return Say(EditResult.No("Tap a clip first, then Censor. Split either side of a word to make it a clip of its own."));

        // Where each clip's words are in the song, before anything changes.
        var plans = new List<(ClipModel Clip, string Song, long Start, long End, bool Mapped)>();
        foreach (var (_, clip) in picked)
        {
            long start = TimelineEditor.SourceStartFrameOf(clip, Session);
            long end = start + TimelineEditor.LengthFramesOf(clip, Session);
            if (end <= start) continue;
            if (CensorInfoOf(clip) is { } info)
            {
                if (info.Kind == kind) continue;
                var (s, e) = info.ToOriginal(start, end);
                plans.Add((clip, info.OriginalPath, s, e, true));
            }
            else if (kind != CensorKind.None) plans.Add((clip, clip.SourcePath, start, end, false));
        }
        if (plans.Count == 0)
            return Say(EditResult.No(kind switch
            {
                CensorKind.None => "Those words are not censored.",
                CensorKind.Reverse => "Already reversed.",
                _ => "Already muffled.",
            }));
        if (kind != CensorKind.None && plans.Any(p => (p.End - p.Start) > Censor.LongestSeconds * Session.SampleRate))
            return Say(EditResult.No($"Censor is for a word or a line: split the clip down to under {Censor.LongestSeconds:0} seconds first."));

        // The new sounds are written and loaded before the project changes, so a failure leaves it as it was.
        var to = new List<(ClipModel Clip, string Path, long Start, long End, long Shift)>();
        try
        {
            foreach (var p in plans)
            {
                var song = await Session.EnsureAudioAsync(p.Song);
                long from = p.Start, upTo = p.End, shift = 0;
                if (p.Mapped)
                {
                    // A censored clip trimmed outwards into its handles can reach, place for place,
                    // before the song's first frame or past its last (a reversed file's handles are
                    // the other way round). There is no song there: the clip loses that part, and
                    // the rest of its words stay on the frames they were on.
                    if (from < 0) { shift = -from; from = 0; }
                    upTo = Math.Min(upTo, song.FrameCount);
                }
                if (upTo > song.FrameCount) return Say(EditResult.No("That song's file is shorter than the clip, so it cannot be censored."));
                if (upTo <= from) return Say(EditResult.No("That clip holds none of the song's words, so there is nothing to censor or put back."));
                if (kind == CensorKind.None) { to.Add((p.Clip, p.Song, from, upTo, shift)); continue; }
                var (path, info) = await Task.Run(() => Censor.Write(song, from, upTo, kind, Censor.FolderFor(ProjectPath)));
                _censorInfo[path] = info;
                await Session.EnsureAudioAsync(path);
                to.Add((p.Clip, path, info.MiddleStart, info.MiddleStart + (upTo - from), shift));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ClipLoadException)
        {
            return Say(EditResult.No("The censored sound could not be saved on the phone: " + e.Message));
        }
        if (Refused() is { } late) return late;     // a hold began while the sound was being written

        int n = to.Count;
        string what = kind switch { CensorKind.Reverse => "reverse", CensorKind.Muffle => "muffle", _ => "uncensor" };
        PushUndo(n == 1 ? $"{what} clip" : $"{what} {n} clips");
        foreach (var (clip, path, start, end, shift) in to)
        {
            if (shift > 0) clip.TrackStartSeconds = TimelineEditor.SecondsOf(TimelineEditor.StartFrameOf(clip, Session) + shift, Session);
            clip.SourcePath = path;
            clip.SourceStartSeconds = Session.FramesToSeconds(start);
            clip.SourceEndSeconds = Session.FramesToSeconds(end);
        }
        foreach (var track in picked.Select(p => p.Track).Distinct()) Session.Apply(track);

        string clips = n == 1 ? "the clip" : $"{n} clips";
        string message = kind switch
        {
            CensorKind.Reverse => $"Reversed {clips}. Censor again to muffle instead, or to put the words back.",
            CensorKind.Muffle => $"Muffled {clips}. Censor again to reverse instead, or to put the words back.",
            _ => $"Put the words back in {clips}.",
        };
        return After(new EditResult(true, message));
    }

    /// <summary>Holds the clips as they lie. False when none of them can be copied (their song is missing).</summary>
    private bool Remember(List<(TrackModel Track, ClipModel Clip)> picked)
    {
        if (picked.Count == 1)
        {
            var (track, clip) = picked[0];
            if (TimelineEditor.LengthFramesOf(clip, Session) <= 0) return false;
            _clipboard = Piece.Of(clip, Session);
            _clipboardFrom = track.Clone();
            _clipboardGroup = null;
            return true;
        }
        var group = SectionSelection.Copy(Session.Project.Tracks, picked, Session);
        if (group.Count == 0) return false;
        _clipboard = null;
        _clipboardFrom = null;
        _clipboardGroup = new SectionGroup(group.Rows.Select(r => r with { From = r.From.Clone() }).ToList());
        return true;
    }

    private string ClipboardWords()
    {
        if (_clipboardGroup is { } g)
            return $"{g.Count} clips{(g.Rows.Count > 1 ? " on both tracks" : "")}, {TimelineEditor.SecondsOf(g.LengthFrames, Session):0.0}s end to end";
        return _clipboard is { } p ? $"{TimelineEditor.SecondsOf(p.LengthFrames, Session):0.0}s" : "nothing";
    }

    private string PasteHint() => _clipboardGroup is { Rows.Count: > 1 }
        ? "Put the playhead where they go, then Paste: they land on both tracks."
        : "Tap a track, put the playhead where it goes, then Paste.";

    /// <summary>After a paste or a repeat: every track something landed on is brought up to date, and what landed is selected.</summary>
    private EditResult AfterPlaced(EditResult result)
    {
        if (!result.Changed) return Say(result);
        var ids = result.Placed.Select(c => c.Id).ToHashSet();
        if (ids.Count == 0 && result.Clip is not null) ids.Add(result.Clip.Id);
        var tracks = Session.Project.Tracks;
        foreach (var t in tracks.Where(t => t.Clips.Any(c => ids.Contains(c.Id))).ToList()) Session.Apply(t);
        _selected.Clear();
        foreach (var id in ids) _selected.Add(id);
        if (result.Placed.Count > 0 && Find(result.Placed[0].Id) is { } first) ActiveTrack = tracks.IndexOf(first.Track);
        return After(result);
    }

    /// <summary>
    /// How this drag snaps. Core measures "near" in a mouse's ten pixels; a finger needs more, so
    /// the zoom it is told is scaled to make ten of its pixels as wide as the touch radius. To the
    /// playhead only while stopped: playing, it is moving, and a clip would jump as it swept past.
    /// </summary>
    private SnapSettings SnapFor(double pixelsPerSecond, double snapRadiusPixels)
    {
        double scaled = pixelsPerSecond * SnapSettings.RadiusPixels / Math.Max(1, snapRadiusPixels);
        return new SnapSettings(SnapEnabled, scaled, IsPlaying ? null : PlayheadSeconds);
    }

    // ---------------------------------------------------------------- undo

    public async Task<bool> UndoAsync()
    {
        if (IsMoving) return false;
        string? label = _undo.NextUndoLabel;
        var restored = _undo.Undo(Session.Project);
        if (restored is null) { Status = "Nothing to undo."; Changed?.Invoke(); return false; }
        await ReloadAsync(restored, label is null ? "Undone." : $"Undone: {label}.");
        return true;
    }

    public async Task<bool> RedoAsync()
    {
        if (IsMoving) return false;
        string? label = _undo.RedoLabel;
        var restored = _undo.Redo(Session.Project);
        if (restored is null) { Status = "Nothing to redo."; Changed?.Invoke(); return false; }
        await ReloadAsync(restored, label is null ? "Redone." : $"Redone: {label}.");
        return true;
    }

    /// <summary>
    /// Puts an earlier state of the project back. Undo changes the edit, not where one is listening:
    /// the playhead and where ↩ returns to stay as they are, and what was selected stays selected
    /// if it is still there.
    /// </summary>
    private async Task ReloadAsync(BenchmixProject project, string message)
    {
        double at = Session.Engine.PositionSeconds;
        long returnTo = Session.Engine.StopReturnFrame;
        var keep = _selected.ToList();

        await Session.OpenAsync(project);
        Session.Engine.Seek(Session.SecondsToFrames(at));
        Session.Engine.StopReturnFrame = returnTo;

        _selected.Clear();
        foreach (var id in keep)
            if (Find(id) is not null) _selected.Add(id);
        ActiveTrack = Math.Clamp(ActiveTrack, 0, Math.Max(0, TrackCount - 1));
        MarkDirty();
        Status = message;
        Changed?.Invoke();
    }

    private void PushUndo(string label) => _undo.Push(Session.Project, label);

    private EditResult? Refused()
        => IsMoving ? Say(EditResult.No("Let go of the clip first.")) : null;

    private EditResult After(EditResult result)
    {
        if (result.Changed) MarkDirty();
        return Say(result);
    }

    private EditResult Say(EditResult result)
    {
        Status = PhoneWords.Of(result.Message);
        Changed?.Invoke();
        return result;
    }

    // ---------------------------------------------------------------- saving

    private void MarkDirty()
    {
        Dirty = true;
        _lastEditUtc = UtcNow();
    }

    /// <summary>
    /// Writes the project if it has changed and two seconds have passed since the last edit. Called
    /// on a timer by the app. Never while a clip is held: the project is then mid-gesture.
    /// </summary>
    public bool AutosaveIfDue()
    {
        if (!Dirty || IsMoving || UtcNow() - _lastEditUtc < AutosaveAfter) return false;
        return SaveNow();
    }

    /// <summary>
    /// Writes the project to its file now, and a dated version beside it when the newest is ten
    /// minutes old or there is none: the desktop's rule (<see cref="ProjectStore.VersionDue"/>).
    /// Called when the app is left, so nothing waits on the timer.
    /// </summary>
    public bool SaveNow()
    {
        try
        {
            var now = UtcNow().ToLocalTime();
            SourceRelinker.RememberAll(Session.Project);
            ProjectStore.Save(Session.Project, ProjectPath, ProjectStore.VersionDue(ProjectPath, now) ? ProjectStore.Stamp(now) : null);
            Dirty = false;
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Could not save: {ex.Message}";
            Changed?.Invoke();
            return false;
        }
    }

    /// <summary>Where the zoom, the scroll and the playhead are kept between visits: beside the project, not in it.</summary>
    private string ViewPath => ProjectPath + ".view";

    public void SaveView(Viewport view)
    {
        try
        {
            File.WriteAllText(ViewPath, string.Join("\n",
                view.PixelsPerSecond.ToString("R", CultureInfo.InvariantCulture),
                view.ScrollSeconds.ToString("R", CultureInfo.InvariantCulture),
                Session.Engine.PositionSeconds.ToString("R", CultureInfo.InvariantCulture)));
        }
        catch { /* a view that is not remembered is not worth an error */ }
    }

    /// <summary>Puts the zoom, scroll and playhead back as they were left; fits the whole song when there is nothing to go by.</summary>
    public void RestoreView(Viewport view)
    {
        view.LengthSeconds = LengthSeconds;
        try
        {
            var lines = File.ReadAllLines(ViewPath);
            if (lines.Length >= 3
                && double.TryParse(lines[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pps)
                && double.TryParse(lines[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var scroll)
                && double.TryParse(lines[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var at))
            {
                view.Restore(pps, scroll);
                Session.Engine.Seek(Session.SecondsToFrames(Math.Clamp(at, 0, Math.Max(0, LengthSeconds))));
                return;
            }
        }
        catch { /* never saved, or unreadable: fit it */ }
        view.Fit();
    }

    // ---------------------------------------------------------------- export

    /// <summary>Why there is nothing to export, or null when there is.</summary>
    public string? NothingToExport()
    {
        if (Session.Graph.AudibleLengthFrames > 0) return null;
        return Session.LeftOutOfRender().Count > 0
            ? "Nothing can be heard: every track with sound on it is muted, or silenced by a solo. There is nothing to export."
            : "Nothing to export yet: the tracks are empty.";
    }

    /// <summary>
    /// Writes what can be heard to a file, through the desktop's renderer: the same mix the speaker
    /// gets, ending where the last track that can be heard ends. Playback is paused for it and the
    /// playhead put back afterwards.
    /// </summary>
    public async Task<RenderResult> RenderAsync(string path, RenderFormat format, IProgress<double>? progress = null,
                                                CancellationToken cancel = default)
    {
        if (NothingToExport() is { } why) throw new InvalidOperationException(why);
        Pause();
        Session.Engine.WaitForIdle();
        long resume = Session.Engine.PositionFrames;
        long returnTo = Session.Engine.StopReturnFrame;
        try
        {
            var options = new RenderOptions { Format = format, TailSeconds = 2.0, ApplyLimiter = Session.Project.LimiterEnabled };
            var result = await Session.RenderAsync(path, options, progress, cancel);
            Status = DescribeRender(result);
            return result;
        }
        finally
        {
            Session.Engine.Seek(resume);
            Session.Engine.StopReturnFrame = returnTo;
            Changed?.Invoke();
        }
    }

    private string DescribeRender(RenderResult result)
    {
        double peakDb = result.PeakBefore > 1e-6 ? 20 * Math.Log10(result.PeakBefore) : -120;
        var leftOut = Session.LeftOutOfRender();
        string without = leftOut.Count == 0 ? "" : $" Left out: {string.Join(", ", leftOut.Select(x => $"{x.Track.Name} ({x.Why})"))}.";
        return $"Exported {result.Seconds:0.0}s, peaking at {peakDb:+0.0;-0.0} dBFS"
             + (result.Clipped ? ": the limiter pulled that down." : ".")
             + (result.Note is null ? "" : $" {result.Note}.")
             + without;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Session.Dispose();
    }
}

/// <summary>
/// Benchmix.Core words its messages for the desktop: "section", "Ctrl+Z". The phone's buttons say
/// Clip and Undo, so the status line does too.
/// </summary>
public static class PhoneWords
{
    // A sentence about tempo, pitch or EQ, which the phone changes none of: "The track takes that
    // song's tempo and pitch, so it plays as it did." and the like after a paste or a move.
    private static readonly Regex TempoSentence = new(@"\s*[^.]*\btempo\b[^.]*\.", RegexOptions.CultureInvariant);

    public static string Of(string message) => TempoSentence.Replace(message, "")
        .Replace(" The empty track took its tempo and pitch.", "")        // the phone changes neither
        .Replace(" Ctrl+click another S to hear that one too.", "")
        .Replace("click its M", "tap its M")
        .Replace("Sections", "Clips").Replace("sections", "clips")
        .Replace("Section", "Clip").Replace("section", "clip")
        .Replace("Ctrl+Z", "Undo");
}
