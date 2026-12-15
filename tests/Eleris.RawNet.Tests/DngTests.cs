using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class DngTests
{
    private static RawMetadata Read(SyntheticDngOptions? options = null)
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        return raw.Metadata;
    }

    private static RawMetadata Read(byte[] file)
    {
        using RawFile raw = RawFile.Open(file);
        return raw.Metadata;
    }

    private static ushort[] Decode(SyntheticDngOptions options)
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        return raw.Decode().Mosaic.ToArray();
    }

    // ---------- metadata ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_metadata_of_a_DNG_describes_the_shot_and_the_raw_image(bool bigEndian)
    {
        RawMetadata m = Read(new SyntheticDngOptions { BigEndian = bigEndian });

        Assert.Equal(RawMediaTypes.AdobeDng, m.MediaType);
        Assert.Equal("Test Maker", m.Make);
        Assert.Equal("Test Model", m.Model);
        Assert.Equal("SN-42", m.SerialNumber);
        Assert.Equal("Test software 1.0", m.Software);
        Assert.Equal("Test lens", m.LensModel);
        Assert.Equal(35.0, m.FocalLengthMillimetres);
        Assert.Equal(2.8, m.FNumber);
        Assert.Equal(0.004, m.ExposureTimeSeconds);
        Assert.Equal(400, m.Iso);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Unspecified), m.CaptureDateTime);
        Assert.Null(m.CaptureUtcOffset);
        Assert.Null(m.ShutterCount);
        Assert.Equal(16, m.ImageWidth);
        Assert.Equal(12, m.ImageHeight);
        Assert.Equal(new RawRectangle(0, 0, 16, 12), m.ActiveArea);
        Assert.Equal(CfaPattern.Rggb, m.CfaPattern);
        Assert.Equal(12, m.BitsPerSample);
        Assert.Equal(4095, m.WhiteLevel);
        Assert.Equal(RawCompression.Uncompressed, m.Compression);
        Assert.Equal(1, m.CompressionCode);
    }

    [Fact]
    public void A_big_endian_DNG_reads_the_same_as_a_little_endian_one()
    {
        Assert.Equal(Read(new SyntheticDngOptions()), Read(new SyntheticDngOptions { BigEndian = true }));
    }

    [Fact]
    public void Exif_tags_kept_in_the_first_directory_are_read_when_there_is_no_Exif_directory()
    {
        RawMetadata m = Read(new SyntheticDngOptions { ExifDirectory = false });

        Assert.Equal("SN-42", m.SerialNumber);
        Assert.Equal("Test lens", m.LensModel);
        Assert.Equal(400, m.Iso);
        Assert.Equal(0.004, m.ExposureTimeSeconds);
        Assert.Equal(2.8, m.FNumber);
        Assert.Equal(35.0, m.FocalLengthMillimetres);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), m.CaptureDateTime);
    }

    [Fact]
    public void The_model_falls_back_to_the_unique_camera_model_and_a_missing_make_is_empty()
    {
        RawMetadata m = Read(new SyntheticDngOptions { Make = null, Model = null, UniqueCameraModel = "Unique Model" });

        Assert.Equal(string.Empty, m.Make);
        Assert.Equal("Unique Model", m.Model);
        Assert.Equal(string.Empty, Read(new SyntheticDngOptions { Model = null }).Model);
    }

    [Fact]
    public void The_serial_number_falls_back_to_the_camera_serial_number_tag()
    {
        Assert.Equal("CAM-1", Read(new SyntheticDngOptions { BodySerialNumber = null, CameraSerialNumber = "CAM-1" }).SerialNumber);
        Assert.Null(Read(new SyntheticDngOptions { BodySerialNumber = null }).SerialNumber);
    }

    [Fact]
    public void A_DNG_converted_from_a_Nikon_file_is_read_as_a_DNG()
    {
        RawMetadata m = Read(new SyntheticDngOptions { Make = "NIKON CORPORATION", Model = "NIKON Z 6" });

        Assert.Equal(RawMediaTypes.AdobeDng, m.MediaType);
        Assert.Equal("NIKON CORPORATION", m.Make);
        Assert.NotNull(m.WhiteLevel);
    }

    [Fact]
    public void A_NEF_has_no_white_level_and_is_still_read_as_a_NEF()
    {
        RawMetadata m = Read(SyntheticNef.Build());

        Assert.Equal(RawMediaTypes.NikonNef, m.MediaType);
        Assert.Null(m.WhiteLevel);
    }

    [Fact]
    public void The_raw_image_can_be_in_the_first_directory()
    {
        RawMetadata m = Read(new SyntheticDngOptions { RawInMainDirectory = true, PreviewJpeg = null });

        Assert.Equal(16, m.ImageWidth);
        Assert.Equal(CfaPattern.Rggb, m.CfaPattern);
    }

    [Fact]
    public void A_DNG_without_a_raw_image_is_refused()
    {
        Assert.Throws<UnsupportedFormatException>(() => Read(new SyntheticDngOptions { Photometric = 2 }));
    }

    [Theory]
    [InlineData(null, 4095)]
    [InlineData(3000u, 3000)]
    [InlineData(0u, 4095)]
    public void The_white_level_is_the_tag_or_its_default(uint? tag, int expected)
    {
        Assert.Equal(expected, Read(new SyntheticDngOptions { WhiteLevel = tag }).WhiteLevel);
    }

    [Fact]
    public void A_white_level_too_large_for_the_samples_is_replaced_by_the_default()
    {
        Assert.Equal(4095, Read(new SyntheticDngOptions { WhiteLevel = 70000 }).WhiteLevel);
    }

    [Fact]
    public void A_2_by_2_black_level_goes_with_a_2_by_2_colour_pattern_only()
    {
        byte[] pattern = [.. Enumerable.Range(0, 36).Select(i => (byte)(i % 3))];
        var options = new SyntheticDngOptions { CfaDimension = [6, 6], CfaPattern = pattern, BlackLevelRepeat = [2, 2], BlackLevel = [1, 2, 3, 4] };

        Assert.Null(Black(options));
        Assert.Equal(new RawBlackLevel(7, 7, 7, 7), Black(options with { BlackLevelRepeat = null, BlackLevel = [7] }));
    }

    [Fact]
    public void A_white_level_larger_than_the_samples_can_hold_is_replaced_by_the_default()
    {
        Assert.Equal(4095, Read(new SyntheticDngOptions { WhiteLevel = 4096 }).WhiteLevel);
        Assert.Equal(4095, Read(new SyntheticDngOptions { WhiteLevel = 4095 }).WhiteLevel);
    }

    [Fact]
    public void The_image_reports_the_white_level()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { WhiteLevel = 4000 }));

        Assert.Equal(4000, raw.Decode().WhiteLevel);
    }

    // ---------- colour filter pattern ----------

    [Theory]
    [InlineData(new byte[] { 0, 1, 1, 2 }, null, CfaPattern.Rggb)]
    [InlineData(new byte[] { 1, 0, 2, 1 }, null, CfaPattern.Grbg)]
    [InlineData(new byte[] { 1, 2, 0, 1 }, null, CfaPattern.Gbrg)]
    [InlineData(new byte[] { 2, 1, 1, 0 }, null, CfaPattern.Bggr)]
    [InlineData(new byte[] { 0, 1, 2, 1 }, null, CfaPattern.Unknown)]
    [InlineData(new byte[] { 0, 1, 1, 2 }, new byte[] { 2, 1, 0 }, CfaPattern.Bggr)]
    [InlineData(new byte[] { 0, 1, 1, 2 }, new byte[] { 0, 1, 2 }, CfaPattern.Rggb)]
    [InlineData(new byte[] { 0, 1, 1, 3 }, new byte[] { 0, 1, 2 }, CfaPattern.Unknown)]
    [InlineData(new byte[] { 0, 1, 1, 2 }, new byte[] { 0, 1, 3 }, CfaPattern.Unknown)]
    public void The_pattern_is_read_through_the_plane_colours(byte[] pattern, byte[]? planeColors, CfaPattern expected)
    {
        Assert.Equal(expected, Read(new SyntheticDngOptions { CfaPattern = pattern, CfaPlaneColor = planeColors }).CfaPattern);
    }

    [Theory]
    [InlineData(0u, 0u, CfaPattern.Rggb)]
    [InlineData(1u, 0u, CfaPattern.Gbrg)]
    [InlineData(0u, 1u, CfaPattern.Grbg)]
    [InlineData(1u, 1u, CfaPattern.Bggr)]
    [InlineData(2u, 4u, CfaPattern.Rggb)]
    [InlineData(3u, 4u, CfaPattern.Gbrg)]
    public void The_pattern_starts_at_the_corner_of_the_active_area_and_is_reported_from_the_corner_of_the_image(uint top, uint left, CfaPattern expected)
    {
        RawMetadata m = Read(new SyntheticDngOptions { ActiveArea = [top, left, 12, 16] });

        Assert.Equal(expected, m.CfaPattern);
    }

    [Fact]
    public void A_pattern_that_is_not_2_by_2_is_unknown_and_the_image_still_decodes()
    {
        byte[] pattern = new byte[36];
        for (int i = 0; i < 36; i++)
        {
            pattern[i] = (byte)(i % 3);
        }

        var options = new SyntheticDngOptions { CfaDimension = [6, 6], CfaPattern = pattern };

        Assert.Equal(CfaPattern.Unknown, Read(options).CfaPattern);
        Assert.Equal(SyntheticDng.DefaultSamples(16, 12, 12), Decode(options));
    }

    [Fact]
    public void A_staggered_colour_filter_layout_is_not_returned_as_a_rectangular_mosaic()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { ExtraRawTags = t => t.Shorts(50711, 2) }));

        Assert.Equal(CfaPattern.Unknown, raw.Metadata.CfaPattern);
        Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
        Assert.Equal(CfaPattern.Rggb, Read(new SyntheticDngOptions { ExtraRawTags = t => t.Shorts(50711, 1) }).CfaPattern);
        Assert.Equal(SyntheticDng.DefaultSamples(16, 12, 12), Decode(new SyntheticDngOptions { ExtraRawTags = t => t.Shorts(50711, 1) }));
    }

    [Fact]
    public void Sub_directories_listed_twice_or_pointing_at_the_first_directory_are_read_once()
    {
        byte[] jpeg = [0xFF, 0xD8, 1, 2, 0xFF, 0xD9];
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { DuplicateSubIfdOffsets = true, PreviewJpeg = jpeg }));

        Assert.Single(raw.Previews);
        Assert.Equal(16, raw.Metadata.ImageWidth);
        Assert.Equal(SyntheticDng.DefaultSamples(16, 12, 12), raw.Decode().Mosaic.ToArray());
    }

    [Fact]
    public void The_pattern_and_the_black_level_count_from_the_active_area_corner_and_not_from_the_default_crop()
    {
        var options = new SyntheticDngOptions
        {
            ActiveArea = [1, 3, 11, 15],
            DefaultCropOrigin = [(1, 1), (2, 1)],
            DefaultCropSize = [(6, 1), (4, 1)],
            BlackLevelRepeat = [2, 2],
            BlackLevel = [10, 20, 30, 40],
        };

        RawMetadata m = Read(options);

        Assert.Equal(new RawRectangle(4, 3, 6, 4), m.ActiveArea);
        Assert.Equal(CfaPattern.Bggr, m.CfaPattern);
        Assert.Equal(new RawBlackLevel(40, 30, 20, 10), m.BlackLevel);
    }

    [Fact]
    public void A_linearization_table_of_one_entry_maps_every_value_to_it()
    {
        var options = new SyntheticDngOptions { LinearizationTable = [77] };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        Assert.All(raw.Decode().Mosaic.ToArray(), s => Assert.Equal(77, s));
        Assert.Equal(7, raw.Metadata.BitsPerSample);
    }

    // ---------- active area and crop ----------

    private static RawRectangle Area(SyntheticDngOptions options) => Read(options).ActiveArea;

    [Fact]
    public void The_active_area_is_the_default_crop_placed_in_the_raw_image_when_it_fits()
    {
        var options = new SyntheticDngOptions
        {
            ActiveArea = [2, 4, 10, 14],
            DefaultCropOrigin = [(1, 1), (1, 1)],
            DefaultCropSize = [(6, 1), (4, 1)],
        };

        Assert.Equal(new RawRectangle(5, 3, 6, 4), Area(options));
    }

    [Fact]
    public void The_default_crop_without_an_active_area_counts_from_the_corner_of_the_image()
    {
        var options = new SyntheticDngOptions { DefaultCropOrigin = [(2, 1), (2, 1)], DefaultCropSize = [(24, 2), (6, 1)] };

        Assert.Equal(new RawRectangle(2, 2, 12, 6), Area(options));
    }

    [Theory]
    [InlineData(1u, 1u, 10u, 9u)]
    [InlineData(1u, 1u, 11u, 4u)]
    [InlineData(0u, 0u, 0u, 4u)]
    [InlineData(0u, 0u, 6u, 0u)]
    [InlineData(5u, 1u, 6u, 4u)]
    public void A_default_crop_that_does_not_fit_in_the_active_area_is_ignored(uint originX, uint originY, uint sizeX, uint sizeY)
    {
        // The active area is 10 wide and 8 high.
        var options = new SyntheticDngOptions
        {
            ActiveArea = [2, 4, 10, 14],
            DefaultCropOrigin = [(originX, 1), (originY, 1)],
            DefaultCropSize = [(sizeX, 1), (sizeY, 1)],
        };

        Assert.Equal(new RawRectangle(4, 2, 10, 8), Area(options));
    }

    [Fact]
    public void A_default_crop_that_is_not_made_of_whole_pixels_is_ignored()
    {
        var options = new SyntheticDngOptions
        {
            ActiveArea = [2, 4, 10, 14],
            DefaultCropOrigin = [(3, 2), (1, 1)],
            DefaultCropSize = [(6, 1), (4, 1)],
        };

        Assert.Equal(new RawRectangle(4, 2, 10, 8), Area(options));
    }

    [Theory]
    [InlineData(new uint[] { 2, 4, 13, 14 })]
    [InlineData(new uint[] { 2, 4, 10, 17 })]
    [InlineData(new uint[] { 10, 4, 2, 14 })]
    [InlineData(new uint[] { 2, 14, 10, 4 })]
    public void An_active_area_that_does_not_fit_is_ignored(uint[] activeArea)
    {
        Assert.Equal(new RawRectangle(0, 0, 16, 12), Area(new SyntheticDngOptions { ActiveArea = activeArea }));
    }

    [Fact]
    public void The_active_area_tag_alone_gives_the_active_area()
    {
        Assert.Equal(new RawRectangle(4, 2, 10, 8), Area(new SyntheticDngOptions { ActiveArea = [2, 4, 10, 14] }));
    }

    // ---------- black level ----------

    private static RawBlackLevel? Black(SyntheticDngOptions options) => Read(options).BlackLevel;

    [Fact]
    public void A_missing_black_level_is_the_default_of_zero()
    {
        Assert.Equal(new RawBlackLevel(0, 0, 0, 0), Black(new SyntheticDngOptions()));
    }

    [Fact]
    public void A_single_black_level_applies_to_the_four_photosites()
    {
        Assert.Equal(new RawBlackLevel(256, 256, 256, 256), Black(new SyntheticDngOptions { BlackLevel = [256] }));
        Assert.Equal(new RawBlackLevel(256, 256, 256, 256), Black(new SyntheticDngOptions { BlackLevelRepeat = [1, 1], BlackLevel = [256] }));
    }

    [Fact]
    public void A_2_by_2_black_level_is_read_in_row_order()
    {
        Assert.Equal(new RawBlackLevel(10, 20, 30, 40), Black(new SyntheticDngOptions { BlackLevelRepeat = [2, 2], BlackLevel = [10, 20, 30, 40] }));
    }

    [Theory]
    [InlineData(0u, 0u, 10, 20, 30, 40)]
    [InlineData(1u, 0u, 30, 40, 10, 20)]
    [InlineData(0u, 1u, 20, 10, 40, 30)]
    [InlineData(1u, 1u, 40, 30, 20, 10)]
    public void The_black_level_pattern_starts_at_the_corner_of_the_active_area(uint top, uint left, int topLeft, int topRight, int bottomLeft, int bottomRight)
    {
        var options = new SyntheticDngOptions { ActiveArea = [top, left, 12, 16], BlackLevelRepeat = [2, 2], BlackLevel = [10, 20, 30, 40] };

        RawBlackLevel? level = Black(options);

        Assert.Equal(new RawBlackLevel(topLeft, topRight, bottomLeft, bottomRight), level);
        // The level of a photosite of the raw image: the pattern counts from the corner of the active area.
        int[,] pattern = { { 10, 20 }, { 30, 40 } };
        Assert.Equal(pattern[((int)top + 3) & 1, ((int)left + 2) & 1], level!.Value.At(2, 3));
        Assert.Equal(pattern[((int)top + 4) & 1, ((int)left + 5) & 1], level.Value.At(5, 4));
    }

    [Fact]
    public void Rational_black_levels_are_rounded_to_the_nearest_integer()
    {
        var options = new SyntheticDngOptions { BlackLevelRepeat = [2, 2], BlackLevelRationals = [(3, 2), (5, 4), (7, 3), (1000, 7)] };

        Assert.Equal(new RawBlackLevel(2, 1, 2, 143), Black(options));
    }

    [Theory]
    [InlineData(new ushort[] { 3, 3 }, new ushort[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
    [InlineData(new ushort[] { 1, 2 }, new ushort[] { 1, 2 })]
    [InlineData(new ushort[] { 2, 2 }, new ushort[] { 1, 2, 3 })]
    public void A_black_level_pattern_of_another_size_or_count_gives_no_black_level(ushort[] repeat, ushort[] levels)
    {
        Assert.Null(Black(new SyntheticDngOptions { BlackLevelRepeat = repeat, BlackLevel = levels }));
    }

    [Fact]
    public void A_black_level_that_varies_by_column_or_row_gives_no_black_level()
    {
        (int, int)[] zeros = [.. Enumerable.Repeat((0, 1), 16)];
        (int, int)[] varying = [.. zeros];
        varying[5] = (3, 2);

        Assert.Equal(new RawBlackLevel(64, 64, 64, 64), Black(new SyntheticDngOptions { BlackLevel = [64], BlackLevelDeltaH = zeros }));
        Assert.Null(Black(new SyntheticDngOptions { BlackLevel = [64], BlackLevelDeltaH = varying }));
        Assert.Null(Black(new SyntheticDngOptions { BlackLevel = [64], BlackLevelDeltaV = [(0, 1), (0, 1), (-1, 4), (0, 1)] }));
    }

    [Fact]
    public void The_black_level_is_not_limited_to_14_bits_or_to_a_red_green_green_blue_pattern()
    {
        var options = new SyntheticDngOptions { Bits = 10, CfaPattern = [1, 0, 2, 1], BlackLevel = [64] };

        Assert.Equal(new RawBlackLevel(64, 64, 64, 64), Black(options));
        Assert.Equal(CfaPattern.Grbg, Read(options).CfaPattern);
    }

    // ---------- white balance ----------

    [Fact]
    public void The_white_balance_is_the_inverse_of_the_as_shot_neutral()
    {
        RawWhiteBalance? wb = Read(new SyntheticDngOptions()).WhiteBalance;

        Assert.NotNull(wb);
        Assert.Equal(2.0, wb.Value.Red, 9);
        Assert.Equal(1.0, wb.Value.Green1, 9);
        Assert.Equal(1.0, wb.Value.Green2, 9);
        Assert.Equal(1.6, wb.Value.Blue, 9);
        Assert.Equal(RawWhiteBalanceSource.DngAsShotNeutral, wb.Value.Source);
    }

    [Fact]
    public void The_white_balance_follows_the_plane_colours()
    {
        var options = new SyntheticDngOptions { CfaPlaneColor = [2, 1, 0], AsShotNeutral = [(250, 1000), (1000, 1000), (500, 1000)] };

        RawWhiteBalance wb = Read(options).WhiteBalance!.Value;

        Assert.Equal(2.0, wb.Red, 9);
        Assert.Equal(1.0, wb.Green1, 9);
        Assert.Equal(4.0, wb.Blue, 9);
    }

    [Fact]
    public void The_white_balance_is_null_when_absent_or_implausible()
    {
        Assert.Null(Read(new SyntheticDngOptions { AsShotNeutral = null }).WhiteBalance);
        Assert.Null(Read(new SyntheticDngOptions { AsShotNeutral = [(0, 1000), (1000, 1000), (500, 1000)] }).WhiteBalance);
        Assert.Null(Read(new SyntheticDngOptions { AsShotNeutral = [(1, 1000), (1000, 1000), (500, 1000)] }).WhiteBalance);
        Assert.Null(Read(new SyntheticDngOptions { AsShotNeutral = [(500, 1000), (1000, 1000)] }).WhiteBalance);
        Assert.Null(Read(new SyntheticDngOptions { AsShotNeutral = [(500, 0), (1000, 1000), (500, 1000)] }).WhiteBalance);
    }

    [Fact]
    public void As_shot_white_coordinates_alone_give_no_white_balance()
    {
        var options = new SyntheticDngOptions { AsShotNeutral = null, ExtraMainTags = main => main.Rationals(50729, (3127, 10000), (3290, 10000)) };

        Assert.Null(Read(options).WhiteBalance);
    }

    // ---------- previews ----------

    [Fact]
    public void A_JPEG_preview_of_a_sub_directory_is_listed_and_read_and_the_thumbnail_is_not()
    {
        byte[] jpeg = [0xFF, 0xD8, 1, 2, 3, 4, 0xFF, 0xD9];
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { PreviewJpeg = jpeg }));

        Assert.Single(raw.Previews);
        Assert.Equal(jpeg, raw.ReadPreviewJpeg());
    }

    [Fact]
    public void The_previews_of_the_first_directory_and_of_the_sub_directories_are_listed_largest_first()
    {
        byte[] small = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] large = [0xFF, 0xD8, 1, 2, 3, 4, 5, 6, 0xFF, 0xD9];
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { PreviewJpeg = small, MainPreviewJpeg = large }));

        Assert.Equal(2, raw.Previews.Count);
        Assert.Equal(large, raw.ReadPreviewJpeg(raw.Previews[0]));
        Assert.Equal(small, raw.ReadPreviewJpeg(raw.Previews[1]));
    }

    [Fact]
    public void A_DNG_without_a_JPEG_preview_has_none()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { PreviewJpeg = null }));

        Assert.Empty(raw.Previews);
        Assert.Null(raw.ReadPreviewJpeg());
    }

    [Fact]
    public void A_preview_that_does_not_start_like_a_JPEG_stream_is_left_out()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { PreviewJpeg = [1, 2, 3, 4] }));

        Assert.Empty(raw.Previews);
    }

    // ---------- decoding ----------

    public static TheoryData<int, bool, bool> Layouts()
    {
        var data = new TheoryData<int, bool, bool>();
        foreach (int bits in new[] { 8, 9, 10, 12, 14, 15, 16 })
        {
            foreach (bool big in new[] { false, true })
            {
                foreach (bool tiled in new[] { false, true })
                {
                    data.Add(bits, big, tiled);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Uncompressed_samples_are_decoded_whatever_their_size_byte_order_and_layout(int bits, bool bigEndian, bool tiled)
    {
        // The width and the height are not multiples of the tile, so that the edge tiles are padded.
        const int width = 21, height = 13;
        var rng = new Random(bits);
        ushort[] samples = [.. Enumerable.Range(0, width * height).Select(_ => (ushort)rng.Next(1 << bits))];
        var options = new SyntheticDngOptions { Width = width, Height = height, Bits = bits, BigEndian = bigEndian, Tiled = tiled, TileWidth = 8, TileHeight = 8, RowsPerStrip = 5, Samples = samples };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        RawImage image = raw.Decode();

        Assert.Equal(samples, image.Mosaic.ToArray());
        Assert.Equal(bits, image.BitsPerSample);
        Assert.Equal((1 << bits) - 1, image.WhiteLevel);
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
    }

    [Fact]
    public void Decoding_into_a_buffer_writes_the_image_and_nothing_more()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Tiled = true }));
        ushort[] buffer = new ushort[(16 * 12) + 5];
        Array.Fill(buffer, (ushort)0xFFFF);

        int written = raw.Decode(buffer);

        Assert.Equal(16 * 12, written);
        Assert.Equal(SyntheticDng.DefaultSamples(16, 12, 12), buffer[..(16 * 12)]);
        Assert.All(buffer[(16 * 12)..], v => Assert.Equal(0xFFFF, v));
        Assert.Throws<ArgumentException>(() => raw.Decode(new ushort[(16 * 12) - 1]));
    }

    [Fact]
    public void The_linearization_table_is_applied_and_a_value_beyond_its_end_takes_the_last_entry()
    {
        ushort[] table = [.. Enumerable.Range(0, 100).Select(i => (ushort)(i * 3))];
        ushort[] samples = SyntheticDng.DefaultSamples(16, 12, 8);
        var options = new SyntheticDngOptions { Bits = 8, Samples = samples, LinearizationTable = table };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        RawImage image = raw.Decode();

        Assert.Contains(samples, s => s >= 100);
        Assert.Equal(samples.Select(s => table[Math.Min((int)s, 99)]).ToArray(), image.Mosaic.ToArray());
        // The samples are in linear units: the bits are those of the largest value of the table.
        Assert.Equal(9, image.BitsPerSample);
        Assert.Equal(511, image.WhiteLevel);
        Assert.All(image.Mosaic.ToArray(), s => Assert.True(s < 1 << image.BitsPerSample));
    }

    [Fact]
    public void A_linearization_table_works_on_tiles_of_a_packed_depth()
    {
        ushort[] table = [.. Enumerable.Range(0, 1 << 10).Select(i => (ushort)(i * 16))];
        ushort[] samples = SyntheticDng.DefaultSamples(21, 13, 10);
        var options = new SyntheticDngOptions { Width = 21, Height = 13, Bits = 10, Tiled = true, Samples = samples, LinearizationTable = table, WhiteLevel = 16000, BigEndian = true };

        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        RawImage image = raw.Decode();

        Assert.Equal(samples.Select(s => table[s]).ToArray(), image.Mosaic.ToArray());
        Assert.Equal(14, image.BitsPerSample);
        Assert.Equal(16000, image.WhiteLevel);
    }

    [Fact]
    public void A_linearization_table_that_is_not_valid_is_a_corrupt_file()
    {
        Assert.Throws<CorruptRawFileException>(() => Read(new SyntheticDngOptions { ExtraRawTags = raw => raw.Longs(50712, 1, 2, 3) }));
    }

    [Fact]
    public void Decoding_can_be_cancelled()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build());
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => raw.Decode(source.Token));
    }

    [Fact]
    public void Decoding_after_the_file_is_disposed_fails()
    {
        RawFile raw = RawFile.Open(SyntheticDng.Build());
        raw.Dispose();

        Assert.Throws<ObjectDisposedException>(() => raw.Decode());
    }

    // ---------- what is not decoded ----------

    [Theory]
    [InlineData(7, RawCompression.Jpeg)]
    [InlineData(8, RawCompression.Unknown)]
    [InlineData(34892, RawCompression.Unknown)]
    public void A_compressed_DNG_opens_with_its_metadata_and_decoding_names_the_compression(int code, RawCompression expected)
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Compression = code, Bits = 14 }));

        Assert.Equal(expected, raw.Metadata.Compression);
        Assert.Equal(code, raw.Metadata.CompressionCode);
        Assert.Equal(CfaPattern.Rggb, raw.Metadata.CfaPattern);
        Assert.Equal(14, raw.Metadata.BitsPerSample);
        UnsupportedCompressionException error = Assert.Throws<UnsupportedCompressionException>(() => raw.Decode());
        Assert.Equal(code, error.Code);
        Assert.Throws<UnsupportedCompressionException>(() => raw.Decode(new ushort[16 * 12]));
    }

    [Fact]
    public void A_linear_raw_image_opens_and_decoding_is_refused()
    {
        var options = new SyntheticDngOptions { Photometric = 34892, SamplesPerPixel = 3, Bits = 16 };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        Assert.Equal(CfaPattern.Unknown, raw.Metadata.CfaPattern);
        Assert.Equal(16, raw.Metadata.ImageWidth);
        Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
    }

    [Theory]
    [InlineData(34892, 1, 16, 0)]
    [InlineData(32803, 3, 16, 0)]
    [InlineData(32803, 1, 16, 3)]
    [InlineData(32803, 1, 16, 2)]
    [InlineData(32803, 1, 4, 0)]
    [InlineData(32803, 1, 24, 0)]
    [InlineData(32803, 1, 32, 0)]
    public void An_image_that_is_not_a_one_sample_mosaic_of_8_to_16_bits_is_refused_even_if_uncompressed(int photometric, int samplesPerPixel, int bits, int sampleFormat)
    {
        var options = new SyntheticDngOptions { Photometric = photometric, SamplesPerPixel = samplesPerPixel, Bits = bits, SampleFormat = sampleFormat, RawData = [new byte[64]] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));

        Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
    }

    // ---------- damaged and hostile files ----------

    [Fact]
    public void A_strip_count_that_does_not_match_the_image_is_a_corrupt_file()
    {
        // 12 rows in strips of 6 need 2 strips.
        Assert.Throws<CorruptRawFileException>(() => Read(new SyntheticDngOptions { RawData = [new byte[144]] }));
    }

    [Fact]
    public void A_tile_count_that_does_not_match_the_image_is_a_corrupt_file()
    {
        Assert.Throws<CorruptRawFileException>(() => Read(new SyntheticDngOptions { Tiled = true, RawData = [new byte[96], new byte[96]] }));
    }

    [Fact]
    public void A_strip_that_is_too_short_for_its_rows_fails_when_decoding()
    {
        byte[][] strips = [new byte[16 * 6 * 3 / 2], new byte[(16 * 6 * 3 / 2) - 1]];
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { RawData = strips }));

        Assert.Throws<CorruptRawFileException>(() => raw.Decode());
    }

    [Fact]
    public void Tiles_that_overlap_are_refused()
    {
        RawStructure good = Structure(new RawDataLayout(true, 8, 8), [new ByteRange(0, 96), new ByteRange(96, 96), new ByteRange(192, 96), new ByteRange(288, 96)]);
        DngUncompressedDecoder.Check(good);

        RawStructure overlapping = good with { RawStrips = [new ByteRange(0, 96), new ByteRange(90, 96), new ByteRange(192, 96), new ByteRange(288, 96)] };

        Assert.Throws<CorruptRawFileException>(() => DngUncompressedDecoder.Check(overlapping));
    }

    [Fact]
    public void A_layout_that_does_not_match_the_ranges_is_refused()
    {
        RawStructure structure = Structure(new RawDataLayout(true, 8, 8), [new ByteRange(0, 96)]);

        Assert.Throws<CorruptRawFileException>(() => DngUncompressedDecoder.Check(structure));
        Assert.Throws<CorruptRawFileException>(() => DngUncompressedDecoder.Check(structure with { Layout = new RawDataLayout(true, 0, 8) }));
    }

    // 16 x 12 samples of 12 bits.
    private static RawStructure Structure(RawDataLayout layout, List<ByteRange> ranges)
    {
        var metadata = new RawMetadata
        {
            MediaType = RawMediaTypes.AdobeDng,
            Make = "m",
            Model = "m",
            ImageWidth = 16,
            ImageHeight = 12,
            ActiveArea = new RawRectangle(0, 0, 16, 12),
            CfaPattern = CfaPattern.Rggb,
            BitsPerSample = 12,
            Compression = RawCompression.Uncompressed,
            CompressionCode = 1,
        };
        return new RawStructure(metadata, ranges, []) { Layout = layout, StoredBitsPerSample = 12 };
    }

    [Fact]
    public void An_image_far_larger_than_its_file_is_refused_before_anything_is_allocated()
    {
        var options = new SyntheticDngOptions { Width = 1 << 20, Height = 1 << 20, RowsPerStrip = 1 << 20, RawData = [new byte[1000]] };
        using RawFile raw = RawFile.Open(SyntheticDng.Build(options));
        ushort[] small = new ushort[10];

        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() => raw.Decode());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error is RawException, error?.GetType().Name);
        Assert.True(allocated < 100_000, $"{allocated} bytes allocated");
        Assert.True(Record.Exception(() => raw.Decode(small)) is RawException or ArgumentException);
    }

    private sealed class CountingSource(byte[] data) : ByteSource
    {
        public int Reads { get; private set; }

        public override long Length => data.Length;

        public override void ReadExactly(long offset, Span<byte> destination)
        {
            Reads++;
            data.AsSpan(checked((int)offset), destination.Length).CopyTo(destination);
        }
    }

    [Fact]
    public void A_million_strips_are_listed_with_a_few_reads_of_the_file()
    {
        const int rows = 1 << 20;
        byte[][] strips = [.. Enumerable.Range(0, rows).Select(_ => new byte[1])];
        byte[] file = SyntheticDng.Build(new SyntheticDngOptions { Width = 1, Height = rows, Bits = 8, RowsPerStrip = 1, RawData = strips, PreviewJpeg = null });
        var source = new CountingSource(file);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        RawStructure structure = new RawStructureReader().Read(source);

        Assert.Equal(rows, structure.RawStrips.Count);
        Assert.True(source.Reads < 500, $"{source.Reads} reads");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public void A_tile_size_of_one_pixel_on_a_huge_image_is_refused_when_opening()
    {
        var options = new SyntheticDngOptions { Width = 1 << 20, Height = 1 << 20, Tiled = true, TileWidth = 1, TileHeight = 1, RawData = [new byte[1000]] };

        Assert.Throws<CorruptRawFileException>(() => Read(options));
    }

    [Fact]
    public void Truncating_a_DNG_anywhere_fails_with_a_RawException_and_nothing_else()
    {
        foreach (SyntheticDngOptions options in new[]
        {
            new SyntheticDngOptions { Width = 8, Height = 4 },
            new SyntheticDngOptions { Width = 9, Height = 5, Tiled = true, TileWidth = 4, TileHeight = 4, BigEndian = true, MainPreviewJpeg = [0xFF, 0xD8, 1, 2, 0xFF, 0xD9], LinearizationTable = [1, 2, 3] },
        })
        {
            byte[] file = SyntheticDng.Build(options);
            for (int length = 0; length < file.Length; length++)
            {
                byte[] cut = file[..length];
                Exception? error = Record.Exception(() => Read(cut));
                Assert.True(error is RawException, $"length {length}: {error?.GetType().Name ?? "no error"}");
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Damaging_bytes_never_fails_with_anything_but_a_RawException(bool bigEndian, bool tiled)
    {
        byte[] original = SyntheticDng.Build(new SyntheticDngOptions
        {
            Width = 9,
            Height = 5,
            Bits = 10,
            BigEndian = bigEndian,
            Tiled = tiled,
            TileWidth = 4,
            TileHeight = 4,
            RowsPerStrip = 2,
            MainPreviewJpeg = [0xFF, 0xD8, 1, 2, 0xFF, 0xD9],
            LinearizationTable = [.. Enumerable.Range(0, 1024).Select(i => (ushort)i)],
            ActiveArea = [0, 0, 5, 9],
            BlackLevelRepeat = [2, 2],
            BlackLevel = [1, 2, 3, 4],
            BlackLevelDeltaH = [.. Enumerable.Repeat((0, 1), 9)],
        });
        var random = new Random(777);
        ushort[] buffer = new ushort[9 * 5];

        for (int iteration = 0; iteration < 4000; iteration++)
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
                foreach (RawPreview preview in raw.Previews)
                {
                    raw.ReadPreviewJpeg(preview);
                }

                if (raw.Metadata.ImageWidth * (long)raw.Metadata.ImageHeight <= buffer.Length)
                {
                    raw.Decode(buffer);
                }
                else
                {
                    raw.Decode(new ushort[1]);
                }
            });
            Assert.True(error is null or RawException or ArgumentException, $"iteration {iteration}: {error?.GetType().Name}: {error?.Message}");
        }
    }

    // ---------- allocation budgets ----------

    [Fact]
    public void Reading_the_metadata_of_a_DNG_in_memory_stays_within_an_allocation_budget()
    {
        byte[] file = SyntheticDng.Build();
        Read(file);

        long before = GC.GetAllocatedBytesForCurrentThread();
        RawMetadata metadata = Read(file);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(metadata);
        Assert.True(allocated < 8_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void Decoding_a_DNG_into_a_buffer_does_not_allocate_more_than_a_little()
    {
        using RawFile raw = RawFile.Open(SyntheticDng.Build(new SyntheticDngOptions { Tiled = true, LinearizationTable = [.. Enumerable.Range(0, 4096).Select(i => (ushort)i)] }));
        ushort[] buffer = new ushort[16 * 12];
        raw.Decode(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        raw.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 1024, $"{allocated} bytes allocated");
    }
}
