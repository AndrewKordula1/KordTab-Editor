// KordTab Editor — Guitar Pro export, GP3/GP4/GP5.
//
// C# translation of the Guitar Pro writers in
// (c) TuxGuitar authors, GNU Lesser General Public License v2.1 (LGPL-2.1).
// C# translation by Andrew Kordula, 2026.
//
// Deliberate deviations from the reference writers (all where the
// reference writer disagrees with its own reader, i.e. where following
// the writer would produce a file KordTab cannot read back):
//   * GP4 measure headers: the alternate-ending byte is written BEFORE the
//     marker, matching the reference reader (and KordTab's
//     Gp4Reader). The reference GP4 writer writes the marker first, which
//     corrupts any measure carrying both a marker and an alternate ending.
//   * GP4/GP5 makeChannels: the reference GP4/GP5 writers set the balance of
//     gm-channel-1 twice and never set gm-channel-2's balance (an obvious
//     copy/paste typo; GP3 sets both). KordTab sets both, as GP3 does.
//   * Trill / tremolo-picking writers: the reference writers write no period
//     byte when the duration is not 16th/32nd/64th (eighth for tremolo
//     picking), which would shift every following byte. KordTab writes the
//     16th (1) period as a safe default in that case.
//   * Voice joiner (GP3/GP4): the reference removes beats whose voice 0 is
//     "empty". In KordTab a note-less beat IS a rest beat (there is no
//     distinct empty voice state), so rests are kept and only the
//     voice-1 merge and duration repair are applied.
//   * GP5 voices: a voice is written when it has notes, or when it is
//     voice 0 of a rest beat. A note-less voice 1 is never written (it is
//     just an unused voice); a rest beat is written as a voice-0 rest
//     (beat type 0x02), so its timing survives. Truly-empty filler beats
//     keep beat type 0x00.
//   * Durations that must fit a gap (voice-joiner repair) use the largest
//     fitting duration instead of the nearest match, so
//     a repaired duration never overshoots the next beat.
//
// Known lossy spots (the reference behaviour, kept as-is):
//   * GP3: no chords, no alternate endings, no lyrics; triplet feel is
//     song-wide (from the first header); tremolo-bar collapses to a
//     single-dip shape (value 100); non-natural harmonics collapse to
//     artificial.
//   * GP3/GP4: per-measure triplet feel collapses to the first header's
//     value; alternate endings are written as the raw bitmask, which the
//     reader interprets as a count — only endings 1,2,3,... in sequence
//     from 1 round-trip (e.g. ending 2 alone comes back as endings 1+2).
//   * All versions: mixer chorus/reverb/phaser/tremolo are not written
//     (makeChannels only copies program/volume/balance); track offset is
//     clamped to 0..12 in GP3/GP4; a note with both bend and hammer (or
//     slide) cannot exist in the model, so nothing is lost there.
// * Songs are exported with 4-7 strings per track (rule);
//     notes on strings outside that range are dropped.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>Guitar Pro 3 export (.gp3). Read delegates to the GP importer (auto-detect).</summary>
public sealed class Gp3ExportFormat : ITabFileFormat
{
    public string Name => "Guitar Pro 3";
    public string[] Extensions => new[] { "gp3" };
    public Song Read(Stream input) => GuitarProReader.Read(input);
    public void Write(Song song, Stream output) => GuitarProExport.WriteGp3(song, output);
}

/// <summary>Guitar Pro 4 export (.gp4). Read delegates to the GP importer (auto-detect).</summary>
public sealed class Gp4ExportFormat : ITabFileFormat
{
    public string Name => "Guitar Pro 4";
    public string[] Extensions => new[] { "gp4" };
    public Song Read(Stream input) => GuitarProReader.Read(input);
    public void Write(Song song, Stream output) => GuitarProExport.WriteGp4(song, output);
}

/// <summary>Guitar Pro 5 export (.gp5). Read delegates to the GP importer (auto-detect).</summary>
public sealed class Gp5ExportFormat : ITabFileFormat
{
    public string Name => "Guitar Pro 5";
    public string[] Extensions => new[] { "gp5" };
    public Song Read(Stream input) => GuitarProReader.Read(input);
    public void Write(Song song, Stream output) => GuitarProExport.WriteGp5(song, output);
}

/// <summary>Entry points for Guitar Pro export.</summary>
public static class GuitarProExport
{
    public static void WriteGp3(Song song, Stream output) => new Gp3Writer(output).WriteSong(song);
    public static void WriteGp4(Song song, Stream output) => new Gp4Writer(output).WriteSong(song);
    public static void WriteGp5(Song song, Stream output) => new Gp5Writer(output).WriteSong(song);

    /// <summary>What saving <paramref name="song"/> as Guitar Pro
    /// <paramref name="version"/> (3, 4 or 5) would lose or degrade —
    /// the "known lossy spots" from this file's header, evaluated
    /// against the actual song so the user is only warned about losses
    /// that apply to their music. Empty when the save is lossless. The
    /// save path shows this list before writing and does not mark the
    /// song clean after a lossy save.</summary>
    public static List<string> AnalyzeLosses(Song song, int version)
    {
        var losses = new List<string>();
        bool hasChords = false, hasLyrics = false, hasTremoloBar = false, hasNonNaturalHarmonic = false;
        bool hasHighStringNotes = false;
        int firstFeel = song.MeasureHeaders.Count > 0 ? song.MeasureHeaders[0].TripletFeel : MeasureHeader.TripletFeelNone;
        bool feelsDiffer = false, hasEndings = false, endingsRoundTripClean = true;
        foreach (var header in song.MeasureHeaders)
        {
            if (header.TripletFeel != firstFeel) feelsDiffer = true;
            if (header.RepeatAlternative != 0)
            {
                hasEndings = true;
                int mask = header.RepeatAlternative;
                // Only 1, 1+2, 1+2+3, ... (a solid prefix of bits)
                // round-trips through the reader's count reading.
                if ((mask & (mask + 1)) != 0) endingsRoundTripClean = false;
            }
        }
        foreach (var track in song.Tracks)
        {
            if (!string.IsNullOrEmpty(track.Lyrics?.Lyrics)) hasLyrics = true;
            if (track.Offset < 0 || track.Offset > 12) { /* handled below for GP3/GP4 */ }
            foreach (var measure in track.Measures)
                foreach (var beat in measure.Beats)
                {
                    if (beat.Chord != null) hasChords = true;
                    foreach (var voice in beat.Voices)
                        foreach (var note in voice.Notes)
                        {
                            if (note.String > 7) hasHighStringNotes = true;
                            if (note.Effect.TremoloBar != null) hasTremoloBar = true;
                            if (note.Effect.Harmonic != null && note.Effect.Harmonic.Type != EffectHarmonic.TypeNatural)
                                hasNonNaturalHarmonic = true;
                        }
                }
        }
        bool hasMixerEffects = false, hasClampedOffset = false;
        foreach (var channel in song.Channels)
            if (channel.Chorus != 0 || channel.Reverb != 0 || channel.Phaser != 0 || channel.Tremolo != 0)
                hasMixerEffects = true;
        foreach (var track in song.Tracks)
            if (track.Offset < 0 || track.Offset > 12) hasClampedOffset = true;

        // --- Further loss paths, re-derived from the writer code.
        // A save→reimport comparison is the ground truth for this
        // list: every loss it shows must be named here, and nothing
        // named here may actually survive the round trip.
        bool hasDoubleDotted = false, hasOffGridVelocity = false, hasOffGridGrace = false;
        bool hasTrillLoss = false, hasTremPickLoss = false, hasGp3BeatFxSplit = false;
        bool hasLongChordName = false, hasBeatVelocity = false, hasAltEnharmonic = false;
        bool hasPickStroke = false, hasStrokeValueLoss = false;
        bool hasTempoNotation = false, hasLineBreak = false;
        foreach (var header in song.MeasureHeaders)
        {
            if (header.Tempo.Base != Duration.Quarter || header.Tempo.Dotted) hasTempoNotation = true;
            if (header.LineBreak) hasLineBreak = true;
        }
        bool hasDateOrTranscriber = !string.IsNullOrEmpty(song.Date) || !string.IsNullOrEmpty(song.Transcriber);
        bool hasMaxFret = false, hasNotationTranspose = false;
        foreach (var track in song.Tracks)
        {
            if (track.MaxFret != Track.DefaultMaxFret) hasMaxFret = true;
            if (track.NotationTranspose != null) hasNotationTranspose = true;
            foreach (var measure in track.Measures)
                foreach (var beat in measure.Beats)
                {
                    if (beat.Velocity != Velocities.Default) hasBeatVelocity = true;
                    if (beat.PickStroke.Direction != PickStroke.None) hasPickStroke = true;
                    if (beat.Stroke.Direction != Stroke.None
                        && beat.Stroke.Value is not (Duration.SixtyFourth or Duration.ThirtySecond
                            or Duration.Sixteenth or Duration.Eighth or Duration.Quarter))
                        hasStrokeValueLoss = true;
                    if (beat.Chord != null && Encoding.UTF8.GetByteCount(beat.Chord.Name) > 21)
                        hasLongChordName = true;
                    foreach (var voice in beat.Voices)
                    {
                        if (voice.Duration.DoubleDotted && (voice.Notes.Count > 0 || !voice.IsEmpty))
                            hasDoubleDotted = true;
                        foreach (var note in voice.Notes)
                        {
                            if (!VelocitySurvives(note.Velocity)) hasOffGridVelocity = true;
                            if (note.AltEnharmonic) hasAltEnharmonic = true;
                            var e = note.Effect;
                            if (e.Grace != null && !GraceVelocitySurvives(e.Grace.Dynamic)) hasOffGridGrace = true;
                            if (e.Trill != null && EffectDurationLost(e.Trill.Duration,
                                    Duration.Sixteenth, Duration.ThirtySecond, Duration.SixtyFourth))
                                hasTrillLoss = true;
                            if (e.TremoloPicking != null && EffectDurationLost(e.TremoloPicking.Duration,
                                    Duration.Eighth, Duration.Sixteenth, Duration.ThirtySecond))
                                hasTremPickLoss = true;
                        }
                    }
                    // GP3 takes a beat's effects from its first note
                    // only (the joined voice 0); a beat whose notes
                    // disagree on a beat-level effect changes on
                    // round trip — the dissenting notes lose the
                    // effect, or the agreeing ones gain it.
                    if (version == 3 && beat.Voices[0].Notes.Count + beat.Voices[1].Notes.Count >= 2)
                    {
                        var notes = new List<Note>(beat.Voices[0].Notes);
                        notes.AddRange(beat.Voices[1].Notes);
                        var first = notes[0].Effect;
                        for (int ni = 1; ni < notes.Count; ni++)
                        {
                            var e = notes[ni].Effect;
                            if (e.Vibrato != first.Vibrato || e.FadeIn != first.FadeIn
                                || e.Tapping != first.Tapping || e.Slapping != first.Slapping
                                || e.Popping != first.Popping || e.IsTremoloBar != first.IsTremoloBar
                                || HarmonicCategory(e) != HarmonicCategory(first))
                            {
                                hasGp3BeatFxSplit = true;
                                break;
                            }
                        }
                    }
                }
        }

        // --- Losses a save→reimport diff proves real. Each condition
        // is written from the corresponding writer code, so the dialog
        // list stays honest: zero misses, zero false positives.
        bool hasSixteenthFeel = false;
        foreach (var header in song.MeasureHeaders)
            if (header.TripletFeel == MeasureHeader.TripletFeelSixteenth) hasSixteenthFeel = true;
        bool hasGp3NoteEffects = false, hasHeavyAccent = false, hasVoice1Notes = false;
        bool hasChordHighFrets = false, hasGraceOnBeat = false, hasHarmonicData = false;
        bool hasArtificialHarmonicData = false;
        int lyricTrackCount = 0;
        bool keySignaturesDiffer = false, tuningLoss = false, stringCountChange = false;
        bool hasLongTrackName = false;
        for (int ti = 0; ti < song.Tracks.Count; ti++)
        {
            var track = song.Tracks[ti];
            if (!string.IsNullOrEmpty(track.Lyrics?.Lyrics)) lyricTrackCount++;
            // The writers truncate the name at 40 BYTES of UTF-8
            // (WriteStringByte), not 40 characters — a 25-character
            // name of 2-byte characters is 50 bytes and loses its
            // tail.
            if (track.Name != null && Encoding.UTF8.GetByteCount(track.Name) > 40) hasLongTrackName = true;
            if (track.StringCount < 4 || track.StringCount > 7)
            {
                stringCountChange = true;
                // Outside 4–7 strings the writer rebuilds the tuning
                // from defaults and overlays only strings 4–7, so a
                // custom tuning on strings 1–3 is replaced.
                // (Percussion tracks get zeroed tunings from the
                // writer either way — their string values are drum
                // mappings, not a tuning to lose.)
                if (!track.IsPercussion())
                {
                    int writableCount = Math.Min(7, Math.Max(4, track.StringCount));
                    var defaults = CreateDefaultStringValues(writableCount);
                    foreach (var s in track.Strings)
                        if (s.Number >= 1 && s.Number <= 3 && s.Number <= writableCount
                            && defaults.TryGetValue(s.Number, out int dv) && s.Value != dv)
                            tuningLoss = true;
                }
            }
            for (int mi = 0; mi < track.Measures.Count; mi++)
            {
                var measure = track.Measures[mi];
                if (ti > 0 && mi < song.Tracks[0].Measures.Count
                    && measure.KeySignature != song.Tracks[0].Measures[mi].KeySignature)
                    keySignaturesDiffer = true;
                foreach (var beat in measure.Beats)
                {
                    if (beat.Voices.Length > 1 && beat.Voices[1].Notes.Count > 0) hasVoice1Notes = true;
                    if (beat.Chord != null)
                        foreach (var f in beat.Chord.Strings)
                            if (f >= 0 && f - beat.Chord.FirstFret >= 5) hasChordHighFrets = true;
                    foreach (var voice in beat.Voices)
                        foreach (var note in voice.Notes)
                        {
                            var e = note.Effect;
                            if (e.PalmMute || e.Staccato || e.AccentuatedNote || e.HeavyAccentuatedNote
                                || e.IsTrill || e.IsTremoloPicking)
                                hasGp3NoteEffects = true;
                            if (e.HeavyAccentuatedNote) hasHeavyAccent = true;
                            if (e.Grace != null && e.Grace.OnBeat) hasGraceOnBeat = true;
                            if (e.Harmonic != null && e.Harmonic.Data != 0)
                            {
                                hasHarmonicData = true;
                                if (e.Harmonic.Type == EffectHarmonic.TypeArtificial)
                                    hasArtificialHarmonicData = true;
                            }
                        }
                }
            }
        }

        if (hasHighStringNotes)
            losses.Add("notes on strings above the 7th (GP files hold 4–7 strings per track)");
        if (version == 3)
        {
            if (hasChords) losses.Add("chord diagrams (GP3 does not store them)");
            if (hasEndings) losses.Add("alternate endings (GP3 does not store them)");
            if (hasLyrics) losses.Add("lyrics (GP3 does not store them)");
            if (hasTremoloBar) losses.Add("tremolo-bar shapes (they collapse to a single dip)");
            if (hasNonNaturalHarmonic) losses.Add("non-natural harmonics (they collapse to artificial harmonics)");
            if (hasGp3NoteEffects)
                losses.Add("palm mute / staccato / accent / trill / tremolo-picking effects (GP3 does not store them)");
        }
        if (version is 3 or 4)
        {
            if (feelsDiffer) losses.Add("per-measure triplet feel (only the first measure's feel is kept)");
            if (hasSixteenthFeel)
                losses.Add("16th-note triplet feel (GP3/GP4 store only the eighth-note feel; it comes back as none)");
            if (hasEndings && !endingsRoundTripClean)
                losses.Add("alternate endings that don't start at ending 1 (they come back as a different set)");
            if (hasClampedOffset) losses.Add("track offsets outside 0–12 (clamped)");
            if (hasVoice1Notes)
                losses.Add("second-voice notes (GP3/GP4 merge voice 2 into voice 1, changing durations and ties)");
            if (hasGraceOnBeat)
                losses.Add("on-beat grace notes (GP3/GP4 store grace notes before the beat only)");
        }
        if (version == 4)
        {
            if (hasHeavyAccent)
                losses.Add("heavy accents (GP4 does not store them)");
            if (hasHarmonicData)
                losses.Add("harmonic data (GP4 stores the harmonic type only; tapped/artificial data is lost)");
        }
        if (version == 5 && hasArtificialHarmonicData)
            losses.Add("artificial-harmonic data (GP5 stores a fixed pitch/octave; the data value is lost)");
        if (version is 4 or 5)
        {
            if (lyricTrackCount > 1)
                losses.Add("lyrics on more than one track (GP4/GP5 store a single track's lyrics)");
            if (hasChordHighFrets)
                losses.Add("chord-diagram frets more than 4 above the first fret (written as muted)");
        }
        if (keySignaturesDiffer)
            losses.Add("per-track key signatures (only the first track's are written)");
        if (stringCountChange)
            losses.Add("tracks with fewer than 4 or more than 7 strings (the string count changes)");
        if (tuningLoss)
            losses.Add("custom tunings on strings 1–3 of tracks outside 4–7 strings (replaced by defaults)");
        if (hasLongTrackName)
            losses.Add("track names longer than 40 bytes (truncated)");
        if (hasMixerEffects)
            losses.Add("mixer chorus/reverb/phaser/tremolo settings (never written to GP files)");
        // Further losses (see the conditions above).
        if (hasDoubleDotted)
            losses.Add("double-dotted durations (GP files store only a single dot; they come back single-dotted)");
        if (hasOffGridVelocity)
            losses.Add("note velocities outside the eight Guitar Pro dynamic levels (they are quantized to a level)");
        if (hasOffGridGrace)
            losses.Add("grace-note velocities outside the eight Guitar Pro dynamic levels (they are quantized to a level)");
        if (hasBeatVelocity)
            losses.Add("beat velocities (GP files store velocities per note; a beat's own velocity is lost)");
        if (hasDateOrTranscriber)
            losses.Add("the song's date and transcriber (GP files written here do not store them)");
        if (hasMaxFret)
            losses.Add("track max-fret values (GP export writes a fixed fret count; a custom max fret is not read back)");
        if (hasTempoNotation)
            losses.Add("tempos with a non-quarter note base or a dot (the BPM is kept; the notation becomes a plain quarter-note tempo)");
        if (hasAltEnharmonic)
            losses.Add("notes with an alternate enharmonic spelling (not stored in GP files)");
        if (hasNotationTranspose)
            losses.Add("track notation transposition (binary GP files have no field for it; the notation falls back to sounding pitch)");
        if (hasLineBreak)
            losses.Add("measure line breaks (not stored in GP files)");
        if (hasStrokeValueLoss)
            losses.Add("stroke speeds outside a 64th-to-quarter value (coerced to a 64th)");
        if (version == 3)
        {
            if (hasGp3BeatFxSplit)
                losses.Add("beat effects that differ between the notes of a beat (GP3 takes a beat's effects from its first note only)");
            if (hasPickStroke)
                losses.Add("pick strokes (GP3 does not store them)");
        }
        if (version is 4 or 5)
        {
            if (hasTrillLoss)
                losses.Add("trill periods that are not a 16th, 32nd or 64th, and dotted trill periods (coerced to a plain 16th)");
            if (hasTremPickLoss)
                losses.Add("tremolo-picking periods that are not an 8th, 16th or 32nd (coerced to an 8th)");
            if (hasLongChordName)
                losses.Add("chord names longer than 21 bytes (truncated)");
        }
        return losses;
    }

    /// <summary>True when a note velocity round-trips through the GP
    /// writers/readers unchanged. Mirrors the writer's
    /// <c>VelocityIndex</c> (which truncates toward the grid) and the
    /// reader's <c>GpVelocity</c>, including the byte the index is
    /// written as and the signed byte the note readers read back:
    /// only the eight dynamic levels (15, 31, …, 127) survive.
    /// </summary>
    private static bool VelocitySurvives(int velocity)
    {
        int index = (sbyte)(byte)(((velocity - Velocities.MinVelocity) / Velocities.VelocityIncrement) + 1);
        return Velocities.MinVelocity + Velocities.VelocityIncrement * index - Velocities.VelocityIncrement == velocity;
    }

    /// <summary>Same round-trip test for a grace note's dynamic,
    /// whose reader reads the index as an UNSIGNED byte.
    /// </summary>
    private static bool GraceVelocitySurvives(int dynamic)
    {
        int index = (byte)(((dynamic - Velocities.MinVelocity) / Velocities.VelocityIncrement) + 1);
        return Velocities.MinVelocity + Velocities.VelocityIncrement * index - Velocities.VelocityIncrement == dynamic;
    }

    /// <summary>True when an effect period (trill / tremolo picking)
    /// cannot survive the GP writers: the period byte encodes only
    /// the listed plain duration values — any other value is coerced
    /// to the writer's default, and a dot or a tuplet division has
    /// no encoding at all.</summary>
    private static bool EffectDurationLost(Duration duration, params int[] allowedValues)
        => Array.IndexOf(allowedValues, duration.Value) < 0
            || duration.Dotted || duration.DoubleDotted
            || !duration.Division.IsEqual(DivisionType.Normal);

    /// <summary>Beat-effect harmonic category for the GP3 first-note
    /// comparison: none / natural / non-natural (the GP3 beat-effect
    /// block distinguishes exactly these).</summary>
    private static int HarmonicCategory(NoteEffect effect)
        => effect.Harmonic == null ? 0 : effect.Harmonic.Type == EffectHarmonic.TypeNatural ? 1 : 2;

    /// <summary>The default open-string values
    /// <c>CreateWritableStrings</c> falls back to for a track with
    /// <paramref name="count"/> writable strings, by string number —
    /// the same table the writers use (bass for 4–5 strings, guitar
    /// for 6–7), so AnalyzeLosses can tell a default tuning from a
    /// custom one.</summary>
    private static Dictionary<int, int> CreateDefaultStringValues(int count)
    {
        var values = SongManager.DefaultTuningValues[count >= 6 ? 2 + (count - 6) : count - 4];
        var map = new Dictionary<int, int>();
        for (int i = 0; i < values.Length; i++)
            map[i + 1] = values[i];
        return map;
    }
}

// ---------------------------------------------------------------------------
// GM channel routing (GMChannelRoute / GMChannelRouter /
// GMChannelRouterConfigurator).
// ---------------------------------------------------------------------------

internal sealed class GmChannelRoute
{
    public const int NullValue = -1;
    public int ChannelId { get; }
    public int Channel1 { get; set; } = NullValue;
    public int Channel2 { get; set; } = NullValue;
    public GmChannelRoute(int channelId) { ChannelId = channelId; }
}

internal sealed class GmChannelRouter
{
    public const int MaxChannels = 16;
    public const int PercussionChannel = 9;

    private readonly List<GmChannelRoute> _routes = new();

    public GmChannelRoute? GetRoute(int channelId)
    {
        foreach (var r in _routes)
            if (r.ChannelId == channelId) return r;
        return null;
    }

    public void RemoveRoute(GmChannelRoute route)
    {
        var existing = GetRoute(route.ChannelId);
        if (existing != null) _routes.Remove(existing);
    }

    public void ConfigureRoutes(GmChannelRoute route, bool percussionChannel)
        => ConfigureRoutesRecursively(route, percussionChannel);

    private void ConfigureRoutesRecursively(GmChannelRoute route, bool percussionChannel)
    {
        List<GmChannelRoute>? conflictingRoutes = null;
        RemoveRoute(route);
        if (percussionChannel)
        {
            route.Channel1 = PercussionChannel;
            route.Channel2 = PercussionChannel;
        }
        else
        {
            if (route.Channel1 >= 0)
            {
                if (route.Channel2 < 0) route.Channel2 = route.Channel1;
                conflictingRoutes = FindConflictingRoutes(route);
            }
            else
            {
                var free = GetFreeChannels();
                route.Channel1 = free.Count > 0 ? free[0] : GmChannelRoute.NullValue;
                route.Channel2 = free.Count > 1 ? free[1] : route.Channel1;
            }
        }
        _routes.Add(route);
        if (conflictingRoutes != null)
        {
            foreach (var conflicting in conflictingRoutes)
            {
                conflicting.Channel1 = GmChannelRoute.NullValue;
                conflicting.Channel2 = GmChannelRoute.NullValue;
                ConfigureRoutesRecursively(conflicting, false);
            }
        }
        foreach (var orphan in FindOrphanRoutes())
            if (GetFreeChannels().Count > 0)
                ConfigureRoutesRecursively(orphan, false);
    }

    public List<GmChannelRoute> FindOrphanRoutes()
    {
        var routes = new List<GmChannelRoute>();
        foreach (var r in _routes)
            if (r.Channel1 == GmChannelRoute.NullValue || r.Channel2 == GmChannelRoute.NullValue)
                routes.Add(r);
        return routes;
    }

    public List<GmChannelRoute> FindConflictingRoutes(GmChannelRoute route)
    {
        var routes = new List<GmChannelRoute>();
        foreach (var r in _routes)
        {
            if (r == route) continue;
            if (r.Channel1 == route.Channel1 || r.Channel1 == route.Channel2
                || r.Channel2 == route.Channel1 || r.Channel2 == route.Channel2)
                routes.Add(r);
        }
        return routes;
    }

    public List<int> GetFreeChannels(GmChannelRoute? forRoute = null)
    {
        var free = new List<int>();
        for (int ch = 0; ch < MaxChannels; ch++)
        {
            if (ch == PercussionChannel) continue;
            bool isFree = true;
            foreach (var r in _routes)
            {
                if (forRoute == null || forRoute != r)
                    if (r.Channel1 == ch || r.Channel2 == ch) isFree = false;
            }
            if (isFree) free.Add(ch);
        }
        return free;
    }
}

// ---------------------------------------------------------------------------
// Shared writer base (translation of GTPOutputStream).
// ---------------------------------------------------------------------------

internal abstract class GtpWriter
{
    protected const int GpBendSemitone = 25;
    protected const int GpBendPosition = 60;

    private readonly BinaryWriter _writer;
    private GmChannelRouter _router = new();
    private int[] _keySignatures = Array.Empty<int>();

    protected GtpWriter(Stream output)
    {
        _writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
    }

    // --- Low-level writers (GTPOutputStream) ---
    protected void SkipBytes(int count)
    {
        for (int i = 0; i < count; i++) _writer.Write((byte)0);
    }

    protected void WriteByte(int v) => _writer.Write((byte)v);
    protected void WriteUnsignedByte(int v) => _writer.Write((byte)v);
    protected void WriteBytes(byte[] v) => _writer.Write(v);
    protected void WriteBool(bool v) => _writer.Write((byte)(v ? 1 : 0));
    protected void WriteInt(int v) => _writer.Write(v);

    protected void WriteString(byte[] bytes, int maximumLength)
    {
        int length = maximumLength == 0 || maximumLength > bytes.Length ? bytes.Length : maximumLength;
        _writer.Write(bytes, 0, length);
    }

    protected void WriteStringInteger(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt(bytes.Length);
        WriteString(bytes, 0);
    }

    protected void WriteStringByte(string value, int size)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteByte(size == 0 || size > bytes.Length ? bytes.Length : size);
        WriteString(bytes, size);
        SkipBytes(size - bytes.Length);
    }

    protected void WriteStringByteSizeOfInteger(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt(bytes.Length + 1);
        WriteStringByte(value, bytes.Length);
    }

    protected void Flush() => _writer.Flush();

    // --- Channel routing (GTPOutputStream.configureChannelRouter) ---
    protected void ConfigureChannelRouter(Song song)
    {
        _router = new GmChannelRouter();
        foreach (var channel in song.Channels)
        {
            var route = new GmChannelRoute(channel.ChannelId);
            _router.ConfigureRoutes(route, channel.IsPercussionChannel);
        }
        foreach (var channel in song.Channels)
        {
            int channel1 = GetIntParameter(channel, "gm-channel-1", GmChannelRoute.NullValue);
            int channel2 = GetIntParameter(channel, "gm-channel-2", GmChannelRoute.NullValue);
            if (channel1 >= 0)
            {
                var route = _router.GetRoute(channel.ChannelId) ?? new GmChannelRoute(channel.ChannelId);
                route.Channel1 = channel1;
                route.Channel2 = channel2;
                _router.ConfigureRoutes(route, channel.IsPercussionChannel);
            }
        }
    }

    private static int GetIntParameter(Channel channel, string key, int nullValue)
    {
        string? value = channel.GetParameter(key);
        return value != null && int.TryParse(value, out int parsed) ? parsed : nullValue;
    }

    protected GmChannelRoute GetChannelRoute(int channelId)
    {
        var route = _router.GetRoute(channelId);
        if (route == null || route.Channel1 < 0 || route.Channel2 < 0)
        {
            int defaultChannel = route != null && route.Channel1 >= 0 ? route.Channel1 : 15;
            route = new GmChannelRoute(channelId) { Channel1 = defaultChannel, Channel2 = defaultChannel };
        }
        return route;
    }

    protected static bool IsPercussionChannel(Song song, int channelId)
    {
        foreach (var channel in song.Channels)
            if (channel.ChannelId == channelId) return channel.IsPercussionChannel;
        return false;
    }

    // --- Key signatures (GTPOutputStream.makeKeySignatures) ---
    protected void MakeKeySignatures(Song song)
    {
        _keySignatures = new int[song.MeasureHeaders.Count];
        if (song.Tracks.Count > 0)
        {
            var track = song.Tracks[0];
            for (int i = 0; i < track.Measures.Count && i < _keySignatures.Length; i++)
                _keySignatures[i] = track.Measures[i].KeySignature;
        }
    }

    protected sbyte TranslateKeySignature(int index)
    {
        int keySignature = index < _keySignatures.Length ? _keySignatures[index] : 0;
        if (keySignature > 7) return (sbyte)(7 - keySignature);
        return (sbyte)keySignature;
    }

    protected bool IsNewKeySignature(int index)
    {
        if (index == 0) return true;
        return _keySignatures[index] != _keySignatures[index - 1];
    }

    // --- Writable strings (GTPOutputStream.createWritableStrings) ---
    protected List<TrackString> CreateWritableStrings(Track track)
    {
        int count = track.StringCount;
        if (count >= 4 && count <= 7) return track.Strings;
        int writableCount = Math.Min(7, Math.Max(4, count));
        var writable = CreateDefaultStrings(track, writableCount);
        foreach (var s in track.Strings)
        {
            if (s.Number >= 4 && s.Number <= 7)
                foreach (var w in writable)
                    if (w.Number == s.Number) w.Value = s.Value;
        }
        return writable;
    }

    private List<TrackString> CreateDefaultStrings(Track track, int count)
    {
        var list = new List<TrackString>();
        int[]? values = null;
        if (!IsPercussionChannel(track.Song!, track.ChannelId))
        {
            foreach (var tuning in SongManager.DefaultTuningValues)
                if (tuning.Length == count) { values = tuning; break; }
        }
        for (int i = 1; i <= count; i++)
            list.Add(new TrackString { Number = i, Value = values != null ? values[i - 1] : 0 });
        return list;
    }

    // --- Channels (GP*OutputStream.makeChannels) ---
    protected Channel[] MakeChannels(Song song)
    {
        var channels = new Channel[64];
        for (int i = 0; i < channels.Length; i++)
        {
            channels[i] = new Channel
            {
                Program = 24, Volume = 13, Balance = 8,
                Chorus = 0, Reverb = 0, Phaser = 0, Tremolo = 0,
            };
        }
        foreach (var tgChannel in song.Channels)
        {
            var route = GetChannelRoute(tgChannel.ChannelId);
            channels[route.Channel1].Program = tgChannel.Program;
            channels[route.Channel1].Volume = tgChannel.Volume;
            channels[route.Channel1].Balance = tgChannel.Balance;
            channels[route.Channel2].Program = tgChannel.Program;
            channels[route.Channel2].Volume = tgChannel.Volume;
            channels[route.Channel2].Balance = tgChannel.Balance;
        }
        return channels;
    }

    protected void WriteChannels(Song song)
    {
        var channels = MakeChannels(song);
        foreach (var channel in channels)
        {
            WriteInt(channel.Program);
            WriteByte(ToChannelByte(channel.Volume));
            WriteByte(ToChannelByte(channel.Balance));
            WriteByte(ToChannelByte(channel.Chorus));
            WriteByte(ToChannelByte(channel.Reverb));
            WriteByte(ToChannelByte(channel.Phaser));
            WriteByte(ToChannelByte(channel.Tremolo));
            WriteBytes(new byte[] { 0, 0 });
        }
    }

    protected static byte ToChannelByte(short s) => (byte)((s + 1) / 8);

    // --- Shared field writers ---
    protected void WriteMarker(Marker marker)
    {
        WriteStringByteSizeOfInteger(marker.Title);
        WriteColor(marker.Color);
    }

    protected void WriteColor(RgbColor color)
    {
        WriteUnsignedByte(color.R);
        WriteUnsignedByte(color.G);
        WriteUnsignedByte(color.B);
        WriteByte(0);
    }

    protected static sbyte ParseDuration(Duration duration) => duration.Value switch
    {
        Duration.Whole => -2,
        Duration.Half => -1,
        Duration.Quarter => 0,
        Duration.Eighth => 1,
        Duration.Sixteenth => 2,
        Duration.ThirtySecond => 3,
        Duration.SixtyFourth => 4,
        _ => 0,
    };

    protected static int ToStrokeValue(Stroke stroke) => stroke.Value switch
    {
        Duration.SixtyFourth => 2,
        Duration.ThirtySecond => 3,
        Duration.Sixteenth => 4,
        Duration.Eighth => 5,
        Duration.Quarter => 6,
        _ => 2,
    };

    protected static List<string> ToCommentLines(string comments)
    {
        var lines = new List<string>();
        string line = comments ?? "";
        while (line.Length > 127)
        {
            lines.Add(line.Substring(0, 127));
            line = line.Substring(127);
        }
        lines.Add(line);
        return lines;
    }

    protected static int VelocityIndex(int velocity) => ((velocity - Velocities.MinVelocity) / Velocities.VelocityIncrement) + 1;

    // --- Effects ---
    protected void WriteBend(EffectBend bend)
    {
        int points = bend.Points.Count;
        WriteByte(1);
        WriteInt(0);
        WriteInt(points);
        foreach (var point in bend.Points)
        {
            WriteInt(point.Position * GpBendPosition / EffectBend.MaxPositionLength);
            WriteInt(point.Value * GpBendSemitone / EffectBend.SemitoneLength);
            WriteByte(0);
        }
    }

    /// <summary>Tremolo-bar block. GP4 uses first byte 6, GP5 uses 1.</summary>
    protected void WriteTremoloBar(EffectTremoloBar effect, int firstByte)
    {
        int points = effect.Points.Count;
        WriteByte(firstByte);
        WriteInt(0);
        WriteInt(points);
        foreach (var point in effect.Points)
        {
            WriteInt(point.Position * GpBendPosition / EffectTremoloBar.MaxPositionLength);
            WriteInt(point.Value * (GpBendSemitone * 2));
            WriteByte(0);
        }
    }

    protected void WriteGraceGp34(EffectGrace grace)
    {
        WriteUnsignedByte(grace.Dead ? 0xff : grace.Fret);
        WriteUnsignedByte(VelocityIndex(grace.Dynamic));
        WriteUnsignedByte(grace.Transition switch
        {
            EffectGrace.TransitionSlide => 1,
            EffectGrace.TransitionBend => 2,
            EffectGrace.TransitionHammer => 3,
            _ => 0,
        });
        WriteUnsignedByte(grace.Duration);
    }

    protected void WriteGraceGp5(EffectGrace grace)
    {
        WriteUnsignedByte(grace.Fret);
        WriteUnsignedByte(VelocityIndex(grace.Dynamic));
        WriteUnsignedByte(grace.Transition switch
        {
            EffectGrace.TransitionSlide => 1,
            EffectGrace.TransitionBend => 2,
            EffectGrace.TransitionHammer => 3,
            _ => 0,
        });
        WriteUnsignedByte(grace.Duration);
        WriteUnsignedByte((grace.Dead ? 0x01 : 0) | (grace.OnBeat ? 0x02 : 0));
    }

    protected void WriteTremoloPicking(EffectTremoloPicking effect)
    {
        // Java writes nothing for other durations; default to eighth (1).
        WriteUnsignedByte(effect.Duration.Value switch
        {
            Duration.Eighth => 1,
            Duration.Sixteenth => 2,
            Duration.ThirtySecond => 3,
            _ => 1,
        });
    }

    protected void WriteTrill(EffectTrill trill)
    {
        WriteByte(trill.Fret);
        WriteByte(trill.Duration.Value switch
        {
            Duration.Sixteenth => 1,
            Duration.ThirtySecond => 2,
            Duration.SixtyFourth => 3,
            _ => 1,
        });
    }

    protected static byte[] MakeBeamEighthNoteBytes(TimeSignature ts)
    {
        var bytes = new byte[] { 0, 0, 0, 0 };
        if (ts.Denominator.Value <= Duration.Eighth)
        {
            int eighthsInDenominator = Duration.Eighth / ts.Denominator.Value;
            int total = eighthsInDenominator * ts.Numerator;
            int byteValue = total / 4;
            int missingValue = total - (4 * byteValue);
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)byteValue;
            if (missingValue > 0) bytes[0] += (byte)missingValue;
        }
        return bytes;
    }

    /// <summary>Largest supported duration fitting in <paramref name="ticks"/>
 /// — the shared implementation (Models/DurationMath), also used by
 /// the MIDI importer and the GPIF parser.</summary>
    protected static Duration FitDuration(long ticks) => DurationMath.FitDuration(ticks);

    /// <summary>Port of GTPVoiceJoiner: merges voice 1 into voice 0 of a
    /// cloned measure and repairs durations against the next beat / the
    /// measure end. Rests are kept (see the file header).</summary>
    protected static List<Beat> JoinVoices(Measure measure)
    {
        var clone = measure.Clone(measure.Header);
        clone.OrderBeats();
        var beats = new List<Beat>(clone.Beats);
        foreach (var beat in beats)
        {
            var voice0 = beat.Voices[0];
            for (int v = 1; v < Beat.MaxVoices; v++)
            {
                var current = beat.Voices[v];
                if (!current.IsEmpty)
                {
                    var moved = new List<Note>(current.Notes);
                    current.Empty = true; // clears the note list
                    foreach (var note in moved)
                        voice0.AddNote(note);
                }
            }
        }

        long measureStart = measure.Start;
        long measureEnd = measureStart + measure.GetLength();
        Beat? previous = null;
        foreach (var beat in beats)
        {
            var voice = beat.Voices[0];
            long beatStart = beat.EffectiveStart;
            if (previous != null)
            {
                long previousStart = previous.EffectiveStart;
                Duration? previousBest = null;
                foreach (var pv in previous.Voices)
                {
                    if (!pv.IsEmpty)
                    {
                        long length = pv.Duration.GetTime();
                        if (previousStart + length <= beatStart
                            && (previousBest == null || length > previousBest.GetTime()))
                            previousBest = pv.Duration;
                    }
                }
                if (previousBest != null)
                    previous.Voices[0].Duration.CopyFrom(previousBest);
                else if (!voice.IsRestVoice)
                    previous.Voices[0].Duration.CopyFrom(FitDuration(beatStart - previousStart));
            }

            Duration? beatBest = null;
            foreach (var cv in beat.Voices)
            {
                if (!cv.IsEmpty)
                {
                    long length = cv.Duration.GetTime();
                    if (beatStart + length <= measureEnd
                        && (beatBest == null || length > beatBest.GetTime()))
                        beatBest = cv.Duration;
                }
            }
            if (beatBest == null && !voice.IsRestVoice)
                voice.Duration.CopyFrom(FitDuration(measureEnd - beatStart));
            previous = beat;
        }
        return beats;
    }
}

// ---------------------------------------------------------------------------
// GP3 writer (translation of GP3OutputStream).
// ---------------------------------------------------------------------------

internal sealed class Gp3Writer : GtpWriter
{
    private const string Gp3Version = "FICHIER GUITAR PRO v3.00";

    public Gp3Writer(Stream output) : base(output) { }

    public void WriteSong(Song song)
    {
        if (song.IsEmpty) throw new FileFormatException("Empty Song!!!");
        ConfigureChannelRouter(song);
        MakeKeySignatures(song);
        var header = song.MeasureHeaders[0];
        WriteStringByte(Gp3Version, 30);
        WriteInfo(song);
        WriteBool(header.TripletFeel == MeasureHeader.TripletFeelEighth);
        WriteInt(header.Tempo.QuarterValue);
        WriteInt(TranslateKeySignature(0));
        WriteChannels(song);
        WriteInt(song.MeasureHeaders.Count);
        WriteInt(song.Tracks.Count);
        WriteMeasureHeaders(song);
        WriteTracks(song);
        WriteMeasures(song, header.Tempo.Clone());
        Flush();
    }

    private void WriteInfo(Song song)
    {
        var comments = ToCommentLines(song.Comments);
        WriteStringByteSizeOfInteger(song.Name);
        WriteStringByteSizeOfInteger("");
        WriteStringByteSizeOfInteger(song.Artist);
        WriteStringByteSizeOfInteger(song.Album);
        WriteStringByteSizeOfInteger(song.Author);
        WriteStringByteSizeOfInteger(song.Copyright);
        WriteStringByteSizeOfInteger(song.Writer);
        WriteStringByteSizeOfInteger("");
        WriteInt(comments.Count);
        foreach (var comment in comments)
            WriteStringByteSizeOfInteger(comment);
    }

    private void WriteMeasureHeaders(Song song)
    {
        var timeSignature = new TimeSignature();
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var measure = song.MeasureHeaders[i];
            WriteMeasureHeader(measure, timeSignature);
            timeSignature.Numerator = measure.TimeSignature.Numerator;
            timeSignature.Denominator.Value = measure.TimeSignature.Denominator.Value;
        }
    }

    private void WriteMeasures(Song song, Tempo tempo)
    {
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var header = song.MeasureHeaders[i];
            for (int j = 0; j < song.Tracks.Count; j++)
            {
                var track = song.Tracks[j];
                var measure = track.Measures[i];
                WriteMeasure(measure, header.Tempo.QuarterValue != tempo.QuarterValue);
            }
            tempo.CopyFrom(header.Tempo);
        }
    }

    private void WriteMeasureHeader(MeasureHeader measure, TimeSignature timeSignature)
    {
        int flags = 0;
        int index = measure.Number - 1;
        if (IsNewKeySignature(index)) flags |= 0x40;
        if (measure.Number == 1 || measure.TimeSignature.Numerator != timeSignature.Numerator) flags |= 0x01;
        if (measure.Number == 1 || measure.TimeSignature.Denominator.Value != timeSignature.Denominator.Value) flags |= 0x02;
        if (measure.RepeatOpen) flags |= 0x04;
        if (measure.RepeatClose > 0) flags |= 0x08;
        if (measure.HasMarker) flags |= 0x20;
        WriteUnsignedByte(flags);

        if ((flags & 0x01) != 0) WriteByte(measure.TimeSignature.Numerator);
        if ((flags & 0x02) != 0) WriteByte(measure.TimeSignature.Denominator.Value);
        if ((flags & 0x08) != 0) WriteByte(measure.RepeatClose);
        if ((flags & 0x20) != 0) WriteMarker(measure.Marker!);
        if ((flags & 0x40) != 0)
        {
            WriteByte(TranslateKeySignature(index));
            SkipBytes(1);
        }
    }

    private void WriteTracks(Song song)
    {
        foreach (var track in song.Tracks)
            WriteTrack(track);
    }

    private void WriteTrack(Track track)
    {
        var channel = GetChannelRoute(track.ChannelId);
        var strings = CreateWritableStrings(track);
        int flags = 0;
        if (IsPercussionChannel(track.Song!, track.ChannelId)) flags |= 0x01;
        WriteUnsignedByte(flags);
        WriteStringByte(track.Name, 40);
        WriteInt(strings.Count);
        for (int i = 0; i < 7; i++)
            WriteInt(strings.Count > i ? strings[i].Value : 0);
        WriteInt(1);
        WriteInt(channel.Channel1 + 1);
        WriteInt(channel.Channel2 + 1);
        WriteInt(24);
        WriteInt(Math.Min(Math.Max(track.Offset, 0), 12));
        WriteColor(track.Color);
    }

    private void WriteMeasure(Measure srcMeasure, bool changeTempo)
    {
        var beats = JoinVoices(srcMeasure);
        WriteInt(beats.Count);
        for (int i = 0; i < beats.Count; i++)
            WriteBeat(beats[i], srcMeasure, changeTempo && i == 0);
    }

    private void WriteBeat(Beat beat, Measure measure, bool changeTempo)
    {
        var voice = beat.Voices[0];
        var duration = voice.Duration;
        int flags = 0;
        if (duration.Dotted || duration.DoubleDotted) flags |= 0x01;
        if (!duration.Division.IsEqual(DivisionType.Normal)) flags |= 0x20;
        if (beat.IsTextBeat) flags |= 0x04;
        if (changeTempo) flags |= 0x10;
        NoteEffect? effect = null;
        if (voice.IsRestVoice)
        {
            flags |= 0x40;
        }
        else if (voice.Notes.Count > 0)
        {
            effect = voice.Notes[0].Effect;
            if (effect.Vibrato || effect.IsTremoloBar || effect.Tapping || effect.Slapping
                || effect.Popping || effect.IsHarmonic || effect.FadeIn
                || beat.Stroke.Direction != Stroke.None)
                flags |= 0x08;
        }
        WriteUnsignedByte(flags);

        if ((flags & 0x40) != 0) WriteUnsignedByte(2);
        WriteByte(ParseDuration(duration));
        if ((flags & 0x20) != 0) WriteInt(duration.Division.Enters);
        if ((flags & 0x04) != 0) WriteStringByteSizeOfInteger(beat.Text!.Value);
        if ((flags & 0x08) != 0) WriteBeatEffects(beat, effect!);
        if ((flags & 0x10) != 0) WriteMixChange(measure.Tempo!);
        int stringFlags = 0;
        if (!voice.IsRestVoice)
        {
            foreach (var note in voice.Notes)
                stringFlags |= 1 << (7 - note.String);
        }
        WriteUnsignedByte(stringFlags);
        for (int i = 6; i >= 0; i--)
        {
            if ((stringFlags & (1 << i)) == 0) continue;
            foreach (var note in voice.Notes)
            {
                if (note.String == 6 - i + 1)
                {
                    WriteNote(note);
                    break;
                }
            }
        }
    }

    private void WriteNote(Note note)
    {
        int flags = 0x20 | 0x10;
        if (note.Effect.GhostNote) flags |= 0x04;
        if (note.Effect.IsBend || note.Effect.IsGrace || note.Effect.Slide || note.Effect.Hammer || note.Effect.LetRing)
            flags |= 0x08;
        WriteUnsignedByte(flags);
        if ((flags & 0x20) != 0)
        {
            int typeHeader = 0x01;
            if (note.TiedNote) typeHeader = 0x02;
            else if (note.Effect.DeadNote) typeHeader = 0x03;
            WriteUnsignedByte(typeHeader);
        }
        if ((flags & 0x10) != 0) WriteByte(VelocityIndex(note.Velocity));
        if ((flags & 0x20) != 0) WriteByte(note.Value);
        if ((flags & 0x08) != 0) WriteNoteEffects(note.Effect);
    }

    private void WriteBeatEffects(Beat beat, NoteEffect effect)
    {
        int flags = 0;
        if (effect.Vibrato) flags += 0x01;
        if (effect.IsTremoloBar || effect.Tapping || effect.Slapping || effect.Popping) flags += 0x20;
        if (beat.Stroke.Direction != Stroke.None) flags |= 0x40;
        if (effect.IsHarmonic && effect.Harmonic!.Type == EffectHarmonic.TypeNatural) flags += 0x04;
        if (effect.IsHarmonic && effect.Harmonic!.Type != EffectHarmonic.TypeNatural) flags += 0x08;
        if (effect.FadeIn) flags += 0x10;
        WriteUnsignedByte(flags);

        if ((flags & 0x20) != 0)
        {
            if (effect.IsTremoloBar)
            {
                WriteUnsignedByte(0);
                WriteInt(100);
            }
            else if (effect.Tapping) { WriteUnsignedByte(1); WriteInt(0); }
            else if (effect.Slapping) { WriteUnsignedByte(2); WriteInt(0); }
            else if (effect.Popping) { WriteUnsignedByte(3); WriteInt(0); }
        }
        if ((flags & 0x40) != 0)
        {
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Down ? ToStrokeValue(beat.Stroke) : 0);
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Up ? ToStrokeValue(beat.Stroke) : 0);
        }
    }

    private void WriteNoteEffects(NoteEffect effect)
    {
        int flags = 0;
        if (effect.IsBend) flags |= 0x01;
        if (effect.Hammer) flags |= 0x02;
        if (effect.Slide) flags |= 0x04;
        if (effect.LetRing) flags |= 0x08;
        if (effect.IsGrace) flags |= 0x10;
        WriteUnsignedByte(flags);
        if ((flags & 0x01) != 0) WriteBend(effect.Bend!);
        if ((flags & 0x10) != 0) WriteGraceGp34(effect.Grace!);
    }

    private void WriteMixChange(Tempo tempo)
    {
        for (int i = 0; i < 7; i++) WriteByte(-1);
        WriteInt(tempo.QuarterValue);
        WriteByte(0);
    }
}

// ---------------------------------------------------------------------------
// GP4 writer (translation of GP4OutputStream).
// ---------------------------------------------------------------------------

internal sealed class Gp4Writer : GtpWriter
{
    private const string Gp4Version = "FICHIER GUITAR PRO v4.00";

    public Gp4Writer(Stream output) : base(output) { }

    public void WriteSong(Song song)
    {
        if (song.IsEmpty) throw new FileFormatException("Empty Song!!!");
        ConfigureChannelRouter(song);
        MakeKeySignatures(song);
        var header = song.MeasureHeaders[0];
        WriteStringByte(Gp4Version, 30);
        WriteInfo(song);
        WriteBool(header.TripletFeel == MeasureHeader.TripletFeelEighth);
        WriteLyrics(song);
        WriteInt(header.Tempo.QuarterValue);
        WriteInt(TranslateKeySignature(0));
        WriteByte(0); // octave
        WriteChannels(song);
        WriteInt(song.MeasureHeaders.Count);
        WriteInt(song.Tracks.Count);
        WriteMeasureHeaders(song);
        WriteTracks(song);
        WriteMeasures(song, header.Tempo.Clone());
        Flush();
    }

    private void WriteInfo(Song song)
    {
        var comments = ToCommentLines(song.Comments);
        WriteStringByteSizeOfInteger(song.Name);
        WriteStringByteSizeOfInteger("");
        WriteStringByteSizeOfInteger(song.Artist);
        WriteStringByteSizeOfInteger(song.Album);
        WriteStringByteSizeOfInteger(song.Author);
        WriteStringByteSizeOfInteger(song.Copyright);
        WriteStringByteSizeOfInteger(song.Writer);
        WriteStringByteSizeOfInteger("");
        WriteInt(comments.Count);
        foreach (var comment in comments)
            WriteStringByteSizeOfInteger(comment);
    }

    private void WriteLyrics(Song song)
    {
        Track? lyricTrack = null;
        foreach (var track in song.Tracks)
        {
            if (!string.IsNullOrEmpty(track.Lyrics.Lyrics)) { lyricTrack = track; break; }
        }
        WriteInt(lyricTrack == null ? 0 : lyricTrack.Number);
        WriteInt(lyricTrack == null ? 0 : lyricTrack.Lyrics.From);
        WriteStringInteger(lyricTrack == null ? "" : lyricTrack.Lyrics.Lyrics);
        for (int i = 0; i < 4; i++)
        {
            WriteInt(lyricTrack == null ? 0 : 1);
            WriteStringInteger("");
        }
    }

    private void WriteMeasureHeaders(Song song)
    {
        var timeSignature = new TimeSignature();
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var measure = song.MeasureHeaders[i];
            WriteMeasureHeader(measure, timeSignature);
            timeSignature.Numerator = measure.TimeSignature.Numerator;
            timeSignature.Denominator.Value = measure.TimeSignature.Denominator.Value;
        }
    }

    private void WriteMeasures(Song song, Tempo tempo)
    {
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var header = song.MeasureHeaders[i];
            for (int j = 0; j < song.Tracks.Count; j++)
            {
                var track = song.Tracks[j];
                var measure = track.Measures[i];
                WriteMeasure(measure, header.Tempo.QuarterValue != tempo.QuarterValue);
            }
            tempo.CopyFrom(header.Tempo);
        }
    }

    private void WriteMeasureHeader(MeasureHeader measure, TimeSignature timeSignature)
    {
        int flags = 0;
        int index = measure.Number - 1;
        if (IsNewKeySignature(index)) flags |= 0x40;
        if (measure.Number == 1 || measure.TimeSignature.Numerator != timeSignature.Numerator) flags |= 0x01;
        if (measure.Number == 1 || measure.TimeSignature.Denominator.Value != timeSignature.Denominator.Value) flags |= 0x02;
        if (measure.RepeatOpen) flags |= 0x04;
        if (measure.RepeatClose > 0) flags |= 0x08;
        if (measure.RepeatAlternative > 0) flags |= 0x10;
        if (measure.HasMarker) flags |= 0x20;
        WriteUnsignedByte(flags);

        if ((flags & 0x01) != 0) WriteByte(measure.TimeSignature.Numerator);
        if ((flags & 0x02) != 0) WriteByte(measure.TimeSignature.Denominator.Value);
        if ((flags & 0x08) != 0) WriteByte(measure.RepeatClose);
        // Alternate ending BEFORE the marker: matches the GP4 reader
 // (GP4 writer has them the other way round — see file header).
        if ((flags & 0x10) != 0) WriteByte(measure.RepeatAlternative);
        if ((flags & 0x20) != 0) WriteMarker(measure.Marker!);
        if ((flags & 0x40) != 0)
        {
            WriteByte(TranslateKeySignature(index));
            SkipBytes(1);
        }
    }

    private void WriteTracks(Song song)
    {
        foreach (var track in song.Tracks)
            WriteTrack(track);
    }

    private void WriteTrack(Track track)
    {
        var channel = GetChannelRoute(track.ChannelId);
        var strings = CreateWritableStrings(track);
        int flags = 0;
        if (IsPercussionChannel(track.Song!, track.ChannelId)) flags |= 0x01;
        WriteUnsignedByte(flags);
        WriteStringByte(track.Name, 40);
        WriteInt(strings.Count);
        for (int i = 0; i < 7; i++)
            WriteInt(strings.Count > i ? strings[i].Value : 0);
        WriteInt(1);
        WriteInt(channel.Channel1 + 1);
        WriteInt(channel.Channel2 + 1);
        WriteInt(24);
        WriteInt(Math.Min(Math.Max(track.Offset, 0), 12));
        WriteColor(track.Color);
    }

    private void WriteMeasure(Measure srcMeasure, bool changeTempo)
    {
        var beats = JoinVoices(srcMeasure);
        WriteInt(beats.Count);
        for (int i = 0; i < beats.Count; i++)
            WriteBeat(beats[i], srcMeasure, changeTempo && i == 0);
    }

    private void WriteBeat(Beat beat, Measure measure, bool changeTempo)
    {
        var voice = beat.Voices[0];
        var duration = voice.Duration;
        var effect = new NoteEffect();
        foreach (var note in voice.Notes)
        {
            if (note.Effect.FadeIn) effect.FadeIn = true;
            if (note.Effect.IsTremoloBar) effect.TremoloBar = note.Effect.TremoloBar!.Clone();
            if (note.Effect.Tapping) effect.Tapping = true;
            if (note.Effect.Slapping) effect.Slapping = true;
            if (note.Effect.Popping) effect.Popping = true;
        }

        int flags = 0;
        if (duration.Dotted || duration.DoubleDotted) flags |= 0x01;
        if (beat.IsChordBeat) flags |= 0x02;
        if (beat.IsTextBeat) flags |= 0x04;
        if (beat.Stroke.Direction != Stroke.None || beat.PickStroke.Direction != PickStroke.None
            || effect.IsTremoloBar || effect.Tapping || effect.Slapping || effect.Popping || effect.FadeIn)
            flags |= 0x08;
        if (!duration.Division.IsEqual(DivisionType.Normal)) flags |= 0x20;
        if (changeTempo) flags |= 0x10;
        if (voice.IsRestVoice) flags |= 0x40;
        WriteUnsignedByte(flags);

        if ((flags & 0x40) != 0) WriteUnsignedByte(0x02);
        WriteByte(ParseDuration(duration));
        if ((flags & 0x20) != 0) WriteInt(duration.Division.Enters);
        if ((flags & 0x02) != 0) WriteChord(beat.Chord!);
        if ((flags & 0x04) != 0) WriteStringByteSizeOfInteger(beat.Text!.Value);
        if ((flags & 0x08) != 0) WriteBeatEffects(beat, effect);
        if ((flags & 0x10) != 0) WriteMixChange(measure.Tempo!);
        int stringFlags = 0;
        if (!voice.IsRestVoice)
        {
            foreach (var note in voice.Notes)
                stringFlags |= 1 << (7 - note.String);
        }
        WriteUnsignedByte(stringFlags);
        for (int i = 6; i >= 0; i--)
        {
            if ((stringFlags & (1 << i)) == 0) continue;
            foreach (var note in voice.Notes)
            {
                if (note.String == 6 - i + 1)
                {
                    WriteNote(note);
                    break;
                }
            }
        }
    }

    private void WriteNote(Note note)
    {
        int flags = 0x20 | 0x10;
        if (note.Effect.GhostNote) flags |= 0x04;
        if (note.Effect.AccentuatedNote) flags |= 0x40;
        if (note.Effect.Vibrato || note.Effect.IsBend || note.Effect.IsGrace || note.Effect.Slide
            || note.Effect.Hammer || note.Effect.LetRing || note.Effect.PalmMute || note.Effect.Staccato
            || note.Effect.Tapping || note.Effect.Slapping || note.Effect.Popping
            || note.Effect.IsHarmonic || note.Effect.IsTrill || note.Effect.IsTremoloPicking)
            flags |= 0x08;
        WriteUnsignedByte(flags);
        if ((flags & 0x20) != 0)
        {
            int typeHeader = 0x01;
            if (note.TiedNote) typeHeader = 0x02;
            else if (note.Effect.DeadNote) typeHeader = 0x03;
            WriteUnsignedByte(typeHeader);
        }
        if ((flags & 0x10) != 0) WriteByte(VelocityIndex(note.Velocity));
        if ((flags & 0x20) != 0) WriteByte(note.Value);
        if ((flags & 0x08) != 0) WriteNoteEffects(note.Effect);
    }

    private void WriteChord(Chord chord)
    {
        WriteUnsignedByte(0x01);
        SkipBytes(16);
        WriteStringByte(chord.Name, 21);
        SkipBytes(4);
        WriteInt(chord.FirstFret);
        for (int i = 0; i < 7; i++)
        {
            bool isValid = i < chord.CountStrings
                && chord.Strings[i] - chord.FirstFret < 5; // MAX_FRETS - 1
            WriteInt(isValid ? chord.Strings[i] : -1);
        }
        SkipBytes(32);
    }

    private void WriteBeatEffects(Beat beat, NoteEffect effect)
    {
        int flags1 = 0;
        int flags2 = 0;
        if (effect.FadeIn) flags1 |= 0x10;
        if (effect.Tapping || effect.Slapping || effect.Popping) flags1 |= 0x20;
        if (effect.IsTremoloBar) flags2 |= 0x04;
        if (beat.Stroke.Direction != Stroke.None) flags1 |= 0x40;
        if (beat.PickStroke.Direction != PickStroke.None) flags2 |= 0x02;
        WriteUnsignedByte(flags1);
        WriteUnsignedByte(flags2);

        if ((flags1 & 0x20) != 0)
        {
            if (effect.Tapping) WriteUnsignedByte(1);
            else if (effect.Slapping) WriteUnsignedByte(2);
            else if (effect.Popping) WriteUnsignedByte(3);
        }
        if ((flags2 & 0x04) != 0) WriteTremoloBar(effect.TremoloBar!, 6);
        if ((flags1 & 0x40) != 0)
        {
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Down ? ToStrokeValue(beat.Stroke) : 0);
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Up ? ToStrokeValue(beat.Stroke) : 0);
        }
        if ((flags2 & 0x02) != 0)
            WriteUnsignedByte(beat.PickStroke.Direction == PickStroke.Up ? 1 : 2);
    }

    private void WriteNoteEffects(NoteEffect effect)
    {
        int flags1 = 0;
        int flags2 = 0;
        if (effect.IsBend) flags1 |= 0x01;
        if (effect.Hammer) flags1 |= 0x02;
        if (effect.LetRing) flags1 |= 0x08;
        if (effect.IsGrace) flags1 |= 0x10;
        if (effect.Staccato) flags2 |= 0x01;
        if (effect.PalmMute) flags2 |= 0x02;
        if (effect.IsTremoloPicking) flags2 |= 0x04;
        if (effect.Slide) flags2 |= 0x08;
        if (effect.Vibrato) flags2 |= 0x40;
        if (effect.IsHarmonic) flags2 |= 0x10;
        if (effect.IsTrill) flags2 |= 0x20;
        WriteUnsignedByte(flags1);
        WriteUnsignedByte(flags2);

        if ((flags1 & 0x01) != 0) WriteBend(effect.Bend!);
        if ((flags1 & 0x10) != 0) WriteGraceGp34(effect.Grace!);
        if ((flags2 & 0x04) != 0) WriteTremoloPicking(effect.TremoloPicking!);
        if ((flags2 & 0x08) != 0) WriteByte(1);
        if ((flags2 & 0x10) != 0)
        {
            var harmonic = effect.Harmonic!;
            if (harmonic.Type == EffectHarmonic.TypeNatural) WriteByte(1);
            else if (harmonic.Type == EffectHarmonic.TypeTapped) WriteByte(3);
            else if (harmonic.Type == EffectHarmonic.TypePinch) WriteByte(4);
            else if (harmonic.Type == EffectHarmonic.TypeSemi) WriteByte(5);
            else if (harmonic.Type == EffectHarmonic.TypeArtificial) WriteByte(15);
        }
        if ((flags2 & 0x20) != 0) WriteTrill(effect.Trill!);
    }

    private void WriteMixChange(Tempo tempo)
    {
        for (int i = 0; i < 7; i++) WriteByte(-1);
        WriteInt(tempo.QuarterValue);
        WriteByte(0);
        WriteUnsignedByte(1);
    }
}

// ---------------------------------------------------------------------------
// GP5 writer (translation of GP5OutputStream).
// ---------------------------------------------------------------------------

internal sealed class Gp5Writer : GtpWriter
{
    private const string Gp5Version = "FICHIER GUITAR PRO v5.00";

    private static readonly string[] PageSetupLines =
    {
        "%TITLE%", "%SUBTITLE%", "%ARTIST%", "%ALBUM%",
        "Words by %WORDS%", "Music by %MUSIC%", "Words & Music by %WORDSMUSIC%",
        "Copyright %COPYRIGHT%", "All Rights Reserved - International Copyright Secured",
        "Page %N%/%P%", "Moderate",
    };

    public Gp5Writer(Stream output) : base(output) { }

    public void WriteSong(Song song)
    {
        if (song.IsEmpty) throw new FileFormatException("Empty Song!!!");
        ConfigureChannelRouter(song);
        MakeKeySignatures(song);
        var header = song.MeasureHeaders[0];
        WriteStringByte(Gp5Version, 30);
        WriteInfo(song);
        WriteLyrics(song);
        WritePageSetup();
        WriteInt(header.Tempo.QuarterValue);
        WriteInt(TranslateKeySignature(0));
        WriteByte(0); // octave
        WriteChannels(song);
        for (int i = 0; i < 42; i++) WriteByte(0xff);
        WriteInt(song.MeasureHeaders.Count);
        WriteInt(song.Tracks.Count);
        WriteMeasureHeaders(song);
        WriteTracks(song);
        SkipBytes(2);
        WriteMeasures(song, header.Tempo.Clone());
        Flush();
    }

    private void WriteInfo(Song song)
    {
        var comments = ToCommentLines(song.Comments);
        WriteStringByteSizeOfInteger(song.Name);
        WriteStringByteSizeOfInteger("");
        WriteStringByteSizeOfInteger(song.Artist);
        WriteStringByteSizeOfInteger(song.Album);
        WriteStringByteSizeOfInteger(song.Author);
        WriteStringByteSizeOfInteger("");
        WriteStringByteSizeOfInteger(song.Copyright);
        WriteStringByteSizeOfInteger(song.Writer);
        WriteStringByteSizeOfInteger("");
        WriteInt(comments.Count);
        foreach (var comment in comments)
            WriteStringByteSizeOfInteger(comment);
    }

    private void WriteLyrics(Song song)
    {
        Track? lyricTrack = null;
        foreach (var track in song.Tracks)
        {
            if (!string.IsNullOrEmpty(track.Lyrics.Lyrics)) { lyricTrack = track; break; }
        }
        WriteInt(lyricTrack == null ? 0 : lyricTrack.Number);
        WriteInt(lyricTrack == null ? 0 : lyricTrack.Lyrics.From);
        WriteStringInteger(lyricTrack == null ? "" : lyricTrack.Lyrics.Lyrics);
        for (int i = 0; i < 4; i++)
        {
            WriteInt(lyricTrack == null ? 0 : 1);
            WriteStringInteger("");
        }
    }

    private void WritePageSetup()
    {
        WriteInt(210); // page width
        WriteInt(297); // page height
        WriteInt(10);  // margin left
        WriteInt(10);  // margin right
        WriteInt(15);  // margin top
        WriteInt(10);  // margin bottom
        WriteInt(100); // score size percent
        WriteByte(0xff); // view flags
        WriteByte(0x01); // view flags
        foreach (var line in PageSetupLines)
        {
            WriteInt(line.Length + 1);
            WriteStringByte(line, 0);
        }
    }

    private void WriteMeasureHeaders(Song song)
    {
        var timeSignature = new TimeSignature();
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            if (i > 0) SkipBytes(1);
            var measure = song.MeasureHeaders[i];
            WriteMeasureHeader(measure, timeSignature);
            timeSignature.Numerator = measure.TimeSignature.Numerator;
            timeSignature.Denominator.Value = measure.TimeSignature.Denominator.Value;
        }
    }

    private void WriteMeasureHeader(MeasureHeader measure, TimeSignature timeSignature)
    {
        int flags = 0;
        int index = measure.Number - 1;
        if (IsNewKeySignature(index)) flags |= 0x40;
        if (measure.Number == 1 || !measure.TimeSignature.IsEqual(timeSignature)) { flags |= 0x01; flags |= 0x02; }
        if (measure.RepeatOpen) flags |= 0x04;
        if (measure.RepeatClose > 0) flags |= 0x08;
        if (measure.RepeatAlternative > 0) flags |= 0x10;
        if (measure.HasMarker) flags |= 0x20;
        WriteUnsignedByte(flags);

        if ((flags & 0x01) != 0) WriteByte(measure.TimeSignature.Numerator);
        if ((flags & 0x02) != 0) WriteByte(measure.TimeSignature.Denominator.Value);
        if ((flags & 0x08) != 0) WriteByte(measure.RepeatClose + 1);
        if ((flags & 0x20) != 0) WriteMarker(measure.Marker!);
        if ((flags & 0x40) != 0)
        {
            WriteByte(TranslateKeySignature(index));
            SkipBytes(1);
        }
        if ((flags & 0x01) != 0) WriteBytes(MakeBeamEighthNoteBytes(measure.TimeSignature));
        if ((flags & 0x10) != 0) WriteByte(measure.RepeatAlternative);
        if ((flags & 0x10) == 0) WriteByte(0);
        if (measure.TripletFeel == MeasureHeader.TripletFeelNone) WriteByte(0);
        else if (measure.TripletFeel == MeasureHeader.TripletFeelEighth) WriteByte(1);
        else if (measure.TripletFeel == MeasureHeader.TripletFeelSixteenth) WriteByte(2);
    }

    private void WriteTracks(Song song)
    {
        foreach (var track in song.Tracks)
            WriteTrack(track);
    }

    private void WriteTrack(Track track)
    {
        var channel = GetChannelRoute(track.ChannelId);
        var strings = CreateWritableStrings(track);
        int flags = 0;
        if (IsPercussionChannel(track.Song!, track.ChannelId)) flags |= 0x01;
        WriteUnsignedByte(flags);
        WriteUnsignedByte(8 | flags);
        WriteStringByte(track.Name, 40);
        WriteInt(strings.Count);
        for (int i = 0; i < 7; i++)
            WriteInt(strings.Count > i ? strings[i].Value : 0);
        WriteInt(1);
        WriteInt(channel.Channel1 + 1);
        WriteInt(channel.Channel2 + 1);
        WriteInt(24);
        WriteInt(track.Offset);
        WriteColor(track.Color);
        WriteBytes(new byte[]
        {
            67, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0,
            1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 255, 3, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        });
    }

    private void WriteMeasures(Song song, Tempo tempo)
    {
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var header = song.MeasureHeaders[i];
            for (int j = 0; j < song.Tracks.Count; j++)
            {
                var track = song.Tracks[j];
                var measure = track.Measures[i];
                WriteMeasure(measure, header.Tempo.QuarterValue != tempo.QuarterValue);
                SkipBytes(1);
            }
            tempo.CopyFrom(header.Tempo);
        }
    }

    private void WriteMeasure(Measure measure, bool changeTempo)
    {
        var ordered = new List<Beat>(measure.Beats);
        ordered.Sort((a, b) => a.EffectiveStart.CompareTo(b.EffectiveStart));
        for (int v = 0; v < 2; v++)
        {
            var voices = new List<Voice>();
            // The reader rebuilds each voice sequentially, so once a
            // voice sounds anywhere in the measure its stream must
            // account for EVERY beat: a beat whose voice is empty
            // here (the other voice sounds, or both are silent) is
            // written as a rest beat, so later beats of this voice
            // keep their positions. Omitting it shifted every later
            // note of the voice earlier by its length (confirmed for
            // voice 0; the same omission existed for voice 1 and is
            // fixed by the same rule).
            bool voiceSounds = false;
            foreach (var beat in ordered)
                if (beat.Voices[v].Notes.Count > 0) voiceSounds = true;
            foreach (var beat in ordered)
            {
                var voice = beat.Voices[v];
                if (voice.Notes.Count > 0 || (v == 0 && beat.IsRestBeat) || voiceSounds)
                    voices.Add(voice);
            }
            if (voices.Count > 0)
            {
                WriteInt(voices.Count);
                for (int i = 0; i < voices.Count; i++)
                    WriteBeat(voices[i], voices[i].Beat!, measure, changeTempo && i == 0);
            }
            else
            {
 // Fill empty voices: one rest per numerator beat.
                int count = measure.TimeSignature!.Numerator;
                var beat = new Beat();
                var voice = beat.Voices[v];
                voice.Duration.Value = measure.TimeSignature.Denominator.Value;
                voice.Empty = true;
                WriteInt(count);
                for (int i = 0; i < count; i++)
                    WriteBeat(voice, beat, measure, changeTempo && i == 0, emptyFiller: true);
            }
        }
    }

    private void WriteBeat(Voice voice, Beat beat, Measure measure, bool changeTempo, bool emptyFiller = false)
    {
        var duration = voice.Duration;
        var effect = new NoteEffect();
        foreach (var note in voice.Notes)
        {
            if (note.Effect.FadeIn) effect.FadeIn = true;
            if (note.Effect.IsTremoloBar) effect.TremoloBar = note.Effect.TremoloBar!.Clone();
            if (note.Effect.Tapping) effect.Tapping = true;
            if (note.Effect.Slapping) effect.Slapping = true;
            if (note.Effect.Popping) effect.Popping = true;
        }

        int flags = 0;
        if (duration.Dotted || duration.DoubleDotted) flags |= 0x01;
        if (voice.Index == 0 && beat.IsChordBeat) flags |= 0x02;
        if (voice.Index == 0 && beat.IsTextBeat) flags |= 0x04;
        if (beat.Stroke.Direction != Stroke.None || beat.PickStroke.Direction != PickStroke.None
            || effect.IsTremoloBar || effect.Tapping || effect.Slapping || effect.Popping || effect.FadeIn)
            flags |= 0x08;
        if (changeTempo) flags |= 0x10;
        if (!duration.Division.IsEqual(DivisionType.Normal)) flags |= 0x20;
        if (voice.IsEmpty || voice.IsRestVoice) flags |= 0x40;
        WriteUnsignedByte(flags);

        if ((flags & 0x40) != 0) WriteUnsignedByte(emptyFiller ? 0x00 : 0x02);
        WriteByte(ParseDuration(duration));
        if ((flags & 0x20) != 0) WriteInt(duration.Division.Enters);
        if ((flags & 0x02) != 0) WriteChord(beat.Chord!);
        if ((flags & 0x04) != 0) WriteStringByteSizeOfInteger(beat.Text!.Value);
        if ((flags & 0x08) != 0) WriteBeatEffects(beat, effect);
        if ((flags & 0x10) != 0) WriteMixChange(measure.Tempo!);
        int stringFlags = 0;
        if (!voice.IsRestVoice)
        {
            foreach (var note in voice.Notes)
                stringFlags |= 1 << (7 - note.String);
        }
        WriteUnsignedByte(stringFlags);
        for (int i = 6; i >= 0; i--)
        {
            if ((stringFlags & (1 << i)) == 0) continue;
            foreach (var note in voice.Notes)
            {
                if (note.String == 6 - i + 1)
                {
                    WriteNote(note);
                    break;
                }
            }
        }
        SkipBytes(2);
    }

    private void WriteNote(Note note)
    {
        int flags = 0x20 | 0x10;
        if (note.Effect.Vibrato || note.Effect.IsBend || note.Effect.Slide || note.Effect.Hammer
            || note.Effect.LetRing || note.Effect.PalmMute || note.Effect.Staccato || note.Effect.IsTrill
            || note.Effect.IsGrace || note.Effect.IsHarmonic || note.Effect.IsTremoloPicking)
            flags |= 0x08;
        if (note.Effect.GhostNote) flags |= 0x04;
        if (note.Effect.HeavyAccentuatedNote) flags |= 0x02;
        if (note.Effect.AccentuatedNote) flags |= 0x40;
        WriteUnsignedByte(flags);
        if ((flags & 0x20) != 0)
        {
            int typeHeader = 0x01;
            if (note.TiedNote) typeHeader = 0x02;
            else if (note.Effect.DeadNote) typeHeader = 0x03;
            WriteUnsignedByte(typeHeader);
        }
        if ((flags & 0x10) != 0) WriteByte(VelocityIndex(note.Velocity));
        if ((flags & 0x20) != 0) WriteByte(note.Value);
        SkipBytes(1);
        if ((flags & 0x08) != 0) WriteNoteEffects(note.Effect, note.Value);
    }

    private void WriteChord(Chord chord)
    {
        WriteBytes(new byte[] { 1, 1, 0, 0, 0, 12, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0, 0 });
        WriteStringByte(chord.Name, 21);
        SkipBytes(4);
        WriteInt(chord.FirstFret);
        for (int i = 0; i < 7; i++)
        {
            bool isValid = i < chord.CountStrings
                && chord.Strings[i] - chord.FirstFret < 5; // MAX_FRETS - 1
            WriteInt(isValid ? chord.Strings[i] : -1);
        }
        SkipBytes(32);
    }

    private void WriteBeatEffects(Beat beat, NoteEffect effect)
    {
        int flags1 = 0;
        int flags2 = 0;
        if (effect.FadeIn) flags1 |= 0x10;
        if (effect.Tapping || effect.Slapping || effect.Popping) flags1 |= 0x20;
        if (effect.IsTremoloBar) flags2 |= 0x04;
        if (beat.Stroke.Direction != Stroke.None) flags1 |= 0x40;
        if (beat.PickStroke.Direction != PickStroke.None) flags2 |= 0x02;
        WriteUnsignedByte(flags1);
        WriteUnsignedByte(flags2);

        if ((flags1 & 0x20) != 0)
        {
            if (effect.Tapping) WriteUnsignedByte(1);
            else if (effect.Slapping) WriteUnsignedByte(2);
            else if (effect.Popping) WriteUnsignedByte(3);
        }
        if ((flags2 & 0x04) != 0) WriteTremoloBar(effect.TremoloBar!, 1);
        if ((flags1 & 0x40) != 0)
        {
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Up ? ToStrokeValue(beat.Stroke) : 0);
            WriteUnsignedByte(beat.Stroke.Direction == Stroke.Down ? ToStrokeValue(beat.Stroke) : 0);
        }
        if ((flags2 & 0x02) != 0)
            WriteUnsignedByte(beat.PickStroke.Direction == PickStroke.Up ? 1 : 2);
    }

    private void WriteNoteEffects(NoteEffect effect, int fret)
    {
        int flags1 = 0;
        int flags2 = 0;
        if (effect.IsBend) flags1 |= 0x01;
        if (effect.Hammer) flags1 |= 0x02;
        if (effect.LetRing) flags1 |= 0x08;
        if (effect.IsGrace) flags1 |= 0x10;
        if (effect.Staccato) flags2 |= 0x01;
        if (effect.PalmMute) flags2 |= 0x02;
        if (effect.IsTremoloPicking) flags2 |= 0x04;
        if (effect.Slide) flags2 |= 0x08;
        if (effect.IsHarmonic) flags2 |= 0x10;
        if (effect.IsTrill) flags2 |= 0x20;
        if (effect.Vibrato) flags2 |= 0x40;
        WriteUnsignedByte(flags1);
        WriteUnsignedByte(flags2);

        if ((flags1 & 0x01) != 0) WriteBend(effect.Bend!);
        if ((flags1 & 0x10) != 0) WriteGraceGp5(effect.Grace!);
        if ((flags2 & 0x04) != 0) WriteTremoloPicking(effect.TremoloPicking!);
        if ((flags2 & 0x08) != 0) WriteByte(1);
        if ((flags2 & 0x10) != 0)
        {
            var harmonic = effect.Harmonic!;
            if (harmonic.IsArtificial)
            {
                WriteByte(2);
                WriteByte(0);
                WriteByte(0);
                WriteByte(0);
            }
            else if (harmonic.IsTapped)
            {
                WriteByte(3);
                WriteByte(fret + EffectHarmonic.NaturalFrequencies[Math.Clamp(harmonic.Data, 0, EffectHarmonic.NaturalFrequencies.Length - 1)][0]);
            }
            else if (harmonic.IsPinch) WriteByte(4);
            else if (harmonic.IsSemi) WriteByte(5);
            else WriteByte(1); // natural (default)
        }
        if ((flags2 & 0x20) != 0) WriteTrill(effect.Trill!);
    }

    private void WriteMixChange(Tempo tempo)
    {
        WriteByte(0xff);
        for (int i = 0; i < 16; i++) WriteByte(0xff);
        WriteByte(0xff); // volume
        WriteByte(0xff); // pan
        WriteByte(0xff); // chorus
        WriteByte(0xff); // reverb
        WriteByte(0xff); // phaser
        WriteByte(0xff); // tremolo
        WriteStringByteSizeOfInteger(""); // tempo name
        WriteInt(tempo.QuarterValue);
        SkipBytes(1);
        WriteByte(1);
        WriteByte(0xff);
    }
}
