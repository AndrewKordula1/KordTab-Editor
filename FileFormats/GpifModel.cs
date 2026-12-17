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

// KordTab Editor — GPIF intermediate model.
//
// The parsed form of a Guitar Pro 6/7 score.gpif document, before it is
// mapped onto the song model. Mirrors the reference module's score
// classes (GPXScore/Track/MasterBar/Bar/Voice/Beat/Note/Rhythm/Chord/
// Automation): flat id-keyed collections, resolved by id at parse time.

using System.Collections.Generic;

namespace KordTab.FileFormats;

/// <summary>Which GPIF generation a document came from. The container
/// decides: ZIP (.gp) is GP7-style, BCFS/BCFZ (.gpx) is GP6-style; the
/// two differ only in where a track's MIDI routing and properties live.</summary>
internal enum GpifVersion
{
    Gp6,
    Gp7,
}

internal sealed class GpifScore
{
    public string? Title;
    public string? SubTitle;
    public string? Artist;
    public string? Album;
    public string? Words;
    public string? Music;
    public string? WordsAndMusic;
    public string? Copyright;
    public string? Tabber;
    public string? Instructions;
    public string? Notices;
}

internal sealed class GpifAutomation
{
    public string? Type;
    public int BarId;
    public int[]? Value;
    public bool Linear;
    public int Position;
    public bool Visible;
}

internal sealed class GpifTrack
{
    public int Id;
    public string? Name;
    public int[]? Color;
    public int[]? TuningPitches;
    public int Capo;
    // The track's <Transpose> element (child of <Track>): how the
    // instrument sounds relative to written pitch, in octaves and
    // chromatic semitones. Null when the element is absent.
    public int? TransposeOctave;
    public int? TransposeChromatic;
    public int GmProgram;
    public int GmChannel1;
    public int GmChannel2;
}

internal sealed class GpifMasterBar
{
    public int[]? BarIds;
    public int[]? Time;
    public int RepeatCount;
    public bool RepeatStart;
    public int AccidentalCount;
    public string? Mode;
    public string? TripletFeel;
    public int[]? AlternateEndings;
    public string? MarkerText;
}

internal sealed class GpifBar
{
    public int Id;
    public int[]? VoiceIds;
    public string? Clef;
    public string? SimileMark;
}

internal sealed class GpifVoice
{
    public int Id;
    public int[]? BeatIds;
}

internal sealed class GpifBeat
{
    public int Id;
    public int RhythmId;
    public int[]? NoteIds;
    public string? Dynamic;
    public bool Slapped;
    public bool Popped;
    public string? Brush;
    public string? PickStroke;
    public int[]? Tremolo;
    public string? Fadding;
    public string Text = "";
    public int? ChordId;
    public string? GraceNotes;
    public bool WhammyBarEnabled;
    public int? WhammyBarOriginValue;
    public int? WhammyBarMiddleValue;
    public int? WhammyBarDestinationValue;
    public int? WhammyBarOriginOffset;
    public int? WhammyBarMiddleOffset1;
    public int? WhammyBarMiddleOffset2;
    public int? WhammyBarDestinationOffset;
}

internal sealed class GpifNote
{
    public int Id = -1;
    public int Fret = -1;
    public int String = -1;
    public int Tone = -1;
    public int Octave = -1;
    public int Element = -1;
    public int Trill;
    public int TrillDuration;
    public int Variation = -1;
    public int MidiNumber = -1;

    public bool BendEnabled;
    public int? BendOriginValue;
    public int? BendMiddleValue;
    public int? BendDestinationValue;
    public int? BendOriginOffset;
    public int? BendMiddleOffset1;
    public int? BendMiddleOffset2;
    public int? BendDestinationOffset;

    public bool Hammer;
    public bool Ghost;
    public bool Slide;
    public int SlideFlags;
    public bool Vibrato;
    public bool LetRing;
    public int Accent;
    public bool Tapped;
    public bool TieDestination;
    public bool MutedEnabled;
    public bool PalmMutedEnabled;

    public int HarmonicFret = -1;
    public string? HarmonicType;
}

internal sealed class GpifChord
{
    public int Id;
    public string? Name;
    public int? StringCount;
    public int? FretCount;
    public int? BaseFret;
    public int?[]? Frets;
}

internal sealed class GpifRhythm
{
    public int Id;
    public int AugmentationDotCount;
    public int PrimaryTupletNum = 1;
    public int PrimaryTupletDen = 1;
    public string? NoteValue;
}

/// <summary>The whole parsed GPIF document: a score header plus flat,
/// id-keyed collections, exactly as the reference's GPXDocument.</summary>
internal sealed class GpifDocument
{
    public const int DefaultPercussionChannel = 9;

    public GpifScore Score { get; } = new();
    public List<GpifTrack> Tracks { get; } = new();
    public List<GpifMasterBar> MasterBars { get; } = new();
    public List<GpifBar> Bars { get; } = new();
    public List<GpifVoice> Voices { get; } = new();
    public List<GpifBeat> Beats { get; } = new();
    public List<GpifNote> Notes { get; } = new();
    public List<GpifChord> Chords { get; } = new();
    public List<GpifRhythm> Rhythms { get; } = new();
    public List<GpifAutomation> Automations { get; } = new();

    public GpifBar? GetBar(int id)
    {
        foreach (var bar in Bars) if (bar.Id == id) return bar;
        return null;
    }

    public GpifVoice? GetVoice(int id)
    {
        foreach (var voice in Voices) if (voice.Id == id) return voice;
        return null;
    }

    public GpifBeat? GetBeat(int id)
    {
        foreach (var beat in Beats) if (beat.Id == id) return beat;
        return null;
    }

    public GpifNote? GetNote(int id)
    {
        foreach (var note in Notes) if (note.Id == id) return note;
        return null;
    }

    public GpifChord? GetChord(int id)
    {
        foreach (var chord in Chords) if (chord.Id == id) return chord;
        return null;
    }

    public GpifRhythm? GetRhythm(int id)
    {
        foreach (var rhythm in Rhythms) if (rhythm.Id == id) return rhythm;
        return null;
    }

    /// <summary>The latest automation of <paramref name="type"/> whose bar
    /// is at or before <paramref name="untilBarId"/> (the reference's
    /// getAutomation: tempo &amp; friends are point events that carry
    /// forward until the next one).</summary>
    public GpifAutomation? GetAutomation(string type, int untilBarId)
    {
        GpifAutomation? result = null;
        foreach (var automation in Automations)
        {
            if (automation.Type != null && automation.Type == type)
            {
                if (automation.BarId <= untilBarId
                    && (result == null || automation.BarId > result.BarId))
                {
                    result = automation;
                }
            }
        }
        return result;
    }
}

/// <summary>The reference's GPXDrumkit table: (GM pitch, element,
/// variation) — a GPIF drum note with no explicit MIDI number resolves
/// its pitch through this table.</summary>
internal static class GpifDrumkit
{
    public static readonly (int MidiValue, int Element, int Variation)[] Entries =
    {
        (36, 0, 0),
        (36, 0, 0),
        (37, 1, 2),
        (38, 1, 0),
        (41, 5, 0),
        (42, 10, 0),
        (43, 6, 0),
        (44, 11, 0),
        (45, 7, 0),
        (46, 10, 2),
        (47, 8, 0),
        (48, 9, 0),
        (49, 12, 0),
        (50, 9, 0),
        (51, 15, 0),
        (52, 16, 0),
        (53, 15, 2),
        (55, 14, 0),
        (56, 3, 0),
        (57, 13, 0),
        (59, 15, 1),
    };

    public static int? MidiFor(int element, int variation)
    {
        foreach (var entry in Entries)
            if (entry.Element == element && entry.Variation == variation)
                return entry.MidiValue;
        return null;
    }
}
