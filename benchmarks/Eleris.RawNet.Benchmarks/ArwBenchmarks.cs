using BenchmarkDotNet.Attributes;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Benchmarks;

/// <summary>
/// Decoding the raw image of a Sony ARW file into a buffer that is reused: a synthetic block-format file of 24 million pixels,
/// and (with RAWNET_SAMPLES_DIR naming a read only folder of .arw files) the first real file of the block format and the first
/// real file of the lossless format. A kind without a file does nothing.
/// </summary>
[MemoryDiagnoser]
public class ArwBenchmarks
{
    private RawFile? _file;
    private ushort[] _buffer = [];

    public enum Source
    {
        SyntheticBlocks,
        RealBlocks,
        RealLossless,
    }

    [Params(Source.SyntheticBlocks, Source.RealBlocks, Source.RealLossless)]
    public Source Kind { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        if (Kind == Source.SyntheticBlocks)
        {
            var random = new Random(1);
            ushort[] values = new ushort[6048 * 4024];
            int level = 800;
            for (int i = 0; i < values.Length; i++)
            {
                level = Math.Clamp(level + random.Next(-12, 13), 0, 2047);
                values[i] = (ushort)level;
            }

            _file = RawFile.Open(SyntheticArw.Build(new SyntheticArwOptions { Width = 6048, Height = 4024, Values = values }));
        }
        else
        {
            string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
            int code = Kind == Source.RealBlocks ? 32767 : 7;
            string? path = string.IsNullOrEmpty(directory) || !Directory.Exists(directory)
                ? null
                : Directory.EnumerateFiles(directory, "*.arw").Order(StringComparer.Ordinal).FirstOrDefault(f => CompressionOf(f) == code);
            if (path is not null)
            {
                _file = RawFile.Open(path);
            }
        }

        if (_file is not null)
        {
            _buffer = new ushort[_file.Metadata.ImageWidth * _file.Metadata.ImageHeight];
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _file?.Dispose();

    [Benchmark]
    public int IntoBuffer() => _file is null ? 0 : _file.Decode(_buffer);

    private static int CompressionOf(string path)
    {
        try
        {
            // The block format is the one whose raw strip holds a byte per pixel: it decodes.
            using RawFile file = RawFile.Open(path);
            if (file.Metadata.CompressionCode == 32767)
            {
                file.Decode(new ushort[file.Metadata.ImageWidth * file.Metadata.ImageHeight]);
            }

            return file.Metadata.CompressionCode;
        }
        catch (RawException)
        {
            return -1;
        }
    }
}
