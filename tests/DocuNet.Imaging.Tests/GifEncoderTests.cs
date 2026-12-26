#pragma warning disable S6966 // these tests compare the synchronous methods with the asynchronous ones
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Internal;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Encoding to GIF: exact and reduced palettes, transparency, animations and round trips.</summary>
public sealed class GifEncoderTests
{
    private static readonly GifCodec Codec = new();

    // ---------------------------------------------------------------------------------------------------------
    // Palettes

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(17, true)]
    [InlineData(255, false)]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void Images_That_Fit_The_Palette_Are_Lossless(int colors, bool transparency)
    {
        RasterImage image = Colors(120, 90, colors, transparency);
        AssertSameImage(image, DecodeSingle(Codec, Encode(Codec, image)));
        AssertSameImage(image, DecodeSingle(Codec, Encode(new GifCodec(encoderOptions: new GifEncoderOptions { Dither = DitherMode.None }), image)));
    }

    [Theory]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void Gray_And_Bilevel_Images_Are_Lossless(PixelFormat format)
    {
        RasterImage image = Pattern(61, 43, format);
        AssertSameImage(image.ConvertTo(PixelFormat.Rgba32), DecodeSingle(Codec, Encode(Codec, image)));
    }

    [Fact]
    public void Long_Runs_And_Noise_Survive_The_Lzw_Encoder()
    {
        // A single run much longer than the table holds, and noise that fills the table many times.
        foreach (int noise in new[] { 0, 2, 4, 200 })
        {
            var image = new RasterImage(600, 400, PixelFormat.Gray8);
            if (noise > 0)
            {
                var rng = new Random(noise);
                for (int i = 0; i < image.Data.Length; i++)
                {
                    image.Data[i] = (byte)rng.Next(noise);
                }
            }

            AssertPixelDataEqual(image.ConvertTo(PixelFormat.Rgba32), DecodeSingle(Codec, Encode(Codec, image)));
        }
    }

    [Theory]
    [InlineData(DitherMode.None, 6)]
    [InlineData(DitherMode.FloydSteinberg, 8)]
    [InlineData(DitherMode.Atkinson, 8)]
    [InlineData(DitherMode.JarvisJudiceNinke, 8)]
    [InlineData(DitherMode.Stucki, 8)]
    [InlineData(DitherMode.Bayer4x4, 12)]
    [InlineData(DitherMode.Bayer8x8, 12)]
    public void More_Colors_Are_Reduced_With_A_Small_Error(DitherMode dither, double tolerance)
    {
        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither });
        RasterImage source = Smooth(160, 120, PixelFormat.Rgb24);

        byte[] gif = Encode(codec, source);
        RasterImage decoded = DecodeSingle(codec, gif);

        Assert.InRange(CountColors(decoded), 200, 256);
        Assert.InRange(MeanAbsoluteError(source, decoded), 0.01, tolerance);
        Assert.Equal(gif, Encode(codec, source)); // deterministic
    }

    [Fact]
    public void Dithering_Keeps_The_Average_Color_Of_Flat_Areas()
    {
        // Enough colors to force a reduction, so coarse that the gray area in the middle is not in the palette.
        RasterImage source = Pattern(256, 256, PixelFormat.Rgb24);
        for (int y = 64; y < 192; y++)
        {
            for (int x = 64; x < 192; x++)
            {
                source.SetPixel(x, y, new RgbaColor((byte)(100 + (x / 16)), (byte)(100 + (y / 16)), 103));
            }
        }

        double ErrorOfAverage(DitherMode dither)
        {
            var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither });
            RasterImage decoded = DecodeSingle(codec, Encode(codec, source));
            double error = 0;
            for (int channel = 0; channel < 3; channel++)
            {
                error += Math.Abs(Average(source, channel) - Average(decoded, channel));
            }

            return error;
        }

        Assert.InRange(ErrorOfAverage(DitherMode.FloydSteinberg), 0, 1.5);
        Assert.True(ErrorOfAverage(DitherMode.FloydSteinberg) <= ErrorOfAverage(DitherMode.None) + 0.5);
        foreach (DitherMode mode in new[] { DitherMode.JarvisJudiceNinke, DitherMode.Stucki }) // error-conserving diffusion
        {
            Assert.True(ErrorOfAverage(mode) <= ErrorOfAverage(DitherMode.None) + 0.5, $"{mode}");
        }
    }

    [Fact]
    public void Close_Colors_Are_Not_Merged_When_They_Barely_Exceed_The_Palette()
    {
        // 300 colors within a narrow range: almost all of them get an entry of their own.
        var source = new RasterImage(300, 1, PixelFormat.Rgb24);
        for (int x = 0; x < 300; x++)
        {
            source.SetPixel(x, 0, new RgbaColor((byte)(100 + (x % 20)), (byte)(100 + (x / 20)), 50));
        }

        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = DitherMode.None });
        RasterImage decoded = DecodeSingle(codec, Encode(codec, source));
        Assert.Equal(256, CountColors(decoded));
        Assert.InRange(MeanAbsoluteError(source, decoded), 0, 0.25);
    }

    [Theory]
    [InlineData(DitherMode.None)]
    [InlineData(DitherMode.FloydSteinberg)]
    [InlineData(DitherMode.Atkinson)]
    [InlineData(DitherMode.JarvisJudiceNinke)]
    [InlineData(DitherMode.Stucki)]
    [InlineData(DitherMode.Bayer4x4)]
    [InlineData(DitherMode.Bayer8x8)]
    public void Transparency_Is_Binary_With_A_Reduced_Palette_Too(DitherMode dither)
    {
        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither });
        RasterImage source = Pattern(90, 70, PixelFormat.Rgba32); // every alpha value
        Assert.True(CountColors(source) > 256);

        RasterImage decoded = DecodeSingle(codec, Encode(codec, source));

        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                RgbaColor pixel = decoded.GetPixel(x, y);
                Assert.Equal(source.GetPixel(x, y).A < 128 ? 0 : 255, pixel.A);
                if (pixel.A == 0)
                {
                    Assert.Equal(RgbaColor.Transparent, pixel);
                }
            }
        }
    }

    [Fact]
    public void A_Fully_Transparent_Image_Round_Trips()
    {
        var image = new RasterImage(5, 4, PixelFormat.Rgba32);
        AssertSameImage(image, DecodeSingle(Codec, Encode(Codec, image)));
    }

    /// <summary>The hashes are those of the first version of the encoder, which later ones reproduce byte for byte.</summary>
    [Theory]
    [InlineData(DitherMode.None, "DA1993BBF1D51585")]
    [InlineData(DitherMode.FloydSteinberg, "6883BC0955AEADED")]
    [InlineData(DitherMode.Atkinson, "AE6B284FF61F140F")]
    [InlineData(DitherMode.JarvisJudiceNinke, "6014FA9BC845ABB5")]
    [InlineData(DitherMode.Stucki, "1626A78593C4013A")]
    [InlineData(DitherMode.Bayer4x4, "D845761281D71E42")]
    [InlineData(DitherMode.Bayer8x8, "D845761281D71E42")]
    public void The_Encoded_Bytes_Do_Not_Change(DitherMode dither, string expected)
    {
        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither });
        Assert.Equal(expected, Hash(Encode(codec, ManyColors(150, 110, seed: 1))));
    }

    /// <summary>Flat areas, some of whose colors are in the palette, between noise that spreads errors into them.</summary>
    [Theory]
    [InlineData(DitherMode.None, "9E1E978CAE63CC9C")]
    [InlineData(DitherMode.FloydSteinberg, "86CA47C9D2AA6152")]
    [InlineData(DitherMode.Atkinson, "C7CC5291F7687149")]
    [InlineData(DitherMode.JarvisJudiceNinke, "036BB31E145F3300")]
    [InlineData(DitherMode.Stucki, "3AF87EF10BF9674A")]
    [InlineData(DitherMode.Bayer4x4, "FBF4A605FB9A7C6A")]
    [InlineData(DitherMode.Bayer8x8, "54225510EE8D5B90")]
    public void The_Encoded_Bytes_Of_Flat_Areas_Next_To_Noise_Do_Not_Change(DitherMode dither, string expected)
    {
        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither });
        Assert.Equal(expected, Hash(Encode(codec, FlatAreasAndNoise())));
    }

    /// <summary>Up to 32,768 colors are counted one by one; with more, similar ones are counted together.</summary>
    [Theory]
    [InlineData(32_767, 1, "8B17364F5564C931")]
    [InlineData(32_768, 1, "265C1E591500E7F6")]
    [InlineData(32_769, 1, "DA6DA71ED636C84A")]
    [InlineData(32_767, 299, "BB2D1D1AD36CFF46")]
    [InlineData(32_768, 299, "2A4F7FFE00DCF24F")]
    [InlineData(32_769, 299, "2428F57D844458B2")]
    [InlineData(90_000, 1, "C58D23D04938E988")]
    [InlineData(90_000, 3, "786BC00AC3A218A2")]
    [InlineData(90_000, 299, "F74E3E83D3D320FB")]
    [InlineData(65_792, 771, "7E05BB8F095DA970")] // 32,768 groups with 7 bits per channel
    [InlineData(65_793, 771, "142070E09E20D06B")]
    [InlineData(45_495, 515, "6223895C6034495C")] // 32,768 groups with 6 bits
    [InlineData(45_496, 515, "640739F89CA29F94")]
    public void The_Encoded_Bytes_Do_Not_Change_Around_The_Limit_For_Counted_Colors(int colors, int step, string expected)
    {
        var image = new RasterImage(300, 300, PixelFormat.Rgb24);
        for (int i = 0; i < 90_000; i++)
        {
            int color = i % colors * step;
            image.SetPixel(i % 300, i / 300, new RgbaColor((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        }

        var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = DitherMode.None });
        Assert.Equal(expected, Hash(Encode(codec, image)));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Bgr24)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Mono1)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Rgba64)]
    [InlineData(PixelFormat.Gray16)]
    public void Every_Format_Encodes_Like_The_Same_Image_In_Rgba(PixelFormat format)
    {
        RasterImage image = ManyColors(77, 41, seed: 2).ConvertTo(format);
        Assert.Equal(Encode(Codec, image.ConvertTo(PixelFormat.Rgba32)), Encode(Codec, image));
    }

    [Theory]
    [InlineData(1, 0, 256)]
    [InlineData(2, 0, 256)]
    [InlineData(3, 0, 256)]
    [InlineData(5, 0, 256)]
    [InlineData(255, 0, 256)]
    [InlineData(256, 0, 256)]
    [InlineData(200, 0, 8)] // few levels: duplicate colors and many equal distances
    [InlineData(256, 253, 3)]
    [InlineData(256, 120, 7)] // all in one cell: too many candidates for a list
    [InlineData(70, 125, 6)] // across the border of two cells
    public void The_Nearest_Color_Is_Found_And_Ties_Are_Broken_By_Green(int count, int lowest, int levels)
    {
        var rng = new Random(count + levels);
        int RandomColor(int from, int range) =>
            ((from + rng.Next(range)) << 16) | ((from + rng.Next(range)) << 8) | (from + rng.Next(range));
        var search = new GifPalettizer.NearestColorSearch([.. Enumerable.Range(0, count).Select(_ => RandomColor(lowest, levels))]);

        // Colors close to the palette and far from it, each asked for twice, and more of them than are remembered.
        for (int n = 0; n < 12_000; n++)
        {
            int color = n switch { 0 => 0, 1 => 0xFFFFFF, _ => n % 2 == 0 ? RandomColor(lowest, levels) : RandomColor(0, 256) };
            int green = (color >> 8) & 0xFF;
            int least = int.MaxValue;
            int expected = -1;
            for (int i = 0; i < count; i++)
            {
                // Of equally close colors, the first one with at least as much green, else the last one.
                int distance = Distance(search[i], color);
                if (distance < least || (distance == least && ((search[expected] >> 8) & 0xFF) < green))
                {
                    (least, expected) = (distance, i);
                }
            }

            Assert.Equal((expected, expected), (search.Find(color), search.Find(color)));
        }

        static int Distance(int a, int b)
        {
            int red = (a >> 16) - (b >> 16);
            int green = ((a >> 8) & 0xFF) - ((b >> 8) & 0xFF);
            int blue = (a & 0xFF) - (b & 0xFF);
            return (red * red) + (green * green) + (blue * blue);
        }
    }

    [Fact]
    public void A_Color_That_Is_Only_Closest_In_The_Corner_Of_A_Cell_Is_Found()
    {
        // The corner (15, 15, 15) is equally far from both; the second one wins because it has at least as much green.
        var search = new GifPalettizer.NearestColorSearch([0x000000, 0x1E1E1E]);
        Assert.Equal((1, 0), (search.Find(0x0F0F0F), search.Find(0x0F0F0E)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    public void Palette_Colors_Near_A_Cell_Are_Measured_The_Same_With_And_Without_Vectors(int count)
    {
        var rng = new Random(count);
        var search = new GifPalettizer.NearestColorSearch([.. Enumerable.Range(0, count).Select(_ => rng.Next(1 << 24))]);
        for (int cell = 0; cell < 4096; cell++)
        {
            (int red, int green, int blue) = ((cell >> 8) * 16, ((cell >> 4) & 15) * 16, (cell & 15) * 16);
            int[] nearest = new int[256];
            int[] nearestWithout = new int[256];
            Assert.Equal(search.MeasureCellWithoutVectors(red, green, blue, nearestWithout), search.MeasureCell(red, green, blue, nearest));
            Assert.Equal(nearestWithout[..count], nearest[..count]);
        }
    }

    [Theory]
    [InlineData(16)] // the divisors of the error diffusion kernels
    [InlineData(8)]
    [InlineData(48)]
    [InlineData(42)]
    public void Accumulated_Errors_Are_Divided_Exactly(int divisor)
    {
        var rounding = new GifPalettizer.RoundedDivision(divisor);
        for (int error = 0; error <= 255 * divisor; error++)
        {
            Assert.Equal(
                Vector128.Create(Expected(error), Expected(-error), Expected(error / 2), 0),
                rounding.Divide(Vector128.Create(error, -error, error / 2, 0)));
            Assert.Equal((Expected(error), Expected(-error)), (rounding.Divide(error), rounding.Divide(-error)));
        }

        int Expected(int error) => (int)Math.Floor((error + (divisor / 2)) / (double)divisor);
    }

    [Theory]
    [InlineData(1, 40)]
    [InlineData(2, 40)]
    [InlineData(200, 3)] // many exact colors and runs
    [InlineData(200, 256)]
    public void Errors_Spread_The_Same_With_And_Without_Vectors(int width, int levels)
    {
        // The kernel of Jarvis, Judice and Ninke, which reaches farthest.
        (int Dx, int Dy)[] offsets = [(1, 0), (2, 0), (-2, 1), (-1, 1), (0, 1), (1, 1), (2, 1), (-2, 2), (-1, 2), (0, 2), (1, 2), (2, 2)];
        int[] weights = [7, 5, 3, 5, 7, 5, 3, 1, 3, 5, 3, 1];
        int rowLength = width + 4;
        int[] targets = [.. offsets.Select(o => (o.Dy * rowLength) + o.Dx + 2)];
        var rng = new Random(levels);
        int RandomColor() => (rng.Next(levels) << 16) | (rng.Next(levels) << 8) | rng.Next(levels);
        int[] keys = new int[width];
        for (int x = 0; x < width; x++)
        {
            keys[x] = rng.Next(8) switch { 0 => -1, < 4 when x > 0 => keys[x - 1], _ => RandomColor() }; // -1: transparent
        }

        Vector128<int>[] errors = [.. Enumerable.Range(0, 3 * rowLength).Select(_ => rng.Next(4) == 0
            ? Vector128.Create(rng.Next(-2000, 2000), rng.Next(-2000, 2000), rng.Next(-2000, 2000), 0)
            : Vector128<int>.Zero)];
        Vector128<int>[] errorsWithout = [.. errors];
        byte[] row = new byte[width];
        byte[] rowWithout = new byte[width];
        var search = new GifPalettizer.NearestColorSearch([.. keys.Where(k => k >= 0).Append(0x010203).Take(60)]);
        var rounding = new GifPalettizer.RoundedDivision(48);

        GifPalettizer.DiffuseRow(keys, row, search, 255, errors, 2, targets, weights, rounding);
        GifPalettizer.DiffuseRowWithoutVectors(keys, rowWithout, search, 255, errorsWithout, 2, targets, weights, rounding);

        Assert.Equal(rowWithout, row);
        Assert.Equal(errorsWithout[rowLength..], errors[rowLength..]); // those of the row itself are not needed any more
    }

    // ---------------------------------------------------------------------------------------------------------
    // Animations

    [Fact]
    public void Pages_In_Memory_Encode_Like_Pages_Rendered_One_By_One()
    {
        var rng = new Random(5);
        RasterImage[] images = [.. Enumerable.Range(0, 50).Select(i => (i % 4) switch
        {
            0 => Colors(100 + rng.Next(60), 100 + rng.Next(60), 1 + rng.Next(256), transparency: i % 8 == 0, seed: i),
            1 => Pattern(120, 130, PixelFormat.Mono1),
            _ => ManyColors(100 + rng.Next(60), 100 + rng.Next(60), seed: i),
        })];
        var metadata = images.Select((_, i) => i % 3 == 0 ? null : new AnimationFrameMetadata
        {
            Delay = TimeSpan.FromMilliseconds(rng.Next(500)),
            DisposalMethod = (FrameDisposalMethod)rng.Next(4),
        }).ToArray();
        var rendered = new List<int>();
        DocumentPage InMemory(int i) => DocumentPage.FromRaster(images[i], metadata[i]);
        DocumentPage Rendered(int i) => DocumentPage.FromVector(72, 72, _ =>
        {
            rendered.Add(i);
            return images[i];
        }).WithFrameMetadata(metadata[i]);

        byte[] Encoded(Func<int, DocumentPage> page)
        {
            using var document = new Document(Enumerable.Range(0, images.Length).Select(page));
            return Encode(Codec, document);
        }

        byte[] expected = Encoded(Rendered);
        Assert.Equal(expected, Encoded(InMemory));

        rendered.Clear();
        Assert.Equal(expected, Encoded(i => i is 0 or 5 or 6 or 30 ? Rendered(i) : InMemory(i)));
        Assert.Equal([0, 5, 6, 30], rendered);
    }

    [Fact]
    public async Task Documents_Encoded_At_The_Same_Time_Do_Not_Disturb_Each_Other()
    {
        using var document = new Document(Enumerable.Range(0, 20).Select(i => DocumentPage.FromRaster(ManyColors(90, 90, seed: i))));
        byte[] expected = Encode(Codec, document);

        byte[][] results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => Encode(Codec, document))));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public async Task Cancellation_Stops_An_Animation_Halfway()
    {
        // Far more work than can be done before the token is cancelled.
        RasterImage image = ManyColors(500, 500, seed: 3);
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

    [Fact]
    public void A_Page_Too_Large_For_The_Format_Is_Reported_Among_Pages_In_Memory()
    {
        RasterImage image = ManyColors(200, 200, seed: 4);
        using var document = new Document(Enumerable.Range(0, 20).Select(i =>
            DocumentPage.FromRaster(i is 9 or 11 ? new RasterImage(65_536, 1, PixelFormat.Mono1) : image)));

        var exception = Assert.Throws<ImageCodecException>(() => Encode(Codec, document));

        Assert.StartsWith("GIF: page 9 is 65536x1 pixels", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Still_Image_Has_No_Animation_Blocks()
    {
        byte[] gif = Encode(Codec, Colors(8, 8, 4, transparency: false));
        Assert.Equal(-1, gif.AsSpan().IndexOf("NETSCAPE2.0"u8));
        Assert.Equal(-1, gif.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x21, 0xF9, 4]));
        Document decoded = Decode(Codec, gif);
        Assert.Null(decoded.Animation);
        Assert.Null(decoded.Pages[0].FrameMetadata);
        Assert.Null(Decode(Codec, Encode(Codec, Colors(8, 8, 4, transparency: true))).Pages[0].FrameMetadata);
    }

    [Fact]
    public async Task Animations_Round_Trip_With_Their_Metadata()
    {
        AnimationFrameMetadata[] metadata =
        [
            .. Enum.GetValues<FrameDisposalMethod>().Select((method, i) => new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(i * 70), DisposalMethod = method }),
        ];
        RasterImage[] images =
        [
            Colors(40, 30, 10, transparency: false, seed: 1),
            Colors(40, 30, 10, transparency: false, seed: 1), // same palette as the first: no local table
            Colors(40, 30, 256, transparency: false, seed: 3),
            Colors(40, 30, 3, transparency: false, seed: 4),
        ];
        using var document = new Document(
            images.Select((image, i) => DocumentPage.FromRaster(image, metadata[i])), DocumentFormat.Unknown, backingResource: null, new AnimationMetadata { RepeatCount = 12 });

        byte[] gif = Encode(Codec, document);
        using var asynchronous = new MemoryStream();
        await Codec.EncodeAsync(document, asynchronous);
        Assert.Equal(gif, asynchronous.ToArray());

        using Document decoded = Decode(Codec, gif);
        Assert.Equal(12, decoded.Animation?.RepeatCount);
        Assert.Equal(metadata, decoded.Pages.Select(p => p.FrameMetadata));
        for (int i = 0; i < images.Length; i++)
        {
            AssertSameImage(images[i], decoded.Pages[i].RenderToRaster());
        }

        // Re-encoding what was decoded gives the same file.
        Assert.Equal(gif, Encode(Codec, decoded));
    }

    [Fact]
    public void Composited_Animations_Survive_Re_Encoding()
    {
        // Sub-frames with holes under every sequence of disposal methods: pages decode the same after a round trip.
        var rng = new Random(5);
        for (int run = 0; run < 200; run++)
        {
            var writer = new GifTestWriter(6, 5, GifTestWriter.Palette4);
            for (int f = 0; f < 6; f++)
            {
                int left = rng.Next(6);
                int top = rng.Next(5);
                int width = rng.Next(1, 7 - left);
                int height = rng.Next(1, 6 - top);
                byte[] indices = [.. Enumerable.Range(0, width * height).Select(_ => (byte)rng.Next(4))];
                writer.Control(rng.Next(20), rng.Next(4), transparent: 0).Image(left, top, width, height, indices);
            }

            using Document original = Decode(Codec, writer.ToArray());
            using Document copy = Decode(Codec, Encode(Codec, original));
            Assert.Equal(original.PageCount, copy.PageCount);
            for (int i = 0; i < original.PageCount; i++)
            {
                AssertSameImage(original.Pages[i].RenderToRaster(), copy.Pages[i].RenderToRaster());
                Assert.Equal(original.Pages[i].FrameMetadata!.Delay, copy.Pages[i].FrameMetadata!.Delay);
            }
        }
    }

    [Fact]
    public void Pages_Without_A_Disposal_Method_Never_Shine_Through_The_Next()
    {
        // Pages of different sizes and with different holes, without any metadata.
        RasterImage[] images =
        [
            Colors(9, 7, 8, transparency: true, seed: 1), Colors(4, 6, 8, transparency: true, seed: 2), Colors(3, 8, 8, transparency: false, seed: 3),
            Colors(9, 7, 8, transparency: true, seed: 4), new(2, 2, PixelFormat.Rgba32), Colors(1, 1, 1, transparency: false),
        ];
        using Document decoded = Decode(Codec, Encode(Codec, new Document(images.Select(DocumentPage.FromRaster))));

        for (int i = 0; i < images.Length; i++)
        {
            RasterImage page = decoded.Pages[i].RenderToRaster();
            Assert.Equal((9, 8), (page.Width, page.Height)); // the widest and the highest page
            for (int y = 0; y < page.Height; y++)
            {
                for (int x = 0; x < page.Width; x++)
                {
                    RgbaColor expected = x < images[i].Width && y < images[i].Height ? images[i].GetPixel(x, y) : RgbaColor.Transparent;
                    Assert.Equal(expected, page.GetPixel(x, y));
                }
            }
        }
    }

    [Fact]
    public void A_Huge_Canvas_Of_Small_Pages_Takes_Little_Memory()
    {
        // 95 000 pixels on a logical screen of 1.95 billion, which must not be tracked pixel by pixel.
        static RasterImage Opaque(int width, int height) => new(width, height, PixelFormat.Mono1);
        var pages = new List<DocumentPage>
        {
            DocumentPage.FromRaster(Opaque(65_000, 1)), // not covered by the next page: cleared
            DocumentPage.FromRaster(Opaque(1, 30_000)), // covered by the next page: kept
            DocumentPage.FromRaster(Opaque(1, 30_000)), // the next page is transparent: cleared
            DocumentPage.FromRaster(new RasterImage(1, 30_000, PixelFormat.Rgba32)),
        };
        using var document = new Document(pages);

        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[] gif = Encode(Codec, document);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4_000_000);

        DocumentInfo info = Codec.Identify(new MemoryStream(gif));
        Assert.Equal((65_000, 30_000, 4), (info.Width, info.Height, info.PageCount));

        // Decoding would need the whole canvas; the block structure and the image data are checked on their own.
        GifFile file = HeaderReader.Run(GifFile.ReadAsync(
            HeaderReader.ForSync(new MemoryStream(gif), ImageDecodeLimits.Default, GifFile.Fmt), ImageDecodeLimits.Default, keepFrames: true));
        Assert.Equal(
            [
                FrameDisposalMethod.RestoreToBackground, FrameDisposalMethod.Unspecified,
                FrameDisposalMethod.RestoreToBackground, FrameDisposalMethod.Unspecified,
            ],
            file.Frames.Select(f => f.Metadata.DisposalMethod));
        Assert.Equal([(65_000, 1), (1, 30_000), (1, 30_000), (1, 30_000)], file.Frames.Select(f => (f.Width, f.Height)));
        foreach (GifFrame frame in file.Frames)
        {
            byte[] indices = new byte[frame.Width * frame.Height];
            GifLzw.Decode(gif, frame.DataOffset, frame.MinimumCodeSize, indices, new GifLzw.StringTable(), CancellationToken.None);
            Assert.All(indices.Distinct(), index => Assert.Equal(0, index));
        }
    }

    [Fact]
    public void A_Stated_Disposal_Method_Is_Written_As_Given()
    {
        var keep = new AnimationFrameMetadata { DisposalMethod = FrameDisposalMethod.None };
        RasterImage first = Colors(4, 4, 3, transparency: false);
        using Document decoded = Decode(Codec, Encode(Codec, new Document(
            [DocumentPage.FromRaster(first, keep), DocumentPage.FromRaster(new RasterImage(4, 4, PixelFormat.Rgba32), keep)])));

        Assert.All(decoded.Pages, p => Assert.Equal(keep, p.FrameMetadata));
        AssertSameImage(first, decoded.Pages[1].RenderToRaster()); // the transparent page lets the kept one through
    }

    [Fact]
    public void The_Repeat_Count_Comes_From_The_Options_Then_The_Document()
    {
        DocumentPage page = DocumentPage.FromRaster(Colors(2, 2, 2, transparency: false));
        int? RepeatCount(int pages, int? document, int? option) =>
            Decode(Codec, Encode(
                new GifCodec(encoderOptions: new GifEncoderOptions { RepeatCount = option }),
                new Document(
                    Enumerable.Repeat(page, pages), DocumentFormat.Unknown, backingResource: null,
                    document is { } count ? new AnimationMetadata { RepeatCount = count } : null))).Animation?.RepeatCount;

        Assert.Equal(0, RepeatCount(pages: 2, document: null, option: null));
        Assert.Equal(5, RepeatCount(pages: 2, document: 5, option: null));
        Assert.Equal(6, RepeatCount(pages: 2, document: 5, option: 6));
        Assert.Equal(0, RepeatCount(pages: 2, document: 5, option: 0));
        Assert.Equal(65535, RepeatCount(pages: 2, document: 100_000, option: null)); // the most a GIF can state
        Assert.Null(RepeatCount(pages: 1, document: null, option: null));
        Assert.Equal(5, RepeatCount(pages: 1, document: 5, option: null));
    }

    [Fact]
    public async Task An_Animation_That_Plays_Once_Still_Does_After_Re_Encoding()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        byte[] gif = new GifTestWriter(3, 2, GifTestWriter.Palette4)
            .Control(5, 1).Fill(0, 0, 3, 2, 1).Control(6, 1).Fill(0, 0, 1, 1, 2).ToArray();
        using Document decoded = Decode(Codec, gif);
        Assert.Null(decoded.Animation);

        using var rotated = new MemoryStream();
        registry.Rotate(new MemoryStream(gif), rotated, RotationAngle.Clockwise90);
        using var rotatedAsync = new MemoryStream();
        await registry.RotateAsync(new MemoryStream(gif), rotatedAsync, RotationAngle.Clockwise90);
        using Document transformed = decoded.Transform(image => image.Resize(2.0));

        foreach (byte[] result in new[] { Encode(Codec, decoded), rotated.ToArray(), rotatedAsync.ToArray(), Encode(Codec, transformed) })
        {
            Assert.False(HasLoopExtension(result));
            using Document again = Decode(Codec, result);
            Assert.Null(again.Animation);
            Assert.Equal([50, 60], again.Pages.Select(p => p.FrameMetadata!.Delay.TotalMilliseconds));
        }

        // The options still win.
        Assert.Equal(0, Decode(Codec, Encode(new GifCodec(encoderOptions: new GifEncoderOptions { RepeatCount = 0 }), decoded)).Animation?.RepeatCount);
    }

    [Fact]
    public void Play_Once_Overrides_Every_Repeat_Count()
    {
        DocumentPage page = DocumentPage.FromRaster(Colors(2, 2, 2, transparency: false));
        using var plain = new Document([page, page]);
        using var looping = new Document([page, page], DocumentFormat.Gif, backingResource: null, new AnimationMetadata { RepeatCount = 3 });
        Assert.True(HasLoopExtension(Encode(Codec, plain)));
        Assert.True(HasLoopExtension(Encode(Codec, looping)));

        foreach (int? repeatCount in new int?[] { null, 0, 7 })
        {
            var once = new GifCodec(encoderOptions: new GifEncoderOptions { PlayOnce = true, RepeatCount = repeatCount });
            foreach (Document document in new[] { plain, looping })
            {
                byte[] gif = Encode(once, document);
                Assert.False(HasLoopExtension(gif));
                using Document decoded = Decode(Codec, gif);
                Assert.Equal(2, decoded.PageCount);
                Assert.Null(decoded.Animation);
            }
        }
    }

    private static bool HasLoopExtension(byte[] gif) => gif.AsSpan().IndexOf("NETSCAPE2.0"u8) >= 0;

    [Fact]
    public void Delays_Are_Rounded_To_Hundredths_Of_A_Second()
    {
        double[] delays = [0, 1, 14.9, 15, 100, 10_000_000];
        RasterImage image = Colors(2, 2, 2, transparency: false);
        using var document = new Document(
        [
            .. delays.Select(d => DocumentPage.FromRaster(image, new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(d) })),
            DocumentPage.FromRaster(image),
        ]);

        using Document decoded = Decode(Codec, Encode(Codec, document));
        Assert.Equal([0, 10, 10, 20, 100, 655_350, 100], decoded.Pages.Select(p => p.FrameMetadata!.Delay.TotalMilliseconds));

        var slow = new GifCodec(encoderOptions: new GifEncoderOptions { DefaultFrameDelay = TimeSpan.FromSeconds(2) });
        using Document slowed = Decode(Codec, Encode(slow, document));
        Assert.Equal(TimeSpan.FromSeconds(2), slowed.Pages[^1].FrameMetadata?.Delay);
    }

    [Fact]
    public void Other_Multi_Page_Formats_Become_Animations_And_Back()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        Assert.True(registry.TryGetCodecByExtension("a.GIF", out IFormatCodec byExtension));
        Assert.IsType<GifCodec>(byExtension);

        RasterImage[] images = [Colors(20, 10, 9, transparency: false), Colors(20, 10, 200, transparency: false, seed: 2)];
        using var tiff = new MemoryStream();
        registry.Encode(new Document(images.Select(DocumentPage.FromRaster)), DocumentFormat.Tiff, tiff);
        tiff.Position = 0;
        using var gif = new MemoryStream();
        registry.Convert(tiff, gif, DocumentFormat.Gif);
        Assert.Equal(DocumentFormat.Gif, registry.DetectFormat(gif.ToArray()));

        // One PNG per frame.
        gif.Position = 0;
        var pngs = new List<MemoryStream>();
        registry.ConvertPages(gif, DocumentFormat.Png, _ => { pngs.Add(new MemoryStream()); return pngs[^1]; }, leaveOpen: true);
        Assert.Equal(2, pngs.Count);
        for (int i = 0; i < images.Length; i++)
        {
            pngs[i].Position = 0;
            using Document png = registry.Decode(pngs[i]);
            AssertSameImage(images[i], png.Pages[0].RenderToRaster());
        }
    }

    [Fact]
    public async Task Rotating_A_Gif_Keeps_Its_Timing()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        byte[] gif = new GifTestWriter(3, 2, GifTestWriter.Palette4).Loop(4)
            .Control(5, 1).Fill(0, 0, 3, 2, 1).Control(6, 2).Fill(0, 0, 1, 1, 2).ToArray();

        using var rotated = new MemoryStream();
        await registry.RotateAsync(new MemoryStream(gif), rotated, RotationAngle.Clockwise90);
        using Document document = registry.Decode(new MemoryStream(rotated.ToArray()));

        Assert.Equal(4, document.Animation?.RepeatCount);
        Assert.Equal([50, 60], document.Pages.Select(p => p.FrameMetadata!.Delay.TotalMilliseconds));
        Assert.Equal([FrameDisposalMethod.None, FrameDisposalMethod.RestoreToBackground], document.Pages.Select(p => p.FrameMetadata!.DisposalMethod));
        RasterImage last = document.Pages[1].RenderToRaster();
        Assert.Equal((2, 3), (last.Width, last.Height));
        Assert.Equal((GifTestWriter.Green, GifTestWriter.Red), (last.GetPixel(1, 0), last.GetPixel(0, 0)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Arguments, cancellation

    [Fact]
    public async Task Invalid_Arguments_Are_Rejected()
    {
        using var empty = new Document([]);
        using Document document = Document.FromRaster(Colors(2, 2, 2, transparency: false));
        Assert.Throws<ArgumentException>(() => Codec.Encode(empty, new MemoryStream()));
        await Assert.ThrowsAsync<ArgumentException>(async () => await Codec.EncodeAsync(empty, new MemoryStream()));
        Assert.Throws<ArgumentNullException>(() => Codec.Encode(null!, new MemoryStream()));
        Assert.Throws<ArgumentNullException>(() => Codec.Encode(document, null!));
        Assert.Throws<ArgumentNullException>(() => Codec.Decode(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await Codec.EncodeAsync(null!, new MemoryStream()));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await Codec.EncodeAsync(document, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await Codec.DecodeAsync(null!));

        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions { Dither = (DitherMode)9 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions { RepeatCount = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions { RepeatCount = 65536 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new GifEncoderOptions { DefaultFrameDelay = TimeSpan.FromTicks(-1) });
    }

    [Fact]
    public void Pages_Too_Large_For_The_Format_Are_Rejected_Before_Anything_Is_Written()
    {
        using var output = new MemoryStream();
        ImageCodecException wide = Assert.Throws<ImageCodecException>(
            () => Codec.Encode(Document.FromRaster(new RasterImage(65536, 1, PixelFormat.Mono1)), output));
        Assert.Throws<ImageCodecException>(() => Codec.Encode(Document.FromRaster(new RasterImage(1, 65536, PixelFormat.Mono1)), output));
        Assert.True(wide.IsLimitExceeded);
        Assert.Equal("GIF: page 0 is 65536x1 pixels, but a GIF is at most 65535 pixels wide and 65535 pixels high", wide.Message);

        // Each page fits, but the logical screen that holds both does not: within 65535 x 65535, but too many pixels.
        using var document = new Document(
            [DocumentPage.FromRaster(new RasterImage(65535, 1, PixelFormat.Mono1)), DocumentPage.FromRaster(new RasterImage(1, 65535, PixelFormat.Mono1))]);
        ImageCodecException screen = Assert.Throws<ImageCodecException>(() => Codec.Encode(document, output));
        Assert.True(screen.IsLimitExceeded);
        Assert.Equal(
            $"GIF: the logical screen that holds pages of different sizes is 65535x65535 = 4294836225 pixels, more than the {Array.MaxLength} pixels a single buffer can hold",
            screen.Message);
        Assert.DoesNotContain("at most 65535", screen.Message, StringComparison.Ordinal);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Encoding_Observes_Cancellation_Between_Pages()
    {
        using var cancellation = new CancellationTokenSource();
        int rendered = 0;
        using var document = new Document(Enumerable.Range(0, 8).Select(i => DocumentPage.FromVector(72, 72, _ =>
        {
            rendered++;
            if (i == 2)
            {
                cancellation.Cancel();
            }

            return new RasterImage(3, 3, PixelFormat.Gray8);
        })));
        using var output = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Codec.EncodeAsync(document, output, null, cancellation.Token));

        Assert.Equal((3, 0L), (rendered, output.Length));
    }

    [Fact]
    public void Each_Phase_Of_Encoding_Observes_Cancellation()
    {
        var cancelled = new CancellationToken(canceled: true);
        foreach (RasterImage image in new[] { Colors(20, 20, 5, transparency: false), Smooth(64, 64, PixelFormat.Rgb24) })
        {
            Assert.ThrowsAny<OperationCanceledException>(() => new GifPalettizer().Convert(image, DitherMode.FloydSteinberg, cancelled));
        }

        Assert.ThrowsAny<OperationCanceledException>(() => GifLzw.Encode(new byte[10], 2, new MemoryStream(), cancelled));
    }

    [Fact]
    public void Compression_Observes_Cancellation_While_It_Runs()
    {
        byte[] noise = new byte[1 << 20];
        new Random(1).NextBytes(noise);
        using var cancellation = new CancellationTokenSource();
        using var output = new CancellingStream(cancellation);

        Assert.ThrowsAny<OperationCanceledException>(() => GifLzw.Encode(noise, 8, output, cancellation.Token));

        Assert.InRange(output.Length, 1, noise.Length / 4);
    }

    /// <summary>Cancels a token when the first block is written.</summary>
    private sealed class CancellingStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            cancellation.Cancel();
            base.Write(buffer, offset, count);
        }
    }

    [Fact]
    public void Lazy_Pages_Are_Rendered_Once_At_The_Requested_Resolution()
    {
        var rendered = new List<double>();
        using var document = new Document(Enumerable.Range(0, 3).Select(_ => DocumentPage.FromVector(72, 72, dpi =>
        {
            rendered.Add(dpi);
            return new RasterImage((int)dpi, (int)dpi, PixelFormat.Gray8);
        })));

        using Document decoded = Decode(Codec, Encode(Codec, document, new EncodeOptions { RenderDpi = 24 }));

        Assert.Equal([24, 24, 24], rendered);
        Assert.Equal(24, decoded.Pages[2].RenderToRaster().Width);
    }

    /// <summary>An image with exactly the given number of opaque colors, and optionally transparent pixels.</summary>
    private static RasterImage Colors(int width, int height, int colors, bool transparency, int seed = 0)
    {
        var rng = new Random(seed);
        RgbaColor[] palette = [.. Enumerable.Range(0, colors).Select(i => new RgbaColor((byte)i, (byte)((i * 37) + seed), (byte)(255 - i)))];
        var image = new RasterImage(width, height, PixelFormat.Rgba32);
        for (int i = 0; i < width * height; i++)
        {
            RgbaColor color = i < colors ? palette[i] : palette[rng.Next(colors)];
            image.SetPixel(i % width, i / width, transparency && i >= colors && rng.Next(4) == 0 ? RgbaColor.Transparent : color);
        }

        return image;
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16];

    private static RasterImage FlatAreasAndNoise()
    {
        var rng = new Random(6);
        var image = new RasterImage(160, 120, PixelFormat.Rgba32);
        for (int y = 0; y < 120; y++)
        {
            for (int x = 0; x < 160; x++)
            {
                bool noisy = ((x / 40) + (y / 30)) % 2 == 0 && x % 40 < 25;
                image.SetPixel(x, y, (noisy, x / 40 % 3) switch
                {
                    (true, _) => new RgbaColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)),
                    (_, 0) => new RgbaColor(255, 255, 255),
                    (_, 1) => new RgbaColor(0, 0, 0),
                    _ => new RgbaColor(9, 9, 9, (byte)(y < 60 ? 0 : 255)),
                });
            }
        }

        return image;
    }

    /// <summary>Smooth shades with noise and every alpha value: far more than 256 colors.</summary>
    private static RasterImage ManyColors(int width, int height, int seed)
    {
        var rng = new Random(seed);
        var image = new RasterImage(width, height, PixelFormat.Rgba32);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int noise = rng.Next(20);
                var color = new RgbaColor((byte)((x * 230 / width) + noise), (byte)((y * 230 / height) + noise), (byte)(235 - (x * 200 / width) - noise), (byte)(255 - (x * y % 200)));
                image.SetPixel(x, y, color);
            }
        }

        return image;
    }

    private static int CountColors(RasterImage image)
    {
        var colors = new HashSet<RgbaColor>();
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                colors.Add(image.GetPixel(x, y));
            }
        }

        return colors.Count;
    }

    /// <summary>The average of one channel over the flat area of the dithering test.</summary>
    private static double Average(RasterImage image, int channel)
    {
        double sum = 0;
        for (int y = 72; y < 184; y++)
        {
            for (int x = 72; x < 184; x++)
            {
                RgbaColor pixel = image.GetPixel(x, y);
                sum += channel switch { 0 => pixel.R, 1 => pixel.G, _ => pixel.B };
            }
        }

        return sum / (112 * 112);
    }

    private static void AssertPixelDataEqual(RasterImage expected, RasterImage actual) =>
        Assert.True(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), "the pixels differ");
}
