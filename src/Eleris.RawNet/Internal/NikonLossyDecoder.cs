using System.Buffers;
using System.Buffers.Binary;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the lossy variants of the Nikon compression (TIFF compression 34713 with a MakerNote record that starts with the
/// version byte 0x44). The facts of the format it relies on, observed on files of many bodies (the stream of every sample file
/// ends at the end of its strip, bar the padding some bodies add):
/// <list type="bullet">
/// <item>The structure of the stream is the one of the lossless variant (see <see cref="NikonLosslessDecoder"/>): the samples
/// follow one another row after row in one bit stream, most significant bit first, each is a difference from a prediction (the
/// accumulated value two rows above for the first two of a row, the one two positions to the left for the others), and the four
/// starting values of the predictors are in the compression record. What differs is the code and what is done with the result.</item>
/// <item>The prefix codes are canonical, given by the number of codes of each length and the list of the symbols in code order;
/// there is one for 12 bit and one for 14 bit samples, and a second one for each, used from a given row (see below). A symbol is
/// a byte: its low nibble n says how many bits the difference has, its high nibble s is a shift (zero in the first codes). Then
/// n minus s bits follow; call them b. The difference is b followed by a one bit and s minus one zero bits, which is b when s
/// is zero, and has n bits; as in JPEG, when its top bit is clear it stands for that value minus 2^n, minus one more when s is
/// zero.</item>
/// <item>The accumulated value is not a sample: it is a position in a linearization curve, stored in the compression record,
/// that gives the sample (the camera stores a compressed version of the signal, with more resolution for the shadows). The
/// record holds, after the two version bytes and the four starting values (16 bit integers, in the byte order of the MakerNote),
/// the number of points of the curve, then the points (16 bit integers, each smaller than 2^bits).</item>
/// <item>Type 1 (second version byte 0x10, 12 bit): the points are the curve itself, indexed by the accumulated value, which
/// does not exceed the number of points minus one (683 points in the files observed).</item>
/// <item>Type 2 (second version byte 0x20 or 0x40, 12 and 14 bit): there are 257 points, one every 2^(bits-2) / 256 positions of
/// the accumulated value (which has bits minus two bits: 4 positions for 12 bit samples, 16 for 14 bit samples); the positions
/// between two points are interpolated linearly (integer arithmetic, rounded down). An accumulated value up to 32 outside the
/// curve is moved to the nearest end of it; a farther one is a damaged file. The record holds, at byte 562, the number of the row from which the second code is used
/// (zero for no change; the second code is for the same sample size).</item>
/// <item>Two files observed stop two or three bytes before their last code is complete: reading zeros for the missing bits gives values out of range, so the last samples are lost and such a file is reported as damaged.</item>
/// <item>Provenance: the prefix codes, the shift rule, the curve layout and the 2^(bits-2) domain of the accumulated value were established by observing the sample files (the stream must end at the end of its strip, samples must stay in range and the image must be smooth and agree with the embedded preview), not by copying code.</item>
/// </list>
/// </summary>
internal static class NikonLossyDecoder
{
    // How far an accumulated value may lie outside the curve (the second code overshoots its end by up to 16 in the files observed).
    private const int OutsideCurve = 32;
    private const int CurveOffset = 12, SplitOffset = 562, MaxCurvePoints = 0x4001;

    // Number of codes of each length (1 to 16), then the symbols in code order.
    internal static readonly byte[] Counts12 = [0, 1, 5, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0];
    internal static readonly byte[] Symbols12 = [5, 4, 3, 6, 2, 7, 1, 0, 8, 9, 11, 10, 12];
    internal static readonly byte[] Counts12Split = [0, 1, 5, 1, 1, 1, 1, 1, 1, 2, 0, 0, 0, 0, 0, 0];
    // The code ends with two codes of the same length for the symbol 12 (as the table is observed to be given; the second is never used by an encoder).
    internal static readonly byte[] Symbols12Split = [0x39, 0x5A, 0x38, 0x27, 0x16, 5, 4, 3, 2, 1, 0, 11, 12, 12];
    internal static readonly byte[] Counts14 = [0, 1, 4, 3, 1, 1, 1, 1, 1, 2, 0, 0, 0, 0, 0, 0];
    internal static readonly byte[] Symbols14 = [5, 6, 4, 7, 8, 3, 9, 2, 1, 0, 10, 11, 12, 13, 14];
    internal static readonly byte[] Counts14Split = [0, 1, 5, 1, 1, 1, 1, 1, 1, 1, 2, 0, 0, 0, 0, 0];
    internal static readonly byte[] Symbols14Split = [8, 0x5C, 0x4B, 0x3A, 0x29, 7, 6, 5, 4, 3, 2, 1, 0, 13, 14];

    private static readonly int Max12 = NikonLosslessDecoder.MaxLengthOf(Counts12), Max12Split = NikonLosslessDecoder.MaxLengthOf(Counts12Split);
    private static readonly int Max14 = NikonLosslessDecoder.MaxLengthOf(Counts14), Max14Split = NikonLosslessDecoder.MaxLengthOf(Counts14Split);
    private static readonly ushort[] Table12 = NikonLosslessDecoder.BuildTable(Counts12, Symbols12, Max12);
    private static readonly ushort[] Table12Split = NikonLosslessDecoder.BuildTable(Counts12Split, Symbols12Split, Max12Split);
    private static readonly ushort[] Table14 = NikonLosslessDecoder.BuildTable(Counts14, Symbols14, Max14);
    private static readonly ushort[] Table14Split = NikonLosslessDecoder.BuildTable(Counts14Split, Symbols14Split, Max14Split);

    // The minimum over the first and the second code of a sample size.
    private static readonly int MinBits12 = Math.Min(MinBitsOf(Counts12, Symbols12), MinBitsOf(Counts12Split, Symbols12Split));
    private static readonly int MinBits14 = Math.Min(MinBitsOf(Counts14, Symbols14), MinBitsOf(Counts14Split, Symbols14Split));

    public static bool IsSupported(NikonCompressionHeader header, int bitsPerSample) =>
        header.IsLossy && ((header.Version1 is 0x20 or 0x40 && bitsPerSample is 12 or 14) || (header.Version1 == 0x10 && bitsPerSample == 12));

    /// <summary>The fewest bytes a stream can have for an image: every sample takes at least the bits of the shortest code with its difference.</summary>
    public static long MinimumBytes(int width, int height, int bitsPerSample) =>
        (((long)width * height * (bitsPerSample == 12 ? MinBits12 : MinBits14)) + 7) / 8;

    private static int MinBitsOf(byte[] counts, byte[] symbols)
    {
        int min = int.MaxValue, next = 0;
        for (int length = 1; length <= counts.Length; length++)
        {
            for (int i = 0; i < counts[length - 1]; i++)
            {
                int symbol = symbols[next++];
                min = Math.Min(min, length + (symbol & 15) - (symbol >> 4));
            }
        }

        return min;
    }

    public static long Decode(ByteSource source, RawStructure structure, NikonCompressionHeader header, Span<ushort> destination, CancellationToken cancellationToken)
    {
        RawMetadata metadata = structure.Metadata;
        int width = metadata.ImageWidth, height = metadata.ImageHeight, bits = metadata.BitsPerSample;
        bool twelve = bits == 12;
        ushort[] table = twelve ? Table12 : Table14;
        int tableBits = twelve ? Max12 : Max14;
        long total = 0;
        foreach (ByteRange strip in structure.RawStrips)
        {
            total += strip.Length;
        }

        var stream = new StripStream(source, structure.RawStrips);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 18);
        ushort[]? curve = null;
        try
        {
            curve = ReadCurve(source, header, bits, out int curveLength, out int split);
            int last = curveLength - 1;
            var reader = new NikonLosslessDecoder.BitReader(stream, buffer);
            Span<int> vertical = [header.Predictor0, header.Predictor1, header.Predictor2, header.Predictor3];
            for (int row = 0; row < height; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (split != 0 && row == split)
                {
                    table = twelve ? Table12Split : Table14Split;
                    tableBits = twelve ? Max12Split : Max14Split;
                }

                Span<ushort> line = destination.Slice(row * width, width);
                int h0 = 0, h1 = 0;
                for (int col = 0; col < width; col++)
                {
                    reader.Ensure();
                    ushort entry = table[reader.Peek(tableBits)];
                    int length = entry >> 8;
                    if (length == 0)
                    {
                        throw new CorruptRawFileException("The compressed raw image holds a code that does not exist", null);
                    }

                    reader.Skip(length);
                    int symbol = entry & 0xFF;
                    int count = symbol & 15, shift = symbol >> 4;
                    int difference = 0;
                    if (count > 0)
                    {
                        int read = count - shift;
                        difference = read > 0 ? (int)reader.Peek(read) : 0;
                        reader.Skip(read);
                        difference = ((difference << 1) + 1) << shift >> 1;
                        if ((difference & (1 << (count - 1))) == 0)
                        {
                            difference -= (1 << count) - (shift == 0 ? 1 : 0);
                        }
                    }

                    int value;
                    if (col < 2)
                    {
                        ref int predictor = ref vertical[((row & 1) * 2) + col];
                        predictor += difference;
                        value = predictor;
                        if (col == 0)
                        {
                            h0 = value;
                        }
                        else
                        {
                            h1 = value;
                        }
                    }
                    else if ((col & 1) == 0)
                    {
                        h0 += difference;
                        value = h0;
                    }
                    else
                    {
                        h1 += difference;
                        value = h1;
                    }

                    if ((uint)(value + OutsideCurve) >= (uint)(curveLength + (2 * OutsideCurve)))
                    {
                        // Past the end of the strips the stream reads as zeros, which soon give values out of range.
                        throw new CorruptRawFileException(reader.BytesUsed > total ? "The compressed raw image goes beyond the end of its strips" : "The compressed raw image holds a value out of range", null);
                    }

                    line[col] = curve[Math.Clamp(value, 0, last)];
                }
            }

            long used = reader.BytesUsed;
            if (used > total)
            {
                throw new CorruptRawFileException("The compressed raw image goes beyond the end of its strips", null);
            }

            return used;
        }
        catch (EndOfStreamException ex)
        {
            throw new CorruptRawFileException("The file ends inside the raw image", null, ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (curve is not null)
            {
                ArrayPool<ushort>.Shared.Return(curve);
            }
        }
    }

    /// <summary>
    /// Reads the linearization curve of the record into an array rented from the pool (the caller returns it); <paramref name="split"/>
    /// is the row from which the second code is used, 0 for none. The curve has <c>curve.Length</c> or more entries: use <paramref name="length"/>.
    /// </summary>
    private static ushort[] ReadCurve(ByteSource source, NikonCompressionHeader header, int bits, out int length, out int split)
    {
        split = 0;
        long recordLength = header.RecordLength;
        if (recordLength < CurveOffset)
        {
            throw new CorruptRawFileException("The compression record of the raw image is too short", null);
        }

        Span<byte> two = stackalloc byte[2];
        source.ReadExactly(header.RecordOffset + 10, two);
        int points = ReadUInt16(two, header.LittleEndian);
        bool direct = header.Version1 == 0x10;
        if (points < 2 || points > MaxCurvePoints || CurveOffset + (2L * points) > recordLength || (!direct && points != 257))
        {
            throw new CorruptRawFileException("The linearization curve of the raw image is damaged", null);
        }

        if (!direct)
        {
            if (recordLength < SplitOffset + 2)
            {
                throw new CorruptRawFileException("The compression record of the raw image is too short", null);
            }

            source.ReadExactly(header.RecordOffset + SplitOffset, two);
            split = ReadUInt16(two, header.LittleEndian);
        }

        byte[] raw = ArrayPool<byte>.Shared.Rent(points * 2);
        ushort[]? curve = null;
        try
        {
            source.ReadExactly(header.RecordOffset + CurveOffset, raw.AsSpan(0, points * 2));
            int limit = 1 << bits;
            for (int i = 0; i < points; i++)
            {
                if (ReadUInt16(raw.AsSpan(i * 2), header.LittleEndian) >= limit)
                {
                    throw new CorruptRawFileException("The linearization curve of the raw image holds a value out of range", null);
                }
            }

            length = direct ? points : 1 << (bits - 2);
            curve = ArrayPool<ushort>.Shared.Rent(length);
            if (direct)
            {
                for (int i = 0; i < points; i++)
                {
                    curve[i] = ReadUInt16(raw.AsSpan(i * 2), header.LittleEndian);
                }
            }
            else
            {
                int step = length / (points - 1);
                for (int i = 0; i < length; i++)
                {
                    int fraction = i % step, index = i / step;
                    int low = ReadUInt16(raw.AsSpan(index * 2), header.LittleEndian), high = ReadUInt16(raw.AsSpan((index + 1) * 2), header.LittleEndian);
                    curve[i] = (ushort)(((low * (step - fraction)) + (high * fraction)) / step);
                }
            }

            return curve;
        }
        catch
        {
            if (curve is not null)
            {
                ArrayPool<ushort>.Shared.Return(curve);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
