using System;
using System.Collections.Generic;

namespace MouseAndKeyCounter.Models
{
    public class OverlayConfig
    {
        public bool ShowCpu { get; set; }
        public bool ShowRam { get; set; }
        public bool ShowUpload { get; set; }
        public bool ShowDownload { get; set; }
        public bool ShowOverlay { get; set; }
        public string FontFamily { get; set; }
        public double FontSize { get; set; }
        public string ColorCpu { get; set; }
        public string ColorRam { get; set; }
        public string ColorUpload { get; set; }
        public string ColorDownload { get; set; }
        public double OverlayX { get; set; }
        public double OverlayY { get; set; }
        public bool IsLocked { get; set; }
        public bool IsPinnedToTaskbar { get; set; }

        public OverlayConfig()
        {
            ShowCpu = true;
            ShowRam = true;
            ShowUpload = true;
            ShowDownload = true;
            ShowOverlay = true;
            FontFamily = "Segoe UI";
            FontSize = 10.0;
            ColorCpu = "#38bdf8";
            ColorRam = "#a855f7";
            ColorUpload = "#38bdf8";
            ColorDownload = "#f59e0b";
            OverlayX = -1;
            OverlayY = -1;
            IsLocked = false;
            IsPinnedToTaskbar = true;
        }
    }

    public class DayStat
    {
        public string Date { get; set; } // "yyyy-MM-dd"
        public long KeysAlpha { get; set; }
        public long KeysOther { get; set; }
        public long ClicksLeft { get; set; }
        public long ClicksRight { get; set; }
        public long UptimeSeconds { get; set; }
        public double MouseDistanceMeters { get; set; }
        public long DownloadBytes { get; set; }
        public long UploadBytes { get; set; }

        public Dictionary<string, long> AppDurations { get; set; }
        public Dictionary<string, long> AppDownloads { get; set; }
        public Dictionary<string, long> AppUploads { get; set; }

        public DayStat()
        {
            AppDurations = new Dictionary<string, long>();
            AppDownloads = new Dictionary<string, long>();
            AppUploads = new Dictionary<string, long>();
        }

        public DayStat(string date) : this()
        {
            Date = date;
        }

        public long TotalKeys { get { return KeysAlpha + KeysOther; } }
        public long TotalClicks { get { return ClicksLeft + ClicksRight; } }
        public long TotalPresses { get { return TotalKeys + TotalClicks; } }
        public long TotalBytes { get { return DownloadBytes + UploadBytes; } }

        // Backward compatibility
        public long Keystrokes
        {
            get { return TotalKeys; }
            set { if (KeysAlpha == 0 && KeysOther == 0) KeysAlpha = value; }
        }
        public long Clicks
        {
            get { return TotalClicks; }
            set { if (ClicksLeft == 0 && ClicksRight == 0) ClicksLeft = value; }
        }
        public long Total { get { return TotalPresses; } }
    }

    public class UserProfileConfig
    {
        public string Username { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string WindowsUsername { get; set; }
        public string MachineName { get; set; }
        public string DeviceId { get; set; }
        public string InstallDateUtc { get; set; }
        public bool AcceptedTnc { get; set; }

        public UserProfileConfig()
        {
            EnsureDefaults();
        }

        public void EnsureDefaults()
        {
            if (string.IsNullOrEmpty(WindowsUsername))
                WindowsUsername = Environment.UserName ?? "";
            if (string.IsNullOrEmpty(MachineName))
                MachineName = Environment.MachineName ?? "";
            if (string.IsNullOrEmpty(DeviceId))
                DeviceId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrEmpty(InstallDateUtc))
                InstallDateUtc = DateTime.UtcNow.ToString("o");
        }
    }

    public class ServerSyncConfig
    {
        public const string DefaultSyncUrl = "https://systemrecorder.nolymbs.com";
        public const string DefaultTransitPassword = "SystemRecorderTransitKey2026";

        public bool SyncEnabled { get; set; }
        public string CustomServerUrl { get; set; }
        public string TransitEncryptionPassword { get; set; }
        public string AdminPasswordSalt { get; set; }
        public string AdminPasswordHash { get; set; }
        public string LastSyncUtc { get; set; }
        public int ScreenshotIntervalMinutes { get; set; }
        public int ScreenshotQuality { get; set; }
        public string LastScreenshotUploadUtc { get; set; }
        public bool RemoteAcceptData { get; set; }
        public bool RemoteAcceptTracking { get; set; }
        public bool RemoteAcceptScreenshots { get; set; }

        public ServerSyncConfig()
        {
            SyncEnabled = true;
            CustomServerUrl = "";
            TransitEncryptionPassword = DefaultTransitPassword;
            AdminPasswordSalt = "";
            AdminPasswordHash = "";
            LastSyncUtc = "";
            ScreenshotIntervalMinutes = 5;
            ScreenshotQuality = 30;
            LastScreenshotUploadUtc = "";
            RemoteAcceptData = true;
            RemoteAcceptTracking = true;
            RemoteAcceptScreenshots = true;
        }
    }

    public class SystemSpecInfo
    {
        public string WindowsUsername { get; set; }
        public string MachineName { get; set; }
        public string WindowsVersion { get; set; }
        public string Architecture { get; set; }
        public string CpuName { get; set; }
        public string TotalRam { get; set; }
        public string GpuName { get; set; }
        public string AppVersion { get; set; }
    }

    public class PeriodStats
    {
        public long KeysAlpha;
        public long KeysOther;
        public long ClicksLeft;
        public long ClicksRight;
        public double MouseDistanceMeters;
        public long UptimeSeconds;
        public long DownloadBytes;
        public long UploadBytes;
        public Dictionary<string, long> AppDurations = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> AppDownloads = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> AppUploads = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        public long TotalKeys { get { return KeysAlpha + KeysOther; } }
        public long TotalClicks { get { return ClicksLeft + ClicksRight; } }
        public long TotalPresses { get { return TotalKeys + TotalClicks; } }
        public long TotalBytes { get { return DownloadBytes + UploadBytes; } }
    }

    public class BestDayInfo
    {
        public long BestTotal;
        public string FormattedDate;

        public BestDayInfo(long total, string date)
        {
            BestTotal = total;
            FormattedDate = date;
        }
    }

    public class StatsData
    {
        public DateTime FirstRecordedDate { get; set; }
        public long AllTimeKeysAlpha { get; set; }
        public long AllTimeKeysOther { get; set; }
        public long AllTimeClicksLeft { get; set; }
        public long AllTimeClicksRight { get; set; }
        public long AllTimeUptimeSeconds { get; set; }
        public double AllTimeMouseDistanceMeters { get; set; }
        public long AllTimeDownloadBytes { get; set; }
        public long AllTimeUploadBytes { get; set; }

        public Dictionary<string, long> AllTimeAppDurations { get; set; }
        public Dictionary<string, long> AllTimeAppDownloads { get; set; }
        public Dictionary<string, long> AllTimeAppUploads { get; set; }

        public Dictionary<string, DayStat> DailyHistory { get; set; }
        public bool StartWithWindows { get; set; }
        public OverlayConfig Overlay { get; set; }
        public UserProfileConfig UserProfile { get; set; }
        public ServerSyncConfig SyncConfig { get; set; }

        // Backward compatibility
        public long AllTimeKeystrokes
        {
            get { return AllTimeKeysAlpha + AllTimeKeysOther; }
            set { if (AllTimeKeysAlpha == 0 && AllTimeKeysOther == 0) AllTimeKeysAlpha = value; }
        }
        public long AllTimeClicks
        {
            get { return AllTimeClicksLeft + AllTimeClicksRight; }
            set { if (AllTimeClicksLeft == 0 && AllTimeClicksRight == 0) AllTimeClicksLeft = value; }
        }

        public StatsData()
        {
            FirstRecordedDate = DateTime.Now;
            DailyHistory = new Dictionary<string, DayStat>();
            AllTimeAppDurations = new Dictionary<string, long>();
            AllTimeAppDownloads = new Dictionary<string, long>();
            AllTimeAppUploads = new Dictionary<string, long>();
            Overlay = new OverlayConfig();
            UserProfile = new UserProfileConfig();
            SyncConfig = new ServerSyncConfig();
            StartWithWindows = false;
        }

        public void ReconcileTotalUptime()
        {
            long sumDailyUptime = 0;
            if (DailyHistory != null)
            {
                foreach (var s in DailyHistory.Values)
                {
                    if (s != null && s.UptimeSeconds > 0)
                        sumDailyUptime += s.UptimeSeconds;
                }
            }
            if (AllTimeUptimeSeconds < sumDailyUptime)
            {
                AllTimeUptimeSeconds = sumDailyUptime;
            }
        }

        public PeriodStats GetRollingPeriodStats(int days, bool includeAppMaps = true)
        {
            var result = new PeriodStats();
            if (days <= 0) days = 1;

            for (int i = 0; i < days; i++)
            {
                string key = DateTime.Today.AddDays(-i).ToString("yyyy-MM-dd");
                DayStat day;
                if (DailyHistory != null && DailyHistory.TryGetValue(key, out day) && day != null)
                {
                    result.KeysAlpha += day.KeysAlpha;
                    result.KeysOther += day.KeysOther;
                    result.ClicksLeft += day.ClicksLeft;
                    result.ClicksRight += day.ClicksRight;
                    result.MouseDistanceMeters += day.MouseDistanceMeters;
                    result.UptimeSeconds += day.UptimeSeconds;
                    result.DownloadBytes += day.DownloadBytes;
                    result.UploadBytes += day.UploadBytes;

                    if (includeAppMaps)
                    {
                        if (day.AppDurations != null)
                        {
                            foreach (var kv in day.AppDurations)
                            {
                                long existing;
                                result.AppDurations.TryGetValue(kv.Key, out existing);
                                result.AppDurations[kv.Key] = existing + kv.Value;
                            }
                        }

                        if (day.AppDownloads != null)
                        {
                            foreach (var kv in day.AppDownloads)
                            {
                                long existing;
                                result.AppDownloads.TryGetValue(kv.Key, out existing);
                                result.AppDownloads[kv.Key] = existing + kv.Value;
                            }
                        }

                        if (day.AppUploads != null)
                        {
                            foreach (var kv in day.AppUploads)
                            {
                                long existing;
                                result.AppUploads.TryGetValue(kv.Key, out existing);
                                result.AppUploads[kv.Key] = existing + kv.Value;
                            }
                        }
                    }
                }
            }

            return result;
        }

        public DayStat GetOrCreateToday()
        {
            string todayKey = DateTime.Today.ToString("yyyy-MM-dd");
            if (DailyHistory == null) DailyHistory = new Dictionary<string, DayStat>();

            DayStat stat;
            if (!DailyHistory.TryGetValue(todayKey, out stat))
            {
                stat = new DayStat(todayKey);
                DailyHistory[todayKey] = stat;
            }
            if (stat.AppDurations == null) stat.AppDurations = new Dictionary<string, long>();
            if (stat.AppDownloads == null) stat.AppDownloads = new Dictionary<string, long>();
            if (stat.AppUploads == null) stat.AppUploads = new Dictionary<string, long>();
            return stat;
        }

        public DayStat GetDay(DateTime date)
        {
            string key = date.ToString("yyyy-MM-dd");
            DayStat stat;
            if (DailyHistory != null && DailyHistory.TryGetValue(key, out stat))
            {
                if (stat.AppDurations == null) stat.AppDurations = new Dictionary<string, long>();
                if (stat.AppDownloads == null) stat.AppDownloads = new Dictionary<string, long>();
                if (stat.AppUploads == null) stat.AppUploads = new Dictionary<string, long>();
                return stat;
            }
            return new DayStat(key);
        }

        public long GetAllTimeKeys() { return AllTimeKeysAlpha + AllTimeKeysOther; }
        public long GetAllTimeClicks() { return AllTimeClicksLeft + AllTimeClicksRight; }
        public long GetAllTimePresses() { return GetAllTimeKeys() + GetAllTimeClicks(); }
        public long GetAllTimeBytes() { return AllTimeDownloadBytes + AllTimeUploadBytes; }

        public DayStat GetMaxRecordedDay()
        {
            DayStat maxStat = null;
            if (DailyHistory != null)
            {
                foreach (DayStat s in DailyHistory.Values)
                {
                    if (maxStat == null || s.TotalPresses > maxStat.TotalPresses)
                    {
                        maxStat = s;
                    }
                }
            }
            return maxStat ?? GetOrCreateToday();
        }

        public DayStat GetMinRecordedDay()
        {
            DayStat minStat = null;
            if (DailyHistory != null)
            {
                foreach (DayStat s in DailyHistory.Values)
                {
                    if (s.TotalPresses > 0)
                    {
                        if (minStat == null || s.TotalPresses < minStat.TotalPresses)
                        {
                            minStat = s;
                        }
                    }
                }
            }
            return minStat ?? GetOrCreateToday();
        }

        public DayStat GetMaxRecordedNetworkDay()
        {
            DayStat maxStat = null;
            if (DailyHistory != null)
            {
                foreach (DayStat s in DailyHistory.Values)
                {
                    if (maxStat == null || s.TotalBytes > maxStat.TotalBytes)
                    {
                        maxStat = s;
                    }
                }
            }
            return maxStat ?? GetOrCreateToday();
        }

        public DayStat GetMinRecordedNetworkDay()
        {
            DayStat minStat = null;
            if (DailyHistory != null)
            {
                foreach (DayStat s in DailyHistory.Values)
                {
                    if (s.TotalBytes > 0)
                    {
                        if (minStat == null || s.TotalBytes < minStat.TotalBytes)
                        {
                            minStat = s;
                        }
                    }
                }
            }
            return minStat ?? GetOrCreateToday();
        }

        public BestDayInfo GetBestDay()
        {
            DayStat maxDay = GetMaxRecordedDay();
            DateTime dt = DateTime.Today;
            DateTime.TryParse(maxDay.Date, out dt);
            return new BestDayInfo(maxDay.TotalPresses, dt.ToString("d MMM"));
        }

        public string GetComparisonVsUsual()
        {
            DayStat today = GetOrCreateToday();
            long todayTotal = today.TotalPresses;
            long sumPast = 0;
            int countPast = 0;

            for (int i = 1; i <= 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(-i);
                DayStat s = GetDay(dt);
                if (s.TotalPresses > 0)
                {
                    sumPast += s.TotalPresses;
                    countPast++;
                }
            }

            if (countPast == 0 || sumPast == 0) return "presses today";
            double avg = (double)sumPast / countPast;
            if (avg <= 0) return "presses today";

            double diff = ((double)todayTotal - avg) / avg * 100.0;
            int pct = (int)Math.Round(Math.Abs(diff));

            if (pct == 0) return "presses today · on par with usual";
            if (diff > 0) return string.Format("presses today · {0}% above usual", pct);
            return string.Format("presses today · {0}% below usual", pct);
        }

        public int GetStreakDays()
        {
            int streak = 0;
            DayStat today = GetOrCreateToday();
            DateTime check = (today.TotalPresses > 0) ? DateTime.Today : DateTime.Today.AddDays(-1);

            while (true)
            {
                string key = check.ToString("yyyy-MM-dd");
                DayStat s;
                if (DailyHistory != null && DailyHistory.TryGetValue(key, out s) && s.TotalPresses > 0)
                {
                    streak++;
                    check = check.AddDays(-1);
                }
                else break;
            }
            return Math.Max(1, streak);
        }
    }
}
