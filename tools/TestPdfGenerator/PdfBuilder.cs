using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace TestPdfGenerator;

/// <summary>
/// Minimal, spec-compliant low-level PDF writer for generating test fixtures.
/// Tracks exact byte offsets for every indirect object so xref tables and
/// cross-reference streams are 100% accurate.
/// </summary>
internal sealed class PdfBuilder
{
    private readonly MemoryStream _buffer = new();
    private readonly List<long> _offsets = new(); // 0-indexed: index i corresponds to object (i + 1)
    private readonly Dictionary<int, int> _generations = new(); // non-zero generation numbers by object id

    public PdfBuilder(string version = "1.4", bool includeBinaryComment = true)
    {
        WriteAscii($"%PDF-{version}\n");
        if (includeBinaryComment)
        {
            // PDF spec §7.5.2: 4 binary bytes >= 128 on the second line so tools treat the file as binary.
            _buffer.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        }
    }

    public int ReserveObjectId()
    {
        _offsets.Add(-1);
        return _offsets.Count;
    }

    public int AddObject(string body)
    {
        int id = ReserveObjectId();
        WriteObject(id, body);
        return id;
    }

    public void WriteObject(int id, string body)
    {
        _offsets[id - 1] = _buffer.Position;
        WriteAscii($"{id} 0 obj\n{body}\nendobj\n");
    }

    public int AddStreamObject(string dictionaryEntries, byte[] streamBytes)
    {
        int id = ReserveObjectId();
        WriteStreamObject(id, dictionaryEntries, streamBytes);
        return id;
    }

    public void WriteStreamObject(int id, string dictionaryEntries, byte[] streamBytes)
    {
        _offsets[id - 1] = _buffer.Position;
        string entries = string.IsNullOrWhiteSpace(dictionaryEntries)
            ? $"/Length {streamBytes.Length}"
            : $"{dictionaryEntries} /Length {streamBytes.Length}";

        WriteAscii($"{id} 0 obj\n<< {entries} >>\nstream\n");
        _buffer.Write(streamBytes);
        WriteAscii("\nendstream\nendobj\n");
    }

    /// <summary>Writes a stream object with an explicit generation number and a (possibly wrong) declared /Length.</summary>
    public void WriteRawStreamObject(int id, string dictionaryEntries, byte[] streamBytes, int generation = 0, long? declaredLength = null)
    {
        _offsets[id - 1] = _buffer.Position;
        if (generation != 0)
        {
            _generations[id] = generation;
        }

        long length = declaredLength ?? streamBytes.Length;
        string entries = string.IsNullOrWhiteSpace(dictionaryEntries) ? $"/Length {length}" : $"{dictionaryEntries} /Length {length}";
        WriteAscii($"{id} {generation} obj\n<< {entries} >>\nstream\n");
        _buffer.Write(streamBytes);
        WriteAscii("\nendstream\nendobj\n");
    }

    /// <summary>The bytes written so far, without any xref table or trailer (a file truncated after its objects).</summary>
    public byte[] ToArrayWithoutXref() => _buffer.ToArray();

    /// <summary>
    /// Finalizes a classic PDF 1.4 file with an ASCII xref table and trailer dictionary.
    /// </summary>
    public byte[] FinishWithXrefTable(int rootObjectId, int? infoObjectId = null)
    {
        long xrefOffset = _buffer.Position;
        int totalObjects = _offsets.Count + 1;

        WriteAscii($"xref\n0 {totalObjects}\n");
        WriteAscii("0000000000 65535 f \n"); // Object 0 is always free

        for (int index = 0; index < _offsets.Count; index++)
        {
            long offset = _offsets[index];
            if (offset < 0)
            {
                WriteAscii("0000000000 65535 f \n");
            }
            else
            {
                int generation = _generations.GetValueOrDefault(index + 1);
                WriteAscii(string.Create(CultureInfo.InvariantCulture, $"{offset:D10} {generation:D5} n \n"));
            }
        }

        string infoEntry = infoObjectId.HasValue ? $" /Info {infoObjectId.Value} 0 R" : string.Empty;
        WriteAscii($"trailer\n<< /Size {totalObjects} /Root {rootObjectId} 0 R{infoEntry} >>\n");
        WriteAscii($"startxref\n{xrefOffset}\n%%EOF\n");

        return _buffer.ToArray();
    }

    /// <summary>
    /// Appends an incremental update to an already-finalized classic PDF.
    /// </summary>
    public static byte[] AppendIncrementalUpdate(
        byte[] basePdf,
        long previousXrefOffset,
        int rootObjectId,
        int newTotalSize,
        IReadOnlyDictionary<int, (string DictEntries, byte[]? StreamBytes, string? RawBody)> updatedObjects)
    {
        using var ms = new MemoryStream();
        ms.Write(basePdf);

        var updatedOffsets = new SortedDictionary<int, long>();
        foreach (var (objId, spec) in updatedObjects.OrderBy(kvp => kvp.Key))
        {
            updatedOffsets[objId] = ms.Position;
            if (spec.StreamBytes is not null)
            {
                string entries = string.IsNullOrWhiteSpace(spec.DictEntries)
                    ? $"/Length {spec.StreamBytes.Length}"
                    : $"{spec.DictEntries} /Length {spec.StreamBytes.Length}";
                WriteAscii(ms, $"{objId} 0 obj\n<< {entries} >>\nstream\n");
                ms.Write(spec.StreamBytes);
                WriteAscii(ms, "\nendstream\nendobj\n");
            }
            else
            {
                WriteAscii(ms, $"{objId} 0 obj\n{spec.RawBody}\nendobj\n");
            }
        }

        long newXrefOffset = ms.Position;
        WriteAscii(ms, "xref\n");
        foreach (var (objId, offset) in updatedOffsets)
        {
            WriteAscii(ms, $"{objId} 1\n");
            WriteAscii(ms, string.Create(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n"));
        }

        WriteAscii(ms, $"trailer\n<< /Size {newTotalSize} /Root {rootObjectId} 0 R /Prev {previousXrefOffset} >>\n");
        WriteAscii(ms, $"startxref\n{newXrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }

    /// <summary>
    /// Finalizes a PDF 1.5+ file with a Cross-Reference Stream (/Type /XRef) instead of an ASCII xref table.
    /// </summary>
    public byte[] FinishWithXrefStream(
        int rootObjectId,
        IReadOnlyDictionary<int, (int ObjStmId, int IndexInStream)> compressedObjects)
    {
        int xrefStreamId = ReserveObjectId();
        long xrefOffset = _buffer.Position;
        _offsets[xrefStreamId - 1] = xrefOffset;

        int totalObjects = _offsets.Count + 1;

        // /W [1 2 1]: 1-byte type, 2-byte field2 (offset or objstm id), 1-byte field3 (gen or index)
        using var rawXref = new MemoryStream();

        // Entry 0: free object (type 0, next free = 0, gen = 255)
        rawXref.Write([0, 0, 0, 255]);

        for (int objId = 1; objId <= _offsets.Count; objId++)
        {
            if (compressedObjects.TryGetValue(objId, out var compressed))
            {
                // Type 2: compressed object inside an /ObjStm
                rawXref.WriteByte(2);
                rawXref.WriteByte((byte)((compressed.ObjStmId >> 8) & 0xFF));
                rawXref.WriteByte((byte)(compressed.ObjStmId & 0xFF));
                rawXref.WriteByte((byte)(compressed.IndexInStream & 0xFF));
            }
            else
            {
                long offset = _offsets[objId - 1];
                // Type 1: normal uncompressed indirect object
                rawXref.WriteByte(1);
                rawXref.WriteByte((byte)((offset >> 8) & 0xFF));
                rawXref.WriteByte((byte)(offset & 0xFF));
                rawXref.WriteByte(0);
            }
        }

        byte[] compressedXref = FlateEncode(rawXref.ToArray());
        string dict = $"/Type /XRef /Size {totalObjects} /Root {rootObjectId} 0 R /W [1 2 1] /Filter /FlateDecode";

        WriteAscii($"{xrefStreamId} 0 obj\n<< {dict} /Length {compressedXref.Length} >>\nstream\n");
        _buffer.Write(compressedXref);
        WriteAscii("\nendstream\nendobj\n");
        WriteAscii($"startxref\n{xrefOffset}\n%%EOF\n");

        return _buffer.ToArray();
    }

    public static long FindLastStartXref(byte[] pdfBytes)
    {
        string text = Encoding.Latin1.GetString(pdfBytes);
        int idx = text.LastIndexOf("startxref", StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException("Could not find startxref in PDF.");
        }

        string tail = text[(idx + "startxref".Length)..].Trim();
        string numberToken = tail.Split(['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)[0];
        return long.Parse(numberToken, CultureInfo.InvariantCulture);
    }

    public static byte[] FlateEncode(byte[] input)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(input);
        }

        return output.ToArray();
    }

    public static byte[] AsciiHexEncode(byte[] input)
    {
        var sb = new StringBuilder(input.Length * 2 + 1);
        foreach (byte b in input)
        {
            sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        sb.Append('>'); // EOD marker required by PDF spec §7.4.2
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static byte[] Ascii85Encode(byte[] input)
    {
        var sb = new StringBuilder((input.Length * 5 / 4) + 8);
        Span<char> encoded = stackalloc char[5];
        int i = 0;

        while (i < input.Length)
        {
            int remaining = Math.Min(4, input.Length - i);
            uint tuple = 0;
            for (int j = 0; j < 4; j++)
            {
                tuple <<= 8;
                if (j < remaining)
                {
                    tuple |= input[i + j];
                }
            }

            if (remaining == 4 && tuple == 0)
            {
                sb.Append('z');
            }
            else
            {
                for (int k = 4; k >= 0; k--)
                {
                    encoded[k] = (char)((tuple % 85) + 33);
                    tuple /= 85;
                }

                // Output remaining + 1 characters for partial final group
                sb.Append(encoded[..(remaining + 1)]);
            }

            i += remaining;
        }

        sb.Append("~>"); // EOD marker required by PDF spec §7.4.3
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private void WriteAscii(string text) => WriteAscii(_buffer, text);

    private static void WriteAscii(Stream stream, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes);
    }
}
