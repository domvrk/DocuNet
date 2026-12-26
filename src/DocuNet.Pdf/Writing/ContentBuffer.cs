using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// A growable byte buffer that content-stream operators are written straight into, without building strings first.
/// </summary>
/// <remarks>
/// Appended bytes are pending until <see cref="Commit"/>: <see cref="DiscardPending"/> drops whatever a failed drawing
/// call left behind, so <see cref="Committed"/> never contains half an operator.
/// </remarks>
internal sealed class ContentBuffer
{
    private const int InitialCapacity = 256;

    /// <summary>The decimals <see cref="PdfWriter.FormatReal"/> keeps, as a scale factor.</summary>
    private const int Millionths = 1_000_000;

    /// <summary>
    /// Magnitudes below this are formatted here. Their millionths stay below 2^40, so scaling them is off by less than
    /// 0.0001 and they keep at least 9 decimals when rounded to 15 significant digits.
    /// </summary>
    private const double FixedPointLimit = 1e6;

    /// <summary>
    /// How close to half a millionth a value is left to <see cref="PdfWriter.FormatReal"/>. It rounds twice (to 15
    /// significant digits, then to 6 decimals), which moves a value by up to 0.0005 millionths, and scaling adds less
    /// than 0.0001: outside this margin both ways of rounding give the same digits.
    /// </summary>
    private const double TieMargin = 0.001;

    /// <summary>The most bytes a value below <see cref="FixedPointLimit"/> takes: sign, 7 digits, point, 6 decimals.</summary>
    private const int MaxFixedPointLength = 15;

    private byte[] _bytes = [];
    private int _length;
    private int _committed;

    /// <summary>The bytes of all committed operators.</summary>
    public ReadOnlySpan<byte> Committed => _bytes.AsSpan(0, _committed);

    /// <summary>Keeps everything appended so far.</summary>
    public void Commit() => _committed = _length;

    /// <summary>Drops everything appended since the last <see cref="Commit"/>.</summary>
    public void DiscardPending() => _length = _committed;

    /// <summary>Appends <paramref name="bytes"/> unchanged.</summary>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Reserve(bytes.Length));
        _length += bytes.Length;
    }

    /// <summary>Appends ASCII text.</summary>
    public void Append(string ascii) => _length += Encoding.ASCII.GetBytes(ascii, Reserve(ascii.Length));

    /// <summary>Appends exactly the text <see cref="PdfWriter.FormatReal"/> returns, or throws like it does.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value cannot be written as a finite PDF number.</exception>
    public void Append(double value)
    {
        double magnitude = Math.Abs(value);
        if (magnitude < FixedPointLimit)
        {
            double scaled = magnitude * Millionths;
            double floor = Math.Floor(scaled);
            double fraction = scaled - floor;
            if (Math.Abs(fraction - 0.5) > TieMargin)
            {
                AppendMillionths((long)floor + (fraction > 0.5 ? 1 : 0), value < 0);
                return;
            }
        }

        // A possible rounding tie, a large value, or one that is not finite.
        Append(PdfWriter.FormatReal(value));
    }

    /// <summary>Appends <paramref name="operators"/> and a line feed.</summary>
    public void AppendLine(ReadOnlySpan<byte> operators)
    {
        Append(operators);
        Append("\n"u8);
    }

    /// <summary>
    /// Appends operators with operands and a line feed: numbers as PDF reals and colors as their three RGB components.
    /// </summary>
    /// <param name="line">The interpolated string, which has written itself to this buffer already.</param>
    public void AppendLine([InterpolatedStringHandlerArgument("")] LineHandler line)
    {
        _ = line;
        Append("\n"u8);
    }

    /// <summary>
    /// Appends a PDF literal string <c>(...)</c>, escaping <c>\</c>, parentheses, control and non-ASCII bytes (§7.3.4.2).
    /// </summary>
    public void AppendLiteralString(ReadOnlySpan<byte> bytes)
    {
        Append("("u8);
        int copied = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] is < 0x20 or > 0x7E or (byte)'(' or (byte)')' or (byte)'\\')
            {
                Append(bytes[copied..i]);
                AppendEscaped(bytes[i]);
                copied = i + 1;
            }
        }

        Append(bytes[copied..]);
        Append(")"u8);
    }

    private void AppendEscaped(byte value)
    {
        switch (value)
        {
            case (byte)'(' or (byte)')' or (byte)'\\':
                Append([(byte)'\\', value]);
                break;
            case (byte)'\n':
                Append("\\n"u8);
                break;
            case (byte)'\r':
                Append("\\r"u8);
                break;
            case (byte)'\t':
                Append("\\t"u8);
                break;
            default:
                Append([(byte)'\\', (byte)('0' + (value >> 6)), (byte)('0' + ((value >> 3) & 7)), (byte)('0' + (value & 7))]);
                break;
        }
    }

    /// <summary>Appends <paramref name="value"/> / 1,000,000 without trailing zeros; a zero has no sign.</summary>
    private void AppendMillionths(long value, bool negative)
    {
        Span<byte> target = Reserve(MaxFixedPointLength);
        int length = 0;
        if (negative && value != 0)
        {
            target[length++] = (byte)'-';
        }

        (long whole, long decimals) = Math.DivRem(value, Millionths);
        bool formatted = whole.TryFormat(target[length..], out int digits, default, CultureInfo.InvariantCulture);
        Debug.Assert(formatted);
        length += digits;
        if (decimals != 0)
        {
            target[length++] = (byte)'.';
            long unit = Millionths / 10;
            while (decimals != 0)
            {
                (long digit, decimals) = Math.DivRem(decimals, unit);
                target[length++] = (byte)('0' + digit);
                unit /= 10;
            }
        }

        _length += length;
    }

    /// <summary>The free space after the last byte, at least <paramref name="count"/> bytes long.</summary>
    private Span<byte> Reserve(int count)
    {
        long needed = (long)_length + count;
        if (needed > _bytes.Length)
        {
            // Past Array.MaxLength the allocation itself throws OutOfMemoryException.
            byte[] grown = new byte[Math.Max(needed, Math.Clamp(_bytes.Length * 2L, InitialCapacity, Array.MaxLength))];
            _bytes.AsSpan(0, _length).CopyTo(grown);
            _bytes = grown;
        }

        return _bytes.AsSpan(_length);
    }

    /// <summary>Writes the parts of an interpolated string straight into a <see cref="ContentBuffer"/>.</summary>
    [InterpolatedStringHandler]
    internal readonly struct LineHandler
    {
        private readonly ContentBuffer _buffer;

        public LineHandler(int literalLength, int formattedCount, ContentBuffer buffer)
        {
            _ = literalLength;
            _ = formattedCount;
            _buffer = buffer;
        }

        public void AppendLiteral(string value) => _buffer.Append(value);

        public void AppendFormatted(string value) => _buffer.Append(value);

        public void AppendFormatted(double value) => _buffer.Append(value);

        public void AppendFormatted(RgbaColor value)
        {
            _buffer.Append(value.R / 255.0);
            _buffer.Append(" "u8);
            _buffer.Append(value.G / 255.0);
            _buffer.Append(" "u8);
            _buffer.Append(value.B / 255.0);
        }
    }
}
