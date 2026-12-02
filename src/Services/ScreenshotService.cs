using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MouseAndKeyCounter.Services
{
    public class ScreenshotService
    {
        public const int DefaultIntervalMinutes = 5;
        public const int DefaultJpegQuality = 30;
        private const int MaxPendingAgeDays = 7;
        private const int MaxPendingFiles = 1000;

        private readonly string _pendingDir;
        private readonly object _captureLock = new object();
        private readonly object _uploadLock = new object();

        public string PendingDirectory { get { return _pendingDir; } }

        public ScreenshotService(string dataDirectory)
        {
            string root = !string.IsNullOrEmpty(dataDirectory)
                ? dataDirectory
                : AppDomain.CurrentDomain.BaseDirectory;
            _pendingDir = Path.Combine(root, "screenshots_pending");
            try
            {
                if (!Directory.Exists(_pendingDir))
                {
                    Directory.CreateDirectory(_pendingDir);
                }
            }
            catch { }
        }

        public static int ClampIntervalMinutes(int minutes)
        {
            if (minutes <= 0) return DefaultIntervalMinutes;
            if (minutes < 1) return 1;
            if (minutes > 1440) return 1440;
            return minutes;
        }

        public static int ClampQuality(int quality)
        {
            if (quality <= 0) return DefaultJpegQuality;
            if (quality < 5) return 5;
            if (quality > 100) return 100;
            return quality;
        }

        private static ImageCodecInfo GetJpegEncoder()
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].MimeType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    return codecs[i];
                }
            }
            return null;
        }

        /// <summary>
        /// Captures the active virtual desktop screen as a lossy JPEG at the configured quality (default 30%).
        /// Runs safely off the UI thread and skips silently when the desktop is locked or UAC-dimmed.
        /// </summary>
        public string CaptureScreenJpeg(int qualityPercent)
        {
            int quality = ClampQuality(qualityPercent);

            lock (_captureLock)
            {
                try
                {
                    if (!Directory.Exists(_pendingDir))
                    {
                        Directory.CreateDirectory(_pendingDir);
                    }

                    Rectangle bounds = SystemInformation.VirtualScreen;
                    if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Width > 16384 || bounds.Height > 16384)
                    {
                        bounds = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : Rectangle.Empty;
                    }
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                    {
                        return null;
                    }

                    DateTime nowLocal = DateTime.Now;
                    string baseName = nowLocal.ToString("yyyy-MM-dd_HH-mm-ss");
                    string finalPath = Path.Combine(_pendingDir, baseName + ".jpg");
                    if (File.Exists(finalPath))
                    {
                        finalPath = Path.Combine(_pendingDir, baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 4) + ".jpg");
                    }
                    string tmpPath = finalPath + ".tmp";

                    using (Bitmap bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                        }

                        ImageCodecInfo jpgEncoder = GetJpegEncoder();
                        if (jpgEncoder != null)
                        {
                            using (EncoderParameters encParams = new EncoderParameters(1))
                            using (EncoderParameter qualParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality))
                            {
                                encParams.Param[0] = qualParam;
                                bmp.Save(tmpPath, jpgEncoder, encParams);
                            }
                        }
                        else
                        {
                            bmp.Save(tmpPath, ImageFormat.Jpeg);
                        }
                    }

                    if (File.Exists(tmpPath))
                    {
                        if (File.Exists(finalPath)) File.Delete(finalPath);
                        File.Move(tmpPath, finalPath);
                    }

                    PruneLocalPendingSafeguard();
                    return File.Exists(finalPath) ? finalPath : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        private void PruneLocalPendingSafeguard()
        {
            try
            {
                if (!Directory.Exists(_pendingDir)) return;
                string[] files = Directory.GetFiles(_pendingDir, "*.jpg");
                DateTime cutoffUtc = DateTime.UtcNow.AddDays(-MaxPendingAgeDays);
                var remaining = new List<FileInfo>();

                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        FileInfo fi = new FileInfo(files[i]);
                        if (fi.LastWriteTimeUtc < cutoffUtc)
                        {
                            fi.Delete();
                        }
                        else
                        {
                            remaining.Add(fi);
                        }
                    }
                    catch { }
                }

                if (remaining.Count > MaxPendingFiles)
                {
                    remaining.Sort(delegate(FileInfo a, FileInfo b)
                    {
                        return a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                    });
                    int excess = remaining.Count - MaxPendingFiles;
                    for (int i = 0; i < excess; i++)
                    {
                        try { remaining[i].Delete(); } catch { }
                    }
                }
            }
            catch { }
        }

        private static Dictionary<string, object> BuildManifestForFiles(IList<string> jpgFiles)
        {
            var manifest = new Dictionary<string, object>();
            DateTime unixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Regex rx = new Regex(@"^(\d{4})-(\d{2})-(\d{2})_(\d{2})-(\d{2})-(\d{2})");

            for (int i = 0; i < jpgFiles.Count; i++)
            {
                string path = jpgFiles[i];
                string fileName = Path.GetFileName(path);
                DateTime localDt;
                DateTime utcDt;

                try
                {
                    localDt = File.GetLastWriteTime(path);
                    utcDt = File.GetLastWriteTimeUtc(path);
                }
                catch
                {
                    localDt = DateTime.Now;
                    utcDt = DateTime.UtcNow;
                }

                string cDate = localDt.ToString("yyyy-MM-dd");
                int cHour = localDt.Hour;
                string cTime = localDt.ToString("HH:mm");

                Match m = rx.Match(fileName);
                if (m.Success)
                {
                    cDate = m.Groups[1].Value + "-" + m.Groups[2].Value + "-" + m.Groups[3].Value;
                    int parsedHr;
                    if (int.TryParse(m.Groups[4].Value, out parsedHr) && parsedHr >= 0 && parsedHr <= 23)
                    {
                        cHour = parsedHr;
                    }
                    cTime = m.Groups[4].Value + ":" + m.Groups[5].Value;
                }

                long epochSecs = (long)(utcDt - unixEpoch).TotalSeconds;
                manifest[fileName] = new Dictionary<string, object>
                {
                    { "capturedDate", cDate },
                    { "capturedHour", cHour },
                    { "capturedTime", cTime },
                    { "capturedEpoch", epochSecs }
                };
            }

            return manifest;
        }

        /// <summary>
        /// Packages screenshots into a ZIP archive using CompressionLevel.Optimal (Normal Deflate compression per 7z).
        /// </summary>
        public string CreateNormalZipArchive(IList<string> jpgFiles, string outputZipPath)
        {
            if (jpgFiles == null || jpgFiles.Count == 0 || string.IsNullOrEmpty(outputZipPath))
                return null;

            if (File.Exists(outputZipPath))
            {
                File.Delete(outputZipPath);
            }

            Dictionary<string, object> manifest = BuildManifestForFiles(jpgFiles);
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            byte[] manifestBytes = Encoding.UTF8.GetBytes(serializer.Serialize(manifest));

            using (ZipArchive archive = ZipFile.Open(outputZipPath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (Stream ms = manifestEntry.Open())
                {
                    ms.Write(manifestBytes, 0, manifestBytes.Length);
                }

                for (int i = 0; i < jpgFiles.Count; i++)
                {
                    string file = jpgFiles[i];
                    if (File.Exists(file))
                    {
                        archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                    }
                }
            }

            return File.Exists(outputZipPath) ? outputZipPath : null;
        }

        public bool UploadPendingBatch(
            string deviceId,
            List<string> targetUrls,
            out int uploadedCount,
            out int remoteIntervalMinutes,
            out int remoteQuality)
        {
            uploadedCount = 0;
            remoteIntervalMinutes = 0;
            remoteQuality = 0;

            if (string.IsNullOrEmpty(deviceId) || targetUrls == null || targetUrls.Count == 0)
                return false;

            lock (_uploadLock)
            {
                if (!Directory.Exists(_pendingDir)) return false;

                string[] allFiles = Directory.GetFiles(_pendingDir, "*.jpg");
                if (allFiles == null || allFiles.Length == 0) return false;

                Array.Sort(allFiles, StringComparer.OrdinalIgnoreCase);
                List<string> batch = new List<string>(allFiles);

                string tempZip = Path.Combine(Path.GetTempPath(), "sr_shots_" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    if (string.IsNullOrEmpty(CreateNormalZipArchive(batch, tempZip)))
                    {
                        return false;
                    }

                    byte[] zipBytes = File.ReadAllBytes(tempZip);
                    if (zipBytes == null || zipBytes.Length == 0) return false;

                    int okCount = 0;
                    for (int i = 0; i < targetUrls.Count; i++)
                    {
                        string baseUrl = targetUrls[i];
                        if (string.IsNullOrEmpty(baseUrl)) continue;
                        string endpoint = baseUrl.TrimEnd('/') + "/api/screenshots/upload?deviceId=" + Uri.EscapeDataString(deviceId);
                        string respBody;
                        if (PostZip(endpoint, deviceId, zipBytes, out respBody))
                        {
                            okCount++;
                            int rInt, rQual;
                            if (SyncService.TryExtractRemoteScreenshotConfig(respBody, out rInt, out rQual))
                            {
                                remoteIntervalMinutes = rInt;
                                remoteQuality = rQual;
                            }
                        }
                    }

                    if (okCount > 0)
                    {
                        for (int i = 0; i < batch.Count; i++)
                        {
                            try { if (File.Exists(batch[i])) File.Delete(batch[i]); } catch { }
                        }
                        uploadedCount = batch.Count;
                        return true;
                    }
                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                }
            }
        }

        public bool HasOldPendingScreenshots(int minAgeMinutes)
        {
            try
            {
                if (!Directory.Exists(_pendingDir)) return false;
                string[] files = Directory.GetFiles(_pendingDir, "*.jpg");
                if (files == null || files.Length == 0) return false;

                DateTime thresholdUtc = DateTime.UtcNow.AddMinutes(-minAgeMinutes);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(files[i]) <= thresholdUtc)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private static bool PostZip(string endpointUrl, string deviceId, byte[] zipBytes, out string responseBody)
        {
            responseBody = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(endpointUrl);
                req.Method = "POST";
                req.ContentType = "application/zip";
                req.Headers["X-Device-Id"] = deviceId;
                req.ContentLength = zipBytes.Length;
                req.Timeout = 45000;
                req.ReadWriteTimeout = 45000;
                req.UserAgent = "SystemRecorder/2.0";

                using (Stream reqStream = req.GetRequestStream())
                {
                    reqStream.Write(zipBytes, 0, zipBytes.Length);
                }

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    using (Stream rs = resp.GetResponseStream())
                    {
                        if (rs != null)
                        {
                            using (StreamReader sr = new StreamReader(rs, Encoding.UTF8))
                            {
                                responseBody = sr.ReadToEnd();
                            }
                        }
                    }
                    return code >= 200 && code < 300;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
