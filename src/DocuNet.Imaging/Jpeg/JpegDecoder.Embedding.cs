using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <content>Checking that a file can be shown by another JPEG decoder as it is, without producing its pixels.</content>
internal sealed partial class JpegDecoder
{
    /// <summary>
    /// The largest dequantized coefficient a file may hold to be embedded. An 8-bit block has none beyond 1024 before
    /// quantization, so only damaged data does; decoders that work in 16 bits overflow on larger ones.
    /// </summary>
    private const int MaxEmbeddedCoefficient = 2048;

    /// <summary>
    /// The largest width or height a file may have to be embedded: libjpeg's <c>JPEG_MAX_DIMENSION</c>. The format allows
    /// up to 65535, but viewers built on libjpeg (Poppler among them) reject anything larger and show a blank image.
    /// </summary>
    internal const int MaxEmbeddedDimension = 65_500;

    /// <summary>
    /// An Adobe <c>APP14</c> segment (version 100, no flags) stating transform 1: the three components are YCbCr. It is
    /// always written in this form, never copied, so that nothing else a file has in its own segment is embedded.
    /// </summary>
    private static ReadOnlySpan<byte> AdobeYCbCrSegment =>
        [0xFF, 0xEE, 0, 14, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, 1];

    /// <summary>
    /// The byte ranges of the file to embed, or null when it is decoded to pixels. While they are collected, scans are
    /// entropy-decoded with every check of a normal decode but are neither transformed nor stored as samples.
    /// </summary>
    private List<Range>? _embeddedRanges;

    private bool ValidateOnly => _embeddedRanges is not null;

    /// <summary>
    /// Checks a gray or YCbCr file as strictly as <see cref="Decode(byte[], ImageDecodeLimits, CancellationToken)"/>, limits
    /// included, and returns it reduced to the segments that code its pixels; null when it has to be decoded instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null means that other decoders may show the file differently. The check stops as soon as that is known, so the file
    /// may still be damaged further on. That covers CMYK, RGB and EXIF-rotated files, extended sequential (<c>SOF1</c>)
    /// ones, files wider or taller than <see cref="MaxEmbeddedDimension"/>, unusual sampling factors, unusual component ids without an Adobe marker, progressive files that stop short of
    /// full precision (which some decoders smooth), and headers other decoders reject. Everything the headers tell is
    /// checked before any scan is decoded.
    /// </para>
    /// <para>
    /// All other bytes are left out: metadata (EXIF with any GPS position, XMP, comments, thumbnails, the ICC profile, which
    /// is returned separately), junk between the segments and anything after <c>EOI</c>. An Adobe marker is written anew
    /// when the component ids alone do not say YCbCr.
    /// </para>
    /// </remarks>
    /// <exception cref="ImageCodecException">The file is damaged, unsupported or over a limit: decoding it fails in the same way.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal static EmbeddableJpeg? TryGetEmbeddable(byte[] data, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        var decoder = new JpegDecoder(data, limits, colorTransform: null, lenient: false, cancellationToken) { _embeddedRanges = [] };
        return decoder.ReadSegments() ? decoder.BuildEmbeddable() : null;
    }

    private EmbeddableJpeg? BuildEmbeddable()
    {
        Frame frame = _frame!;
        PixelFormat format = frame.Components.Length == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb24;
        ImageIO.CheckPixelBuffer(frame.Width, frame.Height, format, _limits, Fmt); // as before building the image

        // A marker between two scans may still have changed the color transform or stated an orientation.
        if (!HasEmbeddableHeaders(frame) || frame.HasOversizedCoefficients || (frame.Progressive && !HasEmbeddableCoefficients(frame)))
        {
            return null;
        }

        ReadOnlySpan<byte> colorMarker = frame.Components.Length == 1 || HasYCbCrIds(frame) ? default : AdobeYCbCrSegment;
        int length = 4 + colorMarker.Length; // SOI and EOI
        foreach (Range range in _embeddedRanges!)
        {
            length += range.End.Value - range.Start.Value;
        }

        byte[] jpeg = new byte[length];
        jpeg[0] = jpeg[^2] = 0xFF;
        jpeg[1] = 0xD8;
        jpeg[^1] = 0xD9;
        colorMarker.CopyTo(jpeg.AsSpan(2));
        int position = 2 + colorMarker.Length;
        foreach (Range range in _embeddedRanges)
        {
            ReadOnlySpan<byte> bytes = _data.AsSpan(range);
            bytes.CopyTo(jpeg.AsSpan(position));
            position += bytes.Length;
        }

        return new EmbeddableJpeg(frame.Width, frame.Height, format, jpeg, _icc.Assemble());
    }

    /// <summary>Whether a segment, about to be handled, leaves the file embeddable. Malformed ones are left to the handler to reject.</summary>
    private bool AllowsEmbedding(byte marker, ReadOnlySpan<byte> segment) => marker switch
    {
        0xC0 or 0xC2 => segment.Length >= 6 && segment.Length == 6 + (3 * segment[5]),
        0xC1 => false,
        0xDB => !_decodedScan, // decoders differ on which scans a redefined table applies to
        0xDD => segment.Length == 2,
        0xDA => _frame is { } frame && (_decodedScan || HasEmbeddableHeaders(frame)) && HasEmbeddableScanHeader(frame, segment),
        _ => true,
    };

    /// <summary>
    /// True for an upright gray or YCbCr frame in one of the common layouts that is not too large for libjpeg. Decoders agree that components 1, 2 and 3 are
    /// YCbCr without the JFIF or Adobe marker that is left out; other ids, as Adobe applications write them, need an Adobe
    /// marker, which the embedded file then gets as well. The ids R, G and B with such a marker are RGB to some decoders
    /// (this one included) and YCbCr to others.
    /// </summary>
    private bool HasEmbeddableHeaders(Frame frame)
    {
        if (frame.Width > MaxEmbeddedDimension || frame.Height > MaxEmbeddedDimension)
        {
            return false;
        }

        if (_exif is not null && ExifMetadata.TryGetOrientation(_exif, out ExifOrientation orientation) && orientation != ExifOrientation.TopLeft)
        {
            return false;
        }

        return frame.Components switch
        {
            [{ H: 1, V: 1 }] => true,
            [{ Id: (byte)'R' }, { Id: (byte)'G' }, { Id: (byte)'B' }] => false,
            [{ H: 1 or 2, V: 1 or 2 }, { H: 1, V: 1 }, { H: 1, V: 1 }] => _adobeTransform == 1 || (_adobeTransform < 0 && HasYCbCrIds(frame)),
            _ => false,
        };
    }

    /// <summary>True for the component ids of a JFIF file, which are taken as YCbCr without any marker.</summary>
    private static bool HasYCbCrIds(Frame frame) => frame.Components is [{ Id: 1 }, { Id: 2 }, { Id: 3 }];

    /// <summary>True when an SOS segment has the exact length and component order, and usable DC tables, that other decoders insist on.</summary>
    private bool HasEmbeddableScanHeader(Frame frame, ReadOnlySpan<byte> segment)
    {
        if (segment.IsEmpty || segment.Length != 4 + (segment[0] * 2))
        {
            return false;
        }

        int previous = -1;
        for (int i = 0; i < segment[0]; i++)
        {
            byte id = segment[1 + (i * 2)];
            int index = Array.FindIndex(frame.Components, c => c.Id == id);
            if (index <= previous)
            {
                return false;
            }

            previous = index;
        }

        return Array.TrueForAll(_dcTables, table => table is null || table.HasOnlyDcSymbols);
    }

    /// <summary>True when every coefficient of a progressive frame was coded down to its last bit and is in range.</summary>
    private bool HasEmbeddableCoefficients(Frame frame)
    {
        foreach (Component c in frame.Components)
        {
            if (c.CoefficientBits.AsSpan().ContainsAnyExcept((sbyte)0))
            {
                return false;
            }

            ReadOnlySpan<ushort> quant = c.Quant;
            for (int position = 0; position < c.Coefficients.Length; position += 64)
            {
                if (position % (64 * McusPerCancellationCheck) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                ReadOnlySpan<short> block = c.Coefficients.AsSpan(position, 64);
                for (int k = 0; k < block.Length; k++)
                {
                    if (Math.Abs(block[k] * quant[k]) > MaxEmbeddedCoefficient)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>Remembers a handled segment, for SOS with its entropy-coded data, when the pixels depend on it.</summary>
    private void KeepForEmbedding(byte marker, Range segment)
    {
        if (marker is 0xC0 or 0xC2 or 0xC4 or 0xDA or 0xDB or 0xDD)
        {
            _embeddedRanges!.Add(segment);
        }
    }
}

/// <summary>A checked JPEG file without metadata, ready to be embedded in another file format.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Format">The format the file decodes to: <see cref="PixelFormat.Gray8"/> or, for YCbCr, <see cref="PixelFormat.Rgb24"/>.</param>
/// <param name="Data">The JPEG file.</param>
/// <param name="IccProfile">The ICC profile the original file carried, not validated, or null.</param>
internal sealed record EmbeddableJpeg(int Width, int Height, PixelFormat Format, byte[] Data, byte[]? IccProfile);
