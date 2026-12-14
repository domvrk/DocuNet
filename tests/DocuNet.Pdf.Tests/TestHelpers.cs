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
    public static byte[] LzwEncode(byte[] data, int earlyChange, int clearBefore = -1)
    {
        var output = new List<byte>();
        long bitBuffer = 0;
        int bitCount = 0;
        var table = new Dictionary<(int Prefix, byte Suffix), int>();
        int codesSinceClear = 0;

        void Emit(int code)
        {
            // The decoder reads the n-th code after a clear with the smallest width w where 257 + n + early < 2^w.
            int width = 9;
            while (width < 12 && 257 + codesSinceClear + earlyChange >= 1 << width)
            {
                width++;
            }

            bitBuffer = (bitBuffer << width) | (uint)code;
            bitCount += width;
            while (bitCount >= 8)
            {
                output.Add((byte)(bitBuffer >> (bitCount - 8)));
                bitCount -= 8;
            }
        }

        Emit(256);
        int current = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if (i == clearBefore && current >= 0)
            {
                Emit(current);
                codesSinceClear++;
                Emit(256);
                table.Clear();
                codesSinceClear = 0;
                current = -1;
            }

            byte b = data[i];
            if (current < 0)
            {
                current = b;
            }
            else if (table.TryGetValue((current, b), out int code))
            {
                current = code;
            }
            else
            {
                Emit(current);
                codesSinceClear++;
                if (258 + table.Count < 4096)
                {
                    table[(current, b)] = 258 + table.Count;
                }

                current = b;
            }
        }

        if (current >= 0)
        {
            Emit(current);
            codesSinceClear++;
        }

        Emit(257);
        if (bitCount > 0)
        {
            output.Add((byte)(bitBuffer << (8 - bitCount)));
        }

        return [.. output];
    }

    private static string FindPdfDirectory()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "test-data", "pdfs");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate test-data/pdfs above " + AppContext.BaseDirectory);
    }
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
