using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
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

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private readonly OverlayConfig _config;
        private readonly Action _openMainWindowAction;
        private int _dockCounter = 0;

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
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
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

            Visibility = _config.ShowOverlay ? Visibility.Visible : Visibility.Collapsed;
        }

        public void UpdateMetrics(double cpu, double ram, double upSpeed, double downSpeed)
        {
            if (PnlCpu.Visibility == Visibility.Visible)
            {
                TxtCpu.Text = string.Format("{0:F0}%", cpu);
            }
            if (PnlRam.Visibility == Visibility.Visible)
            {
                TxtRam.Text = string.Format("{0:F0}%", ram);
            }
            if (PnlUpload.Visibility == Visibility.Visible)
            {
                TxtUpload.Text = NetworkMonitorService.FormatSpeed(upSpeed);
            }
            if (PnlDownload.Visibility == Visibility.Visible)
            {
                TxtDownload.Text = NetworkMonitorService.FormatSpeed(downSpeed);
            }

            if (_config.IsPinnedToTaskbar)
            {
                _dockCounter++;
                if (_dockCounter % 2 == 0) // Keep taskbar alignment locked and space reserved
                {
                    DockToTaskbar();
                }
            }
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

                        UpdateLayout();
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

                        Left = targetLeft;
                        Top = targetTop;

                        ReserveTaskbarSpace(taskbarHwnd, targetLeft);
                        SavePosition();
                        return;
                    }
                }
            }
            catch { }

            // Fallback: bottom right of primary screen
            Left = SystemParameters.WorkArea.Right - (ActualWidth > 0 ? ActualWidth : 125) - 10;
            Top = SystemParameters.WorkArea.Bottom - (ActualHeight > 0 ? ActualHeight : 32) - 4;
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
                _config.OverlayX = Left;
                _config.OverlayY = Top;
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
