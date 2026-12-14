<img src="assets/icon.svg" width="64" height="64" alt="DocuNet">

# DocuNet

A pure managed C# (`.NET 11`), zero-runtime-dependency, **Native AOT–compatible** library for reading, writing, rendering, and converting PDFs and raster images (**PDF**, **PNG**, **JPEG**, **Multi-Page TIFF** including CCITT Group 4 fax, **BMP**, and more).

Licensed under the [GNU General Public License v2.0](LICENSE.md).

---

## Architecture Overview

DocuNet is organized as a clean, acyclic three-library DAG with zero third-party runtime packages and zero reflection:

```mermaid
flowchart LR
    Core["DocuNet.Core<br/>RasterImage, Document, CodecRegistry"]
    Imaging["DocuNet.Imaging<br/>PNG, JPEG, Multi-Page TIFF, BMP, CCITT G4"]
    Pdf["DocuNet.Pdf<br/>Parser, Filters, Writer, 2D Renderer, PdfCodec"]

    Imaging --> Core
    Pdf --> Imaging
    Pdf --> Core
```

### 1. `DocuNet.Core` (`src/DocuNet.Core/`)
The shared foundation that every codec and renderer plugs into:
- **`Imaging/PixelFormat.cs` & `Imaging/RasterImage.cs`** — Canonical top-left-origin pixel buffer (`Rgba32`, `Rgb24`, `Gray8`, bit-packed MSB-first `Mono1`) with contiguous `Span<byte>` scanline access, DPI/point-size tracking, an optional embedded ICC profile (`HasIccProfile`, `IccProfile`, `WithIccProfile`, defensively copied; kept by `ConvertTo` within the RGB or gray family and dropped across families), and `ConvertTo(PixelFormat)`.
- **`Documents/Document.cs` & `DocumentPage.cs`** — Unified multi-page container. Single-frame formats (PNG, JPEG) are 1-page documents; multi-page formats (PDF, TIFF) hold 1..N pages. Pages can be raster-backed (`FromRaster`) or lazy vector-backed (`FromVector`, rendered on demand at a chosen DPI).
- **`Codecs/IFormatCodec.cs` & `CodecRegistry.cs`** — Explicit, Native-AOT-safe codec registry (no assembly scanning). Sniffs magic bytes using a 16-byte prefix (with `PrefixedReadStream` for non-seekable streams so codec `MaxInputBytes` limits apply before buffering) and provides one-step `Decode`, `Encode`, and `Convert`.

### 2. `DocuNet.Imaging` (`src/DocuNet.Imaging/`)
Pure C# image encoders and decoders with strict `ImageDecodeLimits` (max dimensions, per-buffer bytes, cumulative page bytes, input size, page count):
- **PNG (`Png/`)** — Read & write all 4 pixel formats (`Rgba32`, `Rgb24`, `Gray8`, `Mono1`), CRC-32 validation, strict chunk ordering (`IHDR`, `PLTE`, `tRNS`, `pHYs`, contiguous `IDAT`, `IEND`), all 5 scanline filters, Adam7 interlacing, and exact Adler-32 deflate verification.
- **JPEG (`Jpeg/`)** — 8-bit Baseline (`SOF0`) & Extended Sequential (`SOF1`) decode (4:4:4, 4:2:2, 4:2:0, grayscale, restart intervals, non-multiple-of-8 sizes, strict EOI/scan termination) and Baseline JFIF encode with quality scaling and DPI headers.
- **Multi-Page TIFF (`Tiff/`)** — Little-endian (`II`) & big-endian (`MM`) multi-IFD read & write, Uncompressed, PackBits, LZW, Deflate, and **CCITT Group 4 fax** (`Compression = 4`, `TiffCompression.CcittGroup4`) compressions, horizontal differencing predictor, 16-bit associated alpha unpremultiplication, DPI, page slicing (`StartPage`/`PageCount`), lazy page decoding from seekable streams, and forward-only page-by-page writing (`[IFD][values][strips]` per page, so a multi-page TIFF can be written to a non-seekable output such as a blob upload stream with memory bounded by one page). Group 4 strips honour `WhiteIsZero`/`BlackIsZero` and `FillOrder` 2 (reversed bit by bit inside the decoder); a strip ending with a clean EOFB before its last row is white-filled (TIFF 6.0 §11), while a strip that runs out of data mid-row or without EOFB is rejected as truncated.
- **CCITT Group 4 (`Ccitt/`)** — Pure managed ITU-T T.6 (MMR) encoder & decoder (`CcittGroup4`) for 1-bit images: pass/horizontal/vertical modes, full Modified Huffman run-length tables, EOFB (two EOLs) recognition, byte-aligned rows, LSB-first bit order, and `DecodeRows` reporting whether decoding stopped at the requested row count, a clean EOFB, or the end of the data. `DecodeImage` checks `MaxInputBytes` and scratch-buffer sizes before allocating; invalid codes raise `ImageCodecException`.
- **BMP (`Bmp/`)** — `BmpCodec` decodes 1/4/8-bit palette, 16-bit (`X1R5G5B5`, `BI_BITFIELDS`), 24-bit, and 32-bit bitmaps with `BITMAPCOREHEADER` through `BITMAPV5HEADER`, top-down and bottom-up rows, and DPI. 32-bit `BI_RGB` is opaque (its fourth byte is unused); `BI_BITFIELDS`/`BI_ALPHABITFIELDS` with an alpha mask decode to `Rgba32`. Planes, palette bounds, pixel-data offset, `biClrUsed`, palette indices, and channel masks (width, overlap, contiguity) are strictly validated. Encodes `Rgb24`, `Gray8`, and `Mono1` with a `BITMAPINFOHEADER`, and `Rgba32` with a 108-byte `BITMAPV4HEADER` (`BI_BITFIELDS` BGRA masks, `LCS_sRGB`) so alpha — including fully transparent pixels — survives in every standard reader.
- **ICC color management (`Color/`)** — `IccProfile` parses ICC v2/v4 headers and tag tables with strict bounds (declared size, `acsp`, ≤ 1024 tags), Matrix/TRC (`rXYZ`/`gXYZ`/`bXYZ`, `rTRC`/`gTRC`/`bTRC`) and gray (`kTRC`) profiles with `curv` (identity, gamma, 16-bit LUT) and `para` (types 0–4) curves, `wtpt` and `chad`. `IccColorConverter.ConvertToSrgb` / `TryConvertToSrgb` convert `Rgb24`/`Rgba32` (alpha untouched) and `Gray8` to sRGB through 256-entry TRC tables, the colorant matrix, Bradford D50 → D65 adaptation and the sRGB transfer function; unsupported (e.g. `A2B0`-only or CMYK) or malformed profiles fall back without throwing. PNG (`iCCP`), JPEG (multi-chunk `APP2 ICC_PROFILE`) and TIFF (tag 34675) read and write embedded profiles, bounded by `ImageDecodeLimits.MaxIccProfileBytes` (4 MiB); a malformed, inconsistent or oversized profile is ignored rather than failing the image.
- **Registration (`ImagingCodecExtensions.cs`)** — `registry.RegisterDefaultImageCodecs()`.

### 3. `DocuNet.Pdf` (`src/DocuNet.Pdf/`)
Pure C# PDF 1.4 / 1.5+ parser, writer, image extractor, and 2D software renderer:
- **Objects (`Objects/`)** — Closed PDF object hierarchy (`PdfNull`, `PdfBoolean`, `PdfInteger`, `PdfReal`, `PdfName`, `PdfString` with full PDFDocEncoding + UTF-16BE/UTF-8 BOM, `PdfArray`, `PdfDictionary`, `PdfIndirectReference`, `PdfStream`).
- **Parsing (`Parsing/`)** — Byte-level span `PdfLexer`, recursive-descent `PdfObjectParser`, `PdfXrefReader` (classic ASCII `xref` tables, incremental `/Prev` chains where newer entries & deletions shadow older ones, PDF 1.5+ `/XRef` streams + `/ObjStm` compressed objects, hybrid `/XRefStm`, and damaged-file `Rebuild`). `PdfCodec.Decode` and `PdfDocument.OpenStreaming` read a seekable input in place (keep it open until the `Document`/`PdfDocument` is disposed) and copy a non-seekable one to memory up to 4 MiB, then to a delete-on-close temporary file (owner-only on Unix); objects are parsed through small, growing byte windows and large streams such as page images are not cached between pages, so PDF → TIFF/PNG conversion memory is bounded by the page being rendered. Dispose the returned document: rendering afterwards throws `ObjectDisposedException`.
- **Filters (`Filters/`)** — Explicit AOT-safe `PdfFilterPipeline` with `FlateDecode` (RFC 1950 Adler-32 + PNG/TIFF predictors), `ASCIIHexDecode`, `ASCII85Decode`, `LZWDecode`, `RunLengthDecode`, chained filter arrays, decode budgets, and raw passthrough for image codec filters (`DCTDecode`, `JPXDecode`, `CCITTFaxDecode`, `JBIG2Decode`).
- **Writing (`Writing/`)** — `PdfWriter` (exact 64-bit byte offsets on seekable & non-seekable streams, strict escaping, atomic object allocation, classic `xref` + `trailer`) and `PdfDocumentBuilder` (multi-page PDFs from `RasterImage` with `/SMask` alpha for `Rgba32`, DPI-derived `MediaBox`, `/Info` metadata, and zero-recompression `/DCTDecode` JPEG passthrough via `AddJpegPage`). Text and vector pages (`AddTextPage`, `AddPage` with a fluent `PdfPageBuilder`: `DrawText`, word-wrapping `DrawParagraph`, `DrawLine`, `DrawRectangle`, `DrawImage`) use the PDF Standard 14 fonts (`PdfStandardFont`, Helvetica by default) with built-in Adobe AFM metrics (`PdfStandardFontMetrics.MeasureText`) and a pure C# `/WinAnsiEncoding` (Windows-1252) table, so generation is font-independent and the layout (measuring, wrapping, pagination and the written `/Widths` + `/FontDescriptor`) is byte-for-byte deterministic on Linux, Windows and macOS with **no OS font or code-page dependencies**. No font program is embedded: PDF viewers draw Standard 14 text with their own built-in or metric-compatible substitute fonts (positions follow the written widths, glyph shapes may differ slightly between viewers), and DocuNet's own renderer draws it with its built-in vector fallback font (Symbol and ZapfDingbats codes appear as their Latin fallback characters, not as symbol glyphs). Sizes must be at least `PdfPageSize.MinimumDimension` (0.001 pt) so they are never written as `0`, and a drawing call that throws leaves the page unchanged. Page sizes come from `PdfPageSize` (`Letter` default, `A4`, `Legal`, `A5`, `Tabloid`, `FromInches`, `FromMillimeters`, `Landscape()`/`Portrait()`); content streams are Flate-compressed and fonts, `/ExtGState` alpha states and ICC profiles are written once per document. All numbers are formatted with the invariant culture.
- **Merging (`Writing/PdfMerger.cs`)** — `PdfMerger.Merge` / `MergeAsync` combine PDFs losslessly: pages are copied as objects (content streams, fonts, images, ICC profiles, annotations) with every stream's encoded bytes passed through verbatim, never rasterized or recompressed. Stream inputs are opened one at a time with `OpenStreaming`/`OpenStreamingAsync` and disposed (spill file included) before the next; objects shared within a source are written once; inherited `/MediaBox`, `/CropBox`, `/Rotate` and `/Resources` are flattened onto each page; stray references to other pages, the page tree or the catalog are dropped, and annotation `/P` entries are rewritten. `PdfMergeOptions` sets `MaxInputBytes`, `MaxPages` (across all inputs) and `/Info` metadata; a newer input version is recorded as the catalog `/Version`.
- **Image Extraction (`Imaging/PdfImageExtractor.cs`)** — Extracts embedded Image XObjects (`/DeviceRGB`, `/DeviceGray`, `/DeviceCMYK`, `/ICCBased`, `/Indexed`, `/DCTDecode`, `/CCITTFaxDecode` Group 4, `/SMask` with `/Matte` unpremultiplication, `/Decode`, `/ImageMask`) into `RasterImage`, attaching the `/ICCBased` profile (also under `/Indexed`) when it matches the output pixel format. `PdfDocumentBuilder` writes profiled images as `[/ICCBased N 0 R]` (Flate-compressed, `/N`, `/Alternate`), embedding each distinct profile once per document (SHA-256), and the renderer color-manages Matrix/TRC `/ICCBased` images and fill/stroke colors to sRGB (falling back to the device or `/Alternate` space otherwise). `/CCITTFaxDecode` follows ISO 32000-1 Table 11: `/Columns` defaults to 1728, `/Rows` caps the decoded rows only when `/EndOfBlock` is `false` (otherwise rows decode up to `/Height` or EOFB), `/BlackIs1` and `/EncodedByteAlign` are honoured, and wrongly typed or negative parameters are rejected.
- **2D Renderer (`Rendering/`)** — Two-pass renderer (`ProbeDevice` preserves pixel-exact lossless round-trips for single full-page image PDFs; `RasterDevice` renders full content streams):
  - 4× sub-scanline anti-aliased `ScanlineRasterizer` (nonzero `f` & even-odd `f*` fills), adaptive cubic Bézier flattening (`c`/`v`/`y`), polygon `Stroker` (line widths, caps, joins, miters, dashes), rectangular & coverage-mask `ClipRegion` (`W`/`W*`).
  - `ContentInterpreter` supporting `q`/`Q` state stack, `cm` transforms, colors (`g`/`rg`/`k`/`cs`/`sc`), `ExtGState` (`/ca`/`/CA`/`/BM`/`/SMask`), Form XObjects (`/Subtype /Form`), inline images (`BI`/`ID`/`EI`), and text (`BT`/`ET`, `Tf`, `Td`/`TD`/`Tm`/`T*`, `Tj`/`TJ`/`'`/`"`, clip modes `4..7 Tr`) using a built-in zero-dependency scalable vector font (`BuiltInFont`, sans/bold/mono) with real font widths, `ToUnicode`, `/Differences`, and WinAnsi decoding.
- **Codec (`PdfCodec.cs` & `PdfCodecExtensions.cs`)** — `registry.RegisterPdfCodec()` plugs PDF into `CodecRegistry` for seamless `PDF ↔ PNG ↔ JPEG ↔ Multi-Page TIFF ↔ BMP` conversion.

---

## Quick Start

### Format-to-Format Conversion (`CodecRegistry`)
```csharp
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging;
using DocuNet.Pdf;

var registry = new CodecRegistry()
    .RegisterDefaultImageCodecs()
    .RegisterPdfCodec();

// Convert a multi-page TIFF into a multi-page PDF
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

### Direct PDF Inspection, Image Extraction & Rendering
```csharp
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Pdf;

PdfDocument pdf = PdfDocument.OpenFile("test-data/pdfs/05-embedded-images.pdf");
PdfPage page = pdf.Pages[0];

// Extract embedded Image XObjects as canonical RasterImages
IReadOnlyList<RasterImage> embeddedImages = page.ExtractImages();

// Render the full page (vectors + text + embedded images) at 150 DPI
RasterImage rendered = page.Render(dpi: 150.0);
```

### Opening & Rendering Damaged PDFs (Lenient Mode)
```csharp
using DocuNet.Pdf;

// Strict (the default) rejects files that break the specification...
// PdfDocument strict = PdfDocument.OpenFile("damaged.pdf");

// ...lenient mode recovers what it can, like a browser's PDF viewer: misplaced headers, wrong generation numbers,
// truncated streams, orphaned pages and broken images (resource limits still apply).
PdfDocument pdf = PdfDocument.OpenFile("damaged.pdf", PdfOpenOptions.LenientMode);

// Render with diagnostics: skipped or repaired elements are reported instead of failing the page.
PdfRenderResult result = pdf.Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 150, Lenient = true });
foreach (string warning in result.Warnings)
{
    Console.WriteLine(warning);
}
```

### ICC Profiles & Color Conversion to sRGB
```csharp
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Pdf;
using DocuNet.Pdf.Writing;

// Embedded profiles (PNG iCCP, JPEG APP2, TIFF tag 34675, PDF /ICCBased) are preserved on decode...
RasterImage photo = PdfDocument.OpenFile("display-p3.pdf").Pages[0].ExtractImages()[0];
Console.WriteLine(photo.HasIccProfile);

// ...convert Matrix/TRC RGB or gray profiles to sRGB in pure C# (falls back unchanged when unsupported)...
RasterImage srgb = IccColorConverter.ConvertToSrgb(photo);

// ...or keep the profile: PdfDocumentBuilder writes it as [/ICCBased], embedding each distinct profile once.
byte[] pdfBytes = new PdfDocumentBuilder().AddImagePage(photo).ToByteArray();
```

### Generating PDFs from Text, Shapes & Images (Cross-Platform, No Fonts Needed)
```csharp
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

// Two Letter pages, Helvetica 12pt, 1-inch margins: works the same on Linux, Windows and macOS (and Native AOT).
byte[] simple = new PdfDocumentBuilder()
    .AddTextPage("Test PDF Page 1")
    .AddTextPage("Test PDF Page 2")
    .ToByteArray();

// Full control: PDF points, origin at the bottom-left (like PdfRectangle / MediaBox).
RasterImage logo = new(64, 64, PixelFormat.Rgba32);
byte[] report = new PdfDocumentBuilder { Title = "Report" }
    .AddPage(page =>
    {
        page.DrawText("Quarterly Report", 72, page.Height - 72, fontSize: 24, font: PdfStandardFont.HelveticaBold)
            .DrawLine(72, page.Height - 82, page.Width - 72, page.Height - 82, lineWidth: 0.5)
            .DrawRectangle(72, 500, 200, 80, fillColor: new RgbaColor(0, 102, 204, 64), strokeColor: RgbaColor.Black)
            .DrawImage(logo, page.Width - 172, page.Height - 172, 100, 100); // alpha (/SMask) and ICC profile kept

        // Word-wrapped text flowing down from the top; returns where it ended so you can continue below.
        double y = page.DrawParagraph("Café — 100€ © 2026 “quoted” text wraps automatically…", 72, page.Height - 100, maxWidth: 300);
        page.DrawParagraph("Next paragraph", 72, y - 12, 300, font: PdfStandardFont.TimesItalic);
    }, PdfPageSize.A4)
    .AddTextPage("Landscape notes", PdfPageSize.Letter.Landscape(), font: PdfStandardFont.Courier)
    .AddJpegPage(File.ReadAllBytes("photo.jpg")) // text, drawn, image and JPEG pages mix freely
    .ToByteArray();

double width = PdfStandardFontMetrics.MeasureText("Hello", 12, PdfStandardFont.Helvetica); // 27.336 pt
```

### Building a Multi-Page PDF with Zero-Recompression JPEG Passthrough
```csharp
using DocuNet.Pdf.Writing;

var builder = new PdfDocumentBuilder { Title = "Scanned Packet", Author = "DocuNet" };
builder.AddJpegPage(File.ReadAllBytes("photo.jpg")); // embedded directly as /DCTDecode
byte[] pdfBytes = builder.ToArray();
```

### Async & Streaming I/O (`ConvertAsync`, `DecodeAsync`, `EncodeAsync`)
Every entry point has an async counterpart that never touches the caller's streams synchronously, so ASP.NET Core bodies (`AllowSynchronousIO = false`) and cloud blob streams work as input and output:
```csharp
// Request body (PDF) -> response body (multi-page TIFF), async-only I/O end to end
await registry.ConvertAsync(request.Body, response.Body, DocumentFormat.Tiff, cancellationToken: ct);

// Or in two steps
using Document doc = await registry.DecodeAsync(blobReadStream, cancellationToken: ct);
await registry.EncodeAsync(doc, DocumentFormat.Pdf, blobWriteStream, cancellationToken: ct);

// Low-memory PDF access: reads the input on demand (non-seekable inputs spill to a temp file past 4 MiB)
using PdfDocument pdf = await PdfDocument.OpenStreamingAsync(networkStream, PdfOpenOptions.Strict, maxInputBytes: 512L << 20, ct);
```

### Merging PDFs Losslessly (`PdfMerger`)
```csharp
using DocuNet.Pdf.Writing;

// Synchronous: inputs are opened, copied and released one at a time
using (var output = File.Create("merged.pdf"))
using (var a = File.OpenRead("report.pdf"))
using (var b = File.OpenRead("appendix.pdf"))
{
    PdfMerger.Merge([a, b], output, new PdfMergeOptions { Title = "Report + Appendix" });
}

// Asynchronous, to a non-seekable async-only output (e.g. Azure BlobClient.OpenWriteAsync())
await using Stream blob = await blobClient.OpenWriteAsync(overwrite: true, cancellationToken: ct);
await PdfMerger.MergeAsync(uploadedStreams, blob, new PdfMergeOptions { MaxPages = 2_000 }, ct);

// Already-open documents (stay owned by the caller)
using PdfDocument first = PdfDocument.OpenFile("a.pdf");
using PdfDocument second = PdfDocument.OpenFile("b.pdf");
PdfMerger.Merge([first, second], File.Create("ab.pdf"));
```

---

## Test Fixtures & Quality Gates

- **Spec-compliant PDF fixtures** in `test-data/pdfs/` (generated by `tools/TestPdfGenerator` in pure C#):
  1. `01-minimal-uncompressed.pdf` — minimal PDF 1.4 vector shapes
  2. `02-flate-compressed-stream.pdf` — `/FlateDecode` swatches & cubic Bézier curve
  3. `03-chained-stream-filters.pdf` — `/ASCIIHexDecode`, `/ASCII85Decode`, `[/ASCII85Decode /FlateDecode]`
  4. `04-multipage-text-and-state.pdf` — 3 pages (Letter portrait/landscape, A4), Standard 14 fonts, `TJ` kerning, rotated transforms
  5. `05-embedded-images.pdf` — RGB888 Flate, Gray8 Flate, 1-bit monochrome, and `/DCTDecode` JPEG
  6. `06-incremental-update.pdf` — `/Prev` incremental update shadowing an older object
  7. `07-xref-stream-pdf15.pdf` — PDF 1.5 `/Type /XRef` stream + `/Type /ObjStm` compressed objects
- **Build & Test:**
  ```powershell
  dotnet build DocuNet.slnx --no-incremental
  dotnet test DocuNet.slnx
  ```
- **Static Analysis & Security (`Directory.Build.props`):**
  - `TreatWarningsAsErrors=true`, `AnalysisModeSecurity=All`, `NuGetAudit=true` (`all` / `low`), and compile-time `SonarAnalyzer.CSharp`.
  - `IsAotCompatible`, `EnableTrimAnalyzer`, and `EnableAotAnalyzer` enabled on all library projects.
  - Deterministic, seed-reproducible fuzz suites across PDF parsing, image extraction, 2D rendering, PNG, JPEG, TIFF, BMP, and CCITT Group 4 decoders.
