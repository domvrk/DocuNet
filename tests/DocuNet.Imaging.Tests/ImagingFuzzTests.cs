using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Deterministic, seed-reproducible mutation and random-input fuzzing of the decoders. Every input must
/// either decode or fail with <see cref="ImageCodecException"/>; any other exception (IndexOutOfRange,
/// NullReference, Overflow, OutOfMemory, InvalidData ...) fails the test with the seed and iteration.
/// </summary>
public sealed class ImagingFuzzTests
{
    private const int Seed = 20261212;

    // Tight limits keep mutated headers (e.g. a height of 65535) cheap to process.
    private static readonly ImageDecodeLimits FuzzLimits = new()
    {
        MaxPixelBufferBytes = 2 * 1024 * 1024,
        MaxTotalPixelBytes = 8 * 1024 * 1024,
        MaxPages = 64,
    };

    private static readonly IFormatCodec Png = new PngCodec(FuzzLimits);
    private static readonly IFormatCodec Jpeg = new JpegCodec(FuzzLimits);
    private static readonly IFormatCodec Tiff = new TiffCodec(FuzzLimits);
    private static readonly IFormatCodec Bmp = new Bmp.BmpCodec(FuzzLimits);
    private static readonly IFormatCodec Gif = new Gif.GifCodec(FuzzLimits);
    private static readonly IFormatCodec Webp = new Webp.WebpCodec(FuzzLimits);

    [Fact]
    public void Fuzz_Mutated_Png_Files()
    {
        var rng = new Random(Seed);
        byte[][] seeds =
        [
            Encode(new PngCodec(), Pattern(23, 17, PixelFormat.Rgba32)),
            Encode(new PngCodec(), Pattern(31, 9, PixelFormat.Mono1)),
            PngTestWriter.Write(13, 11, 2, 16, (x, y) => [x * 999, y * 777, 5], interlaced: true, level: System.IO.Compression.CompressionLevel.NoCompression),
            PngTestWriter.Write(9, 7, 3, 4, (x, y) => [(x + y) % 16], palette: new byte[48], transparency: [0, 1, 2], level: System.IO.Compression.CompressionLevel.NoCompression),
            PngTestWriter.Write(10, 10, 4, 8, (x, y) => [x * 20, y * 20], interlaced: true, level: System.IO.Compression.CompressionLevel.NoCompression),
        ];

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            for (int i = 0; i < 300; i++, iteration++)
            {
                byte[] mutated = Mutate(seed, rng);
                if (i % 2 == 0)
                {
                    FixPngCrcs(mutated); // get past the CRC check to reach the chunk parsers and pixel decoder
                }

                Exercise(Png, mutated, $"png #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Mutated_Jpeg_Files()
    {
        var rng = new Random(Seed + 1);
        byte[][] seeds =
        [
            Encode(new JpegCodec(), Smooth(37, 29, PixelFormat.Rgb24)),
            Encode(new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = JpegChromaSubsampling.Yuv444, RestartInterval = 3 }), Pattern(24, 16, PixelFormat.Rgb24)),
            Encode(new JpegCodec(), Smooth(17, 13, PixelFormat.Gray8)),
            File.ReadAllBytes(TestDataPath("pdfs", "05-embedded-images.pdf")) is { } pdf ? ExtractJpeg(pdf) : [],
            Encode(new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }), Smooth(37, 29, PixelFormat.Rgb24)),
            Encode(new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true, RestartInterval = 3 }), Pattern(24, 16, PixelFormat.Gray8)),
            JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(20, 17), progressive: false, extraSegments: JpegTestWriter.Adobe(0)),
            JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(20, 17), progressive: true, extraSegments: JpegTestWriter.Adobe(2)),
        ];

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            for (int i = 0; i < 400; i++, iteration++)
            {
                Exercise(Jpeg, Mutate(seed, rng), $"jpeg #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Mutated_Tiff_Files()
    {
        var rng = new Random(Seed + 2);
        var document = new Document(
        [
            DocumentPage.FromRaster(Pattern(19, 7, PixelFormat.Rgb24)),
            DocumentPage.FromRaster(Pattern(9, 9, PixelFormat.Mono1)),
            DocumentPage.FromRaster(Pattern(5, 12, PixelFormat.Rgba32)),
        ]);
        byte[][] seeds =
        [
            Encode(new TiffCodec(compression: TiffCompression.Lzw), document),
            Encode(new TiffCodec(compression: TiffCompression.PackBits), document),
            Encode(new TiffCodec(compression: TiffCompression.Deflate), document),
            Encode(new TiffCodec(compression: TiffCompression.None), document),
            Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), document),
            // CCITT Group 4, BlackIsZero, LSB-first, two strips.
            TiffTestWriter.Write(
                false,
                new TiffTestPage
                {
                    Strips =
                    [
                        Ccitt.CcittGroup4.Encode(Pattern(40, 6, PixelFormat.Mono1).ReadOnlyData[..30], 40, 6, new Ccitt.CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = true }),
                        Ccitt.CcittGroup4.Encode(Pattern(40, 6, PixelFormat.Mono1).ReadOnlyData[..30], 40, 6, new Ccitt.CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = true }),
                    ],
                }
                    .Field(256, 4, 40).Field(257, 4, 12).Field(258, 3, 1).Field(259, 3, 4).Field(262, 3, 1)
                    .Field(266, 3, 2).Field(278, 4, 6)),
            // Planar (PlanarConfiguration 2) 16-bit RGB with the horizontal predictor: one strip per sample plane.
            TiffTestWriter.Write(
                true,
                new TiffTestPage { Strips = [[1, 2, 3, 4], [5, 6, 7, 8], [9, 10, 11, 12]] }
                    .Field(256, 4, 2).Field(257, 4, 1).Field(258, 3, 16, 16, 16).Field(259, 3, 1).Field(262, 3, 2)
                    .Field(277, 3, 3).Field(284, 3, 2).Field(317, 3, 2)),
        ];

        foreach (byte[] seed in seeds)
        {
            Assert.NotEmpty(Decode(Tiff, seed).Pages); // every seed must itself be a valid file
        }

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            for (int i = 0; i < 300; i++, iteration++)
            {
                Exercise(Tiff, Mutate(seed, rng), $"tiff #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Mutated_Bmp_Files()
    {
        var rng = new Random(Seed + 4);
        byte[][] seeds =
        [
            Encode(new Bmp.BmpCodec(), Pattern(19, 7, PixelFormat.Rgb24)),
            Encode(new Bmp.BmpCodec(), Pattern(9, 9, PixelFormat.Mono1)),
            Encode(new Bmp.BmpCodec(), Pattern(5, 12, PixelFormat.Rgba32)),
            Encode(new Bmp.BmpCodec(), Pattern(11, 3, PixelFormat.Gray8)),
        ];

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            Assert.NotEmpty(Decode(Bmp, seed).Pages);
            for (int i = 0; i < 300; i++, iteration++)
            {
                Exercise(Bmp, Mutate(seed, rng), $"bmp #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Mutated_Gif_Files()
    {
        var rng = new Random(Seed + 5);
        byte[] noise = new byte[40 * 30];
        rng.NextBytes(noise);
        var animation = new GifTestWriter(12, 9, GifTestWriter.Palette4).Loop(2);
        for (int i = 0; i < 6; i++)
        {
            animation.Control(i, i % 4, transparent: 0)
                .Image(i, i % 3, 6, 5, [.. Enumerable.Range(0, 30).Select(p => (byte)((p + i) % 4))], i % 2 == 0 ? null : GifTestWriter.Palette4, interlaced: i % 3 == 0);
        }

        byte[][] seeds =
        [
            Encode(new Gif.GifCodec(), Pattern(23, 17, PixelFormat.Rgba32)),
            Encode(new Gif.GifCodec(), Pattern(31, 9, PixelFormat.Mono1)),
            new GifTestWriter(40, 30, new byte[768], "GIF87a").Image(0, 0, 40, 30, noise, minCodeSize: 8).ToArray(),
            animation.Raw(0x21, 0xFE, 4, 1, 2, 3, 4, 0).ToArray(),
        ];

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            Assert.NotEmpty(Decode(Gif, seed).Pages);
            for (int i = 0; i < 1500; i++, iteration++)
            {
                Exercise(Gif, Mutate(seed, rng), $"gif #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Mutated_Webp_Files()
    {
        var rng = new Random(Seed + 6);
        RasterImage smooth = Smooth(40, 30, PixelFormat.Rgba32);
        using var animation = new Document([DocumentPage.FromRaster(Pattern(9, 7, PixelFormat.Rgba32)), DocumentPage.FromRaster(Pattern(9, 7, PixelFormat.Rgb24))]);
        byte[][] seeds =
        [
            Encode(new Webp.WebpCodec(), Pattern(23, 17, PixelFormat.Rgba32)),
            Encode(new Webp.WebpCodec(), Pattern(31, 9, PixelFormat.Mono1)),
            Encode(new Webp.WebpCodec(), smooth),
            Encode(new Webp.WebpCodec(), animation),
            File.ReadAllBytes(TestDataPath("webp", "lossy.webp")),
            File.ReadAllBytes(TestDataPath("webp", "lossy-alpha.webp")),
            File.ReadAllBytes(TestDataPath("webp", "lossless-palette.webp")),
        ];

        int iteration = 0;
        foreach (byte[] seed in seeds)
        {
            Assert.NotEmpty(Decode(Webp, seed).Pages);
            for (int i = 0; i < 600; i++, iteration++)
            {
                Exercise(Webp, Mutate(seed, rng), $"webp #{iteration}");
            }
        }
    }

    [Fact]
    public void Fuzz_Random_Bytes_With_And_Without_Valid_Signatures()
    {
        var rng = new Random(Seed + 3);
        byte[][] prefixes =
        [
            [],
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            [0xFF, 0xD8, 0xFF],
            [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08],
            "II*\0"u8.ToArray(),
            "MM\0*"u8.ToArray(),
            "BM"u8.ToArray(),
            [.. "BM"u8, 0, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0],
            [.. "II*\0"u8, 8, 0, 0, 0],
            "GIF89a"u8.ToArray(),
            new GifTestWriter(20, 20, GifTestWriter.Palette4).Raw(0x2C, 0, 0, 0, 0, 20, 0, 20, 0, 0, 2).WithoutTrailer(),
            [.. "RIFF"u8, 0xF0, 0x01, 0, 0, .. "WEBPVP8L"u8, 0xE0, 0x01, 0, 0, 0x2F],
            [.. "RIFF"u8, 0xF0, 0x01, 0, 0, .. "WEBPVP8 "u8, 0xE0, 0x01, 0, 0],
            [.. "RIFF"u8, 0xF0, 0x01, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 0x10, 0, 0, 0, 9, 0, 0, 9, 0, 0],
        ];

        for (int i = 0; i < 1500; i++)
        {
            byte[] prefix = prefixes[i % prefixes.Length];
            byte[] data = new byte[prefix.Length + rng.Next(0, 400)];
            rng.NextBytes(data);
            prefix.CopyTo(data, 0);

            Exercise(Png, data, $"random png #{i}");
            Exercise(Jpeg, data, $"random jpeg #{i}");
            Exercise(Tiff, data, $"random tiff #{i}");
            Exercise(Bmp, data, $"random bmp #{i}");
            Exercise(Gif, data, $"random gif #{i}");
            Exercise(Webp, data, $"random webp #{i}");
        }
    }

    private static void Exercise(IFormatCodec codec, byte[] data, string label)
    {
        DocumentInfo? info = null;
        try
        {
            using var header = new MemoryStream(data);
            info = codec.Identify(header);
        }
        catch (ImageCodecException)
        {
            // Expected outcome for corrupt headers.
        }
        catch (Exception ex)
        {
            Assert.Fail($"{label}: Identify: unexpected {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }

        try
        {
            using var input = new MemoryStream(data);
            using Document document = codec.Decode(input);
            Assert.True(info is not null, "a file that decodes was not identified");
            Assert.Equal(document.PageCount, info.PageCount);
            for (int p = 0; p < document.PageCount; p++)
            {
                RasterImage image = document.Pages[p].RenderToRaster();
                if (p == 0)
                {
                    Assert.Equal((image.Width, image.Height), (info.Width, info.Height));
                }

                Assert.True(image.Width > 0 && image.Height > 0);
                Assert.True(image.DpiX > 0 && image.DpiY > 0);
            }
        }
        catch (ImageCodecException)
        {
            // Expected outcome for corrupt input.
        }
        catch (Exception ex)
        {
            Assert.Fail($"{label}: unexpected {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }
    }

    private static byte[] Mutate(byte[] source, Random rng)
    {
        byte[] data = (byte[])source.Clone();
        int mutations = rng.Next(1, 6);
        for (int m = 0; m < mutations && data.Length > 0; m++)
        {
            int pos = rng.Next(data.Length);
            switch (rng.Next(7))
            {
                case 0:
                    data[pos] ^= (byte)(1 << rng.Next(8));
                    break;
                case 1:
                    data[pos] = (byte)rng.Next(256);
                    break;
                case 2:
                    data[pos] = rng.Next(4) switch { 0 => 0x00, 1 => 0xFF, 2 => 0x7F, _ => 0x80 };
                    break;
                case 3:
                    data = data[..Math.Max(1, pos)]; // truncate
                    break;
                case 4:
                    // Duplicate a slice in place.
                    int length = Math.Min(rng.Next(1, 32), data.Length - pos);
                    data = [.. data[..pos], .. data.AsSpan(pos, length), .. data[pos..]];
                    break;
                case 5:
                    // Overwrite a 16/32-bit field with an extreme value.
                    for (int k = 0; k < 4 && pos + k < data.Length; k++)
                    {
                        data[pos + k] = rng.Next(2) == 0 ? (byte)0xFF : (byte)0x00;
                    }

                    break;
                default:
                    // Delete a slice.
                    int count = Math.Min(rng.Next(1, 16), data.Length - pos);
                    data = [.. data[..pos], .. data[(pos + count)..]];
                    break;
            }
        }

        return data;
    }

    /// <summary>
    /// Returns the <c>/DCTDecode</c> stream of the fixture by locating its JPEG markers directly, so the imaging tests
    /// do not depend on the PDF library (the fixture stores the JPEG unfiltered, from SOI to EOI).
    /// </summary>
    private static byte[] ExtractJpeg(byte[] pdf)
    {
        int start = pdf.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
        Assert.True(start >= 0, "the fixture holds no JPEG");
        int end = start + pdf.AsSpan(start).IndexOf("endstream"u8);
        end = start + pdf.AsSpan(start, end - start).LastIndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) + 2;
        return pdf[start..end];
    }
}
