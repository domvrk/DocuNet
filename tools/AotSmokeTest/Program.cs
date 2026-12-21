using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;

// Native AOT smoke test: every public entry point used here must work after ahead-of-time compilation and trimming.
// Exits with 0 when every check passes, 1 otherwise.
var failures = new List<string>();
CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().RegisterPdfCodec();

Check("registry has the seven built-in codecs", () =>
    Require(registry.Codecs.Count == 7, $"{registry.Codecs.Count} codecs registered"));

RasterImage rgb = Gradient(64, 48, PixelFormat.Rgb24);
RasterImage rgba = Gradient(40, 30, PixelFormat.Rgba32);

foreach (DocumentFormat format in new[] { DocumentFormat.Png, DocumentFormat.Jpeg, DocumentFormat.Tiff, DocumentFormat.Bmp })
{
    Check($"{format} encode/decode round trip", () =>
    {
        byte[] encoded = Encode(Document.FromRaster(rgb), format);
        Require(registry.DetectFormat(encoded.AsSpan(0, Math.Min(16, encoded.Length))) == format, "format not detected");
        using Document decoded = registry.Decode(new MemoryStream(encoded));
        RasterImage page = decoded.Pages[0].RenderToRaster();
        Require(page.Width == rgb.Width && page.Height == rgb.Height, $"decoded {page.Width}x{page.Height}");
        if (format != DocumentFormat.Jpeg)
        {
            Require(page.ConvertTo(PixelFormat.Rgb24).ReadOnlyData.SequenceEqual(rgb.ReadOnlyData), "lossless pixels differ");
        }
    });
}

Check("progressive JPEG decodes like baseline", () =>
{
    foreach (JpegChromaSubsampling subsampling in new[] { JpegChromaSubsampling.Yuv444, JpegChromaSubsampling.Yuv422, JpegChromaSubsampling.Yuv420 })
    {
        RasterImage RoundTrip(bool progressive)
        {
            using var output = new MemoryStream();
            new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive, ChromaSubsampling = subsampling })
                .Encode(Document.FromRaster(rgb), output);
            using Document decoded = registry.Decode(new MemoryStream(output.ToArray()));
            return decoded.Pages[0].RenderToRaster();
        }

        Require(RoundTrip(true).ReadOnlyData.SequenceEqual(RoundTrip(false).ReadOnlyData), $"{subsampling} pixels differ");
    }
});

Check("identify every format from its headers", () =>
{
    foreach (DocumentFormat format in new[] { DocumentFormat.Png, DocumentFormat.Jpeg, DocumentFormat.Tiff, DocumentFormat.Bmp, DocumentFormat.Pdf })
    {
        byte[] encoded = Encode(Document.FromRaster(rgb), format);
        DocumentInfo info = registry.Identify(new MemoryStream(encoded));
        Require(info.Format == format && info.PageCount == 1, $"{info}");
        Require(Math.Abs(info.WidthPoints - 48) < 0.1 && Math.Abs(info.HeightPoints - 36) < 0.1, $"{info}");
        Require(registry.IdentifyAsync(new MemoryStream(encoded)).GetAwaiter().GetResult() == info, $"{format}: the async result differs");
    }
});

Check("PNG keeps alpha", () =>
{
    using Document decoded = registry.Decode(new MemoryStream(Encode(Document.FromRaster(rgba), DocumentFormat.Png)));
    RasterImage page = decoded.Pages[0].RenderToRaster();
    Require(page.GetPixel(5, 7) == rgba.GetPixel(5, 7), "alpha pixel differs");
});

Check("multi-page TIFF", () =>
{
    var document = new Document([DocumentPage.FromRaster(rgb), DocumentPage.FromRaster(rgba), DocumentPage.FromRaster(rgb.ConvertTo(PixelFormat.Mono1))]);
    using Document decoded = registry.Decode(new MemoryStream(Encode(document, DocumentFormat.Tiff)));
    Require(decoded.PageCount == 3, $"{decoded.PageCount} pages");
    Require(decoded.Pages[1].RenderToRaster().Width == rgba.Width, "page 2 size");
});

Check("GIF still and animated encode, decode, identify and rotate", () =>
{
    RasterImage flat = rgb.ConvertTo(PixelFormat.Mono1).ConvertTo(PixelFormat.Rgba32);
    flat.SetPixel(3, 4, RgbaColor.Transparent);
    using (Document still = registry.Decode(new MemoryStream(Encode(Document.FromRaster(flat), DocumentFormat.Gif))))
    {
        Require(still.Pages[0].RenderToRaster().ReadOnlyData.SequenceEqual(flat.ReadOnlyData), "palette image differs");
    }

    var timing = new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(250), DisposalMethod = FrameDisposalMethod.RestoreToBackground };
    using var animation = new Document(
        [DocumentPage.FromRaster(flat, timing), DocumentPage.FromRaster(rgb), DocumentPage.FromRaster(rgba)],
        DocumentFormat.Unknown, backingResource: null, new AnimationMetadata { RepeatCount = 3 });
    foreach (DitherMode dither in new[] { DitherMode.None, DitherMode.FloydSteinberg })
    {
        using var output = new MemoryStream();
        new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither }).EncodeAsync(animation, output).AsTask().GetAwaiter().GetResult();
        byte[] encoded = output.ToArray();
        Require(registry.DetectFormat(encoded) == DocumentFormat.Gif, "format not detected");
        DocumentInfo info = registry.Identify(new MemoryStream(encoded));
        Require(info is { PageCount: 3, Width: 64, Height: 48, PixelFormat: PixelFormat.Rgba32 }, $"{info}");
        Require(registry.IdentifyAsync(new MemoryStream(encoded)).GetAwaiter().GetResult() == info, "the async result differs");

        using Document decoded = registry.Decode(new MemoryStream(encoded));
        Require(decoded.PageCount == 3 && decoded.Animation?.RepeatCount == 3, $"{decoded.PageCount} frames, {decoded.Animation}");
        Require(decoded.Pages[0].FrameMetadata == timing, $"{decoded.Pages[0].FrameMetadata}");
        RgbaColor source = rgb.GetPixel(30, 20);
        RgbaColor reduced = decoded.Pages[1].RenderToRaster().GetPixel(30, 20);
        Require(Math.Abs(source.R - reduced.R) < 48 && Math.Abs(source.G - reduced.G) < 48, $"{source} became {reduced}");
        using Document second = registry.Decode(new MemoryStream(encoded), new DecodeOptions { StartPage = 1, PageCount = 1 });
        Require(second.PageCount == 1 && second.Pages[0].RenderToRaster().ReadOnlyData.SequenceEqual(decoded.Pages[1].RenderToRaster().ReadOnlyData), "page range");

        using var rotated = new MemoryStream();
        registry.Rotate(new MemoryStream(encoded), rotated, RotationAngle.Clockwise90);
        using Document turned = registry.Decode(new MemoryStream(rotated.ToArray()));
        Require(turned.Animation?.RepeatCount == 3 && turned.Pages[0].FrameMetadata == timing, "rotation lost the animation metadata");
    }
});

Check("WebP lossless still and animated encode, decode, identify and metadata", () =>
{
    foreach (RasterImage source in new[] { rgb, rgba, rgb.ConvertTo(PixelFormat.Gray8), rgba.ConvertTo(PixelFormat.Rgba64) })
    {
        byte[] encoded = Encode(Document.FromRaster(source), DocumentFormat.WebP);
        Require(registry.DetectFormat(encoded) == DocumentFormat.WebP, "format not detected");
        DocumentInfo info = registry.Identify(new MemoryStream(encoded));
        Require(info.Width == source.Width && info.Height == source.Height && info.PageCount == 1, $"{info}");
        Require(registry.IdentifyAsync(new MemoryStream(encoded)).GetAwaiter().GetResult() == info, "the async result differs");
        using Document decoded = registry.DecodeAsync(new MemoryStream(encoded)).GetAwaiter().GetResult();
        RasterImage page = decoded.Pages[0].RenderToRaster();
        PixelFormat expected = source.Format.HasAlpha() ? PixelFormat.Rgba32 : PixelFormat.Rgb24;
        Require(page.Format == expected && info.PixelFormat == expected, $"{source.Format} decoded as {page.Format}");
        Require(page.ReadOnlyData.SequenceEqual(source.ConvertTo(expected).ReadOnlyData), $"{source.Format} lossless pixels differ");
    }

    byte[] xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>"u8.ToArray();
    RasterImage tagged = rgba.WithOrientation(ExifOrientation.LeftBottom).WithXmpProfile(xmp);
    byte[] withMetadata = Encode(Document.FromRaster(tagged), DocumentFormat.WebP);
    Require(registry.Identify(new MemoryStream(withMetadata)).Orientation == ExifOrientation.LeftBottom, "WebP Identify orientation");
    using (Document decoded = registry.Decode(new MemoryStream(withMetadata)))
    {
        RasterImage page = decoded.Pages[0].RenderToRaster();
        Require(page.Orientation == ExifOrientation.LeftBottom && page.XmpProfile.SequenceEqual(xmp) && page.ExifProfile.SequenceEqual(tagged.ExifProfile), "WebP EXIF/XMP round trip");
    }

    var timing = new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(250), DisposalMethod = FrameDisposalMethod.RestoreToBackground };
    using var animation = new Document(
        [DocumentPage.FromRaster(rgba, timing), DocumentPage.FromRaster(rgba.Flip(FlipMode.Horizontal))],
        DocumentFormat.Unknown, backingResource: null, new AnimationMetadata { RepeatCount = 3 });
    using var output = new MemoryStream();
    registry.EncodeAsync(animation, DocumentFormat.WebP, output).GetAwaiter().GetResult();
    DocumentInfo animationInfo = registry.Identify(new MemoryStream(output.ToArray()));
    Require(animationInfo is { PageCount: 2, Width: 40, Height: 30, PixelFormat: PixelFormat.Rgba32 }, $"{animationInfo}");
    using Document frames = registry.Decode(new MemoryStream(output.ToArray()));
    Require(frames.Animation?.RepeatCount == 3 && frames.Pages[0].FrameMetadata == timing, $"{frames.Animation} {frames.Pages[0].FrameMetadata}");
    Require(frames.Pages[1].RenderToRaster().ReadOnlyData.SequenceEqual(rgba.Flip(FlipMode.Horizontal).ReadOnlyData), "second frame differs");
});

Check("CCITT Group 3 fax TIFF, page-by-page PNG conversion and in-format rotation", () =>
{
    RasterImage mono = rgb.ConvertTo(PixelFormat.Mono1);
    foreach (CcittGroup3Mode mode in new[] { CcittGroup3Mode.ModifiedHuffman, CcittGroup3Mode.OneDimensional, CcittGroup3Mode.TwoDimensional })
    {
        var options = new CcittGroup3Options { Mode = mode };
        RasterImage fax = CcittGroup3.DecodeImage(CcittGroup3.Encode(mono, options), mono.Width, mono.Height, options);
        Require(fax.ReadOnlyData.SequenceEqual(mono.ReadOnlyData), $"CCITT G3 {mode} round trip differs");
    }

    using var tiff = new MemoryStream();
    new TiffCodec(compression: TiffCompression.CcittGroup3).Encode(new Document([DocumentPage.FromRaster(mono), DocumentPage.FromRaster(mono)]), tiff);
    var pngs = new List<MemoryStream>();
    int pages = registry.ConvertPages(new MemoryStream(tiff.ToArray()), DocumentFormat.Png, _ =>
    {
        var page = new MemoryStream();
        pngs.Add(page);
        return page;
    }, leaveOpen: true);
    Require(pages == 2 && pngs.All(p => registry.DetectFormat(p.ToArray()) == DocumentFormat.Png), $"TIFF -> PNG pages gave {pages}");

    using var rotated = new MemoryStream();
    registry.RotateAsync(new MemoryStream(tiff.ToArray()), rotated, RotationAngle.Clockwise90).GetAwaiter().GetResult();
    Require(registry.DetectFormat(rotated.ToArray()) == DocumentFormat.Tiff, "rotated TIFF is not a TIFF");
    using Document turned = registry.Decode(new MemoryStream(rotated.ToArray()));
    RasterImage first = turned.Pages[0].RenderToRaster();
    Require(turned.PageCount == 2 && first.ReadOnlyData.SequenceEqual(mono.Rotate(RotationAngle.Clockwise90).ReadOnlyData), "rotated TIFF pixels differ");
});

Check("resize, crop, trim, density, strip, dither and lazy document transforms", () =>
{
    foreach (ResizeFilter filter in new[] { ResizeFilter.NearestNeighbor, ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3, ResizeFilter.Box })
    {
        RasterImage resized = rgba.Resize(80, 15, filter);
        Require(resized.Width == 80 && resized.Height == 15 && resized.Format == PixelFormat.Rgba32, $"{filter} resize gave {resized.Width}x{resized.Height}");
    }

    RasterImage fit = rgb.ResizeToFit(32, 32);
    Require(fit.Width == 32 && fit.Height == 24, $"ResizeToFit gave {fit.Width}x{fit.Height}");
    Require(rgb.Resize(0.5).Width == 32, "scale resize");

    RasterImage framed = rgb.Crop(8, 8, 40, 30);
    Require(framed.GetPixel(0, 0) == rgb.GetPixel(8, 8), "crop moved pixels");
    RasterImage mono = rgb.ConvertTo(PixelFormat.Mono1).Crop(3, 1, 21, 9);
    Require(mono.Width == 21 && (mono.GetReadOnlyRowSpan(0)[^1] & 0x07) == 0, "Mono1 crop padding");

    var bordered = new RasterImage(50, 40, PixelFormat.Rgb24);
    bordered.Data.Fill(255);
    bordered.SetPixel(10, 5, RgbaColor.Black);
    bordered.SetPixel(30, 25, RgbaColor.Black);
    RasterImage trimmed = bordered.Trim(fuzzPercent: 5);
    Require(trimmed.Width == 21 && trimmed.Height == 21, $"trim gave {trimmed.Width}x{trimmed.Height}");

    RasterImage dense = rgb.WithResolution(300);
    Require(Math.Abs(dense.DpiX - 300) < 1e-9 && dense.ReadOnlyData.SequenceEqual(rgb.ReadOnlyData), "WithResolution changed pixels");
    RasterImage resampled = rgb.Resample(48, ResizeFilter.Bicubic);
    Require(resampled.Width == 32 && resampled.Height == 24 && Math.Abs(resampled.DpiX - 48) < 1e-9, $"resample gave {resampled.Width}x{resampled.Height}");
    Require(!rgb.WithIccProfile([1, 2, 3]).Strip().HasIccProfile, "strip kept the ICC profile");

    var gray = new RasterImage(32, 32, PixelFormat.Gray8);
    gray.Data.Fill(128);
    RasterImage dithered = gray.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);
    int white = 0;
    for (int y = 0; y < 32; y++)
    {
        for (int x = 0; x < 32; x++)
        {
            white += dithered.GetPixel(x, y) == RgbaColor.White ? 1 : 0;
        }
    }

    Require(white is > 480 and < 544, $"dither gave {white} white pixels of 1024");

    int rendered = 0;
    using var lazy = new Document([DocumentPage.FromRaster(rgb), DocumentPage.FromVector(64, 48, _ => { rendered++; return rgba; })]);
    using Document transformed = lazy.Transform(image => image.Trim().ResizeToFit(20, 20).Strip());
    Require(rendered == 0, "lazy page rendered early");
    Require(transformed.Pages[0].RenderToRaster().Width == 20 && transformed.Pages[1].RenderToRaster().Width == 20 && rendered == 1, "Document.Transform");
    using Document onePage = lazy.TransformPage(0, image => image.Crop(0, 0, 4, 4));
    Require(onePage.Pages[0].RenderToRaster().Width == 4 && onePage.Pages[1] == lazy.Pages[1], "Document.TransformPage");
});

Check("resize modes, padding, arbitrary rotation, perspective rectification, deskew and entropy crop", () =>
{
    RasterImage cover = rgb.Resize(new ResizeOptions { Width = 30, Height = 30, Mode = ResizeMode.Crop, Anchor = AnchorPosition.TopLeft });
    Require(cover.Width == 30 && cover.Height == 30, $"ResizeMode.Crop gave {cover.Width}x{cover.Height}");
    RasterImage letterbox = rgba.Resize(new ResizeOptions { Width = 60, Height = 60, Mode = ResizeMode.Pad, Filter = ResizeFilter.Bicubic });
    Require(letterbox.Width == 60 && letterbox.Height == 60 && letterbox.GetPixel(0, 0) == RgbaColor.Transparent, "ResizeMode.Pad");
    RasterImage auto = rgb.Resize(new ResizeOptions { Height = 24 });
    Require(auto.Width == 32 && auto.Height == 24, $"auto-width resize gave {auto.Width}x{auto.Height}");

    RasterImage monoPage = rgb.ConvertTo(PixelFormat.Mono1).Crop(0, 0, 21, 9);
    RasterImage bordered = monoPage.PadBorders(3, 1, 5, 2, RgbaColor.Black);
    Require(bordered.Width == 29 && bordered.Height == 12 && bordered.Crop(3, 1, 21, 9).ReadOnlyData.SequenceEqual(monoPage.ReadOnlyData), "Mono1 PadBorders");
    Require((bordered.GetReadOnlyRowSpan(0)[^1] & 0x07) == 0, "Mono1 PadBorders padding");
    Require(rgb.Pad(80, 50, AnchorPosition.BottomRight).GetPixel(79, 49) == rgb.GetPixel(63, 47), "Pad anchor");

    RasterImage quarter = rgb.Rotate(-90.0);
    Require(quarter.ReadOnlyData.SequenceEqual(rgb.Rotate(RotationAngle.Clockwise270).ReadOnlyData), "Rotate(-90) fast path");
    RasterImage tilted = rgb.WithOrientation(ExifOrientation.RightTop).Rotate(30.0, ResizeFilter.Lanczos3);
    Require(tilted.Width == 80 && tilted.Height == 74 && tilted.Orientation == ExifOrientation.TopLeft, $"Rotate(30) gave {tilted.Width}x{tilted.Height}");
    Require(rgb.Skew(10, 0).Width == 73, "Skew");

    ProjectiveTransform toPhoto = ProjectiveTransform.FromQuad((0, 0), (64, 0), (64, 48), (0, 48), (10, 5), (70, 12), (66, 60), (4, 50));
    ProjectiveTransform toPage = ProjectiveTransform.FromQuad((10, 5), (70, 12), (66, 60), (4, 50), (0, 0), (64, 0), (64, 48), (0, 48));
    Require(toPage.TryInvert(out ProjectiveTransform inverse) && Math.Abs(inverse.TransformPoint(64, 48).X - 66) < 1e-9, "FromQuad inverse");
    RasterImage rectified = rgb.Transform(toPhoto, 80, 70).Transform(toPage, 64, 48);
    Require(Math.Abs(rectified.GetPixel(32, 24).R - rgb.GetPixel(32, 24).R) < 16, "perspective rectification");
    Require(rgb.Transform(AffineTransform.Identity, 64, 48).ReadOnlyData.SequenceEqual(rgb.ReadOnlyData), "identity affine transform");

    var page = new RasterImage(400, 300, PixelFormat.Gray8);
    page.Data.Fill(255);
    for (int line = 40; line < 260; line += 24)
    {
        for (int y = line; y < line + 8; y++)
        {
            page.GetRowSpan(y).Slice(40, 320).Fill(0);
        }
    }

    double angle = page.Rotate(4.0, ResizeFilter.Bilinear).DetectSkewAngle();
    Require(Math.Abs(angle + 4.0) < 0.5, $"DetectSkewAngle gave {angle}");
    RasterImage deskewed = page.Rotate(-6.0).Deskew();
    Require(Math.Abs(deskewed.DetectSkewAngle()) < 0.5, "Deskew");

    RasterImage cropped = page.PadBorders(20, RgbaColor.White).EntropyCrop();
    Require(cropped.Width == 322 && cropped.Height == 226, $"EntropyCrop gave {cropped.Width}x{cropped.Height}");
});

Check("flip, EXIF/XMP round trip and auto-orientation", () =>
{
    RasterImage mirrored = rgb.Flip(FlipMode.Horizontal);
    Require(mirrored.GetPixel(0, 0) == rgb.GetPixel(63, 0) && mirrored.Flip(FlipMode.Horizontal).ReadOnlyData.SequenceEqual(rgb.ReadOnlyData), "Flip(Horizontal)");
    RasterImage monoFlip = rgb.ConvertTo(PixelFormat.Mono1).Crop(0, 0, 21, 9).Flip(FlipMode.Vertical);
    Require(monoFlip.Width == 21 && (monoFlip.GetReadOnlyRowSpan(0)[^1] & 0x07) == 0, "Mono1 Flip(Vertical) padding");

    byte[] xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>"u8.ToArray();
    RasterImage tagged = rgb.WithOrientation(ExifOrientation.RightTop).WithXmpProfile(xmp);
    foreach (DocumentFormat format in new[] { DocumentFormat.Jpeg, DocumentFormat.Png, DocumentFormat.Tiff, DocumentFormat.WebP })
    {
        byte[] encoded = Encode(Document.FromRaster(tagged), format);
        DocumentInfo info = registry.Identify(new MemoryStream(encoded));
        Require(info.Orientation == ExifOrientation.RightTop, $"{format} Identify orientation {info.Orientation}");
        using Document decoded = registry.Decode(new MemoryStream(encoded));
        RasterImage page = decoded.Pages[0].RenderToRaster();
        Require(page.Orientation == ExifOrientation.RightTop && page.XmpProfile.SequenceEqual(xmp), $"{format} EXIF/XMP round trip");

        using var upright = new MemoryStream();
        registry.AutoOrient(new MemoryStream(encoded), upright);
        DocumentInfo uprightInfo = registry.Identify(new MemoryStream(upright.ToArray()));
        Require(uprightInfo.Width == 48 && uprightInfo.Height == 64 && uprightInfo.Orientation == ExifOrientation.TopLeft, $"{format} AutoOrient gave {uprightInfo.Width}x{uprightInfo.Height} {uprightInfo.Orientation}");
    }

    RasterImage oriented = tagged.AutoOrient();
    Require(oriented.Width == 48 && oriented.GetPixel(47, 0) == rgb.GetPixel(0, 0) && oriented.Orientation == ExifOrientation.TopLeft, "RasterImage.AutoOrient");
    Require(!tagged.Strip().HasExifProfile && !tagged.Strip().HasXmpProfile, "strip kept EXIF/XMP");
    Require(ExifMetadata.TryGetOrientation(ExifMetadata.Create(ExifOrientation.LeftBottom, bigEndian: true), out ExifOrientation parsed) && parsed == ExifOrientation.LeftBottom, "ExifMetadata big-endian");

    using var flippedTiff = new MemoryStream();
    registry.FlipAsync(new MemoryStream(Encode(Document.FromRaster(rgb), DocumentFormat.Tiff)), flippedTiff, FlipMode.Vertical).GetAwaiter().GetResult();
    using Document flipped = registry.Decode(new MemoryStream(flippedTiff.ToArray()));
    Require(flipped.Pages[0].RenderToRaster().ReadOnlyData.SequenceEqual(rgb.Flip(FlipMode.Vertical).ReadOnlyData), "registry FlipAsync");
});

Check("typed ExifProfile round trip and GPS", () =>
{
    foreach (bool bigEndian in new[] { false, true })
    {
        ExifProfile profile = new ExifProfile(bigEndian)
            .SetString(ExifTag.Make, "DocuNet")
            .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.RightTop)
            .SetRational(ExifTag.ExposureTime, new ExifRational(1, 250))
            .SetSignedRational(ExifTag.ExposureBiasValue, new ExifSignedRational(-1, 3))
            .SetValue(ExifIfd.ExifSubIfd, 0xC000, ExifDataType.Double, new[] { 1.5, -2.25 })
            .SetGpsCoordinates(-33.8568, 151.2153);
        byte[] raw = profile.ToByteArray();
        Require(ExifProfile.TryParse(raw, out ExifProfile? parsed) && parsed!.Count == profile.Count && parsed.BigEndian == bigEndian, "ExifProfile parse");
        Require(parsed!.TryGetString(ExifTag.Make, out string? make) && make == "DocuNet", "ExifProfile Make");
        Require(parsed.TryGetValue(ExifIfd.ExifSubIfd, 0xC000, out ExifEntry? doubles) && doubles!.Value is double[] { Length: 2 } d && Math.Abs(d[1] + 2.25) < 1e-12, "ExifProfile double[]");
        Require(parsed.TryGetGpsCoordinates(out double lat, out double lon) && Math.Abs(lat + 33.8568) < 1e-6 && Math.Abs(lon - 151.2153) < 1e-6, $"ExifProfile GPS {lat}, {lon}");
        Require(parsed.ToByteArray().SequenceEqual(raw), "ExifProfile canonical bytes");

        foreach (DocumentFormat format in new[] { DocumentFormat.Jpeg, DocumentFormat.Png })
        {
            using Document decoded = registry.Decode(new MemoryStream(Encode(Document.FromRaster(rgb.WithExifProfile(profile)), format)));
            RasterImage page = decoded.Pages[0].RenderToRaster();
            Require(page.TryGetExifProfile(out ExifProfile? fromCodec) && fromCodec!.TryGetGpsCoordinates(out double cLat, out _) && Math.Abs(cLat + 33.8568) < 1e-6, $"{format} typed EXIF");
        }
    }

    Require(!ExifProfile.TryParse("II\x2A\x00\x08\x00\x00\x00\x00\x00"u8, out _), "ExifProfile accepted a truncated next-IFD pointer");
});

Check("XMP orientation removal, single-pass transpose and GIF frames overhanging the screen", () =>
{
    byte[] xmp = "<x:xmpmeta><rdf:Description tiff:Orientation=\"5\" tiff:Make=\"Docu\"/></x:xmpmeta>"u8.ToArray();
    RasterImage transposed = rgb.WithOrientation(ExifOrientation.LeftTop).WithXmpProfile(xmp).AutoOrient();
    Require(transposed.Width == 48 && transposed.GetPixel(7, 5) == rgb.GetPixel(5, 7), "orientation 5 transpose");
    Require(
        System.Text.Encoding.UTF8.GetString(transposed.XmpProfile) == "<x:xmpmeta><rdf:Description tiff:Make=\"Docu\"/></x:xmpmeta>",
        "XMP tiff:Orientation kept after AutoOrient");
    RasterImage mono = rgb.ConvertTo(PixelFormat.Mono1);
    RasterImage transverse = mono.WithOrientation(ExifOrientation.RightBottom).AutoOrient();
    Require(transverse.Width == 48 && transverse.Height == 64, "orientation 7 transverse");
    for (int y = 0; y < transverse.Height; y++)
    {
        for (int x = 0; x < transverse.Width; x++)
        {
            // Transverse: the anti-diagonal flip, so (0, 0) holds the source's bottom-right pixel.
            Require(transverse.GetPixel(x, y) == mono.GetPixel(63 - y, 47 - x), $"orientation 7 transverse pixel ({x}, {y})");
        }
    }

    Require(transverse.GetPixel(0, 0) == mono.GetPixel(63, 47) && transverse.GetPixel(47, 0) == mono.GetPixel(63, 0), "orientation 7 transverse corners");

    // A 6x5 GIF whose logical screen is then shrunk to 4x3: its frame overhangs the screen and is clipped.
    RasterImage small = Gradient(6, 5, PixelFormat.Rgb24);
    byte[] gif = Encode(Document.FromRaster(small), DocumentFormat.Gif);
    gif[6] = 4;
    gif[8] = 3;
    using Document clipped = registry.Decode(new MemoryStream(gif));
    RasterImage clippedPage = clipped.Pages[0].RenderToRaster();
    using Document full = registry.Decode(new MemoryStream(Encode(Document.FromRaster(small), DocumentFormat.Gif)));
    Require(clippedPage.Width == 4 && clippedPage.Height == 3, $"overhanging GIF decoded {clippedPage.Width}x{clippedPage.Height}");
    Require(clippedPage.GetPixel(3, 2) == full.Pages[0].RenderToRaster().GetPixel(3, 2), "overhanging GIF pixels");
    DocumentInfo gifInfo = registry.Identify(new MemoryStream(gif));
    Require(gifInfo.Width == 4 && gifInfo.Height == 3, $"overhanging GIF Identify {gifInfo}");
});

Check("color matrices, tone curves and histogram equalization", () =>
{
    RasterImage tagged = rgba.WithIccProfile([1, 2, 3]).WithXmpProfile("<x:xmpmeta/>"u8);
    Require(tagged.ApplyColorMatrix(ColorMatrix.Identity).ReadOnlyData.SequenceEqual(tagged.ReadOnlyData), "identity matrix changed pixels");
    ColorMatrix chain = ColorMatrix.CreateBrightness(0.9).Then(ColorMatrix.CreateContrast(1.2)).Then(ColorMatrix.CreateHue(30))
        * ColorMatrix.CreateSaturation(0.8) * ColorMatrix.CreateSepia(0.3) * ColorMatrix.CreateOpacity(0.9);
    Require(chain.IsFinite, "matrix product not finite");
    RasterImage adjusted = tagged.ApplyColorMatrix(chain);
    Require(adjusted.HasIccProfile && adjusted.HasXmpProfile && adjusted.DpiX is 96.0, "color matrix lost metadata");
    Require(tagged.Invert().Invert().ReadOnlyData.SequenceEqual(tagged.ReadOnlyData), "double inversion");
    Require(rgb.Brightness(0).GetPixel(10, 10) == RgbaColor.Black && rgb.Contrast(0).GetPixel(3, 3) == new RgbaColor(128, 128, 128), "brightness/contrast extremes");
    Require(rgb.Lightness(2).GetPixel(5, 5) == RgbaColor.White, "lightness 2");
    Require(rgb.Saturation(0).ReadOnlyData.SequenceEqual(rgb.Grayscale().ReadOnlyData), "saturation 0 vs grayscale");
    Require(rgb.Grayscale(GrayscaleMode.Bt601).Sepia().Hue(90).Opacity(0.5).Width == 64, "chained adjustments");
    Require(rgb.Gamma(2.2).GetPixel(20, 20).G >= rgb.GetPixel(20, 20).G, "gamma > 1 brightens");
    RasterImage levels = rgb.ConvertTo(PixelFormat.Gray8).Levels(30, 200, 1.1, 10, 245);
    Require(levels.Format == PixelFormat.Gray8 && levels.ReadOnlyData.ToArray().Max() <= 245, "levels output range");
    RasterImage equalized = rgb.ConvertTo(PixelFormat.Gray8).HistogramEqualize();
    Require(equalized.ReadOnlyData.ToArray().Max() == 255 && equalized.ReadOnlyData.ToArray().Min() == 0, "equalization spreads tones");
});

Check("Otsu, Bradley and Sauvola binarization of an unevenly lit page", () =>
{
    var page = new RasterImage(240, 80, PixelFormat.Gray8, 300, 300);
    int truth = 0;
    int[] errors = new int[4];
    var modes = new[] { ThresholdMode.Fixed, ThresholdMode.Otsu, ThresholdMode.Bradley, ThresholdMode.Sauvola };
    for (int y = 0; y < page.Height; y++)
    {
        for (int x = 0; x < page.Width; x++)
        {
            bool text = y % 32 < 16 && (x % 12 is >= 2 and <= 4);
            page.Data[(y * page.Width) + x] = (byte)Math.Max(0, 240 - (150 * x / (page.Width - 1)) - (text ? 70 : 0));
        }
    }

    Require(page.ComputeOtsuThreshold() is > 0 and < 255, "Otsu threshold");
    for (int m = 0; m < modes.Length; m++)
    {
        RasterImage binary = page.Binarize(modes[m], 128, 31, modes[m] == ThresholdMode.Sauvola ? 0.2 : 0.15);
        Require(binary.Format == PixelFormat.Mono1 && binary.DpiX is 300.0, $"{modes[m]} result");
        for (int y = 0; y < page.Height; y++)
        {
            for (int x = 0; x < page.Width; x++)
            {
                bool text = y % 32 < 16 && (x % 12 is >= 2 and <= 4);
                truth += m == 0 && text ? 1 : 0;
                errors[m] += (binary.GetPixel(x, y) == RgbaColor.Black) != text ? 1 : 0;
            }
        }
    }

    Require(truth > 0 && errors[2] < errors[1] && errors[3] < errors[1] && errors[2] < errors[0], $"errors {string.Join(", ", errors)}");
});

Check("blur, sharpen, edges, pixelate, vignette, convolve and every dither mode", () =>
{
    foreach (RasterImage source in new[] { rgb, rgba, rgb.ConvertTo(PixelFormat.Gray8), rgb.ConvertTo(PixelFormat.Mono1) })
    {
        foreach (RasterImage filtered in new[]
        {
            source.GaussianBlur(1.5), source.BoxBlur(2), source.GaussianSharpen(), source.UnsharpMask(1.2, 0.8, 3),
            source.EdgeDetection(EdgeDetectorMode.Scharr), source.EdgeDetection(EdgeDetectorMode.Laplacian), source.Pixelate(4),
            source.Vignette(new RgbaColor(20, 10, 0)), source.Convolve([0, -1, 0, -1, 5, -1, 0, -1, 0], 3, 3),
        })
        {
            Require(filtered.Width == source.Width && filtered.Height == source.Height && filtered.Format == source.Format, $"{source.Format} filter shape");
        }
    }

    Require(rgb.GaussianBlur(0).ReadOnlyData.SequenceEqual(rgb.ReadOnlyData) && rgb.BoxBlur(0).ReadOnlyData.SequenceEqual(rgb.ReadOnlyData), "zero blur");
    RasterImage gray = rgb.ConvertTo(PixelFormat.Gray8);
    foreach (DitherMode dither in Enum.GetValues<DitherMode>())
    {
        RasterImage mono = gray.ConvertTo(PixelFormat.Mono1, dither);
        Require(mono.Format == PixelFormat.Mono1 && CountDark(mono) is > 0 and < 64 * 48, $"{dither} dither");
        using var output = new MemoryStream();
        new GifCodec(encoderOptions: new GifEncoderOptions { Dither = dither }).Encode(Document.FromRaster(rgb), output);
        Require(registry.DetectFormat(output.ToArray()) == DocumentFormat.Gif, $"{dither} GIF");
    }
});

Check("CMYK/YCCK JPEG decoding and PdfDocumentBuilder.AddJpegPage with a CMYK JPEG", () =>
{
    // Inks of pure red (C 0, M 255, Y 255, K 0), stored inverted as Adobe writers do.
    byte[] cmyk = CmykJpeg([255, 0, 0, 255], adobeTransform: 0);
    using Document decoded = registry.Decode(new MemoryStream(cmyk));
    RasterImage page = decoded.Pages[0].RenderToRaster();
    Require(page.Width == 24 && page.Height == 16, $"CMYK decoded {page.Width}x{page.Height}");
    RgbaColor red = page.GetPixel(12, 8);
    Require(red.R > 240 && red.G < 16 && red.B < 16, $"CMYK pixel {red}");
    DocumentInfo info = registry.Identify(new MemoryStream(cmyk));
    Require(info.Format == DocumentFormat.Jpeg && info.Width == 24 && info.Height == 16, $"CMYK Identify {info}");

    // The same samples read as YCCK (Adobe transform 2) give other colors.
    using Document ycck = registry.Decode(new MemoryStream(CmykJpeg([255, 0, 0, 255], adobeTransform: 2)));
    // Y 255, Cb 0, Cr 0 is RGB (76, 255, 28), so CMY (179, 0, 227) as inverted inks, with K 255 (no black ink):
    // R = 179, G = 0, B = 227 (BT.601 full range, within a little JPEG rounding).
    RgbaColor violet = ycck.Pages[0].RenderToRaster().GetPixel(12, 8);
    Require(violet.R is >= 172 and <= 186 && violet.G <= 8 && violet.B is >= 220 and <= 234, $"YCCK pixel {violet}");

    // Embedded verbatim as /DeviceCMYK /DCTDecode, then rendered and extracted again.
    byte[] pdfBytes = new PdfDocumentBuilder().AddJpegPage(cmyk).ToArray();
    using PdfDocument pdf = PdfDocument.Open(new MemoryStream(pdfBytes));
    RgbaColor rendered = pdf.Pages[0].Render(dpi: 72).GetPixel(12, 8);
    Require(rendered.R > 240 && rendered.G < 16 && rendered.B < 16, $"rendered CMYK page pixel {rendered}");
    IReadOnlyList<RasterImage> extracted = pdf.Pages[0].ExtractImages();
    Require(extracted.Count == 1 && extracted[0].Width == 24 && extracted[0].Height == 16, $"{extracted.Count} images extracted");

    // A frame header the decoder rejects (duplicate component ids) is not embedded either.
    byte[] broken = (byte[])cmyk.Clone();
    int sof = broken.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]);
    broken[sof + 13] = broken[sof + 10];
    bool rejected = false;
    try
    {
        new PdfDocumentBuilder().AddJpegPage(broken);
    }
    catch (ImageCodecException)
    {
        rejected = true;
    }

    Require(rejected, "AddJpegPage embedded a JPEG with duplicate component ids");
});

byte[] generated = [];
Check("PdfDocumentBuilder text, vector and image pages", () =>
{
    generated = new PdfDocumentBuilder { Title = "AOT smoke test" }
        .AddTextPage("Hello from Native AOT")
        .AddPage(page => page
            .DrawText("Report", 72, page.Height - 72, fontSize: 24, font: PdfStandardFont.HelveticaBold)
            .DrawRectangle(72, 400, 200, 80, fillColor: new RgbaColor(0, 102, 204, 128), strokeColor: RgbaColor.Black)
            .DrawImage(rgba, 300, 400, 100, 75))
        .AddImagePage(rgb)
        .ToArray();
    Require(generated.AsSpan().StartsWith("%PDF-"u8), "no PDF header");
});

Check("PdfDocument open, extract and render", () =>
{
    using PdfDocument pdf = PdfDocument.Open(new MemoryStream(generated));
    Require(pdf.PageCount == 3, $"{pdf.PageCount} pages");
    RasterImage page1 = pdf.Pages[0].Render(dpi: 72);
    Require(page1.Width == 612 && page1.Height == 792, $"page 1 rendered {page1.Width}x{page1.Height}");
    Require(CountDark(page1) > 0, "no text was drawn");
    Require(pdf.Pages[2].ExtractImages().Count == 1, "image page has no image");
    RasterImage native = pdf.Pages[2].Render(dpi: 300);
    Require(native.Width == rgb.Width && native.Height == rgb.Height, "full-page image did not pass through losslessly");
});

Check("PdfDocument streaming open", () =>
{
    using PdfDocument pdf = PdfDocument.OpenStreaming(new MemoryStream(generated), PdfOpenOptions.LenientMode, maxInputBytes: 64L << 20);
    Require(pdf.Pages[1].Render(dpi: 36).Width == 306, "streaming render size");
});

Check("PdfMerger sync and async", () =>
{
    byte[] second = new PdfDocumentBuilder().AddTextPage("Appendix").ToArray();
    using var merged = new MemoryStream();
    PdfMerger.Merge([new MemoryStream(generated), new MemoryStream(second)], merged, new PdfMergeOptions { Title = "Merged" });
    using PdfDocument result = PdfDocument.Open(merged.ToArray());
    Require(result.PageCount == 4, $"{result.PageCount} merged pages");

    using var mergedAsync = new MemoryStream();
    PdfMerger.MergeAsync([new MemoryStream(generated), new MemoryStream(second)], mergedAsync, new PdfMergeOptions { Title = "Merged" })
        .GetAwaiter().GetResult();
    Require(mergedAsync.ToArray().AsSpan().SequenceEqual(merged.ToArray()), "async merge differs from sync merge");
});

Check("PDF <-> image conversion through the registry", () =>
{
    using var pdfOut = new MemoryStream();
    registry.Convert(new MemoryStream(Encode(Document.FromRaster(rgb), DocumentFormat.Tiff)), pdfOut, DocumentFormat.Pdf);
    using var pngOut = new MemoryStream();
    registry.Convert(new MemoryStream(generated), pngOut, DocumentFormat.Png,
        new DecodeOptions { StartPage = 0, PageCount = 1 }, new EncodeOptions { RenderDpi = 50 });
    using Document png = registry.Decode(new MemoryStream(pngOut.ToArray()));
    RasterImage page = png.Pages[0].RenderToRaster();
    Require(page.Width == 425 && page.Height == 550, $"PDF -> PNG gave {page.Width}x{page.Height}");

    using var tiffOut = new MemoryStream();
    registry.ConvertAsync(new MemoryStream(generated), tiffOut, DocumentFormat.Tiff, encodeOptions: new EncodeOptions { RenderDpi = 30 })
        .GetAwaiter().GetResult();
    using Document tiff = registry.Decode(new MemoryStream(tiffOut.ToArray()));
    Require(tiff.PageCount == 3, $"PDF -> TIFF gave {tiff.PageCount} pages");
});

Check("HTML to PDF (string, streams, async, AddHtml)", () =>
{
    string png = "data:image/png;base64," + Convert.ToBase64String(Encode(Document.FromRaster(rgb), DocumentFormat.Png));
    string html = $$"""
        <!DOCTYPE html><html><head><title>AOT HTML</title>
        <style>
          @page { size: A4; margin: 2cm }
          h1 { color: #036; border-bottom: 2px solid #036 }
          table { width: 100%; border-collapse: collapse } td, th { border: 1px solid #999; padding: 4px }
          .avoid { break-inside: avoid }
        </style></head>
        <body><h1>Native AOT &amp; HTML</h1>
          <p style="text-align:justify">Some <b>bold</b>, <i>italic</i> and <code>mono</code> text that wraps across lines.</p>
          <ul><li>One</li><li>Two<ol start="3"><li>Three</li></ol></li></ul>
          <table><thead><tr><th>Item</th><th>Qty</th></tr></thead>
          <tbody><tr><td>Widget</td><td>2</td></tr><tr><td colspan="2">Total</td></tr></tbody></table>
          <p class="avoid"><img src="{{png}}" width="64" height="48" alt="gradient"></p>
          <p style="page-break-before: always">Second page</p>
        </body></html>
        """;
    byte[] pdfBytes = HtmlToPdfConverter.Convert(html);
    using (PdfDocument pdf = PdfDocument.Open(pdfBytes, PdfOpenOptions.Strict))
    {
        Require(pdf.PageCount == 2, $"{pdf.PageCount} HTML pages");
        Require(Math.Abs(pdf.Pages[0].MediaBox.Width - PdfPageSize.A4.Width) < 0.01, "@page size ignored");
        Require(pdf.Pages[0].ExtractImages().Count == 1, "HTML image missing");
        Require(CountDark(pdf.Pages[0].Render(dpi: 72)) > 0, "HTML text not drawn");
    }

    using var streamed = new MemoryStream();
    HtmlToPdfConverter.ConvertAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)), streamed).GetAwaiter().GetResult();
    Require(streamed.Length > 0, "async stream conversion wrote nothing");

    byte[] mixed = new PdfDocumentBuilder().AddTextPage("Cover").AddHtml("<p>Appended</p>", new HtmlToPdfOptions { PageSize = PdfPageSize.A5 }).ToArray();
    using PdfDocument mixedPdf = PdfDocument.Open(mixed);
    Require(mixedPdf.PageCount == 2, $"AddHtml gave {mixedPdf.PageCount} pages");

    try
    {
        HtmlToPdfConverter.Convert(string.Concat(Enumerable.Repeat("<div>", 5000)));
        Require(false, "MaxDomDepth was not enforced");
    }
    catch (HtmlToPdfException)
    {
        // expected
    }
});

Check("DrawImage composites with blend modes, Porter-Duff operators and anchors", () =>
{
    var backdrop = new RasterImage(4, 4, PixelFormat.Rgba32);
    backdrop.Data.Fill(200);
    var overlay = new RasterImage(2, 2, PixelFormat.Rgb24);
    overlay.Data.Fill(100);
    foreach (BlendMode blend in Enum.GetValues<BlendMode>())
    {
        foreach (AlphaCompositionMode alpha in Enum.GetValues<AlphaCompositionMode>())
        {
            RasterImage result = backdrop.DrawImage(overlay, 1, 1, 0.75, blend, alpha);
            Require(result.Width == 4 && result.GetPixel(0, 0) == backdrop.GetPixel(0, 0), $"{blend}/{alpha} touched pixels outside the overlay");
        }
    }

    RgbaColor multiplied = backdrop.DrawImage(overlay, blendMode: BlendMode.Multiply).GetPixel(0, 0);
    // (1 − αb)·Cs + αb·Cb·Cs with αb = 200/255, Cb = 200/255, Cs = 100/255, over an opaque source.
    Require(multiplied == new RgbaColor(83, 83, 83, 255), $"multiply gave {multiplied}");
    Require(backdrop.DrawImage(overlay, alphaMode: AlphaCompositionMode.Clear).GetPixel(1, 1) == RgbaColor.Transparent, "clear did not clear");

    RasterImage watermarked = rgb.DrawImage(rgba, AnchorPosition.BottomRight, opacity: 0.5);
    Require(watermarked.GetPixel(0, 0) == rgb.GetPixel(0, 0), "watermark moved");
    Require(watermarked.GetPixel(rgb.Width - 1, rgb.Height - 1) != rgb.GetPixel(rgb.Width - 1, rgb.Height - 1), "watermark not drawn");
});

Check("RasterImage.Draw renders shapes, gradients and vector text", () =>
{
    RasterCanvas? kept = null;
    var white = new RasterImage(160, 100, PixelFormat.Rgb24);
    white.Data.Fill(255);
    RasterImage drawn = white.Draw(canvas =>
    {
        kept = canvas;
        canvas.FillLinearGradient(0, 0, 160, 0, [new GradientStop(0, new RgbaColor(230, 240, 255)), new GradientStop(1, new RgbaColor(255, 230, 240))])
            .FillRadialGradient(130, 70, 25, [new GradientStop(0, new RgbaColor(255, 200, 0)), new GradientStop(1, new RgbaColor(255, 200, 0, 0))])
            .FillRectangle(5, 5, 30, 20, new RgbaColor(200, 0, 0))
            .DrawRectangle(40, 5, 30, 20, RgbaColor.Black, 2)
            .FillRoundedRectangle(75, 5, 30, 20, 6, new RgbaColor(0, 120, 0))
            .DrawRoundedRectangle(110, 5, 30, 20, 6, RgbaColor.Black, 1.5)
            .FillEllipse(20, 45, 14, 9, new RgbaColor(0, 0, 200, 180))
            .DrawEllipse(55, 45, 14, 9, RgbaColor.Black, 2)
            .FillPolygon([(80, 35), (100, 55), (60, 55)], new RgbaColor(120, 0, 120), FillRule.NonZero)
            .DrawPolygon([(110, 35), (130, 55), (90, 55)], RgbaColor.Black)
            .DrawLine(5, 60, 150, 62, new RgbaColor(0, 0, 0, 160), 2)
            .DrawPolyline([(5, 95), (25, 75), (45, 95)], RgbaColor.Black, 3)
            .DrawText("DocuNet AOT\nHello!", 50, 66, 14, RgbaColor.Black);
    });

    Require(drawn.GetPixel(20, 15) == new RgbaColor(200, 0, 0), "rectangle not filled");
    Require(CountDark(drawn) > 300, $"only {CountDark(drawn)} dark pixels");
    (double w, double h) = RasterCanvas.MeasureText("DocuNet AOT\nHello!", 14);
    Require(w > 60 && Math.Abs(h - 33.6) < 1e-9, $"measured {w}x{h}");
    try
    {
        kept!.Clear(RgbaColor.Black);
        Require(false, "a sealed canvas accepted a call");
    }
    catch (ObjectDisposedException)
    {
        // expected
    }

    using var png = new MemoryStream();
    registry.Encode(Document.FromRaster(drawn), DocumentFormat.Png, png);
    Require(png.Length > 0, "drawing did not encode");
    if (Environment.GetEnvironmentVariable("DOCUNET_SMOKE_DRAWING_PNG") is { Length: > 0 } path)
    {
        File.WriteAllBytes(path, png.ToArray());
    }
});

Check("extended pixel formats convert, resize and round-trip", () =>
{
    foreach (PixelFormat format in new[] { PixelFormat.Bgra32, PixelFormat.Bgr24, PixelFormat.GrayAlpha16, PixelFormat.Rgb48, PixelFormat.Rgba64, PixelFormat.Gray16 })
    {
        RasterImage image = rgba.ConvertTo(format);
        Require(image.Format == format && image.Stride == format.CalculateStride(image.Width), $"{format}: layout");
        foreach (PixelFormat target in Enum.GetValues<PixelFormat>())
        {
            Require(image.ConvertTo(target).Format == target, $"{format} -> {target}");
        }

        RasterImage resized = image.Resize(23, 17, ResizeFilter.Lanczos3).Rotate(15).GaussianBlur(1.2);
        Require(resized.Format == format, $"{format}: resize/rotate/blur changed the format");
        Require(image.ConvertTo(format.Is16Bit() ? PixelFormat.Rgba64 : PixelFormat.Rgba32).ConvertTo(format).ReadOnlyData.SequenceEqual(image.ReadOnlyData),
            $"{format}: widening round trip changed pixels");

        foreach (DocumentFormat codec in new[] { DocumentFormat.Png, DocumentFormat.Tiff })
        {
            using Document decoded = registry.Decode(new MemoryStream(Encode(Document.FromRaster(image), codec)));
            RasterImage page = decoded.Pages[0].RenderToRaster();
            RasterImage expected = image.ConvertTo(PixelFormat.Rgba32);
            RasterImage actual = page.ConvertTo(PixelFormat.Rgba32);
            for (int i = 0; i < expected.ReadOnlyData.Length; i++)
            {
                Require(Math.Abs(expected.ReadOnlyData[i] - actual.ReadOnlyData[i]) <= 1, $"{format} via {codec}: byte {i} differs");
            }
        }
    }

    // 16-bit precision: PNG keeps every bit when asked to.
    var deep = new RasterImage(300, 2, PixelFormat.Rgba64);
    for (int x = 0; x < 300; x++)
    {
        deep.SetPixel64(x, 0, new Rgba64Color((ushort)(x * 211), (ushort)(65535 - (x * 97)), (ushort)(x * 13), (ushort)(65535 - x)));
        deep.SetPixel64(x, 1, new Rgba64Color((ushort)(x * 7), (ushort)(x * 3), 1, 65535));
    }

    using var deepPng = new MemoryStream();
    new DocuNet.Imaging.Png.PngCodec().Encode(Document.FromRaster(deep), deepPng);
    using Document exact = new DocuNet.Imaging.Png.PngCodec { PreserveHighBitDepth = true }.Decode(new MemoryStream(deepPng.ToArray()));
    Require(exact.Pages[0].RenderToRaster().ReadOnlyData.SequenceEqual(deep.ReadOnlyData), "16-bit PNG did not round-trip exactly");

    // 1000 and 1003 are the same 8-bit level: a 16-bit bilinear upscale interpolates between them.
    var ramp = new RasterImage(2, 1, PixelFormat.Gray16);
    ramp.SetPixel64(0, 0, new Rgba64Color(1000, 1000, 1000));
    ramp.SetPixel64(1, 0, new Rgba64Color(1003, 1003, 1003));
    RasterImage up = ramp.Resize(4, 1, ResizeFilter.Bilinear);
    ushort[] values = [up.GetPixel64(0, 0).R, up.GetPixel64(1, 0).R, up.GetPixel64(2, 0).R, up.GetPixel64(3, 0).R];
    Require(values.SequenceEqual(new ushort[] { 1000, 1001, 1002, 1003 }), $"16-bit resize gave {string.Join(",", values)}");
});

Check("color space conversions and CIEDE2000", () =>
{
    var red = new RgbaColor(255, 0, 0);
    CieLabColor lab = ColorSpaceConverter.ToCieLab(red);
    Require(Math.Abs(lab.L - 53.2408) < 1e-3 && Math.Abs(lab.A - 80.0925) < 1e-3 && Math.Abs(lab.B - 67.2032) < 1e-3, $"red Lab {lab}");
    Require(ColorSpaceConverter.ToRgba(lab) == red, "Lab round trip");
    Require(ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToHsl(red)) == red, "HSL round trip");
    Require(ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToHsv(red)) == red, "HSV round trip");
    Require(ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCmyk(red)) == red, "CMYK round trip");
    Require(ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToYCbCr(red)) == red, "YCbCr round trip");
    Require(ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCieLch(red)) == red, "LCh round trip");
    var wide = new Rgba64Color(12345, 54321, 999, 40000);
    Require(ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToCieLab(wide), wide.A) == wide, "16-bit Lab round trip");

    // Sharma, Wu & Dalal (2005) test pairs 1, 17 and 34.
    double d1 = ColorSpaceConverter.DeltaE2000(new CieLabColor(50, 2.6772, -79.7751), new CieLabColor(50, 0, -82.7485));
    double d17 = ColorSpaceConverter.DeltaE2000(new CieLabColor(50, 2.5, 0), new CieLabColor(73, 25, -18));
    double d34 = ColorSpaceConverter.DeltaE2000(new CieLabColor(2.0776, 0.0795, -1.1350), new CieLabColor(0.9033, -0.0636, -0.5514));
    Require(Math.Abs(d1 - 2.0425) < 1e-4 && Math.Abs(d17 - 27.1492) < 1e-4 && Math.Abs(d34 - 0.9082) < 1e-4, $"CIEDE2000 {d1} {d17} {d34}");
    Require(Math.Abs(ColorSpaceConverter.DeltaE76(new CieLabColor(50, 0, 0), new CieLabColor(53, 4, 0)) - 5) < 1e-12, "DeltaE76");
});

Check("RasterImage.Mutate runs in-place chains bit-identically", () =>
{
    RasterImage expected = rgba.Brightness(1.1).Invert().Flip(FlipMode.Horizontal).Resize(20, 12, ResizeFilter.Bicubic);
    RasterImage actual = rgba.Mutate(m => m.Brightness(1.1).Invert().Flip(FlipMode.Horizontal).Resize(20, 12, ResizeFilter.Bicubic));
    Require(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), "Mutate diverged from immutable chain");
    Require(rgba.ConvertTo(PixelFormat.Bgra32).ConvertTo(PixelFormat.Rgba32).ReadOnlyData.SequenceEqual(rgba.ReadOnlyData), "SIMD BGRA round trip failed");
});

Check("limits are enforced", () =>
{
    try
    {
        PdfDocument.Open(new MemoryStream(generated), maxInputBytes: 10).Dispose();
        Require(false, "the input limit was not enforced");
    }
    catch (ImageCodecException ex) when (ex.IsLimitExceeded)
    {
        // expected
    }
});

foreach (string failure in failures)
{
    await Console.Error.WriteLineAsync($"FAIL: {failure}");
}

await Console.Out.WriteLineAsync(failures.Count == 0 ? "AOT smoke test passed." : $"AOT smoke test failed: {failures.Count} check(s).");
return failures.Count == 0 ? 0 : 1;

void Check(string name, Action check)
{
    try
    {
        check();
        Console.WriteLine($"ok   {name}");
    }
    catch (Exception ex)
    {
        failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
    }
}

byte[] Encode(Document document, DocumentFormat format)
{
    using var output = new MemoryStream();
    registry.Encode(document, format, output);
    return output.ToArray();
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static RasterImage Gradient(int width, int height, PixelFormat format)
{
    var image = new RasterImage(width, height, format, 96, 96);
    for (int y = 0; y < height; y++)
    {
        for (int x = 0; x < width; x++)
        {
            image.SetPixel(x, y, new RgbaColor((byte)(x * 255 / width), (byte)(y * 255 / height), (byte)((x + y) * 7), (byte)(255 - (x * 3))));
        }
    }

    return image;
}

// A 24x16 four-component baseline JPEG of uniform planes with an Adobe APP14 segment, spliced from four grayscale JPEGs
// of the built-in encoder (which writes no CMYK): their shared quantization table, one frame header for four components,
// and one non-interleaved scan per plane, each with its own Huffman tables.
static byte[] CmykJpeg(byte[] samples, byte adobeTransform)
{
    List<byte> header = [0xFF, 0xD8, 0xFF, 0xEE, 0x00, 0x0E, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, adobeTransform];
    var scans = new List<byte>();
    for (int i = 0; i < samples.Length; i++)
    {
        var plane = new RasterImage(24, 16, PixelFormat.Gray8);
        plane.Data.Fill(samples[i]);
        using var output = new MemoryStream();
        new JpegCodec().Encode(Document.FromRaster(plane), output, new EncodeOptions { Quality = 100 });
        byte[] gray = output.ToArray();

        int pos = 2;
        while (gray[pos + 1] != 0xD9)
        {
            byte marker = gray[pos + 1];
            int end = pos + 2 + ((gray[pos + 2] << 8) | gray[pos + 3]);
            while (marker == 0xDA && (gray[end] != 0xFF || gray[end + 1] is 0x00 or (>= 0xD0 and <= 0xD7)))
            {
                end++; // the entropy-coded data
            }

            byte[] segment = gray[pos..end];
            switch (marker)
            {
                case 0xC0 when i == 0:
                    header.AddRange([0xFF, 0xC0, 0x00, (byte)(8 + (3 * samples.Length)), .. segment[4..9], (byte)samples.Length]);
                    for (int c = 1; c <= samples.Length; c++)
                    {
                        header.AddRange([(byte)c, 0x11, 0]);
                    }

                    break;
                case 0xDB when i == 0:
                    header.AddRange(segment);
                    break;
                case 0xC4:
                    scans.AddRange(segment);
                    break;
                case 0xDA:
                    segment[5] = (byte)(i + 1); // the component of this scan
                    scans.AddRange(segment);
                    break;
            }

            pos = end;
        }
    }

    return [.. header, .. scans, 0xFF, 0xD9];
}

static int CountDark(RasterImage image)
{
    int count = 0;
    for (int y = 0; y < image.Height; y++)
    {
        for (int x = 0; x < image.Width; x++)
        {
            RgbaColor c = image.GetPixel(x, y);
            count += c.R < 128 && c.G < 128 && c.B < 128 ? 1 : 0;
        }
    }

    return count;
}
