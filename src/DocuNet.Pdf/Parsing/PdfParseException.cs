namespace DocuNet.Pdf.Parsing;

/// <summary>Thrown when PDF bytes cannot be parsed.</summary>
public class PdfParseException : Exception
{
    /// <summary>Creates an exception with no extra details.</summary>
    public PdfParseException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    public PdfParseException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and an inner exception.</summary>
    public PdfParseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates an exception that records the byte offset at which parsing failed.</summary>
    public PdfParseException(string message, long offset)
        : base($"{message} (at byte offset {offset})")
    {
        Offset = offset;
    }

    /// <summary>The byte offset in the input where the problem was detected, or -1 if unknown.</summary>
    public long Offset { get; } = -1;

    /// <summary>
    /// True when the input stream ended before the length it had when it was opened. That says nothing about the PDF, so it
    /// must reach the caller like any other I/O error: code that tolerates malformed data must not take it for that and
    /// replace what could not be read by nothing.
    /// </summary>
    internal bool IsInputFailure { get; init; }

    /// <summary>True when <paramref name="exception"/> is an <see cref="IsInputFailure"/>.</summary>
    internal static bool IsInput(Exception exception) => exception is PdfParseException { IsInputFailure: true };
}
