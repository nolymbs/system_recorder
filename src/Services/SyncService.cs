using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public class SyncService
    {
        public const int MinSyncIntervalSeconds = 3600; // 60 minutes
        public const int MaxSyncIntervalSeconds = 7200; // 120 minutes

        private readonly object _stateLock = new object();
        private bool _isSyncing = false;
        private DateTime _lastSyncAttemptUtc = DateTime.MinValue;

        public string LastSyncStatus { get; private set; }
        public DateTime? LastSuccessSyncLocal { get; private set; }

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
                // Ensure modern TLS 1.2+ support on .NET Framework 4.x
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            }
            catch { }
        }

        public SyncService()
        {
            LastSyncStatus = "Waiting for initial sync";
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
        /// Always includes the default server systemrecorder.nolymbs.com, plus optional custom backend URL (2 URLs total when configured).
        /// </summary>
        public static List<string> ResolveTargetUrls(ServerSyncConfig cfg)
        {
            var urls = new List<string>();
            urls.Add(ServerSyncConfig.DefaultSyncUrl);

            if (cfg != null && cfg.SyncEnabled && !string.IsNullOrWhiteSpace(cfg.CustomServerUrl))
            {
                string custom = NormalizeBaseUrl(cfg.CustomServerUrl);
                if (!string.IsNullOrEmpty(custom) &&
                    !string.Equals(custom, ServerSyncConfig.DefaultSyncUrl, StringComparison.OrdinalIgnoreCase))
                {
                    urls.Add(custom);
                }
            }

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

        public void TriggerBackgroundSync(string payloadJson, List<string> targetUrls, Action<bool, string> onCompleted = null, Action<int, int> onRemoteConfig = null)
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
                var errors = new List<string>();
                int remoteInterval = 0;
                int remoteQuality = 0;

                try
                {
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(payloadJson);

                    foreach (string baseUrl in targetUrls)
                    {
                        string endpoint = baseUrl.TrimEnd('/') + "/api/sync";
                        string err;
                        string respBody;
                        if (PostJson(endpoint, bodyBytes, out err, out respBody))
                        {
                            okCount++;
                            int rInt, rQual;
                            if (TryExtractRemoteScreenshotConfig(respBody, out rInt, out rQual))
                            {
                                remoteInterval = rInt;
                                remoteQuality = rQual;
                            }
                        }
                        else
                        {
                            errors.Add(baseUrl + ": " + err);
                        }
                    }

                    bool anySuccess = okCount > 0;
                    if (anySuccess)
                    {
                        LastSuccessSyncLocal = DateTime.Now;
                        if (okCount == targetUrls.Count)
                            LastSyncStatus = string.Format("Synced ({0}/{1}) at {2:HH:mm:ss}", okCount, targetUrls.Count, DateTime.Now);
                        else
                            LastSyncStatus = string.Format("Partial sync ({0}/{1}) at {2:HH:mm:ss}", okCount, targetUrls.Count, DateTime.Now);

                        if (onRemoteConfig != null && (remoteInterval > 0 || remoteQuality > 0))
                        {
                            onRemoteConfig(remoteInterval, remoteQuality);
                        }
                    }
                    else
                    {
                        LastSyncStatus = "Sync offline / unreachable (" + string.Join("; ", errors.ToArray()) + ")";
                    }

                    if (onCompleted != null)
                    {
                        onCompleted(anySuccess, LastSyncStatus);
                    }
                }
                catch (Exception ex)
                {
                    LastSyncStatus = "Sync error: " + ex.Message;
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

        public static void FetchClientConfigAsync(List<string> targetUrls, Action<int, int> onRemoteConfig)
        {
            if (targetUrls == null || targetUrls.Count == 0 || onRemoteConfig == null) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < targetUrls.Count; i++)
                {
                    try
                    {
                        string baseUrl = targetUrls[i];
                        if (string.IsNullOrEmpty(baseUrl)) continue;
                        var req = (HttpWebRequest)WebRequest.Create(baseUrl.TrimEnd('/') + "/api/client-config");
                        req.Method = "GET";
                        req.Timeout = 6000;
                        req.ReadWriteTimeout = 6000;
                        req.UserAgent = "SystemRecorder/2.0";

                        using (var resp = (HttpWebResponse)req.GetResponse())
                        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            string text = sr.ReadToEnd();
                            int rInt, rQual;
                            if (TryExtractRemoteScreenshotConfig(text, out rInt, out rQual))
                            {
                                onRemoteConfig(rInt, rQual);
                                return;
                            }
                        }
                    }
                    catch { }
                }
            });
        }

        public static bool TryExtractRemoteScreenshotConfig(string jsonBody, out int intervalMinutes, out int quality)
        {
            intervalMinutes = 0;
            quality = 0;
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

                bool found = false;
                object valObj;
                if (cfg.TryGetValue("screenshotIntervalMinutes", out valObj) && valObj != null)
                {
                    int parsedInt;
                    if (int.TryParse(valObj.ToString(), out parsedInt) && parsedInt >= 1 && parsedInt <= 1440)
                    {
                        intervalMinutes = parsedInt;
                        found = true;
                    }
                }
                if (cfg.TryGetValue("screenshotQuality", out valObj) && valObj != null)
                {
                    int parsedQual;
                    if (int.TryParse(valObj.ToString(), out parsedQual) && parsedQual >= 5 && parsedQual <= 100)
                    {
                        quality = parsedQual;
                        found = true;
                    }
                }
                return found;
            }
            catch
            {
                return false;
            }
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
                    var req = (HttpWebRequest)WebRequest.Create(baseUrl + "/");
                    req.Method = "GET";
                    req.Timeout = 6000;
                    req.ReadWriteTimeout = 6000;
                    req.UserAgent = "SystemRecorder/2.0";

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

        private static bool PostJson(string endpointUrl, byte[] utf8Payload, out string error, out string responseBody)
        {
            error = null;
            responseBody = null;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(endpointUrl);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = utf8Payload.Length;
                req.Timeout = 7000;
                req.ReadWriteTimeout = 7000;
                req.UserAgent = "SystemRecorder/2.0";

                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(utf8Payload, 0, utf8Payload.Length);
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
