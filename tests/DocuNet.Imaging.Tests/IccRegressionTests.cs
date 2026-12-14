using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.IccTestProfiles;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Regressions for ICC handling in the image codecs: cumulative budgets and sharing in multi-page TIFF, profiles
/// validated against the source color space (gray + alpha), structural validation and version gating, strict
/// <c>iCCP</c> zlib streams, <c>iCCP</c> placement and keywords, Group 4 gray profiles, and the
/// <c>MaxIccProfileBytes == int.MaxValue</c> overflow.
/// </summary>
public sealed class IccRegressionTests
{
    // ---- TIFF: sharing and the document budget ----------------------------------------------------------------------

    [Fact]
    public void Tiff_Pages_Referencing_One_Profile_Payload_Share_One_Array()
    {
        byte[] profile = GrayGamma(2.2);
        byte[] tiff = Tiff([profile], [GrayPage(0), GrayPage(0), GrayPage(0)]);

        // The shared payload is charged once: a budget of a single profile is enough for every page.
        var limits = new ImageDecodeLimits { MaxTotalIccProfileBytes = profile.Length };
        Document document = Decode(new TiffCodec(limits), tiff);
        Assert.Equal(3, document.PageCount);

        RasterImage[] pages = [.. document.Pages.Select(p => p.RenderToRaster())];
        Assert.All(pages, page => Assert.Equal(profile, page.IccProfile.ToArray()));
        Assert.True(Unsafe.AreSame(
            ref MemoryMarshal.GetReference(pages[0].IccProfile),
            ref MemoryMarshal.GetReference(pages[2].IccProfile)));
    }

    [Fact]
    public void Tiff_Distinct_Profiles_Are_Bounded_By_The_Document_Icc_Budget()
    {
        byte[] first = GrayGamma(2.2);
        byte[] second = GrayGamma(1.8);
        byte[] third = GrayGamma(2.8);
        byte[] tiff = Tiff([first, second, third], [GrayPage(0), GrayPage(1), GrayPage(2)]);

        // Room for two of the three distinct profiles: the third page decodes without one.
        var limits = new ImageDecodeLimits { MaxTotalIccProfileBytes = first.Length + second.Length };
        Document document = Decode(new TiffCodec(limits), tiff);
        Assert.Equal(first, document.Pages[0].RenderToRaster().IccProfile.ToArray());
        Assert.Equal(second, document.Pages[1].RenderToRaster().IccProfile.ToArray());
        Assert.False(document.Pages[2].RenderToRaster().HasIccProfile);

        // The default budget keeps all three.
        Assert.True(Decode(new TiffCodec(), tiff).Pages[2].RenderToRaster().HasIccProfile);
    }

    [Fact]
    public void Max_Total_Icc_Profile_Bytes_Is_Validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxTotalIccProfileBytes = 0 });
        Assert.Equal(16L * 1024 * 1024, ImageDecodeLimits.Default.MaxTotalIccProfileBytes);
    }

    // ---- Gray + alpha: profiles validated against the source --------------------------------------------------------

    [Theory]
    [InlineData("gray-alpha")]
    [InlineData("gray-trns")]
    public void Png_Gray_With_Transparency_Applies_A_Gray_Profile_And_Attaches_None(string kind)
    {
        byte[] png = GrayTransparentPng(kind, GrayGamma(2.8));
        RasterImage image = DecodeSingle(new PngCodec(), png);

        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.False(image.HasIccProfile);
        AssertGrayConverted(image, gamma: 2.8);
    }

    [Theory]
    [InlineData("gray-alpha")]
    [InlineData("gray-trns")]
    public void Png_Gray_With_Transparency_Rejects_An_Rgb_Profile(string kind)
    {
        RasterImage image = DecodeSingle(new PngCodec(), GrayTransparentPng(kind, Srgb()));
        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.False(image.HasIccProfile);
        AssertGrayUnchanged(image);
    }

    [Fact]
    public void Png_Gray_With_Transparency_Drops_An_Unsupported_Gray_Profile()
    {
        byte[] clutGray = Build("GRAY", "Lab ", "prtr", 4, [("desc", Desc("gray CLUT")), ("A2B0", Padding(64))]);
        RasterImage image = DecodeSingle(new PngCodec(), GrayTransparentPng("gray-alpha", clutGray));
        Assert.False(image.HasIccProfile);
        AssertGrayUnchanged(image);
    }

    [Fact]
    public void Tiff_Gray_Alpha_Applies_A_Gray_Profile_And_Rejects_An_Rgb_One()
    {
        RasterImage gray = DecodeSingle(new TiffCodec(), Tiff([GrayGamma(2.8)], [GrayAlphaPage(0)]));
        Assert.Equal(PixelFormat.Rgba32, gray.Format);
        Assert.False(gray.HasIccProfile);
        AssertGrayConverted(gray, gamma: 2.8);

        RasterImage rgb = DecodeSingle(new TiffCodec(), Tiff([Srgb()], [GrayAlphaPage(0)]));
        Assert.False(rgb.HasIccProfile);
        AssertGrayUnchanged(rgb);

        // A plain gray page keeps its (matching) gray profile.
        Assert.True(DecodeSingle(new TiffCodec(), Tiff([GrayGamma(2.8)], [GrayPage(0)])).HasIccProfile);
    }

    // ---- Structural validation and version gating ------------------------------------------------------------------

    [Fact]
    public void Structural_Validation_Accepts_Valid_Profiles_Including_Clut_Only()
    {
        Assert.True(IccProfile.IsStructurallyValid(Srgb(), out IccColorSpace rgb));
        Assert.Equal(IccColorSpace.Rgb, rgb);
        Assert.True(IccProfile.IsStructurallyValid(GrayGamma(2.2), out IccColorSpace gray));
        Assert.Equal(IccColorSpace.Gray, gray);
        Assert.True(IccProfile.IsStructurallyValid(ClutOnlyRgb(), out _));
        Assert.True(IccProfile.TryParse(ClutOnlyRgb(), out IccProfile? clut));
        Assert.False(clut.IsMatrixTrcRgb);
    }

    public static TheoryData<string> StructurallyInvalid() =>
    [
        "misaligned-tag", "tag-inside-table", "tag-past-declared-size", "declared-size-too-small", "no-acsp", "too-short",
    ];

    [Theory]
    [MemberData(nameof(StructurallyInvalid))]
    public void Structural_Validation_Rejects_Malformed_Tag_Tables(string kind)
    {
        byte[] data = Corrupt(Srgb(), kind);
        Assert.False(IccProfile.IsStructurallyValid(data, out IccColorSpace colorSpace));
        Assert.Equal(IccColorSpace.Unknown, colorSpace);
        Assert.False(IccProfile.TryParse(data, out _));
        Assert.False(IccProfile.IsCompatible(data, PixelFormat.Rgb24));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void Unsupported_Major_Versions_Do_Not_Parse_But_Stay_Structurally_Valid(int version)
    {
        byte[] data = Srgb();
        data[8] = (byte)version;
        Assert.True(IccProfile.IsStructurallyValid(data, out _));
        Assert.False(IccProfile.TryParse(data, out _));

        // Not converted: the image keeps its pixels (and its opaque profile).
        RasterImage image = Pattern(4, 4, PixelFormat.Rgb24).WithIccProfile(data);
        Assert.False(IccColorConverter.TryConvertToSrgb(image, out RasterImage same));
        Assert.Same(image, same);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("tiff")]
    public void Codecs_Neither_Write_Nor_Attach_A_Structurally_Invalid_Profile(string codecName)
    {
        byte[] invalid = Corrupt(Srgb(), "misaligned-tag");
        RasterImage source = Pattern(8, 8, PixelFormat.Rgb24).WithIccProfile(invalid);
        byte[] encoded = Encode(IccProfileTests.Codec(codecName), source);
        Assert.False(IccProfileTests.DecodeRaster(IccProfileTests.Codec(codecName), encoded).HasIccProfile);
        Assert.Equal(-1, encoded.AsSpan().IndexOf(invalid.AsSpan(128, 32)));

        // A TIFF tag carrying the invalid profile is ignored on decode as well.
        Assert.False(DecodeSingle(new TiffCodec(), Tiff([Corrupt(GrayGamma(2.2), "misaligned-tag")], [GrayPage(0)])).HasIccProfile);
    }

    // ---- PNG iCCP: strict zlib, placement, keyword ----------------------------------------------------------------

    [Theory]
    [InlineData("truncated")]
    [InlineData("no-trailer")]
    [InlineData("bad-adler")]
    [InlineData("trailing-garbage")]
    public void Png_Iccp_With_An_Incomplete_Or_Corrupt_Zlib_Stream_Is_Ignored(string kind)
    {
        byte[] zlib = Zlib(Srgb());
        zlib = kind switch
        {
            "truncated" => zlib[..(zlib.Length / 2)],
            "no-trailer" => zlib[..^4],
            "bad-adler" => [.. zlib[..^1], (byte)(zlib[^1] ^ 0x5A)],
            _ => [.. zlib, 1, 2, 3, 4],
        };

        RasterImage image = DecodeSingle(new PngCodec(), RgbPng(IccpBody("ICC Profile"u8, zlib)));
        Assert.False(image.HasIccProfile);

        // The intact stream is accepted.
        Assert.True(DecodeSingle(new PngCodec(), RgbPng(IccpBody("ICC Profile"u8, Zlib(Srgb())))).HasIccProfile);
    }

    [Fact]
    public void Png_Iccp_After_Plte_Or_Idat_Is_Ignored()
    {
        byte[] body = IccpBody("ICC Profile"u8, Zlib(Srgb()));
        byte[] indexed = PngTestWriter.Write(4, 2, colorType: 3, bitDepth: 8, (x, _) => [x % 2], palette: [255, 0, 0, 0, 0, 255]);

        Assert.True(DecodeSingle(new PngCodec(), InsertChunk(indexed, "IHDR", "iCCP", body)).HasIccProfile);
        Assert.False(DecodeSingle(new PngCodec(), InsertChunk(indexed, "PLTE", "iCCP", body)).HasIccProfile);
        Assert.False(DecodeSingle(new PngCodec(), InsertChunk(indexed, "IDAT", "iCCP", body)).HasIccProfile);
    }

    public static TheoryData<byte[], bool> Keywords() => new()
    {
        { "ICC Profile"u8.ToArray(), true },
        { "x"u8.ToArray(), true },
        { [0x50, 0xE9, 0xFF, 0xA1], true },          // Latin-1 letters
        { new byte[79].Select(_ => (byte)'k').ToArray(), true },
        { new byte[80].Select(_ => (byte)'k').ToArray(), false }, // too long
        { " leading"u8.ToArray(), false },
        { "trailing "u8.ToArray(), false },
        { "two  spaces"u8.ToArray(), false },
        { [0x41, 0x7F, 0x42], false },                // DEL
        { [0x41, 0x0A, 0x42], false },                // control character
        { [0x41, 0xA0, 0x42], false },                // non-breaking space
        { [0x41, 0x90, 0x42], false },                // C1 control range
    };

    [Theory]
    [MemberData(nameof(Keywords))]
    public void Png_Iccp_Profile_Name_Must_Be_A_Valid_Keyword(byte[] keyword, bool accepted)
    {
        RasterImage image = DecodeSingle(new PngCodec(), RgbPng(IccpBody(keyword, Zlib(Srgb()))));
        Assert.Equal(accepted, image.HasIccProfile);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("tiff")]
    public void Max_Icc_Profile_Bytes_Of_Int_MaxValue_Does_Not_Overflow(string codecName)
    {
        var limits = new ImageDecodeLimits { MaxIccProfileBytes = int.MaxValue };
        byte[] profile = Srgb();
        byte[] encoded = Encode(IccProfileTests.Codec(codecName), Pattern(8, 8, PixelFormat.Rgb24).WithIccProfile(profile));
        RasterImage decoded = IccProfileTests.DecodeRaster(IccProfileTests.Codec(codecName, limits), encoded);
        Assert.Equal(profile, decoded.IccProfile.ToArray());
    }

    // ---- TIFF Group 4 -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PixelFormat.Mono1)]
    [InlineData(PixelFormat.Gray8)]
    public void Tiff_Group4_Pages_Keep_A_Gray_Profile_With_Ascending_Tags(PixelFormat format)
    {
        byte[] profile = GrayGamma(2.2);
        RasterImage source = Pattern(16, 8, format).WithIccProfile(profile);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), source);

        RasterImage decoded = DecodeSingle(new TiffCodec(), tiff);
        Assert.Equal(PixelFormat.Mono1, decoded.Format);
        Assert.Equal(profile, decoded.IccProfile.ToArray());

        List<ushort> tags = IfdTags(tiff);
        Assert.Contains((ushort)34675, tags);
        Assert.Equal(tags.Order().ToList(), tags);
        Assert.Equal(tags.Count, tags.Distinct().Count());
    }

    [Fact]
    public void Tiff_Group4_Does_Not_Write_An_Rgb_Profile()
    {
        RasterImage source = Pattern(16, 8, PixelFormat.Rgb24).WithIccProfile(Srgb());
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), source);
        Assert.DoesNotContain((ushort)34675, IfdTags(tiff));
        Assert.False(DecodeSingle(new TiffCodec(), tiff).HasIccProfile);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static readonly byte[] GrayLevels = [0, 32, 64, 96, 128, 160, 192, 255];

    private static void AssertGrayConverted(RasterImage image, double gamma)
    {
        for (int x = 0; x < GrayLevels.Length; x++)
        {
            RgbaColor pixel = image.GetPixel(x, 0);
            byte expected = ReferenceGray(v => Math.Pow(v, gamma), GrayLevels[x]);
            Assert.InRange(pixel.R, expected - 1, expected + 1);
            Assert.Equal(pixel.R, pixel.G);
            Assert.Equal(pixel.R, pixel.B);
        }
    }

    private static void AssertGrayUnchanged(RasterImage image)
    {
        for (int x = 0; x < GrayLevels.Length; x++)
        {
            RgbaColor pixel = image.GetPixel(x, 0);
            Assert.Equal(GrayLevels[x], pixel.R);
            Assert.Equal(GrayLevels[x], pixel.G);
            Assert.Equal(GrayLevels[x], pixel.B);
        }
    }

    /// <summary>An 8×1 gray PNG with alpha (color type 4) or a tRNS key (color type 0), carrying an iCCP profile.</summary>
    private static byte[] GrayTransparentPng(string kind, byte[] profile)
    {
        byte[] png = kind == "gray-alpha"
            ? PngTestWriter.Write(GrayLevels.Length, 1, colorType: 4, bitDepth: 8, (x, _) => [GrayLevels[x], 200])
            : PngTestWriter.Write(GrayLevels.Length, 1, colorType: 0, bitDepth: 8, (x, _) => [GrayLevels[x]], transparency: [0, 1]);
        return InsertChunk(png, "IHDR", "iCCP", IccpBody("ICC Profile"u8, Zlib(profile)));
    }

    private static byte[] RgbPng(byte[] iccpBody) =>
        InsertChunk(PngTestWriter.Write(4, 2, colorType: 2, bitDepth: 8, (x, y) => [x * 60, y * 90, 30]), "IHDR", "iCCP", iccpBody);

    private static byte[] IccpBody(ReadOnlySpan<byte> keyword, byte[] zlib) => [.. keyword, 0, 0, .. zlib];

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>Inserts a chunk right after the last chunk of type <paramref name="after"/>.</summary>
    private static byte[] InsertChunk(byte[] png, string after, string type, byte[] body)
    {
        (string _, int offset, int length) = IccProfileTests.PngChunks(png).Last(c => c.Type == after);
        int at = offset + length + 4;
        byte[] chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        body.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + body.Length), ReferenceCrc32(chunk.AsSpan(4, 4 + body.Length)));
        return [.. png.AsSpan(0, at), .. chunk, .. png.AsSpan(at)];
    }

    private static byte[] Corrupt(byte[] profile, string kind)
    {
        byte[] data = (byte[])profile.Clone();
        Span<byte> firstTag = data.AsSpan(132, 12);
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(firstTag[4..]);
        switch (kind)
        {
            case "misaligned-tag":
                BinaryPrimitives.WriteUInt32BigEndian(firstTag[4..], offset + 2);
                BinaryPrimitives.WriteUInt32BigEndian(firstTag[8..], 4);
                break;
            case "tag-inside-table":
                BinaryPrimitives.WriteUInt32BigEndian(firstTag[4..], 132);
                BinaryPrimitives.WriteUInt32BigEndian(firstTag[8..], 4);
                break;
            case "tag-past-declared-size":
                BinaryPrimitives.WriteUInt32BigEndian(firstTag[8..], (uint)data.Length);
                break;
            case "declared-size-too-small":
                BinaryPrimitives.WriteUInt32BigEndian(data, 131);
                break;
            case "no-acsp":
                data[37] = (byte)'x';
                break;
            default:
                data = data[..100];
                break;
        }

        return data;
    }

    private sealed record TiffPage(int Width, int Height, int Samples, int Photometric, bool Alpha, byte[] Pixels, int ProfileIndex);

    private static TiffPage GrayPage(int profileIndex) => new(GrayLevels.Length, 1, 1, 1, false, GrayLevels, profileIndex);

    private static TiffPage GrayAlphaPage(int profileIndex) =>
        new(GrayLevels.Length, 1, 2, 1, true, [.. GrayLevels.SelectMany(g => new byte[] { g, 200 })], profileIndex);

    /// <summary>
    /// A little-endian, uncompressed 8-bit TIFF: the profiles are written once at the start, and each page's
    /// InterColorProfile tag (UNDEFINED) points at the profile it names, so several pages can share one payload.
    /// </summary>
    private static byte[] Tiff(IReadOnlyList<byte[]> profiles, IReadOnlyList<TiffPage> pages)
    {
        using var stream = new MemoryStream();
        var w = new BinaryWriter(stream);
        w.Write("II"u8);
        w.Write((ushort)42);
        w.Write(0u);

        var profileOffsets = new List<uint>();
        foreach (byte[] profile in profiles)
        {
            Align(w);
            profileOffsets.Add((uint)stream.Position);
            w.Write(profile);
        }

        long nextPointer = 4;
        foreach (TiffPage page in pages)
        {
            Align(w);
            uint stripOffset = (uint)stream.Position;
            w.Write(page.Pixels);

            var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>
            {
                (256, 4, 1, (uint)page.Width),
                (257, 4, 1, (uint)page.Height),
                (258, 3, (uint)page.Samples, page.Samples == 1 ? 8u : 8u | (8u << 16)),
                (259, 3, 1, 1),
                (262, 3, 1, (uint)page.Photometric),
                (273, 4, 1, stripOffset),
                (277, 3, 1, (uint)page.Samples),
                (278, 4, 1, (uint)page.Height),
                (279, 4, 1, (uint)page.Pixels.Length),
                (34675, 7, (uint)profiles[page.ProfileIndex].Length, profileOffsets[page.ProfileIndex]),
            };
            if (page.Alpha)
            {
                entries.Add((338, 3, 1, 2));
            }

            entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
            Align(w);
            uint ifd = (uint)stream.Position;
            stream.Position = nextPointer;
            w.Write(ifd);
            stream.Position = ifd;
            w.Write((ushort)entries.Count);
            foreach ((ushort tag, ushort type, uint count, uint value) in entries)
            {
                w.Write(tag);
                w.Write(type);
                w.Write(count);
                w.Write(value);
            }

            nextPointer = stream.Position;
            w.Write(0u);
        }

        w.Flush();
        return stream.ToArray();
    }

    private static void Align(BinaryWriter w)
    {
        while (w.BaseStream.Position % 4 != 0)
        {
            w.Write((byte)0);
        }
    }

    /// <summary>The tags of the first IFD of a little-endian TIFF, in file order.</summary>
    private static List<ushort> IfdTags(byte[] tiff)
    {
        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(ifd));
        return [.. Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(ifd + 2 + (i * 12))))];
    }
}
