using System.Buffers;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the lossless JPEG samples (TIFF compression 7, ITU-T T.81 process 14) of a DNG raw image, strip by strip or tile by
/// tile. Each strip or tile is one JPEG stream. The specification only asks that the total number of samples of the stream
/// matches the one of the strip or tile: a stream may be coded as a frame of half the width and twice the components so that
/// the predictors work across like colours. Both lay the samples out row after row with the components of a pixel next to each
/// other, so the samples of the stream are the samples of the strip or tile in reading order whatever the frame. A tile
/// is always coded at its full size, the part that lies outside the image being padding that is dropped. The linearization table
/// is applied afterwards, as for uncompressed samples.
/// </summary>
internal static class DngJpegDecoder
{
    /// <summary>
    /// Checks the strips or tiles before anything is allocated: the layout matches the size of the image, the ranges do not overlap
    /// and each can hold the samples it must decode (a sample takes at least one bit in a lossless JPEG stream), which bounds what
    /// is allocated by the size of the file.
    /// </summary>
    public static void Check(RawStructure structure)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        DngUncompressedDecoder.CheckLayout(structure, out int across);

        // A tile is decoded at its full size in a buffer: it may not be larger than the image rounded up to the 16 pixels that
        // tile sizes are multiples of, so that the buffer is never much larger than the image. (A strip has the width of the image.)
        if (layout.Width > RoundUp16(metadata.ImageWidth) || layout.Height > RoundUp16(metadata.ImageHeight))
        {
            throw new CorruptRawFileException($"A tile of {layout.Width} x {layout.Height} samples is far larger than the image");
        }

        for (int i = 0; i < structure.RawStrips.Count; i++)
        {
            long samples = (long)layout.Width * CodedRows(layout, metadata.ImageHeight, i / across);
            if (structure.RawStrips[i].Length < 2 || structure.RawStrips[i].Length < (samples / 8) - 8)
            {
                throw new CorruptRawFileException($"A strip or tile of the raw image holds {structure.RawStrips[i].Length} bytes, too few for {samples} samples", structure.RawStrips[i].Offset);
            }
        }

        DngUncompressedDecoder.CheckOverlap(structure);
    }

    private static int RoundUp16(int value) => (int)(((long)value + 15) / 16 * 16);

    /// <summary>
    /// Reads the frame header of every strip or tile (a few bytes each, the ranges being distinct, so the reads are bounded by the
    /// size of the file): a DNG may hold JPEG that is not lossless (a DCT based variant), which is a compression the library does
    /// not decode, and it is reported as such wherever it is, before anything is allocated.
    /// </summary>
    public static void CheckVariant(ByteSource source, RawStructure structure)
    {
        foreach (ByteRange range in structure.RawStrips)
        {
            try
            {
                LosslessJpegDecoder.ReadHeader(source, range.Offset, range.Length);
            }
            catch (UnsupportedFormatException ex)
            {
                throw new UnsupportedCompressionException(structure.Metadata.CompressionCode, "JPEG that is not lossless Huffman coded: " + ex.Message);
            }
        }
    }

    public static void Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        int width = metadata.ImageWidth, height = metadata.ImageHeight;
        int across = DngUncompressedDecoder.Across(width, layout);
        ushort[]? buffer = null;
        bool extraMode = false;
        try
        {
            for (int tile = 0; tile < structure.RawStrips.Count; tile++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ByteRange range = structure.RawStrips[tile];
                int tileRow = tile / across;
                int x0 = tile % across * layout.Width, y0 = tileRow * layout.Height;
                int cropWidth = Math.Min(layout.Width, width - x0), cropHeight = Math.Min(layout.Height, height - y0);
                int codedRows = CodedRows(layout, height, tileRow);
                long samples = (long)layout.Width * codedRows;

                LosslessJpegFrame frame = LosslessJpegDecoder.ReadHeader(source, range.Offset, range.Length);
                if (frame.SampleCount != samples)
                {
                    throw new CorruptRawFileException($"A JPEG stream holds {frame.SampleCount} samples and its strip or tile has {samples}", range.Offset);
                }

                // A strip, or a tile as wide as the image and not padded at the bottom, is decoded where it belongs; any other is decoded
                // at its full size and cropped.
                bool direct = layout.Width == width && codedRows == cropHeight;
                Span<ushort> target;
                if (direct)
                {
                    target = destination.Slice(y0 * width, (int)samples);
                }
                else
                {
                    buffer ??= ArrayPool<ushort>.Shared.Rent((int)samples);
                    if (buffer.Length < samples)
                    {
                        ArrayPool<ushort>.Shared.Return(buffer);
                        buffer = ArrayPool<ushort>.Shared.Rent((int)samples);
                    }

                    target = buffer.AsSpan(0, (int)samples);
                }

                // The decoder reads inside the range only: a stream that does not end in it is corrupt.
                LosslessJpegDecoder.Decode(source, range.Offset, range.Length, target, ref extraMode, cancellationToken);

                for (int r = 0; r < cropHeight; r++)
                {
                    Span<ushort> row = destination.Slice(((y0 + r) * width) + x0, cropWidth);
                    if (!direct)
                    {
                        target.Slice(r * layout.Width, cropWidth).CopyTo(row);
                    }

                    Finish(row, structure.LinearizationTable, structure.StoredBitsPerSample);
                }
            }
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<ushort>.Shared.Return(buffer);
            }
        }
    }

    // Strips are coded with the rows they hold, tiles at their full height.
    private static int CodedRows(RawDataLayout layout, int imageHeight, int tileRow) =>
        layout.Tiled ? layout.Height : Math.Min(layout.Height, imageHeight - (tileRow * layout.Height));

    // The samples are the linear values of the table or, without a table, must fit the bits of the image.
    private static void Finish(Span<ushort> row, ushort[]? table, int bits)
    {
        if (table is not null)
        {
            DngUncompressedDecoder.Linearize(table, row);
            return;
        }

        if (bits >= 16)
        {
            return;
        }

        uint all = 0;
        foreach (ushort sample in row)
        {
            all |= sample;
        }

        if ((all >> bits) != 0)
        {
            throw new CorruptRawFileException("A sample of the raw image does not fit its sample size");
        }
    }
}
