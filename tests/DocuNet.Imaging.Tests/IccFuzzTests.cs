using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.IccProfileTests;
using static DocuNet.Imaging.Tests.IccTestProfiles;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Deterministic fuzzing of ICC handling: the profile parser and converter must never throw anything but
/// <see cref="ImageCodecException"/> (and <see cref="IccProfile.TryParse"/> nothing at all), and a damaged embedded
/// profile (PNG <c>iCCP</c>, JPEG <c>APP2</c> chunks, TIFF tag 34675) must never fail or alter the decoded pixels.
/// </summary>
public sealed class IccFuzzTests
{
    private const int Seed = 20261213;

    private static readonly byte[][] SeedProfiles =
    [
        Srgb(),
        DisplayP3(),
        GrayGamma(2.8),
        Gray(Para(4, 2.4, 0.9, 0.08, 0.1, 0.1, 0.01, 0.005)),
        Gray(Curv([0, 1000, 30000, 65535]), pcs: "Lab "),
        RgbWithCurve(CurvGamma(1.8), version: 2),
        ClutOnlyRgb(),
        Cmyk(),
    ];

    [Fact]
    public void Fuzz_IccProfile_TryParse_And_Conversion()
    {
        var rng = new Random(Seed);
        RasterImage rgb = Pattern(6, 5, PixelFormat.Rgba32);
        RasterImage gray = Pattern(6, 5, PixelFormat.Gray8);
        int iteration = 0;
        foreach (byte[] seed in SeedProfiles)
        {
            for (int i = 0; i < 400; i++, iteration++)
            {
                byte[] mutated = i % 10 == 0 ? Truncate(seed, rng) : Mutate(seed, rng);
                ExerciseProfile(mutated, rgb, gray, $"profile #{iteration}");
            }
        }

        for (int i = 0; i < 300; i++, iteration++)
        {
            byte[] random = new byte[rng.Next(0, 600)];
            rng.NextBytes(random);
            if (random.Length >= 40 && i % 2 == 0)
            {
                "acsp"u8.CopyTo(random.AsSpan(36)); // get past the signature check
                BinaryPrimitives.WriteUInt32BigEndian(random, (uint)random.Length);
            }

            ExerciseProfile(random, rgb, gray, $"random #{iteration}");
        }
    }

    [Fact]
    public void Fuzz_Png_Iccp_Chunk_Never_Affects_Pixels()
    {
        var rng = new Random(Seed + 1);
        RasterImage source = Pattern(11, 7, PixelFormat.Rgb24);
        byte[] png = Encode(new PngCodec(), source.WithIccProfile(DisplayP3()));
        (string _, int offset, int length) = PngChunks(png).Single(c => c.Type == "iCCP");

        for (int i = 0; i < 400; i++)
        {
            byte[] mutated = (byte[])png.Clone();
            int flips = rng.Next(1, 6);
            for (int f = 0; f < flips; f++)
            {
                mutated[offset + rng.Next(length)] = (byte)rng.Next(256);
            }

            FixPngCrcs(mutated);
            RasterImage decoded = DecodeRaster(new PngCodec(), mutated);
            AssertSameImage(source, decoded);
            Assert.True(!decoded.HasIccProfile || IccProfile.IsCompatible(decoded.IccProfile, decoded.Format), $"png #{i}");
        }
    }

    [Fact]
    public void Png_Iccp_Edge_Cases_Are_Ignored()
    {
        RasterImage source = Pattern(5, 5, PixelFormat.Rgb24);
        byte[] png = Encode(new PngCodec(), source.WithIccProfile(Srgb()));
        (string _, int offset, int length) = PngChunks(png).Single(c => c.Type == "iCCP");
        int nul = Array.IndexOf(png, (byte)0, offset);

        byte[] badMethod = (byte[])png.Clone();
        badMethod[nul + 1] = 1;
        byte[] noName = (byte[])png.Clone();
        noName[offset] = 0;
        byte[] noTerminator = (byte[])png.Clone();
        Array.Fill(noTerminator, (byte)'A', offset, Math.Min(85, length));
        byte[] truncatedZlib = (byte[])png.Clone();
        truncatedZlib[offset + length - 1] ^= 0xFF; // corrupt Adler-32 / deflate tail

        foreach (byte[] variant in new[] { badMethod, noName, noTerminator, truncatedZlib })
        {
            FixPngCrcs(variant);
            RasterImage decoded = DecodeRaster(new PngCodec(), variant);
            AssertSameImage(source, decoded);
            Assert.False(decoded.HasIccProfile);
        }

        // A decompression bomb in iCCP stops at the budget.
        byte[] bomb = InsertPngChunkAfterHeader(png, "iCCP"u8, [.. "bomb"u8, 0, 0, .. Zlib(new byte[5_000_000])]);
        RasterImage first = DecodeRaster(new PngCodec(), bomb);
        Assert.False(first.HasIccProfile); // the first iCCP wins, and it is over the 4 MiB budget
        AssertSameImage(source, first);
    }

    /// <summary>Inserts a chunk right after IHDR (8-byte signature + 25-byte IHDR chunk) and fixes every CRC.</summary>
    private static byte[] InsertPngChunkAfterHeader(byte[] png, ReadOnlySpan<byte> type, byte[] body)
    {
        byte[] chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        type.CopyTo(chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        byte[] result = [.. png.AsSpan(0, 33), .. chunk, .. png.AsSpan(33)];
        FixPngCrcs(result);
        return result;
    }

    public static TheoryData<string> BrokenJpegChunkSets() =>
    [
        "gap", "duplicate", "wrong-total", "zero-sequence", "sequence-over-total", "zero-total", "oversize",
    ];

    [Theory]
    [MemberData(nameof(BrokenJpegChunkSets))]
    public void Jpeg_App2_Reassembly_Rejects_Inconsistent_Chunk_Sets(string kind)
    {
        (byte[] jpeg, RasterImage expected) = MultiChunkJpeg();
        List<(byte Marker, int Start, int Length, byte[] Payload)> segments = JpegSegments(jpeg);
        var icc = segments.Where(s => s.Marker == 0xE2).ToList();
        Assert.Equal(3, icc.Count);

        byte[] broken;
        var limits = ImageDecodeLimits.Default;
        switch (kind)
        {
            case "gap":
                broken = Remove(jpeg, icc[1]);
                break;
            case "duplicate":
                broken = Insert(jpeg, icc[1].Start, jpeg.AsSpan(icc[0].Start, icc[0].Length).ToArray());
                break;
            case "wrong-total":
                broken = (byte[])jpeg.Clone();
                broken[icc[2].Start + 4 + 13] = 4;
                break;
            case "zero-sequence":
                broken = (byte[])jpeg.Clone();
                broken[icc[0].Start + 4 + 12] = 0;
                break;
            case "sequence-over-total":
                broken = (byte[])jpeg.Clone();
                broken[icc[2].Start + 4 + 12] = 9;
                break;
            case "zero-total":
                broken = (byte[])jpeg.Clone();
                broken[icc[0].Start + 4 + 13] = 0;
                break;
            default:
                broken = jpeg;
                limits = new ImageDecodeLimits { MaxIccProfileBytes = 100_000 };
                break;
        }

        RasterImage decoded = DecodeRaster(new JpegCodec(limits), broken);
        Assert.False(decoded.HasIccProfile, kind);
        AssertSameImage(expected, decoded);
    }

    [Fact]
    public void Jpeg_App2_Chunks_Are_Reassembled_In_Sequence_Order()
    {
        (byte[] jpeg, RasterImage expected) = MultiChunkJpeg();
        var icc = JpegSegments(jpeg).Where(s => s.Marker == 0xE2).ToList();

        // Move chunk 1 after chunk 3: the file order is 2, 3, 1.
        byte[] chunk1 = jpeg.AsSpan(icc[0].Start, icc[0].Length).ToArray();
        byte[] reordered = Remove(jpeg, icc[0]);
        int afterLast = icc[2].Start + icc[2].Length - icc[0].Length;
        reordered = Insert(reordered, afterLast, chunk1);

        RasterImage decoded = DecodeRaster(new JpegCodec(), reordered);
        AssertSameImage(expected, decoded);
        Assert.Equal(LargeProfile(), decoded.IccProfile.ToArray());
    }

    [Fact]
    public void Fuzz_Jpeg_App2_Chunks_Never_Affect_Pixels()
    {
        var rng = new Random(Seed + 2);
        (byte[] jpeg, RasterImage expected) = MultiChunkJpeg();
        var icc = JpegSegments(jpeg).Where(s => s.Marker == 0xE2).ToList();

        for (int i = 0; i < 200; i++)
        {
            byte[] mutated = (byte[])jpeg.Clone();
            var segment = icc[rng.Next(icc.Count)];

            // Mutate the chunk header (sequence, total) or the profile bytes; never the segment length.
            int headerStart = segment.Start + 4 + 12;
            int position = rng.Next(3) == 0 ? headerStart + rng.Next(2) : segment.Start + 4 + rng.Next(segment.Length - 4);
            mutated[position] = (byte)rng.Next(256);

            RasterImage decoded = DecodeRaster(new JpegCodec(), mutated);
            AssertSameImage(expected, decoded);
            Assert.True(!decoded.HasIccProfile || IccProfile.IsCompatible(decoded.IccProfile, decoded.Format), $"jpeg #{i}");
        }
    }

    [Fact]
    public void Tiff_Icc_Tag_Edge_Cases_Are_Ignored()
    {
        RasterImage source = Pattern(7, 5, PixelFormat.Rgb24);
        byte[] tiff = Encode(new TiffCodec(), source.WithIccProfile(Srgb()));
        int entry = FindTiffEntry(tiff, 34675);
        Assert.True(entry > 0);
        Assert.Equal(7, BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 2))); // UNDEFINED

        byte[] wrongType = (byte[])tiff.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(wrongType.AsSpan(entry + 2), 3); // SHORT
        byte[] hugeCount = (byte[])tiff.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(hugeCount.AsSpan(entry + 4), uint.MaxValue);
        byte[] outsideFile = (byte[])tiff.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(outsideFile.AsSpan(entry + 8), (uint)tiff.Length - 10);
        byte[] garbageProfile = (byte[])tiff.Clone();
        uint valueOffset = BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(entry + 8));
        garbageProfile[valueOffset + 36] = (byte)'X'; // breaks 'acsp'

        foreach (byte[] variant in new[] { wrongType, hugeCount, outsideFile, garbageProfile })
        {
            RasterImage decoded = DecodeRaster(new TiffCodec(), variant);
            AssertSameImage(source, decoded);
            Assert.False(decoded.HasIccProfile);
        }

        // BYTE is accepted as well as UNDEFINED.
        byte[] byteType = (byte[])tiff.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(byteType.AsSpan(entry + 2), 1);
        Assert.Equal(Srgb(), DecodeRaster(new TiffCodec(), byteType).IccProfile.ToArray());

        // Over the budget: ignored without reading it.
        Assert.False(DecodeRaster(new TiffCodec(new ImageDecodeLimits { MaxIccProfileBytes = 64 }), tiff).HasIccProfile);
    }

    [Fact]
    public void Fuzz_Tiff_Icc_Tag_Never_Affects_Pixels()
    {
        var rng = new Random(Seed + 3);
        RasterImage source = Pattern(7, 5, PixelFormat.Gray8);
        byte[] tiff = Encode(new TiffCodec(), source.WithIccProfile(GrayGamma(2.8)));
        int entry = FindTiffEntry(tiff, 34675);
        uint valueOffset = BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(entry + 8));
        int profileLength = GrayGamma(2.8).Length;

        for (int i = 0; i < 300; i++)
        {
            byte[] mutated = (byte[])tiff.Clone();
            int position = rng.Next(4) == 0
                ? entry + 2 + rng.Next(10) // type, count or offset of the entry
                : (int)valueOffset + rng.Next(profileLength);
            mutated[position] = (byte)rng.Next(256);

            RasterImage decoded = DecodeRaster(new TiffCodec(), mutated);
            AssertSameImage(source, decoded);
            if (decoded.HasIccProfile)
            {
                IccColorConverter.TryConvertToSrgb(decoded, out _); // must not throw on whatever survived
            }
        }
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    private static void ExerciseProfile(byte[] data, RasterImage rgb, RasterImage gray, string label)
    {
        try
        {
            if (IccProfile.TryParse(data, out IccProfile? profile))
            {
                Assert.True(profile.Size >= IccProfile.HeaderSize, label);
                _ = profile.MatchesPixelFormat(PixelFormat.Rgb24);
            }

            IccProfile.ReadColorSpace(data);
            foreach (RasterImage image in new[] { rgb, gray })
            {
                RasterImage tagged = image.WithIccProfile(data);
                if (IccColorConverter.TryConvertToSrgb(tagged, out RasterImage converted))
                {
                    Assert.False(converted.HasIccProfile, label);
                    Assert.Equal((image.Width, image.Height, image.Format), (converted.Width, converted.Height, converted.Format));
                }
            }

            try
            {
                IccProfile.Parse(data);
            }
            catch (ImageCodecException)
            {
                // expected for invalid data
            }
        }
        catch (Exception ex)
        {
            Assert.Fail($"{label}: unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static byte[] LargeProfile() => RgbMatrixTrc(P3ToXyzD65, Para(3, SrgbParameters), paddingBytes: 150_000);

    private static (byte[] Jpeg, RasterImage Expected) MultiChunkJpeg()
    {
        RasterImage source = Smooth(24, 16, PixelFormat.Rgb24);
        byte[] jpeg = Encode(new JpegCodec(), source.WithIccProfile(LargeProfile()));
        byte[] plain = Encode(new JpegCodec(), source);
        return (jpeg, DecodeRaster(new JpegCodec(), plain)); // the same pixels as the profiled file
    }

    private static byte[] Remove(byte[] data, (byte Marker, int Start, int Length, byte[] Payload) segment) =>
        [.. data.AsSpan(0, segment.Start), .. data.AsSpan(segment.Start + segment.Length)];

    private static byte[] Insert(byte[] data, int at, byte[] bytes) => [.. data.AsSpan(0, at), .. bytes, .. data.AsSpan(at)];

    /// <summary>The offset of the first-IFD entry with <paramref name="tag"/> in a little-endian TIFF, or -1.</summary>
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

        return -1;
    }

    private static byte[] Truncate(byte[] source, Random rng) => source[..rng.Next(source.Length)];

    private static byte[] Mutate(byte[] source, Random rng)
    {
        byte[] data = (byte[])source.Clone();
        int mutations = rng.Next(1, 8);
        for (int m = 0; m < mutations; m++)
        {
            int pos = rng.Next(data.Length);
            switch (rng.Next(4))
            {
                case 0:
                    data[pos] ^= (byte)(1 << rng.Next(8));
                    break;
                case 1:
                    data[pos] = (byte)rng.Next(256);
                    break;
                case 2:
                    // Hit the header and tag table harder: counts, offsets and sizes.
                    data[rng.Next(Math.Min(data.Length, 132 + (12 * 12)))] = (byte)rng.Next(256);
                    break;
                default:
                    int at = Math.Min(pos, data.Length - 4);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), rng.Next(3) switch { 0 => uint.MaxValue, 1 => 0x8000_0000, _ => (uint)rng.Next(0, 70_000) });
                    break;
            }
        }

        return data;
    }
}
