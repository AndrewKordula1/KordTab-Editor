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

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

#if KORDTAB_MIDI2
using System.Linq;
using Windows.Devices.Midi2;
using Windows.Devices.Midi2.Enumeration;
#endif

namespace KordTab.Midi;

/// <summary>
/// Picks the best available MIDI output for live playback, by platform.
/// Order: on Windows, Windows MIDI Services (UMP-native) when the Midi2
/// package is enabled and an endpoint exists, else DryWetMidi (MIDI 1.0);
/// on Linux, ALSA UMP then DryWetMidi; on macOS, Core MIDI UMP then
/// DryWetMidi. Returns null when no output is available anywhere — the
/// caller must show a clear message instead of crashing.
///
/// The Windows enumeration uses MidiEndpointDeviceInformation.FindAll
/// (synchronous, per the microsoft/MIDI static-enum-endpoints sample) and
/// takes the first standard endpoint. The endpoint's device id is
/// EndpointDeviceId (not Id). If enumeration finds nothing or throws,
/// DryWetMidi is the fallback.
/// </summary>
public static class MidiOutputFactory
{
    /// <summary>Protocol label for an output: "MIDI 2.0" for the UMP
    /// transports (Windows MIDI Services, ALSA UMP, Core MIDI UMP),
    /// "MIDI 1.0" for the DryWetMidi fallback and "Built-in Synth"
    /// for the in-process FluidSynth. Determined from the transport
    /// type, never from the name.</summary>
    public static string ProtocolLabel(IMidiOut output)
        => output switch
        {
            DryWetMidiOut => "MIDI 1.0",
            FluidSynthOut => BuiltInSynthProtocol,
            _ => "MIDI 2.0",
        };

    /// <summary>The Built-in Synth's entry in the output list: the
    /// name/protocol pair the MIDI Output dialog shows and the
    /// settings file stores.</summary>
    public const string BuiltInSynthName = "FluidSynth";
    public const string BuiltInSynthProtocol = "Built-in Synth";
    public static readonly AvailableMidiOutput BuiltInSynthOutput = new(BuiltInSynthName, BuiltInSynthProtocol);

    /// <summary>One MIDI output available on this machine, for the MIDI
    /// Output dialog: its display name and its protocol ("MIDI 2.0" for UMP
    /// transports, "MIDI 1.0" for DryWetMidi devices).</summary>
    public sealed record AvailableMidiOutput(string Name, string Protocol);

    /// <summary>Lists the MIDI outputs available on this machine, in the
    /// same preference order <see cref="CreateDefault"/> uses (UMP transports
    /// first, then DryWetMidi devices). Never throws; returns an empty list
    /// when nothing is available. The UMP transports that expose no endpoint
    /// list (ALSA, Core MIDI) contribute a single entry each, named after
    /// the transport.</summary>
    public static IReadOnlyList<AvailableMidiOutput> ListAvailableOutputs()
    {
        var list = new List<AvailableMidiOutput>();
        // The Built-in Synth is always listed: it is part of the app,
        // not a device, so there is nothing to probe — when its
        // library or SoundFont is missing, choosing it still works
        // and Play reports exactly what is missing. Automatic never
        // selects it (see CreateDefault); it is used only when the
        // user picks it here.
        list.Add(BuiltInSynthOutput);
#if KORDTAB_MIDI2
        foreach (var name in GetWindowsEndpointNames())
            list.Add(new AvailableMidiOutput(name, "MIDI 2.0"));
#endif
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var alsa = new AlsaUmpOut();
            try
            {
                if (alsa.IsAvailable)
                    list.Add(new AvailableMidiOutput(alsa.Name, "MIDI 2.0"));
            }
            finally { alsa.Dispose(); }
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            try
            {
                var core = new CoreMidiOut();
                try
                {
                    if (core.IsAvailable)
                        list.Add(new AvailableMidiOutput(core.Name, "MIDI 2.0"));
                }
                finally { core.Dispose(); }
            }
            catch (PlatformNotSupportedException) { }
            catch (DllNotFoundException) { }
        }
        foreach (var name in DryWetMidiOut.GetAvailableDeviceNames())
            list.Add(new AvailableMidiOutput(name, "MIDI 1.0"));
        return list;
    }

    /// <summary>
    /// Creates the output the user picked in Tools > MIDI Output…, or the
    /// best available output when <paramref name="preferred"/> is null
    /// (Automatic) or the picked output is no longer available. The pick
    /// is matched by name + protocol against the same transports
    /// <see cref="ListAvailableOutputs"/> enumerates: a specific
    /// DryWetMidi device by name (MIDI 1.0), a specific Windows MIDI
    /// Services endpoint by name (MIDI 2.0, Windows only), or the single
    /// ALSA / Core MIDI UMP transport (MIDI 2.0 — those transports expose
    /// no per-endpoint choice).
    /// </summary>
    /// <summary>Set by <see cref="CreatePreferred"/> when an explicit
    /// pick could not be created and a different output was
    /// substituted: a sentence naming both, for the status line.
    /// Null when the pick was honoured (or none was given) — the
    /// substitution is never silent.</summary>
    public static string? LastFallbackNote { get; private set; }

    public static IMidiOut? CreatePreferred(AvailableMidiOutput? preferred, string? soundFontPath = null)
    {
        LastFallbackNote = null;
        if (preferred is not null)
        {
            // The Built-in Synth is returned unstarted: it reports
            // unavailable until EnsureStarted runs, so the usual
            // availability check below would mistake it for a dead
            // device and fall back. The caller starts it and
            // surfaces FluidSynthOut.LastError when it cannot run.
            if (preferred.Protocol == BuiltInSynthProtocol)
                return new FluidSynthOut(soundFontPath);
            var chosen = TryCreate(preferred);
            if (chosen is not null && chosen.IsAvailable)
                return chosen;
            chosen?.Dispose();
            var fallback = CreateDefault();
            LastFallbackNote = fallback != null
                ? $"MIDI output “{preferred.Name}” is not available — playing on {fallback.Name} instead."
                : $"MIDI output “{preferred.Name}” is not available, and no other output could be opened.";
            return fallback;
        }
        return CreateDefault();
    }

    private static IMidiOut? TryCreate(AvailableMidiOutput output)
    {
        try
        {
            if (output.Protocol == "MIDI 1.0")
                return new DryWetMidiOut(output.Name);
            if (output.Protocol == "MIDI 2.0")
            {
#if KORDTAB_MIDI2
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return TryCreateWindowsMidiServices(output.Name);
#endif
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    return new AlsaUmpOut();
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    return new CoreMidiOut();
            }
        }
        catch (Exception)
        {
            // Transport construction failed (missing native library, no
            // MIDI subsystem…): the caller falls back to the default.
            return null;
        }
        return null;
    }

    /// <summary>Creates the best available output, or null when none exists.</summary>
    public static IMidiOut? CreateDefault()
    {
#if KORDTAB_MIDI2
        var windowsOut = TryCreateWindowsMidiServices();
        if (windowsOut is not null && windowsOut.IsAvailable)
            return windowsOut;
        windowsOut?.Dispose();
#endif

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var alsa = new AlsaUmpOut();
            if (alsa.IsAvailable)
                return alsa;
            alsa.Dispose();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            try
            {
                var core = new CoreMidiOut();
                if (core.IsAvailable)
                    return core;
                core.Dispose();
            }
            catch (PlatformNotSupportedException)
            {
                // Not macOS (should not happen given the OS check); fall through.
            }
            catch (DllNotFoundException)
            {
                // CoreMIDI absent; fall through to DryWetMidi.
            }
        }

        var dryWet = new DryWetMidiOut();
        if (dryWet.IsAvailable)
            return dryWet;
        dryWet.Dispose();
        return null;
    }

#if KORDTAB_MIDI2
    /// <summary>Names of the Windows MIDI Services standard endpoints on
    /// this machine (MIDI 2.0). Never throws; empty when none exist.</summary>
    public static IReadOnlyList<string> GetWindowsEndpointNames()
    {
        try
        {
            return MidiEndpointDeviceInformation.FindAll(
                MidiEndpointDeviceInformationSortOrder.Name,
                MidiEndpointDeviceInformationFilters.AllStandardEndpoints)
                .Select(e => e.Name).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static IMidiOut? TryCreateWindowsMidiServices()
        => TryCreateWindowsMidiServices(null);

    /// <summary>Creates a Windows MIDI Services output for the endpoint
    /// named <paramref name="endpointName"/> (the first endpoint when
    /// null — the <see cref="CreateDefault"/> behaviour).</summary>
    private static IMidiOut? TryCreateWindowsMidiServices(string? endpointName)
    {
        try
        {
            var endpoints = MidiEndpointDeviceInformation.FindAll(
                MidiEndpointDeviceInformationSortOrder.Name,
                MidiEndpointDeviceInformationFilters.AllStandardEndpoints);
            var match = endpointName is null
                ? endpoints.FirstOrDefault()
                : endpoints.FirstOrDefault(e => e.Name == endpointName);
            if (match is null)
                return null;
            var transport = new WindowsMidiServicesOut(match.EndpointDeviceId);
            // The transport connects lazily on first send, so IsAvailable
            // is false until it connects. Connect now so CreateDefault's
            // availability check is meaningful; when the endpoint cannot
            // be opened, fall back to DryWetMidi instead of failing
            // mid-playback.
            if (!transport.TryConnect())
            {
                transport.Dispose();
                return null;
            }
            return transport;
        }
        catch (Exception)
        {
            // Enumeration or transport unavailable; caller falls back.
            return null;
        }
    }
#endif
}
