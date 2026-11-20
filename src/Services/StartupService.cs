using System;
using System.Reflection;
using Microsoft.Win32;

namespace MouseAndKeyCounter.Services
{
    public static class StartupService
    {
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "MouseAndKeyCounter";

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false))
                {
                    if (key != null)
                    {
                        object value = key.GetValue(AppName);
                        return value != null;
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
                        Assembly entryAssembly = Assembly.GetEntryAssembly();
                        string exePath = (entryAssembly != null) ? entryAssembly.Location :
                                         System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                        string command = string.Format("\"{0}\" --minimized", exePath);
                        key.SetValue(AppName, command);
                    }
                    else
                    {
                        if (key.GetValue(AppName) != null)
                        {
                            key.DeleteValue(AppName, false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("StartupService.SetStartup: " + ex.Message);
            }
        }
    }
}
