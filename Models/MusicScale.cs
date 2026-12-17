// KordTab Editor — musical scales (Tools > Scale).
//
// The scale list mirrors the standard scales.xml catalogue: same key
// names and the same interval sets (1-based "keys" converted to 0-based
// semitone offsets from the root). Only the common scales are included
// here — the full catalogue ships ~200, most of them obscure modes —
// plus the arpeggios.
// TuxGuitar is Copyright (C) the TuxGuitar contributors, licensed under
// the GNU Lesser General Public License v2.1 (LGPL-2.1). Converted
// to C# by Andrew Kordula, 2026.
//
// The window records the selected key + scale and echoes it in the
// status bar. It changes no notes. The tab highlight is opt-in:
// the Scale dialog's "Highlight notes in the scale" checkbox
// (default off) gates whether PitchClasses feeds the tab tint.

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>One scale: a name and its semitone offsets from the root (0-based).</summary>
public sealed record ScaleDefinition(string Name, int[] Semitones);

/// <summary>Scale catalogue for Tools > Scale (keys + interval sets from scales.xml).</summary>
public static class MusicScales
{
 /// <summary>Key names's ScaleManager.KEY_NAMES.</summary>
    public static readonly string[] KeyNames =
    {
        "C", "C#", "Db", "D", "D#", "Eb", "E", "F", "F#", "Gb",
        "G", "G#", "Ab", "A", "A#", "Bb", "B",
    };

    /// <summary>Pitch class (0 = C) for each entry of <see cref="KeyNames"/>.</summary>
    public static readonly int[] KeyPitchClasses =
    {
        0, 1, 1, 2, 3, 3, 4, 5, 6, 6, 7, 8, 8, 9, 10, 10, 11,
    };

    /// <summary>Note names used when spelling a scale out (sharps; the key name itself is shown as picked).</summary>
    public static readonly string[] SharpNoteNames =
        { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

    public static readonly ScaleDefinition[] Scales =
    {
        new("Major Scale", new[] { 0, 2, 4, 5, 7, 9, 11 }),
        new("Pentatonic Major Scale", new[] { 0, 2, 4, 7, 9 }),
        new("Blues Major Scale", new[] { 0, 3, 5, 6, 7, 9 }),
        new("Minor Scale", new[] { 0, 2, 3, 5, 7, 8, 10 }),
        new("Melodic Minor Scale", new[] { 0, 2, 3, 5, 7, 9, 11 }),
        new("Harmonic Minor Scale", new[] { 0, 2, 3, 5, 7, 8, 11 }),
        new("Pentatonic Minor Scale", new[] { 0, 3, 5, 7, 10 }),
        new("Blues Minor Scale", new[] { 0, 3, 5, 6, 7, 10 }),
        new("Dorian Mode", new[] { 0, 2, 3, 5, 7, 9, 10 }),
        new("Phrygian Mode", new[] { 0, 1, 3, 5, 7, 8, 10 }),
        new("Lydian Mode", new[] { 0, 2, 4, 6, 7, 9, 11 }),
        new("Mixolydian Mode", new[] { 0, 2, 4, 5, 7, 9, 10 }),
        new("Locrian Mode", new[] { 0, 1, 3, 5, 6, 8, 10 }),
        new("Chromatic Scale", new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }),
        new("Whole Tone Scale", new[] { 0, 2, 4, 6, 8, 10 }),
        new("Whole-Half Scale", new[] { 0, 2, 3, 5, 6, 8, 9, 11 }),
        new("Half-Whole Scale", new[] { 0, 1, 3, 4, 6, 7, 9, 10 }),
        new("Augmented Scale", new[] { 0, 3, 4, 7, 8, 11 }),
        new("Major Arpeggio", new[] { 0, 4, 7 }),
        new("Minor Arpeggio", new[] { 0, 3, 7 }),
        new("Major 7th Arpeggio", new[] { 0, 4, 7, 11 }),
        new("Minor 7th Arpeggio", new[] { 0, 3, 7, 10 }),
        new("Augmented Arpeggio", new[] { 0, 4, 8 }),
        new("Diminished Arpeggio", new[] { 0, 3, 6, 9 }),
    };

    /// <summary>Spells the scale's notes out ("A B C D E F G").</summary>
    public static string NoteNames(int keyIndex, ScaleDefinition scale)
    {
        int root = KeyPitchClasses[Math.Clamp(keyIndex, 0, KeyPitchClasses.Length - 1)];
        var names = new List<string>();
        foreach (int semitone in scale.Semitones)
            names.Add(SharpNoteNames[(root + semitone) % 12]);
        return string.Join(" ", names);
    }

    /// <summary>The pitch classes (0 = C) of a scale in a key — the
    /// set the tab highlight tests each note against.</summary>
    public static HashSet<int> PitchClasses(int keyIndex, ScaleDefinition scale)
    {
        int root = KeyPitchClasses[Math.Clamp(keyIndex, 0, KeyPitchClasses.Length - 1)];
        var set = new HashSet<int>();
        foreach (int semitone in scale.Semitones)
            set.Add((root + semitone) % 12);
        return set;
    }
}
