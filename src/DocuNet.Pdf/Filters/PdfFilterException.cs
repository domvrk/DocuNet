namespace DocuNet.Pdf.Filters;

/// <summary>Thrown when a stream cannot be decoded (unsupported filter or corrupt data).</summary>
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
}
