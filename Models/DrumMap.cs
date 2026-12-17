// KordTab Editor — General MIDI drum map.
//
// The position/string/kind mapping: each GM drum pitch maps to a staff
// position, a preferred tab string and
// a notehead kind, exactly as drums are rendered on the score.
// TuxGuitar is Copyright (C) the TuxGuitar contributors, licensed under
// the GNU Lesser General Public License v2.1 (LGPL-2.1). This file is a
// translation of that mapping data into C# by Andrew Kordula, 2026,
// and is therefore also LGPL-2.1.
//
// The drum names are the standard General MIDI percussion names
// (functional facts, pitches 35-81); the short names are KordTab's own
// 2-3 letter abbreviations for the tab (a full name does not fit in a
// fret box).
//
// How a drum note is stored (model): the note's Value IS the
// GM drum pitch (e.g. 36 = bass drum), and its String is the map's
// preferred string for that pitch (
// allocatePercussionNotesToStrings). MIDI export and
// playback use the Value directly as the pitch on MIDI channel 10
// (SongToMidi.PitchOf / BuildChannelMap).

using System;
using System.Linq;

namespace KordTab.Models;

/// <summary>Notehead kind for a drum on the score (DrumMap
/// KIND_* flags; the open/closed hi-hat and circle-around modifiers are
/// exposed separately via <see cref="DrumMap.HatMarkFor"/> and
/// <see cref="DrumMap.HasCircleAround"/>, and the score draws them).</summary>
public enum DrumKind
{
    /// <summary>Round filled/hollow head (drums, toms, snare).</summary>
    Note,
    /// <summary>X head (hi-hats, ride, sticks).</summary>
    Cymbal,
    /// <summary>X head with the effect-cymbal model (crash, splash, china).</summary>
    EffectCymbal,
    /// <summary>Diamond head (ride bell).</summary>
    SlantedDiamond,
    /// <summary>Triangle head (tambourine, cowbell, wood blocks, triangle).</summary>
    Triangle,
}

/// <summary>Hi-hat modifier mark (see <see cref="DrumMap.HatMarkFor"/>).</summary>
public enum HatMark
{
    None,
    Closed,
    Open,
}

public static class DrumMap
{
    /// <summary>Lowest GM drum pitch with a standard name.</summary>
    public const int MinPitch = 35;
    // One entry per drum: GM pitch, full name, tab short name, staff
    // position, preferred string, notehead kind.
    private sealed record Drum(int Pitch, string Name, string Short, int Position, int String, DrumKind Kind);

    private static readonly Drum[] Drums =
    {
 // Below the GM drum range, but in drum map (sticks).
        new(31, "Sticks", "ST", 3, 1, DrumKind.Cymbal),
        new(35, "Acoustic Bass Drum", "BD", 7, 6, DrumKind.Note),
        new(36, "Bass Drum 1", "BD", 6, 6, DrumKind.Note),
        new(37, "Side Stick", "SS", 2, 4, DrumKind.Note),
        new(38, "Acoustic Snare", "SD", 2, 4, DrumKind.Note),
        new(39, "Hand Clap", "HC", -1, 1, DrumKind.Note),
        new(40, "Electric Snare", "ES", 2, 4, DrumKind.Note),
        new(41, "Low Floor Tom", "LF", 5, 5, DrumKind.Note),
        new(42, "Closed Hi-Hat", "HH", -2, 2, DrumKind.Cymbal),
        new(43, "High Floor Tom", "HF", 4, 5, DrumKind.Note),
        new(44, "Pedal Hi-Hat", "FH", 8, 2, DrumKind.Cymbal),
        new(45, "Low Tom", "LT", 3, 5, DrumKind.Note),
        new(46, "Open Hi-Hat", "OH", -2, 2, DrumKind.Cymbal),
        new(47, "Low-Mid Tom", "LM", 1, 4, DrumKind.Note),
        new(48, "Hi-Mid Tom", "HM", 0, 3, DrumKind.Note),
        new(49, "Crash Cymbal 1", "C1", -3, 1, DrumKind.EffectCymbal),
        new(50, "High Tom", "HT", -1, 3, DrumKind.Note),
        new(51, "Ride Cymbal 1", "R1", -1, 2, DrumKind.Cymbal),
        new(52, "Chinese Cymbal", "CH", -5, 1, DrumKind.EffectCymbal),
        new(53, "Ride Bell", "RB", -1, 2, DrumKind.SlantedDiamond),
        new(54, "Tambourine", "TB", 3, 1, DrumKind.Triangle),
        new(55, "Splash Cymbal", "SP", -5, 1, DrumKind.EffectCymbal),
        new(56, "Cowbell", "CB", 0, 1, DrumKind.Triangle),
        new(57, "Crash Cymbal 2", "C2", -4, 1, DrumKind.EffectCymbal),
        new(58, "Vibraslap", "VS", -1, 1, DrumKind.Note),
        new(59, "Ride Cymbal 2", "R2", 1, 2, DrumKind.Cymbal),
        new(60, "Hi Bongo", "HB", -1, 1, DrumKind.Note),
        new(61, "Low Bongo", "LB", -1, 1, DrumKind.Note),
        new(62, "Mute Hi Conga", "MC", -1, 1, DrumKind.Note),
        new(63, "Open Hi Conga", "OC", -1, 1, DrumKind.Note),
        new(64, "Low Conga", "LC", -1, 1, DrumKind.Note),
        new(65, "High Timbale", "HTi", -1, 1, DrumKind.Note),
        new(66, "Low Timbale", "LTi", -1, 1, DrumKind.Note),
        new(67, "High Agogo", "HA", -1, 1, DrumKind.Note),
        new(68, "Low Agogo", "LA", -1, 1, DrumKind.Note),
        new(69, "Cabasa", "CA", -1, 1, DrumKind.Note),
        new(70, "Maracas", "MR", -1, 1, DrumKind.Note),
        new(71, "Short Whistle", "SW", -1, 1, DrumKind.Note),
        new(72, "Long Whistle", "LW", -1, 1, DrumKind.Note),
        new(73, "Short Guiro", "SG", -1, 1, DrumKind.Note),
        new(74, "Long Guiro", "LG", -1, 1, DrumKind.Note),
        new(75, "Claves", "CL", -1, 1, DrumKind.Note),
        new(76, "Hi Wood Block", "HW", 1, 1, DrumKind.Triangle),
        new(77, "Low Wood Block", "LW", 2, 1, DrumKind.Triangle),
        new(78, "Mute Cuica", "MCu", -1, 1, DrumKind.Note),
        new(79, "Open Cuica", "OCu", -1, 1, DrumKind.Note),
        new(80, "Mute Triangle", "MTr", -3, 1, DrumKind.Cymbal),
        new(81, "Open Triangle", "OTr", -3, 1, DrumKind.Triangle),
    };

    private static Drum? Find(int pitch)
    {
        foreach (var d in Drums)
            if (d.Pitch == pitch) return d;
        return null;
    }

    /// <summary>True when <paramref name="pitch"/> has an entry in the
    /// map (a name, a staff position, a preferred string). A drum note
    /// whose pitch is NOT mapped — a raw number typed on a drum track —
    /// still displays in the tab as its number and persists in the file,
    /// but it has no score-staff notation and makes no sound (playback
    /// and MIDI export skip it).</summary>
    public static bool IsMapped(int pitch) => Find(pitch) != null;

    /// <summary>Full GM name for a drum pitch ("Bass Drum 1"); "Drum 42" for
    /// a pitch outside the named range.</summary>
    public static string Name(int pitch) => Find(pitch)?.Name ?? $"Drum {pitch}";

 /// <summary>staff position for a drum pitch (kick low,
 /// crash high); -1 for an unmapped pitch.</summary>
    public static int StaffPosition(int pitch) => Find(pitch)?.Position ?? -1;

 /// <summary>preferred tab string for a drum pitch
 /// (bass drum 6, snare 4, hi-hat 2, crash 1); 1 for
    /// an unmapped pitch.</summary>
    public static int PreferredString(int pitch) => Find(pitch)?.String ?? 1;

    /// <summary>Notehead kind for a drum pitch on the score.</summary>
    public static DrumKind Kind(int pitch) => Find(pitch)?.Kind ?? DrumKind.Note;

    /// <summary>KordTab score step for a drum pitch, in the same units as
    /// NotationPitch.DiatonicStep (step 38 = top staff line, 30 = bottom
 /// line). drum positions run the other way from KordTab's
    /// steps (larger position = lower on the staff), and a drum position
    /// is an absolute staff position, not a diatonic pitch position:
 /// the note painter draws a notehead centred at
    /// MIDDLE_LINES + position * (lineSpacing/2) + lineSpacing/2, so a
    /// drum at position p has its centre 5*(p+1) below the top line,
    /// i.e. KordTab step 37 - p (the snare, position 2, sits in the
    /// second space, step 35 — not on middle C, step 28, as the old
    /// "30 - position" mapping assumed, which put every drum 7 steps /
 /// 35 px too low, below the staff). stem-direction test
 /// works on the position directly (the notation table position &gt; 3 = stems
    /// up); the score view converts with the same 37 - p.</summary>
    public static int StaffStep(int pitch) => 37 - StaffPosition(pitch);

 /// <summary>Hi-hat modifier the reference draws above the note head
 /// (DrumMap's KIND_CLOSED_HIHAT / KIND_OPEN_HIHAT flags, painted by
 /// the note painter.paintPercussionScoreNote): a plus for the closed hi-hat
    /// (42), a small circle for the open hi-hat (46).</summary>
    public static HatMark HatMarkFor(int pitch) => pitch switch
    {
        42 => HatMark.Closed,
        46 => HatMark.Open,
        _ => HatMark.None,
    };

 /// <summary>True for the two pitches the reference rings with a circle
 /// around the note head (DrumMap's KIND_CIRCLE_AROUND flag: side
    /// stick 37 and chinese cymbal 52).</summary>
    public static bool HasCircleAround(int pitch) => pitch is 37 or 52;

    /// <summary>All named GM drums, in pitch order, for the drum picker:
    /// "36 — Bass Drum 1".</summary>
    public static string[] PickerOptions()
    {
 // Pitch 31 (Sticks) is in map for rendering imported files
        // but is not a GM drum, so it is not offered here.
        var gm = Drums.Where(d => d.Pitch >= MinPitch).ToArray();
        var options = new string[gm.Length];
        for (int i = 0; i < gm.Length; i++)
            options[i] = $"{gm[i].Pitch} — {gm[i].Name}";
        return options;
    }

    /// <summary>GM pitch for a picker option index (same order as
    /// <see cref="PickerOptions"/>).</summary>
    public static int PitchForPickerIndex(int index)
    {
        var gm = Drums.Where(d => d.Pitch >= MinPitch).ToArray();
        return gm.Length == 0 ? MinPitch
            : gm[Math.Clamp(index, 0, gm.Length - 1)].Pitch;
    }

    /// <summary>Digit keys 1-9, 0 on a drum track map to the ten most common
    /// drum pieces (kick, snare, closed/open hi-hat, crash, ride, high/low
    /// tom, high/low floor tom). Returns -1 for any other digit.</summary>
    public static int PitchForDigit(int digit) => digit switch
    {
        1 => 36, // Bass Drum 1 (kick)
        2 => 38, // Acoustic Snare
        3 => 42, // Closed Hi-Hat
        4 => 46, // Open Hi-Hat
        5 => 49, // Crash Cymbal 1
        6 => 51, // Ride Cymbal 1
        7 => 50, // High Tom
        8 => 45, // Low Tom
        9 => 43, // High Floor Tom
        0 => 41, // Low Floor Tom
        _ => -1,
    };
}
