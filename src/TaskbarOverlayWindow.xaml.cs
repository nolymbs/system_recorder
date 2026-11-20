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

        private readonly OverlayConfig _config;
        private readonly Action _openMainWindowAction;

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
            if (_config.OverlayX >= 0 && _config.OverlayY >= 0)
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
            PnlUpload.Visibility = _config.ShowUpload ? Visibility.Visible : Visibility.Collapsed;
            PnlDownload.Visibility = _config.ShowDownload ? Visibility.Visible : Visibility.Collapsed;

            try
            {
                if (!string.IsNullOrEmpty(_config.FontFamily))
                {
                    FontFamily = new FontFamily(_config.FontFamily);
                }
                if (_config.FontSize >= 7 && _config.FontSize <= 24)
                {
                    FontSize = _config.FontSize;
                }

                if (!string.IsNullOrEmpty(_config.ColorCpu))
                    TxtCpu.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorCpu);
                if (!string.IsNullOrEmpty(_config.ColorRam))
                    TxtRam.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorRam);
                if (!string.IsNullOrEmpty(_config.ColorUpload))
                    TxtUpload.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorUpload);
                if (!string.IsNullOrEmpty(_config.ColorDownload))
                    TxtDownload.Foreground = (Brush)new BrushConverter().ConvertFromString(_config.ColorDownload);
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
                OverlayPill.CornerRadius = new CornerRadius(6);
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
                        this.Height = Math.Max(28, tbHeight - 2);

                        if (trayHwnd != IntPtr.Zero && GetWindowRect(trayHwnd, out trayRect))
                        {
                            Left = Math.Max(0, trayRect.Left - ActualWidth - 6);
                            Top = tbRect.Top + ((tbHeight - ActualHeight) / 2);
                        }
                        else
                        {
                            Left = Math.Max(0, tbRect.Right - ActualWidth - 140);
                            Top = tbRect.Top + ((tbHeight - ActualHeight) / 2);
                        }
                        SavePosition();
                        return;
                    }
                }
            }
            catch { }

            // Fallback: bottom right of primary screen
            Left = SystemParameters.WorkArea.Right - ActualWidth - 10;
            Top = SystemParameters.WorkArea.Bottom - ActualHeight - 4;
            SavePosition();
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
