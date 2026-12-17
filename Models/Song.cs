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

// KordTab Editor — song model.
//
// String 1 = highest-pitched string, always.

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>A song: metadata plus shared measure headers, channels and tracks.
/// </summary>
public class Song
{
    public string Name { get; set; } = "";
    /// <summary>Backwards-compatible alias for <see cref="Name"/> (the original stub used Title).</summary>
    public string Title { get => Name; set => Name = value; }
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string Author { get; set; } = "";
    public string Date { get; set; } = "";
    public string Copyright { get; set; } = "";
    public string Writer { get; set; } = "";
    public string Transcriber { get; set; } = "";
    public string Comments { get; set; } = "";

    public List<Channel> Channels { get; } = new();
    public List<MeasureHeader> MeasureHeaders { get; } = new();
    public List<Track> Tracks { get; } = new();

    public bool IsEmpty => MeasureHeaders.Count == 0 || Tracks.Count == 0;

    public void AddChannel(Channel channel)
    {
        channel.Song = this;
        Channels.Add(channel);
    }

    public void AddMeasureHeader(MeasureHeader header)
    {
        header.Song = this;
        MeasureHeaders.Add(header);
    }

    public void AddTrack(Track track)
    {
        track.Song = this;
        track.Number = Tracks.Count + 1;
        Tracks.Add(track);
    }

    public Channel? GetChannel(int channelId)
    {
        foreach (var c in Channels)
            if (c.ChannelId == channelId) return c;
        return null;
    }

    public MeasureHeader? GetMeasureHeader(int number) // 1-based
        => number >= 1 && number <= MeasureHeaders.Count ? MeasureHeaders[number - 1] : null;

    public Track? GetTrack(int number) // 1-based
        => number >= 1 && number <= Tracks.Count ? Tracks[number - 1] : null;

    public Song Clone()
    {
        var copy = new Song
        {
            Name = Name, Artist = Artist, Album = Album, Author = Author,
            Date = Date, Copyright = Copyright, Writer = Writer,
            Transcriber = Transcriber, Comments = Comments,
        };
        foreach (var c in Channels) copy.AddChannel(c.Clone());
        foreach (var h in MeasureHeaders) copy.AddMeasureHeader(h.Clone());
        foreach (var t in Tracks) copy.AddTrack(t.Clone(copy));
        return copy;
    }

    /// <summary>Replaces this song's entire contents with a deep copy of
    /// <paramref name="other"/>, keeping this instance's identity (so UI
    /// references to the <see cref="Song"/> stay valid). Used by the undo
    /// manager to restore a snapshot in place. Headers are restored before
    /// tracks, because <see cref="Track.Clone(Song?)"/> rebinds each
    /// measure to the restored song's headers by index.</summary>
    public void RestoreFrom(Song other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Name = other.Name; Artist = other.Artist; Album = other.Album; Author = other.Author;
        Date = other.Date; Copyright = other.Copyright; Writer = other.Writer;
        Transcriber = other.Transcriber; Comments = other.Comments;
        Channels.Clear();
        foreach (var c in other.Channels) AddChannel(c.Clone());
        MeasureHeaders.Clear();
        foreach (var h in other.MeasureHeaders) AddMeasureHeader(h.Clone());
        Tracks.Clear();
        foreach (var t in other.Tracks) AddTrack(t.Clone(this));
    }
}

/// <summary>MIDI channel.
/// Percussion = Bank == 128.</summary>
public class Channel
{
    public const short DefaultBank = 0;
    public const short DefaultPercussionBank = 128;

    public int ChannelId { get; set; }
    public short Bank { get; set; }
    public short Program { get; set; } = 25; // Channel.DEFAULT_PROGRAM (25; steel-string in 0-based GM)
    public short Volume { get; set; } = 127;
    public short Balance { get; set; } = 64;
    public short Chorus { get; set; }
    public short Reverb { get; set; }
    public short Phaser { get; set; }
    public short Tremolo { get; set; }
    public string Name { get; set; } = "";
    public List<ChannelParameter> Parameters { get; } = new();
    public Song? Song { get; set; }

    public bool IsPercussionChannel => Bank == DefaultPercussionBank;

    public string? GetParameter(string key)
    {
        foreach (var p in Parameters)
            if (p.Key == key) return p.Value;
        return null;
    }

    public void SetParameter(string key, string value)
    {
        foreach (var p in Parameters)
            if (p.Key == key) { p.Value = value; return; }
        Parameters.Add(new ChannelParameter { Key = key, Value = value });
    }

    public Channel Clone()
    {
        var copy = new Channel
        {
            ChannelId = ChannelId, Bank = Bank, Program = Program, Volume = Volume,
            Balance = Balance, Chorus = Chorus, Reverb = Reverb, Phaser = Phaser,
            Tremolo = Tremolo, Name = Name,
        };
        foreach (var p in Parameters) copy.Parameters.Add(p.Clone());
        return copy;
    }

    public void CopyFrom(Channel other)
    {
        Bank = other.Bank; Program = other.Program; Volume = other.Volume;
        Balance = other.Balance; Chorus = other.Chorus; Reverb = other.Reverb;
        Phaser = other.Phaser; Tremolo = other.Tremolo; Name = other.Name;
        Parameters.Clear();
        foreach (var p in other.Parameters) Parameters.Add(p.Clone());
    }
}

public class ChannelParameter
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public ChannelParameter Clone() => new() { Key = Key, Value = Value };
}

/// <summary>Plain RGB colour..</summary>
public class RgbColor
{
    public static readonly RgbColor Black = new(0, 0, 0);
    public static readonly RgbColor White = new(255, 255, 255);
    public static readonly RgbColor Red = new(255, 0, 0);

    public int R { get; set; }
    public int G { get; set; }
    public int B { get; set; }

    public RgbColor() { }
    public RgbColor(int r, int g, int b) { R = r; G = g; B = b; }
    public RgbColor Clone() => new(R, G, B);
}

/// <summary>Section marker on a measure header..</summary>
public class Marker
{
    public int Measure { get; set; } // 1-based
    public string Title { get; set; } = "";
    public RgbColor Color { get; set; } = RgbColor.Red.Clone();
    public Marker Clone() => new() { Measure = Measure, Title = Title, Color = Color.Clone() };
}

/// <summary>One lyric block per track..</summary>
public class Lyric
{
    public int From { get; set; } // starting measure number, 1-based
    public string Lyrics { get; set; } = "";
    public Lyric Clone() => new() { From = From, Lyrics = Lyrics };
}

/// <summary>MIDI velocity constants..</summary>
public static class Velocities
{
    public const int MinVelocity = 15;
    public const int VelocityIncrement = 16;
    public const int PianoPianissimo = 15;
    public const int Pianissimo = 31;
    public const int Piano = 47;
    public const int MezzoPiano = 63;
    public const int MezzoForte = 79;
    public const int Forte = 95;
    public const int Fortissimo = 111;
    public const int ForteFortissimo = 127;
    public const int Default = Forte;
}

/// <summary>General MIDI program names (0-127), used to name channels imported
/// from Guitar Pro (SongManager.createChannelNameFromProgram).</summary>
public static class GmPrograms
{
    public static readonly string[] Names = new[]
    {
        "Acoustic Grand Piano", "Bright Acoustic Piano", "Electric Grand Piano", "Honky-tonk Piano",
        "Electric Piano 1", "Electric Piano 2", "Harpsichord", "Clavi",
        "Celesta", "Glockenspiel", "Music Box", "Vibraphone",
        "Marimba", "Xylophone", "Tubular Bells", "Dulcimer",
        "Drawbar Organ", "Percussive Organ", "Rock Organ", "Church Organ",
        "Reed Organ", "Accordion", "Harmonica", "Tango Accordion",
        "Acoustic Guitar (nylon)", "Acoustic Guitar (steel)", "Electric Guitar (jazz)", "Electric Guitar (clean)",
        "Electric Guitar (muted)", "Overdriven Guitar", "Distortion Guitar", "Guitar harmonics",
        "Acoustic Bass", "Electric Bass (finger)", "Electric Bass (pick)", "Fretless Bass",
        "Slap Bass 1", "Slap Bass 2", "Synth Bass 1", "Synth Bass 2",
        "Violin", "Viola", "Cello", "Contrabass",
        "Tremolo Strings", "Pizzicato Strings", "Orchestral Harp", "Timpani",
        "String Ensemble 1", "String Ensemble 2", "SynthStrings 1", "SynthStrings 2",
        "Choir Aahs", "Voice Oohs", "Synth Voice", "Orchestra Hit",
        "Trumpet", "Trombone", "Tuba", "Muted Trumpet",
        "French Horn", "Brass Section", "SynthBrass 1", "SynthBrass 2",
        "Soprano Sax", "Alto Sax", "Tenor Sax", "Baritone Sax",
        "Oboe", "English Horn", "Bassoon", "Clarinet",
        "Piccolo", "Flute", "Recorder", "Pan Flute",
        "Blown Bottle", "Shakuhachi", "Whistle", "Ocarina",
        "Lead 1 (square)", "Lead 2 (sawtooth)", "Lead 3 (calliope)", "Lead 4 (chiff)",
        "Lead 5 (charang)", "Lead 6 (voice)", "Lead 7 (fifths)", "Lead 8 (bass + lead)",
        "Pad 1 (new age)", "Pad 2 (warm)", "Pad 3 (polysynth)", "Pad 4 (choir)",
        "Pad 5 (bowed)", "Pad 6 (metallic)", "Pad 7 (halo)", "Pad 8 (sweep)",
        "FX 1 (rain)", "FX 2 (soundtrack)", "FX 3 (crystal)", "FX 4 (atmosphere)",
        "FX 5 (brightness)", "FX 6 (goblins)", "FX 7 (echoes)", "FX 8 (sci-fi)",
        "Sitar", "Banjo", "Shamisen", "Koto",
        "Kalimba", "Bag pipe", "Fiddle", "Shanai",
        "Tinkle Bell", "Agogo", "Steel Drums", "Woodblock",
        "Taiko Drum", "Melodic Tom", "Synth Drum", "Reverse Cymbal",
        "Guitar Fret Noise", "Breath Noise", "Seashore", "Bird Tweet",
        "Telephone Ring", "Helicopter", "Applause", "Gunshot",
    };

    public static string NameFor(int program)
        => program >= 0 && program < Names.Length ? Names[program] : "Channel " + (program + 1);
}

/// <summary>Structural editing helpers. Mirrors the v1-relevant part of
/// SongManager: new/fill song, channel/track/header add/remove/get,
/// orderBeats. The change-* methods and free-edition mode are editor work.</summary>
public static class SongManager
{
    public const int MaxChannels = 16;

    public static readonly int[][] DefaultTuningValues =
    {
        new[] { 43, 38, 33, 28 },          // 4-string bass (G2 D2 A1 E1)
        new[] { 43, 38, 33, 28, 23 },      // 5-string bass
        new[] { 64, 59, 55, 50, 45, 40 },  // 6-string guitar (E4 B3 G3 D3 A2 E2)
        new[] { 64, 59, 55, 50, 45, 40, 35 }, // 7-string guitar
    };

    /// <summary>Creates a song with 1 channel, 1 header (4/4 @120), 1 track with
    /// 6-string standard tuning and 1 measure filled with eighth-note rests
 /// (SongManager.fillSong + autoCompleteSilences).</summary>
    public static Song NewSong()
    {
        var song = new Song();
        var channel = new Channel { ChannelId = 1, Name = "Channel 1" };
        song.AddChannel(channel);
        var header = new MeasureHeader { Number = 1 };
        header.SetStart(Duration.QuarterTime);
        song.AddMeasureHeader(header);
        var track = new Track { Name = "Track 1", ChannelId = channel.ChannelId, Color = RgbColor.Red.Clone() };
        foreach (var v in DefaultTuningValues[2])
            track.Strings.Add(new TrackString { Number = track.Strings.Count + 1, Value = v });
        var measure = new Measure(header);
        track.AddMeasure(measure);
        song.AddTrack(track);
        // Fill the measure with rests spanning its length, so the caret
        // always has a beat to land on and the user can type a note into
        // it immediately. Without this, File > New opens a measure with no
        // beats at all, which nothing can be clicked on or typed into.
        FillMeasureWithRests(measure);
        return song;
    }

    /// <summary>Splits a precise length into rests, preferring eighth-note
    /// rests (one per eighth-note slot: 4/4 -> 8, 3/4 -> 6, 6/8 -> 6,
    /// 2/4 -> 4) and filling any leftover that is not a whole number of
    /// eighths with the largest valid rests. Returns null when the length
    /// cannot be expressed as valid durations.</summary>
    public static List<Duration>? SplitIntoEighthRests(long preciseLength)
    {
        if (preciseLength <= 0) return new List<Duration>();
        long eighthTime = Duration.WholePreciseDuration / Duration.Eighth;
        long count = preciseLength / eighthTime;
        long remainder = preciseLength % eighthTime;
        var rests = new List<Duration>();
        for (long i = 0; i < count; i++)
            rests.Add(new Duration { Value = Duration.Eighth });
        if (remainder > 0)
        {
            var tail = Duration.SplitPreciseDuration(remainder, remainder);
            if (tail == null) return null;
            rests.AddRange(tail);
        }
        return rests;
    }

    /// <summary>Fills an empty measure with one eighth-note rest per
 /// eighth-note slot.
    /// No-op when the measure already has beats, or when its length cannot
    /// be split into valid durations.</summary>
    public static void FillMeasureWithRests(Measure measure)
    {
        if (measure == null || measure.Beats.Count != 0) return;
        long preciseLength = measure.Header?.GetPreciseLength() ?? 0;
        if (preciseLength <= 0) return;
        var rests = SplitIntoEighthRests(preciseLength);
        if (rests == null) return;
        long start = measure.PreciseStart;
        foreach (var d in rests)
        {
            var rest = new Beat();
            rest.Voices[0].Duration.CopyFrom(d);
            rest.Voices[1].Duration.CopyFrom(d);
            rest.SetPreciseStart(start);
            start += d.GetPreciseTime();
            measure.AddBeat(rest);
        }
    }

    /// <summary>Appends rests at the end of <paramref name="measure"/> until it
    /// is exactly full for its time signature (one eighth-note rest per
    /// eighth-note slot, as in FillMeasureWithRests). No-op when the measure
    /// is already full (or over-full). Used after a beat is deleted or cut,
    /// so the following beats shift earlier and the measure stays exactly
    /// full instead of going under-full.</summary>
    public static void FillMeasureGap(Measure measure)
    {
        if (measure == null || measure.Header == null) return;
        long length = measure.Header.GetPreciseLength();
        long used = 0;
        foreach (var b in measure.Beats) used += b.Voices[0].Duration.GetPreciseTime();
        long gap = length - used;
        if (gap <= 0) return;
        var rests = SplitIntoEighthRests(gap);
        if (rests == null) return;
        long start = measure.PreciseStart + used;
        foreach (var d in rests)
        {
            var rest = new Beat();
            rest.Voices[0].Duration.CopyFrom(d);
            rest.Voices[1].Duration.CopyFrom(d);
            rest.SetPreciseStart(start);
            start += d.GetPreciseTime();
            measure.AddBeat(rest);
        }
    }

    /// <summary>Fills every empty measure of every track of <paramref name="song"/>
 /// with rests spanning its length (autoCompleteSilences).
    /// Idempotent: measures that already have beats are untouched. Used when
    /// a song is loaded, so an imported file can never leave the editor with
    /// a measure that has no beat to click on.</summary>
    public static void AutoCompleteEmptyMeasures(Song song)
    {
        if (song == null) return;
        foreach (var track in song.Tracks)
            foreach (var measure in track.Measures)
                FillMeasureWithRests(measure);
    }

    /// <summary>Normalises a loaded song so its first measure begins at
    /// the song origin with a beat at its start in every track: an empty
    /// first measure is filled with rests, and where a track's first beat
    /// starts after the measure start, rests are prepended to cover the
    /// gap. Songs built in the editor always satisfy this (the first
    /// measure is rest-filled at creation), but an imported song's first
    /// note can fall beats into the first measure (a MIDI file whose
    /// first note is not at tick 0). The rest of the app — and the .tg
    /// writer, which stores absolute beat starts — expects the song to
    /// begin at the origin, so imports and .tg loads are normalised
    /// here. Idempotent; measures after the first are untouched.</summary>
    public static void NormalizeSongStart(Song song)
    {
        if (song == null || song.MeasureHeaders.Count == 0) return;
        foreach (var track in song.Tracks)
        {
            if (track.Measures.Count == 0) continue;
            var measure = track.Measures[0];
            if (measure.Beats.Count == 0)
            {
                FillMeasureWithRests(measure);
                continue;
            }
            long firstStart = long.MaxValue;
            foreach (var beat in measure.Beats)
                firstStart = Math.Min(firstStart, beat.EffectivePreciseStart);
            long gap = firstStart - measure.PreciseStart;
            if (gap <= 0) continue;
            // Eighth-note rests cover the common gaps; an arbitrary
            // imported start (e.g. a 384-PPQ file's first note at tick
            // 1130) can leave a gap no eighth grid expresses, so fall
            // back to an exact split over every supported duration.
            var rests = SplitIntoEighthRests(gap) ?? SplitRestGap(gap);
            if (rests == null) continue;
            long start = measure.PreciseStart;
            foreach (var d in rests)
            {
                var rest = new Beat();
                rest.Voices[0].Duration.CopyFrom(d);
                rest.Voices[1].Duration.CopyFrom(d);
                rest.SetPreciseStart(start);
                start += d.GetPreciseTime();
                measure.AddBeat(rest);
            }
        }
    }

    /// <summary>Splits a precise length into supported durations
    /// exactly, or returns null when no combination sums to it.
    /// Delegates to the one shared splitter (DurationMath.SplitExact)
    /// over every supported duration. Used for the
    /// leading gap in <see cref="NormalizeSongStart"/>, whose length
    /// comes from a foreign file's tick grid.</summary>
    private static List<Duration>? SplitRestGap(long preciseLength)
        => DurationMath.SplitExact(preciseLength, DurationMath.AllDurations());

    public static Channel CreateChannel(Song song)
    {
        var channel = new Channel { ChannelId = GetNextChannelId(song) };
        channel.Name = GmPrograms.NameFor(channel.Program);
        return channel;
    }

    public static int GetNextChannelId(Song song)
    {
        int max = 0;
        foreach (var c in song.Channels) max = Math.Max(max, c.ChannelId);
        return max + 1;
    }

    public static Track AddTrack(Song song)
    {
        var track = new Track { Name = "Track " + (song.Tracks.Count + 1) };
        foreach (var v in DefaultTuningValues[2])
            track.Strings.Add(new TrackString { Number = track.Strings.Count + 1, Value = v });
        foreach (var h in song.MeasureHeaders) track.AddMeasure(new Measure(h));
        song.AddTrack(track);
        return track;
    }

    public static MeasureHeader AddNewMeasure(Song song, int number) // 1-based insert position
    {
        var header = new MeasureHeader { Number = number };
        var prev = number > 1 ? song.GetMeasureHeader(number - 1) : null;
        long start = prev != null ? prev.Start + prev.GetLength() : Duration.QuarterTime;
        header.SetStart(start);
        if (prev != null)
        {
            header.TimeSignature.CopyFrom(prev.TimeSignature);
            header.Tempo.CopyFrom(prev.Tempo);
            header.TripletFeel = prev.TripletFeel;
        }
        song.MeasureHeaders.Insert(number - 1, header);
        header.Song = song;
        for (int i = 0; i < song.MeasureHeaders.Count; i++) song.MeasureHeaders[i].Number = i + 1;
        foreach (var track in song.Tracks)
        {
            var measure = new Measure(header) { Track = track };
            // Clef and key signature are per-measure in the model but
            // per-track in practice: inherit them from the measure this
            // one follows (or the one it precedes when inserted at the
            // start), so a bass-clef track does not sprout a treble
            // measure. A track with no measure on either side (a first
            // measure) keeps the defaults.
            Measure? inheritFrom = null;
            if (number - 2 >= 0 && number - 2 < track.Measures.Count)
                inheritFrom = track.Measures[number - 2];
            else if (number - 1 >= 0 && number - 1 < track.Measures.Count)
                inheritFrom = track.Measures[number - 1];
            if (inheritFrom != null)
            {
                measure.Clef = inheritFrom.Clef;
                measure.KeySignature = inheritFrom.KeySignature;
            }
            track.Measures.Insert(number - 1, measure);
        }
        return header;
    }

    public static void OrderBeats(Song song)
    {
        foreach (var track in song.Tracks)
            foreach (var measure in track.Measures)
                measure.OrderBeats();
    }

    public static string CreateChannelNameFromProgram(Channel channel)
        => channel.IsPercussionChannel ? "Drumkit" : GmPrograms.NameFor(channel.Program);
}
