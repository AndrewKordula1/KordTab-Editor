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

// KordTab Editor — Guitar Pro import, GP3/GP4/GP5.
// Read-only. All GP files are
// little-endian binary; strings use the "int length includes a trailing
// NUL" convention (readStringByteSizeOfInteger reads N-1 bytes).
//
// GP3/4/5 below are a fresh reimplementation.
//
// Java's Math.round is floor(x + 0.5); C# Math.Round differs for negative
// halves, so JavaRound below reproduces it exactly (matters for tremolo-bar
// values, which can be negative).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>Guitar Pro import (GP3/GP4/GP5). Read-only.</summary>
public class GuitarProFormat : ITabFileFormat
{
    public string Name => "Guitar Pro";
    public string[] Extensions => new[] { "gp3", "gp4", "gp5" };

    public Song Read(Stream input) => GuitarProReader.Read(input);

    public void Write(Song song, Stream output)
        => throw new NotSupportedException("Guitar Pro export is not implemented in KordTab v1 (import only).");
}

/// <summary>Dispatcher: detects the GP version string and picks the reader.</summary>
public static class GuitarProReader
{
    /// <summary>The drop report of the most recent binary GP import
    /// (see <see cref="ImportDropReport"/>), or null when the last
    /// read failed or none has run. Reset at the start of every read,
    /// so a failed parse never leaves a previous file's report behind.
    /// </summary>
    public static ImportDropReport? LastReport { get; internal set; }

    public static Song Read(Stream input)
    {
        LastReport = null;
        var stream = KtFileFormat.EnsureSeekable(input);
        var (kind, _) = DetectVersion(stream);
        stream.Position = 0;
        return kind switch
        {
            "gp3" => Gp3Reader.Read(stream),
            "gp4" => Gp4Reader.Read(stream),
            "gp5" => Gp5Reader.Read(stream),
            _ => throw new FileFormatException(
                "Unsupported Guitar Pro version. Supported: FICHIER GUITAR PRO v3.00, v4.00, v4.06, L4.06, v5.00, v5.10."),
        };
    }

    /// <summary>Reads the 30-byte version string. Returns (format, version code).</summary>
    public static (string? Kind, int Code) DetectVersion(Stream input)
    {
        if (!input.CanSeek) return (null, 0);
        long pos = input.Position;
        try
        {
            int len = input.ReadByte();
            if (len < 0) return (null, 0);
            int strLen = len <= 30 ? len : 30;
            var bytes = new byte[30];
            int read = 0;
            while (read < 30)
            {
                int n = input.Read(bytes, read, 30 - read);
                if (n <= 0) break;
                read += n;
            }
            string version = Encoding.UTF8.GetString(bytes, 0, Math.Min(strLen, read));
            return version switch
            {
                "FICHIER GUITAR PRO v3.00" => ("gp3", 0),
                "FICHIER GUITAR PRO v4.00" => ("gp4", 0),
                "FICHIER GUITAR PRO v4.06" => ("gp4", 1),
                "FICHIER GUITAR PRO L4.06" => ("gp4", 2),
                "FICHIER GUITAR PRO v5.00" => ("gp5", 0),
                "FICHIER GUITAR PRO v5.10" => ("gp5", 1),
                _ => (null, 0),
            };
        }
        finally { input.Position = pos; }
    }
}

/// <summary>Shared GP reading helpers (mirrors GTPInputStream + the common
/// parts of GP3/4/5InputStream). Subclasses implement the version-specific
/// top-level order and the effect readers that differ per version.</summary>
internal abstract class GtpReader
{
    protected const float GpBendSemitone = 25f;
    protected const float GpBendPosition = 60f;

    protected readonly BinaryReader Reader;
    protected int VersionCode;
    protected int TripletFeel = MeasureHeader.TripletFeelNone;
    protected int KeySignature;
    protected int[] KeySignatures = Array.Empty<int>();

    /// <summary>This read's drop report: notes on strings the track
    /// does not have, mix changes that carry more than a tempo, and
    /// clamped frets are counted here and published as
    /// GuitarProReader.LastReport.</summary>
    public ImportDropReport Report { get; } = new();

    /// <summary>Counts a mix-table change that carried more than a
    /// tempo (an instrument change, or a volume/pan/chorus/reverb/
    /// phaser/tremolo value): the tempo is applied, the rest has no
    /// home in the model and is counted, not silently dropped.</summary>
    protected void NoteMixChange(int instrument, int volume, int pan, int chorus, int reverb, int phaser, int tremolo)
    {
        if (instrument >= 0 || volume >= 0 || pan >= 0 || chorus >= 0
            || reverb >= 0 || phaser >= 0 || tremolo >= 0)
            Report.MixChangeDiscarded();
    }

    /// <summary>A fret value from the file, kept verbatim when ≥ 0
    /// (the old clamp turned every fret ≥ 100 into 0 — including the
    /// 120 KordTab's own GP writer emits for a natural harmonic's
    /// sounding pitch, which now round-trips). A negative value
    /// clamps to 0 and is counted in the report.</summary>
    protected int ReadFretValue(int value)
    {
        if (value >= 0) return value;
        Report.FretClamped();
        return 0;
    }

    protected GtpReader(Stream input)
    {
        Reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
    }

    // --- Java Math.round: floor(x + 0.5) ---
    protected static int JavaRound(double value) => (int)Math.Floor(value + 0.5);

    // --- Low-level readers (GTPInputStream) ---
    protected int ReadUnsignedByte() => Reader.ReadByte();
    protected sbyte ReadSByte() => Reader.ReadSByte();
    protected bool ReadBool() => Reader.ReadByte() == 1;
    protected int ReadInt() => Reader.ReadInt32();
    protected void Skip(int bytes)
    {
        if (bytes < 0) throw new FileFormatException("Negative skip count in file.");
        if (bytes == 0) return;
        var stream = Reader.BaseStream;
        if (stream.CanSeek) { stream.Seek(bytes, SeekOrigin.Current); return; }
        // Non-seekable: drain in small chunks rather than allocating
        // the whole skip at once.
        int left = bytes;
        while (left > 0)
        {
            int chunk = Math.Min(left, 8192);
            if (Reader.ReadBytes(chunk).Length < chunk) return;
            left -= chunk;
        }
    }

    protected string ReadString(int size, int len)
    {
        int alloc = size > 0 ? size : len;
        // The length is file-supplied: never allocate beyond what is
        // actually left in the stream. Uncapped, a 1.7 KB file could
        // force a multi-GB transient allocation here.
        var stream = Reader.BaseStream;
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (alloc > remaining)
                throw new FileFormatException("A string length in the file exceeds the remaining data.");
        }
        else if (alloc > MaxUnseekableAlloc)
        {
            throw new FileFormatException("A string length in the file is implausibly large.");
        }
        byte[] bytes = Reader.ReadBytes(alloc);
        int decode = len >= 0 && len <= bytes.Length ? len : size;
        decode = Math.Max(0, Math.Min(decode, bytes.Length));
        return Encoding.UTF8.GetString(bytes, 0, decode);
    }

    private const int MaxUnseekableAlloc = 16 * 1024 * 1024;

    /// <summary>Sanity bound for file-supplied element counts (measures,
    /// tracks): far above any real song, small enough that the arrays
    /// they size stay modest.</summary>
    protected static int CheckElementCount(int count, string what)
    {
        if (count < 0 || count > 1_000_000)
            throw new FileFormatException($"The file declares an implausible number of {what}: {count}.");
        return count;
    }

    protected string ReadStringByteSizeOfInteger() => ReadStringByte(ReadInt() - 1);
    protected string ReadStringByteSizeOfByte() => ReadStringByte(ReadUnsignedByte() - 1);
    protected string ReadStringInteger()
    {
        int length = ReadInt();
        return ReadString(length, length);
    }

    protected string ReadStringByte(int size) => ReadString(size, ReadUnsignedByte());

    // --- Version ---
    protected void ReadVersion(string[] supported)
    {
        int len = Reader.ReadByte();
        int strLen = len >= 0 && len <= 30 ? len : 30;
        byte[] bytes = Reader.ReadBytes(30);
        string version = Encoding.UTF8.GetString(bytes, 0, Math.Min(strLen, bytes.Length));
        int code = Array.IndexOf(supported, version);
        if (code < 0)
            throw new FileFormatException("Unsupported Guitar Pro version: '" + version + "'.");
        VersionCode = code;
    }

    // --- Shared blocks ---
    protected List<Channel> ReadChannels()
    {
        var channels = new List<Channel>();
        for (int i = 0; i < 64; i++)
        {
            var channel = new Channel
            {
                Program = (short)ReadInt(),
                Volume = ToChannelShort(ReadSByte()),
                Balance = ToChannelShort(ReadSByte()),
                Chorus = ToChannelShort(ReadSByte()),
                Reverb = ToChannelShort(ReadSByte()),
                Phaser = ToChannelShort(ReadSByte()),
                Tremolo = ToChannelShort(ReadSByte()),
                Bank = i == 9 ? Channel.DefaultPercussionBank : Channel.DefaultBank,
            };
            if (channel.Program < 0) channel.Program = 0;
            channels.Add(channel);
            Skip(2);
        }
        return channels;
    }

    protected static short ToChannelShort(sbyte b) => (short)Math.Max(b * 8 - 1, 0);

    protected void ReadChannel(Song song, Track track, List<Channel> channels)
    {
        int gmChannel1 = ReadInt() - 1;
        int gmChannel2 = ReadInt() - 1;
        if (gmChannel1 < 0 || gmChannel1 >= channels.Count) return;
        var channel = new Channel();
        channel.CopyFrom(channels[gmChannel1]);
        var p1 = new ChannelParameter { Key = "gm-channel-1", Value = gmChannel1.ToString() };
        var p2 = new ChannelParameter
        {
            Key = "gm-channel-2",
            Value = (gmChannel1 != 9 ? gmChannel2 : gmChannel1).ToString(),
        };
        foreach (var existing in song.Channels)
            if (existing.GetParameter("gm-channel-1") == gmChannel1.ToString())
                channel.ChannelId = existing.ChannelId;
        if (channel.ChannelId <= 0)
        {
            channel.ChannelId = song.Channels.Count + 1;
            channel.Name = SongManager.CreateChannelNameFromProgram(channel);
            channel.Parameters.Add(p1);
            channel.Parameters.Add(p2);
            song.AddChannel(channel);
        }
        track.ChannelId = channel.ChannelId;
    }

    protected int ReadKeySignature()
    {
        int keySignature = ReadSByte();
        if (keySignature < 0) keySignature = 7 - keySignature;
        return keySignature;
    }

    protected void ReadColor(RgbColor color)
    {
        color.R = ReadUnsignedByte();
        color.G = ReadUnsignedByte();
        color.B = ReadUnsignedByte();
        Reader.ReadByte(); // pad
    }

    protected Marker ReadMarker(int measure)
    {
        var marker = new Marker { Measure = measure, Title = ReadStringByteSizeOfInteger() };
        ReadColor(marker.Color);
        return marker;
    }

    protected static int ToStrokeValue(int value) => value switch
    {
        1 or 2 => Duration.SixtyFourth,
        3 => Duration.ThirtySecond,
        4 => Duration.Sixteenth,
        5 => Duration.Eighth,
        6 => Duration.Quarter,
        _ => Duration.SixtyFourth,
    };

    protected static int GetClef(Track track)
    {
        if (!track.IsPercussion())
            foreach (var s in track.Strings)
                if (s.Value <= 34) return Measure.ClefBass;
        return Measure.ClefTreble;
    }

    protected int GetTiedNoteValue(int @string, Track track, bool bothVoices)
    {
        for (int m = track.Measures.Count - 1; m >= 0; m--)
        {
            var measure = track.Measures[m];
            for (int b = measure.Beats.Count - 1; b >= 0; b--)
            {
                var beat = measure.Beats[b];
                int voices = bothVoices ? Beat.MaxVoices : 1;
                for (int v = 0; v < voices; v++)
                {
                    var voice = beat.Voices[v];
                    if (bothVoices && voice.IsEmpty) continue;
                    foreach (var note in voice.Notes)
                        if (note.String == @string) return note.Value;
                }
            }
        }
        return -1;
    }

    /// <summary>GP3/4 repeat-alternative parsing: the file value counts endings
 /// from the last repeat-open, skipping endings already used.</summary>
    protected int ParseRepeatAlternative(Song song, int measure, int value)
    {
        int repeatAlternative = 0;
        int existentAlternatives = 0;
        foreach (var header in song.MeasureHeaders)
        {
            if (header.Number == measure) break;
            if (header.RepeatOpen) existentAlternatives = 0;
            existentAlternatives |= header.RepeatAlternative;
        }
        for (int i = 0; i < 8; i++)
            if (value > i && (existentAlternatives & (1 << i)) == 0)
                repeatAlternative |= 1 << i;
        return repeatAlternative;
    }

    protected Lyric ReadLyrics()
    {
        var lyric = new Lyric { From = ReadInt(), Lyrics = ReadStringInteger() };
        for (int i = 0; i < 4; i++)
        {
            ReadInt();
            ReadStringInteger();
        }
        return lyric;
    }

    protected Duration ReadDuration(int flags, bool allowDivision13)
    {
        var duration = new Duration();
        sbyte b = ReadSByte();
        duration.Value = b switch
        {
            -2 => Duration.Whole,
            -1 => Duration.Half,
            0 => Duration.Quarter,
            1 => Duration.Eighth,
            2 => Duration.Sixteenth,
            3 => Duration.ThirtySecond,
            4 => Duration.SixtyFourth,
            _ => Duration.Quarter,
        };
        duration.Dotted = (flags & 0x01) != 0;
        if ((flags & 0x20) != 0)
        {
            int divisionType = ReadInt();
            (int enters, int times) = divisionType switch
            {
                3 => (3, 2),
                5 => (5, 4),
                6 => (6, 4),
                7 => (7, 4),
                9 => (9, 8),
                10 => (10, 8),
                11 => (11, 8),
                12 => (12, 8),
                13 when allowDivision13 => (13, 8),
                _ => (1, 1),
            };
            duration.Division.Enters = enters;
            duration.Division.Times = times;
        }
        return duration;
    }

    protected void ReadBend(NoteEffect effect)
    {
        var bend = new EffectBend();
        Skip(5);
        int points = ReadInt();
        for (int i = 0; i < points; i++)
        {
            int position = ReadInt();
            int value = ReadInt();
            ReadSByte(); // vibrato, ignored
            bend.AddPoint(
                JavaRound(position * EffectBend.MaxPositionLength / (double)GpBendPosition),
                JavaRound(value * EffectBend.SemitoneLength / (double)GpBendSemitone));
        }
        if (bend.Points.Count > 0) effect.Bend = bend;
    }

    protected void ReadTremoloBarMulti(NoteEffect effect)
    {
        var tremoloBar = new EffectTremoloBar();
        Skip(5);
        int points = ReadInt();
        for (int i = 0; i < points; i++)
        {
            int position = ReadInt();
            int value = ReadInt();
            ReadSByte();
            tremoloBar.AddPoint(
                JavaRound(position * EffectTremoloBar.MaxPositionLength / (double)GpBendPosition),
                JavaRound(value / (GpBendSemitone * 2.0)));
        }
        if (tremoloBar.Points.Count > 0) effect.TremoloBar = tremoloBar;
    }

    protected void ReadTremoloBarSingle(NoteEffect effect)
    {
        int value = ReadInt();
        var tremoloBar = new EffectTremoloBar();
        tremoloBar.AddPoint(0, 0);
        tremoloBar.AddPoint(EffectTremoloBar.MaxPositionLength / 2, JavaRound(-(value / (GpBendSemitone * 2.0))));
        tremoloBar.AddPoint(EffectTremoloBar.MaxPositionLength, 0);
        effect.TremoloBar = tremoloBar;
    }

    protected void ReadGraceGp34(NoteEffect effect)
    {
        int fret = ReadUnsignedByte();
        var grace = new EffectGrace
        {
            OnBeat = false,
            Dead = fret == 255,
            Fret = fret == 255 ? 0 : fret,
            Dynamic = Velocities.MinVelocity + Velocities.VelocityIncrement * ReadUnsignedByte() - Velocities.VelocityIncrement,
        };
        int transition = ReadUnsignedByte();
        grace.Transition = transition switch
        {
            1 => EffectGrace.TransitionSlide,
            2 => EffectGrace.TransitionBend,
            3 => EffectGrace.TransitionHammer,
            _ => EffectGrace.TransitionNone,
        };
        grace.Duration = ReadUnsignedByte();
        effect.Grace = grace;
    }

    protected void ReadGraceGp5(NoteEffect effect)
    {
        int fret = ReadUnsignedByte();
        int dynamic = ReadUnsignedByte();
        int transition = ReadSByte();
        int duration = ReadUnsignedByte();
        int flags = ReadUnsignedByte();
        var grace = new EffectGrace
        {
            Fret = fret,
            Dynamic = Velocities.MinVelocity + Velocities.VelocityIncrement * dynamic - Velocities.VelocityIncrement,
            Duration = duration,
            Dead = (flags & 0x01) != 0,
            OnBeat = (flags & 0x02) != 0,
        };
        grace.Transition = transition switch
        {
            1 => EffectGrace.TransitionSlide,
            2 => EffectGrace.TransitionBend,
            3 => EffectGrace.TransitionHammer,
            _ => EffectGrace.TransitionNone,
        };
        effect.Grace = grace;
    }

    protected void ReadTremoloPicking(NoteEffect effect)
    {
        int value = ReadUnsignedByte();
        var tp = new EffectTremoloPicking();
        if (value == 1) { tp.Duration.Value = Duration.Eighth; effect.TremoloPicking = tp; }
        else if (value == 2) { tp.Duration.Value = Duration.Sixteenth; effect.TremoloPicking = tp; }
        else if (value == 3) { tp.Duration.Value = Duration.ThirtySecond; effect.TremoloPicking = tp; }
    }

    protected void ReadTrill(NoteEffect effect)
    {
        int fret = ReadSByte();
        int period = ReadSByte();
        var trill = new EffectTrill { Fret = fret };
        if (period == 1) { trill.Duration.Value = Duration.Sixteenth; effect.Trill = trill; }
        else if (period == 2) { trill.Duration.Value = Duration.ThirtySecond; effect.Trill = trill; }
        else if (period == 3) { trill.Duration.Value = Duration.SixtyFourth; effect.Trill = trill; }
    }

    /// <summary>GP3 chord layout (GP3InputStream.readChord): the "new" form
    /// is skip 25, a 34-byte name, first fret, 6 frets, skip 36.</summary>
    protected void ReadChordGp34(int strings, Beat beat)
    {
        var chord = new Chord(strings);
        int header = ReadUnsignedByte();
        if ((header & 0x01) == 0)
        {
            chord.Name = ReadStringByteSizeOfInteger();
            chord.FirstFret = ReadInt();
            if (chord.FirstFret != 0)
                for (int i = 0; i < 6; i++)
                {
                    int fret = ReadInt();
                    if (i < chord.CountStrings) chord.AddFretValue(i, fret);
                }
        }
        else
        {
            Skip(25);
            chord.Name = ReadStringByte(34);
            chord.FirstFret = ReadInt();
            for (int i = 0; i < 6; i++)
            {
                int fret = ReadInt();
                if (i < chord.CountStrings) chord.AddFretValue(i, fret);
            }
            Skip(36);
        }
        // A named diagram whose strings are all muted is still a
        // chord the user placed: keep it.
        if (chord.CountNotes() > 0 || !string.IsNullOrEmpty(chord.Name)) beat.Chord = chord;
    }

    /// <summary>GP4 chord layout (GP4InputStream.readChord): the "new" form
    /// is skip 16, a 21-byte name, skip 4, first fret, 7 frets, skip 32.
    /// This used to share ReadChordGp34 with GP3, which misparsed real GP4
    /// chord diagrams by 18 bytes (fixed when GP4 export was added).</summary>
    protected void ReadChordGp4(int strings, Beat beat)
    {
        var chord = new Chord(strings);
        int header = ReadUnsignedByte();
        if ((header & 0x01) == 0)
        {
            chord.Name = ReadStringByteSizeOfInteger();
            chord.FirstFret = ReadInt();
            if (chord.FirstFret != 0)
                for (int i = 0; i < 6; i++)
                {
                    int fret = ReadInt();
                    if (i < chord.CountStrings) chord.AddFretValue(i, fret);
                }
        }
        else
        {
            Skip(16);
            chord.Name = ReadStringByte(21);
            Skip(4);
            chord.FirstFret = ReadInt();
            for (int i = 0; i < 7; i++)
            {
                int fret = ReadInt();
                if (i < chord.CountStrings) chord.AddFretValue(i, fret);
            }
            Skip(32);
        }
        // A named diagram whose strings are all muted is still a
        // chord the user placed: keep it.
        if (chord.CountNotes() > 0 || !string.IsNullOrEmpty(chord.Name)) beat.Chord = chord;
    }

    protected void ReadChordGp5(int strings, Beat beat)
    {
        var chord = new Chord(strings);
        Skip(17);
        chord.Name = ReadStringByte(21);
        Skip(4);
        chord.FirstFret = ReadInt();
        for (int i = 0; i < 7; i++)
        {
            int fret = ReadInt();
            if (i < chord.CountStrings) chord.AddFretValue(i, fret);
        }
        Skip(32);
        // A named diagram whose strings are all muted is still a
        // chord the user placed: keep it.
        if (chord.CountNotes() > 0 || !string.IsNullOrEmpty(chord.Name)) beat.Chord = chord;
    }

    protected void ReadText(Beat beat)
    {
        beat.Text = new BeatText { Value = ReadStringByteSizeOfInteger(), Beat = beat };
    }

    /// <summary>GTPSongNormalizer: fix percussion channels whose bank wasn't
    /// set to 128 (gm-channel-1 == "9" forces bank 128; percussion channels
    /// get program 0 and both gm-channel params forced to "9").</summary>
    protected static void NormalizeSong(Song song)
    {
        foreach (var channel in song.Channels)
        {
            if (!channel.IsPercussionChannel
                && channel.GetParameter("gm-channel-1") == "9")
                channel.Bank = Channel.DefaultPercussionBank;
            if (channel.IsPercussionChannel)
            {
                channel.Program = 0;
                channel.Bank = Channel.DefaultPercussionBank;
                channel.SetParameter("gm-channel-1", "9");
                channel.SetParameter("gm-channel-2", "9");
            }
        }
    }

    protected static Song Finish(Song song)
    {
        NormalizeSong(song);
        SongManager.OrderBeats(song);
        return song;
    }

    protected static int GpVelocity(int index) => Velocities.MinVelocity + Velocities.VelocityIncrement * index - Velocities.VelocityIncrement;
}

/// <summary>Guitar Pro 3 reader.</summary>
public static class Gp3Reader
{
    private static readonly string[] SupportedVersions = { "FICHIER GUITAR PRO v3.00" };

    public static Song Read(Stream input)
    {
        try
        {
            var impl = new Impl(input);
            var song = impl.ReadSong();
            GuitarProReader.LastReport = impl.Report;
            return song;
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read GP3 file: " + ex.Message, ex); }
    }

    private sealed class Impl : GtpReader
    {
        public Impl(Stream input) : base(input) { }

        public Song ReadSong()
        {
            ReadVersion(SupportedVersions);
            var song = new Song();
            ReadInfo(song);
            TripletFeel = ReadBool() ? MeasureHeader.TripletFeelEighth : MeasureHeader.TripletFeelNone;
            int tempoValue = ReadInt();
            KeySignature = ReadKeySignature();
            Skip(3);
            var channels = ReadChannels();
            int measures = CheckElementCount(ReadInt(), "measures");
            int tracks = CheckElementCount(ReadInt(), "tracks");
            KeySignatures = new int[measures];
            if (measures > 0) KeySignatures[0] = KeySignature;
            ReadMeasureHeaders(song, measures);
            for (int number = 1; number <= tracks; number++)
                song.AddTrack(ReadTrack(song, number, channels));
            ReadMeasures(song, measures, tracks, tempoValue);
            Report.Complete(song.Tracks.Select(t => t.Name));
            return Finish(song);
        }

        private void ReadInfo(Song song)
        {
            song.Name = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger(); // subtitle, discarded
            song.Artist = ReadStringByteSizeOfInteger();
            song.Album = ReadStringByteSizeOfInteger();
            song.Author = ReadStringByteSizeOfInteger();
            song.Copyright = ReadStringByteSizeOfInteger();
            song.Writer = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger(); // tab author, discarded
            int comments = ReadInt();
            for (int i = 0; i < comments; i++)
                song.Comments += ReadStringByteSizeOfInteger();
        }

        private void ReadMeasureHeaders(Song song, int count)
        {
            var timeSignature = new TimeSignature();
            for (int i = 0; i < count; i++)
            {
                song.AddMeasureHeader(ReadMeasureHeader(song, i + 1, timeSignature));
                if (i + 1 < count) KeySignatures[i + 1] = KeySignatures[i];
            }
        }

        private MeasureHeader ReadMeasureHeader(Song song, int number, TimeSignature timeSignature)
        {
            int flags = ReadUnsignedByte();
            var header = new MeasureHeader { Number = number };
            header.Tempo.SetQuarterValue(120);
            header.TripletFeel = TripletFeel;
            header.RepeatOpen = (flags & 0x04) != 0;
            if ((flags & 0x01) != 0) timeSignature.Numerator = ReadSByte();
            if ((flags & 0x02) != 0) timeSignature.Denominator.Value = ReadSByte();
            header.TimeSignature.CopyFrom(timeSignature);
            if ((flags & 0x08) != 0) header.RepeatClose = ReadSByte();
            if ((flags & 0x10) != 0) header.RepeatAlternative = ParseRepeatAlternative(song, number, ReadUnsignedByte());
            if ((flags & 0x20) != 0) header.Marker = ReadMarker(number);
            if ((flags & 0x40) != 0)
            {
                KeySignatures[number - 1] = ReadKeySignature();
                Skip(1);
            }
            return header;
        }

        private Track ReadTrack(Song song, int number, List<Channel> channels)
        {
            var track = new Track { Number = number };
            ReadUnsignedByte(); // flags
            track.Name = ReadStringByte(40);
            int stringCount = ReadInt();
            for (int i = 0; i < 7; i++)
            {
                int tuning = ReadInt();
                if (stringCount > i)
                    track.Strings.Add(new TrackString { Number = i + 1, Value = tuning });
            }
            ReadInt(); // port?, discarded
            ReadChannel(song, track, channels);
            ReadInt();
            track.Offset = ReadInt();
            ReadColor(track.Color);
            return track;
        }

        private void ReadMeasures(Song song, int measures, int tracks, int tempoValue)
        {
            var tempo = new Tempo();
            tempo.SetQuarterValue(tempoValue);
            long start = Duration.QuarterTime;
            for (int i = 0; i < measures; i++)
            {
                var header = song.MeasureHeaders[i];
                header.SetStart(start);
                for (int j = 0; j < tracks; j++)
                {
                    var track = song.Tracks[j];
                    var measure = new Measure(header);
                    track.AddMeasure(measure);
                    ReadMeasure(measure, track, tempo);
                }
                header.Tempo.CopyFrom(tempo);
                start += header.GetLength();
            }
        }

        private void ReadMeasure(Measure measure, Track track, Tempo tempo)
        {
            long nextNoteStart = measure.Start;
            int numberOfBeats = ReadInt();
            for (int i = 0; i < numberOfBeats; i++)
                nextNoteStart += ReadBeat(nextNoteStart, measure, track, tempo);
            measure.Clef = GetClef(track);
            measure.KeySignature = KeySignatures[measure.Number - 1];
        }

        private long ReadBeat(long start, Measure measure, Track track, Tempo tempo)
        {
            int flags = ReadUnsignedByte();
            if ((flags & 0x40) != 0) ReadUnsignedByte();
            var beat = new Beat();
            var voice = beat.Voices[0];
            var duration = ReadDuration(flags, allowDivision13: false);
            var effect = new NoteEffect();
            if ((flags & 0x02) != 0) ReadChordGp34(track.StringCount, beat);
            if ((flags & 0x04) != 0) ReadText(beat);
            if ((flags & 0x08) != 0) ReadBeatEffects(beat, effect);
            if ((flags & 0x10) != 0) ReadMixChange(tempo);
            int stringFlags = ReadUnsignedByte();
            for (int i = 6; i >= 0; i--)
            {
                if ((stringFlags & (1 << i)) != 0 && (6 - i) < track.StringCount)
                {
                    var str = track.GetString((6 - i) + 1)!;
                    voice.AddNote(ReadNote(str, track, effect.Clone()));
                }
                else if ((stringFlags & (1 << i)) != 0)
                {
                    // A note flagged on a string the track does not
                    // have: its bytes are still in the stream and must
                    // be consumed, or every following beat desyncs.
                    // Read against a dummy string,
                    // discard the note, count the drop.
                    var dummy = new TrackString { Number = (6 - i) + 1, Value = 0 };
                    ReadNote(dummy, track, effect.Clone());
                    Report.NoteDropped(track.Name);
                }
            }
            beat.SetStart(start);
            voice.Empty = false;
            voice.Duration.CopyFrom(duration);
            measure.AddBeat(beat);
            return duration.GetTime();
        }

        private Note ReadNote(TrackString @string, Track track, NoteEffect effect)
        {
            int flags = ReadUnsignedByte();
            var note = new Note { String = @string.Number, Effect = effect };
            effect.GhostNote = (flags & 0x04) != 0;
            if ((flags & 0x20) != 0)
            {
                int noteType = ReadUnsignedByte();
                note.TiedNote = noteType == 0x02;
                effect.DeadNote = noteType == 0x03;
            }
            if ((flags & 0x01) != 0) Skip(2);
            if ((flags & 0x10) != 0) note.Velocity = GpVelocity(ReadSByte());
            if ((flags & 0x20) != 0)
            {
                int fret = ReadSByte();
                int value = note.TiedNote ? GetTiedNoteValue(@string.Number, track, bothVoices: false) : fret;
                note.Value = ReadFretValue(value);
            }
            if ((flags & 0x80) != 0) Skip(2);
            if ((flags & 0x08) != 0) ReadNoteEffects(effect);
            return note;
        }

        private void ReadNoteEffects(NoteEffect effect)
        {
            int flags = ReadUnsignedByte();
            effect.Hammer = (flags & 0x02) != 0;
            effect.Slide = (flags & 0x04) != 0;
            effect.LetRing = (flags & 0x08) != 0;
            if ((flags & 0x01) != 0) ReadBend(effect);
            if ((flags & 0x10) != 0) ReadGraceGp34(effect);
        }

        private void ReadBeatEffects(Beat beat, NoteEffect effect)
        {
            int flags = ReadUnsignedByte();
            effect.Vibrato = (flags & 0x01) != 0 || (flags & 0x02) != 0;
            effect.FadeIn = (flags & 0x10) != 0;
            if ((flags & 0x20) != 0)
            {
                int type = ReadUnsignedByte();
                if (type == 0) ReadTremoloBarSingle(effect);
                else
                {
                    effect.Tapping = type == 1;
                    effect.Slapping = type == 2;
                    effect.Popping = type == 3;
                    ReadInt();
                }
            }
            if ((flags & 0x40) != 0)
            {
                int strokeDown = ReadSByte();
                int strokeUp = ReadSByte();
                if (strokeDown > 0)
                {
                    beat.Stroke.Direction = Stroke.Down;
                    beat.Stroke.Value = ToStrokeValue(strokeDown);
                }
                else if (strokeUp > 0)
                {
                    beat.Stroke.Direction = Stroke.Up;
                    beat.Stroke.Value = ToStrokeValue(strokeUp);
                }
            }
            if ((flags & 0x04) != 0)
                effect.Harmonic = new EffectHarmonic { Type = EffectHarmonic.TypeNatural };
            if ((flags & 0x08) != 0)
                effect.Harmonic = new EffectHarmonic { Type = EffectHarmonic.TypeArtificial, Data = 0 };
        }

        private void ReadMixChange(Tempo tempo)
        {
            int instrument = ReadSByte();
            int volume = ReadSByte();
            int pan = ReadSByte();
            int chorus = ReadSByte();
            int reverb = ReadSByte();
            int phaser = ReadSByte();
            int tremolo = ReadSByte();
            int tempoValue = ReadInt();
            if (volume >= 0) ReadSByte();
            if (pan >= 0) ReadSByte();
            if (chorus >= 0) ReadSByte();
            if (reverb >= 0) ReadSByte();
            if (phaser >= 0) ReadSByte();
            if (tremolo >= 0) ReadSByte();
            if (tempoValue >= 0)
            {
                tempo.SetQuarterValue(tempoValue);
                ReadSByte();
            }
            // Only the tempo is imported; anything else the change
            // carried is counted in the drop report.
            NoteMixChange(instrument, volume, pan, chorus, reverb, phaser, tremolo);
        }
    }
}

/// <summary>Guitar Pro 4 reader. Differs from GP3: lyrics block,
/// octave byte, two-byte note/beat effects, trill/tremolo-picking/harmonic
/// types, pick stroke, trailing mix-change byte, accentuated notes.</summary>
public static class Gp4Reader
{
    private static readonly string[] SupportedVersions =
        { "FICHIER GUITAR PRO v4.00", "FICHIER GUITAR PRO v4.06", "FICHIER GUITAR PRO L4.06" };

    public static Song Read(Stream input)
    {
        try
        {
            var impl = new Impl(input);
            var song = impl.ReadSong();
            GuitarProReader.LastReport = impl.Report;
            return song;
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read GP4 file: " + ex.Message, ex); }
    }

    private sealed class Impl : GtpReader
    {
        public Impl(Stream input) : base(input) { }

        public Song ReadSong()
        {
            ReadVersion(SupportedVersions);
            var song = new Song();
            ReadInfo(song);
            TripletFeel = ReadBool() ? MeasureHeader.TripletFeelEighth : MeasureHeader.TripletFeelNone;
            int lyricTrack = ReadInt();
            var lyric = ReadLyrics();
            int tempoValue = ReadInt();
            KeySignature = ReadKeySignature();
            Skip(3);
            ReadSByte(); // octave
            var channels = ReadChannels();
            int measures = CheckElementCount(ReadInt(), "measures");
            int tracks = CheckElementCount(ReadInt(), "tracks");
            KeySignatures = new int[measures];
            if (measures > 0) KeySignatures[0] = KeySignature;
            ReadMeasureHeaders(song, measures);
            for (int number = 1; number <= tracks; number++)
                song.AddTrack(ReadTrack(song, number, channels, number == lyricTrack ? lyric : new Lyric()));
            ReadMeasures(song, measures, tracks, tempoValue);
            Report.Complete(song.Tracks.Select(t => t.Name));
            return Finish(song);
        }

        private void ReadInfo(Song song)
        {
            song.Name = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger();
            song.Artist = ReadStringByteSizeOfInteger();
            song.Album = ReadStringByteSizeOfInteger();
            song.Author = ReadStringByteSizeOfInteger();
            song.Copyright = ReadStringByteSizeOfInteger();
            song.Writer = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger();
            int comments = ReadInt();
            for (int i = 0; i < comments; i++)
                song.Comments += ReadStringByteSizeOfInteger();
        }

        private void ReadMeasureHeaders(Song song, int count)
        {
            var timeSignature = new TimeSignature();
            for (int i = 0; i < count; i++)
            {
                song.AddMeasureHeader(ReadMeasureHeader(song, i + 1, timeSignature));
                if (i + 1 < count) KeySignatures[i + 1] = KeySignatures[i];
            }
        }

        private MeasureHeader ReadMeasureHeader(Song song, int number, TimeSignature timeSignature)
        {
            int flags = ReadUnsignedByte();
            var header = new MeasureHeader { Number = number };
            header.Tempo.SetQuarterValue(120);
            header.TripletFeel = TripletFeel;
            header.RepeatOpen = (flags & 0x04) != 0;
            if ((flags & 0x01) != 0) timeSignature.Numerator = ReadSByte();
            if ((flags & 0x02) != 0) timeSignature.Denominator.Value = ReadSByte();
            header.TimeSignature.CopyFrom(timeSignature);
            if ((flags & 0x08) != 0) header.RepeatClose = ReadSByte();
            if ((flags & 0x10) != 0) header.RepeatAlternative = ParseRepeatAlternative(song, number, ReadUnsignedByte());
            if ((flags & 0x20) != 0) header.Marker = ReadMarker(number);
            if ((flags & 0x40) != 0)
            {
                KeySignatures[number - 1] = ReadKeySignature();
                Skip(1);
            }
            return header;
        }

        private Track ReadTrack(Song song, int number, List<Channel> channels, Lyric lyrics)
        {
            var track = new Track { Number = number, Lyrics = lyrics };
            ReadUnsignedByte();
            track.Name = ReadStringByte(40);
            int stringCount = ReadInt();
            for (int i = 0; i < 7; i++)
            {
                int tuning = ReadInt();
                if (stringCount > i)
                    track.Strings.Add(new TrackString { Number = i + 1, Value = tuning });
            }
            ReadInt();
            ReadChannel(song, track, channels);
            ReadInt();
            track.Offset = ReadInt();
            ReadColor(track.Color);
            return track;
        }

        private void ReadMeasures(Song song, int measures, int tracks, int tempoValue)
        {
            var tempo = new Tempo();
            tempo.SetQuarterValue(tempoValue);
            long start = Duration.QuarterTime;
            for (int i = 0; i < measures; i++)
            {
                var header = song.MeasureHeaders[i];
                header.SetStart(start);
                for (int j = 0; j < tracks; j++)
                {
                    var track = song.Tracks[j];
                    var measure = new Measure(header);
                    track.AddMeasure(measure);
                    ReadMeasure(measure, track, tempo);
                }
                header.Tempo.CopyFrom(tempo);
                start += header.GetLength();
            }
        }

        private void ReadMeasure(Measure measure, Track track, Tempo tempo)
        {
            long nextNoteStart = measure.Start;
            int numberOfBeats = ReadInt();
            for (int i = 0; i < numberOfBeats; i++)
                nextNoteStart += ReadBeat(nextNoteStart, measure, track, tempo);
            measure.Clef = GetClef(track);
            measure.KeySignature = KeySignatures[measure.Number - 1];
        }

        private long ReadBeat(long start, Measure measure, Track track, Tempo tempo)
        {
            int flags = ReadUnsignedByte();
            if ((flags & 0x40) != 0) ReadUnsignedByte();
            var beat = new Beat();
            var voice = beat.Voices[0];
            var duration = ReadDuration(flags, allowDivision13: false);
            var effect = new NoteEffect();
            if ((flags & 0x02) != 0) ReadChordGp4(track.StringCount, beat);
            if ((flags & 0x04) != 0) ReadText(beat);
            if ((flags & 0x08) != 0) ReadBeatEffects(beat, effect);
            if ((flags & 0x10) != 0) ReadMixChange(tempo);
            int stringFlags = ReadUnsignedByte();
            for (int i = 6; i >= 0; i--)
            {
                if ((stringFlags & (1 << i)) != 0 && (6 - i) < track.StringCount)
                {
                    var str = track.GetString((6 - i) + 1)!;
                    voice.AddNote(ReadNote(str, track, effect.Clone()));
                }
                else if ((stringFlags & (1 << i)) != 0)
                {
                    // A note flagged on a string the track does not
                    // have: its bytes are still in the stream and must
                    // be consumed, or every following beat desyncs.
                    // Read against a dummy string,
                    // discard the note, count the drop.
                    var dummy = new TrackString { Number = (6 - i) + 1, Value = 0 };
                    ReadNote(dummy, track, effect.Clone());
                    Report.NoteDropped(track.Name);
                }
            }
            beat.SetStart(start);
            voice.Empty = false;
            voice.Duration.CopyFrom(duration);
            measure.AddBeat(beat);
            return duration.GetTime();
        }

        private Note ReadNote(TrackString @string, Track track, NoteEffect effect)
        {
            int flags = ReadUnsignedByte();
            var note = new Note { String = @string.Number, Effect = effect };
            effect.AccentuatedNote = (flags & 0x40) != 0;
            effect.GhostNote = (flags & 0x04) != 0;
            if ((flags & 0x20) != 0)
            {
                int noteType = ReadUnsignedByte();
                note.TiedNote = noteType == 0x02;
                effect.DeadNote = noteType == 0x03;
            }
            if ((flags & 0x01) != 0) Skip(2);
            if ((flags & 0x10) != 0) note.Velocity = GpVelocity(ReadSByte());
            if ((flags & 0x20) != 0)
            {
                int fret = ReadSByte();
                int value = note.TiedNote ? GetTiedNoteValue(@string.Number, track, bothVoices: false) : fret;
                note.Value = ReadFretValue(value);
            }
            if ((flags & 0x80) != 0) Skip(2);
            if ((flags & 0x08) != 0) ReadNoteEffects(effect);
            return note;
        }

        private void ReadNoteEffects(NoteEffect effect)
        {
            int flags1 = ReadUnsignedByte();
            int flags2 = ReadUnsignedByte();
            effect.Hammer = (flags1 & 0x02) != 0;
            effect.LetRing = (flags1 & 0x08) != 0;
            effect.Vibrato = (flags2 & 0x40) != 0 || effect.Vibrato;
            effect.PalmMute = (flags2 & 0x02) != 0;
            effect.Staccato = (flags2 & 0x01) != 0;
            if ((flags1 & 0x01) != 0) ReadBend(effect);
            if ((flags1 & 0x10) != 0) ReadGraceGp34(effect);
            if ((flags2 & 0x04) != 0) ReadTremoloPicking(effect);
            if ((flags2 & 0x08) != 0)
            {
                effect.Slide = true;
                ReadSByte(); // slide type, discarded
            }
            if ((flags2 & 0x10) != 0)
            {
                // An unknown type byte assigns NO harmonic (matching
                // the GP5 reader); the old code assigned the default
                // (natural) harmonic for any unrecognised byte.
                int type = ReadSByte();
                EffectHarmonic? harmonic = type switch
                {
                    1 => new EffectHarmonic { Type = EffectHarmonic.TypeNatural },
                    3 => new EffectHarmonic { Type = EffectHarmonic.TypeTapped },
                    4 => new EffectHarmonic { Type = EffectHarmonic.TypePinch },
                    5 => new EffectHarmonic { Type = EffectHarmonic.TypeSemi },
                    15 => new EffectHarmonic { Type = EffectHarmonic.TypeArtificial, Data = 2 },
                    17 => new EffectHarmonic { Type = EffectHarmonic.TypeArtificial, Data = 3 },
                    22 => new EffectHarmonic { Type = EffectHarmonic.TypeArtificial, Data = 0 },
                    _ => null,
                };
                if (harmonic != null) effect.Harmonic = harmonic;
            }
            if ((flags2 & 0x20) != 0) ReadTrill(effect);
        }

        private void ReadBeatEffects(Beat beat, NoteEffect effect)
        {
            int flags1 = ReadUnsignedByte();
            int flags2 = ReadUnsignedByte();
            effect.FadeIn = (flags1 & 0x10) != 0;
            effect.Vibrato = (flags1 & 0x02) != 0;
            if ((flags1 & 0x20) != 0)
            {
                int type = ReadUnsignedByte();
                effect.Tapping = type == 1;
                effect.Slapping = type == 2;
                effect.Popping = type == 3;
            }
            if ((flags2 & 0x04) != 0) ReadTremoloBarMulti(effect);
            if ((flags1 & 0x40) != 0)
            {
                int strokeDown = ReadSByte();
                int strokeUp = ReadSByte();
                if (strokeDown > 0)
                {
                    beat.Stroke.Direction = Stroke.Down;
                    beat.Stroke.Value = ToStrokeValue(strokeDown);
                }
                else if (strokeUp > 0)
                {
                    beat.Stroke.Direction = Stroke.Up;
                    beat.Stroke.Value = ToStrokeValue(strokeUp);
                }
            }
            if ((flags2 & 0x02) != 0)
            {
                int direction = ReadSByte();
                if ((direction & 0x01) != 0) beat.PickStroke.Direction = PickStroke.Up;
                else if ((direction & 0x02) != 0) beat.PickStroke.Direction = PickStroke.Down;
            }
        }

        private void ReadMixChange(Tempo tempo)
        {
            int instrument = ReadSByte();
            int volume = ReadSByte();
            int pan = ReadSByte();
            int chorus = ReadSByte();
            int reverb = ReadSByte();
            int phaser = ReadSByte();
            int tremolo = ReadSByte();
            int tempoValue = ReadInt();
            if (volume >= 0) ReadSByte();
            if (pan >= 0) ReadSByte();
            if (chorus >= 0) ReadSByte();
            if (reverb >= 0) ReadSByte();
            if (phaser >= 0) ReadSByte();
            if (tremolo >= 0) ReadSByte();
            if (tempoValue >= 0)
            {
                tempo.SetQuarterValue(tempoValue);
                ReadSByte();
            }
            ReadSByte(); // trailing byte (GP4 only)
            NoteMixChange(instrument, volume, pan, chorus, reverb, phaser, tremolo);
        }
    }
}

/// <summary>Guitar Pro 5 reader. Differs from GP4: page setup,
/// per-measure triplet feel, two voices merged by start, new chord layout,
/// v5.10 extra bytes, artificial-harmonic reader, stroke bytes up-then-down.</summary>
public static class Gp5Reader
{
    private static readonly string[] SupportedVersions = { "FICHIER GUITAR PRO v5.00", "FICHIER GUITAR PRO v5.10" };

    public static Song Read(Stream input)
    {
        try
        {
            var impl = new Impl(input);
            var song = impl.ReadSong();
            GuitarProReader.LastReport = impl.Report;
            return song;
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read GP5 file: " + ex.Message, ex); }
    }

    private sealed class Impl : GtpReader
    {
        public Impl(Stream input) : base(input) { }

        public Song ReadSong()
        {
            ReadVersion(SupportedVersions);
            var song = new Song();
            ReadInfo(song);
            int lyricTrack = ReadInt();
            var lyric = ReadLyrics();
            ReadPageSetup();
            int tempoValue = ReadInt();
            if (VersionCode > 0) Skip(1);
            KeySignature = ReadKeySignature();
            Skip(3);
            ReadSByte(); // octave
            var channels = ReadChannels();
            Skip(42);
            int measures = CheckElementCount(ReadInt(), "measures");
            int tracks = CheckElementCount(ReadInt(), "tracks");
            KeySignatures = new int[measures];
            if (measures > 0) KeySignatures[0] = KeySignature;
            ReadMeasureHeaders(song, measures);
            for (int number = 1; number <= tracks; number++)
                song.AddTrack(ReadTrack(song, number, channels, number == lyricTrack ? lyric : new Lyric()));
            Skip(VersionCode == 0 ? 2 : 1);
            ReadMeasures(song, measures, tracks, tempoValue);
            Report.Complete(song.Tracks.Select(t => t.Name));
            return Finish(song);
        }

        private void ReadInfo(Song song)
        {
            song.Name = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger(); // subtitle
            song.Artist = ReadStringByteSizeOfInteger();
            song.Album = ReadStringByteSizeOfInteger();
            song.Author = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger(); // lyricist
            song.Copyright = ReadStringByteSizeOfInteger();
            song.Writer = ReadStringByteSizeOfInteger();
            ReadStringByteSizeOfInteger(); // instructions
            int comments = ReadInt();
            for (int i = 0; i < comments; i++)
                song.Comments += ReadStringByteSizeOfInteger();
        }

        private void ReadPageSetup()
        {
            Skip(VersionCode > 0 ? 49 : 30);
            for (int i = 0; i < 11; i++)
            {
                Skip(4);
                ReadStringByte(0);
            }
        }

        private void ReadMeasureHeaders(Song song, int count)
        {
            var timeSignature = new TimeSignature();
            for (int i = 0; i < count; i++)
            {
                if (i > 0) Skip(1);
                song.AddMeasureHeader(ReadMeasureHeader(i, timeSignature));
                if (i + 1 < count) KeySignatures[i + 1] = KeySignatures[i];
            }
        }

        private MeasureHeader ReadMeasureHeader(int index, TimeSignature timeSignature)
        {
            int flags = ReadUnsignedByte();
            var header = new MeasureHeader { Number = index + 1 };
            header.Tempo.SetQuarterValue(120);
            header.RepeatOpen = (flags & 0x04) != 0;
            if ((flags & 0x01) != 0) timeSignature.Numerator = ReadSByte();
            if ((flags & 0x02) != 0) timeSignature.Denominator.Value = ReadSByte();
            header.TimeSignature.CopyFrom(timeSignature);
            if ((flags & 0x08) != 0) header.RepeatClose = (ReadSByte() & 0xff) - 1;
            if ((flags & 0x20) != 0) header.Marker = ReadMarker(header.Number);
            if ((flags & 0x40) != 0)
            {
                KeySignatures[index] = ReadKeySignature();
                Skip(1);
            }
            if ((flags & 0x01) != 0 || (flags & 0x02) != 0) Skip(4);
            if ((flags & 0x10) != 0) header.RepeatAlternative = ReadUnsignedByte();
            else Skip(1);
            int tripletFeel = ReadSByte();
            header.TripletFeel = tripletFeel switch
            {
                1 => MeasureHeader.TripletFeelEighth,
                2 => MeasureHeader.TripletFeelSixteenth,
                _ => MeasureHeader.TripletFeelNone,
            };
            return header;
        }

        private Track ReadTrack(Song song, int number, List<Channel> channels, Lyric lyrics)
        {
            ReadUnsignedByte();
            if (number == 1 || VersionCode == 0) Skip(1);
            var track = new Track { Number = number, Lyrics = lyrics };
            track.Name = ReadStringByte(40);
            int stringCount = ReadInt();
            for (int i = 0; i < 7; i++)
            {
                int tuning = ReadInt();
                if (stringCount > i)
                    track.Strings.Add(new TrackString { Number = i + 1, Value = tuning });
            }
            ReadInt();
            ReadChannel(song, track, channels);
            ReadInt();
            track.Offset = ReadInt();
            ReadColor(track.Color);
            Skip(VersionCode > 0 ? 49 : 44);
            if (VersionCode > 0)
            {
                ReadStringByteSizeOfInteger();
                ReadStringByteSizeOfInteger();
            }
            return track;
        }

        private void ReadMeasures(Song song, int measures, int tracks, int tempoValue)
        {
            var tempo = new Tempo();
            tempo.SetQuarterValue(tempoValue);
            long start = Duration.QuarterTime;
            for (int i = 0; i < measures; i++)
            {
                var header = song.MeasureHeaders[i];
                header.SetStart(start);
                for (int j = 0; j < tracks; j++)
                {
                    var track = song.Tracks[j];
                    var measure = new Measure(header);
                    track.AddMeasure(measure);
                    ReadMeasure(measure, track, tempo);
                    Skip(1);
                }
                header.Tempo.CopyFrom(tempo);
                start += header.GetLength();
            }
        }

        private void ReadMeasure(Measure measure, Track track, Tempo tempo)
        {
            for (int voice = 0; voice < 2; voice++)
            {
                long start = measure.Start;
                int beats = ReadInt();
                for (int i = 0; i < beats; i++)
                    start += ReadBeat(start, measure, track, tempo, voice);
            }
            var emptyBeats = new List<Beat>();
            foreach (var beat in measure.Beats)
            {
                bool empty = true;
                foreach (var v in beat.Voices)
                    if (!v.IsEmpty) empty = false;
                if (empty) emptyBeats.Add(beat);
            }
            foreach (var beat in emptyBeats) measure.RemoveBeat(beat);
            measure.Clef = GetClef(track);
            measure.KeySignature = KeySignatures[measure.Number - 1];
        }

        private Beat GetBeat(Measure measure, long start)
        {
            foreach (var beat in measure.Beats)
                if (beat.EffectiveStart == start) return beat;
            var newBeat = new Beat();
            newBeat.SetStart(start);
            measure.AddBeat(newBeat);
            return newBeat;
        }

        private long ReadBeat(long start, Measure measure, Track track, Tempo tempo, int voiceIndex)
        {
            int flags = ReadUnsignedByte();
            var beat = GetBeat(measure, start);
            var voice = beat.Voices[voiceIndex];
            if ((flags & 0x40) != 0)
            {
                int beatType = ReadUnsignedByte();
                voice.SetEmptyFlag((beatType & 0x02) == 0);
            }
            var duration = ReadDuration(flags, allowDivision13: true);
            var effect = new NoteEffect();
            if ((flags & 0x02) != 0) ReadChordGp5(track.StringCount, beat);
            if ((flags & 0x04) != 0) ReadText(beat);
            if ((flags & 0x08) != 0) ReadBeatEffects(beat, effect);
            if ((flags & 0x10) != 0) ReadMixChange(tempo);
            int stringFlags = ReadUnsignedByte();
            for (int i = 6; i >= 0; i--)
            {
                if ((stringFlags & (1 << i)) != 0 && (6 - i) < track.StringCount)
                {
                    var str = track.GetString((6 - i) + 1)!;
                    voice.AddNote(ReadNote(str, track, effect.Clone()));
                }
                else if ((stringFlags & (1 << i)) != 0)
                {
                    // A note flagged on a string the track does not
                    // have: its bytes are still in the stream and must
                    // be consumed, or every following beat desyncs.
                    // Read against a dummy string,
                    // discard the note, count the drop.
                    var dummy = new TrackString { Number = (6 - i) + 1, Value = 0 };
                    ReadNote(dummy, track, effect.Clone());
                    Report.NoteDropped(track.Name);
                }
            }
            voice.Duration.CopyFrom(duration);
            Skip(1);
            int read = ReadSByte();
            if ((read & 0x08) != 0) Skip(1);
            return !voice.IsEmpty ? duration.GetTime() : 0;
        }

        private Note ReadNote(TrackString @string, Track track, NoteEffect effect)
        {
            int flags = ReadUnsignedByte();
            var note = new Note { String = @string.Number, Effect = effect };
            effect.AccentuatedNote = (flags & 0x40) != 0;
            effect.HeavyAccentuatedNote = (flags & 0x02) != 0;
            effect.GhostNote = (flags & 0x04) != 0;
            if ((flags & 0x20) != 0)
            {
                int noteType = ReadUnsignedByte();
                note.TiedNote = noteType == 0x02;
                effect.DeadNote = noteType == 0x03;
            }
            if ((flags & 0x10) != 0) note.Velocity = GpVelocity(ReadSByte());
            if ((flags & 0x20) != 0)
            {
                int fret = ReadSByte();
                int value = note.TiedNote ? GetTiedNoteValue(@string.Number, track, bothVoices: true) : fret;
                note.Value = ReadFretValue(value);
            }
            if ((flags & 0x80) != 0) Skip(2);
            if ((flags & 0x01) != 0) Skip(8);
            Skip(1);
            if ((flags & 0x08) != 0) ReadNoteEffects(effect, note.Value);
            return note;
        }

        private void ReadNoteEffects(NoteEffect effect, int noteFret)
        {
            int flags1 = ReadUnsignedByte();
            int flags2 = ReadUnsignedByte();
            if ((flags1 & 0x01) != 0) ReadBend(effect);
            if ((flags1 & 0x10) != 0) ReadGraceGp5(effect);
            if ((flags2 & 0x04) != 0) ReadTremoloPicking(effect);
            if ((flags2 & 0x08) != 0)
            {
                effect.Slide = true;
                ReadSByte();
            }
            if ((flags2 & 0x10) != 0) ReadArtificialHarmonic(effect, noteFret);
            if ((flags2 & 0x20) != 0) ReadTrill(effect);
            // Flags are applied AFTER the object effects in GP5 (unlike GP4),
            // so the setters' mutual-exclusion rules resolve the same way.
            effect.Hammer = (flags1 & 0x02) != 0;
            effect.LetRing = (flags1 & 0x08) != 0;
            effect.Vibrato = (flags2 & 0x40) != 0 || effect.Vibrato;
            effect.PalmMute = (flags2 & 0x02) != 0;
            effect.Staccato = (flags2 & 0x01) != 0;
        }

        private void ReadArtificialHarmonic(NoteEffect effect, int noteFret)
        {
            int type = ReadSByte();
            var harmonic = new EffectHarmonic { Data = 0 };
            if (type == 1)
            {
                harmonic.Type = EffectHarmonic.TypeNatural;
                effect.Harmonic = harmonic;
            }
            else if (type == 2)
            {
                Skip(3); // note, accidental, octave
                harmonic.Type = EffectHarmonic.TypeArtificial;
                effect.Harmonic = harmonic;
            }
            else if (type == 3)
            {
                harmonic.Type = EffectHarmonic.TypeTapped;
                int rightHandFret = ReadSByte();
                for (int i = 0; i < EffectHarmonic.NaturalFrequencies.Length; i++)
                    if (rightHandFret - noteFret == EffectHarmonic.NaturalFrequencies[i][0])
                        harmonic.Data = i;
                effect.Harmonic = harmonic;
            }
            else if (type == 4)
            {
                harmonic.Type = EffectHarmonic.TypePinch;
                effect.Harmonic = harmonic;
            }
            else if (type == 5)
            {
                harmonic.Type = EffectHarmonic.TypeSemi;
                effect.Harmonic = harmonic;
            }
        }

        private void ReadBeatEffects(Beat beat, NoteEffect effect)
        {
            int flags1 = ReadUnsignedByte();
            int flags2 = ReadUnsignedByte();
            effect.FadeIn = (flags1 & 0x10) != 0;
            effect.Vibrato = (flags1 & 0x02) != 0;
            if ((flags1 & 0x20) != 0)
            {
                int type = ReadUnsignedByte();
                effect.Tapping = type == 1;
                effect.Slapping = type == 2;
                effect.Popping = type == 3;
            }
            if ((flags2 & 0x04) != 0) ReadTremoloBarMulti(effect);
            if ((flags1 & 0x40) != 0)
            {
                int strokeUp = ReadSByte();
                int strokeDown = ReadSByte();
                if (strokeUp > 0)
                {
                    beat.Stroke.Direction = Stroke.Up;
                    beat.Stroke.Value = ToStrokeValue(strokeUp);
                }
                else if (strokeDown > 0)
                {
                    beat.Stroke.Direction = Stroke.Down;
                    beat.Stroke.Value = ToStrokeValue(strokeDown);
                }
            }
            if ((flags2 & 0x02) != 0)
            {
                int direction = ReadSByte();
                if ((direction & 0x01) != 0) beat.PickStroke.Direction = PickStroke.Up;
                else if ((direction & 0x02) != 0) beat.PickStroke.Direction = PickStroke.Down;
            }
        }

        private void ReadMixChange(Tempo tempo)
        {
            int instrument = ReadSByte();
            Skip(16);
            int volume = ReadSByte();
            int pan = ReadSByte();
            int chorus = ReadSByte();
            int reverb = ReadSByte();
            int phaser = ReadSByte();
            int tremolo = ReadSByte();
            ReadStringByteSizeOfInteger(); // tempo name, discarded
            int tempoValue = ReadInt();
            if (volume >= 0) ReadSByte();
            if (pan >= 0) ReadSByte();
            if (chorus >= 0) ReadSByte();
            if (reverb >= 0) ReadSByte();
            if (phaser >= 0) ReadSByte();
            if (tremolo >= 0) ReadSByte();
            if (tempoValue >= 0)
            {
                tempo.SetQuarterValue(tempoValue);
                Skip(1);
                if (VersionCode > 0) Skip(1);
            }
            ReadSByte();
            Skip(1);
            if (VersionCode > 0)
            {
                ReadStringByteSizeOfInteger();
                ReadStringByteSizeOfInteger();
            }
            NoteMixChange(instrument, volume, pan, chorus, reverb, phaser, tremolo);
        }
    }
}
