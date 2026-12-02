using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MouseAndKeyCounter.Models;
using MouseAndKeyCounter.Services;

namespace MouseAndKeyCounter
{
    public partial class TaskbarOverlayWindow : Window
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string windowTitle);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT Point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const uint GW_HWNDPREV = 3;
        private const int DWMWA_CLOAKED = 14;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private const uint GA_ROOT = 2;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private readonly OverlayConfig _config;
        private readonly Action _openMainWindowAction;
        private int _dockCounter = 0;
        private DispatcherTimer _visibilityTimer;
        private bool _isTemporarilyHidden = false;
        private bool _isInternalPositioning = false;
        private IntPtr _lastTaskbarHwnd = IntPtr.Zero;
        private int _lastReservedTargetLeftPhys = 0;
        private readonly Dictionary<uint, bool> _shellPidCache = new Dictionary<uint, bool>();

        public TaskbarOverlayWindow(OverlayConfig config, Action openMainWindowAction)
        {
            InitializeComponent();
            _config = config;
            _openMainWindowAction = openMainWindowAction;

            ApplyConfig();
            Loaded += TaskbarOverlayWindow_Loaded;
            Closed += TaskbarOverlayWindow_Closed;
            LocationChanged += TaskbarOverlayWindow_LocationChanged;
        }

        private void TaskbarOverlayWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            }
            catch { }

            if (_config.OverlayX >= 0 && _config.OverlayY >= 0 && !_config.IsPinnedToTaskbar)
            {
                ClampFloatingPosition();
            }
            else
            {
                DockToTaskbar();
            }

            try
            {
                SystemEvents.DisplaySettingsChanged += SystemEvents_DisplayOrPowerChanged;
                SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
                SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
            }
            catch { }

            // Real-time monitoring to keep overlay above taskbar & hidden under fullscreen apps (400ms tick)
            _visibilityTimer = new DispatcherTimer();
            _visibilityTimer.Interval = TimeSpan.FromMilliseconds(400);
            _visibilityTimer.Tick += (s, ev) =>
            {
                try
                {
                    CheckFullscreenAndTaskbarVisibility();
                }
                catch { }
            };
            _visibilityTimer.Start();
        }

        private void TaskbarOverlayWindow_Closed(object sender, EventArgs e)
        {
            try
            {
                if (_visibilityTimer != null) _visibilityTimer.Stop();
                SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplayOrPowerChanged;
                SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
                SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
            }
            catch { }
        }

        private void SystemEvents_DisplayOrPowerChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(delegate()
            {
                _lastTaskbarHwnd = IntPtr.Zero;
                if (_config != null && _config.IsPinnedToTaskbar) DockToTaskbar();
                else ClampFloatingPosition();
                CheckFullscreenAndTaskbarVisibility();
            }));
        }

        private void SystemEvents_SessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                SystemEvents_DisplayOrPowerChanged(sender, EventArgs.Empty);
            }
        }

        private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                SystemEvents_DisplayOrPowerChanged(sender, EventArgs.Empty);
            }
        }

        public void ApplyConfig()
        {
            if (_config == null) return;

            PnlCpu.Visibility = _config.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
            PnlRam.Visibility = _config.ShowRam ? Visibility.Visible : Visibility.Collapsed;
            PnlHardwareCol.Visibility = (_config.ShowCpu || _config.ShowRam) ? Visibility.Visible : Visibility.Collapsed;

            PnlUpload.Visibility = _config.ShowUpload ? Visibility.Visible : Visibility.Collapsed;
            PnlDownload.Visibility = _config.ShowDownload ? Visibility.Visible : Visibility.Collapsed;
            PnlNetworkCol.Visibility = (_config.ShowUpload || _config.ShowDownload) ? Visibility.Visible : Visibility.Collapsed;

            PnlHardwareCol.Margin = PnlNetworkCol.Visibility == Visibility.Visible ? new Thickness(0, 0, 6, 0) : new Thickness(0);

            // Calculate fixed stable width based purely on enabled sections - NEVER shifts when speed varies
            double fixedW = 12; // 6px padding left & right
            bool hasHw = _config.ShowCpu || _config.ShowRam;
            bool hasNet = _config.ShowUpload || _config.ShowDownload;

            if (hasHw) fixedW += 56;
            if (hasHw && hasNet) fixedW += 6; // column spacing
            if (hasNet) fixedW += 72;

            Width = fixedW;
            OverlayPill.Width = fixedW;

            try
            {
                if (!string.IsNullOrEmpty(_config.FontFamily))
                {
                    FontFamily = new FontFamily(_config.FontFamily);
                }
                double fs = (_config.FontSize >= 7 && _config.FontSize <= 24) ? _config.FontSize : 9.5;
                LblCpu.FontSize = fs;
                TxtCpu.FontSize = fs;
                LblRam.FontSize = fs;
                TxtRam.FontSize = fs;
                LblUpload.FontSize = fs;
                TxtUpload.FontSize = fs;
                LblDownload.FontSize = fs;
                TxtDownload.FontSize = fs;

                if (!string.IsNullOrEmpty(_config.ColorCpu))
                    TxtCpu.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorCpu);
                if (!string.IsNullOrEmpty(_config.ColorRam))
                    TxtRam.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorRam);
                if (!string.IsNullOrEmpty(_config.ColorUpload))
                {
                    Brush upBrush = (Brush)new BrushConverter().ConvertFromString(_config.ColorUpload);
                    TxtUpload.Foreground = upBrush;
                    LblUpload.Foreground = upBrush;
                }
                if (!string.IsNullOrEmpty(_config.ColorDownload))
                {
                    Brush downBrush = (Brush)new BrushConverter().ConvertFromString(_config.ColorDownload);
                    TxtDownload.Foreground = downBrush;
                    LblDownload.Foreground = downBrush;
                }
            }
            catch { }

            if (_config.IsPinnedToTaskbar)
            {
                // Docked taskbar pill mode: seamless dark translucent backdrop keeps text crisp even if buttons reach underneath
                OverlayPill.Background = (Brush)new BrushConverter().ConvertFromString("#D914161B");
                OverlayPill.BorderThickness = new Thickness(0);
                OverlayPill.CornerRadius = new CornerRadius(4);
                OverlayPill.Cursor = Cursors.Arrow;
                DockToTaskbar();
            }
            else
            {
                // Floating widget mode
                OverlayPill.Background = (Brush)new BrushConverter().ConvertFromString("#E614161B");
                OverlayPill.BorderBrush = (Brush)new BrushConverter().ConvertFromString("#333742");
                OverlayPill.BorderThickness = new Thickness(1);
                OverlayPill.CornerRadius = new CornerRadius(4);
                OverlayPill.Cursor = _config.IsLocked ? Cursors.Arrow : Cursors.SizeAll;
            }

            MenuLock.Header = _config.IsLocked ? "Unlock Position" : "Lock Position";

            CheckFullscreenAndTaskbarVisibility();
        }

        public void UpdateMetrics(double cpu, double ram, double upSpeed, double downSpeed)
        {
            try
            {
                if (PnlCpu != null && PnlCpu.Visibility == Visibility.Visible && TxtCpu != null)
                {
                    string cpuText = string.Format("{0:F0}%", cpu);
                    if (TxtCpu.Text != cpuText) TxtCpu.Text = cpuText;
                }
                if (PnlRam != null && PnlRam.Visibility == Visibility.Visible && TxtRam != null)
                {
                    string ramText = string.Format("{0:F0}%", ram);
                    if (TxtRam.Text != ramText) TxtRam.Text = ramText;
                }
                if (PnlUpload != null && PnlUpload.Visibility == Visibility.Visible && TxtUpload != null)
                {
                    string upText = NetworkMonitorService.FormatSpeed(upSpeed);
                    if (TxtUpload.Text != upText) TxtUpload.Text = upText;
                }
                if (PnlDownload != null && PnlDownload.Visibility == Visibility.Visible && TxtDownload != null)
                {
                    string downText = NetworkMonitorService.FormatSpeed(downSpeed);
                    if (TxtDownload.Text != downText) TxtDownload.Text = downText;
                }

                if (_config != null && _config.IsPinnedToTaskbar)
                {
                    _dockCounter++;
                    if (_dockCounter % 5 == 0) // Verify alignment with tray every 5s (no-op unless moved)
                    {
                        DockToTaskbar();
                    }
                }

                CheckFullscreenAndTaskbarVisibility();
            }
            catch { }
        }

        private void GetDpiScales(IntPtr hwnd, out double scaleX, out double scaleY)
        {
            scaleX = 1.0;
            scaleY = 1.0;
            try
            {
                PresentationSource src = PresentationSource.FromVisual(this);
                if (src != null && src.CompositionTarget != null)
                {
                    Matrix m = src.CompositionTarget.TransformToDevice;
                    if (m.M11 > 0.25 && m.M22 > 0.25)
                    {
                        scaleX = m.M11;
                        scaleY = m.M22;
                        return;
                    }
                }
            }
            catch { }

            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    if (dpi >= 72 && dpi <= 480)
                    {
                        scaleX = dpi / 96.0;
                        scaleY = dpi / 96.0;
                    }
                }
            }
            catch { }
        }

        private static bool IsWindowAbove(IntPtr upperCandidate, IntPtr lowerWindow)
        {
            if (upperCandidate == IntPtr.Zero || lowerWindow == IntPtr.Zero || upperCandidate == lowerWindow)
                return false;

            IntPtr cur = GetWindow(lowerWindow, GW_HWNDPREV);
            int guard = 0;
            while (cur != IntPtr.Zero && guard < 250)
            {
                if (cur == upperCandidate) return true;
                cur = GetWindow(cur, GW_HWNDPREV);
                guard++;
            }
            return false;
        }

        private void EnsureTopmostAboveTaskbar(IntPtr myHwnd, IntPtr taskbarHwnd)
        {
            if (myHwnd == IntPtr.Zero) return;

            try
            {
                bool notVisibleNative = !IsWindowVisible(myHwnd);
                int exStyle = GetWindowLong(myHwnd, GWL_EXSTYLE);
                bool lostTopmost = (exStyle & WS_EX_TOPMOST) == 0;
                bool taskbarOnTop = taskbarHwnd != IntPtr.Zero && IsWindowAbove(taskbarHwnd, myHwnd);

                // Only promote in Z-order when actually obscured by Shell_TrayWnd or missing WS_EX_TOPMOST
                if (notVisibleNative || lostTopmost || taskbarOnTop)
                {
                    uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
                    if (notVisibleNative) flags |= SWP_SHOWWINDOW;
                    SetWindowPos(myHwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
                }
            }
            catch { }
        }

        private void CheckFullscreenAndTaskbarVisibility()
        {
            try
            {
                if (_config == null || !_config.ShowOverlay)
                {
                    if (Visibility != Visibility.Collapsed) Visibility = Visibility.Collapsed;
                    return;
                }

                IntPtr taskbarHwnd = FindWindow("Shell_TrayWnd", null);
                if (taskbarHwnd != IntPtr.Zero && taskbarHwnd != _lastTaskbarHwnd)
                {
                    bool hadPrevious = _lastTaskbarHwnd != IntPtr.Zero;
                    _lastTaskbarHwnd = taskbarHwnd;
                    if (hadPrevious && _config.IsPinnedToTaskbar)
                    {
                        DockToTaskbar();
                    }
                }

                bool covered = IsFullscreenOrTaskbarCovered(taskbarHwnd);

                if (covered)
                {
                    if (!_isTemporarilyHidden || Visibility == Visibility.Visible)
                    {
                        _isTemporarilyHidden = true;
                        Topmost = false;
                        Visibility = Visibility.Hidden;
                    }
                }
                else
                {
                    if (_isTemporarilyHidden || Visibility != Visibility.Visible)
                    {
                        _isTemporarilyHidden = false;
                        Visibility = Visibility.Visible;
                        Topmost = true;
                        if (OverlayPill != null) OverlayPill.InvalidateVisual();
                        InvalidateVisual();
                        if (_config.IsPinnedToTaskbar)
                        {
                            DockToTaskbar();
                        }
                    }

                    IntPtr myHwnd = IntPtr.Zero;
                    try { myHwnd = new WindowInteropHelper(this).Handle; } catch { }
                    EnsureTopmostAboveTaskbar(myHwnd, taskbarHwnd);
                    if (_config.IsPinnedToTaskbar && _lastReservedTargetLeftPhys > 0 && taskbarHwnd != IntPtr.Zero)
                    {
                        ReserveTaskbarSpace(taskbarHwnd, _lastReservedTargetLeftPhys);
                    }
                }
            }
            catch { }
        }

        private bool IsShellHostProcess(uint pid)
        {
            if (pid == 0) return false;
            bool cached;
            if (_shellPidCache.TryGetValue(pid, out cached)) return cached;

            bool isShell = false;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string pname = (p.ProcessName ?? "").ToLowerInvariant();
                    isShell = pname == "explorer" ||
                              pname == "startmenuexperiencehost" ||
                              pname == "shellexperiencehost" ||
                              pname == "searchhost" ||
                              pname == "searchapp" ||
                              pname == "textinputhost" ||
                              pname == "lockapp" ||
                              pname == "screenclippinghost";
                }
            }
            catch { }

            if (_shellPidCache.Count > 256) _shellPidCache.Clear();
            _shellPidCache[pid] = isShell;
            return isShell;
        }

        private bool IsFullscreenOrTaskbarCovered(IntPtr taskbarHwnd)
        {
            try
            {
                if (taskbarHwnd == IntPtr.Zero || !IsWindowVisible(taskbarHwnd))
                {
                    // Taskbar is hidden or doesn't exist (e.g. exclusive fullscreen game hid it)
                    return true;
                }

                RECT tbRect;
                if (!GetWindowRect(taskbarHwnd, out tbRect) || (tbRect.Bottom - tbRect.Top <= 4))
                {
                    // Taskbar is auto-hidden (rolled off-screen)
                    return true;
                }

                uint shellPid = 0;
                GetWindowThreadProcessId(taskbarHwnd, out shellPid);

                IntPtr myHwnd = IntPtr.Zero;
                try
                {
                    myHwnd = new WindowInteropHelper(this).Handle;
                }
                catch { }

                // Check active foreground window for fullscreen or borderless fullscreen
                IntPtr fgHwnd = GetForegroundWindow();
                if (fgHwnd != IntPtr.Zero && fgHwnd != taskbarHwnd && fgHwnd != myHwnd)
                {
                    int cloaked = 0;
                    try
                    {
                        if (DwmGetWindowAttribute(fgHwnd, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0)
                        {
                            return false;
                        }
                    }
                    catch { }

                    uint fgPid = 0;
                    GetWindowThreadProcessId(fgHwnd, out fgPid);

                    // Ignore Windows Shell / Start / Search / Tray overflow processes
                    if ((shellPid == 0 || fgPid != shellPid) && !IsShellHostProcess(fgPid))
                    {
                        StringBuilder sbClass = new StringBuilder(256);
                        GetClassName(fgHwnd, sbClass, sbClass.Capacity);
                        string className = sbClass.ToString();

                        if (!IsShellOrSystemWindow(className))
                        {
                            int fgExStyle = GetWindowLong(fgHwnd, GWL_EXSTYLE);
                            bool isHelperTool = (fgExStyle & WS_EX_TOOLWINDOW) != 0 || (fgExStyle & WS_EX_TRANSPARENT) != 0;

                            if (!isHelperTool && IsWindowVisible(fgHwnd) && !IsIconic(fgHwnd))
                            {
                                RECT fgRect;
                                if (GetWindowRect(fgHwnd, out fgRect) && fgRect.Right > fgRect.Left && fgRect.Bottom > fgRect.Top)
                                {
                                    // If taskbar itself sits ABOVE fgHwnd in Z-order, fgHwnd is NOT covering taskbar
                                    if (!IsWindowAbove(taskbarHwnd, fgHwnd))
                                    {
                                        // 1. Check if foreground window covers taskbar rectangle completely
                                        if (fgRect.Left <= tbRect.Left + 2 && fgRect.Right >= tbRect.Right - 2 &&
                                            fgRect.Top <= tbRect.Top + 2 && fgRect.Bottom >= tbRect.Bottom - 2)
                                        {
                                            return true;
                                        }
                                    }

                                    // 2. Check if foreground window is fullscreen or borderless fullscreen on monitor
                                    IntPtr hMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
                                    if (hMon != IntPtr.Zero)
                                    {
                                        MONITORINFO mi = new MONITORINFO();
                                        mi.cbSize = Marshal.SizeOf(mi);
                                        if (GetMonitorInfo(hMon, ref mi))
                                        {
                                            if (fgRect.Left <= mi.rcMonitor.Left + 2 &&
                                                fgRect.Top <= mi.rcMonitor.Top + 2 &&
                                                fgRect.Right >= mi.rcMonitor.Right - 2 &&
                                                fgRect.Bottom >= mi.rcMonitor.Bottom - 2)
                                            {
                                                IntPtr myMon = myHwnd != IntPtr.Zero ? MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
                                                if (myMon == IntPtr.Zero || myMon == hMon)
                                                {
                                                    return true; // Game or media is running in fullscreen/borderless
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        private static bool IsShellOrSystemWindow(string className)
        {
            if (string.IsNullOrEmpty(className)) return false;
            return className.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase) ||
                   className.Equals("MultitaskingViewFrame", StringComparison.OrdinalIgnoreCase) ||
                   className.IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Xaml_WindowedPopupClass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Flyout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Shell_LightDismiss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Windows.UI.Core", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Windows.UI.Input", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("PopupHost", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void ClampFloatingPosition()
        {
            if (_config == null) return;
            _isInternalPositioning = true;
            try
            {
                double x = _config.OverlayX;
                double y = _config.OverlayY;
                double maxW = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - (Width > 0 ? Width : 146);
                double maxH = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - (Height > 0 ? Height : 36);
                if (x < SystemParameters.VirtualScreenLeft) x = SystemParameters.VirtualScreenLeft + 10;
                if (y < SystemParameters.VirtualScreenTop) y = SystemParameters.VirtualScreenTop + 10;
                if (x > maxW) x = Math.Max(SystemParameters.VirtualScreenLeft, maxW);
                if (y > maxH) y = Math.Max(SystemParameters.VirtualScreenTop, maxH);
                Left = x;
                Top = y;
            }
            finally
            {
                _isInternalPositioning = false;
            }
        }

        public void DockToTaskbar()
        {
            _isInternalPositioning = true;
            try
            {
                IntPtr taskbarHwnd = FindWindow("Shell_TrayWnd", null);
                IntPtr myHwnd = IntPtr.Zero;
                try { myHwnd = new WindowInteropHelper(this).Handle; } catch { }

                double scaleX, scaleY;
                GetDpiScales(taskbarHwnd != IntPtr.Zero ? taskbarHwnd : myHwnd, out scaleX, out scaleY);

                if (taskbarHwnd != IntPtr.Zero)
                {
                    RECT tbRect;
                    if (GetWindowRect(taskbarHwnd, out tbRect) && (tbRect.Bottom - tbRect.Top > 4) && (tbRect.Right - tbRect.Left > 100))
                    {
                        IntPtr trayHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                        RECT trayRect;
                        int tbHeightPhys = tbRect.Bottom - tbRect.Top;

                        double dipW = Width > 0 ? Width : 146;
                        double dipH = Height > 0 ? Height : 36;
                        int physW = (int)Math.Round(dipW * scaleX);
                        int physH = Math.Min(Math.Max(20, tbHeightPhys - 2), (int)Math.Round(dipH * scaleY));

                        int targetTopPhys = tbRect.Top + ((tbHeightPhys - physH) / 2);
                        int targetLeftPhys;
                        int marginPhys = (int)Math.Round(6 * scaleX);

                        if (trayHwnd != IntPtr.Zero && GetWindowRect(trayHwnd, out trayRect) && trayRect.Left > tbRect.Left + physW)
                        {
                            targetLeftPhys = Math.Max(tbRect.Left, trayRect.Left - physW - marginPhys);
                        }
                        else
                        {
                            targetLeftPhys = Math.Max(tbRect.Left, tbRect.Right - physW - (int)Math.Round(120 * scaleX));
                        }

                        // Clamp cleanly inside taskbar horizontal bounds
                        if (targetLeftPhys + physW > tbRect.Right)
                        {
                            targetLeftPhys = Math.Max(tbRect.Left, tbRect.Right - physW - marginPhys);
                        }

                        if (myHwnd != IntPtr.Zero)
                        {
                            RECT myRect;
                            bool needsMoveOrResize = true;
                            if (GetWindowRect(myHwnd, out myRect))
                            {
                                int curW = myRect.Right - myRect.Left;
                                int curH = myRect.Bottom - myRect.Top;
                                needsMoveOrResize =
                                    Math.Abs(myRect.Left - targetLeftPhys) > 1 ||
                                    Math.Abs(myRect.Top - targetTopPhys) > 1 ||
                                    Math.Abs(curW - physW) > 2 ||
                                    Math.Abs(curH - physH) > 2;
                            }

                            if (needsMoveOrResize)
                            {
                                uint flags = SWP_NOACTIVATE;
                                if (Visibility == Visibility.Visible && !IsWindowVisible(myHwnd))
                                {
                                    flags |= SWP_SHOWWINDOW;
                                }
                                SetWindowPos(myHwnd, HWND_TOPMOST, targetLeftPhys, targetTopPhys, physW, physH, flags);
                            }

                            EnsureTopmostAboveTaskbar(myHwnd, taskbarHwnd);
                        }
                        else
                        {
                            // Pre-Loaded window handle not yet created: set WPF DIP coordinates accurately
                            double targetLeftDip = targetLeftPhys / scaleX;
                            double targetTopDip = targetTopPhys / scaleY;
                            if (Math.Abs(Left - targetLeftDip) > 1) Left = targetLeftDip;
                            if (Math.Abs(Top - targetTopDip) > 1) Top = targetTopDip;
                        }

                        _lastReservedTargetLeftPhys = targetLeftPhys;
                        ReserveTaskbarSpace(taskbarHwnd, targetLeftPhys);
                        return;
                    }
                }

                // Fallback: bottom right of primary work area (WPF DIPs)
                double fbW = ActualWidth > 0 ? ActualWidth : (Width > 0 ? Width : 146);
                double fbH = ActualHeight > 0 ? ActualHeight : (Height > 0 ? Height : 36);
                double fbLeft = SystemParameters.WorkArea.Right - fbW - 10;
                double fbTop = SystemParameters.WorkArea.Bottom - fbH - 4;
                if (Math.Abs(Left - fbLeft) > 1) Left = fbLeft;
                if (Math.Abs(Top - fbTop) > 1) Top = fbTop;
            }
            catch { }
            finally
            {
                _isInternalPositioning = false;
            }
        }

        private void ClampRightEdgeLeftOfOverlay(IntPtr hwnd, int targetScreenLeft)
        {
            if (hwnd == IntPtr.Zero || targetScreenLeft <= 50) return;
            RECT rc;
            if (GetWindowRect(hwnd, out rc))
            {
                int maxRight = targetScreenLeft - 4;
                if (rc.Right > maxRight && rc.Left < maxRight)
                {
                    int newWidth = Math.Max(50, maxRight - rc.Left);
                    SetWindowPos(hwnd, IntPtr.Zero, 0, 0, newWidth, rc.Bottom - rc.Top,
                        SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
        }

        private void ReserveTaskbarSpace(IntPtr taskbarHwnd, int targetScreenLeft)
        {
            try
            {
                // Shrink taskbar task-list containers (ReBarWindow32 -> MSTaskSwWClass -> MSTaskListWClass)
                // so opened window buttons stop cleanly to the left of the speed tray widget.
                IntPtr rebarHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "ReBarWindow32", null);
                IntPtr taskSwHwnd = IntPtr.Zero;
                if (rebarHwnd != IntPtr.Zero)
                {
                    taskSwHwnd = FindWindowEx(rebarHwnd, IntPtr.Zero, "MSTaskSwWClass", null);
                }
                if (taskSwHwnd == IntPtr.Zero)
                {
                    taskSwHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "MSTaskSwWClass", null);
                }

                if (taskSwHwnd != IntPtr.Zero)
                {
                    IntPtr taskListHwnd = FindWindowEx(taskSwHwnd, IntPtr.Zero, "MSTaskListWClass", null);
                    ClampRightEdgeLeftOfOverlay(taskListHwnd, targetScreenLeft);
                    ClampRightEdgeLeftOfOverlay(taskSwHwnd, targetScreenLeft);
                }

                ClampRightEdgeLeftOfOverlay(rebarHwnd, targetScreenLeft);
            }
            catch { }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_config.IsPinnedToTaskbar && !_config.IsLocked && e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
                SavePosition();
            }
        }

        private void TaskbarOverlayWindow_LocationChanged(object sender, EventArgs e)
        {
            SavePosition();
        }

        private void SavePosition()
        {
            if (_isInternalPositioning) return;
            if (_config != null && !_config.IsPinnedToTaskbar && IsLoaded && Left > 0 && Top > 0)
            {
                if (Math.Abs(_config.OverlayX - Left) > 1 || Math.Abs(_config.OverlayY - Top) > 1)
                {
                    _config.OverlayX = Left;
                    _config.OverlayY = Top;
                }
            }
        }

        private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_openMainWindowAction != null)
            {
                _openMainWindowAction();
            }
        }

        private void MenuOpenApp_Click(object sender, RoutedEventArgs e)
        {
            if (_openMainWindowAction != null)
            {
                _openMainWindowAction();
            }
        }

        private void MenuDockTaskbar_Click(object sender, RoutedEventArgs e)
        {
            DockToTaskbar();
        }

        private void MenuToggleLock_Click(object sender, RoutedEventArgs e)
        {
            _config.IsLocked = !_config.IsLocked;
            ApplyConfig();
        }

        private void MenuHide_Click(object sender, RoutedEventArgs e)
        {
            _config.ShowOverlay = false;
            ApplyConfig();
        }
    }
}
