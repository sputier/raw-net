namespace Eleris.RawNet.Internal;

/// <summary>Where a piece of data (a strip of the raw image, a preview) is stored in the file.</summary>
/// <param name="Offset">The position of its first byte.</param>
/// <param name="Length">The number of bytes.</param>
internal readonly record struct ByteRange(long Offset, long Length);

/// <summary>
/// The start of the Nikon "linearization" record of the MakerNote (tag 0x96), which tells how the raw image is compressed: two
/// version bytes, then the four starting values of the predictors.
/// </summary>
/// <remarks>The lossy decoder reads the whole record (<c>RecordLength</c> bytes at <c>RecordOffset</c>, in the byte order of the MakerNote).</remarks>
internal readonly record struct NikonCompressionHeader(byte Version0, byte Version1, ushort Predictor0, ushort Predictor1, ushort Predictor2, ushort Predictor3, long RecordOffset = 0, long RecordLength = 0, bool LittleEndian = true)
{
    /// <summary>The first version byte of the lossless variant.</summary>
    public const byte LosslessVersion = 0x46;

    /// <summary>The first version byte of the lossy variants.</summary>
    public const byte LossyVersion = 0x44;

    public bool IsLossless => Version0 == LosslessVersion;

    public bool IsLossy => Version0 == LossyVersion;
}

/// <summary>How the data of the raw image is cut: in strips (bands of whole rows) or in tiles.</summary>
/// <param name="Tiled">True when the data is cut in tiles; false for strips.</param>
/// <param name="Width">The width in samples of a tile; for strips, the width of the image.</param>
/// <param name="Height">The height in rows of a tile or of a strip.</param>
internal readonly record struct RawDataLayout(bool Tiled, int Width, int Height);

/// <summary>What the structure of a raw file says: the metadata, and where the raw image is stored.</summary>
/// <param name="Metadata">The metadata of the file.</param>
/// <param name="RawStrips">The strips of the raw image, or its tiles (row by row of tiles), in order.</param>
/// <param name="Previews">The JPEG previews that lie inside the file, largest first.</param>
/// <param name="CompressionHeader">The Nikon compression record of the MakerNote, or null if the file has none (NEF only).</param>
internal sealed record RawStructure(RawMetadata Metadata, IReadOnlyList<ByteRange> RawStrips, IReadOnlyList<ByteRange> Previews, NikonCompressionHeader? CompressionHeader = null)
{
    /// <summary>True for a DNG file, whose uncompressed samples are decoded by <see cref="DngUncompressedDecoder"/>.</summary>
    public bool IsDng => Metadata.MediaType == RawMediaTypes.AdobeDng;

    /// <summary>True for a Canon CR2 file, whose lossless JPEG samples are decoded by <see cref="Cr2Decoder"/>.</summary>
    public bool IsCr2 => Cr2 is not null;

    /// <summary>Where the lossless JPEG of the raw image is and how it is cut in slices (CR2 only).</summary>
    public Cr2RawLayout? Cr2 { get; init; }

    /// <summary>How the data is cut; used by the DNG decoder (a NEF is read as one run of strips).</summary>
    public RawDataLayout Layout { get; init; }

    /// <summary>The number of bits of a stored sample (the metadata reports the bits of the samples once linearized).</summary>
    public int StoredBitsPerSample { get; init; }

    /// <summary>True when the multi-byte samples of the file are little-endian.</summary>
    public bool LittleEndian { get; init; }

    /// <summary>The table that maps a stored value to a linear one (DNG LinearizationTable), or null.</summary>
    public ushort[]? LinearizationTable { get; init; }

    /// <summary>What a Sony ARW file says about its raw data, or null for any other format.</summary>
    public SonyArwInfo? SonyArw { get; init; }

    /// <summary>Why the library cannot decode the samples whatever their compression (colour model, sample format, sample size), or null.</summary>
    public string? NotDecodableReason { get; init; }
}

/// <summary>
/// Reads the structure of a raw file. It is a seam: the implementation of the library reads the TIFF directories itself, and
/// another one could rely on a TIFF library without any change to the rest.
/// </summary>
internal interface IRawStructureReader
{
    /// <summary>Reads the structure, or fails with a <see cref="RawException"/>.</summary>
    RawStructure Read(ByteSource source);
}

/// <summary>Reads the TIFF header and the first directory, then hands the file to the reader of its format: the "CR" marker of the header makes it a Canon CR2, a DNGVersion tag a DNG (even one converted from a NEF), a Make of Sony an ARW, anything else is read as a NEF.</summary>
internal sealed class RawStructureReader : IRawStructureReader
{
    private const ushort DngVersionTag = 50706;

    private static readonly NefStructureReader Nef = new();
    private static readonly Cr2StructureReader Cr2 = new();


    public RawStructure Read(ByteSource source)
    {
        if (TiffReader.TryReadHeader(source, 0, out TiffReader reader, out long firstDirectory))
        {
            if (Cr2StructureReader.IsCr2(source))
            {
                return Cr2.Read(source, reader, firstDirectory);
            }

            Ifd main = reader.ReadIfd(firstDirectory);
            if (main.TryGet(DngVersionTag, out _))
            {
                return DngStructureReader.Read(source, reader, main, firstDirectory);
            }

            return SonyArwStructureReader.IsSony(reader, main) ? SonyArwStructureReader.Read(source, reader, main) : Nef.Read(source, reader, main);
        }

        return Nef.Read(source);
    }
}
