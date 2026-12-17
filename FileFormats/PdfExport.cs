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

// KordTab Editor — PDF export of the score as tablature.
//
// A hand-rolled PDF writer with no NuGet dependency: a real, valid PDF
// with the song title, one ASCII-tab staff system per group of measures
// per track (chord names above, lyrics below), using only the built-in
// PDF core fonts (Helvetica / Courier). It is a readable printout of
// the tab, not a typeset score.
//
// PDF structure: A4 pages, catalog/pages/fonts/content streams, xref
// table written by hand. Text is Latin-1 (chars outside it become '?').

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KordTab.Models;

namespace KordTab.FileFormats;

/// <summary>Options for <see cref="PdfExport"/>.</summary>
public sealed class PdfExportOptions
{
    /// <summary>Measures per tab staff system. Default 2.</summary>
    public int MeasuresPerSystem { get; set; } = 2;
    /// <summary>Print chord names above the staff. Default true.</summary>
    public bool IncludeChordNames { get; set; } = true;
    /// <summary>Print lyric lines below the staff. Default true.</summary>
    public bool IncludeLyrics { get; set; } = true;
}

/// <summary>Dependency-free PDF export: the song as tablature (ASCII tab staffs).</summary>
public static class PdfExport
{
    private const float PageWidth = 595;  // A4
    private const float PageHeight = 842;
    private const float Margin = 40;

    private const int CharsPerMeasure = 48;

    public static byte[] ToBytes(Song song, PdfExportOptions? options = null)
    {
        using var stream = new MemoryStream();
        Write(song, stream, options);
        return stream.ToArray();
    }

    public static void Write(Song song, Stream output, PdfExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new PdfExportOptions();

        var lines = BuildLines(song, options);
        var pages = Paginate(lines);
        WritePdf(output, pages);
    }

    /// <summary>
    /// The same lines and pagination <see cref="Write"/> produces, as
    /// plain text per page — used by the Print Preview window, so the
    /// preview shows exactly what the PDF export writes.
    /// </summary>
    public static List<List<string>> PaginateTextLines(Song song, PdfExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        options ??= new PdfExportOptions();
        var lines = BuildLines(song, options);
        var pages = Paginate(lines);
        var result = new List<List<string>>(pages.Count);
        foreach (var page in pages)
        {
            var texts = new List<string>(page.Count);
            foreach (var line in page) texts.Add(line.Text);
            result.Add(texts);
        }
        return result;
    }

    // ---- Document content (lines of text with a font and size) ----

    private sealed record PdfLine(string Text, string Font, float Size, float Leading);

    private static List<PdfLine> BuildLines(Song song, PdfExportOptions options)
    {
        var lines = new List<PdfLine>();
        string title = string.IsNullOrWhiteSpace(song.Name) ? "Untitled" : song.Name;
        lines.Add(new PdfLine(title, "F2", 16, 22));
        var subtitle = new List<string>();
        if (!string.IsNullOrWhiteSpace(song.Artist)) subtitle.Add(song.Artist);
        if (!string.IsNullOrWhiteSpace(song.Album)) subtitle.Add(song.Album);
        if (subtitle.Count > 0) lines.Add(new PdfLine(string.Join(" — ", subtitle), "F1", 10, 14));
        lines.Add(new PdfLine("", "F1", 10, 6));

        int measuresPerSystem = Math.Max(1, options.MeasuresPerSystem);
        foreach (var track in song.Tracks)
        {
            lines.Add(new PdfLine(track.Name + (track.IsPercussion() ? " (drums)" : ""), "F2", 12, 16));
            if (track.Strings.Count > 0 && !track.IsPercussion())
            {
                var tuning = new List<string>();
                foreach (var s in track.Strings) tuning.Add(MidiNoteName(s.Value));
                lines.Add(new PdfLine("Tuning: " + string.Join(" ", tuning), "F1", 9, 12));
            }
            for (int first = 0; first < track.Measures.Count; first += measuresPerSystem)
            {
                int count = Math.Min(measuresPerSystem, track.Measures.Count - first);
                var system = RenderSystem(track, first, count, options);
                foreach (var line in system) lines.Add(new PdfLine(line, "F3", 8, 10));
                lines.Add(new PdfLine("", "F1", 8, 6));
            }
            if (options.IncludeLyrics && LyricsHelper.HasLyrics(track))
            {
                lines.Add(new PdfLine("Lyrics (from measure " + track.Lyrics.From + "):", "F2", 10, 13));
                foreach (var lyricLine in LyricsHelper.GetLines(track))
                    lines.Add(new PdfLine(lyricLine, "F1", 9, 12));
                lines.Add(new PdfLine("", "F1", 9, 6));
            }
        }
        return lines;
    }

    /// <summary>One staff system as monospace text lines: chord names, one line per string, lyrics.</summary>
    private static List<string> RenderSystem(Track track, int firstMeasure, int count, PdfExportOptions options)
    {
        int stringCount = Math.Max(1, track.StringCount);
        int width = count * (CharsPerMeasure + 1) + 1;
        var chordLine = new char[width];
        var staff = new char[stringCount][];
        for (int s = 0; s < stringCount; s++)
        {
            staff[s] = new char[width];
            Array.Fill(staff[s], '-');
        }
        var lyricsLine = new char[width];
        Array.Fill(chordLine, ' ');
        Array.Fill(lyricsLine, ' ');

        for (int m = 0; m < count; m++)
        {
            var measure = track.Measures[firstMeasure + m];
            int measureX = m * (CharsPerMeasure + 1);
            staff[0][measureX] = '|';
            for (int s = 0; s < stringCount; s++) staff[s][measureX] = '|';
            // Measure number above the barline.
            string number = (firstMeasure + m + 1).ToString();
            for (int i = 0; i < number.Length && measureX + i < width; i++)
                chordLine[measureX + i] = number[i];

            long measureLength = Math.Max(1, measure.GetLength());
            foreach (var beat in measure.Beats)
            {
                int x = measureX + 1 + (int)((beat.EffectiveStart - measure.Start) * (CharsPerMeasure - 2) / measureLength);
                if (options.IncludeChordNames && beat.Chord != null && beat.Chord.Name.Length > 0)
                {
                    for (int i = 0; i < beat.Chord.Name.Length && x + i < width; i++)
                        chordLine[x + i] = beat.Chord.Name[i];
                }
                foreach (var voice in beat.Voices)
                {
                    if (voice is null) continue;
                    foreach (var note in voice.Notes)
                    {
                        int line = note.String - 1;
                        if (line < 0 || line >= stringCount) continue;
                        string fret = note.Effect.DeadNote ? "x" : note.Value.ToString();
                        for (int i = 0; i < fret.Length && x + i < width; i++)
                            staff[line][x + i] = fret[i];
                    }
                }
            }
            int endX = measureX + CharsPerMeasure;
            if (endX < width)
                for (int s = 0; s < stringCount; s++) staff[s][endX] = '|';
            if (options.IncludeLyrics)
            {
                string lyric = LyricsHelper.GetLineForMeasure(track, firstMeasure + m + 1);
                for (int i = 0; i < lyric.Length && measureX + 1 + i < width; i++)
                    lyricsLine[measureX + 1 + i] = lyric[i];
            }
        }

        var result = new List<string> { new string(chordLine).TrimEnd() };
        foreach (var line in staff) result.Add(new string(line).TrimEnd());
        if (options.IncludeLyrics && new string(lyricsLine).Trim().Length > 0)
            result.Add(new string(lyricsLine).TrimEnd());
        return result;
    }

    private static string MidiNoteName(int midi)
    {
        string[] names = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
        return names[midi % 12] + (midi / 12 - 1);
    }

    private static List<List<PdfLine>> Paginate(List<PdfLine> lines)
    {
        var pages = new List<List<PdfLine>>();
        var current = new List<PdfLine>();
        float y = PageHeight - Margin;
        foreach (var line in lines)
        {
            if (y - line.Leading < Margin && current.Count > 0)
            {
                pages.Add(current);
                current = new List<PdfLine>();
                y = PageHeight - Margin;
            }
            current.Add(line);
            y -= line.Leading;
        }
        if (current.Count > 0) pages.Add(current);
        if (pages.Count == 0) pages.Add(new List<PdfLine>());
        return pages;
    }

    // ---- Minimal PDF writer ----

    private static void WritePdf(Stream output, List<List<PdfLine>> pages)
    {
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        var offsets = new List<long>();
        long position = 0;

        void WriteRaw(string text)
        {
            var bytes = Encoding.Latin1.GetBytes(text);
            writer.Flush();
            output.Write(bytes, 0, bytes.Length);
            position += bytes.Length;
        }

        void WriteLine(string text) => WriteRaw(text + "\n");

        WriteLine("%PDF-1.4");
        WriteRaw("%\xe2\xe3\xcf\xd3\n"); // binary marker comment

        // Object numbering: 1 catalog, 2 pages, 3/4/5 fonts, then 2 per page.
        int fontHelvetica = 3, fontBold = 4, fontCourier = 5;
        int pageCount = pages.Count;
        int FirstPageObject(int pageIndex) => 6 + pageIndex * 2;
        int FirstContentObject(int pageIndex) => 7 + pageIndex * 2;

        void BeginObject(int number)
        {
            offsets.Add(position);
            WriteLine(number + " 0 obj");
        }

        BeginObject(1);
        WriteLine("<< /Type /Catalog /Pages 2 0 R >>");
        WriteLine("endobj");

        BeginObject(2);
        var kids = new StringBuilder("[");
        for (int i = 0; i < pageCount; i++) kids.Append(FirstPageObject(i)).Append(" 0 R ");
        kids.Append(']');
        WriteLine("<< /Type /Pages /Kids " + kids + " /Count " + pageCount + " >>");
        WriteLine("endobj");

        BeginObject(fontHelvetica);
        WriteLine("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        WriteLine("endobj");
        BeginObject(fontBold);
        WriteLine("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        WriteLine("endobj");
        BeginObject(fontCourier);
        WriteLine("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>");
        WriteLine("endobj");

        for (int p = 0; p < pageCount; p++)
        {
            var content = new StringBuilder();
            float y = PageHeight - Margin;
            foreach (var line in pages[p])
            {
                y -= line.Leading;
                if (line.Text.Length == 0) continue;
                content.Append("BT /").Append(line.Font).Append(' ')
                    .Append(line.Size.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(" Tf ").Append(Margin.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(' ').Append(y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(" Td (").Append(Escape(line.Text)).Append(") Tj ET\n");
            }
            byte[] contentBytes = Encoding.Latin1.GetBytes(content.ToString());

            BeginObject(FirstPageObject(p));
            WriteLine("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + PageWidth + " " + PageHeight + "]");
            WriteLine("   /Resources << /Font << /F1 " + fontHelvetica + " 0 R /F2 " + fontBold + " 0 R /F3 " + fontCourier + " 0 R >> >>");
            WriteLine("   /Contents " + FirstContentObject(p) + " 0 R >>");
            WriteLine("endobj");

            BeginObject(FirstContentObject(p));
            WriteLine("<< /Length " + contentBytes.Length + " >>");
            WriteLine("stream");
            writer.Flush();
            output.Write(contentBytes, 0, contentBytes.Length);
            position += contentBytes.Length;
            WriteLine("\nendstream");
            WriteLine("endobj");
        }

        long xrefPosition = position;
        int objectCount = 6 + pageCount * 2;
        WriteLine("xref");
        WriteLine("0 " + objectCount);
        WriteLine("0000000000 65535 f ");
        for (int i = 1; i < objectCount; i++)
        {
            long offset = i - 1 < offsets.Count ? offsets[i - 1] : 0;
            WriteLine(offset.ToString("D10") + " 00000 n ");
        }
        WriteLine("trailer");
        WriteLine("<< /Size " + objectCount + " /Root 1 0 R >>");
        WriteLine("startxref");
        WriteLine(xrefPosition.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteLine("%%EOF");
        writer.Flush();
    }

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '(' or ')' or '\\') sb.Append('\\');
            sb.Append(c < 256 ? c : '?');
        }
        return sb.ToString();
    }
}
