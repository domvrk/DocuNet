using System.Buffers;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Jpeg;

/// <content>The component samples of the image, a row of MCUs at a time.</content>
internal sealed partial class JpegEncoder
{
    /// <summary>
    /// The samples (Y, Cb and Cr, or gray) of consecutive MCUs of one MCU row, in pooled memory. MCUs that reach past the
    /// image repeat its last column and row.
    /// </summary>
    private sealed class McuRow : IDisposable
    {
        private readonly McuGrid _grid;

        /// <summary>The luma rows, then for color images the eight rows of Cb and the eight of Cr.</summary>
        private readonly byte[] _samples;

        /// <summary>One row of Cb sums, then one of Cr sums.</summary>
        private readonly float[] _sums;
        private readonly int _lumaStride;
        private readonly int _chromaStride;

        public McuRow(McuGrid grid)
        {
            _grid = grid;
            _lumaStride = grid.McusX * 8 * grid.H;
            _chromaStride = grid.McusX * 8;
            _samples = ArrayPool<byte>.Shared.Rent(grid.McusX * 64 * (grid.Components == 1 ? 1 : (grid.H * grid.V) + 2));
            _sums = new float[grid.Components == 1 ? 0 : 2 * _chromaStride];
        }

        /// <summary>Converts <paramref name="count"/> MCUs of MCU row <paramref name="mcuY"/>, starting with column <paramref name="firstMcu"/>.</summary>
        public void Load(int mcuY, int firstMcu, int count, CancellationToken cancellationToken)
        {
            RasterImage source = _grid.Source;
            int h = _grid.H;
            int v = _grid.V;
            int firstX = firstMcu * 8 * h;
            int firstY = mcuY * 8 * v;
            int width = Math.Min(count * 8 * h, source.Width - firstX);
            int height = Math.Min(8 * v, source.Height - firstY);
            int firstByte = firstX * source.Format.GetBytesPerPixel();
            if (_grid.Components == 1)
            {
                for (int y = 0; y < height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    JpegSamples.CopyGrayRow(source.GetReadOnlyRowSpan(firstY + y)[firstByte..], source.Format, _samples.AsSpan(y * _lumaStride, width));
                }

                Extend(_samples, _lumaStride, width, count * 8, height, 8);
                return;
            }

            int fullBoxes = width / h;
            int chromaWidth = (width + h - 1) / h;
            Span<float> cbSums = _sums.AsSpan(0, chromaWidth);
            Span<float> crSums = _sums.AsSpan(_chromaStride, chromaWidth);
            Span<byte> cb = _samples.AsSpan(PlaneStart(1), _chromaStride * 8);
            Span<byte> cr = _samples.AsSpan(PlaneStart(2), _chromaStride * 8);
            int chromaRows = (height + v - 1) / v;
            for (int cy = 0; cy < chromaRows; cy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cbSums.Clear();
                crSums.Clear();
                int rows = Math.Min(v, height - (cy * v));
                for (int y = cy * v; y < (cy * v) + rows; y++)
                {
                    ReadOnlySpan<byte> pixels = source.GetReadOnlyRowSpan(firstY + y)[firstByte..];
                    Span<byte> luma = _samples.AsSpan(y * _lumaStride, width);
                    int converted = _grid.Vectors ? JpegVectorSamples.AddColorRow(pixels, source.Format, h, luma, cbSums, crSums) : 0;
                    JpegSamples.AddColorRow(pixels, source.Format, h, luma, cbSums, crSums, converted);
                }

                AverageRow(cbSums, fullBoxes, h, rows, cb[(cy * _chromaStride)..]);
                AverageRow(crSums, fullBoxes, h, rows, cr[(cy * _chromaStride)..]);
            }

            Extend(_samples, _lumaStride, width, count * 8 * h, height, 8 * v);
            Extend(cb, _chromaStride, chromaWidth, count * 8, chromaRows, 8);
            Extend(cr, _chromaStride, chromaWidth, count * 8, chromaRows, 8);
        }

        /// <summary>Stores a row of chroma samples, each the average of a box of <paramref name="h"/> x <paramref name="rows"/> pixels.</summary>
        /// <remarks>
        /// Boxes that extend past the right or bottom edge average only the pixels inside the image, which is the same as
        /// repeating the edge pixels (every real pixel in such a box is repeated equally often).
        /// </remarks>
        private void AverageRow(ReadOnlySpan<float> sums, int fullBoxes, int h, int rows, Span<byte> samples)
        {
            int averaged = _grid.Vectors ? JpegVectorSamples.Average(sums[..fullBoxes], h * rows, samples) : 0;
            JpegSamples.Average(sums[..fullBoxes], h * rows, samples, averaged);
            JpegSamples.Average(sums, rows, samples, fullBoxes); // the box that an odd width cuts in half
        }

        /// <summary>
        /// Transforms and quantizes the block of a component (0 = luma) at the given block position within the loaded MCUs.
        /// Stores its coefficients in zigzag order and returns the positions of the nonzero ones as a bit mask.
        /// </summary>
        public ulong Transform(int component, int blockX, int blockY, Span<short> zigzag)
        {
            Span<float> block = stackalloc float[64];
            Span<float> coefficients = stackalloc float[64];
            int stride = component == 0 ? _lumaStride : _chromaStride;
            float[] divisors = component == 0 ? _grid.LumaDivisors : _grid.ChromaDivisors;
            ReadOnlySpan<byte> samples = _samples.AsSpan(PlaneStart(component) + (((blockY * stride) + blockX) * 8));
            if (_grid.Vectors)
            {
                JpegVectorSamples.LoadBlock(samples, stride, block);
                JpegDct.Forward(block, coefficients);
                return JpegVectorSamples.Quantize(coefficients, divisors, zigzag);
            }

            JpegSamples.LoadBlock(samples, stride, block);
            JpegDct.Forward(block, coefficients);
            return JpegSamples.Quantize(coefficients, divisors, zigzag);
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_samples);

        private int PlaneStart(int component) => component == 0 ? 0 : ((_lumaStride * _grid.V) + ((component - 1) * _chromaStride)) * 8;

        /// <summary>Repeats the last sample of every row up to <paramref name="paddedWidth"/>, then the last row up to <paramref name="paddedHeight"/>.</summary>
        private static void Extend(Span<byte> samples, int stride, int width, int paddedWidth, int height, int paddedHeight)
        {
            for (int y = 0; y < height && width < paddedWidth; y++)
            {
                Span<byte> row = samples.Slice(y * stride, paddedWidth);
                row[width..].Fill(row[width - 1]);
            }

            ReadOnlySpan<byte> lastRow = samples.Slice((height - 1) * stride, paddedWidth);
            for (int y = height; y < paddedHeight; y++)
            {
                lastRow.CopyTo(samples[(y * stride)..]);
            }
        }
    }
}
