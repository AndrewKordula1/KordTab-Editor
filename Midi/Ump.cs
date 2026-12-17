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

namespace KordTab.Midi;

/// <summary>
/// Pure, platform-independent builders for MIDI 2.0 UMP (Universal MIDI
/// Packet) messages, plus MIDI 1.0 UMP (MIDI-1UP) builders and a
/// UMP → MIDI 1.0 byte-stream converter for the fallback path.
///
/// Layout reference (MIDI Association M2-104-UM; Microsoft's "A primer for
/// UMP data format" shows the same words):
///   * Every UMP word is 32 bits. Word 0 bits 31-28 = message type (MT),
///     bits 27-24 = group (0-15), bits 23-20 = status, bits 19-16 = channel.
///   * MT 0x2 = MIDI 1.0 channel voice, 1 word: the MIDI 1.0 status/data
///     bytes follow verbatim (e.g. Note On ch 0, note 60, vel 100 is
///     0x20903C64).
///   * MT 0x4 = MIDI 2.0 channel voice, 2 words. Word 0 bits 15-8 carry the
///     note / controller number; word 0 bits 7-0 carry the Note On
///     attribute type (0 = none). Word 1 carries the wide value:
///     Note On/Off velocity is bits 31-16 (16-bit), attribute data is
///     bits 15-0; CC / pressure / pitch bend values are the full 32 bits;
///     Program Change carries the program in bits 31-24 of word 1
///     (word 0 bits 7-0 are option flags; bit 0 = bank valid, 0 here).
///     Example (same note as above, velocity scaled to 16-bit 0x8000):
///     0x40903C00 0x80000000.
///   * Per-Note Pitch Bend status is 0x6; channel Pitch Bend is 0xE
///     (centre = 0x80000000).
///
/// 7-bit → wide scaling is linear (0 maps to 0, 127 maps to the maximum),
/// rounded: <c>value * max / 127</c>. This preserves the endpoints exactly;
/// the Microsoft primer's worked examples (e.g. 64 → 0x8000) are
/// approximate under any endpoint-preserving scaling and are not asserted.
/// </summary>
public static class Ump
{
    public const int MaxGroup = 15;
    public const int MaxChannel = 15;
    public const int MaxNote = 127;
    public const uint PitchBendCentre32 = 0x80000000u;

    // ---- MIDI 2.0 (MT 0x4, 2 words) ----

    /// <summary>MIDI 2.0 Note On. velocity16 is 16-bit (0-65535).</summary>
    public static uint[] NoteOn(int group, int channel, int note, ushort velocity16,
        byte attributeType = 0, ushort attributeData = 0)
    {
        ValidateGroupChannelNote(group, channel, note);
        uint word0 = 0x40000000u | ((uint)group << 24) | (0x9u << 20) | ((uint)channel << 16)
            | ((uint)note << 8) | attributeType;
        uint word1 = ((uint)velocity16 << 16) | attributeData;
        return new[] { word0, word1 };
    }

    /// <summary>MIDI 2.0 Note Off. velocity16 is the 16-bit release velocity.</summary>
    public static uint[] NoteOff(int group, int channel, int note, ushort velocity16,
        byte attributeType = 0, ushort attributeData = 0)
    {
        ValidateGroupChannelNote(group, channel, note);
        uint word0 = 0x40000000u | ((uint)group << 24) | (0x8u << 20) | ((uint)channel << 16)
            | ((uint)note << 8) | attributeType;
        uint word1 = ((uint)velocity16 << 16) | attributeData;
        return new[] { word0, word1 };
    }


    /// <summary>MIDI 2.0 Control Change. value32 is the full 32-bit value.</summary>
    public static uint[] ControlChange(int group, int channel, int controller, uint value32)
    {
        ValidateGroupChannel(group, channel);
        if (controller is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(controller));
        uint word0 = 0x40000000u | ((uint)group << 24) | (0xBu << 20) | ((uint)channel << 16)
            | ((uint)controller << 8);
        return new[] { word0, value32 };
    }

    /// <summary>MIDI 2.0 Program Change (no bank select; word 0 option flags = 0, program in word 1 bits 31-24).</summary>
    public static uint[] ProgramChange(int group, int channel, int program)
    {
        ValidateGroupChannel(group, channel);
        if (program is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(program));
        uint word0 = 0x40000000u | ((uint)group << 24) | (0xCu << 20) | ((uint)channel << 16);
        uint word1 = (uint)program << 24;
        return new[] { word0, word1 };
    }

    /// <summary>MIDI 2.0 Registered Controller (status 0x2) — the MIDI 2.0 form of
    /// a MIDI 1.0 RPN. bank/index are the parameter number's MSB/LSB (0-127
    /// each); value32 is the full 32-bit value. For pitch bend sensitivity
    /// (bank 0, index 0) the value carries semitones in its top seven bits
    /// and cents in the next seven, so 12 semitones / 0 cents is 0x18000000.</summary>
    public static uint[] RegisteredController(int group, int channel, int bank, int index, uint value32)
    {
        ValidateGroupChannel(group, channel);
        if (bank is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(bank));
        if (index is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(index));
        uint word0 = 0x40000000u | ((uint)group << 24) | (0x2u << 20) | ((uint)channel << 16)
            | ((uint)bank << 8) | (uint)index;
        return new[] { word0, value32 };
    }

    /// <summary>MIDI 2.0 channel Pitch Bend. bend32 is 32-bit, centre 0x80000000.</summary>
    public static uint[] PitchBend(int group, int channel, uint bend32)
    {
        ValidateGroupChannel(group, channel);
        uint word0 = 0x40000000u | ((uint)group << 24) | (0xEu << 20) | ((uint)channel << 16);
        return new[] { word0, bend32 };
    }

    // ---- MIDI 1.0 UMP / MIDI-1UP (MT 0x2, 1 word) ----



    // ---- Resolution scaling (endpoint-preserving, linear) ----

    /// <summary>7-bit value (0-127) → 16-bit (0-65535). 0 → 0, 127 → 65535.</summary>
    public static ushort Scale7To16(int value7)
    {
        if (value7 is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(value7));
        return (ushort)((value7 * 65535 + 63) / 127);
    }

    /// <summary>7-bit value (0-127) → 32-bit (0-0xFFFFFFFF). 0 → 0, 127 → 0xFFFFFFFF.</summary>
    public static uint Scale7To32(int value7)
    {
        if (value7 is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(value7));
        return (uint)((value7 * 0xFFFFFFFFL + 63) / 127);
    }

    /// <summary>16-bit value → 7-bit (top 7 bits; 0xFFFF → 127).</summary>
    public static int Scale16To7(ushort value16) => value16 >> 9;

    /// <summary>32-bit value → 7-bit (top 7 bits; 0xFFFFFFFF → 127).</summary>
    public static int Scale32To7(uint value32) => (int)(value32 >> 25);

    /// <summary>32-bit pitch bend → 14-bit (top 14 bits; 0x80000000 → 8192 centre).</summary>
    public static int ScaleBend32To14(uint bend32) => (int)(bend32 >> 18);

    // ---- Packet framing ----

    /// <summary>
    /// Number of 32-bit words in the UMP packet starting at <paramref name="word0"/>,
    /// from the message type in its top nibble. MT 0/1/2 = 1 word, MT 3/4 = 2,
    /// MT 6/7/8/9/A/B/C/E = 3, MT 5/D/F = 4.
    /// </summary>
    public static int PacketWordCount(uint word0) => (word0 >> 28) switch
    {
        0x0 or 0x1 or 0x2 => 1,
        0x3 or 0x4 => 2,
        0x5 or 0xD or 0xF => 4,
        _ => 3,
    };

    private static void ValidateGroupChannel(int group, int channel)
    {
        if (group is < 0 or > MaxGroup) throw new ArgumentOutOfRangeException(nameof(group));
        if (channel is < 0 or > MaxChannel) throw new ArgumentOutOfRangeException(nameof(channel));
    }

    private static void ValidateGroupChannelNote(int group, int channel, int note)
    {
        ValidateGroupChannel(group, channel);
        if (note is < 0 or > MaxNote) throw new ArgumentOutOfRangeException(nameof(note));
    }
}

/// <summary>
/// Converts a UMP word stream to a plain MIDI 1.0 byte stream (the fallback
/// path used by <see cref="DryWetMidiOut"/> and by the ALSA legacy path).
/// MT 0x2 packets pass through verbatim; MT 0x4 packets are down-scaled
/// (16-bit velocity → 7-bit, 32-bit values → 7-bit, 32-bit bend → 14-bit).
/// Registered / Assignable Controller messages (the MIDI 2.0 form of
/// RPN/NRPN) are expanded to their MIDI 1.0 CC select + data-entry
/// sequences. Messages with no MIDI 1.0 equivalent (per-note pitch bend /
/// per-note controllers / per-note management) are dropped and counted in
/// <see cref="DroppedCount"/> of the last conversion — dropping is the
/// correct behaviour for a 1.0 sink, since mapping a per-note bend onto the
/// channel bend would bend every note on the channel.
/// </summary>
public static class UmpToMidi1
{
    /// <summary>Number of MT 0x4 messages dropped by the most recent <see cref="ToBytes"/> call on this thread.</summary>
    [ThreadStatic]
    public static int DroppedCount;

    public static byte[] ToBytes(ReadOnlySpan<uint> words)
    {
        DroppedCount = 0;
        var bytes = new List<byte>();
        int i = 0;
        while (i < words.Length)
        {
            uint word0 = words[i];
            int count = Ump.PacketWordCount(word0);
            if (i + count > words.Length)
                break; // Truncated trailing packet: stop rather than invent bytes.
            AppendPacket(bytes, words.Slice(i, count));
            i += count;
        }
        return bytes.ToArray();
    }

    private static void AppendPacket(List<byte> bytes, ReadOnlySpan<uint> packet)
    {
        uint word0 = packet[0];
        int mt = (int)(word0 >> 28);
        switch (mt)
        {
            case 0x1: // System real-time / common: status byte + 0-2 data bytes.
                AppendSystem(bytes, word0);
                break;
            case 0x2:
            {
                byte status = (byte)((word0 >> 16) & 0xFF);
                byte d1 = (byte)((word0 >> 8) & 0xFF);
                byte d2 = (byte)(word0 & 0xFF);
                int high = status >> 4;
                bytes.Add(status);
                bytes.Add(d1);
                if (high != 0xC && high != 0xD)
                    bytes.Add(d2);
                break;
            }
            case 0x4:
            {
                uint word1 = packet[1];
                int status = (int)((word0 >> 20) & 0xF);
                int channel = (int)((word0 >> 16) & 0xF);
                int data1 = (int)((word0 >> 8) & 0xFF);
                switch (status)
                {
                    case 0x8:
                        bytes.Add((byte)(0x80 | channel));
                        bytes.Add((byte)data1);
                        bytes.Add((byte)Ump.Scale16To7((ushort)(word1 >> 16)));
                        break;
                    case 0x9:
                        bytes.Add((byte)(0x90 | channel));
                        bytes.Add((byte)data1);
                        bytes.Add((byte)Ump.Scale16To7((ushort)(word1 >> 16)));
                        break;
                    case 0xA:
                        bytes.Add((byte)(0xA0 | channel));
                        bytes.Add((byte)data1);
                        bytes.Add((byte)Ump.Scale32To7(word1));
                        break;
                    case 0xB:
                        bytes.Add((byte)(0xB0 | channel));
                        bytes.Add((byte)data1);
                        bytes.Add((byte)Ump.Scale32To7(word1));
                        break;
                    case 0xC:
                        bytes.Add((byte)(0xC0 | channel));
                        bytes.Add((byte)(word1 >> 24));
                        break;
                    case 0xD:
                        bytes.Add((byte)(0xD0 | channel));
                        bytes.Add((byte)Ump.Scale32To7(word1));
                        break;
                    case 0xE:
                    {
                        int bend14 = Ump.ScaleBend32To14(word1);
                        bytes.Add((byte)(0xE0 | channel));
                        bytes.Add((byte)(bend14 & 0x7F));
                        bytes.Add((byte)((bend14 >> 7) & 0x7F));
                        break;
                    }
                    case 0x2: // Registered Controller (RPN): select with CC101/CC100, then data entry.
                        bytes.Add((byte)(0xB0 | channel));
                        bytes.Add(101);
                        bytes.Add((byte)data1);
                        bytes.Add((byte)(0xB0 | channel));
                        bytes.Add(100);
                        bytes.Add((byte)(word0 & 0xFF));
                        AppendDataEntry(bytes, channel, word1);
                        break;
                    case 0x3: // Assignable Controller (NRPN): select with CC99/CC98, then data entry.
                        bytes.Add((byte)(0xB0 | channel));
                        bytes.Add(99);
                        bytes.Add((byte)data1);
                        bytes.Add((byte)(0xB0 | channel));
                        bytes.Add(98);
                        bytes.Add((byte)(word0 & 0xFF));
                        AppendDataEntry(bytes, channel, word1);
                        break;
                    default:
                        // 0x0/0x1 per-note controllers, 0x4/0x5 relative
                        // controllers, 0x6 per-note pitch bend, 0xF per-note
                        // management: no MIDI 1.0 form.
                        DroppedCount++;
                        break;
                }
                break;
            }
            default:
                // MT 0x0 utility, 0x3/0x5 SysEx/data, 0xD flex, 0xF stream:
                // no MIDI 1.0 byte-stream equivalent; skip the whole packet.
                break;
        }
    }

    /// <summary>Data entry (CC6 = top seven bits of the value, CC38 = next
    /// seven) for a converted Registered / Assignable Controller message —
    /// e.g. pitch bend sensitivity: CC6 = semitones, CC38 = cents.</summary>
    private static void AppendDataEntry(List<byte> bytes, int channel, uint value32)
    {
        bytes.Add((byte)(0xB0 | channel));
        bytes.Add(6);
        bytes.Add((byte)(value32 >> 25));
        bytes.Add((byte)(0xB0 | channel));
        bytes.Add(38);
        bytes.Add((byte)((value32 >> 18) & 0x7F));
    }

    private static void AppendSystem(List<byte> bytes, uint word0)
    {
        byte status = (byte)((word0 >> 16) & 0xFF);
        byte d1 = (byte)((word0 >> 8) & 0xFF);
        byte d2 = (byte)(word0 & 0xFF);
        switch (status)
        {
            case 0xF1:
                bytes.Add(status); bytes.Add(d1);
                break;
            case 0xF2:
                bytes.Add(status); bytes.Add(d1); bytes.Add(d2);
                break;
            case 0xF3:
                bytes.Add(status); bytes.Add(d1);
                break;
            case 0xF6:
            case 0xF8:
            case 0xFA:
            case 0xFB:
            case 0xFC:
            case 0xFE:
            case 0xFF:
                bytes.Add(status);
                break;
            default:
                break;
        }
    }
}
