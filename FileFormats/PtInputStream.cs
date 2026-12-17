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

// KordTab Editor — PowerTab raw reader, phase 1 of the two-phase import.
// Reads the MFC/CArchive-serialized bytes into the Pt*
// intermediate model (PtModel.cs); PtSongParser converts that into a Song.
//
// Format notes:
// - Header "ptab" + little-endian uint16 version (4) -> "ptab-4".
// - All integers little-endian. Strings: 1-byte length; 0xFF means a
//   2-byte LE length follows. Legacy bytes, so Latin-1, not UTF-8.
// - Every list is read via ReadHeaderItems(): a short count, then (if the
//   count is non-zero) a short that is 0xFFFF for an MFC class header
//   (followed by a short that must be 1, then the class-name string).
// - Between items in every section there is a 2-byte separator (the MFC
//   archive element separator); forgetting it desynchronizes the file.
// - Unlike the Java reader, which silently returns 0/null on I/O errors,
//   this reader throws FileFormatException on truncation, per the
//   ITabFileFormat contract.

using System;
using System.IO;
using System.Text;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>PowerTab (.ptb) reader. Read-only (no writer, like the reference).</summary>
public static class PtInputStream
{
    public static PtSong Read(Stream input)
    {
        var stream = KtFileFormat.EnsureSeekable(input);
        try
        {
            var reader = new Impl(stream);
            reader.ReadVersion();
            var song = new PtSong();
            reader.ReadSongInfo(song.Info);
            reader.ReadDataInstruments(song.Track1);
            reader.ReadDataInstruments(song.Track2);
            return song;
        }
        catch (FileFormatException) { throw; }
        catch (Exception ex) { throw new FileFormatException("Could not read PowerTab file: " + ex.Message, ex); }
    }

    private sealed class Impl
    {
        private readonly BinaryReader _reader;

        public Impl(Stream input)
        {
            _reader = new BinaryReader(input, Encoding.Latin1, leaveOpen: true);
        }

        // --- Low-level readers (all little-endian; EOF -> EndOfStreamException,
        // wrapped into FileFormatException by Read above) ---
        private int ReadByte() => _reader.ReadByte();
        private bool ReadBool() => _reader.ReadByte() > 0;
        private int ReadShort() => _reader.ReadUInt16();
        private int ReadInt() => _reader.ReadInt32();
        private void Skip(int bytes) => _reader.ReadBytes(bytes);

        private string ReadString()
        {
            int length = ReadByte();
            return ReadString(length < 0xFF ? length : ReadShort());
        }

        private string ReadString(int length)
        {
            if (length <= 0) return "";
            byte[] bytes = _reader.ReadBytes(length);
            if (bytes.Length < length)
                throw new EndOfStreamException("Unexpected end of PowerTab file in string.");
            return Encoding.Latin1.GetString(bytes);
        }

        /// <summary>MFC list header: short count; if non-zero, a short that
        /// is 0xFFFF for a class header (short 1 + class-name string).
        /// Returns the count, or -1 on a class-header mismatch.</summary>
        private int ReadHeaderItems()
        {
            int count = ReadShort();
            if (count != 0)
            {
                int header = ReadShort();
                if (header == 0xFFFF)
                {
                    if (ReadShort() != 1) return -1;
                    ReadString(ReadShort());
                }
            }
            return count;
        }

        // --- Top level (PTInputStream.read) ---
        public void ReadVersion()
        {
            byte[] magic = _reader.ReadBytes(4);
            if (magic.Length < 4 || Encoding.ASCII.GetString(magic) != "ptab")
                throw new FileFormatException("Not a PowerTab file: missing 'ptab' header.");
            int version = ReadShort();
            if (version != 4)
                throw new FileFormatException("Unsupported PowerTab version: 'ptab-" + version + "'. Supported: 'ptab-4'.");
        }

        public void ReadSongInfo(PtSongInfo info)
        {
            info.Classification = ReadByte();
            if (info.Classification == 0)
            {
                Skip(1);
                info.Name = ReadString();
                info.Interpret = ReadString();
                info.ReleaseType = ReadByte();
                if (info.ReleaseType == 0)
                {
                    info.AlbumType = ReadByte();
                    info.Album = ReadString();
                    info.Year = ReadShort();
                    info.LiveRecording = ReadBool();
                }
                else if (info.ReleaseType == 1)
                {
                    info.Album = ReadString();
                    info.LiveRecording = ReadBool();
                }
                else if (info.ReleaseType == 2)
                {
                    info.Album = ReadString();
                    info.Day = ReadShort();
                    info.Month = ReadShort();
                    info.Year = ReadShort();
                }
                if (ReadByte() == 0)
                {
                    info.Author = ReadString();
                    info.Lyricist = ReadString();
                }
                info.Arrenger = ReadString();
                info.GuitarTranscriber = ReadString();
                info.BassTranscriber = ReadString();
                info.Copyright = ReadString();
                info.Lyrics = ReadString();
                info.GuitarInstructions = ReadString();
                info.BassInstructions = ReadString();
            }
            else if (info.Classification == 1)
            {
                info.Name = ReadString();
                info.Album = ReadString();
                info.Style = ReadShort();
                info.Level = ReadByte();
                info.Author = ReadString();
                info.Instructions = ReadString();
                info.Copyright = ReadString();
            }
            // Any other classification: no further fields (as in Java).
        }

        public void ReadDataInstruments(PtTrack track)
        {
            // TrackInfo section.
            int itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadTrackInfo(track);
                if (j < itemCount - 1) ReadShort(); // separator
            }
            // Chord-diagram section: parsed but discarded (known gap).
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadChord();
                if (j < itemCount - 1) ReadShort();
            }
            // Floating-text section: discarded.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadFloatingText();
                if (j < itemCount - 1) ReadShort();
            }
            // GuitarIn section.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadGuitarIn(track);
                if (j < itemCount - 1) ReadShort();
            }
            // TempoMarker section.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadTempoMarker(track);
                if (j < itemCount - 1) ReadShort();
            }
            // Dynamic section: discarded.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadDynamic();
                if (j < itemCount - 1) ReadShort();
            }
            // SectionSymbol section.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadSectionSymbol(track);
                if (j < itemCount - 1) ReadShort();
            }
            // Section section.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadSection(track.GetSection(j));
                if (j < itemCount - 1) ReadShort();
            }
        }

        private void ReadTrackInfo(PtTrack track)
        {
            var info = new PtTrackInfo();
            info.Number = ReadByte();
            info.Name = ReadString();
            info.Instrument = ReadByte();
            info.Volume = ReadByte();
            info.Balance = ReadByte();
            info.Reverb = ReadByte();
            info.Chorus = ReadByte();
            info.Tremolo = ReadByte();
            info.Phaser = ReadByte();
            ReadByte(); // capo, discarded
            ReadString(); // tuning name, discarded
            ReadByte(); // notation offset (bit 7 sign, bits 6-1 value, bit 0 sharps/flats), discarded
            int[] strings = new int[ReadByte()];
            for (int i = 0; i < strings.Length; i++)
                strings[i] = ReadByte();
            info.Strings = strings;
            track.Infos.Add(info);
        }

        private void ReadSection(PtSection section)
        {
            ReadInt(); // rect left, discarded
            ReadInt(); // top
            ReadInt(); // right
            ReadInt(); // bottom
            int lastBarData = ReadByte();
            ReadByte();
            ReadByte();
            ReadByte();
            ReadByte();

            ReadBarLine(section); // opening barline

            // Direction section.
            int itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadDirection(section);
                if (j < itemCount - 1) ReadShort();
            }
            // ChordText section: discarded.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadChordText();
                if (j < itemCount - 1) ReadShort();
            }
            // RhythmSlash section: discarded.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadRhythmSlash();
                if (j < itemCount - 1) ReadShort();
            }
            // Staff section.
            section.Staffs = ReadHeaderItems();
            for (int staff = 0; staff < section.Staffs; staff++)
            {
                ReadStaff(staff, section);
                if (staff < section.Staffs - 1) ReadShort();
            }
            // MusicBar section.
            itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadBarLine(section);
                if (j < itemCount - 1) ReadShort();
            }
            // Synthetic closing bar: repeatClose only, no time signature.
            var bar = new PtBar
            {
                RepeatClose = (lastBarData >> 5) == 4 ? lastBarData - 128 : 0,
            };
            section.GetPosition(section.GetNextPositionNumber()).AddComponent(bar);
        }

        private void ReadStaff(int staff, PtSection section)
        {
            Skip(5);
            for (int voice = 0; voice < 2; voice++)
            {
                int itemCount = ReadHeaderItems();
                for (int j = 0; j < itemCount; j++)
                {
                    ReadPosition(staff, voice, section);
                    if (j < itemCount - 1) ReadShort();
                }
            }
        }

        private void ReadPosition(int staff, int voice, PtSection section)
        {
            var beat = new PtBeat(staff, voice);
            int position = ReadByte();
            int beaming = ReadByte();
            beaming = beaming - 128 < 0 ? beaming : beaming - 128;
            ReadByte(); // discarded
            int data1 = ReadByte();
            ReadByte(); // discarded
            int data3 = ReadByte();
            int durationValue = ReadByte();

            int multiBarRest = 1;
            int complexCount = ReadByte();
            for (int i = 0; i < complexCount; i++)
            {
                int count = ReadShort();
                ReadByte();
                int type = ReadByte();
                if ((type & 0x08) != 0) multiBarRest = count;
            }

            int itemCount = ReadHeaderItems();
            for (int j = 0; j < itemCount; j++)
            {
                ReadNote(beat);
                if (j < itemCount - 1) ReadShort();
            }
            beat.MultiBarRest = itemCount == 0 ? multiBarRest : 1;
            beat.Vibrato = (data1 & 0x08) != 0 || (data1 & 0x10) != 0;
            beat.Grace = (data3 & 0x01) != 0;
            beat.Duration = durationValue;
            beat.Dotted = (data1 & 0x01) != 0;
            beat.DoubleDotted = (data1 & 0x02) != 0;
            beat.ArpeggioUp = (data1 & 0x20) != 0;
            beat.ArpeggioDown = (data1 & 0x40) != 0;
            // Tuplet: enters = beaming/8 + 1, times = beaming%8 + 1.
            beat.Enters = (beaming - beaming % 8) / 8 + 1;
            beat.Times = beaming % 8 + 1;

            section.GetPosition(position).AddComponent(beat);
        }

        private void ReadNote(PtBeat beat)
        {
            var note = new PtNote();
            int position = ReadByte();
            int simpleData = ReadShort();
            int symbolCount = ReadByte();
            for (int i = 0; i < symbolCount; i++)
            {
                ReadByte();
                ReadByte();
                int data3 = ReadByte();
                int data4 = ReadByte();
                // Last symbol wins (as in Java): bend code 101, slide code 100.
                note.Bend = data4 == 101 ? data3 / 16 + 1 : 0;
                note.Slide = data4 == 100;
            }
            note.Value = position & 0x1F; // fret
            note.String = ((position & 0xE0) >> 5) + 1;
            note.Tied = (simpleData & 0x01) != 0;
            note.Dead = (simpleData & 0x02) != 0;
            beat.AddNote(note);
        }

        private void ReadBarLine(PtSection section)
        {
            var bar = new PtBar();
            int position = ReadByte();
            int type = ReadByte();
            bar.RepeatStart = (type >> 5) == 3;
            bar.RepeatClose = (type >> 5) == 4 ? type - 128 : 0;
            ReadByte(); // key signature, discarded
            ReadTimeSignature(bar);
            ReadRehearsalSign();
            section.GetPosition(position).AddComponent(bar);
        }

        private void ReadTimeSignature(PtBar bar)
        {
            int data = ReadInt();
            ReadByte(); // measurePulses, discarded
            // Top byte packs numerator and denominator: numerator is the
            // high 5 bits + 1, denominator is 2^(low 3 bits).
            int top = data >> 24;
            bar.Numerator = (top - top % 8) / 8 + 1;
            bar.Denominator = (int)Math.Pow(2, top % 8);
        }

        private void ReadRehearsalSign()
        {
            ReadByte();
            ReadString();
        }

        private void ReadChord()
        {
            ReadShort(); // chordKey
            ReadByte();
            ReadShort(); // chordModification
            ReadByte();
            ReadByte();
            int stringCount = ReadByte();
            for (int j = 0; j < stringCount; j++)
                ReadByte(); // fret
        }

        private void ReadFloatingText()
        {
            ReadString();
            ReadInt(); // rect left
            ReadInt(); // top
            ReadInt(); // right
            ReadInt(); // bottom
            ReadByte();
            ReadFontSetting();
        }

        private void ReadFontSetting()
        {
            ReadString(); // font name
            ReadInt(); // pointSize
            ReadInt(); // weight
            ReadBool(); // italic
            ReadBool(); // underline
            ReadBool(); // strikeout
            ReadInt(); // color
        }

        private void ReadGuitarIn(PtTrack track)
        {
            int section = ReadShort();
            int staff = ReadByte();
            int position = ReadByte();
            Skip(1);
            int info = ReadByte();
            track.GetSection(section).GetPosition(position).AddComponent(new PtGuitarIn(staff, info));
        }

        private void ReadTempoMarker(PtTrack track)
        {
            int section = ReadShort();
            int position = ReadByte();
            int tempo = ReadShort();
            int data = ReadShort();
            ReadString(); // description, discarded
            int tripletFeel = MeasureHeader.TripletFeelNone;
            if ((data & 0x01) != 0) tripletFeel = MeasureHeader.TripletFeelEighth;
            else if ((data & 0x02) != 0) tripletFeel = MeasureHeader.TripletFeelSixteenth;
            if (tempo > 0)
                track.GetSection(section).GetPosition(position).AddComponent(new PtTempo(tempo, tripletFeel));
        }

        private void ReadSectionSymbol(PtTrack track)
        {
            int section = ReadShort();
            int position = ReadByte();
            int data = ReadInt();
            var symbol = new PtSymbol { EndNumber = data >> 16 };
            track.GetSection(section).GetPosition(position).AddComponent(symbol);
        }

        private void ReadDynamic()
        {
            ReadShort();
            ReadByte();
            ReadByte();
            ReadShort();
        }

        private void ReadDirection(PtSection section)
        {
            int position = ReadByte();
            int symbolCount = ReadByte();
            for (int i = 0; i < symbolCount; i++)
            {
                int data = ReadShort();
                section.GetPosition(position).AddComponent(
                    new PtDirection(data >> 8, (data & 0xC0) >> 6, data & 0x1F));
            }
        }

        private void ReadChordText()
        {
            ReadByte();
            ReadShort();
            ReadByte();
            ReadShort();
            ReadByte();
        }

        private void ReadRhythmSlash()
        {
            ReadByte();
            ReadByte();
            ReadInt();
        }
    }
}
