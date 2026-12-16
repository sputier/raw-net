using static Eleris.RawNet.Internal.TiffValues;

namespace Eleris.RawNet.Internal;

/// <summary>How the raw data of a Sony ARW file is stored, as far as the library decodes it.</summary>
internal enum SonyArwKind
{
    /// <summary>A variant the library does not decode (see <see cref="SonyArwInfo.Reason"/>).</summary>
    Unsupported = 0,

    /// <summary>One strip of one byte per pixel: blocks of 16 pixels in 16 bytes, see <see cref="SonyArwBlockDecoder"/>.</summary>
    Blocks,

    /// <summary>Tiles of lossless JPEG streams of four components, see <see cref="SonyArwLosslessDecoder"/>.</summary>
    LosslessTiles,
}

/// <summary>What the directory of the raw image of an ARW file says about how its pixels are stored.</summary>
/// <param name="Kind">The way the data is stored.</param>
/// <param name="CompressionCode">The TIFF compression code of the raw image.</param>
/// <param name="ToneTable">For <see cref="SonyArwKind.Blocks"/>, the 2048 entries that map a decoded 11 bit value to a 14 bit sample; otherwise null.</param>
/// <param name="Reason">For <see cref="SonyArwKind.Unsupported"/>, a short name of the variant.</param>
internal sealed record SonyArwInfo(SonyArwKind Kind, int CompressionCode, ushort[]? ToneTable, string? Reason);

/// <summary>
/// Reads the structure of a Sony ARW file with the TIFF reader of the library. The facts it relies on, all checked on camera files:
/// <list type="bullet">
/// <item>An ARW is a TIFF file whose first directory has the Make "SONY". The raw image is the colour filter array image
/// (photometric 32803) of one of its sub-directories (tag 330); the first directory and the directories that follow it hold
/// JPEG previews, announced by the offset and length tags 513 and 514.</item>
/// <item>The directory of the raw image has the usual image tags, the colour filter array tags (33421 and 33422) and, in the
/// 0x7000 range, private tags of the maker. The DNG tags WhiteLevel (50717), DefaultCropOrigin (50719) and DefaultCropSize
/// (50720) are present on the bodies of the last years; the library reads them as the DNG specification defines them.</item>
/// <item>The tag 0x7010 holds four values (the knee points of the tone curve, see <see cref="SonyArwBlockDecoder"/>). The tag
/// 0x7310 holds four black levels and 0x7313 the as-shot white balance as four levels in the order red, green, green, blue,
/// where 1024 means a multiplier of 1; both are in the units of the decoded samples. Bodies that do not write them have the same
/// values in a private block that is scrambled: the library does not read it, so these values are null for such files.</item>
/// <item>Compression 32767 with one strip of exactly width times height bytes is the block format; the same code with another
/// size of strip is an older variant. Compression 7 with 512 by 512 tiles is lossless JPEG; compression 32766 is a lossy
/// format of the newest bodies.</item>
/// <item>The first directory of the oldest bodies describes the raw image itself and has no sub-directory with an image.</item>
/// </list>
/// </summary>
internal static class SonyArwStructureReader
{
    private const ushort MakeTag = 271, ModelTag = 272, SoftwareTag = 305, DateTimeTag = 306, SubIfdsTag = 330, ExifTag = 34665;
    private const ushort WidthTag = 256, HeightTag = 257, BitsTag = 258, CompressionTag = 259, PhotometricTag = 262, StripOffsetsTag = 273, StripByteCountsTag = 279;
    private const ushort TileWidthTag = 322, TileLengthTag = 323, TileOffsetsTag = 324, TileByteCountsTag = 325;
    private const ushort CfaDimensionTag = 33421, CfaPatternTag = 33422;
    private const ushort ExposureTimeTag = 33434, FNumberTag = 33437, IsoTag = 34855, DateTimeOriginalTag = 36867, OffsetTimeTag = 36880, OffsetTimeOriginalTag = 36881;
    private const ushort FocalLengthTag = 37386, BodySerialTag = 42033, LensModelTag = 42036;
    private const ushort JpegOffsetTag = 513, JpegLengthTag = 514;
    private const ushort ToneCurveTag = 0x7010, BlackLevelTag = 0x7310, WhiteBalanceTag = 0x7313;
    private const ushort WhiteLevelTag = 50717, DefaultCropOriginTag = 50719, DefaultCropSizeTag = 50720;
    private const int MaxPreviewBytes = 64 * 1024 * 1024;
    private const double MaxWhiteBalanceMultiplier = 64;
    private const double WhiteBalanceUnit = 1024;
    private const int CfaPhotometric = 32803;
    private const int MaxSubDirectories = 64;
    private const int MaxChainedDirectories = 8;
    private const int MaxStrips = 65536;
    private const int MaxDimension = 1 << 20;
    private const int BlockKneeCount = 4;

    /// <summary>The Sony compression code of the block format (and of the older variants).</summary>
    internal const int SonyCompression = 32767;

    /// <summary>True when the first directory says the camera is a Sony.</summary>
    public static bool IsSony(TiffReader reader, Ifd main) =>
        Text(reader, main, MakeTag) is { } make && make.Contains("SONY", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the structure of a file whose header and first directory are already read.</summary>
    public static RawStructure Read(ByteSource source, TiffReader reader, Ifd main)
    {
        string make = Text(reader, main, MakeTag) ?? throw new UnsupportedFormatException("The TIFF file does not say which camera made it, so it is not a camera raw file.");
        string model = Text(reader, main, ModelTag) ?? string.Empty;

        // The directories: the first one, its sub-directories, and the chain that follows it. One that cannot be read is left out.
        var directories = new List<Ifd> { main };
        bool damaged = false;
        if (main.TryGet(SubIfdsTag, out IfdEntry subEntry))
        {
            int count = (int)Math.Min(subEntry.Count, MaxSubDirectories);
            for (int i = 0; i < count && reader.TryReadInteger(subEntry, i, out long offset); i++)
            {
                damaged |= !TryAddDirectory(reader, offset, directories);
            }
        }

        ReadChain(source, reader, directories);

        var previews = new List<ByteRange>();
        foreach (Ifd directory in directories)
        {
            TryAddPreview(reader, directory, source.Length, previews);
        }

        // The raw image is the largest colour filter array image of the directories (the first one aside: it holds a preview).
        Ifd? raw = null;
        long bestArea = 0;
        for (int i = 1; i < directories.Count; i++)
        {
            Ifd candidate = directories[i];
            if (Integer(reader, candidate, PhotometricTag) == CfaPhotometric
                && Integer(reader, candidate, WidthTag) is > 0 and <= MaxDimension and long w
                && Integer(reader, candidate, HeightTag) is > 0 and <= MaxDimension and long h
                && w * h > bestArea)
            {
                raw = candidate;
                bestArea = w * h;
            }
        }

        if (raw is null)
        {
            if (Integer(reader, main, CompressionTag) is 6 && main.TryGet(WidthTag, out _) && !directories.Skip(1).Any())
            {
                throw new UnsupportedFormatException("The raw image of this ARW file is described by its first directory, as the oldest Sony bodies do; this variant is not read.");
            }

            throw damaged
                ? new CorruptRawFileException("The sub-directories that should hold the raw image are damaged")
                : new UnsupportedFormatException("The file holds no raw image of a kind the library reads (no colour filter array image in its sub-directories).");
        }

        long width = Integer(reader, raw, WidthTag) ?? 0, height = Integer(reader, raw, HeightTag) ?? 0;
        long bits = Integer(reader, raw, BitsTag) ?? throw new CorruptRawFileException("The raw image does not say how many bits its samples have");
        if (bits is < 1 or > 32)
        {
            throw new CorruptRawFileException("The raw image has an impossible sample size");
        }

        long compression = Integer(reader, raw, CompressionTag) ?? 1;
        if (compression is < 0 or > ushort.MaxValue)
        {
            throw new CorruptRawFileException("The raw image has an impossible compression code");
        }

        CfaPattern pattern = ReadPattern(reader, raw);
        (ByteRange[] strips, RawDataLayout layout) = ReadData(reader, raw, source.Length, (int)width, (int)height);
        SonyArwInfo info = Classify(reader, raw, (int)compression, (int)width, (int)height, strips, layout);
        int storedBits = (int)bits;
        int decodedBits = info.Kind == SonyArwKind.Blocks ? SonyArwBlockDecoder.OutputBits : storedBits;

        Ifd? exif = null;
        if (main.TryGet(ExifTag, out IfdEntry exifEntry) && reader.TryReadInteger(exifEntry, 0, out long exifOffset))
        {
            try
            {
                exif = reader.ReadIfd(exifOffset);
            }
            catch (CorruptRawFileException)
            {
                // The Exif directory is optional: its values are lost, not the file.
            }
        }

        // The clock offset must be the one of the date that is reported: OffsetTimeOriginal goes with DateTimeOriginal, OffsetTime with DateTime.
        string? dateText = Text(reader, exif, DateTimeOriginalTag);
        string? offsetText = dateText is null ? null : Text(reader, exif, OffsetTimeOriginalTag);
        if (dateText is null)
        {
            dateText = Text(reader, main, DateTimeTag);
            offsetText = Text(reader, exif, OffsetTimeTag);
        }

        // The levels are in the units of the decoded samples: a white level that does not fit them says the file counts in other units, so the black level is not trusted either; a black level must be below the white level.
        int? white = ReadWhiteLevel(reader, raw, decodedBits);
        bool unitsMismatch = Integer(reader, raw, WhiteLevelTag) is > 0 and long declared && white is null && declared >= (1L << decodedBits);
        RawBlackLevel? black = unitsMismatch ? null : ReadBlackLevel(reader, raw, decodedBits);
        if (black is { } bl && white is { } wl && Math.Max(Math.Max(bl.TopLeft, bl.TopRight), Math.Max(bl.BottomLeft, bl.BottomRight)) >= wl)
        {
            black = null;
        }

        var metadata = new RawMetadata
        {
            MediaType = RawMediaTypes.SonyArw,
            Make = make,
            Model = model,
            SerialNumber = Text(reader, exif, BodySerialTag),
            Software = Text(reader, main, SoftwareTag),
            LensModel = Text(reader, exif, LensModelTag),
            FocalLengthMillimetres = Rational(reader, exif, FocalLengthTag),
            FNumber = Rational(reader, exif, FNumberTag),
            ExposureTimeSeconds = Rational(reader, exif, ExposureTimeTag),
            // 65535 is what some modes write for "not known, see another tag".
            Iso = exif is not null && exif.TryGet(IsoTag, out IfdEntry isoEntry) && reader.TryReadInteger(isoEntry, 0, out long iso) && iso is > 0 and <= int.MaxValue and not 65535 ? (int)iso : null,
            CaptureDateTime = ParseDateTime(dateText),
            CaptureUtcOffset = ParseOffset(offsetText),
            ImageWidth = (int)width,
            ImageHeight = (int)height,
            ActiveArea = ReadActiveArea(reader, raw, (int)width, (int)height),
            WhiteBalance = pattern == CfaPattern.Rggb ? ReadWhiteBalance(reader, raw) : null,
            BlackLevel = pattern == CfaPattern.Rggb ? black : null,
            WhiteLevel = white,
            CfaPattern = pattern,
            BitsPerSample = decodedBits,
            Compression = Enum.IsDefined<RawCompression>((RawCompression)compression) ? (RawCompression)compression : RawCompression.Unknown,
            CompressionCode = (int)compression,
        };

        return new RawStructure(metadata, strips, LargestFirst(previews))
        {
            Layout = layout,
            StoredBitsPerSample = storedBits,
            LittleEndian = reader.LittleEndian,
            SonyArw = info,
        };
    }

    private static bool TryAddDirectory(TiffReader reader, long offset, List<Ifd> directories)
    {
        try
        {
            directories.Add(reader.ReadIfd(offset));
            return true;
        }
        catch (CorruptRawFileException)
        {
            return false;
        }
    }

    // The directories after the first one are chained: the link to the next one follows the entries of each directory.
    private static void ReadChain(ByteSource source, TiffReader reader, List<Ifd> directories)
    {
        // The first directory is where the header points; each link is read after the entries of the directory it ends.
        Span<byte> scratch = stackalloc byte[8];
        source.ReadExactly(reader.Origin, scratch);
        long position = reader.Origin + reader.ReadUInt32(scratch[4..]);
        for (int i = 0; i < MaxChainedDirectories; i++)
        {
            if (position < 0 || position > source.Length - 2)
            {
                return;
            }

            source.ReadExactly(position, scratch[..2]);
            long next = position + 2 + (reader.ReadUInt16(scratch) * 12L);
            if (next > source.Length - 4)
            {
                return;
            }

            source.ReadExactly(next, scratch[..4]);
            long offset = reader.ReadUInt32(scratch);
            if (offset == 0 || reader.Origin + offset == position)
            {
                return;
            }

            position = reader.Origin + offset;
            if (!TryAddDirectory(reader, position, directories))
            {
                return;
            }
        }
    }

    private static SonyArwInfo Classify(TiffReader reader, Ifd raw, int compression, int width, int height, ByteRange[] strips, RawDataLayout layout)
    {
        if (compression == SonyCompression)
        {
            if (strips.Length == 1 && !layout.Tiled && strips[0].Length == (long)width * height && width % SonyArwBlockDecoder.GroupWidth == 0)
            {
                ushort[]? table = ReadToneTable(reader, raw);
                return table is null
                    ? new SonyArwInfo(SonyArwKind.Unsupported, compression, null, "Sony ARW, tone curve not understood")
                    : new SonyArwInfo(SonyArwKind.Blocks, compression, table, null);
            }

            return new SonyArwInfo(SonyArwKind.Unsupported, compression, null, "Sony ARW, older variant of variable length");
        }

        if (compression == 7 && layout.Tiled)
        {
            return new SonyArwInfo(SonyArwKind.LosslessTiles, compression, null, null);
        }

        return new SonyArwInfo(SonyArwKind.Unsupported, compression, null, compression == 32766 ? "Sony ARW, lossy compression" : "Sony ARW, variant not decoded");
    }

    // The tone curve of the block format, from the four knee points of the tag 0x7010; null when the tag is missing or does not describe a curve.
    private static ushort[]? ReadToneTable(TiffReader reader, Ifd raw)
    {
        if (!raw.TryGet(ToneCurveTag, out IfdEntry entry) || entry.Count != BlockKneeCount)
        {
            return null;
        }

        Span<int> knees = stackalloc int[BlockKneeCount];
        for (int i = 0; i < knees.Length; i++)
        {
            if (!reader.TryReadInteger(entry, i, out long value) || value is < 0 or > ushort.MaxValue)
            {
                return null;
            }

            knees[i] = (int)value;
        }

        return SonyArwBlockDecoder.BuildToneTable(knees);
    }

    // A preview is a JPEG stream whose position and length a directory gives; offsets count from the start of the file. One that does not fit in the file is left out.
    private static void TryAddPreview(TiffReader reader, Ifd directory, long fileLength, List<ByteRange> previews)
    {
        if (directory.TryGet(JpegOffsetTag, out IfdEntry offsetEntry)
            && directory.TryGet(JpegLengthTag, out IfdEntry lengthEntry)
            && reader.TryReadInteger(offsetEntry, 0, out long offset)
            && reader.TryReadInteger(lengthEntry, 0, out long length)
            && offset >= 0
            && length is >= 2 and <= MaxPreviewBytes
            && reader.Origin + offset <= fileLength - length)
        {
            previews.Add(new ByteRange(reader.Origin + offset, length));
        }
    }

    private static CfaPattern ReadPattern(TiffReader reader, Ifd raw)
    {
        if (!raw.TryGet(CfaDimensionTag, out IfdEntry dimension)
            || !reader.TryReadInteger(dimension, 0, out long columns)
            || !reader.TryReadInteger(dimension, 1, out long rows)
            || columns != 2
            || rows != 2
            || !raw.TryGet(CfaPatternTag, out IfdEntry pattern)
            || pattern.Count != 4)
        {
            return CfaPattern.Unknown;
        }

        Span<byte> colours = stackalloc byte[4];
        if (!reader.TryReadBytes(pattern, colours))
        {
            return CfaPattern.Unknown;
        }

        // The colours are 0 red, 1 green, 2 blue.
        return NamedPattern(colours[0], colours[1], colours[2], colours[3]);
    }

    // The strips (one range per strip) or the tiles (row by row of tiles) of the raw image, and how they are cut.
    private static (ByteRange[] Ranges, RawDataLayout Layout) ReadData(TiffReader reader, Ifd raw, long fileLength, int width, int height)
    {
        bool tiled = raw.TryGet(TileOffsetsTag, out _);
        if (!raw.TryGet(tiled ? TileOffsetsTag : StripOffsetsTag, out IfdEntry offsets) || !raw.TryGet(tiled ? TileByteCountsTag : StripByteCountsTag, out IfdEntry counts))
        {
            throw new CorruptRawFileException("The raw image does not say where its data is");
        }

        if (offsets.Count == 0 || offsets.Count > MaxStrips || offsets.Count != counts.Count)
        {
            throw new CorruptRawFileException("The raw image has an impossible number of strips or tiles");
        }

        var ranges = new ByteRange[offsets.Count];
        for (int i = 0; i < ranges.Length; i++)
        {
            if (!reader.TryReadInteger(offsets, i, out long offset) || !reader.TryReadInteger(counts, i, out long length))
            {
                throw new CorruptRawFileException("The strips or tiles of the raw image cannot be read");
            }

            if (offset < 0 || length < 0 || offset > fileLength || length > fileLength - offset)
            {
                throw new CorruptRawFileException("The raw data extends beyond the end of the file (the file is truncated)", offset);
            }

            ranges[i] = new ByteRange(offset, length);
        }

        if (!tiled)
        {
            return (ranges, new RawDataLayout(false, width, height));
        }

        long tileWidth = Integer(reader, raw, TileWidthTag) ?? 0, tileHeight = Integer(reader, raw, TileLengthTag) ?? 0;
        if (tileWidth is <= 0 or > MaxDimension || tileHeight is <= 0 or > MaxDimension)
        {
            throw new CorruptRawFileException("The tiles of the raw image have an impossible size");
        }

        return (ranges, new RawDataLayout(true, (int)tileWidth, (int)tileHeight));

    }

    // The crop the file recommends (DefaultCropOrigin and DefaultCropSize, in whole pixels of the raw image) when it fits; else the whole image.
    private static RawRectangle ReadActiveArea(TiffReader reader, Ifd raw, int width, int height)
    {
        var whole = new RawRectangle(0, 0, width, height);
        if (!raw.TryGet(DefaultCropOriginTag, out IfdEntry origin) || origin.Count != 2
            || !raw.TryGet(DefaultCropSizeTag, out IfdEntry size) || size.Count != 2
            || !reader.TryReadNumber(origin, 0, out double x) || !reader.TryReadNumber(origin, 1, out double y)
            || !reader.TryReadNumber(size, 0, out double w) || !reader.TryReadNumber(size, 1, out double h))
        {
            return whole;
        }

        // Whole pixels, from an even corner so that the colour pattern keeps its phase in the crop.
        bool integral = x == Math.Floor(x) && y == Math.Floor(y) && w == Math.Floor(w) && h == Math.Floor(h) && x % 2 == 0 && y % 2 == 0;
        bool fits = integral && x >= 0 && y >= 0 && w > 0 && h > 0 && x + w <= width && y + h <= height;
        return fits ? new RawRectangle((int)x, (int)y, (int)w, (int)h) : whole;
    }

    // Four levels in the order red, green, green, blue, 1024 for a multiplier of 1; a value outside 1/64 to 64 makes the record unusable.
    private static RawWhiteBalance? ReadWhiteBalance(TiffReader reader, Ifd raw)
    {
        if (!raw.TryGet(WhiteBalanceTag, out IfdEntry entry) || entry.Count != 4)
        {
            return null;
        }

        Span<double> v = stackalloc double[4];
        for (int i = 0; i < 4; i++)
        {
            if (!reader.TryReadNumber(entry, i, out v[i]))
            {
                return null;
            }

            v[i] /= WhiteBalanceUnit;
            if (!(v[i] >= 1 / MaxWhiteBalanceMultiplier && v[i] <= MaxWhiteBalanceMultiplier))
            {
                return null;
            }
        }

        return new RawWhiteBalance(v[0], v[1], v[2], v[3], RawWhiteBalanceSource.SonyRawLevels);
    }

    // Four values, one per photosite of the pattern, in the units of the decoded samples; none when the record is missing or does not fit the samples.
    private static RawBlackLevel? ReadBlackLevel(TiffReader reader, Ifd raw, int bits)
    {
        if (!raw.TryGet(BlackLevelTag, out IfdEntry entry) || entry.Count != 4)
        {
            return null;
        }

        Span<int> v = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            if (!reader.TryReadInteger(entry, i, out long value) || value < 0 || value >= (1L << bits))
            {
                return null;
            }

            v[i] = (int)value;
        }

        return new RawBlackLevel(v[0], v[1], v[2], v[3]);
    }

    private static int? ReadWhiteLevel(TiffReader reader, Ifd raw, int bits)
    {
        long? value = Integer(reader, raw, WhiteLevelTag);
        return value is > 0 && value < (1L << bits) ? (int)value : null;
    }
}
