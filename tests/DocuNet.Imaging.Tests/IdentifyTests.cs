#pragma warning disable S6966 // these tests compare the synchronous methods with the asynchronous ones
using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.JpegTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Header-only <c>Identify</c>/<c>IdentifyAsync</c> of the image codecs, on every kind of stream.</summary>
public sealed class IdentifyTests
{
    private static readonly CodecRegistry Registry = new CodecRegistry().RegisterDefaultImageCodecs();

    /// <summary>Names of the sample files; see <see cref="Sample"/>.</summary>
    private static readonly string[] SampleNames =
    [
        "png-rgb", "png-rgba", "png-gray", "png-mono", "png-palette", "png-16bit", "png-interlaced", "png-transparent",
        "jpeg", "jpeg-gray", "jpeg-progressive", "jpeg-cmyk", "jpeg-cmyk-progressive",
        "bmp", "bmp-gray", "bmp-mono", "bmp-alpha", "tiff", "tiff-mono", "tiff-pages", "gif", "gif-pages",
    ];

    public static TheoryData<string> Samples => [.. SampleNames];

    /// <summary>The single-image samples, whose pixel data follows the headers (unlike the pages of a TIFF or the frames of a GIF).</summary>
    public static TheoryData<string> SingleImageSamples => [.. SampleNames.Where(name => !name.StartsWith("tiff", StringComparison.Ordinal) && !name.StartsWith("gif", StringComparison.Ordinal))];

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Agrees_With_Decode_On_Every_Kind_Of_Stream(string name)
    {
        byte[] data = Sample(name);
        DocumentInfo expected;
        using (Document document = Registry.Decode(new MemoryStream(data)))
        {
            RasterImage page = document.Pages[0].RenderToRaster();
            expected = new DocumentInfo(document.SourceFormat, page.Width, page.Height, page.DpiX, page.DpiY, document.PageCount, page.Format);
        }

        Assert.Equal(name.EndsWith("-pages", StringComparison.Ordinal) ? 3 : 1, expected.PageCount);
        Assert.Equal(expected, Registry.Identify(new MemoryStream(data)));
        Assert.Equal(expected, Registry.Identify(new ProbeStream(data, seekable: true)));
        Assert.Equal(expected, Registry.Identify(new ProbeStream(data, seekable: false)));
        Assert.Equal(expected, await Registry.IdentifyAsync(new MemoryStream(data)));
        foreach (bool seekable in new[] { true, false })
        {
            var asyncOnly = new ProbeStream(data, seekable, asyncOnly: true);
            Assert.Equal(expected, await Registry.IdentifyAsync(asyncOnly));
            Assert.Equal(0, asyncOnly.SyncReads);
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Leaves_A_Seekable_Stream_Where_It_Was(string name)
    {
        byte[] prefix = [1, 2, 3, 4, 5];
        byte[] data = [.. prefix, .. Sample(name)];
        using var input = new MemoryStream(data) { Position = prefix.Length };

        DocumentInfo info = Registry.Identify(input);
        Assert.Equal(prefix.Length, input.Position);
        Assert.Equal(info, await Registry.IdentifyAsync(input));
        Assert.Equal(prefix.Length, input.Position);

        using Document document = Registry.Decode(input);
        Assert.Equal(info.Width, document.Pages[0].RenderToRaster().Width);
    }

    [Theory]
    [MemberData(nameof(SingleImageSamples))]
    public async Task Needs_Nothing_After_The_Headers(string name)
    {
        byte[] data = Sample(name);
        byte[] headers = data[..PixelDataStart(data)];
        DocumentInfo expected = Registry.Identify(new MemoryStream(data));

        Assert.Throws<ImageCodecException>(() => Registry.Decode(new MemoryStream(headers)));
        Assert.Equal(expected, Registry.Identify(new MemoryStream(headers)));
        Assert.Equal(expected, await Registry.IdentifyAsync(new ProbeStream(headers, seekable: false, asyncOnly: true)));
        Assert.Equal(expected, await Registry.IdentifyAsync(new ProbeStream(headers, seekable: true, asyncOnly: true)));

        // Garbage in place of the pixels (in a PNG, after the IDAT chunk's length and type) goes unnoticed as well.
        byte[] garbage = [.. data[..(headers.Length + (data[0] == 0x89 ? 8 : 0))], .. Enumerable.Repeat((byte)0xA5, 100)];
        Assert.Equal(expected, Registry.Identify(new ProbeStream(garbage, seekable: false)));
    }

    [Theory]
    [MemberData(nameof(SingleImageSamples))]
    public async Task Does_Not_Read_The_Pixel_Data(string name)
    {
        // At most one 256 byte buffer past the headers is read; a large payload must stay untouched.
        byte[] data = [.. Sample(name), .. new byte[100_000]];
        int budget = PixelDataStart(data) + 256;

        foreach (bool seekable in new[] { true, false })
        {
            IFormatCodec codec = Codec(name);
            var sync = new ProbeStream(data, seekable);
            codec.Identify(sync);
            Assert.InRange(sync.BytesRead, 1, budget);

            var asynchronous = new ProbeStream(data, seekable, asyncOnly: true);
            await codec.IdentifyAsync(asynchronous);
            Assert.InRange(asynchronous.BytesRead, 1, budget);
        }
    }

    [Theory]
    [MemberData(nameof(SingleImageSamples))]
    public async Task The_Registry_Does_Not_Wait_For_Pixel_Data(string name)
    {
        // A live stream that has delivered the headers and then pauses: any further read would block.
        byte[] data = Sample(name);
        int available = data[0] switch
        {
            0x89 => PixelDataStart(data) + 8, // the IDAT chunk's length and type end the headers
            0xFF => Segments(data).First(s => s.Marker is 0xC0 or 0xC2).End,
            _ => PixelDataStart(data),
        };
        DocumentInfo expected = Registry.Identify(new MemoryStream(data));

        Assert.Equal(expected, Registry.Identify(new ProbeStream(data[..available], seekable: false, live: true)));
        Assert.Equal(expected, await Registry.IdentifyAsync(new ProbeStream(data[..available], seekable: false, asyncOnly: true, live: true)));
    }

    [Fact]
    public async Task A_Png_Cut_Off_Before_Its_Image_Data_Needs_The_Palette_Of_An_Indexed_Image()
    {
        const int IhdrEnd = 33;
        byte[] indexed = Sample("png-palette");
        int plteEnd = indexed.AsSpan().IndexOf("PLTE"u8) + 4 + 48 + 4;

        AssertRejected(indexed[..IhdrEnd], "no PLTE");
        ImageCodecException ex = await Assert.ThrowsAsync<ImageCodecException>(
            () => Registry.IdentifyAsync(new ProbeStream(indexed[..IhdrEnd], seekable: false, asyncOnly: true)));
        Assert.Contains("no PLTE", ex.Message);
        Assert.Equal((61, 43), Size(Registry.Identify(new MemoryStream(indexed[..plteEnd]))));

        foreach (string name in new[] { "png-rgb", "png-gray", "png-rgba" })
        {
            Assert.Equal((61, 43), Size(Registry.Identify(new MemoryStream(Sample(name)[..IhdrEnd]))));
        }
    }

    [Fact]
    public void Tiff_Identify_Observes_Cancellation_While_Walking_The_Ifd_Chain()
    {
        // Empty IFDs further apart than the source's read window, so that each one takes a read of its own.
        const int Pages = 20;
        const int Spacing = 100_000;
        byte[] tiff = new byte[(Pages * Spacing) + 6];
        "II*\0"u8.CopyTo(tiff);
        BinaryPrimitives.WriteInt32LittleEndian(tiff.AsSpan(4), Spacing);
        for (int page = 1; page < Pages; page++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(tiff.AsSpan((page * Spacing) + 2), (page + 1) * Spacing);
        }

        using var cancellation = new CancellationTokenSource();
        var input = new CancellingStream(tiff, cancelAt: 3 * Spacing, cancellation);

        Assert.ThrowsAny<OperationCanceledException>(() => TiffDecoder.Identify(input, ImageDecodeLimits.Default, cancellation.Token));
        Assert.Equal(3 * Spacing, input.LastReadPosition); // nothing was read after the cancellation

        // Uncancelled, the walk gets to the end of the chain (and then rejects the empty first page).
        var whole = new CancellingStream(tiff, cancelAt: long.MaxValue, cancellation);
        Assert.Throws<ImageCodecException>(() => TiffDecoder.Identify(whole, ImageDecodeLimits.Default));
    }

    [Theory]
    [MemberData(nameof(SingleImageSamples))]
    public void Rejects_Headers_Cut_Short_Anywhere_In_The_Size_Fields(string name)
    {
        byte[] data = Sample(name);
        int sizeEnd = data[0] switch
        {
            0x89 => 33, // through IHDR and its CRC
            0xFF => Segments(data).First(s => s.Marker is 0xC0 or 0xC2).End,
            _ => 54,
        };
        for (int length = 0; length < sizeEnd; length++)
        {
            byte[] cut = data[..length];
            IFormatCodec codec = Codec(name);
            Assert.Throws<ImageCodecException>(() => codec.Identify(new MemoryStream(cut)));
            Assert.Throws<ImageCodecException>(() => codec.Identify(new ProbeStream(cut, seekable: false)));
        }
    }

    [Fact]
    public void Tiff_Strips_Are_Not_Read()
    {
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Pattern(800, 600, PixelFormat.Rgb24));
        var input = new ProbeStream(tiff, seekable: true);

        DocumentInfo info = new TiffCodec().Identify(input);

        Assert.Equal((800, 600, 1), (info.Width, info.Height, info.PageCount));
        Assert.True(input.BytesRead < tiff.Length / 10, $"{input.BytesRead} of {tiff.Length} bytes read");
    }

    [Fact]
    public void Rejects_Corrupt_Headers()
    {
        byte[] png = Sample("png-rgb");
        png[20] ^= 1; // width, no longer matching the IHDR CRC
        AssertRejected(png);
        png = Sample("png-rgb");
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 0);
        FixPngCrcs(png);
        AssertRejected(png);

        byte[] bmp = Sample("bmp");
        bmp[28] = 7; // bits per pixel
        AssertRejected(bmp);
        AssertRejected([.. "II*\0"u8, 0xFF, 0xFF, 0xFF, 0x7F]);
        AssertRejected([.. "II*\0"u8, 0, 0, 0, 0]);
    }

    [Theory]
    [InlineData(0xC3)] // lossless
    [InlineData(0xC5)] // hierarchical
    [InlineData(0xC9)] // arithmetic
    [InlineData(0xCA)] // progressive arithmetic
    public void Rejects_Unsupported_Jpeg_Processes(byte marker)
    {
        byte[] jpeg = Sample("jpeg");
        jpeg[Segments(jpeg).First(s => s.Marker == 0xC0).Start + 1] = marker;
        AssertRejected(jpeg, "unsupported");
    }

    [Fact]
    public void Rejects_Invalid_Jpeg_Frames()
    {
        byte[] jpeg = Sample("jpeg");
        int sof = Segments(jpeg).First(s => s.Marker == 0xC0).Start;
        foreach ((int offset, byte value) in new (int, byte)[] { (4, 12), (9, 2), (9, 5), (11, 0x51), (12, 4) })
        {
            byte[] bad = (byte[])jpeg.Clone();
            bad[sof + offset] = value;
            AssertRejected(bad);
        }

        // A scan before any frame.
        int sos = Segments(jpeg).First(s => s.Marker == 0xDA).Start;
        AssertRejected([0xFF, 0xD8, .. jpeg[sos..]]);
    }

    [Fact]
    public async Task Limits_Are_Enforced()
    {
        foreach (string name in new[] { "png-rgb", "jpeg", "bmp", "tiff", "gif" })
        {
            byte[] data = Sample(name);
            DocumentInfo info = Registry.Identify(new MemoryStream(data));
            foreach (ImageDecodeLimits limits in new ImageDecodeLimits[]
            {
                new() { MaxWidth = info.Width - 1 },
                new() { MaxHeight = info.Height - 1 },
                new() { MaxInputBytes = 20 },
            })
            {
                IFormatCodec codec = Codec(name, limits);
                Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(new MemoryStream(data))).IsLimitExceeded, $"{name} {limits}");
                Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(new ProbeStream(data, seekable: false))).IsLimitExceeded);
                ImageCodecException ex = await Assert.ThrowsAsync<ImageCodecException>(
                    async () => await codec.IdentifyAsync(new ProbeStream(data, seekable: false, asyncOnly: true)));
                Assert.True(ex.IsLimitExceeded);
            }

            Assert.Equal(info, Codec(name, new ImageDecodeLimits { MaxWidth = info.Width, MaxHeight = info.Height }).Identify(new MemoryStream(data)));
        }

        Assert.True(Assert.Throws<ImageCodecException>(
            () => new TiffCodec(new ImageDecodeLimits { MaxPages = 2 }).Identify(new MemoryStream(Sample("tiff-pages")))).IsLimitExceeded);
    }

    [Theory]
    [InlineData("png-rgb")]
    [InlineData("jpeg-progressive")]
    [InlineData("bmp")]
    [InlineData("tiff")]
    [InlineData("gif")]
    public async Task Async_Observes_Cancellation(string name)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var input = new ProbeStream(Sample(name), seekable: true, asyncOnly: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Registry.IdentifyAsync(input, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Codec(name).IdentifyAsync(input, cancelled.Token));
        Assert.Equal(0, input.Position);
    }

    [Fact]
    public async Task Null_Streams_Are_Rejected()
    {
        foreach (string name in new[] { "png-rgb", "jpeg", "bmp", "tiff", "gif" })
        {
            Assert.Throws<ArgumentNullException>(() => Codec(name).Identify(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await Codec(name).IdentifyAsync(null!));
        }
    }

    private static (int Width, int Height) Size(DocumentInfo info) => (info.Width, info.Height);

    private static void AssertRejected(byte[] data, string message = "") =>
        Assert.Contains(message, Assert.Throws<ImageCodecException>(() => Registry.Identify(new MemoryStream(data))).Message);

    private static IFormatCodec Codec(string name, ImageDecodeLimits? limits = null) => name[..3] switch
    {
        "png" => new PngCodec(limits),
        "jpe" => new JpegCodec(limits),
        "bmp" => new BmpCodec(limits),
        "gif" => new GifCodec(limits),
        _ => new TiffCodec(limits),
    };

    private static byte[] Sample(string name)
    {
        const int Width = 61;
        const int Height = 43;
        RasterImage Image(PixelFormat format) => Pattern(Width, Height, format, dpiX: 300, dpiY: 150);
        byte[] palette = [.. Enumerable.Range(0, 48).Select(i => (byte)(i * 5))];
        switch (name)
        {
            case "png-rgb": return Encode(new PngCodec(), Image(PixelFormat.Rgb24));
            case "png-rgba": return Encode(new PngCodec(), Image(PixelFormat.Rgba32));
            case "png-gray": return Encode(new PngCodec(), Image(PixelFormat.Gray8));
            case "png-mono": return Encode(new PngCodec(), Image(PixelFormat.Mono1));
            case "png-palette": return PngTestWriter.Write(Width, Height, 3, 4, (x, y) => [(x + y) % 16], palette: palette);
            case "png-16bit": return PngTestWriter.Write(Width, Height, 2, 16, (x, y) => [x * 900, y * 900, 5]);
            case "png-interlaced": return PngTestWriter.Write(Width, Height, 0, 8, (x, y) => [x + y], interlaced: true);
            case "png-transparent": return PngTestWriter.Write(Width, Height, 3, 4, (x, y) => [(x + y) % 16], palette: palette, transparency: [0, 128]);
            case "jpeg": return Encode(new JpegCodec(), Image(PixelFormat.Rgb24));
            case "jpeg-gray": return Encode(new JpegCodec(), Image(PixelFormat.Gray8));
            case "jpeg-progressive":
                return Encode(new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }), Image(PixelFormat.Rgb24));
            case "jpeg-cmyk": return Merge(SmoothPlanes(Width, Height), progressive: false, extraSegments: Adobe(0));
            case "jpeg-cmyk-progressive": return Merge(SmoothPlanes(Width, Height), progressive: true, extraSegments: Adobe(2));
            case "bmp": return Encode(new BmpCodec(), Image(PixelFormat.Rgb24));
            case "bmp-gray": return Encode(new BmpCodec(), Image(PixelFormat.Gray8));
            case "bmp-mono": return Encode(new BmpCodec(), Image(PixelFormat.Mono1));
            case "bmp-alpha": return Encode(new BmpCodec(), Image(PixelFormat.Rgba32));
            case "gif": return Encode(new GifCodec(), Image(PixelFormat.Rgb24));
            case "tiff": return Encode(new TiffCodec(), Image(PixelFormat.Rgb24));
            case "tiff-mono": return Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), Image(PixelFormat.Mono1));
            case "gif-pages":
            case "tiff-pages":
                using (var document = new Document(
                [
                    DocumentPage.FromRaster(Image(PixelFormat.Rgb24)),
                    DocumentPage.FromRaster(Pattern(10, 20, PixelFormat.Gray8)),
                    DocumentPage.FromRaster(Pattern(30, 5, PixelFormat.Mono1)),
                ]))
                {
                    return Encode(Codec(name), document);
                }

            default: throw new ArgumentOutOfRangeException(nameof(name));
        }
    }

    /// <summary>Where the pixel data of a single-image file starts: the first IDAT chunk, SOS segment or BMP pixel row.</summary>
    private static int PixelDataStart(byte[] data) => data[0] switch
    {
        0x89 => data.AsSpan().IndexOf("IDAT"u8) - 4,
        0xFF => Segments(data).First(s => s.Marker == 0xDA).Start,
        _ => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(10)),
    };

    /// <summary>Cancels a token when a read at or past <c>cancelAt</c> happens, and records where the last read was.</summary>
    private sealed class CancellingStream(byte[] data, long cancelAt, CancellationTokenSource cancellation) : MemoryStream(data, writable: false)
    {
        public long LastReadPosition { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) // MemoryStream's other overloads call this one
        {
            LastReadPosition = Position;
            if (Position >= cancelAt)
            {
                cancellation.Cancel();
            }

            return base.Read(buffer, offset, count);
        }
    }

    /// <summary>
    /// A read-only stream that counts what is read, and optionally refuses synchronous reads or seeking, or fails instead
    /// of reporting its end (<paramref name="live"/>: more data would follow later, so the read would block).
    /// </summary>
    private sealed class ProbeStream(byte[] data, bool seekable, bool asyncOnly = false, bool live = false) : Stream
    {
        private int _position;

        public long BytesRead { get; private set; }

        public int SyncReads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => seekable;

        public override bool CanWrite => false;

        public override long Length => seekable ? data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => seekable ? _position : throw new NotSupportedException();
            set => _position = seekable ? checked((int)value) : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            SyncReads++;
            return asyncOnly ? throw new NotSupportedException("Synchronous reads are disallowed.") : Take(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return Take(buffer.Span);
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };

        public override void Flush()
        {
            // Nothing to flush.
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <summary>Serves at most 100 bytes at a time, like a slow network stream.</summary>
        private int Take(Span<byte> buffer)
        {
            int count = Math.Min(Math.Min(buffer.Length, 100), Math.Max(data.Length - _position, 0));
            if (live && count == 0)
            {
                throw new InvalidOperationException("The read would block.");
            }

            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            BytesRead += count;
            return count;
        }
    }
}
