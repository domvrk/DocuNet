using System.Buffers.Binary;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Format sniffing must prefer a magic number at the start of the input over a <c>%PDF-</c> marker found later in the
/// sniffed header, whatever order the codecs were registered in.
/// </summary>
public sealed class CodecRegistrySniffingPrecedenceTests
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    [Fact]
    public void Png_With_Pdf_Marker_In_Text_Chunk_Is_Detected_As_Png_When_Pdf_Is_Registered_First()
    {
        byte[] png = BuildPngWithPdfMarker();
        CodecRegistry registry = PdfFirstRegistry();

        Assert.Equal(DocumentFormat.Png, registry.DetectFormat(png));

        using Document document = registry.Decode(new MemoryStream(png));
        Assert.Equal(DocumentFormat.Png, document.SourceFormat);
        RasterImage decoded = Assert.Single(document.Pages).RenderToRaster();
        Assert.Equal(new RgbaColor(10, 200, 30, 255), decoded.GetPixel(1, 2));
    }

    [Fact]
    public async Task Png_With_Pdf_Marker_In_Text_Chunk_Decodes_Async_As_Png_When_Pdf_Is_Registered_First()
    {
        byte[] png = BuildPngWithPdfMarker();

        using Document document = await PdfFirstRegistry().DecodeAsync(new MemoryStream(png));
        Assert.Equal(DocumentFormat.Png, document.SourceFormat);
        RasterImage decoded = Assert.Single(document.Pages).RenderToRaster();
        Assert.Equal(new RgbaColor(10, 200, 30, 255), decoded.GetPixel(1, 2));
    }

    private static CodecRegistry PdfFirstRegistry() => new CodecRegistry().Register(new PdfCodec()).Register(new PngCodec());

    /// <summary>A valid PNG whose <c>tEXt</c> chunk carries <c>%PDF-1.7</c> well inside the 1 KiB sniffed header.</summary>
    private static byte[] BuildPngWithPdfMarker()
    {
        var image = new RasterImage(4, 3, PixelFormat.Rgb24);
        image.SetPixel(1, 2, new RgbaColor(10, 200, 30, 255));
        byte[] png = WithPdfMarkerInTextChunk(Encode(image), out int markerOffset);
        Assert.InRange(markerOffset, 17, 1023);

        // Precondition: on its own, the PDF codec would claim this header.
        Assert.True(new PdfCodec().CanDecode(png.AsSpan(0, Math.Min(1024, png.Length))));
        return png;
    }

    [Fact]
    public void Jpeg_With_Pdf_Marker_In_First_16_Bytes_Is_Detected_As_Jpeg_When_Pdf_Is_Registered_First()
    {
        byte[] jpeg = BuildJpegWithEarlyPdfMarker();
        CodecRegistry registry = new CodecRegistry().Register(new PdfCodec()).Register(new JpegCodec());

        Assert.Equal(DocumentFormat.Jpeg, registry.DetectFormat(jpeg));

        using Document document = registry.Decode(new MemoryStream(jpeg));
        Assert.Equal(DocumentFormat.Jpeg, document.SourceFormat);
        Assert.Single(document.Pages).RenderToRaster();
    }

    [Fact]
    public async Task Jpeg_With_Pdf_Marker_In_First_16_Bytes_Decodes_Async_As_Jpeg_When_Pdf_Is_Registered_First()
    {
        byte[] jpeg = BuildJpegWithEarlyPdfMarker();
        CodecRegistry registry = new CodecRegistry().Register(new PdfCodec()).Register(new JpegCodec());

        using Document document = await registry.DecodeAsync(new MemoryStream(jpeg));
        Assert.Equal(DocumentFormat.Jpeg, document.SourceFormat);
        Assert.Single(document.Pages).RenderToRaster();
    }

    /// <summary>A valid JPEG whose COM segment places <c>%PDF-1.7</c> at byte 6 (inside the first 16 bytes).</summary>
    private static byte[] BuildJpegWithEarlyPdfMarker()
    {
        var image = new RasterImage(4, 3, PixelFormat.Rgb24);
        using var output = new MemoryStream();
        new JpegCodec().Encode(Document.FromRaster(image), output);
        byte[] encoded = output.ToArray();

        // Insert FF FE (COM) + 2-byte length + "%PDF-1.7" right after the 2-byte SOI marker (FF D8).
        byte[] comment = "%PDF-1.7"u8.ToArray();
        byte[] segment = new byte[4 + comment.Length];
        segment[0] = 0xFF;
        segment[1] = 0xFE;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(2 + comment.Length));
        comment.CopyTo(segment, 4);

        byte[] jpeg = [.. encoded.AsSpan(0, 2), .. segment, .. encoded.AsSpan(2)];
        int markerOffset = jpeg.AsSpan().IndexOf("%PDF-1.7"u8);
        Assert.InRange(markerOffset, 1, 15);
        Assert.True(new PdfCodec().CanDecode(jpeg.AsSpan(0, 16)));
        return jpeg;
    }

    [Fact]
    public void Pdf_After_Leading_Junk_Is_Still_Detected()
    {
        CodecRegistry registry = new CodecRegistry().Register(new PngCodec()).Register(new PdfCodec());
        byte[] data = [.. Enumerable.Repeat((byte)'x', 200), .. "%PDF-1.7\n"u8];

        Assert.Equal(DocumentFormat.Pdf, registry.DetectFormat(data));
    }

    private static byte[] Encode(RasterImage image)
    {
        using var output = new MemoryStream();
        new PngCodec().Encode(Document.FromRaster(image), output);
        return output.ToArray();
    }

    /// <summary>Inserts a <c>tEXt</c> chunk whose text contains <c>%PDF-1.7</c> right after the IHDR chunk.</summary>
    private static byte[] WithPdfMarkerInTextChunk(byte[] png, out int markerOffset)
    {
        const int ihdrEnd = 8 + 4 + 4 + 13 + 4;
        byte[] text = Encoding.ASCII.GetBytes("Comment\0Exported by a tool %PDF-1.7 says hello");
        byte[] chunk = new byte[12 + text.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)text.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        text.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + text.Length), Crc(chunk.AsSpan(4, 4 + text.Length)));

        byte[] result = [.. png.AsSpan(0, ihdrEnd), .. chunk, .. png.AsSpan(ihdrEnd)];
        markerOffset = result.AsSpan().IndexOf("%PDF-1.7"u8);
        return result;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFF;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
