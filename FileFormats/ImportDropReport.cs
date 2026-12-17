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

using System.Collections.Generic;

namespace KordTab.FileFormats;

/// <summary>Outcome of an import: how many source notes/beats could
/// not be represented in the tab model and were omitted, in total and
/// per track, plus the non-note losses some formats record (binary GP
/// mix-table changes, clamped frets). The GPIF, PowerTab, binary GP
/// and .tg importers fill one of these in for every parse (published
/// as the format's LastReport) so a loss is always countable and
/// surfaced — the same contract MIDI import established with
/// MidiImportReport.</summary>
public sealed class ImportDropReport
{
    public int DroppedNotes { get; internal set; }
    public int DroppedBeats { get; internal set; }

    /// <summary>Binary-GP mix-table changes (instrument / volume /
    /// pan / effect changes in a beat's mix-change block) that the
    /// reader could not apply: only the tempo of a mix change is
    /// imported, so a change carrying anything else is counted here
    /// instead of vanishing.</summary>
    public int DiscardedMixChanges { get; internal set; }

    /// <summary>Note frets that arrived negative and were clamped to
    /// 0 (frets ≥ 0 are kept verbatim).</summary>
    public int ClampedFrets { get; internal set; }

    public List<(string Track, int Dropped)> DroppedByTrack { get; } = new();
    public bool HasDrops => DroppedNotes > 0 || DroppedBeats > 0
        || DiscardedMixChanges > 0 || ClampedFrets > 0;

    private readonly Dictionary<string, int> _byTrack = new();

    internal void MixChangeDiscarded() => DiscardedMixChanges++;

    internal void FretClamped() => ClampedFrets++;

    internal void NoteDropped(string trackName)
    {
        DroppedNotes++;
        _byTrack[trackName] = _byTrack.TryGetValue(trackName, out int n) ? n + 1 : 1;
    }

    internal void NotesDropped(string trackName, int count)
    {
        if (count <= 0) return;
        DroppedNotes += count;
        _byTrack[trackName] = _byTrack.TryGetValue(trackName, out int n) ? n + count : count;
    }

    internal void BeatDropped(string trackName)
    {
        DroppedBeats++;
        _byTrack[trackName] = _byTrack.TryGetValue(trackName, out int n) ? n + 1 : 1;
    }

    /// <summary>Freezes the per-track accumulation into
    /// <see cref="DroppedByTrack"/> in first-seen order.</summary>
    internal void Complete(IEnumerable<string> trackOrder)
    {
        DroppedByTrack.Clear();
        var seen = new HashSet<string>();
        foreach (var name in trackOrder)
            if (_byTrack.TryGetValue(name, out int n) && seen.Add(name))
                DroppedByTrack.Add((name, n));
        foreach (var pair in _byTrack)
            if (seen.Add(pair.Key))
                DroppedByTrack.Add((pair.Key, pair.Value));
    }
}
