using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Intrinsics;
using DocuNet.Core.Codecs;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Images large enough to be decoded with lookup tables and vectors (from 100,000 pixels) and on several threads (from
/// 512 x 512 pixels), compared with <see cref="JpegReferenceDecoder"/>.
/// </summary>
public sealed class JpegLargeImageTests
{
    /// <summary>Width, height, subsampling, MCUs per restart interval.</summary>
    public static TheoryData<int, int, JpegChromaSubsampling, int> Layouts() => new()
    {
        { 400, 260, JpegChromaSubsampling.Yuv420, 0 }, // one thread
        { 401, 263, JpegChromaSubsampling.Yuv444, 9 },
        { 700, 400, JpegChromaSubsampling.Yuv420, 0 },
        { 701, 399, JpegChromaSubsampling.Yuv444, 0 },
        { 715, 390, JpegChromaSubsampling.Yuv422, 0 },
        { 513, 1030, JpegChromaSubsampling.Yuv420, 1 },
        { 527, 521, JpegChromaSubsampling.Yuv444, 7 },
        { 530, 600, JpegChromaSubsampling.Yuv422, 34 }, // an MCU row
        { 700, 400, JpegChromaSubsampling.Yuv420, 157 }, // 8 intervals, more than a batch each
        { 700, 400, JpegChromaSubsampling.Yuv420, 158 }, // 7 intervals
        { 700, 400, JpegChromaSubsampling.Yuv444, 4000 }, // two intervals
        { 65000, 17, JpegChromaSubsampling.Yuv420, 5 },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Color_Matches_The_Reference(int width, int height, JpegChromaSubsampling subsampling, int restartInterval)
    {
        foreach (int quality in new[] { 40, 98 })
        {
            byte[] jpeg = Color(width, height, subsampling, restartInterval, quality);
            AssertDecodes(jpeg, JpegReferenceDecoder.Decode(jpeg).ToRgb());
        }
    }

    [Theory]
    [InlineData(JpegChromaSubsampling.Yuv420, 0x41, 1024, 256)]
    [InlineData(JpegChromaSubsampling.Yuv420, 0x41, 1009, 510)]
    [InlineData(JpegChromaSubsampling.Yuv420, 0x14, 512, 512)]
    [InlineData(JpegChromaSubsampling.Yuv422, 0x12, 512, 512)]
    [InlineData(JpegChromaSubsampling.Yuv422, 0x12, 499, 1017)]
    public void Unusual_Sampling_Factors_Match_The_Reference(JpegChromaSubsampling written, byte factors, int width, int height)
    {
        // The MCUs of a file with as many blocks each are taken for those of another layout.
        int mcus = (((width - 1) / (8 * (factors >> 4))) + 1) * (((height - 1) / (8 * (factors & 15))) + 1);
        foreach (int restartInterval in new[] { 0, 20 })
        {
            int mcuHeight = written == JpegChromaSubsampling.Yuv420 ? 16 : 8;
            byte[] jpeg = Color(16 * 32, mcus / 32 * mcuHeight, written, restartInterval, 90);
            int sof = Array.Find([.. JpegTestWriter.Segments(jpeg)], s => s.Marker == 0xC0).Start;
            (jpeg[sof + 5], jpeg[sof + 6]) = ((byte)(height >> 8), (byte)height);
            (jpeg[sof + 7], jpeg[sof + 8]) = ((byte)(width >> 8), (byte)width);
            jpeg[sof + 11] = factors;

            AssertDecodes(jpeg, JpegReferenceDecoder.Decode(jpeg).ToRgb());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    public void Rgb_And_Separate_Scans_Match_The_Reference(int restartInterval)
    {
        RasterImage[] planes = JpegTestWriter.SmoothPlanes(603, 451);

        byte[] ycc = JpegTestWriter.Merge(planes[..3], progressive: false, restartInterval);
        AssertDecodes(ycc, JpegReferenceDecoder.Decode(ycc).ToRgb());

        byte[] rgb = JpegTestWriter.Merge(planes[..3], progressive: false, restartInterval, JpegTestWriter.Adobe(0));
        AssertDecodes(rgb, JpegReferenceDecoder.Decode(rgb).Samples);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    public void Gray_And_Cmyk_Match_The_Reference(int restartInterval)
    {
        RasterImage[] planes = JpegTestWriter.SmoothPlanes(603, 451);
        byte[] gray = JpegTestWriter.Merge(planes[..1], progressive: false, restartInterval);
        AssertDecodes(gray, JpegReferenceDecoder.Decode(gray).Samples);

        byte[] cmyk = JpegTestWriter.Merge(planes, progressive: false, restartInterval, JpegTestWriter.Adobe(0));
        byte[] samples = JpegReferenceDecoder.Decode(cmyk).Samples;
        Assert.Equal(samples, DecodeForPdf(cmyk, lenient: false, out _).CmykSamples);

        byte[] rgb = new byte[samples.Length / 4 * 3];
        for (int i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)(((samples[(i / 3 * 4) + (i % 3)] * samples[(i / 3 * 4) + 3]) + 127) / 255);
        }

        AssertDecodes(cmyk, rgb);
    }

    [Theory]
    [InlineData(JpegChromaSubsampling.Yuv420, 0)]
    [InlineData(JpegChromaSubsampling.Yuv444, 0)]
    [InlineData(JpegChromaSubsampling.Yuv422, 50)]
    public void Progressive_Files_Decode_To_The_Same_Pixels_As_Baseline(JpegChromaSubsampling subsampling, int restartInterval)
    {
        // Smooth but for a noisy corner, so that there are long end-of-band runs as well as dense blocks.
        RasterImage image = Smooth(700, 411, PixelFormat.Rgb24);
        var random = new Random(3);
        for (int i = 0; i < 9000; i++)
        {
            image.SetPixel(random.Next(200), random.Next(90), new RgbaColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        }

        foreach (int quality in new[] { 30, 90, 100 })
        {
            var options = new EncodeOptions { Quality = quality };
            byte[] baseline = Encode(Codec(subsampling, restartInterval), image, options);
            byte[] progressive = Encode(Codec(subsampling, restartInterval, progressive: true), image, options);
            AssertDecodes(progressive, JpegReferenceDecoder.Decode(baseline).ToRgb());
        }
    }

    [Fact]
    public void Progressive_Coefficients_Out_Of_Range_Are_Rejected()
    {
        RasterImage plane = JpegTestWriter.Plane(400, 300, (x, _) => 128 + (20 * Math.Cos(((2 * x) + 1) * Math.PI / 16))); // short codes only
        byte[] jpeg = JpegTestWriter.Merge([plane], progressive: true);
        int scan = JpegTestWriter.Segments(jpeg).First(s => s.Marker == 0xDA && jpeg[s.Start + 7] > 0).Start;
        jpeg[scan + 9] = 13; // the first AC scan now states bits that 16-bit coefficients do not have

        Assert.Equal("JPEG: AC coefficient out of range", Assert.Throws<ImageCodecException>(() => DecodeSingle(new JpegCodec(), jpeg)).Message);
    }

    [Fact]
    public void Vectors_Convert_Every_Chroma_Pair_Like_The_Fixed_Point_Formula()
    {
        for (int cb = 0; cb < 256; cb++)
        {
            for (int cr = 0; cr < 256; cr++)
            {
                Vector128<byte> r = Vector128.Create((byte)0, 17, 34, 51, 68, 85, 102, 119, 136, 153, 170, 187, 204, 221, 238, 255);
                Vector128<byte> g = Vector128.Create((byte)cb);
                Vector128<byte> b = Vector128.Create((byte)cr);
                JpegDecoder.YCbCrToRgb(ref r, ref g, ref b);
                for (int i = 0; i < 16; i++)
                {
                    int red = Math.Clamp((i * 17) + (((91881 * (cr - 128)) + 32768) >> 16), 0, 255);
                    int green = Math.Clamp((i * 17) + (((-22554 * (cb - 128)) - (46802 * (cr - 128)) + 32768) >> 16), 0, 255);
                    int blue = Math.Clamp((i * 17) + (((116130 * (cb - 128)) + 32768) >> 16), 0, 255);
                    if ((red, green, blue) != (r[i], g[i], b[i]))
                    {
                        Assert.Fail($"{i * 17}, {cb}, {cr}: expected {red}, {green}, {blue}, got {r[i]}, {g[i]}, {b[i]}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData("two markers")]
    [InlineData("late marker")]
    [InlineData("missing marker")]
    [InlineData("extra data")]
    [InlineData("truncated")]
    public void Damage_Between_Restart_Markers_Has_The_Outcome_Of_Decoding_In_Order(string damage)
    {
        byte[] jpeg = Color(700, 400, JpegChromaSubsampling.Yuv420, restartInterval: 11, quality: 90);
        int[] markers = [.. Enumerable.Range(0, jpeg.Length - 1).Where(i => jpeg[i] == 0xFF && jpeg[i + 1] is >= 0xD0 and <= 0xD7)];
        Assert.Equal((44 * 25 / 11) - 1, markers.Length);
        string expected = "JPEG: missing or out-of-sequence restart marker (expected RST4)";
        switch (damage)
        {
            case "two markers": // the first in the file counts, whichever thread finds its own first
                jpeg[markers[90] + 1] ^= 1;
                jpeg[markers[12] + 1] ^= 1;
                break;
            case "late marker":
                jpeg[markers[^3] + 1] ^= 1;
                expected = $"JPEG: missing or out-of-sequence restart marker (expected RST{(markers.Length - 3) % 8})";
                break;
            case "missing marker":
                jpeg = [.. jpeg[..markers[12]], .. jpeg[(markers[12] + 2)..]];
                break;
            case "extra data":
                jpeg = [.. jpeg[..markers[12]], 1, 2, 3, 4, 5, 6, 7, 8, 9, .. jpeg[markers[12]..]];
                expected = "JPEG: unexpected data before a restart marker";
                break;
            default:
                jpeg = jpeg[..(markers[40] + 30)];
                expected = "JPEG: entropy-coded data ends prematurely (truncated scan or unexpected marker)";
                break;
        }

        string message = Assert.Throws<ImageCodecException>(() => DecodeSingle(new JpegCodec(), jpeg)).Message;
        Assert.Equal(damage == "missing marker" ? message : expected, message);

        // Everything after the damage stays gray, although other threads have decoded some of it.
        RasterImage recovered = DecodeForPdf(jpeg, lenient: true, out string? recovery).Image!;
        Assert.Equal($"{message}; the image was decoded up to the damage", recovery);
        if (damage != "missing marker")
        {
            Assert.Equal(JpegReferenceDecoder.Decode(jpeg).ToRgb(), recovered.ReadOnlyData.ToArray());
        }

        Assert.Equal([128, 128, 128], recovered.ReadOnlyData[^3..].ToArray());
    }

    [Fact]
    public void Damage_Without_Restart_Markers_Keeps_The_Mcus_Before_It()
    {
        byte[] jpeg = Color(700, 400, JpegChromaSubsampling.Yuv420, restartInterval: 0, quality: 90);
        foreach (int length in new[] { jpeg.Length / 3, jpeg.Length - 40 })
        {
            byte[] cut = jpeg[..length];
            RasterImage recovered = DecodeForPdf(cut, lenient: true, out string? recovery).Image!;

            Assert.Contains("ends prematurely", recovery);
            Assert.Equal(JpegReferenceDecoder.Decode(cut).ToRgb(), recovered.ReadOnlyData.ToArray());
        }
    }

    [Fact]
    public void Fill_Bytes_Before_Restart_Markers_Are_Allowed()
    {
        byte[] jpeg = Color(700, 400, JpegChromaSubsampling.Yuv444, restartInterval: 88, quality: 80);
        var filled = new List<byte>();
        for (int i = 0; i < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && i + 1 < jpeg.Length && jpeg[i + 1] is >= 0xD0 and <= 0xD7)
            {
                filled.AddRange(Enumerable.Repeat((byte)0xFF, i % 3));
            }

            filled.Add(jpeg[i]);
        }

        AssertDecodes([.. filled], JpegReferenceDecoder.Decode(jpeg).ToRgb());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(20, false)]
    [InlineData(0, true)]
    public void Cancellation_Reaches_The_Caller_As_Thrown(int restartInterval, bool progressive)
    {
        byte[] jpeg = Encode(Codec(JpegChromaSubsampling.Yuv420, restartInterval, progressive), Smooth(1500, 1100, PixelFormat.Rgb24));
        var canceled = new CancellationToken(canceled: true);
        Assert.Equal(canceled, Assert.Throws<OperationCanceledException>(
            () => JpegDecoder.Decode(jpeg, ImageDecodeLimits.Default, canceled)).CancellationToken);
        AssertCancelsWhileRunning(token => JpegDecoder.Decode(jpeg, ImageDecodeLimits.Default, token));
    }

    [Fact]
    public void Cancellation_Is_Observed_While_Looking_For_Restart_Markers()
    {
        // Nothing but stuffed bytes, or a marker every few bytes. An unobserved cancellation returns a result instead.
        byte[] stuffed = new byte[32 << 20];
        byte[] markers = new byte[32 << 20];
        for (int i = 0; i < stuffed.Length; i += 2)
        {
            stuffed[i] = 0xFF;
            markers[i] = 0xFF;
            markers[i + 1] = (byte)(0xD0 + (i / 2 % 8));
        }

        int intervals = (markers.Length / 2) + 1;
        Assert.Null(JpegDecoder.FindRestartGroups(stuffed, 0, 100, 1, default));
        Assert.Equal(markers.Length - 2, JpegDecoder.FindRestartGroups(markers, 0, intervals, intervals - 1, default)![^1]);

        var canceled = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => JpegDecoder.FindRestartGroups(new byte[100], 0, 100, 1, canceled));
        AssertCancelsWhileRunning(token => JpegDecoder.FindRestartGroups(stuffed, 0, 100, 1, token));
        AssertCancelsWhileRunning(token => JpegDecoder.FindRestartGroups(markers, 0, intervals, intervals - 1, token));
    }

    /// <summary>
    /// Cancels <paramref name="action"/> from another thread after a quarter of the time it takes, so that a check of the token at
    /// its start is not enough. A busy machine may cancel too late, so there are several attempts, of which one must be observed.
    /// </summary>
    internal static void AssertCancelsWhileRunning(Action<CancellationToken> action)
    {
        TimeSpan delay = Enumerable.Range(0, 3).Min(_ =>
        {
            var watch = Stopwatch.StartNew();
            action(CancellationToken.None);
            return watch.Elapsed;
        }) / 4;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using var cancellation = new CancellationTokenSource();
            using var started = new ManualResetEventSlim();
            var canceler = new Thread(() =>
            {
                started.Wait();
                var watch = Stopwatch.StartNew();
                SpinWait.SpinUntil(() => watch.Elapsed >= delay);
                cancellation.Cancel();
            });
            canceler.Start();
            try
            {
                started.Set();
                action(cancellation.Token);
            }
            catch (OperationCanceledException ex)
            {
                Assert.Equal(cancellation.Token, ex.CancellationToken);
                return;
            }
            finally
            {
                canceler.Join();
            }
        }

        Assert.Fail("No cancellation was observed.");
    }

    [Fact]
    public void Images_Decoded_At_The_Same_Time_Do_Not_Disturb_Each_Other()
    {
        // Callers come and go, so the number of cores each may use changes while it decodes.
        byte[][] files =
        [
            Color(900, 700, JpegChromaSubsampling.Yuv420, 0, 90), Color(640, 560, JpegChromaSubsampling.Yuv444, 0, 70),
            Color(900, 700, JpegChromaSubsampling.Yuv422, 6, 90), Color(701, 503, JpegChromaSubsampling.Yuv420, 2, 50),
        ];
        byte[][] expected = [.. files.Select(f => JpegReferenceDecoder.Decode(f).ToRgb())];
        var failures = new ConcurrentQueue<string>();
        Thread[] callers =
        [
            .. Enumerable.Range(0, (2 * Environment.ProcessorCount) + 1).Select(caller => new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 2 + (caller % 5); i++)
                    {
                        AssertDecodes(files[(caller + i) % files.Length], expected[(caller + i) % files.Length]);
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex.ToString());
                }
            })),
        ];
        Array.ForEach(callers, t => t.Start());
        Array.ForEach(callers, t => t.Join());
        Assert.Empty(failures);
    }

    [Fact]
    public void Helping_Threads_May_Finish_After_The_Image()
    {
        // The last batch can be transformed on a pool thread that is still busy leaving when the caller has the image.
        byte[] jpeg = Color(520, 520, JpegChromaSubsampling.Yuv420, 0, 60);
        byte[] expected = JpegReferenceDecoder.Decode(jpeg).ToRgb();
        for (int i = 0; i < 400; i++)
        {
            AssertDecodes(jpeg, expected);
        }
    }

    private static JpegCodec Codec(JpegChromaSubsampling subsampling, int restartInterval, bool progressive = false) => new(
        encoderOptions: new JpegEncoderOptions { ChromaSubsampling = subsampling, RestartInterval = restartInterval, Progressive = progressive });

    /// <summary>A file with edges, smooth areas and saturated colors.</summary>
    private static byte[] Color(int width, int height, JpegChromaSubsampling subsampling, int restartInterval, int quality) =>
        Encode(Codec(subsampling, restartInterval), Pattern(width, height, PixelFormat.Rgb24), new EncodeOptions { Quality = quality });

    private static void AssertDecodes(byte[] jpeg, byte[] expected) =>
        Assert.True(expected.AsSpan().SequenceEqual(DecodeSingle(new JpegCodec(), jpeg).ReadOnlyData), "The pixels differ from the reference.");

    private static JpegPdfImage DecodeForPdf(byte[] jpeg, bool lenient, out string? recovery) =>
        JpegDecoder.DecodeForPdf(jpeg, ImageDecodeLimits.Default, null, lenient, out recovery);
}
