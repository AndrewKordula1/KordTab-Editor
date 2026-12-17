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

// KordTab Editor — tab file format interface.
// Entry points per the spec: readers take a Stream and return a Song,
// writers take a Song and a Stream. Path-based Load/Save are provided as
// default interface methods for convenience.

using System;
using System.IO;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>One tab file format (native .tg, Guitar Pro, ...).</summary>
public interface ITabFileFormat
{
    /// <summary>Display name, e.g. "Guitar Pro 5".</summary>
    string Name { get; }

    /// <summary>Supported file extensions without the dot, e.g. ["tg"].</summary>
    string[] Extensions { get; }

    /// <summary>Read a song from a stream. Throws <see cref="FileFormatException"/>
    /// on an unsupported version or corrupt/truncated data.</summary>
    Song Read(Stream input);

    /// <summary>Write a song to a stream.</summary>
    void Write(Song song, Stream output);

    Song Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    void Save(Song song, string path)
    {
        // Atomic: write to a scratch file in the same directory and
        // move it over the target, so a mid-write failure (disk full,
        // writer exception) can never leave a truncated file at the
        // user's path (File.Create truncates first). The
        // scratch name is GUID-unique per save and an
        // existing target keeps its Unix permission bits.
        // A symlinked target is written through to the real file and
        // the link itself is preserved.
        var fullPath = Path.GetFullPath(path);
        var tempPath = AtomicFile.TempPathFor(fullPath);
        try
        {
            using (var stream = File.Create(tempPath))
                Write(song, stream);
            AtomicFile.PreserveMode(fullPath, tempPath);
            AtomicFile.Commit(tempPath, fullPath);
        }
        catch
        {
            AtomicFile.TryDelete(tempPath);
            throw;
        }
    }
}

/// <summary>Thrown when a file is not a supported version of a format, or is
/// corrupt/truncated.</summary>
public class FileFormatException : System.Exception
{
    public FileFormatException(string message) : base(message) { }
    public FileFormatException(string message, System.Exception inner) : base(message, inner) { }
}
