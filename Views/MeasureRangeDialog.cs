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

// KordTab Editor — the Remove Measures / Clean Measures prompt.
//
// One small dialog shared by both Measure menu commands: an info line
// (the song's measure count), From / To measure numbers, and — for
// Clean Measures only — a scope choice (current track / all tracks).
// FormDialog cannot express the info line or the caller's own confirm
// button label, so this follows the same DialogLayout standard
// directly. Plain Avalonia Fluent2 controls, like every other dialog.

using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;

namespace KordTab.Views;

/// <summary>The user's choice in <see cref="MeasureRangeDialog"/>:
/// a 1-based inclusive measure range, plus the scope when the dialog
/// was shown with one.</summary>
public sealed class MeasureRangeResult
{
    public int From { get; init; } // 1-based, From <= To
    public int To { get; init; }   // 1-based
    public bool AllTracks { get; init; }
}

public static class MeasureRangeDialog
{
    /// <summary>
    /// Shows the range prompt. <paramref name="info"/> is the line at
    /// the top (e.g. "The song has 80 measures."); the From and To
    /// fields are clamped to 1..<paramref name="measureCount"/> and
    /// both start at <paramref name="currentMeasure"/> (1-based).
    /// <paramref name="showScope"/> adds the Current track only /
    /// All tracks choice (default: current track). Returns null when
    /// the user cancels.
    /// </summary>
    public static Task<MeasureRangeResult?> ShowAsync(
        Window owner, string title, string info, int measureCount,
        int currentMeasure, string confirmText, bool showScope)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<MeasureRangeResult?>();
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        panel.Children.Add(new TextBlock { Text = info, TextWrapping = Avalonia.Media.TextWrapping.Wrap });

        int start = Math.Clamp(currentMeasure, 1, Math.Max(1, measureCount));
        var fromBox = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Math.Max(1, measureCount),
            Value = start,
            Width = DialogLayout.NumberWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(DialogLayout.Group("From measure", fromBox));
        var toBox = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Math.Max(1, measureCount),
            Value = start,
            Width = DialogLayout.NumberWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(DialogLayout.Group("To measure", toBox));

        ComboBox? scopeBox = null;
        if (showScope)
        {
            scopeBox = new ComboBox
            {
                ItemsSource = new[] { "Current track only", "All tracks" },
                SelectedIndex = 0,
            };
            panel.Children.Add(DialogLayout.Group("Apply to", scopeBox));
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var confirm = new Button { Content = confirmText, IsDefault = true };
        confirm.Click += (_, _) =>
        {
            int from = (int)(fromBox.Value ?? start);
            int to = (int)(toBox.Value ?? start);
            if (from > to) (from, to) = (to, from);
            tcs.TrySetResult(new MeasureRangeResult
            {
                From = from,
                To = to,
                AllTracks = scopeBox?.SelectedIndex == 1,
            });
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => fromBox.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
