using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Builds JPEG files the encoder cannot write (four components, one scan per component) by merging the scans of several
/// grayscale JPEGs of the same size into one frame, and locates the marker segments of existing files.
/// </summary>
internal static class JpegTestWriter
{
    /// <summary>A complete Adobe APP14 segment with the given color transform.</summary>
    public static byte[] Adobe(byte transform) =>
        [0xFF, 0xEE, 0x00, 0x0E, .. "Adobe"u8, 0x00, 0x64, 0x00, 0x00, 0x00, 0x00, transform];

    /// <summary>Merges one Gray8 plane per component into a frame whose scans each code a single component.</summary>
    /// <param name="planes">The stored samples of each component, all of the same size.</param>
    /// <param name="progressive">Writes SOF2 with a full progressive script per component instead of SOF0.</param>
    /// <param name="restartInterval">Blocks between restart markers, or 0.</param>
    /// <param name="extraSegments">Complete marker segments to insert after SOI, such as <see cref="Adobe"/>.</param>
    public static byte[] Merge(RasterImage[] planes, bool progressive, int restartInterval = 0, byte[]? extraSegments = null)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive, RestartInterval = restartInterval });
        var header = new List<byte> { 0xFF, 0xD8 };
        header.AddRange(extraSegments ?? []);
        var scans = new List<byte>();
        for (int i = 0; i < planes.Length; i++)
        {
            using var output = new MemoryStream();
            codec.Encode(Document.FromRaster(planes[i]), output, new EncodeOptions { Quality = 100 });
            byte[] gray = output.ToArray();
            foreach ((byte marker, int start, int end) in Segments(gray))
            {
                byte[] segment = gray[start..end];
                switch (marker)
                {
                    case 0xC0 or 0xC2 when i == 0:
                        header.AddRange([0xFF, marker, 0x00, (byte)(8 + (3 * planes.Length)), .. segment[4..9], (byte)planes.Length]);
                        for (int c = 1; c <= planes.Length; c++)
                        {
                            header.AddRange([(byte)c, 0x11, 0]);
                        }

                        break;
                    case 0xDB or 0xDD when i == 0:
                        header.AddRange(segment);
                        break;
                    case 0xDA:
                        segment[5] = (byte)(i + 1);
                        scans.AddRange(segment);
                        break;
                    case 0xC4:
                        scans.AddRange(segment);
                        break;
                }
            }
        }

        return [.. header, .. scans, 0xFF, 0xD9];
    }

    /// <summary>
    /// The marker segments between SOI and EOI as <c>[Start, End)</c> ranges that include the marker; an SOS segment
    /// includes its entropy-coded data.
    /// </summary>
    public static List<(byte Marker, int Start, int End)> Segments(byte[] jpeg)
    {
        var result = new List<(byte, int, int)>();
        int pos = 2;
        while (jpeg[pos + 1] != 0xD9)
        {
            byte marker = jpeg[pos + 1];
            int end = pos + 2 + ((jpeg[pos + 2] << 8) | jpeg[pos + 3]);
            while (marker == 0xDA && (jpeg[end] != 0xFF || jpeg[end + 1] is 0x00 or (>= 0xD0 and <= 0xD7)))
            {
                end++;
            }

            result.Add((marker, pos, end));
            pos = end;
        }

        return result;
    }

    /// <summary>A Gray8 plane computed per pixel.</summary>
    public static RasterImage Plane(int width, int height, Func<int, int, double> sample)
    {
        var plane = new RasterImage(width, height, PixelFormat.Gray8);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte value = (byte)Math.Clamp(Math.Round(sample(x, y)), 0, 255);
                plane.SetPixel(x, y, new RgbaColor(value, value, value));
            }
        }

        return plane;
    }

    /// <summary>Four smooth planes covering a wide range of sample values.</summary>
    public static RasterImage[] SmoothPlanes(int width, int height) =>
    [
        Plane(width, height, (x, y) => 128 + (90 * Math.Sin((x + y) / 11.0))),
        Plane(width, height, (x, y) => 128 + (60 * Math.Cos((x - y) / 13.0))),
        Plane(width, height, (x, y) => 128 + (60 * Math.Sin((x + (2 * y)) / 17.0))),
        Plane(width, height, (x, y) => 160 + (80 * Math.Cos(x / 15.0))),
    ];
}
