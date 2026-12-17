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

namespace KordTab;

/// <summary>
/// Helpers for atomic file replacement: write to a GUID-named temp file in
/// the target's directory, then move it over the target. GUID names keep
/// concurrent writers (two app instances, overlapping saves) from colliding
/// on a shared fixed temp name. When the target
/// already exists, its Unix permission bits are copied onto the temp file
/// before the move so an atomic save never silently changes the file's mode;
/// on Windows this is a no-op.
///
/// A target that is a SYMLINK is written THROUGH: the temp is created
/// next to the link's final target and committed over the target, so
/// the link itself survives and the file it points at receives the
/// new content. Renaming over the link path instead would replace
/// the link with a regular file and leave the real file stale while
/// the save reported success.
/// </summary>
internal static class AtomicFile
{
    /// <summary>The path an atomic write to <paramref name="targetPath"/>
    /// must ultimately land on: the final target when
    /// <paramref name="targetPath"/> is a symlink (or a chain of them),
    /// otherwise the path itself. Best-effort: any failure to resolve
    /// (not a link, a loop, a missing target) yields the path itself.</summary>
    public static string EffectivePath(string targetPath)
    {
        string full = Path.GetFullPath(targetPath);
        try
        {
            var info = new FileInfo(full);
            if (info.LinkTarget != null)
            {
                var final = info.ResolveLinkTarget(returnFinalTarget: true);
                if (final != null) return final.FullName;
            }
        }
        catch
        {
            // Not resolvable: fall through to the path itself.
        }
        return full;
    }

    /// <summary>A collision-proof temp path next to the file an atomic
    /// write to <paramref name="targetPath"/> will land on (the link's
    /// target when it is a symlink, so the commit rename stays on one
    /// filesystem).</summary>
    public static string TempPathFor(string targetPath)
    {
        string effective = EffectivePath(targetPath);
        string directory = Path.GetDirectoryName(effective)!;
        string name = Path.GetFileName(effective);
        return Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Commits a temp file written for
    /// <paramref name="targetPath"/>: moves it over the effective
    /// target (through any symlink), replacing it.</summary>
    public static void Commit(string tempPath, string targetPath)
        => File.Move(tempPath, EffectivePath(targetPath), overwrite: true);

    /// <summary>
    /// Copies the Unix file mode of <paramref name="targetPath"/> (when it
    /// exists) onto <paramref name="tempPath"/>. No-op on Windows and when
    /// the target does not exist yet.
    /// </summary>
    public static void PreserveMode(string targetPath, string tempPath)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            if (File.Exists(targetPath) && File.Exists(tempPath))
                File.SetUnixFileMode(tempPath, File.GetUnixFileMode(targetPath));
        }
        catch
        {
            // Best effort: a mode we cannot read must not fail the save.
        }
    }

    /// <summary>Best-effort delete used for temp cleanup; never throws.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Temp cleanup is best effort.
        }
    }
}
