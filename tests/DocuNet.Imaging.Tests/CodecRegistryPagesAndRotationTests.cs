using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

#pragma warning disable S6966 // the tests deliberately run the synchronous and asynchronous APIs side by side

/// <summary>
/// TIFF to PNG conversion (single page, and page by page through <see cref="CodecRegistry.ConvertPages"/>), and
/// format-preserving rotation of TIFF and PNG through <see cref="CodecRegistry.Rotate"/>.
/// </summary>
public sealed class CodecRegistryPagesAndRotationTests
{
    private readonly CodecRegistry _registry = new CodecRegistry().RegisterDefaultImageCodecs();

    public static TheoryData<RotationAngle> Angles =>
        [RotationAngle.None, RotationAngle.Clockwise90, RotationAngle.Clockwise180, RotationAngle.Clockwise270];

    public static TheoryData<PixelFormat> Formats => [PixelFormat.Mono1, PixelFormat.Gray8, PixelFormat.Rgb24, PixelFormat.Rgba32];

    // ---------------------------------------------------------------------------------------------------------
    // TIFF -> PNG

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Single_Page_Tiff_Converts_To_Png_With_Pixels_Dpi_And_Icc_Profile(PixelFormat format)
    {
        RasterImage source = WithProfile(Pattern(37, 21, format, 300, 150));
        byte[] tiff = Encode(new TiffCodec(), source);

        byte[] png = Convert(tiff, DocumentFormat.Png);
        using var asyncOutput = new MemoryStream();
        await _registry.ConvertAsync(new MemoryStream(tiff, writable: false), asyncOutput, DocumentFormat.Png);

        foreach (byte[] output in new[] { png, asyncOutput.ToArray() })
        {
            Assert.Equal(DocumentFormat.Png, _registry.DetectFormat(output));
            RasterImage decoded = DecodeSingle(new PngCodec(), output);
            AssertSameImage(source, decoded);
            Assert.Equal(source.IccProfile.ToArray(), decoded.IccProfile.ToArray());
        }
    }

    [Fact]
    public async Task Multi_Page_Tiff_Converts_To_One_Png_Per_Page()
    {
        RasterImage[] pages = MixedPages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        var outputs = new List<MemoryStream>();
        int count = _registry.ConvertPages(new MemoryStream(tiff, writable: false), DocumentFormat.Png, i => Track(outputs, i));
        Assert.Equal(pages.Length, count);
        AssertPngPages(pages, outputs);

        var asyncOutputs = new List<MemoryStream>();
        int asyncCount = await _registry.ConvertPagesAsync(new MemoryStream(tiff, writable: false), DocumentFormat.Png, i => Track(asyncOutputs, i));
        Assert.Equal(pages.Length, asyncCount);
        AssertPngPages(pages, asyncOutputs);
    }

    [Theory]
    [InlineData(TiffCompression.CcittGroup3)]
    [InlineData(TiffCompression.CcittGroup4)]
    [InlineData(TiffCompression.CcittRle)]
    public async Task Multi_Page_Fax_Tiff_Converts_To_Png_Pages(TiffCompression compression)
    {
        RasterImage[] pages =
        [
            Pattern(1728, 40, PixelFormat.Mono1, 204, 196),
            CcittGroup3Tests.Build(333, 50, (x, y) => (x / 9 + y / 12) % 3 != 0),
            Pattern(17, 9, PixelFormat.Mono1, 204, 98),
        ];

        byte[] tiff = Encode(new TiffCodec(compression: compression), new Document(pages.Select(DocumentPage.FromRaster)));

        var outputs = new List<MemoryStream>();
        Assert.Equal(3, _registry.ConvertPages(new MemoryStream(tiff, writable: false), DocumentFormat.Png, i => Track(outputs, i)));
        AssertPngPages(pages, outputs);

        var asyncOutputs = new List<MemoryStream>();
        Assert.Equal(3, await _registry.ConvertPagesAsync(new NonSeekableReadStream(tiff), DocumentFormat.Png, i => Track(asyncOutputs, i)));
        AssertPngPages(pages, asyncOutputs);
    }

    [Fact]
    public void Page_Range_And_LeaveOpen()
    {
        RasterImage[] pages = MixedPages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        // A page range: the factory gets indices relative to the first decoded page.
        var indices = new List<int>();
        var outputs = new List<MemoryStream>();
        int count = _registry.ConvertPages(
            new MemoryStream(tiff, writable: false),
            DocumentFormat.Png,
            i =>
            {
                indices.Add(i);
                return Track(outputs, i);
            },
            new DecodeOptions { StartPage = 1, PageCount = 2 },
            leaveOpen: true);
        Assert.Equal(2, count);
        Assert.Equal([0, 1], indices);
        AssertPngPages(pages[1..3], outputs);
        Assert.All(outputs, s => Assert.True(s.CanWrite, "leaveOpen: the page streams stay open"));

        // By default each page stream is disposed right after its page.
        var disposed = new List<MemoryStream>();
        _registry.ConvertPages(new MemoryStream(tiff, writable: false), DocumentFormat.Png, i => Track(disposed, i));
        Assert.All(disposed, s => Assert.False(s.CanWrite, "the page stream was disposed"));
    }

    [Fact]
    public void EncodePages_Writes_Each_Page_Of_A_Document_In_Any_Single_Image_Format()
    {
        RasterImage[] pages = MixedPages();
        using var document = new Document(pages.Select(DocumentPage.FromRaster), DocumentFormat.Tiff);
        foreach (DocumentFormat format in new[] { DocumentFormat.Png, DocumentFormat.Bmp, DocumentFormat.Jpeg })
        {
            var outputs = new List<MemoryStream>();
            Assert.Equal(pages.Length, _registry.EncodePages(document, format, i => Track(outputs, i)));
            for (int i = 0; i < pages.Length; i++)
            {
                byte[] data = outputs[i].ToArray();
                Assert.Equal(format, _registry.DetectFormat(data));
                using Document decoded = _registry.Decode(new MemoryStream(data));
                RasterImage page = Assert.Single(decoded.Pages).RenderToRaster();
                Assert.Equal((pages[i].Width, pages[i].Height), (page.Width, page.Height));
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Rotation, PNG

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Png_Rotates_And_Stays_Png(PixelFormat format)
    {
        RasterImage source = WithProfile(Pattern(37, 21, format, 300, 150));
        byte[] png = Encode(new PngCodec(), source);

        foreach (RotationAngle angle in Enum.GetValues<RotationAngle>())
        {
            RasterImage expected = source.Rotate(angle);

            byte[] rotated = Rotate(png, angle);
            using var asyncOutput = new MemoryStream();
            await _registry.RotateAsync(new MemoryStream(png, writable: false), asyncOutput, angle);

            foreach (byte[] output in new[] { rotated, asyncOutput.ToArray() })
            {
                Assert.Equal(DocumentFormat.Png, _registry.DetectFormat(output));
                RasterImage decoded = DecodeSingle(new PngCodec(), output);
                AssertSameImage(expected, decoded);
                Assert.Equal(source.IccProfile.ToArray(), decoded.IccProfile.ToArray());
            }
        }

        // A quarter turn swaps the resolution along with the axes.
        RasterImage quarter = DecodeSingle(new PngCodec(), Rotate(png, RotationAngle.Clockwise90));
        Assert.Equal((21, 37), (quarter.Width, quarter.Height));
        Assert.Equal(150, quarter.DpiX, DpiTolerance);
        Assert.Equal(300, quarter.DpiY, DpiTolerance);
    }

    [Fact]
    public async Task RotatePage_On_A_Png_Rotates_Its_Only_Page()
    {
        RasterImage source = Pattern(9, 4, PixelFormat.Rgb24);
        byte[] png = Encode(new PngCodec(), source);

        using var output = new MemoryStream();
        _registry.RotatePage(new MemoryStream(png, writable: false), output, 0, RotationAngle.Clockwise270);
        AssertSameImage(source.Rotate(RotationAngle.Clockwise270), DecodeSingle(new PngCodec(), output.ToArray()));

        using var asyncOutput = new MemoryStream();
        await _registry.RotatePageAsync(new MemoryStream(png, writable: false), asyncOutput, 0, RotationAngle.Clockwise90);
        AssertSameImage(source.Rotate(RotationAngle.Clockwise90), DecodeSingle(new PngCodec(), asyncOutput.ToArray()));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _registry.RotatePage(new MemoryStream(png, writable: false), new MemoryStream(), 1, RotationAngle.Clockwise90));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Rotation, TIFF

    [Theory]
    [MemberData(nameof(Angles))]
    public async Task Multi_Page_Tiff_Rotates_Every_Page_And_Stays_Tiff(RotationAngle angle)
    {
        RasterImage[] pages = MixedPages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        byte[] rotated = Rotate(tiff, angle);
        using var asyncOutput = new MemoryStream();
        await _registry.RotateAsync(new NonSeekableReadStream(tiff), asyncOutput, angle);

        foreach (byte[] output in new[] { rotated, asyncOutput.ToArray() })
        {
            Assert.Equal(DocumentFormat.Tiff, _registry.DetectFormat(output));
            using Document decoded = Decode(new TiffCodec(), output);
            Assert.Equal(pages.Length, decoded.PageCount);
            for (int i = 0; i < pages.Length; i++)
            {
                RasterImage page = decoded.Pages[i].RenderToRaster();
                AssertSameImage(pages[i].Rotate(angle), page);
                Assert.Equal(pages[i].IccProfile.ToArray(), page.IccProfile.ToArray());
            }
        }
    }

    [Fact]
    public async Task RotatePage_Rotates_Only_One_Tiff_Page()
    {
        RasterImage[] pages = MixedPages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        using var output = new MemoryStream();
        _registry.RotatePage(new MemoryStream(tiff, writable: false), output, 1, RotationAngle.Clockwise90);
        using var asyncOutput = new MemoryStream();
        await _registry.RotatePageAsync(new NonSeekableReadStream(tiff), asyncOutput, 1, RotationAngle.Clockwise90);

        foreach (byte[] data in new[] { output.ToArray(), asyncOutput.ToArray() })
        {
            using Document decoded = Decode(new TiffCodec(), data);
            Assert.Equal(pages.Length, decoded.PageCount);
            for (int i = 0; i < pages.Length; i++)
            {
                AssertSameImage(i == 1 ? pages[i].Rotate(RotationAngle.Clockwise90) : pages[i], decoded.Pages[i].RenderToRaster());
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _registry.RotatePage(new MemoryStream(tiff, writable: false), new MemoryStream(), pages.Length, RotationAngle.Clockwise90));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _registry.RotatePageAsync(new MemoryStream(tiff, writable: false), new MemoryStream(), pages.Length, RotationAngle.Clockwise90));
    }

    [Theory]
    [InlineData(TiffCompression.CcittGroup3)]
    [InlineData(TiffCompression.CcittGroup4)]
    [InlineData(TiffCompression.CcittRle)]
    [InlineData(TiffCompression.Deflate)]
    public async Task Fax_Tiff_Rotates_With_The_Registered_Tiff_Compression(TiffCompression compression)
    {
        RasterImage[] pages = [Pattern(1728, 33, PixelFormat.Mono1, 204, 98), CcittGroup3Tests.Build(61, 20, (x, y) => x > y)];
        byte[] tiff = Encode(new TiffCodec(compression: compression), new Document(pages.Select(DocumentPage.FromRaster)));
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().Register(new TiffCodec(compression: compression));

        using var output = new MemoryStream();
        registry.Rotate(new MemoryStream(tiff, writable: false), output, RotationAngle.Clockwise270);
        using var asyncOutput = new MemoryStream();
        await registry.RotateAsync(new NonSeekableReadStream(tiff), asyncOutput, RotationAngle.Clockwise270);

        foreach (byte[] data in new[] { output.ToArray(), asyncOutput.ToArray() })
        {
            Assert.Equal(DocumentFormat.Tiff, registry.DetectFormat(data));
            Assert.Equal((ushort)compression, BitConverter.ToUInt16(data, FindTag(data, 259) + 8));
            using Document decoded = Decode(new TiffCodec(), data);
            for (int i = 0; i < pages.Length; i++)
            {
                AssertSameImage(pages[i].Rotate(RotationAngle.Clockwise270), decoded.Pages[i].RenderToRaster());
            }
        }

        // With the default (Deflate) TIFF codec a fax page stays a bilevel TIFF page.
        byte[] deflated = Rotate(tiff, RotationAngle.Clockwise90);
        Assert.Equal(DocumentFormat.Tiff, _registry.DetectFormat(deflated));
        using Document deflatedDocument = Decode(new TiffCodec(), deflated);
        AssertSameImage(pages[0].Rotate(RotationAngle.Clockwise90), deflatedDocument.Pages[0].RenderToRaster());
    }

    [Fact]
    public async Task Rotation_Validates_Its_Arguments_Before_Reading()
    {
        byte[] png = Encode(new PngCodec(), Pattern(4, 4, PixelFormat.Rgb24));
        var input = new MemoryStream(png, writable: false);
        var output = new MemoryStream();

        Assert.Throws<ArgumentNullException>(() => _registry.Rotate(null!, output, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentNullException>(() => _registry.Rotate(input, null!, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentException>(() => _registry.Rotate(input, input, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentOutOfRangeException>(() => _registry.Rotate(input, output, (RotationAngle)45));
        Assert.Throws<ArgumentOutOfRangeException>(() => _registry.RotatePage(input, output, -1, RotationAngle.Clockwise90));
        Assert.Throws<ArgumentOutOfRangeException>(() => _registry.RotatePage(input, output, 0, (RotationAngle)45));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _registry.RotateAsync(input, output, (RotationAngle)45));
        await Assert.ThrowsAsync<ArgumentException>(() => _registry.RotatePageAsync(input, input, 0, RotationAngle.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _registry.RotatePageAsync(input, output, -2, RotationAngle.None));
        Assert.Equal(0, input.Position);
        Assert.Equal(0, output.Length);

        Assert.Throws<NotSupportedException>(() => _registry.Rotate(new MemoryStream([1, 2, 3, 4]), output, RotationAngle.Clockwise90));
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Four pages of different formats, sizes and resolutions; the gray and color pages carry an ICC profile.</summary>
    private static RasterImage[] MixedPages() =>
    [
        WithProfile(Pattern(31, 17, PixelFormat.Rgb24, 300, 300)),
        WithProfile(Pattern(12, 40, PixelFormat.Gray8, 200, 100)),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
        WithProfile(Pattern(7, 7, PixelFormat.Rgba32, 96, 96)),
    ];

    private static RasterImage WithProfile(RasterImage image) => image.Format switch
    {
        PixelFormat.Gray8 => image.WithIccProfile(IccTestProfiles.GrayGamma(2.2)),
        PixelFormat.Rgb24 or PixelFormat.Rgba32 => image.WithIccProfile(IccTestProfiles.Srgb()),
        _ => image,
    };

    private static MemoryStream Track(List<MemoryStream> outputs, int index)
    {
        Assert.Equal(outputs.Count, index);
        var stream = new MemoryStream();
        outputs.Add(stream);
        return stream;
    }

    private static void AssertPngPages(RasterImage[] expected, List<MemoryStream> outputs)
    {
        Assert.Equal(expected.Length, outputs.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            byte[] png = outputs[i].ToArray();
            Assert.True(png.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']), $"page {i} is not a PNG");
            RasterImage decoded = DecodeSingle(new PngCodec(), png);
            AssertSameImage(expected[i], decoded);
            Assert.Equal(expected[i].IccProfile.ToArray(), decoded.IccProfile.ToArray());
        }
    }

    private byte[] Convert(byte[] input, DocumentFormat target)
    {
        using var output = new MemoryStream();
        _registry.Convert(new MemoryStream(input, writable: false), output, target);
        return output.ToArray();
    }

    private byte[] Rotate(byte[] input, RotationAngle angle)
    {
        using var output = new MemoryStream();
        _registry.Rotate(new MemoryStream(input, writable: false), output, angle);
        return output.ToArray();
    }

    /// <summary>The offset of tag <paramref name="tag"/> in the first IFD of a little-endian TIFF.</summary>
    private static int FindTag(byte[] tiff, ushort tag)
    {
        int ifd = BitConverter.ToInt32(tiff, 4);
        int count = BitConverter.ToUInt16(tiff, ifd);
        for (int i = 0; i < count; i++)
        {
            int entry = ifd + 2 + (i * 12);
            if (BitConverter.ToUInt16(tiff, entry) == tag)
            {
                return entry;
            }
        }

        throw new Xunit.Sdk.XunitException($"tag {tag} not found");
    }

    /// <summary>A read-only, non-seekable stream (like a network stream): lazily decoded TIFFs are spilled to an owned copy.</summary>
    private sealed class NonSeekableReadStream(byte[] data) : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 1000));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
