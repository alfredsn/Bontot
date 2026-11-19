using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bontot
{
    /// <summary>One notification-area ("system tray") icon as an app registered it. Never changed after it is
    /// published: an update from the app makes a new instance, so the UI can hold one without locking.</summary>
    internal sealed class TrayIcon
    {
        public string Key;              // "g:<guid>" when the app names its icon by GUID, else "w:<hwnd>:<id>"
        public IntPtr Owner;            // the app window that gets the mouse messages
        public uint Id;
        public Guid Guid;
        public uint CallbackMessage;    // 0 = the app wants no mouse messages
        public uint Version;            // NIM_SETVERSION: 0, 3 or 4 (changes which messages the app expects)
        public string Tip = "";
        public bool ShowTip;            // version 4: NIF_SHOWTIP (else the app draws its own hover popup)
        public bool Hidden;             // NIS_HIDDEN
        public BitmapSource Image;
        public uint Pid;
        public string ExePath;
        public long Order;              // first registration order (the taskbar keeps icons in that order too)

        string name;                    // cached: the dock's tooltip asks every frame

        public TrayIcon Copy() { var c = (TrayIcon)MemberwiseClone(); c.name = null; return c; }

        /// <summary>Names the icon across restarts of the app and of Windows (the window handle changes every run):
        /// its GUID when the app gives one, else program file + icon number. Used for hidden and pinned icons.</summary>
        public string Ident
        {
            get
            {
                if (Guid != Guid.Empty) return "g:" + Guid.ToString("D");
                string exe = string.IsNullOrEmpty(ExePath) ? "?" : System.IO.Path.GetFileName(ExePath).ToLowerInvariant();
                return "e:" + exe + ":" + Id;
            }
        }

        /// <summary>First line of the tooltip, else the program's name.</summary>
        public string Name { get { return name ?? (name = MakeName()); } }

        string MakeName()
        {
            string t = (Tip ?? "").Trim();
            int nl = t.IndexOfAny(new[] { '\r', '\n' });
            if (nl > 0) t = t.Substring(0, nl).Trim();
            if (t.Length > 0) return t;
            if (!string.IsNullOrEmpty(ExePath))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(ExePath);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                }
                catch (Exception) { }
                return System.IO.Path.GetFileNameWithoutExtension(ExePath);
            }
            return "App";
        }
    }

    /// <summary>
    /// Bontot's own notification area. The dock hides the Windows taskbar, and with it the tray, so apps that live
    /// only there (VPN clients, chat, sync, drivers) became unreachable.
    ///
    /// How Windows delivers tray icons: Shell_NotifyIcon in the app looks up the top-most window of class
    /// "Shell_TrayWnd" and sends it WM_COPYDATA. This host owns such a window on its own thread, keeps it above
    /// Explorer's hidden one, and broadcasts "TaskbarCreated" so every running app registers its icons again (the
    /// same thing that happens when Explorer restarts). Every message is passed on to Explorer as well, so
    ///   - Explorer's own state stays complete: balloon notifications still become Windows toasts, Settings still lists
    ///     the icons, and nothing is lost if Bontot quits or crashes (Explorer simply takes over again);
    ///   - app bar queries (SHAppBarMessage) and private taskbar messages still get Explorer's answers.
    /// Clicks in the dock are sent to the app exactly the way the taskbar sends them (see <see cref="Send"/>).
    /// </summary>
    internal sealed class TrayHost : IDisposable
    {
        public const string ClassName = "Shell_TrayWnd";
        const int Signature = 0x34753423;
        const int NidSize = 956;                         // NOTIFYICONDATAW in its 32-bit layout (handles are 32-bit)

        // NOTIFYICONDATA32 field offsets
        const int OffWnd = 4, OffId = 8, OffFlags = 12, OffCallback = 16, OffIcon = 20, OffTip = 24, TipChars = 128,
                  OffState = 280, OffStateMask = 284, OffVersion = 800, OffGuid = 936;

        const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETFOCUS = 3, NIM_SETVERSION = 4;
        const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_STATE = 0x8, NIF_GUID = 0x20, NIF_SHOWTIP = 0x80;
        const uint NIS_HIDDEN = 0x1;

        const uint WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_COPYDATA = 0x004A, WM_COMMAND = 0x0111, WM_TIMER = 0x0113,
                   WM_USER = 0x0400, WM_APP = 0x8000;
        const uint WS_POPUP = 0x80000000, WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
        const uint WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
        const uint SMTO_ABORTIFHUNG = 0x2;
        const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF), HWND_TOPMOST = new IntPtr(-1);
        const int TimerGuard = 1, TimerTakeOver = 2;

        // ---- mouse/keyboard notifications an app gets (wParam/lParam layout depends on the icon's version) ----
        public const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203,
                          WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208,
                          WM_CONTEXTMENU = 0x007B, NIN_SELECT = WM_USER, NIN_KEYSELECT = WM_USER + 1,
                          NIN_POPUPOPEN = WM_USER + 6, NIN_POPUPCLOSE = WM_USER + 7;

        delegate IntPtr WndProcFn(IntPtr h, uint m, IntPtr w, IntPtr l);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }
        [StructLayout(LayoutKind.Sequential)] struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
        [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool UnregisterClass(string cls, IntPtr hInst);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
        [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr fn);
        [DllImport("user32.dll")] static extern bool KillTimer(IntPtr h, IntPtr id);
        [DllImport("user32.dll")] static extern bool InSendMessage();
        [DllImport("user32.dll")] static extern bool SendNotifyMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true)] static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr info);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFO bmi, uint usage);

        readonly object gate = new object();
        readonly List<TrayIcon> icons = new List<TrayIcon>();
        readonly Dictionary<string, RECT> anchors = new Dictionary<string, RECT>();
        readonly Action changed;
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;
        Thread thread;
        WndProcFn proc;                  // kept alive while the window class exists
        IntPtr hwnd, explorer;
        uint msgTaskbarCreated, msgStop, msgCheck;
        RECT fallbackAnchor;
        bool hasFallback, coveredWarned, missed;
        long order;
        DateTime selfBroadcastAt = DateTime.MinValue, lastResync = DateTime.MinValue;
        volatile bool stopping;

        /// <summary>Why the tray could not start (null while it runs).</summary>
        public string Error { get; private set; }
        public bool Running { get { return hwnd != IntPtr.Zero && Error == null; } }

        TrayHost(Action changed) { this.changed = changed; }

        /// <summary>Starts the tray on its own thread (Shell_NotifyIcon calls must never wait for the busy UI thread).
        /// <paramref name="changed"/> runs on that thread whenever the set of icons or one of them changes.</summary>
        public static TrayHost Start(Action changed)
        {
            var t = new TrayHost(changed);
            t.thread = new Thread(t.Run) { IsBackground = true, Name = "Bontot.Tray" };
            t.thread.SetApartmentState(ApartmentState.STA);
            t.thread.Start();
            t.ready.WaitOne(3000);
            return t;
        }

        /// <summary>The icons to show, oldest first: not hidden, and not Windows' own status icons that take no clicks
        /// (Explorer registers e.g. a volume icon it handles internally; the dock's Quick settings cover those).</summary>
        public List<TrayIcon> Icons()
        {
            var list = new List<TrayIcon>();
            lock (gate)
                foreach (var i in icons)
                    if (!i.Hidden && !(i.CallbackMessage == 0 && IsExplorer(i.ExePath))) list.Add(i);
            list.Sort((a, b) => a.Order.CompareTo(b.Order));
            return list;
        }

        /// <summary>The icon on show with this <see cref="TrayIcon.Ident"/>, or null.</summary>
        public TrayIcon Find(string ident)
        {
            foreach (var i in Icons()) if (i.Ident == ident) return i;
            return null;
        }

        static bool IsExplorer(string exe)
        {
            return exe != null && string.Equals(System.IO.Path.GetFileName(exe), "explorer.exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Where the icons are on screen (physical pixels), for apps that ask (Shell_NotifyIconGetRect, used to
        /// place their own flyouts). <paramref name="fallback"/> = the dock's tray item, used for icons not on screen.</summary>
        public void SetAnchors(RECT? fallback, Dictionary<string, RECT> perIcon)
        {
            lock (gate)
            {
                if (fallback.HasValue) { fallbackAnchor = fallback.Value; hasFallback = true; }
                anchors.Clear();
                if (perIcon != null) foreach (var kv in perIcon) anchors[kv.Key] = kv.Value;
            }
        }

        /// <summary>Checks at once that apps still find this tray (the dock calls it after hiding Explorer's taskbar,
        /// which comes in front of it while Start or search is open).</summary>
        public void Recheck()
        {
            IntPtr h = hwnd;
            if (h != IntPtr.Zero && !stopping && msgCheck != 0) Native.PostMessage(h, msgCheck, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Asks every app to register its icons again (also what Explorer does after a restart).</summary>
        public void Resync()
        {
            IntPtr h = hwnd;
            if (h == IntPtr.Zero || stopping) return;
            lastResync = DateTime.UtcNow;
            Broadcast();
        }

        public void Dispose()
        {
            if (stopping) return;
            stopping = true;
            IntPtr h = hwnd;
            if (h != IntPtr.Zero && msgStop != 0) Native.PostMessage(h, msgStop, IntPtr.Zero, IntPtr.Zero);
            if (thread != null && !thread.Join(2500)) Program.Log("Tray: the tray thread did not stop in time");
            // Explorer's tray is the one apps find now. It already knows every icon (each message was passed on),
            // but an app whose message reached Explorer late or not at all gets the chance to register again.
            if (msgTaskbarCreated != 0) SendNotifyMessage(HWND_BROADCAST, msgTaskbarCreated, IntPtr.Zero, IntPtr.Zero);
        }

        // ================================================================================================
        // Sending clicks and hovers to the app (UI thread)

        /// <summary>Tells the app what happened on its icon, the way the taskbar does: for version 4 icons lParam carries the
        /// event and the icon id and wParam the screen point; older icons get the id in wParam and the event in lParam.
        /// <paramref name="x"/>/<paramref name="y"/> are physical screen pixels. The app may bring a window or menu to
        /// the front, so it is allowed to take the foreground first (the dock just had the user's click).</summary>
        public static bool Send(TrayIcon ic, uint evt, int x, int y)
        {
            if (ic == null || ic.CallbackMessage == 0 || !Native.IsWindow(ic.Owner)) return false;
            if (ic.Pid != 0) Native.AllowSetForegroundWindow(ic.Pid);
            IntPtr w, l;
            if (ic.Version >= 4)
            {
                w = new IntPtr((int)(((uint)(ushort)(short)y << 16) | (ushort)(short)x));
                l = new IntPtr((int)(((ic.Id & 0xFFFF) << 16) | (evt & 0xFFFF)));
            }
            else
            {
                w = new IntPtr(unchecked((int)ic.Id));
                l = new IntPtr((int)evt);
            }
            return Native.PostMessage(ic.Owner, ic.CallbackMessage, w, l);
        }

        // ================================================================================================
        // The tray window (tray thread)

        void Run()
        {
            IntPtr inst = Native.GetModuleHandle(null);
            bool registered = false;
            try
            {
                msgTaskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
                msgStop = Native.RegisterWindowMessage("Bontot.Tray.Stop");
                msgCheck = Native.RegisterWindowMessage("Bontot.Tray.Check");
                proc = WndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                    hInstance = inst, lpszClassName = ClassName
                };
                if (RegisterClassEx(ref wc) == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ERROR_CLASS_ALREADY_EXISTS) throw new InvalidOperationException("RegisterClassEx failed, error " + err);
                    // left over from an earlier host in this process that could not clean up: replace it
                    UnregisterClass(ClassName, inst);
                    if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException("RegisterClassEx failed, error " + Marshal.GetLastWin32Error());
                }
                registered = true;

                explorer = FindExplorerTray();
                RECT r = new RECT();
                if (explorer != IntPtr.Zero) Native.GetWindowRect(explorer, out r);
                // never shown; its rectangle mirrors Explorer's taskbar for apps that measure "the taskbar"
                hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, ClassName, "", WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
                    r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx failed, error " + Marshal.GetLastWin32Error());

                // admin mode: normal-rights apps must still reach this window (Windows blocks most messages upward)
                if (Elevation.IsElevated)
                    foreach (uint m in new[] { WM_COPYDATA, msgTaskbarCreated })
                        if (!ChangeWindowMessageFilterEx(hwnd, m, 1 /* MSGFLT_ALLOW */, IntPtr.Zero))
                            Program.Log("Tray: ChangeWindowMessageFilterEx(" + m + ") failed, error " + Marshal.GetLastWin32Error());

                TakeOver();
                SetTimer(hwnd, new IntPtr(TimerGuard), 2000, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                Program.Log("Tray: " + ex);
                if (hwnd != IntPtr.Zero) { DestroyWindow(hwnd); hwnd = IntPtr.Zero; }
                if (registered) UnregisterClass(ClassName, inst);
                ready.Set();
                return;
            }
            ready.Set();

            try
            {
                MSG msg;
                while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex) { Program.Log("Tray: " + ex); }
            finally
            {
                if (hwnd != IntPtr.Zero && Native.IsWindow(hwnd)) DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
                UnregisterClass(ClassName, inst);
                lock (gate) icons.Clear();
                Notify();
            }
        }

        /// <summary>Puts this window in front of Explorer's (FindWindow returns the top-most match) and asks every app
        /// to register its icons here.</summary>
        void TakeOver()
        {
            Native.SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            lastResync = DateTime.UtcNow;
            Broadcast();
        }

        void Broadcast()
        {
            selfBroadcastAt = DateTime.UtcNow;
            SendNotifyMessage(HWND_BROADCAST, msgTaskbarCreated, IntPtr.Zero, IntPtr.Zero);
        }

        IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            try
            {
                if (m == WM_COPYDATA) return CopyData(w, l);
                if (m == msgStop && msgStop != 0) { DestroyWindow(h); return IntPtr.Zero; }
                if (m == msgCheck && msgCheck != 0) { Guard(); return IntPtr.Zero; }
                if (m == msgTaskbarCreated && msgTaskbarCreated != 0)
                {
                    // Not ours: Explorer restarted and made a new taskbar, which may now be in front of this window.
                    // Once it settles (and the dock has hidden it), take over again.
                    if ((DateTime.UtcNow - selfBroadcastAt).TotalSeconds > 3)
                    {
                        explorer = IntPtr.Zero;
                        SetTimer(h, new IntPtr(TimerTakeOver), 1500, IntPtr.Zero);
                    }
                    return IntPtr.Zero;
                }
                if (m == WM_TIMER)
                {
                    long id = w.ToInt64();
                    if (id == TimerTakeOver) { KillTimer(h, w); explorer = FindExplorerTray(); MirrorRect(); TakeOver(); }
                    else if (id == TimerGuard) Guard();
                    return IntPtr.Zero;
                }
                if (m == WM_DESTROY) { KillTimer(h, new IntPtr(TimerGuard)); KillTimer(h, new IntPtr(TimerTakeOver)); PostQuitMessage(0); return IntPtr.Zero; }
                if (m == WM_CLOSE) return IntPtr.Zero;   // only Dispose closes the tray
                // Explorer's private taskbar messages (and WM_COMMAND, e.g. "minimise all") are meant for Explorer
                if (m == WM_COMMAND || (m >= WM_USER && m < WM_APP)) return Forward(m, w, l);
            }
            catch (Exception ex) { Program.Log("Tray: " + ex); }
            return DefWindowProc(h, m, w, l);
        }

        IntPtr CopyData(IntPtr w, IntPtr l)
        {
            if (l == IntPtr.Zero) return IntPtr.Zero;
            var cds = (COPYDATASTRUCT)Marshal.PtrToStructure(l, typeof(COPYDATASTRUCT));
            long kind = cds.dwData.ToInt64();
            if (kind == 1 && cds.lpData != IntPtr.Zero && cds.cbData >= 8 + OffFlags + 4 && Marshal.ReadInt32(cds.lpData) == Signature)
            {
                // Shell_NotifyIcon: update the dock first (the app may destroy its icon handle as soon as this returns),
                // then let Explorer see the same message.
                uint message = (uint)Marshal.ReadInt32(cds.lpData, 4);
                var nid = new byte[NidSize];
                Marshal.Copy(cds.lpData + 8, nid, 0, Math.Min(NidSize, cds.cbData - 8));
                bool mine = Handle(message, nid, cds.cbData - 8);
                IntPtr theirs = Forward(WM_COPYDATA, w, l);
                // An icon registered with Explorer before the dock took over, from an app that ignored
                // "TaskbarCreated": adopt it on its next update instead of failing it.
                if (!mine && message == NIM_MODIFY && theirs != IntPtr.Zero) mine = Adopt(nid, cds.cbData - 8);
                return mine ? new IntPtr(1) : theirs;
            }
            if (kind == 3 && cds.lpData != IntPtr.Zero && cds.cbData >= 40 && Marshal.ReadInt32(cds.lpData) == Signature)
            {
                // Shell_NotifyIconGetRect asks twice: 1 = top-left corner, 2 = width and height (shell32 adds them to the
                // corner; measured), each packed like MAKELPARAM
                int which = Marshal.ReadInt32(cds.lpData, 4);
                IntPtr owner = new IntPtr(Marshal.ReadInt32(cds.lpData, 16));
                uint id = (uint)Marshal.ReadInt32(cds.lpData, 20);
                var gb = new byte[16];
                Marshal.Copy(cds.lpData + 24, gb, 0, 16);
                RECT r;
                if (IconRect(owner, id, new Guid(gb), out r))
                {
                    int x = which == 1 ? r.Left : r.Right - r.Left, y = which == 1 ? r.Top : r.Bottom - r.Top;
                    return new IntPtr((int)(((uint)(ushort)(short)y << 16) | (ushort)(short)x));
                }
            }
            return Forward(WM_COPYDATA, w, l);   // app bar messages (SHAppBarMessage) and anything else: Explorer's answer
        }

        static uint U32(byte[] b, int off) { return BitConverter.ToUInt32(b, off); }
        static IntPtr H32(byte[] b, int off) { return new IntPtr(BitConverter.ToInt32(b, off)); }   // handles: sign-extended

        static string Str(byte[] b, int off, int chars)
        {
            int n = 0;
            while (n < chars && (b[off + n * 2] != 0 || b[off + n * 2 + 1] != 0)) n++;
            return Encoding.Unicode.GetString(b, off, n * 2);
        }

        static Guid GuidAt(byte[] b, int len)
        {
            if (len < OffGuid + 16) return Guid.Empty;
            var g = new byte[16];
            Buffer.BlockCopy(b, OffGuid, g, 0, 16);
            return new Guid(g);
        }

        static string KeyOf(IntPtr owner, uint id, Guid g)
        {
            return g != Guid.Empty ? "g:" + g.ToString("N") : "w:" + owner.ToInt64().ToString("X") + ":" + id;
        }

        int IndexOf(string key)
        {
            for (int i = 0; i < icons.Count; i++) if (icons[i].Key == key) return i;
            return -1;
        }

        /// <summary>Applies one Shell_NotifyIcon call. Returns what the call returns to the app.</summary>
        bool Handle(uint message, byte[] nid, int len)
        {
            uint flags = U32(nid, OffFlags);
            IntPtr owner = H32(nid, OffWnd);
            uint id = U32(nid, OffId);
            Guid g = (flags & NIF_GUID) != 0 ? GuidAt(nid, len) : Guid.Empty;
            string key = KeyOf(owner, id, g);
            // decode the picture outside the lock: it reads the app's icon handle, which is valid during this call
            BitmapSource image = null;
            bool hasImage = (message == NIM_ADD || message == NIM_MODIFY) && (flags & NIF_ICON) != 0;
            if (hasImage) image = Picture(H32(nid, OffIcon));

            bool result, notify = false;
            lock (gate)
            {
                int i = IndexOf(key);
                switch (message)
                {
                    case NIM_ADD:
                    case NIM_MODIFY:
                        {
                            // NIM_ADD for a known icon (an app answering "TaskbarCreated") updates it in place
                            if (i < 0 && message == NIM_MODIFY) { result = false; break; }
                            TrayIcon ic = i >= 0 ? icons[i].Copy() : New(key, owner, id, g);
                            if (owner != IntPtr.Zero && owner != ic.Owner)
                            {
                                // a GUID-named icon may move to another window of the app
                                ic.Owner = owner;
                                uint pid;
                                Native.GetWindowThreadProcessId(owner, out pid);
                                if (pid != ic.Pid) { ic.Pid = pid; ic.ExePath = ExeOf(pid); }
                            }
                            Apply(ic, flags, nid, hasImage, image);
                            if (i >= 0) icons[i] = ic; else icons.Add(ic);
                            result = notify = true;
                            break;
                        }
                    case NIM_DELETE:
                        result = i >= 0;
                        if (result) { icons.RemoveAt(i); notify = true; }
                        break;
                    case NIM_SETVERSION:
                        result = i >= 0;
                        if (result) { var ic = icons[i].Copy(); ic.Version = U32(nid, OffVersion); icons[i] = ic; notify = true; }
                        break;
                    case NIM_SETFOCUS:
                        result = i >= 0;
                        break;
                    default:
                        result = false;
                        break;
                }
            }
            if (notify) Notify();
            return result;
        }

        /// <summary>See CopyData: an update Explorer accepted for an icon this tray never saw being added.</summary>
        bool Adopt(byte[] nid, int len)
        {
            uint flags = U32(nid, OffFlags);
            if ((flags & NIF_MESSAGE) == 0 || (flags & NIF_ICON) == 0 || U32(nid, OffCallback) == 0) return false;   // nothing to click or show
            IntPtr owner = H32(nid, OffWnd);
            if (!Native.IsWindow(owner)) return false;
            uint id = U32(nid, OffId);
            Guid g = (flags & NIF_GUID) != 0 ? GuidAt(nid, len) : Guid.Empty;
            string key = KeyOf(owner, id, g);
            BitmapSource image = Picture(H32(nid, OffIcon));
            lock (gate)
            {
                if (IndexOf(key) >= 0) return true;
                var ic = New(key, owner, id, g);
                Apply(ic, flags, nid, true, image);
                icons.Add(ic);
            }
            Notify();
            return true;
        }

        TrayIcon New(string key, IntPtr owner, uint id, Guid g)
        {
            var ic = new TrayIcon { Key = key, Owner = owner, Id = id, Guid = g, Order = ++order };
            uint pid;
            Native.GetWindowThreadProcessId(owner, out pid);
            ic.Pid = pid;
            ic.ExePath = ExeOf(pid);
            return ic;
        }

        static void Apply(TrayIcon ic, uint flags, byte[] nid, bool hasImage, BitmapSource image)
        {
            if ((flags & NIF_MESSAGE) != 0) ic.CallbackMessage = U32(nid, OffCallback);
            if (hasImage) ic.Image = image;
            if ((flags & NIF_TIP) != 0) ic.Tip = Str(nid, OffTip, TipChars);
            if ((flags & NIF_STATE) != 0)
            {
                uint mask = U32(nid, OffStateMask), state = U32(nid, OffState);
                if ((mask & NIS_HIDDEN) != 0) ic.Hidden = (state & NIS_HIDDEN) != 0;
            }
            ic.ShowTip = (flags & NIF_SHOWTIP) != 0;
        }

        bool IconRect(IntPtr owner, uint id, Guid g, out RECT r)
        {
            r = new RECT();
            lock (gate)
            {
                TrayIcon ic = null;
                foreach (var i in icons)
                    if (g != Guid.Empty ? i.Guid == g : (i.Owner == owner && i.Id == id && i.Guid == Guid.Empty)) { ic = i; break; }
                if (ic == null) return false;
                if (anchors.TryGetValue(ic.Key, out r)) return true;
                if (!hasFallback) return false;
                r = fallbackAnchor;
                return true;
            }
        }

        /// <summary>Every 2 s: stay the tray apps find, drop icons whose app went away without saying so, and follow
        /// Explorer's taskbar rectangle.</summary>
        void Guard()
        {
            if (stopping) return;
            IntPtr first = Native.FindWindow(ClassName, null);
            if (first != hwnd)
            {
                Native.SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                if (Native.FindWindow(ClassName, null) != hwnd)
                {
                    if (!coveredWarned) { coveredWarned = true; Program.Log("Tray: another tray window stays in front of the dock's"); }
                }
                else missed = true;   // Explorer's taskbar was in front (Start or search open): an app may have registered there
            }
            // ask the apps again, but not more often than every few seconds while Start keeps opening and closing
            if (missed && (DateTime.UtcNow - lastResync).TotalSeconds > 5) { missed = false; Resync(); }
            bool pruned = false;
            lock (gate)
            {
                for (int i = icons.Count - 1; i >= 0; i--)
                    if (!Native.IsWindow(icons[i].Owner)) { icons.RemoveAt(i); pruned = true; }
            }
            if (pruned) Notify();
            if (explorer == IntPtr.Zero || !Native.IsWindow(explorer)) explorer = FindExplorerTray();
            MirrorRect();
        }

        void MirrorRect()
        {
            if (explorer == IntPtr.Zero) return;
            RECT e, mine;
            if (!Native.GetWindowRect(explorer, out e) || !Native.GetWindowRect(hwnd, out mine)) return;
            if (e.Left != mine.Left || e.Top != mine.Top || e.Right != mine.Right || e.Bottom != mine.Bottom)
                Native.SetWindowPos(hwnd, IntPtr.Zero, e.Left, e.Top, e.Right - e.Left, e.Bottom - e.Top, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        /// <summary>Passes a message on to Explorer's taskbar and returns its answer (sent messages wait at most a second,
        /// so a hung Explorer can never hang the apps talking to the dock).</summary>
        IntPtr Forward(uint m, IntPtr w, IntPtr l)
        {
            IntPtr ex = explorer;
            if (ex == IntPtr.Zero || !Native.IsWindow(ex)) { ex = FindExplorerTray(); explorer = ex; }
            if (ex == IntPtr.Zero) return IntPtr.Zero;
            if (m == WM_COPYDATA || InSendMessage())
            {
                IntPtr res;
                return SendMessageTimeout(ex, m, w, l, SMTO_ABORTIFHUNG, 1000, out res) == IntPtr.Zero ? IntPtr.Zero : res;
            }
            Native.PostMessage(ex, m, w, l);
            return IntPtr.Zero;
        }

        /// <summary>Explorer's main taskbar window: the Shell_TrayWnd that is not this process's.</summary>
        IntPtr FindExplorerTray()
        {
            IntPtr h = IntPtr.Zero;
            while ((h = Native.FindWindowEx(IntPtr.Zero, h, ClassName, null)) != IntPtr.Zero)
            {
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid != selfPid) return h;
            }
            return IntPtr.Zero;
        }

        void Notify()
        {
            var c = changed;
            if (c == null) return;
            try { c(); } catch (Exception ex) { Program.Log(ex); }
        }

        static string ExeOf(uint pid)
        {
            if (pid == 0) return null;
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return Native.QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { Native.CloseHandle(h); }
        }

        // ================================================================================================
        // Icon handle -> frozen bitmap (any thread)

        /// <summary>Copies an app's icon into a bitmap the UI thread can use. Handles 32-bit icons with alpha, older icons
        /// with a transparency mask, and black-and-white icons. Null when the handle is not a valid icon.</summary>
        internal static BitmapSource Picture(IntPtr icon)
        {
            if (icon == IntPtr.Zero) return null;
            ICONINFO ii;
            if (!GetIconInfo(icon, out ii)) return null;
            try
            {
                BITMAP bm;
                bool color = ii.hbmColor != IntPtr.Zero;
                if (Native.GetObject(color ? ii.hbmColor : ii.hbmMask, Marshal.SizeOf(typeof(BITMAP)), out bm) == 0) return null;
                int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
                if (!color) h /= 2;                               // black-and-white: AND mask on top of the XOR image
                if (w <= 0 || h <= 0 || w > 256 || h > 256) return null;

                IntPtr dc = Native.GetDC(IntPtr.Zero);
                try
                {
                    byte[] px = Bits(dc, color ? ii.hbmColor : ii.hbmMask, w, color ? h : h * 2);
                    if (px == null) return null;
                    byte[] outPx = new byte[w * h * 4];
                    if (color)
                    {
                        bool alpha = false;
                        for (int i = 3; i < w * h * 4; i += 4) if (px[i] != 0) { alpha = true; break; }
                        Buffer.BlockCopy(px, 0, outPx, 0, w * h * 4);
                        if (!alpha)
                        {
                            // no alpha channel: the mask says which pixels are transparent (white = see-through)
                            byte[] mask = ii.hbmMask != IntPtr.Zero ? Bits(dc, ii.hbmMask, w, h) : null;
                            for (int i = 0; i < w * h; i++)
                                outPx[i * 4 + 3] = mask != null && mask[i * 4] != 0 ? (byte)0 : (byte)255;
                        }
                    }
                    else
                    {
                        // top half = AND mask, bottom half = XOR image
                        for (int i = 0; i < w * h; i++)
                        {
                            bool clear = px[i * 4] != 0;
                            int x = (w * h + i) * 4;
                            outPx[i * 4] = px[x]; outPx[i * 4 + 1] = px[x + 1]; outPx[i * 4 + 2] = px[x + 2];
                            outPx[i * 4 + 3] = clear ? (byte)0 : (byte)255;
                        }
                    }
                    var bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, outPx, w * 4);
                    bs.Freeze();
                    return bs;
                }
                finally { Native.ReleaseDC(IntPtr.Zero, dc); }
            }
            catch (Exception) { return null; }
            finally
            {
                if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            }
        }

        static byte[] Bits(IntPtr dc, IntPtr bmp, int w, int h)
        {
            var bi = new BITMAPINFO { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var px = new byte[w * h * 4];
            return GetDIBits(dc, bmp, 0, (uint)h, px, ref bi, 0) == h ? px : null;
        }
    }
}
