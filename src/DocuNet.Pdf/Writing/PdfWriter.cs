using System.Globalization;
using System.Text;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// A low-level, forward-only writer for spec-compliant PDF files (ISO 32000-1, §7.5): header, numbered indirect
/// objects, a classic cross-reference table, the trailer, <c>startxref</c> and <c>%%EOF</c>.
/// </summary>
/// <remarks>
/// <para>
/// Byte offsets are tracked with a running counter of everything written, so the output stream never has to be
/// seekable (network streams, pipes and HTTP responses work). Offsets are measured from the start of the stream:
/// for a seekable stream the counter starts at the stream's current <see cref="Stream.Position"/>, so a PDF written
/// after other data has correct absolute offsets. A non-seekable stream cannot report its position, so the counter
/// starts at the <c>initialOffset</c> passed to the constructor (zero by default, i.e. offsets relative to where
/// the writer started).
/// </para>
/// <para>
/// If writing to the output throws, the writer becomes faulted and refuses all further writes, because the bytes on
/// the stream no longer match its offset bookkeeping.
/// </para>
/// <para>Typical use:</para>
/// <code>
/// var writer = new PdfWriter(output);
/// PdfIndirectReference catalog = writer.Allocate();
/// PdfIndirectReference pages = writer.WriteObject(pagesDictionary);
/// writer.WriteObject(catalog, new PdfDictionary(...));
/// writer.Finish(catalog);
/// </code>
/// </remarks>
public sealed class PdfWriter
{
    /// <summary>Largest offset a classic 10-digit cross-reference entry can hold.</summary>
    private const long MaxXrefOffset = 9_999_999_999;

    private static readonly byte[] BinaryComment = [(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n'];

    private readonly Stream _output;
    private readonly List<long> _offsets = [0]; // index = object number; -1 = allocated but not yet written
    private readonly MemoryStream _scratch = new();
    private bool _finished;
    private bool _faulted;

    /// <summary>Creates a writer and immediately writes the <c>%PDF-x.y</c> header and the binary marker comment.</summary>
    /// <param name="output">The destination; it is written forward only and is not disposed.</param>
    /// <param name="version">The PDF version written in the header (default <c>1.4</c>).</param>
    /// <param name="initialOffset">
    /// For a non-seekable <paramref name="output"/>: the number of bytes already written to it before the header, so
    /// cross-reference offsets are absolute. When omitted, offsets count from the header (zero origin). Ignored for a
    /// seekable stream, whose <see cref="Stream.Position"/> is used instead.
    /// </param>
    public PdfWriter(Stream output, string version = "1.4", long initialOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentOutOfRangeException.ThrowIfNegative(initialOffset);
        if (!output.CanWrite)
        {
            throw new ArgumentException("The output stream must be writable.", nameof(output));
        }

        foreach (char c in version)
        {
            if (!char.IsAsciiDigit(c) && c != '.')
            {
                throw new ArgumentException($"Invalid PDF version '{version}'.", nameof(version));
            }
        }

        _output = output;
        Position = output.CanSeek ? output.Position : initialOffset;
        WriteRaw(Encoding.ASCII.GetBytes($"%PDF-{version}\n"));
        WriteRaw(BinaryComment);
    }

    /// <summary>The offset the next byte will have: the starting offset plus the number of bytes written so far.</summary>
    public long Position { get; private set; }

    /// <summary>The number of object numbers allocated so far, including the reserved object 0 (the trailer's <c>/Size</c>).</summary>
    public int Size => _offsets.Count;

    /// <summary>True once <see cref="Finish"/> has written the trailer.</summary>
    public bool IsFinished => _finished;

    /// <summary>True when a write to the output failed; the writer then refuses all further operations.</summary>
    public bool IsFaulted => _faulted;

    /// <summary>Reserves the next object number without writing anything, so objects can reference each other.</summary>
    public PdfIndirectReference Allocate()
    {
        EnsureNotFinished();
        _offsets.Add(-1);
        return new PdfIndirectReference(_offsets.Count - 1, 0);
    }

    /// <summary>Allocates a new object number and writes <paramref name="value"/> as that indirect object.</summary>
    /// <remarks>The object is serialized before its number is committed, so a value that cannot be serialized leaves no allocated-but-unwritten object behind.</remarks>
    public PdfIndirectReference WriteObject(PdfObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        EnsureNotFinished();

        int number = _offsets.Count;
        SerializeIndirect(number, value);
        EnsureOffsetFits(number);
        _offsets.Add(-1);
        Commit(number);
        return new PdfIndirectReference(number, 0);
    }

    /// <summary>Writes <paramref name="value"/> as the indirect object previously reserved with <see cref="Allocate"/>.</summary>
    /// <exception cref="InvalidOperationException">The object was not allocated by this writer or was already written.</exception>
    public void WriteObject(PdfIndirectReference reference, PdfObject value)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(value);
        EnsureNotFinished();

        int number = reference.ObjectNumber;
        if (reference.Generation != 0 || number <= 0 || number >= _offsets.Count)
        {
            throw new InvalidOperationException($"Object {reference} was not allocated by this writer.");
        }

        if (_offsets[number] >= 0)
        {
            throw new InvalidOperationException($"Object {reference} has already been written.");
        }

        SerializeIndirect(number, value);
        Commit(number);
    }

    /// <summary>Serializes <c>n 0 obj ... endobj</c> into the scratch buffer without touching the output.</summary>
    private void SerializeIndirect(int number, PdfObject value)
    {
        _scratch.SetLength(0);
        WriteAscii(_scratch, number.ToString(CultureInfo.InvariantCulture));
        WriteAscii(_scratch, " 0 obj\n");
        if (value is PdfStream stream)
        {
            WriteStream(_scratch, stream);
        }
        else
        {
            WriteDirect(_scratch, value, depth: 0);
        }

        WriteAscii(_scratch, "\nendobj\n");
    }

    /// <summary>Writes the serialized object in the scratch buffer at the current offset and records that offset.</summary>
    private void Commit(int number)
    {
        EnsureOffsetFits(number);
        long offset = Position;
        WriteRaw(_scratch.GetBuffer().AsSpan(0, (int)_scratch.Length));
        _offsets[number] = offset;
    }

    /// <summary>
    /// Writes the cross-reference table, the trailer (<c>/Size</c>, <c>/Root</c>, optional <c>/Info</c>),
    /// <c>startxref</c> and <c>%%EOF</c>, then flushes the output. No further objects may be written.
    /// </summary>
    /// <exception cref="InvalidOperationException">An allocated object was never written, or the writer is finished.</exception>
    public void Finish(PdfIndirectReference root, PdfIndirectReference? info = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        EnsureNotFinished();
        EnsureWrittenHere(root, nameof(root));
        if (info is not null)
        {
            EnsureWrittenHere(info, nameof(info));
        }

        for (int i = 1; i < _offsets.Count; i++)
        {
            if (_offsets[i] < 0)
            {
                throw new InvalidOperationException($"Object {i} 0 R was allocated but never written.");
            }
        }

        long xrefOffset = Position;
        if (xrefOffset > MaxXrefOffset)
        {
            throw new InvalidOperationException("The document is too large for a classic cross-reference table.");
        }

        var builder = new StringBuilder(32 + (_offsets.Count * 20));
        builder.Append("xref\n0 ").Append(_offsets.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("0000000000 65535 f \n");
        for (int i = 1; i < _offsets.Count; i++)
        {
            builder.Append(_offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        var trailer = new List<KeyValuePair<string, PdfObject>>
        {
            new("Size", new PdfInteger(_offsets.Count)),
            new("Root", root),
        };
        if (info is not null)
        {
            trailer.Add(new("Info", info));
        }

        builder.Append("trailer\n");
        WriteRaw(Encoding.ASCII.GetBytes(builder.ToString()));

        _scratch.SetLength(0);
        WriteDirect(_scratch, new PdfDictionary(trailer), depth: 0);
        WriteAscii(_scratch, "\nstartxref\n");
        WriteAscii(_scratch, xrefOffset.ToString(CultureInfo.InvariantCulture));
        WriteAscii(_scratch, "\n%%EOF\n");
        WriteRaw(_scratch.GetBuffer().AsSpan(0, (int)_scratch.Length));

        try
        {
            _output.Flush();
        }
        catch
        {
            _faulted = true;
            throw;
        }

        _finished = true;
    }

    /// <summary>
    /// Serializes a direct object (anything but a stream, which must be an indirect object) to PDF syntax bytes.
    /// </summary>
    public static byte[] Serialize(PdfObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var buffer = new MemoryStream();
        if (value is PdfStream stream)
        {
            WriteStream(buffer, stream);
        }
        else
        {
            WriteDirect(buffer, value, depth: 0);
        }

        return buffer.ToArray();
    }

    /// <summary>Formats a real number for PDF: invariant culture, at most 6 decimals, never exponent notation.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is NaN or infinite, or so large that its decimal form would read back as infinity.
    /// </exception>
    public static string FormatReal(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "PDF real numbers must be finite.");
        }

        // A custom format string never switches to exponent notation, even for very large or small values.
        string text = value.ToString("0.######", CultureInfo.InvariantCulture);

        // The custom format rounds to 15 significant digits, which can push values near double.MaxValue past it.
        if (!double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "The real number is too large to be written as a finite PDF number.");
        }

        return text == "-0" ? "0" : text;
    }

    private void WriteRaw(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _output.Write(bytes);
        }
        catch
        {
            _faulted = true;
            throw;
        }

        Position += bytes.Length;
    }

    private void EnsureNotFinished()
    {
        if (_faulted)
        {
            throw new InvalidOperationException("A previous write to the output failed; the PDF is incomplete and cannot be continued.");
        }

        if (_finished)
        {
            throw new InvalidOperationException("The PDF trailer has already been written.");
        }
    }

    /// <summary>Throws when the next object would start beyond the 10-digit offset field of a classic xref entry.</summary>
    private void EnsureOffsetFits(int number)
    {
        if (Position > MaxXrefOffset)
        {
            throw new InvalidOperationException(
                $"Object {number} would start at offset {Position}, beyond what a classic cross-reference table can hold ({MaxXrefOffset}).");
        }
    }

    /// <summary>Throws unless <paramref name="reference"/> names an object this writer allocated and wrote.</summary>
    private void EnsureWrittenHere(PdfIndirectReference reference, string paramName)
    {
        int number = reference.ObjectNumber;
        if (reference.Generation != 0 || number <= 0 || number >= _offsets.Count || _offsets[number] < 0)
        {
            throw new ArgumentException($"Object {reference} was not written by this writer.", paramName);
        }
    }

    private static void WriteStream(MemoryStream buffer, PdfStream stream)
    {
        // /Length always reflects the bytes actually written; any stale value in the source dictionary is replaced.
        var entries = new List<KeyValuePair<string, PdfObject>>(stream.Dictionary.Count + 1);
        foreach (KeyValuePair<string, PdfObject> entry in stream.Dictionary)
        {
            if (entry.Key != "Length")
            {
                entries.Add(entry);
            }
        }

        entries.Add(new("Length", new PdfInteger(stream.RawData.Length)));
        WriteDirect(buffer, new PdfDictionary(entries), depth: 0);
        WriteAscii(buffer, "\nstream\n");
        buffer.Write(stream.RawData.Span);
        WriteAscii(buffer, "\nendstream");
    }

    private static void WriteDirect(MemoryStream buffer, PdfObject value, int depth)
    {
        if (depth > 256)
        {
            throw new InvalidOperationException("PDF object nesting is too deep to serialize.");
        }

        switch (value)
        {
            case PdfNull:
                WriteAscii(buffer, "null");
                break;
            case PdfBoolean boolean:
                WriteAscii(buffer, boolean.Value ? "true" : "false");
                break;
            case PdfInteger integer:
                WriteAscii(buffer, integer.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case PdfReal real:
                WriteAscii(buffer, FormatReal(real.Value));
                break;
            case PdfName name:
                WriteName(buffer, name.Value);
                break;
            case PdfString text:
                WriteString(buffer, text);
                break;
            case PdfIndirectReference reference:
                WriteAscii(buffer, string.Create(CultureInfo.InvariantCulture, $"{reference.ObjectNumber} {reference.Generation} R"));
                break;
            case PdfArray array:
                buffer.WriteByte((byte)'[');
                for (int i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        buffer.WriteByte((byte)' ');
                    }

                    WriteDirect(buffer, array[i], depth + 1);
                }

                buffer.WriteByte((byte)']');
                break;
            case PdfDictionary dictionary:
                WriteAscii(buffer, "<<");
                foreach (KeyValuePair<string, PdfObject> entry in dictionary)
                {
                    buffer.WriteByte((byte)' ');
                    WriteName(buffer, entry.Key);
                    buffer.WriteByte((byte)' ');
                    WriteDirect(buffer, entry.Value, depth + 1);
                }

                WriteAscii(buffer, " >>");
                break;
            case PdfStream:
                throw new InvalidOperationException("A stream must be written as an indirect object, not nested inside another object.");
            default:
                throw new InvalidOperationException($"Unsupported PDF object type {value.GetType().Name}.");
        }
    }

    /// <summary>
    /// Writes <c>/Name</c>, escaping every byte outside the regular printable range (whitespace, delimiters,
    /// <c>#</c>, control and non-ASCII bytes) as <c>#XX</c> (§7.3.5). Each char is one byte (Latin-1), exactly as
    /// <see cref="PdfName.DecodeValue"/> reads names back, so names round-trip losslessly.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The name contains U+0000 (forbidden in names) or a character above U+00FF (not a single byte).
    /// </exception>
    private static void WriteName(MemoryStream buffer, string value)
    {
        foreach (char c in value)
        {
            if (c is '\0' or > '\u00FF')
            {
                throw new InvalidOperationException(
                    $"PDF name /{value} contains U+{(int)c:X4}: names cannot contain NUL, and each character must be a single (Latin-1) byte.");
            }
        }

        buffer.WriteByte((byte)'/');
        foreach (char c in value)
        {
            byte b = (byte)c;
            bool escape = b is < 0x21 or > 0x7E
                or (byte)'#' or (byte)'/' or (byte)'%' or (byte)'(' or (byte)')'
                or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}';
            if (escape)
            {
                buffer.WriteByte((byte)'#');
                buffer.WriteByte(HexDigit(b >> 4));
                buffer.WriteByte(HexDigit(b & 0xF));
            }
            else
            {
                buffer.WriteByte(b);
            }
        }
    }

    /// <summary>Writes a hex string <c>&lt;...&gt;</c> or an escaped literal string <c>(...)</c> (§7.3.4).</summary>
    private static void WriteString(MemoryStream buffer, PdfString value)
    {
        ReadOnlySpan<byte> bytes = value.Bytes.Span;
        if (value.IsHex)
        {
            buffer.WriteByte((byte)'<');
            foreach (byte b in bytes)
            {
                buffer.WriteByte(HexDigit(b >> 4));
                buffer.WriteByte(HexDigit(b & 0xF));
            }

            buffer.WriteByte((byte)'>');
            return;
        }

        buffer.WriteByte((byte)'(');
        foreach (byte b in bytes)
        {
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    buffer.WriteByte((byte)'\\');
                    buffer.WriteByte(b);
                    break;
                case (byte)'\n':
                    WriteAscii(buffer, "\\n");
                    break;
                case (byte)'\r':
                    WriteAscii(buffer, "\\r");
                    break;
                case (byte)'\t':
                    WriteAscii(buffer, "\\t");
                    break;
                case (byte)'\b':
                    WriteAscii(buffer, "\\b");
                    break;
                case (byte)'\f':
                    WriteAscii(buffer, "\\f");
                    break;
                case < 0x20 or > 0x7E:
                    // Always three octal digits, so a following digit can never be absorbed into the escape.
                    buffer.WriteByte((byte)'\\');
                    buffer.WriteByte((byte)('0' + ((b >> 6) & 7)));
                    buffer.WriteByte((byte)('0' + ((b >> 3) & 7)));
                    buffer.WriteByte((byte)('0' + (b & 7)));
                    break;
                default:
                    buffer.WriteByte(b);
                    break;
            }
        }

        buffer.WriteByte((byte)')');
    }

    private static byte HexDigit(int nibble) => (byte)(nibble < 10 ? '0' + nibble : 'A' + nibble - 10);

    private static void WriteAscii(MemoryStream buffer, string text)
    {
        foreach (char c in text)
        {
            buffer.WriteByte((byte)c);
        }
    }
}
