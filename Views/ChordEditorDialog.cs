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

// KordTab Editor — chord editor dialog.
//
// A self-contained dialog for editing one chord diagram (Chord):
// name, first fret, and one fret per string (-1 = not played, shown as
// "x"). Returns the edited Chord on OK, null on Cancel.
//
// UI style (per the user's clarification): plain Avalonia Fluent2
// controls, no custom styling. Only the music engraving canvas is
// white/black like the reference; the chrome stays Fluent2.

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using KordTab.Models;

namespace KordTab.Views;

/// <summary>
/// Chord diagram editor dialog. Use <see cref="EditAsync"/> to show it.
/// </summary>
public class ChordEditorDialog : Window
{
    private readonly TextBox _nameBox = new() { Width = 200 };
    private readonly NumericUpDown _firstFretBox = new() { Minimum = 0, Maximum = 24, Width = 80 };
    private readonly ComboBox[] _stringBoxes;
    private readonly int _stringCount;

    /// <summary>The edited chord after OK, or null after Cancel.</summary>
    public Chord? ResultChord { get; private set; }

    public ChordEditorDialog(Chord? existing = null, int stringCount = 6)
    {
        _stringCount = Math.Max(1, stringCount);
        Title = "Edit Chord";
        Width = 320;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };

        panel.Children.Add(new TextBlock { Text = "Chord name" });
        _nameBox.Text = existing?.Name ?? "";
        panel.Children.Add(_nameBox);

        panel.Children.Add(new TextBlock { Text = "First fret" });
        _firstFretBox.Value = existing?.FirstFret ?? 0;
        panel.Children.Add(_firstFretBox);

        panel.Children.Add(new TextBlock { Text = "Frets (string 1 is the highest-pitched string)" });
        _stringBoxes = new ComboBox[_stringCount];
        for (int i = 0; i < _stringCount; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = "String " + (i + 1),
                Width = 70,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var box = new ComboBox { Width = 80 };
            var items = new string[26];
            items[0] = "x (muted)";
            for (int f = 0; f <= 24; f++) items[f + 1] = f.ToString();
            box.ItemsSource = items;
            int fret = existing != null && i < existing.Strings.Length ? existing.Strings[i] : -1;
            box.SelectedIndex = fret < 0 ? 0 : fret + 1;
            _stringBoxes[i] = box;
            row.Children.Add(box);
            panel.Children.Add(row);
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        ok.Click += (_, _) =>
        {
            ResultChord = ReadChord();
            Close(ResultChord);
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = panel;
    }

    private Chord ReadChord()
    {
        var frets = new int[_stringCount];
        for (int i = 0; i < _stringCount; i++)
            frets[i] = _stringBoxes[i].SelectedIndex <= 0 ? -1 : _stringBoxes[i].SelectedIndex - 1;
        return ChordDiagram.Create(
            _nameBox.Text ?? "",
            (int)(_firstFretBox.Value ?? 0),
            frets);
    }

    /// <summary>Shows the dialog over <paramref name="owner"/>; returns the edited chord, or null on Cancel.</summary>
    public static Task<Chord?> EditAsync(Window owner, Chord? existing = null, int stringCount = 6)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var dialog = new ChordEditorDialog(existing, stringCount);
        return dialog.ShowDialog<Chord?>(owner);
    }
}
