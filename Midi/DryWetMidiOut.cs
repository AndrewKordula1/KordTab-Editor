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
using System.Linq;
using System.Threading;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace KordTab.Midi;

/// <summary>
/// MIDI 1.0 live output via DryWetMidi (<see cref="OutputDevice"/>).
/// This is the cross-platform playback path and the one exercised on Linux:
/// incoming UMP words are converted to MIDI 1.0 bytes by
/// <see cref="UmpToMidi1"/> and sent as DryWetMidi events.
///
/// Behaviour when no MIDI device exists: the constructor does NOT throw;
/// <see cref="IsAvailable"/> is false and <see cref="Name"/> reports that.
/// <see cref="SendUmp"/> throws <see cref="InvalidOperationException"/>
/// when unavailable — callers must check <see cref="IsAvailable"/> first.
/// </summary>
public sealed class DryWetMidiOut : IMidiOut
{
    private OutputDevice? _device;
    private bool _disposed;

    /// <summary>Serializes SendUmp against Dispose: Dispose nulls
    /// the device, and a send must never observe it mid-teardown.
    /// </summary>
    private readonly object _sync = new();

    /// <summary>Opens the default output device (the first one DryWetMidi reports).</summary>
    public DryWetMidiOut() : this(null)
    {
    }

    /// <summary>Opens the output device with the given name, or the default when <paramref name="deviceName"/> is null.</summary>
    public DryWetMidiOut(string? deviceName)
    {
        try
        {
            _device = deviceName is null
                ? OutputDevice.GetAll().FirstOrDefault()
                : OutputDevice.GetAll().FirstOrDefault(d => d.Name == deviceName);
        }
        catch (Exception)
        {
            // No MIDI subsystem / no devices: report unavailable, never throw here.
            _device = null;
        }
    }

    public string Name => _device?.Name ?? "DryWetMidi (no output device)";

    /// <summary>Total UMP messages the MIDI 1.0 conversion dropped
    /// across all sends (messages with no 1.0 equivalent). Always 0
    /// for the current renderer; kept visible so a future renderer
    /// change can't start dropping silently.</summary>
    public long UmpDroppedCount { get; private set; }

    public bool IsAvailable => _device is not null && !_disposed;

    /// <summary>Names of all output devices DryWetMidi can see (empty when none).</summary>
    public static IReadOnlyList<string> GetAvailableDeviceNames()
    {
        try
        {
            return OutputDevice.GetAll().Select(d => d.Name).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    public void SendUmp(ReadOnlySpan<uint> words)
    {
        lock (_sync)
        {
            SendUmpLocked(words);
        }
    }

    /// <summary>Bounded best-effort send (see
    /// <see cref="IMidiOut.TrySendUmp"/>): waits at most
    /// <paramref name="timeoutMs"/> for the send lock, then sends.
    /// False when the packet was skipped.</summary>
    public bool TrySendUmp(ReadOnlySpan<uint> words, int timeoutMs)
    {
        if (!Monitor.TryEnter(_sync, Math.Max(0, timeoutMs))) return false;
        try
        {
            SendUmpLocked(words);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void SendUmpLocked(ReadOnlySpan<uint> words)
    {
        if (!IsAvailable || _device is null)
            throw new InvalidOperationException("No MIDI output device is available.");
        byte[] bytes = UmpToMidi1.ToBytes(words);
        UmpDroppedCount += UmpToMidi1.DroppedCount;
        foreach (var midiEvent in ParseMidi1Bytes(bytes))
            _device.SendEvent(midiEvent);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _device?.Dispose();
            _device = null;
        }
    }

    /// <summary>Parses a plain MIDI 1.0 byte stream (no running status) into DryWetMidi events.</summary>
    internal static IEnumerable<MidiEvent> ParseMidi1Bytes(ReadOnlySpan<byte> bytes)
    {
        var events = new List<MidiEvent>();
        int i = 0;
        while (i < bytes.Length)
        {
            byte status = bytes[i];
            if (status < 0x80)
            {
                // Stray data byte (should not happen from UmpToMidi1); skip it.
                i++;
                continue;
            }
            int high = status >> 4;
            int channel = status & 0x0F;
            switch (high)
            {
                case 0x8:
                    if (i + 2 >= bytes.Length) return events;
                    events.Add(new NoteOffEvent((SevenBitNumber)bytes[i + 1], (SevenBitNumber)bytes[i + 2]) { Channel = (FourBitNumber)channel });
                    i += 3;
                    break;
                case 0x9:
                    if (i + 2 >= bytes.Length) return events;
                    events.Add(new NoteOnEvent((SevenBitNumber)bytes[i + 1], (SevenBitNumber)bytes[i + 2]) { Channel = (FourBitNumber)channel });
                    i += 3;
                    break;
                case 0xA:
                    if (i + 2 >= bytes.Length) return events;
                    events.Add(new NoteAftertouchEvent((SevenBitNumber)bytes[i + 1], (SevenBitNumber)bytes[i + 2]) { Channel = (FourBitNumber)channel });
                    i += 3;
                    break;
                case 0xB:
                    if (i + 2 >= bytes.Length) return events;
                    events.Add(new ControlChangeEvent((SevenBitNumber)bytes[i + 1], (SevenBitNumber)bytes[i + 2]) { Channel = (FourBitNumber)channel });
                    i += 3;
                    break;
                case 0xC:
                    if (i + 1 >= bytes.Length) return events;
                    events.Add(new ProgramChangeEvent((SevenBitNumber)bytes[i + 1]) { Channel = (FourBitNumber)channel });
                    i += 2;
                    break;
                case 0xD:
                    if (i + 1 >= bytes.Length) return events;
                    events.Add(new ChannelAftertouchEvent((SevenBitNumber)bytes[i + 1]) { Channel = (FourBitNumber)channel });
                    i += 2;
                    break;
                case 0xE:
                    if (i + 2 >= bytes.Length) return events;
                    int bend14 = (bytes[i + 2] << 7) | bytes[i + 1];
                    events.Add(new PitchBendEvent((ushort)bend14) { Channel = (FourBitNumber)channel });
                    i += 3;
                    break;
                default:
                    // System messages are not produced by UmpToMidi1 for channel
                    // output; skip the status byte rather than desyncing.
                    i++;
                    break;
            }
        }
        return events;
    }
}
