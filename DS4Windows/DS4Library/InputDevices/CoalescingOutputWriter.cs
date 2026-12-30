using System;
using System.Diagnostics;
using System.Threading;

namespace DS4Windows.InputDevices
{
    /// <summary>
    /// Decoupled single-slot latest-wins background writer for HID output reports.
    /// Prevents slow or stalled Bluetooth writes (rumble, LED, triggers) from ever
    /// blocking the controller input read loop.
    /// </summary>
    internal sealed class CoalescingOutputWriter : IDisposable
    {
        private readonly Func<byte[], int, bool> writeFunc;
        private readonly int writeTimeoutMs;
        private readonly object gate = new();
        private readonly AutoResetEvent wakeEvent = new(false);
        private byte[] pendingBuffer;
        private byte[] transmitBuffer;
        private bool hasPending;
        private volatile bool stopping;
        private Thread workerThread;
        private bool disposed;

        private long submittedCount;
        private long coalescedCount;
        private long failedOrTimedOutCount;
        private long lastWriteMs;

        internal long SubmittedCount => Interlocked.Read(ref submittedCount);
        internal long CoalescedCount => Interlocked.Read(ref coalescedCount);
        internal long FailedOrTimedOutCount => Interlocked.Read(ref failedOrTimedOutCount);
        internal long LastWriteMs => Interlocked.Read(ref lastWriteMs);

        internal CoalescingOutputWriter(
            int reportLength,
            int writeTimeoutMs,
            Func<byte[], int, bool> writeFunc,
            string threadName = "DualSense Output Writer")
        {
            if (reportLength <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(reportLength));
            }

            this.writeFunc = writeFunc ?? throw new ArgumentNullException(nameof(writeFunc));
            this.writeTimeoutMs = Math.Max(1, writeTimeoutMs);
            pendingBuffer = new byte[reportLength];
            transmitBuffer = new byte[reportLength];

            workerThread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Normal,
                Name = threadName,
            };
            workerThread.Start();
        }

        internal void Enqueue(ReadOnlySpan<byte> report)
        {
            if (stopping || disposed || report.Length == 0)
            {
                return;
            }

            lock (gate)
            {
                if (pendingBuffer.Length != report.Length)
                {
                    pendingBuffer = new byte[report.Length];
                }

                report.CopyTo(pendingBuffer);
                if (hasPending)
                {
                    Interlocked.Increment(ref coalescedCount);
                }

                hasPending = true;
            }

            wakeEvent.Set();
        }

        private void WorkerLoop()
        {
            var sw = new Stopwatch();
            while (!stopping)
            {
                wakeEvent.WaitOne(100);
                if (stopping)
                {
                    break;
                }

                while (!stopping)
                {
                    int len;
                    lock (gate)
                    {
                        if (!hasPending)
                        {
                            break;
                        }

                        len = pendingBuffer.Length;
                        if (transmitBuffer.Length != len)
                        {
                            transmitBuffer = new byte[len];
                        }

                        Buffer.BlockCopy(pendingBuffer, 0, transmitBuffer, 0, len);
                        hasPending = false;
                    }

                    sw.Restart();
                    bool ok;
                    try
                    {
                        ok = writeFunc(transmitBuffer, writeTimeoutMs);
                    }
                    catch
                    {
                        ok = false;
                    }
                    sw.Stop();
                    Interlocked.Exchange(ref lastWriteMs, sw.ElapsedMilliseconds);

                    if (ok)
                    {
                        Interlocked.Increment(ref submittedCount);
                    }
                    else
                    {
                        Interlocked.Increment(ref failedOrTimedOutCount);
                    }
                }
            }
        }

        internal void Stop(int joinTimeoutMs = 500)
        {
            stopping = true;
            try
            {
                wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            Thread thread = Interlocked.Exchange(ref workerThread, null);
            if (thread != null && thread.IsAlive && Thread.CurrentThread != thread)
            {
                thread.Join(joinTimeoutMs);
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Stop();
            wakeEvent.Dispose();
        }
    }
}
