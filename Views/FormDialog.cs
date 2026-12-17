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

// KordTab Editor — small generic form dialog (integration).
//
// A single reusable dialog for the property prompts the menus need
// (tempo, time signature, key signature, repeat, marker, track
// properties, go-to). Plain Avalonia Fluent2 controls, no custom
// styling — only the music engraving canvas is white/black.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace KordTab.Views;

public enum FormFieldKind { Text, Number, Choice, Check }

public sealed class FormField
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public FormFieldKind Kind { get; init; } = FormFieldKind.Text;
    public string? TextValue { get; init; }
    public int? NumberValue { get; init; }
    public int NumberMin { get; init; } = int.MinValue;
    public int NumberMax { get; init; } = int.MaxValue;
    public string[]? Options { get; init; }
    public int ChoiceIndex { get; init; }
    public bool CheckValue { get; init; }
}

/// <summary>
/// Shows a small form dialog. Returns a dictionary of Key -> value
/// (Text -> string, Number -> int, Choice -> int SelectedIndex,
/// Check -> bool), or null when the user cancels.
/// </summary>
public static class FormDialog
{
    public static Task<Dictionary<string, object>?> ShowAsync(
        Window owner, string title, params FormField[] fields)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Dictionary<string, object>?>();
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };
        var controls = new Dictionary<string, Control>();

        foreach (var field in fields)
        {
            Control control;
            switch (field.Kind)
            {
                case FormFieldKind.Number:
                    var num = new NumericUpDown
                    {
                        Minimum = field.NumberMin,
                        Maximum = field.NumberMax,
                        Value = field.NumberValue ?? 0,
                        Width = DialogLayout.NumberWidth,
                        HorizontalAlignment = HorizontalAlignment.Left,
                    };
                    control = num;
                    break;
                case FormFieldKind.Choice:
                    var combo = new ComboBox
                    {
                        ItemsSource = field.Options ?? Array.Empty<string>(),
                        SelectedIndex = field.ChoiceIndex,
                    };
                    control = combo;
                    break;
                case FormFieldKind.Check:
                    var check = new CheckBox { IsChecked = field.CheckValue };
                    control = check;
                    break;
                default:
                    var text = new TextBox
                    {
                        Text = field.TextValue ?? "",
                    };
                    control = text;
                    break;
            }
            controls[field.Key] = control;
            panel.Children.Add(DialogLayout.Group(field.Label, control));
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        ok.Click += (_, _) =>
        {
            var result = new Dictionary<string, object>();
            foreach (var field in fields)
            {
                var control = controls[field.Key];
                object value = field.Kind switch
                {
                    FormFieldKind.Number => (int)(((NumericUpDown)control).Value ?? 0),
                    FormFieldKind.Choice => ((ComboBox)control).SelectedIndex,
                    FormFieldKind.Check => ((CheckBox)control).IsChecked == true,
                    _ => ((TextBox)control).Text ?? "",
                };
                result[field.Key] = value;
            }
            tcs.TrySetResult(result);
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
        // Open with the first field focused (its text selected when
        // it is a text box), so typing starts in the right place.
        dialog.Opened += (_, _) =>
        {
            if (fields.Length > 0 && controls.TryGetValue(fields[0].Key, out var first))
            {
                first.Focus();
                if (first is TextBox textBox) textBox.SelectAll();
            }
        };
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
