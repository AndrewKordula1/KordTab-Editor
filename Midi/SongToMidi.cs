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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KordTab.Models;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace KordTab.Midi;

// ---------------------------------------------------------------------------
// Conversion is written against the real model
// (Models/Song.cs, Track.cs, Measure.cs, Beat.cs, Note.cs):
//   * Pitch: Note.PlaybackPitch = open-string MIDI + fret + track offset.
//     Percussion tracks are the exception: the
//     note's Value IS the GM drum pitch, so it is used directly.
//   * Timing: Beat.EffectiveStart (absolute legacy ticks; the song starts
//     at Duration.QuarterTime = 960) and Voice.Duration.GetTime().
//     File/UMP ticks are normalised so the first header start maps to 0.
//   * Tempo/time signature: from the shared MeasureHeaders (one
//     SetTempoEvent / TimeSignatureEvent per change, on the conductor track).
//   * Channel/program: from the track's Channel (Song.GetChannel); a
//     percussion channel (bank 128) plays on MIDI channel 9. Other tracks
//     get sequential MIDI channels 0-15 skipping 9, in first-seen order.
//   * Ties: a tied note extends the previous note on the same string
//     instead of re-triggering it (via the duration scan).
//   * Velocity: Note.Velocity (default 95 = forte), adjusted
//     (hammer-on -25 from the previous note, ghost -16, accent +16,
//     heavy accent +32).
//   * Mixer: per-track volume/pan/chorus/reverb/phaser/tremolo/program
//     from the track's Channel, emitted as CCs + program change at tick 0
//     (ADD_MIXER_MESSAGES); mute/solo follow the playback rule
//     (any solo track => only solo tracks sound; otherwise muted tracks
//     are skipped). A pitch-bend range of 12 semitones is set per channel
// via RPN (ADD_DEFAULT_CONTROLS), so bend values are in semitones.
// * Effects (ported from TuxGuitar's MidiSequenceParser, LGPL-2.1;
//     C# translation by Andrew Kordula, 2026): bend and tremolo-bar
//     curves, slide ramps to
//     the next note on the same string, vibrato, grace notes, trills,
//     tremolo picking, harmonics (natural/artificial/tapped/pinch/semi),
//     dead notes / palm mute / staccato durations, let-ring extension,
//     fade-in expression ramps, and strums (per-string start offsets).
//     Bends are channel pitch bends in both the MIDI 1.0 file and the
//     UMP stream: basic GM synths ignore per-note pitch bends (and the
//     MIDI 1.0 conversion drops them), so per-note bends would be
//     silent in live playback. The cost is the channel-bend limitation:
//     overlapping bent notes on one channel share the bend.
//   * Bend values: bend points are in quarter-tones (GP import maps 25
//     GP units = 1 point; a full whole-step bend is 4 points), so a
// point value of N bends N/2 semitones here. own renderer uses
//     2.75/127 of the bend range per point unit (~0.52 semitone at a
//     12-semitone range) — the same half-semitone step, coarsely
// rounded. Tremolo-bar points are in semitones (2x relative
//     factor: one tremolo-bar unit bends twice as far as one bend unit).
//
// * Repeats: unfolded the way MidiRepeatController does
//     (Midi/RepeatUnfolding.cs — a stack of repeat frames, so nested
//     repeats unfold fully; see that file for the one deliberate
// deviation from single-level controller). Alternate endings
//     are taken in order (1st ending on the first pass, 2nd on the
//     second, ...). The conductor chunk re-emits tempo/time-signature
//     at each occurrence, so the tempo map stays consistent with the
//     unfolded sequence. A malformed repeat structure falls back to
//     playing every measure once (never a crash or an endless loop).
//   * Triplet feel (swing): applied per voice after unfolding, the way
// checkTripletFeel does (Midi/TripletFeel.cs) — an
//     eighth-note pair becomes a triplet quarter + triplet eighth
//     (640 + 320 ticks at 960/quarter); sixteenth feel swings
//     sixteenth pairs the same way. Only measures whose triplet feel
//     is set are swung; the tie/let-ring scan still uses the raw
// durations, as does.
//   * UMP ticks are 0-based (song start = 0): the song origin is
//     subtracted from every event, so the first note is at tick 0 and
//     the last note is not cut off (the pre-unfolding code emitted
//     absolute ticks, which shifted playback by a quarter note and
//     dropped the final quarter from a range slice).
//
// Remaining v1 simplifications (deliberate, not oversights): the slide
// target note still sounds on its own (as); grace notes on
// percussion tracks are skipped.
// ---------------------------------------------------------------------------

/// <summary>Options for <see cref="SongToMidi"/> conversion. All fields have the spec defaults.</summary>
public sealed class SongToMidiOptions
{
    /// <summary>Fallback tempo (quarter-note BPM) when the song has no measure headers. Default 120.</summary>
    public double TempoBpm { get; set; } = 120;

    /// <summary>Fallback velocity when a note's velocity is out of range. Default 95 = forte.</summary>
    public int DefaultVelocity { get; set; } = Velocities.Default;

    /// <summary>Fallback GM program when a track has no channel. Default 25 = nylon guitar.</summary>
    public int DefaultProgram { get; set; } = 25;

    /// <summary>UMP group for live playback (default 0).</summary>
    public int Group { get; set; } = 0;

 /// <summary>Apply mute/solo rule (default true). When false, muted/soloed tracks still sound.</summary>
    public bool ApplyMuteSolo { get; set; } = true;

    /// <summary>Emit mixer CCs / program change / bend-range RPN at tick 0 (default true).</summary>
    public bool IncludeMixerMessages { get; set; } = true;

 /// <summary>Pitch-bend range in semitones, set via RPN (default 12).</summary>
    public int BendRangeSemitones { get; set; } = 12;

    /// <summary>Render bend/slide/vibrato/tremolo-bar pitch bends (default true).</summary>
    public bool IncludePitchBends { get; set; } = true;

    /// <summary>Write percussion notes whose pitch has no drum-map entry
    /// with their raw pitch instead of dropping them (default false).
    /// <see cref="SongToMidi.ToMidiFile(Song, SongToMidiOptions?)"/> turns
    /// this on: the drum map governs display and string allocation, not
    /// whether a note exists, so an exported file must not silently
    /// delete unmapped drum pitches (e.g. GM pitch 82, shaker). Live
    /// playback (<see cref="SongToMidi.ToUmpEvents(Song, SongToMidiOptions?)"/>)
    /// leaves it off — unmapped pitches stay silent there, as designed.</summary>
    public bool IncludeUnmappedPercussionPitches { get; set; } = false;
}

/// <summary>A single UMP message (one packet, 1-4 words) placed at an absolute tick.</summary>
/// <param name="Tick">Absolute tick, 960 per quarter note, 0 = song start.</param>
/// <param name="Words">The UMP packet's words.</param>
public readonly record struct TimedUmpEvent(long Tick, uint[] Words);

/// <summary>One rendered note (absolute ticks; normalised to song start by the emitters).</summary>
internal sealed record RenderedNote(long StartTick, long EndTick, int Pitch, int Velocity, int Channel);

/// <summary>One pitch-bend point: absolute tick, 14-bit bend value (8192 = centre), note pitch it belongs to.</summary>
internal sealed record BendPoint(long Tick, int Pitch, int Value14);

/// <summary>One control-change point: absolute tick, controller, 7-bit value.</summary>
internal sealed record CcPoint(long Tick, int Controller, int Value);

/// <summary>A track fully rendered to notes, pitch bends and CCs (absolute ticks).</summary>
internal sealed class RenderedTrack
{
    public List<RenderedNote> Notes { get; } = new();
    public List<BendPoint> Bends { get; } = new();
    public List<CcPoint> Ccs { get; } = new();
}

/// <summary>
/// Converts a <see cref="Song"/> to a MIDI 1.0 file (DryWetMidi) and to a
/// timed sequence of MIDI 2.0 UMP packets for live playback.
/// </summary>
public static class SongToMidi
{
    /// <summary>MIDI channel for percussion (0-based GM channel 9 = MIDI channel 10).</summary>
    public const int PercussionChannel = 9;

    /// <summary>Notes the most recent render on this thread omitted
    /// because their pitch could not be computed (PitchOf &lt; 0).
    /// Reset by every ToMidiFile/ToUmpEvents call. Kept visible so
    /// the omission is countable and surfaced (the MIDI export status
    /// line reports it) instead of silent.</summary>
    [ThreadStatic]
    public static int LastRenderOmittedNotes;

 /// <summary>mute/solo playback rule: audible unless muted, or unless another track is soloed and this one isn't.</summary>
    public static bool IsTrackAudible(Song song, Track track)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(track);
        bool anySolo = false;
        foreach (var t in song.Tracks)
            if (t.Solo) { anySolo = true; break; }
        return anySolo ? track.Solo : !track.Mute;
    }

    /// <summary>
    /// Converts the song to a MIDI 1.0 <see cref="MidiFile"/> (format 1:
    /// one conductor track with tempo/time-signature, then one track chunk
    /// per audible song track, in song order). Repeats are unfolded
    /// (see <see cref="RepeatUnfolding"/>) and triplet feel is applied
    /// (see <see cref="TripletFeel"/>).
    /// </summary>
    public static MidiFile ToMidiFile(Song song, SongToMidiOptions? options = null)
        => ToMidiFile(song, options, -1, -1);

    /// <summary>
    /// Origin-relative tick of the first emitted occurrence of a range
    /// (0 for the whole song, whose first occurrence is measure 1 at the
    /// origin). Ranged exports / event lists are re-based by this, so
    /// tick 0 is the start of the range.
    /// </summary>
    private static long RangeBaseTicks(Song song, int startMeasure, int endMeasure)
    {
        var unfold = RepeatUnfolding.Unfold(song, startMeasure, endMeasure);
        if (unfold.Occurrences.Count == 0) return 0;
        var first = unfold.Occurrences[0];
        return song.MeasureHeaders[first.MeasureIndex].Start + first.Move - OriginTick(song);
    }

    /// <summary>
    /// Range-limited <see cref="ToMidiFile(Song, SongToMidiOptions?)"/>:
    /// exports only measures <paramref name="startMeasure"/> through
    /// <paramref name="endMeasure"/> (1-based, inclusive; -1 = unbounded),
 /// with repeats unfolded inside the range the way player
    /// unfolds a loop range. The exported timeline starts at the first
    /// measure of the range (tick 0).
    /// </summary>
    public static MidiFile ToMidiFile(Song song, SongToMidiOptions? options, int startMeasure, int endMeasure)
    {
        ArgumentNullException.ThrowIfNull(song);
        LastRenderOmittedNotes = 0;
        options ??= new SongToMidiOptions();
        if (!options.IncludeUnmappedPercussionPitches)
        {
            // File export preserves every drum pitch (see the option's
            // doc); the caller's options object is not mutated.
            options = new SongToMidiOptions
            {
                TempoBpm = options.TempoBpm,
                DefaultVelocity = options.DefaultVelocity,
                DefaultProgram = options.DefaultProgram,
                Group = options.Group,
                ApplyMuteSolo = options.ApplyMuteSolo,
                IncludeMixerMessages = options.IncludeMixerMessages,
                BendRangeSemitones = options.BendRangeSemitones,
                IncludePitchBends = options.IncludePitchBends,
                IncludeUnmappedPercussionPitches = true,
            };
        }

        var file = new MidiFile
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision((short)Duration.QuarterTime),
        };
        long rangeBase = RangeBaseTicks(song, startMeasure, endMeasure);
        file.Chunks.Add(BuildConductorChunk(song, options, startMeasure, endMeasure, rangeBase));

        var channelMap = BuildChannelMap(song);
        for (int trackIndex = 0; trackIndex < song.Tracks.Count; trackIndex++)
        {
            if (options.ApplyMuteSolo && !IsTrackAudible(song, song.Tracks[trackIndex])) continue;
            file.Chunks.Add(BuildTrackChunk(song, song.Tracks[trackIndex], channelMap[trackIndex], options, startMeasure, endMeasure, rangeBase));
        }

        return file;
    }

    /// <summary>
    /// Converts the song to an ordered list of timed UMP packets (MIDI 2.0
    /// Note On/Off, channel pitch bend, CC, program change) for live
    /// playback. Ordered by tick; at equal ticks, setup messages come
    /// first, then Note Offs, then channel pitch bends, then Note Ons.
    /// Ticks are
    /// 0-based (song start = 0); repeats are unfolded and triplet feel
    /// is applied. Use the range overload to play a loop range.
    /// </summary>
    public static List<TimedUmpEvent> ToUmpEvents(Song song, SongToMidiOptions? options = null)
        => ToUmpEvents(song, options, -1, -1);

    /// <summary>
    /// Range-limited <see cref="ToUmpEvents(Song, SongToMidiOptions?)"/>:
    /// only measures <paramref name="startMeasure"/> through
    /// <paramref name="endMeasure"/> (1-based, inclusive; -1 = unbounded),
 /// with repeats unfolded inside the range the way player
    /// unfolds a loop range. Ticks are 0-based at the start of the range
    /// (the first emitted occurrence), so the list can be played as-is.
    /// </summary>
    public static List<TimedUmpEvent> ToUmpEvents(Song song, SongToMidiOptions? options, int startMeasure, int endMeasure)
    {
        ArgumentNullException.ThrowIfNull(song);
        LastRenderOmittedNotes = 0;
        options ??= new SongToMidiOptions();

        var events = new List<TimedUmpEvent>();
        var channelMap = BuildChannelMap(song);
        long origin = OriginTick(song) + RangeBaseTicks(song, startMeasure, endMeasure);
        for (int trackIndex = 0; trackIndex < song.Tracks.Count; trackIndex++)
        {
            var track = song.Tracks[trackIndex];
            if (options.ApplyMuteSolo && !IsTrackAudible(song, track)) continue;
            int channel = channelMap[trackIndex];
            var rendered = CollectRendered(song, track, channel, options, startMeasure, endMeasure);

            if (options.IncludeMixerMessages)
                AddChannelSetup(events, song, track, channel, options);

            foreach (var note in rendered.Notes)
            {
                ushort velocity16 = Ump.Scale7To16(note.Velocity);
                events.Add(new TimedUmpEvent(note.StartTick - origin,
                    Ump.NoteOn(options.Group, channel, note.Pitch, velocity16)));
                events.Add(new TimedUmpEvent(note.EndTick - origin,
                    Ump.NoteOff(options.Group, channel, note.Pitch, velocity16)));
            }
            foreach (var bend in rendered.Bends)
            {
                uint bend32 = (uint)(bend.Value14 << 18);
                events.Add(new TimedUmpEvent(bend.Tick - origin,
                    Ump.PitchBend(options.Group, channel, bend32)));
            }
            foreach (var cc in rendered.Ccs)
            {
                events.Add(new TimedUmpEvent(cc.Tick - origin,
                    Ump.ControlChange(options.Group, channel, cc.Controller, Ump.Scale7To32(cc.Value))));
            }
        }

        // Stable sort (OrderBy is documented stable, List.Sort is not):
        // events sharing a tick and rank keep their emission order — in
        // particular a bend curve's centre reset stays after the peak
        // point that shares its note-end tick, so the channel is never
        // left bent by a sort swap.
        events = events.OrderBy(e => e.Tick).ThenBy(e => UmpRank(e.Words[0])).ToList();
        return events;
    }

    /// <summary>
    /// The per-channel setup messages (bend-range RPN, program change,
    /// CC7 volume, CC10 balance, chorus/reverb/phaser/tremolo CCs, CC11)
    /// that <see cref="ToUmpEvents(Song, SongToMidiOptions?)"/> places at
    /// tick 0 for every audible track — and only those messages, all at
    /// tick 0.
    /// Playback uses this to head a run that starts mid-song: a slice of
    /// the full event list starting after tick 0 would otherwise lose the
    /// setup entirely, and the synth would keep whatever program/volume/
    /// pan it already had (the mixer would appear to do nothing).
    /// Empty when <see cref="SongToMidiOptions.IncludeMixerMessages"/>
    /// is false.
    /// </summary>
    public static List<TimedUmpEvent> ChannelSetupEvents(Song song, SongToMidiOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        options ??= new SongToMidiOptions();
        var events = new List<TimedUmpEvent>();
        if (!options.IncludeMixerMessages) return events;
        var channelMap = BuildChannelMap(song);
        for (int trackIndex = 0; trackIndex < song.Tracks.Count; trackIndex++)
        {
            var track = song.Tracks[trackIndex];
            if (options.ApplyMuteSolo && !IsTrackAudible(song, track)) continue;
            AddChannelSetup(events, song, track, channelMap[trackIndex], options);
        }
        return events;
    }

    /// <summary>Appends one track's tick-0 setup messages (bend-range RPN,
    /// program change + mixer CCs) for its rendered channel. Shared by the
    /// full render and <see cref="ChannelSetupEvents"/> so the two never
    /// drift.</summary>
    private static void AddChannelSetup(List<TimedUmpEvent> events, Song song, Track track, int channel, SongToMidiOptions options)
    {
        var channelObj = song.GetChannel(track.ChannelId);
        int program = channelObj?.Program ?? options.DefaultProgram;
        // Bend range first, mirroring the file render's order (its RPN
        // CCs precede the program change there). The bend values are
        // encoded for BendRangeSemitones; a synth that never hears this
        // stays at the GM default of ±2 semitones and plays every bend
        // six times too small. Registered Controller bank 0 / index 0 is
        // pitch bend sensitivity: semitones in the value's top seven
        // bits, cents in the next seven (0 cents here). Emitted for
        // every audible track's channel, percussion included, exactly
        // as the file render does.
        uint rangeValue = (uint)Math.Clamp(options.BendRangeSemitones, 0, 127) << 25;
        events.Add(new TimedUmpEvent(0, Ump.RegisteredController(options.Group, channel, 0, 0, rangeValue)));
        events.Add(new TimedUmpEvent(0, Ump.ProgramChange(options.Group, channel, program)));
        if (channelObj != null)
        {
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 7, Ump.Scale7To32(channelObj.Volume))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 10, Ump.Scale7To32(channelObj.Balance))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 93, Ump.Scale7To32(channelObj.Chorus))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 91, Ump.Scale7To32(channelObj.Reverb))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 95, Ump.Scale7To32(channelObj.Phaser))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 92, Ump.Scale7To32(channelObj.Tremolo))));
            events.Add(new TimedUmpEvent(0, Ump.ControlChange(options.Group, channel, 11, Ump.Scale7To32(127))));
        }
    }

    /// <summary>Order rank of a UMP packet at one tick: setup (bend-range
    /// RPN / CC / program) first, then Note Off, then channel pitch bend
    /// (so a pre-bend at a note's start tick bends the note from its
    /// first instant), then Note On, then anything else.</summary>
    private static int UmpRank(uint word0)
    {
        int mt = (int)(word0 >> 28);
        if (mt != 0x4) return 1;
        return ((word0 >> 20) & 0xF) switch
        {
            0x2 or 0x3 or 0xB or 0xC => 0, // Registered/Assignable Controller, CC, program change
            0x8 => 1,        // Note Off
            0xE => 2,        // channel pitch bend
            0x9 => 3,        // Note On
            _ => 4,          // anything else
        };
    }

    /// <summary>Flattens <see cref="ToUmpEvents(Song, SongToMidiOptions?)"/> to a single ordered UMP word stream (timing stripped).</summary>
    public static uint[] ToUmpWords(Song song, SongToMidiOptions? options = null)
        => ToUmpWords(song, options, -1, -1);

    /// <summary>Range-limited <see cref="ToUmpWords(Song, SongToMidiOptions?)"/> (see <see cref="ToUmpEvents(Song, SongToMidiOptions?, int, int)"/>).</summary>
    public static uint[] ToUmpWords(Song song, SongToMidiOptions? options, int startMeasure, int endMeasure)
    {
        var events = ToUmpEvents(song, options, startMeasure, endMeasure);
        var words = new List<uint>();
        foreach (var e in events)
            words.AddRange(e.Words);
        return words.ToArray();
    }

    /// <summary>
    /// MIDI pitch for a note on a track: percussion tracks use the note's
    /// Value directly as the GM drum pitch; other tracks use
    /// <see cref="Note.PlaybackPitch"/> (open-string + fret + offset).
    /// Returns -1 when the pitch cannot be resolved (e.g. unknown string).
    /// </summary>
    public static int PitchOf(Note note, Track track)
    {
        ArgumentNullException.ThrowIfNull(note);
        ArgumentNullException.ThrowIfNull(track);
        if (track.IsPercussion())
            return Math.Clamp(note.Value, 0, 127);
        int pitch = note.PlaybackPitch;
        return pitch < 0 ? -1 : Math.Clamp(pitch, 0, 127);
    }

    /// <summary>Absolute tick of the song start (first header start, normally 960); subtracted so output starts at 0.</summary>
    internal static long OriginTick(Song song)
        => song.MeasureHeaders.Count > 0 ? song.MeasureHeaders[0].Start : Duration.QuarterTime;

    /// <summary>
    /// Assigns a MIDI channel per track: percussion tracks get channel 9;
    /// other tracks share the MIDI channel of their channel where
    /// possible, falling back to sequential channels 0-15 skipping 9.
    /// Two tracks on the same channel share one MIDI channel (correct
    /// semantics — a channel is a MIDI channel setup).
    /// </summary>
    internal static List<int> BuildChannelMap(Song song)
    {
        var map = new List<int>();
        var byChannelId = new Dictionary<int, int>();
        int next = 0;
        foreach (var track in song.Tracks)
        {
            if (track.IsPercussion())
            {
                map.Add(PercussionChannel);
                continue;
            }
            if (!byChannelId.TryGetValue(track.ChannelId, out int midiChannel))
            {
                do
                {
                    midiChannel = next;
                    next++;
                }
                while (midiChannel == PercussionChannel && next <= 15);
                if (midiChannel > 15) midiChannel = next % 16 == PercussionChannel ? 0 : next % 16;
                byChannelId[track.ChannelId] = midiChannel;
            }
            map.Add(midiChannel);
        }
        return map;
    }

    // ------------------------------------------------------------------
 // Effect-aware rendering (ported from MidiSequenceParser).
    // All ticks here are absolute (song starts at Duration.QuarterTime);
    // emitters subtract OriginTick.
    // ------------------------------------------------------------------

    /// <summary>14-bit pitch bend for a semitone offset (8192 = centre).</summary>
    internal static int Bend14(double semitones, int rangeSemitones)
        => Math.Clamp((int)Math.Round(8192 + semitones * 8192.0 / Math.Max(1, rangeSemitones)), 0, 16383);

    private sealed class FlatBeat
    {
        public required Beat Beat;
        public required int MeasureIndex;
        public required int BeatIndex;
 /// <summary>Position in the unfolded occurrence list (mIndex into the measure helpers).</summary>
        public required int OccurrenceIndex;
        /// <summary>The occurrence's repeat move: add to the beat's absolute start to get its unfolded start.</summary>
        public required long Move;
        /// <summary>Unfolded absolute start (beat start + move), the sort key of the flat list.</summary>
        public long UnfoldedStart => Beat.EffectiveStart + Move;
    }

    /// <summary>
    /// Renders one track to notes, pitch bends and CCs. The beats come
    /// from the unfolded measure occurrences (repeats unfolded first),
    /// and each voice's start/duration is swung by
    /// <see cref="TripletFeel"/> before rendering, so swing is applied
    /// after unfolding, on the final event sequence. All ticks are
    /// absolute (unfolded) legacy ticks; emitters subtract
    /// <see cref="OriginTick(Song)"/>.
    /// </summary>
    internal static RenderedTrack CollectRendered(Song song, Track track, int channel, SongToMidiOptions options,
        int startMeasure = -1, int endMeasure = -1)
    {
        var rendered = new RenderedTrack();
        bool percussion = track.IsPercussion();

 // parse(): the measure helpers (index + move) come from the
        // repeat controller first; every beat is then rendered with its
        // occurrence's move. Each occurrence gets fresh FlatBeat objects,
        // so flat.IndexOf() (reference equality) still finds the exact
        // occurrence a note belongs to, across repeat passes.
        var unfold = RepeatUnfolding.Unfold(song, startMeasure, endMeasure);
        var flat = new List<FlatBeat>();
        for (int o = 0; o < unfold.Occurrences.Count; o++)
        {
            var occurrence = unfold.Occurrences[o];
            if (occurrence.MeasureIndex < 0 || occurrence.MeasureIndex >= track.Measures.Count) continue;
            var measure = track.Measures[occurrence.MeasureIndex];
            var beats = new List<Beat>(measure.Beats);
            beats.Sort((a, b) => a.EffectiveStart.CompareTo(b.EffectiveStart));
            for (int b = 0; b < beats.Count; b++)
                flat.Add(new FlatBeat { Beat = beats[b], MeasureIndex = occurrence.MeasureIndex, BeatIndex = b, OccurrenceIndex = o, Move = occurrence.Move });
        }
        flat.Sort((a, b) => a.UnfoldedStart.CompareTo(b.UnfoldedStart));

        int[] stroke = new int[Math.Max(1, track.StringCount)];
        Beat? previousBeat = null;
        foreach (var fb in flat)
        {
            ComputeStroke(fb.Beat, previousBeat, track.StringCount, stroke);
            previousBeat = fb.Beat;
            for (int v = 0; v < Beat.MaxVoices; v++)
            {
                var voice = fb.Beat.Voices[v];
                if (voice is null) continue;
                long rawDuration = voice.Duration.GetTime();
                if (rawDuration <= 0) continue;
                // Triplet feel: the swung start/duration feed the
                // note rendering (and the tie scan's base duration); the
 // scan itself still uses raw starts/durations, as does.
                var (swungStart, swungDuration) = TripletFeel.Apply(voice);
                foreach (var note in voice.Notes)
                    RenderNote(track, channel, options, rendered, flat, fb, v, note,
                        swungStart, swungDuration, rawDuration, stroke, percussion);
            }
        }

        rendered.Notes.Sort((a, b) =>
        {
            int byStart = a.StartTick.CompareTo(b.StartTick);
            return byStart != 0 ? byStart : a.EndTick.CompareTo(b.EndTick);
        });
        // Stable sort, for the same reason as in ToUmpEvents: a bend
        // curve's same-tick points (a held bend's peak and its centre
        // reset on the note-end tick) must keep their emission order.
        var sortedBends = rendered.Bends.OrderBy(b => b.Tick).ToList();
        rendered.Bends.Clear();
        rendered.Bends.AddRange(sortedBends);
        rendered.Ccs.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        return rendered;
    }

    /// <summary>Stroke: per-string start offsets for a strummed beat (0 when no strum).</summary>
    private static void ComputeStroke(Beat beat, Beat? previous, int stringCount, int[] stroke)
    {
        Array.Clear(stroke, 0, stroke.Length);
        int direction = beat.Stroke.Direction;
        if (previous == null || !(direction == Stroke.None && previous.Stroke.Direction == Stroke.None))
        {
            if (direction != Stroke.None)
            {
                int stringUseds = 0;
                int stringCountUsed = 0;
                foreach (var voice in beat.Voices)
                {
                    if (voice is null) continue;
                    foreach (var note in voice.Notes)
                    {
                        if (!note.TiedNote)
                        {
                            stringUseds |= 0x01 << (note.String - 1);
                            stringCountUsed++;
                        }
                    }
                }
                if (stringCountUsed > 0)
                {
                    long strokeMove = 0;
                    long strokeIncrement = beat.Stroke.GetIncrementTime(beat);
                    for (int i = 0; i < stroke.Length; i++)
                    {
                        int index = direction == Stroke.Down ? (stroke.Length - 1) - i : i;
                        if (index >= 0 && index < stringCount && (stringUseds & (0x01 << index)) != 0)
                        {
                            stroke[index] = (int)strokeMove;
                            strokeMove += strokeIncrement;
                        }
                    }
                }
            }
        }
    }

    private static void RenderNote(Track track, int channel, SongToMidiOptions options,
        RenderedTrack rendered, List<FlatBeat> flat, FlatBeat fb, int voiceIndex, Note note,
        long swungStart, long swungDuration, long rawVoiceDuration, int[] stroke, bool percussion)
    {
        if (note.TiedNote) return; // tied notes sound via the duration scan of the note they tie from
        // A drum pitch with no drum-map entry (a raw number typed on a
        // drum track) displays in the tab but is silent in live playback:
        // no note event here means no sound. File export passes
        // IncludeUnmappedPercussionPitches and writes the raw pitch
        // instead, so exporting never deletes the note.
        if (percussion && !options.IncludeUnmappedPercussionPitches && !DrumMap.IsMapped(note.Value)) return;
        int pitch = PitchOf(note, track);
        if (pitch < 0) { LastRenderOmittedNotes++; return; }

        int tempo = fb.Beat.Measure?.Header?.Tempo?.QuarterValue ?? 120;
        int stringOffset = note.String >= 1 && note.String <= stroke.Length ? stroke[note.String - 1] : 0;
 // Swung start + the occurrence's repeat move (th.getStart() + startMove).
        long start = swungStart + fb.Move + stringOffset;
        long duration = RealDuration(flat, fb, voiceIndex, note, swungDuration, rawVoiceDuration, tempo);
        // Stroke duration: the strum offset shortens the note so all strings end together.
        if (duration > stringOffset) duration -= stringOffset;

        int velocity = RealVelocity(flat, fb, voiceIndex, note, options, percussion);
        var effect = note.Effect;

        // --- Fade In: expression ramp 31 -> 127 over the note ---
        if (effect.FadeIn)
            AddFadeIn(rendered, start, duration);

 // --- Grace note (sounds before the note; on-beat grace steals its time from the note) ---
        if (effect.IsGrace && effect.Grace != null && !percussion)
        {
            var grace = effect.Grace;
            int openString = track.GetString(note.String)?.Value ?? 0;
            int gracePitch = Math.Clamp(track.Offset + grace.Fret + openString, 0, 127);
            long graceLength = grace.GetDurationTime();
            long graceDuration = grace.Dead ? StaticDuration(tempo, 30, graceLength) : graceLength;
            if (grace.OnBeat || (start - graceLength) < Duration.QuarterTime)
            {
                start += graceLength;
                duration -= graceLength;
                if (duration < 1) duration = 1;
            }
            rendered.Notes.Add(new RenderedNote(start - graceLength, start - graceLength + graceDuration,
                gracePitch, Math.Clamp(grace.Dynamic, 0, 127), channel));
        }

 // --- Trill: alternate main/trill pitch in trill-duration chunks (replaces the note) ---
        if (effect.IsTrill && effect.Trill != null && !percussion)
        {
            var trill = effect.Trill;
            int openString = track.GetString(note.String)?.Value ?? 0;
            int trillPitch = Math.Clamp(track.Offset + trill.Fret + openString, 0, 127);
            long trillLength = trill.Duration.GetTime();
            if (trillLength <= 0) trillLength = Duration.Sixteenth;
            long tick = start;
            bool realKey = true;
            while (true)
            {
                if (tick + 10 >= start + duration) break;
                long len = trillLength;
                if (tick + len >= start + duration) len = (start + duration) - tick - 1;
                if (len <= 0) break;
                rendered.Notes.Add(new RenderedNote(tick, tick + len, realKey ? pitch : trillPitch, velocity, channel));
                realKey = !realKey;
                tick += len;
            }
            return;
        }

 // --- Tremolo picking: repeat the note in tremolo-duration chunks (replaces the note) ---
        if (effect.IsTremoloPicking && effect.TremoloPicking != null)
        {
            long tpLength = effect.TremoloPicking.Duration.GetTime();
            if (tpLength <= 0) tpLength = Duration.Eighth;
            long tick = start;
            while (true)
            {
                if (tick + 10 >= start + duration) break;
                long len = tpLength;
                if (tick + len >= start + duration) len = (start + duration) - tick - 1;
                if (len <= 0) break;
                rendered.Notes.Add(new RenderedNote(tick, tick + len, pitch, velocity, channel));
                tick += len;
            }
            return;
        }

        // --- Bend / tremolo bar / slide / vibrato pitch bends (not on percussion) ---
        if (options.IncludePitchBends && !percussion)
        {
            if (effect.IsBend && effect.Bend != null)
                AddBendCurve(rendered, start, duration, effect.Bend.Points, v => v / 2.0, pitch, options.BendRangeSemitones);
            else if (effect.IsTremoloBar && effect.TremoloBar != null)
                AddBendCurve(rendered, start, duration, effect.TremoloBar.Points, v => (double)v, pitch, options.BendRangeSemitones);
            else if (effect.Slide)
                AddSlide(rendered, flat, fb, voiceIndex, note, pitch, options.BendRangeSemitones);
            else if (effect.Vibrato)
                AddVibrato(rendered, start, duration, pitch, options.BendRangeSemitones);
        }

        // --- Harmonic: retune the note (and add the quiet octave-below / semi extra notes) ---
        int soundingPitch = pitch;
        if (effect.IsHarmonic && effect.Harmonic != null && !percussion)
        {
            var harmonic = effect.Harmonic;
            int orig = pitch;
            int key = orig;
            if (harmonic.IsNatural)
            {
                foreach (var freq in EffectHarmonic.NaturalFrequencies)
                {
                    if (note.Value % 12 == freq[0] % 12)
                    {
                        key = orig + freq[1] - note.Value;
                        break;
                    }
                }
            }
            else
            {
                if (harmonic.IsSemi)
                {
                    rendered.Notes.Add(new RenderedNote(start, start + duration, Math.Min(127, orig),
                        Math.Max(Velocities.MinVelocity, velocity - Velocities.VelocityIncrement * 3), channel));
                }
                int index = Math.Clamp(harmonic.Data, 0, EffectHarmonic.NaturalFrequencies.Length - 1);
                key = orig + EffectHarmonic.NaturalFrequencies[index][1];
            }
            if (key - 12 > 0)
            {
                rendered.Notes.Add(new RenderedNote(start, start + duration, key - 12,
                    Math.Max(Velocities.MinVelocity, velocity - Velocities.VelocityIncrement * 4), channel));
            }
            soundingPitch = Math.Min(127, key);
        }

        rendered.Notes.Add(new RenderedNote(start, start + duration, soundingPitch, velocity, channel));
    }

    /// <summary>Fade in: CC 11 (expression) ramps 31 -&gt; 127 across the note.</summary>
    private static void AddFadeIn(RenderedTrack rendered, long start, long duration)
    {
        int expression = 31;
        long tickIncrement = Math.Max(1, duration / 96);
        long tick = start;
        while (tick < start + duration && expression < 127)
        {
            rendered.Ccs.Add(new CcPoint(tick, 11, expression));
            tick += tickIncrement;
            expression++;
        }
        rendered.Ccs.Add(new CcPoint(start + duration, 11, 127));
    }

    /// <summary>
    /// Bends and tremolo bar: bend events at each point, interpolated in
    /// steps of at most ~0.19 semitone between points, resetting to centre
    /// at the note end. The closing interpolation always lands a centre
    /// point on the note-end tick — even when the curve's own last point
    /// sits on that tick at peak value (a held bend) — and the stable
    /// sorts in CollectRendered and the emitters keep that centre point
    /// after the peak, so a held bend never leaves the channel bent for
    /// the notes that follow. <paramref name="semitonesOf"/> maps a point value
    /// to semitones (bend: value/2, points are quarter-tones; tremolo bar:
 /// identity, its points are semitones — 2x relative factor).
    /// </summary>
    private static void AddBendCurve(RenderedTrack rendered, long start, long duration,
        List<EffectPoint> points, Func<int, double> semitonesOf, int pitch, int rangeSemitones)
    {
        if (points.Count == 0 || duration <= 0) return;
        long prevTick = start;
        int prevValue = Bend14(0, rangeSemitones);
        foreach (var point in points)
        {
            long tick = start + duration * point.Position / EffectBend.MaxPositionLength;
            int value = Bend14(semitonesOf(point.Value), rangeSemitones);
            InterpolateBend(rendered, prevTick, prevValue, tick, value, pitch);
            prevTick = tick;
            prevValue = value;
        }
        InterpolateBend(rendered, prevTick, prevValue, start + duration, Bend14(0, rangeSemitones), pitch);
    }

    /// <summary>Linear bend interpolation between two points, in steps of at most 128 (14-bit units).</summary>
    private static void InterpolateBend(RenderedTrack rendered, long fromTick, int fromValue, long toTick, int toValue, int pitch)
    {
        if (toTick <= fromTick)
        {
            // Zero-length segment: a curve point exactly on the previous
            // point's tick (a held bend's last point on the note end, or
            // the closing centre reset of a bend-and-release that is
            // already sitting on centre there). Emit the value unless
            // the previous point already says exactly this, so the
            // centre reset is never duplicated.
            if (rendered.Bends.Count == 0 || rendered.Bends[^1].Tick != toTick
                || rendered.Bends[^1].Pitch != pitch || rendered.Bends[^1].Value14 != toValue)
                rendered.Bends.Add(new BendPoint(toTick, pitch, toValue));
            return;
        }
        long tick = fromTick;
        int value = fromValue;
        while (value != toValue)
        {
            int step = Math.Clamp(toValue - value, -128, 128);
            long span = toTick - tick;
            int remaining = toValue - value;
            long dt = remaining != 0 ? span * Math.Abs(step) / Math.Abs(remaining) : span;
            tick += Math.Max(1, dt);
            if (tick > toTick) tick = toTick;
            value += step;
            rendered.Bends.Add(new BendPoint(tick, pitch, value));
            if (tick >= toTick) break;
        }
        if (rendered.Bends.Count == 0 || rendered.Bends[^1].Tick != toTick || rendered.Bends[^1].Pitch != pitch)
            rendered.Bends.Add(new BendPoint(toTick, pitch, toValue));
        else if (rendered.Bends[^1].Value14 != toValue)
            rendered.Bends[^1] = rendered.Bends[^1] with { Value14 = toValue };
    }

    /// <summary>Slide: ramp the bend from this note's fret to the next note's fret on the same string.
    /// Uses the raw beat starts plus each note's occurrence move (not the swung starts).</summary>
    private static void AddSlide(RenderedTrack rendered, List<FlatBeat> flat, FlatBeat fb,
        int voiceIndex, Note note, int pitch, int rangeSemitones)
    {
        var next = FindNextNoteSameString(flat, fb, voiceIndex, note);
        if (next == null) return;
        long tick1 = fb.Beat.EffectiveStart + fb.Move;
        long tick2 = next.Value.Flat.Beat.EffectiveStart + next.Value.Flat.Move;
        long length = tick2 - tick1;
        if (length <= 0) return;
        int distance = next.Value.Note.Value - note.Value; // same string: fret difference = semitones
        int points = (int)(length / (Duration.QuarterTime / 8));
        if (points >= 1)
        {
            long step = length / points;
            for (int i = 1; i <= points; i++)
            {
                double tone = (step * (double)i * distance) / length;
                rendered.Bends.Add(new BendPoint(tick1 + step * i, pitch, Bend14(tone, rangeSemitones)));
            }
        }
        rendered.Bends.Add(new BendPoint(tick2, pitch, Bend14(0, rangeSemitones)));
    }

    /// <summary>Vibrato: oscillate centre / +0.25 semitone every 160 ticks, ending at centre.</summary>
    private static void AddVibrato(RenderedTrack rendered, long start, long duration, int pitch, int rangeSemitones)
    {
        long end = start + duration;
        long tick = start;
        bool up = false;
        int lastValue = Bend14(0, rangeSemitones);
        while (tick < end)
        {
            tick = Math.Min(tick + 160, end);
            int value = up ? Bend14(0.25, rangeSemitones) : Bend14(0, rangeSemitones);
            rendered.Bends.Add(new BendPoint(tick, pitch, value));
            lastValue = value;
            up = !up;
        }
        if (lastValue != Bend14(0, rangeSemitones))
            rendered.Bends.Add(new BendPoint(end, pitch, Bend14(0, rangeSemitones)));
    }

    /// <summary>Real note duration: extend the note across tied notes and let-ring chains.
 /// The base duration is the swung one (it passes th.getDuration());
    /// the scan itself uses raw beat starts + occurrence moves and raw
 /// voice durations, exactly as does (its lastEnd is the raw
    /// beat start + raw voice duration + move).</summary>
    private static long RealDuration(List<FlatBeat> flat, FlatBeat current, int voiceIndex,
        Note note, long baseDuration, long rawVoiceDuration, int tempo)
    {
        long realDuration = baseDuration;
        bool letRing = note.Effect.LetRing;
        long lastEnd = current.Beat.EffectiveStart + current.Move + rawVoiceDuration;
        int currentFlat = flat.IndexOf(current);
        for (int i = currentFlat + 1; i < flat.Count; i++)
        {
            var fb = flat[i];
            var voice = fb.Beat.Voices[voiceIndex];
            if (voice is null || voice.IsEmpty) continue; // unused voice: keep scanning
            if (voice.IsRestVoice) return ApplyDurationEffects(note, tempo, realDuration);
            long voiceTime = voice.Duration.GetTime();
            bool beatChanged = false;
            foreach (var nextNote in voice.Notes)
            {
                if (letRing)
                {
                    if (!nextNote.Effect.LetRing)
                    {
                        // Occurrence positions are compared (mIndex == m), not
                        // measure numbers: the same measure on a repeat pass
                        // is a different occurrence.
                        if (fb.OccurrenceIndex == current.OccurrenceIndex || nextNote.TiedNote)
                            realDuration += voiceTime;
                        return ApplyDurationEffects(note, tempo, realDuration);
                    }
                    if (fb.OccurrenceIndex != current.OccurrenceIndex && !nextNote.TiedNote)
                        return ApplyDurationEffects(note, tempo, realDuration);
                }
                if (nextNote.String == note.String)
                {
                    if (nextNote.TiedNote)
                    {
                        realDuration += (fb.Beat.EffectiveStart + fb.Move - lastEnd) + voiceTime;
                        lastEnd = fb.Beat.EffectiveStart + fb.Move + voiceTime;
                        letRing = nextNote.Effect.LetRing;
                        beatChanged = true;
                    }
                    else return ApplyDurationEffects(note, tempo, realDuration);
                }
            }
            if (letRing && !beatChanged)
            {
                realDuration += voiceTime;
                lastEnd += voiceTime;
            }
        }
        return ApplyDurationEffects(note, tempo, realDuration);
    }

    /// <summary>Duration effects: dead / palm-mute / staccato shorten the note.</summary>
    private static long ApplyDurationEffects(Note note, int tempo, long duration)
    {
        if (note.Effect.DeadNote) return StaticDuration(tempo, 30, duration);
        if (note.Effect.PalmMute) return StaticDuration(tempo, 60, duration);
        if (note.Effect.Staccato) return duration * 50 / 100;
        return duration;
    }

    /// <summary>Static duration: min(tempo * staticMs / 60, maximum).</summary>
    private static long StaticDuration(int tempo, long staticValue, long maximum)
    {
        long value = tempo * staticValue / 60;
        return value < maximum ? value : maximum;
    }

    /// <summary>Real velocity: hammer-on (-25 from the previous note), ghost/accent adjustments.</summary>
    private static int RealVelocity(List<FlatBeat> flat, FlatBeat current, int voiceIndex,
        Note note, SongToMidiOptions options, bool percussion)
    {
        int velocity = note.Velocity is >= 0 and <= 127 ? note.Velocity : options.DefaultVelocity;
        if (!percussion)
        {
            var previous = FindPreviousNoteSameString(flat, current, voiceIndex, note);
            if (previous != null && previous.Value.Note.Effect.Hammer)
                velocity = Math.Max(Velocities.MinVelocity, velocity - 25);
        }
        if (note.Effect.GhostNote)
            velocity = Math.Max(Velocities.MinVelocity, velocity - Velocities.VelocityIncrement);
        else if (note.Effect.AccentuatedNote)
            velocity = Math.Max(Velocities.MinVelocity, velocity + Velocities.VelocityIncrement);
        else if (note.Effect.HeavyAccentuatedNote)
            velocity = Math.Max(Velocities.MinVelocity, velocity + Velocities.VelocityIncrement * 2);
        return Math.Min(127, velocity);
    }

    private static (FlatBeat Flat, Note Note)? FindNextNoteSameString(List<FlatBeat> flat,
        FlatBeat current, int voiceIndex, Note note)
    {
        int currentFlat = flat.IndexOf(current);
        for (int i = currentFlat + 1; i < flat.Count; i++)
        {
            var voice = flat[i].Beat.Voices[voiceIndex];
            if (voice is null || voice.IsEmpty) continue;
            if (voice.IsRestVoice) return null; // break at rest (the next-note search stops at rests)
            foreach (var candidate in voice.Notes)
                if (candidate.String == note.String) return (flat[i], candidate);
        }
        return null;
    }

    private static (FlatBeat Flat, Note Note)? FindPreviousNoteSameString(List<FlatBeat> flat,
        FlatBeat current, int voiceIndex, Note note)
    {
        int currentFlat = flat.IndexOf(current);
        for (int i = currentFlat; i >= 0; i--)
        {
            var voice = flat[i].Beat.Voices[voiceIndex];
            if (voice is null || voice.IsEmpty) continue;
            if (voice.IsRestVoice) continue; // breakAtRest=false: keep scanning past rests
            var notes = voice.Notes;
            for (int n = notes.Count - 1; n >= 0; n--)
            {
                if (i == currentFlat && notes[n] == note) break; // only notes before this one, same beat
                if (notes[n].String == note.String) return (flat[i], notes[n]);
            }
        }
        return null;
    }

    /// <summary>
    /// Conductor track: one SetTempo / TimeSignature event per change,
    /// emitted at each unfolded occurrence's start (tempo and
    /// time signature per measure helper, with the move, comparing
    /// against the previous occurrence — so a repeated measure does not
    /// re-emit an identical tempo, and the tempo map stays consistent
    /// with the unfolded sequence).
    /// </summary>
    private static TrackChunk BuildConductorChunk(Song song, SongToMidiOptions options,
        int startMeasure = -1, int endMeasure = -1, long rangeBase = 0)
    {
        var chunk = new TrackChunk();
        var timed = new List<(long Time, MidiEvent Event)>();

        var unfold = RepeatUnfolding.Unfold(song, startMeasure, endMeasure);
        if (unfold.Occurrences.Count == 0)
        {
            timed.Add((0, new SetTempoEvent((long)Math.Round(60_000_000.0 / options.TempoBpm))));
            timed.Add((0, new TimeSignatureEvent(4, 4)));
        }
        else
        {
            long origin = OriginTick(song);
            int lastTempo = -1;
            (int Num, int Den) lastSig = (-1, -1);
            foreach (var occurrence in unfold.Occurrences)
            {
                var header = song.MeasureHeaders[occurrence.MeasureIndex];
                long time = header.Start + occurrence.Move - origin - rangeBase;
                if (header.Tempo.QuarterValue != lastTempo)
                {
                    timed.Add((time, new SetTempoEvent(header.Tempo.GetInUsq())));
                    lastTempo = header.Tempo.QuarterValue;
                }
                var sig = (Num: header.TimeSignature.Numerator, Den: header.TimeSignature.Denominator.Value);
                if (sig != lastSig)
                {
                    timed.Add((time, new TimeSignatureEvent((byte)sig.Num, (byte)sig.Den)));
                    lastSig = sig;
                }
            }
        }

        timed.Sort((a, b) => a.Time.CompareTo(b.Time));
        AppendTimed(chunk, timed);
        return chunk;
    }

    private static TrackChunk BuildTrackChunk(Song song, Track track, int channel, SongToMidiOptions options,
        int startMeasure = -1, int endMeasure = -1, long rangeBase = 0)
    {
        var channelObj = song.GetChannel(track.ChannelId);
        int program = channelObj?.Program ?? options.DefaultProgram;
        long origin = OriginTick(song);

        // Order: RPN bend range (-6..-3), program (-2), mixer CCs (-1),
        // note off (0), note on (1), bend/CC (2).
        var timed = new List<(long Time, int Order, MidiEvent Event)>();
        timed.Add((0, -7, new SequenceTrackNameEvent(track.Name)));
        if (options.IncludeMixerMessages)
        {
            timed.Add((0, -6, new ControlChangeEvent((SevenBitNumber)101, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -5, new ControlChangeEvent((SevenBitNumber)100, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -4, new ControlChangeEvent((SevenBitNumber)6, (SevenBitNumber)Math.Clamp(options.BendRangeSemitones, 0, 127)) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -3, new ControlChangeEvent((SevenBitNumber)38, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
        }
        timed.Add((0, -2, new ProgramChangeEvent((SevenBitNumber)program) { Channel = (FourBitNumber)channel }));
        if (channelObj != null && options.IncludeMixerMessages)
        {
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)7, (SevenBitNumber)channelObj.Volume) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)10, (SevenBitNumber)channelObj.Balance) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)93, (SevenBitNumber)channelObj.Chorus) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)91, (SevenBitNumber)channelObj.Reverb) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)95, (SevenBitNumber)channelObj.Phaser) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)92, (SevenBitNumber)channelObj.Tremolo) { Channel = (FourBitNumber)channel }));
            timed.Add((0, -1, new ControlChangeEvent((SevenBitNumber)11, (SevenBitNumber)127) { Channel = (FourBitNumber)channel }));
        }

        var rendered = CollectRendered(song, track, channel, options, startMeasure, endMeasure);
        foreach (var note in rendered.Notes)
        {
            long start = note.StartTick - origin - rangeBase;
            long end = note.EndTick - origin - rangeBase;
            if (end <= start) end = start + 1;
            timed.Add((start, 1, new NoteOnEvent((SevenBitNumber)note.Pitch, (SevenBitNumber)note.Velocity) { Channel = (FourBitNumber)channel }));
            timed.Add((end, 0, new NoteOffEvent((SevenBitNumber)note.Pitch, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
        }
        foreach (var bend in rendered.Bends)
        {
            timed.Add((bend.Tick - origin - rangeBase, 2,
                new PitchBendEvent((ushort)bend.Value14) { Channel = (FourBitNumber)channel }));
        }
        foreach (var cc in rendered.Ccs)
        {
            timed.Add((cc.Tick - origin - rangeBase, 2,
                new ControlChangeEvent((SevenBitNumber)cc.Controller, (SevenBitNumber)cc.Value) { Channel = (FourBitNumber)channel }));
        }

        // Stable sort: bend points sharing a time and order (a held
        // bend's peak and its centre reset on the note-end tick) keep
        // their emission order, so the file never leaves a channel bent.
        timed = timed.OrderBy(t => t.Time).ThenBy(t => t.Order).ToList();

        var chunk = new TrackChunk();
        long lastTime = 0;
        foreach (var (time, _, midiEvent) in timed)
        {
            long t = Math.Max(0, time);
            midiEvent.DeltaTime = t - lastTime;
            lastTime = t;
            chunk.Events.Add(midiEvent);
        }
        return chunk;
    }

    private static void AppendTimed(TrackChunk chunk, List<(long Time, MidiEvent Event)> timed)
    {
        long lastTime = 0;
        foreach (var (time, midiEvent) in timed)
        {
            midiEvent.DeltaTime = time - lastTime;
            lastTime = time;
            chunk.Events.Add(midiEvent);
        }
    }
}

/// <summary>
/// Simple timer-based real-time playback of a timed UMP event list against
/// an <see cref="IMidiOut"/>. v1: wall-clock scheduling via a stopwatch
/// (no sample-accurate timing); good enough for auditioning a song, not
/// for recording. Playback runs on the calling task; <see cref="Stop"/>
/// cancels it. All currently-sounding notes are turned off on stop/cancel
/// by re-sending Note Off for every Note On already sent.
/// </summary>
public sealed class MidiPlayback : IDisposable
{
    private readonly IMidiOut _output;
    private readonly IReadOnlyList<TimedUmpEvent> _events;
    private readonly double _millisecondsPerTick;
    private CancellationTokenSource? _cts;
    private readonly List<(int Channel, int Note)> _sounding = new();

    public MidiPlayback(IMidiOut output, IReadOnlyList<TimedUmpEvent> events,
        double tempoBpm, int ticksPerQuarter = 960)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(events);
        if (tempoBpm <= 0) throw new ArgumentOutOfRangeException(nameof(tempoBpm));
        _output = output;
        _events = events;
        _millisecondsPerTick = 60_000.0 / tempoBpm / ticksPerQuarter;
    }

    public bool IsPlaying => _cts is { IsCancellationRequested: false };

    /// <summary>
    /// Raised (on the playback thread, not the UI thread) with the absolute
    /// tick of each event just sent, so the UI can move the playback cursor.
    /// Ticks are 0-based (song start = 0); the UI adds the song origin
    /// (first measure-header start, normally 960) to map onto the staff.
    /// </summary>
    public event EventHandler<long>? PositionChanged;

    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        if (!_output.IsAvailable)
            throw new InvalidOperationException($"MIDI output '{_output.Name}' is not available.");
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            foreach (var timedEvent in _events)
            {
                double dueMs = timedEvent.Tick * _millisecondsPerTick;
                double waitMs = dueMs - stopwatch.Elapsed.TotalMilliseconds;
                if (waitMs > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                _output.SendUmp(timedEvent.Words);
                TrackSounding(timedEvent.Words);
                PositionChanged?.Invoke(this, timedEvent.Tick);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop path; fall through to the all-notes-off below.
        }
        finally
        {
            AllNotesOff();
            stopwatch.Stop();
            _cts.Dispose();
            _cts = null;
        }
    }

    public void Stop()
    {
        // Guarded like PlaybackService's cancels: the run thread
        // disposes _cts in PlayAsync's finally, and a Stop racing it
        // must not throw ObjectDisposedException.
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* the run already ended */ }
    }

    public void Dispose()
    {
        Stop();
        AllNotesOff();
    }

    private void TrackSounding(uint[] words)
    {
        if (words.Length == 0) return;
        int mt = (int)(words[0] >> 28);
        if (mt != 0x4) return;
        int status = (int)((words[0] >> 20) & 0xF);
        int channel = (int)((words[0] >> 16) & 0xF);
        int note = (int)((words[0] >> 8) & 0xFF);
        if (status == 0x9) _sounding.Add((channel, note));
        else if (status == 0x8) _sounding.Remove((channel, note));
    }

    private void AllNotesOff()
    {
        if (!_output.IsAvailable) return;
        foreach (var (channel, note) in _sounding)
        {
            try { _output.SendUmp(Ump.NoteOff(0, channel, note, 0)); }
            catch (Exception) { /* Best effort on teardown; output may already be gone. */ }
        }
        _sounding.Clear();
    }
}
