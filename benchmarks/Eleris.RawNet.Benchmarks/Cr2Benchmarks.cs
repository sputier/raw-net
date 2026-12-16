using BenchmarkDotNet.Attributes;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Benchmarks;

/// <summary>
/// Decoding the raw image of a Canon CR2 file into a buffer that is reused: a synthetic file of the size of an 18 megapixel body
/// (5344 x 3516 samples, 14 bits, 2 components, smooth content with noise), in three slices or in one, and the first CR2 file
/// of the folder named by RAWNET_SAMPLES_DIR (read only) when there is one.
/// </summary>
[MemoryDiagnoser]
public class Cr2Benchmarks
{
    private const int Width = 5344, Height = 3516;

    private RawFile? _synthetic;
    private RawFile? _real;
    private ushort[] _buffer = [];
    private ushort[] _realBuffer = [];

    [Params(true, false)]
    public bool Sliced { get; set; }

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

        _synthetic = RawFile.Open(SyntheticCr2.Build(new SyntheticCr2Options { Width = Width, Height = Height, Samples = samples, Slices = Sliced ? [2, 1728, 1888] : null, SensorInfo = [34, Width, Height, 1, 1, 0, 0, Width - 1, Height - 1, 0, 0, 0, 0] }));
        _buffer = new ushort[samples.Length];

        string? directory = Environment.GetEnvironmentVariable("RAWNET_SAMPLES_DIR");
        string? path = !string.IsNullOrEmpty(directory) && Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory).Where(f => f.EndsWith(".cr2", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).FirstOrDefault()
            : null;
        if (path is not null)
        {
            _real = RawFile.Open(path);
            _realBuffer = new ushort[_real.Metadata.ImageWidth * _real.Metadata.ImageHeight];
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _synthetic?.Dispose();
        _real?.Dispose();
    }

    [Benchmark]
    public int SyntheticIntoBuffer() => _synthetic!.Decode(_buffer);

    [Benchmark]
    public int RealIntoBuffer() => _real is null ? 0 : _real.Decode(_realBuffer);
}
