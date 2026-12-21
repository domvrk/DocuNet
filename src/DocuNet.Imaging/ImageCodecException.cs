namespace DocuNet.Imaging;

/// <summary>
/// Thrown when an image file (PNG, JPEG, TIFF, BMP, GIF, WebP) is malformed, truncated, corrupt, unsupported,
/// or exceeds the configured <see cref="ImageDecodeLimits"/>.
/// </summary>
/// <remarks>
/// A violation of a resource budget (an <see cref="ImageDecodeLimits"/> value or a renderer work cap) is flagged by
/// <see cref="IsLimitExceeded"/>. Lenient (error-recovering) decoders and renderers may skip corrupt data, but they
/// never swallow a limit violation: the budgets hold in every mode.
/// </remarks>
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

    /// <summary>
    /// True when the input was rejected because it exceeds a resource budget (size, buffer, page or work limit),
    /// false when the data itself is corrupt or unsupported.
    /// </summary>
    public bool IsLimitExceeded { get; init; }

    /// <summary>Creates an exception for a resource budget violation (<see cref="IsLimitExceeded"/> is true).</summary>
    public static ImageCodecException LimitExceeded(string message) => new(message) { IsLimitExceeded = true };

    /// <summary>
    /// True when the exceeded budget is one for decoded pixels (<see cref="ImageDecodeLimits.MaxPixelBufferBytes"/> or
    /// <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>), false for any other limit (dimensions, pages, input size).
    /// </summary>
    internal bool IsPixelLimitExceeded { get; private init; }

    /// <summary>
    /// Creates an exception for a violated pixel budget (<see cref="IsLimitExceeded"/> and <see cref="IsPixelLimitExceeded"/> are true).
    /// </summary>
    internal static ImageCodecException PixelLimitExceeded(string message) => new(message) { IsLimitExceeded = true, IsPixelLimitExceeded = true };
}
