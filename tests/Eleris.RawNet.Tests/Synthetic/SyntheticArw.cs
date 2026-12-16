using System.Buffers.Binary;

namespace Eleris.RawNet.Tests.Synthetic;

/// <summary>How the raw data of a synthetic ARW file is stored.</summary>
internal enum SyntheticArwFormat
{
    /// <summary>Compression 32767, one strip of one byte per pixel.</summary>
    Blocks,

    /// <summary>Compression 7, tiles of lossless JPEG streams of four components.</summary>
    LosslessTiles,
}

/// <summary>What a synthetic ARW file holds. The defaults describe a tiny block-format file of 64 by 8 pixels.</summary>
internal sealed record SyntheticArwOptions
{
    public string Make { get; init; } = "SONY";

    public string Model { get; init; } = "ILCE-TEST";

    public SyntheticArwFormat Format { get; init; } = SyntheticArwFormat.Blocks;

    public int Width { get; init; } = 64;

    public int Height { get; init; } = 8;

    /// <summary>The compression code of the raw image; 0 for the one of the format.</summary>
    public int Compression { get; init; }

    /// <summary>The Bits tag; 0 for 12 in the block format (as many bodies say although the decoded samples are 14 bit ones) and the precision for lossless tiles.</summary>
    public int Bits { get; init; }

    /// <summary>The photometric interpretation of the raw image.</summary>
    public int Photometric { get; init; } = SyntheticNef.CfaPhotometric;

    /// <summary>The 11 bit values the blocks hold, row after row (blocks), or the samples (lossless); null for a default pattern.</summary>
    public ushort[]? Values { get; init; }

    /// <summary>The four knee points of the tone curve (tag 0x7010); null leaves the tag out.</summary>
    public ushort[]? Knees { get; init; } = [8000, 10400, 12900, 14100];

    public ushort[]? BlackLevel { get; init; } = [512, 512, 512, 512];

    public ushort[]? WhiteBalance { get; init; } = [2380, 1024, 1024, 1920];

    public ushort? WhiteLevel { get; init; } = 16383;

    public uint[]? CropOrigin { get; init; }

    public uint[]? CropSize { get; init; }

    public ushort Iso { get; init; } = 400;

    public byte[] CfaPattern { get; init; } = [0, 1, 1, 2];

    public int TileWidth { get; init; } = 16;

    public int TileHeight { get; init; } = 16;

    public int Precision { get; init; } = 14;

    /// <summary>The bytes of the strip or of the tiles, replacing the encoded values.</summary>
    public byte[][]? RawData { get; init; }

    /// <summary>The preview of the first directory, then the one of the directory that follows it; null for none.</summary>
    public byte[]? Preview0 { get; init; } = [0xFF, 0xD8, 0xFF, 0xD9];

    public byte[]? Preview1 { get; init; } = [0xFF, 0xD8, 0xFF, 0xE0, 0, 2, 0xFF, 0xD9];

    /// <summary>True to put the raw image description in the first directory instead of a sub-directory (the oldest bodies).</summary>
    public bool RawInMainDirectory { get; init; }

    public Action<IfdBuilder>? ExtraRawTags { get; init; }
}

/// <summary>Builds small ARW files for tests: a TIFF with the Sony tags the library reads, a raw image in blocks or in lossless tiles. No real photograph is in them.</summary>
internal static class SyntheticArw
{
    /// <summary>A pattern of 11 bit values whose blocks are smooth enough to be coded without loss (range under 128 in every block).</summary>
    public static ushort[] SmoothValues(int width, int height)
    {
        ushort[] values = new ushort[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                values[(y * width) + x] = (ushort)(100 + (y * 7) + ((x * 3) % 90) + ((x & 1) * 5));
            }
        }

        return values;
    }

    /// <summary>Builds a file; <paramref name="expected"/> receives the 11 bit values (blocks) or the samples (lossless) the decoder must give before any tone curve.</summary>
    public static byte[] Build(SyntheticArwOptions options, out ushort[] expected)
    {
        int width = options.Width, height = options.Height;
        bool blocks = options.Format == SyntheticArwFormat.Blocks;
        ushort[] values = options.Values ?? (blocks ? SmoothValues(width, height) : SyntheticDng.DefaultSamples(width, height, options.Precision));
        byte[][] data;
        if (options.RawData is { } rawData)
        {
            expected = values;
            data = rawData;
        }
        else if (blocks)
        {
            data = [SonyBlockEncoder.Encode(values, width, height, out expected)];
        }
        else
        {
            expected = values;
            data = EncodeTiles(values, options);
        }

        int compression = options.Compression != 0 ? options.Compression : (blocks ? 32767 : 7);

        uint rawIfd = 0, exifIfd = 0, nextIfd = 0, preview0 = 0, preview1 = 0;
        uint[] dataOffsets = new uint[data.Length];
        var exif = new IfdBuilder();
        exif.Rationals(33434, (1, 250)).Rationals(33437, (28, 10)).Shorts(34855, options.Iso).Rationals(37386, (350, 10)).Text(36867, "2026:03:04 05:06:07").Text(36881, "+01:00").Text(42036, "Test lens").Text(42033, "SN-7");

        var main = new IfdBuilder();
        main.Text(271, options.Make).Text(272, options.Model).Text(305, "ILCE-TEST v1.00").Text(306, "2026:03:04 05:06:07");
        if (!options.RawInMainDirectory)
        {
            main.Longs(254, 1).Shorts(259, 6);
        }

        main.LazyLongs(34665, 1, () => [exifIfd]);
        if (options.Preview0 is { } p0)
        {
            main.LazyLongs(513, 1, () => [preview0]).Longs(514, (uint)p0.Length);
        }

        IfdBuilder raw = options.RawInMainDirectory ? main : new IfdBuilder();
        raw.Longs(256, (uint)width).Longs(257, (uint)height).Shorts(258, (ushort)(options.Bits != 0 ? options.Bits : blocks ? 12 : options.Precision)).Shorts(259, (ushort)compression).Shorts(262, (ushort)options.Photometric).Shorts(277, 1);
        if (options.Format == SyntheticArwFormat.LosslessTiles)
        {
            raw.Shorts(322, (ushort)options.TileWidth).Shorts(323, (ushort)options.TileHeight)
                .LazyLongs(324, data.Length, () => dataOffsets)
                .Longs(325, [.. data.Select(d => (uint)d.Length)]);
        }
        else
        {
            raw.Shorts(278, (ushort)height).LazyLongs(273, data.Length, () => dataOffsets).Longs(279, [.. data.Select(d => (uint)d.Length)]);
        }

        raw.Shorts(33421, 2, 2).Bytes(33422, options.CfaPattern);
        if (options.Knees is { } knees)
        {
            raw.Shorts(0x7010, knees);
        }

        if (options.BlackLevel is { } black)
        {
            raw.Shorts(0x7310, black);
        }

        if (options.WhiteBalance is { } balance)
        {
            raw.Shorts(0x7313, balance);
        }

        if (options.WhiteLevel is { } white)
        {
            raw.Shorts(50717, white);
        }

        if (options.CropOrigin is { } origin)
        {
            raw.Longs(50719, origin);
        }

        if (options.CropSize is { } size)
        {
            raw.Longs(50720, size);
        }

        options.ExtraRawTags?.Invoke(raw);

        IfdBuilder? next = null;
        if (options.Preview1 is { } p1)
        {
            next = new IfdBuilder();
            next.Longs(254, 1).Shorts(259, 7).LazyLongs(513, 1, () => [preview1]).Longs(514, (uint)p1.Length);
        }

        if (!options.RawInMainDirectory)
        {
            main.LazyLongs(330, 1, () => [rawIfd]);
        }

        long position = 8;
        long mainIfd = position;
        position += main.Size;
        if (!options.RawInMainDirectory)
        {
            rawIfd = (uint)position;
            position += raw.Size;
        }

        exifIfd = (uint)position;
        position += exif.Size;
        if (next is not null)
        {
            nextIfd = (uint)position;
            position += next.Size;
        }

        preview0 = (uint)position;
        position += Even(options.Preview0?.Length ?? 0);
        preview1 = (uint)position;
        position += Even(options.Preview1?.Length ?? 0);
        for (int i = 0; i < data.Length; i++)
        {
            dataOffsets[i] = (uint)position;
            position += Even(data[i].Length);
        }

        byte[] file = new byte[position];
        file[0] = file[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)mainIfd);
        main.Serialize(mainIfd).CopyTo(file, mainIfd);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)(mainIfd + main.LinkOffset)), nextIfd);
        if (!options.RawInMainDirectory)
        {
            raw.Serialize(rawIfd).CopyTo(file, rawIfd);
        }

        exif.Serialize(exifIfd).CopyTo(file, exifIfd);
        next?.Serialize(nextIfd).CopyTo(file, nextIfd);
        options.Preview0?.CopyTo(file, preview0);
        options.Preview1?.CopyTo(file, preview1);
        for (int i = 0; i < data.Length; i++)
        {
            data[i].CopyTo(file, dataOffsets[i]);
        }

        return file;
    }

    public static byte[] Build(SyntheticArwOptions options) => Build(options, out _);

    /// <summary>The expected samples after the tone curve of the block format (what the library returns).</summary>
    public static ushort[] ToneMapped(ushort[] values, ushort[] knees) => [.. values.Select(v => SonyTone.Map(knees, v))];

    private static byte[][] EncodeTiles(ushort[] samples, SyntheticArwOptions options)
    {
        int width = options.Width, height = options.Height, tw = options.TileWidth, th = options.TileHeight;
        int across = (width + tw - 1) / tw, down = (height + th - 1) / th;
        var tiles = new byte[across * down][];
        for (int t = 0; t < tiles.Length; t++)
        {
            int x0 = t % across * tw, y0 = t / across * th;
            int fw = tw / 2, fh = th / 2;
            ushort[] frame = new ushort[fw * fh * 4];
            for (int r = 0; r < fh; r++)
            {
                for (int c = 0; c < fw; c++)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int x = x0 + (2 * c) + (k & 1), y = y0 + (2 * r) + (k >> 1);
                        frame[(((r * fw) + c) * 4) + k] = x < width && y < height ? samples[(y * width) + x] : (ushort)0;
                    }
                }
            }

            tiles[t] = LosslessJpegEncoder.Encode(frame, fw, fh, 4, options.Precision);
        }

        return tiles;
    }

    private static long Even(long length) => (length + 1) & ~1L;
}

/// <summary>The tone curve of the block format, written from its description as a plain table (independent of the library).</summary>
internal static class SonyTone
{
    public static ushort Map(ushort[] knees, int value)
    {
        int[] limit = [0, (knees[0] >> 2) & 0xFFF, (knees[1] >> 2) & 0xFFF, (knees[2] >> 2) & 0xFFF, (knees[3] >> 2) & 0xFFF, 4095];
        int curve = 0;
        for (int index = 1; index <= value * 2; index++)
        {
            int segment = 0;
            while (segment < 4 && index > limit[segment + 1])
            {
                segment++;
            }

            curve += 1 << segment;
        }

        return (ushort)Math.Min(curve, 16383);
    }
}

/// <summary>Encodes 11 bit values in the block format (for tests). The coding is lossy when a block spans 128 or more levels: the expected values are what a decoder must give.</summary>
internal static class SonyBlockEncoder
{
    public static byte[] Encode(ushort[] values, int width, int height, out ushort[] expected)
    {
        if (width % 32 != 0)
        {
            throw new ArgumentException("The width must be a multiple of 32.", nameof(width));
        }

        byte[] data = new byte[width * height];
        expected = new ushort[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int block = 0; block < width / 16; block++)
            {
                int first = (y * width) + ((block >> 1) * 32) + (block & 1);
                int[] v = new int[16];
                for (int i = 0; i < 16; i++)
                {
                    v[i] = values[first + (2 * i)];
                }

                byte[] bytes = EncodeBlock(v, out int[] decoded);
                bytes.CopyTo(data, (y * width) + (block * 16));
                for (int i = 0; i < 16; i++)
                {
                    expected[first + (2 * i)] = (ushort)decoded[i];
                }
            }
        }

        return data;
    }

    private static byte[] EncodeBlock(int[] v, out int[] decoded)
    {
        int max = v.Max(), min = v.Min();
        int maxIndex = Array.IndexOf(v, max);
        int minIndex = max == min ? (maxIndex == 0 ? 1 : 0) : Array.IndexOf(v, min);
        int shift = 0;
        while (shift < 4 && (0x80 << shift) <= max - min)
        {
            shift++;
        }

        byte[] bytes = new byte[16];
        void Put(int bit, int count, int value)
        {
            for (int b = 0; b < count; b++)
            {
                if ((value >> b & 1) != 0)
                {
                    bytes[(bit + b) >> 3] |= (byte)(1 << ((bit + b) & 7));
                }
            }
        }

        Put(0, 11, max);
        Put(11, 11, min);
        Put(22, 4, maxIndex);
        Put(26, 4, minIndex);
        decoded = new int[16];
        int position = 30;
        for (int i = 0; i < 16; i++)
        {
            if (i == maxIndex)
            {
                decoded[i] = max;
            }
            else if (i == minIndex)
            {
                decoded[i] = min;
            }
            else
            {
                int delta = Math.Min((v[i] - min) >> shift, 127);
                Put(position, 7, delta);
                position += 7;
                decoded[i] = Math.Min(min + (delta << shift), 0x7FF);
            }
        }

        return bytes;
    }
}
