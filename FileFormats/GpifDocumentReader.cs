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

// KordTab Editor — GPIF XML document reader.
//
// Turns a score.gpif stream into the GpifDocument intermediate model.
// A line-level port of the reference module's GPXDocumentReader: same
// element walk, same defaults, same version branches (GP6 track data in
// GeneralMidi + Track/Properties; GP7 in MidiConnection/Sounds +
// Staves/Staff/Properties). Like the reference (post-CVE-2020-14940),
// DOCTYPE declarations are rejected outright.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace KordTab.FileFormats;

internal sealed class GpifDocumentReader
{
    private readonly GpifVersion _version;

    public GpifDocumentReader(GpifVersion version)
    {
        _version = version;
    }

    public GpifDocument Read(Stream input)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        XDocument xml;
        using (var reader = XmlReader.Create(input, settings))
            xml = XDocument.Load(reader);

        var root = xml.Root ?? throw new FileFormatException("GPIF document has no root element.");
        var document = new GpifDocument();
        ReadScore(root, document);
        ReadAutomations(root, document);
        ReadTracks(root, document);
        ReadMasterBars(root, document);
        ReadBars(root, document);
        ReadVoices(root, document);
        ReadBeats(root, document);
        ReadNotes(root, document);
        ReadRhythms(root, document);
        return document;
    }

    // ---- XML helpers (mirroring the reference's getChildNode* family) ----

    private static XElement? Child(XElement? node, string name)
        => node?.Elements(name).FirstOrDefault();

    private static IEnumerable<XElement> ChildrenOf(XElement? node, string containerName)
    {
        var container = Child(node, containerName);
        return container?.Elements() ?? Enumerable.Empty<XElement>();
    }

    private static string? ChildContent(XElement? node, string name)
        => Child(node, name)?.Value;

    /// <summary>The reference parses numbers through BigDecimal and
    /// truncates: "12.9" reads as 12. Unparseable text reads as the
    /// caller's default.</summary>
    private static int ParseInt(string? text, int defaultValue)
    {
        if (text == null) return defaultValue;
        if (decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return (int)value;
        return defaultValue;
    }

    private static int ChildInt(XElement? node, string name, int defaultValue)
        => ParseInt(ChildContent(node, name), defaultValue);

    private static int? ChildIntOrNull(XElement? node, string name)
    {
        var content = ChildContent(node, name);
        return content == null ? null : ParseInt(content, 0);
    }

    private static int[]? ChildIntArray(XElement? node, string name, char separator)
    {
        var content = ChildContent(node, name);
        if (content == null) return null;
        string[] parts = content.Trim().Split(separator);
        var values = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            values[i] = ParseInt(parts[i], 0);
        return values;
    }

    private static string? AttributeValue(XElement? node, string name)
        => node?.Attribute(name)?.Value;

    private static int AttributeInt(XElement? node, string name)
        => ParseInt(AttributeValue(node, name), 0);

    private static int? AttributeIntOrNull(XElement? node, string name)
    {
        var value = AttributeValue(node, name);
        return value == null ? null : ParseInt(value, 0);
    }

    private static bool AttributeBool(XElement? node, string name)
        => AttributeValue(node, name) == "true";

    // ---- Score ----

    private void ReadScore(XElement root, GpifDocument document)
    {
        var scoreNode = Child(root, "Score");
        if (scoreNode == null) return;
        var score = document.Score;
        score.Title = ChildContent(scoreNode, "Title");
        score.SubTitle = ChildContent(scoreNode, "SubTitle");
        score.Artist = ChildContent(scoreNode, "Artist");
        score.Album = ChildContent(scoreNode, "Album");
        score.Words = ChildContent(scoreNode, "Words");
        score.Music = ChildContent(scoreNode, "Music");
        score.WordsAndMusic = ChildContent(scoreNode, "WordsAndMusic");
        score.Copyright = ChildContent(scoreNode, "Copyright");
        score.Tabber = ChildContent(scoreNode, "Tabber");
        score.Instructions = ChildContent(scoreNode, "Instructions");
        score.Notices = ChildContent(scoreNode, "Notices");
    }

    private void ReadAutomations(XElement root, GpifDocument document)
    {
        var masterTrack = Child(root, "MasterTrack");
        foreach (var node in ChildrenOf(masterTrack, "Automations"))
        {
            if (node.Name.LocalName != "Automation") continue;
            document.Automations.Add(new GpifAutomation
            {
                Type = ChildContent(node, "Type"),
                BarId = ChildInt(node, "Bar", 0),
                Value = ChildIntArray(node, "Value", ' '),
                Linear = ChildContent(node, "Linear") == "true",
                Position = ChildInt(node, "Position", 0),
                Visible = ChildContent(node, "Visible") == "true",
            });
        }
    }

    // ---- Tracks ----

    private void ReadTracks(XElement root, GpifDocument document)
    {
        foreach (var trackNode in ChildrenOf(root, "Tracks"))
        {
            if (trackNode.Name.LocalName != "Track") continue;
            var track = new GpifTrack
            {
                Id = AttributeInt(trackNode, "id"),
                Name = (ChildContent(trackNode, "Name") ?? "").Replace("\n", "").Trim(),
                Color = ChildIntArray(trackNode, "Color", ' '),
            };

            // <Transpose> is a direct child of <Track> in both GPIF
            // generations: how the instrument sounds relative to its
            // written pitch (guitar: Octave -1). Absent = no data.
            var transposeNode = Child(trackNode, "Transpose");
            if (transposeNode != null)
            {
                track.TransposeOctave = ChildInt(transposeNode, "Octave", 0);
                track.TransposeChromatic = ChildInt(transposeNode, "Chromatic", 0);
            }

            if (_version == GpifVersion.Gp6)
            {
                var gmNode = Child(trackNode, "GeneralMidi");
                if (gmNode != null)
                {
                    track.GmProgram = ChildInt(gmNode, "Program", 0);
                    track.GmChannel1 = ChildInt(gmNode, "PrimaryChannel", GetFreeGmChannel(document, null));
                    track.GmChannel2 = ChildInt(gmNode, "SecondaryChannel", GetFreeGmChannel(document, track));
                }
            }
            else
            {
                var connectionNode = Child(trackNode, "MidiConnection");
                int primaryChannel = ChildInt(connectionNode, "PrimaryChannel", -1);
                int secondaryChannel = ChildInt(connectionNode, "SecondaryChannel", -1);

                foreach (var soundNode in ChildrenOf(trackNode, "Sounds"))
                {
                    if (soundNode.Name.LocalName != "Sound") continue;
                    var midiNode = Child(soundNode, "MIDI");
                    track.GmProgram = ChildInt(midiNode, "Program", 0);
                }

                if (primaryChannel >= 0 && secondaryChannel >= 0)
                {
                    track.GmChannel1 = primaryChannel;
                    track.GmChannel2 = secondaryChannel;
                }
                else
                {
                    // No routing in the file: the reference guesses —
                    // a drum-named instrument set on program 0 is
                    // percussion, anything else takes free channels.
                    var instrumentSetNode = Child(trackNode, "InstrumentSet");
                    string name = ChildContent(instrumentSetNode, "Name") ?? "";
                    string type = ChildContent(instrumentSetNode, "Type") ?? "";
                    bool isPercussion =
                        (name.ToLowerInvariant().Contains("drum") || type.ToLowerInvariant().Contains("drum"))
                        && track.GmProgram == 0;

                    if (isPercussion)
                    {
                        track.GmChannel1 = GpifDocument.DefaultPercussionChannel;
                        track.GmChannel2 = GpifDocument.DefaultPercussionChannel;
                    }
                    else
                    {
                        track.GmChannel1 = GetFreeGmChannel(document, null);
                        track.GmChannel2 = GetFreeGmChannel(document, track);
                    }
                }
            }

            IEnumerable<XElement> propertiesNodes;
            if (_version == GpifVersion.Gp6)
            {
                propertiesNodes = ChildrenOf(trackNode, "Properties");
            }
            else
            {
                var stavesNode = Child(trackNode, "Staves");
                var staffNode = Child(stavesNode, "Staff");
                propertiesNodes = ChildrenOf(staffNode, "Properties");
            }

            foreach (var propertyNode in propertiesNodes)
            {
                if (propertyNode.Name.LocalName != "Property") continue;
                string? name = AttributeValue(propertyNode, "name");
                if (name == "Tuning")
                    track.TuningPitches = ChildIntArray(propertyNode, "Pitches", ' ');
                else if (name == "CapoFret")
                    track.Capo = ChildInt(propertyNode, "Fret", 0);
            }

            document.Tracks.Add(track);
            ReadChords(propertiesNodes, document);
        }
    }

    /// <summary>The reference's free-channel allocator: lowest channel
    /// from 1 up that no earlier track (or the track under construction)
    /// uses in either slot, skipping the percussion channel.</summary>
    private static int GetFreeGmChannel(GpifDocument document, GpifTrack? trackToCheck)
    {
        int gmChannel = 0;
        bool gmChannelUsed;
        do
        {
            gmChannel++;
            gmChannelUsed = false;
            foreach (var track in document.Tracks)
            {
                if (track.GmChannel1 == gmChannel || track.GmChannel2 == gmChannel)
                    gmChannelUsed = true;
            }
            if (trackToCheck != null
                && (trackToCheck.GmChannel1 == gmChannel || trackToCheck.GmChannel2 == gmChannel))
            {
                gmChannelUsed = true;
            }
        }
        while (gmChannelUsed || gmChannel == GpifDocument.DefaultPercussionChannel);
        return gmChannel;
    }

    private void ReadChords(IEnumerable<XElement> propertiesNodes, GpifDocument document)
    {
        foreach (var propertyNode in propertiesNodes)
        {
            if (propertyNode.Name.LocalName != "Property") continue;
            if (AttributeValue(propertyNode, "name") != "DiagramCollection") continue;

            foreach (var itemNode in ChildrenOf(propertyNode, "Items"))
            {
                if (itemNode.Name.LocalName != "Item") continue;
                var diagramNode = Child(itemNode, "Diagram");
                if (diagramNode == null) continue;

                var chord = new GpifChord
                {
                    Id = AttributeInt(itemNode, "id"),
                    Name = AttributeValue(itemNode, "name"),
                    StringCount = AttributeIntOrNull(diagramNode, "stringCount"),
                    FretCount = AttributeIntOrNull(diagramNode, "fretCount"),
                    BaseFret = AttributeIntOrNull(diagramNode, "baseFret"),
                };
                if (chord.FretCount != null || chord.StringCount != null)
                {
                    // The fret array holds one slot per STRING, so it
                    // is sized by stringCount (sized
                    // by fretCount, a diagram with more strings than
                    // frets lost its top strings' frets, and one with
                    // fewer invented phantom strings). Both counts are
                    // file-supplied XML, so clamp them to sane ranges
                    // before sizing the array.
                    int size = chord.StringCount is int stringCount
                        ? Math.Clamp(stringCount, 0, 64)
                        : Math.Clamp(chord.FretCount!.Value, 0, 128);
                    chord.Frets = new int?[size];
                    foreach (var fretNode in diagramNode.Elements())
                    {
                        if (fretNode.Name.LocalName != "Fret") continue;
                        int stringNumber = AttributeInt(fretNode, "string");
                        if (stringNumber > 0 && stringNumber <= size)
                            chord.Frets[stringNumber - 1] = AttributeInt(fretNode, "fret");
                    }
                }
                document.Chords.Add(chord);
            }
        }
    }

    // ---- Master bars ----

    private void ReadMasterBars(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "MasterBars"))
        {
            if (node.Name.LocalName != "MasterBar") continue;
            var masterBar = new GpifMasterBar
            {
                BarIds = ChildIntArray(node, "Bars", ' '),
                Time = ChildIntArray(node, "Time", '/'),
                TripletFeel = ChildContent(node, "TripletFeel"),
            };
            var repeatNode = Child(node, "Repeat");
            if (repeatNode != null)
            {
                masterBar.RepeatStart = AttributeBool(repeatNode, "start");
                if (AttributeBool(repeatNode, "end"))
                    masterBar.RepeatCount = AttributeInt(repeatNode, "count") - 1;
            }
            var keyNode = Child(node, "Key");
            if (keyNode != null)
            {
                masterBar.AccidentalCount = ChildInt(keyNode, "AccidentalCount", 0);
                masterBar.Mode = ChildContent(keyNode, "Mode");
            }
            masterBar.AlternateEndings = ChildIntArray(node, "AlternateEndings", ' ');
            var sectionNode = Child(node, "Section");
            if (sectionNode != null)
                masterBar.MarkerText = ChildContent(sectionNode, "Text");
            document.MasterBars.Add(masterBar);
        }
    }

    // ---- Bars / voices ----

    private void ReadBars(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "Bars"))
        {
            if (node.Name.LocalName != "Bar") continue;
            document.Bars.Add(new GpifBar
            {
                Id = AttributeInt(node, "id"),
                VoiceIds = ChildIntArray(node, "Voices", ' '),
                Clef = ChildContent(node, "Clef"),
                SimileMark = ChildContent(node, "SimileMark"),
            });
        }
    }

    private void ReadVoices(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "Voices"))
        {
            if (node.Name.LocalName != "Voice") continue;
            document.Voices.Add(new GpifVoice
            {
                Id = AttributeInt(node, "id"),
                BeatIds = ChildIntArray(node, "Beats", ' '),
            });
        }
    }

    // ---- Beats ----

    private void ReadBeats(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "Beats"))
        {
            if (node.Name.LocalName != "Beat") continue;
            var beat = new GpifBeat
            {
                Id = AttributeInt(node, "id"),
                Dynamic = ChildContent(node, "Dynamic"),
                RhythmId = AttributeInt(Child(node, "Rhythm"), "ref"),
                Tremolo = ChildIntArray(node, "Tremolo", '/'),
                NoteIds = ChildIntArray(node, "Notes", ' '),
                ChordId = ChildIntOrNull(node, "Chord"),
                Fadding = ChildContent(node, "Fadding"),
                GraceNotes = ChildContent(node, "GraceNotes"),
            };
            var freeText = ChildContent(node, "FreeText");
            if (freeText != null) beat.Text = freeText;

            foreach (var propertyNode in ChildrenOf(node, "Properties"))
            {
                if (propertyNode.Name.LocalName != "Property") continue;
                switch (AttributeValue(propertyNode, "name"))
                {
                    case "PickStroke":
                        beat.PickStroke = ChildContent(propertyNode, "Direction");
                        break;
                    case "Brush":
                        beat.Brush = ChildContent(propertyNode, "Direction");
                        break;
                    case "Slapped":
                        beat.Slapped = Child(propertyNode, "Enable") != null;
                        break;
                    case "Popped":
                        beat.Popped = Child(propertyNode, "Enable") != null;
                        break;
                    case "WhammyBar":
                        beat.WhammyBarEnabled = Child(propertyNode, "Enable") != null;
                        break;
                    case "WhammyBarOriginValue":
                        beat.WhammyBarOriginValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarMiddleValue":
                        beat.WhammyBarMiddleValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarDestinationValue":
                        beat.WhammyBarDestinationValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarOriginOffset":
                        beat.WhammyBarOriginOffset = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarMiddleOffset1":
                        beat.WhammyBarMiddleOffset1 = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarMiddleOffset2":
                        beat.WhammyBarMiddleOffset2 = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "WhammyBarDestinationOffset":
                        beat.WhammyBarDestinationOffset = ChildInt(propertyNode, "Float", 0);
                        break;
                }
            }
            document.Beats.Add(beat);
        }
    }

    // ---- Notes ----

    private void ReadNotes(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "Notes"))
        {
            if (node.Name.LocalName != "Note") continue;
            var note = new GpifNote { Id = AttributeInt(node, "id") };

            var tieNode = Child(node, "Tie");
            if (tieNode != null)
                note.TieDestination = AttributeValue(tieNode, "destination") == "true";

            var antiAccent = ChildContent(node, "AntiAccent");
            if (antiAccent != null)
                note.Ghost = antiAccent == "Normal";

            note.Accent = ChildInt(node, "Accent", 0);
            note.Trill = ChildInt(node, "Trill", 0);
            note.LetRing = Child(node, "LetRing") != null;
            note.Vibrato = Child(node, "Vibrato") != null;

            foreach (var propertyNode in ChildrenOf(node, "Properties"))
            {
                if (propertyNode.Name.LocalName != "Property") continue;
                switch (AttributeValue(propertyNode, "name"))
                {
                    case "String":
                        note.String = ChildInt(propertyNode, "String", -1);
                        break;
                    case "Fret":
                        note.Fret = ChildInt(propertyNode, "Fret", -1);
                        break;
                    case "Midi":
                        note.MidiNumber = ChildInt(propertyNode, "Number", -1);
                        break;
                    case "Tone":
                        note.Tone = ChildInt(propertyNode, "Step", -1);
                        break;
                    case "Octave":
                        note.Octave = ChildInt(propertyNode, "Number", -1);
                        break;
                    case "Element":
                        note.Element = ChildInt(propertyNode, "Element", -1);
                        break;
                    case "Variation":
                        note.Variation = ChildInt(propertyNode, "Variation", -1);
                        break;
                    case "Muted":
                        note.MutedEnabled = Child(propertyNode, "Enable") != null;
                        break;
                    case "PalmMuted":
                        note.PalmMutedEnabled = Child(propertyNode, "Enable") != null;
                        break;
                    case "Slide":
                        note.Slide = true;
                        note.SlideFlags = ChildInt(propertyNode, "Flags", 0);
                        break;
                    case "Tapped":
                        note.Tapped = Child(propertyNode, "Enable") != null;
                        break;
                    case "Bended":
                        note.BendEnabled = Child(propertyNode, "Enable") != null;
                        break;
                    case "BendOriginValue":
                        note.BendOriginValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendMiddleValue":
                        note.BendMiddleValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendDestinationValue":
                        note.BendDestinationValue = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendOriginOffset":
                        note.BendOriginOffset = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendMiddleOffset1":
                        note.BendMiddleOffset1 = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendMiddleOffset2":
                        note.BendMiddleOffset2 = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "BendDestinationOffset":
                        note.BendDestinationOffset = ChildInt(propertyNode, "Float", 0);
                        break;
                    case "HopoOrigin":
                        note.Hammer = true;
                        break;
                    case "HopoDestination":
                        // Read by the reference and discarded: the
                        // origin note's hammer already carries it.
                        break;
                    case "HarmonicFret":
                        note.HarmonicFret = ChildInt(propertyNode, "HFret", -1);
                        break;
                    case "HarmonicType":
                        note.HarmonicType = ChildContent(propertyNode, "HType");
                        break;
                }
            }

            foreach (var xPropertyNode in ChildrenOf(node, "XProperties"))
            {
                if (xPropertyNode.Name.LocalName != "XProperty") continue;
                if (AttributeValue(xPropertyNode, "id") == "688062467")
                    note.TrillDuration = ChildInt(xPropertyNode, "Int", 0);
            }

            document.Notes.Add(note);
        }
    }

    // ---- Rhythms ----

    private void ReadRhythms(XElement root, GpifDocument document)
    {
        foreach (var node in ChildrenOf(root, "Rhythms"))
        {
            if (node.Name.LocalName != "Rhythm") continue;
            var rhythm = new GpifRhythm
            {
                Id = AttributeInt(node, "id"),
                NoteValue = ChildContent(node, "NoteValue"),
            };
            var tupletNode = Child(node, "PrimaryTuplet");
            if (tupletNode != null)
            {
                rhythm.PrimaryTupletDen = AttributeInt(tupletNode, "den");
                rhythm.PrimaryTupletNum = AttributeInt(tupletNode, "num");
            }
            var dotNode = Child(node, "AugmentationDot");
            if (dotNode != null)
                rhythm.AugmentationDotCount = AttributeInt(dotNode, "count");
            document.Rhythms.Add(rhythm);
        }
    }
}
