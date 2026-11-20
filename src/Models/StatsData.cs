using System;
using System.Collections.Generic;

namespace MouseAndKeyCounter.Models
{
    public class DayStat
    {
        public string Date { get; set; } // "yyyy-MM-dd"
        public long KeysAlpha { get; set; }
        public long KeysOther { get; set; }
        public long ClicksLeft { get; set; }
        public long ClicksRight { get; set; }
        public long UptimeSeconds { get; set; }

        // Backward compatibility properties
        public long Keystrokes
        {
            get { return KeysAlpha + KeysOther; }
            set
            {
                if (KeysAlpha == 0 && KeysOther == 0) KeysAlpha = value;
            }
        }

        public long Clicks
        {
            get { return ClicksLeft + ClicksRight; }
            set
            {
                if (ClicksLeft == 0 && ClicksRight == 0) ClicksLeft = value;
            }
        }

        public DayStat()
        {
        }

        public DayStat(string date)
        {
            Date = date;
            KeysAlpha = 0;
            KeysOther = 0;
            ClicksLeft = 0;
            ClicksRight = 0;
            UptimeSeconds = 0;
        }

        public long TotalKeys
        {
            get { return KeysAlpha + KeysOther; }
        }

        public long TotalClicks
        {
            get { return ClicksLeft + ClicksRight; }
        }

        public long Total
        {
            get { return TotalKeys + TotalClicks; }
        }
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
        public Dictionary<string, DayStat> DailyHistory { get; set; }
        public bool StartWithWindows { get; set; }

        // Backward compatibility
        public long AllTimeKeystrokes
        {
            get { return AllTimeKeysAlpha + AllTimeKeysOther; }
            set
            {
                if (AllTimeKeysAlpha == 0 && AllTimeKeysOther == 0) AllTimeKeysAlpha = value;
            }
        }

        public long AllTimeClicks
        {
            get { return AllTimeClicksLeft + AllTimeClicksRight; }
            set
            {
                if (AllTimeClicksLeft == 0 && AllTimeClicksRight == 0) AllTimeClicksLeft = value;
            }
        }

        public StatsData()
        {
            FirstRecordedDate = DateTime.Now;
            AllTimeKeysAlpha = 0;
            AllTimeKeysOther = 0;
            AllTimeClicksLeft = 0;
            AllTimeClicksRight = 0;
            AllTimeUptimeSeconds = 0;
            DailyHistory = new Dictionary<string, DayStat>();
            StartWithWindows = false;
        }

        public DayStat GetOrCreateToday()
        {
            string todayKey = DateTime.Today.ToString("yyyy-MM-dd");
            if (DailyHistory == null)
            {
                DailyHistory = new Dictionary<string, DayStat>();
            }

            DayStat stat;
            if (!DailyHistory.TryGetValue(todayKey, out stat))
            {
                stat = new DayStat(todayKey);
                DailyHistory[todayKey] = stat;
            }
            return stat;
        }

        public DayStat GetDay(DateTime date)
        {
            string key = date.ToString("yyyy-MM-dd");
            DayStat stat;
            if (DailyHistory != null && DailyHistory.TryGetValue(key, out stat))
            {
                return stat;
            }
            return new DayStat(key);
        }

        public long GetAllTimeKeys()
        {
            return AllTimeKeysAlpha + AllTimeKeysOther;
        }

        public long GetAllTimeClicks()
        {
            return AllTimeClicksLeft + AllTimeClicksRight;
        }

        public long GetAllTimePresses()
        {
            return GetAllTimeKeys() + GetAllTimeClicks();
        }

        public long GetAllTimeUptimeSeconds()
        {
            long sum = 0;
            if (DailyHistory != null)
            {
                foreach (DayStat kv in DailyHistory.Values)
                {
                    sum += kv.UptimeSeconds;
                }
            }
            return Math.Max(sum, AllTimeUptimeSeconds);
        }

        public BestDayInfo GetBestDay()
        {
            long best = 0;
            DateTime bestDt = DateTime.Today;

            if (DailyHistory != null)
            {
                foreach (DayStat kv in DailyHistory.Values)
                {
                    if (kv.Total > best)
                    {
                        best = kv.Total;
                        DateTime parsed;
                        if (DateTime.TryParse(kv.Date, out parsed))
                        {
                            bestDt = parsed;
                        }
                    }
                }
            }

            if (best == 0)
            {
                DayStat today = GetOrCreateToday();
                best = today.Total;
                bestDt = DateTime.Today;
            }

            string formatted = bestDt.ToString("d MMM");
            return new BestDayInfo(best, formatted);
        }

        public string GetComparisonVsUsual()
        {
            DayStat today = GetOrCreateToday();
            long todayTotal = today.Total;

            long sumPast = 0;
            int countPast = 0;

            for (int i = 1; i <= 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(-i);
                string key = dt.ToString("yyyy-MM-dd");
                DayStat s;
                if (DailyHistory != null && DailyHistory.TryGetValue(key, out s))
                {
                    if (s.Total > 0)
                    {
                        sumPast += s.Total;
                        countPast++;
                    }
                }
            }

            if (countPast == 0 || sumPast == 0)
            {
                return "presses today";
            }

            double avg = (double)sumPast / countPast;
            if (avg <= 0) return "presses today";

            double diff = ((double)todayTotal - avg) / avg * 100.0;
            int pct = (int)Math.Round(Math.Abs(diff));

            if (pct == 0)
            {
                return "presses today · on par with your usual";
            }
            else if (diff > 0)
            {
                return string.Format("presses today · {0}% above your usual", pct);
            }
            else
            {
                return string.Format("presses today · {0}% below your usual", pct);
            }
        }

        public int GetStreakDays()
        {
            int streak = 0;
            DayStat today = GetOrCreateToday();
            DateTime check = (today.Total > 0) ? DateTime.Today : DateTime.Today.AddDays(-1);

            while (true)
            {
                string key = check.ToString("yyyy-MM-dd");
                DayStat s;
                if (DailyHistory != null && DailyHistory.TryGetValue(key, out s) && s.Total > 0)
                {
                    streak++;
                    check = check.AddDays(-1);
                }
                else
                {
                    break;
                }
            }

            return Math.Max(1, streak);
        }
    }
}
