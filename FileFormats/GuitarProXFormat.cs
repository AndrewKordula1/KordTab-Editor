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

// KordTab Editor — Guitar Pro 6/7 (.gpx / .gp) import.
//
// Import-only, like the reference module it ports: GP7/GP8 ".gp" files
// are ZIP archives whose Content/score.gpif entry carries the score;
// GP6 ".gpx" files wrap the same GPIF XML in the BCFS/BCFZ sector
// container (see GpxFileSystem). The container decides which GPIF
// generation the document reader assumes.

using System;
using System.IO;
using System.IO.Compression;
using KordTab.Models;

namespace KordTab.FileFormats;

public class GuitarProXFormat : ITabFileFormat
{
    public string Name => "Guitar Pro 6/7";

    public string[] Extensions => new[] { "gp", "gpx" };

    /// <summary>The drop report of the most recent GPIF import (see
    /// <see cref="ImportDropReport"/>), or null when no import has
    /// run. The app reads this after opening a .gp/.gpx file to
    /// surface any notes the tab model could not hold.</summary>
    public static ImportDropReport? LastReport { get; private set; }

    public Song Read(Stream input)
    {
        // Reset first: a failed parse must never leave a previous
        // file's report behind.
        LastReport = null;
        try
        {
            return ReadInternal(input);
        }
        catch (FileFormatException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FileFormatException("Could not read Guitar Pro 6/7 file: " + ex.Message, ex);
        }
    }

    private static Song ReadInternal(Stream input)
    {
        byte[] bytes;
        using (var copy = new MemoryStream())
        {
            input.CopyTo(copy);
            bytes = copy.ToArray();
        }
        if (bytes.Length < 4)
            throw new FileFormatException("Unsupported Guitar Pro file: file is too short.");

        byte[] gpifBytes;
        GpifVersion version;
        if (bytes[0] == 'P' && bytes[1] == 'K')
        {
            // GP7/8: a ZIP; the score is Content/score.gpif.
            gpifBytes = ExtractGpifFromZip(bytes);
            version = GpifVersion.Gp7;
        }
        else
        {
            int header = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
            if (header != GpxFileSystem.HeaderBcfs && header != GpxFileSystem.HeaderBcfz)
            {
                throw new FileFormatException(
                    "Unsupported Guitar Pro file: not a .gp ZIP archive or a .gpx BCFS/BCFZ container.");
            }
            var rest = new byte[bytes.Length - 4];
            Array.Copy(bytes, 4, rest, 0, rest.Length);
            var fileSystem = GpxFileSystem.Load(header, rest);
            var scoreFile = fileSystem.GetFile("score.gpif");
            if (scoreFile == null)
                throw new FileFormatException("Unsupported Guitar Pro 6 file: no score.gpif in the container.");
            gpifBytes = scoreFile.Bytes;
            version = GpifVersion.Gp6;
        }

        using var gpifStream = new MemoryStream(gpifBytes);
        var document = new GpifDocumentReader(version).Read(gpifStream);
        var parser = new GpifSongParser(document);
        var song = parser.Parse();
        LastReport = parser.Report;
        return song;
    }

    private static byte[] ExtractGpifFromZip(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        ZipArchiveEntry? entry = archive.GetEntry("Content/score.gpif");
        if (entry == null)
        {
            foreach (var candidate in archive.Entries)
            {
                if (string.Equals(candidate.FullName, "Content/score.gpif", StringComparison.OrdinalIgnoreCase))
                {
                    entry = candidate;
                    break;
                }
            }
        }
        if (entry == null)
            throw new FileFormatException("Unsupported Guitar Pro 7 file: no Content/score.gpif in the archive.");
        using var entryStream = entry.Open();
        using var copy = new MemoryStream();
        entryStream.CopyTo(copy);
        return copy.ToArray();
    }

    public void Write(Song song, Stream output)
    {
        throw new NotSupportedException("Guitar Pro 6/7 export is not implemented in KordTab (import only).");
    }
}
