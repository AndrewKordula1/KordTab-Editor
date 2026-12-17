// KordTab Editor — repeat unfolding for MIDI export and playback.
//
// C# translation of the repeat state machine in
// (c) TuxGuitar authors, GNU Lesser General Public License v2.1 (LGPL-2.1).
// C# translation by Andrew Kordula, 2026.
// Translated from:
//   (process(), finished(), shouldPlay(), getIndex(), getRepeatMove())
// and the parse() loop in:
//   (which reads getIndex()/getRepeatMove() BEFORE each process() call and
//   keeps the measure when shouldPlay() is true afterwards).
//
// Semantics reproduced here, exactly:
//   * The first measure is a default repeat open; a repeat close with no
//     open repeats from measure 1.
//   * RepeatClose N means the section plays N+1 times in total (the
//     counter counts jumps back, and the close is taken while
//     repeatNumber < repeatClose).
//   * Alternate endings are a bitmask (bit n = ending n+1): an ending
//     measure plays only on the pass whose number matches its bit
//     (pass 0 = 1st ending, pass 1 = 2nd ending, ...). A skipped ending
//     shifts the timeline back by its length; a close on a skipped ending
//     clears the current alternative. The close is normally on the FIRST
//     ending measure; the later endings carry no close.
//   * A close is ignored when it is the last measure of a loop range, so
//     a looped range ends cleanly instead of jumping back.
//   * Measures before the loop start do not move the timeline
//     (repeatMove is reset to 0 until the range starts).
//
// DEVIATION (deliberate, nesting): controller keeps ONE repeat
// frame, so when an inner repeat closes, its "repeat finished" branch
// clears the repeat state and an enclosing repeat's close is then
// ignored — the outer section plays once. KordTab keeps a STACK of
// frames, one per open repeat, so nested repeats unfold fully: the
// inner section repeats inside every pass of the outer section. All
// non-nested behaviour (simple repeats, alternate endings, loop ranges,
// the close-on-both-endings quirk, lone closes) matches the reference behaviour —
// those cases are the ones to cross-check against the reference
// repeat controller. A second, smaller deviation:
// The counters reset when a repeat-open measure is met for the
// first time (index > lastIndex); here a frame is pushed the first time
// a measure is met and kept on re-entry, which is the same thing —
// except that after an outer jump-back the inner open gets a FRESH
// frame (a single-level controller would reuse the outer pass number, so the inner section
// would not repeat on later outer passes).
//
// Safety: a malformed structure (e.g. a repeat count in the millions)
// can never loop forever — the walk is capped, and on exceeding the cap
// the song falls back to playing every measure in range once, in order
// (FellBackToLinear). The fallback also covers a close count so large
// the section would play an absurd number of times.

using System;
using System.Collections.Generic;
using KordTab.Models;

namespace KordTab.Midi;

/// <summary>One played occurrence of a measure: the 0-based measure index
/// plus the tick offset (<see cref="RepeatUnfolding"/> "move") to add to
/// that measure's absolute beat starts, so the unfolded timeline is
/// contiguous. The occurrence starts at
/// <c>header.Start + Move</c> in absolute legacy ticks.</summary>
public sealed record MeasureOccurrence(int MeasureIndex, long Move);

/// <summary>Result of <see cref="RepeatUnfolding.Unfold"/>.</summary>
public sealed record UnfoldResult(
    IReadOnlyList<MeasureOccurrence> Occurrences,
    /// <summary>True when the walk exceeded its safety cap and fell back to playing each measure in range once.</summary>
    bool FellBackToLinear);

/// <summary>
/// Unfolds repeats (open/close + alternate endings) into the flat list of
/// measure occurrences that MIDI export and playback render, the way
/// MidiRepeatController does — with a stack of frames so
/// nested repeats unfold fully (see the file header).
/// </summary>
public static class RepeatUnfolding
{
    /// <summary>Maximum process() steps before falling back to linear playback. A real song needs a few hundred.</summary>
    public const int MaxUnfoldIterations = 200_000;

    /// <summary>Maximum emitted occurrences before falling back to linear playback.</summary>
    public const int MaxOccurrences = 100_000;

    /// <summary>
    /// Unfolds the song's repeats into measure occurrences, in play order.
    /// <paramref name="startMeasure"/> / <paramref name="endMeasure"/> are
 /// 1-based inclusive measure numbers bounding a loop range (
    /// sHeader/eHeader); -1 means unbounded (the whole song). Measures
    /// outside the range are not emitted. The first occurrence of the
    /// range always has Move 0, so the range's unfolded timeline starts at
    /// that measure's own start.
    /// </summary>
    public static UnfoldResult Unfold(Song song, int startMeasure = -1, int endMeasure = -1)
    {
        ArgumentNullException.ThrowIfNull(song);
        int count = song.MeasureHeaders.Count;
        if (count == 0) return new UnfoldResult(Array.Empty<MeasureOccurrence>(), false);

        int s = startMeasure < 0 ? 1 : Math.Clamp(startMeasure, 1, count);
        int e = endMeasure < 0 ? count : Math.Clamp(endMeasure, 1, count);
        if (e < s) return new UnfoldResult(Array.Empty<MeasureOccurrence>(), false);

        var occurrences = new List<MeasureOccurrence>();
        var frames = new List<RepeatFrame>();
        long move = 0;
        int pc = 0; // 0-based index into MeasureHeaders (index)
        int iterations = 0;
        bool fellBack = false;

        while (pc < count)
        {
            if (++iterations > MaxUnfoldIterations || occurrences.Count > MaxOccurrences)
            {
                fellBack = true;
                break;
            }

            var header = song.MeasureHeaders[pc];
            int indexBefore = pc;
            long moveBefore = move;
            bool shouldPlay = true;

            // process(): parsing is finished for measures past the loop end.
            if (endMeasure >= 0 && header.Number > e)
            {
                pc++;
                continue;
            }

            // the first measure, and the loop-start measure, are
            // implicit repeat opens (this overwrites any pre-range repeat
            // state — hence discardEarlier: true).
            if ((startMeasure >= 0 && header.Number == s) || header.Number == 1)
                EnsureFrame(frames, pc, header.Start, discardEarlier: true);
            if (header.RepeatOpen)
                EnsureFrame(frames, pc, header.Start, discardEarlier: false);

            var frame = frames.Count > 0 ? frames[^1] : null;
            if (!header.RepeatOpen && frame != null)
            {
                // update current repeat alternative; an ending measure
                // plays only when its bit matches the current pass number.
                if (frame.Alternative == 0)
                    frame.Alternative = header.RepeatAlternative;
                if (frame.Alternative > 0 && (frame.Alternative & (1 << frame.Pass)) == 0)
                {
                    move -= header.GetLength();
                    if (header.RepeatClose > 0)
                        frame.Alternative = 0;
                    shouldPlay = false;
                }
            }

            if (shouldPlay)
            {
                // repeat close (ignored when it is the last measure in
                // the loop range, so the loop ends cleanly).
                if (frame != null && header.RepeatClose > 0 && (endMeasure < 0 || header.Number < e))
                {
                    if (frame.Pass < header.RepeatClose || frame.Alternative > 0)
                    {
                        move += (header.Start + header.GetLength()) - frame.StartTick;
                        // Drop any frames above this one (they belong to an
                        // abandoned inner pass) and jump back to its start.
                        while (frames.Count > 0 && frames[^1] != frame)
                            frames.RemoveAt(frames.Count - 1);
                        pc = frame.StartIndex - 1; // pc++ below re-enters the repeat start
                        frame.Pass++;
                        frame.Alternative = 0;
                    }
                    else
                    {
 // "repeat finished" branch clears the repeat
                        // state; here that means popping this frame, so an
                        // enclosing frame (nested repeat) survives.
                        frames.RemoveAt(frames.Count - 1);
                    }
                }
            }
            pc++;

            // measures outside the loop range do not play, and no
            // repeat move accumulates before the range starts.
            if ((startMeasure >= 0 && header.Number < s) || (endMeasure >= 0 && header.Number > e))
                shouldPlay = false;
            if (startMeasure >= 0 && header.Number < s)
                move = 0;

            if (shouldPlay)
                occurrences.Add(new MeasureOccurrence(indexBefore, moveBefore));
        }

        if (fellBack)
            return new UnfoldResult(LinearOccurrences(song, s, e), true);
        return new UnfoldResult(occurrences, false);
    }

    /// <summary>
    /// The unfolded start (absolute legacy tick) of an occurrence, i.e.
    /// where it begins on the unfolded timeline.
    /// </summary>
    public static long UnfoldedStart(Song song, MeasureOccurrence occurrence)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(occurrence);
        var header = song.MeasureHeaders[occurrence.MeasureIndex];
        return header.Start + occurrence.Move;
    }

    /// <summary>
    /// The unfolded end (exclusive, absolute legacy tick) of an occurrence.
    /// </summary>
    public static long UnfoldedEnd(Song song, MeasureOccurrence occurrence)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(occurrence);
        var header = song.MeasureHeaders[occurrence.MeasureIndex];
        return header.Start + occurrence.Move + header.GetLength();
    }

    /// <summary>
    /// Maps an unfolded absolute tick back to the original absolute tick
    /// of the same instant inside its measure (for the staff cursor):
    /// the measure's own start plus the offset inside the occurrence.
    /// Returns -1 when the tick is outside every occurrence.
    /// </summary>
    public static long OriginalTickAtUnfoldedTick(Song song, IReadOnlyList<MeasureOccurrence> occurrences, long unfoldedTick)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(occurrences);
        foreach (var occ in occurrences)
        {
            long start = UnfoldedStart(song, occ);
            long end = UnfoldedEnd(song, occ);
            if (unfoldedTick >= start && unfoldedTick < end)
                return song.MeasureHeaders[occ.MeasureIndex].Start + (unfoldedTick - start);
        }
        return -1;
    }

    /// <summary>One occurrence per measure in range, in order, with moves
    /// that keep the timeline contiguous (move 0 when the headers already
    /// are, as usual). The safe fallback for malformed repeat structures.</summary>
    public static IReadOnlyList<MeasureOccurrence> LinearOccurrences(Song song, int startMeasure = -1, int endMeasure = -1)
    {
        ArgumentNullException.ThrowIfNull(song);
        int count = song.MeasureHeaders.Count;
        if (count == 0) return Array.Empty<MeasureOccurrence>();
        int s = startMeasure < 0 ? 1 : Math.Clamp(startMeasure, 1, count);
        int e = endMeasure < 0 ? count : Math.Clamp(endMeasure, 1, count);
        if (e < s) return Array.Empty<MeasureOccurrence>();

        var list = new List<MeasureOccurrence>();
        long running = song.MeasureHeaders[s - 1].Start;
        for (int i = s - 1; i <= e - 1; i++)
        {
            var header = song.MeasureHeaders[i];
            list.Add(new MeasureOccurrence(i, running - header.Start));
            running += header.GetLength();
        }
        return list;
    }

    /// <summary>
    /// Makes sure a repeat frame exists for the measure at
    /// <paramref name="index"/>. Re-entering an open measure keeps its
    /// frame (counters included — they are only reset the first time
    /// through, and a fresh frame starts at 0 anyway); frames above the
    /// re-entered one are dropped. With
    /// <paramref name="discardEarlier"/> (the implicit open: first
    /// measure / loop-start measure) any earlier frames are discarded,
    /// matching the overwrite of the repeat start there.
    /// </summary>
    private static void EnsureFrame(List<RepeatFrame> frames, int index, long startTick, bool discardEarlier)
    {
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            if (frames[i].StartIndex == index)
            {
                frames.RemoveRange(i + 1, frames.Count - (i + 1));
                return;
            }
        }
        if (discardEarlier) frames.Clear();
        frames.Add(new RepeatFrame(index, startTick));
    }

    /// <summary>One open repeat: where it starts, which pass we are on
 /// (repeatNumber, 0-based), and the current alternative-ending
 /// mask (repeatAlternative, 0 = none loaded yet).</summary>
    private sealed class RepeatFrame
    {
        public RepeatFrame(int startIndex, long startTick)
        {
            StartIndex = startIndex;
            StartTick = startTick;
        }

        public int StartIndex { get; }
        public long StartTick { get; }
        public int Pass { get; set; }
        public int Alternative { get; set; }
    }
}
