namespace DocuNet.Core.Imaging;

/// <summary>
/// The Porter–Duff operator that decides how much of the (blended) source and of the backdrop survive, as defined by
/// W3C Compositing and Blending Level 1 (§ 9.1). With straight-alpha source <c>(Cs, αs)</c> and backdrop
/// <c>(Cb, αb)</c>, each operator chooses the fractions <c>Fa</c> and <c>Fb</c> in
/// <c>αo = αs · Fa + αb · Fb</c> and <c>co = αs · Fa · Cs' + αb · Fb · Cb</c> (premultiplied), where <c>Cs'</c> is the
/// source color after the <see cref="BlendMode"/> is applied; the stored color is <c>co / αo</c>.
/// </summary>
public enum AlphaCompositionMode
{
    /// <summary>Source over backdrop (the default): <c>Fa = 1</c>, <c>Fb = 1 − αs</c>.</summary>
    SrcOver,

    /// <summary>Source only, the backdrop is replaced: <c>Fa = 1</c>, <c>Fb = 0</c>.</summary>
    Src,

    /// <summary>Source where the backdrop is, over the backdrop: <c>Fa = αb</c>, <c>Fb = 1 − αs</c>.</summary>
    SrcAtop,

    /// <summary>Source where the backdrop is: <c>Fa = αb</c>, <c>Fb = 0</c>.</summary>
    SrcIn,

    /// <summary>Source where the backdrop is not: <c>Fa = 1 − αb</c>, <c>Fb = 0</c>.</summary>
    SrcOut,

    /// <summary>
    /// The backdrop is kept unchanged: <c>Fa = 0</c>, <c>Fb = 1</c>. No pixel is rewritten, so even the color stored in
    /// fully transparent pixels is kept, byte for byte.
    /// </summary>
    Dest,

    /// <summary>Backdrop over source: <c>Fa = 1 − αb</c>, <c>Fb = 1</c>.</summary>
    DestOver,

    /// <summary>Backdrop where the source is, over the source: <c>Fa = 1 − αb</c>, <c>Fb = αs</c>.</summary>
    DestAtop,

    /// <summary>Backdrop where the source is: <c>Fa = 0</c>, <c>Fb = αs</c>.</summary>
    DestIn,

    /// <summary>Backdrop where the source is not: <c>Fa = 0</c>, <c>Fb = 1 − αs</c>.</summary>
    DestOut,

    /// <summary>Nothing survives: <c>Fa = 0</c>, <c>Fb = 0</c>.</summary>
    Clear,

    /// <summary>Source where the backdrop is not, and backdrop where the source is not: <c>Fa = 1 − αb</c>, <c>Fb = 1 − αs</c>.</summary>
    Xor,
}
