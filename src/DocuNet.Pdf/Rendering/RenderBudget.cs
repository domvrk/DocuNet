using DocuNet.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The work and memory budgets of one page render. Every loop whose length depends on the input charges this budget,
/// so a crafted content stream fails fast with an <see cref="ImageCodecException"/> instead of hanging or exhausting
/// memory.
/// </summary>
internal sealed class RenderBudget
{
    /// <summary>Deepest <c>q</c> nesting accepted.</summary>
    public const int MaxGraphicsStateDepth = 256;

    /// <summary>Most image draws (XObject or inline) on one page.</summary>
    public const int MaxImageDraws = 4096;

    /// <summary>Deepest nesting of form XObjects (deeper forms are skipped).</summary>
    public const int MaxFormDepth = 12;

    /// <summary>Most operators executed on one page, including those inside form XObjects.</summary>
    public const long MaxOperators = 4_000_000;

    /// <summary>
    /// Work charged per form XObject invocation (state clone, clip, lexer and interpreter set-up), so a fan-out of tiny
    /// forms is bounded by <see cref="MaxWork"/> rather than only by <see cref="MaxOperators"/>.
    /// </summary>
    public const long FormInvocationWork = 1024;

    /// <summary>Most segments (after curve flattening and stroke expansion) of one painted path.</summary>
    public const int MaxPathSegments = 2_000_000;

    private long _operators;
    private long _work;
    private long _allocated;
    private int _imageDraws;

    public RenderBudget(ImageDecodeLimits limits, long canvasPixels)
    {
        Limits = limits;
        MaxWork = Math.Max(256L * 1024 * 1024, canvasPixels * 64);
    }

    /// <summary>The caller's decode limits.</summary>
    public ImageDecodeLimits Limits { get; }

    /// <summary>
    /// The pixel-work budget: rasterized sub-scanline edge crossings, composited pixels and flattened points all count.
    /// </summary>
    public long MaxWork { get; }

    /// <summary>Counts one executed operator.</summary>
    /// <exception cref="ImageCodecException">The page executes more than <see cref="MaxOperators"/> operators.</exception>
    public void CountOperator()
    {
        if (++_operators > MaxOperators)
        {
            throw ImageCodecException.LimitExceeded($"PDF: the page executes more than {MaxOperators} content operators");
        }
    }

    /// <summary>Counts one image draw.</summary>
    /// <exception cref="ImageCodecException">The page draws more than <see cref="MaxImageDraws"/> images.</exception>
    public void CountImageDraw()
    {
        if (++_imageDraws > MaxImageDraws)
        {
            throw ImageCodecException.LimitExceeded($"PDF: the page draws more than {MaxImageDraws} images");
        }
    }

    /// <summary>Charges <paramref name="units"/> of rasterization work.</summary>
    /// <exception cref="ImageCodecException">The cumulative work exceeds <see cref="MaxWork"/>.</exception>
    public void AddWork(long units)
    {
        _work += Math.Max(0, units);
        if (_work > MaxWork)
        {
            throw ImageCodecException.LimitExceeded($"PDF: cumulative page render work exceeds the {MaxWork} unit budget");
        }
    }

    /// <summary>Checks one buffer against <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/> and charges it to the total.</summary>
    /// <exception cref="ImageCodecException">The buffer or the running total exceeds the limits.</exception>
    public void Allocate(long bytes)
    {
        CheckBuffer(bytes, Limits);
        _allocated += bytes;
        if (_allocated > Limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.LimitExceeded($"PDF: the buffers of one page render exceed the {Limits.MaxTotalPixelBytes} byte total limit");
        }
    }

    /// <summary>Checks one buffer size against <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/> without charging it.</summary>
    /// <exception cref="ImageCodecException">The buffer is too large.</exception>
    public static void CheckBuffer(long bytes, ImageDecodeLimits limits)
    {
        if (bytes < 0 || bytes > limits.MaxPixelBufferBytes || bytes > Array.MaxLength)
        {
            throw ImageCodecException.LimitExceeded($"PDF: rendered page buffer of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }
    }
}
