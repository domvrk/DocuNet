using System.IO.Compression;
using System.Text;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Tests;

/// <summary>Shared helpers for the PDF tests.</summary>
internal static class TestHelpers
{
    private static readonly Lazy<string> PdfDirectory = new(FindPdfDirectory);

    /// <summary>Absolute path of a fixture in <c>test-data/pdfs</c>.</summary>
    public static string FixturePath(string fileName) => Path.Combine(PdfDirectory.Value, fileName);

    /// <summary>Parses a single direct object from PDF syntax.</summary>
    public static PdfObject Parse(string pdfSyntax) => new PdfObjectParser(Latin1(pdfSyntax)).ParseObject();

    /// <summary>Encodes a string byte-per-char (Latin-1), so binary test data survives.</summary>
    public static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);

    public static string Ascii(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    public static byte[] ZlibCompress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    public static byte[] RawDeflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal))
        {
            deflate.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>A straightforward ASCII85 encoder used to round-trip the decoder.</summary>
    public static byte[] Ascii85Encode(byte[] data)
    {
        var builder = new StringBuilder();
        Span<char> digits = stackalloc char[5];
        for (int i = 0; i < data.Length; i += 4)
        {
            int n = Math.Min(4, data.Length - i);
            uint value = 0;
            for (int j = 0; j < 4; j++)
            {
                value = (value << 8) | (j < n ? data[i + j] : 0u);
            }

            if (n == 4 && value == 0)
            {
                builder.Append('z');
                continue;
            }

            for (int k = 4; k >= 0; k--)
            {
                digits[k] = (char)('!' + value % 85);
                value /= 85;
            }

            builder.Append(digits[..(n + 1)]);
        }

        return Latin1(builder.Append("~>").ToString());
    }

    /// <summary>
    /// A straightforward LZW encoder (9–12 bit codes, MSB first) matching the PDF decoder's code-width schedule
    /// for the given <paramref name="earlyChange"/>. Starts with a clear-table code, ends with end-of-data, and
    /// optionally emits an extra clear-table code in front of byte <paramref name="clearBefore"/>.
    /// </summary>
    public static byte[] LzwEncode(byte[] data, int earlyChange, int clearBefore = -1) =>
        DocuNet.Imaging.Tests.LzwTestEncoder.Encode(data, earlyChange, clearBefore);

    /// <summary>IEEE 802.3 CRC-32 (polynomial 0xEDB88320), for synthetic PNG chunks in PDF tests.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>
    /// Mutates a byte buffer by truncating, flipping 1..8 bytes, deleting a slice up to 64 bytes, or inserting random
    /// bytes (and, when <paramref name="extraInsertions"/> is supplied, domain-specific byte sequences).
    /// </summary>
    public static byte[] MutateBytes(byte[] source, Random rng, byte[][]? extraInsertions = null)
    {
        int strategy = rng.Next(extraInsertions is null ? 4 : 5);
        switch (strategy)
        {
            case 0:
            {
                if (extraInsertions is null)
                {
                    return source.Length == 0 ? source : source[..rng.Next(source.Length)];
                }

                return source[..rng.Next(source.Length + 1)];
            }
            case 1:
            {
                byte[] copy = [.. source];
                int flips = rng.Next(1, 9);
                for (int i = 0; i < flips && copy.Length > 0; i++)
                {
                    copy[rng.Next(copy.Length)] = (byte)rng.Next(256);
                }

                return copy;
            }

            case 2:
            {
                if (source.Length == 0)
                {
                    return source;
                }

                int start = rng.Next(source.Length);
                int removeLength = rng.Next(1, Math.Min(64, source.Length - start) + 1);
                return [.. source.AsSpan(0, start), .. source.AsSpan(start + removeLength)];
            }

            default:
            {
                int at = rng.Next(source.Length + 1);
                byte[] insert;
                if (extraInsertions is not null && rng.Next(3) != 0)
                {
                    insert = extraInsertions[rng.Next(extraInsertions.Length)];
                }
                else
                {
                    insert = new byte[rng.Next(1, 32)];
                    rng.NextBytes(insert);
                }

                return [.. source.AsSpan(0, at), .. insert, .. source.AsSpan(at)];
            }
        }
    }

    /// <summary>Builds a synthetic PDF containing a <paramref name="chainLength"/>-object acyclic chain of indirect <c>/Length</c> references.</summary>
    public static byte[] BuildIndirectLengthChainPdf(int chainLength = 3000)
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        for (int n = 3; n < 3 + chainLength; n++)
        {
            pdf.RawStream(n, $"<< /Length {n + 1} 0 R >>", Latin1("data"));
        }

        pdf.Object(3 + chainLength, "4");
        pdf.XrefTable(4 + chainLength, "/Root 1 0 R");
        return pdf.ToArray();
    }

    /// <summary>Locates <c>test-data/<paramref name="subDirectory"/></c> by walking up from <see cref="AppContext.BaseDirectory"/>.</summary>
    public static string FindTestDataDirectory(string subDirectory)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "test-data", subDirectory);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate test-data/{subDirectory} above {AppContext.BaseDirectory}");
    }

    private static string FindPdfDirectory() => FindTestDataDirectory("pdfs");
}

/// <summary>Builds small synthetic PDFs with correct byte offsets, for xref edge-case tests.</summary>
internal sealed class PdfTestBuilder
{
    private readonly MemoryStream _buffer = new();
    private readonly Dictionary<int, long> _offsets = [];
    private readonly Dictionary<int, int> _generations = [];

    public PdfTestBuilder(string version = "1.4") => Write($"%PDF-{version}\n");

    public long Position => _buffer.Position;

    public long OffsetOf(int objectNumber) => _offsets[objectNumber];

    public PdfTestBuilder Write(string text)
    {
        _buffer.Write(Encoding.Latin1.GetBytes(text));
        return this;
    }

    public PdfTestBuilder Write(byte[] bytes)
    {
        _buffer.Write(bytes);
        return this;
    }

    public PdfTestBuilder Object(int number, string body)
    {
        _offsets[number] = _buffer.Position;
        return Write($"{number} 0 obj\n{body}\nendobj\n");
    }

    /// <summary>Writes <c>number generation obj body endobj</c>.</summary>
    public PdfTestBuilder Object(int number, int generation, string body)
    {
        _offsets[number] = _buffer.Position;
        _generations[number] = generation;
        return Write($"{number} {generation} obj\n{body}\nendobj\n");
    }

    /// <summary>Writes a stream whose dictionary is exactly <paramref name="dictionary"/> (no /Length is added).</summary>
    public PdfTestBuilder RawStream(int number, string dictionary, byte[] data)
    {
        _offsets[number] = _buffer.Position;
        Write($"{number} 0 obj\n{dictionary}\nstream\n");
        Write(data);
        return Write("\nendstream\nendobj\n");
    }

    public PdfTestBuilder Stream(int number, string dictionaryEntries, byte[] data)
    {
        _offsets[number] = _buffer.Position;
        Write($"{number} 0 obj\n<< {dictionaryEntries} /Length {data.Length} >>\nstream\n");
        Write(data);
        return Write("\nendstream\nendobj\n");
    }

    /// <summary>Writes a classic xref table covering objects 0..size-1 (unknown numbers are free) and a trailer.</summary>
    public long XrefTable(int size, string trailerEntries)
    {
        long xrefOffset = _buffer.Position;
        var builder = new StringBuilder($"xref\n0 {size}\n");
        for (int i = 0; i < size; i++)
        {
            if (i != 0 && _offsets.TryGetValue(i, out long offset))
            {
                builder.Append($"{offset:D10} {_generations.GetValueOrDefault(i):D5} n \n");
            }
            else
            {
                int freeGen = i == 0 ? 65535 : 0;
                builder.Append($"0000000000 {freeGen:D5} f \n");
            }
        }

        builder.Append($"trailer\n<< /Size {size} {trailerEntries} >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        Write(builder.ToString());
        return xrefOffset;
    }

    public byte[] ToArray() => _buffer.ToArray();
}
