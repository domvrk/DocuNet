using System.Buffers.Binary;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>EXIF, XMP and orientation through the JPEG, PNG and TIFF codecs.</summary>
public sealed class MetadataCodecTests
{
    private static readonly byte[] Xmp = Encoding.UTF8.GetBytes(
        "<?xpacket begin='\uFEFF' id='W5M0MpCehiHzreSzNTczkc9d'?><x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF/></x:xmpmeta><?xpacket end='w'?>");

    public static TheoryData<string> Codecs() => new() { "jpeg", "png", "tiff" };

    private static IFormatCodec Codec(string name, ImageDecodeLimits? limits = null) => name switch
    {
        "jpeg" => new JpegCodec(limits),
        "png" => new PngCodec(limits),
        _ => new TiffCodec(limits),
    };

    private static RasterImage Tagged(ExifOrientation orientation, bool bigEndian = false) =>
        TestImages.Smooth(24, 16, PixelFormat.Rgb24)
            .WithExifProfile(ExifWithMakeTag(orientation, bigEndian))
            .WithXmpProfile(Xmp);

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Exif_And_Xmp_Round_Trip_Sync_And_Async(string name)
    {
        IFormatCodec codec = Codec(name);
        RasterImage source = Tagged(ExifOrientation.RightTop, bigEndian: true);

        byte[] encoded = TestImages.Encode(codec, source);
        RasterImage decoded = TestImages.DecodeSingle(codec, encoded);
        using Document asyncDocument = await codec.DecodeAsync(new MemoryStream(encoded, writable: false));
        RasterImage decodedAsync = asyncDocument[0].RenderToRaster();

        foreach (RasterImage image in new[] { decoded, decodedAsync })
        {
            Assert.Equal(ExifOrientation.RightTop, image.Orientation);
            Assert.Equal(Xmp, image.XmpProfile.ToArray());
            if (name == "tiff")
            {
                // TIFF stores only the Orientation tag; it comes back as a minimal EXIF profile.
                Assert.Equal(ExifMetadata.Create(ExifOrientation.RightTop), image.ExifProfile.ToArray());
            }
            else
            {
                Assert.Equal(source.ExifProfile.ToArray(), image.ExifProfile.ToArray());
            }
        }

        if (name != "jpeg")
        {
            TestImages.AssertSameImage(source, decoded);
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Identify_Reports_The_Orientation_Without_Decoding_Pixels(string name)
    {
        IFormatCodec codec = Codec(name);
        byte[] tagged = TestImages.Encode(codec, Tagged(ExifOrientation.LeftBottom));
        byte[] plain = TestImages.Encode(codec, TestImages.Smooth(24, 16, PixelFormat.Rgb24));

        DocumentInfo info = IdentifySync(codec, tagged);
        DocumentInfo asyncInfo = await codec.IdentifyAsync(new MemoryStream(tagged, writable: false));

        Assert.Equal(ExifOrientation.LeftBottom, info.Orientation);
        Assert.Equal(info, asyncInfo);
        Assert.Equal((24, 16), (info.Width, info.Height)); // the stored size
        Assert.Null(IdentifySync(codec, plain).Orientation);

        // The image data is not needed: cut the file right after its headers.
        if (name != "tiff")
        {
            int cut = name == "jpeg" ? IndexOf(tagged, [0xFF, 0xDA]) : IndexOf(tagged, "IDAT"u8.ToArray()) + 4;
            Assert.Equal(ExifOrientation.LeftBottom, IdentifySync(codec, tagged[..cut]).Orientation);
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Strip_Removes_Decoded_Metadata_And_Re_Encodes_Without_It(string name)
    {
        IFormatCodec codec = Codec(name);
        RasterImage decoded = TestImages.DecodeSingle(codec, TestImages.Encode(codec, Tagged(ExifOrientation.BottomRight)));

        RasterImage stripped = decoded.Strip();
        RasterImage reDecoded = TestImages.DecodeSingle(codec, TestImages.Encode(codec, stripped));

        Assert.False(stripped.HasExifProfile || stripped.HasXmpProfile || stripped.HasIccProfile);
        Assert.False(reDecoded.HasExifProfile);
        Assert.False(reDecoded.HasXmpProfile);
        Assert.Null(reDecoded.Orientation);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Oversized_Metadata_Is_Ignored_Within_The_Limits(string name)
    {
        byte[] encoded = TestImages.Encode(Codec(name), Tagged(ExifOrientation.RightTop));
        var limits = new ImageDecodeLimits { MaxExifProfileBytes = 0, MaxXmpProfileBytes = 16 };
        IFormatCodec limited = Codec(name, limits);

        RasterImage decoded = TestImages.DecodeSingle(limited, encoded);

        Assert.False(decoded.HasXmpProfile);
        Assert.False(decoded.HasExifProfile);
        Assert.Null(decoded.Orientation);
        Assert.Null(limited.Identify(new MemoryStream(encoded, writable: false)).Orientation);
    }

    [Fact]
    public void Tiff_Orientation_Needs_Room_For_Its_Minimal_Exif_Profile()
    {
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(6, 4).Field(274, 3, 6));
        var tooSmall = new TiffCodec(new ImageDecodeLimits { MaxExifProfileBytes = ExifMetadata.Create(ExifOrientation.RightTop).Length - 1 });
        var fits = new TiffCodec(new ImageDecodeLimits { MaxExifProfileBytes = ExifMetadata.Create(ExifOrientation.RightTop).Length });

        Assert.Null(tooSmall.Identify(new MemoryStream(tiff)).Orientation);
        using (Document document = TestImages.Decode(tooSmall, tiff))
        {
            Assert.False(document[0].RenderToRaster().HasExifProfile);
            using Document upright = document.AutoOrient();
            Assert.Equal((document[0].WidthPoints, document[0].HeightPoints), (upright[0].WidthPoints, upright[0].HeightPoints));
        }

        Assert.Equal(ExifOrientation.RightTop, fits.Identify(new MemoryStream(tiff)).Orientation);
        Assert.Equal(ExifOrientation.RightTop, TestImages.DecodeSingle(fits, tiff).Orientation);
    }

    [Fact]
    public void Limits_Reject_Negative_Metadata_Budgets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxExifProfileBytes = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxXmpProfileBytes = -1 });
        Assert.Equal(4 * 1024 * 1024, ImageDecodeLimits.Default.MaxExifProfileBytes);
        Assert.Equal(4 * 1024 * 1024, ImageDecodeLimits.Default.MaxXmpProfileBytes);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Malformed_Exif_Is_Preserved_Without_An_Orientation(string name)
    {
        IFormatCodec codec = Codec(name);
        byte[] garbage = [.. "MM\0*"u8, 0xFF, 0xFF, 0xFF, 0xF0, 1, 2, 3];
        RasterImage source = TestImages.Smooth(8, 8, PixelFormat.Rgb24).WithExifProfile(garbage);

        byte[] encoded = TestImages.Encode(codec, source);
        RasterImage decoded = TestImages.DecodeSingle(codec, encoded);

        Assert.Null(decoded.Orientation);
        Assert.Null(codec.Identify(new MemoryStream(encoded, writable: false)).Orientation);
        Assert.Equal(name == "tiff" ? [] : garbage, decoded.ExifProfile.ToArray());
        Assert.Equal((8, 8), (decoded.AutoOrient().Width, decoded.AutoOrient().Height));
    }

    [Fact]
    public void Jpeg_Leaves_Out_Metadata_Too_Large_For_One_Segment()
    {
        byte[] exif = new byte[JpegEncoder.MaxSegmentPayload - 5]; // one byte over with the 6-byte identifier
        ExifMetadata.Create(ExifOrientation.RightTop).CopyTo(exif, 0);
        RasterImage source = TestImages.Smooth(8, 8, PixelFormat.Rgb24).WithExifProfile(exif).WithXmpProfile(new byte[70_000]);

        RasterImage decoded = TestImages.DecodeSingle(new JpegCodec(), TestImages.Encode(new JpegCodec(), source));
        Assert.False(decoded.HasExifProfile);
        Assert.False(decoded.HasXmpProfile);

        byte[] fits = exif[..^1];
        RasterImage kept = TestImages.DecodeSingle(new JpegCodec(), TestImages.Encode(new JpegCodec(), source.WithExifProfile(fits)));
        Assert.Equal(fits, kept.ExifProfile.ToArray());
    }

    [Fact]
    public void Jpeg_Keeps_The_First_Exif_Segment_And_Ignores_Other_App1_Segments()
    {
        byte[] baseline = TestImages.Encode(new JpegCodec(), TestImages.Smooth(8, 8, PixelFormat.Gray8));
        byte[] first = [.. "Exif\0\0"u8, .. ExifMetadata.Create(ExifOrientation.BottomLeft, bigEndian: true)];
        byte[] second = [.. "Exif\0\0"u8, .. ExifMetadata.Create(ExifOrientation.RightTop)];
        byte[] extendedXmp = [.. "http://ns.adobe.com/xmp/extension/\0"u8, 1, 2, 3];
        byte[] jpeg = InsertJpegSegments(baseline, (0xE1, extendedXmp), (0xE1, first), (0xE1, second), (0xE1, [.. "Exif\0\0"u8]));

        RasterImage decoded = TestImages.DecodeSingle(new JpegCodec(), jpeg);

        Assert.Equal(ExifOrientation.BottomLeft, decoded.Orientation);
        Assert.False(decoded.HasXmpProfile);
        Assert.Equal(ExifOrientation.BottomLeft, new JpegCodec().Identify(new MemoryStream(jpeg)).Orientation);
    }

    [Fact]
    public void Png_Decodes_Compressed_Xmp_And_Exif_With_A_Jpeg_Identifier()
    {
        byte[] baseline = TestImages.Encode(new PngCodec(), TestImages.Pattern(6, 5, PixelFormat.Rgb24));
        byte[] compressedText = TestImages.Zlib(Xmp);
        byte[] itxt = [.. "XML:com.adobe.xmp"u8, 0, 1, 0, .. "en"u8, 0, 0, .. compressedText];
        byte[] exif = [.. "Exif\0\0"u8, .. ExifMetadata.Create(ExifOrientation.RightBottom, bigEndian: true)];
        byte[] png = InsertPngChunks(baseline, ("iTXt", itxt), ("eXIf", exif));

        RasterImage decoded = TestImages.DecodeSingle(new PngCodec(), png);

        Assert.Equal(Xmp, decoded.XmpProfile.ToArray());
        Assert.Equal(ExifOrientation.RightBottom, decoded.Orientation);
        Assert.Equal((byte)'M', decoded.ExifProfile[0]);
        Assert.Equal(ExifOrientation.RightBottom, new PngCodec().Identify(new MemoryStream(png)).Orientation);

        // A compressed packet that inflates past the budget is dropped.
        var limits = new ImageDecodeLimits { MaxXmpProfileBytes = Xmp.Length - 1 };
        Assert.False(TestImages.DecodeSingle(new PngCodec(limits), png).HasXmpProfile);
    }

    [Fact]
    public void Png_Ignores_Damaged_Or_Malformed_Metadata_Chunks()
    {
        byte[] baseline = TestImages.Encode(new PngCodec(), TestImages.Pattern(6, 5, PixelFormat.Gray8));
        byte[] exif = ExifMetadata.Create(ExifOrientation.RightTop);
        byte[] badCrc = InsertPngChunks(baseline, ("eXIf", exif));
        badCrc[IndexOf(badCrc, "eXIf"u8.ToArray()) + 4 + exif.Length] ^= 0xFF;
        byte[] truncatedItxt = InsertPngChunks(baseline, ("iTXt", [.. "XML:com.adobe.xmp"u8, 0, 0, 0, .. "en"u8]));
        byte[] otherKeyword = InsertPngChunks(baseline, ("iTXt", [.. "Comment"u8, 0, 0, 0, 0, 0, .. "hi"u8]));
        byte[] badDeflate = InsertPngChunks(baseline, ("iTXt", [.. "XML:com.adobe.xmp"u8, 0, 1, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7]));

        foreach (byte[] png in new[] { badCrc, truncatedItxt, otherKeyword, badDeflate })
        {
            RasterImage decoded = TestImages.DecodeSingle(new PngCodec(), png);
            Assert.False(decoded.HasExifProfile);
            Assert.False(decoded.HasXmpProfile);
            Assert.Null(new PngCodec().Identify(new MemoryStream(png)).Orientation);
        }
    }

    [Fact]
    public void Png_Exif_After_The_Image_Data_Is_Decoded_But_Not_Identified()
    {
        byte[] baseline = TestImages.Encode(new PngCodec(), TestImages.Pattern(6, 5, PixelFormat.Rgb24));
        int iend = IndexOf(baseline, "IEND"u8.ToArray()) - 4;
        byte[] chunk = PngChunk("eXIf", ExifMetadata.Create(ExifOrientation.RightTop));
        byte[] png = [.. baseline[..iend], .. chunk, .. baseline[iend..]];

        Assert.Equal(ExifOrientation.RightTop, TestImages.DecodeSingle(new PngCodec(), png).Orientation);
        Assert.Null(new PngCodec().Identify(new MemoryStream(png)).Orientation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tiff_Orientation_Tag_Is_Read_From_Both_Byte_Orders_And_Pages_Auto_Orient_Lazily(bool bigEndian)
    {
        byte[] xmp = "<x:xmpmeta/>"u8.ToArray();
        byte[] tiff = TiffTestWriter.Write(
            bigEndian,
            GrayPage(6, 4).Field(274, 3, 6).Field(700, 1, [.. xmp.Select(b => (uint)b)]),
            GrayPage(6, 4).Field(274, 3, 1),
            GrayPage(6, 4));
        var codec = new TiffCodec();

        DocumentInfo info = codec.Identify(new MemoryStream(tiff));
        using Document document = TestImages.Decode(codec, tiff);
        using Document upright = document.AutoOrient();

        Assert.Equal(ExifOrientation.RightTop, info.Orientation);
        RasterImage first = document[0].RenderToRaster();
        Assert.Equal(ExifOrientation.RightTop, first.Orientation);
        Assert.Equal(bigEndian ? (byte)'M' : (byte)'I', first.ExifProfile[0]);
        Assert.Equal(xmp, first.XmpProfile.ToArray());
        Assert.Equal(ExifOrientation.TopLeft, document[1].RenderToRaster().Orientation);
        Assert.Null(document[2].RenderToRaster().Orientation);

        Assert.False(upright[0].IsRaster);
        Assert.Equal((document[0].HeightPoints, document[0].WidthPoints), (upright[0].WidthPoints, upright[0].HeightPoints));
        Assert.Equal((document[2].WidthPoints, document[2].HeightPoints), (upright[2].WidthPoints, upright[2].HeightPoints));
        TestImages.AssertSameImage(first.AutoOrient(), upright[0].RenderToRaster());
        Assert.Equal((4, 6), (upright[0].RenderToRaster().Width, upright[0].RenderToRaster().Height));
    }

    [Fact]
    public void Tiff_Page_Without_An_Orientation_Tag_Auto_Orients_Without_Copying_Its_Pixels()
    {
        const int width = 2000;
        const int height = 1500;
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(width, height));
        using Document document = TestImages.Decode(new TiffCodec(), tiff);
        using Document upright = document.AutoOrient();

        // The least of a few renders: pooled buffers that other tests running in parallel took cost one more allocation.
        static long Allocated(DocumentPage page)
        {
            page.RenderToRaster(); // warm up
            long least = long.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                page.RenderToRaster();
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            return least;
        }

        long plain = Allocated(document[0]);
        long oriented = Allocated(upright[0]);

        Assert.InRange(plain, width * height, (width * height * 3L) / 2); // one decode of the page
        Assert.InRange(oriented, 0, plain + 4096); // and no AutoOrient copy on top of it
        TestImages.AssertSameImage(document[0].RenderToRaster(), upright[0].RenderToRaster());
    }

    [Fact]
    public void Tiff_Auto_Orient_Removes_The_Xmp_Orientation()
    {
        byte[] xmp = "<x:xmpmeta><rdf:Description tiff:Orientation=\"6\" tiff:Make=\"Docu\"/></x:xmpmeta>"u8.ToArray();
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(6, 4).Field(274, 3, 6).Field(700, 1, [.. xmp.Select(b => (uint)b)]));
        using Document document = TestImages.Decode(new TiffCodec(), tiff);
        using Document upright = document.AutoOrient();

        Assert.Equal(xmp, document[0].RenderToRaster().XmpProfile.ToArray());
        Assert.Equal(
            "<x:xmpmeta><rdf:Description tiff:Make=\"Docu\"/></x:xmpmeta>",
            System.Text.Encoding.UTF8.GetString(upright[0].RenderToRaster().XmpProfile));
    }

    [Theory]
    [InlineData(3, 0u)]
    [InlineData(3, 9u)]
    [InlineData(5, 6u)] // a RATIONAL
    [InlineData(4, 0xFFFFFFFFu)]
    public void Tiff_Ignores_An_Invalid_Orientation_Tag(ushort type, uint value)
    {
        TiffTestPage page = GrayPage(4, 3);
        page.Field(274, type, type == 5 ? [value, 1] : [value]);
        byte[] tiff = TiffTestWriter.Write(false, page);

        Assert.Null(new TiffCodec().Identify(new MemoryStream(tiff)).Orientation);
        RasterImage decoded = TestImages.DecodeSingle(new TiffCodec(), tiff);
        Assert.Null(decoded.Orientation);
        Assert.False(decoded.HasExifProfile);
    }

    [Theory]
    [InlineData(3, new uint[] { 6, 6 })] // inline, but not a single value
    [InlineData(3, new uint[] { 6, 6, 6 })] // out of line
    [InlineData(1, new uint[] { 6, 6, 6, 6, 6 })]
    [InlineData(4, new uint[] { 6, 1 })]
    public void Tiff_Ignores_A_Multi_Valued_Orientation_Tag(ushort type, uint[] values)
    {
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(6, 4).Field(274, type, values));

        Assert.Null(new TiffCodec().Identify(new MemoryStream(tiff)).Orientation);
        using Document document = TestImages.Decode(new TiffCodec(), tiff);
        RasterImage page = document[0].RenderToRaster();
        Assert.Null(page.Orientation);
        Assert.False(page.HasExifProfile);
        using Document upright = document.AutoOrient();
        Assert.Equal((document[0].WidthPoints, document[0].HeightPoints), (upright[0].WidthPoints, upright[0].HeightPoints));
        TestImages.AssertSameImage(page, upright[0].RenderToRaster());
    }

    [Fact]
    public void Tiff_Ignores_A_Multi_Valued_Orientation_Tag_Reaching_Past_The_File()
    {
        // Three SHORTs stored out of line, with the offset patched so that only the first value lies inside the file.
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(6, 4).Field(274, 3, 6, 6, 6));
        int entry = FindTiffEntry(tiff, 274);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(entry + 8), (uint)tiff.Length);
        tiff = [.. tiff, 6, 0];

        Assert.Null(new TiffCodec().Identify(new MemoryStream(tiff)).Orientation);
        Assert.Null(TestImages.DecodeSingle(new TiffCodec(), tiff).Orientation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Png_Identify_Checks_A_Huge_Exif_Chunk_Against_The_Input_Budget_Before_Allocating(bool seekable)
    {
        byte[] png = TruncatedPngWithExifChunk(4 * 1024 * 1024);
        var codec = new PngCodec(new ImageDecodeLimits { MaxInputBytes = 1024 });

        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageCodecException error = Assert.Throws<ImageCodecException>(() => codec.Identify(Input(png, seekable)));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(error.IsLimitExceeded, error.Message);
        Assert.True(allocated < 512 * 1024, $"{allocated} bytes allocated");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Png_Identify_Of_A_Truncated_Huge_Exif_Chunk_Allocates_Only_What_Arrives(bool seekable)
    {
        byte[] png = TruncatedPngWithExifChunk(4 * 1024 * 1024);
        var codec = new PngCodec();

        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageCodecException error = Assert.Throws<ImageCodecException>(() => codec.Identify(Input(png, seekable)));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(error.IsLimitExceeded, error.Message);
        Assert.True(allocated < 512 * 1024, $"{allocated} bytes allocated");
        await Assert.ThrowsAsync<ImageCodecException>(async () => await codec.IdentifyAsync(Input(png, seekable)));
    }

    [Fact]
    public void Png_Exif_With_The_Largest_Budget_Does_Not_Overflow()
    {
        var limits = new ImageDecodeLimits { MaxExifProfileBytes = int.MaxValue };
        byte[] baseline = TestImages.Encode(new PngCodec(), TestImages.Pattern(6, 5, PixelFormat.Rgb24));
        byte[] tagged = InsertPngChunks(baseline, ("eXIf", ExifMetadata.Create(ExifOrientation.RightTop)));
        Assert.Equal(ExifOrientation.RightTop, new PngCodec(limits).Identify(new MemoryStream(tagged)).Orientation);
        Assert.Equal(ExifOrientation.RightTop, TestImages.DecodeSingle(new PngCodec(limits), tagged).Orientation);

        // A chunk length past int.MaxValue (and past Array.MaxLength) is never cast to a negative array size.
        foreach (uint length in new uint[] { 0x7FFFFFFC, 0x80000000, 0xFFFFFFF0 })
        {
            byte[] png = TruncatedPngWithExifChunk(length);
            var unlimited = new PngCodec(limits with { MaxInputBytes = long.MaxValue });
            Assert.Throws<ImageCodecException>(() => unlimited.Identify(new MemoryStream(png)));
            Assert.Throws<ImageCodecException>(() => unlimited.Identify(Input(png, seekable: false)));
        }
    }

    [Fact]
    public async Task Jpeg_Identify_With_The_Largest_Exif_Budget_Reports_The_Orientation()
    {
        var codec = new JpegCodec(new ImageDecodeLimits { MaxExifProfileBytes = int.MaxValue });
        byte[] jpeg = TestImages.Encode(new JpegCodec(), Tagged(ExifOrientation.LeftBottom));

        Assert.Equal(ExifOrientation.LeftBottom, IdentifySync(codec, jpeg).Orientation);
        Assert.Equal(ExifOrientation.LeftBottom, (await codec.IdentifyAsync(new MemoryStream(jpeg))).Orientation);
        Assert.Equal(ExifOrientation.LeftBottom, TestImages.DecodeSingle(codec, jpeg).Orientation);
    }

    [Theory]
    [InlineData(TiffCompression.None)]
    [InlineData(TiffCompression.CcittGroup4)]
    public void Tiff_Writes_Orientation_And_Xmp_For_Every_Compression(TiffCompression compression)
    {
        var codec = new TiffCodec(compression: compression);
        RasterImage source = TestImages.Pattern(10, 7, PixelFormat.Mono1).WithOrientation(ExifOrientation.BottomLeft).WithXmpProfile(Xmp);

        RasterImage decoded = TestImages.DecodeSingle(codec, TestImages.Encode(codec, source));

        Assert.Equal(ExifOrientation.BottomLeft, decoded.Orientation);
        Assert.Equal(Xmp, decoded.XmpProfile.ToArray());
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Registry_AutoOrient_Writes_Upright_Pixels_With_Orientation_One(string name)
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        RasterImage source = Tagged(ExifOrientation.RightTop);
        byte[] input = TestImages.Encode(Codec(name), source);

        using MemoryStream output = Reencode(registry, input, mode: null);
        using var asyncOutput = new MemoryStream();
        await registry.AutoOrientAsync(new MemoryStream(input, writable: false), asyncOutput);

        Assert.Equal(output.ToArray(), asyncOutput.ToArray());
        DocumentInfo info = IdentifySync(registry, output.ToArray());
        Assert.Equal((16, 24), (info.Width, info.Height));
        Assert.Equal(ExifOrientation.TopLeft, info.Orientation);
        RasterImage upright = TestImages.DecodeSingle(Codec(name), output.ToArray());
        Assert.Equal(Xmp, upright.XmpProfile.ToArray());
        if (name != "jpeg")
        {
            TestImages.AssertSameImage(source.AutoOrient(), upright);
        }
        else
        {
            Assert.True(TestImages.MeanAbsoluteError(source.AutoOrient(), upright) < 6);
        }
    }

    [Theory]
    [InlineData(FlipMode.Horizontal)]
    [InlineData(FlipMode.Vertical)]
    public async Task Registry_Flip_Mirrors_Every_Page_In_The_Same_Format(FlipMode mode)
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        RasterImage a = TestImages.Pattern(9, 5, PixelFormat.Rgba32).WithOrientation(ExifOrientation.BottomRight);
        RasterImage b = TestImages.Pattern(7, 3, PixelFormat.Mono1);
        byte[] tiff = TestImages.Encode(new TiffCodec(), new Document([DocumentPage.FromRaster(a), DocumentPage.FromRaster(b)]));

        using MemoryStream output = Reencode(registry, tiff, mode);
        using var asyncOutput = new MemoryStream();
        await registry.FlipAsync(new MemoryStream(tiff, writable: false), asyncOutput, mode);

        Assert.Equal(output.ToArray(), asyncOutput.ToArray());
        using Document flipped = TestImages.Decode(new TiffCodec(), output.ToArray());
        TestImages.AssertSameImage(a.Flip(mode), flipped[0].RenderToRaster());
        TestImages.AssertSameImage(b.Flip(mode), flipped[1].RenderToRaster());
        Assert.Equal(ExifOrientation.TopLeft, flipped[0].RenderToRaster().Orientation);
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Flip(new MemoryStream(tiff), new MemoryStream(), (FlipMode)5));
        var same = new MemoryStream(tiff);
        Assert.Throws<ArgumentException>(() => registry.AutoOrient(same, same));
    }

    [Fact]
    public void Metadata_Survives_Conversion_Between_Formats()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        byte[] jpeg = TestImages.Encode(new JpegCodec(), Tagged(ExifOrientation.LeftTop, bigEndian: true));

        using var png = new MemoryStream();
        registry.Convert(new MemoryStream(jpeg), png, DocumentFormat.Png);
        RasterImage fromPng = TestImages.DecodeSingle(new PngCodec(), png.ToArray());

        Assert.Equal(ExifOrientation.LeftTop, fromPng.Orientation);
        Assert.Equal(Xmp, fromPng.XmpProfile.ToArray());
        Assert.Equal(TestImages.DecodeSingle(new JpegCodec(), jpeg).ExifProfile.ToArray(), fromPng.ExifProfile.ToArray());
    }

    /// <summary>An EXIF profile whose IFD0 holds a Make tag (out of line) and an Orientation tag.</summary>
    private static byte[] ExifWithMakeTag(ExifOrientation orientation, bool bigEndian)
    {
        byte[] exif = new byte[8 + 2 + 24 + 4 + 8];
        exif[0] = exif[1] = bigEndian ? (byte)'M' : (byte)'I';
        void U16(int at, int value)
        {
            if (bigEndian) { BinaryPrimitives.WriteUInt16BigEndian(exif.AsSpan(at), (ushort)value); }
            else { BinaryPrimitives.WriteUInt16LittleEndian(exif.AsSpan(at), (ushort)value); }
        }

        void U32(int at, int value)
        {
            if (bigEndian) { BinaryPrimitives.WriteUInt32BigEndian(exif.AsSpan(at), (uint)value); }
            else { BinaryPrimitives.WriteUInt32LittleEndian(exif.AsSpan(at), (uint)value); }
        }

        U16(2, 42);
        U32(4, 8);
        U16(8, 2);
        U16(10, 0x010F); // Make, ASCII, 8 bytes, out of line
        U16(12, 2);
        U32(14, 8);
        U32(18, 38);
        U16(22, ExifMetadata.OrientationTag);
        U16(24, 3);
        U32(26, 1);
        U16(30, (int)orientation);
        "DocuNet\0"u8.CopyTo(exif.AsSpan(38));
        return exif;
    }

    private static DocumentInfo IdentifySync(IFormatCodec codec, byte[] data) => codec.Identify(new MemoryStream(data, writable: false));

    private static DocumentInfo IdentifySync(CodecRegistry registry, byte[] data) => registry.Identify(new MemoryStream(data, writable: false));

    /// <summary>Runs the synchronous <see cref="CodecRegistry.Flip"/> (with a mode) or <see cref="CodecRegistry.AutoOrient"/>.</summary>
    private static MemoryStream Reencode(CodecRegistry registry, byte[] input, FlipMode? mode)
    {
        var output = new MemoryStream();
        if (mode is { } flip)
        {
            registry.Flip(new MemoryStream(input, writable: false), output, flip);
        }
        else
        {
            registry.AutoOrient(new MemoryStream(input, writable: false), output);
        }

        return output;
    }

    private static TiffTestPage GrayPage(int width, int height)
    {
        byte[] pixels = new byte[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i * 7);
        }

        return new TiffTestPage { Strips = [pixels] }
            .Field(256, 3, (uint)width)
            .Field(257, 3, (uint)height)
            .Field(258, 3, 8)
            .Field(259, 3, 1)
            .Field(262, 3, 1)
            .Field(277, 3, 1)
            .Field(278, 3, (uint)height);
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        int index = data.AsSpan().IndexOf(pattern);
        Assert.True(index >= 0);
        return index;
    }

    /// <summary>Inserts marker segments right after the SOI marker.</summary>
    private static byte[] InsertJpegSegments(byte[] jpeg, params (byte Marker, byte[] Payload)[] segments)
    {
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        foreach ((byte marker, byte[] payload) in segments)
        {
            output.Write([0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2)]);
            output.Write(payload);
        }

        output.Write(jpeg, 2, jpeg.Length - 2);
        return output.ToArray();
    }

    /// <summary>A PNG cut off 16 bytes into an <c>eXIf</c> chunk that claims <paramref name="length"/> bytes.</summary>
    private static byte[] TruncatedPngWithExifChunk(uint length)
    {
        const int afterIhdr = 8 + 12 + 13;
        byte[] baseline = TestImages.Encode(new PngCodec(), TestImages.Pattern(6, 5, PixelFormat.Gray8));
        byte[] header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, length);
        "eXIf"u8.CopyTo(header.AsSpan(4));
        return [.. baseline[..afterIhdr], .. header, .. ExifMetadata.Create(ExifOrientation.RightTop)[..16]];
    }

    private static Stream Input(byte[] data, bool seekable) =>
        seekable ? new MemoryStream(data, writable: false) : new NonSeekableStream(data);

    /// <summary>Finds the IFD0 entry for <paramref name="tag"/> in a little-endian TIFF.</summary>
    private static int FindTiffEntry(byte[] tiff, ushort tag)
    {
        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(ifd));
        for (int i = 0; i < count; i++)
        {
            int entry = ifd + 2 + (i * 12);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry)) == tag)
            {
                return entry;
            }
        }

        throw new InvalidOperationException($"tag {tag} not found");
    }

    /// <summary>Inserts chunks right after IHDR.</summary>
    private static byte[] InsertPngChunks(byte[] png, params (string Type, byte[] Data)[] chunks)
    {
        const int afterIhdr = 8 + 12 + 13;
        using var output = new MemoryStream();
        output.Write(png, 0, afterIhdr);
        foreach ((string type, byte[] data) in chunks)
        {
            output.Write(PngChunk(type, data));
        }

        output.Write(png, afterIhdr, png.Length - afterIhdr);
        return output.ToArray();
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        byte[] chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        typeBytes.CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), TestImages.ReferenceCrc32([.. typeBytes, .. data]));
        return chunk;
    }

    /// <summary>A non-seekable stream with synchronous and asynchronous reads, serving odd-sized chunks.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_inner.Read(buffer.Span[..Math.Min(buffer.Length, 7)]));

        public override void Flush()
        {
            // Read-only.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
