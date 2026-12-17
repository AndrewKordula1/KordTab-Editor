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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KordTab.Editing;
using KordTab.FileFormats;
using KordTab.Midi;
using KordTab.Models;
using KordTab.Settings;
using KordTab.Views;

namespace KordTab;

public partial class MainWindow : Window
{
    private Song _song = TabStaffView.CreateDemoSong();
    private SongEditor _editor;
    private string? _currentFilePath;
    private bool _closingConfirmed;

    // The file named on the command line, if any (a double-clicked
    // tab, a terminal argument). It opens instead of the demo song or
    // the last file — but a pending autosave recovery is still offered
    // first, since loading any song clears the recovery copy and
    // unsaved work must never be lost to a double-click.
    private readonly CommandLine.FileRequest? _startupFile;

    // ---- Live playback (PlaybackService: play from caret, loop,
    //      metronome, tempo override) ----------------------------------------
    private PlaybackService? _playbackService;
    // The MIDI output, held open for the whole session (created by the
    // first run that needs it) instead of per run, so on Linux the ALSA
    // sequencer client stays present — and a synth can stay subscribed
    // to it — while the app is open. Retired only by DisposeMidiOut.
    private IMidiOut? _midiOut;

    // Last MIDI output used by playback, shown in the status bar ("MIDI 2.0
    // — <name>" / "MIDI 1.0 — <name>") and in Tools > MIDI Output…. Kept
    // after playback stops, so the user can still see which output was used.
    // Null label = playback has not run yet ("MIDI: —").
    private string? _lastMidiOutputLabel;
    private string? _lastMidiOutputName;
    // The user's MIDI output pick from Tools > MIDI Output… (null =
    // Automatic: best available). Persisted in the settings file (name
    // + protocol, re-resolved at startup) and applied whenever a
    // playback run is created.
    private MidiOutputFactory.AvailableMidiOutput? _preferredMidiOutput;
    // The preference _midiOut was created for (null = Automatic). The
    // held output is reused across runs only while the current pick
    // still equals this; a changed pick retires it (StartPlaybackAsync).
    private MidiOutputFactory.AvailableMidiOutput? _midiOutPreference;
    private bool _loopEnabled;
    private int? _loopStartMeasure; // 1-based start of a loop range (null = no range set)
    private int? _loopEndMeasure;   // 1-based end of a loop range, inclusive (null = no range set)
    private bool _metronomeEnabled;
    private double? _tempoOverride; // null = the song's tempo
    private readonly DispatcherTimer _playbackWatchTimer;

    // ---- Two-digit entry (frets and drum pitches) ---------------------------
    // First digit is applied immediately (so single-digit entry stays
    // instant) and remembered for PendingDigitWindow; a second digit
    // within that window replaces it with the combined value (e.g. 1
    // then 2 -> 12). The reference (DELAY = 1000; KordTab widens
    // the window to 2 s) combines only when the second digit
    // lands on the SAME beat and string; if the combined fret exceeds
    // the track's MaxFret, the second digit alone is the fret (2 then
    // 5 -> 5, not 24). Drum tracks share the machinery and the timer:
    // the first digit enters its mapped piece provisionally, and a
    // second digit replaces that note with the raw two-digit pitch —
    // mapped or not (an unmapped pitch displays as its number in the
    // tab, with no score notation and no sound).
    private const int PendingDigitWindowMs = 2000;
    private int? _pendingFretDigit;
    private Beat? _pendingFretBeat;
    private int _pendingFretString;
    private int? _pendingDrumDigit;
    private Beat? _pendingDrumBeat;
    private Note? _pendingDrumNote;
    private readonly DispatcherTimer _pendingFretTimer;

    // ---- Edit > Voice 1/2 ---------------------------------------------------
    // Which voice new notes go into (SongEditor.AddNoteToBeat's
    // voiceIndex). Clicking a note in the other voice switches it, so
    // the active voice always follows the selection.
    private int _activeVoice;

    // ---- View > Zoom --------------------------------------------------------
    // The default view is 125% (one zoom step up from 100%): at 100% the
    // staves open too small.
    private const double DefaultZoomFactor = 1.25;
    private double _zoomFactor = DefaultZoomFactor;
    private static readonly double[] ZoomLevels = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

    // ---- Settings + autosave --------------------------------------------
    // _settings is loaded once at startup (a missing/corrupt file gives
    // the defaults) and re-saved whenever a persisted value changes.
    // The autosave timer ticks every 2 s; _editVersion counts undo-stack
    // changes (edits, undo, redo) and _autosavedVersion remembers the
    // version the recovery copy on disk holds, so an unchanged song is
    // never rewritten.
    private readonly AppSettings _settings = AppSettings.Load(AppSettings.DefaultDirectory);
    private readonly AutosaveStore _autosave = new(AppSettings.DefaultDirectory);
    private readonly DispatcherTimer _autosaveTimer;
    private long _editVersion;
    private long _autosavedVersion = -1;

    // ---- Edit > Repeat ------------------------------------------------------
    // The last repeatable edit (duration / velocity / tie / triplet /
    // effect / fret) and its parameters, so Repeat can re-apply it to
    // the current selection. Recorded by the Set* methods below.
    private enum RepeatKind { None, Duration, Velocity, Tie, Triplet, Tuplet, Effect, Fret, Drum }
    private RepeatKind _repeatKind = RepeatKind.None;
    private int _repeatInt;
    private int _repeatTimes;
    private bool _repeatBool;
    private bool _repeatDoubleDotted;
    private string _repeatText = "";
    private string _repeatLabel = "";

    // ---- Tools > Scale ------------------------------------------------------
    // -1 = no scale selected.
    private int _activeKeyIndex;
    private int _activeScaleIndex = -1;
    // The Scale dialog's highlight checkbox (default off — no note
    // marking unless opted in). Session state like the selection
    // beside it: not persisted, no undo step, no dirty flag.
    private bool _scaleHighlightEnabled;

    // ---- File > Open URL ----------------------------------------------------
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    // The parameterless constructor is the XAML loader's and designer's;
    // the app itself passes the command line.
    public MainWindow() : this(null) { }

    public MainWindow(string[]? args)
    {
        _startupFile = CommandLine.Parse(args);
        InitializeComponent();
        // Persisted preferences (settings.json) are the starting state:
        // the Player toggles, the staff zoom (validated against the
        // ladder) and the MIDI output pick, re-resolved against the
        // outputs this machine actually has (gone = Automatic).
        _metronomeEnabled = _settings.MetronomeEnabled;
        _countDown = _settings.CountDownEnabled;
        if (Array.IndexOf(ZoomLevels, _settings.ZoomFactor) >= 0)
            _zoomFactor = _settings.ZoomFactor;
        if (_settings.MidiOutputName is string midiName)
            _preferredMidiOutput = MidiOutputFactory.ListAvailableOutputs()
                .FirstOrDefault(o => o.Name == midiName && o.Protocol == _settings.MidiOutputProtocol);
        if (!File.Exists(AppSettings.SettingsPath(AppSettings.DefaultDirectory)))
            SaveSettings(); // first run: materialize the defaults
        ApplyTheme(_settings.Theme);
        StaffZoom.LayoutTransform = new ScaleTransform(_zoomFactor, _zoomFactor);
        _editor = new SongEditor(_song);
        _editor.Undo.Changed += (_, _) => OnUndoStackChanged();

        _pendingFretTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PendingDigitWindowMs) };
        _pendingFretTimer.Tick += (_, _) => ExpirePendingDigits();
        _transientMessageTimer.Tick += (_, _) => ClearTransientMessage();

        _playbackWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _playbackWatchTimer.Tick += (_, _) => WatchPlayback();

        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _autosaveTimer.Tick += (_, _) => AutosaveTick();
        ApplyAutosaveTimerState();

        TabStaff.Song = _song;
        // The Song setter clears the selection; put the caret on the first
        // beat of the demo song so it opens ready to type into, like a
        // freshly loaded song does (LoadSong selects the first beat too).
        TabStaff.ReselectBeat(0, 0, 1);
        TabStaff.SelectionChanged += (_, _) =>
        {
            // The active voice follows the selected note: clicking a
            // voice-2 note switches editing to voice 2 (and back).
            var voiceIndex = TabStaff.SelectedNote?.Voice?.Index;
            if (voiceIndex is 0 or 1)
                _activeVoice = voiceIndex.Value;
            TabStaff.ActiveVoiceIndex = _activeVoice;
 // The caret adopts the beat's duration and dots (
            // Caret.updateDuration), so the Duration palette shows what
            // the caret is on.
            var caretDuration = TabStaff.SelectedDuration;
            if (caretDuration != null)
                Palettes.SetDotState(caretDuration.Dotted, caretDuration.DoubleDotted);
            UpdateStatus();
            Palettes.SyncFrom(TabStaff);
            TieMenuItem.IsChecked = NoteParticipatesInTie();
            TripletMenuItem.IsChecked = IsSelectedBeatTriplet();
            UpdateMenuState();
            TabStaff.ScrollToCaret();
        };
        TabStaff.ZoomStepRequested += (_, step) => ZoomStep(step);
        TabStaff.ScoreNoteEditRequested += OnScoreNoteEdit;
        Loaded += (_, _) =>
        {
            TabStaff.Focus();
            UpdateStatus();
            UpdateTrackSelector();
            UpdatePlaybackButtons();
            UpdateMenuState();
            Palettes.SyncFrom(TabStaff);
            if (AppSettings.LastLoadPreservedPath is string preservedSettings)
                StatusSelection.Text = "The settings file was corrupt, so defaults were restored. "
                    + "The old file was kept as " + Path.GetFileName(preservedSettings) + ".";
            // Offer any autosave recovery copy a previous session left
            // behind (crash / close without saving).
            _ = CheckRecoveryAsync();
        };

        // File menu.
        NewMenuItem.Click += (_, _) => NewSong();
        OpenMenuItem.Click += async (_, _) => await OpenAsync();
        OpenUrlMenuItem.Click += async (_, _) => await OpenUrlAsync();
        SaveMenuItem.Click += async (_, _) => await SaveAsync();
        SaveAsMenuItem.Click += async (_, _) => await SaveAsAsync();
        ImportMenuItem.Click += async (_, _) => await ImportAsync();
        ExportMidiMenuItem.Click += async (_, _) => await ExportMidiAsync();
        ExportPdfMenuItem.Click += async (_, _) => await ExportPdfAsync();
        ExitMenuItem.Click += (_, _) => Close();
        AboutMenuItem.Click += (_, _) => ShowAbout();

        NewToolbarButton.Click += (_, _) => NewSong();
        OpenToolbarButton.Click += async (_, _) => await OpenAsync();
        SaveToolbarButton.Click += async (_, _) => await SaveAsync();

        // Edit menu (undo/redo, cut/copy/paste, select all, repeat, voices).
        UndoMenuItem.Click += (_, _) => Undo();
        RedoMenuItem.Click += (_, _) => Redo();
        CutMenuItem.Click += (_, _) => CutBeat();
        CopyMenuItem.Click += (_, _) => CopyBeat();
        PasteMenuItem.Click += (_, _) => PasteBeat();
        RepeatLastMenuItem.Click += (_, _) => RepeatLast();
        SelectAllMenuItem.Click += (_, _) => SelectAllBeats();
        Voice1MenuItem.Click += (_, _) => SetActiveVoice(0);
        Voice2MenuItem.Click += (_, _) => SetActiveVoice(1);

        // View menu (zoom / layout; score/tab toggles are wired below).
        ZoomMenuItem.Click += async (_, _) => await SetZoomAsync();
        LayoutMenuItem.Click += async (_, _) => await ShowLayoutAsync();

        // Composition menu.
        TimeSigMenuItem.Click += async (_, _) => await ChangeTimeSignatureAsync();
        StatusTimeSig.Click += async (_, _) => await ChangeTimeSignatureAsync();
        TempoMenuItem.Click += async (_, _) => await ChangeTempoAsync();
        KeySigMenuItem.Click += async (_, _) => await ChangeKeySignatureAsync();
        TripletFeelMenuItem.Click += async (_, _) => await ChangeTripletFeelAsync();
        RepeatMenuItem.Click += async (_, _) => await ChangeRepeatAsync();
        MarkerMenuItem.Click += async (_, _) => await AddMarkerAsync();

        // Track menu.
        AddTrackMenuItem.Click += (_, _) => AddTrack();
        AddDrumTrackMenuItem.Click += (_, _) => AddDrumTrack();
        RemoveTrackMenuItem.Click += (_, _) => RemoveTrack();
        MoveTrackUpMenuItem.Click += (_, _) => MoveTrackUp();
        MoveTrackDownMenuItem.Click += (_, _) => MoveTrackDown();
        CloneTrackMenuItem.Click += (_, _) => CloneTrack();
        TrackPropertiesMenuItem.Click += async (_, _) => await TrackPropertiesAsync();
        TrackControlsMenuItem.Click += (_, _) => ShowTrackControls();

        // Measure menu.
        AddMeasureMenuItem.Click += (_, _) => AddMeasure();
        RemoveMeasureMenuItem.Click += (_, _) => RemoveMeasure();
        RemoveMeasuresMenuItem.Click += async (_, _) => await RemoveMeasuresAsync();
        CleanMeasuresMenuItem.Click += async (_, _) => await CleanMeasuresAsync();
        CopyMeasureMenuItem.Click += (_, _) => CopyMeasure();
        PasteMeasureMenuItem.Click += (_, _) => PasteMeasure();
        GoToMeasureMenuItem.Click += async (_, _) => await GoToMeasureAsync();

        // Beat menu (duration / dynamic submenus + tie / triplet / chord).
        DurWholeMenuItem.Click += (_, _) => SetDuration(Duration.Whole);
        DurHalfMenuItem.Click += (_, _) => SetDuration(Duration.Half);
        DurQuarterMenuItem.Click += (_, _) => SetDuration(Duration.Quarter);
        DurEighthMenuItem.Click += (_, _) => SetDuration(Duration.Eighth);
        DurSixteenthMenuItem.Click += (_, _) => SetDuration(Duration.Sixteenth);
        Dur32MenuItem.Click += (_, _) => SetDuration(Duration.ThirtySecond);
        Dur64MenuItem.Click += (_, _) => SetDuration(Duration.SixtyFourth);
        DurDottedMenuItem.Click += (_, _) => SetDotted(DurDottedMenuItem.IsChecked == true);
        DurDoubleDottedMenuItem.Click += (_, _) => SetDoubleDotted(DurDoubleDottedMenuItem.IsChecked == true);
        DivNormalMenuItem.Click += (_, _) => SetDivision(1, 1);
        DivTripletMenuItem.Click += (_, _) => SetDivision(3, 2);
        DivQuintupletMenuItem.Click += (_, _) => SetDivision(5, 4);
        DivSextupletMenuItem.Click += (_, _) => SetDivision(6, 4);
        DivSeptupletMenuItem.Click += (_, _) => SetDivision(7, 4);
        DivNonupletMenuItem.Click += (_, _) => SetDivision(9, 8);
        DivDecupletMenuItem.Click += (_, _) => SetDivision(10, 8);
        DivUndecupletMenuItem.Click += (_, _) => SetDivision(11, 8);
        DivDodecupletMenuItem.Click += (_, _) => SetDivision(12, 8);
        DivTridecupletMenuItem.Click += (_, _) => SetDivision(13, 8);
        DynPppMenuItem.Click += (_, _) => SetVelocity(Velocities.PianoPianissimo);
        DynPpMenuItem.Click += (_, _) => SetVelocity(Velocities.Pianissimo);
        DynPMenuItem.Click += (_, _) => SetVelocity(Velocities.Piano);
        DynMpMenuItem.Click += (_, _) => SetVelocity(Velocities.MezzoPiano);
        DynMfMenuItem.Click += (_, _) => SetVelocity(Velocities.MezzoForte);
        DynFMenuItem.Click += (_, _) => SetVelocity(Velocities.Forte);
        DynFfMenuItem.Click += (_, _) => SetVelocity(Velocities.Fortissimo);
        DynFffMenuItem.Click += (_, _) => SetVelocity(Velocities.ForteFortissimo);
        TieMenuItem.Click += (_, _) => SetTie(TieMenuItem.IsChecked == true);
        TripletMenuItem.Click += (_, _) => SetTriplet(TripletMenuItem.IsChecked == true);
        ChordMenuItem.Click += async (_, _) => await EditChordAsync();
        InsertBeatMenuItem.Click += (_, _) => InsertBeat();
        DeleteBeatMenuItem.Click += (_, _) => DeleteBeat();
        // Beat > Effects submenu — every item opens its effect's editor
        // dialog (Views/EffectDialogs.cs, plus the Tremolo Bar form).
        TremoloBarMenuItem.Click += async (_, _) => await TremoloBarDialogAsync();
        BendMenuItem.Click += async (_, _) => await BendDialogAsync();
        HarmonicMenuItem.Click += async (_, _) => await HarmonicDialogAsync();
        GraceMenuItem.Click += async (_, _) => await GraceDialogAsync();
        TrillMenuItem.Click += async (_, _) => await TrillDialogAsync();
        TremoloPickingMenuItem.Click += async (_, _) => await TremoloPickingDialogAsync();
        CleanBeatMenuItem.Click += (_, _) => CleanSelectedBeats();
        InsertRestMenuItem.Click += (_, _) => InsertRestAtCaret();
        DeleteNoteMenuItem.Click += (_, _) => DeleteSelected();
        VoiceAutoMenuItem.Click += (_, _) => SetVoiceAuto();
        VoiceUpMenuItem.Click += (_, _) => MoveNoteToVoice(0);
        VoiceDownMenuItem.Click += (_, _) => MoveNoteToVoice(1);
        StrokeUpMenuItem.Click += (_, _) => SetBeatStroke(1);
        StrokeDownMenuItem.Click += (_, _) => SetBeatStroke(-1);
        PickStrokeUpMenuItem.Click += (_, _) => SetBeatPickStroke(1);
        PickStrokeDownMenuItem.Click += (_, _) => SetBeatPickStroke(-1);
        EnharmonicMenuItem.Click += (_, _) => ToggleEnharmonic();
        SemitoneUpMenuItem.Click += (_, _) => TransposeSelectedNote(1);
        SemitoneDownMenuItem.Click += (_, _) => TransposeSelectedNote(-1);
        ShiftUpMenuItem.Click += (_, _) => ShiftSelectedNote(-1);
        ShiftDownMenuItem.Click += (_, _) => ShiftSelectedNote(1);
        MoveBeatsLeftMenuItem.Click += (_, _) => MoveSelectedBeats(-1);
        MoveBeatsRightMenuItem.Click += (_, _) => MoveSelectedBeats(1);
        InsertTextMenuItem.Click += async (_, _) => await InsertTextAsync();

 // Edit menu: Select None + Extend Selection (
 // / extend-selection* actions), and
        // Repeat (copies the selection and pastes it after itself) on
        // Ctrl+R. "Repeat Last Edit" is KordTab's own re-apply-last-edit.
        RepeatSelectionMenuItem.Click += (_, _) => RepeatSelection();
        SelectNoneMenuItem.Click += (_, _) => TabStaff.ClearMultiSelection();
        ExtendLeftMenuItem.Click += (_, _) => TabStaff.ExtendSelection(-1);
        ExtendRightMenuItem.Click += (_, _) => TabStaff.ExtendSelection(1);
        ExtendPreviousMenuItem.Click += (_, _) => TabStaff.ExtendSelectionToMeasureEdge(false);
        ExtendNextMenuItem.Click += (_, _) => TabStaff.ExtendSelectionToMeasureEdge(true);
        ExtendFirstMenuItem.Click += (_, _) => TabStaff.ExtendSelectionToEnd(false);
        ExtendLastMenuItem.Click += (_, _) => TabStaff.ExtendSelectionToEnd(true);

        // View menu: zoom steps (same levels as View > Zoom...).
        ZoomInMenuItem.Click += (_, _) => ZoomStep(1);
        ZoomOutMenuItem.Click += (_, _) => ZoomStep(-1);
        ZoomResetMenuItem.Click += (_, _) => ResetZoom();

        // Composition menu: clef + song properties.
        ClefMenuItem.Click += async (_, _) => await ChangeClefAsync();
        SongPropertiesMenuItem.Click += async (_, _) => await SongPropertiesAsync();

        // Track menu: navigation, solo/mute, lyrics.
        FirstTrackMenuItem.Click += (_, _) => GoToTrack(0);
        PreviousTrackMenuItem.Click += (_, _) => GoToTrack(TabStaff.SelectedTrackIndex - 1);
        NextTrackMenuItem.Click += (_, _) => GoToTrack(TabStaff.SelectedTrackIndex + 1);
        LastTrackMenuItem.Click += (_, _) => GoToTrack(_song.Tracks.Count - 1);
        TrackSoloMenuItem.Click += (_, _) => SetTrackSolo(TrackSoloMenuItem.IsChecked == true);
        TrackMuteMenuItem.Click += (_, _) => SetTrackMute(TrackMuteMenuItem.IsChecked == true);
        TrackLyricsMenuItem.Click += async (_, _) => await TrackLyricsAsync();

        // Measure menu: navigation, line break, clean, unused voice.
        FirstMeasureMenuItem.Click += (_, _) => GoToMeasure(0);
        PreviousMeasureMenuItem.Click += (_, _) => GoToMeasure(TabStaff.SelectedMeasureNumber - 2);
        NextMeasureMenuItem.Click += (_, _) => GoToMeasure(TabStaff.SelectedMeasureNumber);
        LastMeasureMenuItem.Click += (_, _) => GoToMeasure(_song.MeasureHeaders.Count - 1);
        LineBreakMenuItem.Click += (_, _) => SetLineBreak(LineBreakMenuItem.IsChecked == true);
        CleanMeasureMenuItem.Click += (_, _) => CleanSelectedMeasure();
        RemoveUnusedVoiceMenuItem.Click += (_, _) => RemoveUnusedVoice();

        // Marker menu: list + navigation.
        AddMarkerMenuItem.Click += async (_, _) => await AddMarkerAsync();
        MarkerListMenuItem.Click += async (_, _) => await MarkerListAsync();
        RemoveMarkerMenuItem.Click += (_, _) => RemoveMarker();
        GoToMarkerMenuItem.Click += async (_, _) => await GoToMarkerAsync();
        FirstMarkerMenuItem.Click += (_, _) => GoToMarker(0);
        PreviousMarkerMenuItem.Click += (_, _) => GoToMarker(-1);
        NextMarkerMenuItem.Click += (_, _) => GoToMarker(1);
        LastMarkerMenuItem.Click += (_, _) => GoToMarker(int.MaxValue);

        // Player menu + transport buttons.
        PlayButton.Click += (_, _) => PlayPlayback();
        StopButton.Click += (_, _) => StopPlayback(trackCaret: true);
        PlayMenuItem.Click += (_, _) => PlayPlayback();
        StopMenuItem.Click += (_, _) => StopPlayback(trackCaret: true);
        LoopMenuItem.Click += (_, _) => SetLoop(LoopMenuItem.IsChecked == true);
        LoopRangeMenuItem.Click += async (_, _) => await SetLoopRangeAsync();
        SetLoopStartMenuItem.Click += (_, _) => SetLoopStart();
        SetLoopEndMenuItem.Click += (_, _) => SetLoopEnd();
        MetronomeMenuItem.Click += (_, _) => SetMetronome(MetronomeMenuItem.IsChecked == true);
        CountDownMenuItem.Click += (_, _) => SetCountDown(CountDownMenuItem.IsChecked == true);
        HighlightPlayedBeatMenuItem.Click += (_, _) => SetHighlightPlayedBeat(HighlightPlayedBeatMenuItem.IsChecked == true);
        PlayerTempoMenuItem.Click += async (_, _) => await ChangePlaybackTempoAsync();

        // Tools menu.
        MixerMenuItem.Click += (_, _) => ShowMixer();
        ScaleMenuItem.Click += async (_, _) => await ShowScaleAsync();
        TransposeMenuItem.Click += async (_, _) => await TransposeAsync();
        CheckSongMenuItem.Click += async (_, _) => await ShowCheckSongAsync();
        MidiOutputMenuItem.Click += async (_, _) => await ShowMidiOutputAsync();
        SettingsMenuItem.Click += async (_, _) => await ShowSettingsAsync();
        RefreshRecentFilesMenu();

        // Help menu.
        DocumentationMenuItem.Click += async (_, _) => await ShowDocumentationAsync();

        TrackComboBox.SelectionChanged += (_, _) =>
        {
            if (TrackComboBox.SelectedIndex >= 0)
                TabStaff.SelectedTrackIndex = TrackComboBox.SelectedIndex;
            // The combo is width-capped, so a long track name is trimmed
            // in the box; the full name stays available as a tooltip.
            ToolTip.SetTip(TrackComboBox, TrackComboBox.SelectedItem as string);
        };

 // Right-click popup menu on the staff (
        // The popup menu, built from the Edit, Composition,
        // Track, Measure, Beat, Marker and Transport menus). Right-click
        // no longer selects a beat (TabStaffView ignores non-left clicks).
        TabStaff.ContextMenu = BuildStaffContextMenu();

        // View menu + toolbar toggles: show/hide the notation and tab staves.
        // Each handler applies its own control's state and mirrors it to
        // the other control, so menu and toolbar always agree.
        ShowScoreMenuItem.Click += (_, _) =>
        {
            TabStaff.ShowScore = ShowScoreMenuItem.IsChecked == true;
            ShowScoreToggle.IsChecked = ShowScoreMenuItem.IsChecked == true;
        };
        ShowTabMenuItem.Click += (_, _) =>
        {
            TabStaff.ShowTab = ShowTabMenuItem.IsChecked == true;
            ShowTabToggle.IsChecked = ShowTabMenuItem.IsChecked == true;
        };
        ShowScoreToggle.Click += (_, _) =>
        {
            TabStaff.ShowScore = ShowScoreToggle.IsChecked == true;
            ShowScoreMenuItem.IsChecked = ShowScoreToggle.IsChecked == true;
        };
        ShowTabToggle.Click += (_, _) =>
        {
            TabStaff.ShowTab = ShowTabToggle.IsChecked == true;
            ShowTabMenuItem.IsChecked = ShowTabToggle.IsChecked == true;
        };

        // Left palettes.
        Palettes.DurationSelected += (_, args) => SetDuration(args.Value, args.Dotted, args.DoubleDotted);
        Palettes.DynamicSelected += (_, velocity) => SetVelocity(velocity);
        Palettes.EffectToggled += (_, args) => ApplyEffectToSelectedNote(args.Name, args.On);
        Palettes.EffectDialogRequested += (_, name) => _ = OpenEffectDialogAsync(name);
        Palettes.TieToggled += (_, on) => SetTie(on);
        Palettes.InsertBeatRequested += (_, _) => InsertBeat();
        Palettes.CompositionRequested += (_, name) => _ = RunCompositionCommandAsync(name);
        Palettes.DivisionSelected += (_, args) =>
        {
            SetDivision(args.Enters, args.Times);
            // SetDivision's refusal path re-syncs only the menu; re-sync
            // the palettes too so a refused tuplet reverts the division
            // dropdown's face and flyout check. (The success path
            // already syncs via AfterEdit; this is idempotent there.)
            Palettes.SyncFrom(TabStaff);
        };
    }

    /// <summary>Runs a Composition palette command: exactly the handler
    /// the matching Composition menu item runs. The palette buttons are
    /// momentary shortcuts to those menu commands, nothing more.</summary>
    private async Task RunCompositionCommandAsync(string name)
    {
        switch (name)
        {
            case "TimeSignature": await ChangeTimeSignatureAsync(); break;
            case "Tempo": await ChangeTempoAsync(); break;
            case "KeySignature": await ChangeKeySignatureAsync(); break;
            case "Clef": await ChangeClefAsync(); break;
            case "TripletFeel": await ChangeTripletFeelAsync(); break;
            case "Repeat": await ChangeRepeatAsync(); break;
            case "Marker": await AddMarkerAsync(); break;
            case "SongProperties": await SongPropertiesAsync(); break;
        }
    }

    /// <summary>Applies an effect-flag toggle to the selected note, through
    /// the undo stack (the palette used to mutate the effect directly,
    /// which undo could not see). Also the Edit > Repeat source for it.</summary>
    private void ApplyEffectToSelectedNote(string name, bool on)
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        _editor.Undo.Do(_song, "Toggle effect", () =>
        {
            ToolPalettes.ApplyEffectFlag(note.Effect, name, on);
            return true;
        });
        RecordRepeat(RepeatKind.Effect, 0, on, name, "effect " + name);
        AfterEdit(sel);
    }

    private bool IsPlaying => _playbackService?.IsPlaying == true;

    // ---- Selection capture / restore ---------------------------------------
    // Undo/redo and structural edits replace the Beat/Note objects the view
    // was holding, so the selection is captured as (track, measure, beat,
    // string) indices before an edit and re-resolved after it.

    private (int Track, int Measure, int Beat, int String) CaptureSelection()
    {
        int measure = TabStaff.SelectedMeasureNumber; // 1-based, 0 = none
        int beat = TabStaff.SelectedBeatIndex; // 1-based, 0 = none
        return (TabStaff.SelectedTrackIndex,
            measure > 0 ? measure - 1 : -1,
            beat > 0 ? beat - 1 : -1,
            TabStaff.SelectedString);
    }

    private void RestoreSelection((int Track, int Measure, int Beat, int String) sel)
    {
        if (sel.Measure < 0 || sel.Beat < 0) return;
        if (sel.Track >= 0 && sel.Track < _song.Tracks.Count)
            TabStaff.SelectedTrackIndex = sel.Track;
        TabStaff.ReselectBeat(sel.Measure, sel.Beat, sel.String);
    }

    /// <summary>Re-resolve the selection, repaint, and refresh every
    /// dependent control after an edit. Pass a status message, if any.</summary>
    private void AfterEdit((int Track, int Measure, int Beat, int String) sel, string? message = null)
    {
        RestoreSelection(sel);
        TabStaff.RefreshView();
        UpdateStatus();
        UpdateTrackSelector();
        UpdateMenuState();
        Palettes.SyncFrom(TabStaff);
        if (message != null) ShowTransientMessage(message);
    }

    /// <summary>Rebind the staff after a structural change
    /// (add/remove/move track or measure), keeping the given track selected.</summary>
    private void RefreshAfterStructureChange(int trackIndexToKeep)
    {
        trackIndexToKeep = _song.Tracks.Count == 0 ? 0
            : Math.Clamp(trackIndexToKeep, 0, _song.Tracks.Count - 1);
        var sel = CaptureSelection();
        TabStaff.SelectedTrackIndex = trackIndexToKeep;
        TabStaff.RefreshView();
        // Re-resolve the selection on the (possibly new) track.
        if (sel.Measure >= 0 && sel.Beat >= 0)
            TabStaff.ReselectBeat(sel.Measure, sel.Beat, sel.String);
        UpdateStatus();
        UpdateTrackSelector();
        UpdateMenuState();
        Palettes.SyncFrom(TabStaff);
    }

    /// <summary>
 /// Builds the right-click popup menu for the staff (
    /// The popup menu: Edit, Composition, Track, Measure,
    /// Beat, Marker and Transport items). Each item calls the same handler
    /// as its menu-bar twin.
    /// </summary>
    private ContextMenu BuildStaffContextMenu()
    {
        MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }
        var menu = new ContextMenu();
        menu.Items.Add(Item("Cut", CutBeat));
        menu.Items.Add(Item("Copy", CopyBeat));
        menu.Items.Add(Item("Paste", PasteBeat));
        menu.Items.Add(Item("Repeat", RepeatSelection));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Select All", SelectAllBeats));
        menu.Items.Add(Item("Select None", () => TabStaff.ClearMultiSelection()));
        menu.Items.Add(new Separator());
        var duration = new MenuItem { Header = "Duration" };
        duration.Items.Add(Item("Whole", () => SetDuration(Duration.Whole)));
        duration.Items.Add(Item("Half", () => SetDuration(Duration.Half)));
        duration.Items.Add(Item("Quarter", () => SetDuration(Duration.Quarter)));
        duration.Items.Add(Item("8th", () => SetDuration(Duration.Eighth)));
        duration.Items.Add(Item("16th", () => SetDuration(Duration.Sixteenth)));
        duration.Items.Add(Item("32nd", () => SetDuration(Duration.ThirtySecond)));
        duration.Items.Add(Item("64th", () => SetDuration(Duration.SixtyFourth)));
        menu.Items.Add(duration);
        var dynamic = new MenuItem { Header = "Dynamic" };
        dynamic.Items.Add(Item("ppp", () => SetVelocity(Velocities.PianoPianissimo)));
        dynamic.Items.Add(Item("pp", () => SetVelocity(Velocities.Pianissimo)));
        dynamic.Items.Add(Item("p", () => SetVelocity(Velocities.Piano)));
        dynamic.Items.Add(Item("mp", () => SetVelocity(Velocities.MezzoPiano)));
        dynamic.Items.Add(Item("mf", () => SetVelocity(Velocities.MezzoForte)));
        dynamic.Items.Add(Item("f", () => SetVelocity(Velocities.Forte)));
        dynamic.Items.Add(Item("ff", () => SetVelocity(Velocities.Fortissimo)));
        dynamic.Items.Add(Item("fff", () => SetVelocity(Velocities.ForteFortissimo)));
        menu.Items.Add(dynamic);
        menu.Items.Add(Item("Tie", ToggleTie));
        menu.Items.Add(Item("Chord...", () => _ = EditChordAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Clean Beat", CleanSelectedBeats));
        menu.Items.Add(Item("Insert Rest", InsertRestAtCaret));
        menu.Items.Add(Item("Delete Note or Rest", DeleteSelected));
        menu.Items.Add(Item("Insert Beat", InsertBeat));
        menu.Items.Add(Item("Delete Beat", DeleteBeat));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Add Measure", AddMeasure));
        menu.Items.Add(Item("Add Marker...", () => _ = AddMarkerAsync()));
        menu.Items.Add(Item("Track Properties...", () => _ = TrackPropertiesAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Play", PlayPlayback));
        menu.Items.Add(Item("Stop", () => StopPlayback(trackCaret: true)));
        return menu;
    }

    private void UpdateMenuState()
    {
        UpdateTitle();
        Palettes.SetInsertBeatEnabled(!IsPlaying);
        UndoMenuItem.IsEnabled = _editor.CanUndo;
        UndoMenuItem.Header = "_Undo" + (_editor.Undo.UndoLabel != null ? " " + _editor.Undo.UndoLabel : "");
        RedoMenuItem.IsEnabled = _editor.CanRedo;
        RedoMenuItem.Header = "_Redo" + (_editor.Undo.RedoLabel != null ? " " + _editor.Undo.RedoLabel : "");

        var hasSelection = TabStaff.SelectedBeat != null;
        var hasNote = TabStaff.SelectedNote != null;
 // While the player runs, the reference disables most editing items.
        bool editing = !IsPlaying;
        CutMenuItem.IsEnabled = hasSelection && editing;
        CopyMenuItem.IsEnabled = hasSelection && editing;
        PasteMenuItem.IsEnabled = _editor.HasCopiedBeats && editing;
        DeleteBeatMenuItem.IsEnabled = hasSelection && editing;
        InsertBeatMenuItem.IsEnabled = editing;
        ChordMenuItem.IsEnabled = hasSelection && editing;
        TieMenuItem.IsEnabled = hasNote && editing;
        TripletMenuItem.IsEnabled = hasSelection && editing;

        // Beat > Duration value radio states come from the selected beat's
 // duration (DurationMenuItem.update does the same from
        // the caret's duration).
        var beatDuration = TabStaff.SelectedBeat?.Voices[0].Duration;
        int durationValue = beatDuration?.Value ?? 0;
        DurWholeMenuItem.IsChecked = durationValue == Duration.Whole;
        DurHalfMenuItem.IsChecked = durationValue == Duration.Half;
        DurQuarterMenuItem.IsChecked = durationValue == Duration.Quarter;
        DurEighthMenuItem.IsChecked = durationValue == Duration.Eighth;
        DurSixteenthMenuItem.IsChecked = durationValue == Duration.Sixteenth;
        Dur32MenuItem.IsChecked = durationValue == Duration.ThirtySecond;
        Dur64MenuItem.IsChecked = durationValue == Duration.SixtyFourth;
        DurWholeMenuItem.IsEnabled = hasSelection && editing;
        DurHalfMenuItem.IsEnabled = hasSelection && editing;
        DurQuarterMenuItem.IsEnabled = hasSelection && editing;
        DurEighthMenuItem.IsEnabled = hasSelection && editing;
        DurSixteenthMenuItem.IsEnabled = hasSelection && editing;
        Dur32MenuItem.IsEnabled = hasSelection && editing;
        Dur64MenuItem.IsEnabled = hasSelection && editing;

        // Beat > Dynamic radio states come from the selected note's
 // velocity, else the caret velocity (
        // DynamicMenuItem.update).
        int velocity = TabStaff.SelectedNote?.Velocity ?? TabStaff.SelectedVelocity;
        DynPppMenuItem.IsChecked = velocity == Velocities.PianoPianissimo;
        DynPpMenuItem.IsChecked = velocity == Velocities.Pianissimo;
        DynPMenuItem.IsChecked = velocity == Velocities.Piano;
        DynMpMenuItem.IsChecked = velocity == Velocities.MezzoPiano;
        DynMfMenuItem.IsChecked = velocity == Velocities.MezzoForte;
        DynFMenuItem.IsChecked = velocity == Velocities.Forte;
        DynFfMenuItem.IsChecked = velocity == Velocities.Fortissimo;
        DynFffMenuItem.IsChecked = velocity == Velocities.ForteFortissimo;
        DynPppMenuItem.IsEnabled = hasSelection && editing;
        DynPpMenuItem.IsEnabled = hasSelection && editing;
        DynPMenuItem.IsEnabled = hasSelection && editing;
        DynMpMenuItem.IsEnabled = hasSelection && editing;
        DynMfMenuItem.IsEnabled = hasSelection && editing;
        DynFMenuItem.IsEnabled = hasSelection && editing;
        DynFfMenuItem.IsEnabled = hasSelection && editing;
        DynFffMenuItem.IsEnabled = hasSelection && editing;
        DurDottedMenuItem.IsEnabled = hasSelection && editing;
        DurDoubleDottedMenuItem.IsEnabled = hasSelection && editing;
        DurDottedMenuItem.IsChecked = beatDuration?.Dotted == true;
        DurDoubleDottedMenuItem.IsChecked = beatDuration?.DoubleDotted == true;
        var div = beatDuration?.Division;
        DivNormalMenuItem.IsEnabled = hasSelection && editing;
        DivTripletMenuItem.IsEnabled = hasSelection && editing;
        DivQuintupletMenuItem.IsEnabled = hasSelection && editing;
        DivSextupletMenuItem.IsEnabled = hasSelection && editing;
        DivSeptupletMenuItem.IsEnabled = hasSelection && editing;
        DivNonupletMenuItem.IsEnabled = hasSelection && editing;
        DivDecupletMenuItem.IsEnabled = hasSelection && editing;
        DivUndecupletMenuItem.IsEnabled = hasSelection && editing;
        DivDodecupletMenuItem.IsEnabled = hasSelection && editing;
        DivTridecupletMenuItem.IsEnabled = hasSelection && editing;
        DivNormalMenuItem.IsChecked = div != null && div.Enters == 1 && div.Times == 1;
        DivTripletMenuItem.IsChecked = div != null && div.Enters == 3 && div.Times == 2;
        DivQuintupletMenuItem.IsChecked = div != null && div.Enters == 5 && div.Times == 4;
        DivSextupletMenuItem.IsChecked = div != null && div.Enters == 6 && div.Times == 4;
        DivSeptupletMenuItem.IsChecked = div != null && div.Enters == 7 && div.Times == 4;
        DivNonupletMenuItem.IsChecked = div != null && div.Enters == 9 && div.Times == 8;
        DivDecupletMenuItem.IsChecked = div != null && div.Enters == 10 && div.Times == 8;
        DivUndecupletMenuItem.IsChecked = div != null && div.Enters == 11 && div.Times == 8;
        DivDodecupletMenuItem.IsChecked = div != null && div.Enters == 12 && div.Times == 8;
        DivTridecupletMenuItem.IsChecked = div != null && div.Enters == 13 && div.Times == 8;

        RemoveTrackMenuItem.IsEnabled = _song.Tracks.Count > 1;
        var trackIndex = TabStaff.SelectedTrackIndex;
        MoveTrackUpMenuItem.IsEnabled = trackIndex > 0;
        MoveTrackDownMenuItem.IsEnabled = trackIndex >= 0 && trackIndex < _song.Tracks.Count - 1;

        RemoveMeasureMenuItem.IsEnabled = _song.MeasureHeaders.Count > 1;
        RemoveMeasuresMenuItem.IsEnabled = _song.MeasureHeaders.Count > 1;
        PasteMeasureMenuItem.IsEnabled = _editor.HasCopiedMeasure;

        var measureIndex = Math.Max(0, TabStaff.SelectedMeasureNumber - 1);
        RemoveMarkerMenuItem.IsEnabled = _editor.GetMarker(measureIndex) != null;
        GoToMarkerMenuItem.IsEnabled = _song.MeasureHeaders.Any(h => h.Marker != null);

        // Edit > Repeat: only when there is a repeatable last edit and a
        // beat to apply it to; the header names what it will repeat.
        RepeatLastMenuItem.IsEnabled = _repeatKind != RepeatKind.None && TabStaff.SelectedBeat != null;
        RepeatLastMenuItem.Header = _repeatKind == RepeatKind.None ? "Repeat" : "Repeat " + _repeatLabel;

        // Edit > Voice 1/2 checkmarks follow the active voice.
        Voice1MenuItem.IsChecked = _activeVoice == 0;
        Voice2MenuItem.IsChecked = _activeVoice == 1;

        LoopMenuItem.IsChecked = _loopEnabled;
        MetronomeMenuItem.IsChecked = _metronomeEnabled;
        CountDownMenuItem.IsChecked = _countDown;
    }

    private void UpdatePlaybackButtons()
    {
        var playing = IsPlaying;
        PlayButton.IsEnabled = !playing;
        PlayButton.Content = "▶ Play";
        StopButton.IsEnabled = playing;
        PlayMenuItem.IsEnabled = !playing;
        StopMenuItem.IsEnabled = playing;
    }

    // ---- Track selector (multi-track display) -------------------------------

    private void UpdateTrackSelector()
    {
        var count = _song.Tracks.Count;
        var show = count > 1;
        TrackLabel.IsVisible = show;
        TrackComboBox.IsVisible = show;
        if (!show) return;
        TrackComboBox.Items.Clear();
        for (var i = 0; i < count; i++)
            TrackComboBox.Items.Add($"{i + 1}: {_song.Tracks[i].Name}");
        TrackComboBox.SelectedIndex = TabStaff.SelectedTrackIndex;
    }

    // ---- Song management ----------------------------------------------------

    private void NewSong()
    {
        LoadSong(SongManager.NewSong(), null);
        StatusSelection.Text = "New song — 1 track, 4/4, 1 measure.";
    }

    /// <summary>Window title: app name, the song's file name (or
    /// "Untitled"), and the conventional unsaved-changes marker while
    /// the editor is dirty. Refreshed from UpdateMenuState, which the
    /// undo stack's Changed event already drives, plus on load/save.</summary>
    private void UpdateTitle()
    {
        var name = _currentFilePath == null ? "Untitled" : Path.GetFileName(_currentFilePath);
        Title = "KordTab Editor — " + name + (_editor.IsDirty ? " •" : "");
    }

    private void LoadSong(Song song, string? path)
    {
        StopPlayback();
        // An imported file can contain an empty measure (no beats at all),
        // which nothing can be clicked on or typed into. Fill those with
 // rests spanning the measure on load.
 // New songs are already
        // filled by SongManager.NewSong; this is a no-op for them.
        SongManager.AutoCompleteEmptyMeasures(song);
        _song = song;
        _editor = new SongEditor(song);
        _editor.Undo.Changed += (_, _) => OnUndoStackChanged();
        _currentFilePath = path;
        _tempoOverride = null;
        _loopEnabled = false;
        _loopStartMeasure = null;
        _loopEndMeasure = null;
        // Metronome / count-down are app preferences now (persisted),
        // not per-song state: loading a song no longer resets them.
        // The new song starts clean, so any recovery copy on disk
        // belongs to the song just replaced — drop it and restart the
        // autosave version counters with the new editor.
        _autosave.Clear();
        _editVersion = 0;
        _autosavedVersion = -1;
        TabStaff.Song = song;
        // Put the caret on the first beat of the first measure, so the user
        // can type a fret number straight away without clicking first.
        // (The Song setter above clears the selection.)
        TabStaff.ReselectBeat(0, 0, 1);
        TabStaff.PlaybackPosition = 0;
        UpdateTitle();
        UpdateStatus();
        UpdateTrackSelector();
        UpdateMenuState();
        Palettes.SyncFrom(TabStaff);
    }

    private string SuggestedSaveName()
    {
        var title = _song.Name;
        foreach (var c in Path.GetInvalidFileNameChars())
            title = title.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(title)) title = "Untitled";
        // Keep the current file's extension when it is a format we can
        // save (so re-saving a .gp5 suggests .gp5, not .tg).
        var ext = Path.GetExtension(_currentFilePath ?? "").ToLowerInvariant();
        if (ext is ".tg" or ".gp3" or ".gp4" or ".gp5")
            return title + ext;
        return title + ".tg";
    }

    // ---- Undo / redo / clipboard --------------------------------------------

    private void Undo()
    {
        var sel = CaptureSelection();
        if (!_editor.UndoLast()) return;
        AfterEdit(sel, "Undid " + (_editor.Undo.RedoLabel ?? "last change") + ".");
    }

    private void Redo()
    {
        var sel = CaptureSelection();
        if (!_editor.RedoLast()) return;
        AfterEdit(sel, "Redid " + (_editor.Undo.UndoLabel ?? "last change") + ".");
    }

    private void CopyBeat()
    {
        var sel = CaptureSelection();
        if (sel.Measure < 0 || sel.Beat < 0) return;
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count > 1)
        {
            if (_editor.CopyBeatsMulti(sel.Track, positions))
                StatusSelection.Text = $"Copied {positions.Count} beats.";
        }
        else if (_editor.CopyBeats(sel.Track, sel.Measure, new[] { sel.Beat }))
            StatusSelection.Text = $"Copied beat {sel.Beat + 1} of measure {sel.Measure + 1}.";
        UpdateMenuState();
    }

    private void CutBeat()
    {
        var sel = CaptureSelection();
        if (sel.Measure < 0 || sel.Beat < 0) return;
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count > 1)
        {
            int count = positions.Count;
            if (!_editor.CutBeatsMulti(sel.Track, positions)) return;
            AfterEdit(sel, $"Cut {count} beats.");
            return;
        }
        if (!_editor.CutBeats(sel.Track, sel.Measure, new[] { sel.Beat })) return;
        AfterEdit(sel, $"Cut beat {sel.Beat + 1} of measure {sel.Measure + 1}.");
    }

    private void PasteBeat()
    {
        var sel = CaptureSelection();
        if (sel.Measure < 0 || sel.Beat < 0) return;
        // The paste target is the selection: when a multi-beat range is
        // highlighted, the first highlighted beat, replacing the whole
        // range (PasteBeats counts the replaced beats along the
        // timeline from there, across measure boundaries); otherwise
        // the single caret beat, replacing the beats from the caret
        // onward that the clipboard covers. The paste never errors just
        // because the measure was already full — the replaced beats
        // free their time, and the clipboard flows into the measures
        // that follow when it does not fit in the target measure.
        var positions = TabStaff.SelectedBeatPositions;
        int measure = sel.Measure;
        int at = sel.Beat;
        int replaceCount = 0;
        if (positions.Count > 1)
        {
            measure = positions[0].Measure;
            at = positions[0].Beat;
            replaceCount = positions.Count;
        }
        var pasted = _editor.PasteBeats(sel.Track, measure, at, replaceCount);
        if (pasted == null || pasted.Count == 0)
        {
            StatusSelection.Text = "Nothing to paste, or the paste would overflow the measure.";
            return;
        }
        // Select the newly pasted beats. They are contiguous in track
        // order (flowing into the following measures, and into new
        // measures when the clipboard ran past the end), so a range
        // from first to last selects them.
        var track = _song.Tracks[sel.Track];
        var firstBeat = track.Measures[pasted[0].Measure].Beats[pasted[0].Beat];
        var lastBeat = track.Measures[pasted[^1].Measure].Beats[pasted[^1].Beat];
        TabStaff.SelectBeatRange(firstBeat, lastBeat);
        AfterEdit(CaptureSelection(),
            $"Pasted {pasted.Count} beat(s) into measure {measure + 1}.");
    }

    private void SelectAllBeats()
    {
 // selects every beat in the current
        // track, first beat of measure 1 to last beat of the last measure.
        // It never copies — Select All is a selection, not a copy.
        TabStaff.SelectAllBeatsInTrack();
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return;
        StatusSelection.Text = $"Selected all {positions.Count} beat(s) in the track.";
        UpdateMenuState();
    }

    // ---- Edit > Repeat / Voice 1/2 ------------------------------------------

    private void RecordRepeat(RepeatKind kind, int value, bool flag, string text, string label)
    {
        _repeatKind = kind;
        _repeatInt = value;
        _repeatBool = flag;
        _repeatText = text;
        _repeatLabel = label;
        UpdateMenuState();
    }

    /// <summary>Re-applies the last repeatable edit to the current
 /// selection (Edit > Repeat). Only duration,
    /// dynamic, tie, triplet, effect and fret edits are repeatable —
    /// structural edits (insert/delete/paste) are not, and are never
    /// recorded as the last action.</summary>
    private void RepeatLast()
    {
        if (_repeatKind == RepeatKind.None || TabStaff.SelectedBeat == null) return;
        switch (_repeatKind)
        {
            case RepeatKind.Duration:
                SetDuration(_repeatInt, _repeatBool, _repeatDoubleDotted);
                break;
            case RepeatKind.Velocity:
                SetVelocity(_repeatInt);
                break;
            case RepeatKind.Tie:
                SetTie(_repeatBool);
                break;
            case RepeatKind.Triplet:
                SetTriplet(_repeatBool);
                break;
            case RepeatKind.Tuplet:
                SetDivision(_repeatInt, _repeatTimes);
                break;
            case RepeatKind.Effect:
                ApplyEffectToSelectedNote(_repeatText, _repeatBool);
                break;
            case RepeatKind.Fret:
                ApplyFret(_repeatInt);
                break;
            case RepeatKind.Drum:
                ApplyDrum(_repeatInt);
                break;
        }
        StatusSelection.Text = "Repeated " + _repeatLabel + ".";
    }

    /// <summary>Switches the voice new notes go into (Edit > Voice 1/2).
    /// The checkmarks and status bar follow; the selection also drives
    /// this when a note in the other voice is clicked.</summary>
    private void SetActiveVoice(int voice)
    {
        _activeVoice = Math.Clamp(voice, 0, 1);
        TabStaff.ActiveVoiceIndex = _activeVoice;
        UpdateMenuState();
        UpdateStatus();
        StatusSelection.Text = "Editing voice " + (_activeVoice + 1)
            + " — new notes go into voice " + (_activeVoice + 1) + ".";
    }

    // ---- Track editing ------------------------------------------------------

    private void AddTrack()
    {
        int index = _editor.AddTrack("Track " + (_song.Tracks.Count + 1));
        if (index < 0) return;
        RefreshAfterStructureChange(index);
        StatusSelection.Text = $"Added track {_song.Tracks[index].Name}.";
    }

    /// <summary>Track > Add Drum Track: a new track whose channel is the
    /// percussion channel (bank 128), named "Drums". Its notes are GM drum
    /// pitches on MIDI channel 10; the mixer and track list show it as a
    /// drum kit.</summary>
    private void AddDrumTrack()
    {
        int index = _editor.AddTrack("Drums", percussion: true);
        if (index < 0) return;
        RefreshAfterStructureChange(index);
        StatusSelection.Text = $"Added drum track {_song.Tracks[index].Name}.";
    }

    private void RemoveTrack()
    {
        int index = TabStaff.SelectedTrackIndex;
        if (!_editor.RemoveTrack(index))
        {
            StatusSelection.Text = "Cannot remove the last track.";
            return;
        }
        RefreshAfterStructureChange(Math.Min(index, _song.Tracks.Count - 1));
        StatusSelection.Text = "Removed track.";
    }

    private void MoveTrackUp()
    {
        int index = TabStaff.SelectedTrackIndex;
        if (!_editor.MoveTrackUp(index)) return;
        RefreshAfterStructureChange(index - 1);
    }

    private void MoveTrackDown()
    {
        int index = TabStaff.SelectedTrackIndex;
        if (!_editor.MoveTrackDown(index)) return;
        RefreshAfterStructureChange(index + 1);
    }

    private void CloneTrack()
    {
        int index = TabStaff.SelectedTrackIndex;
        int added = _editor.CloneTrack(index);
        if (added < 0) return;
        RefreshAfterStructureChange(added);
        StatusSelection.Text = $"Cloned track as {_song.Tracks[added].Name}.";
    }

    private async Task TrackPropertiesAsync()
    {
        int index = TabStaff.SelectedTrackIndex;
        var track = _editor.TrackAt(index);
        if (track == null) return;
        var channel = _song.GetChannel(track.ChannelId);
        // The dedicated dialog carries instrument (GM program) and tuning
        // (preset + per-string pitches); the model already supports both
        // via SetTrackProperties, and the pitch follows the new string
        // value (fret unchanged) once the view refreshes.
        var result = await TrackPropertiesDialog.ShowAsync(this, track, channel);
        if (result == null) return;
        var sel = CaptureSelection();
        bool ok = _editor.SetTrackProperties(index,
            name: result.Name,
            program: result.Program,
            tuning: result.Tuning,
            offset: result.Offset,
            mute: result.Mute,
            solo: result.Solo,
            percussion: result.Percussion,
            clef: result.Clef);
        AfterEdit(sel, ok ? $"Updated track “{result.Name}”." : "Track properties could not be applied.");
    }

    // ---- Measure editing ----------------------------------------------------

    private void AddMeasure()
    {
        int trackIndex = TabStaff.SelectedTrackIndex;
        int selected = TabStaff.SelectedMeasureNumber; // 1-based, 0 = none
        int insertAfter = selected > 0 ? selected - 1 : _song.MeasureHeaders.Count - 1;
        int inserted = _editor.InsertMeasureAfter(insertAfter);
        if (inserted < 0) return;
        RefreshAfterStructureChange(trackIndex);
        TabStaff.ReselectBeat(inserted, 0, 1);
        StatusSelection.Text = $"Added measure {inserted + 1}.";
    }

    private void RemoveMeasure()
    {
        var sel = CaptureSelection();
        int measure = sel.Measure >= 0 ? sel.Measure : 0;
        if (!_editor.DeleteMeasure(measure))
        {
            StatusSelection.Text = "Cannot remove the last measure.";
            return;
        }
        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
        TabStaff.ReselectBeat(Math.Min(measure, _song.MeasureHeaders.Count - 1), 0, sel.String);
        StatusSelection.Text = $"Removed measure {measure + 1}.";
    }

    /// <summary>Measure > Remove Measures...: prompts for a measure
    /// range and deletes it from the whole song (measures are the
    /// song's shared timeline, so removal is always all-tracks) as one
    /// undo step. Removing every measure is refused.</summary>
    private async Task RemoveMeasuresAsync()
    {
        int count = _song.MeasureHeaders.Count;
        if (count <= 1)
        {
            StatusSelection.Text = "Cannot remove the last measure.";
            return;
        }
        int current = Math.Max(1, TabStaff.SelectedMeasureNumber);
        var result = await MeasureRangeDialog.ShowAsync(this, "Remove Measures",
            $"The song has {count} measures.", count, current, "Remove", showScope: false);
        if (result == null) return;
        int from = result.From - 1, to = result.To - 1;
        if (to - from + 1 >= count)
        {
            StatusSelection.Text = "Cannot remove every measure.";
            return;
        }
        if (!_editor.DeleteMeasureRange(from, to))
        {
            StatusSelection.Text = "Could not remove those measures.";
            return;
        }
        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
        TabStaff.ReselectBeat(Math.Min(from, _song.MeasureHeaders.Count - 1), 0, TabStaff.SelectedString);
        StatusSelection.Text = result.From == result.To
            ? $"Removed measure {result.From}."
            : $"Removed measures {result.From}–{result.To}.";
    }

    private void CopyMeasure()
    {
        int measure = Math.Max(0, TabStaff.SelectedMeasureNumber - 1);
        if (_editor.CopyMeasure(measure))
            StatusSelection.Text = $"Copied measure {measure + 1}.";
        UpdateMenuState();
    }

    private void PasteMeasure()
    {
        int measure = Math.Max(0, TabStaff.SelectedMeasureNumber - 1);
        int inserted = _editor.PasteMeasure(measure + 1); // paste after the current measure
        if (inserted < 0)
        {
            StatusSelection.Text = "Nothing to paste.";
            return;
        }
        var sel = CaptureSelection();
        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
        TabStaff.ReselectBeat(inserted, 0, sel.String);
        StatusSelection.Text = $"Pasted measure at {inserted + 1}.";
    }

    private async Task GoToMeasureAsync()
    {
        var result = await FormDialog.ShowAsync(this, "Go To Measure",
            new FormField { Key = "measure", Label = "Measure (1–" + _song.MeasureHeaders.Count + ")",
                Kind = FormFieldKind.Number, NumberValue = Math.Max(1, TabStaff.SelectedMeasureNumber),
                NumberMin = 1, NumberMax = Math.Max(1, _song.MeasureHeaders.Count) });
        if (result == null) return;
        int measure = (int)result["measure"] - 1;
        TabStaff.ReselectBeat(measure, 0, TabStaff.SelectedString);
        UpdateStatus();
    }

    // ---- Beat editing -------------------------------------------------------

    private void InsertBeat()
    {
        var sel = CaptureSelection();
        // A new beat inherits the selected beat's tuplet division (as in
 // the reference, where a new note takes the caret's duration, division
        // included); the value and dots come from the Duration palette.
        var div = TabStaff.SelectedBeat?.Voices[0].Duration.Division;
        var duration = new Duration
        {
            Value = TabStaff.SelectedDurationValue,
            Dotted = Palettes.Dotted,
            DoubleDotted = Palettes.DoubleDotted,
            Division = div == null ? new DivisionType(1, 1) : new DivisionType(div.Enters, div.Times),
        };
        int at = sel.Beat >= 0 ? sel.Beat : -1; // insert before the selected beat, else append
        int inserted = _editor.InsertBeat(sel.Track, Math.Max(0, sel.Measure), at, duration,
            velocity: TabStaff.SelectedVelocity);
        if (inserted < 0)
        {
            ShowTransientMessage("Cannot insert a beat here — the measure is full.");
            return;
        }
        AfterEdit((sel.Track, Math.Max(0, sel.Measure), inserted, sel.String),
            $"Inserted a {DurationName(duration)} beat.");
    }

    private void DeleteBeat()
    {
        var sel = CaptureSelection();
        if (sel.Measure < 0 || sel.Beat < 0) return;
        if (!_editor.DeleteBeat(sel.Track, sel.Measure, sel.Beat)) return;
        AfterEdit(sel, "Deleted beat.");
    }

    private static string DivisionName(int enters, int times)
        => Duration.DivisionDisplayName(enters, times);

    private static string DurationName(Duration duration) => duration.DisplayName();

    private void SetDuration(int value, bool? dotted = null, bool? doubleDotted = null)
    {
        var sel = CaptureSelection();
        TabStaff.SelectedDurationValue = value;
        var dot = dotted ?? Palettes.Dotted;
        var doubleDot = doubleDotted ?? Palettes.DoubleDotted;
 // Dotted and double-dotted are mutually exclusive (the reference:
 // clears double-dotted and vice versa).
        if (doubleDot) dot = false;
        Palettes.SetDotState(dot, doubleDot);
        if (TabStaff.SelectedBeat != null)
        {
 // Apply to the whole selected beat range (
 // runs over the selection), keeping each
            // beat's tuplet division; changing the value or the dots must
            // not silently clear it.
            bool ok = SetDurationsForSelection(beat =>
            {
                var div = beat.Voices[0].Duration.Division;
                return (value, dot, doubleDot, div.Enters, div.Times);
            });
            if (!ok)
            {
                ShowTransientMessage("Duration change would overflow the measure.");
                UpdateMenuState();
                return;
            }
        }
        _repeatDoubleDotted = doubleDot;
        RecordRepeat(RepeatKind.Duration, value, dot, "",
            "duration " + DurationName(new Duration { Value = value, Dotted = dot, DoubleDotted = doubleDot }));
        AfterEdit(sel);
    }

    /// <summary>
    /// Applies a duration change to every beat in the selection, last beat
    /// first so fill rests inserted after an earlier beat never shift the
    /// indices of beats still to be changed. The <paramref name="describe"/>
    /// function gives the new (value, dotted, double-dotted, division) for
    /// each beat from its own current duration. Returns false when any
    /// beat's change cannot fit (and stops at the first failure).
    /// </summary>
    private bool SetDurationsForSelection(Func<Beat, (int Value, bool Dotted, bool DoubleDotted, int Enters, int Times)> describe)
    {
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return true;
        int track = TabStaff.SelectedTrackIndex;
        var ordered = positions.OrderByDescending(p => p.Measure).ThenByDescending(p => p.Beat).ToList();
        // One undo step for the whole selection, and atomic: if any
        // beat's change can't fit, the compound rolls every earlier
        // beat back instead of leaving a half-applied selection
        // behind.
        return _editor.Undo.DoCompound(_song, "Change duration", () =>
        {
            foreach (var (measure, beat) in ordered)
            {
                var target = _song.Tracks[track].Measures[measure].Beats[beat];
                var (value, dotted, doubleDotted, enters, times) = describe(target);
                if (!_editor.SetBeatDuration(track, measure, beat, value, dotted, doubleDotted, enters, times))
                    return false;
            }
            return true;
        });
    }

    /// <summary>Toggles dotted on the selected beat(s) (Beat &gt; Duration &gt;
 /// Dotted, mirroring Duration menu). Clears double-dotted.
    /// Each beat keeps its own value and division.</summary>
    private void SetDotted(bool on)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        Palettes.SetDotState(on, false);
        bool ok = SetDurationsForSelection(beat =>
        {
            var d = beat.Voices[0].Duration;
            return (d.Value, on, false, d.Division.Enters, d.Division.Times);
        });
        if (!ok)
        {
            ShowTransientMessage("Duration change would overflow the measure.");
            UpdateMenuState();
            return;
        }
        AfterEdit(sel);
    }

    /// <summary>Toggles double-dotted on the selected beat(s) (Beat &gt;
    /// Duration &gt; Double-dotted). Clears dotted. Each beat keeps its own
    /// value and division.</summary>
    private void SetDoubleDotted(bool on)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        Palettes.SetDotState(false, on);
        bool ok = SetDurationsForSelection(beat =>
        {
            var d = beat.Voices[0].Duration;
            return (d.Value, false, on, d.Division.Enters, d.Division.Times);
        });
        if (!ok)
        {
            ShowTransientMessage("Duration change would overflow the measure.");
            UpdateMenuState();
            return;
        }
        AfterEdit(sel);
    }

    /// <summary>Sets the tuplet division of the selected beat(s) (Beat &gt;
 /// Duration &gt; Division Type (Tuplet), mirroring
    /// DivisionMenuItem, which lists one radio item per
 /// DivisionType.DIVISION_TYPES entry). Applies to the whole
    /// selection; each beat keeps its own value and dots. Refuses with a
    /// status message when the tuplet would overflow the measure.</summary>
    private void SetDivision(int enters, int times)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        bool ok = SetDurationsForSelection(beat =>
        {
            var d = beat.Voices[0].Duration;
            return (d.Value, d.Dotted, d.DoubleDotted, enters, times);
        });
        if (!ok)
        {
            ShowTransientMessage("Tuplet would overflow the measure.");
            UpdateMenuState();
            return;
        }
        _repeatTimes = times;
        RecordRepeat(RepeatKind.Tuplet, enters, false, "",
            enters == 1 ? "no division" : "tuplet " + DivisionName(enters, times));
        AfterEdit(sel);
    }

    private void SetVelocity(int velocity)
    {
        var sel = CaptureSelection();
        TabStaff.SelectedVelocity = velocity;
        if (TabStaff.SelectedBeat != null)
            _editor.SetBeatVelocity(sel.Track, sel.Measure, sel.Beat, velocity);
        RecordRepeat(RepeatKind.Velocity, velocity, false, "", "dynamic");
        AfterEdit(sel);
    }

    /// <summary>Toggles the tie on the selected note (the "l" shortcut).
 /// </summary>
    private void ToggleTie() => SetTie(!NoteParticipatesInTie());

    /// <summary>Toggles a boolean note effect on the selected note (the
    /// effect-letter shortcuts: x dead, f fade-in, o ghost, h hammer,
    /// p palm mute, s slide, v vibrato).</summary>
    private void ToggleNoteEffect(string name)
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        bool on = name switch
        {
            "Hammer" => !note.Effect.Hammer,
            "Slide" => !note.Effect.Slide,
            "PalmMute" => !note.Effect.PalmMute,
            "Vibrato" => !note.Effect.Vibrato,
            "DeadNote" => !note.Effect.DeadNote,
            "GhostNote" => !note.Effect.GhostNote,
            "FadeIn" => !note.Effect.FadeIn,
            _ => false,
        };
        ApplyEffectToSelectedNote(name, on);
    }

    /// <summary>Toggles the alternative enharmonic spelling of the
    /// selected note (the "e" shortcut).</summary>
    private void ToggleEnharmonic()
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        _editor.Undo.Do(_song, "Toggle enharmonic", () =>
        {
            note.AltEnharmonic = !note.AltEnharmonic;
            return true;
        });
        AfterEdit(sel);
    }

 /// <summary>Cleans the selected beat(s) (Ctrl+Del):
 /// removes every note, the beat itself stays.</summary>
    private void CleanSelectedBeats()
    {
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return;
        var sel = CaptureSelection();
        foreach (var (measure, beat) in positions)
            _editor.CleanBeat(TabStaff.SelectedTrackIndex, measure, beat);
        AfterEdit(sel);
    }

    /// <summary>
 /// Repeats the selection (Ctrl+R): copies
    /// the selected beats, moves past them and pastes the copy. Works on a
    /// selection within one measure; a multi-measure selection is refused
    /// with a status message.
    /// </summary>
    private void RepeatSelection()
    {
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return;
        int measure = positions[0].Measure;
        if (positions.Any(p => p.Measure != measure))
        {
            StatusSelection.Text = "Repeat works on a selection within one measure.";
            return;
        }
        if (!_editor.CopyBeatsMulti(TabStaff.SelectedTrackIndex, positions)) return;
        int afterBeat = positions[^1].Beat + 1;
        var track = _song.Tracks[TabStaff.SelectedTrackIndex];
        // Paste right after the selection in the same measure, replacing
        // the beats there (the clipboard flows into the following
        // measures when it does not fit here, appending a new measure
        // only past the end of the song); if it cannot be placed at all,
        // paste at the start of the next measure (creating one when the
        // selection is at the end of the song).
        var pasted = _editor.PasteBeats(TabStaff.SelectedTrackIndex, measure, afterBeat);
        int pasteMeasure = measure;
        int pasteBeat = afterBeat;
        if (pasted == null || pasted.Count == 0)
        {
            // Fallback: insert a measure (when at the end) and paste
            // into it — as ONE undo step, atomically (this used to be
            // two steps, insert + paste).
            int nextMeasure = measure + 1;
            List<(int Measure, int Beat)>? fallbackPasted = null;
            int fallbackMeasure = nextMeasure;
            bool fallbackOk = _editor.Undo.DoCompound(_song, "Repeat beats", () =>
            {
                int nm = nextMeasure;
                if (nm >= track.Measures.Count)
                {
                    int inserted = _editor.InsertMeasureAfter(measure);
                    if (inserted < 0) return false;
                    nm = inserted;
                }
                fallbackPasted = _editor.PasteBeats(TabStaff.SelectedTrackIndex, nm, 0);
                if (fallbackPasted == null || fallbackPasted.Count == 0) return false;
                fallbackMeasure = nm;
                return true;
            });
            if (!fallbackOk)
            {
                StatusSelection.Text = "Repeat would overflow the measure.";
                return;
            }
            pasted = fallbackPasted;
            pasteMeasure = fallbackMeasure;
            pasteBeat = 0;
        }
        else
        {
            // The paste replaced beats at/after afterBeat (or flowed
            // into the following measures);
            // land the caret on the first pasted beat.
            pasteMeasure = pasted[0].Measure;
            pasteBeat = pasted[0].Beat;
        }
        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
        TabStaff.ReselectBeat(pasteMeasure, pasteBeat, TabStaff.SelectedString);
        StatusSelection.Text = $"Repeated {positions.Count} beat(s).";
    }

    /// <summary>Inserts a rest beat of the caret duration at the caret
 /// (the Ins key). The following
    /// beats shift right; refused when it would overflow the measure.</summary>
    private void InsertRestAtCaret()
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        var beatDuration = TabStaff.SelectedBeat.Voices[0].Duration;
        var duration = new Duration
        {
            Value = TabStaff.SelectedDurationValue,
            Dotted = Palettes.Dotted,
            DoubleDotted = Palettes.DoubleDotted,
            Division = beatDuration.Division,
        };
        int inserted = _editor.InsertBeat(sel.Track, sel.Measure, sel.Beat, duration);
        if (inserted < 0)
        {
            StatusSelection.Text = "Insert rest would overflow the measure.";
            return;
        }
        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
        TabStaff.ReselectBeat(sel.Measure, inserted, TabStaff.SelectedString);
    }

 /// <summary>Halves the selected beat's duration (+ key).
 /// Clears the dots.</summary>
    private void IncrementDuration()
    {
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        int value = beat.Voices[0].Duration.Value;
        if (value >= Duration.SixtyFourth) return;
        SetDuration(value * 2, false, false);
    }

 /// <summary>Doubles the selected beat's duration (- key).
 /// Clears the dots.</summary>
    private void DecrementDuration()
    {
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        int value = beat.Voices[0].Duration.Value;
        if (value <= Duration.Whole) return;
        SetDuration(value / 2, false, false);
    }

    /// <summary>Toggles the dotted flag on the selected beat (* key).
 /// Clears double-dotted.</summary>
    private void ToggleDotted()
    {
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        SetDotted(!beat.Voices[0].Duration.Dotted);
    }

    /// <summary>Cycles the selected beat's division type through all ten
 /// of DivisionType.DIVISION_TYPES (/ key).</summary>
    private void CycleDivision()
    {
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        var types = DivisionType.DivisionTypes;
        var current = beat.Voices[0].Duration.Division;
        int index = -1;
        for (int i = 0; i < types.Length; i++)
        {
            if (types[i].Enters == current.Enters && types[i].Times == current.Times)
            {
                index = i;
                break;
            }
        }
        var next = types[(index + 1) % types.Length];
        SetDivision(next.Enters, next.Times);
    }

    /// <summary>Inserts text on the selected beat (the "t" shortcut).
 /// An empty text removes it.</summary>
    private async Task InsertTextAsync()
    {
        var sel = CaptureSelection();
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        var result = await FormDialog.ShowAsync(this, "Insert Text",
            new FormField
            {
                Key = "Text",
                Label = "Text",
                Kind = FormFieldKind.Text,
                TextValue = beat.Text?.Value ?? "",
            });
        if (result == null) return;
        string text = result.TryGetValue("Text", out var value) ? value?.ToString() ?? "" : "";
        _editor.Undo.Do(_song, "Insert text", () =>
        {
            beat.Text = string.IsNullOrWhiteSpace(text) ? null : new BeatText { Value = text };
            return true;
        });
        AfterEdit(sel);
    }

    private void SetTie(bool on)
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        var beat = TabStaff.SelectedBeat;
        if (note == null || beat == null) return;
        if (on)
        {
            if (!IsNoteTiedForward())
            {
                bool ok = _editor.TieNoteToNext(sel.Track, sel.Measure, sel.Beat, note.String);
                if (!ok)
                {
                    StatusSelection.Text = "No matching note to tie to.";
                    TieMenuItem.IsChecked = NoteParticipatesInTie();
                    return;
                }
            }
        }
        else
        {
            // Untie both directions: this note (tied from the previous one)
            // and the next note on the same string (tied from this one).
            // One user action = one undo step.
            var next = FindNextNoteOnString(note.String, beat);
            _editor.Undo.DoCompound(_song, "Untie note", () =>
            {
                _editor.UntieNote(sel.Track, sel.Measure, sel.Beat, note.String);
                if (next.Note != null && next.Note.TiedNote)
                    _editor.UntieNote(sel.Track, next.Measure, next.BeatIndex, note.String);
                return true;
            });
        }
        RecordRepeat(RepeatKind.Tie, 0, on, "", on ? "tie" : "untie");
        AfterEdit(sel);
        TieMenuItem.IsChecked = NoteParticipatesInTie();
    }

    private void SetTriplet(bool on)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        bool ok = SetDurationsForSelection(beat =>
        {
            var d = beat.Voices[0].Duration;
            return on
                ? (d.Value, d.Dotted, d.DoubleDotted, 3, 2)
                : (d.Value, d.Dotted, d.DoubleDotted, 1, 1);
        });
        if (!ok)
        {
            ShowTransientMessage("Triplet would overflow the measure.");
            TripletMenuItem.IsChecked = IsSelectedBeatTriplet();
            return;
        }
        RecordRepeat(RepeatKind.Triplet, 0, on, "", on ? "triplet" : "untriplet");
        AfterEdit(sel);
        TripletMenuItem.IsChecked = IsSelectedBeatTriplet();
    }

    private async Task EditChordAsync()
    {
        var sel = CaptureSelection();
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return;
        var track = TabStaff.CurrentTrack;
        int strings = track?.StringCount ?? 6;
        var chord = await ChordEditorDialog.EditAsync(this, beat.Chord, strings);
        if (chord == null) return; // cancelled
        _editor.Undo.Do(_song, "Edit chord", () =>
        {
            if (string.IsNullOrWhiteSpace(chord.Name))
                ChordDiagram.RemoveFromBeat(beat);
            else
                ChordDiagram.ApplyToBeat(beat, chord);
            return true;
        });
        AfterEdit(sel, string.IsNullOrWhiteSpace(chord.Name)
            ? "Removed the chord."
            : $"Chord “{chord.Name}” set (empty name removes it).");
    }

    /// <summary>Whether the selected note is tied from the previous note or
    /// tied forward to the next note on the same string.</summary>
    private bool NoteParticipatesInTie()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return false;
        return note.TiedNote || IsNoteTiedForward();
    }

    private bool IsNoteTiedForward()
    {
        var note = TabStaff.SelectedNote;
        var beat = TabStaff.SelectedBeat;
        if (note == null || beat == null) return false;
        var next = FindNextNoteOnString(note.String, beat);
        return next.Note?.TiedNote == true;
    }

    private bool IsSelectedBeatTriplet()
    {
        var beat = TabStaff.SelectedBeat;
        if (beat == null) return false;
        var division = beat.Voices[0].Duration.Division;
        return division != null && division.Enters == 3 && division.Times == 2;
    }

    private (Beat? Beat, Note? Note, int Measure, int BeatIndex) FindNextNoteOnString(int stringNumber, Beat fromBeat)
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return (null, null, -1, -1);
        bool past = false;
        for (int m = 0; m < track.Measures.Count; m++)
        {
            for (int b = 0; b < track.Measures[m].Beats.Count; b++)
            {
                var beat = track.Measures[m].Beats[b];
                if (!past)
                {
                    if (ReferenceEquals(beat, fromBeat)) past = true;
                    continue;
                }
                foreach (var voice in beat.Voices)
                    foreach (var n in voice.Notes)
                        if (n.String == stringNumber)
                            return (beat, n, m, b);
            }
        }
        return (null, null, -1, -1);
    }

    // ---- Composition (measure header properties) -----------------------------

    private int SelectedMeasureIndex => Math.Max(0, TabStaff.SelectedMeasureNumber - 1);

    private async Task ChangeTempoAsync()
    {
        int measure = SelectedMeasureIndex;
        var header = _editor.HeaderAt(measure);
        if (header == null) return;
        var result = await FormDialog.ShowAsync(this, "Tempo",
            new FormField { Key = "bpm", Label = "Tempo (quarter-note BPM)",
                Kind = FormFieldKind.Number, NumberValue = header.Tempo.QuarterValue,
                NumberMin = 20, NumberMax = 1000 },
            new FormField { Key = "scope", Label = "Apply to", Kind = FormFieldKind.Choice,
                Options = new[] { "This measure only", "From this measure onward", "All measures" },
                ChoiceIndex = 0 });
        if (result == null) return;
        int bpm = (int)result["bpm"];
        var scope = (int)result["scope"] switch
        {
            1 => SongEditor.TempoScope.FromThisMeasureOnward,
            2 => SongEditor.TempoScope.AllMeasures,
            _ => SongEditor.TempoScope.ThisMeasureOnly,
        };
        var sel = CaptureSelection();
        bool ok = _editor.SetMeasureTempo(measure, bpm, scope);
        AfterEdit(sel, !ok ? "Tempo could not be applied." : scope switch
        {
            SongEditor.TempoScope.FromThisMeasureOnward => $"Tempo set to {bpm} BPM (from measure {measure + 1} onward).",
            SongEditor.TempoScope.AllMeasures => $"Tempo set to {bpm} BPM (all measures).",
            _ => $"Tempo set to {bpm} BPM (measure {measure + 1} only).",
        });
    }

    private async Task ChangeTimeSignatureAsync()
    {
        int measure = SelectedMeasureIndex;
        var header = _editor.HeaderAt(measure);
        if (header == null) return;
        int[] denominators = { 1, 2, 4, 8, 16, 32, 64 };
        int denIndex = Array.IndexOf(denominators, header.TimeSignature.Denominator.Value);
        var result = await FormDialog.ShowAsync(this, "Time Signature",
            new FormField { Key = "num", Label = "Beats per measure",
                Kind = FormFieldKind.Number, NumberValue = header.TimeSignature.Numerator,
                NumberMin = 1, NumberMax = 32 },
            new FormField { Key = "den", Label = "Beat value", Kind = FormFieldKind.Choice,
                Options = new[] { "1", "2", "4", "8", "16", "32", "64" },
                ChoiceIndex = Math.Max(0, denIndex) });
        if (result == null) return;
        var sel = CaptureSelection();
        bool ok = _editor.SetMeasureTimeSignature(measure,
            (int)result["num"], denominators[(int)result["den"]]);
        if (!ok)
        {
            StatusSelection.Text = "That time signature would leave the measure overfull.";
            return;
        }
        AfterEdit(sel, $"Time signature set to {(int)result["num"]}/{denominators[(int)result["den"]]} from measure {measure + 1}.");
    }

    private async Task ChangeKeySignatureAsync()
    {
        int measure = SelectedMeasureIndex;
        var trackIndex = TabStaff.SelectedTrackIndex;
        var measureObj = _editor.MeasureAt(trackIndex, measure);
        if (measureObj == null) return;
        var options = new string[15];
        for (int k = 0; k < 15; k++) options[k] = NotationPitch.KeySignatureName(k);
        var result = await FormDialog.ShowAsync(this, "Key Signature",
            new FormField { Key = "key", Label = "Key signature", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = Math.Clamp(measureObj.KeySignature, 0, 14) });
        if (result == null) return;
        var sel = CaptureSelection();
        bool ok = _editor.SetMeasureKeySignature(trackIndex, measure, (int)result["key"]);
        AfterEdit(sel, ok ? $"Key signature set to {options[(int)result["key"]]}." : "Key signature could not be applied.");
    }

    private async Task ChangeTripletFeelAsync()
    {
        int measure = SelectedMeasureIndex;
        var header = _editor.HeaderAt(measure);
        if (header == null) return;
        var result = await FormDialog.ShowAsync(this, "Triplet Feel",
            new FormField { Key = "feel", Label = "Triplet feel", Kind = FormFieldKind.Choice,
                Options = new[] { "None", "8th notes", "16th notes" },
                ChoiceIndex = Math.Clamp(header.TripletFeel - 1, 0, 2) });
        if (result == null) return;
        var sel = CaptureSelection();
        bool ok = _editor.SetMeasureTripletFeel(measure, (int)result["feel"] + 1);
        AfterEdit(sel, ok ? "Triplet feel set." : "Triplet feel could not be applied.");
    }

    private async Task ChangeRepeatAsync()
    {
        int measure = SelectedMeasureIndex;
        var header = _editor.HeaderAt(measure);
        if (header == null) return;
        string endings = "";
        for (int i = 0; i < 8; i++)
            if ((header.RepeatAlternative & (1 << i)) != 0)
                endings += (endings.Length > 0 ? "," : "") + (i + 1);
        var result = await FormDialog.ShowAsync(this, "Repeat",
            new FormField { Key = "open", Label = "Repeat open (start a repeated section here)",
                Kind = FormFieldKind.Check, CheckValue = header.RepeatOpen },
            new FormField { Key = "close", Label = "Repeat close (times to repeat, 0 = none)",
                Kind = FormFieldKind.Number, NumberValue = header.RepeatClose,
                NumberMin = 0, NumberMax = 64 },
            new FormField { Key = "endings", Label = "Alternate endings (e.g. 1,2 — empty for none)",
                TextValue = endings });
        if (result == null) return;
        var sel = CaptureSelection();
        var endingList = new List<int>();
        foreach (var part in ((string)result["endings"]).Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part.Trim(), out int n) && n >= 1 && n <= 8)
                endingList.Add(n);
        // One dialog OK = one undo step, not three.
        bool applied = _editor.Undo.DoCompound(_song, "Repeat settings", () =>
        {
            _editor.SetMeasureRepeatOpen(measure, (bool)result["open"]);
            _editor.SetMeasureRepeatClose(measure, (int)result["close"]);
            _editor.SetMeasureAlternateEndings(measure, endingList);
            return true;
        });
        AfterEdit(sel, applied ? "Repeat settings updated." : "Repeat settings could not be applied.");
    }

    // ---- Markers --------------------------------------------------------------

    private async Task AddMarkerAsync()
    {
        int measure = SelectedMeasureIndex;
        var existing = _editor.GetMarker(measure);
        var result = await FormDialog.ShowAsync(this, "Marker",
            new FormField { Key = "title", Label = "Marker title (measure " + (measure + 1) + ")",
                TextValue = existing?.Title ?? "" });
        if (result == null) return;
        var title = (string)result["title"];
        if (string.IsNullOrWhiteSpace(title)) return;
        var sel = CaptureSelection();
        if (existing != null) _editor.RenameMarker(measure, title);
        else _editor.AddMarker(measure, title);
        AfterEdit(sel, $"Marker “{title}” at measure {measure + 1}.");
    }

    private void RemoveMarker()
    {
        int measure = SelectedMeasureIndex;
        var sel = CaptureSelection();
        if (_editor.DeleteMarker(measure))
            AfterEdit(sel, $"Removed the marker at measure {measure + 1}.");
    }

    private async Task GoToMarkerAsync()
    {
        var markers = new List<(int Measure, string Title)>();
        for (int i = 0; i < _song.MeasureHeaders.Count; i++)
        {
            var marker = _song.MeasureHeaders[i].Marker;
            if (marker != null) markers.Add((i, marker.Title));
        }
        if (markers.Count == 0) return;
        var options = markers.Select(m => $"Measure {m.Measure + 1}: {m.Title}").ToArray();
        var result = await FormDialog.ShowAsync(this, "Go To Marker",
            new FormField { Key = "marker", Label = "Marker", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = 0 });
        if (result == null) return;
        int measure = markers[(int)result["marker"]].Measure;
        TabStaff.ReselectBeat(measure, 0, TabStaff.SelectedString);
        UpdateStatus();
    }

    /// <summary>Shows the marker list (Marker > List): every marker with
    /// its measure, and jumps to the chosen one.</summary>
    private async Task MarkerListAsync()
    {
        var markers = new List<(int Measure, string Title)>();
        for (int i = 0; i < _song.MeasureHeaders.Count; i++)
        {
            var marker = _song.MeasureHeaders[i].Marker;
            if (marker != null) markers.Add((i, marker.Title));
        }
        if (markers.Count == 0)
        {
            ShowTransientMessage("No markers in this song.");
            return;
        }
        var options = markers.Select(m => $"Measure {m.Measure + 1}: {m.Title}").ToArray();
        var result = await FormDialog.ShowAsync(this, "Markers",
            new FormField { Key = "marker", Label = "Marker", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = 0 });
        if (result == null) return;
        int measure = markers[(int)result["marker"]].Measure;
        TabStaff.ReselectBeat(measure, 0, TabStaff.SelectedString);
        UpdateStatus();
    }

    /// <summary>Navigates to a marker: 0 = first, -1 = previous,
    /// 1 = next, int.MaxValue = last (Marker menu navigation).</summary>
    private void GoToMarker(int direction)
    {
        var markers = new List<int>();
        for (int i = 0; i < _song.MeasureHeaders.Count; i++)
            if (_song.MeasureHeaders[i].Marker != null) markers.Add(i);
        if (markers.Count == 0)
        {
            ShowTransientMessage("No markers in this song.");
            return;
        }
        int current = Math.Max(0, TabStaff.SelectedMeasureNumber - 1);
        int target;
        if (direction == 0) target = markers[0];
        else if (direction == int.MaxValue) target = markers[^1];
        else if (direction < 0) target = markers.LastOrDefault(m => m < current, markers[0]);
        else target = markers.FirstOrDefault(m => m > current, markers[^1]);
        TabStaff.ReselectBeat(target, 0, TabStaff.SelectedString);
        UpdateStatus();
    }

    // ---- Navigation (Track / Measure) ---------------------------------------

    private void GoToTrack(int index)
    {
        index = Math.Clamp(index, 0, _song.Tracks.Count - 1);
        TabStaff.SelectedTrackIndex = index;
        TrackComboBox.SelectedIndex = index;
        UpdateStatus();
    }

    private void GoToMeasure(int measureIndex)
    {
        measureIndex = Math.Clamp(measureIndex, 0, _song.MeasureHeaders.Count - 1);
        TabStaff.ReselectBeat(measureIndex, 0, TabStaff.SelectedString);
        UpdateStatus();
    }

    // ---- Track solo / mute / lyrics -----------------------------------------

    private void SetTrackSolo(bool on)
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        var sel = CaptureSelection();
        _editor.Undo.Do(_song, "Solo track", () =>
        {
            track.Solo = on;
            return true;
        });
        AfterEdit(sel);
    }

    private void SetTrackMute(bool on)
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        var sel = CaptureSelection();
        _editor.Undo.Do(_song, "Mute track", () =>
        {
            track.Mute = on;
            return true;
        });
        AfterEdit(sel);
    }

    /// <summary>Ctrl+Shift+S: flips the current track's solo and keeps
    /// the Track menu checkbox in step (a menu click toggles the
    /// checkbox itself; the key has to set it).</summary>
    private void ToggleTrackSolo()
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        bool on = !track.Solo;
        SetTrackSolo(on);
        TrackSoloMenuItem.IsChecked = on;
    }

    /// <summary>Ctrl+Shift+M: flips the current track's mute, like
    /// <see cref="ToggleTrackSolo"/>.</summary>
    private void ToggleTrackMute()
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        bool on = !track.Mute;
        SetTrackMute(on);
        TrackMuteMenuItem.IsChecked = on;
    }

    private async Task TrackLyricsAsync()
    {
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        var result = await FormDialog.ShowAsync(this, "Track Lyrics",
            new FormField { Key = "lyrics", Label = "Lyrics", Kind = FormFieldKind.Text,
                TextValue = track.Lyrics.Lyrics ?? "" });
        if (result == null) return;
        string lyrics = result.TryGetValue("lyrics", out var value) ? value?.ToString() ?? "" : "";
        var sel = CaptureSelection();
        _editor.Undo.Do(_song, "Edit lyrics", () =>
        {
            track.Lyrics.Lyrics = lyrics;
            return true;
        });
        AfterEdit(sel);
    }

    // ---- Measure: line break / clean / unused voice --------------------------

    private void SetLineBreak(bool on)
    {
        int measure = SelectedMeasureIndex;
        if (measure < 0) return;
        var sel = CaptureSelection();
        _editor.SetMeasureLineBreak(measure, on);
        AfterEdit(sel);
    }

    private void CleanSelectedMeasure()
    {
        int measure = SelectedMeasureIndex;
        if (measure < 0) return;
        var sel = CaptureSelection();
        bool ok = _editor.CleanMeasure(TabStaff.SelectedTrackIndex, measure);
        AfterEdit(sel, ok ? $"Cleaned measure {measure + 1}." : $"Measure {measure + 1} could not be cleaned.");
    }

    /// <summary>Measure > Clean Measures...: prompts for a measure
    /// range and a scope (current track / all tracks) and removes every
    /// note in the range, leaving the measures as rests — one undo
    /// step.</summary>
    private async Task CleanMeasuresAsync()
    {
        int count = _song.MeasureHeaders.Count;
        if (count == 0) return;
        int current = Math.Max(1, TabStaff.SelectedMeasureNumber);
        var result = await MeasureRangeDialog.ShowAsync(this, "Clean Measures",
            $"The song has {count} measures.", count, current, "Clean", showScope: true);
        if (result == null) return;
        var sel = CaptureSelection();
        int cleaned = _editor.CleanMeasureRange(
            TabStaff.SelectedTrackIndex, result.From - 1, result.To - 1, result.AllTracks);
        if (cleaned == 0)
        {
            StatusSelection.Text = "Nothing to clean in those measures.";
            return;
        }
        string scope = result.AllTracks ? "all tracks" : "current track";
        AfterEdit(sel, result.From == result.To
            ? $"Cleaned measure {result.From} ({scope})."
            : $"Cleaned measures {result.From}–{result.To} ({scope}).");
    }

    private void RemoveUnusedVoice()
    {
        // Removes the second voice from beats where voice 2 has no notes
 // ("Remove Unused Voice"): voice 2 is already empty
        // on those beats, so this is a no-op for the model — but it clears
        // any lingering voice-2-only rests by re-timing voice 2 to match
        // voice 1. Reported as a status message when nothing changed.
        var track = TabStaff.CurrentTrack;
        if (track == null) return;
        var sel = CaptureSelection();
        int changed = 0;
        _editor.Undo.Do(_song, "Remove unused voice", () =>
        {
            foreach (var measure in track.Measures)
            {
                foreach (var beat in measure.Beats)
                {
                    if (beat.Voices.Length > 1 && beat.Voices[1].Notes.Count == 0
                        && beat.Voices[1].Duration.Value != beat.Voices[0].Duration.Value)
                    {
                        beat.Voices[1].Duration.CopyFrom(beat.Voices[0].Duration);
                        changed++;
                    }
                }
            }
            return changed > 0;
        });
        AfterEdit(sel, changed > 0 ? $"Removed unused voice from {changed} beat(s)." : "No unused voice to remove.");
    }

    // ---- Composition: clef / song properties --------------------------------

    private async Task ChangeClefAsync()
    {
        int measure = SelectedMeasureIndex;
        if (measure < 0) return;
        var options = new[] { "Treble", "Bass", "Tenor", "Alto" };
        var current = TabStaff.CurrentTrack?.Measures.ElementAtOrDefault(measure)?.Clef ?? Models.Measure.ClefTreble;
        var result = await FormDialog.ShowAsync(this, "Clef",
            new FormField { Key = "clef", Label = "Clef (measure " + (measure + 1) + ")", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = Math.Clamp(current - 1, 0, options.Length - 1) });
        if (result == null) return;
        int clef = (int)result["clef"] + 1;
        var sel = CaptureSelection();
        bool ok = _editor.SetMeasureClef(TabStaff.SelectedTrackIndex, measure, clef);
        AfterEdit(sel, ok ? $"Clef set to {options[clef - 1]}." : "Clef could not be applied.");
    }

    private async Task SongPropertiesAsync()
    {
        var result = await FormDialog.ShowAsync(this, "Song Properties",
            new FormField { Key = "name", Label = "Title", Kind = FormFieldKind.Text, TextValue = _song.Name ?? "" },
            new FormField { Key = "artist", Label = "Artist", Kind = FormFieldKind.Text, TextValue = _song.Artist ?? "" },
            new FormField { Key = "album", Label = "Album", Kind = FormFieldKind.Text, TextValue = _song.Album ?? "" });
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.Undo.Do(_song, "Song properties", () =>
        {
            if (result.TryGetValue("name", out var n)) _song.Name = n?.ToString() ?? "";
            if (result.TryGetValue("artist", out var a)) _song.Artist = a?.ToString() ?? "";
            if (result.TryGetValue("album", out var al)) _song.Album = al?.ToString() ?? "";
            return true;
        });
        AfterEdit(sel);
    }

    // ---- View: zoom ----------------------------------------------------------

    private void ResetZoom()
    {
        _zoomFactor = DefaultZoomFactor;
        StaffZoom.LayoutTransform = new ScaleTransform(_zoomFactor, _zoomFactor);
        PersistZoom();
        ShowTransientMessage("Zoom " + ((int)(_zoomFactor * 100)) + "%.");
    }

    // ---- Beat: voice / stroke / semitone / shift / move ---------------------

    /// <summary>Voice Auto: new notes follow the selected note's voice
    /// (the SelectionChanged handler already does this); this just clears
    /// an explicit voice choice and re-syncs the menu checkmarks.</summary>
    private void SetVoiceAuto()
    {
        var voiceIndex = TabStaff.SelectedNote?.Voice?.Index;
        _activeVoice = voiceIndex is 0 or 1 ? voiceIndex.Value : 0;
        TabStaff.ActiveVoiceIndex = _activeVoice;
        UpdateMenuState();
        UpdateStatus();
        ShowTransientMessage("Voice Auto — new notes follow the selected note's voice.");
    }

    private void MoveNoteToVoice(int toVoice)
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        bool ok = _editor.MoveNoteToVoice(sel.Track, sel.Measure, sel.Beat, note.String, toVoice);
        if (!ok)
        {
            ShowTransientMessage("Cannot move the note to that voice.");
            return;
        }
        _activeVoice = toVoice;
        TabStaff.ActiveVoiceIndex = _activeVoice;
        AfterEdit(sel);
    }

    private void SetBeatStroke(int direction)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        var duration = TabStaff.SelectedBeat.Voices[0].Duration;
        _editor.SetBeatStroke(sel.Track, sel.Measure, sel.Beat, direction, duration.Value);
        AfterEdit(sel);
    }

    private void SetBeatPickStroke(int direction)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedBeat == null) return;
        _editor.SetBeatPickStroke(sel.Track, sel.Measure, sel.Beat, direction);
        AfterEdit(sel);
    }

    /// <summary>Moves the selected note up/down a semitone by changing its
 /// fret (Shift+Left/Right ). Clamped to the track's fret range.</summary>
    private void TransposeSelectedNote(int semitones)
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        int maxFret = _song.Tracks[TabStaff.SelectedTrackIndex].MaxFret;
        int fret = Math.Clamp(note.Value + semitones, 0, maxFret);
        _editor.SetNoteFret(sel.Track, sel.Measure, sel.Beat, note.String, fret);
        AfterEdit(sel);
    }

    /// <summary>Moves the selected note to the string above/below, keeping
 /// its pitch (Shift+Up/Down ).</summary>
    private void ShiftSelectedNote(int direction)
    {
        var sel = CaptureSelection();
        var note = TabStaff.SelectedNote;
        var track = TabStaff.CurrentTrack;
        if (note == null || track == null) return;
        int newString = note.String + direction;
        if (newString < 1 || newString > track.StringCount) return;
        int pitch = note.String <= track.Strings.Count ? track.Strings[note.String - 1].Value + note.Value : 0;
        int newFret = pitch - track.Strings[newString - 1].Value;
        if (newFret < 0 || newFret > track.MaxFret)
        {
            ShowTransientMessage("Cannot shift the note to that string.");
            return;
        }
        int oldString = note.String;
        _editor.Undo.Do(_song, "Shift note", () =>
        {
            note.String = newString;
            note.Value = newFret;
            return true;
        });
        TabStaff.SelectedString = newString;
        AfterEdit(sel);
    }

    private void MoveSelectedBeats(int direction)
    {
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return;
        var sel = CaptureSelection();
        var indices = positions.Select(p => p.Beat).ToList();
        bool ok = _editor.MoveBeats(TabStaff.SelectedTrackIndex, positions[0].Measure, indices, direction);
        if (!ok)
        {
            ShowTransientMessage("Cannot move the beat(s) that way.");
            return;
        }
        AfterEdit(sel);
    }

    // ---- Player: count-down / loop start-end / highlight --------------------

    private bool _countDown;

    private void SetCountDown(bool on)
    {
        _countDown = on;
        _settings.CountDownEnabled = on;
        SaveSettings();
        // Applied to the live service too, so the toggle state and the
        // service never disagree; a count-in only ever happens at a
        // run's start, so this takes effect on the next Play.
        if (_playbackService != null)
            _playbackService.CountDownEnabled = on;
        ShowTransientMessage(on ? "Count-down on — one measure of clicks before the music." : "Count-down off.");
    }

    private void SetLoopStart()
    {
        _loopStartMeasure = Math.Max(1, TabStaff.SelectedMeasureNumber);
        if (_loopEndMeasure.HasValue && _loopEndMeasure.Value < _loopStartMeasure.Value)
            _loopEndMeasure = _loopStartMeasure;
        LoopMenuItem.IsChecked = false;
        UpdateStatus();
        ShowTransientMessage($"Loop start set to measure {_loopStartMeasure}.");
    }

    private void SetLoopEnd()
    {
        _loopEndMeasure = Math.Max(1, TabStaff.SelectedMeasureNumber);
        if (_loopStartMeasure.HasValue && _loopStartMeasure.Value > _loopEndMeasure.Value)
            _loopStartMeasure = _loopEndMeasure;
        LoopMenuItem.IsChecked = false;
        UpdateStatus();
        ShowTransientMessage($"Loop end set to measure {_loopEndMeasure}.");
    }

    private void SetHighlightPlayedBeat(bool on)
    {
        TabStaff.HighlightPlayedBeat = on;
        ShowTransientMessage(on ? "Highlight played beat on." : "Highlight played beat off.");
    }

    // ---- Tools: transpose ----------------------------------------------------

    private async Task TransposeAsync()
    {
        var result = await FormDialog.ShowAsync(this, "Transpose",
            new FormField { Key = "semitones", Label = "Semitones (-12 to 12)",
                Kind = FormFieldKind.Number, NumberValue = 0, NumberMin = -12, NumberMax = 12 });
        if (result == null) return;
        int semitones = (int)result["semitones"];
        var sel = CaptureSelection();
        bool ok = _editor.Transpose(semitones);
        if (!ok)
        {
            ShowTransientMessage("Transpose would move a note out of range.");
            return;
        }
        AfterEdit(sel, $"Transposed {semitones:+#;-#;0} semitone(s).");
    }

    // ---- Effects: tremolo bar -------------------------------------------------

    private async Task TremoloBarDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var result = await FormDialog.ShowAsync(this, "Tremolo Bar",
            new FormField { Key = "amount", Label = "Dip (semitones, 0–12)",
                Kind = FormFieldKind.Number, NumberValue = 2, NumberMin = 0, NumberMax = 12 });
        if (result == null) return;
        int amount = (int)result["amount"];
        var sel = CaptureSelection();
        _editor.Undo.Do(_song, "Tremolo bar", () =>
        {
            // A simple dive: start flat, dip to -amount at the middle,
 // back to flat (EffectTremoloBar points).
            var bar = new EffectTremoloBar();
            bar.AddPoint(0, 0);
            bar.AddPoint(EffectTremoloBar.MaxPositionLength / 2, -amount);
            bar.AddPoint(EffectTremoloBar.MaxPositionLength, 0);
            note.Effect.TremoloBar = bar;
            return true;
        });
        AfterEdit(sel);
    }

    /// <summary>Dispatches a palette object-effect button to its dialog
    /// (the same methods the Beat &gt; Effects menu and the B/G keys use).</summary>
    private async Task OpenEffectDialogAsync(string name)
    {
        switch (name)
        {
            case "Bend": await BendDialogAsync(); break;
            case "Harmonic": await HarmonicDialogAsync(); break;
            case "Grace": await GraceDialogAsync(); break;
            case "Trill": await TrillDialogAsync(); break;
            case "TremoloBar": await TremoloBarDialogAsync(); break;
            case "TremoloPicking": await TremoloPickingDialogAsync(); break;
        }
    }

    /// <summary>The selected note's voice index (0/1), so the editor
    /// operations edit exactly the note the user selected when both
    /// voices carry a note on the same string.</summary>
    private static int SelectedVoiceIndex(Note note) => note.Voice?.Index ?? -1;

    private async Task BendDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var result = await BendDialog.ShowAsync(this, note.Effect.IsBend ? note.Effect.Bend : null);
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.SetNoteBend(sel.Track, sel.Measure, sel.Beat, note.String, result.Effect, SelectedVoiceIndex(note));
        AfterEdit(sel);
    }

    private async Task HarmonicDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var result = await HarmonicDialog.ShowAsync(this,
            note.Effect.IsHarmonic ? note.Effect.Harmonic : null, note.Value);
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.SetNoteHarmonic(sel.Track, sel.Measure, sel.Beat, note.String, result.Effect, SelectedVoiceIndex(note));
        AfterEdit(sel);
    }

    private async Task GraceDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var track = TabStaff.CurrentTrack;
        var result = await GraceDialog.ShowAsync(this,
            note.Effect.IsGrace ? note.Effect.Grace : null, note.Value,
            track?.MaxFret ?? Track.DefaultMaxFret, track?.IsPercussion() ?? false);
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.SetNoteGrace(sel.Track, sel.Measure, sel.Beat, note.String, result.Effect, SelectedVoiceIndex(note));
        AfterEdit(sel);
    }

    private async Task TrillDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var track = TabStaff.CurrentTrack;
        var result = await TrillDialog.ShowAsync(this,
            note.Effect.IsTrill ? note.Effect.Trill : null, note.Value,
            track?.MaxFret ?? Track.DefaultMaxFret);
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.SetNoteTrill(sel.Track, sel.Measure, sel.Beat, note.String, result.Effect, SelectedVoiceIndex(note));
        AfterEdit(sel);
    }

    private async Task TremoloPickingDialogAsync()
    {
        var note = TabStaff.SelectedNote;
        if (note == null) return;
        var result = await TremoloPickingDialog.ShowAsync(this,
            note.Effect.IsTremoloPicking ? note.Effect.TremoloPicking : null);
        if (result == null) return;
        var sel = CaptureSelection();
        _editor.SetNoteTremoloPicking(sel.Track, sel.Measure, sel.Beat, note.String, result.Effect, SelectedVoiceIndex(note));
        AfterEdit(sel);
    }

    // ---- Help: documentation ---------------------------------------------------

    /// <summary>Help > Documentation: opens the actual user guide
    /// (README.md). When the file sits next to the executable (the zip
    /// layout), it is opened with the OS default handler; when it is not
    /// there, or no handler opens it, the copy embedded in the assembly
    /// is shown in an in-app viewer instead — the menu always opens the
    /// real document.</summary>
    private async Task ShowDocumentationAsync()
    {
        string? text = null;
        var path = Path.Combine(AppContext.BaseDirectory, "README.md");
        if (File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            catch (Exception)
            {
                // No handler associated (or it failed to launch): fall
                // through to the in-app viewer with the file's text.
            }
            try { text = await File.ReadAllTextAsync(path); }
            catch (Exception) { /* unreadable — try the bundled copy */ }
        }
        text ??= ReadBundledReadme();
        if (text == null)
        {
            await ShowMessageDialogAsync("Documentation",
                "The documentation (README.md) could not be found next to the app or inside it.");
            return;
        }
        await DocumentationDialog.ShowAsync(this, text);
    }

    /// <summary>The README.md embedded in the assembly (see
    /// KordTab.csproj), or null when no copy is embedded.</summary>
    private static string? ReadBundledReadme()
    {
        try
        {
            var assembly = typeof(MainWindow).Assembly;
            var name = Array.Find(assembly.GetManifestResourceNames(),
                n => n.EndsWith("README.md", StringComparison.OrdinalIgnoreCase));
            if (name == null) return null;
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- Live playback (PlaybackService) --------------------------------------

    /// <summary>The Play command (button, Player menu, staff popup):
    /// starts playback from the caret. A no-op while already playing —
    /// playback is Play or Stop only.</summary>
    private void PlayPlayback()
    {
        if (IsPlaying) return;
        _ = StartPlaybackFromCaretAsync();
    }

    /// <summary>The Space key: the Play/Stop toggle. Starts playback
    /// from the caret when stopped; stops when playing.</summary>
    private void TogglePlayback()
    {
        if (IsPlaying) { StopPlayback(trackCaret: true); return; }
        _ = StartPlaybackFromCaretAsync();
    }

    /// <summary>Stops any current run and resets the playback UI.
    /// Returns true when it left the owed-silence warning in the
    /// status bar, so a caller that is about to write its own status
    /// text (the natural-finish path) does not clobber the warning.
    /// </summary>
    private bool StopPlayback(bool trackCaret = false)
    {
        // Invalidate any playback start still in flight (the built-in
        // synth's background start): when it
        // finishes, it will see its generation is stale and back out
        // instead of starting a run nobody asked for anymore.
        _playbackStartGeneration++;
        // Silence debt carried into the run being stopped: a previous
        // stop's burst was skipped and this run's setup re-send did
        // not complete it either — worth one status line.
        bool silenceOwed = _playbackService?.SilenceOwed ?? false;
        // The caret follows the playback tick when the user stops a run
        // (or a run finishes): capture it before the position resets.
        long stopTick = TabStaff.PlaybackPosition;
        bool wasActive = _playbackService != null;
        _playbackWatchTimer.Stop();
        _playbackService?.Stop();
        _playbackService?.Dispose();
        _playbackService = null;
        // The MIDI output is deliberately NOT disposed here: it is
        // held for the whole session (see DisposeMidiOut), so on
        // Linux the ALSA sequencer client — and any subscription a
        // synth holds to it — survives between runs instead of
        // vanishing at every stop.
        TabStaff.PlaybackPosition = 0;
        if (trackCaret && wasActive && stopTick > 0)
            TabStaff.SelectBeatAtTick(stopTick);
        UpdatePlaybackButtons();
        UpdateStatus();
        if (silenceOwed)
            StatusSelection.Text = "The output did not accept the full stop silence; notes may still be ringing on it.";
        return silenceOwed;
    }

    /// <summary>Disposes the session-held MIDI output, if any. Called
    /// when the output is retired (the user's pick changed, or it is
    /// no longer available) and when the window closes. Idempotent:
    /// the fields are nulled, so a second call is a no-op. The dispose
    /// itself runs on a background thread:
    /// a transport's Dispose takes the same lock its sends use, and a
    /// send wedged in a native call must not freeze the UI thread —
    /// or the window close — behind it.</summary>
    private void DisposeMidiOut()
    {
        var output = _midiOut;
        _midiOut = null;
        _midiOutPreference = null;
        if (output != null)
            DisposeOutputInBackground(output);
    }

    /// <summary>Disposes an output off the UI thread; teardown
    /// failures are swallowed (the output is being discarded anyway).</summary>
    private static void DisposeOutputInBackground(IMidiOut output)
    {
        _ = Task.Run(() =>
        {
            try { output.Dispose(); }
            catch { /* best effort on teardown */ }
        });
    }

    /// <summary>Generation of the latest playback start request.
    /// StartPlaybackAsync captures its generation before the
    /// background synth start and re-checks it after: a Stop, a
    /// window close or a newer Play in between supersedes the start.
    /// </summary>
    private int _playbackStartGeneration;

    private Task StartPlaybackFromCaretAsync() => StartPlaybackAsync(null);

    /// <summary>Gets the session output (creating it when there is
    /// none, the pick changed, or it went away) + a PlaybackService
    /// and starts a run: from the caret, or from
    /// <paramref name="fromAbsoluteTick"/> (an absolute legacy tick)
    /// when given — the MIDI-output switch uses that to restart a
    /// sounding run on the new output from the position it had
    /// reached.</summary>
    private async Task StartPlaybackAsync(long? fromAbsoluteTick)
    {
        StopPlayback(); // stop/dispose any previous run's service first
        // This start's generation, stamped after the stop (which
        // itself invalidates in-flight starts): a Stop, a close or a
        // newer Play while the background synth start below is in
        // flight supersedes this start, and the stale start must back
        // out without assigning the session output or starting a run.
        int startGeneration = ++_playbackStartGeneration;

        // Reuse the session-held output while it still matches the
        // user's pick and is still available, so its OS-side presence
        // (on Linux, the ALSA sequencer client a synth subscribes to)
        // persists across runs. Retire it only when the pick changed
        // since it was created or it is no longer available.
        IMidiOut? output = _midiOut;
        if (output != null && (_midiOutPreference != _preferredMidiOutput || !output.IsAvailable))
        {
            DisposeMidiOut();
            output = null;
        }
        string? outputFallbackNote = null;
        if (output == null)
        {
            try
            {
                output = MidiOutputFactory.CreatePreferred(_preferredMidiOutput,
                    SoundFontLocator.Resolve(_settings.SoundFontPath));
                outputFallbackNote = MidiOutputFactory.LastFallbackNote;
            }
            catch (Exception ex)
            {
                await ShowMessageDialogAsync("Playback",
                    "Could not open a MIDI output:\n\n" + ex.Message);
                return;
            }
            // The built-in synth starts lazily: bring it up now, and
            // when it cannot run, say exactly what is missing in the
            // status bar instead of the generic no-device dialog —
            // no modal, no crash, external outputs unaffected. The
            // start (SoundFont load + audio-driver open) runs OFF
            // the UI thread: it is seconds of disk I/O and device
            // work, and the first Play used to freeze the window for
            // all of it.
            if (output is FluidSynthOut synth)
            {
                StatusSelection.Text = "Starting the built-in synth…";
                bool synthStarted;
                try
                {
                    synthStarted = await Task.Run(() => synth.EnsureStarted());
                }
                catch (Exception ex)
                {
                    // A start that THREW used to escape into the
                    // discarded fire-and-forget task, leaving the
                    // "Starting…" status up forever and the synth
                    // undisposed. Report it
                    // like a failed start and clean up off-thread.
                    DisposeOutputInBackground(synth);
                    _lastMidiOutputLabel = "MIDI: Built-in Synth";
                    _lastMidiOutputName = null;
                    UpdateStatus();
                    StatusSelection.Text = "The built-in synth failed to start: " + ex.Message;
                    return;
                }
                // Superseded while starting (Stop / close / a newer
                // Play): the synth is this start's private output —
                // dispose it in the background and back out quietly,
                // without touching the session output or starting a
                // run.
                if (startGeneration != _playbackStartGeneration)
                {
                    DisposeOutputInBackground(synth);
                    return;
                }
                if (!synthStarted)
                {
                    var error = synth.LastError ?? "The built-in synth is not available.";
                    DisposeOutputInBackground(synth);
                    _lastMidiOutputLabel = "MIDI: Built-in Synth";
                    _lastMidiOutputName = null;
                    UpdateStatus();
                    StatusSelection.Text = error;
                    return;
                }
            }
            if (output is null || !output.IsAvailable)
            {
                if (output != null) DisposeOutputInBackground(output);
                _lastMidiOutputLabel = "MIDI: no output";
                _lastMidiOutputName = null;
                UpdateStatus();
                await ShowMessageDialogAsync("Playback",
                    "No MIDI output device is available.\n\nConnect a MIDI device or enable a software synth, then try again.");
                return;
            }
            _midiOut = output;
            _midiOutPreference = _preferredMidiOutput;
        }
        // A SoundFont picked in Settings while the synth was running
        // is applied now — the one moment nothing is playing (any
        // previous run was stopped at the top of this method, and a
        // fresh output just loaded the resolved font in
        // EnsureStarted, which leaves nothing pending) — so the swap
        // never happens mid-stream, under sounding voices. A failing
        // reload is reported in the status bar, not thrown into the
        // discarded start task.
        if (output is FluidSynthOut pendingSynth)
        {
            try { pendingSynth.ApplyPendingFontReload(); }
            catch (Exception ex)
            {
                StatusSelection.Text = "The SoundFont swap failed: " + ex.Message;
            }
        }
        // Show which output playback is actually using, and whether it is
        // MIDI 2.0 (UMP transport) or MIDI 1.0 (DryWetMidi). The protocol
        // comes from the transport type, never from the name.
        _lastMidiOutputLabel = $"{MidiOutputFactory.ProtocolLabel(output)} — {output.Name}";
        _lastMidiOutputName = output.Name;
        UpdateStatus();
        var service = new PlaybackService(_song, output);
        service.TempoBpmOverride = _tempoOverride;
        service.MetronomeEnabled = _metronomeEnabled;
        service.CountDownEnabled = _countDown;
        if (_loopEnabled)
        {
            var (start, end) = EffectiveLoopRange();
            service.LoopStartMeasure = start;
            service.LoopEndMeasure = end;
        }
        service.PositionChanged += OnPlaybackPosition;
        _playbackService = service;
        UpdatePlaybackButtons();
        // The built-in synth names the SoundFont it actually
        // loaded (the engine is the ground truth), so the user can
        // hear-tell which font is sounding.
        StatusSelection.Text = output is FluidSynthOut { LoadedFontPath: string loadedFont }
            ? $"Playing on {output.Name} — {Path.GetFileName(loadedFont)}…"
            : $"Playing on {output.Name}…";

        bool started;
        if (fromAbsoluteTick.HasValue)
        {
            started = service.PlayFromTick(fromAbsoluteTick.Value);
        }
        else
        {
            int measure = TabStaff.SelectedMeasureNumber > 0 ? TabStaff.SelectedMeasureNumber : 1;
            int beatIndex = Math.Max(0, TabStaff.SelectedBeatIndex - 1);
            started = service.PlayFromMeasure(measure, beatIndex, TabStaff.SelectedTrackIndex);
        }
        if (!started)
        {
            await ShowMessageDialogAsync("Playback", "Could not start playback.");
            StopPlayback();
            return;
        }
        // A synth that kept playing on its previous SoundFont (the
        // newly picked one failed to load) says so here, once.
        if (output is FluidSynthOut startedSynth && startedSynth.LastError is string synthWarning)
            StatusSelection.Text = synthWarning;
        // A picked output that turned out to be unavailable was
        // substituted by the factory: say so, naming both.
        if (outputFallbackNote != null)
            StatusSelection.Text = outputFallbackNote;
        _playbackWatchTimer.Start();
    }

    /// <summary>Notices when a run ends on its own (song finished) and
    /// cleans up, so the Play button comes back.</summary>
    private void WatchPlayback()
    {
        if (_playbackService == null) { _playbackWatchTimer.Stop(); return; }
        if (!_playbackService.IsPlaying)
        {
            _playbackWatchTimer.Stop();
            // A run that died mid-playback (device unplugged, driver
            // failure) is reported as what it was — never as a
            // natural "Finished.".
            var runError = _playbackService.LastRunError;
            bool owedNoteShown = StopPlayback(trackCaret: true);
            // The owed-silence warning StopPlayback just set must
            // survive a natural finish too: it used to be overwritten
            // unconditionally here, so the warning only ever showed
            // on a manual stop.
            if (runError != null)
                StatusSelection.Text = "Playback stopped: " + runError.Message
                    + (owedNoteShown
                        ? " The output did not accept the full stop silence; notes may still be ringing on it."
                        : "");
            else if (!owedNoteShown)
                StatusSelection.Text = "Finished.";
        }
    }

    private void OnPlaybackPosition(object? sender, long tick)
    {
        // PlaybackService reports the absolute legacy tick already.
        Dispatcher.UIThread.Post(() =>
        {
            TabStaff.PlaybackPosition = tick;
            TabStaff.ScrollToPlaybackPosition();
        });
    }

    /// <summary>The loop range to play: the range set by Loop Range...,
    /// else the measures the multi-beat selection spans (when it spans
    /// more than one), else the current measure.</summary>
    private (int Start, int End) EffectiveLoopRange()
    {
        if (_loopStartMeasure.HasValue && _loopEndMeasure.HasValue)
            return (_loopStartMeasure.Value, _loopEndMeasure.Value);
        var (start, end) = TabStaff.SelectedMeasureRange;
        if (start >= 0 && end > start)
            return (start + 1, end + 1);
        int m = TabStaff.SelectedMeasureNumber > 0 ? TabStaff.SelectedMeasureNumber : 1;
        return (m, m);
    }

    /// <summary>Status-bar text for the loop range, or "" when looping is
    /// off. While a run exists it reports the range
    /// that run is actually looping; otherwise the range the next play
    /// will loop.</summary>
    private string LoopRangeText()
    {
        if (!_loopEnabled) return "";
        int start, end;
        if (_playbackService != null
            && _playbackService.LoopStartMeasure.HasValue
            && _playbackService.LoopEndMeasure.HasValue)
        {
            start = _playbackService.LoopStartMeasure.Value;
            end = _playbackService.LoopEndMeasure.Value;
        }
        else
        {
            (start, end) = EffectiveLoopRange();
        }
        return start == end ? $"Looping measure {start}" : $"Looping measures {start}–{end}";
    }

    private void SetLoop(bool on)
    {
        _loopEnabled = on;
        var (start, end) = EffectiveLoopRange();
        if (_playbackService != null)
        {
            if (on)
            {
                _playbackService.LoopStartMeasure = start;
                _playbackService.LoopEndMeasure = end;
            }
            else
            {
                _playbackService.LoopStartMeasure = null;
                _playbackService.LoopEndMeasure = null;
            }
        }
        UpdateMenuState();
        UpdateStatus();
        StatusSelection.Text = on
            ? (start == end
                ? $"Looping measure {start} (takes effect on next play)."
                : $"Looping measures {start}–{end} (takes effect on next play).")
            : "Loop off.";
    }

    private async Task SetLoopRangeAsync()
    {
        int count = Math.Max(1, _song.MeasureHeaders.Count);
        var (currentStart, currentEnd) = EffectiveLoopRange();
        var result = await FormDialog.ShowAsync(this, "Loop Range",
            new FormField { Key = "start", Label = "First measure (1–" + count + ")",
                Kind = FormFieldKind.Number, NumberValue = currentStart,
                NumberMin = 1, NumberMax = count },
            new FormField { Key = "end", Label = "Last measure (1–" + count + ")",
                Kind = FormFieldKind.Number, NumberValue = currentEnd,
                NumberMin = 1, NumberMax = count });
        if (result == null) return;
        int start = (int)result["start"];
        int end = (int)result["end"];
        if (start > end)
        {
            await ShowMessageDialogAsync("Loop Range",
                $"The first measure ({start}) is after the last measure ({end}).");
            return;
        }
        _loopStartMeasure = start;
        _loopEndMeasure = end;
        _loopEnabled = true;
        if (_playbackService != null)
        {
            _playbackService.LoopStartMeasure = start;
            _playbackService.LoopEndMeasure = end;
        }
        UpdateMenuState();
        UpdateStatus();
        StatusSelection.Text = start == end
            ? $"Looping measure {start} (takes effect on next play)."
            : $"Looping measures {start}–{end} (takes effect on next play).";
    }

    private void SetMetronome(bool on)
    {
        _metronomeEnabled = on;
        _settings.MetronomeEnabled = on;
        SaveSettings();
        if (_playbackService != null)
            _playbackService.MetronomeEnabled = on;
        UpdateMenuState();
        StatusSelection.Text = on ? "Metronome on." : "Metronome off.";
    }

    private async Task ChangePlaybackTempoAsync()
    {
        var result = await FormDialog.ShowAsync(this, "Playback Tempo",
            new FormField { Key = "bpm", Label = "Playback tempo in BPM (0 = the song's tempo)",
                Kind = FormFieldKind.Number, NumberValue = (int)(_tempoOverride ?? 0),
                NumberMin = 0, NumberMax = 1000 });
        if (result == null) return;
        int bpm = (int)result["bpm"];
        _tempoOverride = bpm <= 0 ? null : bpm;
        if (_playbackService != null)
            _playbackService.TempoBpmOverride = _tempoOverride;
        UpdateStatus();
        // The service rebuilds a sounding run from the current position
        // when the override changes, so a mid-play change is audible
        // immediately — the text no longer claims "next play".
        StatusSelection.Text = _tempoOverride == null
            ? "Playback tempo: the song's tempo."
            : $"Playback tempo override: {_tempoOverride} BPM" + (IsPlaying ? " (in effect now)." : ".");
    }

    // ---- Tools ------------------------------------------------------------------

    /// <summary>Tools > Check Song…: runs the editor's structural
    /// validation over the current song and shows the result in a
    /// dialog. Read-only: no undo entry, no dirty flag, no model
    /// change.</summary>
    private async Task ShowCheckSongAsync()
    {
        var errors = _editor.ValidateSong();
        await CheckSongDialog.ShowAsync(this, errors, _song.Tracks.Count, _song.MeasureHeaders.Count);
    }

    /// <summary>Tools > MIDI Output…: which MIDI output playback is using
    /// (or last used), which outputs are available on this machine (with
    /// the protocol — MIDI 2.0 UMP / MIDI 1.0 — for each), and a picker
    /// for the output playback should use (Automatic = best available,
    /// or one specific output). The pick is persisted in the settings
    /// file and is routed
    /// through MidiOutputFactory.CreatePreferred when the session
    /// output is (re)created; when a run is sounding, it is restarted
    /// on the new output from the position it had reached.</summary>
    private async Task ShowMidiOutputAsync()
    {
        var available = MidiOutputFactory.ListAvailableOutputs();
        var result = await MidiOutputDialog.ShowAsync(this, _lastMidiOutputLabel, _lastMidiOutputName,
            available, _preferredMidiOutput);
        if (result == null) return;
        _preferredMidiOutput = result.Output;
        _settings.MidiOutputName = _preferredMidiOutput?.Name;
        _settings.MidiOutputProtocol = _preferredMidiOutput?.Protocol;
        SaveSettings();
        if (_playbackService != null && IsPlaying)
        {
            long restartTick = _playbackService.CurrentTick;
            await StartPlaybackAsync(restartTick);
            return;
        }
        UpdateStatus();
        StatusSelection.Text = _preferredMidiOutput == null
            ? "MIDI output: Automatic (used from next play)."
            : $"MIDI output: {_preferredMidiOutput.Protocol} — {_preferredMidiOutput.Name} (used from next play).";
    }

    /// <summary>Tools > Mixer: the per-track sound panel (volume, pan,
    /// instrument, mute, solo, and the selected track's effects).</summary>
    private void ShowMixer() => ShowTrackControlsDialog("Mixer");

    /// <summary>Track > Mixer: the same per-track sound panel, opened
    /// from the Track menu. One name everywhere — window title and
    /// both menu entries all say "Mixer".</summary>
    private void ShowTrackControls() => ShowTrackControlsDialog("Mixer");

    private void ShowTrackControlsDialog(string title)
    {
        // Open the mixer on the staff's current track: its channel
        // effects are what the mixer's effects section shows first.
        var mixer = new MixerView
        {
            SelectedTrackIndex = TabStaff.SelectedTrackIndex,
            Song = _song,
            Editor = _editor,
        };
        mixer.MixerChanged += (_, _) =>
        {
            // Mixer edits go through the undo stack (MixerView.Editor),
            // which already marks the song dirty.
            UpdateStatus();
            UpdateMenuState();
        };
        // Size to the rows: the window hugs the mixer content (the
        // view carries the standard dialog margin) instead of a fixed
        // 920x400 that left most of the window empty for a small song;
        // past the caps the view's ScrollViewer scrolls the rows.
        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 560,
            MinHeight = 120,
            MaxWidth = 1280,
            MaxHeight = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = mixer,
        };
        dialog.ShowDialog(this);
    }

    // ---- View > Zoom / Layout -------------------------------------------------

    /// <summary>Staff zoom (View > Zoom...): a layout transform on the
    /// staff view, so the engraving scales and the scrollbars and click
    /// hit-testing follow the zoom.</summary>
    /// <summary>Steps the staff zoom one level in or out (Ctrl+wheel,
 /// MouseKit.onZoom). The zoom levels are the same fixed
    /// set as View &gt; Zoom….</summary>
    private void ZoomStep(int direction)
    {
        int current = Array.IndexOf(ZoomLevels, _zoomFactor);
        int next = Math.Clamp(current + direction, 0, ZoomLevels.Length - 1);
        if (next == current) return;
        _zoomFactor = ZoomLevels[next];
        StaffZoom.LayoutTransform = new ScaleTransform(_zoomFactor, _zoomFactor);
        PersistZoom();
        ShowTransientMessage("Zoom " + ((int)(_zoomFactor * 100)) + "%.");
    }

    private async Task SetZoomAsync()
    {
        var options = ZoomLevels.Select(z => ((int)(z * 100)) + "%").ToArray();
        int current = Array.IndexOf(ZoomLevels, _zoomFactor);
        var result = await FormDialog.ShowAsync(this, "Zoom",
            new FormField { Key = "zoom", Label = "Staff zoom", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = Math.Max(0, current) });
        if (result == null) return;
        int choice = (int)result["zoom"];
        _zoomFactor = ZoomLevels[choice];
        StaffZoom.LayoutTransform = new ScaleTransform(_zoomFactor, _zoomFactor);
        PersistZoom();
        ShowTransientMessage("Zoom " + options[choice] + ".");
    }

    /// <summary>Layout options (View > Layout...): measures per system
    /// (row) and marker titles — both are pure view state that change
    /// only how the staff renders, never the song.</summary>
    private async Task ShowLayoutAsync()
    {
        var options = new[] { "Automatic (fit window width)", "1", "2", "3", "4", "5", "6" };
        int current = TabStaff.MaxMeasuresPerSystem is int m ? m : 0;
        var result = await FormDialog.ShowAsync(this, "Layout",
            new FormField { Key = "systems", Label = "Measures per system (row)", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = current },
            new FormField { Key = "markers", Label = "Show markers above the staff", Kind = FormFieldKind.Check,
                CheckValue = TabStaff.ShowMarkers },
            new FormField { Key = "compact", Label = "Compact spacing", Kind = FormFieldKind.Check,
                CheckValue = TabStaff.CompactLayout });
        if (result == null) return;
        int choice = (int)result["systems"];
        TabStaff.MaxMeasuresPerSystem = choice == 0 ? null : choice;
        TabStaff.ShowMarkers = (bool)result["markers"];
        TabStaff.CompactLayout = (bool)result["compact"];
        StatusSelection.Text = "Layout updated"
            + (choice == 0 ? " (automatic wrapping)." : $" ({choice} measure(s) per system).");
    }

    // ---- Tools > Scale ----------------------------------------------------------

    /// <summary>Scale (Tools > Scale...): pick a key and a scale
    /// (scale list). "None" clears the selection. The
    /// choice changes no notes and no key signatures — it is echoed
    /// in the persistent StatusScale field (see UpdateStatus), not
    /// only in the transient selection message. The tab highlight
    /// is opt-in: the dialog's checkbox (default off) decides
    /// whether in-scale notes are tinted; the toggle is view state
    /// only — no undo step, no dirty flag. The dialog can also
    /// detect the key from the song (propose-and-confirm: it only
    /// pre-fills its own dropdowns).</summary>
    private async Task ShowScaleAsync()
    {
        var result = await ScaleDialog.ShowAsync(this, _song, _activeKeyIndex, _activeScaleIndex,
            _scaleHighlightEnabled);
        if (result == null) return;
        _activeKeyIndex = result.KeyIndex;
        _activeScaleIndex = result.ScaleIndex;
        _scaleHighlightEnabled = result.HighlightEnabled;
        if (_activeScaleIndex < 0)
        {
            TabStaff.ScalePitchClasses = null;
            // Refresh first so the persistent StatusScale field clears
            // at once, then leave the transient message on top of it.
            UpdateStatus();
            StatusSelection.Text = "Scale cleared.";
            return;
        }
        var scale = MusicScales.Scales[_activeScaleIndex];
        TabStaff.ScalePitchClasses = _scaleHighlightEnabled
            ? MusicScales.PitchClasses(_activeKeyIndex, scale)
            : null;
        UpdateStatus();
        StatusSelection.Text = MusicScales.KeyNames[_activeKeyIndex] + " " + scale.Name + ": "
            + MusicScales.NoteNames(_activeKeyIndex, scale)
            + (_scaleHighlightEnabled ? ". Highlight on." : ". Highlight off.");
    }

    // ---- Settings, autosave, recent files -----------------------------------

    /// <summary>Every undo-stack change (edit, undo, redo) bumps the
    /// edit version the autosave timer compares against, then refreshes
    /// the menus/title as before.</summary>
    private void OnUndoStackChanged()
    {
        _editVersion++;
        UpdateMenuState();
    }

    private bool _settingsSaveWarned;

    /// <summary>Saves the settings file. Best-effort: preferences must
    /// never take the app down, so a failure doesn't throw — but it is
    /// no longer silent either: the first failure in a session tells
    /// the user their preferences aren't persisting.</summary>
    private void SaveSettings()
    {
        try { _settings.Save(AppSettings.DefaultDirectory); }
        catch
        {
            if (!_settingsSaveWarned)
            {
                _settingsSaveWarned = true;
                ShowTransientMessage("Could not save preferences — changes this session won't be kept.");
            }
        }
    }

    private void PersistZoom()
    {
        _settings.ZoomFactor = _zoomFactor;
        SaveSettings();
    }

    /// <summary>Applies a stored theme name to the whole app
    /// (Tools > Settings… also previews it live while picking).</summary>
    private void ApplyTheme(string theme)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = SettingsDialog.ThemeVariantFor(theme);
    }

    /// <summary>Records a file the user opened or saved: it becomes
    /// the most recent file, and the one "Reopen the last file on
    /// startup" reopens.</summary>
    private void RecordOpenedFile(string path)
    {
        _settings.AddRecentFile(path);
        _settings.LastFilePath = path;
        SaveSettings();
        RefreshRecentFilesMenu();
    }

    /// <summary>The autosave cadence runs only while autosave is on;
    /// turning it off in Settings stops the timer outright.</summary>
    private void ApplyAutosaveTimerState()
    {
        if (_settings.AutosaveEnabled) _autosaveTimer.Start();
        else _autosaveTimer.Stop();
    }

    /// <summary>Autosave tick (every 2 s): refresh the recovery copy,
    /// but only when the song is dirty and actually changed since the
    /// last write. The user's own file is never touched.</summary>
    private bool _autosaveInFlight;

    private void AutosaveTick()
    {
        if (_autosaveInFlight) return;
        if (!AutosaveStore.ShouldWrite(_settings.AutosaveEnabled, _editor.IsDirty, _editVersion, _autosavedVersion))
            return;
        // Serialize a snapshot on a background thread:
        // the whole-song XML write used to run on the UI thread every
        // 2 s while dirty. The capture is taken here (UI thread); the
        // write itself is off-thread, one at a time. The capture is a
        // SongSnapshot, not a Song.Clone: on the largest real song
        // (Metropolis, ~29,500 notes) a full clone cost 161–174 ms of
        // UI-thread time every tick, while the flat snapshot capture
        // costs 27–69 ms. The snapshot holds
        // the same field-for-field state the undo system already
        // relies on; the background task materializes the Song.
        var snapshot = KordTab.Models.SongSnapshot.Capture(_song);
        string? path = _currentFilePath;
        long version = _editVersion;
        // Stamp the write with the store's current generation:
        // if the song is saved, closed or
        // replaced while this write is in flight, the intervening
        // Clear() bumps the generation and the store discards this
        // write instead of resurrecting a recovery that is already
        // dealt with.
        long generation = _autosave.BeginWrite();
        _autosaveInFlight = true;
        _ = Task.Run(() =>
        {
            bool ok;
            try
            {
                ok = _autosave.Write(snapshot.BuildSong(), path, generation);
            }
            catch
            {
                // A failed recovery write (disk full, folder locked, …)
                // must never take the app down; the next tick retries.
                ok = false;
            }
            Dispatcher.UIThread.Post(() =>
            {
                _autosaveInFlight = false;
                // Only mark this version saved when the write actually
                // landed, its generation is still current (no Clear()
                // superseded it — LoadSong resets _editVersion, so the
                // version check alone could alias the NEW song's
                // version counter) and nothing newer was edited while
                // the write ran; otherwise the next tick writes the
                // newer state.
                if (ok && _autosave.IsCurrent(generation) && _editVersion == version)
                    _autosavedVersion = version;
            });
        });
    }

    /// <summary>Rebuilds File > Open Recent from the settings: one
    /// item per recent file (name shown, full path as tooltip), or a
    /// single disabled placeholder when the list is empty.</summary>
    private void RefreshRecentFilesMenu()
    {
        OpenRecentMenuItem.Items.Clear();
        if (_settings.RecentFiles.Count == 0)
        {
            OpenRecentMenuItem.Items.Add(new MenuItem { Header = "(No recent files)", IsEnabled = false });
            return;
        }
        foreach (var path in _settings.RecentFiles)
        {
            var item = new MenuItem { Header = Path.GetFileName(path) };
            ToolTip.SetTip(item, path);
            var captured = path;
            item.Click += async (_, _) => await OpenRecentAsync(captured);
            OpenRecentMenuItem.Items.Add(item);
        }
    }

    /// <summary>File > Open Recent: opens the file like File > Open.
    /// A file that no longer opens (moved, deleted, corrupt) shows the
    /// usual error and is pruned from the list.</summary>
    private async Task OpenRecentAsync(string path)
    {
        try
        {
            var song = TabFileFormats.Open(path);
            LoadSong(song, path);
            RecordOpenedFile(path);
            StatusSelection.Text = "Opened " + Path.GetFileName(path) + "." + MidiImportNoteSuffix(path);
        }
        catch (Exception ex)
        {
            _settings.RecentFiles.Remove(path);
            SaveSettings();
            RefreshRecentFilesMenu();
            await ShowMessageDialogAsync("Could not open file",
                "Failed to open " + Path.GetFileName(path) + ":\n\n" + ex.Message);
        }
    }

    /// <summary>Tools > Settings…: the theme (already previewed live
    /// by the dialog), the autosave toggle and the reopen-last-file
    /// toggle. Turning autosave off stops the timer; turning it on
    /// resumes it. (A recovery copy already on disk is left alone —
    /// it is still cleared by the usual save / discard / replace
    /// lifecycle.)</summary>
    private async Task ShowSettingsAsync()
    {
        var result = await SettingsDialog.ShowAsync(this, _settings.AutosaveEnabled,
            _settings.Theme, _settings.ReopenLastFile, AppSettings.DefaultDirectory,
            _settings.SoundFontPath, SoundFontLocator.AutoDetect(),
            (_midiOut as FluidSynthOut)?.LoadedFontPath);
        if (result == null) return;
        _settings.AutosaveEnabled = result.AutosaveEnabled;
        _settings.Theme = result.Theme;
        _settings.ReopenLastFile = result.ReopenLastFile;
        _settings.SoundFontPath = result.SoundFontPath;
        SaveSettings();
        // A running built-in synth applies the new font at the
        // next Play (its safe point — never mid-stream); a stopped
        // one uses it at its next start.
        if (_midiOut is FluidSynthOut synthOut)
            synthOut.SetSoundFont(SoundFontLocator.Resolve(_settings.SoundFontPath));
        ApplyAutosaveTimerState();
        ApplyTheme(result.Theme);
        ShowTransientMessage("Settings saved.");
    }

    /// <summary>Startup check (from Loaded). A recovery copy, when one
    /// exists, takes precedence over everything: it is offered even if
    /// autosave is off now, since the copy was written while it was
    /// on. Recovering loads the song against its original path, marked
    /// dirty; the autosave timer then refreshes the copy as usual.
    /// Dismissing the prompt (window close) keeps the copy, asks again
    /// next launch, and leaves the demo song alone. Only with no
    /// recovery — or after the user discards it — does the rest of
    /// startup apply: a file named on the command line first, then
    /// "Reopen the last file on startup". A recovery copy that is
    /// recovered or kept therefore also holds off a double-clicked
    /// file, because loading that file would clear the copy; the
    /// status bar says the file was not opened.</summary>
    private async Task CheckRecoveryAsync()
    {
        var info = _autosave.ReadInfo();
        if (info != null)
        {
            var song = _autosave.LoadSong();
            if (song == null)
            {
                // A recovery copy exists but could not be read (locked
                // file, transient I/O error, one parser hiccup). It
                // may be the only copy of unsaved work, so it is never
                // deleted without the user saying so: Keep leaves it
                // in place to be offered again at the next launch;
                // Discard deletes a copy that will never read, so a
                // permanently corrupt autosave cannot re-prompt on
                // every launch and suppress reopen-last forever.
                var unreadable = await ShowUnreadableRecoveryPromptAsync();
                if (unreadable == RecoveryPromptResult.Discard)
                {
                    _autosave.Clear(); // fall through to the rest of startup
                }
                else
                {
                    NoteStartupFileHeldOff();
                    return; // kept for next launch; startup ends here
                }
            }
            else
            {
                var result = await ShowRecoveryPromptAsync(info);
                if (result == RecoveryPromptResult.Recover)
                {
                    LoadSong(song, info.OriginalPath);
                    _editor.MarkDirty();
                    _editVersion++; // make the next autosave tick refresh the copy for this session
                    UpdateTitle();
                    UpdateMenuState();
                    StatusSelection.Text = "Recovered the autosaved song — it has unsaved changes."
                        + StartupFileHeldOffSuffix();
                    return;
                }
                if (result == RecoveryPromptResult.Dismissed)
                {
                    NoteStartupFileHeldOff();
                    return; // copy kept for next launch; startup ends here
                }
                _autosave.Clear(); // Discard: fall through to the rest of startup
            }
        }
        await OpenStartupFileAsync();
    }

    /// <summary>What a kept or recovered autosave copy costs a file
    /// named on the command line, said out loud rather than leaving
    /// the user wondering where their double-click went.</summary>
    private string StartupFileHeldOffSuffix()
        => _startupFile == null ? ""
            : " " + Path.GetFileName(_startupFile.Path)
              + " was not opened — open it again once this song is dealt with.";

    private void NoteStartupFileHeldOff()
    {
        if (_startupFile != null)
            StatusSelection.Text = Path.GetFileName(_startupFile.Path)
                + " was not opened while a recovery copy is pending — open it again once that is dealt with.";
    }

    /// <summary>The file named on the command line: it opens exactly
    /// like File > Open — any format KordTab reads, recorded in the
    /// recent files — and it takes precedence over the demo song and
    /// "Reopen the last file on startup". A file that is missing,
    /// unreadable or not a tab format gets a clear error and the demo
    /// song stays, never a crash and never a silent substitution.
    /// With no file named, startup is what it always was.</summary>
    private async Task OpenStartupFileAsync()
    {
        if (_startupFile == null)
        {
            ReopenLastFile();
            return;
        }
        var path = _startupFile.Path;
        try
        {
            var song = TabFileFormats.Open(path);
            LoadSong(song, path);
            RecordOpenedFile(path);
            StatusSelection.Text = "Opened " + Path.GetFileName(path) + "."
                + MidiImportNoteSuffix(path)
                + (_startupFile.IgnoredCount == 0 ? ""
                    : $" KordTab edits one song at a time, so the other {_startupFile.IgnoredCount} file(s) named were not opened.");
        }
        catch (Exception ex)
        {
            StatusSelection.Text = "Could not open " + Path.GetFileName(path) + ".";
            await ShowMessageDialogAsync("Could not open file",
                "Failed to open " + path + ":\n\n" + ex.Message);
        }
    }

    /// <summary>"Reopen the last file on startup" (Tools > Settings…):
    /// when the option is on and the last opened/saved file still
    /// exists, it opens instead of the demo song. A missing file is
    /// pruned and startup continues normally; an unreadable one also
    /// just starts normally (no error dialog before the user has done
    /// anything).</summary>
    private void ReopenLastFile()
    {
        if (!_settings.ReopenLastFile || _settings.LastFilePath is not string path) return;
        if (!File.Exists(path))
        {
            _settings.LastFilePath = null;
            _settings.RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            SaveSettings();
            RefreshRecentFilesMenu();
            return;
        }
        try
        {
            var song = TabFileFormats.Open(path);
            LoadSong(song, path);
            StatusSelection.Text = "Reopened " + Path.GetFileName(path) + "." + MidiImportNoteSuffix(path);
        }
        catch
        {
            // Unreadable: start with the demo song, but say so — the
            // user should know their last file didn't come back.
            StatusSelection.Text = "Could not reopen " + Path.GetFileName(path) + " — starting with a new song.";
        }
    }

    private enum RecoveryPromptResult { Recover, Discard, Dismissed }

    private Task<RecoveryPromptResult> ShowRecoveryPromptAsync(RecoveryInfo info)
    {
        var tcs = new TaskCompletionSource<RecoveryPromptResult>();
        var name = info.OriginalPath == null ? "Untitled" : Path.GetFileName(info.OriginalPath);
        var when = info.SavedAt.ToLocalTime().ToString("g");
        var dialog = new Window
        {
            Title = "KordTab Editor",
            Width = 420,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = "KordTab has an autosaved recovery copy of a song that was not saved.\n\n"
                             + "Song: " + name + "\nAutosaved: " + when + "\n\n"
                             + "Recover it? Discarding deletes the recovery copy.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 0, 16, 12),
                        Children =
                        {
                            new Button { Content = "Recover", IsDefault = true },
                            new Button { Content = "Discard" },
                        },
                    },
                },
            },
        };
        var grid = (Avalonia.Controls.Grid)dialog.Content!;
        var buttons = (StackPanel)grid.Children[1];
        Grid.SetRow(buttons, 1);
        ((Button)buttons.Children[0]).Click += (_, _) => { tcs.TrySetResult(RecoveryPromptResult.Recover); dialog.Close(); };
        ((Button)buttons.Children[1]).Click += (_, _) => { tcs.TrySetResult(RecoveryPromptResult.Discard); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(RecoveryPromptResult.Dismissed);
        _ = dialog.ShowDialog(this);
        return tcs.Task;
    }

    /// <summary>The unreadable-recovery prompt:
    /// Keep leaves the copy in place for the next launch (the
    /// default); Discard deletes it —
    /// the escape hatch for a copy that will never read, which
    /// otherwise re-prompts forever. Closing the dialog keeps.</summary>
    private Task<RecoveryPromptResult> ShowUnreadableRecoveryPromptAsync()
    {
        var tcs = new TaskCompletionSource<RecoveryPromptResult>();
        var dialog = new Window
        {
            Title = "Recovery copy could not be read",
            Width = 420,
            Height = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = "KordTab found an autosaved recovery copy, but could not read it"
                             + (_autosave.LastLoadError != null ? ":\n\n" + _autosave.LastLoadError : ".")
                             + "\n\nThe copy is at:\n" + _autosave.RecoverySongPath
                             + "\n\nKeep it to be offered again at the next launch, or discard it now.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 0, 16, 12),
                        Children =
                        {
                            new Button { Content = "Keep", IsDefault = true },
                            new Button { Content = "Discard" },
                        },
                    },
                },
            },
        };
        var grid = (Avalonia.Controls.Grid)dialog.Content!;
        var buttons = (StackPanel)grid.Children[1];
        Grid.SetRow(buttons, 1);
        ((Button)buttons.Children[0]).Click += (_, _) => { tcs.TrySetResult(RecoveryPromptResult.Dismissed); dialog.Close(); };
        ((Button)buttons.Children[1]).Click += (_, _) => { tcs.TrySetResult(RecoveryPromptResult.Discard); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(RecoveryPromptResult.Dismissed);
        _ = dialog.ShowDialog(this);
        return tcs.Task;
    }

    // ---- File I/O ---------------------------------------------------------------

    private async Task OpenAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open tab file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Tab files")
                {
                    Patterns = new[] { "*.tg", "*.gp3", "*.gp4", "*.gp5", "*.gp", "*.gpx", "*.ptb", "*.mid", "*.midi" },
                },
                new FilePickerFileType("KordTab files") { Patterns = new[] { "*.tg" } },
                new FilePickerFileType("Guitar Pro files") { Patterns = new[] { "*.gp3", "*.gp4", "*.gp5", "*.gp", "*.gpx" } },
                new FilePickerFileType("PowerTab files") { Patterns = new[] { "*.ptb" } },
                new FilePickerFileType("MIDI files") { Patterns = new[] { "*.mid", "*.midi" } },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } },
            },
        });
        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (path == null)
        {
            await ShowMessageDialogAsync("Open", "Could not get a local path for the selected file.");
            return;
        }
        try
        {
            var song = TabFileFormats.Open(path);
            LoadSong(song, path);
            RecordOpenedFile(path);
            StatusSelection.Text = "Opened " + Path.GetFileName(path) + "." + MidiImportNoteSuffix(path);
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Could not open file",
                "Failed to open " + Path.GetFileName(path) + ":\n\n" + ex.Message);
        }
    }

    /// <summary>Status-line suffix after opening an imported file:
    /// the dropped-note/beat count from the format's import report,
    /// when the import could not place everything. Empty for lossless
    /// imports — an import never loses content without saying so
    /// (MIDI established the pattern; GPIF, PowerTab, binary GP and
    /// .tg report the same way).</summary>
    private static string MidiImportNoteSuffix(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".mid" or ".midi")
        {
            var report = MidiImportFormat.LastReport;
            if (report == null || !report.HasDrops) return "";
            string suffix = $" MIDI import: {report.DroppedNotes} note(s) could not be placed on any string and were omitted";
            if (report.DroppedByTrack.Count > 0)
                suffix += " (" + string.Join(", ", report.DroppedByTrack.Select(t => $"{t.Track}: {t.Dropped}")) + ")";
            return suffix + ".";
        }
        var dropReport = ext switch
        {
            ".gp" or ".gpx" => GuitarProXFormat.LastReport,
            ".ptb" => PowerTabFormat.LastReport,
            ".gp3" or ".gp4" or ".gp5" => GuitarProReader.LastReport,
            ".tg" => KtFileFormat.LastReport,
            _ => null,
        };
        if (dropReport == null || !dropReport.HasDrops) return "";
        return " " + DropReportText(dropReport);
    }

    /// <summary>Renders an <see cref="ImportDropReport"/> as a
    /// status-line sentence: what was omitted, per category, with the
    /// per-track breakdown when the report carries one.</summary>
    private static string DropReportText(ImportDropReport report)
    {
        var parts = new List<string>();
        if (report.DroppedNotes > 0) parts.Add($"{report.DroppedNotes} note(s) could not be placed and were omitted");
        if (report.DroppedBeats > 0) parts.Add($"{report.DroppedBeats} beat(s) could not be imported");
        if (report.DiscardedMixChanges > 0) parts.Add($"{report.DiscardedMixChanges} mix change(s) carried more than a tempo and were not applied");
        if (report.ClampedFrets > 0) parts.Add($"{report.ClampedFrets} negative fret value(s) were clamped to 0");
        string text = "Import: " + string.Join("; ", parts);
        if (report.DroppedByTrack.Count > 0)
            text += " (" + string.Join(", ", report.DroppedByTrack.Select(t => $"{t.Track}: {t.Dropped}")) + ")";
        return text + ".";
    }

    private async Task OpenUrlAsync()
    {
        var result = await FormDialog.ShowAsync(this, "Open URL",
            new FormField { Key = "url", Label = "URL of a tab file (.tg, .gp3/.gp4/.gp5, .gp/.gpx, .ptb, .mid/.midi)",
                TextValue = "https://" });
        if (result == null) return;
        var url = ((string)result["url"]).Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            await ShowMessageDialogAsync("Open URL",
                "That is not an http(s) URL:\n\n" + url);
            return;
        }
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (extension is not (".tg" or ".gp3" or ".gp4" or ".gp5" or ".gp" or ".gpx" or ".ptb" or ".mid" or ".midi"))
        {
            await ShowMessageDialogAsync("Open URL",
                "The URL does not end in a supported tab file type.\n\nSupported: .tg, .gp3, .gp4, .gp5, .gp, .gpx, .ptb, .mid, .midi.");
            return;
        }
        string tempPath = Path.Combine(Path.GetTempPath(),
            "kordtab-url-" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            // Stream the download with a hard size cap:
            // a tab file is at most a few MB; an unbounded
            // GetByteArrayAsync would buffer whatever a server sends.
            const long MaxDownloadBytes = 64 * 1024 * 1024;
            using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long declared && declared > MaxDownloadBytes)
                throw new InvalidOperationException(
                    $"That file is {declared / (1024 * 1024)} MB — the download limit is {MaxDownloadBytes / (1024 * 1024)} MB.");
            await using (var source = await response.Content.ReadAsStreamAsync())
            await using (var dest = File.Create(tempPath))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes)
                        throw new InvalidOperationException(
                            $"That download exceeded the {MaxDownloadBytes / (1024 * 1024)} MB limit.");
                    await dest.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            var song = TabFileFormats.Open(tempPath);
            // Untitled: the download lives in the temp folder, so it is
            // not kept as the song's file — Save asks where to put it.
            LoadSong(song, null);
            StatusSelection.Text = "Opened " + Path.GetFileName(uri.AbsolutePath) + " from URL." + MidiImportNoteSuffix(tempPath);
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Open URL",
                "Could not download " + url + ":\n\n" + ex.Message);
        }
        finally
        {
            try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Imports another file's tracks into the current song
 /// (File > Import): the current song is kept and
    /// the imported tracks are appended, in one undo step.</summary>
    private async Task ImportAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import tracks from file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Tab files")
                {
                    Patterns = new[] { "*.tg", "*.gp3", "*.gp4", "*.gp5", "*.gp", "*.gpx", "*.ptb", "*.mid", "*.midi" },
                },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } },
            },
        });
        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (path == null)
        {
            await ShowMessageDialogAsync("Import", "Could not get a local path for the selected file.");
            return;
        }
        try
        {
            var imported = TabFileFormats.Open(path);
            int added = _editor.ImportTracks(imported);
            if (added <= 0)
            {
                StatusSelection.Text = "Nothing to import — “" + Path.GetFileName(path) + "” has no tracks.";
                return;
            }
            RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
            StatusSelection.Text = $"Imported {added} track(s) from {Path.GetFileName(path)}." + MidiImportNoteSuffix(path);
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Could not import file",
                "Failed to import " + Path.GetFileName(path) + ":\n\n" + ex.Message);
        }
    }

    /// <summary>How a save attempt ended. The close flow needs more
    /// than the dirty flag: a lossy Guitar Pro save deliberately
    /// leaves the song dirty (the file does not hold everything), so
    /// "still dirty after Save" used to read as "save cancelled" and
    /// the window could never close except via Discard or Save-As.
    /// SavedWithLosses is a completed save the
    /// user confirmed at the lossy prompt.</summary>
    private enum SaveOutcome { SavedClean, SavedWithLosses, Cancelled, Failed }

    private async Task<SaveOutcome> SaveAsync()
    {
        // Ctrl+S saves straight back to the current file when it is a
        // format we can write (.tg or Guitar Pro); otherwise Save As.
        var ext = Path.GetExtension(_currentFilePath ?? "").ToLowerInvariant();
        if (_currentFilePath == null || ext is not (".tg" or ".gp3" or ".gp4" or ".gp5"))
        {
            return await SaveAsAsync();
        }
        return await SaveToPathAsync(_currentFilePath);
    }

    private async Task<SaveOutcome> SaveAsAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return SaveOutcome.Failed;
        // TabFileFormats.Save dispatches on the returned path's extension,
        // so whichever type the picker produces is saved in that format.
        // (Avalonia's save picker does not report which filter was picked,
        // so the suggested name keeps the current file's extension —
        // see SuggestedSaveName — and the user can adjust it in the dialog.)
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save song as",
            SuggestedFileName = SuggestedSaveName(),
            DefaultExtension = "tg",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("KordTab files") { Patterns = new[] { "*.tg" } },
                new FilePickerFileType("Guitar Pro 3 files") { Patterns = new[] { "*.gp3" } },
                new FilePickerFileType("Guitar Pro 4 files") { Patterns = new[] { "*.gp4" } },
                new FilePickerFileType("Guitar Pro 5 files") { Patterns = new[] { "*.gp5" } },
            },
        });
        if (file == null) return SaveOutcome.Cancelled;
        var path = file.TryGetLocalPath();
        if (path == null)
        {
            await ShowMessageDialogAsync("Save", "Could not get a local path for the selected file.");
            return SaveOutcome.Failed;
        }
        return await SaveToPathAsync(path);
    }

    private async Task<SaveOutcome> SaveToPathAsync(string path)
    {
        // Guitar Pro saves can be lossy (see GuitarProExport's header):
        // work out what THIS song would lose in the target format and
        // warn before writing. A lossy save also does not mark the
        // song clean afterwards — the file on disk does not hold
        // everything the editor does, and the dirty flag + autosave
        // copy keep protecting the full song.
        var ext = Path.GetExtension(path).ToLowerInvariant();
        int gpVersion = ext switch { ".gp3" => 3, ".gp4" => 4, ".gp5" => 5, _ => 0 };
        var losses = gpVersion > 0 ? GuitarProExport.AnalyzeLosses(_song, gpVersion) : new List<string>();
        if (losses.Count > 0)
        {
            var proceed = await ShowLossySavePromptAsync(path, gpVersion, losses);
            if (!proceed)
            {
                StatusSelection.Text = "Save cancelled — " + Path.GetFileName(path) + " was not written.";
                return SaveOutcome.Cancelled;
            }
        }
        try
        {
            TabFileFormats.Save(_song, path);
            _currentFilePath = path;
            if (losses.Count == 0)
            {
                _editor.MarkSaved();
                // The song is saved in full: the recovery copy has
                // done its job.
                _autosave.Clear();
                _autosavedVersion = _editVersion;
            }
            RecordOpenedFile(path);
            UpdateTitle();
            UpdateStatus();
            StatusSelection.Text = losses.Count == 0
                ? "Saved " + Path.GetFileName(path) + "."
                : "Saved " + Path.GetFileName(path) + " with losses: " + string.Join("; ", losses)
                    + ". The song still has unsaved changes (the full song is not in that file).";
            return losses.Count == 0 ? SaveOutcome.SavedClean : SaveOutcome.SavedWithLosses;
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Could not save file",
                "Failed to save " + Path.GetFileName(path) + ":\n\n" + ex.Message);
            return SaveOutcome.Failed;
        }
    }

    /// <summary>Pre-save warning for a lossy Guitar Pro save: lists
    /// what the target format can't hold for this song; Save Anyway
    /// proceeds, anything else cancels.</summary>
    private Task<bool> ShowLossySavePromptAsync(string path, int gpVersion, List<string> losses)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "KordTab Editor",
            Width = 460,
            Height = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = "Saving as Guitar Pro " + gpVersion + " (" + Path.GetFileName(path) + ") will lose:\n\n• "
                            + string.Join("\n• ", losses)
                            + "\n\nThe file will be written, but the song in the editor keeps its unsaved-changes state, since the full song is not in that file.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 0, 16, 12),
                        Children =
                        {
                            new Button { Content = "Save Anyway", IsDefault = true },
                            new Button { Content = "Cancel", IsCancel = true },
                        },
                    },
                },
            },
        };
        var grid = (Avalonia.Controls.Grid)dialog.Content!;
        var buttons = (StackPanel)grid.Children[1];
        Grid.SetRow(buttons, 1);
        ((Button)buttons.Children[0]).Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        ((Button)buttons.Children[1]).Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(false);
        _ = dialog.ShowDialog(this);
        return tcs.Task;
    }

    // ---- MIDI / PDF export --------------------------------------------------------

    private async Task ExportMidiAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export MIDI",
            SuggestedFileName = Path.ChangeExtension(SuggestedSaveName(), ".mid"),
            DefaultExtension = "mid",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Standard MIDI files") { Patterns = new[] { "*.mid", "*.midi" } },
            },
        });
        if (file == null) return;
        var path = file.TryGetLocalPath();
        if (path == null)
        {
            await ShowMessageDialogAsync("Export MIDI", "Could not get a local path for the selected file.");
            return;
        }
        try
        {
            SongToMidi.ToMidiFile(_song).Write(path);
            StatusSelection.Text = "Exported MIDI to " + Path.GetFileName(path) + "."
                + (SongToMidi.LastRenderOmittedNotes > 0
                    ? $" {SongToMidi.LastRenderOmittedNotes} note(s) had no computable pitch and were omitted."
                    : "");
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Could not export MIDI",
                "Failed to export " + Path.GetFileName(path) + ":\n\n" + ex.Message);
        }
    }

    private async Task ExportPdfAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;
        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export PDF",
            SuggestedFileName = Path.ChangeExtension(SuggestedSaveName(), ".pdf"),
            DefaultExtension = "pdf",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("PDF files") { Patterns = new[] { "*.pdf" } },
            },
        });
        if (file == null) return;
        var path = file.TryGetLocalPath();
        if (path == null)
        {
            await ShowMessageDialogAsync("Export PDF", "Could not get a local path for the selected file.");
            return;
        }
        try
        {
            // Atomic like every other user file:
            // render to a GUID temp next to the target, then move
            // over it — a crash mid-render leaves the previous PDF
            // (or nothing) rather than a truncated file, and the
            // replaced file keeps its permissions.
            string tempPath = AtomicFile.TempPathFor(path);
            try
            {
                using (var stream = File.Create(tempPath))
                    PdfExport.Write(_song, stream);
                AtomicFile.PreserveMode(path, tempPath);
                AtomicFile.Commit(tempPath, path);
            }
            catch
            {
                AtomicFile.TryDelete(tempPath);
                throw;
            }
            StatusSelection.Text = "Exported PDF to " + Path.GetFileName(path) + ".";
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Could not export PDF",
                "Failed to export " + Path.GetFileName(path) + ":\n\n" + ex.Message);
        }
    }

    // ---- About / dialogs ----------------------------------------------------

    private void ShowAbout()
    {
        // The version comes from the assembly (KordTab.csproj), so the
        // dialog can never drift from the build it is running in.
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.10.0";

        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        // The application icon, loaded from the embedded Avalonia
        // resources the same way the palette icons are (IconAssets).
        // If it ever fails to load the dialog simply opens without it.
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://KordTab/Assets/AppIcon.png"));
            panel.Children.Add(new Image
            {
                Source = new Bitmap(stream),
                Width = 96,
                Height = 96,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            });
        }
        catch
        {
            // No icon: the text below still says everything.
        }

        TextBlock Centered(string text, double fontSize = 14, bool bold = false) => new()
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = bold ? FontWeight.Bold : FontWeight.Normal,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        panel.Children.Add(Centered("KordTab Editor", 22, bold: true));
        panel.Children.Add(Centered($"Version {version}"));
        panel.Children.Add(Centered("Copyright © 2026 Andrew Kordula"));
        panel.Children.Add(Centered(
            "A multitrack guitar tab editor for Windows and Linux, " +
            "with standard notation alongside the tab and guitar, bass and " +
            "drum tracks. It plays back over MIDI 1.0 and MIDI 2.0 (UMP), " +
            "opens TuxGuitar (.tg), Guitar Pro, PowerTab and MIDI files, " +
            "and exports MIDI and PDF. Built with Avalonia and C#."));
        panel.Children.Add(Centered(
            "Free software, licensed under the GNU Lesser General Public " +
            "License, version 2.1 (LGPL-2.1)."));
        panel.Children.Add(Centered(
            "Credits: the palette icons derive from TuxGuitar's Symbolic " +
            "skin, and some parts of KordTab are adapted from TuxGuitar, " +
            "© the TuxGuitar contributors and licensed under the same " +
            "LGPL-2.1 terms."));

        var close = new Button
        {
            Content = "Close",
            IsDefault = true,
            IsCancel = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
        };
        panel.Children.Add(close);

        var dialog = new Window
        {
            Title = "About KordTab Editor",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
        };
        close.Click += (_, _) => dialog.Close();
        dialog.ShowDialog(this);
    }

    private async Task ShowMessageDialogAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                    new Button
                    {
                        Content = "OK",
                        IsDefault = true,
                        IsCancel = true,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 0, 16, 12),
                    },
                },
            },
        };
        var grid = (Avalonia.Controls.Grid)dialog.Content!;
        var button = (Button)grid.Children[1];
        button.Click += (_, _) => dialog.Close();
        Grid.SetRow(button, 1);
        await dialog.ShowDialog(this);
    }

    private enum SavePromptResult { Save, DontSave, Cancel }

    private Task<SavePromptResult> ShowSavePromptAsync()
    {
        var tcs = new TaskCompletionSource<SavePromptResult>();
        var dialog = new Window
        {
            Title = "KordTab Editor",
            Width = 420,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Avalonia.Controls.Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = "Do you want to save changes to this song?",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Avalonia.Thickness(16),
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 0, 16, 12),
                        Children =
                        {
                            new Button { Content = "Save", IsDefault = true },
                            new Button { Content = "Don't Save" },
                            new Button { Content = "Cancel", IsCancel = true },
                        },
                    },
                },
            },
        };
        var grid = (Avalonia.Controls.Grid)dialog.Content!;
        var buttons = (StackPanel)grid.Children[1];
        Grid.SetRow(buttons, 1);
        ((Button)buttons.Children[0]).Click += (_, _) => { tcs.TrySetResult(SavePromptResult.Save); dialog.Close(); };
        ((Button)buttons.Children[1]).Click += (_, _) => { tcs.TrySetResult(SavePromptResult.DontSave); dialog.Close(); };
        ((Button)buttons.Children[2]).Click += (_, _) => { tcs.TrySetResult(SavePromptResult.Cancel); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(SavePromptResult.Cancel);
        _ = dialog.ShowDialog(this);
        return tcs.Task;
    }

    // ---- Status bar ---------------------------------------------------------

    private void UpdateStatus()
    {
        var fileName = _currentFilePath == null ? "Untitled (demo song)" : Path.GetFileName(_currentFilePath);
        var track = TabStaff.CurrentTrack;
        var trackName = track == null ? "no track" : track.Name;
        var trackNumber = TabStaff.SelectedTrackIndex + 1;
        var measureInfo = TabStaff.MeasureCount == 0
            ? "no measures"
            : TabStaff.SelectedMeasureNumber > 0
                ? $"Measure {TabStaff.SelectedMeasureNumber}/{TabStaff.MeasureCount}"
                : $"{TabStaff.MeasureCount} measure(s)";
        var pending = _pendingFretDigit is int d ? $"  ·  Fret {d}… (waiting for 2nd digit)"
            : _pendingDrumDigit is int pd ? $"  ·  Pitch {pd}… (waiting for 2nd digit)" : "";
        var loop = LoopRangeText();
        // The file name lives in the window title now; repeating it here
        // let long track names push the MIDI and selection fields off
        // the bar. The track field trims with an ellipsis (MaxWidth in
        // the XAML) and keeps the full text in its tooltip.
        StatusTrack.Text = $"Track {trackNumber} “{trackName}”";
        ToolTip.SetTip(StatusTrack, $"{fileName}  ·  Track {trackNumber} “{trackName}”");
        StatusMeasure.Text = measureInfo + (loop.Length > 0 ? $"  ·  {loop}" : "");
        StatusBeat.Text = TabStaff.BeatPositionDisplay;
        StatusTempo.Text = TabStaff.TempoDisplay;
        StatusTimeSig.Content = TabStaff.TimeSignatureDisplay;
        StatusKeySig.Text = TabStaff.KeySignatureDisplay;
        // The active scale highlight gets its own persistent field,
        // refreshed here alongside the key signature, so it survives
        // selection changes and undo/redo refreshes (the confirmation
        // written to StatusSelection is transient — the next refresh
        // overwrites it, which is why the Scale dialog used to look
        // like it did nothing). The name is the catalogue's own,
        // verbatim — key name plus the chosen scale's Name, never an
        // assumed "Major": a minor selection reads "Scale: E Minor
        // Scale". Hidden entirely while no highlight is active.
        if (_activeScaleIndex >= 0 && _activeScaleIndex < MusicScales.Scales.Length
            && _activeKeyIndex >= 0 && _activeKeyIndex < MusicScales.KeyNames.Length)
        {
            StatusScale.Text = "Scale: " + MusicScales.KeyNames[_activeKeyIndex]
                + " " + MusicScales.Scales[_activeScaleIndex].Name;
            StatusScale.IsVisible = true;
        }
        else
        {
            StatusScale.Text = "";
            StatusScale.IsVisible = false;
        }
        // MIDI output used by playback (kept after stopping, so the user can
        // still see it); "MIDI: —" until playback has run once.
        StatusMidi.Text = _lastMidiOutputLabel ?? "MIDI: —";
        // The active voice is shown only when it is voice 2 (voice 1 is
        // the default); the Edit menu checkmarks always show it too.
        // Transient messages no longer touch this field — they have
        // their own toast over the canvas (ShowTransientMessage).
        StatusSelection.Text = TabStaff.SelectionDescription + pending
            + (_activeVoice == 1 ? "  ·  Voice 2" : "");
        TempoToolbarText.Text = _tempoOverride != null
            ? $"{_tempoOverride} BPM (override)"
            : TabStaff.TempoDisplay;
    }

    // ---- Transient status messages ------------------------------------------
    // AfterEdit's message ("Copied beat…", "Duration change would
    // overflow…") used to overwrite StatusSelection.Text in the status
    // bar's far corner. It now appears as a toast over the bottom of
    // the canvas, near where the user is looking, and the selection
    // readout is never displaced. The timer hides the toast again.
    private readonly DispatcherTimer _transientMessageTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    private void ShowTransientMessage(string message)
    {
        TransientToastText.Text = message;
        TransientToast.IsVisible = true;
        _transientMessageTimer.Stop();
        _transientMessageTimer.Start();
    }

    private void ClearTransientMessage()
    {
        _transientMessageTimer.Stop();
        TransientToast.IsVisible = false;
    }

    private void ClearPendingFretDigit()
    {
        _pendingFretTimer.Stop();
        _pendingFretDigit = null;
        _pendingFretBeat = null;
        UpdateStatus();
    }

    private void ClearPendingDrumDigit()
    {
        _pendingDrumDigit = null;
        _pendingDrumBeat = null;
        _pendingDrumNote = null;
    }

    /// <summary>The shared two-digit window expired: both pendings die
    /// together (one timer serves fret and drum entry, so one entry's
    /// window is the other's).</summary>
    private void ExpirePendingDigits()
    {
        ClearPendingDrumDigit();
        ClearPendingFretDigit();
    }

    // ---- Keyboard editing ---------------------------------------------------

    /// <summary>Applies a drum pitch on a drum track (the digit-key entry
    /// for percussion): if a drum note is selected, its pitch changes to
    /// <paramref name="drumPitch"/> (and its string moves to that drum's
    /// preferred string); otherwise a drum note is added to the selected
    /// beat, re-timing the beat to the caret's duration first, exactly as
    /// ApplyFret does for guitar notes. The note's Value is the GM drum
    /// pitch, so playback and MIDI export are correct. Returns the note
    /// that was added or re-pitched (null when nothing was applied) —
    /// the two-digit entry re-pitches that note when the second digit
    /// lands.</summary>
    private Note? ApplyDrum(int drumPitch)
    {
        var sel = CaptureSelection();
        Note? affected = null;
        if (TabStaff.SelectedNote != null)
        {
            var selected = TabStaff.SelectedNote;
            if (_editor.SetDrumNotePitch(sel.Track, sel.Measure, sel.Beat, selected.String, drumPitch))
                affected = selected;
        }
        else if (TabStaff.SelectedBeat != null)
        {
            // Re-time + add as one undo step; a rejected re-time
            // aborts the add (same as ApplyFret).
            var beatDuration = TabStaff.SelectedBeat.Voices[0].Duration;
            bool retimeNeeded = TabStaff.SelectedDurationValue != beatDuration.Value
                || Palettes.Dotted != beatDuration.Dotted
                || Palettes.DoubleDotted != beatDuration.DoubleDotted;
            bool applied = _editor.Undo.DoCompound(_song, "Add drum note", () =>
            {
                if (retimeNeeded && !_editor.SetBeatDuration(sel.Track, sel.Measure, sel.Beat,
                        TabStaff.SelectedDurationValue, Palettes.Dotted, Palettes.DoubleDotted,
                        beatDuration.Division.Enters, beatDuration.Division.Times))
                    return false;
                affected = _editor.AddDrumNoteToBeat(sel.Track, sel.Measure, sel.Beat, drumPitch,
                    TabStaff.SelectedVelocity, _activeVoice);
                return affected != null;
            });
            if (!applied)
            {
                if (retimeNeeded)
                    ShowTransientMessage("Duration change would overflow the measure.");
                return affected;
            }
        }
        RecordRepeat(RepeatKind.Drum, drumPitch, false, "", "drum " + DrumMap.Name(drumPitch));
        AfterEdit(sel);
        return affected;
    }

    /// <summary>One digit key on a drum track (see the two-digit entry
    /// notes at the pending fields). The first digit enters its mapped
    /// piece provisionally and is remembered; a second digit on the
    /// same beat within the window replaces that note's pitch with the
    /// two-digit number — any value 1-99, mapped or not. The pair
    /// "00" is not a storable pitch, so there the
    /// second digit starts a fresh entry instead (the fresh-start
    /// rule, as on the fret path).</summary>
    private void HandleDrumDigit(int digit)
    {
        int? pending = _pendingDrumDigit;
        bool sameBeat = pending.HasValue
            && _pendingDrumBeat == TabStaff.SelectedBeat
            && BeatContainsNote(_pendingDrumBeat, _pendingDrumNote);
        if (sameBeat)
        {
            int combined = pending!.Value * 10 + digit;
            var note = _pendingDrumNote!;
            _pendingFretTimer.Stop();
            ClearPendingDrumDigit();
            if (combined >= 1)
            {
                ReplacePendingDrumNote(note, combined);
                return;
            }
            // combined == 0 ("00"): fall through — this digit starts a
            // fresh provisional entry below.
        }
        int drumPitch = DrumMap.PitchForDigit(digit);
        if (drumPitch <= 0) return;
        var added = ApplyDrum(drumPitch);
        if (added != null)
        {
            _pendingDrumDigit = digit;
            _pendingDrumBeat = TabStaff.SelectedBeat;
            _pendingDrumNote = added;
            _pendingFretTimer.Stop();
            _pendingFretTimer.Start();
        }
    }

    /// <summary>Second digit of a drum entry: re-pitches the provisional
    /// note to the typed two-digit pitch. A mapped pitch moves the note
    /// to that drum's preferred string; an unmapped pitch (tab display
    /// only — no notation, no sound) moves it to the caret's current
    /// string, the map having no preferred string for it.</summary>
    private void ReplacePendingDrumNote(Note note, int pitch)
    {
        var sel = CaptureSelection();
        if (DrumMap.IsMapped(pitch))
            _editor.SetDrumNotePitch(sel.Track, sel.Measure, sel.Beat, note.String, pitch);
        else
            _editor.SetDrumNotePitch(sel.Track, sel.Measure, sel.Beat, note.String, pitch,
                TabStaff.SelectedString);
        RecordRepeat(RepeatKind.Drum, pitch, false, "", "drum " + DrumMap.Name(pitch));
        AfterEdit(sel);
    }

    private static bool BeatContainsNote(Beat? beat, Note? note)
    {
        if (beat == null || note == null) return false;
        foreach (var voice in beat.Voices)
            foreach (var n in voice.Notes)
                if (n == note) return true;
        return false;
    }

    /// <summary>Drum picker (d on a drum track): choose any GM drum pitch
    /// by name and put it on the selected beat. The digit keys cover the
    /// ten most common pieces; this covers the rest.</summary>
    private async Task PickDrumAsync()
    {
        if (TabStaff.SelectedBeat == null) return;
        var track = _song.Tracks[TabStaff.SelectedTrackIndex];
        if (!track.IsPercussion())
        {
            StatusSelection.Text = "Drum picker is only available on a drum track.";
            return;
        }
        var options = DrumMap.PickerOptions();
        var result = await FormDialog.ShowAsync(this, "Drum",
            new FormField { Key = "drum", Label = "Drum piece", Kind = FormFieldKind.Choice,
                Options = options, ChoiceIndex = 1 });
        if (result == null) return;
        ApplyDrum(DrumMap.PitchForPickerIndex((int)result["drum"]));
    }

    /// <summary>Score-staff edition from the staff view: a click on the
    /// score staff created or deleted a note at the clicked pitch.
    /// Creation follows the typed-fret path (ApplyFret): the beat is
    /// re-timed to the palette duration first when they differ, and the
    /// note takes the caret velocity, in the voice the click resolved
    /// to.</summary>
    private void OnScoreNoteEdit(object? sender, TabStaffView.ScoreNoteEditEventArgs e)
    {
        int track = TabStaff.SelectedTrackIndex;
        if (e.IsDelete)
        {
            if (_editor.RemoveNoteFromBeat(track, e.MeasureIndex, e.BeatIndex, e.StringNumber))
                AfterEdit((track, e.MeasureIndex, e.BeatIndex, e.StringNumber));
            return;
        }
        var beat = _song.Tracks[track].Measures[e.MeasureIndex].Beats[e.BeatIndex];
        var beatDuration = beat.Voices[e.VoiceIndex].Duration;
        // Re-time + add as one undo step; a rejected re-time aborts
        // the add (same as ApplyFret).
        bool retimeNeeded = TabStaff.SelectedDurationValue != beatDuration.Value
            || Palettes.Dotted != beatDuration.Dotted
            || Palettes.DoubleDotted != beatDuration.DoubleDotted;
        bool applied = _editor.Undo.DoCompound(_song, "Add note", () =>
        {
            if (retimeNeeded && !_editor.SetBeatDuration(track, e.MeasureIndex, e.BeatIndex,
                    TabStaff.SelectedDurationValue, Palettes.Dotted, Palettes.DoubleDotted,
                    beatDuration.Division.Enters, beatDuration.Division.Times))
                return false;
            return _editor.AddNoteToBeat(track, e.MeasureIndex, e.BeatIndex, e.StringNumber, e.Fret,
                TabStaff.SelectedVelocity, e.VoiceIndex) != null;
        });
        if (!applied)
        {
            if (retimeNeeded)
                ShowTransientMessage("Duration change would overflow the measure.");
            return;
        }
        AfterEdit((track, e.MeasureIndex, e.BeatIndex, e.StringNumber));
    }

    private void ApplyFret(int fret)
    {
        var sel = CaptureSelection();
        if (TabStaff.SelectedNote != null)
            _editor.SetNoteFret(sel.Track, sel.Measure, sel.Beat, TabStaff.SelectedNote.String, fret);
        else if (TabStaff.SelectedBeat != null)
        {
 // the reference: a typed note takes the
            // CARET's duration, not the beat's. When the palette duration
            // differs from the beat's (e.g. the user picked a shorter
            // duration before typing), re-time the beat first — split/fill
            // or absorb, exactly as a duration change does — so a rest
            // beat typed on is re-timed instead of keeping its old length.
            // Re-time + add are ONE undo step, and a rejected re-time
            // aborts the add instead of silently placing the note at
            // the old duration.
            var beatDuration = TabStaff.SelectedBeat.Voices[0].Duration;
            bool retimeNeeded = TabStaff.SelectedDurationValue != beatDuration.Value
                || Palettes.Dotted != beatDuration.Dotted
                || Palettes.DoubleDotted != beatDuration.DoubleDotted;
            bool applied = _editor.Undo.DoCompound(_song, "Add note", () =>
            {
                if (retimeNeeded && !_editor.SetBeatDuration(sel.Track, sel.Measure, sel.Beat,
                        TabStaff.SelectedDurationValue, Palettes.Dotted, Palettes.DoubleDotted,
                        beatDuration.Division.Enters, beatDuration.Division.Times))
                    return false;
                return _editor.AddNoteToBeat(sel.Track, sel.Measure, sel.Beat, TabStaff.SelectedString, fret,
                    TabStaff.SelectedVelocity, _activeVoice) != null;
            });
            if (!applied)
            {
                if (retimeNeeded)
                    ShowTransientMessage("Duration change would overflow the measure.");
                return;
            }
        }
        RecordRepeat(RepeatKind.Fret, fret, false, "", "fret " + fret);
        AfterEdit(sel);
    }

    private void DeleteSelected()
    {
 // removes the note on the
        // caret string, over the whole selected beat range when a
 // multi-beat selection is active. Backspace is unbound.
        // A rest beat is removed whole and reappears at the end of its
        // measure, the following beats shifting earlier.
        var positions = TabStaff.SelectedBeatPositions;
        if (positions.Count == 0) return;
        // Remember the first selected position: after a rest is deleted,
        // the beat now at that index is the one that shifted into its
        // place (or the rest re-added at the end, when the deleted rest
        // was the last beat), so the caret stays at the same spot instead
        // of clearing.
        var first = positions[0];
        _editor.DeleteNotesOrRests(TabStaff.SelectedTrackIndex, positions, TabStaff.SelectedString);
        TabStaff.ReselectBeat(first.Measure, first.Beat, TabStaff.SelectedString);
        AfterEdit(CaptureSelection());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.O:
                    _ = OpenAsync();
                    e.Handled = true;
                    return;
                case Key.N:
                    NewSong();
                    e.Handled = true;
                    return;
                case Key.S:
                    // Ctrl+Shift+S toggles the current track's solo;
                    // plain Ctrl+S saves.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0) ToggleTrackSolo();
                    else _ = SaveAsync();
                    e.Handled = true;
                    return;
                case Key.Z:
                    // Ctrl+Shift+Z is the other common Redo shortcut.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0) Redo();
                    else Undo();
                    e.Handled = true;
                    return;
                case Key.Y:
                    Redo();
                    e.Handled = true;
                    return;
                case Key.C:
                    // Ctrl+Shift+C clones the current track; plain
                    // Ctrl+C copies the selected beat(s).
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0) CloneTrack();
                    else CopyBeat();
                    e.Handled = true;
                    return;
                case Key.X:
                    // Ctrl+Shift+X opens the mixer (Track Controls);
                    // plain Ctrl+X cuts the selected beat(s).
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0) ShowTrackControls();
                    else CutBeat();
                    e.Handled = true;
                    return;
                case Key.V:
                    PasteBeat();
                    e.Handled = true;
                    return;
                case Key.A:
                    SelectAllBeats();
                    e.Handled = true;
                    return;
                case Key.Delete:
                    // Ctrl+Shift+Del removes the current track.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        RemoveTrack();
                        e.Handled = true;
                        return;
                    }
 // Ctrl+Del = Clean Beat:
                    // removes every note from the selected beat(s), the
                    // beat itself stays.
                    CleanSelectedBeats();
                    e.Handled = true;
                    return;
                case Key.R:
 // Ctrl+R = Repeat: copies
                    // the selection, moves past it and pastes it.
                    RepeatSelection();
                    e.Handled = true;
                    return;
                case Key.D1:
                    SetActiveVoice(0);
                    e.Handled = true;
                    return;
                case Key.D2:
                    SetActiveVoice(1);
                    e.Handled = true;
                    return;
                case Key.OemPlus:
                case Key.Add:
                    // Ctrl+Plus: zoom in (the View menu shows the gesture).
                    ZoomStep(1);
                    e.Handled = true;
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    ZoomStep(-1);
                    e.Handled = true;
                    return;
                case Key.D0:
                case Key.NumPad0:
                    // Ctrl+0: back to the default zoom.
                    ResetZoom();
                    e.Handled = true;
                    return;
                // ---- Track menu shortcuts --------------------------------
                case Key.Home:
                    // Ctrl+Home: first track.
                    GoToTrack(0);
                    e.Handled = true;
                    return;
                case Key.End:
                    // Ctrl+End: last track.
                    GoToTrack(_song.Tracks.Count - 1);
                    e.Handled = true;
                    return;
                case Key.PageUp:
                    // Ctrl+PageUp: previous track.
                    GoToTrack(TabStaff.SelectedTrackIndex - 1);
                    e.Handled = true;
                    return;
                case Key.PageDown:
                    // Ctrl+PageDown: next track.
                    GoToTrack(TabStaff.SelectedTrackIndex + 1);
                    e.Handled = true;
                    return;
                case Key.T:
                    // Ctrl+Shift+T: add track. (Plain Ctrl+T keeps
                    // falling through to the plain-key switch below.)
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        AddTrack();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.D:
                    // Ctrl+Shift+D: add drum track.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        AddDrumTrack();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.M:
                    // Ctrl+Shift+M: toggle the current track's mute.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        ToggleTrackMute();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.L:
                    // Ctrl+Shift+L: track lyrics.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        _ = TrackLyricsAsync();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.P:
                    // Ctrl+Shift+P: track properties.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        _ = TrackPropertiesAsync();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.Up:
                    // Ctrl+Shift+Up: move the current track up. (Plain
                    // Ctrl+Up is the Beat > Voice gesture and keeps
                    // falling through, as before.)
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        MoveTrackUp();
                        e.Handled = true;
                        return;
                    }
                    break;
                case Key.Down:
                    // Ctrl+Shift+Down: move the current track down.
                    if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    {
                        MoveTrackDown();
                        e.Handled = true;
                        return;
                    }
                    break;
            }
        }

        // Space toggles playback (Play/Stop). The track selector
        // handles Space itself when it has focus (opens the dropdown), so
        // this only fires when the staff or window has focus.
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            TogglePlayback();
            e.Handled = true;
            return;
        }

        // Plain digit keys 0-9 set the fret of the selected note (or add one).
        // Two-digit entry: the first digit applies immediately (so
        // single-digit entry stays instant) and is remembered for the
        // shared 2 s window (PendingDigitWindowMs); a second digit
        // within that window replaces it with the combined fret (1 then
        // 2 -> 12). Frets are clamped to 0-24. Drum tracks use the same
        // window for two-digit pitch entry (HandleDrumDigit).
        if (e.KeyModifiers == KeyModifiers.None)
        {
            var digit = e.Key switch
            {
                Key.D0 or Key.NumPad0 => 0,
                Key.D1 or Key.NumPad1 => 1,
                Key.D2 or Key.NumPad2 => 2,
                Key.D3 or Key.NumPad3 => 3,
                Key.D4 or Key.NumPad4 => 4,
                Key.D5 or Key.NumPad5 => 5,
                Key.D6 or Key.NumPad6 => 6,
                Key.D7 or Key.NumPad7 => 7,
                Key.D8 or Key.NumPad8 => 8,
                Key.D9 or Key.NumPad9 => 9,
                _ => -1,
            };
            if (digit >= 0)
            {
                // On a drum track a digit starts a drum pitch, not a
                // fret: the digit's mapped piece (1 = kick, 2 = snare,
                // 3 = closed hi-hat, 4 = open hi-hat, 5 = crash, 6 =
                // ride, 7 = high tom, 8 = low tom, 9 = high floor tom,
                // 0 = low floor tom) goes in provisionally, and a second
                // digit within the window replaces it with the raw
                // two-digit pitch (4 then 5 is pitch 45, not an open
                // hat plus a crash).
                if (_song.Tracks[TabStaff.SelectedTrackIndex].IsPercussion())
                {
                    HandleDrumDigit(digit);
                    UpdateStatus();
                    e.Handled = true;
                    return;
                }
                // Combine only when the pending digit was entered on this
 // very beat and string (rule); a caret move in
                // between means this digit starts a fresh fret.
                int? pending = _pendingFretDigit;
                bool samePosition = pending.HasValue
                    && _pendingFretBeat == TabStaff.SelectedBeat
                    && _pendingFretString == TabStaff.SelectedString;
                if (samePosition)
                {
                    int first = pending!.Value;
                    _pendingFretTimer.Stop();
                    _pendingFretDigit = null;
                    _pendingFretBeat = null;
 // the reference: if the combined fret exceeds the track's
                    // MaxFret, the second digit alone is the fret.
                    int combined = first * 10 + digit;
                    int maxFret = _song.Tracks[TabStaff.SelectedTrackIndex].MaxFret;
                    ApplyFret(combined <= maxFret ? combined : digit);
                }
                else
                {
                    ApplyFret(digit);
                    _pendingFretDigit = digit;
                    _pendingFretBeat = TabStaff.SelectedBeat;
                    _pendingFretString = TabStaff.SelectedString;
                    _pendingFretTimer.Stop();
                    _pendingFretTimer.Start();
                }
                UpdateStatus();
                e.Handled = true;
                return;
            }
        }

        // Alt+letter is a menu mnemonic (Alt+B opens the Beat menu) — the
        // menu handles it, so the plain-key shortcuts below must not fire
 // when Alt is held. Alt+Left/Right navigate markers.
        if ((e.KeyModifiers & KeyModifiers.Alt) != 0)
        {
            if (e.Key == Key.Left) { GoToMarker(-1); e.Handled = true; }
            else if (e.Key == Key.Right) { GoToMarker(1); e.Handled = true; }
            return;
        }

        switch (e.Key)
        {
            case Key.Delete:
 // Del only — Backspace is unbound.
                DeleteSelected();
                e.Handled = true;
                break;
            case Key.Insert:
                // Ins inserts a rest beat of the caret duration at the
 // caret.
                InsertRestAtCaret();
                e.Handled = true;
                break;
            case Key.Left:
                if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                    TabStaff.ExtendSelection(-1);
                else
                    TabStaff.MoveSelection(-1, 0);
                e.Handled = true;
                break;
            case Key.Right:
                if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                {
                    TabStaff.ExtendSelection(1);
                    e.Handled = true;
                    break;
                }
 // if the caret cannot move right
                // (it is on the last beat of the song), a new measure is
                // added and the caret moves onto its first rest beat, so the
                // user can immediately type a note there. The new measure is
                // rest-filled by InsertMeasureAt (autoCompleteSilences).
                if (!TabStaff.MoveSelection(1, 0))
                {
                    int last = _song.MeasureHeaders.Count - 1;
                    int inserted = _editor.InsertMeasureAfter(last);
                    if (inserted >= 0)
                    {
                        RefreshAfterStructureChange(TabStaff.SelectedTrackIndex);
                        TabStaff.ReselectBeat(inserted, 0, TabStaff.SelectedString);
                        StatusSelection.Text = $"Added measure {inserted + 1}.";
                    }
                }
                e.Handled = true;
                break;
            case Key.Up:
                TabStaff.MoveSelection(0, -1); // string 1 is the top line
                e.Handled = true;
                break;
            case Key.Down:
                TabStaff.MoveSelection(0, 1);
                e.Handled = true;
                break;
            case Key.OemPlus:
            case Key.Add:
 // + halves the duration.
                IncrementDuration();
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
 // - doubles the duration.
                DecrementDuration();
                e.Handled = true;
                break;
            case Key.Multiply:
 // * toggles the dotted flag.
                ToggleDotted();
                e.Handled = true;
                break;
            case Key.Divide:
            case Key.OemQuestion:
 // / cycles the division type.
                // OemQuestion is the main-keyboard / key (Divide is the
                // numpad one).
                CycleDivision();
                e.Handled = true;
                break;
            case Key.L:
                // l toggles the tie on the selected beat.
                ToggleTie();
                e.Handled = true;
                break;
            case Key.A:
                // a opens the chord dialog.
                _ = EditChordAsync();
                e.Handled = true;
                break;
            case Key.T:
                // t inserts text on the beat.
                _ = InsertTextAsync();
                e.Handled = true;
                break;
            case Key.B:
                // b opens the bend dialog.
                _ = BendDialogAsync();
                e.Handled = true;
                break;
            case Key.G:
                // g opens the grace-note dialog.
                _ = GraceDialogAsync();
                e.Handled = true;
                break;
            case Key.X:
                // x toggles dead note.
                ToggleNoteEffect("DeadNote");
                e.Handled = true;
                break;
            case Key.F:
                // f toggles fade-in.
                ToggleNoteEffect("FadeIn");
                e.Handled = true;
                break;
            case Key.O:
                // o toggles ghost note.
                ToggleNoteEffect("GhostNote");
                e.Handled = true;
                break;
            case Key.H:
                // h toggles hammer-on / pull-off.
                ToggleNoteEffect("Hammer");
                e.Handled = true;
                break;
            case Key.P:
                // p toggles palm mute.
                ToggleNoteEffect("PalmMute");
                e.Handled = true;
                break;
            case Key.S:
                // s toggles slide.
                ToggleNoteEffect("Slide");
                e.Handled = true;
                break;
            case Key.V:
                // v toggles vibrato.
                ToggleNoteEffect("Vibrato");
                e.Handled = true;
                break;
            case Key.E:
                // e toggles the alternative enharmonic spelling.
                ToggleEnharmonic();
                e.Handled = true;
                break;
            case Key.D:
                // d opens the drum picker on a drum track (any GM drum
                // pitch by name); the digit keys cover the ten most common
                // pieces directly.
                _ = PickDrumAsync();
                e.Handled = true;
                break;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closingConfirmed)
        {
            // The dirty-close prompt was answered (saved, or discarded
            // on purpose): the recovery copy goes with the song.
            _autosave.Clear();
            StopPlayback();
            DisposeMidiOut();
            return;
        }
        if (!_editor.IsDirty)
        {
            _autosave.Clear();
            StopPlayback();
            DisposeMidiOut();
            return;
        }
        // Unsaved changes: ask, and close programmatically once decided.
        e.Cancel = true;
        _ = HandleDirtyCloseAsync();
    }

    private async Task HandleDirtyCloseAsync()
    {
        var result = await ShowSavePromptAsync();
        if (result == SavePromptResult.Cancel) return;
        if (result == SavePromptResult.Save)
        {
            var outcome = await SaveAsync();
            // Only a cancelled or failed save aborts the close. A
            // completed save — including a lossy Guitar Pro save the
            // user confirmed, which deliberately leaves the song
            // marked dirty — lets the close proceed.
            if (outcome is SaveOutcome.Cancelled or SaveOutcome.Failed) return;
        }
        _closingConfirmed = true;
        Close();
    }
}
