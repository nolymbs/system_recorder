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
        private readonly SyncService _syncService;
        private readonly ScreenshotService _screenshotService;
        private TaskbarOverlayWindow _overlayWindow;

        private StatsData _stats;
        private DispatcherTimer _uiTimer;
        private DispatcherTimer _secondTimer;
        private DispatcherTimer _autoSaveTimer;
        private DispatcherTimer _syncTimer;
        private DispatcherTimer _screenshotCaptureTimer;
        private DispatcherTimer _startupRemoteInitTimer;
        private DispatcherTimer _remoteConfigTimer;

        private bool _isDirty = false;
        private bool _isExplicitExit = false;
        private bool _isInitializing = true;
        private Forms.NotifyIcon _notifyIcon;
        private string _pendingResetType = null;
        private readonly bool _startMinimized;
        private readonly Random _syncRng = new Random();
        private int _isFastSamplingBg = 0;
        private int _isProcSamplingBg = 0;
        private int _isCapturingScreenshot = 0;
        private int _isUploadingScreenshots = 0;
        private long _pendingProcRx = 0;
        private long _pendingProcTx = 0;
        private int _uiSlowRefreshCounter = 0;
        private string _lastActiveProc = "Desktop / Idle";
        private double _lastCpuPercent = 0;
        private double _lastRamPercent = 0;
        private double _lastUpSpeed = 0;
        private double _lastDownSpeed = 0;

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
            _syncService = new SyncService();
            _screenshotService = new ScreenshotService();

            try
            {
                Microsoft.Win32.SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
            }
            catch { }

            InitTrayIcon();
            InitUptime();
            InitOverlay();
            InitTimers();

            // Sync startup status with registry (company custom-server installs enforce Start with Windows ON)
            if (_stats.SyncConfig == null) _stats.SyncConfig = new ServerSyncConfig();
            _stats.SyncConfig.SyncEnabled = true;

            bool isRegistered = StartupService.IsStartupEnabled();
            string lockSalt, lockHash;
            if (AdminAuthService.IsCustomServerLockEnabled(_stats, out lockSalt, out lockHash))
            {
                if (!isRegistered)
                {
                    StartupService.SetStartup(true);
                    isRegistered = true;
                }
            }
            _stats.StartWithWindows = isRegistered;
            UpdateStartupUi(isRegistered);
            UpdateSyncUi();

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
                long delta = bootTodaySecs - today.UptimeSeconds;
                today.UptimeSeconds = bootTodaySecs;
                _stats.AllTimeUptimeSeconds += delta;
                _isDirty = true;
            }
            long beforeReconcile = _stats.AllTimeUptimeSeconds;
            _stats.ReconcileTotalUptime();
            if (_stats.AllTimeUptimeSeconds != beforeReconcile)
            {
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

            // Auto-save timer (every 10s if dirty) - disk I/O offloaded off UI thread
            _autoSaveTimer = new DispatcherTimer();
            _autoSaveTimer.Interval = TimeSpan.FromSeconds(10);
            _autoSaveTimer.Tick += (s, e) =>
            {
                if (_isDirty && !_isExplicitExit)
                {
                    _isDirty = false;
                    try
                    {
                        string snapshotJson = _storageService.SerializeData(_stats);
                        if (!string.IsNullOrEmpty(snapshotJson))
                        {
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate(object state)
                            {
                                _storageService.WriteJsonSnapshot((string)state);
                            }, snapshotJson);
                        }
                    }
                    catch { }
                }
            };
            _autoSaveTimer.Start();

            // Background server sync timer: runs randomly once every 60 to 120 minutes
            _syncTimer = new DispatcherTimer();
            _syncTimer.Interval = ComputeInitialSyncDelay();
            _syncTimer.Tick += (s, e) =>
            {
                _syncTimer.Interval = SyncService.GetRandomSyncInterval(_syncRng);
                PerformBackgroundSync(null);
            };
            _syncTimer.Start();

            // Background screenshot capture timer (default every 5 minutes, 30% lossy JPG)
            int shotMins = ScreenshotService.ClampIntervalMinutes(
                (_stats != null && _stats.SyncConfig != null) ? _stats.SyncConfig.ScreenshotIntervalMinutes : 5);
            _screenshotCaptureTimer = new DispatcherTimer();
            _screenshotCaptureTimer.Interval = TimeSpan.FromMinutes(shotMins);
            _screenshotCaptureTimer.Tick += (s, e) => TriggerScreenshotCapture();
            _screenshotCaptureTimer.Start();

            // Startup remote config fetch (lights up LIVE indicator quickly); screenshots upload with sync data (random 60-120m)
            _startupRemoteInitTimer = new DispatcherTimer();
            _startupRemoteInitTimer.Interval = TimeSpan.FromSeconds(2);
            _startupRemoteInitTimer.Tick += (s, e) =>
            {
                _startupRemoteInitTimer.Stop();
                FetchRemoteClientConfig();
            };
            _startupRemoteInitTimer.Start();

            // Periodic background connectivity & policy refresh (retries every 20s while OFFLINE, then every 3m)
            _remoteConfigTimer = new DispatcherTimer();
            _remoteConfigTimer.Interval = TimeSpan.FromSeconds(20);
            _remoteConfigTimer.Tick += (s, e) => FetchRemoteClientConfig();
            _remoteConfigTimer.Start();
        }

        private void SystemEvents_SessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock && _networkService != null)
            {
                _networkService.InvalidateNicCache();
            }
        }

        private void FetchRemoteClientConfig()
        {
            try
            {
                if (_stats == null || _stats.SyncConfig == null || _syncService == null) return;
                if (_stats.UserProfile == null) _stats.UserProfile = new UserProfileConfig();
                _stats.UserProfile.EnsureDefaults();
                string devId = _stats.UserProfile.DeviceId;
                string instUser = _stats.UserProfile.Username ?? "";
                string winUser = _stats.UserProfile.WindowsUsername ?? "";
                string mach = _stats.UserProfile.MachineName ?? "";
                var urls = SyncService.ResolveTargetUrls(_stats.SyncConfig);
                _syncService.FetchAllClientConfigsAsync(devId, instUser, winUser, mach, urls, ApplyRemotePolicyFromWorker);
            }
            catch { }
        }

        private void UpdateBackendConnectionIndicator(RemoteClientPolicy policy)
        {
            try
            {
                if (BackendStatusDot == null || TxtBackendDotLabel == null || BackendIndicatorPill == null) return;

                bool online = policy != null && policy.Online;
                bool activeAny = online && policy.AcceptData && (policy.AcceptTracking || policy.AcceptScreenshots);

                if (activeAny)
                {
                    var greenBrush = (SolidColorBrush)new BrushConverter().ConvertFromString("#22c55e");
                    BackendStatusDot.Fill = greenBrush;
                    TxtBackendDotLabel.Foreground = greenBrush;
                    TxtBackendDotLabel.Text = "LIVE";

                    var pulse = new System.Windows.Media.Animation.DoubleAnimation(
                        1.0, 0.25, new Duration(TimeSpan.FromMilliseconds(750)));
                    pulse.AutoReverse = true;
                    pulse.RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever;
                    BackendStatusDot.BeginAnimation(UIElement.OpacityProperty, pulse);

                    int shotInt = (_stats != null && _stats.SyncConfig != null) ? _stats.SyncConfig.ScreenshotIntervalMinutes : 5;
                    int shotQual = (_stats != null && _stats.SyncConfig != null) ? _stats.SyncConfig.ScreenshotQuality : 30;
                    string trackTxt = policy.AcceptTracking ? "Active" : "Paused";
                    string shotTxt = policy.AcceptScreenshots
                        ? string.Format("Active ({0}m, {1}%)", shotInt, shotQual)
                        : "Paused";
                    BackendIndicatorPill.ToolTip = string.Format("Backend Connected · Sync: {0} · Screenshots: {1}", trackTxt, shotTxt);
                }
                else if (online)
                {
                    var amberBrush = (SolidColorBrush)new BrushConverter().ConvertFromString("#f59e0b");
                    BackendStatusDot.BeginAnimation(UIElement.OpacityProperty, null);
                    BackendStatusDot.Opacity = 1.0;
                    BackendStatusDot.Fill = amberBrush;
                    TxtBackendDotLabel.Foreground = amberBrush;
                    TxtBackendDotLabel.Text = "PAUSED";
                    BackendIndicatorPill.ToolTip = "Connected to backend · Telemetry & Screenshots paused by server policy";
                }
                else
                {
                    var mutedBrush = (SolidColorBrush)new BrushConverter().ConvertFromString("#686f7a");
                    BackendStatusDot.BeginAnimation(UIElement.OpacityProperty, null);
                    BackendStatusDot.Opacity = 1.0;
                    BackendStatusDot.Fill = mutedBrush;
                    TxtBackendDotLabel.Foreground = mutedBrush;
                    TxtBackendDotLabel.Text = "OFFLINE";
                    BackendIndicatorPill.ToolTip = "Backend offline / waiting to connect";
                }
            }
            catch { }
        }

        private void ApplyRemotePolicyFromWorker(RemoteClientPolicy policy)
        {
            if (_isExplicitExit) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    if (_isExplicitExit || _stats == null) return;
                    if (_stats.SyncConfig == null) _stats.SyncConfig = new ServerSyncConfig();

                    bool changed = false;
                    if (policy != null)
                    {
                        if (_stats.SyncConfig.RemoteAcceptData != policy.AcceptData)
                        {
                            _stats.SyncConfig.RemoteAcceptData = policy.AcceptData;
                            changed = true;
                        }
                        if (_stats.SyncConfig.RemoteAcceptTracking != policy.AcceptTracking)
                        {
                            _stats.SyncConfig.RemoteAcceptTracking = policy.AcceptTracking;
                            changed = true;
                        }
                        if (_stats.SyncConfig.RemoteAcceptScreenshots != policy.AcceptScreenshots)
                        {
                            _stats.SyncConfig.RemoteAcceptScreenshots = policy.AcceptScreenshots;
                            changed = true;
                        }
                        if (policy.ScreenshotIntervalMinutes >= 1 && policy.ScreenshotIntervalMinutes <= 1440 &&
                            _stats.SyncConfig.ScreenshotIntervalMinutes != policy.ScreenshotIntervalMinutes)
                        {
                            _stats.SyncConfig.ScreenshotIntervalMinutes = policy.ScreenshotIntervalMinutes;
                            if (_screenshotCaptureTimer != null)
                            {
                                _screenshotCaptureTimer.Stop();
                                _screenshotCaptureTimer.Interval = TimeSpan.FromMinutes(policy.ScreenshotIntervalMinutes);
                                _screenshotCaptureTimer.Start();
                            }
                            changed = true;
                        }
                        if (policy.ScreenshotQuality >= 5 && policy.ScreenshotQuality <= 100 &&
                            _stats.SyncConfig.ScreenshotQuality != policy.ScreenshotQuality)
                        {
                            _stats.SyncConfig.ScreenshotQuality = policy.ScreenshotQuality;
                            changed = true;
                        }
                    }

                    if (changed) _isDirty = true;
                    UpdateBackendConnectionIndicator(policy);

                    if (_remoteConfigTimer != null)
                    {
                        TimeSpan desiredInterval = (policy != null && policy.Online)
                            ? TimeSpan.FromMinutes(3)
                            : TimeSpan.FromSeconds(20);
                        if (_remoteConfigTimer.Interval != desiredInterval)
                        {
                            _remoteConfigTimer.Interval = desiredInterval;
                        }
                    }
                }));
            }
            catch { }
        }

        private void TriggerScreenshotCapture()
        {
            if (_isExplicitExit || _screenshotService == null || _stats == null) return;
            if (_stats.SyncConfig != null && (!_stats.SyncConfig.RemoteAcceptData || !_stats.SyncConfig.RemoteAcceptScreenshots))
                return;
            if (System.Threading.Interlocked.CompareExchange(ref _isCapturingScreenshot, 1, 0) != 0) return;

            int quality = ScreenshotService.ClampQuality(
                _stats.SyncConfig != null ? _stats.SyncConfig.ScreenshotQuality : 30);

            System.Threading.ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    _screenshotService.CaptureScreenJpeg(quality);
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _isCapturingScreenshot, 0);
                }
            });
        }

        private void TriggerScreenshotUpload()
        {
            if (_isExplicitExit || _screenshotService == null || _stats == null) return;
            if (_stats.SyncConfig != null && (!_stats.SyncConfig.RemoteAcceptData || !_stats.SyncConfig.RemoteAcceptScreenshots))
                return;
            if (System.Threading.Interlocked.CompareExchange(ref _isUploadingScreenshots, 1, 0) != 0) return;

            if (_stats.UserProfile == null) _stats.UserProfile = new UserProfileConfig();
            _stats.UserProfile.EnsureDefaults();
            string deviceId = _stats.UserProfile.DeviceId;
            string transitPw = (_stats.SyncConfig != null && !string.IsNullOrEmpty(_stats.SyncConfig.TransitEncryptionPassword))
                ? _stats.SyncConfig.TransitEncryptionPassword
                : ServerSyncConfig.DefaultTransitPassword;
            var urls = SyncService.ResolveTargetUrls(_stats.SyncConfig);

            System.Threading.ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    int uploaded;
                    RemoteClientPolicy pol;
                    if (_screenshotService.UploadPendingBatch(deviceId, urls, _syncService, transitPw, out uploaded, out pol))
                    {
                        if (uploaded > 0)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate()
                            {
                                if (_stats != null && _stats.SyncConfig != null)
                                {
                                    _stats.SyncConfig.LastScreenshotUploadUtc = DateTime.UtcNow.ToString("o");
                                    _isDirty = true;
                                }
                            }));
                        }
                        ApplyRemotePolicyFromWorker(_syncService != null ? _syncService.GetCombinedSnapshotPolicy() : pol);
                    }
                    else if (_syncService != null)
                    {
                        ApplyRemotePolicyFromWorker(_syncService.GetCombinedSnapshotPolicy());
                    }
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _isUploadingScreenshots, 0);
                }
            });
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

        private TimeSpan ComputeInitialSyncDelay()
        {
            try
            {
                if (_stats != null && _stats.SyncConfig != null && !string.IsNullOrEmpty(_stats.SyncConfig.LastSyncUtc))
                {
                    DateTime lastSync;
                    if (DateTime.TryParse(
                        _stats.SyncConfig.LastSyncUtc,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out lastSync))
                    {
                        TimeSpan targetWindow = SyncService.GetRandomSyncInterval(_syncRng);
                        double elapsedSecs = (DateTime.UtcNow - lastSync.ToUniversalTime()).TotalSeconds;
                        if (elapsedSecs < 0) elapsedSecs = 0;
                        double remainingSecs = targetWindow.TotalSeconds - elapsedSecs;
                        if (remainingSecs < 15) remainingSecs = 15;
                        return TimeSpan.FromSeconds(remainingSecs);
                    }
                }
            }
            catch { }

            return TimeSpan.FromSeconds(15);
        }

        private void SecondTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                DayStat today = _stats.GetOrCreateToday();

                // 1. System Uptime (lightweight integer/GetTickCount64 update)
                try
                {
                    long bootTodaySecs = UptimeService.GetCurrentSessionUptimeSecondsToday();
                    long prevTodayUptime = today.UptimeSeconds;
                    long nextTodayUptime = (prevTodayUptime < bootTodaySecs)
                        ? bootTodaySecs
                        : Math.Min(86400, prevTodayUptime + 1);
                    long uptimeDelta = Math.Max(0, nextTodayUptime - prevTodayUptime);
                    today.UptimeSeconds = nextTodayUptime;
                    if (uptimeDelta > 0)
                    {
                        _stats.AllTimeUptimeSeconds += uptimeDelta;
                    }
                    else if (_stats.AllTimeUptimeSeconds < today.UptimeSeconds)
                    {
                        _stats.ReconcileTotalUptime();
                    }
                }
                catch { }

                _isDirty = true;

                // 2. Fast Overlay Telemetry Track (<1ms: NIC counters + CPU/RAM)
                // Completely independent from slow process/socket lookups so taskbar speed NEVER freezes.
                if (!_isExplicitExit && System.Threading.Interlocked.CompareExchange(ref _isFastSamplingBg, 1, 0) == 0)
                {
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate(object state)
                    {
                        NetworkDelta netDelta = null;
                        double upSpeed = 0;
                        double downSpeed = 0;
                        double cpu = 0;
                        double ram = 0;

                        try
                        {
                            try
                            {
                                netDelta = _networkService.UpdateNetworkStats();
                                upSpeed = _networkService.CurrentUploadSpeed;
                                downSpeed = _networkService.CurrentDownloadSpeed;
                            }
                            catch { }

                            try
                            {
                                _metricsService.UpdateMetrics();
                                cpu = _metricsService.CurrentCpuPercent;
                                ram = _metricsService.CurrentRamPercent;
                            }
                            catch { }
                        }
                        finally
                        {
                            System.Threading.Interlocked.Exchange(ref _isFastSamplingBg, 0);
                        }

                        if (!_isExplicitExit)
                        {
                            try
                            {
                                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, new Action(delegate()
                                {
                                    ApplyFastSample(netDelta, upSpeed, downSpeed, cpu, ram);
                                }));
                            }
                            catch { }
                        }
                    });
                }

                // 3. Process & Socket Attribution Track (independent from overlay speed/CPU/RAM updates)
                if (!_isExplicitExit && System.Threading.Interlocked.CompareExchange(ref _isProcSamplingBg, 1, 0) == 0)
                {
                    long rxBatch = _pendingProcRx;
                    long txBatch = _pendingProcTx;
                    _pendingProcRx = 0;
                    _pendingProcTx = 0;
                    string procHintSnapshot = _lastActiveProc;

                    System.Threading.ThreadPool.QueueUserWorkItem(delegate(object state)
                    {
                        string activeApp = null;
                        Dictionary<string, ProcessNetUsage> procDeltas = null;

                        try
                        {
                            try { activeApp = _activeWindowService.CheckActiveProgram(); } catch { }

                            if (rxBatch > 0 || txBatch > 0)
                            {
                                try
                                {
                                    string procHint = !string.IsNullOrEmpty(activeApp) ? activeApp : procHintSnapshot;
                                    procDeltas = _networkService.SampleProcessInternetUsage(rxBatch, txBatch, procHint);
                                }
                                catch { }
                            }
                        }
                        finally
                        {
                            System.Threading.Interlocked.Exchange(ref _isProcSamplingBg, 0);
                        }

                        if (!_isExplicitExit)
                        {
                            try
                            {
                                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(delegate()
                                {
                                    ApplyProcessSample(activeApp, procDeltas);
                                }));
                            }
                            catch { }
                        }
                    });
                }
            }
            catch { }
        }

        private void ApplyFastSample(NetworkDelta netDelta, double upSpeed, double downSpeed, double cpu, double ram)
        {
            if (_isExplicitExit || _stats == null) return;

            try
            {
                DayStat today = _stats.GetOrCreateToday();

                if (netDelta != null && (netDelta.DeltaRx > 0 || netDelta.DeltaTx > 0))
                {
                    today.DownloadBytes += netDelta.DeltaRx;
                    today.UploadBytes += netDelta.DeltaTx;
                    _stats.AllTimeDownloadBytes += netDelta.DeltaRx;
                    _stats.AllTimeUploadBytes += netDelta.DeltaTx;

                    _pendingProcRx += netDelta.DeltaRx;
                    _pendingProcTx += netDelta.DeltaTx;
                }

                _lastCpuPercent = cpu;
                _lastRamPercent = ram;
                _lastUpSpeed = upSpeed;
                _lastDownSpeed = downSpeed;

                if (_overlayWindow != null)
                {
                    _overlayWindow.UpdateMetrics(cpu, ram, upSpeed, downSpeed);
                }

                _isDirty = true;

                // Only rebuild WPF UI controls when the window is actually visible on screen;
                // heavy list panels refresh every 5 seconds to keep scrolling/cursor responsive.
                if (IsVisible && WindowState != WindowState.Minimized)
                {
                    RefreshLivePanel();

                    _uiSlowRefreshCounter++;
                    if (_uiSlowRefreshCounter % 5 == 0)
                    {
                        if (ViewMouseKeyboard != null && ViewMouseKeyboard.Visibility == Visibility.Visible) RefreshMkBreakdownsAndLifetime();
                        if (ViewActivePrograms != null && ViewActivePrograms.Visibility == Visibility.Visible) RefreshActiveProgramsUi();
                        if (ViewNetworkData != null && ViewNetworkData.Visibility == Visibility.Visible) RefreshNetworkBoxes();
                    }
                }
            }
            catch { }
        }

        private void ApplyProcessSample(string activeApp, Dictionary<string, ProcessNetUsage> procDeltas)
        {
            if (_isExplicitExit || _stats == null) return;

            try
            {
                DayStat today = _stats.GetOrCreateToday();

                if (!string.IsNullOrEmpty(activeApp))
                {
                    _lastActiveProc = activeApp;
                    if (!today.AppDurations.ContainsKey(activeApp)) today.AppDurations[activeApp] = 0;
                    today.AppDurations[activeApp] += 1;

                    if (!_stats.AllTimeAppDurations.ContainsKey(activeApp)) _stats.AllTimeAppDurations[activeApp] = 0;
                    _stats.AllTimeAppDurations[activeApp] += 1;
                }

                if (procDeltas != null)
                {
                    foreach (KeyValuePair<string, ProcessNetUsage> kvp in procDeltas)
                    {
                        string pName = kvp.Key;
                        long r = kvp.Value.ReadBytes;
                        long w = kvp.Value.WriteBytes;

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

                _isDirty = true;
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
            RefreshMkBreakdownsAndLifetime();
            RefreshMkBoxes();
        }

        private void RefreshMkBreakdownsAndLifetime()
        {
            if (_stats == null) return;
            _stats.ReconcileTotalUptime();
            DayStat today = _stats.GetOrCreateToday();

            TxtMkComparison.Text = _stats.GetComparisonVsUsual();
            TxtStreakDashboard.Text = string.Format("{0} day streak", _stats.GetStreakDays());

            // 1. Today's Breakdown
            TxtTodayKeysAlpha.Text = today.KeysAlpha.ToString("N0");
            TxtTodayKeysOther.Text = today.KeysOther.ToString("N0");
            TxtTodayClicksLeft.Text = today.ClicksLeft.ToString("N0");
            TxtTodayClicksRight.Text = today.ClicksRight.ToString("N0");
            TxtTodayDistance.Text = FormatDistance(today.MouseDistanceMeters);
            TxtTodayUptime.Text = UptimeService.FormatShort(today.UptimeSeconds);

            // 2. Weekly Breakdown (Last 7 Days)
            PeriodStats week = _stats.GetRollingPeriodStats(7, false);
            if (TxtWeekKeysAlpha != null) TxtWeekKeysAlpha.Text = week.KeysAlpha.ToString("N0");
            if (TxtWeekKeysOther != null) TxtWeekKeysOther.Text = week.KeysOther.ToString("N0");
            if (TxtWeekClicksLeft != null) TxtWeekClicksLeft.Text = week.ClicksLeft.ToString("N0");
            if (TxtWeekClicksRight != null) TxtWeekClicksRight.Text = week.ClicksRight.ToString("N0");
            if (TxtWeekDistance != null) TxtWeekDistance.Text = FormatDistance(week.MouseDistanceMeters);
            if (TxtWeekUptime != null) TxtWeekUptime.Text = UptimeService.FormatFull(week.UptimeSeconds);

            // 3. Monthly Breakdown (Last 30 Days)
            PeriodStats month = _stats.GetRollingPeriodStats(30, false);
            if (TxtMonthKeysAlpha != null) TxtMonthKeysAlpha.Text = month.KeysAlpha.ToString("N0");
            if (TxtMonthKeysOther != null) TxtMonthKeysOther.Text = month.KeysOther.ToString("N0");
            if (TxtMonthClicksLeft != null) TxtMonthClicksLeft.Text = month.ClicksLeft.ToString("N0");
            if (TxtMonthClicksRight != null) TxtMonthClicksRight.Text = month.ClicksRight.ToString("N0");
            if (TxtMonthDistance != null) TxtMonthDistance.Text = FormatDistance(month.MouseDistanceMeters);
            if (TxtMonthUptime != null) TxtMonthUptime.Text = UptimeService.FormatFull(month.UptimeSeconds);

            // 4. Yearly Breakdown (Last 365 Days)
            PeriodStats year = _stats.GetRollingPeriodStats(365, false);
            if (TxtYearKeysAlpha != null) TxtYearKeysAlpha.Text = year.KeysAlpha.ToString("N0");
            if (TxtYearKeysOther != null) TxtYearKeysOther.Text = year.KeysOther.ToString("N0");
            if (TxtYearClicksLeft != null) TxtYearClicksLeft.Text = year.ClicksLeft.ToString("N0");
            if (TxtYearClicksRight != null) TxtYearClicksRight.Text = year.ClicksRight.ToString("N0");
            if (TxtYearDistance != null) TxtYearDistance.Text = FormatDistance(year.MouseDistanceMeters);
            if (TxtYearUptime != null) TxtYearUptime.Text = UptimeService.FormatFull(year.UptimeSeconds);

            // 5. Lifetime summary horizontal box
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

                    Grid row = new Grid { Margin = new Thickness(0, 2, 0, 3) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

                    TextBlock txtName = new TextBlock
                    {
                        Text = string.Format("{0}. {1}", i + 1, kv.Key),
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 11.5,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(txtName, 0);
                    row.Children.Add(txtName);

                    Border barContainer = new Border
                    {
                        Height = 10,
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
                        FontSize = 11.5,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(txtTime, 2);
                    row.Children.Add(txtTime);

                    PnlTop5Apps.Children.Add(row);
                }
            }

            // 2. Three small-width Top 5 boxes in a row (Last 7 Days, 30 Days, 365 Days)
            PeriodStats p7 = _stats.GetRollingPeriodStats(7, true);
            PeriodStats p30 = _stats.GetRollingPeriodStats(30, true);
            PeriodStats p365 = _stats.GetRollingPeriodStats(365, true);

            RenderTop5MiniBox(PnlTop5Apps7Days, p7.AppDurations, "#38bdf8");
            RenderTop5MiniBox(PnlTop5Apps30Days, p30.AppDurations, "#a855f7");
            RenderTop5MiniBox(PnlTop5Apps365Days, p365.AppDurations, "#f59e0b");

            // 3. All programs detailed list
            RefreshAllProgramsList();
        }

        private void RenderTop5MiniBox(StackPanel panel, Dictionary<string, long> durations, string barHex)
        {
            if (panel == null) return;
            panel.Children.Clear();

            if (durations == null || durations.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "No activity yet.",
                    Foreground = (SolidColorBrush)FindResource("TextMutedBrush"),
                    FontSize = 11
                });
                return;
            }

            var list = new List<KeyValuePair<string, long>>(durations);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));

            int count = Math.Min(5, list.Count);
            Brush barBrush = (Brush)new BrushConverter().ConvertFromString(barHex);
            long maxSecs = Math.Max(1, list[0].Value);

            for (int i = 0; i < count; i++)
            {
                var kv = list[i];
                double pct = Math.Max(0.06, (double)kv.Value / maxSecs);

                Grid row = new Grid { Margin = new Thickness(0, 2, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                StackPanel leftStack = new StackPanel();
                leftStack.Children.Add(new TextBlock
                {
                    Text = string.Format("{0}. {1}", i + 1, kv.Key),
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = kv.Key
                });

                Border track = new Border
                {
                    Height = 3,
                    Background = (SolidColorBrush)FindResource("BarTrackBrush"),
                    CornerRadius = new CornerRadius(1.5),
                    Margin = new Thickness(0, 2, 8, 0),
                    ClipToBounds = true
                };
                track.Child = new Border
                {
                    Width = pct * 110.0,
                    Background = barBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(1.5)
                };
                leftStack.Children.Add(track);
                Grid.SetColumn(leftStack, 0);
                row.Children.Add(leftStack);

                TextBlock txtDur = new TextBlock
                {
                    Text = ActiveWindowService.FormatDuration(kv.Value),
                    Foreground = (SolidColorBrush)FindResource("TextMutedBrush"),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                Grid.SetColumn(txtDur, 1);
                row.Children.Add(txtDur);

                panel.Children.Add(row);
            }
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

        private static long GetDictVal(Dictionary<string, long> dict, string key)
        {
            if (dict == null || string.IsNullOrEmpty(key)) return 0;
            long v;
            return dict.TryGetValue(key, out v) ? v : 0;
        }

        private void RefreshNetworkAppsList()
        {
            PnlNetworkAppsList.Children.Clear();
            DayStat today = _stats.GetOrCreateToday();
            PeriodStats p7 = _stats.GetRollingPeriodStats(7, true);
            PeriodStats p30 = _stats.GetRollingPeriodStats(30, true);
            PeriodStats p365 = _stats.GetRollingPeriodStats(365, true);

            var appSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (today.AppDownloads != null) foreach (var k in today.AppDownloads.Keys) appSet.Add(k);
            if (today.AppUploads != null) foreach (var k in today.AppUploads.Keys) appSet.Add(k);
            foreach (var k in p365.AppDownloads.Keys) appSet.Add(k);
            foreach (var k in p365.AppUploads.Keys) appSet.Add(k);
            if (_stats.AllTimeAppDownloads != null) foreach (var k in _stats.AllTimeAppDownloads.Keys) appSet.Add(k);
            if (_stats.AllTimeAppUploads != null) foreach (var k in _stats.AllTimeAppUploads.Keys) appSet.Add(k);

            var appList = new List<string>(appSet);

            appList.Sort((a, b) =>
            {
                long tdA = GetDictVal(today.AppDownloads, a) + GetDictVal(today.AppUploads, a);
                long tdB = GetDictVal(today.AppDownloads, b) + GetDictVal(today.AppUploads, b);
                int cmpToday = tdB.CompareTo(tdA);
                if (cmpToday != 0) return cmpToday;

                long allA = GetDictVal(_stats.AllTimeAppDownloads, a) + GetDictVal(_stats.AllTimeAppUploads, a);
                long allB = GetDictVal(_stats.AllTimeAppDownloads, b) + GetDictVal(_stats.AllTimeAppUploads, b);
                return allB.CompareTo(allA);
            });

            if (appList.Count == 0)
            {
                PnlNetworkAppsList.Children.Add(new TextBlock { Text = "No per-process Internet data transfer recorded yet.", Foreground = (SolidColorBrush)FindResource("TextMutedBrush"), FontSize = 12 });
                return;
            }

            Brush ulBrush = (SolidColorBrush)FindResource("BrushUpload");
            Brush dlBrush = (SolidColorBrush)FindResource("BrushDownload");
            Brush totBrush = (SolidColorBrush)FindResource("BrushUptime");

            foreach (string app in appList)
            {
                long tDl = GetDictVal(today.AppDownloads, app);
                long tUl = GetDictVal(today.AppUploads, app);

                long wDl = GetDictVal(p7.AppDownloads, app);
                long wUl = GetDictVal(p7.AppUploads, app);

                long mDl = GetDictVal(p30.AppDownloads, app);
                long mUl = GetDictVal(p30.AppUploads, app);

                long yDl = GetDictVal(p365.AppDownloads, app);
                long yUl = GetDictVal(p365.AppUploads, app);

                long aDl = Math.Max(GetDictVal(_stats.AllTimeAppDownloads, app), yDl);
                long aUl = Math.Max(GetDictVal(_stats.AllTimeAppUploads, app), yUl);

                if (tDl + tUl + aDl + aUl <= 0) continue;

                Border itemBorder = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(37, 40, 50)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 6, 0, 6)
                };

                Grid row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });

                TextBlock txtName = new TextBlock
                {
                    Text = app,
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = app,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                Grid.SetColumn(txtName, 0);
                row.Children.Add(txtName);

                row.Children.Add(CreateNetPeriodColumn(1, tUl, tDl, ulBrush, dlBrush, totBrush));
                row.Children.Add(CreateNetPeriodColumn(2, wUl, wDl, ulBrush, dlBrush, totBrush));
                row.Children.Add(CreateNetPeriodColumn(3, mUl, mDl, ulBrush, dlBrush, totBrush));
                row.Children.Add(CreateNetPeriodColumn(4, yUl, yDl, ulBrush, dlBrush, totBrush));
                row.Children.Add(CreateNetPeriodColumn(5, aUl, aDl, ulBrush, dlBrush, totBrush));

                itemBorder.Child = row;
                PnlNetworkAppsList.Children.Add(itemBorder);
            }
        }

        private static StackPanel CreateNetPeriodColumn(int colIndex, long ulBytes, long dlBytes, Brush ulBrush, Brush dlBrush, Brush totBrush)
        {
            var sp = new StackPanel();
            // 1st row: Up arrow upload
            sp.Children.Add(new TextBlock
            {
                Text = string.Format("↑ {0}", NetworkMonitorService.FormatBytes(ulBytes)),
                Foreground = ulBrush,
                FontSize = 10.5
            });
            // 2nd row: Down arrow download
            sp.Children.Add(new TextBlock
            {
                Text = string.Format("↓ {0}", NetworkMonitorService.FormatBytes(dlBytes)),
                Foreground = dlBrush,
                FontSize = 10.5
            });
            // 3rd row: Up-Down combined arrow total
            sp.Children.Add(new TextBlock
            {
                Text = string.Format("↕ {0}", NetworkMonitorService.FormatBytes(ulBytes + dlBytes)),
                Foreground = totBrush,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            });
            Grid.SetColumn(sp, colIndex);
            return sp;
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

            if (ViewMouseKeyboard.Visibility == Visibility.Visible) RefreshUi();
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
            menu.MenuItems.Add(new Forms.MenuItem("Exit", delegate(object s, EventArgs e) { TryAuthorizedExit(); }));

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
            if (ViewActivePrograms != null && ViewActivePrograms.Visibility == Visibility.Visible) RefreshActiveProgramsUi();
            if (ViewNetworkData != null && ViewNetworkData.Visibility == Visibility.Visible) RefreshNetworkBoxes();
            if (_syncService == null || !_syncService.AnyEndpointOnline)
            {
                FetchRemoteClientConfig();
            }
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
            if (!AdminAuthService.PromptAndVerifyAdminPassword(
                "Admin Password Required",
                "Enter the Admin Password configured during installation to change Windows Startup:",
                _stats,
                this))
            {
                return;
            }

            bool newState = !_stats.StartWithWindows;
            StartupService.SetStartup(newState);
            _stats.StartWithWindows = newState;
            _isDirty = true;
            _storageService.Save(_stats);
            UpdateStartupUi(newState);
        }

        private void UpdateStartupUi(bool isEnabled)
        {
            string s, h;
            bool isLocked = AdminAuthService.IsCustomServerLockEnabled(_stats, out s, out h);
            if (IndicatorStartup != null) IndicatorStartup.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (TxtStartupLabel != null) TxtStartupLabel.Foreground = isEnabled ? (SolidColorBrush)FindResource("BrushKeysAlpha") : (SolidColorBrush)FindResource("TextMutedBrush");
            if (TxtStartupStatus != null) TxtStartupStatus.Text = isEnabled ? (isLocked ? "On (Locked)" : "On") : "Off";
        }

        private void BtnSetupShortcuts_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            if (!AdminAuthService.PromptAndVerifyAdminPassword(
                "Admin Password Required",
                "Enter the Admin Password configured during installation to open Installer & Shortcuts:",
                _stats,
                this))
            {
                return;
            }

            InstallerWindow installer = new InstallerWindow();
            installer.Owner = this;
            installer.ShowDialog();
            // Reload any updated UserProfile or CustomServerUrl after setup dialog
            try
            {
                var updated = _storageService.Load();
                if (updated != null)
                {
                    if (updated.UserProfile != null) _stats.UserProfile = updated.UserProfile;
                    if (updated.SyncConfig != null)
                    {
                        _stats.SyncConfig = updated.SyncConfig;
                        _stats.SyncConfig.SyncEnabled = true;
                    }
                    bool reg = StartupService.IsStartupEnabled();
                    UpdateStartupUi(reg);
                    UpdateSyncUi();
                    if (_syncService != null) _syncService.PrunePoliciesToUrls(SyncService.ResolveTargetUrls(_stats.SyncConfig));
                    PerformBackgroundSync(null);
                }
            }
            catch { }
        }

        // ================= SERVER SYNC SETTINGS & BACKGROUND EXECUTION =================
        private void UpdateSyncUi()
        {
            bool hasCustom = _stats != null && _stats.SyncConfig != null && !string.IsNullOrEmpty(_stats.SyncConfig.CustomServerUrl);
            if (IndicatorSync != null) IndicatorSync.Visibility = Visibility.Visible;
            if (TxtSyncLabel != null) TxtSyncLabel.Foreground = (SolidColorBrush)FindResource("BrushKeysAlpha");
            if (TxtSyncStatus != null)
            {
                TxtSyncStatus.Text = hasCustom ? "Custom (Locked)" : "Default (On)";
            }
        }

        private void BtnToggleSync_Click(object sender, RoutedEventArgs e)
        {
            // Sync toggle disabled post-install for company policy compliance
        }

        private void BtnSyncGear_Click(object sender, RoutedEventArgs e)
        {
            // Server selection locked after installation
        }

        private void BtnSyncDockerGuide_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(InstallerWindow.GithubDockerGuideUrl) { UseShellExecute = true });
            }
            catch { }
        }

        private void BtnSyncTest_Click(object sender, RoutedEventArgs e)
        {
            string rawUrl = TxtSettingsSyncUrl.Text.Trim();
            if (string.IsNullOrEmpty(rawUrl))
            {
                rawUrl = ServerSyncConfig.DefaultSyncUrl;
            }
            TxtSettingsSyncHealth.Foreground = (SolidColorBrush)FindResource("BrushUptime");
            TxtSettingsSyncHealth.Text = "Testing connection to " + rawUrl + "...";

            SyncService.TestHealthAsync(rawUrl, (healthy, msg) =>
            {
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    TxtSettingsSyncHealth.Foreground = (SolidColorBrush)FindResource(healthy ? "BrushKeysAlpha" : "BrushDistance");
                    TxtSettingsSyncHealth.Text = msg;
                }));
            });
        }

        private void BtnSyncNow_Click(object sender, RoutedEventArgs e)
        {
            ApplySyncModalSettings();
            TxtSettingsSyncHealth.Foreground = (SolidColorBrush)FindResource("BrushUptime");
            TxtSettingsSyncHealth.Text = "Syncing data now...";
            PerformBackgroundSync((ok, msg) =>
            {
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    TxtSettingsSyncHealth.Foreground = (SolidColorBrush)FindResource(ok ? "BrushKeysAlpha" : "BrushDistance");
                    TxtSettingsSyncHealth.Text = msg;
                }));
            });
        }

        private void BtnSyncCancel_Click(object sender, RoutedEventArgs e)
        {
            SyncConfigModal.Visibility = Visibility.Collapsed;
        }

        private void BtnSyncSave_Click(object sender, RoutedEventArgs e)
        {
            ApplySyncModalSettings();
            SyncConfigModal.Visibility = Visibility.Collapsed;
            PerformBackgroundSync(null);
        }

        private void ApplySyncModalSettings()
        {
            if (_stats.SyncConfig == null) _stats.SyncConfig = new ServerSyncConfig();
            _stats.SyncConfig.SyncEnabled = ChkSettingsSyncEnabled.IsChecked == true;
            string raw = TxtSettingsSyncUrl.Text.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                string norm = SyncService.NormalizeBaseUrl(raw);
                _stats.SyncConfig.CustomServerUrl = !string.IsNullOrEmpty(norm) ? norm : raw;
            }
            else
            {
                _stats.SyncConfig.CustomServerUrl = "";
            }
            if (TxtSettingsTransitPassword != null)
            {
                string pw = TxtSettingsTransitPassword.Text.Trim();
                _stats.SyncConfig.TransitEncryptionPassword = !string.IsNullOrEmpty(pw)
                    ? pw
                    : ServerSyncConfig.DefaultTransitPassword;
            }
            _isDirty = true;
            _storageService.Save(_stats);
            if (_syncService != null) _syncService.PrunePoliciesToUrls(SyncService.ResolveTargetUrls(_stats.SyncConfig));
            UpdateSyncUi();
        }

        private void PerformBackgroundSync(Action<bool, string> onCompleted)
        {
            try
            {
                if (_syncService == null || _stats == null) return;
                if (_stats.SyncConfig == null) _stats.SyncConfig = new ServerSyncConfig();
                if (_stats.UserProfile == null) _stats.UserProfile = new UserProfileConfig();
                _stats.UserProfile.EnsureDefaults();

                _stats.SyncConfig.LastSyncUtc = DateTime.UtcNow.ToString("o");
                _isDirty = true;

                if (_syncTimer != null)
                {
                    _syncTimer.Stop();
                    _syncTimer.Interval = SyncService.GetRandomSyncInterval(_syncRng);
                    _syncTimer.Start();
                }

                var urls = SyncService.ResolveTargetUrls(_stats.SyncConfig);
                string activeProc = !string.IsNullOrEmpty(_lastActiveProc) ? _lastActiveProc : "Desktop / Idle";
                double cpu = _lastCpuPercent;
                double ram = _lastRamPercent;
                double up = _lastUpSpeed;
                double dl = _lastDownSpeed;
                string transitPw = !string.IsNullOrEmpty(_stats.SyncConfig.TransitEncryptionPassword)
                    ? _stats.SyncConfig.TransitEncryptionPassword
                    : ServerSyncConfig.DefaultTransitPassword;

                string payloadJson = SyncService.BuildPayloadJson(_stats, activeProc, cpu, ram, up, dl);
                _syncService.TriggerBackgroundSync(
                    _stats.UserProfile.DeviceId,
                    _stats.UserProfile.Username,
                    _stats.UserProfile.WindowsUsername,
                    _stats.UserProfile.MachineName,
                    payloadJson,
                    urls,
                    transitPw,
                    delegate(bool syncOk, string syncMsg)
                    {
                        // Upload screenshot compressed zip in sync with randomized 60-120m data syncs
                        if (!_isExplicitExit)
                        {
                            Dispatcher.BeginInvoke(new Action(delegate()
                            {
                                TriggerScreenshotUpload();
                            }));
                        }
                        if (onCompleted != null)
                        {
                            onCompleted(syncOk, syncMsg);
                        }
                    },
                    ApplyRemotePolicyFromWorker);
            }
            catch { }
        }

        private void BtnExportData_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            try
            {
                var sfd = new Forms.SaveFileDialog();
                sfd.Title = "Export Encrypted System Recorder Backup";
                sfd.Filter = "System Recorder Encrypted Backup (*.srbackup)|*.srbackup|All Files (*.*)|*.*";
                sfd.DefaultExt = "srbackup";
                sfd.FileName = string.Format("SystemRecorder_Backup_{0:yyyyMMdd_HHmm}.srbackup", DateTime.Now);
                sfd.InitialDirectory = _storageService.DataDirectory;

                if (sfd.ShowDialog() == Forms.DialogResult.OK)
                {
                    bool ok = _storageService.ExportBackup(_stats, sfd.FileName);
                    if (ok)
                    {
                        Forms.MessageBox.Show(
                            string.Format("Encrypted Base64 backup successfully exported to:\n\n{0}", sfd.FileName),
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
                ofd.Title = "Import Encrypted System Recorder Backup";
                ofd.Filter = "System Recorder Encrypted Backup (*.srbackup)|*.srbackup|All Files (*.*)|*.*";
                ofd.InitialDirectory = _storageService.DataDirectory;

                if (ofd.ShowDialog() == Forms.DialogResult.OK)
                {
                    var result = Forms.MessageBox.Show(
                        "Are you sure you want to restore data from this encrypted backup file?\n\nThis will restore all recorded days, keys, mouse clicks, and network data.",
                        "Confirm Data Restore",
                        Forms.MessageBoxButtons.YesNo,
                        Forms.MessageBoxIcon.Question);

                    if (result == Forms.DialogResult.Yes)
                    {
                        var imported = _storageService.ImportBackup(ofd.FileName);
                        if (imported != null)
                        {
                            _stats = imported;
                            _stats.ReconcileTotalUptime();
                            _isDirty = true;
                            _storageService.Save(_stats);

                            RefreshUi();
                            RefreshMkBoxes();
                            RefreshNetworkBoxes();
                            RefreshActiveProgramsUi();
                            RefreshTrafficSummaryCards();
                            LoadOverlaySettingsUi();
                            UpdateSyncUi();
                            if (_overlayWindow != null) _overlayWindow.ApplyConfig();

                            Forms.MessageBox.Show("Encrypted backup successfully restored!", "System Recorder", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Information);
                        }
                        else
                        {
                            Forms.MessageBox.Show("Could not decrypt or verify backup file. Please ensure it is an unmodified, valid System Recorder encrypted backup.", "Import Error", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Error);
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
            SettingsOverlay.Visibility = Visibility.Collapsed;
            TryAuthorizedExit();
        }

        private void TryAuthorizedExit()
        {
            if (!AdminAuthService.PromptAndVerifyAdminPassword(
                "Admin Password Required to Exit",
                "System Recorder is locked to a custom company server. Enter the initial Admin Password to exit:",
                _stats,
                this))
            {
                return;
            }
            ExitApplication();
        }

        private void ExitApplication()
        {
            _isExplicitExit = true;

            if (_uiTimer != null) _uiTimer.Stop();
            if (_secondTimer != null) _secondTimer.Stop();
            if (_autoSaveTimer != null) _autoSaveTimer.Stop();
            if (_syncTimer != null) _syncTimer.Stop();
            if (_screenshotCaptureTimer != null) _screenshotCaptureTimer.Stop();
            if (_startupRemoteInitTimer != null) _startupRemoteInitTimer.Stop();
            if (_remoteConfigTimer != null) _remoteConfigTimer.Stop();
            try { Microsoft.Win32.SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch; } catch { }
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
