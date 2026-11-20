using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using MouseAndKeyCounter.Services;

namespace MouseAndKeyCounter
{
    public partial class App : Application
    {
        private const string AppMutexName = "MouseAndKeyCounter_SingleInstance_Mutex";
        private const string AppShowEventName = "MouseAndKeyCounter_ShowEvent";

        private Mutex _appMutex;
        private EventWaitHandle _showEvent;
        private Thread _ipcThread;
        private volatile bool _isRunning = true;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool isUninstall = false;
            bool silentUninstall = false;
            bool isSetup = false;
            bool startMinimized = false;

            string exeName = string.Empty;
            try
            {
                exeName = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName);
            }
            catch { }

            if (exeName.IndexOf("setup", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                isSetup = true;
            }

            foreach (string arg in e.Args)
            {
                if (arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    isUninstall = true;
                }
                else if (arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/s", StringComparison.OrdinalIgnoreCase))
                {
                    silentUninstall = true;
                }
                else if (arg.Equals("--setup", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/setup", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("--install", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/install", StringComparison.OrdinalIgnoreCase))
                {
                    isSetup = true;
                }
                else if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/minimized", StringComparison.OrdinalIgnoreCase))
                {
                    startMinimized = true;
                }
            }

            if (isUninstall)
            {
                InstallService.PerformUninstall(silentUninstall);
                Shutdown();
                return;
            }

            if (isSetup)
            {
                InstallerWindow installer = new InstallerWindow();
                installer.Show();
                return;
            }

            bool createdNew;
            _appMutex = new Mutex(true, AppMutexName, out createdNew);

            if (!createdNew)
            {
                // App already running - signal existing background instance to show its window
                try
                {
                    EventWaitHandle evt = EventWaitHandle.OpenExisting(AppShowEventName);
                    evt.Set();
                    evt.Close();
                }
                catch
                {
                    BringExistingToFront();
                }
                Shutdown();
                return;
            }

            // Keep the application running in background tray even when window is hidden
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            base.OnStartup(e);

            MainWindow mainWindow = new MainWindow(startMinimized);
            MainWindow = mainWindow;

            // Start IPC listener so launching the app again brings the window to front even if hidden
            StartIpcListener(mainWindow);

            if (!startMinimized)
            {
                mainWindow.ShowWindow();
            }
        }

        private void StartIpcListener(MainWindow mainWindow)
        {
            try
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppShowEventName);
                _ipcThread = new Thread(delegate()
                {
                    while (_isRunning)
                    {
                        if (_showEvent != null && _showEvent.WaitOne(500))
                        {
                            if (!_isRunning) break;
                            Dispatcher.BeginInvoke((Action)delegate()
                            {
                                if (mainWindow != null)
                                {
                                    mainWindow.ShowWindow();
                                }
                            });
                        }
                    }
                });
                _ipcThread.IsBackground = true;
                _ipcThread.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("IPC Listener start failed: " + ex.Message);
            }
        }

        private void BringExistingToFront()
        {
            try
            {
                Process current = Process.GetCurrentProcess();
                foreach (Process process in Process.GetProcessesByName(current.ProcessName))
                {
                    if (process.Id != current.Id && process.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(process.MainWindowHandle, SW_RESTORE);
                        SetForegroundWindow(process.MainWindowHandle);
                        break;
                    }
                }
            }
            catch { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _isRunning = false;
            if (_showEvent != null)
            {
                try
                {
                    _showEvent.Set();
                    _showEvent.Close();
                }
                catch { }
                _showEvent = null;
            }

            if (_appMutex != null)
            {
                try
                {
                    _appMutex.ReleaseMutex();
                    _appMutex.Close();
                }
                catch { }
                _appMutex = null;
            }

            base.OnExit(e);
        }
    }
}
