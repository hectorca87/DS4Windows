using System;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;
using Windows.Win32.System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Holds a user-mode Windows PowerRequest (PowerRequestExecutionRequired) while
    /// controller input is active so idle/power throttling does not stall processing.
    /// Released after 5 seconds of inactivity or on Stop(). Requires no elevation.
    /// </summary>
    internal sealed class InputPowerRequest : IDisposable
    {
        internal const long IdleGraceMilliseconds = 5_000;
        private const int StickActivityThreshold = 24;
        private const int TriggerActivityThreshold = 8;

        private readonly Func<IDisposable> acquire;
        private readonly object gate = new();
        private bool active;
        private long lastActivityMs = -1;
        private long nextAcquireAttemptMs;
        private IDisposable currentLease;
        private bool leaseHeld;

        internal InputPowerRequest(Func<IDisposable> acquire = null)
        {
            this.acquire = acquire ?? WindowsExecutionPowerLease.TryCreate;
        }

        internal void Start()
        {
            lock (gate)
            {
                active = true;
                lastActivityMs = -1;
                nextAcquireAttemptMs = 0;
            }
        }

        internal void Stop()
        {
            lock (gate)
            {
                active = false;
                ReleaseLeaseLocked();
            }
        }

        internal void ObserveInput(DS4State state, long nowMs)
        {
            if (!Volatile.Read(ref active) || state == null || !HasActivity(state))
            {
                return;
            }

            long last = Volatile.Read(ref lastActivityMs);
            while (nowMs > last)
            {
                long prev = Interlocked.CompareExchange(ref lastActivityMs, nowMs, last);
                if (prev == last)
                {
                    break;
                }

                last = prev;
            }

            if (Volatile.Read(ref leaseHeld))
            {
                return;
            }

            Update(nowMs);
        }

        internal void Update(long nowMs)
        {
            lock (gate)
            {
                if (!active)
                {
                    ReleaseLeaseLocked();
                    return;
                }

                long last = Volatile.Read(ref lastActivityMs);
                bool shouldHold = last >= 0 && (nowMs - last) < IdleGraceMilliseconds;
                if (shouldHold)
                {
                    if (currentLease == null && nowMs >= nextAcquireAttemptMs)
                    {
                        nextAcquireAttemptMs = nowMs + 1_000;
                        try
                        {
                            currentLease = acquire();
                        }
                        catch
                        {
                            currentLease = null;
                        }

                        Volatile.Write(ref leaseHeld, currentLease != null);
                    }
                }
                else
                {
                    ReleaseLeaseLocked();
                }
            }
        }

        private void ReleaseLeaseLocked()
        {
            currentLease?.Dispose();
            currentLease = null;
            Volatile.Write(ref leaseHeld, false);
        }

        public void Dispose() => Stop();

        internal static bool HasActivity(DS4State state) =>
            state.Square || state.Triangle || state.Circle || state.Cross ||
            state.DpadUp || state.DpadDown || state.DpadLeft || state.DpadRight ||
            state.L1 || state.R1 || state.L2Btn || state.R2Btn ||
            state.L3 || state.R3 || state.Share || state.Options || state.PS ||
            state.L2 >= TriggerActivityThreshold || state.R2 >= TriggerActivityThreshold ||
            Math.Abs(state.LX - 128) >= StickActivityThreshold ||
            Math.Abs(state.LY - 128) >= StickActivityThreshold ||
            Math.Abs(state.RX - 128) >= StickActivityThreshold ||
            Math.Abs(state.RY - 128) >= StickActivityThreshold;

        private sealed unsafe class WindowsExecutionPowerLease : IDisposable
        {
            private SafeFileHandle handle;
            private bool requestSet;

            private WindowsExecutionPowerLease(SafeFileHandle handle, bool requestSet)
            {
                this.handle = handle;
                this.requestSet = requestSet;
            }

            internal static IDisposable TryCreate()
            {
                try
                {
                    fixed (char* reasonPtr = "DS4Windows active controller input")
                    {
                        REASON_CONTEXT context = new()
                        {
                            Version = PInvoke.POWER_REQUEST_CONTEXT_VERSION,
                            Flags = POWER_REQUEST_CONTEXT_FLAGS.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                        };
                        context.Reason.SimpleReasonString = reasonPtr;

                        SafeFileHandle req = PInvoke.PowerCreateRequest(context);
                        if (req == null || req.IsInvalid)
                        {
                            req?.Dispose();
                            return null;
                        }

                        if (!PInvoke.PowerSetRequest(req, POWER_REQUEST_TYPE.PowerRequestExecutionRequired))
                        {
                            req.Dispose();
                            return null;
                        }

                        return new WindowsExecutionPowerLease(req, true);
                    }
                }
                catch
                {
                    return null;
                }
            }

            public void Dispose()
            {
                SafeFileHandle h = Interlocked.Exchange(ref handle, null);
                if (h == null)
                {
                    return;
                }

                try
                {
                    if (requestSet && !h.IsInvalid && !h.IsClosed)
                    {
                        PInvoke.PowerClearRequest(h, POWER_REQUEST_TYPE.PowerRequestExecutionRequired);
                    }
                }
                catch
                {
                    // Ignore cleanup errors on shutdown.
                }
                finally
                {
                    h.Dispose();
                }
            }
        }
    }
}
