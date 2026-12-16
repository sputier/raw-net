using System.Buffers;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the raw image of a Canon CR2 file: a lossless JPEG stream (see <see cref="LosslessJpegDecoder"/>) whose decoded raster
/// is cut in vertical slices (see <see cref="Cr2StructureReader"/> for the facts of the layout). The raster is the sequence of the
/// samples of the stream, row after row of its own width; the first slice takes its first <c>width of the slice * height</c>
/// samples, row after row, the second the next ones, and so on, each slice being a band of columns of the image.
/// </summary>
internal static class Cr2Decoder
{
    /// <summary>
    /// Decodes the image into <paramref name="destination"/> (the width times the height of the image samples). With one slice the
    /// stream is decoded in place; otherwise it is decoded into a buffer of the pool and the slices are copied to their columns.
    /// Returns the number of bytes of the strip the JPEG stream used.
    /// </summary>
    public static long Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken)
    {
        Cr2RawLayout layout = structure.Cr2!.Value;
        RawMetadata metadata = structure.Metadata;
        int width = metadata.ImageWidth, height = metadata.ImageHeight;
        int count = checked(width * height);

        // The stream is read again here: the frame must be the one the structure was built on.
        LosslessJpegFrame frame = LosslessJpegDecoder.ReadHeader(source, layout.Offset, layout.Length);
        if (frame.Width != layout.FrameWidth || frame.Height != layout.FrameHeight || frame.Components != layout.Components || frame.Precision != metadata.BitsPerSample)
        {
            throw new CorruptRawFileException("The JPEG frame of the raw image is not the one the file describes", layout.Offset);
        }

        uint limit = 1u << metadata.BitsPerSample;
        if (layout.SliceCount == 1)
        {
            long used = LosslessJpegDecoder.Decode(source, layout.Offset, layout.Length, destination[..count], cancellationToken);
            CheckRange(destination[..count], limit);
            return used;
        }

        ushort[] raster = ArrayPool<ushort>.Shared.Rent(count);
        try
        {
            long used = LosslessJpegDecoder.Decode(source, layout.Offset, layout.Length, raster.AsSpan(0, count), cancellationToken);
            CheckRange(raster.AsSpan(0, count), limit);
            int from = 0, column = 0;
            for (int slice = 0; slice < layout.SliceCount; slice++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int sliceWidth = slice == layout.SliceCount - 1 ? layout.LastSliceWidth : layout.SliceWidth;
                for (int row = 0; row < height; row++)
                {
                    raster.AsSpan(from + (row * sliceWidth), sliceWidth).CopyTo(destination.Slice((row * width) + column, sliceWidth));
                }

                from += sliceWidth * height;
                column += sliceWidth;
            }

            return used;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(raster);
        }
    }

    // A stream can decode to values the precision of the frame cannot hold: such a sample is damage.
    private static void CheckRange(ReadOnlySpan<ushort> samples, uint limit)
    {
        uint or = 0;
        foreach (ushort sample in samples)
        {
            or |= sample;
        }

        if (or >= limit)
        {
            throw new CorruptRawFileException("The raw image holds a sample out of range", null);
        }
    }
}
