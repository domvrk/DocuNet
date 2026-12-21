using System.Buffers.Binary;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Webp;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The WebP codec: lossless round trips, hand-built VP8L and ALPH streams, lossy and lossless reference files written by
/// libwebp (through Pillow) and compared with libwebp's own decodes (the <c>.png</c> next to each file), the extended
/// format's metadata, animations, identification, limits and malformed input.
/// </summary>
public sealed class WebpCodecTests
{
    private static readonly WebpCodec Codec = new();

    private static readonly byte[] Xmp = Encoding.UTF8.GetBytes(
        "<?xpacket begin='\uFEFF' id='W5M0MpCehiHzreSzNTczkc9d'?><x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF/></x:xmpmeta><?xpacket end='w'?>");

    // ---------------------------------------------------------------------------------------------------------
    // Lossless round trips

    [Theory]
    [InlineData(PixelFormat.Rgba32, PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgra32, PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Rgba64, PixelFormat.Rgba32)]
    [InlineData(PixelFormat.GrayAlpha16, PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Rgb24, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Bgr24, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgb48, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray16, PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Mono1, PixelFormat.Rgb24)]
    public void Every_Pixel_Format_Round_Trips_Losslessly(PixelFormat format, PixelFormat decodedFormat)
    {
        foreach ((int width, int height) in new[] { (1, 1), (37, 21), (130, 3) })
        {
            RasterImage source = Pattern(width, height, format);
            byte[] encoded = Encode(Codec, source);
            Assert.Equal(DocumentFormat.WebP, new CodecRegistry().RegisterDefaultImageCodecs().DetectFormat(encoded));

            RasterImage decoded = DecodeSingle(Codec, encoded);
            Assert.Equal(width == 1 && format.HasAlpha() ? PixelFormat.Rgb24 : decodedFormat, decoded.Format); // a 1x1 Pattern is opaque
            AssertSamePixels(source, decoded);
        }
    }

    [Fact]
    public void Opaque_Alpha_Formats_Decode_Without_Alpha()
    {
        RasterImage opaque = Smooth(20, 10, PixelFormat.Rgba32);
        RasterImage decoded = DecodeSingle(Codec, Encode(Codec, opaque));
        Assert.Equal(PixelFormat.Rgb24, decoded.Format);
        AssertSamePixels(opaque, decoded);
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Rgb24)]
    public void Large_Photographic_And_Few_Color_Images_Round_Trip(PixelFormat format)
    {
        // Smooth content exercises the predictor + subtract-green path and long LZ77 runs; few colors the palette path.
        RasterImage photo = Smooth(300, 200, format);
        AssertSamePixels(photo, DecodeSingle(Codec, Encode(Codec, photo)));

        var flat = new RasterImage(257, 64, format);
        for (int y = 0; y < flat.Height; y++)
        {
            for (int x = 0; x < flat.Width; x++)
            {
                int c = ((x / 16) + (y / 8)) % 3;
                flat.SetPixel(x, y, new RgbaColor((byte)(c * 100), (byte)(255 - (c * 60)), 40, (byte)(format == PixelFormat.Rgba32 ? 120 + c : 255)));
            }
        }

        byte[] encoded = Encode(Codec, flat);
        AssertSamePixels(flat, DecodeSingle(Codec, encoded));
        Assert.True(encoded.Length < 600, $"a three-color image took {encoded.Length} bytes");
    }

    [Fact]
    public void Encoder_Output_Is_A_Simple_Vp8L_File_Without_Metadata()
    {
        byte[] encoded = Encode(Codec, Pattern(9, 4, PixelFormat.Rgb24));
        Assert.Equal("RIFF"u8.ToArray(), encoded[..4]);
        Assert.Equal(encoded.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(4)));
        Assert.Equal("WEBPVP8L"u8.ToArray(), encoded[8..16]);
        Assert.Equal(0x2F, encoded[20]);
        Assert.Equal(0, encoded.Length % 2);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Hand-built VP8L streams

    private const uint ColorA = 0xFF102030;
    private const uint ColorB = 0x80405060;
    private const int CacheBits = 11;

    /// <summary>
    /// A 4x2 image coded with literals, color cache hits, a backward reference through the 2D distance map (one row up)
    /// and one through a linear distance, optionally behind a subtract-green transform.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decodes_Literals_Color_Cache_Hits_And_Backward_References(bool subtractGreen)
    {
        byte[] webp = HandBuiltVp8L(subtractGreen, duplicateTransform: false);
        RasterImage decoded = DecodeSingle(Codec, webp);

        Assert.Equal((4, 2, PixelFormat.Rgba32), (decoded.Width, decoded.Height, decoded.Format));
        RgbaColor a = Color(ColorA, subtractGreen), b = Color(ColorB, subtractGreen);
        for (int y = 0; y < 2; y++)
        {
            Assert.Equal(new[] { a, b, a, b }, Enumerable.Range(0, 4).Select(x => decoded.GetPixel(x, y)));
        }

        Assert.Equal(PixelFormat.Rgba32, IdentifySync(Codec, webp).PixelFormat);
    }

    [Fact]
    public void A_Transform_Used_Twice_Is_Rejected()
    {
        Assert.Throws<ImageCodecException>(() => Decode(Codec, HandBuiltVp8L(subtractGreen: true, duplicateTransform: true)));
    }

    [Fact]
    public void Plane_Codes_Map_To_Distances_As_Specified()
    {
        // RFC 9649 section 5.2.2: the first entries of the distance map and the linear codes past 120.
        Assert.Equal(10, Vp8LDecoder.PlaneCodeToDistance(10, 1)); // (0, 1)
        Assert.Equal(1, Vp8LDecoder.PlaneCodeToDistance(10, 2)); // (1, 0)
        Assert.Equal(11, Vp8LDecoder.PlaneCodeToDistance(10, 3)); // (1, 1)
        Assert.Equal(9, Vp8LDecoder.PlaneCodeToDistance(10, 4)); // (-1, 1)
        Assert.Equal(1, Vp8LDecoder.PlaneCodeToDistance(1, 4)); // clamped to at least 1
        Assert.Equal(5, Vp8LDecoder.PlaneCodeToDistance(10, 125));
    }

    private static RgbaColor Color(uint argb, bool subtractGreen)
    {
        byte g = (byte)(argb >> 8);
        byte r = (byte)(argb >> 16), b = (byte)argb;
        return subtractGreen
            ? new RgbaColor((byte)(r + g), g, (byte)(b + g), (byte)(argb >> 24))
            : new RgbaColor(r, g, b, (byte)(argb >> 24));
    }

    private static byte[] HandBuiltVp8L(bool subtractGreen, bool duplicateTransform)
    {
        int cacheA = CacheIndex(ColorA), cacheB = CacheIndex(ColorB);
        Assert.NotEqual(cacheA, cacheB);

        var w = new Vp8LBitWriter(64);
        w.WriteBits(0x2F, 8);
        w.WriteBits(4 - 1, 14);
        w.WriteBits(2 - 1, 14);
        w.WriteBits(1, 1); // alpha hint
        w.WriteBits(0, 3); // version
        if (subtractGreen)
        {
            w.WriteBits(1, 1);
            w.WriteBits(2, 2); // SUBTRACT_GREEN
            if (duplicateTransform)
            {
                w.WriteBits(1, 1);
                w.WriteBits(2, 2);
            }
        }

        w.WriteBits(0, 1); // no (more) transforms
        w.WriteBits(1, 1); // color cache
        w.WriteBits(CacheBits, 4);
        w.WriteBits(0, 1); // a single prefix code group

        // Green: two green literals, length prefixes 1 (length 2) and 3 (length 4), two cache indexes.
        int greenSize = 256 + 24 + (1 << CacheBits);
        int[] greenSymbols = [(int)((ColorA >> 8) & 0xFF), (int)((ColorB >> 8) & 0xFF), 257, 259, 280 + cacheA, 280 + cacheB];
        int[] greenLengths = new int[greenSize];
        int[] lengths = [2, 2, 3, 3, 3, 3];
        for (int i = 0; i < greenSymbols.Length; i++)
        {
            greenLengths[greenSymbols[i]] = lengths[i];
        }

        WriteNormalCode(w, greenLengths);
        int[] greenCodes = CanonicalCodes(greenLengths);

        (int Low, int High) red = WriteSimpleCode(w, (int)((ColorA >> 16) & 0xFF), (int)((ColorB >> 16) & 0xFF));
        (int Low, int High) blue = WriteSimpleCode(w, (int)(ColorA & 0xFF), (int)(ColorB & 0xFF));
        (int Low, int High) alpha = WriteSimpleCode(w, (int)(ColorA >> 24), (int)(ColorB >> 24));
        (int Low, int High) distance = WriteSimpleCode(w, 0, 13);

        void Green(int symbol) => w.WriteBits((uint)Vp8LHuffman.Reverse(greenCodes[symbol], greenLengths[symbol]), greenLengths[symbol]);
        void Bit((int Low, int High) code, int symbol) => w.WriteBits(symbol == code.Low ? 0u : 1u, 1);
        void Literal(uint argb)
        {
            Green((int)((argb >> 8) & 0xFF));
            Bit(red, (int)((argb >> 16) & 0xFF));
            Bit(blue, (int)(argb & 0xFF));
            Bit(alpha, (int)(argb >> 24));
        }

        Literal(ColorA);
        Literal(ColorB);
        Green(280 + cacheA);
        Green(280 + cacheB);
        Green(259); // length 4
        Bit(distance, 0); // plane code 1: one row up
        Green(257); // length 2
        Bit(distance, 13); // prefix 13: 5 extra bits, value 96 + 25 + 1 = 122, a linear distance of 2
        w.WriteBits(25, 5);
        return Riff("VP8L", w.ToArray());
    }

    private static int CacheIndex(uint argb) => (int)((0x1E35A7BDu * argb) >> (32 - CacheBits));

    /// <summary>A two-symbol simple code; returns the symbols with codes 0 and 1.</summary>
    private static (int Low, int High) WriteSimpleCode(Vp8LBitWriter w, int first, int second)
    {
        w.WriteBits(1, 1); // simple
        w.WriteBits(1, 1); // two symbols
        if (first < 2)
        {
            w.WriteBits(0, 1);
            w.WriteBits((uint)first, 1);
        }
        else
        {
            w.WriteBits(1, 1);
            w.WriteBits((uint)first, 8);
        }

        w.WriteBits((uint)second, 8);
        return (Math.Min(first, second), Math.Max(first, second));
    }

    /// <summary>A normal code whose code lengths are each coded literally (no repeat codes).</summary>
    private static void WriteNormalCode(Vp8LBitWriter w, int[] codeLengths)
    {
        int[] order = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        int[] values = [.. codeLengths.Distinct().Order()];
        int[] metaLengths = new int[19];
        int[][] shapes = [[1], [1, 1], [1, 2, 2], [2, 2, 2, 2]];
        for (int i = 0; i < values.Length; i++)
        {
            metaLengths[values[i]] = shapes[values.Length - 1][i];
        }

        int count = Math.Max(4, Array.FindLastIndex(order, s => metaLengths[s] != 0) + 1);
        w.WriteBits(0, 1); // normal
        w.WriteBits((uint)(count - 4), 4);
        for (int i = 0; i < count; i++)
        {
            w.WriteBits((uint)metaLengths[order[i]], 3);
        }

        w.WriteBits(0, 1); // every symbol has a code length
        int[] metaCodes = CanonicalCodes(metaLengths);
        int nonZero = metaLengths.Count(l => l != 0);
        foreach (int length in codeLengths)
        {
            if (nonZero > 1)
            {
                w.WriteBits((uint)Vp8LHuffman.Reverse(metaCodes[length], metaLengths[length]), metaLengths[length]);
            }
        }
    }

    private static int[] CanonicalCodes(int[] lengths)
    {
        int[] codes = new int[lengths.Length];
        int code = 0;
        for (int length = 1; length <= 15; length++)
        {
            for (int symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] == length)
                {
                    codes[symbol] = code++;
                }
            }

            code <<= 1;
        }

        return codes;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Reference files (written by libwebp; the .png next to each is libwebp's own decode)

    [Theory]
    [InlineData("lossless-rgba", PixelFormat.Rgba32)]
    [InlineData("lossless-rgb", PixelFormat.Rgb24)]
    [InlineData("lossless-palette", PixelFormat.Rgb24)]
    [InlineData("lossy", PixelFormat.Rgb24)]
    [InlineData("lossy-large", PixelFormat.Rgb24)]
    [InlineData("lossy-q100", PixelFormat.Rgb24)]
    [InlineData("lossy-1x1", PixelFormat.Rgb24)]
    [InlineData("lossy-alpha", PixelFormat.Rgba32)]
    [InlineData("lossy-exif-xmp", PixelFormat.Rgb24)]
    public async Task Reference_Files_Decode_Exactly_As_Libwebp_Does(string name, PixelFormat format)
    {
        byte[] webp = ReadTestFile(name + ".webp");
        RasterImage expected = Reference(name);

        RasterImage decoded = DecodeSingle(Codec, webp);
        using Document asyncDocument = await Codec.DecodeAsync(new MemoryStream(webp, writable: false));

        Assert.Equal(format, decoded.Format);
        AssertSamePixels(expected, decoded);
        AssertSamePixels(decoded, asyncDocument[0].RenderToRaster());

        DocumentInfo info = IdentifySync(Codec, webp);
        Assert.Equal(info, await Codec.IdentifyAsync(new MemoryStream(webp, writable: false)));
        Assert.Equal((DocumentFormat.WebP, decoded.Width, decoded.Height, 1, format), (info.Format, info.Width, info.Height, info.PageCount, info.PixelFormat));
    }

    [Fact]
    public void Lossy_Files_Are_Re_Encoded_Losslessly()
    {
        RasterImage lossy = DecodeSingle(Codec, ReadTestFile("lossy-alpha.webp"));
        AssertSamePixels(lossy, DecodeSingle(Codec, Encode(Codec, lossy)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Raw_Alpha_Is_Unfiltered_With_Every_Filter(int filter)
    {
        RasterImage color = Reference("lossy");
        int width = color.Width, height = color.Height;
        byte Alpha(int x, int y) => (byte)((x * 13) + (y * 7) + (x * y % 5 == 0 ? 90 : 0));
        byte[] filtered = FilterAlpha(width, height, Alpha, filter);

        byte[] webp = Vp8WithAlpha(ReadTestFile("lossy.webp"), width, height, [(byte)(filter << 2), .. filtered]);
        RasterImage decoded = DecodeSingle(Codec, webp);

        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(color.GetPixel(x, y) with { A = Alpha(x, y) }, decoded.GetPixel(x, y));
            }
        }

        Assert.Equal(PixelFormat.Rgba32, IdentifySync(Codec, webp).PixelFormat);
    }

    [Fact]
    public void Malformed_Alpha_Chunks_Are_Rejected()
    {
        byte[] vp8 = ReadTestFile("lossy.webp");
        RasterImage color = Reference("lossy");
        int size = color.Width * color.Height;

        Assert.Throws<ImageCodecException>(() => Decode(Codec, Vp8WithAlpha(vp8, color.Width, color.Height, [0, .. new byte[size - 1]]))); // short
        Assert.Throws<ImageCodecException>(() => Decode(Codec, Vp8WithAlpha(vp8, color.Width, color.Height, [2, .. new byte[size]]))); // compression 2
        Assert.Throws<ImageCodecException>(() => Decode(Codec, Vp8WithAlpha(vp8, color.Width, color.Height, [1, 0, 1, 2, 3]))); // not VP8L data
    }

    [Fact]
    public async Task Animated_Reference_File_Decodes_Every_Frame_As_Libwebp_Does()
    {
        byte[] webp = ReadTestFile("animated.webp");
        using Document document = Decode(Codec, webp);
        using Document asyncDocument = await Codec.DecodeAsync(new MemoryStream(webp, writable: false));

        Assert.Equal(3, document.PageCount);
        Assert.Equal(1, document.Animation?.RepeatCount); // loop count 2: played twice
        Assert.Equal(
            [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300)],
            document.Pages.Select(p => p.FrameMetadata!.Delay));
        for (int i = 0; i < 3; i++)
        {
            RasterImage frame = document[i].RenderToRaster();
            Assert.Equal(PixelFormat.Rgba32, frame.Format);
            AssertSamePixels(Reference($"animated-{i}"), frame);
            AssertSamePixels(frame, asyncDocument[i].RenderToRaster());
        }

        DocumentInfo info = IdentifySync(Codec, webp);
        Assert.Equal((3, PixelFormat.Rgba32), (info.PageCount, info.PixelFormat));
        Assert.Equal(info, await Codec.IdentifyAsync(new MemoryStream(webp)));

        using Document last = Decode(Codec, webp, new DecodeOptions { StartPage = 2 });
        AssertSamePixels(Reference("animated-2"), Assert.Single(last.Pages).RenderToRaster());
        using Document first = Decode(Codec, webp, new DecodeOptions { PageCount = 1 });
        Assert.Single(first.Pages);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Extended format: metadata and animations

    [Fact]
    public void Identify_Reads_The_Exif_Orientation_Of_A_Libwebp_File()
    {
        byte[] webp = ReadTestFile("lossy-exif-xmp.webp");
        DocumentInfo info = IdentifySync(Codec, webp);
        Assert.Equal(ExifOrientation.RightTop, info.Orientation);

        RasterImage decoded = DecodeSingle(Codec, webp);
        Assert.Equal(ExifOrientation.RightTop, decoded.Orientation);
        Assert.True(decoded.TryGetExifProfile(out ExifProfile? exif));
        Assert.True(exif!.TryGetString(ExifTag.Make, out string? make) && make == "DocuNet");
        Assert.Contains("xmpmeta", Encoding.UTF8.GetString(decoded.XmpProfile), StringComparison.Ordinal);

        Assert.Null(Codec.Identify(new MemoryStream(ReadTestFile("lossy.webp"))).Orientation);
    }

    [Fact]
    public async Task Icc_Exif_And_Xmp_Round_Trip()
    {
        byte[] icc = IccTestProfiles.Srgb();
        ExifProfile exif = new ExifProfile(bigEndian: true)
            .SetString(ExifTag.Make, "DocuNet")
            .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.LeftBottom)
            .SetGpsCoordinates(-33.8568, 151.2153);
        RasterImage source = Pattern(24, 16, PixelFormat.Rgba32).WithIccProfile(icc).WithExifProfile(exif).WithXmpProfile(Xmp);

        byte[] encoded = Encode(Codec, source);
        Assert.Equal("VP8X"u8.ToArray(), encoded[12..16]);
        Assert.Equal(0x20 | 0x10 | 0x08 | 0x04, encoded[20]); // ICC, alpha, EXIF, XMP

        RasterImage decoded = DecodeSingle(Codec, encoded);
        using Document asyncDocument = await Codec.DecodeAsync(new MemoryStream(encoded, writable: false));
        foreach (RasterImage image in new[] { decoded, asyncDocument[0].RenderToRaster() })
        {
            AssertSamePixels(source, image);
            Assert.Equal(icc, image.IccProfile.ToArray());
            Assert.Equal(exif.ToByteArray(), image.ExifProfile.ToArray());
            Assert.Equal(Xmp, image.XmpProfile.ToArray());
            Assert.Equal(ExifOrientation.LeftBottom, image.Orientation);
            Assert.True(image.TryGetExifProfile(out ExifProfile? parsed) && parsed!.TryGetGpsCoordinates(out double lat, out _) && Math.Abs(lat + 33.8568) < 1e-6);
        }

        DocumentInfo info = IdentifySync(Codec, encoded);
        Assert.Equal(info, await Codec.IdentifyAsync(new MemoryStream(encoded)));
        Assert.Equal((24, 16, ExifOrientation.LeftBottom, PixelFormat.Rgba32), (info.Width, info.Height, info.Orientation, info.PixelFormat));

        // Each kind alone.
        Assert.Equal(icc, DecodeSingle(Codec, Encode(Codec, Smooth(5, 5, PixelFormat.Rgb24).WithIccProfile(icc))).IccProfile.ToArray());
        Assert.Equal(Xmp, DecodeSingle(Codec, Encode(Codec, Smooth(5, 5, PixelFormat.Rgb24).WithXmpProfile(Xmp))).XmpProfile.ToArray());
        RasterImage stripped = DecodeSingle(Codec, Encode(Codec, decoded.Strip()));
        Assert.False(stripped.HasIccProfile || stripped.HasExifProfile || stripped.HasXmpProfile);
    }

    [Fact]
    public void Oversized_Metadata_Is_Ignored_Within_The_Limits()
    {
        RasterImage source = Smooth(8, 8, PixelFormat.Rgb24)
            .WithIccProfile(IccTestProfiles.Srgb())
            .WithExifProfile(ExifMetadata.Create(ExifOrientation.RightTop))
            .WithXmpProfile(Xmp);
        byte[] encoded = Encode(Codec, source);
        var limited = new WebpCodec(new ImageDecodeLimits { MaxExifProfileBytes = 0, MaxXmpProfileBytes = 16, MaxIccProfileBytes = 16 });

        RasterImage decoded = DecodeSingle(limited, encoded);
        Assert.False(decoded.HasIccProfile || decoded.HasExifProfile || decoded.HasXmpProfile);
        Assert.Null(limited.Identify(new MemoryStream(encoded)).Orientation);
        Assert.Equal(ExifOrientation.RightTop, IdentifySync(Codec, encoded).Orientation);
    }

    [Fact]
    public async Task Animations_Round_Trip_With_Their_Metadata()
    {
        AnimationFrameMetadata[] metadata =
        [
            new() { Delay = TimeSpan.FromMilliseconds(120), DisposalMethod = FrameDisposalMethod.None },
            new() { Delay = TimeSpan.FromMilliseconds(80), DisposalMethod = FrameDisposalMethod.RestoreToBackground },
            new() { Delay = TimeSpan.Zero, DisposalMethod = FrameDisposalMethod.None },
        ];
        RasterImage[] frames = [Pattern(20, 12, PixelFormat.Rgba32), Smooth(20, 12, PixelFormat.Rgb24), Pattern(20, 12, PixelFormat.Gray8)];
        using var document = new Document(
            frames.Select((image, i) => DocumentPage.FromRaster(image, metadata[i])), DocumentFormat.Unknown, backingResource: null, new AnimationMetadata { RepeatCount = 4 });

        byte[] encoded = Encode(Codec, document);
        using var asyncOutput = new MemoryStream();
        await Codec.EncodeAsync(document, asyncOutput);
        Assert.Equal(encoded, asyncOutput.ToArray());

        using Document decoded = Decode(Codec, encoded);
        Assert.Equal(DocumentFormat.WebP, decoded.SourceFormat);
        Assert.Equal(4, decoded.Animation?.RepeatCount);
        Assert.Equal(metadata, decoded.Pages.Select(p => p.FrameMetadata));
        for (int i = 0; i < frames.Length; i++)
        {
            AssertSamePixels(frames[i], decoded[i].RenderToRaster());
        }

        DocumentInfo info = IdentifySync(Codec, encoded);
        Assert.Equal((3, 20, 12, PixelFormat.Rgba32), (info.PageCount, info.Width, info.Height, info.PixelFormat));

        // A decoded animation re-encodes to the same frames and loop count.
        using Document again = Decode(Codec, Encode(Codec, decoded));
        Assert.Equal(4, again.Animation?.RepeatCount);
        Assert.Equal(metadata, again.Pages.Select(p => p.FrameMetadata));

        // Plays forever without animation metadata, once when decoded from a file that played once.
        using var forever = new Document(frames.Select(f => DocumentPage.FromRaster(f)));
        Assert.Equal(0, Decode(Codec, Encode(Codec, forever)).Animation?.RepeatCount);
        using var once = new Document(frames.Select(f => DocumentPage.FromRaster(f)), DocumentFormat.WebP, backingResource: null, animation: null);
        Assert.Null(Decode(Codec, Encode(Codec, once)).Animation);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Limits and malformed input

    [Fact]
    public void Limits_Are_Enforced()
    {
        byte[] still = Encode(Codec, Pattern(10, 8, PixelFormat.Rgba32));
        byte[] animation = ReadTestFile("animated.webp");
        RasterImage frame = Reference("animated-0");
        int frameBytes = frame.Width * frame.Height * 4;

        void Rejected(byte[] data, ImageDecodeLimits limits, bool byIdentify = false)
        {
            var codec = new WebpCodec(limits);
            Assert.True(Assert.Throws<ImageCodecException>(() => Decode(codec, data)).IsLimitExceeded, $"{limits}");
            if (byIdentify)
            {
                Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(new MemoryStream(data))).IsLimitExceeded, $"identify {limits}");
            }
        }

        Rejected(still, new() { MaxWidth = 9 }, byIdentify: true);
        Rejected(still, new() { MaxHeight = 7 }, byIdentify: true);
        Rejected(still, new() { MaxPixelBufferBytes = (10 * 8 * 4) - 1 });
        Rejected(still, new() { MaxInputBytes = still.Length - 1 });
        Rejected(animation, new() { MaxPages = 2 }, byIdentify: true);
        Rejected(animation, new() { MaxTotalPixelBytes = (3 * frameBytes) - 1 });
        Rejected(ReadTestFile("lossy-large.webp"), new() { MaxWidth = 300 }, byIdentify: true);

        Assert.Equal(3, Decode(new WebpCodec(new() { MaxPages = 3, MaxTotalPixelBytes = 3 * frameBytes }), animation).PageCount);
        Assert.Single(Decode(new WebpCodec(new() { MaxTotalPixelBytes = frameBytes }), animation, new DecodeOptions { StartPage = 2 }).Pages);
    }

    [Fact]
    public void A_Tiny_File_Cannot_Claim_A_Huge_Image()
    {
        // 16384x16384 (1 GiB of pixels) or 16383x16383 in a few bytes: rejected on the size before any pixel buffer is allocated.
        var header = new Vp8LBitWriter(16);
        header.WriteBits(0x2F, 8);
        header.WriteBits(16383, 14);
        header.WriteBits(16383, 14);
        header.WriteBits(0, 4);
        header.WriteBits(0, 32);
        byte[] lossless = Riff("VP8L", header.ToArray());
        byte[] lossy = Riff("VP8 ", [0x50, 0x00, 0x00, 0x9D, 0x01, 0x2A, 0xFF, 0x3F, 0xFF, 0x3F, 0, 0, 0, 0, 0, 0]);

        foreach ((byte[] data, int size) in new[] { (lossless, 16384), (lossy, 16383) }) // VP8 stores the size itself, in 14 bits
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(Assert.Throws<ImageCodecException>(() => Decode(Codec, data)).IsLimitExceeded);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
            DocumentInfo info = IdentifySync(Codec, data);
            Assert.Equal((size, size), (info.Width, info.Height));
        }
    }

    [Theory]
    [InlineData("lossless-rgba")]
    [InlineData("lossy")]
    [InlineData("lossy-alpha")]
    [InlineData("animated")]
    public void Truncated_Files_Are_Rejected(string name)
    {
        byte[] webp = ReadTestFile(name + ".webp");
        foreach (int cut in new[] { 0, 4, 11, 12, 19, 25, 40, webp.Length / 2, webp.Length - 1 })
        {
            Assert.Throws<ImageCodecException>(() => Decode(Codec, webp[..cut]));
        }
    }

    [Theory]
    [InlineData("lossless-rgba")]
    [InlineData("lossy")]
    public void Truncated_Bitstreams_Are_Rejected(string name)
    {
        // A consistent container around a bitstream cut short: the bit readers must notice they ran out.
        byte[] webp = ReadTestFile(name + ".webp");
        string fourCC = Encoding.ASCII.GetString(webp, 12, 4);
        byte[] bitstream = webp[20..];
        foreach (int length in new[] { 10, 30, bitstream.Length / 3, bitstream.Length / 2 })
        {
            Assert.Throws<ImageCodecException>(() => Decode(Codec, Riff(fourCC, bitstream[..length])));
        }
    }

    [Fact]
    public void Malformed_Headers_Are_Rejected()
    {
        byte[] lossless = Encode(Codec, Pattern(6, 6, PixelFormat.Rgb24));
        byte[] lossy = ReadTestFile("lossy.webp");

        byte[] badSignature = (byte[])lossless.Clone();
        badSignature[20] = 0x2E;
        byte[] badVersion = (byte[])lossless.Clone();
        badVersion[24] |= 0x20;
        byte[] badStartCode = (byte[])lossy.Clone();
        badStartCode[23] = 0x00;
        byte[] interFrame = (byte[])lossy.Clone();
        interFrame[20] |= 1;
        byte[] badRiffSize = (byte[])lossless.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badRiffSize.AsSpan(4), 2);

        foreach (byte[] data in new[] { badSignature, badVersion, badStartCode, interFrame, badRiffSize, Riff("ALPH", [0]), Riff("VP8X", new byte[10]) })
        {
            Assert.Throws<ImageCodecException>(() => Decode(Codec, data));
        }

        Assert.False(Codec.CanDecode("RIFF\0\0\0\0WEBQ"u8));
        Assert.True(Codec.CanDecode(lossless));
    }

    [Fact]
    public async Task Decoding_And_Encoding_Observe_Cancellation()
    {
        byte[] webp = ReadTestFile("lossy-large.webp");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using Document document = await Codec.DecodeAsync(new MemoryStream(webp), cancellationToken: cts.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Codec.EncodeAsync(Document.FromRaster(Smooth(64, 64, PixelFormat.Rgb24)), new MemoryStream(), cancellationToken: cts.Token).AsTask());
    }

    [Fact]
    public async Task Sync_And_Async_Encoding_Are_Byte_Identical()
    {
        RasterImage image = Pattern(33, 17, PixelFormat.Rgba32).WithXmpProfile(Xmp);
        using var output = new MemoryStream();
        await Codec.EncodeAsync(Document.FromRaster(image), output);
        Assert.Equal(Encode(Codec, image), output.ToArray());
    }

    // ---------------------------------------------------------------------------------------------------------
    // Helpers

    // ---------------------------------------------------------------------------------------------------------
    // Review regressions

    [Theory]
    [InlineData(1, 1, 0, 0, 2, 1)] // wider than the canvas
    [InlineData(1, 1, 0, 0, 1, 2)] // taller than the canvas
    [InlineData(2, 2, 2, 0, 1, 1)] // right edge past the canvas
    [InlineData(2, 2, 0, 2, 1, 1)] // bottom edge past the canvas
    public void Animation_Frames_Outside_The_Canvas_Are_Rejected(int canvasWidth, int canvasHeight, int x, int y, int width, int height)
    {
        byte[] data = Animation(canvasWidth, canvasHeight, Anmf(x, y, width, height, blend: false, ("VP8L", Vp8LBitstream(Pattern(width, height, PixelFormat.Rgb24)))));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<ImageCodecException>(() => Decode(Codec, data));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);
        Assert.Throws<ImageCodecException>(() => IdentifySync(Codec, data));

        // The same frame inside a large enough canvas decodes.
        byte[] fits = Animation(x + width, y + height, Anmf(x, y, width, height, blend: false, ("VP8L", Vp8LBitstream(Pattern(width, height, PixelFormat.Rgb24)))));
        Assert.Single(Decode(Codec, fits).Pages);
    }

    [Fact]
    public void Prefix_Code_Groups_Are_Checked_Against_The_Buffer_Limit_Before_Allocation()
    {
        byte[] data = Convert.FromHexString("5249464618000000574542505650384C0B0000002F0000000084FEF73F220000");
        var codec = new WebpCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 64 });
        long before = GC.GetAllocatedBytesForCurrentThread();
        ImageCodecException error = Assert.Throws<ImageCodecException>(() => Decode(codec, data));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);
        Assert.True(error.IsLimitExceeded);
        Assert.True(error.IsPixelLimitExceeded);
        Assert.Contains("prefix code group", error.Message);

        // The prefix code pool itself never grows past its budget, and reports a pixel limit violation.
        var pool = new Vp8LHuffman(16);
        Assert.Equal(0, pool.Build([1]));
        int[] lengths = Enumerable.Range(0, 64).Select(i => i < 32 ? 5 : 0).ToArray(); // 32 entries: over the budget
        Assert.True(Assert.Throws<ImageCodecException>(() => pool.Build(lengths)).IsPixelLimitExceeded);
    }

    [Fact]
    public void Truncated_Or_Absent_Vp8_Partitions_Are_Rejected()
    {
        // A key frame header with an empty first partition and a one-byte token partition.
        Assert.Throws<ImageCodecException>(() => Decode(Codec, Riff("VP8 ", [0x10, 0x00, 0x00, 0x9D, 0x01, 0x2A, 0x01, 0x00, 0x01, 0x00, 0x00])));

        byte[] webp = ReadTestFile("lossy-1x1.webp");
        int size = BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(16));
        byte[] bitstream = webp[20..(20 + size)];
        Assert.Equal(Reference("lossy-1x1").GetPixel(0, 0) with { A = 255 }, DecodeSingle(Codec, Riff("VP8 ", bitstream)).GetPixel(0, 0));
        for (int removed = 4; removed <= 9; removed++)
        {
            Assert.Contains("truncated", Assert.Throws<ImageCodecException>(() => Decode(Codec, Riff("VP8 ", bitstream[..^removed]))).Message);
        }
    }

    [Fact]
    public void Vp8L_Alpha_Is_Kept_When_The_Alpha_Hint_Is_Not_Set()
    {
        RasterImage source = Pattern(5, 4, PixelFormat.Rgba32);
        byte[] encoded = Encode(Codec, source);
        Assert.Equal("VP8L"u8.ToArray(), encoded[12..16]);
        Assert.NotEqual(0, encoded[24] & 0x10);
        encoded[24] &= 0xEF; // alpha_is_used = 0, though the pixels use alpha

        RasterImage decoded = DecodeSingle(Codec, encoded);
        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        AssertSamePixels(source, decoded);

        // The wider buffer still respects the limits.
        var limited = new WebpCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 5 * 4 * 3 });
        Assert.True(Assert.Throws<ImageCodecException>(() => Decode(limited, encoded)).IsLimitExceeded);
    }

    [Fact]
    public void Blending_Onto_A_Transparent_Canvas_Keeps_The_Source_Pixel()
    {
        var pixel = new RasterImage(1, 1, PixelFormat.Rgba32);
        pixel.SetPixel(0, 0, new RgbaColor(200, 24, 32, 3));
        byte[] data = Animation(1, 1, Anmf(0, 0, 1, 1, blend: true, ("VP8L", Vp8LBitstream(pixel))));
        using Document decoded = Decode(Codec, data);
        Assert.Equal(new RgbaColor(200, 24, 32, 3), decoded[0].RenderToRaster().GetPixel(0, 0));
    }

    [Fact]
    public void Malformed_Animation_Structure_Is_Rejected()
    {
        byte[] bitstream = Vp8LBitstream(Pattern(1, 1, PixelFormat.Rgb24));
        byte[] frame = Anmf(0, 0, 1, 1, blend: false, ("VP8L", bitstream));
        Assert.Single(Decode(Codec, Animation(1, 1, frame)).Pages);

        byte[] noAnim = Animation(1, 1, withAnim: false, frame);
        Assert.Throws<ImageCodecException>(() => Decode(Codec, noAnim));
        Assert.Throws<ImageCodecException>(() => IdentifySync(Codec, noAnim));

        byte[] twoImages = Animation(1, 1, Anmf(0, 0, 1, 1, blend: false, ("VP8L", bitstream), ("VP8L", bitstream)));
        Assert.Throws<ImageCodecException>(() => Decode(Codec, twoImages));
        byte[] lossy = ReadTestFile("lossy-1x1.webp")[20..];
        byte[] mixed = Animation(1, 1, Anmf(0, 0, 1, 1, blend: false, ("VP8L", bitstream), ("VP8 ", lossy[..BinaryPrimitives.ReadInt32LittleEndian(ReadTestFile("lossy-1x1.webp").AsSpan(16))])));
        Assert.Throws<ImageCodecException>(() => Decode(Codec, mixed));
    }

    [Fact]
    public void Smaller_Animation_Pages_Do_Not_Show_Earlier_Frames()
    {
        var red = new RasterImage(2, 1, PixelFormat.Rgb24);
        red.SetPixel(0, 0, new RgbaColor(255, 0, 0, 255));
        red.SetPixel(1, 0, new RgbaColor(255, 0, 0, 255));
        var blue = new RasterImage(1, 1, PixelFormat.Rgb24);
        blue.SetPixel(0, 0, new RgbaColor(0, 0, 255, 255));
        using var document = new Document([DocumentPage.FromRaster(red), DocumentPage.FromRaster(blue)]);

        byte[] encoded = Encode(Codec, document);
        Assert.NotEqual(0, encoded[20] & 0x10); // the padded frame has alpha
        using Document decoded = Decode(Codec, encoded);
        RasterImage second = decoded[1].RenderToRaster();
        Assert.Equal((2, 1), (second.Width, second.Height));
        Assert.Equal(new RgbaColor(0, 0, 255, 255), second.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 0, 0, 0), second.GetPixel(1, 0));
        Assert.Equal(new RgbaColor(255, 0, 0, 255), decoded[0].RenderToRaster().GetPixel(1, 0));
    }

    [Fact]
    public void Opaque_Animations_Do_Not_Set_The_Alpha_Flag()
    {
        using var opaque = new Document([DocumentPage.FromRaster(Smooth(4, 3, PixelFormat.Rgb24)), DocumentPage.FromRaster(Pattern(4, 3, PixelFormat.Rgb24))]);
        byte[] encoded = Encode(Codec, opaque);
        Assert.Equal("VP8X"u8.ToArray(), encoded[12..16]);
        Assert.Equal(0x02, encoded[20]); // animation only

        using var translucent = new Document([DocumentPage.FromRaster(Smooth(4, 3, PixelFormat.Rgb24)), DocumentPage.FromRaster(Pattern(4, 3, PixelFormat.Rgba32))]);
        Assert.Equal(0x02 | 0x10, Encode(Codec, translucent)[20]);
    }

    [Fact]
    public void Decode_And_Identify_Agree_On_Riff_Padding_And_Truncation()
    {
        byte[] simple = Encode(Codec, Pattern(3, 3, PixelFormat.Rgb24));
        byte[] extended = Encode(Codec, Pattern(3, 3, PixelFormat.Rgb24).WithXmpProfile(Xmp));
        byte[] animation = ReadTestFile("animated.webp");
        foreach (byte[] valid in new[] { simple, extended, animation })
        {
            Decode(Codec, valid).Dispose();
            IdentifySync(Codec, valid);

            // The RIFF size claims more data than the file holds.
            byte[] longer = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(longer.AsSpan(4), valid.Length - 8 + 2);
            AssertBothReject(longer);
        }

        // An odd-sized last chunk without its pad byte, both in a simple and an extended file.
        byte[] bitstream = Vp8LBitstream(Pattern(3, 3, PixelFormat.Rgb24));
        byte[] odd = bitstream.Length % 2 == 1 ? bitstream : [.. bitstream, 0];
        byte[] vp8x = new byte[10];
        vp8x[0] = 0x04;
        vp8x[4] = 2;
        vp8x[7] = 2;
        foreach (byte[] padded in new[] { Riff("VP8L", odd), Riff(("VP8X", vp8x), ("VP8L", bitstream), ("XMP ", [1, 2, 3])) })
        {
            Decode(Codec, padded).Dispose();
            IdentifySync(Codec, padded);
            byte[] unpadded = padded[..^1];
            BinaryPrimitives.WriteInt32LittleEndian(unpadded.AsSpan(4), unpadded.Length - 8);
            AssertBothReject(unpadded);
        }

        static void AssertBothReject(byte[] data)
        {
            Assert.Throws<ImageCodecException>(() => Decode(Codec, data));
            Assert.Throws<ImageCodecException>(() => IdentifySync(Codec, data));
            Assert.Throws<ImageCodecException>(() => Codec.IdentifyAsync(new NonSeekableStream(data)).AsTask().GetAwaiter().GetResult());
        }
    }

    [Fact]
    public void Identify_Rejects_A_Huge_Exif_Chunk_Cleanly()
    {
        byte[] still = Encode(Codec, Pattern(2, 2, PixelFormat.Rgb24).WithXmpProfile(Xmp));
        byte[] header = new byte[8];
        "EXIF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x8000_0000);
        byte[] data = [.. still, .. header];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)(data.Length - 8) + 0x8000_0000u);

        var codec = new WebpCodec(new ImageDecodeLimits { MaxExifProfileBytes = int.MaxValue });
        Assert.Throws<ImageCodecException>(() => IdentifySync(codec, data));
        Assert.Throws<ImageCodecException>(() => codec.IdentifyAsync(new NonSeekableStream(data)).AsTask().GetAwaiter().GetResult());
        Assert.Throws<ImageCodecException>(() => IdentifySync(Codec, data));
    }

    [Fact]
    public void Reserved_Alph_Header_Bits_Are_Ignored()
    {
        byte[] vp8 = ReadTestFile("lossy-1x1.webp");
        RasterImage decoded = DecodeSingle(Codec, Vp8WithAlpha(vp8, 1, 1, [0x40, 120]));
        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        Assert.Equal(120, decoded.GetPixel(0, 0).A);
    }

    [Fact]
    public void A_Normal_Code_Of_One_Symbol_Must_Have_Length_One()
    {
        byte[] data = Convert.FromHexString("5249464618000000574542505650384C0C0000002F00000000104090A088FE07");
        Assert.Contains("single symbol", Assert.Throws<ImageCodecException>(() => Decode(Codec, data)).Message);
    }

    [Fact]
    public void Icc_Profiles_Respect_The_Document_Wide_Budget()
    {
        byte[] icc = IccTestProfiles.Srgb();
        byte[] encoded = Encode(Codec, Smooth(4, 4, PixelFormat.Rgb24).WithIccProfile(icc));
        Assert.True(DecodeSingle(new WebpCodec(new ImageDecodeLimits { MaxTotalIccProfileBytes = icc.Length }), encoded).HasIccProfile);
        Assert.False(DecodeSingle(new WebpCodec(new ImageDecodeLimits { MaxTotalIccProfileBytes = icc.Length - 1 }), encoded).HasIccProfile);
    }

    /// <summary>The VP8L chunk payload the encoder writes for <paramref name="image"/>.</summary>
    private static byte[] Vp8LBitstream(RasterImage image)
    {
        byte[] simple = Encode(Codec, image.Strip());
        Assert.Equal("VP8L"u8.ToArray(), simple[12..16]);
        return simple[20..(20 + BinaryPrimitives.ReadInt32LittleEndian(simple.AsSpan(16)))];
    }

    private static byte[] Anmf(int x, int y, int width, int height, bool blend, params (string FourCC, byte[] Payload)[] chunks)
    {
        using var output = new MemoryStream();
        byte[] header = new byte[16];
        WriteUInt24(header, x / 2);
        WriteUInt24(header.AsSpan(3), y / 2);
        WriteUInt24(header.AsSpan(6), width - 1);
        WriteUInt24(header.AsSpan(9), height - 1);
        WriteUInt24(header.AsSpan(12), 100);
        header[15] = (byte)(blend ? 0 : 2);
        output.Write(header);
        byte[] riff = Riff(chunks);
        output.Write(riff.AsSpan(12));
        return output.ToArray();
    }

    private static byte[] Animation(int canvasWidth, int canvasHeight, params byte[][] frames) => Animation(canvasWidth, canvasHeight, withAnim: true, frames);

    private static byte[] Animation(int canvasWidth, int canvasHeight, bool withAnim, params byte[][] frames)
    {
        byte[] vp8x = new byte[10];
        vp8x[0] = 0x02 | 0x10;
        WriteUInt24(vp8x.AsSpan(4), canvasWidth - 1);
        WriteUInt24(vp8x.AsSpan(7), canvasHeight - 1);
        var chunks = new List<(string, byte[])> { ("VP8X", vp8x) };
        if (withAnim)
        {
            chunks.Add(("ANIM", new byte[6]));
        }

        chunks.AddRange(frames.Select(f => ("ANMF", f)));
        return Riff([.. chunks]);
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }

    /// <summary>A read-only stream that cannot seek, so the header reader must read what it skips.</summary>
    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    private static byte[] ReadTestFile(string name) => File.ReadAllBytes(TestDataPath("webp", name));

    private static DocumentInfo IdentifySync(IFormatCodec codec, byte[] data) => codec.Identify(new MemoryStream(data, writable: false));

    private static RasterImage Reference(string name) =>
        DecodeSingle(new PngCodec(), ReadTestFile(name + ".png"));

    private static void AssertSamePixels(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        bool alpha = actual.Format.HasAlpha();
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                Assert.Equal(alpha ? e : e with { A = 255 }, actual.GetPixel(x, y));
            }
        }
    }

    private static byte[] FilterAlpha(int width, int height, Func<int, int, byte> alpha, int filter)
    {
        byte[] output = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int predictor;
                if (filter == 0 || (x == 0 && y == 0))
                {
                    predictor = 0;
                }
                else if (y == 0)
                {
                    predictor = alpha(x - 1, 0);
                }
                else if (x == 0)
                {
                    predictor = alpha(0, y - 1);
                }
                else
                {
                    predictor = filter switch
                    {
                        1 => alpha(x - 1, y),
                        2 => alpha(x, y - 1),
                        _ => Math.Clamp(alpha(x - 1, y) + alpha(x, y - 1) - alpha(x - 1, y - 1), 0, 255),
                    };
                }

                output[(y * width) + x] = (byte)(alpha(x, y) - predictor);
            }
        }

        return output;
    }

    /// <summary>An extended file with the alpha flag, an ALPH chunk and the VP8 chunk of a simple lossy file.</summary>
    private static byte[] Vp8WithAlpha(byte[] simpleLossy, int width, int height, byte[] alph)
    {
        byte[] vp8x = new byte[10];
        vp8x[0] = 0x10;
        vp8x[4] = (byte)(width - 1);
        vp8x[5] = (byte)((width - 1) >> 8);
        vp8x[7] = (byte)(height - 1);
        vp8x[8] = (byte)((height - 1) >> 8);
        int vp8Size = BinaryPrimitives.ReadInt32LittleEndian(simpleLossy.AsSpan(16));
        return Riff(("VP8X", vp8x), ("ALPH", alph), ("VP8 ", simpleLossy[20..(20 + vp8Size)]));
    }

    private static byte[] Riff(string fourCC, byte[] payload) => Riff((fourCC, payload));

    private static byte[] Riff(params (string FourCC, byte[] Payload)[] chunks)
    {
        using var output = new MemoryStream();
        output.Write("RIFF\0\0\0\0WEBP"u8);
        Span<byte> size = stackalloc byte[4];
        foreach ((string fourCC, byte[] payload) in chunks)
        {
            output.Write(Encoding.ASCII.GetBytes(fourCC));
            BinaryPrimitives.WriteInt32LittleEndian(size, payload.Length);
            output.Write(size);
            output.Write(payload);
            if (payload.Length % 2 != 0)
            {
                output.WriteByte(0);
            }
        }

        byte[] data = output.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length - 8);
        return data;
    }
}
