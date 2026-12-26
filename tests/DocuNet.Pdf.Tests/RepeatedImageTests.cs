using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using MetadataReader = System.Reflection.Metadata.MetadataReader;

namespace DocuNet.Pdf.Tests;

/// <summary>Images repeated in a document are stored once, and only images that are stored alike are ever shared.</summary>
public sealed class RepeatedImageTests
{
    private static readonly PdfImageEncodingOptions Jpeg = new() { Compression = PdfImageCompression.Jpeg };

    public static TheoryData<PixelFormat> Formats => [.. Enum.GetValues<PixelFormat>()];

    public static TheoryData<ExifOrientation> Orientations => [.. Enum.GetValues<ExifOrientation>()];

    private static int ImageObjects(byte[] pdf) => Encoding.Latin1.GetString(pdf).Split("/Subtype /Image").Length - 1;

    private static byte[] ImagePages(PdfImageEncodingOptions? options, params RasterImage[] images)
    {
        var builder = new PdfDocumentBuilder();
        foreach (RasterImage image in images)
        {
            builder.AddImagePage(image, options);
        }

        return builder.ToArray();
    }

    private static byte[] Streamed(PdfImageEncodingOptions? options, params RasterImage[] images) =>
        Encode(new PdfCodec(imageOptions: options), new Document(images.Select(DocumentPage.FromRaster)));

    /// <summary>Every page must show exactly what a document holding only that page shows.</summary>
    private static void AssertPagesMatch(byte[] pdf, PdfImageEncodingOptions? options, params RasterImage[] images)
    {
        using PdfDocument document = PdfDocument.Open(pdf);
        Assert.Equal(images.Length, document.Pages.Count);
        for (int i = 0; i < images.Length; i++)
        {
            using PdfDocument alone = PdfDocument.Open(ImagePages(options, images[i]));
            Assert.Equal(
                (alone.Pages[0].MediaBox.Width, alone.Pages[0].MediaBox.Height),
                (document.Pages[i].MediaBox.Width, document.Pages[i].MediaBox.Height));
            AssertPixelsEqual(alone.Pages[0].Render(72), document.Pages[i].Render(72));
            AssertPixelsEqual(
                Assert.Single(alone.Pages[0].GetImageXObjects()).ToRasterImage(),
                Assert.Single(document.Pages[i].GetImageXObjects()).ToRasterImage());
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void The_Same_Content_Is_Stored_Once_However_It_Is_Added(PixelFormat format)
    {
        RasterImage image = Pattern(21, 10, format);
        int single = ImageObjects(ImagePages(null, image));

        byte[] pdf = new PdfDocumentBuilder()
            .AddImagePage(image)
            .AddImagePage(image, new PdfImageEncodingOptions())
            .AddImagePage(Pattern(21, 10, format))
            .AddPage(p => p.DrawImage(image, 0, 0, 40, 20).DrawImage(Pattern(21, 10, format), 50, 0, 40, 20))
            .ToArray();

        Assert.Equal(single, ImageObjects(pdf));
        AssertPagesMatch(ImagePages(null, image, image, Pattern(21, 10, format)), null, image, image, image);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Changing_Any_Pixel_Between_Two_Pages_Stores_Two_Images(PixelFormat format)
    {
        // The last row ends inside a 16-byte block, so the tail of the pixels is covered too.
        foreach ((int x, int y) in new[] { (0, 0), (10, 5), (20, 9) })
        {
            RasterImage image = Pattern(21, 10, format);
            RasterImage before = Pattern(21, 10, format);
            int single = ImageObjects(ImagePages(null, image));
            PdfDocumentBuilder builder = new PdfDocumentBuilder().AddImagePage(image);

            image.SetPixel(x, y, before.GetPixel(x, y).R > 127 ? new RgbaColor(0, 0, 0) : new RgbaColor(255, 255, 255));
            byte[] pdf = builder.AddImagePage(image).AddImagePage(before).ToArray();

            Assert.Equal(2 * single, ImageObjects(pdf));
            AssertPagesMatch(pdf, null, before, image, before);
        }
    }

    [Fact]
    public void Images_With_The_Same_Bytes_But_Another_Size_Format_Or_Alpha_Are_Not_Shared()
    {
        byte[] bytes = [.. Pattern(12, 8, PixelFormat.Rgba32).ReadOnlyData];
        byte[] otherAlpha = (byte[])bytes.Clone();
        otherAlpha[^1] ^= 1;
        RasterImage[] images =
        [
            new(12, 8, PixelFormat.Rgba32, bytes),
            new(8, 12, PixelFormat.Rgba32, bytes),
            new(12, 8, PixelFormat.Bgra32, bytes),
            new(16, 8, PixelFormat.Rgb24, bytes),
            new(16, 8, PixelFormat.Bgr24, bytes),
            new(48, 8, PixelFormat.Gray8, bytes),
            new(24, 8, PixelFormat.GrayAlpha16, bytes),
            new(24, 8, PixelFormat.Gray16, bytes),
            new(12, 8, PixelFormat.Rgba32, otherAlpha),
        ];

        byte[] pdf = ImagePages(null, images);

        Assert.Equal(images.Sum(i => ImageObjects(ImagePages(null, i))), ImageObjects(pdf));
        AssertPagesMatch(pdf, null, images);
        AssertPagesMatch(ImagePages(Jpeg, images), Jpeg, images);
    }

    [Fact]
    public void Images_With_Another_Icc_Profile_Are_Not_Shared()
    {
        RasterImage plain = Pattern(20, 10, PixelFormat.Rgb24);
        byte[] profile = IccTestProfiles.Srgb();
        byte[] other = (byte[])profile.Clone();
        other[^1] ^= 1;
        RasterImage[] images = [plain, plain.WithIccProfile(profile), plain.WithIccProfile(other), plain.WithIccProfile(profile)];

        byte[] pdf = ImagePages(null, images);

        Assert.Equal(3, ImageObjects(pdf));
        AssertPagesMatch(pdf, null, images);
    }

    [Fact]
    public void Images_With_Another_Resolution_Are_Shared_And_Keep_Their_Page_Sizes()
    {
        RasterImage[] images = [Pattern(20, 10, PixelFormat.Rgb24), Pattern(20, 10, PixelFormat.Rgb24, 144, 36), Pattern(20, 10, PixelFormat.Rgb24, 36, 36)];

        foreach (byte[] pdf in new[] { ImagePages(null, images), Streamed(null, images) })
        {
            Assert.Equal(1, ImageObjects(pdf));
            using PdfDocument document = PdfDocument.Open(pdf);
            Assert.Equal([(20.0, 10.0), (10.0, 20.0), (40.0, 20.0)], document.Pages.Select(p => (p.MediaBox.Width, p.MediaBox.Height)));
        }
    }

    [Fact]
    public void Metadata_Prevents_Sharing_Only_Where_It_Is_Stored()
    {
        // A JPEG stream carries the resolution, EXIF and XMP: one image must never be stored with those of another.
        RasterImage plain = Pattern(20, 10, PixelFormat.Rgb24);
        RasterImage[] images =
        [
            plain,
            plain.WithExifProfile(new ExifProfile().SetString(ExifTag.Artist, "A")),
            plain.WithExifProfile(new ExifProfile().SetString(ExifTag.Artist, "B")),
            plain.WithXmpProfile("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>"u8),
            Pattern(20, 10, PixelFormat.Rgb24, 144, 144),
        ];

        Assert.Equal(1, ImageObjects(ImagePages(null, [.. images, .. images])));

        byte[] pdf = ImagePages(Jpeg, [.. images, .. images]);
        Assert.Equal(images.Length, ImageObjects(pdf));
        using PdfDocument document = PdfDocument.Open(pdf);
        for (int i = 0; i < document.Pages.Count; i++)
        {
            using PdfDocument alone = PdfDocument.Open(ImagePages(Jpeg, images[i % images.Length]));
            Assert.Equal(SingleImage(alone).RawData.ToArray(), Assert.Single(document.Pages[i].GetImageXObjects()).RawData.ToArray());
        }
    }

    [Theory]
    [MemberData(nameof(Orientations))]
    public void Turned_Images_Are_Shared_Only_With_Images_Stored_The_Same_Way(ExifOrientation orientation)
    {
        RasterImage stored = Pattern(20, 10, PixelFormat.Rgb24, 144, 72);
        RasterImage turned = stored.WithOrientation(orientation);
        RasterImage[] images = [stored, turned, turned, turned.AutoOrient()];

        foreach (byte[] pdf in new[] { ImagePages(null, images), Streamed(null, images) })
        {
            Assert.Equal(orientation == ExifOrientation.TopLeft ? 1 : 2, ImageObjects(pdf));
            AssertPagesMatch(pdf, null, images);
        }

        // Drawn images are not turned, so they share the stored pixels.
        Assert.Equal(1, ImageObjects(new PdfDocumentBuilder().AddImagePage(stored).AddPage(p => p.DrawImage(turned, 0, 0, 40, 20)).ToArray()));
    }

    [Theory]
    [InlineData(PdfImageCompression.Flate)]
    [InlineData(PdfImageCompression.Jpeg)]
    public async Task Streamed_And_Asynchronous_Output_Equals_The_Builder_With_Repeated_Images(PdfImageCompression compression)
    {
        var options = new PdfImageEncodingOptions { Compression = compression };
        RasterImage a = Pattern(20, 10, PixelFormat.Rgba32);
        RasterImage b = Pattern(20, 11, PixelFormat.Gray8);
        RasterImage[] images = [a, b, Pattern(20, 10, PixelFormat.Rgba32), a, b];
        byte[] expected = ImagePages(options, images);
        using var streamed = new MemoryStream();
        using var saved = new MemoryStream();

        await new PdfCodec(imageOptions: options).EncodeAsync(new Document(images.Select(DocumentPage.FromRaster)), streamed);
        await new PdfDocumentBuilder().AddImagePage(a, options).AddImagePage(b, options).AddImagePage(a, options)
            .AddImagePage(a, options).AddImagePage(b, options).SaveAsync(saved);

        Assert.Equal(3, ImageObjects(expected)); // two images and one soft mask
        Assert.Equal(expected, Streamed(options, images));
        Assert.Equal(expected, streamed.ToArray());
        Assert.Equal(expected, saved.ToArray());
        AssertPagesMatch(expected, options, images);
    }

    [Fact]
    public void Merged_Documents_With_Repeated_Images_Keep_Every_Page()
    {
        RasterImage a = Pattern(20, 10, PixelFormat.Rgba32);
        RasterImage b = Pattern(20, 10, PixelFormat.Gray8);
        using var merged = new MemoryStream();

        PdfMerger.Merge([new MemoryStream(ImagePages(null, a, b, a)), new MemoryStream(ImagePages(null, b, b, a))], merged);

        AssertPagesMatch(merged.ToArray(), null, a, b, a, b, b, a);
    }

    [Fact]
    public void A_Jpeg_File_Is_Stored_Once_And_Compared_In_Full()
    {
        byte[] file = Encode(new JpegCodec(), Document.FromRaster(Pattern(20, 10, PixelFormat.Rgb24).WithExifProfile(new ExifProfile().SetString(ExifTag.Artist, "A"))));
        byte[] sameLength = (byte[])file.Clone();
        sameLength[Encoding.Latin1.GetString(file).IndexOf("A\0", StringComparison.Ordinal)]++;
        byte[] reused = (byte[])file.Clone();
        PdfDocumentBuilder builder = new PdfDocumentBuilder().AddJpegPage(reused).AddJpegPage(file, 144, 36);
        sameLength.CopyTo(reused, 0); // a caller's buffer may be reused for the next file

        byte[] pdf = builder.AddJpegPage(reused).AddJpegPage(sameLength).AddJpegPage(file).ToArray();

        Assert.Equal(3, ImageObjects(pdf)); // only the last file of a length is remembered
        using PdfDocument document = PdfDocument.Open(pdf);
        byte[][] expected = [file, file, sameLength, sameLength, file];
        Assert.Equal(expected, document.Pages.Select(p => Assert.Single(p.GetImageXObjects()).RawData.ToArray()));
        Assert.Equal((10.0, 20.0), (document.Pages[1].MediaBox.Width, document.Pages[1].MediaBox.Height));
    }

    [Fact]
    public void Repeated_Images_Are_Not_Encoded_Again()
    {
        RasterImage image = Pattern(400, 400, PixelFormat.Rgb24);
        PdfDocumentBuilder builder = new PdfDocumentBuilder().AddImagePage(image).AddPage(p => p.DrawImage(image, 0, 0, 40, 40));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            builder.AddImagePage(image).AddPage(p => p.DrawImage(image, 0, 0, 40, 40));
        }

        // One encoding allocates more than the 480 KB of filtered rows.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 400_000);
    }

    [Fact]
    public void The_Builder_Keeps_No_Pixels_And_Forgets_The_Images_Of_A_Failed_Page()
    {
        var builder = new PdfDocumentBuilder();
        (WeakReference added, WeakReference drawn) = Add(builder);

        GC.GetTotalMemory(forceFullCollection: true);

        Assert.False(added.IsAlive);
        Assert.False(drawn.IsAlive);
        Assert.Throws<InvalidOperationException>(() => builder.AddPage(p =>
        {
            p.DrawImage(Pattern(7, 5, PixelFormat.Rgb24), 0, 0, 40, 20);
            throw new InvalidOperationException();
        }));
        byte[] pdf = builder.AddPage(p => p.DrawImage(Pattern(7, 5, PixelFormat.Rgb24), 0, 0, 40, 20)).ToArray();
        Assert.Equal(3, ImageObjects(pdf));

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference, WeakReference) Add(PdfDocumentBuilder builder)
        {
            RasterImage added = Pattern(20, 10, PixelFormat.Rgb24);
            RasterImage drawn = Pattern(20, 10, PixelFormat.Gray8);
            builder.AddImagePage(added).AddPage(p => p.DrawImage(drawn, 0, 0, 40, 20));
            return (new WeakReference(added), new WeakReference(drawn));
        }
    }

    [Fact]
    public void The_Hash_Is_The_Whole_Sha256_Digest_And_Tells_Images_Apart()
    {
        var hasher = new ImageContentHasher();
        RasterImage image = Pattern(21, 3, PixelFormat.Rgb24);
        ImageContentKey key = hasher.GetKey(image, PdfImageEncodingOptions.Default);

        Assert.Equal(SHA256.HashData(image.ReadOnlyData), MemoryMarshal.AsBytes([key.Pixels]).ToArray());
        Assert.Equal(key, hasher.GetKey(Pattern(21, 3, PixelFormat.Rgb24), new PdfImageEncodingOptions()));
        Assert.NotEqual(key, hasher.GetKey(image, Jpeg));

        var seen = new HashSet<ImageContentKey> { key };
        for (int bit = 0; bit < image.Data.Length * 8; bit++)
        {
            image.Data[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.True(seen.Add(hasher.GetKey(image, PdfImageEncodingOptions.Default)));
            image.Data[bit / 8] ^= (byte)(1 << (bit % 8));
        }

        Assert.Equal(key, hasher.GetKey(image, PdfImageEncodingOptions.Default));
    }

    /// <summary>Without OpenSSL, any use of cryptography ends a process on Linux, so images are stored without it.</summary>
    [Fact]
    public void Without_A_Hash_No_Image_Is_Shared()
    {
        var hasher = new ImageContentHasher(canHash: false);
        RasterImage image = Pattern(21, 3, PixelFormat.Rgb24);
        Assert.NotEqual(hasher.GetKey(image, PdfImageEncodingOptions.Default), hasher.GetKey(image, PdfImageEncodingOptions.Default));
    }

    /// <summary>A cipher or MAC with a fixed nonce must not come back as a hash.</summary>
    [Fact]
    public void The_Pdf_Library_Does_Not_Reference_AesGcm()
    {
        using var file = new PEReader(File.OpenRead(typeof(PdfDocumentBuilder).Assembly.Location));
        MetadataReader metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(file);
        string[] types = [.. metadata.TypeReferences.Select(t => metadata.GetString(metadata.GetTypeReference(t).Name))];

        Assert.Contains(nameof(SHA256), types);
        Assert.DoesNotContain(nameof(AesGcm), types);
    }

    [Fact]
    public void A_Rejected_Jpeg_File_Does_Not_Replace_The_Remembered_One()
    {
        byte[] file = Encode(new JpegCodec(), Document.FromRaster(Pattern(20, 10, PixelFormat.Rgb24)));
        byte[] sameLength = (byte[])file.Clone();
        sameLength[^3] ^= 1; // entropy-coded data
        PdfDocumentBuilder builder = new PdfDocumentBuilder().AddJpegPage(file);

        Assert.Throws<ArgumentException>(() => builder.AddJpegPage(sameLength, dpiX: 1e10)); // rounds to a page of no width
        Assert.Throws<ArgumentException>(() => builder.AddJpegPage(sameLength, dpiY: 1e10));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddJpegPage(sameLength, dpiX: -1));
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(WithSize(file, 0, 10)));
        Assert.True(Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(WithSize(file, 65535, 65535))).IsLimitExceeded);
        Assert.Throws<ArgumentException>(() => builder.AddJpegPage(file, dpiX: 1e10)); // also when the file is known

        byte[] pdf = builder.AddJpegPage(file).ToArray();

        Assert.Equal(1, ImageObjects(pdf)); // the file is still the last one of its length
        using PdfDocument document = PdfDocument.Open(pdf);
        Assert.Equal(2, document.Pages.Count);
        Assert.All(document.Pages, p => Assert.Equal(file, Assert.Single(p.GetImageXObjects()).RawData.ToArray()));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, 26754, 26755, true)] // 2,147,409,810 bytes
    [InlineData(PixelFormat.Rgb24, 26755, 26755, false)] // 2,147,490,075 bytes
    [InlineData(PixelFormat.Gray8, 65535, 32767, true)]
    [InlineData(PixelFormat.Gray8, 65535, 32769, false)]
    public void Jpeg_Files_Are_Limited_To_Sizes_That_Can_Be_Decoded(PixelFormat format, int width, int height, bool accepted)
    {
        byte[] file = WithSize(Encode(new JpegCodec(), Document.FromRaster(Pattern(20, 10, format))), width, height);
        var builder = new PdfDocumentBuilder();

        if (accepted)
        {
            using PdfDocument document = PdfDocument.Open(builder.AddJpegPage(file).AddJpegPage(file).ToArray());
            PdfImageXObject image = Assert.Single(document.Pages[1].GetImageXObjects());
            Assert.Equal((width, height), (image.Width, image.Height));
        }
        else
        {
            Assert.True(Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(file)).IsLimitExceeded);
        }
    }

    /// <summary>A copy of a baseline JPEG file whose frame header states another size.</summary>
    private static byte[] WithSize(byte[] jpeg, int width, int height)
    {
        byte[] copy = (byte[])jpeg.Clone();
        int frame = copy.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(frame + 5), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(frame + 7), (ushort)width);
        return copy;
    }
}
