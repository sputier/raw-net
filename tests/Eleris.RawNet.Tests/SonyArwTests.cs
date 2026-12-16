using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class SonyArwTests
{
    private static readonly ushort[] DefaultKnees = [8000, 10400, 12900, 14100];

    private static RawFile Open(byte[] file) => RawFile.Open(file);

    private static ushort[] DecodeAll(RawFile file)
    {
        ushort[] mosaic = new ushort[file.Metadata.ImageWidth * file.Metadata.ImageHeight];
        Assert.Equal(mosaic.Length, file.Decode(mosaic));
        return mosaic;
    }

    private static void ReadEverything(byte[] file)
    {
        using RawFile raw = RawFile.Open(file);
        foreach (RawPreview preview in raw.Previews)
        {
            raw.ReadPreviewJpeg(preview);
        }

        raw.Decode();
    }

    [Fact]
    public void The_metadata_of_a_block_file_is_read()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions());

        using RawFile raw = Open(file);
        RawMetadata m = raw.Metadata;

        Assert.Equal(RawMediaTypes.SonyArw, m.MediaType);
        Assert.Equal("image/x-sony-arw", m.MediaType);
        Assert.Equal("SONY", m.Make);
        Assert.Equal("ILCE-TEST", m.Model);
        Assert.Equal("ILCE-TEST v1.00", m.Software);
        Assert.Equal("SN-7", m.SerialNumber);
        Assert.Equal("Test lens", m.LensModel);
        Assert.Equal(400, m.Iso);
        Assert.Equal(0.004, m.ExposureTimeSeconds);
        Assert.Equal(2.8, m.FNumber);
        Assert.Equal(35, m.FocalLengthMillimetres);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), m.CaptureDateTime);
        Assert.Equal(TimeSpan.FromHours(1), m.CaptureUtcOffset);
        Assert.Equal(64, m.ImageWidth);
        Assert.Equal(8, m.ImageHeight);
        Assert.Equal(CfaPattern.Rggb, m.CfaPattern);
        Assert.Equal(14, m.BitsPerSample);
        Assert.Equal(RawCompression.SonyArw, m.Compression);
        Assert.Equal(32767, m.CompressionCode);
        Assert.Equal(new RawBlackLevel(512, 512, 512, 512), m.BlackLevel);
        Assert.Equal(16383, m.WhiteLevel);
        Assert.Equal(new RawWhiteBalance(2380 / 1024.0, 1, 1, 1920 / 1024.0, RawWhiteBalanceSource.SonyRawLevels), m.WhiteBalance);
        Assert.Equal(new RawRectangle(0, 0, 64, 8), m.ActiveArea);
        Assert.Null(m.ShutterCount);
    }

    [Fact]
    public void The_values_a_file_does_not_hold_are_null_and_the_crop_is_read()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { BlackLevel = null, WhiteBalance = null, WhiteLevel = null, CropOrigin = [8, 2], CropSize = [48, 4] });

        using RawFile raw = Open(file);

        Assert.Null(raw.Metadata.BlackLevel);
        Assert.Null(raw.Metadata.WhiteBalance);
        Assert.Null(raw.Metadata.WhiteLevel);
        Assert.Equal(new RawRectangle(8, 2, 48, 4), raw.Metadata.ActiveArea);
    }

    [Theory]
    [InlineData(60, 4, 10, 3)]
    [InlineData(8, 2, 100, 3)]
    [InlineData(8, 2, 48, 100)]
    [InlineData(0, 0, 0, 0)]
    public void A_crop_that_does_not_fit_in_the_image_is_ignored(uint x, uint y, uint w, uint h)
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { CropOrigin = [x, y], CropSize = [w, h] });

        using RawFile raw = Open(file);

        Assert.Equal(new RawRectangle(0, 0, 64, 8), raw.Metadata.ActiveArea);
    }

    [Fact]
    public void Implausible_black_and_white_balance_records_are_null()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { BlackLevel = [512, 512, 512, 20000], WhiteBalance = [0, 1024, 1024, 1024], WhiteLevel = 20000 });

        using RawFile raw = Open(file);

        Assert.Null(raw.Metadata.BlackLevel);
        Assert.Null(raw.Metadata.WhiteBalance);
        Assert.Null(raw.Metadata.WhiteLevel);
    }

    [Fact]
    public void The_black_level_and_the_white_balance_are_only_read_for_a_red_green_green_blue_pattern()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { CfaPattern = [1, 0, 2, 1] });

        using RawFile raw = Open(file);

        Assert.Equal(CfaPattern.Grbg, raw.Metadata.CfaPattern);
        Assert.Null(raw.Metadata.BlackLevel);
        Assert.Null(raw.Metadata.WhiteBalance);
    }

    [Fact]
    public void The_previews_of_the_directories_are_listed_largest_first()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Preview0 = [0xFF, 0xD8, 1, 0xFF, 0xD9], Preview1 = [0xFF, 0xD8, 1, 2, 3, 4, 0xFF, 0xD9] });

        using RawFile raw = Open(file);

        Assert.Equal(2, raw.Previews.Count);
        Assert.Equal([8, 5], raw.Previews.Select(p => p.ByteCount));
        Assert.Equal([0xFF, 0xD8, 1, 2, 3, 4, 0xFF, 0xD9], raw.ReadPreviewJpeg());
    }

    [Fact]
    public void A_file_without_preview_has_none()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { Preview0 = null, Preview1 = null }));

        Assert.Empty(raw.Previews);
        Assert.Null(raw.ReadPreviewJpeg());
    }

    [Fact]
    public void A_preview_that_is_not_a_JPEG_stream_is_reported_when_it_is_read()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { Preview0 = [1, 2, 3, 4] }));

        Assert.Throws<CorruptRawFileException>(() => raw.ReadPreviewJpeg(raw.Previews[^1]));
    }

    [Fact]
    public void The_tone_curve_follows_its_knee_points()
    {
        ushort[]? table = SonyArwBlockDecoder.BuildToneTable([8000, 10400, 12900, 14100]);

        Assert.NotNull(table);
        Assert.Equal(2048, table.Length);
        Assert.Equal(0, table[0]);

        // The curve over the index 2 * value rises by 1 up to 2000, by 2 up to 2600, by 4 up to 3225, by 8 up to 3525, then by 16.
        Assert.Equal(2000, table[1000]);
        Assert.Equal(2000 + (2 * 300), table[1150]);
        Assert.Equal(3200, table[1300]);
        Assert.Equal(3200 + (4 * 624), table[1612]);
        Assert.Equal(5700 + (8 * 75), table[1650]);
        Assert.Equal(8100 + (16 * 75), table[1800]);
        Assert.Equal(16383, table[2047]);
        for (int i = 0; i < table.Length; i++)
        {
            Assert.Equal(SonyTone.Map(DefaultKnees, i), table[i]);
        }
    }

    [Theory]
    [InlineData(new int[] { 0, 0, 0, 0 })]
    [InlineData(new int[] { 8000, 4000, 12900, 14100 })]
    [InlineData(new int[] { 8000, 10400, 12900 })]
    public void Knee_points_that_are_not_a_curve_are_refused(int[] knees)
    {
        Assert.Null(SonyArwBlockDecoder.BuildToneTable(knees));
    }

    [Fact]
    public void A_curve_may_start_with_a_zero_knee()
    {
        Assert.NotNull(SonyArwBlockDecoder.BuildToneTable([0, 9824, 11512, 16362]));
    }

    [Fact]
    public void Smooth_blocks_decode_exactly_and_go_through_the_tone_curve()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 96, Height = 6 }, out ushort[] values);
        Assert.Equal(SyntheticArw.SmoothValues(96, 6), values);

        using RawFile raw = Open(file);
        ushort[] mosaic = DecodeAll(raw);

        Assert.Equal(SyntheticArw.ToneMapped(values, DefaultKnees), mosaic);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Blocks_that_span_many_levels_decode_to_what_the_encoder_says(int seed)
    {
        var random = new Random(seed);
        ushort[] values = new ushort[128 * 5];
        for (int i = 0; i < values.Length; i++)
        {
            // Some blocks are flat, some wide, some have equal extremes.
            values[i] = (ushort)(((i / 128) + (i % 128 / 16)) % 3 == 0 ? 1000 + random.Next(8) : random.Next(2048));
        }

        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 128, Height = 5, Values = values }, out ushort[] expected);

        using RawFile raw = Open(file);

        Assert.Equal(SyntheticArw.ToneMapped(expected, DefaultKnees), DecodeAll(raw));
    }

    [Fact]
    public void The_extremes_of_a_block_are_decoded_where_the_block_says_they_are()
    {
        ushort[] values = new ushort[32];
        for (int i = 0; i < 32; i++)
        {
            values[i] = 500;
        }

        // The even columns are the first block: its largest value is at the position 15 (column 30), its smallest at the position 0.
        values[30] = 2047;
        values[0] = 3;
        // The odd columns are the second block: the largest value at the position 1 (column 3), the smallest at the position 15 (column 31).
        values[3] = 1999;
        values[31] = 77;

        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 32, Height = 1, Values = values }, out ushort[] expected);
        using RawFile raw = Open(file);
        ushort[] mosaic = DecodeAll(raw);

        Assert.Equal(SyntheticArw.ToneMapped(expected, DefaultKnees), mosaic);
        Assert.Equal(SonyTone.Map(DefaultKnees, 2047), mosaic[30]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 3), mosaic[0]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 1999), mosaic[3]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 77), mosaic[31]);
    }

    [Fact]
    public void A_block_with_equal_extreme_positions_gives_the_largest_value()
    {
        // A block of 16 bytes made by hand: largest 700 and smallest 100 both at the position 4; the 14 other values are 0 deltas.
        byte[] blocks = new byte[32];
        ulong header = 700UL | (100UL << 11) | (4UL << 22) | (4UL << 26);
        BitConverter.TryWriteBytes(blocks.AsSpan(0, 8), header);
        BitConverter.TryWriteBytes(blocks.AsSpan(16, 8), header);
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 32, Height = 1, RawData = [blocks] });

        using RawFile raw = Open(file);
        ushort[] mosaic = DecodeAll(raw);

        Assert.Equal(SonyTone.Map(DefaultKnees, 700), mosaic[8]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 100), mosaic[0]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 700), mosaic[9]);
        Assert.Equal(SonyTone.Map(DefaultKnees, 100), mosaic[1]);
    }

    [Fact]
    public void A_block_with_equal_extreme_positions_reads_its_deltas_and_gives_the_last_pixel_the_smallest_value()
    {
        // Both extremes at the position 4: 15 pixels share the 14 deltas of the block, so the last one has no bits (and must not read the ones of another place).
        byte[] block = new byte[16];
        ulong header = 700UL | (100UL << 11) | (4UL << 22) | (4UL << 26);
        BitConverter.TryWriteBytes(block.AsSpan(0, 4), (uint)header);
        for (int k = 0; k < 14; k++)
        {
            int bit = 30 + (7 * k);
            int delta = k + 1;
            for (int b = 0; b < 7; b++)
            {
                if ((delta >> b & 1) != 0)
                {
                    block[(bit + b) >> 3] |= (byte)(1 << ((bit + b) & 7));
                }
            }
        }

        byte[] data = new byte[32];
        block.CopyTo(data, 0);
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 32, Height = 1, RawData = [data] });

        using RawFile raw = Open(file);
        ushort[] mosaic = DecodeAll(raw);

        // 600 levels span: the deltas are in units of 8.
        for (int i = 0; i < 16; i++)
        {
            int expected = i == 4 ? 700 : i == 15 ? 100 : 100 + ((i < 4 ? i + 1 : i) * 8);
            Assert.Equal(SonyTone.Map(DefaultKnees, expected), mosaic[2 * i]);
        }
    }

    [Fact]
    public void Black_and_white_levels_in_other_units_than_the_samples_are_null()
    {
        // A 12 bit lossless file whose levels are written in 14 bit units.
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, Precision = 12, BlackLevel = [512, 512, 512, 512], WhiteLevel = 16383, Values = new ushort[256] });

        using RawFile raw = Open(file);

        Assert.Equal(12, raw.Metadata.BitsPerSample);
        Assert.Null(raw.Metadata.BlackLevel);
        Assert.Null(raw.Metadata.WhiteLevel);
    }

    [Fact]
    public void A_black_level_that_is_not_below_the_white_level_is_null()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { BlackLevel = [512, 512, 512, 900], WhiteLevel = 900 }));

        Assert.Null(raw.Metadata.BlackLevel);
        Assert.Equal(900, raw.Metadata.WhiteLevel);
    }

    [Fact]
    public void An_ISO_of_65535_means_not_known()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Iso = 65535 });

        using RawFile raw = Open(file);

        Assert.Null(raw.Metadata.Iso);
    }

    [Fact]
    public void A_crop_from_an_odd_corner_is_ignored_because_it_would_shift_the_pattern()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { CropOrigin = [9, 2], CropSize = [40, 4] }));

        Assert.Equal(new RawRectangle(0, 0, 64, 8), raw.Metadata.ActiveArea);
    }

    [Fact]
    public void A_block_file_with_an_unknown_pattern_is_refused_as_a_lossless_one_is()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { CfaPattern = [0, 0, 0, 0] }));

        Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
    }

    [Theory]
    [InlineData("Sony")]
    [InlineData("sony corporation")]
    [InlineData("SONY CORPORATION")]
    public void The_make_of_a_Sony_file_is_matched_whatever_its_case(string make)
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions { Make = make }));

        Assert.Equal(RawMediaTypes.SonyArw, raw.Metadata.MediaType);
    }

    [Fact]
    public void A_DNG_made_by_Sony_is_read_as_a_DNG()
    {
        byte[] file = SyntheticDng.Build(new SyntheticDngOptions { Make = "SONY", Model = "ILCE-TEST" });

        using RawFile raw = Open(file);

        Assert.Equal(RawMediaTypes.AdobeDng, raw.Metadata.MediaType);
    }

    [Fact]
    public void Decoding_twice_a_lossless_file_does_not_check_the_tiles_again()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 64, Height = 64, TileWidth = 16, TileHeight = 16 });
        using RawFile raw = Open(file);
        ushort[] buffer = new ushort[64 * 64];
        raw.Decode(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        raw.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Without the cache, the 16 tile ranges are copied and sorted on every call.
        Assert.True(allocated < 8_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void A_sample_above_the_range_of_14_bits_is_clamped()
    {
        ushort[] values = [.. Enumerable.Repeat((ushort)2047, 64)];
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 64, Height = 1, Values = values });

        using RawFile raw = Open(file);

        Assert.All(DecodeAll(raw), v => Assert.Equal(16383, v));
    }

    [Fact]
    public void Decoding_returns_a_RawImage_with_what_is_needed_to_process_it()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { CropOrigin = [8, 2], CropSize = [48, 4] });

        using RawFile raw = Open(file);
        RawImage image = raw.Decode();

        Assert.Equal(64, image.Width);
        Assert.Equal(8, image.Height);
        Assert.Equal(14, image.BitsPerSample);
        Assert.Equal(CfaPattern.Rggb, image.CfaPattern);
        Assert.Equal(new RawRectangle(8, 2, 48, 4), image.ActiveArea);
        Assert.Equal(512, image.BlackLevel?.TopLeft);
        Assert.Equal(16383, image.WhiteLevel);
        Assert.Equal(64 * 8, image.Mosaic.Length);
    }

    [Fact]
    public void A_block_file_decodes_in_chunks_of_any_size()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 64, Height = 7 }, out ushort[] values);
        ByteSource source = ByteSource.FromMemory(file);
        RawStructure structure = new RawStructureReader().Read(source);
        ushort[] table = structure.SonyArw!.ToneTable!;

        foreach (int chunk in new[] { 1, 64, 100, 1 << 20 })
        {
            ushort[] mosaic = new ushort[64 * 7];
            SonyArwBlockDecoder.Decode(source, structure, table, mosaic, CancellationToken.None, chunk);
            Assert.Equal(SyntheticArw.ToneMapped(values, DefaultKnees), mosaic);
        }
    }

    [Fact]
    public void Decoding_into_a_buffer_does_not_allocate_more_than_a_little()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 256, Height = 64 });
        using RawFile raw = Open(file);
        ushort[] buffer = new ushort[256 * 64];
        raw.Decode(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        raw.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 512, $"{allocated} bytes allocated");
    }

    [Fact]
    public void Decoding_can_be_cancelled()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => raw.Decode(cts.Token));
    }

    [Fact]
    public void A_buffer_that_is_too_small_is_refused()
    {
        using RawFile raw = Open(SyntheticArw.Build(new SyntheticArwOptions()));

        Assert.Throws<ArgumentException>(() => raw.Decode(new ushort[10]));
    }

    [Theory]
    [InlineData(16, 16, 16, 16)]
    [InlineData(32, 32, 16, 16)]
    [InlineData(37, 21, 16, 16)]
    [InlineData(40, 24, 8, 12)]
    [InlineData(5, 3, 8, 8)]
    public void Lossless_tiles_decode_exactly(int width, int height, int tileWidth, int tileHeight)
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = width, Height = height, TileWidth = tileWidth, TileHeight = tileHeight }, out ushort[] samples);

        using RawFile raw = Open(file);
        RawMetadata m = raw.Metadata;

        Assert.Equal(RawCompression.Jpeg, m.Compression);
        Assert.Equal(7, m.CompressionCode);
        Assert.Equal(14, m.BitsPerSample);
        Assert.Equal(samples, DecodeAll(raw));
    }

    [Fact]
    public void Lossless_tiles_keep_the_four_photosites_of_a_block_apart()
    {
        // Every sample says where it is: a mix up of the components would show.
        ushort[] samples = new ushort[16 * 16];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                samples[(y * 16) + x] = (ushort)((y * 16) + x + 1000);
            }
        }

        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, Values = samples });
        using RawFile raw = Open(file);

        Assert.Equal(samples, DecodeAll(raw));
    }

    [Fact]
    public void Lossless_tiles_are_checked_against_the_size_of_the_image()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 40, Height = 24, TileWidth = 16, TileHeight = 16 });
        // Declare a larger image than the tiles hold.
        byte[] wider = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 40, Height = 24, TileWidth = 16, TileHeight = 16, RawData = ExtractTiles(file, 5) });

        using RawFile raw = Open(wider);

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_tile_whose_frame_is_not_the_announced_one_is_refused()
    {
        ushort[] samples = new ushort[16 * 16];
        byte[] tile = LosslessJpegEncoder.Encode(samples, 16, 4, 4, 14);
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, RawData = [tile] });

        using RawFile raw = Open(file);

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_tile_with_the_wrong_precision_is_refused()
    {
        byte[] tile = LosslessJpegEncoder.Encode(new ushort[16 * 16], 8, 8, 4, 12);
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, RawData = [tile] });

        using RawFile raw = Open(file);

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void A_tile_too_short_for_its_samples_is_refused_before_anything_is_allocated()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, RawData = [[0xFF, 0xD8, 0xFF, 0xD9]] });

        using RawFile raw = Open(file);

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void Tiles_that_do_not_match_the_size_of_the_image_are_refused()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 32, Height = 16, TileWidth = 16, TileHeight = 16 });
        byte[][] tiles = ExtractTiles(file, 2);
        byte[] fewer = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 32, Height = 16, TileWidth = 16, TileHeight = 16, RawData = [tiles[0]] });

        using RawFile raw = Open(fewer);

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Theory]
    [InlineData(3, 16)]
    [InlineData(16, 5000)]
    [InlineData(0, 16)]
    public void Tiles_of_an_impossible_size_are_refused(int tileWidth, int tileHeight)
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 16, Height = 16, RawData = [[0xFF, 0xD8, 0xFF, 0xD9]], TileWidth = tileWidth, TileHeight = tileHeight });

        Exception? error = Record.Exception(() =>
        {
            using RawFile raw = Open(file);
            raw.Decode();
        });

        Assert.True(error is RawException, error?.GetType().Name ?? "no error");
    }

    [Fact]
    public void The_lossy_compression_of_the_newest_bodies_is_refused_with_its_code()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Compression = 32766 });

        using RawFile raw = Open(file);
        UnsupportedCompressionException error = Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());

        Assert.Equal(32766, error.Code);
        Assert.Equal(32766, raw.Metadata.CompressionCode);
        Assert.Equal(RawCompression.Unknown, raw.Metadata.Compression);
        Assert.Equal(64, raw.Metadata.ImageWidth);
    }

    [Fact]
    public void An_older_variant_of_the_compression_is_refused_and_still_gives_its_metadata()
    {
        // A strip whose size is not one byte per pixel is not the block format.
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { RawData = [new byte[64 * 8 - 40]] });

        using RawFile raw = Open(file);

        Assert.Equal("SONY", raw.Metadata.Make);
        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Fact]
    public void A_width_that_is_not_a_multiple_of_32_is_refused()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 48, Height = 4, RawData = [new byte[48 * 4]] });

        using RawFile raw = Open(file);

        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Theory]
    [InlineData(new ushort[] { 0, 0, 0, 0 })]
    [InlineData(new ushort[] { 9000, 8000, 12900, 14100 })]
    public void A_tone_curve_that_is_not_one_is_refused(ushort[] knees)
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Knees = knees });

        using RawFile raw = Open(file);

        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Fact]
    public void A_file_without_a_tone_curve_is_refused()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Knees = null });

        using RawFile raw = Open(file);

        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Fact]
    public void An_uncompressed_raw_image_of_a_Sony_file_is_refused_not_guessed()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Compression = 1, RawData = [new byte[64 * 8 * 2]] });

        using RawFile raw = Open(file);

        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
    }

    [Fact]
    public void A_file_whose_only_image_is_not_a_mosaic_is_refused_when_it_is_opened()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Photometric = 6 });

        Assert.Throws<UnsupportedFormatException>(() => Open(file));
    }

    [Fact]
    public void A_file_that_describes_its_raw_image_in_its_first_directory_is_refused_when_it_is_opened()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { RawInMainDirectory = true });

        Assert.Throws<UnsupportedFormatException>(() => Open(file));
    }

    [Fact]
    public void A_file_of_another_maker_is_still_not_read_as_a_Sony_file()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Make = "OTHER" });

        Assert.Throws<UnsupportedCameraException>(() => Open(file));
    }

    [Fact]
    public void A_raw_strip_outside_the_file_is_a_corrupt_file()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions());

        Assert.Throws<CorruptRawFileException>(() => Open(file[..^100]));
    }

    [Fact]
    public void Truncating_a_file_anywhere_fails_with_a_RawException_and_nothing_else()
    {
        foreach (SyntheticArwOptions options in new[]
        {
            new SyntheticArwOptions { Width = 32, Height = 2 },
            new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 20, Height = 12, TileWidth = 8, TileHeight = 8 },
        })
        {
            byte[] file = SyntheticArw.Build(options);
            for (int length = 0; length < file.Length; length++)
            {
                byte[] cut = file[..length];
                Exception? error = Record.Exception(() => ReadEverything(cut));
                Assert.True(error is RawException, $"length {length}: {error?.GetType().Name ?? "no error"}");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damaging_bytes_never_fails_with_anything_but_a_RawException(bool lossless)
    {
        byte[] original = SyntheticArw.Build(lossless
            ? new SyntheticArwOptions { Format = SyntheticArwFormat.LosslessTiles, Width = 20, Height = 12, TileWidth = 8, TileHeight = 8, CropOrigin = [2, 2], CropSize = [10, 6] }
            : new SyntheticArwOptions { Width = 64, Height = 3, CropOrigin = [2, 2], CropSize = [10, 6] });
        var random = new Random(4242);

        for (int iteration = 0; iteration < 4000; iteration++)
        {
            byte[] file = (byte[])original.Clone();
            int changes = random.Next(1, 6);
            for (int i = 0; i < changes; i++)
            {
                // Half of the changes hit the directories, where the structure is.
                int limit = random.Next(2) == 0 ? Math.Min(file.Length, 600) : file.Length;
                file[random.Next(limit)] = (byte)random.Next(256);
            }

            Exception? error = Record.Exception(() => ReadEverything(file));
            Assert.True(error is null or RawException, $"iteration {iteration}: {error?.GetType().Name}: {error?.Message}");
        }
    }

    [Fact]
    public void Opening_a_file_stays_within_an_allocation_budget()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions());
        Open(file).Dispose();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using RawFile raw = Open(file);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(raw.Metadata);
        Assert.True(allocated < 8_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void A_huge_image_in_a_tiny_file_is_refused_before_it_is_allocated()
    {
        byte[] file = SyntheticArw.Build(new SyntheticArwOptions { Width = 64, Height = 8 });
        // The image says 1 million pixels wide and high: the strip of 512 bytes cannot hold it.
        int widthEntry = IndexOfEntry(file, 256), heightEntry = IndexOfEntry(file, 257);
        BitConverter.TryWriteBytes(file.AsSpan(widthEntry + 8, 4), 1u << 20);
        BitConverter.TryWriteBytes(file.AsSpan(heightEntry + 8, 4), 1u << 20);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() =>
        {
            using RawFile raw = Open(file);
            raw.Decode();
        });
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error is RawException, error?.GetType().Name ?? "no error");
        Assert.True(allocated < 1_000_000, $"{allocated} bytes allocated");
    }

    private static int IndexOfEntry(byte[] file, ushort tag)
    {
        // The directory of the raw image is the second one: scan every directory for the entry (a 2 byte tag, a type, a count of 1).
        for (int i = 8; i < file.Length - 12; i++)
        {
            if (file[i] == (byte)(tag & 0xFF) && file[i + 1] == (byte)(tag >> 8) && file[i + 2] == 4 && file[i + 3] == 0 && file[i + 4] == 1 && file[i + 5] == 0 && file[i + 6] == 0 && file[i + 7] == 0)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"No entry {tag}.");
    }

    private static byte[][] ExtractTiles(byte[] file, int count)
    {
        // Rebuild the same tiles through the library structure, to reuse them in another file.
        ByteSource source = ByteSource.FromMemory(file);
        RawStructure structure = new RawStructureReader().Read(source);
        return [.. structure.RawStrips.Take(count).Select(range => file.AsSpan((int)range.Offset, (int)range.Length).ToArray())];
    }
}
