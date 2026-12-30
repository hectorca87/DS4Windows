using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// User-mode Windows 10/11 scheduling optimizations: opts out of EcoQoS and
    /// timer-resolution throttling for the process, and registers input read threads
    /// with MMCSS under the "Games" profile at critical priority. Requires no elevation.
    /// </summary>
    internal static class ProcessRealtimeOptimizer
    {
        private const int ProcessPowerThrottlingClass = 4;
        private const uint ProcessPowerThrottlingCurrentVersion = 1;
        private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
        private const uint ProcessPowerThrottlingIgnoreTimerResolution = 0x4;
        private const int AvrtPriorityCritical = 2;

        private static readonly IDisposable NoopScope = new NoopDisposable();

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(
            IntPtr hProcess,
            int processInformationClass,
            ref PROCESS_POWER_THROTTLING_STATE processInformation,
            uint processInformationSize);

        [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

        [DllImport("avrt.dll", SetLastError = true)]
        private static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);

        [DllImport("avrt.dll", SetLastError = true)]
        private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

        internal static bool DisablePowerThrottling()
        {
            try
            {
                IntPtr processHandle = Process.GetCurrentProcess().Handle;
                uint size = (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>();

                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = ProcessPowerThrottlingCurrentVersion,
                    ControlMask = ProcessPowerThrottlingExecutionSpeed | ProcessPowerThrottlingIgnoreTimerResolution,
                    StateMask = 0,
                };

                if (SetProcessInformation(processHandle, ProcessPowerThrottlingClass, ref state, size))
                {
                    return true;
                }

                // Windows 10 builds prior to 21H2 do not recognize IGNORE_TIMER_RESOLUTION.
                state.ControlMask = ProcessPowerThrottlingExecutionSpeed;
                return SetProcessInformation(processHandle, ProcessPowerThrottlingClass, ref state, size);
            }
            catch
            {
                return false;
            }
        }

        internal static IDisposable EnterGamesMmcssScope()
        {
            try
            {
                uint taskIndex = 0;
                IntPtr handle = AvSetMmThreadCharacteristicsW("Games", ref taskIndex);
                if (handle == IntPtr.Zero)
                {
                    return NoopScope;
                }

                AvSetMmThreadPriority(handle, AvrtPriorityCritical);
                return new MmcssScope(handle);
            }
            catch
            {
                return NoopScope;
            }
        }

        private sealed class MmcssScope : IDisposable
        {
            private IntPtr handle;

            internal MmcssScope(IntPtr handle)
            {
                this.handle = handle;
            }

            public void Dispose()
            {
                IntPtr h = Interlocked.Exchange(ref handle, IntPtr.Zero);
                if (h == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    AvRevertMmThreadCharacteristics(h);
                }
                catch
                {
                    // Ignore cleanup failures on thread exit.
                }
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
