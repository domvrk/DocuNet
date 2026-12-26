using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.JpegTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// <see cref="JpegDecoder.TryGetEmbeddable"/>: which JPEG files may be embedded without decoding them, and what is left of them.
/// </summary>
public sealed class JpegEmbeddingTests
{
    public static TheoryData<PixelFormat, bool, JpegChromaSubsampling, int> Layouts()
    {
        var data = new TheoryData<PixelFormat, bool, JpegChromaSubsampling, int>();
        foreach (bool progressive in new[] { false, true })
        {
            foreach (int restartInterval in new[] { 0, 3 })
            {
                data.Add(PixelFormat.Gray8, progressive, JpegChromaSubsampling.Yuv444, restartInterval);
                foreach (JpegChromaSubsampling subsampling in Enum.GetValues<JpegChromaSubsampling>())
                {
                    data.Add(PixelFormat.Rgb24, progressive, subsampling, restartInterval);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void An_Intact_File_Keeps_Its_Pixels_And_Loses_Its_Metadata(
        PixelFormat format, bool progressive, JpegChromaSubsampling subsampling, int restartInterval)
    {
        byte[] jpeg = Sample(format, progressive, subsampling, restartInterval);
        byte[] cluttered = Insert(jpeg, [.. Segment(0xE1, "Exif\0\0junk"u8), .. Segment(0xFE, "comment"u8), .. Segment(0xE5, "other"u8)]);

        EmbeddableJpeg embeddable = Assert.IsType<EmbeddableJpeg>(TryGet([.. cluttered, .. "after the end"u8]));

        Assert.Equal((61, 47, format), (embeddable.Width, embeddable.Height, embeddable.Format));
        Assert.Null(embeddable.IccProfile);
        Assert.All(Segments(embeddable.Data), s => Assert.Contains(s.Marker, new byte[] { 0xC0, 0xC2, 0xC4, 0xDA, 0xDB, 0xDD }));
        Assert.True(embeddable.Data.Length < jpeg.Length); // the JFIF segment
        Assert.Equal(DecodeSingle(new JpegCodec(), jpeg).ReadOnlyData.ToArray(), DecodeSingle(new JpegCodec(), embeddable.Data).ReadOnlyData.ToArray());
    }

    [Fact]
    public void Separate_Scans_Per_Component_Are_Embeddable()
    {
        RasterImage[] planes = SmoothPlanes(40, 30)[..3];
        Assert.NotNull(TryGet(Merge(planes, progressive: false)));
        Assert.NotNull(TryGet(Merge(planes, progressive: true, restartInterval: 4)));
        Assert.NotNull(TryGet(Merge(planes, progressive: false, extraSegments: Adobe(1))));
    }

    /// <summary>Photoshop writes the ids 0, 1 and 2 and no JFIF segment; its Adobe marker alone says that they are YCbCr.</summary>
    [Theory]
    [InlineData(false, JpegChromaSubsampling.Yuv444, 0, 1, 2)]
    [InlineData(false, JpegChromaSubsampling.Yuv420, 0, 1, 2)]
    [InlineData(true, JpegChromaSubsampling.Yuv444, 0, 1, 2)]
    [InlineData(true, JpegChromaSubsampling.Yuv420, 0, 1, 2)]
    [InlineData(false, JpegChromaSubsampling.Yuv422, 1, 0x22, 0x23)]
    public void Other_Component_Ids_Are_Embeddable_With_An_Adobe_Marker(bool progressive, JpegChromaSubsampling subsampling, byte id0, byte id1, byte id2)
    {
        byte[] jpeg = WithIds(Sample(PixelFormat.Rgb24, progressive, subsampling, 3), [id0, id1, id2]);
        byte[] plain = Adobe(1);
        byte[] detailed = Segment(0xEE, [.. "Adobe"u8, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 1, .. "hidden payload"u8]);
        int afterFrame = Segments(jpeg).Single(s => s.Marker is 0xC0 or 0xC2).End;
        byte[][] files = [Insert(jpeg, plain), Insert(jpeg, detailed), [.. jpeg[..afterFrame], .. detailed, .. jpeg[afterFrame..]]];

        Assert.Null(TryGet(jpeg));
        foreach (byte[] file in files)
        {
            byte[] embedded = Assert.IsType<EmbeddableJpeg>(TryGet(file)).Data;

            Assert.Equal(plain, embedded[2..(2 + plain.Length)]);
            Assert.DoesNotContain(Segments(embedded).Skip(1), s => s.Marker is >= 0xE0 and <= 0xEF);
            Assert.Equal(DecodeSingle(new JpegCodec(), file).ReadOnlyData.ToArray(), DecodeSingle(new JpegCodec(), embedded).ReadOnlyData.ToArray());
        }
    }

    [Fact]
    public void An_Adobe_Marker_Does_Not_Change_What_Is_Embedded_Of_A_File_With_The_Usual_Ids()
    {
        byte[] jpeg = Sample(PixelFormat.Rgb24, progressive: false, JpegChromaSubsampling.Yuv420, 0);
        Assert.Equal(TryGet(jpeg)!.Data, TryGet(Insert(jpeg, Adobe(1)))!.Data);
        Assert.DoesNotContain(Segments(TryGet(jpeg)!.Data), s => s.Marker == 0xEE);
    }

    [Fact]
    public void An_Adobe_Marker_Between_Scans_Must_Not_Change_The_Colors()
    {
        byte[] fromZero = WithIds(Merge(SmoothPlanes(40, 30)[..3], progressive: false), [0, 1, 2]);
        byte[] marked = Insert(fromZero, Adobe(1));

        Assert.NotNull(TryGet(InsertBeforeLastScan(marked, Adobe(1))));
        Assert.Null(TryGet(InsertBeforeLastScan(marked, Adobe(0)))); // RGB to the decoder, which goes by the last one
        Assert.Null(TryGet(InsertBeforeLastScan(fromZero, Adobe(1)))); // other decoders have settled the colors by then
    }

    public static TheoryData<string> OtherReadersMayDiffer =>
        ["cmyk", "adobe rgb", "adobe 2", "rgb ids", "rgb ids, adobe ycc", "ids from 0", "ids from 0, adobe rgb", "ids from 0, adobe 2", "ids from 0, short adobe", "sof1", "luma 1x1 chroma 2x2", "luma 4x1", "gray 2x2",
         "late adobe", "late quantization table", "long sof", "long sos", "long dri", "dc symbol 12", "scan order"];

    [Theory]
    [MemberData(nameof(OtherReadersMayDiffer))]
    public void A_Decodable_File_Other_Readers_May_Show_Differently_Is_Not_Embeddable(string kind)
    {
        RasterImage[] planes = SmoothPlanes(40, 30);
        byte[] color = Merge(planes[..3], progressive: false);
        byte[] jpeg = kind switch
        {
            "cmyk" => Merge(planes, progressive: false),
            "adobe rgb" => Merge(planes[..3], progressive: false, extraSegments: Adobe(0)),
            "adobe 2" => Merge(planes[..3], progressive: false, extraSegments: Adobe(2)),
            "rgb ids" => WithIds(color, "RGB"u8),
            "rgb ids, adobe ycc" => Insert(WithIds(color, "RGB"u8), Adobe(1)),
            "ids from 0" => WithIds(color, [0, 1, 2]),
            "ids from 0, adobe rgb" => Insert(WithIds(color, [0, 1, 2]), Adobe(0)),
            "ids from 0, adobe 2" => Insert(WithIds(color, [0, 1, 2]), Adobe(2)),
            "ids from 0, short adobe" => Insert(WithIds(color, [0, 1, 2]), Segment(0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0])),
            "sof1" => Edit(color, 0xC0, s => s[1] = 0xC1),
            "luma 1x1 chroma 2x2" => Edit(Single(PixelFormat.Rgb24), 0xC0, s => (s[11], s[14], s[17]) = (0x11, 0x22, 0x11)),
            "luma 4x1" => Edit(Single(PixelFormat.Rgb24), 0xC0, s => s[11] = 0x41),
            "gray 2x2" => Edit(Single(PixelFormat.Gray8), 0xC0, s => s[11] = 0x22),
            "late adobe" => InsertBeforeLastScan(color, Adobe(0)),
            "late quantization table" => InsertBeforeLastScan(color, Whole(color, 0xDB)),
            "long sof" => Lengthen(color, 0xC0),
            "long sos" => Lengthen(color, 0xDA),
            "long dri" => Lengthen(Merge(planes[..3], progressive: false, restartInterval: 4), 0xDD),
            "dc symbol 12" => Insert(color, Segment(0xC4, [0x03, 1, .. new byte[15], 12])),
            _ => Edit(Single(PixelFormat.Rgb24), 0xDA, s => (s[5], s[7], s[6], s[8]) = (2, 1, s[8], s[6])),
        };

        if (kind is not ("luma 1x1 chroma 2x2" or "luma 4x1" or "scan order"))
        {
            Assert.NotNull(DecodeSingle(new JpegCodec(), jpeg)); // the remaining ones no longer fit their entropy-coded data
        }

        Assert.Null(TryGet(jpeg));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Coefficients_No_Encoder_Writes_Are_Not_Embeddable(bool progressive)
    {
        byte[] jpeg = Edit(Sample(PixelFormat.Gray8, progressive, JpegChromaSubsampling.Yuv444, 0, quality: 100), 0xDB, s => s.AsSpan(5, 64).Fill(255));

        Assert.NotNull(DecodeSingle(new JpegCodec(), jpeg));
        Assert.Null(TryGet(jpeg));
    }

    [Fact]
    public void A_Progressive_File_Without_Its_Last_Scans_Is_Not_Embeddable()
    {
        byte[] jpeg = Sample(PixelFormat.Rgb24, progressive: true, JpegChromaSubsampling.Yuv420, 0);
        foreach ((_, int start, _) in Segments(jpeg).Where(s => s.Marker == 0xDA).Skip(1))
        {
            byte[] cut = [.. jpeg[..start], 0xFF, 0xD9];
            Assert.NotNull(DecodeSingle(new JpegCodec(), cut));
            Assert.Null(TryGet(cut));
        }
    }

    [Theory]
    [InlineData(ExifOrientation.TopLeft, true)]
    [InlineData(ExifOrientation.RightTop, false)]
    [InlineData(ExifOrientation.TopRight, false)]
    public void Only_Upright_Files_Are_Embeddable(ExifOrientation orientation, bool expected)
    {
        byte[] jpeg = Encode(new JpegCodec(), Smooth(40, 30, PixelFormat.Rgb24).WithOrientation(orientation));
        Assert.Equal(expected, TryGet(jpeg) is not null);

        // The decoder also honors an EXIF segment between two scans.
        (_, int start, int end) = Segments(jpeg).Single(s => s.Marker == 0xE1);
        byte[] late = InsertBeforeLastScan(Merge(SmoothPlanes(40, 30)[..3], progressive: false), jpeg[start..end]);
        Assert.Equal(expected, TryGet(late) is not null);
    }

    /// <summary>libjpeg, and so Poppler, rejects files beyond 65500 pixels, although the format allows 65535.</summary>
    [Theory]
    [InlineData(65_500, 8, false, true)]
    [InlineData(65_501, 8, false, false)]
    [InlineData(8, 65_500, false, true)]
    [InlineData(8, 65_501, false, false)]
    [InlineData(65_500, 8, true, true)]
    [InlineData(65_501, 8, true, false)]
    [InlineData(8, 65_535, true, false)]
    public void Files_Too_Large_For_Libjpeg_Are_Not_Embeddable(int width, int height, bool progressive, bool expected)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive });
        byte[] jpeg = Encode(codec, new RasterImage(width, height, PixelFormat.Gray8));

        RasterImage decoded = DecodeSingle(new JpegCodec(), jpeg);
        Assert.Equal((width, height), (decoded.Width, decoded.Height));
        Assert.Equal(expected, TryGet(jpeg) is not null);
    }

    /// <summary>The check fails with the decoder's own error, never for a file that decodes, and an accepted file keeps its pixels.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void Damaged_Files_Fail_As_When_They_Are_Decoded(
        PixelFormat format, bool progressive, JpegChromaSubsampling subsampling, int restartInterval)
    {
        AssertDamageFailsAsWhenDecoded(Sample(format, progressive, subsampling, restartInterval));
    }

    [Theory]
    [InlineData(false, JpegChromaSubsampling.Yuv444)]
    [InlineData(false, JpegChromaSubsampling.Yuv420)]
    [InlineData(true, JpegChromaSubsampling.Yuv444)]
    [InlineData(true, JpegChromaSubsampling.Yuv420)]
    public void Damaged_Adobe_Files_Fail_As_When_They_Are_Decoded(bool progressive, JpegChromaSubsampling subsampling) =>
        AssertDamageFailsAsWhenDecoded(Insert(WithIds(Sample(PixelFormat.Rgb24, progressive, subsampling, 3), [0, 1, 2]), Adobe(1)));

    private static void AssertDamageFailsAsWhenDecoded(byte[] jpeg)
    {
        var random = new Random(17);
        for (int i = 0; i < 150; i++)
        {
            byte[] damaged = i % 3 == 0 ? jpeg[..random.Next(jpeg.Length)] : (byte[])jpeg.Clone();
            for (int flips = i % 3; flips > 0; flips--)
            {
                damaged[random.Next(damaged.Length)] ^= (byte)(1 << random.Next(8));
            }

            EmbeddableJpeg? embeddable = null;
            Exception? checking = Record.Exception(() => embeddable = TryGet(damaged));
            RasterImage? decoded = null;
            Exception? decoding = Record.Exception(() => decoded = DecodeSingle(new JpegCodec(), damaged));

            if (checking is not null)
            {
                Assert.Equal((typeof(ImageCodecException), checking.Message), (decoding?.GetType(), decoding?.Message));
            }
            else if (embeddable is not null)
            {
                Assert.Equal(decoded!.ReadOnlyData.ToArray(), DecodeSingle(new JpegCodec(), embeddable.Data).ReadOnlyData.ToArray());
            }
        }
    }

    [Fact]
    public void The_Decode_Limits_Apply()
    {
        byte[] jpeg = Sample(PixelFormat.Rgb24, progressive: false, JpegChromaSubsampling.Yuv444, 0);
        const int Pixels = 61 * 47 * 3;
        const int Planes = 64 * 48 * 3; // padded to whole blocks
        Assert.NotNull(TryGet(jpeg, new ImageDecodeLimits { MaxPixelBufferBytes = Planes }));
        AssertOverLimit(jpeg, new ImageDecodeLimits { MaxPixelBufferBytes = Planes - 1 }, pixels: true);
        AssertOverLimit(jpeg, new ImageDecodeLimits { MaxPixelBufferBytes = Pixels }, pixels: true);
        AssertOverLimit(jpeg, new ImageDecodeLimits { MaxWidth = 60 }, pixels: false);
        AssertOverLimit(jpeg, new ImageDecodeLimits { MaxHeight = 46 }, pixels: false);

        // 4:2:0 planes are smaller than the pixels, which are still checked.
        byte[] subsampled = Sample(PixelFormat.Rgb24, progressive: false, JpegChromaSubsampling.Yuv420, 0);
        Assert.NotNull(TryGet(subsampled, new ImageDecodeLimits { MaxPixelBufferBytes = Pixels }));
        AssertOverLimit(subsampled, new ImageDecodeLimits { MaxPixelBufferBytes = Pixels - 1 }, pixels: true);

        byte[] progressive = Sample(PixelFormat.Rgb24, progressive: true, JpegChromaSubsampling.Yuv444, 0);
        Assert.NotNull(TryGet(progressive));
        AssertOverLimit(progressive, new ImageDecodeLimits { MaxTotalPixelBytes = Planes * 2 }, pixels: true);

        static void AssertOverLimit(byte[] jpeg, ImageDecodeLimits limits, bool pixels) =>
            Assert.Equal(pixels, Assert.Throws<ImageCodecException>(() => TryGet(jpeg, limits)).IsPixelLimitExceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancellation_Is_Observed(bool progressive)
    {
        byte[] jpeg = Sample(PixelFormat.Rgb24, progressive, JpegChromaSubsampling.Yuv420, 0);
        Assert.Throws<OperationCanceledException>(() => JpegDecoder.TryGetEmbeddable(jpeg, ImageDecodeLimits.Default, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void A_Baseline_File_Is_Checked_Without_Allocating_Pixels()
    {
        byte[] jpeg = Encode(new JpegCodec(), Smooth(1000, 800, PixelFormat.Rgb24));
        Assert.NotNull(TryGet(jpeg)); // warm up

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.NotNull(TryGet(jpeg));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < jpeg.Length + 100_000, $"{allocated} bytes were allocated for a file of {jpeg.Length}.");
    }

    // ---- Helpers ----

    private static EmbeddableJpeg? TryGet(byte[] jpeg, ImageDecodeLimits? limits = null) =>
        JpegDecoder.TryGetEmbeddable(jpeg, limits ?? ImageDecodeLimits.Default, CancellationToken.None);

    private static byte[] Sample(PixelFormat format, bool progressive, JpegChromaSubsampling subsampling, int restartInterval, int quality = 85) =>
        Encode(
            new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive, ChromaSubsampling = subsampling, RestartInterval = restartInterval }),
            Pattern(61, 47, format),
            new Core.Codecs.EncodeOptions { Quality = quality });

    /// <summary>A baseline file whose components, if several, share one scan.</summary>
    private static byte[] Single(PixelFormat format) => Sample(format, progressive: false, JpegChromaSubsampling.Yuv444, 0);

    private static byte[] Segment(byte marker, ReadOnlySpan<byte> payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static byte[] Insert(byte[] jpeg, byte[] segments) => [.. jpeg[..2], .. segments, .. jpeg[2..]];

    private static byte[] Whole(byte[] jpeg, byte marker)
    {
        (_, int start, int end) = Segments(jpeg).First(s => s.Marker == marker);
        return jpeg[start..end];
    }

    /// <summary>Inserts a segment between two scans (before the tables of the last one).</summary>
    private static byte[] InsertBeforeLastScan(byte[] jpeg, byte[] segment)
    {
        List<(byte Marker, int Start, int End)> scans = [.. Segments(jpeg).Where(s => s.Marker == 0xDA)];
        int at = scans[^2].End;
        return [.. jpeg[..at], .. segment, .. jpeg[at..]];
    }

    /// <summary>Changes a copy of the first <paramref name="marker"/> segment, which is passed with its marker and length.</summary>
    private static byte[] Edit(byte[] jpeg, byte marker, Action<byte[]> edit)
    {
        (_, int start, int end) = Segments(jpeg).First(s => s.Marker == marker);
        byte[] segment = jpeg[start..end];
        edit(segment);
        return [.. jpeg[..start], .. segment, .. jpeg[end..]];
    }

    /// <summary>Adds a byte the decoder ignores to the end of the first <paramref name="marker"/> segment.</summary>
    private static byte[] Lengthen(byte[] jpeg, byte marker)
    {
        (_, int start, _) = Segments(jpeg).First(s => s.Marker == marker);
        int length = (jpeg[start + 2] << 8) | jpeg[start + 3];
        int end = start + 2 + length;
        return [.. jpeg[..(start + 2)], (byte)((length + 1) >> 8), (byte)(length + 1), .. jpeg[(start + 4)..end], 0, .. jpeg[end..]];
    }

    /// <summary>Renames the components 1, 2 and 3 in the frame header and every scan header.</summary>
    private static byte[] WithIds(byte[] jpeg, ReadOnlySpan<byte> ids)
    {
        byte[] result = (byte[])jpeg.Clone();
        foreach ((byte marker, int start, _) in Segments(jpeg))
        {
            if (marker is 0xC0 or 0xC2 or 0xDA)
            {
                int count = marker == 0xDA ? start + 4 : start + 9;
                int size = marker == 0xDA ? 2 : 3;
                for (int i = 0; i < jpeg[count]; i++)
                {
                    int id = count + 1 + (i * size);
                    result[id] = ids[jpeg[id] - 1];
                }
            }
        }

        return result;
    }
}
