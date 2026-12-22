using System.Buffers.Binary;
using System.Numerics;

namespace DocuNet.Imaging.Jpeg;

/// <content>Progressive DCT (SOF2) encoding, ITU-T T.81 Annex G.</content>
internal sealed partial class JpegEncoder
{
    /// <summary>The longest end-of-band run a single <c>EOB14</c> symbol can express.</summary>
    private const int MaxEndOfBandRun = 0x7FFF;

    /// <summary>
    /// The scans of a color image (the script of the IJG library): coarse DC and low luma frequencies first, then the
    /// rest of each band at reduced precision, and finally the refinement bits.
    /// </summary>
    private static readonly ProgressiveScan[] ColorScans =
    [
        new(null, 0, 0, 0, 1),
        new(0, 1, 5, 0, 2),
        new(2, 1, 63, 0, 1),
        new(1, 1, 63, 0, 1),
        new(0, 6, 63, 0, 2),
        new(0, 1, 63, 2, 1),
        new(null, 0, 0, 1, 0),
        new(2, 1, 63, 1, 0),
        new(1, 1, 63, 1, 0),
        new(0, 1, 63, 1, 0),
    ];

    /// <summary>The scans of a grayscale image: the luma scans of <see cref="ColorScans"/>.</summary>
    private static readonly ProgressiveScan[] GrayScans =
    [
        new(null, 0, 0, 0, 1),
        new(0, 1, 5, 0, 2),
        new(0, 6, 63, 0, 2),
        new(0, 1, 63, 2, 1),
        new(null, 0, 0, 1, 0),
        new(0, 1, 63, 1, 0),
    ];

    /// <summary>One scan of a progressive script.</summary>
    /// <param name="Component">The component index of an AC scan, or null for a DC scan of all components.</param>
    /// <param name="Start">First zigzag index coded (<c>Ss</c>).</param>
    /// <param name="End">Last zigzag index coded (<c>Se</c>).</param>
    /// <param name="High">Bit position of the preceding scan of these coefficients, or 0 for their first (<c>Ah</c>).</param>
    /// <param name="Low">Bit position coded down to (<c>Al</c>).</param>
    private readonly record struct ProgressiveScan(int? Component, int Start, int End, int High, int Low);

    /// <summary>
    /// Writes the scans of a progressive image. Every scan is coded twice: once to count its symbols, from which optimal
    /// Huffman tables are built (so they cover exactly the symbols used, including the <c>EOBn</c> runs the Annex K tables
    /// lack), and once to write it.
    /// </summary>
    private void WriteProgressiveScans(Plane[] planes, int mcusX, int mcusY, int h, int v, byte[] lumaQuant, byte[] chromaQuant, int restartInterval)
    {
        var components = new CoefficientPlane[planes.Length];
        for (int i = 0; i < planes.Length; i++)
        {
            components[i] = CoefficientPlane.Transform(
                planes[i], i == 0 ? h : 1, i == 0 ? v : 1, mcusX, mcusY, i == 0 ? lumaQuant : chromaQuant, _cancellationToken);
        }

        foreach (ProgressiveScan scan in planes.Length == 1 ? GrayScans : ColorScans)
        {
            CoefficientPlane[] selected = scan.Component is { } only ? [components[only]] : components;
            bool codesSymbols = scan.Start > 0 || scan.High == 0; // a DC refinement scan holds raw bits only

            // The DC tables of luma and chroma are separate (0 and 1); an AC scan has one component and uses table 0.
            HuffmanCode[] tables = new HuffmanCode[scan.Component is null && components.Length > 1 ? 2 : 1];
            if (codesSymbols)
            {
                var counts = new long[tables.Length][];
                for (int t = 0; t < counts.Length; t++)
                {
                    counts[t] = new long[256];
                }

                new ProgressiveScanWriter(this, scan, counts, tables: null).Write(selected, mcusX, mcusY, restartInterval);
                for (int t = 0; t < tables.Length; t++)
                {
                    (byte[] bits, byte[] values) = OptimalHuffmanTable(counts[t]);
                    WriteHuffmanTable((byte)((scan.Start > 0 ? 0x10 : 0x00) | t), bits, values);
                    tables[t] = HuffmanCode.Build(bits, values);
                }
            }

            WriteProgressiveScanHeader(scan, components.Length, codesSymbols);
            new ProgressiveScanWriter(this, scan, counts: null, tables).Write(selected, mcusX, mcusY, restartInterval);
            FlushBits();
        }
    }

    private void WriteProgressiveScanHeader(ProgressiveScan scan, int componentCount, bool codesSymbols)
    {
        int count = scan.Component is null ? componentCount : 1;
        Span<byte> sos = stackalloc byte[4 + (count * 2)];
        sos[0] = (byte)count;
        for (int i = 0; i < count; i++)
        {
            sos[1 + (i * 2)] = (byte)((scan.Component ?? i) + 1);
            sos[2 + (i * 2)] = codesSymbols && scan.Component is null && i > 0 ? (byte)0x10 : (byte)0x00;
        }

        sos[1 + (count * 2)] = (byte)scan.Start;
        sos[2 + (count * 2)] = (byte)scan.End;
        sos[3 + (count * 2)] = (byte)((scan.High << 4) | scan.Low);
        WriteSegment(0xDA, sos);
    }

    /// <summary>
    /// Builds the optimal Huffman table for the given symbol frequencies with codes of at most 16 bits (T.81 K.2). An extra
    /// symbol is coded along and then dropped, so the reserved all-ones code stays unused.
    /// </summary>
    internal static (byte[] Bits, byte[] Values) OptimalHuffmanTable(ReadOnlySpan<long> counts)
    {
        const int Symbols = 257; // 0..255 and the reserved one, which sorts last so that it gets a longest code
        Span<long> frequency = stackalloc long[Symbols];
        counts.CopyTo(frequency);
        frequency[256] = 1;
        if (counts.IndexOfAnyExcept(0L) < 0)
        {
            frequency[0] = 1; // an unused table still needs a code
        }

        Span<int> codeSize = stackalloc int[Symbols];
        Span<int> next = stackalloc int[Symbols];
        next.Fill(-1);
        codeSize.Clear();
        while (true)
        {
            int c1 = LeastFrequent(frequency, except: -1);
            int c2 = LeastFrequent(frequency, except: c1);
            if (c2 < 0)
            {
                break; // everything is merged into one tree
            }

            frequency[c1] += frequency[c2];
            frequency[c2] = 0;

            // Every symbol of both subtrees gets one bit longer; then the second chain is appended to the first.
            int last = Lengthen(codeSize, next, c1);
            next[last] = c2;
            Lengthen(codeSize, next, c2);
        }

        Span<int> lengths = stackalloc int[Symbols]; // a code can be no longer than the number of symbols
        lengths.Clear();
        foreach (int size in codeSize)
        {
            if (size > 0)
            {
                lengths[size]++;
            }
        }

        LimitCodeLengths(lengths);

        byte[] bits = new byte[16];
        for (int i = 0; i < 16; i++)
        {
            bits[i] = (byte)lengths[i + 1];
        }

        var values = new List<byte>();
        for (int size = 1; size < Symbols; size++)
        {
            for (int symbol = 0; symbol < 256; symbol++)
            {
                if (codeSize[symbol] == size)
                {
                    values.Add((byte)symbol);
                }
            }
        }

        return (bits, [.. values]);
    }

    /// <summary>The least frequent used symbol other than <paramref name="except"/> (the highest of equals), or -1.</summary>
    private static int LeastFrequent(ReadOnlySpan<long> frequency, int except)
    {
        int best = -1;
        for (int i = 0; i < frequency.Length; i++)
        {
            if (i != except && frequency[i] != 0 && (best < 0 || frequency[i] <= frequency[best]))
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>Adds a bit to the codes of the symbol chain starting at <paramref name="symbol"/>; returns its last symbol.</summary>
    private static int Lengthen(Span<int> codeSize, ReadOnlySpan<int> next, int symbol)
    {
        codeSize[symbol]++;
        while (next[symbol] >= 0)
        {
            symbol = next[symbol];
            codeSize[symbol]++;
        }

        return symbol;
    }

    /// <summary>Shortens codes over 16 bits (T.81 Figure K.3) and removes the reserved symbol from the longest length.</summary>
    private static void LimitCodeLengths(Span<int> lengths)
    {
        for (int i = lengths.Length - 1; i > 16; i--)
        {
            while (lengths[i] > 0)
            {
                // Move a pair of longest codes up: one takes their prefix, the other pairs with a shorter code.
                int j = i - 2;
                while (lengths[j] == 0)
                {
                    j--;
                }

                lengths[i] -= 2;
                lengths[i - 1]++;
                lengths[j + 1] += 2;
                lengths[j]--;
            }
        }

        int longest = 16;
        while (lengths[longest] == 0)
        {
            longest--;
        }

        lengths[longest]--;
    }

    /// <summary>The quantized coefficients of one component: 64 per block in zigzag order, padded to whole MCUs.</summary>
    private sealed class CoefficientPlane
    {
        private short[] _coefficients = [];
        private int _stride;

        /// <summary>Horizontal and vertical blocks per MCU.</summary>
        public int H { get; private init; }
        public int V { get; private init; }

        /// <summary>The component's own size in blocks, without MCU padding: what a single-component scan codes.</summary>
        public int BlocksX { get; private init; }
        public int BlocksY { get; private init; }

        public ReadOnlySpan<short> Block(int x, int y) => _coefficients.AsSpan(((y * _stride) + x) * 64, 64);

        /// <exception cref="ImageCodecException">The coefficients do not fit into one array.</exception>
        public static CoefficientPlane Transform(
            Plane plane, int h, int v, int mcusX, int mcusY, byte[] quant, CancellationToken cancellationToken)
        {
            int stride = mcusX * h;
            int rows = mcusY * v;
            long count = (long)stride * rows * 64;
            if (count > Array.MaxLength)
            {
                throw new ImageCodecException($"JPEG: the image needs {count} coefficients per component, too many for progressive encoding");
            }

            var result = new CoefficientPlane
            {
                H = h,
                V = v,
                BlocksX = (plane.Width + 7) / 8,
                BlocksY = (plane.Height + 7) / 8,
                _stride = stride,
                _coefficients = new short[count],
            };

            Span<float> samples = stackalloc float[64];
            Span<float> transformed = stackalloc float[64];
            Span<int> quantized = stackalloc int[64];
            int position = 0;
            for (int y = 0; y < rows; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < stride; x++)
                {
                    plane.LoadBlock(x * 8, y * 8, samples);
                    JpegDct.Forward(samples, transformed);
                    Quantize(transformed, quant, quantized);
                    foreach (int value in quantized)
                    {
                        result._coefficients[position++] = (short)value;
                    }
                }
            }

            return result;
        }
    }

    /// <summary>Codes one progressive scan, either counting its Huffman symbols or writing them.</summary>
    private sealed class ProgressiveScanWriter(JpegEncoder encoder, ProgressiveScan scan, long[][]? counts, HuffmanCode[]? tables)
    {
        /// <summary>Correction bits of the blocks in the pending end-of-band run, written right after its symbol.</summary>
        private readonly List<byte> _pendingCorrections = [];

        /// <summary>Correction bits passed since the last symbol of the current block.</summary>
        private readonly List<byte> _blockCorrections = [];
        private readonly int[] _predictors = new int[4];
        private int _endOfBandRun;

        public void Write(CoefficientPlane[] components, int mcusX, int mcusY, int restartInterval)
        {
            CoefficientPlane first = components[0];
            bool single = components.Length == 1;
            int unitsX = single ? first.BlocksX : mcusX;
            int total = unitsX * (single ? first.BlocksY : mcusY);
            for (int n = 0; n < total; n++)
            {
                if (n % McusPerCancellationCheck == 0)
                {
                    encoder._cancellationToken.ThrowIfCancellationRequested();
                }

                if (restartInterval > 0 && n > 0 && n % restartInterval == 0)
                {
                    Restart(((n / restartInterval) - 1) % 8);
                }

                if (scan.Start > 0)
                {
                    WriteAc(first.Block(n % unitsX, n / unitsX));
                }
                else if (single)
                {
                    WriteDc(0, first.Block(n % unitsX, n / unitsX)[0]);
                }
                else
                {
                    WriteDcMcu(components, n % unitsX, n / unitsX);
                }
            }

            WriteEndOfBandRun();
        }

        private void WriteDcMcu(CoefficientPlane[] components, int mcuX, int mcuY)
        {
            for (int i = 0; i < components.Length; i++)
            {
                CoefficientPlane c = components[i];
                for (int b = 0; b < c.H * c.V; b++)
                {
                    WriteDc(i, c.Block((mcuX * c.H) + (b % c.H), (mcuY * c.V) + (b / c.H))[0]);
                }
            }
        }

        private void Restart(int number)
        {
            WriteEndOfBandRun();
            Array.Clear(_predictors);
            if (tables is not null)
            {
                encoder.FlushBits();
                encoder._output.Write([0xFF, (byte)(0xD0 + number)]);
            }
        }

        private void WriteDc(int component, int value)
        {
            int shifted = value >> scan.Low; // arithmetic shift: the DC point transform (T.81 G.1.2.1)
            if (scan.High != 0)
            {
                WriteBits(shifted & 1, 1);
                return;
            }

            int diff = shifted - _predictors[component];
            _predictors[component] = shifted;
            int size = BitSize(diff);
            WriteSymbol(component == 0 ? 0 : 1, size);
            WriteValue(diff, size);
        }

        private void WriteAc(ReadOnlySpan<short> block)
        {
            if (scan.High == 0)
            {
                WriteAcFirst(block);
            }
            else
            {
                WriteAcRefinement(block);
            }
        }

        private void WriteAcFirst(ReadOnlySpan<short> block)
        {
            int run = 0;
            for (int k = scan.Start; k <= scan.End; k++)
            {
                int value = block[k] / (1 << scan.Low); // rounds toward zero: the AC point transform
                if (value == 0)
                {
                    run++;
                    continue;
                }

                WriteEndOfBandRun();
                for (; run > 15; run -= 16)
                {
                    WriteSymbol(0, 0xF0); // ZRL: sixteen zeros
                }

                int size = BitSize(value);
                WriteSymbol(0, (run << 4) | size);
                WriteValue(value, size);
                run = 0;
            }

            if (run > 0)
            {
                ExtendEndOfBandRun();
            }
        }

        private void WriteAcRefinement(ReadOnlySpan<short> block)
        {
            // The last coefficient that becomes nonzero in this scan: zero runs after it belong to the end of the band.
            int lastNew = -1;
            for (int k = scan.Start; k <= scan.End; k++)
            {
                if (Math.Abs(block[k]) >> scan.Low == 1)
                {
                    lastNew = k;
                }
            }

            int run = 0;
            for (int k = scan.Start; k <= scan.End; k++)
            {
                int magnitude = Math.Abs(block[k]) >> scan.Low;
                if (magnitude == 0)
                {
                    run++;
                    continue;
                }

                while (run > 15 && k <= lastNew)
                {
                    WriteEndOfBandRun();
                    WriteSymbol(0, 0xF0);
                    run -= 16;
                    WriteCorrections(_blockCorrections);
                }

                if (magnitude > 1)
                {
                    _blockCorrections.Add((byte)(magnitude & 1)); // already nonzero: one more bit of it
                    continue;
                }

                WriteEndOfBandRun();
                WriteSymbol(0, (run << 4) | 1);
                WriteBits(block[k] < 0 ? 0 : 1, 1);
                WriteCorrections(_blockCorrections);
                run = 0;
            }

            if (run > 0 || _blockCorrections.Count > 0)
            {
                _pendingCorrections.AddRange(_blockCorrections);
                _blockCorrections.Clear();
                ExtendEndOfBandRun();
            }
        }

        private void ExtendEndOfBandRun()
        {
            _endOfBandRun++;
            if (_endOfBandRun == MaxEndOfBandRun)
            {
                WriteEndOfBandRun();
            }
        }

        /// <summary>Writes the pending run as an <c>EOBn</c> symbol, its n low bits and the correction bits of its blocks.</summary>
        private void WriteEndOfBandRun()
        {
            if (_endOfBandRun == 0)
            {
                return;
            }

            int n = BitOperations.Log2((uint)_endOfBandRun);
            WriteSymbol(0, n << 4);
            WriteBits(_endOfBandRun & ((1 << n) - 1), n);
            _endOfBandRun = 0;
            WriteCorrections(_pendingCorrections);
        }

        private void WriteCorrections(List<byte> bits)
        {
            foreach (byte bit in bits)
            {
                WriteBits(bit, 1);
            }

            bits.Clear();
        }

        private void WriteSymbol(int table, int symbol)
        {
            if (counts is not null)
            {
                counts[table][symbol]++;
            }
            else
            {
                tables![table].Write(encoder, symbol);
            }
        }

        private void WriteValue(int value, int size)
        {
            if (tables is not null)
            {
                encoder.WriteMagnitude(value, size);
            }
        }

        private void WriteBits(int bits, int count)
        {
            if (tables is not null && count > 0)
            {
                encoder.WriteBits((uint)bits, count);
            }
        }
    }
}
