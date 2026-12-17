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

// KordTab Editor — left tool palettes (the duration / dynamic / effects /
// beat / composition palettes shown beside the tablature). Duration and Dynamic are wired to the
// editor: a duration click sets the selected beat's duration (and the
// duration the next note gets); a dynamic click sets the velocity for the
// next note and for the selected note. Effect toggles set the matching
// bool flag on the selected note's NoteEffect (all of these are plain
// model flags). Object effects (bend, harmonic, grace, trill, tremolo
// picking) need a dialog and are disabled until the editing work lands.

using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using KordTab.Models;

namespace KordTab.Views;

public class ToolPalettes : StackPanel
{
    public event EventHandler<(int Value, bool Dotted, bool DoubleDotted)>? DurationSelected;
    public event EventHandler<int>? DynamicSelected;
    public event EventHandler<(string Name, bool On)>? EffectToggled;
    /// <summary>Raised when an object-effect button (Bend, Harmonic,
    /// Grace, Trill, TremoloBar, TremoloPicking) is clicked; the main
    /// window opens that effect's editor dialog.</summary>
    public event EventHandler<string>? EffectDialogRequested;
    public event EventHandler<bool>? TieToggled;
    /// <summary>Raised when the Beat palette's Insert Beat button is
    /// clicked; the main window runs the same command as
    /// Beat &gt; Insert Beat.</summary>
    public event EventHandler? InsertBeatRequested;
    /// <summary>Raised when a Composition palette button is clicked;
    /// the main window runs the same command as the matching
    /// Composition menu item. The argument is the command name
    /// ("TimeSignature", "Tempo", "KeySignature", "Clef",
    /// "TripletFeel", "Repeat", "Marker", "SongProperties").</summary>
    public event EventHandler<string>? CompositionRequested;
    /// <summary>Raised when a division (tuplet) is chosen from the Beat
    /// palette's division dropdown; the main window runs the same
    /// SetDivision command as the matching Beat &gt; Division Type
    /// (Tuplet) menu item. The argument is the division's (Enters,
    /// Times) pair.</summary>
    public event EventHandler<(int Enters, int Times)>? DivisionSelected;

    /// <summary>The divisions of the Beat &gt; Division Type (Tuplet)
    /// menu, in the menu's order: bare name, (Enters, Times), and the
    /// skin's numbered division-type icon.</summary>
    private static readonly (string Name, int Enters, int Times, string Icon)[] DivisionEntries =
    {
        ("No Division", 1, 1, "division-type-1"),
        ("Triplet", 3, 2, "division-type-3"),
        ("Quintuplet", 5, 4, "division-type-5"),
        ("Sextuplet", 6, 4, "division-type-6"),
        ("Septuplet", 7, 4, "division-type-7"),
        ("Nonuplet", 9, 8, "division-type-9"),
        ("Decuplet", 10, 8, "division-type-10"),
        ("Undecuplet", 11, 8, "division-type-11"),
        ("Dodecuplet", 12, 8, "division-type-12"),
        ("Tridecuplet", 13, 8, "division-type-13"),
    };

    private readonly Dictionary<int, ToggleButton> _durationButtons = new();
    private readonly Dictionary<(int Enters, int Times), MenuItem> _divisionItems = new();
    private DropDownButton? _divisionDropdown;
    private ThemeIcon? _divisionFaceIcon;
    private TextBlock? _divisionFaceLabel;
    private readonly Dictionary<int, ToggleButton> _dynamicButtons = new();
    private readonly Dictionary<string, ToggleButton> _effectButtons = new();
    private readonly Dictionary<string, ToggleButton> _dialogButtons = new();
    private ToggleButton? _dottedButton;
    private ToggleButton? _doubleDottedButton;
    private ToggleButton? _tieButton;
    private ToggleButton? _insertBeatButton;
    private bool _dotted;
    private bool _doubleDotted;

    public bool Dotted => _dotted;
    public bool DoubleDotted => _doubleDotted;

    /// <summary>Sets the dot toggles (from the Beat &gt; Duration menu, which
 /// mirrors Duration menu). Dotted and double-dotted are
 /// mutually exclusive (setting one clears the other).
    /// Does not fire DurationSelected; the caller applies the duration.</summary>
    public void SetDotState(bool dotted, bool doubleDotted)
    {
        _dotted = dotted && !doubleDotted;
        _doubleDotted = doubleDotted;
        if (_dottedButton != null) _dottedButton.IsChecked = _dotted;
        if (_doubleDottedButton != null) _doubleDottedButton.IsChecked = _doubleDotted;
    }

    public ToolPalettes()
    {
        Spacing = 2;
        Margin = new Avalonia.Thickness(4);
        BuildSection("Duration", BuildDuration);
        BuildSection("Dynamic", BuildDynamic);
        BuildSection("Effects", BuildEffects);
        BuildSection("Beat", BuildBeat);
        BuildSection("Composition", BuildComposition);
    }

    private void BuildSection(string title, Action<StackPanel> build)
    {
        Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.Bold,
            FontSize = 11,
            Margin = new Avalonia.Thickness(2, 8, 2, 2),
        });
        var panel = new StackPanel { Spacing = 2 };
        build(panel);
        Children.Add(panel);
    }

    /// <summary>Small square icon button for the palette grids.</summary>
    private ToggleButton MakeIconButton(object content, string tooltip)
    {
        var button = new ToggleButton
        {
            Content = content,
            // Not a tab stop and never takes keyboard focus: the palette
            // mirrors menu commands, and keeping focus on the staff
            // means the ~39 palette buttons stay out of the tab chain
            // and a click doesn't break keyboard note entry.
            Focusable = false,
            Width = 36,
            Height = 36,
            Padding = new Avalonia.Thickness(2),
            Margin = new Avalonia.Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tooltip);
        // A ThemeIcon colours itself from the app's actual theme
        // variant (see PaletteIcons.cs); the one state it cannot see
        // from there is this button's checked state, which puts the
        // glyph on the accent background (the inverted colour).
        if (content is ThemeIcon icon)
        {
            icon.OnAccent = button.IsChecked == true;
            button.PropertyChanged += (_, e) =>
            {
                if (e.Property == ToggleButton.IsCheckedProperty)
                    icon.OnAccent = button.IsChecked == true;
            };
        }
        return button;
    }

    private void BuildDuration(StackPanel panel)
    {
 // duration icons: proper
        // single notes — slanted oval head, stem up on the right, and a
        // curved flag for eighth and shorter.
        var durations = new (string Name, int Value, string Icon)[]
        {
            ("Whole note", Duration.Whole, "1"), ("Half note", Duration.Half, "2"),
            ("Quarter note", Duration.Quarter, "4"), ("Eighth note", Duration.Eighth, "8"),
            ("Sixteenth note", Duration.Sixteenth, "16"), ("Thirty-second note", Duration.ThirtySecond, "32"),
            ("Sixty-fourth note", Duration.SixtyFourth, "64"),
        };
        var grid = new UniformGrid { Columns = 3 };
        foreach (var (name, value, icon) in durations)
        {
            var button = MakeIconButton(new ThemeIcon(icon), name);
            _durationButtons[value] = button;
            button.Click += (_, _) =>
            {
                foreach (var b in _durationButtons.Values) b.IsChecked = false;
                button.IsChecked = true;
                DurationSelected?.Invoke(this, (value, _dotted, _doubleDotted));
            };
            grid.Children.Add(button);
        }
        // Dotted and double-dotted are mutually exclusive toggles (setting
        // one clears the other).
        // The toggle icons are a single dot and two dots.
        _dottedButton = MakeIconButton(new ThemeIcon("dotted"), "Dotted note");
        _dottedButton.Click += (_, _) =>
        {
            _dotted = _dottedButton.IsChecked == true;
            if (_dotted) SetDotState(true, false);
            else SetDotState(false, _doubleDotted);
            if (CurrentDuration is int v) DurationSelected?.Invoke(this, (v, _dotted, _doubleDotted));
        };
        grid.Children.Add(_dottedButton);
        _doubleDottedButton = MakeIconButton(new ThemeIcon("doubledotted"), "Double-dotted note");
        _doubleDottedButton.Click += (_, _) =>
        {
            _doubleDotted = _doubleDottedButton.IsChecked == true;
            if (_doubleDotted) SetDotState(false, true);
            else SetDotState(_dotted, false);
            if (CurrentDuration is int v) DurationSelected?.Invoke(this, (v, _dotted, _doubleDotted));
        };
        grid.Children.Add(_doubleDottedButton);
        panel.Children.Add(grid);
    }

    private int? CurrentDuration
    {
        get
        {
            foreach (var kv in _durationButtons)
                if (kv.Value.IsChecked == true) return kv.Key;
            return null;
        }
    }

    private void BuildDynamic(StackPanel panel)
    {
        var dynamics = new (string Label, string Tooltip, int Velocity)[]
        {
            ("ppp", "Pianississimo (ppp)", Velocities.PianoPianissimo),
            ("pp", "Pianissimo (pp)", Velocities.Pianissimo),
            ("p", "Piano (p)", Velocities.Piano),
            ("mp", "Mezzo-piano (mp)", Velocities.MezzoPiano),
            ("mf", "Mezzo-forte (mf)", Velocities.MezzoForte),
            ("f", "Forte (f)", Velocities.Forte),
            ("ff", "Fortissimo (ff)", Velocities.Fortissimo),
            ("fff", "Forte-fortissimo (fff)", Velocities.ForteFortissimo),
        };
        var grid = new UniformGrid { Columns = 3 };
        foreach (var (label, tooltip, velocity) in dynamics)
        {
            // Traditional bold-italic dynamic marking, sized to the button.
            // A named serif family: in the ambient UI font the italic f
            // reads as t on some platforms (mf/ff rendered "mt"/"ft" on
            // Linux); a serif italic is the traditional dynamic face and
            // is unambiguous everywhere.
            var text = new TextBlock
            {
                Text = label,
                FontFamily = new FontFamily("Georgia, Times New Roman, serif"),
                FontWeight = FontWeight.Bold,
                FontStyle = FontStyle.Italic,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var button = MakeIconButton(text, tooltip);
            _dynamicButtons[velocity] = button;
            button.Click += (_, _) =>
            {
                foreach (var b in _dynamicButtons.Values) b.IsChecked = false;
                button.IsChecked = true;
                DynamicSelected?.Invoke(this, velocity);
            };
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);
    }

    private void BuildEffects(StackPanel panel)
    {
        // Bool flags on NoteEffect toggle directly; the object effects
        // (bend, harmonic, grace, trill, tremolo bar/picking) open their
        // editor dialogs via EffectDialogRequested — their buttons show
        // checked while the selected note carries the effect.
        // Effect icons: one symbolic icon per effect, with the name as a
        // tooltip. Same 36x36 3-column grid as Duration/Dynamic.
        var effects = new (string Tooltip, string Name, string Icon)[]
        {
            ("Hammer-on", "Hammer", "effect_hammer"),
            ("Slide", "Slide", "effect_slide"),
            ("Palm mute", "PalmMute", "effect_palm_mute"),
            ("Vibrato", "Vibrato", "effect_vibrato"),
            ("Staccato", "Staccato", "effect_staccato"),
            ("Let ring", "LetRing", "effect_let_ring"),
            ("Ghost note", "GhostNote", "effect_ghost"),
            ("Accent", "AccentuatedNote", "effect_accentuated"),
            ("Heavy accent", "HeavyAccentuatedNote", "effect_heavy_accentuated"),
            ("Dead note", "DeadNote", "effect_dead"),
            ("Tapping", "Tapping", "effect_tapping"),
            ("Slapping", "Slapping", "effect_slapping"),
            ("Popping", "Popping", "effect_popping"),
            ("Fade in", "FadeIn", "effect_fade_in"),
        };
        var grid = new UniformGrid { Columns = 3 };
        foreach (var (tooltip, name, icon) in effects)
        {
            var button = MakeIconButton(new ThemeIcon(icon), tooltip);
            _effectButtons[name] = button;
            button.Click += (_, _) => EffectToggled?.Invoke(this, (name, button.IsChecked == true));
            grid.Children.Add(button);
        }
        foreach (var (tooltip, name, icon) in new[] { ("Bend", "Bend", "effect_bend"),
            ("Harmonic", "Harmonic", "effect_harmonic"),
            ("Grace note", "Grace", "effect_grace"),
            ("Trill", "Trill", "effect_trill"),
            ("Tremolo bar", "TremoloBar", "effect_tremolo_bar"),
            ("Tremolo picking", "TremoloPicking", "effect_tremolo_picking") })
        {
            var button = MakeIconButton(new ThemeIcon(icon), tooltip);
            _dialogButtons[name] = button;
            button.Click += (_, _) => EffectDialogRequested?.Invoke(this, name);
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);
    }

    private void BuildBeat(StackPanel panel)
    {
 // tied-note icon for Tie;
        // a plus for Insert beat. Same 36x36 3-column grid as the others.
        var grid = new UniformGrid { Columns = 3 };
        _tieButton = MakeIconButton(new ThemeIcon("tiednote"), "Tie the selected note to the next note of the same pitch");
        _tieButton.Click += (_, _) => TieToggled?.Invoke(this, _tieButton.IsChecked == true);
        grid.Children.Add(_tieButton);
        _insertBeatButton = MakeIconButton(new ThemeIcon("list_add"), "Insert beat");
        _insertBeatButton.Click += (_, _) =>
        {
            // A momentary command, not a toggle: never stay checked.
            _insertBeatButton.IsChecked = false;
            InsertBeatRequested?.Invoke(this, EventArgs.Empty);
        };
        grid.Children.Add(_insertBeatButton);
        panel.Children.Add(grid);
        // All the divisions under ONE dropdown button spanning the
        // section's full width. The face shows the
        // current division's icon and name; the flyout lists every
        // division in the Beat > Division Type menu's order as a radio
        // item. SyncFrom keeps the face and the flyout's checked item
        // following the selected beat's division.
        _divisionFaceIcon = new ThemeIcon(DivisionEntries[0].Icon);
        _divisionFaceLabel = new TextBlock
        {
            Text = DivisionEntries[0].Name,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var face = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _divisionFaceIcon, _divisionFaceLabel },
        };
        var flyout = new MenuFlyout();
        foreach (var (name, enters, times, icon) in DivisionEntries)
        {
            var item = new MenuItem
            {
                Header = name,
                Icon = new ThemeIcon(icon),
                ToggleType = MenuItemToggleType.Radio,
            };
            _divisionItems[(enters, times)] = item;
            item.Click += (_, _) => DivisionSelected?.Invoke(this, (enters, times));
            flyout.Items.Add(item);
        }
        _divisionDropdown = new DropDownButton
        {
            Content = face,
            Flyout = flyout,
            // Not a tab stop, like every palette button: a click must
            // not break keyboard note entry on the staff.
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 36,
            Margin = new Avalonia.Thickness(2),
        };
        ToolTip.SetTip(_divisionDropdown, "Division Type");
        panel.Children.Add(_divisionDropdown);
    }

    private void BuildComposition(StackPanel panel)
    {
        // One momentary button per Composition menu item, in the
        // menu's order; each raises CompositionRequested and the main
        // window runs the same handler the menu item runs (no logic
        // lives here). Same 36x36 3-column grid as the other sections.
        var commands = new (string Tooltip, string Name, string Icon)[]
        {
            ("Time Signature", "TimeSignature", "timesignature"),
            ("Tempo", "Tempo", "tempoicon"),
            ("Key Signature", "KeySignature", "keysignature"),
            ("Clef", "Clef", "clef"),
            ("Triplet Feel", "TripletFeel", "tripletfeel"),
            ("Repeat", "Repeat", "openrepeat"),
            ("Marker", "Marker", "marker"),
            ("Song Properties", "SongProperties", "song_properties"),
        };
        var grid = new UniformGrid { Columns = 3 };
        foreach (var (tooltip, name, icon) in commands)
        {
            var button = MakeIconButton(new ThemeIcon(icon), tooltip);
            button.Click += (_, _) =>
            {
                // A momentary command, not a toggle: never stay checked.
                button.IsChecked = false;
                CompositionRequested?.Invoke(this, name);
            };
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);
    }

    /// <summary>Enables/disables the Insert Beat button, mirroring the
    /// Beat &gt; Insert Beat menu item (disabled while playing).</summary>
    public void SetInsertBeatEnabled(bool enabled)
    {
        if (_insertBeatButton != null) _insertBeatButton.IsEnabled = enabled;
    }

    /// <summary>Reflect the editor state in the palettes (active duration /
    /// dynamic, effect toggles of the selected note).</summary>
    public void SyncFrom(TabStaffView view)
    {
        foreach (var kv in _durationButtons)
            kv.Value.IsChecked = kv.Key == view.SelectedDurationValue;
        foreach (var kv in _dynamicButtons)
            kv.Value.IsChecked = kv.Key == view.SelectedVelocity;
        if (_dottedButton != null) _dottedButton.IsChecked = _dotted;
        if (_doubleDottedButton != null) _doubleDottedButton.IsChecked = _doubleDotted;
        var effect = view.SelectedNote?.Effect;
        foreach (var kv in _effectButtons)
        {
            kv.Value.IsChecked = effect != null && EffectFlag(effect, kv.Key);
            kv.Value.IsEnabled = view.SelectedNote != null;
        }
        foreach (var kv in _dialogButtons)
        {
            kv.Value.IsChecked = effect != null && DialogEffectPresent(effect, kv.Key);
            kv.Value.IsEnabled = view.SelectedNote != null;
        }
        if (_tieButton != null)
        {
            _tieButton.IsChecked = view.SelectedNote?.TiedNote == true;
            _tieButton.IsEnabled = view.SelectedNote != null;
        }
        // The division dropdown mirrors the Division Type menu radios:
        // its face (icon + name) and the flyout's checked item both
        // read the selected beat's voice-1 division with the same test
        // the menu radios use, so palette and menu can never disagree.
        var div = view.SelectedBeat?.Voices[0].Duration.Division;
        if (_divisionDropdown != null)
        {
            _divisionDropdown.IsEnabled = view.SelectedBeat != null;
            var current = DivisionEntries[0];
            foreach (var entry in DivisionEntries)
            {
                if (div != null && entry.Enters == div.Enters && entry.Times == div.Times)
                {
                    current = entry;
                    break;
                }
            }
            _divisionFaceIcon?.SetIcon(current.Icon);
            if (_divisionFaceLabel != null) _divisionFaceLabel.Text = current.Name;
            foreach (var kv in _divisionItems)
            {
                kv.Value.IsChecked = div != null
                    && kv.Key.Enters == div.Enters && kv.Key.Times == div.Times;
            }
        }
    }

    private static bool DialogEffectPresent(NoteEffect effect, string name) => name switch
    {
        "Bend" => effect.IsBend,
        "Harmonic" => effect.IsHarmonic,
        "Grace" => effect.IsGrace,
        "Trill" => effect.IsTrill,
        "TremoloBar" => effect.IsTremoloBar,
        "TremoloPicking" => effect.IsTremoloPicking,
        _ => false,
    };

    private static bool EffectFlag(NoteEffect effect, string name) => name switch
    {
        "Hammer" => effect.Hammer,
        "Slide" => effect.Slide,
        "PalmMute" => effect.PalmMute,
        "Vibrato" => effect.Vibrato,
        "Staccato" => effect.Staccato,
        "LetRing" => effect.LetRing,
        "GhostNote" => effect.GhostNote,
        "AccentuatedNote" => effect.AccentuatedNote,
        "HeavyAccentuatedNote" => effect.HeavyAccentuatedNote,
        "DeadNote" => effect.DeadNote,
        "Tapping" => effect.Tapping,
        "Slapping" => effect.Slapping,
        "Popping" => effect.Popping,
        "FadeIn" => effect.FadeIn,
        _ => false,
    };

    public static void ApplyEffectFlag(NoteEffect effect, string name, bool on)
    {
        switch (name)
        {
            case "Hammer": effect.Hammer = on; break;
            case "Slide": effect.Slide = on; break;
            case "PalmMute": effect.PalmMute = on; break;
            case "Vibrato": effect.Vibrato = on; break;
            case "Staccato": effect.Staccato = on; break;
            case "LetRing": effect.LetRing = on; break;
            case "GhostNote": effect.GhostNote = on; break;
            case "AccentuatedNote": effect.AccentuatedNote = on; break;
            case "HeavyAccentuatedNote": effect.HeavyAccentuatedNote = on; break;
            case "DeadNote": effect.DeadNote = on; break;
            case "Tapping": effect.Tapping = on; break;
            case "Slapping": effect.Slapping = on; break;
            case "Popping": effect.Popping = on; break;
            case "FadeIn": effect.FadeIn = on; break;
        }
    }
}
