using System;
using System.Runtime.InteropServices;

namespace MouseAndKeyCounter.Services
{
    public class SystemMetricsService
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

        private long _lastIdleTime = 0;
        private long _lastKernelTime = 0;
        private long _lastUserTime = 0;

        public double CurrentCpuPercent { get; private set; }
        public double CurrentRamPercent { get; private set; }

        public void UpdateMetrics()
        {
            // Update RAM
            try
            {
                MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(mem))
                {
                    CurrentRamPercent = mem.dwMemoryLoad;
                }
            }
            catch { }

            // Update CPU
            try
            {
                long idle, kernel, user;
                if (GetSystemTimes(out idle, out kernel, out user))
                {
                    if (_lastIdleTime != 0 && _lastKernelTime != 0)
                    {
                        long deltaIdle = idle - _lastIdleTime;
                        long deltaKernel = kernel - _lastKernelTime;
                        long deltaUser = user - _lastUserTime;
                        long total = deltaKernel + deltaUser;

                        if (total > 0)
                        {
                            double cpu = (1.0 - ((double)deltaIdle / total)) * 100.0;
                            CurrentCpuPercent = Math.Max(0.0, Math.Min(100.0, Math.Round(cpu, 1)));
                        }
                    }

                    _lastIdleTime = idle;
                    _lastKernelTime = kernel;
                    _lastUserTime = user;
                }
            }
            catch { }
        }
    }
}
