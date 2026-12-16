using System.Buffers.Binary;
using System.Globalization;
using static Eleris.RawNet.Internal.TiffValues;

namespace Eleris.RawNet.Internal;

/// <summary>
/// How the lossless JPEG stream of a Canon CR2 raw image is laid out: where it is and how its decoded raster is cut in slices.
/// </summary>
/// <param name="Offset">The position of the first byte of the JPEG stream (its SOI marker).</param>
/// <param name="Length">The number of bytes of the strip that holds the stream.</param>
/// <param name="FrameWidth">The width of the JPEG frame, in pixels of <paramref name="Components"/> samples.</param>
/// <param name="FrameHeight">The height of the JPEG frame, which is the height of the image.</param>
/// <param name="Components">The samples per pixel of the JPEG frame.</param>
/// <param name="SliceCount">The number of slices, 1 when the raster is not cut.</param>
/// <param name="SliceWidth">The width in samples of each slice but the last.</param>
/// <param name="LastSliceWidth">The width in samples of the last slice.</param>
internal readonly record struct Cr2RawLayout(long Offset, long Length, int FrameWidth, int FrameHeight, int Components, int SliceCount, int SliceWidth, int LastSliceWidth)
{
    /// <summary>The width in samples of a row of the decoded raster, which is the width of the image.</summary>
    public int RasterWidth => FrameWidth * Components;
}

/// <summary>
/// Reads the structure of a Canon CR2 file with the TIFF reader of the library. The facts of the format it relies on (the
/// public description of the format by Laurent Clévy, the public tag documentation of exiftool, and the observation of files):
/// <list type="bullet">
/// <item>A CR2 file is a TIFF file whose header is 16 bytes long: the TIFF header, the two letters "CR" at offset 8, the major
/// and minor version of the CR2 format at 10 and 11 (2 and 0), and at 12 the offset of the directory of the raw image.</item>
/// <item>The directories are chained: the first (IFD0) holds the make, the model and a full size JPEG preview (compression 6, a
/// strip), the second a small JPEG thumbnail (JPEGInterchangeFormat 0x201 and its length 0x202), the third an uncompressed RGB
/// preview (not a JPEG, though some bodies give it the compression code of one), the fourth, whose offset the header gives, the
/// raw image: compression 6, one strip that holds a lossless JPEG stream (ITU-T T.81 process 14).</item>
/// <item>The frame of that JPEG has 2 components for most bodies (the two photosites of a row of the mosaic: the width of the
/// frame is half the width of the image) and 4 for some (a quarter), the precision is the bit depth of the samples (12 or 14),
/// the height is the height of the image. The decoded raster is cut in vertical slices: the tag 0xC640 holds three values, the
/// number of slices n, the width in samples of each slice but the last, and the width of the last one; n times the first plus the
/// last is the width of the raster. The samples of the first slice come first (its rows one after the other), then those of the
/// second, and so on. Without the tag, or with n = 0, there is one slice.</item>
/// <item>The small sRAW and mRAW images are YCbCr: 3 components, the first one subsampled (sampling 2 x 1 or 2 x 2), and the frame
/// has the size of the image. They are not a mosaic.</item>
/// <item>The Exif directory holds the MakerNote, a plain directory of the Canon tags whose offsets count from the start of the
/// file: 0xE0 (SensorInfo, 16 bit values: the size of the sensor image at 1 and 2, then the left, top, right and bottom borders of
/// the area that holds the picture, the borders being inclusive, at 5 to 8), 0xC (the serial number as a 32 bit integer, written as
/// ten decimal digits when the Exif tag BodySerialNumber is absent), 0x95 (the lens, text) and 0x4001 (ColorData, 16 bit values).
/// The first value of ColorData tells its version; the four white balance levels as shot (red, green, green, blue, where the green
/// ones are the unit) are followed by the colour temperature. The index of the first level depends on the layout, which the
/// number of values and the version tell: 25 for the old layout (582 values, version 1164), 63 for the layouts of versions 1 to
/// 15 and 71 for the layout of version -3 (5120 values, the PowerShot and the first mirrorless bodies). Only the pairs seen on
/// files are listed in the code; the levels were found by their shape (two equal greens, a plausible temperature after them).</item>
/// </list>
/// </summary>
internal sealed class Cr2StructureReader
{
    private const ushort MakeTag = 271, ModelTag = 272, SoftwareTag = 305, DateTimeTag = 306, ExifTag = 34665;
    private const ushort CompressionTag = 259, StripOffsetsTag = 273, StripByteCountsTag = 279;
    private const ushort ExposureTimeTag = 33434, FNumberTag = 33437, IsoTag = 34855, DateTimeOriginalTag = 36867, OffsetTimeTag = 36880, OffsetTimeOriginalTag = 36881;
    private const ushort FocalLengthTag = 37386, MakerNoteTag = 37500, BodySerialTag = 42033, LensModelTag = 42036;
    private const ushort JpegOffsetTag = 513, JpegLengthTag = 514, SlicesTag = 0xC640;
    private const ushort CanonSerialTag = 0x0C, CanonLensTag = 0x95, CanonSensorInfoTag = 0xE0, CanonColorDataTag = 0x4001;
    private const int MaxPreviewBytes = 64 * 1024 * 1024;
    private const int MaxDirectories = 8;
    private const int MaxMarkers = 64;
    private const int OldJpegCompression = 6;
    private const double MaxWhiteBalanceMultiplier = 64;
    private const int HeaderBytes = 16;

    /// <summary>True when the file starts with a TIFF header followed by the "CR" marker of a CR2 file.</summary>
    public static bool IsCr2(ByteSource source)
    {
        if (source.Length < HeaderBytes)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[HeaderBytes];
        source.ReadExactly(0, header);
        return ((header[0] == 'I' && header[1] == 'I') || (header[0] == 'M' && header[1] == 'M')) && header[8] == 'C' && header[9] == 'R' && header[10] is >= 1 and <= 3 && header[11] == 0
            && (header[0] == 'I' ? BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) : BinaryPrimitives.ReadUInt32BigEndian(header[4..])) == HeaderBytes;
    }

    /// <summary>Reads the structure of a file for which <see cref="IsCr2"/> is true.</summary>
    public RawStructure Read(ByteSource source, TiffReader reader, long firstDirectory)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        source.ReadExactly(0, header);
        if (header[10] != 2)
        {
            throw new UnsupportedFormatException($"The CR2 format version {header[10]}.{header[11]} is not read (version 2 is).");
        }

        long rawDirectory = reader.ReadUInt32(header[12..]);
        Ifd main = reader.ReadIfd(firstDirectory);
        string? make = Text(reader, main, MakeTag);
        string? model = Text(reader, main, ModelTag);
        if (make is null || !make.Contains("Canon", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnsupportedCameraException(make, model);
        }

        var previews = new List<ByteRange>();
        ReadPreviews(reader, firstDirectory, rawDirectory, previews);
        Ifd raw = rawDirectory > 0 && rawDirectory <= source.Length - 2 ? reader.ReadIfd(rawDirectory) : throw new CorruptRawFileException("The CR2 header does not give the directory of the raw image", rawDirectory);
        if (Integer(reader, raw, CompressionTag) != OldJpegCompression)
        {
            throw new UnsupportedCompressionException((int)(Integer(reader, raw, CompressionTag) ?? 0), "The raw image of a CR2 file is not a lossless JPEG");
        }

        ByteRange strip = ReadStrip(reader, raw, source.Length);
        JpegFrame frame = ReadFrame(source, strip);
        bool mosaic = frame.Components is 2 or 4 && frame.UnitSampling;
        int width = frame.Width * (mosaic ? frame.Components : 1), height = frame.Height;
        if ((long)width * height > Array.MaxLength)
        {
            throw new UnsupportedFormatException("The raw image has more samples than an array can hold.");
        }

        // Every sample of the stream takes at least one bit: an image the strip cannot hold is damaged, and the allocation for the decoding stays bounded by the size of the file.
        if ((long)width * height > (strip.Length * 8) + 64)
        {
            throw new CorruptRawFileException("The JPEG data is too short for the size of the raw image");
        }

        var layout = new Cr2RawLayout(strip.Offset, strip.Length, frame.Width, height, frame.Components, 1, width, width);
        string? notDecodable = null;
        if (mosaic)
        {
            layout = ReadSlices(reader, raw, layout);
        }
        else
        {
            notDecodable = "The raw image is not a mosaic of two or four unsampled components (a Canon sRAW or mRAW image is YCbCr with subsampled chroma): it is not decoded.";
        }

        Ifd? exif = main.TryGet(ExifTag, out IfdEntry exifEntry) && reader.TryReadInteger(exifEntry, 0, out long exifOffset) ? reader.ReadIfd(exifOffset) : null;
        Ifd? note = ReadMakerNote(reader, exif);

        string? dateText = Text(reader, exif, DateTimeOriginalTag);
        string? offsetText = dateText is null ? null : Text(reader, exif, OffsetTimeOriginalTag);
        if (dateText is null)
        {
            dateText = Text(reader, main, DateTimeTag);
            offsetText = Text(reader, exif, OffsetTimeTag);
        }

        var metadata = new RawMetadata
        {
            MediaType = RawMediaTypes.CanonCr2,
            Make = make,
            Model = model ?? string.Empty,
            SerialNumber = ReadSerial(reader, exif, note),
            Software = Text(reader, main, SoftwareTag),
            LensModel = Text(reader, exif, LensModelTag) ?? Text(reader, note, CanonLensTag),
            FocalLengthMillimetres = Rational(reader, exif, FocalLengthTag),
            FNumber = Rational(reader, exif, FNumberTag),
            ExposureTimeSeconds = Rational(reader, exif, ExposureTimeTag),
            Iso = exif is not null && exif.TryGet(IsoTag, out IfdEntry isoEntry) && reader.TryReadInteger(isoEntry, 0, out long iso) && iso is > 0 and <= int.MaxValue ? (int)iso : null,
            CaptureDateTime = ParseDateTime(dateText),
            CaptureUtcOffset = ParseOffset(offsetText),
            ImageWidth = width,
            ImageHeight = height,
            ActiveArea = ReadActiveArea(reader, note, width, height),
            WhiteBalance = mosaic ? ReadWhiteBalance(reader, note) : null,
            CfaPattern = mosaic ? PatternOf(model, width, height) : CfaPattern.Unknown,
            BitsPerSample = frame.Precision,
            Compression = RawCompression.OldJpeg,
            CompressionCode = OldJpegCompression,
        };
        return new RawStructure(metadata, [strip], TiffValues.LargestFirst(previews)) { Cr2 = layout, NotDecodableReason = notDecodable };
    }

    /// <summary>
    /// The pattern at the first pixel of the raw image. The file does not say it and it is not the same for every sensor, so it
    /// is given for the bodies (the model as written in the file, with the size of the raw image) on which it was established,
    /// and is Unknown for any other, so that it is never a guess. How each entry was established, on one real file of the body:
    /// the two green photosites of a 2 x 2 block are the pair of positions whose means over the picture are equal ((even row, odd
    /// column) and (odd row, even column) give a red, green, green, blue pattern; (even, even) and (odd, odd) a green, blue, red,
    /// green one); and the red and the blue positions are told apart by the correlation, over 32 x 32 pixel blocks, of the colour
    /// of each of them (its level relative to the greens) with the red over green and the blue over green of the full size JPEG
    /// preview of the same file: the entry is kept when the two positions point to opposite colours (each correlation
    /// difference at least 0.25 in absolute value, and the margin between them at least 0.9). The bodies whose margin was lower
    /// are left out, whatever the pattern of their siblings.
    /// </summary>
    internal static CfaPattern PatternOf(string? model, int width, int height) => (model, width, height) switch
    {
            ("Canon EOS 1300D", 5344, 3516) or ("Canon EOS Rebel T100", 5344, 3516) or ("Canon EOS REBEL T2i", 5344, 3516) or
            ("Canon EOS REBEL T3i", 5344, 3516) or ("Canon EOS REBEL T5", 5344, 3516) or ("Canon EOS Rebel T6", 5344, 3516) or
            ("Canon PowerShot G15", 4160, 3124) or ("Canon PowerShot S100V", 4160, 3124) or ("Canon PowerShot S100", 4160, 3124) or
            ("Canon PowerShot S110", 4160, 3124)
            => CfaPattern.Gbrg,
            ("Canon EOS-1D Mark III", 3984, 2622) or ("Canon EOS-1D Mark II N", 3596, 2360) or ("Canon EOS 1000D", 3948, 2622) or
            ("Canon EOS 20D", 3596, 2360) or ("Canon EOS 30D", 3596, 2360) or ("Canon EOS 400D DIGITAL", 3948, 2622) or
            ("Canon EOS 450D", 4312, 2876) or ("Canon EOS 500D", 4832, 3204) or ("Canon EOS 5D", 4476, 2954) or ("Canon EOS 650D", 5280, 3528) or
            ("Canon EOS 6D", 5568, 3708) or ("Canon EOS 700D", 5280, 3528) or ("Canon EOS DIGITAL REBEL XSi", 4312, 2876) or
            ("Canon EOS DIGITAL REBEL XT", 3516, 2328) or ("Canon EOS DIGITAL REBEL XTi", 3948, 2622) or ("Canon EOS Kiss Digital N", 3516, 2328) or
            ("Canon EOS Kiss F", 3948, 2622) or ("Canon EOS Kiss X3", 4832, 3204) or ("Canon EOS M10", 5280, 3528) or ("Canon EOS M2", 5280, 3528) or
            ("Canon EOS REBEL SL1", 5280, 3528) or ("Canon EOS REBEL T1i", 4832, 3204) or ("Canon EOS REBEL T3", 4352, 2874) or
            ("Canon EOS REBEL T4i", 5280, 3528) or ("Canon EOS REBEL T5i", 5280, 3528) or ("Canon PowerShot G11", 3744, 2784) or
            ("Canon PowerShot G12", 3744, 2784) or ("Canon PowerShot G1 X", 4496, 3366) or ("Canon PowerShot G1 X Mark II", 4480, 3366) or
            ("Canon PowerShot G7 X", 5632, 3710) or ("Canon PowerShot G9", 4104, 3048) or ("Canon PowerShot SX50 HS", 4176, 3062) or
            ("Canon PowerShot SX60 HS", 4768, 3516)
            => CfaPattern.Rggb,
        _ => CfaPattern.Unknown,
    };

    private readonly record struct JpegFrame(int Precision, int Height, int Width, int Components, bool UnitSampling);

    // Walks the chain of directories: IFD0 holds a JPEG strip, the thumbnail directory a JPEGInterchangeFormat; the raw image and an uncompressed preview are not JPEG previews.
    private static void ReadPreviews(TiffReader reader, long first, long rawDirectory, List<ByteRange> previews)
    {
        long fileLength = reader.Source.Length;
        long offset = first;
        for (int i = 0; i < MaxDirectories && offset > 0 && offset <= fileLength - 2 && offset != rawDirectory; i++)
        {
            Ifd directory;
            try
            {
                directory = reader.ReadIfd(offset);
            }
            catch (CorruptRawFileException)
            {
                // A damaged preview directory costs its preview, not the file.
                break;
            }

            if (directory.TryGet(JpegOffsetTag, out IfdEntry jpegOffset) && directory.TryGet(JpegLengthTag, out IfdEntry jpegLength)
                && reader.TryReadInteger(jpegOffset, 0, out long position) && reader.TryReadInteger(jpegLength, 0, out long length))
            {
                TryAdd(reader.Source, previews, position, length);
            }
            else if (Integer(reader, directory, CompressionTag) == OldJpegCompression
                && directory.TryGet(StripOffsetsTag, out IfdEntry stripOffset) && directory.TryGet(StripByteCountsTag, out IfdEntry stripLength)
                && stripOffset.Count == 1 && stripLength.Count == 1
                && reader.TryReadInteger(stripOffset, 0, out long start) && reader.TryReadInteger(stripLength, 0, out long count))
            {
                TryAdd(reader.Source, previews, start, count);
            }

            offset = NextDirectory(reader, offset, fileLength);
        }
    }

    // A preview is listed when it lies in the file and starts with a JPEG start of image marker: the second directory of some bodies has the compression code of a JPEG for an uncompressed RGB image.
    private static void TryAdd(ByteSource source, List<ByteRange> previews, long offset, long length)
    {
        if (offset < 0 || length is < 2 or > MaxPreviewBytes || offset > source.Length - length)
        {
            return;
        }

        Span<byte> marker = stackalloc byte[2];
        source.ReadExactly(offset, marker);
        if (marker[0] == 0xFF && marker[1] == 0xD8)
        {
            previews.Add(new ByteRange(offset, length));
        }
    }

    // The offset of the next directory, stored right after the entries of this one; 0 when there is none or it cannot be read.
    private static long NextDirectory(TiffReader reader, long offset, long fileLength)
    {
        Span<byte> bytes = stackalloc byte[4];
        reader.Source.ReadExactly(offset, bytes[..2]);
        long at = offset + 2 + (reader.ReadUInt16(bytes) * 12L);
        if (at > fileLength - 4)
        {
            return 0;
        }

        reader.Source.ReadExactly(at, bytes);
        return reader.ReadUInt32(bytes);
    }

    private static ByteRange ReadStrip(TiffReader reader, Ifd raw, long fileLength)
    {
        if (!raw.TryGet(StripOffsetsTag, out IfdEntry offsets) || !raw.TryGet(StripByteCountsTag, out IfdEntry counts))
        {
            throw new CorruptRawFileException("The raw image does not say where its data is");
        }

        if (offsets.Count != 1 || counts.Count != 1)
        {
            throw new UnsupportedFormatException("The raw image of the CR2 file is not in one strip.");
        }

        if (!reader.TryReadInteger(offsets, 0, out long offset) || !reader.TryReadInteger(counts, 0, out long length))
        {
            throw new CorruptRawFileException("The strip of the raw image cannot be read");
        }

        if (offset < 0 || length < 4 || offset > fileLength || length > fileLength - offset)
        {
            throw new CorruptRawFileException("The raw data extends beyond the end of the file (the file is truncated)", offset);
        }

        return new ByteRange(offset, length);
    }

    // Finds the frame header (SOF3) among the segments that open the stream, without decoding anything; the decoder checks the whole stream when it runs.
    private static JpegFrame ReadFrame(ByteSource source, ByteRange strip)
    {
        long position = strip.Offset, end = strip.Offset + strip.Length;
        Span<byte> head = stackalloc byte[4];
        source.ReadExactly(position, head[..2]);
        if (head[0] != 0xFF || head[1] != 0xD8)
        {
            throw new CorruptRawFileException("The raw image does not start with a JPEG start of image marker", position);
        }

        position += 2;
        for (int i = 0; i < MaxMarkers; i++)
        {
            if (position > end - 4)
            {
                break;
            }

            source.ReadExactly(position, head);
            if (head[0] != 0xFF)
            {
                throw new CorruptRawFileException("A JPEG marker is expected", position);
            }

            byte marker = head[1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(head.Slice(2));
            if (length < 2 || position + 2 + length > end)
            {
                throw new CorruptRawFileException("A JPEG segment extends beyond the raw data", position);
            }

            if (marker == 0xC3)
            {
                return ParseFrame(source, position + 4, length - 2);
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF))
            {
                throw new UnsupportedFormatException("The JPEG stream of the raw image is not lossless Huffman coded (SOF3)");
            }

            if (marker is 0xDA or 0xD9)
            {
                break;
            }

            position += 2 + length;
        }

        throw new CorruptRawFileException("The JPEG stream of the raw image has no frame header");
    }

    private static JpegFrame ParseFrame(ByteSource source, long position, int length)
    {
        if (length < 6)
        {
            throw new CorruptRawFileException("The JPEG frame header is too short", position);
        }

        Span<byte> payload = stackalloc byte[6 + (3 * 4)];
        int count = Math.Min(length, payload.Length);
        source.ReadExactly(position, payload[..count]);
        int precision = payload[0], height = BinaryPrimitives.ReadUInt16BigEndian(payload[1..]), width = BinaryPrimitives.ReadUInt16BigEndian(payload[3..]), components = payload[5];
        if (components is < 1 or > 4 || length != 6 + (3 * components))
        {
            throw new UnsupportedFormatException($"The JPEG frame of the raw image has {components} components (1 to 4 are supported).");
        }

        if (precision is < 2 or > 16 || width == 0 || height == 0)
        {
            throw new UnsupportedFormatException("The JPEG frame of the raw image has an unsupported precision or size.");
        }

        bool unit = true;
        for (int i = 0; i < components; i++)
        {
            unit &= payload[6 + (3 * i) + 1] == 0x11;
        }

        return new JpegFrame(precision, height, width, components, unit);
    }

    private static Cr2RawLayout ReadSlices(TiffReader reader, Ifd raw, Cr2RawLayout layout)
    {
        if (!raw.TryGet(SlicesTag, out IfdEntry entry))
        {
            return layout;
        }

        if (entry.Count != 3 || !reader.TryReadInteger(entry, 0, out long slices) || !reader.TryReadInteger(entry, 1, out long first) || !reader.TryReadInteger(entry, 2, out long last))
        {
            throw new CorruptRawFileException("The slices of the raw image cannot be read");
        }

        // With no slice to cut, the widths are not used: some files give one that is not the width of the raster.
        if (slices == 0)
        {
            return layout;
        }

        // n slices of the first width, then one of the last width: they must make up the whole width of the raster.
        if (slices < 0 || slices > layout.RasterWidth || first <= 0 || first > layout.RasterWidth || last <= 0 || ((slices * first) + last) != layout.RasterWidth)
        {
            throw new CorruptRawFileException("The slices of the raw image do not add up to its width");
        }

        return layout with { SliceCount = (int)slices + 1, SliceWidth = (int)first, LastSliceWidth = (int)last };
    }

    private static Ifd? ReadMakerNote(TiffReader reader, Ifd? exif)
    {
        if (exif is null || !exif.TryGet(MakerNoteTag, out IfdEntry entry) || entry.Count < 14)
        {
            return null;
        }

        // The note is optional: a damaged one costs the values it holds, not the file.
        try
        {
            return reader.ReadIfd(entry.ValueOffset);
        }
        catch (CorruptRawFileException)
        {
            return null;
        }
    }

    private static string? ReadSerial(TiffReader reader, Ifd? exif, Ifd? note)
    {
        string? serial = Text(reader, exif, BodySerialTag);
        if (serial is not null)
        {
            return serial;
        }

        // The older bodies only have the Canon value, a 32 bit number that the Exif tag of the newer ones repeats as ten digits.
        return note is not null && note.TryGet(CanonSerialTag, out IfdEntry entry) && entry.Type == TiffTypes.Long && reader.TryReadInteger(entry, 0, out long value) && value > 0
            ? value.ToString("D10", CultureInfo.InvariantCulture)
            : null;
    }

    // The area of the picture, from the borders of SensorInfo (inclusive); only trusted when the sensor image it describes has the size of the raw image.
    private static RawRectangle ReadActiveArea(TiffReader reader, Ifd? note, int width, int height)
    {
        var whole = new RawRectangle(0, 0, width, height);
        if (note is null || !note.TryGet(CanonSensorInfoTag, out IfdEntry entry) || entry.Type != TiffTypes.Short || entry.Count < 9)
        {
            return whole;
        }

        Span<long> v = stackalloc long[9];
        Span<byte> scratch = stackalloc byte[18];
        if (!reader.TryReadIntegers(entry, 0, v, scratch) || v[1] != width || v[2] != height)
        {
            return whole;
        }

        long left = v[5], top = v[6], right = v[7], bottom = v[8];
        bool fits = left >= 0 && top >= 0 && right >= left && bottom >= top && right < width && bottom < height;
        return fits ? new RawRectangle((int)left, (int)top, (int)(right - left + 1), (int)(bottom - top + 1)) : whole;
    }

    // The as-shot levels of ColorData, at the index its layout gives; a layout that was not checked on camera files, or levels that are not plausible, give no white balance.
    private static RawWhiteBalance? ReadWhiteBalance(TiffReader reader, Ifd? note)
    {
        if (note is null || !note.TryGet(CanonColorDataTag, out IfdEntry entry) || (entry.Type != TiffTypes.SignedShort && entry.Type != TiffTypes.Short) || entry.Count < 2)
        {
            return null;
        }

        if (!reader.TryReadInteger(entry, 0, out long version))
        {
            return null;
        }

        // Some bodies write the 16 bit values as unsigned, whatever their sign (a version of -3 is 65533).
        version = (short)version;
        // Only the (number of values, version) pairs seen on real files have a known place for the levels.
        int index = (entry.Count, version) switch
        {
            (582, 1164) => 25,
            (674, 2) or (692, 3) or (796, 1) or (1227, 5) or (1250, 6) or (1251, 7) or (1273, 10) or (1275, 10) or (1312, 10) or (1313, 10)
                or (1337, 7) or (1338, 7) or (1346, 9) or (1353, 14) or (1506, 11) or (1592, 13) or (1602, 15) => 63,
            (5120, -3) => 71,
            _ => -1,
        };
        if (index < 0 || index + 4 > entry.Count)
        {
            return null;
        }

        Span<long> v = stackalloc long[4];
        Span<byte> scratch = stackalloc byte[8];
        if (!reader.TryReadIntegers(entry, index, v, scratch))
        {
            return null;
        }

        double green = (v[1] + v[2]) / 2.0;

        // The two greens of a record agree within a few percent on every file checked (the largest gap is 0.4 percent): a gap
        // beyond 2 percent is not this record.
        if (green <= 0 || Math.Abs(v[1] - v[2]) > 0.02 * green)
        {
            return null;
        }

        double red = v[0] / green, blue = v[3] / green, green1 = v[1] / green, green2 = v[2] / green;
        foreach (double level in (ReadOnlySpan<double>)[red, green1, green2, blue])
        {
            if (!(level >= 1 / MaxWhiteBalanceMultiplier && level <= MaxWhiteBalanceMultiplier))
            {
                return null;
            }
        }

        return new RawWhiteBalance(red, green1, green2, blue, RawWhiteBalanceSource.CanonColorData);
    }
}
