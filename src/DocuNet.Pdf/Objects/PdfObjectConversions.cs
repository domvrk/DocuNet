namespace DocuNet.Pdf.Objects;

/// <summary>
/// Shared conversion logic behind the typed <c>TryGetXxx</c> helpers of <see cref="PdfDictionary"/> and <see cref="PdfArray"/>.
/// </summary>
internal static class PdfObjectConversions
{
    /// <summary>Resolves <paramref name="value"/> (if a resolver is supplied) and casts it to <typeparamref name="T"/>.</summary>
    public static bool TryAs<T>(PdfObject? value, IPdfObjectResolver? resolver, out T result)
        where T : PdfObject
    {
        if (resolver is not null && value is PdfIndirectReference)
        {
            value = resolver.Resolve(value);
        }

        if (value is T typed)
        {
            result = typed;
            return true;
        }

        result = null!;
        return false;
    }

    public static bool TryGetLong(PdfObject? value, IPdfObjectResolver? resolver, out long result)
    {
        if (TryAs(value, resolver, out PdfObject resolved))
        {
            switch (resolved)
            {
                case PdfInteger integer:
                    result = integer.Value;
                    return true;

                // Some producers write integers as reals ("612.0"); accept them when they are whole numbers.
                case PdfReal real when double.IsInteger(real.Value) && Math.Abs(real.Value) < long.MaxValue:
                    result = (long)real.Value;
                    return true;
            }
        }

        result = 0;
        return false;
    }

    public static bool TryGetInt(PdfObject? value, IPdfObjectResolver? resolver, out int result)
    {
        if (TryGetLong(value, resolver, out long longValue) && longValue is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)longValue;
            return true;
        }

        result = 0;
        return false;
    }

    public static bool TryGetNumber(PdfObject? value, IPdfObjectResolver? resolver, out double result)
    {
        if (TryAs(value, resolver, out PdfObject resolved) && resolved.TryGetNumber(out result))
        {
            return true;
        }

        result = 0;
        return false;
    }

    public static bool TryGetBoolean(PdfObject? value, IPdfObjectResolver? resolver, out bool result)
    {
        if (TryAs(value, resolver, out PdfBoolean boolean))
        {
            result = boolean.Value;
            return true;
        }

        result = false;
        return false;
    }
}
