using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using Xunit;
using static DocuNet.Imaging.Tests.IccTestProfiles;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The row loops of the RGB ICC conversion: SIMD against scalar, and large images (converted with SIMD and in parallel)
/// against the same rows converted one by one (scalar, being small).
/// </summary>
public sealed class IccTransformTests
{
    private static readonly double[] AdobeRgbToXyzD65 =
    [
        0.5767309, 0.1855540, 0.1881852,
        0.2973769, 0.6273491, 0.0752741,
        0.0270343, 0.0706872, 0.9911085,
    ];

    public static TheoryData<string> Profiles() =>
        ["sRGB", "Display P3", "Adobe RGB", "table", "identity", "step", "offset", "huge", "negative", "zero"];

    [Theory]
    [MemberData(nameof(Profiles))]
    public void Simd_And_Scalar_Rows_Give_The_Same_Bytes(string name)
    {
        IccTransform transform = Transform(name);
        foreach (PixelFormat format in (PixelFormat[])[PixelFormat.Rgb24, PixelFormat.Rgba32])
        {
            // 1 x N and N x 1, below and above the size that is split across threads.
            foreach ((int width, int height) in ((int, int)[])[(1, 1), (2, 3), (1, 777), (777, 1), (640, 480), (1, 300_000), (300_000, 1), (20_000, 16)])
            {
                RasterImage source = Noise(width, height, format);
                AssertSame(Convert(transform, source, simd: false), Convert(transform, source, simd: true), $"{format} {width} x {height}");
            }
        }
    }

    [Fact]
    public void Simd_And_Scalar_Rows_Give_The_Same_Bytes_For_Every_Pair_Of_Channel_Values()
    {
        IccTransform transform = Transform("Display P3");
        var source = new RasterImage(256 * 9, 256, PixelFormat.Rgb24);
        for (int y = 0; y < 256; y++)
        {
            Span<byte> row = source.GetRowSpan(y);
            for (int x = 0; x < source.Width; x++)
            {
                // Every pair of two channels, with the third at 0, 128 and 255.
                byte third = (byte)Math.Min(255, x / 256 / 3 * 128);
                int channel = x / 256 % 3;
                row[(x * 3) + channel] = third;
                row[(x * 3) + ((channel + 1) % 3)] = (byte)x;
                row[(x * 3) + ((channel + 2) % 3)] = (byte)y;
            }
        }

        AssertSame(Convert(transform, source, simd: false), Convert(transform, source, simd: true), "every pair");
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgr24)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Rgba64)]
    public void A_Large_Image_Converts_Like_Its_Rows_One_By_One(PixelFormat format)
    {
        byte[] profile = DisplayP3();
        RasterImage source = Noise(611, 467, format);
        RasterImage converted = IccColorConverter.ConvertToSrgb(source.WithIccProfile(profile));

        Assert.Equal(format, converted.Format);
        Assert.False(converted.HasIccProfile);
        for (int y = 0; y < source.Height; y++)
        {
            var row = new RasterImage(source.Width, 1, format, source.GetReadOnlyRowSpan(y).ToArray());
            RasterImage expected = IccColorConverter.ConvertToSrgb(row.WithIccProfile(profile));
            Assert.True(expected.ReadOnlyData.SequenceEqual(converted.GetReadOnlyRowSpan(y)), $"row {y}");
        }
    }

    [Fact]
    public void Threads_Can_Share_A_Transform()
    {
        IccTransform transform = Transform("Adobe RGB");
        RasterImage[] sources = [.. Enumerable.Range(0, 8).Select(seed => Noise(640, 480, PixelFormat.Rgb24, seed))];
        RasterImage[] expected = Array.ConvertAll(sources, source => Convert(transform, source, simd: false));

        Parallel.For(0, 64, i => AssertSame(expected[i % 8], transform.Apply(sources[i % 8]), $"call {i}"));
    }

    private static RasterImage Convert(IccTransform transform, RasterImage source, bool simd)
    {
        var result = new RasterImage(source.Width, source.Height, source.Format);
        transform.ConvertLargeRgb(source, result, simd);
        return result;
    }

    private static void AssertSame(RasterImage expected, RasterImage actual, string what) =>
        Assert.True(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), what);

    private static IccTransform Transform(string name)
    {
        byte[] profile = name switch
        {
            "sRGB" => Srgb(),
            "Display P3" => DisplayP3(),
            "Adobe RGB" => RgbMatrixTrc(AdobeRgbToXyzD65, CurvGamma(2.19921875), version: 2),
            "table" => RgbWithCurve(Curv([0, 9000, 20000, 20001, 65535])),
            "identity" => RgbWithCurve(CurvIdentity()),
            "step" => RgbWithCurve(Curv([0, 65535, 0, 65535])),
            "offset" => RgbWithCurve(Para(4, 2.2, 1, 0, 0.5, 0.5, 0.3, -0.2)),
            "huge" => RgbMatrixTrc([30000, -20000, 5000, -30000, 100, 30000, 7, 9000, -9000], CurvGamma(1.8)),
            "negative" => RgbMatrixTrc([-0.4, -0.3, -0.2, -0.2, -0.7, -0.1, 0, -0.1, -0.9], CurvGamma(2.2)),
            _ => RgbMatrixTrc(new double[9], CurvGamma(2.2)),
        };

        IccTransform? transform = IccTransform.TryCreate(IccProfile.Parse(profile));
        Assert.NotNull(transform);
        return transform;
    }

    private static RasterImage Noise(int width, int height, PixelFormat format, int seed = 1)
    {
        var image = new RasterImage(width, height, format);
        new Random(seed).NextBytes(image.Data);
        return image;
    }
}
