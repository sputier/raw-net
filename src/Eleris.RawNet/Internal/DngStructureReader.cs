using System.Buffers;
using System.Numerics;
using static Eleris.RawNet.Internal.TiffValues;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Reads the structure of an Adobe DNG file (a TIFF file with a DNGVersion tag) from the public DNG specification: the raw image
/// is the directory (the first one or one of its sub-directories) whose NewSubFileType is 0; the previews are the JPEG
/// directories whose NewSubFileType is 1. Everything that is counted in the file (strips, tiles, table entries) is checked
/// against the size of the file before it is read.
/// </summary>
internal static class DngStructureReader
{
    private const ushort NewSubFileTypeTag = 254, WidthTag = 256, HeightTag = 257, BitsTag = 258, CompressionTag = 259, PhotometricTag = 262;
    private const ushort MakeTag = 271, ModelTag = 272, StripOffsetsTag = 273, SamplesPerPixelTag = 277, RowsPerStripTag = 278, StripByteCountsTag = 279, SoftwareTag = 305, DateTimeTag = 306;
    private const ushort TileWidthTag = 322, TileHeightTag = 323, TileOffsetsTag = 324, TileByteCountsTag = 325, SubIfdsTag = 330, SampleFormatTag = 339, ExifTag = 34665;
    private const ushort CfaLayoutTag = 50711;
    private const ushort CfaDimensionTag = 33421, CfaPatternTag = 33422;
    private const ushort ExposureTimeTag = 33434, FNumberTag = 33437, IsoTag = 34855, DateTimeOriginalTag = 36867, OffsetTimeTag = 36880, OffsetTimeOriginalTag = 36881;
    private const ushort FocalLengthTag = 37386, BodySerialTag = 42033, LensModelTag = 42036;
    private const ushort UniqueCameraModelTag = 50708, CfaPlaneColorTag = 50710, LinearizationTableTag = 50712, BlackLevelRepeatDimTag = 50713, BlackLevelTag = 50714;
    private const ushort BlackLevelDeltaHTag = 50715, BlackLevelDeltaVTag = 50716, WhiteLevelTag = 50717, DefaultCropOriginTag = 50719, DefaultCropSizeTag = 50720;
    private const ushort AsShotNeutralTag = 50728, CameraSerialNumberTag = 50735, ActiveAreaTag = 50829;

    private const int CfaPhotometric = 32803, LinearRawPhotometric = 34892;
    private const int MaxSubDirectories = 64;
    private const int MaxDataRanges = 1 << 20;
    private const int MaxDimension = 1 << 20;
    private const int RangeChunk = 8192;
    private const int MaxLinearizationEntries = 1 << 16;
    private const int MaxPreviewBytes = 64 * 1024 * 1024;
    private const double MaxWhiteBalanceMultiplier = 64;
    private const int MaxBlackLevel = ushort.MaxValue;

    public static RawStructure Read(ByteSource source, TiffReader reader, Ifd main, long mainOffset)
    {
        string? make = Text(reader, main, MakeTag);
        string? model = Text(reader, main, ModelTag) ?? Text(reader, main, UniqueCameraModelTag);

        // The raw image is in the first directory or in one of its sub-directories. A sub-directory that cannot be read is
        // skipped: another one may hold the image.
        var directories = new List<Ifd> { main };
        var seen = new HashSet<long> { mainOffset };
        bool damaged = false;
        if (main.TryGet(SubIfdsTag, out IfdEntry subEntry))
        {
            int count = (int)Math.Min(subEntry.Count, MaxSubDirectories);
            for (int i = 0; i < count && reader.TryReadInteger(subEntry, i, out long offset); i++)
            {
                // A directory listed twice, or one that is the first directory itself, is read once.
                if (!seen.Add(reader.Origin + offset))
                {
                    continue;
                }

                try
                {
                    directories.Add(reader.ReadIfd(reader.Origin + offset));
                }
                catch (CorruptRawFileException)
                {
                    damaged = true;
                }
            }
        }

        var previews = new List<ByteRange>();
        Ifd? rawIfd = null;
        long bestArea = 0;
        foreach (Ifd directory in directories)
        {
            TryAddPreview(reader, directory, source, previews);
            if ((Integer(reader, directory, NewSubFileTypeTag) ?? 0) == 0
                && Integer(reader, directory, PhotometricTag) is CfaPhotometric or LinearRawPhotometric
                && Integer(reader, directory, WidthTag) is > 0 and <= MaxDimension and long width
                && Integer(reader, directory, HeightTag) is > 0 and <= MaxDimension and long height
                && width * height > bestArea)
            {
                rawIfd = directory;
                bestArea = width * height;
            }
        }

        if (rawIfd is null)
        {
            throw damaged
                ? new CorruptRawFileException("The sub-directories that should hold the raw image are damaged")
                : new UnsupportedFormatException("The DNG file holds no raw image of a kind the library reads (no colour filter array or linear image of full size).");
        }

        Ifd? exif = ReadExif(reader, main);
        return Build(source, reader, main, exif, rawIfd, make, model, previews);
    }

    private static RawStructure Build(ByteSource source, TiffReader reader, Ifd main, Ifd? exif, Ifd raw, string? make, string? model, List<ByteRange> previews)
    {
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

        long samplesPerPixel = Integer(reader, raw, SamplesPerPixelTag) ?? 1;
        long sampleFormat = Integer(reader, raw, SampleFormatTag) ?? 1;
        bool cfa = Integer(reader, raw, PhotometricTag) == CfaPhotometric;
        string? reason = null;
        if (!cfa)
        {
            reason = "The raw image is a linear (LinearRaw) image, not a mosaic.";
        }
        else if (samplesPerPixel != 1)
        {
            reason = "The raw image has several samples per pixel.";
        }
        else if (Integer(reader, raw, CfaLayoutTag) is not null and not 1)
        {
            reason = "The colour filter array is not a rectangular grid (a staggered layout).";
        }
        else if (sampleFormat != 1)
        {
            reason = "The samples of the raw image are not unsigned integers.";
        }
        else if (bits is < 8 or > 16)
        {
            reason = $"Samples of {bits} bits are not decoded (8 to 16 bits are).";
        }

        bool tiled = raw.TryGet(TileWidthTag, out _) && raw.TryGet(TileOffsetsTag, out _);
        RawDataLayout layout;
        ByteRange[] ranges;
        if (reason is not null)
        {
            // The samples are not decoded whatever the layout: it is not read, so that a refusal is a UnsupportedFormatException.
            ranges = [];
            layout = default;
        }
        else if (tiled)
        {
            long tileWidth = Integer(reader, raw, TileWidthTag) ?? 0, tileHeight = Integer(reader, raw, TileHeightTag) ?? 0;
            if (tileWidth is <= 0 or > MaxDimension || tileHeight is <= 0 or > MaxDimension)
            {
                throw new CorruptRawFileException("The raw image has impossible tile dimensions");
            }

            long expected = (((width + tileWidth) - 1) / tileWidth) * (((height + tileHeight) - 1) / tileHeight);
            ranges = ReadRanges(reader, raw, TileOffsetsTag, TileByteCountsTag, source.Length, expected);
            layout = new RawDataLayout(true, (int)tileWidth, (int)tileHeight);
        }
        else
        {
            long rowsPerStrip = Math.Min(Integer(reader, raw, RowsPerStripTag) ?? height, height);
            if (rowsPerStrip <= 0)
            {
                throw new CorruptRawFileException("The raw image has an impossible strip height");
            }

            long expected = ((height + rowsPerStrip) - 1) / rowsPerStrip;
            ranges = ReadRanges(reader, raw, StripOffsetsTag, StripByteCountsTag, source.Length, expected);
            layout = new RawDataLayout(false, (int)width, (int)rowsPerStrip);
        }

        ushort[]? table = reason is null ? ReadLinearizationTable(reader, source, raw) : null;
        int outputBits = (int)bits;
        if (table is not null)
        {
            // The bits of the linearized samples: the largest value a stored value can be mapped to.
            long reachable = Math.Min(table.Length, 1L << (int)bits);
            int max = 0;
            for (int i = 0; i < reachable; i++)
            {
                max = Math.Max(max, table[i]);
            }

            outputBits = Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)max));
        }

        (int Top, int Left, int Bottom, int Right)? activeArea = ReadActiveArea(reader, raw, (int)width, (int)height);
        int top = activeArea?.Top ?? 0, left = activeArea?.Left ?? 0;
        RawRectangle area = ReadArea(reader, raw, activeArea, (int)width, (int)height);
        byte[]? planeColors = ReadPlaneColors(reader, raw);
        CfaPattern pattern = cfa && reason is null ? ReadPattern(reader, raw, planeColors, top, left) : CfaPattern.Unknown;

        // The clock offset must be the one of the date that is reported: OffsetTimeOriginal goes with DateTimeOriginal, OffsetTime with DateTime.
        // DNG files often keep the Exif tags in the first directory instead of an Exif directory: both are looked at.
        string? dateText = Both(reader, exif, main, DateTimeOriginalTag);
        string? offsetText = dateText is null ? null : Both(reader, exif, main, OffsetTimeOriginalTag);
        if (dateText is null)
        {
            dateText = Text(reader, main, DateTimeTag);
            offsetText = Both(reader, exif, main, OffsetTimeTag);
        }

        string? serial = Both(reader, exif, main, BodySerialTag) ?? Text(reader, main, CameraSerialNumberTag);
        var metadata = new RawMetadata
        {
            MediaType = RawMediaTypes.AdobeDng,
            Make = make ?? string.Empty,
            Model = model ?? string.Empty,
            SerialNumber = serial,
            Software = Text(reader, main, SoftwareTag),
            LensModel = Both(reader, exif, main, LensModelTag),
            FocalLengthMillimetres = Rational(reader, exif, FocalLengthTag) ?? Rational(reader, main, FocalLengthTag),
            FNumber = Rational(reader, exif, FNumberTag) ?? Rational(reader, main, FNumberTag),
            ExposureTimeSeconds = Rational(reader, exif, ExposureTimeTag) ?? Rational(reader, main, ExposureTimeTag),
            Iso = ReadIso(reader, exif) ?? ReadIso(reader, main),
            CaptureDateTime = ParseDateTime(dateText),
            CaptureUtcOffset = ParseOffset(offsetText),
            ImageWidth = (int)width,
            ImageHeight = (int)height,
            ActiveArea = area,
            WhiteBalance = ReadWhiteBalance(reader, main, planeColors),
            BlackLevel = samplesPerPixel == 1 ? ReadBlackLevel(reader, raw, top, left, pattern != CfaPattern.Unknown) : null,
            WhiteLevel = ReadWhiteLevel(reader, raw, outputBits),
            CfaPattern = pattern,
            BitsPerSample = outputBits,
            Compression = Enum.IsDefined((RawCompression)compression) ? (RawCompression)compression : RawCompression.Unknown,
            CompressionCode = (int)compression,
        };
        return new RawStructure(metadata, ranges, TiffValues.LargestFirst(previews))
        {
            Layout = layout,
            LittleEndian = reader.LittleEndian,
            StoredBitsPerSample = (int)bits,
            LinearizationTable = table,
            NotDecodableReason = reason,
        };
    }

    private static string? Both(TiffReader reader, Ifd? exif, Ifd main, ushort tag) => Text(reader, exif, tag) ?? Text(reader, main, tag);

    // The Exif directory is optional: a damaged one costs the values it holds, not the file.
    private static Ifd? ReadExif(TiffReader reader, Ifd main)
    {
        if (!main.TryGet(ExifTag, out IfdEntry entry) || !reader.TryReadInteger(entry, 0, out long offset))
        {
            return null;
        }

        try
        {
            return reader.ReadIfd(reader.Origin + offset);
        }
        catch (CorruptRawFileException)
        {
            return null;
        }
    }

    private static int? ReadIso(TiffReader reader, Ifd? directory) =>
        directory is not null && directory.TryGet(IsoTag, out IfdEntry entry) && reader.TryReadInteger(entry, 0, out long iso) && iso is > 0 and <= int.MaxValue ? (int)iso : null;

    private static ByteRange[] ReadRanges(TiffReader reader, Ifd raw, ushort offsetsTag, ushort countsTag, long fileLength, long? expected)
    {
        if (!raw.TryGet(offsetsTag, out IfdEntry offsets) || !raw.TryGet(countsTag, out IfdEntry counts))
        {
            throw new CorruptRawFileException("The raw image does not say where its data is");
        }

        if (offsets.Count == 0 || offsets.Count > MaxDataRanges || offsets.Count != counts.Count || (expected is { } e && offsets.Count != e))
        {
            throw new CorruptRawFileException("The raw image has an impossible number of strips or tiles");
        }

        // The offsets and the counts are read by chunks (one read of the file for thousands of values).
        var ranges = new ByteRange[offsets.Count];
        long[] values = ArrayPool<long>.Shared.Rent(RangeChunk);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(RangeChunk * 4);
        try
        {
            long[] starts = new long[ranges.Length];
            for (int first = 0; first < ranges.Length; first += RangeChunk)
            {
                int n = Math.Min(RangeChunk, ranges.Length - first);
                if (!reader.TryReadIntegers(offsets, first, values.AsSpan(0, n), scratch))
                {
                    throw new CorruptRawFileException("The strips or tiles of the raw image cannot be read");
                }

                values.AsSpan(0, n).CopyTo(starts.AsSpan(first));
                if (!reader.TryReadIntegers(counts, first, values.AsSpan(0, n), scratch))
                {
                    throw new CorruptRawFileException("The strips or tiles of the raw image cannot be read");
                }

                for (int i = 0; i < n; i++)
                {
                    long offset = starts[first + i], length = values[i];
                    if (offset < 0 || length < 0 || offset > fileLength || length > fileLength - offset)
                    {
                        throw new CorruptRawFileException("The raw data extends beyond the end of the file (the file is truncated)", offset);
                    }

                    ranges[first + i] = new ByteRange(offset, length);
                }
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(values);
            ArrayPool<byte>.Shared.Return(scratch);
        }

        return ranges;
    }

    // The table holds one 16-bit value for each stored value (at most 65536 of them); it is read now because it is small.
    private static ushort[]? ReadLinearizationTable(TiffReader reader, ByteSource source, Ifd raw)
    {
        if (!raw.TryGet(LinearizationTableTag, out IfdEntry entry))
        {
            return null;
        }

        if (entry.Type != TiffTypes.Short || entry.Count is 0 or > MaxLinearizationEntries)
        {
            throw new CorruptRawFileException("The linearization table of the raw image is not valid");
        }

        byte[] bytes = new byte[entry.Count * 2];
        source.ReadExactly(entry.ValueOffset, bytes);
        ushort[] table = new ushort[entry.Count];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = reader.ReadUInt16(bytes.AsSpan(i * 2));
        }

        return table;
    }

    // ActiveArea: top, left, bottom, right in pixels of the raw image; null when the file has none or one that does not fit.
    private static (int Top, int Left, int Bottom, int Right)? ReadActiveArea(TiffReader reader, Ifd raw, int width, int height)
    {
        if (!raw.TryGet(ActiveAreaTag, out IfdEntry entry) || entry.Count != 4)
        {
            return null;
        }

        Span<long> v = stackalloc long[4];
        for (int i = 0; i < 4; i++)
        {
            if (!reader.TryReadInteger(entry, i, out v[i]))
            {
                return null;
            }
        }

        bool fits = v[0] >= 0 && v[1] >= 0 && v[2] > v[0] && v[3] > v[1] && v[2] <= height && v[3] <= width;
        return fits ? ((int)v[0], (int)v[1], (int)v[2], (int)v[3]) : null;
    }

    // The default crop (counted from the top-left corner of the ActiveArea) when it is made of whole pixels and fits in the
    // ActiveArea; else the ActiveArea; else the whole image. The result is in pixels of the raw image.
    private static RawRectangle ReadArea(TiffReader reader, Ifd raw, (int Top, int Left, int Bottom, int Right)? activeArea, int width, int height)
    {
        RawRectangle whole = activeArea is { } a
            ? new RawRectangle(a.Left, a.Top, a.Right - a.Left, a.Bottom - a.Top)
            : new RawRectangle(0, 0, width, height);
        if (!raw.TryGet(DefaultCropOriginTag, out IfdEntry origin) || origin.Count != 2
            || !raw.TryGet(DefaultCropSizeTag, out IfdEntry size) || size.Count != 2)
        {
            return whole;
        }

        Span<double> v = stackalloc double[4];
        for (int i = 0; i < 2; i++)
        {
            if (!reader.TryReadNumber(origin, i, out v[i]) || !reader.TryReadNumber(size, i, out v[2 + i]))
            {
                return whole;
            }
        }

        // v: origin horizontal, origin vertical, size horizontal, size vertical.
        foreach (double value in v)
        {
            if (!double.IsFinite(value) || value != Math.Floor(value) || value < 0 || value > MaxDimension)
            {
                return whole;
            }
        }

        bool fits = v[2] > 0 && v[3] > 0 && v[0] + v[2] <= whole.Width && v[1] + v[3] <= whole.Height;
        return fits ? new RawRectangle(whole.Left + (int)v[0], whole.Top + (int)v[1], (int)v[2], (int)v[3]) : whole;
    }

    // CFAPlaneColor: the colour (0 red, 1 green, 2 blue, 3 to 6 others) of each value of the pattern; absent, it is 0, 1, 2.
    private static byte[]? ReadPlaneColors(TiffReader reader, Ifd raw)
    {
        if (!raw.TryGet(CfaPlaneColorTag, out IfdEntry entry) || entry.Count is 0 or > 16 || entry.Type != TiffTypes.Byte)
        {
            return null;
        }

        byte[] colors = new byte[entry.Count];
        return reader.TryReadBytes(entry, colors) ? colors : null;
    }

    private static CfaPattern ReadPattern(TiffReader reader, Ifd raw, byte[]? planeColors, int top, int left)
    {
        // Only a pattern of 2 rows and 2 columns is named; a larger one (6 x 6, for instance) still decodes.
        if (!raw.TryGet(CfaDimensionTag, out IfdEntry dimension)
            || !reader.TryReadInteger(dimension, 0, out long rows)
            || !reader.TryReadInteger(dimension, 1, out long columns)
            || rows != 2
            || columns != 2
            || !raw.TryGet(CfaPatternTag, out IfdEntry pattern)
            || pattern.Count != 4)
        {
            return CfaPattern.Unknown;
        }

        Span<byte> values = stackalloc byte[4];
        if (!reader.TryReadBytes(pattern, values))
        {
            return CfaPattern.Unknown;
        }

        Span<int> grid = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            int colour = planeColors is null ? values[i] : values[i] < planeColors.Length ? planeColors[values[i]] : -1;
            if (colour is < 0 or > 2)
            {
                return CfaPattern.Unknown;
            }

            grid[i] = colour;
        }

        // The pattern starts at the top-left corner of the ActiveArea: seen from the top-left pixel of the raw image it is shifted by the parity of the corner.
        int r = top & 1, c = left & 1;
        return NamedPattern(grid[(r * 2) + c], grid[(r * 2) + (1 - c)], grid[((1 - r) * 2) + c], grid[((1 - r) * 2) + (1 - c)]);
    }

    // The levels of a 1 x 1 or 2 x 2 pattern (absent: 0, the default of the tag), rounded to whole numbers and placed from the
    // top-left pixel of the raw image; null for a level that varies by column or by row, or any other size.
    private static RawBlackLevel? ReadBlackLevel(TiffReader reader, Ifd raw, int top, int left, bool patternKnown)
    {
        if (HasNonZero(reader, raw, BlackLevelDeltaHTag) || HasNonZero(reader, raw, BlackLevelDeltaVTag))
        {
            return null;
        }

        long rows = 1, columns = 1;
        if (raw.TryGet(BlackLevelRepeatDimTag, out IfdEntry dimension)
            && (!reader.TryReadInteger(dimension, 0, out rows) || !reader.TryReadInteger(dimension, 1, out columns)))
        {
            return null;
        }

        if (rows != columns || rows is not (1 or 2))
        {
            return null;
        }

        Span<int> levels = stackalloc int[4];
        if (!raw.TryGet(BlackLevelTag, out IfdEntry entry))
        {
            return new RawBlackLevel(0, 0, 0, 0);
        }

        // A 2 x 2 pattern of levels goes with a 2 x 2 colour pattern; with another one it has no meaning the library can place.
        if (entry.Count != rows * columns || (rows == 2 && !patternKnown))
        {
            return null;
        }

        for (int i = 0; i < entry.Count; i++)
        {
            if (!reader.TryReadNumber(entry, i, out double value) || !double.IsFinite(value) || value < 0 || value > MaxBlackLevel)
            {
                return null;
            }

            levels[i] = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }

        if (rows == 1)
        {
            return new RawBlackLevel(levels[0], levels[0], levels[0], levels[0]);
        }

        int r = top & 1, c = left & 1;
        return new RawBlackLevel(levels[(r * 2) + c], levels[(r * 2) + (1 - c)], levels[((1 - r) * 2) + c], levels[((1 - r) * 2) + (1 - c)]);
    }

    // BlackLevelDeltaH and BlackLevelDeltaV hold one signed rational per column or row; true when any of them is not zero (or cannot be read).
    private static bool HasNonZero(TiffReader reader, Ifd raw, ushort tag)
    {
        if (!raw.TryGet(tag, out IfdEntry entry))
        {
            return false;
        }

        if (entry.Type is not (TiffTypes.Rational or TiffTypes.SignedRational))
        {
            return true;
        }

        // The numerator of each value is the first four bytes of its eight.
        Span<byte> buffer = stackalloc byte[256 * 8];
        for (long done = 0; done < entry.Count; done += 256)
        {
            int count = (int)Math.Min(256, entry.Count - done);
            reader.Source.ReadExactly(entry.ValueOffset + (done * 8), buffer[..(count * 8)]);
            for (int i = 0; i < count; i++)
            {
                if (buffer.Slice(i * 8, 4).ContainsAnyExcept((byte)0))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int? ReadWhiteLevel(TiffReader reader, Ifd raw, int outputBits)
    {
        if (raw.TryGet(WhiteLevelTag, out IfdEntry entry) && reader.TryReadInteger(entry, 0, out long value) && value > 0 && value <= (1L << Math.Min(outputBits, 16)) - 1)
        {
            return (int)value;
        }

        return (int)Math.Min((1L << outputBits) - 1, int.MaxValue);
    }

    // AsShotNeutral holds, for each colour plane, the coordinate of the neutral colour (1 for the plane that is the reference); the multipliers are their inverses.
    private static RawWhiteBalance? ReadWhiteBalance(TiffReader reader, Ifd main, byte[]? planeColors)
    {
        if (!main.TryGet(AsShotNeutralTag, out IfdEntry entry) || entry.Count != 3)
        {
            return null;
        }

        Span<double> multiplier = stackalloc double[3];
        multiplier.Clear();
        for (int plane = 0; plane < 3; plane++)
        {
            int colour = planeColors is null ? plane : plane < planeColors.Length ? planeColors[plane] : -1;
            if (colour is < 0 or > 2
                || !reader.TryReadNumber(entry, plane, out double neutral)
                || !(neutral >= 1 / MaxWhiteBalanceMultiplier && neutral <= MaxWhiteBalanceMultiplier)
                || multiplier[colour] != 0)
            {
                return null;
            }

            multiplier[colour] = 1 / neutral;
        }

        return new RawWhiteBalance(multiplier[0], multiplier[1], multiplier[1], multiplier[2], RawWhiteBalanceSource.DngAsShotNeutral);
    }

    // A JPEG preview: a directory of reduced resolution (NewSubFileType 1) with JPEG data (Compression 6 or 7) of 8 bits per
    // sample, RGB or YCbCr, in one strip that starts with the JPEG start-of-image marker. The uncompressed RGB thumbnail is not one.
    private static void TryAddPreview(TiffReader reader, Ifd directory, ByteSource source, List<ByteRange> previews)
    {
        if (Integer(reader, directory, NewSubFileTypeTag) != 1
            || Integer(reader, directory, CompressionTag) is not (6 or 7)
            || Integer(reader, directory, PhotometricTag) is not (2 or 6)
            || !directory.TryGet(BitsTag, out IfdEntry bits)
            || bits.Count != 3
            || !directory.TryGet(StripOffsetsTag, out IfdEntry offsets)
            || !directory.TryGet(StripByteCountsTag, out IfdEntry counts)
            || offsets.Count != 1
            || counts.Count != 1
            || !reader.TryReadInteger(offsets, 0, out long offset)
            || !reader.TryReadInteger(counts, 0, out long length)
            || offset < 0
            || length is < 2 or > MaxPreviewBytes
            || offset > source.Length - length)
        {
            return;
        }

        for (int i = 0; i < bits.Count; i++)
        {
            if (!reader.TryReadInteger(bits, i, out long b) || b != 8)
            {
                return;
            }
        }

        Span<byte> start = stackalloc byte[2];
        source.ReadExactly(offset, start);
        if (start[0] == 0xFF && start[1] == 0xD8)
        {
            previews.Add(new ByteRange(offset, length));
        }
    }
}
