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
/// For outputs that only allow asynchronous I/O (ASP.NET Core response bodies with <c>AllowSynchronousIO = false</c>,
/// blob upload streams), create the writer with <see cref="CreateAsync"/> and use <see cref="WriteObjectAsync(PdfObject, CancellationToken)"/>,
/// <see cref="FinishAsync"/> and <see cref="FlushAsync"/>. Such a writer never writes synchronously: the synchronous
/// <see cref="WriteObject(PdfObject)"/> and <see cref="Finish"/> only queue their bytes in memory, and the next
/// asynchronous call writes them. A writer made with the constructor may use the asynchronous methods too.
/// </para>
/// <para>
/// If writing to the output throws (or an asynchronous write is cancelled once started), the writer becomes faulted,
/// drops any queued bytes and refuses all further writes, because the bytes on the stream no longer match its offset
/// bookkeeping. The writer is not thread-safe, and calls must not overlap: while an asynchronous method is writing,
/// every other call (synchronous or asynchronous) throws <see cref="InvalidOperationException"/>.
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

    /// <summary>How many bytes of small writes a writer made by <see cref="CreateBuffered"/> collects.</summary>
    private const int OutputBufferSize = 64 * 1024;

    private static readonly byte[] BinaryComment = [(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n'];

    private readonly Stream _output;
    private readonly List<long> _offsets = [0]; // index = object number; -1 = allocated but not yet written
    private MemoryStream _scratch = new();
    private bool _finished;
    private bool _faulted;

    /// <summary>True while an asynchronous method is writing <see cref="_pending"/>; every other operation is refused meanwhile.</summary>
    private bool _draining;

    /// <summary>
    /// True while output is queued in <see cref="_pending"/> instead of written: always for a writer made by
    /// <see cref="CreateAsync"/> or a deferring <see cref="CreateBuffered"/>, and during the synchronous part of each
    /// asynchronous method.
    /// </summary>
    private bool _deferOutput;

    /// <summary>Bytes already counted in <see cref="Position"/> but not yet written to the output, in order.</summary>
    private readonly List<ReadOnlyMemory<byte>> _pending = [];

    /// <summary>Creates a writer and immediately writes the <c>%PDF-x.y</c> header and the binary marker comment.</summary>
    /// <param name="output">The destination; it is written forward only and is not disposed.</param>
    /// <param name="version">The PDF version written in the header (default <c>1.4</c>).</param>
    /// <param name="initialOffset">
    /// For a non-seekable <paramref name="output"/>: the number of bytes already written to it before the header, so
    /// cross-reference offsets are absolute. When omitted, offsets count from the header (zero origin). Ignored for a
    /// seekable stream, whose <see cref="Stream.Position"/> is used instead.
    /// </param>
    public PdfWriter(Stream output, string version = "1.4", long initialOffset = 0)
        : this(output, version, initialOffset, deferOutput: false, bufferOutput: false)
    {
    }

    /// <summary>
    /// Creates a writer that only ever writes <paramref name="output"/> asynchronously, and writes the <c>%PDF-x.y</c>
    /// header and binary marker comment with <see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// Synchronous <see cref="WriteObject(PdfObject)"/> and <see cref="Finish"/> calls on the returned writer only queue
    /// bytes; they reach the output with the next <see cref="WriteObjectAsync(PdfObject, CancellationToken)"/>,
    /// <see cref="FinishAsync"/> or <see cref="FlushAsync"/>.
    /// </remarks>
    /// <param name="output">The destination; it is written forward only and is not disposed.</param>
    /// <param name="version">The PDF version written in the header (default <c>1.4</c>).</param>
    /// <param name="initialOffset">As for the constructor: bytes already written to a non-seekable output.</param>
    /// <param name="cancellationToken">Cancels writing the header.</param>
    public static async ValueTask<PdfWriter> CreateAsync(
        Stream output, string version = "1.4", long initialOffset = 0, CancellationToken cancellationToken = default)
    {
        var writer = new PdfWriter(output, version, initialOffset, deferOutput: true, bufferOutput: false);
        await writer.WritePendingAsync(cancellationToken).ConfigureAwait(false);
        return writer;
    }

    /// <summary>
    /// A writer for callers that write the whole document themselves: small writes are collected into blocks of about
    /// 64 KB, larger ones go straight to <paramref name="output"/>, and <see cref="Finish"/>, <see cref="FinishAsync"/>
    /// or <see cref="FlushAsync"/> writes the rest. A document given up part-way loses what is still collected.
    /// </summary>
    /// <param name="output">The destination; it is written forward only and is not disposed.</param>
    /// <param name="version">The PDF version written in the header.</param>
    /// <param name="deferOutput">
    /// True to write asynchronously only: all output (the header included) is queued until the next asynchronous call.
    /// </param>
    internal static PdfWriter CreateBuffered(Stream output, string version = "1.4", bool deferOutput = false) =>
        new(output, version, initialOffset: 0, deferOutput, bufferOutput: true);

    private PdfWriter(Stream output, string version, long initialOffset, bool deferOutput, bool bufferOutput)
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

        // The buffer is never disposed: that would close the caller's stream, or retry a write that failed. Writes to a
        // plain MemoryStream are cheaper than allocating a buffer for them.
        _output = bufferOutput && output.GetType() != typeof(MemoryStream) ? new BufferedStream(output, OutputBufferSize) : output;
        _deferOutput = deferOutput;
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
    public PdfIndirectReference WriteObject(PdfObject value) => WriteNewObject(value, CancellationToken.None);

    /// <summary>Writes <paramref name="value"/> as the indirect object previously reserved with <see cref="Allocate"/>.</summary>
    /// <exception cref="InvalidOperationException">The object was not allocated by this writer or was already written.</exception>
    public void WriteObject(PdfIndirectReference reference, PdfObject value) => WriteReservedObject(reference, value, CancellationToken.None);

    private PdfIndirectReference WriteNewObject(PdfObject value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        EnsureNotFinished();

        int number = _offsets.Count;
        SerializeIndirect(number, value);
        cancellationToken.ThrowIfCancellationRequested(); // serializing can take a while; nothing is committed yet
        EnsureOffsetFits(number);
        _offsets.Add(-1);
        Commit(number);
        return new PdfIndirectReference(number, 0);
    }

    private void WriteReservedObject(PdfIndirectReference reference, PdfObject value, CancellationToken cancellationToken)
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
        cancellationToken.ThrowIfCancellationRequested(); // serializing can take a while; nothing is committed yet
        Commit(number);
    }

    /// <summary>
    /// Asynchronously allocates a new object number and writes <paramref name="value"/> as that indirect object (see
    /// <see cref="WriteObject(PdfObject)"/>), writing the output with asynchronous I/O only.
    /// </summary>
    /// <remarks>
    /// Cancellation is checked before anything is committed: a token that is already cancelled leaves the writer
    /// untouched. Once the object is committed, a failure or cancellation while writing it faults the writer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another asynchronous operation on this writer is still writing.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<PdfIndirectReference> WriteObjectAsync(PdfObject value, CancellationToken cancellationToken = default)
    {
        EnsureNotFinished();
        cancellationToken.ThrowIfCancellationRequested();
        PdfIndirectReference reference = Deferred(() => WriteNewObject(value, cancellationToken));
        await DrainAsync(flush: false, cancellationToken).ConfigureAwait(false);
        return reference;
    }

    /// <summary>
    /// Asynchronously writes <paramref name="value"/> as the indirect object previously reserved with
    /// <see cref="Allocate"/> (see <see cref="WriteObject(PdfIndirectReference, PdfObject)"/>).
    /// </summary>
    /// <remarks>As for <see cref="WriteObjectAsync(PdfObject, CancellationToken)"/>.</remarks>
    /// <exception cref="InvalidOperationException">Another asynchronous operation on this writer is still writing.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask WriteObjectAsync(PdfIndirectReference reference, PdfObject value, CancellationToken cancellationToken = default)
    {
        EnsureNotFinished();
        cancellationToken.ThrowIfCancellationRequested();
        Deferred(() =>
        {
            WriteReservedObject(reference, value, cancellationToken);
            return true;
        });
        await DrainAsync(flush: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously writes the cross-reference table and trailer (see <see cref="Finish"/>) and flushes the output,
    /// with asynchronous I/O only.
    /// </summary>
    /// <remarks>
    /// Cancellation is checked before the trailer is committed; once it is, a failure or cancellation while writing or
    /// flushing faults the writer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another asynchronous operation on this writer is still writing.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask FinishAsync(PdfIndirectReference root, PdfIndirectReference? info = null, CancellationToken cancellationToken = default)
    {
        EnsureNotFinished();
        cancellationToken.ThrowIfCancellationRequested();
        Deferred(() =>
        {
            FinishCore(root, info, cancellationToken);
            return true;
        });
        await DrainAsync(flush: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes any queued bytes and flushes the output, asynchronously.</summary>
    /// <remarks>
    /// A token that is already cancelled leaves the queue intact (nothing has been written); a write or flush that fails
    /// or is cancelled once started faults the writer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A previous write to the output failed, or another asynchronous operation on this writer is still writing.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        EnsureUsable();
        cancellationToken.ThrowIfCancellationRequested();
        await DrainAsync(flush: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the queued bytes to the output asynchronously (without flushing it). Cancellation before the first write
    /// leaves the queue intact; a write that fails or is cancelled part-way faults the writer.
    /// </summary>
    internal async ValueTask WritePendingAsync(CancellationToken cancellationToken)
    {
        EnsureUsable();
        cancellationToken.ThrowIfCancellationRequested();
        await DrainAsync(flush: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes <see cref="_pending"/> to the output (and flushes it when <paramref name="flush"/>), rejecting any other
    /// operation on the writer while it runs. Any exception once it has started (a failed or cancelled write or flush)
    /// faults the writer and drops the queue: the output may hold part of the queued bytes, so neither retrying nor
    /// keeping the buffers would help.
    /// </summary>
    private async ValueTask DrainAsync(bool flush, CancellationToken cancellationToken)
    {
        if (_pending.Count == 0 && !flush)
        {
            return;
        }

        _draining = true;
        try
        {
            foreach (ReadOnlyMemory<byte> pending in _pending)
            {
                await _output.WriteAsync(pending, cancellationToken).ConfigureAwait(false);
            }

            _pending.Clear();
            if (flush)
            {
                await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            _faulted = true;
            _pending.Clear();
            throw;
        }
        finally
        {
            _draining = false;
        }
    }

    /// <summary>Runs <paramref name="operation"/> with output queued rather than written.</summary>
    private T Deferred<T>(Func<T> operation)
    {
        bool previous = _deferOutput;
        _deferOutput = true;
        try
        {
            return operation();
        }
        finally
        {
            _deferOutput = previous;
        }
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
        if (_deferOutput)
        {
            // Hand the serialized object over to the queue as it is (a page image is not copied again).
            _pending.Add(_scratch.GetBuffer().AsMemory(0, (int)_scratch.Length));
            Position += _scratch.Length;
            _scratch = new MemoryStream();
        }
        else
        {
            WriteRaw(_scratch.GetBuffer().AsSpan(0, (int)_scratch.Length));
        }

        _offsets[number] = offset;
    }

    /// <summary>
    /// Writes the cross-reference table, the trailer (<c>/Size</c>, <c>/Root</c>, optional <c>/Info</c>),
    /// <c>startxref</c> and <c>%%EOF</c>, then flushes the output. No further objects may be written.
    /// </summary>
    /// <exception cref="InvalidOperationException">An allocated object was never written, or the writer is finished.</exception>
    public void Finish(PdfIndirectReference root, PdfIndirectReference? info = null) => FinishCore(root, info, CancellationToken.None);

    private void FinishCore(PdfIndirectReference root, PdfIndirectReference? info, CancellationToken cancellationToken)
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
        byte[] xref = Encoding.ASCII.GetBytes(builder.ToString());

        _scratch.SetLength(0);
        WriteDirect(_scratch, new PdfDictionary(trailer), depth: 0);
        WriteAscii(_scratch, "\nstartxref\n");
        WriteAscii(_scratch, xrefOffset.ToString(CultureInfo.InvariantCulture));
        WriteAscii(_scratch, "\n%%EOF\n");

        // Building the table can take a while for large documents; nothing is committed yet.
        cancellationToken.ThrowIfCancellationRequested();
        WriteRaw(xref);
        WriteRaw(_scratch.GetBuffer().AsSpan(0, (int)_scratch.Length));

        if (_deferOutput)
        {
            // Queued: the asynchronous caller (FinishAsync, or FlushAsync for a CreateAsync writer) writes and flushes.
            _finished = true;
            return;
        }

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
    /// Serializes a PDF object (including streams) to PDF syntax bytes.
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

    /// <summary>
    /// Formats a real number object for PDF with full <see cref="double"/> precision: the shortest decimal that reads back
    /// as exactly <paramref name="value"/>, invariant culture, never exponent notation (which PDF does not allow).
    /// </summary>
    /// <remarks>
    /// Used for <see cref="PdfReal"/> objects, so copied page boxes and resource numbers keep their exact values;
    /// <see cref="FormatReal"/> (6 decimals) is for generated content-stream operands.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is NaN or infinite.</exception>
    internal static string FormatRealExact(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "PDF real numbers must be finite.");
        }

        // "R" gives the shortest round-trippable digits, but may use exponent notation: expand it.
        string text = value.ToString("R", CultureInfo.InvariantCulture);
        int e = text.IndexOfAny(['E', 'e']);
        if (e < 0)
        {
            return text == "-0" ? "0" : text;
        }

        int exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        ReadOnlySpan<char> mantissa = text.AsSpan(0, e);
        bool negative = mantissa.Length > 0 && mantissa[0] == '-';
        if (negative)
        {
            mantissa = mantissa[1..];
        }

        int dot = mantissa.IndexOf('.');
        string digits = dot < 0 ? mantissa.ToString() : string.Concat(mantissa[..dot], mantissa[(dot + 1)..]);
        int integerDigits = (dot < 0 ? mantissa.Length : dot) + exponent; // digits before the decimal point

        var result = new StringBuilder(digits.Length + Math.Abs(exponent) + 3);
        if (negative)
        {
            result.Append('-');
        }

        if (integerDigits <= 0)
        {
            result.Append("0.").Append('0', -integerDigits).Append(digits);
        }
        else if (integerDigits >= digits.Length)
        {
            result.Append(digits).Append('0', integerDigits - digits.Length);
        }
        else
        {
            result.Append(digits, 0, integerDigits).Append('.').Append(digits, integerDigits, digits.Length - integerDigits);
        }

        return result.ToString();
    }

    private void WriteRaw(ReadOnlySpan<byte> bytes)
    {
        if (_deferOutput)
        {
            _pending.Add(bytes.ToArray());
            Position += bytes.Length;
            return;
        }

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
        EnsureUsable();
        if (_finished)
        {
            throw new InvalidOperationException("The PDF trailer has already been written.");
        }
    }

    /// <summary>Throws when the writer is faulted, or while an asynchronous write is in flight (overlapping calls).</summary>
    private void EnsureUsable()
    {
        if (_faulted)
        {
            throw new InvalidOperationException("A previous write to the output failed; the PDF is incomplete and cannot be continued.");
        }

        if (_draining)
        {
            throw new InvalidOperationException(
                "An asynchronous write on this PdfWriter is still in progress; await it before calling the writer again (it is not thread-safe).");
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
                WriteAscii(buffer, FormatRealExact(real.Value));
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
