using System.Buffers.Binary;
using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class LossyTests
{
    private const int RecordLength = 624, SplitOffset = 562;

    /// <summary>The compression record of the lossy variants: version bytes, four starting values, the number of points, the points, and at byte 562 the row of the second code.</summary>
    internal static byte[] Record(byte version1, ushort start, ushort[] points, int split = 0, bool bigEndian = false, int length = RecordLength)
    {
        byte[] record = new byte[length];
        record[0] = 0x44;
        record[1] = version1;
        void Put(int offset, int value)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(offset), (ushort)value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset), (ushort)value);
            }
        }

        for (int i = 0; i < 4; i++)
        {
            Put(2 + (i * 2), start);
        }

        Put(10, points.Length);
        for (int i = 0; i < points.Length && 12 + (i * 2) + 2 <= length; i++)
        {
            Put(12 + (i * 2), points[i]);
        }

        if (length >= SplitOffset + 2)
        {
            Put(SplitOffset, split);
        }

        return record;
    }

    /// <summary>The 257 points of a type 2 curve: a smooth curve from 0 to the top of the range.</summary>
    internal static ushort[] Points(int bits)
    {
        int top = (1 << bits) - 1;
        ushort[] points = new ushort[257];
        for (int k = 0; k < points.Length; k++)
        {
            points[k] = (ushort)Math.Min(top, (int)(Math.Pow(k / 256.0, 1.5) * top));
        }

        return points;
    }

    /// <summary>What a type 2 curve gives for an accumulated value: a linear interpolation between the two nearest points, in integers.</summary>
    internal static int Linearized(ushort[] points, int bits, int accumulated)
    {
        int domain = 1 << (bits - 2), step = domain / 256;
        accumulated = Math.Clamp(accumulated, 0, domain - 1);
        int k = accumulated / step, fraction = accumulated % step;
        return ((points[k] * (step - fraction)) + (points[k + 1] * fraction)) / step;
    }

    private static (int Length, int Code)[] Codes(byte[] counts, byte[] symbols, bool onlyUnshifted)
    {
        var codes = new (int Length, int Code)[16];
        int code = 0, next = 0;
        for (int length = 1; length <= 16; length++)
        {
            for (int i = 0; i < counts[length - 1]; i++)
            {
                int symbol = symbols[next++];
                if ((!onlyUnshifted || symbol >> 4 == 0) && codes[symbol & 15].Length == 0)
                {
                    codes[symbol & 15] = (length, code);
                }

                code++;
            }

            code <<= 1;
        }

        return codes;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private ulong _accumulator;
        private int _held;

        public void Put(int value, int count)
        {
            _accumulator = (_accumulator << count) | (uint)(value & ((1 << count) - 1));
            _held += count;
            while (_held >= 8)
            {
                _bytes.Add((byte)(_accumulator >> (_held - 8)));
                _held -= 8;
            }
        }

        public byte[] Finish()
        {
            if (_held > 0)
            {
                Put(0, 8 - _held);
            }

            return [.. _bytes];
        }
    }

    /// <summary>
    /// The encoder of the lossy format, written independently of the decoder. It codes accumulated values exactly (symbols without
    /// shift only), with the first code up to the row <paramref name="split"/> and the second code from there.
    /// </summary>
    internal static byte[] Encode(int[] accumulated, int width, int bits, ushort start, int split = 0)
    {
        var first = Codes(bits == 12 ? NikonLossyDecoder.Counts12 : NikonLossyDecoder.Counts14, bits == 12 ? NikonLossyDecoder.Symbols12 : NikonLossyDecoder.Symbols14, true);
        var second = Codes(bits == 12 ? NikonLossyDecoder.Counts12Split : NikonLossyDecoder.Counts14Split, bits == 12 ? NikonLossyDecoder.Symbols12Split : NikonLossyDecoder.Symbols14Split, true);
        var writer = new BitWriter();
        int[,] vertical = { { start, start }, { start, start } };
        int[] horizontal = new int[2];
        for (int i = 0; i < accumulated.Length; i++)
        {
            int row = i / width, col = i % width;
            var codes = split != 0 && row >= split ? second : first;
            int prediction = col < 2 ? vertical[row & 1, col] : horizontal[col & 1];
            int difference = accumulated[i] - prediction;
            if (col < 2)
            {
                vertical[row & 1, col] = accumulated[i];
            }

            horizontal[col & 1] = accumulated[i];
            int count = difference == 0 ? 0 : 32 - int.LeadingZeroCount(Math.Abs(difference));
            writer.Put(codes[count].Code, codes[count].Length);
            if (count > 0)
            {
                writer.Put(difference > 0 ? difference : difference + (1 << count) - 1, count);
            }
        }

        return writer.Finish();
    }

    private static int[] Accumulated(int count, int top, int seed, int noise)
    {
        var random = new Random(seed);
        int[] values = new int[count];
        int level = top / 3;
        for (int i = 0; i < count; i++)
        {
            values[i] = Math.Clamp(level + random.Next(-noise, noise + 1), 0, top);
        }

        return values;
    }

    private static byte[] File(int width, int height, int bits, byte[] strip, byte[] record, bool bigEndian = false) =>
        SyntheticNef.Build(new SyntheticNefOptions
        {
            RawWidth = width,
            RawHeight = height,
            BitsPerSample = bits,
            ActiveArea = [0, 0, (ushort)width, (ushort)height],
            RawStrip = strip,
            CompressionHeader = record,
            BigEndian = bigEndian,
        });

    [Theory]
    [InlineData(12, 0x20, 64, 48, 20, false)]
    [InlineData(12, 0x40, 64, 48, 20, true)]
    [InlineData(14, 0x20, 64, 48, 100, false)]
    [InlineData(14, 0x40, 64, 48, 100, true)]
    [InlineData(12, 0x20, 9, 7, 300, false)]
    [InlineData(14, 0x20, 1, 1, 5, false)]
    [InlineData(12, 0x20, 2, 6, 1, true)]
    public void A_type_2_image_is_decoded_through_its_curve(int bits, int version1, int width, int height, int noise, bool bigEndian)
    {
        int domain = 1 << (bits - 2);
        int[] stored = Accumulated(width * height, domain - 1, width + height, noise);
        ushort[] points = Points(bits);
        byte[] file = File(width, height, bits, Encode(stored, width, bits, 300), Record((byte)version1, 300, points, bigEndian: bigEndian), bigEndian);
        using RawFile raw = RawFile.Open(file);

        RawImage image = raw.Decode();

        Assert.Equal(stored.Select(v => (ushort)Linearized(points, bits, v)).ToArray(), image.Mosaic.ToArray());
        Assert.Equal(RawCompression.NikonCompressed, raw.Metadata.Compression);
        Assert.Equal(bits, image.BitsPerSample);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_type_1_image_is_decoded_through_its_curve_taken_as_it_is(bool bigEndian)
    {
        ushort[] points = new ushort[683];
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = (ushort)Math.Min(4095, i * i / 100);
        }

        int[] stored = Accumulated(64 * 48, 682, 3, 40);
        byte[] file = File(64, 48, 12, Encode(stored, 64, 12, 328), Record(0x10, 328, points, bigEndian: bigEndian, length: 12 + (683 * 2) + 34), bigEndian);
        using RawFile raw = RawFile.Open(file);

        Assert.Equal(stored.Select(v => points[v]).ToArray(), raw.Decode().Mosaic.ToArray());
    }

    [Fact]
    public void The_interpolation_between_two_points_of_the_curve_rounds_down()
    {
        // 12 bit: a point every 4 positions. Points 0 and 1 are 0 and 10, so the positions 0 to 3 give 0, 2, 5, 7.
        ushort[] points = Points(12);
        points[0] = 0;
        points[1] = 10;
        int[] stored = [0, 1, 2, 3, 4, 5, 6, 7];
        using RawFile raw = RawFile.Open(File(4, 2, 12, Encode(stored, 4, 12, 0), Record(0x20, 0, points)));

        ushort[] decoded = raw.Decode().Mosaic.ToArray();

        Assert.Equal(new ushort[] { 0, 2, 5, 7 }, decoded[..4]);
        Assert.Equal(Enumerable.Range(4, 4).Select(v => (ushort)Linearized(points, 12, v)).ToArray(), decoded[4..]);
    }

    [Fact]
    public void An_accumulated_value_a_little_outside_the_curve_is_moved_to_the_nearest_end()
    {
        ushort[] points = Points(12);
        int[] stored = [-32, 1055, 1023, 1024];
        using RawFile raw = RawFile.Open(File(2, 2, 12, Encode(stored, 2, 12, 300), Record(0x20, 300, points)));

        ushort[] decoded = raw.Decode().Mosaic.ToArray();

        Assert.Equal(Linearized(points, 12, 0), decoded[0]);
        Assert.Equal(Linearized(points, 12, 1023), decoded[1]);
        Assert.Equal(decoded[1], decoded[2]);
        Assert.Equal(decoded[1], decoded[3]);
    }

    [Theory]
    [InlineData(-33)]
    [InlineData(1056)]
    [InlineData(3000)]
    public void An_accumulated_value_far_outside_the_curve_is_reported_as_corrupt(int stored)
    {
        using RawFile raw = RawFile.Open(File(2, 2, 12, Encode([stored, 0, 0, 0], 2, 12, 300), Record(0x20, 300, Points(12))));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(14)]
    public void The_second_code_is_used_from_the_row_the_record_gives(int bits)
    {
        const int width = 16, height = 12, split = 5;
        int[] stored = Accumulated(width * height, (1 << (bits - 2)) - 1, 7, 12);
        ushort[] points = Points(bits);
        byte[] file = File(width, height, bits, Encode(stored, width, bits, 200, split), Record(0x20, 200, points, split));
        using RawFile raw = RawFile.Open(file);

        Assert.Equal(stored.Select(v => (ushort)Linearized(points, bits, v)).ToArray(), raw.Decode().Mosaic.ToArray());
    }

    [Fact]
    public void A_symbol_with_a_shift_gives_a_difference_with_its_low_bits_implied()
    {
        // Row 0 is coded with the first code; row 1 (the second code) starts with the symbol 0x39 (9 bits, shift 3): the code 00, then
        // 9 - 3 = 6 bits. The bits 100000 give 1000001 followed by 000, dropping the last bit: 100000100 = 260. The bits 000000 give
        // 0000001 000 -> 000000100 = 4, whose top bit is clear, so 4 - 2^9 = -508 (the shift is not zero: no minus one).
        const ushort start = 600;
        var first = Codes(NikonLossyDecoder.Counts12, NikonLossyDecoder.Symbols12, true);
        var second = Codes(NikonLossyDecoder.Counts12Split, NikonLossyDecoder.Symbols12Split, true);
        foreach ((int bitsRead, int expectedDifference) in new[] { (0b100000, 260), (0b000000, -508) })
        {
            var writer = new BitWriter();
            // Row 0: two samples equal to the starting values (difference 0).
            writer.Put(first[0].Code, first[0].Length);
            writer.Put(first[0].Code, first[0].Length);
            // Row 1, first sample: the shifted symbol; second sample: no difference.
            writer.Put(0b00, 2);
            writer.Put(bitsRead, 6);
            writer.Put(second[0].Code, second[0].Length);
            ushort[] points = new ushort[257];
            for (int k = 0; k < points.Length; k++)
            {
                points[k] = (ushort)Math.Min(4095, k * 16);
            }

            using RawFile raw = RawFile.Open(File(2, 2, 12, writer.Finish(), Record(0x20, start, points, split: 1)));

            ushort[] decoded = raw.Decode().Mosaic.ToArray();

            Assert.Equal(Linearized(points, 12, start), decoded[0]);
            Assert.Equal(Linearized(points, 12, start + expectedDifference), decoded[2]);
            Assert.Equal(Linearized(points, 12, start), decoded[3]);
        }
    }

    [Fact]
    public void The_bytes_the_stream_uses_are_reported_for_checking_against_the_strip()
    {
        int[] stored = Accumulated(64 * 48, 1023, 11, 30);
        byte[] strip = Encode(stored, 64, 12, 300);
        byte[] file = File(64, 48, 12, strip, Record(0x20, 300, Points(12)));
        using var source = ByteSource.FromMemory(file);
        RawStructure structure = new NefStructureReader().Read(source);

        long used = NikonLossyDecoder.Decode(source, structure, structure.CompressionHeader!.Value, new ushort[64 * 48], CancellationToken.None);

        Assert.Equal(strip.Length, used);
    }

    /// <summary>A row whose last samples all fall by 31, which the first 12 bit code writes as zero bits only: the stream ends with zero bytes.</summary>
    private static (int[] Stored, byte[] Strip) ImageEndingInZeros()
    {
        const int width = 32, height = 4;
        int[] stored = Accumulated(width * height, 1023, 5, 10);
        for (int i = (width * height) - 6; i < width * height; i++)
        {
            stored[i] = stored[i - 2] - 31;
        }

        return (stored, Encode(stored, width, 12, 300));
    }

    [Fact]
    public void A_stream_that_misses_even_one_byte_is_reported_as_corrupt()
    {
        (_, byte[] strip) = ImageEndingInZeros();

        using RawFile raw = RawFile.Open(File(32, 4, 12, strip[..^1], Record(0x20, 300, Points(12))));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_strip_that_ends_early_is_reported_as_corrupt()
    {
        int[] stored = Accumulated(64 * 48, 1023, 2, 200);
        byte[] strip = Encode(stored, 64, 12, 300);

        using RawFile raw = RawFile.Open(File(64, 48, 12, strip[..(strip.Length / 2)], Record(0x20, 300, Points(12))));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
        Assert.Throws<CorruptRawFileException>(() => raw.Decode(new ushort[64 * 48]));
    }

    public static TheoryData<string, byte[]> DamagedRecords()
    {
        ushort[] points = Points(12);
        byte[] tooMany = Record(0x20, 300, points);
        BinaryPrimitives.WriteUInt16LittleEndian(tooMany.AsSpan(10), 0xFFFF);
        byte[] fewPoints = Record(0x20, 300, points[..100]);
        byte[] outOfRange = Record(0x20, 300, points);
        BinaryPrimitives.WriteUInt16LittleEndian(outOfRange.AsSpan(12 + 20), 4096);
        byte[] pointsBeyondRecord = Record(0x20, 300, points, length: 100);
        BinaryPrimitives.WriteUInt16LittleEndian(pointsBeyondRecord.AsSpan(10), 257);
        byte[] oneEntry = Record(0x10, 300, [5], length: 14);
        return new TheoryData<string, byte[]>
        {
            { "too many points", tooMany },
            { "not 257 points", fewPoints },
            { "a point out of range", outOfRange },
            { "points beyond the record", pointsBeyondRecord },
            { "a record too short", Record(0x20, 300, points)[..11] },
            { "a single point", oneEntry },
            { "a type 2 record without the row of the second code", Record(0x20, 300, points, length: 12 + (257 * 2)) },
        };
    }

    [Theory]
    [MemberData(nameof(DamagedRecords))]
    public void A_damaged_record_is_reported_as_corrupt(string name, byte[] record)
    {
        Assert.NotNull(name);
        byte[] strip = Encode(Accumulated(16 * 8, 1023, 1, 10), 16, 12, 300);
        using RawFile raw = RawFile.Open(File(16, 8, 12, strip, record));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void Variants_the_library_does_not_know_are_reported_as_unsupported()
    {
        byte[] strip = Encode(Accumulated(16 * 8, 1023, 1, 10), 16, 12, 300);
        ushort[] points = Points(12);
        foreach (byte[] record in new[] { Record(0x30, 300, points), Record(0x00, 300, points) })
        {
            using RawFile raw = RawFile.Open(File(16, 8, 12, strip, record));

            Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
        }

        byte[] type1At14 = File(16, 8, 14, strip, Record(0x10, 300, new ushort[683], length: 12 + (683 * 2) + 34));
        using RawFile fourteen = RawFile.Open(type1At14);
        Assert.Throws<UnsupportedCompressionException>(() => fourteen.Decode());
    }

    [Fact]
    public void A_cancelled_decoding_of_a_lossy_image_stops()
    {
        int[] stored = Accumulated(64 * 128, 1023, 6, 50);
        using RawFile raw = RawFile.Open(File(64, 128, 12, Encode(stored, 64, 12, 300), Record(0x20, 300, Points(12))));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => raw.Decode(cancelled.Token));
    }

    [Fact]
    public void A_damaged_lossy_file_fails_to_decode_only_with_a_raw_exception()
    {
        byte[] intact = File(32, 16, 12, Encode(Accumulated(32 * 16, 1023, 4, 100), 32, 12, 300), Record(0x20, 300, Points(12), split: 9));
        var random = new Random(11);
        for (int attempt = 0; attempt < 3000; attempt++)
        {
            byte[] file = (byte[])intact.Clone();
            for (int k = 0; k < 1 + random.Next(4); k++)
            {
                file[random.Next(file.Length)] = (byte)random.Next(256);
            }

            if (attempt % 5 == 0)
            {
                file = file[..random.Next(file.Length)];
            }

            try
            {
                using RawFile raw = RawFile.Open(file);
                raw.Decode();
            }
            catch (RawException)
            {
            }
        }
    }

    [Fact]
    public void Decoding_a_lossy_image_into_a_buffer_does_not_allocate_more_than_a_little()
    {
        int[] stored = Accumulated(64 * 48, 1023, 5, 50);
        using RawFile raw = RawFile.Open(File(64, 48, 12, Encode(stored, 64, 12, 300), Record(0x20, 300, Points(12))));
        ushort[] buffer = new ushort[64 * 48];
        raw.Decode(buffer); // warms the pools of buffers

        long before = GC.GetAllocatedBytesForCurrentThread();
        raw.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 512, $"{allocated} bytes allocated");
    }

    [Fact]
    public void An_image_whose_size_the_strip_cannot_hold_is_refused_before_anything_is_allocated()
    {
        byte[] file = File(1_000_000, 2_000, 14, new byte[64], Record(0x20, 300, Points(14)));
        using RawFile raw = RawFile.Open(file);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100_000);
    }

    [Fact]
    public void The_codes_are_prefix_codes_and_the_minimum_size_is_the_shortest_sample()
    {
        (byte[] Counts, byte[] Symbols, int Bits)[] codes =
        [
            (NikonLossyDecoder.Counts12, NikonLossyDecoder.Symbols12, 12),
            (NikonLossyDecoder.Counts12Split, NikonLossyDecoder.Symbols12Split, 12),
            (NikonLossyDecoder.Counts14, NikonLossyDecoder.Symbols14, 14),
            (NikonLossyDecoder.Counts14Split, NikonLossyDecoder.Symbols14Split, 14),
        ];
        foreach ((byte[] counts, byte[] symbols, int bits) in codes)
        {
            Assert.Equal(counts.Sum(c => c), symbols.Length);
            double kraft = 0;
            for (int length = 1; length <= counts.Length; length++)
            {
                kraft += counts[length - 1] * Math.Pow(2, -length);
            }

            Assert.InRange(kraft, 0.99, 1.0);
            Assert.All(symbols, s => Assert.InRange((s & 15) - (s >> 4), 0, bits));
        }

        // 12 bit: the shortest code is 5 bits (symbol 0, length 5); a sample takes at least 5 bits. 14 bit: 6 bits.
        Assert.Equal(100 * 100 * 5L / 8, NikonLossyDecoder.MinimumBytes(100, 100, 12));
        Assert.Equal(100 * 100 * 6L / 8, NikonLossyDecoder.MinimumBytes(100, 100, 14));
    }
}
