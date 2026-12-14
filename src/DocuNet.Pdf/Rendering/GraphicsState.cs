namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The graphics state of §8.4 (plus the text state parameters of §9.3), saved by <c>q</c> and restored by <c>Q</c>.
/// </summary>
internal sealed class GraphicsState
{
    /// <summary>The current transformation matrix: user space → page space (points).</summary>
    public PdfMatrix Ctm { get; set; } = PdfMatrix.Identity;

    /// <summary>The device's current clipping region (null for devices that do not track one).</summary>
    public ClipRegion? Clip { get; set; }

    /// <summary>True once any <c>W</c> / <c>W*</c> clip, text clip (or form bounding box) has been applied.</summary>
    public bool IsClipped { get; set; }

    public PdfColorSpace FillSpace { get; set; } = PdfColorSpace.DeviceGray;

    public PdfColorSpace StrokeSpace { get; set; } = PdfColorSpace.DeviceGray;

    public RgbColor FillColor { get; set; } = RgbColor.Black;

    public RgbColor StrokeColor { get; set; } = RgbColor.Black;

    /// <summary>Constant fill opacity (<c>/ca</c>).</summary>
    public double FillAlpha { get; set; } = 1;

    /// <summary>Constant stroke opacity (<c>/CA</c>).</summary>
    public double StrokeAlpha { get; set; } = 1;

    /// <summary>True when an <c>/ExtGState</c> selected a blend mode other than <c>/Normal</c> (<c>/BM</c>).</summary>
    public bool HasNonDefaultBlendMode { get; set; }

    /// <summary>True when an <c>/ExtGState</c> selected a soft mask (<c>/SMask</c> other than <c>/None</c>).</summary>
    public bool HasSoftMask { get; set; }

    public double LineWidth { get; set; } = 1;

    public LineCap LineCap { get; set; } = LineCap.Butt;

    public LineJoin LineJoin { get; set; } = LineJoin.Miter;

    public double MiterLimit { get; set; } = 10;

    public double[] Dash { get; set; } = [];

    public double DashPhase { get; set; }

    /// <summary>Character spacing (<c>Tc</c>), unscaled text space units.</summary>
    public double CharSpacing { get; set; }

    /// <summary>Word spacing (<c>Tw</c>).</summary>
    public double WordSpacing { get; set; }

    /// <summary>Horizontal scaling (<c>Tz</c> / 100).</summary>
    public double HorizontalScaling { get; set; } = 1;

    /// <summary>Leading (<c>TL</c>).</summary>
    public double Leading { get; set; }

    public PdfFont? Font { get; set; }

    public double FontSize { get; set; }

    /// <summary>Text rendering mode (<c>Tr</c>, 0–7).</summary>
    public int TextRenderMode { get; set; }

    /// <summary>Text rise (<c>Ts</c>).</summary>
    public double TextRise { get; set; }

    /// <summary>A copy for <c>q</c> (the dash array and clip region are immutable and shared).</summary>
    public GraphicsState Clone() => (GraphicsState)MemberwiseClone();

    /// <summary>The stroke parameters in user space.</summary>
    public StrokeStyle StrokeStyle => new(LineWidth, LineCap, LineJoin, MiterLimit, Dash, DashPhase);
}
