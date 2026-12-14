namespace DocuNet.Core.Codecs;

/// <summary>
/// Optional internal hook for codecs whose <see cref="IFormatCodec.CanDecode"/> searches past offset 0 (such as PDF
/// allowing leading junk bytes), so <see cref="CodecRegistry"/> can give exact offset-0 magic numbers precedence in
/// pass 1 before falling back to full-header scanning in pass 2.
/// </summary>
internal interface ILeadingSignatureCodec
{
    bool CanDecodeLeading(ReadOnlySpan<byte> header);
}
