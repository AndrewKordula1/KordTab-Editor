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
using System.Collections.Generic;
using System.IO;

namespace KordTab;

/// <summary>
/// The file named on the command line, if any — what a file manager
/// passes when a tab is double-clicked, or what a terminal user types
/// after the program name. Kept apart from the window so the parsing
/// rules are plain, testable logic with no UI in them.
///
/// The rules: flags (anything starting with '-') are the framework's,
/// not ours, and are skipped; "--" ends flag handling, so a file whose
/// name starts with a dash can still be named after it; a file:// URI
/// is accepted as well as a plain path, since some desktops hand over
/// URIs. KordTab edits one song at a time, so the first file named is
/// the one that opens and any others are counted, not silently
/// dropped — the window says so in the status bar.
/// </summary>
public static class CommandLine
{
    /// <summary>A file to open at startup: its absolute path, and how
    /// many further files were named but not opened.</summary>
    public sealed record FileRequest(string Path, int IgnoredCount);

    /// <summary>The startup file in <paramref name="args"/>, or null
    /// when no file was named. Relative paths are resolved against the
    /// working directory the app was launched from, so the recent-files
    /// list and Save always hold an absolute path. Whether the file
    /// exists, or is a format KordTab reads, is the opener's problem:
    /// a missing or unsupported file still comes back here so the user
    /// gets a clear error instead of a silent demo song.</summary>
    public static FileRequest? Parse(IReadOnlyList<string>? args)
    {
        if (args == null) return null;

        string? first = null;
        var ignored = 0;
        var flagsDone = false;
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            if (!flagsDone && arg == "--")
            {
                flagsDone = true;
                continue;
            }
            if (!flagsDone && arg.Length > 1 && arg[0] == '-')
                continue; // a framework flag, not a file

            if (first == null) first = arg;
            else ignored++;
        }

        if (first == null) return null;
        return new FileRequest(ToAbsolutePath(first), ignored);
    }

    private static string ToAbsolutePath(string arg)
    {
        var path = arg;
        if (Uri.TryCreate(arg, UriKind.Absolute, out var uri)
            && uri.IsFile && arg.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            path = uri.LocalPath;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            // A path the OS will not even normalize (illegal characters
            // and the like): hand it over as typed, so the open error
            // names what the user actually asked for.
            return path;
        }
    }
}
