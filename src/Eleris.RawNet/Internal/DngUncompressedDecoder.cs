using System.Buffers;
using System.Buffers.Binary;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the uncompressed samples of a DNG raw image of 8 to 16 bits. The samples are stored in strips (bands of whole rows)
/// or in tiles. A row of a strip or of a tile starts on a byte boundary and holds its samples one after the other: 8 and 16 bit
/// samples are whole bytes (a 16 bit one in the byte order of the file); any other size is packed, most significant bit first,
/// even in a little-endian file. A tile on the right or at the bottom of the image is padded to the full tile size: what lies
/// outside the image is not read. When the file has a linearization table, it is applied to every sample (the first step of
/// the processing model of the DNG specification); a stored value beyond the end of the table takes the last entry.
/// </summary>
internal static class DngUncompressedDecoder
{
    private const int ChunkBytes = 1 << 20;

    /// <summary>
    /// Checks that the image can be decoded, before anything is allocated for it: its samples fit in an array, every strip or tile
    /// holds the rows it needs, and they do not overlap (so the bytes they hold are distinct bytes of the file, which bounds
    /// the work and the memory by the size of the file).
    /// </summary>
    public static void Check(RawStructure structure)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        CheckLayout(structure, out int acrossTiles);
        long across = acrossTiles;

        long rowBytes = UncompressedDecoder.RowBytes(layout.Width, structure.StoredBitsPerSample);
        for (int i = 0; i < structure.RawStrips.Count; i++)
        {
            long rows = Math.Min(layout.Height, metadata.ImageHeight - ((i / across) * layout.Height));
            if (structure.RawStrips[i].Length < rowBytes * rows)
            {
                throw new CorruptRawFileException($"A strip or tile of the raw image holds {structure.RawStrips[i].Length} bytes and needs {rowBytes * rows}", structure.RawStrips[i].Offset);
            }
        }

        CheckOverlap(structure);
    }

    /// <summary>Checks that the image fits an array and that the strips or tiles are as many as its size says; gives the number of tiles across.</summary>
    internal static void CheckLayout(RawStructure structure, out int across)
    {
        RawMetadata metadata = structure.Metadata;
        if ((long)metadata.ImageWidth * metadata.ImageHeight > Array.MaxLength)
        {
            throw new UnsupportedFormatException("The raw image has more samples than an array can hold.");
        }

        RawDataLayout layout = structure.Layout;
        if (layout.Width <= 0 || layout.Height <= 0)
        {
            throw new CorruptRawFileException("The strips or tiles of the raw image have no size");
        }

        across = Across(metadata.ImageWidth, layout);
        if (structure.RawStrips.Count != (long)across * Down(metadata.ImageHeight, layout))
        {
            throw new CorruptRawFileException("The strips or tiles of the raw image do not match its size");
        }
    }

    /// <summary>The strips or tiles must not overlap, so that the bytes they hold are distinct bytes of the file.</summary>
    internal static void CheckOverlap(RawStructure structure)
    {
        ByteRange[] sorted = [.. structure.RawStrips];
        Array.Sort(sorted, static (a, b) => a.Offset.CompareTo(b.Offset));
        long end = 0;
        foreach (ByteRange range in sorted)
        {
            if (range.Length > 0 && range.Offset < end)
            {
                throw new CorruptRawFileException("The strips or tiles of the raw image overlap", range.Offset);
            }

            end = Math.Max(end, range.Offset + range.Length);
        }
    }

    public static void Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken, int chunkBytes = ChunkBytes)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        int width = metadata.ImageWidth, height = metadata.ImageHeight, bits = structure.StoredBitsPerSample;
        int across = Across(width, layout);
        int rowBytes = checked((int)UncompressedDecoder.RowBytes(layout.Width, bits));
        int rowsPerChunk = Math.Min(layout.Height, Math.Max(1, chunkBytes / rowBytes));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(rowsPerChunk * rowBytes));
        try
        {
            for (int tile = 0; tile < structure.RawStrips.Count; tile++)
            {
                ByteRange range = structure.RawStrips[tile];
                int x0 = tile % across * layout.Width, y0 = tile / across * layout.Height;
                int tileWidth = Math.Min(layout.Width, width - x0), tileHeight = Math.Min(layout.Height, height - y0);
                for (int row = 0; row < tileHeight; row += rowsPerChunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int rows = Math.Min(rowsPerChunk, tileHeight - row);
                    source.ReadExactly(range.Offset + ((long)row * rowBytes), buffer.AsSpan(0, rows * rowBytes));
                    for (int r = 0; r < rows; r++)
                    {
                        Span<ushort> samples = destination.Slice(((y0 + row + r) * width) + x0, tileWidth);
                        Unpack(buffer.AsSpan(r * rowBytes, rowBytes), bits, structure.LittleEndian, samples);
                        if (structure.LinearizationTable is { } table)
                        {
                            Linearize(table, samples);
                        }
                    }
                }
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new CorruptRawFileException("The file ends inside the raw image", null, ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void Unpack(ReadOnlySpan<byte> row, int bits, bool littleEndian, Span<ushort> samples)
    {
        switch (bits)
        {
            case 8:
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = row[i];
                }

                break;
            case 16:
                for (int i = 0; i < samples.Length; i++)
                {
                    ReadOnlySpan<byte> pair = row.Slice(i * 2, 2);
                    samples[i] = littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(pair) : BinaryPrimitives.ReadUInt16BigEndian(pair);
                }

                break;
            default:
                UncompressedDecoder.Unpack(row, bits, samples);
                break;
        }
    }

    internal static void Linearize(ushort[] table, Span<ushort> samples)
    {
        int last = table.Length - 1;
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = table[Math.Min(samples[i], last)];
        }
    }

    internal static int Across(int width, RawDataLayout layout) => (int)(((long)width + layout.Width - 1) / layout.Width);

    private static int Down(int height, RawDataLayout layout) => (int)(((long)height + layout.Height - 1) / layout.Height);
}
