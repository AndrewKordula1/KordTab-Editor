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

// KordTab Editor — MIDI Output dialog (output switcher).
//
// Tools > MIDI Output… shows which MIDI output playback is using (or
// last used) and lets the user pick which output playback should use:
// "Automatic" (the best available — MIDI 2.0 UMP when present,
// otherwise MIDI 1.0, see MidiOutputFactory.CreateDefault) or one
// specific output from the ones available on this machine, each listed
// with its protocol. The pick is returned to the caller, which stores
// it and routes playback through MidiOutputFactory.CreatePreferred.
// Plain Avalonia Fluent2 controls, no custom styling — only the music
// engraving canvas is white/black.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using KordTab.Midi;

namespace KordTab.Views;

public static class MidiOutputDialog
{
    /// <summary>The user's pick: <see cref="Output"/> is the chosen
    /// available output, or null for Automatic (best available).</summary>
    public sealed record Selection(MidiOutputFactory.AvailableMidiOutput? Output);

    /// <summary>Shows the dialog. <paramref name="activeOutputLabel"/> is
    /// the full label of the output playback is using (or last used),
    /// e.g. "MIDI 2.0 — Windows MIDI Services (Midi2)", or null when
    /// playback has not run yet; <paramref name="activeOutputName"/> is
    /// its bare name, used to mark the matching entry "(in use)".
    /// <paramref name="currentPreference"/> is the stored pick (null =
    /// Automatic), pre-selected in the list. Returns the new pick, or
    /// null when the dialog is cancelled/closed without choosing.</summary>
    public static Task<Selection?> ShowAsync(Window owner, string? activeOutputLabel, string? activeOutputName,
        IReadOnlyList<MidiOutputFactory.AvailableMidiOutput> available,
        MidiOutputFactory.AvailableMidiOutput? currentPreference)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Selection?>();
        var dialog = new Window
        {
            Title = "MIDI Output",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };

        // Current output.
        panel.Children.Add(new TextBlock { Text = "Current output", FontWeight = Avalonia.Media.FontWeight.Bold });
        panel.Children.Add(new TextBlock
        {
            Text = activeOutputLabel ?? "None yet — press Play to choose one.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });

        // Output to use.
        panel.Children.Add(new TextBlock { Text = "Output to use", FontWeight = Avalonia.Media.FontWeight.Bold });
        var list = new ListBox { MaxHeight = 220 };
        var items = new List<string> { "Automatic — best available (MIDI 2.0, else MIDI 1.0)" };
        foreach (var output in available)
        {
            var text = $"{output.Protocol} — {output.Name}";
            if (activeOutputName is not null && output.Name == activeOutputName)
                text += "  (in use)";
            items.Add(text);
        }
        list.ItemsSource = items;
        // Pre-select the stored pick (index 0 = Automatic).
        int selected = 0;
        if (currentPreference is not null)
        {
            for (int i = 0; i < available.Count; i++)
            {
                if (available[i].Equals(currentPreference)) { selected = i + 1; break; }
            }
        }
        list.SelectedIndex = selected;
        panel.Children.Add(list);
        if (available.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No MIDI output is available on this machine right now.\n\nConnect a MIDI device or enable a software synth, then try again.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = "The chosen output is used from the next Play. If playback is running, it restarts on the new output from the current position. The choice is kept for this session.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.75,
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var use = new Button { Content = "Use Selected", IsDefault = true };
        use.Click += (_, _) =>
        {
            int index = list.SelectedIndex;
            var pick = index >= 1 && index - 1 < available.Count ? available[index - 1] : null;
            tcs.TrySetResult(new Selection(pick));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(use);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
