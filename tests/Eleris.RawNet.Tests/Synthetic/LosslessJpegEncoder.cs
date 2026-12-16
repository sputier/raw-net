namespace Eleris.RawNet.Tests.Synthetic;

/// <summary>The shape of the Huffman table the encoder writes.</summary>
internal enum HuffmanShape
{
    /// <summary>The 17 categories have a code of 5 bits.</summary>
    Flat,

    /// <summary>Code lengths 2, 2, 3, 3, 4, 5... 16: exercises the codes longer than 10 bits.</summary>
    Skewed,
}

/// <summary>What the encoder writes besides the samples.</summary>
internal sealed class LosslessJpegOptions
{
    public int Predictor { get; init; } = 1;

    public int PointTransform { get; init; }

    /// <summary>Restart interval in pixels; 0 for none.</summary>
    public int RestartInterval { get; init; }

    /// <summary>One scan per component instead of one scan with all the components.</summary>
    public bool SeparateScans { get; init; }

    public HuffmanShape Shape { get; init; } = HuffmanShape.Flat;

    /// <summary>Components of odd index use table 1 (another table with the same codes, defined in another segment).</summary>
    public bool TwoTables { get; init; }

    /// <summary>Writes a different table 0 first and redefines it before the scan.</summary>
    public bool RedefineTables { get; init; }

    /// <summary>Writes application data and a comment before the frame, and a repeated FF before the markers.</summary>
    public bool Padding { get; init; }

    /// <summary>Writes 16 extra bits after a difference of category 16, as some camera files do (the standard writes none).</summary>
    public bool SixteenBitExtra { get; init; }

    /// <summary>Writes one more byte after the entropy-coded data of each scan and of each restart interval, as some camera files do.</summary>
    public bool ExtraByte { get; init; }
}

/// <summary>
/// A lossless JPEG encoder (ITU-T T.81 process 14) written from the standard, for tests and benchmarks. It follows the same
/// rules as the decoder only where the standard fixes them; the prediction of the first line of a restart interval is the one
/// documented on the decoder.
/// </summary>
internal static class LosslessJpegEncoder
{
    /// <summary>Encodes samples laid out row after row, the components of a pixel next to each other.</summary>
    public static byte[] Encode(ReadOnlySpan<ushort> samples, int width, int height, int components, int precision, LosslessJpegOptions? options = null)
    {
        options ??= new LosslessJpegOptions();
        if (samples.Length != (long)width * height * components)
        {
            throw new ArgumentException("Wrong number of samples", nameof(samples));
        }

        var output = new ByteWriter(samples.Length + 1024);
        output.Marker(0xD8);
        if (options.Padding)
        {
            output.Byte(0xFF);
            output.Segment(0xE0, [(byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
            output.Segment(0xFE, "a comment"u8);
            output.Segment(0xDB, new byte[65]); // a quantization table: skipped
        }

        // Frame header.
        byte[] frame = [(byte)precision, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)components];
        var frameList = new List<byte>(frame);
        for (int c = 0; c < components; c++)
        {
            frameList.AddRange([(byte)(c + 1), 0x11, 0]);
        }

        output.Segment(0xC3, [.. frameList]);

        int[] lengths = Lengths(options.Shape);
        if (options.RedefineTables)
        {
            output.Segment(0xC4, TableSegment(0, Lengths(options.Shape == HuffmanShape.Flat ? HuffmanShape.Skewed : HuffmanShape.Flat)));
        }

        output.Segment(0xC4, TableSegment(0, lengths));
        if (options.TwoTables)
        {
            output.Segment(0xC4, TableSegment(1, lengths));
        }

        if (options.RestartInterval > 0)
        {
            output.Segment(0xDD, [(byte)(options.RestartInterval >> 8), (byte)options.RestartInterval]);
        }

        var codes = Codes(lengths);
        int[][] scans = options.SeparateScans ? Enumerable.Range(0, components).Select(c => new[] { c }).ToArray() : [Enumerable.Range(0, components).ToArray()];
        foreach (int[] scan in scans)
        {
            var header = new List<byte> { (byte)scan.Length };
            foreach (int c in scan)
            {
                header.Add((byte)(c + 1));
                header.Add((byte)((options.TwoTables && (c & 1) == 1 ? 1 : 0) << 4));
            }

            header.AddRange([(byte)options.Predictor, 0, (byte)options.PointTransform]);
            output.Segment(0xDA, [.. header]);
            EncodeScan(output, samples, width, height, components, precision, options, scan, codes);
        }

        output.Marker(0xD9);
        return output.ToArray();
    }

    private static void EncodeScan(ByteWriter output, ReadOnlySpan<ushort> samples, int width, int height, int components, int precision, LosslessJpegOptions options, int[] scan, (int Length, int Code)[] codes)
    {
        int shift = options.PointTransform, stride = width * components;
        int initial = 1 << (precision - shift - 1);
        int intervalStart = 0, restartNumber = 0;
        int total = width * height;
        var bits = new BitWriter(output);
        for (int pixel = 0; pixel < total; pixel++)
        {
            if (options.RestartInterval > 0 && pixel > 0 && pixel % options.RestartInterval == 0)
            {
                bits.Flush();
                if (options.ExtraByte)
                {
                    output.Byte(0x55);
                }

                if (options.Padding)
                {
                    output.Byte(0xFF);
                }

                output.Marker((byte)(0xD0 + (restartNumber++ & 7)));
                intervalStart = pixel;
            }

            int x = pixel % width;
            foreach (int c in scan)
            {
                int at = (pixel * components) + c;
                int value = samples[at] >> shift;
                int prediction;
                if (pixel == intervalStart)
                {
                    prediction = initial;
                }
                else if (pixel - width - (x > 0 ? 1 : 0) < intervalStart)
                {
                    prediction = samples[at - components] >> shift;
                }
                else if (x == 0)
                {
                    prediction = samples[at - stride] >> shift;
                }
                else
                {
                    int a = samples[at - components] >> shift, b = samples[at - stride] >> shift, cc = samples[at - stride - components] >> shift;
                    prediction = options.Predictor switch
                    {
                        1 => a,
                        2 => b,
                        3 => cc,
                        4 => a + b - cc,
                        5 => a + ((b - cc) >> 1),
                        6 => b + ((a - cc) >> 1),
                        _ => (a + b) / 2,
                    };
                }

                int difference = ((value - prediction + 32768) & 0xFFFF) - 32768;
                int category = difference == -32768 ? 16 : difference == 0 ? 0 : 32 - int.LeadingZeroCount(Math.Abs(difference));
                (int length, int code) = codes[category];
                bits.Put(code, length);
                if (category is > 0 and < 16)
                {
                    bits.Put(difference > 0 ? difference : difference + (1 << category) - 1, category);
                }
                else if (category == 16 && options.SixteenBitExtra)
                {
                    bits.Put(0x5A5A, 16);
                }
            }
        }

        bits.Flush();
        if (options.ExtraByte)
        {
            output.Byte(0x55);
        }
    }

    /// <summary>Number of codes of each length 1 to 16, and the symbols (0 to 16 in order) are assigned by increasing length.</summary>
    private static int[] Lengths(HuffmanShape shape) => shape == HuffmanShape.Flat
        ? [.. Enumerable.Repeat(5, 17)]
        : [2, 2, 3, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

    private static byte[] TableSegment(int index, int[] lengths)
    {
        var segment = new List<byte> { (byte)index };
        for (int length = 1; length <= 16; length++)
        {
            segment.Add((byte)lengths.Count(l => l == length));
        }

        segment.AddRange(Enumerable.Range(0, 17).OrderBy(s => lengths[s]).ThenBy(s => s).Select(s => (byte)s));
        return [.. segment];
    }

    private static (int Length, int Code)[] Codes(int[] lengths)
    {
        var codes = new (int, int)[17];
        int code = 0;
        for (int length = 1; length <= 16; length++)
        {
            foreach (int symbol in Enumerable.Range(0, 17).Where(s => lengths[s] == length))
            {
                codes[symbol] = (length, code++);
            }

            code <<= 1;
        }

        return codes;
    }

    private sealed class ByteWriter(int capacity)
    {
        private byte[] _data = new byte[Math.Max(capacity, 16)];
        private int _count;

        public void Byte(byte value)
        {
            if (_count == _data.Length)
            {
                Array.Resize(ref _data, _data.Length * 2);
            }

            _data[_count++] = value;
        }

        public void Marker(byte code)
        {
            Byte(0xFF);
            Byte(code);
        }

        public void Segment(byte code, ReadOnlySpan<byte> payload)
        {
            Marker(code);
            int length = payload.Length + 2;
            Byte((byte)(length >> 8));
            Byte((byte)length);
            foreach (byte b in payload)
            {
                Byte(b);
            }
        }

        public byte[] ToArray() => _data.AsSpan(0, _count).ToArray();
    }

    /// <summary>Writes bits, most significant first, stuffing a 00 after every FF; pads the last byte with ones.</summary>
    private sealed class BitWriter(ByteWriter output)
    {
        private ulong _accumulator;
        private int _held;

        public void Put(int value, int count)
        {
            _accumulator = (_accumulator << count) | ((uint)value & ((1u << count) - 1));
            _held += count;
            while (_held >= 8)
            {
                byte b = (byte)(_accumulator >> (_held - 8));
                _held -= 8;
                output.Byte(b);
                if (b == 0xFF)
                {
                    output.Byte(0);
                }
            }
        }

        public void Flush()
        {
            if (_held > 0)
            {
                Put((1 << (8 - _held)) - 1, 8 - _held);
            }

            _accumulator = 0;
        }
    }
}
