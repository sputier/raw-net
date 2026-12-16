using System.Buffers;
using System.Buffers.Binary;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes a raw image whose samples are stored as they are. The facts of the format it relies on (observed on real files of
/// Nikon bodies, big-endian and little-endian):
/// <list type="bullet">
/// <item>12 bit samples are packed: the samples of a row follow one another, most significant bit first and without padding
/// between them (two samples take three bytes, the first in the first byte and the high nibble of the second), and each row
/// starts on a byte boundary. The packing does not depend on the byte order of the file.</item>
/// <item>14 bit samples are not packed: each takes a 16 bit word, in the byte order of the TIFF header of the file, and the two
/// high bits are zero. A row is <c>width</c> times two bytes.</item>
/// <item>The strips hold whole rows one after the other and are read as one continuous run of bytes.</item>
/// </list>
/// </summary>
internal static class UncompressedDecoder
{
    private const int ChunkBytes = 1 << 20;

    /// <summary>The sample sizes that are decoded.</summary>
    public static bool IsSupported(int bitsPerSample) => bitsPerSample is 12 or 14;

    /// <summary>
    /// True for the Coolpix bodies whose uncompressed raw image was seen stored as two fields, the even rows then the odd rows (the
    /// decoded rows are not the rows of the sensor: the picture shows twice, squashed, one above the other), which the library does
    /// not reorder. These bodies are named "E" and a number (E5700, E8400, E8800), with or without "COOLPIX" and "NIKON".
    /// </summary>
    public static bool IsFieldSequential(string model)
    {
        ReadOnlySpan<char> name = model.AsSpan().Trim();
        name = name.StartsWith("NIKON ", StringComparison.OrdinalIgnoreCase) ? name[6..].TrimStart() : name;
        name = name.StartsWith("COOLPIX ", StringComparison.OrdinalIgnoreCase) ? name[8..].TrimStart() : name;
        return name.Length is >= 4 and <= 5 && (name[0] is 'E' or 'e') && name[1..].IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>The size in bytes of a row of <paramref name="width"/> samples packed as TIFF packs them (the rule of a DNG).</summary>
    public static long RowBytes(int width, int bitsPerSample) => (((long)width * bitsPerSample) + 7) / 8;

    /// <summary>The size in bytes of a row of <paramref name="width"/> samples of a NEF: 14 bit samples take a 16 bit word each.</summary>
    public static long NefRowBytes(int width, int bitsPerSample) => bitsPerSample == 14 ? (long)width * 2 : RowBytes(width, bitsPerSample);

    /// <summary>
    /// The layout is chosen from the sample size, so the strips must hold what that layout needs: the rows, plus at most a few rows
    /// of padding after the last one (a strip is a whole number of rows). A size that fits another layout (12 bit samples stored as
    /// words, 14 bit samples packed) is refused rather than read wrongly.
    /// </summary>
    public static void CheckLayoutFits(RawStructure structure)
    {
        RawMetadata metadata = structure.Metadata;
        long rowBytes = NefRowBytes(metadata.ImageWidth, metadata.BitsPerSample), total = 0;
        foreach (ByteRange strip in structure.RawStrips)
        {
            total += strip.Length;
        }

        long excess = total - (rowBytes * metadata.ImageHeight);
        if (excess > MaxPaddingRows * rowBytes)
        {
            throw new UnsupportedFormatException($"The strips of the raw image hold {total} bytes, which is not what {metadata.BitsPerSample} bit samples stored as the library knows them take; the layout is not known.");
        }
    }

    private const int MaxPaddingRows = 16;

    /// <summary>
    /// Checks that the image can be decoded, before anything is allocated for it: its samples fit in an array, its strips do not
    /// overlap (so the bytes they hold are distinct bytes of the file) and they hold at least <c>minimumBytes</c> (what the image needs at the very least, which bounds what is allocated by the size of the file).
    /// </summary>
    public static void CheckStrips(RawStructure structure, long? minimumBytes = null)
    {
        RawMetadata metadata = structure.Metadata;
        if ((long)metadata.ImageWidth * metadata.ImageHeight > Array.MaxLength)
        {
            throw new UnsupportedFormatException("The raw image has more samples than an array can hold.");
        }

        if (NefRowBytes(metadata.ImageWidth, metadata.BitsPerSample) > int.MaxValue)
        {
            throw new UnsupportedFormatException("A row of the raw image is too long.");
        }

        long needed = minimumBytes ?? NefRowBytes(metadata.ImageWidth, metadata.BitsPerSample) * metadata.ImageHeight;
        ByteRange[] sorted = [.. structure.RawStrips];
        Array.Sort(sorted, static (a, b) => a.Offset.CompareTo(b.Offset));
        long available = 0, end = 0;
        foreach (ByteRange strip in sorted)
        {
            if (strip.Length > 0 && strip.Offset < end)
            {
                throw new CorruptRawFileException("The strips of the raw image overlap", strip.Offset);
            }

            end = Math.Max(end, strip.Offset + strip.Length);
            available += strip.Length;
        }

        if (available < needed)
        {
            throw new CorruptRawFileException($"The raw image needs {needed} bytes and its strips hold {available}");
        }
    }

    public static void Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken, int chunkBytes = ChunkBytes)
    {
        RawMetadata metadata = structure.Metadata;
        int width = metadata.ImageWidth, height = metadata.ImageHeight, bits = metadata.BitsPerSample;
        int rowBytes = checked((int)NefRowBytes(width, bits));
        int rowsPerChunk = Math.Min(height, Math.Max(1, chunkBytes / rowBytes));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(rowsPerChunk * rowBytes));
        try
        {
            var stream = new StripStream(source, structure.RawStrips);
            for (int row = 0; row < height; row += rowsPerChunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rows = Math.Min(rowsPerChunk, height - row);
                stream.ReadExactly(buffer.AsSpan(0, rows * rowBytes));
                for (int r = 0; r < rows; r++)
                {
                    ReadOnlySpan<byte> bytes = buffer.AsSpan(r * rowBytes, rowBytes);
                    Span<ushort> samples = destination.Slice((row + r) * width, width);
                    if (bits == 14)
                    {
                        UnpackWords(bytes, structure.LittleEndian, bits, samples);
                    }
                    else
                    {
                        Unpack(bytes, bits, samples);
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

    /// <summary>Reads the samples of a row stored as 16 bit words; a word that does not fit in <paramref name="bits"/> bits is a damaged file.</summary>
    internal static void UnpackWords(ReadOnlySpan<byte> row, bool littleEndian, int bits, Span<ushort> samples)
    {
        uint limit = 1u << bits;
        for (int i = 0; i < samples.Length; i++)
        {
            ushort value = littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(row[(i * 2)..]) : BinaryPrimitives.ReadUInt16BigEndian(row[(i * 2)..]);
            if (value >= limit)
            {
                throw new CorruptRawFileException("The raw image holds a sample out of range", null);
            }

            samples[i] = value;
        }
    }

    /// <summary>Unpacks the samples of a row, <paramref name="bits"/> bits each, most significant bit first.</summary>
    internal static void Unpack(ReadOnlySpan<byte> row, int bits, Span<ushort> samples)
    {
        uint mask = (1u << bits) - 1;
        ulong accumulator = 0;
        int held = 0, next = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            while (held < bits)
            {
                accumulator = (accumulator << 8) | row[next++];
                held += 8;
            }

            held -= bits;
            samples[i] = (ushort)((uint)(accumulator >> held) & mask);
        }
    }
}
