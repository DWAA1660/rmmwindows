namespace LibraryRmm.Agent.LinuxDesktop;

/// <summary>
/// Small managed baseline JPEG encoder (JFIF, Huffman tables from ITU-T T.81 Annex K, AAN float DCT) for Linux screen
/// frames, so Linux endpoints need no libjpeg-turbo package. Input is 32-bit BGRX pixels; output is 4:2:0 (photos,
/// compact) or 4:4:4 (sharper text). Frames are encoded in memory only and never written to disk.
/// </summary>
internal sealed class JpegEncoder
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];
    private static readonly byte[] LuminanceQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];
    private static readonly byte[] ChrominanceQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    ];
    internal static readonly byte[] DcLuminanceBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    internal static readonly byte[] DcChrominanceBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    internal static readonly byte[] DcValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    internal static readonly byte[] AcLuminanceBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    internal static readonly byte[] AcLuminanceValues =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    ];
    internal static readonly byte[] AcChrominanceBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    internal static readonly byte[] AcChrominanceValues =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    ];
    private static readonly float[] AanScale = [1.0f, 1.387039845f, 1.306562965f, 1.175875602f, 1.0f, 0.785694958f, 0.541196100f, 0.275899379f];

    private readonly (ushort Code, byte Length)[] dcY = BuildHuffman(DcLuminanceBits, DcValues), acY = BuildHuffman(AcLuminanceBits, AcLuminanceValues);
    private readonly (ushort Code, byte Length)[] dcC = BuildHuffman(DcChrominanceBits, DcValues), acC = BuildHuffman(AcChrominanceBits, AcChrominanceValues);
    private readonly Dictionary<int, (byte[] Y, byte[] C, float[] FY, float[] FC)> tables = [];

    private static (ushort, byte)[] BuildHuffman(byte[] bits, byte[] values)
    {
        var table = new (ushort, byte)[256];
        int code = 0, index = 0;
        for (var length = 1; length <= 16; length++)
        {
            for (var count = 0; count < bits[length - 1]; count++) table[values[index++]] = ((ushort)code++, (byte)length);
            code <<= 1;
        }
        return table;
    }

    private (byte[] Y, byte[] C, float[] FY, float[] FC) Tables(int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        if (tables.TryGetValue(quality, out var cached)) return cached;
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        byte[] Scaled(byte[] source) => source.Select(value => (byte)Math.Clamp((value * scale + 50) / 100, 1, 255)).ToArray();
        var y = Scaled(LuminanceQuant); var c = Scaled(ChrominanceQuant);
        float[] Divisors(byte[] quant)
        {
            var result = new float[64];
            for (var row = 0; row < 8; row++)
                for (var column = 0; column < 8; column++)
                    result[row * 8 + column] = 1f / (quant[row * 8 + column] * AanScale[row] * AanScale[column] * 8f);
            return result;
        }
        return tables[quality] = (y, c, Divisors(y), Divisors(c));
    }

    /// <summary>Encodes a rectangle of a BGRX image (4 bytes per pixel, <paramref name="stride"/> bytes per row).</summary>
    public byte[] Encode(ReadOnlySpan<byte> pixels, int stride, int left, int top, int width, int height, int quality, bool subsample = true)
    {
        if (width < 1 || height < 1 || width > 65535 || height > 65535) throw new ArgumentOutOfRangeException(nameof(width));
        var (qy, qc, fy, fc) = Tables(quality);
        var output = new Writer(Math.Max(1024, width * height / 3));
        output.Marker(0xD8);
        // APP0 JFIF
        output.Marker(0xE0); output.Word(16); output.Bytes("JFIF\0"u8); output.Byte(1); output.Byte(1); output.Byte(0); output.Word(1); output.Word(1); output.Byte(0); output.Byte(0);
        // DQT: both tables, zig-zag order
        output.Marker(0xDB); output.Word(2 + 2 * 65);
        output.Byte(0); foreach (var index in ZigZag) output.Byte(qy[index]);
        output.Byte(1); foreach (var index in ZigZag) output.Byte(qc[index]);
        // SOF0
        output.Marker(0xC0); output.Word(17); output.Byte(8); output.Word(height); output.Word(width); output.Byte(3);
        output.Byte(1); output.Byte(subsample ? (byte)0x22 : (byte)0x11); output.Byte(0);
        output.Byte(2); output.Byte(0x11); output.Byte(1);
        output.Byte(3); output.Byte(0x11); output.Byte(1);
        // DHT
        var dht = new (byte Class, byte[] Bits, byte[] Values)[] { (0x00, DcLuminanceBits, DcValues), (0x10, AcLuminanceBits, AcLuminanceValues), (0x01, DcChrominanceBits, DcValues), (0x11, AcChrominanceBits, AcChrominanceValues) };
        output.Marker(0xC4); output.Word(2 + dht.Sum(table => 17 + table.Values.Length));
        foreach (var table in dht) { output.Byte(table.Class); output.Bytes(table.Bits); output.Bytes(table.Values); }
        // SOS
        output.Marker(0xDA); output.Word(12); output.Byte(3);
        output.Byte(1); output.Byte(0x00); output.Byte(2); output.Byte(0x11); output.Byte(3); output.Byte(0x11);
        output.Byte(0); output.Byte(63); output.Byte(0);

        Span<float> y0 = stackalloc float[64], y1 = stackalloc float[64], y2 = stackalloc float[64], y3 = stackalloc float[64];
        Span<float> cb = stackalloc float[64], cr = stackalloc float[64];
        int dcYPrevious = 0, dcCbPrevious = 0, dcCrPrevious = 0;
        var mcu = subsample ? 16 : 8;
        for (var my = 0; my < height; my += mcu)
        {
            for (var mx = 0; mx < width; mx += mcu)
            {
                if (subsample)
                {
                    LoadLuma(pixels, stride, left, top, width, height, mx, my, y0);
                    LoadLuma(pixels, stride, left, top, width, height, mx + 8, my, y1);
                    LoadLuma(pixels, stride, left, top, width, height, mx, my + 8, y2);
                    LoadLuma(pixels, stride, left, top, width, height, mx + 8, my + 8, y3);
                    LoadChroma(pixels, stride, left, top, width, height, mx, my, cb, cr, 2);
                    dcYPrevious = Block(output, y0, fy, dcYPrevious, dcY, acY);
                    dcYPrevious = Block(output, y1, fy, dcYPrevious, dcY, acY);
                    dcYPrevious = Block(output, y2, fy, dcYPrevious, dcY, acY);
                    dcYPrevious = Block(output, y3, fy, dcYPrevious, dcY, acY);
                }
                else
                {
                    LoadLuma(pixels, stride, left, top, width, height, mx, my, y0);
                    LoadChroma(pixels, stride, left, top, width, height, mx, my, cb, cr, 1);
                    dcYPrevious = Block(output, y0, fy, dcYPrevious, dcY, acY);
                }
                dcCbPrevious = Block(output, cb, fc, dcCbPrevious, dcC, acC);
                dcCrPrevious = Block(output, cr, fc, dcCrPrevious, dcC, acC);
            }
        }
        output.Flush();
        output.Marker(0xD9);
        return output.ToArray();
    }

    private static void LoadLuma(ReadOnlySpan<byte> pixels, int stride, int left, int top, int width, int height, int x0, int y0, Span<float> block)
    {
        for (var row = 0; row < 8; row++)
        {
            var y = Math.Min(y0 + row, height - 1) + top;
            var line = pixels.Slice(y * stride);
            for (var column = 0; column < 8; column++)
            {
                var x = (Math.Min(x0 + column, width - 1) + left) * 4;
                block[row * 8 + column] = 0.299f * line[x + 2] + 0.587f * line[x + 1] + 0.114f * line[x] - 128f;
            }
        }
    }

    private static void LoadChroma(ReadOnlySpan<byte> pixels, int stride, int left, int top, int width, int height, int x0, int y0, Span<float> cb, Span<float> cr, int factor)
    {
        for (var row = 0; row < 8; row++)
        {
            for (var column = 0; column < 8; column++)
            {
                float r = 0, g = 0, b = 0;
                for (var dy = 0; dy < factor; dy++)
                {
                    var y = Math.Min(y0 + row * factor + dy, height - 1) + top;
                    var line = pixels.Slice(y * stride);
                    for (var dx = 0; dx < factor; dx++)
                    {
                        var x = (Math.Min(x0 + column * factor + dx, width - 1) + left) * 4;
                        b += line[x]; g += line[x + 1]; r += line[x + 2];
                    }
                }
                var count = factor * factor;
                r /= count; g /= count; b /= count;
                cb[row * 8 + column] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                cr[row * 8 + column] = 0.5f * r - 0.418688f * g - 0.081312f * b;
            }
        }
    }

    private static int Block(Writer output, Span<float> data, float[] divisors, int previousDc, (ushort Code, byte Length)[] dc, (ushort Code, byte Length)[] ac)
    {
        ForwardDct(data);
        Span<int> quantized = stackalloc int[64];
        for (var index = 0; index < 64; index++)
        {
            var natural = ZigZag[index];
            quantized[index] = (int)MathF.Round(data[natural] * divisors[natural]);
        }
        var difference = quantized[0] - previousDc;
        WriteValue(output, difference, dc);
        var zeros = 0;
        for (var index = 1; index < 64; index++)
        {
            var value = quantized[index];
            if (value == 0) { zeros++; continue; }
            while (zeros > 15) { output.Bits(ac[0xF0].Code, ac[0xF0].Length); zeros -= 16; }
            var category = Category(value);
            var symbol = (zeros << 4) | category;
            output.Bits(ac[symbol].Code, ac[symbol].Length);
            output.Bits(Magnitude(value, category), category);
            zeros = 0;
        }
        if (zeros > 0) output.Bits(ac[0x00].Code, ac[0x00].Length);
        return quantized[0];
    }

    private static void WriteValue(Writer output, int value, (ushort Code, byte Length)[] table)
    {
        var category = Category(value);
        output.Bits(table[category].Code, table[category].Length);
        if (category > 0) output.Bits(Magnitude(value, category), category);
    }
    private static int Category(int value)
    {
        var magnitude = Math.Abs(value);
        var bits = 0;
        while (magnitude > 0) { bits++; magnitude >>= 1; }
        return bits;
    }
    private static int Magnitude(int value, int category) => value >= 0 ? value : value + (1 << category) - 1;

    /// <summary>Arai–Agui–Nakajima float forward DCT (as in IJG jfdctflt.c); output is scaled by the AAN factors.</summary>
    private static void ForwardDct(Span<float> data)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < 8; i++)
            {
                int step = pass == 0 ? 1 : 8, start = pass == 0 ? i * 8 : i;
                float d0 = data[start], d1 = data[start + step], d2 = data[start + 2 * step], d3 = data[start + 3 * step];
                float d4 = data[start + 4 * step], d5 = data[start + 5 * step], d6 = data[start + 6 * step], d7 = data[start + 7 * step];
                float tmp0 = d0 + d7, tmp7 = d0 - d7, tmp1 = d1 + d6, tmp6 = d1 - d6, tmp2 = d2 + d5, tmp5 = d2 - d5, tmp3 = d3 + d4, tmp4 = d3 - d4;
                float tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
                data[start] = tmp10 + tmp11;
                data[start + 4 * step] = tmp10 - tmp11;
                var z1 = (tmp12 + tmp13) * 0.707106781f;
                data[start + 2 * step] = tmp13 + z1;
                data[start + 6 * step] = tmp13 - z1;
                tmp10 = tmp4 + tmp5; tmp11 = tmp5 + tmp6; tmp12 = tmp6 + tmp7;
                var z5 = (tmp10 - tmp12) * 0.382683433f;
                var z2 = 0.541196100f * tmp10 + z5;
                var z4 = 1.306562965f * tmp12 + z5;
                var z3 = tmp11 * 0.707106781f;
                float z11 = tmp7 + z3, z13 = tmp7 - z3;
                data[start + 5 * step] = z13 + z2;
                data[start + 3 * step] = z13 - z2;
                data[start + step] = z11 + z4;
                data[start + 7 * step] = z11 - z4;
            }
        }
    }

    private sealed class Writer(int capacity)
    {
        private byte[] buffer = new byte[capacity];
        private int length;
        private uint bitBuffer;
        private int bitCount;
        private void Ensure(int extra)
        {
            if (length + extra <= buffer.Length) return;
            Array.Resize(ref buffer, Math.Max(buffer.Length * 2, length + extra));
        }
        public void Byte(byte value) { Ensure(1); buffer[length++] = value; }
        public void Bytes(ReadOnlySpan<byte> values) { Ensure(values.Length); values.CopyTo(buffer.AsSpan(length)); length += values.Length; }
        public void Word(int value) { Byte((byte)(value >> 8)); Byte((byte)value); }
        public void Marker(byte code) { Byte(0xFF); Byte(code); }
        public void Bits(int value, int count)
        {
            if (count == 0) return;
            bitBuffer = (bitBuffer << count) | ((uint)value & ((1u << count) - 1));
            bitCount += count;
            while (bitCount >= 8)
            {
                var next = (byte)(bitBuffer >> (bitCount - 8));
                Byte(next);
                if (next == 0xFF) Byte(0); // byte stuffing
                bitCount -= 8;
            }
            bitBuffer &= (1u << bitCount) - 1;
        }
        public void Flush() { if (bitCount > 0) Bits((1 << (8 - bitCount)) - 1, 8 - bitCount); }
        public byte[] ToArray() => buffer.AsSpan(0, length).ToArray();
    }
}
