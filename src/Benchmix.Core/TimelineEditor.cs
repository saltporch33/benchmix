using System.Text.RegularExpressions;
using Benchmix.Core.Model;
using Benchmix.Engine.Audio;

namespace Benchmix.Core;

/// <summary>What an edit did, in words the status bar can show.</summary>
public sealed record EditResult(bool Changed, string Message, ClipModel? Clip = null)
{
    public static EditResult No(string why) => new(false, why);

    /// <summary>Every section a paste or a repeat put down, in playing order; empty for other edits.</summary>
    public IReadOnlyList<ClipModel> Placed { get; init; } = Array.Empty<ClipModel>();

    /// <summary>The stretch of the track's own frames a paste or a repeat covered, gaps included.</summary>
    public (long Start, long End)? Span { get; init; }
}

/// <summary>
/// What Copy and Cut hold: sections, each placed from the start of the piece in the frames of the
/// track they came off, and how long the piece is — the gaps in it included. A copied section is a
/// piece of one; a marked stretch (the owner, 2026-10-12) is a piece of whatever was in it.
/// </summary>
public sealed record Piece(IReadOnlyList<ClipModel> Clips, long LengthFrames)
{
    /// <summary>One section on its own: the piece is exactly as long as it is.</summary>
    public static Piece Of(ClipModel clip, ProjectSession s)
    {
        var copy = TimelineEditor.Copy(clip);
        copy.TrackStartSeconds = 0;
        return new Piece(new[] { copy }, TimelineEditor.LengthFramesOf(clip, s));
    }
}

/// <summary>
/// Splitting, cutting, copying and pasting sections of a track.
///
/// <para>
/// Three rules decide everything here, and all three exist because Benchmix is a <b>mashup</b>
/// tool rather than a single-track editor:
/// </para>
/// <list type="number">
/// <item>
/// <b>Nothing ever ripples.</b> Cutting or deleting leaves a hole. Audacity closes the gap because
/// Audacity has no second song that has to stay in time; here, sliding one track along would pull
/// it out of line with every other deck, silently, and usually unnoticed until thirty seconds
/// later in the mix. Two songs lined up by ear are the whole value of a project file.
/// </item>
/// <item>
/// <b>Sections on one track never overlap.</b> A track is one read position, one stretcher and
/// one EQ; two sections sounding at once is not representable in that. Paste overwrites what is
/// under it. Two things at once is what a second track is for.
/// </item>
/// <item>
/// <b>Splitting and leaving both halves alone changes nothing.</b> The two halves meet at a seam,
/// which the engine plays straight through with no fade, no declick and no re-prime.
/// </item>
/// </list>
/// <para>
/// <b>Every position is worked out in whole frames</b>, rounded exactly the way
/// <see cref="ProjectSession"/> rounds them for the engine, and only then turned back into seconds.
/// The seam rule and the butt-join rule both need two numbers to match exactly; adding seconds
/// and rounding the sum does not give the same frame as rounding each part and adding, and one
/// frame out is the difference between an inaudible join and a hole in it.
/// </para>
/// </summary>
public static class TimelineEditor
{
    /// <summary>Shorter than this and a section is not worth keeping; it is a slip of the mouse.</summary>
    public const double MinimumSectionSeconds = 0.02;

    /// <summary>The crossfade every butt join has had since 2026-09-24, and what a section's 0 means.</summary>
    public const double StandardCrossfadeSeconds = TrackVoice.DeclickSeconds;

    /// <summary>
    /// The crossfade at a section's start, in timeline seconds — its own length, or the standard —
    /// when that start is a join the engine crossfades: the section before ends on the very frame
    /// this one starts, does not continue into it (a seam gets nothing: not one sample changes), and
    /// neither side has a fade of its own. 0 everywhere else — a gap, a seam, a faded edge, a first
    /// section. This is what the lane draws as the X (the owner, 2026-10-28), from the same rule the
    /// engine fades by (<see cref="ClipTimeline.ButtJoinAfter"/>), and never longer than the section:
    /// the engine ends the fade with the section too.
    /// </summary>
    public static double CrossfadeAt(TrackModel track, ClipModel clip, ProjectSession s)
    {
        if (clip.FadeInSeconds > 0 || clip.Muted) return 0;
        long length = LengthFramesOf(clip, s);
        if (length <= 0) return 0;
        long start = StartFrameOf(clip, s);
        foreach (var before in track.Clips)
        {
            // A muted section is a gap to the engine, so there is no join to crossfade (2026-10-29).
            if (ReferenceEquals(before, clip) || before.Muted || LengthFramesOf(before, s) <= 0 || EndFrameOf(before, s) != start) continue;
            if (before.FadeOutSeconds > 0) return 0;
            bool seam = ReferenceEquals(s.AudioFor(before), s.AudioFor(clip))
                     && SourceEndFrameOf(before, s) == SourceStartFrameOf(clip, s);
            if (seam) return 0;
            double chosen = clip.CrossfadeSeconds > 0 ? clip.CrossfadeSeconds : StandardCrossfadeSeconds;
            return Math.Min(chosen, TimelineLength(track, clip.TrackStartSeconds, SecondsOf(length, s)));
        }
        return 0;
    }

    // ---------------------------------------------------------------- frames

    /// <summary>Where a section starts, in the track's own frames, exactly as the engine will place it.</summary>
    public static long StartFrameOf(ClipModel clip, ProjectSession s)
        => s.SecondsToFrames(Math.Max(0, clip.TrackStartSeconds));

    /// <summary>First source frame a section plays, as the engine reads it.</summary>
    public static long SourceStartFrameOf(ClipModel clip, ProjectSession s)
        => s.SecondsToFrames(Math.Max(0, clip.SourceStartSeconds));

    /// <summary>One past the last source frame a section plays, "to the end of the file" resolved.</summary>
    public static long SourceEndFrameOf(ClipModel clip, ProjectSession s)
    {
        long count = s.AudioFor(clip)?.FrameCount ?? 0;
        return clip.SourceEndSeconds < 0 ? count : Math.Min(s.SecondsToFrames(clip.SourceEndSeconds), count);
    }

    /// <summary>A section's length in frames — the engine's <see cref="VoiceClip.LengthFrames"/>.</summary>
    public static long LengthFramesOf(ClipModel clip, ProjectSession s)
        => Math.Max(0, SourceEndFrameOf(clip, s) - SourceStartFrameOf(clip, s));

    /// <summary>One past a section's last frame, in the track's own frames.</summary>
    public static long EndFrameOf(ClipModel clip, ProjectSession s)
        => StartFrameOf(clip, s) + LengthFramesOf(clip, s);

    public static double SecondsOf(long frames, ProjectSession s) => frames / (double)s.SampleRate;

    /// <summary>The track's own frame at a timeline position. Negative before the track's origin.</summary>
    public static long TrackFrameAt(TrackModel track, double timelineSeconds, ProjectSession s)
        => (long)Math.Round(TrackSecondsAt(track, timelineSeconds) * s.SampleRate);

    /// <summary>Where a frame of the track's own timebase sits on the timeline.</summary>
    public static double TimelineSecondsOfFrame(TrackModel track, long frame, ProjectSession s)
        => TimelineSecondsAt(track, SecondsOf(frame, s));

    private static long MinimumFrames(ProjectSession s) => s.SecondsToFrames(MinimumSectionSeconds);

    // ---------------------------------------------------------------- lookups

    /// <summary>
    /// The section covering a position in the track's own unstretched timebase, or null in a gap.
    /// </summary>
    public static ClipModel? ClipAt(TrackModel track, double trackSeconds, ProjectSession session)
    {
        long f = session.SecondsToFrames(trackSeconds);
        foreach (var c in track.Clips)
            if (f >= StartFrameOf(c, session) && f < EndFrameOf(c, session)) return c;
        return null;
    }

    /// <summary>A section's length in seconds, resolving "to the end of the file".</summary>
    public static double LengthOf(ClipModel clip, ProjectSession session)
    {
        double total = session.AudioFor(clip)?.DurationSeconds ?? 0;
        double end = clip.SourceEndSeconds < 0 ? total : Math.Min(clip.SourceEndSeconds, total);
        return Math.Max(0, end - Math.Max(0, clip.SourceStartSeconds));
    }

    /// <summary>Converts a timeline position into the track's own unstretched timebase.</summary>
    public static double TrackSecondsAt(TrackModel track, double timelineSeconds)
        => SecondsMapOf(track) is { } map
            ? map.PositionAt(timelineSeconds - track.TimelineOffsetSeconds)
            : (timelineSeconds - track.TimelineOffsetSeconds) * Math.Max(0.01, track.Speed);

    /// <summary>Converts a position in the track's own timebase back onto the timeline.</summary>
    public static double TimelineSecondsAt(TrackModel track, double trackSeconds)
        => SecondsMapOf(track) is { } map
            ? track.TimelineOffsetSeconds + map.RelAt(trackSeconds)
            : track.TimelineOffsetSeconds + trackSeconds / Math.Max(0.01, track.Speed);

    /// <summary>How long on the timeline a stretch of the track takes, from <paramref name="trackStartSeconds"/> on.</summary>
    public static double TimelineLength(TrackModel track, double trackStartSeconds, double lengthSeconds)
        => SecondsMapOf(track) is { } map
            ? map.DurationOf(trackStartSeconds, lengthSeconds)
            : lengthSeconds / Math.Max(0.01, track.Speed);

    /// <summary>The speed the track plays at at a point of the timeline.</summary>
    public static double SpeedAt(TrackModel track, double timelineSeconds)
        => SecondsMapOf(track) is { } map
            ? map.SpeedAt(timelineSeconds - track.TimelineOffsetSeconds)
            : Math.Max(0.01, track.Speed);

    /// <summary>
    /// The track's tempo map in seconds from its origin, for a track with tempo ramps or a moved warp
    /// marker; null for one with neither, whose conversions keep their own arithmetic exactly. The
    /// same map the engine plays, in another unit. Built leniently, so a slip in a project file can
    /// never throw while drawing.
    /// </summary>
    public static TempoMap? SecondsMapOf(TrackModel track)
    {
        var tempo = TempoSecondsMapOf(track);
        if (track.Warps.Count == 0) return tempo;
        var warped = TempoMap.LenientWarped(tempo ?? TempoMap.Lenient(track.Speed, Array.Empty<TempoMap.Ramp>()), WarpMarkers.PinsOf(track));
        return warped.IsWarped ? warped : tempo;
    }

    /// <summary>
    /// The track's tempo alone — the TEMPO knob and its ramps, no warp — in seconds from its origin;
    /// null when it has no ramp. What a warp marker's <see cref="WarpMarker.TempoSeconds"/> counts in.
    /// </summary>
    public static TempoMap? TempoSecondsMapOf(TrackModel track)
        => track.Ramps.Count == 0
            ? null
            : TempoMap.Lenient(track.Speed, track.Ramps.Select(r => new TempoMap.Ramp(
                  r.StartSeconds - track.TimelineOffsetSeconds, r.EndSeconds - track.TimelineOffsetSeconds, r.ToSpeed)));

    /// <summary>
    /// How far the track's tempo — the knob and its ramps, ignoring its warp markers — has carried
    /// it at a timeline position. Where nothing is warped this is <see cref="TrackSecondsAt"/>, to the bit.
    /// </summary>
    public static double TempoSecondsAt(TrackModel track, double timelineSeconds)
        => TempoSecondsMapOf(track) is { } map
            ? map.PositionAt(timelineSeconds - track.TimelineOffsetSeconds)
            : (timelineSeconds - track.TimelineOffsetSeconds) * Math.Max(0.01, track.Speed);

    /// <summary>
    /// The speed the track's tempo alone — the knob and its ramps, not its warp — has at a point of
    /// the timeline. A tempo ramp starts from this (its start is "whatever is in effect there" in
    /// the tempo, never stored), so a new ramp left at the tempo it was filled in with changes nothing.
    /// </summary>
    public static double TempoSpeedAt(TrackModel track, double timelineSeconds)
        => TempoSecondsMapOf(track) is { } map
            ? map.SpeedAt(timelineSeconds - track.TimelineOffsetSeconds)
            : Math.Max(0.01, track.Speed);

    /// <summary>
    /// True when where a stretch of the track lands depends on where it is — tempo ramps, or a moved
    /// warp marker — so a length on the timeline must go through the map rather than one speed.
    /// </summary>
    public static bool TempoVaries(TrackModel track) => SecondsMapOf(track) is not null;

    // ---------------------------------------------------------------- split, copy, delete

    /// <summary>
    /// Cuts the section under <paramref name="timelineSeconds"/> in two at that point.
    ///
    /// Both halves keep the track's position, so the audio does not move: the second half starts
    /// in the source exactly where the first stops. That equality is what the engine recognises as
    /// a seam, so a split you do not follow up with anything is inaudible.
    /// </summary>
    public static EditResult Split(TrackModel track, double timelineSeconds, ProjectSession session)
    {
        double at = TrackSecondsAt(track, timelineSeconds);
        var clip = ClipAt(track, at, session);
        if (clip is null) return EditResult.No("There is nothing to split at the playhead.");

        long start = StartFrameOf(clip, session);
        long into = session.SecondsToFrames(at) - start;
        long length = LengthFramesOf(clip, session);
        long minimum = MinimumFrames(session);
        if (into < minimum || length - into < minimum)
            return EditResult.No("That is too close to the edge of the section to split.");

        // One number, written to both sides, so the seam test is an exact match rather than a
        // near-miss that would reintroduce a declick at a join that should be silent. It is a whole
        // frame, so the second half's start lands on the very frame the first half's end does.
        double boundary = SecondsOf(SourceStartFrameOf(clip, session) + into, session);

        var second = clip.Clone();
        second.Id = Guid.NewGuid();
        second.TrackStartSeconds = SecondsOf(start + into, session);
        second.SourceStartSeconds = boundary;
        second.FadeInSeconds = 0;                 // a fade belongs to the outer edges, not the join
        second.CrossfadeSeconds = 0;              // and a crossfade length to the start it was picked for; this start is new

        clip.SourceEndSeconds = boundary;
        clip.FadeOutSeconds = 0;

        track.Clips.Insert(track.Clips.IndexOf(clip) + 1, second);
        Normalise(track);
        return new EditResult(true, $"Split at {timelineSeconds:0.00}s.", second);
    }

    /// <summary>Takes a copy of a section, detached from the project so it survives later edits.</summary>
    public static ClipModel Copy(ClipModel clip)
    {
        var copy = clip.Clone();
        copy.Id = Guid.NewGuid();
        return copy;
    }

    /// <summary>Removes a section, leaving a hole where it was.</summary>
    public static EditResult Delete(TrackModel track, ClipModel clip)
    {
        if (!track.Clips.Remove(clip)) return EditResult.No("That section is not on this track.");
        return new EditResult(true, "Section deleted. The gap is left as it is.");
    }

    // ---------------------------------------------------------------- join

    /// <summary>
    /// Whether <paramref name="later"/> sits exactly where the song would carry on had
    /// <paramref name="earlier"/> never been cut from it: the same file, after it on the track, and
    /// as far from it on the track as in the song. Exact, in frames, as the seam rule is. A repeat
    /// jumps back in the song, and a moved piece has a different distance, so neither lines up.
    /// </summary>
    public static bool LinesUp(ClipModel earlier, ClipModel later, ProjectSession s)
        => earlier.SourcePath.Equals(later.SourcePath, StringComparison.OrdinalIgnoreCase)
           && StartFrameOf(later, s) >= EndFrameOf(earlier, s)
           && StartFrameOf(later, s) - StartFrameOf(earlier, s) == SourceStartFrameOf(later, s) - SourceStartFrameOf(earlier, s);

    /// <summary>
    /// The section a lone selected section joins with (the owner, 2026-10-12): the one straight after
    /// it on the track if that lines up with it, otherwise the one straight before it; null if
    /// neither does.
    /// </summary>
    public static ClipModel? JoinPartner(TrackModel track, ClipModel clip, ProjectSession s)
    {
        var others = track.Clips.Where(c => !ReferenceEquals(c, clip) && LengthFramesOf(c, s) > 0).ToList();
        var next = others.Where(c => StartFrameOf(c, s) >= EndFrameOf(clip, s)).MinBy(c => StartFrameOf(c, s));
        if (next is not null && LinesUp(clip, next, s)) return next;
        var previous = others.Where(c => EndFrameOf(c, s) <= StartFrameOf(clip, s)).MaxBy(c => StartFrameOf(c, s));
        return previous is not null && LinesUp(previous, clip, s) ? previous : null;
    }

    /// <summary>Why these sections cannot be joined, or null when they can.</summary>
    public static string? JoinProblem(TrackModel track, IEnumerable<ClipModel> sections, ProjectSession s)
    {
        var parts = sections.Distinct().OrderBy(c => StartFrameOf(c, s)).ToList();
        if (parts.Count < 2) return "Select two or more sections on one track to join.";
        if (parts.Any(c => !track.Clips.Contains(c))) return "Those sections are not all on this track.";
        if (parts.Any(c => s.AudioFor(c) is null || LengthFramesOf(c, s) <= 0)) return "A section's song is missing, so it cannot be joined.";
        for (int i = 0; i + 1 < parts.Count; i++)
        {
            var a = parts[i];
            var b = parts[i + 1];
            if (!a.SourcePath.Equals(b.SourcePath, StringComparison.OrdinalIgnoreCase))
                return "Those come from different songs, so there is no song between them to put back.";
            if (!LinesUp(a, b, s))
                return "Those do not line up: the later one is not where the song carries on from the earlier one — it is a repeat, or one of them has been moved. Join puts back pieces that still sit where the song put them.";
            long gapStart = EndFrameOf(a, s), gapEnd = StartFrameOf(b, s);
            if (track.Clips.Any(c => !parts.Contains(c) && StartFrameOf(c, s) < gapEnd && EndFrameOf(c, s) > gapStart))
                return "Something else is in the gap between them. Move it or delete it first — joining would cover it.";
        }
        return null;
    }

    /// <summary>
    /// Joins sections of one song back into one (the owner, 2026-10-12): the first is stretched to
    /// end where the last does, and any gap between them — where a piece was taken out — is the song
    /// again. Pieces that were only split play exactly as before; the piece taken out, wherever it
    /// went, is left alone. The outer fades are kept.
    /// </summary>
    public static EditResult Join(TrackModel track, IEnumerable<ClipModel> sections, ProjectSession s)
    {
        var parts = sections.Distinct().OrderBy(c => StartFrameOf(c, s)).ToList();
        if (JoinProblem(track, parts, s) is { } why) return EditResult.No(why);

        long missing = 0;
        for (int i = 0; i + 1 < parts.Count; i++) missing += StartFrameOf(parts[i + 1], s) - EndFrameOf(parts[i], s);

        var first = parts[0];
        var last = parts[^1];
        first.SourceEndSeconds = last.SourceEndSeconds;       // "to the end of the file" stays that
        first.FadeOutSeconds = last.FadeOutSeconds;
        foreach (var c in parts.Skip(1)) track.Clips.Remove(c);
        Normalise(track);

        string message = missing > 0
            ? $"Joined {parts.Count} sections into one. The {SecondsOf(missing, s):0.0}s that was missing between them is the song again."
            : $"Joined {parts.Count} sections into one. It plays exactly as before.";
        return new EditResult(true, message, first);
    }

    // ---------------------------------------------------------------- paste and repeat

    /// <summary>
    /// Drops a section onto a track at a timeline position, overwriting whatever is under it.
    ///
    /// <para>
    /// Overwrite rather than insert, because inserting would push everything after it along and
    /// break the track's alignment with every other one. What is underneath is trimmed, split
    /// around, or removed, and nothing else moves.
    /// </para>
    /// <para>
    /// It lands exactly at <paramref name="timelineSeconds"/>, even before where the track's own
    /// song begins: the track's origin moves back to make room rather than acting as a wall.
    /// </para>
    /// <para>
    /// <paramref name="copiedFrom"/> is the track the section was copied off. An empty track takes
    /// on that track's tempo and pitch with it, so the section plays exactly as it did there.
    /// </para>
    /// </summary>
    public static EditResult Paste(TrackModel track, ClipModel clipboard, double timelineSeconds,
                                   ProjectSession session, TrackModel? copiedFrom = null)
        => Paste(track, Piece.Of(clipboard, session), timelineSeconds, session, copiedFrom);

    /// <summary>
    /// Drops a piece — one section, or a marked stretch with its gaps — onto a track, its start at
    /// <paramref name="timelineSeconds"/>, overwriting whatever is under the whole of it, gaps
    /// included: what was copied is what lands. Everything else is as for one section.
    /// </summary>
    public static EditResult Paste(TrackModel track, Piece piece, double timelineSeconds,
                                   ProjectSession session, TrackModel? copiedFrom = null)
    {
        long length = piece.LengthFrames;
        if (length < MinimumFrames(session) || piece.Clips.Count == 0)
            return EditResult.No("There is nothing on the clipboard to paste.");
        // The length was measured when it was copied. If the song it came from has been let go since
        // (its track removed, New, Open), the paste would clear that span and put down a section
        // with no audio: silence now, and the song again once a reload decodes it (review, 2026-10-12).
        if (piece.Clips.Any(c => session.AudioFor(c) is null))
            return EditResult.No("The song that was copied is no longer in the project, so there is nothing to paste. Copy it again.");

        bool adopted = copiedFrom is not null && Adopt(track, SettingsOf(copiedFrom));

        double at = Math.Max(0, timelineSeconds);
        EnsureOriginAtOrBefore(track, at, session);
        long start = Math.Max(0, TrackFrameAt(track, at, session));
        var placed = Place(track, piece, start, session);

        string note = adopted
            ? copiedFrom is not null && CarriesTempoChanges(SettingsOf(copiedFrom))
                ? $" The track takes that song's tempo, {TempoChangesOf(SettingsOf(copiedFrom))} and pitch."
                : " The track takes that song's tempo and pitch, so it plays as it did."
            : placed.All(p => p.SourcePath.Equals(track.SourcePath, StringComparison.OrdinalIgnoreCase))
                ? ""
                : " It takes this track's tempo, pitch and EQ.";
        return new EditResult(true, $"Pasted {SecondsOf(length, session):0.0}s at {at:0.00}s.{note}", placed[0])
        {
            Placed = placed,
            Span = (start, start + length),
        };
    }

    /// <summary>
    /// Puts a piece down from <paramref name="start"/>, in the track's own frames, after emptying
    /// the whole span it covers. Each section keeps its place in the piece to the frame, so a seam
    /// or a butt join inside it is still exactly that.
    /// </summary>
    private static List<ClipModel> Place(TrackModel track, Piece piece, long start, ProjectSession session)
    {
        ClearRange(track, start, start + piece.LengthFrames, session);
        var placed = new List<ClipModel>();
        foreach (var c in piece.Clips)
        {
            var p = c.Clone();
            p.Id = Guid.NewGuid();
            p.TrackStartSeconds = SecondsOf(start + StartFrameOf(c, session), session);
            track.Clips.Add(p);
            placed.Add(p);
        }
        Normalise(track);
        return placed.OrderBy(p => StartFrameOf(p, session)).ToList();
    }

    /// <summary>
    /// Puts a second copy of a section immediately after itself — the one keystroke that turns a
    /// chosen section into a hand-built loop when held down.
    /// </summary>
    public static EditResult Duplicate(TrackModel track, ClipModel clip, ProjectSession session)
    {
        long length = LengthFramesOf(clip, session);
        if (length < MinimumFrames(session)) return EditResult.No("That section is too short to repeat.");

        // Counted in frames from where the engine really ends the section, so the copy starts on
        // exactly that frame. Summed in seconds it could start one or two frames late: a gap, with
        // a declick either side of it, which is a hole at every repeat.
        long start = EndFrameOf(clip, session);
        var copy = Copy(clip);
        copy.TrackStartSeconds = SecondsOf(start, session);

        ClearRange(track, start, start + length, session);
        track.Clips.Add(copy);
        Normalise(track);
        return new EditResult(true, $"Repeated {SecondsOf(length, session):0.0}s at {TimelineSecondsOfFrame(track, start, session):0.00}s.", copy);
    }

    /// <summary>
    /// Makes a section on a track that already exists sound where it was dropped, overwriting
    /// whatever is under it — the end of a drag, the same rule as paste.
    /// </summary>
    /// <returns>How many other sections were cut back or removed to make room.</returns>
    public static int Settle(TrackModel track, ClipModel clip, ProjectSession session)
    {
        long start = StartFrameOf(clip, session);
        int covered = ClearRange(track, start, start + LengthFramesOf(clip, session), session, except: clip);
        Normalise(track);
        return covered;
    }

    // ---------------------------------------------------------------- a marked stretch

    // The owner, 2026-10-12: "visually demarcate a start and end point within a track and copy, or
    // cut, and then paste that chunk elsewhere". A stretch is a span of one track's own frames,
    // [start, end), wherever its edges fall: inside a section, between two, or in a gap.

    /// <summary>
    /// What is in a stretch of a track: every section in it, cut to it, each placed from the
    /// stretch's start, and the stretch's whole length — gaps and all. Nothing on the track changes.
    /// A section cut by an edge of the stretch loses its fade on that side, as a cut always does;
    /// what is left of it starts in the song on the very frame the rest of it stops, so a stretch
    /// cut out and pasted back where it was is a seam again at both ends.
    /// </summary>
    public static Piece CopyStretch(TrackModel track, long start, long end, ProjectSession session)
    {
        (start, end) = TidyStretch(track, start, end, session);
        var clips = new List<ClipModel>();
        foreach (var c in track.Clips.OrderBy(c => StartFrameOf(c, session)))
        {
            long length = LengthFramesOf(c, session);
            if (length <= 0) continue;                          // its file is missing: nothing to copy
            long cStart = StartFrameOf(c, session), cEnd = cStart + length;
            long from = Math.Max(cStart, start), to = Math.Min(cEnd, end);
            if (to <= from) continue;

            var copy = Copy(c);
            long source = SourceStartFrameOf(c, session);
            if (from > cStart)
            {
                copy.SourceStartSeconds = SecondsOf(source + (from - cStart), session);
                copy.FadeInSeconds = 0;
                copy.CrossfadeSeconds = 0;                      // a new start: the standard, as a cut always leaves
            }
            if (to < cEnd)
            {
                copy.SourceEndSeconds = SecondsOf(source + (to - cStart), session);
                copy.FadeOutSeconds = 0;
            }
            copy.TrackStartSeconds = SecondsOf(from - start, session);
            clips.Add(copy);
        }
        return new Piece(clips, Math.Max(0, end - start));
    }

    /// <summary>
    /// Moves each end of a stretch onto an edge of a section on the same track when it lies closer
    /// to one than <see cref="MinimumSectionSeconds"/>. An end that close cuts off a sliver, which a
    /// cut throws away (<see cref="ClearRange"/>) — so a copy of the same stretch would disagree with
    /// it about those frames, and pasting back, or a repeat, would leave a gap with a declick either
    /// side of it (review, 2026-10-12). Copy, clear and repeat all tidy the same way, first.
    /// </summary>
    public static (long Start, long End) TidyStretch(TrackModel track, long start, long end, ProjectSession session)
    {
        long minimum = MinimumFrames(session);
        long Tidy(long at)
        {
            long best = at, distance = minimum;
            foreach (var c in track.Clips)
            {
                long length = LengthFramesOf(c, session);
                if (length <= 0) continue;
                long a = StartFrameOf(c, session);
                foreach (long edge in new[] { a, a + length })
                {
                    long d = Math.Abs(edge - at);
                    if (d < distance) { distance = d; best = edge; }
                }
            }
            return best;
        }
        return (Tidy(start), Tidy(end));
    }

    /// <summary>
    /// Empties a stretch of a track, leaving the gap: a section across an edge is cut back to it, one
    /// across the whole stretch is split around it, one inside it goes. Nothing moves.
    /// </summary>
    public static EditResult ClearStretch(TrackModel track, long start, long end, ProjectSession session)
    {
        (start, end) = TidyStretch(track, start, end, session);
        if (CopyStretch(track, start, end, session).Clips.Count == 0)
            return EditResult.No("There is nothing in the marked stretch.");
        ClearRange(track, start, end, session);
        Normalise(track);
        return new EditResult(true, $"Removed {SecondsOf(end - start, session):0.00}s. The gap is left as it is.");
    }

    /// <summary>
    /// Puts a copy of a stretch straight after itself, overwriting what is there — Ctrl+D for a
    /// marked stretch. The copy starts on the very frame the stretch ends, so a stretch with audio
    /// to its end makes a butt join, crossfaded like every repeat; a stretch ending in a gap repeats
    /// every stretch-length, gap and all.
    /// </summary>
    public static EditResult RepeatStretch(TrackModel track, long start, long end, ProjectSession session)
    {
        (start, end) = TidyStretch(track, start, end, session);
        var piece = CopyStretch(track, start, end, session);
        if (piece.Clips.Count == 0) return EditResult.No("There is nothing in the marked stretch to repeat.");
        if (piece.LengthFrames < MinimumFrames(session)) return EditResult.No("That stretch is too short to repeat.");

        var placed = Place(track, piece, end, session);
        return new EditResult(true, $"Repeated {SecondsOf(piece.LengthFrames, session):0.00}s at {TimelineSecondsOfFrame(track, end, session):0.00}s.", placed[0])
        {
            Placed = placed,
            Span = (end, end + piece.LengthFrames),
        };
    }

    /// <summary>
    /// Where one end of a stretch being marked lands near <paramref name="timelineSeconds"/>, as a
    /// frame of <paramref name="track"/>: snapped, within the snap distance, to the nearest section
    /// edge on any track or to the playhead in <paramref name="snap"/>; otherwise exactly there. An
    /// edge on the track itself is taken to its exact frame, so a stretch marked from one section's
    /// edge to another's cuts exactly there and leaves no sliver behind. Never before 0:00.
    /// </summary>
    public static long SnapStretchEnd(TrackModel track, double timelineSeconds,
                                      SnapSettings snap, ProjectSession session, out double? snappedTo)
    {
        snappedTo = null;
        double at = Math.Max(0, timelineSeconds);
        if (snap.Enabled)
        {
            var edge = Snapping.Nearest(Snapping.EdgesOf(session.Project.Tracks, session, null), at, snap);
            double edgeDistance = edge is { } e ? Math.Abs(e.TimelineSeconds - at) : double.PositiveInfinity;
            if (snap.Playhead is { } p && Math.Abs(p - at) <= snap.RadiusSeconds && Math.Abs(p - at) < edgeDistance)
            {
                snappedTo = p;
                return TrackFrameAt(track, p, session);
            }
            if (edge is { } hit)
            {
                snappedTo = hit.TimelineSeconds;
                return Snapping.FrameOn(track, hit, session);
            }
        }
        return TrackFrameAt(track, at, session);
    }

    // ---------------------------------------------------------------- the track's origin

    /// <summary>
    /// Moves a track's origin back by <paramref name="frames"/> of its own timebase, moving every
    /// section forward by the same whole number of frames so that nothing is heard to move.
    ///
    /// <para>
    /// Exact at the track's original tempo: every section starts on the same engine frame as
    /// before. At any other tempo the origin cannot land on a whole output frame and a whole track
    /// frame at once, so a section may move by up to one frame — about twenty microseconds.
    /// Every join between sections is untouched either way, because they all move together.
    /// </para>
    /// <para>
    /// It never moves further than the track's origin can go, which is back to 0:00. Asked for
    /// more, it used to shift every section anyway and pin the origin at zero — pushing the whole
    /// track later on the timeline, out of line with every other deck.
    /// </para>
    /// </summary>
    /// <returns>How many frames it actually moved: <paramref name="frames"/>, or fewer at 0:00.</returns>
    public static long ShiftOrigin(TrackModel track, long frames, ProjectSession session)
    {
        frames = Math.Min(frames, OriginRoomFrames(track, session));
        if (frames <= 0) return 0;
        var map = SecondsMapOf(track);                     // before the origin moves: it is measured from it
        foreach (var c in track.Clips)
            c.TrackStartSeconds = SecondsOf(StartFrameOf(c, session) + frames, session);
        // Warp markers are on the audio, in the same frames: they move with it.
        WarpMarkers.ShiftWithOrigin(track, frames, session);

        if (map is null)
        {
            double speed = Math.Max(0.01, track.Speed);
            track.TimelineOffsetSeconds = Math.Max(0, track.TimelineOffsetSeconds - SecondsOf(frames, session) / speed);
        }
        else
        {
            // Under tempo ramps the origin goes back by as much timeline as those frames take at the
            // tempo there. The ramps themselves sit on the timeline and do not move.
            track.TimelineOffsetSeconds = Math.Max(0, track.TimelineOffsetSeconds + map.RelAt(-SecondsOf(frames, session)));
        }
        return frames;
    }

    /// <summary>
    /// Moves the whole track along the timeline by <paramref name="frames"/> — its origin, so every
    /// section and warp marker (in the track's own seconds) goes with it, and its tempo ramps (on
    /// the timeline) are carried by the same amount — never earlier than 0:00. Nothing changes its
    /// place on the track. Sync's move (<see cref="BeatSync"/>). Whole frames, then seconds, like
    /// every position.
    /// </summary>
    /// <returns>How many frames it moved: <paramref name="frames"/>, or fewer at 0:00.</returns>
    public static long SlideTrack(TrackModel track, long frames, ProjectSession session)
    {
        long origin = session.SecondsToFrames(track.TimelineOffsetSeconds);
        frames = Math.Max(frames, -origin);
        if (frames == 0) return 0;
        double by = SecondsOf(frames, session);
        track.TimelineOffsetSeconds = SecondsOf(origin + frames, session);
        track.Ramps = track.Ramps.Select(r => r with { StartSeconds = r.StartSeconds + by, EndSeconds = r.EndSeconds + by }).ToList();
        return frames;
    }

    /// <summary>How far, in the track's own frames, its origin can move back before reaching 0:00.</summary>
    public static long OriginRoomFrames(TrackModel track, ProjectSession session)
        => SecondsMapOf(track) is { } map
            ? (long)Math.Floor(-map.PositionAt(-track.TimelineOffsetSeconds) * session.SampleRate + 1e-6)
            : (long)Math.Floor(track.TimelineOffsetSeconds * session.SampleRate * Math.Max(0.01, track.Speed) + 1e-6);

    /// <summary>
    /// Makes sure a section can be placed at <paramref name="timelineSeconds"/> on this track —
    /// that the point is not before where the track's timebase begins.
    ///
    /// <para>
    /// A track's origin is where its song was first dropped, and it used to be a wall: a section
    /// pasted or dragged before it was clamped to it, landing somewhere other than where it was
    /// put. The origin is bookkeeping, not something anyone chose, so it moves instead.
    /// </para>
    /// </summary>
    /// <returns>True when the origin moved.</returns>
    public static bool EnsureOriginAtOrBefore(TrackModel track, double timelineSeconds, ProjectSession session)
    {
        long at = TrackFrameAt(track, Math.Max(0, timelineSeconds), session);
        if (at >= 0) return false;
        ShiftOrigin(track, -at, session);
        return true;
    }

    // ---------------------------------------------------------------- empty tracks

    /// <summary>
    /// The settings that decide how a track plays a section — when it lands and what note it is —
    /// plus what the strip shows about the song. Not the EQ or the volume: those are mix decisions
    /// for the deck, and a fresh deck starts flat. The name is kept only so that
    /// <see cref="Restore"/> can put it back; adopting never renames a track.
    /// </summary>
    public sealed record DeckSettings(
        string Name, string SourcePath, double Speed, double Semitones, StretchMode Mode,
        bool PreserveFormants, double Bpm, string? BpmSource, string? Key, string? Camelot, string? KeySource,
        IReadOnlyList<TempoRamp> Ramps, IReadOnlyList<WarpMarker> Warps, double Origin)
    {
        /// <summary>
        /// The same tempo, pitch, tempo ramps and warp markers: a section moved between the two plays
        /// at the same feel. Warp markers are counted from the track's origin, so with any, the
        /// origins must agree too.
        /// </summary>
        public bool SameFeelAs(TrackModel t)
            => t.Speed == Speed && t.Semitones == Semitones && t.Mode == Mode && t.Ramps.SequenceEqual(Ramps)
               && t.Warps.SequenceEqual(Warps) && (Warps.Count == 0 || t.TimelineOffsetSeconds == Origin);
    }

    /// <summary>Whether a deck's settings carry tempo ramps or warp markers an empty track takes with them.</summary>
    public static bool CarriesTempoChanges(DeckSettings d) => d.Ramps.Count > 0 || d.Warps.Count > 0;

    /// <summary>"its tempo ramps", "its warp markers", or both, for a status message.</summary>
    public static string TempoChangesOf(DeckSettings d)
        => string.Join(", ", new[] { d.Ramps.Count > 0 ? "its tempo ramps" : null, d.Warps.Count > 0 ? "its warp markers" : null }.OfType<string>());

    public static DeckSettings SettingsOf(TrackModel t) => new(
        t.Name, t.SourcePath, t.Speed, t.Semitones, t.Mode, t.PreserveFormants,
        t.Bpm, t.BpmSource, t.Key, t.Camelot, t.KeySource, t.Ramps.ToArray(), t.Warps.ToArray(), t.TimelineOffsetSeconds);

    /// <summary>A track with no song of its own and nothing on it — one made with "empty track".</summary>
    public static bool IsEmptyDeck(TrackModel t) => t.Clips.Count == 0 && string.IsNullOrEmpty(t.SourcePath);

    private static readonly Regex AutoName = new(@"^Track \d+$", RegexOptions.CultureInvariant);

    /// <summary>True for the placeholder name an empty track is given, which nobody chose.</summary>
    public static bool IsAutoName(string name) => AutoName.IsMatch(name);

    /// <summary>
    /// Gives an empty track the tempo and pitch a section was playing at, so that dropping it there
    /// changes nothing about how it sounds or when it lands. A track that already has a song keeps
    /// its own: a section put there takes on that track's settings, as it always has.
    /// </summary>
    /// <returns>True when the track was empty and took the settings.</returns>
    public static bool Adopt(TrackModel target, DeckSettings from)
    {
        if (!IsEmptyDeck(target)) return false;

        target.SourcePath = from.SourcePath;
        target.Speed = from.Speed;
        target.Semitones = from.Semitones;
        target.Mode = from.Mode;
        target.PreserveFormants = from.PreserveFormants;
        target.Bpm = from.Bpm;
        target.BpmSource = from.BpmSource;
        target.Key = from.Key;
        target.Camelot = from.Camelot;
        target.KeySource = from.KeySource;
        // Its tempo ramps too: they are spans of the timeline, so the empty track then plays the very
        // speed profile the section was playing under.
        target.Ramps = from.Ramps.ToList();
        // And its warp markers. They sit on the song's audio, counted from that track's origin, so
        // the empty track takes the origin as well — it has nothing on it for the origin to move —
        // and the section then lands on the same frames, under the same warp.
        target.Warps = from.Warps.ToList();
        if (from.Warps.Count > 0) target.TimelineOffsetSeconds = from.Origin;
        // The name stays. A second deck holding part of a song is still a second deck, and two
        // tracks both called after the song would make every status message ambiguous.
        return true;
    }

    /// <summary>Puts a track back exactly as it was before it adopted anything.</summary>
    public static void Restore(TrackModel target, DeckSettings before)
    {
        target.Name = before.Name;
        target.SourcePath = before.SourcePath;
        target.Speed = before.Speed;
        target.Semitones = before.Semitones;
        target.Mode = before.Mode;
        target.PreserveFormants = before.PreserveFormants;
        target.Bpm = before.Bpm;
        target.BpmSource = before.BpmSource;
        target.Key = before.Key;
        target.Camelot = before.Camelot;
        target.KeySource = before.KeySource;
        target.Ramps = before.Ramps.ToList();
        target.Warps = before.Warps.ToList();
        target.TimelineOffsetSeconds = before.Origin;
    }

    // ---------------------------------------------------------------- making room

    /// <summary>
    /// Empties a span of the track's own frames: sections wholly inside it go, ones that straddle
    /// an edge are cut back to it, and one that spans the whole range is split around it. Every
    /// cut lands on the span's own frames, so whatever is put there abuts its neighbours exactly.
    /// </summary>
    /// <returns>How many sections were cut back or removed.</returns>
    internal static int ClearRange(TrackModel track, long start, long end, ProjectSession session,
                                   ClipModel? except = null, IReadOnlySet<ClipModel>? exceptAll = null)
    {
        int touched = 0;
        var cut = new List<ClipModel>();
        foreach (var c in track.Clips.ToList())
        {
            if (ReferenceEquals(c, except) || exceptAll?.Contains(c) == true) continue;
            long length = LengthFramesOf(c, session);
            if (length <= 0) continue;                          // no audio: nothing to collide with

            long cStart = StartFrameOf(c, session);
            long cEnd = cStart + length;
            if (cEnd <= start || cStart >= end) continue;       // clear of the range
            touched++;

            if (cStart >= start && cEnd <= end) { track.Clips.Remove(c); continue; }

            long source = SourceStartFrameOf(c, session);
            if (cStart < start && cEnd > end)
            {
                // Straddles the whole range: keep the head, and add the tail back after it.
                var tail = c.Clone();
                tail.Id = Guid.NewGuid();
                tail.TrackStartSeconds = SecondsOf(end, session);
                tail.SourceStartSeconds = SecondsOf(source + (end - cStart), session);
                tail.FadeInSeconds = 0;
                tail.CrossfadeSeconds = 0;                                 // a new start: the standard
                track.Clips.Add(tail);
                cut.Add(tail);

                c.SourceEndSeconds = SecondsOf(source + (start - cStart), session);
                c.FadeOutSeconds = 0;
                cut.Add(c);
                continue;
            }

            if (cStart < start)                                            // overlaps the left edge
            {
                c.SourceEndSeconds = SecondsOf(source + (start - cStart), session);
                c.FadeOutSeconds = 0;
            }
            else                                                           // overlaps the right edge
            {
                c.SourceStartSeconds = SecondsOf(source + (end - cStart), session);
                c.TrackStartSeconds = SecondsOf(end, session);
                c.FadeInSeconds = 0;
                c.CrossfadeSeconds = 0;                                    // a new start: the standard
            }
            cut.Add(c);
        }

        // Only what was just cut can have become a sliver. A section whose file is missing reads
        // as zero length too, and deleting it for that would lose it for good once the file is back.
        long minimum = MinimumFrames(session);
        foreach (var c in cut)
            if (LengthFramesOf(c, session) < minimum) track.Clips.Remove(c);
        return touched;
    }

    /// <summary>Keeps the list in playing order, which everything downstream assumes.</summary>
    public static void Normalise(TrackModel track)
        => track.Clips.Sort((a, b) => a.TrackStartSeconds.CompareTo(b.TrackStartSeconds));
}
