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

        // Two rows of the raster are all the decoder keeps; every row is put in the columns of its slices as soon as it is decoded.
        ushort[] work = ArrayPool<ushort>.Shared.Rent(checked(2 * layout.RasterWidth));
        try
        {
            var sink = new SliceWriter(destination[..count], layout, height);
            bool extraMode = false;
            long used = LosslessJpegDecoder.Decode(source, layout.Offset, layout.Length, work, ref sink, ref extraMode, cancellationToken);
            if (sink.Or >= limit)
            {
                throw new CorruptRawFileException("The raw image holds a sample out of range", null);
            }

            return used;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(work);
        }
    }

    /// <summary>Puts the rows of the raster in the image: the raster is the slices one after the other, each one row after row.</summary>
    private ref struct SliceWriter : IRasterRowSink
    {
        private readonly Span<ushort> _image;
        private readonly Cr2RawLayout _layout;
        private readonly int _height;

        public SliceWriter(Span<ushort> image, Cr2RawLayout layout, int height)
        {
            _image = image;
            _layout = layout;
            _height = height;
        }

        /// <summary>The bits of all the samples that were written.</summary>
        public uint Or;

        public static bool Active => true;

        public void Write(int row, ReadOnlySpan<ushort> samples)
        {
            int width = _layout.RasterWidth;
            long flat = (long)row * width;
            int position = 0;
            uint or = 0;
            foreach (ushort sample in samples)
            {
                or |= sample;
            }

            Or |= or;
            while (position < samples.Length)
            {
                // The slice the sample belongs to, and where it is in it.
                long sliceSize = (long)_layout.SliceWidth * _height;
                int slice = (int)Math.Min(flat / sliceSize, _layout.SliceCount - 1);
                int sliceWidth = slice == _layout.SliceCount - 1 ? _layout.LastSliceWidth : _layout.SliceWidth;
                long inside = flat - (slice * sliceSize);
                int imageRow = (int)(inside / sliceWidth), column = (int)(inside % sliceWidth);
                int run = Math.Min(sliceWidth - column, samples.Length - position);
                samples.Slice(position, run).CopyTo(_image.Slice((imageRow * width) + (slice * _layout.SliceWidth) + column, run));
                position += run;
                flat += run;
            }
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
