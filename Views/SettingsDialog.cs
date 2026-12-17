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

// KordTab Editor — Settings dialog.
//
// Tools > Settings… — the app's preferences that have a home in the
// UI: the theme (System / Light / Dark, applied live while picking),
// the autosave toggle, the reopen-last-file toggle and the
// SoundFont for the Built-in Synth output. (The rest of
// the settings — metronome, count-down, MIDI output, zoom, recent
// files — are set where they are used and simply persist.) The
// dialog also shows, read-only, where the settings file and the
// recovery copy live. Plain Avalonia Fluent2 controls, no custom
// styling — only the music engraving canvas is white/black.

using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace KordTab.Views;

public static class SettingsDialog
{
    /// <summary>The dialog's outcome: the settings as the user left
    /// them. (The caller writes them to the settings file.)
    /// SoundFontPath is null when the field is left empty, meaning
    /// auto-detect.</summary>
    public sealed record Result(bool AutosaveEnabled, string Theme, bool ReopenLastFile, string? SoundFontPath);

    /// <summary>Maps a stored theme name to an Avalonia variant:
    /// "Light" / "Dark" / "Sepia" (the custom variant in
    /// <see cref="AppTheme"/>), anything else follows the system.</summary>
    public static ThemeVariant ThemeVariantFor(string theme) => theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        "Sepia" => AppTheme.Sepia,
        _ => ThemeVariant.Default,
    };

    private static void ApplyTheme(string theme)
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = ThemeVariantFor(theme);
    }

    /// <summary>Shows the dialog, pre-set to the current settings.
    /// <paramref name="soundFontPath"/> is the configured SoundFont
    /// (null = auto-detect) and <paramref name="autoDetectedFontPath"/>
    /// the font auto-detection currently finds, shown as the hint
    /// while the field is empty. <paramref name="loadedFontPath"/>
    /// is the font the running built-in synth actually has loaded
    /// (null before it has ever started): while the field still
    /// names that same font, the caption reports it as loaded —
    /// the ground truth — instead of what would be resolved.
    /// Returns the new settings, or null when the user cancels (in
    /// which case any live theme preview is reverted).</summary>
    public static Task<Result?> ShowAsync(
        Window owner, bool autosaveEnabled, string theme, bool reopenLastFile, string dataDirectory,
        string? soundFontPath = null, string? autoDetectedFontPath = null, string? loadedFontPath = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var originalTheme = theme is "Light" or "Dark" or "Sepia" ? theme : "System";
        var tcs = new TaskCompletionSource<Result?>();
        var dialog = new Window
        {
            Title = "Settings",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Spacing = DialogLayout.GroupGap, Margin = DialogLayout.PanelMargin };

        var themeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        themeRow.Children.Add(new TextBlock
        {
            Text = "Theme:",
            VerticalAlignment = VerticalAlignment.Center,
        });
        var themePicker = new ComboBox
        {
            ItemsSource = new[] { "System", "Light", "Dark", "Sepia" },
            SelectedItem = originalTheme,
            MinWidth = 140,
        };
        themeRow.Children.Add(themePicker);
        panel.Children.Add(themeRow);
        // Picking a theme applies it at once so the user sees what
        // they are choosing; cancelling the dialog puts it back.
        themePicker.SelectionChanged += (_, _) =>
        {
            if (themePicker.SelectedItem is string picked)
                ApplyTheme(picked);
        };

        var autosave = new CheckBox
        {
            Content = "Autosave my work (recovery copy)",
            IsChecked = autosaveEnabled,
        };
        panel.Children.Add(autosave);
        panel.Children.Add(new TextBlock
        {
            Text = "While a song has unsaved changes, KordTab keeps a recovery copy up to date — "
                 + "it never overwrites your file. If the app closes without saving, the next "
                 + "launch offers to recover the copy; saving or discarding removes it.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.75,
        });

        var reopen = new CheckBox
        {
            Content = "Reopen the last file on startup",
            IsChecked = reopenLastFile,
        };
        panel.Children.Add(reopen);

        // SoundFont for the Built-in Synth output: a path the user
        // picks from the fonts already on their system (KordTab
        // bundles none). Empty = auto-detect in the standard
        // locations; the caption shows what will be used — or,
        // while the synth is running, what it has actually loaded.
        var fontPathBox = new TextBox
        {
            Text = soundFontPath ?? "",
            PlaceholderText = "Auto-detect (leave empty)",
        };
        var fontBrowse = new Button { Content = "Browse…" };
        var fontRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(fontPathBox, 0);
        Grid.SetColumn(fontBrowse, 1);
        fontRow.Children.Add(fontPathBox);
        fontRow.Children.Add(fontBrowse);
        panel.Children.Add(DialogLayout.Group("SoundFont — built-in synth", fontRow));
        var fontCaption = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.75,
        };
        void UpdateFontCaption()
        {
            var text = fontPathBox.Text?.Trim();
            // Ground truth first: while the field still names the
            // font the running synth has actually loaded (directly,
            // or via auto-detection when the field is empty), the
            // caption says so — what IS loaded beats what the
            // locator/settings would resolve.
            var effective = string.IsNullOrEmpty(text) ? autoDetectedFontPath : text;
            if (loadedFontPath is not null && effective is not null
                && string.Equals(effective, loadedFontPath, StringComparison.OrdinalIgnoreCase))
            {
                fontCaption.Text = $"Loaded: {Path.GetFileName(loadedFontPath)}";
                return;
            }
            fontCaption.Text = string.IsNullOrEmpty(text)
                ? autoDetectedFontPath is not null
                    ? $"Auto-detected: {autoDetectedFontPath}"
                    : "No soundfont found in the standard locations — browse to a .sf2 file you have."
                : File.Exists(text)
                    ? $"Using: {Path.GetFileName(text)}"
                    : $"File not found: {text}";
        }
        UpdateFontCaption();
        fontPathBox.TextChanged += (_, _) => UpdateFontCaption();
        panel.Children.Add(fontCaption);
        fontBrowse.Click += async (_, _) =>
        {
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a SoundFont",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("SoundFont files (*.sf2, *.sf3)")
                    {
                        Patterns = new[] { "*.sf2", "*.sf3" },
                    },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } },
                },
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is string picked)
                fontPathBox.Text = picked;
        };

        panel.Children.Add(new TextBlock
        {
            Text = "Settings and the recovery copy live in:\n" + dataDirectory,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.75,
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = DialogLayout.ButtonSpacing,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "OK", IsDefault = true };
        ok.Click += (_, _) =>
        {
            tcs.TrySetResult(new Result(
                autosave.IsChecked == true,
                themePicker.SelectedItem as string ?? "System",
                reopen.IsChecked == true,
                string.IsNullOrWhiteSpace(fontPathBox.Text) ? null : fontPathBox.Text.Trim()));
            dialog.Close();
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.Closed += (_, _) =>
        {
            // Cancel / Esc / window close: undo the live theme preview.
            if (tcs.TrySetResult(null))
                ApplyTheme(originalTheme);
        };
        // Open with the first field (the theme picker) focused.
        dialog.Opened += (_, _) => themePicker.Focus();
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
