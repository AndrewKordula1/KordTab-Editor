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

// KordTab Editor — documentation viewer (Help > Documentation fallback).
//
// Help > Documentation first tries to open README.md with the OS
// default handler; when the file is not next to the app (or no handler
// opens it), this window shows the bundled README text (embedded in
// the assembly) in a scrollable read-only view, so the menu always
// opens the real guide. Plain Avalonia Fluent2 controls.

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace KordTab.Views;

public static class DocumentationDialog
{
    /// <summary>Shows <paramref name="text"/> (the README contents) in a
    /// scrollable read-only window. Returns when the window closes.</summary>
    public static Task ShowAsync(Window owner, string text)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(text);
        var tcs = new TaskCompletionSource();
        var dialog = new Window
        {
            Title = "KordTab Documentation",
            Width = 760,
            Height = 580,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };

        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Height = 480,
        };
        panel.Children.Add(box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        close.Click += (_, _) => dialog.Close();
        buttons.Children.Add(close);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
