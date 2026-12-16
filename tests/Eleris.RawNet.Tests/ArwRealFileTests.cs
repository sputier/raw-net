using Xunit.Abstractions;

namespace Eleris.RawNet.Tests;

public class ArwRealFileTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void Every_real_arw_opens_and_decodes_to_a_plausible_mosaic_or_is_refused_with_a_typed_exception()
    {
        string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
        Skip.If(string.IsNullOrEmpty(directory) || !Directory.Exists(directory), "RAWNET_SAMPLES_DIR is not set to a folder.");
        string[] files = [.. Directory.EnumerateFiles(directory!).Where(f => f.EndsWith(".arw", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
        Skip.If(files.Length == 0, "No .arw file in RAWNET_SAMPLES_DIR.");

        int decoded = 0, refused = 0;
        ushort[] mosaic = [];
        for (int index = 0; index < files.Length; index++)
        {
            RawFile raw;
            try
            {
                raw = RawFile.Open(files[index]);
            }
            catch (UnsupportedFormatException ex)
            {
                // The oldest bodies and the files that hold no colour filter array image.
                output.WriteLine($"#{index}: refused when opened ({ex.Message})");
                refused++;
                continue;
            }

            using (raw)
            {
                RawMetadata m = raw.Metadata;
                Assert.Equal(RawMediaTypes.SonyArw, m.MediaType);
                Assert.Equal("SONY", m.Make, ignoreCase: true);
                Assert.NotEmpty(raw.Previews);
                foreach (RawPreview preview in raw.Previews)
                {
                    byte[] jpeg = raw.ReadPreviewJpeg(preview);
                    Assert.Equal(0xFF, jpeg[0]);
                    Assert.Equal(0xD8, jpeg[1]);
                }

                string label = $"#{index} {m.ImageWidth}x{m.ImageHeight} {m.BitsPerSample}b compression {m.CompressionCode}";
                int count = m.ImageWidth * m.ImageHeight;
                if (mosaic.Length < count)
                {
                    mosaic = new ushort[count];
                }

                try
                {
                    Assert.Equal(count, raw.Decode(mosaic));
                }
                catch (UnsupportedCompressionException ex)
                {
                    output.WriteLine($"{label}: refused ({ex.Message})");
                    refused++;
                    continue;
                }

                CheckMosaic(m, mosaic.AsSpan(0, count), label);
                decoded++;
            }
        }

        Assert.True(decoded > 0, "No file decoded.");
        output.WriteLine($"{decoded} decoded, {refused} refused");
    }

    private void CheckMosaic(RawMetadata m, ReadOnlySpan<ushort> mosaic, string label)
    {
        int w = m.ImageWidth, h = m.ImageHeight;
        Assert.Equal(CfaPattern.Rggb, m.CfaPattern);

        int max = 0, min = int.MaxValue;
        foreach (ushort sample in mosaic)
        {
            max = Math.Max(max, sample);
            min = Math.Min(min, sample);
        }

        // Samples in range, and almost none far below the black level the file gives inside the active area (noise goes a little below it; some bodies fill what lies outside the area with zeros).
        Assert.InRange(max, 1, (1 << m.BitsPerSample) - 1);
        RawRectangle area = m.ActiveArea;
        if (m.BlackLevel is { } black)
        {
            int low = 0;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                foreach (ushort sample in mosaic.Slice((y * w) + area.Left, area.Width))
                {
                    if (sample < black.TopLeft - 128)
                    {
                        low++;
                    }
                }
            }

            Assert.True(low < area.Width * area.Height / 10_000, $"{low} samples are far below the black level");
        }

        // The two greens of a 2 x 2 block have the same mean, so the pattern phase is the declared one.
        double[] sums = new double[4];
        double neighbours = 0;
        long n = 0;
        int top = area.Top + 100, left = area.Left + 100, bottom = area.Bottom - 100, right = area.Right - 102;
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                sums[((y & 1) * 2) + (x & 1)] += mosaic[(y * w) + x];
                if ((x & 1) == 0)
                {
                    neighbours += Math.Abs(mosaic[(y * w) + x] - mosaic[(y * w) + x + 2]);
                    n++;
                }
            }
        }

        double quarter = (double)(bottom - top) * (right - left) / 4;
        double r = sums[0] / quarter, g1 = sums[1] / quarter, g2 = sums[2] / quarter, b = sums[3] / quarter;
        double mean = (r + g1 + g2 + b) / 4;
        Assert.InRange(Math.Abs(g1 - g2) / ((g1 + g2) / 2), 0, 0.02);

        // A smooth image: a sample is near the next one of its colour.
        double roughness = neighbours / n / mean;
        output.WriteLine($"{label}: min {min} max {max} means {r:F0} {g1:F0} {g2:F0} {b:F0} roughness {roughness:F3} area {m.ActiveArea.Left},{m.ActiveArea.Top} {m.ActiveArea.Width}x{m.ActiveArea.Height} black {m.BlackLevel?.TopLeft} white {m.WhiteLevel} wb {m.WhiteBalance?.Red:F2}/{m.WhiteBalance?.Blue:F2}");
        Assert.InRange(roughness, 0, 0.5);
    }
}
