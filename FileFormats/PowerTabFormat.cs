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

// KordTab Editor — PowerTab import. Read-only (no writer):
// PowerTab files are MFC-serialized data and
// KordTab v1 does not need to write them.

using System;
using System.IO;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>PowerTab (.ptb) import. Read-only.</summary>
public class PowerTabFormat : ITabFileFormat
{
    public string Name => "PowerTab";
    public string[] Extensions => new[] { "ptb" };

    /// <summary>The drop report of the most recent PowerTab import
    /// (see <see cref="ImportDropReport"/>), or null when no import
    /// has run. The app reads this after opening a .ptb file to
    /// surface any notes/beats the import skipped.</summary>
    public static ImportDropReport? LastReport { get; private set; }

    public Song Read(Stream input)
    {
        // Reset first: a failed parse must never leave a previous
        // file's report behind.
        LastReport = null;
        var raw = PtInputStream.Read(input);
        var song = PtSongParser.Parse(raw);
        LastReport = PtSongParser.LastReport;
        return song;
    }

    public void Write(Song song, Stream output)
        => throw new NotSupportedException("PowerTab export is not implemented in KordTab v1 (import only).");
}
