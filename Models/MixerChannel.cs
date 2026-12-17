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

// KordTab Editor — mixer model.
//
// The mixer is a per-track view over the track's Channel
// (volume, pan/balance, chorus, reverb, phaser, tremolo, program/instrument)
// plus the track's own mute/solo flags. There is no separate mixer store:
// the channel fields round-trip through .tg and the mute/solo
// flags through the track (soloMute), so this file is a thin, UI-friendly
// wrapper over Song/Track/Channel — it introduces no new persisted state.
//
// Mixer settings are not stored separately on Track: MixerChannel
// delegates to the track's Channel (looked up via
// Song.GetChannel(track.ChannelId)) and to Track.Mute/Track.Solo.

using System;
using System.Collections.Generic;
using KordTab.Models;

namespace KordTab.Models;

/// <summary>
/// One mixer's strip for one track: the track's channel settings
/// (volume/pan/effects/program) plus its mute/solo flags.
/// All setters clamp to the valid MIDI range and write straight through
/// to the underlying <see cref="Channel"/> / <see cref="Track"/>, so
/// .tg save/load picks them up with no extra work.
/// </summary>
public sealed class MixerChannel
{
    public Song Song { get; }
    public Track Track { get; }
    public Channel? Channel => Song.GetChannel(Track.ChannelId);

    public MixerChannel(Song song, Track track)
    {
        Song = song ?? throw new ArgumentNullException(nameof(song));
        Track = track ?? throw new ArgumentNullException(nameof(track));
    }

    public string Name => Track.Name;
    public bool IsPercussion => Track.IsPercussion();

    public int Volume
    {
        get => Channel?.Volume ?? 127;
        set { if (Channel != null) Channel.Volume = (short)Math.Clamp(value, 0, 127); }
    }

    /// <summary>Pan/balance: 0 = hard left, 64 = centre, 127 = hard right.</summary>
    public int Pan
    {
        get => Channel?.Balance ?? 64;
        set { if (Channel != null) Channel.Balance = (short)Math.Clamp(value, 0, 127); }
    }
    public int Balance { get => Pan; set => Pan = value; }

    public int Chorus
    {
        get => Channel?.Chorus ?? 0;
        set { if (Channel != null) Channel.Chorus = (short)Math.Clamp(value, 0, 127); }
    }

    public int Reverb
    {
        get => Channel?.Reverb ?? 0;
        set { if (Channel != null) Channel.Reverb = (short)Math.Clamp(value, 0, 127); }
    }

    public int Phaser
    {
        get => Channel?.Phaser ?? 0;
        set { if (Channel != null) Channel.Phaser = (short)Math.Clamp(value, 0, 127); }
    }

    public int Tremolo
    {
        get => Channel?.Tremolo ?? 0;
        set { if (Channel != null) Channel.Tremolo = (short)Math.Clamp(value, 0, 127); }
    }

    /// <summary>GM program 0-127 (ignored on percussion tracks).</summary>
    public int Program
    {
        get => Channel?.Program ?? 25;
        set { if (Channel != null) Channel.Program = (short)Math.Clamp(value, 0, 127); }
    }

    public string ProgramName => IsPercussion ? "Drumkit" : GmPrograms.NameFor(Program);

    public bool Mute { get => Track.Mute; set => Track.Mute = value; }
    public bool Solo { get => Track.Solo; set => Track.Solo = value; }

}

/// <summary>Mixer API over a <see cref="Song"/>: one <see cref="MixerChannel"/> per track.</summary>
public static class Mixer
{
    public static List<MixerChannel> GetChannels(Song song)
    {
        ArgumentNullException.ThrowIfNull(song);
        var list = new List<MixerChannel>(song.Tracks.Count);
        foreach (var track in song.Tracks) list.Add(new MixerChannel(song, track));
        return list;
    }

    public static MixerChannel? GetChannel(Song song, Track track)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(track);
        foreach (var t in song.Tracks)
            if (ReferenceEquals(t, track)) return new MixerChannel(song, track);
        return null;
    }

    public static MixerChannel? GetChannel(Song song, int trackIndex)
    {
        ArgumentNullException.ThrowIfNull(song);
        return trackIndex >= 0 && trackIndex < song.Tracks.Count
            ? new MixerChannel(song, song.Tracks[trackIndex]) : null;
    }

}
