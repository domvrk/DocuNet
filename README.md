<img src="https://raw.githubusercontent.com/domvrk/DocuNet/main/assets/icon.svg" width="64" height="64" alt="DocuNet">

# DocuNet

A pure managed C# (`.NET 10+`), zero-dependency, **Native AOT–compatible** library for reading, writing, rendering, merging, and converting PDFs and raster images.

- **Zero native or third-party runtime dependencies** — runs identically on Linux, Windows, and macOS.
- **Native AOT & trim safe** — explicit codec registration with zero reflection.
- **Async & streaming I/O** — works with non-seekable and async-only streams (ASP.NET Core, cloud blob storage) with per-page memory bounding.
- **Built-in resource limits** — configurable bounds on input size, dimensions, pixel buffers, and page counts.

---

## Packages

Requires **.NET 10 or later** (`net10.0`, compatible with .NET 10, .NET 11, and newer runtimes).

| Package | What's Included |
|---|---|
| `DocuNet.Pdf` | PDF parsing, rendering, image extraction, creation, lossless merging, and `PdfCodec` (includes `Imaging` & `Core`) |
| `DocuNet.Imaging` | PNG, JPEG, Multi-Page TIFF (incl. CCITT Group 4 fax), BMP, and ICC color management (includes `Core`) |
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
| **PDF** | Yes | Yes | PDF 1.4/1.5+, strict & lenient modes, 2D rendering, image extraction, text/vector/image generation, lossless merge |
| **PNG** | Yes | Yes | `Rgba32`, `Rgb24`, `Gray8`, `Mono1`, Adam7 interlacing, DPI, embedded ICC profiles |
| **JPEG** | Yes | Yes | 8-bit Baseline & Extended Sequential decode; Baseline JFIF encode with quality & DPI; ICC profiles |
| **TIFF** | Yes | Yes | Multi-page, Uncompressed, PackBits, LZW, Deflate, CCITT Group 4 fax, lazy page decoding, forward-only streaming write |
| **BMP** | Yes | Yes | 1/4/8/16/24/32-bit decode; `Rgb24`, `Gray8`, `Mono1`, and alpha-preserving `Rgba32` encode |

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

Every conversion method also has an async counterpart (`ConvertAsync`, `DecodeAsync`, `EncodeAsync`) that never performs synchronous I/O on caller streams:

```csharp
await registry.ConvertAsync(request.Body, response.Body, DocumentFormat.Tiff, cancellationToken: ct);
```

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

Image and PDF codecs accept `ImageDecodeLimits` to tune bounds (`MaxInputBytes`, `MaxWidth`, `MaxHeight`, `MaxPixelBufferBytes`, `MaxTotalPixelBytes`, `MaxPages`, `MaxIccProfileBytes`). For multi-page TIFF and PDF, pixel limits are enforced **per page**, keeping peak memory bounded to one page at a time.

### ICC Color Profiles

Embedded ICC profiles (PNG, JPEG, TIFF, PDF) are preserved across decode/encode. Matrix/TRC RGB and gray profiles can be converted to sRGB:

```csharp
using DocuNet.Imaging.Color;

RasterImage srgb = IccColorConverter.ConvertToSrgb(photo);
```

---

## Known Limitations

- **Encrypted PDFs** are not supported (opening or merging one throws `NotSupportedException`).
- **JPEG** supports 8-bit Baseline and Extended Sequential only; progressive, lossless, arithmetic-coded, 12-bit, and CMYK JPEGs are not supported.
- **Single-image formats** (PNG, JPEG, BMP) write only the first page when given a multi-page `Document`. Use TIFF or PDF (or `DecodeOptions.StartPage`/`PageCount`) to keep all pages.
- **PDF text rendering** uses a built-in scalable vector fallback font rather than rasterizing embedded font programs.
- **Thread safety**: a single `PdfDocument` serializes object loading under an internal lock (open separate instances for parallel rendering), and `OpenStreaming` advances the caller's seekable stream `Position` while open.
- **`RasterImage(…, byte[] pixelBuffer)`** aliases the caller's array directly without copying.

---

## Building from Source

```bash
dotnet build DocuNet.slnx -c Release
dotnet test DocuNet.slnx -c Release
dotnet pack DocuNet.slnx -c Release
```

## License

Licensed under the [GNU General Public License v2.0](https://github.com/domvrk/DocuNet/blob/main/LICENSE.md) (`GPL-2.0-only`).
