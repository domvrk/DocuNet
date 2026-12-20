namespace DocuNet.Core.Imaging;

/// <summary>
/// A mirror axis, as applied by <see cref="RasterImage.Flip(FlipMode)"/>, <see cref="Documents.DocumentPage.Flip(FlipMode)"/>
/// and <see cref="Documents.Document.Flip(FlipMode)"/>.
/// </summary>
public enum FlipMode
{
    /// <summary>Mirrors left to right: a pixel at (x, y) moves to (<c>Width - 1 - x</c>, y).</summary>
    Horizontal = 0,

    /// <summary>Mirrors top to bottom: a pixel at (x, y) moves to (x, <c>Height - 1 - y</c>).</summary>
    Vertical = 1,
}

/// <summary>Validation helpers for <see cref="FlipMode"/>.</summary>
internal static class FlipModeHelpers
{
    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="mode"/> is a defined value.</summary>
    public static void ThrowIfUndefined(FlipMode mode, string paramName = "mode")
    {
        if (mode is not (FlipMode.Horizontal or FlipMode.Vertical))
        {
            throw new ArgumentOutOfRangeException(paramName, mode, "The flip must be Horizontal or Vertical.");
        }
    }
}
