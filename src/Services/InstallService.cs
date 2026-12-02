using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace MouseAndKeyCounter.Services
{
    // Native Windows Shell COM interfaces for clean shortcut creation (No WScript.Shell reflection)
    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, out IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    internal interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        void IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder ppszFileName);
    }

    public static class InstallService
    {
        public const string AppDisplayName = "System Recorder";
        public const string AppVersion = "2.0.0";
        public const string AppPublisher = "System Recorder Project";
        public const string AppRegistryKey = "SystemRecorder";

        public static string GetDefaultInstallDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "SystemRecorder");
        }

        public static string GetInstalledExePath()
        {
            return Path.Combine(GetDefaultInstallDirectory(), "SystemRecorder.exe");
        }

        public static bool IsAdministrator()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static bool RelaunchAsAdministrator(string args)
        {
            try
            {
                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = currentExe,
                    Arguments = args,
                    Verb = "runas",
                    UseShellExecute = true
                };
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("RelaunchAsAdministrator error: " + ex.Message);
                return false;
            }
        }

        public static bool IsRunningFromInstalledLocation()
        {
            try
            {
                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                string installedDir = GetDefaultInstallDirectory();
                return currentExe.StartsWith(installedDir, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsRegisteredInWindows()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey, false))
                {
                    if (key != null) return true;
                }

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey, false))
                {
                    return key != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void CreateShellShortcut(string shortcutPath, string targetPath, string workingDir, string description, string iconPath)
        {
            try
            {
                IShellLinkW link = (IShellLinkW)new ShellLink();
                link.SetPath(targetPath);
                link.SetWorkingDirectory(workingDir);
                link.SetDescription(description);

                if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                {
                    link.SetIconLocation(iconPath, 0);
                }
                else
                {
                    link.SetIconLocation(targetPath, 0);
                }

                IPersistFile persistFile = (IPersistFile)link;
                persistFile.Save(shortcutPath, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("CreateShellShortcut error: " + ex.Message);
            }
        }

        public static bool PerformInstall(string targetDir, bool createDesktop, bool createStartMenu, bool startWithWindows, out string errorMessage)
        {
            return PerformInstall(targetDir, createDesktop, createStartMenu, startWithWindows, out errorMessage, null);
        }

        public static bool PerformInstall(string targetDir, bool createDesktop, bool createStartMenu, bool startWithWindows, out string errorMessage, InstallSeedConfig seed)
        {
            errorMessage = null;

            try
            {
                if (string.IsNullOrEmpty(targetDir))
                {
                    targetDir = GetDefaultInstallDirectory();
                }

                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                string resDir = Path.Combine(targetDir, "Resources");
                if (!Directory.Exists(resDir))
                {
                    Directory.CreateDirectory(resDir);
                }

                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                string targetExe = Path.Combine(targetDir, "SystemRecorder.exe");
                string targetIcon = Path.Combine(resDir, "app.ico");

                // 1. Copy application executable
                if (!currentExe.Equals(targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    // Kill other instances if running
                    CloseRunningInstances();
                    File.Copy(currentExe, targetExe, true);
                }

                // Write seed profile next to installed exe so first run inherits installer details even across UAC user switches
                if (seed != null)
                {
                    try
                    {
                        string seedPath = Path.Combine(targetDir, "install_profile.json");
                        var js = new System.Web.Script.Serialization.JavaScriptSerializer();
                        File.WriteAllText(seedPath, js.Serialize(seed), Encoding.UTF8);
                    }
                    catch { }
                }

                // Also maintain legacy name if needed
                string legacyTargetExe = Path.Combine(targetDir, "MouseAndKeyCounter.exe");
                try
                {
                    if (!File.Exists(legacyTargetExe)) File.Copy(currentExe, legacyTargetExe, true);
                }
                catch { }

                // 2. Extract or copy application icon
                ExtractApplicationIcon(targetIcon);

                // 3. Create Shortcuts
                string desktopFolder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string startMenuFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs");

                if (createDesktop)
                {
                    string lnk = Path.Combine(desktopFolder, "System Recorder.lnk");
                    CreateShellShortcut(lnk, targetExe, targetDir, "System Recorder - Keystroke, Mouse & System Monitor", targetIcon);
                }

                if (createStartMenu)
                {
                    string lnk = Path.Combine(startMenuFolder, "System Recorder.lnk");
                    CreateShellShortcut(lnk, targetExe, targetDir, "System Recorder - Keystroke, Mouse & System Monitor", targetIcon);
                }

                bool customLockActive = seed != null && seed.SyncConfig != null &&
                                        !string.IsNullOrWhiteSpace(seed.SyncConfig.CustomServerUrl) &&
                                        !string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordHash);
                if (customLockActive)
                {
                    // Custom company backend mode always enforces Start with Windows ON
                    startWithWindows = true;
                }

                // 4. Register Windows Startup (Run key under HKCU so it runs without UAC prompt on boot)
                using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (runKey != null)
                    {
                        // Clean up legacy duplicate name
                        if (runKey.GetValue("MouseAndKeyCounter") != null)
                        {
                            runKey.DeleteValue("MouseAndKeyCounter", false);
                        }

                        if (startWithWindows)
                        {
                            string cmd = string.Format("\"{0}\" --minimized", targetExe);
                            runKey.SetValue(AppRegistryKey, cmd);
                        }
                        else
                        {
                            runKey.DeleteValue(AppRegistryKey, false);
                        }
                    }
                }

                // 5. Register in Windows "Installed Programs" (Control Panel & Settings Apps list)
                RegisterInWindowsUninstall(targetDir, targetExe, targetIcon, seed);

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private static void RegisterInWindowsUninstall(string installDir, string exePath, string iconPath, InstallSeedConfig seed)
        {
            // Register in HKLM if running with admin rights
            try
            {
                string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey;
                using (RegistryKey key = Registry.LocalMachine.CreateSubKey(keyPath))
                {
                    if (key != null)
                    {
                        WriteUninstallValues(key, installDir, exePath, seed);
                    }
                }
            }
            catch { }

            // Always also register in HKCU
            try
            {
                string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey;
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key != null)
                    {
                        WriteUninstallValues(key, installDir, exePath, seed);
                    }
                }
            }
            catch { }
        }

        private static void WriteUninstallValues(RegistryKey key, string installDir, string exePath, InstallSeedConfig seed)
        {
            key.SetValue("DisplayName", AppDisplayName);
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", AppPublisher);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("DisplayIcon", string.Format("\"{0}\",0", exePath));
            key.SetValue("UninstallString", string.Format("\"{0}\" --uninstall", exePath));
            key.SetValue("QuietUninstallString", string.Format("\"{0}\" --uninstall --silent", exePath));
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            key.SetValue("HelpLink", "https://github.com/nolymbs/system_recorder");
            key.SetValue("URLInfoAbout", "https://github.com/nolymbs/system_recorder");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

            bool hasCustomLock = seed != null && seed.SyncConfig != null &&
                                 !string.IsNullOrWhiteSpace(seed.SyncConfig.CustomServerUrl) &&
                                 !string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordSalt) &&
                                 !string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordHash);
            if (hasCustomLock)
            {
                key.SetValue("CustomServerLock", 1, RegistryValueKind.DWord);
                key.SetValue("AdminLockSalt", seed.SyncConfig.AdminPasswordSalt);
                key.SetValue("AdminLockHash", seed.SyncConfig.AdminPasswordHash);
            }
            else
            {
                key.DeleteValue("CustomServerLock", false);
                key.DeleteValue("AdminLockSalt", false);
                key.DeleteValue("AdminLockHash", false);
            }

            try
            {
                long sizeBytes = new FileInfo(exePath).Length;
                key.SetValue("EstimatedSize", (int)(sizeBytes / 1024), RegistryValueKind.DWord);
            }
            catch { }
        }

        public static void UnregisterFromWindowsUninstall()
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey, false);
            }
            catch { }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppRegistryKey, false);
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MouseAndKeyCounter", false);
            }
            catch { }
        }

        public static bool PerformUninstall(bool silent)
        {
            string lockSalt, lockHash;
            bool isLocked = AdminAuthService.IsCustomServerLockEnabled(null, out lockSalt, out lockHash);

            if (silent && isLocked)
            {
                // Cannot silently bypass custom-domain admin password protection
                return false;
            }

            if (!silent)
            {
                MessageBoxResult result = MessageBox.Show(
                    "Are you sure you want to completely uninstall System Recorder from your PC?",
                    "Uninstall System Recorder",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result != MessageBoxResult.Yes)
                {
                    return false;
                }
            }

            // If installed in Program Files and not running as admin, relaunch with elevation first
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string currentExe = Process.GetCurrentProcess().MainModule.FileName;
            if (currentExe.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase) && !IsAdministrator())
            {
                if (RelaunchAsAdministrator(silent ? "--uninstall --silent" : "--uninstall"))
                {
                    Environment.Exit(0);
                    return true;
                }
            }

            if (!AdminAuthService.PromptAndVerifyAdminPassword(
                "Admin Password Required to Uninstall",
                "System Recorder is locked to a custom company server. Enter the initial Admin Password to uninstall:",
                null))
            {
                return false;
            }

            try
            {
                // Stop running background instance first so files are not locked
                CloseRunningInstances();
                // 1. Remove Desktop and Start Menu Shortcuts
                string desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "System Recorder.lnk");
                string legacyDesktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "Mouse and Key Press Counter.lnk");

                string startMenuLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs", "System Recorder.lnk");
                string legacyStartMenuLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs", "Mouse and Key Press Counter.lnk");

                try { if (File.Exists(desktopLnk)) File.Delete(desktopLnk); } catch { }
                try { if (File.Exists(legacyDesktopLnk)) File.Delete(legacyDesktopLnk); } catch { }
                try { if (File.Exists(startMenuLnk)) File.Delete(startMenuLnk); } catch { }
                try { if (File.Exists(legacyStartMenuLnk)) File.Delete(legacyStartMenuLnk); } catch { }

                // 2. Remove Startup Registry
                using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (runKey != null)
                    {
                        runKey.DeleteValue(AppRegistryKey, false);
                        runKey.DeleteValue("MouseAndKeyCounter", false);
                    }
                }

                // 3. Remove Windows Uninstall Registry
                UnregisterFromWindowsUninstall();

                // 4. Schedule directory removal if running from installed folder
                string installDir = Path.GetDirectoryName(currentExe);
                if (currentExe.StartsWith(GetDefaultInstallDirectory(), StringComparison.OrdinalIgnoreCase) ||
                    currentExe.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase))
                {
                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = string.Format("/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{0}\"", installDir),
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    Process.Start(psi);
                }

                if (!silent)
                {
                    MessageBox.Show(
                        "System Recorder has been successfully uninstalled from your computer.",
                        "Uninstalled",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                Environment.Exit(0);
                return true;
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    MessageBox.Show("Error during uninstallation: " + ex.Message, "Uninstall Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return false;
            }
        }

        private static void ExtractApplicationIcon(string destination)
        {
            try
            {
                // Try from local source directory first
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string localIco = Path.Combine(baseDir, "Resources", "app.ico");
                if (File.Exists(localIco))
                {
                    File.Copy(localIco, destination, true);
                    return;
                }

                // Extract embedded icon from AppIconHelper
                var ico = AppIconHelper.GetAppIcon();
                if (ico != null)
                {
                    using (FileStream fs = new FileStream(destination, FileMode.Create, FileAccess.Write))
                    {
                        ico.Save(fs);
                    }
                    return;
                }
            }
            catch { }
        }

        private static void CloseRunningInstances()
        {
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                Process[] procs = Process.GetProcesses();
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.Id != currentPid &&
                            (p.ProcessName.Equals("SystemRecorder", StringComparison.OrdinalIgnoreCase) ||
                             p.ProcessName.Equals("MouseAndKeyCounter", StringComparison.OrdinalIgnoreCase)))
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }
    }
}
