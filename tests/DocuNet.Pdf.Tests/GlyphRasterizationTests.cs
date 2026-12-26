using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Rendering;
using Xunit;
using FillRule = DocuNet.Pdf.Rendering.FillRule;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Glyphs are transformed straight into the rasterizer's scratch buffers: the coverage and the work charged must be
/// exactly those of filling transformed copies of the outlines, without allocating per glyph.
/// </summary>
public sealed class GlyphRasterizationTests
{
    private const int Size = 64;

    private static readonly PdfMatrix[] Transforms =
    [
        new(0.012, 0, 0, -0.012, 10.3, 40.7),        // body text
        new(0.05, 0.02, -0.02, 0.05, 20.25, 5.5),    // rotated
        new(-0.03, 0.001, 0.015, 0.04, 40, 12),      // mirrored and skewed
        new(0.5, 0, 0, -0.5, -60, 200),              // larger than the clip
        new(0.02, 0, 0, 0, 5, 5),                    // collapsed to a line
        new(0.012, 0, 0, -0.012, 500, 500),          // outside the clip
        new(1e12, 0, 0, 1e12, 0, 0),                 // clamped coordinates
        new(double.NaN, 0, 0, 0.01, 0, 0),           // not a number: clamped to zero
    ];

    [Fact]
    public void Filling_Through_A_Transform_Matches_Filling_Transformed_Copies()
    {
        var direct = new ScanlineRasterizer(); // reused, so stale scratch data would show
        PixelRect[] clips = [new(0, 0, Size, Size), new(12, 9, 31, 37)];
        int painted = 0;
        foreach (BuiltInFace face in Enum.GetValues<BuiltInFace>())
        {
            for (char c = ' '; c <= '~'; c++)
            {
                List<Polyline> outline = BuiltInFont.GetGlyph(face, c).Polygons;
                foreach (PdfMatrix m in Transforms)
                {
                    foreach (PixelRect clip in clips)
                    {
                        foreach (FillRule rule in Enum.GetValues<FillRule>())
                        {
                            float[] expected = new float[Size * Size];
                            float[] actual = new float[Size * Size];
                            RenderBudget expectedBudget = Budget();
                            RenderBudget actualBudget = Budget();

                            new ScanlineRasterizer().Fill(outline.ConvertAll(p => p.Transform(m)), rule, clip, expectedBudget, new Recorder(expected));
                            direct.Fill(outline, m, rule, clip, actualBudget, new Recorder(actual));

                            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{face} '{c}' {m} {clip} {rule}: coverage differs");
                            Assert.Equal(expectedBudget.Work, actualBudget.Work);
                            painted += Array.Exists(actual, v => v > 0) ? 1 : 0;
                        }
                    }
                }
            }
        }

        Assert.True(painted > 1000, $"only {painted} fills painted anything");
    }

    [Fact]
    public void Drawing_Glyphs_Does_Not_Allocate_Per_Glyph()
    {
        ImageDecodeLimits limits = ImageDecodeLimits.Default;
        using PdfDocument document = PdfDocument.Open(PagePdf(""));
        var canvas = new RasterImage(Size, Size, PixelFormat.Rgb24);
        var device = new RasterDevice(canvas, PdfMatrix.Identity, Budget(), PdfWarnings.Strict, new PdfIccProfileCache(document, limits));
        var state = new GraphicsState { Clip = device.FullClip };
        DrawAlphabet(device, state); // builds the font and grows the scratch buffers

        const int Rounds = 20;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Rounds; i++)
        {
            DrawAlphabet(device, state);
        }

        long perGlyph = (GC.GetAllocatedBytesForCurrentThread() - before) / (Rounds * 94);
        Assert.True(perGlyph < 16, $"{perGlyph} bytes allocated per glyph");
    }

    private static void DrawAlphabet(RasterDevice device, GraphicsState state)
    {
        for (char c = '!'; c <= '~'; c++)
        {
            device.FillGlyph(BuiltInFont.GetGlyph(default, c), Transforms[0], state, useStrokeColor: false);
        }
    }

    private static RenderBudget Budget() => new(ImageDecodeLimits.Default, canvasPixels: Size * Size);

    private readonly record struct Recorder(float[] Coverage) : ICoverageSink
    {
        public void AddRow(int y, int x0, ReadOnlySpan<float> coverage) => coverage.CopyTo(Coverage.AsSpan((y * Size) + x0));
    }
}
