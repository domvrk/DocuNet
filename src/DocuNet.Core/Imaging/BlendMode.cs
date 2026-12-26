namespace DocuNet.Core.Imaging;

/// <summary>
/// How the colors of a source (an overlay image or a drawn shape) mix with the colors already on the backdrop, as
/// defined by W3C Compositing and Blending Level 1 (§ 10). Every mode is separable: it works on each of R, G and B
/// independently, with channels normalized to <c>[0, 1]</c>; <c>Cb</c> is the backdrop and <c>Cs</c> the source.
/// </summary>
/// <remarks>
/// The blended color replaces the source color only where the backdrop is opaque: the color that is then composited is
/// <c>(1 − αb) · Cs + αb · B(Cb, Cs)</c>, as the W3C model prescribes. <see cref="Add"/> and <see cref="Subtract"/> are
/// not part of the W3C list; they are the usual linear dodge and linear burn style arithmetic, clamped to <c>[0, 1]</c>.
/// </remarks>
public enum BlendMode
{
    /// <summary><c>B = Cs</c>: the source color replaces the backdrop color.</summary>
    Normal,

    /// <summary><c>B = Cb · Cs</c>: always darker; multiplying by white keeps the backdrop.</summary>
    Multiply,

    /// <summary><c>B = Cb + Cs − Cb · Cs</c>: always lighter; screening with black keeps the backdrop.</summary>
    Screen,

    /// <summary><c>B = HardLight(Cs, Cb)</c>: multiplies or screens depending on the backdrop.</summary>
    Overlay,

    /// <summary><c>B = min(Cb, Cs)</c>.</summary>
    Darken,

    /// <summary><c>B = max(Cb, Cs)</c>.</summary>
    Lighten,

    /// <summary><c>B = 0</c> if <c>Cb = 0</c>, else <c>1</c> if <c>Cs = 1</c>, else <c>min(1, Cb / (1 − Cs))</c>.</summary>
    ColorDodge,

    /// <summary><c>B = 1</c> if <c>Cb = 1</c>, else <c>0</c> if <c>Cs = 0</c>, else <c>1 − min(1, (1 − Cb) / Cs)</c>.</summary>
    ColorBurn,

    /// <summary><c>B = Multiply(Cb, 2 · Cs)</c> if <c>Cs ≤ 0.5</c>, else <c>Screen(Cb, 2 · Cs − 1)</c>.</summary>
    HardLight,

    /// <summary>
    /// <c>B = Cb − (1 − 2 · Cs) · Cb · (1 − Cb)</c> if <c>Cs ≤ 0.5</c>, else <c>Cb + (2 · Cs − 1) · (D(Cb) − Cb)</c> with
    /// <c>D(Cb) = ((16 · Cb − 12) · Cb + 4) · Cb</c> if <c>Cb ≤ 0.25</c> and <c>√Cb</c> otherwise.
    /// </summary>
    SoftLight,

    /// <summary><c>B = |Cb − Cs|</c>.</summary>
    Difference,

    /// <summary><c>B = Cb + Cs − 2 · Cb · Cs</c>.</summary>
    Exclusion,

    /// <summary><c>B = min(1, Cb + Cs)</c> (linear dodge).</summary>
    Add,

    /// <summary><c>B = max(0, Cb − Cs)</c>: the source is subtracted from the backdrop.</summary>
    Subtract,
}
