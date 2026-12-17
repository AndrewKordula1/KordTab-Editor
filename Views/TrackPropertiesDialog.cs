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

// KordTab Editor — Track Properties dialog with instrument and tuning.
//
// Replaces the generic FormDialog for track properties: the instrument is
// a General MIDI program dropdown (all 128 GM names), and the tuning is an
// interactive editor — a preset dropdown (Standard, Drop D, Open G,
// DADGAD, Half-step down for 6-string guitar; Standard, Drop D for
// 4-string bass; Standard, Drop D for 7-string) plus one pitch selector
// per string. A Strings selector (4–7) changes how many strings the track
// has: switching rebuilds the editors with the standard tuning for the
// new count. Picking a preset sets all the strings; changing a single
// string by hand switches the preset to Custom. The tuning is stored as
// open-string MIDI pitches in string-number order (string 1 = highest),
// matching Track.Strings. A note's fret never changes when the tuning
// changes — its pitch follows the new string value (Note.MidiPitch =
// string value + fret), so the notation re-spells and MIDI export /
// playback follow automatically.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using KordTab.Models;

namespace KordTab.Views;

public static class TrackPropertiesDialog
{
    /// <summary>Clef is null unless the user changed the clef selector:
    /// applying a clef rewrites every measure of the track, so an
    /// unchanged selector must not stomp per-measure clef changes made
    /// elsewhere in the song.</summary>
    public sealed record Result(
        string Name, int Program, int[] Tuning, int Offset, bool Mute, bool Solo, bool Percussion,
        int? Clef);

    // Presets, in string-number order (string 1 = highest pitch).
    private sealed record TuningPreset(string Name, int[] Values);

    private static readonly TuningPreset[] SixStringPresets =
    {
        new("Standard", new[] { 64, 59, 55, 50, 45, 40 }),
        new("Drop D", new[] { 64, 59, 55, 50, 45, 38 }),
        new("Open G", new[] { 62, 59, 55, 50, 43, 38 }),
        new("DADGAD", new[] { 62, 57, 55, 50, 45, 38 }),
        new("Half-step down", new[] { 63, 58, 54, 49, 44, 39 }),
    };

    private static readonly TuningPreset[] FourStringPresets =
    {
        new("Standard", new[] { 43, 38, 33, 28 }),
        new("Drop D", new[] { 43, 38, 33, 26 }),
    };

    private static readonly TuningPreset[] SevenStringPresets =
    {
        new("Standard", new[] { 64, 59, 55, 50, 45, 40, 35 }),
        new("Drop D", new[] { 64, 59, 55, 50, 45, 38, 35 }),
    };

    private static TuningPreset[] PresetsFor(int stringCount) => stringCount switch
    {
        4 => FourStringPresets,
        6 => SixStringPresets,
        7 => SevenStringPresets,
        _ => Array.Empty<TuningPreset>(),
    };

    // Pitch selector range: B0 (23, 5-string bass low B) to C6 (84).
    private const int MinPitch = 23;
    private const int MaxPitch = 84;

    private static string NoteName(int midi)
    {
        int pc = ((midi % 12) + 12) % 12;
        int octave = midi / 12 - 1;
        return MusicScales.SharpNoteNames[pc] + octave;
    }

    private static string[] PitchOptions()
    {
        var names = new string[MaxPitch - MinPitch + 1];
        for (int i = 0; i < names.Length; i++) names[i] = NoteName(MinPitch + i);
        return names;
    }

    public static Task<Result?> ShowAsync(Window owner, Track track, Channel? channel)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(track);
        var tcs = new TaskCompletionSource<Result?>();
        int stringCount = track.Strings.Count;
        int[] currentTuning = track.Strings.Select(s => s.Value).ToArray();
        int[] originalTuning = (int[])currentTuning.Clone();
        var pitchOptions = PitchOptions();
        // Mutable tuning-section state: the Strings selector swaps these
        // when the count changes and the editors are rebuilt.
        int currentCount = stringCount;
        var currentPresets = PresetsFor(stringCount);
        // Suppresses the reciprocal preset/string handlers while one side
        // is being set programmatically.
        bool syncing = false;

        var dialog = new Window
        {
            Title = "Track Properties",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        // Name.
        var nameBox = new TextBox { Text = track.Name };
        panel.Children.Add(DialogLayout.Group("Name", nameBox));

        // Drumkit: a drum track's channel is the percussion channel (bank
 // 128, the channel item "percussion" checkbox). A drum kit
        // has no melodic instrument and no tuning, so those controls are
 // disabled while it is on (the dialog does
        // the same); the tuning values are kept, so unchecking restores them.
        bool isPercussion = track.IsPercussion();
        var drumBox = new CheckBox { Content = "Drumkit track", IsChecked = isPercussion };
        panel.Children.Add(drumBox);

        // Instrument (GM program).
        int program = channel?.Program ?? 25;
        var programBox = new ComboBox
        {
            ItemsSource = GmPrograms.Names,
            SelectedIndex = Math.Clamp(program, 0, GmPrograms.Names.Length - 1),
            IsEnabled = !isPercussion,
        };
        panel.Children.Add(DialogLayout.Group("Instrument", programBox));

        // Clef: the clef assigned to this track's instrument. Changing it
        // applies the chosen clef to every measure of the track (the
        // automatic default — bass clef for bass instruments — can be
        // overridden here). Shown clef is the first measure's; a drum
        // track uses the neutral percussion clef, so the selector is
        // disabled while Drumkit is on.
        int initialClef = track.Measures.FirstOrDefault()?.Clef ?? Measure.ClefTreble;
        var clefBox = new ComboBox
        {
            ItemsSource = new[] { "Treble", "Bass", "Tenor", "Alto" },
            SelectedIndex = Math.Clamp(initialClef - 1, 0, 3),
            IsEnabled = !isPercussion,
        };
        panel.Children.Add(DialogLayout.Group("Clef", clefBox));

        // Strings: the track's string count. Changing it rebuilds the
        // preset list and the per-string editors below with the standard
        // tuning for the new count; the returned Tuning array follows the
        // count, and applying it rebuilds Track.Strings (the editor
        // deletes notes on removed strings in the same undo step). An
        // imported count outside 4–7 is offered as well, so such a track
        // is not forced into the range just by opening this dialog.
        var countOptions = new List<int> { 4, 5, 6, 7 };
        if (!countOptions.Contains(stringCount)) countOptions.Add(stringCount);
        countOptions.Sort();
        var stringsBox = new ComboBox
        {
            ItemsSource = countOptions.Select(c => c.ToString()).ToArray(),
            SelectedIndex = countOptions.IndexOf(stringCount),
            Width = DialogLayout.NumberWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !isPercussion,
        };
        panel.Children.Add(DialogLayout.Group("Strings", stringsBox));

        // Tuning preset (items are set by RebuildStringEditors).
        var presetBox = new ComboBox
        {
            IsEnabled = !isPercussion,
        };
        panel.Children.Add(DialogLayout.Group("Tuning", presetBox));

        // Per-string pitch selectors (rows are built by
        // RebuildStringEditors).
        var stringBoxes = new List<ComboBox>();
        var stringGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("90,120"),
            ColumnSpacing = 8,
            RowSpacing = 8,
            IsEnabled = !isPercussion,
        };
        panel.Children.Add(stringGrid);

        // Toggling Drumkit enables/disables the instrument and tuning
        // controls live.
        drumBox.IsCheckedChanged += (_, _) =>
        {
            bool drum = drumBox.IsChecked == true;
            programBox.IsEnabled = !drum;
            clefBox.IsEnabled = !drum;
            stringsBox.IsEnabled = !drum;
            presetBox.IsEnabled = !drum;
            stringGrid.IsEnabled = !drum;
        };

        // Offset, mute, solo.
        var offsetBox = new NumericUpDown
        {
            Minimum = Track.MinOffset, Maximum = Track.MaxOffset,
            Value = track.Offset, Width = DialogLayout.NumberWidth, HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(DialogLayout.Group("Offset (semitones, -24 to 24)", offsetBox));
        var muteBox = new CheckBox { Content = "Mute", IsChecked = track.Mute };
        panel.Children.Add(muteBox);
        var soloBox = new CheckBox { Content = "Solo", IsChecked = track.Solo };
        panel.Children.Add(soloBox);

        // Preset <-> strings sync. FindPreset/ReadStrings read the current
        // count's state, so they keep working after a count change rebuilds
        // the editors.
        int FindPreset(int[] tuning)
        {
            for (int i = 0; i < currentPresets.Length; i++)
                if (currentPresets[i].Values.SequenceEqual(tuning)) return i;
            return currentPresets.Length; // Custom
        }
        int[] ReadStrings() => stringBoxes
            .Select(b => MinPitch + Math.Max(0, b.SelectedIndex)).ToArray();

        // The tuning for a newly selected count: the track's own tuning
        // when returning to its original count, the built-in standard for
        // 4–7, and the original pitches padded downward for an imported
        // count outside that range.
        int[] TuningForCount(int count)
        {
            if (count == stringCount) return (int[])originalTuning.Clone();
            if (count is >= 4 and <= 7)
                return (int[])SongManager.DefaultTuningValues[count - 4].Clone();
            if (originalTuning.Length == 0) return Enumerable.Repeat(40, count).ToArray();
            var values = new int[count];
            for (int i = 0; i < count; i++)
                values[i] = i < originalTuning.Length
                    ? originalTuning[i]
                    : originalTuning[originalTuning.Length - 1] - 5 * (i - originalTuning.Length + 1);
            return values;
        }

        // Rebuilds the preset list and the per-string editors for a count,
        // with the matching preset (or Custom) selected.
        void RebuildStringEditors(int count, int[] tuning)
        {
            currentCount = count;
            currentPresets = PresetsFor(count);
            stringGrid.Children.Clear();
            stringGrid.RowDefinitions = new RowDefinitions(
                string.Join(",", Enumerable.Repeat("Auto", count)));
            stringBoxes.Clear();
            for (int i = 0; i < count; i++)
            {
                var label = new TextBlock
                {
                    Text = $"String {i + 1}",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(label, i); Grid.SetColumn(label, 0);
                stringGrid.Children.Add(label);
                var box = new ComboBox
                {
                    ItemsSource = pitchOptions,
                    SelectedIndex = Math.Clamp(tuning[i] - MinPitch, 0, pitchOptions.Length - 1),
                    // Fill the dropdown column (a ComboBox does not
                    // stretch to its grid cell on its own).
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                Grid.SetRow(box, i); Grid.SetColumn(box, 1);
                stringGrid.Children.Add(box);
                stringBoxes.Add(box);
                box.SelectionChanged += (_, _) =>
                {
                    if (syncing) return;
                    syncing = true;
                    try { presetBox.SelectedIndex = FindPreset(ReadStrings()); }
                    finally { syncing = false; }
                };
            }
            syncing = true;
            try
            {
                presetBox.ItemsSource = currentPresets.Select(p => p.Name).Append("Custom").ToArray();
                presetBox.SelectedIndex = FindPreset(tuning);
            }
            finally { syncing = false; }
        }
        RebuildStringEditors(stringCount, currentTuning);

        presetBox.SelectionChanged += (_, _) =>
        {
            if (syncing || presetBox.SelectedIndex < 0) return;
            if (presetBox.SelectedIndex >= currentPresets.Length) return; // Custom: leave strings alone
            syncing = true;
            try
            {
                var values = currentPresets[presetBox.SelectedIndex].Values;
                for (int i = 0; i < currentCount; i++)
                    stringBoxes[i].SelectedIndex = Math.Clamp(values[i] - MinPitch, 0, pitchOptions.Length - 1);
            }
            finally { syncing = false; }
        };
        stringsBox.SelectionChanged += (_, _) =>
        {
            if (syncing || stringsBox.SelectedIndex < 0) return;
            int newCount = countOptions[stringsBox.SelectedIndex];
            if (newCount == currentCount) return;
            RebuildStringEditors(newCount, TuningForCount(newCount));
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        ok.Click += (_, _) =>
        {
            int chosenClef = clefBox.SelectedIndex + 1;
            tcs.TrySetResult(new Result(
                Name: nameBox.Text ?? "",
                Program: Math.Max(0, programBox.SelectedIndex),
                Tuning: ReadStrings(),
                Offset: (int)(offsetBox.Value ?? 0),
                Mute: muteBox.IsChecked == true,
                Solo: soloBox.IsChecked == true,
                Percussion: drumBox.IsChecked == true,
                Clef: drumBox.IsChecked != true && chosenClef != initialClef ? chosenClef : null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        // Open with the Name field focused and its text selected.
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus();
            nameBox.SelectAll();
        };
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
