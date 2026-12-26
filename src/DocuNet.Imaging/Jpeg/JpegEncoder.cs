using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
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

    /// <summary>The number of the next restart marker of the scan, 0 to 7.</summary>
    private int _restarts;

    /// <summary>Checked for every row converted, every few MCUs coded and every few bytes of them written.</summary>
    private readonly CancellationToken _cancellationToken;

    /// <summary>How many MCUs are coded between two checks of the cancellation token.</summary>
    private const int McusPerCancellationCheck = 64;

    /// <summary>How many bytes of a scan are written between two checks of the cancellation token.</summary>
    private const int BytesPerCancellationCheck = 1024;

    /// <summary>About how many pixels are coded as one piece on several threads, and on one.</summary>
    private const int ParallelChunkPixels = 16 * 1024;
    private const int SequentialChunkPixels = 256 * 1024;

    /// <summary>How many pieces per thread are coded before they are written; this bounds the coded data in memory.</summary>
    private const int ChunksPerWorker = 4;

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

        // JPEG samples are 8-bit: 16-bit channels are rounded. Alpha is kept until the samples are read, which composites it
        // over white; gray with alpha stays one gray component with its gray ICC profile.
        image = image.Format switch
        {
            PixelFormat.Rgba64 => image.ConvertTo(PixelFormat.Rgba32),
            PixelFormat.Rgb48 => image.ConvertTo(PixelFormat.Rgb24),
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

    /// <summary>Writes the whole file, SOI to EOI, for an image with 8-bit channels or in black and white.</summary>
    private void WriteImage(RasterImage image, int quality, JpegEncoderOptions options)
    {
        bool gray = IsGray(image);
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

        // Black and white becomes a color image, but only here: the conversion drops an RGB profile, which was just written.
        var grid = new McuGrid(image.Format == PixelFormat.Mono1 ? image.ConvertTo(PixelFormat.Rgb24) : image, h, v, lumaQuant, chromaQuant);
        if (options.Progressive)
        {
            WriteProgressiveScans(grid, options.RestartInterval);
        }
        else
        {
            WriteScan(grid, options.RestartInterval);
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
        _cancellationToken.ThrowIfCancellationRequested();
        _output.Write(_pending.AsSpan(0, _pendingBytes));
        _pendingBytes = 0;
    }

    private static bool IsGray(RasterImage image) => image.Format is PixelFormat.Gray8 or PixelFormat.GrayAlpha16;

    private void WriteHeaders(RasterImage image, bool gray, int h, int v, byte[] lumaQuant, byte[] chromaQuant, JpegEncoderOptions options)
    {
        Write([0xFF, 0xD8]); // SOI

        // APP0 JFIF 1.01 with the density in dots per inch.
        byte[] jfif = new byte[14];
        "JFIF\0"u8.CopyTo(jfif);
        jfif[5] = 1;
        jfif[6] = 1;
        jfif[7] = 1; // units: dots per inch
        BinaryPrimitives.WriteUInt16BigEndian(jfif.AsSpan(8), ToDensity(image.DpiX));
        BinaryPrimitives.WriteUInt16BigEndian(jfif.AsSpan(10), ToDensity(image.DpiY));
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
        byte[] sof = new byte[6 + (components * 3)];
        sof[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(1), (ushort)image.Height);
        BinaryPrimitives.WriteUInt16BigEndian(sof.AsSpan(3), (ushort)image.Width);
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
            byte[] dri = new byte[2];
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
        WriteSegment(0xDA, components == 1 ? [1, 1, 0x00, 0, 63, 0] : [3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0]);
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
        byte[] segment = new byte[65];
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

    /// <summary>
    /// Writes the single scan of a baseline image. Groups of MCU rows are coded independently of each other and written in
    /// order.
    /// </summary>
    private void WriteScan(McuGrid grid, int restartInterval)
    {
        WriteSequentialScanHeader(grid.Components);
        var coder = new McuCoder(grid, restartInterval, _cancellationToken);
        if (grid.Workers > 1)
        {
            WriteChunksInParallel(grid, coder);
        }
        else
        {
            using var samples = new McuRow(grid);
            using var bits = new JpegBitBuffer();
            for (int row = 0; row < grid.McusY; row += grid.RowsPerChunk)
            {
                coder.EncodeRows(bits, samples, row, grid.RowsPerChunk);
                Append(bits);
            }
        }

        EndScan();
    }

    /// <summary>Codes a limited number of chunks at a time on several threads, then writes them on this one.</summary>
    private void WriteChunksInParallel(McuGrid grid, McuCoder coder)
    {
        int total = (grid.McusY + grid.RowsPerChunk - 1) / grid.RowsPerChunk;
        var chunks = new JpegBitBuffer[Math.Min(total, grid.Workers * ChunksPerWorker)];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = new JpegBitBuffer();
        }

        try
        {
            for (int first = 0; first < total; first += chunks.Length)
            {
                int start = first;
                int count = Math.Min(chunks.Length, total - first);
                grid.ForEach(count, (samples, i) => coder.EncodeRows(chunks[i], samples, (start + i) * grid.RowsPerChunk, grid.RowsPerChunk));
                for (int i = 0; i < count; i++)
                {
                    Append(chunks[i]);
                }
            }
        }
        finally
        {
            Array.ForEach(chunks, chunk => chunk.Dispose());
        }
    }

    /// <summary>Appends the ended intervals of <paramref name="bits"/> to the scan, with a restart marker between each two.</summary>
    private void Append(JpegBitBuffer bits)
    {
        int start = 0;
        for (int i = 0; i < bits.IntervalEnds.Count; i++)
        {
            if (i % BytesPerCancellationCheck == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            if (i > 0)
            {
                FlushBits();
                Write([0xFF, (byte)(0xD0 + _restarts)]);
                _restarts = (_restarts + 1) % 8;
            }

            int end = bits.IntervalEnds[i];
            AppendBits(bits.Bytes[start..], end - (start * 8));
            start = (end + 7) / 8;
        }
    }

    private void EndScan()
    {
        FlushBits();
        _restarts = 0;
    }

    /// <summary>Appends the first <paramref name="count"/> bits of <paramref name="bytes"/> to the scan.</summary>
    private void AppendBits(ReadOnlySpan<byte> bytes, int count)
    {
        int whole = count / 8;
        for (int i = 0; i < whole; i++)
        {
            if (i % BytesPerCancellationCheck == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            WriteBits(bytes[i], 8);
        }

        int rest = count % 8;
        if (rest > 0)
        {
            WriteBits((uint)bytes[whole] >> (8 - rest), rest);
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
        /// <summary>The code in the bits from 8 on, its length below.</summary>
        private readonly uint[] _codes = new uint[256];

        public static HuffmanCode Build(byte[] bits, byte[] values)
        {
            var table = new HuffmanCode();
            uint code = 0;
            int k = 0;
            for (int length = 1; length <= 16; length++)
            {
                for (int i = 0; i < bits[length - 1]; i++)
                {
                    table._codes[values[k]] = (code << 8) | (uint)length;
                    code++;
                    k++;
                }

                code <<= 1;
            }

            return table;
        }

        /// <summary>
        /// Writes the code of <paramref name="symbol"/>, then the low <paramref name="size"/> bits (at most 16) of
        /// <paramref name="value"/>; negatives are stored as value - 1 (one's complement).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Write(JpegBitBuffer output, int symbol, int value = 0, int size = 0)
        {
            uint code = _codes[symbol];
            uint magnitude = (uint)(value + (value >> 31)) & ((1u << size) - 1);
            output.Write(((code >> 8) << size) | magnitude, (int)(code & 0xFF) + size);
        }
    }
}
