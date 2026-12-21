using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The RIFF container of WebP (RFC 9649 §2): the simple formats (one <c>VP8 </c> or <c>VP8L</c> chunk) and the extended
/// format (<c>VP8X</c> with <c>ICCP</c>, <c>ANIM</c>/<c>ANMF</c>, <c>ALPH</c>, <c>EXIF</c> and <c>XMP </c> chunks).
/// </summary>
internal static class WebpContainer
{
    public const string Fmt = "WebP";

    public const uint Vp8 = 0x20385056; // "VP8 "
    public const uint Vp8L = 0x4C385056; // "VP8L"
    public const uint Vp8X = 0x58385056; // "VP8X"
    public const uint Alph = 0x48504C41; // "ALPH"
    public const uint Iccp = 0x50434349; // "ICCP"
    public const uint Anim = 0x4D494E41; // "ANIM"
    public const uint Anmf = 0x464D4E41; // "ANMF"
    public const uint Exif = 0x46495845; // "EXIF"
    public const uint Xmp = 0x20504D58; // "XMP "

    public const byte FlagAnimation = 0x02;
    public const byte FlagXmp = 0x04;
    public const byte FlagExif = 0x08;
    public const byte FlagAlpha = 0x10;
    public const byte FlagIcc = 0x20;

    /// <summary>The largest canvas the 24-bit size fields of <c>VP8X</c> can describe.</summary>
    public const int MaxCanvasSize = 1 << 24;

    private const int AnmfHeaderSize = 16;

    /// <summary>True when <paramref name="header"/> starts with <c>RIFF</c>, a size and <c>WEBP</c>.</summary>
    public static bool HasSignature(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8);

    /// <summary>Parses the structure of a WebP file held in memory (no image data is decoded).</summary>
    /// <exception cref="ImageCodecException">The container is malformed, truncated or over the limits.</exception>
    public static WebpFile Parse(byte[] data, ImageDecodeLimits limits)
    {
        if (!HasSignature(data))
        {
            throw new ImageCodecException("WebP: missing RIFF/WEBP signature");
        }

        long riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        if (riffSize < 12)
        {
            throw new ImageCodecException("WebP: RIFF size too small");
        }

        if (riffSize > data.Length - 8L)
        {
            throw new ImageCodecException("WebP: the file is truncated (shorter than its RIFF size)");
        }

        int end = (int)riffSize + 8;
        var file = new WebpFile();
        int position = 12;
        (uint type, int payload, int size) = ReadChunk(data, position, end);
        position = payload + Padded(size);
        if (type is Vp8 or Vp8L)
        {
            file.Image = new WebpImageData(type == Vp8L, payload, size, -1, 0);
            ReadImageSize(data, file.Image, out int width, out int height, out bool alphaHint);
            file.CanvasWidth = width;
            file.CanvasHeight = height;
            file.HasAlpha = alphaHint;
            ImageIO.CheckDimensions(width, height, limits, Fmt);
            return file;
        }

        if (type != Vp8X)
        {
            throw new ImageCodecException("WebP: the first chunk is neither VP8, VP8L nor VP8X");
        }

        ReadVp8X(data.AsSpan(payload, size), file, limits);
        int alphaOffset = -1;
        int alphaLength = 0;
        bool animSeen = false;
        while (position + 8 <= end)
        {
            (type, payload, size) = ReadChunk(data, position, end);
            position = payload + Padded(size);
            switch (type)
            {
                case Iccp:
                    // The profile counts against the per-profile and the document-wide ICC budgets.
                    file.Icc ??= size <= Math.Min(limits.MaxIccProfileBytes, limits.MaxTotalIccProfileBytes) ? data.AsSpan(payload, size).ToArray() : [];
                    break;
                case Exif:
                    file.Exif ??= ReadExif(data.AsSpan(payload, size), limits);
                    break;
                case Xmp:
                    file.Xmp ??= size <= limits.MaxXmpProfileBytes ? data.AsSpan(payload, size).ToArray() : [];
                    break;
                case Anim:
                    if (size < 6)
                    {
                        throw new ImageCodecException("WebP: ANIM chunk too small");
                    }

                    file.LoopCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payload + 4));
                    animSeen = true;
                    break;
                case Anmf:
                    if (file.Animated)
                    {
                        if (file.Frames.Count >= limits.MaxPages)
                        {
                            throw ImageCodecException.LimitExceeded($"WebP: more than {limits.MaxPages} animation frames");
                        }

                        file.Frames.Add(ReadFrame(data, payload, size, file, limits));
                    }

                    break;
                case Alph:
                    if (file.Image is null && alphaOffset < 0)
                    {
                        alphaOffset = payload;
                        alphaLength = size;
                    }

                    break;
                case Vp8:
                case Vp8L:
                    file.Image ??= new WebpImageData(type == Vp8L, payload, size, type == Vp8 ? alphaOffset : -1, alphaLength);
                    break;
            }
        }

        if (file.Animated && !animSeen)
        {
            throw new ImageCodecException("WebP: the VP8X animation flag is set but there is no ANIM chunk");
        }

        if (file.Animated ? file.Frames.Count == 0 : file.Image is null)
        {
            throw new ImageCodecException(file.Animated ? "WebP: the animation has no frames" : "WebP: missing image data");
        }

        if (!file.Animated)
        {
            ReadImageSize(data, file.Image!, out int width, out int height, out bool alphaHint);
            if (width != file.CanvasWidth || height != file.CanvasHeight)
            {
                throw new ImageCodecException($"WebP: the image is {width}x{height} but the canvas {file.CanvasWidth}x{file.CanvasHeight}");
            }

            file.HasAlpha |= file.Image!.AlphaOffset >= 0 || (file.Image.Lossless && alphaHint);
        }

        file.Icc = file.Icc is { Length: > 0 } ? file.Icc : null;
        file.Xmp = file.Xmp is { Length: > 0 } ? file.Xmp : null;
        file.Exif = file.Exif is { Length: > 0 } ? file.Exif : null;
        return file;
    }

    /// <summary>Reads the chunk header at <paramref name="position"/>; returns its type, payload offset and payload size.</summary>
    private static (uint Type, int Payload, int Size) ReadChunk(byte[] data, int position, int end)
    {
        if (position + 8 > end)
        {
            throw new ImageCodecException("WebP: the file is truncated inside a chunk header");
        }

        uint type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position));
        long size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position + 4));
        CheckChunkSize(type, size, end - (position + 8L));
        return (type, position + 8, (int)size);
    }

    private static int Padded(int size) => size + (size & 1);

    /// <summary>
    /// Rejects a chunk whose payload, or the pad byte that follows a payload of odd size (RFC 9649 §2.4), does not fit in
    /// the <paramref name="available"/> bytes left in its RIFF (or <c>ANMF</c>) payload.
    /// </summary>
    private static void CheckChunkSize(uint type, long size, long available)
    {
        if (size > available)
        {
            throw new ImageCodecException($"WebP: chunk '{ChunkName(type)}' of {size} bytes overruns the file");
        }

        if (size + (size & 1) > available)
        {
            throw new ImageCodecException($"WebP: chunk '{ChunkName(type)}' of {size} bytes lacks its pad byte");
        }
    }

    private static void ReadVp8X(ReadOnlySpan<byte> payload, WebpFile file, ImageDecodeLimits limits)
    {
        if (payload.Length < 10)
        {
            throw new ImageCodecException("WebP: VP8X chunk too small");
        }

        byte flags = payload[0];
        file.Extended = true;
        file.Animated = (flags & FlagAnimation) != 0;
        file.HasAlpha = (flags & FlagAlpha) != 0;
        file.CanvasWidth = ReadUInt24(payload[4..]) + 1;
        file.CanvasHeight = ReadUInt24(payload[7..]) + 1;
        if ((long)file.CanvasWidth * file.CanvasHeight > uint.MaxValue)
        {
            throw new ImageCodecException("WebP: the canvas is larger than the format allows");
        }

        ImageIO.CheckDimensions(file.CanvasWidth, file.CanvasHeight, limits, Fmt);
    }

    private static WebpFrame ReadFrame(byte[] data, int payload, int size, WebpFile file, ImageDecodeLimits limits)
    {
        if (size < AnmfHeaderSize)
        {
            throw new ImageCodecException("WebP: ANMF chunk too small");
        }

        ReadOnlySpan<byte> header = data.AsSpan(payload, AnmfHeaderSize);
        int x = ReadUInt24(header) * 2;
        int y = ReadUInt24(header[3..]) * 2;
        int width = ReadUInt24(header[6..]) + 1;
        int height = ReadUInt24(header[9..]) + 1;
        int duration = ReadUInt24(header[12..]);
        byte flags = header[15];
        CheckFrameBounds(x, y, width, height, file);
        ImageIO.CheckDimensions(width, height, limits, Fmt);

        int end = payload + size;
        int position = payload + AnmfHeaderSize;
        int alphaOffset = -1;
        int alphaLength = 0;
        WebpImageData? image = null;
        while (position + 8 <= end)
        {
            (uint type, int sub, int subSize) = ReadChunk(data, position, end);
            position = sub + Padded(subSize);
            if (type == Alph && alphaOffset < 0 && image is null)
            {
                alphaOffset = sub;
                alphaLength = subSize;
            }
            else if (type is Vp8 or Vp8L)
            {
                // RFC 9649 §2.7.1.1: the frame data holds exactly one image bitstream.
                if (image is not null)
                {
                    throw new ImageCodecException("WebP: an animation frame has more than one image chunk");
                }

                image = new WebpImageData(type == Vp8L, sub, subSize, type == Vp8 ? alphaOffset : -1, alphaLength);
            }
        }

        if (image is null)
        {
            throw new ImageCodecException("WebP: an animation frame has no image data");
        }

        ReadImageSize(data, image, out int imageWidth, out int imageHeight, out _);
        if (imageWidth != width || imageHeight != height)
        {
            throw new ImageCodecException($"WebP: an animation frame is {imageWidth}x{imageHeight} but declared {width}x{height}");
        }

        return new WebpFrame(x, y, width, height, duration, (flags & 1) != 0, (flags & 2) == 0, image);
    }

    /// <summary>Rejects a frame that does not lie within the canvas (RFC 9649 §2.7.1.1), before any of it is decoded.</summary>
    private static void CheckFrameBounds(long x, long y, long width, long height, WebpFile canvas)
    {
        if (x + width > canvas.CanvasWidth || y + height > canvas.CanvasHeight)
        {
            throw new ImageCodecException(
                $"WebP: an animation frame of {width}x{height} at ({x}, {y}) extends past the {canvas.CanvasWidth}x{canvas.CanvasHeight} canvas");
        }
    }

    /// <summary>Reads the size (and, for VP8L, the alpha hint) from the header of an image bitstream.</summary>
    private static void ReadImageSize(byte[] data, WebpImageData image, out int width, out int height, out bool alphaHint)
    {
        ReadOnlySpan<byte> header = data.AsSpan(image.Offset, image.Length);
        if (image.Lossless)
        {
            (width, height, alphaHint) = Vp8LDecoder.ReadHeader(header);
        }
        else
        {
            (width, height) = Vp8Decoder.ReadHeader(header);
            alphaHint = false;
        }
    }

    /// <summary>Reads an <c>EXIF</c> payload within the limit, without a leading JPEG <c>Exif\0\0</c> identifier; empty when ignored.</summary>
    private static byte[] ReadExif(ReadOnlySpan<byte> payload, ImageDecodeLimits limits)
    {
        ReadOnlySpan<byte> exif = ExifMetadata.SkipJpegIdentifier(payload);
        return exif.Length <= limits.MaxExifProfileBytes ? exif.ToArray() : [];
    }

    internal static int ReadUInt24(ReadOnlySpan<byte> data) => data[0] | (data[1] << 8) | (data[2] << 16);

    private static string ChunkName(uint type) =>
        string.Create(4, type, static (span, value) =>
        {
            for (int i = 0; i < 4; i++)
            {
                char c = (char)((value >> (8 * i)) & 0xFF);
                span[i] = c is >= ' ' and <= '~' ? c : '?';
            }
        });

    // ---------------------------------------------------------------------------------------------------------------
    // Header-only identification

    /// <summary>
    /// Reads the size, alpha, frame count and EXIF orientation of a WebP file from its chunk headers. Image data and
    /// animation frames are skipped (seeked over when the stream allows it); only an <c>EXIF</c> chunk within
    /// <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> is read.
    /// </summary>
    /// <exception cref="ImageCodecException">The headers are malformed, truncated or over the limits.</exception>
    public static async ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits)
    {
        byte[] header = new byte[12];
        if (!await reader.TryReadAsync(header).ConfigureAwait(false) || !HasSignature(header))
        {
            throw new ImageCodecException("WebP: missing RIFF/WEBP signature");
        }

        long end = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) + 8L;
        if (end < 20)
        {
            throw new ImageCodecException("WebP: RIFF size too small");
        }

        byte[] chunkHeader = new byte[8];
        var state = new IdentifyState();
        long position = 12;
        bool first = true;
        while (position + 8 <= end && await reader.TryReadAsync(chunkHeader).ConfigureAwait(false))
        {
            reader.ThrowIfCancellationRequested();
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));
            CheckChunkSize(type, size, end - (position + 8));
            long padded = size + (size & 1);
            position += 8 + padded;
            if (first)
            {
                first = false;
                if (type is Vp8 or Vp8L)
                {
                    byte[] bitstream = await reader.ReadAsync((int)Math.Min(size, Vp8Decoder.HeaderSize)).ConfigureAwait(false);
                    (int width, int height, bool alpha) = ReadBitstreamHeader(type, bitstream);
                    ImageIO.CheckDimensions(width, height, limits, Fmt);
                    // As Decode does, reject a file shorter than its RIFF size: the rest is skipped (seeked over).
                    await reader.SkipAsync(end - 12 - 8 - bitstream.Length).ConfigureAwait(false);
                    return new DocumentInfo(DocumentFormat.WebP, width, height, 72.0, 72.0, 1, alpha ? PixelFormat.Rgba32 : PixelFormat.Rgb24);
                }

                if (type != Vp8X || size < 10)
                {
                    throw new ImageCodecException("WebP: the first chunk is neither VP8, VP8L nor a valid VP8X");
                }

                byte[] vp8x = await reader.ReadAsync(10).ConfigureAwait(false);
                var file = new WebpFile();
                ReadVp8X(vp8x, file, limits);
                state.Canvas = file;
                await reader.SkipAsync(padded - 10).ConfigureAwait(false);
                continue;
            }

            await IdentifyChunkAsync(reader, type, size, padded, state, limits).ConfigureAwait(false);
        }

        if (position < end)
        {
            // Fewer than 8 bytes left (ignored, as Decode does), or the input ended early: then this throws, as Decode does.
            await reader.SkipAsync(end - position).ConfigureAwait(false);
        }

        WebpFile canvas = state.Canvas ?? throw new ImageCodecException("WebP: missing VP8X chunk");
        if (canvas.Animated && !state.AnimSeen)
        {
            throw new ImageCodecException("WebP: the VP8X animation flag is set but there is no ANIM chunk");
        }

        if (canvas.Animated ? state.Frames == 0 : !state.ImageSeen)
        {
            throw new ImageCodecException(canvas.Animated ? "WebP: the animation has no frames" : "WebP: missing image data");
        }

        bool hasAlpha = canvas.Animated || canvas.HasAlpha || state.Alpha;
        return new DocumentInfo(
            DocumentFormat.WebP, canvas.CanvasWidth, canvas.CanvasHeight, 72.0, 72.0, canvas.Animated ? state.Frames : 1,
            hasAlpha ? PixelFormat.Rgba32 : PixelFormat.Rgb24)
        {
            Orientation = state.ExifProfile is { } exif && ExifMetadata.TryGetOrientation(exif, out ExifOrientation orientation) ? orientation : null,
        };
    }

    private static async ValueTask IdentifyChunkAsync(HeaderReader reader, uint type, long size, long padded, IdentifyState state, ImageDecodeLimits limits)
    {
        WebpFile canvas = state.Canvas!;
        long consumed = 0;
        switch (type)
        {
            case Anim:
                if (size < 6)
                {
                    throw new ImageCodecException("WebP: ANIM chunk too small");
                }

                state.AnimSeen = true;
                break;
            case Anmf when canvas.Animated:
            {
                if (++state.Frames > limits.MaxPages)
                {
                    throw ImageCodecException.LimitExceeded($"WebP: more than {limits.MaxPages} animation frames");
                }

                if (size < AnmfHeaderSize)
                {
                    throw new ImageCodecException("WebP: ANMF chunk too small");
                }

                byte[] frame = await reader.ReadAsync(AnmfHeaderSize).ConfigureAwait(false);
                consumed = AnmfHeaderSize;
                CheckFrameBounds(ReadUInt24(frame) * 2L, ReadUInt24(frame.AsSpan(3)) * 2L, ReadUInt24(frame.AsSpan(6)) + 1L, ReadUInt24(frame.AsSpan(9)) + 1L, canvas);
                break;
            }

            case Alph when !state.ImageSeen:
                state.PendingAlpha = true;
                break;
            case Vp8 or Vp8L when !state.ImageSeen && !canvas.Animated:
            {
                byte[] bitstream = await reader.ReadAsync((int)Math.Min(size, Vp8Decoder.HeaderSize)).ConfigureAwait(false);
                consumed = bitstream.Length;
                (int width, int height, bool alpha) = ReadBitstreamHeader(type, bitstream);
                if (width != canvas.CanvasWidth || height != canvas.CanvasHeight)
                {
                    throw new ImageCodecException($"WebP: the image is {width}x{height} but the canvas {canvas.CanvasWidth}x{canvas.CanvasHeight}");
                }

                state.ImageSeen = true;
                state.Alpha |= type == Vp8L ? alpha : state.PendingAlpha;
                break;
            }

            case Exif when !state.ExifSeen:
                state.ExifSeen = true;
                // Larger chunks are skipped; the cast to int below needs the bound on int.MaxValue.
                if (size <= Math.Min((long)limits.MaxExifProfileBytes + ExifMetadata.JpegIdentifier.Length, int.MaxValue))
                {
                    byte[] exif = await reader.ReadAsync((int)size).ConfigureAwait(false);
                    consumed = size;
                    ReadOnlySpan<byte> profile = ExifMetadata.SkipJpegIdentifier(exif);
                    state.ExifProfile = profile.Length <= limits.MaxExifProfileBytes ? profile.ToArray() : null;
                }

                break;
        }

        await reader.SkipAsync(padded - consumed).ConfigureAwait(false);
    }

    private static (int Width, int Height, bool Alpha) ReadBitstreamHeader(uint type, byte[] bitstream)
    {
        if (type == Vp8L)
        {
            return Vp8LDecoder.ReadHeader(bitstream);
        }

        (int width, int height) = Vp8Decoder.ReadHeader(bitstream);
        return (width, height, false);
    }

    private sealed class IdentifyState
    {
        public WebpFile? Canvas { get; set; }

        public int Frames { get; set; }

        public bool ImageSeen { get; set; }

        public bool Alpha { get; set; }

        /// <summary>An <c>ALPH</c> chunk was seen, which belongs to the image if that is lossy.</summary>
        public bool PendingAlpha { get; set; }

        public bool ExifSeen { get; set; }

        public bool AnimSeen { get; set; }

        public byte[]? ExifProfile { get; set; }
    }
}

/// <summary>The structure of a WebP file.</summary>
internal sealed class WebpFile
{
    public int CanvasWidth { get; set; }

    public int CanvasHeight { get; set; }

    public bool Extended { get; set; }

    public bool Animated { get; set; }

    public bool HasAlpha { get; set; }

    /// <summary>The still image (null for an animation).</summary>
    public WebpImageData? Image { get; set; }

    public List<WebpFrame> Frames { get; } = [];

    /// <summary>How often the animation plays (0: forever).</summary>
    public int LoopCount { get; set; }

    public byte[]? Icc { get; set; }

    public byte[]? Exif { get; set; }

    public byte[]? Xmp { get; set; }
}

/// <summary>The location of an image bitstream and of the <c>ALPH</c> chunk of a lossy one (offset -1 without).</summary>
internal sealed record WebpImageData(bool Lossless, int Offset, int Length, int AlphaOffset, int AlphaLength);

/// <summary>An animation frame: its rectangle on the canvas, duration in milliseconds, disposal and blending.</summary>
internal sealed record WebpFrame(int X, int Y, int Width, int Height, int Duration, bool DisposeToBackground, bool Blend, WebpImageData Image);
