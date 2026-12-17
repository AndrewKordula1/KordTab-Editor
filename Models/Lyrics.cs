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

// KordTab Editor — lyrics helpers.
//
// The lyric itself is the existing Track.Lyrics (Lyric): a starting
// measure number (From, 1-based) plus the full text. It already round-trips
// through .tg (the lyric element, read and written by KtFileFormat)
// and is read by the GP4/GP5 importers (the lyric track's block). This file
// adds the API around it: one lyric line is aligned per measure,
// starting at Lyrics.From, so line i belongs to measure From + i.

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>Helpers for per-track lyrics (<see cref="Lyric"/>).</summary>
public static class LyricsHelper
{
    /// <summary>Lyric lines, split on newlines (empty lines kept: they are rests in the alignment).</summary>
    public static List<string> GetLines(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var text = track.Lyrics.Lyrics ?? "";
        var lines = new List<string>(text.Split('\n'));
        for (int i = 0; i < lines.Count; i++) lines[i] = lines[i].TrimEnd('\r');
        return lines;
    }

    /// <summary>The lyric line for a 1-based measure number, or "" when the
    /// measure is before <see cref="Lyric.From"/> or past the last line.</summary>
    public static string GetLineForMeasure(Track track, int measureNumber)
    {
        ArgumentNullException.ThrowIfNull(track);
        int index = measureNumber - track.Lyrics.From;
        var lines = GetLines(track);
        return index >= 0 && index < lines.Count ? lines[index] : "";
    }

    public static bool HasLyrics(Track track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return !string.IsNullOrWhiteSpace(track.Lyrics.Lyrics);
    }
}
