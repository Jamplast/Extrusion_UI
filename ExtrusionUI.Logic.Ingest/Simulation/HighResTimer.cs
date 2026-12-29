using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ExtrusionUI.Logic.Ingest.Simulation
{
    /// <summary>
    /// Sub-millisecond sleep using a high-resolution waitable timer (Win10 1803+).
    /// Unlike timeBeginPeriod this does not change the system-wide timer resolution.
    /// Falls back to a normal waitable timer (~1-15 ms granularity) if unsupported.
    /// </summary>
    public sealed class HighResTimer : IDisposable
    {
        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        private const uint TIMER_ALL_ACCESS = 0x1F0003;
        private const uint INFINITE = 0xFFFFFFFF;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private IntPtr _handle;
        public bool IsHighResolution { get; }

        public HighResTimer()
        {
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            IsHighResolution = _handle != IntPtr.Zero;
            if (_handle == IntPtr.Zero)
                _handle = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
        }

        public void Wait(int microseconds)
        {
            if (_handle == IntPtr.Zero) { Thread.Sleep(Math.Max(1, microseconds / 1000)); return; }
            long due = -10L * microseconds; // negative = relative, 100 ns units
            SetWaitableTimer(_handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
            WaitForSingleObject(_handle, INFINITE);
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; }
        }
    }
}
