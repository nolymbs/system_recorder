using System;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace MouseAndKeyCounter.Services
{
    public static class StartupService
    {
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string PrimaryAppName = "SystemRecorder";
        private const string LegacyAppName = "MouseAndKeyCounter";

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false))
                {
                    if (key != null)
                    {
                        object val1 = key.GetValue(PrimaryAppName);
                        if (val1 != null) return true;

                        object val2 = key.GetValue(LegacyAppName);
                        if (val2 != null) return true;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("StartupService.IsStartupEnabled: " + ex.Message);
            }
            return false;
        }

        public static void SetStartup(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true))
                {
                    if (key == null) return;

                    if (enable)
                    {
                        string exePath = GetExecutablePath();
                        string command = string.Format("\"{0}\" --minimized", exePath);
                        key.SetValue(PrimaryAppName, command);
                        // Clean up legacy key so Windows never launches duplicate instances on startup
                        if (key.GetValue(LegacyAppName) != null) key.DeleteValue(LegacyAppName, false);
                    }
                    else
                    {
                        if (key.GetValue(PrimaryAppName) != null) key.DeleteValue(PrimaryAppName, false);
                        if (key.GetValue(LegacyAppName) != null) key.DeleteValue(LegacyAppName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("StartupService.SetStartup: " + ex.Message);
            }
        }

        public static void EnsureStartupCommandHasMinimized()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true))
                {
                    if (key == null) return;

                    // Clean up legacy duplicate name
                    if (key.GetValue(LegacyAppName) != null)
                    {
                        key.DeleteValue(LegacyAppName, false);
                    }

                    object val = key.GetValue(PrimaryAppName);
                    if (val != null)
                    {
                        string s = val.ToString();
                        if (!s.Contains("--minimized") && !s.Contains("/minimized"))
                        {
                            string exePath = GetExecutablePath();
                            string command = string.Format("\"{0}\" --minimized", exePath);
                            key.SetValue(PrimaryAppName, command);
                        }
                    }
                }
            }
            catch { }
        }

        public static string GetExecutablePath()
        {
            try
            {
                // If installed in Program Files, prefer that target so boot launches the installed app
                string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string installedPath = Path.Combine(progFiles, "SystemRecorder", "SystemRecorder.exe");
                if (File.Exists(installedPath))
                {
                    return installedPath;
                }
            }
            catch { }

            Assembly entryAssembly = Assembly.GetEntryAssembly();
            return (entryAssembly != null) ? entryAssembly.Location :
                   System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
        }
    }
}
