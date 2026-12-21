using DocuNet.Core.Codecs;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>A typed <see cref="ExifProfile"/> through the JPEG, PNG and TIFF codecs.</summary>
public sealed class ExifProfileCodecTests
{
    private static ExifProfile Typed(bool bigEndian) => new ExifProfile(bigEndian)
        .SetString(ExifTag.Make, "DocuNet")
        .SetString(ExifTag.Model, "Codec Test – ü")
        .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.LeftBottom)
        .SetRational(ExifTag.XResolution, new ExifRational(300, 1))
        .SetRational(ExifTag.ExposureTime, new ExifRational(1, 125))
        .SetSignedRational(ExifTag.ExposureBiasValue, new ExifSignedRational(-2, 3))
        .SetBytes(ExifTag.ExifVersion, "0232"u8.ToArray())
        .SetValue(ExifIfd.ExifSubIfd, 0xC000, ExifDataType.Double, new[] { 1.5, -2.25 })
        .SetGpsCoordinates(-33.8568, 151.2153);

    [Theory]
    [InlineData("jpeg", false)]
    [InlineData("jpeg", true)]
    [InlineData("png", false)]
    [InlineData("png", true)]
    public void Jpeg_And_Png_Preserve_The_Typed_Profile(string name, bool bigEndian)
    {
        IFormatCodec codec = name == "jpeg" ? new JpegCodec() : new PngCodec();
        ExifProfile profile = Typed(bigEndian);
        RasterImage source = TestImages.Smooth(24, 16, PixelFormat.Rgb24).WithExifProfile(profile);

        RasterImage decoded = TestImages.DecodeSingle(codec, TestImages.Encode(codec, source));

        Assert.Equal(profile.ToByteArray(), decoded.ExifProfile.ToArray());
        Assert.Equal(ExifOrientation.LeftBottom, decoded.Orientation);
        Assert.True(decoded.TryGetExifProfile(out ExifProfile? parsed));
        Assert.Equal(bigEndian, parsed!.BigEndian);
        Assert.Equal(profile.Count, parsed.Count);
        Assert.True(parsed.TryGetString(ExifTag.Model, out string? model) && model == "Codec Test – ü");
        Assert.True(parsed.TryGetSignedRational(ExifTag.ExposureBiasValue, out ExifSignedRational bias) && bias == new ExifSignedRational(-2, 3));
        Assert.True(parsed.TryGetValue(ExifIfd.ExifSubIfd, 0xC000, out ExifEntry? doubles));
        Assert.Equal(new[] { 1.5, -2.25 }, (double[])doubles!.Value);
        Assert.True(parsed.TryGetGpsCoordinates(out double lat, out double lon));
        Assert.Equal(-33.8568, lat, 1e-6);
        Assert.Equal(151.2153, lon, 1e-6);
    }

    [Fact]
    public void Tiff_Keeps_The_Orientation_Of_A_Typed_Profile()
    {
        var codec = new TiffCodec();
        RasterImage source = TestImages.Smooth(24, 16, PixelFormat.Rgb24).WithExifProfile(Typed(bigEndian: true));

        RasterImage decoded = TestImages.DecodeSingle(codec, TestImages.Encode(codec, source));

        // TIFF output stores only the Orientation tag; it comes back as a minimal, parseable EXIF profile.
        Assert.True(decoded.TryGetExifProfile(out ExifProfile? parsed));
        Assert.True(parsed!.TryGetUInt16(ExifTag.Orientation, out ushort orientation));
        Assert.Equal((ushort)ExifOrientation.LeftBottom, orientation);
    }
}
