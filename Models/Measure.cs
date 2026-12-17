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

// KordTab Editor — measure model and the tempo /
// time-signature value types.

using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>Tempo: quarterValue = quarters per minute;
/// rawValue = count of <see cref="Base"/> notes per minute; dotted flag.
/// SetValueBase derives quarterValue exactly as the Java code does.</summary>
public class Tempo
{
    public int QuarterValue { get; private set; } = 120;
    public int RawValue { get; private set; } = 120;
    public int Base { get; private set; } = Duration.Quarter; // a Duration value
    public bool Dotted { get; private set; }

    public void SetQuarterValue(int value) => SetValueBase(value, Duration.Quarter, false);

    public void SetValueBase(int rawValue, int @base, bool dotted)
    {
        QuarterValue = rawValue * Duration.Quarter / @base;
        if (dotted) QuarterValue = 3 * QuarterValue / 2;
        RawValue = rawValue;
        Base = @base;
        Dotted = dotted;
    }

    public long GetInUsq() => (long)(60.0 / QuarterValue * 1000 * 1000);

    public static Tempo FromUsq(int usq)
    {
        double value = 60.0 * 1000 / (usq / 1000.0);
        var tempo = new Tempo();
        tempo.SetValueBase((int)value, Duration.Quarter, false);
        return tempo;
    }

    public void CopyFrom(Tempo other) => SetValueBase(other.RawValue, other.Base, other.Dotted);
    public bool IsEqual(Tempo other) => RawValue == other.RawValue && Base == other.Base && Dotted == other.Dotted;
    public Tempo Clone() { var t = new Tempo(); t.CopyFrom(this); return t; }
}

/// <summary>Time signature..</summary>
public class TimeSignature
{
    public int Numerator { get; set; } = 4;
    public Duration Denominator { get; set; } = new() { Value = Duration.Quarter };

    public void CopyFrom(TimeSignature other)
    {
        Numerator = other.Numerator;
        Denominator.CopyFrom(other.Denominator);
    }

    public bool IsEqual(TimeSignature other)
        => Numerator == other.Numerator && Denominator.IsEqual(other.Denominator);

    public TimeSignature Clone()
    {
        var copy = new TimeSignature { Numerator = Numerator };
        copy.Denominator = Denominator.Clone();
        return copy;
    }
}

/// <summary>Per-bar shared data (tempo, time signature, repeats, marker).
/// One instance is shared by every
/// track's measure for that bar. Starts are cumulative from
/// <see cref="Duration.QuarterTime"/> (960 ticks) and ignore repeats.</summary>
public class MeasureHeader
{
    public const int TripletFeelNone = 1;
    public const int TripletFeelEighth = 2;
    public const int TripletFeelSixteenth = 3;

    public int Number { get; set; } // 1-based bar number
    public long Start { get; private set; } = Duration.QuarterTime; // legacy ticks
    public TimeSignature TimeSignature { get; set; } = new();
    public Tempo Tempo { get; set; } = new();
    public Marker? Marker { get; set; }
    public bool RepeatOpen { get; set; }
    public int RepeatClose { get; set; } // 0 = no close, else repeat count
    /// <summary>Bitmask of alternative endings: bit n = ending n+1.</summary>
    public int RepeatAlternative { get; set; }
    public int TripletFeel { get; set; } = TripletFeelNone;
    public bool LineBreak { get; set; }
    public Song? Song { get; set; }

    /// <summary>Precise start, always in bijection with <see cref="Start"/>
    /// (measure lengths are powers of two, no rounding).</summary>
    public long PreciseStart => Duration.ToPreciseTime(Start);

    public long GetLength() => TimeSignature.Numerator * TimeSignature.Denominator.GetTime();
    public long GetPreciseLength() => TimeSignature.Numerator * Duration.WholePreciseDuration / TimeSignature.Denominator.Value;

 /// <summary>Sets the legacy start; the precise start follows.</summary>
    public void SetStart(long start) => Start = start;
    public void SetPreciseStart(long preciseStart) => Start = Duration.ToTime(preciseStart);

    public bool HasMarker => Marker != null;

    public MeasureHeader Clone()
    {
        var copy = new MeasureHeader
        {
            Number = Number, RepeatOpen = RepeatOpen, RepeatClose = RepeatClose,
            RepeatAlternative = RepeatAlternative, TripletFeel = TripletFeel, LineBreak = LineBreak,
            Marker = Marker?.Clone(),
        };
        copy.SetStart(Start);
        copy.TimeSignature = TimeSignature.Clone();
        copy.Tempo = Tempo.Clone();
        return copy;
    }
}

/// <summary>One track's measure for one bar.
/// Delegates number/start/tempo/time-signature to its shared header.</summary>
public class Measure
{
    public const int ClefTreble = 1;
    public const int ClefBass = 2;
    public const int ClefTenor = 3;
    public const int ClefAlto = 4;

    public MeasureHeader? Header { get; set; }
    public Track? Track { get; set; }
    public int Clef { get; set; } = ClefTreble;
    public int KeySignature { get; set; } // 0 = C major; 1-7 sharps; 8-14 = 1-7 flats
    public List<Beat> Beats { get; } = new();

    public Measure() { }
    public Measure(MeasureHeader header) { Header = header; }

    /// <summary>Bar number (1-based), from the header. Kept for the original stub.</summary>
    public int Number => Header?.Number ?? 0;
    public long Start => Header?.Start ?? Duration.QuarterTime;
    public long PreciseStart => Header?.PreciseStart ?? Duration.PreciseStartingPoint;
    public Tempo? Tempo => Header?.Tempo;
    public TimeSignature? TimeSignature => Header?.TimeSignature;
    public long GetLength() => Header?.GetLength() ?? 0;
    public int RepeatClose => Header?.RepeatClose ?? 0;
    public bool IsRepeatOpen => Header?.RepeatOpen ?? false;
    public int TripletFeel => Header?.TripletFeel ?? MeasureHeader.TripletFeelNone;
    public Marker? Marker => Header?.Marker;
    public bool HasMarker => Header?.HasMarker ?? false;

 /// <summary>Key signature, forced to 0 on percussion tracks.</summary>
    public int EffectiveKeySignature => Track != null && Track.IsPercussion() ? 0 : KeySignature;

    public void AddBeat(Beat beat)
    {
        beat.Measure = this;
        Beats.Add(beat);
    }

    public void RemoveBeat(Beat beat) => Beats.Remove(beat);

    public void OrderBeats() => Beats.Sort((a, b) => a.EffectiveStart.CompareTo(b.EffectiveStart));

    public Beat? GetBeat(long start)
    {
        foreach (var b in Beats)
            if (b.EffectiveStart == start) return b;
        return null;
    }

    public Measure Clone(MeasureHeader? newHeader = null)
    {
        var copy = new Measure(newHeader ?? Header!) { Clef = Clef, KeySignature = KeySignature };
        foreach (var b in Beats) copy.AddBeat(b.Clone());
        return copy;
    }
}
