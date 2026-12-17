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

// KordTab Editor — chord diagrams.
//
// The diagram itself is the existing Beat.Chord (Chord): Name, FirstFret
// and one fret per string (-1 = not played). It already round-trips through
// .tg (KtFileFormat reads/writes the <chord> element) and is read by the
// GP3/4/5 importers. This file adds the API around it: building
// diagrams from fingerings and applying a diagram to a beat.

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>Helpers for chord diagrams (<see cref="Chord"/>, Chord).</summary>
public static class ChordDiagram
{
    /// <summary>Builds a diagram. <paramref name="frets"/> is one fret per
    /// string in string order (string 1 first), -1 = not played.</summary>
    public static Chord Create(string name, int firstFret, params int[] frets)
    {
        if (frets == null || frets.Length == 0)
            throw new ArgumentException("A chord needs at least one string.", nameof(frets));
        var chord = new Chord(frets.Length) { Name = name ?? "", FirstFret = firstFret };
        for (int i = 0; i < frets.Length; i++) chord.Strings[i] = frets[i];
        return chord;
    }

    /// <summary>Attaches a diagram to a beat (replacing any existing one) and returns it.</summary>
    public static Chord ApplyToBeat(Beat beat, Chord chord)
    {
        ArgumentNullException.ThrowIfNull(beat);
        ArgumentNullException.ThrowIfNull(chord);
        var copy = chord.Clone();
        copy.Beat = beat;
        beat.Chord = copy;
        return copy;
    }

    public static Chord ApplyToBeat(Beat beat, string name, int firstFret, params int[] frets)
        => ApplyToBeat(beat, Create(name, firstFret, frets));

    public static void RemoveFromBeat(Beat beat)
    {
        ArgumentNullException.ThrowIfNull(beat);
        beat.Chord = null;
    }

}
