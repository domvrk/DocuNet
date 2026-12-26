using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Jpeg;

/// <content>Transforming MCUs and coding them for a baseline scan, on several threads for large images.</content>
internal sealed partial class JpegEncoder
{
    /// <summary>How the image is divided into MCUs, and how they are processed.</summary>
    private sealed class McuGrid
    {
        /// <param name="source">An image with 8-bit channels.</param>
        /// <param name="h">Horizontal luma blocks per MCU, which is also how many pixels share a chroma sample.</param>
        /// <param name="v">Vertical luma blocks per MCU.</param>
        /// <param name="lumaQuant">The luma quantization table in natural order.</param>
        /// <param name="chromaQuant">The chroma quantization table in natural order.</param>
        public McuGrid(RasterImage source, int h, int v, byte[] lumaQuant, byte[] chromaQuant)
        {
            Source = source;
            H = h;
            V = v;
            Components = IsGray(source) ? 1 : 3;
            McusX = (source.Width + (8 * h) - 1) / (8 * h);
            McusY = (source.Height + (8 * v) - 1) / (8 * v);
            Vectors = (long)source.Width * source.Height >= JpegVectorSamples.MinPixels && JpegVectorSamples.IsSupported;
            Workers = ParallelRows.ShouldParallelize(source.Width, source.Height) ? Environment.ProcessorCount : 1;
            RowsPerChunk = Math.Max(1, (Workers > 1 ? ParallelChunkPixels : SequentialChunkPixels) / (McusX * 64 * h * v));
            for (int i = 0; i < 64; i++)
            {
                LumaDivisors[i] = lumaQuant[i];
                ChromaDivisors[i] = chromaQuant[i];
            }
        }

        public readonly RasterImage Source;
        public readonly int H;
        public readonly int V;
        public readonly int Components;
        public readonly int McusX;
        public readonly int McusY;
        public readonly float[] LumaDivisors = new float[64];
        public readonly float[] ChromaDivisors = new float[64];

        /// <summary>True to use the loops of <see cref="JpegVectorSamples"/> instead of <see cref="JpegSamples"/>.</summary>
        public readonly bool Vectors;

        /// <summary>How many threads the image is worth.</summary>
        public readonly int Workers;

        /// <summary>How many MCU rows are processed as one piece.</summary>
        public readonly int RowsPerChunk;

        /// <summary>
        /// Calls <paramref name="body"/> for every index below <paramref name="count"/>, on up to <see cref="Workers"/> threads
        /// that each have sample memory of their own. An exception reaches the caller as thrown, not in an
        /// <see cref="AggregateException"/>, when no thread is running anymore.
        /// </summary>
        public void ForEach(int count, Action<McuRow, int> body)
        {
            int next = -1;
            try
            {
                // The calling thread takes part, so this completes even when the thread pool has no thread to spare.
                Parallel.For(0, Math.Min(Workers, count), (_, loop) =>
                {
                    using var samples = new McuRow(this);
                    for (int i = Interlocked.Increment(ref next); i < count && !loop.ShouldExitCurrentIteration; i = Interlocked.Increment(ref next))
                    {
                        body(samples, i);
                    }
                });
            }
            catch (AggregateException ex)
            {
                ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
            }
        }
    }

    /// <summary>Codes MCU rows of a baseline scan independently of each other.</summary>
    private sealed class McuCoder(McuGrid grid, int restartInterval, CancellationToken cancellationToken)
    {
        /// <summary>More than the longest block: 64 codes of at most 16 bits, each with at most 11 bits of magnitude.</summary>
        private const int MaxBlockBytes = 256;

        private readonly HuffmanCode _lumaDc = HuffmanCode.Build(JpegTables.DcLuminanceBits, JpegTables.DcLuminanceValues);
        private readonly HuffmanCode _lumaAc = HuffmanCode.Build(JpegTables.AcLuminanceBits, JpegTables.AcLuminanceValues);
        private readonly HuffmanCode _chromaDc = HuffmanCode.Build(JpegTables.DcChrominanceBits, JpegTables.DcChrominanceValues);
        private readonly HuffmanCode _chromaAc = HuffmanCode.Build(JpegTables.AcChrominanceBits, JpegTables.AcChrominanceValues);

        /// <summary>Codes <paramref name="count"/> MCU rows from <paramref name="firstRow"/> on (fewer at the end of the image) into <paramref name="bits"/>.</summary>
        public void EncodeRows(JpegBitBuffer bits, McuRow samples, int firstRow, int count)
        {
            bits.Clear();
            var zigzag = new short[64];
            int[] predictors = firstRow == 0 ? new int[grid.Components] : LastDcValues(samples, firstRow - 1);
            int n = firstRow * grid.McusX;
            for (int row = firstRow; row < Math.Min(firstRow + count, grid.McusY); row++)
            {
                samples.Load(row, 0, grid.McusX, cancellationToken);
                for (int x = 0; x < grid.McusX; x++, n++)
                {
                    if (n % McusPerCancellationCheck == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (restartInterval > 0 && n > 0 && n % restartInterval == 0)
                    {
                        bits.EndInterval();
                        Array.Clear(predictors);
                    }

                    EncodeMcu(bits, samples, x, predictors, zigzag);
                }
            }

            bits.EndInterval();
        }

        /// <summary>
        /// Codes the MCU at column <paramref name="mcuX"/> of the loaded row. This is not part of the loop over the row because
        /// the runtime would then compile all of it in the middle of an image, on the thread that waits for it.
        /// </summary>
        private void EncodeMcu(JpegBitBuffer bits, McuRow samples, int mcuX, int[] predictors, short[] zigzag)
        {
            for (int c = 0; c < predictors.Length; c++)
            {
                int blocksX = c == 0 ? grid.H : 1;
                int blocksY = c == 0 ? grid.V : 1;
                for (int b = 0; b < blocksX * blocksY; b++)
                {
                    ulong nonzero = samples.Transform(c, (mcuX * blocksX) + (b % blocksX), b / blocksX, zigzag);
                    bits.Reserve(MaxBlockBytes);
                    EncodeBlock(bits, zigzag, nonzero, predictors[c], c == 0 ? _lumaDc : _chromaDc, c == 0 ? _lumaAc : _chromaAc);
                    predictors[c] = zigzag[0];
                }
            }
        }

        /// <summary>The DC values of the last MCU of a row, from which the first MCU of the next row is predicted.</summary>
        private int[] LastDcValues(McuRow samples, int row)
        {
            samples.Load(row, grid.McusX - 1, 1, cancellationToken);
            var values = new int[grid.Components];
            var zigzag = new short[64];
            for (int c = 0; c < values.Length; c++)
            {
                samples.Transform(c, c == 0 ? grid.H - 1 : 0, c == 0 ? grid.V - 1 : 0, zigzag);
                values[c] = zigzag[0];
            }

            return values;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void EncodeBlock(
            JpegBitBuffer bits, ReadOnlySpan<short> zigzag, ulong nonzero, int predictor, HuffmanCode dc, HuffmanCode ac)
        {
            int diff = zigzag[0] - predictor;
            int size = JpegSamples.BitSize(diff);
            dc.Write(bits, size, diff, size);

            int previous = 0;
            for (ulong left = nonzero & ~1UL; left != 0; left &= left - 1)
            {
                int k = BitOperations.TrailingZeroCount(left);
                int run = k - previous - 1;
                for (; run > 15; run -= 16)
                {
                    ac.Write(bits, 0xF0); // ZRL: sixteen zeros
                }

                int value = zigzag[k];
                size = JpegSamples.BitSize(value);
                ac.Write(bits, (run << 4) | size, value, size);
                previous = k;
            }

            if (previous < 63)
            {
                ac.Write(bits, 0x00); // EOB
            }
        }
    }
}
