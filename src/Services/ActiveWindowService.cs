using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MouseAndKeyCounter.Services
{
    public class ActiveWindowService
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private readonly Dictionary<uint, string> _nameCache = new Dictionary<uint, string>();
        private string _lastActiveProgram = "Desktop / Idle";
        public string CurrentActiveProgram { get { return _lastActiveProgram; } }

        public string CheckActiveProgram()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return _lastActiveProgram;

                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return _lastActiveProgram;

                string cached;
                if (_nameCache.TryGetValue(pid, out cached))
                {
                    _lastActiveProgram = cached;
                    return cached;
                }

                string name = ResolveProgramName(pid);
                _nameCache[pid] = name;
                _lastActiveProgram = name;
                return name;
            }
            catch
            {
                return _lastActiveProgram;
            }
        }

        private string ResolveProgramName(uint pid)
        {
            try
            {
                using (Process proc = Process.GetProcessById((int)pid))
                {
                    string pName = proc.ProcessName.ToLowerInvariant();

                    // Known clean mapping
                    switch (pName)
                    {
                        case "chrome": return "Google Chrome";
                        case "msedge": return "Microsoft Edge";
                        case "firefox": return "Mozilla Firefox";
                        case "brave": return "Brave Browser";
                        case "opera": return "Opera Browser";
                        case "explorer": return "File Explorer";
                        case "vlc": return "VLC media player";
                        case "code": return "Visual Studio Code";
                        case "devenv": return "Visual Studio";
                        case "notepad": return "Notepad";
                        case "cmd": return "Command Prompt";
                        case "powershell": case "pwsh": return "PowerShell";
                        case "discord": return "Discord";
                        case "spotify": return "Spotify";
                        case "steam": case "steamwebhelper": return "Steam";
                        case "taskmgr": return "Task Manager";
                        case "photoshop": return "Adobe Photoshop";
                        case "blender": return "Blender";
                    }

                    // Try FileDescription from main module if accessible
                    try
                    {
                        if (proc.MainModule != null && proc.MainModule.FileVersionInfo != null)
                        {
                            string desc = proc.MainModule.FileVersionInfo.FileDescription;
                            if (!string.IsNullOrEmpty(desc) && desc.Trim().Length > 0)
                            {
                                return desc.Trim();
                            }
                        }
                    }
                    catch { }

                    // Format ProcessName with first letter capitalized
                    if (!string.IsNullOrEmpty(proc.ProcessName))
                    {
                        string raw = proc.ProcessName;
                        return char.ToUpper(raw[0]) + raw.Substring(1);
                    }
                }
            }
            catch { }
            return "Application (" + pid + ")";
        }

        public static string FormatDuration(long totalSeconds)
        {
            if (totalSeconds <= 0) return "0m";
            long hours = totalSeconds / 3600;
            long mins = (totalSeconds % 3600) / 60;
            if (hours > 0)
            {
                return string.Format("{0}h {1:D2}m", hours, mins);
            }
            long secs = totalSeconds % 60;
            if (mins > 0)
            {
                return string.Format("{0}m", mins);
            }
            return string.Format("{0}s", secs);
        }
    }
}
