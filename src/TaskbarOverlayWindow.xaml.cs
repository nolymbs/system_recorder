using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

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

        public TaskbarOverlayWindow(OverlayConfig config, Action openMainWindowAction)
        {
            InitializeComponent();
            _config = config;
            _openMainWindowAction = openMainWindowAction;

            ApplyConfig();
            Loaded += TaskbarOverlayWindow_Loaded;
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
                Left = _config.OverlayX;
                Top = _config.OverlayY;
            }
            else
            {
                DockToTaskbar();
            }

            // Real-time monitoring to detect fullscreen games and media (400ms tick)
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
                // Native taskbar item mode: transparent background, zero border, arrow cursor, and docked
                OverlayPill.Background = (Brush)new BrushConverter().ConvertFromString("#01000000");
                OverlayPill.BorderThickness = new Thickness(0);
                OverlayPill.CornerRadius = new CornerRadius(0);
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
                    if (_dockCounter % 10 == 0) // Re-verify alignment every 10 seconds instead of every 2s
                    {
                        DockToTaskbar();
                    }
                }

                CheckFullscreenAndTaskbarVisibility();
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

                bool covered = IsFullscreenOrTaskbarCovered();

                if (covered)
                {
                    if (!_isTemporarilyHidden)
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
                        if (_config.IsPinnedToTaskbar)
                        {
                            DockToTaskbar();
                        }
                    }
                }
            }
            catch { }
        }

        private bool IsFullscreenOrTaskbarCovered()
        {
            try
            {
                IntPtr taskbarHwnd = FindWindow("Shell_TrayWnd", null);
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
                    uint fgPid = 0;
                    GetWindowThreadProcessId(fgHwnd, out fgPid);

                    // If foreground window belongs to Windows Shell (explorer.exe), it is NOT a game
                    if (shellPid == 0 || fgPid != shellPid)
                    {
                        StringBuilder sbClass = new StringBuilder(256);
                        GetClassName(fgHwnd, sbClass, sbClass.Capacity);
                        string className = sbClass.ToString();

                        // Ignore desktop, shell worker, and shell flyout windows
                        if (!IsShellOrSystemWindow(className))
                        {
                            if (IsWindowVisible(fgHwnd) && !IsIconic(fgHwnd))
                            {
                                RECT fgRect;
                                if (GetWindowRect(fgHwnd, out fgRect))
                                {
                                    // 1. Check if foreground window covers taskbar rectangle completely
                                    if (fgRect.Left <= tbRect.Left + 2 && fgRect.Right >= tbRect.Right - 2 &&
                                        fgRect.Top <= tbRect.Top + 2 && fgRect.Bottom >= tbRect.Bottom - 2)
                                    {
                                        return true;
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
                   className.IndexOf("Overflow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Flyout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Shell_LightDismiss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("Windows.UI.Core", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   className.IndexOf("PopupHost", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void DockToTaskbar()
        {
            try
            {
                IntPtr taskbarHwnd = FindWindow("Shell_TrayWnd", null);
                if (taskbarHwnd != IntPtr.Zero)
                {
                    RECT tbRect;
                    if (GetWindowRect(taskbarHwnd, out tbRect))
                    {
                        IntPtr trayHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                        RECT trayRect;
                        double tbHeight = tbRect.Bottom - tbRect.Top;

                        double targetW = Width > 0 ? Width : 146;
                        double targetH = Height > 0 ? Height : Math.Max(26, tbHeight - 4);

                        int targetLeft = 0;
                        int targetTop = (int)(tbRect.Top + ((tbHeight - targetH) / 2));

                        if (trayHwnd != IntPtr.Zero && GetWindowRect(trayHwnd, out trayRect))
                        {
                            targetLeft = Math.Max(0, trayRect.Left - (int)targetW - 6);
                        }
                        else
                        {
                            targetLeft = Math.Max(0, tbRect.Right - (int)targetW - 120);
                        }

                        IntPtr myHwnd = IntPtr.Zero;
                        try { myHwnd = new WindowInteropHelper(this).Handle; } catch { }

                        if (myHwnd != IntPtr.Zero)
                        {
                            RECT myRect;
                            bool needsMoveOrResize = true;
                            if (GetWindowRect(myHwnd, out myRect))
                            {
                                int curW = myRect.Right - myRect.Left;
                                int curH = myRect.Bottom - myRect.Top;
                                needsMoveOrResize =
                                    Math.Abs(myRect.Left - targetLeft) > 1 ||
                                    Math.Abs(myRect.Top - targetTop) > 1 ||
                                    Math.Abs(curW - (int)targetW) > 1 ||
                                    Math.Abs(curH - (int)targetH) > 1;
                            }

                            if (needsMoveOrResize)
                            {
                                // Keep topmost without forcing SWP_SHOWWINDOW repeatedly if already visible
                                uint flags = SWP_NOACTIVATE;
                                if (Visibility != Visibility.Visible) flags |= SWP_SHOWWINDOW;
                                SetWindowPos(myHwnd, HWND_TOPMOST, targetLeft, targetTop, (int)targetW, (int)targetH, flags);
                            }
                        }

                        if (Math.Abs(Left - targetLeft) > 1) Left = targetLeft;
                        if (Math.Abs(Top - targetTop) > 1) Top = targetTop;

                        ReserveTaskbarSpace(taskbarHwnd, targetLeft);
                        SavePosition();
                        return;
                    }
                }
            }
            catch { }

            // Fallback: bottom right of primary screen
            double fbW = ActualWidth > 0 ? ActualWidth : 125;
            double fbH = ActualHeight > 0 ? ActualHeight : 32;
            double fbLeft = SystemParameters.WorkArea.Right - fbW - 10;
            double fbTop = SystemParameters.WorkArea.Bottom - fbH - 4;
            if (Math.Abs(Left - fbLeft) > 1) Left = fbLeft;
            if (Math.Abs(Top - fbTop) > 1) Top = fbTop;
            SavePosition();
        }

        private void ReserveTaskbarSpace(IntPtr taskbarHwnd, int targetScreenLeft)
        {
            try
            {
                // In classic taskbar (Windows 10 / ExplorerPatcher / StartAllBack):
                // Shell_TrayWnd -> ReBarWindow32 -> MSTaskSwWClass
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
                    RECT taskSwRect;
                    if (GetWindowRect(taskSwHwnd, out taskSwRect))
                    {
                        if (taskSwRect.Right > targetScreenLeft)
                        {
                            int newWidth = Math.Max(50, targetScreenLeft - taskSwRect.Left - 4);
                            SetWindowPos(taskSwHwnd, IntPtr.Zero, 0, 0, newWidth, taskSwRect.Bottom - taskSwRect.Top,
                                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                    }
                }

                if (rebarHwnd != IntPtr.Zero)
                {
                    RECT rebarRect;
                    if (GetWindowRect(rebarHwnd, out rebarRect))
                    {
                        if (rebarRect.Right > targetScreenLeft)
                        {
                            int newWidth = Math.Max(50, targetScreenLeft - rebarRect.Left - 4);
                            SetWindowPos(rebarHwnd, IntPtr.Zero, 0, 0, newWidth, rebarRect.Bottom - rebarRect.Top,
                                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                    }
                }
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
            if (_config != null && IsLoaded && Left > 0 && Top > 0)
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
