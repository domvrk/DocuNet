using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Every way to open a PDF enforces the input limit, encrypted files are rejected clearly in every mode, the PDF codec
/// honours its configured JPEG quality, and the renderer's probe pass still finds full-page images.
/// </summary>
public sealed class PdfOpenLimitsAndEncryptionTests
{
    private static readonly byte[] Fixture = File.ReadAllBytes(TestHelpers.FixturePath("07-xref-stream-pdf15.pdf"));
    private static readonly byte[] CorruptFixture = File.ReadAllBytes(
        Path.Combine(Path.GetDirectoryName(TestHelpers.FixturePath("07-xref-stream-pdf15.pdf"))!, "..", "pdfs-corrupt", "corrupt-02-garbage-prefix-and-suffix.pdf"));

    // ---- MaxInputBytes on Open(Stream) / OpenFile -----------------------------------------------------------------

    private static readonly string[] EntryPoints =
    [
        "PdfDocument.Open",
        "PdfDocument.Open, strict",
        "PdfDocument.Open, lenient",
        "PdfDocument.OpenStreaming",
        "PdfDocument.OpenStreamingAsync",
        "PdfCodec.Decode",
        "PdfCodec.Decode, lenient",
        "PdfCodec.DecodeAsync",
        "PdfCodec.Identify",
        "PdfCodec.IdentifyAsync",
        "CodecRegistry.Decode",
        "CodecRegistry.DecodeAsync",
        "PdfMerger.Merge",
        "PdfMerger.MergeAsync",
    ];

    public static TheoryData<string, bool> EntryPointsAndStreams()
    {
        var data = new TheoryData<string, bool>();
        foreach (string entryPoint in EntryPoints)
        {
            data.Add(entryPoint, true);
            data.Add(entryPoint, false);
        }

        return data;
    }

    /// <summary>
    /// Every way to read a PDF from a stream accepts an input of exactly the limit, and rejects a longer one without
    /// reading much: nothing of a seekable input, at most one byte past the limit of any other.
    /// </summary>
    [Theory]
    [MemberData(nameof(EntryPointsAndStreams))]
    public async Task Every_Stream_Entry_Point_Enforces_MaxInputBytes(string entryPoint, bool seekable)
    {
        byte[] sample = entryPoint.EndsWith(", lenient", StringComparison.Ordinal) ? CorruptFixture : Fixture;
        Assert.Equal(1, await CountPages(entryPoint, Input(entryPoint, sample, seekable), sample.Length));

        byte[] oversized = new byte[300_000];
        "%PDF-1.4\n"u8.CopyTo(oversized);
        foreach ((byte[] data, long limit) in new[] { (sample, sample.Length - 1L), (sample, 100L), (oversized, 1_000L) })
        {
            Stream input = Input(entryPoint, data, seekable);
            ImageCodecException ex = await Assert.ThrowsAsync<ImageCodecException>(() => CountPages(entryPoint, input, limit));
            Assert.True(ex.IsLimitExceeded);

            // The registry also reads up to 1 KiB to detect the format before it picks the codec that has the limit.
            long sniffed = entryPoint.StartsWith("CodecRegistry", StringComparison.Ordinal) ? 1024 : 0;
            long allowed = Math.Max(seekable ? 0 : limit + 1, sniffed);
            long read = input is AsyncOnlyStream asyncOnly ? asyncOnly.Transferred : ((CountingStream)input).BytesRead;
            Assert.True(read <= allowed, $"read {read} bytes for a {limit} byte limit");
        }
    }

    [Fact]
    public void Open_Stream_Reads_A_Seekable_Input_From_Its_Current_Position()
    {
        byte[] prefixed = [.. "junk"u8, .. Fixture];
        var stream = new MemoryStream(prefixed) { Position = 4 };
        using PdfDocument document = PdfDocument.Open(stream, maxInputBytes: Fixture.Length);
        Assert.True(document.PageCount > 0);
    }

    [Fact]
    public void Open_Stream_Applies_The_Default_Limit_Before_Reading()
    {
        // Claims to be one byte over the 256 MiB default; any read fails the test.
        var huge = new FakeLengthStream(ImageDecodeLimits.Default.MaxInputBytes + 1);
        Assert.True(Assert.Throws<ImageCodecException>(() => PdfDocument.Open(huge)).IsLimitExceeded);
        Assert.True(Assert.Throws<ImageCodecException>(() => PdfDocument.Open(huge, PdfOpenOptions.LenientMode)).IsLimitExceeded);

        var atLimit = new FakeLengthStream(10);
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.Open(atLimit, maxInputBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.Open(atLimit, PdfOpenOptions.Strict, -1));
    }

    [Fact]
    public void OpenFile_Enforces_MaxInputBytes_Before_Reading_The_File()
    {
        string path = Path.Combine(Path.GetTempPath(), $"docunet-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, Fixture);
        try
        {
            using (PdfDocument ok = PdfDocument.OpenFile(path))
            {
                Assert.True(ok.PageCount > 0);
            }

            using (PdfDocument ok = PdfDocument.OpenFile(path, PdfOpenOptions.LenientMode, Fixture.Length))
            {
                Assert.True(ok.PageCount > 0);
            }

            Assert.True(Assert.Throws<ImageCodecException>(() => PdfDocument.OpenFile(path, maxInputBytes: Fixture.Length - 1)).IsLimitExceeded);
            Assert.True(Assert.Throws<ImageCodecException>(() => PdfDocument.OpenFile(path, PdfOpenOptions.Strict, 100)).IsLimitExceeded);
            Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.OpenFile(path, maxInputBytes: -1));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Encrypted PDFs --------------------------------------------------------------------------------------------

    public static TheoryData<bool, bool> EncryptedCases => new()
    {
        { false, false },
        { false, true },
        { true, false },
        { true, true },
    };

    [Theory]
    [MemberData(nameof(EncryptedCases))]
    public void Encrypted_Pdfs_Are_Rejected_On_Open_In_Strict_And_Lenient_Mode(bool lenient, bool resolvableEncrypt)
    {
        byte[] pdf = EncryptedPdf(resolvableEncrypt);
        PdfOpenOptions options = lenient ? PdfOpenOptions.LenientMode : PdfOpenOptions.Strict;

        AssertEncrypted(() => PdfDocument.Open(pdf, options));
        AssertEncrypted(() => PdfDocument.Open(new MemoryStream(pdf), options));
        AssertEncrypted(() => PdfDocument.OpenStreaming(new MemoryStream(pdf), options));
        AssertEncrypted(() => PdfDocument.OpenStreamingAsync(new MemoryStream(pdf), options).GetAwaiter().GetResult());
        if (!lenient)
        {
            AssertEncrypted(() => PdfDocument.Open(pdf));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_Pdfs_Are_Rejected_When_Decoding_Or_Rendering_Through_The_Codec(bool lenient)
    {
        byte[] pdf = EncryptedPdf(resolvableEncrypt: true);
        var codec = new PdfCodec(lenient);
        AssertEncrypted(() => codec.Decode(new MemoryStream(pdf)));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await codec.DecodeAsync(new MemoryStream(pdf)));

        // PDF -> PNG conversion (the render path) fails with the same clear error instead of rendering garbage.
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().Register(codec);
        AssertEncrypted(() => registry.Convert(new MemoryStream(pdf), new MemoryStream(), DocumentFormat.Png));
    }

    [Fact]
    public void Encrypted_Pdf_With_A_Damaged_Xref_Is_Still_Rejected_In_Lenient_Mode()
    {
        // Break the startxref offset so lenient mode rebuilds the cross-reference data by scanning.
        string text = Encoding.Latin1.GetString(EncryptedPdf(resolvableEncrypt: true));
        int startxref = text.LastIndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
        int end = text.IndexOf('\n', startxref);
        byte[] damaged = Encoding.Latin1.GetBytes(text[..startxref] + "999999" + text[end..]);

        AssertEncrypted(() => PdfDocument.Open(damaged, PdfOpenOptions.LenientMode));
    }

    // ---- PdfCodec JPEG quality ------------------------------------------------------------------------------------

    [Fact]
    public async Task PdfCodec_Keeps_Its_Configured_JpegQuality_Unless_EncodeOptions_Quality_Is_Set()
    {
        static PdfCodec JpegCodec(int quality) =>
            new(imageOptions: new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = quality });

        RasterImage image = Pattern(48, 32, PixelFormat.Rgb24);
        byte[] configured20 = Encode(JpegCodec(20), image, null);
        byte[] configured95 = Encode(JpegCodec(95), image, null);

        Assert.NotEqual(configured20, configured95);
        Assert.Equal(configured20, Encode(JpegCodec(20), image, new EncodeOptions { RenderDpi = 300 })); // Quality unset
        Assert.Equal(configured20, Encode(JpegCodec(95), image, new EncodeOptions { Quality = 20 }));   // explicit override
        Assert.Equal(configured95, Encode(JpegCodec(20), image, new EncodeOptions { Quality = 95 }));
        Assert.Equal(Encode(JpegCodec(90), image, null), Encode(new PdfCodec(imageOptions: new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg }), image, null));

        using var asyncOutput = new MemoryStream();
        await JpegCodec(20).EncodeAsync(Document.FromRaster(image), asyncOutput);
        Assert.Equal(configured20, asyncOutput.ToArray());
    }

    // ---- Probe pass ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("q 100 0 0 100 0 0 cm /Im0 Do Q", true)]                                       // the image alone
    [InlineData("1 0 0 rg 0 0 100 100 re f q 100 0 0 100 0 0 cm /Im0 Do Q", true)]             // background, then image
    [InlineData("0 0 10 10 re f 20 20 10 10 re f q 100 0 0 100 0 0 cm /Im0 Do Q", true)]       // two marks first, covered
    [InlineData("q 100 0 0 100 0 0 cm /Im0 Do Q 0 0 10 10 re f", false)]                       // a mark after the image
    [InlineData("0 0 10 10 re f 20 20 10 10 re f 40 40 10 10 re f", false)]                     // no image at all
    public void Full_Page_Image_Passthrough_Is_Detected_And_Other_Pages_Render_Normally(string content, bool native)
    {
        byte[] pdf = RenderTestHelpers.PagePdf(content, writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 3, N("DeviceRGB"), 8)]), new byte[4 * 3 * 3])))))]);

        RasterImage rendered = RenderTestHelpers.Render(pdf, dpi: 144);
        Assert.Equal(native ? (4, 3) : (200, 200), (rendered.Width, rendered.Height));
    }

    [Fact]
    public void Earlier_Marks_Covered_By_A_Later_Opaque_Full_Page_Image_Still_Pass_Through_At_Native_Resolution()
    {
        // Several marks (fills, a stroke, text) before an opaque full-page image: the image hides them all.
        byte[] pixels = new byte[4 * 3 * 3];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i * 7);
        }

        const string content =
            "1 0 0 rg 0 0 10 10 re f 20 20 10 10 re f 0 0 1 RG 5 w 0 0 m 100 100 l S BT /F1 12 Tf 10 50 Td (Hidden) Tj ET "
            + "q 100 0 0 100 0 0 cm /Im0 Do Q";
        byte[] pdf = RenderTestHelpers.PagePdf(content, writer =>
        [
            ("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 3, N("DeviceRGB"), 8)]), pixels))))),
            ("Font", D(("F1", RenderTestHelpers.StandardFont("Helvetica")))),
        ]);

        RasterImage rendered = RenderTestHelpers.Render(pdf, dpi: 144);
        Assert.Equal((4, 3), (rendered.Width, rendered.Height));
        Assert.Equal(PixelFormat.Rgb24, rendered.Format);
        Assert.Equal(pixels, rendered.ReadOnlyData.ToArray());
        Assert.Equal(4 * 72.0 / 100, rendered.DpiX, 6);
        Assert.Equal(3 * 72.0 / 100, rendered.DpiY, 6);
    }

    [Fact]
    public void A_Text_And_Vector_Page_Without_XObjects_Renders_Normally()
    {
        byte[] pdf = RenderTestHelpers.PagePdf(
            "1 0 0 rg 10 10 30 30 re f 0 0 1 RG 2 w 60 60 m 90 90 l S BT /F1 12 Tf 10 80 Td (Text) Tj ET",
            _ => [("Font", D(("F1", RenderTestHelpers.StandardFont("Helvetica"))))]);

        RasterImage rendered = RenderTestHelpers.Render(pdf);
        Assert.Equal((100, 100), (rendered.Width, rendered.Height));
        Assert.True(RenderTestHelpers.IsRed(RenderTestHelpers.At(rendered, 25, 25)));
        RenderTestHelpers.AssertWhite(RenderTestHelpers.At(rendered, 50, 30));
        Assert.True(RenderTestHelpers.Count(rendered, RenderTestHelpers.IsInk, region: (5, 70, 60, 95)) > 0);
    }

    [Fact]
    public void A_Full_Page_Image_On_A_Vanishingly_Small_Page_Falls_Back_To_Compositing()
    {
        // The native DPI (4 px over 1e-308 pt) overflows to infinity: the page is composited instead of throwing.
        byte[] pdf = RenderTestHelpers.PagePdf(
            "q 0.000001 0 0 0.000001 0 0 cm /Im0 Do Q",
            writer => [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 3, N("DeviceRGB"), 8)]), new byte[4 * 3 * 3])))))],
            width: 1e-308,
            height: 1e-308);

        using PdfDocument document = PdfDocument.Open(pdf);
        Assert.InRange(document.Pages[0].MediaBox.Width, double.Epsilon, 1e-300);

        RasterImage rendered = document.Pages[0].Render(144);
        Assert.Equal((1, 1), (rendered.Width, rendered.Height));
        Assert.True(double.IsFinite(rendered.DpiX) && double.IsFinite(rendered.DpiY));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static void AssertEncrypted(Func<object> open) =>
        Assert.Equal("Encrypted PDFs are not supported.", Assert.Throws<NotSupportedException>(open).Message);

    private static void AssertEncrypted(Action open) =>
        Assert.Equal("Encrypted PDFs are not supported.", Assert.Throws<NotSupportedException>(open).Message);

    /// <summary>A one-page PDF whose trailer declares <c>/Encrypt</c> (a real dictionary, or a dangling reference).</summary>
    private static byte[] EncryptedPdf(bool resolvableEncrypt)
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");
        pdf.Object(4, "<< /Filter /Standard /V 1 /R 2 /O (0123456789abcdef0123456789abcdef) /U (0123456789abcdef0123456789abcdef) /P -4 >>");
        pdf.XrefTable(5, resolvableEncrypt ? "/Root 1 0 R /Encrypt 4 0 R /ID [<00> <00>]" : "/Root 1 0 R /Encrypt 99 0 R");
        return pdf.ToArray();
    }

    private static byte[] Encode(PdfCodec codec, RasterImage image, EncodeOptions? options)
    {
        using var output = new MemoryStream();
        codec.Encode(Document.FromRaster(image), output, options);
        return output.ToArray();
    }

    private static bool IsAsync(string entryPoint) => entryPoint.EndsWith("Async", StringComparison.Ordinal);

    /// <summary>An input that counts the bytes read; the asynchronous entry points get one that refuses synchronous reads.</summary>
    private static Stream Input(string entryPoint, byte[] data, bool seekable) => (IsAsync(entryPoint), seekable) switch
    {
        (false, _) => new CountingStream(data, seekable),
        (true, true) => AsyncOnlyStream.ForSeekableReading(data),
        (true, false) => AsyncOnlyStream.ForReading(data),
    };

    private static async Task<int> CountPages(string entryPoint, Stream input, long limit)
    {
        var limits = new ImageDecodeLimits { MaxInputBytes = limit };
        var merge = new PdfMergeOptions { MaxInputBytes = limit };
        switch (entryPoint)
        {
            case "PdfDocument.OpenStreamingAsync":
            {
                using PdfDocument document = await PdfDocument.OpenStreamingAsync(input, maxInputBytes: limit);
                return document.PageCount;
            }

            case "PdfCodec.DecodeAsync":
            {
                using Document document = await new PdfCodec(limits).DecodeAsync(input);
                return document.PageCount;
            }

            case "PdfCodec.IdentifyAsync":
                return (await new PdfCodec(limits).IdentifyAsync(input)).PageCount;
            case "CodecRegistry.DecodeAsync":
            {
                using Document document = await new CodecRegistry().RegisterPdfCodec(limits).DecodeAsync(input);
                return document.PageCount;
            }

            case "PdfMerger.MergeAsync":
            {
                await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
                await PdfMerger.MergeAsync([input], output, merge);
                return PdfDocument.Open(output.ToArray()).PageCount;
            }

            default:
                return CountPagesSynchronously(entryPoint, input, limits, merge);
        }
    }

    private static int CountPagesSynchronously(string entryPoint, Stream input, ImageDecodeLimits limits, PdfMergeOptions merge)
    {
        long limit = limits.MaxInputBytes;
        switch (entryPoint)
        {
            case "PdfDocument.Open":
                return Count(PdfDocument.Open(input, maxInputBytes: limit));
            case "PdfDocument.Open, strict":
                return Count(PdfDocument.Open(input, PdfOpenOptions.Strict, limit));
            case "PdfDocument.Open, lenient":
                return Count(PdfDocument.Open(input, PdfOpenOptions.LenientMode, limit));
            case "PdfDocument.OpenStreaming":
                return Count(PdfDocument.OpenStreaming(input, maxInputBytes: limit));
            case "PdfCodec.Decode":
                return Count(new PdfCodec(limits).Decode(input));
            case "PdfCodec.Decode, lenient":
                return Count(new PdfCodec(lenient: true, limits).Decode(input));
            case "PdfCodec.Identify":
                return new PdfCodec(limits).Identify(input).PageCount;
            case "CodecRegistry.Decode":
                return Count(new CodecRegistry().RegisterPdfCodec(limits).Decode(input));
            case "PdfMerger.Merge":
            {
                using var output = new MemoryStream();
                PdfMerger.Merge([input], output, merge);
                return Count(PdfDocument.Open(output.ToArray()));
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(entryPoint), entryPoint, "Unknown entry point.");
        }

        static int Count(IDisposable document)
        {
            using (document)
            {
                return document is PdfDocument pdf ? pdf.PageCount : ((Document)document).PageCount;
            }
        }
    }

    /// <summary>A read-only stream over a byte array, optionally non-seekable, that counts the bytes read.</summary>
    private sealed class CountingStream(byte[] data, bool seekable) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => seekable;
        public override bool CanWrite => false;
        public override long Length => seekable ? _inner.Length : throw new NotSupportedException();

        public override long Position
        {
            get => seekable ? _inner.Position : throw new NotSupportedException();
            set => _inner.Position = seekable ? value : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => seekable ? _inner.Seek(offset, origin) : throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A seekable stream that reports <paramref name="length"/> bytes but fails if anything is read.</summary>
    private sealed class FakeLengthStream(long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The stream must not be read.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
