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

// KordTab Editor — native .tg file format.
//
// Current format (version 2.0): a ZIP archive containing version.txt
// (the format-version marker, no trailing newline) and content.xml.
// This file also contains the legacy binary .tg v1.5 reader.
// Always writes 2.0; never writes old formats.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>Native .tg format (version 2.0), ext tg.
/// Reads 2.0 (ZIP/XML) and legacy 1.5 (binary); always writes 2.0.</summary>
public class KtFileFormat : ITabFileFormat
{
    public const string VersionPrefix = "TuxGuitar_file_format";
    public const string FileFormatVersion = "2.0.0"; // file-format version (app is 2.0.1)

    /// <summary>The drop report of the most recent .tg read (see
    /// <see cref="ImportDropReport"/>), or null when the last read
    /// failed or none has run. The 2.0 XML reader counts notes in
    /// voices beyond the model's two per beat — content the format
    /// can store but the editor cannot hold — instead of dropping
    /// them silently. The legacy 1.5 layout
    /// stores exactly two voices per beat, so its report is always
    /// empty. Reset at the start of every read.</summary>
    public static ImportDropReport? LastReport { get; internal set; }

    public string Name => "TuxGuitar 2.0";
    public string[] Extensions => new[] { "tg" };

    public Song Read(Stream input)
    {
        LastReport = null;
        var stream = EnsureSeekable(input);
        long start = stream.Position;
        Span<byte> magic = stackalloc byte[2];
        int read = stream.Read(magic);
        stream.Position = start;
        if (read == 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K')
        {
            var song = KtSongReader.Read(stream, out var report);
            LastReport = report;
            return song;
        }
        var legacy = LegacySongReader.TryDetect(stream);
        if (legacy)
        {
            var song = LegacySongReader.Read(stream);
            LastReport = new ImportDropReport();
            return song;
        }
        throw new FileFormatException("Not a .tg file: neither a version 2.0 archive nor a legacy 1.5 file.");
    }

    public void Write(Song song, Stream output) => KtSongWriter.Write(song, output);

    /// <summary>Returns "tg" iff the stream is a .tg file (2.0 or legacy 1.5).</summary>
    public static string? Detect(Stream input)
    {
        try
        {
            var stream = EnsureSeekable(input);
            long start = stream.Position;
            Span<byte> magic = stackalloc byte[2];
            int read = stream.Read(magic);
            stream.Position = start;
            if (read == 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K')
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                var versionEntry = archive.GetEntry("version.txt");
                if (versionEntry == null) return null;
                using var reader = new StreamReader(versionEntry.Open(), Encoding.ASCII);
                string version = reader.ReadToEnd().Trim();
                stream.Position = start;
                return version.StartsWith(VersionPrefix + " ", StringComparison.Ordinal) ? "tg" : null;
            }
            bool legacy = LegacySongReader.TryDetect(stream);
            stream.Position = start;
            return legacy ? "tg" : null;
        }
        catch
        {
            return null;
        }
    }

    internal static Stream EnsureSeekable(Stream input)
    {
        if (input.CanSeek) return input;
        var copy = new MemoryStream();
        input.CopyTo(copy);
        copy.Position = 0;
        return copy;
    }
}

/// <summary>.tg 2.0 reader: ZIP + XML.</summary>
public static class KtSongReader
{
    public static Song Read(Stream input, out ImportDropReport report)
    {
        report = new ImportDropReport();
        try
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            var versionEntry = archive.GetEntry("version.txt")
                ?? throw new FileFormatException("Missing version.txt in .tg archive.");
            string versionLine;
            using (var reader = new StreamReader(versionEntry.Open(), Encoding.ASCII))
                versionLine = reader.ReadToEnd().Trim();
            var parts = versionLine.Split(' ');
            if (parts.Length != 2 || parts[0] != KtFileFormat.VersionPrefix)
                throw new FileFormatException("Bad version.txt in .tg archive: '" + versionLine + "'.");
            var versionParts = parts[1].Split('.');
            if (versionParts.Length < 2 || !int.TryParse(versionParts[0], out int major))
                throw new FileFormatException("Bad file-format version in .tg archive: '" + parts[1] + "'.");
            if (major < 2) throw new FileFormatException("Old .tg format (major < 2) is handled by the legacy reader.");
            if (major > 2) throw new FileFormatException("Unsupported newer .tg major version: " + parts[1] + ".");
            // Minor > 0 is accepted (forward-compatible minor bump); no flag is surfaced in v1.

            var contentEntry = archive.GetEntry("content.xml")
                ?? throw new FileFormatException("Missing content.xml in .tg archive.");
            XDocument doc;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true };
            using (var xmlReader = XmlReader.Create(contentEntry.Open(), settings))
                doc = XDocument.Load(xmlReader);
            return ReadDocument(doc, report);
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read .tg file: " + ex.Message, ex); }
    }

    internal static Song ReadDocument(XDocument doc, ImportDropReport report)
    {
        var root = doc.Root ?? throw new FileFormatException("Empty .tg content.xml.");
        if (root.Name != "TuxGuitarFile")
            throw new FileFormatException("Bad .tg root element: " + root.Name + ".");
        var songElement = root.Element("TGSong") ?? throw new FileFormatException("Missing <TGSong> in .tg file.");
        return ReadSong(songElement, report);
    }

    private static Song ReadSong(XElement songElement, ImportDropReport report)
    {
        var song = new Song();
        // 9 metadata elements in fixed order.
        song.Name = RequiredText(songElement, "name");
        song.Artist = RequiredText(songElement, "artist");
        song.Album = RequiredText(songElement, "album");
        song.Author = RequiredText(songElement, "author");
        song.Date = RequiredText(songElement, "date");
        song.Copyright = RequiredText(songElement, "copyright");
        song.Writer = RequiredText(songElement, "writer");
        song.Transcriber = RequiredText(songElement, "transcriber");
        song.Comments = RequiredText(songElement, "comments");

        foreach (var channelElement in songElement.Elements("TGChannel"))
            song.AddChannel(ReadChannel(channelElement));

        var headers = songElement.Elements("TGMeasureHeader").ToList();
        long start = Duration.QuarterTime;
        var timeSignature = new TimeSignature();
        var tempo = new Tempo();
        for (int i = 0; i < headers.Count; i++)
        {
            var header = ReadHeader(headers[i], i + 1, timeSignature, tempo);
            header.SetStart(start);
            start += header.GetLength();
            song.AddMeasureHeader(header);
        }

        foreach (var trackElement in songElement.Elements("TGTrack"))
        {
            var track = ReadTrack(trackElement, song, report);
            song.AddTrack(track);
        }
        // Defence in depth: a .tg whose first beat does not sit at the
        // origin (written before the MIDI importer normalised song
        // starts, or by another tool) is normalised on load instead of
        // being rejected.
        SongManager.NormalizeSongStart(song);
        SongManager.OrderBeats(song);
        report.Complete(song.Tracks.Select(t => t.Name));
        return song;
    }

    private static string RequiredText(XElement parent, string name)
    {
        var el = parent.Element(name) ?? throw new FileFormatException("Missing <" + name + "> in .tg file.");
        return el.Value;
    }

    private static Channel ReadChannel(XElement el)
    {
        var channel = new Channel
        {
            ChannelId = int.Parse(RequiredText(el, "id")),
            Bank = short.Parse(RequiredText(el, "bank")),
            Program = short.Parse(RequiredText(el, "program")),
            Volume = short.Parse(RequiredText(el, "volume")),
            Balance = short.Parse(RequiredText(el, "balance")),
            Chorus = short.Parse(RequiredText(el, "chorus")),
            Reverb = short.Parse(RequiredText(el, "reverb")),
            Phaser = short.Parse(RequiredText(el, "phaser")),
            Tremolo = short.Parse(RequiredText(el, "tremolo")),
            Name = RequiredText(el, "name"),
        };
        foreach (var p in el.Elements("TGChannelParameter"))
            channel.Parameters.Add(new ChannelParameter
            {
                Key = (string?)p.Attribute("key") ?? "",
                Value = (string?)p.Attribute("value") ?? "",
            });
        return channel;
    }

    private static MeasureHeader ReadHeader(XElement el, int number, TimeSignature stickyTimeSig, Tempo stickyTempo)
    {
        var header = new MeasureHeader { Number = number };
        var ts = el.Element("timeSignature");
        if (ts != null)
        {
            stickyTimeSig.Numerator = int.Parse((string?)ts.Attribute("numerator") ?? "4");
            stickyTimeSig.Denominator.Value = int.Parse((string?)ts.Attribute("denominator") ?? "4");
        }
        header.TimeSignature.CopyFrom(stickyTimeSig);
        var tempoEl = el.Element("tempo");
        if (tempoEl != null)
        {
            int raw = int.Parse(tempoEl.Value);
            int @base = int.Parse((string?)tempoEl.Attribute("base") ?? Duration.Quarter.ToString());
            bool dotted = (string?)tempoEl.Attribute("dotted") == "true";
            stickyTempo.SetValueBase(raw, @base, dotted);
        }
        header.Tempo.CopyFrom(stickyTempo);
        header.RepeatOpen = el.Element("repeatOpen") != null;
        var close = el.Element("repeatClose");
        if (close != null) header.RepeatClose = int.Parse(close.Value);
        var alt = el.Element("repeatAlternative");
        if (alt != null)
        {
            int mask = 0;
            foreach (var a in alt.Elements("alternative"))
                mask |= 1 << (int.Parse(a.Value) - 1);
            header.RepeatAlternative = mask;
        }
        var marker = el.Element("marker");
        if (marker != null)
        {
            header.Marker = new Marker
            {
                Measure = number,
                Title = marker.Value,
                Color = new RgbColor(
                    int.Parse((string?)marker.Attribute("R") ?? "255"),
                    int.Parse((string?)marker.Attribute("G") ?? "0"),
                    int.Parse((string?)marker.Attribute("B") ?? "0")),
            };
        }
        var feel = el.Element("tripletFeel");
        if (feel != null)
        {
            header.TripletFeel = feel.Value switch
            {
                "eighth" => MeasureHeader.TripletFeelEighth,
                "sixteenth" => MeasureHeader.TripletFeelSixteenth,
                _ => MeasureHeader.TripletFeelNone,
            };
        }
        header.LineBreak = el.Element("lineBreak") != null;
        return header;
    }

    private static Track ReadTrack(XElement el, Song song, ImportDropReport report)
    {
        var track = new Track();
        // Strict like every neighbouring attribute: a present-but-
        // garbage value is a corrupt file, not a cue to silently
        // substitute a default.
        string? maxFretText = (string?)el.Attribute("maxFret");
        if (maxFretText != null) track.MaxFret = int.Parse(maxFretText);
        track.Name = RequiredText(el, "name");
        string? soloMute = el.Element("soloMute")?.Value;
        track.Solo = soloMute == "solo";
        track.Mute = soloMute == "mute";
        track.ChannelId = int.Parse(RequiredText(el, "channelId"));
        var offset = el.Element("offset");
        if (offset != null) track.Offset = int.Parse(offset.Value);
        var notationTranspose = el.Element("notationTranspose");
        if (notationTranspose != null) track.NotationTranspose = int.Parse(notationTranspose.Value);
        var color = el.Element("color") ?? throw new FileFormatException("Missing <color> in .tg track.");
        track.Color = new RgbColor(
            int.Parse((string?)color.Attribute("R") ?? "0"),
            int.Parse((string?)color.Attribute("G") ?? "0"),
            int.Parse((string?)color.Attribute("B") ?? "0"));
        int stringNumber = 1;
        foreach (var s in el.Elements("TGString"))
            track.Strings.Add(new TrackString { Number = stringNumber++, Value = int.Parse(s.Value) });
        var lyric = el.Element("TGLyric");
        if (lyric != null)
        {
            track.Lyrics.From = int.Parse((string?)lyric.Attribute("from") ?? "0");
            track.Lyrics.Lyrics = lyric.Value;
        }

        var measureElements = el.Elements("TGMeasure").ToList();
        if (measureElements.Count != song.MeasureHeaders.Count)
            throw new FileFormatException("Track '" + track.Name + "' has " + measureElements.Count
                + " measures but the song has " + song.MeasureHeaders.Count + " headers.");
        int clef = Measure.ClefTreble;
        int keySignature = 0;
        for (int i = 0; i < measureElements.Count; i++)
        {
            var measure = ReadMeasure(measureElements[i], song.MeasureHeaders[i], ref clef, ref keySignature, track.Name, report);
            track.AddMeasure(measure);
        }
        return track;
    }

    private static Measure ReadMeasure(XElement el, MeasureHeader header, ref int clef, ref int keySignature, string trackName, ImportDropReport report)
    {
        var measure = new Measure(header);
        var clefEl = el.Element("clef");
        if (clefEl != null)
        {
            clef = clefEl.Value switch
            {
                "treble" => Measure.ClefTreble,
                "bass" => Measure.ClefBass,
                "tenor" => Measure.ClefTenor,
                "alto" => Measure.ClefAlto,
                _ => Measure.ClefTreble,
            };
        }
        measure.Clef = clef;
        var keyEl = el.Element("keySignature");
        if (keyEl != null) keySignature = int.Parse(keyEl.Value);
        measure.KeySignature = keySignature;
        foreach (var beatEl in el.Elements("TGBeat"))
            measure.AddBeat(ReadBeat(beatEl, trackName, report));
        return measure;
    }

    private static Beat ReadBeat(XElement el, string trackName, ImportDropReport report)
    {
        var beat = new Beat();
        var preciseEl = el.Element("preciseStart") ?? throw new FileFormatException("Beat without <preciseStart> in .tg file.");
        long preciseStart = long.Parse(preciseEl.Value);
        beat.SetPreciseStart(preciseStart);
        var strokeEl = el.Element("stroke");
        if (strokeEl != null)
        {
            beat.Stroke.Direction = (string?)strokeEl.Attribute("direction") switch
            {
                "up" => Stroke.Up,
                "down" => Stroke.Down,
                _ => Stroke.None,
            };
            string? strokeValueText = (string?)strokeEl.Attribute("value");
            if (strokeValueText != null) beat.Stroke.Value = int.Parse(strokeValueText);
        }
        var pickEl = el.Element("pickStroke");
        if (pickEl != null)
        {
            beat.PickStroke.Direction = pickEl.Value switch
            {
                "up" => PickStroke.Up,
                "down" => PickStroke.Down,
                _ => PickStroke.None,
            };
        }
        var chordEl = el.Element("chord");
        if (chordEl != null)
        {
            var stringEls = chordEl.Elements("string").ToList();
            var chord = new Chord(stringEls.Count)
            {
                Name = chordEl.Element("name")?.Value ?? "",
                FirstFret = int.Parse(chordEl.Element("firstFret")?.Value ?? "0"),
                Beat = beat,
            };
            for (int i = 0; i < stringEls.Count; i++)
                chord.Strings[i] = string.IsNullOrEmpty(stringEls[i].Value) ? -1 : int.Parse(stringEls[i].Value);
            beat.Chord = chord;
        }
        var textEl = el.Element("text");
        if (textEl != null && textEl.Value.Length > 0)
            beat.Text = new BeatText { Value = textEl.Value, Beat = beat };

        var voiceEls = el.Elements("voice").ToList();
        for (int i = 0; i < voiceEls.Count; i++)
        {
            if (i < Beat.MaxVoices)
            {
                ReadVoice(voiceEls[i], beat.Voices[i]);
            }
            else
            {
                // The file stores more voices per beat than the
                // model holds: count the notes instead of dropping
                // them silently.
                int dropped = voiceEls[i].Elements("note").Count();
                if (dropped > 0) report.NotesDropped(trackName, dropped);
            }
        }
        return beat;
    }

    private static void ReadVoice(XElement el, Voice voice)
    {
        var durationEl = el.Element("duration") ?? throw new FileFormatException("Voice without <duration> in .tg file.");
        var duration = new Duration
        {
            Value = int.Parse((string?)durationEl.Attribute("value") ?? "4"),
        };
        string? dotted = (string?)durationEl.Attribute("dotted");
        duration.Dotted = dotted == "dotted";
        duration.DoubleDotted = dotted == "doubleDotted";
        var divisionEl = durationEl.Element("divisionType");
        if (divisionEl != null)
        {
            duration.Division.Enters = int.Parse((string?)divisionEl.Attribute("enters") ?? "1");
            duration.Division.Times = int.Parse((string?)divisionEl.Attribute("times") ?? "1");
        }
        LegacySongReader.ValidateDuration(duration, ".tg file");
        voice.Duration.CopyFrom(duration);
        string? direction = (string?)el.Attribute("direction");
        voice.Direction = direction switch
        {
            "up" => Voice.DirectionUp,
            "down" => Voice.DirectionDown,
            _ => Voice.DirectionNone,
        };

        int velocity = Velocities.Default; // carried forward within the voice
        foreach (var noteEl in el.Elements("note"))
            velocity = ReadNote(noteEl, voice, velocity);
        string? empty = (string?)el.Attribute("empty");
        if (empty != null)
            voice.SetEmptyFlag(bool.Parse(empty));
        else
            voice.SetEmptyFlag(voice.Notes.Count == 0);
    }

    private static int ReadNote(XElement el, Voice voice, int lastVelocity)
    {
        var note = new Note
        {
            Value = int.Parse((string?)el.Attribute("value") ?? "0"),
            String = int.Parse((string?)el.Attribute("string") ?? "1"),
            Velocity = lastVelocity,
            TiedNote = (string?)el.Attribute("tiedNote") == "true",
            Effect = new NoteEffect(),
        };
        string? velocityText = (string?)el.Attribute("velocity");
        if (velocityText != null) note.Velocity = int.Parse(velocityText);
        var effect = note.Effect;
        // Flags in file order; the setters enforce mutual exclusion .
        if (el.Element("vibrato") != null) effect.Vibrato = true;
        if (el.Element("deadNote") != null) effect.DeadNote = true;
        if (el.Element("slide") != null) effect.Slide = true;
        if (el.Element("hammer") != null) effect.Hammer = true;
        if (el.Element("ghostNote") != null) effect.GhostNote = true;
        if (el.Element("accentuatedNote") != null) effect.AccentuatedNote = true;
        if (el.Element("heavyAccentuatedNote") != null) effect.HeavyAccentuatedNote = true;
        if (el.Element("palmMute") != null) effect.PalmMute = true;
        if (el.Element("staccato") != null) effect.Staccato = true;
        if (el.Element("tapping") != null) effect.Tapping = true;
        if (el.Element("slapping") != null) effect.Slapping = true;
        if (el.Element("popping") != null) effect.Popping = true;
        if (el.Element("fadeIn") != null) effect.FadeIn = true;
        if (el.Element("letRing") != null) effect.LetRing = true;

        var bendEl = el.Element("bend");
        if (bendEl != null)
        {
            var bend = new EffectBend();
            foreach (var p in bendEl.Elements("point"))
                bend.AddPoint(int.Parse((string?)p.Attribute("position") ?? "0"),
                    int.Parse((string?)p.Attribute("value") ?? "0"));
            effect.Bend = bend;
        }
        var tremEl = el.Element("tremoloBar");
        if (tremEl != null)
        {
            var trem = new EffectTremoloBar();
            foreach (var p in tremEl.Elements("point"))
                trem.AddPoint(int.Parse((string?)p.Attribute("position") ?? "0"),
                    int.Parse((string?)p.Attribute("value") ?? "0"));
            effect.TremoloBar = trem;
        }
        var harmonicEl = el.Element("harmonic");
        if (harmonicEl != null)
        {
            effect.Harmonic = new EffectHarmonic
            {
                Type = EffectHarmonic.TypeFromKey((string?)harmonicEl.Attribute("type") ?? "N.H"),
                Data = int.Parse((string?)harmonicEl.Attribute("data") ?? "0"),
            };
        }
        var graceEl = el.Element("grace");
        if (graceEl != null)
        {
            effect.Grace = new EffectGrace
            {
                Fret = int.Parse((string?)graceEl.Attribute("fret") ?? "0"),
                Duration = EffectGrace.DurationFromValue(int.Parse((string?)graceEl.Attribute("duration") ?? "16")),
                Dynamic = int.Parse((string?)graceEl.Attribute("dynamic") ?? "95"),
                Transition = (string?)graceEl.Attribute("transition") switch
                {
                    "slide" => EffectGrace.TransitionSlide,
                    "bend" => EffectGrace.TransitionBend,
                    "hammer" => EffectGrace.TransitionHammer,
                    _ => EffectGrace.TransitionNone,
                },
                OnBeat = (string?)graceEl.Attribute("onBeat") == "true",
                Dead = (string?)graceEl.Attribute("dead") == "true",
            };
        }
        var trillEl = el.Element("trill");
        if (trillEl != null)
        {
            effect.Trill = new EffectTrill
            {
                Fret = int.Parse((string?)trillEl.Attribute("fret") ?? "0"),
                Duration = new Duration { Value = int.Parse((string?)trillEl.Attribute("duration") ?? "16") },
            };
        }
        var tpEl = el.Element("tremoloPicking");
        if (tpEl != null)
        {
            effect.TremoloPicking = new EffectTremoloPicking
            {
                Duration = new Duration { Value = int.Parse((string?)tpEl.Attribute("duration") ?? "8") },
            };
        }
        if (el.Element("alternativeEnharmonic") != null) note.AltEnharmonic = true;

        voice.AddNote(note);
        return note.Velocity;
    }
}

/// <summary>.tg 2.0 writer: ZIP + XML. Element order is fixed;
/// sticky values (time signature, tempo, clef, key signature, velocity)
/// are delta-encoded exactly as the Java writer does.</summary>
public static class KtSongWriter
{
    public static void Write(Song song, Stream output)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement("TuxGuitarFile",
                new XElement("TGVersion",
                    new XAttribute("major", 2), new XAttribute("minor", 0), new XAttribute("revision", 1)),
                BuildSong(song)));
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var versionEntry = archive.CreateEntry("version.txt", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(versionEntry.Open(), new UTF8Encoding(false)))
            writer.Write(KtFileFormat.VersionPrefix + " " + KtFileFormat.FileFormatVersion);
        var contentEntry = archive.CreateEntry("content.xml", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(contentEntry.Open(), new UTF8Encoding(false)))
            doc.Save(writer, SaveOptions.DisableFormatting);
    }

    private static XElement BuildSong(Song song)
    {
        var songEl = new XElement("TGSong",
            new XElement("name", song.Name),
            new XElement("artist", song.Artist),
            new XElement("album", song.Album),
            new XElement("author", song.Author),
            new XElement("date", song.Date),
            new XElement("copyright", song.Copyright),
            new XElement("writer", song.Writer),
            new XElement("transcriber", song.Transcriber),
            new XElement("comments", song.Comments));
        foreach (var channel in song.Channels) songEl.Add(BuildChannel(channel));

        TimeSignature? lastTimeSig = null;
        Tempo? lastTempo = null;
        foreach (var header in song.MeasureHeaders)
        {
            var headerEl = new XElement("TGMeasureHeader");
            if (lastTimeSig == null || !header.TimeSignature.IsEqual(lastTimeSig))
            {
                headerEl.Add(new XElement("timeSignature",
                    new XAttribute("numerator", header.TimeSignature.Numerator),
                    new XAttribute("denominator", header.TimeSignature.Denominator.Value)));
                lastTimeSig = header.TimeSignature.Clone();
            }
            if (lastTempo == null || !header.Tempo.IsEqual(lastTempo))
            {
                var tempoEl = new XElement("tempo", header.Tempo.RawValue);
                if (header.Tempo.Base != Duration.Quarter)
                    tempoEl.SetAttributeValue("base", header.Tempo.Base);
                if (header.Tempo.Dotted)
                    tempoEl.SetAttributeValue("dotted", "true");
                headerEl.Add(tempoEl);
                lastTempo = header.Tempo.Clone();
            }
            if (header.RepeatOpen) headerEl.Add(new XElement("repeatOpen"));
            if (header.RepeatClose != 0) headerEl.Add(new XElement("repeatClose", header.RepeatClose));
            if (header.RepeatAlternative != 0)
            {
                var altEl = new XElement("repeatAlternative");
                for (int i = 0; i < 8; i++)
                    if ((header.RepeatAlternative & (1 << i)) != 0)
                        altEl.Add(new XElement("alternative", i + 1));
                headerEl.Add(altEl);
            }
            if (header.Marker != null)
            {
                headerEl.Add(new XElement("marker",
                    new XAttribute("R", header.Marker.Color.R),
                    new XAttribute("G", header.Marker.Color.G),
                    new XAttribute("B", header.Marker.Color.B),
                    header.Marker.Title));
            }
            if (header.TripletFeel != MeasureHeader.TripletFeelNone)
            {
                headerEl.Add(new XElement("tripletFeel",
                    header.TripletFeel == MeasureHeader.TripletFeelEighth ? "eighth" : "sixteenth"));
            }
            if (header.LineBreak) headerEl.Add(new XElement("lineBreak"));
            songEl.Add(headerEl);
        }

        foreach (var track in song.Tracks) songEl.Add(BuildTrack(song, track));
        return songEl;
    }

    private static XElement BuildChannel(Channel channel)
    {
        var el = new XElement("TGChannel",
            new XElement("id", channel.ChannelId),
            new XElement("bank", channel.Bank),
            new XElement("program", channel.Program),
            new XElement("volume", channel.Volume),
            new XElement("balance", channel.Balance),
            new XElement("chorus", channel.Chorus),
            new XElement("reverb", channel.Reverb),
            new XElement("phaser", channel.Phaser),
            new XElement("tremolo", channel.Tremolo),
            new XElement("name", channel.Name));
        foreach (var p in channel.Parameters)
            el.Add(new XElement("TGChannelParameter",
                new XAttribute("key", p.Key), new XAttribute("value", p.Value)));
        return el;
    }

    private static bool IsPercussionTrack(Song song, Track track)
    {
        var channel = song.GetChannel(track.ChannelId);
        return channel != null && channel.IsPercussionChannel;
    }

    private static XElement BuildTrack(Song song, Track track)
    {
        var trackEl = new XElement("TGTrack",
            new XElement("name", track.Name));
        if (!IsPercussionTrack(song, track))
            trackEl.SetAttributeValue("maxFret", track.MaxFret);
        if (track.Mute) trackEl.Add(new XElement("soloMute", "mute"));
        else if (track.Solo) trackEl.Add(new XElement("soloMute", "solo"));
        trackEl.Add(new XElement("channelId", track.ChannelId));
        if (track.Offset != 0) trackEl.Add(new XElement("offset", track.Offset));
        if (track.NotationTranspose is int notationTranspose)
            trackEl.Add(new XElement("notationTranspose", notationTranspose));
        trackEl.Add(new XElement("color",
            new XAttribute("R", track.Color.R),
            new XAttribute("G", track.Color.G),
            new XAttribute("B", track.Color.B)));
        foreach (var s in track.Strings)
            trackEl.Add(new XElement("TGString", s.Value));
        trackEl.Add(new XElement("TGLyric",
            new XAttribute("from", track.Lyrics.From), track.Lyrics.Lyrics));

        int lastClef = -1, lastKey = -1;
        for (int i = 0; i < track.Measures.Count; i++)
        {
            var measure = track.Measures[i];
            var measureEl = new XElement("TGMeasure");
            if (i == 0 || measure.Clef != lastClef)
            {
                measureEl.Add(new XElement("clef", measure.Clef switch
                {
                    Measure.ClefBass => "bass",
                    Measure.ClefTenor => "tenor",
                    Measure.ClefAlto => "alto",
                    _ => "treble",
                }));
                lastClef = measure.Clef;
            }
            if (i == 0 || measure.KeySignature != lastKey)
            {
                measureEl.Add(new XElement("keySignature", measure.KeySignature));
                lastKey = measure.KeySignature;
            }
            foreach (var beat in measure.Beats) measureEl.Add(BuildBeat(beat));
            trackEl.Add(measureEl);
        }
        return trackEl;
    }

    private static XElement BuildBeat(Beat beat)
    {
        var beatEl = new XElement("TGBeat",
            new XElement("preciseStart", beat.EffectivePreciseStart));
        if (beat.Stroke.Direction != Stroke.None)
        {
            beatEl.Add(new XElement("stroke",
                new XAttribute("direction", beat.Stroke.Direction == Stroke.Up ? "up" : "down"),
                new XAttribute("value", beat.Stroke.Value)));
        }
        if (beat.PickStroke.Direction != PickStroke.None)
            beatEl.Add(new XElement("pickStroke", beat.PickStroke.Direction == PickStroke.Up ? "up" : "down"));
        if (beat.Chord != null)
        {
            var chordEl = new XElement("chord",
                new XElement("name", beat.Chord.Name),
                new XElement("firstFret", beat.Chord.FirstFret));
            foreach (var fret in beat.Chord.Strings)
                chordEl.Add(new XElement("string", fret >= 0 ? fret.ToString() : ""));
            beatEl.Add(chordEl);
        }
        if (beat.Text != null && beat.Text.Value.Length > 0)
            beatEl.Add(new XElement("text", beat.Text.Value));
        for (int i = 0; i < Beat.MaxVoices; i++)
            beatEl.Add(BuildVoice(beat.Voices[i]));
        return beatEl;
    }

    private static XElement BuildVoice(Voice voice)
    {
        var durationEl = new XElement("duration",
            new XAttribute("value", voice.Duration.Value));
        if (voice.Duration.Dotted) durationEl.SetAttributeValue("dotted", "dotted");
        else if (voice.Duration.DoubleDotted) durationEl.SetAttributeValue("dotted", "doubleDotted");
        if (!voice.Duration.Division.IsNormal)
        {
            durationEl.Add(new XElement("divisionType",
                new XAttribute("enters", voice.Duration.Division.Enters),
                new XAttribute("times", voice.Duration.Division.Times)));
        }
        var voiceEl = new XElement("voice", durationEl);
        if (voice.Direction == Voice.DirectionUp) voiceEl.SetAttributeValue("direction", "up");
        else if (voice.Direction == Voice.DirectionDown) voiceEl.SetAttributeValue("direction", "down");
        if (voice.Notes.Count == 0) voiceEl.SetAttributeValue("empty", "true");
        int lastVelocity = Velocities.Default;
        foreach (var note in voice.Notes)
        {
            voiceEl.Add(BuildNote(note, ref lastVelocity));
            lastVelocity = note.Velocity;
        }
        return voiceEl;
    }

    private static XElement BuildNote(Note note, ref int lastVelocity)
    {
        var noteEl = new XElement("note",
            new XAttribute("value", note.Value),
            new XAttribute("string", note.String));
        if (note.Velocity != lastVelocity)
            noteEl.SetAttributeValue("velocity", note.Velocity);
        if (note.TiedNote) noteEl.SetAttributeValue("tiedNote", "true");
        var effect = note.Effect;
        if (effect.Vibrato) noteEl.Add(new XElement("vibrato"));
        if (effect.DeadNote) noteEl.Add(new XElement("deadNote"));
        if (effect.Slide) noteEl.Add(new XElement("slide"));
        if (effect.Hammer) noteEl.Add(new XElement("hammer"));
        if (effect.GhostNote) noteEl.Add(new XElement("ghostNote"));
        if (effect.AccentuatedNote) noteEl.Add(new XElement("accentuatedNote"));
        if (effect.HeavyAccentuatedNote) noteEl.Add(new XElement("heavyAccentuatedNote"));
        if (effect.PalmMute) noteEl.Add(new XElement("palmMute"));
        if (effect.Staccato) noteEl.Add(new XElement("staccato"));
        if (effect.Tapping) noteEl.Add(new XElement("tapping"));
        if (effect.Slapping) noteEl.Add(new XElement("slapping"));
        if (effect.Popping) noteEl.Add(new XElement("popping"));
        if (effect.FadeIn) noteEl.Add(new XElement("fadeIn"));
        if (effect.LetRing) noteEl.Add(new XElement("letRing"));
        if (effect.IsBend && effect.Bend != null)
        {
            var bendEl = new XElement("bend");
            foreach (var p in effect.Bend.Points)
                bendEl.Add(new XElement("point",
                    new XAttribute("position", p.Position), new XAttribute("value", p.Value)));
            noteEl.Add(bendEl);
        }
        if (effect.IsTremoloBar && effect.TremoloBar != null)
        {
            var tremEl = new XElement("tremoloBar");
            foreach (var p in effect.TremoloBar.Points)
                tremEl.Add(new XElement("point",
                    new XAttribute("position", p.Position), new XAttribute("value", p.Value)));
            noteEl.Add(tremEl);
        }
        if (effect.IsHarmonic && effect.Harmonic != null)
        {
            noteEl.Add(new XElement("harmonic",
                new XAttribute("type", effect.Harmonic.Key),
                new XAttribute("data", effect.Harmonic.Data)));
        }
        if (effect.IsGrace && effect.Grace != null)
        {
            var g = effect.Grace;
            noteEl.Add(new XElement("grace",
                new XAttribute("fret", g.Fret),
                new XAttribute("duration", g.DurationValue),
                new XAttribute("dynamic", g.Dynamic),
                new XAttribute("transition", g.Transition switch
                {
                    EffectGrace.TransitionSlide => "slide",
                    EffectGrace.TransitionBend => "bend",
                    EffectGrace.TransitionHammer => "hammer",
                    _ => "none",
                }),
                new XAttribute("onBeat", g.OnBeat ? "true" : "false"),
                new XAttribute("dead", g.Dead ? "true" : "false")));
        }
        if (effect.IsTrill && effect.Trill != null)
        {
            noteEl.Add(new XElement("trill",
                new XAttribute("fret", effect.Trill.Fret),
                new XAttribute("duration", effect.Trill.Duration.Value)));
        }
        if (effect.IsTremoloPicking && effect.TremoloPicking != null)
        {
            noteEl.Add(new XElement("tremoloPicking",
                new XAttribute("duration", effect.TremoloPicking.Duration.Value)));
        }
        if (note.AltEnharmonic) noteEl.Add(new XElement("alternativeEnharmonic"));
        return noteEl;
    }
}

/// <summary>Legacy binary .tg v1.5 reader. Read-only; big-endian
/// throughout, UTF-16BE strings, delta-encoded voices/velocity/duration,
/// running-start beat logic. v1.0-v1.3 are not implemented.</summary>
public static class LegacySongReader
{
    public const string VersionString = "TuxGuitar File Format - 1.5.0";

    public static bool TryDetect(Stream input)
    {
        if (!input.CanSeek) return false;
        long pos = input.Position;
        try
        {
            using var reader = new BigEndianReader(input, leaveOpen: true);
            int length = reader.ReadUnsignedByte();
            var sb = new StringBuilder();
            for (int i = 0; i < length; i++) sb.Append(reader.ReadCharBe());
            return sb.ToString() == VersionString;
        }
        catch { return false; }
        finally { input.Position = pos; }
    }

    public static Song Read(Stream input)
    {
        try
        {
            using var reader = new BigEndianReader(input, leaveOpen: true);
            int length = reader.ReadUnsignedByte();
            var sb = new StringBuilder();
            for (int i = 0; i < length; i++) sb.Append(reader.ReadCharBe());
            if (sb.ToString() != VersionString)
                throw new FileFormatException("Unsupported legacy .tg version: '" + sb + "' (only 1.5.0 is supported).");
            return ReadSong(reader);
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read legacy .tg file: " + ex.Message, ex); }
    }

    private sealed class VoiceData
    {
        public long Start;
        public int Velocity = Velocities.Default;
        public int Flags;
        public Duration Duration = new();
    }

    private sealed class BeatData
    {
        public long CurrentStart;
        public readonly VoiceData[] Voices = new VoiceData[Beat.MaxVoices];
        public BeatData(long measureStart)
        {
            CurrentStart = measureStart;
            for (int i = 0; i < Voices.Length; i++) Voices[i] = new VoiceData { Start = measureStart };
        }
        public long GetCurrentStart()
        {
            long minimumStart = -1;
            foreach (var v in Voices)
                if (v.Start > CurrentStart && (minimumStart < 0 || v.Start < minimumStart))
                    minimumStart = v.Start;
            if (minimumStart > CurrentStart) CurrentStart = minimumStart;
            return CurrentStart;
        }
    }

    private static Song ReadSong(BigEndianReader r)
    {
        var song = new Song
        {
            Name = r.ReadUnsignedByteString(),
            Artist = r.ReadUnsignedByteString(),
            Album = r.ReadUnsignedByteString(),
            Author = r.ReadUnsignedByteString(),
            Date = r.ReadUnsignedByteString(),
            Copyright = r.ReadUnsignedByteString(),
            Writer = r.ReadUnsignedByteString(),
            Transcriber = r.ReadUnsignedByteString(),
            Comments = r.ReadIntegerString(),
        };
        int channelCount = r.ReadUnsignedByte();
        for (int i = 0; i < channelCount; i++)
        {
            var channel = new Channel { ChannelId = r.ReadInt16Be() };
            channel.Bank = (short)r.ReadUnsignedByte();
            channel.Program = (short)r.ReadUnsignedByte();
            channel.Volume = (short)r.ReadUnsignedByte();
            channel.Balance = (short)r.ReadUnsignedByte();
            channel.Chorus = (short)r.ReadUnsignedByte();
            channel.Reverb = (short)r.ReadUnsignedByte();
            channel.Phaser = (short)r.ReadUnsignedByte();
            channel.Tremolo = (short)r.ReadUnsignedByte();
            channel.Name = r.ReadUnsignedByteString();
            int paramCount = r.ReadInt16Be();
            for (int p = 0; p < paramCount; p++)
                channel.Parameters.Add(new ChannelParameter
                {
                    Key = r.ReadUnsignedByteString(),
                    Value = r.ReadIntegerString(),
                });
            song.AddChannel(channel);
        }

        int headerCount = r.ReadInt16Be();
        MeasureHeader? lastHeader = null;
        long headerStart = Duration.QuarterTime;
        for (int i = 0; i < headerCount; i++)
        {
            var header = ReadHeader(r, i + 1, headerStart, lastHeader);
            song.AddMeasureHeader(header);
            headerStart += header.GetLength();
            lastHeader = header;
        }

        int trackCount = r.ReadUnsignedByte();
        for (int i = 0; i < trackCount; i++)
            song.AddTrack(ReadTrack(r, i + 1, song));
        SongManager.NormalizeSongStart(song);
        SongManager.OrderBeats(song);
        return song;
    }

    private static MeasureHeader ReadHeader(BigEndianReader r, int number, long start, MeasureHeader? last)
    {
        int flags = r.ReadUnsignedByte();
        var header = new MeasureHeader { Number = number };
        header.SetStart(start);
        if ((flags & 0x01) != 0)
        {
            header.TimeSignature.Numerator = r.ReadSByte();
            ReadDuration(r, header.TimeSignature.Denominator);
        }
        else if (last != null) header.TimeSignature.CopyFrom(last.TimeSignature);
        if ((flags & 0x02) != 0) header.Tempo.SetQuarterValue(r.ReadInt16Be());
        else if (last != null) header.Tempo.CopyFrom(last.Tempo);
        header.RepeatOpen = (flags & 0x04) != 0;
        if ((flags & 0x08) != 0) header.RepeatClose = r.ReadInt16Be();
        if ((flags & 0x10) != 0) header.RepeatAlternative = r.ReadUnsignedByte();
        if ((flags & 0x20) != 0)
        {
            header.Marker = new Marker
            {
                Measure = number,
                Title = r.ReadUnsignedByteString(),
                Color = ReadRgb(r),
            };
        }
        header.TripletFeel = last?.TripletFeel ?? MeasureHeader.TripletFeelNone;
        if ((flags & 0x40) != 0) header.TripletFeel = r.ReadUnsignedByte();
        return header;
    }

    private static Track ReadTrack(BigEndianReader r, int number, Song song)
    {
        int flags = r.ReadUnsignedByte();
        var track = new Track { Number = number };
        track.Name = r.ReadUnsignedByteString();
        track.Solo = (flags & 0x01) != 0;
        track.Mute = (flags & 0x02) != 0;
        track.ChannelId = r.ReadInt16Be();
        Measure? lastMeasure = null;
        for (int i = 0; i < song.MeasureHeaders.Count; i++)
        {
            var measure = ReadMeasure(r, song.MeasureHeaders[i], lastMeasure);
            track.AddMeasure(measure);
            lastMeasure = measure;
        }
        int stringCount = r.ReadUnsignedByte();
        for (int i = 0; i < stringCount; i++)
            track.Strings.Add(new TrackString { Number = i + 1, Value = r.ReadUnsignedByte() });
        track.Offset = Track.MinOffset + r.ReadSByte();
        track.Color = ReadRgb(r);
        if ((flags & 0x04) != 0)
        {
            track.Lyrics.From = r.ReadInt16Be();
            track.Lyrics.Lyrics = r.ReadIntegerString();
        }
        return track;
    }

    private static Measure ReadMeasure(BigEndianReader r, MeasureHeader header, Measure? lastMeasure)
    {
        int flags = r.ReadUnsignedByte();
        var measure = new Measure(header);
        var data = new BeatData(header.Start);
        int beatHeader = 0x01;
        while ((beatHeader & 0x01) != 0)
        {
            beatHeader = r.ReadUnsignedByte();
            ReadBeat(r, beatHeader, measure, data);
        }
        measure.Clef = lastMeasure?.Clef ?? Measure.ClefTreble;
        if ((flags & 0x01) != 0) measure.Clef = r.ReadSByte();
        measure.KeySignature = lastMeasure?.KeySignature ?? 0;
        if ((flags & 0x02) != 0) measure.KeySignature = r.ReadSByte();
        return measure;
    }

    private static void ReadBeat(BigEndianReader r, int flags, Measure measure, BeatData data)
    {
        var beat = new Beat();
        beat.SetStart(data.GetCurrentStart());
        ReadVoices(r, flags, beat, data);
        if ((flags & 0x02) != 0)
        {
            beat.Stroke.Direction = r.ReadSByte();
            beat.Stroke.Value = r.ReadSByte();
        }
        if ((flags & 0x04) != 0)
        {
            int count = r.ReadUnsignedByte();
            var chord = new Chord(count)
            {
                Name = r.ReadUnsignedByteString(),
                FirstFret = r.ReadSByte(),
                Beat = beat,
            };
            for (int i = 0; i < count; i++) chord.Strings[i] = r.ReadSByte();
            beat.Chord = chord;
        }
        if ((flags & 0x08) != 0)
            beat.Text = new BeatText { Value = r.ReadUnsignedByteString(), Beat = beat };
        measure.AddBeat(beat);
    }

    private static void ReadVoices(BigEndianReader r, int header, Beat beat, BeatData data)
    {
        for (int i = 0; i < Beat.MaxVoices; i++)
        {
            int shift = i * 2;
            var voice = beat.Voices[i];
            voice.Empty = true;
            if ((header & (0x10 << shift)) != 0)
            {
                if ((header & (0x20 << shift)) != 0)
                    data.Voices[i].Flags = r.ReadUnsignedByte();
                int flags = data.Voices[i].Flags;
                if ((flags & 0x02) != 0) ReadDuration(r, data.Voices[i].Duration);
                if ((flags & 0x01) != 0) ReadNotes(r, voice, data.Voices[i]);
                if ((flags & 0x04) != 0) voice.Direction = Voice.DirectionUp;
                else if ((flags & 0x08) != 0) voice.Direction = Voice.DirectionDown;
                voice.Duration.CopyFrom(data.Voices[i].Duration);
                data.Voices[i].Start += voice.Duration.GetTime();
                voice.Empty = false;
            }
        }
    }

    private static void ReadNotes(BigEndianReader r, Voice voice, VoiceData data)
    {
        int header = 0x01;
        while ((header & 0x01) != 0)
        {
            header = r.ReadUnsignedByte();
            var note = new Note
            {
                Value = r.ReadSByte(),
                String = r.ReadSByte(),
                TiedNote = (header & 0x02) != 0,
            };
            if ((header & 0x08) != 0) data.Velocity = r.ReadSByte();
            note.Velocity = data.Velocity;
            if ((header & 0x04) != 0) ReadNoteEffect(r, note.Effect);
            voice.AddNote(note);
        }
    }

    private static void ReadDuration(BigEndianReader r, Duration duration)
    {
        int flags = r.ReadUnsignedByte();
        duration.Dotted = (flags & 0x01) != 0;
        duration.DoubleDotted = (flags & 0x02) != 0;
        duration.Value = r.ReadSByte();
        if ((flags & 0x04) != 0)
        {
            duration.Division.Enters = r.ReadSByte();
            duration.Division.Times = r.ReadSByte();
        }
        else duration.Division.CopyFrom(DivisionType.Normal);
        ValidateDuration(duration, "legacy .tg file");
    }

    /// <summary>Rejects a duration the rest of the app cannot do
    /// arithmetic on: the value must be a real duration (a power of two
    /// from whole to sixty-fourth) and the division must be positive —
    /// a value of 0 or a negative value otherwise loads "successfully"
    /// and divides by zero (or sums negative time) on the first render,
    /// validation, or export after the open.</summary>
    internal static void ValidateDuration(Duration duration, string source)
    {
        int v = duration.Value;
        if (v != Duration.Whole && v != Duration.Half && v != Duration.Quarter && v != Duration.Eighth
            && v != Duration.Sixteenth && v != Duration.ThirtySecond && v != Duration.SixtyFourth)
            throw new FileFormatException($"Invalid duration value {v} in {source}.");
        if (duration.Division.Enters <= 0 || duration.Division.Times <= 0)
            throw new FileFormatException(
                $"Invalid duration division {duration.Division.Enters}/{duration.Division.Times} in {source}.");
    }

    private static void ReadNoteEffect(BigEndianReader r, NoteEffect effect)
    {
        // 3-byte header, first byte most significant.
        int header = (r.ReadUnsignedByte() << 16) | (r.ReadUnsignedByte() << 8) | r.ReadUnsignedByte();
        // Object effects first, then boolean flags — the same order as the
        // Java reader, so the setters' mutual-exclusion rules resolve identically.
        if ((header & 0x000001) != 0)
        {
            var bend = new EffectBend();
            int count = r.ReadSByte();
            for (int i = 0; i < count; i++) bend.AddPoint(r.ReadSByte(), r.ReadSByte());
            effect.Bend = bend;
        }
        if ((header & 0x000002) != 0)
        {
            var trem = new EffectTremoloBar();
            int count = r.ReadSByte();
            for (int i = 0; i < count; i++)
                trem.AddPoint(r.ReadSByte(), r.ReadSByte() - EffectTremoloBar.MaxValueLength);
            effect.TremoloBar = trem;
        }
        if ((header & 0x000004) != 0)
        {
            var harmonic = new EffectHarmonic { Type = r.ReadSByte() };
            if (harmonic.Type != EffectHarmonic.TypeNatural) harmonic.Data = r.ReadSByte();
            effect.Harmonic = harmonic;
        }
        if ((header & 0x000008) != 0)
        {
            int graceFlags = r.ReadUnsignedByte();
            effect.Grace = new EffectGrace
            {
                Dead = (graceFlags & 0x01) != 0,
                OnBeat = (graceFlags & 0x02) != 0,
                Fret = r.ReadSByte(),
                Duration = r.ReadSByte(),
                Dynamic = r.ReadSByte(),
                Transition = r.ReadSByte(),
            };
        }
        if ((header & 0x000010) != 0)
        {
            effect.Trill = new EffectTrill
            {
                Fret = r.ReadSByte(),
                Duration = new Duration { Value = r.ReadSByte() },
            };
        }
        if ((header & 0x000020) != 0)
        {
            effect.TremoloPicking = new EffectTremoloPicking
            {
                Duration = new Duration { Value = r.ReadSByte() },
            };
        }
        effect.Vibrato = (header & 0x000040) != 0;
        effect.DeadNote = (header & 0x000080) != 0;
        effect.Slide = (header & 0x000100) != 0;
        effect.Hammer = (header & 0x000200) != 0;
        effect.GhostNote = (header & 0x000400) != 0;
        effect.AccentuatedNote = (header & 0x000800) != 0;
        effect.HeavyAccentuatedNote = (header & 0x001000) != 0;
        effect.PalmMute = (header & 0x002000) != 0;
        effect.Staccato = (header & 0x004000) != 0;
        effect.Tapping = (header & 0x008000) != 0;
        effect.Slapping = (header & 0x010000) != 0;
        effect.Popping = (header & 0x020000) != 0;
        effect.FadeIn = (header & 0x040000) != 0;
        effect.LetRing = (header & 0x080000) != 0;
    }

    private static RgbColor ReadRgb(BigEndianReader r)
        => new(r.ReadUnsignedByte(), r.ReadUnsignedByte(), r.ReadUnsignedByte());

    /// <summary>Big-endian binary reader (Java DataInputStream semantics).</summary>
    internal sealed class BigEndianReader : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        public BigEndianReader(Stream stream, bool leaveOpen = false) { _stream = stream; _leaveOpen = leaveOpen; }

        public int ReadUnsignedByte()
        {
            int b = _stream.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            return b;
        }

        public sbyte ReadSByte() => (sbyte)ReadUnsignedByte();

        public short ReadInt16Be()
        {
            int hi = ReadUnsignedByte(), lo = ReadUnsignedByte();
            return (short)((hi << 8) | lo);
        }

        public char ReadCharBe()
        {
            int hi = ReadUnsignedByte(), lo = ReadUnsignedByte();
            return (char)((hi << 8) | lo);
        }

        public string ReadUnsignedByteString() => ReadBeString(ReadUnsignedByte());
        public string ReadIntegerString() => ReadBeString(ReadInt32Be());

        public int ReadInt32Be()
        {
            int b0 = ReadUnsignedByte(), b1 = ReadUnsignedByte(), b2 = ReadUnsignedByte(), b3 = ReadUnsignedByte();
            return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3;
        }

        private string ReadBeString(int length)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < length; i++) sb.Append(ReadCharBe());
            return sb.ToString();
        }

        public void Dispose() { if (!_leaveOpen) _stream.Dispose(); }
    }
}
