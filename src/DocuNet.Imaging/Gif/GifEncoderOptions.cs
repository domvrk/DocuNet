using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Gif;

/// <summary>GIF encoder settings.</summary>
/// <remarks>
/// There is no setting for disposal methods: each page's <see cref="DocumentPage.FrameMetadata"/> disposal method is
/// written as given, and only an unspecified one is chosen by the encoder (<see cref="FrameDisposalMethod.RestoreToBackground"/>
/// when the page would otherwise shine through transparent parts of the next page; otherwise it is written as unspecified,
/// which viewers treat as <see cref="FrameDisposalMethod.None"/>). See <see cref="GifCodec"/>.
/// </remarks>
public sealed record GifEncoderOptions
{
    /// <summary>The default settings: Floyd–Steinberg dithering, the document's own repeat count, 100 ms per page without timing.</summary>
    public static readonly GifEncoderOptions Default = new();

    private readonly DitherMode _dither = DitherMode.FloydSteinberg;
    private readonly int? _repeatCount;
    private readonly TimeSpan _defaultFrameDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How pages with more colors than a GIF color table holds are mapped to a reduced palette. Pages with at most 256
    /// colors (including a transparent one) are always stored exactly.
    /// </summary>
    /// <remarks>
    /// Every <see cref="DitherMode"/> is supported. The error-diffusion modes (<see cref="DitherMode.FloydSteinberg"/>,
    /// <see cref="DitherMode.Atkinson"/>, <see cref="DitherMode.JarvisJudiceNinke"/>, <see cref="DitherMode.Stucki"/>)
    /// spread each opaque pixel's color error, per channel, to its neighbors with the mode's weights; the ordered modes
    /// (<see cref="DitherMode.Bayer4x4"/>, <see cref="DitherMode.Bayer8x8"/>) offset each pixel by its Bayer matrix cell,
    /// scaled to the typical distance between palette colors, before picking the nearest one. Transparent pixels neither
    /// take nor pass on an error.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="DitherMode"/>.</exception>
    public DitherMode Dither
    {
        get => _dither;
        init => _dither = Enum.IsDefined(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Undefined dither mode.");
    }

    /// <summary>
    /// How often the animation repeats after its first play (0 = indefinitely, at most 65535), overriding the document's
    /// <see cref="AnimationMetadata.RepeatCount"/>. Null (the default) uses the document's value. Where that has
    /// none, a document decoded from a GIF plays once, as its source did; any other document of several pages loops
    /// indefinitely. No value of this property means "play once": use <see cref="PlayOnce"/> for that.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside 0..65535.</exception>
    public int? RepeatCount
    {
        get => _repeatCount;
        init
        {
            if (value is { } count)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(count, ushort.MaxValue);
            }

            _repeatCount = value;
        }
    }

    /// <summary>
    /// True to write an animation that plays once and stops at its last frame, by leaving out the looping extension;
    /// default false. Takes precedence over <see cref="RepeatCount"/> and the document's <see cref="Document.Animation"/>.
    /// </summary>
    public bool PlayOnce { get; init; }

    /// <summary>
    /// How long a page without <see cref="DocumentPage.FrameMetadata"/> is shown in a document of several pages;
    /// default 100 ms.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan DefaultFrameDelay
    {
        get => _defaultFrameDelay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            _defaultFrameDelay = value;
        }
    }
}
