using System.Buffers.Binary;
using System.IO.Compression;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>Synthetic test images, codec round-trip helpers and pixel comparisons.</summary>
internal static class TestImages
{
    private static readonly Lazy<string> RepoTestData = new(FindTestData);

    /// <summary>Absolute path of a file under <c>test-data</c>.</summary>
    public static string TestDataPath(params string[] parts) => Path.Combine([RepoTestData.Value, .. parts]);

    /// <summary>A busy, deterministic pattern exercising every byte value (for lossless codecs).</summary>
    public static RasterImage Pattern(int width, int height, PixelFormat format, double dpiX = 72, double dpiY = 72)
    {
        var image = new RasterImage(width, height, format, dpiX, dpiY);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = (byte)((x * 37) + (y * 11));
                byte g = (byte)((x * 5) ^ (y * 29));
                byte b = (byte)((x + y) * 13);
                byte a = (byte)(255 - ((x * 7) + (y * 3)));
                RgbaColor checker = ((x / 3) + (y / 2)) % 2 == 0 ? RgbaColor.White : RgbaColor.Black;
                image.SetPixel(x, y, format == PixelFormat.Mono1 ? checker : new RgbaColor(r, g, b, a));
            }
        }

        return image;
    }

    /// <summary>A smooth gradient (what lossy JPEG compresses well).</summary>
    public static RasterImage Smooth(int width, int height, PixelFormat format, double dpiX = 72, double dpiY = 72)
    {
        var image = new RasterImage(width, height, format, dpiX, dpiY);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = (byte)(x * 255 / Math.Max(1, width - 1));
                byte g = (byte)(y * 255 / Math.Max(1, height - 1));
                byte b = (byte)(128 + (64 * Math.Sin((x + y) / 9.0)));
                image.SetPixel(x, y, new RgbaColor(r, g, b));
            }
        }

        return image;
    }

    public static byte[] Encode(IFormatCodec codec, RasterImage image, EncodeOptions? options = null) =>
        Encode(codec, Document.FromRaster(image), options);

    public static byte[] Encode(IFormatCodec codec, Document document, EncodeOptions? options = null)
    {
        using var output = new MemoryStream();
        codec.Encode(document, output, options);
        return output.ToArray();
    }

    /// <remarks>
    /// The input stream is deliberately left open (a <see cref="MemoryStream"/> holds no unmanaged resources): lazily
    /// decoded documents such as TIFF read a seekable input in place until the document is disposed.
    /// </remarks>
    public static Document Decode(IFormatCodec codec, byte[] data, DecodeOptions? options = null) =>
        codec.Decode(new MemoryStream(data, writable: false), options);

    public static RasterImage DecodeSingle(IFormatCodec codec, byte[] data) =>
        Assert.Single(Decode(codec, data).Pages).RenderToRaster();

    /// <summary><paramref name="image"/> composited over white at 8 bits per channel, or the image itself when it is opaque by format.</summary>
    public static RasterImage OverWhite(RasterImage image)
    {
        if (!image.Format.HasAlpha())
        {
            return image;
        }

        var flat = new RasterImage(image.Width, image.Height, PixelFormat.Rgb24, image.DpiX, image.DpiY);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                RgbaColor c = image.GetPixel(x, y);
                flat.SetPixel(x, y, new RgbaColor(Blend(c.R, c.A), Blend(c.G, c.A), Blend(c.B, c.A)));
            }
        }

        return flat;

        static byte Blend(byte value, byte alpha) => (byte)Math.Round(((value * alpha) + (255.0 * (255 - alpha))) / 255.0);
    }

    /// <summary>Tolerance for DPI comparisons: PNG stores whole pixels per metre, so 96 DPI comes back as 96.012.</summary>
    public const double DpiTolerance = 0.05;

    /// <summary>Asserts identical size, format and pixels, and DPI within <see cref="DpiTolerance"/>.</summary>
    public static void AssertSameImage(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        Assert.Equal(expected.DpiX, actual.DpiX, DpiTolerance);
        Assert.Equal(expected.DpiY, actual.DpiY, DpiTolerance);
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
            }
        }
    }

    /// <summary>Mean absolute difference per RGB channel, ignoring alpha.</summary>
    public static double MeanAbsoluteError(RasterImage a, RasterImage b)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        long total = 0;
        for (int y = 0; y < a.Height; y++)
        {
            for (int x = 0; x < a.Width; x++)
            {
                RgbaColor p = a.GetPixel(x, y);
                RgbaColor q = b.GetPixel(x, y);
                total += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B);
            }
        }

        return total / (3.0 * a.Width * a.Height);
    }

    public static void AssertColorNear(RgbaColor expected, RgbaColor actual, int tolerance)
    {
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance
            && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance,
            $"Expected {expected} ± {tolerance}, got {actual}");
    }

    /// <summary>
    /// A zlib stream whose header has FDICT set: the inflater returns Z_NEED_DICT, which .NET reports as
    /// System.IO.Compression.ZLibException (an IOException), not InvalidDataException.
    /// </summary>
    public static byte[] PresetDictionaryZlib => [0x78, 0xBB, 0x00, 0x00, 0x00, 0x01, 0x63, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01];

    public static byte[] Zlib(byte[] data, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>
    /// An independent LZW encoder (9-12 bit codes, MSB first, early change) for building TIFF test strips;
    /// shared with the PDF test suite so the decoder is not only checked against its own encoder.
    /// </summary>
    public static byte[] LzwEncode(byte[] data) => LzwTestEncoder.Encode(data);

    /// <summary>A bitwise reference CRC-32, independent of the codec's table-driven one.</summary>
    public static uint ReferenceCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>Rewrites every PNG chunk CRC so that mutated chunk data is still accepted by the CRC check.</summary>
    public static void FixPngCrcs(byte[] png)
    {
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            if (length > (uint)(png.Length - pos - 12))
            {
                return;
            }

            uint crc = ReferenceCrc32(png.AsSpan(pos + 4, 4 + (int)length));
            BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(pos + 8 + (int)length), crc);
            pos += 12 + (int)length;
        }
    }

    private static string FindTestData()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "test-data");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate test-data above " + AppContext.BaseDirectory);
    }
}

/// <summary>A read-only, non-seekable stream with synchronous and asynchronous reads, optionally chunked.</summary>
internal sealed class NonSeekableStream(byte[] data, int maxChunkSize = int.MaxValue) : Stream
{
    private readonly MemoryStream _inner = new(data, writable: false);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, maxChunkSize));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunkSize)], cancellationToken);

    public override void Flush()
    {
        // Read-only.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
