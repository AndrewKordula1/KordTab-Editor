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

// KordTab Editor — mixer view.
//
// A self-contained mixer panel: one row per track with volume / pan
// sliders, mute / solo checkboxes and an instrument (GM program)
// picker, plus an effects section below the rows holding the
// selected track's chorus / reverb / phaser / tremolo sliders.
// (The effect sliders used to sit in every row; at six sliders per
// row the panel grew far too wide, so they moved to a section that
// follows the row selection.)
// It is a thin view over Models/MixerChannel — it writes straight through
// to the track's Channel / Track, so .tg save/load picks the values up.
//
// UI style (per the user's clarification): plain Avalonia Fluent2
// controls, no custom styling. Only the music engraving canvas is
// white/black like the reference; the chrome stays Fluent2.

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KordTab.Editing;
using KordTab.Models;

namespace KordTab.Views;

/// <summary>
/// Mixer panel (shown in a dialog titled "Mixer" from Tools &gt; Mixer
/// or Track &gt; Mixer...). Set <see cref="Song"/> to
/// (re)build the rows; <see cref="MixerChanged"/> fires on any edit.
/// Set <see cref="Editor"/> to route edits through the undo stack:
/// discrete changes (mute/solo/program, keyboard slider steps) record
/// one undo step each, and a slider drag records a single coalesced
/// step when the pointer is released. Without an editor the view writes
/// straight through, as before. Clicking a track row selects it; the
/// effects section below the rows edits that track's channel effects.
/// Set <see cref="SelectedTrackIndex"/> before <see cref="Song"/> to
/// choose which track is selected when the panel opens.
/// </summary>
public class MixerView : UserControl
{
    private Song? _song;
    private SongEditor? _editor;
    private bool _updating;
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly System.Collections.Generic.List<Border> _rowBorders = new();

    // The effects section below the rows: a heading naming the
    // selected track and its four channel-effect sliders. The sliders
    // are built once and re-pointed at the selected track whenever
    // the selection changes.
    private readonly StackPanel _effectsSection;
    private readonly TextBlock _effectsHeading = new() { FontWeight = FontWeight.Bold };
    private readonly Slider _chorusSlider;
    private readonly Slider _reverbSlider;
    private readonly Slider _phaserSlider;
    private readonly Slider _tremoloSlider;
    private int _selectedTrackIndex = -1;
    private MixerChannel? _selectedChannel;

    // Subtle neutral highlight for the selected row — reads as a
    // Fluent list selection in both light and dark themes.
    private static readonly IBrush SelectedRowBrush =
        new SolidColorBrush(Color.FromArgb(0x2E, 0x88, 0x88, 0x88));

    // Slider-drag coalescing: one undo step per gesture, not per tick.
    private Song? _gestureBefore;
    private string? _gestureLabel;
    private bool _gestureActive;
    private bool _gestureChanged;

    /// <summary>Raised after any mixer edit (volume, pan, effects, mute, solo, program).</summary>
    public event EventHandler? MixerChanged;

    /// <summary>When set, edits go through this editor's undo stack.</summary>
    public SongEditor? Editor
    {
        get => _editor;
        set => _editor = value;
    }

    /// <summary>The track whose channel effects the section below the
    /// rows edits. The host sets this before <see cref="Song"/> to open
    /// the mixer on its current track; when unset (-1) or out of
    /// range, the first track is selected.</summary>
    public int SelectedTrackIndex
    {
        get => _selectedTrackIndex;
        set => _selectedTrackIndex = value;
    }

    public MixerView()
    {
        // The standard dialog margin lives inside the view, so the
        // host window can size straight to the view's content.
        // Horizontal scrolling stays enabled as a narrow-screen
        // fallback instead of clipping.
        _chorusSlider = BuildEffectSlider("Change chorus",
            (channel, v) => channel.Chorus = v,
            (trackIndex, v) => _editor!.SetMixerChorus(trackIndex, v));
        _reverbSlider = BuildEffectSlider("Change reverb",
            (channel, v) => channel.Reverb = v,
            (trackIndex, v) => _editor!.SetMixerReverb(trackIndex, v));
        _phaserSlider = BuildEffectSlider("Change phaser",
            (channel, v) => channel.Phaser = v,
            (trackIndex, v) => _editor!.SetMixerPhaser(trackIndex, v));
        _tremoloSlider = BuildEffectSlider("Change tremolo",
            (channel, v) => channel.Tremolo = v,
            (trackIndex, v) => _editor!.SetMixerTremolo(trackIndex, v));

        var effectsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(EffectsColumnWidths),
            ColumnSpacing = 8,
        };
        AddEffectGroup(effectsGrid, 0, "Chorus", _chorusSlider);
        AddEffectGroup(effectsGrid, 3, "Reverb", _reverbSlider);
        AddEffectGroup(effectsGrid, 6, "Phaser", _phaserSlider);
        AddEffectGroup(effectsGrid, 9, "Tremolo", _tremoloSlider);

        _effectsSection = new StackPanel
        {
            Spacing = DialogLayout.LabelGap,
            IsVisible = false,
            Children = { _effectsHeading, effectsGrid },
        };

        var panel = new StackPanel
        {
            Spacing = DialogLayout.GroupGap,
            Children = { _rows, _effectsSection },
        };
        var scroll = new ScrollViewer
        {
            Content = panel,
            Margin = DialogLayout.PanelMargin,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Content = scroll;
    }

    public Song? Song
    {
        get => _song;
        set { _song = value; Refresh(); }
    }

    /// <summary>Rebuilds the rows from the current song.</summary>
    public void Refresh()
    {
        _updating = true;
        try
        {
            _rows.Children.Clear();
            _rowBorders.Clear();
            if (_song == null)
            {
                _selectedChannel = null;
                _effectsSection.IsVisible = false;
                _rows.Children.Add(new TextBlock { Text = "No song loaded." });
                return;
            }
            var channels = Mixer.GetChannels(_song);
            if (_selectedTrackIndex < 0 || _selectedTrackIndex >= channels.Count)
                _selectedTrackIndex = channels.Count > 0 ? 0 : -1;
            for (int i = 0; i < channels.Count; i++)
                _rows.Children.Add(BuildRow(channels[i], i));
            UpdateRowSelectionVisuals();
            UpdateEffectsSection();
        }
        finally { _updating = false; }
    }

    private int TrackIndexOf(MixerChannel mixerChannel)
        => _song == null ? -1 : _song.Tracks.IndexOf(mixerChannel.Track);

    /// <summary>Starts coalescing a slider drag: snapshots the song so
    /// the release can commit one undo step for the whole gesture.</summary>
    private void BeginGesture(string label)
    {
        if (_editor == null) return;
        _gestureBefore = _editor.BeginCoalescedEdit();
        _gestureLabel = label;
        _gestureActive = true;
        _gestureChanged = false;
    }

    /// <summary>Ends a slider drag: commits one undo step when the value moved.</summary>
    private void EndGesture()
    {
        if (!_gestureActive) return;
        _gestureActive = false;
        if (_gestureChanged && _editor != null && _gestureBefore != null && _gestureLabel != null)
            _editor.EndCoalescedEdit(_gestureBefore, _gestureLabel);
        _gestureBefore = null;
        _gestureLabel = null;
        _gestureChanged = false;
    }

    /// <summary>Selects the track the effects section edits and
    /// re-points the section at it.</summary>
    private void SelectTrack(int index)
    {
        if (_song == null || index < 0 || index >= _song.Tracks.Count) return;
        _selectedTrackIndex = index;
        UpdateRowSelectionVisuals();
        UpdateEffectsSection();
    }

    private void UpdateRowSelectionVisuals()
    {
        for (int i = 0; i < _rowBorders.Count; i++)
            _rowBorders[i].Background = i == _selectedTrackIndex ? SelectedRowBrush : Brushes.Transparent;
    }

    /// <summary>Points the effects section at the selected track: the
    /// heading names it and the sliders take its stored values.
    /// Channel effects (GM CC 93/91/95/92) are stored on the channel,
    /// round-tripped through .tg, and already emitted by the
    /// playback/MIDI render — percussion tracks included, the render
    /// emits the effect CCs on the drum channel as well.</summary>
    private void UpdateEffectsSection()
    {
        _selectedChannel = _song != null && _selectedTrackIndex >= 0
            ? Mixer.GetChannel(_song, _selectedTrackIndex)
            : null;
        if (_selectedChannel == null)
        {
            _effectsSection.IsVisible = false;
            return;
        }
        _effectsSection.IsVisible = true;
        _effectsHeading.Text = $"Effects — {_selectedChannel.Name}";
        _updating = true;
        try
        {
            _chorusSlider.Value = _selectedChannel.Chorus;
            _reverbSlider.Value = _selectedChannel.Reverb;
            _phaserSlider.Value = _selectedChannel.Phaser;
            _tremoloSlider.Value = _selectedChannel.Tremolo;
        }
        finally { _updating = false; }
    }

    // The four effect groups share one grid: label / slider / value,
    // in the same order the sliders had when they lived in the rows.
    private const string EffectsColumnWidths =
        "Auto,110,36,Auto,110,36,Auto,110,36,Auto,110,36";

    /// <summary>Builds one of the effects section's 0-127 sliders,
    /// wired exactly like the row sliders: a drag writes through
    /// directly to the selected track's channel and coalesces into
    /// one undo step on release, a discrete step goes through the
    /// editor, and without an editor it writes through. The write
    /// targets are resolved at event time, so the one set of sliders
    /// serves whichever track is selected.</summary>
    private Slider BuildEffectSlider(string undoLabel,
        Action<MixerChannel, int> writeDirect, Func<int, int, bool> writeViaEditor)
    {
        var slider = new Slider { Minimum = 0, Maximum = 127, Value = 0, Width = 110 };
        var value = new TextBlock
        {
            Text = "0",
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The readout travels with its slider so AddEffectGroup can
        // assemble the label / slider / value triple.
        slider.Tag = value;
        slider.PointerPressed += (_, _) => BeginGesture(undoLabel);
        slider.PointerReleased += (_, _) => EndGesture();
        slider.PointerCaptureLost += (_, _) => EndGesture();
        slider.ValueChanged += (_, _) =>
        {
            value.Text = ((int)slider.Value).ToString();
            if (_updating) return;
            int v = (int)slider.Value;
            if (_gestureActive)
            {
                if (_selectedChannel != null)
                {
                    writeDirect(_selectedChannel, v);
                    _gestureChanged = true;
                }
            }
            else if (_editor != null)
            {
                writeViaEditor(_selectedTrackIndex, v);
            }
            else if (_selectedChannel != null)
            {
                writeDirect(_selectedChannel, v);
            }
            MixerChanged?.Invoke(this, EventArgs.Empty);
        };
        return slider;
    }

    private void AddEffectGroup(Grid grid, int labelColumn, string label, Slider slider)
    {
        // The slider's value readout is the TextBlock BuildEffectSlider
        // created with it, carried on the slider's Tag.
        var value = (TextBlock)slider.Tag!;
        var labelBlock = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(labelBlock, labelColumn);
        Grid.SetColumn(slider, labelColumn + 1);
        Grid.SetColumn(value, labelColumn + 2);
        grid.Children.Add(labelBlock);
        grid.Children.Add(slider);
        grid.Children.Add(value);
    }

    // Every row is built on the same column definitions, so the
    // name / Vol / Pan / value / Mute / Solo / Instrument columns
    // line up exactly across tracks (the old per-row horizontal
    // StackPanels could drift, and gave Vol a wider slider than Pan).
    private const string RowColumnWidths =
        "140,Auto,110,36,Auto,110,36,Auto,Auto,Auto,Auto";

    private Control BuildRow(MixerChannel mixerChannel, int trackIndex)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(RowColumnWidths),
            ColumnSpacing = 8,
        };
        void Add(Control control, int column)
        {
            Grid.SetColumn(control, column);
            row.Children.Add(control);
        }

        Add(new TextBlock
        {
            Text = mixerChannel.Name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        }, 0);

        var volume = new Slider { Minimum = 0, Maximum = 127, Value = mixerChannel.Volume, Width = 110 };
        var volumeValue = new TextBlock
        {
            Text = ((int)volume.Value).ToString(),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        volume.PointerPressed += (_, _) => BeginGesture("Change volume");
        volume.PointerReleased += (_, _) => EndGesture();
        volume.PointerCaptureLost += (_, _) => EndGesture();
        volume.ValueChanged += (_, _) =>
        {
            volumeValue.Text = ((int)volume.Value).ToString();
            if (_updating) return;
            int value = (int)volume.Value;
            if (_gestureActive)
            {
                mixerChannel.Volume = value;
                _gestureChanged = true;
            }
            else if (_editor != null)
            {
                if (!_editor.SetMixerVolume(TrackIndexOf(mixerChannel), value))
                {
                    // Rejected: put the slider back on the real value
                    // instead of showing a change that never happened.
                    _updating = true;
                    volume.Value = mixerChannel.Volume;
                    volumeValue.Text = mixerChannel.Volume.ToString();
                    _updating = false;
                    return;
                }
            }
            else
            {
                mixerChannel.Volume = value;
            }
            MixerChanged?.Invoke(this, EventArgs.Empty);
        };
        Add(new TextBlock { Text = "Vol", VerticalAlignment = VerticalAlignment.Center }, 1);
        Add(volume, 2);
        Add(volumeValue, 3);

        var pan = new Slider { Minimum = 0, Maximum = 127, Value = mixerChannel.Pan, Width = 110 };
        var panValue = new TextBlock
        {
            Text = ((int)pan.Value).ToString(),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        pan.PointerPressed += (_, _) => BeginGesture("Change pan");
        pan.PointerReleased += (_, _) => EndGesture();
        pan.PointerCaptureLost += (_, _) => EndGesture();
        pan.ValueChanged += (_, _) =>
        {
            panValue.Text = ((int)pan.Value).ToString();
            if (_updating) return;
            int value = (int)pan.Value;
            if (_gestureActive)
            {
                mixerChannel.Pan = value;
                _gestureChanged = true;
            }
            else if (_editor != null)
            {
                if (!_editor.SetMixerPan(TrackIndexOf(mixerChannel), value))
                {
                    _updating = true;
                    pan.Value = mixerChannel.Pan;
                    panValue.Text = mixerChannel.Pan.ToString();
                    _updating = false;
                    return;
                }
            }
            else
            {
                mixerChannel.Pan = value;
            }
            MixerChanged?.Invoke(this, EventArgs.Empty);
        };
        Add(new TextBlock { Text = "Pan", VerticalAlignment = VerticalAlignment.Center }, 4);
        Add(pan, 5);
        Add(panValue, 6);

        var mute = new CheckBox { Content = "Mute", IsChecked = mixerChannel.Mute, VerticalAlignment = VerticalAlignment.Center };
        mute.IsCheckedChanged += (_, _) =>
        {
            if (_updating) return;
            bool on = mute.IsChecked == true;
            if (_editor != null)
            {
                if (!_editor.SetMixerMute(TrackIndexOf(mixerChannel), on))
                {
                    _updating = true;
                    mute.IsChecked = mixerChannel.Mute;
                    _updating = false;
                    return;
                }
            }
            else mixerChannel.Mute = on;
            MixerChanged?.Invoke(this, EventArgs.Empty);
        };
        Add(mute, 7);

        var solo = new CheckBox { Content = "Solo", IsChecked = mixerChannel.Solo, VerticalAlignment = VerticalAlignment.Center };
        solo.IsCheckedChanged += (_, _) =>
        {
            if (_updating) return;
            bool on = solo.IsChecked == true;
            if (_editor != null)
            {
                if (!_editor.SetMixerSolo(TrackIndexOf(mixerChannel), on))
                {
                    _updating = true;
                    solo.IsChecked = mixerChannel.Solo;
                    _updating = false;
                    return;
                }
            }
            else mixerChannel.Solo = on;
            MixerChanged?.Invoke(this, EventArgs.Empty);
        };
        Add(solo, 8);

        Add(new TextBlock { Text = "Instrument", VerticalAlignment = VerticalAlignment.Center }, 9);
        if (mixerChannel.IsPercussion)
        {
            // A drum track has no melodic program: show "Drumkit" (the
            // percussion bank) with no selector, matching
            // TrackPropertiesDialog's Drumkit-checkbox behaviour.
            Add(new TextBlock { Text = "Drumkit", VerticalAlignment = VerticalAlignment.Center }, 10);
        }
        else
        {
            var program = new ComboBox
            {
                ItemsSource = GmPrograms.Names,
                SelectedIndex = mixerChannel.Program,
                Width = 220,
                VerticalAlignment = VerticalAlignment.Center,
            };
            program.SelectionChanged += (_, _) =>
            {
                if (_updating) return;
                if (program.SelectedIndex >= 0)
                {
                    if (_editor != null)
                    {
                        if (!_editor.SetMixerProgram(TrackIndexOf(mixerChannel), program.SelectedIndex))
                        {
                            _updating = true;
                            program.SelectedIndex = mixerChannel.Program;
                            _updating = false;
                            return;
                        }
                    }
                    else mixerChannel.Program = program.SelectedIndex;
                    MixerChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            Add(program, 10);
        }

        // Clicking anywhere on the row — the tunnel phase sees the
        // press before sliders / checkboxes take it — selects the
        // track for the effects section below.
        var border = new Border
        {
            Child = row,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Background = Brushes.Transparent,
        };
        border.AddHandler(InputElement.PointerPressedEvent,
            (_, _) => SelectTrack(trackIndex), RoutingStrategies.Tunnel);
        _rowBorders.Add(border);
        return border;
    }
}
