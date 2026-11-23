using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MouseAndKeyCounter.Models;
using MouseAndKeyCounter.Services;
using Forms = System.Windows.Forms;
using DrawingIcon = System.Drawing.Icon;
using DrawingSystemIcons = System.Drawing.SystemIcons;

namespace MouseAndKeyCounter
{
    public partial class MainWindow : Window
    {
        private readonly StorageService _storageService;
        private readonly GlobalHookService _hookService;
        private readonly ActiveWindowService _activeWindowService;
        private readonly NetworkMonitorService _networkService;
        private readonly SystemMetricsService _metricsService;
        private TaskbarOverlayWindow _overlayWindow;

        private StatsData _stats;
        private DispatcherTimer _uiTimer;
        private DispatcherTimer _secondTimer;
        private DispatcherTimer _autoSaveTimer;

        private bool _isDirty = false;
        private bool _isExplicitExit = false;
        private bool _isInitializing = true;
        private Forms.NotifyIcon _notifyIcon;
        private string _pendingResetType = null;
        private readonly bool _startMinimized;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyTaskbarIcon();
        }

        private void ApplyTaskbarIcon()
        {
            try
            {
                var img = AppIconHelper.GetAppImageSource();
                if (img != null) this.Icon = img;

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    var ico = AppIconHelper.GetAppIcon();
                    if (ico != null)
                    {
                        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, ico.Handle);
                        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, ico.Handle);
                    }
                }
            }
            catch { }
        }

        public MainWindow() : this(false)
        {
        }

        public MainWindow(bool startMinimized)
        {
            _isInitializing = true;
            _startMinimized = startMinimized;

            if (_startMinimized)
            {
                ShowInTaskbar = false;
                Visibility = Visibility.Hidden;
                WindowState = WindowState.Minimized;
            }

            try
            {
                var img = AppIconHelper.GetAppImageSource();
                if (img != null) this.Icon = img;
            }
            catch { }

            _storageService = new StorageService();
            _stats = _storageService.Load();
            if (_stats == null) _stats = new StatsData();
            if (_stats.Overlay == null) _stats.Overlay = new OverlayConfig();

            InitializeComponent();

            _hookService = new GlobalHookService();
            _activeWindowService = new ActiveWindowService();
            _networkService = new NetworkMonitorService();
            _metricsService = new SystemMetricsService();

            InitTrayIcon();
            InitUptime();
            InitOverlay();
            InitTimers();

            // Sync startup status with registry
            bool isRegistered = StartupService.IsStartupEnabled();
            _stats.StartWithWindows = isRegistered;
            UpdateStartupUi(isRegistered);

            // START GLOBAL HOOKS IMMEDIATELY on instantiation
            try
            {
                _hookService.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Hook start failed: " + ex.Message);
            }

            // Sync overlay settings UI
            LoadOverlaySettingsUi();

            // Initial UI refresh
            RefreshUi();
            RefreshMkBoxes();
            RefreshNetworkBoxes();
            RefreshActiveProgramsUi();
            RefreshTrafficSummaryCards();

            Closing += MainWindow_Closing;
            _isInitializing = false;

            if (_startMinimized)
            {
                WindowState = WindowState.Minimized;
                ShowInTaskbar = false;
                Hide();
            }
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

        private void InitOverlay()
        {
            try
            {
                _overlayWindow = new TaskbarOverlayWindow(_stats.Overlay, () => ShowWindow());
                if (_stats.Overlay != null && _stats.Overlay.ShowOverlay)
                {
                    _overlayWindow.Show();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("InitOverlay failed: " + ex.Message);
            }
        }

        private void InitTimers()
        {
            // Fast UI timer (150ms for buttery-smooth input response)
            _uiTimer = new DispatcherTimer();
            _uiTimer.Interval = TimeSpan.FromMilliseconds(150);
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            // 1-Second heartbeat for Uptime, Active Window, Network & Hardware metrics
            _secondTimer = new DispatcherTimer();
            _secondTimer.Interval = TimeSpan.FromSeconds(1);
            _secondTimer.Tick += SecondTimer_Tick;
            _secondTimer.Start();

            // Auto-save timer (every 10s if dirty)
            _autoSaveTimer = new DispatcherTimer();
            _autoSaveTimer.Interval = TimeSpan.FromSeconds(10);
            _autoSaveTimer.Tick += (s, e) =>
            {
                if (_isDirty)
                {
                    _storageService.Save(_stats);
                    _isDirty = false;
                }
            };
            _autoSaveTimer.Start();
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            PendingCounts pending = _hookService.FetchAndResetPending();
            long newKa = pending.KeysAlpha;
            long newKo = pending.KeysOther;
            long newCl = pending.ClicksLeft;
            long newCr = pending.ClicksRight;
            double newDist = pending.MouseDistanceMeters;

            if (newKa > 0 || newKo > 0 || newCl > 0 || newCr > 0 || newDist > 0)
            {
                _stats.AllTimeKeysAlpha += newKa;
                _stats.AllTimeKeysOther += newKo;
                _stats.AllTimeClicksLeft += newCl;
                _stats.AllTimeClicksRight += newCr;
                _stats.AllTimeMouseDistanceMeters += newDist;

                DayStat today = _stats.GetOrCreateToday();
                today.KeysAlpha += newKa;
                today.KeysOther += newKo;
                today.ClicksLeft += newCl;
                today.ClicksRight += newCr;
                today.MouseDistanceMeters += newDist;

                _isDirty = true;
                RefreshLivePanel();
            }
        }

        private void SecondTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                DayStat today = _stats.GetOrCreateToday();

                // 1. System Uptime
                try
                {
                    long bootTodaySecs = UptimeService.GetCurrentSessionUptimeSecondsToday();
                    if (today.UptimeSeconds < bootTodaySecs)
                        today.UptimeSeconds = bootTodaySecs;
                    else
                        today.UptimeSeconds = Math.Min(86400, today.UptimeSeconds + 1);
                }
                catch { }

                // 2. Active Window Program Tracking
                try
                {
                    string activeApp = _activeWindowService.CheckActiveProgram();
                    if (!string.IsNullOrEmpty(activeApp))
                    {
                        if (!today.AppDurations.ContainsKey(activeApp)) today.AppDurations[activeApp] = 0;
                        today.AppDurations[activeApp] += 1;

                        if (!_stats.AllTimeAppDurations.ContainsKey(activeApp)) _stats.AllTimeAppDurations[activeApp] = 0;
                        _stats.AllTimeAppDurations[activeApp] += 1;
                    }
                }
                catch { }

                // 3. Network Monitoring & Speed Calculation (INTERNET TRAFFIC ONLY · NO DISK I/O)
                double upSpeed = 0;
                double downSpeed = 0;
                try
                {
                    NetworkDelta netDelta = _networkService.UpdateNetworkStats();
                    long deltaRx = netDelta.DeltaRx;
                    long deltaTx = netDelta.DeltaTx;
                    if (deltaRx > 0 || deltaTx > 0)
                    {
                        today.DownloadBytes += deltaRx;
                        today.UploadBytes += deltaTx;
                        _stats.AllTimeDownloadBytes += deltaRx;
                        _stats.AllTimeUploadBytes += deltaTx;

                        // Attribute Internet traffic to active communicating processes (EXCLUDES DISK I/O)
                        string activeProc = _activeWindowService != null ? _activeWindowService.CurrentActiveProgram : null;
                        Dictionary<string, ProcessNetUsage> procDeltas = _networkService.SampleProcessInternetUsage(deltaRx, deltaTx, activeProc);
                        foreach (KeyValuePair<string, ProcessNetUsage> kvp in procDeltas)
                        {
                            string pName = kvp.Key;
                            long r = kvp.Value.ReadBytes;  // Internet download bytes
                            long w = kvp.Value.WriteBytes; // Internet upload bytes

                            if (r > 0)
                            {
                                if (!today.AppDownloads.ContainsKey(pName)) today.AppDownloads[pName] = 0;
                                today.AppDownloads[pName] += r;

                                if (!_stats.AllTimeAppDownloads.ContainsKey(pName)) _stats.AllTimeAppDownloads[pName] = 0;
                                _stats.AllTimeAppDownloads[pName] += r;
                            }

                            if (w > 0)
                            {
                                if (!today.AppUploads.ContainsKey(pName)) today.AppUploads[pName] = 0;
                                today.AppUploads[pName] += w;

                                if (!_stats.AllTimeAppUploads.ContainsKey(pName)) _stats.AllTimeAppUploads[pName] = 0;
                                _stats.AllTimeAppUploads[pName] += w;
                            }
                        }
                    }

                    upSpeed = _networkService.CurrentUploadSpeed;
                    downSpeed = _networkService.CurrentDownloadSpeed;
                }
                catch { }

                // 4. Hardware System Metrics (CPU% & RAM%)
                double cpu = 0;
                double ram = 0;
                try
                {
                    _metricsService.UpdateMetrics();
                    cpu = _metricsService.CurrentCpuPercent;
                    ram = _metricsService.CurrentRamPercent;
                }
                catch { }

                // 5. Update Taskbar Overlay
                try
                {
                    if (_overlayWindow != null)
                    {
                        _overlayWindow.UpdateMetrics(cpu, ram, upSpeed, downSpeed);
                    }
                }
                catch { }

                _isDirty = true;

                // Update UI widgets
                try
                {
                    RefreshLivePanel();
                    if (ViewActivePrograms != null && ViewActivePrograms.Visibility == Visibility.Visible) RefreshActiveProgramsUi();
                    if (ViewNetworkData != null && ViewNetworkData.Visibility == Visibility.Visible) RefreshNetworkBoxes();
                }
                catch { }
            }
            catch { }
        }

        private void RefreshLivePanel()
        {
            DayStat today = _stats.GetOrCreateToday();

            // Right live panel
            TxtActiveProgramName.Text = _activeWindowService.CurrentActiveProgram;
            TxtLiveTodayPresses.Text = today.TotalPresses.ToString("N0");
            TxtLiveComparison.Text = _stats.GetComparisonVsUsual();

            TxtLiveTotalKeys.Text = today.TotalKeys.ToString("N0");
            TxtLiveKeysAlpha.Text = today.KeysAlpha.ToString("N0");
            TxtLiveKeysOther.Text = today.KeysOther.ToString("N0");

            TxtLiveTotalClicks.Text = today.TotalClicks.ToString("N0");
            TxtLiveClicksLeft.Text = today.ClicksLeft.ToString("N0");
            TxtLiveClicksRight.Text = today.ClicksRight.ToString("N0");
            TxtLiveDistance.Text = FormatDistance(today.MouseDistanceMeters);

            TxtLiveUptime.Text = UptimeService.FormatShort(today.UptimeSeconds);
            TxtLiveCpu.Text = string.Format("{0:F0}%", _metricsService.CurrentCpuPercent);
            TxtLiveRam.Text = string.Format("{0:F0}%", _metricsService.CurrentRamPercent);

            TxtLiveSpeeds.Text = string.Format("↑ {0}  ↓ {1}",
                NetworkMonitorService.FormatSpeed(_networkService.CurrentUploadSpeed),
                NetworkMonitorService.FormatSpeed(_networkService.CurrentDownloadSpeed));
            TxtLiveDownloadToday.Text = NetworkMonitorService.FormatBytes(today.DownloadBytes);
            TxtLiveUploadToday.Text = NetworkMonitorService.FormatBytes(today.UploadBytes);

            // Update tray tooltip
            if (_notifyIcon != null)
            {
                string tip = string.Format("System Recorder\nToday: {0:N0} (K:{1:N0}, C:{2:N0}, {3})",
                    today.TotalPresses, today.TotalKeys, today.TotalClicks, FormatDistance(today.MouseDistanceMeters));
                if (tip.Length > 63) tip = tip.Substring(0, 63);
                _notifyIcon.Text = tip;
            }
        }

        public void RefreshUi()
        {
            DayStat today = _stats.GetOrCreateToday();
            TxtMkComparison.Text = _stats.GetComparisonVsUsual();
            TxtStreakDashboard.Text = string.Format("{0} day streak", _stats.GetStreakDays());

            // Today details
            TxtTodayKeysAlpha.Text = today.KeysAlpha.ToString("N0");
            TxtTodayKeysOther.Text = today.KeysOther.ToString("N0");
            TxtTodayClicksLeft.Text = today.ClicksLeft.ToString("N0");
            TxtTodayClicksRight.Text = today.ClicksRight.ToString("N0");
            TxtTodayDistance.Text = FormatDistance(today.MouseDistanceMeters);
            TxtTodayUptime.Text = UptimeService.FormatShort(today.UptimeSeconds);

            // Lifetime summary
            long lifetimePresses = _stats.GetAllTimePresses();
            TxtLifetimePresses.Text = string.Format("{0:N0} total presses", lifetimePresses);
            TxtLifetimeBreakdown.Text = string.Format("{0:N0} A-Z · {1:N0} other · {2:N0} left · {3:N0} right",
                _stats.AllTimeKeysAlpha, _stats.AllTimeKeysOther, _stats.AllTimeClicksLeft, _stats.AllTimeClicksRight);
            TxtLifetimeDistance.Text = string.Format("Total mouse distance: {0}", FormatDistance(_stats.AllTimeMouseDistanceMeters));
            TxtLifetimeUptime.Text = string.Format("Total system uptime: {0}", UptimeService.FormatFull(_stats.AllTimeUptimeSeconds));
            TxtLifetimeSince.Text = string.Format("since {0:d MMMM yyyy}", _stats.FirstRecordedDate);

            // Lifetime ratio bar
            if (lifetimePresses > 0)
            {
                ColRatioKa.Width = new GridLength(Math.Max(0.005, (double)_stats.AllTimeKeysAlpha / lifetimePresses), GridUnitType.Star);
                ColRatioKo.Width = new GridLength(Math.Max(0.005, (double)_stats.AllTimeKeysOther / lifetimePresses), GridUnitType.Star);
                ColRatioCl.Width = new GridLength(Math.Max(0.005, (double)_stats.AllTimeClicksLeft / lifetimePresses), GridUnitType.Star);
                ColRatioCr.Width = new GridLength(Math.Max(0.005, (double)_stats.AllTimeClicksRight / lifetimePresses), GridUnitType.Star);
            }

            RefreshMkBoxes();
        }

        // ================= 9 BOXES RENDERING FOR MOUSE & KEYBOARD =================
        // User requested: "make 4 things bar length separate as compareed to their previous state:
        // keyboard keys vs other share same length bar, mouse click share same length bar,
        // systemuptime share its own lenghth bar and mouse travel distance share its own.
        // give 2 more boxes other than current 7, 1 for max and 1 for min and put a square slight curves in the edges boxes for each day."
        private void RefreshMkBoxes()
        {
            GridNineBoxesMk.Children.Clear();

            // Gather the 9 DayStats: 7 rolling days + MIN + MAX
            List<DayStat> dayList = new List<DayStat>();
            List<string> labelList = new List<string>();

            for (int i = 0; i < 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(i - 6);
                dayList.Add(_stats.GetDay(dt));
                labelList.Add(i == 6 ? "TODAY" : dt.ToString("ddd d").ToUpper());
            }

            DayStat minStat = _stats.GetMinRecordedDay();
            DayStat maxStat = _stats.GetMaxRecordedDay();

            dayList.Add(minStat);
            labelList.Add("MIN");

            dayList.Add(maxStat);
            labelList.Add("MAX");

            // Compute separate scale ceilings for the 4 categories across all displayed days:
            long maxKeys = 1;
            long maxClicks = 1;
            double maxDist = 1.0;

            foreach (DayStat s in dayList)
            {
                if (s.KeysAlpha > maxKeys) maxKeys = s.KeysAlpha;
                if (s.KeysOther > maxKeys) maxKeys = s.KeysOther;
                if (s.ClicksLeft > maxClicks) maxClicks = s.ClicksLeft;
                if (s.ClicksRight > maxClicks) maxClicks = s.ClicksRight;
                if (s.MouseDistanceMeters > maxDist) maxDist = s.MouseDistanceMeters;
            }

            const double maxBarH = 82.0;

            for (int i = 0; i < 9; i++)
            {
                DayStat stat = dayList[i];
                string label = labelList[i];
                bool isToday = (i == 6);
                bool isSpecial = (i >= 7);

                // Create outer rounded box
                Border card = new Border
                {
                    Background = (SolidColorBrush)FindResource(isToday ? "CardHoverBrush" : "CardBrush"),
                    BorderBrush = isToday ? (SolidColorBrush)FindResource("BrushKeysAlpha") :
                                  isSpecial ? (SolidColorBrush)FindResource("BrushUptime") :
                                  (SolidColorBrush)FindResource("BorderBrush"),
                    BorderThickness = new Thickness(isToday ? 1.5 : 1),
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(2, 0, 2, 0),
                    ClipToBounds = true
                };

                Grid cardInner = new Grid();
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) }); // Title
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(88) }); // 4 categories (6 bars)
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) }); // Footer

                // Header
                TextBlock txtTitle = new TextBlock
                {
                    Text = label,
                    FontSize = 9.5,
                    FontWeight = (isToday || isSpecial) ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = isToday ? (SolidColorBrush)FindResource("BrushKeysAlpha") :
                                 isSpecial ? (SolidColorBrush)FindResource("BrushUptime") :
                                 (SolidColorBrush)FindResource("TextSubtleBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRow(txtTitle, 0);
                cardInner.ControlsAdd(txtTitle);

                // 6 Bars across 4 independent scaling categories
                StackPanel pnlBars = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom
                };

                // 1. Keyboard (A-Z & Other share maxKeys scale)
                double kaH = stat.KeysAlpha > 0 ? Math.Max(3.0, (stat.KeysAlpha / (double)maxKeys) * maxBarH) : 0;
                double koH = stat.KeysOther > 0 ? Math.Max(3.0, (stat.KeysOther / (double)maxKeys) * maxBarH) : 0;
                pnlBars.Children.Add(CreateBarTrack("BrushKeysAlpha", kaH, 1.5));
                pnlBars.Children.Add(CreateBarTrack("BrushKeysOther", koH, 3.5));

                // 2. Mouse Clicks (Left & Right share maxClicks scale)
                double clH = stat.ClicksLeft > 0 ? Math.Max(3.0, (stat.ClicksLeft / (double)maxClicks) * maxBarH) : 0;
                double crH = stat.ClicksRight > 0 ? Math.Max(3.0, (stat.ClicksRight / (double)maxClicks) * maxBarH) : 0;
                pnlBars.Children.Add(CreateBarTrack("BrushClicksLeft", clH, 1.5));
                pnlBars.Children.Add(CreateBarTrack("BrushClicksRight", crH, 3.5));

                // 3. System Uptime (Own scale: 24h = 86400s)
                double upH = stat.UptimeSeconds > 0 ? Math.Max(3.0, (stat.UptimeSeconds / 86400.0) * maxBarH) : 0;
                pnlBars.Children.Add(CreateBarTrack("BrushUptime", upH, 3.5));

                // 4. Mouse Distance (Own scale: maxDist)
                double distH = stat.MouseDistanceMeters > 0 ? Math.Max(3.0, (stat.MouseDistanceMeters / maxDist) * maxBarH) : 0;
                pnlBars.Children.Add(CreateBarTrack("BrushDistance", distH, 0));

                Grid.SetRow(pnlBars, 1);
                cardInner.ControlsAdd(pnlBars);

                // Footer metric
                TextBlock txtFooter = new TextBlock
                {
                    Text = stat.TotalPresses > 0 ? stat.TotalPresses.ToString("N0") : "-",
                    FontSize = 9.5,
                    Foreground = (SolidColorBrush)FindResource("TextMutedBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRow(txtFooter, 2);
                cardInner.ControlsAdd(txtFooter);

                card.Child = cardInner;

                // Tooltip
                card.ToolTip = string.Format(
                    "{0} ({1})\n─────────────────────────\nKeyboard: {2:N0}\n  • A-Z:       {3:N0}\n  • Other:     {4:N0}\n─────────────────────────\nMouse Clicks: {5:N0}\n  • Left:      {6:N0}\n  • Right:     {7:N0}\n─────────────────────────\nUptime:        {8}\nDistance:      {9}\n─────────────────────────\nTotal Presses: {10:N0}",
                    label, stat.Date, stat.TotalKeys, stat.KeysAlpha, stat.KeysOther, stat.TotalClicks,
                    stat.ClicksLeft, stat.ClicksRight, UptimeService.FormatShort(stat.UptimeSeconds),
                    FormatDistance(stat.MouseDistanceMeters), stat.TotalPresses);

                Grid.SetColumn(card, i);
                GridNineBoxesMk.Children.Add(card);
            }
        }

        // ================= 9 BOXES RENDERING FOR NETWORK DATA =================
        // User requested: "give me a bar graph like for m&k which show only 3 bars per day for download, upload and total and with min and max of recorded days"
        private void RefreshNetworkBoxes()
        {
            GridNineBoxesNet.Children.Clear();

            List<DayStat> dayList = new List<DayStat>();
            List<string> labelList = new List<string>();

            for (int i = 0; i < 7; i++)
            {
                DateTime dt = DateTime.Today.AddDays(i - 6);
                dayList.Add(_stats.GetDay(dt));
                labelList.Add(i == 6 ? "TODAY" : dt.ToString("ddd d").ToUpper());
            }

            DayStat minNet = _stats.GetMinRecordedNetworkDay();
            DayStat maxNet = _stats.GetMaxRecordedNetworkDay();

            dayList.Add(minNet);
            labelList.Add("MIN");

            dayList.Add(maxNet);
            labelList.Add("MAX");

            long maxBytes = 1;
            foreach (DayStat s in dayList)
            {
                if (s.TotalBytes > maxBytes) maxBytes = s.TotalBytes;
            }

            const double maxBarH = 82.0;

            for (int i = 0; i < 9; i++)
            {
                DayStat stat = dayList[i];
                string label = labelList[i];
                bool isToday = (i == 6);
                bool isSpecial = (i >= 7);

                Border card = new Border
                {
                    Background = (SolidColorBrush)FindResource(isToday ? "CardHoverBrush" : "CardBrush"),
                    BorderBrush = isToday ? (SolidColorBrush)FindResource("BrushDownload") :
                                  isSpecial ? (SolidColorBrush)FindResource("BrushUptime") :
                                  (SolidColorBrush)FindResource("BorderBrush"),
                    BorderThickness = new Thickness(isToday ? 1.5 : 1),
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(2, 0, 2, 0),
                    ClipToBounds = true
                };

                Grid cardInner = new Grid();
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(88) });
                cardInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });

                TextBlock txtTitle = new TextBlock
                {
                    Text = label,
                    FontSize = 9.5,
                    FontWeight = (isToday || isSpecial) ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = isToday ? (SolidColorBrush)FindResource("BrushDownload") :
                                 isSpecial ? (SolidColorBrush)FindResource("BrushUptime") :
                                 (SolidColorBrush)FindResource("TextSubtleBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRow(txtTitle, 0);
                cardInner.ControlsAdd(txtTitle);

                // 3 Bars: Download, Upload, Total
                StackPanel pnlBars = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom
                };

                double downH = stat.DownloadBytes > 0 ? Math.Max(3.0, (stat.DownloadBytes / (double)maxBytes) * maxBarH) : 0;
                double upH = stat.UploadBytes > 0 ? Math.Max(3.0, (stat.UploadBytes / (double)maxBytes) * maxBarH) : 0;
                double totalH = stat.TotalBytes > 0 ? Math.Max(3.0, (stat.TotalBytes / (double)maxBytes) * maxBarH) : 0;

                pnlBars.Children.Add(CreateBarTrack("BrushDownload", downH, 2.5, 7.5));
                pnlBars.Children.Add(CreateBarTrack("BrushUpload", upH, 2.5, 7.5));
                pnlBars.Children.Add(CreateBarTrack("BrushUptime", totalH, 0, 7.5));

                Grid.SetRow(pnlBars, 1);
                cardInner.ControlsAdd(pnlBars);

                TextBlock txtFooter = new TextBlock
                {
                    Text = stat.TotalBytes > 0 ? NetworkMonitorService.FormatBytes(stat.TotalBytes) : "-",
                    FontSize = 8.5,
                    Foreground = (SolidColorBrush)FindResource("TextMutedBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRow(txtFooter, 2);
                cardInner.ControlsAdd(txtFooter);

                card.Child = cardInner;

                card.ToolTip = string.Format(
                    "{0} ({1})\n─────────────────────────\nDownload: {2}\nUpload:   {3}\n─────────────────────────\nTotal:    {4}",
                    label, stat.Date, NetworkMonitorService.FormatBytes(stat.DownloadBytes),
                    NetworkMonitorService.FormatBytes(stat.UploadBytes), NetworkMonitorService.FormatBytes(stat.TotalBytes));

                Grid.SetColumn(card, i);
                GridNineBoxesNet.Children.Add(card);
            }

            TxtNetSpeedHeader.Text = string.Format("↑ {0} · ↓ {1}",
                NetworkMonitorService.FormatSpeed(_networkService.CurrentUploadSpeed),
                NetworkMonitorService.FormatSpeed(_networkService.CurrentDownloadSpeed));

            RefreshNetworkAppsList();
            RefreshTrafficSummaryCards();
        }

        private void RefreshTrafficSummaryCards()
        {
            if (_stats == null) return;
            DayStat today = _stats.GetOrCreateToday();

            // 1. Today
            long todayDl = today.DownloadBytes;
            long todayUl = today.UploadBytes;
            long todayTot = todayDl + todayUl;

            if (TxtTrafficTodayTotal != null) TxtTrafficTodayTotal.Text = NetworkMonitorService.FormatBytes(todayTot);
            if (TxtTrafficTodayDl != null) TxtTrafficTodayDl.Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(todayDl));
            if (TxtTrafficTodayUl != null) TxtTrafficTodayUl.Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(todayUl));

            // 2. This Month & 3. This Year
            string monthPrefix = DateTime.Today.ToString("yyyy-MM");
            string yearPrefix = DateTime.Today.ToString("yyyy");

            long monthDl = 0;
            long monthUl = 0;
            long yearDl = 0;
            long yearUl = 0;

            foreach (var kv in _stats.DailyHistory)
            {
                string dateStr = kv.Key;
                DayStat s = kv.Value;
                if (s == null) continue;

                if (dateStr.StartsWith(yearPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    yearDl += s.DownloadBytes;
                    yearUl += s.UploadBytes;

                    if (dateStr.StartsWith(monthPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        monthDl += s.DownloadBytes;
                        monthUl += s.UploadBytes;
                    }
                }
            }

            if (TxtTrafficMonthTotal != null) TxtTrafficMonthTotal.Text = NetworkMonitorService.FormatBytes(monthDl + monthUl);
            if (TxtTrafficMonthDl != null) TxtTrafficMonthDl.Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(monthDl));
            if (TxtTrafficMonthUl != null) TxtTrafficMonthUl.Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(monthUl));

            if (TxtTrafficYearTotal != null) TxtTrafficYearTotal.Text = NetworkMonitorService.FormatBytes(yearDl + yearUl);
            if (TxtTrafficYearDl != null) TxtTrafficYearDl.Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(yearDl));
            if (TxtTrafficYearUl != null) TxtTrafficYearUl.Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(yearUl));

            // 4. All-time Total
            long allDl = _stats.AllTimeDownloadBytes;
            long allUl = _stats.AllTimeUploadBytes;
            long allTot = allDl + allUl;

            if (TxtTrafficAllTimeTotal != null) TxtTrafficAllTimeTotal.Text = NetworkMonitorService.FormatBytes(allTot);
            if (TxtTrafficAllTimeDl != null) TxtTrafficAllTimeDl.Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(allDl));
            if (TxtTrafficAllTimeUl != null) TxtTrafficAllTimeUl.Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(allUl));
        }

        private Border CreateBarTrack(string brushResource, double fillHeight, double rightMargin, double width = 5.0)
        {
            Border track = new Border
            {
                Width = width,
                Height = 84,
                Background = (SolidColorBrush)FindResource("BarTrackBrush"),
                CornerRadius = new CornerRadius(1.5),
                ClipToBounds = true,
                Margin = new Thickness(0, 0, rightMargin, 0)
            };

            Border fill = new Border
            {
                Height = fillHeight,
                Background = (SolidColorBrush)FindResource(brushResource),
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(1.5)
            };

            track.Child = fill;
            return track;
        }

        // ================= ACTIVE WINDOW PROGRAMS UI =================
        // User requested: "make it record active window programs like chrome, file explorer, vlc player etc.
        // make sure to record program name not tab name else chrome will have many windows based on tab name.
        // give this also a bar like thing just like keyboard and mouse with 5 bar will be there for top 5 active windows.
        // here do not show max and min but give me a detailed box down there which save overall a program used time for all programs."
        private void RefreshActiveProgramsUi()
        {
            DayStat today = _stats.GetOrCreateToday();

            // 1. Top 10 programs for today
            PnlTop5Apps.Children.Clear();
            var sortedToday = new List<KeyValuePair<string, long>>(today.AppDurations);
            sortedToday.Sort((a, b) => b.Value.CompareTo(a.Value));

            long maxSecs = sortedToday.Count > 0 ? sortedToday[0].Value : 1;
            int countTop = Math.Min(10, sortedToday.Count);

            string[] barColors = new string[] {
                "#35caa4", "#38bdf8", "#a855f7", "#f59e0b", "#ec4899",
                "#10b981", "#6366f1", "#f97316", "#06b6d4", "#e11d48"
            };

            if (countTop == 0)
            {
                PnlTop5Apps.Children.Add(new TextBlock { Text = "No program activity recorded yet today.", Foreground = (SolidColorBrush)FindResource("TextMutedBrush"), FontSize = 12 });
            }
            else
            {
                for (int i = 0; i < countTop; i++)
                {
                    var kv = sortedToday[i];
                    double pct = (double)kv.Value / maxSecs;

                    Grid row = new Grid { Margin = new Thickness(0, 3, 0, 5) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

                    TextBlock txtName = new TextBlock
                    {
                        Text = string.Format("{0}. {1}", i + 1, kv.Key),
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(txtName, 0);
                    row.Children.Add(txtName);

                    Border barContainer = new Border
                    {
                        Height = 12,
                        Background = (SolidColorBrush)FindResource("BarTrackBrush"),
                        CornerRadius = new CornerRadius(3),
                        ClipToBounds = true,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 0, 8, 0)
                    };
                    Border barFill = new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Background = (Brush)new BrushConverter().ConvertFromString(barColors[i % barColors.Length]),
                        CornerRadius = new CornerRadius(3),
                        Width = Math.Max(6, pct * 400.0)
                    };
                    barContainer.Child = barFill;
                    Grid.SetColumn(barContainer, 1);
                    row.Children.Add(barContainer);

                    TextBlock txtTime = new TextBlock
                    {
                        Text = ActiveWindowService.FormatDuration(kv.Value),
                        Foreground = (SolidColorBrush)FindResource("TextMutedBrush"),
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(txtTime, 2);
                    row.Children.Add(txtTime);

                    PnlTop5Apps.Children.Add(row);
                }
            }

            // 2. All programs detailed list
            RefreshAllProgramsList();
        }

        private void RefreshAllProgramsList()
        {
            PnlAllAppsList.Children.Clear();
            string filter = TxtFilterApps != null ? TxtFilterApps.Text.Trim().ToLowerInvariant() : "";

            var allApps = new List<KeyValuePair<string, long>>(_stats.AllTimeAppDurations);
            allApps.Sort((a, b) => b.Value.CompareTo(a.Value));

            DayStat today = _stats.GetOrCreateToday();

            foreach (var kv in allApps)
            {
                if (!string.IsNullOrEmpty(filter) && !kv.Key.ToLowerInvariant().Contains(filter)) continue;

                long todayTime = today.AppDurations.ContainsKey(kv.Key) ? today.AppDurations[kv.Key] : 0;

                Grid row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });

                TextBlock txtName = new TextBlock { Text = kv.Key, Foreground = Brushes.White, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(txtName, 0);
                row.Children.Add(txtName);

                TextBlock txtToday = new TextBlock { Text = string.Format("Today: {0}", ActiveWindowService.FormatDuration(todayTime)), Foreground = (SolidColorBrush)FindResource("BrushKeysAlpha"), FontSize = 12 };
                Grid.SetColumn(txtToday, 1);
                row.Children.Add(txtToday);

                TextBlock txtAllTime = new TextBlock { Text = string.Format("Total: {0}", ActiveWindowService.FormatDuration(kv.Value)), Foreground = (SolidColorBrush)FindResource("TextMutedBrush"), FontSize = 12 };
                Grid.SetColumn(txtAllTime, 2);
                row.Children.Add(txtAllTime);

                PnlAllAppsList.Children.Add(row);
            }
        }

        private void RefreshNetworkAppsList()
        {
            PnlNetworkAppsList.Children.Clear();
            DayStat today = _stats.GetOrCreateToday();

            var appList = new List<string>();
            foreach (var k in today.AppDownloads.Keys) if (!appList.Contains(k)) appList.Add(k);
            foreach (var k in today.AppUploads.Keys) if (!appList.Contains(k)) appList.Add(k);

            appList.Sort((a, b) =>
            {
                long totalA = (today.AppDownloads.ContainsKey(a) ? today.AppDownloads[a] : 0) + (today.AppUploads.ContainsKey(a) ? today.AppUploads[a] : 0);
                long totalB = (today.AppDownloads.ContainsKey(b) ? today.AppDownloads[b] : 0) + (today.AppUploads.ContainsKey(b) ? today.AppUploads[b] : 0);
                return totalB.CompareTo(totalA);
            });

            if (appList.Count == 0)
            {
                PnlNetworkAppsList.Children.Add(new TextBlock { Text = "No per-process Internet data transfer recorded yet.", Foreground = (SolidColorBrush)FindResource("TextMutedBrush"), FontSize = 12 });
                return;
            }

            foreach (string app in appList)
            {
                long dl = today.AppDownloads.ContainsKey(app) ? today.AppDownloads[app] : 0;
                long ul = today.AppUploads.ContainsKey(app) ? today.AppUploads[app] : 0;
                long tot = dl + ul;

                Grid row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });

                TextBlock txtName = new TextBlock { Text = app, Foreground = Brushes.White, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(txtName, 0);
                row.Children.Add(txtName);

                TextBlock txtDl = new TextBlock { Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(dl)), Foreground = (SolidColorBrush)FindResource("BrushDownload"), FontSize = 12 };
                Grid.SetColumn(txtDl, 1);
                row.Children.Add(txtDl);

                TextBlock txtUl = new TextBlock { Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(ul)), Foreground = (SolidColorBrush)FindResource("BrushUpload"), FontSize = 12 };
                Grid.SetColumn(txtUl, 2);
                row.Children.Add(txtUl);

                TextBlock txtTot = new TextBlock { Text = string.Format("Total: {0}", NetworkMonitorService.FormatBytes(tot)), Foreground = (SolidColorBrush)FindResource("BrushUptime"), FontSize = 12 };
                Grid.SetColumn(txtTot, 3);
                row.Children.Add(txtTot);

                PnlNetworkAppsList.Children.Add(row);
            }
        }

        // ================= OVERLAY CONFIGURATION SYNC =================
        private void LoadOverlaySettingsUi()
        {
            if (_stats.Overlay == null) _stats.Overlay = new OverlayConfig();
            var o = _stats.Overlay;

            if (ChkEnableOverlay != null) ChkEnableOverlay.IsChecked = o.ShowOverlay;
            if (ChkPinToTaskbar != null) ChkPinToTaskbar.IsChecked = o.IsPinnedToTaskbar;
            if (ChkShowCpu != null) ChkShowCpu.IsChecked = o.ShowCpu;
            if (ChkShowRam != null) ChkShowRam.IsChecked = o.ShowRam;
            if (ChkShowUpload != null) ChkShowUpload.IsChecked = o.ShowUpload;
            if (ChkShowDownload != null) ChkShowDownload.IsChecked = o.ShowDownload;

            if (CmbFontFamily != null)
            {
                CmbFontFamily.SelectionChanged -= CmbFontFamily_SelectionChanged;
                if (!string.IsNullOrEmpty(o.FontFamily))
                {
                    foreach (var it in CmbFontFamily.Items)
                    {
                        ComboBoxItem cbi = it as ComboBoxItem;
                        if (cbi != null && cbi.Content != null &&
                            string.Equals(cbi.Content.ToString(), o.FontFamily, StringComparison.OrdinalIgnoreCase))
                        {
                            cbi.IsSelected = true;
                            break;
                        }
                    }
                }
                CmbFontFamily.SelectionChanged += CmbFontFamily_SelectionChanged;
            }

            if (SliderFontSize != null)
            {
                SliderFontSize.ValueChanged -= SliderFontSize_ValueChanged;
                SliderFontSize.Value = o.FontSize > 0 ? o.FontSize : 10;
                SliderFontSize.ValueChanged += SliderFontSize_ValueChanged;
            }

            if (TxtFontSizeLabel != null)
            {
                TxtFontSizeLabel.Text = string.Format("{0:F0} pt", o.FontSize > 0 ? o.FontSize : 10);
            }

            UpdateColorChipsUi();

            if (BtnLockOverlay != null)
            {
                BtnLockOverlay.Content = o.IsLocked ? "Unlock Position" : "Lock Position";
            }
        }

        private void OverlaySettingChanged(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _stats == null) return;
            if (_stats.Overlay == null) _stats.Overlay = new OverlayConfig();
            var o = _stats.Overlay;

            if (ChkEnableOverlay != null) o.ShowOverlay = ChkEnableOverlay.IsChecked == true;
            if (ChkPinToTaskbar != null) o.IsPinnedToTaskbar = ChkPinToTaskbar.IsChecked == true;
            if (ChkShowCpu != null) o.ShowCpu = ChkShowCpu.IsChecked == true;
            if (ChkShowRam != null) o.ShowRam = ChkShowRam.IsChecked == true;
            if (ChkShowUpload != null) o.ShowUpload = ChkShowUpload.IsChecked == true;
            if (ChkShowDownload != null) o.ShowDownload = ChkShowDownload.IsChecked == true;

            _isDirty = true;
            if (_overlayWindow != null) _overlayWindow.ApplyConfig();
        }

        private void CmbFontFamily_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _stats == null || _stats.Overlay == null) return;
            ComboBox cb = sender as ComboBox ?? CmbFontFamily;
            if (cb == null) return;
            ComboBoxItem item = cb.SelectedItem as ComboBoxItem;
            if (item != null && item.Content != null)
            {
                _stats.Overlay.FontFamily = item.Content.ToString();
                _isDirty = true;
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void SliderFontSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtFontSizeLabel != null) TxtFontSizeLabel.Text = string.Format("{0:F0} pt", e.NewValue);
            if (_isInitializing || _stats == null || _stats.Overlay == null) return;
            _stats.Overlay.FontSize = e.NewValue;
            _isDirty = true;
            if (_overlayWindow != null) _overlayWindow.ApplyConfig();
        }

        private void UpdateColorChipsUi()
        {
            if (_stats == null || _stats.Overlay == null) return;
            try
            {
                BrushConverter bc = new BrushConverter();
                if (RectColorCpu != null && !string.IsNullOrEmpty(_stats.Overlay.ColorCpu))
                    RectColorCpu.Background = (Brush)bc.ConvertFromString(_stats.Overlay.ColorCpu);
                if (RectColorRam != null && !string.IsNullOrEmpty(_stats.Overlay.ColorRam))
                    RectColorRam.Background = (Brush)bc.ConvertFromString(_stats.Overlay.ColorRam);
                if (RectColorUpload != null && !string.IsNullOrEmpty(_stats.Overlay.ColorUpload))
                    RectColorUpload.Background = (Brush)bc.ConvertFromString(_stats.Overlay.ColorUpload);
                if (RectColorDownload != null && !string.IsNullOrEmpty(_stats.Overlay.ColorDownload))
                    RectColorDownload.Background = (Brush)bc.ConvertFromString(_stats.Overlay.ColorDownload);
            }
            catch { }
        }

        private string ShowColorPickerDialog(string currentHex)
        {
            try
            {
                using (Forms.ColorDialog cd = new Forms.ColorDialog())
                {
                    cd.AllowFullOpen = true;
                    cd.FullOpen = true;
                    cd.AnyColor = true;
                    if (!string.IsNullOrEmpty(currentHex))
                    {
                        try
                        {
                            System.Drawing.Color c = System.Drawing.ColorTranslator.FromHtml(currentHex);
                            cd.Color = c;
                        }
                        catch { }
                    }

                    if (cd.ShowDialog() == Forms.DialogResult.OK)
                    {
                        return string.Format("#{0:X2}{1:X2}{2:X2}", cd.Color.R, cd.Color.G, cd.Color.B);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("ColorDialog error: " + ex.Message);
            }
            return null;
        }

        private void PickCpuColor()
        {
            if (_stats == null || _stats.Overlay == null) return;
            string hex = ShowColorPickerDialog(_stats.Overlay.ColorCpu);
            if (!string.IsNullOrEmpty(hex))
            {
                _stats.Overlay.ColorCpu = hex;
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickColorCpu_Click(object sender, RoutedEventArgs e) { PickCpuColor(); }
        private void PickColorCpu_Click(object sender, MouseButtonEventArgs e) { PickCpuColor(); }

        private void QuickColorCpu_Click(object sender, RoutedEventArgs e)
        {
            if (_stats == null || _stats.Overlay == null) return;
            var btn = sender as Button;
            if (btn != null && btn.Tag != null)
            {
                _stats.Overlay.ColorCpu = btn.Tag.ToString();
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickRamColor()
        {
            if (_stats == null || _stats.Overlay == null) return;
            string hex = ShowColorPickerDialog(_stats.Overlay.ColorRam);
            if (!string.IsNullOrEmpty(hex))
            {
                _stats.Overlay.ColorRam = hex;
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickColorRam_Click(object sender, RoutedEventArgs e) { PickRamColor(); }
        private void PickColorRam_Click(object sender, MouseButtonEventArgs e) { PickRamColor(); }

        private void QuickColorRam_Click(object sender, RoutedEventArgs e)
        {
            if (_stats == null || _stats.Overlay == null) return;
            var btn = sender as Button;
            if (btn != null && btn.Tag != null)
            {
                _stats.Overlay.ColorRam = btn.Tag.ToString();
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickUploadColor()
        {
            if (_stats == null || _stats.Overlay == null) return;
            string hex = ShowColorPickerDialog(_stats.Overlay.ColorUpload);
            if (!string.IsNullOrEmpty(hex))
            {
                _stats.Overlay.ColorUpload = hex;
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickColorUpload_Click(object sender, RoutedEventArgs e) { PickUploadColor(); }
        private void PickColorUpload_Click(object sender, MouseButtonEventArgs e) { PickUploadColor(); }

        private void QuickColorUpload_Click(object sender, RoutedEventArgs e)
        {
            if (_stats == null || _stats.Overlay == null) return;
            var btn = sender as Button;
            if (btn != null && btn.Tag != null)
            {
                _stats.Overlay.ColorUpload = btn.Tag.ToString();
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickDownloadColor()
        {
            if (_stats == null || _stats.Overlay == null) return;
            string hex = ShowColorPickerDialog(_stats.Overlay.ColorDownload);
            if (!string.IsNullOrEmpty(hex))
            {
                _stats.Overlay.ColorDownload = hex;
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void PickColorDownload_Click(object sender, RoutedEventArgs e) { PickDownloadColor(); }
        private void PickColorDownload_Click(object sender, MouseButtonEventArgs e) { PickDownloadColor(); }

        private void QuickColorDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_stats == null || _stats.Overlay == null) return;
            var btn = sender as Button;
            if (btn != null && btn.Tag != null)
            {
                _stats.Overlay.ColorDownload = btn.Tag.ToString();
                _isDirty = true;
                UpdateColorChipsUi();
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        private void BtnDockOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (_overlayWindow != null) _overlayWindow.DockToTaskbar();
        }

        private void BtnToggleLockOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (_stats != null && _stats.Overlay != null)
            {
                _stats.Overlay.IsLocked = !_stats.Overlay.IsLocked;
                BtnLockOverlay.Content = _stats.Overlay.IsLocked ? "Unlock Position" : "Lock Position";
                _isDirty = true;
                if (_overlayWindow != null) _overlayWindow.ApplyConfig();
            }
        }

        // ================= NAVIGATION TABS =================
        private void TabBtn_Click(object sender, RoutedEventArgs e)
        {
            ViewMouseKeyboard.Visibility = TabBtnMk.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewActivePrograms.Visibility = TabBtnApps.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewNetworkData.Visibility = TabBtnNet.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewOverlaySettings.Visibility = TabBtnOverlay.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            if (ViewMouseKeyboard.Visibility == Visibility.Visible) RefreshMkBoxes();
            if (ViewActivePrograms.Visibility == Visibility.Visible) RefreshActiveProgramsUi();
            if (ViewNetworkData.Visibility == Visibility.Visible) RefreshNetworkBoxes();
        }

        private void TxtFilterApps_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializing || _stats == null) return;
            RefreshAllProgramsList();
        }

        private static string FormatDistance(double meters)
        {
            return string.Format("{0:N1} m", meters);
        }

        // ================= TRAY & WINDOW LIFECYCLE =================
        private void InitTrayIcon()
        {
            _notifyIcon = new Forms.NotifyIcon();
            _notifyIcon.Text = "System Recorder";

            try
            {
                var appIco = AppIconHelper.GetAppIcon();
                if (appIco != null)
                {
                    _notifyIcon.Icon = appIco;
                }
                else
                {
                    string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
                    if (File.Exists(iconPath)) _notifyIcon.Icon = new DrawingIcon(iconPath);
                    else _notifyIcon.Icon = DrawingSystemIcons.Application;
                }
            }
            catch { _notifyIcon.Icon = DrawingSystemIcons.Application; }

            Forms.ContextMenu menu = new Forms.ContextMenu();
            menu.MenuItems.Add(new Forms.MenuItem("Open System Recorder", delegate(object s, EventArgs e) { ShowWindow(); }));
            menu.MenuItems.Add(new Forms.MenuItem("Dock Taskbar Overlay", delegate(object s, EventArgs e) { if (_overlayWindow != null) _overlayWindow.DockToTaskbar(); }));
            menu.MenuItems.Add("-");
            menu.MenuItems.Add(new Forms.MenuItem("Exit", delegate(object s, EventArgs e) { ExitApplication(); }));

            _notifyIcon.ContextMenu = menu;
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate(object s, EventArgs e) { ShowWindow(); };
            _notifyIcon.Click += delegate(object s, EventArgs e)
            {
                var me = e as Forms.MouseEventArgs;
                if (me != null && me.Button == Forms.MouseButtons.Left) ShowWindow();
            };
        }

        public void ShowWindow()
        {
            ShowInTaskbar = true;
            Visibility = Visibility.Visible;
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Focus();
            RefreshUi();
        }

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) DragMove();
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
                _notifyIcon.ShowBalloonTip(1500, "System Recorder", "Running in the tray. Double-click tray icon or taskbar overlay to restore.", Forms.ToolTipIcon.Info);
            }
        }

        private void BtnGear_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = SettingsOverlay.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SettingsOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource == SettingsOverlay) SettingsOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnRestartKeys_Click(object sender, RoutedEventArgs e)
        {
            _pendingResetType = "keys";
            TxtConfirmTitle.Text = "Restart Key Count?";
            TxtConfirmMessage.Text = "Reset all keystroke counts to 0? This cannot be undone.";
            ConfirmModal.Visibility = Visibility.Visible;
        }

        private void BtnRestartClicks_Click(object sender, RoutedEventArgs e)
        {
            _pendingResetType = "clicks";
            TxtConfirmTitle.Text = "Restart Click Count?";
            TxtConfirmMessage.Text = "Reset all mouse click counts to 0? This cannot be undone.";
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
            if (IndicatorStartup != null) IndicatorStartup.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (TxtStartupLabel != null) TxtStartupLabel.Foreground = isEnabled ? (SolidColorBrush)FindResource("BrushKeysAlpha") : (SolidColorBrush)FindResource("TextMutedBrush");
            if (TxtStartupStatus != null) TxtStartupStatus.Text = isEnabled ? "On" : "Off";
        }

        private void BtnSetupShortcuts_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            InstallerWindow installer = new InstallerWindow();
            installer.Owner = this;
            installer.ShowDialog();
        }

        private void BtnExportData_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            try
            {
                var sfd = new Forms.SaveFileDialog();
                sfd.Title = "Export System Recorder Backup";
                sfd.Filter = "System Recorder Backup (*.json)|*.json|All Files (*.*)|*.*";
                sfd.FileName = string.Format("SystemRecorder_Backup_{0:yyyyMMdd_HHmm}.json", DateTime.Now);
                sfd.InitialDirectory = _storageService.DataDirectory;

                if (sfd.ShowDialog() == Forms.DialogResult.OK)
                {
                    bool ok = _storageService.ExportBackup(_stats, sfd.FileName);
                    if (ok)
                    {
                        Forms.MessageBox.Show(
                            string.Format("Backup successfully exported to:\n\n{0}", sfd.FileName),
                            "System Recorder Backup",
                            Forms.MessageBoxButtons.OK,
                            Forms.MessageBoxIcon.Information);
                    }
                    else
                    {
                        Forms.MessageBox.Show("Failed to export backup. Please check folder permissions.", "Export Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
                    }
                }
            }
            catch (Exception ex)
            {
                Forms.MessageBox.Show("Export failed: " + ex.Message, "Export Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
            }
        }

        private void BtnImportData_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            try
            {
                var ofd = new Forms.OpenFileDialog();
                ofd.Title = "Import System Recorder Backup";
                ofd.Filter = "System Recorder Backup (*.json)|*.json|All Files (*.*)|*.*";
                ofd.InitialDirectory = _storageService.DataDirectory;

                if (ofd.ShowDialog() == Forms.DialogResult.OK)
                {
                    var result = Forms.MessageBox.Show(
                        "Are you sure you want to restore data from this backup file?\n\nThis will restore all recorded days, keys, mouse clicks, and network data.",
                        "Confirm Data Restore",
                        Forms.MessageBoxButtons.YesNo,
                        Forms.MessageBoxIcon.Question);

                    if (result == Forms.DialogResult.Yes)
                    {
                        var imported = _storageService.ImportBackup(ofd.FileName);
                        if (imported != null)
                        {
                            _stats = imported;
                            _isDirty = true;
                            _storageService.Save(_stats);

                            RefreshUi();
                            RefreshMkBoxes();
                            RefreshNetworkBoxes();
                            RefreshActiveProgramsUi();
                            RefreshTrafficSummaryCards();
                            LoadOverlaySettingsUi();
                            if (_overlayWindow != null) _overlayWindow.ApplyConfig();

                            Forms.MessageBox.Show("Backup successfully imported and all statistics restored!", "System Recorder", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Information);
                        }
                        else
                        {
                            Forms.MessageBox.Show("Could not read backup file. Please ensure it is a valid System Recorder JSON backup.", "Import Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Forms.MessageBox.Show("Import failed: " + ex.Message, "Import Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
            }
        }

        private void BtnOpenDataFolder_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            try
            {
                if (Directory.Exists(_storageService.DataDirectory))
                {
                    System.Diagnostics.Process.Start("explorer.exe", _storageService.DataDirectory);
                }
            }
            catch (Exception ex)
            {
                Forms.MessageBox.Show("Could not open folder: " + ex.Message, "Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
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
            if (_secondTimer != null) _secondTimer.Stop();
            if (_autoSaveTimer != null) _autoSaveTimer.Stop();
            if (_hookService != null) _hookService.Dispose();

            if (_overlayWindow != null)
            {
                _overlayWindow.Close();
                _overlayWindow = null;
            }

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

    internal static class ControlExtensions
    {
        public static void ControlsAdd(this Grid grid, UIElement element)
        {
            grid.Children.Add(element);
        }
    }
}
