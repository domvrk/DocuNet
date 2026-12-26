using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tiff;
using DocuNet.Imaging.Webp;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Metadata, transparency, animation and budget behaviour that codecs once got wrong.</summary>
public sealed class CodecMetadataRegressionTests
{
    private static readonly byte[] Xmp = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x='adobe:ns:meta/'/>");

    // ---- ICC conversion --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Gray8)]
    public void Icc_Conversion_Keeps_Exif_And_Xmp_And_Drops_Only_The_Profile(PixelFormat format)
    {
        byte[] exif = ExifMetadata.Create(ExifOrientation.RightTop);
        byte[] icc = format == PixelFormat.Gray8 ? IccTestProfiles.GrayGamma(1.8) : IccTestProfiles.DisplayP3();
        RasterImage source = Pattern(9, 7, format, 300, 200).WithIccProfile(icc).WithExifProfile(exif).WithXmpProfile(Xmp);

        RasterImage converted = IccColorConverter.ConvertToSrgb(source);

        Assert.False(converted.HasIccProfile);
        Assert.Equal(exif, converted.ExifProfile.ToArray());
        Assert.Equal(Xmp, converted.XmpProfile.ToArray());
        Assert.Equal(ExifOrientation.RightTop, converted.Orientation);
        Assert.Equal((300.0, 200.0), (converted.DpiX, converted.DpiY));
    }

    // ---- BMP orientation -------------------------------------------------------------------------------------------

    [Fact]
    public void Bmp_Stores_Oriented_Images_Upright()
    {
        foreach (ExifOrientation orientation in Enum.GetValues<ExifOrientation>())
        {
            RasterImage source = Pattern(7, 5, PixelFormat.Rgb24, 300, 150).WithOrientation(orientation);
            AssertSameImage(source.AutoOrient(), DecodeSingle(new BmpCodec(), Encode(new BmpCodec(), source)));
        }
    }

    // ---- CCITT transparency ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Rgba64)]
    public void Ccitt_Pages_Show_Transparency_As_White(PixelFormat format)
    {
        // Left: transparent black. Middle: opaque black. Right: black at 25 % opacity (light gray over white).
        byte[] stripes = [0, 255, 64];
        var source = new RasterImage(24, 4, format, 200, 100);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 24; x++)
            {
                source.SetPixel(x, y, new RgbaColor(0, 0, 0, stripes[x / 8]));
            }
        }

        byte[] before = source.ReadOnlyData.ToArray();
        foreach (TiffCompression compression in new[] { TiffCompression.CcittRle, TiffCompression.CcittGroup3, TiffCompression.CcittGroup4 })
        {
            AssertStripes(DecodeSingle(new TiffCodec(), Encode(new TiffCodec(compression: compression), source)));
        }

        byte[] raw = new byte[3 * 4];
        CcittGroup4.Decode(CcittGroup4.Encode(source), raw, 24, 4);
        AssertStripes(new RasterImage(24, 4, PixelFormat.Mono1, raw));
        CcittGroup3.Decode(CcittGroup3.Encode(source), raw, 24, 4);
        AssertStripes(new RasterImage(24, 4, PixelFormat.Mono1, raw));
        Assert.Equal(before, source.ReadOnlyData.ToArray()); // composited on a copy

        static void AssertStripes(RasterImage mono)
        {
            Assert.Equal(PixelFormat.Mono1, mono.Format);
            Assert.Equal((255, 0, 255), (mono.GetPixel(3, 2).R, mono.GetPixel(12, 2).R, mono.GetPixel(20, 2).R));
        }
    }

    [Fact]
    public void Ccitt_Thresholds_Rgba64_At_Full_Precision()
    {
        // The gray level is just below the middle at 16 bits; rounding each channel to 8 bits first would make it white.
        Rgba64Color[] colors =
        [
            new(32700, 32768, 32700, 65535),
            new(32768, 32768, 32768, 65535),
            new(0, 0, 0, 32600), // half transparent black: a little lighter than the middle
            new(0, 0, 0, 33000), // and a little darker
        ];
        var source = new RasterImage(colors.Length, 1, PixelFormat.Rgba64);
        for (int x = 0; x < colors.Length; x++)
        {
            source.SetPixel64(x, 0, colors[x]);
        }

        RasterImage expected = source.ConvertTo(PixelFormat.Mono1);
        Assert.Equal((0, 255), (expected.GetPixel(0, 0).R, expected.GetPixel(1, 0).R));

        RasterImage decoded = DecodeSingle(new TiffCodec(), Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), source));
        Assert.Equal([0, 255, 255, 0], Enumerable.Range(0, 4).Select(x => (int)decoded.GetPixel(x, 0).R));

        byte[] raw = new byte[1];
        CcittGroup4.Decode(CcittGroup4.Encode(source), raw, 4, 1);
        Assert.Equal(0b0110, raw[0] >> 4);
    }

    // ---- JPEG resolution -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(2, 300, 300)]
    [InlineData(null, 300, 300)] // the unit defaults to inches
    [InlineData(3, 118, 118 * 2.54)]
    [InlineData(1, 300, 72)] // no absolute unit
    public void Jpeg_Without_Jfif_Density_Uses_The_Exif_Resolution(int? unit, int resolution, double expectedDpi)
    {
        ExifProfile exif = new ExifProfile()
            .SetRational(ExifTag.XResolution, new ExifRational((uint)resolution, 1))
            .SetRational(ExifTag.YResolution, new ExifRational((uint)resolution * 10, 10));
        if (unit is { } value)
        {
            exif.SetUInt16(ExifTag.ResolutionUnit, (ushort)value);
        }

        byte[] jpeg = Encode(new JpegCodec(), Pattern(16, 8, PixelFormat.Rgb24, 96, 96).WithExifProfile(exif));
        foreach (byte[] file in new[] { WithoutApp0(jpeg), WithJfifUnitZero(jpeg) })
        {
            RasterImage decoded = DecodeSingle(new JpegCodec(), file);
            Assert.Equal((expectedDpi, expectedDpi), (Math.Round(decoded.DpiX, 6), Math.Round(decoded.DpiY, 6)));
            DocumentInfo info = new JpegCodec().Identify(new MemoryStream(file));
            Assert.Equal((decoded.DpiX, decoded.DpiY), (info.DpiX, info.DpiY));
        }

        Assert.Equal(96, DecodeSingle(new JpegCodec(), jpeg).DpiX, DpiTolerance); // a JFIF density wins
    }

    [Theory]
    [InlineData(uint.MaxValue, 1u)]
    [InlineData(1u, uint.MaxValue)]
    public void Jpeg_With_An_Implausible_Exif_Resolution_Is_72_Dpi(uint numerator, uint denominator)
    {
        ExifProfile exif = new ExifProfile()
            .SetRational(ExifTag.XResolution, new ExifRational(numerator, denominator))
            .SetRational(ExifTag.YResolution, new ExifRational(numerator, denominator));
        byte[] file = WithoutApp0(Encode(new JpegCodec(), Pattern(16, 8, PixelFormat.Rgb24).WithExifProfile(exif)));

        RasterImage decoded = DecodeSingle(new JpegCodec(), file);
        DocumentInfo info = new JpegCodec().Identify(new MemoryStream(file));

        Assert.Equal((72.0, 72.0, 72.0, 72.0), (decoded.DpiX, decoded.DpiY, info.DpiX, info.DpiY));
    }

    [Fact]
    public void Jpeg_Identify_Does_Not_See_An_Exif_Segment_After_The_Frame_Header()
    {
        ExifProfile exif = new ExifProfile()
            .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.RightTop)
            .SetRational(ExifTag.XResolution, new ExifRational(300, 1))
            .SetRational(ExifTag.YResolution, new ExifRational(300, 1));
        byte[] file = WithExifAfterFrameHeader(WithoutApp0(Encode(new JpegCodec(), Pattern(16, 8, PixelFormat.Rgb24).WithExifProfile(exif))));

        RasterImage decoded = DecodeSingle(new JpegCodec(), file);
        DocumentInfo info = new JpegCodec().Identify(new MemoryStream(file));

        Assert.Equal((300.0, 300.0, ExifOrientation.RightTop), (decoded.DpiX, decoded.DpiY, decoded.Orientation));
        Assert.Equal((72.0, 72.0, null), (info.DpiX, info.DpiY, info.Orientation)); // as documented on DocumentInfo
    }

    /// <summary>Moves the EXIF segment, which must be the first one, behind the SOF0 segment.</summary>
    private static byte[] WithExifAfterFrameHeader(byte[] jpeg)
    {
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE1], jpeg[..4]);
        int exifEnd = SegmentEnd(2);
        int frame = exifEnd;
        while (jpeg[frame + 1] != 0xC0)
        {
            frame = SegmentEnd(frame);
        }

        int frameEnd = SegmentEnd(frame);
        return [.. jpeg[..2], .. jpeg[exifEnd..frameEnd], .. jpeg[2..exifEnd], .. jpeg[frameEnd..]];

        int SegmentEnd(int marker) => marker + 2 + ((jpeg[marker + 2] << 8) | jpeg[marker + 3]);
    }

    private static byte[] WithoutApp0(byte[] jpeg)
    {
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE0], jpeg[..4]);
        int length = (jpeg[4] << 8) | jpeg[5];
        return [.. jpeg[..2], .. jpeg[(4 + length)..]];
    }

    private static byte[] WithJfifUnitZero(byte[] jpeg)
    {
        byte[] copy = [.. jpeg];
        copy[13] = 0; // SOI, APP0 marker, length, "JFIF\0", version, then the unit; the densities become an aspect ratio
        (copy[14], copy[15], copy[16], copy[17]) = (0, 1, 0, 1);
        return copy;
    }

    // ---- WebP animations -------------------------------------------------------------------------------------------

    [Fact]
    public void WebP_Pages_Without_Timing_Are_Shown_For_100_Milliseconds()
    {
        var timing = new AnimationFrameMetadata { Delay = TimeSpan.Zero };
        using var document = new Document(
        [
            DocumentPage.FromRaster(Pattern(4, 4, PixelFormat.Rgb24)),
            DocumentPage.FromRaster(Pattern(4, 4, PixelFormat.Gray8)).WithFrameMetadata(timing),
        ]);

        using Document decoded = Decode(new WebpCodec(), Encode(new WebpCodec(), document));

        Assert.Equal([TimeSpan.FromMilliseconds(100), TimeSpan.Zero], decoded.Pages.Select(p => p.FrameMetadata!.Delay));
    }

    [Fact]
    public void WebP_Rejects_An_Impossible_Canvas_Before_Rendering_Or_Padding()
    {
        bool rendered = false;
        using var document = new Document(
        [
            DocumentPage.FromVector(72, 72, _ =>
            {
                rendered = true;
                return new RasterImage(1, 1, PixelFormat.Gray8);
            }),
            DocumentPage.FromRaster(new RasterImage(20_000, 1, PixelFormat.Gray8)),
            DocumentPage.FromRaster(new RasterImage(1, 20_000, PixelFormat.Gray8)),
        ]);
        using var output = new MemoryStream();

        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => new WebpCodec().Encode(document, output));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("16384", ex.Message, StringComparison.Ordinal);
        Assert.False(rendered);
        Assert.InRange(allocated, 0, 1024 * 1024);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void WebP_Holds_One_Rendered_Page_At_A_Time()
    {
        var rasters = new List<WeakReference>();
        int mostAlive = 0;
        int renders = 0;
        using var document = new Document(Enumerable.Range(0, 5).Select(i => DocumentPage.FromVector(72, 72, _ =>
        {
#pragma warning disable S1215 // the test is about what the encoder keeps reachable
            GC.Collect();
#pragma warning restore S1215
            mostAlive = Math.Max(mostAlive, rasters.Count(r => r.IsAlive));
            renders++;
            RasterImage image = Solid(200, 100, i);
            rasters.Add(new WeakReference(image));
            return image;
        })));

        using Document decoded = Decode(new WebpCodec(), Encode(new WebpCodec(), document));

        Assert.Equal(5, decoded.PageCount);
        Assert.Equal(5, renders); // equally large pages are rendered once
        Assert.InRange(mostAlive, 0, 1); // the previous page may still sit in a register or stack slot
    }

    [Fact]
    public void WebP_Lazy_Pages_Of_Growing_Size_All_Cover_The_Final_Canvas()
    {
        (int Width, int Height)[] sizes = [(3, 9), (8, 4), (5, 5)];
        byte[] exif = ExifMetadata.Create(ExifOrientation.TopLeft);
        using var lazy = new Document(sizes.Select((s, i) =>
            DocumentPage.FromVector(72, 72, _ => i == 0 ? Solid(s.Width, s.Height, i).WithExifProfile(exif) : Solid(s.Width, s.Height, i))));

        using Document decoded = Decode(new WebpCodec(), Encode(new WebpCodec(), lazy));

        for (int i = 0; i < sizes.Length; i++)
        {
            RasterImage frame = decoded.Pages[i].RenderToRaster();
            Assert.Equal((8, 9), (frame.Width, frame.Height));
            Assert.Equal(new RgbaColor((byte)(40 * i), 100, 200), frame.GetPixel(sizes[i].Width - 1, sizes[i].Height - 1));
            Assert.Equal(0, frame.GetPixel(7, 8).A); // outside every page: transparent
        }

        Assert.Equal(exif, decoded.Pages[0].RenderToRaster().ExifProfile.ToArray());
    }

    [Fact]
    public void WebP_Takes_Metadata_And_Pixels_Of_The_First_Page_From_The_Same_Rendering()
    {
        // The larger second page makes the encoder render the first one again, which then looks different.
        ExifOrientation[] orientations = [ExifOrientation.RightTop, ExifOrientation.BottomRight];
        int renders = 0;
        using var document = new Document(
        [
            DocumentPage.FromVector(72, 72, _ =>
            {
                int render = renders++;
                return Solid(2, 2, render + 1).WithOrientation(orientations[render]);
            }),
            DocumentPage.FromVector(72, 72, _ => Solid(4, 4, 5)),
        ]);

        using Document decoded = Decode(new WebpCodec(), Encode(new WebpCodec(), document));

        Assert.Equal(2, renders);
        RasterImage first = decoded.Pages[0].RenderToRaster();
        Assert.Equal((4, 4), (first.Width, first.Height));
        Assert.Equal(new RgbaColor(80, 100, 200), first.GetPixel(1, 1));
        Assert.Equal(ExifOrientation.BottomRight, first.Orientation);
    }

    private static RasterImage Solid(int width, int height, int index)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(40 * index), 100, 200));
            }
        }

        return image;
    }

    // ---- GIF work budget -------------------------------------------------------------------------------------------

    [Fact]
    public void Gif_Frames_Far_Larger_Than_The_Canvas_Are_Rejected_Before_They_Are_Decompressed()
    {
        // 40 frames of 64 megapixels on a 1 x 1 canvas. Their data is empty, so decompressing any would fail differently.
        var writer = new GifTestWriter(1, 1, GifTestWriter.Palette4);
        for (int i = 0; i < 40; i++)
        {
            writer.ImageData(0, 0, 8000, 8000, [0]);
        }

        byte[] gif = writer.ToArray();
        foreach (DecodeOptions options in new[] { DecodeOptions.Default, new DecodeOptions { StartPage = 39, PageCount = 1 } })
        {
            ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Decode(new GifCodec(), gif, options));
            Assert.True(ex.IsLimitExceeded);
            Assert.Contains("total pixel limit", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Gif_Frames_No_Larger_Than_The_Canvas_Can_Be_Skipped_Without_Limit()
    {
        var writer = new GifTestWriter(10, 10, GifTestWriter.Palette4);
        for (int i = 0; i < 50; i++)
        {
            writer.Fill(0, 0, 10, 10, (byte)(i % 4));
        }

        // One 400-byte page fits; the 49 frames drawn before it are not charged.
        var codec = new GifCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 400 });
        using Document last = Decode(codec, writer.ToArray(), new DecodeOptions { StartPage = 49, PageCount = 1 });
        Assert.Equal(GifTestWriter.Red, last.Pages[0].RenderToRaster().GetPixel(5, 5));
    }
}
