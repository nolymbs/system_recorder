using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MouseAndKeyCounter.Services;
using Forms = System.Windows.Forms;

namespace MouseAndKeyCounter
{
    public partial class InstallerWindow : Window
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;

        public InstallerWindow()
        {
            try
            {
                InitializeComponent();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Installer initialization error: " + ex.ToString());
            }

            try
            {
                TxtInstallPath.Text = InstallService.GetDefaultInstallDirectory();
            }
            catch { }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWindowAndTaskbarIcon();
        }

        private void ApplyWindowAndTaskbarIcon()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath))
                {
                    if (ico != null)
                    {
                        this.Icon = Imaging.CreateBitmapSourceFromHIcon(
                            ico.Handle,
                            Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero)
                        {
                            SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, ico.Handle);
                            SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, ico.Handle);
                        }
                    }
                }
            }
            catch { }
        }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            using (Forms.FolderBrowserDialog fbd = new Forms.FolderBrowserDialog())
            {
                fbd.SelectedPath = TxtInstallPath.Text;
                if (fbd.ShowDialog() == Forms.DialogResult.OK)
                {
                    TxtInstallPath.Text = Path.Combine(fbd.SelectedPath, "SystemRecorder");
                }
            }
        }

        private void BtnRunPortable_Click(object sender, RoutedEventArgs e)
        {
            // Run main window directly without installation
            MainWindow main = new MainWindow(false);
            Application.Current.MainWindow = main;
            main.ShowWindow();
            this.Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        private void BtnInstall_Click(object sender, RoutedEventArgs e)
        {
            string targetDir = TxtInstallPath.Text.Trim();
            bool createDesktop = ChkDesktopShortcut.IsChecked == true;
            bool createStartMenu = ChkStartMenuShortcut.IsChecked == true;
            bool startWithWindows = ChkStartWithWindows.IsChecked == true;
            bool launchNow = ChkLaunchNow.IsChecked == true;

            // If installing into Program Files and not running as admin, elevate via UAC
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (targetDir.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase) && !InstallService.IsAdministrator())
            {
                string args = string.Format("--install --dir \"{0}\"", targetDir);
                if (createDesktop) args += " --desktop";
                if (createStartMenu) args += " --startmenu";
                if (startWithWindows) args += " --startup";
                if (launchNow) args += " --launch";

                if (InstallService.RelaunchAsAdministrator(args))
                {
                    Application.Current.Shutdown();
                    return;
                }
            }

            BtnInstall.IsEnabled = false;
            BtnBrowse.IsEnabled = false;
            BtnRunPortable.IsEnabled = false;
            PrgInstall.Visibility = Visibility.Visible;
            PrgInstall.IsIndeterminate = true;
            TxtStatus.Text = "Installing System Recorder to Program Files...";

            string error;
            bool success = InstallService.PerformInstall(targetDir, createDesktop, createStartMenu, startWithWindows, out error);

            PrgInstall.IsIndeterminate = false;
            PrgInstall.Value = 100;

            if (success)
            {
                TxtStatus.Text = "Installation successful! System Recorder is ready.";

                if (launchNow)
                {
                    string targetExe = Path.Combine(targetDir, "SystemRecorder.exe");
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(targetExe);
                        psi.WorkingDirectory = targetDir;
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Installed successfully, but failed to start process: " + ex.Message);
                    }
                }

                Application.Current.Shutdown();
            }
            else
            {
                TxtStatus.Text = "Installation failed: " + error;
                BtnInstall.IsEnabled = true;
                BtnBrowse.IsEnabled = true;
                BtnRunPortable.IsEnabled = true;
                MessageBox.Show("Installation failed:\n" + error, "Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
