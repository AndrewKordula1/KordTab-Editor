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

// KordTab Editor — theme-coloured palette icons.
//
// The icons derive from TuxGuitar's Symbolic skin (LGPL-2.1):
// proper single notes with curved flags for the
// durations. The effect icons were redrawn in the same single-colour
// style after the reference's own compositions — hammer-on as its
// "HO" letter mark with the slur arc below, slide as "1/3", palm mute
// as "P.M.", let ring as "L.R." — except the grace-note icon, which
// remains the skin original. The Symbolic skin is a
// single colour (pure black) with an alpha channel, so it is re-coloured
// to the current theme foreground by using the PNG as the control's
// opacity mask over a solid fill — the glyph is visible in both dark
// and light mode and follows the Fluent chrome. No music font is used
// (the reference has none).

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace KordTab.Views;

/// <summary>Loads and caches the Symbolic palette PNGs from the embedded
/// Avalonia resources (Assets/Icons/*.png).</summary>
internal static class IconAssets
{
    private static readonly Dictionary<string, Bitmap> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static Bitmap Get(string name)
    {
        if (_cache.TryGetValue(name, out var bitmap)) return bitmap;
        var uri = new Uri($"avares://KordTab/Assets/Icons/{name}.png");
        using var stream = AssetLoader.Open(uri);
        bitmap = new Bitmap(stream);
        _cache[name] = bitmap;
        return bitmap;
    }
}

/// <summary>
/// A Symbolic icon drawn in the current theme foreground.
/// The PNG (single-colour black with alpha) is the control's opacity
/// mask over a solid Foreground fill, so the glyph takes the Foreground
/// colour and stays visible in dark and light mode. Drawn at the PNG's
/// native 22x22 size, the size the reference uses for these icons.
///
/// The colour is set EXPLICITLY from the app's ActualThemeVariant
/// (white in dark mode, black in light), repainted when the variant
/// changes — the same approach as the Bend grid.
/// Two indirect channels failed before this: the button's own
/// Foreground property resolved black under a system-dark GNOME
/// session while the button text rendered light, and the inherited
/// TextElement.Foreground resolved WHITE on Windows in light mode
/// while the dynamics text in the
/// same buttons rendered black — in both cases the glyphs vanished
/// into the button face. A checked host button puts the glyph on the
/// accent background instead, where the colour inverts (white on the
/// dark accent of light mode, black on the lightened accent of dark
/// mode — the same relationship the template gives its text);
/// MakeIconButton (the one factory that builds every palette button)
/// drives that through <see cref="OnAccent"/>.
/// </summary>
public sealed class ThemeIcon : Control
{
    /// <summary>Brush the glyph is drawn with; managed by the icon
    /// itself from the theme variant and <see cref="OnAccent"/> (see
    /// the class remarks).</summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<ThemeIcon, IBrush?>(nameof(Foreground), Brushes.Black);

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    private bool _onAccent;

    /// <summary>True while the host button is checked: the glyph sits
    /// on the accent background and takes the inverted colour (see the
    /// class remarks). Set by ToolPalettes.MakeIconButton, the single
    /// factory that creates every palette button and its icon.</summary>
    public bool OnAccent
    {
        get => _onAccent;
        set
        {
            if (_onAccent == value) return;
            _onAccent = value;
            RefreshColour();
        }
    }

    /// <summary><paramref name="iconName"/> is the PNG file name without
    /// the extension (e.g. "8" for the eighth-note icon, "effect_hammer").</summary>
    public ThemeIcon(string iconName)
    {
        // The PNG's alpha is the mask; the fill below shows through it in
        // the Foreground colour. Native 22x22 so the mask maps 1:1.
        OpacityMask = new ImageBrush { Source = IconAssets.Get(iconName), Stretch = Stretch.Fill };
        Width = 22;
        Height = 22;
        RefreshColour();
        // Repaint when the app switches between light and dark (the
        // palette lives for the app's lifetime, so the handler is
        // never removed).
        if (Application.Current != null)
            Application.Current.ActualThemeVariantChanged += (_, _) => RefreshColour();
    }

    /// <summary>Swaps the glyph this icon draws. Used by the Beat
    /// palette's division dropdown, whose face shows the current
    /// division's icon; swapping the mask in place keeps the single
    /// theme-change subscription from the constructor.</summary>
    public void SetIcon(string iconName)
    {
        OpacityMask = new ImageBrush { Source = IconAssets.Get(iconName), Stretch = Stretch.Fill };
        InvalidateVisual();
    }

    private void RefreshColour()
    {
        bool dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        // Normal: white on dark faces, black on light faces. On the
        // accent background (checked host) the relationship inverts —
        // the accent is dark in light mode (white glyph) and lightened
        // in dark mode (black glyph), exactly as the button template
        // colours its text content (compare the Dynamic palette's
        // letters, which are plain text in the same buttons).
        Foreground = _onAccent != dark ? Brushes.White : Brushes.Black;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Foreground ?? Brushes.Black, new Rect(0, 0, Bounds.Width, Bounds.Height));
    }
}
