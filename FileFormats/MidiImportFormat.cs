// KordTab Editor — Standard MIDI File import (.mid / .midi).
//
// Adapted from the MIDI import reader in TuxGuitar:
// (c) TuxGuitar authors, GNU Lesser General Public License v2.1 (LGPL-2.1).
// C# adaptation by Andrew Kordula, 2026.
//
// Includes the song adjuster (beat joining + string
// allocation) and the string-allocation logic
// (allocateNotesToStrings / allocatePercussionNotesToStrings, with
// DrumMap's preferred strings). Allocation itself is KordTab's own:
// a maximum bipartite matching of notes to strings with a spill into
// the second voice (see AllocateNotesByMatching), not the reference's
// greedy lowest-fret pass, which silently deleted notes in dense
// chords; anything still unplaceable is counted in the import report
// (MidiImportFormat.LastReport) instead of vanishing.
//
// Differences from the reference reader (all deliberate, noted here):
//   * File parsing uses DryWetMidi (already a KordTab dependency) instead
//     of a hand-rolled MIDI file reader. DryWetMidi handles running status,
//     format 0/1 and SMPTE-vs-ticks the same way for the files KordTab
//     writes; an SMPTE time division is rejected.
//   * The reference tuning manager picks from a large priority list of tunings
//     loaded from a tunings file. KordTab tries the four tunings in
//     SongManager.DefaultTuningValues, preferring the family of the
//     track's GM program (guitar programs try the guitar tunings
//     first, bass programs the bass tunings), and otherwise uses a
//     synthetic-spacing fallback whose spacing is chosen to cover the
//     track's whole pitch range within the fret limit. A track with
//     no notes at all gets standard 6-string tuning instead of the
//     negative-valued synthetic strings.
//   * Durations use FitDuration (largest fitting duration,
//     the fromTime fallback behaviour) instead of
//     fromTime with its QUARTER_TIME=960 threshold patches; exact
//     standard durations quantize identically.
//   * Note velocities are a fixed 64 for every imported note (the reference
//     reader ignores the MIDI velocity); tempo and time signature are
//     preserved from the file.
//   * A note whose Note Off never arrives is dropped at end of track,
//     as in the reference (a note is only created when its end is known, or when a
//     later Note On forces the pending notes to be created).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KordTab.Models;
using Melanchall.DryWetMidi.Core;

namespace KordTab.FileFormats;

/// <summary>Standard MIDI File import (.mid / .midi). Write is not supported.</summary>
public sealed class MidiImportFormat : ITabFileFormat
{
    public string Name => "Standard MIDI File";
    public string[] Extensions => new[] { "mid", "midi" };
    public Song Read(Stream input) => MidiImport.Read(input);
    public void Write(Song song, Stream output)
        => throw new NotSupportedException("MIDI import is read-only; export a song to MIDI via SongToMidi instead.");

    /// <summary>The report of the most recent MIDI import (see
    /// <see cref="MidiImportReport"/>), or null when no import has run.
    /// The app reads this after opening a .mid file to surface any
    /// dropped notes, the way it reads other post-load state.</summary>
    public static MidiImportReport? LastReport { get; internal set; }
}

/// <summary>Outcome of a MIDI import: how many source notes could not
/// be represented in the tab model and were omitted, in total and per
/// track. Import never drops a note silently — anything unplaceable
/// (no free string in either voice within the fret range, or a note
/// whose Note Off never arrives) is counted here.</summary>
public sealed class MidiImportReport
{
    public int DroppedNotes { get; internal set; }
    public List<(string Track, int Dropped)> DroppedByTrack { get; } = new();
    public bool HasDrops => DroppedNotes > 0;
}

/// <summary>Entry point for MIDI import.</summary>
public static class MidiImport
{
    public static Song Read(Stream input)
    {
        // Reset first: a failed parse must never leave a previous
        // file's report behind.
        MidiImportFormat.LastReport = null;
        var reader = new MidiSongReader(input);
        var song = reader.ReadSong();
        MidiImportFormat.LastReport = reader.Report;
        return song;
    }
}

internal sealed class MidiSongReader
{
    private const int MinDurationValue = Duration.SixtyFourth;
    private const int MinJoinDurationTime = 40; // SongAdjuster.minDurationTime

    private readonly Stream _input;
    private int _resolution;
    private readonly List<Channel> _channels = new();
    private readonly List<MeasureHeader> _headers = new();
    private readonly List<Track> _tracks = new();
    private readonly List<TempNote> _tempNotes = new();
    private readonly List<TempChannel> _tempChannels = new();
    private readonly List<(long Tick, Tempo Tempo)> _tempoEvents = new();
    private readonly Dictionary<int, int> _sourceAttacks = new();

    /// <summary>Dropped-note accounting for this import, filled in at
    /// the end of <see cref="ReadSong"/>: source note-ons per track
    /// minus the attacks that survived allocation.</summary>
    public MidiImportReport Report { get; } = new();
    private readonly List<TrackTuningHelper> _tuningHelpers = new();
    private readonly GmChannelRouter _channelRouter = new();
    private string _sequenceName = "";

    public MidiSongReader(Stream input) { _input = input; }

    public Song ReadSong()
    {
        var stream = KtFileFormat.EnsureSeekable(_input);
        MidiFile file;
        try { file = MidiFile.Read(stream); }
        catch (Exception ex) { throw new FileFormatException("Could not read MIDI file: " + ex.Message, ex); }

        if (file.TimeDivision is not TicksPerQuarterNoteTimeDivision tpq)
            throw new FileFormatException("Unsupported MIDI time division (only ticks-per-quarter-note is supported).");
        _resolution = tpq.TicksPerQuarterNote;

        int trackIndex = 0;
        foreach (var chunk in file.GetTrackChunks())
        {
            int trackNumber = _tracks.Count + 1;
            // Group simultaneous events, preserving file order; note-offs
            // are parsed first within a group.
            var timed = new List<(long Tick, MidiEvent Event)>();
            long tick = 0;
            foreach (var midiEvent in chunk.Events)
            {
                tick += midiEvent.DeltaTime;
                timed.Add((tick, midiEvent));
            }
            int i = 0;
            while (i < timed.Count)
            {
                int j = i;
                while (j < timed.Count && timed[j].Tick == timed[i].Tick) j++;
                for (int k = i; k < j; k++)
                    if (IsNoteOff(timed[k].Event)) ParseMessage(trackIndex, trackNumber, timed[k].Tick, timed[k].Event);
                for (int k = i; k < j; k++)
                    if (!IsNoteOff(timed[k].Event)) ParseMessage(trackIndex, trackNumber, timed[k].Tick, timed[k].Event);
                i = j;
            }
            trackIndex++;
        }

        CheckAll();

        var song = new Song { Name = _sequenceName };
        foreach (var channel in _channels) song.AddChannel(channel);
        foreach (var header in _headers) song.AddMeasureHeader(header);
        foreach (var track in _tracks) song.AddTrack(track);
        song = new SongAdjuster(song).AdjustSong();
        // Dropped-note accounting: every source note-on should survive
        // as exactly one attack (a note with TiedNote == false). Any
        // shortfall was dropped — by allocation or because its Note Off
        // never arrived — and is reported, never silent.
        foreach (var track in song.Tracks)
        {
            int present = 0;
            foreach (var measure in track.Measures)
                foreach (var beat in measure.Beats)
                    foreach (var voice in beat.Voices)
                        foreach (var note in voice.Notes)
                            if (!note.TiedNote) present++;
            int dropped = Math.Max(0, _sourceAttacks.GetValueOrDefault(track.Number) - present);
            if (dropped > 0)
            {
                Report.DroppedNotes += dropped;
                Report.DroppedByTrack.Add((track.Name, dropped));
            }
        }
        // A file whose first note falls beats into the first measure
        // would otherwise produce a song that does not start at the
        // origin (and could not be saved as .tg and reopened).
        SongManager.NormalizeSongStart(song);
        SongManager.OrderBeats(song);
        return song;
    }

    private static bool IsNoteOff(MidiEvent midiEvent)
    {
        if (midiEvent is NoteOffEvent) return true;
        if (midiEvent is NoteOnEvent noteOn && noteOn.Velocity == 0) return true;
        return false;
    }

    private void ParseMessage(int trackIdx, int trackNumber, long tick, MidiEvent message)
    {
        long parsedTick = ParseTick(tick + _resolution);
        switch (message)
        {
            case NoteOnEvent noteOn:
                if (noteOn.Velocity == 0) ParseNoteOff(trackNumber, parsedTick, (int)noteOn.Channel, (int)noteOn.NoteNumber);
                else ParseNoteOn(trackNumber, parsedTick, (int)noteOn.Channel, (int)noteOn.NoteNumber);
                break;
            case NoteOffEvent noteOff:
                ParseNoteOff(trackNumber, parsedTick, (int)noteOff.Channel, (int)noteOff.NoteNumber);
                break;
            case ProgramChangeEvent program:
                GetTempChannel((int)program.Channel).Instrument = (int)program.ProgramNumber;
                break;
            case ControlChangeEvent control:
                var tempChannel = GetTempChannel((int)control.Channel);
                if ((int)control.ControlNumber == 7) tempChannel.Volume = (int)control.ControlValue;
                else if ((int)control.ControlNumber == 10) tempChannel.Balance = (int)control.ControlValue;
                break;
            case SequenceTrackNameEvent trackName:
                ParseTrackName(trackIdx, trackNumber, trackName.Text);
                break;
            case TimeSignatureEvent timeSignature:
                ParseTimeSignature(parsedTick, (int)timeSignature.Numerator, (int)timeSignature.Denominator);
                break;
            case SetTempoEvent tempo:
                ParseTempo(parsedTick, (int)tempo.MicrosecondsPerQuarterNote);
                break;
        }
    }

    private long ParseTick(long tick) => Math.Abs(Duration.QuarterTime * tick / _resolution);

    private void ParseNoteOn(int track, long tick, int channel, int value)
    {
        if (value <= 0) return;
        _sourceAttacks[track] = _sourceAttacks.GetValueOrDefault(track) + 1;
        CreateTempNotesBefore(tick, track);
        GetTempChannel(channel).AddTrack(track);
        GetTuningHelper(track).CheckValue(value);
        _tempNotes.Add(new TempNote(track, channel, value, tick));
    }

    private void ParseNoteOff(int track, long tick, int channel, int value)
        => CreateNote(tick, track, channel, value, purge: true);

    private void ParseTrackName(int trackIdx, int trackNumber, string name)
    {
        if (trackIdx == 0) _sequenceName = name;
        else GetTrack(trackNumber).Name = name;
    }

    private void ParseTimeSignature(long tick, int numerator, int denominator)
    {
        var timeSignature = new TimeSignature { Numerator = numerator };
        timeSignature.Denominator.Value = denominator switch
        {
            1 => Duration.Whole,
            2 => Duration.Half,
            4 => Duration.Quarter,
            8 => Duration.Eighth,
            16 => Duration.Sixteenth,
            32 => Duration.ThirtySecond,
            _ => Duration.Quarter,
        };
        GetHeader(tick).TimeSignature.CopyFrom(timeSignature);
    }

    private void ParseTempo(long tick, int microsecondsPerQuarter)
    {
        // Ensure the headers exist up to this tick (a tempo event can be
        // the only event near the end of a file), and record the change.
        // Headers are assigned their tempos in AssignHeaderTempos once
        // every header exists: copying each change straight onto the
        // header containing it loses changes whenever two fall in one
        // measure (the later overwrites the earlier).
        GetHeader(tick);
        _tempoEvents.Add((tick, Tempo.FromUsq(microsecondsPerQuarter)));
    }

    private Track GetTrack(int number)
    {
        foreach (var track in _tracks)
            if (track.Number == number) return track;
        var created = new Track { Number = number, ChannelId = -1, Color = RgbColor.Red.Clone() };
        _tracks.Add(created);
        return created;
    }

    private MeasureHeader GetHeader(long tick)
    {
        long realTick = tick >= Duration.QuarterTime ? tick : Duration.QuarterTime;
        while (true)
        {
            foreach (var header in _headers)
                if (realTick >= header.Start && realTick < header.Start + header.GetLength())
                    return header;
            var last = _headers.Count > 0 ? _headers[^1] : null;
            var created = new MeasureHeader { Number = last != null ? last.Number + 1 : 1 };
            created.SetStart(last != null ? last.Start + last.GetLength() : Duration.QuarterTime);
            created.Tempo.SetQuarterValue(last != null ? last.Tempo.QuarterValue : 120);
            if (last != null) created.TimeSignature.CopyFrom(last.TimeSignature);
            else { created.TimeSignature.Numerator = 4; created.TimeSignature.Denominator.Value = Duration.Quarter; }
            _headers.Add(created);
        }
    }

    private Measure GetMeasure(Track track, long tick)
    {
        long realTick = tick >= Duration.QuarterTime ? tick : Duration.QuarterTime;
        while (true)
        {
            foreach (var measure in track.Measures)
                if (realTick >= measure.Start && realTick < measure.Start + measure.GetLength())
                    return measure;
            GetHeader(realTick);
            for (int i = 0; i < _headers.Count; i++)
            {
                bool exist = false;
                foreach (var measure in track.Measures)
                    if (measure.Header == _headers[i]) { exist = true; break; }
                if (!exist) track.AddMeasure(new Measure(_headers[i]));
            }
        }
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

    private TempNote? GetTempNote(int track, int channel, int value, bool purge)
    {
        for (int i = 0; i < _tempNotes.Count; i++)
        {
            var note = _tempNotes[i];
            if (note.Track == track && note.Channel == channel && note.Value == value)
            {
                if (purge) _tempNotes.RemoveAt(i);
                return note;
            }
        }
        return null;
    }

    private TrackTuningHelper GetTuningHelper(int track)
    {
        foreach (var helper in _tuningHelpers)
            if (helper.Track == track) return helper;
        var created = new TrackTuningHelper(track);
        _tuningHelpers.Add(created);
        return created;
    }

    private void CreateTempNotesBefore(long tick, int track)
    {
        foreach (var note in new List<TempNote>(_tempNotes))
            CreateNote(tick, track, note.Channel, note.Value, purge: false);
    }

    private void CreateNote(long tick, int track, int channel, int value, bool purge)
    {
        var tempNote = GetTempNote(track, channel, value, purge);
        if (tempNote == null) return;
        long nStart = tempNote.Tick;
        while (nStart < tick)
        {
            var measure = GetMeasure(GetTrack(track), nStart);
            // Cap at the time left in the measure, not the whole
            // measure length: a segment starting mid-measure previously
            // got a duration overshooting the measure end, which the
            // beat joiner then had to trim back (losing length and, in
            // dense files, leaving measures over-full).
            var duration = FitDuration(Math.Min(tick - nStart, measure.Start + measure.GetLength() - nStart));
            var beat = GetBeat(measure, nStart);
            beat.Voices[0].Duration.CopyFrom(duration);
            var note = new Note
            {
                Value = value,
                String = 1,
                Velocity = 64,
                TiedNote = nStart > tempNote.Tick || tempNote.ShallBeTied,
            };
            beat.Voices[0].AddNote(note);
            nStart = measure.Start + measure.GetLength();
            if (!purge)
            {
                tempNote.Tick = tick;
                tempNote.ShallBeTied = true;
            }
        }
    }

 // Largest-fitting duration: the shared implementation
    // (Models/DurationMath), also used by the GP exporter and the
    // GPIF parser.
    private static Duration FitDuration(long ticks) => DurationMath.FitDuration(ticks);

    private TempChannel GetTempChannel(int channel)
    {
        foreach (var tempChannel in _tempChannels)
            if (tempChannel.Channel == channel) return tempChannel;
        var created = new TempChannel(channel);
        _tempChannels.Add(created);
        return created;
    }

    /// <summary>Assigns the recorded tempo changes to the measure
    /// headers. Mid-measure rule: a header holds one tempo, so a change
    /// that falls mid-measure cannot be represented at its exact tick —
    /// it is assigned to the header of the measure it falls in, and if
    /// that header already carries a change, it cascades to the next
    /// header without one. No change ever overwrites another (a dense
    /// ritardando spreads over successive measures instead of losing
    /// tempos), and headers with no change inherit the previous header's
    /// tempo, so whenever changes are no denser than one per measure the
    /// tempo in effect at every measure start is exact.</summary>
    private void AssignHeaderTempos()
    {
        if (_headers.Count == 0 || _tempoEvents.Count == 0) return;
        // Collapse the stream (stable, in tick order): at one tick only
        // the last change is in effect, and a repeat of the current
        // tempo is not a change (some rips write every tempo twice).
        var events = new List<(long Tick, Tempo Tempo)>();
        foreach (var (tick, tempo) in _tempoEvents.OrderBy(e => e.Tick))
        {
            if (events.Count > 0 && events[^1].Tick == tick)
                events[^1] = (tick, tempo);
            else if (events.Count == 0 || events[^1].Tempo.QuarterValue != tempo.QuarterValue)
                events.Add((tick, tempo));
        }
        var assigned = new Tempo?[_headers.Count];
        foreach (var (tick, tempo) in events)
        {
            int target = _headers.Count - 1;
            for (int i = 0; i < _headers.Count; i++)
                if (tick >= _headers[i].Start && tick < _headers[i].Start + _headers[i].GetLength()) { target = i; break; }
            while (target < _headers.Count && assigned[target] != null) target++;
            if (target < _headers.Count) assigned[target] = tempo;
            // More changes than measures: the excess has no header to
            // land in and is dropped — the only case a change is lost.
        }
        var current = events[0].Tempo;
        for (int i = 0; i < _headers.Count; i++)
        {
            if (assigned[i] != null) current = assigned[i];
            _headers[i].Tempo.CopyFrom(current!);
        }
    }

    private void CheckAll()
    {
        AssignHeaderTempos();
        CheckChannels();
        CheckTracks();
        int headerCount = _headers.Count;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var track = _tracks[i];
            while (track.Measures.Count < headerCount)
            {
                long start = Duration.QuarterTime;
                if (track.Measures.Count > 0)
                {
                    var lastMeasure = track.Measures[^1];
                    start = lastMeasure.Start + lastMeasure.GetLength();
                }
                track.AddMeasure(new Measure(GetHeader(start)));
            }
        }
        if (_headers.Count == 0 || _tracks.Count == 0)
            throw new FileFormatException("Empty Song");
    }

    private void CheckChannels()
    {
        for (int tc = 0; tc < _tempChannels.Count; tc++)
        {
            var tempChannel = _tempChannels[tc];
            if (tempChannel.Tracks.Count == 0) continue;
            bool channelExists = false;
            foreach (var tgChannel in _channels)
            {
                var route = _channelRouter.GetRoute(tgChannel.ChannelId);
                if (route != null && (route.Channel1 == tempChannel.Channel || route.Channel2 == tempChannel.Channel))
                    channelExists = true;
            }
            if (channelExists) continue;

            var channel = new Channel
            {
                ChannelId = _channels.Count + 1,
                Program = (short)tempChannel.Instrument,
                Volume = (short)tempChannel.Volume,
                Balance = (short)tempChannel.Balance,
                Name = "#" + (_channels.Count + 1),
                Bank = tempChannel.Channel == 9 ? Channel.DefaultPercussionBank : Channel.DefaultBank,
            };
            var gmRoute = new GmChannelRoute(channel.ChannelId)
            {
                Channel1 = tempChannel.Channel,
                Channel2 = tempChannel.Channel,
            };
            for (int tcAux = tc + 1; tcAux < _tempChannels.Count; tcAux++)
            {
                var aux = _tempChannels[tcAux];
                if (tempChannel.Tracks.SetEquals(aux.Tracks))
                {
                    if (gmRoute.Channel2 == gmRoute.Channel1) gmRoute.Channel2 = aux.Channel;
                    else aux.ClearTracks();
                }
            }
            _channelRouter.ConfigureRoutes(gmRoute, tempChannel.Channel == 9);
            channel.SetParameter("gm-channel-1", gmRoute.Channel1.ToString());
            channel.SetParameter("gm-channel-2", gmRoute.Channel2.ToString());
            _channels.Add(channel);
        }
    }

    private void CheckTracks()
    {
        foreach (var track in _tracks)
        {
            Channel? trackChannel = null;
            int program = -1;
            foreach (var tempChannel in _tempChannels)
            {
                if (!tempChannel.Tracks.Contains(track.Number)) continue;
                foreach (var tgChannel in _channels)
                {
                    var route = _channelRouter.GetRoute(tgChannel.ChannelId);
                    if (route != null && tempChannel.Channel == route.Channel1)
                    {
                        trackChannel = tgChannel;
                        program = tempChannel.Instrument;
                    }
                }
            }
            if (trackChannel != null) track.ChannelId = trackChannel.ChannelId;
            if (trackChannel != null && trackChannel.IsPercussionChannel)
            {
                for (int i = 1; i <= 6; i++)
                    track.Strings.Add(new TrackString { Number = i, Value = 0 });
            }
            else
            {
                foreach (var s in GetTuningHelper(track.Number).GetStrings(track.MaxFret, program))
                    track.Strings.Add(s);
            }
        }
    }

    private sealed class TempNote
    {
        public int Track { get; }
        public int Channel { get; }
        public int Value { get; }
        public long Tick { get; set; }
        public bool ShallBeTied { get; set; }
        public TempNote(int track, int channel, int value, long tick)
        {
            Track = track; Channel = channel; Value = value; Tick = tick;
        }
    }

    private sealed class TempChannel
    {
        public int Channel { get; }
        public int Instrument { get; set; }
        public int Volume { get; set; } = 127;
        public int Balance { get; set; } = 64;
        public HashSet<int> Tracks { get; } = new();
        public TempChannel(int channel) { Channel = channel; }
        public void AddTrack(int track) => Tracks.Add(track);
        public void ClearTracks() => Tracks.Clear();
    }

    private sealed class TrackTuningHelper
    {
        public int Track { get; }
        private int _maxValue = -1;
        private int _minValue = -1;

        public TrackTuningHelper(int track) { Track = track; }

        public void CheckValue(int value)
        {
            if (_minValue < 0 || value < _minValue) _minValue = value;
            if (_maxValue < 0 || value > _maxValue) _maxValue = value;
        }

        public List<TrackString> GetStrings(int maxFret, int program)
        {
            var strings = new List<TrackString>();
            // Try the standard tunings, preferring the family the
            // track's GM program belongs to: a guitar part (programs
            // 24-31) must not be handed a 4-string bass tuning just
            // because its range happens to fit one — with two fewer
            // strings, dense passages lose notes in allocation (that
            // was the Paranoid Android guitar loss). Bass parts
            // (32-39) try the bass tunings first. Unknown program:
            // the historical order.
            var order = new List<int>();
            if (program is >= 24 and <= 31) { order.Add(2); order.Add(3); }
            else if (program is >= 32 and <= 39) { order.Add(0); order.Add(1); }
            for (int i = 0; i < SongManager.DefaultTuningValues.Length; i++)
                if (!order.Contains(i)) order.Add(i);
            foreach (int ti in order)
            {
                var tuning = SongManager.DefaultTuningValues[ti];
                var sorted = (int[])tuning.Clone();
                Array.Sort(sorted);
                if (_minValue >= sorted[0] && _maxValue - maxFret <= sorted[^1])
                {
                    for (int i = 0; i < tuning.Length; i++)
                        strings.Add(new TrackString { Number = i + 1, Value = tuning[i] });
                    break;
                }
            }
            if (strings.Count == 0)
            {
                if (_minValue < 0)
                {
                    // No notes on this track: standard tuning instead of
 // negative-valued synthetic strings.
                    foreach (var v in SongManager.DefaultTuningValues[2])
                        strings.Add(new TrackString { Number = strings.Count + 1, Value = v });
                    return strings;
                }
                // Synthetic tuning, spaced to cover the track's whole
                // pitch range within maxFret whenever a string count
                // allows it: the bottom string sits at minValue and the
                // top open string must reach maxValue - maxFret. (The
                // previous formula divided the span by the string count
                // instead of count - 1 and shaved 4 frets off the reach,
                // so the top pitches of wide-range parts — piano
                // transcriptions — were unplayable on any string and
                // were dropped.) Prefer the largest string count whose
                // spacing stays at least 4 semitones, so adjacent
                // strings' fret windows still overlap generously.
                // Counts go to 10, not the 8 a real instrument would
                // cap at: these synthetic tunings serve wide-range
                // transcriptions (a piano file's two staves in one
                // track), where every extra string is another slot a
                // dense beat can use before a note has to be dropped.
                int needed = _maxValue - maxFret - _minValue;
                int stringCount = 6;
                int stringSpacing = 5;
                if (needed > 0)
                {
                    for (int count = 10; count >= 6; count--)
                    {
                        int spacing = (needed + count - 2) / (count - 1);
                        if (spacing >= 4) { stringCount = count; stringSpacing = spacing; break; }
                    }
                }
                int maxStringValue = _minValue + (stringCount * stringSpacing);
                while (strings.Count < stringCount)
                {
                    maxStringValue -= stringSpacing;
                    strings.Add(new TrackString { Number = strings.Count + 1, Value = maxStringValue });
                }
            }
            return strings;
        }
    }

    // --- SongAdjuster (MidiSongReader.SongAdjuster) ---
    private sealed class SongAdjuster
    {
        private readonly Song _song;
        public SongAdjuster(Song song) { _song = song; }

        public Song AdjustSong()
        {
            foreach (var track in _song.Tracks)
                AdjustTrack(track);
            return _song;
        }

        private void AdjustTrack(Track track)
        {
            foreach (var measure in track.Measures)
                Process(measure, track.IsPercussion(), track.MaxFret);
        }

        private static void Process(Measure measure, bool isPercussionTrack, int maxFret)
        {
            OrderBeats(measure);
            JoinBeats(measure);
            AdjustStrings(measure, isPercussionTrack, maxFret);
        }

        private static void JoinBeats(Measure measure)
        {
            bool finish = true;
            long measureStart = measure.Start;
            long measureEnd = measureStart + measure.GetLength();
            Beat? previous = null;
            for (int i = 0; i < measure.Beats.Count; i++)
            {
                var beat = measure.Beats[i];
                long beatStart = beat.EffectiveStart;
                long beatLength = beat.Voices[0].Duration.GetTime();
                if (previous != null)
                {
                    long previousStart = previous.EffectiveStart;
                    long previousLength = previous.Voices[0].Duration.GetTime();
                    if (beatStart >= previousStart && previousStart + MinJoinDurationTime > beatStart)
                    {
                        MergeBeatInto(measure, previous, beat, measureEnd);
                        finish = false;
                        break;
                    }
                    else if (previousStart < beatStart && previousStart + previousLength > beatStart)
                    {
                        if (beat.Voices[0].IsRestVoice)
                        {
                            measure.RemoveBeat(beat);
                            finish = false;
                            break;
                        }
                        var trimmed = FitDuration(beatStart - previousStart);
                        if (trimmed.GetTime() > beatStart - previousStart)
                        {
                            // The gap is smaller than the smallest
                            // duration (a 64th), so no valid duration
                            // fits it: FitDuration's fallback would
                            // leave the previous beat overshooting into
                            // this one and the measure over-full. Merge
                            // the beats instead.
                            MergeBeatInto(measure, previous, beat, measureEnd);
                            finish = false;
                            break;
                        }
                        previous.Voices[0].Duration.CopyFrom(trimmed);
                    }
                }
                if (beatStart + beatLength > measureEnd)
                {
                    if (beat.Voices[0].IsRestVoice)
                    {
                        measure.RemoveBeat(beat);
                        finish = false;
                        break;
                    }
                    var trimmed = FitDuration(measureEnd - beatStart);
                    if (trimmed.GetTime() > measureEnd - beatStart && previous != null)
                    {
                        // Same dead zone at the end of the measure:
                        // less than a 64th remains, so merge this
                        // beat into the previous one rather than let
                        // it overshoot the measure.
                        MergeBeatInto(measure, previous, beat, measureEnd);
                        finish = false;
                        break;
                    }
                    beat.Voices[0].Duration.CopyFrom(trimmed);
                }
                previous = beat;
            }
            if (!finish) JoinBeats(measure);
        }

        /// <summary>Moves a beat's notes (both voices), chord and text
        /// into the previous beat and removes it, adopting the longer
        /// voice duration when it still fits the measure.</summary>
        private static void MergeBeatInto(Measure measure, Beat previous, Beat beat, long measureEnd)
        {
            for (int v = 0; v < Beat.MaxVoices; v++)
            {
                foreach (var note in new List<Note>(beat.Voices[v].Notes))
                    previous.Voices[v].AddNote(note);
                long beatLength = beat.Voices[v].Duration.GetTime();
                long previousLength = previous.Voices[v].Duration.GetTime();
                if (beatLength > previousLength && beat.EffectiveStart + beatLength <= measureEnd)
                    previous.Voices[v].Duration.CopyFrom(beat.Voices[v].Duration);
            }
            if (previous.Chord == null && beat.Chord != null)
            {
                previous.Chord = beat.Chord;
                previous.Chord.Beat = previous;
            }
            if (previous.Text == null && beat.Text != null)
            {
                previous.Text = beat.Text;
                previous.Text.Beat = previous;
            }
            measure.RemoveBeat(beat);
        }

        private static void OrderBeats(Measure measure) => measure.OrderBeats();

        private static void AdjustStrings(Measure measure, bool isPercussionTrack, int maxFret)
        {
            var fromStringValues = new List<int> { 0 };
            if (isPercussionTrack)
                AllocatePercussionNotesToStrings(fromStringValues, measure.Beats, measure.Track!.Strings);
            else
                AllocateNotesToStrings(fromStringValues, measure.Beats, measure.Track!.Strings, maxFret);
        }

 // --- String allocation ---
        private static void AllocateNotesToStrings(List<int> fromStringValues, List<Beat> beats, List<TrackString> toStrings, int maxFret)
        {
            if (fromStringValues == null || fromStringValues.Count == 0 || beats == null || beats.Count == 0
                || toStrings == null || toStrings.Count == 0)
                return;
            if (!TuningChanged(fromStringValues, toStrings)) return;
            foreach (var beat in beats)
            {
                beat.Chord = null;
                AllocateNotesToStrings(fromStringValues, beat, toStrings, maxFret);
            }
        }

        private static void AllocateNotesToStrings(List<int> fromStringValues, Beat beat, List<TrackString> toStrings, int maxFret)
        {
            if (!AllocateNotesToClosestString(fromStringValues, beat, toStrings, maxFret))
                AllocateNotesByMatching(fromStringValues, beat, toStrings, maxFret);
        }

        private static bool AllocateNotesToClosestString(List<int> fromStringValues, Beat beat, List<TrackString> toStrings, int maxFret)
        {
            bool oldTuningIsValid = true;
            foreach (int stringValue in fromStringValues)
                oldTuningIsValid &= stringValue != 0;
            if (!oldTuningIsValid) return false;

            var freeStrings = new List<TrackString>(toStrings);
            var newBeat = beat.Clone();
            bool ok = true;
            for (int voiceIndex = 0; voiceIndex < Beat.MaxVoices && ok; voiceIndex++)
            {
                var voice = newBeat.Voices[voiceIndex];
                foreach (var note in voice.Notes)
                {
                    int noteStringValue = fromStringValues[note.String - 1];
                    int minDistance = -1;
                    TrackString? closestString = null;
                    foreach (var s in toStrings)
                    {
                        int distance = Math.Abs(noteStringValue - s.Value);
                        if (minDistance < 0 || distance < minDistance)
                        {
                            closestString = s;
                            minDistance = distance;
                        }
                    }
                    if (closestString != null && freeStrings.Contains(closestString))
                    {
                        int newFret = noteStringValue + note.Value - closestString.Value;
                        bool canMove = newFret >= 0 && newFret <= maxFret;
                        int newGraceFret = 0;
                        if (note.Effect.IsGrace)
                        {
                            newGraceFret = noteStringValue + note.Effect.Grace!.Fret - closestString.Value;
                            canMove &= newGraceFret >= 0 && newGraceFret <= maxFret;
                        }
                        if (canMove)
                        {
                            note.Value = newFret;
                            note.String = closestString.Number;
                            if (note.Effect.IsGrace) note.Effect.Grace!.Fret = newGraceFret;
                            freeStrings.Remove(closestString);
                        }
                        else { ok = false; break; }
                    }
                    else { ok = false; break; }
                }
            }
            if (ok)
            {
                for (int voiceIndex = 0; voiceIndex < Beat.MaxVoices; voiceIndex++)
                {
                    beat.Voices[voiceIndex] = newBeat.Voices[voiceIndex];
                    beat.Voices[voiceIndex].Beat = beat;
                    foreach (var note in beat.Voices[voiceIndex].Notes) note.Voice = beat.Voices[voiceIndex];
                }
            }
            return ok;
        }

        /// <summary>Allocates a beat's notes to strings by maximum
        /// bipartite matching (an edge joins a note to a string when the
        /// fret falls in [0, maxFret]). The previous greedy lowest-fret
        /// pass stranded notes in dense chords: an early note could take
        /// the only string a later note could use, and the later note
        /// was deleted even though a valid assignment existed. Matching
        /// never strands a note when any assignment exists. Notes are
        /// visited highest pitch first and strings in ascending fret
        /// order, so among maximum placements the result keeps the old
        /// lowest-fret character. Notes that still cannot be placed in
        /// voice 0 spill into voice 1 — which has its own string pool —
        /// before any note is given up on; whatever remains unplaced is
        /// removed by RemoveUnallocatedNotes and counted in the import
        /// report (MidiImportFormat.LastReport), never dropped
        /// silently.</summary>
        private static void AllocateNotesByMatching(List<int> fromStringValues, Beat beat, List<TrackString> toStrings, int maxFret)
        {
            var voice0 = beat.Voices[0];
            MoveNotesToStringZero(fromStringValues, voice0.Notes);
            var unplaced = MatchNotesToStrings(voice0.Notes, toStrings, maxFret);
            if (unplaced.Count > 0)
            {
                var voice1 = beat.Voices[1];
                if (voice1.Notes.Count == 0)
                {
                    foreach (var note in unplaced) voice0.Notes.Remove(note);
                    voice1.Duration.CopyFrom(voice0.Duration);
                    foreach (var note in unplaced) voice1.AddNote(note);
                    MatchNotesToStrings(voice1.Notes, toStrings, maxFret);
                }
            }
            RemoveUnallocatedNotes(voice0);
            RemoveUnallocatedNotes(beat.Voices[1]);
        }

        /// <summary>Maximum matching of the unallocated notes (String ==
        /// 0, Value = absolute pitch) in <paramref name="notes"/> to
        /// strings; placed notes get their string and fret, and the
        /// notes that could not be placed are returned (still at
        /// String == 0).</summary>
        private static List<Note> MatchNotesToStrings(List<Note> notes, List<TrackString> toStrings, int maxFret)
        {
            var ordered = new List<Note>();
            foreach (var note in notes)
                if (note.String == 0) ordered.Add(note);
            ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
            var candidates = new List<TrackString>[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
            {
                var note = ordered[i];
                var list = new List<TrackString>();
                foreach (var s in toStrings)
                {
                    int fret = note.Value - s.Value;
                    if (fret < 0 || fret > maxFret) continue;
                    if (note.Effect.IsGrace)
                    {
                        int graceFret = note.Effect.Grace!.Fret - s.Value;
                        if (graceFret < 0 || graceFret > maxFret) continue;
                    }
                    list.Add(s);
                }
                list.Sort((a, b) => (note.Value - a.Value).CompareTo(note.Value - b.Value));
                candidates[i] = list;
            }
            var stringOwner = new Dictionary<TrackString, int>();
            var noteString = new TrackString?[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
                TryAssignNote(i, candidates, stringOwner, noteString, new HashSet<int>());
            var unplaced = new List<Note>();
            for (int i = 0; i < ordered.Count; i++)
            {
                var note = ordered[i];
                if (noteString[i] is { } s)
                {
                    if (note.Effect.IsGrace)
                        note.Effect.Grace!.Fret = note.Effect.Grace.Fret - s.Value;
                    note.Value = note.Value - s.Value;
                    note.String = s.Number;
                }
                else unplaced.Add(note);
            }
            return unplaced;
        }

        /// <summary>One augmenting-path search (Kuhn's algorithm) for
        /// the matching in <see cref="MatchNotesToStrings"/>.</summary>
        private static bool TryAssignNote(int noteIndex, List<TrackString>[] candidates,
            Dictionary<TrackString, int> stringOwner, TrackString?[] noteString, HashSet<int> visited)
        {
            foreach (var s in candidates[noteIndex])
            {
                if (!stringOwner.TryGetValue(s, out int other))
                {
                    stringOwner[s] = noteIndex;
                    noteString[noteIndex] = s;
                    return true;
                }
                if (!visited.Add(other)) continue;
                if (TryAssignNote(other, candidates, stringOwner, noteString, visited))
                {
                    stringOwner[s] = noteIndex;
                    noteString[noteIndex] = s;
                    return true;
                }
            }
            return false;
        }

        private static void AllocatePercussionNotesToStrings(List<int> fromStringValues, List<Beat> beats, List<TrackString> toStrings)
        {
            foreach (var beat in beats)
            {
                var freeStrings = new List<TrackString>(toStrings);
                for (int i = 0; i < Beat.MaxVoices; i++)
                {
                    var voice = beat.Voices[i];
                    var listNotes = voice.Notes;
                    listNotes.Sort((a, b) => DrumMapPreferredString(a.Value).CompareTo(DrumMapPreferredString(b.Value)));
                    MoveNotesToStringZero(fromStringValues, listNotes);
                    foreach (var note in listNotes)
                    {
                        int preferred = DrumMapPreferredString(note.Value);
                        TrackString? newString = null;
                        foreach (var s in freeStrings)
                        {
                            if (s.Number == preferred)
                            {
                                newString = s;
                                note.String = preferred;
                                freeStrings.Remove(newString);
                                break;
                            }
                        }
                        if (newString == null)
                        {
                            int minDistance = -1;
                            foreach (var s in freeStrings)
                            {
                                int distance = Math.Abs(s.Number - preferred);
                                if (distance <= minDistance || minDistance < 0)
                                {
                                    newString = s;
                                    minDistance = distance;
                                }
                            }
                            if (newString != null)
                            {
                                note.String = newString.Number;
                                freeStrings.Remove(newString);
                            }
                        }
                    }
                    RemoveUnallocatedNotes(voice);
                }
            }
        }

 /// <summary>Preferred string for a drum pitch — the shared
        /// DrumMap table (this switch duplicated it).</summary>
        private static int DrumMapPreferredString(int value) => DrumMap.PreferredString(value);

        private static void MoveNotesToStringZero(List<int> fromStringValues, List<Note> listNotes)
        {
            foreach (var note in listNotes)
            {
                note.Value = fromStringValues[note.String - 1] + note.Value;
                if (note.Effect.IsGrace)
                    note.Effect.Grace!.Fret = fromStringValues[note.String - 1] + note.Effect.Grace.Fret;
                note.String = 0;
            }
        }

        private static void RemoveUnallocatedNotes(Voice voice)
        {
            var toRemove = new List<Note>();
            foreach (var note in voice.Notes)
                if (note.String == 0) toRemove.Add(note);
            foreach (var note in toRemove) voice.Notes.Remove(note);
        }

        private static bool TuningChanged(List<int> fromStringValues, List<TrackString> toStrings)
        {
            if (fromStringValues.Count != toStrings.Count) return true;
            for (int i = 0; i < fromStringValues.Count; i++)
            {
                if (toStrings[i].Number != i + 1) return true;
                if (toStrings[i].Value != fromStringValues[i]) return true;
            }
            return false;
        }
    }
}
