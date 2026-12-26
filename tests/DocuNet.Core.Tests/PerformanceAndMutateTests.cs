using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Parity, determinism, sealing and allocation tests for Section 7: SIMD kernels (<see cref="RasterSimd"/>),
/// row-band parallelism (<see cref="ParallelRows"/>), pooled scratch buffers, and <see cref="RasterImage.Mutate"/>.
/// </summary>
public sealed class PerformanceAndMutateTests
{
    // ---------------------------------------------------------------- SIMD bit-exactness

    [Fact]
    public void Narrow16To8_Matches_Exact_Division_For_Every_UInt16()
    {
        byte[] src = new byte[65536 * 2];
        for (int v = 0; v < 65536; v++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(src.AsSpan(v * 2, 2), (ushort)v);
        }

        byte[] dst = new byte[65536];
        RasterSimd.Narrow16To8(src, dst, 65536);

        for (int v = 0; v < 65536; v++)
        {
            byte expected = (byte)((v + 128) / 257);
            Assert.Equal(expected, dst[v]);
        }
    }

    [Fact]
    public void Widen8To16_And_Narrow16To8_Are_Bit_Exact_Across_All_Tail_Lengths()
    {
        for (int count = 0; count <= 67; count++)
        {
            byte[] src8 = new byte[count];
            for (int i = 0; i < count; i++)
            {
                src8[i] = (byte)((i * 37) + 13);
            }

            byte[] wide = new byte[count * 2];
            RasterSimd.Widen8To16(src8, wide, count);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(Rgba64Color.To16(src8[i]), BinaryPrimitives.ReadUInt16LittleEndian(wide.AsSpan(i * 2, 2)));
            }

            byte[] roundTrip = new byte[count];
            RasterSimd.Narrow16To8(wide, roundTrip, count);
            Assert.Equal(src8, roundTrip);
        }
    }

    [Fact]
    public void Pixel_Conversion_Simd_Matches_Scalar_Across_All_Widths()
    {
        for (int width = 0; width <= 67; width++)
        {
            // Rgb24 -> Rgba32
            byte[] rgb = PatternBytes(width * 3, 11);
            byte[] rgba = new byte[width * 4];
            RasterSimd.Rgb24ToRgba32(rgb, rgba, width);
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(rgb[x * 3], rgba[x * 4]);
                Assert.Equal(rgb[(x * 3) + 1], rgba[(x * 4) + 1]);
                Assert.Equal(rgb[(x * 3) + 2], rgba[(x * 4) + 2]);
                Assert.Equal(255, rgba[(x * 4) + 3]);
            }

            // Rgba32 -> Rgb24
            byte[] rgbaSrc = PatternBytes(width * 4, 29);
            byte[] rgbOut = new byte[width * 3];
            RasterSimd.Rgba32ToRgb24(rgbaSrc, rgbOut, width);
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(rgbaSrc[x * 4], rgbOut[x * 3]);
                Assert.Equal(rgbaSrc[(x * 4) + 1], rgbOut[(x * 3) + 1]);
                Assert.Equal(rgbaSrc[(x * 4) + 2], rgbOut[(x * 3) + 2]);
            }

            // Rgba32 <-> Bgra32
            byte[] bgra = new byte[width * 4];
            RasterSimd.SwapRedBlue32(rgbaSrc, bgra, width);
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(rgbaSrc[(x * 4) + 2], bgra[x * 4]);
                Assert.Equal(rgbaSrc[(x * 4) + 1], bgra[(x * 4) + 1]);
                Assert.Equal(rgbaSrc[x * 4], bgra[(x * 4) + 2]);
                Assert.Equal(rgbaSrc[(x * 4) + 3], bgra[(x * 4) + 3]);
            }

            // Gray8 -> Rgba32
            byte[] gray = PatternBytes(width, 53);
            byte[] grayRgba = new byte[width * 4];
            RasterSimd.Gray8ToRgba32(gray, grayRgba, width);
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(gray[x], grayRgba[x * 4]);
                Assert.Equal(gray[x], grayRgba[(x * 4) + 1]);
                Assert.Equal(gray[x], grayRgba[(x * 4) + 2]);
                Assert.Equal(255, grayRgba[(x * 4) + 3]);
            }
        }
    }

    [Fact]
    public void Accumulation_Simd_Matches_Scalar_Bit_Exactly()
    {
        for (int len = 0; len <= 37; len++)
        {
            double[] accD = new double[len];
            double[] expectedD = new double[len];
            double[] lineD = new double[len];
            float[] lineF = new float[len];
            for (int i = 0; i < len; i++)
            {
                accD[i] = expectedD[i] = (i * 1.25) - 7.5;
                lineD[i] = (i * 0.375) + 0.125;
                lineF[i] = (float)((i * 0.5) - 3.25);
            }

            const double weight = 0.625;
            RasterSimd.AddScaled(accD, lineD, weight);
            for (int i = 0; i < len; i++)
            {
                expectedD[i] += weight * lineD[i];
            }

            Assert.Equal(expectedD, accD);

            RasterSimd.AddScaled(accD, lineF, -0.25);
            for (int i = 0; i < len; i++)
            {
                expectedD[i] += -0.25 * lineF[i];
            }

            Assert.Equal(expectedD, accD);

            foreach (long times in new long[] { -5, -1, 0, 1, 7 })
            {
                long[] accL = new long[len];
                long[] expectedL = new long[len];
                long[] vals = new long[len];
                for (int i = 0; i < len; i++)
                {
                    accL[i] = expectedL[i] = (i * 1000L) - 500;
                    vals[i] = (i * 37L) + 11;
                }

                RasterSimd.AddTimes(accL, vals, times);
                for (int i = 0; i < len; i++)
                {
                    expectedL[i] += vals[i] * times;
                }

                Assert.Equal(expectedL, accL);
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Fast_Invert_Matches_ColorMatrix_Invert_For_Every_Format(PixelFormat format)
    {
        RasterImage src = MakePattern(37, 19, format);
        if (format == PixelFormat.Mono1)
        {
            // Dirty the trailing padding bits to verify Invert clears them.
            for (int y = 0; y < src.Height; y++)
            {
                src.GetRowSpan(y)[^1] |= 0x07;
            }
        }

        RasterImage fast = src.Invert();
        RasterImage reference = src.ApplyColorMatrix(ColorMatrix.CreateInvert());

        Assert.Equal(reference.ReadOnlyData.ToArray(), fast.ReadOnlyData.ToArray());
    }

    // ---------------------------------------------------------------- Parallel row determinism

    [Fact]
    public void Large_Image_Parallel_Operations_Are_Deterministic_And_Accurate()
    {
        // 600 × 520 = 312,000 pixels > ParallelRows.PixelThreshold (262,144).
        var large = new RasterImage(600, 520, PixelFormat.Rgba32, 96, 96);
        for (int y = 0; y < large.Height; y++)
        {
            Span<byte> row = large.GetRowSpan(y);
            for (int x = 0; x < large.Width; x++)
            {
                int i = x * 4;
                row[i] = (byte)((x + y) & 0xFF);
                row[i + 1] = (byte)((x * 3) & 0xFF);
                row[i + 2] = (byte)((y * 5) & 0xFF);
                row[i + 3] = (byte)(((x ^ y) & 0x7F) + 128);
            }
        }

        // ConvertTo (parallel) — verify against independent scalar expectations across multiple rows.
        RasterImage bgra1 = large.ConvertTo(PixelFormat.Bgra32);
        RasterImage bgra2 = large.ConvertTo(PixelFormat.Bgra32);
        Assert.Equal(bgra1.ReadOnlyData.ToArray(), bgra2.ReadOnlyData.ToArray());
        for (int y = 0; y < large.Height; y += 37)
        {
            for (int x = 0; x < large.Width; x += 43)
            {
                Assert.Equal(large.GetPixel(x, y), bgra1.GetPixel(x, y));
            }
        }

        // ApplyColorMatrix (parallel)
        RasterImage bright1 = large.Brightness(1.2);
        RasterImage bright2 = large.Brightness(1.2);
        Assert.Equal(bright1.ReadOnlyData.ToArray(), bright2.ReadOnlyData.ToArray());
        RgbaColor sampleSrc = large.GetPixel(100, 300);
        RgbaColor sampleDst = bright1.GetPixel(100, 300);
        Assert.Equal((byte)Math.Min(255, (int)((sampleSrc.R * 1.2) + 0.5)), sampleDst.R);
        Assert.Equal(sampleSrc.A, sampleDst.A);

        // Gamma LUT (parallel)
        RasterImage gamma1 = large.Gamma(1.5);
        RasterImage gamma2 = large.Gamma(1.5);
        Assert.Equal(gamma1.ReadOnlyData.ToArray(), gamma2.ReadOnlyData.ToArray());

        // Resize NearestNeighbor (parallel)
        RasterImage near1 = large.Resize(550, 500, ResizeFilter.NearestNeighbor);
        RasterImage near2 = large.Resize(550, 500, ResizeFilter.NearestNeighbor);
        Assert.Equal(near1.ReadOnlyData.ToArray(), near2.ReadOnlyData.ToArray());

        // Warp (parallel)
        RasterImage rot1 = large.Rotate(7.5, ResizeFilter.Bilinear, expandCanvas: false);
        RasterImage rot2 = large.Rotate(7.5, ResizeFilter.Bilinear, expandCanvas: false);
        Assert.Equal(rot1.ReadOnlyData.ToArray(), rot2.ReadOnlyData.ToArray());
    }

    [Fact]
    public void ParallelRows_Covers_Entire_Range_Even_For_Array_MaxLength_Height()
    {
        var ranges = new System.Collections.Concurrent.ConcurrentBag<(int Start, int End)>();
        ParallelRows.ForRange(1, Array.MaxLength, (start, end) => ranges.Add((start, end)));

        var ordered = ranges.OrderBy(r => r.Start).ToList();
        Assert.NotEmpty(ordered);
        Assert.Equal(0, ordered[0].Start);
        Assert.Equal(Array.MaxLength, ordered[^1].End);
        for (int i = 1; i < ordered.Count; i++)
        {
            Assert.Equal(ordered[i - 1].End, ordered[i].Start);
        }
    }

    [Fact]
    public void Mutate_Rejects_CrossThread_Access_Reentrancy_And_Invalid_Calls_After_Seal()
    {
        var black = new RasterImage(1, 1, PixelFormat.Gray8);

        // Cross-thread access throws InvalidOperationException and never modifies the returned image.
        Exception? crossThreadError = null;
        RasterImage afterCross = black.Mutate(m =>
        {
            var thread = new Thread(() =>
            {
                try
                {
                    m.Draw(c => c.Clear(RgbaColor.White));
                }
                catch (Exception ex)
                {
                    crossThreadError = ex;
                }
            });
            thread.Start();
            thread.Join();
        });
        Assert.IsType<InvalidOperationException>(crossThreadError);
        Assert.Equal(RgbaColor.Black, afterCross.GetPixel(0, 0));

        // Reentrant mutator call inside Draw throws InvalidOperationException.
        Assert.Throws<InvalidOperationException>(() =>
            black.Mutate(m => m.Draw(_ => m.Resize(2, 2))));

        // Caught exception inside Draw seals the mutator so partial drawing cannot leak.
        Assert.Throws<ObjectDisposedException>(() =>
            black.Mutate(m =>
            {
                try
                {
                    m.Draw(c =>
                    {
                        c.Clear(RgbaColor.White);
                        throw new InvalidOperationException("draw failed");
                    });
                }
                catch (InvalidOperationException)
                {
                    // Swallowed; mutator is now sealed, so returning from Mutate throws ObjectDisposedException.
                }
            }));

        // Sealed mutator throws ObjectDisposedException even for invalid arguments.
        RasterImageMutator? sealedMutator = null;
        _ = black.Mutate(m => sealedMutator = m);
        Assert.Throws<ObjectDisposedException>(() => sealedMutator!.Brightness(-1));
        Assert.Throws<ObjectDisposedException>(() => sealedMutator!.Draw(null!));

        // WithResolution(double dpi) reports parameter name "dpi".
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            black.Mutate(m => m.WithResolution(0)));
        Assert.Equal("dpi", ex.ParamName);
    }

    // ---------------------------------------------------------------- RasterImage.Mutate

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Mutate_InPlace_Chain_Is_Bit_Identical_To_Immutable_Chain(PixelFormat format)
    {
        RasterImage source = MakePattern(35, 21, format);
        byte[] sourceSnapshot = source.ReadOnlyData.ToArray();
        RasterImage overlay = MakePattern(11, 9, PixelFormat.Rgba32);

        RasterImage expected = source
            .Brightness(1.15)
            .Contrast(1.1)
            .Gamma(1.2)
            .Levels(10, 240, 1.0, 5, 250)
            .Invert()
            .Flip(FlipMode.Horizontal)
            .Flip(FlipMode.Vertical)
            .DrawImage(overlay, AnchorPosition.BottomRight, opacity: 0.6)
            .Draw(c => c.FillRectangle(2, 2, 6, 4, new RgbaColor(200, 50, 100, 180)));

        RasterImage actual = source.Mutate(m => m
            .Brightness(1.15)
            .Contrast(1.1)
            .Gamma(1.2)
            .Levels(10, 240, 1.0, 5, 250)
            .Invert()
            .Flip(FlipMode.Horizontal)
            .Flip(FlipMode.Vertical)
            .DrawImage(overlay, AnchorPosition.BottomRight, opacity: 0.6)
            .Draw(c => c.FillRectangle(2, 2, 6, 4, new RgbaColor(200, 50, 100, 180))));

        // Source was not modified.
        Assert.Equal(sourceSnapshot, source.ReadOnlyData.ToArray());

        // Result is bit-identical.
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        Assert.Equal(expected.ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Mutate_Mixed_Shape_And_Format_Chain_Matches_Immutable_Chain()
    {
        RasterImage source = MakePattern(40, 30, PixelFormat.Rgb24);

        RasterImage expected = source
            .Resize(24, 18, ResizeFilter.Bicubic)
            .Saturation(1.3)
            .Crop(2, 2, 20, 14)
            .Rotate(RotationAngle.Clockwise90)
            .Pad(24, 24, AnchorPosition.Center, RgbaColor.White)
            .GaussianBlur(1.0)
            .ConvertTo(PixelFormat.Bgra32);

        int midWidth = 0;
        int midHeight = 0;
        PixelFormat midFormat = default;

        RasterImage actual = source.Mutate(m =>
        {
            m.Resize(24, 18, ResizeFilter.Bicubic)
                .Saturation(1.3)
                .Crop(2, 2, 20, 14);
            midWidth = m.Width;
            midHeight = m.Height;
            midFormat = m.Format;
            m.Rotate(RotationAngle.Clockwise90)
                .Pad(24, 24, AnchorPosition.Center, RgbaColor.White)
                .GaussianBlur(1.0)
                .ConvertTo(PixelFormat.Bgra32);
        });

        Assert.Equal((20, 14, PixelFormat.Rgb24), (midWidth, midHeight, midFormat));
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        Assert.Equal(expected.ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Mutate_Flip_Resets_Exif_And_Xmp_Orientation()
    {
        byte[] xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" tiff:Orientation=\"6\"/></rdf:RDF></x:xmpmeta>"u8.ToArray();
        RasterImage source = MakePattern(16, 10, PixelFormat.Rgb24)
            .WithOrientation(ExifOrientation.RightTop)
            .WithXmpProfile(xmp);

        RasterImage expected = source.Flip(FlipMode.Horizontal);
        RasterImage actual = source.Mutate(m => m.Flip(FlipMode.Horizontal));

        Assert.Equal(expected.Orientation, actual.Orientation);
        Assert.Equal(ExifOrientation.TopLeft, actual.Orientation);
        Assert.Equal(expected.XmpProfile.ToArray(), actual.XmpProfile.ToArray());
        Assert.Equal(expected.ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Mutate_Seals_Mutator_After_Completion_And_On_Exception()
    {
        RasterImage source = MakePattern(12, 12, PixelFormat.Rgba32);
        RasterImageMutator? escaped = null;

        RasterImage result = source.Mutate(m =>
        {
            escaped = m;
            m.Invert();
        });

        Assert.NotNull(escaped);
        Assert.Throws<ObjectDisposedException>(() => escaped!.Invert());
        Assert.Throws<ObjectDisposedException>(() => _ = escaped!.Width);

        RasterImageMutator? failed = null;
        Assert.Throws<InvalidOperationException>(() => source.Mutate(m =>
        {
            failed = m;
            throw new InvalidOperationException("boom");
        }));

        Assert.NotNull(failed);
        Assert.Throws<ObjectDisposedException>(() => failed!.Flip(FlipMode.Vertical));
        Assert.Throws<ArgumentNullException>(() => source.Mutate(null!));
        Assert.Equal(12, result.Width);
    }

    [Fact]
    public void Mutate_InPlace_Allocates_Far_Less_Than_Chained_Immutable_Calls()
    {
        RasterImage source = MakePattern(256, 256, PixelFormat.Rgba32);

        // Warm up JIT and pools.
        _ = source.Mutate(m => m.Brightness(1.1).Contrast(1.1).Invert().Flip(FlipMode.Horizontal).Flip(FlipMode.Vertical));
        _ = source.Brightness(1.1).Contrast(1.1).Invert().Flip(FlipMode.Horizontal).Flip(FlipMode.Vertical);

        long beforeImmutable = GC.GetAllocatedBytesForCurrentThread();
        RasterImage imm = source
            .Brightness(1.1)
            .Contrast(1.1)
            .Gamma(1.2)
            .Invert()
            .Flip(FlipMode.Horizontal)
            .Flip(FlipMode.Vertical);
        long immutableBytes = GC.GetAllocatedBytesForCurrentThread() - beforeImmutable;

        long beforeMutate = GC.GetAllocatedBytesForCurrentThread();
        RasterImage mut = source.Mutate(m => m
            .Brightness(1.1)
            .Contrast(1.1)
            .Gamma(1.2)
            .Invert()
            .Flip(FlipMode.Horizontal)
            .Flip(FlipMode.Vertical));
        long mutateBytes = GC.GetAllocatedBytesForCurrentThread() - beforeMutate;

        Assert.Equal(imm.ReadOnlyData.ToArray(), mut.ReadOnlyData.ToArray());

        // 6 chained 256×256 Rgba32 images = ~1.5 MB; Mutate allocates 1 image (~256 KB) + tiny LUTs.
        Assert.True(mutateBytes < immutableBytes / 3, $"Expected Mutate ({mutateBytes:N0} B) to allocate < 1/3 of immutable chain ({immutableBytes:N0} B).");
    }

    // ---------------------------------------------------------------- Helpers

    public static TheoryData<PixelFormat> AllFormats
    {
        get
        {
            var data = new TheoryData<PixelFormat>();
            foreach (PixelFormat f in Enum.GetValues<PixelFormat>())
            {
                data.Add(f);
            }

            return data;
        }
    }

    private static byte[] PatternBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i * 73) + seed) & 0xFF);
        }

        return data;
    }

    private static RasterImage MakePattern(int width, int height, PixelFormat format)
    {
        var img = new RasterImage(width, height, format, 96, 96);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                img.SetPixel64(x, y, new Rgba64Color(
                    (ushort)((x * 1777) + (y * 293)),
                    (ushort)((x * 419) ^ (y * 9973)),
                    (ushort)((x + y) * 1531),
                    (ushort)(65535 - ((x * 521) & 0x7FFF))));
            }
        }

        return img;
    }
}
