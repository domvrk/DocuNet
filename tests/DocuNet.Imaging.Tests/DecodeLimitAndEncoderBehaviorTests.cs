using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// <see cref="ImageDecodeLimits"/> validation, the cumulative TIFF pixel budget, single-image encoders keeping page 1,
/// the JPEG default quality, and PNG's tolerance of damaged ancillary chunks.
/// </summary>
public sealed class DecodeLimitAndEncoderBehaviorTests
{
    // ---- ImageDecodeLimits ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Every_Limit_Rejects_Zero_And_Negative_Values_On_Init(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxWidth = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxHeight = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxPixelBufferBytes = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxTotalPixelBytes = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxPages = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxIccProfileBytes = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxTotalIccProfileBytes = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageDecodeLimits.Default with { MaxPages = value });
    }

    [Fact]
    public void Defaults_Are_Unchanged_And_Valid_Values_Round_Trip()
    {
        ImageDecodeLimits d = ImageDecodeLimits.Default;
        Assert.Equal((65_535, 65_535, 128L << 20, 512L << 20, 10_000, 256L << 20), (d.MaxWidth, d.MaxHeight, d.MaxPixelBufferBytes, d.MaxTotalPixelBytes, d.MaxPages, d.MaxInputBytes));
        Assert.Equal(4 * 1024 * 1024, d.MaxIccProfileBytes);
        Assert.Equal(16L * 1024 * 1024, d.MaxTotalIccProfileBytes);

        var custom = new ImageDecodeLimits { MaxWidth = 1, MaxHeight = 2, MaxPixelBufferBytes = 3, MaxTotalPixelBytes = 4, MaxPages = 5, MaxInputBytes = 0, MaxIccProfileBytes = 6, MaxTotalIccProfileBytes = 7 };
        Assert.Equal((1, 2, 3L, 4L, 5, 0L), (custom.MaxWidth, custom.MaxHeight, custom.MaxPixelBufferBytes, custom.MaxTotalPixelBytes, custom.MaxPages, custom.MaxInputBytes));
        Assert.Equal(6, custom.MaxIccProfileBytes);
        Assert.Equal(7, custom.MaxTotalIccProfileBytes);
        Assert.Equal(new ImageDecodeLimits(), ImageDecodeLimits.Default); // record equality still covers every limit
    }

    // ---- TIFF cumulative pixel budget (decompression-bomb guard) ---------------------------------------------------

    [Fact]
    public void Tiff_Enforces_Pixel_Budgets_Per_Page_Matching_Pdf()
    {
        // Eight 100x100 Gray8 pages: 10,000 bytes each (80,000 across all pages).
        RasterImage page = Pattern(100, 100, PixelFormat.Gray8);
        var source = new Document(Enumerable.Range(0, 8).Select(_ => DocumentPage.FromRaster(page)));
        byte[] tiff = Encode(new TiffCodec(), source);

        // Because pages decode lazily one at a time, MaxTotalPixelBytes applies per page (not summed across the file),
        // so all 8 pages open and decode cleanly even when 8 * 10,000 > 50,000.
        var perPage = new TiffCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 50_000 });
        using (Document all = Decode(perPage, tiff))
        {
            Assert.Equal(8, all.PageCount);
            AssertSameImage(page, all.Pages[7].RenderToRaster());
        }

        // A single page that exceeds MaxTotalPixelBytes is rejected up front...
        ImageCodecException totalEx = Assert.Throws<ImageCodecException>(() =>
            Decode(new TiffCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 9_999 }), tiff));
        Assert.True(totalEx.IsLimitExceeded);
        Assert.Contains("per-page pixel limit", totalEx.Message);

        // ...and the per-page MaxPixelBufferBytes limit still applies on its own.
        ImageCodecException bufferEx = Assert.Throws<ImageCodecException>(() =>
            Decode(new TiffCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 9_999 }), tiff));
        Assert.True(bufferEx.IsLimitExceeded);
    }

    // ---- Single-image encoders ------------------------------------------------------------------------------------

    public static TheoryData<string> SingleImageCodecs => new() { "png", "jpeg", "bmp" };

    [Theory]
    [MemberData(nameof(SingleImageCodecs))]
    public void Single_Image_Encoders_Write_Only_The_First_Page_Of_A_Multi_Page_Document(string name)
    {
        IFormatCodec codec = name switch
        {
            "png" => new PngCodec(),
            "jpeg" => new JpegCodec(),
            _ => new BmpCodec(),
        };
        RasterImage first = Pattern(12, 7, PixelFormat.Rgb24);
        RasterImage second = Pattern(30, 40, PixelFormat.Rgb24);
        using var document = new Document([DocumentPage.FromRaster(first), DocumentPage.FromRaster(second)]);

        RasterImage decoded = DecodeSingle(codec, Encode(codec, document));
        Assert.Equal((first.Width, first.Height), (decoded.Width, decoded.Height));
    }

    // ---- JPEG quality ----------------------------------------------------------------------------------------------

    [Fact]
    public void Jpeg_Uses_Quality_90_When_EncodeOptions_Quality_Is_Not_Set()
    {
        var codec = new JpegCodec();
        RasterImage image = Smooth(32, 32, PixelFormat.Rgb24);

        byte[] unspecified = Encode(codec, image);
        Assert.Equal(Encode(codec, image, new EncodeOptions { Quality = 90 }), unspecified);
        Assert.Equal(unspecified, Encode(codec, image, new EncodeOptions { RenderDpi = 300 }));
        Assert.NotEqual(unspecified, Encode(codec, image, new EncodeOptions { Quality = 30 }));
    }

    // ---- PNG ancillary chunks --------------------------------------------------------------------------------------

    [Fact]
    public void Png_Ancillary_Chunks_With_A_Bad_Crc_Are_Ignored_But_Critical_Ones_Are_Rejected()
    {
        var codec = new PngCodec();
        RasterImage image = Pattern(5, 4, PixelFormat.Rgba32);
        byte[] png = Encode(codec, image);

        // A damaged tEXt, and a damaged second pHYs (which would otherwise be a duplicate), are discarded as if absent.
        Assert.True(FindChunk(png, "pHYs") > 0);
        byte[] phys = [0, 0, 0, 40, 0, 0, 0, 40, 1];
        byte[] damaged = InsertChunk(InsertChunk(png, "IDAT", "pHYs", phys, corruptCrc: true), "IEND", "tEXt", "Comment\0hello"u8.ToArray(), corruptCrc: true);
        RasterImage decoded = DecodeSingle(codec, damaged);
        AssertSameImage(image, decoded);

        // The same pHYs with a valid CRC is read, and rejected as a duplicate.
        Assert.Contains("duplicate", Assert.Throws<ImageCodecException>(() => Decode(codec, InsertChunk(png, "IDAT", "pHYs", phys, corruptCrc: false))).Message);

        // A damaged critical chunk still rejects the file.
        byte[] badIdat = (byte[])png.Clone();
        int idat = FindChunk(badIdat, "IDAT");
        badIdat[idat + 8] ^= 0x01;
        Assert.Contains("CRC", Assert.Throws<ImageCodecException>(() => Decode(codec, badIdat)).Message);

        // An ancillary chunk with a bad CRC before IHDR is still a misplaced IHDR, not silently skipped past.
        byte[] text = InsertChunk(png, "IHDR", "tEXt", "a\0b"u8.ToArray(), corruptCrc: true);
        Assert.Throws<ImageCodecException>(() => Decode(codec, text));
    }

    [Theory]
    [InlineData((byte)4)]
    [InlineData((byte)6)]
    public void Png_tRNS_In_An_Image_With_An_Alpha_Channel_Is_Ignored(byte colorType)
    {
        int channels = colorType == 4 ? 2 : 4;
        byte[] png = PngTestWriter.Write(3, 2, colorType, 8, (x, y) => [.. Enumerable.Repeat(x * 40 + y, channels - 1), 128],
            transparency: [0, 0]);

        RasterImage decoded = DecodeSingle(new PngCodec(), png);
        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        Assert.Equal(128, decoded.GetPixel(2, 1).A); // the image's own alpha, untouched
        Assert.Equal(2 * 40 + 1, decoded.GetPixel(2, 1).R);
    }

    [Fact]
    public void Png_Malformed_tRNS_For_Gray_And_Rgb_Is_Still_Rejected()
    {
        byte[] gray = PngTestWriter.Write(2, 2, 0, 8, (x, _) => [x], transparency: [0, 0, 0]);
        Assert.Contains("tRNS", Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), gray)).Message);
        byte[] rgb = PngTestWriter.Write(2, 2, 2, 8, (x, _) => [x, x, x], transparency: [0, 0]);
        Assert.Contains("tRNS", Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), rgb)).Message);
    }

    /// <summary>Inserts a chunk before the first chunk of type <paramref name="before"/>, optionally with a wrong CRC.</summary>
    private static byte[] InsertChunk(byte[] png, string before, string type, byte[] data, bool corruptCrc)
    {
        int at = FindChunk(png, before);
        byte[] chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        uint crc = ReferenceCrc32(chunk.AsSpan(4, 4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), corruptCrc ? ~crc : crc);
        return [.. png[..at], .. chunk, .. png[at..]];
    }

    private static int FindChunk(byte[] png, string type)
    {
        int pos = 8;
        while (pos + 8 <= png.Length)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == type)
            {
                return pos;
            }

            pos += 12 + length;
        }

        throw new InvalidOperationException($"No {type} chunk.");
    }
}
