using DocuNet.Imaging.Jpeg;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// A sequential JPEG decoder that follows ITU-T T.81 one bit, one block and one pixel at a time, to compare the fast one with.
/// It shares only the inverse DCT with the library.
/// </summary>
internal sealed class JpegReferenceDecoder
{
    private readonly byte[] _jpeg;
    private readonly int[][] _quant = new int[4][];
    private readonly Dictionary<(int Length, int Code), int>[] _huffman = new Dictionary<(int, int), int>[32];
    private readonly List<Component> _components = [];
    private int _restartInterval;
    private int _position;
    private int _bit;

    private JpegReferenceDecoder(byte[] jpeg) => _jpeg = jpeg;

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>The upsampled components of every pixel, without any color conversion; 128 where nothing was decoded.</summary>
    public byte[] Samples { get; private set; } = [];

    /// <summary>Decodes a file up to the first damage in its entropy-coded data.</summary>
    public static JpegReferenceDecoder Decode(byte[] jpeg)
    {
        var decoder = new JpegReferenceDecoder(jpeg);
        decoder.Run();
        return decoder;
    }

    /// <summary>The samples of a YCbCr file as RGB.</summary>
    public byte[] ToRgb()
    {
        byte[] rgb = new byte[Samples.Length];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            int y = Samples[i];
            int cb = Samples[i + 1] - 128;
            int cr = Samples[i + 2] - 128;
            rgb[i] = Clamp(y + (((91881 * cr) + 32768) >> 16));
            rgb[i + 1] = Clamp(y + (((-22554 * cb) - (46802 * cr) + 32768) >> 16));
            rgb[i + 2] = Clamp(y + (((116130 * cb) + 32768) >> 16));
        }

        return rgb;
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    private void Run()
    {
        int pos = 2;
        while (pos + 4 <= _jpeg.Length && _jpeg[pos + 1] != 0xD9)
        {
            int length = (_jpeg[pos + 2] << 8) | _jpeg[pos + 3];
            byte[] segment = _jpeg[(pos + 4)..(pos + 2 + length)];
            byte marker = _jpeg[pos + 1];
            pos += 2 + length;
            switch (marker)
            {
                case 0xDB:
                    ReadQuant(segment);
                    break;
                case 0xC4:
                    ReadHuffman(segment);
                    break;
                case 0xC0 or 0xC1:
                    ReadFrame(segment);
                    break;
                case 0xDD:
                    _restartInterval = (segment[0] << 8) | segment[1];
                    break;
                case 0xDA:
                    _position = pos;
                    _bit = 0;
                    if (!TryReadScan(segment))
                    {
                        pos = _jpeg.Length;
                        break;
                    }

                    SkipToByte();
                    pos = _position;
                    break;
            }
        }

        Upsample();
    }

    private void ReadQuant(byte[] segment)
    {
        for (int p = 0; p < segment.Length; p += 65)
        {
            _quant[segment[p]] = Array.ConvertAll(segment[(p + 1)..(p + 65)], q => (int)q);
        }
    }

    private void ReadHuffman(byte[] segment)
    {
        int p = 0;
        while (p < segment.Length)
        {
            var table = new Dictionary<(int, int), int>();
            int next = p + 17;
            int code = 0;
            for (int length = 1; length <= 16; length++, code <<= 1)
            {
                for (int i = 0; i < segment[p + length]; i++)
                {
                    table[(length, code++)] = segment[next++];
                }
            }

            _huffman[segment[p]] = table;
            p = next;
        }
    }

    private void ReadFrame(byte[] segment)
    {
        Height = (segment[1] << 8) | segment[2];
        Width = (segment[3] << 8) | segment[4];
        for (int i = 0; i < segment[5]; i++)
        {
            _components.Add(new Component(segment[6 + (i * 3)], segment[7 + (i * 3)] >> 4, segment[7 + (i * 3)] & 15, segment[8 + (i * 3)]));
        }

        foreach (Component c in _components)
        {
            c.Stride = McusX * c.H * 8;
            c.Plane = new byte[c.Stride * McusY * c.V * 8];
            Array.Fill(c.Plane, (byte)128);
        }
    }

    private int MaxH => _components.Max(c => c.H);

    private int MaxV => _components.Max(c => c.V);

    private int McusX => ((Width - 1) / (8 * MaxH)) + 1;

    private int McusY => ((Height - 1) / (8 * MaxV)) + 1;

    private bool TryReadScan(byte[] segment)
    {
        var scan = new List<Component>();
        for (int i = 0; i < segment[0]; i++)
        {
            Component c = _components.Single(c => c.Id == segment[1 + (i * 2)]);
            (c.Dc, c.Ac, c.Predictor) = (_huffman[segment[2 + (i * 2)] >> 4], _huffman[16 + (segment[2 + (i * 2)] & 15)], 0);
            scan.Add(c);
        }

        bool single = scan.Count == 1;
        int mcusX = single ? (((Width * scan[0].H) - 1) / MaxH / 8) + 1 : McusX;
        int mcusY = single ? (((Height * scan[0].V) - 1) / MaxV / 8) + 1 : McusY;
        for (int n = 0; n < mcusX * mcusY; n++)
        {
            if (_restartInterval > 0 && n > 0 && n % _restartInterval == 0 && !TryRestart(scan, (n / _restartInterval) - 1))
            {
                return false;
            }

            var blocks = new List<(Component, int Offset, int[] Coefficients)>();
            foreach (Component c in scan)
            {
                (int h, int v) = single ? (1, 1) : (c.H, c.V);
                for (int b = 0; b < h * v; b++)
                {
                    int offset = ((((n / mcusX * v) + (b / h)) * c.Stride) + (n % mcusX * h) + (b % h)) * 8;
                    if (!TryReadBlock(c, out int[] block))
                    {
                        return false;
                    }

                    blocks.Add((c, offset, block));
                }
            }

            foreach ((Component c, int offset, int[] coefficients) in blocks)
            {
                JpegDct.Inverse(coefficients, c.Plane.AsSpan(offset), c.Stride);
            }
        }

        return true;
    }

    private bool TryRestart(List<Component> scan, int index)
    {
        SkipToByte();
        if (_position + 1 >= _jpeg.Length || _jpeg[_position] != 0xFF || _jpeg[_position + 1] != 0xD0 + (index % 8))
        {
            return false;
        }

        _position += 2;
        scan.ForEach(c => c.Predictor = 0);
        return true;
    }

    /// <summary>Leaves out the bits that fill up the last byte of an interval.</summary>
    private void SkipToByte()
    {
        if (_bit > 0)
        {
            _position += _jpeg[_position] == 0xFF ? 2 : 1;
            _bit = 0;
        }
    }

    private bool TryReadBlock(Component c, out int[] block)
    {
        block = new int[64];
        int size = ReadSymbol(c.Dc);
        if (size < 0 || !TryReadValue(size, out int difference))
        {
            return false;
        }

        c.Predictor += difference;
        block[0] = c.Predictor * _quant[c.Quant][0];
        int k = 1;
        while (k < 64)
        {
            int symbol = ReadSymbol(c.Ac);
            if (symbol <= 0)
            {
                return symbol == 0;
            }

            k += symbol >> 4;
            if (k > 63 || !TryReadValue(symbol & 15, out int value))
            {
                return false;
            }

            block[JpegTables.ZigzagToNatural[k]] = value * _quant[c.Quant][k];
            k++;
        }

        return true;
    }

    private int ReadSymbol(Dictionary<(int, int), int> table)
    {
        int code = 0;
        for (int length = 1; length <= 16; length++)
        {
            int bit = ReadBit();
            code = (code << 1) | bit;
            if (bit < 0)
            {
                return -1;
            }

            if (table.TryGetValue((length, code), out int symbol))
            {
                return symbol;
            }
        }

        return -1;
    }

    private bool TryReadValue(int size, out int value)
    {
        value = 0;
        for (int i = 0; i < size; i++)
        {
            int bit = ReadBit();
            if (bit < 0)
            {
                return false;
            }

            value = (value << 1) | bit;
        }

        value -= size > 0 && value < 1 << (size - 1) ? (1 << size) - 1 : 0;
        return true;
    }

    /// <summary>The next bit, or -1 at a marker or the end of the file.</summary>
    private int ReadBit()
    {
        if (_position >= _jpeg.Length || (_jpeg[_position] == 0xFF && (_position + 1 >= _jpeg.Length || _jpeg[_position + 1] != 0)))
        {
            return -1;
        }

        int bit = (_jpeg[_position] >> (7 - _bit)) & 1;
        if (++_bit == 8)
        {
            _position += _jpeg[_position] == 0xFF ? 2 : 1;
            _bit = 0;
        }

        return bit;
    }

    private void Upsample()
    {
        Samples = new byte[Width * Height * _components.Count];
        for (int i = 0; i < Samples.Length; i++)
        {
            Component c = _components[i % _components.Count];
            int x = i / _components.Count % Width;
            int y = i / _components.Count / Width;
            Samples[i] = c.Plane[(y * c.V / MaxV * c.Stride) + (x * c.H / MaxH)];
        }
    }

    private sealed class Component(int id, int h, int v, int quant)
    {
        public int Id { get; } = id;

        public int H { get; } = h;

        public int V { get; } = v;

        public int Quant { get; } = quant;

        public int Stride { get; set; }

        public byte[] Plane { get; set; } = [];

        public int Predictor { get; set; }

        public Dictionary<(int, int), int> Dc { get; set; } = [];

        public Dictionary<(int, int), int> Ac { get; set; } = [];
    }
}
