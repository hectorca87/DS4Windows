using System;
using System.Buffers.Binary;

namespace DS4Windows
{
    /// <summary>
    /// Current-state fallback for stalled Sony DualSense Bluetooth input streams.
    /// When overlapped interrupt reads time out without a real disconnect, queries
    /// the latest 0x31 input report via HidD_GetInputReport and drains older queued
    /// streaming packets so stale inputs are never replayed.
    /// </summary>
    internal sealed class BluetoothStallRecovery
    {
        internal const int DualSenseBtReportLength = 78;
        internal const byte DualSenseBtReportId = 0x31;
        private const int Crc32Offset = 74;
        private const int TimestampOffset = 29;
        private const uint DualSenseInputCrcSeed = 2351727372u; // ~CRC32({ 0xA1 })

        private readonly Func<byte[], HidDevice.ReadStatus> queryCurrentReport;
        private readonly byte[] scratchBuffer;
        private bool recovering;
        private uint watermarkTimestamp;

        internal bool Enabled { get; private set; }
        internal bool Recovering => recovering;
        internal long RecoveredCount { get; private set; }
        internal uint StreamingWaitMs => recovering ? 4u : 16u;

        internal BluetoothStallRecovery(
            int vendorId,
            int productId,
            ConnectionType connectionType,
            Func<byte[], HidDevice.ReadStatus> queryCurrentReport,
            bool enabled = true)
        {
            this.queryCurrentReport = queryCurrentReport;
            Enabled = enabled &&
                queryCurrentReport != null &&
                connectionType == ConnectionType.BT &&
                vendorId == 0x054C &&
                (productId == 0x0CE6 || productId == 0x0DF2);
            scratchBuffer = new byte[DualSenseBtReportLength];
        }

        internal bool TryRecover(out byte[] report)
        {
            report = null;
            if (!Enabled)
            {
                return false;
            }

            Array.Clear(scratchBuffer);
            scratchBuffer[0] = DualSenseBtReportId;
            if (queryCurrentReport(scratchBuffer) != HidDevice.ReadStatus.Success ||
                !IsValidDualSenseBtReport(scratchBuffer))
            {
                // Fail closed for the rest of this connection if the adapter rejects HidD_GetInputReport.
                Enabled = false;
                return false;
            }

            uint ts = ReadTimestamp(scratchBuffer);
            if (recovering && !IsNewerTimestamp(ts, watermarkTimestamp))
            {
                return false;
            }

            watermarkTimestamp = ts;
            recovering = true;
            RecoveredCount++;
            report = scratchBuffer;
            return true;
        }

        internal bool AcceptStreamingReport(byte[] report)
        {
            if (!recovering)
            {
                return true;
            }

            if (!IsValidDualSenseBtReport(report))
            {
                return false;
            }

            uint ts = ReadTimestamp(report);
            if (!IsNewerTimestamp(ts, watermarkTimestamp))
            {
                return false;
            }

            recovering = false;
            return true;
        }

        internal static uint ReadTimestamp(byte[] report) =>
            BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(TimestampOffset, 4));

        internal static bool IsNewerTimestamp(uint value, uint previous) =>
            unchecked((int)(value - previous)) > 0;

        internal static bool IsValidDualSenseBtReport(byte[] report)
        {
            if (report == null || report.Length < DualSenseBtReportLength)
            {
                return false;
            }

            if (report[0] != DualSenseBtReportId || (report[1] & 0x03) != 0x01)
            {
                return false;
            }

            uint recvCrc = BinaryPrimitives.ReadUInt32LittleEndian(report.AsSpan(Crc32Offset, 4));
            uint seed = DualSenseInputCrcSeed;
            int offset = 0;
            int crcPos = Crc32Offset;
            uint calcCrc = ~Crc32Algorithm.CalculateFasterBT78Hash(ref seed, ref report, ref offset, ref crcPos);
            return recvCrc == calcCrc;
        }
    }
}
