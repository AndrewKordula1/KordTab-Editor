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

// KordTab Editor — track model.

using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>One open string of a track's tuning.
/// Named TrackString because <c>String</c> collides with System.String.
/// Number is 1-based; 1 = highest-pitched string. Value = open-string MIDI pitch
/// (low E = 40, high E = 64).</summary>
public class TrackString
{
    public int Number { get; set; } // 1-based
    public int Value { get; set; }  // open-string MIDI pitch
    public TrackString Clone() => new() { Number = Number, Value = Value };
}

/// <summary>A track: tuning, channel, one measure per song header.
/// </summary>
public class Track
{
    public const int MaxStrings = 25;
    public const int MinStrings = 1;
    public const int DefaultMaxFret = 29;
    public const int MinOffset = -24;
    public const int MaxOffset = 24;

    public int Number { get; set; } // 1-based
    public int Offset { get; set; } // transposition in semitones, -24..+24; playback only

    /// <summary>Notation transposition in semitones, as carried by the
    /// source file (GP6/GP7 GPIF &lt;Transpose&gt;): the shift added to a
    /// note's sounding pitch to get the pitch it is drawn at. Null when
    /// the file carried no transposition for this track. Distinct from
    /// <see cref="Offset"/>, which shifts playback and is 0 in every
    /// real file sampled; this one shifts only the drawing.</summary>
    public int? NotationTranspose { get; set; }

    /// <summary>The effective notation shift for this track: the file's
    /// transposition when present, otherwise the family rule — guitar
    /// (GM programs 24-31) and bass (32-39) tracks sound an octave
    /// below written pitch, so their notation draws +12; everything
    /// else, drums included, draws at sounding pitch (0).</summary>
    public int NotationShift
    {
        get
        {
            if (NotationTranspose is int fileShift) return fileShift;
            if (IsPercussion()) return 0;
            var channel = Song?.GetChannel(ChannelId);
            int program = channel?.Program ?? -1;
            return program is >= 24 and <= 39 ? 12 : 0;
        }
    }
    public int ChannelId { get; set; } = -1;
    public bool Solo { get; set; }
    public bool Mute { get; set; }
    public string Name { get; set; } = "";
    public List<Measure> Measures { get; } = new();
    public List<TrackString> Strings { get; } = new();
    public RgbColor Color { get; set; } = RgbColor.Black.Clone();
    public Lyric Lyrics { get; set; } = new();
    public Song? Song { get; set; }
    public int MaxFret { get; set; } = DefaultMaxFret;

    public int StringCount => Strings.Count;

 /// <summary>1-based string lookup = strings[n-1]).</summary>
    public TrackString? GetString(int number)
        => number >= 1 && number <= Strings.Count ? Strings[number - 1] : null;

    public void AddMeasure(Measure measure)
    {
        measure.Track = this;
        Measures.Add(measure);
    }

    /// <summary>True when this track's channel is the percussion
    /// (drumkit) channel; semantics match
    /// KtFileFormat.IsPercussionTrack.</summary>
    public bool IsPercussion()
    {
        var channel = Song?.GetChannel(ChannelId);
        return channel != null && channel.IsPercussionChannel;
    }

    public Track Clone(Song? newSong = null)
    {
        var copy = new Track
        {
            Number = Number, Offset = Offset, NotationTranspose = NotationTranspose,
            ChannelId = ChannelId, Solo = Solo, Mute = Mute,
            Name = Name, Color = Color.Clone(), Lyrics = Lyrics.Clone(), MaxFret = MaxFret,
            Song = newSong,
        };
        foreach (var s in Strings) copy.Strings.Add(s.Clone());
        // Measures reference the cloned song's headers by index.
        for (int i = 0; i < Measures.Count; i++)
        {
            var header = newSong != null && i < newSong.MeasureHeaders.Count
                ? newSong.MeasureHeaders[i] : Measures[i].Header;
            copy.AddMeasure(Measures[i].Clone(header));
        }
        return copy;
    }
}
