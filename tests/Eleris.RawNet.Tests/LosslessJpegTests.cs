using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class LosslessJpegTests
{
    private static ushort[] Samples(int count, int precision, int seed, int noise = 40)
    {
        var random = new Random(seed);
        int max = (1 << precision) - 1;
        int level = max / 3;
        ushort[] samples = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            level = Math.Clamp(level + random.Next(-noise, noise + 1), 0, max);
            samples[i] = (ushort)level;
        }

        return samples;
    }

    private static ushort[] Noise(int count, int precision, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => (ushort)random.Next(0, 1 << precision))];
    }

    private static ushort[] Decode(byte[] stream, int width, int height, int components, long offset = 0, long? length = null)
    {
        ushort[] destination = new ushort[width * height * components];
        long used = LosslessJpegDecoder.Decode(ByteSource.FromMemory(stream), offset, length ?? stream.Length - offset, destination, CancellationToken.None);
        Assert.True(used > 0);
        return destination;
    }

    private static void RoundTrip(ushort[] samples, int width, int height, int components, int precision, LosslessJpegOptions? options = null)
    {
        byte[] stream = LosslessJpegEncoder.Encode(samples, width, height, components, precision, options);
        ushort[] decoded = Decode(stream, width, height, components);
        int shift = options?.PointTransform ?? 0;
        ushort[] expected = shift == 0 ? samples : [.. samples.Select(s => (ushort)((s >> shift) << shift))];
        Assert.Equal(expected, decoded);
    }

    public static TheoryData<int, int, int> PrecisionsComponentsPredictors()
    {
        var data = new TheoryData<int, int, int>();
        foreach (int precision in new[] { 8, 12, 14, 16 })
        {
            foreach (int components in new[] { 1, 2, 3, 4 })
            {
                for (int predictor = 1; predictor <= 7; predictor++)
                {
                    data.Add(precision, components, predictor);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PrecisionsComponentsPredictors))]
    public void Every_precision_component_count_and_predictor_round_trips(int precision, int components, int predictor)
    {
        const int width = 37, height = 23;
        RoundTrip(Samples(width * height * components, precision, precision + predictor, 300), width, height, components, precision, new LosslessJpegOptions { Predictor = predictor });
        RoundTrip(Noise(width * height * components, precision, predictor), width, height, components, precision, new LosslessJpegOptions { Predictor = predictor, Shape = HuffmanShape.Skewed });
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(16)]
    public void Small_precisions_round_trip(int precision) =>
        RoundTrip(Noise(30 * 20, precision, 3), 30, 20, 1, precision, new LosslessJpegOptions { Predictor = 4 });

    [Theory]
    [InlineData(12, 1, 1)]
    [InlineData(12, 4, 7)]
    [InlineData(16, 1, 3)]
    [InlineData(16, 15, 2)]
    [InlineData(8, 7, 5)]
    public void The_point_transform_is_undone(int precision, int transform, int predictor) =>
        RoundTrip(Noise(41 * 17 * 2, precision, transform), 41, 17, 2, precision, new LosslessJpegOptions { Predictor = predictor, PointTransform = transform });

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(37)]
    [InlineData(74)]
    [InlineData(100)]
    [InlineData(10_000)]
    public void Restart_intervals_round_trip_whether_or_not_they_align_with_rows(int interval)
    {
        const int width = 37, height = 23;
        for (int predictor = 1; predictor <= 7; predictor++)
        {
            RoundTrip(Samples(width * height * 3, 14, interval, 500), width, height, 3, 14, new LosslessJpegOptions { Predictor = predictor, RestartInterval = interval });
        }

        RoundTrip(Noise(width * height, 12, interval), width, height, 1, 12, new LosslessJpegOptions { RestartInterval = interval, Padding = true, PointTransform = 2, Predictor = 6 });
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 40)]
    [InlineData(40, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(65, 7)]
    public void Odd_sizes_round_trip(int width, int height)
    {
        for (int predictor = 1; predictor <= 7; predictor++)
        {
            RoundTrip(Noise(width * height * 2, 14, width), width, height, 2, 14, new LosslessJpegOptions { Predictor = predictor });
        }
    }

    [Fact]
    public void Category_16_differences_round_trip()
    {
        ushort[] samples = [0, 32768, 0, 32768, 65535, 0, 0, 65535, 32767, 0, 65535, 32768];
        RoundTrip(samples, 4, 3, 1, 16);
        RoundTrip(samples, 6, 2, 1, 16, new LosslessJpegOptions { Predictor = 4 });
        RoundTrip(samples, 2, 3, 2, 16, new LosslessJpegOptions { Shape = HuffmanShape.Skewed, Predictor = 7 });
    }

    [Fact]
    public void Stuffed_bytes_and_markers_inside_the_data_are_handled()
    {
        ushort[] samples = Noise(64 * 64, 8, 9);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 64, 64, 1, 8, new LosslessJpegOptions { RestartInterval = 100 });
        Assert.True(Contains(stream, 0xFF, 0x00));
        Assert.True(Contains(stream, 0xFF, 0xD0) && Contains(stream, 0xFF, 0xD7) && Contains(stream, 0xFF, 0xD1));
        Assert.Equal(samples, Decode(stream, 64, 64, 1));

        // Samples whose codes and differences are all ones: many FF bytes.
        ushort[] ones = [.. Enumerable.Range(0, 400).Select(i => (ushort)(i % 2 == 0 ? 255 : 0))];
        byte[] stuffed = LosslessJpegEncoder.Encode(ones, 20, 20, 1, 8, new LosslessJpegOptions { Predictor = 1 });
        Assert.Equal(ones, Decode(stuffed, 20, 20, 1));
    }

    private static bool Contains(byte[] data, byte a, byte b)
    {
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (data[i] == a && data[i + 1] == b)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void Several_tables_redefined_tables_separate_scans_and_padding_round_trip()
    {
        const int width = 33, height = 19;
        ushort[] samples = Samples(width * height * 3, 12, 4, 200);
        RoundTrip(samples, width, height, 3, 12, new LosslessJpegOptions { TwoTables = true });
        RoundTrip(samples, width, height, 3, 12, new LosslessJpegOptions { RedefineTables = true, Shape = HuffmanShape.Skewed });
        RoundTrip(samples, width, height, 3, 12, new LosslessJpegOptions { SeparateScans = true, Predictor = 5, RestartInterval = 50 });
        RoundTrip(samples, width, height, 3, 12, new LosslessJpegOptions { Padding = true });
    }

    [Fact]
    public void The_stream_can_lie_inside_a_larger_range_and_the_length_it_used_is_returned()
    {
        ushort[] samples = Samples(50 * 10 * 2, 14, 1);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 50, 10, 2, 14);
        byte[] file = [.. new byte[17], .. stream, .. new byte[] { 1, 2, 3, 4, 5 }];
        ushort[] decoded = new ushort[1000];
        long used = LosslessJpegDecoder.Decode(ByteSource.FromMemory(file), 17, file.Length - 17, decoded, CancellationToken.None);
        Assert.Equal(stream.Length, used);
        Assert.Equal(samples, decoded);

        LosslessJpegFrame frame = LosslessJpegDecoder.ReadHeader(ByteSource.FromMemory(file), 17, file.Length - 17);
        Assert.Equal(new LosslessJpegFrame(50, 10, 2, 14), frame);
        Assert.Equal(1000, frame.SampleCount);
    }

    [Fact]
    public void A_stream_larger_than_the_buffer_is_decoded()
    {
        const int width = 700, height = 600;
        ushort[] samples = Noise(width * height * 2, 14, 12);
        byte[] stream = LosslessJpegEncoder.Encode(samples, width, height, 2, 14, new LosslessJpegOptions { Predictor = 7 });
        Assert.True(stream.Length > 1_000_000);
        Assert.Equal(samples, Decode(stream, width, height, 2));
    }

    [Fact]
    public void Cancellation_is_honoured()
    {
        byte[] stream = LosslessJpegEncoder.Encode(Samples(1000, 12, 1), 10, 100, 1, 12);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => LosslessJpegDecoder.Decode(ByteSource.FromMemory(stream), 0, stream.Length, new ushort[1000], cts.Token));
    }

    [Fact]
    public void Decoding_into_a_buffer_does_not_allocate_more_than_a_little()
    {
        ushort[] samples = Samples(200 * 100 * 2, 14, 5);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 200, 100, 2, 14, new LosslessJpegOptions { RestartInterval = 700 });
        using ByteSource source = ByteSource.FromMemory(stream);
        ushort[] destination = new ushort[samples.Length];
        LosslessJpegDecoder.Decode(source, 0, stream.Length, destination, CancellationToken.None); // warms the pools

        long before = GC.GetAllocatedBytesForCurrentThread();
        LosslessJpegDecoder.Decode(source, 0, stream.Length, destination, CancellationToken.None);
        LosslessJpegDecoder.ReadHeader(source, 0, stream.Length);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 512, $"{allocated} bytes allocated");
    }

    // --- Damaged and unsupported streams.

    private static byte[] Valid(LosslessJpegOptions? options = null, int components = 2) =>
        LosslessJpegEncoder.Encode(Samples(24 * 16 * components, 12, 2, 300), 24, 16, components, 12, options);

    private static void AssertTyped(byte[] stream, int samples = 24 * 16 * 4)
    {
        try
        {
            LosslessJpegDecoder.Decode(ByteSource.FromMemory(stream), 0, stream.Length, new ushort[samples], CancellationToken.None);
        }
        catch (RawException)
        {
        }
    }

    [Fact]
    public void Every_truncation_of_a_stream_is_a_typed_error()
    {
        foreach (LosslessJpegOptions options in new[] { new LosslessJpegOptions(), new LosslessJpegOptions { RestartInterval = 20, Padding = true }, new LosslessJpegOptions { SeparateScans = true } })
        {
            byte[] stream = Valid(options);
            for (int length = 0; length < stream.Length; length++)
            {
                byte[] cut = stream[..length];
                Assert.ThrowsAny<RawException>(() => LosslessJpegDecoder.Decode(ByteSource.FromMemory(cut), 0, cut.Length, new ushort[24 * 16 * 2], CancellationToken.None));
                if (length < 30)
                {
                    AssertHeaderTyped(cut);
                }
            }
        }
    }

    private static void AssertHeaderTyped(byte[] stream)
    {
        try
        {
            LosslessJpegDecoder.ReadHeader(ByteSource.FromMemory(stream), 0, stream.Length);
        }
        catch (RawException)
        {
        }
    }

    private static byte[] Patch(byte[] stream, int at, params byte[] bytes)
    {
        byte[] copy = (byte[])stream.Clone();
        bytes.CopyTo(copy, at);
        return copy;
    }

    private static int Find(byte[] data, byte marker)
    {
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == marker)
            {
                return i;
            }
        }

        throw new InvalidOperationException();
    }

    [Fact]
    public void Wrong_markers_are_refused()
    {
        byte[] stream = Valid();
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, 0, 0x00), 24, 16, 2)); // no SOI
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, 1, 0xD9), 24, 16, 2)); // EOI first
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, 2, 0x00), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, Find(stream, 0xC3) + 1, 0xDA), 24, 16, 2)); // scan before frame
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, Find(stream, 0xC3) + 1, 0x01), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, stream.Length - 1, 0xDA), 24, 16, 2)); // no EOI
        Assert.Throws<CorruptRawFileException>(() => Decode([.. stream, 0], 24, 16, 2, length: stream.Length - 2)); // truncated before EOI
    }

    [Fact]
    public void A_frame_header_other_than_lossless_huffman_is_unsupported()
    {
        byte[] stream = Valid();
        int sof = Find(stream, 0xC3);
        foreach (byte kind in new byte[] { 0xC0, 0xC1, 0xC2, 0xC5, 0xC9, 0xCB, 0xCF })
        {
            Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 1, kind), 24, 16, 2));
        }

        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 4, 1), 24, 16, 2)); // precision 1
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 4, 17), 24, 16, 2));
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 4, 0), 24, 16, 2));
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 5, 0, 0), 24, 16, 2)); // height 0 (DNL)
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 11, 0x21), 24, 16, 2)); // subsampling
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sof + 11, 0x12), 24, 16, 2));
        byte[] five = [.. stream[..sof], 0xFF, 0xC3, 0, 23, 12, 0, 16, 0, 24, 5, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0, 4, 0x11, 0, 5, 0x11, 0, .. stream[(sof + 4 + 6 + 6)..]];
        Assert.Throws<UnsupportedFormatException>(() => Decode(five, 24, 16, 2)); // 5 components
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sof + 9, 5), 24, 16, 2)); // count and length disagree
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sof + 9, 0), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sof + 7, 0, 0), 24, 16, 2)); // width 0
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sof + 13, 1), 24, 16, 2)); // same component id twice
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sof + 2, 0, 5), 24, 16, 2)); // length
    }

    [Fact]
    public void A_scan_that_is_not_lossless_or_not_valid_is_refused()
    {
        byte[] stream = Valid();
        int sos = Find(stream, 0xDA);
        Assert.Throws<UnsupportedFormatException>(() => Decode(Patch(stream, sos + 2 + 2 + 1 + 4, 0), 24, 16, 2)); // predictor 0
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 2 + 2 + 1 + 4, 8), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 2 + 2 + 1 + 5, 1), 24, 16, 2)); // Se
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 2 + 2 + 1 + 6, 12), 24, 16, 2)); // Pt >= precision
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 2 + 2 + 1 + 6, 0x10), 24, 16, 2)); // Ah
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 4, 9), 24, 16, 2)); // unknown component count
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 5, 9), 24, 16, 2)); // unknown component
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 7, 1), 24, 16, 2)); // same component twice
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 6, 0x30), 24, 16, 2)); // table never defined
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, sos + 6, 0x50), 24, 16, 2)); // table index out of range
    }

    [Fact]
    public void A_missing_component_or_table_is_refused()
    {
        byte[] separate = Valid(new LosslessJpegOptions { SeparateScans = true });
        // Drop the second scan: EOI comes with a component missing.
        int secondScan = IndexOfSecond(separate, 0xDA);
        byte[] missing = [.. separate[..secondScan], 0xFF, 0xD9];
        Assert.Throws<CorruptRawFileException>(() => Decode(missing, 24, 16, 2));

        byte[] stream = Valid();
        int dht = Find(stream, 0xC4);
        int dhtEnd = dht + 2 + (stream[dht + 2] << 8 | stream[dht + 3]);
        byte[] noTable = [.. stream[..dht], .. stream[dhtEnd..]];
        Assert.Throws<CorruptRawFileException>(() => Decode(noTable, 24, 16, 2));
    }

    private static int IndexOfSecond(byte[] data, byte marker)
    {
        int first = Find(data, marker);
        for (int i = first + 2; i + 1 < data.Length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == marker)
            {
                return i;
            }
        }

        throw new InvalidOperationException();
    }

    [Fact]
    public void Invalid_tables_are_refused()
    {
        byte[] stream = Valid();
        int dht = Find(stream, 0xC4);
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dht + 4, 0x50), 24, 16, 2)); // table index
        // Too many codes of length 1.
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dht + 5, 3), 24, 16, 2));
        // Table longer than its segment.
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dht + 5 + 4, 200), 24, 16, 2));
        // Odd segment lengths.
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dht + 2, 0, 1), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, Find(stream, 0xDA) + 2, 0xFF, 0xFF), 24, 16, 2));
    }

    [Fact]
    public void A_bad_restart_marker_is_refused()
    {
        byte[] stream = Valid(new LosslessJpegOptions { RestartInterval = 20 });
        int rst = Find(stream, 0xD0);
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, rst + 1, 0xD3), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, rst + 1, 0xD9), 24, 16, 2));
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, rst, 0x12), 24, 16, 2));
        int dri = Find(stream, 0xDD);
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dri + 3, 0, 5), 24, 16, 2)); // wrong length
        Assert.Throws<CorruptRawFileException>(() => Decode(Patch(stream, dri + 5, 0, 3), 24, 16, 2)); // interval does not match the data
    }

    [Fact]
    public void Absurd_sizes_are_refused_without_allocating_much()
    {
        byte[] stream = Valid();
        int sof = Find(stream, 0xC3);
        byte[] huge = Patch(stream, sof + 5, 0xFF, 0xFF, 0xFF, 0xFF);
        ushort[] destination = new ushort[24 * 16 * 2];

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.Decode(ByteSource.FromMemory(huge), 0, huge.Length, destination, CancellationToken.None));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100_000);

        // The header alone refuses a size the data cannot hold, so a caller may allocate from it.
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.ReadHeader(ByteSource.FromMemory(huge), 0, huge.Length));

        // A frame that fits the destination but not the data.
        byte[] small = Valid();
        ushort[] big = new ushort[2_000_000];
        byte[] claims = Patch(small, sof + 5, 0x03, 0xE8, 0x03, 0xE8); // 1000 x 1000
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.Decode(ByteSource.FromMemory(claims), 0, claims.Length, big, CancellationToken.None));
    }

    [Fact]
    public void A_table_with_more_than_256_symbols_is_refused()
    {
        byte[] stream = Valid();
        int dht = Find(stream, 0xC4);
        byte[] counts = new byte[16];
        counts[8] = 255;
        counts[9] = 255;
        byte[] segment = [0xFF, 0xC4, 0x02, 0x13, 0x00, .. counts, .. new byte[510]];
        segment[2] = (byte)((segment.Length - 2) >> 8);
        segment[3] = (byte)(segment.Length - 2);
        byte[] bad = [.. stream[..dht], .. segment, .. stream[dht..]];
        Assert.Throws<CorruptRawFileException>(() => Decode(bad, 24, 16, 2));
    }

    [Fact]
    public void A_destination_that_is_too_small_is_refused()
    {
        byte[] stream = Valid();
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.Decode(ByteSource.FromMemory(stream), 0, stream.Length, new ushort[10], CancellationToken.None));
    }

    [Fact]
    public void A_range_outside_the_source_is_refused()
    {
        byte[] stream = Valid();
        ByteSource source = ByteSource.FromMemory(stream);
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.ReadHeader(source, -1, 10));
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.ReadHeader(source, 0, stream.Length + 1));
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.ReadHeader(source, stream.Length + 1, 0));
        Assert.Throws<CorruptRawFileException>(() => LosslessJpegDecoder.ReadHeader(source, long.MaxValue, 10));
    }

    [Fact]
    public void Data_with_a_category_above_16_or_a_missing_code_is_refused()
    {
        // A table where symbol 17 has the first code, then every data bit pattern is read with it.
        byte[] stream = Valid();
        int dht = Find(stream, 0xC4);
        byte[] bad = Patch(stream, dht + 2 + 2 + 1 + 16, 17); // first symbol of table 0 (category 0 code) becomes 17
        Assert.Throws<CorruptRawFileException>(() => Decode(bad, 24, 16, 2));
    }

    [Fact]
    public void Garbage_after_the_data_or_an_incomplete_table_is_refused()
    {
        byte[] stream = Valid();
        int eoi = stream.Length - 2;
        Assert.Throws<CorruptRawFileException>(() => Decode([.. stream[..eoi], 0x12, 0x34, .. stream[eoi..]], 24, 16, 2));

        // A table with only two short codes: the data holds a pattern with no code.
        ushort[] samples = Noise(16 * 16, 12, 1);
        byte[] skewed = LosslessJpegEncoder.Encode(samples, 16, 16, 1, 12, new LosslessJpegOptions { Shape = HuffmanShape.Skewed });
        int dht = Find(skewed, 0xC4);
        byte[] incomplete = Patch(skewed, dht + 5, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.ThrowsAny<RawException>(() => Decode(incomplete, 16, 16, 1));
    }

    [Fact]
    public void Random_damage_gives_only_typed_errors()
    {
        var random = new Random(20240607);
        LosslessJpegOptions[] variants =
        [
            new(),
            new() { RestartInterval = 17, Predictor = 4 },
            new() { SeparateScans = true, Predictor = 7, Shape = HuffmanShape.Skewed },
            new() { PointTransform = 3, Padding = true, TwoTables = true, Predictor = 6 },
        ];
        int survived = 0;
        for (int iteration = 0; iteration < 4000; iteration++)
        {
            byte[] stream = Valid(variants[iteration % variants.Length], components: 1 + (iteration % 3));
            int flips = random.Next(1, 5);
            for (int f = 0; f < flips; f++)
            {
                // Half of the flips hit the headers, where the structure is.
                int at = random.Next(2) == 0 ? random.Next(Math.Min(stream.Length, 120)) : random.Next(stream.Length);
                stream[at] = (byte)random.Next(256);
            }

            try
            {
                LosslessJpegDecoder.Decode(ByteSource.FromMemory(stream), 0, stream.Length, new ushort[24 * 16 * 4], CancellationToken.None);
                survived++;
            }
            catch (RawException)
            {
            }

            AssertHeaderTyped(stream);
        }

        Assert.True(survived < 4000);
    }

    private static ushort[] Jumps(int count) => [.. Enumerable.Range(0, count).Select(i => (ushort)((i * 7 % 5 == 0) ? 32768 : (i % 3 == 0 ? 0 : i * 11 % 40000)))];

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 6)]
    public void A_difference_of_category_16_has_no_extra_bits_as_the_standard_says(int components, int predictor)
    {
        ushort[] samples = Jumps(24 * 16 * components);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 24, 16, components, 16, new LosslessJpegOptions { Predictor = predictor });

        Assert.Equal(samples, Decode(stream, 24, 16, components));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 4)]
    public void A_stream_that_writes_16_bits_after_a_difference_of_category_16_is_decoded_too(int components, int predictor)
    {
        // Seen in camera files: the standard has no extra bits for category 16, some encoders write 16.
        ushort[] samples = Jumps(24 * 16 * components);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 24, 16, components, 16, new LosslessJpegOptions { Predictor = predictor, SixteenBitExtra = true });

        Assert.Equal(samples, Decode(stream, 24, 16, components));
    }

    [Fact]
    public void One_more_byte_after_the_data_of_a_scan_is_tolerated_but_not_two()
    {
        ushort[] samples = Samples(24 * 16 * 2, 12, 2, 300);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 24, 16, 2, 12, new LosslessJpegOptions { ExtraByte = true });

        Assert.Equal(samples, Decode(stream, 24, 16, 2));
        Assert.Equal(samples, Decode(LosslessJpegEncoder.Encode(samples, 24, 16, 2, 12, new LosslessJpegOptions { ExtraByte = true, SeparateScans = true }), 24, 16, 2));

        byte[] two = [.. stream[..^2], 0x66, .. stream[^2..]];
        Assert.Throws<CorruptRawFileException>(() => Decode(two, 24, 16, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Streams_with_extra_bits_and_complete_tables_still_come_out_right(bool skewed)
    {
        // With every category defined, the strict pass has no missing code to stop on: the misaligned end must.
        ushort[] samples = Jumps(32 * 20 * 2);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 32, 20, 2, 16, new LosslessJpegOptions { SixteenBitExtra = true, Shape = skewed ? HuffmanShape.Skewed : HuffmanShape.Flat });

        Assert.Equal(samples, Decode(stream, 32, 20, 2));
    }

    [Fact]
    public void The_mode_of_a_stream_with_category_16_is_remembered_and_dropped_when_the_next_stream_is_standard()
    {
        ushort[] samples = Jumps(24 * 16);
        byte[] extra = LosslessJpegEncoder.Encode(samples, 24, 16, 1, 16, new LosslessJpegOptions { SixteenBitExtra = true });
        byte[] standard = LosslessJpegEncoder.Encode(samples, 24, 16, 1, 16);
        ByteSource Source(byte[] data) => ByteSource.FromMemory(data);
        bool mode = false;
        ushort[] destination = new ushort[24 * 16];

        LosslessJpegDecoder.Decode(Source(extra), 0, extra.Length, destination, ref mode, CancellationToken.None);
        Assert.True(mode);
        Assert.Equal(samples, destination);

        Array.Clear(destination);
        LosslessJpegDecoder.Decode(Source(standard), 0, standard.Length, destination, ref mode, CancellationToken.None);
        Assert.False(mode);
        Assert.Equal(samples, destination);

        Array.Clear(destination);
        LosslessJpegDecoder.Decode(Source(extra), 0, extra.Length, destination, ref mode, CancellationToken.None);
        LosslessJpegDecoder.Decode(Source(extra), 0, extra.Length, destination, ref mode, CancellationToken.None);
        Assert.True(mode);
        Assert.Equal(samples, destination);
    }

    [Fact]
    public void An_extra_byte_is_refused_between_restart_intervals_and_when_both_modes_fail()
    {
        ushort[] samples = Samples(24 * 16 * 2, 12, 2, 300);

        byte[] restarts = LosslessJpegEncoder.Encode(samples, 24, 16, 2, 12, new LosslessJpegOptions { ExtraByte = true, RestartInterval = 20 });
        Assert.Throws<CorruptRawFileException>(() => Decode(restarts, 24, 16, 2));

        byte[] cut = LosslessJpegEncoder.Encode(Jumps(24 * 16), 24, 16, 1, 16, new LosslessJpegOptions { SixteenBitExtra = true });
        Assert.Throws<CorruptRawFileException>(() => Decode(cut[..(cut.Length / 2)], 24, 16, 1));
    }

    [Fact]
    public void Damaged_streams_with_category_16_fail_with_a_RawException_in_both_modes()
    {
        var random = new Random(99);
        foreach (bool extra in new[] { false, true })
        {
            byte[] original = LosslessJpegEncoder.Encode(Jumps(24 * 16 * 2), 24, 16, 2, 16, new LosslessJpegOptions { SixteenBitExtra = extra });
            for (int iteration = 0; iteration < 500; iteration++)
            {
                byte[] stream = (byte[])original.Clone();
                for (int i = random.Next(1, 4); i > 0; i--)
                {
                    stream[random.Next(stream.Length)] = (byte)random.Next(256);
                }

                Exception? error = Record.Exception(() => Decode(stream, 24, 16, 2));
                Assert.True(error is null or RawException, $"{error?.GetType().Name}: {error?.Message}");
            }
        }
    }

    private sealed class CancellingSource(byte[] data, CancellationTokenSource cancellation, int cancelOnRead) : ByteSource
    {
        private int _reads;

        public override long Length => data.Length;

        public override void ReadExactly(long offset, Span<byte> destination)
        {
            if (++_reads == cancelOnRead)
            {
                cancellation.Cancel();
            }

            data.AsSpan(checked((int)offset), destination.Length).CopyTo(destination);
        }
    }

    [Fact]
    public void Cancelling_during_the_second_pass_stops_the_decoding()
    {
        byte[] stream = LosslessJpegEncoder.Encode(Jumps(24 * 16), 24, 16, 1, 16, new LosslessJpegOptions { SixteenBitExtra = true });
        using var cancellation = new CancellationTokenSource();
        // The strict pass reads the stream once and fails; the second pass starts with the next read.
        var source = new CancellingSource(stream, cancellation, 2);

        Assert.Throws<OperationCanceledException>(() => LosslessJpegDecoder.Decode(source, 0, stream.Length, new ushort[24 * 16], cancellation.Token));
    }
}
