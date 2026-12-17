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

// KordTab Editor — the GP6 .gpx container (BCFS / BCFZ).
//
// A .gpx file is a tiny sector filesystem, optionally bit-compressed.
// Ported from the reference module's v6 GPXFileSystem/GPXByteBuffer:
//   header int32 (little-endian) 1397113666 = "BCFS": the remaining
//     bytes are the filesystem image directly;
//   header 1514554178 = "BCFZ": the remaining bytes are a bitstream
//     that decompresses into a BCFS image.
// BCFS: 0x1000-byte sectors. An index entry's fields all sit 4 bytes
// past the sector start: a sector whose int32 at +4 is 2 is a file
// index entry (name at +8, size at +0x90, NUL-terminated int32 block
// list at +0x98). A file's content begins 4 bytes into its FIRST data
// sector and runs contiguously from there across the listed sectors —
// later sectors contribute all their bytes, with no per-sector skip
// (measured on real files: text flows intact across sector
// boundaries; the 4-byte offset applies once, at the extent start).
// (The reference reader's unshifted offsets describe its own reader's
// view; real GP6 files are shifted by the 4-byte prefix throughout,
// and the unshifted reading opens no real .gpx file.) The entry scan
// walks sectors in ascending order behind a covered-sector set, so a
// file's block list can neither re-trigger an entry (the reference's
// mutated scan offset could, on crafted input) nor jump the scan
// past a later entry.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace KordTab.FileFormats;

/// <summary>MSB-first bit reader over a byte buffer, mirroring the
/// reference's GPXByteBuffer (including readBit returning -1 past the
/// end without advancing).</summary>
internal sealed class GpxByteBuffer
{
    private readonly byte[] _buffer;
    private int _position; // in bits

    public GpxByteBuffer(byte[] buffer)
    {
        _buffer = buffer;
    }

    public int Length => _buffer.Length;

    /// <summary>Consumed bytes (bit position / 8).</summary>
    public int Offset() => _position / 8;

    /// <summary>Consumed bits. The decompressor's progress check
    /// compares this, not <see cref="Offset"/>: a well-formed stream
    /// can contain zero-length runs whose iterations consume bits
    /// without crossing a byte boundary, and a byte-granularity
    /// check mistakes those for a stall.</summary>
    public int BitPosition => _position;

    public bool End() => Offset() >= Length;

    public int ReadBit()
    {
        int byteIndex = _position / 8;
        int byteOffset = 7 - (_position % 8);
        if (byteIndex >= 0 && byteIndex < _buffer.Length)
        {
            int bit = (_buffer[byteIndex] >> byteOffset) & 1;
            _position++;
            return bit;
        }
        return -1;
    }

    /// <summary>Reads <paramref name="count"/> bits, first bit read is
    /// the most significant.</summary>
    public int ReadBits(int count)
    {
        int bits = 0;
        for (int i = count - 1; i >= 0; i--)
            bits |= ReadBit() << i;
        return bits;
    }

    /// <summary>Reads <paramref name="count"/> bits, first bit read is
    /// the least significant.</summary>
    public int ReadBitsReversed(int count)
    {
        int bits = 0;
        for (int i = 0; i < count; i++)
            bits |= ReadBit() << i;
        return bits;
    }

    public byte[] ReadBytes(int count)
    {
        var bytes = new byte[count];
        for (int i = 0; i < count; i++)
            bytes[i] = (byte)ReadBits(8);
        return bytes;
    }
}

/// <summary>An in-memory BCFS filesystem: named byte blobs extracted
/// from a .gpx container image.</summary>
internal sealed class GpxFileSystem
{
    public const int HeaderBcfs = 1397113666; // "BCFS"
    public const int HeaderBcfz = 1514554178; // "BCFZ"

    private const int SectorSize = 0x1000;

    /// <summary>The 4-byte shift inside a BCFS sector: index-entry
    /// fields sit this far past the sector start, and a file's content
    /// stream begins this far into its first data sector.</summary>
    private const int SectorPrefix = 4;

    public sealed class GpxFile
    {
        public GpxFile(string fileName, byte[] bytes)
        {
            FileName = fileName;
            Bytes = bytes;
        }

        public string FileName { get; }
        public byte[] Bytes { get; }
    }

    private readonly List<GpxFile> _files = new();

    public IReadOnlyList<GpxFile> Files => _files;

    public GpxFile? GetFile(string fileName)
    {
        foreach (var file in _files)
            if (file.FileName == fileName) return file;
        return null;
    }

    /// <summary>Loads a container whose first 4 bytes were already read
    /// as <paramref name="header"/>; <paramref name="rest"/> is everything
    /// after them (the reference's GPXInputStream contract).</summary>
    public static GpxFileSystem Load(int header, byte[] rest)
    {
        var fs = new GpxFileSystem();
        if (header == HeaderBcfs)
        {
            fs.LoadBcfs(rest);
        }
        else if (header == HeaderBcfz)
        {
            fs.LoadBcfs(DecompressBcfz(rest));
        }
        return fs;
    }

    /// <summary>Absolute ceiling for a decompressed BCFS image. Real
    /// GP6 containers are a few MB; this only exists so a crafted
    /// header can't make the decompressor grow output without bound.
    /// </summary>
    private const int MaxBcfsLength = 256 * 1024 * 1024;

    private static byte[] DecompressBcfz(byte[] compressed)
    {
        var srcBuffer = new GpxByteBuffer(compressed);
        int expectLength = GetInt(srcBuffer.ReadBytes(4), 0);
        if (expectLength < 0 || expectLength > MaxBcfsLength)
            throw new InvalidDataException($"BCFZ header claims an implausible decompressed size ({expectLength}).");

        // The loop is bounded by the OUTPUT length (the expected size),
        // never by the input offset: a crafted stream can otherwise
        // keep producing output long after its input position passes
        // the claimed size, growing memory without limit. Every
        // iteration must also make progress (consume input or produce
        // output) — a stalled iteration means a corrupt stream, and
        // looping on it hangs forever.
        var output = new List<byte>(expectLength > 0 ? Math.Min(expectLength, 1 << 20) : 0);
        while (!srcBuffer.End() && output.Count < expectLength)
        {
            int countBefore = output.Count;
            int bitsBefore = srcBuffer.BitPosition;
            int flag = srcBuffer.ReadBits(1);
            if (flag == 1)
            {
                int bits = srcBuffer.ReadBits(4);
                int offs = srcBuffer.ReadBitsReversed(bits);
                int size = srcBuffer.ReadBitsReversed(bits);

                // Byte-by-byte overlapping copy over the live output:
                // a byte written by this copy is immediately visible
                // as the source of its later bytes (real streams use
                // runs longer than the offset). A snapshot copy with
                // the count capped at the offset decodes real files
                // short — bend.gpx came out 1 byte under its true
                // decompressed size (73,731 vs 73,732).
                int pos = output.Count - offs;
                for (int i = 0; i < size && output.Count < expectLength; i++)
                {
                    int src = pos + i;
                    output.Add(src >= 0 && src < output.Count ? output[src] : (byte)0);
                }
            }
            else
            {
                int size = srcBuffer.ReadBitsReversed(2);
                for (int i = 0; i < size && output.Count < expectLength; i++)
                    output.Add((byte)srcBuffer.ReadBits(8));
            }
            if (output.Count == countBefore && srcBuffer.BitPosition == bitsBefore)
                throw new InvalidDataException("BCFZ stream made no progress; the container is corrupt.");
        }
        return output.ToArray();
    }

    private void LoadBcfs(byte[] bcfsBytes)
    {
        // The scan walks sectors in ascending order and never lets a
        // file's block walk move it: every sector an entry or a block
        // list claims is marked covered and skipped as an entry
        // candidate. The earlier scheme resumed the scan at the
        // furthest sector a block walk reached (itself a fix for a
        // crafted backwards block list re-scanning an entry forever),
        // but that could jump PAST a later entry whose
        // sector number was lower than the furthest data block — a
        // well-formed interleaved image lost that file. The covered
        // set keeps both properties: no sector
        // is ever scanned twice, and no unclaimed entry is skipped.
        int sectorCount = bcfsBytes.Length / SectorSize + 1;
        var covered = new HashSet<int>();
        for (int sector = 1; sector * SectorSize + 3 < bcfsBytes.Length; sector++)
        {
            if (covered.Contains(sector)) continue;
            int offset = sector * SectorSize;
            // The entry-type marker sits past the sector's 4-byte
            // leading field; so do the name, size and block list.
            if (GetInt(bcfsBytes, offset + SectorPrefix) != 2) continue;
            covered.Add(sector);
            {
                int indexFileName = offset + SectorPrefix + 4;
                int indexFileSize = offset + SectorPrefix + 0x8C;
                int indexOfBlock = offset + SectorPrefix + 0x94;

                // Read the declared size FIRST and bound everything
                // by it: a file inside the image cannot be
                // larger than the image, and the block walk must stop
                // once the declared size is assembled — the block list
                // may repeat block numbers, so a walk bounded only by
                // the sector count could assemble gigabytes from a
                // small crafted image.
                int fileSize = GetInt(bcfsBytes, indexFileSize);
                if (fileSize < 0 || fileSize > bcfsBytes.Length) continue;
                long maxContent = (long)fileSize + SectorPrefix;

                using var fileBytes = new MemoryStream();
                int block = 0;
                int blockCount = 0;
                while (blockCount < sectorCount
                       && fileBytes.Length < maxContent
                       && (block = GetInt(bcfsBytes, indexOfBlock + (4 * blockCount++))) != 0)
                {
                    if (block < 0 || block >= sectorCount) break;
                    covered.Add(block);
                    byte[] sectorBytes = GetBytes(bcfsBytes, block * SectorSize, SectorSize);
                    fileBytes.Write(sectorBytes, 0, sectorBytes.Length);
                }

                byte[] content = fileBytes.ToArray();
                // The content stream starts SectorPrefix bytes into
                // the assembled sectors (the first data sector's
                // leading field) and is contiguous from there.
                if (content.Length >= fileSize + SectorPrefix)
                {
                    _files.Add(new GpxFile(
                        GetString(bcfsBytes, indexFileName, 127),
                        GetBytes(content, SectorPrefix, fileSize)));
                }
            }
        }
    }

    private static byte[] GetBytes(byte[] bytes, int offset, int length)
    {
        var result = new byte[length];
        for (int i = 0; i < length; i++)
            result[i] = offset + i >= 0 && offset + i < bytes.Length ? bytes[offset + i] : (byte)0;
        return result;
    }

    private static string GetString(byte[] bytes, int offset, int length)
    {
        byte[] slice = GetBytes(bytes, offset, length);
        int count = 0;
        while (count < slice.Length && slice[count] != 0) count++;
        return Encoding.ASCII.GetString(slice, 0, count);
    }

    private static int GetInt(byte[] bytes, int offset)
    {
        // Out-of-range reads yield 0 (the reference throws and the read
        // fails; 0 also terminates a block list, which is the only
        // place an overrun can occur in a well-formed container).
        if (offset < 0 || offset + 3 >= bytes.Length) return 0;
        return bytes[offset]
            | (bytes[offset + 1] << 8)
            | (bytes[offset + 2] << 16)
            | (bytes[offset + 3] << 24);
    }
}
