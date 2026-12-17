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
/// Linux ALSA UMP transport via P/Invoke to libasound.so.2 (ALSA sequencer
/// UMP API).
///
/// How it works (verified against the ALSA headers,
/// /usr/include/alsa/seq.h and seq_event.h — libasound 1.2.x):
///   * <c>snd_seq_open("default", OUTPUT)</c> opens the sequencer.
///   * The client is switched to UMP MIDI 2.0 mode with
///     <c>snd_seq_client_info_set_midi_version(info, 2)</c> +
///     <c>snd_seq_set_client_info</c>; without that step the kernel treats
///     the client as legacy and ignores UMP events (see the kernel's
///     CONFIG_SND_SEQ_UMP notes: the client must declare the new protocol).
///   * Each UMP packet is sent as one <c>snd_seq_ump_event_t</c> (32 bytes:
///     type/flags/tag/queue, timestamp, source/dest addresses, ump[4])
///     via <c>snd_seq_ump_event_output</c>, with
///     <c>SNDRV_SEQ_EVENT_UMP = (1&lt;&lt;5)</c> in flags and type = 0
///     (unused for UMP), queue = SND_SEQ_QUEUE_DIRECT (253), destination =
///     subscribers (client 254, port 255).
///
/// ALSA UMP availability depends on the kernel and ALSA version: UMP
/// sequencer support needs kernel 6.5+ with CONFIG_SND_SEQ_UMP and
/// libasound 1.2.11+ (for snd_seq_ump_event_output). On older stacks
/// <c>snd_seq_open</c> still succeeds but UMP mode/event output fails, and
/// this class reports unavailable.
///
/// UNTESTED FOR SENDING: no UMP packet has been sent through this
/// class yet — so far it has only run where no ALSA sequencer device
/// exists (no /dev/snd/seq), which is why <see cref="IsAvailable"/>
/// reports false there. Sending still needs to be exercised against
/// a real sequencer (e.g. a UMP-capable USB device or the
/// snd-virmidi / UMP loopback) on a kernel with CONFIG_SND_SEQ_UMP.
/// </summary>
public sealed class AlsaUmpOut : IMidiOut
{
    private const string LibAsound = "libasound.so.2";

    // snd_seq_open streams / modes (alsa/seq.h)
    private const int OpenOutput = 1;

    // Port caps / types (alsa/seq.h)
    private const uint PortCapRead = 1 << 0;
    private const uint PortCapSubsRead = 1 << 5;
    private const uint PortCapUmpEndpoint = 1 << 9;
    private const uint PortTypeMidiGeneric = 1 << 1;
    private const uint PortTypeApplication = 1 << 20;

    private const int QueueDirect = 253;
    private const byte EventFlagUmp = 1 << 5; // SNDRV_SEQ_EVENT_UMP
    private const byte AddressSubscribersClient = 254;
    private const byte AddressSubscribersPort = 255;

    private IntPtr _seq = IntPtr.Zero;
    private int _port = -1;
    private volatile bool _disposed;
    private volatile int _availableCache = -1; // -1 unknown, 0 no, 1 yes

    /// <summary>Serializes SendUmp against Dispose (and the
    /// IsAvailable probe against itself): a send must never be in
    /// flight while the sequencer handle is closed, and two
    /// concurrent probes must not double-open it.</summary>
    private readonly object _sync = new();

    public string Name => "ALSA UMP (libasound sequencer)";

    /// <summary>
    /// True only if the ALSA sequencer actually opened. The probe
    /// result is cached; a sequencer that appears later needs a new
    /// instance. After the first probe the answer is read lock-free:
    /// the Play path polls this on the UI thread, and taking the send
    /// lock there could stall the UI behind a wedged send.
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            if (_disposed) return false;
            int cached = _availableCache;
            if (cached >= 0) return cached == 1;
            lock (_sync)
            {
                if (_disposed) return false;
                if (_availableCache < 0)
                    _availableCache = Probe() ? 1 : 0;
                return _availableCache == 1;
            }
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
        if (_disposed) throw new ObjectDisposedException(nameof(AlsaUmpOut));
        if (!EnsureOpen())
            throw new InvalidOperationException("ALSA sequencer is not available (no /dev/snd/seq or UMP not supported).");

        int i = 0;
        while (i < words.Length)
        {
            int count = Ump.PacketWordCount(words[i]);
            if (i + count > words.Length)
                throw new ArgumentException("UMP word stream ends mid-packet.", nameof(words));
            SendPacket(words.Slice(i, count));
            i += count;
        }
        Drain();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_seq != IntPtr.Zero)
            {
                try { snd_seq_close(_seq); } catch (Exception) { /* Best effort on teardown. */ }
                _seq = IntPtr.Zero;
            }
        }
    }

    private bool Probe()
    {
        // Open + close immediately: proves the sequencer device exists.
        // Keep the handle if it opened — SendUmp reuses it via EnsureOpen.
        return EnsureOpen();
    }

    private bool EnsureOpen()
    {
        if (_seq != IntPtr.Zero) return true;
        try
        {
            if (snd_seq_open(out IntPtr seq, "default", OpenOutput, 0) != 0 || seq == IntPtr.Zero)
                return false;
            _seq = seq;

            try { snd_seq_set_client_name(_seq, "KordTab Editor"); } catch (Exception) { /* Non-fatal. */ }

            if (!EnableUmpMode())
            {
                CloseHandle();
                return false;
            }

            _port = snd_seq_create_simple_port(_seq, "KordTab UMP Out",
                PortCapRead | PortCapSubsRead | PortCapUmpEndpoint,
                PortTypeMidiGeneric | PortTypeApplication);
            if (_port < 0)
            {
                CloseHandle();
                return false;
            }
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (Exception) { CloseHandle(); return false; }
    }

    private void CloseHandle()
    {
        if (_seq != IntPtr.Zero)
        {
            try { snd_seq_close(_seq); } catch (Exception) { /* Best effort. */ }
            _seq = IntPtr.Zero;
        }
        _port = -1;
    }

    /// <summary>Switches this sequencer client to UMP MIDI 2.0 mode (midi_version = 2).</summary>
    private bool EnableUmpMode()
    {
        IntPtr info = IntPtr.Zero;
        try
        {
            nuint size = snd_seq_client_info_sizeof();
            if (size == 0) return false;
            info = Marshal.AllocHGlobal(checked((int)size));
            // Zero the struct, then fill it from the kernel's current values.
            for (int i = 0; i < (int)size; i++) Marshal.WriteByte(info, i, 0);
            if (snd_seq_get_client_info(_seq, info) != 0) return false;
            snd_seq_client_info_set_midi_version(info, 2);
            return snd_seq_set_client_info(_seq, info) == 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (Exception) { return false; }
        finally
        {
            if (info != IntPtr.Zero) Marshal.FreeHGlobal(info);
        }
    }

    private void SendPacket(ReadOnlySpan<uint> packet)
    {
        var ev = new SndSeqUmpEvent
        {
            Type = 0, // Unused for UMP (alsa/seqmid.h: snd_seq_ev_set_ump).
            Flags = EventFlagUmp,
            Tag = 0,
            Queue = (byte)QueueDirect,
            Time = 0,
            SourceClient = (byte)snd_seq_client_id(_seq),
            SourcePort = (byte)_port,
            DestClient = AddressSubscribersClient,
            DestPort = AddressSubscribersPort,
        };
        if (packet.Length > 0) ev.Ump0 = packet[0];
        if (packet.Length > 1) ev.Ump1 = packet[1];
        if (packet.Length > 2) ev.Ump2 = packet[2];
        if (packet.Length > 3) ev.Ump3 = packet[3];

        int rc = snd_seq_ump_event_output(_seq, ref ev);
        if (rc < 0)
            throw new InvalidOperationException($"ALSA snd_seq_ump_event_output failed (rc={rc}).");
    }

    private void Drain()
    {
        snd_seq_drain_output(_seq);
    }

    /// <summary>
    /// snd_seq_ump_event_t, 32 bytes, Pack=1 so the layout matches the C
    /// struct exactly: type/flags/tag/queue (4), timestamp (8),
    /// source/dest addresses (4), ump[4] (16).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SndSeqUmpEvent
    {
        public byte Type;
        public byte Flags;
        public byte Tag;
        public byte Queue;
        public ulong Time;
        public byte SourceClient;
        public byte SourcePort;
        public byte DestClient;
        public byte DestPort;
        public uint Ump0;
        public uint Ump1;
        public uint Ump2;
        public uint Ump3;
    }

    [DllImport(LibAsound, EntryPoint = "snd_seq_open")]
    private static extern int snd_seq_open(out IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name, int streams, int mode);

    [DllImport(LibAsound, EntryPoint = "snd_seq_close")]
    private static extern int snd_seq_close(IntPtr handle);

    [DllImport(LibAsound, EntryPoint = "snd_seq_client_id")]
    private static extern int snd_seq_client_id(IntPtr handle);

    [DllImport(LibAsound, EntryPoint = "snd_seq_set_client_name")]
    private static extern int snd_seq_set_client_name(IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(LibAsound, EntryPoint = "snd_seq_create_simple_port")]
    private static extern int snd_seq_create_simple_port(IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name, uint caps, uint type);

    [DllImport(LibAsound, EntryPoint = "snd_seq_client_info_sizeof")]
    private static extern nuint snd_seq_client_info_sizeof();

    [DllImport(LibAsound, EntryPoint = "snd_seq_get_client_info")]
    private static extern int snd_seq_get_client_info(IntPtr handle, IntPtr info);

    [DllImport(LibAsound, EntryPoint = "snd_seq_set_client_info")]
    private static extern int snd_seq_set_client_info(IntPtr handle, IntPtr info);

    [DllImport(LibAsound, EntryPoint = "snd_seq_client_info_set_midi_version")]
    private static extern void snd_seq_client_info_set_midi_version(IntPtr info, int midiVersion);

    [DllImport(LibAsound, EntryPoint = "snd_seq_ump_event_output")]
    private static extern int snd_seq_ump_event_output(IntPtr handle, ref SndSeqUmpEvent ev);

    [DllImport(LibAsound, EntryPoint = "snd_seq_drain_output")]
    private static extern int snd_seq_drain_output(IntPtr handle);
}
