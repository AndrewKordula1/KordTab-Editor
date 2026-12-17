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

// KordTab Editor — note-effect editor dialogs (Bend, Harmonic, Grace
// Note, Trill, Tremolo Picking). Each dialog follows the same contract:
// it opens pre-filled with the note's current effect,
// OK applies the edited effect, "Clean" removes the effect, Cancel
// changes nothing. The result record wraps the effect so a Clean
// (record present, effect null) is distinguishable from a Cancel
// (no record). Plain Avalonia Fluent2 controls, like the other
// dialogs; the bend editor canvas is the one custom-drawn piece,
// a click-to-edit grid.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using KordTab.Models;

namespace KordTab.Views;

/// <summary>Shared button-row plumbing for the effect dialogs:
/// OK (default) / Clean (remove the effect) / Cancel, right-aligned,
/// the order grace/trill/tremolo-picking dialogs use.</summary>
internal static class EffectDialogButtons
{
    public static StackPanel Row(Button ok, Button clean, Button cancel)
    {
        ok.IsDefault = true;
        cancel.IsCancel = true;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { ok, clean, cancel },
        };
    }

    /// <summary>A radio button carrying an int value in its Tag.</summary>
    public static RadioButton Radio(string group, string text, int value, bool selected)
        => new() { GroupName = group, Content = text, Tag = value, IsChecked = selected };

    /// <summary>The Tag value of the checked radio in a set, or null.</summary>
    public static int? SelectedValue(IEnumerable<RadioButton> radios)
    {
        foreach (var radio in radios)
            if (radio.IsChecked == true && radio.Tag is int value)
                return value;
        return null;
    }
}

/// <summary>Bend editor: a click-to-edit grid of bend
/// points — X is the position within the note (0–12 twelfths), Y the
/// bend value (0–12 quarter-tones, EffectBend's ranges; 4 = a full
/// whole-step bend) — plus
/// five preset shapes. Clicking a grid intersection adds a
/// point (replacing any point at that position); clicking an existing
/// point removes it.</summary>
public static class BendDialog
{
    public sealed record Result(EffectBend? Effect);

    private sealed record Preset(string Name, (int Position, int Value)[] Points);

    private static readonly Preset[] Presets =
    {
        new("Bend", new[] { (0, 0), (6, 4), (12, 4) }),
        new("Bend/Release", new[] { (0, 0), (3, 4), (6, 4), (9, 0), (12, 0) }),
        new("Bend/Release/Bend", new[] { (0, 0), (2, 4), (4, 4), (6, 0), (8, 0), (10, 4), (12, 4) }),
        new("Pre-Bend", new[] { (0, 4), (12, 4) }),
        new("Pre-Bend/Release", new[] { (0, 4), (4, 4), (8, 0), (12, 0) }),
    };

 /// <summary>The bend grid canvas, a port of the dialog's editor:
    /// 13×13 intersections at 30×15 spacing, polyline through the
    /// points, points drawn as small squares.</summary>
    private sealed class BendEditor : Control
    {
        private const double XSpacing = 30;
        private const double YSpacing = 15;
        private const int Steps = 12; // positions and values run 0..12

        private readonly List<EffectPoint> _points = new();

        public BendEditor()
        {
            Width = XSpacing * (Steps + 2);
            Height = YSpacing * (Steps + 2);
            // Repaint when the app switches between light and dark.
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public IReadOnlyList<EffectPoint> Points => _points;

        public void SetPoints(IEnumerable<EffectPoint> points)
        {
            _points.Clear();
            foreach (var point in points) _points.Add(point.Clone());
            SortPoints();
            InvalidateVisual();
        }

        private void SortPoints() => _points.Sort((a, b) => a.Position.CompareTo(b.Position));

        private static double GridX(int position) => (position + 1) * XSpacing;
        private static double GridY(int value) => (Steps - value + 1) * YSpacing;

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var pos = e.GetPosition(this);
            int position = Math.Clamp((int)Math.Round(pos.X / XSpacing) - 1, 0, Steps);
            int row = Math.Clamp((int)Math.Round(pos.Y / YSpacing) - 1, 0, Steps);
            int value = Steps - row;
 // the dialog.checkPoint: an exact hit removes the point;
            // otherwise any point at that position is replaced.
            var exact = _points.FirstOrDefault(p => p.Position == position && p.Value == value);
            if (exact != null)
            {
                _points.Remove(exact);
            }
            else
            {
                _points.RemoveAll(p => p.Position == position);
                _points.Add(new EffectPoint(position, value));
                SortPoints();
            }
            InvalidateVisual();
            e.Handled = true;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            // Theme-aware palette: the grid used to be a hard-coded
            // white slab with black ink, glaring in a dark session.
            // The accent tints keep their hue in both variants; the
            // paper, border and point colours flip with the theme.
            bool dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            // Sepia is a light-family theme: its grid takes the sepia
            // canvas paper and ink (AppTheme) rather than the plain
            // light pairing, and never the dark pairing.
            var sepia = AppTheme.IsSepia(ActualThemeVariant);
            var canvas = AppTheme.SepiaCanvas;
            IBrush paper = dark ? new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23))
                : sepia ? new SolidColorBrush(canvas.Paper) : Brushes.White;
            IBrush ink = dark ? new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8))
                : sepia ? new SolidColorBrush(canvas.Ink) : Brushes.Black;
            var border = new Pen(ink, 1);
            var solidLight = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0x5A, 0x5A, 0x78) : Color.FromRgb(0xB0, 0xB0, 0xC8)), 1);
            var dottedBlue = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0x70, 0x70, 0xA8) : Color.FromRgb(0x80, 0x80, 0xB0)), 1)
                { DashStyle = new DashStyle(new double[] { 2, 2 }, 0) };
            var solidRed = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0xB0, 0x60, 0x60) : Color.FromRgb(0xC8, 0x90, 0x90)), 1);
            var dottedRed = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0xB0, 0x60, 0x60) : Color.FromRgb(0xC8, 0x90, 0x90)), 1)
                { DashStyle = new DashStyle(new double[] { 2, 2 }, 0) };
            var dottedGrey = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0x60, 0x60, 0x60) : Color.FromRgb(0xB0, 0xB0, 0xB0)), 1)
                { DashStyle = new DashStyle(new double[] { 2, 2 }, 0) };

            context.FillRectangle(paper, new Rect(0, 0, Bounds.Width, Bounds.Height));

            // Vertical grid lines (position axis).
            for (int i = 0; i <= Steps; i++)
            {
                var pen = i == 0 || i == Steps ? border : i % 3 == 0 ? solidLight : dottedBlue;
                double x = GridX(i);
                context.DrawLine(pen, new Point(x, YSpacing), new Point(x, GridY(0)));
            }
            // Horizontal grid lines (value axis): multiples of 4 solid,
 // even values dotted red, odd values dotted grey (
            // setStyleY scheme).
            for (int v = 0; v <= Steps; v++)
            {
                var pen = v == 0 || v == Steps ? border : v % 4 == 0 ? solidRed : v % 2 == 0 ? dottedRed : dottedGrey;
                double y = GridY(v);
                context.DrawLine(pen, new Point(XSpacing, y), new Point(GridX(Steps), y));
            }

            // The bend curve and its points.
            var linePen = new Pen(new SolidColorBrush(dark ? Color.FromRgb(0xB0, 0xB0, 0xB0) : Color.FromRgb(0x80, 0x80, 0x80)), 2);
            for (int i = 1; i < _points.Count; i++)
                context.DrawLine(linePen,
                    new Point(GridX(_points[i - 1].Position), GridY(_points[i - 1].Value)),
                    new Point(GridX(_points[i].Position), GridY(_points[i].Value)));
            foreach (var point in _points)
                context.FillRectangle(ink,
                    new Rect(GridX(point.Position) - 2.5, GridY(point.Value) - 2.5, 5, 5));
        }
    }

    public static Task<Result?> ShowAsync(Window owner, EffectBend? current)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Bend Editor",
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var editor = new BendEditor();
        // Pre-fill with the note's bend, or the first preset when
        // the note has none.
        editor.SetPoints(current?.Points ?? Presets[0].Points.Select(p => new EffectPoint(p.Position, p.Value)));

        var presetList = new ListBox
        {
            ItemsSource = Presets.Select(p => p.Name).ToArray(),
            Width = 170,
            SelectedIndex = -1,
        };
        presetList.SelectionChanged += (_, _) =>
        {
            if (presetList.SelectedIndex >= 0)
                editor.SetPoints(Presets[presetList.SelectedIndex].Points
                    .Select(p => new EffectPoint(p.Position, p.Value)));
        };

        var body = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { editor, presetList },
        };

        var ok = new Button { Content = "OK" };
        ok.Click += (_, _) =>
        {
 // getBend(): no points = no effect.
            EffectBend? bend = null;
            if (editor.Points.Count > 0)
            {
                bend = new EffectBend();
                foreach (var point in editor.Points) bend.AddPoint(point.Position, point.Value);
            }
            tcs.TrySetResult(new Result(bend));
            dialog.Close();
        };
        var clean = new Button { Content = "Clean" };
        clean.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };

        var panel = new StackPanel
        {
            Spacing = DialogLayout.GroupGap,
            Margin = DialogLayout.PanelMargin,
            Children = { body, EffectDialogButtons.Row(ok, clean, cancel) },
        };
        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => presetList.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}

/// <summary>Harmonic editor: a type radio set
/// ([N.H] Natural, [A.H] Artificial, [T.H] Tapped, [P.H] Pinch,
/// [S.H] Semi) and, for every type except Natural, a dropdown picking
/// which of EffectHarmonic's natural frequencies applies — the
/// stored Data is the index into NaturalFrequencies (and as
/// KordTab's playback expects). Natural is offered only when the
/// note's fret can produce a natural harmonic (fret % 12 matches a
/// natural frequency's fret % 12, isNaturalValid rule).</summary>
public static class HarmonicDialog
{
    public sealed record Result(EffectHarmonic? Effect);

    private static readonly (int Type, string Label)[] Types =
    {
        (EffectHarmonic.TypeNatural, "[N.H] Natural Harmonic"),
        (EffectHarmonic.TypeArtificial, "[A.H] Artificial Harmonic"),
        (EffectHarmonic.TypeTapped, "[T.H] Tapped Harmonic"),
        (EffectHarmonic.TypePinch, "[P.H] Pinch Harmonic"),
        (EffectHarmonic.TypeSemi, "[S.H] Semi Harmonic"),
    };

    private static string KeyFor(int type) => type switch
    {
        EffectHarmonic.TypeArtificial => EffectHarmonic.KeyArtificial,
        EffectHarmonic.TypeTapped => EffectHarmonic.KeyTapped,
        EffectHarmonic.TypePinch => EffectHarmonic.KeyPinch,
        EffectHarmonic.TypeSemi => EffectHarmonic.KeySemi,
        _ => EffectHarmonic.KeyNatural,
    };

    public static bool IsNaturalValid(int fret)
    {
        foreach (var freq in EffectHarmonic.NaturalFrequencies)
            if (fret % 12 == freq[0] % 12)
                return true;
        return false;
    }

    public static Task<Result?> ShowAsync(Window owner, EffectHarmonic? current, int noteFret)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Harmonic Editor",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        bool naturalValid = IsNaturalValid(noteFret);
        // Defaults: an existing harmonic wins, except a Natural
        // that this fret cannot produce; otherwise default to Natural
        // when valid, Artificial when not.
        int initialType = current?.Type
            ?? (naturalValid ? EffectHarmonic.TypeNatural : EffectHarmonic.TypeArtificial);
        if (initialType == EffectHarmonic.TypeNatural && !naturalValid)
            initialType = EffectHarmonic.TypeArtificial;
        int initialData = current?.Data ?? 0;

        var dataCombo = new ComboBox();

        void RefreshDataCombo(int type, int data)
        {
            if (type == EffectHarmonic.TypeNatural)
            {
                dataCombo.ItemsSource = Array.Empty<string>();
                dataCombo.IsEnabled = false;
                return;
            }
            string key = KeyFor(type);
            dataCombo.ItemsSource = EffectHarmonic.NaturalFrequencies
                .Select(f => $"{key}({f[0]})").ToArray();
            dataCombo.IsEnabled = true;
            dataCombo.SelectedIndex = Math.Clamp(data, 0, EffectHarmonic.NaturalFrequencies.Length - 1);
        }

        var radios = new List<RadioButton>();
        foreach (var (type, label) in Types)
        {
            var radio = EffectDialogButtons.Radio("harmonicType", label, type, type == initialType);
            if (type == EffectHarmonic.TypeNatural && !naturalValid) radio.IsEnabled = false;
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked == true) RefreshDataCombo(type, dataCombo.SelectedIndex < 0 ? initialData : dataCombo.SelectedIndex);
            };
            radios.Add(radio);
        }
        panel.Children.Add(DialogLayout.Section("Type of Harmonic", radios.ToArray()));
        panel.Children.Add(dataCombo);
        RefreshDataCombo(initialType, initialData);

        var ok = new Button { Content = "OK" };
        ok.Click += (_, _) =>
        {
            int type = EffectDialogButtons.SelectedValue(radios) ?? EffectHarmonic.TypeNatural;
            int data = type == EffectHarmonic.TypeNatural ? 0 : Math.Max(0, dataCombo.SelectedIndex);
            tcs.TrySetResult(new Result(new EffectHarmonic { Type = type, Data = data }));
            dialog.Close();
        };
        var clean = new Button { Content = "Clean", IsEnabled = current != null };
        clean.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        panel.Children.Add(EffectDialogButtons.Row(ok, clean, cancel));

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => radios[0].Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}

/// <summary>Grace note editor: fret + dead-note, beat
/// position (before/on), duration (64th/32nd/16th), dynamic
/// (ppp–fff) and transition (none/bend/slide/hammer). A new grace
/// starts on the note's own fret, as does.</summary>
public static class GraceDialog
{
    public sealed record Result(EffectGrace? Effect);

    public static Task<Result?> ShowAsync(Window owner, EffectGrace? current, int noteFret, int maxFret, bool percussion)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Grace Note Editor",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        var grace = current ?? new EffectGrace { Fret = noteFret };

        var fretRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fretRow.Children.Add(new TextBlock { Text = "Fret:", VerticalAlignment = VerticalAlignment.Center });
        var fretBox = new NumericUpDown
        {
            // Melodic tracks cap at the track's max fret; percussion
            // "frets" are GM pitches, so the full pitch range applies.
            Minimum = 0,
            Maximum = percussion ? 127 : Math.Max(0, maxFret),
            Value = Math.Clamp(grace.Fret, 0, percussion ? 127 : Math.Max(0, maxFret)),
            Width = DialogLayout.NumberWidth,
        };
        fretRow.Children.Add(fretBox);
        var deadBox = new CheckBox { Content = "Dead note", IsChecked = grace.Dead };
        panel.Children.Add(DialogLayout.Section("Note", fretRow, deadBox));

        var beforeBeat = EffectDialogButtons.Radio("gracePosition", "Before Beat", 0, !grace.OnBeat);
        var onBeat = EffectDialogButtons.Radio("gracePosition", "On Beat", 1, grace.OnBeat);
        panel.Children.Add(DialogLayout.Section("Position", beforeBeat, onBeat));

        var durationRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var durationRadios = new[]
        {
            EffectDialogButtons.Radio("graceDuration", "64th", EffectGrace.DurationSixtyFourth, grace.Duration == EffectGrace.DurationSixtyFourth),
            EffectDialogButtons.Radio("graceDuration", "32nd", EffectGrace.DurationThirtySecond, grace.Duration == EffectGrace.DurationThirtySecond),
            EffectDialogButtons.Radio("graceDuration", "16th", EffectGrace.DurationSixteenth, grace.Duration == EffectGrace.DurationSixteenth),
        };
        foreach (var radio in durationRadios) durationRow.Children.Add(radio);
        panel.Children.Add(DialogLayout.Section("Duration", durationRow));

        var dynamicGrid = new UniformGrid { Columns = 2 };
        var dynamicRadios = new List<RadioButton>();
 // arrangement: ppp/mf, pp/f, p/ff, mp/fff.
        foreach (int index in new[] { 0, 4, 1, 5, 2, 6, 3, 7 })
        {
            var (name, velocity) = Dynamics.Levels[index];
            var radio = new RadioButton
            {
                GroupName = "graceDynamic",
                Tag = velocity,
                IsChecked = grace.Dynamic == velocity,
                Content = new TextBlock
                {
                    Text = name,
                    FontWeight = FontWeight.Bold,
                    FontStyle = FontStyle.Italic,
                },
            };
            dynamicRadios.Add(radio);
            dynamicGrid.Children.Add(radio);
        }
        panel.Children.Add(DialogLayout.Section("Dynamic", dynamicGrid));

        var transitionRadios = new[]
        {
            EffectDialogButtons.Radio("graceTransition", "None", EffectGrace.TransitionNone, grace.Transition == EffectGrace.TransitionNone),
            EffectDialogButtons.Radio("graceTransition", "Bend", EffectGrace.TransitionBend, grace.Transition == EffectGrace.TransitionBend),
            EffectDialogButtons.Radio("graceTransition", "Slide", EffectGrace.TransitionSlide, grace.Transition == EffectGrace.TransitionSlide),
            EffectDialogButtons.Radio("graceTransition", "Hammer", EffectGrace.TransitionHammer, grace.Transition == EffectGrace.TransitionHammer),
        };
        panel.Children.Add(DialogLayout.Section("Transition", transitionRadios));

        var ok = new Button { Content = "OK" };
        ok.Click += (_, _) =>
        {
            var edited = new EffectGrace
            {
                Fret = (int)(fretBox.Value ?? 0),
                Dead = deadBox.IsChecked == true,
                OnBeat = onBeat.IsChecked == true,
                Duration = EffectDialogButtons.SelectedValue(durationRadios) ?? EffectGrace.DurationSixteenth,
                Dynamic = EffectDialogButtons.SelectedValue(dynamicRadios) ?? Velocities.Default,
                Transition = EffectDialogButtons.SelectedValue(transitionRadios) ?? EffectGrace.TransitionNone,
            };
            tcs.TrySetResult(new Result(edited));
            dialog.Close();
        };
        var clean = new Button { Content = "Clean" };
        clean.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        panel.Children.Add(EffectDialogButtons.Row(ok, clean, cancel));

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => fretBox.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}

/// <summary>Trill editor: the fret trilled to and the
/// trill speed as a duration (64th–quarter). A new trill starts on the
/// note's own fret with a sixteenth speed, as does.</summary>
public static class TrillDialog
{
    public sealed record Result(EffectTrill? Effect);

    private static readonly (string Label, int Value)[] Durations =
    {
        ("64th", Duration.SixtyFourth), ("32nd", Duration.ThirtySecond),
        ("16th", Duration.Sixteenth), ("8th", Duration.Eighth), ("Quarter", Duration.Quarter),
    };

    public static Task<Result?> ShowAsync(Window owner, EffectTrill? current, int noteFret, int maxFret)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Trill Editor",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        int initialFret = current?.Fret ?? noteFret;
        int initialDuration = current?.Duration.Value ?? Duration.Sixteenth;

        var fretRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fretRow.Children.Add(new TextBlock { Text = "Fret:", VerticalAlignment = VerticalAlignment.Center });
        var fretBox = new NumericUpDown
        {
            Minimum = 0,
            Maximum = Math.Max(0, maxFret),
            Value = Math.Clamp(initialFret, 0, Math.Max(0, maxFret)),
            Width = DialogLayout.NumberWidth,
        };
        fretRow.Children.Add(fretBox);
        panel.Children.Add(DialogLayout.Section("Note", fretRow));

        var durationRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var durationRadios = Durations
            .Select(d => EffectDialogButtons.Radio("trillDuration", d.Label, d.Value, initialDuration == d.Value))
            .ToArray();
        foreach (var radio in durationRadios) durationRow.Children.Add(radio);
        panel.Children.Add(DialogLayout.Section("Duration", durationRow));

        var ok = new Button { Content = "OK" };
        ok.Click += (_, _) =>
        {
            var duration = current?.Duration.Clone() ?? new Duration();
            duration.Value = EffectDialogButtons.SelectedValue(durationRadios) ?? Duration.Sixteenth;
            tcs.TrySetResult(new Result(new EffectTrill
            {
                Fret = (int)(fretBox.Value ?? 0),
                Duration = duration,
            }));
            dialog.Close();
        };
        var clean = new Button { Content = "Clean" };
        clean.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        panel.Children.Add(EffectDialogButtons.Row(ok, clean, cancel));

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => fretBox.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}

/// <summary>Tremolo picking editor: the
/// picking speed as a duration — 32nd, 16th or 8th (default 8th).</summary>
public static class TremoloPickingDialog
{
    public sealed record Result(EffectTremoloPicking? Effect);

    private static readonly (string Label, int Value)[] Durations =
    {
        ("32nd", Duration.ThirtySecond), ("16th", Duration.Sixteenth), ("8th", Duration.Eighth),
    };

    public static Task<Result?> ShowAsync(Window owner, EffectTremoloPicking? current)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Tremolo Picking Editor",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        int initialDuration = current?.Duration.Value ?? Duration.Eighth;

        var durationRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var durationRadios = Durations
            .Select(d => EffectDialogButtons.Radio("tremoloPickingDuration", d.Label, d.Value, initialDuration == d.Value))
            .ToArray();
        foreach (var radio in durationRadios) durationRow.Children.Add(radio);
        panel.Children.Add(DialogLayout.Section("Duration", durationRow));

        var ok = new Button { Content = "OK" };
        ok.Click += (_, _) =>
        {
            var duration = current?.Duration.Clone() ?? new Duration();
            duration.Value = EffectDialogButtons.SelectedValue(durationRadios) ?? Duration.Eighth;
            tcs.TrySetResult(new Result(new EffectTremoloPicking { Duration = duration }));
            dialog.Close();
        };
        var clean = new Button { Content = "Clean" };
        clean.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(null));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            dialog.Close();
        };
        panel.Children.Add(EffectDialogButtons.Row(ok, clean, cancel));

        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(null);
        dialog.Opened += (_, _) => durationRadios[0].Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
