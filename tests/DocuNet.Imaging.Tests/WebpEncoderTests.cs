#pragma warning disable S6966 // these tests compare the synchronous methods with the asynchronous ones
using System.Security.Cryptography;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Webp;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>That the files the WebP encoder writes stay the same, however many cores and callers there are.</summary>
public sealed class WebpEncoderTests
{
    private static readonly WebpCodec Codec = new();

    /// <summary>The hashes are those of the first version of the encoder, which later ones reproduce byte for byte.</summary>
    [Theory]
    [InlineData("photo", 1, 1, "F5A56330D489CAEC")]
    [InlineData("photo", 3, 1, "C1E2B5F5D926E204")]
    [InlineData("photo", 1, 50, "9ED41061572EC76E")]
    [InlineData("photo", 333, 211, "30D41FC4510E5930")]
    [InlineData("noise", 97, 64, "F66E6B168723D508")]
    [InlineData("flat", 700, 90, "0CE0F303D5E0D353")]
    [InlineData("two colors", 131, 40, "2C95CD83B821237D")]
    [InlineData("sixteen colors", 130, 41, "65D8CBEC2D8878E1")]
    [InlineData("256 colors", 129, 77, "B761C9299A14CEB7")]
    [InlineData("257 colors", 129, 77, "1EB0742589EDC5BA")]
    [InlineData("1000 colors", 180, 150, "811848035868BA35")]
    [InlineData("tiles", 400, 200, "3E31A2AB7936B44E")]
    [InlineData("copies", 256, 300, "6D20D69D76ABCEBE")]
    public void The_Encoded_Bytes_Do_Not_Change(string kind, int width, int height, string expected)
    {
        Assert.Equal(expected, Hash(Encode(Codec, Picture(kind, width, height, seed: 1))));
    }

    [Fact]
    public void The_Encoded_Bytes_Of_An_Animation_Do_Not_Change()
    {
        using var document = new Document(MixedPages(12, i => i == 5));
        Assert.Equal("0C742AD66942568C", Hash(Encode(Codec, document)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Animations on several cores

    [Fact]
    public void Pages_In_Memory_Encode_Like_Pages_Rendered_One_By_One()
    {
        // Pages in memory are encoded on several cores, rendered ones in sequence.
        byte[] Encoded(Predicate<int> rendered)
        {
            using var document = new Document(MixedPages(40, rendered));
            return Encode(Codec, document);
        }

        byte[] expected = Encoded(_ => true);
        Assert.Equal(expected, Encoded(_ => false));
        Assert.Equal(expected, Encoded(i => i is 0 or 5 or 6 or 30));
        Assert.Equal(expected, Encoded(i => i is not (0 or 39)));
    }

    [Fact]
    public void Lazy_Pages_Are_Rendered_In_Order_And_Again_Only_For_A_Larger_Canvas()
    {
        var rendered = new List<int>();
        DocumentPage Lazy(int i, int size) => DocumentPage.FromVector(size, size, _ =>
        {
            rendered.Add(i);
            return Picture("photo", size, size, i);
        });
        DocumentPage InMemory(int i, int size) => DocumentPage.FromRaster(Picture("photo", size, size, i));

        using (var document = new Document([Lazy(0, 30), InMemory(1, 40), Lazy(2, 35), InMemory(3, 40), Lazy(4, 40)]))
        {
            Encode(Codec, document);
        }

        Assert.Equal([0, 2, 4], rendered);

        rendered.Clear();
        using (var document = new Document([Lazy(0, 30), InMemory(1, 40), Lazy(2, 60), Lazy(3, 20)]))
        {
            using Document decoded = Decode(Codec, Encode(Codec, document));
            Assert.All(decoded.Pages, page => Assert.Equal((60, 60), (page.RenderToRaster().Width, page.RenderToRaster().Height)));
        }

        Assert.Equal([0, 2, 3, 0], rendered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_Metadata_Comes_From_The_First_Page(bool lazy)
    {
        byte[] xmp = [1, 2, 3];
        RasterImage first = Picture("photo", 90, 90, 1).WithXmpProfile(xmp);
        RasterImage second = Picture("photo", 90, 90, 2).WithXmpProfile([9]);
        using var document = new Document(
        [
            lazy ? DocumentPage.FromVector(90, 90, _ => first) : DocumentPage.FromRaster(first), .. Enumerable.Repeat(DocumentPage.FromRaster(second), 20),
        ]);

        using Document decoded = Decode(Codec, Encode(Codec, document));

        Assert.Equal(xmp, decoded[0].RenderToRaster().XmpProfile.ToArray());
    }

    [Fact]
    public async Task Documents_Encoded_At_The_Same_Time_Do_Not_Disturb_Each_Other()
    {
        using var document = new Document(MixedPages(20, _ => false));
        byte[] expected = Encode(Codec, document);

        byte[][] results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => Encode(Codec, document))));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public async Task Cancellation_Stops_All_Frames_And_Nothing_Is_Written()
    {
        // Far more work than can be done before the token is cancelled.
        RasterImage image = Picture("photo", 500, 500, seed: 3);
        using var document = new Document(Enumerable.Range(0, 400).Select(_ => DocumentPage.FromRaster(image)));
        using var cancellation = new CancellationTokenSource();
        using var output = new MemoryStream();
        Task encoding = Task.Run(async () => await Codec.EncodeAsync(document, output, null, cancellation.Token));

        await Task.Delay(20);
        await cancellation.CancelAsync();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encoding);

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(0, output.Length);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Parts of the encoder

    [Fact]
    public void Encoding_Allocates_Few_Times_The_Size_Of_The_Pixels()
    {
        RasterImage image = Picture("photo", 600, 500, seed: 4);
        Encode(Codec, image);
        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[] encoded = Encode(Codec, image);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // 4 bytes per pixel each for the pixels and the match search, then the matches and the buffers for the file.
        Assert.InRange(allocated - (8L * encoded.Length), 0, 600 * 500 * 18);
    }

    [Fact]
    public void The_Bit_Writer_Writes_Any_Number_Of_Bits()
    {
        var rng = new Random(6);
        var writer = new Vp8LBitWriter(0);
        var bits = new List<bool>();
        for (int n = 0; n < 5_000; n++)
        {
            uint value = (uint)rng.NextInt64(1L << 32);
            int count = rng.Next(33);
            writer.WriteBits(value, count); // the bits above count are ignored
            bits.AddRange(Enumerable.Range(0, count).Select(i => ((value >> i) & 1) != 0));
        }

        byte[] written = writer.ToArray();

        Assert.Equal((bits.Count + 7) / 8, written.Length);
        Assert.Equal(bits, Enumerable.Range(0, bits.Count).Select(i => ((written[i / 8] >> (i % 8)) & 1) != 0));
        Assert.Equal(0, written[^1] >> (((bits.Count - 1) % 8) + 1));
    }

    [Fact]
    public void Pairs_Of_Pixels_Are_Predicted_Like_The_Decoder_Does()
    {
        var rng = new Random(7);
        uint RandomPixel() => rng.Next(3) switch
        {
            0 => (uint)rng.NextInt64(1L << 32),
            1 => (uint)rng.Next(256) * 0x01010101u,
            _ => BitConverter.ToUInt32([.. Enumerable.Range(0, 4).Select(_ => (byte)(rng.Next(2) == 0 ? rng.Next(3) : 253 + rng.Next(3)))]), // near the limits
        };
        for (int n = 0; n < 20_000; n++)
        {
            uint[] p = [.. Enumerable.Range(0, 8).Select(_ => RandomPixel())];
            for (int mode = 0; mode < 14; mode++)
            {
                ulong expected = Vp8LDecoder.Predict(mode, p[0], p[1], p[2], p[3]) | ((ulong)Vp8LDecoder.Predict(mode, p[4], p[5], p[6], p[7]) << 32);
                ulong actual = Vp8LPredictorTransform.Predict(mode, Pair(0), Pair(1), Pair(2), Pair(3));
                Assert.True(expected == actual, $"mode {mode}: {string.Join(' ', p.Select(x => x.ToString("X8")))}");
            }

            ulong Pair(int i) => p[i] | ((ulong)p[i + 4] << 32);
        }
    }

    [Fact]
    public void Transforms_Give_The_Same_Result_Whatever_The_Width()
    {
        // Widths that leave 0 to 3 pixels of a tile for the code after the vectors, and tiles that are all vectors or have none.
        var rng = new Random(8);
        for (int width = 1; width <= 52; width++)
        {
            int height = rng.Next(1, 40);
            uint[] pixels = Argb(Picture(width % 3 == 0 ? "noise" : "photo", width, height, seed: width));
            byte[] modes = Vp8LPredictorTransform.ChooseModes(pixels, width, height, CancellationToken.None);
            Assert.Equal(ReferenceModes(pixels, width, height), modes);

            for (int run = 0; run < 3; run++)
            {
                uint[] residuals = (uint[])pixels.Clone();
                Vp8LPredictorTransform.ApplyModes(residuals, width, height, modes, CancellationToken.None);
                Assert.Equal(ReferenceResiduals(pixels, width, height, modes), residuals);
                modes = [.. modes.Select(_ => (byte)rng.Next(14))];
            }
        }
    }

    [Fact]
    public void Green_Is_Subtracted_From_Red_And_Blue()
    {
        uint[] pixels = Argb(Picture("noise", 60, 60, seed: 9));
        uint[] expected = [.. pixels.Select(p => (p & 0xFF00FF00) | ((((p >> 16) - (p >> 8)) & 0xFF) << 16) | ((p - (p >> 8)) & 0xFF))];
        Vp8LPredictorTransform.SubtractGreen(pixels);
        Assert.Equal(expected, pixels);
    }

    /// <summary>The first cheapest predictor of each tile, but 11 rather than another one that is as cheap.</summary>
    private static byte[] ReferenceModes(uint[] p, int width, int height)
    {
        int tilesX = (width + 15) / 16;
        int tilesY = (height + 15) / 16;
        var costs = new int[tilesX * tilesY, 14];
        for (int i = width; i < p.Length; i++)
        {
            for (int mode = 0; mode < 14 && i % width > 0; mode++)
            {
                uint residual = Vp8LDecoder.SubPixels(p[i], Vp8LDecoder.Predict(mode, p[i - 1], p[i - width], p[i - width + 1], p[i - width - 1]));
                costs[(i / width / 16 * tilesX) + (i % width / 16), mode] += BitConverter.GetBytes(residual).Sum(b => Math.Abs((int)(sbyte)b));
            }
        }

        return [.. Enumerable.Range(0, tilesX * tilesY).Select(tile => (byte)Enumerable.Range(0, 14).OrderBy(mode => costs[tile, mode]).ThenBy(mode => mode == 11 ? -1 : mode).First())];
    }

    private static uint[] ReferenceResiduals(uint[] p, int width, int height, byte[] modes)
    {
        int tilesX = (width + 15) / 16;
        Assert.Equal(width * height, p.Length);
        return [.. p.Select((pixel, i) => Vp8LDecoder.SubPixels(pixel, (i % width, i / width) switch
        {
            (0, 0) => 0xFF000000,
            (_, 0) => p[i - 1],
            (0, _) => p[i - width],
            var (x, y) => Vp8LDecoder.Predict(modes[(y / 16 * tilesX) + (x / 16)], p[i - 1], p[i - width], p[i - width + 1], p[i - width - 1]),
        }))];
    }

    // ---------------------------------------------------------------------------------------------------------
    // Helpers

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16];

    private static uint[] Argb(RasterImage image)
    {
        var argb = new uint[image.Width * image.Height];
        for (int i = 0; i < argb.Length; i++)
        {
            RgbaColor color = image.GetPixel(i % image.Width, i / image.Width);
            argb[i] = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        }

        return argb;
    }

    /// <summary>Pages of different sizes, formats and timings, each in memory or rendered when it is needed.</summary>
    private static IEnumerable<DocumentPage> MixedPages(int count, Predicate<int> rendered)
    {
        string[] kinds = ["photo", "256 colors", "noise", "flat", "copies"];
        for (int i = 0; i < count; i++)
        {
            RasterImage image = Picture(kinds[i % kinds.Length], 70 + (i % 4 * 10), 120 - (i % 3 * 10), i);
            image = (i % 6) switch
            {
                1 => image.ConvertTo(PixelFormat.Bgr24),
                4 => image.ConvertTo(PixelFormat.GrayAlpha16),
                _ => image,
            };
            AnimationFrameMetadata? timing = i % 3 == 0 ? null : new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(i * 7), DisposalMethod = (FrameDisposalMethod)(i % 4) };
            yield return rendered(i)
                ? DocumentPage.FromVector(72, 72, _ => image).WithFrameMetadata(timing)
                : DocumentPage.FromRaster(image, timing);
        }
    }

    /// <summary>A test image made with integer arithmetic only, so that it is the same everywhere.</summary>
    private static RasterImage Picture(string kind, int width, int height, int seed)
    {
        var rng = new Random(seed);
        uint[] palette = [.. Enumerable.Range(0, 1000).Select(i => (uint)(rng.Next(1 << 14) << 10) | (uint)i | 0xFF000000)]; // all different
        uint[] tile = [.. Enumerable.Range(0, 23 * 5).Select(_ => (uint)rng.NextInt64(1L << 32))];
        var pixels = new uint[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % width;
            int y = i / width;
            int noise = rng.Next(5);
            pixels[i] = kind switch
            {
                "photo" => (uint)((((x * 200 / width) + noise) << 16) | (((y * 200 / height) + noise) << 8) | ((((x + y) / 3) + rng.Next(3)) & 0xFF)) | ((y % 50) < 30 ? 0xFF000000 : (uint)(x & 0xFF) << 24),
                "noise" => (uint)rng.NextInt64(1L << 32),
                "flat" => 0xFF336699,
                "two colors" => palette[rng.Next(4) == 0 ? 1 : 0],
                "sixteen colors" => palette[i < 16 ? i : rng.Next(16)],
                "256 colors" => palette[i < 256 ? i : ((i / 9) + noise) % 256],
                "257 colors" => palette[i < 257 ? i : ((i / 9) + noise) % 257],
                "1000 colors" => palette[((i / 50) + rng.Next(40)) % 1000],
                "tiles" => tile[(y % 5 * 23) + (x % 23)],
                "copies" => i > 5000 && rng.Next(900) > 0 ? pixels[i - 5000 + (i / 9000)] : (uint)rng.NextInt64(1L << 32),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
        }

        var image = new RasterImage(width, height, PixelFormat.Rgba32);
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            image.SetPixel(i % width, i / width, new RgbaColor((byte)(p >> 16), (byte)(p >> 8), (byte)p, (byte)(p >> 24)));
        }

        return image;
    }
}
