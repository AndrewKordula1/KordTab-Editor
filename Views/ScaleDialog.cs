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

// KordTab Editor — the Scale dialog (Tools > Scale).
//
// Picks the key + scale whose notes get highlighted on the tab.
// "Detect from song" runs KeyDetection over the song and PROPOSES
// a key by filling the two dropdowns and reporting its confidence
// — propose-and-confirm: nothing is applied until OK, Cancel leaves
// the current highlight untouched, and the dropdowns stay editable
// after a detection, so overriding the suggestion is just picking
// different values before OK. The dialog sets the scale HIGHLIGHT
// only; it never modifies any measure's key signature.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KordTab.Models;

namespace KordTab.Views;

/// <summary>Tools &gt; Scale dialog. The result carries the KeyNames
/// index, the Scales index (-1 = no scale selected) and the
/// highlight checkbox state.</summary>
public static class ScaleDialog
{
    public sealed record Result(int KeyIndex, int ScaleIndex, bool HighlightEnabled);

    public static Task<Result?> ShowAsync(Window owner, Song? song, int keyIndex, int scaleIndex,
        bool highlightEnabled)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();

        var dialog = new Window
        {
            Title = "Scale",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        var keyBox = new ComboBox
        {
            ItemsSource = MusicScales.KeyNames,
            SelectedIndex = Math.Clamp(keyIndex, 0, MusicScales.KeyNames.Length - 1),
        };
        panel.Children.Add(DialogLayout.Group("Key", keyBox));

        var scaleOptions = new List<string> { "None (clear highlight)" };
        scaleOptions.AddRange(MusicScales.Scales.Select(s => s.Name));
        var scaleBox = new ComboBox
        {
            ItemsSource = scaleOptions,
            SelectedIndex = Math.Clamp(scaleIndex + 1, 0, scaleOptions.Count - 1),
        };
        panel.Children.Add(DialogLayout.Group("Scale", scaleBox));

        var highlightBox = new CheckBox
        {
            Content = "Highlight notes in the scale",
            IsChecked = highlightEnabled,
        };
        panel.Children.Add(highlightBox);

        var detectButton = new Button
        {
            Content = "Detect from song",
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var detectNote = new TextBlock { TextWrapping = TextWrapping.Wrap };
        detectButton.Click += (_, _) =>
        {
            var detected = KeyDetection.Detect(song);
            int detectedKey = detected == null ? -1 : KeyIndexForPitchClass(detected.TonicPitchClass);
            int detectedScale = detected == null ? -1 : ScaleIndexForMode(detected.Mode);
            if (detected == null || detectedKey < 0 || detectedScale < 0)
            {
                detectNote.Text = "Not enough pitched notes to detect a key.";
                return;
            }
            keyBox.SelectedIndex = detectedKey;
            scaleBox.SelectedIndex = detectedScale + 1;
            detectNote.Text =
                $"Detected: {MusicScales.KeyNames[detectedKey]} {MusicScales.Scales[detectedScale].Name} "
                + (detected.Strength == KeyStrength.Strong ? "(strong match)" : "(weak match — best guess)")
                + ". Choose OK to apply it, or adjust the Key and Scale first.";
        };
        var detectGroup = new StackPanel { Spacing = DialogLayout.LabelGap };
        detectGroup.Children.Add(detectButton);
        detectGroup.Children.Add(detectNote);
        panel.Children.Add(detectGroup);

        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 72 };
        ok.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(
                keyBox.SelectedIndex < 0 ? 0 : keyBox.SelectedIndex,
                (scaleBox.SelectedIndex < 0 ? 1 : scaleBox.SelectedIndex) - 1,
                highlightBox.IsChecked == true));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 72 };
        cancel.Click += (_, _) => dialog.Close();
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { ok, cancel },
        });

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => keyBox.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }

    /// <summary>The KeyNames index for a pitch class — the first
    /// (sharp-spelled) entry with that pitch class; the flat spelling
    /// stays one dropdown pick away.</summary>
    private static int KeyIndexForPitchClass(int pitchClass)
    {
        for (int i = 0; i < MusicScales.KeyPitchClasses.Length; i++)
            if (MusicScales.KeyPitchClasses[i] == pitchClass) return i;
        return -1;
    }

    /// <summary>The Scales index whose interval pattern matches the
    /// detected mode — matched by pattern, not by name, so a renamed
    /// catalogue entry would still match.</summary>
    private static int ScaleIndexForMode(KeyMode mode)
    {
        var target = mode switch
        {
            KeyMode.Major => new[] { 0, 2, 4, 5, 7, 9, 11 },
            KeyMode.Minor => new[] { 0, 2, 3, 5, 7, 8, 10 },
            KeyMode.Dorian => new[] { 0, 2, 3, 5, 7, 9, 10 },
            KeyMode.Mixolydian => new[] { 0, 2, 4, 5, 7, 9, 10 },
            KeyMode.Lydian => new[] { 0, 2, 4, 6, 7, 9, 11 },
            KeyMode.Phrygian => new[] { 0, 1, 3, 5, 7, 8, 10 },
            _ => new[] { 0, 2, 4, 5, 7, 9, 11 },
        };
        for (int i = 0; i < MusicScales.Scales.Length; i++)
            if (MusicScales.Scales[i].Semitones.SequenceEqual(target)) return i;
        return -1;
    }
}
