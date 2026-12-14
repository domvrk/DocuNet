namespace DocuNet.Pdf.Parsing;

/// <summary>Where an object lives, according to the cross-reference data.</summary>
internal enum PdfXrefEntryType
{
    /// <summary>The object number is free (deleted or never used). References to it resolve to <c>null</c>.</summary>
    Free = 0,

    /// <summary>The object is stored directly in the file at a byte offset ("n" entries, xref stream type 1).</summary>
    InUse = 1,

    /// <summary>The object is stored inside an object stream (<c>/Type /ObjStm</c>, xref stream type 2).</summary>
    Compressed = 2,
}

/// <summary>One cross-reference entry (§7.5.4 and §7.5.8.3).</summary>
/// <param name="Type">How the object is stored.</param>
/// <param name="Offset">
/// For <see cref="PdfXrefEntryType.InUse"/>: the byte offset of <c>N G obj</c>.
/// For <see cref="PdfXrefEntryType.Compressed"/>: the object number of the containing object stream.
/// </param>
/// <param name="Generation">
/// For <see cref="PdfXrefEntryType.InUse"/>/<see cref="PdfXrefEntryType.Free"/>: the generation number.
/// For <see cref="PdfXrefEntryType.Compressed"/>: the index of the object inside its object stream.
/// </param>
internal readonly record struct PdfXrefEntry(PdfXrefEntryType Type, long Offset, int Generation)
{
    /// <summary>For a compressed entry, the object number of the containing <c>/ObjStm</c>.</summary>
    public int ObjectStreamNumber => Type == PdfXrefEntryType.Compressed ? (int)Offset : 0;

    /// <summary>For a compressed entry, the object's index inside its <c>/ObjStm</c>.</summary>
    public int IndexInObjectStream => Type == PdfXrefEntryType.Compressed ? Generation : 0;

    /// <summary>Creates an entry for an object stored directly in the file.</summary>
    public static PdfXrefEntry InUse(long offset, int generation) => new(PdfXrefEntryType.InUse, offset, generation);

    /// <summary>Creates an entry for an object stored inside an object stream.</summary>
    public static PdfXrefEntry Compressed(int objectStreamNumber, int index) =>
        new(PdfXrefEntryType.Compressed, objectStreamNumber, index);

    /// <summary>Creates a free entry.</summary>
    public static PdfXrefEntry Free(int generation = 0) => new(PdfXrefEntryType.Free, 0, generation);
}
