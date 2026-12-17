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

// KordTab Editor — autosave recovery store.
//
// While a song has unsaved changes, the main window keeps a recovery
// copy up to date in the app data folder: autosave.tg (a normal .tg
// file, written by the usual writer) plus autosave.json, a small
// metadata file recording the song's original file path (null for an
// untitled song), when the copy was written, and a SHA-256 checksum
// of the recovery song it belongs to. Autosave never overwrites the
// user's own file. The copy is offered at the next startup and
// deleted when the user saves, discards at the close prompt, or
// replaces the song.
//
// Two integrity rules keep a stale or torn pair from ever being acted
// on:
//  * Writes are generation-stamped. Clear() bumps the generation
//    under a lock, and a write whose generation is no longer current
//    when it reaches the commit point deletes its temp files instead
//    of landing — Clear() always wins against a late write, so a
//    recovery the user already saved/discarded can never resurrect.
//  * The metadata is the commit record: it is moved into place LAST,
//    and ReadInfo only trusts it when its checksum matches the
//    recovery song on disk. A crash between the two moves (or any
//    other torn/stale pairing) degrades to an untitled recovery
//    stamped with the song's write time — the recorded original path
//    of a mismatched pair is never used, so Recover / Ctrl+S can
//    never be aimed at the wrong file by stale metadata.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using KordTab.FileFormats;
using KordTab.Models;

namespace KordTab.Settings;

/// <summary>What a recovery write recorded: the song's original file
/// (null for an untitled song) and when the copy was written (UTC).</summary>
public sealed record RecoveryInfo(string? OriginalPath, DateTimeOffset SavedAt);

/// <summary>Reads, writes and clears the autosave recovery files in
/// one directory (the app data folder in the app; a temp folder in
/// tests). All reads are best-effort and never throw.</summary>
public sealed class AutosaveStore
{
    private readonly string _directory;

    /// <summary>Serializes the commit point of <see cref="Write(Song, string?, long)"/>
    /// against <see cref="Clear"/>: whichever takes the lock last wins,
    /// and a write that loses deletes its temp files instead of landing.</summary>
    private readonly object _sync = new();

    /// <summary>Bumped by every <see cref="Clear"/>; a write carrying an
    /// older generation is stale and must not land.</summary>
    private long _generation;

    public AutosaveStore(string directory) => _directory = directory;

    public string RecoverySongPath => Path.Combine(_directory, "autosave.tg");
    public string RecoveryMetaPath => Path.Combine(_directory, "autosave.json");

    /// <summary>The old fixed scratch name, still cleared for
    /// tidiness (older builds could leave one behind).</summary>
    private string LegacyScratchSongPath => Path.Combine(_directory, "autosave.tmp.tg");

    /// <summary>The on-disk shape of autosave.json. The checksum fields
    /// pair the metadata with one exact recovery song;
    /// metadata written before they existed has a null checksum and is
    /// treated as untrusted.</summary>
    public sealed class RecoveryMetadata
    {
        public string? OriginalPath { get; set; }
        public DateTimeOffset SavedAt { get; set; }
        public string? SongChecksum { get; set; }
        public long SongLength { get; set; } = -1;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The one decision the autosave timer makes: write only
    /// when autosave is on, the song is dirty, and it actually changed
    /// since the last write. Versions are the caller's edit counter,
    /// so an unchanged song is never rewritten.</summary>
    public static bool ShouldWrite(bool autosaveEnabled, bool isDirty, long currentVersion, long lastWrittenVersion)
        => autosaveEnabled && isDirty && currentVersion != lastWrittenVersion;

    /// <summary>The current write generation. A caller starting a
    /// background write captures this first and passes it back to
    /// <see cref="Write(Song, string?, long)"/>; a Clear() in between
    /// makes the write stale.</summary>
    public long CurrentGeneration
    {
        get { lock (_sync) return _generation; }
    }

    /// <summary>Captures the current generation for a write that is
    /// about to start (same value as <see cref="CurrentGeneration"/>,
    /// named for the call site).</summary>
    public long BeginWrite() => CurrentGeneration;

    /// <summary>True when <paramref name="generation"/> is still the
    /// current generation (no Clear() has superseded it).</summary>
    public bool IsCurrent(long generation)
    {
        lock (_sync) return generation == _generation;
    }

    /// <summary>Writes the recovery copy and its metadata as the
    /// current generation. Equivalent to capturing
    /// <see cref="BeginWrite"/> and calling
    /// <see cref="Write(Song, string?, long)"/> with it.</summary>
    public bool Write(Song song, string? originalPath) => Write(song, originalPath, BeginWrite());

    /// <summary>Writes the recovery copy and its metadata, unless
    /// <paramref name="generation"/> has been superseded by a Clear()
    /// by the time the write reaches its commit point — then nothing
    /// lands and the method returns false. Both files are
    /// staged as GUID-named temps; the song is moved into
    /// place first and the metadata — carrying the song's checksum —
    /// last, so the pair on disk is never half-new. Throws
    /// on a genuine write failure, like the writer it wraps.</summary>
    public bool Write(Song song, string? originalPath, long generation)
    {
        Directory.CreateDirectory(_directory);
        // The temp song name must keep the .tg extension: the format
        // dispatcher keys on it.
        string songTemp = Path.Combine(_directory, $"autosave.{Guid.NewGuid():N}.tmp.tg");
        string metaTemp = AtomicFile.TempPathFor(RecoveryMetaPath);
        try
        {
            TabFileFormats.Save(song, songTemp);
            string checksum;
            long length;
            using (var stream = File.OpenRead(songTemp))
            {
                length = stream.Length;
                checksum = Convert.ToHexString(SHA256.HashData(stream));
            }
            var meta = new RecoveryMetadata
            {
                OriginalPath = originalPath,
                SavedAt = DateTimeOffset.UtcNow,
                SongChecksum = checksum,
                SongLength = length,
            };
            File.WriteAllText(metaTemp, JsonSerializer.Serialize(meta, JsonOptions));
            AtomicFile.PreserveMode(RecoverySongPath, songTemp);
            AtomicFile.PreserveMode(RecoveryMetaPath, metaTemp);
            lock (_sync)
            {
                if (generation != _generation)
                    return false; // superseded: temps cleaned up by finally
                AtomicFile.Commit(songTemp, RecoverySongPath);
                AtomicFile.Commit(metaTemp, RecoveryMetaPath);
            }
            return true;
        }
        finally
        {
            AtomicFile.TryDelete(songTemp);
            AtomicFile.TryDelete(metaTemp);
        }
    }

    /// <summary>The recorded recovery info, or null when there is no
    /// recovery song on disk. The metadata is trusted only when its
    /// checksum matches the recovery song on disk; a missing,
    /// corrupt, legacy or mismatched metadata file does NOT discard an
    /// otherwise-valid recovery song — the info falls back to an
    /// untitled recovery stamped with the song file's write time.
    /// Never throws.</summary>
    public RecoveryInfo? ReadInfo()
    {
        try
        {
            if (!File.Exists(RecoverySongPath)) return null;
            try
            {
                if (File.Exists(RecoveryMetaPath))
                {
                    var meta = JsonSerializer.Deserialize<RecoveryMetadata>(File.ReadAllText(RecoveryMetaPath), JsonOptions);
                    if (meta != null && meta.SongChecksum != null && ChecksumMatches(meta))
                        return new RecoveryInfo(meta.OriginalPath, meta.SavedAt);
                }
            }
            catch { /* fall through to the metadata-free recovery */ }
            return new RecoveryInfo(null, new DateTimeOffset(File.GetLastWriteTimeUtc(RecoverySongPath)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when the recovery song on disk is exactly the one
    /// <paramref name="meta"/> was written for: same length, same
    /// SHA-256. Any doubt (missing file, unreadable, mismatch) is a no.</summary>
    private bool ChecksumMatches(RecoveryMetadata meta)
    {
        try
        {
            using var stream = File.OpenRead(RecoverySongPath);
            if (meta.SongLength >= 0 && stream.Length != meta.SongLength) return false;
            string actual = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(actual, meta.SongChecksum, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Why the last <see cref="LoadSong"/> call failed, or
    /// null when it succeeded / there was nothing to load. Lets the
    /// caller distinguish "no recovery" from "a recovery exists but
    /// could not be read" — the two must be handled very differently.
    /// </summary>
    public string? LastLoadError { get; private set; }

    /// <summary>Loads the recovery song, or null when it cannot be
    /// read. Never throws.</summary>
    public Song? LoadSong()
    {
        LastLoadError = null;
        try
        {
            return File.Exists(RecoverySongPath) ? TabFileFormats.Open(RecoverySongPath) : null;
        }
        catch (Exception ex)
        {
            LastLoadError = ex.Message;
            return null;
        }
    }

    /// <summary>Deletes the recovery copy and its metadata, and bumps
    /// the write generation so any in-flight write carrying an older
    /// generation discards itself instead of landing. The
    /// bump and the deletes happen under the same lock as a write's
    /// commit point, so the two can never interleave. Best-effort:
    /// never throws.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _generation++;
            TryDelete(RecoverySongPath);
            TryDelete(RecoveryMetaPath);
            TryDelete(LegacyScratchSongPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort: a leftover recovery is offered (and can be
            // discarded) at the next startup.
        }
    }
}
