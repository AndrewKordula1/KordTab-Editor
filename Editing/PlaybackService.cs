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

// KordTab Editor — playback service (model/service layer).
//
// Extends the existing MidiPlayback (Midi/SongToMidi.cs) without changing
// its public behaviour: MidiPlayback still plays a fixed timed UMP list
// from tick 0 at one tempo. This service adds what the editor needs on
// top of it — play from the current position, looping over
// a measure range, a tempo override that never mutates the song, a
// metronome, and a pollable playback cursor — by slicing / re-basing the
// event list SongToMidi.ToUmpEvents produces and (re)starting a
// MidiPlayback for each slice.
//
// Metronome: real MIDI clicks merged into the event stream (a short
// side-stick note, GM 37, on the dedicated percussion channel 9,
// accent on beat 1), so they sound on any output.
//
// Mixer setup: every run slice is headed by the per-channel setup
// messages (bend-range RPN, program, CC7/CC10, effect CCs —
// SongToMidi.ChannelSetupEvents), so playing from mid-song applies the
// mixer exactly like playing from the top; without them the slice
// would drop the tick-0 setup and the synth would keep stale settings.
//
// Count-down: when enabled, a run started via Play/PlayFromTick/
// PlayFromMeasure first plays one measure of metronome clicks (the
// starting measure's time signature and the run tempo) with the cursor
// parked at the run start, then the music. Loop passes don't repeat
// the count-in.
//
// Mid-run changes: setting MetronomeEnabled or TempoBpmOverride while a
// run is sounding rebuilds the run from the current playback position
// with the new setting (the current MidiPlayback pass is cancelled and
// a fresh slice is built), so both take audible effect from the current
// position instead of only on the next Play.
//
// Two timelines: the rendered event list (SongToMidi.ToUmpEvents) lives
// on the UNFOLDED timeline — repeats expanded, alternate endings in
// play order — while the UI (caret, staff cursor, measure numbers)
// lives on the WRITTEN timeline of the measure headers. This service
// schedules internally in unfolded ticks (its "relative ticks"), and
// translates at the boundary: PlayFromTick / PlayFromMeasure take
// written ticks, and PositionChanged / CurrentTick report written
// ticks, via RepeatUnfolding and the run's measure occurrences. For a
// song without repeats the two timelines coincide.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using KordTab.Midi;
using KordTab.Models;

namespace KordTab.Editing;

/// <summary>
/// Playback with position, loop, metronome and tempo override.
/// One instance owns one song + one output; create a new one per song.
/// Does not mutate the song. Threading: Play/Stop may be
/// called from the UI thread; events fire on the playback thread (marshal
/// to the UI thread before touching controls, as MainWindow already does
/// for MidiPlayback.PositionChanged).
/// </summary>
public sealed class PlaybackService : IDisposable
{
    /// <summary>GM percussion note used for the metronome click (side stick).</summary>
    public const int MetronomeNote = 37;
    /// <summary>Dedicated metronome channel (0-based GM channel 9 = MIDI channel 10).</summary>
    public const int MetronomeChannel = SongToMidi.PercussionChannel;
    /// <summary>Click length in ticks (48 = a 32nd at 960/quarter).</summary>
    public const int MetronomeClickLengthTicks = 48;

    private readonly Song _song;
    private readonly IMidiOut _output;
    // The transport fields below are shared between the UI thread and
    // the run thread; they are volatile (or read/written through
    // Volatile for the longs) so neither side works from a stale copy.
    private volatile MidiPlayback? _playback;
    private volatile CancellationTokenSource? _cts;
    private volatile CancellationTokenSource? _passCts;
    private volatile Task? _runTask;
    private bool _stopCompleted;
    private bool _disposed;

    // --- Session wind-down sequencer ------------------------------------
    //
    // The silence burst that ends a run is sequenced per OUTPUT, not
    // per service: the main window creates a new PlaybackService for
    // every Play while the output lives for the session, so a chain
    // stored on the service let a disposed service's pending burst land
    // inside the NEXT service's run, and one burst send that
    // blocked forever poisoned the chain every later run awaited.
    // The sequencer below is keyed by the output instance
    // and shared by all services using it: wind-downs run strictly in
    // enqueue order, every burst send is bounded (TrySendUmp), a run
    // start awaits the tail only with a bound, and a burst that had to
    // skip a word leaves SilenceOwed set — the next run re-sends the
    // burst during its setup, before its first note, so a skipped
    // silence is never final. Run generations close the last timing
    // window in that design: a burst still in flight when
    // the bounded await expires carries the run generation that
    // enqueued it, and a newer run's start supersedes it — the stale
    // burst aborts at its next word, and the newer run treats a
    // still-pending burst exactly like an owed one and re-sends it in
    // its own setup. The guarantee no longer depends on the burst
    // finishing inside the await bound.

    /// <summary>Wind-down state for one output, shared session-wide.</summary>
    private sealed class OutputWindDown
    {
        public readonly object Sync = new();
        public Task Tail = Task.CompletedTask;
        public bool SilenceOwed;
        /// <summary>Incremented by every run start on this output. A
        /// wind-down burst stamped with an older generation has been
        /// superseded by a newer run: it must stop sending at once
        /// (its silence would cut the new run's notes) and record
        /// the debt instead.</summary>
        public long RunGeneration;
        /// <summary>Wind-down links whose silence burst has not
        /// finished yet. A run whose bounded tail await expires with
        /// bursts still pending treats the silence as owed and
        /// re-sends it during its setup.</summary>
        public int PendingBursts;
    }

    /// <summary>How a silence burst ended: every word delivered, at
    /// least one word skipped (the debt is owed), or the burst was
    /// abandoned mid-way because a newer run superseded it (also
    /// owed — the newer run's setup re-sends it).</summary>
    private enum BurstResult { Landed, Skipped, Aborted }

    private static readonly ConditionalWeakTable<IMidiOut, OutputWindDown> WindDowns = new();

    private OutputWindDown MyWindDown => WindDowns.GetOrCreateValue(_output);

    /// <summary>The current wind-down tail for this service's output:
    /// a new run awaits it (bounded) before its first send.</summary>
    private Task WindDownTail()
    {
        var wd = MyWindDown;
        lock (wd.Sync) return wd.Tail;
    }

    /// <summary>True when a previous stop's silence burst could not be
    /// fully delivered to this output (a bounded send was skipped) and
    /// the re-send at the next run's setup has not completed it either.
    /// Notes may still be ringing on the device; the UI surfaces this
    /// instead of letting the skip pass silently.</summary>
    public bool SilenceOwed
    {
        get
        {
            var wd = MyWindDown;
            lock (wd.Sync) return wd.SilenceOwed;
        }
    }

    /// <summary>Why the last run ended abnormally (an output send
    /// threw — device unplugged, driver died), or null when it ended
    /// normally or was stopped. The UI reports this instead of a
    /// blanket "Finished.".</summary>
    public Exception? LastRunError { get; private set; }
    // All "relative ticks" in this service are 0-based ticks on the
    // UNFOLDED timeline (the rendered event list's timeline; see the
    // file header). Written-timeline values exist only at the public
    // boundary (PlayFromTick input, PositionChanged / CurrentTick).
    private long _currentRelativeTick; // unfolded; 0 = song start
    private long _passStartRelativeTick; // where the current pass (slice) started
    private long _endRelativeTick;     // where the current run ends (loop end / song end)
    private IReadOnlyList<MeasureOccurrence> _occurrences = Array.Empty<MeasureOccurrence>();
    private double _runTempoBpm = 120; // the run's song tempo (before any override), captured at StartRun
    private volatile bool _rebuildRequested;

    public PlaybackService(Song song, IMidiOut output)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(output);
        _song = song;
        _output = output;
        RefreshOccurrences();
    }

    /// <summary>
    /// (Re)computes the song's repeat unfolding used to translate
    /// between the unfolded and written timelines. Called at
    /// construction and at every run start, so a run's mapping matches
    /// the song as rendered when the run began.
    /// </summary>
    private void RefreshOccurrences()
        => _occurrences = RepeatUnfolding.Unfold(_song).Occurrences;

    /// <summary>Total length of the unfolded timeline (0-based ticks):
    /// where the full rendered event list ends.</summary>
    private long UnfoldedLengthTicks => _occurrences.Count == 0
        ? 0
        : RepeatUnfolding.UnfoldedEnd(_song, _occurrences[^1]) - OriginTick;

    /// <summary>
    /// The written absolute tick sounding at an unfolded 0-based tick
    /// (for position reporting: <see cref="PositionChanged"/> and
    /// <see cref="CurrentTick"/> are written ticks, the scale
    /// Views/TabStaffView.PlaybackPosition uses). A tick outside every
    /// occurrence (past the unfolded end, or in a gap) clamps into the
    /// nearest occurrence's written span, so the cursor parks at that
    /// measure instead of vanishing or jumping to the song start.
    /// </summary>
    private long WrittenTickAtUnfoldedRelative(long unfoldedRelativeTick)
    {
        long origin = OriginTick;
        long abs = origin + unfoldedRelativeTick;
        long mapped = RepeatUnfolding.OriginalTickAtUnfoldedTick(_song, _occurrences, abs);
        if (mapped >= 0) return mapped;
        if (_occurrences.Count == 0) return abs;
        MeasureOccurrence nearest = _occurrences[0];
        foreach (var occ in _occurrences)
        {
            if (RepeatUnfolding.UnfoldedStart(_song, occ) <= abs) nearest = occ;
            else break;
        }
        var header = _song.MeasureHeaders[nearest.MeasureIndex];
        long offset = Math.Clamp(abs - RepeatUnfolding.UnfoldedStart(_song, nearest), 0, header.GetLength());
        return header.Start + offset;
    }

    /// <summary>
    /// The unfolded 0-based tick at which a written absolute tick first
    /// sounds: the first occurrence of the measure containing it, plus
    /// the offset inside the measure. (Playing "from" a written position
    /// means from its first time through; a measure that only occurs
    /// later — e.g. a second ending — maps to its only occurrence.)
    /// A tick outside the written song maps to the unfolded end.
    /// </summary>
    private long UnfoldedRelativeAtWrittenTick(long writtenAbsoluteTick)
    {
        long origin = OriginTick;
        foreach (var occ in _occurrences)
        {
            var header = _song.MeasureHeaders[occ.MeasureIndex];
            if (writtenAbsoluteTick >= header.Start && writtenAbsoluteTick < header.Start + header.GetLength())
                return RepeatUnfolding.UnfoldedStart(_song, occ) - origin + (writtenAbsoluteTick - header.Start);
        }
        return UnfoldedLengthTicks;
    }

    /// <summary>
    /// The unfolded 0-based tick at which the current run ends: the end
    /// of the loop-end measure's first occurrence when looping (the loop
    /// end is inclusive), else the end of the unfolded timeline.
    /// </summary>
    private long RunEndUnfoldedRelative()
    {
        if (LoopEnabled)
        {
            int endIndex = LoopEndMeasure!.Value - 1;
            foreach (var occ in _occurrences)
                if (occ.MeasureIndex == endIndex)
                    return RepeatUnfolding.UnfoldedEnd(_song, occ) - OriginTick;
        }
        return UnfoldedLengthTicks;
    }

    public Song Song => _song;
    public bool IsPlaying => _runTask is { IsCompleted: false };

    private double? _tempoBpmOverride;

    /// <summary>Playback tempo override in quarter-note BPM. Null = the tempo of the measure playback starts in.
    /// Changing it while a run is sounding rebuilds the run from the current position at the new tempo.</summary>
    public double? TempoBpmOverride
    {
        get => _tempoBpmOverride;
        set
        {
            if (_tempoBpmOverride == value) return;
            _tempoBpmOverride = value;
            RequestRebuild();
        }
    }

    /// <summary>Loop start measure (1-based), or null = no loop. Set together with <see cref="LoopEndMeasure"/>.</summary>
    public int? LoopStartMeasure { get; set; }
    /// <summary>Loop end measure (1-based, inclusive), or null = no loop.</summary>
    public int? LoopEndMeasure { get; set; }
    public bool LoopEnabled => LoopStartMeasure.HasValue && LoopEndMeasure.HasValue
        && LoopStartMeasure.Value >= 1 && LoopEndMeasure.Value >= LoopStartMeasure.Value
        && LoopEndMeasure.Value <= _song.MeasureHeaders.Count;

    private bool _metronomeEnabled;

    /// <summary>When true, metronome clicks are merged into the played event stream.
    /// Changing it while a run is sounding rebuilds the run from the current position with clicks added or removed.</summary>
    public bool MetronomeEnabled
    {
        get => _metronomeEnabled;
        set
        {
            if (_metronomeEnabled == value) return;
            _metronomeEnabled = value;
            RequestRebuild();
        }
    }
    public int MetronomeVelocity { get; set; } = 100;
    public int MetronomeAccentVelocity { get; set; } = 127;

    /// <summary>When true, a run started via Play / PlayFromTick /
    /// PlayFromMeasure first plays one measure of metronome clicks (the
    /// starting measure's time signature, at the run tempo) before the
    /// music, with the cursor parked at the run start. Loop passes
    /// never count in.</summary>
    public bool CountDownEnabled { get; set; }

    /// <summary>
    /// Asks the run loop to rebuild the current run from the current
    /// playback position (used when a setting that is baked into a run —
    /// metronome, tempo override — changes mid-run). No-op when no run
    /// is sounding.
    /// </summary>
    private void RequestRebuild()
    {
        if (_runTask is not { IsCompleted: false }) return;
        _rebuildRequested = true;
        try { _passCts?.Cancel(); } catch (ObjectDisposedException) { /* pass already torn down */ }
    }

    /// <summary>Absolute legacy tick of the song origin (first header start, normally 960). Ticks below are relative to it.</summary>
    public long OriginTick => _song.MeasureHeaders.Count > 0 ? _song.MeasureHeaders[0].Start : Duration.QuarterTime;

    /// <summary>Total song length in ticks on the WRITTEN timeline (sum of header lengths).</summary>
    public long TotalLengthTicks
    {
        get
        {
            long total = 0;
            foreach (var h in _song.MeasureHeaders) total += h.GetLength();
            return total;
        }
    }

    /// <summary>
    /// Current playback position as an absolute WRITTEN tick (same scale as
    /// Views/TabStaffView.PlaybackPosition: first measure starts at the
    /// origin, normally 960; during a repeat, the measure actually
    /// sounding). Pollable by the view to draw the cursor.
    /// 0 = not playing / at the very start before any event.
    /// </summary>
    public long CurrentTick => WrittenTickAtUnfoldedRelative(Volatile.Read(ref _currentRelativeTick));

    /// <summary>Raised (playback thread) with the absolute WRITTEN tick of each event just sent (the measure actually sounding, repeats included).</summary>
    public event EventHandler<long>? PositionChanged;

    /// <summary>Raised (playback thread) when the cursor passes a metronome click. Args: absolute tick; true = down-beat (accent).</summary>

    /// <summary>Absolute legacy tick at which a measure (1-based) starts.</summary>
    public long TickAtMeasure(int measureNumber)
    {
        var header = _song.GetMeasureHeader(measureNumber);
        return header?.Start ?? OriginTick;
    }

    /// <summary>Absolute legacy tick at which a beat starts (measure 1-based, beat 0-based within the measure, track 0).</summary>
    public long TickAtBeat(int measureNumber, int beatIndex, int trackIndex = 0)
    {
        var track = trackIndex >= 0 && trackIndex < _song.Tracks.Count ? _song.Tracks[trackIndex] : null;
        if (track == null || measureNumber < 1 || measureNumber > track.Measures.Count) return TickAtMeasure(measureNumber);
        var measure = track.Measures[measureNumber - 1];
        if (beatIndex < 0 || beatIndex >= measure.Beats.Count) return measure.Start;
        return measure.Beats[beatIndex].EffectiveStart;
    }

    /// <summary>Tempo (quarter BPM) in force at a 1-based measure.</summary>
    public double TempoAtMeasure(int measureNumber)
    {
        var header = _song.GetMeasureHeader(measureNumber);
        if (header != null) return header.Tempo.QuarterValue;
        return _song.MeasureHeaders.Count > 0 ? _song.MeasureHeaders[0].Tempo.QuarterValue : 120;
    }

    // --- Building the event slice ------------------------------------------------

    /// <summary>
    /// The timed UMP events for [startRelativeTick, endRelativeTick) on
    /// the UNFOLDED timeline (the rendered event list's own scale),
    /// re-based so the slice starts at tick 0 (what MidiPlayback expects),
    /// with metronome clicks merged in when <see cref="MetronomeEnabled"/>.
    /// When the slice does not start at the song start, the per-channel
    /// setup messages (bend-range RPN / program / volume / pan / effect
    /// CCs, which the full render places at tick 0) are prepended at
    /// slice tick 0 —
    /// otherwise they would fall to the range filter and the mixer
    /// settings would never reach the synth on a mid-song start
    /// or loop pass. At equal ticks, setup messages sort first (the same
    /// order <see cref="SongToMidi.ToUmpEvents(Song, SongToMidiOptions?)"/>
    /// uses), so a program change at the slice start is sent before the
    /// first note that shares its tick. Public for tests / for a UI that
    /// wants to preview the click pattern.
    /// </summary>
    public List<TimedUmpEvent> BuildEventsForRange(long startRelativeTick, long endRelativeTick)
    {
        var events = new List<TimedUmpEvent>();
        foreach (var e in SongToMidi.ToUmpEvents(_song))
        {
            if (e.Tick < startRelativeTick || e.Tick >= endRelativeTick) continue;
            events.Add(new TimedUmpEvent(e.Tick - startRelativeTick, e.Words));
        }
        if (startRelativeTick > 0)
            events.AddRange(SongToMidi.ChannelSetupEvents(_song));
        if (MetronomeEnabled)
            events.AddRange(BuildMetronomeEvents(startRelativeTick, endRelativeTick));
        // Stable sort (OrderBy is documented stable, List.Sort is not):
        // events sharing a tick and rank keep the render's order — in
        // particular a bend curve's centre reset stays after the peak
        // point that shares its note-end tick.
        events = events.OrderBy(e => e.Tick).ThenBy(e => RankOf(e.Words[0])).ToList();
        return events;
    }

    /// <summary>
    /// The count-in clicks for a run starting at
    /// <paramref name="startRelativeTick"/> (a WRITTEN-timeline tick
    /// relative to the song start): one full measure of
    /// metronome clicks in the starting measure's time signature,
    /// re-based so the first click is at tick 0. A trailing silent
    /// note-off at the full measure length makes the count-in occupy the
    /// whole measure, so the music starts exactly one measure after the
    /// first click. Empty when the song has no measure there.
    /// </summary>
    public List<TimedUmpEvent> BuildCountInEvents(long startRelativeTick)
    {
        var events = new List<TimedUmpEvent>();
        var header = _song.GetMeasureHeader(MeasureNumberAtTick(startRelativeTick));
        if (header == null) return events;
        long beatTicks = header.TimeSignature.Denominator.GetTime();
        for (int beat = 0; beat < header.TimeSignature.Numerator; beat++)
        {
            long rel = beat * beatTicks;
            int velocity = beat == 0 ? MetronomeAccentVelocity : MetronomeVelocity;
            ushort velocity16 = Ump.Scale7To16(Math.Clamp(velocity, 0, 127));
            events.Add(new TimedUmpEvent(rel, Ump.NoteOn(0, MetronomeChannel, MetronomeNote, velocity16)));
            events.Add(new TimedUmpEvent(rel + MetronomeClickLengthTicks, Ump.NoteOff(0, MetronomeChannel, MetronomeNote, 0)));
        }
        events.Add(new TimedUmpEvent(header.GetLength(), Ump.NoteOff(0, MetronomeChannel, MetronomeNote, 0)));
        return events;
    }

    /// <summary>
    /// Metronome click events for [startRelativeTick, endRelativeTick),
    /// re-based to tick 0. One click per beat (time-signature numerator
    /// beats of one denominator-note each); the first beat of each measure
    /// is the accent. Clicks are a short side-stick note (GM 37) on the
    /// dedicated percussion channel 9.
    /// </summary>
    public List<TimedUmpEvent> BuildMetronomeEvents(long startRelativeTick, long endRelativeTick)
    {
        var clicks = new List<TimedUmpEvent>();
        foreach (var (tick, accent) in MetronomeClickTicks(startRelativeTick, endRelativeTick))
        {
            long rel = tick - startRelativeTick;
            int velocity = accent ? MetronomeAccentVelocity : MetronomeVelocity;
            ushort velocity16 = Ump.Scale7To16(Math.Clamp(velocity, 0, 127));
            clicks.Add(new TimedUmpEvent(rel, Ump.NoteOn(0, MetronomeChannel, MetronomeNote, velocity16)));
            clicks.Add(new TimedUmpEvent(rel + MetronomeClickLengthTicks, Ump.NoteOff(0, MetronomeChannel, MetronomeNote, 0)));
        }
        return clicks;
    }

    /// <summary>Absolute-relative click positions in a range: (tick, isDownBeat).
    /// Used by BuildMetronomeEvents to merge clicks into the played stream.</summary>
    public List<(long Tick, bool Accent)> MetronomeClickTicks(long startRelativeTick, long endRelativeTick)
    {
        var result = new List<(long, bool)>();
        long origin = OriginTick;
        foreach (var header in _song.MeasureHeaders)
        {
            long measureStartRel = header.Start - origin;
            long beatTicks = header.TimeSignature.Denominator.GetTime();
            for (int beat = 0; beat < header.TimeSignature.Numerator; beat++)
            {
                long tick = measureStartRel + beat * beatTicks;
                if (tick >= startRelativeTick && tick < endRelativeTick)
                    result.Add((tick, beat == 0));
            }
        }
        return result;
    }

    // --- Transport -----------------------------------------------------------------

    /// <summary>Plays from an absolute WRITTEN tick (e.g. the caret position). Returns false when no output is available.</summary>
    public bool PlayFromTick(long absoluteTick)
    {
        RefreshOccurrences();
        // The input is a written tick; the run schedules on the unfolded
        // timeline, so map the start to the first occurrence of the
        // measure containing it (a caret after a repeat section, or in a
        // later ending, starts where that measure actually sounds).
        long writtenStart = Math.Clamp(absoluteTick, OriginTick, OriginTick + Math.Max(0, TotalLengthTicks - 1));
        double tempo = TempoAtMeasure(MeasureNumberAtTick(writtenStart - OriginTick));
        long startRel = UnfoldedRelativeAtWrittenTick(writtenStart);
        return StartRun(startRel, RunEndUnfoldedRelative(), tempo, CountDownEnabled);
    }

    /// <summary>Plays from a measure (1-based) and beat (0-based within it).</summary>
    public bool PlayFromMeasure(int measureNumber, int beatIndex = 0, int trackIndex = 0)
        => PlayFromTick(TickAtBeat(measureNumber, beatIndex, trackIndex));

    /// <summary>Plays from the start (or from the loop start when looping).</summary>
    public bool Play()
    {
        if (LoopEnabled) return PlayFromTick(TickAtMeasure(LoopStartMeasure!.Value));
        return PlayFromTick(OriginTick);
    }

    /// <summary>Stops playback entirely and resets the cursor to the song start.
    /// Returns immediately: the run-task wait and the silence burst
    /// complete on a background thread (see StopCurrentRun), so a
    /// stop never blocks the caller. Idempotent — a
    /// second Stop before the next Play is a no-op, so Stop + Dispose
    /// together send exactly one silence burst.</summary>
    public void Stop()
    {
        if (_stopCompleted) { Volatile.Write(ref _currentRelativeTick, 0); return; }
        _stopCompleted = true;
        StopCurrentRun();
        Volatile.Write(ref _currentRelativeTick, 0);
        _runTask = null;
    }

    private int MeasureNumberAtTick(long relativeTick)
    {
        long origin = OriginTick;
        for (int i = 0; i < _song.MeasureHeaders.Count; i++)
        {
            var h = _song.MeasureHeaders[i];
            if (relativeTick < h.Start - origin + h.GetLength()) return i + 1;
        }
        return Math.Max(1, _song.MeasureHeaders.Count);
    }

    // startRelativeTick / endRelativeTick are UNFOLDED-timeline ticks
    // (see the file header); callers translate at the boundary.
    private bool StartRun(long startRelativeTick, long endRelativeTick, double tempoBpm, bool countIn)
    {
        if (!_output.IsAvailable) return false;
        RefreshOccurrences();
        // Stamp the new run's generation BEFORE stopping the old
        // run: the wind-down that stop enqueues carries the new
        // generation (it is this run's own pre-silence and must
        // land), while every older burst still in flight is now
        // superseded and will abort at its next word instead of
        // landing inside this run.
        long myGeneration;
        {
            var wd0 = MyWindDown;
            lock (wd0.Sync) myGeneration = ++wd0.RunGeneration;
        }
        StopCurrentRun();
        _stopCompleted = false;
        LastRunError = null;
        Volatile.Write(ref _passStartRelativeTick, startRelativeTick);
        _endRelativeTick = Math.Max(startRelativeTick, endRelativeTick);
        Volatile.Write(ref _currentRelativeTick, startRelativeTick);
        _runTempoBpm = tempoBpm;
        _rebuildRequested = false;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        // Captured, not read back later: a subsequent Stop enqueues a
        // NEW wind-down that waits for THIS run, and awaiting that one
        // here would wait on ourselves.
        var windDownBefore = WindDownTail();
        _runTask = Task.Run(async () =>
        {
            // Never send over the previous run's wind-down: its
            // silence burst must land before this run's first note,
            // or it would cut the new run's opening (the wind-down
            // itself runs off the UI thread — see StopCurrentRun).
            // The await is BOUNDED: burst
            // sends are bounded too, so the tail should always finish
            // quickly — but a wedged wind-down must never wedge every
            // later Play for the life of the process.
            try { await windDownBefore.WaitAsync(WindDownAwaitTimeout).ConfigureAwait(false); }
            catch { /* timed out or faulted: proceed — the burst is best effort by design */ }
            // A previous burst that had to skip a word left silence
            // owed on this output: re-send it now, during setup,
            // before this run's first note. The flag
            // clears only when the burst lands in full. A burst
            // still IN FLIGHT when the bounded await expired counts
            // the same: it has been
            // superseded by this run's generation stamp and aborts
            // at its next word, so the silence it was carrying is
            // owed here — this setup re-send is what guarantees it
            // lands before the first note, by construction rather
            // than by timing.
            bool silenceNeeded;
            {
                var wd = MyWindDown;
                lock (wd.Sync) silenceNeeded = wd.SilenceOwed || wd.PendingBursts > 0;
            }
            if (silenceNeeded)
            {
                var result = SendSilenceBurst(() => IsSuperseded(myGeneration));
                var wd = MyWindDown;
                lock (wd.Sync) { if (result == BurstResult.Landed) wd.SilenceOwed = false; }
            }
            try
            {
                // First pass starts at the caret (the run's start tick); every
                // loop iteration after that restarts at the loop-start measure,
                // so a loop always repeats the full range rather than the
                // caret-to-end tail.
                long passStart = startRelativeTick;
                long loopRestart = LoopEnabled
                    ? UnfoldedRelativeAtWrittenTick(TickAtMeasure(LoopStartMeasure!.Value))
                    : startRelativeTick;
                bool firstPass = true;
                while (!token.IsCancellationRequested)
                {
                    _rebuildRequested = false;
                    double tempo = TempoBpmOverride ?? _runTempoBpm;

                    // Count-in: one measure of clicks before the FIRST
                    // pass only, cursor parked at the run start.
                    if (firstPass && countIn)
                        await PlayCountInAsync(passStart, tempo, token).ConfigureAwait(false);
                    firstPass = false;
                    if (token.IsCancellationRequested) break;
                    // A setting changed during the count-in: the first
                    // pass below is built with the new values anyway.
                    _rebuildRequested = false;

                    Volatile.Write(ref _passStartRelativeTick, passStart);
                    var events = BuildEventsForRange(passStart, _endRelativeTick);
                    bool rebuilt = false;
                    using (var passCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        _passCts = passCts;
                        var playback = new MidiPlayback(_output, events, tempo, (int)Duration.QuarterTime);
                        _playback = playback;
                        playback.PositionChanged += OnPlaybackPosition;
                        try
                        {
                            // MidiPlayback.PlayAsync swallows cancellation
                            // (it all-notes-offs and returns), so a rebuild
                            // is detected via _rebuildRequested, not via an
                            // exception.
                            await playback.PlayAsync(passCts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            playback.PositionChanged -= OnPlaybackPosition;
                            playback.Dispose();
                            if (_playback == playback) _playback = null;
                            if (_passCts == passCts) _passCts = null;
                        }
                        rebuilt = _rebuildRequested && !token.IsCancellationRequested;
                    }
                    if (token.IsCancellationRequested) break;
                    if (rebuilt)
                    {
                        // Metronome / tempo override changed mid-run:
                        // rebuild from the current playback position with
                        // the new setting baked in.
                        passStart = Volatile.Read(ref _currentRelativeTick);
                        continue;
                    }
                    // Loop: restart the same range until stopped. When not
                    // looping, one pass is the whole run.
                    if (!LoopEnabled) break;
                    passStart = loopRestart;
                    Volatile.Write(ref _currentRelativeTick, loopRestart);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal stop path.
            }
            catch (Exception ex)
            {
                // A send failed mid-run (device unplugged, driver
                // died): remember it so the UI can say "Playback
                // stopped: ..." instead of "Finished.".
                LastRunError = ex;
            }
        }, token);
        return true;
    }

    /// <summary>
    /// Plays the count-in measure (clicks from
    /// <see cref="BuildCountInEvents"/>) at the run tempo. The playback
    /// cursor is parked at the run start for the whole count-in (one
    /// PositionChanged at the start, then nothing until the music's own
    /// events arrive).
    /// </summary>
    private async Task PlayCountInAsync(long startRelativeTick, double tempo, CancellationToken token)
    {
        // startRelativeTick is the run's UNFOLDED start; the count-in is
        // built from, and the parked cursor reported in, WRITTEN ticks —
        // the measure the listener is about to hear first.
        long writtenStart = WrittenTickAtUnfoldedRelative(startRelativeTick);
        long writtenStartRelative = writtenStart - OriginTick;
        var events = BuildCountInEvents(writtenStartRelative);
        if (events.Count == 0) return;
        PositionChanged?.Invoke(this, writtenStart);
        var playback = new MidiPlayback(_output, events, tempo, (int)Duration.QuarterTime);
        try { await playback.PlayAsync(token).ConfigureAwait(false); }
        finally
        {
            playback.Dispose();
        }
    }

    /// <summary>How long a stop waits for the run task to finish
    /// before the silence burst is sent anyway. The wind-down is
    /// normally a few milliseconds (the pass delay is cancelled, and
    /// the cleanup is a handful of note-off sends); the bound exists
    /// so a wedged run can never hang a stop — past it, the burst is
    /// best effort, exactly as it was before the wait was added.</summary>
    private static readonly TimeSpan RunStopWaitTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a new run waits for the previous wind-down
    /// before starting anyway. Burst sends are individually bounded
    /// and the whole burst has a deadline, so the tail normally
    /// completes in well under this; the bound exists so a wind-down
    /// wedged by something unforeseen can never wedge every later
    /// Play.</summary>
    private static readonly TimeSpan WindDownAwaitTimeout = TimeSpan.FromSeconds(3);

    private void StopCurrentRun()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* already torn down */ }
        try { _passCts?.Cancel(); } catch (ObjectDisposedException) { /* already torn down */ }
        _playback?.Stop();
        var runTask = _runTask;
        var cts = _cts;
        _cts = null;
        // The wait for the run to end and the silence burst that
        // follows it run on a pool thread, NOT on the caller: Stop is
        // invoked from the UI thread (Stop button, Space, window
        // close, every song load) and used to block it for up to
        // RunStopWaitTimeout. The wind-down is enqueued
        // on the SESSION sequencer for this output (see the sequencer
        // note at the field declarations): wind-downs for one output
        // run strictly in order across every service that used it,
        // and a new run awaits the tail before its first send (see
        // StartRun). Every burst send is bounded (SendSilenceBurst),
        // so even this thread can never block indefinitely on a
        // wedged output.
        var wd = MyWindDown;
        lock (wd.Sync)
        {
            var previous = wd.Tail;
            // The generation this wind-down belongs to: a run start
            // after this point supersedes its burst.
            long generation = wd.RunGeneration;
            wd.PendingBursts++;
            wd.Tail = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); } catch { /* never faults by construction */ }
                try
                {
                    if (runTask != null && !runTask.IsCompleted)
                    {
                        try { runTask.Wait(RunStopWaitTimeout); }
                        catch (AggregateException) { /* a faulted run is still a finished run; see LastRunError */ }
                    }
                    var result = SendSilenceBurst(() => IsSuperseded(generation));
                    if (result != BurstResult.Landed)
                    {
                        // A skipped OR superseded burst is not
                        // final: the silence is owed, and the next
                        // run re-sends it during its setup.
                        lock (wd.Sync) wd.SilenceOwed = true;
                    }
                }
                catch { /* a wind-down must never fault: StartRun awaits it */ }
                finally
                {
                    lock (wd.Sync) wd.PendingBursts--;
                    try { cts?.Dispose(); } catch { /* already disposed */ }
                }
            });
        }
    }

    /// <summary>True when a newer run has started on this output
    /// since <paramref name="generation"/> was stamped: a burst
    /// carrying that generation must stop sending at once, because
    /// its silence now belongs to the newer run's setup, not to the
    /// air.</summary>
    private bool IsSuperseded(long generation)
    {
        var wd = MyWindDown;
        lock (wd.Sync) return wd.RunGeneration != generation;
    }

    /// <summary>Per-word bound for one burst send: long enough for a
    /// healthy transport's lock to free, short enough that 48 words
    /// of skips stay inside the burst deadline.</summary>
    private const int StopWordTimeoutMs = 100;

    /// <summary>Overall deadline for one silence burst. A transport
    /// that keeps timing out stops consuming stop time here; the
    /// undelivered remainder is owed (see SilenceOwed) and retried at
    /// the next run's setup.</summary>
    private const int SilenceBurstDeadlineMs = 1500;

    /// <summary>
    /// The stop burst: All Sound Off (CC 120) and All Notes Off
    /// (CC 123) on all 16 channels, then the pitch bend centred on
    /// every channel. This is the stop path's own guarantee —
    /// MidiPlayback's all-notes-off only runs when its background
    /// task notices cancellation and only covers the notes that one
    /// instance tracked, so on an app close (the process is about to
    /// exit) or across slice/pass boundaries it may never fire,
    /// leaving notes ringing in the synth; a run stopped mid-bend
    /// would likewise leave its channels bent for the next run. The
    /// controller burst needs no tracking and takes effect the moment
    /// it is sent. All 16 channels: the service does not track which
    /// channels the run used, and silencing/centring an unused
    /// channel is harmless. Only called on real stops, run
    /// replacements and the owed-silence re-send at a run's setup —
    /// loop passes and mid-run rebuilds never come through here, so a
    /// note tied over a loop point is not cut.
    ///
    /// Every word goes through the bounded
    /// <see cref="IMidiOut.TrySendUmp"/> (the
    /// earlier code bounded only the built-in synth, so a non-synth
    /// output whose send lock was held by a wedged send blocked the
    /// wind-down chain forever). Returns Landed when every word was
    /// delivered, Skipped when at least one was refused (the caller
    /// records the debt in SilenceOwed), and Aborted when
    /// <paramref name="shouldAbort"/> stopped the burst early
    /// because a newer run superseded it (also owed — the newer
    /// run's setup re-sends it). An unavailable output
    /// counts as landed: nothing can be ringing through an output
    /// that cannot be sent to, and the old code skipped the burst
    /// then too.
    /// </summary>
    private BurstResult SendSilenceBurst(Func<bool>? shouldAbort = null)
    {
        if (!_output.IsAvailable) return BurstResult.Landed;
        var clock = Stopwatch.StartNew();
        bool allSent = true;
        for (int channel = 0; channel < 16; channel++)
        {
            if (!SendStopWord(Ump.ControlChange(0, channel, 120, 0), clock, shouldAbort, ref allSent))
                return BurstResult.Aborted;
            if (!SendStopWord(Ump.ControlChange(0, channel, 123, 0), clock, shouldAbort, ref allSent))
                return BurstResult.Aborted;
        }
        for (int channel = 0; channel < 16; channel++)
            if (!SendStopWord(Ump.PitchBend(0, channel, Ump.PitchBendCentre32), clock, shouldAbort, ref allSent))
                return BurstResult.Aborted;
        return allSent ? BurstResult.Landed : BurstResult.Skipped;
    }

    /// <summary>One word of the stop burst, bounded both per word and
    /// by the burst's overall deadline. Returns false only when the
    /// burst must abort (superseded); a refused word records itself
    /// in <paramref name="allSent"/> and the burst continues.</summary>
    private bool SendStopWord(uint[] words, Stopwatch burstClock, Func<bool>? shouldAbort, ref bool allSent)
    {
        if (shouldAbort != null && shouldAbort()) return false;
        long remaining = SilenceBurstDeadlineMs - burstClock.ElapsedMilliseconds;
        if (remaining <= 0) { allSent = false; return true; }
        int timeout = (int)Math.Min(StopWordTimeoutMs, remaining);
        bool sent;
        try { sent = _output.TrySendUmp(words, timeout); }
        catch { sent = false; }
        if (!sent) allSent = false;
        return true;
    }

    private void OnPlaybackPosition(object? sender, long relativeTickInSlice)
    {
        // Slice ticks are relative to the CURRENT pass's start, which is
        // the run start on the first pass but the loop start (or the
        // rebuild position) on later passes.
        long absoluteRelative = Volatile.Read(ref _passStartRelativeTick) + relativeTickInSlice;
        Volatile.Write(ref _currentRelativeTick, absoluteRelative);
        // Report on the WRITTEN timeline: the staff cursor must sit in
        // the measure actually sounding, which during a repeat is an
        // earlier written measure than the unfolded tick suggests.
        PositionChanged?.Invoke(this, WrittenTickAtUnfoldedRelative(absoluteRelative));
    }

    /// <summary>Order rank of a UMP packet at one tick, matching
    /// SongToMidi's render order: setup (bend-range RPN / CC / program
    /// change) first, then Note Off, then channel pitch bend, then Note
    /// On, then anything else.</summary>
    private static int RankOf(uint word0)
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
