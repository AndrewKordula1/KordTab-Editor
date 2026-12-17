// KordTab Editor — triplet-feel (swing) timing for MIDI export and playback.
//
// C# translation of checkTripletFeel() (plus its
// getNextBeat()/getPreviousBeat() helpers and the MidiTickHelper it
// returns) in:
// (c) TuxGuitar authors, GNU Lesser General Public License v2.1 (LGPL-2.1).
// C# translation by Andrew Kordula, 2026.
//
// How the swing works: in a measure with triplet feel, a pair of plain
// eighth notes (or sixteenths, for sixteenth feel) is played as a
// triplet quarter + triplet eighth — the first note of the pair keeps
// its start and stretches to 2/3 of a quarter (640 ticks at 960/quarter),
// the second note starts 160 ticks late (at the triplet boundary) and
// lasts 1/3 of a quarter (320 ticks). The pair therefore occupies the
// same total time as two straight eighths. Notes of any other duration
// are untouched, and so are eighth notes that are not part of a pair
// (e.g. an eighth followed by a quarter keeps straight timing).
//
// Faithful quirks, kept:
//   * The pair test looks only inside the same measure (a pair split
//     across a barline still swings, because "no next/previous beat"
//     counts as a pair — see below).
//   * A lone eighth (no next beat in the measure, or a gap before the
//     next beat) still stretches / shifts as if it were half of a pair.
//   * The on/off-beat test uses the beat's ABSOLUTE start
//     (bStart % QUARTER_TIME). In 4/4, 3/4, 2/4,
//     6/8 etc. — any metre whose bars are a whole number of quarters
//     long — that is the same as the position inside the bar; in odd
//     metres such as 3/8 or 5/8 the bar starts drift against the
//     quarter grid and the test misfires there too. This implementation
//     keeps that behaviour rather than silently diverging from it.
//   * Only the voice's own duration decides: a pair is recognised
//     per voice (voice 0 and voice 1 swing independently).

using System;
using System.Collections.Generic;
using KordTab.Models;

namespace KordTab.Midi;

/// <summary>
/// Applies triplet feel to one voice: returns the swung
/// (start, duration) in absolute legacy ticks, with NO repeat move
/// applied — the caller adds the occurrence's move afterwards, so swing
/// is applied after unfolding, on the final event sequence.
/// Returns the voice's straight start/duration unchanged when the
/// measure has no triplet feel or the voice is not a plain eighth
/// (eighth feel) / sixteenth (sixteenth feel).
/// </summary>
public static class TripletFeel
{
    /// <summary>Swung start and duration for a voice (absolute legacy ticks, no repeat move).</summary>
    public static (long Start, long Duration) Apply(Voice voice)
    {
        ArgumentNullException.ThrowIfNull(voice);
        var beat = voice.Beat;
        var measure = beat?.Measure;
        if (beat == null || measure == null)
            return (beat?.EffectiveStart ?? 0, voice.Duration.GetTime());

        long bStart = beat.EffectiveStart;
        long bDuration = voice.Duration.GetTime();
        int feel = measure.TripletFeel;

        if (feel == MeasureHeader.TripletFeelEighth
            && voice.Duration.IsEqual(Plain(Duration.Eighth)))
        {
            // First note of the pair: on a quarter-note boundary.
            if (bStart % Duration.QuarterTime == 0)
            {
                var next = NextVoice(measure, beat, voice.Index);
                if (next == null
                    || next.Beat!.EffectiveStart > bStart + voice.Duration.GetTime()
                    || next.Duration.IsEqual(Plain(Duration.Eighth)))
                {
                    // Triplet eighth * 2 = a triplet quarter (640 ticks).
                    bDuration = TripletDuration(Duration.Eighth).GetTime() * 2;
                }
            }
            // Second note of the pair: on an eighth-note (off-beat) boundary.
            else if (bStart % (Duration.QuarterTime / 2) == 0)
            {
                var prev = PreviousVoice(measure, beat, voice.Index);
                if (prev == null
                    || prev.Beat!.EffectiveStart < bStart - voice.Duration.GetTime()
                    || prev.Duration.IsEqual(Plain(Duration.Eighth)))
                {
                    long tripletEighth = TripletDuration(Duration.Eighth).GetTime();
                    bStart = (bStart - voice.Duration.GetTime()) + (tripletEighth * 2);
                    bDuration = tripletEighth;
                }
            }
        }
        else if (feel == MeasureHeader.TripletFeelSixteenth
            && voice.Duration.IsEqual(Plain(Duration.Sixteenth)))
        {
            // First note of the pair: on an eighth-note boundary.
            if (bStart % (Duration.QuarterTime / 2) == 0)
            {
                var next = NextVoice(measure, beat, voice.Index);
                if (next == null
                    || next.Beat!.EffectiveStart > bStart + voice.Duration.GetTime()
                    || next.Duration.IsEqual(Plain(Duration.Sixteenth)))
                {
                    bDuration = TripletDuration(Duration.Sixteenth).GetTime() * 2;
                }
            }
            // Second note of the pair: on a sixteenth-note boundary.
            else if (bStart % (Duration.QuarterTime / 4) == 0)
            {
                var prev = PreviousVoice(measure, beat, voice.Index);
                if (prev == null
                    || prev.Beat!.EffectiveStart < bStart - voice.Duration.GetTime()
                    || prev.Duration.IsEqual(Plain(Duration.Sixteenth)))
                {
                    long tripletSixteenth = TripletDuration(Duration.Sixteenth).GetTime();
                    bStart = (bStart - voice.Duration.GetTime()) + (tripletSixteenth * 2);
                    bDuration = tripletSixteenth;
                }
            }
        }

        return (bStart, bDuration);
    }

    private static Duration Plain(int value) => new() { Value = value };

 /// <summary>A triplet note value: the value with a 3-in-the-time-of-2 division (setEnters(3)/setTimes(2)).</summary>
    private static Duration TripletDuration(int value)
        => new() { Value = value, Division = new DivisionType(3, 2) };

 /// <summary>Beats of a measure, ordered by start (measure beat list is kept in start order).</summary>
    private static List<Beat> SortedBeats(Measure measure)
    {
        var beats = new List<Beat>(measure.Beats);
        beats.Sort((a, b) => a.EffectiveStart.CompareTo(b.EffectiveStart));
        return beats;
    }

    /// <summary>
    /// Next beat: the nearest later beat in the same measure whose
    /// voice <paramref name="voiceIndex"/> is non-empty, or null.
    /// </summary>
    private static Voice? NextVoice(Measure measure, Beat beat, int voiceIndex)
    {
        var beats = SortedBeats(measure);
        int bIndex = beats.IndexOf(beat);
        if (bIndex < 0) return null;
        Voice? next = null;
        for (int b = bIndex + 1; b < beats.Count; b++)
        {
            var current = beats[b];
            if (current.EffectiveStart > beat.EffectiveStart && !current.Voices[voiceIndex].IsEmpty)
            {
                if (next == null || current.EffectiveStart < next.Beat!.EffectiveStart)
                    next = current.Voices[voiceIndex];
            }
        }
        return next;
    }

    /// <summary>
    /// Previous beat: the nearest earlier beat in the same measure
    /// whose voice <paramref name="voiceIndex"/> is non-empty, or null.
    /// </summary>
    private static Voice? PreviousVoice(Measure measure, Beat beat, int voiceIndex)
    {
        var beats = SortedBeats(measure);
        int bIndex = beats.IndexOf(beat);
        if (bIndex < 0) return null;
        Voice? previous = null;
        for (int b = bIndex - 1; b >= 0; b--)
        {
            var current = beats[b];
            if (current.EffectiveStart < beat.EffectiveStart && !current.Voices[voiceIndex].IsEmpty)
            {
                if (previous == null || current.EffectiveStart > previous.Beat!.EffectiveStart)
                    previous = current.Voices[voiceIndex];
            }
        }
        return previous;
    }
}
