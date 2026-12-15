using BenchmarkDotNet.Attributes;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Benchmarks;

/// <summary>
/// Decoding the raw image of a synthetic DNG of 6000 x 4000 pixels (24 megapixels, 14 bits, smooth content with noise, tiles of
/// 256 x 256, a linearization table) from memory into a buffer that is reused: uncompressed, and lossless JPEG with 2
/// components per pixel.
/// </summary>
[MemoryDiagnoser]
public class DngBenchmarks
{
    private const int Width = 6000, Height = 4000;

    private RawFile? _file;
    private ushort[] _buffer = [];

    [Params(1, 7)]
    public int Compression { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(1);
        ushort[] samples = new ushort[Width * Height];
        int level = 1 << 12;
        for (int i = 0; i < samples.Length; i++)
        {
            level = Math.Clamp(level + random.Next(-24, 25), 0, (1 << 14) - 1);
            samples[i] = (ushort)level;
        }

        byte[] file = SyntheticDng.Build(new SyntheticDngOptions
        {
            Width = Width,
            Height = Height,
            Bits = 14,
            Compression = Compression,
            JpegComponents = 2,
            Tiled = true,
            TileWidth = 256,
            TileHeight = 256,
            Samples = samples,
            LinearizationTable = [.. Enumerable.Range(0, 1 << 14).Select(i => (ushort)i)],
        });
        _file = RawFile.Open(file);
        _buffer = new ushort[samples.Length];
    }

    [GlobalCleanup]
    public void Cleanup() => _file?.Dispose();

    [Benchmark]
    public int IntoBuffer() => _file!.Decode(_buffer);
}
