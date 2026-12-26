using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

public sealed class JpegCodecTests
{
    private readonly JpegCodec _codec = new();

    [Fact]
    public void RoundTrip_Rgb24_Is_Close_To_The_Original()
    {
        RasterImage source = Smooth(64, 48, PixelFormat.Rgb24);

        byte[] jpeg = Encode(_codec, source, new EncodeOptions { Quality = 90 });
        RasterImage decoded = DecodeSingle(_codec, jpeg);

        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE0], jpeg[..4]);
        Assert.Equal([0xFF, 0xD9], jpeg[^2..]);
        Assert.Equal(PixelFormat.Rgb24, decoded.Format);
        Assert.Equal((64, 48), (decoded.Width, decoded.Height));
        Assert.True(MeanAbsoluteError(source, decoded) < 3.0, $"MAE {MeanAbsoluteError(source, decoded)}");
    }

    [Fact]
    public void RoundTrip_Gray8_Produces_Single_Component_Grayscale()
    {
        RasterImage source = Smooth(40, 30, PixelFormat.Gray8);

        byte[] jpeg = Encode(_codec, source, new EncodeOptions { Quality = 90 });
        RasterImage decoded = DecodeSingle(_codec, jpeg);

        Assert.Equal(PixelFormat.Gray8, decoded.Format);
        Assert.Single(SofComponents(jpeg));
        Assert.True(MeanAbsoluteError(source, decoded) < 2.0, $"MAE {MeanAbsoluteError(source, decoded)}");
    }

    [Fact]
    public void Higher_Quality_Is_Larger_And_More_Accurate()
    {
        RasterImage source = Pattern(64, 64, PixelFormat.Rgb24);

        byte[] low = Encode(_codec, source, new EncodeOptions { Quality = 50 });
        byte[] high = Encode(_codec, source, new EncodeOptions { Quality = 95 });

        Assert.True(high.Length > low.Length, $"q95 {high.Length} bytes vs q50 {low.Length} bytes");
        double lowError = MeanAbsoluteError(source, DecodeSingle(_codec, low));
        double highError = MeanAbsoluteError(source, DecodeSingle(_codec, high));
        Assert.True(highError < lowError, $"q95 MAE {highError} vs q50 MAE {lowError}");
    }

    [Fact]
    public void Quality_Scales_The_Quantization_Tables()
    {
        // Quality 50 writes the Annex K tables unchanged; quality 100 writes all ones.
        byte[] q50 = Encode(_codec, Smooth(8, 8, PixelFormat.Gray8), new EncodeOptions { Quality = 50 });
        byte[] q100 = Encode(_codec, Smooth(8, 8, PixelFormat.Gray8), new EncodeOptions { Quality = 100 });

        int dqt50 = FindMarker(q50, 0xDB);
        int dqt100 = FindMarker(q100, 0xDB);
        Assert.Equal(16, q50[dqt50 + 5]); // first luminance entry (DC)
        Assert.Equal(11, q50[dqt50 + 6]); // zigzag 1 = natural (0,1)
        Assert.All(q100.AsSpan(dqt100 + 5, 64).ToArray(), v => Assert.Equal(1, v));
    }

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

    [Fact]
    public void RoundTrip_Preserves_Dpi()
    {
        RasterImage source = Smooth(16, 16, PixelFormat.Rgb24, dpiX: 300, dpiY: 200);

        RasterImage decoded = DecodeSingle(_codec, Encode(_codec, source));

        Assert.Equal(300.0, decoded.DpiX);
        Assert.Equal(200.0, decoded.DpiY);
    }

    [Theory]
    [InlineData(JpegChromaSubsampling.Yuv444, 0x11)]
    [InlineData(JpegChromaSubsampling.Yuv422, 0x21)]
    [InlineData(JpegChromaSubsampling.Yuv420, 0x22)]
    public void Decodes_Chroma_Subsampling_Modes(JpegChromaSubsampling subsampling, byte lumaSampling)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = subsampling });
        RasterImage source = Smooth(50, 34, PixelFormat.Rgb24);

        byte[] jpeg = Encode(codec, source, new EncodeOptions { Quality = 92 });
        RasterImage decoded = DecodeSingle(codec, jpeg);

        List<(byte Id, byte Sampling)> components = SofComponents(jpeg);
        Assert.Equal([(1, lumaSampling), (2, 0x11), (3, 0x11)], components);
        Assert.True(MeanAbsoluteError(source, decoded) < 3.5, $"{subsampling} MAE {MeanAbsoluteError(source, decoded)}");
    }

    [Theory]
    [InlineData(13, 17, JpegChromaSubsampling.Yuv420)]
    [InlineData(13, 17, JpegChromaSubsampling.Yuv444)]
    [InlineData(1, 1, JpegChromaSubsampling.Yuv420)]
    [InlineData(9, 3, JpegChromaSubsampling.Yuv422)]
    public void Handles_Dimensions_That_Are_Not_Multiples_Of_8(int width, int height, JpegChromaSubsampling subsampling)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = subsampling });
        var source = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                source.SetPixel(x, y, new RgbaColor(200, 60, 40)); // flat color: no edge artefacts
            }
        }

        RasterImage decoded = DecodeSingle(codec, Encode(codec, source, new EncodeOptions { Quality = 95 }));

        Assert.Equal((width, height), (decoded.Width, decoded.Height));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                AssertColorNear(new RgbaColor(200, 60, 40), decoded.GetPixel(x, y), 4);
            }
        }
    }

    [Fact]
    public void Decodes_Restart_Intervals()
    {
        RasterImage source = Smooth(70, 50, PixelFormat.Rgb24);
        var plain = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = JpegChromaSubsampling.Yuv420 });
        var restarts = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = JpegChromaSubsampling.Yuv420, RestartInterval = 2 });

        byte[] withRst = Encode(restarts, source);
        RasterImage expected = DecodeSingle(plain, Encode(plain, source));
        RasterImage actual = DecodeSingle(restarts, withRst);

        Assert.True(FindMarker(withRst, 0xDD) > 0);
        Assert.True(FindMarker(withRst, 0xD7) > 0, "expected RST markers to cycle through RST7");
        AssertSameImage(expected, actual);
    }

    [Fact]
    public void Encodes_Rgba_Composited_Over_White_And_Mono_As_Color()
    {
        var rgba = new RasterImage(16, 16, PixelFormat.Rgba32);
        rgba.Data.Clear(); // fully transparent black

        RasterImage fromRgba = DecodeSingle(_codec, Encode(_codec, rgba, new EncodeOptions { Quality = 95 }));
        AssertColorNear(RgbaColor.White, fromRgba.GetPixel(8, 8), 2);

        RasterImage mono = Pattern(16, 16, PixelFormat.Mono1);
        byte[] monoJpeg = Encode(_codec, mono);
        Assert.Equal(3, SofComponents(monoJpeg).Count);
        Assert.Equal(PixelFormat.Rgb24, DecodeSingle(_codec, monoJpeg).Format);
    }

    [Fact]
    public void Rejects_Unsupported_Processes_And_Malformed_Files()
    {
        byte[] jpeg = Encode(_codec, Smooth(16, 16, PixelFormat.Rgb24));

        // Lossless, hierarchical, arithmetic-coded and progressive arithmetic-coded frames.
        foreach (byte marker in new byte[] { 0xC3, 0xC5, 0xC9, 0xCA })
        {
            byte[] unsupported = (byte[])jpeg.Clone();
            unsupported[FindMarker(unsupported, 0xC0) + 1] = marker;
            Assert.Contains("unsupported", Assert.Throws<ImageCodecException>(() => Decode(_codec, unsupported)).Message);
        }

        // A progressive frame whose scan is a sequential one.
        byte[] progressive = (byte[])jpeg.Clone();
        progressive[FindMarker(progressive, 0xC0) + 1] = 0xC2;
        Assert.Contains("spectral selection", Assert.Throws<ImageCodecException>(() => Decode(_codec, progressive)).Message);

        Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg[..(FindMarker(jpeg, 0xDA) - 1)])); // no scan
        Assert.Throws<ImageCodecException>(() => Decode(_codec, [0xFF, 0xD8, 0xFF]));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, [0x00, 0x01, 0x02, 0x03]));
    }

    [Fact]
    public void Rejects_Truncated_Entropy_Data_And_Missing_Eoi()
    {
        byte[] jpeg = Encode(_codec, Smooth(16, 16, PixelFormat.Rgb24));
        Assert.Equal(16, DecodeSingle(_codec, jpeg).Width);

        // Missing entropy-coded bytes are an error, never fabricated zero bits.
        Assert.Contains("prematurely", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg[..^10])).Message);

        // Complete scan data but no EOI marker.
        Assert.Contains("EOI", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg[..^2])).Message);
    }

    [Fact]
    public void Rejects_Wrong_Or_Missing_Restart_Markers()
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { RestartInterval = 1 });
        byte[] jpeg = Encode(codec, Smooth(40, 24, PixelFormat.Rgb24));
        Assert.Equal(40, DecodeSingle(codec, jpeg).Width);
        int rst0 = FindMarker(jpeg, 0xD0);
        Assert.True(rst0 > FindMarker(jpeg, 0xDA));

        byte[] wrong = (byte[])jpeg.Clone();
        wrong[rst0 + 1] = 0xD1; // RST1 where RST0 is expected
        Assert.Contains("RST0", Assert.Throws<ImageCodecException>(() => Decode(codec, wrong)).Message);

        byte[] missing = [.. jpeg[..rst0], .. jpeg[(rst0 + 2)..]];
        Assert.Throws<ImageCodecException>(() => Decode(codec, missing));
    }

    [Fact]
    public void Rejects_Components_Not_Decoded_Exactly_Once()
    {
        byte[] gray = Encode(_codec, Smooth(16, 16, PixelFormat.Gray8));

        // The frame declares three components but the only scan codes component 1.
        int sof = FindMarker(gray, 0xC0);
        byte[] threeComponents =
        [
            .. gray[..sof], 0xFF, 0xC0, 0x00, 0x11, .. gray[(sof + 4)..(sof + 9)], 3,
            .. gray[(sof + 10)..(sof + 13)], 2, 0x11, 0, 3, 0x11, 0, .. gray[(sof + 13)..],
        ];
        Assert.Contains("never decoded", Assert.Throws<ImageCodecException>(() => Decode(_codec, threeComponents)).Message);

        // The same component coded by two scans.
        int sos = FindMarker(gray, 0xDA);
        byte[] twoScans = [.. gray[..^2], .. gray[sos..^2], 0xFF, 0xD9];
        Assert.Contains("more than one scan", Assert.Throws<ImageCodecException>(() => Decode(_codec, twoScans)).Message);
    }

    [Fact]
    public void Rejects_Zero_Quantization_Entries()
    {
        byte[] jpeg = Encode(_codec, Smooth(8, 8, PixelFormat.Gray8));
        jpeg[FindMarker(jpeg, 0xDB) + 10] = 0;

        Assert.Contains("zero", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg)).Message);
    }

    [Fact]
    public void Sixteen_Bit_Quantization_Tables_Need_Extended_Sequential()
    {
        byte[] baseline = Encode(_codec, Smooth(16, 16, PixelFormat.Gray8));
        byte[] wide = WidenQuantTable(baseline);

        Assert.Contains("16-bit", Assert.Throws<ImageCodecException>(() => Decode(_codec, wide)).Message);

        wide[FindMarker(wide, 0xC0) + 1] = 0xC1; // SOF1 allows 16-bit tables
        AssertSameImage(DecodeSingle(_codec, baseline), DecodeSingle(_codec, wide));
    }

    [Fact]
    public void Decodes_8_Bit_Extended_Sequential_Sof1_And_Rejects_12_Bit()
    {
        byte[] baseline = Encode(_codec, Smooth(29, 21, PixelFormat.Rgb24));
        byte[] sof1 = (byte[])baseline.Clone();
        int sof = FindMarker(sof1, 0xC0);
        sof1[sof + 1] = 0xC1;

        RasterImage decoded = DecodeSingle(_codec, sof1);
        Assert.Equal((29, 21, PixelFormat.Rgb24), (decoded.Width, decoded.Height, decoded.Format));
        AssertSameImage(DecodeSingle(_codec, baseline), decoded);

        byte[] twelveBit = (byte[])sof1.Clone();
        twelveBit[sof + 4] = 12;
        Assert.Contains("precision", Assert.Throws<ImageCodecException>(() => Decode(_codec, twelveBit)).Message);
    }

    [Fact]
    public void Neutral_Gray_RoundTrips_Exactly()
    {
        foreach (JpegChromaSubsampling subsampling in Enum.GetValues<JpegChromaSubsampling>())
        {
            var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = subsampling });
            var source = new RasterImage(16, 16, PixelFormat.Rgb24);
            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    source.SetPixel(x, y, new RgbaColor(128, 128, 128));
                }
            }

            RasterImage decoded = DecodeSingle(codec, Encode(codec, source, new EncodeOptions { Quality = 100 }));

            Assert.Equal(new RgbaColor(128, 128, 128), decoded.GetPixel(0, 0));
            Assert.Equal(new RgbaColor(128, 128, 128), decoded.GetPixel(15, 15));
        }
    }

    [Fact]
    public void Adobe_App14_Transform_Takes_Precedence_Over_Rgb_Component_Ids()
    {
        // Three uniform planes storing (Y=80, Cb=200, Cr=50): in raw RGB that is (80, 200, 50),
        // whereas YCbCr->RGB produces (~0, ~111, ~208).
        RasterImage[] planes =
        [
            JpegTestWriter.Plane(8, 8, (_, _) => 80),
            JpegTestWriter.Plane(8, 8, (_, _) => 200),
            JpegTestWriter.Plane(8, 8, (_, _) => 50),
        ];

        byte[] withAdobeYcc = JpegTestWriter.Merge(planes, progressive: false, extraSegments: JpegTestWriter.Adobe(1));
        PatchThreeComponentIdsToRgb(withAdobeYcc);

        // Adobe APP14 transform = 1 must take precedence over 'R','G','B' component IDs and decode as YCbCr.
        RasterImage decodedYcc = DecodeSingle(_codec, withAdobeYcc);
        AssertColorNear(new RgbaColor(0, 111, 208), decodedYcc.GetPixel(4, 4), 2);

        // Without Adobe APP14 (and without an external ColorTransform), 'R','G','B' component IDs decode as RGB.
        byte[] withoutAdobe = JpegTestWriter.Merge(planes, progressive: false);
        PatchThreeComponentIdsToRgb(withoutAdobe);
        RasterImage decodedRgb = DecodeSingle(_codec, withoutAdobe);
        AssertColorNear(new RgbaColor(80, 200, 50), decodedRgb.GetPixel(4, 4), 2);

        // An external ColorTransform = 1 also overrides 'R','G','B' component IDs when no Adobe marker is present.
        RasterImage decodedHintYcc = JpegDecoder.Decode(withoutAdobe, ImageDecodeLimits.Default, colorTransform: 1);
        AssertColorNear(new RgbaColor(0, 111, 208), decodedHintYcc.GetPixel(4, 4), 2);
    }

    private static void PatchThreeComponentIdsToRgb(byte[] jpeg)
    {
        ReadOnlySpan<byte> rgbIds = "RGB"u8;
        int scanIndex = 0;
        foreach ((byte marker, int start, int _) in JpegTestWriter.Segments(jpeg))
        {
            if (marker == 0xC0)
            {
                for (int i = 0; i < 3; i++)
                {
                    jpeg[start + 10 + (i * 3)] = rgbIds[i];
                }
            }
            else if (marker == 0xDA)
            {
                jpeg[start + 5] = rgbIds[scanIndex++];
            }
        }
    }

    [Fact]
    public void Encoder_Enforces_The_16_Bit_Frame_Dimensions()
    {
        RasterImage widest = new(65535, 1, PixelFormat.Gray8);
        Assert.Equal(65535, DecodeSingle(_codec, Encode(_codec, widest)).Width);

        Assert.Throws<ImageCodecException>(() => Encode(_codec, new RasterImage(65536, 1, PixelFormat.Gray8)));
        Assert.Throws<ImageCodecException>(() => Encode(_codec, new RasterImage(1, 65536, PixelFormat.Gray8)));

        // Nothing (not even SOI) is written for a rejected image.
        using var output = new MemoryStream();
        Assert.Throws<ImageCodecException>(() => _codec.Encode(Document.FromRaster(new RasterImage(65536, 1, PixelFormat.Gray8)), output));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Rejects_Overfull_Huffman_Table()
    {
        byte[] jpeg = Encode(_codec, Smooth(8, 8, PixelFormat.Gray8));
        int dht = FindMarker(jpeg, 0xC4);

        // DC luminance BITS start [0, 1, 5, ...]; [3, 1, 2, ...] keeps the symbol count but claims three 1-bit codes.
        jpeg[dht + 5] = 3;
        jpeg[dht + 7] = 2;

        Assert.Contains("Huffman", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg)).Message);
    }

    [Fact]
    public void Rejects_Huffman_Table_Using_The_All_Ones_Code()
    {
        byte[] jpeg = Encode(_codec, Smooth(8, 8, PixelFormat.Gray8));
        int dht = FindMarker(jpeg, 0xC4);

        // DC luminance BITS [0, 1, 5, 1, 1, 1, 1, 1, 1, ...]: moving the 9-bit code to length 8 makes the second
        // 8-bit code 11111111, which T.81 reserves.
        Assert.Equal(1, jpeg[dht + 12]);
        Assert.Equal(1, jpeg[dht + 13]);
        jpeg[dht + 12] = 2;
        jpeg[dht + 13] = 0;

        Assert.Contains("Huffman", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg)).Message);
    }

    [Fact]
    public void Rejects_Reserved_Ac_Symbols()
    {
        byte[] jpeg = Encode(_codec, Smooth(16, 16, PixelFormat.Gray8));
        int acTable = FindDht(jpeg, 0x10);

        // The Annex K AC luminance symbols start 01 02 03 00 (EOB); make EOB the reserved symbol 0x20 (run 2, size 0).
        int eob = acTable + 5 + 16 + 3;
        Assert.Equal(0x00, jpeg[eob]);
        jpeg[eob] = 0x20;

        Assert.Contains("reserved", Assert.Throws<ImageCodecException>(() => Decode(_codec, jpeg)).Message);
    }

    [Fact]
    public void Codec_Metadata()
    {
        Assert.Equal(DocumentFormat.Jpeg, _codec.Format);
        Assert.Equal([".jpg", ".jpeg"], _codec.FileExtensions);
        Assert.True(_codec.CanDecode([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.False(_codec.CanDecode([0xFF, 0xD8]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JpegCodec(encoderOptions: new JpegEncoderOptions { RestartInterval = -1 }));
    }

    /// <summary>Returns the index of the first <c>FF marker</c> pair (the FF byte).</summary>
    private static int FindMarker(byte[] jpeg, byte marker)
    {
        for (int i = 0; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == marker)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Index of the DHT marker whose first table has class/id byte <paramref name="classAndId"/>.</summary>
    private static int FindDht(byte[] jpeg, byte classAndId)
    {
        for (int i = 0; i + 4 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == 0xC4 && jpeg[i + 4] == classAndId)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Rewrites the first (single-table) DQT segment with 16-bit precision, keeping the same values.</summary>
    private static byte[] WidenQuantTable(byte[] jpeg)
    {
        int dqt = FindMarker(jpeg, 0xDB);
        Assert.Equal(67, (jpeg[dqt + 2] << 8) | jpeg[dqt + 3]); // one 8-bit table
        var segment = new List<byte> { 0xFF, 0xDB, 0x00, 131, (byte)(0x10 | (jpeg[dqt + 4] & 15)) };
        for (int i = 0; i < 64; i++)
        {
            segment.Add(0);
            segment.Add(jpeg[dqt + 5 + i]);
        }

        return [.. jpeg[..dqt], .. segment, .. jpeg[(dqt + 69)..]];
    }

    [Fact]
    public void Rejects_Trailing_Entropy_Bytes_Stray_Restart_And_Duplicate_Soi()
    {
        var codec = new JpegCodec();
        var gray = new RasterImage(8, 8, PixelFormat.Gray8);
        gray.Data.Fill(120);
        byte[] valid = Encode(codec, gray);
        int eoi = valid.Length - 2;

        // 1. Short trailing entropy bytes (< 8 bytes, prefetched into bit reader buffer) before EOI
        byte[] shortTrailing = [.. valid[..eoi], 0x12, 0x34, 0xFF, 0xD9];
        Assert.Throws<ImageCodecException>(() => Decode(codec, shortTrailing));

        // 2. Long trailing entropy bytes (>= 8 bytes) before EOI
        byte[] longTrailing = [.. valid[..eoi], 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 0xFF, 0xD9];
        Assert.Throws<ImageCodecException>(() => Decode(codec, longTrailing));

        // 3. Stray RST0 marker after the final MCU (DRI = 0)
        byte[] strayRst = [.. valid[..eoi], 0xFF, 0xD0, 0xFF, 0xD9];
        Assert.Throws<ImageCodecException>(() => Decode(codec, strayRst));

        // 4. Duplicate SOI marker inside the stream
        byte[] duplicateSoi = [.. valid[..eoi], 0xFF, 0xD8, 0xFF, 0xD9];
        Assert.Throws<ImageCodecException>(() => Decode(codec, duplicateSoi));
    }

    private static List<(byte Id, byte Sampling)> SofComponents(byte[] jpeg)
    {
        int sof = FindMarker(jpeg, 0xC0);
        int count = jpeg[sof + 9];
        var result = new List<(byte, byte)>();
        for (int i = 0; i < count; i++)
        {
            result.Add((jpeg[sof + 10 + (i * 3)], jpeg[sof + 11 + (i * 3)]));
        }

        return result;
    }
}
