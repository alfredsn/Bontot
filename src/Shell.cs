using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bontot
{
    /// <summary>One top-level window that would appear in Alt+Tab.</summary>
    internal class WinInfo
    {
        public IntPtr Hwnd;
        public string Key;      // group key: builtin:x | aumid:x | exe:x
        public string ExePath;
        public string Aumid;
        public string Title;
        public string Builtin;
    }

    /// <summary>Process paths, window AppUserModelIDs and high-resolution shell icons.</summary>
    internal static class ShellInfo
    {
        static readonly Dictionary<uint, string> pathCache = new Dictionary<uint, string>();
        static readonly Dictionary<string, ImageSource> iconCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        static readonly Guid IID_PropertyStore = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        static readonly Guid IID_ImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        static readonly Guid FMTID_AppUserModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

        public static void ClearPathCache() { pathCache.Clear(); }

        public static string ProcessPath(uint pid)
        {
            string p;
            if (pathCache.TryGetValue(pid, out p)) return p;
            p = null;
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) p = sb.ToString();
                Native.CloseHandle(h);
            }
            pathCache[pid] = p;
            return p;
        }

        public static string WindowAumid(IntPtr hwnd)
        {
            IPropertyStore ps = null;
            try
            {
                Guid iid = IID_PropertyStore;
                if (Native.SHGetPropertyStoreForWindow(hwnd, ref iid, out ps) != 0 || ps == null) return null;
                PROPERTYKEY key = new PROPERTYKEY();
                key.fmtid = FMTID_AppUserModel; key.pid = 5;
                PROPVARIANT pv;
                if (ps.GetValue(ref key, out pv) != 0) return null;
                string s = null;
                if (pv.vt == 31 && pv.p != IntPtr.Zero) s = Marshal.PtrToStringUni(pv.p);
                Native.PropVariantClear(ref pv);
                return string.IsNullOrEmpty(s) ? null : s;
            }
            catch (Exception) { return null; }
            finally { if (ps != null) Marshal.ReleaseComObject(ps); }
        }

        /// <summary>Icon for a file path or a shell parsing name (e.g. shell:AppsFolder\AUMID).</summary>
        public static ImageSource Icon(string source, int px)
        {
            if (string.IsNullOrEmpty(source)) return null;
            ImageSource img;
            if (iconCache.TryGetValue(source, out img)) return img;
            img = null;
            IShellItemImageFactory f = null;
            try
            {
                Guid iid = IID_ImageFactory;
                if (Native.SHCreateItemFromParsingName(source, IntPtr.Zero, ref iid, out f) == 0 && f != null)
                {
                    SIZE sz; sz.cx = px; sz.cy = px;
                    IntPtr hbm;
                    if (f.GetImage(sz, 0x4 /* SIIGBF_ICONONLY */, out hbm) == 0 && hbm != IntPtr.Zero)
                        img = FromHBitmap(hbm);
                }
            }
            catch (Exception ex) { Program.Log(ex); img = null; }
            finally { if (f != null) Marshal.ReleaseComObject(f); }
            iconCache[source] = img;
            return img;
        }

        /// <summary>Uncached shell image (thumbnail when the file has one, else its icon). Safe on any STA thread;
        /// the result is frozen so it can be handed to the UI thread.</summary>
        public static BitmapSource Thumbnail(string path, int px)
        {
            IShellItemImageFactory f = null;
            try
            {
                Guid iid = IID_ImageFactory;
                if (Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out f) != 0 || f == null) return null;
                SIZE sz; sz.cx = px; sz.cy = px;
                IntPtr hbm;
                // With admin rights, never let a thumbnail handler open a downloaded file in this process: take the
                // preview Explorer already cached (made without admin rights), otherwise just the file type's icon.
                if (Elevation.IsElevated)
                {
                    if (f.GetImage(sz, 0x10 /* SIIGBF_INCACHEONLY */, out hbm) == 0 && hbm != IntPtr.Zero) return FromHBitmap(hbm);
                    if (f.GetImage(sz, 0x4 /* SIIGBF_ICONONLY */, out hbm) == 0 && hbm != IntPtr.Zero) return FromHBitmap(hbm);
                    return null;
                }
                if (f.GetImage(sz, 0x0 /* SIIGBF_RESIZETOFIT */, out hbm) != 0 || hbm == IntPtr.Zero) return null;
                return FromHBitmap(hbm);
            }
            catch (Exception) { return null; }
            finally { if (f != null) Marshal.ReleaseComObject(f); }
        }

        static BitmapSource FromHBitmap(IntPtr hbm)
        {
            try
            {
                BITMAP bm;
                Native.GetObject(hbm, Marshal.SizeOf(typeof(BITMAP)), out bm);
                int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
                if (w <= 0 || h <= 0) return null;
                byte[] px = new byte[w * h * 4];
                BITMAPINFO bi = new BITMAPINFO();
                bi.biSize = 40; bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
                IntPtr dc = Native.GetDC(IntPtr.Zero);
                Native.GetDIBits(dc, hbm, 0, (uint)h, px, ref bi, 0);
                Native.ReleaseDC(IntPtr.Zero, dc);
                bool anyAlpha = false;
                for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { anyAlpha = true; break; }
                if (!anyAlpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255;
                var bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
                bs.Freeze();
                return bs;
            }
            finally { Native.DeleteObject(hbm); }
        }

        public static string FriendlyName(string path, string fallback)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                    if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
                    return Path.GetFileNameWithoutExtension(path);
                }
            }
            catch (Exception) { }
            return string.IsNullOrEmpty(fallback) ? "App" : fallback;
        }
    }

    /// <summary>Enumerates task windows (the same set Alt+Tab shows) and assigns group keys.</summary>
    internal static class Tracker
    {
        static readonly HashSet<string> skipClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
            "ApplicationManager_ImmersiveShellWindow", "Xaml_WindowedPopupClass", "TopLevelWindowForOverflowXamlIsland"
        };
        static readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;
        static readonly HashSet<IntPtr> own = new HashSet<IntPtr>();

        /// <summary>Bontot's own windows that belong in the dock like any app's (the settings window). Everything else of
        /// Bontot's (the dock, menus, the island) stays out.</summary>
        public static void ShowOwn(IntPtr h, bool on)
        {
            lock (own) { if (on) own.Add(h); else own.Remove(h); }
        }

        static bool IsOwn(IntPtr h) { lock (own) return own.Contains(h); }

        public static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(256);
            Native.GetClassName(h, sb, 256);
            return sb.ToString();
        }

        public static string TitleOf(IntPtr h)
        {
            int n = Native.GetWindowTextLength(h);
            if (n <= 0) return "";
            var sb = new StringBuilder(n + 1);
            Native.GetWindowText(h, sb, n + 1);
            return sb.ToString();
        }

        public static List<WinInfo> Enumerate()
        {
            var list = new List<WinInfo>();
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                WinInfo w = Inspect(h);
                if (w != null) list.Add(w);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        static WinInfo Inspect(IntPtr h)
        {
            if (!Native.IsWindowVisible(h)) return null;
            long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return null;
            bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
            if (!appWindow && Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return null;
            if (!appWindow && (ex & Native.WS_EX_NOACTIVATE) != 0) return null;
            int cloaked;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) return null;
            string title = TitleOf(h);
            if (title.Length == 0) return null;
            string cls = ClassOf(h);
            if (skipClasses.Contains(cls)) return null;

            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == selfPid && !IsOwn(h)) return null;
            string path = ShellInfo.ProcessPath(pid);
            string exe = path == null ? "" : Path.GetFileName(path).ToLowerInvariant();

            var w = new WinInfo();
            w.Hwnd = h; w.Title = title; w.ExePath = path;

            if (cls == "CabinetWClass") w.Builtin = "explorer";
            else if (exe == "windowsterminal.exe") w.Builtin = "terminal";
            else if (exe == "systemsettings.exe") w.Builtin = "settings";
            else if (exe == "applicationframehost.exe")
            {
                w.Aumid = ShellInfo.WindowAumid(h);
                if (w.Aumid == null)
                {
                    string real = CoreWindowExe(h, pid);
                    if (real != null) { w.ExePath = real; exe = Path.GetFileName(real).ToLowerInvariant(); }
                }
                if ((w.Aumid != null && w.Aumid.IndexOf("immersivecontrolpanel", StringComparison.OrdinalIgnoreCase) >= 0)
                    || exe == "systemsettings.exe") w.Builtin = "settings";
            }

            if (w.Builtin != null) w.Key = "builtin:" + w.Builtin;
            else if (w.Aumid != null) w.Key = "aumid:" + w.Aumid.ToLowerInvariant();
            else if (exe.Length > 0) w.Key = "exe:" + exe;
            else w.Key = "pid:" + pid;
            return w;
        }

        static string CoreWindowExe(IntPtr frame, uint framePid)
        {
            string found = null;
            Native.EnumChildWindows(frame, delegate(IntPtr c, IntPtr l)
            {
                if (ClassOf(c) == "Windows.UI.Core.CoreWindow")
                {
                    uint pid;
                    Native.GetWindowThreadProcessId(c, out pid);
                    if (pid != framePid) { found = ShellInfo.ProcessPath(pid); return false; }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }
    }

    /// <summary>Hides/restores the native Windows taskbar (never touches system files).</summary>
    internal static class TaskbarCtl
    {
        static readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;

        public static void Hide() { Each(true); }
        public static void Show() { Each(false); }

        static void Each(bool hide)
        {
            // The dock's own system tray is a "Shell_TrayWnd" too (see TrayHost), and the one in front: only ever
            // touch Explorer's windows, never show the dock's invisible tray window.
            IntPtr s = IntPtr.Zero;
            while ((s = Native.FindWindowEx(IntPtr.Zero, s, "Shell_TrayWnd", null)) != IntPtr.Zero) if (IsExplorer(s)) Apply(s, hide);
            s = IntPtr.Zero;
            while ((s = Native.FindWindowEx(IntPtr.Zero, s, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) if (IsExplorer(s)) Apply(s, hide);
        }

        /// <summary>Uncached on purpose: this also runs on crash paths and in the watchdog, on any thread.</summary>
        static bool IsExplorer(IntPtr h)
        {
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == 0 || pid == selfPid) return false;
            IntPtr p = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (p == IntPtr.Zero) return false;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return Native.QueryFullProcessImageName(p, 0, sb, ref size)
                    && string.Equals(Path.GetFileName(sb.ToString()), "explorer.exe", StringComparison.OrdinalIgnoreCase);
            }
            finally { Native.CloseHandle(p); }
        }

        static void Apply(IntPtr h, bool hide)
        {
            if (h == IntPtr.Zero) return;
            bool visible = Native.IsWindowVisible(h);
            if (hide && visible) Native.ShowWindow(h, Native.SW_HIDE);
            else if (!hide && !visible) Native.ShowWindow(h, Native.SW_SHOWNA);
        }
    }

    /// <summary>Is something full screen (a video, a game, a slideshow)? Measured on this machine:
    ///   Edge/Chrome video full screen  -> maximized, covers the monitor, no caption, no resize frame
    ///   VS Code / Edge just maximized  -> covers the monitor too (the dock hides the taskbar), but keeps caption + resize frame
    /// so "maximized" says nothing; the missing caption and frame do. Exclusive-mode games and presentation mode
    /// come from Windows itself.</summary>
    internal static class FullScreen
    {
        const long WS_THICKFRAME = 0x00040000L;
        const int QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

        public static bool Window(IntPtr fg, RECT mon)
        {
            if (fg == IntPtr.Zero) return false;
            string cls = Tracker.ClassOf(fg);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;
            RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            if (r.Left > mon.Left || r.Top > mon.Top || r.Right < mon.Right || r.Bottom < mon.Bottom) return false;
            long style = Native.GetWindowLongPtr(fg, Native.GWL_STYLE).ToInt64();
            return (style & Native.WS_CAPTION) != Native.WS_CAPTION && (style & WS_THICKFRAME) == 0;
        }

        /// <summary>A Direct3D game in exclusive full screen, or Windows presentation mode.</summary>
        public static bool SystemSays()
        {
            try
            {
                int s;
                return SHQueryUserNotificationState(out s) == 0 && (s == QUNS_RUNNING_D3D_FULL_SCREEN || s == QUNS_PRESENTATION_MODE);
            }
            catch (Exception) { return false; }
        }
    }

    internal static class WindowCtl
    {
        public static void Activate(IntPtr h)
        {
            if (Native.IsIconic(h)) Native.ShowWindowAsync(h, Native.SW_RESTORE);
            if (Native.SetForegroundWindow(h)) return;
            IntPtr fg = Native.GetForegroundWindow();
            uint pid;
            uint fgThread = Native.GetWindowThreadProcessId(fg, out pid);
            uint me = Native.GetCurrentThreadId();
            if (fgThread != 0 && fgThread != me)
            {
                Native.AttachThreadInput(me, fgThread, true);
                Native.SetForegroundWindow(h);
                Native.BringWindowToTop(h);
                Native.AttachThreadInput(me, fgThread, false);
            }
            if (Native.GetForegroundWindow() != h) Native.SwitchToThisWindow(h, true);
        }

        public static void Minimize(IntPtr h) { Native.ShowWindowAsync(h, Native.SW_MINIMIZE); }
        public static void Close(IntPtr h) { Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }
    }

    internal static class Keys
    {
        /// <summary>Presses keys in order and releases them in reverse (e.g. Win+A).</summary>
        public static void Combo(params byte[] vks)
        {
            foreach (byte k in vks) Native.keybd_event(k, 0, Flags(k), UIntPtr.Zero);
            for (int i = vks.Length - 1; i >= 0; i--) Native.keybd_event(vks[i], 0, Flags(vks[i]) | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        /// <summary>Win, the arrows, Insert/Delete and Home/End/Page keys are "extended" keys (else Windows may read the number pad).</summary>
        static uint Flags(byte vk) { return vk == Native.VK_LWIN || (vk >= 0x21 && vk <= 0x28) || vk == 0x2D || vk == 0x2E ? Native.KEYEVENTF_EXTENDEDKEY : 0u; }
    }
}
