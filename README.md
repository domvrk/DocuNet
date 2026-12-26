<img src="https://raw.githubusercontent.com/domvrk/DocuNet/main/assets/icon.svg" width="64" height="64" alt="DocuNet">

# DocuNet

A pure managed C# (`.NET 10+`), zero-dependency, **Native AOT–compatible** library for reading, writing, rendering, merging, and converting PDFs and raster images, including **HTML-to-PDF** conversion.

- **Zero native or third-party runtime dependencies** — runs identically on Linux, Windows, and macOS.
- **Native AOT & trim safe** — explicit codec registration with zero reflection.
- **Async & streaming I/O** — works with non-seekable and async-only streams (ASP.NET Core, cloud blob storage) with per-page memory bounding.
- **HTML to PDF** — a built-in managed HTML/CSS layout engine (no browser, no external process) for reports, invoices, and other documents.
- **Built-in resource limits** — configurable bounds on input size, dimensions, pixel buffers, and page counts.

---

## Packages

Requires **.NET 10 or later** (`net10.0`, compatible with .NET 10, .NET 11, and newer runtimes).

| Package | What's Included |
|---|---|
| `DocuNet.Pdf` | PDF parsing, rendering, image extraction, creation, HTML-to-PDF conversion, lossless merging, and `PdfCodec` (includes `Imaging` & `Core`) |
| `DocuNet.Imaging` | PNG, JPEG, Multi-Page TIFF (incl. CCITT Group 3 & Group 4 fax), BMP, animated GIF, WebP (lossless & lossy, still & animated), and ICC color management (includes `Core`) |
| `DocuNet.Core` | Shared types (`RasterImage`, `Document`, `DocumentPage`, `CodecRegistry`) |

```bash
# Full PDF + image support
dotnet add package DocuNet.Pdf

# Images only (no PDF)
dotnet add package DocuNet.Imaging
```

---

## Supported Formats

| Format | Read | Write | Highlights |
|---|---|---|---|
| **PDF** | Yes | Yes | PDF 1.4/1.5+, strict & lenient modes, 2D rendering, image extraction (incl. CCITT Group 3 & 4 fax), text/vector/image generation, lossless merge |
| **PNG** | Yes | Yes | `Rgba32`, `Rgb24`, `Gray8`, `Mono1`, native 16-bit (`Rgba64`, `Rgb48`, `Gray16`; opt-in full-precision decode) and gray + alpha (`GrayAlpha16`) write, Adam7 interlacing, DPI, embedded ICC profiles, EXIF (`eXIf`) & XMP (`iTXt`) |
| **JPEG** | Yes | Yes | 8-bit Baseline, Extended Sequential & Progressive decode, incl. CMYK & YCCK (converted to `Rgb24`); Baseline or Progressive JFIF encode with quality, chroma subsampling & DPI; ICC profiles, EXIF & XMP (`APP1`) |
| **TIFF** | Yes | Yes | Multi-page, native 16-bit and gray + alpha write, Uncompressed, PackBits, LZW, Deflate, CCITT fax (Modified Huffman RLE, Group 3 1D/2D, Group 4), lazy page decoding, forward-only streaming write, `Orientation` & XMP tags |
| **BMP** | Yes | Yes | 1/4/8/16/24/32-bit decode; `Rgb24`, `Gray8`, `Mono1`, and alpha-preserving `Rgba32` encode (`Bgra32`/`Bgr24` rows are written as stored) |
| **GIF** | Yes | Yes | GIF87a & GIF89a, still and animated: every frame as a complete `Rgba32` page with its delay and disposal method, repeat count, interlacing, transparency; exact palettes up to 256 colors, otherwise color reduction with optional dithering |
| **WebP** | Yes | Yes | Lossless (VP8L: every transform, color cache, LZ77) and lossy (VP8 key frames, decoded bit-exactly as libwebp with fancy upsampling) incl. `ALPH` alpha, still and animated (`ANIM`/`ANMF` composited to complete `Rgba32` frames with delay, disposal and loop count); lossless encode of every pixel format, animations from multi-page documents; ICC (`ICCP`), EXIF & XMP via `VP8X` |
| **HTML** | Yes (to PDF) | — | HTML5-style lenient parsing, CSS cascade (`<style>`, inline styles, `@page`, `@media print`), text, lists, tables with repeating headers, `data:` images, automatic and forced page breaks |

---

## Quick Start

### Convert Between Formats

```csharp
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging;
using DocuNet.Pdf;

var registry = new CodecRegistry()
    .RegisterDefaultImageCodecs()
    .RegisterPdfCodec();

// Convert a multi-page TIFF to a multi-page PDF
using (var input = File.OpenRead("scan.tif"))
using (var output = File.Create("scan.pdf"))
{
    registry.Convert(input, output, DocumentFormat.Pdf);
}

// Render page 1 of a PDF to PNG at 150 DPI
using (var input = File.OpenRead("document.pdf"))
using (var output = File.Create("page1.png"))
{
    registry.Convert(
        input,
        output,
        DocumentFormat.Png,
        decodeOptions: new DecodeOptions { StartPage = 0, PageCount = 1 },
        encodeOptions: new EncodeOptions { RenderDpi = 150.0 });
}
```

Every conversion method also has an async counterpart (`ConvertAsync`, `DecodeAsync`, `EncodeAsync`) that performs no synchronous I/O on caller streams while decoding or encoding, with one exception: a PDF or TIFF in a seekable `MemoryStream` or `FileStream` is read in place, synchronously, and only as far as it is needed (async-only streams, such as a request body, are buffered with asynchronous reads first). Cancelling the token also stops the CPU work of the image codecs partway through a page:

```csharp
await registry.ConvertAsync(request.Body, response.Body, DocumentFormat.Tiff, cancellationToken: ct);
```

### Identify a File Without Decoding It

`Identify` reads the format, page count and the first page's size, resolution and pixel format from the file's headers. No pixels are decompressed and no PDF page is rendered:

```csharp
DocumentInfo info = registry.Identify(stream);
Console.WriteLine($"{info.Format}: {info.PageCount} page(s), {info.Width}x{info.Height} @ {info.DpiX} DPI, {info.PixelFormat}");
Console.WriteLine($"EXIF orientation: {info.Orientation}"); // JPEG/PNG EXIF or TIFF Orientation tag; null when absent

// Asynchronously, also from async-only streams (a network upload, for example):
DocumentInfo upload = await registry.IdentifyAsync(request.Body, ct);
```

A seekable stream is put back where it started, ready for `Decode`. PDF pages have no pixels of their own: `WidthPoints`/`HeightPoints` give the page size, `Width`/`Height` the same at 72 DPI, and `PixelFormat` is `null`. For PNG, JPEG, and BMP only the headers are read from the stream; a GIF is walked to its end to count the frames, skipping their compressed data; a WebP's chunks are walked the same way (to count animation frames and find an `EXIF` chunk, which libwebp writes after the image); TIFF and PDF need random access, so inputs that cannot be read in place are copied first, as for `Decode` (`IdentifyAsync` first looks at the end and the start of a seekable stream of 128 MiB or more, and does not copy it when the TIFF directories, or the PDF cross-reference data and page tree, are all there). Only the headers are checked, so an identified file can still fail to decode.

Two details that only the pixels, or data after them, reveal can differ from what `Decode` returns:

- **WebP `PixelFormat`** follows the alpha flags in the headers, which are only a hint: a lossless still image whose header claims no alpha is decoded to `Rgba32` when its pixels do use it, although `Identify` says `Rgb24`.
- **PNG `Orientation`** comes from an `eXIf` chunk before the image data (`IDAT`). The PNG specification also allows that chunk after it; `Decode` reads it there, `Identify` reports `null`.

### Write Progressive JPEGs

```csharp
using DocuNet.Imaging.Jpeg;

var jpeg = new JpegCodec(encoderOptions: new JpegEncoderOptions
{
    Progressive = true, // default: false (baseline)
    ChromaSubsampling = JpegChromaSubsampling.Yuv420,
});
jpeg.Encode(document, output, new EncodeOptions { Quality = 85 });
```

Progressive files decode to exactly the same pixels as baseline ones of the same quality and are usually smaller. Reading or writing one takes more memory, because all DCT coefficients are held until the last scan; `ImageDecodeLimits` bounds them when reading.

### Read & Write Animated GIFs

Every frame of a GIF becomes a page holding the complete image shown for that frame (sub-frames, transparency and disposal methods are applied). The timing is in `DocumentPage.FrameMetadata`, the repeat count in `Document.Animation`; both survive `Rotate` and `Transform`:

```csharp
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Gif;

using Document gif = registry.Decode(File.OpenRead("animation.gif"));
foreach (DocumentPage frame in gif.Pages)
{
    Console.WriteLine($"{frame.FrameMetadata?.Delay.TotalMilliseconds} ms, {frame.FrameMetadata?.DisposalMethod}");
}

// Resize the animation, keeping its timing
using Document small = gif.Transform(image => image.ResizeToFit(200, 200));
using (var output = File.Create("small.gif"))
{
    registry.Encode(small, DocumentFormat.Gif, output);
}

// Build one from images: 250 ms per frame, repeated twice after the first play
var timing = new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(250) };
var animation = new Document(
    images.Select(image => DocumentPage.FromRaster(image, timing)),
    DocumentFormat.Unknown, backingResource: null, new AnimationMetadata { RepeatCount = 2 });
var codec = new GifCodec(encoderOptions: new GifEncoderOptions { Dither = DitherMode.None }); // default: FloydSteinberg
using (var output = File.Create("built.gif"))
{
    codec.Encode(animation, output);
}
```

Pages with up to 256 colors are stored exactly; others are reduced to 256 colors each. Encoding any multi-page document (a PDF or TIFF, for example) to GIF writes one frame per page, 100 ms each and looping unless `GifEncoderOptions` says otherwise (`DefaultFrameDelay`, `RepeatCount`, or `PlayOnce = true` to stop at the last frame).

### Read & Write WebP

`WebpCodec` (registered by `RegisterDefaultImageCodecs`, `.webp`, `image/webp`) decodes lossless, lossy, lossy with
alpha, and animated WebP files, and encodes losslessly:

```csharp
using DocuNet.Imaging.Webp;

using Document photo = registry.Decode(File.OpenRead("photo.webp"));     // Rgb24, or Rgba32 with alpha
RasterImage small = photo.Pages[0].RenderToRaster().Resize(320, 240);
using (var output = File.Create("small.webp"))
    registry.Encode(Document.FromRaster(small), DocumentFormat.WebP, output); // lossless VP8L

using Document gif = registry.Decode(File.OpenRead("animation.gif"));
using (var output = File.Create("animation.webp"))
    registry.Encode(gif, DocumentFormat.WebP, output);                   // one ANMF frame per page, timing and loop count kept
```

Lossy images decode to the same pixels as libwebp (the reference files under `test-data/webp` are checked against
libwebp's own output). Animated files decode like GIFs: each page is the whole canvas after its frame was blended and
disposed of, with `DocumentPage.FrameMetadata` (delay, `None` or `RestoreToBackground`) and `Document.Animation` (null
when the file plays once). The encoder is lossless only (`EncodeOptions.Quality` is ignored): a palette for up to 256
colors, otherwise subtract-green and spatial prediction, LZ77 with 2D distances and a color cache. Alpha is kept when
the page's format has a non-opaque alpha channel; grayscale is stored as RGB and 16-bit samples
are rounded to 8 bits (`(v + 128) / 257`, not truncated to their high byte). Pages of an animation smaller than the
largest are padded with transparent pixels to the canvas size, so nothing of an earlier, larger frame shows through.
A page with an RGB ICC profile, EXIF or XMP is written in the extended (`VP8X`) format with those chunks.

### Convert a Multi-Page TIFF (or PDF) to One PNG per Page

`Convert` to a single-image format (PNG, JPEG, BMP) writes only the first page. `ConvertPages` writes every page to
its own stream, rendering one page at a time; each stream the factory opens is disposed after its page (pass
`leaveOpen: true` to keep them open):

```csharp
using (var input = File.OpenRead("fax.tif"))
{
    int pages = registry.ConvertPages(input, DocumentFormat.Png, i => File.Create($"fax-page{i + 1}.png"));
}

// Or from an already decoded document, asynchronously:
using Document doc = await registry.DecodeAsync(request.Body, cancellationToken: ct);
await registry.EncodePagesAsync(doc, DocumentFormat.Png, i => File.Create($"page{i + 1}.png"), cancellationToken: ct);
```

### Rotate a TIFF or PNG Without Converting It

`Rotate` sniffs the input, rotates every page clockwise by 90°, 180° or 270°, and writes it back in the **same**
format (a TIFF stays a multi-page TIFF, a PNG stays a PNG, with DPI swapped for quarter turns and ICC profiles kept).
`RotatePage` turns a single page:

```csharp
using DocuNet.Core.Imaging;

using (var input = File.OpenRead("scan.tif"))
using (var output = File.Create("scan-rotated.tif"))
{
    registry.Rotate(input, output, RotationAngle.Clockwise90);
}

await registry.RotatePageAsync(request.Body, response.Body, pageIndex: 2, RotationAngle.Clockwise180, cancellationToken: ct);
```

The output is encoded by the codec registered for the input's format, so register e.g.
`new TiffCodec(compression: TiffCompression.CcittGroup4)` to keep fax TIFFs bilevel-compressed.

`Flip` / `FlipAsync` mirror every page horizontally or vertically the same way (`Document.Flip`, `DocumentPage.Flip`
and `RasterImage.Flip` work in memory; lazily decoded pages stay lazy):

```csharp
registry.Flip(input, output, FlipMode.Horizontal);
RasterImage mirrored = image.Flip(FlipMode.Vertical);
```

### EXIF / XMP Metadata & Auto-Orientation

Cameras often store pixels sideways and record how to display them in the EXIF `Orientation` tag. JPEG (`APP1`),
PNG (`eXIf`, `iTXt`), WebP (`EXIF`, `XMP `) and TIFF (tags 274 and 700) metadata is decoded into `RasterImage` and written back on encode:
`ExifProfile` holds the raw EXIF (a TIFF structure, without the JPEG `"Exif\0\0"` prefix), `XmpProfile` the XMP
packet, and `Orientation` the parsed `ExifOrientation` (1–8), read safely from little- or big-endian EXIF.

`AutoOrient` applies the orientation to the pixels (rotating and/or flipping, swapping DPI for orientations 5–8) and
resets the tag to `TopLeft` (1), so the result looks the same in every viewer and is never rotated twice.
Formats that cannot store the tag get upright output by themselves: BMP files, PDF image pages (`AddImagePage` and
conversion to PDF; `AddJpegPage` turns the page's placement matrix instead and embeds the JPEG bytes untouched) and HTML
`<img>` elements (as `image-orientation: from-image` does in browsers):

```csharp
using DocuNet.Core.Imaging;

RasterImage upright = photo.AutoOrient();          // upright pixels, Orientation == ExifOrientation.TopLeft
using Document doc = registry.Decode(File.OpenRead("photo.jpg")).AutoOrient();

using (var input = File.OpenRead("photo.jpg"))
using (var output = File.Create("photo-upright.jpg"))
{
    registry.AutoOrient(input, output);            // or AutoOrientAsync; same format in and out
}

RasterImage tagged = photo
    .WithOrientation(ExifOrientation.RightTop)     // edit (or create) the EXIF Orientation tag only
    .WithXmpProfile(xmpBytes);                     // WithExifProfile / WithoutExifProfile / WithoutXmpProfile too
bool ok = ExifMetadata.TryGetOrientation(exifBytes, out ExifOrientation orientation); // never throws
```

`ExifProfile` reads and writes typed EXIF tags in IFD0, the Exif SubIFD and the GPS SubIFD (all twelve TIFF data
types, scalar or array, little- or big-endian). `TryParse` never throws: it rejects a bad header or a truncated IFD0
(including a missing next-IFD pointer) and skips individual entries with unknown types, a zero count, out-of-range
offsets or duplicate tags, as well as sub-IFD pointers that loop back. Values are copied in and out, so callers cannot
mutate a profile through an array. `ToByteArray()` writes a canonical, word-aligned TIFF structure (ASCII values as
UTF-8 with one NUL; read back as UTF-8, or Latin-1 when not valid UTF-8). IFD1 thumbnails and the Interoperability IFD
are not kept.

```csharp
var exif = new ExifProfile(bigEndian: false)
    .SetString(ExifTag.Make, "Acme")
    .SetUInt16(ExifTag.Orientation, (ushort)ExifOrientation.RightTop)
    .SetRational(ExifTag.ExposureTime, new ExifRational(1, 250))
    .SetGpsCoordinates(39.7392, -104.9903);                     // N/S + E/W refs, D/M/S rationals, GPSVersionID
RasterImage withExif = photo.WithExifProfile(exif);              // serialized into RasterImage.ExifProfile

if (withExif.TryGetExifProfile(out ExifProfile? parsed)          // or ExifProfile.TryParse(bytes, out ...)
    && parsed!.TryGetGpsCoordinates(out double lat, out double lon))
{
    Console.WriteLine($"{lat}, {lon}");
}
```

EXIF and XMP survive `Resize`, `Crop`, `Trim`, `EntropyCrop`, `Pad`, `PadBorders`, `Skew`, `Transform`, `WithResolution`, `Resample` and `ConvertTo`; `Rotate`, `Deskew` (when it rotates), `Flip` and
`AutoOrient` keep them but reset the orientation to 1, because they store the pixels reoriented (`Rotate` turns the
stored pixels, so call `AutoOrient` first to turn the image as it is displayed). `Strip()` drops ICC, EXIF and XMP.
Their size is bounded by `ImageDecodeLimits.MaxExifProfileBytes` and `MaxXmpProfileBytes` (4 MiB each by default;
larger metadata is ignored; a TIFF `Orientation` tag counts as the 26-byte EXIF profile it is exposed as). A JPEG segment holds at most 64 KiB, so larger EXIF or XMP is left out when encoding JPEG;
TIFF output keeps only the orientation and XMP of an EXIF profile.

### Resize, Crop, Trim & Transform Images

`RasterImage` has operations that each return a new image (keeping format, DPI, ICC profile and EXIF/XMP
metadata unless the operation changes them), so they chain:

```csharp
using DocuNet.Core.Imaging;

RasterImage thumbnail = scan
    .Trim(fuzzPercent: 5)                          // remove the uniform border within 5% color tolerance
    .Crop(0, 0, 1200, 900)                         // extract a 1200x900 region from (0, 0)
    .ResizeToFit(400, 400, ResizeFilter.Lanczos3)  // fit inside 400x400 (aspect kept, no upscaling by default)
    .Resample(150)                                 // rescale pixels to 150 DPI, keeping ~same physical size
    .Strip();                                      // drop embedded ICC, EXIF and XMP metadata

RasterImage half = photo.Resize(0.5, ResizeFilter.Bicubic);  // or Resize(width, height, filter)
RasterImage tagged = photo.WithResolution(300);              // set 300 DPI metadata only, pixels untouched
RasterImage fax = photo.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);
```

Filters are `NearestNeighbor`, `Bilinear`, `Bicubic` (Catmull-Rom), `Lanczos3` (default) and `Box` (area averaging);
downscaling is anti-aliased and `Rgba32` is resampled in premultiplied alpha, so transparent edges do not halo.

`Resize(ResizeOptions)` maps an image onto a box with a `ResizeMode`: `Stretch` (exact size), `Max` (fit inside),
`Min` (cover without cropping), `Crop` (aspect fill, cropped at the `Anchor`), `Pad` (letterbox with `PadColor`) or
`BoxPad` (no scaling: pad smaller axes, crop larger ones). For `Stretch`, `Max` and `Min` one side may be 0 to derive
it from the aspect ratio, and `AllowUpscale = false` stops `Max`, `Min`, `Crop` and `Pad` from enlarging small images.
`Pad` and `PadBorders` grow the canvas without resampling (any `Mono1` bit offset works). The default fill color is
transparent for every format with alpha (`Rgba32`, `Bgra32`, `GrayAlpha16`, `Rgba64`) and white otherwise:

```csharp
RasterImage square = photo.Resize(new ResizeOptions { Width = 256, Height = 256, Mode = ResizeMode.Crop, Anchor = AnchorPosition.Top });
RasterImage boxed = photo.Resize(new ResizeOptions { Width = 800, Height = 600, Mode = ResizeMode.Pad, PadColor = RgbaColor.Black });
RasterImage wide = photo.Resize(new ResizeOptions { Width = 1024 });          // height from the aspect ratio
RasterImage canvas = photo.Pad(1200, 1200, AnchorPosition.BottomRight);       // place on a larger canvas
RasterImage framed = scan.PadBorders(left: 50, top: 20, right: 50, bottom: 80, RgbaColor.White);
```

Geometric transforms resample by inverse mapping with `NearestNeighbor`, `Bilinear`, `Bicubic` or `Lanczos3`
(premultiplied alpha, anti-aliased edges, kernels widened where the transform shrinks), filling uncovered areas with a
background color. `Rotate(double)` turns by any clockwise angle (exact multiples of 90° use the lossless quarter turn)
and by default expands the canvas to the rotated bounding box; it resets the EXIF/XMP orientation like
`Rotate(RotationAngle)`. `Skew` shears, and `Transform` applies any `AffineTransform` or `ProjectiveTransform`
(source point p lands at `transform(p)` in the output):

```csharp
RasterImage tilted = scan.Rotate(7.5);                                    // Bicubic, canvas expanded, white/transparent fill
RasterImage cropped = scan.Rotate(-3, ResizeFilter.Lanczos3, RgbaColor.White, expandCanvas: false);
RasterImage italic = text.Skew(degreesX: 12, degreesY: 0);

// Rectify a photographed page: its four corners in the photo -> the corners of an A4-ish 1240x1754 output.
ProjectiveTransform rectify = ProjectiveTransform.FromQuad(
    (412, 160), (2810, 305), (2950, 3620), (230, 3480),       // top-left, top-right, bottom-right, bottom-left in the photo
    (0, 0), (1240, 0), (1240, 1754), (0, 1754));
RasterImage page = photo.Transform(rectify, 1240, 1754, ResizeFilter.Lanczos3);

AffineTransform turn = AffineTransform.CreateRotation(30, centerX: 200, centerY: 150).Then(AffineTransform.CreateScale(0.5));
RasterImage small = photo.Transform(turn, 300, 250);
```

For scanned documents, `DetectSkewAngle` estimates the skew of text lines (projection-profile variance on a reduced,
Otsu-binarized copy, searched coarse to fine within ±`maxAngleDegrees`) and returns the clockwise correction;
`Deskew` applies it when it is at least `minAngleThreshold`. `EntropyCrop` trims low-energy borders (scanner noise,
paper grain) by cropping to the pixels whose Sobel edge strength reaches a fraction of the strongest edge:

```csharp
double angle = scan.DetectSkewAngle(maxAngleDegrees: 10);   // e.g. -2.3: rotate 2.3° counter-clockwise to straighten
RasterImage clean = scan.Deskew().EntropyCrop(threshold: 0.5);
```

`Document.Transform` applies any image pipeline to every page (`TransformPage` to one). Lazily decoded PDF and TIFF
pages stay lazy and are transformed one page at a time as they are encoded:

```csharp
using Document doc = registry.Decode(File.OpenRead("scans.tif"));
using Document small = doc.Transform(page => page.Trim().ResizeToFit(1700, 2200).ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg));

using var output = File.Create("scans-small.tif");
registry.Encode(small, DocumentFormat.Tiff, output); // keep `doc` undisposed until the transformed pages are encoded
```

### Color Adjustments, Filters, Binarization & Dithering

Color and tone adjustments, spatial filters and thresholding are `RasterImage` methods too: each returns a new image
in the same pixel format (binarization returns `Mono1`), keeps DPI and EXIF/XMP metadata (and the ICC profile, except
when an RGB image is binarized), and zeroes the `Mono1` row padding.

```csharp
// Color matrices (5x4: RGBA + translation in [0, 1]) compose with Then / *; the shortcuts build and apply one.
RasterImage warm = photo.Brightness(1.1).Contrast(1.2).Saturation(0.8).Hue(-10);   // 1.0 = unchanged
RasterImage faded = photo.ApplyColorMatrix(ColorMatrix.CreateSepia(0.6).Then(ColorMatrix.CreateOpacity(0.9)));
RasterImage mono = photo.Grayscale(GrayscaleMode.Bt709);   // also Invert, Lightness, Opacity, Sepia

// 256-entry lookup-table tone curves.
RasterImage brighter = scan.Gamma(1.8);                    // out = in^(1/gamma)
RasterImage cleaned = scan.Levels(inputBlack: 30, inputWhite: 220, gamma: 1.2);
RasterImage spread = scan.HistogramEqualize();             // global CDF of the gray level; alpha kept

// Spatial filters: clamp-to-edge borders, Rgba32 in premultiplied alpha (no halos at transparent edges).
RasterImage soft = photo.GaussianBlur(sigma: 2.0);         // separable, radius ceil(3 sigma)
RasterImage box = photo.BoxBlur(radius: 3);                // exact integer sliding sums, O(1) per pixel
RasterImage crisp = scan.UnsharpMask(sigma: 1.0, amount: 0.8, threshold: 4);  // or GaussianSharpen
RasterImage edges = photo.EdgeDetection(EdgeDetectorMode.Sobel);              // Prewitt, Scharr, Laplacian
RasterImage censored = photo.Pixelate(blockSize: 12);
RasterImage framed = photo.Vignette(RgbaColor.Black, radiusX: 0.6, radiusY: 0.6);
RasterImage emboss = photo.Convolve([-2, -1, 0, -1, 1, 1, 0, 1, 2], kernelWidth: 3, kernelHeight: 3);
```

`Binarize` converts to `Mono1` with a global threshold (`Fixed`, or `Otsu`, the default, via
`ComputeOtsuThreshold()`) or an adaptive one computed per pixel over a `windowSize` × `windowSize` neighborhood with
64-bit integral sums (O(1) per pixel). Adaptive thresholds keep text legible on shaded or unevenly lit scans, where any
single global threshold fails:

- `Bradley`: a pixel is black when it is more than `sensitivity` (in (0, 1), typically 0.1–0.2) darker than its local mean.
- `Sauvola`: threshold `mean × (1 + k × (stdDev / 128 − 1))` with `k = sensitivity` (≥ 0, typically 0.2–0.5).

```csharp
RasterImage fax = scan.Binarize();                                                        // Otsu
RasterImage shaded = phonePhoto.Binarize(ThresholdMode.Sauvola, windowSize: 31, sensitivity: 0.3);
RasterImage local = scan.Binarize(ThresholdMode.Bradley, windowSize: 41, sensitivity: 0.15);
```

`ConvertTo(PixelFormat.Mono1, DitherMode)` dithers instead of thresholding: error diffusion with `FloydSteinberg`,
`Atkinson` (passes on only 3/4 of the error: crisper, more contrast), `JarvisJudiceNinke` or `Stucki` (12 neighbors,
smoother), or ordered dithering with the `Bayer4x4` / `Bayer8x8` matrices. Solid white always stays exact, and solid
black stays exact for any positive threshold (`monoThreshold > 0`).
The GIF encoder accepts every `DitherMode` (`GifEncoderOptions.Dither`) when it has to reduce a page to 256 colors.

### Pixel Formats & Color Spaces

`RasterImage` supports ten `PixelFormat`s. The original four keep their values (`Rgba32 = 0`, `Rgb24 = 1`,
`Gray8 = 2`, `Mono1 = 3`); six were added after them:

| Format | Bits | Layout |
|---|---|---|
| `Bgra32` / `Bgr24` | 32 / 24 | 8-bit channels in B, G, R(, A) order (Windows / GDI layout) |
| `GrayAlpha16` | 16 | 8-bit gray, then 8-bit straight alpha |
| `Rgba64` / `Rgb48` / `Gray16` | 64 / 48 / 16 | 16-bit little-endian channels |

`GetBitsPerPixel()`, `CalculateStride(width)`, `CalculateBufferSize(width, height)`, `Is16Bit()`, `HasAlpha()` and
`IsGrayFamily()` describe each format. `ConvertTo` converts between any two formats. Widening is exact (`v × 257`) and
narrowing rounds (`(v + 128) / 257`). Gray uses the integer BT.601 luma at the precision of the wider side. Alpha is
kept when both formats have it. An ICC profile is kept when both formats are gray or both are RGB.

Every operation works on every format and keeps it. 16-bit images keep their full precision through resizing,
rotation, warps, filters, color adjustments, `DrawImage` and `Draw`. `GetPixel64`/`SetPixel64` read and write
`Rgba64Color` values (`FromRgbaColor`/`ToRgbaColor`/`ToGray16`).

```csharp
RasterImage deep = scan.ConvertTo(PixelFormat.Rgb48).Levels(12, 240).Resize(2000, 1500);   // no 8-bit banding
deep.SetPixel64(0, 0, new Rgba64Color(65535, 32768, 1));

var png = new PngCodec { PreserveHighBitDepth = true };   // decode 16-bit PNGs to Gray16 / Rgb48 / Rgba64
```

PNG and TIFF write 16-bit and gray + alpha natively. BMP writes `Bgra32`/`Bgr24` rows as stored. JPEG, GIF, WebP and PDF
reduce other formats to their 8-bit equivalents. By default, 16-bit PNGs still decode to 8 bits (the high byte of each
sample), as before.

`ColorSpaceConverter` converts `RgbaColor` and `Rgba64Color` to and from these color types:
- `LinearRgbColor`
- `HslColor`, `HsvColor`
- `CmykColor` (naive, K = 1 − max)
- `CieXyzColor` (D65)
- `CieLabColor`, `CieLchColor`
- `YCbCrColor` (full-range JFIF / BT.601, on a 0–255 scale)

It also computes the ΔE*76 and CIEDE2000 color differences. CIEDE2000 matches the test data of Sharma, Wu & Dalal
(2005).

```csharp
CieLabColor a = ColorSpaceConverter.ToCieLab(new RgbaColor(200, 30, 40));
CieLabColor b = ColorSpaceConverter.ToCieLab(new RgbaColor(205, 28, 45));
double deltaE = ColorSpaceConverter.DeltaE2000(a, b);          // ~1.51: barely perceptible
RgbaColor pastel = ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToHsl(new RgbaColor(200, 30, 40)) with { L = 0.8 });
```

### In-Place Mutation Pipeline (`Mutate`) & Performance

`RasterImage.Mutate` runs a fluent sequence of transforms on a single working copy: color adjustments, LUTs, inversion,
flips, compositing and 2D drawing (`Brightness`, `Contrast`, `Gamma`, `Levels`, `Invert`, `Flip`, `DrawImage`, `Draw`, …)
execute in place without allocating intermediate images, while operations that change dimensions, format or require a
separate buffer (such as `Resize`, `Crop`, `Rotate`, `GaussianBlur`, `HistogramEqualize` and `ConvertTo`) swap the
working image seamlessly. Visible pixels match chaining the immutable methods (with `Mono1` row padding normalized to
zero), and the source image is never modified.

```csharp
RasterImage processed = photo.Mutate(m => m
    .AutoOrient()
    .ResizeToFit(1920, 1080)
    .Brightness(1.05)
    .Contrast(1.1)
    .DrawImage(watermark, AnchorPosition.BottomRight, opacity: 0.4));
```

Hot pixel conversions (`Rgb24`/`Rgba32`/`Bgra32`/`Gray8` and 8↔16-bit widening/narrowing), `Invert`, and resampling/filter
accumulators use portable managed SIMD (`Vector<T>` / `Vector128<T>`), temporary resizer and filter scratch buffers are
rented from `ArrayPool<T>.Shared`, and large images (≥ 512 × 512) automatically parallelize independent row bands.

### Compositing & 2D Raster Drawing

`DrawImage` layers one image onto another with any of 14 `BlendMode`s (W3C Compositing & Blending: `Multiply`,
`Screen`, `Overlay`, `SoftLight`, `Difference`, … plus `Add`/`Subtract`) and 12 Porter–Duff `AlphaCompositionMode`s
(`SrcOver` by default, `Src`, `SrcIn`, `DestOut`, `Xor`, `Clear`, …), at an `opacity` and a pixel offset or an
`AnchorPosition`. Placement is clipped (negative or off-canvas offsets never throw), compositing is bounded to the
overlay rectangle, and every pixel format works on both sides: images without alpha are opaque, and a non-opaque
result on them is flattened onto white.

```csharp
// Stamp a semi-transparent logo in the bottom-right corner, then darken it into the paper texture.
RasterImage stamped = scan.DrawImage(logo, AnchorPosition.BottomRight, opacity: 0.4);
RasterImage inked = paper.DrawImage(signature, x: 120, y: 340, blendMode: BlendMode.Multiply);
RasterImage cutout = photo.DrawImage(mask, alphaMode: AlphaCompositionMode.DestIn);   // keep photo where mask is
```

`Draw` runs anti-aliased vector drawing on one copy of the image (DPI, ICC, EXIF and XMP kept) through a
`RasterCanvas`: rectangles, rounded rectangles, ellipses and circles (filled or stroked), round-capped lines and
polylines, polygons with `EvenOdd` or `NonZero` fill rules, linear and radial gradients (`GradientStop`s in any order),
image compositing and text. Curves and round strokes are rasterized analytically, so they are exact at any radius,
and anything outside the canvas is discarded before it is built. Every call chains, clips to the canvas, and takes an
optional `BlendMode`; the canvas is single-threaded (other threads get `InvalidOperationException`) and sealed when the
callback returns, so the result can never change afterwards.

```csharp
RasterImage badge = photo.Draw(canvas => canvas
    .FillLinearGradient(0, 0, 0, photo.Height, [new(0, RgbaColor.Transparent), new(1, new RgbaColor(0, 0, 0, 160))])
    .FillRoundedRectangle(20, 20, 220, 64, cornerRadius: 12, new RgbaColor(255, 255, 255, 200))
    .DrawRoundedRectangle(20, 20, 220, 64, cornerRadius: 12, RgbaColor.Black, strokeWidth: 2)
    .DrawText("APPROVED\n2026-12-20", 36, 28, fontSize: 22, new RgbaColor(0, 128, 0))
    .FillPolygon([(300, 40), (340, 120), (260, 120)], new RgbaColor(255, 0, 0, 128), FillRule.NonZero)
    .DrawLine(0, 150.5, photo.Width, 150.5, RgbaColor.White, strokeWidth: 1)
    .DrawImage(logo, AnchorPosition.TopRight, opacity: 0.8));

(double width, double height) = RasterCanvas.MeasureText("APPROVED", fontSize: 22);  // lay text out before drawing
```

`DrawText` uses a built-in scalable vector stroke font (monoline sans-serif with Helvetica widths) covering printable
ASCII (`' '`–`'~'`, other characters draw as a box) with `\n` line breaks. It needs no OS fonts, so output is
identical on Windows, Linux, macOS and under Native AOT; custom `.ttf`/`.otf` fonts are not yet supported.

### Render Pages & Extract Images from a PDF

```csharp
using DocuNet.Core.Imaging;
using DocuNet.Pdf;

using PdfDocument pdf = PdfDocument.OpenFile("document.pdf");
PdfPage page = pdf.Pages[0];

// Render the page at 150 DPI
RasterImage rendered = page.Render(dpi: 150.0);

// Extract embedded images directly
IReadOnlyList<RasterImage> images = page.ExtractImages();
```

For damaged or non-compliant PDFs, use lenient mode:

```csharp
using PdfDocument pdf = PdfDocument.OpenFile("damaged.pdf", PdfOpenOptions.LenientMode);
PdfRenderResult result = pdf.Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 150, Lenient = true });
foreach (string warning in result.Warnings)
{
    Console.WriteLine(warning);
}
```

### Generate PDFs (Text, Shapes & Images)

Uses the PDF Standard 14 fonts with built-in metrics, so layout is deterministic across Linux, Windows, and macOS with no OS font dependencies.

```csharp
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

RasterImage logo = new(64, 64, PixelFormat.Rgba32);

byte[] pdfBytes = new PdfDocumentBuilder { Title = "Quarterly Report" }
    .AddPage(page =>
    {
        page.DrawText("Quarterly Report", 72, page.Height - 72, fontSize: 24, font: PdfStandardFont.HelveticaBold)
            .DrawLine(72, page.Height - 82, page.Width - 72, page.Height - 82, lineWidth: 0.5)
            .DrawRectangle(72, 500, 200, 80, fillColor: new RgbaColor(0, 102, 204, 64), strokeColor: RgbaColor.Black)
            .DrawImage(logo, page.Width - 172, page.Height - 172, 100, 100);

        double y = page.DrawParagraph("Word-wrapped paragraph text flows automatically.", 72, page.Height - 100, maxWidth: 300);
        page.DrawParagraph("Second paragraph", 72, y - 12, 300, font: PdfStandardFont.TimesItalic);
    }, PdfPageSize.A4)
    .AddTextPage("Landscape notes", PdfPageSize.Letter.Landscape(), font: PdfStandardFont.Courier)
    .AddJpegPage(File.ReadAllBytes("photo.jpg")) // zero-recompression JPEG passthrough
    .ToArray();
```

### Convert HTML to PDF

`HtmlToPdfConverter` lays out HTML and CSS with a built-in managed engine and paginates the result. It uses the PDF Standard 14 fonts, needs no browser or OS fonts, and never touches the file system or network: images come from `data:` URIs or your own `ImageResolver`.

```csharp
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;

string html = """
    <html><head><title>Invoice #1234</title>
    <style>
      @page { size: A4; margin: 2cm }
      body { font-family: Helvetica, sans-serif; font-size: 10pt }
      h1 { color: #036; border-bottom: 2px solid #036 }
      table { width: 100%; border-collapse: collapse }
      th, td { border: 1px solid #999; padding: 4px 8px }
      th { background: #036; color: white }
      .total td { font-weight: bold; background: #eef }
    </style></head>
    <body>
      <img src="logo.png" width="120" alt="ACME">
      <h1>Invoice #1234</h1>
      <table>
        <thead><tr><th>Item</th><th>Qty</th><th style="text-align: right">Price</th></tr></thead>
        <tbody>
          <tr><td>Widget</td><td>2</td><td style="text-align: right">$20.00</td></tr>
          <tr class="total"><td colspan="2">Total</td><td style="text-align: right">$20.00</td></tr>
        </tbody>
      </table>
      <p style="page-break-before: always">Terms and conditions…</p>
    </body></html>
    """;

var options = new HtmlToPdfOptions
{
    PageSize = PdfPageSize.Letter,          // overridden here by @page
    DefaultFont = PdfStandardFont.TimesRoman,
    // Non-data: image sources are resolved by your code only (return null to show the alt text).
    ImageResolver = src => src == "logo.png" ? logo : null, // logo: a RasterImage you decoded
};

byte[] pdf = HtmlToPdfConverter.Convert(html, options);

// Streams (the input size is bounded by options.MaxHtmlBytes while reading; encoding from BOM / <meta charset>)
await using (FileStream input = File.OpenRead("invoice.html"))
await using (FileStream output = File.Create("invoice.pdf"))
{
    await HtmlToPdfConverter.ConvertAsync(input, output, options, encoding: null, ct);
}

// Mix HTML pages with other pages in one document
byte[] combined = new PdfDocumentBuilder { Title = "Report" }
    .AddTextPage("Cover page")
    .AddHtml("<h1>Summary</h1><p>Generated from <b>HTML</b>.</p>")
    .ToArray();
```

Untrusted HTML is bounded by `MaxHtmlBytes` (16 MiB: UTF-8 bytes of a string, raw bytes of a stream), `MaxDomDepth` (256), `MaxDomNodes` (100,000 elements, text nodes, and attributes), `MaxPages` (1,000), `MaxCssWork` (100,000,000 units of selector parsing, matching, and cascading), and `ImageDecodeLimits`; exceeding a limit throws `HtmlToPdfException`, and `ConvertAsync` checks its `CancellationToken` throughout the conversion.

Images degrade gracefully one at a time but are bounded together: an image that is malformed, unsupported, over a per-image `ImageDecodeLimits` limit, or that your `ImageResolver` returns `null` for is replaced by its `alt` text, while the decoded pixels of all `data:` URI images in one conversion share `ImageDecodeLimits.MaxTotalPixelBytes` (512 MiB by default), and exceeding that total throws `HtmlToPdfException`.

### Merge PDFs Losslessly

`PdfMerger` copies PDF objects and streams verbatim without re-rendering or recompressing, preserving internal cross-page links and opening stream inputs one at a time.

```csharp
using DocuNet.Pdf.Writing;

using (var output = File.Create("merged.pdf"))
using (var a = File.OpenRead("report.pdf"))
using (var b = File.OpenRead("appendix.pdf"))
{
    PdfMerger.Merge([a, b], output, new PdfMergeOptions { Title = "Report + Appendix" });
}

// Async merge directly to a non-seekable output stream (e.g. cloud blob upload)
await PdfMerger.MergeAsync(inputStreams, blobWriteStream, new PdfMergeOptions { MaxPages = 2_000 }, ct);
```

### Large Files & Resource Limits

`PdfDocument.OpenFile` and `Open(Stream)` buffer the file in memory (up to `256 MiB` by default). For larger files, use `OpenStreaming` / `OpenStreamingAsync` to read on demand:

```csharp
using FileStream file = File.OpenRead("large.pdf");
using PdfDocument pdf = PdfDocument.OpenStreaming(file, PdfOpenOptions.Strict, maxInputBytes: 1L << 30);
```

Streaming inputs are additionally capped at `Array.MaxLength` bytes (just under 2 GiB) regardless of `maxInputBytes`, so larger PDFs are rejected.

Image and PDF codecs accept `ImageDecodeLimits` to tune bounds (`MaxInputBytes`, `MaxWidth`, `MaxHeight`, `MaxPixelBufferBytes`, `MaxTotalPixelBytes`, `MaxPages`, `MaxIccProfileBytes`, `MaxExifProfileBytes`, `MaxXmpProfileBytes`). For multi-page TIFF and PDF, pixel limits are enforced **per page**, and only a page or a few are in memory at a time: writing a decoded PDF to TIFF or PDF prepares pages ahead on up to four free cores while all conversions of the process together hold less than about 128 MiB of page pixels (with working memory, expect up to a few hundred MB more than for one page); everything else, and a document that is also being used elsewhere, goes one page at a time. The frames of a GIF or animated WebP are decoded together, so `MaxTotalPixelBytes` bounds all returned frames; use `DecodeOptions.PageCount` to decode fewer.

### ICC Color Profiles

Embedded ICC profiles (PNG, JPEG, TIFF, PDF) are preserved across decode/encode. Matrix/TRC RGB and gray profiles can be converted to sRGB:

```csharp
using DocuNet.Imaging.Color;

RasterImage srgb = IccColorConverter.ConvertToSrgb(photo);
```

---

## Known Limitations

- **Encrypted PDFs** are not supported (opening or merging one throws `NotSupportedException`).
- **JPEG** supports the 8-bit Huffman-coded Baseline, Extended Sequential, and Progressive processes; lossless, hierarchical, arithmetic-coded, and 12-bit JPEGs are not supported. CMYK and YCCK files are read only, and converted to RGB with a simple device-independent formula rather than their ICC profile (which is dropped).
- **Single-image formats** (PNG, JPEG, BMP) write only the first page when given a multi-page `Document`. Use `ConvertPages`/`EncodePages` for one file per page, TIFF or PDF (or GIF or WebP, as an animation) to keep all pages in one file, or `DecodeOptions.StartPage`/`PageCount` to pick a page.
- **GIF** stores at most 256 colors per frame and no partial transparency (alpha below 128 becomes transparent, the rest opaque), resolution, or ICC profile. A multi-frame GIF without a repeat count plays once and decodes with a null `Document.Animation`; re-encoding it (also after `Rotate` or `Transform`) keeps it playing once. Other multi-page documents without an `Animation` are written to loop forever, unless `GifEncoderOptions.RepeatCount` or `GifEncoderOptions.PlayOnce` says otherwise. The encoder writes whole frames, so re-encoding an animation stored as small sub-frames can make it larger.
- **WebP** is written losslessly only (no lossy VP8 encoder), with no resolution (pages decode at 72 DPI). Lossy VP8 is decoded from key frames only, as WebP uses. An animation is written as full frames that replace each other; `RestoreToPrevious` disposal is written as `None`, which WebP has instead. Like GIF, a multi-page document without an `Animation` loops forever unless it was decoded from a GIF or WebP that played once.
- **16-bit images** are decoded at full precision only from PNG (with `PngCodec.PreserveHighBitDepth`); TIFF reads 16-bit samples as 8 bits. ICC conversion of 16-bit images and dithering to `Mono1` work at 8-bit precision.
- **CCITT uncompressed mode** (TIFF `T4Options`/`T6Options` bit 1) is not supported; the TIFF encoder writes Group 3 as one-dimensional T.4 only (two-dimensional Group 3 is read, and written by `CcittGroup3.Encode`).
- **PDF text rendering** uses a built-in scalable vector fallback font rather than rasterizing embedded font programs.
- **PDF rendering** does not support these features; each kind found on a page adds a warning to `PdfPage.RenderWithDiagnostics`:
  - Shading fills (`sh`) and pattern colors (tiling and shading patterns): what they would paint is left out.
  - Blend modes (`/ExtGState` `/BM`) other than `/Normal`: painted as `/Normal`.
  - Soft masks of the graphics state (`/ExtGState` `/SMask`): ignored, so the content is painted unmasked. The `/SMask` and `/Mask` (explicit and color key) of images are supported.
- **PDF annotations and form fields** are rendered from their normal appearance stream (`/AP` `/N`, for the current `/AS` state) only; one without an appearance stream (e.g. a form relying on `/NeedAppearances`) is not drawn. Annotations flagged `Hidden` or `NoView` and pop-ups are skipped; `NoRotate` is honored on rotated pages, while `NoZoom` is ignored (the appearance scales with the DPI); optional content (layers) is always drawn.
- **PDF render cancellation** (`PdfPage.Render(…, cancellationToken)`, `ConvertAsync`) takes effect between drawing steps and while decoding streams and image data (JPEG, CCITT fax).
- **Raster text** (`RasterCanvas.DrawText`) covers printable ASCII in one built-in stroke font; TrueType/OpenType fonts, kerning and shaping are not supported.
- **Thread safety**: a single `PdfDocument` serializes object loading under an internal lock (content is decoded and drawn outside it, so several pages can render in parallel), and `OpenStreaming` advances the caller's seekable stream `Position` while open. The pages of one TIFF `Document` can be rendered on several threads at once; each running render holds its own page in memory.
- **`RasterImage(…, byte[] pixelBuffer)`** aliases the caller's array directly without copying.
- **HTML to PDF** implements a practical subset of HTML and CSS 2.1 for document layout, not a browser:
  - No JavaScript, forms, `float`, `position`, flexbox, grid, transforms, `::before`/`::after`, or interactive pseudo-classes (rules with unsupported selectors are skipped).
  - Only the PDF Standard 14 fonts (`font-family` maps to Helvetica, Times, or Courier); `@font-face` and web fonts are ignored, and characters outside Windows-1252 print as `?`.
  - External resources are never fetched: `<link rel="stylesheet">` and `@import` are ignored, and images other than `data:` URIs need an `ImageResolver`. Images may be PNG, JPEG, BMP, TIFF (first page), GIF or WebP (first frame). Unless `ImageEncodingOptions` is set, an intact, upright gray or YCbCr JPEG of at most 65500 pixels a side is embedded as it is, without its metadata, instead of being decoded and compressed again.
  - Borders are drawn solid regardless of `border-style` (`none`/`hidden` excepted); no rounded corners, shadows, gradients, or background images.
  - Pagination breaks between lines, images, and table rows (rows taller than a page are split by line); `widows`/`orphans` are not supported.
  - `<body>` has no default margin (page margins come from `HtmlToPdfOptions` or `@page`), and `<pre>` wraps long lines (`white-space: pre-wrap`).

---

## Building from Source

```bash
dotnet build DocuNet.slnx -c Release
dotnet test DocuNet.slnx -c Release
dotnet pack DocuNet.slnx -c Release
```

To verify a change with a single build, run `tools/verify.ps1` (Windows PowerShell 5.1+ or `pwsh`). It builds the solution
once and runs the three test projects in parallel with `--no-build`:

```powershell
./tools/verify.ps1 -SkipPerformance              # the same test selection as CI
./tools/verify.ps1 -SkipPerformance -SkipTiming  # on a busy machine: also skip the wall-clock and GC-sensitive tests
./tools/verify.ps1 -SkipPerformance -IncludeAot  # also publish and run the Native AOT smoke test
```

## License

Licensed under the [MIT License](https://github.com/domvrk/DocuNet/blob/main/LICENSE.md).
