using System.Runtime.CompilerServices;

namespace DocuNet.Core.Internal;

/// <summary>Argument checks shared by the DocuNet libraries.</summary>
internal static class Guard
{
    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="value"/> is a finite number greater than
    /// zero (rejecting zero, negatives, <see cref="double.NaN"/> and infinities).
    /// </summary>
    public static double ThrowIfNotFinitePositive(double value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number greater than zero.");
        }

        return value;
    }
}
