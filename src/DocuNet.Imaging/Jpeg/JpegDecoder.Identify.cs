using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <content>Reading only the header segments.</content>
internal sealed partial class JpegDecoder
{
    /// <summary>
    /// Walks the marker segments up to the frame header (SOF0, SOF1 or SOF2) and returns the size and component count it
    /// states, with the density of a preceding JFIF segment (or else the resolution of the EXIF one) and the orientation of a preceding
    /// EXIF <c>APP1</c> segment.
    /// Nothing after the frame header is looked at.
    /// </summary>
    /// <exception cref="ImageCodecException">The header is malformed, truncated, unsupported or over the limits.</exception>
    public static async ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits)
    {
        byte[] two = new byte[2];
        if (!await reader.TryReadAsync(two).ConfigureAwait(false) || two[0] != 0xFF || two[1] != 0xD8)
        {
            throw new ImageCodecException("JPEG: missing SOI marker");
        }

        double dpiX = 72.0;
        double dpiY = 72.0;
        bool hasDensity = false;
        double exifDpiX = 72.0;
        double exifDpiY = 72.0;
        ExifOrientation? orientation = null;
        bool sawExif = false;
        while (true)
        {
            byte marker = await ReadMarkerAsync(reader).ConfigureAwait(false);
            if (marker == 0x01)
            {
                continue; // TEM: standalone marker without a length
            }

            if (IsMisplacedStandalone(marker))
            {
                throw new ImageCodecException($"JPEG: unexpected marker FF{marker:X2} outside its allowed position");
            }

            if (marker is 0xD9 or 0xDA)
            {
                throw new ImageCodecException("JPEG: no frame header before the scan data");
            }

            if (!await reader.TryReadAsync(two).ConfigureAwait(false))
            {
                throw reader.Truncated();
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(two) - 2;
            if (length < 0)
            {
                throw new ImageCodecException($"JPEG: marker FF{marker:X2} has invalid length {length + 2}");
            }

            switch (marker)
            {
                case 0xC0 or 0xC1 or 0xC2:
                    byte[] frame = await reader.ReadAsync(length).ConfigureAwait(false);
                    (int width, int height, Component[] components) = ParseFrameHeader(frame, limits);
                    PixelFormat format = components.Length == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb24;
                    return new DocumentInfo(DocumentFormat.Jpeg, width, height, hasDensity ? dpiX : exifDpiX, hasDensity ? dpiY : exifDpiY, pageCount: 1, format)
                    {
                        Orientation = orientation,
                    };
                case >= 0xC3 and <= 0xCF when marker is not (0xC4 or 0xC8 or 0xCC):
                    throw UnsupportedProcess(marker);
                case 0xE0:
                    hasDensity |= ReadJfif(await reader.ReadAsync(length).ConfigureAwait(false), ref dpiX, ref dpiY);
                    break;
                case 0xE1 when !sawExif && length <= (long)ExifMetadata.JpegIdentifier.Length + limits.MaxExifProfileBytes:
                    // Only the first EXIF segment counts, as when decoding; an XMP or other APP1 segment is looked at and dropped.
                    byte[] app1 = await reader.ReadAsync(length).ConfigureAwait(false);
                    if (TryGetExifPayload(app1, limits.MaxExifProfileBytes, out ReadOnlySpan<byte> exif))
                    {
                        sawExif = true;
                        orientation = ExifMetadata.TryGetOrientation(exif, out ExifOrientation value) ? value : null;
                        ReadExifResolution(exif, ref exifDpiX, ref exifDpiY);
                    }

                    break;
                default:
                    await reader.SkipAsync(length).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <summary>Returns the next marker code, skipping fill bytes and junk as <see cref="TryFindMarker"/> does.</summary>
    private static async ValueTask<byte> ReadMarkerAsync(HeaderReader reader)
    {
        byte[] next = new byte[1];
        bool afterFf = false;
        while (await reader.TryReadAsync(next).ConfigureAwait(false))
        {
            if (afterFf && next[0] is not (0x00 or 0xFF))
            {
                return next[0];
            }

            afterFf = next[0] == 0xFF;
        }

        throw reader.Truncated();
    }
}
