using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>One entry of a stream's filter chain: the filter's canonical name plus its <c>/DecodeParms</c>.</summary>
/// <param name="Name">Canonical filter name (abbreviations such as <c>/Fl</c> are expanded to <c>FlateDecode</c>).</param>
/// <param name="DecodeParms">The resolved parameter dictionary, or null.</param>
public sealed record PdfFilterStep(string Name, PdfDictionary? DecodeParms);
