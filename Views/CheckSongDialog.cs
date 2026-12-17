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

// KordTab Editor — the Tools > Check Song result dialog.
//
// Shows the outcome of SongEditor.ValidateSong: an all-clear line
// (with the song's track/measure counts) when the song is sound, or
// the full list of problems in a scrolling view. Purely a report —
// nothing here edits the song.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace KordTab.Views;

/// <summary>Result dialog for Tools > Check Song….</summary>
public static class CheckSongDialog
{
    public static async Task ShowAsync(Window owner, IReadOnlyList<string> errors,
        int trackCount, int measureCount)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var dialog = new Window
        {
            Title = "Check Song",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        if (errors.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No problems found.",
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"Checked {trackCount} {(trackCount == 1 ? "track" : "tracks")} " +
                       $"and {measureCount} {(measureCount == 1 ? "measure" : "measures")}.",
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = errors.Count == 1 ? "1 problem found:" : $"{errors.Count} problems found:",
                FontWeight = FontWeight.Bold,
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock
                {
                    Text = string.Join("\n", errors),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { close },
        });

        dialog.Content = panel;
        await dialog.ShowDialog(owner);
    }
}
