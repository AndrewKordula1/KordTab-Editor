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

using System;
using System.IO;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>
/// Tiny static registry over the tab file formats. Open() detects the format
/// by extension and delegates to the matching <see cref="ITabFileFormat"/>;
/// Save() writes .tg (native) or Guitar Pro .gp3/.gp4/.gp5.
/// </summary>
public static class TabFileFormats
{
    public static Song Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("No file path given.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("File not found.", path);

        var extension = Path.GetExtension(path).ToLowerInvariant();
        ITabFileFormat format = extension switch
        {
            ".tg" => new KtFileFormat(),
            ".gp3" or ".gp4" or ".gp5" => new GuitarProFormat(),
            ".gp" or ".gpx" => new GuitarProXFormat(),
            ".ptb" => new PowerTabFormat(),
            ".mid" or ".midi" => new MidiImportFormat(),
            _ => throw new NotSupportedException($"Unsupported file type '{extension}'. Supported: .tg, .gp3, .gp4, .gp5, .gp, .gpx, .ptb, .mid, .midi."),
        };
        return format.Load(path);
    }

    public static void Save(Song song, string path)
    {
        if (song == null) throw new ArgumentNullException(nameof(song));
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("No file path given.", nameof(path));

        var extension = Path.GetExtension(path).ToLowerInvariant();
        // Save is a default interface method on ITabFileFormat, so it is only
        // callable through the interface type, not the concrete class.
        ITabFileFormat format = extension switch
        {
            ".tg" => new KtFileFormat(),
            ".gp3" => new Gp3ExportFormat(),
            ".gp4" => new Gp4ExportFormat(),
            ".gp5" => new Gp5ExportFormat(),
            _ => throw new NotSupportedException($"Cannot save as '{extension}'. Supported: .tg, .gp3, .gp4, .gp5."),
        };
        format.Save(song, path);
    }
}
