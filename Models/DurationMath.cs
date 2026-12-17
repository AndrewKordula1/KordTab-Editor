// Copyright (C) 2026 Andrew Kordula
// SPDX-License-Identifier: LGPL-2.1-only
using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>Shared duration arithmetic used by the file-format
/// importers/exporters, so every path derives a Duration from a tick
/// count the same way (the MIDI importer's and the GP
/// exporter's FitDuration copies were identical by coincidence, and
/// the GPIF parser's nearest-match variant diverged from both).</summary>
public static class DurationMath
{
    /// <summary>The largest supported duration (value, dots and tuplet
    /// division considered) whose precise time fits in
    /// <paramref name="ticks"/> — never overshoots the available
    /// time, with one documented exception: for a sub-64th input
    /// (0 ticks, or 1 legacy tick = 60 precise ticks) nothing fits,
    /// and the fallback is a plain 64th, which DOES overshoot such a
    /// gap. Callers splitting real time must guard sub-64th gaps
    /// themselves (the MIDI importer does); the fallback exists so a
    /// duration is always returned.</summary>
    public static Duration FitDuration(long ticks)
    {
        long precise = Duration.ToPreciseTime(Math.Max(0, ticks));
        Duration? best = null;
        long bestTime = -1;
        foreach (int value in new[] { Duration.Whole, Duration.Half, Duration.Quarter, Duration.Eighth, Duration.Sixteenth, Duration.ThirtySecond, Duration.SixtyFourth })
        {
            foreach (var division in DivisionType.DivisionTypes)
            {
                foreach (var (dotted, doubleDotted) in new[] { (false, false), (true, false), (false, true) })
                {
                    var d = new Duration { Value = value, Dotted = dotted, DoubleDotted = doubleDotted };
                    d.Division = division.Clone();
                    long pt = d.GetPreciseTime();
                    if (pt <= precise && pt > bestTime) { bestTime = pt; best = d; }
                }
            }
        }
        return best ?? new Duration { Value = Duration.SixtyFourth };
    }

    /// <summary>Every supported duration (all values × divisions × dot
    /// states), deduplicated by precise time, longest first.</summary>
    public static List<Duration> AllDurations()
    {
        var list = new List<Duration>();
        var seen = new HashSet<long>();
        foreach (int value in new[] { Duration.Whole, Duration.Half, Duration.Quarter, Duration.Eighth, Duration.Sixteenth, Duration.ThirtySecond, Duration.SixtyFourth })
        {
            foreach (var division in DivisionType.DivisionTypes)
            {
                foreach (var (dotted, doubleDotted) in new[] { (false, false), (true, false), (false, true) })
                {
                    var d = new Duration { Value = value, Dotted = dotted, DoubleDotted = doubleDotted };
                    d.Division = division.Clone();
                    if (seen.Add(d.GetPreciseTime())) list.Add(d);
                }
            }
        }
        list.Sort((a, b) => b.GetPreciseTime().CompareTo(a.GetPreciseTime()));
        return list;
    }

    /// <summary>Splits a precise-time length into durations from
    /// <paramref name="candidateDurations"/> summing EXACTLY to it, or
    /// returns null when no combination does. The one shared splitter:
    /// previously Duration.SplitPreciseDuration,
    /// SongEditor.SplitPreciseDuration and SongManager.SplitRestGap
    /// were three diverged copies — a greedy pair and one backtracking
    /// version — so a gap one path filled exactly could be rejected by
    /// another. This splitter tries the greedy longest-first pass
    /// first (identical results wherever greedy already worked) and
    /// falls back to a memoized backtracking search, so it succeeds
    /// on a strict superset of the old inputs.
    ///
    /// <paramref name="preferred"/>, when given, fills as much of the
    /// length as it divides evenly first (so a quarter shortened to an
    /// eighth is refilled with eighth rests); it is only used when its
    /// time fits <paramref name="maxCandidateTime"/>.
    /// <paramref name="maxCandidateTime"/> caps candidate durations
    /// (the Duration.SplitPreciseDuration maxTime parameter).</summary>
    public static List<Duration>? SplitExact(long preciseLength, IEnumerable<Duration> candidateDurations,
        Duration? preferred = null, long maxCandidateTime = long.MaxValue)
    {
        if (preciseLength <= 0) return new List<Duration>();
        var result = new List<Duration>();
        long remaining = preciseLength;
        if (preferred != null)
        {
            long prefTime = preferred.GetPreciseTime();
            if (prefTime > 0 && prefTime <= maxCandidateTime)
            {
                long count = remaining / prefTime;
                for (long i = 0; i < count; i++) result.Add(preferred.Clone());
                remaining -= count * prefTime;
            }
        }
        if (remaining == 0) return result;

        // Candidates: positive time, within the cap, deduplicated by
        // time, longest first.
        var candidates = new List<(Duration Duration, long Time)>();
        var seen = new HashSet<long>();
        foreach (var d in candidateDurations)
        {
            long t = d.GetPreciseTime();
            if (t > 0 && t <= maxCandidateTime && seen.Add(t)) candidates.Add((d, t));
        }
        candidates.Sort((a, b) => b.Time.CompareTo(a.Time));

        // Greedy pass: longest-first, exactly what the old greedy
        // splitters did.
        var greedy = new List<Duration>();
        long greedyRemaining = remaining;
        while (greedyRemaining > 0)
        {
            Duration? fit = null;
            long fitTime = 0;
            foreach (var (d, t) in candidates)
                if (t <= greedyRemaining) { fit = d; fitTime = t; break; }
            if (fit == null) break;
            greedy.Add(fit.Clone());
            greedyRemaining -= fitTime;
        }
        if (greedyRemaining == 0)
        {
            result.AddRange(greedy);
            return result;
        }

        // Backtracking pass with a failed-remainder memo (the old
        // SplitRestGap algorithm): finds exact splits greedy misses.
        var tail = new List<Duration>();
        var failed = new HashSet<long>();
        if (!FillGap(remaining)) return null;
        result.AddRange(tail);
        return result;

        bool FillGap(long rem)
        {
            if (rem == 0) return true;
            if (failed.Contains(rem)) return false;
            foreach (var (d, t) in candidates)
            {
                if (t > rem) continue;
                tail.Add(d);
                if (FillGap(rem - t)) return true;
                tail.RemoveAt(tail.Count - 1);
            }
            failed.Add(rem);
            return false;
        }
    }
}
