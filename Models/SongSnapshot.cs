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

// KordTab Editor — flat song snapshots for the undo manager.
//
// A snapshot is the whole song flattened to one byte array by a
// hand-rolled binary writer (and rebuilt by the matching reader).
// It exists because the undo manager's mementos used to be deep
// Song.Clone() graphs: on a Metropolis-class song (20 tracks, 1,990
// headers, ~317k beats) one clone allocates ~310 MB and takes
// seconds, which made every edit — even a no-op — cost seconds.
// Flattening the same graph writes a few
// tens of MB of primitives in one pass over a single growable buffer
// (no per-node allocation, no per-field stream calls), and equality
// of two snapshots is an exact byte comparison, so no-op detection
// needs no structural walk at all.
//
// Field coverage mirrors the model Clone() methods member for
// member — Clone() is the ground truth for "state a memento must
// preserve" — plus the members a snapshot round-trip must also
// carry exactly (bend/tremolo point lists, grace/trill detail,
// chord fret arrays, lyrics, markers and colours, channel
// parameters, Voice's empty flag, Beat's precise start, per-note
// velocities). Round-tripping a snapshot must give a song
// equal to the original (StructuralCompare.SongsEqual), which is
// what keeps this list honest.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace KordTab.Models;

/// <summary>An immutable flat snapshot of a <see cref="Song"/>: the
/// byte form produced by <see cref="Capture"/>, restorable with
/// <see cref="RestoreInto"/>. Snapshots are values: two snapshots of
/// equal songs are byte-equal.</summary>
public sealed class SongSnapshot
{
    private const int FormatVersion = 1;

    private readonly byte[] _data;

    private SongSnapshot(byte[] data) => _data = data;

    /// <summary>Size of the snapshot in bytes.</summary>
    public int Length => _data.Length;

    /// <summary>Exact content equality with another snapshot
    /// (span comparison — memcmp-fast, no structural walk).</summary>
    public bool ContentEquals(SongSnapshot? other)
        => other != null && _data.AsSpan().SequenceEqual(other._data);

    // --- Capture -----------------------------------------------------

    /// <summary>Flattens <paramref name="song"/> into a snapshot.</summary>
    public static SongSnapshot Capture(Song song)
    {
        ArgumentNullException.ThrowIfNull(song);
        // Rough capacity estimate (headers + tracks × measures × a
        // per-measure allowance) so the buffer rarely regrows; growth
        // is by doubling when it does.
        long estimate = 4096L + song.MeasureHeaders.Count * 64L
            + (long)song.Tracks.Count * Math.Max(1, song.MeasureHeaders.Count) * 768L;
        var w = new Writer((int)Math.Min(estimate, 1 << 26));
        w.WriteInt32(FormatVersion);
        WriteSong(w, song);
        return new SongSnapshot(w.ToArray());
    }

    private static void WriteSong(Writer w, Song song)
    {
        w.WriteString(song.Name);
        w.WriteString(song.Artist);
        w.WriteString(song.Album);
        w.WriteString(song.Author);
        w.WriteString(song.Date);
        w.WriteString(song.Copyright);
        w.WriteString(song.Writer);
        w.WriteString(song.Transcriber);
        w.WriteString(song.Comments);

        w.WriteInt32(song.Channels.Count);
        foreach (var c in song.Channels)
        {
            w.WriteInt32(c.ChannelId);
            w.WriteInt16(c.Bank);
            w.WriteInt16(c.Program);
            w.WriteInt16(c.Volume);
            w.WriteInt16(c.Balance);
            w.WriteInt16(c.Chorus);
            w.WriteInt16(c.Reverb);
            w.WriteInt16(c.Phaser);
            w.WriteInt16(c.Tremolo);
            w.WriteString(c.Name);
            w.WriteInt32(c.Parameters.Count);
            foreach (var p in c.Parameters)
            {
                w.WriteString(p.Key);
                w.WriteString(p.Value);
            }
        }

        w.WriteInt32(song.MeasureHeaders.Count);
        foreach (var h in song.MeasureHeaders)
        {
            w.WriteInt32(h.Number);
            w.WriteInt64(h.Start);
            w.WriteInt32(h.TimeSignature.Numerator);
            WriteDuration(w, h.TimeSignature.Denominator);
            w.WriteInt32(h.Tempo.RawValue);
            w.WriteInt32(h.Tempo.Base);
            w.WriteBool(h.Tempo.Dotted);
            w.WriteBool(h.RepeatOpen);
            w.WriteInt32(h.RepeatClose);
            w.WriteInt32(h.RepeatAlternative);
            w.WriteInt32(h.TripletFeel);
            w.WriteBool(h.LineBreak);
            w.WriteBool(h.Marker != null);
            if (h.Marker != null)
            {
                w.WriteInt32(h.Marker.Measure);
                w.WriteString(h.Marker.Title);
                w.WriteInt32(h.Marker.Color.R);
                w.WriteInt32(h.Marker.Color.G);
                w.WriteInt32(h.Marker.Color.B);
            }
        }

        w.WriteInt32(song.Tracks.Count);
        foreach (var t in song.Tracks)
        {
            w.WriteInt32(t.Number);
            w.WriteInt32(t.Offset);
            w.WriteBool(t.NotationTranspose.HasValue);
            if (t.NotationTranspose.HasValue) w.WriteInt32(t.NotationTranspose.Value);
            w.WriteInt32(t.ChannelId);
            w.WriteBool(t.Solo);
            w.WriteBool(t.Mute);
            w.WriteString(t.Name);
            w.WriteInt32(t.Color.R);
            w.WriteInt32(t.Color.G);
            w.WriteInt32(t.Color.B);
            w.WriteInt32(t.Lyrics.From);
            w.WriteString(t.Lyrics.Lyrics);
            w.WriteInt32(t.MaxFret);
            w.WriteInt32(t.Strings.Count);
            foreach (var s in t.Strings)
            {
                w.WriteInt32(s.Number);
                w.WriteInt32(s.Value);
            }
            w.WriteInt32(t.Measures.Count);
            foreach (var m in t.Measures)
            {
                w.WriteInt32(m.Clef);
                w.WriteInt32(m.KeySignature);
                w.WriteInt32(m.Beats.Count);
                foreach (var b in m.Beats)
                    WriteBeat(w, b);
            }
        }
    }

    private static void WriteDuration(Writer w, Duration d)
    {
        w.WriteInt32(d.Value);
        w.WriteBool(d.Dotted);
        w.WriteBool(d.DoubleDotted);
        w.WriteInt32(d.Division.Enters);
        w.WriteInt32(d.Division.Times);
    }

    private static void WriteBeat(Writer w, Beat b)
    {
        w.WriteInt64(b.Start);
        w.WriteBool(b.PreciseStart.HasValue);
        if (b.PreciseStart.HasValue) w.WriteInt64(b.PreciseStart.Value);
        w.WriteInt32(b.Velocity);
        w.WriteInt32(b.Stroke.Direction);
        w.WriteInt32(b.Stroke.Value);
        w.WriteInt32(b.PickStroke.Direction);
        w.WriteBool(b.Chord != null);
        if (b.Chord != null)
        {
            w.WriteInt32(b.Chord.FirstFret);
            w.WriteString(b.Chord.Name);
            w.WriteInt32(b.Chord.Strings.Length);
            foreach (var f in b.Chord.Strings) w.WriteInt32(f);
        }
        w.WriteBool(b.Text != null);
        if (b.Text != null) w.WriteString(b.Text.Value);
        foreach (var v in b.Voices)
        {
            w.WriteInt32(v.Index);
            w.WriteInt32(v.Direction);
            w.WriteBool(v.IsEmpty);
            WriteDuration(w, v.Duration);
            w.WriteInt32(v.Notes.Count);
            foreach (var n in v.Notes)
                WriteNote(w, n);
        }
    }

    private static void WriteNote(Writer w, Note n)
    {
        w.WriteInt32(n.Value);
        w.WriteInt32(n.Velocity);
        w.WriteInt32(n.String);
        w.WriteBool(n.TiedNote);
        w.WriteBool(n.AltEnharmonic);
        var e = n.Effect;
        w.WriteBool(e.Vibrato);
        w.WriteBool(e.DeadNote);
        w.WriteBool(e.Slide);
        w.WriteBool(e.Hammer);
        w.WriteBool(e.GhostNote);
        w.WriteBool(e.AccentuatedNote);
        w.WriteBool(e.HeavyAccentuatedNote);
        w.WriteBool(e.PalmMute);
        w.WriteBool(e.LetRing);
        w.WriteBool(e.Staccato);
        w.WriteBool(e.Tapping);
        w.WriteBool(e.Slapping);
        w.WriteBool(e.Popping);
        w.WriteBool(e.FadeIn);
        WritePoints(w, e.Bend?.Points);
        WritePoints(w, e.TremoloBar?.Points);
        w.WriteBool(e.Harmonic != null);
        if (e.Harmonic != null)
        {
            w.WriteInt32(e.Harmonic.Type);
            w.WriteInt32(e.Harmonic.Data);
        }
        w.WriteBool(e.Grace != null);
        if (e.Grace != null)
        {
            w.WriteInt32(e.Grace.Fret);
            w.WriteInt32(e.Grace.Duration);
            w.WriteInt32(e.Grace.Dynamic);
            w.WriteInt32(e.Grace.Transition);
            w.WriteBool(e.Grace.OnBeat);
            w.WriteBool(e.Grace.Dead);
        }
        w.WriteBool(e.Trill != null);
        if (e.Trill != null)
        {
            w.WriteInt32(e.Trill.Fret);
            WriteDuration(w, e.Trill.Duration);
        }
        w.WriteBool(e.TremoloPicking != null);
        if (e.TremoloPicking != null)
            WriteDuration(w, e.TremoloPicking.Duration);
    }

    private static void WritePoints(Writer w, List<EffectPoint>? points)
    {
        w.WriteBool(points != null);
        if (points == null) return;
        w.WriteInt32(points.Count);
        foreach (var p in points)
        {
            w.WriteInt32(p.Position);
            w.WriteInt32(p.Value);
        }
    }

    // --- Restore -----------------------------------------------------

    /// <summary>Rebuilds the snapshot's song graph and adopts it into
    /// <paramref name="target"/>, keeping the target instance's
    /// identity (the same contract as <see cref="Song.RestoreFrom"/>:
    /// headers are restored before tracks, because each measure
    /// rebinds to the restored song's headers by index).</summary>
    public void RestoreInto(Song target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var fresh = BuildSong();
        target.Name = fresh.Name;
        target.Artist = fresh.Artist;
        target.Album = fresh.Album;
        target.Author = fresh.Author;
        target.Date = fresh.Date;
        target.Copyright = fresh.Copyright;
        target.Writer = fresh.Writer;
        target.Transcriber = fresh.Transcriber;
        target.Comments = fresh.Comments;
        target.Channels.Clear();
        foreach (var c in fresh.Channels) target.AddChannel(c);
        target.MeasureHeaders.Clear();
        foreach (var h in fresh.MeasureHeaders) target.AddMeasureHeader(h);
        target.Tracks.Clear();
        foreach (var t in fresh.Tracks) target.AddTrack(t);
    }

    /// <summary>Builds a standalone Song from the snapshot bytes
    /// (used by <see cref="RestoreInto"/>; also handy for tests).</summary>
    public Song BuildSong()
    {
        var r = new Reader(_data);
        int version = r.ReadInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported song snapshot version {version}.");
        return ReadSong(r);
    }

    private static Song ReadSong(Reader r)
    {
        var song = new Song
        {
            Name = r.ReadString(),
            Artist = r.ReadString(),
            Album = r.ReadString(),
            Author = r.ReadString(),
            Date = r.ReadString(),
            Copyright = r.ReadString(),
            Writer = r.ReadString(),
            Transcriber = r.ReadString(),
            Comments = r.ReadString(),
        };

        int channelCount = r.ReadInt32();
        for (int i = 0; i < channelCount; i++)
        {
            var channel = new Channel
            {
                ChannelId = r.ReadInt32(),
                Bank = r.ReadInt16(),
                Program = r.ReadInt16(),
                Volume = r.ReadInt16(),
                Balance = r.ReadInt16(),
                Chorus = r.ReadInt16(),
                Reverb = r.ReadInt16(),
                Phaser = r.ReadInt16(),
                Tremolo = r.ReadInt16(),
                Name = r.ReadString(),
            };
            int paramCount = r.ReadInt32();
            for (int j = 0; j < paramCount; j++)
                channel.Parameters.Add(new ChannelParameter { Key = r.ReadString(), Value = r.ReadString() });
            song.AddChannel(channel);
        }

        int headerCount = r.ReadInt32();
        for (int i = 0; i < headerCount; i++)
        {
            var header = new MeasureHeader { Number = r.ReadInt32() };
            header.SetStart(r.ReadInt64());
            header.TimeSignature = new TimeSignature
            {
                Numerator = r.ReadInt32(),
                Denominator = ReadDuration(r),
            };
            int tempoRaw = r.ReadInt32();
            int tempoBase = r.ReadInt32();
            bool tempoDotted = r.ReadBool();
            header.Tempo.SetValueBase(tempoRaw, tempoBase, tempoDotted);
            header.RepeatOpen = r.ReadBool();
            header.RepeatClose = r.ReadInt32();
            header.RepeatAlternative = r.ReadInt32();
            header.TripletFeel = r.ReadInt32();
            header.LineBreak = r.ReadBool();
            if (r.ReadBool())
            {
                header.Marker = new Marker
                {
                    Measure = r.ReadInt32(),
                    Title = r.ReadString(),
                    Color = new RgbColor(r.ReadInt32(), r.ReadInt32(), r.ReadInt32()),
                };
            }
            song.AddMeasureHeader(header);
        }

        int trackCount = r.ReadInt32();
        for (int i = 0; i < trackCount; i++)
        {
            var track = new Track();
            // Number is assigned by AddTrack below from position, the
            // same convention Song.RestoreFrom relies on; the stored
            // value is read only to keep the stream aligned.
            _ = r.ReadInt32();
            track.Offset = r.ReadInt32();
            track.NotationTranspose = r.ReadBool() ? r.ReadInt32() : null;
            track.ChannelId = r.ReadInt32();
            track.Solo = r.ReadBool();
            track.Mute = r.ReadBool();
            track.Name = r.ReadString();
            track.Color = new RgbColor(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            track.Lyrics = new Lyric { From = r.ReadInt32(), Lyrics = r.ReadString() };
            track.MaxFret = r.ReadInt32();
            int stringCount = r.ReadInt32();
            for (int j = 0; j < stringCount; j++)
                track.Strings.Add(new TrackString { Number = r.ReadInt32(), Value = r.ReadInt32() });
            song.AddTrack(track);

            int measureCount = r.ReadInt32();
            for (int m = 0; m < measureCount; m++)
            {
                // Measures rebind to the song's headers by index, like
                // Track.Clone; a measure beyond the header list (a
                // state the app never builds) gets a default header.
                var header = m < song.MeasureHeaders.Count ? song.MeasureHeaders[m] : new MeasureHeader();
                var measure = new Measure(header)
                {
                    Clef = r.ReadInt32(),
                    KeySignature = r.ReadInt32(),
                };
                track.AddMeasure(measure);
                int beatCount = r.ReadInt32();
                for (int b = 0; b < beatCount; b++)
                    measure.AddBeat(ReadBeat(r));
            }
        }
        return song;
    }

    private static Duration ReadDuration(Reader r)
    {
        var d = new Duration
        {
            Value = r.ReadInt32(),
            Dotted = r.ReadBool(),
            DoubleDotted = r.ReadBool(),
        };
        int enters = r.ReadInt32();
        int times = r.ReadInt32();
        d.Division = new DivisionType(enters, times);
        return d;
    }

    private static Beat ReadBeat(Reader r)
    {
        var beat = new Beat();
        long start = r.ReadInt64();
        bool hasPrecise = r.ReadBool();
        long precise = hasPrecise ? r.ReadInt64() : 0;
        if (hasPrecise) beat.SetPreciseStart(precise);
        else beat.SetStart(start);
        beat.Velocity = r.ReadInt32();
        beat.Stroke = new Stroke { Direction = r.ReadInt32(), Value = r.ReadInt32() };
        beat.PickStroke = new PickStroke { Direction = r.ReadInt32() };
        if (r.ReadBool())
        {
            int firstFret = r.ReadInt32();
            string name = r.ReadString();
            int len = r.ReadInt32();
            var chord = new Chord(len) { FirstFret = firstFret, Name = name };
            for (int i = 0; i < len; i++) chord.Strings[i] = r.ReadInt32();
            chord.Beat = beat;
            beat.Chord = chord;
        }
        if (r.ReadBool())
        {
            var text = new BeatText { Value = r.ReadString() };
            text.Beat = beat;
            beat.Text = text;
        }
        for (int vi = 0; vi < Beat.MaxVoices; vi++)
        {
            var voice = beat.Voices[vi];
            voice.Index = r.ReadInt32();
            voice.Direction = r.ReadInt32();
            bool empty = r.ReadBool();
            voice.Duration = ReadDuration(r);
            int noteCount = r.ReadInt32();
            for (int n = 0; n < noteCount; n++)
            {
                var note = ReadNote(r);
                note.Voice = voice;
                voice.Notes.Add(note);
            }
            // The empty flag goes on last, via the flag-only setter:
            // AddNote / the Empty property would clear or be cleared
            // by the note list (mirrors the .tg reader's order).
            voice.SetEmptyFlag(empty);
        }
        return beat;
    }

    private static Note ReadNote(Reader r)
    {
        var note = new Note
        {
            Value = r.ReadInt32(),
            Velocity = r.ReadInt32(),
            String = r.ReadInt32(),
            TiedNote = r.ReadBool(),
            AltEnharmonic = r.ReadBool(),
        };
        // Same assignment order as NoteEffect.Clone(): plain flags
        // first, then the object effects, whose setters clear
        // conflicting state — an order proven to reproduce every
        // reachable effect combination.
        var e = note.Effect;
        e.Vibrato = r.ReadBool();
        e.DeadNote = r.ReadBool();
        e.Slide = r.ReadBool();
        e.Hammer = r.ReadBool();
        e.GhostNote = r.ReadBool();
        e.AccentuatedNote = r.ReadBool();
        e.HeavyAccentuatedNote = r.ReadBool();
        e.PalmMute = r.ReadBool();
        e.LetRing = r.ReadBool();
        e.Staccato = r.ReadBool();
        e.Tapping = r.ReadBool();
        e.Slapping = r.ReadBool();
        e.Popping = r.ReadBool();
        e.FadeIn = r.ReadBool();
        var bendPoints = ReadPoints(r);
        if (bendPoints != null)
        {
            var bend = new EffectBend();
            bend.Points.AddRange(bendPoints);
            e.Bend = bend;
        }
        var barPoints = ReadPoints(r);
        if (barPoints != null)
        {
            var bar = new EffectTremoloBar();
            bar.Points.AddRange(barPoints);
            e.TremoloBar = bar;
        }
        if (r.ReadBool())
            e.Harmonic = new EffectHarmonic { Type = r.ReadInt32(), Data = r.ReadInt32() };
        if (r.ReadBool())
        {
            e.Grace = new EffectGrace
            {
                Fret = r.ReadInt32(),
                Duration = r.ReadInt32(),
                Dynamic = r.ReadInt32(),
                Transition = r.ReadInt32(),
                OnBeat = r.ReadBool(),
                Dead = r.ReadBool(),
            };
        }
        if (r.ReadBool())
            e.Trill = new EffectTrill { Fret = r.ReadInt32(), Duration = ReadDuration(r) };
        if (r.ReadBool())
            e.TremoloPicking = new EffectTremoloPicking { Duration = ReadDuration(r) };
        return note;
    }

    private static List<EffectPoint>? ReadPoints(Reader r)
    {
        if (!r.ReadBool()) return null;
        int count = r.ReadInt32();
        var points = new List<EffectPoint>(count);
        for (int i = 0; i < count; i++)
            points.Add(new EffectPoint(r.ReadInt32(), r.ReadInt32()));
        return points;
    }

    // --- Buffer primitives -------------------------------------------
    //
    // One growable byte[] per capture; every write is a span write at
    // the cursor (BinaryPrimitives for fixed-size values, a length
    // prefix + UTF-8 bytes for strings). No stream, no per-call
    // encoding buffers: the writer's cost is the traversal itself.

    private sealed class Writer
    {
        private byte[] _buf;
        private int _pos;

        public Writer(int capacity) => _buf = new byte[Math.Max(1024, capacity)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Ensure(int count)
        {
            if (_pos + count <= _buf.Length) return;
            int next = Math.Max(_buf.Length * 2, _pos + count);
            Array.Resize(ref _buf, next);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteBool(bool value)
        {
            Ensure(1);
            _buf[_pos++] = value ? (byte)1 : (byte)0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInt16(short value)
        {
            Ensure(2);
            BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(_pos), value);
            _pos += 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInt32(int value)
        {
            Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos), value);
            _pos += 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInt64(long value)
        {
            Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_pos), value);
            _pos += 8;
        }

        public void WriteString(string? value)
        {
            WriteBool(value != null);
            if (value == null) return;
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt32(byteCount);
            Ensure(byteCount);
            Encoding.UTF8.GetBytes(value, _buf.AsSpan(_pos));
            _pos += byteCount;
        }

        public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();
    }

    private sealed class Reader
    {
        private readonly byte[] _buf;
        private int _pos;

        public Reader(byte[] buf) => _buf = buf;

        public bool ReadBool() => _buf[_pos++] != 0;

        public short ReadInt16()
        {
            short v = BinaryPrimitives.ReadInt16LittleEndian(_buf.AsSpan(_pos));
            _pos += 2;
            return v;
        }

        public int ReadInt32()
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(_buf.AsSpan(_pos));
            _pos += 4;
            return v;
        }

        public long ReadInt64()
        {
            long v = BinaryPrimitives.ReadInt64LittleEndian(_buf.AsSpan(_pos));
            _pos += 8;
            return v;
        }

        public string ReadString()
        {
            if (!ReadBool()) return "";
            int byteCount = ReadInt32();
            string value = Encoding.UTF8.GetString(_buf, _pos, byteCount);
            _pos += byteCount;
            return value;
        }
    }
}
