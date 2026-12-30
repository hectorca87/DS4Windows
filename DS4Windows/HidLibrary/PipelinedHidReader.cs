using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace DS4Windows
{
    /// <summary>
    /// Double-buffered asynchronous HID reader. The alternate buffer is submitted
    /// immediately before returning a completed report so mapping, ViGEmBus updates,
    /// and callbacks never leave the HID driver without a pending read.
    /// </summary>
    internal sealed class PipelinedHidReader : IDisposable
    {
        internal interface IPipelinedReadBackend : IDisposable
        {
            bool TrySubmit(int bufferIndex, out bool completedSynchronously, out int winError);
            HidDevice.ReadStatus WaitForCompletion(int bufferIndex, uint timeoutMs, out int winError);
            void CancelAndDrain();
        }

        private readonly byte[][] buffers;
        private readonly IPipelinedReadBackend backend;
        private int activeBufferIndex;
        private bool operationPending;
        private bool operationCompletedSynchronously;
        private HidDevice.ReadStatus deferredStatus = HidDevice.ReadStatus.Success;
        private int deferredWinError;
        private bool disposed;

        internal PipelinedHidReader(byte[][] buffers, IPipelinedReadBackend backend)
        {
            if (buffers == null || buffers.Length != 2 ||
                buffers[0] == null || buffers[1] == null ||
                buffers[0].Length == 0 || buffers[0].Length != buffers[1].Length)
            {
                throw new ArgumentException("Exactly two equal, non-empty report buffers are required.", nameof(buffers));
            }

            this.buffers = buffers;
            this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        internal static PipelinedHidReader CreateWin32(SafeFileHandle handle, int reportLength)
        {
            byte[][] buffers = { new byte[reportLength], new byte[reportLength] };
            var backend = new Win32PipelinedReadBackend(handle, buffers);
            return new PipelinedHidReader(buffers, backend);
        }

        internal HidDevice.ReadStatus ReadNext(out byte[] report, out int winError, uint timeoutMs = uint.MaxValue)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            report = null;
            winError = 0;

            if (deferredStatus != HidDevice.ReadStatus.Success)
            {
                HidDevice.ReadStatus status = deferredStatus;
                winError = deferredWinError;
                deferredStatus = HidDevice.ReadStatus.Success;
                deferredWinError = 0;
                return status;
            }

            if (!operationPending)
            {
                if (!backend.TrySubmit(activeBufferIndex, out bool syncComplete, out winError))
                {
                    return HidDevice.ReadStatus.ReadError;
                }

                operationPending = true;
                operationCompletedSynchronously = syncComplete;
            }

            if (!operationCompletedSynchronously)
            {
                HidDevice.ReadStatus status = backend.WaitForCompletion(activeBufferIndex, timeoutMs, out winError);
                if (status == HidDevice.ReadStatus.WaitTimedOut)
                {
                    // Keep the overlapped read armed so streaming resumes with zero blind gap.
                    return status;
                }

                if (status != HidDevice.ReadStatus.Success)
                {
                    operationPending = false;
                    operationCompletedSynchronously = false;
                    return status;
                }
            }

            int completedIndex = activeBufferIndex;
            operationPending = false;
            operationCompletedSynchronously = false;

            // Submit the alternate buffer before exposing the completed report to callers.
            int nextIndex = completedIndex ^ 1;
            activeBufferIndex = nextIndex;
            if (backend.TrySubmit(nextIndex, out bool nextSync, out int rearmErr))
            {
                operationPending = true;
                operationCompletedSynchronously = nextSync;
            }
            else
            {
                deferredStatus = HidDevice.ReadStatus.ReadError;
                deferredWinError = rearmErr;
            }

            report = buffers[completedIndex];
            return HidDevice.ReadStatus.Success;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            operationPending = false;
            backend.CancelAndDrain();
            backend.Dispose();
        }
    }

    internal sealed unsafe class Win32PipelinedReadBackend : PipelinedHidReader.IPipelinedReadBackend
    {
        private readonly SafeFileHandle handle;
        private readonly byte[][] buffers;
        private readonly GCHandle[] pinnedBuffers = new GCHandle[2];
        private readonly IntPtr[] overlappedPtrs = new IntPtr[2];
        private readonly ManualResetEvent[] events = new ManualResetEvent[2];
        private readonly bool[] inFlight = new bool[2];
        private bool disposed;

        internal Win32PipelinedReadBackend(SafeFileHandle handle, byte[][] buffers)
        {
            this.handle = handle ?? throw new ArgumentNullException(nameof(handle));
            this.buffers = buffers;

            for (int i = 0; i < 2; i++)
            {
                pinnedBuffers[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                events[i] = new ManualResetEvent(false);
                overlappedPtrs[i] = Marshal.AllocHGlobal(sizeof(NativeOverlapped));
                NativeOverlapped* ov = (NativeOverlapped*)overlappedPtrs[i];
                *ov = default;
                ov->EventHandle = events[i].SafeWaitHandle.DangerousGetHandle();
            }
        }

        public bool TrySubmit(int bufferIndex, out bool completedSynchronously, out int winError)
        {
            completedSynchronously = false;
            winError = 0;
            if (disposed || handle.IsInvalid || handle.IsClosed)
            {
                winError = (int)WIN32_ERROR.ERROR_INVALID_HANDLE;
                return false;
            }

            events[bufferIndex].Reset();
            NativeOverlapped* ov = (NativeOverlapped*)overlappedPtrs[bufferIndex];
            ov->InternalLow = IntPtr.Zero;
            ov->InternalHigh = IntPtr.Zero;
            ov->OffsetLow = 0;
            ov->OffsetHigh = 0;
            ov->EventHandle = events[bufferIndex].SafeWaitHandle.DangerousGetHandle();

            byte* bufPtr = (byte*)pinnedBuffers[bufferIndex].AddrOfPinnedObject();
            uint bytesToRead = (uint)buffers[bufferIndex].Length;
            uint bytesRead = 0;

            if (PInvoke.ReadFile(new HANDLE(handle.DangerousGetHandle()), bufPtr, bytesToRead, &bytesRead, ov))
            {
                inFlight[bufferIndex] = false;
                completedSynchronously = true;
                return true;
            }

            int err = Marshal.GetLastWin32Error();
            if (err == (int)WIN32_ERROR.ERROR_IO_PENDING)
            {
                inFlight[bufferIndex] = true;
                return true;
            }

            inFlight[bufferIndex] = false;
            winError = err;
            return false;
        }

        public HidDevice.ReadStatus WaitForCompletion(int bufferIndex, uint timeoutMs, out int winError)
        {
            winError = 0;
            if (disposed || handle.IsInvalid || handle.IsClosed)
            {
                winError = (int)WIN32_ERROR.ERROR_INVALID_HANDLE;
                return HidDevice.ReadStatus.ReadError;
            }

            NativeOverlapped* ov = (NativeOverlapped*)overlappedPtrs[bufferIndex];
            uint bytesTransferred = 0;
            if (PInvoke.GetOverlappedResultEx(new HANDLE(handle.DangerousGetHandle()), ov, &bytesTransferred, timeoutMs, false))
            {
                inFlight[bufferIndex] = false;
                return HidDevice.ReadStatus.Success;
            }

            int err = Marshal.GetLastWin32Error();
            winError = err;
            if (err == NativeMethods.WAIT_TIMEOUT)
            {
                return HidDevice.ReadStatus.WaitTimedOut;
            }

            inFlight[bufferIndex] = false;
            return HidDevice.ReadStatus.ReadError;
        }

        public void CancelAndDrain()
        {
            if (handle.IsInvalid || handle.IsClosed)
            {
                return;
            }

            var rawHandle = new HANDLE(handle.DangerousGetHandle());
            for (int i = 0; i < 2; i++)
            {
                if (!inFlight[i])
                {
                    continue;
                }

                NativeOverlapped* ov = (NativeOverlapped*)overlappedPtrs[i];
                PInvoke.CancelIoEx(rawHandle, ov);
                uint transferred = 0;
                PInvoke.GetOverlappedResult(rawHandle, ov, &transferred, true);
                inFlight[i] = false;
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            CancelAndDrain();
            disposed = true;

            for (int i = 0; i < 2; i++)
            {
                if (overlappedPtrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(overlappedPtrs[i]);
                    overlappedPtrs[i] = IntPtr.Zero;
                }

                if (pinnedBuffers[i].IsAllocated)
                {
                    pinnedBuffers[i].Free();
                }

                events[i]?.Dispose();
                events[i] = null;
            }
        }
    }
}
