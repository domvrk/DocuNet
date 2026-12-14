namespace DocuNet.Imaging;

/// <summary>
/// Thrown when an image file (PNG, JPEG, TIFF) is malformed, truncated, corrupt, unsupported,
/// or exceeds the configured <see cref="ImageDecodeLimits"/>.
/// </summary>
public class ImageCodecException : Exception
{
    /// <summary>Creates an exception with no extra details.</summary>
    public ImageCodecException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    public ImageCodecException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and an inner exception.</summary>
    public ImageCodecException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
