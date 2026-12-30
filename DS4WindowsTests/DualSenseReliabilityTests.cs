using System.Buffers.Binary;
using System.Threading;
using DS4Windows;
using DS4Windows.InputDevices;

namespace DS4WindowsTests
{
    [TestClass]
    public class DualSenseReliabilityTests
    {
        private sealed class FakeReadBackend : PipelinedHidReader.IPipelinedReadBackend
        {
            private readonly byte[][] buffers;
            public readonly List<string> Events = new();
            public int CancelCount;
            public int DisposeCount;
            public Func<int, (bool ok, bool sync, int err)> SubmitHandler;
            public Func<int, uint, (HidDevice.ReadStatus status, int err)> WaitHandler;

            public FakeReadBackend(byte[][] buffers)
            {
                this.buffers = buffers;
            }

            public bool TrySubmit(int bufferIndex, out bool completedSynchronously, out int winError)
            {
                Events.Add($"submit:{bufferIndex}");
                if (SubmitHandler != null)
                {
                    var (ok, sync, err) = SubmitHandler(bufferIndex);
                    completedSynchronously = sync;
                    winError = err;
                    return ok;
                }

                completedSynchronously = false;
                winError = 0;
                return true;
            }

            public HidDevice.ReadStatus WaitForCompletion(int bufferIndex, uint timeoutMs, out int winError)
            {
                Events.Add($"wait:{bufferIndex}");
                if (WaitHandler != null)
                {
                    var (st, err) = WaitHandler(bufferIndex, timeoutMs);
                    winError = err;
                    return st;
                }

                buffers[bufferIndex][0] = (byte)(bufferIndex + 1);
                winError = 0;
                return HidDevice.ReadStatus.Success;
            }

            public void CancelAndDrain()
            {
                CancelCount++;
                Events.Add("cancel");
            }

            public void Dispose()
            {
                DisposeCount++;
            }
        }

        private static byte[] BuildValidDualSenseBtReport(uint timestamp, byte lx = 128)
        {
            byte[] report = new byte[BluetoothStallRecovery.DualSenseBtReportLength];
            report[0] = BluetoothStallRecovery.DualSenseBtReportId;
            report[1] = 0x01;
            report[2] = lx;
            BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(29, 4), timestamp);
            uint seed = 2351727372u;
            int offset = 0;
            int crcPos = 74;
            uint crc = ~Crc32Algorithm.CalculateFasterBT78Hash(ref seed, ref report, ref offset, ref crcPos);
            BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(74, 4), crc);
            return report;
        }

        [TestMethod]
        public void ElevationReEnableDefaultsToDisabled()
        {
            Assert.IsFalse(DS4Devices.allowElevationReEnable);
        }

        [TestMethod]
        public void PipelinedReaderRearmsAlternateBufferBeforeReturning()
        {
            byte[][] buffers = { new byte[8], new byte[8] };
            var backend = new FakeReadBackend(buffers);
            using var reader = new PipelinedHidReader(buffers, backend);

            var status = reader.ReadNext(out byte[] report, out int err, 16);

            Assert.AreEqual(HidDevice.ReadStatus.Success, status);
            Assert.AreEqual(0, err);
            Assert.AreSame(buffers[0], report);
            CollectionAssert.AreEqual(new[] { "submit:0", "wait:0", "submit:1" }, backend.Events);
        }

        [TestMethod]
        public void PipelinedReaderKeepsPendingReadOnTimeoutAndCancelsOnDispose()
        {
            byte[][] buffers = { new byte[8], new byte[8] };
            var backend = new FakeReadBackend(buffers);
            int waits = 0;
            backend.WaitHandler = (idx, _) =>
            {
                waits++;
                return waits == 1
                    ? (HidDevice.ReadStatus.WaitTimedOut, 258)
                    : (HidDevice.ReadStatus.Success, 0);
            };

            var reader = new PipelinedHidReader(buffers, backend);
            Assert.AreEqual(HidDevice.ReadStatus.WaitTimedOut, reader.ReadNext(out _, out _, 16));
            Assert.AreEqual(HidDevice.ReadStatus.Success, reader.ReadNext(out byte[] report, out _, 16));
            Assert.AreSame(buffers[0], report);
            CollectionAssert.AreEqual(new[] { "submit:0", "wait:0", "wait:0", "submit:1" }, backend.Events);

            reader.Dispose();
            Assert.AreEqual(1, backend.CancelCount);
            Assert.AreEqual(1, backend.DisposeCount);
        }

        [TestMethod]
        public void PipelinedReaderSurfacesDeferredRearmErrorOnNextCall()
        {
            byte[][] buffers = { new byte[8], new byte[8] };
            var backend = new FakeReadBackend(buffers);
            backend.SubmitHandler = idx => idx == 1 ? (false, false, 1167) : (true, false, 0);

            using var reader = new PipelinedHidReader(buffers, backend);
            Assert.AreEqual(HidDevice.ReadStatus.Success, reader.ReadNext(out _, out _, 16));
            Assert.AreEqual(HidDevice.ReadStatus.ReadError, reader.ReadNext(out _, out int err, 16));
            Assert.AreEqual(1167, err);
        }

        [TestMethod]
        public void BluetoothStallRecoveryRecoversAndDropsStaleFrames()
        {
            byte[] nextQuery = BuildValidDualSenseBtReport(timestamp: 1000, lx: 220);
            var recovery = new BluetoothStallRecovery(
                vendorId: 0x054C,
                productId: 0x0CE6,
                ConnectionType.BT,
                buf =>
                {
                    Buffer.BlockCopy(nextQuery, 0, buf, 0, nextQuery.Length);
                    return HidDevice.ReadStatus.Success;
                });

            Assert.IsTrue(recovery.Enabled);
            Assert.AreEqual(16u, recovery.StreamingWaitMs);

            Assert.IsTrue(recovery.TryRecover(out byte[] recovered));
            Assert.AreEqual(220, recovered[2]);
            Assert.AreEqual(1, recovery.RecoveredCount);
            Assert.IsTrue(recovery.Recovering);
            Assert.AreEqual(4u, recovery.StreamingWaitMs);

            // Older or equal timestamps must be dropped to avoid replaying stale inputs.
            Assert.IsFalse(recovery.AcceptStreamingReport(BuildValidDualSenseBtReport(999)));
            Assert.IsFalse(recovery.AcceptStreamingReport(BuildValidDualSenseBtReport(1000)));
            Assert.IsTrue(recovery.Recovering);

            // Newer timestamp exits recovery mode.
            Assert.IsTrue(recovery.AcceptStreamingReport(BuildValidDualSenseBtReport(1001)));
            Assert.IsFalse(recovery.Recovering);
            Assert.AreEqual(16u, recovery.StreamingWaitMs);
        }

        [TestMethod]
        public void BluetoothStallRecoveryDisablesAfterFailedQuery()
        {
            var recovery = new BluetoothStallRecovery(
                vendorId: 0x054C,
                productId: 0x0CE6,
                ConnectionType.BT,
                _ => HidDevice.ReadStatus.ReadError);

            Assert.IsFalse(recovery.TryRecover(out _));
            Assert.IsFalse(recovery.Enabled);
        }

        [TestMethod]
        public void CoalescingOutputWriterDoesNotBlockAndKeepsLatestReport()
        {
            using var gate = new ManualResetEventSlim(false);
            using var firstStarted = new ManualResetEventSlim(false);
            var seen = new List<byte>();

            using var writer = new CoalescingOutputWriter(4, 50, (buf, _) =>
            {
                lock (seen)
                {
                    seen.Add(buf[0]);
                }

                if (buf[0] == 1)
                {
                    firstStarted.Set();
                    gate.Wait(2000);
                }

                return buf[0] != 9;
            });

            writer.Enqueue(new byte[] { 1, 0, 0, 0 });
            Assert.IsTrue(firstStarted.Wait(1000));

            // While backend is stalled on packet 1, rapid updates coalesce without blocking.
            writer.Enqueue(new byte[] { 2, 0, 0, 0 });
            writer.Enqueue(new byte[] { 3, 0, 0, 0 });
            writer.Enqueue(new byte[] { 4, 0, 0, 0 });
            Assert.AreEqual(2, writer.CoalescedCount);

            gate.Set();
            SpinWait.SpinUntil(() => writer.SubmittedCount >= 2, 1000);

            writer.Enqueue(new byte[] { 9, 0, 0, 0 });
            SpinWait.SpinUntil(() => writer.FailedOrTimedOutCount >= 1, 1000);

            CollectionAssert.AreEqual(new byte[] { 1, 4, 9 }, seen);
            Assert.AreEqual(2, writer.SubmittedCount);
            Assert.AreEqual(1, writer.FailedOrTimedOutCount);
        }
    }
}
