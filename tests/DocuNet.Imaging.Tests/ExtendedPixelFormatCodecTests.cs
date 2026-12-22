using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Every encoder accepts the pixel formats added after <see cref="PixelFormat.Mono1"/>; PNG and TIFF write 16-bit and
/// gray + alpha natively, PNG can decode 16-bit at full precision, and ICC conversion keeps the format.
/// </summary>
public sealed class ExtendedPixelFormatCodecTests
{
    public static TheoryData<string, PixelFormat> CodecsAndFormats
    {
        get
        {
            var data = new TheoryData<string, PixelFormat>();
            foreach (string codec in new[] { "png", "jpeg", "bmp", "tiff", "gif" })
            {
                foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
                {
                    data.Add(codec, format);
                }
            }

            return data;
        }
    }

    private static IFormatCodec Codec(string name) => name switch
    {
        "png" => new PngCodec(),
        "jpeg" => new JpegCodec(),
        "bmp" => new BmpCodec(),
        "tiff" => new TiffCodec(),
        "gif" => new GifCodec(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(CodecsAndFormats))]
    public void Every_Encoder_Accepts_Every_Format(string name, PixelFormat format)
    {
        IFormatCodec codec = Codec(name);
        RasterImage image = Pattern(19, 7, format, 150, 150);
        RasterImage decoded = DecodeSingle(codec, Encode(codec, image));
        Assert.Equal((19, 7), (decoded.Width, decoded.Height));
        if (name != "gif")
        {
            Assert.Equal(150, decoded.DpiX, 1.0); // GIF stores no resolution
        }

        // Pixels survive within the codec's loss: compare against the 8-bit image the codec sees.
        RasterImage reference = image.ConvertTo(decoded.Format.HasAlpha() ? PixelFormat.Rgba32 : PixelFormat.Rgb24);
        RasterImage actual = decoded.ConvertTo(reference.Format);
        switch (name)
        {
            case "png" or "tiff" or "bmp":
                // PNG keeps 16 bits, decoded by default to the high byte (v >> 8, at most 1 below the rounded value).
                AssertSameIgnoringHiddenColor(reference, actual, format.Is16Bit() ? 1 : 0);
                break;
            case "gif":
                if (format.IsGrayFamily() && !format.HasAlpha())
                {
                    AssertSameIgnoringHiddenColor(reference, actual); // at most 256 grays: exact palette
                }

                break;
            default:
                // JPEG reduces every layout to Rgba32 / Rgb24 / Gray8 first (GrayAlpha16 is composited in gray, see
                // Jpeg_Encodes_GrayAlpha16_As_One_Gray_Component_Keeping_Its_Gray_Profile), so it writes exactly what the
                // 8-bit equivalent writes.
                PixelFormat narrow = format switch
                {
                    PixelFormat.Bgra32 or PixelFormat.Rgba64 => PixelFormat.Rgba32,
                    PixelFormat.Bgr24 or PixelFormat.Rgb48 => PixelFormat.Rgb24,
                    PixelFormat.Gray16 => PixelFormat.Gray8,
                    _ => format,
                };
                Assert.Equal(Encode(codec, image.ConvertTo(narrow)), Encode(codec, image));
                Assert.True(MeanAbsoluteError(Smooth(32, 32, format).ConvertTo(PixelFormat.Rgb24), DecodeSingle(codec, Encode(codec, Smooth(32, 32, format))).ConvertTo(PixelFormat.Rgb24)) < 4);
                break;
        }
    }

    // ---------------------------------------------------------------- PNG

    [Theory]
    [InlineData(PixelFormat.Gray16, 16, 0)]
    [InlineData(PixelFormat.Rgb48, 16, 2)]
    [InlineData(PixelFormat.Rgba64, 16, 6)]
    [InlineData(PixelFormat.GrayAlpha16, 8, 4)]
    [InlineData(PixelFormat.Bgra32, 8, 6)]
    [InlineData(PixelFormat.Bgr24, 8, 2)]
    public void Png_Writes_The_Native_Bit_Depth_And_Color_Type(PixelFormat format, int bitDepth, int colorType)
    {
        byte[] png = Encode(new PngCodec(), Pattern(5, 3, format));
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(bitDepth, png[24]);
        Assert.Equal(colorType, png[25]);
    }

    [Theory]
    [InlineData(PixelFormat.Gray16, PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb48, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba64, PixelFormat.Rgba32)]
    public void Png_16_Bit_Round_Trips_Exactly_With_PreserveHighBitDepth(PixelFormat format, PixelFormat defaultFormat)
    {
        RasterImage image = Deep(23, 9, format);
        byte[] png = Encode(new PngCodec(), image);

        RasterImage exact = DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, png);
        Assert.Equal(format, exact.Format);
        AssertSame64(image, exact);

        // The default decoder keeps its established 8-bit output: the high byte of each sample.
        RasterImage narrow = DecodeSingle(new PngCodec(), png);
        Assert.Equal(defaultFormat, narrow.Format);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                Rgba64Color c = image.GetPixel64(x, y);
                RgbaColor n = narrow.GetPixel(x, y);
                Assert.Equal(c.R >> 8, n.R);
                Assert.Equal(c.G >> 8, n.G);
                Assert.Equal(c.B >> 8, n.B);
                Assert.Equal(format.HasAlpha() ? c.A >> 8 : 255, n.A);
            }
        }
    }

    [Fact]
    public void Png_PreserveHighBitDepth_Does_Not_Change_8_Bit_Images()
    {
        foreach (PixelFormat format in new[] { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 })
        {
            byte[] png = Encode(new PngCodec(), Pattern(9, 5, format));
            AssertSameImage(DecodeSingle(new PngCodec(), png), DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, png));
        }

        byte[] grayAlpha = Encode(new PngCodec(), Pattern(9, 5, PixelFormat.GrayAlpha16));
        Assert.Equal(PixelFormat.Rgba32, DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, grayAlpha).Format);
    }

    [Fact]
    public void Png_GrayAlpha16_Keeps_Gray_And_Alpha()
    {
        var image = new RasterImage(4, 1, PixelFormat.GrayAlpha16);
        image.SetPixel(0, 0, new RgbaColor(0, 0, 0, 0));
        image.SetPixel(1, 0, new RgbaColor(10, 10, 10, 77));
        image.SetPixel(2, 0, new RgbaColor(200, 200, 200, 255));
        image.SetPixel(3, 0, new RgbaColor(255, 255, 255, 1));

        RasterImage decoded = DecodeSingle(new PngCodec(), Encode(new PngCodec(), image));
        for (int x = 0; x < 4; x++)
        {
            Assert.Equal(image.GetPixel(x, 0), decoded.GetPixel(x, 0));
        }
    }

    // ---------------------------------------------------------------- TIFF

    [Theory]
    [InlineData(PixelFormat.Gray16, 1, 16, 1)]
    [InlineData(PixelFormat.Rgb48, 3, 16, 2)]
    [InlineData(PixelFormat.Rgba64, 4, 16, 2)]
    [InlineData(PixelFormat.GrayAlpha16, 2, 8, 1)]
    public void Tiff_Writes_The_Native_Sample_Layout(PixelFormat format, int samplesPerPixel, int bitsPerSample, int photometric)
    {
        byte[] tiff = Encode(new TiffCodec(), Pattern(6, 4, format));
        Dictionary<ushort, (ushort Type, uint Count, uint Value)> tags = ReadFirstIfd(tiff);
        Assert.Equal((uint)samplesPerPixel, tags[277].Value);
        Assert.Equal((uint)photometric, tags[262].Value);
        uint bits = tags[258].Count <= 2 ? tags[258].Value : BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan((int)tags[258].Value));
        Assert.Equal((uint)bitsPerSample, bits);
        Assert.Equal(format.HasAlpha(), tags.ContainsKey(338)); // ExtraSamples
    }

    [Theory]
    [InlineData(PixelFormat.Gray16)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Rgba64)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.Bgr24)]
    public void Tiff_Round_Trips_Within_8_Bit_Precision(PixelFormat format)
    {
        RasterImage image = format.Is16Bit() ? Deep(17, 6, format) : Pattern(17, 6, format);
        foreach (TiffCompression compression in new[] { TiffCompression.None, TiffCompression.Lzw, TiffCompression.Deflate, TiffCompression.PackBits })
        {
            byte[] tiff = Encode(new TiffCodec(compression: compression), image);
            RasterImage decoded = DecodeSingle(new TiffCodec(), tiff);
            RasterImage reference = image.ConvertTo(decoded.Format.HasAlpha() ? PixelFormat.Rgba32 : PixelFormat.Rgb24);
            RasterImage actual = decoded.ConvertTo(reference.Format);
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    AssertColorNear(reference.GetPixel(x, y), actual.GetPixel(x, y), 1);
                }
            }
        }
    }

    // ---------------------------------------------------------------- BMP

    [Fact]
    public void Bmp_Writes_Bgr_Rows_Directly()
    {
        RasterImage bgra = Pattern(5, 3, PixelFormat.Bgra32);
        RasterImage bgr = Pattern(5, 3, PixelFormat.Bgr24);

        AssertSameImage(bgra.ConvertTo(PixelFormat.Rgba32), DecodeSingle(new BmpCodec(), Encode(new BmpCodec(), bgra)).ConvertTo(PixelFormat.Rgba32));
        AssertSameImage(bgr.ConvertTo(PixelFormat.Rgb24), DecodeSingle(new BmpCodec(), Encode(new BmpCodec(), bgr)).ConvertTo(PixelFormat.Rgb24));

        // Same bytes as encoding the equivalent RGB layouts.
        Assert.Equal(Encode(new BmpCodec(), bgra.ConvertTo(PixelFormat.Rgba32)), Encode(new BmpCodec(), bgra));
        Assert.Equal(Encode(new BmpCodec(), bgr.ConvertTo(PixelFormat.Rgb24)), Encode(new BmpCodec(), bgr));
    }

    // ---------------------------------------------------------------- ICC

    [Theory]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.Bgr24)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Rgba64)]
    public void Icc_Conversion_Keeps_The_Rgb_Formats(PixelFormat format)
    {
        RasterImage image = Pattern(8, 5, format).WithIccProfile(IccTestProfiles.DisplayP3());
        Assert.True(IccColorConverter.TryConvertToSrgb(image, out RasterImage converted));
        Assert.Equal(format, converted.Format);
        Assert.False(converted.HasIccProfile);

        RasterImage viaRgba = IccColorConverter.ConvertToSrgb(Pattern(8, 5, PixelFormat.Rgba32).WithIccProfile(IccTestProfiles.DisplayP3()));
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                RgbaColor expected = viaRgba.GetPixel(x, y);
                AssertColorNear(format.HasAlpha() ? expected : expected with { A = 255 }, converted.GetPixel(x, y), 1);
            }
        }

        // An sRGB profile is (nearly) the identity.
        RasterImage srgb = IccColorConverter.ConvertToSrgb(Pattern(8, 5, format).WithIccProfile(IccTestProfiles.Srgb()));
        Assert.True(MeanAbsoluteError(Pattern(8, 5, format), srgb) < 1.0);
    }

    [Theory]
    [InlineData(PixelFormat.Gray16)]
    [InlineData(PixelFormat.GrayAlpha16)]
    public void Icc_Conversion_Keeps_The_Gray_Formats(PixelFormat format)
    {
        RasterImage image = Pattern(8, 5, format).WithIccProfile(IccTestProfiles.GrayGamma(1.8));
        Assert.True(IccColorConverter.TryConvertToSrgb(image, out RasterImage converted));
        Assert.Equal(format, converted.Format);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                RgbaColor source = image.GetPixel(x, y);
                byte gray = IccTestProfiles.ReferenceGray(v => Math.Pow(v, 1.8), source.R);
                RgbaColor actual = converted.GetPixel(x, y);
                Assert.InRange(actual.R, gray - 1, gray + 1);
                Assert.Equal(source.A, actual.A);
            }
        }

        // An RGB profile on a gray image does not match: nothing is converted.
        Assert.False(IccColorConverter.TryConvertToSrgb(Pattern(4, 4, format).WithIccProfile(IccTestProfiles.Srgb()), out _));
        Assert.False(IccColorConverter.TryConvertToSrgb(Pattern(4, 4, PixelFormat.Rgb48).WithIccProfile(IccTestProfiles.GrayGamma(2.2)), out _));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Gray16)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Bgra32)]
    public void Png_And_Tiff_Embed_The_Icc_Profile_Of_Every_Format(PixelFormat format)
    {
        byte[] profile = format.IsGrayFamily() ? IccTestProfiles.GrayGamma(2.2) : IccTestProfiles.Srgb();
        RasterImage image = Pattern(6, 4, format).WithIccProfile(profile);
        foreach (IFormatCodec codec in new IFormatCodec[] { new PngCodec(), new TiffCodec() })
        {
            RasterImage decoded = DecodeSingle(codec, Encode(codec, image));
            if (decoded.Format.IsGrayFamily() == format.IsGrayFamily())
            {
                Assert.Equal(profile, decoded.IccProfile.ToArray());
            }
            else
            {
                // Gray + alpha decodes to RGBA: the gray profile is applied (to sRGB) instead of attached, so the
                // pixels differ from decoding the same samples without a profile.
                Assert.False(decoded.HasIccProfile);
                RasterImage untagged = DecodeSingle(codec, Encode(codec, Pattern(6, 4, format)));
                Assert.True(MeanAbsoluteError(untagged, decoded) > 1);
            }
        }
    }

    // ---------------------------------------------------------------- Review regressions

    /// <summary>A linear (gamma 1) gray profile: the gray value is the luminance, encoded to sRGB on conversion.</summary>
    private static readonly byte[] LinearGray = IccTestProfiles.GrayGamma(1.0);

    /// <summary>The 16-bit sRGB encoding of a linear 16-bit gray value, at full precision.</summary>
    private static int LinearToSrgb16(int value) => (int)Math.Round(IccTestProfiles.SrgbEncode(value / 65535.0) * 65535);

    /// <summary>Inserts an <c>iCCP</c> chunk carrying <paramref name="profile"/> right after <c>IHDR</c>.</summary>
    private static byte[] WithIccp(byte[] png, byte[] profile)
    {
        byte[] compressed = Zlib(profile);
        byte[] body = [.. "icc\0"u8, 0, .. compressed];
        byte[] chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        "iCCP"u8.CopyTo(chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        const int AfterIhdr = 8 + 12 + 13;
        byte[] result = [.. png.AsSpan(0, AfterIhdr), .. chunk, .. png.AsSpan(AfterIhdr)];
        FixPngCrcs(result);
        return result;
    }

    [Fact]
    public void Png_16_Bit_Gray_Alpha_With_Gray_Profile_Is_Converted_At_16_Bits_When_Preserving_Depth()
    {
        // Gray + alpha, 16-bit: gray 32768 (linear 0.5) → sRGB ≈ 0.7354; alpha samples kept bit-exactly.
        int[] alphas = [1, 12345, 32768, 65535];
        byte[] png = WithIccp(PngTestWriter.Write(4, 1, 4, 16, (x, _) => [32768, alphas[x]]), LinearGray);

        RasterImage image = DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, png);
        Assert.Equal(PixelFormat.Rgba64, image.Format);
        Assert.False(image.HasIccProfile); // applied, not attached: a gray profile cannot describe RGB pixels
        int expected = LinearToSrgb16(32768);
        for (int x = 0; x < 4; x++)
        {
            Rgba64Color pixel = image.GetPixel64(x, 0);
            Assert.InRange(pixel.R, expected - 2, expected + 2);
            Assert.Equal(pixel.R, pixel.G);
            Assert.Equal(pixel.R, pixel.B);
            Assert.Equal(alphas[x], pixel.A);
        }

        // The default (8-bit) decode applies the same curve at 8 bits.
        RasterImage narrow = DecodeSingle(new PngCodec(), png);
        Assert.Equal(PixelFormat.Rgba32, narrow.Format);
        Assert.InRange(narrow.GetPixel(0, 0).R, 187, 188);
    }

    [Fact]
    public void Png_16_Bit_Gray_Alpha_With_Nonlinear_Gray_Profile_Evaluates_Exact_Curve_Near_Zero()
    {
        // Gamma 0.5 is steep near 0: a 1,024-point resampled LUT would severely underestimate gray sample 4 (~1653),
        // whereas evaluating the exact ICC curve yields ~5552.
        byte[] gammaHalf = IccTestProfiles.GrayGamma(0.5);
        byte[] png = WithIccp(PngTestWriter.Write(2, 1, 4, 16, (x, _) => [x == 0 ? 4 : 64, 50000]), gammaHalf);

        RasterImage image = DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, png);
        Assert.Equal(PixelFormat.Rgba64, image.Format);
        Assert.False(image.HasIccProfile);

        int expected4 = (int)Math.Round(IccTestProfiles.SrgbEncode(Math.Pow(4.0 / 65535.0, 0.5)) * 65535.0);
        int expected64 = (int)Math.Round(IccTestProfiles.SrgbEncode(Math.Pow(64.0 / 65535.0, 0.5)) * 65535.0);

        Rgba64Color p0 = image.GetPixel64(0, 0);
        Assert.InRange(p0.R, expected4 - 2, expected4 + 2);
        Assert.Equal(p0.R, p0.G);
        Assert.Equal(p0.R, p0.B);
        Assert.Equal(50000, p0.A);

        Rgba64Color p1 = image.GetPixel64(1, 0);
        Assert.InRange(p1.R, expected64 - 2, expected64 + 2);
        Assert.Equal(50000, p1.A);
    }

    [Fact]
    public void Png_16_Bit_Gray_With_Trns_And_Gray_Profile_Is_Converted_At_16_Bits_When_Preserving_Depth()
    {
        byte[] trns = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(trns, 1000);
        byte[] png = WithIccp(PngTestWriter.Write(3, 1, 0, 16, (x, _) => [x == 1 ? 1000 : 32768], transparency: trns), LinearGray);

        RasterImage image = DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, png);
        Assert.Equal(PixelFormat.Rgba64, image.Format);
        int expected = LinearToSrgb16(32768);
        Assert.InRange(image.GetPixel64(0, 0).R, expected - 2, expected + 2);
        Assert.Equal(65535, image.GetPixel64(0, 0).A);
        Assert.Equal(0, image.GetPixel64(1, 0).A);
        Assert.Equal(image.GetPixel64(0, 0), image.GetPixel64(2, 0));
    }

    [Theory]
    [InlineData(0, false, PixelFormat.Gray16, PixelFormat.Gray8)]
    [InlineData(0, true, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(2, false, PixelFormat.Rgb48, PixelFormat.Rgb24)]
    [InlineData(2, true, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(4, false, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(6, false, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    public async Task Png_Identify_Reports_The_Format_Decode_Returns(int colorType, bool trns, PixelFormat preserved, PixelFormat narrow)
    {
        byte[] png = SixteenBitPng(colorType, trns);
        foreach ((PngCodec codec, PixelFormat expected) in new[] { (new PngCodec { PreserveHighBitDepth = true }, preserved), (new PngCodec(), narrow) })
        {
            Assert.Equal(expected, DecodeSingle(codec, png).Format);
            Assert.Equal(expected, (await codec.IdentifyAsync(new MemoryStream(png))).PixelFormat);
        }
    }

    [Theory]
    [InlineData(0, false, PixelFormat.Gray16, PixelFormat.Gray8)]
    [InlineData(0, true, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(2, false, PixelFormat.Rgb48, PixelFormat.Rgb24)]
    [InlineData(2, true, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(4, false, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(6, false, PixelFormat.Rgba64, PixelFormat.Rgba32)]
    public void Png_Identify_Sync_Reports_The_Format_Decode_Returns(int colorType, bool trns, PixelFormat preserved, PixelFormat narrow)
    {
        byte[] png = SixteenBitPng(colorType, trns);
        Assert.Equal(preserved, new PngCodec { PreserveHighBitDepth = true }.Identify(new MemoryStream(png)).PixelFormat);
        Assert.Equal(narrow, new PngCodec().Identify(new MemoryStream(png)).PixelFormat);
    }

    private static byte[] SixteenBitPng(int colorType, bool trns)
    {
        int channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        byte[]? key = trns ? new byte[channels * 2] : null;
        return PngTestWriter.Write(3, 2, (byte)colorType, 16, (x, y) => Enumerable.Repeat((x * 20000) + y + 1, channels).ToArray(), transparency: key);
    }

    [Fact]
    public void Icc_Conversion_Of_Rgba64_Keeps_16_Bit_Alpha_Exactly()
    {
        ushort[] alphas = [1, 12345, 32768, 65534, 65535];
        var image = new RasterImage(alphas.Length, 1, PixelFormat.Rgba64);
        for (int x = 0; x < alphas.Length; x++)
        {
            image.SetPixel64(x, 0, new Rgba64Color(40000, 20000, 9000, alphas[x]));
        }

        RasterImage converted = IccColorConverter.ConvertToSrgb(image.WithIccProfile(IccTestProfiles.DisplayP3()));
        Assert.Equal(PixelFormat.Rgba64, converted.Format);
        Assert.False(converted.HasIccProfile);
        for (int x = 0; x < alphas.Length; x++)
        {
            Assert.Equal(alphas[x], converted.GetPixel64(x, 0).A);
            Assert.NotEqual(40000, converted.GetPixel64(x, 0).R); // the colors were converted
        }
    }

    [Fact]
    public void Jpeg_Encodes_GrayAlpha16_As_One_Gray_Component_Keeping_Its_Gray_Profile()
    {
        var image = new RasterImage(16, 8, PixelFormat.GrayAlpha16);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                image.SetPixel(x, y, new RgbaColor(100, 100, 100, (byte)(x < 8 ? 255 : 0)));
            }
        }

        byte[] jpeg = Encode(new JpegCodec(), image.WithIccProfile(LinearGray));
        int sof = jpeg.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]);
        Assert.True(sof > 0);
        Assert.Equal(1, jpeg[sof + 9]); // Nf: one component

        RasterImage decoded = DecodeSingle(new JpegCodec(), jpeg);
        Assert.Equal(PixelFormat.Gray8, decoded.Format);
        Assert.Equal(LinearGray, decoded.IccProfile.ToArray());
        Assert.InRange(decoded.GetPixel(2, 4).R, 97, 103); // opaque gray
        Assert.InRange(decoded.GetPixel(13, 4).R, 250, 255); // transparent → white

        // Same bytes as compositing onto white in gray first.
        var flattened = new RasterImage(16, 8, PixelFormat.Gray8);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                flattened.SetPixel(x, y, x < 8 ? new RgbaColor(100, 100, 100) : RgbaColor.White);
            }
        }

        Assert.Equal(Encode(new JpegCodec(), flattened.WithIccProfile(LinearGray)), Encode(new JpegCodec(), image.WithIccProfile(LinearGray)));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(6, false)]
    public void Png_Adam7_16_Bit_Decodes_Like_The_Progressive_Layout(int colorType, bool trns)
    {
        int channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        int[] Sample(int x, int y) => Enumerable.Range(0, channels).Select(c => ((x * 4099) + (y * 257) + (c * 13001)) & 0xFFFF).ToArray();
        byte[]? key = null;
        if (trns)
        {
            key = new byte[channels * 2];
            int[] keyed = Sample(3, 2);
            for (int c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(key.AsSpan(c * 2), (ushort)keyed[c]);
            }
        }

        const int W = 11, H = 9; // not multiples of 8: partial Adam7 passes
        byte[] interlaced = PngTestWriter.Write(W, H, (byte)colorType, 16, Sample, interlaced: true, transparency: key);
        byte[] progressive = PngTestWriter.Write(W, H, (byte)colorType, 16, Sample, transparency: key);
        foreach (PngCodec codec in new[] { new PngCodec { PreserveHighBitDepth = true }, new PngCodec() })
        {
            RasterImage a = DecodeSingle(codec, interlaced);
            RasterImage b = DecodeSingle(codec, progressive);
            Assert.Equal(b.Format, a.Format);
            AssertSame64(b, a);
        }

        RasterImage exact = DecodeSingle(new PngCodec { PreserveHighBitDepth = true }, interlaced);
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int[] s = Sample(x, y);
                Rgba64Color p = exact.GetPixel64(x, y);
                Rgba64Color expected = colorType switch
                {
                    0 => new Rgba64Color((ushort)s[0], (ushort)s[0], (ushort)s[0], 65535),
                    2 => new Rgba64Color((ushort)s[0], (ushort)s[1], (ushort)s[2], 65535),
                    4 => new Rgba64Color((ushort)s[0], (ushort)s[0], (ushort)s[0], (ushort)s[1]),
                    _ => new Rgba64Color((ushort)s[0], (ushort)s[1], (ushort)s[2], (ushort)s[3]),
                };
                if (trns && (x, y) == (3, 2))
                {
                    expected = expected with { A = 0 };
                }

                Assert.Equal(expected, p);
            }
        }
    }

    [Theory]
    [InlineData(PixelFormat.Gray16, 1, 16, false)]
    [InlineData(PixelFormat.Rgb48, 3, 16, false)]
    [InlineData(PixelFormat.Rgba64, 4, 16, true)]
    [InlineData(PixelFormat.GrayAlpha16, 2, 8, true)]
    [InlineData(PixelFormat.Bgra32, 4, 8, true)]
    [InlineData(PixelFormat.Bgr24, 3, 8, false)]
    public void Tiff_Uncompressed_Writes_Native_BitsPerSample_And_ExtraSamples(PixelFormat format, int samplesPerPixel, int bitsPerSample, bool alpha)
    {
        RasterImage image = format.Is16Bit() ? Deep(6, 4, format) : Pattern(6, 4, format);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), image);
        Dictionary<ushort, (ushort Type, uint Count, uint Value)> tags = ReadFirstIfd(tiff);
        Assert.Equal(1u, tags[259].Value); // Compression: none
        Assert.Equal((uint)samplesPerPixel, tags[277].Value);
        Assert.Equal((uint)samplesPerPixel, tags[258].Count);
        int bitsOffset = tags[258].Count <= 2 ? EntryValueOffset(tiff, 258) : (int)tags[258].Value; // inline when they fit
        for (int i = 0; i < samplesPerPixel; i++)
        {
            Assert.Equal(bitsPerSample, BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(bitsOffset + (i * 2))));
        }

        Assert.Equal(alpha, tags.ContainsKey(338));
        if (alpha)
        {
            Assert.Equal((1u, 2u), (tags[338].Count, tags[338].Value)); // one unassociated alpha sample
        }

        // The strip is the raw samples: size = width × height × bytes per pixel.
        Assert.Equal((uint)(6 * 4 * samplesPerPixel * bitsPerSample / 8), tags[279].Value);
        RasterImage decoded = DecodeSingle(new TiffCodec(), tiff);
        AssertSameIgnoringHiddenColor(image.ConvertTo(alpha ? PixelFormat.Rgba32 : PixelFormat.Rgb24), decoded.ConvertTo(alpha ? PixelFormat.Rgba32 : PixelFormat.Rgb24), 1);

        static int EntryValueOffset(byte[] data, ushort tag)
        {
            int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(ifd));
            for (int i = 0; i < count; i++)
            {
                int entry = ifd + 2 + (i * 12);
                if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(entry)) == tag)
                {
                    return entry + 8;
                }
            }

            throw new Xunit.Sdk.XunitException($"no tag {tag}");
        }
    }

    public static TheoryData<TiffCompression, PixelFormat> CcittAndFormats
    {
        get
        {
            var data = new TheoryData<TiffCompression, PixelFormat>();
            foreach (TiffCompression compression in new[] { TiffCompression.CcittRle, TiffCompression.CcittGroup3, TiffCompression.CcittGroup4 })
            {
                foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
                {
                    data.Add(compression, format);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(CcittAndFormats))]
    public void Tiff_Ccitt_Encodes_Every_Format_As_The_Thresholded_Page(TiffCompression compression, PixelFormat format)
    {
        RasterImage image = format.Is16Bit() ? Deep(45, 23, format) : Pattern(45, 23, format, 300, 200);
        byte[] tiff = Encode(new TiffCodec(compression: compression), image);
        Dictionary<ushort, (ushort Type, uint Count, uint Value)> tags = ReadFirstIfd(tiff);
        Assert.Equal((uint)compression, tags[259].Value);
        Assert.Equal(1u, tags[258].Value);
        Assert.Equal(1u, tags[277].Value);

        RasterImage decoded = DecodeSingle(new TiffCodec(), tiff);
        Assert.Equal(PixelFormat.Mono1, decoded.Format);
        AssertSameImage(OverWhite(image).ConvertTo(PixelFormat.Mono1), decoded);
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>A pattern using all 16 bits of every sample (including the low byte).</summary>
    private static RasterImage Deep(int width, int height, PixelFormat format)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel64(x, y, new Rgba64Color(
                    (ushort)((x * 2971) + (y * 113)),
                    (ushort)((x * 61) ^ (y * 40009)),
                    (ushort)((x + y) * 3331),
                    (ushort)(65535 - (x * 1777) - (y * 7))));
            }
        }

        return image;
    }

    private static void AssertSame64(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Assert.Equal(expected.GetPixel64(x, y), actual.GetPixel64(x, y));
            }
        }
    }

    /// <summary>Equal pixels, except that the color of a fully transparent pixel is not compared.</summary>
    private static void AssertSameIgnoringHiddenColor(RasterImage expected, RasterImage actual, int tolerance = 0)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                RgbaColor a = actual.GetPixel(x, y);
                Assert.InRange(a.A, e.A - tolerance, e.A + tolerance);
                if (e.A != 0)
                {
                    AssertColorNear(e, a, tolerance);
                }
            }
        }
    }

    /// <summary>The tags of the first IFD of a little-endian TIFF: (type, count, value or offset).</summary>
    private static Dictionary<ushort, (ushort Type, uint Count, uint Value)> ReadFirstIfd(byte[] tiff)
    {
        Assert.Equal((byte)'I', tiff[0]);
        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(ifd));
        var tags = new Dictionary<ushort, (ushort, uint, uint)>();
        for (int i = 0; i < count; i++)
        {
            Span<byte> entry = tiff.AsSpan(ifd + 2 + (i * 12), 12);
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            uint value = type == 3 && n <= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            tags[tag] = (type, n, value);
        }

        return tags;
    }
}
