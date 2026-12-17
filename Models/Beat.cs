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

// KordTab Editor — beat/voice/duration model.
//
// The dual time system is implemented in full: legacy ticks
// (960/quarter) and precise units (WHOLE_PRECISE_DURATION = 11,531,520).
// Note: the precise quarter / song start is sometimes written as
// 2,883,880 (a typo). The math gives 960 * 11,531,520 / 3840 = 2,882,880,
// and that is what is used here (Duration.PreciseStartingPoint).

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>Tuplet division: <see cref="Enters"/> notes in the time of
/// <see cref="Times"/> (e.g. triplet = 3 in the time of 2)..</summary>
public class DivisionType
{
    public static readonly DivisionType Normal = new(1, 1);
    public static readonly DivisionType[] DivisionTypes =
    {
        new(1, 1), new(3, 2), new(5, 4), new(6, 4), new(7, 4),
        new(9, 8), new(10, 8), new(11, 8), new(12, 8), new(13, 8),
    };

    public int Enters { get; set; }
    public int Times { get; set; }

    public DivisionType() { Enters = 1; Times = 1; }
    public DivisionType(int enters, int times) { Enters = enters; Times = times; }

    public long ConvertTime(long time) => time * Times / Enters;
    public void CopyFrom(DivisionType other) { Enters = other.Enters; Times = other.Times; }
    public bool IsEqual(DivisionType other) => Enters == other.Enters && Times == other.Times;
    public bool IsNormal => Enters == 1 && Times == 1;
    public DivisionType Clone() => new(Enters, Times);

    public static DivisionType? FromEntersTimes(int enters, int times)
    {
        foreach (var d in DivisionTypes)
            if (d.Enters == enters && d.Times == times) return d.Clone();
        return null;
    }
}

/// <summary>Note duration.
/// Value is the denominator: 1 = whole, 2 = half, 4 = quarter, 8, 16, 32, 64.</summary>
public class Duration
{
    public const long QuarterTime = 960; // legacy ticks per quarter note
    public const long WholePreciseDuration = 11_531_520; // LCM of all tuplet denominators, x4 for dots
    public const int Whole = 1;
    public const int Half = 2;
    public const int Quarter = 4;
    public const int Eighth = 8;
    public const int Sixteenth = 16;
    public const int ThirtySecond = 32;
    public const int SixtyFourth = 64;

    public int Value { get; set; } = Quarter;
    public bool Dotted { get; set; }
    public bool DoubleDotted { get; set; }
    public DivisionType Division { get; set; } = new();

    public static long ToTime(long preciseTime) => QuarterTime * Quarter * preciseTime / WholePreciseDuration;
    public static long ToPreciseTime(long ticks) => ticks * WholePreciseDuration / (QuarterTime * Quarter);
    public static long StartingPoint => QuarterTime;
    public static long PreciseStartingPoint => ToPreciseTime(StartingPoint);

    /// <summary>Duration in legacy ticks (rounding possible for tuplets).</summary>
    public long GetTime()
    {
        // NOTE: multiply before dividing — (4 / Value) in integer math is 0
        // for 8ths and shorter, which used to make GetTime() return 0 and
        // drop those beats from MIDI export entirely.
        long time = QuarterTime * 4 / Value;
        if (Dotted) time += time / 2;
        else if (DoubleDotted) time += time * 3 / 4;
        return Division.ConvertTime(time);
    }

    /// <summary>Duration in precise units (exact for all supported tuplets).</summary>
    public long GetPreciseTime()
    {
        long time = WholePreciseDuration / Value;
        if (Dotted) time = time * 3 / 2;
        else if (DoubleDotted) time = time * 7 / 4;
        return Division.ConvertTime(time);
    }

    public void CopyFrom(Duration other)
    {
        Value = other.Value; Dotted = other.Dotted; DoubleDotted = other.DoubleDotted;
        Division.CopyFrom(other.Division);
    }

    public bool IsEqual(Duration other)
        => Value == other.Value && Dotted == other.Dotted
            && DoubleDotted == other.DoubleDotted && Division.IsEqual(other.Division);

    public Duration Clone()
    {
        var copy = new Duration { Value = Value, Dotted = Dotted, DoubleDotted = DoubleDotted };
        copy.Division = Division.Clone();
        return copy;
    }

 /// <summary>Tuplet name for a division, following
    /// duration.division-type labels (messages.properties): 3 - Triplet,
    /// 5 - Quintuplet, 6 - Sextuplet, 7 - Septuplet, 9 - Nonuplet,
    /// 10 - Decuplet, 11 - Undecuplet, 12 - Dodecuplet, 13 - Tridecuplet.
    /// Empty for a normal (1:1) division.</summary>
    public static string DivisionDisplayName(int enters, int times) => (enters, times) switch
    {
        (1, 1) => "",
        (3, 2) => "triplet",
        (5, 4) => "quintuplet",
        (6, 4) => "sextuplet",
        (7, 4) => "septuplet",
        (9, 8) => "nonuplet",
        (10, 8) => "decuplet",
        (11, 8) => "undecuplet",
        (12, 8) => "dodecuplet",
        (13, 8) => "tridecuplet",
        _ => $"{enters}:{times}",
    };

    /// <summary>Human-readable duration, e.g. "double-dotted quarter",
    /// "triplet 8th", "quintuplet dotted quarter". Used for the status
    /// bar and for duration-change messages.</summary>
    public string DisplayName()
    {
        string name = Value switch
        {
            Whole => "whole",
            Half => "half",
            Quarter => "quarter",
            Eighth => "8th",
            Sixteenth => "16th",
            ThirtySecond => "32nd",
            SixtyFourth => "64th",
            _ => "note",
        };
        if (DoubleDotted) name = "double-dotted " + name;
        else if (Dotted) name = "dotted " + name;
        var division = DivisionDisplayName(Division.Enters, Division.Times);
        if (division.Length > 0) name = division + " " + name;
        return name;
    }

    // --- Duration map: every supported duration keyed by its precise time ---
 // (Duration's static durationMap; the hardcoded threshold patches in
    // Java's fromTime are only needed for MIDI import, so they are not ported.)

    private static readonly Dictionary<long, Duration> DurationMap = BuildDurationMap();

    private static Dictionary<long, Duration> BuildDurationMap()
    {
        var map = new Dictionary<long, Duration>();
        foreach (int value in new[] { Whole, Half, Quarter, Eighth, Sixteenth, ThirtySecond, SixtyFourth })
        {
            foreach (var division in DivisionType.DivisionTypes)
            {
                foreach (var (dotted, doubleDotted) in new[] { (false, false), (true, false), (false, true) })
                {
                    var d = new Duration { Value = value, Dotted = dotted, DoubleDotted = doubleDotted };
                    d.Division = division.Clone();
                    map.TryAdd(d.GetPreciseTime(), d.Clone());
                }
            }
        }
        return map;
    }

    /// <summary>Split an arbitrary precise length into valid durations,
    /// honouring maxTime and an optional preferred duration; returns
    /// null if the length cannot be split exactly. Delegates to the
    /// one shared splitter (DurationMath.SplitExact);
    /// candidates are every supported duration up to
    /// min(maxTime, a whole note).</summary>
    public static List<Duration>? SplitPreciseDuration(long timeToSplit, long maxTime, Duration? preferred = null)
        => DurationMath.SplitExact(timeToSplit, DurationMap.Values, preferred,
            Math.Min(maxTime, WholePreciseDuration));
}

/// <summary>Strum direction/speed on a beat..</summary>
public class Stroke
{
    public const int None = 0;
    public const int Up = 1;
    public const int Down = -1;

    public int Direction { get; set; } = None;
    public int Value { get; set; } = Duration.Quarter; // a Duration value: strum speed

    public long GetIncrementTime(Beat beat)
    {
        long min = long.MaxValue;
        foreach (var v in beat.Voices)
            if (!v.IsEmpty) min = Math.Min(min, v.Duration.GetTime());
        if (min == long.MaxValue) min = Duration.QuarterTime;
        long capped = Math.Min(min, Duration.QuarterTime);
        // NOTE: multiply before dividing — (4 / Value) in integer math is 0
        // for strum speeds shorter than a quarter.
        return capped / 8 * 4 / Math.Max(1, Value);
    }

    public Stroke Clone() => new() { Direction = Direction, Value = Value };
}

/// <summary>Pick direction on a beat..</summary>
public class PickStroke
{
    public const int None = 0;
    public const int Up = 1;
    public const int Down = -1;

    public int Direction { get; set; } = None;
    public PickStroke Clone() => new() { Direction = Direction };
}

/// <summary>Chord diagram shown above a beat.
/// Strings[i] (0-based by string number - 1) is a fret, or -1 = not played.</summary>
public class Chord
{
    public int FirstFret { get; set; }
    public int[] Strings { get; }
    public string Name { get; set; } = "";
    public Beat? Beat { get; set; }

    public Chord(int length)
    {
        Strings = new int[length];
        for (int i = 0; i < Strings.Length; i++) Strings[i] = -1;
    }

    public int CountStrings => Strings.Length;
    public int CountNotes()
    {
        int count = 0;
        foreach (var f in Strings) if (f >= 0) count++;
        return count;
    }

    public void AddFretValue(int index, int fret)
    {
        if (index >= 0 && index < Strings.Length) Strings[index] = fret;
    }

    public Chord Clone()
    {
        var copy = new Chord(Strings.Length) { FirstFret = FirstFret, Name = Name };
        Array.Copy(Strings, copy.Strings, Strings.Length);
        return copy;
    }
}

/// <summary>Free text attached to a beat..</summary>
public class BeatText
{
    public string Value { get; set; } = "";
    public Beat? Beat { get; set; }
    public BeatText Clone() => new() { Value = Value };
}

/// <summary>One voice of a beat. A voice with no
/// notes is a rest. All notes in a voice share its duration.</summary>
public class Voice
{
    public const int DirectionNone = 0;
    public const int DirectionUp = 1;
    public const int DirectionDown = 2;

    public Beat? Beat { get; set; }
    public Duration Duration { get; set; } = new();
    public List<Note> Notes { get; } = new();
    public int Index { get; set; } // 0 or 1
    public int Direction { get; set; } = DirectionNone;

    private bool _empty = true;
    /// <summary>True if the voice has no notes or was never filled. Distinct
 /// from IsRestVoice: importers set this explicitly.</summary>
    public bool Empty
    {
        get => _empty;
        set { _empty = value; if (value) Notes.Clear(); }
    }

    public bool IsRestVoice => Notes.Count == 0;
    public bool IsEmpty => _empty;

    /// <summary>Sets the empty flag without touching the note list.
    /// Used by the .tg reader, which applies the file's empty attribute
 /// after the notes have been read.</summary>
    internal void SetEmptyFlag(bool empty) => _empty = empty;

    public void AddNote(Note note)
    {
        note.Voice = this;
        Notes.Add(note);
        _empty = false;
    }

    public Voice Clone()
    {
        var copy = new Voice { Index = Index, Direction = Direction, Duration = Duration.Clone() };
        copy._empty = _empty;
        foreach (var n in Notes) copy.Notes.Add(n.Clone());
        foreach (var n in copy.Notes) n.Voice = copy;
        return copy;
    }
}

/// <summary>A beat: an absolute start plus exactly two voices.
/// Rests are not stored as beats: a voice with
/// no notes is a rest; a beat whose both voices are empty is a rest beat.</summary>
public class Beat : IComparable<Beat>
{
    public const int MaxVoices = 2;

    public long Start { get; private set; } // legacy tick start (deprecated in Java; importers use it)
    public long? PreciseStart { get; private set; } // exact start; null = "not defined"
    public Measure? Measure { get; set; }
    public Chord? Chord { get; set; }
    public BeatText? Text { get; set; }
    public Voice[] Voices { get; } = new Voice[MaxVoices];
    public Stroke Stroke { get; set; } = new();
    public PickStroke PickStroke { get; set; } = new();

    /// <summary>Beat-level dynamic (MIDI velocity, ppp–fff scale,
    /// <see cref="Velocities"/>). Default <see cref="Velocities.Default"/> (95, forte).
    /// The per-note <see cref="Note.Velocity"/> is what MIDI export reads
    /// today; <see cref="Editing.SongEditor.SetBeatVelocity"/> keeps the two
    /// in sync by writing this value onto every note of the beat as well,
    /// so no <c>Midi/</c> change is needed for the dynamic to sound.</summary>
    public int Velocity { get; set; } = Velocities.Default;

    public Beat()
    {
        for (int i = 0; i < MaxVoices; i++)
        {
            Voices[i] = new Voice { Index = i, Beat = this };
        }
    }

    /// <summary>Effective start in legacy ticks: precise if defined, else legacy.</summary>
    public long EffectiveStart => PreciseStart.HasValue ? Duration.ToTime(PreciseStart.Value) : Start;

    /// <summary>Effective precise start, deriving from legacy ticks if needed.</summary>
    public long EffectivePreciseStart => PreciseStart ?? Duration.ToPreciseTime(Start);

    /// <summary>Legacy setter (GP importers): sets the legacy start and
 /// clears the precise start.</summary>
    public void SetStart(long start) { Start = start; PreciseStart = null; }

 /// <summary>Sets both the precise and the legacy start.</summary>
    public void SetPreciseStart(long preciseStart)
    {
        PreciseStart = preciseStart;
        Start = Duration.ToTime(preciseStart);
    }

    public bool IsRestBeat => Voices[0].IsRestVoice && Voices[1].IsRestVoice;
    public bool IsChordBeat => Chord != null;
    public bool IsTextBeat => Text != null;

    public int CompareTo(Beat? other)
        => other == null ? 1 : EffectivePreciseStart.CompareTo(other.EffectivePreciseStart);

    public Beat Clone()
    {
        var copy = new Beat();
        copy.Start = Start;
        copy.PreciseStart = PreciseStart;
        copy.Chord = Chord?.Clone();
        if (copy.Chord != null) copy.Chord.Beat = copy;
        copy.Text = Text?.Clone();
        if (copy.Text != null) copy.Text.Beat = copy;
        copy.Stroke = Stroke.Clone();
        copy.PickStroke = PickStroke.Clone();
        copy.Velocity = Velocity;
        for (int i = 0; i < MaxVoices; i++)
        {
            copy.Voices[i] = Voices[i].Clone();
            copy.Voices[i].Beat = copy;
        }
        return copy;
    }
}
