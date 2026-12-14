using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.IccTestProfiles;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// ICC profile parsing, Matrix/TRC → sRGB conversion accuracy (against an independent reference), <see cref="RasterImage"/>
/// profile metadata, and profile preservation through the PNG, JPEG and TIFF codecs.
/// </summary>
public sealed class IccProfileTests
{
    // ---- Parsing ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Parse_Srgb_Profile_Exposes_Header_And_Matrix_Trc_Metadata()
    {
        IccProfile profile = IccProfile.Parse(Srgb());

        Assert.Equal(4, profile.VersionMajor);
        Assert.Equal(3, profile.VersionMinor);
        Assert.Equal(IccProfileClass.Display, profile.DeviceClass);
        Assert.Equal(IccColorSpace.Rgb, profile.ColorSpace);
        Assert.Equal(IccPcs.Xyz, profile.ProfileConnectionSpace);
        Assert.Equal(0.9642, profile.Illuminant.X, 3);
        Assert.Equal(1.0, profile.Illuminant.Y, 3);
        Assert.Equal(0.8249, profile.Illuminant.Z, 3);
        Assert.True(profile.IsMatrixTrcRgb);
        Assert.False(profile.IsGrayTrc);
        Assert.True(profile.HasTag("rXYZ"));
        Assert.True(profile.HasTag("chad"));
        Assert.False(profile.HasTag("A2B0"));
        Assert.False(profile.HasTag("toolong"));
        Assert.Equal(9, profile.TagCount);
        Assert.NotNull(profile.MediaWhitePoint);
        Assert.Equal(9, profile.ChromaticAdaptation!.Count);

        // The D50-adapted sRGB colorants sum to the D50 white.
        IccXyz r = profile.RedColorant!.Value, g = profile.GreenColorant!.Value, b = profile.BlueColorant!.Value;
        Assert.Equal(0.9642, r.X + g.X + b.X, 3);
        Assert.Equal(1.0, r.Y + g.Y + b.Y, 3);
        Assert.Equal(0.8249, r.Z + g.Z + b.Z, 3);
    }

    [Fact]
    public void Parse_Gray_Profile_And_Pixel_Format_Matching()
    {
        IccProfile gray = IccProfile.Parse(GrayGamma(2.2));
        IccProfile rgb = IccProfile.Parse(Srgb());

        Assert.Equal(IccColorSpace.Gray, gray.ColorSpace);
        Assert.True(gray.IsGrayTrc);
        Assert.False(gray.IsMatrixTrcRgb);
        Assert.True(gray.MatchesPixelFormat(PixelFormat.Gray8));
        Assert.True(gray.MatchesPixelFormat(PixelFormat.Mono1));
        Assert.False(gray.MatchesPixelFormat(PixelFormat.Rgb24));
        Assert.True(rgb.MatchesPixelFormat(PixelFormat.Rgb24));
        Assert.True(rgb.MatchesPixelFormat(PixelFormat.Rgba32));
        Assert.False(rgb.MatchesPixelFormat(PixelFormat.Gray8));
        Assert.Equal(IccColorSpace.Gray, IccProfile.ReadColorSpace(GrayGamma(1.0)));
        Assert.Equal(IccColorSpace.Cmyk, IccProfile.ReadColorSpace(Cmyk()));
        Assert.Equal(IccColorSpace.Unknown, IccProfile.ReadColorSpace(new byte[64]));
    }

    [Fact]
    public void Parse_V2_Profile_With_Gamma_Curves()
    {
        IccProfile profile = IccProfile.Parse(RgbWithCurve(CurvGamma(1.8), version: 2));
        Assert.Equal(2, profile.VersionMajor);
        Assert.Equal(1, profile.VersionMinor);
        Assert.True(profile.IsMatrixTrcRgb);
    }

    [Fact]
    public void Clut_Only_And_Cmyk_Profiles_Parse_But_Are_Not_Matrix_Trc()
    {
        IccProfile clut = IccProfile.Parse(ClutOnlyRgb());
        Assert.Equal(IccColorSpace.Rgb, clut.ColorSpace);
        Assert.Equal(IccPcs.Lab, clut.ProfileConnectionSpace);
        Assert.Equal(IccProfileClass.Output, clut.DeviceClass);
        Assert.True(clut.HasTag("A2B0"));
        Assert.False(clut.IsMatrixTrcRgb);

        IccProfile cmyk = IccProfile.Parse(Cmyk());
        Assert.False(cmyk.IsMatrixTrcRgb);
        Assert.False(cmyk.IsGrayTrc);
        Assert.False(cmyk.MatchesPixelFormat(PixelFormat.Rgb24));
    }

    public static TheoryData<string> MalformedProfiles() =>
    [
        "too-short", "no-acsp", "size-too-large", "size-too-small", "tag-out-of-bounds", "tag-before-header", "too-many-tags", "table-truncated",
    ];

    [Theory]
    [MemberData(nameof(MalformedProfiles))]
    public void Malformed_Profiles_Are_Rejected(string kind)
    {
        byte[] data = Srgb();
        switch (kind)
        {
            case "too-short":
                data = data[..100];
                break;
            case "no-acsp":
                data[36] = (byte)'x';
                break;
            case "size-too-large":
                BinaryPrimitives.WriteUInt32BigEndian(data, (uint)data.Length + 1);
                break;
            case "size-too-small":
                BinaryPrimitives.WriteUInt32BigEndian(data, 100);
                break;
            case "tag-out-of-bounds":
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(132 + 8), uint.MaxValue); // size of the first tag
                break;
            case "tag-before-header":
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(132 + 4), 8); // offset of the first tag
                break;
            case "too-many-tags":
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(128), IccProfile.MaxTagCount + 1);
                break;
            default:
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(128), 1000);
                break;
        }

        Assert.False(IccProfile.TryParse(data, out IccProfile? profile));
        Assert.Null(profile);
        Assert.Throws<ImageCodecException>(() => IccProfile.Parse(data));
    }

    [Fact]
    public void Malformed_Required_Tag_Makes_Profile_Unsupported_Instead_Of_Invalid()
    {
        byte[] curve = Curv([1, 2, 3]);
        BinaryPrimitives.WriteUInt32BigEndian(curve.AsSpan(8), 1_000_000); // the table runs past the tag
        IccProfile profile = IccProfile.Parse(RgbWithCurve(curve));
        Assert.False(profile.IsMatrixTrcRgb);
        Assert.False(IccColorConverter.TryConvertToSrgb(WithProfile(Pattern(4, 4, PixelFormat.Rgb24), RgbWithCurve(curve)), out _));
    }

    // ---- Conversion accuracy ----------------------------------------------------------------------------------------

    [Fact]
    public void Srgb_Profile_Converts_As_Near_Identity_Within_One_Lsb()
    {
        RasterImage source = ColorGrid(PixelFormat.Rgb24, step: 15);
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(source, Srgb()));

        Assert.False(converted.HasIccProfile);
        AssertWithin(source, converted, tolerance: 1);
    }

    [Fact]
    public void Display_P3_Profile_Matches_Reference_And_Shifts_Saturated_Colors()
    {
        RasterImage source = ColorGrid(PixelFormat.Rgb24, step: 17);
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(source, DisplayP3()));

        int maxShift = 0;
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                RgbaColor s = source.GetPixel(x, y);
                RgbaColor c = converted.GetPixel(x, y);
                (byte r, byte g, byte b) = ReferenceRgb(P3ToXyzD65, SrgbDecode, s.R, s.G, s.B);
                AssertNear((r, g, b), c, 1, $"P3 {s}");
                maxShift = Math.Max(maxShift, Math.Max(Math.Abs(c.R - s.R), Math.Max(Math.Abs(c.G - s.G), Math.Abs(c.B - s.B))));
            }
        }

        Assert.True(maxShift >= 20, $"a wide-gamut profile must shift saturated colors measurably (max shift {maxShift})");

        // A specific saturated color becomes more saturated in sRGB, neutral gray stays neutral, white stays white.
        RgbaColor red = Convert1(DisplayP3(), 200, 60, 60);
        Assert.True(red.R > 210 && red.G < 50 && red.B < 55, $"P3 (200,60,60) → {red}");
        AssertNear((128, 128, 128), Convert1(DisplayP3(), 128, 128, 128), 1, "gray");
        AssertNear((255, 255, 255), Convert1(DisplayP3(), 255, 255, 255), 1, "white");

        // Deterministic: converting twice gives identical bytes.
        RasterImage again = IccColorConverter.ConvertToSrgb(WithProfile(source, DisplayP3()));
        Assert.True(converted.ReadOnlyData.SequenceEqual(again.ReadOnlyData));
    }

    [Fact]
    public void Rgba32_Conversion_Preserves_Alpha_Exactly()
    {
        RasterImage source = Pattern(37, 23, PixelFormat.Rgba32);
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(source, DisplayP3()));

        Assert.Equal(PixelFormat.Rgba32, converted.Format);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                Assert.Equal(source.GetPixel(x, y).A, converted.GetPixel(x, y).A);
            }
        }
    }

    [Fact]
    public void Gray_Gamma_2_8_Profile_Matches_Reference()
    {
        RasterImage source = GrayRamp();
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(source, GrayGamma(2.8)));

        Assert.Equal(PixelFormat.Gray8, converted.Format);
        Assert.False(converted.HasIccProfile);
        for (int v = 0; v < 256; v++)
        {
            byte expected = ReferenceGray(x => Math.Pow(x, 2.8), (byte)v);
            Assert.InRange(converted.GetReadOnlyRowSpan(0)[v], expected - 1, expected + 1);
        }

        Assert.Equal(0, converted.GetReadOnlyRowSpan(0)[0]);
        Assert.Equal(255, converted.GetReadOnlyRowSpan(0)[255]);
        Assert.True(converted.GetReadOnlyRowSpan(0)[128] < 115, "gamma 2.8 is darker than the sRGB curve in the midtones");
    }

    public static TheoryData<int, double[]> ParametricCurves() => new()
    {
        { 0, [2.2] },
        { 1, [2.0, 1.1, -0.1] },
        { 2, [1.8, 1.05, -0.05, 0.02] },
        { 3, SrgbParameters },
        { 4, [2.4, 0.9, 0.08, 0.1, 0.1, 0.01, 0.005] },
    };

    [Theory]
    [MemberData(nameof(ParametricCurves))]
    public void Parametric_Curve_Types_0_To_4_Match_Their_Definitions(int function, double[] parameters)
    {
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(GrayRamp(), Gray(Para(function, parameters))));
        for (int v = 0; v < 256; v++)
        {
            byte expected = ReferenceGray(x => ParametricReference(function, parameters, x), (byte)v);
            Assert.InRange(converted.GetReadOnlyRowSpan(0)[v], expected - 1, expected + 1);
        }
    }

    [Fact]
    public void Curv_Lut_Is_Interpolated_Linearly()
    {
        double[] points = [0, 0.1, 0.3, 0.6, 1.0];
        ushort[] table = Array.ConvertAll(points, p => (ushort)Math.Round(p * 65535));
        RasterImage converted = IccColorConverter.ConvertToSrgb(WithProfile(GrayRamp(), Gray(Curv(table))));

        for (int v = 0; v < 256; v++)
        {
            double position = v / 255.0 * (points.Length - 1);
            int i = Math.Min((int)position, points.Length - 2);
            double linear = points[i] + ((position - i) * (points[i + 1] - points[i]));
            byte expected = ToByte(SrgbEncode(linear));
            Assert.InRange(converted.GetReadOnlyRowSpan(0)[v], expected - 1, expected + 1);
        }
    }

    [Fact]
    public void Curv_Identity_And_Lab_Pcs_Gray_Profiles_Convert()
    {
        // Identity curve: the gray value is linear light, so sRGB encoding brightens it.
        RasterImage linear = IccColorConverter.ConvertToSrgb(WithProfile(GrayRamp(), Gray(CurvIdentity())));
        Assert.Equal(ToByte(SrgbEncode(64 / 255.0)), linear.GetReadOnlyRowSpan(0)[64]);

        // Lab PCS: the curve gives L*/100; identity means L* = 100 * value.
        RasterImage lab = IccColorConverter.ConvertToSrgb(WithProfile(GrayRamp(), Gray(CurvIdentity(), pcs: "Lab ")));
        double l = 50.0;
        double fy = (l + 16) / 116;
        Assert.InRange(lab.GetReadOnlyRowSpan(0)[(int)Math.Round(l / 100 * 255)], ToByte(SrgbEncode(fy * fy * fy)) - 1, ToByte(SrgbEncode(fy * fy * fy)) + 2);
    }

    [Fact]
    public void Conversion_Falls_Back_Without_Throwing()
    {
        RasterImage plain = Pattern(8, 8, PixelFormat.Rgb24);
        Assert.Same(plain, IccColorConverter.ConvertToSrgb(plain));
        Assert.False(IccColorConverter.TryConvertToSrgb(plain, out RasterImage same));
        Assert.Same(plain, same);

        RasterImage clut = WithProfile(plain, ClutOnlyRgb());
        Assert.False(IccColorConverter.TryConvertToSrgb(clut, out RasterImage unchanged));
        Assert.Same(clut, unchanged);
        Assert.True(unchanged.HasIccProfile);

        RasterImage garbage = plain.WithIccProfile([1, 2, 3, 4, 5]);
        Assert.Same(garbage, IccColorConverter.ConvertToSrgb(garbage));

        RasterImage mismatched = Pattern(8, 8, PixelFormat.Gray8).WithIccProfile(Srgb());
        Assert.False(IccColorConverter.TryConvertToSrgb(mismatched, out _));

        RasterImage mono = Pattern(8, 8, PixelFormat.Mono1).WithIccProfile(GrayGamma(2.2));
        Assert.False(IccColorConverter.TryConvertToSrgb(mono, out _));
    }

    // ---- RasterImage metadata ----------------------------------------------------------------------------------------

    [Fact]
    public void RasterImage_Icc_Profile_Is_Copied_Defensively()
    {
        byte[] profile = Srgb();
        RasterImage image = new RasterImage(4, 4, PixelFormat.Rgb24).WithIccProfile(profile);
        profile[0] ^= 0xFF;

        Assert.True(image.HasIccProfile);
        Assert.Equal(Srgb(), image.IccProfile.ToArray());

        byte[] copy = image.GetIccProfileBytes()!;
        copy[1] ^= 0xFF;
        Assert.Equal(Srgb(), image.IccProfile.ToArray());

        Assert.False(new RasterImage(4, 4, PixelFormat.Rgb24).HasIccProfile);
        Assert.Null(new RasterImage(4, 4, PixelFormat.Rgb24).GetIccProfileBytes());
        Assert.True(new RasterImage(4, 4, PixelFormat.Rgb24).IccProfile.IsEmpty);
        Assert.False(image.WithoutIccProfile().HasIccProfile);
        Assert.False(image.WithIccProfile([]).HasIccProfile);
    }

    [Fact]
    public void ConvertTo_Preserves_Profile_Within_Family_And_Drops_It_Across()
    {
        RasterImage rgba = Pattern(5, 5, PixelFormat.Rgba32).WithIccProfile(Srgb());
        Assert.Equal(Srgb(), rgba.ConvertTo(PixelFormat.Rgb24).IccProfile.ToArray());
        Assert.Equal(Srgb(), rgba.ConvertTo(PixelFormat.Rgb24).ConvertTo(PixelFormat.Rgba32).IccProfile.ToArray());
        Assert.Equal(Srgb(), rgba.ConvertTo(PixelFormat.Rgba32).IccProfile.ToArray());
        Assert.False(rgba.ConvertTo(PixelFormat.Gray8).HasIccProfile);
        Assert.False(rgba.ConvertTo(PixelFormat.Mono1).HasIccProfile);

        RasterImage gray = Pattern(5, 5, PixelFormat.Gray8).WithIccProfile(GrayGamma(2.2));
        Assert.True(gray.ConvertTo(PixelFormat.Gray8).HasIccProfile);
        Assert.True(gray.ConvertTo(PixelFormat.Mono1).HasIccProfile);
        Assert.False(gray.ConvertTo(PixelFormat.Rgb24).HasIccProfile);
        Assert.False(gray.ConvertTo(PixelFormat.Rgba32).HasIccProfile);
    }

    [Fact]
    public void Decode_Limit_For_Icc_Profiles_Is_Validated()
    {
        Assert.Equal(4 * 1024 * 1024, ImageDecodeLimits.Default.MaxIccProfileBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxIccProfileBytes = 0 });
        Assert.Equal(1000, (ImageDecodeLimits.Default with { MaxIccProfileBytes = 1000 }).MaxIccProfileBytes);
    }

    // ---- Codec round trips -------------------------------------------------------------------------------------------

    public static TheoryData<string, PixelFormat> CodecCases() => new()
    {
        { "png", PixelFormat.Rgb24 },
        { "png", PixelFormat.Rgba32 },
        { "png", PixelFormat.Gray8 },
        { "png", PixelFormat.Mono1 },
        { "jpeg", PixelFormat.Rgb24 },
        { "jpeg", PixelFormat.Gray8 },
        { "tiff", PixelFormat.Rgb24 },
        { "tiff", PixelFormat.Rgba32 },
        { "tiff", PixelFormat.Gray8 },
        { "tiff", PixelFormat.Mono1 },
    };

    [Theory]
    [MemberData(nameof(CodecCases))]
    public void Codecs_Round_Trip_A_Matching_Profile(string codecName, PixelFormat format)
    {
        byte[] profile = format is PixelFormat.Gray8 or PixelFormat.Mono1 ? GrayGamma(2.2) : DisplayP3();
        RasterImage source = WithProfile(Pattern(19, 13, format), profile);

        RasterImage decoded = RoundTrip(Codec(codecName), source);

        Assert.True(decoded.HasIccProfile, $"{codecName} {format} lost the profile");
        Assert.Equal(profile, decoded.IccProfile.ToArray());
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("tiff")]
    public void Codecs_Do_Not_Write_A_Mismatched_Profile(string codecName)
    {
        // An RGB profile cannot describe gray pixels (WithIccProfile stores whatever it is given).
        RasterImage gray = Pattern(9, 9, PixelFormat.Gray8).WithIccProfile(Srgb());
        Assert.False(RoundTrip(Codec(codecName), gray).HasIccProfile);

        RasterImage rgb = Pattern(9, 9, PixelFormat.Rgb24).WithIccProfile(Cmyk());
        Assert.False(RoundTrip(Codec(codecName), rgb).HasIccProfile);
    }

    [Fact]
    public void Png_Writes_Iccp_Before_Image_Data_And_Never_Srgb()
    {
        byte[] png = Encode(new PngCodec(), WithProfile(Pattern(8, 8, PixelFormat.Rgb24), Srgb()));
        List<string> chunks = PngChunks(png).Select(c => c.Type).ToList();
        Assert.Contains("iCCP", chunks);
        Assert.DoesNotContain("sRGB", chunks);
        Assert.True(chunks.IndexOf("iCCP") < chunks.IndexOf("IDAT"));
        Assert.Equal(1, chunks.Count(c => c == "iCCP"));
    }

    [Fact]
    public void Jpeg_Splits_A_Large_Profile_Over_Several_App2_Markers()
    {
        byte[] profile = RgbMatrixTrc(P3ToXyzD65, Para(3, SrgbParameters), paddingBytes: 150_000);
        Assert.True(profile.Length > 2 * JpegMaxChunk);

        byte[] jpeg = Encode(new JpegCodec(), WithProfile(Smooth(32, 32, PixelFormat.Rgb24), profile));
        List<byte[]> chunks = JpegIccSegments(jpeg);

        Assert.Equal(3, chunks.Count);
        for (int i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(i + 1, chunks[i][12]);
            Assert.Equal(3, chunks[i][13]);
            Assert.True(chunks[i].Length - 14 <= JpegMaxChunk);
        }

        RasterImage decoded = DecodeRaster(new JpegCodec(), jpeg);
        Assert.Equal(profile, decoded.IccProfile.ToArray());

        // Converting the decoded (lossy) image still works on the reassembled profile.
        Assert.True(IccColorConverter.TryConvertToSrgb(decoded, out _));
    }

    [Fact]
    public void Oversized_Profiles_Are_Ignored_By_Every_Decoder()
    {
        var tight = new ImageDecodeLimits { MaxIccProfileBytes = 500 };
        RasterImage source = WithProfile(Pattern(8, 8, PixelFormat.Rgb24), Srgb());
        Assert.True(Srgb().Length > 500);

        foreach (string name in new[] { "png", "jpeg", "tiff" })
        {
            byte[] encoded = Encode(Codec(name), source);
            RasterImage decoded = DecodeRaster(Codec(name, tight), encoded);
            Assert.False(decoded.HasIccProfile, name);
            Assert.True(DecodeRaster(Codec(name), encoded).HasIccProfile, name);
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    internal const int JpegMaxChunk = 65519;

    internal static IFormatCodec Codec(string name, ImageDecodeLimits? limits = null) => name switch
    {
        "png" => new PngCodec(limits),
        "jpeg" => new JpegCodec(limits),
        _ => new TiffCodec(limits),
    };

    internal static RasterImage WithProfile(RasterImage image, byte[] profile) => image.WithIccProfile(profile);

    internal static RasterImage RoundTrip(IFormatCodec codec, RasterImage image) => DecodeRaster(codec, Encode(codec, image));

    internal static RasterImage DecodeRaster(IFormatCodec codec, byte[] data)
    {
        using var stream = new MemoryStream(data);
        return codec.Decode(stream).Pages[0].RenderToRaster();
    }

    /// <summary>The chunks of a PNG file: type, body offset and body length.</summary>
    internal static List<(string Type, int Offset, int Length)> PngChunks(byte[] png)
    {
        var chunks = new List<(string, int, int)>();
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            chunks.Add((System.Text.Encoding.ASCII.GetString(png, pos + 4, 4), pos + 8, length));
            pos += 12 + length;
        }

        return chunks;
    }

    /// <summary>The payloads (after the length) of the <c>APP2 ICC_PROFILE</c> segments of a JPEG file, in file order.</summary>
    internal static List<byte[]> JpegIccSegments(byte[] jpeg) =>
        JpegSegments(jpeg).Where(s => s.Marker == 0xE2 && s.Payload.AsSpan().StartsWith("ICC_PROFILE\0"u8)).Select(s => s.Payload).ToList();

    /// <summary>The marker segments before SOS: marker code, start offset (of FF), total length and payload.</summary>
    internal static List<(byte Marker, int Start, int Length, byte[] Payload)> JpegSegments(byte[] jpeg)
    {
        var segments = new List<(byte, int, int, byte[])>();
        int pos = 2;
        while (pos + 4 <= jpeg.Length && jpeg[pos] == 0xFF)
        {
            byte marker = jpeg[pos + 1];
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(pos + 2));
            segments.Add((marker, pos, length + 2, jpeg.AsSpan(pos + 4, length - 2).ToArray()));
            if (marker == 0xDA)
            {
                break;
            }

            pos += 2 + length;
        }

        return segments;
    }

    private static RasterImage ColorGrid(PixelFormat format, int step)
    {
        int levels = (255 / step) + 1;
        var image = new RasterImage(levels * levels, levels, format);
        for (int b = 0; b < levels; b++)
        {
            for (int g = 0; g < levels; g++)
            {
                for (int r = 0; r < levels; r++)
                {
                    image.SetPixel((g * levels) + r, b, new RgbaColor((byte)(r * step), (byte)(g * step), (byte)(b * step)));
                }
            }
        }

        return image;
    }

    private static RasterImage GrayRamp()
    {
        var image = new RasterImage(256, 1, PixelFormat.Gray8);
        for (int v = 0; v < 256; v++)
        {
            image.GetRowSpan(0)[v] = (byte)v;
        }

        return image;
    }

    private static RgbaColor Convert1(byte[] profile, byte r, byte g, byte b)
    {
        var image = new RasterImage(1, 1, PixelFormat.Rgb24);
        image.SetPixel(0, 0, new RgbaColor(r, g, b));
        return IccColorConverter.ConvertToSrgb(image.WithIccProfile(profile)).GetPixel(0, 0);
    }

    private static void AssertNear((byte R, byte G, byte B) expected, RgbaColor actual, int tolerance, string what) =>
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance && Math.Abs(expected.B - actual.B) <= tolerance,
            $"{what}: expected {expected} ± {tolerance}, got {actual}");

    private static void AssertWithin(RasterImage expected, RasterImage actual, int tolerance)
    {
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                AssertNear((e.R, e.G, e.B), actual.GetPixel(x, y), tolerance, $"pixel ({x},{y})");
            }
        }
    }
}
