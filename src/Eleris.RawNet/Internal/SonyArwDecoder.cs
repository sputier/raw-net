namespace Eleris.RawNet.Internal;

/// <summary>Decodes the raw image of a Sony ARW file: it checks what can be refused before anything is allocated, and hands the data to the decoder of its format.</summary>
internal static class SonyArwDecoder
{
    /// <summary>Everything that can be refused before a byte of the image is read or allocated.</summary>
    public static void Prepare(RawStructure structure)
    {
        SonyArwInfo info = structure.SonyArw!;
        RawMetadata metadata = structure.Metadata;
        switch (info.Kind)
        {
            case SonyArwKind.Blocks:
                // One strip of one byte per pixel (checked when the structure was read), in blocks of 32 pixels per group.
                if (metadata.CfaPattern == CfaPattern.Unknown)
                {
                    throw new UnsupportedFormatException("The colour filter pattern of the raw image is not a 2 x 2 pattern of red, green and blue.");
                }

                if ((long)metadata.ImageWidth * metadata.ImageHeight > Array.MaxLength)
                {
                    throw new UnsupportedFormatException("The raw image has more samples than an array can hold.");
                }

                break;
            case SonyArwKind.LosslessTiles:
                SonyArwLosslessDecoder.Check(structure);
                break;
            default:
                throw new UnsupportedCompressionException(info.CompressionCode, info.Reason);
        }
    }

    public static void Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken)
    {
        SonyArwInfo info = structure.SonyArw!;
        try
        {
            if (info.Kind == SonyArwKind.Blocks)
            {
                SonyArwBlockDecoder.Decode(source, structure, info.ToneTable!, destination, cancellationToken);
            }
            else
            {
                SonyArwLosslessDecoder.Decode(source, structure, destination, cancellationToken);
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new CorruptRawFileException("The file ends inside the raw image", null, ex);
        }
    }
}
