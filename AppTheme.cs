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

// KordTab Editor — the app's theme variants and canvas palettes.
//
// The stored theme names ("System" / "Light" / "Dark" / "Sepia") map
// to Avalonia variants in SettingsDialog.ThemeVariantFor. Sepia is a
// custom variant defined here: it inherits from Light, so controls
// resolve their Light resources for anything the Sepia theme
// dictionary in App.axaml does not override, and the colour logic
// that branches on the variant (palette icons, the bend editor)
// treats it as the light-family theme it is.

using Avalonia.Media;
using Avalonia.Styling;

namespace KordTab;

/// <summary>The custom Sepia theme variant plus the palettes the
/// score/tab canvas paints with in each theme.</summary>
public static class AppTheme
{
    /// <summary>The Sepia variant: warm book-page chrome (the theme
    /// dictionary in App.axaml, keyed by this variant) over Light,
    /// which it inherits for everything it does not override.</summary>
    public static ThemeVariant Sepia { get; } = new ThemeVariant("Sepia", ThemeVariant.Light);

    /// <summary>True when <paramref name="variant"/> is the Sepia
    /// variant. (ThemeVariant equality is by key, so the variant the
    /// app reports for a Sepia session compares equal to
    /// <see cref="Sepia"/>.)</summary>
    public static bool IsSepia(ThemeVariant? variant) => variant is not null && variant == Sepia;

    /// <summary>The colours the score/tab canvas paints with: the
    /// engraving ink, the paper it sits on, the softer staff-line and
    /// faint-guide tones, the selection/accent colour, the playback
    /// cursor and the scale-highlight fill.</summary>
    public sealed record CanvasPalette(
        Color Ink, Color Paper, Color StaffLine, Color Faint,
        Color Accent, Color PlayCursor, Color Selection, Color ScaleHighlight);

    /// <summary>The canvas palette of the Light and Dark themes:
    /// black engraving on white — the canvas is a sheet of paper in
    /// both, exactly as it has always rendered.</summary>
    public static CanvasPalette DefaultCanvas { get; } = new(
        Ink: Color.FromRgb(0x00, 0x00, 0x00),
        Paper: Color.FromRgb(0xFF, 0xFF, 0xFF),
        StaffLine: Color.FromRgb(0x33, 0x33, 0x33),
        Faint: Color.FromRgb(0x88, 0x88, 0x88),
        Accent: Color.FromRgb(0x00, 0x78, 0xD7),
        PlayCursor: Color.FromRgb(0xD0, 0x00, 0x00),
        Selection: Color.FromRgb(116, 152, 208),
        ScaleHighlight: Color.FromRgb(0xCC, 0xE5, 0xFF));

    /// <summary>The Sepia canvas palette: deep brown engraving
    /// (#3A2818, ~11.7:1 against the paper) on book-page cream
    /// (#F3EAD3), staff lines a softer brown, selection and accent in
    /// muted bronze, the playback cursor a muted rust.</summary>
    public static CanvasPalette SepiaCanvas { get; } = new(
        Ink: Color.FromRgb(0x3A, 0x28, 0x18),
        Paper: Color.FromRgb(0xF3, 0xEA, 0xD3),
        StaffLine: Color.FromRgb(0x6B, 0x54, 0x3C),
        Faint: Color.FromRgb(0xA0, 0x8B, 0x66),
        Accent: Color.FromRgb(0x96, 0x69, 0x0F),
        PlayCursor: Color.FromRgb(0xB0, 0x3A, 0x1E),
        Selection: Color.FromRgb(0xB0, 0x82, 0x2F),
        ScaleHighlight: Color.FromRgb(0xED, 0xDC, 0xAB));

    /// <summary>The canvas palette for a theme variant: Sepia's own
    /// palette for the Sepia variant, the default black-on-white for
    /// everything else (Light, Dark, and the system-following
    /// Default, whose canvas is paper-white in both modes).</summary>
    public static CanvasPalette CanvasFor(ThemeVariant? variant)
        => IsSepia(variant) ? SepiaCanvas : DefaultCanvas;
}
