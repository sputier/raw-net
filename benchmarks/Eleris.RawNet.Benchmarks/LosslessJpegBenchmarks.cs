using BenchmarkDotNet.Attributes;
using Eleris.RawNet.Internal;
using Eleris.RawNet.Tests.Synthetic;

namespace Eleris.RawNet.Benchmarks;

/// <summary>
/// Decoding a synthetic lossless JPEG frame of 24 million samples (3000 x 4000 pixels of 2 components, 14 bits, smooth content
/// with noise) from memory into a buffer that is reused.
/// </summary>
[MemoryDiagnoser]
public class LosslessJpegBenchmarks
{
    private const int Width = 3000, Height = 4000, Components = 2;

    private byte[] _stream = [];
    private ByteSource? _source;
    private ushort[] _buffer = [];

    [Params(1, 6)]
    public int Predictor { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(1);
        ushort[] samples = new ushort[Width * Height * Components];
        int level = 1 << 12;
        for (int i = 0; i < samples.Length; i++)
        {
            level = Math.Clamp(level + random.Next(-24, 25), 0, (1 << 14) - 1);
            samples[i] = (ushort)level;
        }

        _stream = LosslessJpegEncoder.Encode(samples, Width, Height, Components, 14, new LosslessJpegOptions { Predictor = Predictor });
        _source = ByteSource.FromMemory(_stream);
        _buffer = new ushort[samples.Length];
    }

    [GlobalCleanup]
    public void Cleanup() => _source?.Dispose();

    [Benchmark]
    public long Decode() => LosslessJpegDecoder.Decode(_source!, 0, _stream.Length, _buffer, CancellationToken.None);
}
