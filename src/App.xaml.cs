using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string AppID);

        private const int SW_RESTORE = 9;

        static App()
        {
            try
            {
                ResourceAssembly = typeof(App).Assembly;
            }
            catch { }

            // Resolve WPF BAML pack URIs if the executable has been renamed (e.g. to Setup.exe)
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
            {
                try
                {
                    AssemblyName requestedName = new AssemblyName(args.Name);
                    if (requestedName.Name.Equals("SystemRecorder", StringComparison.OrdinalIgnoreCase) ||
                        requestedName.Name.Equals("MouseAndKeyCounter", StringComparison.OrdinalIgnoreCase) ||
                        requestedName.Name.Equals("Setup", StringComparison.OrdinalIgnoreCase))
                    {
                        return Assembly.GetExecutingAssembly();
                    }
                }
                catch { }
                return null;
            };
        }

        public App()
        {
            DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
            {
                MessageBox.Show("Application Error:\n\n" + args.Exception.ToString(), "System Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            };

            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs args)
            {
                Exception ex = args.ExceptionObject as Exception;
                MessageBox.Show("Fatal Error:\n\n" + (ex != null ? ex.ToString() : "Unknown exception"), "System Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            };
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            try
            {
                SetCurrentProcessExplicitAppUserModelID("Nolymbs.SystemRecorder");
            }
            catch { }

            // Ensure startup registry entry has "--minimized"
            try
            {
                StartupService.EnsureStartupCommandHasMinimized();
            }
            catch { }

            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnStartup(e);

            bool isUninstall = false;
            bool silentUninstall = false;
            bool isSetup = false;
            bool startMinimized = false;
            string targetDirArg = null;
            string seedArg = null;
            bool createDesktopLnk = false;
            bool createStartMenuLnk = false;
            bool startWithWindowsLnk = false;
            bool launchNowLnk = false;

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

            for (int i = 0; i < e.Args.Length; i++)
            {
                string arg = e.Args[i];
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
                else if (arg.Equals("--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                {
                    targetDirArg = e.Args[++i];
                }
                else if (arg.Equals("--seed", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                {
                    seedArg = e.Args[++i];
                }
                else if (arg.Equals("--desktop", StringComparison.OrdinalIgnoreCase))
                {
                    createDesktopLnk = true;
                }
                else if (arg.Equals("--startmenu", StringComparison.OrdinalIgnoreCase))
                {
                    createStartMenuLnk = true;
                }
                else if (arg.Equals("--startup", StringComparison.OrdinalIgnoreCase))
                {
                    startWithWindowsLnk = true;
                }
                else if (arg.Equals("--launch", StringComparison.OrdinalIgnoreCase))
                {
                    launchNowLnk = true;
                }
                else if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/minimized", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("-minimized", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("--boot", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/boot", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("-boot", StringComparison.OrdinalIgnoreCase))
                {
                    startMinimized = true;
                }
            }

            // If Startup is enabled AND Windows was booted very recently (< 4 minutes ago), assume boot startup
            if (!startMinimized)
            {
                try
                {
                    int tickCount = Environment.TickCount & int.MaxValue;
                    // Within 4 minutes of Windows boot
                    if (tickCount > 0 && tickCount < 240000 && StartupService.IsStartupEnabled())
                    {
                        startMinimized = true;
                    }
                }
                catch { }
            }

            if (isUninstall)
            {
                InstallService.PerformUninstall(silentUninstall);
                Shutdown();
                return;
            }

            if (isSetup && !startMinimized)
            {
                if (!string.IsNullOrEmpty(targetDirArg))
                {
                    string err;
                    InstallSeedConfig seed = StorageService.DecodeSeedFromBase64(seedArg);
                    bool ok = InstallService.PerformInstall(targetDirArg, createDesktopLnk, createStartMenuLnk, startWithWindowsLnk, out err, seed);
                    if (ok && launchNowLnk)
                    {
                        string targetExe = Path.Combine(targetDirArg, "SystemRecorder.exe");
                        ProcessStartInfo psi = new ProcessStartInfo(targetExe);
                        psi.WorkingDirectory = targetDirArg;
                        Process.Start(psi);
                    }
                    Shutdown();
                    return;
                }

                InstallerWindow installer = new InstallerWindow();
                MainWindow = installer;
                installer.Closed += delegate(object s, EventArgs args) { Shutdown(); };
                installer.Show();
                return;
            }

            bool createdNew;
            _appMutex = new Mutex(true, AppMutexName, out createdNew);

            if (!createdNew)
            {
                if (startMinimized)
                {
                    // Boot startup / background invocation when instance is already running
                    // Silently exit without waking the existing instance!
                    Shutdown();
                    return;
                }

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
                _showEvent.Reset(); // Clear any stale signaled state from past sessions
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
