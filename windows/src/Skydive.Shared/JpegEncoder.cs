namespace Skydive;

/// <summary>
/// Minimal baseline JPEG encoder (JFIF, YCbCr 4:4:4, the standard Annex K tables) for the small screen crops a
/// vision model gets. Self-contained so the console needs no imaging package on air-gapped machines.
/// </summary>
public static class JpegEncoder
{
    private static readonly byte[] ZigZag =
    {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    };

    private static readonly byte[] LumaQ =
    {
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    };

    private static readonly byte[] ChromaQ =
    {
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    };

    private static readonly byte[] DcLumaBits = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
    private static readonly byte[] DcChromaBits = { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0 };
    private static readonly byte[] DcValues = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
    private static readonly byte[] AcLumaBits = { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d };
    private static readonly byte[] AcChromaBits = { 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77 };

    private static readonly byte[] AcLumaValues =
    {
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    };

    private static readonly byte[] AcChromaValues =
    {
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    };

    private static readonly double[,] Cos = BuildCos();

    private static double[,] BuildCos()
    {
        var c = new double[8, 8];
        for (int x = 0; x < 8; x++)
            for (int u = 0; u < 8; u++)
                c[x, u] = (u == 0 ? 1 / Math.Sqrt(2) : 1.0) / 2 * Math.Cos((2 * x + 1) * u * Math.PI / 16);
        return c;
    }

    private sealed class Huffman
    {
        public readonly ushort[] Code = new ushort[256];
        public readonly byte[] Length = new byte[256];

        public Huffman(byte[] bits, byte[] values)
        {
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                for (int i = 0; i < bits[len - 1]; i++)
                {
                    Code[values[k]] = (ushort)code;
                    Length[values[k]] = (byte)len;
                    code++;
                    k++;
                }
                code <<= 1;
            }
        }
    }

    private sealed class BitWriter
    {
        private readonly MemoryStream _out;
        private int _acc, _n;
        public BitWriter(MemoryStream o) => _out = o;

        public void Write(int bits, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _acc = (_acc << 1) | ((bits >> i) & 1);
                if (++_n == 8) Flush8();
            }
        }

        private void Flush8()
        {
            _out.WriteByte((byte)_acc);
            if (_acc == 0xFF) _out.WriteByte(0); // byte stuffing
            _acc = 0;
            _n = 0;
        }

        public void Pad()
        {
            while (_n != 0) Write(1, 1);
        }
    }

    private static byte[] ScaledTable(byte[] baseTable, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var t = new byte[64];
        for (int i = 0; i < 64; i++) t[i] = (byte)Math.Clamp((baseTable[i] * scale + 50) / 100, 1, 255);
        return t;
    }

    /// <summary>Encodes a 32-bit BGRA (or BGRX) image.</summary>
    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality = 70)
    {
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535) throw new ArgumentOutOfRangeException(nameof(width));
        if (stride < width * 4 || bgra.Length < stride * (height - 1) + width * 4) throw new ArgumentException("buffer too small");
        var qy = ScaledTable(LumaQ, quality);
        var qc = ScaledTable(ChromaQ, quality);
        var ms = new MemoryStream();
        void W(params byte[] b) => ms.Write(b);
        void W16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }

        W(0xFF, 0xD8);
        W(0xFF, 0xE0); W16(16); W((byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0); W16(1); W16(1); W(0, 0);
        W(0xFF, 0xDB); W16(2 + 2 * 65);
        ms.WriteByte(0); for (int i = 0; i < 64; i++) ms.WriteByte(qy[ZigZag[i]]);
        ms.WriteByte(1); for (int i = 0; i < 64; i++) ms.WriteByte(qc[ZigZag[i]]);
        W(0xFF, 0xC0); W16(17); ms.WriteByte(8); W16(height); W16(width); ms.WriteByte(3);
        W(1, 0x11, 0); W(2, 0x11, 1); W(3, 0x11, 1);
        void Dht(byte cls, byte[] bits, byte[] values)
        {
            W(0xFF, 0xC4); W16(2 + 1 + 16 + values.Length); ms.WriteByte(cls); ms.Write(bits); ms.Write(values);
        }
        Dht(0x00, DcLumaBits, DcValues);
        Dht(0x10, AcLumaBits, AcLumaValues);
        Dht(0x01, DcChromaBits, DcValues);
        Dht(0x11, AcChromaBits, AcChromaValues);
        W(0xFF, 0xDA); W16(12); ms.WriteByte(3); W(1, 0x00); W(2, 0x11); W(3, 0x11); W(0, 63, 0);

        var dcY = new Huffman(DcLumaBits, DcValues);
        var acY = new Huffman(AcLumaBits, AcLumaValues);
        var dcC = new Huffman(DcChromaBits, DcValues);
        var acC = new Huffman(AcChromaBits, AcChromaValues);
        var bw = new BitWriter(ms);
        int predY = 0, predCb = 0, predCr = 0;
        var y = new double[64];
        var cb = new double[64];
        var cr = new double[64];
        for (int by = 0; by < height; by += 8)
        {
            for (int bx = 0; bx < width; bx += 8)
            {
                for (int j = 0; j < 8; j++)
                {
                    int py = Math.Min(by + j, height - 1);
                    for (int i = 0; i < 8; i++)
                    {
                        int px = Math.Min(bx + i, width - 1);
                        int o = py * stride + px * 4;
                        double b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                        y[j * 8 + i] = 0.299 * r + 0.587 * g + 0.114 * b - 128;
                        cb[j * 8 + i] = -0.168736 * r - 0.331264 * g + 0.5 * b;
                        cr[j * 8 + i] = 0.5 * r - 0.418688 * g - 0.081312 * b;
                    }
                }
                predY = EncodeBlock(bw, y, qy, predY, dcY, acY);
                predCb = EncodeBlock(bw, cb, qc, predCb, dcC, acC);
                predCr = EncodeBlock(bw, cr, qc, predCr, dcC, acC);
            }
        }
        bw.Pad();
        W(0xFF, 0xD9);
        return ms.ToArray();
    }

    private static int EncodeBlock(BitWriter bw, double[] block, byte[] q, int pred, Huffman dc, Huffman ac)
    {
        // Separable orthonormal DCT-II.
        Span<double> tmp = stackalloc double[64];
        for (int yy = 0; yy < 8; yy++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int x = 0; x < 8; x++) s += block[yy * 8 + x] * Cos[x, u];
                tmp[yy * 8 + u] = s;
            }
        Span<int> coef = stackalloc int[64];
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int yy = 0; yy < 8; yy++) s += tmp[yy * 8 + u] * Cos[yy, v];
                coef[v * 8 + u] = (int)Math.Round(s / q[v * 8 + u]);
            }

        int dcVal = coef[0];
        int diff = dcVal - pred;
        int cat = Category(diff);
        bw.Write(dc.Code[cat], dc.Length[cat]);
        if (cat > 0) bw.Write(Bits(diff, cat), cat);

        int run = 0;
        for (int k = 1; k < 64; k++)
        {
            int c = coef[ZigZag[k]];
            if (c == 0) { run++; continue; }
            while (run > 15)
            {
                bw.Write(ac.Code[0xF0], ac.Length[0xF0]);
                run -= 16;
            }
            int cc = Category(c);
            int sym = (run << 4) | cc;
            bw.Write(ac.Code[sym], ac.Length[sym]);
            bw.Write(Bits(c, cc), cc);
            run = 0;
        }
        if (run > 0) bw.Write(ac.Code[0x00], ac.Length[0x00]);
        return dcVal;
    }

    private static int Category(int v)
    {
        v = Math.Abs(v);
        int n = 0;
        while (v > 0) { n++; v >>= 1; }
        return n;
    }

    private static int Bits(int v, int cat) => v >= 0 ? v : v + (1 << cat) - 1;
}
