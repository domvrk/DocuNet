using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.JpegTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Progressive DCT (SOF2) encoding and decoding.</summary>
public sealed class JpegProgressiveTests
{
    /// <summary>
    /// Written by libjpeg-turbo (through Pillow): 32x32, progressive, 4:2:0, four 16x16 squares of (200,60,40),
    /// (30,180,90), (20,50,210) and (240,230,20).
    /// </summary>
    private const string LibjpegProgressive420 =
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgICAgMCAgIDAwMDBAYEBAQEBAgGBgUGCQgKCgkICQkKDA8MCgsOCwkJDRENDg8QEBEQCgwSExIQEw8QEBD/2wBDAQMDAwQDBAgEBAgQCwkLEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBD/wgARCAAgACADASIAAhEBAxEB/8QAFwABAQEBAAAAAAAAAAAAAAAAAAYHCP/EABgBAAMBAQAAAAAAAAAAAAAAAAYHCAUJ/9oADAMBAAIQAxAAAAGZAi4KIaciZOKMNeyBz/Yf/8QAFBABAAAAAAAAAAAAAAAAAAAAQP/aAAgBAQABBQIH/8QAFBEBAAAAAAAAAAAAAAAAAAAAIP/aAAgBAwEBPwEf/8QAFBEBAAAAAAAAAAAAAAAAAAAAIP/aAAgBAgEBPwEf/8QAFBABAAAAAAAAAAAAAAAAAAAAQP/aAAgBAQAGPwIH/8QAFBABAAAAAAAAAAAAAAAAAAAAQP/aAAgBAQABPyEH/9oADAMBAAIAAwAAABD4MMP/xAAUEQEAAAAAAAAAAAAAAAAAAAAg/9oACAEDAQE/EB//xAAUEQEAAAAAAAAAAAAAAAAAAAAg/9oACAECAQE/EB//xAAUEAEAAAAAAAAAAAAAAAAAAABA/9oACAEBAAE/EAf/2Q==";

    private static JpegCodec Codec(
        bool progressive, JpegChromaSubsampling subsampling = JpegChromaSubsampling.Yuv420, int restartInterval = 0) =>
        new(encoderOptions: new JpegEncoderOptions { Progressive = progressive, ChromaSubsampling = subsampling, RestartInterval = restartInterval });

    public static TheoryData<int, int, JpegChromaSubsampling, int, int> ColorCases()
    {
        var data = new TheoryData<int, int, JpegChromaSubsampling, int, int>();
        foreach (JpegChromaSubsampling subsampling in Enum.GetValues<JpegChromaSubsampling>())
        {
            foreach (int restartInterval in new[] { 0, 1, 5 })
            {
                data.Add(61, 45, subsampling, restartInterval, 90);
                data.Add(1, 1, subsampling, restartInterval, 50);
                data.Add(17, 9, subsampling, restartInterval, 100);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ColorCases))]
    public void Color_Decodes_To_The_Same_Pixels_As_Baseline(int width, int height, JpegChromaSubsampling subsampling, int restartInterval, int quality)
    {
        // Progressive mode only reorders the coefficients, so both modes must reconstruct identical pixels.
        RasterImage source = Pattern(width, height, PixelFormat.Rgb24, dpiX: 300, dpiY: 200);
        var options = new EncodeOptions { Quality = quality };

        byte[] baseline = Encode(Codec(false, subsampling, restartInterval), source, options);
        byte[] progressive = Encode(Codec(true, subsampling, restartInterval), source, options);

        Assert.Contains(Segments(baseline), s => s.Marker == 0xC0);
        Assert.Contains(Segments(progressive), s => s.Marker == 0xC2);
        Assert.Equal(restartInterval > 0, Segments(progressive).Exists(s => s.Marker == 0xDD));
        RasterImage decoded = DecodeSingle(new JpegCodec(), progressive);
        Assert.Equal(300.0, decoded.DpiX);
        Assert.Equal(200.0, decoded.DpiY);
        AssertSameImage(DecodeSingle(new JpegCodec(), baseline), decoded);
    }

    [Theory]
    [InlineData(JpegChromaSubsampling.Yuv444)]
    [InlineData(JpegChromaSubsampling.Yuv422)]
    [InlineData(JpegChromaSubsampling.Yuv420)]
    public void Color_Round_Trip_Is_Close_To_The_Original(JpegChromaSubsampling subsampling)
    {
        RasterImage source = Smooth(70, 50, PixelFormat.Rgb24);

        RasterImage decoded = DecodeSingle(new JpegCodec(), Encode(Codec(true, subsampling), source, new EncodeOptions { Quality = 92 }));

        Assert.Equal(PixelFormat.Rgb24, decoded.Format);
        Assert.True(MeanAbsoluteError(source, decoded) < 3.5, $"MAE {MeanAbsoluteError(source, decoded)}");
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(40, 30, 0)]
    [InlineData(200, 150, 0)]
    [InlineData(200, 150, 7)]
    public void Gray_Decodes_To_The_Same_Pixels_As_Baseline(int width, int height, int restartInterval)
    {
        RasterImage source = Smooth(width, height, PixelFormat.Gray8);

        RasterImage decoded = DecodeSingle(new JpegCodec(), Encode(Codec(true, restartInterval: restartInterval), source));

        Assert.Equal(PixelFormat.Gray8, decoded.Format);
        AssertSameImage(DecodeSingle(new JpegCodec(), Encode(Codec(false, restartInterval: restartInterval), source)), decoded);
        Assert.True(MeanAbsoluteError(source, decoded) < 3.0);
    }

    [Theory]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb24)]
    public void Scan_Script_Uses_Spectral_Selection_And_Successive_Approximation(PixelFormat format)
    {
        byte[] jpeg = Encode(Codec(true), Smooth(64, 48, format));

        List<(int Start, int End, int High, int Low)> scans = [.. ScanHeaders(jpeg).Select(h => h.Parameters)];

        Assert.Equal((0, 0, 0, 1), scans[0]); // the first scan codes all but one bit of the DC coefficients
        Assert.Contains((0, 0, 1, 0), scans);
        Assert.Contains(scans, s => s.Start > 0 && s.End < 63 && s.High == 0);
        Assert.Contains((1, 63, 2, 1), scans);
        Assert.Contains((1, 63, 1, 0), scans);
    }

    [Fact]
    public void Progressive_Is_Off_By_Default_And_Smaller_For_Photo_Like_Images()
    {
        Assert.False(new JpegEncoderOptions().Progressive);

        RasterImage source = Smooth(400, 300, PixelFormat.Rgb24);
        byte[] baseline = Encode(new JpegCodec(), source);
        byte[] progressive = Encode(Codec(true), source);

        Assert.Contains(Segments(baseline), s => s.Marker == 0xC0);
        Assert.True(progressive.Length < baseline.Length, $"{progressive.Length} vs {baseline.Length} bytes");
    }

    [Fact]
    public void Long_End_Of_Band_Runs_Round_Trip()
    {
        // 40000 blocks, nearly all flat, need more than one maximal (32767 block) EOB run.
        var source = new RasterImage(1600, 1600, PixelFormat.Gray8);
        source.Data.Fill(77);
        source.SetPixel(1599, 1599, RgbaColor.White);

        RasterImage baseline = DecodeSingle(new JpegCodec(), Encode(Codec(false), source));
        RasterImage progressive = DecodeSingle(new JpegCodec(), Encode(Codec(true), source));

        Assert.True(baseline.ReadOnlyData.SequenceEqual(progressive.ReadOnlyData));
    }

    [Fact]
    public void Icc_Profile_Is_Preserved()
    {
        byte[] profile = IccTestProfiles.Srgb();
        RasterImage source = Smooth(16, 16, PixelFormat.Rgb24).WithIccProfile(profile);

        RasterImage decoded = DecodeSingle(new JpegCodec(), Encode(Codec(true), source));

        Assert.Equal(profile, decoded.IccProfile.ToArray());
    }

    [Fact]
    public async Task Async_Encoding_Writes_The_Same_Bytes()
    {
        JpegCodec codec = Codec(true, restartInterval: 4);
        using Document document = Document.FromRaster(Pattern(50, 40, PixelFormat.Rgb24));
        using var output = new MemoryStream();

        await codec.EncodeAsync(document, output);

        Assert.Equal(Encode(codec, document), output.ToArray());
    }

    [Fact]
    public void Decodes_A_Libjpeg_File()
    {
        byte[] jpeg = Convert.FromBase64String(LibjpegProgressive420);
        Assert.Contains(Segments(jpeg), s => s.Marker == 0xC2);

        RasterImage image = DecodeSingle(new JpegCodec(), jpeg);

        Assert.Equal((32, 32), (image.Width, image.Height));
        AssertColorNear(new RgbaColor(200, 60, 40), image.GetPixel(7, 7), 2);
        AssertColorNear(new RgbaColor(30, 180, 90), image.GetPixel(24, 7), 2);
        AssertColorNear(new RgbaColor(20, 50, 210), image.GetPixel(7, 24), 2);
        AssertColorNear(new RgbaColor(240, 230, 20), image.GetPixel(24, 24), 2);
    }

    [Fact]
    public void Decodes_Non_Interleaved_Dc_Scans()
    {
        RasterImage[] planes = SmoothPlanes(37, 21)[..3];

        RasterImage baseline = DecodeSingle(new JpegCodec(), Merge(planes, progressive: false));
        RasterImage progressive = DecodeSingle(new JpegCodec(), Merge(planes, progressive: true, restartInterval: 3));

        Assert.Equal(PixelFormat.Rgb24, progressive.Format);
        AssertSameImage(baseline, progressive);
    }

    [Theory]
    [InlineData(5, 1)] // Ss > Se
    [InlineData(0, 5)] // DC and AC in one scan
    [InlineData(0, 63)]
    [InlineData(1, 64)]
    [InlineData(64, 64)]
    public void Rejects_Invalid_Spectral_Selection(byte start, byte end) =>
        AssertScanRejected(start, end, approximation: 0x02, "spectral selection");

    [Theory]
    [InlineData(0x31, "invalid successive approximation")] // Ah must be Al + 1
    [InlineData(0x12, "invalid successive approximation")]
    [InlineData(0x0E, "invalid successive approximation")] // Al is at most 13
    [InlineData(0x21, "out of order")] // a refinement without a first scan
    public void Rejects_Invalid_Successive_Approximation(byte approximation, string message) =>
        AssertScanRejected(start: 1, end: 5, approximation, message);

    [Fact]
    public void Rejects_Scans_Out_Of_Order()
    {
        // Every scan of the encoder is one DHT segment per table followed by its SOS; split the file into those units.
        byte[] jpeg = Encode(Codec(true), Smooth(32, 32, PixelFormat.Gray8));
        List<(byte Marker, int Start, int End)> segments = Segments(jpeg);
        int scansStart = segments.First(s => s.Marker == 0xC4).Start;
        var scans = new List<byte[]>();
        int start = scansStart;
        foreach ((_, _, int end) in segments.Where(s => s.Marker == 0xDA))
        {
            scans.Add(jpeg[start..end]);
            start = end;
        }

        Assert.Equal(6, scans.Count);
        byte[] Build(params int[] order) => [.. jpeg[..scansStart], .. order.SelectMany(i => scans[i]), 0xFF, 0xD9];

        Assert.Equal(jpeg, Build(0, 1, 2, 3, 4, 5));
        AssertRejected(Build(1, 2), "precedes its DC scan");
        AssertRejected(Build(0, 0), "out of order"); // a first scan twice
        AssertRejected(Build(0, 1, 2, 5), "out of order"); // a skipped bit
        AssertRejected(Build(0, 1, 2, 3, 4, 5, 5), "out of order"); // a refinement twice
        AssertRejected(Build(0, 4, 1, 2, 3, 4), "out of order");
    }

    [Fact]
    public void Rejects_Interleaved_Ac_Scans_And_Unknown_Or_Repeated_Components()
    {
        byte[] jpeg = Encode(Codec(true, JpegChromaSubsampling.Yuv444), Smooth(16, 16, PixelFormat.Rgb24));
        int sos = ScanHeaders(jpeg)[0].Offset;

        byte[] ac = (byte[])jpeg.Clone();
        ac[sos + 11] = 1; // Ss
        ac[sos + 12] = 5; // Se
        AssertRejected(ac, "exactly one component");

        byte[] unknown = (byte[])jpeg.Clone();
        unknown[sos + 5] = 9;
        AssertRejected(unknown, "unknown component");

        byte[] repeated = (byte[])jpeg.Clone();
        repeated[sos + 7] = repeated[sos + 5];
        AssertRejected(repeated, "more than once");
    }

    [Fact]
    public void Rejects_Missing_Huffman_Tables_And_Components_Without_Scans()
    {
        byte[] jpeg = Encode(Codec(true), Smooth(16, 16, PixelFormat.Gray8));
        (_, int start, int end) = Segments(jpeg).First(s => s.Marker == 0xC4);
        AssertRejected([.. jpeg[..start], .. jpeg[end..]], "undefined DC Huffman table");

        byte[] color = Merge(SmoothPlanes(16, 16)[..3], progressive: true);
        int lastDc = ScanHeaders(color).Last(h => h.Parameters == (0, 0, 0, 1)).Offset;
        AssertRejected([.. color[..lastDc], 0xFF, 0xD9], "never decoded");
    }

    [Fact]
    public void Rejects_Truncated_Scans_And_Wrong_Restart_Markers()
    {
        byte[] jpeg = Encode(Codec(true, restartInterval: 1), Pattern(40, 24, PixelFormat.Gray8));
        AssertRejected(jpeg[..^2], "EOI");
        (_, int start, int end) = Segments(jpeg).First(s => s.Marker == 0xDA);
        AssertRejected([.. jpeg[..(start + 10)], 0xFF, 0xD9], "prematurely"); // the scan header, then no data

        int rst = start + jpeg.AsSpan(start, end - start).IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD0]);
        Assert.True(rst > start);
        jpeg[rst + 1] = 0xD3;
        AssertRejected(jpeg, "RST0");
    }

    [Fact]
    public void Rejects_An_End_Of_Band_Run_Past_The_End_Of_Its_Scan()
    {
        // The AC scan codes EOB0 or EOB1 (a run of at least two blocks) for the only block.
        byte[] upToAc = TinyGrayUpToAc();
        byte[] acScan = [0xFF, 0xDA, 0, 8, 1, 1, 0, 1, 63, 0, 0x3F, 0xFF, 0xD9];

        Assert.Equal(128, DecodeSingle(new JpegCodec(), [.. upToAc, .. OneCodeTable(0x10, 0x00), .. acScan]).GetPixel(3, 3).R);
        AssertRejected([.. upToAc, .. OneCodeTable(0x10, 0x10), .. acScan], "end-of-band run");
    }

    [Fact]
    public void Lenient_Mode_Keeps_The_Scans_Before_The_Damage()
    {
        RasterImage source = Smooth(96, 64, PixelFormat.Rgb24);
        byte[] jpeg = Encode(Codec(true), source);
        List<(byte Marker, int Start, int End)> scans = Segments(jpeg).FindAll(s => s.Marker == 0xDA);

        var errors = new List<double>();
        foreach (int kept in new[] { 1, 5, scans.Count - 1 })
        {
            // The file is cut off in the middle of the scan after the kept ones.
            byte[] cut = jpeg[..((scans[kept].Start + scans[kept].End) / 2)];
            Assert.Throws<ImageCodecException>(() => Decode(new JpegCodec(), cut));

            JpegPdfImage recovered = JpegDecoder.DecodeForPdf(cut, ImageDecodeLimits.Default, null, lenient: true, out string? recovery);

            Assert.NotNull(recovery);
            errors.Add(MeanAbsoluteError(source, recovered.Image!));
        }

        Assert.True(errors[1] < errors[0] && errors[2] <= errors[1] && errors[2] < 5.0, string.Join(", ", errors));
    }

    [Fact]
    public void Lenient_Mode_Keeps_Complete_Scans_When_Cut_Between_Them()
    {
        byte[] jpeg = Encode(Codec(true), Smooth(48, 48, PixelFormat.Gray8));
        int end = Segments(jpeg).First(s => s.Marker == 0xDA).End;

        JpegPdfImage recovered = JpegDecoder.DecodeForPdf(jpeg[..end], ImageDecodeLimits.Default, null, lenient: true, out string? recovery);

        Assert.Contains("EOI", recovery);
        Assert.Equal(48, recovered.Image!.Width);

        JpegDecoder.DecodeForPdf(jpeg, ImageDecodeLimits.Default, null, lenient: true, out string? intact);
        Assert.Null(intact);
    }

    [Fact]
    public void Coefficient_Buffers_Are_Limited()
    {
        // 64x64 gray: 4096 sample bytes but 8192 coefficient bytes.
        byte[] gray = Encode(Codec(true), Smooth(64, 64, PixelFormat.Gray8));
        byte[] grayBaseline = Encode(Codec(false), Smooth(64, 64, PixelFormat.Gray8));
        var tooSmall = new ImageDecodeLimits { MaxPixelBufferBytes = 8191 };
        Assert.Equal(64, DecodeSingle(new JpegCodec(tooSmall), grayBaseline).Width);
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Decode(new JpegCodec(tooSmall), gray));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("coefficient", ex.Message);
        Assert.Equal(64, DecodeSingle(new JpegCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 8192 }), gray).Width);

    }

    [Theory]
    [InlineData("gray", 12_288)] // 8192 coefficient bytes next to the 4096 byte plane
    [InlineData("4:4:4", 28_672)] // all 3 x 8192 coefficient bytes next to the first plane
    [InlineData("4:2:0", 18_432)] // 6144 plane bytes next to the 12288 byte output
    [InlineData("cmyk", 36_864)] // all 4 x 8192 coefficient bytes next to the first plane
    public void Peak_Memory_Is_Limited(string kind, int peak)
    {
        byte[] jpeg = kind switch
        {
            "gray" => Encode(Codec(true), Smooth(64, 64, PixelFormat.Gray8)),
            "4:4:4" => Encode(Codec(true, JpegChromaSubsampling.Yuv444), Smooth(64, 64, PixelFormat.Rgb24)),
            "4:2:0" => Encode(Codec(true), Smooth(64, 64, PixelFormat.Rgb24)),
            _ => Merge(SmoothPlanes(64, 64), progressive: true),
        };

        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => Decode(new JpegCodec(new ImageDecodeLimits { MaxTotalPixelBytes = peak - 1 }), jpeg));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains($"{peak} bytes", ex.Message);
        Assert.Equal(64, DecodeSingle(new JpegCodec(new ImageDecodeLimits { MaxTotalPixelBytes = peak }), jpeg).Width);
    }

    [Fact]
    public void Lenient_Mode_Drops_A_Block_Damaged_In_Its_First_Ac_Scan()
    {
        // The AC scan codes a coefficient of 1023, then ends inside the next one.
        byte[] upToAc = TinyGrayUpToAc();
        byte[] damaged = [.. upToAc, .. OneCodeTable(0x10, 0x0A), 0xFF, 0xDA, 0, 8, 1, 1, 0, 1, 63, 0, 0x7F, 0xE0, 0xFF, 0xD9];

        AssertRejected(damaged, "prematurely");
        AssertRecoversTo([.. upToAc, 0xFF, 0xD9], damaged);
    }

    [Fact]
    public void Lenient_Mode_Drops_A_Block_Damaged_In_An_Ac_Refinement_Scan()
    {
        // The first AC scan codes coefficient 1 as +1 (times 2, as Al = 1) and an end of band, with the codes 0 and 10.
        byte[] twoCodes = [0xFF, 0xC4, 0, 21, 0x10, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x00];
        byte[] upToRefinement = [.. TinyGrayUpToAc(), .. twoCodes, 0xFF, 0xDA, 0, 8, 1, 1, 0, 1, 63, 0x01, 0x6F];

        // The refinement corrects coefficient 1, inserts 2, 3 and 4 and ends inside the insertion after them.
        byte[] damaged = [.. upToRefinement, .. OneCodeTable(0x10, 0x01), 0xFF, 0xDA, 0, 8, 1, 1, 0, 1, 63, 0x10, 0x6A, 0xFF, 0xD9];

        AssertRejected(damaged, "prematurely");
        AssertRecoversTo([.. upToRefinement, 0xFF, 0xD9], damaged);
    }

    [Fact]
    public void A_Huge_Declared_Frame_Fails_Before_Anything_Is_Allocated()
    {
        byte[] jpeg = Encode(Codec(true), Smooth(16, 16, PixelFormat.Gray8));
        int sof = Segments(jpeg).First(s => s.Marker == 0xC2).Start;
        jpeg.AsSpan(sof + 5, 4).Fill(0xFF); // 65535 x 65535

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(Assert.Throws<ImageCodecException>(() => Decode(new JpegCodec(), jpeg)).IsLimitExceeded);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 10_000_000);
    }

    /// <summary>A hand-made 8x8 gray progressive file without its EOI, after a DC scan that codes a zero difference.</summary>
    private static byte[] TinyGrayUpToAc() =>
    [
        0xFF, 0xD8, 0xFF, 0xDB, 0, 67, 0, .. Enumerable.Repeat((byte)100, 64),
        0xFF, 0xC2, 0, 11, 8, 0, 8, 0, 8, 1, 1, 0x11, 0,
        .. OneCodeTable(0x00, 0x00), 0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0, 0, 0x7F,
    ];

    /// <summary>Expects the lenient decode of a damaged file to give the pixels of the file without its damaged scan.</summary>
    private static void AssertRecoversTo(byte[] withoutDamagedScan, byte[] damaged)
    {
        RasterImage recovered = JpegDecoder.DecodeForPdf(damaged, ImageDecodeLimits.Default, null, lenient: true, out string? recovery).Image!;

        Assert.NotNull(recovery);
        AssertSameImage(DecodeSingle(new JpegCodec(), withoutDamagedScan), recovered);
    }

    /// <summary>A DHT segment whose table has the single one-bit code 0 for <paramref name="symbol"/>.</summary>
    private static byte[] OneCodeTable(byte classAndId, byte symbol) =>
        [0xFF, 0xC4, 0, 20, classAndId, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, symbol];

    /// <summary>The offset of every SOS marker with its Ss, Se, Ah and Al.</summary>
    private static List<(int Offset, (int Start, int End, int High, int Low) Parameters)> ScanHeaders(byte[] jpeg)
    {
        var result = new List<(int, (int, int, int, int))>();
        foreach ((byte marker, int start, _) in Segments(jpeg))
        {
            if (marker == 0xDA)
            {
                int p = start + 5 + (jpeg[start + 4] * 2);
                result.Add((start, (jpeg[p], jpeg[p + 1], jpeg[p + 2] >> 4, jpeg[p + 2] & 15)));
            }
        }

        return result;
    }

    /// <summary>Replaces the parameters of the second (first AC) scan of a gray file and expects it to be rejected.</summary>
    private static void AssertScanRejected(byte start, byte end, byte approximation, string message)
    {
        byte[] jpeg = Encode(Codec(true), Smooth(32, 32, PixelFormat.Gray8));
        int parameters = ScanHeaders(jpeg)[1].Offset + 7;
        jpeg[parameters] = start;
        jpeg[parameters + 1] = end;
        jpeg[parameters + 2] = approximation;
        AssertRejected(jpeg, message);
    }

    private static void AssertRejected(byte[] jpeg, string message) =>
        Assert.Contains(message, Assert.Throws<ImageCodecException>(() => Decode(new JpegCodec(), jpeg)).Message);
}
