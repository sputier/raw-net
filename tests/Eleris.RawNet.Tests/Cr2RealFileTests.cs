using Eleris.RawNet.Internal;
using Xunit.Abstractions;

namespace Eleris.RawNet.Tests;

public class Cr2RealFileTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void Every_real_cr2_opens_and_decodes_to_a_smooth_mosaic_or_is_refused_with_a_typed_exception()
    {
        string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
        Skip.If(string.IsNullOrEmpty(directory) || !Directory.Exists(directory), "RAWNET_SAMPLES_DIR is not set to a folder.");
        string[] files = [.. Directory.EnumerateFiles(directory!).Where(f => f.EndsWith(".cr2", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
        Skip.If(files.Length == 0, "No .cr2 file in RAWNET_SAMPLES_DIR.");

        int known = 0, decoded = 0, converted = 0, refused = 0, notCr2 = 0;
        ushort[] mosaic = [];
        for (int index = 0; index < files.Length; index++)
        {
            byte[] bytes = File.ReadAllBytes(files[index]);
            if (bytes.Length < 12 || !((bytes[0] == 'I' && bytes[1] == 'I') || (bytes[0] == 'M' && bytes[1] == 'M')))
            {
                // A file with the extension of a CR2 that is not a TIFF file at all is refused with the typed exception.
                Assert.Throws<UnsupportedFormatException>(() => RawFile.Open(files[index]));
                output.WriteLine($"#{index}: not a TIFF file, refused");
                notCr2++;
                continue;
            }

            using RawFile raw = RawFile.Open(files[index]);
            RawMetadata m = raw.Metadata;
            if (m.MediaType != RawMediaTypes.CanonCr2)
            {
                // A file of another format with the extension of a CR2 is read by its own reader.
                output.WriteLine($"#{index}: {m.MediaType}");
                converted++;
                continue;
            }

            Assert.Equal("Canon", m.Make);
            Assert.InRange(m.ActiveArea.Left, 0, m.ImageWidth - 1);
            Assert.InRange(m.ActiveArea.Right, 1, m.ImageWidth);
            Assert.InRange(m.ActiveArea.Bottom, 1, m.ImageHeight);
            Assert.NotEmpty(raw.Previews);
            foreach (RawPreview preview in raw.Previews)
            {
                Assert.Equal(0xFF, raw.ReadPreviewJpeg(preview)[0]);
            }

            string label = $"#{index} {m.ImageWidth}x{m.ImageHeight} {m.BitsPerSample}b cfa {m.CfaPattern} wb {(m.WhiteBalance is { } wb ? $"{wb.Red:F2}/{wb.Blue:F2}" : "none")}";
            int count = m.ImageWidth * m.ImageHeight;
            RawStructure structure = new RawStructureReader().Read(ByteSource.FromMemory(bytes));
            if (structure.NotDecodableReason is not null)
            {
                // sRAW and mRAW: YCbCr, not a mosaic.
                Assert.Throws<UnsupportedFormatException>(() => raw.Decode());
                Assert.Throws<UnsupportedFormatException>(() => raw.Decode(new ushort[count]));
                output.WriteLine($"{label}: not a mosaic, decoding refused");
                refused++;
                continue;
            }

            if (mosaic.Length < count)
            {
                mosaic = new ushort[count];
            }

            Assert.Equal(count, raw.Decode(mosaic));
            CheckMosaic(mosaic, m, bytes, label);
            decoded++;
            known += m.CfaPattern == CfaPattern.Unknown ? 0 : 1;
        }

        output.WriteLine($"decoded {decoded} ({known} with a known pattern), refused {refused}, other format {converted}, not TIFF {notCr2}");
        Assert.True(decoded > 0, "No file decoded.");
    }

    private void CheckMosaic(ushort[] mosaic, RawMetadata m, byte[] bytes, string label)
    {
        int w = m.ImageWidth;
        RawRectangle a = m.ActiveArea;
        int max = 0;
        foreach (ushort sample in mosaic.AsSpan(0, w * m.ImageHeight))
        {
            max = Math.Max(max, sample);
        }

        Assert.InRange(max, 1, (1 << m.BitsPerSample) - 1);

        // The JPEG stream ends inside its strip, and does not leave much of it unused.
        RawStructure structure = new RawStructureReader().Read(ByteSource.FromMemory(bytes));
        long used = Cr2Decoder.Decode(ByteSource.FromMemory(bytes), structure, mosaic, CancellationToken.None);
        long strip = structure.RawStrips[0].Length;
        Assert.InRange(used, 1, strip);
        Assert.True(strip - used < 4096, $"{strip - used} bytes of the strip are not used");

        // The two greens of a block have near-equal means: they are the photosites on the diagonal the pattern names.
        double[] sum = new double[4];
        long[] n = new long[4];
        for (int y = a.Top + 16; y < a.Bottom - 16; y++)
        {
            for (int x = a.Left + 16; x < a.Right - 16; x++)
            {
                int phase = ((y & 1) << 1) | (x & 1);
                sum[phase] += mosaic[(y * w) + x];
                n[phase]++;
            }
        }

        double[] mean = [sum[0] / n[0], sum[1] / n[1], sum[2] / n[2], sum[3] / n[3]];
        double diagonal = mean[0] / mean[3], anti = mean[1] / mean[2];
        bool diagonalGreens = Math.Abs(Math.Log(diagonal)) < Math.Abs(Math.Log(anti));
        (int g1, int g2) = diagonalGreens ? (0, 3) : (1, 2);
        double greens = mean[g1] / mean[g2];
        Assert.InRange(greens, 0.97, 1.03);
        if (m.CfaPattern != CfaPattern.Unknown)
        {
            // A pattern that is given must put the greens where they were found.
            Assert.Equal(diagonalGreens, m.CfaPattern is CfaPattern.Gbrg or CfaPattern.Grbg);
        }

        // The image is smooth, also across the borders of the slices: a slice put in the wrong place shows as a step.
        Cr2RawLayout layout = structure.Cr2!.Value;
        double typical = MeanStep(mosaic, w, a, a.Left + 16, a.Right - 16);
        double worst = 0;
        for (int slice = 1, column = layout.SliceWidth; slice < layout.SliceCount; slice++, column += layout.SliceWidth)
        {
            if (column > a.Left + 16 && column < a.Right - 16)
            {
                worst = Math.Max(worst, MeanStep(mosaic, w, a, column, column + 1));
            }
        }

        double level = (mean[g1] + mean[g2]) / 2;
        Assert.True(typical < 0.3 * level, $"{label}: mean step {typical:F1} on level {level:F0}");
        Assert.True(worst < (3 * typical) + 1, $"{label}: step {worst:F1} at a border of slices, {typical:F1} elsewhere");
        output.WriteLine($"{label}: max {max}, greens {greens:F3}, step {typical:F1} ({worst:F1} at slice borders), strip left {strip - used}");
    }

    // The mean absolute difference between a sample and the next one of the same colour (two to the right), over columns [from, to).
    private static double MeanStep(ushort[] mosaic, int width, RawRectangle area, int from, int to)
    {
        double sum = 0;
        long count = 0;
        for (int y = area.Top + 16; y < area.Bottom - 16; y += 3)
        {
            for (int x = from; x < to; x++)
            {
                sum += Math.Abs(mosaic[(y * width) + x] - mosaic[(y * width) + x - 2]);
                count++;
            }
        }

        return sum / count;
    }
}
