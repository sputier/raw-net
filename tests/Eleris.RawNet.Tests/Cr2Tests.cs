using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Tests;

public class Cr2Tests
{
    private static RawFile Open(SyntheticCr2Options? options = null) => RawFile.Open(SyntheticCr2.Build(options));

    private static ushort[] Decode(RawFile file)
    {
        ushort[] samples = new ushort[file.Metadata.ImageWidth * file.Metadata.ImageHeight];
        Assert.Equal(samples.Length, file.Decode(samples));
        return samples;
    }

    [Fact]
    public void The_metadata_comes_from_the_directories_and_the_MakerNote()
    {
        using RawFile file = Open(new SyntheticCr2Options { CanonLens = "ignored when Exif has one" });
        RawMetadata m = file.Metadata;

        Assert.Equal(RawMediaTypes.CanonCr2, m.MediaType);
        Assert.Equal("image/x-canon-cr2", m.MediaType);
        Assert.Equal("Canon", m.Make);
        Assert.Equal("Canon EOS Test", m.Model);
        Assert.Equal("Firmware 1.0", m.Software);
        Assert.Equal("EF50mm f/1.8", m.LensModel);
        Assert.Equal(50, m.FocalLengthMillimetres);
        Assert.Equal(2.8, m.FNumber);
        Assert.Equal(1.0 / 250, m.ExposureTimeSeconds);
        Assert.Equal(400, m.Iso);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), m.CaptureDateTime);
        Assert.Equal(64, m.ImageWidth);
        Assert.Equal(40, m.ImageHeight);
        Assert.Equal(14, m.BitsPerSample);
        Assert.Equal(RawCompression.OldJpeg, m.Compression);
        Assert.Equal(6, m.CompressionCode);
        Assert.Null(m.ShutterCount);
        Assert.Null(m.BlackLevel);
        Assert.Null(m.WhiteLevel);
    }

    [Fact]
    public void The_serial_number_is_the_Exif_one_or_the_Canon_one_in_ten_digits()
    {
        using (RawFile canon = Open(new SyntheticCr2Options { CanonSerial = 123456789 }))
        {
            Assert.Equal("0123456789", canon.Metadata.SerialNumber);
        }

        using (RawFile exif = Open(new SyntheticCr2Options { CanonSerial = 123456789, BodySerial = "082013000351" }))
        {
            Assert.Equal("082013000351", exif.Metadata.SerialNumber);
        }

        using RawFile none = Open(new SyntheticCr2Options { CanonSerial = null });
        Assert.Null(none.Metadata.SerialNumber);
    }

    [Fact]
    public void The_lens_comes_from_the_MakerNote_when_Exif_has_none()
    {
        using RawFile file = Open(new SyntheticCr2Options { ExifLens = null, CanonLens = "EF-S18-55mm" });
        Assert.Equal("EF-S18-55mm", file.Metadata.LensModel);

        using RawFile neither = Open(new SyntheticCr2Options { ExifLens = null });
        Assert.Null(neither.Metadata.LensModel);
    }

    [Fact]
    public void A_file_without_a_MakerNote_still_opens()
    {
        using RawFile file = Open(new SyntheticCr2Options { MakerNote = false });

        Assert.Null(file.Metadata.SerialNumber);
        Assert.Equal(new RawRectangle(0, 0, 64, 40), file.Metadata.ActiveArea);
        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Fact]
    public void The_active_area_comes_from_the_borders_of_the_sensor_info()
    {
        using RawFile file = Open();

        Assert.Equal(new RawRectangle(8, 4, 48, 32), file.Metadata.ActiveArea);
    }

    [Theory]
    [InlineData(63, 40)]
    [InlineData(64, 41)]
    public void A_sensor_of_another_size_than_the_image_gives_the_whole_image(int sensorWidth, int sensorHeight)
    {
        ushort[] info = [34, (ushort)sensorWidth, (ushort)sensorHeight, 1, 1, 8, 4, 54, 34, 0, 0, 0, 0];
        using RawFile file = Open(new SyntheticCr2Options { SensorInfo = info });

        Assert.Equal(new RawRectangle(0, 0, 64, 40), file.Metadata.ActiveArea);
    }

    [Theory]
    [InlineData(10, 4, 5, 34)]
    [InlineData(8, 4, 64, 34)]
    [InlineData(8, 4, 54, 40)]
    [InlineData(8, 50, 54, 34)]
    public void Borders_that_do_not_fit_in_the_image_give_the_whole_image(int left, int top, int right, int bottom)
    {
        ushort[] info = [34, 64, 40, 1, 1, (ushort)left, (ushort)top, (ushort)right, (ushort)bottom, 0, 0, 0, 0];
        using RawFile file = Open(new SyntheticCr2Options { SensorInfo = info });

        Assert.Equal(new RawRectangle(0, 0, 64, 40), file.Metadata.ActiveArea);
    }

    [Fact]
    public void The_pattern_is_unknown_for_a_body_that_was_not_checked_on_files()
    {
        using RawFile file = Open();

        Assert.Equal(CfaPattern.Unknown, file.Metadata.CfaPattern);
    }

    [Theory]
    [InlineData("Canon EOS REBEL T3i", 5344, 3516, CfaPattern.Gbrg)]
    [InlineData("Canon PowerShot S100", 4160, 3124, CfaPattern.Gbrg)]
    [InlineData("Canon EOS 6D", 5568, 3708, CfaPattern.Rggb)]
    [InlineData("Canon EOS DIGITAL REBEL XT", 3516, 2328, CfaPattern.Rggb)]
    [InlineData("Canon EOS 6D", 5568, 3709, CfaPattern.Unknown)]
    [InlineData("Canon EOS 6D Mark II", 5568, 3708, CfaPattern.Unknown)]
    [InlineData("Canon EOS 1100D", 4352, 2874, CfaPattern.Unknown)]
    [InlineData("Canon EOS 550D", 5344, 3516, CfaPattern.Unknown)]
    [InlineData(null, 5568, 3708, CfaPattern.Unknown)]
    [InlineData("Canon EOS Test", 64, 40, CfaPattern.Unknown)]
    public void The_pattern_depends_on_the_body_and_the_size_of_the_raw_image(string? model, int width, int height, CfaPattern expected) =>
        Assert.Equal(expected, Cr2StructureReader.PatternOf(model, width, height));

    [Fact]
    public void The_white_balance_is_read_from_the_as_shot_levels_divided_by_the_green()
    {
        using RawFile file = Open(new SyntheticCr2Options { ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });

        RawWhiteBalance wb = Assert.NotNull(file.Metadata.WhiteBalance);
        Assert.Equal(2.0, wb.Red);
        Assert.Equal(1.0, wb.Green1);
        Assert.Equal(1.0, wb.Green2);
        Assert.Equal(1.5, wb.Blue);
        Assert.Equal(RawWhiteBalanceSource.CanonColorData, wb.Source);
    }

    [Fact]
    public void Two_different_greens_are_kept_apart_and_the_unit_is_their_mean()
    {
        using RawFile file = Open(new SyntheticCr2Options { ColorData = SyntheticCr2.ColorDataOf(2000, 1010, 1030, 1500) });

        RawWhiteBalance wb = Assert.NotNull(file.Metadata.WhiteBalance);
        Assert.Equal(2000 / 1020.0, wb.Red, 9);
        Assert.Equal(1010 / 1020.0, wb.Green1, 9);
        Assert.Equal(1030 / 1020.0, wb.Green2, 9);
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(-5, 1024)]
    [InlineData(1024, 0)]
    [InlineData(32000, 100)]
    public void Implausible_levels_give_no_white_balance(short red, short green)
    {
        using RawFile file = Open(new SyntheticCr2Options { ColorData = SyntheticCr2.ColorDataOf(red, green, green, 1500) });

        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Theory]
    [InlineData(8, 1313)]
    [InlineData(12, 1313)]
    [InlineData(16, 1313)]
    [InlineData(0, 1313)]
    [InlineData(10, 1314)]
    [InlineData(10, 674)]
    [InlineData(2, 1313)]
    public void A_pair_of_version_and_size_that_was_not_seen_on_files_gives_no_white_balance(short version, int count)
    {
        short[] data = new short[count];
        data[63] = 2048;
        data[64] = data[65] = 1024;
        data[66] = 1536;
        data[0] = version;
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data });

        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Theory]
    [InlineData(674, 2, 63)]
    [InlineData(692, 3, 63)]
    [InlineData(796, 1, 63)]
    [InlineData(1227, 5, 63)]
    [InlineData(1250, 6, 63)]
    [InlineData(1251, 7, 63)]
    [InlineData(1273, 10, 63)]
    [InlineData(1275, 10, 63)]
    [InlineData(1312, 10, 63)]
    [InlineData(1313, 10, 63)]
    [InlineData(1337, 7, 63)]
    [InlineData(1338, 7, 63)]
    [InlineData(1346, 9, 63)]
    [InlineData(1353, 14, 63)]
    [InlineData(1506, 11, 63)]
    [InlineData(1592, 13, 63)]
    [InlineData(1602, 15, 63)]
    [InlineData(582, 1164, 25)]
    [InlineData(5120, -3, 71)]
    public void Every_pair_of_version_and_size_seen_on_files_has_its_levels_at_its_index(int count, short version, int index)
    {
        short[] data = new short[count];
        data[0] = version;
        data[index] = 2000;
        data[index + 1] = data[index + 2] = 1000;
        data[index + 3] = 1500;
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data });

        RawWhiteBalance wb = Assert.NotNull(file.Metadata.WhiteBalance);
        Assert.Equal(2.0, wb.Red);
        Assert.Equal(1.5, wb.Blue);
        Assert.Equal(RawWhiteBalanceSource.CanonColorData, wb.Source);
    }

    [Theory]
    [InlineData(1000, 1030)]
    [InlineData(1024, 1100)]
    [InlineData(900, 1024)]
    public void Greens_that_differ_by_more_than_two_percent_give_no_white_balance(short green1, short green2)
    {
        short[] data = SyntheticCr2.ColorDataOf(2048, green1, green2, 1536);
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data });

        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Fact]
    public void Greens_that_differ_by_a_little_are_accepted()
    {
        using RawFile file = Open(new SyntheticCr2Options { ColorData = SyntheticCr2.ColorDataOf(2048, 1018, 1020, 1536) });

        Assert.NotNull(file.Metadata.WhiteBalance);
    }

    [Fact]
    public void A_record_of_an_unlisted_size_that_ends_right_after_the_levels_gives_no_white_balance()
    {
        short[] data = new short[674];
        data[0] = 2;
        data[63] = 2048;
        data[64] = data[65] = 1024;
        data[66] = 1536;
        // The same layout cut right after the blue level.
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data[..67] });

        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Fact]
    public void A_ColorData_too_short_for_its_layout_gives_no_white_balance()
    {
        short[] data = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536)[..66];
        data[0] = 2;
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data });

        Assert.Null(file.Metadata.WhiteBalance);
    }

    [Fact]
    public void The_old_layout_of_582_values_has_its_levels_at_25()
    {
        short[] data = new short[582];
        data[0] = 1164;
        data[25] = 1774;
        data[26] = 1144;
        data[27] = 1144;
        data[28] = 2487;
        using RawFile file = Open(new SyntheticCr2Options { ColorData = data });

        RawWhiteBalance wb = Assert.NotNull(file.Metadata.WhiteBalance);
        Assert.Equal(1774 / 1144.0, wb.Red, 9);
        Assert.Equal(2487 / 1144.0, wb.Blue, 9);
    }

    [Fact]
    public void The_previews_are_the_JPEGs_of_the_first_two_directories_largest_first()
    {
        byte[] main = [0xFF, 0xD8, 1, 2, 3, 4, 5, 6, 0xFF, 0xD9];
        byte[] thumbnail = [0xFF, 0xD8, 7, 0xFF, 0xD9];
        using RawFile file = Open(new SyntheticCr2Options { MainPreviewJpeg = main, ThumbnailJpeg = thumbnail });

        Assert.Equal(2, file.Previews.Count);
        Assert.Equal(main, file.ReadPreviewJpeg());
        Assert.Equal(thumbnail, file.ReadPreviewJpeg(file.Previews[1]));
    }

    [Fact]
    public void The_uncompressed_preview_and_the_raw_image_are_not_listed_as_previews()
    {
        using RawFile file = Open(new SyntheticCr2Options { MainPreviewJpeg = null, ThumbnailJpeg = null });

        Assert.Empty(file.Previews);
        Assert.Null(file.ReadPreviewJpeg());
    }

    [Fact]
    public void A_file_without_the_RGB_directory_still_has_its_previews()
    {
        using RawFile file = Open(new SyntheticCr2Options { RgbPreviewDirectory = false });

        Assert.Equal(2, file.Previews.Count);
        Assert.Equal(CfaPattern.Unknown, file.Metadata.CfaPattern);
        Assert.Equal(64 * 40, Decode(file).Length);
    }

    [Theory]
    [InlineData(new ushort[] { 1, 32, 32 })]
    [InlineData(new ushort[] { 2, 24, 16 })]
    [InlineData(new ushort[] { 3, 16, 16 })]
    [InlineData(new ushort[] { 63, 1, 1 })]
    [InlineData(new ushort[] { 0, 0, 64 })]
    public void The_slices_are_put_back_in_their_columns(ushort[] slices)
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Slices = slices, Samples = expected });

        Assert.Equal(expected, Decode(file));
    }

    [Fact]
    public void An_image_without_the_slices_tag_is_one_slice()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Slices = null, Samples = expected });

        Assert.Equal(expected, Decode(file));
    }

    [Fact]
    public void With_no_slice_to_cut_the_widths_of_the_tag_are_not_used()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Slices = [0, 0, 60], Samples = expected });

        Assert.Equal(64, file.Metadata.ImageWidth);
        Assert.Equal(expected, Decode(file));
    }

    [Theory]
    [InlineData(new ushort[] { 1, 32, 31 })]
    [InlineData(new ushort[] { 2, 32, 0 })]
    [InlineData(new ushort[] { 2, 0, 64 })]
    [InlineData(new ushort[] { 1, 32 })]
    [InlineData(new ushort[] { 65535, 65535, 65535 })]
    public void Slices_that_do_not_add_up_to_the_width_are_refused(ushort[] slices)
    {
        byte[] stream = LosslessJpegEncoder.Encode(SyntheticCr2.DefaultSamples(64, 40, 14), 32, 40, 2, 14);

        Assert.Throws<CorruptRawFileException>(() => Open(new SyntheticCr2Options { Slices = slices, RawStream = stream }));
    }

    [Fact]
    public void Four_components_make_an_image_four_times_as_wide_as_the_frame()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 24, 14);
        using RawFile file = Open(new SyntheticCr2Options { Components = 4, Height = 24, Slices = [1, 32, 32], Samples = expected });

        Assert.Equal(64, file.Metadata.ImageWidth);
        Assert.Equal(expected, Decode(file));
    }

    [Theory]
    [InlineData(new ushort[] { 3, 16, 16 })]
    [InlineData(new ushort[] { 2, 20, 24 })]
    [InlineData(new ushort[] { 1, 4, 60 })]
    public void Four_components_with_slices_of_any_widths_are_put_back(ushort[] slices)
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 24, 14);
        using RawFile file = Open(new SyntheticCr2Options { Components = 4, Height = 24, Slices = slices, Samples = expected });

        Assert.Equal(expected, Decode(file));
    }

    [Fact]
    public void The_slices_tag_may_be_written_with_LONG_values()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Slices = [2, 24, 16], SlicesAsLong = [2, 24, 16], Samples = expected });

        Assert.Equal(expected, Decode(file));
    }

    [Theory]
    [InlineData(new uint[] { 4294967295, 4294967295, 5 })]
    [InlineData(new uint[] { 2147483648, 4294967295, 64 })]
    [InlineData(new uint[] { 1, 4294967295, 64 })]
    [InlineData(new uint[] { 65536, 65536, 64 })]
    [InlineData(new uint[] { 1, 70000, 70000 })]
    public void Large_LONG_values_in_the_slices_tag_are_refused_without_overflow(uint[] values)
    {
        byte[] stream = LosslessJpegEncoder.Encode(SyntheticCr2.DefaultSamples(64, 40, 14), 32, 40, 2, 14);

        Assert.Throws<CorruptRawFileException>(() => Open(new SyntheticCr2Options { Slices = null, SlicesAsLong = values, RawStream = stream }));
    }

    [Fact]
    public void A_frame_whose_height_changed_since_the_file_was_opened_is_refused_when_decoded()
    {
        byte[] data = SyntheticCr2.Build();
        using RawFile file = RawFile.Open(data);
        int sof = data.AsSpan().IndexOf(new byte[] { 0xFF, 0xC3 });
        Assert.True(sof > 0);

        // Marker (2), length (2), precision (1), then the height: one row less.
        data[sof + 6]--;

        Assert.Throws<CorruptRawFileException>(() => file.Decode());
    }

    [Fact]
    public void A_sliced_image_far_larger_than_its_strip_is_refused_before_anything_is_allocated()
    {
        byte[] stream = [0xFF, 0xD8, 0xFF, 0xC3, 0, 14, 14, 0xFF, 0xFF, 0xFF, 0xFF, 2, 1, 0x11, 0, 2, 0x11, 0, .. new byte[80]];
        byte[] file = SyntheticCr2.Build(new SyntheticCr2Options { RawStream = stream, Slices = [1, 65535, 65535] });

        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() => RawFile.Open(file));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error is RawException, error?.GetType().Name);
        Assert.True(allocated < 100_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void A_sliced_image_is_decoded_without_a_buffer_the_size_of_the_image()
    {
        // Only two rows of the raster are kept: the allocation of a second decoding does not grow with the image.
        using RawFile small = Open(new SyntheticCr2Options { Width = 64, Height = 40, Slices = [1, 32, 32] });
        using RawFile large = Open(new SyntheticCr2Options { Width = 64, Height = 400, Slices = [1, 32, 32] });
        ushort[] smallBuffer = new ushort[64 * 40], largeBuffer = new ushort[64 * 400];
        small.Decode(smallBuffer);
        large.Decode(largeBuffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        large.Decode(largeBuffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 1024, $"{allocated} bytes allocated");
    }

    [Fact]
    public void The_bits_per_sample_are_the_precision_of_the_JPEG_frame()
    {
        ushort[] samples = SyntheticCr2.DefaultSamples(64, 40, 12);
        using RawFile file = Open(new SyntheticCr2Options { Bits = 12, Samples = samples });

        Assert.Equal(12, file.Metadata.BitsPerSample);
        Assert.Equal(samples, Decode(file));
    }

    [Fact]
    public void Decoding_into_a_buffer_writes_the_image_and_nothing_after_it()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Samples = expected });
        ushort[] buffer = new ushort[(64 * 40) + 10];
        Array.Fill(buffer, (ushort)0xFFFF);

        Assert.Equal(64 * 40, file.Decode(buffer));

        Assert.Equal(expected, buffer[..(64 * 40)]);
        Assert.All(buffer[(64 * 40)..], v => Assert.Equal(0xFFFF, v));
        Assert.Throws<ArgumentException>(() => file.Decode(new ushort[64 * 40 - 1]));
    }

    [Fact]
    public void Decode_returns_an_image_with_the_metadata()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { Samples = expected, ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });

        RawImage image = file.Decode();

        Assert.Equal(64, image.Width);
        Assert.Equal(40, image.Height);
        Assert.Equal(file.Metadata.ActiveArea, image.ActiveArea);
        Assert.Equal(file.Metadata.WhiteBalance, image.WhiteBalance);
        Assert.Equal(expected, image.Mosaic.ToArray());
    }

    [Fact]
    public void A_cancelled_decoding_stops()
    {
        using RawFile file = Open();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => file.Decode(cancelled.Token));
    }

    [Fact]
    public void An_sRAW_image_opens_with_its_metadata_and_is_refused_when_decoded()
    {
        using RawFile file = Open(new SyntheticCr2Options { Components = 3, Sampling = 0x21, Width = 30, Height = 10, Slices = null, SensorInfo = [34, 30, 10, 1, 1, 0, 0, 29, 9, 0, 0, 0, 0] });

        RawMetadata m = file.Metadata;
        Assert.Equal(30, m.ImageWidth);
        Assert.Equal(10, m.ImageHeight);
        Assert.Equal(CfaPattern.Unknown, m.CfaPattern);
        Assert.Null(m.WhiteBalance);
        Assert.Equal(new RawRectangle(0, 0, 30, 10), m.ActiveArea);
        Assert.Equal("Canon EOS Test", m.Model);
        Assert.Throws<UnsupportedFormatException>(() => file.Decode());
        Assert.Throws<UnsupportedFormatException>(() => file.Decode(new ushort[300]));
        Assert.Equal(2, file.Previews.Count);
    }

    [Fact]
    public void A_raw_directory_that_is_not_old_style_JPEG_is_an_unsupported_compression()
    {
        UnsupportedCompressionException error = Assert.Throws<UnsupportedCompressionException>(() => Open(new SyntheticCr2Options { RawCompression = 1 }));

        Assert.Equal(1, error.Code);
    }

    [Fact]
    public void A_camera_of_another_make_is_refused_with_its_name()
    {
        UnsupportedCameraException error = Assert.Throws<UnsupportedCameraException>(() => Open(new SyntheticCr2Options { Make = "Other", Model = "X1" }));

        Assert.Equal("Other", error.Make);
        Assert.Equal("X1", error.Model);
        Assert.Throws<UnsupportedCameraException>(() => Open(new SyntheticCr2Options { Make = null }));
    }

    [Fact]
    public void Another_version_of_the_format_is_refused()
    {
        Assert.Throws<UnsupportedFormatException>(() => Open(new SyntheticCr2Options { Major = 3 }));
    }

    [Fact]
    public void A_file_with_the_letters_CR_elsewhere_than_in_a_CR2_header_is_not_taken_for_a_CR2()
    {
        byte[] header = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, (byte)'C', (byte)'R', 2, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(Cr2StructureReader.IsCr2(ByteSource.FromMemory(header)));
        header[4] = 16;
        Assert.True(Cr2StructureReader.IsCr2(ByteSource.FromMemory(header)));
    }

    [Fact]
    public void A_big_endian_file_is_read()
    {
        ushort[] expected = SyntheticCr2.DefaultSamples(64, 40, 14);
        using RawFile file = Open(new SyntheticCr2Options { BigEndian = true, Samples = expected, ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });

        Assert.Equal("Canon EOS Test", file.Metadata.Model);
        Assert.Equal(new RawRectangle(8, 4, 48, 32), file.Metadata.ActiveArea);
        Assert.Equal("0123456789", file.Metadata.SerialNumber);
        Assert.Equal(2.0, file.Metadata.WhiteBalance?.Red);
        Assert.Equal(expected, Decode(file));
    }

    [Fact]
    public void A_file_cut_inside_the_raw_strip_is_refused_when_opened()
    {
        byte[] file = SyntheticCr2.Build();

        Assert.Throws<CorruptRawFileException>(() => RawFile.Open(file.AsMemory(0, file.Length - 20)));
    }

    [Fact]
    public void A_JPEG_stream_cut_inside_its_strip_is_refused_when_decoded()
    {
        byte[] stream = LosslessJpegEncoder.Encode(SyntheticCr2.DefaultSamples(64, 40, 14), 32, 40, 2, 14);
        byte[] whole = SyntheticCr2.Build(new SyntheticCr2Options { Slices = null, RawStream = stream[..(stream.Length / 2)] });
        using RawFile file = RawFile.Open(whole);

        Assert.Throws<CorruptRawFileException>(() => file.Decode());
    }

    [Fact]
    public void A_raw_image_that_is_not_a_JPEG_is_refused()
    {
        Assert.Throws<CorruptRawFileException>(() => Open(new SyntheticCr2Options { RawStream = new byte[100] }));
        Assert.Throws<CorruptRawFileException>(() => Open(new SyntheticCr2Options { RawStream = [0xFF, 0xD8, 0xFF, 0xD9] }));
    }

    [Fact]
    public void A_stream_that_is_not_lossless_is_refused_with_the_typed_exception()
    {
        byte[] baseline = [0xFF, 0xD8, 0xFF, 0xC0, 0, 11, 8, 0, 8, 0, 8, 1, 1, 0x11, 0, 0xFF, 0xD9, 0, 0, 0];

        Assert.Throws<UnsupportedFormatException>(() => Open(new SyntheticCr2Options { RawStream = baseline }));
    }

    [Fact]
    public void An_image_far_larger_than_its_strip_is_refused_before_anything_is_allocated()
    {
        // A frame of 65535 x 65535 pixels of 2 components in a 100 byte stream.
        byte[] stream = [0xFF, 0xD8, 0xFF, 0xC3, 0, 14, 14, 0xFF, 0xFF, 0xFF, 0xFF, 2, 1, 0x11, 0, 2, 0x11, 0, .. new byte[80]];
        byte[] file = SyntheticCr2.Build(new SyntheticCr2Options { RawStream = stream, Slices = null });

        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() => RawFile.Open(file));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error is RawException, error?.GetType().Name);
        Assert.True(allocated < 100_000, $"{allocated} bytes allocated");
    }

    [Fact]
    public void Truncating_a_file_anywhere_fails_with_a_RawException_and_nothing_else()
    {
        byte[] file = SyntheticCr2.Build(new SyntheticCr2Options { Width = 16, Height = 8, Slices = [1, 8, 8], ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });

        for (int length = 0; length < file.Length; length++)
        {
            byte[] cut = file[..length];
            Exception? error = Record.Exception(() => ReadEverything(cut));
            Assert.True(error is RawException, $"length {length}: {error?.GetType().Name ?? "no error"}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damaging_bytes_never_fails_with_anything_but_a_RawException(bool bigEndian)
    {
        byte[] original = SyntheticCr2.Build(new SyntheticCr2Options { Width = 16, Height = 8, Slices = [1, 8, 8], BigEndian = bigEndian, ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });
        var random = new Random(4242);

        for (int iteration = 0; iteration < 5000; iteration++)
        {
            byte[] file = (byte[])original.Clone();
            int changes = random.Next(1, 6);
            for (int i = 0; i < changes; i++)
            {
                file[random.Next(file.Length)] = (byte)random.Next(256);
            }

            Exception? error = Record.Exception(() => ReadEverything(file));
            Assert.True(error is null or RawException, $"iteration {iteration}: {error?.GetType().Name}: {error?.Message}");
        }
    }

    [Fact]
    public void Reading_the_metadata_of_a_file_in_memory_stays_within_an_allocation_budget()
    {
        byte[] file = SyntheticCr2.Build(new SyntheticCr2Options { ColorData = SyntheticCr2.ColorDataOf(2048, 1024, 1024, 1536) });
        RawFile.Open(file).Dispose();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using RawFile raw = RawFile.Open(file);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(raw.Metadata);
        Assert.True(allocated < 8_000, $"{allocated} bytes allocated");
    }

    [Theory]
    [InlineData(new ushort[] { 0, 0, 64 })]
    [InlineData(new ushort[] { 1, 32, 32 })]
    public void Decoding_into_a_buffer_does_not_allocate_more_than_a_little(ushort[] slices)
    {
        using RawFile file = Open(new SyntheticCr2Options { Slices = slices });
        ushort[] buffer = new ushort[64 * 40];
        file.Decode(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        file.Decode(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated <= 1024, $"{allocated} bytes allocated");
    }

    [Fact]
    public void A_stream_whose_samples_exceed_the_precision_is_refused()
    {
        // The frame says 12 bits, the samples need 14.
        ushort[] samples = SyntheticCr2.DefaultSamples(64, 40, 14);
        byte[] stream = LosslessJpegEncoder.Encode(samples, 32, 40, 2, 14);
        int sof = Array.IndexOf(stream, (byte)0xC3) + 3;
        Assert.Equal(14, stream[sof]);
        stream[sof] = 12;
        using RawFile file = Open(new SyntheticCr2Options { Slices = null, RawStream = stream, Bits = 12 });

        Assert.Throws<CorruptRawFileException>(() => file.Decode());
    }

    private static void ReadEverything(byte[] data)
    {
        using RawFile file = RawFile.Open(data);
        _ = file.Metadata;
        foreach (RawPreview preview in file.Previews)
        {
            _ = file.ReadPreviewJpeg(preview);
        }

        if (file.Metadata.ImageWidth * (long)file.Metadata.ImageHeight <= 1 << 20)
        {
            _ = file.Decode();
        }
    }
}
