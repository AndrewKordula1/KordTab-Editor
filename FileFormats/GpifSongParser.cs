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

// KordTab Editor — GPIF document → song parser.
//
// Maps a GpifDocument onto the song model, a port of the reference
// module's GPXDocumentParser onto the same model slots the binary GP
// readers use (gm-channel-1/2 channel dedup, GetBeat voice merging,
// first-measure fix-up). One deliberate deviation: the reference reads
// a grace beat's rhythm into the previous beat's duration object,
// corrupting it; here the grace rhythm goes into a scratch Duration.
// Effects are assigned in the reference's order through NoteEffect's
// setters, so its mutual-exclusion rules resolve conflicts the same
// way they do for the binary importers.

using System;
using System.Collections.Generic;
using System.Linq;
using KordTab.Models;

namespace KordTab.FileFormats;

internal sealed class GpifSongParser
{
    /// <summary>Notes/beats this parse could not place in the tab
    /// model, counted per track — published by GuitarProXFormat as its
    /// LastReport so the app can surface the loss.</summary>
    public ImportDropReport Report { get; } = new();

    // GP bend units: 100 offset units span an effect; 25 value units
    // span one GP "semitone step" of the source bend values, and the
    // model's bend values count quarter-tones (SemitoneLength = 1).
    private const int GpBendPosition = 100;
    private const float GpBendSemitone = 25f;
    // Whammy values: 50 GP units per model semitone.
    private const int GpWhammyPosition = 100;
    private const float GpWhammySemitone = 50f;

    private readonly GpifDocument _document;
    private readonly Song _song = new();

    public GpifSongParser(GpifDocument document)
    {
        _document = document;
    }

    public Song Parse()
    {
        ParseScore();
        ParseTracks();
        ParseMasterBars();
        // Beats were merged across voices by start; put each measure's
        // list in start order, as the binary readers do on read.
        SongManager.OrderBeats(_song);
        Report.Complete(_song.Tracks.Select(t => t.Name));
        return _song;
    }

    private void ParseScore()
    {
        var score = _document.Score;
        _song.Name = score.Title ?? "";
        _song.Artist = score.Artist ?? "";
        _song.Album = score.Album ?? "";
        _song.Author = score.WordsAndMusic ?? "";
        _song.Copyright = score.Copyright ?? "";
        _song.Writer = score.Tabber ?? "";
        _song.Comments = score.Notices ?? "";
    }

    private void ParseTracks()
    {
        foreach (var gpTrack in _document.Tracks)
        {
            var track = new Track();
            if (gpTrack.Name != null) track.Name = gpTrack.Name;

            // Channel: same gm-channel-1/2 dedup the binary readers use.
            short bank = gpTrack.GmChannel1 == GpifDocument.DefaultPercussionChannel
                ? Channel.DefaultPercussionBank
                : Channel.DefaultBank;
            short program = bank == Channel.DefaultPercussionBank
                ? (short)0
                : (short)gpTrack.GmProgram;

            Channel? channel = null;
            foreach (var existing in _song.Channels)
            {
                if (existing.GetParameter("gm-channel-1") == gpTrack.GmChannel1.ToString())
                {
                    channel = existing;
                    break;
                }
            }
            if (channel == null)
            {
                channel = new Channel { Bank = bank, Program = program };
                channel.ChannelId = (short)(_song.Channels.Count + 1);
                channel.Name = SongManager.CreateChannelNameFromProgram(channel);
                channel.SetParameter("gm-channel-1", gpTrack.GmChannel1.ToString());
                channel.SetParameter("gm-channel-2",
                    (gpTrack.GmChannel1 != GpifDocument.DefaultPercussionChannel
                        ? gpTrack.GmChannel2
                        : gpTrack.GmChannel1).ToString());
                _song.AddChannel(channel);
            }
            track.ChannelId = channel.ChannelId;

            if (gpTrack.TuningPitches != null)
            {
                int[] pitches = gpTrack.TuningPitches;
                // Pitches are written lowest string first; string s
                // (1 = highest) takes pitches[len - s].
                for (int s = 1; s <= pitches.Length; s++)
                    track.Strings.Add(new TrackString { Number = s, Value = pitches[pitches.Length - s] });
                track.Offset = gpTrack.Capo;
            }
            else if (channel.IsPercussionChannel)
            {
                for (int s = 1; s <= 6; s++)
                    track.Strings.Add(new TrackString { Number = s, Value = 0 });
            }
            else
            {
                int[] standard = { 64, 59, 55, 50, 45, 40 };
                for (int s = 1; s <= standard.Length; s++)
                    track.Strings.Add(new TrackString { Number = s, Value = standard[s - 1] });
            }

            // GPIF <Transpose> states how the instrument sounds relative
            // to written pitch (sounding = written + octave*12 +
            // chromatic), so the notation shift that recovers the written
            // pitch from the sounding pitch is its negation: a guitar's
            // Octave -1 becomes a +12 drawing shift.
            if (gpTrack.TransposeOctave is int tOctave && gpTrack.TransposeChromatic is int tChromatic)
                track.NotationTranspose = -(tOctave * 12 + tChromatic);

            if (gpTrack.Color != null && gpTrack.Color.Length == 3)
                track.Color = new RgbColor(gpTrack.Color[0], gpTrack.Color[1], gpTrack.Color[2]);

            _song.AddTrack(track);
        }
    }

    private void ParseMasterBars()
    {
        long start = Duration.QuarterTime;
        var masterBars = _document.MasterBars;
        for (int i = 0; i < masterBars.Count; i++)
        {
            var gpMasterBar = masterBars[i];
            var tempoAutomation = _document.GetAutomation("Tempo", i);

            var header = new MeasureHeader { Number = i + 1 };
            header.SetStart(start);
            header.RepeatOpen = gpMasterBar.RepeatStart;
            header.RepeatClose = gpMasterBar.RepeatCount;
            if (gpMasterBar.AlternateEndings != null)
            {
                int repeatAlternative = 0;
                foreach (int ending in gpMasterBar.AlternateEndings)
                    repeatAlternative |= 1 << (ending - 1);
                header.RepeatAlternative = repeatAlternative;
            }
            header.TripletFeel = gpMasterBar.TripletFeel switch
            {
                "Triplet8th" => MeasureHeader.TripletFeelEighth,
                "Triplet16th" => MeasureHeader.TripletFeelSixteenth,
                _ => MeasureHeader.TripletFeelNone,
            };
            if (gpMasterBar.Time != null && gpMasterBar.Time.Length == 2)
            {
                header.TimeSignature.Numerator = gpMasterBar.Time[0];
                header.TimeSignature.Denominator.Value = gpMasterBar.Time[1];
            }
            if (tempoAutomation?.Value != null && tempoAutomation.Value.Length == 2)
            {
                int quarterValue = tempoAutomation.Value[0];
                switch (tempoAutomation.Value[1])
                {
                    case 1: quarterValue /= 2; break;
                    case 3: quarterValue += quarterValue / 2; break;
                    case 4: quarterValue *= 2; break;
                    case 5: quarterValue += quarterValue * 2; break;
                }
                header.Tempo.SetQuarterValue(quarterValue);
            }
            if (!string.IsNullOrEmpty(gpMasterBar.MarkerText))
            {
                header.Marker = new Marker
                {
                    Measure = header.Number,
                    Title = gpMasterBar.MarkerText.Replace("\n", ""),
                };
            }
            _song.AddMeasureHeader(header);

            for (int t = 0; t < _song.Tracks.Count; t++)
            {
                var track = _song.Tracks[t];
                var measure = new Measure(header);
                int accidentalCount = gpMasterBar.AccidentalCount;
                if (accidentalCount < 0) accidentalCount = 7 - accidentalCount;
                if (accidentalCount >= 0 && accidentalCount <= 14)
                    measure.KeySignature = accidentalCount;
                track.AddMeasure(measure);

                int gpMasterBarIndex = i;
                GpifBar? gpBar = GetMasterBarBar(masterBars, gpMasterBarIndex, t);
                while (gpBar?.SimileMark != null)
                {
                    if (gpBar.SimileMark == "Simple")
                        gpMasterBarIndex -= 1;
                    else if (gpBar.SimileMark == "FirstOfDouble" || gpBar.SimileMark == "SecondOfDouble")
                        gpMasterBarIndex -= 2;
                    else
                        break; // unknown mark: the reference would spin; stop instead
                    gpBar = gpMasterBarIndex >= 0
                        ? GetMasterBarBar(masterBars, gpMasterBarIndex, t)
                        : null;
                }

                if (gpBar != null)
                    ParseBar(gpBar, track, measure);
            }

            start += header.GetLength();
        }
    }

    private GpifBar? GetMasterBarBar(List<GpifMasterBar> masterBars, int masterBarIndex, int trackIndex)
    {
        var barIds = masterBars[masterBarIndex].BarIds;
        if (barIds == null || trackIndex >= barIds.Length) return null;
        return _document.GetBar(barIds[trackIndex]);
    }

    private void ParseBar(GpifBar gpBar, Track track, Measure measure)
    {
        if (gpBar.Clef != null)
        {
            measure.Clef = gpBar.Clef switch
            {
                "F4" => Measure.ClefBass,
                "C3" => Measure.ClefAlto,
                "C4" => Measure.ClefTenor,
                _ => measure.Clef,
            };
        }

        int[] voiceIds = gpBar.VoiceIds ?? Array.Empty<int>();
        for (int v = 0; v < Beat.MaxVoices; v++)
        {
            if (v >= voiceIds.Length || voiceIds[v] < 0) continue;
            var gpVoice = _document.GetVoice(voiceIds[v]);
            if (gpVoice == null) continue;

            long voiceStart = measure.Start;
            GpifBeat? previousBeat = null;
            List<GpifNote>? previousGraceNotes = null;
            var graceDuration = new Duration();

            foreach (int beatId in gpVoice.BeatIds ?? Array.Empty<int>())
            {
                var gpBeat = _document.GetBeat(beatId);
                if (gpBeat == null) { Report.BeatDropped(track.Name); continue; }
                var gpRhythm = _document.GetRhythm(gpBeat.RhythmId);

                if (gpBeat.GraceNotes != null)
                {
                    // Grace beat: not placed on the timeline; its notes
                    // attach to the next beat. A second grace beat in a
                    // row replaces the first one's notes — the replaced
                    // notes are lost, so they are counted.
                    if (previousGraceNotes == null)
                        previousGraceNotes = new List<GpifNote>();
                    else
                    {
                        Report.NotesDropped(track.Name, previousGraceNotes.Count);
                        previousGraceNotes.Clear();
                    }
                    foreach (int noteId in gpBeat.NoteIds ?? Array.Empty<int>())
                    {
                        var graceNote = _document.GetNote(noteId);
                        if (graceNote != null) previousGraceNotes.Add(graceNote);
                        else Report.NoteDropped(track.Name);
                    }
                    previousBeat = gpBeat;
                    ParseRhythm(gpRhythm, graceDuration);
                    continue;
                }

                var beat = GetBeat(measure, voiceStart);
                var voice = beat.Voices[v];
                voice.SetEmptyFlag(false);

                // Only a beat that declares a stroke may set one: beats
                // are shared across voices by start, and a later voice's
                // beat must not clear the stroke an earlier voice's beat
                // declared at the same start.
                if (gpBeat.Brush != null)
                    beat.Stroke.Direction = ParseStrokeDirection(gpBeat.Brush);
                if (gpBeat.PickStroke != null)
                    beat.PickStroke.Direction = ParseStrokeDirection(gpBeat.PickStroke);
                if (gpBeat.Text.Length > 0)
                    beat.Text = new BeatText { Value = gpBeat.Text.Trim(), Beat = beat };
                if (gpBeat.ChordId != null)
                {
                    var gpChord = _document.GetChord(gpBeat.ChordId.Value);
                    if (gpChord?.Frets != null)
                    {
                        var chord = new Chord(gpChord.Frets.Length);
                        if (gpChord.Name != null) chord.Name = gpChord.Name;
                        if (gpChord.BaseFret != null) chord.FirstFret = gpChord.BaseFret.Value;
                        for (int f = 0; f < gpChord.Frets.Length; f++)
                            if (gpChord.Frets[f] is int fretValue)
                                chord.AddFretValue(f, fretValue);
                        beat.Chord = chord;
                        chord.Beat = beat;
                    }
                }

                ParseRhythm(gpRhythm, voice.Duration);

                if (gpBeat.NoteIds != null)
                {
                    int velocity = ParseDynamic(gpBeat);
                    // Grace notes attach (in ParseGrace) to the first
                    // placed note on the same string. A grace note
                    // whose string no placed note uses never attaches
                    // and is lost — count it.
                    var placedStrings = previousGraceNotes != null ? new HashSet<int>() : null;
                    foreach (int noteId in gpBeat.NoteIds)
                    {
                        var gpNote = _document.GetNote(noteId);
                        if (gpNote == null) { Report.NoteDropped(track.Name); continue; }
                        if (!ParseNote(gpNote, track, beat, voice, velocity,
                                gpBeat, previousBeat, previousGraceNotes, graceDuration))
                            Report.NoteDropped(track.Name);
                        else
                            placedStrings?.Add(gpNote.String);
                    }
                    if (previousGraceNotes != null && placedStrings != null)
                        foreach (var graceNote in previousGraceNotes)
                            if (!placedStrings.Contains(graceNote.String))
                                Report.NoteDropped(track.Name);
                }

                voiceStart += voice.Duration.GetTime();
                previousBeat = gpBeat;
                previousGraceNotes = null;
            }

            // Grace notes still pending when the voice ends have no
            // beat to attach to: count them too.
            if (previousGraceNotes != null && previousGraceNotes.Count > 0)
                Report.NotesDropped(track.Name, previousGraceNotes.Count);
        }

        // Voices beyond the model's two are never read by the loop
        // above — the model cannot hold them — but their content must
        // not vanish silently: count every beat and note in them.
        for (int v = Beat.MaxVoices; v < voiceIds.Length; v++)
        {
            if (voiceIds[v] < 0) continue;
            var extraVoice = _document.GetVoice(voiceIds[v]);
            if (extraVoice == null) continue;
            foreach (int beatId in extraVoice.BeatIds ?? Array.Empty<int>())
            {
                var extraBeat = _document.GetBeat(beatId);
                if (extraBeat == null) { Report.BeatDropped(track.Name); continue; }
                Report.BeatDropped(track.Name);
                Report.NotesDropped(track.Name, extraBeat.NoteIds?.Length ?? 0);
            }
        }

        if (measure.Number == 1)
            FixFirstMeasureStartPositions(measure);
    }

    /// <summary>Beats are shared across voices by start time (the same
    /// merge the binary readers' GetBeat performs).</summary>
    private static Beat GetBeat(Measure measure, long start)
    {
        foreach (var beat in measure.Beats)
            if (beat.EffectiveStart == start) return beat;
        var newBeat = new Beat();
        newBeat.SetStart(start);
        measure.AddBeat(newBeat);
        return newBeat;
    }

    /// <summary>The reference's first-measure fix-up: GP writes pickup
    /// first bars against a full-bar header, so content that ends before
    /// the measure does is shifted right to the measure end.</summary>
    private static void FixFirstMeasureStartPositions(Measure measure)
    {
        long measureEnd = measure.Start + measure.GetLength();
        long maxNoteEnd = 0;
        foreach (var beat in measure.Beats)
        {
            foreach (var voice in beat.Voices)
            {
                if (!voice.IsEmpty)
                {
                    long noteEnd = beat.EffectiveStart + voice.Duration.GetTime();
                    if (noteEnd > maxNoteEnd) maxNoteEnd = noteEnd;
                }
            }
        }
        if (maxNoteEnd > 0 && maxNoteEnd < measureEnd)
        {
            long movement = measureEnd - maxNoteEnd;
            foreach (var beat in measure.Beats)
                beat.SetStart(beat.Start + movement);
        }
    }

    /// <summary>Places one GPIF note. Returns false when the note
    /// could not be placed (no derivable pitch, no free string, string
    /// out of range) — the caller counts it in the import report.
    /// </summary>
    private bool ParseNote(GpifNote gpNote, Track track, Beat beat, Voice voice, int velocity,
        GpifBeat gpBeat, GpifBeat? previousBeat, List<GpifNote>? previousGraceNotes, Duration graceDuration)
    {
        var note = new Note { Velocity = velocity };
        if (gpNote.String >= 0 && gpNote.Fret >= 0)
        {
            note.Value = gpNote.Fret;
            note.String = track.StringCount - gpNote.String;
        }
        else
        {
            int? midiNumber = null;
            if (gpNote.MidiNumber >= 0)
                midiNumber = gpNote.MidiNumber;
            else if (gpNote.Tone >= 0 && gpNote.Octave >= 0)
                midiNumber = gpNote.Tone + (12 * gpNote.Octave) - 12;
            else if (gpNote.Element >= 0 && gpNote.Variation >= 0)
                midiNumber = GpifDrumkit.MidiFor(gpNote.Element, gpNote.Variation);

            if (midiNumber == null) return false;
            var trackString = GetStringFor(beat, track, midiNumber.Value);
            if (trackString == null) return false;
            note.Value = midiNumber.Value - trackString.Value;
            note.String = trackString.Number;
        }
        if (note.String < 1 || note.String > track.StringCount) return false;

        note.TiedNote = gpNote.TieDestination;

        var effect = note.Effect;
        effect.FadeIn = gpBeat.Fadding == "FadeIn";
        effect.Vibrato = gpNote.Vibrato;
        effect.LetRing = gpNote.LetRing;
        effect.Slide = gpNote.Slide;
        effect.DeadNote = gpNote.MutedEnabled;
        effect.PalmMute = gpNote.PalmMutedEnabled;
        effect.Tapping = gpNote.Tapped;
        effect.Hammer = gpNote.Hammer;
        effect.GhostNote = gpNote.Ghost;
        effect.Slapping = gpBeat.Slapped;
        effect.Popping = gpBeat.Popped;
        effect.Staccato = gpNote.Accent == 1;
        effect.HeavyAccentuatedNote = gpNote.Accent == 4;
        effect.AccentuatedNote = gpNote.Accent == 8;
        var trill = ParseTrill(gpNote, note);
        if (trill != null) effect.Trill = trill;
        var tremoloPicking = ParseTremoloPicking(gpBeat);
        if (tremoloPicking != null) effect.TremoloPicking = tremoloPicking;
        var harmonic = ParseHarmonic(gpNote);
        if (harmonic != null) effect.Harmonic = harmonic;
        var bend = ParseBend(gpNote);
        if (bend != null) effect.Bend = bend;
        var tremoloBar = ParseTremoloBar(gpBeat);
        if (tremoloBar != null) effect.TremoloBar = tremoloBar;
        var grace = ParseGrace(previousBeat, previousGraceNotes, graceDuration, gpNote);
        if (grace != null) effect.Grace = grace;

        voice.AddNote(note);
        return true;
    }

    /// <summary>First string (in string order) whose open value the
    /// pitch reaches and which no note in this beat already uses.</summary>
    private static TrackString? GetStringFor(Beat beat, Track track, int value)
    {
        foreach (var trackString in track.Strings)
        {
            if (value >= trackString.Value)
            {
                bool used = false;
                foreach (var voice in beat.Voices)
                    foreach (var note in voice.Notes)
                        if (note.String == trackString.Number) used = true;
                if (!used) return trackString;
            }
        }
        return null;
    }

    private static void ParseRhythm(GpifRhythm? gpRhythm, Duration duration)
    {
        if (gpRhythm == null) return;
        duration.Value = gpRhythm.NoteValue switch
        {
            "Whole" => Duration.Whole,
            "Half" => Duration.Half,
            "Quarter" => Duration.Quarter,
            "Eighth" => Duration.Eighth,
            "16th" => Duration.Sixteenth,
            "32nd" => Duration.ThirtySecond,
            "64th" => Duration.SixtyFourth,
            _ => duration.Value,
        };
        duration.Dotted = gpRhythm.AugmentationDotCount == 1;
        duration.DoubleDotted = gpRhythm.AugmentationDotCount == 2;
        duration.Division = DivisionType.FromEntersTimes(gpRhythm.PrimaryTupletNum, gpRhythm.PrimaryTupletDen)
            ?? DivisionType.Normal;
    }

    private static int ParseDynamic(GpifBeat gpBeat)
    {
        return gpBeat.Dynamic switch
        {
            "PPP" => Velocities.PianoPianissimo,
            "PP" => Velocities.Pianissimo,
            "P" => Velocities.Piano,
            "MP" => Velocities.MezzoPiano,
            "MF" => Velocities.MezzoForte,
            "F" => Velocities.Forte,
            "FF" => Velocities.Fortissimo,
            "FFF" => Velocities.ForteFortissimo,
            _ => Velocities.Default,
        };
    }

    private static int ParseStrokeDirection(string? direction)
    {
        return direction switch
        {
            "Down" => Stroke.Down,
            "Up" => Stroke.Up,
            _ => Stroke.None,
        };
    }

    private static EffectTrill? ParseTrill(GpifNote gpNote, Note note)
    {
        if (gpNote.Trill <= 0) return null;
        int midiNumber = gpNote.MidiNumber;
        if (midiNumber < 0 && gpNote.Tone >= 0 && gpNote.Octave >= 0)
            midiNumber = gpNote.Tone + (12 * gpNote.Octave) - 12;
        if (midiNumber < 0) return null;

        var trill = new EffectTrill
        {
            Fret = note.Value + (gpNote.Trill - midiNumber),
        };
        if (gpNote.TrillDuration > 0)
        {
            // GP ticks run at 480 per quarter; the model runs at 960.
            trill.Duration.CopyFrom(DurationMath.FitDuration(gpNote.TrillDuration * 2));
        }
        return trill;
    }

    /// <summary>Nearest standard duration for a tick length (the
    /// reference's TGDuration.fromTime equivalent; exact matches for
    /// every plain and dotted value).</summary>
    private static EffectTremoloPicking? ParseTremoloPicking(GpifBeat gpBeat)
    {
        if (gpBeat.Tremolo == null || gpBeat.Tremolo.Length != 2) return null;
        var tremoloPicking = new EffectTremoloPicking();
        tremoloPicking.Duration.Value = Duration.Quarter * gpBeat.Tremolo[1];
        return tremoloPicking;
    }

    private static EffectHarmonic? ParseHarmonic(GpifNote gpNote)
    {
        if (string.IsNullOrEmpty(gpNote.HarmonicType)) return null;
        var harmonic = new EffectHarmonic
        {
            Type = gpNote.HarmonicType switch
            {
                "Artificial" => EffectHarmonic.TypeArtificial,
                "Pinch" => EffectHarmonic.TypePinch,
                _ => EffectHarmonic.TypeNatural,
            },
        };
        if (gpNote.HarmonicFret >= 0)
        {
            for (int i = 0; i < EffectHarmonic.NaturalFrequencies.Length; i++)
            {
                if (gpNote.HarmonicFret == EffectHarmonic.NaturalFrequencies[i][0])
                {
                    harmonic.Data = i;
                    break;
                }
            }
        }
        return harmonic;
    }

    private static EffectBend? ParseBend(GpifNote gpNote)
    {
        // Reference guard: origin + destination values suffice — the
        // middle value is optional. GP6 writes plain two-point bends
        // (no BendMiddleValue at all); requiring it dropped 6 of the
        // 7 bends in the real bend.gpx.
        if (!gpNote.BendEnabled
            || gpNote.BendOriginValue == null
            || gpNote.BendDestinationValue == null)
        {
            return null;
        }

        var bend = new EffectBend();
        bend.AddPoint(0, ParseBendValue(gpNote.BendOriginValue.Value));

        if (gpNote.BendOriginOffset != null)
            bend.AddPoint(ParseBendPosition(gpNote.BendOriginOffset.Value), ParseBendValue(gpNote.BendOriginValue.Value));

        if (gpNote.BendMiddleValue != null)
        {
            // Each middle point is skipped only when its offset is
            // exactly 12 (a hidden point); a missing offset defaults
            // to the centre (reference behaviour).
            int defaultMiddleOffset = GpBendPosition / 2;
            if (gpNote.BendMiddleOffset1 == null || gpNote.BendMiddleOffset1.Value != 12)
                bend.AddPoint(ParseBendPosition(gpNote.BendMiddleOffset1 ?? defaultMiddleOffset), ParseBendValue(gpNote.BendMiddleValue.Value));
            if (gpNote.BendMiddleOffset2 == null || gpNote.BendMiddleOffset2.Value != 12)
                bend.AddPoint(ParseBendPosition(gpNote.BendMiddleOffset2 ?? defaultMiddleOffset), ParseBendValue(gpNote.BendMiddleValue.Value));
        }

        if (gpNote.BendDestinationOffset != null && gpNote.BendDestinationOffset.Value < GpBendPosition)
            bend.AddPoint(ParseBendPosition(gpNote.BendDestinationOffset.Value), ParseBendValue(gpNote.BendDestinationValue.Value));

        bend.AddPoint(EffectBend.MaxPositionLength, ParseBendValue(gpNote.BendDestinationValue.Value));
        return bend;
    }

    private static int ParseBendValue(int gpValue)
        => JavaRound(gpValue * (EffectBend.SemitoneLength / GpBendSemitone));

    private static int ParseBendPosition(int gpPosition)
        => JavaRound(gpPosition * (EffectBend.MaxPositionLength / (float)GpBendPosition));

    private static EffectTremoloBar? ParseTremoloBar(GpifBeat gpBeat)
    {
        if (!gpBeat.WhammyBarEnabled) return null;
        if (gpBeat.WhammyBarOriginValue == null
            || gpBeat.WhammyBarDestinationValue == null)
        {
            return null;
        }

        var tremoloBar = new EffectTremoloBar();
        tremoloBar.AddPoint(0, ParseTremoloBarValue(gpBeat.WhammyBarOriginValue.Value));

        if (gpBeat.WhammyBarOriginOffset != null)
            tremoloBar.AddPoint(ParseTremoloBarPosition(gpBeat.WhammyBarOriginOffset.Value), ParseTremoloBarValue(gpBeat.WhammyBarOriginValue.Value));

        // Reference guard: the middle value is optional (same GP6
        // two-point shape as bends); the middle points below are only
        // considered when it is present.
        if (gpBeat.WhammyBarMiddleValue != null)
        {
            // The reference's hidden-point flag is never set, so the
            // middle points are always considered; ported as written.
            int middleOffset1 = gpBeat.WhammyBarMiddleOffset1 ?? 50;
            int middleOffset2 = gpBeat.WhammyBarMiddleOffset2 ?? 50;
            if (gpBeat.WhammyBarOriginOffset == null || middleOffset1 >= gpBeat.WhammyBarOriginOffset.Value)
                tremoloBar.AddPoint(ParseTremoloBarPosition(middleOffset1), ParseTremoloBarValue(gpBeat.WhammyBarMiddleValue.Value));
            if (gpBeat.WhammyBarOriginOffset == null || (middleOffset1 >= gpBeat.WhammyBarOriginOffset.Value && middleOffset2 > middleOffset1))
                tremoloBar.AddPoint(ParseTremoloBarPosition(middleOffset2), ParseTremoloBarValue(gpBeat.WhammyBarMiddleValue.Value));
        }

        if (gpBeat.WhammyBarDestinationOffset != null && gpBeat.WhammyBarDestinationOffset.Value < GpWhammyPosition)
            tremoloBar.AddPoint(ParseTremoloBarPosition(gpBeat.WhammyBarDestinationOffset.Value), ParseTremoloBarValue(gpBeat.WhammyBarDestinationValue.Value));

        tremoloBar.AddPoint(EffectTremoloBar.MaxPositionLength, ParseTremoloBarValue(gpBeat.WhammyBarDestinationValue.Value));
        return tremoloBar;
    }

    private static int ParseTremoloBarValue(int gpValue)
    {
        int value = JavaRound(gpValue * (1 / GpWhammySemitone));
        if (value > EffectTremoloBar.MaxValueLength) value = EffectTremoloBar.MaxValueLength;
        if (value < -EffectTremoloBar.MaxValueLength) value = -EffectTremoloBar.MaxValueLength;
        return value;
    }

    private static int ParseTremoloBarPosition(int gpPosition)
        => JavaRound(gpPosition * (EffectTremoloBar.MaxPositionLength / (float)GpWhammyPosition));

    private static EffectGrace? ParseGrace(GpifBeat? previousBeat, List<GpifNote>? previousGraceNotes,
        Duration graceDuration, GpifNote gpNote)
    {
        if (previousBeat == null || previousGraceNotes == null) return null;
        string? graceNoteType = previousBeat.GraceNotes;
        if (graceNoteType == null) return null;

        GpifNote? graceNote = null;
        foreach (var candidate in previousGraceNotes)
        {
            if (candidate.String == gpNote.String)
            {
                graceNote = candidate;
                break;
            }
        }
        if (graceNote == null) return null;

        var grace = new EffectGrace
        {
            OnBeat = graceNoteType == "OnBeat",
            Duration = graceDuration.Value switch
            {
                Duration.Sixteenth => EffectGrace.DurationSixteenth,
                Duration.ThirtySecond => EffectGrace.DurationThirtySecond,
                _ => EffectGrace.DurationSixtyFourth,
            },
            Transition = graceNote.BendEnabled
                ? EffectGrace.TransitionBend
                : graceNote.Slide
                    ? EffectGrace.TransitionSlide
                    : graceNote.Hammer
                        ? EffectGrace.TransitionHammer
                        : EffectGrace.TransitionNone,
            Dead = graceNote.MutedEnabled,
            Dynamic = ParseDynamic(previousBeat),
            Fret = graceNote.Fret,
        };
        return grace;
    }

    /// <summary>Java's Math.round(float): floor(v + 0.5), which differs
    /// from .NET banker's rounding on negative halves.</summary>
    private static int JavaRound(float value) => (int)Math.Floor(value + 0.5f);
}
