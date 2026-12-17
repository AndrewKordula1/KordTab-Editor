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

// KordTab Editor — FluidSynth native bindings (built-in synth).
//
// A hand-rolled, minimal P/Invoke surface over libfluidsynth — just
// the calls the built-in synth output needs (settings / synth
// lifecycle, SoundFont load/unload, the channel event calls, the
// audio driver, and the offline 16-bit renderer the test probe uses).
// No NuGet dependency: the library itself is a system component
// (Linux: the fluidsynth package; Windows: fluidsynth.dll placed
// beside the executable), loaded dynamically so the app runs fine —
// on its external MIDI outputs — when it is absent.
//
// Loading: a DllImportResolver probes the app base directory first
// (a fluidsynth.dll dropped beside the exe wins), then the usual
// system library names for the platform. When nothing loads,
// <see cref="IsAvailable"/> is false and the caller reports
// <see cref="MissingLibraryMessage"/> instead of failing.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace KordTab.Midi;

/// <summary>The FluidSynth C API subset used by
/// <see cref="FluidSynthEngine"/>, plus dynamic loading of the
/// native library. All functions use the Cdecl convention of the
/// FluidSynth 2.x API; FLUID_OK is 0 and FLUID_FAILED is -1.</summary>
internal static class FluidSynthNative
{
    private const string LibraryName = "fluidsynth";

    static FluidSynthNative()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(FluidSynthNative).Assembly, ResolveLibrary);
        }
        catch (InvalidOperationException)
        {
            // A resolver is already registered for this assembly;
            // default probing then applies, which still finds the
            // system library under its standard names on most setups.
        }
    }

    /// <summary>Probes the app base directory, then the platform's
    /// system library names. Returning IntPtr.Zero hands the load
    /// back to the runtime's default search.</summary>
    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName) return IntPtr.Zero;

        string[] baseFiles;
        string[] systemNames;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            baseFiles = new[] { "fluidsynth.dll" };
            systemNames = new[] { "fluidsynth.dll" };
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            baseFiles = new[] { "libfluidsynth.dylib" };
            systemNames = new[] { "libfluidsynth.dylib", "libfluidsynth.3.dylib", "libfluidsynth.2.dylib" };
        }
        else
        {
            baseFiles = new[] { "libfluidsynth.so", "libfluidsynth.so.3", "libfluidsynth.so.2" };
            systemNames = new[] { "libfluidsynth.so.3", "libfluidsynth.so.2", "libfluidsynth.so" };
        }

        string baseDir = AppContext.BaseDirectory;
        foreach (var file in baseFiles)
        {
            var path = Path.Combine(baseDir, file);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                return handle;
        }
        foreach (var name in systemNames)
        {
            if (NativeLibrary.TryLoad(name, out var handle))
                return handle;
        }
        return IntPtr.Zero;
    }

    private static bool? _availableCache;
    private static readonly object _availableLock = new();

    /// <summary>True when libfluidsynth loads and answers. Probed
    /// once (a settings object is created and destroyed) and cached;
    /// never throws. The probe and cache are serialized (the cache
    /// was an unsynchronized bool? read/written from the UI
    /// thread and the synth-start path).</summary>
    public static bool IsAvailable
    {
        get
        {
            lock (_availableLock)
            {
                if (_availableCache is bool cached) return cached;
                bool ok;
                try
                {
                    var settings = NewSettings();
                    ok = settings != IntPtr.Zero;
                    if (ok) DeleteSettings(settings);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    ok = false;
                }
                _availableCache = ok;
                return ok;
            }
        }
    }

    /// <summary>What to tell the user when the library cannot be
    /// loaded on this platform.</summary>
    public static string MissingLibraryMessage
    {
        get
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return "Built-in Synth needs fluidsynth.dll, which was not found. "
                     + "Place fluidsynth.dll beside KordTab.exe, or pick an external MIDI output instead.";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return "Built-in Synth needs the FluidSynth library, which was not found. "
                     + "Install FluidSynth (for example: brew install fluid-synth), or pick an external MIDI output instead.";
            return "Built-in Synth needs the FluidSynth library, which was not found. "
                 + "Install the fluidsynth package (libfluidsynth), or pick an external MIDI output instead.";
        }
    }

    // ---- Settings / synth lifecycle ----

    [DllImport(LibraryName, EntryPoint = "new_fluid_settings", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NewSettings();

    [DllImport(LibraryName, EntryPoint = "delete_fluid_settings", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DeleteSettings(IntPtr settings);

    [DllImport(LibraryName, EntryPoint = "fluid_settings_setstr", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int SettingsSetStr(IntPtr settings, string name, string value);

    [DllImport(LibraryName, EntryPoint = "fluid_settings_setint", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int SettingsSetInt(IntPtr settings, string name, int value);

    [DllImport(LibraryName, EntryPoint = "fluid_settings_setnum", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int SettingsSetNum(IntPtr settings, string name, double value);

    [DllImport(LibraryName, EntryPoint = "new_fluid_synth", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NewSynth(IntPtr settings);

    [DllImport(LibraryName, EntryPoint = "delete_fluid_synth", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DeleteSynth(IntPtr synth);

    // ---- SoundFonts ----

    [DllImport(LibraryName, EntryPoint = "fluid_synth_sfload", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SynthSfLoadBytes(IntPtr synth, byte[] filename, int resetPresets);

    /// <summary>Loads a SoundFont; returns its id (&gt;= 0) or -1
    /// (FLUID_FAILED). The path is marshaled as UTF-8 bytes (the old
    /// CharSet.Ansi signature mangled paths containing
    /// characters outside the Windows ANSI codepage).</summary>
    public static int SynthSfLoad(IntPtr synth, string filename, int resetPresets)
    {
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(filename) + 1];
        System.Text.Encoding.UTF8.GetBytes(filename, bytes);
        return SynthSfLoadBytes(synth, bytes, resetPresets);
    }

    [DllImport(LibraryName, EntryPoint = "fluid_synth_sfunload", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthSfUnload(IntPtr synth, int sfontId, int resetPresets);

    // ---- Channel events ----

    [DllImport(LibraryName, EntryPoint = "fluid_synth_noteon", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthNoteOn(IntPtr synth, int channel, int key, int velocity);

    [DllImport(LibraryName, EntryPoint = "fluid_synth_noteoff", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthNoteOff(IntPtr synth, int channel, int key);

    [DllImport(LibraryName, EntryPoint = "fluid_synth_cc", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthCc(IntPtr synth, int channel, int controller, int value);

    [DllImport(LibraryName, EntryPoint = "fluid_synth_program_select", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthProgramSelect(IntPtr synth, int channel, int sfontId, int bank, int preset);

    [DllImport(LibraryName, EntryPoint = "fluid_synth_program_change", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthProgramChange(IntPtr synth, int channel, int program);

    /// <summary>Pitch bend: the raw 14-bit MIDI value (0..16383, centre 8192),
    /// exactly as it arrives in the MIDI byte stream.</summary>
    [DllImport(LibraryName, EntryPoint = "fluid_synth_pitch_bend", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthPitchBend(IntPtr synth, int channel, int value14);

    [DllImport(LibraryName, EntryPoint = "fluid_synth_all_sounds_off", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthAllSoundsOff(IntPtr synth, int channel);

    // ---- Audio driver ----

    [DllImport(LibraryName, EntryPoint = "new_fluid_audio_driver", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NewAudioDriver(IntPtr settings, IntPtr synth);

    [DllImport(LibraryName, EntryPoint = "delete_fluid_audio_driver", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DeleteAudioDriver(IntPtr driver);

    // ---- Offline rendering (test probe) ----

    /// <summary>Renders <paramref name="len"/> frames (samples per
    /// channel) of interleaved stereo 16-bit audio: left samples go
    /// to lout + loff + n*lincr, right to rout + roff + n*rincr.</summary>
    [DllImport(LibraryName, EntryPoint = "fluid_synth_write_s16", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SynthWriteS16(IntPtr synth, int len, IntPtr lout, int loff, int lincr, IntPtr rout, int roff, int rincr);
}
