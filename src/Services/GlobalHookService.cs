using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MouseAndKeyCounter.Services
{
    public class PendingCounts
    {
        public long KeysAlpha;
        public long KeysOther;
        public long ClicksLeft;
        public long ClicksRight;

        public PendingCounts(long keysAlpha, long keysOther, long clicksLeft, long clicksRight)
        {
            KeysAlpha = keysAlpha;
            KeysOther = keysOther;
            ClicksLeft = clicksLeft;
            ClicksRight = clicksRight;
        }
    }

    public class GlobalHookService : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private IntPtr _keyboardHookHandle = IntPtr.Zero;
        private IntPtr _mouseHookHandle = IntPtr.Zero;

        // Keep references alive so GC does not collect delegates
        private HookProc _keyboardDelegate;
        private HookProc _mouseDelegate;

        public event Action KeyPressed;
        public event Action MouseClicked;

        private long _pendingKeysAlpha = 0;
        private long _pendingKeysOther = 0;
        private long _pendingClicksLeft = 0;
        private long _pendingClicksRight = 0;

        public void Start()
        {
            if (_keyboardHookHandle == IntPtr.Zero)
            {
                _keyboardDelegate = KeyboardHookCallback;
                IntPtr moduleHandle = IntPtr.Zero;
                try
                {
                    using (Process curProcess = Process.GetCurrentProcess())
                    using (ProcessModule curModule = curProcess.MainModule)
                    {
                        moduleHandle = GetModuleHandle(curModule.ModuleName);
                    }
                }
                catch { }

                _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardDelegate, moduleHandle, 0);
                if (_keyboardHookHandle == IntPtr.Zero)
                {
                    _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardDelegate, IntPtr.Zero, 0);
                }
            }

            if (_mouseHookHandle == IntPtr.Zero)
            {
                _mouseDelegate = MouseHookCallback;
                IntPtr moduleHandle = IntPtr.Zero;
                try
                {
                    using (Process curProcess = Process.GetCurrentProcess())
                    using (ProcessModule curModule = curProcess.MainModule)
                    {
                        moduleHandle = GetModuleHandle(curModule.ModuleName);
                    }
                }
                catch { }

                _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseDelegate, moduleHandle, 0);
                if (_mouseHookHandle == IntPtr.Zero)
                {
                    _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseDelegate, IntPtr.Zero, 0);
                }
            }
        }

        public void Stop()
        {
            if (_keyboardHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHookHandle);
                _keyboardHookHandle = IntPtr.Zero;
            }

            if (_mouseHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHookHandle);
                _mouseHookHandle = IntPtr.Zero;
            }
        }

        public PendingCounts FetchAndResetPending()
        {
            long kAlpha = Interlocked.Exchange(ref _pendingKeysAlpha, 0);
            long kOther = Interlocked.Exchange(ref _pendingKeysOther, 0);
            long cLeft = Interlocked.Exchange(ref _pendingClicksLeft, 0);
            long cRight = Interlocked.Exchange(ref _pendingClicksRight, 0);
            return new PendingCounts(kAlpha, kOther, cLeft, cRight);
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    try
                    {
                        KBDLLHOOKSTRUCT kbd = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                        uint vk = kbd.vkCode;

                        // Check if key is A-Z (Virtual-Key codes 0x41 to 0x5A)
                        if (vk >= 0x41 && vk <= 0x5A)
                        {
                            Interlocked.Increment(ref _pendingKeysAlpha);
                        }
                        else
                        {
                            Interlocked.Increment(ref _pendingKeysOther);
                        }

                        Action handler = KeyPressed;
                        if (handler != null) handler();
                    }
                    catch { }
                }
            }
            return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
        }

        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();

                if (msg == WM_LBUTTONDOWN)
                {
                    // Left click
                    Interlocked.Increment(ref _pendingClicksLeft);
                    Action mouseHandler = MouseClicked;
                    if (mouseHandler != null) mouseHandler();
                }
                else if (msg == WM_RBUTTONDOWN)
                {
                    // Right click
                    Interlocked.Increment(ref _pendingClicksRight);
                    Action mouseHandler = MouseClicked;
                    if (mouseHandler != null) mouseHandler();
                }
                // Scroll wheel movements (WM_MOUSEWHEEL, WM_MOUSEHWHEEL) are intentionally NOT counted
            }
            return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
