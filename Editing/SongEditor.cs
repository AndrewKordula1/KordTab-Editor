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

// KordTab Editor — model/service-layer song editing.
//
// Every mutating operation goes through UndoManager (one undo step per
// user action) and returns false — without mutating anything — when it
// would break an invariant (last measure/track guard, measure overflow).
// This class owns no UI: the coordinator wires these methods to menus,
// keys and the new editor window.

using System;
using System.Collections.Generic;
using System.Linq;
using KordTab.Models;

namespace KordTab.Editing;

/// <summary>
/// All song editing operations, undoable, at the model/service layer.
/// Construct with the song to edit; the same <see cref="Song"/> instance
/// is mutated in place (undo restores snapshots into it, so UI references
/// to the song stay valid — but references to individual beats/notes go
/// stale after an undo/redo, and the UI must re-resolve its selection).
/// </summary>
public sealed class SongEditor
{
    private readonly Song _song;
    private readonly UndoManager _undo = new();

    // --- Clipboards (in-memory only, clones) -------------------------------
    private List<Beat>? _beatClipboard;
    private (MeasureHeader Header, List<Measure> Measures)? _measureClipboard;

    public SongEditor(Song song)
    {
        ArgumentNullException.ThrowIfNull(song);
        _song = song;
        _undo.Changed += (_, _) => IsDirty = true;
    }

    public Song Song => _song;
    public UndoManager Undo => _undo;
    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;
    /// <summary>True once any undoable edit has happened since construction or <see cref="MarkSaved"/>.</summary>
    public bool IsDirty { get; private set; }
    public void MarkSaved() => IsDirty = false;
    /// <summary>Marks the song dirty for an edit that bypassed the undo stack (e.g. a mixer change).</summary>
    public void MarkDirty() => IsDirty = true;

    public bool UndoLast() => _undo.Undo(_song);
    public bool RedoLast() => _undo.Redo(_song);

    // --- Lookups ------------------------------------------------------------

    public Track? TrackAt(int trackIndex) // 0-based
        => trackIndex >= 0 && trackIndex < _song.Tracks.Count ? _song.Tracks[trackIndex] : null;

    public MeasureHeader? HeaderAt(int measureIndex) // 0-based
        => measureIndex >= 0 && measureIndex < _song.MeasureHeaders.Count ? _song.MeasureHeaders[measureIndex] : null;

    public Measure? MeasureAt(int trackIndex, int measureIndex)
    {
        var track = TrackAt(trackIndex);
        return track != null && measureIndex >= 0 && measureIndex < track.Measures.Count
            ? track.Measures[measureIndex] : null;
    }

    public Beat? BeatAt(int trackIndex, int measureIndex, int beatIndex)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        return measure != null && beatIndex >= 0 && beatIndex < measure.Beats.Count
            ? measure.Beats[beatIndex] : null;
    }

    // --- Duration / validation helpers --------------------------------------

    /// <summary>Advancement time of a beat: voice 0's duration, unless voice 0
    /// is a rest and voice 1 has notes (same rule as Views/TabStaffView.BeatDuration).</summary>
    public static long BeatTimeTicks(Beat beat)
    {
        if (beat.Voices[0].IsRestVoice && !beat.Voices[1].IsRestVoice)
            return beat.Voices[1].Duration.GetTime();
        return beat.Voices[0].Duration.GetTime();
    }

    public static long BeatTimePrecise(Beat beat)
    {
        if (beat.Voices[0].IsRestVoice && !beat.Voices[1].IsRestVoice)
            return beat.Voices[1].Duration.GetPreciseTime();
        return beat.Voices[0].Duration.GetPreciseTime();
    }

    /// <summary>Total ticks used by a measure on one track (sum of beat times).</summary>
    public static long MeasureUsedTicks(Measure measure)
    {
        long used = 0;
        foreach (var b in measure.Beats) used += BeatTimeTicks(b);
        return used;
    }

    public long MeasureUsedTicks(int trackIndex, int measureIndex)
    {
        var m = MeasureAt(trackIndex, measureIndex);
        return m == null ? 0 : MeasureUsedTicks(m);
    }

    /// <summary>Validation errors for one measure on one track (empty = valid).</summary>
    public List<string> ValidateMeasure(int trackIndex, int measureIndex)
    {
        var errors = new List<string>();
        var header = HeaderAt(measureIndex);
        var measure = MeasureAt(trackIndex, measureIndex);
        if (header == null || measure == null) { errors.Add("Measure does not exist."); return errors; }
        // Duration validity first: the time sums below divide by the
        // duration value, so an invalid duration must be reported
        // before any time math runs on it.
        foreach (var beat in measure.Beats)
            foreach (var voice in beat.Voices)
            {
                var d = voice.Duration;
                int v = d.Value;
                bool validValue = v is Duration.Whole or Duration.Half or Duration.Quarter or Duration.Eighth
                    or Duration.Sixteenth or Duration.ThirtySecond or Duration.SixtyFourth;
                if (!validValue)
                    errors.Add($"Measure {measureIndex + 1} on track {trackIndex + 1}: invalid duration value {v}.");
                if (d.Division.Enters <= 0 || d.Division.Times <= 0)
                    errors.Add($"Measure {measureIndex + 1} on track {trackIndex + 1}: invalid duration division {d.Division.Enters}/{d.Division.Times}.");
            }
        if (errors.Count > 0) return errors;
        long used = MeasureUsedTicks(measure);
        if (used > header.GetLength())
            errors.Add($"Measure {measureIndex + 1} on track {trackIndex + 1} overflows: {used} ticks used, {header.GetLength()} allowed.");
        long prevEnd = header.PreciseStart;
        foreach (var beat in measure.Beats)
        {
            if (beat.EffectivePreciseStart < prevEnd)
                errors.Add($"Measure {measureIndex + 1}: beat out of order at {beat.EffectiveStart}.");
            prevEnd = beat.EffectivePreciseStart + BeatTimePrecise(beat);
        }
        return errors;
    }

    /// <summary>Validation errors for the whole song (empty = valid).</summary>
    public List<string> ValidateSong()
    {
        var errors = new List<string>();
        if (_song.Tracks.Count == 0) errors.Add("Song has no tracks.");
        if (_song.MeasureHeaders.Count == 0) errors.Add("Song has no measures.");
        foreach (var track in _song.Tracks)
        {
            if (track.Measures.Count != _song.MeasureHeaders.Count)
                errors.Add($"Track '{track.Name}' has {track.Measures.Count} measures, song has {_song.MeasureHeaders.Count}.");
            for (int i = 0; i < track.Measures.Count; i++)
                errors.AddRange(ValidateMeasure(_song.Tracks.IndexOf(track), i));
        }
        return errors;
    }

    // --- Internal consistency ------------------------------------------------

    private void RenumberHeaders()
    {
        for (int i = 0; i < _song.MeasureHeaders.Count; i++) _song.MeasureHeaders[i].Number = i + 1;
    }

    private void RenumberTracks()
    {
        for (int i = 0; i < _song.Tracks.Count; i++) _song.Tracks[i].Number = i + 1;
    }

    /// <summary>Recomputes every header start from the first (960) using
 /// each header's length — starts are cumulative and ignore repeats.</summary>
    private void RecomputeHeaderStarts()
    {
        long start = Duration.QuarterTime;
        foreach (var h in _song.MeasureHeaders)
        {
            h.SetStart(start);
            start += h.GetLength();
        }
    }

    /// <summary>Recomputes beat starts inside one measure from its header start.
    /// Starts are assigned in LIST order (list order is beat order); the list
    /// is NOT pre-sorted by the beats' current starts, because a freshly
    /// inserted beat has no meaningful start yet (default 0) and sorting
    /// first would move it to the front.</summary>
    private static void RecomputeMeasureBeatStarts(Measure measure)
    {
        if (measure.Header == null) return;
        long precise = measure.Header.PreciseStart;
        foreach (var beat in measure.Beats)
        {
            beat.SetPreciseStart(precise);
            precise += BeatTimePrecise(beat);
        }
        measure.OrderBeats();
    }

    private void RecomputeAllBeatStarts()
    {
        foreach (var track in _song.Tracks)
            foreach (var measure in track.Measures)
                RecomputeMeasureBeatStarts(measure);
    }

    private static Measure NewEmptyMeasure(MeasureHeader header, Track track)
        => new(header) { Track = track };

    // --- Measure editing ------------------------------------------------------

    /// <summary>Inserts an empty measure at 0-based <paramref name="index"/>
    /// (clamped to [0, count]). Time signature, tempo and triplet feel are
    /// inherited from the previous measure (or the next one when inserting
 /// at 0), as in SongManager.addNewMeasure. Returns the inserted index, or -1.</summary>
    public int InsertMeasureAt(int index)
    {
        int inserted = -1;
        _undo.Do(_song, "Insert measure", () =>
        {
            int at = Math.Clamp(index, 0, _song.MeasureHeaders.Count);
            var header = new MeasureHeader { Number = at + 1 };
            var prev = at > 0 ? _song.MeasureHeaders[at - 1]
                : _song.MeasureHeaders.Count > 0 ? _song.MeasureHeaders[0] : null;
            if (prev != null)
            {
                header.TimeSignature.CopyFrom(prev.TimeSignature);
                header.Tempo.CopyFrom(prev.Tempo);
                header.TripletFeel = prev.TripletFeel;
            }
            _song.MeasureHeaders.Insert(at, header);
            header.Song = _song;
            foreach (var track in _song.Tracks)
            {
                var measure = NewEmptyMeasure(header, track);
                // Clef is per-measure in the model but per-track in
                // practice: a new measure inherits the clef of the
                // measure it follows (or the one it precedes at index 0),
                // so a bass-clef track does not sprout a treble measure.
                var clefSource = at > 0 ? track.Measures[at - 1]
                    : track.Measures.Count > 0 ? track.Measures[0] : null;
                if (clefSource != null) measure.Clef = clefSource.Clef;
                track.Measures.Insert(at, measure);
                // A new measure is filled with one eighth-note rest per
 // eighth-note slot (
 // autoCompleteSilences), so the caret always
                // has a beat to land on and the user can type a note into it
                // immediately.
                SongManager.FillMeasureWithRests(measure);
                RecomputeMeasureBeatStarts(measure);
            }
            RenumberHeaders();
            RecomputeHeaderStarts();
            RecomputeAllBeatStarts(); // later measures' beats keep their old starts otherwise
            inserted = at;
            return true;
        });
        return inserted;
    }

    public int InsertMeasureAfter(int measureIndex) => InsertMeasureAt(measureIndex + 1);

    /// <summary>Deletes a measure. Guard: the last measure cannot be deleted. Returns false when refused.</summary>
    public bool DeleteMeasure(int measureIndex)
    {
        if (_song.MeasureHeaders.Count <= 1) return false;
        if (HeaderAt(measureIndex) == null) return false;
        return _undo.Do(_song, "Delete measure", () =>
        {
            _song.MeasureHeaders.RemoveAt(measureIndex);
            foreach (var track in _song.Tracks) track.Measures.RemoveAt(measureIndex);
            RenumberHeaders();
            RecomputeHeaderStarts();
            RecomputeAllBeatStarts();
            return true;
        });
    }

    /// <summary>Deletes the inclusive 0-based measure range
    /// [fromIndex, toIndex] from the whole song (headers and every
    /// track), as ONE undo step. Refuses (false, no mutation) when the
    /// range is out of bounds or would remove every measure — a song
    /// always keeps at least one measure.</summary>
    public bool DeleteMeasureRange(int fromIndex, int toIndex)
    {
        int count = _song.MeasureHeaders.Count;
        if (fromIndex < 0 || toIndex < fromIndex || toIndex >= count) return false;
        if (count - (toIndex - fromIndex + 1) < 1) return false;
        return _undo.Do(_song, "Remove measures", () =>
        {
            _song.MeasureHeaders.RemoveRange(fromIndex, toIndex - fromIndex + 1);
            foreach (var track in _song.Tracks)
                track.Measures.RemoveRange(fromIndex, toIndex - fromIndex + 1);
            RenumberHeaders();
            RecomputeHeaderStarts();
            RecomputeAllBeatStarts();
            return true;
        });
    }

    public bool CopyMeasure(int measureIndex)
    {
        var header = HeaderAt(measureIndex);
        if (header == null) return false;
        var headerCopy = header.Clone();
        var measures = new List<Measure>();
        foreach (var track in _song.Tracks)
            measures.Add(track.Measures[measureIndex].Clone(headerCopy));
        _measureClipboard = (headerCopy, measures);
        return true;
    }

    /// <summary>Pastes the copied measure at 0-based <paramref name="index"/> (clamped). Returns the inserted index, or -1 when nothing was copied.
    /// The clipboard may hold a different number of per-track measures
    /// than the song now has tracks (copy → add/remove track → paste):
    /// tracks beyond the clipboard get a rest-filled empty measure and
    /// clipboard measures beyond the song's tracks are ignored, so the
    /// per-track measure counts always match the header count
    /// (indexing the clipboard by the current track count threw
    /// mid-paste and corrupted the song).</summary>
    public int PasteMeasure(int index)
    {
        if (_measureClipboard == null) return -1;
        int inserted = -1;
        var (clipHeader, clipMeasures) = _measureClipboard.Value;
        _undo.Do(_song, "Paste measure", () =>
        {
            int at = Math.Clamp(index, 0, _song.MeasureHeaders.Count);
            var header = clipHeader.Clone();
            _song.MeasureHeaders.Insert(at, header);
            header.Song = _song;
            for (int t = 0; t < _song.Tracks.Count; t++)
            {
                Measure measure;
                if (t < clipMeasures.Count)
                {
                    measure = clipMeasures[t].Clone(header);
                }
                else
                {
                    measure = new Measure(header);
                    SongManager.FillMeasureWithRests(measure);
                }
                measure.Track = _song.Tracks[t];
                _song.Tracks[t].Measures.Insert(at, measure);
            }
            RenumberHeaders();
            RecomputeHeaderStarts();
            RecomputeAllBeatStarts();
            inserted = at;
            return true;
        });
        return inserted;
    }

    public bool HasCopiedMeasure => _measureClipboard != null;

    // --- Beat editing ----------------------------------------------------------

    /// <summary>Creates a beat (rest when <paramref name="notes"/> is empty).
    /// Voice 0 carries <paramref name="duration"/>; voice 1 is a rest of the same duration.</summary>
    public static Beat CreateBeat(Duration duration, IEnumerable<(int String, int Fret)>? notes = null, int velocity = Velocities.Default)
    {
        var beat = new Beat { Velocity = velocity };
        beat.Voices[0].Duration = duration.Clone();
        beat.Voices[1].Duration = duration.Clone();
        if (notes != null)
            foreach (var (stringNumber, fret) in notes)
                beat.Voices[0].AddNote(new Note { String = stringNumber, Value = fret, Velocity = velocity });
        return beat;
    }

    /// <summary>
    /// Inserts a beat at 0-based <paramref name="beatIndex"/> in the measure
    /// (append when -1 / past the end). Rejected (false, no mutation) when
    /// the insert would push the measure over its time signature.
    /// Returns the inserted index, or -1 on rejection.
    /// </summary>
    public int InsertBeat(int trackIndex, int measureIndex, int beatIndex, Duration duration, IEnumerable<(int String, int Fret)>? notes = null, int velocity = Velocities.Default)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        var header = HeaderAt(measureIndex);
        if (measure == null || header == null || duration == null) return -1;
        int inserted = -1;
        _undo.Do(_song, "Insert beat", () =>
        {
            long newTime = duration.GetTime();
            if (MeasureUsedTicks(measure) + newTime > header.GetLength()) return false;
            int at = beatIndex < 0 || beatIndex > measure.Beats.Count ? measure.Beats.Count : beatIndex;
            var beat = CreateBeat(duration, notes, velocity);
            beat.Measure = measure;
            measure.Beats.Insert(at, beat);
            RecomputeMeasureBeatStarts(measure);
            inserted = at;
            return true;
        });
        return inserted;
    }

    public bool DeleteBeat(int trackIndex, int measureIndex, int beatIndex)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null || beatIndex < 0 || beatIndex >= measure.Beats.Count) return false;
        return _undo.Do(_song, "Delete beat", () =>
        {
            measure.Beats.RemoveAt(beatIndex);
            RecomputeMeasureBeatStarts(measure);
            // The following beats shift earlier and the measure is now short
            // by the deleted beat's length: fill the gap at the end with
            // eighth-note rests so the measure stays exactly full
 // (removeBeat + autoCompleteSilences). A measure
            // must never be left empty or under-full.
            SongManager.FillMeasureGap(measure);
            return true;
        });
    }

 /// <summary>Clean Beat: removes every
    /// note from the beat, leaving it as a rest. The beat itself stays in
    /// the measure — unlike DeleteBeat, which removes the whole beat.</summary>
    public bool CleanBeat(int trackIndex, int measureIndex, int beatIndex)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null || beat.IsRestBeat) return false;
        return _undo.Do(_song, "Clean beat", () =>
        {
            foreach (var voice in beat.Voices)
            {
                voice.Notes.Clear();
                voice.Empty = true;
            }
            return true;
        });
    }

    /// <summary>Clean Measure: removes every note from every beat of the
    /// measure, leaving all beats as rests.</summary>
    public bool CleanMeasure(int trackIndex, int measureIndex)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null) return false;
        bool any = false;
        foreach (var b in measure.Beats)
            if (!b.IsRestBeat) { any = true; break; }
        if (!any) return false;
        return _undo.Do(_song, "Clean measure", () =>
        {
            foreach (var b in measure.Beats)
                foreach (var voice in b.Voices)
                {
                    voice.Notes.Clear();
                    voice.Empty = true;
                }
            return true;
        });
    }

    /// <summary>Clean Measures: removes every note from every beat of
    /// the inclusive 0-based measure range [fromIndex, toIndex] —
    /// CleanMeasure semantics (beats and durations stay, the measures
    /// are left as rests) — on one track, or on every track when
    /// <paramref name="allTracks"/> is set. ONE undo step. Returns the
    /// number of measures (counted per track) that actually had notes
    /// removed; 0 — with no undo step taken — when the range is invalid
    /// or nothing in it had notes.</summary>
    public int CleanMeasureRange(int trackIndex, int fromIndex, int toIndex, bool allTracks)
    {
        int count = _song.MeasureHeaders.Count;
        if (fromIndex < 0 || toIndex < fromIndex || toIndex >= count) return 0;
        var targets = new List<Track>();
        if (allTracks) targets.AddRange(_song.Tracks);
        else
        {
            var track = TrackAt(trackIndex);
            if (track == null) return 0;
            targets.Add(track);
        }
        bool any = false;
        foreach (var track in targets)
            for (int m = fromIndex; m <= toIndex && !any; m++)
                foreach (var b in track.Measures[m].Beats)
                    if (!b.IsRestBeat) { any = true; break; }
        if (!any) return 0;
        int cleaned = 0;
        _undo.Do(_song, "Clean measures", () =>
        {
            foreach (var track in targets)
                for (int m = fromIndex; m <= toIndex; m++)
                {
                    var measure = track.Measures[m];
                    bool had = false;
                    foreach (var b in measure.Beats)
                        if (!b.IsRestBeat) { had = true; break; }
                    if (!had) continue;
                    foreach (var b in measure.Beats)
                        foreach (var voice in b.Voices)
                        {
                            voice.Notes.Clear();
                            voice.Empty = true;
                        }
                    cleaned++;
                }
            return true;
        });
        return cleaned;
    }

    /// <summary>Transposes every note in the song by <paramref name="semitones"/>
    /// (positive = up). Each note's fret shifts by that amount, clamped to
    /// the track's [0, MaxFret] range.</summary>
    public bool Transpose(int semitones)
    {
        if (semitones == 0) return false;
        return _undo.Do(_song, "Transpose", () =>
        {
            foreach (var track in _song.Tracks)
                foreach (var measure in track.Measures)
                    foreach (var beat in measure.Beats)
                        foreach (var voice in beat.Voices)
                            foreach (var note in voice.Notes)
                                note.Value = Math.Clamp(note.Value + semitones, 0, track.MaxFret);
            return true;
        });
    }

    /// <summary>Moves a contiguous range of beats one slot left (-1) or
 /// right (+1) within its measure (Move Beats). The
    /// <paramref name="beatIndices"/> must be the sorted 0-based indices of
    /// the range. Returns false when the block cannot move (it would leave
    /// the measure) or the indices are not a contiguous range.</summary>
    public bool MoveBeats(int trackIndex, int measureIndex, IEnumerable<int> beatIndices, int direction)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null || (direction != -1 && direction != 1)) return false;
        var indices = new List<int>(beatIndices);
        if (indices.Count == 0) return false;
        indices.Sort();
        for (int i = 1; i < indices.Count; i++)
            if (indices[i] != indices[i - 1] + 1) return false; // not contiguous
        if (indices[0] + direction < 0 || indices[^1] + direction >= measure.Beats.Count) return false;
        return _undo.Do(_song, "Move beats", () =>
        {
            var block = new List<Beat>();
            foreach (var i in indices) block.Add(measure.Beats[i]);
            // Remove highest first so the remaining indices stay valid.
            for (int i = indices.Count - 1; i >= 0; i--) measure.Beats.RemoveAt(indices[i]);
            int at = indices[0] + direction;
            foreach (var b in block) measure.Beats.Insert(at++, b);
            RecomputeMeasureBeatStarts(measure);
            return true;
        });
    }

    /// <summary>Moves the note on a string from its current voice to the
 /// other voice (Voice Up/Down). Returns false when there is
    /// no such note, it is already in the target voice, or the target voice
    /// already has a note on that string.</summary>
    public bool MoveNoteToVoice(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int toVoice)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null || toVoice < 0 || toVoice >= Beat.MaxVoices) return false;
        Voice? from = null;
        Note? note = null;
        foreach (var voice in beat.Voices)
            foreach (var n in voice.Notes)
                if (n.String == stringNumber) { from = voice; note = n; }
        if (from == null || note == null || from.Index == toVoice) return false;
        var target = beat.Voices[toVoice];
        foreach (var n in target.Notes)
            if (n.String == stringNumber) return false;
        return _undo.Do(_song, "Move note to voice " + (toVoice + 1), () =>
        {
            from!.Notes.Remove(note!);
            if (from.Notes.Count == 0) from.Empty = true;
            target.AddNote(note!);
            return true;
        });
    }

 /// <summary>Sets the line-break flag on a measure (Measure
    /// > Line Break): the layout starts a new system after this measure.
    /// The flag lives on the MeasureHeader, which is shared by all tracks,
    /// so only the measure index is needed.</summary>
    public bool SetMeasureLineBreak(int measureIndex, bool on)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || header.LineBreak == on) return false;
        return _undo.Do(_song, on ? "Line break" : "Remove line break", () =>
        {
            header.LineBreak = on;
            return true;
        });
    }

    /// <summary>Sets a beat's strum (stroke) direction and speed
 /// (Beat > Stroke Up/Down). Direction is Stroke.Up (1),
    /// Stroke.Down (-1) or Stroke.None (0); Value is a duration value for
    /// the strum speed. The model and MIDI export already render it.</summary>
    public bool SetBeatStroke(int trackIndex, int measureIndex, int beatIndex, int direction, int value)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        if (direction is not (Stroke.None or Stroke.Up or Stroke.Down)) return false;
        return _undo.Do(_song, "Stroke", () =>
        {
            beat.Stroke.Direction = direction;
            beat.Stroke.Value = value;
            return true;
        });
    }

 /// <summary>Sets a beat's pick-stroke direction (Beat >
    /// Pick Stroke Up/Down). Direction is PickStroke.Up (1), Down (-1) or
    /// None (0).</summary>
    public bool SetBeatPickStroke(int trackIndex, int measureIndex, int beatIndex, int direction)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        if (direction is not (PickStroke.None or PickStroke.Up or PickStroke.Down)) return false;
        return _undo.Do(_song, "Pick stroke", () =>
        {
            beat.PickStroke.Direction = direction;
            return true;
        });
    }

    public bool CopyBeats(int trackIndex, int measureIndex, IEnumerable<int> beatIndices)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null) return false;
        var copies = new List<Beat>();
        foreach (var i in beatIndices)
        {
            if (i < 0 || i >= measure.Beats.Count) return false;
            copies.Add(measure.Beats[i].Clone());
        }
        _beatClipboard = copies;
        return true;
    }

    public bool CutBeats(int trackIndex, int measureIndex, IEnumerable<int> beatIndices)
    {
        var indices = new List<int>(beatIndices);
        if (!CopyBeats(trackIndex, measureIndex, indices)) return false;
        indices.Sort((a, b) => b.CompareTo(a)); // delete highest first so indices stay valid
        return _undo.Do(_song, "Cut beats", () =>
        {
            var measure = MeasureAt(trackIndex, measureIndex)!;
            foreach (var i in indices) measure.Beats.RemoveAt(i);
            RecomputeMeasureBeatStarts(measure);
            // The following beats shift earlier; fill the gap at the end so
            // the measure stays exactly full (a measure must never be left
            // empty or under-full).
            SongManager.FillMeasureGap(measure);
            return true;
        });
    }

    /// <summary>One measure's slice of a paste plan: the existing beats it
    /// gives up, the clipboard beats placed into it, and the rests that
    /// complete it. Appended plans create a new measure at apply time.</summary>
    private sealed class PasteMeasurePlan
    {
        public PasteMeasurePlan(int measureIndex, bool appended, int startIndex,
            List<Beat> replaced, List<Beat> placed, List<Duration>? gapRests)
        {
            MeasureIndex = measureIndex;
            Appended = appended;
            StartIndex = startIndex;
            Replaced = replaced;
            Placed = placed;
            GapRests = gapRests;
        }

        public int MeasureIndex { get; }
        public bool Appended { get; }
        /// <summary>Index of the first replaced beat (the caret in the
        /// first measure, 0 in every measure the paste flows into).</summary>
        public int StartIndex { get; }
        public List<Beat> Replaced { get; }
        /// <summary>Clipboard beats assigned to this measure (cloned at
        /// apply time).</summary>
        public List<Beat> Placed { get; }
        public List<Duration>? GapRests { get; }
    }

    /// <summary>
    /// Pastes the copied beats at 0-based <paramref name="beatIndex"/> in
    /// the target measure, REPLACING existing beats along the timeline
    /// from the caret. The beats replaced are the selected range when
    /// <paramref name="replaceCount"/> is greater than 0 (counted along
    /// the timeline from the caret, across measure boundaries),
    /// otherwise the beats from the caret onward that the clipboard's
    /// total duration covers — recomputed measure by measure as
    /// placement proceeds, so the freed time always matches what is
    /// placed. Placement flows through the measures that follow the
    /// caret: a clipboard beat is placed in the current measure while it
    /// fits in the space the replaced beats freed there; a beat that
    /// does not fit moves whole to the next measure (beats are never
    /// split at a barline) and the leftover space is auto-completed
    /// with rests, so every measure stays exactly full. New measures
    /// are appended at the end of the song only when the clipboard runs
    /// past the last existing measure. The paste is refused (null, no
    /// mutation) when a clipboard beat is longer than a whole measure
    /// it would land in, or when a leftover gap cannot be expressed as
    /// rests. One undo step. Returns the (measure, beat) positions of
    /// the newly pasted beats, or null on rejection / empty clipboard.
    /// </summary>
    public List<(int Measure, int Beat)>? PasteBeats(int trackIndex, int measureIndex, int beatIndex, int replaceCount = 0)
    {
        if (_beatClipboard == null || _beatClipboard.Count == 0) return null;
        var track = TrackAt(trackIndex);
        var measure = MeasureAt(trackIndex, measureIndex);
        var header = HeaderAt(measureIndex);
        if (track == null || measure == null || header == null) return null;

        int existingCount = _song.MeasureHeaders.Count;
        // An appended measure inherits the last header's time signature
        // (SongManager.AddNewMeasure copies it forward), so every
        // appended measure has this length.
        long appendedLength = _song.MeasureHeaders[^1].GetPreciseLength();
        int at = Math.Clamp(beatIndex, 0, measure.Beats.Count);

        // The explicit selection span, clamped to the beats that
        // actually exist from the caret to the end of the song.
        int spanLeft = 0;
        if (replaceCount > 0)
        {
            int available = 0;
            for (int i = measureIndex; i < existingCount; i++)
                available += track.Measures[i].Beats.Count - (i == measureIndex ? at : 0);
            spanLeft = Math.Min(replaceCount, available);
        }

        // --- Plan (no mutation: UndoManager.Do rolls back when the
        // action THROWS, but a false return records nothing and undoes
        // nothing, so a refusal must be decided before anything is
        // changed) ---
        var plans = new List<PasteMeasurePlan>();
        int cb = 0; // next clipboard beat to place
        int mi = measureIndex;
        while (cb < _beatClipboard.Count || spanLeft > 0)
        {
            bool appended = mi >= existingCount;
            var m = appended ? null : track.Measures[mi];
            long length = appended ? appendedLength : HeaderAt(mi)!.GetPreciseLength();
            long used = 0;
            if (m != null) foreach (var b in m.Beats) used += BeatTimePrecise(b);
            int startIdx = mi == measureIndex ? at : 0;

            // The beats this measure gives up: the selection span while
            // it lasts, otherwise the beats the remaining clipboard
            // duration covers.
            var replaced = new List<Beat>();
            if (m != null)
            {
                if (spanLeft > 0)
                {
                    for (int i = startIdx; i < m.Beats.Count && replaced.Count < spanLeft; i++)
                        replaced.Add(m.Beats[i]);
                    spanLeft -= replaced.Count;
                }
                else if (cb < _beatClipboard.Count)
                {
                    long remaining = 0;
                    for (int i = cb; i < _beatClipboard.Count; i++)
                        remaining += BeatTimePrecise(_beatClipboard[i]);
                    long covered = 0;
                    for (int i = startIdx; i < m.Beats.Count && covered < remaining; i++)
                    {
                        replaced.Add(m.Beats[i]);
                        covered += BeatTimePrecise(m.Beats[i]);
                    }
                }
            }
            long freed = 0;
            foreach (var b in replaced) freed += BeatTimePrecise(b);
            long free = length - (used - freed);

            // Place clipboard beats while each fits in the space left;
            // the first beat that does not fit closes this measure and
            // moves whole to the next one.
            var placed = new List<Beat>();
            while (cb < _beatClipboard.Count)
            {
                long t = BeatTimePrecise(_beatClipboard[cb]);
                if (t > free) break;
                placed.Add(_beatClipboard[cb]);
                free -= t;
                cb++;
            }
            if (placed.Count == 0 && cb < _beatClipboard.Count
                && BeatTimePrecise(_beatClipboard[cb]) > length)
                return null; // longer than a whole measure: fits nowhere

            // Validate the gap fill now, so the apply step cannot fail
            // halfway.
            List<Duration>? gapRests = null;
            if (free > 0)
            {
                gapRests = SongManager.SplitIntoEighthRests(free);
                if (gapRests == null) return null;
            }
            plans.Add(new PasteMeasurePlan(mi, appended, startIdx, replaced, placed, gapRests));
            mi++;
            // Safety net only: every pass places a beat, consumes a
            // selection beat, or closes a measure, and an appended
            // measure always fits the next beat or refuses above.
            if (mi > existingCount + _beatClipboard.Count + replaceCount + 2) return null;
        }

        // --- Apply (one undo step) ---
        List<(int Measure, int Beat)>? pasted = null;
        _undo.Do(_song, "Paste beats", () =>
        {
            var positions = new List<(int Measure, int Beat)>();
            var created = new HashSet<Beat>();
            Beat? firstPasted = null;
            bool anyAppended = false;
            foreach (var plan in plans)
            {
                Measure target;
                if (plan.Appended)
                {
                    anyAppended = true;
                    // AddNewMeasure takes no undo step of its own, so
                    // the whole paste (including the new measures)
                    // stays one undo step. The new measure inherits
                    // the previous measure's clef and key signature
                    // per track (SongManager.AddNewMeasure).
                    SongManager.AddNewMeasure(_song, _song.MeasureHeaders.Count + 1);
                    target = track.Measures[plan.MeasureIndex];
                }
                else
                {
                    target = track.Measures[plan.MeasureIndex];
                    foreach (var b in plan.Replaced) target.Beats.Remove(b);
                }
                int insertAt = plan.StartIndex;
                foreach (var clip in plan.Placed)
                {
                    var copy = clip.Clone();
                    copy.Measure = target;
                    target.Beats.Insert(insertAt, copy);
                    created.Add(copy);
                    firstPasted ??= copy;
                    positions.Add((plan.MeasureIndex, insertAt));
                    insertAt++;
                }
                if (plan.GapRests != null)
                    foreach (var d in plan.GapRests)
                    {
                        var rest = CreateBeat(d);
                        rest.Measure = target;
                        target.Beats.Add(rest);
                        created.Add(rest);
                    }
                RecomputeMeasureBeatStarts(target);
            }
            if (anyAppended)
            {
                // The other tracks' new measures start empty; fill them
                // so no track is left with a measure that has no beat
                // to click on.
                SongManager.AutoCompleteEmptyMeasures(_song);
                RecomputeHeaderStarts();
                RecomputeAllBeatStarts();
            }
            RepairPasteBoundaryTies(track, measureIndex, plans, created, firstPasted);
            pasted = positions;
            return true;
        });
        return pasted;
    }

    /// <summary>
    /// Repairs tie flags at the two paste boundaries, inside the paste's
    /// undo step. The tie flag lives on the target note ("tied from the
    /// previous note on the same string"), so two notes can be left
    /// with a flag whose source the paste changed: the first pasted
    /// note (tied, in the source, from a beat that was not copied) and
    /// the first kept note after the replaced span (tied from a beat
    /// the paste replaced). Each keeps its flag only when the beat now
    /// immediately before it holds a note on the same string with the
    /// same value in the same voice; otherwise the flag is cleared.
    /// Ties inside the pasted block, and ties the paste never went
    /// near, are untouched.
    /// </summary>
    private static void RepairPasteBoundaryTies(Track track, int firstMeasure,
        List<PasteMeasurePlan> plans, HashSet<Beat> created, Beat? firstPasted)
    {
        if (firstPasted == null || plans.Count == 0) return;
        int lastMeasure = plans[^1].MeasureIndex;
        int scanEnd = Math.Min(lastMeasure + 1, track.Measures.Count - 1);
        Beat? prev = null;
        if (firstMeasure > 0)
        {
            var before = track.Measures[firstMeasure - 1];
            if (before.Beats.Count > 0) prev = before.Beats[^1];
        }
        Beat? firstPastedPrev = null;
        Beat? boundary = null;
        Beat? boundaryPrev = null;
        bool seenCreated = false;
        for (int mIdx = firstMeasure; mIdx <= scanEnd; mIdx++)
        {
            foreach (var beat in track.Measures[mIdx].Beats)
            {
                if (ReferenceEquals(beat, firstPasted)) firstPastedPrev = prev;
                if (created.Contains(beat)) seenCreated = true;
                else if (seenCreated && boundary == null)
                {
                    boundary = beat;
                    boundaryPrev = prev;
                }
                prev = beat;
            }
            if (boundary != null && firstPastedPrev != null) break;
        }
        RepairTieFlag(firstPasted, firstPastedPrev);
        if (boundary != null) RepairTieFlag(boundary, boundaryPrev);
    }

    private static void RepairTieFlag(Beat beat, Beat? prevBeat)
    {
        for (int v = 0; v < beat.Voices.Length; v++)
        {
            foreach (var note in beat.Voices[v].Notes)
            {
                if (!note.TiedNote) continue;
                bool hasSource = prevBeat != null
                    && prevBeat.Voices[v].Notes.Any(n => n.String == note.String && n.Value == note.Value);
                if (!hasSource) note.TiedNote = false;
            }
        }
    }

    public bool HasCopiedBeats => _beatClipboard != null && _beatClipboard.Count > 0;

    /// <summary>
    /// Copies beats at (0-based) (measure, beat) positions, in the given
    /// order (sorted by measure, then beat), into the beat clipboard.
    /// Positions may span measures — this is what multi-beat selection
    /// copies. Paste inserts them flat, in order, at the caret.
    /// </summary>
    public bool CopyBeatsMulti(int trackIndex, IEnumerable<(int Measure, int Beat)> positions)
    {
        var track = TrackAt(trackIndex);
        if (track == null) return false;
        var ordered = new List<(int Measure, int Beat)>(positions);
        ordered.Sort(static (a, b) =>
        {
            int byMeasure = a.Measure.CompareTo(b.Measure);
            return byMeasure != 0 ? byMeasure : a.Beat.CompareTo(b.Beat);
        });
        var copies = new List<Beat>();
        foreach (var (measureIndex, beatIndex) in ordered)
        {
            if (measureIndex < 0 || measureIndex >= track.Measures.Count) return false;
            var measure = track.Measures[measureIndex];
            if (beatIndex < 0 || beatIndex >= measure.Beats.Count) return false;
            copies.Add(measure.Beats[beatIndex].Clone());
        }
        if (copies.Count == 0) return false;
        _beatClipboard = copies;
        return true;
    }

    /// <summary>
    /// Copies then deletes beats at (0-based) (measure, beat) positions,
    /// possibly spanning measures, as ONE undo step ("Cut beats").
    /// Returns false (no mutation) when any position is invalid.
    /// </summary>
    public bool CutBeatsMulti(int trackIndex, IEnumerable<(int Measure, int Beat)> positions)
    {
        var track = TrackAt(trackIndex);
        if (track == null) return false;
        var ordered = new List<(int Measure, int Beat)>(positions);
        ordered.Sort(static (a, b) =>
        {
            int byMeasure = a.Measure.CompareTo(b.Measure);
            return byMeasure != 0 ? byMeasure : a.Beat.CompareTo(b.Beat);
        });
        foreach (var (measureIndex, beatIndex) in ordered)
        {
            if (measureIndex < 0 || measureIndex >= track.Measures.Count) return false;
            if (beatIndex < 0 || beatIndex >= track.Measures[measureIndex].Beats.Count) return false;
        }
        if (ordered.Count == 0) return false;
        if (!CopyBeatsMulti(trackIndex, ordered)) return false;
        return _undo.Do(_song, "Cut beats", () =>
        {
            // Delete highest beat first within each measure so the
            // remaining indices stay valid; measures are independent.
            var byMeasure = new Dictionary<int, List<int>>();
            foreach (var (measureIndex, beatIndex) in ordered)
            {
                if (!byMeasure.TryGetValue(measureIndex, out var list))
                    byMeasure[measureIndex] = list = new List<int>();
                list.Add(beatIndex);
            }
            foreach (var (measureIndex, beatIndices) in byMeasure)
            {
                beatIndices.Sort((a, b) => b.CompareTo(a));
                var measure = track.Measures[measureIndex];
                foreach (var i in beatIndices) measure.Beats.RemoveAt(i);
                RecomputeMeasureBeatStarts(measure);
                // Fill the gap at the end so the measure stays exactly full.
                SongManager.FillMeasureGap(measure);
            }
            return true;
        });
    }

    // --- Mixer editing (undoable) -------------------------------------------------
    // The mixer and track-list views used to write channel/track values
    // straight through, bypassing the undo stack. These setters route the
    // same writes through it, one step per discrete change, so Ctrl+Z
    // undoes a volume / pan / effect / instrument / mute / solo change. Slider
    // drags coalesce instead: the view snapshots with
    // BeginCoalescedEdit, applies each tick directly, and commits one
    // step with EndCoalescedEdit when the gesture ends.

    /// <summary>Takes a snapshot for a coalesced (gesture) edit; pair with <see cref="EndCoalescedEdit"/>.</summary>
    public Song BeginCoalescedEdit() => _song.Clone();

    /// <summary>Records one undo step from a snapshot taken with <see cref="BeginCoalescedEdit"/>.</summary>
    public void EndCoalescedEdit(Song before, string label)
        => _undo.RecordMemento(before, _song.Clone(), label);

    public bool SetMixerVolume(int trackIndex, int volume)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        volume = Math.Clamp(volume, 0, 127);
        return _undo.Do(_song, "Change volume", () => { channel.Volume = volume; return true; });
    }

    public bool SetMixerPan(int trackIndex, int pan)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        pan = Math.Clamp(pan, 0, 127);
        return _undo.Do(_song, "Change pan", () => { channel.Pan = pan; return true; });
    }

    public bool SetMixerChorus(int trackIndex, int chorus)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        chorus = Math.Clamp(chorus, 0, 127);
        return _undo.Do(_song, "Change chorus", () => { channel.Chorus = chorus; return true; });
    }

    public bool SetMixerReverb(int trackIndex, int reverb)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        reverb = Math.Clamp(reverb, 0, 127);
        return _undo.Do(_song, "Change reverb", () => { channel.Reverb = reverb; return true; });
    }

    public bool SetMixerPhaser(int trackIndex, int phaser)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        phaser = Math.Clamp(phaser, 0, 127);
        return _undo.Do(_song, "Change phaser", () => { channel.Phaser = phaser; return true; });
    }

    public bool SetMixerTremolo(int trackIndex, int tremolo)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        tremolo = Math.Clamp(tremolo, 0, 127);
        return _undo.Do(_song, "Change tremolo", () => { channel.Tremolo = tremolo; return true; });
    }

    /// <summary>GM programs 32-39 are the bass family (Acoustic Bass
    /// through Synth Bass 2).</summary>
    private static bool IsBassProgram(int program) => program is >= 32 and <= 39;

    /// <summary>Default a track's measures to the bass clef. KordTab rule:
 /// a bass track reads in bass clef. The reference
    /// has no equivalent defaulting — its clef is an independent
    /// per-measure property — so this runs only at track creation and at
    /// the moment an instrument change crosses into the bass family,
    /// inside the same undo step. A clef the user picks afterwards
    /// (SetMeasureClef) is never overridden, and clefs stored in a
    /// loaded file are left alone.</summary>
    private static void DefaultBassClef(Track track)
    {
        foreach (var measure in track.Measures) measure.Clef = Measure.ClefBass;
    }

    public bool SetMixerProgram(int trackIndex, int program)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        if (program is < 0 or > 127) return false;
        var track = TrackAt(trackIndex);
        int oldProgram = channel.Program;
        return _undo.Do(_song, "Change instrument", () =>
        {
            channel.Program = program;
            if (track != null && IsBassProgram(program) && !IsBassProgram(oldProgram))
                DefaultBassClef(track);
            return true;
        });
    }

    public bool SetMixerMute(int trackIndex, bool mute)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        return _undo.Do(_song, mute ? "Mute track" : "Unmute track",
            () => { channel.Mute = mute; return true; });
    }

    public bool SetMixerSolo(int trackIndex, bool solo)
    {
        var channel = Mixer.GetChannel(_song, trackIndex);
        if (channel == null) return false;
        return _undo.Do(_song, solo ? "Solo track" : "Unsolo track",
            () => { channel.Solo = solo; return true; });
    }

    // --- Note / beat property editing -------------------------------------------

    /// <summary>
    /// Adds a note to a beat (chord entry: several notes on one beat), or
    /// changes the fret when a note on that string already exists there.
    /// Returns the note, or null when the string/fret is out of range.
    /// </summary>
    /// <summary>Adds a note to a beat (or edits the fret when the string
    /// already has a note in either voice). New notes go into
    /// <paramref name="voiceIndex"/> (Edit > Voice 1/2); an existing note
    /// on the string is edited in place whichever voice it is in.</summary>
    public Note? AddNoteToBeat(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int fret, int velocity = Velocities.Default, int voiceIndex = 0)
    {
        var track = TrackAt(trackIndex);
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (track == null || beat == null) return null;
        if (stringNumber < 1 || stringNumber > track.StringCount) return null;
        if (fret < 0 || fret > track.MaxFret) return null;
        Note? result = null;
        _undo.Do(_song, "Add note", () =>
        {
            foreach (var voice in beat.Voices)
                foreach (var note in voice.Notes)
                    if (note.String == stringNumber)
                    {
                        note.Value = fret;
                        note.Velocity = velocity;
                        result = note;
                        return true;
                    }
            var newNote = new Note { String = stringNumber, Value = fret, Velocity = velocity };
            beat.Voices[Math.Clamp(voiceIndex, 0, Beat.MaxVoices - 1)].AddNote(newNote);
            result = newNote;
            return true;
        });
        return result;
    }

 /// <summary>Adds a drum note to a beat on a percussion track (
    /// model: the note's Value IS the GM drum pitch, and its String is the
    /// drum map's preferred string for that pitch — see
 /// allocatePercussionNotesToStrings). If the preferred
    /// string is already taken by another note on the same beat and voice,
    /// the nearest free string is used instead, so two drums on one beat
    /// never collide. Returns null when the track is not percussion or the
 /// pitch is out of range (1-100, percussion pitch range).</summary>
    public Note? AddDrumNoteToBeat(int trackIndex, int measureIndex, int beatIndex, int drumPitch, int velocity = Velocities.Default, int voiceIndex = 0)
    {
        var track = TrackAt(trackIndex);
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (track == null || beat == null) return null;
        if (!track.IsPercussion()) return null;
        if (drumPitch < 1 || drumPitch > 100) return null;
        Note? result = null;
        _undo.Do(_song, "Add drum note", () =>
        {
            var voice = beat.Voices[Math.Clamp(voiceIndex, 0, Beat.MaxVoices - 1)];
            int stringNumber = AllocateDrumString(voice, DrumMap.PreferredString(drumPitch), null);
            foreach (var note in voice.Notes)
                if (note.String == stringNumber)
                {
                    note.Value = drumPitch;
                    note.Velocity = velocity;
                    result = note;
                    return true;
                }
            var newNote = new Note { String = stringNumber, Value = drumPitch, Velocity = velocity };
            voice.AddNote(newNote);
            result = newNote;
            return true;
        });
        return result;
    }

    /// <summary>Changes an existing note's drum pitch (and its string, to
    /// the new drum's preferred string) on a percussion track. The note is
    /// found by its string on the beat; returns false when there is no such
    /// note, the track is not percussion, or the pitch is out of range.
    /// A pitch with no drum-map entry (a raw number typed on a drum
    /// track) is stored as-is; pass <paramref name="targetString"/> (the
    /// caret's string) so the note displays there — the map has no
    /// preferred string for it.</summary>
    public bool SetDrumNotePitch(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int drumPitch, int targetString = 0)
    {
        var track = TrackAt(trackIndex);
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (track == null || beat == null) return false;
        if (!track.IsPercussion()) return false;
        if (drumPitch < 1 || drumPitch > 100) return false;
        return _undo.Do(_song, "Change drum", () =>
        {
            foreach (var voice in beat.Voices)
                foreach (var note in voice.Notes)
                    if (note.String == stringNumber)
                    {
                        note.Value = drumPitch;
                        int preferred = targetString >= 1 && targetString <= track.StringCount
                            ? targetString
                            : DrumMap.PreferredString(drumPitch);
                        note.String = AllocateDrumString(voice, preferred, note);
                        return true;
                    }
            return false;
        });
    }

    /// <summary>String for a drum note on a beat: the preferred string
    /// (the drum map's, or an explicit target), or the nearest free
    /// string on the same voice when the preferred one is taken by
    /// another note (
    /// allocatePercussionNotesToStrings). <paramref name="except"/> is
    /// the note being moved, which does not count as taken.</summary>
    private static int AllocateDrumString(Voice voice, int preferred, Note? except)
    {
        var taken = new HashSet<int>();
        foreach (var n in voice.Notes)
            if (n != except) taken.Add(n.String);
        if (!taken.Contains(preferred)) return preferred;
        // Nearest free string (1-6), preferring the one above the preferred.
        for (int d = 1; d <= 6; d++)
        {
            if (preferred + d <= 6 && !taken.Contains(preferred + d)) return preferred + d;
            if (preferred - d >= 1 && !taken.Contains(preferred - d)) return preferred - d;
        }
        return preferred;
    }

    /// <summary>
    /// Deletes the note on <paramref name="stringNumber"/> from each of the
 /// beats at <paramref name="positions"/> (
 /// over a beat range), in a single undo step.
    /// A note beat loses the note on that string and stays in place
    /// (becoming a rest when its last note goes). A rest beat is removed
    /// whole: the following beats shift earlier to close the gap, and a
    /// rest of the same duration is added at the end of the measure — so
    /// deleting a rest sends it to the end of the measure. KordTab keeps
    /// both voices on one duration, so a rest is always moved as a whole
    /// beat (a beat with a note in either voice counts as a note beat and
    /// is never moved; a rest in voice 2 alone cannot be moved without
    /// disturbing voice 1). Returns the number of beats changed (notes
    /// removed + rests moved).
    /// </summary>
    public int DeleteNotesOrRests(int trackIndex, IEnumerable<(int Measure, int Beat)> positions, int stringNumber)
    {
        var track = TrackAt(trackIndex);
        if (track == null) return 0;
        var ordered = new List<(int Measure, int Beat)>(positions);
        ordered.Sort(static (a, b) =>
        {
            int byMeasure = a.Measure.CompareTo(b.Measure);
            return byMeasure != 0 ? byMeasure : a.Beat.CompareTo(b.Beat);
        });
        int changed = 0;
        _undo.Do(_song, "Delete note or rest", () =>
        {
            // Group by measure and resolve the Beat objects up front:
            // removing rests shifts the indices of the beats after them.
            var byMeasure = new Dictionary<int, List<Beat>>();
            foreach (var (measureIndex, beatIndex) in ordered)
            {
                if (measureIndex < 0 || measureIndex >= track.Measures.Count) continue;
                var measure = track.Measures[measureIndex];
                if (beatIndex < 0 || beatIndex >= measure.Beats.Count) continue;
                if (!byMeasure.TryGetValue(measureIndex, out var list))
                    byMeasure[measureIndex] = list = new List<Beat>();
                var beat = measure.Beats[beatIndex];
                if (!list.Contains(beat)) list.Add(beat);
            }
            foreach (var (measureIndex, beats) in byMeasure)
            {
                var measure = track.Measures[measureIndex];
                // Rests: remove each rest beat whole, in measure order,
                // remembering its duration so it can be re-added at the end.
                var movedDurations = new List<Duration>();
                foreach (var beat in beats)
                {
                    if (!beat.IsRestBeat) continue;
                    movedDurations.Add(beat.Voices[0].Duration.Clone());
                    measure.Beats.Remove(beat);
                    changed++;
                }
                // Notes: remove the note on the string; the beat stays in
                // place and becomes a rest when its last note goes.
                foreach (var beat in beats)
                {
                    if (beat.IsRestBeat) continue;
                    foreach (var voice in beat.Voices)
                    {
                        var note = voice.Notes.FirstOrDefault(n => n.String == stringNumber);
                        if (note != null)
                        {
                            voice.Notes.Remove(note);
                            if (voice.Notes.Count == 0) voice.Empty = true;
                            changed++;
                            break; // one note per string per beat
                        }
                    }
                }
                // Re-add each deleted rest at the end, in the order it was
                // removed, so the measure stays exactly full.
                foreach (var d in movedDurations)
                {
                    var rest = CreateBeat(d);
                    rest.Measure = measure;
                    measure.Beats.Add(rest);
                }
                RecomputeMeasureBeatStarts(measure);
            }
            return changed > 0;
        });
        return changed;
    }

    /// <summary>Removes the note on <paramref name="stringNumber"/> from a beat (any voice). Returns false when there is no such note.</summary>
    public bool RemoveNoteFromBeat(int trackIndex, int measureIndex, int beatIndex, int stringNumber)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber)
                    return _undo.Do(_song, "Remove note", () =>
                    {
                        voice.Notes.Remove(note);
                        if (voice.Notes.Count == 0) voice.Empty = true;
                        return true;
                    });
        return false;
    }

    /// <summary>Sets the fret of an existing note (no-op false when the note is not there).</summary>
    public bool SetNoteFret(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int fret)
    {
        var track = TrackAt(trackIndex);
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (track == null || beat == null || fret < 0 || fret > track.MaxFret) return false;
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber)
                    return _undo.Do(_song, "Change fret", () => { note.Value = fret; return true; });
        return false;
    }

 /// <summary>Sets one note's velocity (dynamic), clamped to 15–127 range.</summary>
    public bool SetNoteVelocity(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int velocity)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        velocity = Math.Clamp(velocity, Velocities.MinVelocity, Velocities.ForteFortissimo);
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber)
                    return _undo.Do(_song, "Change dynamic", () => { note.Velocity = velocity; return true; });
        return false;
    }

    /// <summary>Finds the note on a string in a beat. When
    /// <paramref name="voiceIndex"/> names a voice, that voice is
    /// searched first (the caller may know exactly which voice the
    /// selected note lives in); all voices are searched as a fallback,
    /// matching SetNoteFret/SetNoteVelocity's first-match behaviour.</summary>
    private Note? FindNote(int trackIndex, int measureIndex, int beatIndex, int stringNumber, int voiceIndex)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return null;
        if (voiceIndex >= 0 && voiceIndex < beat.Voices.Length)
            foreach (var note in beat.Voices[voiceIndex].Notes)
                if (note.String == stringNumber)
                    return note;
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber)
                    return note;
        return null;
    }

    /// <summary>Sets (or, when null, removes) one note's bend, applied
    /// through the effect dialogs. One undo step; the effect is cloned
    /// on apply so later dialog edits cannot mutate the song. The
 /// NoteEffect setter enforces mutual-exclusion rules.</summary>
    public bool SetNoteBend(int trackIndex, int measureIndex, int beatIndex, int stringNumber, EffectBend? bend, int voiceIndex = -1)
    {
        var note = FindNote(trackIndex, measureIndex, beatIndex, stringNumber, voiceIndex);
        if (note == null) return false;
        var applied = bend?.Clone();
        return _undo.Do(_song, applied == null ? "Remove bend" : "Bend",
            () => { note.Effect.Bend = applied; return true; });
    }

    /// <summary>Sets (or, when null, removes) one note's harmonic. One
    /// undo step; the effect is cloned on apply.</summary>
    public bool SetNoteHarmonic(int trackIndex, int measureIndex, int beatIndex, int stringNumber, EffectHarmonic? harmonic, int voiceIndex = -1)
    {
        var note = FindNote(trackIndex, measureIndex, beatIndex, stringNumber, voiceIndex);
        if (note == null) return false;
        var applied = harmonic?.Clone();
        return _undo.Do(_song, applied == null ? "Remove harmonic" : "Harmonic",
            () => { note.Effect.Harmonic = applied; return true; });
    }

    /// <summary>Sets (or, when null, removes) one note's grace note.
    /// One undo step; the effect is cloned on apply.</summary>
    public bool SetNoteGrace(int trackIndex, int measureIndex, int beatIndex, int stringNumber, EffectGrace? grace, int voiceIndex = -1)
    {
        var note = FindNote(trackIndex, measureIndex, beatIndex, stringNumber, voiceIndex);
        if (note == null) return false;
        var applied = grace?.Clone();
        return _undo.Do(_song, applied == null ? "Remove grace note" : "Grace note",
            () => { note.Effect.Grace = applied; return true; });
    }

    /// <summary>Sets (or, when null, removes) one note's trill. One undo
    /// step; the effect is cloned on apply. The NoteEffect setter
 /// enforces mutual-exclusion rules.</summary>
    public bool SetNoteTrill(int trackIndex, int measureIndex, int beatIndex, int stringNumber, EffectTrill? trill, int voiceIndex = -1)
    {
        var note = FindNote(trackIndex, measureIndex, beatIndex, stringNumber, voiceIndex);
        if (note == null) return false;
        var applied = trill?.Clone();
        return _undo.Do(_song, applied == null ? "Remove trill" : "Trill",
            () => { note.Effect.Trill = applied; return true; });
    }

    /// <summary>Sets (or, when null, removes) one note's tremolo
    /// picking. One undo step; the effect is cloned on apply. The
 /// NoteEffect setter enforces mutual-exclusion rules.</summary>
    public bool SetNoteTremoloPicking(int trackIndex, int measureIndex, int beatIndex, int stringNumber, EffectTremoloPicking? tremoloPicking, int voiceIndex = -1)
    {
        var note = FindNote(trackIndex, measureIndex, beatIndex, stringNumber, voiceIndex);
        if (note == null) return false;
        var applied = tremoloPicking?.Clone();
        return _undo.Do(_song, applied == null ? "Remove tremolo picking" : "Tremolo picking",
            () => { note.Effect.TremoloPicking = applied; return true; });
    }

    /// <summary>Splits a precise-time length into valid durations —
    /// delegates to the one shared splitter (DurationMath.SplitExact)
    /// with the FULL candidate set: every supported
    /// duration (all values × all divisions × dot states, exactly the
    /// set <see cref="Duration.SplitPreciseDuration"/> splits over),
    /// plus the preferred duration's division family when it is an
    /// exotic division outside the standard set. The restricted set
    /// this method used before (normal division + the preferred's
    /// division only) refused edits whose freed gap was exactly
    /// expressible in another standard division — e.g. shortening a
    /// triplet-whole left a triplet-quarter gap no candidate could
    /// fill. The
    /// <paramref name="preferred"/> duration fills as much of the
    /// length as it divides first (so a quarter shortened to an eighth
    /// is refilled with eighth rests). Returns null when the length
    /// cannot be expressed exactly.</summary>
    public static List<Duration>? SplitPreciseDuration(long preciseLength, Duration? preferred)
    {
        var candidates = DurationMath.AllDurations();
        if (preferred != null && !preferred.Division.IsNormal
            && DivisionType.FromEntersTimes(preferred.Division.Enters, preferred.Division.Times) == null)
        {
            // An exotic division the standard set does not contain:
            // keep the old behaviour of offering its whole family.
            foreach (var value in new[] { Duration.Whole, Duration.Half, Duration.Quarter, Duration.Eighth,
                Duration.Sixteenth, Duration.ThirtySecond, Duration.SixtyFourth })
                foreach (var (dotted, doubleDotted) in new[] { (false, false), (true, false), (false, true) })
                    candidates.Add(new Duration { Value = value, Dotted = dotted, DoubleDotted = doubleDotted, Division = preferred.Division.Clone() });
        }
        return DurationMath.SplitExact(preciseLength, candidates, preferred);
    }

    /// <summary>
    /// Changes a beat's duration (whole/half/quarter/eighth/sixteenth/
    /// thirty-second, dotted / double-dotted, triplet via
    /// <paramref name="divisionEnters"/>/<paramref name="divisionTimes"/> e.g. 3/2).
    /// Both voices get the new duration (as in Views/TabStaffView.ChangeDuration).
 ///.changeDuration (tryMove = true):
    /// shortening fills the freed time with rest beats (preferring the new
    /// duration, so a quarter shortened to an eighth leaves an eighth rest
    /// next to it, and a quarter shortened to a sixteenth leaves three
    /// sixteenth rests); lengthening absorbs immediately-following rest
    /// beats first, then later rest beats in the measure, and only ever
    /// consumes rests — following notes are never deleted or merged, they
    /// just shift later. Rejected (false, no mutation) when the measure
    /// cannot be kept exactly full with valid durations after the change
    /// (e.g. lengthening past the measure end with no rest time to absorb,
    /// or shortening leaving a gap that cannot be split into valid durations).
    /// </summary>
    public bool SetBeatDuration(int trackIndex, int measureIndex, int beatIndex,
        int durationValue, bool dotted = false, bool doubleDotted = false,
        int divisionEnters = 1, int divisionTimes = 1)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        var header = HeaderAt(measureIndex);
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (measure == null || header == null || beat == null) return false;
        if (durationValue is not (Duration.Whole or Duration.Half or Duration.Quarter or Duration.Eighth
            or Duration.Sixteenth or Duration.ThirtySecond or Duration.SixtyFourth)) return false;
        var newDuration = new Duration
        {
            Value = durationValue, Dotted = dotted, DoubleDotted = doubleDotted,
            Division = new DivisionType(divisionEnters, divisionTimes),
        };
        // Plan everything BEFORE mutating: UndoManager.Do rolls back
        // when the action throws, but NOT on a false return, so no
        // mutation may happen on the failure path.
        long oldPrecise = BeatTimePrecise(beat);
        long newPrecise = newDuration.GetPreciseTime();
        long delta = newPrecise - oldPrecise;
        int beatPos = measure.Beats.IndexOf(beat);
        // Shortening: rest durations to insert right after the changed beat.
        List<Duration>? fillRests = null;
        // Lengthening: rests to delete (Replacement null) or shorten.
        var absorb = new List<(int Index, List<Duration>? Replacement)>();
        if (delta < 0)
        {
            fillRests = SplitPreciseDuration(-delta, newDuration);
            if (fillRests == null) return false;
        }
        else if (delta > 0)
        {
            long need = delta;
            // Free time at the end of an under-full measure absorbs first.
            long usedPrecise = 0;
            foreach (var b in measure.Beats) usedPrecise += BeatTimePrecise(b);
            long freePrecise = header.GetPreciseLength() - usedPrecise;
            if (freePrecise > 0) need -= Math.Min(freePrecise, need);
            if (need > 0)
            {
                // Walk the beats after the changed beat, earliest first:
                // immediately-following rests are absorbed before later ones.
                for (int i = beatPos + 1; i < measure.Beats.Count && need > 0; i++)
                {
                    var b = measure.Beats[i];
                    if (!b.IsRestBeat) continue; // never absorb/delete notes
                    long restTime = BeatTimePrecise(b);
                    if (restTime <= need)
                    {
                        absorb.Add((i, null)); // delete this rest beat
                        need -= restTime;
                    }
                    else
                    {
                        // Shorten this rest to (restTime - need).
                        var leftover = SplitPreciseDuration(restTime - need, null);
                        if (leftover == null) continue; // cannot shorten this one; try the next rest
                        absorb.Add((i, leftover));
                        need = 0;
                    }
                }
                if (need > 0) return false; // not enough rest time to absorb
            }
        }
        return _undo.Do(_song, "Change duration", () =>
        {
            foreach (var voice in beat.Voices) voice.Duration.CopyFrom(newDuration);
            if (fillRests != null)
            {
                int at = beatPos + 1;
                foreach (var d in fillRests)
                {
                    var rest = CreateBeat(d);
                    rest.Measure = measure;
                    measure.Beats.Insert(at++, rest);
                }
            }
            // Apply absorbs last-to-first so the planned indices stay valid.
            for (int k = absorb.Count - 1; k >= 0; k--)
            {
                var (idx, replacement) = absorb[k];
                if (replacement == null)
                {
                    measure.Beats.RemoveAt(idx);
                }
                else
                {
                    var target = measure.Beats[idx];
                    bool first = true;
                    int at = idx + 1;
                    foreach (var d in replacement)
                    {
                        if (first)
                        {
                            foreach (var voice in target.Voices) voice.Duration.CopyFrom(d);
                            first = false;
                        }
                        else
                        {
                            var rest = CreateBeat(d);
                            rest.Measure = measure;
                            measure.Beats.Insert(at++, rest);
                        }
                    }
                }
            }
            RecomputeMeasureBeatStarts(measure);
            return true;
        });
    }

    /// <summary>
    /// Ties the note on <paramref name="stringNumber"/> to the next beat:
    /// sets <c>TiedNote</c> on the next beat's note on the same string when
    /// it has the same fret (the tie lookup
    /// walks forward through beats/measures on the same string). Searches
    /// the next beats in this measure, then the next measures.
    /// Returns false when there is no matching next note.
    /// </summary>
    public bool TieNoteToNext(int trackIndex, int measureIndex, int beatIndex, int stringNumber)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        Note? source = null;
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber) source = note;
        if (source == null) return false;

        var track = TrackAt(trackIndex)!;
        for (int m = measureIndex; m < track.Measures.Count; m++)
        {
            int startBeat = m == measureIndex ? beatIndex + 1 : 0;
            for (int b = startBeat; b < track.Measures[m].Beats.Count; b++)
            {
                foreach (var voice in track.Measures[m].Beats[b].Voices)
                    foreach (var note in voice.Notes)
                        if (note.String == stringNumber)
                            return note.Value == source.Value
                                ? _undo.Do(_song, "Tie note", () => { note.TiedNote = true; return true; })
                                : false;
                // A beat with no note on this string does not break the tie search;
                // keep looking (a rest on the string is not a tie target).
            }
        }
        return false;
    }

    /// <summary>Removes the tie flag from the note on a string at a beat.</summary>
    public bool UntieNote(int trackIndex, int measureIndex, int beatIndex, int stringNumber)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                if (note.String == stringNumber && note.TiedNote)
                    return _undo.Do(_song, "Untie note", () => { note.TiedNote = false; return true; });
        return false;
    }

    /// <summary>
    /// Sets a beat's dynamic (velocity, ppp–fff scale: 15/31/47/63/79/95/111/127).
    /// Writes the value onto the beat (<see cref="Beat.Velocity"/>) AND onto
    /// every note of the beat, so the current MIDI export (which reads
    /// <see cref="Note.Velocity"/>) already sounds it — no Midi/ change needed.
    /// </summary>
    public bool SetBeatVelocity(int trackIndex, int measureIndex, int beatIndex, int velocity)
    {
        var beat = BeatAt(trackIndex, measureIndex, beatIndex);
        if (beat == null) return false;
        velocity = Math.Clamp(velocity, Velocities.MinVelocity, Velocities.ForteFortissimo);
        return _undo.Do(_song, "Change dynamic", () =>
        {
            beat.Velocity = velocity;
            foreach (var voice in beat.Voices)
                foreach (var note in voice.Notes)
                    note.Velocity = velocity;
            return true;
        });
    }

    // --- Track editing -----------------------------------------------------------

    /// <summary>
    /// Adds a track with its own channel. <paramref name="tuning"/> is the
    /// open-string MIDI values, string 1 (highest pitch) first; null picks
    /// the standard tuning for <paramref name="stringCount"/> (4/5-string
    /// bass, 6/7-string guitar, else 6-string truncated/extended).
    /// <paramref name="program"/> is the GM program (0-based, default 25).
    /// Returns the new track's 0-based index, or -1.
    /// </summary>
    public int AddTrack(string name, int program = 25, int stringCount = 6, int[]? tuning = null, int channelId = -1, bool percussion = false)
    {
        int added = -1;
        _undo.Do(_song, percussion ? "Add drum track" : "Add track", () =>
        {
            var channel = channelId >= 0 ? _song.GetChannel(channelId) : null;
            if (channel == null)
            {
                channel = SongManager.CreateChannel(_song);
                channel.Program = (short)Math.Clamp(program, 0, 127);
                channel.Name = GmPrograms.NameFor(channel.Program);
                _song.AddChannel(channel);
            }
            if (percussion)
            {
                // A drum track's channel is the percussion channel (bank
                // 128): its notes are GM drum pitches on MIDI channel 10,
                // and it has no melodic program. The strings keep the
                // default 6-string tuning — the tuning values are
                // meaningless for percussion, but the tab needs six lines
                // for the drum map's string range (1-6).
                channel.Bank = Channel.DefaultPercussionBank;
                channel.Program = 0;
                channel.Name = SongManager.CreateChannelNameFromProgram(channel);
            }
            var track = new Track
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Track " + (_song.Tracks.Count + 1) : name,
                ChannelId = channel.ChannelId,
                Color = RgbColor.Red.Clone(),
            };
            int[] values = tuning ?? DefaultTuning(stringCount);
            for (int i = 0; i < values.Length; i++)
                track.Strings.Add(new TrackString { Number = i + 1, Value = values[i] });
            foreach (var h in _song.MeasureHeaders) track.AddMeasure(new Measure(h));
            if (!percussion && IsBassProgram(channel.Program)) DefaultBassClef(track);
            _song.AddTrack(track);
            // A new track's measures start empty; fill them with eighth-note
            // rests so the track is immediately clickable and typeable (the
            // same invariant as NewSong and InsertMeasureAt — a measure must
            // never be left with no beat to land on).
            foreach (var m in track.Measures)
                SongManager.FillMeasureWithRests(m);
            RenumberTracks();
            added = _song.Tracks.Count - 1;
            return true;
        });
        return added;
    }

    private static int[] DefaultTuning(int stringCount)
    {
        if (stringCount == 4) return (int[])SongManager.DefaultTuningValues[0].Clone();
        if (stringCount == 5) return (int[])SongManager.DefaultTuningValues[1].Clone();
        if (stringCount == 7) return (int[])SongManager.DefaultTuningValues[3].Clone();
        var six = SongManager.DefaultTuningValues[2];
        if (stringCount <= 6)
        {
            var result = new int[stringCount];
            Array.Copy(six, result, stringCount);
            return result;
        }
        var extended = new int[stringCount];
        Array.Copy(six, extended, 6);
        for (int i = 6; i < stringCount; i++) extended[i] = extended[i - 1] - 5;
        return extended;
    }

    /// <summary>Removes a track. Guard: the last track cannot be removed. Returns false when refused.</summary>
    public bool RemoveTrack(int trackIndex)
    {
        if (_song.Tracks.Count <= 1) return false;
        if (TrackAt(trackIndex) == null) return false;
        return _undo.Do(_song, "Remove track", () =>
        {
            _song.Tracks.RemoveAt(trackIndex);
            RenumberTracks();
            return true;
        });
    }

    /// <summary>
    /// Clones a track (notes, tuning, lyrics, channel program) into a new
    /// track with its own channel. Returns the new track's 0-based index, or -1.
    /// </summary>
    public int CloneTrack(int trackIndex)
    {
        var source = TrackAt(trackIndex);
        if (source == null) return -1;
        int added = -1;
        _undo.Do(_song, "Clone track", () =>
        {
            var sourceChannel = _song.GetChannel(source.ChannelId);
            var channel = SongManager.CreateChannel(_song);
            if (sourceChannel != null)
            {
                channel.Bank = sourceChannel.Bank; // a drum track clones as a drum track
                channel.Program = sourceChannel.Program;
                channel.Name = sourceChannel.Name;
                channel.Volume = sourceChannel.Volume;
                channel.Balance = sourceChannel.Balance;
                channel.Chorus = sourceChannel.Chorus;
                channel.Reverb = sourceChannel.Reverb;
            }
            _song.AddChannel(channel);
            var copy = source.Clone(_song);
            copy.Name = source.Name + " copy";
            copy.ChannelId = channel.ChannelId;
            copy.Number = _song.Tracks.Count + 1;
            _song.AddTrack(copy);
            RenumberTracks();
            added = _song.Tracks.Count - 1;
            return true;
        });
        return added;
    }

    /// <summary>
    /// Imports every track of <paramref name="imported"/> into this song
 /// (File > Import: the imported file's tracks are
    /// appended, the current song is kept). Each imported track gets a
    /// fresh channel copied from its own, so mixer settings survive.
    /// Measure counts are reconciled first: this song is grown to the
    /// imported song's measure count (appended empty measures), and
    /// shorter imported tracks are padded with empty measures, so every
    /// track ends up with one measure per header. One undo step.
    /// Returns the number of tracks added (0 when there is nothing to import).
    /// </summary>
    public int ImportTracks(Song imported)
    {
        if (imported == null || imported.Tracks.Count == 0 || imported.MeasureHeaders.Count == 0)
            return 0;
        int added = 0;
        _undo.Do(_song, "Import tracks", () =>
        {
            while (_song.MeasureHeaders.Count < imported.MeasureHeaders.Count)
                SongManager.AddNewMeasure(_song, _song.MeasureHeaders.Count + 1);
            foreach (var sourceTrack in imported.Tracks)
            {
                var sourceChannel = imported.GetChannel(sourceTrack.ChannelId);
                var channel = SongManager.CreateChannel(_song);
                if (sourceChannel != null) channel.CopyFrom(sourceChannel);
                _song.AddChannel(channel);
                var copy = sourceTrack.Clone(_song);
                copy.ChannelId = channel.ChannelId;
                while (copy.Measures.Count < _song.MeasureHeaders.Count)
                    copy.AddMeasure(new Measure(_song.MeasureHeaders[copy.Measures.Count]));
                _song.AddTrack(copy);
                added++;
            }
            // The measures appended above (to grow the song, and to pad
            // shorter imported tracks) start empty; fill them with rests
            // so no track is left with a measure that has no beat to
            // click on.
            SongManager.AutoCompleteEmptyMeasures(_song);
            RenumberTracks();
            return true;
        });
        return added;
    }

    public bool MoveTrack(int fromIndex, int toIndex)
    {
        if (TrackAt(fromIndex) == null || toIndex < 0 || toIndex >= _song.Tracks.Count) return false;
        if (fromIndex == toIndex) return true;
        return _undo.Do(_song, "Move track", () =>
        {
            var track = _song.Tracks[fromIndex];
            _song.Tracks.RemoveAt(fromIndex);
            _song.Tracks.Insert(toIndex, track);
            RenumberTracks();
            return true;
        });
    }

    public bool MoveTrackUp(int trackIndex) => MoveTrack(trackIndex, trackIndex - 1);
    public bool MoveTrackDown(int trackIndex) => MoveTrack(trackIndex, trackIndex + 1);

    /// <summary>
    /// Track properties. Only the non-null arguments change. <paramref name="program"/>
    /// writes the track's channel program (creating a channel when the track
    /// has none); <paramref name="tuning"/> replaces the string list
    /// (string 1 first). <paramref name="channelId"/> re-points the track
    /// at an existing channel.
    /// </summary>
    public bool SetTrackProperties(int trackIndex, string? name = null, int? program = null,
        int[]? tuning = null, int? channelId = null, int? offset = null,
        bool? mute = null, bool? solo = null, int? maxFret = null, bool? percussion = null,
        int? clef = null)
    {
        var track = TrackAt(trackIndex);
        if (track == null) return false;
        if (program is < 0 or > 127) return false;
        if (clef is < Measure.ClefTreble or > Measure.ClefAlto) return false;
        if (offset is < Track.MinOffset or > Track.MaxOffset) return false;
        if (tuning != null && (tuning.Length < Track.MinStrings || tuning.Length > Track.MaxStrings)) return false;
        if (channelId != null && _song.GetChannel(channelId.Value) == null) return false;
        return _undo.Do(_song, "Track properties", () =>
        {
            if (name != null) track.Name = name;
            if (offset != null) track.Offset = offset.Value;
            if (mute != null) track.Mute = mute.Value;
            if (solo != null) track.Solo = solo.Value;
            if (maxFret != null) track.MaxFret = Math.Max(1, maxFret.Value);
            if (percussion != null)
            {
                // Percussion is a property of the channel (bank 128,
 // the channel item "percussion" checkbox). If this
                // track shares its channel with another track, give it a
                // channel of its own first, so flipping one track does not
                // flip the other.
                var channel = _song.GetChannel(track.ChannelId);
                if (channel == null)
                {
                    channel = SongManager.CreateChannel(_song);
                    _song.AddChannel(channel);
                    track.ChannelId = channel.ChannelId;
                }
                else if (_song.Tracks.Any(t => t != track && t.ChannelId == channel.ChannelId))
                {
                    var own = channel.Clone();
                    own.ChannelId = SongManager.GetNextChannelId(_song);
                    _song.AddChannel(own);
                    track.ChannelId = own.ChannelId;
                    channel = own;
                }
                channel.Bank = percussion.Value ? Channel.DefaultPercussionBank : Channel.DefaultBank;
                channel.Name = SongManager.CreateChannelNameFromProgram(channel);
            }
            if (tuning != null)
            {
                // Shrinking the string count (the Track Properties Strings
                // selector): notes on the removed strings are deleted in
                // this same undo step, so one Ctrl+Z restores the strings
                // and the notes together.
                if (tuning.Length < track.Strings.Count)
                    RemoveNotesBeyondStringCount(track, tuning.Length);
                track.Strings.Clear();
                for (int i = 0; i < tuning.Length; i++)
                    track.Strings.Add(new TrackString { Number = i + 1, Value = tuning[i] });
            }
            if (channelId != null)
            {
                track.ChannelId = channelId.Value;
            }
            if (program != null)
            {
                var channel = _song.GetChannel(track.ChannelId);
                if (channel == null)
                {
                    channel = SongManager.CreateChannel(_song);
                    _song.AddChannel(channel);
                    track.ChannelId = channel.ChannelId;
                }
                int oldProgram = channel.Program;
                channel.Program = (short)program.Value;
                channel.Name = GmPrograms.NameFor(program.Value);
                // An explicit clef in the same call wins over the bass
                // default (the dialog passes one only when the user
                // changed the clef selector).
                if (clef == null && IsBassProgram(program.Value) && !IsBassProgram(oldProgram))
                    DefaultBassClef(track);
            }
            // Manual per-track clef: the Track
            // Properties clef selector assigns one clef to the whole
            // track — every measure — overriding the automatic
            // instrument-based default. Per-measure changes afterwards
            // (Measure > Clef) still win for their measure.
            if (clef != null)
                foreach (var measure in track.Measures) measure.Clef = clef.Value;
            return true;
        });
    }

    /// <summary>Deletes every note on a string above
    /// <paramref name="maxString"/> (all measures, both voices) and repairs
    /// tie flags. The tie flag lives on the target note
    /// (<see cref="Note.TiedNote"/> = "tied from the previous note on the
    /// same string"), so a surviving note whose tie source was deleted
    /// would dangle; the repair pass walks the track in written order and
    /// clears any TiedNote with no earlier note on its string. Editor-made
    /// ties never cross strings, so for well-formed songs the pass only
    /// ever fires on malformed imports. Runs inside the caller's undo
    /// step. Chord diagrams are deliberately left alone: the renderer
    /// draws them with the track's current string count and ignores
    /// stored fingering entries beyond it.</summary>
    private static void RemoveNotesBeyondStringCount(Track track, int maxString)
    {
        foreach (var measure in track.Measures)
            foreach (var beat in measure.Beats)
                foreach (var voice in beat.Voices)
                {
                    int removed = voice.Notes.RemoveAll(n => n.String > maxString);
                    if (removed > 0 && voice.Notes.Count == 0) voice.Empty = true;
                }
        var seenStrings = new HashSet<int>();
        foreach (var measure in track.Measures)
            foreach (var beat in measure.Beats)
            {
                foreach (var voice in beat.Voices)
                    foreach (var note in voice.Notes)
                        if (note.TiedNote && !seenStrings.Contains(note.String))
                            note.TiedNote = false;
                foreach (var voice in beat.Voices)
                    foreach (var note in voice.Notes)
                        seenStrings.Add(note.String);
            }
    }

    // --- Measure properties ---------------------------------------------------------

    /// <summary>Which measure headers a tempo change applies to.</summary>
    public enum TempoScope { ThisMeasureOnly, FromThisMeasureOnward, AllMeasures }

 /// <summary>Tempo of a measure header, in quarter-note BPM (Tempo.SetQuarterValue).</summary>
    public bool SetMeasureTempo(int measureIndex, int quarterBpm)
        => SetMeasureTempo(measureIndex, quarterBpm, TempoScope.ThisMeasureOnly);

    /// <summary>
    /// Tempo of a measure header, in quarter-note BPM
    /// (Tempo.SetQuarterValue), applied to just that header, to that
    /// header and every one after it, or to every header, per
    /// <paramref name="scope"/> — one undo step in all cases.
    /// </summary>
    public bool SetMeasureTempo(int measureIndex, int quarterBpm, TempoScope scope)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || quarterBpm <= 0 || quarterBpm > 1000) return false;
        int first = scope == TempoScope.AllMeasures ? 0 : measureIndex;
        int last = scope == TempoScope.ThisMeasureOnly ? measureIndex : _song.MeasureHeaders.Count - 1;
        return _undo.Do(_song, "Change tempo", () =>
        {
            for (int i = first; i <= last; i++)
                _song.MeasureHeaders[i].Tempo.SetQuarterValue(quarterBpm);
            return true;
        });
    }

    /// <summary>
    /// Time signature of a measure header. Rejected (false) when the new
    /// length would leave any track's measure overfull; all later header
    /// starts are recomputed.
    /// </summary>
    /// <summary>Changes the time signature of a measure (and its header).
    /// The measure auto-adjusts to the new length: when the new length is
    /// longer, the extra time is filled with eighth-note rests; when it is
    /// shorter, trailing rest beats are trimmed first, and the change is
    /// refused (false, no mutation) only when the measure contains notes
    /// that would not fit in the new length. After the change the measure
    /// is exactly full for the new signature.</summary>
    public bool SetMeasureTimeSignature(int measureIndex, int numerator, int denominatorValue)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || numerator < 1 || numerator > 32) return false;
        if (denominatorValue is not (1 or 2 or 4 or 8 or 16 or 32 or 64)) return false;
        long newPreciseLength = numerator * Duration.WholePreciseDuration / denominatorValue;
        // Plan every track before mutating, so a refusal leaves the song
        // untouched. Trims remove trailing rest beats (last first); fills
        // are the eighth-note rests that top the measure back up to full.
        var trims = new List<(Measure Measure, int RemoveCount)>();
        var fills = new List<(Measure Measure, List<Duration> Rests)>();
        foreach (var track in _song.Tracks)
        {
            var measure = track.Measures[measureIndex];
            long used = 0;
            foreach (var b in measure.Beats) used += BeatTimePrecise(b);
            if (used <= newPreciseLength)
            {
                // Longer (or the same): fill the extra time with rests.
                long gap = newPreciseLength - used;
                if (gap > 0)
                {
                    var rests = SongManager.SplitIntoEighthRests(gap);
                    if (rests == null) return false;
                    fills.Add((measure, rests));
                }
            }
            else
            {
                // Shorter: trim trailing rest beats until the content fits.
                // A note stops the trim — notes are never deleted to make
                // room, so the change is refused when they would not fit.
                long over = used - newPreciseLength;
                long removedTime = 0;
                int remove = 0;
                for (int i = measure.Beats.Count - 1; i >= 0 && over > 0; i--)
                {
                    var b = measure.Beats[i];
                    if (!b.IsRestBeat) break;
                    removedTime += BeatTimePrecise(b);
                    over -= BeatTimePrecise(b);
                    remove++;
                }
                if (over > 0) return false;
                if (remove > 0) trims.Add((measure, remove));
                // Trimming a rest longer than the overhang leaves a gap;
                // fill it back up so the measure is exactly full.
                long gap = newPreciseLength - (used - removedTime);
                if (gap > 0)
                {
                    var rests = SongManager.SplitIntoEighthRests(gap);
                    if (rests == null) return false;
                    fills.Add((measure, rests));
                }
            }
        }
        return _undo.Do(_song, "Change time signature", () =>
        {
            header.TimeSignature.Numerator = numerator;
            header.TimeSignature.Denominator.Value = denominatorValue;
            foreach (var (measure, remove) in trims)
                for (int i = 0; i < remove; i++)
                    measure.Beats.RemoveAt(measure.Beats.Count - 1);
            foreach (var (measure, rests) in fills)
                foreach (var d in rests)
                {
                    var rest = CreateBeat(d);
                    rest.Measure = measure;
                    measure.Beats.Add(rest);
                }
            RecomputeHeaderStarts();
            RecomputeAllBeatStarts();
            return true;
        });
    }

    /// <summary>Key signature of one track's measure (0 = C major, 1–7 sharps, 8–14 = 1–7 flats).</summary>
    public bool SetMeasureKeySignature(int trackIndex, int measureIndex, int keySignature)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null || keySignature is < 0 or > 14) return false;
        return _undo.Do(_song, "Change key signature", () => { measure.KeySignature = keySignature; return true; });
    }

    public bool SetMeasureRepeatOpen(int measureIndex, bool open)
    {
        var header = HeaderAt(measureIndex);
        if (header == null) return false;
        return _undo.Do(_song, "Repeat open", () => { header.RepeatOpen = open; return true; });
    }

    /// <summary>Repeat close count (0 = no close, else how many times the section repeats).</summary>
    public bool SetMeasureRepeatClose(int measureIndex, int repeatCount)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || repeatCount < 0 || repeatCount > 64) return false;
        return _undo.Do(_song, "Repeat close", () => { header.RepeatClose = repeatCount; return true; });
    }

 /// <summary>Alternate endings as a bitmask (bit n = ending n+1), as stored in MeasureHeader.RepeatAlternative.</summary>
    public bool SetMeasureAlternateEndingsMask(int measureIndex, int mask)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || mask < 0 || mask > 0xFF) return false;
        return _undo.Do(_song, "Alternate endings", () => { header.RepeatAlternative = mask; return true; });
    }

    /// <summary>Alternate endings from ending numbers (1–8): e.g. {1, 2} = first and second endings.</summary>
    public bool SetMeasureAlternateEndings(int measureIndex, IEnumerable<int> endings)
    {
        int mask = 0;
        foreach (var e in endings)
        {
            if (e < 1 || e > 8) return false;
            mask |= 1 << (e - 1);
        }
        return SetMeasureAlternateEndingsMask(measureIndex, mask);
    }

    /// <summary>Triplet feel: 1 = none, 2 = eighth, 3 = sixteenth (MeasureHeader constants).</summary>
    public bool SetMeasureTripletFeel(int measureIndex, int tripletFeel)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || tripletFeel is < 1 or > 3) return false;
        return _undo.Do(_song, "Triplet feel", () => { header.TripletFeel = tripletFeel; return true; });
    }

    public bool SetMeasureClef(int trackIndex, int measureIndex, int clef)
    {
        var measure = MeasureAt(trackIndex, measureIndex);
        if (measure == null || clef is < 1 or > 4) return false;
        return _undo.Do(_song, "Change clef", () => { measure.Clef = clef; return true; });
    }

    // --- Markers ----------------------------------------------------------------------

 /// <summary>Adds (or replaces) a marker at a measure. Colour defaults to red (Marker default).</summary>
    public bool AddMarker(int measureIndex, string title, RgbColor? color = null)
    {
        var header = HeaderAt(measureIndex);
        if (header == null || string.IsNullOrWhiteSpace(title)) return false;
        return _undo.Do(_song, "Add marker", () =>
        {
            header.Marker = new Marker
            {
                Measure = measureIndex + 1,
                Title = title,
                Color = (color ?? RgbColor.Red).Clone(),
            };
            return true;
        });
    }

    public bool RenameMarker(int measureIndex, string title)
    {
        var header = HeaderAt(measureIndex);
        if (header?.Marker == null || string.IsNullOrWhiteSpace(title)) return false;
        return _undo.Do(_song, "Rename marker", () => { header.Marker!.Title = title; return true; });
    }

    public bool DeleteMarker(int measureIndex)
    {
        var header = HeaderAt(measureIndex);
        if (header?.Marker == null) return false;
        return _undo.Do(_song, "Delete marker", () => { header.Marker = null; return true; });
    }

    public Marker? GetMarker(int measureIndex) => HeaderAt(measureIndex)?.Marker;
}
