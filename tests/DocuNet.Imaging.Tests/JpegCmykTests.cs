using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.JpegTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>CMYK and YCCK (four component) JPEG decoding.</summary>
public sealed class JpegCmykTests
{
    // Written by libjpeg-turbo (through Pillow) with an Adobe marker, transform 0: 16x16, four 8x8 squares of the inks
    // (200,20,40,10), (10,220,30,60), (0,10,240,0) and (90,80,70,120).
    private const string LibjpegBaseline =
        "/9j/7gAOQWRvYmUAZAAAAAAA/9sAQwADAgICAgIDAgICAwMDAwQGBAQEBAQIBgYFBgkICgoJCAkJCgwPDAoLDgsJCQ0RDQ4PEBAREAoMEhMSEBMPEBAQ/8AAFAgAEAAQBEMRAE0RAFkRAEsRAP/EABcAAQEBAQAAAAAAAAAAAAAAAAgJCgX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oADgRDAE0AWQBLAAA/AB4o6dCnC/bPU7Y9O20YM55QAeIi4qX7/9k=";

    private const string LibjpegProgressive =
        "/9j/7gAOQWRvYmUAZAAAAAAA/9sAQwADAgICAgIDAgICAwMDAwQGBAQEBAQIBgYFBgkICgoJCAkJCgwPDAoLDgsJCQ0RDQ4PEBAREAoMEhMSEBMPEBAQ/8IAFAgAEAAQBEMRAE0RAFkRAEsRAP/EABcAAQEBAQAAAAAAAAAAAAAAAAcICQT/2gAOBEMATQBZAEsAAAABHaOdKcv7PXtPO3RjOdQByG45f//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUMAAQUCH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAU0AAQUCH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAVkAAQUCH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUsAAQUCH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUMABj8CH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAU0ABj8CH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAVkABj8CH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUsABj8CH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUMAAT8hH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAU0AAT8hH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAVkAAT8hH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUsAAT8hH//aAA4EQwBNAFkASwAAABDDvf/EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUMAAT8QH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAU0AAT8QH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAVkAAT8QH//EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAUsAAT8QH//Z";

    [Theory]
    [InlineData(LibjpegBaseline, 0xC0)]
    [InlineData(LibjpegProgressive, 0xC2)]
    public void Decodes_Libjpeg_Cmyk_Files(string base64, byte frameMarker)
    {
        byte[] jpeg = Convert.FromBase64String(base64);
        Assert.Contains(Segments(jpeg), s => s.Marker == frameMarker);

        RasterImage image = DecodeSingle(new JpegCodec(), jpeg);

        Assert.Equal((16, 16, PixelFormat.Rgb24), (image.Width, image.Height, image.Format));
        AssertColorNear(FromInks(200, 20, 40, 10), image.GetPixel(4, 4), 1);
        AssertColorNear(FromInks(10, 220, 30, 60), image.GetPixel(12, 4), 1);
        AssertColorNear(FromInks(0, 10, 240, 0), image.GetPixel(4, 12), 1);
        AssertColorNear(FromInks(90, 80, 70, 120), image.GetPixel(12, 12), 1);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    public void Adobe_Transform_0_Is_Inverted_Cmyk(bool progressive, int restartInterval)
    {
        RasterImage[] planes = SmoothPlanes(45, 27);

        RasterImage image = DecodeSingle(new JpegCodec(), Merge(planes, progressive, restartInterval, Adobe(0)));

        AssertPixels(image, planes, (c, m, y, k) => FromInks(255 - c, 255 - m, 255 - y, 255 - k));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adobe_Transform_2_Is_Inverted_Ycck(bool progressive)
    {
        RasterImage[] planes = SmoothPlanes(45, 27);

        RasterImage image = DecodeSingle(new JpegCodec(), Merge(planes, progressive, extraSegments: Adobe(2)));

        // YCbCr -> RGB gives the complement of the stored (inverted) inks, that is the inks themselves.
        AssertPixels(image, planes, (y, cb, cr, k) =>
        {
            (double r, double g, double b) = YcbcrToRgb(y, cb, cr);
            return FromInks(r, g, b, 255 - k);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_An_Adobe_Marker_The_Samples_Are_Plain_Inks(bool progressive)
    {
        RasterImage[] planes = SmoothPlanes(24, 24);

        RasterImage image = DecodeSingle(new JpegCodec(), Merge(planes, progressive));

        AssertPixels(image, planes, FromInks);
    }

    [Fact]
    public void Extended_Sequential_Cmyk_Decodes_Like_Baseline()
    {
        byte[] jpeg = Merge(SmoothPlanes(20, 20), progressive: false, extraSegments: Adobe(0));
        RasterImage expected = DecodeSingle(new JpegCodec(), jpeg);
        jpeg[Segments(jpeg).First(s => s.Marker == 0xC0).Start + 1] = 0xC1;

        AssertSameImage(expected, DecodeSingle(new JpegCodec(), jpeg));
    }

    [Fact]
    public void A_Cmyk_Profile_Is_Not_Attached_To_The_Rgb_Pixels()
    {
        byte[] profile = IccTestProfiles.Cmyk();
        int length = profile.Length + 16;
        byte[] app2 = [0xFF, 0xE2, (byte)(length >> 8), (byte)length, .. "ICC_PROFILE\0"u8, 1, 1, .. profile];

        RasterImage image = DecodeSingle(new JpegCodec(), Merge(SmoothPlanes(8, 8), false, extraSegments: [.. Adobe(0), .. app2]));

        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.False(image.HasIccProfile);
    }

    [Fact]
    public void Limits_Cover_The_Four_Sample_Planes()
    {
        byte[] jpeg = Merge(SmoothPlanes(16, 16), progressive: false, extraSegments: Adobe(0));

        Assert.True(Assert.Throws<ImageCodecException>(
            () => Decode(new JpegCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 1023 }), jpeg)).IsLimitExceeded);
        Assert.Equal(16, DecodeSingle(new JpegCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 1024 }), jpeg).Width);
    }

    [Fact]
    public void Two_And_Five_Component_Frames_Are_Rejected()
    {
        RasterImage[] planes = SmoothPlanes(8, 8);
        foreach (RasterImage[] unsupported in new RasterImage[][] { planes[..2], [.. planes, planes[0]] })
        {
            Assert.Contains("component count", Assert.Throws<ImageCodecException>(
                () => Decode(new JpegCodec(), Merge(unsupported, progressive: false))).Message);
        }
    }

    private static RgbaColor FromInks(double c, double m, double y, double k) =>
        new(Channel(c, k), Channel(m, k), Channel(y, k));

    private static byte Channel(double ink, double black) => (byte)Math.Round((255 - ink) * (255 - black) / 255);

    private static (double R, double G, double B) YcbcrToRgb(double y, double cb, double cr) => (
        Math.Clamp(y + (1.402 * (cr - 128)), 0, 255),
        Math.Clamp(y - (0.344136 * (cb - 128)) - (0.714136 * (cr - 128)), 0, 255),
        Math.Clamp(y + (1.772 * (cb - 128)), 0, 255));

    private static void AssertPixels(RasterImage image, RasterImage[] planes, Func<double, double, double, double, RgbaColor> convert)
    {
        Assert.Equal((planes[0].Width, planes[0].Height, PixelFormat.Rgb24), (image.Width, image.Height, image.Format));
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                RgbaColor expected = convert(
                    planes[0].GetPixel(x, y).R, planes[1].GetPixel(x, y).R, planes[2].GetPixel(x, y).R, planes[3].GetPixel(x, y).R);
                AssertColorNear(expected, image.GetPixel(x, y), 4); // quality 100 is nearly lossless
            }
        }
    }
}
