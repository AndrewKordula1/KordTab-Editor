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
using System.Threading;

#if KORDTAB_MIDI2
using Windows.Devices.Midi2;
#endif

namespace KordTab.Midi;

/// <summary>
/// Windows MIDI Services transport (Windows.Devices.Midi2, UMP-native).
///
/// Windows MIDI Services requires Windows 11 25H2+, and
/// the API comes from the Windows.Devices.Midi2 NuGet package
/// (0.99.107-preview.15), which is distributed via the microsoft/MIDI
/// GitHub releases — it is NOT on nuget.org. The API usage below follows
/// Microsoft's own C# samples for this package version
/// (microsoft/MIDI, samples/csharp-net/basics and send-speed):
/// MidiApi.EnsureServiceAvailable, MidiSession.Create(name),
/// session.CreateEndpointConnection(deviceId), connection.Open() returning
/// bool, and connection.SendSingleMessagePacket(IMidiUniversalPacket)
/// returning MidiSendMessageResults (checked with
/// MidiEndpointConnection.SendMessageFailed). Messages are built from raw
/// UMP words with the MidiMessage32/64 constructors
/// (timestamp, word0[, word1]); the 32-bit form is confirmed by the
/// MidiMessage32 IDL and docs, the 64-bit form follows the same pattern.
///
/// How it is enabled: KordTab multi-targets (net10.0 and
/// net10.0-windows10.0.26100.0). The real implementation below is compiled
/// only when KORDTAB_MIDI2 is defined, which KordTab.csproj does only for
/// the Windows target and only when -p:KordTabEnableMidi2=true is passed.
/// The Windows.Devices.Midi2 package (plus Microsoft.Windows.CsWinRT, which
/// generates the C# projection — required on .NET 5+, otherwise the
/// .winmd reference fails with NETSDK1130) is only referenced under the
/// same condition. Multi-targeting is required, not optional: CsWinRT
/// needs the Windows SDK metadata that only a Windows TFM provides, and
/// the generated projection code references Windows.Foundation types that
/// only a Windows TFM's reference assemblies supply — on portable net10.0
/// the generated code fails to compile with CS0234. build.bat sets
/// the property automatically after downloading the Midi2 package from
/// the official GitHub release into packages/ (see nuget.config) and
/// publishes the Windows target; CsWinRT comes from nuget.org. Without
/// the property, this file compiles to the inert stub below (constructor
/// throws PlatformNotSupportedException, IsAvailable is false), so the
/// project restores and builds anywhere.
///
/// NOTE: an earlier version of this file used the
/// Microsoft.Windows.Devices.Midi2 namespace and a CreateSessionAsync /
/// SendMessagePacket API. That was wrong — the 0.99.107-preview.15
/// package defines the Windows.Devices.Midi2 namespace (confirmed by
/// inspecting the .winmd: 0 occurrences of Microsoft.Windows.Devices.Midi2,
/// 515 of Windows.Devices.Midi2), and the API is the synchronous
/// Create / Open / SendSingleMessagePacket shape shown in the samples.
/// </summary>
public sealed class WindowsMidiServicesOut : IMidiOut
{
#if KORDTAB_MIDI2
    private readonly string? _endpointDeviceId;
    private MidiSession? _session;
    private MidiEndpointConnection? _connection;
    private bool _disposed;

    /// <summary>Serializes SendUmp against Dispose: Dispose nulls
    /// the connection, and a send must never read it mid-teardown.
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// Creates the transport for the given Windows MIDI Services endpoint
    /// device id. Pass null to require the caller to supply an id later —
    /// there is no implicit "default endpoint" in the Midi2 API, so this
    /// class does not guess one. Endpoint enumeration
    /// (MidiEndpointDeviceInformation.FindAllAsync) is a follow-up for the
    /// UI layer once a Windows build exists.
    /// </summary>
    public WindowsMidiServicesOut(string? endpointDeviceId = null)
    {
        _endpointDeviceId = endpointDeviceId;
    }

    /// <summary>
    /// Connects to the endpoint now (session + endpoint connection +
    /// open), returning false when it cannot be opened. The factory calls
    /// this before selecting the transport: the connection is lazy (made
    /// on first send), so <see cref="IsAvailable"/> is false until a
    /// connection exists, and a factory that checks <see cref="IsAvailable"/>
    /// on a freshly built transport would always discard it and fall back
    /// to MIDI 1.0. Connecting here makes that check meaningful; a failure
    /// falls back cleanly to DryWetMidi instead of failing mid-playback.
    /// </summary>
    public bool TryConnect()
    {
        // The whole setup runs under the send lock: it used to run
        // outside it, so a Dispose on another
        // thread could interleave with the session/connection fields
        // being assigned here.
        lock (_sync)
        {
            try
            {
                if (_disposed) return false;
                EnsureConnected();
                return IsAvailable;
            }
            catch
            {
                return false;
            }
        }
    }

    public string Name => "Windows MIDI Services (Midi2)";

    public bool IsAvailable => _connection is not null && !_disposed;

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
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsMidiServicesOut));
        EnsureConnected();
        if (_connection is null)
            throw new InvalidOperationException("Windows MIDI Services endpoint is not connected.");

        int i = 0;
        while (i < words.Length)
        {
            int count = Ump.PacketWordCount(words[i]);
            if (i + count > words.Length)
                throw new ArgumentException("UMP word stream ends mid-packet.", nameof(words));

            // v1 sends 32- and 64-bit packets only (MIDI 1.0 and MIDI 2.0
            // channel voice). 96- and 128-bit packets can be added the
            // same way with MidiMessage96/128 once a caller needs them.
            IMidiUniversalPacket packet = count switch
            {
                1 => new MidiMessage32(MidiClock.TimestampConstantSendImmediately, words[i]),
                2 => new MidiMessage64(MidiClock.TimestampConstantSendImmediately, words[i], words[i + 1]),
                _ => throw new NotSupportedException($"UMP packets of {count} words are not sent by this transport (v1 sends 32- and 64-bit packets only)."),
            };

            MidiSendMessageResults result = _connection.SendSingleMessagePacket(packet);
            if (MidiEndpointConnection.SendMessageFailed(result))
                throw new InvalidOperationException("Windows MIDI Services failed to send a UMP packet.");
            i += count;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_session is not null && _connection is not null)
            {
                try { _session.DisconnectEndpointConnection(_connection.ConnectionId); } catch { /* best effort */ }
            }
            _connection = null;
            _session?.Dispose();
            _session = null;
        }
    }

    private void EnsureConnected()
    {
        if (_connection is not null) return;
        if (string.IsNullOrEmpty(_endpointDeviceId))
            throw new InvalidOperationException("No Windows MIDI Services endpoint device id was supplied.");
        if (!MidiApi.EnsureServiceAvailable())
            throw new InvalidOperationException("Windows MIDI Services is not available on this machine.");
        // Blocking session/connection setup is a v1 simplification: it is
        // done once, lazily, on first send. Do not call from a UI thread
        // without moving it to a background task first.
        _session = MidiSession.Create("KordTab Editor");
        _connection = _session.CreateEndpointConnection(_endpointDeviceId);
        if (!_connection.Open())
            throw new InvalidOperationException("Windows MIDI Services endpoint could not be opened.");
    }
#else
    /// <summary>Windows-only transport; throws on any other OS.</summary>
    public WindowsMidiServicesOut(string? endpointDeviceId = null)
    {
        throw new PlatformNotSupportedException(
            "Windows MIDI Services requires Windows 11 25H2 or later.");
    }

    public string Name => "Windows MIDI Services (Midi2)";

    public bool IsAvailable => false;

    public void SendUmp(ReadOnlySpan<uint> words)
    {
        throw new PlatformNotSupportedException(
            "Windows MIDI Services requires Windows 11 25H2 or later.");
    }

    public void Dispose()
    {
    }
#endif
}
