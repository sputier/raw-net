using Xunit.Abstractions;

namespace Eleris.RawNet.Tests;

public class DngRealFileTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void Every_real_dng_opens_and_decodes_or_is_refused_with_a_typed_exception()
    {
        string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
        Skip.If(string.IsNullOrEmpty(directory) || !Directory.Exists(directory), "RAWNET_SAMPLES_DIR is not set to a folder.");
        string[] files = [.. Directory.EnumerateFiles(directory!).Where(f => f.EndsWith(".dng", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
        Skip.If(files.Length == 0, "No .dng file in RAWNET_SAMPLES_DIR.");

        int decoded = 0, refused = 0, jpegDecoded = 0;
        ushort[] mosaic = [];
        for (int index = 0; index < files.Length; index++)
        {
            byte[] head = new byte[4];
            using (FileStream stream = File.OpenRead(files[index]))
            {
                stream.ReadExactly(head);
            }

            if (!(head[0] == 'I' && head[1] == 'I') && !(head[0] == 'M' && head[1] == 'M'))
            {
                // A file with the extension of a DNG that is not a TIFF file (a JPEG, for instance) is refused with the typed exception.
                Assert.Throws<UnsupportedFormatException>(() => RawFile.Open(files[index]));
                output.WriteLine($"#{index}: not a TIFF file, refused");
                refused++;
                continue;
            }

            using RawFile raw = RawFile.Open(files[index]);
            RawMetadata m = raw.Metadata;
            Assert.Equal(RawMediaTypes.AdobeDng, m.MediaType);
            Assert.InRange(m.ActiveArea.Left, 0, m.ImageWidth - 1);
            Assert.InRange(m.ActiveArea.Right, 1, m.ImageWidth);
            Assert.InRange(m.ActiveArea.Bottom, 1, m.ImageHeight);
            Assert.NotNull(m.WhiteLevel);
            foreach (RawPreview preview in raw.Previews)
            {
                byte[] jpeg = raw.ReadPreviewJpeg(preview);
                Assert.Equal(0xFF, jpeg[0]);
            }

            string label = $"#{index} {m.ImageWidth}x{m.ImageHeight} {m.BitsPerSample}b compression {m.CompressionCode} cfa {m.CfaPattern}";
            int count = m.ImageWidth * m.ImageHeight;
            if (mosaic.Length < count)
            {
                mosaic = new ushort[count];
            }

            try
            {
                Assert.Equal(count, raw.Decode(mosaic));
                int max = 0;
                foreach (ushort sample in mosaic.AsSpan(0, count))
                {
                    max = Math.Max(max, sample);
                }

                Assert.InRange(max, 1, (1 << m.BitsPerSample) - 1);
                AssertGreensAgree(mosaic.AsSpan(0, count), m);
                if (m.Compression == RawCompression.Jpeg)
                {
                    jpegDecoded++;
                }

                output.WriteLine($"{label}: decoded, max {max}, white {m.WhiteLevel}, black {m.BlackLevel}, area {m.ActiveArea}, wb {m.WhiteBalance}");
                decoded++;
            }
            catch (UnsupportedCompressionException ex)
            {
                Assert.NotEqual(RawCompression.Uncompressed, m.Compression);
                output.WriteLine($"{label}: compression refused ({ex.Message})");
                refused++;
            }
            catch (UnsupportedFormatException ex)
            {
                output.WriteLine($"{label}: format refused ({ex.Message})");
                refused++;
            }
        }

        Assert.True(decoded > 0, "No file decoded.");
        Assert.True(jpegDecoded > 0, "No lossless JPEG file decoded.");
        output.WriteLine($"{decoded} decoded, {refused} refused");
    }

    // On a real scene the two green photosites of a 2 x 2 block have about the same mean: a wrong pattern phase, a misplaced
    // tile or a wrong sample size shows here. Only the central part of the image is looked at.
    private static void AssertGreensAgree(ReadOnlySpan<ushort> mosaic, RawMetadata m)
    {
        if (m.CfaPattern == CfaPattern.Unknown)
        {
            return;
        }

        int width = m.ImageWidth, height = m.ImageHeight;
        double[] sum = new double[4];
        long count = 0;
        for (int y = height / 4; y < (height / 4 * 3) - 1; y++)
        {
            for (int x = width / 4; x < (width / 4 * 3) - 1; x++)
            {
                sum[((y & 1) << 1) | (x & 1)] += mosaic[(y * width) + x];
                if ((x & 1) == 0 && (y & 1) == 0)
                {
                    count++;
                }
            }
        }

        // Positions: 0 top left, 1 top right, 2 bottom left, 3 bottom right.
        (int a, int b) = m.CfaPattern is CfaPattern.Rggb or CfaPattern.Bggr ? (1, 2) : (0, 3);
        double greenA = sum[a] / count, greenB = sum[b] / count;
        Assert.True(Math.Abs(greenA - greenB) <= 0.08 * Math.Max(greenA, greenB), $"greens {greenA:F0} and {greenB:F0}");
    }
}
