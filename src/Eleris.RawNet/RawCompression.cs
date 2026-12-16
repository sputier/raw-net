namespace Eleris.RawNet;

/// <summary>How the pixels of the raw image are stored in the file.</summary>
public enum RawCompression
{
    /// <summary>A compression the library does not know; see <see cref="RawMetadata.CompressionCode"/>.</summary>
    Unknown = 0,

    /// <summary>The samples are stored as they are.</summary>
    Uncompressed = 1,

    /// <summary>JPEG (TIFF compression code 7). In a DNG file the raw samples use the lossless JPEG of ITU T.81 (process 14, Huffman coding). The library decodes it for a DNG.</summary>
    Jpeg = 7,

    /// <summary>The compression of Sony ARW files (TIFF compression code 32767): the samples are stored in blocks of 16 pixels in 16 bytes and mapped through a tone curve. See the Sony ARW notes of the library for what is decoded.</summary>
    SonyArw = 32767,

    /// <summary>The compression of Nikon NEF files (TIFF compression code 34713).</summary>
    NikonCompressed = 34713,
}
