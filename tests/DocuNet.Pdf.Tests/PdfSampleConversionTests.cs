using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The row kernels of <see cref="PdfSampleConverter"/> against a pixel-at-a-time reference, and who owns the pixels of an
/// image whose samples need no conversion.
/// </summary>
public sealed class PdfSampleConversionTests
{
    // Widths around the eight-sample and four-pixel steps of the kernels, and a few beyond.
    private static readonly int[] Widths = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 15, 16, 17, 33];

    // Each width in a small image, unpacked sample by sample, and in one tall enough for a table.
    private static readonly (int Width, int Height)[] Sizes =
        [.. Widths.SelectMany(width => new[] { (width, 3), (width, (300 / width) + 1) })];

    [Theory]
    [InlineData("DeviceGray", 1)]
    [InlineData("DeviceRGB", 3)]
    [InlineData("DeviceCMYK", 4)]
    public void Direct_Samples_Match_The_Reference(string colorSpace, int components)
    {
        double[]?[] decodes =
        [
            null,
            [.. Enumerable.Range(0, components).SelectMany(_ => new double[] { 0, 1 })],
            [.. Enumerable.Range(0, components).SelectMany(_ => new double[] { 1, 0 })],
            [.. Enumerable.Range(0, components).SelectMany(c => new[] { 0.1 * c, 1.2 - (0.3 * c) })],
        ];
        var random = new Random(41);
        foreach (int bpc in new[] { 1, 2, 4, 8, 16 })
        {
            foreach (double[]? decode in decodes)
            {
                if (bpc == 1 && components == 1 && decode is null or [0, 1] or [1, 0])
                {
                    continue; // kept as Mono1
                }

                foreach ((int width, int height) in Sizes)
                {
                    byte[] samples = RandomBytes(random, RowBytes(width, components, bpc) * height);
                    var entries = ImageHeader(width, height, N(colorSpace), bpc);
                    if (decode is not null)
                    {
                        entries.Add(("Decode", A([.. decode.Select(v => new PdfReal(v))])));
                    }

                    RasterImage image = Extract(entries, samples);

                    int max = (1 << Math.Min(bpc, 8)) - 1;
                    byte[] expected = Reference(samples, width, height, components, bpc, (c, s) =>
                    {
                        double min = decode?[2 * c] ?? 0;
                        double top = decode?[(2 * c) + 1] ?? 1;
                        return (byte)Math.Round(Math.Clamp(min + (s * (top - min) / max), 0.0, 1.0) * 255.0);
                    });
                    Assert.Equal(components == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb24, image.Format);
                    Assert.Equal(expected, image.ReadOnlyData.ToArray());
                }
            }
        }
    }

    [Theory]
    [InlineData("DeviceGray", 1)]
    [InlineData("DeviceRGB", 3)]
    [InlineData("DeviceCMYK", 4)]
    public void Indexed_Samples_Match_The_Reference(string baseSpace, int components)
    {
        var random = new Random(42);
        foreach (int bpc in new[] { 1, 2, 4, 8 })
        {
            int max = (1 << bpc) - 1;
            foreach (int hival in new[] { max, max / 2 }) // samples past hival use the last color
            {
                byte[] palette = RandomBytes(random, (hival + 1) * components);
                foreach (bool reversed in new[] { false, true })
                {
                    foreach ((int width, int height) in Sizes)
                    {
                        byte[] samples = RandomBytes(random, RowBytes(width, 1, bpc) * height);
                        var entries = ImageHeader(width, height, A(N("Indexed"), N(baseSpace), I(hival), new PdfString(palette, isHex: true)), bpc);
                        if (reversed)
                        {
                            entries.Add(("Decode", A(I(max), I(0))));
                        }

                        RasterImage image = Extract(entries, samples);

                        byte[] inks = new byte[width * height * components];
                        for (int i = 0; i < width * height; i++)
                        {
                            int sample = Sample(samples, width, 1, bpc, i / width, i % width);
                            int index = Math.Min(reversed ? max - sample : sample, hival);
                            palette.AsSpan(index * components, components).CopyTo(inks.AsSpan(i * components));
                        }

                        Assert.Equal(ToPixels(inks, components), image.ReadOnlyData.ToArray());
                    }
                }
            }
        }
    }

    [Fact]
    public void Every_Ink_And_Black_Pair_Converts_Like_The_Formula_At_Every_Position()
    {
        byte[] cmyk = new byte[256 * 256 * 4];
        for (int i = 0; i < 256 * 256; i++)
        {
            (cmyk[i * 4], cmyk[(i * 4) + 1], cmyk[(i * 4) + 2], cmyk[(i * 4) + 3]) = ((byte)i, (byte)(i + 85), (byte)~i, (byte)(i >> 8));
        }

        byte[] rgb = new byte[256 * 256 * 3];
        PdfSampleConverter.CmykToRgb(cmyk, rgb);

        Assert.Equal(ToPixels(cmyk, 4), rgb);
    }

    [Fact]
    public void Kernels_Do_Not_Write_Past_The_Row()
    {
        var random = new Random(43);
        uint[] colors = [.. Enumerable.Range(0, 256).Select(i => 0xFF000000u | (uint)i)];
        foreach (int width in Widths)
        {
            byte[] target = new byte[(width * 3) + 16];
            target.AsSpan().Fill(0xA5);
            PdfSampleConverter.CmykToRgb(RandomBytes(random, width * 4), target.AsSpan(0, width * 3));
            PdfSampleConverter.PaletteToRgb(RandomBytes(random, width), colors, target.AsSpan(0, width * 3));
            foreach (int bpc in new[] { 1, 2, 4 })
            {
                byte[][] luts = [[.. Enumerable.Range(0, 1 << bpc).Select(i => (byte)i)]];
                new PdfSampleConverter(bpc, luts, sampleCount: 1000).MapRow(RandomBytes(random, RowBytes(width * 3, 1, bpc)), target.AsSpan(0, width * 3));
            }

            Assert.True(target.AsSpan(width * 3).IndexOfAnyExcept((byte)0xA5) < 0, $"width {width}");
        }
    }

    [Theory]
    [InlineData(7, 3)]
    [InlineData(40, 9)]
    [InlineData(1, 1)]
    public void A_Soft_Mask_Of_Another_Size_Is_Sampled_At_The_Pixel_Centres(int maskWidth, int maskHeight)
    {
        const int Width = 19;
        const int Height = 5;
        var random = new Random(44);
        byte[] mask = RandomBytes(random, maskWidth * maskHeight);
        RasterImage image = SingleImage(ImagePdf(writer =>
        {
            var reference = writer.WriteObject(new PdfStream(D([.. ImageHeader(maskWidth, maskHeight, N("DeviceGray"), 8)]), mask));
            return writer.WriteObject(new PdfStream(
                D([.. ImageHeader(Width, Height, N("DeviceRGB"), 8), ("SMask", reference)]), RandomBytes(random, Width * Height * 3)));
        })).ToRasterImage();

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int maskX = ((2 * x) + 1) * maskWidth / (2 * Width);
                int maskY = ((2 * y) + 1) * maskHeight / (2 * Height);
                Assert.Equal(mask[(maskY * maskWidth) + maskX], image.GetPixel(x, y).A);
            }
        }
    }

    [Theory]
    [InlineData("KeepTest")]
    [InlineData("FlateDecode")] // a caller's filter may replace a built-in one
    public void Pixels_Are_Not_Shared_With_A_Callers_Filter(string filterName)
    {
        var filter = new KeepingFilter(filterName);
        byte[] samples = [1, 2, 3, 4, 5, 6];
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(
            new PdfStream(D([.. ImageHeader(3, 2, N("DeviceGray"), 8), ("Filter", N(filterName))]), samples)));
        PdfDocument document = PdfDocument.Open(pdf, new PdfOpenOptions { Filters = new PdfFilterPipeline([filter]) });

        RasterImage image = SingleImage(document).ToRasterImage();
        filter.Output!.AsSpan().Fill(99);
        Assert.Equal(samples, image.ReadOnlyData.ToArray());

        image.Data.Fill(77);
        Assert.All(filter.Output!, b => Assert.Equal(99, b));
    }

    [Fact]
    public void Pixels_Are_Not_Shared_When_A_Callers_Filter_Ends_The_Chain()
    {
        var filter = new KeepingFilter("KeepTest");
        byte[] samples = [1, 2, 3, 4];
        PdfArray chain = A(N("FlateDecode"), N("KeepTest"), N("Crypt"));
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(
            new PdfStream(D([.. ImageHeader(2, 2, N("DeviceGray"), 8), ("Filter", chain)]), TestHelpers.ZlibCompress(samples))));
        var options = new PdfOpenOptions { Filters = new PdfFilterPipeline([new FlateDecodeFilter(), filter]) };

        RasterImage image = SingleImage(PdfDocument.Open(pdf, options)).ToRasterImage();
        filter.Output!.AsSpan().Fill(99);

        Assert.Equal(samples, image.ReadOnlyData.ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("FlateDecode")]
    [InlineData("Crypt")] // an identity step that decodes nothing
    public void Pixels_Are_Not_Shared_With_The_Document(string? filterName)
    {
        byte[] samples = [10, 20, 30, 40, 50, 60];
        byte[] data = filterName == "FlateDecode" ? TestHelpers.ZlibCompress(samples) : samples;
        var entries = ImageHeader(2, 1, N("DeviceRGB"), 8);
        if (filterName is not null)
        {
            entries.Add(("Filter", N(filterName)));
        }

        PdfImageXObject xobject = SingleImage(ImagePdf(entries, data));
        RasterImage first = xobject.ToRasterImage();
        first.Data.Clear();

        Assert.Equal(data, xobject.RawData.ToArray());
        Assert.Equal(samples, xobject.ToRasterImage().ReadOnlyData.ToArray());
    }

    [Fact]
    public void Samples_That_Are_The_Pixels_Are_Not_Copied()
    {
        const int Size = 1000;
        PdfImageXObject xobject = SingleImage(ImagePdf(ImageHeader(Size, Size, N("DeviceGray"), 8), new byte[Size * Size]));
        xobject.ToRasterImage();

        long before = GC.GetAllocatedBytesForCurrentThread();
        xobject.ToRasterImage();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, Size * Size, Size * Size * 3 / 2); // one buffer, not two
    }

    [Fact]
    public void A_Cmyk_Row_Over_The_Buffer_Limit_Is_Rejected_Before_It_Is_Allocated()
    {
        // One row of 1-bit samples: 30,000 packed bytes and 180,000 bytes of RGB, but 240,000 bytes of unpacked CMYK.
        const int Width = 60_000;
        const int CmykRowBytes = Width * 4;
        PdfImageXObject xobject = SingleImage(ImagePdf(ImageHeader(Width, 1, N("DeviceCMYK"), 1), new byte[RowBytes(Width, 4, 1)]));
        RasterImage image = xobject.ToRasterImage(new ImageDecodeLimits { MaxPixelBufferBytes = CmykRowBytes });
        Assert.Equal(Width, image.Width);

        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = CmykRowBytes - 1 };
        long before = GC.GetAllocatedBytesForCurrentThread();
        var exception = Assert.Throws<ImageCodecException>(() => xobject.ToRasterImage(limits));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(exception.IsLimitExceeded);
        Assert.Contains($"CMYK row buffer of {CmykRowBytes} bytes", exception.Message, StringComparison.Ordinal);
        Assert.True(allocated < Width * 3, $"allocated {allocated} bytes"); // neither the CMYK row nor the output
    }

    [Fact]
    public void Data_After_The_Last_Row_Does_Not_Become_Part_Of_The_Image()
    {
        RasterImage image = Extract(ImageHeader(2, 2, N("DeviceGray"), 8), [1, 2, 3, 4, 5, 6, 7]);

        Assert.Equal([1, 2, 3, 4], image.ReadOnlyData.ToArray());
    }

    [Theory]
    [InlineData("DeviceGray", 1, 8)] // the samples would be used as they are
    [InlineData("DeviceRGB", 3, 4)]
    [InlineData("DeviceCMYK", 4, 8)]
    [InlineData("Indexed", 1, 8)]
    public void Cancellation_After_The_Samples_Are_Decoded_Stops_The_Conversion(string colorSpace, int components, int bpc)
    {
        // /Decode is an indirect object, first read from the file when the conversion starts: cancelling on that read
        // lands between the decoding of the samples and the first row. It lies far from everything that is read before.
        const int Size = 16;
        PdfObject space = colorSpace == "Indexed"
            ? A(N("Indexed"), N("DeviceRGB"), I(0), new PdfString([1, 2, 3], isHex: true))
            : N(colorSpace);
        double top = colorSpace == "Indexed" ? 255 : 1;
        byte[] pdf = ImagePdfBytes(writer =>
        {
            writer.WriteObject(new PdfStream(PdfDictionary.Empty, new byte[1 << 20]));
            var decode = writer.WriteObject(A([.. Enumerable.Range(0, components * 2).Select(i => new PdfReal(i % 2 * top))]));
            writer.WriteObject(new PdfStream(PdfDictionary.Empty, new byte[1 << 20]));
            return writer.WriteObject(new PdfStream(
                D([.. ImageHeader(Size, Size, space, bpc), ("Decode", decode)]), new byte[RowBytes(Size, components, bpc) * Size]));
        });

        using var cancellation = new CancellationTokenSource();
        using var input = new RangeWatchingStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        PdfImageXObject image = SingleImage(document);
        var warnings = new PdfWarnings(lenient: false, maxWarnings: 0) { CancellationToken = cancellation.Token };
        input.OnRangeRead = cancellation.Cancel;

        Assert.ThrowsAny<OperationCanceledException>(() => PdfImageExtractor.DecodeImage(image, ImageDecodeLimits.Default, warnings));
        Assert.True(cancellation.IsCancellationRequested);
    }

    private static byte[] Reference(byte[] samples, int width, int height, int components, int bpc, Func<int, int, byte> map)
    {
        byte[] mapped = new byte[width * height * components];
        for (int i = 0; i < mapped.Length; i++)
        {
            int rowSamples = width * components;
            mapped[i] = map(i % components, Sample(samples, width, components, bpc, i / rowSamples, i % rowSamples));
        }

        return ToPixels(mapped, components);
    }

    /// <summary>Gray and RGB bytes as they are; CMYK converted a pixel at a time.</summary>
    private static byte[] ToPixels(byte[] values, int components)
    {
        if (components != 4)
        {
            return values;
        }

        byte[] rgb = new byte[values.Length / 4 * 3];
        for (int i = 0; i < rgb.Length; i++)
        {
            int pixel = i / 3 * 4;
            rgb[i] = (byte)((((255 - values[pixel + (i % 3)]) * (255 - values[pixel + 3])) + 127) / 255);
        }

        return rgb;
    }

    private static int Sample(byte[] samples, int width, int components, int bpc, int row, int index)
    {
        int bit = (row * RowBytes(width, components, bpc) * 8) + (index * bpc);
        return bpc >= 8 ? samples[bit / 8] : (samples[bit / 8] >> (8 - bpc - (bit % 8))) & ((1 << bpc) - 1);
    }

    private static int RowBytes(int width, int components, int bpc) => ((width * components * bpc) + 7) / 8;

    private static byte[] RandomBytes(Random random, int count)
    {
        byte[] bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>Returns a copy of its input and holds on to it.</summary>
    private sealed class KeepingFilter(string name) : IPdfStreamFilter
    {
        public string Name => name;

        public byte[]? Output { get; private set; }

        public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context) => Output = input.ToArray();
    }

    /// <summary>Reports reads that start between 0.5 and 1.5 MiB.</summary>
    private sealed class RangeWatchingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public Action? OnRangeRead { get; set; }

        // The span overload of a derived MemoryStream calls this one.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position is >= 1 << 19 and < 3 << 19)
            {
                OnRangeRead?.Invoke();
            }

            return base.Read(buffer, offset, count);
        }
    }
}
