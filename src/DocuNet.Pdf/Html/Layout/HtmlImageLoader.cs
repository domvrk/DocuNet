using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Loads <c>&lt;img&gt;</c> sources: <c>data:</c> URIs (PNG, JPEG, BMP, TIFF, GIF; base64) are decoded with the
/// built-in codecs (the first page or frame) under <see cref="HtmlToPdfOptions.ImageDecodeLimits"/>; anything else goes to
/// <see cref="HtmlToPdfOptions.ImageResolver"/>. Each distinct source is loaded once per conversion.
/// </summary>
/// <remarks>
/// A source that is malformed, unsupported or over a per-image decode limit, or that the resolver does not resolve,
/// loads as null (the alt text is shown). An image with an EXIF orientation is turned upright, as browsers do
/// (<c>image-orientation: from-image</c>). The decoded pixel buffers of all <c>data:</c> URI images of the conversion
/// are kept until it ends, so together they are bounded by <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>: each
/// image is decoded with its buffer limits capped to what is left of that budget (so nothing past it is allocated),
/// and an image that would exceed it throws <see cref="HtmlToPdfException"/>, whatever its format. An image turned
/// upright is held to the same limits at its turned size, which can be larger than the stored one (a <c>Mono1</c> row is
/// padded to whole bytes), and is charged at that size. An intact, upright gray or YCbCr JPEG (see
/// <see cref="JpegDecoder.TryGetEmbeddable"/>) is checked under the same limits and charged the same, but kept as a file without
/// its metadata and embedded in the PDF as it is, unless <see cref="HtmlToPdfOptions.ImageEncodingOptions"/> state how to
/// compress images. Images from the resolver are the caller's and are not limited.
/// </remarks>
internal sealed class HtmlImageLoader(HtmlToPdfOptions options, HtmlConversionBudget budget)
{
    private static readonly DecodeOptions FirstPage = new() { StartPage = 0, PageCount = 1 };

    private readonly Dictionary<string, HtmlImage?> _cache = new(StringComparer.Ordinal);

    /// <summary>The image for <paramref name="source"/>, or null if it cannot be loaded (the caller shows the alt text).</summary>
    /// <exception cref="HtmlToPdfException">The decoded <c>data:</c> URI images exceed the conversion's total pixel budget.</exception>
    public HtmlImage? Load(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        string key = source.Trim();
        if (_cache.TryGetValue(key, out HtmlImage? cached))
        {
            return cached;
        }

        HtmlImage? image = key.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? LoadDataUri(key) : Resolve(key);
        _cache[key] = image;
        return image;
    }

    private HtmlImage? Resolve(string source) =>
        Upright(options.ImageResolver?.Invoke(source)) is { } image ? new HtmlImage(image) : null;

    /// <summary>The image as browsers show it by default (<c>image-orientation: from-image</c>).</summary>
    private static RasterImage? Upright(RasterImage? image) =>
        image?.Orientation is { } orientation && orientation != ExifOrientation.TopLeft ? image.AutoOrient() : image;

    private HtmlImage? LoadDataUri(string uri)
    {
        int comma = uri.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0 || !uri.AsSpan(5, comma - 5).Trim().EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return null; // Only base64-encoded raster images are supported.
        }

        ImageDecodeLimits limits = options.ImageDecodeLimits;
        ReadOnlySpan<char> payload = uri.AsSpan(comma + 1);
        if ((payload.Length / 4L * 3) > limits.MaxInputBytes + 3)
        {
            return null;
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(RemoveWhitespace(payload));
        }
        catch (FormatException)
        {
            return null;
        }

        if (data.Length > limits.MaxInputBytes)
        {
            return null;
        }

        // Decode under the per-image limits capped to the remaining conversion budget, so a decoder (PNG, JPEG, BMP,
        // TIFF or GIF alike) fails before allocating past it. While the cap is below the per-image buffer limit, a violated
        // pixel limit means the image does not fit in what is left of the budget. The other limits (dimensions, pages,
        // input size) are never capped: violating one concerns that image only.
        long remaining = budget.RemainingImageBytes;
        bool capped = remaining < limits.MaxPixelBufferBytes;
        ImageDecodeLimits decodeLimits = limits with
        {
            MaxPixelBufferBytes = Math.Max(1, Math.Min(limits.MaxPixelBufferBytes, remaining)),
            MaxTotalPixelBytes = Math.Max(1, Math.Min(limits.MaxTotalPixelBytes, remaining)),
        };

        IFormatCodec? codec = SniffCodec(data, decodeLimits);
        if (codec is null)
        {
            return null;
        }

        RasterImage? image;
        try
        {
            if (codec is JpegCodec && options.ImageEncodingOptions is null && EmbedJpeg(data, decodeLimits) is { } jpeg)
            {
                return jpeg;
            }

            using var stream = new MemoryStream(data, writable: false);
            using Document document = codec.Decode(stream, FirstPage);
            image = document.PageCount == 0 ? null : document.Pages[0].RenderToRaster();
        }
        catch (ImageCodecException ex) when (ex.IsPixelLimitExceeded && capped)
        {
            throw budget.ImageBytesExceeded();
        }
        catch (Exception ex) when (ex is ImageCodecException or InvalidDataException or EndOfStreamException)
        {
            return null;
        }

        if (image is null)
        {
            return null;
        }

        // Orientations 5 to 8 swap width and height, which can take a larger buffer: check it before it is allocated.
        if (image.Orientation is { } orientation && orientation.SwapsAxes()
            && (long)image.Format.CalculateStride(image.Height) * image.Width > Math.Min(limits.MaxPixelBufferBytes, remaining))
        {
            return capped ? throw budget.ImageBytesExceeded() : null; // as when the decoder rejects the stored size
        }

        image = Upright(image)!;
        budget.ChargeImageBytes(image.ReadOnlyData.Length); // what is kept: the turned buffer, not the decoded one
        return new HtmlImage(image);
    }

    /// <summary>
    /// The JPEG file as a PDF image, charged like its pixels; null when it has to be decoded, or when it is no smaller than
    /// its pixels (a tiny image).
    /// </summary>
    /// <exception cref="ImageCodecException">The file cannot be decoded either: it is damaged or over a limit.</exception>
    private HtmlImage? EmbedJpeg(byte[] data, ImageDecodeLimits limits)
    {
        if (JpegDecoder.TryGetEmbeddable(data, limits, budget.CancellationToken) is not { } jpeg)
        {
            return null;
        }

        long pixelBytes = (long)jpeg.Format.CalculateStride(jpeg.Width) * jpeg.Height;
        if (jpeg.Data.Length >= pixelBytes)
        {
            return null;
        }

        budget.ChargeImageBytes(pixelBytes);
        int components = jpeg.Format == PixelFormat.Gray8 ? 1 : 3;
        return new HtmlImage(
            jpeg.Width, jpeg.Height, PdfDocumentBuilder.JpegEntry(jpeg.Width, jpeg.Height, components, jpeg.Data, jpeg.IccProfile));
    }

    private static IFormatCodec? SniffCodec(byte[] data, ImageDecodeLimits limits)
    {
        IFormatCodec[] codecs =
        [
            new PngCodec(limits), new JpegCodec(limits), new BmpCodec(limits), new TiffCodec(limits), new GifCodec(limits),
            new DocuNet.Imaging.Webp.WebpCodec(limits),
        ];
        foreach (IFormatCodec codec in codecs)
        {
            if (codec.CanDecode(data))
            {
                return codec;
            }
        }

        return null;
    }

    private static string RemoveWhitespace(ReadOnlySpan<char> text)
    {
        var buffer = new char[text.Length];
        int length = 0;
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                buffer[length++] = c;
            }
        }

        return new string(buffer, 0, length);
    }
}
