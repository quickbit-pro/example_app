namespace NeoBanking.Api.Documents;

/// <summary>
/// Writes a baseline JPEG from raw RGB pixels. It exists so that a rebuilt customer file is produced
/// entirely by this code: nothing but pixel values is carried over from what the customer sent.
/// Standard tables, no chroma subsampling (document text stays sharp).
/// </summary>
public static class JpegWriter
{
    private static readonly byte[] Zigzag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];
    private static readonly byte[] LumaQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];
    private static readonly byte[] ChromaQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    ];
    private static readonly byte[] DcLumaBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] DcChromaBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] DcValues = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] AcLumaBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    private static readonly byte[] AcLumaValues =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    ];
    private static readonly byte[] AcChromaBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] AcChromaValues =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    ];

    private static readonly float[] Cosine = BuildCosine();
    private static readonly (ushort Code, byte Length)[] DcLuma = BuildCodes(DcLumaBits, DcValues), DcChroma = BuildCodes(DcChromaBits, DcValues),
        AcLuma = BuildCodes(AcLumaBits, AcLumaValues), AcChroma = BuildCodes(AcChromaBits, AcChromaValues);

    /// <summary><paramref name="rgb"/> holds width × height pixels, three bytes each, top row first.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgb, int width, int height, int quality = 82)
    {
        if (width is < 1 or > 65535 || height is < 1 or > 65535 || rgb.Length != (long)width * height * 3)
            throw new ArgumentException("The pixel buffer does not match the stated size.");
        var scale = quality < 50 ? 5000 / Math.Clamp(quality, 1, 100) : 200 - Math.Clamp(quality, 1, 100) * 2;
        var luma = Scale(LumaQuant, scale); var chroma = Scale(ChromaQuant, scale);

        var output = new MemoryStream(rgb.Length / 8 + 1024);
        output.Write([0xff, 0xd8, 0xff, 0xe0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        WriteQuant(output, 0, luma); WriteQuant(output, 1, chroma);
        output.Write([0xff, 0xc0, 0, 17, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1]);
        WriteHuffman(output, 0x00, DcLumaBits, DcValues); WriteHuffman(output, 0x10, AcLumaBits, AcLumaValues);
        WriteHuffman(output, 0x01, DcChromaBits, DcValues); WriteHuffman(output, 0x11, AcChromaBits, AcChromaValues);
        output.Write([0xff, 0xda, 0, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0]);

        var bits = new BitWriter(output);
        Span<float> y = stackalloc float[64], cb = stackalloc float[64], cr = stackalloc float[64], work = stackalloc float[64];
        Span<int> quantized = stackalloc int[64];
        int lastY = 0, lastCb = 0, lastCr = 0;
        for (var top = 0; top < height; top += 8)
        for (var left = 0; left < width; left += 8)
        {
            for (var row = 0; row < 8; row++)
            {
                // Edge blocks repeat the last row and column.
                var line = Math.Min(top + row, height - 1) * width;
                for (var column = 0; column < 8; column++)
                {
                    var at = (line + Math.Min(left + column, width - 1)) * 3;
                    float r = rgb[at], g = rgb[at + 1], b = rgb[at + 2];
                    var cell = row * 8 + column;
                    y[cell] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                    cb[cell] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                    cr[cell] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                }
            }
            lastY = WriteBlock(bits, y, work, quantized, luma, lastY, DcLuma, AcLuma);
            lastCb = WriteBlock(bits, cb, work, quantized, chroma, lastCb, DcChroma, AcChroma);
            lastCr = WriteBlock(bits, cr, work, quantized, chroma, lastCr, DcChroma, AcChroma);
        }
        bits.Finish();
        output.Write([0xff, 0xd9]);
        return output.ToArray();
    }

    private static int WriteBlock(BitWriter bits, Span<float> block, Span<float> work, Span<int> quantized, byte[] quant, int lastDc,
        (ushort Code, byte Length)[] dc, (ushort Code, byte Length)[] ac)
    {
        // Two passes of the 8-point transform: rows into work, then columns back into block.
        for (var row = 0; row < 8; row++)
        for (var u = 0; u < 8; u++)
        {
            var sum = 0f;
            for (var x = 0; x < 8; x++) sum += block[row * 8 + x] * Cosine[u * 8 + x];
            work[row * 8 + u] = sum;
        }
        for (var column = 0; column < 8; column++)
        for (var v = 0; v < 8; v++)
        {
            var sum = 0f;
            for (var x = 0; x < 8; x++) sum += work[x * 8 + column] * Cosine[v * 8 + x];
            block[v * 8 + column] = sum;
        }
        for (var i = 0; i < 64; i++) quantized[i] = (int)MathF.Round(block[Zigzag[i]] / quant[Zigzag[i]]);

        var difference = quantized[0] - lastDc;
        var size = Size(difference);
        bits.Write(dc[size].Code, dc[size].Length);
        if (size > 0) bits.Write(Amplitude(difference, size), size);

        var last = 63;
        while (last > 0 && quantized[last] == 0) last--;
        var run = 0;
        for (var i = 1; i <= last; i++)
        {
            if (quantized[i] == 0) { run++; continue; }
            for (; run > 15; run -= 16) bits.Write(ac[0xf0].Code, ac[0xf0].Length);
            size = Size(quantized[i]);
            bits.Write(ac[run << 4 | size].Code, ac[run << 4 | size].Length);
            bits.Write(Amplitude(quantized[i], size), size);
            run = 0;
        }
        if (last < 63) bits.Write(ac[0].Code, ac[0].Length);
        return quantized[0];
    }

    private static int Size(int value) => value == 0 ? 0 : 32 - int.LeadingZeroCount(Math.Abs(value));
    private static int Amplitude(int value, int size) => value >= 0 ? value : value + (1 << size) - 1;

    private static byte[] Scale(byte[] table, int scale) =>
        table.Select(value => (byte)Math.Clamp((value * scale + 50) / 100, 1, 255)).ToArray();

    private static void WriteQuant(Stream output, byte id, byte[] table)
    {
        output.Write([0xff, 0xdb, 0, 67, id]);
        foreach (var index in Zigzag) output.WriteByte(table[index]);
    }

    private static void WriteHuffman(Stream output, byte id, byte[] counts, byte[] values)
    {
        var length = 3 + 16 + values.Length;
        output.Write([0xff, 0xc4, (byte)(length >> 8), (byte)length, id]);
        output.Write(counts); output.Write(values);
    }

    private static (ushort, byte)[] BuildCodes(byte[] counts, byte[] values)
    {
        if (counts.Sum(count => count) != values.Length) throw new InvalidOperationException("JPEG code table is inconsistent.");
        var codes = new (ushort, byte)[256];
        int code = 0, next = 0;
        for (var length = 1; length <= 16; length++, code <<= 1)
            for (var i = 0; i < counts[length - 1]; i++) codes[values[next++]] = ((ushort)code++, (byte)length);
        return codes;
    }

    private static float[] BuildCosine()
    {
        var table = new float[64];
        for (var u = 0; u < 8; u++)
        for (var x = 0; x < 8; x++)
            table[u * 8 + x] = (float)((u == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * x + 1) * u * Math.PI / 16));
        return table;
    }

    private sealed class BitWriter(Stream output)
    {
        private uint buffer;
        private int held;

        public void Write(int value, int length)
        {
            buffer = buffer << length | (uint)value & (1u << length) - 1;
            held += length;
            while (held >= 8)
            {
                var next = (byte)(buffer >> held - 8);
                output.WriteByte(next);
                // A literal 0xFF inside the image data is followed by a zero so it is not read as a marker.
                if (next == 0xff) output.WriteByte(0);
                held -= 8;
            }
        }

        public void Finish() { if (held > 0) Write((1 << 8 - held) - 1, 8 - held); }
    }
}
