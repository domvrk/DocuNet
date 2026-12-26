namespace DocuNet.Imaging.Jpeg;

/// <content>Progressive DCT (SOF2) scans, ITU-T T.81 Annex G.</content>
internal sealed partial class JpegDecoder
{
    /// <summary>The largest successive approximation bit position (T.81 Table B.3).</summary>
    private const int MaxPointTransform = 13;

    /// <summary>The largest bit position at which no AC coefficient, of at most 10 bits, can be out of range.</summary>
    private const int MaxSafePointTransform = 5;

    /// <summary>Reads and validates the header of a progressive scan, then decodes it into the coefficient buffers.</summary>
    private int ReadProgressiveScan(Frame frame, ReadOnlySpan<byte> segment, int count, int pos)
    {
        ScanParameters parameters = ScanParameters.Read(segment, count);
        var scan = new Component[count];
        for (int i = 0; i < count; i++)
        {
            byte id = segment[1 + (i * 2)];
            byte tables = segment[2 + (i * 2)];
            Component component = Array.Find(frame.Components, c => c.Id == id)
                ?? throw new ImageCodecException($"JPEG: scan references unknown component {id}");
            if (Array.IndexOf(scan, component, 0, i) >= 0)
            {
                throw new ImageCodecException($"JPEG: scan lists component {id} more than once");
            }

            SelectTables(component, parameters, dcId: tables >> 4, acId: tables & 15);
            scan[i] = component;
        }

        if (count > 1 && Frame.BlocksPerMcu(scan) > 10)
        {
            throw new ImageCodecException("JPEG: an MCU may hold at most 10 blocks");
        }

        foreach (Component component in scan)
        {
            AdvanceApproximation(component, parameters);
        }

        return DecodeEntropyData(frame, () => new ProgressiveScanDecoder(frame, scan, parameters, _restartInterval, _data, pos, _cancellationToken).Run());
    }

    /// <summary>Resolves the tables this kind of scan uses; a DC refinement scan is coded without any Huffman table.</summary>
    private void SelectTables(Component component, ScanParameters parameters, int dcId, int acId)
    {
        if (dcId > 3 || acId > 3)
        {
            throw new ImageCodecException("JPEG: invalid Huffman table id in SOS");
        }

        if (!parameters.IsDc)
        {
            component.Ac = _acTables[acId] ?? throw new ImageCodecException("JPEG: scan uses an undefined AC Huffman table");
            component.AcLookup = _frame!.IsLarge && parameters.Low <= MaxSafePointTransform ? component.Ac.Coefficients : null;
        }
        else if (!parameters.IsRefinement)
        {
            component.Dc = _dcTables[dcId] ?? throw new ImageCodecException("JPEG: scan uses an undefined DC Huffman table");
        }

        // The table in force at a component's first scan applies to all of its scans.
        component.Quant ??= QuantTableFor(component);
    }

    /// <summary>
    /// Enforces the progression order of T.81 G.1.1.1: a component's DC coefficients come before its AC coefficients, the
    /// first scan of a coefficient is not a refinement, and each later scan adds exactly the next lower bit. Every
    /// coefficient is therefore coded by at most 14 scans, which bounds the work a small hostile file can cause.
    /// </summary>
    private static void AdvanceApproximation(Component component, ScanParameters parameters)
    {
        sbyte[] bits = component.CoefficientBits;
        if (!parameters.IsDc && bits[0] < 0)
        {
            throw new ImageCodecException($"JPEG: the AC scan of component {component.Id} precedes its DC scan");
        }

        int expected = parameters.IsRefinement ? parameters.High : -1;
        for (int k = parameters.Start; k <= parameters.End; k++)
        {
            if (bits[k] != expected)
            {
                throw new ImageCodecException(
                    $"JPEG: successive approximation of component {component.Id} is out of order at coefficient {k}");
            }

            bits[k] = (sbyte)parameters.Low;
        }

        component.Decoded = true; // its DC coefficients have been coded, by this scan or an earlier one
    }

    /// <summary>
    /// Dequantizes and inverse-transforms the accumulated coefficients into sample planes, releasing each component's
    /// coefficients before the next plane is allocated. The peak memory this takes was checked with the frame header
    /// (see <see cref="Frame"/>'s <c>PeakProgressiveBytes</c>, which must follow the allocations made here).
    /// </summary>
    private static void ReconstructPlanes(Frame frame, CancellationToken cancellationToken)
    {
        foreach (Component c in frame.Components)
        {
            c.Plane = new byte[c.PlaneWidth * c.BlocksY * 8];
            if (c.Quant is not { } quant)
            {
                Array.Fill(c.Plane, (byte)128); // lenient mode: no scan reached this component
                c.Coefficients = [];
                continue;
            }

            ForEachRow(c.PlaneWidth * 8, c.BlocksY, (startY, endY) => ReconstructRows(c, quant, startY, endY, cancellationToken));
            c.Coefficients = [];
        }
    }

    /// <summary>Dequantizes and inverse-transforms rows of blocks.</summary>
    private static void ReconstructRows(Component c, ushort[] quant, int startY, int endY, CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> zigzag = JpegTables.ZigzagToNatural;
        Span<int> block = stackalloc int[64];
        int position = startY * c.BlocksX * 64;
        for (int by = startY; by < endY; by++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int bx = 0; bx < c.BlocksX; bx++)
            {
                ReadOnlySpan<short> coefficients = c.Coefficients.AsSpan(position, 64);
                for (int k = 0; k < 64; k++)
                {
                    block[zigzag[k]] = Dequantize(coefficients[k], quant[k]);
                }

                JpegDct.Inverse(block, c.Plane.AsSpan((by * 8 * c.PlaneWidth) + (bx * 8)), c.PlaneWidth);
                position += 64;
            }
        }
    }

    /// <summary>The spectral selection and successive approximation of a progressive scan header.</summary>
    /// <param name="Start">First zigzag index coded (<c>Ss</c>).</param>
    /// <param name="End">Last zigzag index coded (<c>Se</c>).</param>
    /// <param name="High">The bit position of the preceding scan of these coefficients, 0 for their first (<c>Ah</c>).</param>
    /// <param name="Low">The bit position this scan codes down to (<c>Al</c>).</param>
    private readonly record struct ScanParameters(int Start, int End, int High, int Low)
    {
        public bool IsDc => Start == 0;

        public bool IsRefinement => High != 0;

        /// <summary>Reads and validates the last three bytes of an SOS segment with <paramref name="count"/> components (T.81 B.2.3, G.1.1.1).</summary>
        public static ScanParameters Read(ReadOnlySpan<byte> segment, int count)
        {
            int start = segment[1 + (count * 2)];
            int end = segment[2 + (count * 2)];
            int high = segment[3 + (count * 2)] >> 4;
            int low = segment[3 + (count * 2)] & 15;

            bool validBand = start == 0 ? end == 0 : end >= start && end <= 63;
            if (!validBand)
            {
                throw new ImageCodecException($"JPEG: invalid spectral selection {start}..{end} for a progressive scan");
            }

            if (start > 0 && count != 1)
            {
                throw new ImageCodecException("JPEG: a progressive AC scan must code exactly one component");
            }

            if (high > MaxPointTransform || low > MaxPointTransform || (high != 0 && high != low + 1))
            {
                throw new ImageCodecException($"JPEG: invalid successive approximation {high}, {low} for a progressive scan");
            }

            return new ScanParameters(start, end, high, low);
        }
    }

    /// <summary>A block of quantized coefficients in zigzag order, in their first scan.</summary>
    private readonly ref struct ProgressiveBlock(Span<short> block, int low) : ICoefficientBlock
    {
        private readonly Span<short> _block = block;

        public void Set(int position, int value) => _block[position] = (short)(value << low);
    }

    /// <summary>Decodes the entropy-coded segment of one progressive scan into the coefficient buffers.</summary>
    /// <remarks>
    /// A scan is one of four kinds. DC scans code (the high bits of) the first coefficient of each block, like a
    /// sequential scan, or append one raw bit to it. AC scans code a band <c>Ss..Se</c> of one component: the first scan
    /// of a band codes run/value pairs, where <c>EOBn</c> symbols end the band for a whole run of blocks, and a refinement
    /// scan appends one bit to the coefficients that are already nonzero while inserting newly nonzero ones (±1).
    /// </remarks>
    private ref struct ProgressiveScanDecoder
    {
        private readonly Frame _frame;
        private readonly Component[] _scan;
        private readonly ScanParameters _parameters;
        private readonly int _restartInterval;
        private readonly CancellationToken _cancellationToken;
        private JpegBitReader _reader;

        /// <summary>How many of the next blocks have no further coefficients in the band.</summary>
        private int _endOfBandRun;

        public ProgressiveScanDecoder(
            Frame frame, Component[] scan, ScanParameters parameters, int restartInterval, ReadOnlySpan<byte> data, int start,
            CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _frame = frame;
            _scan = scan;
            _parameters = parameters;
            _restartInterval = restartInterval;
            _reader = new JpegBitReader(data, start);
        }

        /// <summary>Decodes the scan and returns the position just past its entropy-coded data.</summary>
        public int Run()
        {
            ResetPredictors();
            if (_scan.Length == 1)
            {
                DecodeSingleComponent(_scan[0]);
            }
            else
            {
                DecodeInterleavedDc();
            }

            _reader.FinishScan();
            return _reader.Position;
        }

        private void DecodeSingleComponent(Component c)
        {
            (int blocksX, int blocksY) = c.UnpaddedBlocks(_frame);
            int total = blocksX * blocksY;

            // AC coefficients are decoded into a scratch copy of the block and committed together, so that damage in the
            // middle of a block leaves it as the previous scans made it.
            Span<short> scratch = stackalloc short[64];
            for (int n = 0; n < total; n++)
            {
                HandleRestart(n);
                Span<short> block = Block(c, n % blocksX, n / blocksX);
                if (_endOfBandRun > 0 && (!_parameters.IsRefinement || !block[_parameters.Start..(_parameters.End + 1)].ContainsAnyExcept((short)0)))
                {
                    // Nothing is coded for this block; the run was checked to end within the restart interval when it was read.
                    _endOfBandRun--;
                    _frame.CompletedMcus++;
                    continue;
                }

                if (_parameters.IsDc)
                {
                    block[0] = DecodeDc(c, block[0]);
                }
                else
                {
                    block.CopyTo(scratch);
                    if (_parameters.IsRefinement)
                    {
                        RefineAc(c, scratch);
                    }
                    else
                    {
                        DecodeAc(c, scratch);
                    }

                    int intervalEnd = _restartInterval > 0
                        ? Math.Min(total, ((n / _restartInterval) + 1) * _restartInterval)
                        : total;
                    if (_endOfBandRun > intervalEnd - n - 1)
                    {
                        throw new ImageCodecException("JPEG: an end-of-band run continues past the end of its restart interval or scan");
                    }

                    scratch.CopyTo(block);
                }

                _frame.CompletedMcus++;
            }
        }

        private void DecodeInterleavedDc()
        {
            // As in sequential scans, the values of an MCU are committed together, so that damage in the middle of an
            // MCU never leaves mixed colors behind.
            Span<short> values = stackalloc short[10]; // at most 10 blocks per MCU (checked with the scan header)
            int total = _frame.McusX * _frame.McusY;
            for (int n = 0; n < total; n++)
            {
                HandleRestart(n);
                int mcuX = n % _frame.McusX;
                int mcuY = n / _frame.McusX;
                int index = 0;
                foreach (Component c in _scan)
                {
                    for (int b = 0; b < c.H * c.V; b++)
                    {
                        values[index++] = DecodeDc(c, Block(c, (mcuX * c.H) + (b % c.H), (mcuY * c.V) + (b / c.H))[0]);
                    }
                }

                index = 0;
                foreach (Component c in _scan)
                {
                    for (int b = 0; b < c.H * c.V; b++)
                    {
                        Block(c, (mcuX * c.H) + (b % c.H), (mcuY * c.V) + (b / c.H))[0] = values[index++];
                    }
                }

                _frame.CompletedMcus++;
            }
        }

        private static Span<short> Block(Component c, int blockX, int blockY) =>
            c.Coefficients.AsSpan(((blockY * c.BlocksX) + blockX) * 64, 64);

        /// <summary>Called before each MCU: expects a restart marker where one is due (and checks for cancellation).</summary>
        private void HandleRestart(int mcu)
        {
            if (mcu % McusPerCancellationCheck == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            if (_restartInterval > 0 && mcu > 0 && mcu % _restartInterval == 0)
            {
                _reader.Restart(((mcu / _restartInterval) - 1) % 8);
                ResetPredictors();
            }
        }

        private readonly void ResetPredictors()
        {
            foreach (Component c in _scan)
            {
                c.DcPredictor = 0;
            }
        }

        /// <summary>Returns the DC coefficient after this scan (T.81 G.1.2.1), given its value before it.</summary>
        private short DecodeDc(Component c, short current)
        {
            if (_parameters.IsRefinement)
            {
                // One more bit of the two's complement value, whose lower bits are still zero.
                return (short)(current | (short)(_reader.ReadBits(1) << _parameters.Low));
            }

            int size = c.Dc!.Decode(ref _reader);
            if (size > 11)
            {
                throw new ImageCodecException("JPEG: invalid DC coefficient size");
            }

            long predictor = (long)c.DcPredictor + _reader.ReceiveExtend(size);
            long value = predictor << _parameters.Low;
            if (predictor is < short.MinValue or > short.MaxValue || value is < short.MinValue or > short.MaxValue)
            {
                throw new ImageCodecException("JPEG: DC coefficient out of range");
            }

            c.DcPredictor = (int)predictor;
            return (short)value;
        }

        /// <summary>First scan of an AC band (T.81 G.1.2.2).</summary>
        private void DecodeAc(Component c, scoped Span<short> block)
        {
            int k = _parameters.Start;
            while (k <= _parameters.End)
            {
                if (c.AcLookup is { } lookup)
                {
                    k = _reader.ReadCoefficients(lookup, k, _parameters.End, new ProgressiveBlock(block, _parameters.Low));
                    if (k > _parameters.End)
                    {
                        return;
                    }
                }

                int symbol = c.Ac!.Decode(ref _reader);
                int run = symbol >> 4;
                int size = symbol & 15;
                if (size == 0)
                {
                    if (run < 15)
                    {
                        _endOfBandRun = ReadEndOfBandRun(run) - 1; // this block is the first of the run
                        return;
                    }

                    k += 16; // ZRL: sixteen zeros
                    if (k > _parameters.End + 1)
                    {
                        throw new ImageCodecException("JPEG: ZRL run past the end of the spectral band");
                    }

                    continue;
                }

                if (size > 10)
                {
                    throw new ImageCodecException("JPEG: invalid AC coefficient size");
                }

                k += run;
                if (k > _parameters.End)
                {
                    throw new ImageCodecException("JPEG: AC coefficient run past the end of the spectral band");
                }

                int value = _reader.ReceiveExtend(size) << _parameters.Low;
                if (value is <= short.MinValue or > short.MaxValue)
                {
                    throw new ImageCodecException("JPEG: AC coefficient out of range");
                }

                block[k] = (short)value;
                k++;
            }
        }

        /// <summary>Refinement scan of an AC band (T.81 G.1.2.3).</summary>
        private void RefineAc(Component c, scoped Span<short> block)
        {
            int k = _parameters.Start;
            while (_endOfBandRun == 0 && k <= _parameters.End)
            {
                int symbol = c.Ac!.Decode(ref _reader);
                int run = symbol >> 4;
                int size = symbol & 15;
                if (size > 1)
                {
                    throw new ImageCodecException("JPEG: a refinement scan may only insert coefficients of magnitude 1");
                }

                if (size == 0 && run < 15)
                {
                    _endOfBandRun = ReadEndOfBandRun(run); // the corrections left in this block follow
                    break;
                }

                int inserted = 0; // ZRL: the sixteenth zero stays zero
                if (size == 1)
                {
                    inserted = _reader.ReadBits(1) != 0 ? 1 << _parameters.Low : -(1 << _parameters.Low);
                }

                // Pass `run` zero coefficients, correcting the nonzero ones in between, up to the one to fill.
                k = CorrectThroughZeros(block, k, run);
                if (k > _parameters.End)
                {
                    throw new ImageCodecException("JPEG: AC coefficient run past the end of the spectral band");
                }

                block[k] = (short)inserted;
                k++;
            }

            if (_endOfBandRun > 0)
            {
                CorrectThroughZeros(block, k, zeros: 64); // more than a band holds: correct all that is left of it
                _endOfBandRun--;
            }
        }

        /// <summary>
        /// Reads a correction bit for every nonzero coefficient from <paramref name="k"/> on, until <paramref name="zeros"/>
        /// zero coefficients have been passed; returns the index of the next zero, or one past the band.
        /// </summary>
        private int CorrectThroughZeros(scoped Span<short> block, int k, int zeros)
        {
            int bit = 1 << _parameters.Low;
            while (k <= _parameters.End)
            {
                short coefficient = block[k];
                if (coefficient == 0)
                {
                    if (zeros == 0)
                    {
                        break;
                    }

                    zeros--;
                }
                else if (_reader.ReadBits(1) != 0)
                {
                    // Cannot overflow: the value is a multiple of 2 * bit, as the scan order is enforced.
                    block[k] = (short)(coefficient > 0 ? coefficient + bit : coefficient - bit);
                }

                k++;
            }

            return k;
        }

        /// <summary>The length of an <c>EOBn</c> run: <c>2^n</c> plus n appended bits (1..32767 blocks).</summary>
        private int ReadEndOfBandRun(int n) => (1 << n) + _reader.ReadBits(n);
    }
}
