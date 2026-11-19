using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>
    /// Win+1…9/0 shortcuts that follow the dock order, like the Windows taskbar.
    /// Explorer already owns these hotkeys (RegisterHotKey fails with 1409), so a low-level keyboard
    /// hook takes the digit before Windows sees it. The hook runs on its own thread, so a busy UI
    /// thread can never make typing lag, and it only ever swallows digits pressed while Win is held.
    /// </summary>
    internal sealed class WinKeys
    {
        const byte MaskKey = 0xE8;   // unassigned key: tells the shell Win was part of a combo, so Start stays closed

        readonly Dispatcher ui;
        readonly Action<int, bool, bool, bool> onNumber;   // digit, shift, ctrl, alt
        readonly Action<bool> onWin;                       // true = Win went down, false = Win released
        readonly Action onOtherKey;                        // another key pressed while Win is held
        readonly Action onTray;                            // Win+B (Windows: "focus the notification area")
        readonly bool[] held = new bool[10];
        LowLevelKeyboardProc proc;                         // kept alive for the hook
        IntPtr hook;
        uint threadId;
        bool winDown, heldB;
        public volatile bool Enabled = true;
        /// <summary>The dock shows the system tray: Win+B opens it (the hidden taskbar's tray can't be used).</summary>
        public volatile bool TrayKey;

        public WinKeys(Dispatcher ui, Action<int, bool, bool, bool> onNumber, Action<bool> onWin, Action onOtherKey, Action onTray)
        {
            this.ui = ui;
            this.onNumber = onNumber;
            this.onWin = onWin;
            this.onOtherKey = onOtherKey;
            this.onTray = onTray;
        }

        public void Start()
        {
            var t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "Bontot.WinKeys";
            t.Start();
        }

        public void Stop()
        {
            uint t = threadId;
            threadId = 0;
            if (t != 0) Native.PostThreadMessage(t, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Installs a fresh hook. Windows silently drops a low-level hook that once took too long
        /// (e.g. while the PC was waking up), so the dock calls this after resume and unlock.</summary>
        public void Restart()
        {
            Stop();
            winDown = heldB = false;
            for (int i = 0; i < held.Length; i++) held[i] = false;
            Start();
        }

        void Run()
        {
            threadId = Native.GetCurrentThreadId();
            proc = Hook;
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) { Program.Log("Keyboard hook failed, error " + Marshal.GetLastWin32Error()); return; }
            MSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }

        static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                try
                {
                    var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    int msg = wParam.ToInt32();
                    bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
                    bool injected = (k.flags & Native.LLKHF_INJECTED) != 0;
                    uint vk = k.vkCode;

                    if (vk == Native.VK_LWIN || vk == Native.VK_RWIN)
                    {
                        if (down && !winDown) { winDown = true; ui.BeginInvoke(onWin, true); }
                        else if (!down && winDown) { winDown = false; ui.BeginInvoke(onWin, false); }
                    }
                    else if (vk >= 0x30 && vk <= 0x39)
                    {
                        int n = (int)vk - 0x30;
                        if (down)
                        {
                            // never trust a stale flag (a missed key-up must not turn plain digits into shortcuts)
                            if (winDown && !Down(Native.VK_LWIN) && !Down(Native.VK_RWIN)) { winDown = false; ui.BeginInvoke(onWin, false); }
                            if (winDown && Enabled)
                            {
                                if (!held[n])   // ignore auto-repeat while the digit is held
                                {
                                    held[n] = true;
                                    ui.BeginInvoke(onNumber, n, Down(Native.VK_SHIFT), Down(Native.VK_CONTROL), Down(Native.VK_MENU));
                                    Native.keybd_event(MaskKey, 0, 0, UIntPtr.Zero);
                                    Native.keybd_event(MaskKey, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                                }
                                return new IntPtr(1);
                            }
                        }
                        else if (held[n]) { held[n] = false; return new IntPtr(1); }
                    }
                    else if (vk == 0x42 /* B */ && (heldB || (down && winDown && TrayKey)))
                    {
                        if (down)
                        {
                            if (!Down(Native.VK_LWIN) && !Down(Native.VK_RWIN)) { winDown = false; ui.BeginInvoke(onWin, false); }
                            else
                            {
                                if (!heldB) { ui.BeginInvoke(onOtherKey); ui.BeginInvoke(onTray); }
                                heldB = true;
                                Native.keybd_event(MaskKey, 0, 0, UIntPtr.Zero);
                                Native.keybd_event(MaskKey, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                                return new IntPtr(1);
                            }
                        }
                        else { heldB = false; return new IntPtr(1); }
                    }
                    else if (down && winDown && !injected) ui.BeginInvoke(onOtherKey);
                }
                catch (Exception) { }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }
    }
}
