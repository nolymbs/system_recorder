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
        public long ReadBytes;  // Internet download bytes
        public long WriteBytes; // Internet upload bytes

        public long DownloadBytes { get { return ReadBytes; } set { ReadBytes = value; } }
        public long UploadBytes { get { return WriteBytes; } set { WriteBytes = value; } }

        public ProcessNetUsage() { }

        public ProcessNetUsage(string name, long download, long upload)
        {
            ProcessName = name;
            ReadBytes = download;
            WriteBytes = upload;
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
        // Win32 IP Helper APIs for identifying active Internet connections (NO DISK I/O)
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable,
            ref int pdwSize,
            bool bOrder,
            int ulAf,
            int TableClass,
            uint Reserved = 0);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedUdpTable(
            IntPtr pUdpTable,
            ref int pdwSize,
            bool bOrder,
            int ulAf,
            int TableClass,
            uint Reserved = 0);

        private const int AF_INET = 2;
        private const int AF_INET6 = 23;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const int UDP_TABLE_OWNER_PID = 1;
        private const uint NO_ERROR = 0;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;

        private long _lastTotalRx = -1;
        private long _lastTotalTx = -1;
        private DateTime _lastCheckTime = DateTime.UtcNow;

        public double CurrentDownloadSpeed { get; private set; } // Bytes/sec
        public double CurrentUploadSpeed { get; private set; }   // Bytes/sec

        private readonly Dictionary<int, string> _pidNameCache = new Dictionary<int, string>();
        private DateTime _lastCacheCleanup = DateTime.UtcNow;

        public NetworkDelta UpdateNetworkStats()
        {
            long currentRx = 0;
            long currentTx = 0;

            try
            {
                NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                List<NetworkInterface> internetInterfaces = new List<NetworkInterface>();

                // First pass: Only genuine Internet-connected physical adapters with active Default Gateway
                foreach (NetworkInterface ni in interfaces)
                {
                    if (IsInternetInterface(ni, true))
                    {
                        internetInterfaces.Add(ni);
                    }
                }

                // Fallback: If no gateway found (e.g. some VPN or direct modem setups), allow any physical Up adapter
                if (internetInterfaces.Count == 0)
                {
                    foreach (NetworkInterface ni in interfaces)
                    {
                        if (IsInternetInterface(ni, false))
                        {
                            internetInterfaces.Add(ni);
                        }
                    }
                }

                foreach (NetworkInterface ni in internetInterfaces)
                {
                    try
                    {
                        IPInterfaceStatistics stats = ni.GetIPStatistics();
                        if (stats != null)
                        {
                            currentRx += stats.BytesReceived;
                            currentTx += stats.BytesSent;
                        }
                    }
                    catch
                    {
                        try
                        {
                            IPv4InterfaceStatistics stats4 = ni.GetIPv4Statistics();
                            if (stats4 != null)
                            {
                                currentRx += stats4.BytesReceived;
                                currentTx += stats4.BytesSent;
                            }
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
                // Momentary interface drop / reconnect guard: keep baseline intact and report 0
                if (currentRx == 0 && currentTx == 0 && _lastTotalRx > 0)
                {
                    CurrentDownloadSpeed = 0;
                    CurrentUploadSpeed = 0;
                    return new NetworkDelta(0, 0);
                }

                if (currentRx >= _lastTotalRx) deltaRx = currentRx - _lastTotalRx;
                if (currentTx >= _lastTotalTx) deltaTx = currentTx - _lastTotalTx;

                CurrentDownloadSpeed = deltaRx / seconds;
                CurrentUploadSpeed = deltaTx / seconds;
            }
            else
            {
                CurrentDownloadSpeed = 0;
                CurrentUploadSpeed = 0;
            }

            _lastTotalRx = currentRx;
            _lastTotalTx = currentTx;
            _lastCheckTime = now;

            return new NetworkDelta(deltaRx, deltaTx);
        }

        private static bool IsInternetInterface(NetworkInterface ni, bool requireGateway)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) return false;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return false;

            string desc = (ni.Description ?? "").ToLowerInvariant();
            string name = (ni.Name ?? "").ToLowerInvariant();

            // Filter virtual / VM / container / local loopback adapters
            if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                desc.Contains("wsl") || desc.Contains("tap") || desc.Contains("npcap") ||
                desc.Contains("bluetooth") || desc.Contains("pseudo") || desc.Contains("docker") ||
                desc.Contains("loopback") || desc.Contains("pnp") || desc.Contains("tailscale") ||
                desc.Contains("zerotier") ||
                name.Contains("vethernet") || name.Contains("wsl") || name.Contains("bluetooth") ||
                name.Contains("vmnet") || name.Contains("virtual") || name.Contains("loopback") ||
                name.Contains("tailscale") || name.Contains("zerotier"))
            {
                return false;
            }

            if (!requireGateway)
            {
                return ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            }

            try
            {
                IPInterfaceProperties ipProps = ni.GetIPProperties();
                if (ipProps == null || ipProps.GatewayAddresses == null) return false;

                foreach (GatewayIPAddressInformation gw in ipProps.GatewayAddresses)
                {
                    if (gw.Address != null)
                    {
                        string gwStr = gw.Address.ToString();
                        if (!string.IsNullOrEmpty(gwStr) && !gwStr.Equals("0.0.0.0") && !gwStr.Equals("::"))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Attributes actual Internet network traffic (deltaRx, deltaTx) exclusively to active
        /// Internet-communicating applications based on open TCP/UDP sockets.
        /// COMPLETELY EXCLUDES DISK I/O.
        /// </summary>
        public Dictionary<string, ProcessNetUsage> SampleProcessInternetUsage(long deltaRx, long deltaTx, string activeProcessName)
        {
            Dictionary<string, ProcessNetUsage> result = new Dictionary<string, ProcessNetUsage>();
            if (deltaRx <= 0 && deltaTx <= 0) return result;

            // Periodic cleanup of PID cache
            if ((DateTime.UtcNow - _lastCacheCleanup).TotalMinutes > 5)
            {
                _pidNameCache.Clear();
                _lastCacheCleanup = DateTime.UtcNow;
            }

            Dictionary<string, double> appScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            try
            {
                List<int> activePids = GetActiveInternetPids();
                foreach (int pid in activePids)
                {
                    string appName = ResolveProcessName(pid);
                    if (string.IsNullOrEmpty(appName)) continue;

                    if (!appScores.ContainsKey(appName)) appScores[appName] = 0;
                    appScores[appName] += 1.0;
                }
            }
            catch { }

            // If an active foreground process is present and is communicating, give it weight boost
            if (!string.IsNullOrEmpty(activeProcessName))
            {
                string normActive = NormalizeProcessName(activeProcessName);
                if (appScores.ContainsKey(normActive))
                {
                    appScores[normActive] *= 3.0; // Active foreground app bonus
                }
            }

            // Fallback: If no user socket is captured in this slice, attribute to System & Network Services
            if (appScores.Count == 0)
            {
                if (!string.IsNullOrEmpty(activeProcessName) && IsCommonInternetApp(activeProcessName))
                {
                    appScores[NormalizeProcessName(activeProcessName)] = 1.0;
                }
                else
                {
                    appScores["System & Network Services"] = 1.0;
                }
            }

            double totalScore = 0;
            foreach (double score in appScores.Values) totalScore += score;
            if (totalScore <= 0) totalScore = 1.0;

            long dlRemaining = deltaRx;
            long ulRemaining = deltaTx;
            List<string> appList = new List<string>(appScores.Keys);

            for (int i = 0; i < appList.Count; i++)
            {
                string app = appList[i];
                double fraction = appScores[app] / totalScore;

                long appDl = (i == appList.Count - 1) ? dlRemaining : (long)Math.Round(deltaRx * fraction);
                long appUl = (i == appList.Count - 1) ? ulRemaining : (long)Math.Round(deltaTx * fraction);

                if (appDl < 0) appDl = 0;
                if (appUl < 0) appUl = 0;

                dlRemaining -= appDl;
                ulRemaining -= appUl;

                if (appDl > 0 || appUl > 0)
                {
                    result[app] = new ProcessNetUsage(app, appDl, appUl);
                }
            }

            return result;
        }

        // Backward-compatible overload
        public Dictionary<string, ProcessNetUsage> SampleProcessIoDeltas()
        {
            return new Dictionary<string, ProcessNetUsage>();
        }

        private List<int> GetActiveInternetPids()
        {
            List<int> pids = new List<int>();

            try
            {
                // 1. IPv4 TCP Table
                GetTcp4InternetPids(pids);

                // 2. IPv6 TCP Table (if needed)
                if (pids.Count < 25)
                {
                    GetTcp6InternetPids(pids);
                }

                // 3. IPv4 UDP Table (if needed)
                if (pids.Count < 25)
                {
                    GetUdp4InternetPids(pids);
                }
            }
            catch { }

            return pids;
        }

        private void GetTcp4InternetPids(List<int> pids)
        {
            int bufferSize = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (bufferSize <= 0) return;

            IntPtr pTable = Marshal.AllocHGlobal(bufferSize);
            try
            {
                uint ret = GetExtendedTcpTable(pTable, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (ret == NO_ERROR)
                {
                    int numEntries = Marshal.ReadInt32(pTable);
                    IntPtr rowPtr = (IntPtr)((long)pTable + 4);
                    int rowSize = 24; // 4 + 4 + 4 + 4 + 4 + 4 bytes

                    for (int i = 0; i < numEntries; i++)
                    {
                        IntPtr curRow = (IntPtr)((long)rowPtr + (i * rowSize));
                        uint state = (uint)Marshal.ReadInt32(curRow, 0);
                        uint remoteAddr = (uint)Marshal.ReadInt32(curRow, 12);
                        int owningPid = Marshal.ReadInt32(curRow, 20);

                        // Check if remoteAddr is external (not 0.0.0.0, not loopback 127.x.x.x, not link-local 169.254.x.x)
                        if (remoteAddr != 0)
                        {
                            byte firstOctet = (byte)(remoteAddr & 0xFF);
                            byte secondOctet = (byte)((remoteAddr >> 8) & 0xFF);

                            if (firstOctet != 127 && !(firstOctet == 169 && secondOctet == 254) && firstOctet != 0)
                            {
                                // State 3=SynSent, 4=SynRcvd, 5=Established, 6=FinWait1, 7=FinWait2, 8=CloseWait
                                if (state >= 3 && state <= 8)
                                {
                                    if (owningPid > 0 && !pids.Contains(owningPid))
                                    {
                                        pids.Add(owningPid);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(pTable);
            }
        }

        private void GetTcp6InternetPids(List<int> pids)
        {
            int bufferSize = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
            if (bufferSize <= 0) return;

            IntPtr pTable = Marshal.AllocHGlobal(bufferSize);
            try
            {
                uint ret = GetExtendedTcpTable(pTable, ref bufferSize, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
                if (ret == NO_ERROR)
                {
                    int numEntries = Marshal.ReadInt32(pTable);
                    IntPtr rowPtr = (IntPtr)((long)pTable + 4);
                    int rowSize = 56; // 16+4+4 + 16+4+4 + 4 + 4 bytes

                    byte[] remoteBytes = new byte[16];

                    for (int i = 0; i < numEntries; i++)
                    {
                        IntPtr curRow = (IntPtr)((long)rowPtr + (i * rowSize));
                        Marshal.Copy((IntPtr)((long)curRow + 24), remoteBytes, 0, 16);
                        uint state = (uint)Marshal.ReadInt32(curRow, 48);
                        int owningPid = Marshal.ReadInt32(curRow, 52);

                        // Check if remoteAddr is non-zero and not loopback ::1
                        bool isZero = true;
                        for (int b = 0; b < 16; b++)
                        {
                            if (remoteBytes[b] != 0) { isZero = false; break; }
                        }

                        if (!isZero)
                        {
                            bool isLoopback = true;
                            for (int b = 0; b < 15; b++)
                            {
                                if (remoteBytes[b] != 0) { isLoopback = false; break; }
                            }
                            if (remoteBytes[15] != 1) isLoopback = false;

                            if (!isLoopback && state >= 3 && state <= 8)
                            {
                                if (owningPid > 0 && !pids.Contains(owningPid))
                                {
                                    pids.Add(owningPid);
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(pTable);
            }
        }

        private void GetUdp4InternetPids(List<int> pids)
        {
            int bufferSize = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
            if (bufferSize <= 0) return;

            IntPtr pTable = Marshal.AllocHGlobal(bufferSize);
            try
            {
                uint ret = GetExtendedUdpTable(pTable, ref bufferSize, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
                if (ret == NO_ERROR)
                {
                    int numEntries = Marshal.ReadInt32(pTable);
                    IntPtr rowPtr = (IntPtr)((long)pTable + 4);
                    int rowSize = 12; // 4 + 4 + 4 bytes

                    for (int i = 0; i < numEntries; i++)
                    {
                        IntPtr curRow = (IntPtr)((long)rowPtr + (i * rowSize));
                        int owningPid = Marshal.ReadInt32(curRow, 8);
                        if (owningPid > 4 && !pids.Contains(owningPid))
                        {
                            pids.Add(owningPid);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(pTable);
            }
        }

        private string ResolveProcessName(int pid)
        {
            if (pid <= 4) return "System & Network Services";

            lock (_pidNameCache)
            {
                if (_pidNameCache.ContainsKey(pid))
                {
                    string cached = _pidNameCache[pid];
                    return string.IsNullOrEmpty(cached) ? null : cached;
                }
            }

            string name = null;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    name = p.ProcessName;
                }
            }
            catch
            {
                // Cache dead/inaccessible PIDs as empty string to prevent repeated slow lookups
                lock (_pidNameCache)
                {
                    _pidNameCache[pid] = string.Empty;
                }
                return null;
            }

            if (string.IsNullOrEmpty(name)) return null;

            string friendly = NormalizeProcessName(name);
            lock (_pidNameCache)
            {
                _pidNameCache[pid] = friendly;
            }
            return friendly;
        }

        private static string NormalizeProcessName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "System";

            string s = raw.Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(0, s.Length - 4);

            if (s.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return "Google Chrome";
            if (s.Equals("msedge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
            if (s.Equals("firefox", StringComparison.OrdinalIgnoreCase)) return "Mozilla Firefox";
            if (s.Equals("opera", StringComparison.OrdinalIgnoreCase) || s.Equals("opera_gx", StringComparison.OrdinalIgnoreCase)) return "Opera Browser";
            if (s.Equals("brave", StringComparison.OrdinalIgnoreCase)) return "Brave Browser";
            if (s.Equals("steam", StringComparison.OrdinalIgnoreCase) || s.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase)) return "Steam";
            if (s.Equals("discord", StringComparison.OrdinalIgnoreCase)) return "Discord";
            if (s.Equals("spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
            if (s.Equals("telegram", StringComparison.OrdinalIgnoreCase)) return "Telegram";
            if (s.Equals("slack", StringComparison.OrdinalIgnoreCase)) return "Slack";
            if (s.Equals("teams", StringComparison.OrdinalIgnoreCase)) return "Microsoft Teams";
            if (s.Equals("zoom", StringComparison.OrdinalIgnoreCase)) return "Zoom";
            if (s.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)) return "qBittorrent";
            if (s.Equals("utorrent", StringComparison.OrdinalIgnoreCase)) return "uTorrent";
            if (s.Equals("epicgameslauncher", StringComparison.OrdinalIgnoreCase)) return "Epic Games";
            if (s.Equals("battle.net", StringComparison.OrdinalIgnoreCase) || s.Equals("agent", StringComparison.OrdinalIgnoreCase)) return "Battle.net";
            if (s.Equals("code", StringComparison.OrdinalIgnoreCase)) return "Visual Studio Code";
            if (s.Equals("devenv", StringComparison.OrdinalIgnoreCase)) return "Visual Studio";
            if (s.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return "File Explorer";
            if (s.Equals("svchost", StringComparison.OrdinalIgnoreCase)) return "Windows Network Services";
            if (s.Equals("system", StringComparison.OrdinalIgnoreCase)) return "System & Network Services";
            if (s.Equals("onedrive", StringComparison.OrdinalIgnoreCase)) return "Microsoft OneDrive";
            if (s.Equals("dropbox", StringComparison.OrdinalIgnoreCase)) return "Dropbox";

            return s;
        }

        private static bool IsCommonInternetApp(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string s = name.ToLowerInvariant();
            return s.Contains("chrome") || s.Contains("edge") || s.Contains("firefox") ||
                   s.Contains("browser") || s.Contains("steam") || s.Contains("discord") ||
                   s.Contains("spotify") || s.Contains("torrent") || s.Contains("download") ||
                   s.Contains("teams") || s.Contains("slack") || s.Contains("zoom");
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
