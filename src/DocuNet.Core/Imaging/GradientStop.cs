namespace DocuNet.Core.Imaging;

/// <summary>
/// One color of a gradient (see <see cref="RasterCanvas.FillLinearGradient(double, double, double, double, ReadOnlySpan{GradientStop}, BlendMode)"/>):
/// <paramref name="Color"/> at position <paramref name="Offset"/> along the gradient, from 0 (start) to 1 (end).
/// </summary>
/// <param name="Offset">The position along the gradient, a finite number from 0 to 1.</param>
/// <param name="Color">The color at that position (straight alpha).</param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="Offset"/> is NaN, infinite or outside <c>[0, 1]</c>.</exception>
public readonly record struct GradientStop(double Offset, RgbaColor Color)
{
    private readonly double _offset = ThrowIfInvalidOffset(Offset);

    /// <summary>The position along the gradient, from 0 (start) to 1 (end).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is NaN, infinite or outside <c>[0, 1]</c>.</exception>
    public double Offset
    {
        get => _offset;
        init => _offset = ThrowIfInvalidOffset(value);
    }

    private static double ThrowIfInvalidOffset(double offset)
    {
        if (!double.IsFinite(offset) || offset < 0 || offset > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Offset), offset, "A gradient stop offset must be a finite number from 0 to 1.");
        }

        return offset;
    }
}
