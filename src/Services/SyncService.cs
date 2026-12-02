using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public class RemoteClientPolicy
    {
        public bool Online { get; set; }
        public bool AcceptData { get; set; }
        public bool AcceptTracking { get; set; }
        public bool AcceptScreenshots { get; set; }
        public int ScreenshotIntervalMinutes { get; set; }
        public int ScreenshotQuality { get; set; }

        public RemoteClientPolicy()
        {
            Online = false;
            AcceptData = true;
            AcceptTracking = true;
            AcceptScreenshots = true;
            ScreenshotIntervalMinutes = 5;
            ScreenshotQuality = 30;
        }
    }

    public class SyncService
    {
        public const int MinSyncIntervalSeconds = 3600; // 60 minutes
        public const int MaxSyncIntervalSeconds = 7200; // 120 minutes

        private readonly object _stateLock = new object();
        private readonly Dictionary<string, RemoteClientPolicy> _policiesByUrl =
            new Dictionary<string, RemoteClientPolicy>(StringComparer.OrdinalIgnoreCase);
        private bool _isSyncing = false;
        private int _isFetchingConfig = 0;
        private DateTime _lastSyncAttemptUtc = DateTime.MinValue;

        public string LastSyncStatus { get; private set; }
        public DateTime? LastSuccessSyncLocal { get; private set; }

        public bool AnyEndpointOnline { get; private set; }
        public bool EffectiveAcceptData { get; private set; }
        public bool EffectiveAcceptTracking { get; private set; }
        public bool EffectiveAcceptScreenshots { get; private set; }

        public static byte[] EncryptTransitBytes(byte[] plainBytes, string password)
        {
            if (plainBytes == null) return null;
            string pw = password ?? "";
            byte[] aesKey;
            byte[] hmacKey;
            using (SHA256 sha = SHA256.Create())
            {
                aesKey = sha.ComputeHash(Encoding.UTF8.GetBytes("SR_TRANSIT_AES_V1::" + pw));
                hmacKey = sha.ComputeHash(Encoding.UTF8.GetBytes("SR_TRANSIT_HMAC_V1::" + pw));
            }

            byte[] iv = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(iv);
            }

            byte[] cipherBytes;
            using (AesManaged aes = new AesManaged())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = iv;
                using (MemoryStream ms = new MemoryStream())
                using (CryptoStream cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(plainBytes, 0, plainBytes.Length);
                    cs.FlushFinalBlock();
                    cipherBytes = ms.ToArray();
                }
            }

            byte[] packetNoMac = new byte[4 + 16 + cipherBytes.Length];
            packetNoMac[0] = (byte)'S';
            packetNoMac[1] = (byte)'R';
            packetNoMac[2] = (byte)'T';
            packetNoMac[3] = (byte)'1';
            Buffer.BlockCopy(iv, 0, packetNoMac, 4, 16);
            Buffer.BlockCopy(cipherBytes, 0, packetNoMac, 20, cipherBytes.Length);

            byte[] mac;
            using (HMACSHA256 hmac = new HMACSHA256(hmacKey))
            {
                mac = hmac.ComputeHash(packetNoMac);
            }

            byte[] finalPacket = new byte[packetNoMac.Length + mac.Length];
            Buffer.BlockCopy(packetNoMac, 0, finalPacket, 0, packetNoMac.Length);
            Buffer.BlockCopy(mac, 0, finalPacket, packetNoMac.Length, mac.Length);
            return finalPacket;
        }

        public static byte[] DecryptTransitBytes(byte[] packet, string password)
        {
            if (packet == null || packet.Length < 4 + 16 + 16 + 32) return null;
            if (packet[0] != (byte)'S' || packet[1] != (byte)'R' || packet[2] != (byte)'T' || packet[3] != (byte)'1')
                return null;

            string pw = password ?? "";
            byte[] aesKey;
            byte[] hmacKey;
            using (SHA256 sha = SHA256.Create())
            {
                aesKey = sha.ComputeHash(Encoding.UTF8.GetBytes("SR_TRANSIT_AES_V1::" + pw));
                hmacKey = sha.ComputeHash(Encoding.UTF8.GetBytes("SR_TRANSIT_HMAC_V1::" + pw));
            }

            int payloadLen = packet.Length - 32;
            byte[] expectedMac;
            using (HMACSHA256 hmac = new HMACSHA256(hmacKey))
            {
                expectedMac = hmac.ComputeHash(packet, 0, payloadLen);
            }
            int diff = 0;
            for (int i = 0; i < 32; i++)
            {
                diff |= (packet[payloadLen + i] ^ expectedMac[i]);
            }
            if (diff != 0) return null;

            byte[] iv = new byte[16];
            Buffer.BlockCopy(packet, 4, iv, 0, 16);
            int cipherLen = payloadLen - 20;

            using (AesManaged aes = new AesManaged())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = iv;
                using (MemoryStream ms = new MemoryStream())
                using (CryptoStream cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(packet, 20, cipherLen);
                    cs.FlushFinalBlock();
                    return ms.ToArray();
                }
            }
        }

        public static TimeSpan GetRandomSyncInterval(Random rng)
        {
            if (rng == null) rng = new Random();
            int seconds = MinSyncIntervalSeconds + rng.Next(0, MaxSyncIntervalSeconds - MinSyncIntervalSeconds + 1);
            return TimeSpan.FromSeconds(seconds);
        }

        static SyncService()
        {
            try
            {
                // Prefer TLS 1.2 + TLS 1.3 (0x3000) when supported by Windows/.NET 4.7.2+
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch
            {
                try
                {
                    ServicePointManager.SecurityProtocol =
                        SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
                }
                catch { }
            }
            try
            {
                ServicePointManager.Expect100Continue = false;
                if (ServicePointManager.DefaultConnectionLimit < 8)
                    ServicePointManager.DefaultConnectionLimit = 8;
            }
            catch { }
        }

        private static HttpWebRequest CreateRequest(string url, string method, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "SystemRecorder/2.0";
            return req;
        }

        public SyncService()
        {
            LastSyncStatus = "Waiting for initial sync";
            EffectiveAcceptData = true;
            EffectiveAcceptTracking = true;
            EffectiveAcceptScreenshots = true;
        }

        public void RecordUrlPolicy(string baseUrl, RemoteClientPolicy pol)
        {
            if (string.IsNullOrEmpty(baseUrl) || pol == null) return;
            lock (_stateLock)
            {
                _policiesByUrl[baseUrl.TrimEnd('/')] = pol;
                RecomputeAggregatePolicyLocked();
            }
        }

        public void PrunePoliciesToUrls(List<string> activeUrls)
        {
            lock (_stateLock)
            {
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (activeUrls != null)
                {
                    for (int i = 0; i < activeUrls.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(activeUrls[i]))
                            keep.Add(activeUrls[i].TrimEnd('/'));
                    }
                }
                var toRemove = new List<string>();
                foreach (string k in _policiesByUrl.Keys)
                {
                    if (!keep.Contains(k)) toRemove.Add(k);
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _policiesByUrl.Remove(toRemove[i]);
                }
                RecomputeAggregatePolicyLocked();
            }
        }

        public void RecordUrlOffline(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return;
            lock (_stateLock)
            {
                RemoteClientPolicy existing;
                if (_policiesByUrl.TryGetValue(baseUrl.TrimEnd('/'), out existing))
                {
                    existing.Online = false;
                }
                else
                {
                    _policiesByUrl[baseUrl.TrimEnd('/')] = new RemoteClientPolicy { Online = false };
                }
                RecomputeAggregatePolicyLocked();
            }
        }

        private void RecomputeAggregatePolicyLocked()
        {
            bool anyOnline = false;
            bool anyData = false;
            bool anyTrack = false;
            bool anyShots = false;
            foreach (RemoteClientPolicy p in _policiesByUrl.Values)
            {
                if (p.Online) anyOnline = true;
                if (p.AcceptData) anyData = true;
                if (p.AcceptData && p.AcceptTracking) anyTrack = true;
                if (p.AcceptData && p.AcceptScreenshots) anyShots = true;
            }
            if (_policiesByUrl.Count == 0)
            {
                anyData = true;
                anyTrack = true;
                anyShots = true;
            }
            AnyEndpointOnline = anyOnline;
            EffectiveAcceptData = anyData;
            EffectiveAcceptTracking = anyTrack;
            EffectiveAcceptScreenshots = anyShots;
        }

        public bool IsTrackingAllowedForUrl(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return true;
            lock (_stateLock)
            {
                RemoteClientPolicy p;
                if (_policiesByUrl.TryGetValue(baseUrl.TrimEnd('/'), out p))
                {
                    return p.AcceptData && p.AcceptTracking;
                }
                return true;
            }
        }

        public bool IsScreenshotsAllowedForUrl(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return true;
            lock (_stateLock)
            {
                RemoteClientPolicy p;
                if (_policiesByUrl.TryGetValue(baseUrl.TrimEnd('/'), out p))
                {
                    return p.AcceptData && p.AcceptScreenshots;
                }
                return true;
            }
        }

        public RemoteClientPolicy GetCombinedSnapshotPolicy()
        {
            lock (_stateLock)
            {
                var snap = new RemoteClientPolicy
                {
                    Online = AnyEndpointOnline,
                    AcceptData = EffectiveAcceptData,
                    AcceptTracking = EffectiveAcceptTracking,
                    AcceptScreenshots = EffectiveAcceptScreenshots,
                    ScreenshotIntervalMinutes = 0,
                    ScreenshotQuality = 0
                };
                foreach (RemoteClientPolicy p in _policiesByUrl.Values)
                {
                    if (p.ScreenshotIntervalMinutes > 0) snap.ScreenshotIntervalMinutes = p.ScreenshotIntervalMinutes;
                    if (p.ScreenshotQuality > 0) snap.ScreenshotQuality = p.ScreenshotQuality;
                }
                return snap;
            }
        }

        /// <summary>
        /// Normalizes a user-supplied server URL into a valid http(s) base URL.
        /// </summary>
        public static string NormalizeBaseUrl(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();

            // Strip any accidental /api/sync or /adminnn suffix if pasted by user
            if (s.EndsWith("/api/sync", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(0, s.Length - "/api/sync".Length);
            if (s.EndsWith("/adminnn", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(0, s.Length - "/adminnn".Length);

            s = s.TrimEnd('/');

            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                bool looksLocal =
                    s.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                    s.StartsWith("127.", StringComparison.OrdinalIgnoreCase) ||
                    s.StartsWith("192.168.", StringComparison.OrdinalIgnoreCase) ||
                    s.StartsWith("10.", StringComparison.OrdinalIgnoreCase) ||
                    s.Contains(":");
                s = (looksLocal ? "http://" : "https://") + s;
            }

            Uri parsed;
            if (Uri.TryCreate(s, UriKind.Absolute, out parsed) &&
                (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
            {
                return s.TrimEnd('/');
            }
            return null;
        }

        /// <summary>
        /// Uses the custom server URL when enabled and configured; otherwise defaults to systemrecorder.nolymbs.com.
        /// </summary>
        public static List<string> ResolveTargetUrls(ServerSyncConfig cfg)
        {
            var urls = new List<string>();

            if (cfg != null && cfg.SyncEnabled && !string.IsNullOrWhiteSpace(cfg.CustomServerUrl))
            {
                string custom = NormalizeBaseUrl(cfg.CustomServerUrl);
                if (!string.IsNullOrEmpty(custom))
                {
                    urls.Add(custom);
                    return urls;
                }
            }

            urls.Add(ServerSyncConfig.DefaultSyncUrl);
            return urls;
        }

        /// <summary>
        /// Builds an immutable JSON payload snapshot on the caller (UI) thread so background HTTP threads never touch mutating dictionaries.
        /// </summary>
        public static string BuildPayloadJson(
            StatsData stats,
            string activeProgram,
            double cpuPercent,
            double ramPercent,
            double uploadSpeedBps,
            double downloadSpeedBps)
        {
            if (stats == null) return null;

            if (stats.UserProfile == null) stats.UserProfile = new UserProfileConfig();
            stats.UserProfile.EnsureDefaults();

            var sysInfo = SystemInfoService.Collect(stats.UserProfile.WindowsUsername);

            var payload = new Dictionary<string, object>
            {
                { "deviceId", stats.UserProfile.DeviceId },
                { "userProfile", stats.UserProfile },
                { "systemInfo", sysInfo },
                { "liveMetrics", new Dictionary<string, object>
                    {
                        { "activeProgram", activeProgram ?? "Desktop / Idle" },
                        { "cpuPercent", cpuPercent },
                        { "ramPercent", ramPercent },
                        { "uploadSpeedBps", uploadSpeedBps },
                        { "downloadSpeedBps", downloadSpeedBps }
                    }
                },
                { "stats", stats },
                { "syncedAtUtc", DateTime.UtcNow.ToString("o") }
            };

            var serializer = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
            return serializer.Serialize(payload);
        }

        public void TriggerBackgroundSync(
            string payloadJson,
            List<string> targetUrls,
            Action<bool, string> onCompleted = null,
            Action<int, int> onRemoteConfig = null)
        {
            TriggerBackgroundSync(null, null, null, null, payloadJson, targetUrls, ServerSyncConfig.DefaultTransitPassword, onCompleted, delegate(RemoteClientPolicy pol)
            {
                if (onRemoteConfig != null && pol != null && (pol.ScreenshotIntervalMinutes > 0 || pol.ScreenshotQuality > 0))
                {
                    onRemoteConfig(pol.ScreenshotIntervalMinutes, pol.ScreenshotQuality);
                }
            });
        }

        public void TriggerBackgroundSync(
            string deviceId,
            string installUser,
            string winUser,
            string machineName,
            string payloadJson,
            List<string> targetUrls,
            string transitPassword,
            Action<bool, string> onCompleted = null,
            Action<RemoteClientPolicy> onPolicyUpdated = null)
        {
            if (string.IsNullOrEmpty(payloadJson) || targetUrls == null || targetUrls.Count == 0) return;

            lock (_stateLock)
            {
                if (_isSyncing) return;
                _isSyncing = true;
                _lastSyncAttemptUtc = DateTime.UtcNow;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                int okCount = 0;
                int pausedCount = 0;
                var errors = new List<string>();

                try
                {
                    byte[] utf8Bytes = Encoding.UTF8.GetBytes(payloadJson);
                    byte[] encryptedBytes = EncryptTransitBytes(utf8Bytes, transitPassword);

                    foreach (string baseUrl in targetUrls)
                    {
                        bool allowedToSendTracking = IsTrackingAllowedForUrl(baseUrl);
                        if (!allowedToSendTracking && !string.IsNullOrEmpty(deviceId))
                        {
                            // Poll tiny config endpoint first when previously paused so we don't send heavy stats JSON
                            RemoteClientPolicy polled = FetchClientConfigSingle(baseUrl, deviceId, installUser, winUser, machineName);
                            if (polled != null)
                            {
                                RecordUrlPolicy(baseUrl, polled);
                                okCount++;
                                if (!polled.AcceptData || !polled.AcceptTracking)
                                {
                                    pausedCount++;
                                    continue;
                                }
                            }
                            else
                            {
                                RecordUrlOffline(baseUrl);
                                errors.Add(baseUrl + ": unreachable");
                                continue;
                            }
                        }

                        string endpoint = baseUrl.TrimEnd('/') + "/api/sync";
                        string err;
                        string respBody;
                        if (PostEncryptedJson(endpoint, encryptedBytes, out err, out respBody))
                        {
                            okCount++;
                            RemoteClientPolicy parsedPol;
                            if (TryExtractRemotePolicy(respBody, out parsedPol))
                            {
                                parsedPol.Online = true;
                                RecordUrlPolicy(baseUrl, parsedPol);
                                if (!parsedPol.AcceptData || !parsedPol.AcceptTracking) pausedCount++;
                            }
                            else
                            {
                                RecordUrlPolicy(baseUrl, new RemoteClientPolicy { Online = true });
                            }
                        }
                        else
                        {
                            RecordUrlOffline(baseUrl);
                            errors.Add(baseUrl + ": " + err);
                        }
                    }

                    bool anySuccess = okCount > 0;
                    if (anySuccess)
                    {
                        LastSuccessSyncLocal = DateTime.Now;
                        if (pausedCount == targetUrls.Count)
                            LastSyncStatus = string.Format("Connected · Paused by server ({0}/{1})", okCount, targetUrls.Count);
                        else if (okCount == targetUrls.Count)
                            LastSyncStatus = string.Format("Synced ({0}/{1}) at {2:HH:mm:ss}", okCount, targetUrls.Count, DateTime.Now);
                        else
                            LastSyncStatus = string.Format("Partial sync ({0}/{1}) at {2:HH:mm:ss}", okCount, targetUrls.Count, DateTime.Now);
                    }
                    else
                    {
                        LastSyncStatus = "Sync offline / unreachable (" + string.Join("; ", errors.ToArray()) + ")";
                    }

                    if (onPolicyUpdated != null)
                    {
                        onPolicyUpdated(GetCombinedSnapshotPolicy());
                    }

                    if (onCompleted != null)
                    {
                        onCompleted(anySuccess, LastSyncStatus);
                    }
                }
                catch (Exception ex)
                {
                    LastSyncStatus = "Sync error: " + ex.Message;
                    if (onPolicyUpdated != null) onPolicyUpdated(GetCombinedSnapshotPolicy());
                    if (onCompleted != null) onCompleted(false, LastSyncStatus);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _isSyncing = false;
                    }
                }
            });
        }

        public static RemoteClientPolicy FetchClientConfigSingle(
            string baseUrl,
            string deviceId,
            string installUser,
            string winUser,
            string machineName)
        {
            if (string.IsNullOrEmpty(baseUrl)) return null;
            try
            {
                StringBuilder qs = new StringBuilder();
                qs.Append(baseUrl.TrimEnd('/')).Append("/api/client-config");
                if (!string.IsNullOrEmpty(deviceId))
                {
                    qs.Append("?deviceId=").Append(Uri.EscapeDataString(deviceId));
                    if (!string.IsNullOrEmpty(installUser)) qs.Append("&installUsername=").Append(Uri.EscapeDataString(installUser));
                    if (!string.IsNullOrEmpty(winUser)) qs.Append("&winUser=").Append(Uri.EscapeDataString(winUser));
                    if (!string.IsNullOrEmpty(machineName)) qs.Append("&machineName=").Append(Uri.EscapeDataString(machineName));
                }

                var req = CreateRequest(qs.ToString(), "GET", 20000);

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string text = sr.ReadToEnd();
                    RemoteClientPolicy pol;
                    if (TryExtractRemotePolicy(text, out pol))
                    {
                        pol.Online = true;
                        return pol;
                    }
                }
            }
            catch { }
            return null;
        }

        public void FetchAllClientConfigsAsync(
            string deviceId,
            string installUser,
            string winUser,
            string machineName,
            List<string> targetUrls,
            Action<RemoteClientPolicy> onPolicyUpdated)
        {
            if (targetUrls == null || targetUrls.Count == 0) return;
            if (Interlocked.CompareExchange(ref _isFetchingConfig, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    for (int i = 0; i < targetUrls.Count; i++)
                    {
                        string u = targetUrls[i];
                        RemoteClientPolicy p = FetchClientConfigSingle(u, deviceId, installUser, winUser, machineName);
                        if (p != null)
                            RecordUrlPolicy(u, p);
                        else
                            RecordUrlOffline(u);
                    }

                    if (onPolicyUpdated != null)
                    {
                        onPolicyUpdated(GetCombinedSnapshotPolicy());
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _isFetchingConfig, 0);
                }
            });
        }

        public static void FetchClientConfigAsync(List<string> targetUrls, Action<int, int> onRemoteConfig)
        {
            if (targetUrls == null || targetUrls.Count == 0 || onRemoteConfig == null) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < targetUrls.Count; i++)
                {
                    RemoteClientPolicy p = FetchClientConfigSingle(targetUrls[i], null, null, null, null);
                    if (p != null && (p.ScreenshotIntervalMinutes > 0 || p.ScreenshotQuality > 0))
                    {
                        onRemoteConfig(p.ScreenshotIntervalMinutes, p.ScreenshotQuality);
                        return;
                    }
                }
            });
        }

        public static bool TryExtractRemotePolicy(string jsonBody, out RemoteClientPolicy policy)
        {
            policy = null;
            if (string.IsNullOrWhiteSpace(jsonBody)) return false;

            try
            {
                var serializer = new JavaScriptSerializer();
                var root = serializer.DeserializeObject(jsonBody) as Dictionary<string, object>;
                if (root == null) return false;

                Dictionary<string, object> cfg = null;
                object subObj;
                if (root.TryGetValue("config", out subObj) && subObj is Dictionary<string, object>)
                {
                    cfg = (Dictionary<string, object>)subObj;
                }
                else
                {
                    cfg = root;
                }

                RemoteClientPolicy p = new RemoteClientPolicy();
                bool found = false;
                object valObj;

                if (cfg.TryGetValue("acceptData", out valObj) && valObj != null)
                {
                    bool b;
                    if (bool.TryParse(valObj.ToString(), out b)) { p.AcceptData = b; found = true; }
                }
                if (cfg.TryGetValue("acceptTracking", out valObj) && valObj != null)
                {
                    bool b;
                    if (bool.TryParse(valObj.ToString(), out b)) { p.AcceptTracking = b; found = true; }
                }
                if (cfg.TryGetValue("acceptScreenshots", out valObj) && valObj != null)
                {
                    bool b;
                    if (bool.TryParse(valObj.ToString(), out b)) { p.AcceptScreenshots = b; found = true; }
                }
                if (cfg.TryGetValue("screenshotIntervalMinutes", out valObj) && valObj != null)
                {
                    int parsedInt;
                    if (int.TryParse(valObj.ToString(), out parsedInt) && parsedInt >= 1 && parsedInt <= 1440)
                    {
                        p.ScreenshotIntervalMinutes = parsedInt;
                        found = true;
                    }
                }
                if (cfg.TryGetValue("screenshotQuality", out valObj) && valObj != null)
                {
                    int parsedQual;
                    if (int.TryParse(valObj.ToString(), out parsedQual) && parsedQual >= 5 && parsedQual <= 100)
                    {
                        p.ScreenshotQuality = parsedQual;
                        found = true;
                    }
                }

                if (found)
                {
                    policy = p;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryExtractRemoteScreenshotConfig(string jsonBody, out int intervalMinutes, out int quality)
        {
            intervalMinutes = 0;
            quality = 0;
            RemoteClientPolicy p;
            if (TryExtractRemotePolicy(jsonBody, out p) && p != null)
            {
                intervalMinutes = p.ScreenshotIntervalMinutes;
                quality = p.ScreenshotQuality;
                return intervalMinutes > 0 || quality > 0;
            }
            return false;
        }

        public static void TestHealthAsync(string rawUrl, Action<bool, string> onResult)
        {
            string baseUrl = NormalizeBaseUrl(rawUrl);
            if (string.IsNullOrEmpty(baseUrl))
            {
                if (onResult != null) onResult(false, "Please enter a valid URL (e.g. https://my-server.com or http://localhost:8033).");
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var req = CreateRequest(baseUrl + "/", "GET", 15000);

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd().Trim();
                        bool healthy = resp.StatusCode == HttpStatusCode.OK &&
                                       text.IndexOf("healthy", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                       text.IndexOf("not healthy", StringComparison.OrdinalIgnoreCase) < 0;
                        if (onResult != null) onResult(healthy, string.Format("HTTP {0}: {1}", (int)resp.StatusCode, text));
                    }
                }
                catch (Exception ex)
                {
                    if (onResult != null) onResult(false, "Connection failed: " + ex.Message);
                }
            });
        }

        private static bool PostEncryptedJson(string endpointUrl, byte[] bodyBytes, out string error, out string responseBody)
        {
            error = null;
            responseBody = null;
            try
            {
                var req = CreateRequest(endpointUrl, "POST", 25000);
                req.ContentType = "application/octet-stream";
                req.Headers["X-SR-Encrypted"] = "1";
                req.ContentLength = bodyBytes.Length;

                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    using (var rs = resp.GetResponseStream())
                    {
                        if (rs != null)
                        {
                            using (var sr = new StreamReader(rs, Encoding.UTF8))
                            {
                                responseBody = sr.ReadToEnd();
                            }
                        }
                    }
                    return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse errResp = wex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    error = string.Format("HTTP {0}", (int)errResp.StatusCode);
                }
                else
                {
                    error = wex.Message;
                }
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
