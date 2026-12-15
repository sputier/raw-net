using System.Buffers.Binary;

namespace Eleris.RawNet.Tests.Synthetic;

/// <summary>What a synthetic DNG file holds. The defaults describe a tiny uncompressed 12 bit mosaic in two strips, in a sub-directory.</summary>
internal sealed record SyntheticDngOptions
{
    public string? Make { get; init; } = "Test Maker";

    public string? Model { get; init; } = "Test Model";

    public string? UniqueCameraModel { get; init; }

    public string Software { get; init; } = "Test software 1.0";

    public string DateTime { get; init; } = "2026:03:04 05:06:07";

    public bool BigEndian { get; init; }

    public int Width { get; init; } = 16;

    public int Height { get; init; } = 12;

    /// <summary>The bits of a stored sample.</summary>
    public int Bits { get; init; } = 12;

    /// <summary>The TIFF compression code of the raw image. Anything but 1 leaves the data as the test gives it (<see cref="RawData"/>).</summary>
    public int Compression { get; init; } = 1;

    public int Photometric { get; init; } = SyntheticNef.CfaPhotometric;

    public int SamplesPerPixel { get; init; } = 1;

    /// <summary>The SampleFormat tag; 0 to leave it out.</summary>
    public int SampleFormat { get; init; }

    /// <summary>True to store the raw image in tiles of <see cref="TileWidth"/> by <see cref="TileHeight"/>.</summary>
    public bool Tiled { get; init; }

    public int TileWidth { get; init; } = 8;

    public int TileHeight { get; init; } = 8;

    public int RowsPerStrip { get; init; } = 6;

    /// <summary>True to put the raw image in the first directory instead of a sub-directory.</summary>
    public bool RawInMainDirectory { get; init; }

    /// <summary>The stored samples, row after row; by default <see cref="SyntheticDng.DefaultSamples"/>.</summary>
    public ushort[]? Samples { get; init; }

    /// <summary>With compression 7 and no <see cref="RawData"/>: the components of the lossless JPEG frame of each strip or tile, whose width is the one of the strip or tile divided by it.</summary>
    public int JpegComponents { get; init; } = 1;

    /// <summary>With compression 7: the precision of the JPEG frames; by default the bits of the samples.</summary>
    public int? JpegPrecision { get; init; }

    /// <summary>With compression 7: how the strips and tiles are encoded.</summary>
    public LosslessJpegOptions? JpegOptions { get; init; }

    /// <summary>The bytes of the strips or tiles, replacing the packed samples (to test a damaged or a compressed image).</summary>
    public byte[][]? RawData { get; init; }

    public byte[] CfaPattern { get; init; } = [0, 1, 1, 2];

    public ushort[] CfaDimension { get; init; } = [2, 2];

    public byte[]? CfaPlaneColor { get; init; }

    public ushort[]? LinearizationTable { get; init; }

    /// <summary>Top, left, bottom and right.</summary>
    public uint[]? ActiveArea { get; init; }

    /// <summary>Horizontal then vertical origin of the default crop, as RATIONAL values.</summary>
    public (uint Numerator, uint Denominator)[]? DefaultCropOrigin { get; init; }

    /// <summary>Horizontal then vertical size of the default crop, as RATIONAL values.</summary>
    public (uint Numerator, uint Denominator)[]? DefaultCropSize { get; init; }

    public ushort[]? BlackLevelRepeat { get; init; }

    /// <summary>The BlackLevel tag as SHORT values (use <see cref="BlackLevelRationals"/> for RATIONAL ones).</summary>
    public ushort[]? BlackLevel { get; init; }

    public (uint Numerator, uint Denominator)[]? BlackLevelRationals { get; init; }

    public (int Numerator, int Denominator)[]? BlackLevelDeltaH { get; init; }

    public (int Numerator, int Denominator)[]? BlackLevelDeltaV { get; init; }

    public uint? WhiteLevel { get; init; }

    public (uint Numerator, uint Denominator)[]? AsShotNeutral { get; init; } = [(500, 1000), (1000, 1000), (625, 1000)];

    /// <summary>True to put the Exif tags in an Exif directory; false to put them in the first directory.</summary>
    public bool ExifDirectory { get; init; } = true;

    public string? CameraSerialNumber { get; init; }

    public string? BodySerialNumber { get; init; } = "SN-42";

    public ushort Iso { get; init; } = 400;

    public string LensModel { get; init; } = "Test lens";

    public (uint Numerator, uint Denominator) ExposureTime { get; init; } = (1, 250);

    public (uint Numerator, uint Denominator) FNumber { get; init; } = (28, 10);

    public (uint Numerator, uint Denominator) FocalLength { get; init; } = (350, 10);

    /// <summary>A JPEG preview stored in its own sub-directory; null for none.</summary>
    public byte[]? PreviewJpeg { get; init; } = [0xFF, 0xD8, 0xFF, 0xD9];

    /// <summary>A JPEG preview stored in the first directory (as most cameras do when the raw image is in a sub-directory); null for the uncompressed RGB thumbnail instead.</summary>
    public byte[]? MainPreviewJpeg { get; init; }

    /// <summary>True to list every sub-directory twice, and the first directory itself, in the SubIFDs tag.</summary>
    public bool DuplicateSubIfdOffsets { get; init; }

    /// <summary>Tags added to the directory of the raw image (to test a variant); may replace nothing that is already there.</summary>
    public Action<IfdBuilder>? ExtraRawTags { get; init; }

    /// <summary>Tags added to the first directory.</summary>
    public Action<IfdBuilder>? ExtraMainTags { get; init; }
}

/// <summary>Builds small DNG files for tests: a TIFF with a DNGVersion tag, a preview, a raw image in strips or tiles. No real photograph is in them.</summary>
internal static class SyntheticDng
{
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

    /// <summary>Packs the samples as a DNG stores them: strips (tile width = image width) or tiles, rows padded to a byte, the last tiles padded with zeros.</summary>
    public static byte[][] Pack(ushort[] samples, int width, int height, int bits, bool bigEndian, int tileWidth, int tileHeight, bool padLastRow = false)
    {
        int across = (width + tileWidth - 1) / tileWidth, down = (height + tileHeight - 1) / tileHeight;
        int rowBytes = ((tileWidth * bits) + 7) / 8;
        var tiles = new byte[across * down][];
        for (int t = 0; t < tiles.Length; t++)
        {
            int x0 = t % across * tileWidth, y0 = t / across * tileHeight;
            int rows = Math.Min(tileHeight, height - y0);
            byte[] data = new byte[rowBytes * (padLastRow ? tileHeight : rows)];
            for (int r = 0; r < rows; r++)
            {
                ushort[] row = new ushort[tileWidth];
                for (int c = 0; c < tileWidth && x0 + c < width; c++)
                {
                    row[c] = samples[((y0 + r) * width) + x0 + c];
                }

                PackRow(row, bits, bigEndian, data.AsSpan(r * rowBytes, rowBytes));
            }

            tiles[t] = data;
        }

        return tiles;
    }

    /// <summary>Encodes each strip or tile as a lossless JPEG stream; what lies outside the image in an edge tile is the largest sample, so that a decoder that does not crop shows.</summary>
    public static byte[][] EncodeJpeg(ushort[] samples, SyntheticDngOptions options, int tileWidth, int tileHeight)
    {
        int width = options.Width, height = options.Height;
        int across = (width + tileWidth - 1) / tileWidth, down = (height + tileHeight - 1) / tileHeight;
        var streams = new byte[across * down][];
        for (int t = 0; t < streams.Length; t++)
        {
            int x0 = t % across * tileWidth, y0 = t / across * tileHeight;
            int rows = options.Tiled ? tileHeight : Math.Min(tileHeight, height - y0);
            ushort[] tile = new ushort[tileWidth * rows];
            Array.Fill(tile, (ushort)((1 << options.Bits) - 1));
            for (int r = 0; r < rows && y0 + r < height; r++)
            {
                for (int c = 0; c < tileWidth && x0 + c < width; c++)
                {
                    tile[(r * tileWidth) + c] = samples[((y0 + r) * width) + x0 + c];
                }
            }

            streams[t] = LosslessJpegEncoder.Encode(tile, tileWidth / options.JpegComponents, rows, options.JpegComponents, options.JpegPrecision ?? options.Bits, options.JpegOptions);
        }

        return streams;
    }

    private static void PackRow(ushort[] row, int bits, bool bigEndian, Span<byte> destination)
    {
        switch (bits)
        {
            case 8:
                for (int i = 0; i < row.Length; i++)
                {
                    destination[i] = (byte)row[i];
                }

                break;
            case 16:
                for (int i = 0; i < row.Length; i++)
                {
                    if (bigEndian)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(destination[(i * 2)..], row[i]);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(destination[(i * 2)..], row[i]);
                    }
                }

                break;
            default:
                // Most significant bit first, whatever the byte order of the file.
                int position = 0;
                foreach (ushort sample in row)
                {
                    for (int b = bits - 1; b >= 0; b--, position++)
                    {
                        if ((sample >> b & 1) != 0)
                        {
                            destination[position >> 3] |= (byte)(0x80 >> (position & 7));
                        }
                    }
                }

                break;
        }
    }

    public static byte[] Build(SyntheticDngOptions? options = null)
    {
        options ??= new SyntheticDngOptions();
        bool big = options.BigEndian;
        int tileWidth = options.Tiled ? options.TileWidth : options.Width;
        int tileHeight = options.Tiled ? options.TileHeight : Math.Min(options.RowsPerStrip, options.Height);
        byte[][] data = options.RawData ?? (options.Compression == 7
            ? EncodeJpeg(options.Samples ?? DefaultSamples(options.Width, options.Height, options.Bits), options, tileWidth, tileHeight)
            : Pack(options.Samples ?? DefaultSamples(options.Width, options.Height, options.Bits), options.Width, options.Height, options.Bits, big, tileWidth, tileHeight, options.Tiled));
        byte[] thumbnail = new byte[8 * 6 * 3];

        uint mainIfdOffset = 0, exifIfd = 0, previewIfd = 0, rawIfd = 0, thumbnailOffset = 0, previewOffset = 0, mainPreviewOffset = 0;
        uint[] dataOffsets = new uint[data.Length];

        IfdBuilder exif = new(big);
        IfdBuilder main = new(big);
        IfdBuilder exifTarget = options.ExifDirectory ? exif : main;
        exifTarget
            .Rationals(33434, options.ExposureTime)
            .Rationals(33437, options.FNumber)
            .Shorts(34855, options.Iso)
            .Rationals(37386, options.FocalLength)
            .Text(36867, options.DateTime)
            .Text(42036, options.LensModel);
        if (options.BodySerialNumber is { } body)
        {
            exifTarget.Text(42033, body);
        }

        main.Bytes(50706, 1, 4, 0, 0).Text(305, options.Software).Text(306, options.DateTime);
        if (options.Make is { } make)
        {
            main.Text(271, make);
        }

        if (options.Model is { } model)
        {
            main.Text(272, model);
        }

        if (options.UniqueCameraModel is { } unique)
        {
            main.Text(50708, unique);
        }

        if (options.CameraSerialNumber is { } serial)
        {
            main.Text(50735, serial);
        }

        if (options.AsShotNeutral is { } neutral)
        {
            main.Rationals(50728, neutral);
        }

        if (options.ExifDirectory)
        {
            main.LazyLongs(34665, 1, () => [exifIfd]);
        }

        IfdBuilder raw = options.RawInMainDirectory ? main : new IfdBuilder(big);
        raw.Longs(254, 0)
            .Longs(256, (uint)options.Width)
            .Longs(257, (uint)options.Height)
            .Shorts(259, (ushort)options.Compression)
            .Shorts(262, (ushort)options.Photometric)
            .Shorts(277, (ushort)options.SamplesPerPixel);
        raw.Shorts(258, [.. Enumerable.Repeat((ushort)options.Bits, options.SamplesPerPixel)]);
        if (options.SampleFormat != 0)
        {
            raw.Shorts(339, [.. Enumerable.Repeat((ushort)options.SampleFormat, options.SamplesPerPixel)]);
        }

        if (options.Tiled)
        {
            raw.Longs(322, (uint)options.TileWidth)
                .Longs(323, (uint)options.TileHeight)
                .LazyLongs(324, data.Length, () => dataOffsets)
                .Longs(325, [.. data.Select(d => (uint)d.Length)]);
        }
        else
        {
            raw.Longs(278, (uint)tileHeight)
                .LazyLongs(273, data.Length, () => dataOffsets)
                .Longs(279, [.. data.Select(d => (uint)d.Length)]);
        }

        if (options.Photometric == SyntheticNef.CfaPhotometric)
        {
            raw.Shorts(33421, options.CfaDimension).Bytes(33422, options.CfaPattern);
        }

        if (options.CfaPlaneColor is { } planeColor)
        {
            raw.Bytes(50710, planeColor);
        }

        if (options.LinearizationTable is { } table)
        {
            raw.Shorts(50712, table);
        }

        if (options.ActiveArea is { } area)
        {
            raw.Longs(50829, area);
        }

        if (options.DefaultCropOrigin is { } origin)
        {
            raw.Rationals(50719, origin);
        }

        if (options.DefaultCropSize is { } size)
        {
            raw.Rationals(50720, size);
        }

        if (options.BlackLevelRepeat is { } repeat)
        {
            raw.Shorts(50713, repeat);
        }

        if (options.BlackLevel is { } black)
        {
            raw.Shorts(50714, black);
        }

        if (options.BlackLevelRationals is { } blackRationals)
        {
            raw.Rationals(50714, blackRationals);
        }

        if (options.BlackLevelDeltaH is { } deltaH)
        {
            raw.SignedRationals(50715, deltaH);
        }

        if (options.BlackLevelDeltaV is { } deltaV)
        {
            raw.SignedRationals(50716, deltaV);
        }

        if (options.WhiteLevel is { } white)
        {
            raw.Longs(50717, white);
        }

        options.ExtraRawTags?.Invoke(raw);
        options.ExtraMainTags?.Invoke(main);

        IfdBuilder? preview = null;
        if (options.PreviewJpeg is { } previewJpeg)
        {
            preview = JpegDirectory(big, previewJpeg.Length, () => previewOffset);
        }

        var subs = new List<(IfdBuilder Directory, Action<uint> Place)>();
        if (preview is not null)
        {
            subs.Add((preview, offset => previewIfd = offset));
        }

        if (!options.RawInMainDirectory)
        {
            subs.Add((raw, offset => rawIfd = offset));
        }

        if (options.MainPreviewJpeg is { } mainJpeg)
        {
            // The first directory is the JPEG preview itself, as it often is.
            JpegTags(main, mainJpeg.Length, () => mainPreviewOffset);
        }
        else if (!options.RawInMainDirectory)
        {
            main.Longs(254, 1)
                .Longs(256, 8)
                .Longs(257, 6)
                .Shorts(258, 8, 8, 8)
                .Shorts(259, 1)
                .Shorts(262, 2)
                .LazyLongs(273, 1, () => [thumbnailOffset])
                .Shorts(277, 3)
                .Longs(278, 6)
                .Longs(279, (uint)thumbnail.Length);
        }

        if (subs.Count > 0)
        {
            uint[] Offsets() => [.. subs.Select(s => s.Directory == preview ? previewIfd : rawIfd)];
            if (options.DuplicateSubIfdOffsets)
            {
                main.LazyLongs(330, (subs.Count * 2) + 1, () => [.. Offsets(), mainIfdOffset, .. Offsets()]);
            }
            else
            {
                main.LazyLongs(330, subs.Count, Offsets);
            }
        }

        long position = 8;
        long mainIfd = position;
        mainIfdOffset = (uint)mainIfd;
        position += main.Size;
        foreach ((IfdBuilder directory, Action<uint> place) in subs)
        {
            place((uint)position);
            position += directory.Size;
        }

        exifIfd = (uint)position;
        if (options.ExifDirectory)
        {
            position += exif.Size;
        }

        thumbnailOffset = (uint)position;
        position += thumbnail.Length;
        previewOffset = (uint)position;
        position += Even(options.PreviewJpeg?.Length ?? 0);
        mainPreviewOffset = (uint)position;
        position += Even(options.MainPreviewJpeg?.Length ?? 0);
        for (int i = 0; i < data.Length; i++)
        {
            dataOffsets[i] = (uint)position;
            position += Even(data[i].Length);
        }

        byte[] file = new byte[position];
        file[0] = file[1] = big ? (byte)'M' : (byte)'I';
        if (big)
        {
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(2), 42);
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), (uint)mainIfd);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)mainIfd);
        }

        main.Serialize(mainIfd).CopyTo(file, mainIfd);
        foreach ((IfdBuilder directory, _) in subs)
        {
            long at = directory == preview ? previewIfd : rawIfd;
            directory.Serialize(at).CopyTo(file, at);
        }

        if (options.ExifDirectory)
        {
            exif.Serialize(exifIfd).CopyTo(file, exifIfd);
        }

        thumbnail.CopyTo(file, thumbnailOffset);
        options.PreviewJpeg?.CopyTo(file, previewOffset);
        options.MainPreviewJpeg?.CopyTo(file, mainPreviewOffset);
        for (int i = 0; i < data.Length; i++)
        {
            data[i].CopyTo(file, dataOffsets[i]);
        }

        return file;
    }

    private static IfdBuilder JpegDirectory(bool bigEndian, int length, Func<uint> offset) => JpegTags(new IfdBuilder(bigEndian), length, offset);

    private static IfdBuilder JpegTags(IfdBuilder directory, int length, Func<uint> offset) => directory
        .Longs(254, 1)
        .Longs(256, 8)
        .Longs(257, 6)
        .Shorts(258, 8, 8, 8)
        .Shorts(259, 7)
        .Shorts(262, 6)
        .LazyLongs(273, 1, () => [offset()])
        .Shorts(277, 3)
        .Longs(278, 6)
        .Longs(279, (uint)length);

    private static long Even(long length) => (length + 1) & ~1L;
}
