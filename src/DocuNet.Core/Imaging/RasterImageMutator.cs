using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>
/// Fluent in-place mutation pipeline: <see cref="Mutate"/> runs a sequence of image operations on one working copy,
/// executing same-shape pixel operations in place without allocating intermediate image buffers.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>
    /// Returns a copy of this image after running <paramref name="mutate"/> on a <see cref="RasterImageMutator"/>:
    /// same-shape pixel operations (color adjustments, LUTs, inversion, flips, compositing and 2D drawing) run in place
    /// on the working buffer without allocating intermediate images, while size- or format-changing operations replace
    /// the working image seamlessly.
    /// </summary>
    /// <remarks>
    /// Every operation produces the same visible pixels as chaining the corresponding <see cref="RasterImage"/> methods
    /// (with <see cref="PixelFormat.Mono1"/> trailing row padding bits normalized to zero, as in <see cref="Draw"/>).
    /// This image is never modified. A mutator is single-threaded: it must only be used on the thread running
    /// <paramref name="mutate"/> (any other thread gets <see cref="InvalidOperationException"/>), and it cannot be used
    /// reentrantly while a <see cref="RasterImageMutator.Draw"/> callback is active. When <paramref name="mutate"/>
    /// returns or throws (or if a <see cref="RasterImageMutator.Draw"/> callback throws), the mutator is sealed: any
    /// later call on it throws <see cref="ObjectDisposedException"/>, so the returned image cannot be mutated afterwards.
    /// </remarks>
    /// <param name="mutate">The sequence of operations to apply.</param>
    /// <returns>The resulting image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mutate"/> is null.</exception>
    public RasterImage Mutate(Action<RasterImageMutator> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var mutator = new RasterImageMutator(CopyImageWithZeroPadding());
        try
        {
            mutate(mutator);
            return mutator.Current;
        }
        finally
        {
            mutator.Seal();
        }
    }
}

/// <summary>
/// Fluent mutation context for <see cref="RasterImage.Mutate"/>. Same-shape pixel operations execute in place on the
/// working image to avoid intermediate allocations; shape- or format-changing operations swap the working image.
/// Every method returns <see langword="this"/> for chaining.
/// </summary>
public sealed class RasterImageMutator
{
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private RasterImage? _image;
    private bool _drawing;

    internal RasterImageMutator(RasterImage initial) => _image = initial;

    internal RasterImage Current => RequireActive();

    internal void Seal() => _image = null;

    private RasterImage RequireActive()
    {
        RasterImage image = _image ?? throw new ObjectDisposedException(
            nameof(RasterImageMutator), "The mutator cannot be used after RasterImage.Mutate has finished or failed.");
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            throw new InvalidOperationException("RasterImageMutator can only be used on the thread that created it.");
        }

        if (_drawing)
        {
            throw new InvalidOperationException("RasterImageMutator cannot be used reentrantly while a Draw callback is running.");
        }

        return image;
    }

    /// <summary>Current width in pixels.</summary>
    public int Width => RequireActive().Width;

    /// <summary>Current height in pixels.</summary>
    public int Height => RequireActive().Height;

    /// <summary>Current pixel format.</summary>
    public PixelFormat Format => RequireActive().Format;

    /// <summary>Current horizontal resolution in dots per inch.</summary>
    public double DpiX => RequireActive().DpiX;

    /// <summary>Current vertical resolution in dots per inch.</summary>
    public double DpiY => RequireActive().DpiY;

    // ---------------------------------------------------------------- Color & tone (in place)

    /// <summary>Applies <paramref name="matrix"/> in place; see <see cref="RasterImage.ApplyColorMatrix"/>.</summary>
    public RasterImageMutator ApplyColorMatrix(ColorMatrix matrix)
    {
        RasterImage img = RequireActive();
        if (!matrix.IsFinite)
        {
            throw new ArgumentException("Every entry of the color matrix must be a finite number.", nameof(matrix));
        }

        img.ApplyColorMatrixTo(img, matrix);
        return this;
    }

    /// <summary>Adjusts brightness in place; see <see cref="RasterImage.Brightness"/>.</summary>
    public RasterImageMutator Brightness(double amount)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateBrightness(amount));
    }

    /// <summary>Adjusts contrast in place; see <see cref="RasterImage.Contrast"/>.</summary>
    public RasterImageMutator Contrast(double amount)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateContrast(amount));
    }

    /// <summary>Adjusts saturation in place; see <see cref="RasterImage.Saturation"/>.</summary>
    public RasterImageMutator Saturation(double amount)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateSaturation(amount));
    }

    /// <summary>Rotates hue in place; see <see cref="RasterImage.Hue"/>.</summary>
    public RasterImageMutator Hue(double degrees)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateHue(degrees));
    }

    /// <summary>Adjusts lightness in place; see <see cref="RasterImage.Lightness"/>.</summary>
    public RasterImageMutator Lightness(double amount)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateLightness(amount));
    }

    /// <summary>Scales opacity in place; see <see cref="RasterImage.Opacity"/>.</summary>
    public RasterImageMutator Opacity(double amount)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateOpacity(amount));
    }

    /// <summary>Inverts color channels in place; see <see cref="RasterImage.Invert"/>.</summary>
    public RasterImageMutator Invert()
    {
        RasterImage img = RequireActive();
        img.InvertTo(img);
        return this;
    }

    /// <summary>Applies a sepia tone in place; see <see cref="RasterImage.Sepia"/>.</summary>
    public RasterImageMutator Sepia(double amount = 1.0)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateSepia(amount));
    }

    /// <summary>Converts colors to luma in place; see <see cref="RasterImage.Grayscale"/>.</summary>
    public RasterImageMutator Grayscale(GrayscaleMode mode = GrayscaleMode.Bt709)
    {
        RequireActive();
        return ApplyColorMatrix(ColorMatrix.CreateGrayscale(mode));
    }

    /// <summary>Applies a gamma curve in place; see <see cref="RasterImage.Gamma"/>.</summary>
    public RasterImageMutator Gamma(double gamma)
    {
        RasterImage img = RequireActive();
        Guard.ThrowIfNotFinitePositive(gamma);
        img.ApplyGammaTo(img, gamma);
        return this;
    }

    /// <summary>Applies a levels adjustment in place; see <see cref="RasterImage.Levels"/>.</summary>
    public RasterImageMutator Levels(byte inputBlack, byte inputWhite, double gamma = 1.0, byte outputBlack = 0, byte outputWhite = 255)
    {
        RasterImage img = RequireActive();
        if (inputWhite <= inputBlack)
        {
            throw new ArgumentOutOfRangeException(nameof(inputWhite), inputWhite, "The input white level must be greater than the input black level.");
        }

        Guard.ThrowIfNotFinitePositive(gamma);
        img.ApplyLevelsTo(img, inputBlack, inputWhite, gamma, outputBlack, outputWhite);
        return this;
    }

    /// <summary>Equalizes the histogram; see <see cref="RasterImage.HistogramEqualize"/>.</summary>
    public RasterImageMutator HistogramEqualize()
    {
        _image = RequireActive().HistogramEqualize();
        return this;
    }

    // ---------------------------------------------------------------- Compositing & drawing (in place)

    /// <summary>Composites <paramref name="overlay"/> onto the working image in place; see <see cref="RasterImage.DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/>.</summary>
    public RasterImageMutator DrawImage(
        RasterImage overlay,
        int x = 0,
        int y = 0,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        RasterImage img = RequireActive();
        RasterImage.ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        RasterImage source = ReferenceEquals(overlay, img) ? overlay.ConvertTo(overlay.Format) : overlay;
        RasterImage.CompositeImage(img, source, x, y, opacity, blendMode, alphaMode);
        return this;
    }

    /// <summary>Composites <paramref name="overlay"/> at <paramref name="anchor"/> in place; see <see cref="RasterImage.DrawImage(RasterImage, AnchorPosition, double, BlendMode, AlphaCompositionMode)"/>.</summary>
    public RasterImageMutator DrawImage(
        RasterImage overlay,
        AnchorPosition anchor,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        RasterImage img = RequireActive();
        RasterImage.ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        if (!Enum.IsDefined(anchor))
        {
            throw new ArgumentOutOfRangeException(nameof(anchor), anchor, $"Undefined {nameof(AnchorPosition)} value.");
        }

        (int x, int y) = img.AnchorOffset(overlay, anchor);
        return DrawImage(overlay, x, y, opacity, blendMode, alphaMode);
    }

    /// <summary>Runs 2D raster drawing operations directly on the working image; see <see cref="RasterImage.Draw"/>.</summary>
    public RasterImageMutator Draw(Action<RasterCanvas> draw)
    {
        RasterImage img = RequireActive();
        ArgumentNullException.ThrowIfNull(draw);
        var canvas = new RasterCanvas(img);
        _drawing = true;
        bool succeeded = false;
        try
        {
            draw(canvas);
            succeeded = true;
        }
        finally
        {
            canvas.Seal();
            _drawing = false;
            if (!succeeded)
            {
                // Seal the mutator so a caught exception cannot expose half-drawn pixels.
                _image = null;
            }
        }

        return this;
    }

    // ---------------------------------------------------------------- Orientation & geometry

    /// <summary>Mirrors the working image in place; see <see cref="RasterImage.Flip"/>.</summary>
    public RasterImageMutator Flip(FlipMode mode)
    {
        _image = RequireActive().FlipInPlace(mode);
        return this;
    }

    /// <summary>Rotates by a right angle; see <see cref="RasterImage.Rotate(RotationAngle)"/>.</summary>
    public RasterImageMutator Rotate(RotationAngle angle)
    {
        _image = RequireActive().Rotate(angle);
        return this;
    }

    /// <summary>Rotates by an arbitrary angle; see <see cref="RasterImage.Rotate(double, ResizeFilter, RgbaColor?, bool)"/>.</summary>
    public RasterImageMutator Rotate(double degrees, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null, bool expandCanvas = true)
    {
        _image = RequireActive().Rotate(degrees, filter, backgroundColor, expandCanvas);
        return this;
    }

    /// <summary>Skews the image; see <see cref="RasterImage.Skew"/>.</summary>
    public RasterImageMutator Skew(double degreesX, double degreesY, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Skew(degreesX, degreesY, filter, backgroundColor);
        return this;
    }

    /// <summary>Applies an affine transform; see <see cref="RasterImage.Transform(AffineTransform, int, int, ResizeFilter, RgbaColor?)"/>.</summary>
    public RasterImageMutator Transform(AffineTransform transform, int outputWidth, int outputHeight, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Transform(transform, outputWidth, outputHeight, filter, backgroundColor);
        return this;
    }

    /// <summary>Applies a projective transform; see <see cref="RasterImage.Transform(ProjectiveTransform, int, int, ResizeFilter, RgbaColor?)"/>.</summary>
    public RasterImageMutator Transform(ProjectiveTransform transform, int outputWidth, int outputHeight, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Transform(transform, outputWidth, outputHeight, filter, backgroundColor);
        return this;
    }

    /// <summary>Deskews the image; see <see cref="RasterImage.Deskew"/>.</summary>
    public RasterImageMutator Deskew(double maxAngleDegrees = 15.0, double minAngleThreshold = 0.1, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Deskew(maxAngleDegrees, minAngleThreshold, filter, backgroundColor);
        return this;
    }

    /// <summary>Orients pixels upright from EXIF orientation; see <see cref="RasterImage.AutoOrient"/>.</summary>
    public RasterImageMutator AutoOrient()
    {
        _image = RequireActive().AutoOrient();
        return this;
    }

    // ---------------------------------------------------------------- Layout & resizing

    /// <summary>Resizes to exact dimensions; see <see cref="RasterImage.Resize(int, int, ResizeFilter)"/>.</summary>
    public RasterImageMutator Resize(int width, int height, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        _image = RequireActive().Resize(width, height, filter);
        return this;
    }

    /// <summary>Resizes by a uniform scale factor; see <see cref="RasterImage.Resize(double, ResizeFilter)"/>.</summary>
    public RasterImageMutator Resize(double scale, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        _image = RequireActive().Resize(scale, filter);
        return this;
    }

    /// <summary>Resizes with <see cref="ResizeOptions"/>; see <see cref="RasterImage.Resize(ResizeOptions)"/>.</summary>
    public RasterImageMutator Resize(ResizeOptions options)
    {
        _image = RequireActive().Resize(options);
        return this;
    }

    /// <summary>Resizes to fit within bounds; see <see cref="RasterImage.ResizeToFit"/>.</summary>
    public RasterImageMutator ResizeToFit(int maxWidth, int maxHeight, ResizeFilter filter = ResizeFilter.Lanczos3, bool allowUpscale = false)
    {
        _image = RequireActive().ResizeToFit(maxWidth, maxHeight, filter, allowUpscale);
        return this;
    }

    /// <summary>Crops a rectangle; see <see cref="RasterImage.Crop"/>.</summary>
    public RasterImageMutator Crop(int x, int y, int width, int height)
    {
        _image = RequireActive().Crop(x, y, width, height);
        return this;
    }

    /// <summary>Trims uniform borders; see <see cref="RasterImage.Trim"/>.</summary>
    public RasterImageMutator Trim(double fuzzPercent = 0.0, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Trim(fuzzPercent, backgroundColor);
        return this;
    }

    /// <summary>Crops low-entropy borders; see <see cref="RasterImage.EntropyCrop"/>.</summary>
    public RasterImageMutator EntropyCrop(double threshold = 0.5)
    {
        _image = RequireActive().EntropyCrop(threshold);
        return this;
    }

    /// <summary>Pads to target dimensions; see <see cref="RasterImage.Pad"/>.</summary>
    public RasterImageMutator Pad(int targetWidth, int targetHeight, AnchorPosition anchor = AnchorPosition.Center, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().Pad(targetWidth, targetHeight, anchor, backgroundColor);
        return this;
    }

    /// <summary>Adds explicit border margins; see <see cref="RasterImage.PadBorders(int, int, int, int, RgbaColor?)"/>.</summary>
    public RasterImageMutator PadBorders(int left, int top, int right, int bottom, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().PadBorders(left, top, right, bottom, backgroundColor);
        return this;
    }

    /// <summary>Adds uniform border margins; see <see cref="RasterImage.PadBorders(int, RgbaColor?)"/>.</summary>
    public RasterImageMutator PadBorders(int border, RgbaColor? backgroundColor = null)
    {
        _image = RequireActive().PadBorders(border, backgroundColor);
        return this;
    }

    // ---------------------------------------------------------------- Filters, binarization & formats

    /// <summary>Applies a Gaussian blur; see <see cref="RasterImage.GaussianBlur"/>.</summary>
    public RasterImageMutator GaussianBlur(double sigma)
    {
        _image = RequireActive().GaussianBlur(sigma);
        return this;
    }

    /// <summary>Applies a box blur; see <see cref="RasterImage.BoxBlur"/>.</summary>
    public RasterImageMutator BoxBlur(int radius)
    {
        _image = RequireActive().BoxBlur(radius);
        return this;
    }

    /// <summary>Applies Gaussian sharpening; see <see cref="RasterImage.GaussianSharpen"/>.</summary>
    public RasterImageMutator GaussianSharpen(double sigma = 1.0, double amount = 1.0)
    {
        _image = RequireActive().GaussianSharpen(sigma, amount);
        return this;
    }

    /// <summary>Applies an unsharp mask; see <see cref="RasterImage.UnsharpMask"/>.</summary>
    public RasterImageMutator UnsharpMask(double sigma = 1.0, double amount = 1.0, byte threshold = 0)
    {
        _image = RequireActive().UnsharpMask(sigma, amount, threshold);
        return this;
    }

    /// <summary>Applies edge detection; see <see cref="RasterImage.EdgeDetection"/>.</summary>
    public RasterImageMutator EdgeDetection(EdgeDetectorMode mode = EdgeDetectorMode.Sobel)
    {
        _image = RequireActive().EdgeDetection(mode);
        return this;
    }

    /// <summary>Pixelates the image; see <see cref="RasterImage.Pixelate"/>.</summary>
    public RasterImageMutator Pixelate(int blockSize)
    {
        _image = RequireActive().Pixelate(blockSize);
        return this;
    }

    /// <summary>Applies a vignette; see <see cref="RasterImage.Vignette"/>.</summary>
    public RasterImageMutator Vignette(RgbaColor? color = null, double radiusX = 0.5, double radiusY = 0.5)
    {
        _image = RequireActive().Vignette(color, radiusX, radiusY);
        return this;
    }

    /// <summary>Applies a 2D convolution kernel; see <see cref="RasterImage.Convolve"/>.</summary>
    public RasterImageMutator Convolve(ReadOnlySpan<double> kernel, int kernelWidth, int kernelHeight)
    {
        _image = RequireActive().Convolve(kernel, kernelWidth, kernelHeight);
        return this;
    }

    /// <summary>Binarizes the image to <see cref="PixelFormat.Mono1"/>; see <see cref="RasterImage.Binarize"/>.</summary>
    public RasterImageMutator Binarize(ThresholdMode mode = ThresholdMode.Otsu, byte fixedThreshold = 128, int windowSize = 15, double sensitivity = 0.15)
    {
        _image = RequireActive().Binarize(mode, fixedThreshold, windowSize, sensitivity);
        return this;
    }

    /// <summary>Converts the pixel format; see <see cref="RasterImage.ConvertTo(PixelFormat, byte)"/>.</summary>
    public RasterImageMutator ConvertTo(PixelFormat targetFormat, byte monoThreshold = 128)
    {
        _image = RequireActive().ConvertTo(targetFormat, monoThreshold);
        return this;
    }

    /// <summary>Converts the pixel format with dithering; see <see cref="RasterImage.ConvertTo(PixelFormat, DitherMode, byte)"/>.</summary>
    public RasterImageMutator ConvertTo(PixelFormat targetFormat, DitherMode dither, byte monoThreshold = 128)
    {
        _image = RequireActive().ConvertTo(targetFormat, dither, monoThreshold);
        return this;
    }

    /// <summary>Updates the resolution metadata without resampling; see <see cref="RasterImage.WithResolution(double, double)"/>.</summary>
    public RasterImageMutator WithResolution(double dpiX, double dpiY)
    {
        RasterImage img = RequireActive();
        Guard.ThrowIfNotFinitePositive(dpiX);
        Guard.ThrowIfNotFinitePositive(dpiY);
        _image = img.WithResolutionSharingBuffer(dpiX, dpiY);
        return this;
    }

    /// <summary>Updates both resolution axes without resampling; see <see cref="RasterImage.WithResolution(double)"/>.</summary>
    public RasterImageMutator WithResolution(double dpi)
    {
        RasterImage img = RequireActive();
        Guard.ThrowIfNotFinitePositive(dpi);
        _image = img.WithResolutionSharingBuffer(dpi, dpi);
        return this;
    }

    /// <summary>Resamples to target DPI; see <see cref="RasterImage.Resample(double, double, ResizeFilter)"/>.</summary>
    public RasterImageMutator Resample(double dpiX, double dpiY, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        _image = RequireActive().Resample(dpiX, dpiY, filter);
        return this;
    }

    /// <summary>Resamples to uniform target DPI; see <see cref="RasterImage.Resample(double, ResizeFilter)"/>.</summary>
    public RasterImageMutator Resample(double dpi, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        _image = RequireActive().Resample(dpi, filter);
        return this;
    }

    /// <summary>Strips ICC, EXIF and XMP profiles; see <see cref="RasterImage.Strip"/>.</summary>
    public RasterImageMutator Strip()
    {
        _image = RequireActive().Strip();
        return this;
    }
}
