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

namespace KordTab.Midi;

/// <summary>
/// A MIDI 2.0 UMP (Universal MIDI Packet) output transport.
///
/// Implementations are per-platform transports; the message format is
/// platform-independent (see <see cref="Ump"/>). The caller owns the
/// choice of transport: <see cref="DryWetMidiOut"/> is the cross-platform
/// MIDI 1.0 fallback, <see cref="AlsaUmpOut"/> is the Linux ALSA UMP
/// transport, <see cref="WindowsMidiServicesOut"/> is Windows MIDI
/// Services, and <see cref="CoreMidiOut"/> is macOS Core MIDI.
/// </summary>
public interface IMidiOut : IDisposable
{
    /// <summary>Human-readable name of this output (device / transport name).</summary>
    string Name { get; }

    /// <summary>
    /// True when this output can actually send right now (device present,
    /// transport opened). False — never an exception — when no device or
    /// transport is available.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Sends one or more complete UMP packets. <paramref name="words"/> is a
    /// flat sequence of 32-bit UMP words; its length must be a whole number
    /// of packets (1, 2, 3 or 4 words each, per the message type in the top
    /// nibble of each packet's first word). Implementations may throw
    /// <see cref="InvalidOperationException"/> if the output is not
    /// available — callers should check <see cref="IsAvailable"/> first.
    /// </summary>
    void SendUmp(ReadOnlySpan<uint> words);

    /// <summary>
    /// Best-effort send that never blocks longer than
    /// <paramref name="timeoutMs"/> waiting for the transport: returns
    /// false when the packet was skipped (transport busy past the
    /// timeout, unavailable, or the send failed). Used by the playback
    /// stop path's silence burst, which must never wedge behind a
    /// stuck transport. The default
    /// implementation falls back to the unbounded
    /// <see cref="SendUmp"/> — transports that serialize sends against
    /// an internal lock override it with a bounded try-lock.
    /// </summary>
    bool TrySendUmp(ReadOnlySpan<uint> words, int timeoutMs)
    {
        try
        {
            SendUmp(words);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
