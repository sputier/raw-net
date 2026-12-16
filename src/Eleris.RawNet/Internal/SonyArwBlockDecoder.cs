using System.Buffers;
using System.Buffers.Binary;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the block format of Sony ARW files (TIFF compression 32767, one strip of exactly one byte per pixel). The facts of the
/// format it relies on, all observed on camera files (the image is smooth, the two greens of a pattern have the same mean, the
/// dark margin sits on the recorded black level, and the saturated pixels reach the recorded white level):
/// <list type="bullet">
/// <item>A row takes as many bytes as it has pixels and is cut in blocks of 16 bytes, one block per 16 pixels. The size of the
/// image is a multiple of 32 pixels wide.</item>
/// <item>The pixels of a block are not neighbours: a group of 32 pixels of a row is stored as two blocks, the first one holding
/// the pixels at the even columns of the group and the second one those at the odd columns, in order.</item>
/// <item>A block is read as a little-endian bit stream, least significant bit first. It starts with 11 bits for the largest
/// value of the block, 11 bits for the smallest, 4 bits for the position (0 to 15) of the largest and 4 bits for the position of
/// the smallest (30 bits; two bits are unused). The other 14 pixels follow, in order, 7 bits each (14 * 7 = 98 bits, so a block
/// has 128 bits).</item>
/// <item>The 7 bit value is a difference from the smallest value of the block, in units of 2^s: s is the smallest number in 0 to 4
/// such that 128 * 2^s is more than the largest minus the smallest value (it is 4 when none is). The pixel is the smallest value
/// plus the difference shifted left by s, at most 2047; the pixels at the recorded positions of the largest and of the smallest
/// have those values. When both positions are the same, it is the largest.</item>
/// <item>The result is an 11 bit value. The tag 0x7010 of the directory of the raw image holds four knee points, in 14 bit units.
/// A tone curve over the indices 0 to 4095 starts at 0 and rises by 1 per index up to the first knee divided by 4, then by 2
/// up to the second knee divided by 4, then by 4, then by 8 and, after the last knee, by 16. The sample is the value of the curve
/// at twice the decoded value, which is a linear 14 bit sample (the black and white levels of the file are in these units whatever
/// the bits tag says: that tag says 12 for many bodies); a value above 16383 is set to 16383.</item>
/// </list>
/// </summary>
internal static class SonyArwBlockDecoder
{
    /// <summary>The number of pixels of a block.</summary>
    public const int BlockPixels = 16;

    /// <summary>The number of pixels in a group of two blocks: the width of the image is a multiple of it.</summary>
    public const int GroupWidth = 32;

    /// <summary>The size of the decoded samples.</summary>
    public const int OutputBits = 14;

    private const int ChunkBytes = 1 << 20;
    private const int ValueMask = 0x7FF;
    private const int DeltaBits = 7;
    private const int HeaderBits = 30;
    private const int MaxValue = (1 << OutputBits) - 1;
    private const int TableSize = 2048;

    /// <summary>
    /// Builds the table that maps a decoded 11 bit value to a 14 bit sample from the four knee points of the tag 0x7010; null when
    /// they cannot be knee points (they do not rise, or they are all zero).
    /// </summary>
    public static ushort[]? BuildToneTable(ReadOnlySpan<int> knees)
    {
        if (knees.Length != 4)
        {
            return null;
        }

        Span<int> limits = stackalloc int[6];
        limits[0] = 0;
        limits[5] = 4095;
        for (int i = 0; i < 4; i++)
        {
            limits[i + 1] = knees[i] >> 2;
            if (knees[i] is < 0 or > MaxValue || limits[i + 1] < limits[i])
            {
                return null;
            }
        }

        if (limits[4] == 0)
        {
            return null;
        }

        var table = new ushort[TableSize];
        int curve = 0, segment = 0;
        for (int index = 1; index <= (TableSize - 1) * 2; index++)
        {
            while (segment < 4 && index > limits[segment + 1])
            {
                segment++;
            }

            curve += 1 << segment;
            if ((index & 1) == 0)
            {
                table[index >> 1] = (ushort)Math.Min(curve, MaxValue);
            }
        }

        return table;
    }

    /// <summary>Decodes the image into <paramref name="destination"/>, which holds <c>ImageWidth * ImageHeight</c> samples.</summary>
    public static void Decode(ByteSource source, RawStructure structure, ushort[] table, Span<ushort> destination, CancellationToken cancellationToken, int chunkBytes = ChunkBytes)
    {
        RawMetadata metadata = structure.Metadata;
        int width = metadata.ImageWidth, height = metadata.ImageHeight;
        ByteRange strip = structure.RawStrips[0];
        int rowsPerChunk = Math.Min(height, Math.Max(1, chunkBytes / width));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(rowsPerChunk * width));
        try
        {
            for (int row = 0; row < height; row += rowsPerChunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rows = Math.Min(rowsPerChunk, height - row);
                source.ReadExactly(strip.Offset + ((long)row * width), buffer.AsSpan(0, rows * width));
                for (int r = 0; r < rows; r++)
                {
                    DecodeRow(buffer.AsSpan(r * width, width), table, destination.Slice((row + r) * width, width));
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

    /// <summary>Decodes one row of <c>row.Length</c> bytes (a multiple of 32) into as many samples.</summary>
    internal static void DecodeRow(ReadOnlySpan<byte> row, ushort[] table, Span<ushort> samples)
    {
        Span<int> values = stackalloc int[BlockPixels];
        for (int block = 0; block < row.Length / BlockPixels; block++)
        {
            DecodeBlock(row.Slice(block * BlockPixels, BlockPixels), values);

            // Block 2g holds the even columns of the group g of 32 pixels, block 2g + 1 the odd ones.
            int column = ((block >> 1) * GroupWidth) + (block & 1);
            for (int i = 0; i < BlockPixels; i++)
            {
                samples[column + (2 * i)] = table[values[i]];
            }
        }
    }

    private static void DecodeBlock(ReadOnlySpan<byte> block, Span<int> values)
    {
        ulong low = BinaryPrimitives.ReadUInt64LittleEndian(block);
        ulong high = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);
        int max = (int)(low & ValueMask);
        int min = (int)((low >> 11) & ValueMask);
        int maxIndex = (int)((low >> 22) & 0xF);
        int minIndex = (int)((low >> 26) & 0xF);
        int shift = 0;
        while (shift < 4 && (0x80 << shift) <= max - min)
        {
            shift++;
        }

        int position = HeaderBits;
        for (int i = 0; i < BlockPixels; i++)
        {
            if (i == maxIndex)
            {
                values[i] = max;
            }
            else if (i == minIndex)
            {
                values[i] = min;
            }
            else
            {
                // With both extremes at one position the block has bits for 13 other pixels only: the last one has none and takes the smallest value.
                int delta = position >= 128 ? 0 : position < 64
                    ? (int)(((low >> position) | (position > 64 - DeltaBits ? high << (64 - position) : 0)) & 0x7F)
                    : (int)((high >> (position - 64)) & 0x7F);
                values[i] = Math.Min(min + (delta << shift), ValueMask);
                position += DeltaBits;
            }
        }
    }
}
