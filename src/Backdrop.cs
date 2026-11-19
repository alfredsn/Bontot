using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Bontot
{
    /// <summary>
    /// Real frosted glass behind the dock: a small click-through popup that DWM fills with an acrylic blur of
    /// whatever is behind it. DWM ignores window regions for this effect, so the blur is a rectangle with the
    /// system's rounded corners, kept inside the capsule (see DockWindow.UpdateBackdrop). The dock's own tint and
    /// outline are drawn on top by WPF, so the two read as one surface.
    /// </summary>
    internal sealed class Backdrop : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] struct ACCENT { public int State, Flags, Color, Anim; }
        [StructLayout(LayoutKind.Sequential)] struct WCAD { public int Attr; public IntPtr Data; public int Size; }
        delegate IntPtr WndProcFn(IntPtr h, uint m, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public int cbSize; public uint style; public WndProcFn lpfnWndProc; public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX c);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WCAD d);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);
        [DllImport("gdi32.dll")] static extern IntPtr GetStockObject(int i);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string n);

        const string ClassName = "Bontot.Backdrop";
        const uint WS_POPUP = 0x80000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20;
        const uint SWP_NOACTIVATE = 0x10, SWP_NOZORDER = 0x4, SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200;
        const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4, WCA_ACCENT_POLICY = 19;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2, DWMWA_BORDER_COLOR = 34;
        const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        static WndProcFn proc;          // kept alive for the window class
        static bool registered;

        IntPtr hwnd;
        bool visible;
        int lx = int.MinValue, ly, lw, lh;

        /// <summary>Radius (DIPs at 96 dpi) of the corners DWM gives the blur; 0 when the system can't round them (Windows 10).</summary>
        public double CornerDip { get; private set; }

        public bool IsCreated { get { return hwnd != IntPtr.Zero; } }
        public IntPtr Handle { get { return hwnd; } }

        /// <summary>Windows "Transparency effects" switch (Settings > Personalization > Colors).</summary>
        public static bool TransparencyOn
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        object v = k == null ? null : k.GetValue("EnableTransparency");
                        return !(v is int) || (int)v != 0;
                    }
                }
                catch (Exception) { return true; }
            }
        }

        public bool Create()
        {
            if (hwnd != IntPtr.Zero) return true;
            try
            {
                IntPtr inst = GetModuleHandle(null);
                if (!registered)
                {
                    proc = WndProc;
                    var wc = new WNDCLASSEX
                    {
                        cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)), lpfnWndProc = proc, hInstance = inst,
                        lpszClassName = ClassName, hbrBackground = GetStockObject(4 /* BLACK_BRUSH */)
                    };
                    if (RegisterClassEx(ref wc) == 0 && Marshal.GetLastWin32Error() != 1410 /* already registered */)
                    {
                        Program.Log("Backdrop: RegisterClassEx failed, error " + Marshal.GetLastWin32Error());
                        return false;
                    }
                    registered = true;
                }
                hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT, ClassName, "", WS_POPUP,
                    0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) { Program.Log("Backdrop: CreateWindowEx failed, error " + Marshal.GetLastWin32Error()); return false; }
                int round = DWMWCP_ROUND, none = DWMWA_COLOR_NONE;
                CornerDip = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4) == 0 ? 8 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, 4);   // the dock draws its own outline
                return true;
            }
            catch (Exception ex) { Program.Log(ex); hwnd = IntPtr.Zero; return false; }
        }

        /// <summary>Acrylic blur with a faint tint (the dock draws the real tint on top). Returns false if DWM refused.</summary>
        public bool SetTint(System.Windows.Media.Color c)
        {
            if (hwnd == IntPtr.Zero) return false;
            // ABGR; alpha below ~0x10 makes Windows 11 draw the acrylic black
            var acc = new ACCENT { State = ACCENT_ENABLE_ACRYLICBLURBEHIND, Flags = 2, Color = (0x18 << 24) | (c.B << 16) | (c.G << 8) | c.R };
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ACCENT)));
            try
            {
                Marshal.StructureToPtr(acc, p, false);
                var d = new WCAD { Attr = WCA_ACCENT_POLICY, Data = p, Size = Marshal.SizeOf(typeof(ACCENT)) };
                return SetWindowCompositionAttribute(hwnd, ref d) != 0;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        /// <summary>Moves the blur to a screen rectangle (device pixels), right below <paramref name="above"/> in the z-order.</summary>
        public void Show(int x, int y, int w, int h, IntPtr above)
        {
            if (hwnd == IntPtr.Zero || w <= 0 || h <= 0) { Hide(); return; }
            if (visible && x == lx && y == ly && w == lw && h == lh) return;
            uint flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER;
            if (!visible) flags |= SWP_SHOWWINDOW;       // (re)insert under the dock when it appears
            else flags |= SWP_NOZORDER;
            SetWindowPos(hwnd, visible ? IntPtr.Zero : above, x, y, w, h, flags);
            lx = x; ly = y; lw = w; lh = h;
            visible = true;
        }

        /// <summary>Puts the blur right under the dock again (another topmost window may have come in between).</summary>
        public void Restack(IntPtr above)
        {
            if (hwnd == IntPtr.Zero || !visible) return;
            SetWindowPos(hwnd, above, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOOWNERZORDER | 0x1 /* NOSIZE */ | 0x2 /* NOMOVE */);
        }

        public void Hide()
        {
            if (hwnd == IntPtr.Zero || !visible) return;
            ShowWindow(hwnd, 0);
            visible = false;
        }

        public void Dispose()
        {
            if (hwnd == IntPtr.Zero) return;
            try { DestroyWindow(hwnd); } catch (Exception) { }
            hwnd = IntPtr.Zero;
            visible = false;
        }

        static IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            switch (m)
            {
                case 0x0084: return new IntPtr(-1);    // WM_NCHITTEST -> HTTRANSPARENT: clicks go to the dock / what's behind
                case 0x0021: return new IntPtr(3);     // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            }
            return DefWindowProc(h, m, w, l);
        }
    }
}
