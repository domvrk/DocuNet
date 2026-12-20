using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageFlipAndOrientationTests
{
    private static readonly (int Width, int Height)[] Sizes = [(1, 1), (1, 5), (5, 1), (3, 2), (7, 3), (8, 2), (9, 4), (13, 5), (17, 3), (16, 16), (31, 9)];

    public static TheoryData<PixelFormat, FlipMode, int, int> AllFormatsModesAndSizes()
    {
        var data = new TheoryData<PixelFormat, FlipMode, int, int>();
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach (FlipMode mode in Enum.GetValues<FlipMode>())
            {
                foreach ((int width, int height) in Sizes)
                {
                    data.Add(format, mode, width, height);
                }
            }
        }

        return data;
    }

    public static TheoryData<PixelFormat, int, bool> AllFormatsOrientationsAndByteOrders()
    {
        var data = new TheoryData<PixelFormat, int, bool>();
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            for (int orientation = 1; orientation <= 8; orientation++)
            {
                data.Add(format, orientation, false);
                data.Add(format, orientation, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllFormatsModesAndSizes))]
    public void Flip_Matches_The_Mirror_Coordinate_Mapping(PixelFormat format, FlipMode mode, int width, int height)
    {
        RasterImage source = DirtyPadding(RasterImageRotationTests.CreateRandom(width, height, format, seed: (width * 17) + height));

        RasterImage flipped = source.Flip(mode);

        Assert.Equal((width, height, format, source.Stride), (flipped.Width, flipped.Height, flipped.Format, flipped.Stride));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (int tx, int ty) = mode == FlipMode.Horizontal ? (width - 1 - x, y) : (x, height - 1 - y);
                Assert.Equal(RawPixel(source, x, y), RawPixel(flipped, tx, ty));
            }
        }

        AssertMono1PaddingIsZero(flipped);
    }

    [Theory]
    [InlineData(FlipMode.Horizontal)]
    [InlineData(FlipMode.Vertical)]
    public void Flip_Twice_Is_The_Identity_And_Allocates_A_New_Buffer(FlipMode mode)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(13, 7, PixelFormat.Rgba32, seed: 4);

        RasterImage once = source.Flip(mode);
        RasterImage twice = once.Flip(mode);

        RasterImageRotationTests.AssertSameImage(source, twice);
        once.Data[0] ^= 0xFF;
        Assert.NotEqual(source.ReadOnlyData[0], once.ReadOnlyData[0]);
    }

    [Fact]
    public void Flip_Keeps_Resolution_And_Profiles_And_Resets_The_Exif_Orientation()
    {
        byte[] xmp = "<x:xmpmeta/>"u8.ToArray();
        RasterImage source = RasterImageRotationTests.CreateRandom(6, 4, PixelFormat.Rgb24, seed: 5, dpiX: 150, dpiY: 300)
            .WithIccProfile([1, 2, 3])
            .WithXmpProfile(xmp)
            .WithOrientation(ExifOrientation.RightTop);

        RasterImage flipped = source.Flip(FlipMode.Vertical);

        Assert.Equal((150.0, 300.0), (flipped.DpiX, flipped.DpiY));
        Assert.Equal([1, 2, 3], flipped.IccProfile.ToArray());
        Assert.Equal(xmp, flipped.XmpProfile.ToArray());
        Assert.Equal(ExifOrientation.TopLeft, flipped.Orientation);
        Assert.Equal(ExifOrientation.RightTop, source.Orientation); // the source is unchanged
    }

    [Fact]
    public void Flip_Rejects_An_Undefined_Mode()
    {
        RasterImage image = new(2, 2, PixelFormat.Gray8);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Flip((FlipMode)7));
    }

    [Theory]
    [MemberData(nameof(AllFormatsOrientationsAndByteOrders))]
    public void AutoOrient_Stores_The_Displayed_Image_For_Every_Orientation(PixelFormat format, int orientationValue, bool bigEndian)
    {
        var orientation = (ExifOrientation)orientationValue;
        const int width = 11; // asymmetric, and not a multiple of 8 for Mono1
        const int height = 5;
        RasterImage stored = DirtyPadding(RasterImageRotationTests.CreateRandom(width, height, format, seed: orientationValue, dpiX: 100, dpiY: 200))
            .WithExifProfile(ExifMetadata.Create(orientation, bigEndian));
        Assert.Equal(orientation, stored.Orientation);

        RasterImage upright = stored.AutoOrient();

        bool swap = orientationValue >= 5;
        Assert.Equal(swap ? (height, width) : (width, height), (upright.Width, upright.Height));
        Assert.Equal(swap ? (200.0, 100.0) : (100.0, 200.0), (upright.DpiX, upright.DpiY));
        Assert.Equal(format, upright.Format);
        Assert.Equal(ExifOrientation.TopLeft, upright.Orientation);
        Assert.Equal(bigEndian ? (byte)'M' : (byte)'I', upright.ExifProfile[0]);
        for (int sy = 0; sy < height; sy++)
        {
            for (int sx = 0; sx < width; sx++)
            {
                // EXIF 2.3 / TIFF 6.0: where the stored pixel (sx, sy) is displayed, independent of the implementation.
                (int dx, int dy) = orientationValue switch
                {
                    1 => (sx, sy),
                    2 => (width - 1 - sx, sy),
                    3 => (width - 1 - sx, height - 1 - sy),
                    4 => (sx, height - 1 - sy),
                    5 => (sy, sx),
                    6 => (height - 1 - sy, sx),
                    7 => (height - 1 - sy, width - 1 - sx),
                    _ => (sy, width - 1 - sx),
                };
                Assert.Equal(RawPixel(stored, sx, sy), RawPixel(upright, dx, dy));
            }
        }

        AssertMono1PaddingIsZero(upright);
        Assert.Equal(upright.ExifProfile.ToArray(), upright.AutoOrient().ExifProfile.ToArray()); // idempotent
    }

    [Fact]
    public void AutoOrient_Without_Metadata_Returns_A_Clean_Copy()
    {
        RasterImage source = DirtyPadding(RasterImageRotationTests.CreateRandom(9, 3, PixelFormat.Mono1, seed: 6));

        RasterImage copy = source.AutoOrient();

        Assert.NotSame(source, copy);
        Assert.False(copy.HasExifProfile);
        Assert.Null(copy.Orientation);
        RasterImageRotationTests.AssertSameImage(source.Rotate(RotationAngle.None), copy);
        AssertMono1PaddingIsZero(copy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(0xFFFF)]
    public void AutoOrient_Ignores_An_Invalid_Orientation_Value(int value)
    {
        byte[] exif = ExifMetadata.Create(ExifOrientation.TopLeft);
        BinaryPrimitives.WriteUInt16LittleEndian(exif.AsSpan(18), (ushort)value);
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Gray8, seed: 7).WithExifProfile(exif);

        Assert.Null(source.Orientation);
        RasterImage result = source.AutoOrient();

        RasterImageRotationTests.AssertSameImage(source, result);
        Assert.Equal(exif, result.ExifProfile.ToArray());
    }

    [Fact]
    public void AutoOrient_Keeps_The_Other_Exif_Tags()
    {
        byte[] exif = ExifWithMakeTag(ExifOrientation.LeftBottom, bigEndian: true);
        RasterImage source = RasterImageRotationTests.CreateRandom(4, 2, PixelFormat.Rgb24, seed: 8).WithExifProfile(exif);

        byte[] result = source.AutoOrient().ExifProfile.ToArray();

        Assert.Equal(exif.Length, result.Length);
        Assert.True(ExifMetadata.TryGetOrientation(result, out ExifOrientation orientation));
        Assert.Equal(ExifOrientation.TopLeft, orientation);
        int differences = exif.Zip(result).Count(pair => pair.First != pair.Second);
        Assert.Equal(1, differences); // only the low byte of the big-endian Orientation value changed (8 -> 1)
        Assert.Equal("Docu"u8.ToArray(), result.AsSpan(result.Length - 8, 4).ToArray());
    }

    [Theory]
    [InlineData(RotationAngle.Clockwise90)]
    [InlineData(RotationAngle.Clockwise180)]
    [InlineData(RotationAngle.Clockwise270)]
    public void Rotate_Resets_The_Exif_Orientation_But_None_Keeps_It(RotationAngle angle)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(4, 3, PixelFormat.Gray8, seed: 9).WithOrientation(ExifOrientation.BottomRight);

        Assert.Equal(ExifOrientation.TopLeft, source.Rotate(angle).Orientation);
        Assert.Equal(ExifOrientation.BottomRight, source.Rotate(RotationAngle.None).Orientation);
    }

    [Fact]
    public void Exif_And_Xmp_Accessors_Copy_And_Round_Trip()
    {
        RasterImage plain = RasterImageRotationTests.CreateRandom(3, 3, PixelFormat.Rgb24, seed: 10);
        Assert.False(plain.HasExifProfile);
        Assert.False(plain.HasXmpProfile);
        Assert.True(plain.ExifProfile.IsEmpty);
        Assert.True(plain.XmpProfile.IsEmpty);
        Assert.Null(plain.GetExifProfileBytes());
        Assert.Null(plain.GetXmpProfileBytes());
        Assert.Null(plain.Orientation);

        byte[] exif = ExifMetadata.Create(ExifOrientation.TopRight, bigEndian: true);
        byte[] xmp = "<?xpacket begin=''?><x:xmpmeta xmlns:x='adobe:ns:meta/'/><?xpacket end='w'?>"u8.ToArray();
        RasterImage tagged = plain.WithExifProfile(exif).WithXmpProfile(xmp);
        exif[0] = (byte)'X'; // the image keeps its own copy
        xmp[0] = (byte)'X';

        Assert.True(tagged.HasExifProfile);
        Assert.True(tagged.HasXmpProfile);
        Assert.Equal(ExifOrientation.TopRight, tagged.Orientation);
        Assert.Equal((byte)'M', tagged.ExifProfile[0]);
        Assert.Equal((byte)'<', tagged.XmpProfile[0]);
        byte[] copy = tagged.GetExifProfileBytes()!;
        copy[0] = 0;
        Assert.Equal((byte)'M', tagged.ExifProfile[0]);
        RasterImageRotationTests.AssertSameImage(plain, tagged);

        Assert.False(tagged.WithoutExifProfile().HasExifProfile);
        Assert.True(tagged.WithoutExifProfile().HasXmpProfile);
        Assert.False(tagged.WithoutXmpProfile().HasXmpProfile);
        Assert.True(tagged.WithoutXmpProfile().HasExifProfile);
        Assert.False(tagged.WithExifProfile([]).HasExifProfile);
        Assert.False(tagged.WithXmpProfile([]).HasXmpProfile);
    }

    [Fact]
    public void WithExifProfile_Drops_A_Jpeg_Identifier()
    {
        byte[] tiff = ExifMetadata.Create(ExifOrientation.LeftTop);
        byte[] app1 = [.. "Exif\0\0"u8, .. tiff];

        RasterImage image = new RasterImage(2, 2, PixelFormat.Gray8).WithExifProfile(app1);

        Assert.Equal(tiff, image.ExifProfile.ToArray());
        Assert.Equal(ExifOrientation.LeftTop, image.Orientation);
    }

    [Fact]
    public void Strip_Removes_Icc_Exif_And_Xmp_But_Keeps_Pixels_And_Resolution()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 4, PixelFormat.Rgba32, seed: 11, dpiX: 300, dpiY: 150)
            .WithIccProfile([9, 9])
            .WithOrientation(ExifOrientation.RightTop)
            .WithXmpProfile("<x/>"u8);

        RasterImage stripped = source.Strip();

        Assert.False(stripped.HasIccProfile);
        Assert.False(stripped.HasExifProfile);
        Assert.False(stripped.HasXmpProfile);
        Assert.Null(stripped.Orientation);
        RasterImageRotationTests.AssertSameImage(source, stripped);
        Assert.True(source.HasExifProfile);
    }

    [Fact]
    public void Transforms_Preserve_Exif_And_Xmp()
    {
        byte[] xmp = "<x:xmpmeta/>"u8.ToArray();
        RasterImage source = RasterImageRotationTests.CreateRandom(12, 10, PixelFormat.Rgb24, seed: 12, dpiX: 96, dpiY: 96)
            .WithOrientation(ExifOrientation.RightTop)
            .WithXmpProfile(xmp);

        RasterImage[] results =
        [
            source.Resize(6, 5),
            source.Resize(0.5),
            source.ResizeToFit(100, 100),
            source.ResizeToFit(4, 4),
            source.Crop(1, 1, 3, 3),
            source.Trim(),
            source.WithResolution(300),
            source.Resample(48),
            source.ConvertTo(PixelFormat.Gray8),
            source.ConvertTo(PixelFormat.Rgb24),
            source.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg),
            source.WithIccProfile([1]),
            source.WithoutIccProfile(),
        ];

        foreach (RasterImage result in results)
        {
            Assert.Equal(ExifOrientation.RightTop, result.Orientation);
            Assert.Equal(xmp, result.XmpProfile.ToArray());
        }
    }

    [Fact]
    public void WithOrientation_Edits_An_Existing_Profile_Or_Creates_One()
    {
        RasterImage image = new(2, 2, PixelFormat.Gray8);

        Assert.Equal(ExifOrientation.LeftBottom, image.WithOrientation(ExifOrientation.LeftBottom).Orientation);
        byte[] withMake = ExifWithMakeTag(ExifOrientation.TopLeft, bigEndian: false);
        RasterImage edited = image.WithExifProfile(withMake).WithOrientation(ExifOrientation.BottomLeft);
        Assert.Equal(ExifOrientation.BottomLeft, edited.Orientation);
        Assert.Equal(withMake.Length, edited.ExifProfile.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.WithOrientation((ExifOrientation)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.WithOrientation(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExifMetadata_Reads_Both_Byte_Orders_And_Short_Or_Long_Values(bool bigEndian)
    {
        for (int value = 1; value <= 8; value++)
        {
            byte[] exif = ExifMetadata.Create((ExifOrientation)value, bigEndian);
            Assert.True(ExifMetadata.TryGetOrientation(exif, out ExifOrientation orientation));
            Assert.Equal((ExifOrientation)value, orientation);
            Assert.True(ExifMetadata.TryGetOrientation([.. "Exif\0\0"u8, .. exif], out orientation));
            Assert.Equal((ExifOrientation)value, orientation);

            // The same value stored as a LONG.
            WriteU16(exif.AsSpan(12), 4, bigEndian);
            exif.AsSpan(18, 4).Clear();
            WriteU32(exif.AsSpan(18), (uint)value, bigEndian);
            Assert.True(ExifMetadata.TryGetOrientation(exif, out orientation));
            Assert.Equal((ExifOrientation)value, orientation);
        }
    }

    [Fact]
    public void ExifMetadata_Adds_A_Missing_Orientation_Entry_Without_Losing_Other_Tags()
    {
        // IFD0 with only a Make tag whose value lives out of line.
        byte[] exif = ExifWithMakeTag(orientation: null, bigEndian: true);
        Assert.False(ExifMetadata.TryGetOrientation(exif, out _));

        byte[] edited = ExifMetadata.WithOrientation(exif, ExifOrientation.RightBottom);

        Assert.True(ExifMetadata.TryGetOrientation(edited, out ExifOrientation orientation));
        Assert.Equal(ExifOrientation.RightBottom, orientation);
        Assert.Equal(exif.AsSpan(8).ToArray(), edited.AsSpan(8, exif.Length - 8).ToArray()); // the old bytes are untouched
        uint ifd = BinaryPrimitives.ReadUInt32BigEndian(edited.AsSpan(4));
        Assert.Equal(0, (int)ifd % 2);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(edited.AsSpan((int)ifd)));
        Assert.Equal(0x010F, BinaryPrimitives.ReadUInt16BigEndian(edited.AsSpan((int)ifd + 2))); // Make, then Orientation: sorted
        Assert.Equal(ExifMetadata.OrientationTag, BinaryPrimitives.ReadUInt16BigEndian(edited.AsSpan((int)ifd + 14)));
    }

    [Theory]
    [InlineData(3, 2u, false)] // two SHORTs fit in the value field, but Orientation is a single value
    [InlineData(3, 3u, false)] // three SHORTs are stored out of line: the value field holds an offset
    [InlineData(3, 3u, true)]
    [InlineData(1, 5u, false)] // five BYTEs, out of line
    [InlineData(4, 2u, true)]
    public void ExifMetadata_Ignores_A_Multi_Valued_Orientation_Entry(ushort type, uint count, bool bigEndian)
    {
        byte[] exif = ExifMetadata.Create(ExifOrientation.TopLeft, bigEndian);
        WriteU16(exif.AsSpan(12), type, bigEndian);
        WriteU32(exif.AsSpan(14), count, bigEndian);
        exif.AsSpan(18, 4).Clear();
        if (type == 1)
        {
            exif[18] = 6; // an offset (or first byte) that would read as orientation 6
        }
        else if (type == 3)
        {
            WriteU16(exif.AsSpan(18), 6, bigEndian);
        }
        else
        {
            WriteU32(exif.AsSpan(18), 6, bigEndian);
        }

        AssertNoOrientation(exif);
    }

    [Fact]
    public void ExifMetadata_Ignores_An_Orientation_In_A_Truncated_Ifd0()
    {
        // The Orientation entry itself is complete, but IFD0 declares more entries than the profile holds.
        byte[] exif = ExifMetadata.Create(ExifOrientation.RightTop);
        WriteU16(exif.AsSpan(8), 2, bigEndian: false);
        AssertNoOrientation(exif);

        // A profile ending right after its last declared entry (without the next-IFD pointer) is still read.
        Assert.True(ExifMetadata.TryGetOrientation(ExifMetadata.Create(ExifOrientation.RightTop)[..^4], out ExifOrientation orientation));
        Assert.Equal(ExifOrientation.RightTop, orientation);

        // Editing a truncated IFD0 rebuilds a complete one, which then reads back.
        byte[] edited = ExifMetadata.WithOrientation(exif, ExifOrientation.BottomLeft);
        Assert.True(ExifMetadata.TryGetOrientation(edited, out orientation));
        Assert.Equal(ExifOrientation.BottomLeft, orientation);
    }

    [Fact]
    public void ExifMetadata_Never_Throws_On_Malformed_Profiles()
    {
        byte[] valid = ExifMetadata.Create(ExifOrientation.RightTop);
        List<byte[]> malformed =
        [
            [],
            [0x49],
            "II*\0"u8.ToArray(),
            [.. "II*\0"u8, 0xFF, 0xFF, 0xFF, 0xFF], // IFD0 far outside
            [.. "II\0*"u8, 8, 0, 0, 0, 1, 0], // wrong magic
            [.. "MM\0*"u8, 0, 0, 0, 8, 0xFF, 0xFF], // 65535 entries, none present
            [.. "XX*\0"u8, 8, 0, 0, 0],
            valid[..^5],
            valid[..19],
        ];
        var random = new Random(42);
        for (int i = 0; i < 500; i++)
        {
            byte[] fuzzed = (byte[])valid.Clone();
            fuzzed[random.Next(fuzzed.Length)] = (byte)random.Next(256);
            malformed.Add(fuzzed[..random.Next(fuzzed.Length + 1)]);
        }

        foreach (byte[] exif in malformed)
        {
            ExifMetadata.TryGetOrientation(exif, out _);
            byte[] edited = ExifMetadata.WithOrientation(exif, ExifOrientation.BottomLeft);
            Assert.True(ExifMetadata.TryGetOrientation(edited, out ExifOrientation orientation));
            Assert.Equal(ExifOrientation.BottomLeft, orientation);
            RasterImage image = new RasterImage(3, 2, PixelFormat.Gray8).WithExifProfile(exif);
            _ = image.Orientation;
            RasterImage oriented = image.AutoOrient();
            Assert.Equal(6, oriented.Width * oriented.Height);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ExifMetadata.Create((ExifOrientation)0));
    }

    public static TheoryData<PixelFormat, int, int, int> TransposingOrientationsFormatsAndSizes()
    {
        var data = new TheoryData<PixelFormat, int, int, int>();
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach (int orientation in new[] { 5, 7 })
            {
                foreach ((int width, int height) in Sizes)
                {
                    data.Add(format, orientation, width, height);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TransposingOrientationsFormatsAndSizes))]
    public void AutoOrient_Transpose_And_Transverse_Match_Rotate_Then_Flip(PixelFormat format, int orientationValue, int width, int height)
    {
        // The single-pass transpose (5) and transverse (7) give exactly what the two-step composition gives.
        RasterImage stored = DirtyPadding(RasterImageRotationTests.CreateRandom(width, height, format, seed: (width * 31) + height, dpiX: 96, dpiY: 300))
            .WithOrientation((ExifOrientation)orientationValue);
        RasterImageRotationTests.AssertSameImage(
            stored.Rotate(orientationValue == 5 ? RotationAngle.Clockwise90 : RotationAngle.Clockwise270).Flip(FlipMode.Horizontal),
            stored.AutoOrient());
        Assert.Equal((300.0, 96.0), (stored.AutoOrient().DpiX, stored.AutoOrient().DpiY));
        AssertMono1PaddingIsZero(stored.AutoOrient());
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32, 5)]
    [InlineData(PixelFormat.Rgba32, 7)]
    [InlineData(PixelFormat.Rgb24, 5)]
    [InlineData(PixelFormat.Gray8, 7)]
    [InlineData(PixelFormat.Mono1, 5)]
    [InlineData(PixelFormat.Mono1, 7)]
    public void AutoOrient_Transposes_Into_A_Single_New_Buffer(PixelFormat format, int orientationValue)
    {
        RasterImage stored = new RasterImage(2001, 1367, format).WithOrientation((ExifOrientation)orientationValue);
        long buffer = format.CalculateBufferSize(1367, 2001);
        Assert.Equal((1367, 2001), (stored.AutoOrient().Width, stored.AutoOrient().Height)); // also warms up

        long allocated = long.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            stored.AutoOrient();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // The result's pixels, its small EXIF profile and the allocation context granularity: 1.00x, not 2.00x.
        Assert.InRange(allocated, buffer, buffer + (32 * 1024));
    }

    // ---------------------------------------------------------------------------------------------------------
    // XMP tiff:Orientation

    private const string XmpAttributeForm =
        "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n"
        + "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n"
        + "  <rdf:Description rdf:about=\"\" xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\"\n"
        + "   xmp:CreatorTool=\"DocuNet\"\n   tiff:Orientation=\"6\"\n   tiff:Make=\"Docu\"/>\n"
        + " </rdf:RDF>\n</x:xmpmeta>\n<?xpacket end=\"w\"?>";

    private const string XmpElementForm =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n"
        + "  <rdf:Description rdf:about=\"\" xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\">\n"
        + "   <tiff:Make>Docu</tiff:Make>\n   <tiff:Orientation>6</tiff:Orientation>\n   <tiff:Model>Net</tiff:Model>\n"
        + "  </rdf:Description>\n </rdf:RDF>\n</x:xmpmeta>";

    public static TheoryData<string, string> XmpOrientationForms => new()
    {
        { XmpAttributeForm, XmpAttributeForm.Replace("\n   tiff:Orientation=\"6\"", "", StringComparison.Ordinal) },
        { XmpElementForm, XmpElementForm.Replace("\n   <tiff:Orientation>6</tiff:Orientation>", "", StringComparison.Ordinal) },
        { "<d tiff:Orientation = '8' a=\"1\"/>", "<d a=\"1\"/>" },
        { "<d\ttiff:Orientation=\"6\"/><e><tiff:Orientation >\n 3 </tiff:Orientation ></e>", "<d/><e></e>" },
        { "<d tiff:Orientation=\"6\" tiff:Orientation=\"6\"/>", "<d/>" },
    };

    [Theory]
    [MemberData(nameof(XmpOrientationForms))]
    public void Reorienting_Removes_The_Xmp_Orientation_And_Keeps_Everything_Else(string xmp, string expected)
    {
        byte[] packet = System.Text.Encoding.UTF8.GetBytes(xmp);
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Rgb24, seed: 12)
            .WithXmpProfile(packet)
            .WithOrientation(ExifOrientation.RightTop);

        foreach (RasterImage reoriented in new[]
        {
            source.AutoOrient(),
            source.Rotate(RotationAngle.Clockwise90),
            source.Rotate(RotationAngle.Clockwise180),
            source.Flip(FlipMode.Horizontal),
            source.Flip(FlipMode.Vertical),
        })
        {
            Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(reoriented.XmpProfile));
            Assert.Equal(ExifOrientation.TopLeft, reoriented.Orientation);
        }

        Assert.Equal(packet, source.XmpProfile.ToArray()); // the source is unchanged
        Assert.Equal(packet, source.Rotate(RotationAngle.None).XmpProfile.ToArray()); // nothing was reoriented
        Assert.Equal(packet, source.WithOrientation(ExifOrientation.TopLeft).AutoOrient().XmpProfile.ToArray());
    }

    [Theory]
    [InlineData("<d tiff:Orientation=\"6")]
    [InlineData("<d tiff:Orientation=")]
    [InlineData("<d tiff:Orientation")]
    [InlineData("tiff:Orientation=\"6\"")] // no whitespace before the attribute
    [InlineData("<d xtiff:Orientation=\"6\"/>")]
    [InlineData("<d tiff:OrientationX=\"6\"/>")]
    [InlineData("<d tiff:Orientation=\"top\"/>")]
    [InlineData("<d tiff:Orientation=\"\"/>")]
    [InlineData("<d tiff:Orientation=\"66666666666666666\"/>")]
    [InlineData("<tiff:Orientation>6</tiff:OrientationX>")]
    [InlineData("<tiff:Orientation>6</tiff:Orientation")]
    [InlineData("<tiff:Orientation>6")]
    [InlineData("<tiff:Orientation/>")]
    [InlineData("<tiff:Orientation>")]
    [InlineData("<")]
    [InlineData("")]
    public void Malformed_Xmp_Orientations_Are_Left_As_They_Are(string xmp)
    {
        byte[] packet = System.Text.Encoding.UTF8.GetBytes(xmp);
        Assert.Same(packet, XmpMetadata.RemoveOrientation(packet));
    }

    [Theory]
    [InlineData("<dc:description>Original tiff:Orientation=\"6\" retained</dc:description>")] // text content
    [InlineData("<d note='Original tiff:Orientation=\"6\" retained'/>")] // inside an attribute value
    [InlineData("<d note=\"a\n tiff:Orientation='6'\"/>")]
    [InlineData("<d><!-- tiff:Orientation=\"6\" --></d>")] // comments
    [InlineData("<d><!-- <tiff:Orientation>6</tiff:Orientation> --></d>")]
    [InlineData("<d><![CDATA[<tiff:Orientation>6</tiff:Orientation>]]></d>")] // CDATA
    [InlineData("<d><![CDATA[ x tiff:Orientation=\"6\" ]]></d>")]
    [InlineData("<d><!-- a > <d tiff:Orientation=\"6\"/> --></d>")] // markup-like text after a '>' in a comment
    [InlineData("<d><![CDATA[ ]] > <d tiff:Orientation=\"6\"/> ]]></d>")] // ... and in a CDATA section
    [InlineData("<?pi tiff:Orientation=\"6\"?><d/>")] // processing instructions and DOCTYPE
    [InlineData("<!DOCTYPE d [<!ENTITY e \"<d tiff:Orientation='6'/>\">]><d/>")]
    [InlineData("<d tiff:Orientation=\"6\" a=\"1\"")] // truncated start tags
    [InlineData("<d tiff:Orientation=\"6\" a=\"1")]
    [InlineData("<x><d tiff:Orientation=\"6\"/>")] // unclosed or mismatched elements
    [InlineData("<x><d tiff:Orientation=\"6\"/></y>")]
    [InlineData("<d tiff:Orientation=\"6\"/></x>")]
    [InlineData("<x><tiff:Orientation>6</tiff:Orientation>")]
    [InlineData("<x><!-- <d tiff:Orientation=\"6\"/>")] // unterminated comment, CDATA and PI
    [InlineData("<d tiff:Orientation=\"6\"/><![CDATA[")]
    [InlineData("<d tiff:Orientation=\"6\"/><?pi")]
    [InlineData("<d tiff:Orientation=\"6\"a=\"1\"/>")] // attributes run together
    [InlineData("<d tiff:Orientation=\"6\" a=\"<\"/>")] // '<' in an attribute value
    [InlineData("<d xmlns:tiff=\"http://example.com/\" tiff:Orientation=\"6\"/>")] // tiff bound to another namespace
    [InlineData("<x xmlns:tiff=\"http://example.com/\"><tiff:Orientation>6</tiff:Orientation></x>")]
    [InlineData("<x xmlns:tiff=\"http://example.com/\"><d tiff:Orientation=\"6\"/></x>")]
    [InlineData("<d t:Orientation=\"6\"/>")] // an undeclared prefix other than tiff
    [InlineData("<d Orientation=\"6\"/>")] // unprefixed attributes have no namespace
    [InlineData("<d xmlns=\"http://ns.adobe.com/tiff/1.0/\" Orientation=\"6\"/>")]
    [InlineData("<tiff:Orientation>6<x/></tiff:Orientation>")] // not a simple value
    [InlineData("<tiff:Orientation>6 6</tiff:Orientation>")]
    [InlineData("<tiff:Orientation>&#54;</tiff:Orientation>")]
    public void Xmp_Orientation_Lookalikes_Outside_Tiff_Markup_Are_Kept_Byte_For_Byte(string xmp)
    {
        byte[] packet = System.Text.Encoding.UTF8.GetBytes(xmp);
        byte[] copy = (byte[])packet.Clone();
        Assert.Same(packet, XmpMetadata.RemoveOrientation(packet));
        Assert.Equal(copy, packet);
    }

    [Fact]
    public void Xmp_Packets_That_Are_Not_Valid_Utf8_Are_Kept_Even_With_An_Ascii_Match()
    {
        foreach (byte[] invalid in new byte[][]
        {
            [.. "<d tiff:Orientation=\"6\" a=\""u8, 0xFF, .. "\"/>"u8], // stray byte
            [.. "<d tiff:Orientation=\"6\" a=\""u8, 0xC3, .. "\"/>"u8], // truncated sequence
            [.. "<d tiff:Orientation=\"6\" a=\""u8, 0xC0, 0xAF, .. "\"/>"u8], // overlong encoding
            [.. "<d tiff:Orientation=\"6\" a=\""u8, 0xED, 0xA0, 0x80, .. "\"/>"u8], // surrogate
            [.. "<d tiff:Orientation=\"6\"/>"u8, 0xE2, 0x82],
        })
        {
            Assert.Same(invalid, XmpMetadata.RemoveOrientation(invalid));
        }
    }

    [Theory]
    [InlineData("<tiff:Orientation xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\">6</tiff:Orientation>", "")]
    [InlineData("<rdf:Description xmlns:t=\"http://ns.adobe.com/tiff/1.0/\" t:Orientation=\"6\"/>", "<rdf:Description xmlns:t=\"http://ns.adobe.com/tiff/1.0/\"/>")]
    [InlineData("<x><tiff:Orientation>                 6</tiff:Orientation></x>", "<x></x>")]
    [InlineData("<x><tiff:Orientation>\n\t 6 \r\n</tiff:Orientation></x>", "<x></x>")]
    [InlineData("<x xmlns:t=\"http://ns.adobe.com/tiff/1.0/\">\n <t:Orientation>8</t:Orientation>\n</x>", "<x xmlns:t=\"http://ns.adobe.com/tiff/1.0/\">\n</x>")]
    [InlineData("<x xmlns=\"http://ns.adobe.com/tiff/1.0/\"><Orientation>3</Orientation></x>", "<x xmlns=\"http://ns.adobe.com/tiff/1.0/\"></x>")]
    [InlineData("<x xmlns:tiff=\"http://example.com/\"><d xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" tiff:Orientation=\"6\"/></x>", "<x xmlns:tiff=\"http://example.com/\"><d xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\"/></x>")]
    [InlineData("<x><d xmlns:tiff=\"http://example.com/\"/><d tiff:Orientation=\"6\"/></x>", "<x><d xmlns:tiff=\"http://example.com/\"/><d/></x>")] // declaration out of scope
    [InlineData("<x><t:Orientation xmlns:t=\"http://ns.adobe.com/tiff/1.0/\">6</t:Orientation><d t:Orientation=\"6\"/></x>", "<x><d t:Orientation=\"6\"/></x>")] // ... also from a removed element
    [InlineData("<x><!-- tiff:Orientation=\"6\" --><d note='tiff:Orientation=\"6\"' tiff:Orientation=\"6\">tiff:Orientation=\"6\"</d></x>", "<x><!-- tiff:Orientation=\"6\" --><d note='tiff:Orientation=\"6\"'>tiff:Orientation=\"6\"</d></x>")]
    [InlineData("<?xpacket begin=\"\uFEFF\"?><!DOCTYPE x><x\n tiff:Orientation=\"6\"/><?xpacket end=\"w\"?>", "<?xpacket begin=\"\uFEFF\"?><!DOCTYPE x><x/><?xpacket end=\"w\"?>")]
    [InlineData("<\u00E9l\u00E9ment tiff:Orientation=\"6\" a=\"\u00E9\"/>", "<\u00E9l\u00E9ment a=\"\u00E9\"/>")]
    public void Xmp_Tiff_Orientations_Are_Removed_By_Namespace(string xmp, string expected)
        => Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(XmpMetadata.RemoveOrientation(System.Text.Encoding.UTF8.GetBytes(xmp))));

    [Fact]
    public void Xmp_Orientation_Removal_Never_Throws_And_Ignores_Other_Encodings()
    {
        // UTF-16 packets are not recognized (and so left alone), and neither is anything in random bytes.
        byte[] utf16 = System.Text.Encoding.Unicode.GetBytes("<d tiff:Orientation=\"6\"/>");
        Assert.Same(utf16, XmpMetadata.RemoveOrientation(utf16));

        var random = new Random(13);
        byte[] seed = "<d tiff:Orientation=\"6\"/><tiff:Orientation>3</tiff:Orientation> \t'\"<>=/"u8.ToArray();
        for (int i = 0; i < 5000; i++)
        {
            byte[] mutated = new byte[random.Next(0, 80)];
            for (int j = 0; j < mutated.Length; j++)
            {
                mutated[j] = random.Next(4) == 0 ? (byte)random.Next(256) : seed[random.Next(seed.Length)];
            }

            if (i % 3 == 0 && mutated.Length > 30)
            {
                "tiff:Orientation"u8.CopyTo(mutated.AsSpan(random.Next(mutated.Length - 16)));
            }

            byte[] result = XmpMetadata.RemoveOrientation(mutated);
            Assert.True(result.Length <= mutated.Length);
        }
    }

    /// <summary>Asserts that <paramref name="exif"/> has no orientation and that AutoOrient leaves the pixels as they are.</summary>
    private static void AssertNoOrientation(byte[] exif)
    {
        Assert.False(ExifMetadata.TryGetOrientation(exif, out _));
        RasterImage image = RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Rgb24, seed: 11).WithExifProfile(exif);
        Assert.Null(image.Orientation);
        RasterImage upright = image.AutoOrient();
        RasterImageRotationTests.AssertSameImage(image, upright);
        Assert.Equal(exif, upright.ExifProfile.ToArray());
    }

    /// <summary>
    /// An EXIF profile whose IFD0 holds a Make tag (ASCII "DocuNet", out of line at the end) and, unless null, an
    /// Orientation tag.
    /// </summary>
    internal static byte[] ExifWithMakeTag(ExifOrientation? orientation, bool bigEndian)
    {
        int entries = orientation is null ? 1 : 2;
        int ifdSize = 2 + (entries * 12) + 4;
        byte[] exif = new byte[8 + ifdSize + 8];
        exif[0] = exif[1] = bigEndian ? (byte)'M' : (byte)'I';
        WriteU16(exif.AsSpan(2), 42, bigEndian);
        WriteU32(exif.AsSpan(4), 8, bigEndian);
        WriteU16(exif.AsSpan(8), (ushort)entries, bigEndian);
        int valueOffset = 8 + ifdSize;
        WriteU16(exif.AsSpan(10), 0x010F, bigEndian); // Make
        WriteU16(exif.AsSpan(12), 2, bigEndian); // ASCII
        WriteU32(exif.AsSpan(14), 8, bigEndian);
        WriteU32(exif.AsSpan(18), (uint)valueOffset, bigEndian);
        if (orientation is { } value)
        {
            WriteU16(exif.AsSpan(22), ExifMetadata.OrientationTag, bigEndian);
            WriteU16(exif.AsSpan(24), 3, bigEndian);
            WriteU32(exif.AsSpan(26), 1, bigEndian);
            WriteU16(exif.AsSpan(30), (ushort)value, bigEndian);
        }

        "DocuNet\0"u8.CopyTo(exif.AsSpan(valueOffset));
        return exif;
    }

    private static void WriteU16(Span<byte> data, ushort value, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(data, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data, value);
        }
    }

    private static void WriteU32(Span<byte> data, uint value, bool bigEndian)
    {
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        }
    }

    /// <summary>Sets every Mono1 padding bit, so a result that copies padding through shows up.</summary>
    private static RasterImage DirtyPadding(RasterImage image)
    {
        int padBits = (image.Stride * 8) - image.Width;
        if (image.Format == PixelFormat.Mono1 && padBits > 0)
        {
            for (int y = 0; y < image.Height; y++)
            {
                image.GetRowSpan(y)[^1] |= (byte)((1 << padBits) - 1);
            }
        }

        return image;
    }

    private static string RawPixel(RasterImage image, int x, int y)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        return image.Format switch
        {
            PixelFormat.Mono1 => ((row[x >> 3] >> (7 - (x & 7))) & 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => Convert.ToHexString(row.Slice(x * image.Format.GetBitsPerPixel() / 8, image.Format.GetBitsPerPixel() / 8)),
        };
    }

    private static void AssertMono1PaddingIsZero(RasterImage image)
    {
        int padBits = (image.Stride * 8) - image.Width;
        if (image.Format != PixelFormat.Mono1 || padBits == 0)
        {
            return;
        }

        byte padMask = (byte)((1 << padBits) - 1);
        for (int y = 0; y < image.Height; y++)
        {
            Assert.Equal(0, image.GetReadOnlyRowSpan(y)[^1] & padMask);
        }
    }
}
