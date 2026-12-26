using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Gif;
using Xunit;
using static DocuNet.Imaging.Tests.GifTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Decoding of hand-built GIF files (see <see cref="GifTestWriter"/>), still, animated and malformed.</summary>
public sealed class GifDecoderTests
{
    private static readonly GifCodec Codec = new();

    private static readonly RgbaColor Clear = RgbaColor.Transparent;

    // ---------------------------------------------------------------------------------------------------------
    // Still images

    [Theory]
    [InlineData("GIF87a")]
    [InlineData("GIF89a")]
    public void Decodes_A_Still_Image(string version)
    {
        byte[] gif = new GifTestWriter(3, 2, Palette4, version).Image(0, 0, 3, 2, [0, 1, 2, 3, 2, 1]).ToArray();

        Assert.True(Codec.CanDecode(gif));
        Document document = Decode(Codec, gif);

        Assert.Equal((DocumentFormat.Gif, 1), (document.SourceFormat, document.PageCount));
        Assert.Null(document.Animation);
        Assert.Null(document.Pages[0].FrameMetadata);
        RasterImage image = document.Pages[0].RenderToRaster();
        Assert.Equal((3, 2, PixelFormat.Rgba32, 72.0, 72.0), (image.Width, image.Height, image.Format, image.DpiX, image.DpiY));
        AssertPixels(image, RgbaColor.Black, Red, Green, Blue, Green, Red);
    }

    [Fact]
    public void Decodes_A_Reference_File()
    {
        // The widely published 10x10 sample of the "What's In A GIF" walkthrough: blue and red corners around white.
        byte[] gif = System.Convert.FromHexString(
            "47494638396" + "10A000A00910000FFFFFFFF00000000FF00000021F90400000000002C000000000A000A0000"
            + "02168C2D99872A1CDC33A00275EC95FAA8DE608C04914C01003B");
        RasterImage image = DecodeSingle(Codec, gif);

        Assert.Equal((10, 10), (image.Width, image.Height));
        Assert.Equal(Red, image.GetPixel(0, 0));
        Assert.Equal(Blue, image.GetPixel(9, 0));
        Assert.Equal(RgbaColor.White, image.GetPixel(4, 4));
        Assert.Equal(Blue, image.GetPixel(0, 9));
        Assert.Equal(Red, image.GetPixel(9, 9));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Decodes_Every_Code_Size_With_And_Without_Clearing_A_Full_Table(int minCodeSize)
    {
        int colors = 1 << minCodeSize;
        byte[] palette = [.. Enumerable.Range(0, colors).SelectMany(i => (byte[])[(byte)i, (byte)(255 - i), (byte)(i * 3)])];
        var rng = new Random(minCodeSize);
        byte[] indices = [.. Enumerable.Range(0, 200 * 150).Select(i => (byte)(i % 1000 < 300 ? (i / 70) % colors : rng.Next(colors)))];

        foreach (bool clearWhenFull in new[] { true, false })
        {
            byte[] gif = new GifTestWriter(200, 150, palette).Image(0, 0, 200, 150, indices, minCodeSize: minCodeSize, clearWhenFull: clearWhenFull).ToArray();
            RasterImage image = DecodeSingle(Codec, gif);
            for (int i = 0; i < indices.Length; i++)
            {
                RgbaColor pixel = image.GetPixel(i % 200, i / 200);
                Assert.Equal(new RgbaColor(indices[i], (byte)(255 - indices[i]), (byte)(indices[i] * 3)), pixel);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(17)]
    public void Decodes_Interlaced_Images_Of_Any_Height(int height)
    {
        byte[] indices = [.. Enumerable.Range(0, 5 * height).Select(i => (byte)(((i * 7) + (i / 5)) % 4))];
        RasterImage plain = DecodeSingle(Codec, new GifTestWriter(5, height, Palette4).Image(0, 0, 5, height, indices).ToArray());
        RasterImage interlaced = DecodeSingle(Codec, new GifTestWriter(5, height, Palette4).Image(0, 0, 5, height, indices, interlaced: true).ToArray());

        AssertSameImage(plain, interlaced);
        Assert.Equal(new[] { RgbaColor.Black, Red, Green, Blue }[indices[^1]], plain.GetPixel(4, height - 1));
    }

    [Fact]
    public void A_Local_Color_Table_Replaces_The_Global_One()
    {
        byte[] local = [10, 20, 30, 40, 50, 60];
        byte[] gif = new GifTestWriter(2, 1, Palette4)
            .Image(0, 0, 2, 1, [0, 1], local)
            .Image(0, 0, 2, 1, [0, 1])
            .ToArray();

        Document document = Decode(Codec, gif);

        AssertPixels(document.Pages[0].RenderToRaster(), new RgbaColor(10, 20, 30), new RgbaColor(40, 50, 60));
        AssertPixels(document.Pages[1].RenderToRaster(), RgbaColor.Black, Red);
        AssertPixels(DecodeSingle(Codec, new GifTestWriter(2, 1).Image(0, 0, 2, 1, [1, 0], local).ToArray()), new RgbaColor(40, 50, 60), new RgbaColor(10, 20, 30));
    }

    [Fact]
    public void Undrawn_And_Transparent_Pixels_Are_Transparent()
    {
        byte[] gif = new GifTestWriter(4, 1, Palette4).Control(transparent: 2).Image(1, 0, 3, 1, [1, 2, 3]).ToArray();
        Document document = Decode(Codec, gif);
        AssertPixels(document.Pages[0].RenderToRaster(), Clear, Red, Clear, Blue);
        Assert.Null(document.Pages[0].FrameMetadata); // a transparent color does not make an image an animation

        // A transparent index outside the color table is common in the wild.
        gif = new GifTestWriter(2, 1, [1, 2, 3, 4, 5, 6]).Control(transparent: 3).Image(0, 0, 2, 1, [3, 1]).ToArray();
        AssertPixels(DecodeSingle(Codec, gif), Clear, new RgbaColor(4, 5, 6));
    }

    [Fact]
    public void Other_Extensions_Are_Skipped()
    {
        byte[] gif = new GifTestWriter(1, 1, Palette4)
            .Raw(0x21, 0xFE, 3, 0x2C, 0x3B, 0x21, 2, 1, 2, 0) // a comment that looks like blocks
            .Raw([0x21, 0xFF, 11, .. "XMP DataXMP"u8, 1, 9, 0])
            .Raw(0x21, 0xFF, 0) // an application extension without an identifier
            .Raw(0x21, 0x42, 0) // an unknown, empty one
            .Control(delay: 9, transparent: 1)
            .Raw([0x21, 0x01, 12, .. new byte[12], 1, 65, 0]) // plain text, which uses up the graphic control
            .Image(0, 0, 1, 1, [1])
            .ToArray();

        Document document = Decode(Codec, gif);
        AssertPixels(document.Pages[0].RenderToRaster(), Red);
        Assert.Null(document.Pages[0].FrameMetadata);

        // A comment between the graphic control and the image does not.
        gif = new GifTestWriter(1, 1, Palette4).Control(delay: 9, transparent: 1).Raw(0x21, 0xFE, 1, 65, 0).Image(0, 0, 1, 1, [1]).ToArray();
        document = Decode(Codec, gif);
        AssertPixels(document.Pages[0].RenderToRaster(), Clear);
        Assert.Equal(TimeSpan.FromMilliseconds(90), document.Pages[0].FrameMetadata?.Delay);
    }

    [Fact]
    public void A_Missing_Trailer_And_Trailing_Data_Are_Tolerated()
    {
        GifTestWriter writer = new GifTestWriter(1, 1, Palette4).Image(0, 0, 1, 1, [3]);
        AssertPixels(DecodeSingle(Codec, writer.WithoutTrailer()), Blue);
        AssertPixels(DecodeSingle(Codec, [.. writer.ToArray(), 1, 2, 3]), Blue);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Animations

    [Fact]
    public void Reads_Delays_Disposal_Methods_And_The_Repeat_Count()
    {
        GifTestWriter writer = new GifTestWriter(1, 1, Palette4).Loop(7);
        int[] delays = [0, 1, 10, 65535, 5, 6];
        for (int i = 0; i < delays.Length; i++)
        {
            writer.Control(delays[i], disposal: i).Fill(0, 0, 1, 1, 1); // 4 and 5 are reserved
        }

        writer.Fill(0, 0, 1, 1, 2); // no graphic control at all
        Document document = Decode(Codec, writer.ToArray());

        Assert.Equal(7, document.Animation?.RepeatCount);
        Assert.Equal([.. delays.Select(d => TimeSpan.FromMilliseconds(d * 10)), TimeSpan.Zero], document.Pages.Select(p => p.FrameMetadata!.Delay));
        Assert.Equal(
            [
                FrameDisposalMethod.Unspecified, FrameDisposalMethod.None, FrameDisposalMethod.RestoreToBackground, FrameDisposalMethod.RestoreToPrevious,
                FrameDisposalMethod.Unspecified, FrameDisposalMethod.Unspecified, FrameDisposalMethod.Unspecified,
            ],
            document.Pages.Select(p => p.FrameMetadata!.DisposalMethod));
    }

    [Fact]
    public void Reads_Either_Looping_Extension()
    {
        GifTestWriter Writer() => new(1, 1, Palette4);
        Assert.Equal(300, Decode(Codec, Writer().Loop(300, "ANIMEXTS1.0").Fill(0, 0, 1, 1, 1).ToArray()).Animation?.RepeatCount);
        Assert.Equal(0, Decode(Codec, Writer().Loop(0).Fill(0, 0, 1, 1, 1).ToArray()).Animation?.RepeatCount);
        Assert.NotNull(Decode(Codec, Writer().Loop(0).Fill(0, 0, 1, 1, 1).ToArray()).Pages[0].FrameMetadata);
        Assert.Null(Decode(Codec, Writer().Loop(5, "SOMETHING00").Fill(0, 0, 1, 1, 1).ToArray()).Animation);
        Assert.Null(Decode(Codec, Writer().Fill(0, 0, 1, 1, 1).Fill(0, 0, 1, 1, 2).ToArray()).Animation); // plays once
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Frames_Are_Composited_According_To_The_Disposal_Method(int disposal)
    {
        // A red canvas, a green sub-frame with a hole that is disposed of, and a single blue pixel.
        byte[] gif = new GifTestWriter(4, 2, Palette4)
            .Control(disposal: 1).Fill(0, 0, 4, 2, 1)
            .Control(disposal: disposal, transparent: 0).Image(1, 0, 2, 2, [2, 0, 2, 2])
            .Control().Fill(3, 1, 1, 1, 3)
            .ToArray();

        Document document = Decode(Codec, gif);

        AssertPixels(document.Pages[0].RenderToRaster(), Red, Red, Red, Red, Red, Red, Red, Red);
        AssertPixels(document.Pages[1].RenderToRaster(), Red, Green, Red, Red, Red, Green, Green, Red);
        RasterImage last = document.Pages[2].RenderToRaster();
        switch (disposal)
        {
            case 2: // the whole rectangle of the frame is cleared, also where it was transparent
                AssertPixels(last, Red, Clear, Clear, Red, Red, Clear, Clear, Blue);
                break;
            case 3:
                AssertPixels(last, Red, Red, Red, Red, Red, Red, Red, Blue);
                break;
            default:
                AssertPixels(last, Red, Green, Red, Red, Red, Green, Green, Blue);
                break;
        }
    }

    [Fact]
    public void Restore_To_Previous_Goes_Back_To_Before_A_Run_Of_Frames()
    {
        byte[] gif = new GifTestWriter(3, 1, Palette4)
            .Control(disposal: 3).Fill(0, 0, 1, 1, 1) // before the first frame the canvas is empty
            .Control(disposal: 1).Fill(1, 0, 1, 1, 2)
            .Control(disposal: 3).Fill(0, 0, 2, 1, 3)
            .Control(disposal: 3).Fill(2, 0, 1, 1, 3)
            .Control(disposal: 3).Fill(0, 0, 1, 1, 1)
            .ToArray();

        Document document = Decode(Codec, gif);

        AssertPixels(document.Pages[0].RenderToRaster(), Red, Clear, Clear);
        AssertPixels(document.Pages[1].RenderToRaster(), Clear, Green, Clear);
        AssertPixels(document.Pages[2].RenderToRaster(), Blue, Blue, Clear);
        AssertPixels(document.Pages[3].RenderToRaster(), Clear, Green, Blue);
        AssertPixels(document.Pages[4].RenderToRaster(), Red, Green, Clear);
    }

    [Fact]
    public async Task Page_Ranges_Return_The_Same_Frames_As_A_Full_Decode()
    {
        GifTestWriter writer = new GifTestWriter(6, 1, Palette4).Loop(2);
        for (int i = 0; i < 6; i++)
        {
            writer.Control(delay: i + 1, disposal: (i % 3) + 1).Fill(i, 0, 1, 1, (byte)((i % 3) + 1));
        }

        byte[] gif = writer.ToArray();
        Document all = Decode(Codec, gif);
        Assert.Equal(6, all.PageCount);
        foreach ((int? start, int? count) in new (int?, int?)[] { (null, null), (0, 1), (2, 2), (5, null), (4, 100), (null, 3), (3, 0) })
        {
            var options = new DecodeOptions { StartPage = start, PageCount = count };
            using Document part = Decode(Codec, gif, options);
            using Document asynchronous = await Codec.DecodeAsync(new MemoryStream(gif), options);
            DocumentPage[] expected = [.. all.Pages.Skip(start ?? 0).Take(count ?? int.MaxValue)];
            foreach (Document actual in new[] { part, asynchronous })
            {
                Assert.Equal(2, actual.Animation?.RepeatCount);
                Assert.Equal(expected.Select(p => p.FrameMetadata), actual.Pages.Select(p => p.FrameMetadata));
                for (int i = 0; i < expected.Length; i++)
                {
                    AssertSameImage(expected[i].RenderToRaster(), actual.Pages[i].RenderToRaster());
                }
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(Codec, gif, new DecodeOptions { StartPage = 6 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(Codec, gif, new DecodeOptions { StartPage = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(Codec, gif, new DecodeOptions { PageCount = -1 }));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Limits

    [Fact]
    public void Limits_Are_Enforced()
    {
        byte[] gif = new GifTestWriter(10, 8, Palette4).Fill(0, 0, 10, 8, 1).Fill(0, 0, 1, 1, 2).Fill(0, 0, 1, 1, 3).ToArray();
        const int FrameBytes = 10 * 8 * 4;

        void Rejected(ImageDecodeLimits limits, DecodeOptions? options = null) =>
            Assert.True(Assert.Throws<ImageCodecException>(() => Decode(new GifCodec(limits), gif, options)).IsLimitExceeded, $"{limits}");

        Rejected(new() { MaxWidth = 9 });
        Rejected(new() { MaxHeight = 7 });
        Rejected(new() { MaxPages = 2 });
        Rejected(new() { MaxInputBytes = gif.Length - 1 });
        Rejected(new() { MaxPixelBufferBytes = FrameBytes - 1 });
        Rejected(new() { MaxTotalPixelBytes = (3 * FrameBytes) - 1 });

        var exact = new ImageDecodeLimits
        {
            MaxWidth = 10, MaxHeight = 8, MaxPages = 3, MaxInputBytes = gif.Length, MaxPixelBufferBytes = FrameBytes, MaxTotalPixelBytes = 3 * FrameBytes,
        };
        Assert.Equal(3, Decode(new GifCodec(exact), gif).PageCount);

        // Only the pages kept count towards the total.
        var one = new ImageDecodeLimits { MaxTotalPixelBytes = FrameBytes };
        Assert.Equal(1, Decode(new GifCodec(one), gif, new DecodeOptions { StartPage = 2 }).PageCount);
        Rejected(one, new DecodeOptions { StartPage = 1 });
    }

    [Fact]
    public void A_Tiny_File_Cannot_Claim_A_Huge_Canvas()
    {
        byte[] gif = new GifTestWriter(65535, 65535, Palette4).Fill(0, 0, 1, 1, 1).ToArray();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(Assert.Throws<ImageCodecException>(() => Decode(Codec, gif)).IsLimitExceeded);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    [Fact]
    public async Task Decoding_Observes_Cancellation()
    {
        byte[] gif = new GifTestWriter(1, 1, Palette4).Fill(0, 0, 1, 1, 1).ToArray();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Codec.DecodeAsync(new MemoryStream(gif), null, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => GifDecoder.Decode(gif, DecodeOptions.Default, ImageDecodeLimits.Default, cancelled.Token));
    }

    [Fact]
    public void The_Block_Walk_Observes_Cancellation()
    {
        // Without a check during the walk, the unknown block at the end would be reported instead.
        byte[] gif = new GifTestWriter(1, 1, Palette4).Fill(0, 0, 1, 1, 1).Raw(0x00).ToArray();
        Assert.Throws<ImageCodecException>(() => GifDecoder.Decode(gif, DecodeOptions.Default, ImageDecodeLimits.Default, CancellationToken.None));
        Assert.ThrowsAny<OperationCanceledException>(
            () => GifDecoder.Decode(gif, DecodeOptions.Default, ImageDecodeLimits.Default, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Lzw_Decoding_Observes_Cancellation()
    {
        byte[] data = SubBlocks(Lzw(new byte[1000], minCodeSize: 2));
        byte[] output = new byte[1000];
        GifLzw.Decode(data, 0, 2, output, new GifLzw.StringTable(), CancellationToken.None);
        Assert.ThrowsAny<OperationCanceledException>(
            () => GifLzw.Decode(data, 0, 2, output, new GifLzw.StringTable(), new CancellationToken(canceled: true)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Malformed files

    [Fact]
    public void Malformed_Structure_Is_Rejected_By_Decode_And_Identify()
    {
        GifTestWriter Writer() => new(4, 4, Palette4);
        (string Message, byte[] Data)[] cases =
        [
            ("ends", []),
            ("signature", [.. "GIF88a"u8, .. Writer().Fill(0, 0, 4, 4, 1).ToArray()[6..]]),
            ("invalid image size", new GifTestWriter(0, 4, Palette4).Fill(0, 0, 1, 1, 1).ToArray()),
            ("invalid image size", new GifTestWriter(4, 0, Palette4).Fill(0, 0, 1, 1, 1).ToArray()),
            ("no image", Writer().ToArray()),
            ("no image", Writer().Loop(1).Control().WithoutTrailer()),
            ("unknown block", Writer().Raw(0x00).Fill(0, 0, 1, 1, 1).ToArray()),
            ("empty", Writer().ImageData(0, 0, 0, 1, [0]).ToArray()),
            ("empty", Writer().ImageData(0, 0, 1, 0, [0]).ToArray()),
            ("empty", Writer().ImageData(9, 9, 0, 0, [0]).ToArray()),
            ("color table", new GifTestWriter(4, 4).Fill(0, 0, 1, 1, 1).ToArray()),
            ("code size 1", Writer().ImageData(0, 0, 1, 1, [1, 0, 0], minCodeSize: 1).ToArray()),
            ("code size 0", Writer().ImageData(0, 0, 1, 1, [1, 0, 0], minCodeSize: 0).ToArray()),
            ("code size 9", Writer().ImageData(0, 0, 1, 1, [1, 0, 0], minCodeSize: 9).ToArray()),
            ("graphic control", Writer().Raw(0x21, 0xF9, 3, 0, 0, 0, 0).Fill(0, 0, 1, 1, 1).ToArray()),
            ("graphic control", Writer().Raw(0x21, 0xF9, 0).Fill(0, 0, 1, 1, 1).ToArray()),
        ];
        foreach ((string message, byte[] data) in cases)
        {
            Assert.Contains(message, Assert.Throws<ImageCodecException>(() => Decode(Codec, data)).Message);
            Assert.Contains(message, Assert.Throws<ImageCodecException>(() => Codec.Identify(new MemoryStream(data))).Message);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Frames that overhang the logical screen (accepted by browsers, Pillow, WIC and GDI+): clipped to it

    public static TheoryData<int, int, int, int, bool, int> OverhangingFrames()
    {
        var data = new TheoryData<int, int, int, int, bool, int>();
        (int Left, int Top, int Width, int Height)[] rectangles =
        [
            (3, 1, 4, 2), // past the right edge
            (1, 2, 3, 5), // past the bottom edge
            (2, 2, 7, 9), // past both
            (0, 0, 9, 11), // larger than the screen
            (5, 0, 2, 2), // wholly right of the screen
            (0, 4, 2, 9), // wholly below it
            (60000, 60000, 3, 3), // far away
            (60000, 1, 2, 2), // far to the right, but level with the screen
            (1, 60000, 2, 2), // far below, but in line with the screen
        ];
        foreach ((int left, int top, int width, int height) in rectangles)
        {
            foreach (bool interlaced in new[] { false, true })
            {
                for (int disposal = 0; disposal <= 3; disposal++)
                {
                    data.Add(left, top, width, height, interlaced, disposal);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OverhangingFrames))]
    public void Overhanging_Frames_Are_Clipped_To_The_Logical_Screen(int left, int top, int width, int height, bool interlaced, int disposal)
    {
        const int screenWidth = 5;
        const int screenHeight = 4;
        var random = new Random((left * 7919) + (top * 131) + (width * 17) + height);
        byte[] indices = [.. Enumerable.Range(0, width * height).Select(_ => (byte)random.Next(4))];

        // A background, the overhanging frame (index 2 transparent), and a small frame to show what its disposal left.
        GifTestWriter Start() => new GifTestWriter(screenWidth, screenHeight, Palette4).Loop(0)
            .Control(delay: 1, disposal: 1).Fill(0, 0, screenWidth, screenHeight - 1, 3)
            .Control(delay: 1, disposal: disposal, transparent: 2);
        byte[] gif = Start().Image(left, top, width, height, indices, interlaced: interlaced)
            .Control(delay: 1).Fill(0, 0, 1, 1, 0).ToArray();

        // The same file with the frame cropped to the screen, or replaced by one that draws and disposes of nothing (a
        // transparent pixel that is kept: its frame metadata differs).
        int visibleWidth = Math.Clamp(screenWidth - left, 0, width);
        int visibleHeight = Math.Clamp(screenHeight - top, 0, height);
        bool offScreen = visibleWidth == 0 || visibleHeight == 0;
        GifTestWriter reference = offScreen
            ? new GifTestWriter(screenWidth, screenHeight, Palette4).Loop(0)
                .Control(delay: 1, disposal: 1).Fill(0, 0, screenWidth, screenHeight - 1, 3)
                .Control(delay: 1, disposal: 1, transparent: 2).Fill(0, 0, 1, 1, 2)
            : Start().Image(
                left,
                top,
                visibleWidth,
                visibleHeight,
                [.. Enumerable.Range(0, visibleHeight).SelectMany(y => indices.Skip(y * width).Take(visibleWidth))],
                interlaced: interlaced);
        byte[] expected = reference.Control(delay: 1).Fill(0, 0, 1, 1, 0).ToArray();

        using Document actual = Decode(Codec, gif);
        using Document wanted = Decode(Codec, expected);
        Assert.Equal(3, actual.PageCount);
        for (int i = 0; i < 3; i++)
        {
            AssertSameImage(wanted.Pages[i].RenderToRaster(), actual.Pages[i].RenderToRaster());
            if (!offScreen || i != 1)
            {
                Assert.Equal(wanted.Pages[i].FrameMetadata, actual.Pages[i].FrameMetadata);
            }
        }

        Assert.Equal((FrameDisposalMethod)disposal, actual.Pages[1].FrameMetadata!.DisposalMethod);

        // Only part of the file, too: the frames before the first page requested are still composited.
        using Document last = Decode(Codec, gif, new DecodeOptions { StartPage = 2 });
        AssertSameImage(wanted.Pages[2].RenderToRaster(), last.Pages[0].RenderToRaster());

        DocumentInfo info = Codec.Identify(new MemoryStream(gif));
        Assert.Equal((screenWidth, screenHeight, 3), (info.Width, info.Height, info.PageCount));
    }

    [Theory]
    [InlineData(1, 1, 2)] // overhanging the bottom right corner, cleared to transparent
    [InlineData(1, 1, 3)] // overhanging the bottom right corner, restored
    [InlineData(1, 1, 1)] // overhanging the bottom right corner, kept
    [InlineData(60000, 1, 2)] // off the screen: nothing is drawn, nothing cleared
    [InlineData(60000, 1, 3)]
    [InlineData(2, 60000, 2)]
    public void Overhanging_Frames_Are_Drawn_And_Disposed_Of_Within_The_Screen(int left, int top, int disposal)
    {
        // Red everywhere; then a green 4x3 frame; then a blue pixel at the top left to show the disposal.
        byte[] gif = new GifTestWriter(3, 2, Palette4)
            .Control(disposal: 1).Fill(0, 0, 3, 2, 1)
            .Control(disposal: disposal).Fill(left, top, 4, 3, 2)
            .Fill(0, 0, 1, 1, 3)
            .ToArray();
        using Document document = Decode(Codec, gif);

        RgbaColor drawn = left < 3 && top < 2 ? Green : Red;
        RgbaColor disposed = disposal switch
        {
            2 when drawn == Green => Clear,
            3 => Red,
            _ => drawn,
        };
        AssertPixels(document.Pages[0].RenderToRaster(), Red, Red, Red, Red, Red, Red);
        AssertPixels(document.Pages[1].RenderToRaster(), Red, Red, Red, Red, drawn, drawn);
        AssertPixels(document.Pages[2].RenderToRaster(), Blue, Red, Red, Red, disposed, disposed);
    }

    [Fact]
    public void Overhanging_Frame_Pixels_Off_The_Screen_Are_Not_Looked_Up()
    {
        // Index 3 is outside the two-entry color table, but only off the screen; a frame that is the last one, too.
        byte[] palette = [10, 20, 30, 40, 50, 60];
        byte[] gif = new GifTestWriter(2, 2, palette).Image(0, 0, 3, 3, [0, 1, 3, 1, 0, 3, 3, 3, 3], interlaced: true).ToArray();

        AssertPixels(DecodeSingle(Codec, gif), new RgbaColor(10, 20, 30), new RgbaColor(40, 50, 60), new RgbaColor(40, 50, 60), new RgbaColor(10, 20, 30));
        Assert.Equal((2, 2, 1), (Codec.Identify(new MemoryStream(gif)).Width, Codec.Identify(new MemoryStream(gif)).Height, Codec.Identify(new MemoryStream(gif)).PageCount));
    }

    [Fact]
    public void Overhanging_Frames_Are_Still_Bound_By_The_Limits()
    {
        byte[] wide = new GifTestWriter(10, 10, Palette4).Fill(0, 0, 200, 1, 1).ToArray();
        byte[] big = new GifTestWriter(10, 10, Palette4).Fill(5, 5, 50, 50, 1).ToArray();
        foreach ((ImageDecodeLimits limits, byte[] gif) in new[] { (new ImageDecodeLimits { MaxWidth = 100 }, wide), (new ImageDecodeLimits { MaxHeight = 40 }, big) })
        {
            var codec = new GifCodec(limits);
            Assert.True(Assert.Throws<ImageCodecException>(() => Decode(codec, gif)).IsLimitExceeded, $"{limits}");
            Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(new MemoryStream(gif))).IsLimitExceeded, $"{limits}");
        }

        // The buffer of color indices of a frame larger than the screen is a decoding limit: identifying, which needs no
        // buffers, succeeds, as for a logical screen too large to decode.
        byte[] huge = new GifTestWriter(4, 4, Palette4).ImageData(65535, 65535, 65535, 65535, SubBlocks(Lzw([0], 2))).ToArray();
        foreach ((ImageDecodeLimits limits, byte[] gif) in new[] { (new ImageDecodeLimits { MaxPixelBufferBytes = 2000 }, big) /* 2500 indices, on a 400-byte canvas */, (ImageDecodeLimits.Default, huge) })
        {
            var codec = new GifCodec(limits);
            ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Decode(codec, gif));
            Assert.True(ex.IsLimitExceeded, $"{limits}");
            Assert.Contains("frame color index buffer", ex.Message, StringComparison.Ordinal);
            Assert.Equal(1, codec.Identify(new MemoryStream(gif)).PageCount);
        }

        // Within the limits, both decode.
        Assert.Equal(Red, DecodeSingle(Codec, wide).GetPixel(9, 0));
        Assert.Equal(Red, DecodeSingle(new GifCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 2500 }), big).GetPixel(9, 9));
    }

    [Fact]
    public void Truncated_Files_Are_Rejected()
    {
        GifTestWriter writer = new GifTestWriter(3, 3, Palette4).Loop(1).Control(3, 1, 0);
        writer.Image(0, 0, 3, 3, [1, 2, 3, 3, 2, 1, 1, 1, 1], Palette4, interlaced: true);
        int firstFrameEnd = writer.Length;
        writer.Raw(0x21, 0xFE, 2, 65, 66, 0);
        int commentEnd = writer.Length;
        writer.Control();
        int controlEnd = writer.Length;
        byte[] gif = writer.Fill(0, 0, 1, 1, 1).ToArray();

        for (int length = 0; length < gif.Length - 1; length++)
        {
            byte[] cut = gif[..length];
            if (length == firstFrameEnd || length == commentEnd || length == controlEnd)
            {
                Assert.Equal(1, Decode(Codec, cut).PageCount); // the end of a block: only the trailer is missing
                continue;
            }

            Assert.Throws<ImageCodecException>(() => Decode(Codec, cut));
            Assert.Throws<ImageCodecException>(() => Codec.Identify(new MemoryStream(cut)));
        }
    }

    [Fact]
    public void Corrupt_Lzw_Data_Is_Rejected()
    {
        const int Clr = 4;
        const int End = 5;
        (string Message, (int Code, int Width)[] Codes)[] cases =
        [
            ("ends after 0 of 4", []),
            ("ends after 0 of 4", [(Clr, 3), (End, 3)]),
            ("ends after 2 of 4", [(Clr, 3), (1, 3), (1, 3), (End, 3)]),
            ("ends after 1 of 4", [(Clr, 3), (1, 3)]),
            ("first code", [(Clr, 3), (6, 3)]),
            ("first code", [(7, 3)]),
            ("first code", [(Clr, 3), (1, 3), (Clr, 3), (6, 3)]),
            ("not yet defined", [(Clr, 3), (1, 3), (7, 3)]),
            ("more pixels", [(Clr, 3), (1, 3), (6, 3), (7, 3)]), // 1 + 2 + 3 pixels
        ];
        foreach ((string message, (int Code, int Width)[] codes) in cases)
        {
            byte[] gif = new GifTestWriter(2, 2, Palette4).ImageData(0, 0, 2, 2, SubBlocks(Pack(codes))).ToArray();
            Assert.Contains(message, Assert.Throws<ImageCodecException>(() => Decode(Codec, gif)).Message);
            Assert.Equal(1, Codec.Identify(new MemoryStream(gif)).PageCount); // the image data is not looked at
        }

        // Without a clear code first, without an end code and with extra codes after the last pixel, the data is complete.
        byte[] lenient = new GifTestWriter(2, 1, Palette4).ImageData(0, 0, 2, 1, SubBlocks(Pack((1, 3), (2, 3), (3, 3), (7, 4)), size: 1)).ToArray();
        AssertPixels(DecodeSingle(Codec, lenient), Red, Green);
    }

    [Fact]
    public void A_Color_Index_Outside_The_Color_Table_Is_Rejected()
    {
        byte[] gif = new GifTestWriter(2, 1, [1, 2, 3, 4, 5, 6]).Image(0, 0, 2, 1, [1, 2]).ToArray();
        Assert.Contains("color index 2", Assert.Throws<ImageCodecException>(() => Decode(Codec, gif)).Message);
    }

    private static void AssertPixels(RasterImage image, params RgbaColor[] expected) =>
        Assert.Equal(expected, Enumerable.Range(0, image.Width * image.Height).Select(i => image.GetPixel(i % image.Width, i / image.Width)));
}
