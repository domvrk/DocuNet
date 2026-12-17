using System.Runtime.CompilerServices;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The TIFF encoder writes strictly forward, one page at a time (<c>[IFD][values][strips]</c> per page), so that
/// multi-page TIFFs can be written to non-seekable outputs such as blob upload or HTTP response streams.
/// </summary>
public sealed class TiffForwardOnlyEncoderTests
{
    private const ushort StripOffsetsTag = 273;
    private const ushort StripByteCountsTag = 279;

    public static TheoryData<TiffCompression> AllCompressions =>
    [
        TiffCompression.None,
        TiffCompression.Deflate,
        TiffCompression.Lzw,
        TiffCompression.PackBits,
        TiffCompression.CcittGroup4,
    ];

    private static Document MultiPageDocument() => new(
    [
        DocumentPage.FromRaster(Pattern(300, 400, PixelFormat.Rgb24, 300, 300)), // 360 KB raw: several strips
        DocumentPage.FromRaster(Pattern(12, 40, PixelFormat.Gray8, 200, 100)),
        DocumentPage.FromRaster(Pattern(45, 9, PixelFormat.Mono1, 72, 72)),
        DocumentPage.FromRaster(Pattern(257, 300, PixelFormat.Rgba32, 96, 96)),
        DocumentPage.FromRaster(Pattern(801, 600, PixelFormat.Mono1, 200, 200)),
    ]);

    [Theory]
    [MemberData(nameof(AllCompressions))]
    public void Multi_Page_Tiff_Round_Trips_Through_A_Non_Seekable_Output(TiffCompression compression)
    {
        var codec = new TiffCodec(compression: compression);
        Document source = MultiPageDocument();

        using var output = new StrictForwardOnlyStream();
        codec.Encode(source, output);
        byte[] tiff = output.ToArray();

        int[] stripsPerPage = AssertValidLayout(tiff, source.PageCount);
        if (compression == TiffCompression.CcittGroup4)
        {
            Assert.All(stripsPerPage, strips => Assert.Equal(1, strips)); // Group 4 pages are one strip by design
        }
        else
        {
            Assert.True(stripsPerPage[0] > 1, $"the 360 KB page was written as {stripsPerPage[0]} strip(s)");
        }

        using Document decoded = Decode(codec, tiff);
        Assert.Equal(DocumentFormat.Tiff, decoded.SourceFormat);
        Assert.Equal(source.PageCount, decoded.PageCount);
        for (int i = 0; i < source.PageCount; i++)
        {
            RasterImage expected = source.Pages[i].RenderToRaster();
            if (compression == TiffCompression.CcittGroup4 && expected.Format != PixelFormat.Mono1)
            {
                expected = expected.ConvertTo(PixelFormat.Mono1); // Group 4 is bilevel: pages are thresholded first
            }

            AssertSameImage(expected, decoded.Pages[i].RenderToRaster());
        }
    }

    [Theory]
    [MemberData(nameof(AllCompressions))]
    public void Seekable_And_Non_Seekable_Outputs_Get_The_Same_Bytes(TiffCompression compression)
    {
        var codec = new TiffCodec(compression: compression);
        Document source = MultiPageDocument();

        using var forwardOnly = new StrictForwardOnlyStream();
        codec.Encode(source, forwardOnly);

        Assert.Equal(Encode(codec, source), forwardOnly.ToArray());
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void Each_Page_Raster_Is_Released_Before_The_Next_Page_Is_Rendered()
    {
        const int Pages = 4;
        var rendered = new List<WeakReference<RasterImage>>();
        var stillAliveWhenNextRendered = new List<int>();
        var pages = Enumerable.Range(0, Pages).Select(i => DocumentPage.FromVector(100, 100, _ =>
        {
            ForceFullCollection();
            for (int p = 0; p < rendered.Count; p++)
            {
                if (rendered[p].TryGetTarget(out RasterImage? _))
                {
                    stillAliveWhenNextRendered.Add(p);
                }
            }

            RasterImage image = Pattern(200, 150, PixelFormat.Rgb24);
            rendered.Add(new WeakReference<RasterImage>(image));
            return image;
        })).ToList();

        using var output = new StrictForwardOnlyStream();
        new TiffCodec(compression: TiffCompression.Deflate).Encode(new Document(pages), output);

        Assert.Equal(Pages, rendered.Count);
        Assert.Empty(stillAliveWhenNextRendered);
        using Document decoded = Decode(new TiffCodec(), output.ToArray());
        Assert.Equal(Pages, decoded.PageCount);
    }

    [Fact]
    public void Offset_Checks_Allow_A_File_Ending_Exactly_At_4_GiB()
    {
        const long FourGiB = 1L << 32;
        Assert.Equal(FourGiB, TiffEncoder.CheckedEnd(FourGiB)); // the last byte sits at uint.MaxValue
        Assert.Throws<InvalidOperationException>(() => TiffEncoder.CheckedEnd(FourGiB + 1));
        Assert.Equal(uint.MaxValue, TiffEncoder.CheckedOffset(uint.MaxValue));
        Assert.Throws<InvalidOperationException>(() => TiffEncoder.CheckedOffset(FourGiB)); // not storable in 32 bits
    }

    [Fact]
    public void A_Page_Ending_Exactly_At_4_GiB_Is_Written_And_One_Byte_More_Is_Rejected()
    {
        const long FourGiB = 1L << 32;
        var document = new Document([DocumentPage.FromRaster(Pattern(8, 8, PixelFormat.Gray8))]);
        long size = TiffEncoder.EncodePagesAt(document, Stream.Null, 72, TiffCompression.None, 8) - 8;
        Assert.Equal(0, size % 2); // so that starting at 4 GiB - size needs no alignment padding

        var exact = new CountingSink();
        Assert.Equal(FourGiB, TiffEncoder.EncodePagesAt(document, exact, 72, TiffCompression.None, FourGiB - size));
        Assert.Equal(size, exact.Written);

        // Two bytes later (keeping word alignment) the page would end past 4 GiB: rejected before writing anything.
        var over = new CountingSink();
        Assert.Throws<InvalidOperationException>(() => TiffEncoder.EncodePagesAt(document, over, 72, TiffCompression.None, FourGiB - size + 2));
        Assert.Equal(0, over.Written);
    }

    [Fact]
    public void A_Next_Ifd_Offset_Past_32_Bits_Is_Rejected_Before_The_Page_Is_Written()
    {
        const long FourGiB = 1L << 32;
        var page = DocumentPage.FromRaster(Pattern(8, 8, PixelFormat.Gray8));
        long size = TiffEncoder.EncodePagesAt(new Document([page]), Stream.Null, 72, TiffCompression.None, 8) - 8;

        // The first page ends exactly at 4 GiB, which is fine for its data, but the second page's IFD offset (2^32)
        // cannot be stored in the first page's next-IFD pointer.
        var sink = new CountingSink();
        Assert.Throws<InvalidOperationException>(() =>
            TiffEncoder.EncodePagesAt(new Document([page, page]), sink, 72, TiffCompression.None, FourGiB - size));
        Assert.Equal(0, sink.Written);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Offsets_Are_Relative_To_The_Start_Of_The_Tiff_When_The_Output_Has_A_Non_Zero_Origin(bool seekable)
    {
        var codec = new TiffCodec(compression: TiffCompression.Deflate);
        Document source = MultiPageDocument();
        byte[] expected = Encode(codec, source);
        byte[] prefix = "odd-length prefix"u8.ToArray(); // 17 bytes: the TIFF starts at an odd position

        byte[] written;
        if (seekable)
        {
            using var output = new MemoryStream();
            output.Write(prefix);
            codec.Encode(source, output);
            Assert.Equal(prefix.Length + expected.Length, output.Position);
            written = output.ToArray();
        }
        else
        {
            using var output = new StrictForwardOnlyStream();
            output.Write(prefix);
            codec.Encode(source, output);
            written = output.ToArray();
        }

        Assert.Equal(prefix, written[..prefix.Length]);
        byte[] tiff = written[prefix.Length..];
        Assert.Equal(expected, tiff);
        AssertValidLayout(tiff, source.PageCount);
        using Document decoded = Decode(codec, tiff);
        Assert.Equal(source.PageCount, decoded.PageCount);
    }

#pragma warning disable S1215 // The test checks that rasters become collectable, so it must force a collection.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
#pragma warning restore S1215

    /// <summary>
    /// Checks the forward-only layout: header pointing at offset 8; every IFD, out-of-line value and strip at an even
    /// offset; tags sorted; each page's values and strips after its IFD and before the next IFD; the last IFD's next
    /// pointer 0 and the file ending with the last page's data.
    /// </summary>
    /// <returns>The number of strips (<c>StripOffsets</c> entries) of each page.</returns>
    private static int[] AssertValidLayout(byte[] tiff, int expectedPages)
    {
        Assert.Equal("II*\0"u8.ToArray(), tiff[..4]);
        uint ifd = BitConverter.ToUInt32(tiff, 4);
        Assert.Equal(8u, ifd);

        var stripsPerPage = new List<int>();
        int pages = 0;
        long pageEnd = 8;
        while (ifd != 0)
        {
            Assert.Equal(0u, ifd % 2);
            Assert.True(ifd >= pageEnd, $"IFD {pages} at {ifd} overlaps the previous page (ends at {pageEnd})");
            Assert.True(ifd - pageEnd <= 1, $"gap of {ifd - pageEnd} bytes before IFD {pages}");
            int count = BitConverter.ToUInt16(tiff, (int)ifd);
            long ifdEnd = ifd + 2 + (12L * count) + 4;
            pageEnd = ifdEnd;
            ushort previousTag = 0;
            uint[] stripOffsets = [];
            uint[] stripCounts = [];
            for (int i = 0; i < count; i++)
            {
                int entry = (int)ifd + 2 + (i * 12);
                ushort tag = BitConverter.ToUInt16(tiff, entry);
                ushort type = BitConverter.ToUInt16(tiff, entry + 2);
                uint n = BitConverter.ToUInt32(tiff, entry + 4);
                Assert.True(tag > previousTag, $"tag {tag} after {previousTag}");
                previousTag = tag;

                int size = (int)n * type switch { 3 => 2, 4 => 4, 5 => 8, _ => 1 };
                int valueAt = entry + 8;
                if (size > 4)
                {
                    uint valueOffset = BitConverter.ToUInt32(tiff, entry + 8);
                    Assert.Equal(0u, valueOffset % 2);
                    Assert.True(valueOffset >= ifdEnd, $"tag {tag} value at {valueOffset} precedes the end of its IFD");
                    valueAt = (int)valueOffset;
                    pageEnd = Math.Max(pageEnd, valueOffset + size);
                }

                if (tag == StripOffsetsTag || tag == StripByteCountsTag)
                {
                    Assert.Equal(4, type); // LONG
                    uint[] values = Enumerable.Range(0, (int)n).Select(k => BitConverter.ToUInt32(tiff, valueAt + (k * 4))).ToArray();
                    if (tag == StripOffsetsTag)
                    {
                        stripOffsets = values;
                    }
                    else
                    {
                        stripCounts = values;
                    }
                }
            }

            Assert.Equal(stripOffsets.Length, stripCounts.Length);
            for (int s = 0; s < stripOffsets.Length; s++)
            {
                Assert.Equal(0u, stripOffsets[s] % 2);
                Assert.True(stripOffsets[s] >= ifdEnd);
                pageEnd = Math.Max(pageEnd, stripOffsets[s] + (long)stripCounts[s]);
            }

            stripsPerPage.Add(stripOffsets.Length);
            pages++;
            ifd = BitConverter.ToUInt32(tiff, (int)ifdEnd - 4);
        }

        Assert.Equal(expectedPages, pages);
        Assert.Equal(pageEnd, tiff.Length);
        return [.. stripsPerPage];
    }

    /// <summary>A write-only sink that only counts the bytes written to it.</summary>
    private sealed class CountingSink : Stream
    {
        public long Written { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Written += count;

        public override void Write(ReadOnlySpan<byte> buffer) => Written += buffer.Length;
    }

    /// <summary>A write-only stream that, like a network upload stream, cannot seek or even report its position.</summary>
    private sealed class StrictForwardOnlyStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] ToArray() => _inner.ToArray();

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
