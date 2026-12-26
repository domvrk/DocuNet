using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Jpeg;

/// <content>Decoding a large image on several threads.</content>
internal sealed partial class JpegDecoder
{
    /// <summary>
    /// Runs <paramref name="body"/> over bands of rows like <see cref="ParallelRows.ForRange(int, int, Action{int, int})"/>, but
    /// never waits for the thread pool to get to its work, and passes on an exception (such as a cancellation) as thrown.
    /// </summary>
    private static void ForEachRow(int width, int height, Action<int, int> body)
    {
        if (!ParallelRows.ShouldParallelize(width, height))
        {
            body(0, height);
            return;
        }

        int bands = Math.Min(Environment.ProcessorCount, height);
        new SharedLoop(bands, (loop, _) =>
        {
            while (loop.TryClaim(out int band))
            {
                body((int)((long)band * height / bands), (int)((long)(band + 1) * height / bands));
            }
        }).Run(bands);
    }

    /// <summary>How many bytes are searched for restart markers between two checks of the cancellation token.</summary>
    private const int BytesPerCancellationCheck = 64 * 1024;

    /// <summary>
    /// Finds where groups of restart intervals start: at the markers before them, with the first group at the start of the
    /// scan. Returns null when a marker is missing or out of sequence.
    /// </summary>
    internal static int[]? FindRestartGroups(byte[] data, int start, int intervals, int perGroup, CancellationToken cancellationToken)
    {
        int[] starts = new int[((intervals - 1) / perGroup) + 1];
        starts[0] = start;
        int position = start;
        for (int i = 1; i < intervals; i++)
        {
            position = FindMarker(data, position, cancellationToken);
            if (position < 0 || data[position + 1] != 0xD0 + ((i - 1) % 8))
            {
                return null;
            }

            if (i % perGroup == 0)
            {
                starts[i / perGroup] = position;
            }

            position += 2;
        }

        return starts;
    }

    /// <summary>The position of the next marker, or -1.</summary>
    private static int FindMarker(byte[] data, int position, CancellationToken cancellationToken)
    {
        while (position < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = position + Math.Min(BytesPerCancellationCheck, data.Length - position);
            while (position < end)
            {
                int offset = data.AsSpan(position, end - position).IndexOf((byte)0xFF);
                if (offset < 0)
                {
                    position = end;
                    break;
                }

                position += offset;
                if (position + 1 >= data.Length)
                {
                    return -1;
                }

                if (data[position + 1] is not (0x00 or 0xFF))
                {
                    return position;
                }

                position += data[position + 1] == 0 ? 2 : 1;
            }
        }

        return -1;
    }

    /// <summary>Decodes one sequential scan of a large image on several threads, with the same outcome as <see cref="ScanDecoder"/>.</summary>
    /// <remarks>
    /// Where a block starts in the entropy-coded data is only known once everything before it is decoded, except at restart
    /// markers. So with enough of those, groups of restart intervals are decoded independently. Otherwise one thread does the
    /// entropy decoding, and the others transform the coefficients it leaves behind. Scans decoded at the same time share the
    /// cores: with as many of them as there are cores, each stays on its own thread and queues nothing on the thread pool.
    /// </remarks>
    private sealed class ParallelScanDecoder
    {
        /// <summary>The most blocks that are handed to a thread at once: 64 KB of coefficients.</summary>
        private const int BlocksPerBatch = 256;

        /// <summary>
        /// The fewest restart intervals worth decoding independently. With fewer, transforming on all threads is faster.
        /// </summary>
        private const int MinIntervals = 8;

        /// <summary>The number of scans being decoded by this class now, in the whole process.</summary>
        private static int s_activeScans;

        private readonly ConcurrentQueue<McuBatch> _queued = new();
        private readonly HelperWorkItem _helper;
        private readonly Frame _frame;
        private readonly Component[] _scan;
        private readonly int _restartInterval;
        private readonly byte[] _data;
        private readonly int _start;
        private readonly bool _lenient;
        private readonly CancellationToken _cancellationToken;
        private readonly int _mcusX;
        private readonly int _mcus;
        private readonly int _blocksPerMcu;
        private readonly int _mcusPerBatch;
        private ExceptionDispatchInfo? _transformFailure;
        private int _helpers;

        public ParallelScanDecoder(
            Frame frame, Component[] scan, int restartInterval, byte[] data, int start, bool lenient, CancellationToken cancellationToken)
        {
            _helper = new HelperWorkItem(Help);
            _frame = frame;
            _scan = scan;
            _restartInterval = restartInterval;
            _data = data;
            _start = start;
            _lenient = lenient;
            _cancellationToken = cancellationToken;
            (_mcusX, int mcusY) = scan.Length == 1 ? scan[0].UnpaddedBlocks(frame) : (frame.McusX, frame.McusY);
            _mcus = _mcusX * mcusY;
            _blocksPerMcu = scan.Length == 1 ? 1 : Frame.BlocksPerMcu(scan);
            _mcusPerBatch = BlocksPerBatch / _blocksPerMcu;
        }

        /// <summary>Decodes the scan and returns the position just past its entropy-coded data.</summary>
        public int Run()
        {
            Interlocked.Increment(ref s_activeScans);
            try
            {
                return DecodeScan();
            }
            finally
            {
                _helper.Release();
                Interlocked.Decrement(ref s_activeScans);
            }
        }

        /// <summary>The number of threads each scan may use now, its own included.</summary>
        /// <remarks>A helping thread can still ask when the last scan has ended, so the number of scans may be 0.</remarks>
        private static int CoresPerScan() => Environment.ProcessorCount / Math.Max(1, Volatile.Read(ref s_activeScans));

        private int DecodeScan()
        {
            if (FindIntervals() is { } starts)
            {
                int end = DecodeIntervals(starts);
                if (end >= 0)
                {
                    _frame.CompletedMcus += _mcus;
                    return end;
                }

                if (_lenient)
                {
                    // Take back what was decoded after the damage.
                    foreach (Component c in _scan)
                    {
                        Array.Fill(c.Plane, (byte)128);
                    }
                }
            }

            return DecodeInOrder();
        }

        /// <summary>Entropy-decodes MCU after MCU on this thread while others transform them.</summary>
        private int DecodeInOrder()
        {
            var batches = new McuBatch[Environment.ProcessorCount * 2];
            var reader = new JpegBitReader(_data, _start);
            int slot = 0;
            try
            {
                for (int first = 0; first < _mcus; first += _mcusPerBatch)
                {
                    McuBatch batch = batches[slot] ??= new McuBatch(this);
                    batch.Execute(); // what it still holds from the previous round
                    try
                    {
                        ReadMcus(ref reader, _scan, batch, first, Math.Min(first + _mcusPerBatch, _mcus));
                    }
                    finally
                    {
                        // Also after damage: the MCUs before it count.
                        _frame.CompletedMcus += batch.Count;
                        if (Queue(batch))
                        {
                            slot = (slot + 1) % batches.Length;
                        }
                    }
                }
            }
            finally
            {
                foreach (McuBatch? batch in batches)
                {
                    batch?.Dispose();
                }
            }

            _transformFailure?.Throw();
            reader.FinishScan();
            return reader.Position;
        }

        /// <summary>
        /// Leaves a batch to other threads, or transforms it here and returns false when the other cores or the thread pool are taken.
        /// </summary>
        private bool Queue(McuBatch batch)
        {
            batch.SetReady();
            int helpers = Volatile.Read(ref _helpers);
            bool addHelper = helpers < CoresPerScan() - 1 && HelperWorkItem.TryReserve();
            if (helpers == 0 && !addHelper)
            {
                batch.Execute();
                return false;
            }

            _queued.Enqueue(batch);
            if (addHelper)
            {
                Interlocked.Increment(ref _helpers);
                _helper.Queue();
            }

            return true;
        }

        /// <summary>Transforms queued batches on a thread of the pool until there are none, or other scans need the core.</summary>
        /// <remarks>A batch queued at the very moment this ends is not lost: the thread that decodes the scan transforms it.</remarks>
        private void Help()
        {
            while (_queued.TryDequeue(out McuBatch? batch))
            {
                batch.Execute();
                if (Volatile.Read(ref _helpers) >= CoresPerScan())
                {
                    break;
                }
            }

            Interlocked.Decrement(ref _helpers);
        }

        /// <summary>
        /// Finds where groups of restart intervals start. Returns null when there are too few intervals, or a marker is missing
        /// or out of sequence.
        /// </summary>
        private int[]? FindIntervals()
        {
            int intervals = _restartInterval == 0 ? 1 : ((_mcus - 1) / _restartInterval) + 1;
            if (intervals < MinIntervals)
            {
                return null;
            }

            return FindRestartGroups(_data, _start, intervals, IntervalsPerGroup, _cancellationToken);
        }

        private int IntervalsPerGroup => Math.Max(1, _mcusPerBatch / _restartInterval);

        /// <summary>
        /// Decodes groups of restart intervals independently. Returns the position after the scan, or -1 when any of them is not
        /// intact: which MCUs count, and what the error is, then depends on decoding them in order.
        /// </summary>
        private int DecodeIntervals(int[] starts)
        {
            int end = -1;
            var groups = new SharedLoop(starts.Length, (loop, worker) =>
            {
                Component[] scan = Array.ConvertAll(_scan, c => c.ForThread());
                using var batch = new McuBatch(this);
                while (loop.TryClaim(out int i))
                {
                    int groupEnd = DecodeGroup(scan, batch, starts[i], i * IntervalsPerGroup * _restartInterval);
                    if (i == starts.Length - 1)
                    {
                        end = groupEnd;
                    }

                    if (worker > 0 && worker >= CoresPerScan())
                    {
                        break; // other scans need the core; the calling thread, worker 0, stays until every group is decoded
                    }
                }
            });
            try
            {
                groups.Run(Math.Clamp(CoresPerScan(), 1, starts.Length));
            }
            catch (ImageCodecException)
            {
                return -1;
            }

            return end;
        }

        /// <summary>Decodes the restart intervals of one group, and returns the position of the marker after them.</summary>
        private int DecodeGroup(Component[] scan, McuBatch batch, int start, int firstMcu)
        {
            var reader = new JpegBitReader(_data, start);
            int endMcu = (int)Math.Min(firstMcu + ((long)IntervalsPerGroup * _restartInterval), _mcus);
            for (int first = firstMcu; first < endMcu; first += _mcusPerBatch)
            {
                ReadMcus(ref reader, scan, batch, first, Math.Min(first + _mcusPerBatch, endMcu));
                Transform(batch);
            }

            reader.FinishScan();
            return reader.Position;
        }

        /// <summary>Entropy-decodes the MCUs from <paramref name="first"/> up to <paramref name="end"/> into <paramref name="batch"/>.</summary>
        private void ReadMcus(ref JpegBitReader reader, Component[] scan, McuBatch batch, int first, int end)
        {
            batch.First = first;
            batch.Count = 0;
            int position = 0;
            for (int n = first; n < end; n++)
            {
                if (n % McusPerCancellationCheck == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                bool restart = _restartInterval > 0 && n % _restartInterval == 0;
                if (restart && n > 0)
                {
                    reader.Restart(((n / _restartInterval) - 1) % 8);
                }

                foreach (Component c in scan)
                {
                    if (restart || n == 0)
                    {
                        c.DcPredictor = 0;
                    }

                    for (int b = _blocksPerMcu == 1 ? 1 : c.H * c.V; b > 0; b--)
                    {
                        ScanDecoder.ReadBlock(ref reader, c, batch.Coefficients.AsSpan(position, 64));
                        position += 64;
                    }
                }

                batch.Count++;
            }
        }

        /// <summary>Inverse-transforms the MCUs of <paramref name="batch"/> into the component planes.</summary>
        private void Transform(McuBatch batch)
        {
            ReadOnlySpan<int> coefficients = batch.Coefficients;
            for (int n = batch.First; n < batch.First + batch.Count; n++)
            {
                (int mcuY, int mcuX) = Math.DivRem(n, _mcusX);
                foreach (Component c in _scan)
                {
                    (int h, int v) = _scan.Length == 1 ? (1, 1) : (c.H, c.V);
                    for (int b = 0; b < h * v; b++)
                    {
                        int offset = (((mcuY * v) + (b / h)) * 8 * c.PlaneWidth) + (((mcuX * h) + (b % h)) * 8);
                        JpegDct.Inverse(coefficients[..64], c.Plane.AsSpan(offset), c.PlaneWidth);
                        coefficients = coefficients[64..];
                    }
                }
            }
        }

        /// <summary>The coefficients of consecutive MCUs, which any thread may transform once they are ready.</summary>
        private sealed class McuBatch(ParallelScanDecoder decoder) : IDisposable
        {
            private readonly Lock _transforming = new();
            private bool _ready;

            public int[] Coefficients { get; } = ArrayPool<int>.Shared.Rent(BlocksPerBatch * 64);

            public int First { get; set; }

            /// <summary>How many MCUs are complete.</summary>
            public int Count { get; set; }

            /// <summary>Lets any thread transform the batch from now on.</summary>
            public void SetReady()
            {
                lock (_transforming)
                {
                    _ready = true;
                }
            }

            /// <summary>Transforms the batch if need be, and gives its memory back, which no thread touches after that.</summary>
            public void Dispose()
            {
                Execute();
                ArrayPool<int>.Shared.Return(Coefficients);
            }

            /// <summary>
            /// Returns once a batch that is ready is transformed. That is done here unless another thread has started to, so a
            /// busy thread pool cannot hold up the decoding.
            /// </summary>
            public void Execute()
            {
                lock (_transforming)
                {
                    if (!_ready)
                    {
                        return;
                    }

                    _ready = false;
                    try
                    {
                        decoder.Transform(this);
                    }
                    catch (Exception ex)
                    {
                        decoder._transformFailure = ExceptionDispatchInfo.Capture(ex); // thrown here, it would end the process
                    }
                }
            }
        }
    }

    /// <summary>A loop that the calling thread runs, and threads of the pool join if they get to it in time.</summary>
    /// <remarks>
    /// <see cref="Parallel"/> waits for the work it has queued. On a thread outside the pool that takes until the pool has a
    /// thread to spare, which may be never. This waits only for the threads that have joined.
    /// </remarks>
    /// <param name="count">The number of iterations.</param>
    /// <param name="work">
    /// Claims and runs iterations. It gets the number of the thread, which is 0 for the calling one, and that one must go on
    /// until there is nothing left to claim.
    /// </param>
    private sealed class SharedLoop(int count, Action<SharedLoop, int> work)
    {
        private readonly object _gate = new();
        private ExceptionDispatchInfo? _failure;
        private int _next = -1;
        private int _joined;
        private int _running;
        private bool _ended;

        /// <summary>Runs the loop on up to <paramref name="workers"/> threads, and throws the first exception of any of them.</summary>
        public void Run(int workers)
        {
            var helper = new HelperWorkItem(Join);
            try
            {
                for (int i = 1; i < workers && HelperWorkItem.TryReserve(); i++)
                {
                    helper.Queue();
                }

                Work(0);
            }
            finally
            {
                helper.Release();
                lock (_gate)
                {
                    _ended = true;
                    while (_running > 0)
                    {
                        Monitor.Wait(_gate);
                    }
                }
            }

            _failure?.Throw();
        }

        /// <summary>Takes the next iteration. Returns false when there is none, or one has failed.</summary>
        public bool TryClaim(out int index)
        {
            index = Volatile.Read(ref _failure) is null ? Interlocked.Increment(ref _next) : count;
            return index < count;
        }

        /// <summary>Takes part on a thread of the pool, unless the calling thread has finished without it.</summary>
        private void Join()
        {
            int worker;
            lock (_gate)
            {
                if (_ended)
                {
                    return;
                }

                worker = ++_joined;
                _running++;
            }

            Work(worker);
            lock (_gate)
            {
                _running--;
                Monitor.Pulse(_gate);
            }
        }

        private void Work(int worker)
        {
            try
            {
                work(this, worker);
            }
            catch (Exception ex)
            {
                // Thrown on a thread of the pool, it would end the process.
                Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(ex), null);
            }
        }
    }

    /// <summary>What the thread pool holds of a decoder: a reference to its work that is cleared when that has ended.</summary>
    /// <remarks>
    /// A busy thread pool can take long to get to this, while the calling thread has decoded the whole image on its own. By
    /// then, this must not keep the file and the sample planes in memory.
    /// </remarks>
    private sealed class HelperWorkItem(Action help) : IThreadPoolWorkItem
    {
        /// <summary>How many times the thread pool was asked for help and has not started to, in the whole process.</summary>
        private static int s_pending;

        private Action? _help = help;

        /// <summary>
        /// Counts another request for help. Returns false when as many as there are cores still wait for a thread: more of
        /// them would only pile up, image after image.
        /// </summary>
        public static bool TryReserve()
        {
            if (Interlocked.Increment(ref s_pending) <= Environment.ProcessorCount)
            {
                return true;
            }

            Interlocked.Decrement(ref s_pending);
            return false;
        }

        /// <summary>Asks the thread pool for one more thread, after <see cref="TryReserve"/> has returned true.</summary>
        public void Queue() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);

        /// <summary>Lets go of the work, which has ended. A thread that starts to help from now on does nothing.</summary>
        public void Release() => Volatile.Write(ref _help, null);

        void IThreadPoolWorkItem.Execute()
        {
            Interlocked.Decrement(ref s_pending);
            Volatile.Read(ref _help)?.Invoke();
        }
    }
}
