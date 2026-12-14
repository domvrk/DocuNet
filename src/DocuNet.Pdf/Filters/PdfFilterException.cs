namespace DocuNet.Pdf.Filters;

/// <summary>Thrown when a stream cannot be decoded (unsupported filter or corrupt data), or exceeds its output budget.</summary>
public class PdfFilterException : Exception
{
    /// <summary>Creates an exception with no extra details.</summary>
    public PdfFilterException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    public PdfFilterException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and an inner exception.</summary>
    public PdfFilterException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// True when decoding stopped because the output would exceed the decode budget
    /// (<see cref="PdfFilterPipeline.MaxDecodedStreamBytes"/>), false when the data is corrupt or unsupported.
    /// </summary>
    public bool IsLimitExceeded { get; init; }

    /// <summary>True when <paramref name="ex"/> is a decode-budget violation, which no recovery path may swallow.</summary>
    internal static bool IsLimit(Exception ex) => ex is PdfFilterException { IsLimitExceeded: true };

    /// <summary>Wraps this budget violation as a flagged <see cref="DocuNet.Imaging.ImageCodecException"/> (render/extract boundaries).</summary>
    internal DocuNet.Imaging.ImageCodecException ToLimitException(string context) =>
        new($"PDF: {context}: {Message}", this) { IsLimitExceeded = true };
}
