using DocuNet.Core.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>
/// Random access to the bytes of a TIFF file without loading it whole: positions are relative to where the file
/// starts in the underlying stream.
/// </summary>
/// <remarks>
/// Delegates stream spilling, temporary-file lifecycle, and reading in shared blocks to <see cref="WindowedByteSource"/>.
/// Several threads may read at the same time, each through its own <see cref="WindowedByteSource.Window"/>.
/// <see cref="Dispose"/> must not overlap a read; <see cref="TiffDecoder"/> makes it wait for the running renders.
/// </remarks>
internal sealed class TiffByteSource : IDisposable
{
    /// <summary>The largest non-seekable input kept in memory before spilling to a temporary file (4 MiB).</summary>
    internal const int SpillThresholdBytes = WindowedByteSource.SpillThresholdBytes;

    /// <summary>Test hook: when set (for the current async flow), told the path of every temporary file created.</summary>
    internal static readonly AsyncLocal<Action<string>?> TestTempFileCreated = new();

    private static readonly WindowedByteSourceProfile Profile = new()
    {
        FormatName = "TIFF",
        TempFilePrefix = "docunet-tiff-",
        CreateLimitExceededException = static (knownLength, maxBytes) => knownLength is { } remaining
            ? ImageCodecException.LimitExceeded($"TIFF: input of {remaining} bytes exceeds the {maxBytes} byte limit")
            : ImageCodecException.LimitExceeded($"TIFF: input exceeds the {maxBytes} byte limit"),
        CreateOutOfRangeException = static (position, length) =>
            new ImageCodecException($"TIFF: read of {length} bytes at offset {position} lies outside the file"),
        CreateUnexpectedEndException = static (endOffset, inner) =>
            new ImageCodecException($"TIFF: the input ended before offset {endOffset}", inner),
    };

    private readonly WindowedByteSource _source;

    private TiffByteSource(WindowedByteSource source) => _source = source;

    /// <summary>The length of the TIFF file in bytes.</summary>
    public long Length => _source.Length;

    /// <summary>The window of the thread that opened the source, used by the reads that name none.</summary>
    public WindowedByteSource.Window DefaultWindow => _source.DefaultWindow;

    /// <inheritdoc cref="WindowedByteSource.IsReadingOnCurrentThread"/>
    public bool IsReadingOnCurrentThread => _source.IsReadingOnCurrentThread;

    /// <summary>True when the bytes are held by this source (a spilled copy of a non-seekable input).</summary>
    public bool OwnsStream => _source.OwnsStream;

    /// <summary>True when the data was spilled to a temporary file.</summary>
    internal bool IsFileBacked => _source.IsFileBacked;

    /// <summary>
    /// Opens <paramref name="input"/>: in place when it is seekable, otherwise by copying it (memory, then a temporary
    /// file). Either way the input must not exceed <see cref="ImageDecodeLimits.MaxInputBytes"/>.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the limit.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The input limit is negative.</exception>
    public static TiffByteSource Open(Stream input, ImageDecodeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(input);
        long maxBytes = ValidateLimits(limits);
        return new TiffByteSource(WindowedByteSource.Open(input, maxBytes, Profile, TestTempFileCreated.Value));
    }

    /// <summary>
    /// Asynchronously opens <paramref name="input"/>. Only an exact <see cref="MemoryStream"/> or
    /// <see cref="FileStream"/> is read in place, as by <see cref="Open"/>; any other input is copied with asynchronous
    /// I/O only.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the limit.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The input limit is negative.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask<TiffByteSource> OpenAsync(Stream input, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        long maxBytes = ValidateLimits(limits);
        WindowedByteSource source = await WindowedByteSource
            .OpenAsync(input, maxBytes, Profile, cancellationToken, TestTempFileCreated.Value)
            .ConfigureAwait(false);
        return new TiffByteSource(source);
    }

    /// <summary>
    /// Fails when the caller's (not owned) input stream has been closed, so that rendering after closing it fails
    /// consistently rather than only once a read needs bytes that are not held.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The source or the caller's stream is closed.</exception>
    public void EnsureReadable() => _source.EnsureReadable(this, serializeStreamAccess: true);

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> through <see cref="DefaultWindow"/>.</summary>
    /// <exception cref="ImageCodecException">The range lies outside the file, or the stream ended early.</exception>
    public void Read(long position, Span<byte> destination) => Read(position, destination, DefaultWindow);

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> through
    /// <paramref name="window"/>, which no other thread may be using.
    /// </summary>
    /// <exception cref="ImageCodecException">The range lies outside the file, or the stream ended early.</exception>
    public void Read(long position, Span<byte> destination, WindowedByteSource.Window window) =>
        _source.Read(position, destination, window, this);

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>, also when the stream ends
    /// right after them, without disturbing a window: for batched reads of tables that are consumed alongside other data,
    /// such as a strip table read while the strips themselves stream through the window.
    /// </summary>
    /// <exception cref="ImageCodecException">The range lies outside the file, or the stream ended early.</exception>
    public void ReadTable(long position, Span<byte> destination) => _source.ReadExact(position, destination, this);

    /// <summary>
    /// Returns <paramref name="length"/> bytes at <paramref name="position"/>: a slice of the in-memory file when
    /// possible (no copy), otherwise the bytes read through <paramref name="window"/> into <paramref name="scratch"/>
    /// (grown as needed).
    /// </summary>
    public ReadOnlyMemory<byte> GetBytes(long position, int length, ref byte[]? scratch, WindowedByteSource.Window window) =>
        _source.GetBytes(position, length, ref scratch, window, this);

    /// <inheritdoc cref="WindowedByteSource.StopReading"/>
    public void StopReading() => _source.StopReading();

    public void Dispose() => _source.Dispose();

    private static long ValidateLimits(ImageDecodeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        long maxBytes = limits.MaxInputBytes;
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), maxBytes, "MaxInputBytes must not be negative.");
        }

        return maxBytes;
    }
}
