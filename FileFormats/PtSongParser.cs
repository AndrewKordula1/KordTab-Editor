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

// KordTab Editor — PowerTab song parser, phase 2 of the two-phase import.
// Converts the synchronized Pt* intermediate model into a
// Song, following the same mapping approach as GuitarProFormat: tracks
// (guitar + bass, 2 max from the file, plus one Song track per staff),
// measures/beats/notes, tempo from TempoMarker, time signature from
// barlines.
//
// Mapping decisions / known gaps (also in README):
// - Repeats: PtSongSynchronizer unfolds repeats, alternative endings and
// D.C./D.S. directions into a linear section sequence (the reference
//   behaviour), so the repeated music is present as extra measures and
//   the headers do NOT carry RepeatOpen/RepeatClose — setting them as
//   well would repeat the music twice on playback.
// - Time signature: a barline's numerator/denominator is applied to any
//   measure header created at or after that bar. (The Java parser only
//   records the bar length in its start helper and leaves every header
//   at the previous time signature; KordTab applies the barline's
//   signature so a 3/4 section does not produce 4/4 headers.)
// - Tempo: a TempoMarker sets the quarter value (and triplet feel) on the
//   shared header at the marker's position, so it applies to all tracks.
// - Chord diagrams, floating text, dynamics, rhythm slashes, chord text
//   and rehearsal signs are discarded by the raw reader (same as Java).
// - Lyrics (PTSongInfo.Lyrics) are read but not imported (same as Java);
//   the song's Interpret field is likewise read but not mapped.
// - Grace-note beats are skipped (as in the Java parser).
// - A note's bend code (1-8) maps to the bend shapes in MakeBend.
// - TrackInfo reverb/chorus/tremolo/phaser are not mapped to the channel
//   (the Java parser only copies program, volume and balance).

using System;
using System.Collections.Generic;
using System.Linq;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>PowerTab import (phase 2): synchronized PtSong -> Song.</summary>
public static class PtSongParser
{
    /// <summary>The drop report of the most recent parse (see
    /// <see cref="ImportDropReport"/>): grace beats, unplaceable beats
    /// and out-of-range notes are counted, never silently skipped.
    /// </summary>
    public static ImportDropReport? LastReport { get; private set; }

    public static Song Parse(PtSong src)
    {
        var synced = new PtSong();
        PtSongSynchronizer.SynchronizeTracks(src, synced);

        var song = new Song();
        var parser = new Impl(song);
        parser.ParseTrack(synced.Track1);
        parser.ParseTrack(synced.Track2);
        parser.ParseProperties(synced.Info);
        SongManager.OrderBeats(song);
        parser.Report.Complete(song.Tracks.Select(t => t.Name));
        LastReport = parser.Report;
        return song;
    }

    private sealed class Impl
    {
        private readonly Song _song;
        private readonly PtTrackHelper _helper = new();

        /// <summary>Dropped notes/beats for this parse, attributed to
        /// the source track being parsed (see _trackLabel).</summary>
        public ImportDropReport Report { get; } = new();
        private string _trackLabel = "Track";
        // Time signature of the most recent barline with one (0 = none seen
        // yet); applied to headers created from here on.
        private int _currentNumerator;
        private int _currentDenominator;

        public Impl(Song song) { _song = song; }

        public void ParseProperties(PtSongInfo info)
        {
            if (!string.IsNullOrEmpty(info.Name)) _song.Name = info.Name;
            if (!string.IsNullOrEmpty(info.Album)) _song.Album = info.Album;
            if (!string.IsNullOrEmpty(info.Author)) _song.Author = info.Author;
            if (!string.IsNullOrEmpty(info.Copyright)) _song.Copyright = info.Copyright;
            if (!string.IsNullOrEmpty(info.Arrenger)) _song.Writer = info.Arrenger;
            if (!string.IsNullOrEmpty(info.GuitarTranscriber) || !string.IsNullOrEmpty(info.BassTranscriber))
            {
                string transcriber = info.GuitarTranscriber ?? "";
                if (!string.IsNullOrEmpty(info.BassTranscriber))
                {
                    if (transcriber.Length > 0) transcriber += " - ";
                    transcriber += info.BassTranscriber;
                }
                _song.Transcriber = transcriber;
            }
            if (!string.IsNullOrEmpty(info.GuitarInstructions) || !string.IsNullOrEmpty(info.BassInstructions))
                _song.Comments = (info.GuitarInstructions ?? "") + (info.BassInstructions ?? "");
        }

        public void ParseTrack(PtTrack track)
        {
            _trackLabel = (track.GetDefaultInfo() ?? FallbackInfo()).Name ?? "Track";
            _helper.Reset(track.GetDefaultInfo() ?? FallbackInfo());

            long start = Duration.QuarterTime;
            foreach (var section in track.Sections)
            {
                section.Sort();

                _helper.StartHelper.Init(section.Staffs);
                _helper.StartHelper.InitVoices(start);

                foreach (var position in section.Positions)
                    ParsePosition(track, position);

                start = _helper.StartHelper.MaxStart;
            }
        }

        /// <summary>Fallback tuning used when a track has no TrackInfo at
        /// all (the Java reader would throw here); standard 6-string guitar.</summary>
        private static PtTrackInfo FallbackInfo() => new()
        {
            Number = 0, Name = "Track 1", Instrument = 25, Volume = 127, Balance = 64,
            Strings = new[] { 64, 59, 55, 50, 45, 40 },
        };

        private void ParsePosition(PtTrack track, PtPosition position)
        {
            // Bars first: a barline at this position sets the bar start and
            // the current time signature, which the tempo marker and the
            // beats at the same position depend on. (The Java reader
            // processes components in file order, so a tempo marker filed
            // before its section's opening barline can create the first
            // header with the default 4/4; applying the bar first avoids
            // that.) All other components keep their original order, via a
            // stable two-pass partition (List.Sort is unstable).
            var ordered = new List<IPtComponent>();
            foreach (var c in position.Components)
                if (c is PtBar) ordered.Add(c);
            foreach (var c in position.Components)
                if (c is not PtBar) ordered.Add(c);

            foreach (var component in ordered)
            {
                switch (component)
                {
                    case PtBar bar: ParseBar(bar); break;
                    case PtGuitarIn guitarIn: ParseGuitarIn(track, guitarIn); break;
                    case PtTempo tempo: ParseTempo(tempo); break;
                    case PtBeat beat: ParseBeat(beat); break;
                    // PtDirection / PtSymbol: consumed by the synchronizer.
                }
            }
        }

        private void ParseBar(PtBar bar)
        {
            _helper.StartHelper.InitVoices(_helper.StartHelper.MaxStart);

            if (bar.Numerator > 0 && bar.Denominator > 0)
            {
                _helper.StartHelper.BarStart = _helper.StartHelper.MaxStart;
                _helper.StartHelper.BarLength =
                    (long)(bar.Numerator * (Duration.QuarterTime * (4.0 / bar.Denominator)));
                _currentNumerator = bar.Numerator;
                _currentDenominator = bar.Denominator;
            }
        }

        private void ParseGuitarIn(PtTrack track, PtGuitarIn guitarIn)
        {
            var info = track.GetInfo(guitarIn.TrackInfo);
            if (info == null) return;

            // Remove staff tracks after this guitar-in's staff.
            while (_helper.InfoHelper.CountStaffTracks() > guitarIn.Staff)
                _helper.InfoHelper.RemoveStaffTrack(_helper.InfoHelper.CountStaffTracks() - 1);

            // If a track with the same info already exists but is not in use,
            // reuse it instead of creating a duplicate.
            foreach (var tgTrack in _song.Tracks)
            {
                if (HasSameInfo(tgTrack, info))
                {
                    bool exists = false;
                    for (int i = 0; i < _helper.InfoHelper.CountStaffTracks(); i++)
                    {
                        var existent = _helper.InfoHelper.GetStaffTrack(i);
                        if (existent != null && existent.Number == tgTrack.Number) exists = true;
                    }
                    if (!exists)
                    {
                        _helper.InfoHelper.AddStaffTrack(tgTrack);
                        return;
                    }
                }
            }

            CreateTrack(info);
        }

        private void ParseTempo(PtTempo tempo)
        {
            var measure = GetMeasure(GetTrack(1), _helper.StartHelper.MaxStart);
            if (measure.Header == null) return;
            measure.Header.Tempo.SetQuarterValue(tempo.Tempo);
            measure.Header.TripletFeel = tempo.TripletFeel;
        }

        private void ParseBeat(PtBeat beat)
        {
            if (beat.Grace)
            {
                // Grace notes are not attached to the following beat
                // (as in the Java parser); the grace beat itself is
                // skipped — and counted in the import report.
                Report.BeatDropped(_trackLabel);
                Report.NotesDropped(_trackLabel, beat.Notes.Count);
                return;
            }

            if (beat.MultiBarRest > 1)
            {
                // Multi-bar rests always span whole measures.
                long start = _helper.StartHelper.BarStart;
                long restDuration = beat.MultiBarRest * _helper.StartHelper.BarLength;
                _helper.StartHelper.SetVoiceStart(beat.Staff, beat.Voice, start + restDuration);
                return;
            }

            if (beat.Staff < 0 || beat.Staff >= _helper.StartHelper.StaffCount)
            {
                // No such staff in this section; cannot place the
                // beat — counted in the import report.
                Report.BeatDropped(_trackLabel);
                Report.NotesDropped(_trackLabel, beat.Notes.Count);
                return;
            }
            long beatStart = _helper.StartHelper.GetVoiceStart(beat.Staff, beat.Voice);

            var measure = GetMeasure(GetStaffTrack(beat.Staff), beatStart);
            var tgBeat = GetBeat(measure, beatStart);
            var tgVoice = tgBeat.Voices[beat.Voice];
            tgVoice.Empty = false;
            tgVoice.Duration.Value = ToDurationValue(beat.Duration);
            tgVoice.Duration.Dotted = beat.Dotted;
            tgVoice.Duration.DoubleDotted = beat.DoubleDotted;
            tgVoice.Duration.Division.Times = beat.Times;
            tgVoice.Duration.Division.Enters = beat.Enters;

            foreach (var ptNote in beat.Notes)
            {
                if (ptNote.String < 1 || ptNote.String > measure.Track!.StringCount || ptNote.Value < 0)
                {
                    Report.NoteDropped(_trackLabel);
                    continue;
                }
                var note = new Note
                {
                    String = ptNote.String,
                    Value = ptNote.Value,
                    TiedNote = ptNote.Tied,
                };
                note.Effect.Vibrato = beat.Vibrato;
                note.Effect.DeadNote = ptNote.Dead;
                note.Effect.Hammer = ptNote.Hammer;
                note.Effect.Slide = ptNote.Slide;
                note.Effect.Bend = MakeBend(ptNote.Bend);
                tgVoice.AddNote(note);
            }

            if (beat.ArpeggioUp)
            {
                tgBeat.Stroke.Direction = Stroke.Down;
                tgBeat.Stroke.Value = Duration.Sixteenth;
            }
            else if (beat.ArpeggioDown)
            {
                tgBeat.Stroke.Direction = Stroke.Up;
                tgBeat.Stroke.Value = Duration.Sixteenth;
            }

            _helper.StartHelper.CheckBeat(tgVoice.IsRestVoice);

            // A rest beat at the start of a measure must not run past it.
            long duration = tgVoice.Duration.GetTime();
            if (tgVoice.IsRestVoice && tgBeat.EffectiveStart == _helper.StartHelper.BarStart
                && duration > _helper.StartHelper.BarLength)
                duration = _helper.StartHelper.BarLength;
            _helper.StartHelper.SetVoiceStart(beat.Staff, beat.Voice, tgBeat.EffectiveStart + duration);
        }

        /// <summary>PowerTab duration bytes are Duration values (1 whole, 2
        /// half, 4 quarter, 8, 16, 32, 64); anything else falls back to a
        /// quarter note rather than producing a nonsense length.</summary>
        private static int ToDurationValue(int value) => value switch
        {
            Duration.Whole or Duration.Half or Duration.Quarter or Duration.Eighth
                or Duration.Sixteenth or Duration.ThirtySecond or Duration.SixtyFourth => value,
            _ => Duration.Quarter,
        };

        /// <summary>Bend-shape codes 1-8 (PTSongParser.makeBend). Values are
        /// in quarter-tones: EffectBend.SemitoneLength (1) * 4 = one semitone
        /// up to 8 = two semitones. Returns null for code 0 / out of range.</summary>
        private static EffectBend? MakeBend(int value)
        {
            if (value < 1 || value > 8) return null;
            var bend = new EffectBend();
            switch (value)
            {
                case 1:
                    bend.AddPoint(0, 0);
                    bend.AddPoint(6, 4);
                    bend.AddPoint(12, 4);
                    break;
                case 2:
                    bend.AddPoint(0, 0);
                    bend.AddPoint(3, 4);
                    bend.AddPoint(6, 4);
                    bend.AddPoint(9, 0);
                    bend.AddPoint(12, 0);
                    break;
                case 3:
                    bend.AddPoint(0, 0);
                    bend.AddPoint(6, 4);
                    bend.AddPoint(12, 4);
                    break;
                case 4:
                    bend.AddPoint(0, 4);
                    bend.AddPoint(12, 4);
                    break;
                case 5:
                    bend.AddPoint(0, 4);
                    bend.AddPoint(4, 4);
                    bend.AddPoint(8, 0);
                    bend.AddPoint(12, 0);
                    break;
                case 6:
                    bend.AddPoint(0, 8);
                    bend.AddPoint(12, 8);
                    break;
                case 7:
                case 8:
                    bend.AddPoint(0, 4);
                    bend.AddPoint(4, 4);
                    bend.AddPoint(8, 0);
                    bend.AddPoint(12, 0);
                    break;
            }
            return bend;
        }

        // --- Measure / track lookup and creation ---

        private Measure GetMeasure(Track track, long start)
        {
            Measure? measure;
            while ((measure = GetMeasureAt(track, start)) == null)
                AppendMeasure();
            return measure;
        }

        private static Measure? GetMeasureAt(Track track, long start)
        {
            foreach (var measure in track.Measures)
            {
                long measureStart = measure.Start;
                long measureLength = measure.GetLength();
                if (start >= measureStart && start < measureStart + measureLength)
                    return measure;
            }
            return null;
        }

        /// <summary>Appends a header at the end of the song (mirrors
 /// SongManager.addNewMeasureBeforeEnd: number/start follow the
        /// last header, tempo and triplet feel are copied from it) and a
        /// measure for it on every track. The time signature comes from
        /// the most recent barline when one has been seen, else from the
        /// last header (4/4 for the first header).</summary>
        private void AppendMeasure()
        {
            var header = new MeasureHeader();
            if (_song.MeasureHeaders.Count == 0)
            {
                header.Number = 1;
                header.SetStart(Duration.QuarterTime);
                if (_currentNumerator > 0 && _currentDenominator > 0)
                {
                    header.TimeSignature.Numerator = _currentNumerator;
                    header.TimeSignature.Denominator.Value = _currentDenominator;
                }
            }
            else
            {
                var last = _song.MeasureHeaders[^1];
                header.Number = last.Number + 1;
                header.SetStart(last.Start + last.GetLength());
                header.Tempo.CopyFrom(last.Tempo);
                header.TripletFeel = last.TripletFeel;
                if (_currentNumerator > 0 && _currentDenominator > 0)
                {
                    header.TimeSignature.Numerator = _currentNumerator;
                    header.TimeSignature.Denominator.Value = _currentDenominator;
                }
                else
                {
                    header.TimeSignature.CopyFrom(last.TimeSignature);
                }
            }
            _song.AddMeasureHeader(header);
            foreach (var track in _song.Tracks)
            {
                var measure = new Measure(header);
                measure.Clef = track.Measures.Count > 0
                    ? track.Measures[^1].Clef
                    : GetClef(track);
                track.AddMeasure(measure);
            }
        }

        /// <summary>Treble unless the lowest string is at/below MIDI 34
        /// (same rule as the Guitar Pro importer).</summary>
        private static int GetClef(Track track)
        {
            if (!track.IsPercussion())
                foreach (var s in track.Strings)
                    if (s.Value <= 34) return Measure.ClefBass;
            return Measure.ClefTreble;
        }

        private Track GetTrack(int number)
        {
            Track? track;
            while ((track = _song.GetTrack(number)) == null)
                CreateTrack(_helper.InfoHelper.DefaultInfo ?? FallbackInfo());
            return track;
        }

        private Track GetStaffTrack(int staff)
        {
            var track = _helper.InfoHelper.GetStaffTrack(staff);
            return track ?? CreateTrack(_helper.InfoHelper.DefaultInfo ?? FallbackInfo());
        }

        private Track CreateTrack(PtTrackInfo info)
        {
            var track = new Track();
            _helper.InfoHelper.AddStaffTrack(track);
            SetTrackInfo(track, info);
            // One measure per existing header, so the track lines up with
            // the tracks already created.
            foreach (var header in _song.MeasureHeaders)
            {
                var measure = new Measure(header) { Clef = GetClef(track) };
                track.AddMeasure(measure);
            }
            _song.AddTrack(track);
            return track;
        }

        private void SetTrackInfo(Track track, PtTrackInfo info)
        {
            var channel = SongManager.CreateChannel(_song);
            channel.Program = (short)info.Instrument;
            channel.Volume = (short)info.Volume;
            channel.Balance = (short)info.Balance;
            channel.Name = SongManager.CreateChannelNameFromProgram(channel);
            _song.AddChannel(channel);

            track.Name = info.Name ?? "";
            track.ChannelId = channel.ChannelId;
            track.Strings.Clear();
            for (int i = 0; i < info.Strings.Length; i++)
                track.Strings.Add(new TrackString { Number = i + 1, Value = info.Strings[i] });
        }

        private bool HasSameInfo(Track track, PtTrackInfo info)
        {
            var channel = _song.GetChannel(track.ChannelId);
            if (channel == null) return false;
            if (info.Name != track.Name) return false;
            if (info.Instrument != channel.Program) return false;
            if (info.Volume != channel.Volume) return false;
            if (info.Balance != channel.Balance) return false;
            if (info.Strings.Length != track.StringCount) return false;
            for (int i = 0; i < info.Strings.Length; i++)
                if (info.Strings[i] != track.GetString(i + 1)!.Value) return false;
            return true;
        }

        private static Beat GetBeat(Measure measure, long start)
        {
            foreach (var beat in measure.Beats)
                if (beat.EffectiveStart == start) return beat;
            var created = new Beat();
            created.SetStart(start);
            measure.AddBeat(created);
            return created;
        }
    }

    // --- Start / staff-track helpers ---

    private sealed class PtTrackHelper
    {
        public PtTrackInfoHelper InfoHelper { get; } = new();
        public PtTrackStartHelper StartHelper { get; } = new();

        public void Reset(PtTrackInfo? defaultInfo) => InfoHelper.Reset(defaultInfo);
    }

    private sealed class PtTrackInfoHelper
    {
        private readonly List<Track> _staffTracks = new();
        public PtTrackInfo? DefaultInfo { get; private set; }

        public void Reset(PtTrackInfo? defaultInfo)
        {
            DefaultInfo = defaultInfo;
            _staffTracks.Clear();
        }

        public Track? GetStaffTrack(int staff)
            => staff >= 0 && staff < _staffTracks.Count ? _staffTracks[staff] : null;

        public int CountStaffTracks() => _staffTracks.Count;
        public void AddStaffTrack(Track track) => _staffTracks.Add(track);
        public void RemoveStaffTrack(int staff) => _staffTracks.RemoveAt(staff);
    }

    private sealed class PtTrackStartHelper
    {
        private long[][] _voices = System.Array.Empty<long[]>();
        private bool _measureEmpty = true;
        private bool _measureRest;

        public long BarStart { get; set; }
        public long BarLength { get; set; }

        public int StaffCount => _voices.Length;

        public void Init(int staffs)
        {
            _voices = new long[staffs][];
            for (int i = 0; i < staffs; i++) _voices[i] = new long[2];
            _measureEmpty = true;
            _measureRest = false;
            BarStart = 0;
            BarLength = 0;
        }

        public void InitVoices(long start)
        {
            for (int i = 0; i < _voices.Length; i++)
                for (int j = 0; j < _voices[i].Length; j++)
                    _voices[i][j] = FixValue(start);
            _measureEmpty = true;
            _measureRest = false;
        }

        public long MaxStart
        {
            get
            {
                long result = Duration.QuarterTime;
                foreach (var staff in _voices)
                    foreach (var voice in staff)
                        result = Math.Max(result, voice);
                // A section of only rests still consumes its bar.
                if (_measureRest && _measureEmpty)
                    result = Math.Max(result, BarStart + BarLength);
                return FixValue(result);
            }
        }

        public long GetVoiceStart(int staff, int voice) => _voices[staff][voice];

        public void SetVoiceStart(int staff, int voice, long start)
        {
            if (staff < 0 || staff >= _voices.Length || voice < 0 || voice > 1) return;
            _voices[staff][voice] = FixValue(start);
        }

        public void CheckBeat(bool rest)
        {
            _measureEmpty = _measureEmpty && rest;
            _measureRest = true;
        }

        /// <summary>Rounds a start up to the next half-quarter boundary
        /// when it lands within 10 ticks of it (mirrors fixValue).</summary>
        private static long FixValue(long value)
        {
            long half = Duration.QuarterTime / 2;
            return value % half + 10 > half ? value + (half - value % half) : value;
        }
    }
}
