namespace DocuNet.Pdf.Html;

/// <summary>
/// Thrown when HTML cannot be converted because it exceeds a resource limit of <see cref="HtmlToPdfOptions"/>
/// (<see cref="HtmlToPdfOptions.MaxHtmlBytes"/>, <see cref="HtmlToPdfOptions.MaxDomDepth"/>,
/// <see cref="HtmlToPdfOptions.MaxDomNodes"/>, <see cref="HtmlToPdfOptions.MaxPages"/>, <see cref="HtmlToPdfOptions.MaxCssWork"/>
/// or the total decoded image budget of <see cref="HtmlToPdfOptions.ImageDecodeLimits"/>), because it nests elements
/// too deeply for the stack of the calling thread to lay out, or because its layout produces coordinates outside the
/// range a PDF page can hold.
/// </summary>
public sealed class HtmlToPdfException : Exception
{
    /// <summary>Creates an exception with a default message.</summary>
    public HtmlToPdfException()
        : base("The HTML could not be converted to PDF.")
    {
    }

    /// <summary>Creates an exception with the given message.</summary>
    /// <param name="message">The error message.</param>
    public HtmlToPdfException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with the given message and inner exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public HtmlToPdfException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
