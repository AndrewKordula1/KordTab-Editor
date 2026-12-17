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

// KordTab Editor — persistent settings.
//
// A small JSON file (settings.json) in the per-user app data folder
// holds the preferences that used to live only for the session: the
// autosave toggle, metronome / count-down, the MIDI output pick, the
// staff zoom, the theme, the reopen-last-file choice and the
// recent-files list. Loading never throws — a missing or corrupt
// file yields the defaults — so a bad settings file can never stop
// the app from starting.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace KordTab.Settings;

/// <summary>The user's persistent preferences, serialized to
/// settings.json in <see cref="DefaultDirectory"/>.</summary>
public sealed class AppSettings
{
    /// <summary>How many recent files are kept (most recent first).</summary>
    public const int MaxRecentFiles = 10;

    /// <summary>Whether the autosave recovery copy is kept up to date
    /// while a song has unsaved changes (Tools > Settings…).</summary>
    public bool AutosaveEnabled { get; set; } = true;

    /// <summary>Player > Metronome, restored at startup.</summary>
    public bool MetronomeEnabled { get; set; }

    /// <summary>Player > Count Down, restored at startup.</summary>
    public bool CountDownEnabled { get; set; }

    /// <summary>The Tools > MIDI Output… pick: the endpoint name and
    /// protocol ("MIDI 2.0" / "MIDI 1.0"), or null for Automatic. The
    /// main window re-resolves the pair against the outputs available
    /// at startup; a pick whose endpoint is gone falls back to
    /// Automatic.</summary>
    public string? MidiOutputName { get; set; }
    public string? MidiOutputProtocol { get; set; }

    /// <summary>The SoundFont for the Built-in Synth output
    /// (Tools > Settings…): a path to a .sf2/.sf3 file the user
    /// already has, or null to auto-detect one in the standard
    /// locations (see Midi/SoundFontLocator). KordTab bundles no
    /// SoundFont of its own.</summary>
    public string? SoundFontPath { get; set; }

    /// <summary>Last-used staff zoom factor. The main window validates
    /// it against its zoom ladder before applying it (anything else
    /// falls back to the 125% default view).</summary>
    public double ZoomFactor { get; set; } = 1.25;

    /// <summary>Recently opened/saved file paths, most recent first,
    /// capped at <see cref="MaxRecentFiles"/>.</summary>
    public List<string> RecentFiles { get; set; } = new();

    /// <summary>The app theme: "System" (follow the OS, the default),
    /// "Light", "Dark" or "Sepia". Anything else is treated as
    /// "System".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Whether the last opened/saved file is reopened at
    /// startup instead of the demo song (Tools > Settings…). A
    /// recovery copy, when one exists, still takes precedence.
    /// Default off.</summary>
    public bool ReopenLastFile { get; set; }

    /// <summary>The last file opened or saved, recorded alongside the
    /// recent-files list; reopened at startup when
    /// <see cref="ReopenLastFile"/> is on.</summary>
    public string? LastFilePath { get; set; }

    /// <summary>The per-user app data folder: %APPDATA%\KordTab on
    /// Windows, ~/.config/KordTab on Linux, ~/Library/Application
    /// Support/KordTab on macOS. Holds settings.json and the autosave
    /// recovery files.</summary>
    public static string DefaultDirectory
    {
        get
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
            {
                // On a bare Unix setup GetFolderPath can return ""
                // while ~/.config does not exist yet; fall back to the
                // XDG default under the home folder (UserProfile still
                // resolves) so the directory is always absolute —
                // never a relative path.
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                    appData = Path.Combine(home, ".config");
            }
            return Path.Combine(appData, "KordTab");
        }
    }

    public static string SettingsPath(string directory) => Path.Combine(directory, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Set by <see cref="Load"/> when a settings file existed
    /// but could not be parsed: the path the corrupt file was preserved
    /// under (settings.json.bad), so the UI can tell the user once
    /// instead of silently resetting everything. Null
    /// when the last load was clean or there was no file.</summary>
    public static string? LastLoadPreservedPath { get; private set; }

    /// <summary>Loads the settings from <paramref name="directory"/>,
    /// or returns the defaults when the file is missing or unreadable.
    /// A present-but-corrupt file is renamed aside (settings.json.bad)
    /// rather than silently discarded — the recent-files list in it is
    /// the user's only copy. Never throws.</summary>
    public static AppSettings Load(string directory)
    {
        LastLoadPreservedPath = null;
        var path = SettingsPath(directory);
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            if (settings == null) throw new JsonException("Settings file did not contain a settings object.");
            settings.RecentFiles ??= new List<string>();
            if (settings.RecentFiles.Count > MaxRecentFiles)
                settings.RecentFiles = settings.RecentFiles.GetRange(0, MaxRecentFiles);
            return settings;
        }
        catch
        {
            try
            {
                if (File.Exists(path))
                {
                    // Preserve under the first free name: an earlier
                    // corruption's .bad is the user's only copy of that
                    // state too, so a second corruption must not
                    // overwrite it.
                    var preserved = path + ".bad";
                    for (int i = 2; File.Exists(preserved); i++)
                        preserved = path + ".bad" + i;
                    File.Move(path, preserved);
                    LastLoadPreservedPath = preserved;
                }
            }
            catch { /* preserving is best-effort; defaults still apply */ }
            return new AppSettings();
        }
    }

    /// <summary>Writes the settings to <paramref name="directory"/>,
    /// creating the folder on first save. The write is atomic (scratch
    /// file + move), so a crash mid-save can't truncate settings.json.
    /// The scratch name is GUID-unique per save so two
    /// instances saving at once can't collide on it,
    /// and an existing settings.json keeps its Unix permission bits
    /// across the replace.</summary>
    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = SettingsPath(directory);
        var tempPath = AtomicFile.TempPathFor(path);
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            AtomicFile.PreserveMode(path, tempPath);
            AtomicFile.Commit(tempPath, path);
        }
        catch
        {
            AtomicFile.TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Records <paramref name="path"/> as the most recently
    /// used file: any older entry for the same path is removed, the
    /// path goes to the front, and the list is capped.</summary>
    public void AddRecentFile(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > MaxRecentFiles)
            RecentFiles.RemoveRange(MaxRecentFiles, RecentFiles.Count - MaxRecentFiles);
    }
}
