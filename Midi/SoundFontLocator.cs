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

// KordTab Editor — SoundFont resolution for the built-in synth.
//
// KordTab bundles no SoundFont: the user picks
// one they already have in Tools > Settings…, and that path is what
// the synth loads. When no path is configured, the standard install
// locations are probed so a system that already has a GM font (the
// usual Linux soundfont packages) works with zero configuration:
//   Linux / macOS: /usr/share/soundfonts/, then /usr/share/sounds/sf2/
//   Windows:       %USERPROFILE%\SoundFonts, then the app folder
// In each folder the first *.sf2 in name order wins, so the result
// is deterministic on a given machine.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace KordTab.Midi;

/// <summary>Resolves which SoundFont file the built-in synth
/// should load.</summary>
public static class SoundFontLocator
{
    /// <summary>The effective SoundFont path: the configured path
    /// when one is set (returned as-is — if the file is gone, the
    /// synth's start error names it), otherwise the first font the
    /// auto-probe finds, otherwise null.</summary>
    public static string? Resolve(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath.Trim();
        return AutoDetect();
    }

    /// <summary>Probes the standard SoundFont locations, in order,
    /// and returns the first *.sf2 found (name order within each
    /// folder), or null when none exists anywhere.</summary>
    public static string? AutoDetect()
    {
        foreach (var dir in ProbeDirectories())
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var found = Directory.GetFiles(dir, "*.sf2")
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (found is not null) return found;
            }
            catch (Exception)
            {
                // An unreadable folder is just a miss; keep probing.
            }
        }
        return null;
    }

    /// <summary>The folders the auto-probe searches, in order.</summary>
    public static string[] ProbeDirectories()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new[]
            {
                Path.Combine(profile, "SoundFonts"),
                AppContext.BaseDirectory,
            };
        }
        return new[] { "/usr/share/soundfonts", "/usr/share/sounds/sf2" };
    }
}
