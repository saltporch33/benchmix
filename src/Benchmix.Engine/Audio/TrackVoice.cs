using Benchmix.Engine.Dsp;
using Signalsmith;

namespace Benchmix.Engine.Audio;

/// <summary>How a track's speed and pitch relate to each other.</summary>
public enum StretchMode
{
    /// <summary>
    /// Speed and pitch move independently — the phase-vocoder path. This is what "change the
    /// tempo without changing the pitch" means, and it is the default.
    /// </summary>
    Independent,

    /// <summary>
    /// Speed and pitch move together, as if playing a record faster. Pure resampling, so nothing
    /// is invented and nothing can smear — the genuinely transparent option, and often the better
    /// sound for corrections under a few percent.
    /// </summary>
    Linked,
}

/// <summary>
/// One track of the timeline: its sections, its speed and pitch, a three-band EQ, gain and pan.
///
/// The signal chain is <c>clips -> stretch -> EQ -> gain/pan -> mix</c>, and it is the <b>same
/// chain for live preview and for the final render</b>. Spike 01 measured ~150x realtime
/// headroom on this machine's CPU even on the high-quality preset, which removed the usual
/// reason editors keep two different signal paths. What the owner hears while turning a knob is
/// what lands in the exported file.
///
/// <para>
/// A track holds a <see cref="ClipTimeline"/> — several sections, in order, never overlapping. A
/// render block is walked as a sequence of <i>runs</i>, each wholly inside one section or wholly
/// in a gap, because a block is thousands of frames long and a hand-built loop crosses a join on
/// every repeat. Rendering the block from whichever section happened to own its first frame would
/// drop audio at every one of them.
/// </para>
/// </summary>
public sealed class TrackVoice : IDisposable
{
    private readonly int _sampleRate;
    private readonly int _channels;

    private Stretch? _stretch;
    private float[] _inScratch = Array.Empty<float>();
    private float[] _outScratch = Array.Empty<float>();
    private float[] _envScratch = Array.Empty<float>();
    private float[] _primeScratch = Array.Empty<float>();

    // The crossfade across a butt join: what the outgoing section would have played next, already
    // through the stretcher and the EQ, and how far into it the incoming section has got. It can
    // outlast the run it starts in — a join 30 frames before the end of a block finishes its fade
    // in the next block — so it is state, not a local.
    private float[] _xfade = Array.Empty<float>();
    private int _xfadeLength;
    private int _xfadeDone;
    private VoiceClip? _xfadeInto;

    // Where the track's audio sits — its origin, its sections and its tempo — published together by
    // one reference swap, like MixGraph's voice array: the render thread sees either the whole old
    // placement or the whole new one, never a half-applied edit. Together, because a ramped track's
    // tempo map is measured from its origin: a block that saw a moved origin with the old map, or
    // with the old sections, would play the wrong part of the song and then jump back.
    private sealed record Placement(long Origin, ClipTimeline Timeline, TempoMap Tempo);
    private volatile Placement _placed = new(0, ClipTimeline.Empty, TempoMap.Constant(1.0));

    /// <summary>How many times a placement has been published. Tests: one edit publishes once.</summary>
    internal int PlacementsPublished;

    private VoiceClip? _bound;          // the section currently feeding the read position
    private double _sourcePos;          // fractional source frame the next output frame reads from
    private double _inCarry;            // fractional input frames owed to the stretcher
    private bool _needsPrime = true;

    // The tempo for the block being rendered: one speed, or a map with tempo ramps (the owner,
    // 2026-10-11), taken from the placement once per block, so a change lands between blocks and
    // never part-way through one.
    private TempoMap _map = TempoMap.Constant(1.0);
    private int _stretchInLatency, _stretchOutLatency;

    /// <summary>How many times the read position has been re-primed. Tests: a tempo ramp must never restart it.</summary>
    internal int RepositionCount;

    private double _semitones;
    private StretchMode _mode = StretchMode.Independent;
    private bool _preserveFormants = true;
    private bool _dirty = true;

    private double _gain = 1.0, _targetGain = 1.0;
    private double _muteGain = 1.0;
    private double _pan;                // -1 left, +1 right
    private readonly double _gainRamp;

    public TrackVoice(int sampleRate, int channels = 2)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        Eq = new ThreeBandEq(sampleRate, channels);
        _gainRamp = 1.0 / Math.Max(1, sampleRate * 0.010);
    }

    public ThreeBandEq Eq { get; }

    /// <summary>This track's sections. Replaced wholesale; never edited in place.</summary>
    public ClipTimeline Timeline => _placed.Timeline;

    /// <summary>
    /// Swaps in a new arrangement. Cheap, but not free — it is gated by the caller so that turning
    /// a knob, which changes nothing structural, does not rebind the section being played.
    /// </summary>
    public void SetTimeline(ClipTimeline timeline) { var p = _placed; Place(p.Origin, timeline, p.Tempo); }

    /// <summary>Where this track's origin sits on the timeline, in engine frames.</summary>
    public long TimelineOffsetFrames
    {
        get => _placed.Origin;
        set { var p = _placed; Place(value, p.Timeline, p.Tempo); }
    }

    /// <summary>
    /// Sets where the track's audio sits — its origin, its sections and its tempo — in one step, so
    /// no block ever plays half of an edit. Each part is changed only if it differs.
    /// </summary>
    public void Place(long originFrames, ClipTimeline timeline, TempoMap tempo)
    {
        if (tempo.MinSpeed < TempoMap.LowestSpeed || tempo.MaxSpeed > TempoMap.HighestSpeed)
            throw new ArgumentOutOfRangeException(nameof(tempo), "A tempo map's speeds must be ones the engine can play.");
        var was = _placed;
        bool newTempo = !tempo.SameAs(was.Tempo);
        bool newTimeline = !ReferenceEquals(timeline, was.Timeline);
        if (!newTempo && !newTimeline && originFrames == was.Origin) return;

        // A ramp asks the resampler for kernels as it speeds up; build them here, on this
        // thread, so the render thread only ever finds them.
        if (newTempo && !tempo.IsConstant) SincResampler.Prewarm(tempo.MinSpeed, tempo.MaxSpeed);

        // The bound section is about to be a stale object from the old list. If the new list has
        // the very same section — same audio, same place, same cut, same fades — the binding
        // carries straight over, and playback continues as if nothing happened: an edit somewhere
        // else on the track must not re-prime the section that is playing. Otherwise it is
        // dropped, and the next block rebinds against the new list by position.
        var bound = _bound;
        var into = _xfadeInto;
        _placed = new Placement(originFrames, timeline, newTempo ? tempo : was.Tempo);
        PlacementsPublished++;
        if (newTimeline)
        {
            _bound = timeline.Equivalent(bound);
            _xfadeInto = timeline.Equivalent(into);
            if (_xfadeInto is null) _xfadeLength = 0;
        }
        if (newTempo) _dirty = true;
    }

    public bool Muted { get; set; }

    /// <summary>Peak of this voice's last rendered block, so a meter follows the track, not its row.</summary>
    public float Peak;

    /// <summary>
    /// The shortest ramp applied at every cut edge even when no fade is set. A clip that starts
    /// part-way into a waveform begins on a non-zero sample, and a hard start on a non-zero sample
    /// is a click. Five milliseconds is inaudible as a fade and completely removes it.
    /// </summary>
    public const double DeclickSeconds = 0.005;

    // ---------------------------------------------------------------- the one-clip shim
    //
    // A track used to be exactly one clip, and four test files plus the CLI still say so. These
    // members keep that spelling working against the timeline underneath, which is what lets the
    // existing suite run unmodified and stay the evidence that this refactor changed no behaviour.
    // Nothing in the app calls them; they are not a second way to edit a track.

    private AudioClip? _shimClip;
    private long _shimStart;
    private long _shimEnd = -1;
    private double _shimFadeIn, _shimFadeOut;

    /// <summary>The audio of a single-clip track. Null once a track holds a real timeline.</summary>
    public AudioClip? Clip => _shimClip;

    public void SetClip(AudioClip? clip)
    {
        _shimClip = clip;
        _shimStart = 0;
        _shimEnd = -1;
        RebuildShim();
    }

    /// <summary>First source frame used, for a single-clip track.</summary>
    public long SourceStartFrame
    {
        get => _shimStart;
        set { _shimStart = value; RebuildShim(); }
    }

    /// <summary>One past the last source frame used, or -1 for the end, for a single-clip track.</summary>
    public long SourceEndFrame
    {
        get => _shimEnd;
        set { _shimEnd = value; RebuildShim(); }
    }

    /// <summary>Fade in at the start of a single-clip track.</summary>
    public double FadeInSeconds
    {
        get => _shimFadeIn;
        set { _shimFadeIn = value; RebuildShim(); }
    }

    /// <summary>Fade out at the end of a single-clip track.</summary>
    public double FadeOutSeconds
    {
        get => _shimFadeOut;
        set { _shimFadeOut = value; RebuildShim(); }
    }

    private void RebuildShim()
    {
        if (_shimClip is null) { SetTimeline(ClipTimeline.Empty); return; }
        SetTimeline(new ClipTimeline(new[]
        {
            new VoiceClip
            {
                Audio = _shimClip,
                TrackStartFrame = 0,
                SourceStartFrame = _shimStart,
                SourceEndFrame = _shimEnd,
                FadeInSeconds = _shimFadeIn,
                FadeOutSeconds = _shimFadeOut,
            },
        }));
        _needsPrime = true;
    }

    // ---------------------------------------------------------------- parameters

    /// <summary>
    /// 1.0 = original tempo, 1.08 = 8% faster. On a track with tempo ramps this is the tempo before
    /// the first one; setting it replaces the whole map with that one speed.
    /// </summary>
    public double Speed
    {
        get => _placed.Tempo.BaseSpeed;
        set => Tempo = TempoMap.Constant(Math.Clamp(value, TempoMap.LowestSpeed, TempoMap.HighestSpeed));
    }

    /// <summary>The track's speed over the timeline, tempo ramps included, measured from its origin in engine frames.</summary>
    public TempoMap Tempo
    {
        get => _placed.Tempo;
        set { var p = _placed; Place(p.Origin, p.Timeline, value); }
    }

    /// <summary>Pitch offset in semitones. Ignored in <see cref="StretchMode.Linked"/>, where speed sets it.</summary>
    public double Semitones
    {
        get => _semitones;
        set { var v = Math.Clamp(value, -24, 24); if (v != _semitones) { _semitones = v; _dirty = true; } }
    }

    public StretchMode Mode
    {
        get => _mode;
        set { if (value != _mode) { _mode = value; _dirty = true; _needsPrime = true; } }
    }

    /// <summary>Keeps vocal character natural when pitching. Independent mode only.</summary>
    public bool PreserveFormants
    {
        get => _preserveFormants;
        set { if (value != _preserveFormants) { _preserveFormants = value; _dirty = true; } }
    }

    /// <summary>Effective pitch change in semitones, including what Linked mode implies.</summary>
    public double EffectiveSemitones => _mode == StretchMode.Linked ? 12 * Math.Log2(_placed.Tempo.BaseSpeed) : _semitones;

    /// <summary>
    /// True when this track asks for no speed and no pitch change at all. The stretcher is then
    /// bypassed entirely and samples are copied straight through — an untouched track is not put
    /// through a phase vocoder just to come out the same, which is both faster and, more
    /// importantly, exact.
    /// </summary>
    public bool IsUnprocessed
    {
        get { var t = _placed.Tempo; return t.IsConstant && t.BaseSpeed == 1.0 && (_mode == StretchMode.Linked || _semitones == 0); }
    }

    /// <summary>
    /// The same, for the block being rendered. A track with any tempo ramp goes through the
    /// stretcher or the resampler for its whole length: switching to a straight copy where a ramp
    /// reaches 1.0 would drop the stretcher's look-ahead and jump 150 ms.
    /// </summary>
    private bool Unprocessed => _map.IsConstant && _map.BaseSpeed == 1.0 && (_mode == StretchMode.Linked || _semitones == 0);

    public double Gain
    {
        get => _targetGain;
        set => _targetGain = Math.Clamp(value, 0, 4);
    }

    public double Pan
    {
        get => _pan;
        set => _pan = Math.Clamp(value, -1, 1);
    }

    /// <summary>
    /// How far this track reaches on the timeline, in engine frames, after the speed change.
    /// Measured from the track's origin, so a gap in the middle costs nothing and audio after it
    /// still counts.
    /// </summary>
    public long TimelineLengthFrames
    {
        get { var p = _placed; return (long)p.Tempo.RelAt(p.Timeline.TrackEndFrame); }
    }

    public void SnapParameters()
    {
        _gain = _targetGain;
        _muteGain = Muted ? 0 : 1;
        Eq.SnapGains();
    }

    // ---------------------------------------------------------------- positions

    /// <summary>
    /// Repositions to a timeline frame. Cheap enough to call while scrubbing, because it only
    /// records where to go: the EQ and the stretcher are re-primed by the render thread at the
    /// start of its next block (<see cref="Reposition"/>).
    /// <para>
    /// Priming here instead ran the phase vocoder on whichever thread asked — the UI thread, on
    /// every pixel of a ruler scrub, about 1.75 ms per pitched track — and could reach the native
    /// stretcher while the audio thread was still inside it.
    /// </para>
    /// </summary>
    public void Seek(long timelineFrame)
    {
        var p = _placed;
        long rel = timelineFrame - p.Origin;
        int idx = p.Timeline.IndexAt(p.Tempo.TrackFrameAt(rel));
        _bound = idx >= 0 ? p.Timeline[idx] : null;
        _xfadeLength = 0;
        _repositionPending = true;
    }

    private bool _repositionPending = true;

    /// <summary>The track's own unstretched frame at a timeline frame relative to its origin.</summary>
    private long TrackFrameAt(long relTimelineFrame) => _map.TrackFrameAt(relTimelineFrame);

    /// <summary>
    /// Source frame to read for a section at a given timeline offset, looking the EQ's and the
    /// stretcher's latency ahead so their constant delays do not shift the track against the mix.
    /// <para>
    /// <paramref name="relTimelineFrame"/> is deliberately NOT clamped into the section. When a
    /// render block straddles the start of a section it is before it, and that is meaningful: the
    /// read position belongs before the audio, so <c>CopySource</c> yields silence until the
    /// section really begins. Clamping it looks harmless — the envelope hides any early audio —
    /// but it makes the section start reading part-way into itself, skipping as many frames as its
    /// offset. A clip dropped twenty seconds along would begin twenty seconds into the song.
    /// </para>
    /// </summary>
    private double SourceReadFor(VoiceClip c, long relTimelineFrame)
    {
        var m = _map;
        if (m.IsConstant)
        {
            double v = m.BaseSpeed;
            return c.SourceStartFrame
                 + (relTimelineFrame * v - c.TrackStartFrame)
                 + (Eq.LatencySamples + StretchLatencyFrames) * v;
        }

        // Under a tempo ramp. The frame heard at rel left the EQ its latency after it entered, and
        // left the stretcher's output side its output latency before that; the stretcher's input
        // side holds its input latency, in input frames, on top. With one speed v this is exactly the
        // line above: (EqLat + InLat/v + OutLat)·v = InLat + (EqLat + OutLat)·v.
        double inLat = 0, outLat = 0;
        if (_mode == StretchMode.Independent && _stretch is not null) { inLat = _stretchInLatency; outLat = _stretchOutLatency; }
        return (double)(c.SourceStartFrame - c.TrackStartFrame) + m.PositionAt(relTimelineFrame + Eq.LatencySamples + outLat) + inLat;
    }

    /// <summary>
    /// Output frames the phase vocoder delays by, or zero when it is bypassed.
    ///
    /// <para>
    /// <c>InputLatency</c> is counted in <b>input</b> frames and <c>OutputLatency</c> in output
    /// frames, so the delay in output frames is the first divided by the playback rate plus the
    /// second. Measured at three rates in <c>StretchLatencyTests</c> and confirmed to within
    /// twenty frames; a test pins the formula so a library update cannot quietly invalidate it.
    /// </para>
    /// <para>
    /// Uncompensated this was 7200 frames — 150 ms, a quarter of a beat at 98 BPM — between a
    /// beatmatched track and one that was left alone. It is compensated exactly like the EQ's
    /// delay, by reading that much further ahead, because both sit in the same output-side clock.
    /// </para>
    /// </summary>
    private double StretchLatencyFrames
    {
        get
        {
            if (Unprocessed || _mode != StretchMode.Independent) return 0;
            var st = _stretch;
            return st is null ? 0 : st.InputLatency() / _map.BaseSpeed + st.OutputLatency();
        }
    }

    /// <summary>
    /// Builds the stretcher if this track is going to need it.
    ///
    /// It has to exist before any read position is worked out, because the compensation for its
    /// latency is read out of it. Left to be created inside the first Render — which is where it
    /// used to happen — the first block would read from a position computed with no compensation
    /// at all and then immediately resync, a stumble at the head of every pitched clip.
    /// </summary>
    private void EnsureStretchIfNeeded()
    {
        if (_mode == StretchMode.Independent && !Unprocessed) _stretch ??= CreateStretch();
    }

    /// <summary>
    /// Puts the read position for <paramref name="clip"/> at <paramref name="wanted"/>, resets the
    /// stretcher and the EQ, and fills the EQ's delay line with exactly what the chain would have
    /// fed it just before — so the first block after a jump is steady state, not filters fading up
    /// from zero, and not the wrong audio.
    ///
    /// <para>
    /// The fill is rendered through the real path. The EQ sits after the stretcher, so on the
    /// vocoder path what it holds must be stretcher output; it used to be the raw file from where
    /// the read position stood, which is 150 ms ahead of what the stretcher emits next. For the
    /// first 65 frames after every jump a pitched or stretched track played the wrong 1.4 ms of
    /// audio, which at a loop join was a step of up to 0.15 — and the first join tests missed it
    /// because 7200 frames is a whole number of cycles of 440 Hz. On the untouched path this reads
    /// exactly the samples it always did, so bit-exact passthrough is unchanged.
    /// </para>
    /// </summary>
    private void Reposition(VoiceClip? clip, long rel)
    {
        RepositionCount++;
        double wanted = clip is null ? 0 : SourceReadFor(clip, rel);
        _inCarry = 0;
        _needsPrime = true;
        Eq.Reset();

        int lat = Eq.LatencySamples;
        if (clip?.Audio is null || lat <= 0) { _sourcePos = wanted; return; }

        // Back off by the EQ's share of the look-ahead and play that much into the EQ: the read
        // position ends up at `wanted`, and the EQ holds what belongs just before it. Under a tempo
        // ramp the backing off is along the ramp itself.
        _sourcePos = _map.IsConstant ? wanted - lat * _map.BaseSpeed : SourceReadFor(clip, rel - lat);
        int need = lat * _channels;
        if (_primeScratch.Length < need) _primeScratch = new float[need];
        var fill = _primeScratch.AsSpan(0, need);
        fill.Clear();

        long end = clip.Audio.FrameCount;
        if (Unprocessed) RenderDirect(fill, lat, clip, end, rel - lat);
        else if (_mode == StretchMode.Linked) RenderLinked(fill, lat, clip, end, rel - lat);
        else RenderIndependent(fill, lat, clip, end, rel - lat);
        Eq.Process(fill);
    }

    /// <summary>
    /// The first frame, relative to the track's origin, whose track frame is at or past
    /// <paramref name="trackFrame"/> — by the same floor the render loop looks sections up with.
    /// <para>
    /// ceil(T / speed) on its own disagrees with that floor by one in floating point for some
    /// frames (about one join in forty at 0.7×). The outgoing section then ran one frame into the
    /// next one's time, the join was not recognised, and it switched without a crossfade.
    /// </para>
    /// </summary>
    private long FirstRelAt(long trackFrame) => _map.FirstRelAt(trackFrame);

    // ---------------------------------------------------------------- render

    /// <summary>
    /// Renders <paramref name="frames"/> frames starting at <paramref name="timelineFrame"/> and
    /// <b>adds</b> them into <paramref name="output"/>. Returns the number of frames that actually
    /// carried audio, so the mixer can tell silence from a finished track.
    /// </summary>
    public int Render(Span<float> output, long timelineFrame, int frames)
    {
        var placed = _placed;        // one read for the whole block: origin, sections and tempo together
        var timeline = placed.Timeline;
        var map = _map = placed.Tempo;

        // Mute ramps like everything else rather than cutting in one sample. Only stop rendering
        // once the ramp has actually reached silence, or muting a playing track is a click.
        if (timeline.Count == 0 || (Muted && _muteGain <= 0)) { StepGainOnly(frames); return 0; }

        long relStart = timelineFrame - placed.Origin;
        if (relStart + frames <= 0 || relStart >= (long)map.RelAt(timeline.TrackEndFrame)) { StepGainOnly(frames); return 0; }

        EnsureBuffers(frames);
        EnsureStretchIfNeeded();
        ApplyParametersIfDirty();

        // A seek since the last block: re-prime here, on the render thread, from where this block
        // really starts.
        if (_repositionPending)
        {
            _repositionPending = false;
            Reposition(_bound, relStart);
        }

        var work = _outScratch.AsSpan(0, frames * _channels);
        work.Clear();
        var env = _envScratch.AsSpan(0, frames);
        env.Clear();

        // Walk the block as runs. Each is wholly inside one section or wholly in a gap, so a join
        // that lands mid-block is rendered from both sides rather than dropping one of them.
        int f = 0;
        while (f < frames)
        {
            long rel = relStart + f;
            long trackFrame = TrackFrameAt(rel);
            int idx = timeline.IndexAt(trackFrame);

            if (idx < 0)
            {
                // A gap. Still run it through the EQ so the filter stays continuous across it.
                long nextStart = timeline.NextStartAtOrAfter(trackFrame);
                int gap = nextStart < 0
                    ? frames - f
                    : (int)Math.Clamp(FirstRelAt(nextStart) - rel, 1, frames - f);

                Eq.Process(work.Slice(f * _channels, gap * _channels));
                f += gap;
                continue;
            }

            var clip = timeline[idx];
            long endRel = FirstRelAt(clip.TrackEndFrame);
            int run = (int)Math.Clamp(endRel - rel, 1, frames - f);

            // A warp marker jumps the speed. The vocoder is fed one speed per run, so a run that
            // crossed one would smear the jump over itself, by an amount that depends on the block
            // size; ending the run where the read position — which looks ahead by the latency —
            // reaches the marker gives each side its own speed exactly.
            if (map.IsWarped)
            {
                double ahead = Eq.LatencySamples + (_mode == StretchMode.Independent && _stretch is not null ? _stretchOutLatency : 0);
                double jump = map.NextJumpAfter(rel + ahead) - ahead;
                if (jump - rel < run) run = (int)Math.Clamp(Math.Ceiling(jump) - rel, 1, run);
            }

            RenderRun(work.Slice(f * _channels, run * _channels), env.Slice(f, run),
                      timeline, idx, rel, run);
            f += run;
        }

        // Gain, pan, mute and the section envelope, per frame so nothing clicks.
        for (int i = 0; i < frames; i++)
        {
            _gain = Approach(_gain, _targetGain, _gainRamp);
            _muteGain = Approach(_muteGain, Muted ? 0 : 1, _gainRamp);

            double e = env[i] * _muteGain;
            double l = _gain * e * (_pan <= 0 ? 1 : 1 - _pan);
            double r = _gain * e * (_pan >= 0 ? 1 : 1 + _pan);
            int k = i * _channels;
            output[k] += (float)(work[k] * l);
            if (_channels > 1) output[k + 1] += (float)(work[k + 1] * r);
        }
        return frames;
    }

    /// <summary>Renders one run: a stretch of output frames belonging to exactly one section.</summary>
    private void RenderRun(Span<float> work, Span<float> env, ClipTimeline timeline,
                           int idx, long rel, int frames)
    {
        var clip = timeline[idx];
        double wanted = SourceReadFor(clip, rel);

        // Rebind when the section changed, or when the read position no longer agrees with the
        // caller's clock. At a SEAM the second section's read position is exactly where the first
        // one had already got to, so this does not fire and nothing is re-primed — which is what
        // makes splitting a clip and leaving it alone change no samples at all.
        if (!ReferenceEquals(_bound, clip) || Math.Abs(wanted - _sourcePos) > 2)
        {
            bool continuous = ReferenceEquals(_bound, clip) is false
                           && idx > 0 && timeline.SeamBefore(idx)
                           && Math.Abs(wanted - _sourcePos) <= 2;

            // Arriving at a butt join: before anything is reset, capture what the outgoing section
            // would have played next. Normally the voice has just played it up to here and its
            // state is exactly right. When it has not — the arrangement was swapped at this very
            // block, which any edit during playback does — that state is rebuilt first. Skipping
            // the capture instead left this join with neither a crossfade nor a declick: a step
            // of 0.97 on a 0.5 sine.
            _xfadeLength = 0;
            if (!continuous && idx > 0 && timeline.ButtJoinAfter(idx - 1) && rel == FirstFrameOf(clip))
            {
                var outgoing = timeline[idx - 1];
                if (!ReferenceEquals(_bound, outgoing)) Reposition(outgoing, rel);
                CaptureHandle(outgoing, clip, rel);
            }

            _bound = clip;
            // The EQ's delay line still holds whatever came before, and without re-priming it the
            // first LatencySamples of the section come out as that instead of as the section. On
            // a clip whose opening IS the transient, those samples are the point.
            if (!continuous) Reposition(clip, rel);
        }

        // How far this section is allowed to read. Normally its own end — but the read position
        // runs the EQ's and the stretcher's latency AHEAD of what is coming out, so stopping dead
        // at the end would feed those filters silence for the last few hundred frames of every
        // section. Across a SEAM there is no re-prime, and that silence would emerge as a notch at
        // a join that is supposed to be inaudible, so the read carries on into the next section.
        // Into a BUTT join it carries on too — into the source's own continuation past the cut,
        // its handle — so that the outgoing section is still at full level when it reaches the
        // join and the crossfade has something real to fade out of.
        long sourceEnd = clip.SourceEnd;
        int last = idx;
        for (; last + 1 < timeline.Count && timeline.SeamAfter(last); last++)
            sourceEnd = timeline[last + 1].SourceEnd;
        if (last + 1 < timeline.Count && timeline.ButtJoinAfter(last) && clip.Audio is not null)
            sourceEnd = clip.Audio.FrameCount;

        if (Unprocessed) RenderDirect(work, frames, clip, sourceEnd, rel);
        else if (_mode == StretchMode.Linked) RenderLinked(work, frames, clip, sourceEnd, rel);
        else RenderIndependent(work, frames, clip, sourceEnd, rel);

        Eq.Process(work);
        ApplyCrossfade(work, clip, frames);
        FillEnvelope(env, timeline, idx, rel, frames);
    }

    /// <summary>The first output frame, relative to the track's origin, that belongs to a section.</summary>
    private long FirstFrameOf(VoiceClip clip) => FirstRelAt(clip.TrackStartFrame);

    /// <summary>
    /// How long the crossfade across a butt join into <paramref name="incoming"/> is: the length
    /// chosen for that splice (2026-10-28), or the standard <see cref="DeclickSeconds"/>.
    /// </summary>
    public static double CrossfadeSecondsInto(VoiceClip incoming)
        => incoming.CrossfadeSeconds > 0 ? incoming.CrossfadeSeconds : DeclickSeconds;

    /// <summary>
    /// Renders the crossfade's length — <see cref="CrossfadeSecondsInto"/>, five milliseconds unless
    /// a longer one was picked for this splice — of what <paramref name="outgoing"/> would have
    /// played had it carried on past the join — its handle — through the real stretcher and EQ,
    /// which are still in exactly the state it left them in.
    ///
    /// <para>
    /// A butt join cannot be declicked on both sides: two 5 ms ramps back to back are a hole, and
    /// one ramp is a click. It cannot be left alone either: a loop cut at two points whose waveforms
    /// do not happen to match jumps between them, measured at up to 0.85 on a 0.5 sine against a
    /// natural step of 0.03. Crossfading from this handle into the incoming section keeps both
    /// sides continuous. It is rendered through the same chain rather than read raw from the file,
    /// because on the vocoder path the raw file is not what was coming out — reading it raw was the
    /// old approach, and it landed the fade 65 frames (the EQ's delay) after the join, turning one
    /// discontinuity into two.
    /// </para>
    /// </summary>
    private void CaptureHandle(VoiceClip outgoing, VoiceClip incoming, long rel)
    {
        // Never past the incoming section's own end: a fade still running when the next join
        // arrived would be cut dead there, which is the click this exists to remove. (The length
        // is in output frames, as the fade is applied, so the clamp is too.)
        int n = (int)(CrossfadeSecondsInto(incoming) * _sampleRate);
        long room = FirstRelAt(incoming.TrackEndFrame) - rel;
        if (room < n) n = (int)Math.Max(0, room);
        if (n <= 0 || outgoing.Audio is null) return;

        int need = n * _channels;
        if (_xfade.Length < need) _xfade = new float[need];
        var handle = _xfade.AsSpan(0, need);
        handle.Clear();

        long end = outgoing.Audio.FrameCount;
        if (Unprocessed) RenderDirect(handle, n, outgoing, end, rel);
        else if (_mode == StretchMode.Linked) RenderLinked(handle, n, outgoing, end, rel);
        else RenderIndependent(handle, n, outgoing, end, rel);
        Eq.Process(handle);

        _xfadeLength = n;
        _xfadeDone = 0;
        _xfadeInto = incoming;
    }

    /// <summary>
    /// Fades the captured handle out under the incoming section, equal power, from the join's very
    /// first frame. Carries on into later runs of the same section until the fade is complete.
    /// </summary>
    private void ApplyCrossfade(Span<float> work, VoiceClip clip, int frames)
    {
        if (_xfadeLength <= 0 || !ReferenceEquals(_xfadeInto, clip)) return;

        int m = Math.Min(frames, _xfadeLength - _xfadeDone);
        for (int f = 0; f < m; f++)
        {
            double t = (_xfadeDone + f + 0.5) / _xfadeLength;
            double rise = Math.Sin(Math.PI / 2 * t);
            double fall = Math.Cos(Math.PI / 2 * t);
            for (int c = 0; c < _channels; c++)
            {
                int i = f * _channels + c;
                work[i] = (float)(work[i] * rise + _xfade[(_xfadeDone + f) * _channels + c] * fall);
            }
        }

        _xfadeDone += m;
        if (_xfadeDone >= _xfadeLength) _xfadeLength = 0;
    }

    /// <summary>
    /// Writes this run's share of the section envelope.
    ///
    /// <para>
    /// An explicit fade always wins. Otherwise an edge gets a declick only where it was actually
    /// <b>cut</b> and there is nothing butted up against it. An uncut edge gets no ramp at all,
    /// which is what keeps an unedited track bit-identical through the render.
    /// </para>
    /// <para>
    /// Both sides of a butt join are left alone deliberately. Two abutting declicks do not sum to
    /// unity — one ramps down to nothing and the next ramps back up, so every loop repeat would
    /// punch a ten-millisecond hole in itself. The join is covered instead by the crossfade
    /// against the outgoing section's handle (<see cref="CaptureHandle"/>), on every path, the
    /// vocoder included.
    /// </para>
    /// <para>
    /// Only a join that really is covered — a seam, or a crossfaded butt join — goes without a
    /// declick. When one side has a fade of its own there is no crossfade, and the other side
    /// is just a cut edge again. It used to be left bare because the frames merely touched: a
    /// section following a faded-out one started on whatever sample it was cut at, out of
    /// silence, which is a click.
    /// </para>
    /// </summary>
    private void FillEnvelope(Span<float> env, ClipTimeline timeline, int idx, long rel, int frames)
    {
        var clip = timeline[idx];
        long lengthOut = (long)_map.DurationOf(clip.TrackStartFrame, clip.LengthFrames);
        long startRel = (long)_map.RelAt(clip.TrackStartFrame);

        bool joinedIn = idx > 0 && (timeline.SeamBefore(idx) || timeline.ButtJoinAfter(idx - 1));
        bool joinedOut = idx + 1 < timeline.Count && (timeline.SeamAfter(idx) || timeline.ButtJoinAfter(idx));

        int fadeIn = clip.FadeInSeconds > 0
            ? (int)(clip.FadeInSeconds * _sampleRate)
            : joinedIn ? 0 : EnvelopeFrames(0, clip.CutAtStart);

        int fadeOut = clip.FadeOutSeconds > 0
            ? (int)(clip.FadeOutSeconds * _sampleRate)
            : joinedOut ? 0 : EnvelopeFrames(0, clip.CutAtEnd);

        for (int f = 0; f < frames; f++)
            env[f] = (float)ClipEnvelope(rel + f - startRel, lengthOut, fadeIn, fadeOut);
    }

    /// <summary>Straight copy for a track with no speed or pitch change — no DSP in the path at all.</summary>
    private void RenderDirect(Span<float> work, int frames, VoiceClip clip, long sourceEnd, long rel)
    {
        long start = (long)Math.Round(_sourcePos);
        CopySource(clip, start, frames, work, sourceEnd);
        _sourcePos = start + frames;
    }

    /// <summary>Under a tempo ramp the resampler's kernel changes only on this fixed grid of timeline frames.</summary>
    private const int KernelCellFrames = 1024;

    private void RenderLinked(Span<float> work, int frames, VoiceClip clip, long sourceEnd, long rel)
    {
        var src = clip.Audio!.Samples.AsSpan();
        long count = clip.Audio.FrameCount;

        if (_map.IsConstant)
        {
            double speed = _map.BaseSpeed;
            var kernel = SincResampler.KernelFor(speed);
            for (int f = 0; f < frames; f++)
            {
                if (_sourcePos >= sourceEnd) break;
                for (int c = 0; c < _channels; c++)
                    work[f * _channels + c] = (float)SincResampler.Sample(src, count, _channels, c, _sourcePos, kernel);
                _sourcePos += speed;
            }
            return;
        }

        // Under a tempo ramp: the read position of every frame is the closed form of its timeline
        // frame, and the kernel — wide enough for the fastest speed in its cell — changes only on a
        // fixed grid of timeline frames. Nothing depends on where a block happens to start, so the
        // preview and the rendered file are the same sample for sample, and nothing accumulates.
        int lat = Eq.LatencySamples;
        int g = 0;
        while (g < frames)
        {
            long at = rel + g;
            long cell = (long)Math.Floor(at / (double)KernelCellFrames);
            int upto = (int)Math.Min(frames, (cell + 1) * KernelCellFrames - rel);
            var kernel = SincResampler.KernelFor(_map.MaxSpeedOver(cell * KernelCellFrames + lat, (cell + 1) * KernelCellFrames + lat));
            for (; g < upto; g++)
            {
                _sourcePos = SourceReadFor(clip, rel + g);
                if (_sourcePos >= sourceEnd) { g = frames; break; }
                for (int c = 0; c < _channels; c++)
                    work[g * _channels + c] = (float)SincResampler.Sample(src, count, _channels, c, _sourcePos, kernel);
            }
        }
        _sourcePos = SourceReadFor(clip, rel + frames);
    }

    private void RenderIndependent(Span<float> work, int frames, VoiceClip clip, long sourceEnd, long rel)
    {
        var st = _stretch ??= CreateStretch();      // EnsureStretchIfNeeded normally got here first
        // CreateStretch sets _dirty, but ApplyParametersIfDirty already ran for this block — before
        // the stretcher existed — and cleared the flag against a null. Without this the first block
        // of a pitched track comes out at the ORIGINAL pitch, and whether that happens depends on
        // whether anything previously created the stretcher, so two renders of one project differ.
        ApplyParametersIfDirty();

        int inFrames;
        if (_map.IsConstant)
        {
            // How many input frames this run of output consumes, carrying the fraction forward so the
            // read position does not drift over a four-minute song.
            double exact = frames * _map.BaseSpeed + _inCarry;
            inFrames = (int)Math.Floor(exact);
            _inCarry = exact - inFrames;
            if (inFrames <= 0) inFrames = 1;

            if (_needsPrime) { Prime(st, clip, rel); _needsPrime = false; }
        }
        else
        {
            if (_needsPrime) { Prime(st, clip, rel); _needsPrime = false; }

            // Under a tempo ramp: feed exactly what takes the read position to where the closed form
            // says it must be when this output ends — the same function the rebind check compares
            // against. Adding up frames × speed instead drifts past that check's two frames within a
            // few blocks of a ramp, and re-primes the stretcher part-way through it: a jump.
            double want = SourceReadFor(clip, rel + frames);
            long at = (long)Math.Round(_sourcePos);
            inFrames = (int)Math.Floor(want - at);
            if (inFrames <= 0) inFrames = 1;
            _inCarry = want - (at + inFrames);
        }

        long start = (long)Math.Round(_sourcePos);
        EnsureInScratch(inFrames);
        var input = _inScratch.AsSpan(0, inFrames * _channels);
        CopySource(clip, start, inFrames, input, sourceEnd);

        st.Process(input, inFrames, work, frames);
        _sourcePos = start + inFrames;
    }

    /// <summary>
    /// Feeds the stretcher the audio immediately before the read position, so the first block
    /// after a jump is continuous instead of fading up out of an empty analysis window.
    ///
    /// <para>
    /// Both halves have to be primed. <c>Seek</c> fills the <b>analysis</b> history only; the
    /// synthesis side still starts empty, and the stretcher then emits silence for its first
    /// <c>SeekLength</c> frames — 7200 frames, 150 ms, at the default preset. That is not a fade,
    /// it is a delay: every frame that follows comes out 150 ms late as well. Measured against an
    /// unprocessed track it is exactly a quarter of a beat at 98 BPM, which in a mashup is the two
    /// songs audibly flamming against each other. <c>OutputSeek</c> is the library's own primer for
    /// that half, and is fed the audio that <i>should already have come out</i>.
    /// </para>
    /// </summary>
    private unsafe void Prime(Stretch st, VoiceClip clip, long rel)
    {
        st.Reset();
        if (clip.Audio is null) return;

        long at = (long)Math.Round(_sourcePos);
        long count = clip.Audio.FrameCount;
        // The rate the stretcher is fed at here: one speed, or under a ramp the speed at the point
        // the read position stands for.
        float rate = (float)(_map.IsConstant ? _map.BaseSpeed : _map.SpeedAt(rel + Eq.LatencySamples + _stretchOutLatency));

        int need = Math.Max(0, st.SeekLength());
        if (need > 0)
        {
            EnsureInScratch(need);
            var buf = _inScratch.AsSpan(0, need * _channels);
            CopySource(clip, at - need, need, buf, count);
            st.Seek(buf, need, rate);
        }

        // OutputSeekLength scales with the playback rate (7200 at 1.0, 6854 at 0.92), so it is
        // asked fresh every time rather than cached alongside SeekLength.
        int outNeed = Math.Max(0, st.OutputSeekLength(rate));
        if (outNeed == 0) return;

        EnsureInScratch(outNeed);
        var outBuf = _inScratch.AsSpan(0, outNeed * _channels);
        CopySource(clip, at - outNeed, outNeed, outBuf, count);

        // The pointer overload, deliberately: the span overload infers the frame count from the
        // span's length, which on interleaved stereo would send it reading twice past the end.
        fixed (float* p = outBuf) st.OutputSeek(p, outNeed);
    }

    private void CopySource(VoiceClip clip, long startFrame, int frames, Span<float> dest, long sourceEnd)
    {
        dest.Clear();
        var audio = clip.Audio;
        if (audio is null) return;

        var src = audio.Samples;
        for (int f = 0; f < frames; f++)
        {
            long idx = startFrame + f;
            if (idx < 0 || idx >= sourceEnd || idx >= audio.FrameCount) continue;
            for (int c = 0; c < _channels; c++)
                dest[f * _channels + c] = src[idx * _channels + c];
        }
    }

    private Stretch CreateStretch()
    {
        var st = new Stretch();
        st.PresetDefault(_channels, _sampleRate, true);
        _stretchInLatency = st.InputLatency();
        _stretchOutLatency = st.OutputLatency();
        _dirty = true;
        _needsPrime = true;
        return st;
    }

    private void ApplyParametersIfDirty()
    {
        if (!_dirty) return;
        // Stay dirty until there is actually something to apply to, or the settings are lost.
        if (_mode != StretchMode.Independent || _stretch is null) return;
        _dirty = false;

        _stretch.SetTransposeSemitones((float)_semitones, 0.5f);
        // Compensating formants keeps a pitched-up vocal sounding like a person rather than a
        // chipmunk; compensatePitch keeps the note where the user asked for it.
        _stretch.SetFormantSemitones(_preserveFormants ? 0f : (float)_semitones, _preserveFormants);
    }

    private void StepGainOnly(int frames)
    {
        for (int f = 0; f < frames; f++)
        {
            _gain = Approach(_gain, _targetGain, _gainRamp);
            _muteGain = Approach(_muteGain, Muted ? 0 : 1, _gainRamp);
        }
    }

    private void EnsureBuffers(int frames)
    {
        int need = frames * _channels;
        if (_outScratch.Length < need) _outScratch = new float[need];
        if (_envScratch.Length < frames) _envScratch = new float[frames];
    }

    private void EnsureInScratch(int frames)
    {
        int need = Math.Max(1, frames) * _channels;
        if (_inScratch.Length < need) _inScratch = new float[need];
    }

    /// <summary>
    /// Fade length in frames. An explicit fade always applies. Otherwise a declick applies only
    /// where the section was actually <b>cut</b> — cutting into a waveform lands on a non-zero
    /// sample and that is a click. A section that runs from the start of its file to the end of it
    /// gets no ramp at all, which is what keeps an unedited track bit-identical through the render.
    /// </summary>
    private int EnvelopeFrames(double seconds, bool cutAtThisEdge)
    {
        if (seconds > 0) return (int)(seconds * _sampleRate);
        return cutAtThisEdge ? (int)(DeclickSeconds * _sampleRate) : 0;
    }

    /// <summary>
    /// Section fade envelope at a position, equal-power rather than linear. Two clips crossfading
    /// with linear ramps dip in the middle, because at the halfway point both are at half
    /// amplitude and the sum is 0.5 rather than 1; a sine law keeps the power constant instead.
    /// </summary>
    private static double ClipEnvelope(long pos, long length, int fadeIn, int fadeOut)
    {
        if (pos < 0 || length <= 0) return 0;

        double env = 1;
        if (fadeIn > 0 && pos < fadeIn)
            env = Math.Sin(Math.PI / 2 * (pos / (double)fadeIn));

        long fromEnd = length - pos;
        if (fadeOut > 0 && fromEnd < fadeOut)
        {
            double tail = Math.Sin(Math.PI / 2 * (Math.Max(0, fromEnd) / (double)fadeOut));
            env = Math.Min(env, tail);
        }
        return env;
    }

    private static double Approach(double cur, double target, double step)
    {
        if (cur == target) return target;
        double d = target - cur;
        return Math.Abs(d) <= step ? target : cur + Math.Sign(d) * step;
    }

    public void Dispose()
    {
        _stretch?.Dispose();
        _stretch = null;
    }
}
