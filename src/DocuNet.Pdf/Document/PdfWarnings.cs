namespace DocuNet.Pdf;

/// <summary>
/// The recovery mode, cancellation and the bounded, de-duplicated warning list of one operation (a page render or image
/// extraction). A null <see cref="PdfWarnings"/> or one with <see cref="Lenient"/> false means strict behaviour.
/// </summary>
internal sealed class PdfWarnings(bool lenient, int maxWarnings)
{
    private readonly List<string> _messages = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    /// <summary>Strict: nothing is recovered and nothing is recorded.</summary>
    public static PdfWarnings Strict { get; } = new(lenient: false, maxWarnings: 0);

    /// <summary>True to recover from corrupt data (never from a limit violation).</summary>
    public bool Lenient { get; } = lenient;

    /// <summary>Cancels the operation; checked by its long-running steps.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>The recorded warnings, in the order they occurred.</summary>
    public IReadOnlyList<string> Messages => _messages;

    /// <summary>Records <paramref name="message"/> unless it was already recorded or the list is full.</summary>
    public void Add(string message)
    {
        if (_messages.Count < maxWarnings && _seen.Add(message))
        {
            _messages.Add(message);
        }
    }
}
