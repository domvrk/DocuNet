namespace DocuNet.Core.Documents;

/// <summary>
/// What happens to the area a frame was drawn in after the frame has been shown and before the next one is drawn.
/// The values are those of the disposal method field of a GIF89a Graphic Control Extension.
/// </summary>
public enum FrameDisposalMethod
{
    /// <summary>Nothing was specified; viewers leave the frame in place, as for <see cref="None"/>.</summary>
    Unspecified = 0,

    /// <summary>The frame is left in place and the next one is drawn over it.</summary>
    None = 1,

    /// <summary>The area of the frame is cleared to the background, which viewers treat as transparent.</summary>
    RestoreToBackground = 2,

    /// <summary>The area of the frame is restored to what it showed before the frame was drawn.</summary>
    RestoreToPrevious = 3,
}

/// <summary>Timing and disposal of one animation frame (see <see cref="DocumentPage.FrameMetadata"/>).</summary>
public sealed record AnimationFrameMetadata
{
    private readonly TimeSpan _delay = TimeSpan.Zero;
    private readonly FrameDisposalMethod _disposalMethod = FrameDisposalMethod.Unspecified;

    /// <summary>
    /// How long the frame is shown before the next one; default <see cref="TimeSpan.Zero"/>. A format may store it less
    /// precisely (GIF: hundredths of a second).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan Delay
    {
        get => _delay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _delay = value;
        }
    }

    /// <summary>
    /// What happens to the frame after it has been shown; default <see cref="FrameDisposalMethod.Unspecified"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="FrameDisposalMethod"/>.</exception>
    public FrameDisposalMethod DisposalMethod
    {
        get => _disposalMethod;
        init => _disposalMethod = Enum.IsDefined(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Undefined frame disposal method.");
    }
}

/// <summary>Settings of an animation as a whole (see <see cref="Document.Animation"/>).</summary>
public sealed record AnimationMetadata
{
    private readonly int _repeatCount;

    /// <summary>
    /// How often the animation is repeated after it has played once: 0 (the default) loops indefinitely, a positive
    /// number repeats it that many times after the first play. An animation that plays only once has no
    /// <see cref="AnimationMetadata"/> when decoded; to encode one, see the options of the encoder (for a GIF,
    /// <c>GifEncoderOptions.PlayOnce</c>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int RepeatCount
    {
        get => _repeatCount;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _repeatCount = value;
        }
    }
}
