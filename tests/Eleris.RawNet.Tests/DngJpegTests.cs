using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class DngJpegTests
{
    private static ushort[] Random(int count, int bits, int seed)
    {
        var random = new System.Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => (ushort)random.Next(1 << bits))];
    }

    // Smooth samples: a lossless JPEG of noise is large, but both are valid.
    private static ushort[] Smooth(int width, int height, int bits) =>
        [.. Enumerable.Range(0, width * height).Select(i => (ushort)(((i % width * 3) + (i / width * 5) + ((i * 7) % 11)) % (1 << bits)))];

    private static ushort[] Decode(SyntheticDngOptions options)
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        return raw.Decode().Mosaic.ToArray();
    }

    public static TheoryData<int, int, bool, bool> Layouts()
    {
        var data = new TheoryData<int, int, bool, bool>();
        foreach (int bits in new[] { 10, 12, 14, 16 })
        {
            foreach (int components in new[] { 1, 2, 4 })
            {
                foreach (bool tiled in new[] { false, true })
                {
                    data.Add(bits, components, tiled, bits % 4 == 0);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Lossless_JPEG_strips_and_tiles_are_decoded_whatever_the_frame_shape(int bits, int components, bool tiled, bool bigEndian)
    {
        // The height is not a multiple of the tile: the last row of tiles is coded at its full size and cropped.
        const int width = 24, height = 13;
        ushort[] samples = Random(width * height, bits, bits + components);
        var options = new SyntheticDngOptions
        {
            Width = width,
            Height = height,
            Bits = bits,
            Compression = 7,
            JpegComponents = components,
            Tiled = tiled,
            TileWidth = 8,
            TileHeight = 8,
            RowsPerStrip = 5,
            BigEndian = bigEndian,
            Samples = samples,
        };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        RawImage image = raw.Decode();

        Assert.Equal(RawCompression.Jpeg, raw.Metadata.Compression);
        Assert.Equal(samples, image.Mosaic.ToArray());
        Assert.Equal(bits, image.BitsPerSample);
        Assert.Equal((1 << bits) - 1, image.WhiteLevel);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Tiles_on_the_right_edge_are_cropped(int components)
    {
        const int width = 21, height = 19;
        ushort[] samples = Smooth(width, height, 12);
        var options = new SyntheticDngOptions { Width = width, Height = height, Compression = 7, JpegComponents = components, Tiled = true, TileWidth = 8, TileHeight = 8, Samples = samples };

        Assert.Equal(samples, Decode(options));
    }

    [Fact]
    public void A_single_column_of_tiles_wider_than_the_image_is_cropped()
    {
        const int width = 13, height = 9;
        ushort[] samples = Smooth(width, height, 12);
        var options = new SyntheticDngOptions { Width = width, Height = height, Compression = 7, Tiled = true, TileWidth = 16, TileHeight = 9, Samples = samples };

        Assert.Equal(samples, Decode(options));
        Assert.Equal(samples, Decode(options with { TileHeight = 16 }));
    }

    [Fact]
    public void A_single_strip_and_a_single_tile_cover_the_whole_image()
    {
        ushort[] samples = Smooth(16, 12, 14);

        Assert.Equal(samples, Decode(new SyntheticDngOptions { Bits = 14, Compression = 7, RowsPerStrip = 12, Samples = samples }));
        Assert.Equal(samples, Decode(new SyntheticDngOptions { Bits = 14, Compression = 7, Tiled = true, TileWidth = 16, TileHeight = 12, Samples = samples }));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 0)]
    [InlineData(5, 8)]
    [InlineData(7, 16)]
    public void The_predictor_and_the_restart_interval_of_the_stream_are_followed(int predictor, int restartInterval)
    {
        ushort[] samples = Smooth(24, 16, 12);
        var jpeg = new LosslessJpegOptions { Predictor = predictor, RestartInterval = restartInterval, Shape = HuffmanShape.Skewed };
        var options = new SyntheticDngOptions { Width = 24, Height = 16, Compression = 7, Tiled = true, TileWidth = 16, TileHeight = 8, JpegOptions = jpeg, Samples = samples };

        Assert.Equal(samples, Decode(options));
    }

    [Fact]
    public void The_linearization_table_is_applied_to_lossless_JPEG_samples()
    {
        ushort[] table = [.. Enumerable.Range(0, 100).Select(i => (ushort)(i * 5))];
        ushort[] samples = Smooth(24, 13, 12);
        var options = new SyntheticDngOptions { Width = 24, Height = 13, Compression = 7, Tiled = true, Samples = samples, LinearizationTable = table };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        RawImage image = raw.Decode();

        Assert.Equal(samples.Select(s => table[Math.Min((int)s, 99)]).ToArray(), image.Mosaic.ToArray());
        Assert.Equal(9, image.BitsPerSample);
    }

    [Fact]
    public void Streams_that_write_16_bits_after_a_category_16_difference_and_one_more_byte_are_decoded()
    {
        ushort[] samples = [.. Enumerable.Range(0, 16 * 12).Select(i => (ushort)(i % 3 == 0 ? 0 : 32768 + (i % 5)))];
        var jpeg = new LosslessJpegOptions { SixteenBitExtra = true, ExtraByte = true };
        var options = new SyntheticDngOptions { Bits = 16, Compression = 7, RowsPerStrip = 4, JpegOptions = jpeg, Samples = samples };

        Assert.Equal(samples, Decode(options));
    }

    [Fact]
    public void A_frame_with_another_number_of_samples_than_its_strip_is_corrupt()
    {
        byte[] wrong = LosslessJpegEncoder.Encode(Smooth(15, 6, 12), 15, 6, 1, 12);
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = [wrong, wrong] }));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_sample_that_does_not_fit_the_bits_of_the_image_is_corrupt_unless_a_table_maps_it()
    {
        ushort[] big = [.. Enumerable.Range(0, 16 * 6).Select(i => (ushort)(30000 + i))];
        byte[] stream = LosslessJpegEncoder.Encode(big, 16, 6, 1, 16);
        byte[][] data = [stream, stream];

        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = data }));
        Assert.Throws<CorruptRawFileException>(() => raw.Decode());

        using RawFile mapped = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = data, LinearizationTable = [.. Enumerable.Range(0, 4096).Select(i => (ushort)i)] }));
        Assert.All(mapped.Decode().Mosaic.ToArray(), s => Assert.Equal(4095, s));
    }

    [Fact]
    public void JPEG_that_is_not_lossless_is_a_compression_the_library_does_not_decode()
    {
        byte[] stream = LosslessJpegEncoder.Encode(Smooth(16, 6, 12), 16, 6, 1, 12);
        int sof = Array.IndexOf(stream, (byte)0xC3, 2);
        Assert.True(sof > 0 && stream[sof - 1] == 0xFF);
        stream[sof] = 0xC1; // extended sequential DCT
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = [stream, stream] }));

        UnsupportedCompressionException error = Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
        Assert.Equal(7, error.Code);
        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode(new ushort[16 * 12]));
    }

    [Fact]
    public void A_stream_that_ends_outside_its_strip_is_corrupt()
    {
        byte[] stream = LosslessJpegEncoder.Encode(Smooth(16, 6, 12), 16, 6, 1, 12);
        // The strip stops before the end of the stream.
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = [stream, stream[..^6]] }));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_linear_raw_image_in_JPEG_is_refused_as_a_format()
    {
        var options = new SyntheticDngOptions { Photometric = 34892, SamplesPerPixel = 3, Compression = 7, RawData = [new byte[100]] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
    }

    [Fact]
    public void Decoding_lossless_JPEG_can_be_cancelled()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7 }));
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => raw.Decode(source.Token));
    }

    [Fact]
    public void A_huge_strip_with_a_small_stream_is_refused_before_anything_is_allocated()
    {
        byte[] stream = LosslessJpegEncoder.Encode(Smooth(16, 6, 12), 16, 6, 1, 12);
        var options = new SyntheticDngOptions { Width = 1 << 20, Height = 1 << 20, RowsPerStrip = 1 << 20, Compression = 7, RawData = [stream] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() => raw.Decode());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error is RawException, error?.GetType().Name);
        Assert.True(allocated < 100_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void A_tile_whose_frame_claims_far_more_samples_than_its_data_is_refused()
    {
        // A valid stream of 4 x 4 samples, whose frame header is changed to claim 40000 x 40000.
        byte[] stream = LosslessJpegEncoder.Encode(Smooth(4, 4, 12), 4, 4, 1, 12);
        int sof = Array.IndexOf(stream, (byte)0xC3, 2);
        stream[sof + 4] = 0x9C;
        stream[sof + 5] = 0x40;
        stream[sof + 6] = 0x9C;
        stream[sof + 7] = 0x40;
        var options = new SyntheticDngOptions { Width = 40000, Height = 40000, RowsPerStrip = 40000, Compression = 7, RawData = [stream] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100_000);
    }

    [Fact]
    public void Decoding_lossless_JPEG_into_a_buffer_does_not_allocate_more_than_a_little()
    {
        var options = new SyntheticDngOptions
        {
            Width = 24,
            Height = 13,
            Compression = 7,
            Tiled = true,
            JpegComponents = 2,
            LinearizationTable = [.. Enumerable.Range(0, 4096).Select(i => (ushort)i)],
            Samples = Smooth(24, 13, 12),
        };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        ushort[] buffer = new ushort[24 * 13];
        raw.Decode(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        raw.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 2048, $"{allocated} bytes allocated");
    }

    [Fact]
    public void Truncating_a_lossless_JPEG_DNG_anywhere_fails_with_a_RawException_and_nothing_else()
    {
        byte[] file = SyntheticDng.Build(new SyntheticDngOptions { Width = 9, Height = 5, Compression = 7, Tiled = true, TileWidth = 4, TileHeight = 4, Samples = Smooth(9, 5, 12) });

        for (int length = 0; length < file.Length; length++)
        {
            byte[] cut = file[..length];
            Exception? error = Record.Exception(() =>
            {
                using RawFile raw = RawFile.Open(cut);
            });
            Assert.True(error is RawException, $"length {length}: {error?.GetType().Name ?? "no error"}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damaging_bytes_never_fails_with_anything_but_a_RawException(bool tiled)
    {
        byte[] original = SyntheticDng.Build(new SyntheticDngOptions
        {
            Width = 12,
            Height = 7,
            Compression = 7,
            Tiled = tiled,
            TileWidth = 8,
            TileHeight = 4,
            RowsPerStrip = 3,
            JpegComponents = 2,
            JpegOptions = new LosslessJpegOptions { RestartInterval = 3, Padding = true },
            Samples = Random(12 * 7, 12, 5),
        });
        var random = new System.Random(4242);
        ushort[] buffer = new ushort[12 * 7];

        for (int iteration = 0; iteration < 3000; iteration++)
        {
            byte[] file = (byte[])original.Clone();
            int changes = random.Next(1, 6);
            for (int i = 0; i < changes; i++)
            {
                file[random.Next(file.Length)] = (byte)random.Next(256);
            }

            Exception? error = Record.Exception(() =>
            {
                using RawFile raw = RawFile.Open(file);
                raw.Decode(raw.Metadata.ImageWidth * (long)raw.Metadata.ImageHeight <= buffer.Length ? buffer : new ushort[1]);
            });
            Assert.True(error is null or RawException or ArgumentException, $"iteration {iteration}: {error?.GetType().Name}: {error?.Message}");
        }
    }

    [Fact]
    public void The_last_strip_is_coded_at_its_short_height()
    {
        // 12 rows in strips of 5: 5, 5 and 2 rows.
        ushort[] samples = Smooth(16, 12, 12);
        byte[] Strip(int firstRow, int rows) => LosslessJpegEncoder.Encode(samples.AsSpan(firstRow * 16, rows * 16), 16, rows, 1, 12);
        var options = new SyntheticDngOptions { RowsPerStrip = 5, Compression = 7, Samples = samples };

        Assert.Equal(samples, Decode(options with { RawData = [Strip(0, 5), Strip(5, 5), Strip(10, 2)] }));

        byte[] padded = LosslessJpegEncoder.Encode([.. samples.AsSpan(160, 32), .. new ushort[48]], 16, 5, 1, 12);
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options with { RawData = [Strip(0, 5), Strip(5, 5), padded] }));
        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void Strips_may_mix_streams_with_and_without_extra_bits()
    {
        ushort[] samples = [.. Enumerable.Range(0, 16 * 12).Select(i => (ushort)(i % 3 == 0 ? 0 : 32768 + (i % 5)))];
        byte[] Strip(int index, LosslessJpegOptions? jpeg) => LosslessJpegEncoder.Encode(samples.AsSpan(index * 64, 64), 16, 4, 1, 16, jpeg);
        var extra = new LosslessJpegOptions { SixteenBitExtra = true };
        var options = new SyntheticDngOptions { Bits = 16, RowsPerStrip = 4, Compression = 7, Samples = samples };

        Assert.Equal(samples, Decode(options with { RawData = [Strip(0, extra), Strip(1, null), Strip(2, extra)] }));
        Assert.Equal(samples, Decode(options with { RawData = [Strip(0, null), Strip(1, extra), Strip(2, null)] }));
    }

    [Fact]
    public void A_DCT_frame_in_any_strip_is_a_compression_the_library_does_not_decode()
    {
        byte[] good = LosslessJpegEncoder.Encode(Smooth(16, 6, 12), 16, 6, 1, 12);
        byte[] dct = (byte[])good.Clone();
        dct[Array.IndexOf(dct, (byte)0xC3, 2)] = 0xC1;
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = 7, RawData = [good, dct] }));

        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Theory]
    [InlineData(64, 64)]
    [InlineData(32, 16)]
    [InlineData(16, 32)]
    public void A_tile_far_larger_than_the_image_is_refused_before_anything_is_allocated(int tileWidth, int tileHeight)
    {
        byte[] stream = LosslessJpegEncoder.Encode(Smooth(tileWidth, tileHeight, 12), tileWidth, tileHeight, 1, 12);
        var options = new SyntheticDngOptions { Width = 16, Height = 12, Compression = 7, Tiled = true, TileWidth = tileWidth, TileHeight = tileHeight, RawData = [stream] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100_000);
    }
}
