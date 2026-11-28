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
        public double MouseDistanceMeters;

        public PendingCounts(long keysAlpha, long keysOther, long clicksLeft, long clicksRight, double mouseDistanceMeters)
        {
            KeysAlpha = keysAlpha;
            KeysOther = keysOther;
            ClicksLeft = clicksLeft;
            ClicksRight = clicksRight;
            MouseDistanceMeters = mouseDistanceMeters;
        }
    }

    public class GlobalHookService : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        private const int WM_MOUSEMOVE = 0x0200;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const int WM_QUIT = 0x0012;
        private const uint PM_NOREMOVE = 0x0000;

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private IntPtr _keyboardHookHandle = IntPtr.Zero;
        private IntPtr _mouseHookHandle = IntPtr.Zero;

        private HookProc _keyboardDelegate;
        private HookProc _mouseDelegate;

        private readonly object _lifecycleLock = new object();
        private Thread _hookThread;
        private uint _hookThreadId = 0;
        private volatile bool _isRunning = false;

        public event Action KeyPressed;
        public event Action MouseClicked;

        private long _pendingKeysAlpha = 0;
        private long _pendingKeysOther = 0;
        private long _pendingClicksLeft = 0;
        private long _pendingClicksRight = 0;

        private int _lastMouseX = -1;
        private int _lastMouseY = -1;
        private long _pendingDistanceMilliPixels = 0;

        // 1 pixel at standard 96 DPI = 0.0254 / 96 meters = 0.000264583 meters
        private const double MetersPerPixel = 0.000264583;

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_isRunning) return;
                _isRunning = true;

                // Low-level hooks MUST run on a dedicated high-priority Win32 message-pump thread;
                // installing them on the WPF UI thread causes Windows to freeze the mouse cursor
                // whenever the UI thread performs layout, disk I/O, or network enumeration.
                using (ManualResetEvent ready = new ManualResetEvent(false))
                {
                    _hookThread = new Thread(delegate()
                    {
                        RunHookMessageLoop(ready);
                    });
                    _hookThread.Name = "SystemRecorder.LowLevelHookThread";
                    _hookThread.IsBackground = true;
                    _hookThread.Priority = ThreadPriority.Highest;
                    _hookThread.Start();
                    ready.WaitOne(2000);
                }
            }
        }

        private void RunHookMessageLoop(ManualResetEvent ready)
        {
            try
            {
                _hookThreadId = GetCurrentThreadId();

                // Force creation of this thread's Win32 message queue before signaling ready
                // so PostThreadMessage(WM_QUIT) from Stop() can never race ahead of queue init.
                MSG initMsg;
                PeekMessage(out initMsg, IntPtr.Zero, 0, 0, PM_NOREMOVE);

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

                _keyboardDelegate = KeyboardHookCallback;
                _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardDelegate, moduleHandle, 0);
                if (_keyboardHookHandle == IntPtr.Zero)
                {
                    _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardDelegate, IntPtr.Zero, 0);
                }

                _mouseDelegate = MouseHookCallback;
                _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseDelegate, moduleHandle, 0);
                if (_mouseHookHandle == IntPtr.Zero)
                {
                    _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseDelegate, IntPtr.Zero, 0);
                }
            }
            finally
            {
                try { ready.Set(); } catch { }
            }

            try
            {
                MSG msg;
                while (_isRunning && GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch { }
            finally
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

                _hookThreadId = 0;
            }
        }

        public void Stop()
        {
            Thread threadToJoin = null;
            lock (_lifecycleLock)
            {
                if (!_isRunning && _hookThread == null) return;
                _isRunning = false;

                uint tid = _hookThreadId;
                if (tid != 0)
                {
                    PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }
                threadToJoin = _hookThread;
                _hookThread = null;
            }

            if (threadToJoin != null && threadToJoin.IsAlive && Thread.CurrentThread != threadToJoin)
            {
                threadToJoin.Join(1000);
            }
        }

        public PendingCounts FetchAndResetPending()
        {
            long kAlpha = Interlocked.Exchange(ref _pendingKeysAlpha, 0);
            long kOther = Interlocked.Exchange(ref _pendingKeysOther, 0);
            long cLeft = Interlocked.Exchange(ref _pendingClicksLeft, 0);
            long cRight = Interlocked.Exchange(ref _pendingClicksRight, 0);

            long milliPixels = Interlocked.Exchange(ref _pendingDistanceMilliPixels, 0);
            double distMeters = (milliPixels / 1000.0) * MetersPerPixel;

            return new PendingCounts(kAlpha, kOther, cLeft, cRight, distMeters);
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

                        if (vk >= 0x41 && vk <= 0x5A) // 'A' to 'Z'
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

                if (msg == WM_MOUSEMOVE)
                {
                    try
                    {
                        MSLLHOOKSTRUCT ms = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                        int x = ms.pt.x;
                        int y = ms.pt.y;

                        if (_lastMouseX != -1 && _lastMouseY != -1)
                        {
                            int dx = x - _lastMouseX;
                            int dy = y - _lastMouseY;
                            if (dx != 0 || dy != 0)
                            {
                                double d = Math.Sqrt(dx * dx + dy * dy);
                                if (d < 1500) // Ignore monitor switch teleport jumps
                                {
                                    long milliPixels = (long)Math.Round(d * 1000.0);
                                    if (milliPixels > 0)
                                    {
                                        Interlocked.Add(ref _pendingDistanceMilliPixels, milliPixels);
                                    }
                                }
                            }
                        }
                        _lastMouseX = x;
                        _lastMouseY = y;
                    }
                    catch { }
                }
                else if (msg == WM_LBUTTONDOWN)
                {
                    Interlocked.Increment(ref _pendingClicksLeft);
                    Action mouseHandler = MouseClicked;
                    if (mouseHandler != null) mouseHandler();
                }
                else if (msg == WM_RBUTTONDOWN)
                {
                    Interlocked.Increment(ref _pendingClicksRight);
                    Action mouseHandler = MouseClicked;
                    if (mouseHandler != null) mouseHandler();
                }
            }
            return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
