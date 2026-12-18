// KordTab Editor — combined standard-notation + tablature staff view.
//
// Layout and engraving: the layout styles spacings,
// the measure painter (clef / key-signature / time-signature painting, key
// positions SCORE_KEY_SHARP_POSITIONS / SCORE_KEY_FLAT_POSITIONS),
// the note painter (note-head fill rule, stems, dots, ties, accidentals,
// paintOfflineEffects / paintEffects: palm mute, let ring, vibrato,
// trill, fade-in, accents, bend, tremolo bar, slide, hammer, grace,
// harmonic and dead-note heads) and the voice painter (rests via
// the rest painter, beams). The effect-mark painters below (DrawBend,
// DrawVibratoWave, DrawSlide, DrawHammer, DrawTremoloBar, DrawFadeIn,
// DrawOfflineEffects and the grace-note painter) implement the named
// note-painter methods; see the
// LGPL-2.1 notice above them.
// The engraved path data lives in Views/KtPaintModels.cs.
//
// Deliberate differences, kept small: one Avalonia Control
// draws both staves (score and tab are painted in one layout too);
// measures wrap into systems by width; beams group consecutive
// eighth-or-shorter beats in a measure; the editor canvas is always white
// with black engraving, like the default look.
//
// Selection/navigation API (MoveSelection and friends) is used by
// MainWindow; all model edits go through SongEditor so they are
// undoable; the view has no direct-mutator API of its own, so no
// edit can bypass undo. String 1
// (highest pitch) is the top tab line.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using KordTab.FileFormats;
using KordTab.Models;

namespace KordTab.Views;

public class TabStaffView : Control
{
    // ---- layout styles ----
    // Score line spacing is the unit the paint models are scaled by
    // (paintTreble(x, y, scoreLineSpacing) etc.). Tab string spacing plays
    // the same role for the tab staff. The values are defaults at layout
    // scale 1: scoreLineSpacing 8, stringSpacing 10,
    // firstMeasureSpacing 20, measureLeft/RightSpacing 15,
    // repeatEndingSpacing 20, minScoreTabSpacing 20 (+ the 8 px of slack
    // inside the 5-space score slot = 28 effective below the staff span).
    private const double ScoreLineSpacing = NotationPitch.LineSpacing; // 8
    private const double ScoreStaffHeight = 4 * ScoreLineSpacing; // 5 lines
    private const double TabStringSpacing = 10;
    private const double ScoreTabGap = 34;
    // Clearance kept below the lowest notation ink before the top tab line:
    // the fret-number box on the top string extends ~9px above its string
    // line, so this also keeps the fret boxes clear of the note heads.
    private const double NoteClearanceBelow = 12;
    // Vertical breathing room around each system. TopMargin/SystemGap
    // are floors for the space before a system, but the clearance is
    // ADDITIVE once the above-staff stack (rising ink + text/ending/
    // chord/division lanes) outgrows the floor: taking the plain max
    // let the stack's exact height win, so chord charts landed flush
    // against the previous system's tab staff (measured 1px, with
    // bottom-string fret numbers running into the charts).
    // InterSystemClearance leaves roughly 14-18px of visible white
    // after those fret numbers; TopClearance keeps the first system's
    // charts off the canvas edge.
    private const double TopMargin = 40;
    private const double LeftMargin = 20;
    private const double RightMargin = 10;
    private const double SystemGap = 54;
    private const double InterSystemClearance = 24;
    private const double TopClearance = 12;
    // Section-marker lane ("Verse", "Chorus"). Whenever the tab is
    // shown the marker sits in this lane directly above the tab
    // staff's fret boxes, left-aligned at its measure's barline, and
    // the effect lanes shift up above it; only score-only view keeps
    // it in the above-staff stack, there being no tab to sit over.
    private const double MarkerLaneHeight = 15;
    private const double MeasurePadding = 15;
    // Band reserved above the score staff for alternate-ending brackets
 // when a system has an ending.
    private const double RepeatEndingHeight = 20;
 // Stem lengths, measured from the extreme head's centre (as TuxGuitar's
    // beam-group getY2 does): 4.0 spaces up, 3.5 spaces down. Verified
    // against TuxGuitar 2.1.1 renders: TG up-stems measured
    // exactly 4.0 staff-spaces on five single notes (steps 23-33), its
    // down-stem 3.5 spaces plus anti-alias tail. KordTab previously used
    // 3.5 up / 4.375 down — the down value came from dividing TG's
    // DOWN_OFFSET 35 by ScoreLineSpacing (8) instead of TG's 10-unit
    // spacing, and the up value understated TG's by half a space.
    private const double StemLengthUp = 4.0 * ScoreLineSpacing;
    private const double StemLengthDown = 3.5 * ScoreLineSpacing;

 // ---- Effect marks ------
 // Offline effect marks live in lanes, in the beat spacing
    // lane order (top to bottom): accent, heavy accent, tapping,
    // slapping, popping, palm mute, let ring, vibrato, trill, fade-in;
 // the pick-stroke lane sits
    // below them, and the bend lane below that, just above the tab.
 // Only lanes used by at least one
    // note in a system take up room. Where the lanes sit:
    // whenever the tab is shown they anchor above the tab (in the
    // score-to-tab gap when both staves are shown — the dynamic gap
    // grows to fit them, see SystemScoreTabGap — or in the space above
    // the tab staff in tab-only view); in score-only view the offline
 // lanes move above the score staff instead (the painters paint
    // paintOfflineEffects unconditionally; bends and the other tab
 // effects stay tab-only).
    private const double EffectTextSize = 11;
 // Pick-stroke lane height (STYLE_PICK_STROKE_SPACING, 8): the
    // up mark is exactly 8 tall, the down mark 6 plus its 2px bar.
    private const double PickStrokeLaneHeight = 8;
    // Tab fret-number size: fits the 10-unit string spacing the way
 // 7pt note font fits its own.
    private const double TabFontSize = 10;
    // The fret-number box on the top string extends this far above the
    // top tab line; the effect lanes sit above the box, not above the line.
    private const double FretBoxOverhang = 10;
    private const double BendLaneHeight = 14;
    private const double BendArrowWidth = 10;
    // Bend amplitude labels, indexed by quarter-tones (the sAmplitude
    // table). Bend points are in quarter-tones
    // (4 = a full whole-step bend), so the index is the raw movement
    // value.
    private static readonly string[] BendAmplitudes =
        { "", "1/4", "1/2", "3/4", "1", "1\u00BC", "1\u00BD", "1\u00BE", "2", "2\u00BC", "2\u00BD", "2\u00BE", "3" };

 // rendering text uses its default font, the generic sans
    // "Sans" (UIFontModel.DEFAULT_NAME), which resolves to the system default
    // sans on each OS. Match that: use Avalonia's default font family here,
    // not a named font. (The music glyphs are vector paths in KtPaintModels,
    // not a font, so they are unaffected.)
    private static readonly FontFamily StaffFontFamily = new FontFamily("Arial, Liberation Sans, sans-serif");

    // The canvas palette follows the app theme (AppTheme.CanvasFor):
    // black engraving on white paper for Light and Dark alike, deep
    // brown on book-page cream for Sepia. Resolved per access from
    // the control's actual variant, so a live theme switch recolours
    // the next render (the constructor invalidates on the change).
    private AppTheme.CanvasPalette Palette => AppTheme.CanvasFor(ActualThemeVariant);
    private Color Ink => Palette.Ink;
    private Color Paper => Palette.Paper;
    private Color StaffLine => Palette.StaffLine;
    private Color Faint => Palette.Faint;
    private Color Accent => Palette.Accent;
    private Color PlayCursor => Palette.PlayCursor;


    private Song? _song;
    private Beat? _selectedBeat;
    private Note? _selectedNote;
    private int _selectedString = 1;
    private int _selectedTrackIndex;
    private long _playbackPosition;
    // Whether the player is running (set by MainWindow): the caret is
 // hidden while playing (Caret.paintCaret) and a click
    // keeps the selection instead of replacing it.
    private bool _isPlaying;
    // Transport > Highlight Played Beat: highlight the beat the playback
    // cursor is inside, in addition to the 2 px cursor line.
    private bool _highlightPlayedBeat;

    // Multi-beat selection: the beats currently selected, in track order.
    // _selectedBeat is always the primary (last-clicked) beat; when only
    // one beat is selected the list holds just it, so single-beat
    // behaviour is unchanged. _selectionAnchor is the fixed end for
    // Shift-click / drag extension.
    private readonly List<Beat> _selectedBeats = new();
    private Beat? _selectionAnchor;
    private bool _dragSelecting;
    private bool _dragExtended;
    private Beat? _dragLastBeat;
 // Drag-selection threshold (EditorKit.isMinDragWidthReached):
    // the pointer must move at least this far in X from the press point
    // before a drag starts extending the selection. Set on press from the
    // narrowest beat width / 3.
    private Point _dragStartPoint;
    private double _dragThresholdPx;

    // Palette state (set by MainWindow's tool palettes): the duration and
    // velocity the next entered note gets, and the duration applied to the
    // selected beat when the palette is clicked. The caret ADOPTS these
 // from the beat it lands on (Caret.updateDuration), so
    // moving onto a half-note beat makes the palette show a half note.
    private int _selectedDurationValue = Duration.Quarter;
    private int _selectedVelocity = Velocities.Forte;

    /// <summary>Raised when Ctrl+wheel asks for a zoom step (+1 in, -1 out).</summary>
    public event EventHandler<int>? ZoomStepRequested;

 /// <summary>A score-staff edition click (mouse edition):
    /// create a note at the clicked pitch on the best free string, or
    /// delete the note whose pitch was clicked.</summary>
    public sealed class ScoreNoteEditEventArgs : EventArgs
    {
        public int MeasureIndex;
        public int BeatIndex;
        public int VoiceIndex;
        public int StringNumber;
        public int Fret;
        public bool IsDelete;
    }

    public event EventHandler<ScoreNoteEditEventArgs>? ScoreNoteEditRequested;

    private bool _showScore = true;
    private bool _showTab = true;

    // ---- View > Layout options (Tools > Layout dialog) ----------------------
    // MaxMeasuresPerSystem caps how many measures share one system (row);
    // null is the default automatic wrap by window width. ShowMarkers
    // hides the section-marker titles. Both are pure view state:
    // they change only the rendering, never the song.
    private int? _maxMeasuresPerSystem;
    private bool _showMarkers = true;
 // Compact spacing is default layout (DISPLAY_COMPACT):
    // beats packed at their duration widths instead of placed at
    // absolute time positions.
    private bool _compactLayout = true;

    // ---- Tools > Scale highlight --------------------------------------------
    // Pitch classes of the scale chosen in Tools > Scale, or null
    // when the highlight is off (the Scale dialog's checkbox,
    // default off). Pure view state, like the layout options above.
    private HashSet<int>? _scalePitchClasses;

    /// <summary>The voice the caret moves in (set by the window from its
    /// active-voice state): left/right caret movement skips beats where
 /// this voice does not take part, as caret does.</summary>
    public int ActiveVoiceIndex { get; set; }

    private List<MeasureLayout> _layout = new();

    public event EventHandler? SelectionChanged;

    public TabStaffView()
    {
        Focusable = true;
        ClipToBounds = true;
        // The canvas palette follows the theme variant; repaint when
        // it changes (the Settings dialog previews themes live).
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PointerExited += (_, _) =>
        {
            if (_hoverMeasure != null)
            {
                _hoverMeasure = null;
                InvalidateVisual();
            }
        };
    }

    public Song? Song
    {
        get => _song;
        set
        {
            _song = value;
            _selectedBeat = null;
            _selectedNote = null;
            _selectedString = 1;
            _selectedTrackIndex = 0;
            _selectedBeats.Clear();
            _selectionAnchor = null;
            InvalidateMeasure();
            InvalidateVisual();
            OnSelectionChanged();
        }
    }

    public int SelectedTrackIndex
    {
        get => _selectedTrackIndex;
        set
        {
            var count = _song?.Tracks.Count ?? 0;
            var clamped = count == 0 ? 0 : Math.Clamp(value, 0, count - 1);
            if (clamped == _selectedTrackIndex) return;
 // the reference keeps the caret position across track switches (the
 // caret is per-song; track-go actions move it via
            // to the same measure/beat). Preserve measure, beat and string
            // and re-resolve them on the new track instead of clearing the
            // selection and resetting the string to 1.
            int measureIndex = -1, beatIndex = -1;
            var oldTrack = CurrentTrack;
            if (_selectedBeat != null && oldTrack != null)
            {
                for (int m = 0; m < oldTrack.Measures.Count; m++)
                {
                    int b = oldTrack.Measures[m].Beats.IndexOf(_selectedBeat);
                    if (b >= 0) { measureIndex = m; beatIndex = b; break; }
                }
            }
            int keepString = _selectedString;
            _selectedTrackIndex = clamped;
            _selectedBeat = null;
            _selectedNote = null;
            _selectedBeats.Clear();
            _selectionAnchor = null;
            InvalidateMeasure();
            if (measureIndex >= 0 && beatIndex >= 0)
            {
                // ReselectBeat clamps the indices to the new track, so a
                // shorter track still lands on a valid beat.
                ReselectBeat(measureIndex, beatIndex, keepString);
            }
            else
            {
                _selectedString = 1;
                InvalidateVisual();
                OnSelectionChanged();
            }
        }
    }

    public Beat? SelectedBeat => _selectedBeat;
    public Note? SelectedNote => _selectedNote;
    public int SelectedString
    {
        get => _selectedString;
        set
        {
            _selectedString = Math.Clamp(value, 1, StringCount);
            InvalidateVisual();
            OnSelectionChanged();
        }
    }

    /// <summary>
    /// The selected beats as 0-based (measure, beat) positions on the
    /// current track, in track order. Empty when nothing is selected.
    /// </summary>
    public List<(int Measure, int Beat)> SelectedBeatPositions
    {
        get
        {
            var result = new List<(int Measure, int Beat)>();
            var track = CurrentTrack;
            if (track == null) return result;
            foreach (var beat in _selectedBeats)
            {
                for (var m = 0; m < track.Measures.Count; m++)
                {
                    int b = track.Measures[m].Beats.IndexOf(beat);
                    if (b >= 0) { result.Add((m, b)); break; }
                }
            }
            result.Sort(static (a, b) =>
            {
                int byMeasure = a.Measure.CompareTo(b.Measure);
                return byMeasure != 0 ? byMeasure : a.Beat.CompareTo(b.Beat);
            });
            return result;
        }
    }

    /// <summary>
    /// 0-based (first, last) measure spanned by the selection, or
    /// (-1, -1) when nothing is selected. The loop follows this range.
    /// </summary>
    public (int StartMeasure, int EndMeasure) SelectedMeasureRange
    {
        get
        {
            var positions = SelectedBeatPositions;
            if (positions.Count == 0) return (-1, -1);
            return (positions[0].Measure, positions[^1].Measure);
        }
    }

    /// <summary>Duration value (1/2/4/8/16/32/64) the Duration palette has selected.</summary>
    public int SelectedDurationValue
    {
        get => _selectedDurationValue;
        set { _selectedDurationValue = value; }
    }

 /// <summary>Velocity the Dynamic palette has selected (a Velocities constant).</summary>
    public int SelectedVelocity
    {
        get => _selectedVelocity;
        set { _selectedVelocity = value; }
    }

    public bool ShowScore
    {
        get => _showScore;
        set { if (_showScore != value) { _showScore = value; InvalidateMeasure(); InvalidateVisual(); } }
    }

    public bool ShowTab
    {
        get => _showTab;
        set { if (_showTab != value) { _showTab = value; InvalidateMeasure(); InvalidateVisual(); } }
    }

    /// <summary>Maximum measures per system (row), or null for automatic wrapping by width.</summary>
    public int? MaxMeasuresPerSystem
    {
        get => _maxMeasuresPerSystem;
        set
        {
            var clamped = value is > 0 ? value : null;
            if (_maxMeasuresPerSystem == clamped) return;
            _maxMeasuresPerSystem = clamped;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>Whether section-marker titles are drawn (just above the tab staff, or above the notation in score-only view).</summary>
    public bool ShowMarkers
    {
        get => _showMarkers;
        // The marker lane takes real layout room, so re-measure too.
        set { if (_showMarkers != value) { _showMarkers = value; InvalidateMeasure(); InvalidateVisual(); } }
    }

    /// <summary>Pitch classes tinted on the tab (Tools > Scale
    /// highlight), or null for no tint.</summary>
    public HashSet<int>? ScalePitchClasses
    {
        get => _scalePitchClasses;
        set { _scalePitchClasses = value; InvalidateVisual(); }
    }

 /// <summary>Compact spacing (default): beats packed at
    /// their duration widths. Off: beats placed at absolute time
 /// positions, proportional layout.</summary>
    public bool CompactLayout
    {
        get => _compactLayout;
        set { if (_compactLayout != value) { _compactLayout = value; InvalidateMeasure(); InvalidateVisual(); } }
    }

    public long PlaybackPosition
    {
        get => _playbackPosition;
        set
        {
            if (_playbackPosition != value)
            {
                _playbackPosition = value;
                InvalidateVisual();
            }
        }
    }

    /// <summary>Whether the player is running. While playing, the caret is
 /// hidden and a click keeps the selection (the reference behaviour).</summary>
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying != value) { _isPlaying = value; InvalidateVisual(); } }
    }

    /// <summary>Transport > Highlight Played Beat: highlight the beat the
    /// playback cursor is inside while playing.</summary>
    public bool HighlightPlayedBeat
    {
        get => _highlightPlayedBeat;
        set { if (_highlightPlayedBeat != value) { _highlightPlayedBeat = value; InvalidateVisual(); } }
    }

    public int MeasureCount => CurrentTrack?.Measures.Count ?? 0;

    public int SelectedMeasureNumber
    {
        get
        {
            if (_selectedBeat == null) return 0;
            var track = CurrentTrack;
            if (track == null) return 0;
            for (var i = 0; i < track.Measures.Count; i++)
                if (track.Measures[i].Beats.Contains(_selectedBeat)) return i + 1;
            return 0;
        }
    }

    /// <summary>1-based index of the selected beat within its measure, or 0.</summary>
    public int SelectedBeatIndex
    {
        get
        {
            if (_selectedBeat?.Measure == null) return 0;
            return _selectedBeat.Measure.Beats.IndexOf(_selectedBeat) + 1;
        }
    }

    public Track? CurrentTrack
    {
        get
        {
            if (_song == null || _song.Tracks.Count == 0) return null;
            var index = Math.Clamp(_selectedTrackIndex, 0, _song.Tracks.Count - 1);
            return _song.Tracks[index];
        }
    }

    public MeasureHeader? CurrentMeasureHeader
        => _selectedBeat?.Measure?.Header
            ?? (_song?.MeasureHeaders.Count > 0 ? _song.MeasureHeaders[0] : null);

    public string SelectionDescription
    {
        get
        {
            // The selected beat's duration is shown so the status bar names
            // it (e.g. "double-dotted quarter", "quintuplet 8th").
            string DurationSuffix()
            {
                var d = _selectedBeat?.Voices[0].Duration;
                return d == null ? "" : "  ·  " + d.DisplayName();
            }
            if (_selectedNote != null)
            {
                // On a drum track the status bar names the drum piece
                // ("Bass Drum 1 (36)"), not a fret.
                if (_selectedNote.Voice?.Beat?.Measure?.Track?.IsPercussion() == true)
                    return $"String {_selectedNote.String}, {DrumMap.Name(_selectedNote.Value)} ({_selectedNote.Value})" + DurationSuffix();
                var pitch = NotationPitch.PitchName(_selectedNote.MidiPitch, CurrentKeySignature);
                return $"String {_selectedNote.String}, fret {_selectedNote.Value} ({pitch})" + DurationSuffix();
            }
            if (_selectedBeat != null)
                return $"Measure {SelectedMeasureNumber}, beat {SelectedBeatIndex}, string {_selectedString} (no note)" + DurationSuffix();
            return "Nothing selected";
        }
    }

    public int CurrentKeySignature => _selectedBeat?.Measure?.EffectiveKeySignature ?? 0;

    public string KeySignatureDisplay => NotationPitch.KeySignatureName(CurrentKeySignature);

    public string TimeSignatureDisplay
    {
        get
        {
            var ts = CurrentMeasureHeader?.TimeSignature;
            return ts == null ? "4/4" : $"{ts.Numerator}/{ts.Denominator.Value}";
        }
    }

    public string TempoDisplay
    {
        get
        {
            var tempo = CurrentMeasureHeader?.Tempo;
            return tempo == null ? "120 BPM" : $"{tempo.QuarterValue} BPM";
        }
    }

    public string BeatPositionDisplay
    {
        get
        {
            if (_selectedBeat == null) return "—";
            var measure = _selectedBeat.Measure;
            int beatIndex = measure == null ? 0 : measure.Beats.IndexOf(_selectedBeat) + 1;
            int count = measure?.Beats.Count ?? 0;
            return $"Beat {beatIndex} of {count}";
        }
    }

    private int StringCount
    {
        get
        {
            var track = CurrentTrack;
            return track != null && track.Strings.Count > 0 ? track.Strings.Count : 6;
        }
    }

    /// <summary>Moves the selection by beats (Left/Right) or strings
    /// (Up/Down). Returns false when the selection did not move because it
    /// hit the start or end of the song (the caller may then create a new
 /// measure, as does). Left/Right cross
    /// measures (the beat list spans the whole track); Up/Down change only
    /// the string and WRAP around (Up from string 1 goes to the last
 /// string, Down from the last goes to string 1)'s
    /// Caret.moveUp/moveDown.</summary>
    public bool MoveSelection(int beatDelta, int stringDelta)
    {
        var beats = AllBeatsInOrder();
        if (beats.Count == 0) return false;

        if (beatDelta != 0)
        {
            var index = _selectedBeat == null ? -1 : beats.IndexOf(_selectedBeat);
 // Voice-aware movement (Caret moves within the
            // caret voice): step only to beats where the active voice
            // takes part, skipping beats that voice rests through.
            int step = beatDelta > 0 ? 1 : -1;
            for (int next = index + step; next >= 0 && next < beats.Count; next += step)
            {
                if (!VoiceParticipates(beats[next], ActiveVoiceIndex)) continue;
                SelectBeat(beats[next], keepNoteOnString: true);
                return true;
            }
            return false;
        }
        else if (stringDelta != 0)
        {
            // Wrap around the string count instead of clamping.
            _selectedString = (( _selectedString - 1 + stringDelta) % StringCount + StringCount) % StringCount + 1;
            if (_selectedBeat != null)
                SelectBeat(_selectedBeat, keepNoteOnString: true);
            else
                SelectBeat(beats[0], keepNoteOnString: true);
            return true;
        }
        return false;
    }

    private void SelectBeat(Beat beat, bool keepNoteOnString)
    {
        _selectedBeat = beat;
        _selectedNote = null;
        _selectedBeats.Clear();
        _selectedBeats.Add(beat);
        _selectionAnchor = beat;
        if (keepNoteOnString)
        {
            foreach (var note in AllNotes(beat))
            {
                if (note.String == _selectedString)
                {
                    _selectedNote = note;
                    break;
                }
            }
        }
 // Caret.updateDuration: the caret ADOPTS the new beat's
        // duration (and the selected note's velocity), so the Duration /
        // Dynamic palettes show what the caret is on instead of stale
        // state. The duration comes from the voice holding the selected
        // note, else voice 0; the velocity from the selected note (a
        // beat with no note on the caret string keeps the caret velocity).
        var voiceDuration = _selectedNote?.Voice?.Duration ?? beat.Voices[0].Duration;
        _selectedDurationValue = voiceDuration.Value;
        if (_selectedNote != null)
            _selectedVelocity = _selectedNote.Velocity;
        InvalidateVisual();
        OnSelectionChanged();
    }

    /// <summary>The full duration (value, dots, division) of the caret
    /// voice — the voice holding the selected note, else voice 0. MainWindow
    /// syncs the palette's dotted/double-dotted buttons from this.</summary>
    public Duration? SelectedDuration
        => _selectedBeat == null ? null
            : (_selectedNote?.Voice?.Duration ?? _selectedBeat.Voices[0].Duration);

    /// <summary>
    /// Selects the contiguous beats from <paramref name="from"/> to
    /// <paramref name="to"/> in track order (either direction), possibly
    /// spanning measures. The anchor stays fixed; the primary beat becomes
    /// <paramref name="to"/> (the end the user is dragging towards).
    /// </summary>
    public void SelectBeatRange(Beat from, Beat to)
    {
        var beats = AllBeatsInOrder();
        int fromIndex = beats.IndexOf(from);
        int toIndex = beats.IndexOf(to);
        if (fromIndex < 0 || toIndex < 0) return;
        int lo = Math.Min(fromIndex, toIndex);
        int hi = Math.Max(fromIndex, toIndex);
        _selectedBeats.Clear();
        for (int i = lo; i <= hi; i++) _selectedBeats.Add(beats[i]);
        _selectedBeat = to;
        _selectionAnchor = from;
        _selectedNote = null;
        foreach (var note in AllNotes(to))
        {
            if (note.String == _selectedString)
            {
                _selectedNote = note;
                break;
            }
        }
        InvalidateVisual();
        OnSelectionChanged();
    }

    /// <summary>
    /// Selects every beat in the current track, first beat of measure 1 to
 /// last beat of the last measure. This
    /// is what Ctrl+A / Edit &gt; Select All does. It never touches the
    /// clipboard — Select All never copies.
    /// </summary>
    public void SelectAllBeatsInTrack()
    {
        var beats = AllBeatsInOrder();
        if (beats.Count == 0) return;
        _selectedBeats.Clear();
        _selectedBeats.AddRange(beats);
        _selectionAnchor = beats[0];
        _selectedBeat = beats[0];
        _selectedNote = null;
        foreach (var note in AllNotes(_selectedBeat))
        {
            if (note.String == _selectedString)
            {
                _selectedNote = note;
                break;
            }
        }
        // Adopt the first beat's duration/velocity, as a caret move does.
        var voiceDuration = _selectedNote?.Voice?.Duration ?? _selectedBeat.Voices[0].Duration;
        _selectedDurationValue = voiceDuration.Value;
        if (_selectedNote != null)
            _selectedVelocity = _selectedNote.Velocity;
        InvalidateVisual();
        OnSelectionChanged();
    }

    /// <summary>
 /// Clears a multi-beat selection (Edit &gt; Select None):
 /// collapses the selection back to the single
    /// caret beat. The caret itself stays where it is.
    /// </summary>
    public void ClearMultiSelection()
    {
        if (_selectedBeat == null) return;
        _selectedBeats.Clear();
        _selectedBeats.Add(_selectedBeat);
        _selectionAnchor = _selectedBeat;
        InvalidateVisual();
        OnSelectionChanged();
    }

    /// <summary>
    /// Extends the selection from the anchor to the beat
    /// <paramref name="beatDelta"/> beats away from the caret
 /// (Shift+arrow, extend-selection* actions with
    /// KEEP_SELECTION). The anchor stays fixed; the caret moves and the
    /// range grows or shrinks to it. Returns false when the caret cannot
    /// move that way (start/end of the song).
    /// </summary>
    public bool ExtendSelection(int beatDelta)
    {
        var beats = AllBeatsInOrder();
        if (beats.Count == 0 || _selectionAnchor == null) return false;
        var index = _selectedBeat == null ? -1 : beats.IndexOf(_selectedBeat);
        int next = index + beatDelta;
        if (next < 0 || next >= beats.Count) return false;
        SelectBeatRange(_selectionAnchor, beats[next]);
        return true;
    }

    /// <summary>
    /// Extends the selection from the anchor to the first or last beat of
    /// the track (Extend Selection &gt; First / Last).
    /// </summary>
    public void ExtendSelectionToEnd(bool toLast)
    {
        var beats = AllBeatsInOrder();
        if (beats.Count == 0 || _selectionAnchor == null) return;
        SelectBeatRange(_selectionAnchor, toLast ? beats[^1] : beats[0]);
    }

    /// <summary>
    /// Extends the selection from the anchor to the first or last beat of
    /// the caret's measure (Extend Selection &gt; Previous / Next).
    /// </summary>
    public void ExtendSelectionToMeasureEdge(bool toNext)
    {
        if (_selectedBeat?.Measure == null || _selectionAnchor == null) return;
        var measure = _selectedBeat.Measure;
        if (measure.Beats.Count == 0) return;
        SelectBeatRange(_selectionAnchor, toNext ? measure.Beats[^1] : measure.Beats[0]);
    }

    /// <summary>Scrolls the enclosing ScrollViewer so the caret beat is
 /// visible (the reference follows the caret). A no-op when nothing is
    /// selected or the beat is already in view.</summary>
    public void ScrollToCaret()
    {
        if (_selectedBeat == null) return;
        // Find the enclosing ScrollViewer (the staff sits inside one).
        Visual? parent = this;
        ScrollViewer? scroller = null;
        while ((parent = parent.GetVisualParent()) != null)
        {
            if (parent is ScrollViewer sv) { scroller = sv; break; }
        }
        if (scroller == null) return;
        _layout = ComputeLayout(Bounds.Size);
        foreach (var measure in _layout)
        {
            foreach (var beatLayout in measure.Beats)
            {
                if (beatLayout.Beat != _selectedBeat) continue;
                var top = _showScore ? measure.Y - 6 : TabTopFor(measure) - 6;
                var bottom = _showTab ? TabBottomFor(measure) + 6 : measure.Y + ScoreStaffHeight + 6;
                // Transform the beat rect into the scroller's coordinates
                // (this accounts for the zoom LayoutTransform).
                var topLeft = this.TranslatePoint(new Point(beatLayout.XStart, top), scroller);
                var bottomRight = this.TranslatePoint(new Point(beatLayout.XEnd, bottom), scroller);
                if (topLeft == null || bottomRight == null) return;
                var rect = new Rect(topLeft.Value, bottomRight.Value);
                var offset = scroller.Offset;
                var viewport = scroller.Viewport;
                // The translated rect is in the scroller's VIEWPORT
                // space — TranslatePoint folds the current scroll
                // offset into the transform — so the visible band is
                // [0, viewport], an in-view rect needs no scroll, and
                // an out-of-view one shifts the offset by exactly the
                // hidden amount. (Comparing the rect against
                // scroller.Offset directly mixes the two spaces:
                // a click on an already-visible measure read as
                // "above the view" and the view jumped up by systems.)
                double x = offset.X, y = offset.Y;
                if (rect.Left < 0) x = offset.X + rect.Left;
                else if (rect.Right > viewport.Width) x = offset.X + (rect.Right - viewport.Width);
                if (rect.Top < 0) y = offset.Y + rect.Top;
                else if (rect.Bottom > viewport.Height) y = offset.Y + (rect.Bottom - viewport.Height);
                scroller.Offset = new Vector(Math.Max(0, x), Math.Max(0, y));
                return;
            }
        }
    }
    // The scroll offset the last playback follow set (or adopted after a
 // manual scroll); the reference suppresses the follow when the user has
    // scrolled since the last paint.
    private Vector? _lastFollowOffset;

    /// <summary>Scrolls so the measure containing the playback position
 /// is in view (playback follow in the vertical layout). If
    /// the user has scrolled manually since the last follow, the follow
    /// is skipped once and the manual offset becomes the new reference.
    /// A no-op when the played measure is already visible.</summary>
    public void ScrollToPlaybackPosition()
    {
        var track = CurrentTrack;
        if (track == null || _playbackPosition <= 0) return;
        Visual? parent = this;
        ScrollViewer? scroller = null;
        while ((parent = parent.GetVisualParent()) != null)
        {
            if (parent is ScrollViewer sv) { scroller = sv; break; }
        }
        if (scroller == null) return;
        if (_lastFollowOffset is { } last && scroller.Offset != last)
        {
            _lastFollowOffset = scroller.Offset;
            return;
        }
        _layout = ComputeLayout(Bounds.Size);
        foreach (var measure in _layout)
        {
            long mStart = measure.Measure.Header?.Start ?? 0;
            long mEnd = mStart;
            foreach (var beat in measure.Measure.Beats)
            {
                long beatEnd = beat.EffectiveStart;
                foreach (var v in beat.Voices) beatEnd = Math.Max(beatEnd, beat.EffectiveStart + v.Duration.GetTime());
                mEnd = Math.Max(mEnd, beatEnd);
            }
            if (_playbackPosition < mStart || _playbackPosition >= Math.Max(mEnd, mStart + 1)) continue;
            var topLeft = this.TranslatePoint(new Point(measure.X, measure.Y - measure.AboveScore), scroller);
            var bottomRight = this.TranslatePoint(
                new Point(measure.X + measure.Width, _showTab ? TabBottomFor(measure) : measure.ScoreBottom), scroller);
            if (topLeft == null || bottomRight == null) return;
            var rect = new Rect(topLeft.Value, bottomRight.Value);
            var offset = scroller.Offset;
            var viewport = scroller.Viewport;
            // Same viewport-space rule as ScrollToCaret: the
            // translated rect already has the scroll offset folded
            // in, so the visible band is [0, viewport] and the offset
            // shifts by exactly the hidden amount (comparing against
            // scroller.Offset mixed the spaces and dragged the view
            // away from the played measure — see ScrollToCaret).
            double x = offset.X, y = offset.Y;
            if (rect.Left < 0) x = offset.X + rect.Left;
            else if (rect.Right > viewport.Width) x = offset.X + (rect.Right - viewport.Width);
            if (rect.Top < 0) y = offset.Y + rect.Top;
            else if (rect.Bottom > viewport.Height) y = offset.Y + (rect.Bottom - viewport.Height);
            var newOffset = new Vector(Math.Max(0, x), Math.Max(0, y));
            scroller.Offset = newOffset;
            _lastFollowOffset = newOffset;
            return;
        }
    }

    /// <summary>Selects the beat containing a tick (the last beat at or
    /// before it): used when playback stops, so the caret lands where
    /// playback stopped.</summary>
    public void SelectBeatAtTick(long tick)
    {
        var beats = AllBeatsInOrder();
        Beat? target = null;
        foreach (var beat in beats)
        {
            long start = beat.EffectiveStart;
            long length = 0;
            foreach (var v in beat.Voices) length = Math.Max(length, v.Duration.GetTime());
            if (tick >= start && tick < start + Math.Max(1, length)) { target = beat; break; }
            if (start > tick) break;
            target = beat;
        }
        if (target != null) SelectBeat(target, keepNoteOnString: true);
    }

    /// <summary>
    /// Re-resolves the selection by (0-based) measure / beat / string index,
    /// looking the beat up fresh from the current song. Used after undo/redo
    /// and structural edits, which replace the Beat/Note objects the view
    /// was holding — the old references go stale, the indices stay valid.
    /// Clamps to the nearest valid beat; clears the selection when the
    /// track has no beats at all.
    /// </summary>
    public void ReselectBeat(int measureIndex, int beatIndex, int stringNumber)
    {
        var track = CurrentTrack;
        if (track == null || track.Measures.Count == 0)
        {
            _selectedBeat = null;
            _selectedNote = null;
            InvalidateVisual();
            OnSelectionChanged();
            return;
        }
        measureIndex = Math.Clamp(measureIndex, 0, track.Measures.Count - 1);
        var measure = track.Measures[measureIndex];
        if (measure.Beats.Count == 0)
        {
            _selectedBeat = null;
            _selectedNote = null;
            InvalidateVisual();
            OnSelectionChanged();
            return;
        }
        beatIndex = Math.Clamp(beatIndex, 0, measure.Beats.Count - 1);
        _selectedString = Math.Clamp(stringNumber, 1, StringCount);
        SelectBeat(measure.Beats[beatIndex], keepNoteOnString: true);
    }

    private static IEnumerable<Note> AllNotes(Beat beat)
    {
        foreach (var voice in beat.Voices)
            foreach (var note in voice.Notes)
                yield return note;
    }

    private List<Beat> AllBeatsInOrder()
    {
        var result = new List<Beat>();
        var track = CurrentTrack;
        if (track == null) return result;
        foreach (var measure in track.Measures)
            result.AddRange(measure.Beats);
        return result;
    }

    private void OnSelectionChanged() => SelectionChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Re-measure and repaint (used after palette/menu edits that
    /// change durations, effects or ties without changing the selection).</summary>
    public void RefreshView()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    // ---- Demo song ----------------------------------------------------------

    /// <summary>The song the editor opens with: "Greensleeves", the
    /// traditional English melody (public domain, in print since 1580)
    /// in an original fingerstyle arrangement for guitar and bass,
    /// credited to Traditional in the song's own metadata. It ships as
    /// an ordinary native .tg file embedded in the assembly
    /// (Assets/Greensleeves.tg, see KordTab.csproj) and is loaded
    /// through the same reader File &gt; Open uses, so the demo is a real
    /// song in every respect — and editing the demo means editing that
    /// file, not this code. If the embedded copy ever fails to load,
    /// the editor opens on a new empty song instead of failing to
    /// start.</summary>
    public static Song CreateDemoSong()
    {
        try
        {
            using var stream = typeof(TabStaffView).Assembly
                .GetManifestResourceStream("KordTab.Assets.Greensleeves.tg");
            if (stream != null)
            {
                var song = new KtFileFormat().Read(stream);
                // The same tidy-up LoadSong gives an opened file (a
                // no-op for Greensleeves, whose measures are all full).
                SongManager.AutoCompleteEmptyMeasures(song);
                return song;
            }
        }
        catch (Exception)
        {
            // Fall through to a new song: a broken demo must never
            // stop the editor opening.
        }
        return SongManager.NewSong();
    }

    // ---- Layout -------------------------------------------------------------
    // One system (row) holds as many measures as fit; each system starts a
    // new row with clef + key + time signature on its first measure
 // (the measure painter.paintClef / paintKeySignature / time signature, which
    // paint on the first measure of a system and when the value changes).

    private sealed class BeatLayout
    {
        public required Beat Beat;
        public double XStart;
        public double XEnd;
        public double CenterX => (XStart + XEnd) / 2;
    }

    private sealed class MeasureLayout
    {
        public required Measure Measure;
        public required int Number;
        public double X;
        public double Y; // score staff top (or tab top when score hidden)
        public double Width;
        public double HeaderWidth;
        public bool FirstInSystem;
        public bool IsLast;
        // Score-to-tab gap for this measure's system. The gap is per system
        // (all measures in a system share one tab staff), and is sized to
        // fit the lowest notation note in the system; see ComputeLayout.
        public double ScoreTabGap = TabStaffView.ScoreTabGap;
        public List<BeatLayout> Beats { get; } = new();
        // Header parts actually painted for this measure (the spacing
        // accounting); the clef/key glyphs are drawn at the reserved
        // positions these describe.
        public double ClefPart;
        public double KeyPart;
        public bool TempoPainted;
        public bool TripletPainted;
        // Beam groups for this measure, by (beat, voice index).
        public Dictionary<(Beat, int), BeatGroupInfo> Groups = new();
        // Lyric syllable index of this measure's first beat, or -1 when
 // the track's lyrics do not cover this measure.
        public int LyricIndex = -1;
        // Height of the lyric band under the tab staff (0 or 10).
        public double LyricBand;
        // Space reserved above the score staff top for this system
        // (text/ending/chord/division lanes, the marker lane in
        // score-only view, tempo marks, and
        // notation ink that rises above the staff).
        public double AboveScore;
        public double MarkerLaneTop;
        public double TextLaneTop;
        public double EndingBandTop;
        public double ChordBandTop;
        public double Div1LaneTop;
        // Absolute Y of the voice-1 (division type 2) tuplet bracket
        // line: below this measure's lowest notation ink, in the space
        // SystemScoreTabGap reserves for it. Set by the layout pass.
        public double Div2LaneTop;
        // Lowest notation ink of this measure as an offset from the
        // score staff top, including the tuplet-lane margin below it
        // (the same value Div2LaneTop is derived from). Captured during
        // layout, while the layout's Y is still 0; the score-only
        // system spacing in ComputeLayout and LayoutHeight read it
        // back, because LowestNotationInkBottom cannot be re-run once
        // Y is assigned (its beam terms read the layout's Y).
        public double LowestInkOffset;

        public double ScoreTop => Y;
        public double ScoreBottom => Y + ScoreStaffHeight;
        public double ScoreMiddle => Y + ScoreStaffHeight / 2;
        // TabTop/TabBottom depend on the track's string count; computed by
        // the view (TabTopFor/TabBottomFor) rather than stored here.
    }

    private static double TabHeightFor(int stringCount) => Math.Max(0, (stringCount - 1)) * TabStringSpacing;

    private double SystemHeight(int stringCount, double scoreTabGap)
    {
        var h = 0.0;
        if (_showScore) h += ScoreStaffHeight;
        if (_showScore && _showTab) h += scoreTabGap;
        if (_showTab) h += TabHeightFor(stringCount);
        return h;
    }

    private double SystemHeightFor(MeasureLayout m) => SystemHeight(StringCount, m.ScoreTabGap) + m.LyricBand;

    /// <summary>
    /// Lowest (largest Y) extent of the notation ink for a measure, as an
    /// offset from the score staff top (the layout's Y is still 0 when
    /// this runs). Accounts for note-head bottoms, down-stem beam lines
    /// (per the measure's beam groups), tie arcs below up-stem heads,
    /// staccato dots and tremolo-picking slashes beyond a down stem (or
    /// below the lowest head for whole notes), and grace heads. Returns
    /// the score staff bottom when the measure has no below-staff ink.
    /// Uses the measure's own key signature, like the notes are spelled.
    /// </summary>
    private double LowestNotationInkBottom(MeasureLayout layout)
    {
        var measure = layout.Measure;
        var key = measure.EffectiveKeySignature;
        var isPercussion = measure.Track?.IsPercussion() == true;
        var lowest = ScoreStaffHeight; // no below-staff ink yet
        var beatLayouts = new Dictionary<Beat, BeatLayout>();
        foreach (var bl in layout.Beats) beatLayouts[bl.Beat] = bl;
        double StemX(Beat b, bool up) => beatLayouts.TryGetValue(b, out var bl)
            ? bl.CenterX + (up ? 4.8 : -4.8) : 0;
        double BeamY(BeatGroupInfo g, Beat b, bool up) => GroupBeamY(g, layout, StemX(b, up),
            StemX(g.Beats[0], up), StemX(g.Beats[^1], up));
        foreach (var beatLayout in layout.Beats)
        {
            var beat = beatLayout.Beat;
            if (beat.IsRestBeat) continue;
            for (var voiceIndex = 0; voiceIndex < 2; voiceIndex++)
            {
                var voice = beat.Voices[voiceIndex];
                if (voice.Notes.Count == 0) continue;
                layout.Groups.TryGetValue((beat, voiceIndex), out var group);
                var up = group?.Direction != Voice.DirectionDown;
                double? bottomY = null;
                foreach (var note in voice.Notes)
                {
                    if (NoScoreNotation(note, isPercussion)) continue;
                    var step = ScoreStep(note, key);
                    var y = NotationPitch.StaffY(0, step);
                    // Note head bottom (the head is ~0.9 spacings tall,
                    // centred on y).
                    lowest = Math.Max(lowest, y + ScoreLineSpacing / 2);
                    bottomY = bottomY == null ? y : Math.Max(bottomY.Value, y);
                    // A tie on an up-stem group bulges below the head.
                    if (note.TiedNote && up)
                        lowest = Math.Max(lowest, y + ScoreLineSpacing + 2);
                }
                // A down stem ends at the group's beam line (plus the
                // flag overhang for an unbeamed note).
                if (!up && bottomY != null && voice.Duration.Value >= Duration.Half)
                {
                    var beamY = group != null ? BeamY(group, beat, false)
                        : bottomY.Value + StemLengthDown;
                    lowest = Math.Max(lowest, beamY + 2.2);
                }
 // Effect ink below the staff (the note painter paints these beyond
                // the stem end, or below the lowest head for stemless notes):
                // staccato dot, tremolo-picking slashes, grace-note head.
                var hasStaccato = voice.Notes.Exists(n => n.Effect.Staccato);
                EffectTremoloPicking? tremoloPicking = null;
                foreach (var n in voice.Notes)
                    if (n.Effect.TremoloPicking != null) { tremoloPicking = n.Effect.TremoloPicking; break; }
                if (voice.Duration.Value >= Duration.Half)
                {
                    if (!up && bottomY != null)
                    {
                        var beamY = group != null ? BeamY(group, beat, false)
                            : bottomY.Value + StemLengthDown;
                        if (hasStaccato)
                            lowest = Math.Max(lowest, beamY + 4 + 3);
                        if (tremoloPicking != null)
                        {
                            var slashes = TremoloPickingSlashCount(tremoloPicking.Duration.Value);
                            if (slashes > 0)
                                lowest = Math.Max(lowest, bottomY.Value + ScoreLineSpacing + 4 + (slashes - 1) * 4 + 2);
                        }
                    }
                }
                else if (hasStaccato && bottomY != null)
                {
                    // Whole note: staccato dot below the lowest head.
                    lowest = Math.Max(lowest, bottomY.Value + ScoreLineSpacing + 2 + 3);
                }
                foreach (var note in voice.Notes)
                {
                    if (!note.Effect.IsGrace) continue;
                    if (NoScoreNotation(note, isPercussion)) continue;
 // The grace head sits ~13 below its head (the note painter
                    // paintGrace draws it at the main note's staff height).
                    var step = ScoreStep(note, key);
                    var y = NotationPitch.StaffY(0, step);
                    lowest = Math.Max(lowest, y + 13);
                }
            }
        }
        return lowest;
    }

    /// <summary>
    /// Height of the notation ink rising above the score staff top for a
    /// measure (0 when nothing does): note-head tops, up-stem beam lines
    /// and flag overhangs, staccato dots beyond an up-stem beam, and the
 /// Hi-hat modifier marks above drum heads. The layout reserves this
    /// through its SCORE_UP_LINES track spacing; KordTab folds it into
    /// the space above the staff (see ComputeLayout).
    /// </summary>
    private double HighestNotationInkAbove(MeasureLayout layout)
    {
        var measure = layout.Measure;
        var key = measure.EffectiveKeySignature;
        var isPercussion = measure.Track?.IsPercussion() == true;
        var highest = 0.0; // smallest offset from the score top so far
        var beatLayouts = new Dictionary<Beat, BeatLayout>();
        foreach (var bl in layout.Beats) beatLayouts[bl.Beat] = bl;
        double StemX(Beat b, bool up) => beatLayouts.TryGetValue(b, out var bl)
            ? bl.CenterX + (up ? 4.8 : -4.8) : 0;
        foreach (var beatLayout in layout.Beats)
        {
            var beat = beatLayout.Beat;
            if (beat.IsRestBeat) continue;
            for (var voiceIndex = 0; voiceIndex < 2; voiceIndex++)
            {
                var voice = beat.Voices[voiceIndex];
                if (voice.Notes.Count == 0) continue;
                layout.Groups.TryGetValue((beat, voiceIndex), out var group);
                var up = group?.Direction != Voice.DirectionDown;
                foreach (var note in voice.Notes)
                {
                    if (NoScoreNotation(note, isPercussion)) continue;
                    var step = ScoreStep(note, key);
                    var y = NotationPitch.StaffY(0, step);
                    highest = Math.Min(highest, y - ScoreLineSpacing / 2);
                    if (isPercussion)
                    {
                        // Hi-hat marks sit ~1.4 spacings above the head;
                        // the circle-around ring ~0.8 spacings.
                        if (DrumMap.HatMarkFor(note.Value) != HatMark.None)
                            highest = Math.Min(highest, y - 1.45 * ScoreLineSpacing);
                        if (DrumMap.HasCircleAround(note.Value))
                            highest = Math.Min(highest, y - 0.8 * ScoreLineSpacing);
                    }
                }
                if (up && group != null && voice.Duration.Value >= Duration.Half)
                {
                    var beamY = GroupBeamY(group, layout, StemX(beat, true),
                        StemX(group.Beats[0], true), StemX(group.Beats[^1], true));
                    highest = Math.Min(highest, beamY - 2.2);
                    if (voice.Notes.Exists(n => n.Effect.Staccato))
                        highest = Math.Min(highest, beamY - 4 - 3);
                }
            }
        }
        return Math.Max(0, -highest);
    }

    /// <summary>
    /// Dynamic score-to-tab gap for one system: the tab is pushed down so the
    /// lowest notation ink (note heads below the staff, down stems, ties,
    /// staccato dots, tremolo-picking slashes, grace heads) clears the top
    /// tab line and the fret-number boxes, with a small margin — and, when
    /// the system uses any gap effect marks, so the marks themselves clear
    /// the notation ink: the lanes sit above the fret boxes, so the gap
    /// also has to cover the fret-box overhang plus the lane stack.
    /// Never less than the fixed ScoreTabGap. Only applies when both
    /// staves are shown.
    /// </summary>
    // Vertical room the voice-1 tuplet bracket lane takes below the
    // lowest notation ink: the line sits 8 under the ink with the
    // number centred on it, so the lane spans ~15 under the ink;
    // 20 leaves a margin before the tab-side clearance begins.
    private const double Div2LaneHeight = 20;

    private static bool HasVoiceTuplet(MeasureLayout layout, int voiceIndex)
        => layout.Groups.Values.Any(g => g.VoiceIndex == voiceIndex
            && g.Beats.Any(b => IsTuplet(b.Voices[voiceIndex].Duration)));

    // Whether a system needs the section-marker lane at all. An
    // empty-titled marker draws nothing, so it reserves nothing.
    // Shared by the gap computation, the layout pass and Render so
    // the three always agree on the lane.
    private bool SystemHasMarker(IEnumerable<Measure> measures)
        => _showMarkers && measures.Any(m => !string.IsNullOrEmpty(m.Marker?.Title));

    private double SystemScoreTabGap(List<MeasureLayout> system)
    {
        if (!_showScore || !_showTab) return ScoreTabGap;
        var lowestInk = ScoreStaffHeight;
        foreach (var layout in system)
            lowestInk = Math.Max(lowestInk, LowestNotationInkBottom(layout));
        // A voice-1 tuplet bracket hangs below the lowest ink (its own
        // lane, like the voice-0 bracket's lane above the staff), so
        // the tab must clear the bracket as well as the ink.
        bool anyDiv2 = system.Any(l => HasVoiceTuplet(l, 1));
        double belowInk = lowestInk + (anyDiv2 ? Div2LaneHeight : 0);
        // Tab top must sit NoteClearanceBelow under the lowest ink; the gap
        // is measured from the score staff bottom.
        var needed = belowInk + NoteClearanceBelow - ScoreStaffHeight;
        var (used, hasBend, hasPickStroke) = SystemEffectUsage(system.Select(l => l.Measure));
        var zoneHeight = EffectZoneHeight(used, hasBend, hasPickStroke);
        // The section marker lives in this gap too, in its own lane
        // directly above the fret boxes with the effect lanes above
        // it, so a marked system reserves that lane as well.
        double markerHeight = SystemHasMarker(system.Select(l => l.Measure)) ? MarkerLaneHeight : 0;
        if (zoneHeight > 0 || markerHeight > 0)
        {
            // The lane stack sits above the fret boxes, and its top must
            // clear the lowest notation ink by the same margin.
            needed = Math.Max(needed,
                belowInk + NoteClearanceBelow + FretBoxOverhang + markerHeight + zoneHeight
                    - ScoreStaffHeight);
        }
        return Math.Max(ScoreTabGap, needed);
    }

    // ---- Effect lanes -------------------------------------------------------
 // One lane per offline effect type, in the beat spacing order. The bend
    // lane is separate and sits below them all, just above the tab.

    private enum EffectLane
    {
        Accent, HeavyAccent, HarmonicText, Tapping, Slapping, Popping,
        PalmMute, LetRing, Vibrato, Trill, FadeIn,
    }

    private static readonly EffectLane[] LaneOrder =
    {
        EffectLane.Accent, EffectLane.HeavyAccent, EffectLane.HarmonicText,
        EffectLane.Tapping, EffectLane.Slapping, EffectLane.Popping,
        EffectLane.PalmMute, EffectLane.LetRing, EffectLane.Vibrato,
        EffectLane.Trill, EffectLane.FadeIn,
    };

    private static double LaneHeight(EffectLane lane) => lane switch
    {
        EffectLane.Accent or EffectLane.HeavyAccent => 7,
        EffectLane.Vibrato => 7,
        EffectLane.FadeIn => 9,
        _ => 12, // text lanes: harmonic key, T/S/P, P.M, L.R, Tr
    };

 /// <summary>Offline lanes a note's effects use, in the beat spacing order.
 /// The harmonic text lane is mark when the score is hidden;
    /// with the score shown the diamond head is the mark instead, so the
    /// lane is only used when the score is hidden (and the lanes are only
    /// drawn when both staves are shown, so it never activates in practice
 /// — it is kept so the lane order matches the beat spacing).</summary>
    private static List<EffectLane> OfflineLanesFor(NoteEffect effect, bool showScore)
    {
        var lanes = new List<EffectLane>();
        if (effect.AccentuatedNote) lanes.Add(EffectLane.Accent);
        if (effect.HeavyAccentuatedNote) lanes.Add(EffectLane.HeavyAccent);
        if (effect.IsHarmonic && !showScore) lanes.Add(EffectLane.HarmonicText);
        if (effect.Tapping) lanes.Add(EffectLane.Tapping);
        if (effect.Slapping) lanes.Add(EffectLane.Slapping);
        if (effect.Popping) lanes.Add(EffectLane.Popping);
        if (effect.PalmMute) lanes.Add(EffectLane.PalmMute);
        if (effect.LetRing) lanes.Add(EffectLane.LetRing);
        if (effect.Vibrato) lanes.Add(EffectLane.Vibrato);
        if (effect.IsTrill) lanes.Add(EffectLane.Trill);
        if (effect.FadeIn) lanes.Add(EffectLane.FadeIn);
        return lanes;
    }

    /// <summary>Which offline lanes a set of measures uses, and whether
    /// the pick-stroke and bend lanes are needed (pick strokes and bends
    /// are beat/note properties, collected alongside). Shared by the gap
    /// computation and the lane layout in Render so the two always
    /// agree.</summary>
    private (HashSet<EffectLane> Used, bool HasBend, bool HasPickStroke) SystemEffectUsage(IEnumerable<Measure> measures)
    {
        var used = new HashSet<EffectLane>();
        var hasBend = false;
        var hasPickStroke = false;
        foreach (var measure in measures)
            foreach (var beat in measure.Beats)
            {
                if (beat.PickStroke.Direction != PickStroke.None) hasPickStroke = true;
                foreach (var note in AllNotes(beat))
                {
                    foreach (var lane in OfflineLanesFor(note.Effect, _showScore)) used.Add(lane);
                    if (note.Effect.IsBend) hasBend = true;
                }
            }
        return (used, hasBend, hasPickStroke);
    }

    /// <summary>Total height of an effect zone: the offline lanes, then
 /// the pick-stroke lane, then the bend lane.</summary>
    private static double EffectZoneHeight(HashSet<EffectLane> used, bool hasBend, bool hasPickStroke)
    {
        var h = 0.0;
        foreach (var lane in used) h += LaneHeight(lane);
        if (hasPickStroke) h += PickStrokeLaneHeight;
        if (hasBend) h += BendLaneHeight;
        return h;
    }

    /// <summary>Absolute Y (top) of each used lane for one system, plus
    /// the pick-stroke and bend lane tops. Lanes pack from the top of
 /// the zone in the beat spacing / the track spacing order; the bend lane
    /// is last, directly above the zone's bottom edge.</summary>
    private sealed class EffectLaneLayout
    {
        public double ZoneHeight;
        public bool HasBend;
        public double BendLaneTop;
        public bool HasPickStroke;
        public double PickStrokeTop;
        public Dictionary<EffectLane, double> LaneTop { get; } = new();
    }

    private static EffectLaneLayout BuildEffectLaneLayout(HashSet<EffectLane> used, bool hasBend,
        bool hasPickStroke, double zoneBottom)
    {
        var layout = new EffectLaneLayout { HasBend = hasBend, HasPickStroke = hasPickStroke };
        layout.ZoneHeight = EffectZoneHeight(used, hasBend, hasPickStroke);
        var y = zoneBottom - layout.ZoneHeight;
        foreach (var lane in LaneOrder)
        {
            if (!used.Contains(lane)) continue;
            layout.LaneTop[lane] = y;
            y += LaneHeight(lane);
        }
        if (hasPickStroke) layout.PickStrokeTop = y;
        y += hasPickStroke ? PickStrokeLaneHeight : 0;
        if (hasBend) layout.BendLaneTop = y;
        return layout;
    }

    // Lane layouts for the systems in the current render, keyed by the
    // system's score staff top (measure.Y); built in Render.
    private Dictionary<double, EffectLaneLayout> _effectLanes = new();

    // Run rendering role of one (beat, voice) in the current render,
    // for the two lane effects that render runs (let ring and palm
    // mute); built in Render from LetRingRuns, per system, one map
    // per effect.
    private enum RunSegmentKind { Singleton, RunStart, RunMember }

    private readonly record struct RunSegment(RunSegmentKind Kind, double LineEndX);

    private Dictionary<(Beat, int), RunSegment> _letRingSegments = new();

    private Dictionary<(Beat, int), RunSegment> _palmMuteSegments = new();

 /// <summary>Tremolo-picking slashes: one for an 8th, two
 /// for a 16th, and so on — the loop in the note painter doubles from EIGHTH
    /// up to the picking duration.</summary>
    private static int TremoloPickingSlashCount(int durationValue)
    {
        var count = 0;
        for (var v = Duration.Eighth; v <= durationValue; v *= 2) count++;
        return count;
    }

 /// <summary>Bend movements, ported from EffectBend.updateMovements():
    /// one entry per bend or release, in quarter-tones (the point unit;
    /// 4 = a full bend); negative = release from that value. Empty = hold
    /// (no direction change between the points).</summary>
    private static List<int> BendMovements(EffectBend bend)
    {
        var movements = new List<int>();
        var points = bend.Points;
        if (points.Count < 2) return movements;
        var start = points[0].Value;
        var current = points[1].Value;
        for (var i = 2; i < points.Count; i++)
        {
            var next = points[i].Value;
            if ((next - current) * (current - start) < 0)
            {
                movements.Add(current - start > 0 ? current : -start);
                start = current;
            }
            current = next;
        }
        if (current - start > 0) movements.Add(current);
        else if (current - start < 0) movements.Add(-start);
        return movements;
    }

 /// <summary>the layout.getDurationWidth table, indexed by
    /// base value: {whole 30, half 25, quarter 21, eighth 20, 16th 19,
 /// 32nd 18}; the 64th falls off the end of table and takes the
    /// last entry. In compact mode this IS the beat width; in
    /// proportional mode it is the width the shortest duration in a
    /// measure gets, everything else scaling linearly in time.</summary>
    private static double BaseDurationWidth(int durationValue) => durationValue switch
    {
        Duration.Whole => 30.0,
        Duration.Half => 25.0,
        Duration.Quarter => 21.0,
        Duration.Eighth => 20.0,
        Duration.Sixteenth => 19.0,
        Duration.ThirtySecond => 18.0,
        Duration.SixtyFourth => 18.0,
        _ => 21.0,
    };

 /// <summary>Width of one quarter note in a measure (
 /// the measure painter.quarterSpacing = the layout.getSpacingForQuarter
    /// (minDuration)): scaled from the measure's shortest duration so the
    /// shortest note keeps its base width and every other beat is linear
    /// in time.</summary>
    private static double QuarterWidthFor(Measure measure)
    {
        long shortest = long.MaxValue;
        int shortestValue = Duration.Quarter;
        foreach (var beat in measure.Beats)
        {
            var d = BeatDuration(beat);
            long t = d.GetPreciseTime();
            if (t > 0 && t < shortest)
            {
                shortest = t;
                shortestValue = d.Value;
            }
        }
        if (shortest == long.MaxValue) return BaseDurationWidth(Duration.Quarter);
        // quarterWidth = (quarterTime / shortestTime) * baseWidth(shortest),
        // indexing the base width by the shortest duration's base value,
 // dots and division included in the
        // time but not in the index.
        double quarterPrecise = Duration.WholePreciseDuration / 4.0;
        return quarterPrecise / shortest * BaseDurationWidth(shortestValue);
    }

    private static Duration BeatDuration(Beat beat)
    {
        if (!beat.Voices[0].IsRestVoice || beat.Voices[1].IsRestVoice) return beat.Voices[0].Duration;
        return beat.Voices[1].Duration;
    }

 /// <summary>The parts of a measure header, the measure-header logic's
    /// spacing getters: each part is charged only when it is painted —
    /// clef/key/time at a system start or on a change, tempo and
    /// triplet-feel on the first header or a change.</summary>
    private readonly record struct HeaderParts(
        double Total, double ClefPart, double KeyPart,
        bool TempoPainted, bool TripletPainted, bool ClefPainted, bool TimePainted);

    private HeaderParts ComputeHeaderParts(Measure measure, Measure? prevMeasure, bool firstInSystem)
    {
        var header = measure.Header;
        var prev = prevMeasure?.Header;
        if (!_showScore)
        {
            // Tab-only: no clef/key/tempo is painted, but the time
 // signature IS painted on the tab staff (the measure painter
            // .paintTimeSignature's tablature branch), so its width is
            // still charged when it would be painted.
            bool tabTimePainted = _showTab && (firstInSystem || prevMeasure == null || header == null || prev == null
                || header.TimeSignature.Numerator != prev.TimeSignature.Numerator
                || header.TimeSignature.Denominator.Value != prev.TimeSignature.Denominator.Value);
            return new HeaderParts(tabTimePainted ? 25 + 10 : 0, 0, 0, false, false, false, tabTimePainted);
        }
        bool tempoPainted = header != null && (prev == null
            || header.Tempo.QuarterValue != prev.Tempo.QuarterValue
            || header.Tempo.Base != prev.Tempo.Base
            || header.Tempo.Dotted != prev.Tempo.Dotted);
 // the measure-header logic.calculateMeasureChanges: the first header
        // paints the triplet feel only when one is set; later headers
        // paint it on any change (including back to none).
        bool tripletPainted = header != null && (prev == null
            ? header.TripletFeel != MeasureHeader.TripletFeelNone
            : header.TripletFeel != prev.TripletFeel);
        double tempoPart = (tempoPainted ? 45 : 0) + (tripletPainted ? 55 : 0);

        bool clefPainted = firstInSystem || prevMeasure == null || measure.Clef != prevMeasure.Clef;
        double clefPart = clefPainted ? 46 : 0; // round(16 * scale) + clefSpacing 30
        int key = measure.EffectiveKeySignature;
        int prevKey = prevMeasure?.EffectiveKeySignature ?? 0;
        int keyCount = key == 0 ? 0 : key <= 7 ? key : key - 7;
        int prevCount = prevKey == 0 ? 0 : prevKey <= 7 ? prevKey : prevKey - 7;
        bool keyPainted = firstInSystem || prevMeasure == null || key != prevKey;
        double keyPart = keyPainted && keyCount + prevCount > 0
            ? 6.0 * (keyCount + prevCount) + 15 : 0;
        bool timePainted = firstInSystem || prevMeasure == null || header == null || prev == null
            || header.TimeSignature.Numerator != prev.TimeSignature.Numerator
            || header.TimeSignature.Denominator.Value != prev.TimeSignature.Denominator.Value;
        double timePart = timePainted ? 25 : 0; // round(10 * scale) + timeSignatureSpacing 15
        // getFirstNoteSpacing = max(tempo + tripletFeel, clef + key + time + firstNoteSpacing 10)
        double total = Math.Max(tempoPart, clefPart + keyPart + timePart + 10);
        return new HeaderParts(total, clefPart, keyPart, tempoPainted, tripletPainted, clefPainted, timePainted);
    }

    /// <summary>True when a voice takes part in layout and drawing.
 /// the reference treats a voice as present unless flagged empty; KordTab's
    /// auto-filled rest beats leave both voices flagged empty, so a rest
    /// beat's voices participate through the beat itself.</summary>
    private static bool VoiceParticipates(Beat beat, int voiceIndex)
        => !beat.Voices[voiceIndex].Empty || beat.IsRestBeat || beat.Voices[voiceIndex].Notes.Count > 0;

 /// <summary>Compact-mode beat width (the measure painter.calculateBeats,
    /// DISPLAY_COMPACT): the smallest duration width over the voices
    /// taking part, so a beat whose voices disagree in duration takes the
    /// narrower voice's width.</summary>
    private static double CompactBeatWidth(Beat beat)
    {
        double width = double.MaxValue;
        for (var v = 0; v < 2; v++)
        {
            if (!VoiceParticipates(beat, v)) continue;
            width = Math.Min(width, BaseDurationWidth(beat.Voices[v].Duration.Value));
        }
        return width == double.MaxValue ? BaseDurationWidth(Duration.Quarter) : width;
    }

    /// <summary>One beam group: the run of sounding beats in one voice
 /// that the reference beams together, with the staff-step
    /// extremes the stem direction and beam slope are computed from.</summary>
    private sealed class BeatGroupInfo
    {
        public required int VoiceIndex;
        public List<Beat> Beats = new();
        public Dictionary<Beat, int> HighestStep = new();
        public Dictionary<Beat, int> LowestStep = new();
        public int HighestStepAll = int.MinValue;
        public int LowestStepAll = int.MaxValue;
        /// <summary>Voice.DirectionUp / DirectionDown, resolved by
 /// the beam group.finish()'s rules.</summary>
        public int Direction = Voice.DirectionDown;
    }

 /// <summary>Builds the measure's beam groups (the measure painter
 ///.calculateBeats + the voice painter.updateNoteVoice): sounding beats
 /// join the previous beat's group when the measure painter.canJoin allows;
    /// rests and unjoinable beats start a new group.</summary>
    private (List<BeatGroupInfo> Groups, Dictionary<(Beat, int), BeatGroupInfo> Lookup) ComputeBeatGroups(Measure measure)
    {
        var groups = new List<BeatGroupInfo>();
        var lookup = new Dictionary<(Beat, int), BeatGroupInfo>();
        int key = measure.EffectiveKeySignature;
        bool percussion = measure.Track?.IsPercussion() == true;
 // the beam group.finish() rule 2 counts the voices in use anywhere
 // in the measure.
        int notEmptyVoices = 0;
        for (var v = 0; v < 2; v++)
            if (measure.Beats.Any(b => !b.Voices[v].Empty)) notEmptyVoices++;

        for (var v = 0; v < 2; v++)
        {
            BeatGroupInfo? current = null;
            Beat? prevBeat = null;
            Voice? prevVoice = null;
            foreach (var beat in measure.Beats)
            {
                var voice = beat.Voices[v];
                if (voice.Notes.Count == 0)
                {
                    current = null;
                    prevBeat = null;
                    prevVoice = null;
                    continue;
                }
                bool join = current != null && prevBeat != null && prevVoice != null
                    && CanJoin(measure, prevBeat, prevVoice, beat, voice);
                if (!join)
                {
                    current = new BeatGroupInfo { VoiceIndex = v };
                    groups.Add(current);
                }
                current!.Beats.Add(beat);
                lookup[(beat, v)] = current;
                int hi = int.MinValue, lo = int.MaxValue;
                foreach (var note in voice.Notes)
                {
                    // Unmapped drum numbers draw no head, so they must
                    // not pull the group's beam extremes either.
                    if (NoScoreNotation(note, percussion)) continue;
                    var step = ScoreStep(note, key);
                    hi = Math.Max(hi, step);
                    lo = Math.Min(lo, step);
                }
                // A beat whose notes are all unmapped drum numbers has
                // no extremes; park them mid-staff so the beam math for
                // the rest of the group stays finite (the beat itself
                // draws no stem).
                if (hi == int.MinValue) { hi = 34; lo = 34; }
                current.HighestStep[beat] = hi;
                current.LowestStep[beat] = lo;
                current.HighestStepAll = Math.Max(current.HighestStepAll, hi);
                current.LowestStepAll = Math.Min(current.LowestStepAll, lo);
                prevBeat = beat;
                prevVoice = voice;
            }
        }
        foreach (var group in groups)
            group.Direction = ResolveGroupDirection(group, measure, notEmptyVoices);
        return (groups, lookup);
    }

 /// <summary>the measure painter.canJoin: neighbour voices join one beam
    /// group unless either duration is a quarter or longer (then their
    /// starts must coincide — impossible for two distinct beats) or
    /// their starts fall in different metrical divisions. The division
 /// is a quarter note (SongManager QUARTER_TIME), or a dotted
    /// quarter in compound time (denominator eighth, numerator a
    /// multiple of 3).</summary>
    private static bool CanJoin(Measure measure, Beat a, Voice va, Beat b, Voice vb)
    {
        if (va.Duration.Value < Duration.Eighth || vb.Duration.Value < Duration.Eighth)
            return a.EffectiveStart == b.EffectiveStart;
        long division = Duration.QuarterTime;
        var ts = measure.Header?.TimeSignature;
        if (ts != null && ts.Denominator.Value == Duration.Eighth && ts.Numerator % 3 == 0)
            division = Duration.QuarterTime + Duration.QuarterTime / 2;
        long start = measure.Header?.Start ?? 0;
        long p1 = (division + (a.EffectiveStart - start)) / division;
        long p2 = (division + (b.EffectiveStart - start)) / division;
        return p1 == p2;
    }

 /// <summary>the beam group.finish(): (1) a stored voice direction wins;
    /// (2) a measure using two voices forces voice 0 up / voice 1 down;
    /// (3) with the score hidden, stems point down; (4) else the group's
    /// extreme notes decide — stems up iff the midpoint of the extremes'
 /// the notation table positions is above 3 (integer arithmetic). A pitched
    /// note's position is 30 - ScoreStep; a drum's is its drum-map
    /// position.</summary>
    private int ResolveGroupDirection(BeatGroupInfo group, Measure measure, int notEmptyVoices)
    {
        foreach (var beat in group.Beats)
        {
            var stored = beat.Voices[group.VoiceIndex].Direction;
            if (stored != Voice.DirectionNone) return stored;
        }
        if (notEmptyVoices > 1) return group.VoiceIndex == 0 ? Voice.DirectionUp : Voice.DirectionDown;
        if (!_showScore) return Voice.DirectionDown;
        bool percussion = measure.Track?.IsPercussion() == true;
        int key = measure.EffectiveKeySignature;
        int minPos = int.MaxValue, maxPos = int.MinValue;
        foreach (var beat in group.Beats)
            foreach (var note in beat.Voices[group.VoiceIndex].Notes)
            {
                // Unmapped drum numbers draw nothing on the score, so
                // they don't vote on the stem direction either.
                if (NoScoreNotation(note, percussion)) continue;
                int pos = percussion
                    ? DrumMap.StaffPosition(note.Value)
                    : 30 - ScoreStep(note, key);
                minPos = Math.Min(minPos, pos);
                maxPos = Math.Max(maxPos, pos);
            }
        // No drawable notes in the group (e.g. only unmapped drum
        // numbers): the direction is never painted; pick the default.
        if (minPos == int.MaxValue) return Voice.DirectionDown;
        int middle = minPos + (maxPos - minPos) / 2;
        return middle > 3 ? Voice.DirectionUp : Voice.DirectionDown;
    }

    /// <summary>The beam (stem-end) Y for a stem at x in a group,
 /// the beam group.getY2: interpolate between the first and last beats'
    /// extreme-note stem ends; when the group's extreme note sits on an
    /// inner beat the beam is flat at that note's stem end; the slope is
 /// clamped so the two ends differ by at most 10 (10 *
    /// layoutScale).</summary>
    private double GroupBeamY(BeatGroupInfo group, MeasureLayout measure, double x, double firstX, double lastX)
    {
        var scoreTop = measure.Y;
        bool up = group.Direction == Voice.DirectionUp;
        double offset = up ? StemLengthUp : StemLengthDown;
        double EndY(Beat beat) => NotationPitch.StaffY(scoreTop,
                up ? group.HighestStep[beat] : group.LowestStep[beat])
            + (up ? -offset : offset);
        var firstBeat = group.Beats[0];
        var lastBeat = group.Beats[^1];
        double y1 = EndY(firstBeat), y2 = EndY(lastBeat);
        int extreme = up ? group.HighestStepAll : group.LowestStepAll;
        Beat? extremeBeat = null;
        foreach (var beat in group.Beats)
        {
            int s = up ? group.HighestStep[beat] : group.LowestStep[beat];
            if (s == extreme) { extremeBeat = beat; break; }
        }
        if (extremeBeat != null && extremeBeat != firstBeat && extremeBeat != lastBeat)
            return EndY(extremeBeat);
        const double maxDiff = 10;
        if (up)
        {
            if (y1 < y2 && y2 - y1 > maxDiff) y2 = y1 + maxDiff;
            else if (y2 < y1 && y1 - y2 > maxDiff) y1 = y2 + maxDiff;
        }
        else
        {
            if (y1 > y2 && y1 - y2 > maxDiff) y2 = y1 - maxDiff;
            else if (y2 > y1 && y2 - y1 > maxDiff) y1 = y2 - maxDiff;
        }
        if (Math.Abs(firstX - lastX) < 0.001) return y1;
        double y = (y1 - y2) / (firstX - lastX) * (firstX - x);
        return y1 - y;
    }

    private List<MeasureLayout> ComputeLayout(Size size)
    {
        var result = new List<MeasureLayout>();
        var track = CurrentTrack;
        if (track == null || track.Measures.Count == 0) return result;

        var stringCount = StringCount;
        var availableWidth = Math.Max(200, size.Width - LeftMargin - RightMargin);

        // Per-measure data that does not depend on the system grouping:
        // the beam groups (their stem directions feed the ink extents)
        // and the lyric syllable index of each measure's first beat
 // (the lyric logic: syllables go to non-rest beats, starting at the
        // measure the track's Lyric.From names).
        var groupsByMeasure = new List<Dictionary<(Beat, int), BeatGroupInfo>>();
        foreach (var m in track.Measures) groupsByMeasure.Add(ComputeBeatGroups(m).Lookup);

        var lyricFrom = track.Lyrics?.From ?? 1;
        bool hasLyrics = !string.IsNullOrEmpty(track.Lyrics?.Lyrics);
        var lyricIndex = new int[track.Measures.Count];
        int nextLyric = 0;
        for (var i = 0; i < track.Measures.Count; i++)
        {
            var number = track.Measures[i].Number != 0 ? track.Measures[i].Number : i + 1;
            if (hasLyrics && number >= lyricFrom)
            {
                lyricIndex[i] = nextLyric;
                nextLyric += track.Measures[i].Beats.Count(b => !b.IsRestBeat);
            }
            else lyricIndex[i] = -1;
        }

        double ContentWidth(Measure measure)
        {
            if (_compactLayout)
            {
                double w = 0;
                foreach (var beat in measure.Beats) w += CompactBeatWidth(beat);
                return w;
            }
 // Proportional mode: the
            // measure spans whole quarters up to the last beat's end.
            double quarterWidth = QuarterWidthFor(measure);
            long end = measure.PreciseStart;
            foreach (var beat in measure.Beats)
            {
                long beatEnd = beat.EffectivePreciseStart;
                foreach (var voice in beat.Voices)
                    beatEnd = Math.Max(beatEnd, beat.EffectivePreciseStart + voice.Duration.GetPreciseTime());
                end = Math.Max(end, beatEnd);
            }
            double quarters = Math.Ceiling((end - measure.PreciseStart) / (Duration.WholePreciseDuration / 4.0));
            return quarterWidth * Math.Max(1, quarters);
        }

        double MeasureWidth(int index, bool firstInSystem, out HeaderParts parts, out double contentWidth)
        {
            var measure = track.Measures[index];
            var prev = index > 0 ? track.Measures[index - 1] : null;
            parts = ComputeHeaderParts(measure, prev, firstInSystem);
            contentWidth = ContentWidth(measure);
 // the measure painter.getWidth: left + firstNoteSpacing + beats +
            // right spacing, plus 20 when a repeat closes here.
            return MeasurePadding * 2 + parts.Total + contentWidth
                + ((measure.Header?.RepeatClose ?? 0) > 0 ? 20 : 0);
        }

        // Pass 1: group measures into systems by width. A system is a row of
        // measures sharing one score staff and one tab staff, so the
        // score-tab gap is per system, not per measure.
        var systems = new List<List<int>>();
        var current = new List<int>();
        double x = LeftMargin;
        for (var i = 0; i < track.Measures.Count; i++)
        {
            var measure = track.Measures[i];
            // Layout cap: a full system starts a new row even when it
            // would still fit (View > Layout > measures per system).
            if (current.Count > 0 && _maxMeasuresPerSystem.HasValue
                && current.Count >= _maxMeasuresPerSystem.Value)
            {
                systems.Add(current);
                current = new List<int>();
                x = LeftMargin;
            }
            var firstInSystem = current.Count == 0;
            double width = MeasureWidth(i, firstInSystem, out _, out _);
            if (x + width > LeftMargin + availableWidth && current.Count > 0)
            {
                systems.Add(current);
                current = new List<int>();
                x = LeftMargin;
                // Now first in the new system: recompute with the header.
                width = MeasureWidth(i, true, out _, out _);
            }
            current.Add(i);
            x += width;
 // A line break (Measure > Line Break, repeat of the same)
            // ends the system after this measure, whatever the width.
            if (measure.Header?.LineBreak == true)
            {
                systems.Add(current);
                current = new List<int>();
                x = LeftMargin;
            }
        }
        if (current.Count > 0) systems.Add(current);

 // Line justification: every system
        // but the last is stretched so its measures end flush at the
        // right margin; the extra width is shared equally per measure
        // and the beats stretch with their measure.
        var justifyExtra = new Dictionary<int, double>();
        for (var si = 0; si < systems.Count - 1; si++)
        {
            var system = systems[si];
            double total = 0;
            for (var k = 0; k < system.Count; k++)
                total += MeasureWidth(system[k], k == 0, out _, out _);
            double diff = availableWidth - total;
            if (diff > 0.5)
                foreach (var i in system) justifyExtra[i] = diff / system.Count;
        }

        // Pass 2: lay the systems out top to bottom. Beat positions are
        // assigned before Y, because the score-tab gap and the
        // above-staff reservation are computed from the laid-out ink.
        double y = 0;
        // Score-only mode only: how far the PREVIOUS system's lowest
        // notation ink (plus its tuplet-lane margin) reaches past its
        // staff bottom. Added to the next system's gap — see below.
        double prevBelowOverflow = 0;
        for (var si = 0; si < systems.Count; si++)
        {
            var system = systems[si];
            var layouts = new List<MeasureLayout>();
            double sx = LeftMargin;
            var first = true;
            foreach (var i in system)
            {
                var measure = track.Measures[i];
                var number = measure.Number != 0 ? measure.Number : i + 1;
                double baseWidth = MeasureWidth(i, first, out var parts, out var contentWidth);
                double extra = justifyExtra.TryGetValue(i, out var e) ? e : 0;
                var layout = new MeasureLayout
                {
                    Measure = measure,
                    Number = number,
                    X = sx,
                    Width = baseWidth + extra,
                    HeaderWidth = parts.Total,
                    ClefPart = parts.ClefPart,
                    KeyPart = parts.KeyPart,
                    TempoPainted = parts.TempoPainted,
                    TripletPainted = parts.TripletPainted,
                    FirstInSystem = first,
                    IsLast = i == track.Measures.Count - 1,
                    Groups = groupsByMeasure[i],
                    LyricIndex = lyricIndex[i],
                };
                double contentX = sx + MeasurePadding + parts.Total;
                double stretch = contentWidth > 0 ? (contentWidth + extra) / contentWidth : 1;
                if (_compactLayout)
                {
                    // Compact: beats packed sequentially at their
 // duration widths.
                    double beatX = contentX;
                    foreach (var beat in measure.Beats)
                    {
                        var bw = CompactBeatWidth(beat) * stretch;
                        layout.Beats.Add(new BeatLayout { Beat = beat, XStart = beatX, XEnd = beatX + bw });
                        beatX += bw;
                    }
                }
                else
                {
                    // Proportional: each beat sits at its absolute time
 // position, its
                    // slot running to the next beat's start.
                    double quarterWidth = QuarterWidthFor(measure);
                    double quarterPrecise = Duration.WholePreciseDuration / 4.0;
                    var beatLayouts = new List<BeatLayout>();
                    foreach (var beat in measure.Beats)
                    {
                        double offset = (beat.EffectivePreciseStart - measure.PreciseStart)
                            / quarterPrecise * quarterWidth;
                        beatLayouts.Add(new BeatLayout { Beat = beat, XStart = contentX + offset * stretch });
                    }
                    for (var bi = 0; bi < beatLayouts.Count; bi++)
                        beatLayouts[bi].XEnd = bi + 1 < beatLayouts.Count
                            ? beatLayouts[bi + 1].XStart
                            : contentX + contentWidth * stretch;
                    layout.Beats.AddRange(beatLayouts);
                }
                layouts.Add(layout);
                sx += layout.Width;
                first = false;
            }

            var gap = SystemScoreTabGap(layouts);
            foreach (var l in layouts) l.ScoreTabGap = gap;

 // Above-staff lanes:
            // beat text, repeat ending, chord, division type 1 — plus
            // room for tempo/triplet-feel marks and for notation ink
            // rising above the staff. The section marker is NOT up
            // here when the tab is shown: it sits just above the tab
            // staff instead (in the score-to-tab gap, which
            // SystemScoreTabGap grows for it, or in the tab-only block
            // below). Only score-only keeps it in this stack.
            bool anyMarker = SystemHasMarker(layouts.Select(l => l.Measure));
            bool markerAboveScore = anyMarker && !_showTab;
            bool anyText = system.Any(i => track.Measures[i].Beats.Any(b => !string.IsNullOrEmpty(b.Text?.Value)));
            bool anyEnding = system.Any(i => (track.Measures[i].Header?.RepeatAlternative ?? 0) > 0);
            bool anyChord = _showScore && system.Any(i => track.Measures[i].Beats.Any(b => b.Chord != null));
            bool anyDiv1 = _showScore && layouts.Any(l => l.Groups.Values.Any(g =>
                g.VoiceIndex == 0 && g.Beats.Any(b => IsTuplet(b.Voices[0].Duration))));
            bool anyTempo = layouts.Any(l => l.TempoPainted || l.TripletPainted);
            double laneSum = (markerAboveScore ? MarkerLaneHeight : 0) + (anyText ? 15 : 0)
                + (anyEnding ? RepeatEndingHeight : 0) + (anyChord ? 57 : 0) + (anyDiv1 ? 10 : 0);
 // Effect lanes in the single-staff modes (the painters paint them in
            // every mode): tab-only puts the whole zone (offline +
            // pick-stroke + bend, the marker lane under it, plus the
            // fret-box overhang) directly above the tab staff, below
            // the text/ending lanes;
            // score-only puts the offline + pick-stroke lanes (no bend —
 // bends are tab marks) above the score staff, between
            // the chord lane and the division-type lane. In both modes
            // the zone is part of the above-staff stack, so it counts
            // toward aboveNeed and shifts the lanes above it up.
            var (sysUsed, sysHasBend, sysHasPick) = SystemEffectUsage(layouts.Select(l => l.Measure));
            double tabOnlyBlock = 0, scoreOnlyBlock = 0;
            if (_showTab && !_showScore
                && (sysUsed.Count > 0 || sysHasBend || sysHasPick || anyMarker))
                tabOnlyBlock = FretBoxOverhang + (anyMarker ? MarkerLaneHeight : 0)
                    + EffectZoneHeight(sysUsed, sysHasBend, sysHasPick);
            else if (_showScore && !_showTab && (sysUsed.Count > 0 || sysHasPick))
                scoreOnlyBlock = EffectZoneHeight(sysUsed, false, sysHasPick);
            // Notation ink rising above the staff (up-stem beams, hat
            // marks, note heads) gets its own zone directly above the
            // staff top, and the lane stack sits above that zone with
            // a small buffer between them — the reference's cumulative
            // spacing (marker above text above a buffer separator
            // above the above-staff ink zone). The heights ADD: taking
            // the max instead anchored the lanes at the staff top, so
            // rising ink overlapped the marker/text lanes and a marker
            // sat flush on the top staff line.
            double inkAbove = 0;
            if (_showScore)
                foreach (var l in layouts) inkAbove = Math.Max(inkAbove, HighestNotationInkAbove(l));
            double laneStack = laneSum + tabOnlyBlock + scoreOnlyBlock;
            const double laneBuffer = 4;
            double aboveNeed = inkAbove + (laneStack > 0 ? laneBuffer + laneStack : 0);
            aboveNeed = Math.Max(aboveNeed, anyTempo ? 34 : 0);
            // Additive clearance, not a plain max: aboveNeed is the
            // EXACT height of the ink-plus-lane stack, and the previous
            // system ends at its bottom tab line (bottom-string fret
            // numbers hang below that), so letting aboveNeed alone win
            // put chord charts flush against the staff above. Systems
            // whose stack fits inside the floor keep their old spacing
            // bit for bit, since the floor still wins there.
            y += si == 0
                ? Math.Max(TopMargin, aboveNeed + TopClearance)
                : Math.Max(SystemGap, aboveNeed + InterSystemClearance);
            // Score-only mode: the previous system's below-staff ink
            // (down-stem beams, low ledger notes, the tuplet lane under
            // them) has no score-to-tab gap and no tab staff to hang
            // into, so its overflow past the staff bottom is added to
            // this gap — otherwise the gap is measured from the staff
            // bottom and deep systems' beams run into the next staff.
            // In score+tab mode SystemScoreTabGap already reserves
            // exactly that room (adding it here would double-count),
            // and in tab-only mode there is no notation ink at all, so
            // both keep their previous spacing bit for bit.
            if (si > 0 && _showScore && !_showTab) y += prevBelowOverflow;
            double laneBase = y - inkAbove - (laneStack > 0 ? laneBuffer : 0);
            double div1Top = laneBase - tabOnlyBlock - (anyDiv1 ? 10 : 0);
            double chordTop = div1Top - scoreOnlyBlock - (anyChord ? 57 : 0);
            double endingTop = chordTop - (anyEnding ? RepeatEndingHeight : 0);
            double textTop = endingTop - (anyText ? 15 : 0);
            // Marker lane: directly above the tab staff's fret boxes
            // whenever the tab is shown (the gap/block above reserved
            // it, and Render anchors the effect zone above it);
            // score-only keeps the old spot atop the above-staff stack.
            double tabTopHere = _showScore ? y + ScoreStaffHeight + gap : y;
            double markerTop = _showTab
                ? tabTopHere - FretBoxOverhang - MarkerLaneHeight
                : textTop - (markerAboveScore ? MarkerLaneHeight : 0);
            double lyricBand = hasLyrics ? 10 : 0;
            double systemBelowOverflow = 0;
            foreach (var l in layouts)
            {
                // LowestNotationInkBottom works in staff-top offsets
                // (its beam terms read the layout's Y, still 0 here),
                // so the voice-1 tuplet lane offset is captured BEFORE
                // Y is assigned; SystemScoreTabGap reserves the lane's
                // height in the score-tab gap on the same convention.
                double div2LaneOffset = LowestNotationInkBottom(l) + 8;
                l.LowestInkOffset = div2LaneOffset;
                systemBelowOverflow = Math.Max(systemBelowOverflow,
                    div2LaneOffset - ScoreStaffHeight);
                l.Y = y;
                l.AboveScore = aboveNeed;
                l.Div1LaneTop = div1Top;
                // The voice-1 tuplet bracket line sits just under this
                // measure's lowest notation ink.
                l.Div2LaneTop = y + div2LaneOffset;
                l.ChordBandTop = chordTop;
                l.EndingBandTop = endingTop;
                l.TextLaneTop = textTop;
                l.MarkerLaneTop = markerTop;
                l.LyricBand = lyricBand;
                result.Add(l);
            }
            prevBelowOverflow = Math.Max(0, systemBelowOverflow);
            y += SystemHeight(stringCount, gap) + lyricBand;
        }
        return result;
    }

    private static bool IsTuplet(Duration duration) => duration.Division.Enters != duration.Division.Times;

    private double LayoutHeight(Size size)
    {
        var layout = ComputeLayout(size);
        if (layout.Count == 0) return 120;
        var last = layout[^1];
        var height = last.Y + SystemHeightFor(last) + 40;
        if (_showScore && !_showTab)
        {
            // The last system has no successor whose gap could absorb
            // its below-staff overflow (see ComputeLayout), so extend
            // the height when the lowest ink, lane margin included,
            // reaches past what the flat +40 margin covers.
            double inkOffset = 0;
            for (var i = layout.Count - 1; i >= 0; i--)
            {
                inkOffset = Math.Max(inkOffset, layout[i].LowestInkOffset);
                if (layout[i].FirstInSystem) break;
            }
            height = Math.Max(height, last.Y + inkOffset);
        }
        return height;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 900 : Math.Max(200, availableSize.Width);
        var height = LayoutHeight(new Size(width, availableSize.Height));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _layout = ComputeLayout(finalSize);
        return base.ArrangeOverride(finalSize);
    }

    // ---- Pointer handling ---------------------------------------------------

    /// <summary>Finds the measure + beat layout under a point, if any.</summary>
 /// <summary>Finds the beat under a point.
    /// EditorKit.findSelectedBeat picks the NEAREST beat by X within the
    /// measure, so clicks in the padding between beats (or just past the
    /// last beat) still select a beat instead of doing nothing.</summary>
    private bool TryHitBeat(Point point, out MeasureLayout measure, out BeatLayout beatLayout)
    {
        _layout = ComputeLayout(Bounds.Size);
        foreach (var m in _layout)
        {
            if (point.X < m.X || point.X > m.X + m.Width) continue;
            var systemTop = m.Y - Math.Max(16, m.AboveScore);
            var systemBottom = m.Y + SystemHeightFor(m) + 8;
            if (point.Y < systemTop || point.Y > systemBottom) continue;
            if (m.Beats.Count == 0) break;
            // Nearest beat by centre distance (a click inside a beat's span
            // is distance 0, so it still wins).
            BeatLayout? best = null;
            double bestDist = double.MaxValue;
            foreach (var b in m.Beats)
            {
                double centre = (b.XStart + b.XEnd) / 2;
                double dist = point.X < b.XStart ? b.XStart - point.X
                    : point.X > b.XEnd ? point.X - b.XEnd
                    : 0;
                // Tie-break by centre so a click exactly between two beats
                // picks the nearer one.
                double tiebreak = Math.Abs(point.X - centre);
                double score = dist * 1000 + tiebreak;
                if (score < bestDist) { bestDist = score; best = b; }
            }
            if (best != null)
            {
                measure = m;
                beatLayout = best;
                return true;
            }
            break;
        }
        measure = null!;
        beatLayout = null!;
        return false;
    }

    /// <summary>Applies the click's string/note picking to an already-selected beat.</summary>
    private void PickNoteAtPoint(MeasureLayout measure, BeatLayout beatLayout, Point point)
    {
        _selectedNote = null;
        if (_showTab && point.Y >= TabTopFor(measure) - 8)
        {
            var tabTop = TabTopFor(measure);
            var stringNumber = (int)Math.Round((point.Y - tabTop) / TabStringSpacing) + 1;
            _selectedString = Math.Clamp(stringNumber, 1, StringCount);
        }
        else if (_showScore)
        {
            // Clicked above the tab staff: on the score staff, or in the
            // gap below it where low notation notes (with ledger lines)
            // live. Pick the note whose staff step is nearest the click,
            // if any.
            var step = NotationPitch.StepForY(measure.ScoreTop, point.Y);
            foreach (var note in AllNotes(beatLayout.Beat))
            {
                if (ScoreStep(note, CurrentKeySignature) == step)
                {
                    _selectedNote = note;
                    _selectedString = note.String;
                    break;
                }
            }
        }
        if (_selectedNote == null)
        {
            foreach (var note in AllNotes(beatLayout.Beat))
            {
                if (note.String == _selectedString)
                {
                    _selectedNote = note;
                    break;
                }
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        // Only the left button selects (a right-click opens the context
 // menu instead of selecting a beat).
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        if (!TryHitBeat(point, out var measure, out var beatLayout)) return;

        var shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        if (shift && _selectionAnchor != null)
        {
            // Shift-click: extend the selection from the anchor to the
            // clicked beat (contiguous, possibly across measures).
            SelectBeatRange(_selectionAnchor, beatLayout.Beat);
            PickNoteAtPoint(measure, beatLayout, point);
            InvalidateVisual();
            OnSelectionChanged();
        }
        else if (_isPlaying)
        {
            // Click while playing: the caret moves to the clicked beat but
 // the selection is KEPT ( passes
            // KEEP_SELECTION=true while the player runs).
            var kept = new List<Beat>(_selectedBeats);
            SelectBeat(beatLayout.Beat, keepNoteOnString: false);
            PickNoteAtPoint(measure, beatLayout, point);
            _selectedBeats.Clear();
            _selectedBeats.AddRange(kept);
            if (!_selectedBeats.Contains(beatLayout.Beat))
                _selectedBeats.Add(beatLayout.Beat);
            InvalidateVisual();
            OnSelectionChanged();
        }
        else
        {
            // Plain click: single-beat selection, and the start of a
            // possible drag-select (see OnPointerMoved).
            SelectBeat(beatLayout.Beat, keepNoteOnString: false);
            PickNoteAtPoint(measure, beatLayout, point);
            _dragSelecting = true;
            _dragExtended = false;
            _dragLastBeat = beatLayout.Beat;
            _dragStartPoint = point;
            // Minimum drag width before a drag extends the selection
 // (EditorKit.isMinDragWidthReached =
            // minimumDurationWidth / 3; the narrowest beat is a 64th).
            _dragThresholdPx = BaseDurationWidth(Duration.SixtyFourth) / 3;
 // Score-staff edition (mouse edition mode): a plain
            // click on the score staff records the clicked pitch; the
            // edit itself fires on release, if the press did not become
            // a drag. Drum tracks have no pitched edition.
            _pendingScoreEdit = null;
            if (_showScore && CurrentTrack?.IsPercussion() != true
                && (!_showTab || point.Y < TabTopFor(measure)))
            {
                var step = NotationPitch.StepForY(measure.ScoreTop, point.Y);
                _pendingScoreEdit = (measure, beatLayout, step);
            }
            InvalidateVisual();
            OnSelectionChanged();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        // Hover measure for the score-edition ledger guides.
        MeasureLayout? hover = null;
        if (TryHitBeat(point, out var hoverMeasure, out _)) hover = hoverMeasure;
        if (!ReferenceEquals(hover, _hoverMeasure))
        {
            _hoverMeasure = hover;
            InvalidateVisual();
        }
        if (!_dragSelecting || _selectionAnchor == null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // No range selection until the pointer has moved the minimum drag
        // width from the press point.
        if (Math.Abs(point.X - _dragStartPoint.X) < _dragThresholdPx) return;
        if (!TryHitBeat(point, out _, out var beatLayout)) return;
        if (beatLayout.Beat == _dragLastBeat) return;
        _dragLastBeat = beatLayout.Beat;
        _dragExtended = true;
        SelectBeatRange(_selectionAnchor, beatLayout.Beat);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pendingScoreEdit is { } pending && !_dragExtended)
            FireScoreEdit(pending);
        _pendingScoreEdit = null;
        _dragSelecting = false;
        _dragExtended = false;
        _dragLastBeat = null;
    }

    /// <summary>Resolves a score-staff edition click (EditorKit
    /// .fillAddOrRemoveBeat / fillCreateNoteContext): clicking the pitch
    /// of a note already in the active voice deletes it; otherwise the
    /// pitch at the clicked step — diatonic step plus the measure's
 /// key-signature alteration, natural edition mode — is created
    /// on the free string needing the smallest fret, within the track's
    /// playable range.</summary>
    private void FireScoreEdit((MeasureLayout Measure, BeatLayout Beat, int Step) pending)
    {
        var track = CurrentTrack;
        if (track == null || track.IsPercussion()) return;
        var measure = pending.Measure.Measure;
        int measureIndex = track.Measures.IndexOf(measure);
        int beatIndex = measure.Beats.IndexOf(pending.Beat.Beat);
        if (measureIndex < 0 || beatIndex < 0) return;
        int voiceIndex = Math.Clamp(ActiveVoiceIndex, 0, 1);
        var voice = pending.Beat.Beat.Voices[voiceIndex];
        var key = measure.EffectiveKeySignature;
        foreach (var note in voice.Notes)
        {
            if (ScoreStep(note, key) == pending.Step)
            {
                ScoreNoteEditRequested?.Invoke(this, new ScoreNoteEditEventArgs
                {
                    MeasureIndex = measureIndex, BeatIndex = beatIndex, VoiceIndex = voiceIndex,
                    StringNumber = note.String, Fret = note.Value, IsDelete = true,
                });
                return;
            }
        }
        // The clicked step is a drawn (written) position; convert back
        // to the sounding pitch the strings actually produce by taking
        // the track's notation shift back out before the fret search.
        int pitch = PitchForStep(pending.Step, key, measure.Clef) - track.NotationShift;
        int lowestOpen = int.MaxValue, highestOpen = int.MinValue;
        foreach (var s in track.Strings)
        {
            lowestOpen = Math.Min(lowestOpen, s.Value);
            highestOpen = Math.Max(highestOpen, s.Value);
        }
        if (track.Strings.Count == 0 || pitch < lowestOpen || pitch > highestOpen + track.MaxFret) return;
        var usedStrings = new HashSet<int>();
        foreach (var n in voice.Notes) usedStrings.Add(n.String);
        int bestString = -1, bestFret = int.MaxValue;
        foreach (var s in track.Strings)
        {
            if (usedStrings.Contains(s.Number)) continue;
            int fret = pitch - s.Value;
            if (fret < 0 || fret > track.MaxFret) continue;
            if (fret < bestFret) { bestFret = fret; bestString = s.Number; }
        }
        if (bestString < 0) return;
        ScoreNoteEditRequested?.Invoke(this, new ScoreNoteEditEventArgs
        {
            MeasureIndex = measureIndex, BeatIndex = beatIndex, VoiceIndex = voiceIndex,
            StringNumber = bestString, Fret = bestFret, IsDelete = false,
        });
    }

    /// <summary>The pitch at a score step in a measure: the inverse of
    /// ScoreStepForPitch, with the key signature's alteration applied to
    /// the letter (natural edition mode).</summary>
    private static int PitchForStep(int step, int keySignature, int clef)
    {
        var offset = clef switch
        {
            Models.Measure.ClefBass => 18,
            Models.Measure.ClefTenor => 22,
            Models.Measure.ClefAlto => 24,
            _ => 30,
        };
        int raw = step - (30 - offset);
        int letter = ((raw % 7) + 7) % 7;
        int octave = (raw - letter) / 7;
        int[] naturalPc = { 0, 2, 4, 5, 7, 9, 11 }; // C D E F G A B
        return (octave + 1) * 12 + naturalPc[letter] + NotationPitch.KeyAlteration(letter, keySignature);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
 // Ctrl+wheel zooms the staff (MouseKit.onZoom); a plain
        // wheel scrolls the ScrollViewer, so it is left unhandled here.
        if ((e.KeyModifiers & KeyModifiers.Control) != 0 && e.Delta.Y != 0)
        {
            ZoomStepRequested?.Invoke(this, e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }
        base.OnPointerWheelChanged(e);
    }

    // ---- Rendering ----------------------------------------------------------

    private double TabTopFor(MeasureLayout m) => _showScore ? m.Y + ScoreStaffHeight + m.ScoreTabGap : m.Y;
    private double TabBottomFor(MeasureLayout m) => TabTopFor(m) + TabHeightFor(StringCount);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var ink = new SolidColorBrush(Ink);
        var lineBrush = new SolidColorBrush(StaffLine);
        var faintBrush = new SolidColorBrush(Faint);
        var accentBrush = new SolidColorBrush(Accent);
 // Selection:
        // the palette's selection colour filled at alpha 18 (~7%) and
        // outlined at full opacity, 1px.
        var selectionColour = Palette.Selection;
        var selectionFill = new SolidColorBrush(
            Color.FromArgb(18, selectionColour.R, selectionColour.G, selectionColour.B));
        var selectionPen = new Pen(new SolidColorBrush(selectionColour), 1);
        // Scale highlight fill for in-scale tab notes (Tools > Scale).
        var scaleBrush = new SolidColorBrush(Palette.ScaleHighlight);
        var whiteBrush = new SolidColorBrush(Paper);

        context.FillRectangle(whiteBrush, new Rect(0, 0, Bounds.Width, Bounds.Height));

        var track = CurrentTrack;
        if (track == null)
        {
            DrawCenteredText(context, "No song loaded.", ink, 14);
            return;
        }

        _layout = ComputeLayout(Bounds.Size);
        if (_layout.Count == 0)
        {
            DrawCenteredText(context, "Empty song — no measures yet.", ink, 14);
            return;
        }

        // Effect-lane layouts, one per system (all measures in a system
        // share Y and the score-to-tab gap, so they share lane positions).
        // The zone anchors above the tab whenever the tab is shown; in
        // score-only view it anchors above the score staff instead and
 // carries no bend lane (the painters paint bends as tab marks only).
        _effectLanes = new Dictionary<double, EffectLaneLayout>();
        foreach (var group in _layout.GroupBy(m => m.Y))
        {
            var measures = new List<Measure>();
            foreach (var m in group) measures.Add(m.Measure);
            var (used, hasBend, hasPickStroke) = SystemEffectUsage(measures);
            if (_showTab)
            {
                if (used.Count == 0 && !hasBend && !hasPickStroke) continue;
                // The marker lane, when present, is the one directly
                // over the fret boxes; the effect zone sits above it.
                _effectLanes[group.Key] = BuildEffectLaneLayout(used, hasBend, hasPickStroke,
                    TabTopFor(group.First()) - FretBoxOverhang
                        - (SystemHasMarker(measures) ? MarkerLaneHeight : 0));
            }
            else if (_showScore)
            {
                if (used.Count == 0 && !hasPickStroke) continue;
                bool anyDiv1 = group.Any(l => l.Groups.Values.Any(g =>
                    g.VoiceIndex == 0 && g.Beats.Any(b => IsTuplet(b.Voices[0].Duration))));
                _effectLanes[group.Key] = BuildEffectLaneLayout(used, false, hasPickStroke,
                    group.Key - (anyDiv1 ? 10 : 0));
            }
        }

        // Run segments for this render, per system and voice, for
        // let ring and palm mute: a run of 2+ consecutive effect beats
        // draws one label plus a dashed line instead of a stamp per
        // note (see DrawRunMark). Runs are computed within each
        // system, so a run that crosses a row break ends at the row's
        // last effect beat and the next row's segment starts with a
        // fresh label.
        _letRingSegments = new Dictionary<(Beat, int), RunSegment>();
        _palmMuteSegments = new Dictionary<(Beat, int), RunSegment>();
        foreach (var group in _layout.GroupBy(m => m.Y))
        {
            var beatLayouts = new List<BeatLayout>();
            foreach (var m in group) beatLayouts.AddRange(m.Beats);
            var beats = new List<Beat>();
            foreach (var bl in beatLayouts) beats.Add(bl.Beat);
            AddRunSegments(_letRingSegments, beats, beatLayouts, LetRingRuns.BeatHasLetRing);
            AddRunSegments(_palmMuteSegments, beats, beatLayouts, LetRingRuns.BeatHasPalmMute);
        }

 // Closed hi-hat plus suppression: a closed hat's
        // plus mark is skipped when the previous beat — or the last beat
        // of the previous measure — already contained a closed hi-hat.
        _closedHatSuppressed.Clear();
        if (track.IsPercussion())
        {
            bool prevHas42 = false;
            foreach (var m in track.Measures)
                foreach (var b in m.Beats)
                {
                    if (prevHas42)
                        foreach (var v in b.Voices)
                            foreach (var n in v.Notes)
                                if (n.Value == 42) _closedHatSuppressed.Add(n);
                    prevHas42 = b.Voices.Any(v => v.Notes.Any(n => n.Value == 42));
                }
        }

        var stringCount = StringCount;
        var typeface = new Typeface(StaffFontFamily, FontStyle.Normal, FontWeight.Normal);
        var boldTypeface = new Typeface(StaffFontFamily, FontStyle.Normal, FontWeight.Bold);
        var smallTypeface = new Typeface(StaffFontFamily, FontStyle.Normal, FontWeight.SemiBold);
        _stems.Clear();

        foreach (var measure in _layout)
        {
            var scoreTop = measure.Y;
            var scoreBottom = measure.Y + ScoreStaffHeight;
            var tabTop = TabTopFor(measure);
            var tabBottom = TabBottomFor(measure);

 // Measure number above the score staff, anchored on the
            // measure's starting barline, slightly to its right, and
            // sitting just above the top staff line — the placement
            // measured from TuxGuitar 2.1.1's rendered output (digit
            // starts immediately right of the barline; digit bottom
            // ~0.25 staff spaces above the top line). It no longer
            // rides to the top of the AboveScore reservation when
            // lanes are reserved; like the reference it stays at the
            // staff. Grey faintBrush, size 11 — unchanged.
            var numberText = new FormattedText(measure.Number.ToString(CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, smallTypeface, 11, faintBrush);
            context.DrawText(numberText, new Point(measure.X + 0.5, scoreTop - 13));

            // Marker title in its own lane — just above the tab staff
            // when the tab is shown, left-aligned at the measure's
            // barline so it reads as the start of the section, in the
            // marker's stored colour (View > Layout can hide markers).
            if (_showMarkers && measure.Measure.Marker is { Title: var markerTitle } && markerTitle.Length > 0)
            {
                var mc = measure.Measure.Marker!.Color;
                var markerBrush = new SolidColorBrush(Color.FromRgb((byte)mc.R, (byte)mc.G, (byte)mc.B));
                var markerText = new FormattedText(markerTitle, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, boldTypeface, 11, markerBrush);
                context.DrawText(markerText, new Point(
                    measure.X + 2, measure.MarkerLaneTop));
            }

            // Selected-beat highlight across both staves
 // (the measure painter.paintSelectionStart/End/Full/
            // paintInternalSelection): one wash per measure spanning the
            // selected beats, from one line spacing above the top staff
 // to one string spacing below the bottom staff (
            // getTopEdge/getBottomEdge). When the selection runs on
            // into the neighbouring measure, this measure's wash extends
            // to the measure edge and the outline opens on that side;
            // a measure the selection passes straight through gets only
            // the top and bottom outline lines.
            if (_selectedBeats.Count > 0)
            {
                var selectedSet = new HashSet<Beat>(_selectedBeats);
                var sel = measure.Beats.Where(b => selectedSet.Contains(b.Beat)).ToList();
                if (sel.Count > 0)
                {
                    var top = _showScore ? scoreTop - ScoreLineSpacing : tabTop - TabStringSpacing;
                    var bottom = _showTab ? tabBottom + TabStringSpacing : scoreBottom + ScoreLineSpacing;
                    double x1 = sel[0].XStart, x2 = sel[^1].XEnd;
                    int measureIndex = track.Measures.IndexOf(measure.Measure);
                    bool entersFromLeft = sel[0].Beat == measure.Measure.Beats[0] && measureIndex > 0
                        && track.Measures[measureIndex - 1].Beats.Count > 0
                        && selectedSet.Contains(track.Measures[measureIndex - 1].Beats[^1]);
                    bool exitsRight = sel[^1].Beat == measure.Measure.Beats[^1]
                        && measureIndex + 1 < track.Measures.Count
                        && track.Measures[measureIndex + 1].Beats.Count > 0
                        && selectedSet.Contains(track.Measures[measureIndex + 1].Beats[0]);
                    if (entersFromLeft) x1 = measure.X;
                    if (exitsRight) x2 = measure.X + measure.Width;
                    context.DrawRectangle(selectionFill, null,
                        new Rect(x1, top, x2 - x1, bottom - top));
                    if (entersFromLeft && exitsRight)
                    {
                        context.DrawLine(selectionPen, new Point(x1, top), new Point(x2, top));
                        context.DrawLine(selectionPen, new Point(x1, bottom), new Point(x2, bottom));
                    }
                    else if (entersFromLeft)
                    {
                        // Open on the left (the selection-end path:
                        // bottom, right, top).
                        var path = new StreamGeometry();
                        using (var ctx = path.Open())
                        {
                            ctx.BeginFigure(new Point(x1, bottom), false);
                            ctx.LineTo(new Point(x2, bottom));
                            ctx.LineTo(new Point(x2, top));
                            ctx.LineTo(new Point(x1, top));
                            ctx.EndFigure(false);
                        }
                        context.DrawGeometry(null, selectionPen, path);
                    }
                    else if (exitsRight)
                    {
                        // Open on the right (the selection-start path:
                        // path: bottom, left, top).
                        var path = new StreamGeometry();
                        using (var ctx = path.Open())
                        {
                            ctx.BeginFigure(new Point(x2, bottom), false);
                            ctx.LineTo(new Point(x1, bottom));
                            ctx.LineTo(new Point(x1, top));
                            ctx.LineTo(new Point(x2, top));
                            ctx.EndFigure(false);
                        }
                        context.DrawGeometry(null, selectionPen, path);
                    }
                    else
                    {
                        context.DrawRectangle(null, selectionPen,
                            new Rect(x1, top, x2 - x1, bottom - top));
                    }
                }
            }

            // Highlight the currently playing beat (Transport > Highlight
 // Played Beat, the transport cache.isPlaying). Drawn under the
            // caret so the two never fight.
            if (_highlightPlayedBeat && _isPlaying && _playbackPosition > 0)
            {
                var playingFill = new SolidColorBrush(Color.FromArgb(0x2E, 0xD0, 0x00, 0x00));
                foreach (var beatLayout in measure.Beats)
                {
                    var beat = beatLayout.Beat;
                    long start = beat.EffectiveStart;
                    long length = BeatDuration(beat).GetTime();
                    if (_playbackPosition < start || _playbackPosition >= start + length) continue;
                    var top = _showScore ? scoreTop - 4 : tabTop - 4;
                    var bottom = _showTab ? tabBottom + 4 : scoreBottom + 4;
                    context.DrawRectangle(playingFill, null,
                        new Rect(beatLayout.XStart, top, beatLayout.XEnd - beatLayout.XStart, bottom - top));
                }
            }

 // The caret (Caret.paintCaret). On the tab staff:
            // a compact 14x14 rounded square — (stringSpacing - 3) * 2 at
            // scale 1 — centred on the beat anchor (+2) and the caret
            // string's line, filled at alpha 12 and outlined at full
 // opacity. The colour is the rule: near-black (5,5,5) when the
            // caret note belongs to the active voice (or there is no
            // note), red (200,10,10) when it belongs to the other voice
 // (the default config COLOR_CARET_CURRENT_VOICE /
            // COLOR_CARET_OTHER_VOICE / COLOR_CARET_ALPHA). The score
 // chevrons are else-if branch: score-only mode only,
            // never together with the tab caret. Hidden while playing.
            if (!_isPlaying && _selectedBeat != null)
            {
                foreach (var beatLayout in measure.Beats)
                {
                    if (beatLayout.Beat != _selectedBeat) continue;
                    if (_showTab)
                    {
                        bool expectedVoice = _selectedNote == null
                            || (_selectedNote.Voice?.Index ?? 0) == ActiveVoiceIndex;
                        var caretColor = expectedVoice
                            ? Color.FromRgb(5, 5, 5) : Color.FromRgb(200, 10, 10);
                        var caretFill = new SolidColorBrush(
                            Color.FromArgb(12, caretColor.R, caretColor.G, caretColor.B));
                        var caretPen = new Pen(new SolidColorBrush(caretColor), 1);
                        double cx = beatLayout.CenterX + 2;
                        double cy = tabTop + (_selectedString - 1) * TabStringSpacing;
                        context.DrawRectangle(caretFill, caretPen,
                            new Rect(cx - 7, cy - 7, 14, 14), 2, 2);
                    }
                    else if (_showScore)
                    {
                        // Chevrons above and below the score staff at the
                        // caret beat, pointing at the staff (score-only
 // mode; it passes expectedVoice: true, so the
                        // current-voice colour).
                        var caretBrush = new SolidColorBrush(Color.FromRgb(5, 5, 5));
                        double cx = (beatLayout.XStart + beatLayout.XEnd) / 2;
                        var chevron = new StreamGeometry();
                        using (var ctx = chevron.Open())
                        {
                            ctx.BeginFigure(new Point(cx - 5, scoreTop - 12), true);
                            ctx.LineTo(new Point(cx + 5, scoreTop - 12));
                            ctx.LineTo(new Point(cx, scoreTop - 6));
                            ctx.EndFigure(true);
                            ctx.BeginFigure(new Point(cx - 5, scoreBottom + 12), true);
                            ctx.LineTo(new Point(cx + 5, scoreBottom + 12));
                            ctx.LineTo(new Point(cx, scoreBottom + 6));
                            ctx.EndFigure(true);
                        }
                        context.DrawGeometry(caretBrush, null, chevron);
                    }
                    break;
                }
            }

            // Score staff lines.
            if (_showScore)
            {
                var linePen = new Pen(lineBrush, 1);
                for (var i = 0; i < 5; i++)
                {
                    var y = scoreTop + i * ScoreLineSpacing;
                    context.DrawLine(linePen, new Point(measure.X, y), new Point(measure.X + measure.Width, y));
                }
                DrawScoreHeader(context, measure, ink, typeface);
            }

 // Hover ledger-line guides on the score staff (
            // EditorKit paintSelection in edition mode): short segments
            // at the hovered measure's beats, marking where notes can
            // be clicked onto the staff.
            if (_showScore && _hoverMeasure == measure && !_isPlaying)
                DrawHoverGuides(context, measure, faintBrush);

            // Tab string lines. String 1 (highest pitch) is the top line.
 // No lines between beats: the reference draws only the six string
            // lines and the measure bar lines on the tab staff. Each line
            // is drawn in segments that stop at the fret labels sitting
            // on it and resume after them (no background fill behind
            // the numbers at all — the line
            // itself yields exactly where a digit sits, so the lines
            // between chord notes stay intact).
            if (_showTab)
            {
                var linePen = new Pen(lineBrush, 1);
                for (var s = 0; s < stringCount; s++)
                {
                    var y = tabTop + s * TabStringSpacing;
                    DrawTabStringLine(context, linePen, measure, s + 1, y, typeface);
                }
                if (!_showScore)
                    DrawTabHeader(context, measure);
            }

 // Bar lines: painted PER
            // STAFF — the score barline spans only the five score lines,
            // the tab barline only the string lines, and repeat dots are
            // a pair centred in each staff. The one continuous edge is
 // the left edge of a system-start measure, where it extends
            // the score division down to the tab top (the tab's own
            // division covers the rest). The left edge is a thick+thin
            // pair at the song start and at a repeat open, thin
            // otherwise; the right edge is thin, or a thin+thick pair at
            // a repeat close and at the last measure.
            if (_showScore)
                DrawDivisions(context, measure, scoreTop, scoreBottom,
                    extendStart: _showTab && measure.FirstInSystem, extendTo: tabTop,
                    drawInfo: true, lineBrush, smallTypeface, ink);
            if (_showTab)
            {
                // A one-string tab staff (top == bottom) still gets
                // divisions, expanded one string spacing each side.
                var divTop = stringCount == 1 ? tabTop - TabStringSpacing : tabTop;
                var divBottom = stringCount == 1 ? tabBottom + TabStringSpacing : tabBottom;
                DrawDivisions(context, measure, divTop, divBottom,
                    extendStart: false, extendTo: divBottom,
                    drawInfo: !_showScore, lineBrush, smallTypeface, ink);
            }
            DrawRepeatEnding(context, measure, ink, smallTypeface);

            // Score + tab content per beat.
            var accidentalState = new Dictionary<int, int>();
            foreach (var beatLayout in measure.Beats)
            {
                if (_showScore)
                {
                    DrawScoreBeat(context, measure, beatLayout, accidentalState, ink, accentBrush);
                    DrawBeatChord(context, measure, beatLayout, ink, typeface);
                    DrawBeatText(context, measure, beatLayout, ink, typeface);
                }
                if (_showTab)
                    DrawTabBeat(context, measure, beatLayout, ink, accentBrush, whiteBrush, scaleBrush, typeface);
 // Strum/brush arrow + pick-stroke mark (the beat painter
                // paintStroke / paintPickStroke, non-play-mode only).
                if (!_isPlaying)
                    DrawBeatStrokes(context, measure, beatLayout, ink);
                DrawBeatLyric(context, measure, beatLayout, ink, typeface);
            }
            if (_showScore)
            {
                DrawScoreBeams(context, measure, ink);
                DrawTupletBrackets(context, measure, ink, typeface);
            }
        }

        DrawPlaybackCursor(context);
    }

 /// <summary>One staff's barlines:
    /// the start division (thick+thin for a repeat open or the song's
    /// first measure, thin otherwise) and the end division (thin+thick
    /// for a repeat close or the last measure, thin otherwise), spanning
    /// only this staff. Repeat dots are centred on this staff's middle.
    /// <paramref name="extendStart"/> extends the start division down to
 /// <paramref name="extendTo"/> — system-start exception, where
    /// the score division reaches the tab top; the end division is never
    /// extended, and the dots stay centred on the unextended staff.
    /// The repeat count ("x2") is painted only by the info staff (the
 /// score when shown, else the tab — addInfo).</summary>
    private void DrawDivisions(DrawingContext context, MeasureLayout measure, double top, double bottom,
        bool extendStart, double extendTo, bool drawInfo, IBrush lineBrush, Typeface smallTypeface, IBrush ink)
    {
        var barPen = new Pen(lineBrush, 1);
        var x = measure.X;
        var midY = (top + bottom) / 2;
        var startBottom = extendStart ? extendTo : bottom;
        bool songFirst = ReferenceEquals(measure.Measure, CurrentTrack?.Measures[0]);
        if (measure.Measure.IsRepeatOpen || songFirst)
        {
            context.FillRectangle(lineBrush, new Rect(x, top, 3, startBottom - top));
            context.FillRectangle(lineBrush, new Rect(x + 5, top, 1, startBottom - top));
            if (measure.Measure.IsRepeatOpen)
                DrawRepeatDots(context, x + 11, midY);
        }
        else
        {
            context.DrawLine(barPen, new Point(x, top), new Point(x, startBottom));
        }
        if (measure.Measure.RepeatClose > 0 || measure.IsLast)
        {
            context.FillRectangle(lineBrush, new Rect(x + measure.Width - 6, top, 1, bottom - top));
            context.FillRectangle(lineBrush, new Rect(x + measure.Width - 3, top, 3, bottom - top));
            if (measure.Measure.RepeatClose > 0)
            {
                DrawRepeatDots(context, x + measure.Width - 11, midY);
                if (drawInfo)
                {
                    var repText = new FormattedText("x" + measure.Measure.RepeatClose,
                        CultureInfo.CurrentCulture, FlowDirection.LeftToRight, smallTypeface, 11, ink);
 // the measure painter.paintDivisions: the repeat count's baseline
                    // sits at the top staff line (y1 + FMBaseLine - 2*scale),
                    // right-aligned at the measure's right edge — the text
                    // straddles the top line, not floating above it in the
                    // measure-number lane.
                    context.DrawText(repText, new Point(x + measure.Width - 4 - repText.Width, top - 2));
                }
            }
        }
        else
        {
            context.DrawLine(barPen, new Point(x + measure.Width, top),
                new Point(x + measure.Width, bottom));
        }
    }

    private void DrawRepeatDots(DrawingContext context, double x, double midY)
    {
 // the measure painter.paintDivisions: the dots are 4 in diameter
        // (lineWidth(4)), centred half a score spacing either side of
        // the middle line.
        var dot = new SolidColorBrush(Ink);
        context.DrawEllipse(dot, null, new Point(x, midY - ScoreLineSpacing / 2), 2, 2);
        context.DrawEllipse(dot, null, new Point(x, midY + ScoreLineSpacing / 2), 2, 2);
    }

 /// <summary>Alternate-ending bracket:
    /// a horizontal line at the top of the reserved band spanning the measure,
    /// with a short vertical drop on the left end, and the ending numbers
    /// (built from the RepeatAlternative bitmask: "1", "2", "1, 2") just
    /// below the line. Drawn per measure, so consecutive measures in the same
 /// ending read as one bracket with small gaps at the barlines.</summary>
    private void DrawRepeatEnding(DrawingContext context, MeasureLayout measure, IBrush ink, Typeface smallTypeface)
    {
        var mask = measure.Measure.Header?.RepeatAlternative ?? 0;
        if (mask == 0) return;
        var y1 = measure.EndingBandTop;             // horizontal line, top of the band
        var y2 = y1 + RepeatEndingHeight * 0.75;     // left drop, 0.75 * spacing 
        var x1 = measure.X + MeasurePadding + measure.HeaderWidth;
        var x2 = measure.X + measure.Width;
        var pen = new Pen(ink, 1);
        context.DrawLine(pen, new Point(x1, y1), new Point(x2, y1));
        context.DrawLine(pen, new Point(x1, y1), new Point(x1, y2));
 // Ending numbers from the bitmask, just below the line (
        // y1 + FMTopLine + 4*scale — the text top sits a few px under it).
        var numbers = string.Join(", ", Enumerable.Range(0, 8)
            .Where(i => (mask & (1 << i)) != 0)
            .Select(i => (i + 1).ToString(CultureInfo.CurrentCulture)));
        var text = new FormattedText(numbers, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, smallTypeface, 11, ink);
        context.DrawText(text, new Point(x1 + 5, y1 + 4));
    }

 /// <summary>Measure header painting (the measure painter.paintClef /
    /// paintKeySignature / paintTimeSignature / paintTempo /
    /// paintTripletFeel): each part is painted under the same conditions
    /// ComputeHeaderParts reserved its width for — clef, key and time at
    /// a system start or on a change (drawn at the reserved positions),
    /// tempo and triplet feel on the first header or a change.
    /// Percussion tracks get the neutral clef.</summary>
    private void DrawScoreHeader(DrawingContext context, MeasureLayout measure, IBrush ink, Typeface typeface)
    {
        var middle = measure.ScoreMiddle;
        var scale = ScoreLineSpacing;
        var x = measure.X + MeasurePadding;
        var header = measure.Measure.Header;
        var prevMeasure = PreviousMeasure(measure.Measure);
        var prev = prevMeasure?.Header;
        var key = measure.Measure.EffectiveKeySignature;
        var prevKey = prevMeasure?.EffectiveKeySignature ?? 0;

        bool tempoPainted = header != null && (prev == null
            || header.Tempo.QuarterValue != prev.Tempo.QuarterValue
            || header.Tempo.Base != prev.Tempo.Base
            || header.Tempo.Dotted != prev.Tempo.Dotted);
        bool tripletPainted = header != null && (prev == null
            ? header.TripletFeel != MeasureHeader.TripletFeelNone
            : header.TripletFeel != prev.TripletFeel);
        bool clefPainted = measure.FirstInSystem || prevMeasure == null
            || measure.Measure.Clef != prevMeasure.Clef;
        bool keyPainted = measure.FirstInSystem || prevMeasure == null || key != prevKey;
        bool timePainted = measure.FirstInSystem || prevMeasure == null || header == null || prev == null
            || header.TimeSignature.Numerator != prev.TimeSignature.Numerator
            || header.TimeSignature.Denominator.Value != prev.TimeSignature.Denominator.Value;

        if (clefPainted)
        {
            var clefModel = measure.Measure.Track?.IsPercussion() == true
                ? KtPaintModels.NEUTRAL
                : measure.Measure.Clef switch
                {
                    Models.Measure.ClefBass => KtPaintModels.BASS,
                    Models.Measure.ClefTenor => KtPaintModels.TENOR,
                    Models.Measure.ClefAlto => KtPaintModels.ALTO,
                    _ => KtPaintModels.TREBLE,
                };
            // The clef models are calibrated with their origin at the
            // TOP staff line (model y 0 = top line, y 2 = middle line:
            // the alto model's centre notch sits at y ≈ 2, the tenor's
            // at y ≈ 1, the neutral bars span y 1–3) — the reference's
            // SCORE_MIDDLE_LINES position is likewise the staff top,
            // despite the name. Passing ScoreMiddle here shifted every
            // clef two line spacings too low.
            context.DrawGeometry(ink, null, KtPaintModels.Build(clefModel, x, measure.ScoreTop, scale));
        }
        if (keyPainted)
            DrawKeySignature(context, x + measure.ClefPart, measure.ScoreTop, measure.Measure.Clef, prevKey, key);
        if (timePainted)
            DrawTimeSignature(context, x + measure.ClefPart + measure.KeyPart, middle, measure.Measure.TimeSignature);
        if (tempoPainted && header != null)
            DrawTempoMark(context, measure, x, header.Tempo, ink, typeface);
        if (tripletPainted && header != null)
            DrawTripletFeelMark(context, measure, x + (tempoPainted ? 45 : 0),
                header.TripletFeel, prev?.TripletFeel ?? MeasureHeader.TripletFeelNone, ink, typeface);
    }

 /// <summary>Tab-only header (the measure painter.paintTimeSignature's
    /// tablature branch): with the score hidden, the time signature is
    /// painted on the tab staff — digits (stringSpacing * 3) / 2 = 15
    /// tall (the height DrawTimeSignature already uses), centred on the
    /// tab staff's middle — under the same conditions the score header
    /// paints it (system start or a change), at the position
    /// ComputeHeaderParts reserved for it.</summary>
    private void DrawTabHeader(DrawingContext context, MeasureLayout measure)
    {
        var header = measure.Measure.Header;
        var prevMeasure = PreviousMeasure(measure.Measure);
        var prev = prevMeasure?.Header;
        bool timePainted = measure.FirstInSystem || prevMeasure == null || header == null || prev == null
            || header.TimeSignature.Numerator != prev.TimeSignature.Numerator
            || header.TimeSignature.Denominator.Value != prev.TimeSignature.Denominator.Value;
        if (!timePainted) return;
        var x = measure.X + MeasurePadding + measure.ClefPart + measure.KeyPart;
        DrawTimeSignature(context, x, TabTopFor(measure) + TabHeightFor(StringCount) / 2,
            measure.Measure.TimeSignature);
    }

 /// <summary>Tempo mark at a measure start (the measure painter.paintTempo +
 /// the tempo painter, scale 5): a note glyph for the tempo's base value
    /// with " = N" after it, sitting above the staff.</summary>
    private void DrawTempoMark(DrawingContext context, MeasureLayout measure, double x,
        Tempo tempo, IBrush ink, Typeface typeface)
    {
        const double scale = 5;
        double imgX = x;
        double imgY = measure.Y - 30;
        double width = Math.Round(scale * 1.33);        // 7
        double height = Math.Round(scale * 3.5);        // 18
        bool hollow = tempo.Base is Duration.Half or Duration.Whole;
        var head = KtPaintModels.Build(KtPaintModels.NOTE,
            imgX + (width - scale * 1.33), imgY + (height - scale), scale);
        if (hollow)
            context.DrawGeometry(new SolidColorBrush(Paper), new Pen(ink, 1.0), head);
        else
            context.DrawGeometry(ink, null, head);
        var pen = new Pen(ink, 1.0);
        if (tempo.Base != Duration.Whole)
            context.DrawLine(pen, new Point(imgX + width, imgY),
                new Point(imgX + width, imgY + height - 0.66 * scale));
        if (tempo.Base is Duration.Eighth or Duration.Sixteenth)
            context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.FOOTER_UP,
                imgX + width, imgY + 2.3 * scale, scale));
        if (tempo.Base == Duration.Sixteenth)
            context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.FOOTER_UP,
                imgX + width, imgY + 3.0 * scale, scale));
        if (tempo.Dotted)
            context.DrawEllipse(ink, null,
                new Point(imgX + 2 * scale, imgY + height - 0.66 * scale), 0.2 * scale, 0.2 * scale);
        var text = new FormattedText(" = " + tempo.RawValue.ToString(CultureInfo.CurrentCulture),
            CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, ink);
        context.DrawText(text, new Point(imgX + Math.Round(1.75 * scale) + 1, measure.Y - 25));
    }

 /// <summary>Triplet-feel mark (the measure painter.paintTripletFeel +
 /// the triplet-feel painter, scale 5): the old and new feel glyphs with
    /// " = " between them, bottom-aligned above the staff.</summary>
    private void DrawTripletFeelMark(DrawingContext context, MeasureLayout measure, double x,
        int currentFeel, int prevFeel, IBrush ink, Typeface typeface)
    {
        double yFeel = measure.Y - 34.5;  // glyphs with the top spacing (Feel8/Feel16)
        double yNone = measure.Y - 29.5;  // glyphs without (None8/None16)
        var equals = new FormattedText(" = ", CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, 11, ink);
        double fontX = x + 16;
        double x2 = fontX + equals.Width;
        void Pair(Action<double, double> first, Action<double, double> second, double y1, double y2)
        {
            first(x, y1);
            context.DrawText(equals, new Point(fontX, measure.Y - 25));
            second(x2, y2);
        }
        if (currentFeel == MeasureHeader.TripletFeelNone && prevFeel == MeasureHeader.TripletFeelEighth)
            Pair((gx, gy) => DrawFeel8(context, gx, gy, ink), (gx, gy) => DrawNone8(context, gx, gy, ink), yFeel, yNone);
        else if (currentFeel == MeasureHeader.TripletFeelNone && prevFeel == MeasureHeader.TripletFeelSixteenth)
            Pair((gx, gy) => DrawFeel16(context, gx, gy, ink), (gx, gy) => DrawNone16(context, gx, gy, ink), yFeel, yNone);
        else if (currentFeel == MeasureHeader.TripletFeelEighth)
            Pair((gx, gy) => DrawNone8(context, gx, gy, ink), (gx, gy) => DrawFeel8(context, gx, gy, ink), yNone, yFeel);
        else if (currentFeel == MeasureHeader.TripletFeelSixteenth)
            Pair((gx, gy) => DrawNone16(context, gx, gy, ink), (gx, gy) => DrawFeel16(context, gx, gy, ink), yNone, yFeel);
    }

 // The four triplet-feel glyphs:
    // pairs of filled heads with stems, beamed (None) or flagged with a
    // slur over them (Feel).
    private void DrawFeelHeads(DrawingContext context, double x, double headY, IBrush ink)
    {
        const double scale = 5, horiz = 1.5 * scale;
        context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.NOTE, x, headY, scale));
        context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.NOTE, x + horiz, headY, scale));
    }

    private void DrawFeelSlur(DrawingContext context, double x, double y, IBrush ink)
    {
        const double scale = 5, horiz = 1.5 * scale, oval = 1.33 * scale;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x, y + 1.2 * scale), false);
            ctx.CubicBezierTo(new Point(x + horiz / 2, y),
                new Point(x + 2 * oval + horiz / 2, y),
                new Point(x + 2 * oval + horiz, y + 1.2 * scale));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(ink, 1.0), geometry);
    }

    private void DrawFeel8(DrawingContext context, double x, double y, IBrush ink)
    {
        const double scale = 5, top = scale, vert = 2.5 * scale, horiz = 1.5 * scale, oval = 1.33 * scale;
        DrawFeelHeads(context, x, y + top + vert, ink);
        var pen = new Pen(ink, 1.0);
        double sx1 = x + Math.Round(oval), sx2 = x + Math.Round(oval + horiz);
        double stemBottom = y + Math.Round(top + vert + 0.33 * scale);
        context.DrawLine(pen, new Point(sx1, stemBottom), new Point(sx1, y + top));
        context.DrawLine(pen, new Point(sx2, stemBottom), new Point(sx2, y + top));
        context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.FOOTER_UP,
            sx2, y + top + 2.3 * scale, scale));
        DrawFeelSlur(context, x, y, ink);
    }

    private void DrawNone8(DrawingContext context, double x, double y, IBrush ink)
    {
        const double scale = 5, vert = 2.5 * scale, horiz = 1.5 * scale, oval = 1.33 * scale;
        DrawFeelHeads(context, x, y + vert, ink);
        var pen = new Pen(ink, 1.0);
        double sx1 = x + Math.Round(oval), sx2 = x + Math.Round(oval + horiz);
        double stemBottom = y + Math.Round(vert + 0.33 * scale);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(sx1, stemBottom), false);
            ctx.LineTo(new Point(sx1, y));
            ctx.LineTo(new Point(sx2, y));
            ctx.LineTo(new Point(sx2, stemBottom));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private void DrawFeel16(DrawingContext context, double x, double y, IBrush ink)
    {
        const double scale = 5, top = scale, vert = 2.5 * scale, horiz = 1.5 * scale, oval = 1.33 * scale;
        DrawFeelHeads(context, x, y + top + vert, ink);
        var pen = new Pen(ink, 1.0);
        double sx1 = x + Math.Round(oval), sx2 = x + Math.Round(oval + horiz);
        double stemBottom = y + Math.Round(top + vert + 0.33 * scale);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(sx1, stemBottom), false);
            ctx.LineTo(new Point(sx1, y + top));
            ctx.LineTo(new Point(sx2, y + top));
            ctx.LineTo(new Point(sx2, stemBottom));
            ctx.EndFigure(false);
            double tickY = y + Math.Round(top + 0.5 * scale);
            ctx.BeginFigure(new Point(x + Math.Round(oval + horiz - 0.55 * scale), tickY), false);
            ctx.LineTo(new Point(sx2, tickY));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
        DrawFeelSlur(context, x, y, ink);
    }

    private void DrawNone16(DrawingContext context, double x, double y, IBrush ink)
    {
        const double scale = 5, vert = 2.5 * scale, horiz = 1.5 * scale, oval = 1.33 * scale;
        DrawFeelHeads(context, x, y + vert, ink);
        var pen = new Pen(ink, 1.0);
        double sx1 = x + Math.Round(oval), sx2 = x + Math.Round(oval + horiz);
        double stemBottom = y + Math.Round(vert + 0.33 * scale);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(sx1, stemBottom), false);
            ctx.LineTo(new Point(sx1, y));
            ctx.LineTo(new Point(sx2, y));
            ctx.LineTo(new Point(sx2, stemBottom));
            ctx.EndFigure(false);
            double tickY = y + Math.Round(0.5 * scale);
            ctx.BeginFigure(new Point(sx1, tickY), false);
            ctx.LineTo(new Point(sx2, tickY));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

 /// <summary>Chord diagram + name for a beat (the chord painter.paint /
 /// the measure painter.paintChords): the diagram sits in the chord band
    /// above the score, centred on the beat, the name below it.</summary>
    private void DrawBeatChord(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        IBrush ink, Typeface typeface)
    {
        var chord = beatLayout.Beat.Chord;
        if (chord == null) return;
        var strings = CurrentTrack?.Strings.Count ?? chord.Strings.Length;
 // the chord painter: diagramWidth = 5 + 5/string + 8 (fret index),
        // diagramHeight = 6 + 6 * 6 frets = 42.
        double diagramWidth = 5 + 5.0 * strings + 8;
        const double diagramHeight = 42;
        double anchorX = beatLayout.CenterX + 4;
        double left = anchorX - (diagramWidth - 8) / 2 - 8;
        double top = measure.ChordBandTop;
        DrawChordDiagram(context, chord, left, top, strings, ink, typeface);
        if (!string.IsNullOrEmpty(chord.Name))
        {
            var name = new FormattedText(chord.Name, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, 10, ink);
            context.DrawText(name, new Point(anchorX - name.Width / 2, top + diagramHeight + 2));
        }
    }

 /// <summary>One chord diagram: white
    /// ground, string lines down, fret lines across, the first-fret
    /// number at the left, X/O marks over open and muted strings, filled
    /// dots for fretted notes.</summary>
    private void DrawChordDiagram(DrawingContext context, Chord chord, double left, double top,
        int stringCount, IBrush ink, Typeface typeface)
    {
        const double stringSpacing = 5, fretSpacing = 6, firstFretX = 8;
        double gridX = left + firstFretX + 5;
        double gridY = top + fretSpacing;
        double gridW = stringSpacing * (stringCount - 1);
        const double gridH = fretSpacing * 5;
        context.FillRectangle(new SolidColorBrush(Paper),
            new Rect(left, top, 5 + stringSpacing * stringCount + firstFretX, fretSpacing + gridH));
        var pen = new Pen(ink, 1.0);
        for (var i = 0; i < stringCount; i++)
        {
            var sx = gridX + stringSpacing * i;
            context.DrawLine(pen, new Point(sx, gridY), new Point(sx, gridY + gridH));
        }
        for (var f = 0; f <= 5; f++)
        {
            var fy = gridY + fretSpacing * f;
            context.DrawLine(pen, new Point(gridX, fy), new Point(gridX + gridW, fy));
        }
        int firstFret = chord.FirstFret;
        if (firstFret <= 0) firstFret = CalculateFirstFret(chord);
        if (firstFret > 1)
        {
            var label = new FormattedText(firstFret.ToString(CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 7, ink);
            context.DrawText(label, new Point(left + firstFretX - label.Width, gridY + fretSpacing / 2 - label.Height / 2));
        }
        // Notes: string 1 is stored first and drawn at the right.
        for (var i = 0; i < stringCount && i < chord.Strings.Length; i++)
        {
            var fret = chord.Strings[i];
            double noteX = gridX + stringSpacing * (stringCount - 1) - stringSpacing * i;
            if (fret < 0)
            {
                // Muted: an X above the grid.
                double s = 2;
                context.DrawLine(pen, new Point(noteX - s, top + 1), new Point(noteX + s, top + 5));
                context.DrawLine(pen, new Point(noteX - s, top + 5), new Point(noteX + s, top + 1));
            }
            else if (fret == 0)
            {
                context.DrawEllipse(null, pen, new Point(noteX, top + 3), 2, 2);
            }
            else
            {
                int row = fret - (firstFret - 1);
                if (row is >= 1 and <= 5)
                    context.DrawEllipse(ink, null,
                        new Point(noteX, gridY + row * fretSpacing - fretSpacing / 2), 2.5, 2.5);
            }
        }
    }

 /// <summary>the chord painter.calculateFirstFret: 1 when an open string is
    /// present and the highest fret fits the window, else the lowest
    /// fretted note.</summary>
    private static int CalculateFirstFret(Chord chord)
    {
        int min = int.MaxValue, max = int.MinValue;
        bool anyOpen = false;
        foreach (var fret in chord.Strings)
        {
            if (fret == 0) anyOpen = true;
            else if (fret > 0)
            {
                min = Math.Min(min, fret);
                max = Math.Max(max, fret);
            }
        }
        if (min == int.MaxValue) return 1;
        return anyOpen && max < 6 ? 1 : min;
    }

 /// <summary>Beat text: drawn at the beat's anchor in the
    /// text lane above the score.</summary>
    private void DrawBeatText(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        IBrush ink, Typeface typeface)
    {
        var value = beatLayout.Beat.Text?.Value;
        if (string.IsNullOrEmpty(value)) return;
        var text = new FormattedText(value, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, 10, ink);
        context.DrawText(text, new Point(beatLayout.CenterX - text.Width / 2, measure.TextLaneTop));
    }

 /// <summary>One lyric syllable under the tab staff:
    /// syllables are the track's lyric text split on spaces, assigned in
    /// order to non-rest beats from the Lyric.From measure.</summary>
    private void DrawBeatLyric(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        IBrush ink, Typeface typeface)
    {
        if (measure.LyricIndex < 0 || beatLayout.Beat.IsRestBeat) return;
        var lyrics = CurrentTrack?.Lyrics?.Lyrics;
        if (string.IsNullOrEmpty(lyrics)) return;
        var tokens = LyricTokens(lyrics);
        // This beat's syllable index: the measure's start index plus the
        // non-rest beats before it in the measure.
        int index = measure.LyricIndex;
        foreach (var b in measure.Beats)
        {
            if (b.Beat == beatLayout.Beat) break;
            if (!b.Beat.IsRestBeat) index++;
        }
        if (index >= tokens.Count) return;
        var syllable = tokens[index].Trim();
        if (syllable.Length == 0) return;
        var text = new FormattedText(syllable, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, 9, ink);
        context.DrawText(text, new Point(beatLayout.CenterX + 11 - text.Width / 2,
            TabBottomFor(measure) + 1));
    }

    private static List<string> LyricTokens(string lyrics)
        => lyrics.Replace('\n', ' ').Replace('\r', ' ').Split(' ').ToList();

    /// <summary>Hover ledger-line guides (EditorKit.paintSelection):
    /// 10-unit segments at every ledger step inside the track's playable
    /// range, at each beat of the hovered measure.</summary>
    private void DrawHoverGuides(DrawingContext context, MeasureLayout measure, IBrush faint)
    {
        var track = CurrentTrack;
        if (track == null || track.IsPercussion() || track.Strings.Count == 0) return;
        int minPitch = int.MaxValue, maxPitch = int.MinValue;
        foreach (var s in track.Strings)
        {
            minPitch = Math.Min(minPitch, s.Value);
            maxPitch = Math.Max(maxPitch, s.Value);
        }
        maxPitch += track.MaxFret;
        // The guides mark the playable range where notes are DRAWN, so
        // the range takes the track's notation shift like ScoreStep does.
        int notationShift = track.NotationShift;
        var key = measure.Measure.EffectiveKeySignature;
        int hiStep = ScoreStepForPitch(maxPitch + notationShift, key, measure.Measure.Clef);
        int loStep = ScoreStepForPitch(minPitch + notationShift, key, measure.Measure.Clef);
        var pen = new Pen(faint, 1);
        foreach (var bl in measure.Beats)
        {
            for (int s = 40; s <= hiStep; s += 2)
            {
                var y = NotationPitch.StaffY(measure.Y, s);
                context.DrawLine(pen, new Point(bl.CenterX - 5, y), new Point(bl.CenterX + 5, y));
            }
            for (int s = 28; s >= loStep; s -= 2)
            {
                var y = NotationPitch.StaffY(measure.Y, s);
                context.DrawLine(pen, new Point(bl.CenterX - 5, y), new Point(bl.CenterX + 5, y));
            }
        }
    }

    private Measure? PreviousMeasure(Measure measure)
    {
        var track = CurrentTrack;
        if (track == null) return null;
        var index = track.Measures.IndexOf(measure);
        return index > 0 ? track.Measures[index - 1] : null;
    }

    // The accidental offsets are the reference's, computed from the
    // staff TOP line (its SCORE_MIDDLE_LINES position), like the clef.
    private void DrawKeySignature(DrawingContext context, double x, double top, int clef, int previousKey, int currentKey)
    {
        var scale = ScoreLineSpacing;
        var clefIndex = Math.Clamp(clef - 1, 0, 3);
        var ox = x;
 // Naturals cancelling a previous sharp/flat key.
        if (previousKey is >= 1 and <= 7)
        {
            var naturalFrom = currentKey is >= 1 and <= 7 ? currentKey : 0;
            for (var i = naturalFrom; i < previousKey; i++)
            {
                var offset = (scale / 2) * NotationPitch.SharpPositions[clefIndex][i] - scale / 2;
                context.DrawGeometry(new SolidColorBrush(Ink), null,
                    KtPaintModels.Build(KtPaintModels.NATURAL, ox, top + offset, scale));
                ox += scale * 0.75;
            }
        }
        else if (previousKey is >= 8 and <= 14)
        {
            var naturalFrom = currentKey is >= 8 and <= 14 ? currentKey : 7;
            for (var i = naturalFrom; i < previousKey; i++)
            {
                var offset = (scale / 2) * NotationPitch.FlatPositions[clefIndex][i - 7] - scale / 2;
                context.DrawGeometry(new SolidColorBrush(Ink), null,
                    KtPaintModels.Build(KtPaintModels.NATURAL, ox, top + offset, scale));
                ox += scale * 0.75;
            }
        }
        if (currentKey is >= 1 and <= 7)
        {
            for (var i = 0; i < currentKey; i++)
            {
                var offset = (scale / 2) * NotationPitch.SharpPositions[clefIndex][i] - scale / 2;
                context.DrawGeometry(new SolidColorBrush(Ink), null,
                    KtPaintModels.Build(KtPaintModels.SHARP, ox, top + offset, scale));
                ox += scale * 0.75;
            }
        }
        else if (currentKey is >= 8 and <= 14)
        {
            for (var i = 7; i < currentKey; i++)
            {
                var offset = (scale / 2) * NotationPitch.FlatPositions[clefIndex][i - 7] - scale / 2;
                context.DrawGeometry(new SolidColorBrush(Ink), null,
                    KtPaintModels.Build(KtPaintModels.FLAT, ox, top + offset, scale));
                ox += scale * 0.75;
            }
        }
    }

 /// <summary>Paints a number with the number painter's engraved digit models:
 /// each digit's model at the given height,
    /// advancing by the digit width plus 0.1 * height margin.</summary>
    private static void DrawDigits(DrawingContext context, int number, double x, double y, double height, IBrush ink)
    {
        var digits = number.ToString(CultureInfo.InvariantCulture);
        var xMove = 0.0;
        foreach (var ch in digits)
        {
            var d = ch - '0';
            context.DrawGeometry(ink, null, KtPaintModels.Build(KtPaintModels.NUMBERS[d], x + xMove, y, height));
            xMove += KtPaintModels.NUMBER_WIDTHS[d] * height + KtPaintModels.NumberMargin * height;
        }
    }

    private void DrawTimeSignature(DrawingContext context, double x, double middle, TimeSignature? ts)
    {
        if (ts == null) return;
        var ink = new SolidColorBrush(Ink);
 // the measure painter.paintTimeSignature: each digit is scoreLineSpacing * 2
        // - scale tall (the model-space scale is 1 here; zoom is a layout
        // transform on the whole staff), the pair centred on the staff
        // middle — numerator above it, denominator below — and the narrower
        // number centred under the wider one.
        var height = 2 * ScoreLineSpacing - 1;
        var w1 = KtPaintModels.DigitsWidth(ts.Numerator, height);
        var w2 = KtPaintModels.DigitsWidth(ts.Denominator.Value, height);
        var wMove1 = w2 > w1 ? (w2 - w1) / 2 : 0;
        var wMove2 = w1 > w2 ? (w1 - w2) / 2 : 0;
        // Centre the pair where the old text digits were centred (x + 8),
        // so the signature keeps its horizontal place in the header.
        var left = x + 8 - Math.Max(w1, w2) / 2;
        DrawDigits(context, ts.Numerator, left + wMove1, middle - height, height, ink);
        DrawDigits(context, ts.Denominator.Value, left + wMove2, middle, height, ink);
    }

 // Per-beat stem geometry collected for beaming (the voice painter paints beams
    // over the stems of a beat group).
    private sealed class StemInfo
    {
        public required Beat Beat;
        public int Voice;
        public BeatGroupInfo? Group;
        public double X;
        // Y of the extreme head the stem starts from (lowest head for
        // up-stems, highest for down-stems); the line itself is drawn by
        // DrawScoreBeams, which also sets EndY to the beam line.
        public double HeadStartY;
        public double EndY;
        public bool Up;
        public int DurationValue;
        // Beam levels above an eighth (16th 1 extra, 32nd 2, 64th 3):
        // duration index - 2.
        public int Levels;
        // A staccato note on this voice: the dot is drawn beyond the stem
 // tip (or the beam) by DrawScoreBeams, the note painter-style.
        public bool Staccato;
    }

 // Closed hi-hat notes whose plus mark the reference suppresses because
    // the previous beat already contained a closed hi-hat (rebuilt every
    // render; see Render).
    private readonly HashSet<Note> _closedHatSuppressed = new();

    // The measure under the pointer (score-edition hover guides), and a
    // pending score-staff note edit recorded on press, fired on release
    // when the press did not become a drag.
    private MeasureLayout? _hoverMeasure;
    private (MeasureLayout Measure, BeatLayout Beat, int Step)? _pendingScoreEdit;

    private readonly List<StemInfo> _stems = new();

    /// <summary>True when a note gets no score-staff notation: a melodic
    /// note with no resolvable pitch, or a drum note whose pitch is not
    /// in the drum map (a raw number typed on a drum track — it shows in
    /// the tab as its number, but has no staff position).</summary>
    private static bool NoScoreNotation(Note note, bool isPercussion)
        => isPercussion ? !DrumMap.IsMapped(note.Value) : note.MidiPitch < 0;

    /// <summary>Score step for a note: on a drum track the drum map's step,
    /// otherwise the diatonic step for its WRITTEN pitch in the given
    /// key — the sounding pitch (string + fret) plus the track's
    /// notation shift (Track.NotationShift: the file's transposition,
    /// or +12 for guitar/bass-family tracks, which sound an octave
    /// below written). Every drawn element and every step-based hit
    /// test funnels through here, so they all follow the shift.</summary>
    private static int ScoreStep(Note note, int keySignature)
    {
        var track = note.Voice?.Beat?.Measure?.Track;
        if (track?.IsPercussion() == true)
            return DrumMap.StaffStep(note.Value);
 // the notation table.computePosition: the staff position depends
        // on the clef (SCORE_CLEF_OFFSETS treble 30, bass 18, tenor 22, alto
        // 24). KordTab steps are treble steps (top line 38), so shift by
        // (30 - clefOffset) to put the note on the same staff line
        // (bass +12, tenor +8, alto +6; treble unchanged). All four shifts
        // are even, so line/space parity — and the ledger-line fix below —
        // are unaffected. (swlabr.tg stores treble for every track, so this
        // changes nothing for that file; it fixes real bass/tenor/alto
        // clef measures, e.g. GP-imported bass tracks.)
        var clef = note.Voice?.Beat?.Measure?.Clef ?? Models.Measure.ClefTreble;
        return ScoreStepForPitch(note.MidiPitch + (track?.NotationShift ?? 0), keySignature, clef);
    }

    /// <summary>Score step for a raw pitch in a measure with the given
    /// clef: the diatonic step plus the clef shift (see ScoreStep).</summary>
    private static int ScoreStepForPitch(int pitch, int keySignature, int clef)
    {
        var step = NotationPitch.DiatonicStep(pitch, keySignature);
        var offset = clef switch
        {
            Models.Measure.ClefBass => 18,
            Models.Measure.ClefTenor => 22,
            Models.Measure.ClefAlto => 24,
            _ => 30,
        };
        return step + (30 - offset);
    }

 /// <summary>Score head for a drum note (
 /// the note painter.paintPercussionScoreNote): the shape comes from the drum
    /// map. X / effect-cymbal heads are drawn at scale (spacing - 2), the
    /// diamond and triangle at 0.8 spacings, the normal head by the usual
    /// filled/hollow rule; X-shaped heads sit 1px lower. The hi-hat
    /// modifier marks (circle for open, plus for closed — the closed plus
    /// suppressed when the previous beat already held a closed hi-hat)
    /// and the circle-around ring for side stick / china are painted
 /// with the head, at offsets from the head's origin.</summary>
    private void DrawDrumHead(DrawingContext context, Note note, double centerX, double y,
        bool filled, bool isSelected, bool suppressClosedHat, IBrush ink, IBrush accentBrush)
    {
        var brush = isSelected ? accentBrush : ink;
        double[] model;
        bool stroked;
        double scale, centerFx, centerFy;
        switch (DrumMap.Kind(note.Value))
        {
            case DrumKind.Cymbal:
                model = KtPaintModels.PERCUSSION_X; stroked = true;
                scale = ScoreLineSpacing - 2; centerFx = 0.667; centerFy = 0.5; break;
            case DrumKind.EffectCymbal:
                model = KtPaintModels.PERCUSSION_CYMBAL; stroked = true;
                scale = ScoreLineSpacing - 2; centerFx = 0.667; centerFy = 0.5; break;
            case DrumKind.SlantedDiamond:
                model = KtPaintModels.HARMONIC; stroked = false;
                scale = ScoreLineSpacing - 2 * (ScoreLineSpacing / 10); centerFx = 0.65; centerFy = 0.5; break;
            case DrumKind.Triangle:
                model = KtPaintModels.PERCUSSION_TRIANGLE; stroked = false;
                scale = ScoreLineSpacing - 2 * (ScoreLineSpacing / 10); centerFx = 0.667; centerFy = 0.417; break;
            default:
                model = KtPaintModels.NOTE; stroked = false;
                scale = (filled ? 0.9 : 0.8) * ScoreLineSpacing; centerFx = 0.665; centerFy = 0.5; break;
        }
        bool xKind = DrumMap.Kind(note.Value) is DrumKind.Cymbal or DrumKind.EffectCymbal;
        var fromX = centerX - centerFx * scale;
        var fromY = y - centerFy * scale + (xKind ? 1 : 0);
        var geometry = KtPaintModels.Build(model, fromX, fromY, scale);
        if (stroked)
            context.DrawGeometry(null, new Pen(brush, 1.0), geometry);
        else if (filled)
        {
            // The slanted-diamond and triangle heads are
            // PATH_FILL | PATH_DRAW — a 1px same-colour outline on top
            // of the fill sharpens their points; the normal filled
 // head is fill-only, like the reference's.
            var kind = DrumMap.Kind(note.Value);
            context.DrawGeometry(brush,
                kind is DrumKind.SlantedDiamond or DrumKind.Triangle ? new Pen(brush, 1.0) : null,
                geometry);
        }
        else
        {
            // Hollow heads are outline-only (PATH_DRAW): the
            // staff lines show through the head interior.
            context.DrawGeometry(null, new Pen(brush, 1.0), geometry);
        }

 // Modifier marks, anchored at the head's origin (the
        // mark scale is the head's scale).
        var pen = new Pen(brush, 1.0);
        switch (DrumMap.HatMarkFor(note.Value))
        {
            case HatMark.Open:
                context.DrawEllipse(null, pen,
                    new Point(fromX + 0.58 * scale, fromY - 0.66 * scale), 0.25 * scale, 0.25 * scale);
                break;
            case HatMark.Closed when !suppressClosedHat:
                context.DrawLine(pen,
                    new Point(fromX + 0.25 * scale, fromY - 0.66 * scale),
                    new Point(fromX + 0.91 * scale, fromY - 0.66 * scale));
                context.DrawLine(pen,
                    new Point(fromX + 0.58 * scale, fromY - 0.33 * scale),
                    new Point(fromX + 0.58 * scale, fromY - 0.99 * scale));
                break;
        }
        if (DrumMap.HasCircleAround(note.Value))
            context.DrawEllipse(null, pen,
                new Point(fromX + 0.5 * scale, fromY + 0.425 * scale), 0.8 * scale, 0.8 * scale);
    }

    /// <summary>Horizontal head offset per note in a chord: always zero.
    /// Every head of a chord shares one column on the one stem, the
    /// reference's arrangement — heads a diatonic second apart simply
    /// overlap in that column: notes that are part of the same chord
    /// are not placed next to each other, they all sit on the same
    /// stem. A Gould-style displacement (second-apart heads alternating
    /// sides of the stem) is deliberately not used; the method stays so
    /// the painter keeps one named place for the rule. The
    /// parameters are retained for that call-site stability.</summary>
    private static Dictionary<Note, double> SecondOffsets(List<Note> notes, int keySignature, bool up, double headWidth)
    {
        var offsets = new Dictionary<Note, double>();
        foreach (var note in notes) offsets[note] = 0;
        return offsets;
    }

    private void DrawScoreBeat(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        Dictionary<int, int> accidentalState, IBrush ink, IBrush accentBrush)
    {
        var beat = beatLayout.Beat;
        var cx = beatLayout.CenterX;
        var scoreTop = measure.Y;
        var isPercussion = beat.Measure?.Track?.IsPercussion() == true;
        // The accidental is spelled from the same written pitch the
        // head is drawn at (ScoreStep), so its per-octave measure state
        // keys on the drawn staff position.
        var notationShift = beat.Measure?.Track?.NotationShift ?? 0;

        // Score-only view: the offline effect marks move to lanes above
 // the score staff (the painters paint paintOfflineEffects in every mode);
        // with the tab shown they are painted from DrawTabBeat instead.
        // Skipped while playing, like all effect marks.
        if (!_showTab && !_isPlaying
            && _effectLanes.TryGetValue(measure.Y, out var scoreLanes))
        {
            foreach (var note in AllNotes(beat))
                DrawOfflineEffects(context, beatLayout, note, scoreLanes, ink);
        }

 // Ledger lines: ONE fixed segment
        // per beat, drawn only for the beat's lowest and highest notes
        // (across both voices), anchored on the beat centre at the head
        // extent — not one segment per note.
        {
            Note? minNote = null, maxNote = null;
            int minStep = int.MaxValue, maxStep = int.MinValue;
            foreach (var v in beat.Voices)
                foreach (var n in v.Notes)
                {
                    if (NoScoreNotation(n, isPercussion)) continue;
                    var s = ScoreStep(n, CurrentKeySignature);
                    if (s < minStep) { minStep = s; minNote = n; }
                    if (s > maxStep) { maxStep = s; maxNote = n; }
                }
            if (minNote != null)
            {
                var hw = LedgerHeadWidth(minNote);
                DrawLedgerLines(context, measure, cx - hw / 2, cx + hw / 2, minStep, ink);
            }
            if (maxNote != null && maxNote != minNote)
            {
                var hw = LedgerHeadWidth(maxNote);
                DrawLedgerLines(context, measure, cx - hw / 2, cx + hw / 2, maxStep, ink);
            }
        }

        for (var voiceIndex = 0; voiceIndex < 2; voiceIndex++)
        {
            var voice = beat.Voices[voiceIndex];
            if (voice.Notes.Count == 0)
            {
                // Rest voice: painted on the score only (never duplicated
 // on the tab staff), subject to hidden-silence rule.
                if (!RestHidden(beat, voiceIndex))
                    DrawScoreRest(context, measure, beatLayout, voiceIndex, ink);
                continue;
            }
            var voiceDuration = voice.Duration;

            // Stem direction comes from the beat's beam group;
 // see ComputeBeatGroups).
            measure.Groups.TryGetValue((beat, voiceIndex), out var group);
            var up = group?.Direction != Voice.DirectionDown;

            // Note-head scale: 0.9 spacings for filled heads (quarter
            // and shorter), 0.8 for hollow whole/half heads.
            var filled = voiceDuration.Value >= Duration.Quarter;
            var headScale = (filled ? 0.9 : 0.8) * ScoreLineSpacing;
            var headWidth = 1.33 * headScale;
            var headLeft = cx - headWidth / 2;
            var headRight = cx + headWidth / 2;
            double? topY = null, bottomY = null;
            // Head extents actually drawn; all heads share the beat
            // column, so the stem attaches to the column's outer edge.
            double? minHeadLeft = null, maxHeadRight = null;
            // Undrawn notes (unmapped drum numbers) are excluded from
            // the head-offset pass: they draw no head, so they must not
            // take part in chord geometry.
            var secondOffsets = SecondOffsets(
                voice.Notes.Where(n => !NoScoreNotation(n, isPercussion)).ToList(),
                CurrentKeySignature, up, headWidth);

            foreach (var note in voice.Notes)
            {
                // On a drum track the step comes from the drum map, not the
                // melodic pitch (a drum note's MidiPitch is meaningless).
                var step = ScoreStep(note, CurrentKeySignature);
                if (NoScoreNotation(note, isPercussion)) continue;
                var y = NotationPitch.StaffY(scoreTop, step);
                topY = topY == null ? y : Math.Min(topY.Value, y);
                bottomY = bottomY == null ? y : Math.Max(bottomY.Value, y);
                // This note's head column: always the beat column (every
                // head of a chord sits on the one stem; see SecondOffsets).
                var noteCx = cx + secondOffsets[note];
                var noteHeadLeft = noteCx - headWidth / 2;
                var noteHeadRight = noteCx + headWidth / 2;
                minHeadLeft = minHeadLeft == null ? noteHeadLeft : Math.Min(minHeadLeft.Value, noteHeadLeft);
                maxHeadRight = maxHeadRight == null ? noteHeadRight : Math.Max(maxHeadRight.Value, noteHeadRight);

 // Accidental before the head (the note painter paints it at
                // x - (scale - scale/4), y1 + scale/2). Drums have no
                // pitch spelling, so no accidental on a drum track.
                if (!isPercussion)
                {
                    var accidental = NotationPitch.AccidentalFor(note.MidiPitch + notationShift, CurrentKeySignature, accidentalState);
                    if (accidental != 0)
                    {
                        var model = accidental == 1 ? KtPaintModels.SHARP
                            : accidental == -1 ? KtPaintModels.FLAT : KtPaintModels.NATURAL;
                        var accX = noteHeadLeft - ScoreLineSpacing * 0.75;
                        context.DrawGeometry(ink, null,
                            KtPaintModels.Build(model, accX, y - ScoreLineSpacing * 0.1, ScoreLineSpacing));
                    }
                }

 // Note head: harmonic notes get the diamond
                // head, dead notes the X head, otherwise the normal head;
                // filled when duration >= quarter, hollow for whole/half
                // — hollow heads are OUTLINE ONLY (PATH_DRAW), so
                // staff lines show through them; filled harmonic heads
                // get fill + outline (PATH_FILL | PATH_DRAW). On a drum
                // track the head shape comes from the drum map instead.
                var isSelected = note == _selectedNote;
                if (isPercussion)
                {
                    DrawDrumHead(context, note, noteCx, y, filled, isSelected,
                        _closedHatSuppressed.Contains(note), ink, accentBrush);
                }
                else if (note.Effect.IsHarmonic)
                {
 // the note painter paints the HARMONIC model at the head
                    // position (scale 0.8 spacings), filled for quarter
                    // notes and shorter.
                    var s = 0.8 * ScoreLineSpacing;
                    var harmonicGeometry = KtPaintModels.Build(KtPaintModels.HARMONIC,
                        noteCx - 0.65 * s, y - 0.5 * s, s);
                    if (isSelected)
                        context.DrawGeometry(accentBrush, null, harmonicGeometry);
                    else if (filled)
                        context.DrawGeometry(ink, new Pen(ink, 1.0), harmonicGeometry);
                    else
                        context.DrawGeometry(null, new Pen(ink, 1.0), harmonicGeometry);
                }
                else if (note.Effect.DeadNote)
                {
 // the note painter paints the X head (PERCUSSION_X model) at
                    // the hollow-head scale, stroked, never filled.
                    var s = 0.8 * ScoreLineSpacing;
                    var xGeometry = KtPaintModels.Build(KtPaintModels.PERCUSSION_X,
                        noteCx - 0.667 * s, y - 0.5 * s, s);
                    context.DrawGeometry(null,
                        new Pen(isSelected ? accentBrush : ink, 1.0), xGeometry);
                }
                else
                {
                    var headGeometry = KtPaintModels.Build(KtPaintModels.NOTE,
                        noteCx - 0.665 * headScale, y - 0.5 * headScale, headScale);
                    if (isSelected)
                    {
                        context.DrawGeometry(accentBrush, null, headGeometry);
                    }
                    else if (filled)
                    {
                        context.DrawGeometry(ink, null, headGeometry);
                    }
                    else
                    {
                        context.DrawGeometry(null, new Pen(ink, 1.0), headGeometry);
                    }
                }

 // Grace note: small head, stem and
                // slash to the left of the main head, at the main note's
 // staff height — that is where the drawing draws it.
                if (note.Effect.IsGrace)
                    DrawScoreGrace(context, noteHeadLeft, y, ink);

                // Tie: crescent from the source note in the same measure
 // and voice.
                if (note.TiedNote)
                    DrawTie(context, measure, beatLayout, note, voiceIndex, noteCx, y, up, ink);

 // Dot(s) after the head (the note painter: at the head's centre
                // height, diameter 0.3 spacings, centre ~3 units past the
 // head's right edge — the painters paint at the note origin + 12,
                // ≈2.9 past its head edge; a second dot follows half a
                // spacing later).
                if (voiceDuration.Dotted || voiceDuration.DoubleDotted)
                {
                    var dotBrush = new SolidColorBrush(Ink);
                    var r = 1.5 * ScoreLineSpacing / 10;
                    context.DrawEllipse(dotBrush, null, new Point(noteHeadRight + 3, y), r, r);
                    if (voiceDuration.DoubleDotted)
                        context.DrawEllipse(dotBrush, null, new Point(noteHeadRight + 3 + ScoreLineSpacing / 2, y), r, r);
                }
            }

            // Stem: collected here, drawn by DrawScoreBeams — the line
            // runs from the extreme head on the far side (the lowest head
            // for up-stems, the highest for down-stems) to the group's
 // beam line.
            var hasStaccato = voice.Notes.Exists(n => n.Effect.Staccato);
            if (voiceDuration.Value >= Duration.Half && topY != null && bottomY != null)
            {
                // The stem attaches to the shared column's outer edge:
                // the left edge for down-stems (every head to the right
                // of the stem line), the right edge for up-stems (every
                // head to its left), inset one unit so the line meets
                // the head ink.
                var stemX = up ? (maxHeadRight ?? headRight) - 1 : (minHeadLeft ?? headLeft) + 1;
                _stems.Add(new StemInfo
                {
                    Beat = beat, Voice = voiceIndex, Group = group, X = stemX,
                    HeadStartY = up ? bottomY.Value : topY.Value,
                    Up = up, DurationValue = voiceDuration.Value,
                    Levels = voiceDuration.Value switch
                    {
                        Duration.Eighth => 1,
                        Duration.Sixteenth => 2,
                        Duration.ThirtySecond => 3,
                        Duration.SixtyFourth => 4,
                        _ => 0,
                    },
                    Staccato = hasStaccato,
                });
            }
            else if (hasStaccato && bottomY != null)
            {
                // Whole note: staccato dot below the lowest head.
                context.DrawEllipse(ink, null,
                    new Point(cx, bottomY.Value + ScoreLineSpacing + 2), 2.5, 2.5);
            }

 // Tremolo picking: slashes above the top head for
            // up-stems (and whole notes), below the lowest head for
            // down-stems, one per doubling from an 8th.
            EffectTremoloPicking? tremoloPicking = null;
            foreach (var n in voice.Notes)
                if (n.Effect.TremoloPicking != null) { tremoloPicking = n.Effect.TremoloPicking; break; }
            if (tremoloPicking != null && topY != null && bottomY != null)
            {
                var slashes = TremoloPickingSlashCount(tremoloPicking.Duration.Value);
                if (slashes > 0)
                {
                    double tpX, tpY;
                    if (voiceDuration.Value >= Duration.Half)
                    {
                        tpX = up ? headRight - 1 : headLeft + 1;
                        tpY = up ? topY.Value - ScoreLineSpacing - 4 : bottomY.Value + ScoreLineSpacing + 4;
                    }
                    else
                    {
                        tpX = cx;
                        tpY = topY.Value - ScoreLineSpacing - 4;
                    }
                    var slashPen = new Pen(ink, 1.4);
                    for (var i = 0; i < slashes; i++)
                    {
                        context.DrawLine(slashPen,
                            new Point(tpX - 3, tpY + 1), new Point(tpX + 4, tpY - 1));
                        tpY += 4;
                    }
                }
            }
        }
    }

 /// <summary>Head width of a note at its voice's duration (head
    /// scale: 1.33 x 0.9 spacings filled, 1.33 x 0.8 hollow) — the
    /// extent the beat-level ledger segment is anchored on.</summary>
    private static double LedgerHeadWidth(Note note)
    {
        var filled = (note.Voice?.Duration.Value ?? Duration.Quarter) >= Duration.Quarter;
        return 1.33 * (filled ? 0.9 : 0.8) * ScoreLineSpacing;
    }

    /// <summary>The staff steps that take a ledger line for a note at
    /// the given step. Ledger lines sit on LINE steps (even) only, and
    /// the rounding toward them is asymmetric — it always rounds
    /// TOWARD the staff. Below the staff a space note rounds up: B3 at
    /// step 27 takes the C4 line at 28, the line between the staff and
    /// the note (rounding down there would draw a line through the
    /// notehead, the old low-space-note bug, e.g. B3/G3/A2 on a
    /// rhythm-guitar track). Above the staff a space note rounds down:
    /// G5 at step 39, the space above the top line, takes NO line —
    /// the A5 line at 40 belongs only to a note at 40 itself or beyond
    /// it (41 takes 40 below it, 42 takes 40 and 42). Rounding up
    /// above the staff, as the first version did symmetrically, drew a
    /// phantom line across the top of every step-39 notehead.</summary>
    private static List<int> LedgerLineSteps(int step)
    {
        var steps = new List<int>();
        var above = step % 2 == 0 ? step : step - 1;
        for (var s = above; s >= 40; s -= 2) steps.Add(s);
        var below = step % 2 == 0 ? step : step + 1;
        for (var s = below; s <= 28; s += 2) steps.Add(s);
        return steps;
    }

    private void DrawLedgerLines(DrawingContext context, MeasureLayout measure, double headLeft, double headRight, int step, IBrush ink)
    {
        // Staff lines are at steps 30..38 (E4..F5); ledger lines continue
        // every 2 steps beyond. Called once per beat extreme (see
 // DrawScoreBeat), the beat painter.paintExtraLines-style. Which
        // steps take a line is LedgerLineSteps' call.
        var pen = new Pen(ink, 1);
        foreach (var s in LedgerLineSteps(step))
        {
            var y = NotationPitch.StaffY(measure.Y, s);
            context.DrawLine(pen, new Point(headLeft - 3, y), new Point(headRight + 3, y));
        }
    }

 /// <summary>the note painter.getNoteForTie: the note a tied note ties
    /// from — searched in the SAME measure and voice, on the same
    /// string, scanning earlier beats backwards from the nearest; a
    /// rest in that voice blocks the search (returns null), a beat
    /// without a note on the string does not. Returns the source note
    /// and its beat layout, or null when there is no source (callers
 /// then paint stub).</summary>
    private static (Note Note, BeatLayout Layout)? NoteForTie(MeasureLayout measure, Beat beat,
        int voiceIndex, int stringNumber)
    {
        var beats = measure.Measure.Beats;
        var index = beats.IndexOf(beat);
        for (var i = index - 1; i >= 0; i--)
        {
            var v = beats[i].Voices[voiceIndex];
            if (v.Notes.Count == 0) return null; // a rest voice blocks
            foreach (var n in v.Notes)
            {
                if (n.String != stringNumber) continue;
                foreach (var b in measure.Beats)
                    if (b.Beat == beats[i]) return (n, b);
                return null;
            }
        }
        return null;
    }

    private void DrawTie(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout, Note note,
        int voiceIndex, double noteCx, double y, bool up, IBrush ink)
    {
 // Source per the note painter.getNoteForTie (see NoteForTie); when no
 // source is found the reference still paints the tie, as a stub starting
        // 20 units left of the head.
        double tX = noteCx - 20, tY = y + ScoreLineSpacing / 2;
        var source = NoteForTie(measure, beatLayout.Beat, voiceIndex, note.String);
        if (source != null)
        {
            tX = source.Value.Layout.CenterX + 10;
            tY = NotationPitch.StaffY(measure.Y, ScoreStep(source.Value.Note, CurrentKeySignature))
                + ScoreLineSpacing / 2;
        }
        double width = noteCx - tX - 3;
        if (width <= 0) return;
 // Filled crescent: two cubics whose
        // control points sit at the ENDPOINTS at height h1 (outer) and
        // h2 (inner) — the outer edge bulges 0.75 * h1 with a flat
        // plateau, centre thickness 0.75 * (h1 - h2); the bulge is
        // below the heads for up-stem groups, above for down-stem.
        int dir = up ? 1 : -1;
        double h1 = ScoreLineSpacing / 2, h2 = ScoreLineSpacing / 2 - 2;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(tX, tY), true);
            ctx.CubicBezierTo(new Point(tX, tY + dir * h1), new Point(tX + width, tY + dir * h1),
                new Point(tX + width, tY));
            ctx.CubicBezierTo(new Point(tX + width, tY + dir * h2), new Point(tX, tY + dir * h2),
                new Point(tX, tY));
            ctx.EndFigure(true);
        }
        context.DrawGeometry(ink, null, geometry);
    }

 /// <summary>Grace note on the score: small
    /// head, stem, flag and slash to the left of the main head, drawn at
 /// the main note's staff height — that is where the drawing draws it, at
    /// ScoreLineSpacing / 2.25 scale.</summary>
    private void DrawScoreGrace(DrawingContext context, double headLeft, double y, IBrush ink)
    {
        var scale = ScoreLineSpacing / 2.25;
        var stemX = headLeft - 2 * scale;
        var gy = y + scale / 3;
 // Flag.
        context.DrawGeometry(ink, null,
            KtPaintModels.Build(KtPaintModels.FOOTER_UP, stemX - 1, gy, scale));
        // Stem.
        var pen = new Pen(ink, 1);
        context.DrawLine(pen,
            new Point(stemX, gy - 2 * scale),
            new Point(stemX, gy + 2 * scale - scale / 4));
        // Small head, filled.
        context.DrawGeometry(ink, null,
            KtPaintModels.Build(KtPaintModels.NOTE, stemX - scale * 1.33, gy + scale + scale / 4, scale));
        // Slash across the stem.
        context.DrawLine(pen,
            new Point(stemX - scale, gy), new Point(stemX + scale, gy - scale));
    }

 /// <summary>hidden-silence rule:
    /// a rest voice is not painted when the other voice sounds with an
    /// equal duration, or when this voice does not take part at all.
    /// When both voices rest, KordTab's auto-filled beats (both voices
    /// flagged empty) draw one rest; two genuine rest voices both draw
    /// unless their durations match, in which case voice 0 hides.</summary>
    private static bool RestHidden(Beat beat, int voiceIndex)
    {
        var voice = beat.Voices[voiceIndex];
        var other = beat.Voices[1 - voiceIndex];
        if (other.Notes.Count > 0)
        {
            if (voice.Empty) return true;
            return voice.Duration.IsEqual(other.Duration);
        }
        if (voice.Empty && other.Empty) return voiceIndex == 1;
        if (voice.Empty) return true;
        if (other.Empty) return false;
        return voiceIndex == 0 && voice.Duration.IsEqual(other.Duration);
    }

    private void DrawScoreRest(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout, int voiceIndex, IBrush ink)
    {
        var beat = beatLayout.Beat;
        var voice = beat.Voices[voiceIndex];
        var duration = voice.Duration;
        var cx = beatLayout.CenterX;
 // the voice painter.paintSilence / updateSilenceSpacing: glyph scale =
        // scoreLineSpacing / 9; the whole rest hangs one spacing below
        // the top, the half rest sits on the middle line, the rest are
        // centred in the staff, each by its own glyph height.
        var scale = ScoreLineSpacing / 9.0;
        double glyphHeight = scale * (duration.Value switch
        {
            Duration.Whole or Duration.Half => 3.6513581,
            Duration.Quarter => 16,
            Duration.Eighth => 12,
            Duration.Sixteenth => 16,
            Duration.ThirtySecond => 24,
            Duration.SixtyFourth => 28,
            _ => 16,
        });
        double relY = duration.Value switch
        {
            Duration.Whole => ScoreLineSpacing,
            Duration.Half => 2 * ScoreLineSpacing - glyphHeight,
            _ => 2 * ScoreLineSpacing - glyphHeight / 2,
        };
        var other = beat.Voices[1 - voiceIndex];
        if (other.Notes.Count > 0)
        {
            // A sounding other voice pushes the rest clear of its heads:
            // below its lowest head when its stems go up, above its
            // highest head when they go down.
            measure.Groups.TryGetValue((beat, 1 - voiceIndex), out var otherGroup);
            var key = measure.Measure.EffectiveKeySignature;
            double otherTop = double.MaxValue, otherBottom = double.MinValue;
            foreach (var n in other.Notes)
            {
                var ny = NotationPitch.StaffY(0, ScoreStep(n, key));
                otherTop = Math.Min(otherTop, ny);
                otherBottom = Math.Max(otherBottom, ny);
            }
            if (otherGroup?.Direction == Voice.DirectionDown)
                relY = Math.Min(relY, otherTop - glyphHeight - ScoreLineSpacing);
            else
                relY = Math.Max(relY, otherBottom + 2 * ScoreLineSpacing);
        }
        else if (!voice.Empty && !other.Empty && !duration.IsEqual(other.Duration))
        {
 // Two genuine rest voices, both drawn: the voices are banded by them three
            // spacings apart around the staff centre.
            relY = relY - 1.5 * ScoreLineSpacing + 3 * ScoreLineSpacing * voiceIndex;
        }
        double[]? model = duration.Value switch
        {
            Duration.Whole => KtPaintModels.WHOLE,
            Duration.Half => KtPaintModels.HALF,
            Duration.Quarter => KtPaintModels.QUARTER,
            Duration.Eighth => KtPaintModels.EIGHTH,
            Duration.Sixteenth => KtPaintModels.SIXTEENTH,
            Duration.ThirtySecond => KtPaintModels.THIRTY_SECOND,
            Duration.SixtyFourth => KtPaintModels.SIXTY_FOURTH,
            _ => KtPaintModels.QUARTER,
        };
        var glyphX = cx - 10;
        context.DrawGeometry(ink, null, KtPaintModels.Build(model, glyphX, measure.Y + relY, scale));
        if (duration.Dotted || duration.DoubleDotted)
        {
            var dotBrush = new SolidColorBrush(Ink);
            context.DrawEllipse(dotBrush, null, new Point(glyphX + 10, measure.Y + relY + 2), 1.5, 1.5);
            if (duration.DoubleDotted)
                context.DrawEllipse(dotBrush, null, new Point(glyphX + 15, measure.Y + relY + 2), 1.5, 1.5);
        }
    }

 /// <summary>Tuplet brackets, following
 /// the measure painter.paintDivisionTypes / paintDivisionType: per voice,
    /// consecutive beats with the same non-normal division are grouped,
    /// and a bracket with the division's "enters" number is drawn over
    /// the group. A group ends when the division changes or when the
    /// accumulated tuplet length completes (enters notes of the group's
 /// shortest value, rule). Voice 0 brackets sit in the
    /// division-type lane above the score, voice 1 in the matching lane
    /// below it.</summary>
    private void DrawTupletBrackets(DrawingContext context, MeasureLayout measure, IBrush ink, Typeface typeface)
    {
        for (var voiceIndex = 0; voiceIndex < 2; voiceIndex++)
        {
            DivisionType? groupDivision = null;
            double groupX1 = 0, groupX2 = 0;
 // Accumulated tuplet length in units of 1/64 (Duration.SHORTEST).
            int tupletDuration = 0;
            // Largest value (shortest note) in the group so far.
            int tupletShortest = 0;
            double laneY = voiceIndex == 0 ? measure.Div1LaneTop + 4 : measure.Div2LaneTop;
            int tickDir = voiceIndex == 0 ? 1 : -1;
            void Flush()
            {
                if (groupDivision != null)
                    DrawTupletBracket(context, groupDivision, groupX1, groupX2, laneY, tickDir, ink, typeface);
                groupDivision = null;
                tupletDuration = 0;
                tupletShortest = 0;
            }
            foreach (var beatLayout in measure.Beats)
            {
                if (!VoiceParticipates(beatLayout.Beat, voiceIndex))
                {
                    Flush();
                    continue;
                }
                var d = beatLayout.Beat.Voices[voiceIndex].Duration;
                var div = d.Division;
                if (div == null || div.IsNormal)
                {
                    Flush();
                    continue;
                }
                if (groupDivision != null &&
                    (!div.IsEqual(groupDivision) ||
                     (tupletDuration != 0 &&
                      tupletDuration == groupDivision.Enters * groupDivision.Times * Duration.SixtyFourth / tupletShortest)))
                {
                    Flush();
                }
                groupX2 = beatLayout.CenterX;
                if (groupDivision == null)
                {
                    groupDivision = div;
                    groupX1 = groupX2;
                }
                tupletDuration += Duration.SixtyFourth * div.Times / d.Value;
                tupletShortest = Math.Max(tupletShortest, d.Value);
            }
            Flush();
        }
    }

    /// <summary>One tuplet bracket: a horizontal line with short end
    /// ticks pointing toward the staff and the "enters" number in a gap
 /// in the middle.</summary>
    private void DrawTupletBracket(DrawingContext context, DivisionType division,
        double beatX1, double beatX2, double y, int tickDir, IBrush ink, Typeface typeface)
    {
        var label = division.Enters.ToString(CultureInfo.CurrentCulture);
        var labelText = new FormattedText(label, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, 11, ink);
        var x1 = beatX1 - 8;
        var x2 = beatX2 + 8;
        var xCenter = (x1 + x2) / 2;
        var halfLabel = labelText.Width / 2 + 3;
        var pen = new Pen(ink, 1);
        context.DrawLine(pen, new Point(x1, y + tickDir * 4), new Point(x1, y));
        context.DrawLine(pen, new Point(x2, y + tickDir * 4), new Point(x2, y));
        context.DrawLine(pen, new Point(x1, y), new Point(xCenter - halfLabel, y));
        context.DrawLine(pen, new Point(xCenter + halfLabel, y), new Point(x2, y));
        context.DrawText(labelText, new Point(xCenter - labelText.Width / 2, y - labelText.Height / 2));
    }

    /// <summary>Stems, beams and flags for one measure:
 /// each beam
    /// group's stems run from their extreme head to the group's slanted
 /// beam line. Beamed notes get one beam quad per
    /// level (thickness 4, successive levels 6 closer to the heads); a
    /// stem alone at a level gets a short hook toward its neighbour; a
    /// group of one unbeamed note gets stacked FOOTER flags, one per
    /// level.</summary>
    private void DrawScoreBeams(DrawingContext context, MeasureLayout measure, IBrush ink)
    {
        // This measure's stems, grouped by their beam group.
        var byGroup = new Dictionary<BeatGroupInfo, List<StemInfo>>();
        var order = new List<BeatGroupInfo>();
        foreach (var stem in _stems)
        {
            if (stem.Group == null) continue;
            if (!measure.Beats.Exists(b => b.Beat == stem.Beat)) continue;
            if (!byGroup.TryGetValue(stem.Group, out var list))
            {
                list = new List<StemInfo>();
                byGroup[stem.Group] = list;
                order.Add(stem.Group);
            }
            list.Add(stem);
        }
        var stemPen = new Pen(ink, 1.0);
        var beamBrush = new SolidColorBrush(Ink);
        foreach (var group in order)
        {
            var stems = byGroup[group];
            stems.Sort((a, b) => a.X.CompareTo(b.X));
            bool up = group.Direction == Voice.DirectionUp;
            double firstX = stems[0].X, lastX = stems[^1].X;
            double BeamYAt(double x) => GroupBeamY(group, measure, x, firstX, lastX);
            foreach (var s in stems)
            {
                s.EndY = BeamYAt(s.X);
                context.DrawLine(stemPen,
                    new Point(s.X, s.HeadStartY + (up ? -2 : 2)), new Point(s.X, s.EndY));
            }
            if (stems.Count == 1)
            {
                var s = stems[0];
                if (s.Levels >= 1)
                {
                    // Unbeamed: stacked FOOTER flags at the stem tip,
 // one per level, each
                    // half a spacing further from the tip than the last.
                    int dir = up ? -1 : 1;
                    var model = up ? KtPaintModels.FOOTER_UP : KtPaintModels.FOOTER_DOWN;
                    for (var i = 0; i < s.Levels; i++)
                    {
                        var hY = s.EndY - 2 * ScoreLineSpacing * dir
                            - i * (ScoreLineSpacing / 2) * dir;
                        context.DrawGeometry(ink, null,
                            KtPaintModels.Build(model, s.X - 0.5, hY, ScoreLineSpacing));
                    }
                }
                if (s.Staccato)
                    context.DrawEllipse(ink, null, new Point(s.X, s.EndY + (up ? -4 : 4)), 2.5, 2.5);
                continue;
            }
            int dirSign = up ? -1 : 1;
            int maxLevels = 0;
            foreach (var s in stems) maxLevels = Math.Max(maxLevels, s.Levels);
            for (var level = 1; level <= maxLevels; level++)
            {
                var run = new List<StemInfo>();
                void FlushRun()
                {
                    if (run.Count >= 2)
                    {
                        double y1 = BeamYAt(run[0].X) - (level - 1) * 6 * dirSign;
                        double y2 = BeamYAt(run[^1].X) - (level - 1) * 6 * dirSign;
                        DrawBeamQuad(context, beamBrush, run[0].X - 0.5, y1, run[^1].X + 0.5, y2);
                    }
                    else if (run.Count == 1)
                    {
                        // Partial beam (hook): toward the next stem when
                        // there is one, back toward the previous when
 // this stem ends the group (the voice painter's
                        // NONE_LEFT / NONE_RIGHT joins).
                        var s = run[0];
                        bool hasNext = stems[^1] != s;
                        double hx1 = hasNext ? s.X : s.X - 5;
                        double hx2 = hasNext ? s.X + 6 : s.X;
                        double y1 = BeamYAt(hx1) - (level - 1) * 6 * dirSign;
                        double y2 = BeamYAt(hx2) - (level - 1) * 6 * dirSign;
                        DrawBeamQuad(context, beamBrush, hx1, y1, hx2, y2);
                    }
                    run.Clear();
                }
                foreach (var s in stems)
                {
                    if (s.Levels >= level) run.Add(s);
                    else FlushRun();
                }
                FlushRun();
            }
 // Staccato dots beyond the beam.
            foreach (var s in stems)
            {
                if (!s.Staccato) continue;
                context.DrawEllipse(ink, null, new Point(s.X, s.EndY + (up ? -4 : 4)), 2.5, 2.5);
            }
        }
    }

    /// <summary>One beam segment: a filled quad 4 thick centred on the
 /// line from (x1, y1) to (x2, y2) (the voice painter's beam quads use
    /// lineWidth(2) = 2 as the half-thickness).</summary>
    private static void DrawBeamQuad(DrawingContext context, IBrush brush,
        double x1, double y1, double x2, double y2)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x1, y1 - 2), true);
            ctx.LineTo(new Point(x2, y2 - 2));
            ctx.LineTo(new Point(x2, y2 + 2));
            ctx.LineTo(new Point(x1, y1 + 2));
            ctx.EndFigure(true);
        }
        context.DrawGeometry(brush, null, geometry);
    }

    private void DrawTabBeat(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        IBrush ink, IBrush accentBrush, IBrush whiteBrush, IBrush scaleBrush, Typeface typeface)
    {
        var tabTop = TabTopFor(measure);
        var stringCount = StringCount;
        _effectLanes.TryGetValue(measure.Y, out var lanes);
        foreach (var note in AllNotes(beatLayout.Beat))
        {
            if (note.String < 1 || note.String > stringCount) continue;
            var y = tabTop + (note.String - 1) * TabStringSpacing;
 // tab label: "X" for a dead note, "(fret)" for a
 // ghost note, the fret otherwise.
            var fretText = FretLabel(note);
            var isSelected = note == _selectedNote;
            // Scale highlight (Tools > Scale): an in-scale note's fret
            // box is tinted; the selection colour still wins. Drum pitches
            // are not scale notes, so a drum track never gets the tint.
            var isPercussionNote = note.Voice?.Beat?.Measure?.Track?.IsPercussion() == true;
            var inScale = !isPercussionNote && _scalePitchClasses != null && note.MidiPitch >= 0
                && _scalePitchClasses.Contains(((note.MidiPitch % 12) + 12) % 12);
            var formatted = new FormattedText(fretText, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, TabFontSize, isSelected ? whiteBrush : ink);
            var rect = FretBoxRect(beatLayout, y, formatted);
 // A tied note never gets a tab label (the note painter
            // paintTablatureNote): with the score shown the tie lives on
            // the score staff and the tab stays clean; with the score
            // hidden the tie arc is painted INSTEAD of the number.
            var suppressLabel = note.TiedNote;
            // The fret number has NO background fill (a filled slot
            // would merge in chords and eat the string lines between
            // chord notes): the string line itself is drawn in
            // segments that stop at the label and resume after it (see
            // DrawTabStringLine), so the digit sits in a gap in its own
            // line and every other line runs unbroken past it. The
            // selection highlight and the scale tint still fill their
            // box in their cases; those are deliberate highlights.
            if (!suppressLabel)
            {
                if (isSelected)
                    context.DrawRectangle(accentBrush, null, rect, 2, 2);
                else if (inScale)
                    context.DrawRectangle(scaleBrush, null, rect);
                context.DrawText(formatted, new Point(rect.X + 3, rect.Y + 1));
            }

            // Tie arc under the tab note (tab-only display, as above;
 // the note painter paintTablatureNote's tied branch): a filled
            // crescent anchored mid-space below the string line
            // (stringY + stringSpacing/2), bulging down by
            // stringSpacing/3 (outer) and stringSpacing/3 + 2 (inner).
            // It runs from the source note's centre + 5 — the source is
 // getNoteForTie note (same measure/voice/string) — or,
            // with no source, from a stub 2 string spacings left of
            // this note; it ends at this note's centre.
            if (note.TiedNote && !_showScore)
            {
                var source = NoteForTie(measure, beatLayout.Beat, note.Voice?.Index ?? 0, note.String);
                double tX = source != null
                    ? source.Value.Layout.CenterX + 5
                    : beatLayout.CenterX - 2 * TabStringSpacing;
                double tY = y + TabStringSpacing / 2;
                double tWidth = beatLayout.CenterX - tX;
                if (tWidth > 0)
                {
                    double h1 = TabStringSpacing / 3, h2 = h1 + 2;
                    var geometry = new StreamGeometry();
                    using (var ctx = geometry.Open())
                    {
                        ctx.BeginFigure(new Point(tX, tY), true);
                        ctx.CubicBezierTo(new Point(tX, tY + h1), new Point(tX + tWidth, tY + h1),
                            new Point(tX + tWidth, tY));
                        ctx.CubicBezierTo(new Point(tX + tWidth, tY + h2), new Point(tX, tY + h2),
                            new Point(tX, tY));
                        ctx.EndFigure(true);
                    }
                    context.DrawGeometry(ink, null, geometry);
                }
            }

 // Tab effect marks and offline
            // effect marks (paintOfflineEffects): both are skipped
 // while the player runs (play mode paints only the
            // notes themselves).
            if (!_isPlaying)
            {
                DrawTabNoteEffects(context, measure, beatLayout, note, y, rect, lanes, ink, typeface);
                if (lanes != null)
                    DrawOfflineEffects(context, beatLayout, note, lanes, ink);
            }
        }

 // Rest beat in the tab: the reference draws the silence symbol on the
        // tab staff only when the score is hidden — with the score shown
 // the rest is painted once, on the score.
        if (beatLayout.Beat.IsRestBeat && !_showScore)
        {
            var duration = BeatDuration(beatLayout.Beat);
            var scale = TabStringSpacing / 10.0;
            double[]? model = duration.Value switch
            {
                Duration.Whole => KtPaintModels.WHOLE,
                Duration.Half => KtPaintModels.HALF,
                Duration.Quarter => KtPaintModels.QUARTER,
                Duration.Eighth => KtPaintModels.EIGHTH,
                Duration.Sixteenth => KtPaintModels.SIXTEENTH,
                Duration.ThirtySecond => KtPaintModels.THIRTY_SECOND,
                Duration.SixtyFourth => KtPaintModels.SIXTY_FOURTH,
                _ => KtPaintModels.QUARTER,
            };
            var midY = tabTop + TabHeightFor(stringCount) / 2;
            context.DrawGeometry(ink, null, KtPaintModels.Build(model, beatLayout.CenterX - 4, midY - 9, scale));
        }
    }

    // ---- Effect marks -------------------------------------------------------
    // The effect painters (paintBend, paintVibrato, paintTrill, paintSlide,
    // paintHammer, paintTremoloBar, paintFadeIn, paintAccentuated,
    // paintHeavyAccentuated, paintGrace and the offline-effects lane
    // layout in paintOfflineEffects).
    // TuxGuitar is Copyright (C) the TuxGuitar contributors, licensed
    // under the GNU Lesser General Public License v2.1 (LGPL-2.1); these
    // methods are translations of that code by Andrew Kordula, 2026,
    // and are therefore also LGPL-2.1.
    // Deliberate deviations, marked
    // where they occur: slide/hammer lines start and end at the fret-box
    // edges instead of 5 units past the note centre, so they never
    // overprint a fret number; the bend amplitude label is shifted 3px
    // right of the arrow tip for the same reason. (Bend points are
    // quarter-tones — the amplitude label indexes the table
    // with the raw movement value.)

 /// <summary>Tab label for a note. On a drum track
    /// the label is the MIDI note number (the GM drum pitch, e.g. 36 kick,
    /// 38 snare, 42 closed hi-hat), not the drum's short name — the user's
 /// explicit choice, overriding drum-name tab here.</summary>
    private static string FretLabel(Note note)
    {
        if (note.Voice?.Beat?.Measure?.Track?.IsPercussion() == true)
            return note.Effect.DeadNote ? "X" : note.Value.ToString(CultureInfo.CurrentCulture);
        return note.Effect.DeadNote ? "X"
            : note.Effect.GhostNote ? "(" + note.Value.ToString(CultureInfo.CurrentCulture) + ")"
            : note.Value.ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>Draws one tab string line across a measure, in segments
    /// that skip the span of every fret label sitting on that string
    /// (the label's advance width + 1px breathing room a side, centred
    /// on the beat). Tied notes draw no label, so they cause no break.
    /// Nothing is filled behind the labels — the line simply isn't
    /// drawn where a digit sits.</summary>
    private void DrawTabStringLine(DrawingContext context, Pen linePen, MeasureLayout measure,
        int stringNumber, double y, Typeface typeface)
    {
        double x0 = measure.X, x1 = measure.X + measure.Width;
        var gaps = new List<(double Start, double End)>();
        foreach (var beatLayout in measure.Beats)
        {
            foreach (var note in AllNotes(beatLayout.Beat))
            {
                if (note.String != stringNumber || note.TiedNote) continue;
                var formatted = new FormattedText(FretLabel(note), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, TabFontSize, Brushes.Black);
                double half = formatted.Width / 2 + 1;
                gaps.Add((beatLayout.CenterX - half, beatLayout.CenterX + half));
            }
        }
        if (gaps.Count == 0)
        {
            context.DrawLine(linePen, new Point(x0, y), new Point(x1, y));
            return;
        }
        gaps.Sort((a, b) => a.Start.CompareTo(b.Start));
        double cursor = x0;
        foreach (var (start, end) in gaps)
        {
            double gapStart = Math.Max(start, x0), gapEnd = Math.Min(end, x1);
            if (gapStart > cursor)
                context.DrawLine(linePen, new Point(cursor, y), new Point(gapStart, y));
            cursor = Math.Max(cursor, gapEnd);
        }
        if (cursor < x1)
            context.DrawLine(linePen, new Point(cursor, y), new Point(x1, y));
    }

    private static Rect FretBoxRect(BeatLayout beatLayout, double stringY, FormattedText formatted)
    {
        const double padX = 3;
        const double padY = 1;
        return new Rect(
            beatLayout.CenterX - formatted.Width / 2 - padX,
            stringY - formatted.Height / 2 - padY,
            formatted.Width + padX * 2,
            formatted.Height + padY * 2);
    }

    /// <summary>Next note on the same string later in the same measure
 /// AND the same voice (getNextNote takes the voice
    /// index and only looks in that voice), with its beat layout, for
    /// slide/hammer marks.</summary>
    private (Note Note, BeatLayout Layout)? NextNoteOnString(MeasureLayout measure, Beat beat,
        int stringNumber, int voiceIndex)
    {
        var found = false;
        foreach (var b in measure.Beats)
        {
            if (!found)
            {
                if (b.Beat == beat) found = true;
                continue;
            }
            foreach (var n in b.Beat.Voices[voiceIndex].Notes)
                if (n.String == stringNumber) return (n, b);
        }
        return null;
    }

    /// <summary>Strum/brush arrow and pick-stroke mark for one beat.
 /// The brush is a
    /// vertical line at beat centre + 12 spanning the staff — on the
 /// tab, inset by margin (min(2 string spacings, height - 2
    /// string spacings) / 2 from each end); in score-only view it spans
    /// the score staff's middle (one line spacing in from each edge of
    /// the 4-spacing staff height) — with a 4x5 arrowhead at the end
    /// the stroke moves toward: the bottom for an up stroke, the top
 /// for a down stroke (geometry, where the arrowhead sits at
    /// the line's far end in the stroke's named direction on the tab's
    /// string order). The pick stroke is a small mark in its own lane
    /// above the tab (or above the score in score-only view): an
    /// up stroke is a V (two lines meeting 8 below the lane top), a
    /// down stroke a squared U — two 6-tall sides joined by a 2px bar
    /// along the lane top.</summary>
    private void DrawBeatStrokes(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout, IBrush ink)
    {
        var beat = beatLayout.Beat;
        var cx = beatLayout.CenterX;
        var pen = new Pen(ink, 1);

        if (beat.Stroke.Direction != Stroke.None)
        {
            double x = cx + 12, y1, y2;
            if (_showTab)
            {
                var tabTop = TabTopFor(measure);
                var height = TabHeightFor(StringCount);
                var margin = Math.Min(TabStringSpacing * 2, height - TabStringSpacing * 2) / 2;
                y1 = tabTop + margin;
                y2 = tabTop + height - margin;
            }
            else
            {
                y1 = measure.Y + ScoreLineSpacing;
                y2 = measure.Y + 4 * ScoreLineSpacing - ScoreLineSpacing;
            }
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                if (beat.Stroke.Direction == Stroke.Up)
                {
                    ctx.BeginFigure(new Point(x, y1), false);
                    ctx.LineTo(new Point(x, y2));
                    ctx.LineTo(new Point(x - 2, y2 - 5));
                    ctx.BeginFigure(new Point(x, y2), false);
                    ctx.LineTo(new Point(x + 2, y2 - 5));
                    ctx.EndFigure(false);
                }
                else // Stroke.Down
                {
                    ctx.BeginFigure(new Point(x, y2), false);
                    ctx.LineTo(new Point(x, y1));
                    ctx.LineTo(new Point(x - 2, y1 + 5));
                    ctx.BeginFigure(new Point(x, y1), false);
                    ctx.LineTo(new Point(x + 2, y1 + 5));
                    ctx.EndFigure(false);
                }
            }
            context.DrawGeometry(null, pen, geometry);
        }

        if (beat.PickStroke.Direction != PickStroke.None
            && _effectLanes.TryGetValue(measure.Y, out var lanes) && lanes.HasPickStroke)
        {
            var x = cx;
            var y = lanes.PickStrokeTop;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                if (beat.PickStroke.Direction == PickStroke.Up)
                {
                    ctx.BeginFigure(new Point(x - 3, y), false);
                    ctx.LineTo(new Point(x, y + 8));
                    ctx.LineTo(new Point(x + 3, y));
                    ctx.EndFigure(false);
                }
                else // PickStroke.Down
                {
                    ctx.BeginFigure(new Point(x - 3, y + 6), false);
                    ctx.LineTo(new Point(x - 3, y));
                    ctx.BeginFigure(new Point(x + 3, y), false);
                    ctx.LineTo(new Point(x + 3, y + 6));
                    ctx.EndFigure(false);
                }
            }
            context.DrawGeometry(null, pen, geometry);
            if (beat.PickStroke.Direction == PickStroke.Down)
                context.DrawLine(new Pen(ink, 2), new Point(x - 3, y), new Point(x + 3, y));
        }
    }

 /// <summary>Tab effect marks for one note:
    /// grace fret, then bend, tremolo bar, or slide/hammer.</summary>
    private void DrawTabNoteEffects(DrawingContext context, MeasureLayout measure, BeatLayout beatLayout,
        Note note, double stringY, Rect fretBox, EffectLaneLayout? lanes, IBrush ink, Typeface typeface)
    {
        var effect = note.Effect;
        if (effect.IsGrace)
        {
            // Small grace fret to the left of the note.
            var grace = effect.Grace!;
            var graceText = new FormattedText(grace.Fret.ToString(CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 9, ink);
            context.DrawText(graceText,
                new Point(fretBox.Left - graceText.Width - 2, stringY - graceText.Height / 2));
        }
        if (effect.IsBend)
        {
            // The bend curve rises into the bend lane above the tab, so it
            // needs the lane layout (built whenever the tab is shown).
            if (lanes != null) DrawBend(context, beatLayout, note, fretBox, stringY, lanes, ink);
        }
        else if (effect.IsTremoloBar)
        {
            DrawTremoloBar(context, fretBox, stringY, new Pen(ink, 1));
        }
        else if (effect.Slide || effect.Hammer)
        {
            var next = NextNoteOnString(measure, beatLayout.Beat, note.String, note.Voice?.Index ?? 0);
            if (effect.Slide)
                DrawSlide(context, note, next, stringY, fretBox, typeface, new Pen(ink, 1), ink);
            else
                DrawHammer(context, next, stringY, fretBox, typeface, ink);
        }
    }

 /// <summary>Bend curve + amplitude label (the note painter paintBend, in
    /// its non-compact form). The curve rises from the tab note to the
    /// bend lane; the label is the quarter-tone amplitude ("1/2", "1", ...).</summary>
    private void DrawBend(DrawingContext context, BeatLayout beatLayout, Note note, Rect fretBox,
        double stringY, EffectLaneLayout lanes, IBrush ink)
    {
        var bend = note.Effect.Bend!;
        var movements = BendMovements(bend);
        var pen = new Pen(ink, 1);
        var yAmplitude = lanes.BendLaneTop;
        var yHigh = yAmplitude + 8;
        var yLow = stringY;
        var xRight = fretBox.Right + 1; // start of bend, right of the fret box
        if (movements.Count == 0)
        {
            // Hold: dashed line at the arrow height.
            var xLeft = beatLayout.CenterX - fretBox.Width / 2 - 4;
            var xMax = beatLayout.XEnd - 8;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                const double step = 2.5;
                var xHold = xLeft;
                while (xHold < xMax)
                {
                    ctx.BeginFigure(new Point(xHold, yHigh), false);
                    ctx.LineTo(new Point(xHold + step, yHigh));
                    ctx.EndFigure(false);
                    ctx.BeginFigure(new Point(xHold + 2 * step, yHigh), false);
                    ctx.LineTo(new Point(xHold + 3 * step, yHigh));
                    ctx.EndFigure(false);
                    xHold += 4 * step;
                }
            }
            context.DrawGeometry(null, pen, geometry);
            return;
        }
        var x0 = xRight;
        var isFirstMovement = true;
        foreach (var movement in movements)
        {
            double y0 = yLow, y1 = yHigh;
            var dir = 1.0;
            if (movement < 0)
            {
                // Release: the arrow runs from the high position back down.
                y0 = yHigh;
                y1 = yLow;
                dir = -1;
            }
            var x1 = x0 + BendArrowWidth;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                // Pre-bend arrow for a first-movement release.
                if (isFirstMovement && movement < 0)
                {
                    ctx.BeginFigure(new Point(x0, y0), false);
                    ctx.LineTo(new Point(x0, y1));
                    ctx.EndFigure(false);
                    ctx.BeginFigure(new Point(x0, y0), false);
                    ctx.LineTo(new Point(x0 - 2, y0 + 2));
                    ctx.EndFigure(false);
                    ctx.BeginFigure(new Point(x0, y0), false);
                    ctx.LineTo(new Point(x0 + 2, y0 + 2));
                    ctx.EndFigure(false);
                }
                // 1st part of the arrow, then the curve up (or down).
                ctx.BeginFigure(new Point(x0, y0), false);
                ctx.LineTo(new Point(x0 + 1, y0));
                ctx.CubicBezierTo(new Point(x0 + 1, y0), new Point(x1, y0), new Point(x1, y1));
                ctx.EndFigure(false);
                // Arrow head.
                ctx.BeginFigure(new Point(x1, y1), false);
                ctx.LineTo(new Point(x1 - 2, y1 + 2 * dir));
                ctx.EndFigure(false);
                ctx.BeginFigure(new Point(x1, y1), false);
                ctx.LineTo(new Point(x1 + 2, y1 + 2 * dir));
                ctx.EndFigure(false);
            }
            context.DrawGeometry(null, pen, geometry);
            // Amplitude label: the movement IS the quarter-tone value.
            if (!MultipleBendConflicts(beatLayout.Beat, note) && (movement > 0 || isFirstMovement))
            {
                var quarterTones = Math.Abs(movement);
                var amplitude = quarterTones < BendAmplitudes.Length ? BendAmplitudes[quarterTones] : "";
                if (amplitude.Length > 0)
                {
                    var xAmplitude = movement > 0 ? x1 : x0;
                    if (quarterTones % 4 != 0) xAmplitude -= 4;
                    var text = new FormattedText(amplitude, CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(StaffFontFamily, FontStyle.Normal, FontWeight.Normal),
                        EffectTextSize, ink);
                    context.DrawText(text, new Point(xAmplitude + 3, yAmplitude));
                }
            }
            isFirstMovement = false;
            x0 = x1;
        }
    }

 /// <summary>Two bent notes on one beat conflict (the note painter
    /// multipleBendConflicts): another bent note on a higher string, or
    /// with a different first movement, suppresses the amplitude label.</summary>
    private static bool MultipleBendConflicts(Beat beat, Note note)
    {
        var movements = BendMovements(note.Effect.Bend!);
        foreach (var other in AllNotes(beat))
        {
            if (other == note || !other.Effect.IsBend) continue;
            if (other.String < note.String) return true;
            var otherMovements = BendMovements(other.Effect.Bend!);
            if (movements.Count > 0 && otherMovements.Count > 0 && otherMovements[0] != movements[0])
                return true;
        }
        return false;
    }

    /// <summary>Tremolo-bar "V" hanging below the note, right of the fret
 /// box.</summary>
    private static void DrawTremoloBar(DrawingContext context, Rect fretBox, double stringY, Pen pen)
    {
        var x1 = fretBox.Right + 1;
        var x2 = x1 + 8;
        var y2 = stringY + 9;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x1, stringY), false);
            ctx.LineTo(new Point((x1 + x2) / 2, y2));
            ctx.LineTo(new Point(x2, stringY));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    /// <summary>Slide line from this note to the next note on the string,
 /// slanting up or down with the fret change;
    /// a short line above the string when there is no next note.</summary>
    private void DrawSlide(DrawingContext context, Note note, (Note Note, BeatLayout Layout)? next,
        double stringY, Rect fretBox, Typeface typeface, Pen pen, IBrush ink)
    {
        var yMove = 3 * (TabStringSpacing / 10.0);
        var x = fretBox.Right + 2;
        if (next == null)
        {
            context.DrawLine(pen,
                new Point(x, stringY - yMove), new Point(x + 13, stringY - yMove));
            return;
        }
        var (nextNote, nextLayout) = next.Value;
        var nextFormatted = new FormattedText(FretLabel(nextNote), CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, TabFontSize, ink);
        var nextRect = FretBoxRect(nextLayout, stringY, nextFormatted);
        double y1 = stringY, y2 = stringY;
        if (nextNote.Value < note.Value) { y1 -= yMove; y2 += yMove; }
        else if (nextNote.Value > note.Value) { y1 += yMove; y2 -= yMove; }
        else { y1 -= yMove; y2 -= yMove; }
        context.DrawLine(pen, new Point(x, y1), new Point(nextRect.Left - 2, y2));
    }

    /// <summary>Hammer-on / pull-off slur arc above the tab note, to the
 /// next note on the string; a short arc when
 /// there is no next note. the drawing draws no H/P letter — the slur is the mark.</summary>
    private void DrawHammer(DrawingContext context, (Note Note, BeatLayout Layout)? next,
        double stringY, Rect fretBox, Typeface typeface, IBrush ink)
    {
        var x0 = fretBox.Right + 2;
        double width;
        if (next != null)
        {
            var (nextNote, nextLayout) = next.Value;
            var nextFormatted = new FormattedText(FretLabel(nextNote), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, TabFontSize, ink);
            var nextRect = FretBoxRect(nextLayout, stringY, nextFormatted);
            width = nextRect.Left - 2 - x0;
        }
        else
        {
            width = 10;
        }
        if (width <= 0) return;
        var height1 = TabStringSpacing / 2;
        var height2 = height1 - 2;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x0, stringY), true);
            ctx.CubicBezierTo(new Point(x0, stringY - height1),
                new Point(x0 + width, stringY - height1), new Point(x0 + width, stringY));
            ctx.CubicBezierTo(new Point(x0 + width, stringY - height2),
                new Point(x0, stringY - height2), new Point(x0, stringY));
            ctx.EndFigure(true);
        }
        context.DrawGeometry(ink, null, geometry);
    }

    /// <summary>Fill one effect's run-segment map for one system: for
    /// each voice, every maximal run of effect beats contributes one
    /// entry per beat — Singleton for a lone beat, RunStart for a
    /// run's first beat, RunMember for the rest — all sharing the
    /// run's line end: just past the run's last beat, capped so the
    /// dashed line never reaches the first non-effect beat.</summary>
    private static void AddRunSegments(Dictionary<(Beat, int), RunSegment> segments,
        List<Beat> beats, List<BeatLayout> beatLayouts, Func<Beat, int, bool> hasEffect)
    {
        for (var voice = 0; voice < Beat.MaxVoices; voice++)
        {
            foreach (var run in LetRingRuns.Compute(beats, voice, hasEffect))
            {
                var last = beatLayouts[run.EndIndex];
                var lineEndX = Math.Min(last.XEnd - 2, last.CenterX + 14);
                for (var i = run.StartIndex; i <= run.EndIndex; i++)
                {
                    var kind = run.IsSingleton ? RunSegmentKind.Singleton
                        : i == run.StartIndex ? RunSegmentKind.RunStart
                        : RunSegmentKind.RunMember;
                    segments[(beats[i], voice)] = new RunSegment(kind, lineEndX);
                }
            }
        }
    }

 /// <summary>Offline effect marks in the score-to-tab gap (the note painter
 /// paintOfflineEffects): each mark in its the beat spacing lane — accent
    /// and heavy accent as ">" / "v", tapping/slapping/popping and the
    /// harmonic key as letters, palm mute and let ring as "P.M" / "L.R",
    /// vibrato and trill as a wavy line ("Tr" first for trill), fade-in
    /// as a wedge opening to the right.</summary>
    private void DrawOfflineEffects(DrawingContext context, BeatLayout beatLayout, Note note,
        EffectLaneLayout lanes, IBrush ink)
    {
        var effect = note.Effect;
        var cx = beatLayout.CenterX;
        var width = beatLayout.XEnd - beatLayout.XStart;
 // the painters paint offline effects with its plain default font
 // (the layout.setOfflineEffectStyle -> getDefaultFont, whose
        // desktop default is not bold) — normal weight, not SemiBold.
        var textTypeface = new Typeface(StaffFontFamily, FontStyle.Normal, FontWeight.Normal);
        foreach (var lane in OfflineLanesFor(effect, _showScore))
        {
            if (!lanes.LaneTop.TryGetValue(lane, out var top)) continue;
            switch (lane)
            {
                case EffectLane.Accent:
                    DrawAccentMark(context, cx, top, ink, heavy: false);
                    break;
                case EffectLane.HeavyAccent:
                    DrawAccentMark(context, cx, top, ink, heavy: true);
                    break;
                case EffectLane.HarmonicText:
                    DrawEffectText(context, effect.Harmonic!.Key, cx, top, textTypeface, ink);
                    break;
                case EffectLane.Tapping:
                    DrawEffectText(context, "T", cx, top, textTypeface, ink);
                    break;
                case EffectLane.Slapping:
                    DrawEffectText(context, "S", cx, top, textTypeface, ink);
                    break;
                case EffectLane.Popping:
                    DrawEffectText(context, "P", cx, top, textTypeface, ink);
                    break;
                case EffectLane.PalmMute:
                    DrawPalmMuteMark(context, beatLayout, note, cx, top, textTypeface, ink);
                    break;
                case EffectLane.LetRing:
                    DrawLetRingMark(context, beatLayout, note, cx, top, textTypeface, ink);
                    break;
                case EffectLane.Vibrato:
                {
                    var wave = BuildVibratoWave(cx, top + 2, width - 2);
                    if (wave != null) context.DrawGeometry(ink, null, wave);
                    break;
                }
                case EffectLane.Trill:
                {
                    // The trill painter draws the "Tr" text AND the wave
                    // only when at least one wave loop fits (loops > 0);
                    // a narrow beat gets neither, never a bare "Tr".
                    var trText = new FormattedText("Tr", CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight, textTypeface, EffectTextSize, ink);
                    var wave = BuildVibratoWave(cx + trText.Width + 1, top + 4, width - trText.Width - 3);
                    if (wave != null)
                    {
                        context.DrawText(trText, new Point(cx, top + 2));
                        context.DrawGeometry(ink, null, wave);
                    }
                    break;
                }
                case EffectLane.FadeIn:
                    DrawFadeIn(context, cx, top + 4, width - 2, ink);
                    break;
            }
        }
    }

    /// <summary>Let ring in its lane: the run mark with the "L.R"
    /// label (see DrawRunMark).</summary>
    private void DrawLetRingMark(DrawingContext context, BeatLayout beatLayout, Note note,
        double cx, double top, Typeface textTypeface, IBrush ink)
        => DrawRunMark(context, beatLayout, note, cx, top, textTypeface, ink,
            "L.R", _letRingSegments, static e => e.LetRing);

    /// <summary>Palm mute in its lane: the run mark with the "P.M"
    /// label, rendered exactly like let ring (see DrawRunMark).</summary>
    private void DrawPalmMuteMark(DrawingContext context, BeatLayout beatLayout, Note note,
        double cx, double top, Typeface textTypeface, IBrush ink)
        => DrawRunMark(context, beatLayout, note, cx, top, textTypeface, ink,
            "P.M", _palmMuteSegments, static e => e.PalmMute);

    /// <summary>A run-rendered lane effect (let ring, palm mute) in
    /// its lane. A lone effect beat keeps the plain label stamp; the
    /// first beat of a run of 2+ draws the stamp plus a dashed line
    /// along the text baseline, from just after the text to just past
    /// the run's last beat (the segment's LineEndX, computed in Render
    /// so it never reaches the first non-effect beat); the run's other
    /// beats draw nothing. Only the first effect note of a beat+voice
    /// draws — the mark belongs to the beat column, not to each note
    /// of a chord (the per-note stamps of the other lanes overdraw at
    /// the same spot, but a dashed line must be drawn once).</summary>
    private void DrawRunMark(DrawingContext context, BeatLayout beatLayout, Note note,
        double cx, double top, Typeface textTypeface, IBrush ink, string label,
        Dictionary<(Beat, int), RunSegment> segments, Func<NoteEffect, bool> hasEffect)
    {
        var voice = note.Voice;
        if (voice != null && voice.Notes.FirstOrDefault(n => hasEffect(n.Effect)) != note) return;
        var voiceIndex = voice?.Index ?? 0;
        if (segments.TryGetValue((beatLayout.Beat, voiceIndex), out var segment))
        {
            if (segment.Kind == RunSegmentKind.RunMember) return;
            DrawEffectText(context, label, cx, top, textTypeface, ink);
            if (segment.Kind == RunSegmentKind.RunStart)
            {
                var labelText = new FormattedText(label, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, textTypeface, EffectTextSize, ink);
                var lineStart = cx + labelText.Width + 3;
                if (segment.LineEndX > lineStart)
                {
                    var pen = new Pen(ink, 1) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
                    var lineY = top + labelText.Baseline;
                    context.DrawLine(pen, new Point(lineStart, lineY),
                        new Point(segment.LineEndX, lineY));
                }
            }
            return;
        }
        DrawEffectText(context, label, cx, top, textTypeface, ink);
    }

    private static void DrawEffectText(DrawingContext context, string text, double x, double y,
        Typeface typeface, IBrush ink)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, EffectTextSize, ink);
        context.DrawText(formatted, new Point(x, y));
    }

 /// <summary>Accent ">" / heavy accent "v" (the note painter
    /// paintAccentuated / paintHeavyAccentuated).</summary>
    private static void DrawAccentMark(DrawingContext context, double x, double y, IBrush ink, bool heavy)
    {
        var pen = new Pen(ink, 1);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            if (heavy)
            {
                ctx.BeginFigure(new Point(x, y + 5), false);
                ctx.LineTo(new Point(x + 3, y + 1));
                ctx.LineTo(new Point(x + 6, y + 5));
                ctx.EndFigure(false);
            }
            else
            {
                ctx.BeginFigure(new Point(x, y), false);
                ctx.LineTo(new Point(x + 6, y + 2.5));
                ctx.LineTo(new Point(x, y + 5));
                ctx.EndFigure(false);
            }
        }
        context.DrawGeometry(null, pen, geometry);
    }

 /// <summary>Fade-in wedge opening to the right.</summary>
    private static void DrawFadeIn(DrawingContext context, double x, double y, double width, IBrush ink)
    {
        var pen = new Pen(ink, 1);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x, y), false);
            ctx.CubicBezierTo(new Point(x, y), new Point(x + width, y), new Point(x + width, y - 4));
            ctx.EndFigure(false);
            ctx.BeginFigure(new Point(x, y), false);
            ctx.CubicBezierTo(new Point(x, y), new Point(x + width, y), new Point(x + width, y + 4));
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

 /// <summary>Vibrato / trill wavy ribbon (the note painter paintVibrato,
    /// shared by paintTrill): a filled ~5px-tall wave, one 6px loop per
    /// segment, spanning the beat width. Returns null when the beat is
    /// too narrow for even one loop.</summary>
    private static StreamGeometry? BuildVibratoWave(double x, double y, double width)
    {
        var loops = (int)Math.Round(width / 6.0);
        if (loops <= 0) return null;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x + 2, y + 1), true);
            double xi = x;
            for (var i = 0; i < loops; i++)
            {
                xi = x + 6 * i;
                ctx.LineTo(new Point(xi + 2, y + 1));
                ctx.CubicBezierTo(new Point(xi + 2, y + 1), new Point(xi + 3, y), new Point(xi + 4, y + 1));
                ctx.LineTo(new Point(xi + 6, y + 3));
            }
            ctx.LineTo(new Point(xi + 7, y + 2));
            ctx.CubicBezierTo(new Point(xi + 7, y + 2), new Point(xi + 8, y + 2), new Point(xi + 7, y + 3));
            for (var i = loops - 1; i >= 0; i--)
            {
                xi = x + 6 * i;
                ctx.LineTo(new Point(xi + 6, y + 4));
                ctx.CubicBezierTo(new Point(xi + 6, y + 4), new Point(xi + 5, y + 5), new Point(xi + 4, y + 4));
                ctx.LineTo(new Point(xi + 2, y + 2));
                ctx.LineTo(new Point(xi + 1, y + 3));
            }
            ctx.CubicBezierTo(new Point(xi + 1, y + 3), new Point(xi, y + 3), new Point(xi + 1, y + 2));
            ctx.LineTo(new Point(xi + 2, y + 1));
            ctx.EndFigure(true);
        }
        return geometry;
    }

    private void DrawPlaybackCursor(DrawingContext context)
    {
        if (_playbackPosition <= 0 || _layout.Count == 0) return;
        var cursorBrush = new SolidColorBrush(PlayCursor);
        foreach (var measure in _layout)
        {
            var start = measure.Measure.Start;
            var length = measure.Measure.GetLength();
            if (length <= 0) length = 3840;
            if (_playbackPosition < start + length || measure == _layout[^1])
            {
                var fraction = Math.Clamp((double)(_playbackPosition - start) / length, 0, 1);
                var x = measure.X + MeasurePadding + measure.HeaderWidth + fraction * (measure.Width - MeasurePadding * 2 - measure.HeaderWidth);
                var top = _showScore ? measure.Y - 6 : TabTopFor(measure) - 6;
                var bottom = _showTab ? TabBottomFor(measure) + 6 : measure.Y + ScoreStaffHeight + 6;
                context.DrawLine(new Pen(cursorBrush, 2), new Point(x, top), new Point(x, bottom));
                return;
            }
        }
    }

    private void DrawCenteredText(DrawingContext context, string text, IBrush brush, double size)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(StaffFontFamily), size, brush);
        context.DrawText(formatted,
            new Point((Bounds.Width - formatted.Width) / 2, (Bounds.Height - formatted.Height) / 2));
    }
}

/// <summary>
/// Pitch / key-signature helpers for the notation staff, following
/// the measure painter key-position tables and the music-key tables
/// spelling rules. A diatonic step counts staff positions: step 38 is the
/// top line (F5, treble clef), step 30 the bottom line (E4); each step is
/// half a score line spacing.
/// </summary>
public static class NotationPitch
{
 /// <summary>default score line spacing;
    /// the unit every score glyph is scaled by. Half of it is one staff
    /// step (a line-to-space distance).</summary>
    public const double LineSpacing = 8.0;

 // the measure painter.SCORE_KEY_SHARP_POSITIONS / SCORE_KEY_FLAT_POSITIONS,
    // rows = treble, bass, tenor, alto.
    public static readonly int[][] SharpPositions =
    {
        new[] { 1, 4, 0, 3, 6, 2, 5 },
        new[] { 3, 6, 2, 5, 8, 4, 7 },
        new[] { 7, 3, 6, 2, 5, 1, 4 },
        new[] { 2, 5, 1, 4, 7, 3, 6 },
    };

    public static readonly int[][] FlatPositions =
    {
        new[] { 5, 2, 6, 3, 7, 4, 8 },
        new[] { 7, 4, 8, 5, 9, 6, 10 },
        new[] { 4, 1, 5, 2, 6, 3, 7 },
        new[] { 6, 3, 7, 4, 8, 5, 9 },
    };

    private static readonly string[] SharpNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
    private static readonly string[] FlatNames = { "C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B" };
    // Diatonic letter index (C=0..B=6) for each pitch class, sharp / flat spelling.
    private static readonly int[] SharpLetters = { 0, 0, 1, 1, 2, 3, 3, 4, 4, 5, 5, 6 };
    private static readonly int[] FlatLetters = { 0, 1, 1, 2, 2, 3, 4, 4, 5, 5, 6, 6 };
    private static readonly int[] NaturalPc = { 0, 2, 4, 5, 7, 9, 11 }; // C D E F G A B

    private static readonly string[] SharpKeyNames = { "C major", "G major", "D major", "A major", "E major", "B major", "F# major", "C# major" };
    private static readonly string[] FlatKeyNames = { "C major", "F major", "Bb major", "Eb major", "Ab major", "Db major", "Gb major", "Cb major" };

    public static string KeySignatureName(int key)
        => key is >= 1 and <= 7 ? SharpKeyNames[key]
            : key is >= 8 and <= 14 ? FlatKeyNames[key - 7]
            : "C major";

    public static string PitchName(int midiPitch, int keySignature)
    {
        if (midiPitch < 0) return "—";
        var pc = ((midiPitch % 12) + 12) % 12;
        var name = keySignature >= 8 ? FlatNames[pc] : SharpNames[pc];
        return name + (midiPitch / 12 - 1);
    }

    /// <summary>Diatonic staff step of a MIDI pitch (38 = top line F5).</summary>
    public static int DiatonicStep(int midiPitch, int keySignature)
    {
        var pc = ((midiPitch % 12) + 12) % 12;
        var letter = keySignature >= 8 ? FlatLetters[pc] : SharpLetters[pc];
        var octave = midiPitch / 12 - 1;
        return octave * 7 + letter;
    }

    public static double StaffY(double scoreTop, int step) => scoreTop + (38 - step) * (LineSpacing / 2);

    public static int StepForY(double scoreTop, double y) => 38 - (int)Math.Round((y - scoreTop) / (LineSpacing / 2));

    /// <summary>Alteration the key signature applies to a diatonic letter: -1 flat, 0 natural, +1 sharp.</summary>
    public static int KeyAlteration(int letter, int keySignature)
    {
        if (keySignature is >= 1 and <= 7)
        {
            // Sharps in order F C G D A E B (letters 3,0,4,1,5,2,6).
            int[] order = { 3, 0, 4, 1, 5, 2, 6 };
            for (var i = 0; i < keySignature; i++)
                if (order[i] == letter) return 1;
        }
        else if (keySignature is >= 8 and <= 14)
        {
            // Flats in order B E A D G C F (letters 6,2,5,1,4,0,3).
            int[] order = { 6, 2, 5, 1, 4, 0, 3 };
            for (var i = 0; i < keySignature - 7; i++)
                if (order[i] == letter) return -1;
        }
        return 0;
    }

    /// <summary>
    /// Accidental a note needs in its measure: 1 sharp, -1 flat, 2 natural,
    /// 0 none. Updates <paramref name="measureState"/> (staff step -&gt;
    /// current alteration) the way per-measure accidental tracking does:
    /// an accidental carries only on its own staff position, so the same
    /// letter in another octave is tracked separately.
    /// </summary>
    public static int AccidentalFor(int midiPitch, int keySignature, Dictionary<int, int> measureState)
    {
        var pc = ((midiPitch % 12) + 12) % 12;
        var letter = keySignature >= 8 ? FlatLetters[pc] : SharpLetters[pc];
        var natural = NaturalPc[letter];
        var actual = (pc - natural + 12) % 12;
        if (actual > 6) actual -= 12; // -1 = flat, 0 = natural, +1 = sharp
        var keyAlt = KeyAlteration(letter, keySignature);
        var step = DiatonicStep(midiPitch, keySignature);
        var current = measureState.TryGetValue(step, out var s) ? s : keyAlt;
        if (actual == current) return 0;
        measureState[step] = actual;
        return actual == 0 ? 2 : actual;
    }
}
