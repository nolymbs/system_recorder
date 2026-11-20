using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace MouseAndKeyCounter.Services
{
    public class ProcessNetUsage
    {
        public string ProcessName;
        public long ReadBytes;
        public long WriteBytes;

        public ProcessNetUsage() { }

        public ProcessNetUsage(string name, long read, long write)
        {
            ProcessName = name;
            ReadBytes = read;
            WriteBytes = write;
        }
    }

    public class NetworkDelta
    {
        public long DeltaRx;
        public long DeltaTx;

        public NetworkDelta(long rx, long tx)
        {
            DeltaRx = rx;
            DeltaTx = tx;
        }
    }

    public class NetworkMonitorService
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOp;
            public ulong WriteOp;
            public ulong OtherOp;
            public ulong ReadBytes;
            public ulong WriteBytes;
            public ulong OtherBytes;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS io);

        private long _lastTotalRx = -1;
        private long _lastTotalTx = -1;
        private DateTime _lastCheckTime = DateTime.UtcNow;

        public double CurrentDownloadSpeed { get; private set; } // Bytes/sec
        public double CurrentUploadSpeed { get; private set; }   // Bytes/sec

        private readonly Dictionary<int, IO_COUNTERS> _lastProcessIo = new Dictionary<int, IO_COUNTERS>();

        public NetworkDelta UpdateNetworkStats()
        {
            long currentRx = 0;
            long currentTx = 0;

            try
            {
                NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                foreach (NetworkInterface ni in interfaces)
                {
                    if (ni.OperationalStatus == OperationalStatus.Up &&
                        ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    {
                        try
                        {
                            IPv4InterfaceStatistics stats = ni.GetIPv4Statistics();
                            currentRx += stats.BytesReceived;
                            currentTx += stats.BytesSent;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            DateTime now = DateTime.UtcNow;
            double seconds = (now - _lastCheckTime).TotalSeconds;
            if (seconds <= 0.05) seconds = 0.05;

            long deltaRx = 0;
            long deltaTx = 0;

            if (_lastTotalRx != -1 && _lastTotalTx != -1)
            {
                if (currentRx >= _lastTotalRx) deltaRx = currentRx - _lastTotalRx;
                if (currentTx >= _lastTotalTx) deltaTx = currentTx - _lastTotalTx;

                CurrentDownloadSpeed = deltaRx / seconds;
                CurrentUploadSpeed = deltaTx / seconds;
            }

            _lastTotalRx = currentRx;
            _lastTotalTx = currentTx;
            _lastCheckTime = now;

            return new NetworkDelta(deltaRx, deltaTx);
        }

        public Dictionary<string, ProcessNetUsage> SampleProcessIoDeltas()
        {
            Dictionary<string, ProcessNetUsage> deltas = new Dictionary<string, ProcessNetUsage>();

            try
            {
                Process[] processes = Process.GetProcesses();
                foreach (Process p in processes)
                {
                    try
                    {
                        IO_COUNTERS io;
                        if (GetProcessIoCounters(p.Handle, out io))
                        {
                            int pid = p.Id;
                            if (_lastProcessIo.ContainsKey(pid))
                            {
                                IO_COUNTERS prev = _lastProcessIo[pid];
                                long dRead = (long)(io.ReadBytes >= prev.ReadBytes ? io.ReadBytes - prev.ReadBytes : 0);
                                long dWrite = (long)(io.WriteBytes >= prev.WriteBytes ? io.WriteBytes - prev.WriteBytes : 0);

                                if (dRead > 0 || dWrite > 0)
                                {
                                    string pName = p.ProcessName;
                                    if (pName.Equals("chrome", StringComparison.OrdinalIgnoreCase)) pName = "Google Chrome";
                                    else if (pName.Equals("msedge", StringComparison.OrdinalIgnoreCase)) pName = "Microsoft Edge";
                                    else if (pName.Equals("firefox", StringComparison.OrdinalIgnoreCase)) pName = "Mozilla Firefox";
                                    else if (pName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) pName = "File Explorer";
                                    else if (pName.Equals("vlc", StringComparison.OrdinalIgnoreCase)) pName = "VLC media player";
                                    else if (pName.Equals("steam", StringComparison.OrdinalIgnoreCase)) pName = "Steam";
                                    else if (pName.Equals("discord", StringComparison.OrdinalIgnoreCase)) pName = "Discord";
                                    else if (pName.Equals("spotify", StringComparison.OrdinalIgnoreCase)) pName = "Spotify";

                                    if (!deltas.ContainsKey(pName)) deltas[pName] = new ProcessNetUsage(pName, 0, 0);
                                    ProcessNetUsage cur = deltas[pName];
                                    cur.ReadBytes += dRead;
                                    cur.WriteBytes += dWrite;
                                }
                            }
                            _lastProcessIo[pid] = io;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            return deltas;
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024) return string.Format("{0:F0} B/s", bytesPerSec);
            if (bytesPerSec < 1024 * 1024) return string.Format("{0:F2} KB/s", bytesPerSec / 1024.0);
            if (bytesPerSec < 1024 * 1024 * 1024) return string.Format("{0:F2} MB/s", bytesPerSec / (1024.0 * 1024.0));
            return string.Format("{0:F2} GB/s", bytesPerSec / (1024.0 * 1024.0 * 1024.0));
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return string.Format("{0} B", bytes);
            if (bytes < 1024 * 1024) return string.Format("{0:F1} KB", bytes / 1024.0);
            if (bytes < 1024 * 1024 * 1024) return string.Format("{0:F2} MB", bytes / (1024.0 * 1024.0));
            return string.Format("{0:F2} GB", bytes / (1024.0 * 1024.0 * 1024.0));
        }
    }
}
