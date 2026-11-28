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

        private readonly object _statsLock = new object();
        private readonly Dictionary<string, long> _lastRxByNic = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _lastTxByNic = new Dictionary<string, long>();
        private long _lastSampleTimestamp = 0;

        // Cache active internet interface IDs briefly (5s) so 1s speed polling reads fast counters
        private readonly HashSet<string> _cachedInternetNicIds = new HashSet<string>();
        private long _lastNicDiscoveryTimestamp = 0;

        public double CurrentDownloadSpeed { get; private set; } // Bytes/sec
        public double CurrentUploadSpeed { get; private set; }   // Bytes/sec

        private readonly Dictionary<int, string> _pidNameCache = new Dictionary<int, string>();
        private DateTime _lastCacheCleanup = DateTime.UtcNow;

        public NetworkMonitorService()
        {
            try
            {
                NetworkChange.NetworkAvailabilityChanged += delegate { InvalidateNicCache(); };
                NetworkChange.NetworkAddressChanged += delegate { InvalidateNicCache(); };
            }
            catch { }
        }

        public void InvalidateNicCache()
        {
            lock (_statsLock)
            {
                _lastNicDiscoveryTimestamp = 0;
                _cachedInternetNicIds.Clear();
            }
        }

        public NetworkDelta UpdateNetworkStats()
        {
            lock (_statsLock)
            {
                long totalDeltaRx = 0;
                long totalDeltaTx = 0;
                bool anyTrackedBefore = false;

                try
                {
                    NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                    long nowTs = Stopwatch.GetTimestamp();
                    bool needDiscovery = _cachedInternetNicIds.Count == 0 ||
                                         _lastNicDiscoveryTimestamp == 0 ||
                                         ((double)(nowTs - _lastNicDiscoveryTimestamp) / Stopwatch.Frequency) >= 5.0;

                    if (needDiscovery)
                    {
                        _cachedInternetNicIds.Clear();

                        // Pass 1: Genuine Internet adapters with active Default Gateway
                        foreach (NetworkInterface ni in interfaces)
                        {
                            if (IsInternetInterface(ni, true))
                            {
                                _cachedInternetNicIds.Add(ni.Id);
                            }
                        }

                        // Pass 2: Any physical/tether/PPP/WWAN adapter that is Up (e.g. VPN/dongle without gateway entry)
                        if (_cachedInternetNicIds.Count == 0)
                        {
                            foreach (NetworkInterface ni in interfaces)
                            {
                                if (IsInternetInterface(ni, false))
                                {
                                    _cachedInternetNicIds.Add(ni.Id);
                                }
                            }
                        }

                        // Pass 3: Fallback for custom VPN tunnels (e.g. WireGuard/WARP) carrying traffic when physical adapter has no gateway
                        if (_cachedInternetNicIds.Count == 0)
                        {
                            foreach (NetworkInterface ni in interfaces)
                            {
                                if (IsFallbackActiveAdapter(ni))
                                {
                                    _cachedInternetNicIds.Add(ni.Id);
                                }
                            }
                        }

                        _lastNicDiscoveryTimestamp = nowTs;
                    }

                    foreach (NetworkInterface ni in interfaces)
                    {
                        if (!_cachedInternetNicIds.Contains(ni.Id)) continue;
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;

                        long rx = 0;
                        long tx = 0;
                        bool gotStats = false;
                        try
                        {
                            IPInterfaceStatistics stats = ni.GetIPStatistics();
                            if (stats != null)
                            {
                                rx = stats.BytesReceived;
                                tx = stats.BytesSent;
                                gotStats = true;
                            }
                        }
                        catch
                        {
                            try
                            {
                                IPv4InterfaceStatistics stats4 = ni.GetIPv4Statistics();
                                if (stats4 != null)
                                {
                                    rx = stats4.BytesReceived;
                                    tx = stats4.BytesSent;
                                    gotStats = true;
                                }
                            }
                            catch { }
                        }

                        if (!gotStats) continue;

                        long prevRx;
                        long prevTx;
                        if (_lastRxByNic.TryGetValue(ni.Id, out prevRx) && _lastTxByNic.TryGetValue(ni.Id, out prevTx))
                        {
                            anyTrackedBefore = true;
                            if (rx >= prevRx) totalDeltaRx += (rx - prevRx);
                            if (tx >= prevTx) totalDeltaTx += (tx - prevTx);
                        }

                        _lastRxByNic[ni.Id] = rx;
                        _lastTxByNic[ni.Id] = tx;
                    }
                }
                catch { }

                long currentTimestamp = Stopwatch.GetTimestamp();
                double seconds = (_lastSampleTimestamp > 0)
                    ? (double)(currentTimestamp - _lastSampleTimestamp) / Stopwatch.Frequency
                    : 1.0;
                if (seconds <= 0.05) seconds = 0.05;
                _lastSampleTimestamp = currentTimestamp;

                if (anyTrackedBefore)
                {
                    CurrentDownloadSpeed = totalDeltaRx / seconds;
                    CurrentUploadSpeed = totalDeltaTx / seconds;
                }
                else
                {
                    CurrentDownloadSpeed = 0;
                    CurrentUploadSpeed = 0;
                }

                return new NetworkDelta(anyTrackedBefore ? totalDeltaRx : 0, anyTrackedBefore ? totalDeltaTx : 0);
            }
        }

        private static bool IsVirtualOrFilteredAdapter(NetworkInterface ni)
        {
            string desc = (ni.Description ?? "").ToLowerInvariant();
            string name = (ni.Name ?? "").ToLowerInvariant();

            return desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                   desc.Contains("wsl") || desc.Contains("npcap") ||
                   desc.Contains("bluetooth") || desc.Contains("pseudo") || desc.Contains("docker") ||
                   desc.Contains("loopback") || desc.Contains("pnp") || desc.Contains("tailscale") ||
                   desc.Contains("zerotier") ||
                   name.Contains("vethernet") || name.Contains("wsl") || name.Contains("bluetooth") ||
                   name.Contains("vmnet") || name.Contains("virtual") || name.Contains("loopback") ||
                   name.Contains("tailscale") || name.Contains("zerotier");
        }

        private static bool IsInternetInterface(NetworkInterface ni, bool requireGateway)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) return false;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return false;

            if (IsVirtualOrFilteredAdapter(ni)) return false;

            if (!requireGateway)
            {
                return ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Ppp ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Wwanpp ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Wwanpp2 ||
                       ni.NetworkInterfaceType == NetworkInterfaceType.Unknown;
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

        private static bool IsFallbackActiveAdapter(NetworkInterface ni)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) return false;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) return false;
            if (IsVirtualOrFilteredAdapter(ni)) return false;

            try
            {
                IPInterfaceStatistics stats = ni.GetIPStatistics();
                return stats != null && (stats.BytesReceived > 0 || stats.BytesSent > 0);
            }
            catch
            {
                return false;
            }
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
