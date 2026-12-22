using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>The EXIF resolution fallback of the JPEG decoder, and cancellation of oriented lazy pages (TIFF).</summary>
public sealed class ExifResolutionAndLazyPageTests
{
    private static byte[] Exif(ExifRational x, ExifRational y, ushort? unit)
    {
        ExifProfile profile = new ExifProfile().SetRational(ExifTag.XResolution, x).SetRational(ExifTag.YResolution, y);
        return (unit is { } value ? profile.SetUInt16(ExifTag.ResolutionUnit, value) : profile).ToByteArray();
    }

    [Theory]
    [InlineData((ushort)2, 300.0, 150.0)]
    [InlineData(null, 300.0, 150.0)]
    [InlineData((ushort)3, 762.0, 381.0)]
    public void Resolution_Is_Read_In_Dots_Per_Inch(ushort? unit, double expectedX, double expectedY)
    {
        Assert.True(ExifMetadata.TryGetResolution(Exif(new(3000, 10), new(150, 1), unit), out double x, out double y));
        Assert.Equal((expectedX, expectedY), (Math.Round(x, 9), Math.Round(y, 9)));
    }

    [Fact]
    public void Unusable_Resolutions_Are_Ignored()
    {
        Assert.False(ExifMetadata.TryGetResolution(Exif(new(300, 1), new(300, 1), 1), out _, out _)); // no absolute unit
        Assert.False(ExifMetadata.TryGetResolution(Exif(new(300, 0), new(300, 1), 2), out _, out _));
        Assert.False(ExifMetadata.TryGetResolution(Exif(new(0, 1), new(0, 1), 2), out _, out _));
        Assert.False(ExifMetadata.TryGetResolution(ExifMetadata.Create(ExifOrientation.RightTop), out _, out _));
        byte[] valid = Exif(new(300, 1), new(300, 1), 2);
        for (int length = 0; length < valid.Length; length++)
        {
            ExifMetadata.TryGetResolution(valid.AsSpan(0, length), out _, out _); // never throws on truncated data
        }
    }

    [Theory]
    [InlineData(uint.MaxValue, 1u, (ushort)2)]
    [InlineData(1u, uint.MaxValue, (ushort)2)]
    [InlineData(1_000_001u, 1u, (ushort)2)]
    [InlineData(1u, 1_001u, (ushort)2)]
    [InlineData(500_000u, 1u, (ushort)3)] // 1,270,000 dots per inch
    public void Implausible_Resolutions_Are_Ignored(uint numerator, uint denominator, ushort unit)
    {
        var extreme = new ExifRational(numerator, denominator);
        Assert.False(ExifMetadata.TryGetResolution(Exif(extreme, extreme, unit), out _, out _));
        Assert.False(ExifMetadata.TryGetResolution(Exif(extreme, new(300, 1), unit), out _, out _));
        Assert.False(ExifMetadata.TryGetResolution(Exif(new(300, 1), extreme, unit), out _, out _));
    }

    [Fact]
    public void The_Bounds_Of_The_Plausible_Range_Are_Accepted()
    {
        Assert.True(ExifMetadata.TryGetResolution(Exif(new(1, 1000), new(1_000_000, 1), 2), out double x, out double y));
        Assert.Equal((0.001, 1_000_000.0), (x, y));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void A_Resolution_Stored_Inside_The_Tiff_Header_Is_Ignored(byte offset)
    {
        // Little-endian, IFD0 at 8: the entries are sorted, so XResolution (282) comes first and its offset is at 8 + 2 + 8.
        byte[] exif = Exif(new(300, 1), new(300, 1), 2);
        Assert.Equal([(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0], exif[..8]);
        Assert.Equal([0x1A, 0x01], exif[10..12]);
        Assert.True(ExifMetadata.TryGetResolution(exif, out _, out _));

        exif.AsSpan(18, 4).Clear();
        exif[18] = offset;

        Assert.False(ExifMetadata.TryGetResolution(exif, out _, out _));
    }

    [Fact]
    public void An_Oriented_Lazy_Page_Passes_The_Token_To_Its_Rasterizer()
    {
        using var cancellation = new CancellationTokenSource();
        CancellationToken seen = default;
        DocumentPage page = DocumentPage.FromOrientedVector(
            72,
            36,
            (_, token) =>
            {
                seen = token;
                return new RasterImage(2, 1, PixelFormat.Gray8);
            },
            ExifOrientation.RightTop);

        page.AutoOrient().RenderToRaster(72, cancellation.Token);

        Assert.Equal(cancellation.Token, seen);
    }
}
