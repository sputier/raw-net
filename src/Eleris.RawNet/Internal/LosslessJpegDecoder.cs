using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Eleris.RawNet.Internal;

/// <summary>The geometry of a lossless JPEG frame: the samples of a row are <see cref="Width"/> pixels of <see cref="Components"/> interleaved samples.</summary>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Components">Samples per pixel, 1 to 4.</param>
/// <param name="Precision">Bits per sample, 2 to 16.</param>
internal readonly record struct LosslessJpegFrame(int Width, int Height, int Components, int Precision)
{
    /// <summary>The number of samples of the frame, <c>Width * Height * Components</c>.</summary>
    public long SampleCount => (long)Width * Height * Components;
}

/// <summary>
/// Receives the rows of the raster of a lossless JPEG stream as they are decoded (see
/// <see cref="LosslessJpegDecoder.Decode{TSink}(ByteSource, long, long, Span{ushort}, ref TSink, ref bool, CancellationToken)"/>).
/// </summary>
internal interface IRasterRowSink
{
    /// <summary>True for a sink that does something; false lets the decoder write the whole raster in its destination.</summary>
    static abstract bool Active { get; }

    /// <summary>Takes the samples of one row of the raster, <c>Width * Components</c> of them, valid until the call returns. A stream that is decoded again after a failure gives the rows again.</summary>
    void Write(int row, ReadOnlySpan<ushort> samples);
}

/// <summary>The sink that is not one: the decoder writes the raster in its destination.</summary>
internal struct NoRowSink : IRasterRowSink
{
    public static bool Active => false;

    public readonly void Write(int row, ReadOnlySpan<ushort> samples)
    {
    }
}

/// <summary>
/// Decodes a lossless JPEG stream (ITU-T T.81, process 14: SOF3, Huffman coding, predictors 1 to 7, point transform). The facts
/// of the standard it relies on:
/// <list type="bullet">
/// <item>The stream is a sequence of markers (FF followed by a code byte): SOI, then tables (DHT, DRI), comments and
/// application data in any order, one SOF3 frame header, one or several scans (SOS) and EOI. Segments other than SOI, EOI and
/// RSTn start with a 16 bit length that counts itself. A FF byte may be repeated before a marker.</item>
/// <item>The frame header gives the precision P (2 to 16 for lossless), the height, the width and, per component, an
/// identifier and the sampling factors; only 1x1 is handled, so a minimum coded unit is one pixel: one sample of every
/// component of the scan, in the order of the scan header.</item>
/// <item>A DHT segment defines Huffman tables as the number of codes of each length 1 to 16 and the list of the symbols in code
/// order (canonical codes: the first code of a length follows the last code of the previous length, shifted left by one). A
/// table defined again replaces the previous one. In the lossless process the symbol is the category of the difference, 0 to 16.</item>
/// <item>The entropy-coded data is a bit stream, most significant bit first. A FF byte in it is followed by a 00 byte that is
/// dropped; FF followed by anything else is a marker and ends the segment. The last byte is padded with one bits.</item>
/// <item>Each sample is the sum, modulo 2^16, of a prediction and a difference. A difference of category n (1 to 15) is
/// followed by n bits: a value whose top bit is clear stands for that value minus 2^n minus 1. Category 16 stands for 32768 and
/// has no extra bits. Category 0 is a zero difference.</item>
/// <item>Prediction selector Ss: 1 is Ra (the sample to the left), 2 is Rb (above), 3 is Rc (above left), 4 is Ra+Rb-Rc,
/// 5 is Ra+((Rb-Rc)>>1), 6 is Rb+((Ra-Rc)>>1), 7 is (Ra+Rb)/2. The first sample of the scan and of each restart interval is
/// predicted by 2^(P-Pt-1), Pt being the point transform; the rest of the first line of the scan or interval uses Ra whatever
/// the selector; the first sample of the other lines uses Rb. Here "first line of an interval" means the samples whose Rb or Rc lies
/// before the start of the interval, so that no prediction ever reads another interval.</item>
/// <item>The point transform Pt (Al of the scan header) divides the samples by 2^Pt before prediction; the decoder shifts
/// them back left.</item>
/// <item>A DRI segment gives a restart interval in minimum coded units. After each interval (but the last) the entropy data
/// is padded to a byte, followed by the marker RSTn, n counting 0 to 7 and wrapping, and the prediction restarts.</item>
/// </list>
/// Output layout: row after row, the components of a pixel next to each other.
/// </summary>
internal static class LosslessJpegDecoder
{
    private const int BufferBytes = 1 << 17;
    private const int FastBits = 10;
    private const int TableCount = 4;
    private const int FastSize = 1 << FastBits;

    private const byte Soi = 0xD8, Eoi = 0xD9, Sos = 0xDA, Dht = 0xC4, Dri = 0xDD, Sof3 = 0xC3, Rst0 = 0xD0;

    /// <summary>Reads the frame header of the stream at <paramref name="offset"/> and returns the geometry, without decoding anything.</summary>
    public static LosslessJpegFrame ReadHeader(ByteSource source, long offset, long length)
    {
        CheckRange(source, offset, length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            var reader = new Reader(source, offset, length, buffer);
            var tables = default(HuffmanTables);
            int restart = 0;
            ExpectSoi(ref reader);
            while (true)
            {
                byte marker = reader.ReadMarker();
                if (marker == Sof3)
                {
                    LosslessJpegFrame frame = ParseFrame(reader.ReadSegment(), out _);
                    // Every sample takes at least one bit: refuse a frame that the data cannot hold, so callers may size buffers from it.
                    if (frame.SampleCount > int.MaxValue || frame.SampleCount > (reader.Remaining * 8) + 64)
                    {
                        throw new CorruptRawFileException("The JPEG data is too short for the size of its frame", null);
                    }

                    return frame;
                }

                if (!HandleSegment(ref reader, marker, ref tables, ref restart))
                {
                    throw Unexpected(marker, "before the frame header");
                }
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new CorruptRawFileException("The file ends inside the JPEG stream", null, ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Decodes the stream at <paramref name="offset"/> into <paramref name="destination"/> (see <see cref="ReadHeader"/> for the
    /// geometry, which must fit: <c>Width * Height * Components</c> samples) and returns the number of bytes of the stream, from
    /// SOI to the end of EOI.
    /// </summary>
    public static long Decode(ByteSource source, long offset, long length, Span<ushort> destination, CancellationToken cancellationToken)
    {
        bool extraMode = false;
        var none = default(NoRowSink);
        return Decode(source, offset, length, destination, ref none, ref extraMode, cancellationToken);
    }

    /// <summary>
    /// Decodes as <see cref="Decode(ByteSource, long, long, Span{ushort}, CancellationToken)"/> does, for the streams of one
    /// file. The standard is followed strictly first. Some camera encoders do otherwise: they write 16 extra bits after a
    /// difference of category 16 (the standard gives it none) and one more byte after the data of a scan. A stream that fails
    /// the strict pass is decoded again in that mode, and only that second pass tolerates the extra byte, so that a strict stream
    /// is never read loosely. <paramref name="extraMode"/> tells which mode to try first and is set to the mode that worked when a
    /// category 16 difference showed it (the next streams of the file then start there, and fall back to strict if it fails).
    /// A stream written with extra bits could in principle be misread as the standard says without any error (there is no
    /// checksum to tell), but a misreading ends with a wrong number of bits left in nearly every case.
    /// </summary>
    public static long Decode(ByteSource source, long offset, long length, Span<ushort> destination, ref bool extraMode, CancellationToken cancellationToken)
    {
        var none = default(NoRowSink);
        return Decode(source, offset, length, destination, ref none, ref extraMode, cancellationToken);
    }

    /// <summary>
    /// Decodes as <see cref="Decode(ByteSource, long, long, Span{ushort}, ref bool, CancellationToken)"/> does, but hands every row
    /// of the raster to <paramref name="sink"/> as soon as it is decoded instead of keeping the raster: <paramref name="destination"/>
    /// only holds two rows (<c>2 * Width * Components</c> samples) for the prediction. The stream must be one scan of all the
    /// components without point transform (anything else is an <see cref="UnsupportedFormatException"/>). The sink is called
    /// again from the first row when the stream is decoded a second time.
    /// </summary>
    public static long Decode<TSink>(ByteSource source, long offset, long length, Span<ushort> destination, ref TSink sink, ref bool extraMode, CancellationToken cancellationToken)
        where TSink : IRasterRowSink, allows ref struct
    {
        bool saw = false;
        if (extraMode)
        {
            try
            {
                return Decode(source, offset, length, destination, ref sink, sixteenBitExtra: true, ref saw, cancellationToken);
            }
            catch (CorruptRawFileException)
            {
                // Not in that mode after all: the file may mix both.
            }

            long strict = Decode(source, offset, length, destination, ref sink, sixteenBitExtra: false, ref saw, cancellationToken);
            extraMode = false;
            return strict;
        }

        try
        {
            return Decode(source, offset, length, destination, ref sink, sixteenBitExtra: false, ref saw, cancellationToken);
        }
        catch (CorruptRawFileException)
        {
            long loose = Decode(source, offset, length, destination, ref sink, sixteenBitExtra: true, ref saw, cancellationToken);
            extraMode = saw;
            return loose;
        }
    }

    private static long Decode<TSink>(ByteSource source, long offset, long length, Span<ushort> destination, ref TSink sink, bool sixteenBitExtra, ref bool sawCategory16, CancellationToken cancellationToken)
        where TSink : IRasterRowSink, allows ref struct
    {
        CheckRange(source, offset, length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        ushort[] fast = ArrayPool<ushort>.Shared.Rent(TableCount * FastSize);
        int[] ints = ArrayPool<int>.Shared.Rent((2 * TableCount * 17) + 1);
        byte[] symbols = ArrayPool<byte>.Shared.Rent(TableCount * 256);
        try
        {
            var reader = new Reader(source, offset, length, buffer);
            var tables = new HuffmanTables(fast, ints, symbols);
            int restart = 0;
            uint ids = 0;
            LosslessJpegFrame frame = default;
            bool haveFrame = false;
            int decoded = 0;
            ExpectSoi(ref reader);
            while (true)
            {
                byte marker = reader.ReadMarker();
                switch (marker)
                {
                    case Sof3:
                        if (haveFrame)
                        {
                            throw new CorruptRawFileException("The JPEG stream holds two frame headers", null);
                        }

                        frame = ParseFrame(reader.ReadSegment(), out ids);
                        if ((TSink.Active ? 2L * frame.Width * frame.Components : frame.SampleCount) > destination.Length)
                        {
                            throw new CorruptRawFileException("The JPEG frame is larger than the room given for it", null);
                        }

                        haveFrame = true;
                        break;
                    case Sos:
                        if (!haveFrame)
                        {
                            throw Unexpected(marker, "before the frame header");
                        }

                        DecodeScan(ref reader, in tables, frame, ids, restart, ref decoded, destination, ref sink, sixteenBitExtra, ref sawCategory16, cancellationToken);
                        reader.EndEntropy(allowExtraByte: sixteenBitExtra);
                        break;
                    case Eoi:
                        if (!haveFrame || decoded != (1 << frame.Components) - 1)
                        {
                            throw new CorruptRawFileException("The JPEG stream ends before every component was decoded", null);
                        }

                        return reader.Position;
                    default:
                        if (!HandleSegment(ref reader, marker, ref tables, ref restart))
                        {
                            throw Unexpected(marker, "here");
                        }

                        break;
                }
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new CorruptRawFileException("The file ends inside the JPEG stream", null, ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<ushort>.Shared.Return(fast);
            ArrayPool<int>.Shared.Return(ints);
            ArrayPool<byte>.Shared.Return(symbols);
        }
    }

    private static void CheckRange(ByteSource source, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (offset < 0 || length < 0 || offset > source.Length || length > source.Length - offset)
        {
            throw new CorruptRawFileException("The JPEG stream lies outside the file", null);
        }
    }

    private static CorruptRawFileException Unexpected(byte marker, string where) =>
        new($"Unexpected JPEG marker FF{marker:X2} {where}", null);

    private static void ExpectSoi(ref Reader reader)
    {
        if (reader.ReadMarker() != Soi)
        {
            throw new CorruptRawFileException("The data does not start with a JPEG start of image marker", null);
        }
    }

    /// <summary>Handles the segments that may stand between the frame header and the scans (tables, comments, application data). False for any other marker.</summary>
    private static bool HandleSegment(ref Reader reader, byte marker, ref HuffmanTables tables, ref int restart)
    {
        switch (marker)
        {
            case Dht:
                ReadTables(reader.ReadSegment(), ref tables);
                return true;
            case Dri:
                ReadOnlySpan<byte> payload = reader.ReadSegment();
                if (payload.Length != 2)
                {
                    throw new CorruptRawFileException("The JPEG restart interval segment has a wrong length", null);
                }

                restart = BinaryPrimitives.ReadUInt16BigEndian(payload);
                return true;
            case 0xDB or 0xCC or 0xFE or (>= 0xE0 and <= 0xEF):
                reader.ReadSegment();
                return true;
            case 0xC0 or 0xC1 or 0xC2 or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF):
                throw new UnsupportedFormatException("The JPEG stream is not lossless Huffman coded (SOF3)");
            default:
                return false;
        }
    }

    /// <summary>The position of the identifier among the first <paramref name="count"/> identifiers packed one per byte in <paramref name="ids"/>, or -1.</summary>
    private static int IndexOf(uint ids, int count, byte id)
    {
        for (int i = 0; i < count; i++)
        {
            if ((byte)(ids >> (8 * i)) == id)
            {
                return i;
            }
        }

        return -1;
    }

    private static LosslessJpegFrame ParseFrame(ReadOnlySpan<byte> payload, out uint ids)
    {
        ids = 0;
        if (payload.Length < 6)
        {
            throw new CorruptRawFileException("The JPEG frame header is too short", null);
        }

        int precision = payload[0], height = BinaryPrimitives.ReadUInt16BigEndian(payload[1..]), width = BinaryPrimitives.ReadUInt16BigEndian(payload[3..]);
        int count = payload[5];
        if (count == 0 || payload.Length != 6 + (3 * count))
        {
            throw new CorruptRawFileException("The JPEG frame header has a wrong length", null);
        }

        if (precision is < 2 or > 16)
        {
            throw new UnsupportedFormatException($"The lossless JPEG precision of {precision} bits is not supported");
        }

        if (count > TableCount)
        {
            throw new UnsupportedFormatException($"The lossless JPEG has {count} components; at most 4 are supported");
        }

        if (width == 0)
        {
            throw new CorruptRawFileException("The JPEG frame has no width", null);
        }

        if (height == 0)
        {
            throw new UnsupportedFormatException("A JPEG frame whose height comes after the scan is not supported");
        }

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> component = payload.Slice(6 + (3 * i), 3);
            if (component[1] != 0x11)
            {
                throw new UnsupportedFormatException("Only lossless JPEG components without subsampling are supported");
            }

            if (IndexOf(ids, i, component[0]) >= 0)
            {
                throw new CorruptRawFileException("Two components of the JPEG frame have the same identifier", null);
            }

            ids |= (uint)component[0] << (8 * i);
        }

        return new LosslessJpegFrame(width, height, count, precision);
    }

    private static void ReadTables(ReadOnlySpan<byte> payload, ref HuffmanTables tables)
    {
        while (payload.Length > 0)
        {
            if (payload.Length < 17)
            {
                throw new CorruptRawFileException("A JPEG Huffman table is truncated", null);
            }

            int kind = payload[0] >> 4, index = payload[0] & 0x0F;
            if (kind > 1 || index >= TableCount)
            {
                throw new CorruptRawFileException("A JPEG Huffman table has an invalid class or index", null);
            }

            ReadOnlySpan<byte> counts = payload.Slice(1, 16);
            int total = 0;
            foreach (byte c in counts)
            {
                total += c;
            }

            if (total > 256)
            {
                throw new CorruptRawFileException("A JPEG Huffman table has too many symbols", null);
            }

            if (payload.Length < 17 + total)
            {
                throw new CorruptRawFileException("A JPEG Huffman table is truncated", null);
            }

            // Tables of class 1 (AC) have no use in the lossless process; the tables are only built when a caller decodes.
            if (kind == 0 && !tables.IsEmpty)
            {
                tables.Define(index, counts, payload.Slice(17, total));
            }

            payload = payload[(17 + total)..];
        }
    }

    private static void DecodeScan<TSink>(ref Reader reader, in HuffmanTables tables, LosslessJpegFrame frame, uint ids, int restartInterval, ref int decoded, Span<ushort> destination, ref TSink sink, bool sixteenBitExtra, ref bool sawCategory16, CancellationToken cancellationToken)
        where TSink : IRasterRowSink, allows ref struct
    {
        ReadOnlySpan<byte> header = reader.ReadSegment();
        int count = header.Length > 0 ? header[0] : 0;
        if (count < 1 || count > frame.Components || header.Length != 4 + (2 * count))
        {
            throw new CorruptRawFileException("The JPEG scan header is invalid", null);
        }

        Span<int> component = stackalloc int[TableCount];
        Span<int> table = stackalloc int[TableCount];
        int mask = 0;
        for (int j = 0; j < count; j++)
        {
            int index = IndexOf(ids, frame.Components, header[1 + (2 * j)]);
            int select = header[2 + (2 * j)] >> 4;
            if (index < 0 || ((mask | decoded) & (1 << index)) != 0)
            {
                throw new CorruptRawFileException("The JPEG scan names an unknown component or one that was already decoded", null);
            }

            if (select >= TableCount || !tables.IsDefined(select))
            {
                throw new CorruptRawFileException("The JPEG scan uses a Huffman table that was not defined", null);
            }

            mask |= 1 << index;
            component[j] = index;
            table[j] = select;
        }

        int predictor = header[1 + (2 * count)], spectralEnd = header[2 + (2 * count)], transform = header[3 + (2 * count)] & 0x0F;
        if (predictor == 0)
        {
            throw new UnsupportedFormatException("The JPEG scan is not lossless: no prediction");
        }

        if (predictor > 7 || spectralEnd != 0 || (header[3 + (2 * count)] >> 4) != 0 || transform >= frame.Precision)
        {
            throw new CorruptRawFileException("The JPEG scan parameters are invalid", null);
        }

        if (TSink.Active && (count != frame.Components || transform != 0))
        {
            throw new UnsupportedFormatException("Rows can only be handed out for one scan of every component without point transform");
        }

        // Every sample takes at least one bit: a stream too short for the frame is refused before any loop runs.
        long samples = (long)frame.Width * frame.Height * count;
        if (samples > (reader.Remaining * 8) + 64)
        {
            throw new CorruptRawFileException("The JPEG data is too short for the size of its frame", null);
        }

        int width = frame.Width, components = frame.Components, stride = width * components;
        int initial = 1 << (frame.Precision - transform - 1);
        int untilRestart = restartInterval == 0 ? int.MaxValue : restartInterval;
        int intervalStart = 0, restartNumber = 0;
        for (int row = 0; row < frame.Height; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int rowStart = row * width, x = 0;

            // The row is decoded in place, or in one of the two halves of the work area, which the next row predicts from.
            int rowBase = TSink.Active ? (row & 1) * stride : row * stride;
            int aboveBase = TSink.Active ? stride - rowBase : rowBase - stride;
            while (x < width)
            {
                if (untilRestart == 0)
                {
                    reader.EndEntropy();
                    byte marker = reader.ReadMarker();
                    if (marker != Rst0 + (restartNumber & 7))
                    {
                        throw new CorruptRawFileException("A JPEG restart marker is missing or out of order", null);
                    }

                    restartNumber++;
                    untilRestart = restartInterval;
                    intervalStart = rowStart + x;
                }

                int run = Math.Min(width - x, untilRestart);
                untilRestart -= run;
                for (int limit = x + run; x < limit; x++)
                {
                    int pixel = rowStart + x;
                    int mode = pixel == intervalStart ? 0 : pixel - width - (x > 0 ? 1 : 0) < intervalStart ? 1 : x == 0 ? 2 : 3;
                    for (int j = 0; j < count; j++)
                    {
                        int offset = (x * components) + component[j];
                        int at = rowBase + offset, above = aboveBase + offset;
                        int difference = ReadDifference(ref reader, in tables, table[j], sixteenBitExtra, ref sawCategory16);
                        int prediction = mode switch
                        {
                            0 => initial,
                            1 => destination[at - components],
                            2 => destination[above],
                            _ => Predict(predictor, destination[at - components], destination[above], destination[above - components]),
                        };
                        destination[at] = (ushort)(prediction + difference);
                    }
                }
            }

            if (TSink.Active)
            {
                sink.Write(row, destination.Slice(rowBase, stride));
            }
        }

        if (transform > 0)
        {
            int total = (int)frame.SampleCount;
            for (int j = 0; j < count; j++)
            {
                for (int at = component[j]; at < total; at += components)
                {
                    destination[at] = (ushort)(destination[at] << transform);
                }
            }
        }

        decoded |= mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(int selector, int a, int b, int c) => selector switch
    {
        1 => a,
        2 => b,
        3 => c,
        4 => a + b - c,
        5 => a + ((b - c) >> 1),
        6 => b + ((a - c) >> 1),
        _ => (a + b) >> 1,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadDifference(ref Reader reader, in HuffmanTables tables, int table, bool sixteenBitExtra, ref bool sawCategory16)
    {
        reader.Ensure();
        uint peek = reader.Peek16();
        int entry = tables.Fast[(table << FastBits) | (int)(peek >> (16 - FastBits))];
        int length, symbol;
        if (entry != 0)
        {
            length = entry >> 8;
            symbol = entry & 0xFF;
        }
        else
        {
            (length, symbol) = tables.Slow(table, peek);
        }

        reader.Skip(length);
        if (symbol == 0)
        {
            return 0;
        }

        if (symbol >= 16)
        {
            if (symbol == 16)
            {
                sawCategory16 = true;
                if (sixteenBitExtra)
                {
                    reader.Ensure();
                    reader.Skip(16);
                }

                return 32768;
            }

            throw new CorruptRawFileException("The JPEG data holds a difference category above 16", null);
        }

        int difference = (int)reader.Peek(symbol);
        reader.Skip(symbol);
        return difference < (1 << (symbol - 1)) ? difference - ((1 << symbol) - 1) : difference;
    }

    /// <summary>The Huffman tables of the scans: a lookup on the next 10 bits for the short codes, the canonical walk for the others.</summary>
    private readonly ref struct HuffmanTables
    {
        private readonly Span<ushort> _fast;
        private readonly Span<int> _maxCode;
        private readonly Span<int> _delta;
        private readonly Span<byte> _symbols;
        private readonly Span<int> _defined;

        public HuffmanTables(ushort[] fast, int[] ints, byte[] symbols)
        {
            _fast = fast.AsSpan(0, TableCount * FastSize);
            _maxCode = ints.AsSpan(0, TableCount * 17);
            _delta = ints.AsSpan(TableCount * 17, TableCount * 17);
            _symbols = symbols.AsSpan(0, TableCount * 256);
            _defined = ints.AsSpan(2 * TableCount * 17, 1);
            _defined[0] = 0;
        }

        public bool IsEmpty => _fast.IsEmpty;

        public ReadOnlySpan<ushort> Fast => _fast;

        public bool IsDefined(int index) => (_defined[0] & (1 << index)) != 0;

        public void Define(int index, ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
        {
            Span<ushort> fast = _fast.Slice(index * FastSize, FastSize);
            fast.Clear();
            int code = 0, next = 0;
            for (int length = 1; length <= 16; length++)
            {
                int n = counts[length - 1], slot = (index * 17) + length;
                if (code + n > 1 << length)
                {
                    throw new CorruptRawFileException("A JPEG Huffman table has more codes than its lengths allow", null);
                }

                if (n == 0)
                {
                    _maxCode[slot] = -1;
                }
                else
                {
                    _maxCode[slot] = code + n - 1;
                    _delta[slot] = next - code;
                    if (length <= FastBits)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            int first = (code + i) << (FastBits - length);
                            fast.Slice(first, 1 << (FastBits - length)).Fill((ushort)((length << 8) | values[next + i]));
                        }
                    }
                }

                next += n;
                code = (code + n) << 1;
            }

            values.CopyTo(_symbols.Slice(index * 256, 256));
            _defined[0] |= 1 << index;
        }

        /// <summary>The length and symbol of a code longer than the fast table, from the next 16 bits.</summary>
        public (int Length, int Symbol) Slow(int index, uint peek)
        {
            for (int length = FastBits + 1; length <= 16; length++)
            {
                int slot = (index * 17) + length, code = (int)(peek >> (16 - length));
                if (code <= _maxCode[slot])
                {
                    return (length, _symbols[(index * 256) + ((_delta[slot] + code) & 0xFF)]);
                }
            }

            throw new CorruptRawFileException("The JPEG data holds a Huffman code that does not exist", null);
        }
    }

    /// <summary>Reads markers, segments and the bits of the entropy-coded data from a range of the source through a buffer.</summary>
    private ref struct Reader
    {
        private readonly ByteSource _source;
        private readonly long _start;
        private readonly long _length;
        private readonly byte[] _buffer;
        private long _fetched;
        private int _position;
        private int _end;
        private ulong _bits;
        private int _held;
        private long _phantom;
        private bool _ended;

        public Reader(ByteSource source, long start, long length, byte[] buffer)
        {
            _source = source;
            _start = start;
            _length = length;
            _buffer = buffer;
        }

        /// <summary>The number of bytes of the stream before the next unread byte.</summary>
        public readonly long Position => _fetched - (_end - _position);

        /// <summary>The number of bytes of the range that were not read yet.</summary>
        public readonly long Remaining => _length - Position;

        /// <summary>Returns the next marker, skipping the repeated FF bytes that may precede it.</summary>
        public byte ReadMarker()
        {
            while (true)
            {
                if (Available(2) < 2)
                {
                    throw new CorruptRawFileException("The JPEG stream ends where a marker was expected", null);
                }

                if (_buffer[_position] != 0xFF)
                {
                    throw new CorruptRawFileException("A JPEG marker was expected", null);
                }

                byte marker = _buffer[_position + 1];
                if (marker == 0xFF)
                {
                    _position++;
                    continue;
                }

                if (marker == 0)
                {
                    throw new CorruptRawFileException("A JPEG marker was expected", null);
                }

                _position += 2;
                return marker;
            }
        }

        /// <summary>Reads the segment that follows a marker; the payload is valid until the next read.</summary>
        public ReadOnlySpan<byte> ReadSegment()
        {
            if (Available(2) < 2)
            {
                throw new CorruptRawFileException("The JPEG stream ends inside a segment", null);
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(_position, 2));
            if (length < 2 || Available(length) < length)
            {
                throw new CorruptRawFileException("A JPEG segment is truncated or has an invalid length", null);
            }

            ReadOnlySpan<byte> payload = _buffer.AsSpan(_position + 2, length - 2);
            _position += length;
            return payload;
        }

        /// <summary>Makes sure at least 33 bits are held (past the end of the entropy data the bits are zeros, and using them is an error).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Ensure()
        {
            if (_held <= 32)
            {
                Fill();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly uint Peek16() => (uint)(_bits >> (_held - 16)) & 0xFFFF;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly uint Peek(int count) => (uint)(_bits >> (_held - count)) & ((1u << count) - 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Skip(int count) => _held -= count;

        /// <summary>Ends the entropy-coded segment: the data must not have used a bit past it, and the bits left are the padding of the last byte.</summary>
        public void EndEntropy(bool allowExtraByte = false)
        {
            if (_held < _phantom)
            {
                throw new CorruptRawFileException("The JPEG entropy-coded data ends too early", null);
            }

            // The bits left are the padding of the last byte; at the end of a scan one more byte is tolerated (seen in camera files).
            if (_held - _phantom >= (allowExtraByte ? 16 : 8))
            {
                throw new CorruptRawFileException("The JPEG entropy-coded data holds more bytes than the image needs", null);
            }

            _held = 0;
            _bits = 0;
            _phantom = 0;
            _ended = false;
        }

        private void Fill()
        {
            while (_held <= 32)
            {
                if (_ended)
                {
                    if (_held < _phantom)
                    {
                        throw new CorruptRawFileException("The JPEG entropy-coded data ends too early", null);
                    }

                    _bits <<= 32;
                    _held += 32;
                    _phantom += 32;
                    continue;
                }

                if (_end - _position >= 4)
                {
                    uint word = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(_position, 4));
                    // True when a byte of the word may be FF (it never misses one).
                    if ((((~word) - 0x01010101u) & word & 0x80808080u) == 0)
                    {
                        _bits = (_bits << 32) | word;
                        _held += 32;
                        _position += 4;
                        continue;
                    }
                }

                FillByte();
            }
        }

        private void FillByte()
        {
            if (_end - _position < 2 && Available(2) < 2)
            {
                if (_end == _position)
                {
                    _ended = true;
                    return;
                }
            }

            byte value = _buffer[_position];
            if (value != 0xFF)
            {
                _bits = (_bits << 8) | value;
                _held += 8;
                _position++;
                return;
            }

            if (_end - _position < 2)
            {
                _ended = true;
                return;
            }

            byte next = _buffer[_position + 1];
            if (next == 0)
            {
                _bits = (_bits << 8) | 0xFF;
                _held += 8;
                _position += 2;
            }
            else if (next == 0xFF)
            {
                _position++;
            }
            else
            {
                _ended = true;
            }
        }

        /// <summary>Makes at least <paramref name="count"/> bytes available from the position when the range holds them; returns how many are.</summary>
        private int Available(int count)
        {
            int have = _end - _position;
            if (have >= count)
            {
                return have;
            }

            if (_position > 0)
            {
                _buffer.AsSpan(_position, have).CopyTo(_buffer);
                _position = 0;
                _end = have;
            }

            while (_end < count && _fetched < _length)
            {
                int read = (int)Math.Min(_buffer.Length - _end, _length - _fetched);
                _source.ReadExactly(_start + _fetched, _buffer.AsSpan(_end, read));
                _end += read;
                _fetched += read;
            }

            return _end - _position;
        }
    }
}
