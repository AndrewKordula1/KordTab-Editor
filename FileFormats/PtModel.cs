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

// KordTab Editor — PowerTab intermediate model.
// Phase 1 of the two-phase PowerTab import: PtInputStream reads the raw
// MFC-serialized bytes into these Pt* classes; PtSongParser then converts
// them into a Song.

using System.Collections.Generic;

namespace KordTab.FileFormats;

/// <summary>Marker interface for components that live at a position in a
/// section (bars, beats, tempos, guitar-ins, directions, symbols).
/// </summary>
public interface IPtComponent
{
    IPtComponent Clone();
}

/// <summary>A whole PowerTab file: song info plus the guitar and bass tracks.
/// PowerTab files always have exactly these two tracks.</summary>
public class PtSong
{
    public PtSongInfo Info { get; } = new();
    public PtTrack Track1 { get; } = new(); // guitar
    public PtTrack Track2 { get; } = new(); // bass
}

/// <summary>Song metadata block. Lyrics are read but
/// never mapped to the Song (known gap, same as the reference — see README).</summary>
public class PtSongInfo
{
    public int Classification { get; set; }
    public int ReleaseType { get; set; }
    public int AlbumType { get; set; }
    public int Day { get; set; }
    public int Month { get; set; }
    public int Year { get; set; }
    public int Style { get; set; }
    public int Level { get; set; }
    public bool LiveRecording { get; set; }
    public string? Name { get; set; }
    public string? Interpret { get; set; }
    public string? Album { get; set; }
    public string? Author { get; set; }
    public string? Lyricist { get; set; }
    public string? Arrenger { get; set; }
    public string? GuitarTranscriber { get; set; }
    public string? BassTranscriber { get; set; }
    public string? Lyrics { get; set; }
    public string? GuitarInstructions { get; set; }
    public string? BassInstructions { get; set; }
    public string? Instructions { get; set; }
    public string? Copyright { get; set; }

    public void CopyTo(PtSongInfo other)
    {
        other.Classification = Classification;
        other.ReleaseType = ReleaseType;
        other.AlbumType = AlbumType;
        other.Day = Day;
        other.Month = Month;
        other.Year = Year;
        other.Style = Style;
        other.Level = Level;
        other.LiveRecording = LiveRecording;
        other.Name = Name;
        other.Interpret = Interpret;
        other.Album = Album;
        other.Author = Author;
        other.Lyricist = Lyricist;
        other.Arrenger = Arrenger;
        other.GuitarTranscriber = GuitarTranscriber;
        other.BassTranscriber = BassTranscriber;
        other.Lyrics = Lyrics;
        other.GuitarInstructions = GuitarInstructions;
        other.BassInstructions = BassInstructions;
        other.Instructions = Instructions;
        other.Copyright = Copyright;
    }
}

/// <summary>One PowerTab track (guitar or bass): its track infos (tunings)
/// and its sections..</summary>
public class PtTrack
{
    public List<PtSection> Sections { get; } = new();
    public List<PtTrackInfo> Infos { get; } = new();

    /// <summary>Grows the section list with empty sections up to index
    /// (mirrors PTTrack.getSection).</summary>
    public PtSection GetSection(int index)
    {
        for (int i = Sections.Count; i <= index; i++)
            Sections.Add(new PtSection(i));
        return Sections[index];
    }

    /// <summary>First info whose number bit is set in the mask
    /// (mirrors PTTrack.getInfo: (1 &lt;&lt; info.number) &amp; number).</summary>
    public PtTrackInfo? GetInfo(int number)
    {
        foreach (var info in Infos)
            if (((1 << info.Number) & number) != 0) return info;
        return null;
    }

    /// <summary>The info with the lowest number (mirrors getDefaultInfo).</summary>
    public PtTrackInfo? GetDefaultInfo()
    {
        PtTrackInfo? best = null;
        foreach (var info in Infos)
            if (best == null || info.Number < best.Number) best = info;
        return best;
    }
}

/// <summary>Tuning / channel block for one staff.
/// Strings are stored in file order and copied in that order into the
/// Song track (string 1 gets strings[0]), exactly as the Java reader does.</summary>
public class PtTrackInfo
{
    public string? Name { get; set; }
    public int Number { get; set; }
    public int Instrument { get; set; }
    public int Volume { get; set; }
    public int Balance { get; set; }
    public int Reverb { get; set; }
    public int Chorus { get; set; }
    public int Tremolo { get; set; }
    public int Phaser { get; set; }
    public int[] Strings { get; set; } = System.Array.Empty<int>();

    public PtTrackInfo Clone()
    {
        var copy = new PtTrackInfo
        {
            Number = Number, Name = Name, Instrument = Instrument,
            Volume = Volume, Balance = Balance, Chorus = Chorus,
            Phaser = Phaser, Reverb = Reverb, Tremolo = Tremolo,
            Strings = (int[])Strings.Clone(),
        };
        return copy;
    }
}

/// <summary>One PowerTab section (a run of positions / bars).
/// </summary>
public class PtSection
{
    public int Number { get; }
    public int Staffs { get; set; }
    public List<PtPosition> Positions { get; } = new();

    public PtSection(int number) { Number = number; }

    /// <summary>Returns the position with this number, creating it if needed.</summary>
    public PtPosition GetPosition(int position)
    {
        foreach (var p in Positions)
            if (p.Position == position) return p;
        var created = new PtPosition(position);
        Positions.Add(created);
        return created;
    }

    /// <summary>One past the highest position number in this section.</summary>
    public int GetNextPositionNumber()
    {
        int next = 0;
        foreach (var p in Positions)
            next = System.Math.Max(next, p.Position + 1);
        return next;
    }

    /// <summary>Selection-sorts positions by position number (mirrors
    /// PTSection.sort).</summary>
    public void Sort()
    {
        for (int i = 0; i < Positions.Count; i++)
        {
            PtPosition? minimum = null;
            for (int j = i; j < Positions.Count; j++)
            {
                var position = Positions[j];
                if (minimum == null || position.Position < minimum.Position)
                    minimum = position;
            }
            Positions.Remove(minimum!);
            Positions.Insert(i, minimum!);
        }
    }
}

/// <summary>One position inside a section: an ordered list of components
/// (bars, beats, tempos,...)..</summary>
public class PtPosition
{
    public int Position { get; }
    public List<IPtComponent> Components { get; } = new();

    public PtPosition(int position) { Position = position; }

    public void AddComponent(IPtComponent component) => Components.Add(component);

    /// <summary>Stable sort moving directions to the end, so a direction is
    /// acted on after the other components at its position (mirrors
    /// PTPosition.sort; LINQ's OrderBy is stable, List.Sort is not).</summary>
    public void Sort()
    {
        var sorted = new List<IPtComponent>(Components);
        var ordered = System.Linq.Enumerable.OrderBy(sorted, c => c is PtDirection ? 1 : 0);
        Components.Clear();
        Components.AddRange(ordered);
    }
}

/// <summary>A barline: time signature plus repeat flags.
/// Numerator/Denominator are 0 for the synthetic closing bar appended at
/// the end of each section (only RepeatClose is set there).</summary>
public class PtBar : IPtComponent
{
    public int RepeatClose { get; set; } // 0 = no close, else repeat count
    public bool RepeatStart { get; set; }
    public int Numerator { get; set; }
    public int Denominator { get; set; }

    public IPtComponent Clone() => new PtBar
    {
        Numerator = Numerator, Denominator = Denominator,
        RepeatStart = RepeatStart, RepeatClose = RepeatClose,
    };
}

/// <summary>One beat (one staff/voice slot) with its notes.
/// Duration is a Duration value (1 whole, 2 half, 4 quarter, 8, 16, 32, 64).</summary>
public class PtBeat : IPtComponent
{
    public int Staff { get; }
    public int Voice { get; }
    public int MultiBarRest { get; set; } = 1;
    public int Duration { get; set; }
    public int Enters { get; set; }
    public int Times { get; set; }
    public bool Dotted { get; set; }
    public bool DoubleDotted { get; set; }
    public bool Vibrato { get; set; }
    public bool Grace { get; set; }
    public bool ArpeggioUp { get; set; }
    public bool ArpeggioDown { get; set; }
    public List<PtNote> Notes { get; } = new();

    public PtBeat(int staff, int voice) { Staff = staff; Voice = voice; }

    public void AddNote(PtNote note) => Notes.Add(note);

    public IPtComponent Clone()
    {
        var copy = new PtBeat(Staff, Voice)
        {
            Duration = Duration, Dotted = Dotted, DoubleDotted = DoubleDotted,
            Times = Times, Enters = Enters, MultiBarRest = MultiBarRest,
            Grace = Grace, Vibrato = Vibrato,
            ArpeggioUp = ArpeggioUp, ArpeggioDown = ArpeggioDown,
        };
        foreach (var n in Notes) copy.AddNote(n.Clone());
        return copy;
    }
}

/// <summary>One note: fret (Value) on a string (1-based).
/// Hammer is never set by the reader (the Java reader never sets it either);
/// Bend is 0 (none) or 1-8 (a bend-shape code, see PtSongParser.MakeBend).</summary>
public class PtNote
{
    public int Value { get; set; } // fret
    public int String { get; set; } // 1-based
    public int Bend { get; set; }
    public bool Tied { get; set; }
    public bool Dead { get; set; }
    public bool Hammer { get; set; }
    public bool Slide { get; set; }

    public PtNote Clone() => new()
    {
        Value = Value, String = String, Tied = Tied, Dead = Dead,
        Bend = Bend, Hammer = Hammer, Slide = Slide,
    };
}

/// <summary>A tempo marker at a position..</summary>
public class PtTempo : IPtComponent
{
    public int Tempo { get; }
    public int TripletFeel { get; }

    public PtTempo(int tempo, int tripletFeel) { Tempo = tempo; TripletFeel = tripletFeel; }

    public IPtComponent Clone() => new PtTempo(Tempo, TripletFeel);
}

/// <summary>Marks where a track's guitar enters (staff + track-info mask).
/// </summary>
public class PtGuitarIn : IPtComponent
{
    public int Staff { get; }
    public int TrackInfo { get; }

    public PtGuitarIn(int staff, int trackInfo) { Staff = staff; TrackInfo = trackInfo; }

    public IPtComponent Clone() => new PtGuitarIn(Staff, TrackInfo);
}

/// <summary>An alternative-ending symbol: EndNumber is a bitmask of the
/// endings this passage belongs to..</summary>
public class PtSymbol : IPtComponent
{
    public int EndNumber { get; set; }

    public IPtComponent Clone() => new PtSymbol { EndNumber = EndNumber };
}

/// <summary>A navigation direction (D.C., D.S., Fine, To Coda, ...).
/// Direction/ActiveSymbol/Repeat are the decoded
/// fields of the packed 16-bit value (see PtInputStream.ReadDirection).</summary>
public class PtDirection : IPtComponent
{
    public const int DirectionCoda = 0;
    public const int DirectionDoubleCoda = 1;
    public const int DirectionSegno = 2;
    public const int DirectionSegnoSegno = 3;
    public const int DirectionFine = 4;
    public const int DirectionDaCapo = 5;
    public const int DirectionDalSegno = 6;
    public const int DirectionDalSegnoSegno = 7;
    public const int DirectionToCoda = 8;
    public const int DirectionToDoubleCoda = 9;
    public const int DirectionDaCapoAlCoda = 10;
    public const int DirectionDaCapoAlDoubleCoda = 11;
    public const int DirectionDalSegnoAlCoda = 12;
    public const int DirectionDalSegnoAlDoubleCoda = 13;
    public const int DirectionDalSegnoSegnoAlCoda = 14;
    public const int DirectionDalSegnoSegnoAlDoubleCoda = 15;
    public const int DirectionDaCapoAlFine = 16;
    public const int DirectionDalSegnoAlFine = 17;
    public const int DirectionDalSegnoSegnoAlFine = 18;

    public const int ActiveSymbolDc = 1;
    public const int ActiveSymbolDs = 2;
    public const int ActiveSymbolDss = 3;

    public int Direction { get; }
    public int ActiveSymbol { get; }
    public int Repeat { get; }

    public PtDirection(int direction, int activeSymbol, int repeat)
    {
        Direction = direction;
        ActiveSymbol = activeSymbol;
        Repeat = repeat;
    }

    public IPtComponent Clone() => new PtDirection(Direction, ActiveSymbol, Repeat);
}
