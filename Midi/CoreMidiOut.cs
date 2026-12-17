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
using System.Runtime.InteropServices;
using System.Threading;

namespace KordTab.Midi;

/// <summary>
/// macOS Core MIDI UMP transport, via P/Invoke to CoreMIDI
/// (/System/Library/Frameworks/CoreMIDI.framework).
///
/// How it works: a MIDI client + output port are created, the first
/// destination (index 0) is used, and each UMP packet is sent as one
/// <c>MIDIEventList</c> (protocol = 2, i.e. MIDI 2.0) via
/// <c>MIDISendEventList</c>. The MIDIEventList buffer is built manually:
/// protocol (UInt32) + numPackets (UInt32), then one packet: timestamp
/// (UInt64, 0 = now) + wordCount (UInt32) + the packet's words.
///
/// ============================================================
/// UNTESTED on a real Mac.
/// ============================================================
/// This transport is developed without a macOS machine to run it on.
/// The P/Invoke declarations compile cross-platform (they are just
/// declarations), but the struct layouts, the MIDIEventList buffer
/// format, and the destination handling have not been verified
/// against CoreMIDI on macOS 14+ with a real destination.
/// </summary>
public sealed class CoreMidiOut : IMidiOut
{
    private const string CoreMidi = "/System/Library/Frameworks/CoreMIDI.framework/CoreMIDI";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8Encoding = 0x08000100; // kCFStringEncodingUTF8
    private const uint MidiProtocol2 = 2; // kMIDIProtocol_2_0

    private IntPtr _client = IntPtr.Zero;
    private IntPtr _port = IntPtr.Zero;
    private IntPtr _destination = IntPtr.Zero;
    private bool _disposed;

    /// <summary>Serializes SendUmp against Dispose: a send must
    /// never be in flight while the port/client are disposed.
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// Creates the transport. Throws <see cref="PlatformNotSupportedException"/>
    /// on any OS other than macOS. On macOS, if no client/port/destination
    /// can be created the instance is still constructed but
    /// <see cref="IsAvailable"/> is false.
    /// </summary>
    public CoreMidiOut()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            throw new PlatformNotSupportedException("Core MIDI requires macOS.");

        try
        {
            IntPtr name = CFStringCreateWithCString(IntPtr.Zero, "KordTab Editor", Utf8Encoding);
            try
            {
                if (MIDIClientCreate(name, IntPtr.Zero, IntPtr.Zero, out IntPtr client) != 0 || client == IntPtr.Zero)
                    return;
                _client = client;
            }
            finally
            {
                if (name != IntPtr.Zero) CFRelease(name);
            }

            IntPtr portName = CFStringCreateWithCString(IntPtr.Zero, "KordTab UMP Out", Utf8Encoding);
            try
            {
                if (MIDIOutputPortCreate(_client, portName, out IntPtr port) != 0 || port == IntPtr.Zero)
                    return;
                _port = port;
            }
            finally
            {
                if (portName != IntPtr.Zero) CFRelease(portName);
            }

            if (MIDIGetNumberOfDestinations() <= 0)
                return;
            _destination = MIDIGetDestination(0);
        }
        catch (DllNotFoundException)
        {
            // CoreMIDI absent (should not happen on macOS); stay unavailable.
            _client = IntPtr.Zero;
            _port = IntPtr.Zero;
            _destination = IntPtr.Zero;
        }
        catch (EntryPointNotFoundException)
        {
            _client = IntPtr.Zero;
            _port = IntPtr.Zero;
            _destination = IntPtr.Zero;
        }
    }

    public string Name => "Core MIDI UMP";

    public bool IsAvailable => !_disposed && _client != IntPtr.Zero && _port != IntPtr.Zero && _destination != IntPtr.Zero;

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
        if (_disposed) throw new ObjectDisposedException(nameof(CoreMidiOut));
        if (!IsAvailable)
            throw new InvalidOperationException("Core MIDI UMP output is not available.");

        int i = 0;
        while (i < words.Length)
        {
            int count = Ump.PacketWordCount(words[i]);
            if (i + count > words.Length)
                throw new ArgumentException("UMP word stream ends mid-packet.", nameof(words));
            SendPacket(words.Slice(i, count));
            i += count;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
        if (_disposed) return;
        _disposed = true;
        if (_port != IntPtr.Zero)
        {
            try { MIDIPortDispose(_port); } catch (Exception) { /* Best effort. */ }
            _port = IntPtr.Zero;
        }
        if (_client != IntPtr.Zero)
        {
            try { MIDIClientDispose(_client); } catch (Exception) { /* Best effort. */ }
            _client = IntPtr.Zero;
        }
        _destination = IntPtr.Zero;
        }
    }

    private void SendPacket(ReadOnlySpan<uint> packet)
    {
        // MIDIEventList: UInt32 protocol, UInt32 numPackets, then one
        // MIDIEventPacket: UInt64 timestamp, UInt32 wordCount, UInt32 words[].
        int byteCount = 4 + 4 + 8 + 4 + (packet.Length * 4);
        IntPtr buffer = Marshal.AllocHGlobal(byteCount);
        try
        {
            Marshal.WriteInt32(buffer, 0, (int)MidiProtocol2);
            Marshal.WriteInt32(buffer, 4, 1); // numPackets
            Marshal.WriteInt64(buffer, 8, 0); // timestamp: now
            Marshal.WriteInt32(buffer, 16, packet.Length);
            for (int i = 0; i < packet.Length; i++)
                Marshal.WriteInt32(buffer, 20 + (i * 4), (int)packet[i]);

            int status = MIDISendEventList(_port, _destination, buffer);
            if (status != 0)
                throw new InvalidOperationException($"Core MIDI MIDISendEventList failed (OSStatus={status}).");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport(CoreFoundation, EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc,
        [MarshalAs(UnmanagedType.LPStr)] string cStr, uint encoding);

    [DllImport(CoreFoundation, EntryPoint = "CFRelease")]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(CoreMidi, EntryPoint = "MIDIClientCreate")]
    private static extern int MIDIClientCreate(IntPtr name, IntPtr notifyProc, IntPtr notifyRefCon, out IntPtr outClient);

    [DllImport(CoreMidi, EntryPoint = "MIDIClientDispose")]
    private static extern int MIDIClientDispose(IntPtr client);

    [DllImport(CoreMidi, EntryPoint = "MIDIOutputPortCreate")]
    private static extern int MIDIOutputPortCreate(IntPtr client, IntPtr portName, out IntPtr outPort);

    [DllImport(CoreMidi, EntryPoint = "MIDIPortDispose")]
    private static extern int MIDIPortDispose(IntPtr port);

    [DllImport(CoreMidi, EntryPoint = "MIDIGetNumberOfDestinations")]
    private static extern int MIDIGetNumberOfDestinations();

    [DllImport(CoreMidi, EntryPoint = "MIDIGetDestination")]
    private static extern IntPtr MIDIGetDestination(int idx);

    [DllImport(CoreMidi, EntryPoint = "MIDISendEventList")]
    private static extern int MIDISendEventList(IntPtr port, IntPtr dest, IntPtr evtlist);
}
