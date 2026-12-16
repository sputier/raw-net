using Eleris.RawNet.Internal;

namespace Eleris.RawNet.Tests;

public class NikonRealFileTests
{
    [SkippableFact]
    public void Every_real_file_is_decoded_to_a_smooth_image_in_range_or_refused_with_a_raw_exception()
    {
        string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
        Skip.If(string.IsNullOrEmpty(directory) || !Directory.Exists(directory), "RAWNET_SAMPLES_DIR is not set to a folder.");
        int limit = int.Parse(Environment.GetEnvironmentVariable("RAWNET_SAMPLES_LIMIT") ?? "10", System.Globalization.CultureInfo.InvariantCulture);
        string[] files = [.. Directory.EnumerateFiles(directory!, "*.NEF").Order(StringComparer.Ordinal).Take(limit)];
        Skip.If(files.Length == 0, "No .NEF file in RAWNET_SAMPLES_DIR.");

        ushort[] mosaic = [];
        int decoded = 0, truncated = 0;
        foreach (string path in files)
        {
            RawFile raw;
            try
            {
                raw = RawFile.Open(path);
            }
            catch (Exception ex) when (ex is UnsupportedFormatException or UnsupportedCameraException)
            {
                continue;
            }

            using (raw)
            {
                RawMetadata metadata = raw.Metadata;
                int count = metadata.ImageWidth * metadata.ImageHeight;
                if (mosaic.Length < count)
                {
                    mosaic = new ushort[count];
                }

                try
                {
                    Assert.Equal(count, raw.Decode(mosaic));
                }
                catch (Exception ex) when (ex is UnsupportedCompressionException or UnsupportedFormatException || (ex is CorruptRawFileException && ex.Message.Contains("beyond the end of its strips", StringComparison.Ordinal)))
                {
                    if (ex is CorruptRawFileException)
                    {
                        truncated++;
                    }

                    // A kind of file the library does not decode (small raw, high efficiency, a scrambled layout), or a stream cut a few bytes short of its end: refused, not decoded wrongly.
                    continue;
                }

                Assert.InRange(MaxOf(mosaic, count), 0, (1 << metadata.BitsPerSample) - 1);
                double roughness = Roughness(mosaic, metadata.ImageWidth, metadata.ImageHeight);
                Assert.True(roughness < 0.4, $"{Path.GetFileName(path)}: the image is not smooth ({roughness:F3}; random samples give 0.6 and more)");
                CheckStream(path, metadata, mosaic);
                decoded++;
            }
        }

        // Two files of the sample set are cut a few bytes before their last code: more than that is a regression of the decoder.
        Assert.True(truncated <= 2, $"{truncated} files are reported as ending beyond their strips");
        Skip.If(decoded == 0, "No file of the folder is decoded by the library.");
    }

    // The stream must end where the strip ends: some bodies pad the strip (a few thousand bytes in tens of megabytes).
    private static void CheckStream(string path, RawMetadata metadata, ushort[] mosaic)
    {
        if (metadata.Compression != RawCompression.NikonCompressed)
        {
            return;
        }

        using ByteSource source = ByteSource.FromHandle(File.OpenHandle(path));
        RawStructure structure = new NefStructureReader().Read(source);
        NikonCompressionHeader header = structure.CompressionHeader!.Value;
        long total = structure.RawStrips.Sum(s => s.Length);
        long used = header.IsLossless
            ? NikonLosslessDecoder.Decode(source, structure, header, mosaic, CancellationToken.None)
            : NikonLossyDecoder.Decode(source, structure, header, mosaic, CancellationToken.None);
        long left = total - used;
        Assert.True(left >= 0 && left <= Math.Max(8, total / 1000), $"{Path.GetFileName(path)}: {left} bytes of the strips are not used by the stream");
    }

    private static int MaxOf(ushort[] mosaic, int count)
    {
        int max = 0;
        foreach (ushort v in mosaic.AsSpan(0, count))
        {
            max = Math.Max(max, v);
        }

        return max;
    }

    /// <summary>The mean absolute difference between samples of the same colour, relative to their mean: small for a picture, large for noise.</summary>
    private static double Roughness(ushort[] mosaic, int width, int height)
    {
        double difference = 0, total = 0;
        for (int y = height / 4; y < height * 3 / 4; y += 3)
        {
            for (int x = width / 4; x < (width * 3 / 4) - 2; x++)
            {
                int a = mosaic[(y * width) + x], b = mosaic[(y * width) + x + 2];
                difference += Math.Abs(a - b);
                total += a;
            }
        }

        return difference / Math.Max(1, total);
    }
}
