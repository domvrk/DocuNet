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

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="value"/> is a finite number of at least
    /// zero (rejecting negatives, <see cref="double.NaN"/> and infinities).
    /// </summary>
    public static double ThrowIfNotFiniteNonNegative(double value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number of at least zero.");
        }

        return value;
    }

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="value"/> is a defined value of
    /// <typeparamref name="TEnum"/>.
    /// </summary>
    public static void ThrowIfUndefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"The value is not a defined {typeof(TEnum).Name}.");
        }
    }
}
