using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MouseAndKeyCounter.Models;
using MouseAndKeyCounter.Services;
using Forms = System.Windows.Forms;

namespace MouseAndKeyCounter
{
    public partial class MainWindow : Window
    {
        private readonly StorageService _storageService;
        private readonly GlobalHookService _hookService;
        private StatsData _stats;

        private DispatcherTimer _uiTimer;
        private DispatcherTimer _autoSaveTimer;
        private DispatcherTimer _uptimeTimer;
        private bool _isDirty = false;
        private bool _isExplicitExit = false;

        private Forms.NotifyIcon _notifyIcon;
        private string _pendingResetType = null;
        private readonly bool _startMinimized;

        // UI references for the 5 bars per day across 7 days (35 bars total)
        private Border[] _barKeysAlpha;
        private Border[] _barKeysOther;
        private Border[] _barClicksLeft;
        private Border[] _barClicksRight;
        private Border[] _barUptime;
        private TextBlock[] _barDays;
        private Grid[] _dayCols;

        public MainWindow() : this(false)
        {
        }

        public MainWindow(bool startMinimized)
        {
            InitializeComponent();
            _startMinimized = startMinimized;

            _storageService = new StorageService();
            _stats = _storageService.Load();

            _hookService = new GlobalHookService();

            InitBarArrays();
            InitTrayIcon();
            InitUptime();
            InitTimers();

            // Sync startup status with Windows Registry immediately
            bool isRegistered = StartupService.IsStartupEnabled();
            _stats.StartWithWindows = isRegistered;
            UpdateStartupUi(isRegistered);

            // START GLOBAL HOOKS IMMEDIATELY!
            // Crucial: Must start immediately in constructor so keystrokes & clicks are
            // tracked right from system startup, even when launched minimized to the tray.
            try
            {
                _hookService.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Hook start failed: " + ex.Message);
            }

            // Initial UI refresh
            RefreshUi();

            Closing += MainWindow_Closing;
        }

        private void InitBarArrays()
        {
            _barKeysAlpha = new Border[] { BarKeysAlpha0, BarKeysAlpha1, BarKeysAlpha2, BarKeysAlpha3, BarKeysAlpha4, BarKeysAlpha5, BarKeysAlpha6 };
            _barKeysOther = new Border[] { BarKeysOther0, BarKeysOther1, BarKeysOther2, BarKeysOther3, BarKeysOther4, BarKeysOther5, BarKeysOther6 };
            _barClicksLeft = new Border[] { BarClicksLeft0, BarClicksLeft1, BarClicksLeft2, BarClicksLeft3, BarClicksLeft4, BarClicksLeft5, BarClicksLeft6 };
            _barClicksRight = new Border[] { BarClicksRight0, BarClicksRight1, BarClicksRight2, BarClicksRight3, BarClicksRight4, BarClicksRight5, BarClicksRight6 };
            _barUptime = new Border[] { BarUptime0, BarUptime1, BarUptime2, BarUptime3, BarUptime4, BarUptime5, BarUptime6 };
            _barDays = new TextBlock[] { BarDay0, BarDay1, BarDay2, BarDay3, BarDay4, BarDay5, BarDay6 };
            _dayCols = new Grid[] { DayCol0, DayCol1, DayCol2, DayCol3, DayCol4, DayCol5, DayCol6 };
        }

        private void InitUptime()
        {
            long bootTodaySecs = UptimeService.GetCurrentSessionUptimeSecondsToday();
            DayStat today = _stats.GetOrCreateToday();
            if (today.UptimeSeconds < bootTodaySecs)
            {
                today.UptimeSeconds = bootTodaySecs;
                _isDirty = true;
            }
        }

        private void InitTimers()
        {
            // UI polling timer (150ms for buttery-smooth responsive count updates)
            _uiTimer = new DispatcherTimer();
            _uiTimer.Interval = TimeSpan.FromMilliseconds(150);
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            // Uptime tracking timer (1 second ticks)
            _uptimeTimer = new DispatcherTimer();
            _uptimeTimer.Interval = TimeSpan.FromSeconds(1);
            _uptimeTimer.Tick += UptimeTimer_Tick;
            _uptimeTimer.Start();

            // Auto-save timer (every 10 seconds if dirty)
            _autoSaveTimer = new DispatcherTimer();
            _autoSaveTimer.Interval = TimeSpan.FromSeconds(10);
            _autoSaveTimer.Tick += AutoSaveTimer_Tick;
            _autoSaveTimer.Start();
        }

        private void UptimeTimer_Tick(object sender, EventArgs e)
        {
            DayStat today = _stats.GetOrCreateToday();
            long bootTodaySecs = UptimeService.GetCurrentSessionUptimeSecondsToday();

            if (today.UptimeSeconds < bootTodaySecs)
            {
                today.UptimeSeconds = bootTodaySecs;
            }
            else
            {
                today.UptimeSeconds = Math.Min(86400, today.UptimeSeconds + 1);
            }

            _isDirty = true;

            // Update uptime labels in real time
            TxtUptimeToday.Text = UptimeService.FormatShort(today.UptimeSeconds);
            TxtSettingsUptime.Text = string.Format("{0} total ({1} today)",
                UptimeService.FormatFull(_stats.GetAllTimeUptimeSeconds()),
                UptimeService.FormatShort(today.UptimeSeconds));
        }

        private void AutoSaveTimer_Tick(object sender, EventArgs e)
        {
            if (_isDirty)
            {
                _storageService.Save(_stats);
                _isDirty = false;
            }
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            PendingCounts pending = _hookService.FetchAndResetPending();
            long newKa = pending.KeysAlpha;
            long newKo = pending.KeysOther;
            long newCl = pending.ClicksLeft;
            long newCr = pending.ClicksRight;

            if (newKa > 0 || newKo > 0 || newCl > 0 || newCr > 0)
            {
                _stats.AllTimeKeysAlpha += newKa;
                _stats.AllTimeKeysOther += newKo;
                _stats.AllTimeClicksLeft += newCl;
                _stats.AllTimeClicksRight += newCr;

                DayStat today = _stats.GetOrCreateToday();
                today.KeysAlpha += newKa;
                today.KeysOther += newKo;
                today.ClicksLeft += newCl;
                today.ClicksRight += newCr;

                _isDirty = true;
                RefreshUi();
            }
        }

        private void RefreshUi()
        {
            DayStat today = _stats.GetOrCreateToday();
            long todayPresses = today.Total;

            // 1. Big total & subtitle
            TxtTodayPresses.Text = todayPresses.ToString("N0");
            TxtComparisonSubtitle.Text = _stats.GetComparisonVsUsual();

            // 2. Today breakdown: A-Z keys, other keys, left clicks, right clicks, uptime, best day
            TxtKeysAlphaToday.Text = today.KeysAlpha.ToString("N0");
            TxtKeysOtherToday.Text = today.KeysOther.ToString("N0");
            TxtClicksLeftToday.Text = today.ClicksLeft.ToString("N0");
            TxtClicksRightToday.Text = today.ClicksRight.ToString("N0");
            TxtUptimeToday.Text = UptimeService.FormatShort(today.UptimeSeconds);

            BestDayInfo best = _stats.GetBestDay();
            TxtBestDay.Text = string.Format("{0:N0} · {1}", best.BestTotal, best.FormattedDate);

            // 3. Streak
            int streak = _stats.GetStreakDays();
            TxtStreak.Text = streak == 1 ? "1 day in a row" : string.Format("{0} days in a row", streak);

            // 4. All time section
            long allTimeTotal = _stats.GetAllTimePresses();
            TxtAllTimePresses.Text = string.Format("{0:N0} presses", allTimeTotal);
            TxtAllTimeBreakdown.Text = string.Format("{0:N0} A-Z · {1:N0} other · {2:N0} left · {3:N0} right",
                _stats.AllTimeKeysAlpha, _stats.AllTimeKeysOther, _stats.AllTimeClicksLeft, _stats.AllTimeClicksRight);
            TxtSinceDate.Text = string.Format("Total uptime: {0} · since {1:d MMMM yyyy}",
                UptimeService.FormatFull(_stats.GetAllTimeUptimeSeconds()), _stats.FirstRecordedDate);

            // 4-Segment Ratio progress bar
            if (allTimeTotal > 0)
            {
                double kaRatio = (double)_stats.AllTimeKeysAlpha / allTimeTotal;
                double koRatio = (double)_stats.AllTimeKeysOther / allTimeTotal;
                double clRatio = (double)_stats.AllTimeClicksLeft / allTimeTotal;
                double crRatio = (double)_stats.AllTimeClicksRight / allTimeTotal;

                ColKeysAlphaRatio.Width = new GridLength(Math.Max(0.005, kaRatio), GridUnitType.Star);
                ColKeysOtherRatio.Width = new GridLength(Math.Max(0.005, koRatio), GridUnitType.Star);
                ColClicksLeftRatio.Width = new GridLength(Math.Max(0.005, clRatio), GridUnitType.Star);
                ColClicksRightRatio.Width = new GridLength(Math.Max(0.005, crRatio), GridUnitType.Star);
            }
            else
            {
                ColKeysAlphaRatio.Width = new GridLength(1, GridUnitType.Star);
                ColKeysOtherRatio.Width = new GridLength(1, GridUnitType.Star);
                ColClicksLeftRatio.Width = new GridLength(1, GridUnitType.Star);
                ColClicksRightRatio.Width = new GridLength(1, GridUnitType.Star);
            }

            // 5. 7-Day Chart (Keyboard: A-Z & Other | Mouse: Left & Right | Uptime)
            RefreshChart();

            // 6. Settings Overlay counts
            TxtSettingsKeys.Text = string.Format("{0:N0} keys ({1:N0} A-Z · {2:N0} other)",
                _stats.GetAllTimeKeys(), _stats.AllTimeKeysAlpha, _stats.AllTimeKeysOther);
            TxtSettingsClicks.Text = string.Format("{0:N0} clicks ({1:N0} left · {2:N0} right)",
                _stats.GetAllTimeClicks(), _stats.AllTimeClicksLeft, _stats.AllTimeClicksRight);
            TxtSettingsUptime.Text = string.Format("{0} total ({1} today)",
                UptimeService.FormatFull(_stats.GetAllTimeUptimeSeconds()),
                UptimeService.FormatShort(today.UptimeSeconds));

            // 7. Update tray tooltip
            if (_notifyIcon != null)
            {
                string tip = string.Format("Mouse & Key Counter\nToday: {0:N0} (K: {1:N0}, C: {2:N0}, Up: {3})",
                    todayPresses, today.TotalKeys, today.TotalClicks, UptimeService.FormatShort(today.UptimeSeconds));
                if (tip.Length > 63) tip = tip.Substring(0, 63);
                _notifyIcon.Text = tip;
            }
        }

        private void RefreshChart()
        {
            const double maxBarHeight = 84.0;
            long maxMetricVal = 1;

            // Find peak metric across all 7 days to scale input bars proportionately
            for (int i = 0; i < 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(i - 6);
                DayStat stat = _stats.GetDay(dt);
                if (stat.KeysAlpha > maxMetricVal) maxMetricVal = stat.KeysAlpha;
                if (stat.KeysOther > maxMetricVal) maxMetricVal = stat.KeysOther;
                if (stat.ClicksLeft > maxMetricVal) maxMetricVal = stat.ClicksLeft;
                if (stat.ClicksRight > maxMetricVal) maxMetricVal = stat.ClicksRight;
            }

            // Render each day's 5 bars: Keyboard (A-Z & Other), Mouse (Left & Right), and System Uptime
            for (int i = 0; i < 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(i - 6);
                DayStat stat = _stats.GetDay(dt);
                bool isToday = (i == 6);

                // Day initial (e.g. M, T, W, T, F, S, S)
                string dayLetter = dt.ToString("ddd").Substring(0, 1).ToUpper();
                _barDays[i].Text = dayLetter;

                if (isToday)
                {
                    _barDays[i].Foreground = new SolidColorBrush(Colors.White);
                    _barDays[i].FontWeight = FontWeights.Bold;
                }
                else
                {
                    _barDays[i].Foreground = (SolidColorBrush)FindResource("TextSubtleBrush");
                    _barDays[i].FontWeight = FontWeights.Normal;
                }

                // 4 input bar heights scaled to peak count
                double kaH = stat.KeysAlpha > 0 ? Math.Max(4.0, ((double)stat.KeysAlpha / maxMetricVal) * maxBarHeight) : 0;
                double koH = stat.KeysOther > 0 ? Math.Max(4.0, ((double)stat.KeysOther / maxMetricVal) * maxBarHeight) : 0;
                double clH = stat.ClicksLeft > 0 ? Math.Max(4.0, ((double)stat.ClicksLeft / maxMetricVal) * maxBarHeight) : 0;
                double crH = stat.ClicksRight > 0 ? Math.Max(4.0, ((double)stat.ClicksRight / maxMetricVal) * maxBarHeight) : 0;

                // Uptime bar scaled to 24 hours (86,400 seconds)
                double upH = stat.UptimeSeconds > 0 ? Math.Max(4.0, ((double)stat.UptimeSeconds / 86400.0) * maxBarHeight) : 0;

                _barKeysAlpha[i].Height = kaH;
                _barKeysOther[i].Height = koH;
                _barClicksLeft[i].Height = clH;
                _barClicksRight[i].Height = crH;
                _barUptime[i].Height = upH;

                // Tooltip showing full detailed day stats including system uptime
                _dayCols[i].ToolTip = string.Format(
                    "{0:dddd, d MMMM}\n─────────────────────────\nKeyboard: {1:N0}\n  • A-Z Keys:    {2:N0}\n  • Other Keys:  {3:N0}\n─────────────────────────\nMouse:    {4:N0}\n  • Left Click:  {5:N0}\n  • Right Click: {6:N0}\n─────────────────────────\nSystem Uptime:   {7}\n─────────────────────────\nTotal Presses:   {8:N0}",
                    dt, stat.TotalKeys, stat.KeysAlpha, stat.KeysOther, stat.TotalClicks, stat.ClicksLeft, stat.ClicksRight,
                    UptimeService.FormatShort(stat.UptimeSeconds), stat.Total);
            }
        }

        private void InitTrayIcon()
        {
            _notifyIcon = new Forms.NotifyIcon();
            _notifyIcon.Text = "Mouse and Key Press Counter";

            try
            {
                string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
                if (File.Exists(iconPath))
                {
                    _notifyIcon.Icon = new Icon(iconPath);
                }
                else
                {
                    _notifyIcon.Icon = SystemIcons.Application;
                }
            }
            catch
            {
                _notifyIcon.Icon = SystemIcons.Application;
            }

            // Context Menu
            Forms.ContextMenu menu = new Forms.ContextMenu();
            menu.MenuItems.Add(new Forms.MenuItem("Open Counter", delegate(object s, EventArgs e) { ShowWindow(); }));
            menu.MenuItems.Add(new Forms.MenuItem("Settings", delegate(object s, EventArgs e) { ShowWindow(); OpenSettings(); }));
            menu.MenuItems.Add("-");
            menu.MenuItems.Add(new Forms.MenuItem("Exit", delegate(object s, EventArgs e) { ExitApplication(); }));

            _notifyIcon.ContextMenu = menu;
            _notifyIcon.Visible = true;

            _notifyIcon.DoubleClick += delegate(object s, EventArgs e) { ShowWindow(); };
            _notifyIcon.Click += delegate(object s, EventArgs e)
            {
                Forms.MouseEventArgs me = e as Forms.MouseEventArgs;
                if (me != null && me.Button == Forms.MouseButtons.Left)
                {
                    ShowWindow();
                }
            };
        }

        public void ShowWindow()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Focus();
            RefreshUi();
        }

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                DragMove();
            }
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            if (_notifyIcon != null)
            {
                _notifyIcon.ShowBalloonTip(1500, "Mouse and Key Press Counter", "The counter is still running in the tray.", Forms.ToolTipIcon.Info);
            }
        }

        private void BtnGear_Click(object sender, RoutedEventArgs e)
        {
            ToggleSettings();
        }

        private void ToggleSettings()
        {
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
            }
            else
            {
                OpenSettings();
            }
        }

        private void OpenSettings()
        {
            DayStat today = _stats.GetOrCreateToday();
            TxtSettingsKeys.Text = string.Format("{0:N0} keys ({1:N0} A-Z · {2:N0} other)",
                _stats.GetAllTimeKeys(), _stats.AllTimeKeysAlpha, _stats.AllTimeKeysOther);
            TxtSettingsClicks.Text = string.Format("{0:N0} clicks ({1:N0} left · {2:N0} right)",
                _stats.GetAllTimeClicks(), _stats.AllTimeClicksLeft, _stats.AllTimeClicksRight);
            TxtSettingsUptime.Text = string.Format("{0} total ({1} today)",
                UptimeService.FormatFull(_stats.GetAllTimeUptimeSeconds()),
                UptimeService.FormatShort(today.UptimeSeconds));
            UpdateStartupUi(_stats.StartWithWindows);
            SettingsOverlay.Visibility = Visibility.Visible;
        }

        private void SettingsOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource == SettingsOverlay)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnRestartKeys_Click(object sender, RoutedEventArgs e)
        {
            _pendingResetType = "keys";
            TxtConfirmTitle.Text = "Restart Key Count?";
            TxtConfirmMessage.Text = "Are you sure you want to restart all keystroke counts (A-Z and other keys) to 0? This cannot be undone.";
            ConfirmModal.Visibility = Visibility.Visible;
        }

        private void BtnRestartClicks_Click(object sender, RoutedEventArgs e)
        {
            _pendingResetType = "clicks";
            TxtConfirmTitle.Text = "Restart Click Count?";
            TxtConfirmMessage.Text = "Are you sure you want to restart all mouse click counts (left and right clicks) to 0? This cannot be undone.";
            ConfirmModal.Visibility = Visibility.Visible;
        }

        private void BtnConfirmCancel_Click(object sender, RoutedEventArgs e)
        {
            ConfirmModal.Visibility = Visibility.Collapsed;
            _pendingResetType = null;
        }

        private void BtnConfirmOk_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingResetType == "keys")
            {
                _stats.AllTimeKeysAlpha = 0;
                _stats.AllTimeKeysOther = 0;
                DayStat today = _stats.GetOrCreateToday();
                today.KeysAlpha = 0;
                today.KeysOther = 0;
                _isDirty = true;
                _storageService.Save(_stats);
                RefreshUi();
            }
            else if (_pendingResetType == "clicks")
            {
                _stats.AllTimeClicksLeft = 0;
                _stats.AllTimeClicksRight = 0;
                DayStat today = _stats.GetOrCreateToday();
                today.ClicksLeft = 0;
                today.ClicksRight = 0;
                _isDirty = true;
                _storageService.Save(_stats);
                RefreshUi();
            }

            ConfirmModal.Visibility = Visibility.Collapsed;
            _pendingResetType = null;
        }

        private void BtnToggleStartup_Click(object sender, RoutedEventArgs e)
        {
            bool newState = !_stats.StartWithWindows;
            StartupService.SetStartup(newState);
            _stats.StartWithWindows = newState;
            _isDirty = true;
            _storageService.Save(_stats);
            UpdateStartupUi(newState);
        }

        private void UpdateStartupUi(bool isEnabled)
        {
            if (isEnabled)
            {
                IndicatorStartup.Visibility = Visibility.Visible;
                IconStartup.Fill = (SolidColorBrush)FindResource("BrushKeysAlpha");
                TxtStartupLabel.Foreground = (SolidColorBrush)FindResource("BrushKeysAlpha");
                TxtStartupStatus.Text = "On";
            }
            else
            {
                IndicatorStartup.Visibility = Visibility.Collapsed;
                IconStartup.Fill = (SolidColorBrush)FindResource("TextMutedBrush");
                TxtStartupLabel.Foreground = (SolidColorBrush)FindResource("TextPrimaryBrush");
                TxtStartupStatus.Text = "Off";
            }
        }

        private void BtnExit_Click(object sender, RoutedEventArgs e)
        {
            ExitApplication();
        }

        private void ExitApplication()
        {
            _isExplicitExit = true;

            if (_uiTimer != null) _uiTimer.Stop();
            if (_uptimeTimer != null) _uptimeTimer.Stop();
            if (_autoSaveTimer != null) _autoSaveTimer.Stop();
            if (_hookService != null) _hookService.Dispose();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            _storageService.Save(_stats);
            Application.Current.Shutdown();
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isExplicitExit)
            {
                e.Cancel = true;
                Hide();
            }
        }
    }
}
