using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public static class SystemInfoService
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        private static SystemSpecInfo _cached;

        /// <summary>
        /// Collects static hardware and OS specifications cleanly from Win32 and Registry without WMI lag.
        /// </summary>
        public static SystemSpecInfo Collect(string overrideWindowsUsername = null)
        {
            if (_cached != null)
            {
                if (!string.IsNullOrEmpty(overrideWindowsUsername))
                    _cached.WindowsUsername = overrideWindowsUsername;
                return _cached;
            }

            var info = new SystemSpecInfo();
            try
            {
                string winUser = !string.IsNullOrEmpty(overrideWindowsUsername)
                    ? overrideWindowsUsername
                    : Environment.UserName;
                info.WindowsUsername = winUser ?? "";
                info.MachineName = Environment.MachineName ?? "";
                info.Architecture = Environment.Is64BitOperatingSystem ? "64-bit (x64)" : "32-bit (x86)";
                info.WindowsVersion = GetWindowsVersionString();
                info.CpuName = GetCpuNameString();
                info.TotalRam = GetTotalRamString();
                info.GpuName = GetGpuNameString();
                info.AppVersion = InstallService.AppVersion;
            }
            catch { }

            _cached = info;
            return info;
        }

        private static string GetWindowsVersionString()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (key != null)
                    {
                        string product = (key.GetValue("ProductName") ?? "Windows").ToString();
                        string displayVer = (key.GetValue("DisplayVersion") ?? key.GetValue("ReleaseId") ?? "").ToString();
                        string buildStr = (key.GetValue("CurrentBuildNumber") ?? key.GetValue("CurrentBuild") ?? "").ToString();
                        object ubr = key.GetValue("UBR");

                        int buildNum = 0;
                        if (int.TryParse(buildStr, out buildNum) && buildNum >= 22000 && product.Contains("Windows 10"))
                        {
                            product = product.Replace("Windows 10", "Windows 11");
                        }

                        string fullBuild = ubr != null ? string.Format("{0}.{1}", buildStr, ubr) : buildStr;
                        if (!string.IsNullOrEmpty(displayVer))
                            return string.Format("{0} {1} (Build {2})", product, displayVer, fullBuild);
                        if (!string.IsNullOrEmpty(fullBuild))
                            return string.Format("{0} (Build {1})", product, fullBuild);
                        return product;
                    }
                }
            }
            catch { }

            return Environment.OSVersion.VersionString;
        }

        private static string GetCpuNameString()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false))
                {
                    if (key != null)
                    {
                        string name = (key.GetValue("ProcessorNameString") ?? "").ToString().Trim();
                        if (!string.IsNullOrEmpty(name))
                        {
                            return string.Format("{0} ({1} Cores)", name, Environment.ProcessorCount);
                        }
                    }
                }
            }
            catch { }

            return string.Format("{0} Logical Processors", Environment.ProcessorCount);
        }

        private static string GetTotalRamString()
        {
            try
            {
                MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(mem) && mem.ullTotalPhys > 0)
                {
                    double gb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    return string.Format("{0:F1} GB", gb);
                }
            }
            catch { }
            return "Unknown";
        }

        private static string GetGpuNameString()
        {
            try
            {
                string baseKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(baseKey, false))
                {
                    if (cls != null)
                    {
                        foreach (string subName in cls.GetSubKeyNames())
                        {
                            if (!char.IsDigit(subName[0])) continue;
                            using (RegistryKey sub = cls.OpenSubKey(subName, false))
                            {
                                if (sub != null)
                                {
                                    object desc = sub.GetValue("DriverDesc");
                                    if (desc != null && !string.IsNullOrEmpty(desc.ToString()))
                                    {
                                        return desc.ToString().Trim();
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return "Standard Display Adapter";
        }
    }
}
