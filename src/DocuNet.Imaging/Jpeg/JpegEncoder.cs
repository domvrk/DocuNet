using System.Buffers;
using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// Writes baseline (SOF0) JFIF JPEG files with the standard Annex K Huffman tables, or progressive (SOF2) ones with
/// optimized tables.
/// </summary>
internal sealed partial class JpegEncoder
{
    /// <summary>The largest ICC profile chunk per APP2 segment: 65533 bytes of payload minus the 14-byte chunk header.</summary>
    internal const int MaxIccChunkBytes = MaxSegmentPayload - 14;

    /// <summary>The most payload bytes a marker segment can hold: its 16-bit length counts itself.</summary>
    internal const int MaxSegmentPayload = 65533;

    /// <summary>The quality used when <see cref="DocuNet.Core.Codecs.EncodeOptions.Quality"/> is not set.</summary>
    internal const int DefaultQuality = 90;

    /// <summary>How many bytes are gathered before they go to the output with one write; small enough to stay off the large object heap.</summary>
    internal const int OutputBufferBytes = 64 * 1024;

    private readonly Stream _output;

    /// <summary>The next bytes of the output, of which the first <see cref="_pendingBytes"/> are still to be written.</summary>
    private readonly byte[] _pending;
    private int _pendingBytes;
    private uint _bitBuffer;
    private int _bitCount;

    /// <summary>Checked for every row converted and every few MCUs written.</summary>
    private readonly CancellationToken _cancellationToken;

    /// <summary>How many MCUs are coded between two checks of the cancellation token.</summary>
    private const int McusPerCancellationCheck = 64;

    private JpegEncoder(Stream output, byte[] outputBuffer, CancellationToken cancellationToken)
    {
        _output = output;
        _pending = outputBuffer;
        _cancellationToken = cancellationToken;
    }

    /// <remarks>
    /// The output gets writes of <see cref="OutputBufferBytes"/> (the last one is shorter), so that one without a buffer of
    /// its own, such as a socket, does not see a call per byte. When encoding or a write fails, the bytes gathered since the
    /// last write are dropped: the output already holds a truncated file, or nothing.
    /// </remarks>
    /// <exception cref="ImageCodecException">The image is wider or taller than the 65535 pixels a JPEG frame can describe.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Encode(
        RasterImage image, Stream output, int quality, JpegEncoderOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Width > ushort.MaxValue || image.Height > ushort.MaxValue)
        {
            throw new ImageCodecException(
                $"JPEG: a {image.Width}x{image.Height} image exceeds the 65535 x 65535 pixel limit of the SOF header");
        }

        // JPEG samples are 8-bit: the other layouts are reduced to the four the encoder reads (alpha is composited over
        // white from Rgba32 and, staying one gray component with its gray ICC profile, from GrayAlpha16; 16-bit channels
        // are rounded to 8 bits).
        image = image.Format switch
        {
            PixelFormat.Bgra32 or PixelFormat.Rgba64 => image.ConvertTo(PixelFormat.Rgba32),
            PixelFormat.Bgr24 or PixelFormat.Rgb48 => image.ConvertTo(PixelFormat.Rgb24),
            PixelFormat.Gray16 => image.ConvertTo(PixelFormat.Gray8),
            _ => image,
        };

        byte[] outputBuffer = ArrayPool<byte>.Shared.Rent(OutputBufferBytes);
        try
        {
            var encoder = new JpegEncoder(output, outputBuffer, cancellationToken);
            encoder.WriteImage(image, quality, options);
            encoder.WritePending();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(outputBuffer);
        }
    }

    /// <summary>Writes the whole file, SOI to EOI, for an image in one of the four layouts the encoder reads.</summary>
    private void WriteImage(RasterImage image, int quality, JpegEncoderOptions options)
    {
        bool gray = image.Format is PixelFormat.Gray8 or PixelFormat.GrayAlpha16;
        (int h, int v) = gray
            ? (1, 1)
            : options.ChromaSubsampling switch
            {
                JpegChromaSubsampling.Yuv444 => (1, 1),
                JpegChromaSubsampling.Yuv422 => (2, 1),
                _ => (2, 2),
            };

        byte[] lumaQuant = JpegTables.ScaleQuantTable(JpegTables.StandardLuminanceQuant, quality);
        byte[] chromaQuant = JpegTables.ScaleQuantTable(JpegTables.StandardChrominanceQuant, quality);

        WriteHeaders(image, gray, h, v, lumaQuant, chromaQuant, options);
        Plane[] planes = gray ? [Plane.FromGray(image, _cancellationToken)] : Plane.FromColor(image, h, v, _cancellationToken);
        int mcusX = (image.Width + (8 * h) - 1) / (8 * h);
        int mcusY = (image.Height + (8 * v) - 1) / (8 * v);
        if (options.Progressive)
        {
            WriteProgressiveScans(planes, mcusX, mcusY, h, v, lumaQuant, chromaQuant, options.RestartInterval);
        }
        else
        {
            WriteScan(planes, mcusX, mcusY, h, v, lumaQuant, chromaQuant, options.RestartInterval);
        }

        Write([0xFF, 0xD9]); // EOI
    }

    /// <summary>Appends <paramref name="data"/> to the pending bytes, writing them out each time the buffer is full.</summary>
    private void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > _pending.Length - _pendingBytes)
        {
            int room = _pending.Length - _pendingBytes;
            data[..room].CopyTo(_pending.AsSpan(_pendingBytes));
            _pendingBytes = _pending.Length;
            WritePending();
            data = data[room..];
        }

        data.CopyTo(_pending.AsSpan(_pendingBytes));
        _pendingBytes += data.Length;
    }

    private void WriteByte(byte value)
    {
        if (_pendingBytes == _pending.Length)
        {
            WritePending();
        }

        _pending[_pendingBytes++] = value;
    }

    /// <summary>Writes the pending bytes to the output, as a span: the output cannot keep a reference to the pooled buffer.</summary>
    private void WritePending()
    {
        _output.Write(_pending.AsSpan(0, _pendingBytes));
        _pendingBytes = 0;
    }

    private void WriteHeaders(RasterImage image, bool gray, int h, int v, byte[] lumaQuant, byte[] chromaQuant, JpegEncoderOptions options)
    {
        Write([0xFF, 0xD8]); // SOI

        // APP0 JFIF 1.01 with the density in dots per inch.
        Span<byte> jfif = stackalloc byte[14];
        "JFIF\0"u8.CopyTo(jfif);
        jfif[5] = 1;
        jfif[6] = 1;
        jfif[7] = 1; // units: dots per inch
        BinaryPrimitives.WriteUInt16BigEndian(jfif[8..], ToDensity(image.DpiX));
        BinaryPrimitives.WriteUInt16BigEndian(jfif[10..], ToDensity(image.DpiY));
        WriteSegment(0xE0, jfif);
        WriteIccProfile(image, gray);
        WriteExifAndXmp(image);

        WriteQuantTable(0, lumaQuant);
        if (!gray)
        {
            WriteQuantTable(1, chromaQuant);
        }

        // SOF0 / SOF2: precision, height, width, then (id, sampling factors, quant table) per component.
        int components = gray ? 1 : 3;
        Span<byte> sof = stackalloc byte[6 + (components * 3)];
        sof[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(sof[1..], (ushort)image.Height);
        BinaryPrimitives.WriteUInt16BigEndian(sof[3..], (ushort)image.Width);
        sof[5] = (byte)components;
        for (int i = 0; i < components; i++)
        {
            sof[6 + (i * 3)] = (byte)(i + 1);
            sof[7 + (i * 3)] = i == 0 ? (byte)((h << 4) | v) : (byte)0x11;
            sof[8 + (i * 3)] = i == 0 ? (byte)0 : (byte)1;
        }

        WriteSegment(options.Progressive ? (byte)0xC2 : (byte)0xC0, sof);
        if (!options.Progressive)
        {
            WriteStandardHuffmanTables(gray);
        }

        if (options.RestartInterval > 0)
        {
            Span<byte> dri = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(dri, (ushort)options.RestartInterval);
            WriteSegment(0xDD, dri);
        }
    }

    private void WriteStandardHuffmanTables(bool gray)
    {
        WriteHuffmanTable(0x00, JpegTables.DcLuminanceBits, JpegTables.DcLuminanceValues);
        WriteHuffmanTable(0x10, JpegTables.AcLuminanceBits, JpegTables.AcLuminanceValues);
        if (!gray)
        {
            WriteHuffmanTable(0x01, JpegTables.DcChrominanceBits, JpegTables.DcChrominanceValues);
            WriteHuffmanTable(0x11, JpegTables.AcChrominanceBits, JpegTables.AcChrominanceValues);
        }
    }

    private void WriteSequentialScanHeader(int components)
    {
        // SOS: component selectors with (DC table << 4 | AC table), then Ss=0, Se=63, Ah/Al=0.
        Span<byte> sos = stackalloc byte[4 + (components * 2)];
        sos[0] = (byte)components;
        for (int i = 0; i < components; i++)
        {
            sos[1 + (i * 2)] = (byte)(i + 1);
            sos[2 + (i * 2)] = i == 0 ? (byte)0x00 : (byte)0x11;
        }

        sos[1 + (components * 2)] = 0;
        sos[2 + (components * 2)] = 63;
        sos[3 + (components * 2)] = 0;
        WriteSegment(0xDA, sos);
    }

    /// <summary>
    /// Writes the image's ICC profile as <c>APP2 "ICC_PROFILE\0"</c> chunks (ICC.1 Annex B.4) of at most
    /// <see cref="MaxIccChunkBytes"/> bytes each, numbered from 1, when the profile's color space matches the encoded
    /// channels (gray for one component, RGB for three). A profile needing more than 255 chunks cannot be represented
    /// and is left out.
    /// </summary>
    private void WriteIccProfile(RasterImage image, bool gray)
    {
        if (!ImageIO.ShouldWriteIccProfile(image, gray))
        {
            return;
        }

        ReadOnlySpan<byte> profile = image.IccProfile;
        int chunks = (profile.Length + MaxIccChunkBytes - 1) / MaxIccChunkBytes;
        if (chunks > byte.MaxValue)
        {
            return;
        }

        int header = JpegDecoder.IccChunkHeader.Length + 2;
        byte[] segment = new byte[header + Math.Min(profile.Length, MaxIccChunkBytes)];
        JpegDecoder.IccChunkHeader.CopyTo(segment);
        for (int i = 0; i < chunks; i++)
        {
            ReadOnlySpan<byte> part = profile.Slice(i * MaxIccChunkBytes, Math.Min(MaxIccChunkBytes, profile.Length - (i * MaxIccChunkBytes)));
            segment[header - 2] = (byte)(i + 1);
            segment[header - 1] = (byte)chunks;
            part.CopyTo(segment.AsSpan(header));
            WriteSegment(0xE2, segment.AsSpan(0, header + part.Length));
        }
    }

    /// <summary>
    /// Writes the image's EXIF profile as an <c>APP1 "Exif\0\0"</c> segment and its XMP packet as an
    /// <c>APP1 "http://ns.adobe.com/xap/1.0/\0"</c> segment. A marker segment holds at most 65533 payload bytes, so an
    /// EXIF profile over 65527 bytes or an XMP packet over 65504 bytes cannot be represented (multi-segment extended XMP
    /// is not written) and is left out.
    /// </summary>
    private void WriteExifAndXmp(RasterImage image)
    {
        WriteApp1(ExifMetadata.JpegIdentifier, image.ExifProfile);
        WriteApp1(JpegDecoder.XmpHeader, image.XmpProfile);
    }

    private void WriteApp1(ReadOnlySpan<byte> identifier, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload.Length > MaxSegmentPayload - identifier.Length)
        {
            return;
        }

        byte[] segment = new byte[identifier.Length + payload.Length];
        identifier.CopyTo(segment);
        payload.CopyTo(segment.AsSpan(identifier.Length));
        WriteSegment(0xE1, segment);
    }

    private static ushort ToDensity(double dpi) => (ushort)Math.Clamp(Math.Round(dpi), 1, ushort.MaxValue);

    private void WriteQuantTable(byte id, byte[] naturalOrder)
    {
        Span<byte> segment = stackalloc byte[65];
        segment[0] = id; // 8-bit precision
        for (int k = 0; k < 64; k++)
        {
            segment[1 + k] = naturalOrder[JpegTables.ZigzagToNatural[k]];
        }

        WriteSegment(0xDB, segment);
    }

    private void WriteHuffmanTable(byte classAndId, byte[] bits, byte[] values)
    {
        byte[] segment = new byte[17 + values.Length];
        segment[0] = classAndId;
        bits.CopyTo(segment, 1);
        values.CopyTo(segment, 17);
        WriteSegment(0xC4, segment);
    }

    private void WriteSegment(byte marker, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = [0xFF, marker, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], (ushort)(payload.Length + 2));
        Write(header);
        Write(payload);
    }

    private void WriteScan(Plane[] planes, int mcusX, int mcusY, int h, int v, byte[] lumaQuant, byte[] chromaQuant, int restartInterval)
    {
        WriteSequentialScanHeader(planes.Length);
        var lumaDc = HuffmanCode.Build(JpegTables.DcLuminanceBits, JpegTables.DcLuminanceValues);
        var lumaAc = HuffmanCode.Build(JpegTables.AcLuminanceBits, JpegTables.AcLuminanceValues);
        var chromaDc = HuffmanCode.Build(JpegTables.DcChrominanceBits, JpegTables.DcChrominanceValues);
        var chromaAc = HuffmanCode.Build(JpegTables.AcChrominanceBits, JpegTables.AcChrominanceValues);

        int[] predictors = new int[planes.Length];
        Span<float> samples = stackalloc float[64];
        Span<float> coefficients = stackalloc float[64];
        int total = mcusX * mcusY;

        for (int n = 0; n < total; n++)
        {
            if (n % McusPerCancellationCheck == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            if (restartInterval > 0 && n > 0 && n % restartInterval == 0)
            {
                FlushBits();
                Write([0xFF, (byte)(0xD0 + ((n / restartInterval) - 1) % 8)]);
                Array.Clear(predictors);
            }

            int mcuX = n % mcusX;
            int mcuY = n / mcusX;
            for (int p = 0; p < planes.Length; p++)
            {
                Plane plane = planes[p];
                bool luma = p == 0;
                int blocksH = luma ? h : 1;
                int blocksV = luma ? v : 1;
                for (int by = 0; by < blocksV; by++)
                {
                    for (int bx = 0; bx < blocksH; bx++)
                    {
                        plane.LoadBlock((((mcuX * blocksH) + bx) * 8), (((mcuY * blocksV) + by) * 8), samples);
                        JpegDct.Forward(samples, coefficients);
                        EncodeBlock(coefficients, luma ? lumaQuant : chromaQuant, ref predictors[p], luma ? lumaDc : chromaDc, luma ? lumaAc : chromaAc);
                    }
                }
            }
        }

        FlushBits();
    }

    private void EncodeBlock(ReadOnlySpan<float> coefficients, byte[] quant, ref int predictor, HuffmanCode dc, HuffmanCode ac)
    {
        Span<int> zz = stackalloc int[64];
        Quantize(coefficients, quant, zz);
        int dcValue = zz[0];
        int diff = dcValue - predictor;
        predictor = dcValue;
        int size = BitSize(diff);
        dc.Write(this, size);
        WriteMagnitude(diff, size);

        int run = 0;
        for (int k = 1; k < 64; k++)
        {
            int value = zz[k];
            if (value == 0)
            {
                run++;
                continue;
            }

            while (run > 15)
            {
                ac.Write(this, 0xF0); // ZRL: sixteen zeros
                run -= 16;
            }

            size = BitSize(value);
            ac.Write(this, (run << 4) | size);
            WriteMagnitude(value, size);
            run = 0;
        }

        if (run > 0)
        {
            ac.Write(this, 0x00); // EOB
        }
    }

    /// <summary>
    /// Quantizes natural-order coefficients into zigzag order, clamped to what 8-bit samples can produce: DC magnitudes
    /// fit in 11 bits and AC magnitudes in 10.
    /// </summary>
    private static void Quantize(ReadOnlySpan<float> coefficients, byte[] quant, Span<int> zigzag)
    {
        for (int k = 0; k < 64; k++)
        {
            int natural = JpegTables.ZigzagToNatural[k];
            int limit = k == 0 ? 2047 : 1023;
            zigzag[k] = Math.Clamp((int)MathF.Round(coefficients[natural] / quant[natural]), -limit, limit);
        }
    }

    private static int BitSize(int value)
    {
        uint magnitude = (uint)Math.Abs(value);
        return magnitude == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount(magnitude);
    }

    /// <summary>Writes the low <paramref name="size"/> bits of a value; negatives are stored as value - 1 (one's complement).</summary>
    private void WriteMagnitude(int value, int size)
    {
        if (size > 0)
        {
            WriteBits((uint)(value < 0 ? value - 1 : value) & ((1u << size) - 1), size);
        }
    }

    private void WriteBits(uint bits, int count)
    {
        _bitBuffer = (_bitBuffer << count) | bits;
        _bitCount += count;
        while (_bitCount >= 8)
        {
            byte b = (byte)(_bitBuffer >> (_bitCount - 8));
            WriteByte(b);
            if (b == 0xFF)
            {
                WriteByte(0x00); // byte stuffing: FF in data is followed by 00
            }

            _bitCount -= 8;
        }
    }

    /// <summary>Pads the last partial byte with one bits, as T.81 requires before a marker.</summary>
    private void FlushBits()
    {
        if (_bitCount > 0)
        {
            WriteBits((1u << (8 - _bitCount)) - 1, 8 - _bitCount);
        }

        _bitBuffer = 0;
        _bitCount = 0;
    }

    /// <summary>Encoding side of a canonical Huffman table: code and length per symbol.</summary>
    private sealed class HuffmanCode
    {
        private readonly ushort[] _codes = new ushort[256];
        private readonly byte[] _lengths = new byte[256];

        public static HuffmanCode Build(byte[] bits, byte[] values)
        {
            var table = new HuffmanCode();
            int code = 0;
            int k = 0;
            for (int length = 1; length <= 16; length++)
            {
                for (int i = 0; i < bits[length - 1]; i++)
                {
                    table._codes[values[k]] = (ushort)code;
                    table._lengths[values[k]] = (byte)length;
                    code++;
                    k++;
                }

                code <<= 1;
            }

            return table;
        }

        public void Write(JpegEncoder encoder, int symbol) => encoder.WriteBits(_codes[symbol], _lengths[symbol]);
    }

    /// <summary>A component sample plane (Y, Cb or Cr), read with edge replication beyond its size.</summary>
    private sealed class Plane(byte[] samples, int width, int height)
    {
        public int Width => width;

        public int Height => height;

        /// <summary>The samples of a <c>Gray8</c> image, or of a <c>GrayAlpha16</c> image composited over white.</summary>
        public static Plane FromGray(RasterImage image, CancellationToken cancellationToken)
        {
            byte[] samples = new byte[image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
                Span<byte> dst = samples.AsSpan(y * image.Width, image.Width);
                if (image.Format == PixelFormat.GrayAlpha16)
                {
                    for (int x = 0; x < dst.Length; x++)
                    {
                        // As the RGB path: g·α + 255·(1 − α), rounded.
                        float alpha = row[(x * 2) + 1] / 255f;
                        float g = (row[x * 2] * alpha) + (255f * (1 - alpha));
                        dst[x] = (byte)Math.Clamp(MathF.Round(g), 0, 255);
                    }
                }
                else
                {
                    row[..dst.Length].CopyTo(dst);
                }
            }

            return new Plane(samples, image.Width, image.Height);
        }

        /// <summary>
        /// Converts to YCbCr (alpha over white) and box-filters chroma down by h x v, accumulating each chroma
        /// row directly at the subsampled width (no full-resolution chroma planes are allocated).
        /// </summary>
        /// <remarks>
        /// Boxes that extend past the right or bottom edge average only the pixels inside the image, which is
        /// the same as replicating the edge pixels (every real pixel in such a box is repeated equally often).
        /// </remarks>
        public static Plane[] FromColor(RasterImage image, int h, int v, CancellationToken cancellationToken)
        {
            RasterImage source = image.Format is PixelFormat.Rgb24 or PixelFormat.Rgba32 ? image : image.ConvertTo(PixelFormat.Rgb24);
            int width = image.Width;
            int height = image.Height;
            int bpp = source.Format == PixelFormat.Rgba32 ? 4 : 3;
            int cw = (width + h - 1) / h;
            int ch = (height + v - 1) / v;
            byte[] luma = new byte[width * height];
            byte[] cbPlane = new byte[cw * ch];
            byte[] crPlane = new byte[cw * ch];
            float[] cbSum = new float[cw];
            float[] crSum = new float[cw];

            for (int cy = 0; cy < ch; cy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Clear(cbSum);
                Array.Clear(crSum);
                int rows = Math.Min(v, height - (cy * v));
                for (int dy = 0; dy < rows; dy++)
                {
                    int y = (cy * v) + dy;
                    ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
                    for (int x = 0; x < width; x++)
                    {
                        int s = x * bpp;
                        float r = row[s];
                        float g = row[s + 1];
                        float b = row[s + 2];
                        if (bpp == 4)
                        {
                            float alpha = row[s + 3] / 255f;
                            r = (r * alpha) + (255f * (1 - alpha));
                            g = (g * alpha) + (255f * (1 - alpha));
                            b = (b * alpha) + (255f * (1 - alpha));
                        }

                        luma[(y * width) + x] = (byte)Math.Clamp(MathF.Round((0.299f * r) + (0.587f * g) + (0.114f * b)), 0, 255);
                        int cx = x / h;
                        cbSum[cx] += (-0.168736f * r) - (0.331264f * g) + (0.5f * b) + 128f;
                        crSum[cx] += (0.5f * r) - (0.418688f * g) - (0.081312f * b) + 128f;
                    }
                }

                for (int cx = 0; cx < cw; cx++)
                {
                    float count = Math.Min(h, width - (cx * h)) * rows;
                    cbPlane[(cy * cw) + cx] = (byte)Math.Clamp(MathF.Round(cbSum[cx] / count), 0, 255);
                    crPlane[(cy * cw) + cx] = (byte)Math.Clamp(MathF.Round(crSum[cx] / count), 0, 255);
                }
            }

            return [new Plane(luma, width, height), new Plane(cbPlane, cw, ch), new Plane(crPlane, cw, ch)];
        }

        /// <summary>Loads the 8x8 block at (x0, y0), level-shifted by -128, replicating edge samples.</summary>
        public void LoadBlock(int x0, int y0, Span<float> block)
        {
            for (int y = 0; y < 8; y++)
            {
                int sy = Math.Min(y0 + y, height - 1);
                for (int x = 0; x < 8; x++)
                {
                    int sx = Math.Min(x0 + x, width - 1);
                    block[(y * 8) + x] = samples[(sy * width) + sx] - 128f;
                }
            }
        }
    }
}
