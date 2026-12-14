using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <summary>Decodes baseline (SOF0) and extended sequential (SOF1, 8-bit) Huffman JPEGs.</summary>
/// <remarks>
/// <para>A JPEG file is a sequence of marker segments (<c>FF xx</c>, mostly followed by a 2-byte length):</para>
/// <code>
/// SOI  FFD8                 start of image
/// APP0 FFE0 "JFIF"          density (DPI); APP14 "Adobe" tells RGB from YCbCr
/// APP2 FFE2 "ICC_PROFILE"   embedded ICC profile, split over numbered chunks
/// DQT  FFDB                 quantization tables (zigzag order, 8 or 16 bit)
/// SOF0 FFC0 / SOF1 FFC1     frame: size, components with sampling factors and table ids
/// DHT  FFC4                 Huffman tables
/// DRI  FFDD                 restart interval (MCUs between RSTn markers)
/// SOS  FFDA                 scan header, followed directly by entropy-coded data
/// EOI  FFD9                 end of image
/// </code>
/// <para>
/// The image is cut into MCUs (minimum coded units). With sampling factors H x V per component, an MCU covers
/// 8*Hmax x 8*Vmax pixels and holds H x V 8x8 blocks of each component, so subsampled chroma (H=V=1 next to a
/// 2x2 luma) covers twice the area per sample. Each block is Huffman-decoded (DC as a difference from the
/// previous block), dequantized, inverse-DCT'd and stored in a per-component sample plane; planes are then
/// upsampled and converted to RGB.
/// </para>
/// </remarks>
internal sealed class JpegDecoder
{
    private const string Fmt = "JPEG";

    /// <summary>The identifier that starts an APP2 segment carrying an ICC profile chunk.</summary>
    internal static ReadOnlySpan<byte> IccChunkHeader => "ICC_PROFILE\0"u8;

    private readonly byte[] _data;
    private readonly ImageDecodeLimits _limits;
    private readonly ushort[]?[] _quantTables = new ushort[]?[4]; // zigzag order
    private readonly bool[] _quantIs16Bit = new bool[4];
    private readonly JpegHuffmanTable?[] _dcTables = new JpegHuffmanTable?[4];
    private readonly JpegHuffmanTable?[] _acTables = new JpegHuffmanTable?[4];
    private Frame? _frame;
    private int _restartInterval;
    private int _adobeTransform = -1;
    private double _dpiX = 72.0;
    private double _dpiY = 72.0;
    private bool _decodedScan;
    private readonly int? _colorTransform;
    private readonly bool _lenient;
    private readonly JpegIccChunks _icc;
    private string? _recovery;

    private JpegDecoder(byte[] data, ImageDecodeLimits limits, int? colorTransform, bool lenient)
    {
        _icc = new JpegIccChunks(limits.MaxIccProfileBytes);
        _data = data;
        _limits = limits;
        _colorTransform = colorTransform;
        _lenient = lenient;
    }

    public static RasterImage Decode(byte[] data, ImageDecodeLimits limits) =>
        new JpegDecoder(data, limits, colorTransform: null, lenient: false).Run();

    /// <summary>
    /// Decodes with an external color-transform hint for 3-component images (PDF <c>/DCTDecode /ColorTransform</c>):
    /// 0 keeps the samples as RGB, any other value converts YCbCr to RGB. An Adobe <c>APP14</c> marker in the data
    /// takes precedence over the hint; without either, the component ids decide (as in <see cref="Decode(byte[], ImageDecodeLimits)"/>).
    /// </summary>
    internal static RasterImage Decode(byte[] data, ImageDecodeLimits limits, int? colorTransform) =>
        new JpegDecoder(data, limits, colorTransform, lenient: false).Run();

    /// <summary>
    /// Decodes like <see cref="Decode(byte[], ImageDecodeLimits, int?)"/>; with <paramref name="lenient"/> set, damaged
    /// entropy-coded data (a truncated scan, a missing or out-of-sequence restart marker, a missing <c>EOI</c>, an
    /// invalid Huffman code) no longer fails the image: every MCU decoded before the damage is kept and the remaining
    /// blocks stay neutral gray.
    /// </summary>
    /// <remarks>
    /// Leniency covers only the entropy-coded data. The headers (SOF, DQT, DHT, SOS) are validated as strictly as
    /// ever, and every <see cref="ImageDecodeLimits"/> budget is enforced before anything is allocated.
    /// </remarks>
    /// <param name="data">The complete JPEG file.</param>
    /// <param name="limits">Decode budgets.</param>
    /// <param name="colorTransform">An explicit Adobe color transform (0 or 1) overriding the file's, or null.</param>
    /// <param name="lenient">True to keep the MCUs decoded before damaged entropy-coded data.</param>
    /// <param name="recovery">Describes what was recovered from, or null when the data was intact.</param>
    internal static RasterImage Decode(byte[] data, ImageDecodeLimits limits, int? colorTransform, bool lenient, out string? recovery)
    {
        var decoder = new JpegDecoder(data, limits, colorTransform, lenient);
        RasterImage image = decoder.Run();
        recovery = decoder._recovery;
        return image;
    }

    private RasterImage Run()
    {
        if (_data.Length < 4 || _data[0] != 0xFF || _data[1] != 0xD8)
        {
            throw new ImageCodecException("JPEG: missing SOI marker");
        }

        int pos = 2;
        bool sawEoi = false;
        while (TryFindMarker(ref pos, out byte marker))
        {
            if (marker == 0xD9)
            {
                sawEoi = true;
                break;
            }

            if (marker == 0x01)
            {
                continue; // TEM: standalone marker without a length
            }

            if (marker is 0xD8 or (>= 0xD0 and <= 0xD7))
            {
                throw new ImageCodecException($"JPEG: unexpected marker FF{marker:X2} outside its allowed position");
            }

            if (pos + 2 > _data.Length)
            {
                throw new ImageCodecException("JPEG: truncated marker segment");
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(pos));
            if (length < 2 || pos + length > _data.Length)
            {
                throw new ImageCodecException($"JPEG: marker FF{marker:X2} has invalid length {length}");
            }

            ReadOnlySpan<byte> segment = _data.AsSpan(pos + 2, length - 2);
            pos += length;
            pos = HandleSegment(marker, segment, pos);
        }

        if (_frame is null || !_decodedScan)
        {
            throw new ImageCodecException("JPEG: no frame or scan data found");
        }

        if (!sawEoi)
        {
            Recover("JPEG: missing EOI marker (the file is truncated)");
        }

        foreach (Component c in _frame.Components)
        {
            if (!c.Decoded)
            {
                Recover($"JPEG: component {c.Id} is declared in the frame but never decoded by a scan");
            }
        }

        return ImageIO.AttachIccProfile(BuildImage(_frame), _icc.Assemble());
    }

    /// <summary>Strict mode: throws <paramref name="message"/>. Lenient mode: records it (the first one) and carries on.</summary>
    private void Recover(string message)
    {
        if (!_lenient)
        {
            throw new ImageCodecException(message);
        }

        _recovery ??= message;
    }

    /// <summary>Advances to the next marker (skipping fill bytes and any junk) and returns its code.</summary>
    private bool TryFindMarker(ref int pos, out byte marker)
    {
        while (pos + 1 < _data.Length)
        {
            if (_data[pos] == 0xFF && _data[pos + 1] is not (0x00 or 0xFF))
            {
                marker = _data[pos + 1];
                pos += 2;
                return true;
            }

            pos++;
        }

        marker = 0;
        return false;
    }

    private int HandleSegment(byte marker, ReadOnlySpan<byte> segment, int pos)
    {
        switch (marker)
        {
            case 0xC0 or 0xC1:
                ReadFrame(segment, baseline: marker == 0xC0);
                break;
            case 0xC4:
                ReadHuffmanTables(segment);
                break;
            case 0xDB:
                ReadQuantTables(segment);
                break;
            case 0xDD:
                if (segment.Length < 2)
                {
                    throw new ImageCodecException("JPEG: DRI segment is too short");
                }

                _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(segment);
                break;
            case 0xDA:
                return ReadScan(segment, pos);
            case 0xE2:
                _icc.Add(segment);
                break;
            case 0xE0:
                ReadJfif(segment);
                break;
            case 0xEE:
                if (segment.Length >= 12 && segment.StartsWith("Adobe"u8))
                {
                    _adobeTransform = segment[11];
                }

                break;
            case >= 0xC2 and <= 0xCF when marker is not (0xC4 or 0xC8 or 0xCC):
                throw new ImageCodecException(
                    $"JPEG: unsupported coding process (SOF{marker - 0xC0}); only baseline and extended sequential Huffman JPEGs are supported");
            default:
                break; // APPn, COM and other segments carry nothing we need
        }

        return pos;
    }

    /// <summary>
    /// Reads just the embedded ICC profile of a JPEG file (its <c>APP2 "ICC_PROFILE"</c> chunks before the first scan),
    /// without decoding any image data and without changing <paramref name="jpeg"/>; null when there is none, or when it
    /// is incomplete, inconsistent or over <paramref name="maxBytes"/>.
    /// </summary>
    internal static byte[]? ReadIccProfile(ReadOnlySpan<byte> jpeg, int maxBytes)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            return null;
        }

        var chunks = new JpegIccChunks(maxBytes);
        int pos = 2;
        while (pos + 1 < jpeg.Length)
        {
            if (jpeg[pos] != 0xFF)
            {
                return null; // not a marker: malformed header
            }

            byte marker = jpeg[pos + 1];
            pos += 2;
            if (marker == 0xFF)
            {
                pos--; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue; // standalone markers carry no length
            }

            if (marker is 0xDA or 0xD9 || pos + 2 > jpeg.Length)
            {
                break; // the first scan (or the end) ends the header segments
            }

            int length = (jpeg[pos] << 8) | jpeg[pos + 1];
            if (length < 2 || pos + length > jpeg.Length)
            {
                return null;
            }

            if (marker == 0xE2)
            {
                chunks.Add(jpeg.Slice(pos + 2, length - 2));
            }

            pos += length;
        }

        return chunks.Assemble();
    }

    private void ReadJfif(ReadOnlySpan<byte> segment)
    {
        // "JFIF\0", version (2), units (1), Xdensity (2), Ydensity (2), thumbnail size (2) ...
        if (segment.Length < 12 || !segment.StartsWith("JFIF\0"u8))
        {
            return;
        }

        byte units = segment[7];
        int densityX = BinaryPrimitives.ReadUInt16BigEndian(segment[8..]);
        int densityY = BinaryPrimitives.ReadUInt16BigEndian(segment[10..]);
        if (densityX == 0 || densityY == 0)
        {
            return;
        }

        if (units == 1)
        {
            _dpiX = densityX;
            _dpiY = densityY;
        }
        else if (units == 2)
        {
            _dpiX = ImageIO.SanitizeDpi(densityX * 2.54);
            _dpiY = ImageIO.SanitizeDpi(densityY * 2.54);
        }
    }

    private void ReadQuantTables(ReadOnlySpan<byte> segment)
    {
        while (!segment.IsEmpty)
        {
            int precision = segment[0] >> 4;
            int id = segment[0] & 15;
            int size = precision == 0 ? 64 : 128;
            if (precision > 1 || id > 3 || segment.Length < 1 + size)
            {
                throw new ImageCodecException("JPEG: invalid DQT segment");
            }

            ushort[] table = new ushort[64];
            for (int i = 0; i < 64; i++)
            {
                table[i] = precision == 0 ? segment[1 + i] : BinaryPrimitives.ReadUInt16BigEndian(segment[(1 + (i * 2))..]);
                if (table[i] == 0)
                {
                    throw new ImageCodecException("JPEG: quantization table contains a zero entry");
                }
            }

            _quantTables[id] = table;
            _quantIs16Bit[id] = precision == 1;
            segment = segment[(1 + size)..];
        }
    }

    private void ReadHuffmanTables(ReadOnlySpan<byte> segment)
    {
        while (!segment.IsEmpty)
        {
            if (segment.Length < 17)
            {
                throw new ImageCodecException("JPEG: truncated DHT segment");
            }

            int tableClass = segment[0] >> 4;
            int id = segment[0] & 15;
            ReadOnlySpan<byte> counts = segment.Slice(1, 16);
            int total = 0;
            foreach (byte count in counts)
            {
                total += count;
            }

            if (tableClass > 1 || id > 3 || total > 256 || segment.Length < 17 + total)
            {
                throw new ImageCodecException("JPEG: invalid DHT segment");
            }

            var table = new JpegHuffmanTable(counts, segment.Slice(17, total));
            if (tableClass == 0)
            {
                _dcTables[id] = table;
            }
            else
            {
                _acTables[id] = table;
            }

            segment = segment[(17 + total)..];
        }
    }

    private void ReadFrame(ReadOnlySpan<byte> segment, bool baseline)
    {
        if (_frame is not null)
        {
            throw new ImageCodecException("JPEG: more than one frame header");
        }

        if (segment.Length < 6)
        {
            throw new ImageCodecException("JPEG: truncated SOF segment");
        }

        if (segment[0] != 8)
        {
            throw new ImageCodecException($"JPEG: unsupported sample precision {segment[0]} (only 8-bit is supported)");
        }

        int height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
        int count = segment[5];
        if (height == 0)
        {
            throw new ImageCodecException("JPEG: images whose height is set by a DNL marker are not supported");
        }

        ImageIO.CheckDimensions(width, height, _limits, Fmt);
        if (count is not (1 or 3) || segment.Length < 6 + (count * 3))
        {
            throw new ImageCodecException($"JPEG: unsupported component count {count} (expected 1 or 3)");
        }

        var components = new Component[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> c = segment.Slice(6 + (i * 3), 3);
            int h = c[1] >> 4;
            int v = c[1] & 15;
            if (h is < 1 or > 4 || v is < 1 or > 4 || c[2] > 3)
            {
                throw new ImageCodecException("JPEG: invalid component sampling factors or quantization table id");
            }

            for (int j = 0; j < i; j++)
            {
                if (components[j].Id == c[0])
                {
                    throw new ImageCodecException("JPEG: duplicate component id");
                }
            }

            components[i] = new Component(c[0], h, v, c[2]);
        }

        _frame = new Frame(width, height, components, baseline, _limits, neutralFill: _lenient);
    }

    private int ReadScan(ReadOnlySpan<byte> segment, int pos)
    {
        Frame frame = _frame ?? throw new ImageCodecException("JPEG: SOS before SOF");
        int count = segment.IsEmpty ? 0 : segment[0];
        if (count is < 1 or > 4 || segment.Length < 4 + (count * 2))
        {
            throw new ImageCodecException("JPEG: invalid SOS segment");
        }

        var scan = new Component[count];
        for (int i = 0; i < count; i++)
        {
            byte id = segment[1 + (i * 2)];
            byte tables = segment[2 + (i * 2)];
            Component component = Array.Find(frame.Components, c => c.Id == id)
                ?? throw new ImageCodecException($"JPEG: scan references unknown component {id}");
            if (component.Decoded)
            {
                throw new ImageCodecException($"JPEG: component {id} is coded by more than one scan");
            }

            component.Decoded = true;
            int dcId = tables >> 4;
            int acId = tables & 15;
            if (dcId > 3 || acId > 3)
            {
                throw new ImageCodecException("JPEG: invalid Huffman table id in SOS");
            }

            component.Dc = _dcTables[dcId] ?? throw new ImageCodecException("JPEG: scan uses an undefined DC Huffman table");
            component.Ac = _acTables[acId] ?? throw new ImageCodecException("JPEG: scan uses an undefined AC Huffman table");
            component.Quant = _quantTables[component.QuantId] ?? throw new ImageCodecException("JPEG: component uses an undefined quantization table");
            if (frame.Baseline && _quantIs16Bit[component.QuantId])
            {
                throw new ImageCodecException("JPEG: baseline (SOF0) frames may not use 16-bit quantization tables");
            }

            scan[i] = component;
        }

        int spectralStart = segment[1 + (count * 2)];
        int spectralEnd = segment[2 + (count * 2)];
        if (spectralStart != 0 || spectralEnd != 63 || segment[3 + (count * 2)] != 0)
        {
            throw new ImageCodecException("JPEG: invalid spectral selection for a sequential scan");
        }

        if (count > 1 && Frame.BlocksPerMcu(scan) > 10)
        {
            throw new ImageCodecException("JPEG: an MCU may hold at most 10 blocks");
        }

        int end;
        try
        {
            end = new ScanDecoder(frame, scan, _restartInterval, _data, pos).Run();
        }
        catch (ImageCodecException ex) when (_lenient && !ex.IsLimitExceeded)
        {
            // Not a single complete MCU: there is nothing to recover, and painting a uniform gray box over the page
            // would be worse than skipping the image.
            if (frame.CompletedMcus == 0)
            {
                throw new ImageCodecException($"{ex.Message}; no complete MCU could be decoded", ex);
            }

            // Damaged entropy data: keep the MCUs decoded so far (the rest stay neutral) and stop reading the file,
            // since the position of any later marker is unknown.
            Recover($"{ex.Message}; the image was decoded up to the damage");
            end = _data.Length;
        }

        _decodedScan = true;
        return end;
    }

    private RasterImage BuildImage(Frame frame)
    {
        int width = frame.Width;
        int height = frame.Height;
        Component[] comps = frame.Components;

        if (comps.Length == 1)
        {
            byte[] gray = new byte[ImageIO.CheckPixelBuffer(width, height, PixelFormat.Gray8, _limits, Fmt)];
            Component c = comps[0];
            for (int y = 0; y < height; y++)
            {
                c.Plane.AsSpan(y * c.PlaneWidth, width).CopyTo(gray.AsSpan(y * width));
            }

            return new RasterImage(width, height, PixelFormat.Gray8, gray, _dpiX, _dpiY);
        }

        byte[] rgb = new byte[ImageIO.CheckPixelBuffer(width, height, PixelFormat.Rgb24, _limits, Fmt)];
        bool isRgb = _adobeTransform >= 0 || _colorTransform is null
            ? _adobeTransform == 0 || (comps[0].Id == 'R' && comps[1].Id == 'G' && comps[2].Id == 'B')
            : _colorTransform == 0;

        // Nearest-sample upsampling: pixel x maps to component sample x * H / Hmax.
        int[][] columns = new int[3][];
        for (int i = 0; i < 3; i++)
        {
            columns[i] = new int[width];
            for (int x = 0; x < width; x++)
            {
                columns[i][x] = x * comps[i].H / frame.MaxH;
            }
        }

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row0 = comps[0].PlaneRow(y * comps[0].V / frame.MaxV);
            ReadOnlySpan<byte> row1 = comps[1].PlaneRow(y * comps[1].V / frame.MaxV);
            ReadOnlySpan<byte> row2 = comps[2].PlaneRow(y * comps[2].V / frame.MaxV);
            Span<byte> output = rgb.AsSpan(y * width * 3, width * 3);
            for (int x = 0; x < width; x++)
            {
                int c0 = row0[columns[0][x]];
                int c1 = row1[columns[1][x]];
                int c2 = row2[columns[2][x]];
                if (isRgb)
                {
                    output[x * 3] = (byte)c0;
                    output[(x * 3) + 1] = (byte)c1;
                    output[(x * 3) + 2] = (byte)c2;
                }
                else
                {
                    YCbCrToRgb(c0, c1, c2, output.Slice(x * 3, 3));
                }
            }
        }

        return new RasterImage(width, height, PixelFormat.Rgb24, rgb, _dpiX, _dpiY);
    }

    /// <summary>JFIF YCbCr to RGB (ITU-R BT.601, full range), in 16.16 fixed point.</summary>
    private static void YCbCrToRgb(int y, int cb, int cr, Span<byte> rgb)
    {
        cb -= 128;
        cr -= 128;
        int r = y + ((91881 * cr + 32768) >> 16);                // 1.402 Cr
        int g = y + ((-22554 * cb - 46802 * cr + 32768) >> 16);  // -(0.344136 Cb + 0.714136 Cr), rounded
        int b = y + ((116130 * cb + 32768) >> 16);               // 1.772 Cb
        rgb[0] = (byte)Math.Clamp(r, 0, 255);
        rgb[1] = (byte)Math.Clamp(g, 0, 255);
        rgb[2] = (byte)Math.Clamp(b, 0, 255);
    }

    /// <summary>The SOF header: image size, components and MCU geometry.</summary>
    private sealed class Frame
    {
        public Frame(int width, int height, Component[] components, bool baseline, ImageDecodeLimits limits, bool neutralFill)
        {
            Baseline = baseline;
            Width = width;
            Height = height;
            Components = components;
            foreach (Component c in components)
            {
                MaxH = Math.Max(MaxH, c.H);
                MaxV = Math.Max(MaxV, c.V);
            }

            McusX = (width + (8 * MaxH) - 1) / (8 * MaxH);
            McusY = (height + (8 * MaxV) - 1) / (8 * MaxV);

            long total = 0;
            foreach (Component c in components)
            {
                c.BlocksX = McusX * c.H;
                c.BlocksY = McusY * c.V;
                c.PlaneWidth = c.BlocksX * 8;
                total += (long)c.PlaneWidth * c.BlocksY * 8;
                ImageIO.CheckBuffer(total, limits, Fmt, "component sample planes");
            }

            foreach (Component c in components)
            {
                c.Plane = new byte[c.PlaneWidth * c.BlocksY * 8];
                if (neutralFill)
                {
                    // Blocks a damaged scan never reaches stay mid-gray (Y = Cb = Cr = 128) instead of black/green.
                    Array.Fill(c.Plane, (byte)128);
                }
            }
        }

        /// <summary>True for SOF0 (baseline), false for SOF1 (extended sequential).</summary>
        public bool Baseline { get; }

        /// <summary>MCUs (or, in a non-interleaved scan, blocks) fully decoded and committed to the planes, over all scans.</summary>
        public int CompletedMcus { get; set; }
        public int Width { get; }
        public int Height { get; }
        public Component[] Components { get; }
        public int MaxH { get; }
        public int MaxV { get; }
        public int McusX { get; }
        public int McusY { get; }

        public static int BlocksPerMcu(Component[] scan)
        {
            int blocks = 0;
            foreach (Component c in scan)
            {
                blocks += c.H * c.V;
            }

            return blocks;
        }
    }

    /// <summary>One image component (Y, Cb, Cr or gray) and its decoded sample plane.</summary>
    private sealed class Component(byte id, int h, int v, int quantId)
    {
        public byte Id { get; } = id;
        public int H { get; } = h;
        public int V { get; } = v;
        public int QuantId { get; } = quantId;
        public int BlocksX { get; set; }
        public int BlocksY { get; set; }
        public int PlaneWidth { get; set; }
        public byte[] Plane { get; set; } = [];
        public JpegHuffmanTable? Dc { get; set; }
        public JpegHuffmanTable? Ac { get; set; }
        public ushort[]? Quant { get; set; }
        public int DcPredictor { get; set; }
        public bool Decoded { get; set; }

        public ReadOnlySpan<byte> PlaneRow(int y) => Plane.AsSpan(y * PlaneWidth, PlaneWidth);
    }

    /// <summary>Decodes the entropy-coded segment of one scan into the component planes.</summary>
    private readonly ref struct ScanDecoder
    {
        private readonly Frame _frame;
        private readonly Component[] _scan;
        private readonly int _restartInterval;
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _start;

        public ScanDecoder(Frame frame, Component[] scan, int restartInterval, ReadOnlySpan<byte> data, int start)
        {
            _frame = frame;
            _scan = scan;
            _restartInterval = restartInterval;
            _data = data;
            _start = start;
        }

        /// <summary>Decodes the scan and returns the position just past its entropy-coded data.</summary>
        public int Run()
        {
            var reader = new JpegBitReader(_data, _start);
            foreach (Component c in _scan)
            {
                c.DcPredictor = 0;
            }

            int[] block = new int[64];
            if (_scan.Length == 1)
            {
                // Non-interleaved: one block per MCU, covering only the component's own (unpadded) area.
                Component c = _scan[0];
                int blocksX = (((_frame.Width * c.H) + _frame.MaxH - 1) / _frame.MaxH + 7) / 8;
                int blocksY = (((_frame.Height * c.V) + _frame.MaxV - 1) / _frame.MaxV + 7) / 8;
                int total = blocksX * blocksY;
                for (int n = 0; n < total; n++)
                {
                    HandleRestart(ref reader, n);
                    DecodeBlock(ref reader, c, block, c.Plane.AsSpan(BlockOffset(c, n % blocksX, n / blocksX)), c.PlaneWidth);
                    _frame.CompletedMcus++;
                }
            }
            else
            {
                // The blocks of an MCU are decoded into a scratch buffer and committed together, so damage in the
                // middle of an MCU never leaves a half-decoded (mixed-color) MCU behind.
                byte[] mcu = new byte[Frame.BlocksPerMcu(_scan) * 64];
                int total = _frame.McusX * _frame.McusY;
                for (int n = 0; n < total; n++)
                {
                    HandleRestart(ref reader, n);
                    int index = 0;
                    foreach (Component c in _scan)
                    {
                        for (int b = 0; b < c.H * c.V; b++)
                        {
                            DecodeBlock(ref reader, c, block, mcu.AsSpan(index * 64, 64), 8);
                            index++;
                        }
                    }

                    CommitMcu(mcu, n % _frame.McusX, n / _frame.McusX);
                    _frame.CompletedMcus++;
                }
            }

            reader.FinishScan();
            return reader.Position;
        }

        /// <summary>Copies the scratch blocks of one fully decoded MCU into the component planes.</summary>
        private void CommitMcu(byte[] mcu, int mcuX, int mcuY)
        {
            int index = 0;
            foreach (Component c in _scan)
            {
                for (int v = 0; v < c.V; v++)
                {
                    for (int h = 0; h < c.H; h++)
                    {
                        int offset = BlockOffset(c, (mcuX * c.H) + h, (mcuY * c.V) + v);
                        for (int row = 0; row < 8; row++)
                        {
                            mcu.AsSpan((index * 64) + (row * 8), 8).CopyTo(c.Plane.AsSpan(offset + (row * c.PlaneWidth), 8));
                        }

                        index++;
                    }
                }
            }
        }

        private static int BlockOffset(Component c, int blockX, int blockY) => (blockY * 8 * c.PlaneWidth) + (blockX * 8);

        private void HandleRestart(ref JpegBitReader reader, int mcu)
        {
            if (_restartInterval > 0 && mcu > 0 && mcu % _restartInterval == 0)
            {
                reader.Restart(((mcu / _restartInterval) - 1) % 8);
                foreach (Component c in _scan)
                {
                    c.DcPredictor = 0;
                }
            }
        }

        private static void DecodeBlock(ref JpegBitReader reader, Component c, Span<int> block, Span<byte> output, int stride)
        {
            block.Clear();
            ushort[] quant = c.Quant!;
            ReadOnlySpan<byte> zigzag = JpegTables.ZigzagToNatural;

            int dcSize = c.Dc!.Decode(ref reader);
            if (dcSize > 11)
            {
                throw new ImageCodecException("JPEG: invalid DC coefficient size");
            }

            long predictor = (long)c.DcPredictor + reader.ReceiveExtend(dcSize);
            if (predictor is < short.MinValue or > short.MaxValue)
            {
                throw new ImageCodecException("JPEG: DC coefficient out of range");
            }

            c.DcPredictor = (int)predictor;
            block[0] = Dequantize(predictor, quant[0]);

            int k = 1;
            while (k < 64)
            {
                int symbol = c.Ac!.Decode(ref reader);
                int run = symbol >> 4;
                int size = symbol & 15;
                if (size == 0)
                {
                    if (run == 0)
                    {
                        break; // EOB: the rest of the block is zero
                    }

                    if (run != 15)
                    {
                        throw new ImageCodecException($"JPEG: reserved AC symbol 0x{symbol:X2}");
                    }

                    k += 16; // ZRL: sixteen zeros
                    if (k > 64)
                    {
                        throw new ImageCodecException("JPEG: ZRL run past the end of the block");
                    }

                    continue;
                }

                if (size > 10)
                {
                    throw new ImageCodecException("JPEG: invalid AC coefficient size");
                }

                k += run;
                if (k > 63)
                {
                    throw new ImageCodecException("JPEG: AC coefficient run past the end of the block");
                }

                block[zigzag[k]] = Dequantize(reader.ReceiveExtend(size), quant[k]);
                k++;
            }

            JpegDct.Inverse(block, output, stride);
        }

        /// <summary>Multiplies in 64-bit and clamps to well past any valid 8-bit coefficient, so nothing overflows.</summary>
        private static int Dequantize(long coefficient, ushort quant) =>
            (int)Math.Clamp(coefficient * quant, -65536L, 65536L);
    }
}

/// <summary>
/// Reassembles an ICC profile from <c>APP2</c> chunks: <c>"ICC_PROFILE\0"</c>, a 1-based sequence number, the chunk
/// count, then profile bytes (ICC.1 Annex B.4).
/// </summary>
/// <remarks>
/// The profile is optional metadata, so an inconsistent set (a zero or out-of-range sequence number, a duplicate, a
/// changing chunk count), an incomplete one, or one over the byte budget yields no profile instead of an error. Bytes
/// are copied only while within the budget.
/// </remarks>
internal sealed class JpegIccChunks(int maxBytes)
{
    private byte[]?[]? _chunks;
    private long _bytes;
    private bool _invalid;

    /// <summary>Collects one <c>APP2</c> segment payload; segments that are not ICC chunks are ignored.</summary>
    public void Add(ReadOnlySpan<byte> segment)
    {
        ReadOnlySpan<byte> header = JpegDecoder.IccChunkHeader;
        if (_invalid || segment.Length < header.Length + 2 || !segment.StartsWith(header))
        {
            return;
        }

        int sequence = segment[header.Length];
        int total = segment[header.Length + 1];
        ReadOnlySpan<byte> payload = segment[(header.Length + 2)..];
        _bytes += payload.Length;
        if (sequence < 1 || sequence > total || (_chunks is not null && _chunks.Length != total)
            || (_chunks?[sequence - 1] is not null) || _bytes > maxBytes)
        {
            _invalid = true;
            _chunks = null;
            return;
        }

        _chunks ??= new byte[total][];
        _chunks[sequence - 1] = payload.ToArray();
    }

    /// <summary>The reassembled ICC profile, or null when absent, incomplete (a missing chunk) or invalid.</summary>
    public byte[]? Assemble()
    {
        if (_invalid || _chunks is null || _bytes == 0 || Array.Exists(_chunks, chunk => chunk is null))
        {
            return null;
        }

        byte[] profile = new byte[_bytes];
        int offset = 0;
        foreach (byte[]? chunk in _chunks)
        {
            chunk!.CopyTo(profile, offset);
            offset += chunk.Length;
        }

        return profile;
    }
}
