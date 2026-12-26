using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// Decoder of VP8 key frames, the lossy WebP bitstream (RFC 6386): frame and segment headers, quantization, intra
/// prediction (16x16 DC/V/H/TM, the ten 4x4 sub-block modes, 8x8 chroma), token decoding, the inverse Walsh-Hadamard and
/// DCT transforms and the simple and normal loop filters, into Y, U and V planes. <see cref="Vp8Frame.ToPixels"/>
/// converts them to RGB with the "fancy" (bilinear) chroma upsampling of libwebp, so the output matches it exactly.
/// </summary>
internal sealed class Vp8Decoder
{
    public const int HeaderSize = 10;

    private const int Bps = 32;
    private const int YOrigin = Bps + 1;
    private const int ModeDc = 0;
    private const int ModeTm = 1;
    private const int ModeVe = 2;
    private const int ModeHe = 3;

    private readonly byte[] _data;
    private readonly int _end;
    private readonly int _mbWidth;
    private readonly int _mbHeight;
    private readonly Vp8Frame _frame;

    private readonly int[] _segmentQuantizer = new int[4];
    private readonly int[] _segmentFilterLevel = new int[4];
    private readonly byte[] _segmentProbabilities = [255, 255, 255];
    private readonly int[] _refLfDelta = new int[4];
    private readonly int[] _modeLfDelta = new int[4];
    private readonly byte[] _coefficientProbabilities = Vp8Tables.DefaultCoefficientProbabilities.ToArray();
    private readonly QuantMatrix[] _quant = new QuantMatrix[4];
    private readonly FilterInfo[,] _filterStrengths = new FilterInfo[4, 2];

    private Vp8BoolDecoder _header = null!;
    private Vp8BoolDecoder[] _partitions = [];
    private bool _useSegment;
    private bool _updateMap;
    private bool _absoluteDelta;
    private int _filterLevel;
    private int _sharpness;
    private bool _useLfDelta;
    private int _filterType;
    private bool _useSkipProbability;
    private int _skipProbability;

    // Per macroblock column / current row contexts.
    private readonly byte[] _intraTop;
    private readonly byte[] _intraLeft = new byte[4];
    private readonly uint[] _nzTop;
    private readonly int[] _nzDcTop;
    private uint _nzLeft;
    private int _nzDcLeft;

    // The coefficients of the current macroblock, and what NzCodeBits says about each of its blocks (2 bits a block).
    private readonly short[] _coefficients = new short[384];
    private uint _nonZeroY;
    private uint _nonZeroUv;
    private readonly byte[] _yWork = new byte[Bps * 17];
    private readonly byte[] _uWork = new byte[Bps * 9];
    private readonly byte[] _vWork = new byte[Bps * 9];
    private readonly byte[] _subModes = new byte[16];
    private readonly FilterInfo[] _filters;

    private Vp8Decoder(byte[] data, int offset, int length, int width, int height, ImageDecodeLimits limits, bool? useVectors)
    {
        _data = data;
        _end = offset + length;
        _mbWidth = (width + 15) >> 4;
        _mbHeight = (height + 15) >> 4;
        int yStride = _mbWidth * 16;
        int uvStride = _mbWidth * 8;
        long lumaBytes = (long)yStride * _mbHeight * 16;
        ImageIO.CheckBuffer(lumaBytes, limits, WebpContainer.Fmt, "VP8 luma plane");
        _frame = new Vp8Frame(width, height, yStride, uvStride, _mbHeight, useVectors ?? Vp8Simd.ShouldUse(_mbWidth * _mbHeight));
        _intraTop = new byte[_mbWidth * 4];
        _nzTop = new uint[_mbWidth];
        _nzDcTop = new int[_mbWidth];
        _filters = new FilterInfo[_mbWidth * _mbHeight];
    }

    /// <summary>Reads the size of a VP8 key frame from the first 10 bytes of a <c>VP8 </c> chunk.</summary>
    /// <exception cref="ImageCodecException">The frame is truncated, not a displayable key frame, or malformed.</exception>
    public static (int Width, int Height) ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
        {
            throw new ImageCodecException("WebP: the VP8 frame header is truncated");
        }

        int bits = data[0] | (data[1] << 8) | (data[2] << 16);
        if ((bits & 1) != 0)
        {
            throw new ImageCodecException("WebP: the VP8 frame is not a key frame");
        }

        if (((bits >> 1) & 7) > 3)
        {
            throw new ImageCodecException("WebP: unknown VP8 profile");
        }

        if (((bits >> 4) & 1) == 0)
        {
            throw new ImageCodecException("WebP: the VP8 frame is not displayable");
        }

        if (data[3] != 0x9D || data[4] != 0x01 || data[5] != 0x2A)
        {
            throw new ImageCodecException("WebP: missing VP8 start code");
        }

        int width = (data[6] | (data[7] << 8)) & 0x3FFF;
        int height = (data[8] | (data[9] << 8)) & 0x3FFF;
        if (width == 0 || height == 0)
        {
            throw new ImageCodecException("WebP: the VP8 frame has an empty size");
        }

        return (width, height);
    }

    /// <summary>Decodes the key frame held in <paramref name="length"/> bytes of <paramref name="data"/> from <paramref name="offset"/>.</summary>
    /// <remarks><paramref name="useVectors"/> chooses between the vector and the scalar routines; by default <see cref="Vp8Simd"/> does.</remarks>
    /// <exception cref="ImageCodecException">The frame is malformed, truncated or over the limits.</exception>
    public static Vp8Frame Decode(
        byte[] data, int offset, int length, ImageDecodeLimits limits, CancellationToken cancellationToken, bool? useVectors = null)
    {
        (int width, int height) = ReadHeader(data.AsSpan(offset, Math.Min(length, HeaderSize)));
        ImageIO.CheckDimensions(width, height, limits, WebpContainer.Fmt);
        var decoder = new Vp8Decoder(data, offset, length, width, height, limits, useVectors);
        int bits = data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);
        int firstPartition = bits >> 5;
        decoder.ParseHeaders(offset + HeaderSize, firstPartition);
        decoder.DecodeMacroblocks(cancellationToken);
        decoder.FilterFrame(cancellationToken);
        return decoder._frame;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Headers (RFC 6386 §9)

    private void ParseHeaders(int start, int firstPartition)
    {
        if (firstPartition > _end - start)
        {
            throw new ImageCodecException("WebP: the VP8 first partition is truncated");
        }

        Vp8BoolDecoder br = _header = new Vp8BoolDecoder(_data, start, firstPartition);
        br.ReadBool(128); // color space: no effect on decoding
        br.ReadBool(128); // clamping type: pixels are always clamped

        _useSegment = br.ReadBool(128);
        if (_useSegment)
        {
            _updateMap = br.ReadBool(128);
            if (br.ReadBool(128))
            {
                _absoluteDelta = br.ReadBool(128);
                for (int s = 0; s < 4; s++)
                {
                    _segmentQuantizer[s] = br.ReadOptionalSigned(7);
                }

                for (int s = 0; s < 4; s++)
                {
                    _segmentFilterLevel[s] = br.ReadOptionalSigned(6);
                }
            }

            if (_updateMap)
            {
                for (int s = 0; s < 3; s++)
                {
                    _segmentProbabilities[s] = (byte)(br.ReadBool(128) ? br.ReadLiteral(8) : 255);
                }
            }
        }

        bool simpleFilter = br.ReadBool(128);
        _filterLevel = br.ReadLiteral(6);
        _sharpness = br.ReadLiteral(3);
        _useLfDelta = br.ReadBool(128);
        if (_useLfDelta && br.ReadBool(128))
        {
            for (int i = 0; i < 4; i++)
            {
                if (br.ReadBool(128))
                {
                    _refLfDelta[i] = br.ReadSignedLiteral(6);
                }
            }

            for (int i = 0; i < 4; i++)
            {
                if (br.ReadBool(128))
                {
                    _modeLfDelta[i] = br.ReadSignedLiteral(6);
                }
            }
        }

        _filterType = 0;
        if (_filterLevel > 0)
        {
            _filterType = simpleFilter ? 1 : 2;
        }

        ParsePartitions(br, start + firstPartition);
        ParseQuantizers(br);
        br.ReadBool(128); // refresh_entropy_probs: irrelevant for a single key frame

        ReadOnlySpan<byte> update = Vp8Tables.CoefficientUpdateProbabilities;
        for (int i = 0; i < _coefficientProbabilities.Length; i++)
        {
            if (br.ReadBool(update[i]))
            {
                _coefficientProbabilities[i] = (byte)br.ReadLiteral(8);
            }
        }

        _useSkipProbability = br.ReadBool(128);
        if (_useSkipProbability)
        {
            _skipProbability = br.ReadLiteral(8);
        }

        if (br.IsOverrun)
        {
            throw new ImageCodecException("WebP: the VP8 frame header is truncated");
        }

        PrecomputeFilterStrengths();
    }

    private void ParsePartitions(Vp8BoolDecoder br, int start)
    {
        int lastPartition = (1 << br.ReadLiteral(2)) - 1;
        int sizes = start;
        int partStart = start + (lastPartition * 3);
        if (partStart > _end)
        {
            throw new ImageCodecException("WebP: the VP8 partition table is truncated");
        }

        _partitions = new Vp8BoolDecoder[lastPartition + 1];
        for (int p = 0; p < lastPartition; p++)
        {
            int size = _data[sizes] | (_data[sizes + 1] << 8) | (_data[sizes + 2] << 16);
            size = Math.Min(size, _end - partStart);
            _partitions[p] = new Vp8BoolDecoder(_data, partStart, size);
            partStart += size;
            sizes += 3;
        }

        if (partStart >= _end)
        {
            throw new ImageCodecException("WebP: the VP8 token partitions are truncated");
        }

        _partitions[lastPartition] = new Vp8BoolDecoder(_data, partStart, _end - partStart);
    }

    private void ParseQuantizers(Vp8BoolDecoder br)
    {
        int baseQ = br.ReadLiteral(7);
        int dqY1Dc = br.ReadOptionalSigned(4);
        int dqY2Dc = br.ReadOptionalSigned(4);
        int dqY2Ac = br.ReadOptionalSigned(4);
        int dqUvDc = br.ReadOptionalSigned(4);
        int dqUvAc = br.ReadOptionalSigned(4);
        ReadOnlySpan<byte> dc = Vp8Tables.DcTable;
        ReadOnlySpan<ushort> ac = Vp8Tables.AcTable;
        for (int i = 0; i < 4; i++)
        {
            int q;
            if (_useSegment)
            {
                q = _segmentQuantizer[i] + (_absoluteDelta ? 0 : baseQ);
            }
            else if (i > 0)
            {
                _quant[i] = _quant[0];
                continue;
            }
            else
            {
                q = baseQ;
            }

            _quant[i] = new QuantMatrix(
                dc[Clip(q + dqY1Dc, 127)],
                ac[Clip(q, 127)],
                dc[Clip(q + dqY2Dc, 127)] * 2,
                Math.Max((ac[Clip(q + dqY2Ac, 127)] * 101581) >> 16, 8),
                dc[Clip(q + dqUvDc, 117)],
                ac[Clip(q + dqUvAc, 127)]);
        }
    }

    private static int Clip(int value, int max) => Math.Clamp(value, 0, max);

    private void PrecomputeFilterStrengths()
    {
        if (_filterType == 0)
        {
            return;
        }

        for (int s = 0; s < 4; s++)
        {
            int baseLevel = _filterLevel;
            if (_useSegment)
            {
                baseLevel = _segmentFilterLevel[s] + (_absoluteDelta ? 0 : _filterLevel);
            }

            for (int i4x4 = 0; i4x4 <= 1; i4x4++)
            {
                int level = baseLevel;
                if (_useLfDelta)
                {
                    level += _refLfDelta[0];
                    if (i4x4 == 1)
                    {
                        level += _modeLfDelta[0];
                    }
                }

                level = Clip(level, 63);
                if (level == 0)
                {
                    _filterStrengths[s, i4x4] = new FilterInfo(0, 0, 0, i4x4 == 1);
                    continue;
                }

                int interior = level;
                if (_sharpness > 0)
                {
                    interior >>= _sharpness > 4 ? 2 : 1;
                    interior = Math.Min(interior, 9 - _sharpness);
                }

                interior = Math.Max(interior, 1);
                int hevThreshold = (level >= 40 ? 1 : 0) + (level >= 15 ? 1 : 0);
                _filterStrengths[s, i4x4] = new FilterInfo((2 * level) + interior, interior, hevThreshold, i4x4 == 1);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Macroblocks (RFC 6386 §11, §13, §14)

    private void DecodeMacroblocks(CancellationToken cancellationToken)
    {
        for (int mbY = 0; mbY < _mbHeight; mbY++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Array.Clear(_intraLeft);
            _nzLeft = 0;
            _nzDcLeft = 0;
            Vp8BoolDecoder tokens = _partitions[mbY & (_partitions.Length - 1)];
            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                Macroblock block = ParseModes(mbX);
                bool skip = block.Skip;
                if (!skip)
                {
                    skip = ParseResiduals(mbX, block, tokens);
                }
                else
                {
                    _nonZeroY = _nonZeroUv = 0;
                    _nzLeft = _nzTop[mbX] = 0;
                    if (!block.IsI4x4)
                    {
                        _nzDcLeft = _nzDcTop[mbX] = 0;
                    }
                }

                if (_filterType > 0)
                {
                    FilterInfo strength = _filterStrengths[block.Segment, block.IsI4x4 ? 1 : 0];
                    _filters[(mbY * _mbWidth) + mbX] = strength with { Inner = strength.Inner || !skip };
                }

                Reconstruct(mbX, mbY, block);
            }

            if (_header.IsOverrun || tokens.IsOverrun)
            {
                throw new ImageCodecException("WebP: the VP8 data is truncated");
            }
        }
    }

    private Macroblock ParseModes(int mbX)
    {
        Vp8BoolDecoder br = _header;
        int segment = 0;
        if (_updateMap)
        {
            segment = br.ReadBool(_segmentProbabilities[0]) ? 2 : 0;
            int probability = _segmentProbabilities[1 + (segment >> 1)];
            segment += br.ReadBool(probability) ? 1 : 0;
        }

        bool skip = _useSkipProbability && br.ReadBool(_skipProbability);
        bool isI4x4 = !br.ReadBool(145);
        int yMode = ModeDc;
        Span<byte> top = _intraTop.AsSpan(mbX * 4, 4);
        if (!isI4x4)
        {
            if (br.ReadBool(156))
            {
                yMode = br.ReadBool(128) ? ModeTm : ModeHe;
            }
            else
            {
                yMode = br.ReadBool(163) ? ModeVe : ModeDc;
            }

            top.Fill((byte)yMode);
            _intraLeft.AsSpan().Fill((byte)yMode);
        }
        else
        {
            ReadOnlySpan<byte> probabilities = Vp8Tables.BModeProbabilities;
            ReadOnlySpan<sbyte> tree = Vp8Tables.BModeTree;
            for (int y = 0; y < 4; y++)
            {
                int mode = _intraLeft[y];
                for (int x = 0; x < 4; x++)
                {
                    ReadOnlySpan<byte> p = probabilities.Slice(((top[x] * 10) + mode) * 9, 9);
                    int i = 0;
                    do
                    {
                        i = tree[i + (br.ReadBool(p[i >> 1]) ? 1 : 0)];
                    }
                    while (i > 0);

                    mode = -i;
                    top[x] = (byte)mode;
                    _subModes[(y * 4) + x] = (byte)mode;
                }

                _intraLeft[y] = (byte)mode;
            }
        }

        int uvMode = ModeDc;
        if (br.ReadBool(142))
        {
            if (!br.ReadBool(114))
            {
                uvMode = ModeVe;
            }
            else
            {
                uvMode = br.ReadBool(183) ? ModeTm : ModeHe;
            }
        }

        return new Macroblock(segment, skip, isI4x4, yMode, uvMode);
    }

    /// <summary>Reads the coefficients of a macroblock; returns true when all of them are zero.</summary>
    private bool ParseResiduals(int mbX, Macroblock block, Vp8BoolDecoder tokens)
    {
        QuantMatrix q = _quant[block.Segment];
        Span<short> coefficients = _coefficients;
        coefficients.Clear();
        int first;
        int acType;
        if (!block.IsI4x4)
        {
            Span<short> dc = stackalloc short[16];
            dc.Clear();
            int ctx = _nzDcTop[mbX] + _nzDcLeft;
            int nz = ReadCoefficients(tokens, 1, ctx, q.Y2Dc, q.Y2Ac, 0, dc);
            _nzDcTop[mbX] = _nzDcLeft = nz > 0 ? 1 : 0;
            if (nz > 1)
            {
                InverseWalshHadamard(dc, coefficients);
            }
            else
            {
                short dc0 = (short)((dc[0] + 3) >> 3);
                for (int i = 0; i < 256; i += 16)
                {
                    coefficients[i] = dc0;
                }
            }

            first = 1;
            acType = 0;
        }
        else
        {
            first = 0;
            acType = 3;
        }

        uint tnz = _nzTop[mbX] & 0x0F;
        uint lnz = _nzLeft & 0x0F;
        uint nonZeroY = 0;
        int blockIndex = 0;
        for (int y = 0; y < 4; y++)
        {
            uint l = lnz & 1;
            uint nzCoefficients = 0;
            for (int x = 0; x < 4; x++, blockIndex++)
            {
                int ctx = (int)(l + (tnz & 1));
                Span<short> target = coefficients.Slice(blockIndex * 16, 16);
                int nz = ReadCoefficients(tokens, acType, ctx, q.Y1Dc, q.Y1Ac, first, target);
                l = nz > first ? 1u : 0u;
                tnz = (tnz >> 1) | (l << 7);
                nzCoefficients = NzCodeBits(nzCoefficients, nz, target[0] != 0);
            }

            tnz >>= 4;
            lnz = (lnz >> 1) | (l << 7);
            nonZeroY = (nonZeroY << 8) | nzCoefficients;
        }

        uint outTnz = tnz;
        uint outLnz = lnz >> 4;
        uint nonZeroUv = 0;
        for (int ch = 0; ch < 4; ch += 2)
        {
            uint nzCoefficients = 0;
            tnz = _nzTop[mbX] >> (4 + ch);
            lnz = _nzLeft >> (4 + ch);
            for (int y = 0; y < 2; y++)
            {
                uint l = lnz & 1;
                for (int x = 0; x < 2; x++, blockIndex++)
                {
                    int ctx = (int)(l + (tnz & 1));
                    Span<short> target = coefficients.Slice(blockIndex * 16, 16);
                    int nz = ReadCoefficients(tokens, 2, ctx, q.UvDc, q.UvAc, 0, target);
                    l = nz > 0 ? 1u : 0u;
                    tnz = (tnz >> 1) | (l << 3);
                    nzCoefficients = NzCodeBits(nzCoefficients, nz, target[0] != 0);
                }

                tnz >>= 2;
                lnz = (lnz >> 1) | (l << 5);
            }

            nonZeroUv |= nzCoefficients << (4 * ch);
            outTnz |= (tnz << 4) << ch;
            outLnz |= (lnz & 0xF0) << ch;
        }

        _nzTop[mbX] = outTnz;
        _nzLeft = outLnz;
        _nonZeroY = nonZeroY;
        _nonZeroUv = nonZeroUv;
        return (nonZeroY | nonZeroUv) == 0;
    }

    /// <summary>Appends the code of a block: 0 without coefficients, 1 with only the first (DC) one, 2 or 3 with more.</summary>
    private static uint NzCodeBits(uint nzCoefficients, int nz, bool dcNonZero)
    {
        uint code = dcNonZero ? 1u : 0u;
        if (nz > 1)
        {
            code = nz > 3 ? 3u : 2u;
        }

        return (nzCoefficients << 2) | code;
    }

    /// <summary>
    /// Reads the tokens of one 4x4 block from scan position <paramref name="n"/> (RFC 6386 §13), storing the dequantized
    /// coefficients in raster order; returns the position after the last token read.
    /// </summary>
    private int ReadCoefficients(Vp8BoolDecoder br, int type, int ctx, int dcQuant, int acQuant, int n, Span<short> output)
    {
        ReadOnlySpan<byte> bands = Vp8Tables.Bands;
        ReadOnlySpan<byte> zigzag = Vp8Tables.Zigzag;
        int typeBase = type * 8 * 3 * 11;
        int p = typeBase + (((bands[n] * 3) + ctx) * 11);
        byte[] probabilities = _coefficientProbabilities;
        for (; n < 16; n++)
        {
            if (!br.ReadBool(probabilities[p]))
            {
                return n;
            }

            while (!br.ReadBool(probabilities[p + 1]))
            {
                if (++n == 16)
                {
                    return 16;
                }

                p = typeBase + (bands[n] * 3 * 11);
            }

            int value;
            int nextCtx;
            if (!br.ReadBool(probabilities[p + 2]))
            {
                value = 1;
                nextCtx = 1;
            }
            else
            {
                value = ReadLargeValue(br, probabilities, p);
                nextCtx = 2;
            }

            int signed = br.ReadBool(128) ? -value : value;
            output[zigzag[n]] = unchecked((short)(signed * (n > 0 ? acQuant : dcQuant)));
            p = typeBase + (((bands[n + 1] * 3) + nextCtx) * 11);
        }

        return 16;
    }

    private static int ReadLargeValue(Vp8BoolDecoder br, byte[] probabilities, int p)
    {
        if (!br.ReadBool(probabilities[p + 3]))
        {
            if (!br.ReadBool(probabilities[p + 4]))
            {
                return 2;
            }

            return 3 + (br.ReadBool(probabilities[p + 5]) ? 1 : 0);
        }

        if (!br.ReadBool(probabilities[p + 6]))
        {
            if (!br.ReadBool(probabilities[p + 7]))
            {
                return 5 + (br.ReadBool(159) ? 1 : 0);
            }

            return 7 + (br.ReadBool(165) ? 2 : 0) + (br.ReadBool(145) ? 1 : 0);
        }

        int bit1 = br.ReadBool(probabilities[p + 8]) ? 1 : 0;
        int bit0 = br.ReadBool(probabilities[p + 9 + bit1]) ? 1 : 0;
        int category = (2 * bit1) + bit0;
        ReadOnlySpan<byte> table = category switch
        {
            0 => Vp8Tables.Cat3,
            1 => Vp8Tables.Cat4,
            2 => Vp8Tables.Cat5,
            _ => Vp8Tables.Cat6,
        };
        int value = 0;
        foreach (byte probability in table)
        {
            value = (value << 1) | (br.ReadBool(probability) ? 1 : 0);
        }

        return value + 3 + (8 << category);
    }

    private static void InverseWalshHadamard(ReadOnlySpan<short> input, Span<short> output)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a0 = input[i] + input[12 + i];
            int a1 = input[4 + i] + input[8 + i];
            int a2 = input[4 + i] - input[8 + i];
            int a3 = input[i] - input[12 + i];
            tmp[i] = a0 + a1;
            tmp[8 + i] = a0 - a1;
            tmp[4 + i] = a3 + a2;
            tmp[12 + i] = a3 - a2;
        }

        for (int i = 0; i < 4; i++)
        {
            int dc = tmp[i * 4] + 3;
            int a0 = dc + tmp[(i * 4) + 3];
            int a1 = tmp[(i * 4) + 1] + tmp[(i * 4) + 2];
            int a2 = tmp[(i * 4) + 1] - tmp[(i * 4) + 2];
            int a3 = dc - tmp[(i * 4) + 3];
            int o = i * 64;
            output[o] = (short)((a0 + a1) >> 3);
            output[o + 16] = (short)((a3 + a2) >> 3);
            output[o + 32] = (short)((a0 - a1) >> 3);
            output[o + 48] = (short)((a3 - a2) >> 3);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reconstruction

    private void Reconstruct(int mbX, int mbY, Macroblock block)
    {
        byte[] y = _yWork;
        byte[] u = _uWork;
        byte[] v = _vWork;
        Vp8Frame frame = _frame;
        int yStride = frame.YStride;
        int uvStride = frame.UvStride;

        // Top rows (with the top-right samples of the luma), the left column and the top-left corner, unfiltered.
        if (mbY > 0)
        {
            int above = ((mbY * 16) - 1) * yStride + (mbX * 16);
            frame.Y.AsSpan(above, 16).CopyTo(y.AsSpan(1, 16));
            if (mbX < _mbWidth - 1)
            {
                frame.Y.AsSpan(above + 16, 4).CopyTo(y.AsSpan(17, 4));
            }
            else
            {
                y.AsSpan(17, 4).Fill(frame.Y[above + 15]);
            }

            int uvAbove = ((mbY * 8) - 1) * uvStride + (mbX * 8);
            frame.U.AsSpan(uvAbove, 8).CopyTo(u.AsSpan(1, 8));
            frame.V.AsSpan(uvAbove, 8).CopyTo(v.AsSpan(1, 8));
            if (mbX > 0)
            {
                y[0] = frame.Y[above - 1];
                u[0] = frame.U[uvAbove - 1];
                v[0] = frame.V[uvAbove - 1];
            }
            else
            {
                y[0] = u[0] = v[0] = 129;
            }
        }
        else
        {
            y.AsSpan(0, 21).Fill(127);
            u.AsSpan(0, 9).Fill(127);
            v.AsSpan(0, 9).Fill(127);
        }

        // The left column is the right one of the macroblock before, which is still in the work buffers.
        for (int row = Bps; row < Bps * 17; row += Bps)
        {
            y[row] = mbX > 0 ? y[row + 16] : (byte)129;
        }

        for (int row = Bps; row < Bps * 9; row += Bps)
        {
            u[row] = mbX > 0 ? u[row + 8] : (byte)129;
            v[row] = mbX > 0 ? v[row + 8] : (byte)129;
        }

        // The 4x4 blocks of the right column below the first row use the macroblock's top-right samples.
        for (int row = 1; row < 4; row++)
        {
            y.AsSpan(17, 4).CopyTo(y.AsSpan(17 + (row * 4 * Bps), 4));
        }

        short[] coefficients = _coefficients;
        if (block.IsI4x4)
        {
            for (int n = 0; n < 16; n++)
            {
                int position = YOrigin + ((n >> 2) * 4 * Bps) + ((n & 3) * 4);
                Vp8Predictors.Predict4(_subModes[n], y, position, Bps);
                AddResidual(_nonZeroY >> (30 - (2 * n)), coefficients, n * 16, y, position);
            }
        }
        else
        {
            Vp8Predictors.Predict16(CheckMode(mbX, mbY, block.YMode), y, YOrigin, Bps);
            for (int n = 0; n < 16; n++)
            {
                AddResidual(_nonZeroY >> (30 - (2 * n)), coefficients, n * 16, y, YOrigin + ((n >> 2) * 4 * Bps) + ((n & 3) * 4));
            }
        }

        int uvMode = CheckMode(mbX, mbY, block.UvMode);
        Vp8Predictors.Predict8(uvMode, u, YOrigin, Bps);
        Vp8Predictors.Predict8(uvMode, v, YOrigin, Bps);
        for (int n = 0; n < 4; n++)
        {
            int position = YOrigin + ((n >> 1) * 4 * Bps) + ((n & 1) * 4);
            AddResidual(_nonZeroUv >> (6 - (2 * n)), coefficients, 256 + (n * 16), u, position);
            AddResidual(_nonZeroUv >> (14 - (2 * n)), coefficients, 320 + (n * 16), v, position);
        }

        Span<byte> target = frame.Y.AsSpan((mbY * 16 * yStride) + (mbX * 16));
        for (int j = 0; j < 16; j++)
        {
            y.AsSpan(YOrigin + (j * Bps), 16).CopyTo(target[(j * yStride)..]);
        }

        int uvPosition = (mbY * 8 * uvStride) + (mbX * 8);
        Span<byte> targetU = frame.U.AsSpan(uvPosition);
        Span<byte> targetV = frame.V.AsSpan(uvPosition);
        for (int j = 0; j < 8; j++)
        {
            u.AsSpan(YOrigin + (j * Bps), 8).CopyTo(targetU[(j * uvStride)..]);
            v.AsSpan(YOrigin + (j * Bps), 8).CopyTo(targetV[(j * uvStride)..]);
        }
    }

    /// <summary>DC prediction without the missing top or left samples on the edges of the frame.</summary>
    private static int CheckMode(int mbX, int mbY, int mode)
    {
        if (mode != ModeDc)
        {
            return mode;
        }

        if (mbX == 0)
        {
            return mbY == 0 ? Vp8Predictors.DcNoTopLeft : Vp8Predictors.DcNoLeft;
        }

        return mbY == 0 ? Vp8Predictors.DcNoTop : ModeDc;
    }

    /// <summary>Adds the residual of a 4x4 block; the two lowest bits of <paramref name="code"/> tell which coefficients it has.</summary>
    private void AddResidual(uint code, short[] coefficients, int offset, byte[] buffer, int position)
    {
        switch (code & 3)
        {
            case 0:
                break;
            case 1:
                Vp8Predictors.InverseTransformDcAdd(coefficients[offset], buffer, position, Bps);
                break;
            default:
                ReadOnlySpan<short> block = coefficients.AsSpan(offset, 16);
                if (_frame.UseVectors)
                {
                    Vp8TransformSimd.InverseTransformAdd(block, buffer.AsSpan(position), Bps);
                }
                else
                {
                    Vp8Predictors.InverseTransformAdd(block, buffer, position, Bps);
                }

                break;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Loop filter (RFC 6386 §15)

    private void FilterFrame(CancellationToken cancellationToken)
    {
        if (_filterType == 0)
        {
            return;
        }

        Vp8Frame frame = _frame;
        for (int mbY = 0; mbY < _mbHeight; mbY++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                FilterInfo info = _filters[(mbY * _mbWidth) + mbX];
                if (info.Limit == 0)
                {
                    continue;
                }

                int yPosition = (mbY * 16 * frame.YStride) + (mbX * 16);
                if (_filterType == 1)
                {
                    Vp8LoopFilter.SimpleMacroblock(frame.Y, yPosition, frame.YStride, mbX > 0, mbY > 0, info.Limit, info.Inner);
                }
                else
                {
                    int uvPosition = (mbY * 8 * frame.UvStride) + (mbX * 8);
                    Vp8LoopFilter.NormalMacroblock(frame, yPosition, uvPosition, mbX > 0, mbY > 0, info);
                }
            }
        }
    }

    private readonly record struct Macroblock(int Segment, bool Skip, bool IsI4x4, int YMode, int UvMode);

    private readonly record struct QuantMatrix(int Y1Dc, int Y1Ac, int Y2Dc, int Y2Ac, int UvDc, int UvAc);
}

/// <summary>The loop filter strength of a macroblock: edge limit (0: not filtered), interior limit, high edge variance threshold, and whether inner edges are filtered.</summary>
internal readonly record struct FilterInfo(int Limit, int Interior, int HevThreshold, bool Inner);
