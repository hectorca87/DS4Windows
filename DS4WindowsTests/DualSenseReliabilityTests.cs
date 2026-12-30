using System.Buffers.Binary;
using System.Threading;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF.DS4Control;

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

        [TestMethod]
        public void DS4OutDeviceExtrasCopyBytesMatchesStructOffsets()
        {
            DS4_REPORT_EX report = default;
            report.bThumbLX = 0x11;
            report.bThumbLY = 0x22;
            report.wButtons = 0x3456;
            report.bSpecial = 0x78;
            report.bTriggerL = 0x9A;
            report.bTriggerR = 0xBC;
            report.wTimestamp = 0xDEF0;
            report.wGyroX = -1234;
            report.bBatteryLvlSpecial = 0x09;
            report.bTouchPacketsN = 1;
            report.sCurrentTouch.bPacketCounter = 0x42;

            byte[] buffer = new byte[63];
            DS4OutDeviceExtras.CopyBytes(ref report, buffer);

            Assert.AreEqual(0x11, buffer[0]);
            Assert.AreEqual(0x22, buffer[1]);
            Assert.AreEqual(0x3456, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2)));
            Assert.AreEqual(0x78, buffer[6]);
            Assert.AreEqual(0x9A, buffer[7]);
            Assert.AreEqual(0xBC, buffer[8]);
            Assert.AreEqual(0xDEF0, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(9, 2)));
            Assert.AreEqual(-1234, BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(12, 2)));
            Assert.AreEqual(0x09, buffer[29]);
            Assert.AreEqual(1, buffer[32]);
            Assert.AreEqual(0x42, buffer[33]);

            Assert.ThrowsException<ArgumentException>(() => DS4OutDeviceExtras.CopyBytes(ref report, new byte[62]));
        }

        [TestMethod]
        public void DebouncerSetDurationUpdatesZeroInitialDurationAndReusesState()
        {
            var debouncer = new Debouncer(TimeSpan.Zero);
            debouncer.AddDebouncer(nameof(DS4State.Cross));
            debouncer.SetDuration(TimeSpan.FromMilliseconds(20));

            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var input = new DS4State { Cross = true, ReportTimeStamp = baseTime };
            DS4State first = debouncer.ProcessInput(input);
            Assert.IsTrue(first.Cross);

            input.Cross = false;
            input.ReportTimeStamp = baseTime.AddMilliseconds(10);
            DS4State duringDebounce = debouncer.ProcessInput(input);
            Assert.IsTrue(duringDebounce.Cross);
            Assert.AreSame(first, duringDebounce);

            input.ReportTimeStamp = baseTime.AddMilliseconds(25);
            DS4State afterDebounce = debouncer.ProcessInput(input);
            Assert.IsFalse(afterDebounce.Cross);
            Assert.AreSame(first, afterDebounce);
        }

        [TestMethod]
        public void MouseParseTriggerListHandlesEmptyValidAndInvalid()
        {
            var empty = Mouse.ParseTriggerList(string.Empty);
            Assert.IsTrue(empty.IsEmpty);
            Assert.AreEqual(0, empty.Ids.Length);
            Assert.IsFalse(empty.HasInvalidToken);

            var singleNeg = Mouse.ParseTriggerList("-1");
            Assert.IsFalse(singleNeg.IsEmpty);
            CollectionAssert.AreEqual(new[] { -1 }, singleNeg.Ids);
            Assert.IsFalse(singleNeg.HasInvalidToken);

            var valid = Mouse.ParseTriggerList("1,2,3");
            Assert.IsFalse(valid.IsEmpty);
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, valid.Ids);
            Assert.IsFalse(valid.HasInvalidToken);

            var mixed = Mouse.ParseTriggerList("1,bad,3");
            Assert.IsFalse(mixed.IsEmpty);
            CollectionAssert.AreEqual(new[] { 1, 3 }, mixed.Ids);
            Assert.IsTrue(mixed.HasInvalidToken);

            var leadingComma = Mouse.ParseTriggerList(",1");
            Assert.IsTrue(leadingComma.IsEmpty);
        }

        [TestMethod]
        public unsafe void SixAxisCalibrationPrecomputesScaleAndReusesEventArgs()
        {
            var sixAxis = new DS4SixAxis();
            sixAxis.StopContinuousCalibration();

            byte[] calib = new byte[41];
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(7, 2), 8000);   // pitchPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(9, 2), 8000);   // yawPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(11, 2), 8000);  // rollPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(13, 2), -8000); // pitchMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(15, 2), -8000); // yawMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(17, 2), -8000); // rollMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(19, 2), 1000);  // gyroSpeedPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(21, 2), 1000);  // gyroSpeedMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(23, 2), 4096);  // accelXPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(25, 2), -4096); // accelXMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(27, 2), 4096);  // accelYPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(29, 2), -4096); // accelYMinus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(31, 2), 4096);  // accelZPlus
            BinaryPrimitives.WriteInt16LittleEndian(calib.AsSpan(33, 2), -4096); // accelZMinus
            sixAxis.setCalibrationData(ref calib, false);

            var received = new List<SixAxisEventArgs>();
            sixAxis.SixAccelMoved += (_, args) => received.Add(args);

            byte[] gyro = new byte[6];
            byte[] accel = new byte[6];
            BinaryPrimitives.WriteInt16LittleEndian(gyro.AsSpan(0, 2), 100);  // pitch
            BinaryPrimitives.WriteInt16LittleEndian(gyro.AsSpan(2, 2), 200);  // yaw
            BinaryPrimitives.WriteInt16LittleEndian(gyro.AsSpan(4, 2), 300);  // roll
            BinaryPrimitives.WriteInt16LittleEndian(accel.AsSpan(0, 2), 500); // accelX
            BinaryPrimitives.WriteInt16LittleEndian(accel.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteInt16LittleEndian(accel.AsSpan(4, 2), 0);

            var state = new DS4State { ReportTimeStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            fixed (byte* g = gyro, a = accel)
            {
                sixAxis.handleSixaxis(g, a, state, 0.004);
                Assert.AreEqual(200, state.Motion.gyroPitchFull);
                Assert.AreEqual(-400, state.Motion.gyroYawFull);
                Assert.AreEqual(-600, state.Motion.gyroRollFull);
                Assert.AreEqual(-1000, state.Motion.accelXFull);

                state.ReportTimeStamp = state.ReportTimeStamp.AddMilliseconds(4);
                sixAxis.handleSixaxis(g, a, state, 0.004);
            }

            Assert.AreEqual(2, received.Count);
            Assert.AreSame(received[0], received[1]);
        }

        private sealed class FakeLease : IDisposable
        {
            public int DisposeCount;
            public void Dispose() => DisposeCount++;
        }

        [TestMethod]
        public void InputPowerRequestSkipsAcquireWhenLeaseAlreadyHeld()
        {
            int acquireCount = 0;
            FakeLease lastLease = null;
            using var req = new InputPowerRequest(() =>
            {
                acquireCount++;
                lastLease = new FakeLease();
                return lastLease;
            });

            req.Start();
            var activeState = new DS4State { Cross = true };
            req.ObserveInput(activeState, 1000);
            req.ObserveInput(activeState, 1004);
            req.ObserveInput(activeState, 1008);

            Assert.AreEqual(1, acquireCount);
            Assert.AreEqual(0, lastLease.DisposeCount);

            req.Update(1008 + InputPowerRequest.IdleGraceMilliseconds);
            Assert.AreEqual(1, lastLease.DisposeCount);
        }

        [TestMethod]
        public void ProcessRealtimeOptimizerRunsAndDisposesCleanly()
        {
            _ = ProcessRealtimeOptimizer.DisablePowerThrottling();
            IDisposable scope = ProcessRealtimeOptimizer.EnterGamesMmcssScope();
            Assert.IsNotNull(scope);
            scope.Dispose();
            scope.Dispose();
        }
    }
}
