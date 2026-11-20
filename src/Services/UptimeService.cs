using System;
using System.Runtime.InteropServices;

namespace MouseAndKeyCounter.Services
{
    public static class UptimeService
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern ulong GetTickCount64();

        public static TimeSpan GetSystemUptime()
        {
            try
            {
                ulong ms = GetTickCount64();
                return TimeSpan.FromMilliseconds(ms);
            }
            catch
            {
                return TimeSpan.FromMilliseconds(Environment.TickCount & int.MaxValue);
            }
        }

        public static long GetCurrentSessionUptimeSecondsToday()
        {
            try
            {
                TimeSpan uptime = GetSystemUptime();
                DateTime bootTime = DateTime.Now - uptime;
                if (bootTime.Date == DateTime.Today)
                {
                    double secs = (DateTime.Now - bootTime).TotalSeconds;
                    return (long)Math.Max(0, Math.Min(86400, secs));
                }
                else
                {
                    // Booted on an earlier day, so up since at least midnight today
                    double secs = (DateTime.Now - DateTime.Today).TotalSeconds;
                    return (long)Math.Max(0, Math.Min(86400, secs));
                }
            }
            catch
            {
                return 0;
            }
        }

        public static string FormatShort(long seconds)
        {
            if (seconds <= 0) return "0m";
            long hours = seconds / 3600;
            long mins = (seconds % 3600) / 60;
            if (hours == 0) return string.Format("{0}m", mins);
            return string.Format("{0}h {1:D2}m", hours, mins);
        }

        public static string FormatFull(long seconds)
        {
            if (seconds <= 0) return "0m";
            long days = seconds / 86400;
            long hours = (seconds % 86400) / 3600;
            long mins = (seconds % 3600) / 60;

            if (days > 0)
            {
                return string.Format("{0}d {1}h {2}m", days, hours, mins);
            }
            if (hours > 0)
            {
                return string.Format("{0}h {1}m", hours, mins);
            }
            return string.Format("{0}m", mins);
        }
    }
}

