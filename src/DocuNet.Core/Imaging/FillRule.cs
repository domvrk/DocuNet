namespace DocuNet.Core.Imaging;

/// <summary>Decides which points are inside a self-intersecting or multi-contour polygon (as in SVG and PDF).</summary>
public enum FillRule
{
    /// <summary>A point is inside when a ray from it crosses the outline an odd number of times (overlaps make holes).</summary>
    EvenOdd,

    /// <summary>A point is inside when the outline winds around it a non-zero number of times (overlaps stay filled).</summary>
    NonZero,
}
