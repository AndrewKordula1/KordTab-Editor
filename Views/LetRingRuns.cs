// KordTab Editor — a guitar tab editor.
// Copyright (C) 2026 Andrew Kordula
//
// This program is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this program; if not, write to the Free Software
// Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA 02110-1301 USA.
//

// Let-ring run detection for the staff view. A run of consecutive
// beats whose voice carries the let-ring effect renders as one "L.R"
// label with a dashed line over the whole run instead of a stamp on
// every note; the view computes runs per system (row), so a run never
// crosses a row break — the next row's segment starts with a fresh
// label. Kept free of layout types so the detection rules can be
// tested directly.
//
// Palm mute renders its runs exactly the same way in its own lane
// (one "P.M" label plus the dashed line), so the detection is shared:
// the beat-level Compute takes the per-beat effect test as a
// predicate, with BeatHasLetRing / BeatHasPalmMute as the two tests.

using System;
using System.Collections.Generic;
using System.Linq;
using KordTab.Models;

namespace KordTab.Views;

/// <summary>One maximal run of consecutive let-ring beats within a
/// flat beat sequence: the beats at indices
/// [StartIndex, StartIndex + Length).</summary>
public readonly record struct LetRingRun(int StartIndex, int Length)
{
    /// <summary>Index of the run's last beat.</summary>
    public int EndIndex => StartIndex + Length - 1;

    /// <summary>A run of one beat renders as the plain "L.R" stamp,
    /// with no dashed line.</summary>
    public bool IsSingleton => Length == 1;
}

/// <summary>Run detection over per-beat let-ring flags, or directly
/// over a flat list of beats for one voice.</summary>
public static class LetRingRuns
{
    /// <summary>True when the beat's given voice holds at least one
    /// note with the let-ring effect. An out-of-range voice index and
    /// a voiceless beat both read as no ring.</summary>
    public static bool BeatHasLetRing(Beat beat, int voiceIndex)
        => voiceIndex >= 0 && voiceIndex < beat.Voices.Length
           && beat.Voices[voiceIndex].Notes.Any(n => n.Effect.LetRing);

    /// <summary>True when the beat's given voice holds at least one
    /// note with the palm-mute effect. The same "effect beat"
    /// definition as BeatHasLetRing, applied to palm mute.</summary>
    public static bool BeatHasPalmMute(Beat beat, int voiceIndex)
        => voiceIndex >= 0 && voiceIndex < beat.Voices.Length
           && beat.Voices[voiceIndex].Notes.Any(n => n.Effect.PalmMute);

    /// <summary>The maximal runs of consecutive true flags, in
    /// order. Any false flag (a plain note, a rest, an empty voice)
    /// ends the run it follows.</summary>
    public static List<LetRingRun> Compute(IReadOnlyList<bool> ringBeats)
    {
        var runs = new List<LetRingRun>();
        var i = 0;
        while (i < ringBeats.Count)
        {
            if (!ringBeats[i]) { i++; continue; }
            var start = i;
            while (i < ringBeats.Count && ringBeats[i]) i++;
            runs.Add(new LetRingRun(start, i - start));
        }
        return runs;
    }

    /// <summary>Runs over a flat beat list for one voice, using the
    /// given per-beat effect test. The staff view calls this once per
    /// system with that system's beats in score order, which is what
    /// keeps runs from crossing row breaks; within a system the beats
    /// may span several measures.</summary>
    public static List<LetRingRun> Compute(IReadOnlyList<Beat> beats, int voiceIndex,
        Func<Beat, int, bool> hasEffect)
    {
        var flags = new bool[beats.Count];
        for (var i = 0; i < beats.Count; i++)
            flags[i] = hasEffect(beats[i], voiceIndex);
        return Compute(flags);
    }

    /// <summary>Let-ring runs over a flat beat list for one voice
    /// (Compute with the BeatHasLetRing test).</summary>
    public static List<LetRingRun> Compute(IReadOnlyList<Beat> beats, int voiceIndex)
        => Compute(beats, voiceIndex, BeatHasLetRing);
}
