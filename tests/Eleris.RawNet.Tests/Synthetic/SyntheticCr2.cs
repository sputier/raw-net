using System.Buffers.Binary;

namespace Eleris.RawNet.Tests.Synthetic;

/// <summary>What a synthetic CR2 file holds. The defaults describe a tiny two-component 14 bit mosaic cut in two slices.</summary>
internal sealed record SyntheticCr2Options
{
    public string? Make { get; init; } = "Canon";

    public string? Model { get; init; } = "Canon EOS Test";

    /// <summary>The width of the image in samples; with <see cref="Components"/> components the JPEG frame is this wide divided by the components.</summary>
    public int Width { get; init; } = 64;

    public int Height { get; init; } = 40;

    public int Bits { get; init; } = 14;

    public int Components { get; init; } = 2;

    /// <summary>The sampling byte of every component of the JPEG frame (0x11 for none).</summary>
    public byte Sampling { get; init; } = 0x11;

    /// <summary>The samples of the image, row after row; by default <see cref="DefaultSamples"/>.</summary>
    public ushort[]? Samples { get; init; }

    /// <summary>The values of the tag 0xC640 (slice count, width of a slice, width of the last one); null to leave the tag out.</summary>
    public ushort[]? Slices { get; init; } = [1, 32, 32];

    /// <summary>Values of the slices tag written as LONG (type 4) instead of SHORT; they replace <see cref="Slices"/> in the file (the image is then cut as <see cref="Slices"/> says, if it is not null).</summary>
    public uint[]? SlicesAsLong { get; init; }

    /// <summary>The compression code of the raw directory.</summary>
    public int RawCompression { get; init; } = 6;

    /// <summary>The JPEG stream of the raw image, replacing the encoded samples (to test a damaged one).</summary>
    public byte[]? RawStream { get; init; }

    public byte[]? MainPreviewJpeg { get; init; } = [0xFF, 0xD8, 1, 2, 3, 4, 0xFF, 0xD9];

    public byte[]? ThumbnailJpeg { get; init; } = [0xFF, 0xD8, 5, 6, 0xFF, 0xD9];

    public byte Major { get; init; } = 2;

    public string DateTime { get; init; } = "2026:03:04 05:06:07";

    public ushort Iso { get; init; } = 400;

    public string? BodySerial { get; init; }

    /// <summary>The Canon serial number tag (0xC) of the MakerNote.</summary>
    public uint? CanonSerial { get; init; } = 123456789;

    public string? ExifLens { get; init; } = "EF50mm f/1.8";

    public string? CanonLens { get; init; }

    /// <summary>The SensorInfo values of the MakerNote (tag 0xE0), the first being its own size; null to leave the tag out. By default the sensor is the image, with 8 columns and 4 rows of margins on each side.</summary>
    public ushort[]? SensorInfo { get; init; }

    /// <summary>The ColorData values (tag 0x4001); null to leave the tag out.</summary>
    public short[]? ColorData { get; init; }

    public bool MakerNote { get; init; } = true;

    /// <summary>Adds a preview directory that holds an uncompressed RGB image (it is no JPEG preview).</summary>
    public bool RgbPreviewDirectory { get; init; } = true;

    public bool BigEndian { get; init; }
}

/// <summary>Builds small CR2 files for tests: the 16 byte header, the four chained directories, a MakerNote, the previews and a lossless JPEG raw image with slices. No real photograph is in them.</summary>
internal static class SyntheticCr2
{
    public const int ColorDataCount = 1313, ColorDataVersion = 10;

    public static ushort[] DefaultSamples(int width, int height, int bits)
    {
        ushort[] samples = new ushort[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                samples[(y * width) + x] = (ushort)(((x * 37) + (y * 101) + 5) % (1 << bits));
            }
        }

        return samples;
    }

    /// <summary>The ColorData of version 10 (1313 values) whose as-shot levels, at index 63, are the given red, green, green, blue.</summary>
    public static short[] ColorDataOf(short red, short green1, short green2, short blue)
    {
        short[] data = new short[ColorDataCount];
        data[0] = ColorDataVersion;
        data[63] = red;
        data[64] = green1;
        data[65] = green2;
        data[66] = blue;
        data[67] = 5200;
        return data;
    }

    /// <summary>The samples of an image as the JPEG raster sees them: the slices one after the other, each one row after row.</summary>
    public static ushort[] ToRaster(ushort[] image, int width, int height, ushort[]? slices)
    {
        if (slices is null || slices[0] == 0)
        {
            return image;
        }

        ushort[] raster = new ushort[image.Length];
        int at = 0, column = 0;
        for (int s = 0; s <= slices[0]; s++)
        {
            int sliceWidth = s == slices[0] ? slices[2] : slices[1];
            for (int row = 0; row < height; row++)
            {
                for (int c = 0; c < sliceWidth; c++)
                {
                    raster[at++] = image[(row * width) + column + c];
                }
            }

            column += sliceWidth;
        }

        return raster;
    }

    public static byte[] Build(SyntheticCr2Options? options = null)
    {
        options ??= new SyntheticCr2Options();
        bool big = options.BigEndian;
        int comps = options.Components;
        bool mosaic = comps is 2 or 4 && options.Sampling == 0x11;
        ushort[] image = options.Samples ?? DefaultSamples(mosaic ? options.Width : options.Width * comps, options.Height, options.Bits);
        byte[] raw = options.RawStream ?? Encode(mosaic ? ToRaster(image, options.Width, options.Height, options.Slices) : image, mosaic ? options.Width / comps : options.Width, options);

        uint mainOffset = 0, thumbnailOffset = 0, rgbOffset = 0, rawOffset = 0, exifIfd = 0, noteIfd = 0, jpegOffset = 0, thumbJpegOffset = 0, rgbDataOffset = 0, rawDataOffset = 0;
        byte[] rgb = new byte[6 * 4 * 3];
        const uint headerBytes = 16;

        var exif = new IfdBuilder(big)
            .Rationals(33434, (1, 250))
            .Rationals(33437, (28, 10))
            .Shorts(34855, options.Iso)
            .Rationals(37386, (500, 10))
            .Text(36867, options.DateTime);
        if (options.ExifLens is { } exifLens)
        {
            exif.Text(42036, exifLens);
        }

        if (options.BodySerial is { } body)
        {
            exif.Text(42033, body);
        }

        IfdBuilder? note = null;
        if (options.MakerNote)
        {
            note = new IfdBuilder(big);
            if (options.CanonSerial is { } serial)
            {
                note.Longs(0xC, serial);
            }

            if (options.CanonLens is { } canonLens)
            {
                note.Text(0x95, canonLens);
            }

            ushort[] sensor = options.SensorInfo ?? [34, (ushort)options.Width, (ushort)options.Height, 1, 1, 8, 4, (ushort)(options.Width - 9), (ushort)(options.Height - 5), 0, 0, 0, 0, 0, 0, 0, 0];
            note.Shorts(0xE0, sensor);
            if (options.ColorData is { } colorData)
            {
                note.SignedShorts(0x4001, colorData);
            }

            exif.Undefined(37500, new byte[16]);
        }

        var main = new IfdBuilder(big);
        if (options.Make is { } make)
        {
            main.Text(271, make);
        }

        if (options.Model is { } model)
        {
            main.Text(272, model);
        }

        main.Text(306, options.DateTime)
            .Text(305, "Firmware 1.0")
            .LazyLongs(34665, 1, () => [exifIfd]);
        if (options.MainPreviewJpeg is { } preview)
        {
            main.Longs(256, 8).Longs(257, 6).Shorts(258, 8, 8, 8).Shorts(259, 6).Shorts(262, 6)
                .LazyLongs(273, 1, () => [jpegOffset]).Shorts(277, 3).Longs(279, (uint)preview.Length);
        }

        var thumbnail = new IfdBuilder(big);
        if (options.ThumbnailJpeg is { } thumb)
        {
            thumbnail.LazyLongs(513, 1, () => [thumbJpegOffset]).Longs(514, (uint)thumb.Length);
        }

        var rgbDirectory = new IfdBuilder(big)
            .Longs(256, 6).Longs(257, 4).Shorts(258, 16, 16, 16).Shorts(259, 1).Shorts(262, 2)
            .LazyLongs(273, 1, () => [rgbDataOffset]).Shorts(277, 3).Longs(279, (uint)rgb.Length);

        var rawDirectory = new IfdBuilder(big)
            .Shorts(259, (ushort)options.RawCompression)
            .LazyLongs(273, 1, () => [rawDataOffset])
            .Longs(279, (uint)raw.Length)
            .Longs(0xC5D8, 1);
        if (options.SlicesAsLong is { } longSlices)
        {
            rawDirectory.Longs(0xC640, longSlices);
        }
        else if (options.Slices is { } slices)
        {
            rawDirectory.Shorts(0xC640, slices);
        }

        // Layout: header, then the chained directories, the Exif directory, the MakerNote, then the data.
        long position = headerBytes;
        mainOffset = (uint)position;
        position += main.Size;
        thumbnailOffset = (uint)position;
        position += thumbnail.Size;
        rgbOffset = (uint)position;
        if (options.RgbPreviewDirectory)
        {
            position += rgbDirectory.Size;
        }

        rawOffset = (uint)position;
        position += rawDirectory.Size;
        exifIfd = (uint)position;
        position += exif.Size;
        noteIfd = (uint)position;
        if (note is not null)
        {
            position += note.Size;
        }

        jpegOffset = (uint)position;
        position += Even(options.MainPreviewJpeg?.Length ?? 0);
        thumbJpegOffset = (uint)position;
        position += Even(options.ThumbnailJpeg?.Length ?? 0);
        rgbDataOffset = (uint)position;
        position += rgb.Length;
        rawDataOffset = (uint)position;
        position += Even(raw.Length);

        byte[] file = new byte[position];
        file[0] = file[1] = big ? (byte)'M' : (byte)'I';
        Put16(file, 2, 42, big);
        Put32(file, 4, headerBytes, big);
        file[8] = (byte)'C';
        file[9] = (byte)'R';
        file[10] = options.Major;
        file[11] = 0;
        Put32(file, 12, rawOffset, big);

        // The note is the MakerNote of the Exif directory: its tag points at it (the placeholder entry is patched below).
        var directories = new List<(IfdBuilder Directory, uint Offset)> { (main, mainOffset), (thumbnail, thumbnailOffset) };
        if (options.RgbPreviewDirectory)
        {
            directories.Add((rgbDirectory, rgbOffset));
        }

        directories.Add((rawDirectory, rawOffset));
        for (int i = 0; i < directories.Count; i++)
        {
            byte[] bytes = directories[i].Directory.Serialize(directories[i].Offset);
            if (i + 1 < directories.Count)
            {
                Put32(bytes, 2 + (12 * (big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes))), directories[i + 1].Offset, big);
            }

            bytes.CopyTo(file, directories[i].Offset);
        }

        byte[] exifBytes = exif.Serialize(exifIfd);
        exifBytes.CopyTo(file, exifIfd);
        if (note is not null)
        {
            // Point the MakerNote entry (an UNDEFINED value of 16 bytes stored out of line) at the note directory.
            PatchMakerNote(file, exifIfd, noteIfd, note.Size, big);
            note.Serialize(noteIfd).CopyTo(file, noteIfd);
        }

        options.MainPreviewJpeg?.CopyTo(file, jpegOffset);
        options.ThumbnailJpeg?.CopyTo(file, thumbJpegOffset);
        rgb.CopyTo(file, rgbDataOffset);
        raw.CopyTo(file, rawDataOffset);
        return file;
    }

    // The entry of the MakerNote in the Exif directory gets the position of the note and its size.
    private static void PatchMakerNote(byte[] file, uint exifIfd, uint noteIfd, int noteSize, bool big)
    {
        int count = big ? BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan((int)exifIfd)) : BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan((int)exifIfd));
        for (int i = 0; i < count; i++)
        {
            int slot = (int)exifIfd + 2 + (12 * i);
            ushort tag = big ? BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(slot)) : BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(slot));
            if (tag == 37500)
            {
                Put32(file, slot + 4, (uint)noteSize, big);
                Put32(file, slot + 8, noteIfd, big);
            }
        }
    }

    private static byte[] Encode(ushort[] raster, int frameWidth, SyntheticCr2Options options)
    {
        // The frame is the raster, with the components of a pixel next to each other.
        byte[] stream = LosslessJpegEncoder.Encode(raster, frameWidth, options.Height, options.Components, options.Bits);
        if (options.Sampling != 0x11)
        {
            // Writes the sampling byte of every component into the frame header (SOF3: marker, length, precision, height, width, count, then id, sampling, table).
            int sof = IndexOfMarker(stream, 0xC3);
            for (int c = 0; c < options.Components; c++)
            {
                stream[sof + 4 + 6 + (3 * c) + 1] = options.Sampling;
            }
        }

        return stream;
    }

    private static int IndexOfMarker(byte[] stream, byte marker)
    {
        for (int i = 0; i < stream.Length - 1; i++)
        {
            if (stream[i] == 0xFF && stream[i + 1] == marker)
            {
                return i;
            }
        }

        throw new InvalidOperationException("No such marker.");
    }

    private static void Put16(byte[] buffer, int at, ushort value, bool big)
    {
        if (big)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(at), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at), value);
        }
    }

    private static void Put32(byte[] buffer, int at, uint value, bool big)
    {
        if (big)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(at), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(at), value);
        }
    }

    private static long Even(long length) => (length + 1) & ~1L;
}
