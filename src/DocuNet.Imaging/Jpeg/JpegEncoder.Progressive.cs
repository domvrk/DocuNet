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
    private void WriteProgressiveScans(McuGrid grid, int restartInterval)
    {
        CoefficientPlane[] components = CoefficientPlane.Transform(grid, _cancellationToken);
        using var bits = new JpegBitBuffer();
        foreach (ProgressiveScan scan in components.Length == 1 ? GrayScans : ColorScans)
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

                new ProgressiveScanWriter(this, grid, bits, scan, counts, tables: null).Write(selected, restartInterval);
                for (int t = 0; t < tables.Length; t++)
                {
                    (byte[] lengths, byte[] values) = OptimalHuffmanTable(counts[t]);
                    WriteHuffmanTable((byte)((scan.Start > 0 ? 0x10 : 0x00) | t), lengths, values);
                    tables[t] = HuffmanCode.Build(lengths, values);
                }
            }

            WriteProgressiveScanHeader(scan, components.Length, codesSymbols);
            new ProgressiveScanWriter(this, grid, bits, scan, counts: null, tables).Write(selected, restartInterval);
            EndScan();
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

        /// <summary>For every block, the positions of its nonzero coefficients as a bit mask.</summary>
        private ulong[] _nonzero = [];
        private int _stride;

        /// <summary>Horizontal and vertical blocks per MCU.</summary>
        public int H { get; private init; }
        public int V { get; private init; }

        /// <summary>The component's own size in blocks, without MCU padding: what a single-component scan codes.</summary>
        public int BlocksX { get; private init; }
        public int BlocksY { get; private init; }

        public ReadOnlySpan<short> Block(int x, int y) => _coefficients.AsSpan(((y * _stride) + x) * 64, 64);

        public ulong Nonzero(int x, int y) => _nonzero[(y * _stride) + x];

        /// <summary>Transforms all components of the image, on several threads when it is large.</summary>
        /// <exception cref="ImageCodecException">The coefficients do not fit into one array.</exception>
        public static CoefficientPlane[] Transform(McuGrid grid, CancellationToken cancellationToken)
        {
            var planes = new CoefficientPlane[grid.Components];
            for (int c = 0; c < planes.Length; c++)
            {
                planes[c] = Create(grid, c);
            }

            if (grid.Workers > 1)
            {
                grid.ForEach(grid.McusY, (samples, row) => TransformRow(planes, samples, row, grid, cancellationToken));
            }
            else
            {
                using var samples = new McuRow(grid);
                for (int row = 0; row < grid.McusY; row++)
                {
                    TransformRow(planes, samples, row, grid, cancellationToken);
                }
            }

            return planes;
        }

        private static CoefficientPlane Create(McuGrid grid, int component)
        {
            int h = component == 0 ? grid.H : 1;
            int v = component == 0 ? grid.V : 1;
            int stride = grid.McusX * h;
            long count = (long)stride * grid.McusY * v * 64;
            if (count > Array.MaxLength)
            {
                throw new ImageCodecException($"JPEG: the image needs {count} coefficients per component, too many for progressive encoding");
            }

            // A chroma sample covers H x V pixels; an incomplete box at the edge still gives one.
            int samplesPerBlockX = 8 * grid.H / h;
            int samplesPerBlockY = 8 * grid.V / v;
            return new CoefficientPlane
            {
                H = h,
                V = v,
                BlocksX = (grid.Source.Width + samplesPerBlockX - 1) / samplesPerBlockX,
                BlocksY = (grid.Source.Height + samplesPerBlockY - 1) / samplesPerBlockY,
                _stride = stride,
                _coefficients = new short[count],
                _nonzero = new ulong[count / 64],
            };
        }

        private static void TransformRow(
            CoefficientPlane[] planes, McuRow samples, int mcuY, McuGrid grid, CancellationToken cancellationToken)
        {
            samples.Load(mcuY, 0, grid.McusX, cancellationToken);
            for (int c = 0; c < planes.Length; c++)
            {
                CoefficientPlane plane = planes[c];
                int blocks = plane._stride * plane.V;
                Span<short> row = plane._coefficients.AsSpan(mcuY * blocks * 64, blocks * 64);
                Span<ulong> nonzero = plane._nonzero.AsSpan(mcuY * blocks, blocks);
                for (int b = 0; b < blocks; b++)
                {
                    if (b % McusPerCancellationCheck == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    nonzero[b] = samples.Transform(c, b % plane._stride, b / plane._stride, row.Slice(b * 64, 64));
                }
            }
        }
    }

    /// <summary>Codes one progressive scan, either counting its Huffman symbols or writing them.</summary>
    private sealed class ProgressiveScanWriter(
        JpegEncoder encoder, McuGrid grid, JpegBitBuffer bits, ProgressiveScan scan, long[][]? counts, HuffmanCode[]? tables)
    {
        /// <summary>
        /// More than what is written between two calls of <see cref="JpegBitBuffer.Reserve"/> at most, which is a block with
        /// 63 coefficients: a code of up to 16 bits for each and for the pending end-of-band run, up to 14 bits of extra data
        /// with each, and 63 correction bits. Correction bits of earlier blocks are reserved apart.
        /// </summary>
        private const int MaxBlockBytes = 512;

        /// <summary>How many bytes are gathered before they are written to the file.</summary>
        private const int WriteThreshold = 32 * 1024;

        /// <summary>The coefficients of the scan's band as a bit mask.</summary>
        private readonly ulong _band = (ulong.MaxValue << scan.Start) & (ulong.MaxValue >> (63 - scan.End));

        /// <summary>Correction bits of the blocks in the pending end-of-band run, written right after its symbol.</summary>
        private readonly List<(ulong Bits, int Count)> _pendingCorrections = [];
        private readonly int[] _predictors = new int[4];
        private int _endOfBandRun;

        public void Write(CoefficientPlane[] components, int restartInterval)
        {
            CoefficientPlane first = components[0];
            bool single = components.Length == 1;
            int unitsX = single ? first.BlocksX : grid.McusX;
            int total = unitsX * (single ? first.BlocksY : grid.McusY);
            for (int n = 0; n < total; n++)
            {
                if (n % McusPerCancellationCheck == 0)
                {
                    encoder._cancellationToken.ThrowIfCancellationRequested();
                    if (bits.Bytes.Length >= WriteThreshold)
                    {
                        WriteOut();
                    }
                }

                if (restartInterval > 0 && n > 0 && n % restartInterval == 0)
                {
                    Restart();
                }

                if (tables is not null)
                {
                    bits.Reserve(MaxBlockBytes);
                }

                if (scan.Start > 0)
                {
                    WriteAc(first.Block(n % unitsX, n / unitsX), first.Nonzero(n % unitsX, n / unitsX) & _band);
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
            WriteOut();
        }

        private void WriteOut()
        {
            bits.EndInterval();
            encoder.Append(bits);
            bits.Clear();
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

        private void Restart()
        {
            WriteEndOfBandRun();
            Array.Clear(_predictors);
            if (tables is not null)
            {
                bits.EndInterval();
            }
        }

        private void WriteDc(int component, int value)
        {
            int shifted = value >> scan.Low; // arithmetic shift: the DC point transform (T.81 G.1.2.1)
            if (scan.High != 0)
            {
                WriteBits((uint)shifted & 1, 1);
                return;
            }

            int diff = shifted - _predictors[component];
            _predictors[component] = shifted;
            int size = JpegSamples.BitSize(diff);
            WriteSymbol(component == 0 ? 0 : 1, size, diff, size);
        }

        /// <param name="block">The coefficients of the block.</param>
        /// <param name="nonzero">The positions of the nonzero ones in the band of the scan.</param>
        private void WriteAc(ReadOnlySpan<short> block, ulong nonzero)
        {
            ulong coded = AtLeast(block, nonzero, 1 << scan.Low);
            if (coded == 0)
            {
                ExtendEndOfBandRun();
            }
            else if (scan.High == 0)
            {
                WriteAcFirst(block, coded);
            }
            else
            {
                WriteAcRefinement(block, coded);
            }
        }

        /// <summary>The positions among <paramref name="nonzero"/> of the coefficients with a magnitude of <paramref name="minimum"/> or more.</summary>
        private ulong AtLeast(ReadOnlySpan<short> block, ulong nonzero, int minimum)
        {
            if (minimum == 1 || nonzero == 0)
            {
                return nonzero;
            }

            return grid.Vectors ? JpegVectorSamples.AtLeast(block, minimum) & nonzero : JpegSamples.AtLeast(block, nonzero, minimum);
        }

        private void WriteAcFirst(ReadOnlySpan<short> block, ulong nonzero)
        {
            WriteEndOfBandRun();
            int previous = scan.Start - 1;
            for (ulong left = nonzero; left != 0; left &= left - 1)
            {
                int k = BitOperations.TrailingZeroCount(left);
                int run = k - previous - 1;
                for (; run > 15; run -= 16)
                {
                    WriteSymbol(0, 0xF0); // ZRL: sixteen zeros
                }

                int value = block[k] / (1 << scan.Low); // rounds toward zero: the AC point transform
                int size = JpegSamples.BitSize(value);
                WriteSymbol(0, (run << 4) | size, value, size);
                previous = k;
            }

            if (previous < scan.End)
            {
                ExtendEndOfBandRun();
            }
        }

        private void WriteAcRefinement(ReadOnlySpan<short> block, ulong nonzero)
        {
            // The coefficients that become nonzero in this scan: zero runs after the last one belong to the end of the band.
            ulong becoming = nonzero & ~AtLeast(block, nonzero, 2 << scan.Low);

            // Correction bits passed since the last symbol of this block.
            ulong corrections = 0;
            int correctionCount = 0;
            int run = 0;
            int previous = scan.Start - 1;
            for (ulong left = nonzero; left != 0; left &= left - 1)
            {
                int k = BitOperations.TrailingZeroCount(left);
                run += k - previous - 1;
                previous = k;
                while (run > 15 && (becoming & left) != 0)
                {
                    WriteEndOfBandRun();
                    WriteSymbol(0, 0xF0);
                    run -= 16;
                    WriteCorrections(corrections, correctionCount);
                    corrections = 0;
                    correctionCount = 0;
                }

                if ((becoming & (1UL << k)) == 0)
                {
                    corrections = (corrections << 1) | (uint)((Math.Abs((int)block[k]) >> scan.Low) & 1); // already nonzero: one more bit of it
                    correctionCount++;
                    continue;
                }

                WriteEndOfBandRun();
                WriteSymbol(0, (run << 4) | 1, block[k] < 0 ? 0 : 1, 1);
                WriteCorrections(corrections, correctionCount);
                corrections = 0;
                correctionCount = 0;
                run = 0;
            }

            if (previous < scan.End || correctionCount > 0)
            {
                if (tables is not null && correctionCount > 0)
                {
                    _pendingCorrections.Add((corrections, correctionCount));
                }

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
            WriteSymbol(0, n << 4, _endOfBandRun, n);
            _endOfBandRun = 0;
            if (_pendingCorrections.Count > 0)
            {
                bits.Reserve((_pendingCorrections.Count * sizeof(ulong)) + MaxBlockBytes);
                foreach ((ulong corrections, int count) in _pendingCorrections)
                {
                    WriteCorrections(corrections, count);
                }

                _pendingCorrections.Clear();
            }
        }

        /// <summary>Writes up to 63 correction bits.</summary>
        private void WriteCorrections(ulong corrections, int count)
        {
            WriteBits((uint)(corrections >> 32), Math.Max(0, count - 32));
            WriteBits((uint)corrections, Math.Min(32, count));
        }

        /// <summary>Counts or writes a symbol; the low <paramref name="size"/> bits of <paramref name="value"/> are only written.</summary>
        private void WriteSymbol(int table, int symbol, int value = 0, int size = 0)
        {
            if (counts is not null)
            {
                counts[table][symbol]++;
            }
            else
            {
                tables![table].Write(bits, symbol, value, size);
            }
        }

        private void WriteBits(uint value, int count)
        {
            if (tables is not null)
            {
                bits.Write(value, count);
            }
        }
    }
}
