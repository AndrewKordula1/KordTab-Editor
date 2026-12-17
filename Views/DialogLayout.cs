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

// KordTab Editor — the shared dialog layout standard.
//
// Every dialog in the app follows this one standard so they all
// share the same margins and rhythm: a 20px content margin on all
// sides, a label sitting 4px above its field, 12px between field
// groups, and fields stretching to the full content width. Compact
// numeric / count fields are the one exception — they keep a fixed
// ~120px width, left-aligned. Dialog panels are StackPanels whose
// own spacing is GroupGap, with each field wrapped by Group (or
// Section for the effect dialogs' bold-headed groups).

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KordTab.Views;

/// <summary>Layout constants and small builders shared by the app's dialogs.</summary>
public static class DialogLayout
{
    /// <summary>Content margin on every side of a dialog.</summary>
    public const double Margin = 20;

    /// <summary>Gap between a field's label and the field itself.</summary>
    public const double LabelGap = 4;

    /// <summary>Gap between one field group and the next (also the
    /// gap above a dialog's button row).</summary>
    public const double GroupGap = 12;

    /// <summary>Spacing between the buttons of a dialog's button row.</summary>
    public const double ButtonSpacing = 8;

    /// <summary>Fixed width for compact numeric / count fields.</summary>
    public const double NumberWidth = 120;

    /// <summary>The standard content margin as a Thickness.</summary>
    public static Thickness PanelMargin => new(Margin);

    /// <summary>A label directly above its field at the standard
    /// label gap — one field group in a dialog panel whose own
    /// spacing is <see cref="GroupGap"/>. The field is stretched to
    /// the group's full width explicitly: a ComboBox left to its own
    /// default alignment sizes to its content instead of filling
    /// the dialog (a TextBox stretches on its own; a ComboBox does
    /// not), which is exactly the dead-gutter look this standard
    /// exists to remove.</summary>
    public static StackPanel Group(string label, Control control)
    {
        // Fixed-width fields (the numeric / count boxes, which set
        // their Width and left alignment before arriving here) are
        // left alone; everything else fills the width.
        if (double.IsNaN(control.Width))
            control.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        return new StackPanel
        {
            Spacing = LabelGap,
            Children = { new TextBlock { Text = label }, control },
        };
    }

    /// <summary>A group headed by a bold section label (the effect
    /// dialogs' style): the header, then the group's controls at the
    /// standard label gap.</summary>
    public static StackPanel Section(string header, params Control[] controls)
    {
        var group = new StackPanel { Spacing = LabelGap };
        group.Children.Add(new TextBlock { Text = header, FontWeight = FontWeight.Bold });
        foreach (var control in controls) group.Children.Add(control);
        return group;
    }
}
