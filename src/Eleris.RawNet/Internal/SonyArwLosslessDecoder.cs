using System.Buffers;

namespace Eleris.RawNet.Internal;

/// <summary>
/// Decodes the lossless variant of Sony ARW files (TIFF compression 7, in tiles). The facts of the format it relies on, observed
/// on camera files:
/// <list type="bullet">
/// <item>The raw image is cut in tiles (tags 322 to 325), whose size is 512 by 512 and whose offsets and byte counts are listed
/// row by row of tiles. A tile on the right or at the bottom of the image is stored whole and the part outside the image is
/// dropped.</item>
/// <item>Each tile is a lossless JPEG stream (ITU-T T.81 process 14, predictor 1) of four components of the precision of the
/// samples, whose frame is half the width and half the height of the tile.</item>
/// <item>The four components of a pixel of the frame are the four photosites of a 2 x 2 block of the tile, in reading order: the
/// top-left, top-right, bottom-left and bottom-right samples of the block.</item>
/// </list>
/// The decoded values are the samples: no curve is applied.
/// </summary>
internal static class SonyArwLosslessDecoder
{
    private const int Components = 4;
    private const int MaxTileSide = 4096;
    private const int MaxTileSamples = 1 << 22;

    /// <summary>Checks that the tiles can be decoded, before anything is allocated for the image.</summary>
    public static void Check(RawStructure structure)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        if (layout.Width is < 2 or > MaxTileSide || layout.Height is < 2 or > MaxTileSide || (layout.Width | layout.Height) % 2 != 0 || (long)layout.Width * layout.Height > MaxTileSamples)
        {
            throw new UnsupportedFormatException("The tiles of the raw image have a size the library does not decode.");
        }

        if (metadata.BitsPerSample is < 2 or > 16)
        {
            throw new UnsupportedFormatException($"Lossless compressed samples of {metadata.BitsPerSample} bits are not decoded.");
        }

        if (metadata.CfaPattern == CfaPattern.Unknown)
        {
            throw new UnsupportedFormatException("The colour filter pattern of the raw image is not a 2 x 2 pattern of red, green and blue.");
        }

        long across = Across(metadata.ImageWidth, layout), down = Down(metadata.ImageHeight, layout);
        if ((long)metadata.ImageWidth * metadata.ImageHeight > Array.MaxLength || structure.RawStrips.Count != across * down)
        {
            throw new CorruptRawFileException("The tiles of the raw image do not match its size");
        }

        ByteRange[] sorted = [.. structure.RawStrips];
        Array.Sort(sorted, static (a, b) => a.Offset.CompareTo(b.Offset));
        long end = 0;
        foreach (ByteRange tile in sorted)
        {
            if (tile.Length > 0 && tile.Offset < end)
            {
                throw new CorruptRawFileException("The tiles of the raw image overlap", tile.Offset);
            }

            end = Math.Max(end, tile.Offset + tile.Length);
        }

        // Every sample takes at least one bit: a tile too short for the part of it that lies in the image cannot be a valid one, and the image cannot be larger than what its tiles can hold.
        for (int i = 0; i < structure.RawStrips.Count; i++)
        {
            long x0 = i % across * layout.Width, y0 = i / across * layout.Height;
            long samples = Math.Min(layout.Width, metadata.ImageWidth - x0) * Math.Min(layout.Height, metadata.ImageHeight - y0);
            if (structure.RawStrips[i].Length * 8 < samples)
            {
                throw new CorruptRawFileException($"A tile of the raw image holds {structure.RawStrips[i].Length} bytes, too few for its {samples} samples", structure.RawStrips[i].Offset);
            }
        }
    }

    public static void Decode(ByteSource source, RawStructure structure, Span<ushort> destination, CancellationToken cancellationToken)
    {
        RawMetadata metadata = structure.Metadata;
        RawDataLayout layout = structure.Layout;
        int width = metadata.ImageWidth, height = metadata.ImageHeight;
        int across = Across(width, layout);
        int frameWidth = layout.Width / 2, frameHeight = layout.Height / 2;
        ushort[] samples = ArrayPool<ushort>.Shared.Rent(layout.Width * layout.Height);
        try
        {
            for (int tile = 0; tile < structure.RawStrips.Count; tile++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ByteRange range = structure.RawStrips[tile];
                LosslessJpegFrame frame = LosslessJpegDecoder.ReadHeader(source, range.Offset, range.Length);
                if (frame.Width != frameWidth || frame.Height != frameHeight || frame.Components != Components || frame.Precision != metadata.BitsPerSample)
                {
                    throw new CorruptRawFileException("A tile of the raw image does not have the frame the file announces", range.Offset);
                }

                LosslessJpegDecoder.Decode(source, range.Offset, range.Length, samples.AsSpan(0, layout.Width * layout.Height), cancellationToken);
                Place(samples, frameWidth, frameHeight, destination, width, height, tile % across * layout.Width, tile / across * layout.Height);
            }
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(samples);
        }
    }

    // The four components of the pixel (r, c) of the frame are the photosites (2r, 2c), (2r, 2c + 1), (2r + 1, 2c) and (2r + 1, 2c + 1) of the tile.
    private static void Place(ushort[] samples, int frameWidth, int frameHeight, Span<ushort> destination, int width, int height, int x0, int y0)
    {
        int columns = Math.Min(frameWidth, (width - x0 + 1) / 2);
        for (int r = 0; r < frameHeight; r++)
        {
            int top = y0 + (2 * r);
            if (top >= height)
            {
                break;
            }

            bool hasBottom = top + 1 < height;
            ReadOnlySpan<ushort> source = samples.AsSpan(r * frameWidth * Components, frameWidth * Components);
            Span<ushort> upper = destination.Slice((top * width) + x0, Math.Min(2 * frameWidth, width - x0));
            Span<ushort> lower = hasBottom ? destination.Slice(((top + 1) * width) + x0, upper.Length) : default;
            for (int c = 0; c < columns; c++)
            {
                upper[2 * c] = source[c * Components];
                if ((2 * c) + 1 < upper.Length)
                {
                    upper[(2 * c) + 1] = source[(c * Components) + 1];
                }

                if (hasBottom)
                {
                    lower[2 * c] = source[(c * Components) + 2];
                    if ((2 * c) + 1 < lower.Length)
                    {
                        lower[(2 * c) + 1] = source[(c * Components) + 3];
                    }
                }
            }
        }
    }

    private static int Across(int width, RawDataLayout layout) => (int)(((long)width + layout.Width - 1) / layout.Width);

    private static int Down(int height, RawDataLayout layout) => (int)(((long)height + layout.Height - 1) / layout.Height);
}
