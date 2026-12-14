using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Deterministic, seed-reproducible fuzz tests for <see cref="PdfImageExtractor"/> and the PDF codec's page
/// renderer: random color spaces, bit depths, <c>/Decode</c> arrays, soft masks, sizes and (truncated) data.
/// Only <see cref="PdfParseException"/> and <see cref="ImageCodecException"/> are acceptable failures.
/// </summary>
public sealed class PdfImageExtractorFuzzTests
{
    private const int Seed = 4_2026_12;

    private static readonly ImageDecodeLimits Limits = new()
    {
        MaxWidth = 512,
        MaxHeight = 512,
        MaxPixelBufferBytes = 1 << 20,
        MaxTotalPixelBytes = 4 << 20,
    };

    [Fact]
    public void Fuzz_Random_Image_Dictionaries_Never_Crash()
    {
        var rng = new Random(Seed);
        int decoded = 0;
        for (int iteration = 0; iteration < 600; iteration++)
        {
            byte[] pdf = ImagePdfBytes(writer => WriteRandomImage(writer, rng, allowMask: true));
            if (Exercise(pdf, $"#{iteration}"))
            {
                decoded++;
            }
        }

        // The generator is biased towards valid images, so a good share must decode successfully.
        Assert.True(decoded > 100, $"only {decoded} random images decoded");
    }

    [Fact]
    public void Fuzz_Mutated_Builder_Output_Never_Crashes()
    {
        var rng = new Random(Seed + 1);
        PixelFormat[] formats = [PixelFormat.Rgb24, PixelFormat.Rgba32, PixelFormat.Gray8, PixelFormat.Mono1];
        foreach (PixelFormat format in formats)
        {
            byte[] baseline = new PdfDocumentBuilder()
                .AddImagePage(Pattern(13, 9, format), new PdfImageEncodingOptions { UsePngPredictor = false })
                .ToArray();
            for (int iteration = 0; iteration < 80; iteration++)
            {
                byte[] mutated = (byte[])baseline.Clone();
                int edits = rng.Next(1, 6);
                for (int e = 0; e < edits; e++)
                {
                    mutated[rng.Next(mutated.Length)] = (byte)rng.Next(256);
                }

                Exercise(mutated, $"{format}#{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Malformed_Fields_Are_Rejected_Cleanly()
    {
        // Each case overrides fields of a valid 4x4 8-bit /DeviceGray image with 16 zero bytes; `Accepted` says
        // whether the result is still a decodable image (lenient but well-defined) or must be rejected.
        (bool Accepted, (string Key, PdfObject Value)[] Overrides)[] cases =
        [
            (false, [("ColorSpace", I(3))]),
            (false, [("ColorSpace", A())]),
            (false, [("ColorSpace", A(N("Indexed")))]),
            (false, [("ColorSpace", A(N("Indexed"), N("DeviceRGB"), I(300), new PdfString(new byte[3])))]),
            (false, [("ColorSpace", A(N("Indexed"), N("DeviceRGB"), I(-1), new PdfString(new byte[3])))]),
            (false, [("ColorSpace", A(N("Indexed"), N("DeviceRGB"), I(4), new PdfString(new byte[3])))]),
            (false, [("ColorSpace", A(N("Indexed"), A(N("Indexed"), N("DeviceGray"), I(0), new PdfString([0])), I(0), new PdfString([0])))]),
            (false, [("ColorSpace", A(N("Indexed"), N("DeviceGray"), I(1), I(5)))]),
            (false, [("ColorSpace", A(N("ICCBased"), I(1)))]),
            (false, [("ColorSpace", N("Pattern"))]),
            (false, [("Decode", A(I(0)))]),
            (false, [("Decode", A(I(0), N("x")))]),
            (false, [("Decode", N("Bad"))]),
            (true, [("Decode", A(new PdfReal(1e300), new PdfReal(-1e300)))]), // finite: clamped to [0, 1]
            (true, [("SMask", I(4))]), // not a stream: ignored
            (false, [("BitsPerComponent", I(0))]),
            (false, [("BitsPerComponent", I(-8))]),
            (false, [("BitsPerComponent", I(32))]),
            (false, [("Width", I(-5))]),
            (false, [("Width", I(int.MaxValue))]),
            (false, [("Height", new PdfInteger(long.MaxValue))]),
            (false, [("Filter", N("CCITTFaxDecode"))]),
            (false, [("Filter", N("DCTDecode"))]),
            (false, [("Filter", N("FlateDecode"))]),
            (true, [("ImageMask", PdfBoolean.True), ("BitsPerComponent", I(8))]), // stencils are always 1 bit
            (false, [("ImageMask", PdfBoolean.True), ("Decode", A(I(0), I(0)))]),
        ];

        foreach ((bool accepted, (string Key, PdfObject Value)[] overrides) in cases)
        {
            var entries = ImageHeader(4, 4, N("DeviceGray"), 8).ToDictionary(e => e.Key, e => e.Value);
            foreach ((string key, PdfObject value) in overrides)
            {
                entries[key] = value;
            }

            byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(
                new PdfStream(D([.. entries.Select(e => (e.Key, e.Value))]), new byte[16])));
            string context = string.Join(",", overrides.Select(o => $"{o.Key}={o.Value}"));
            Assert.True(accepted == Exercise(pdf, context), $"{context}: expected {(accepted ? "success" : "rejection")}");
        }
    }

    [Fact]
    public void Truncated_Data_And_Mismatched_SMask_Sizes_Are_Handled()
    {
        foreach (int length in new[] { 0, 1, 47, 48 })
        {
            byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(
                new PdfStream(D([.. ImageHeader(4, 4, N("DeviceRGB"), 8)]), new byte[length])));
            bool ok = Exercise(pdf, $"length {length}");
            Assert.Equal(length >= 48, ok);
        }

        // An /SMask of a different size is resampled; a non-image /SMask fails cleanly.
        byte[] resampled = ImagePdfBytes(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(7, 3, N("DeviceGray"), 8)]), new byte[21]));
            var header = ImageHeader(4, 4, N("DeviceGray"), 8);
            header.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. header]), new byte[16]));
        });
        Assert.True(Exercise(resampled, "resampled mask"));

        byte[] badMask = ImagePdfBytes(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D(("Width", I(2))), new byte[4]));
            var header = ImageHeader(4, 4, N("DeviceGray"), 8);
            header.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. header]), new byte[16]));
        });
        Assert.False(Exercise(badMask, "bad mask"));
    }

    /// <summary>Extracts every image and renders every page; returns true when everything succeeded.</summary>
    private static bool Exercise(byte[] pdf, string context)
    {
        bool ok = true;
        try
        {
            PdfDocument document = PdfDocument.Open(pdf);
            foreach (PdfPage page in document.Pages)
            {
                ok &= Attempt(() => page.ExtractImages(Limits), context);
            }
        }
        catch (Exception ex) when (ex is PdfParseException or PdfFilterException or ImageCodecException)
        {
            ok = false;
        }

        var codec = new PdfCodec(Limits);
        try
        {
            using Core.Documents.Document document = Decode(codec, pdf);
            foreach (Core.Documents.DocumentPage page in document.Pages)
            {
                ok &= Attempt(() => page.RenderToRaster(36), context);
            }
        }
        catch (Exception ex) when (ex is PdfParseException or PdfFilterException or ImageCodecException)
        {
            ok = false;
        }

        return ok;
    }

    private static bool Attempt(Func<object> action, string context)
    {
        try
        {
            Assert.NotNull(action());
            return true;
        }
        catch (Exception ex) when (ex is PdfParseException or ImageCodecException)
        {
            return false;
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            Assert.Fail($"{context}: unexpected {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            return false;
        }
    }

    private static PdfIndirectReference WriteRandomImage(PdfWriter writer, Random rng, bool allowMask)
    {
        int width = rng.Next(10) == 0 ? rng.Next(-2, 2000) : rng.Next(1, 24);
        int height = rng.Next(10) == 0 ? rng.Next(-2, 2000) : rng.Next(1, 24);
        int bpc = rng.Next(8) == 0 ? rng.Next(-1, 20) : new[] { 1, 2, 4, 8, 16 }[rng.Next(5)];
        (PdfObject colorSpace, int components) = RandomColorSpace(writer, rng);

        var entries = new List<(string Key, PdfObject Value)>
        {
            ("Type", N("XObject")), ("Subtype", N("Image")),
            ("Width", I(width)), ("Height", I(height)),
            ("BitsPerComponent", I(bpc)), ("ColorSpace", colorSpace),
        };

        if (rng.Next(6) == 0)
        {
            entries.Add(("ImageMask", PdfBoolean.True));
        }

        if (rng.Next(4) == 0)
        {
            int count = rng.Next(5) == 0 ? rng.Next(0, 9) : 2 * components;
            entries.Add(("Decode", new PdfArray(Enumerable.Range(0, count).Select(_ => (PdfObject)new PdfReal(rng.NextDouble() * 2 - 0.5)))));
        }

        if (allowMask && rng.Next(4) == 0)
        {
            entries.Add(("SMask", WriteRandomImage(writer, rng, allowMask: false)));
        }

        long expected = Math.Max(0, ((long)Math.Max(width, 0) * components * Math.Max(bpc, 0) + 7) / 8 * Math.Max(height, 0));
        int length = rng.Next(3) switch
        {
            0 => (int)Math.Min(expected, 1 << 16),
            1 => rng.Next(0, (int)Math.Min(expected + 2, 1 << 16)),
            _ => (int)Math.Min(expected + rng.Next(0, 10), 1 << 16),
        };

        byte[] data = new byte[length];
        rng.NextBytes(data);
        if (rng.Next(3) == 0)
        {
            entries.Add(("Filter", N("FlateDecode")));
            data = rng.Next(4) == 0 ? data : TestHelpers.ZlibCompress(data);
        }

        return writer.WriteObject(new PdfStream(D([.. entries]), data));
    }

    private static (PdfObject ColorSpace, int Components) RandomColorSpace(PdfWriter writer, Random rng)
    {
        switch (rng.Next(7))
        {
            case 0:
                return (N("DeviceGray"), 1);
            case 1:
                return (N("DeviceRGB"), 3);
            case 2:
                return (N("DeviceCMYK"), 4);
            case 3:
            {
                int hival = rng.Next(-1, 260);
                byte[] lookup = new byte[rng.Next(0, 800)];
                rng.NextBytes(lookup);
                PdfObject table = rng.Next(2) == 0
                    ? new PdfString(lookup)
                    : writer.WriteObject(new PdfStream(PdfDictionary.Empty, lookup));
                return (A(N("Indexed"), rng.Next(2) == 0 ? N("DeviceRGB") : N("DeviceGray"), I(hival), table), 1);
            }

            case 4:
            {
                int n = rng.Next(0, 6);
                PdfIndirectReference profile = writer.WriteObject(new PdfStream(D(("N", I(n))), new byte[8]));
                return (A(N("ICCBased"), profile), Math.Max(n, 1));
            }

            case 5:
                return (N(rng.Next(2) == 0 ? "Lab" : "Separation"), 1);
            default:
                return (rng.Next(2) == 0 ? PdfNull.Instance : A(I(rng.Next())), 1);
        }
    }

    /// <summary>
    /// Decodes <paramref name="pdf"/>. The codec reads a seekable input in place while pages render, so the input is
    /// left open (a MemoryStream over an array holds no resources); the returned document owns the reader.
    /// </summary>
    private static Core.Documents.Document Decode(PdfCodec codec, byte[] pdf) =>
        codec.Decode(new MemoryStream(pdf, writable: false));
}
