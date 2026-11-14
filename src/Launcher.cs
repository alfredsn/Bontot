using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// Asks the desktop shell (Explorer) to open something, the same way the Start menu and the taskbar do.
    /// This is how an elevated dock starts apps without admin rights: Explorer runs ShellExecute itself, so the
    /// app is Explorer's child with Explorer's token and environment. Compared with CreateProcessWithTokenW +
    /// rundll32 there is no Secondary Logon service and no helper process in between, and the new app gets its
    /// foreground rights from Explorer instead of from a service.
    /// </summary>
    internal static class DesktopShell
    {
        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IShellWindows
        {
            int Count { get; }
            [return: MarshalAs(UnmanagedType.IDispatch)] object Item([MarshalAs(UnmanagedType.Struct)] object index);
            [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
            void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int cookie);
            void RegisterPending(int threadId, ref object loc, ref object locRoot, int swClass, out int cookie);
            void Revoke(int cookie);
            void OnNavigate(int cookie, ref object loc);
            void OnActivated(int cookie, bool active);
            [return: MarshalAs(UnmanagedType.IDispatch)] object FindWindowSW(ref object loc, ref object locRoot, int swClass, out int hwnd, int options);
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IServiceProvider
        {
            [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellBrowser
        {
            [PreserveSig] int GetWindow(out IntPtr hwnd);
            [PreserveSig] int ContextSensitiveHelp(bool enter);
            [PreserveSig] int InsertMenusSB(IntPtr menu, IntPtr widths);
            [PreserveSig] int SetMenuSB(IntPtr menu, IntPtr oleMenu, IntPtr active);
            [PreserveSig] int RemoveMenusSB(IntPtr menu);
            [PreserveSig] int SetStatusTextSB(IntPtr text);
            [PreserveSig] int EnableModelessSB(bool enable);
            [PreserveSig] int TranslateAcceleratorSB(IntPtr msg, ushort id);
            [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
            [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
            [PreserveSig] int GetControlWindow(uint id, out IntPtr hwnd);
            [PreserveSig] int SendControlMsg(uint id, uint msg, IntPtr w, IntPtr l, out IntPtr ret);
            [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView view);
        }

        [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellView
        {
            [PreserveSig] int GetWindow(out IntPtr hwnd);
            [PreserveSig] int ContextSensitiveHelp(bool enter);
            [PreserveSig] int TranslateAccelerator(IntPtr msg);
            [PreserveSig] int EnableModeless(bool enable);
            [PreserveSig] int UIActivate(uint state);
            [PreserveSig] int Refresh();
            [PreserveSig] int CreateViewWindow(IntPtr prev, IntPtr settings, IntPtr browser, IntPtr rect, out IntPtr hwnd);
            [PreserveSig] int DestroyViewWindow();
            [PreserveSig] int GetCurrentInfo(IntPtr settings);
            [PreserveSig] int AddPropertySheetPages(uint reserved, IntPtr add, IntPtr l);
            [PreserveSig] int SaveViewState();
            [PreserveSig] int SelectItem(IntPtr pidl, uint flags);
            [PreserveSig] int GetItemObject(uint item, ref Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object ppv);
        }

        static readonly Guid ClsidShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        static readonly Guid SidTopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        static readonly Guid IidDispatch = new Guid("00020400-0000-0000-C000-000000000046");
        const int SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1, SW_SHOWNORMAL = 1;
        const uint SVGIO_BACKGROUND = 0;

        /// <summary>ShellExecute inside Explorer (default verb). False when there is no desktop shell to ask
        /// (Explorer is restarting, or another shell is in use); the caller then falls back to another way.
        /// Call from an STA thread.</summary>
        public static bool Execute(string file, string args, string dir)
        {
            object windows = null, desktop = null, browser = null, background = null, app = null;
            IShellView view = null;
            try
            {
                windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellWindows));
                object loc = 0 /* CSIDL_DESKTOP */, root = null;
                int hwnd;
                desktop = ((IShellWindows)windows).FindWindowSW(ref loc, ref root, SWC_DESKTOP, out hwnd, SWFO_NEEDDISPATCH);
                var services = desktop as IServiceProvider;
                if (services == null) return false;
                Guid sid = SidTopLevelBrowser, iid = typeof(IShellBrowser).GUID;
                if (services.QueryService(ref sid, ref iid, out browser) != 0 || browser == null) return false;
                if (((IShellBrowser)browser).QueryActiveShellView(out view) != 0 || view == null) return false;
                Guid disp = IidDispatch;
                if (view.GetItemObject(SVGIO_BACKGROUND, ref disp, out background) != 0 || background == null) return false;
                app = background.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, background, null);
                if (app == null) return false;
                app.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, app,
                    new object[] { file, args ?? "", dir ?? "", "", SW_SHOWNORMAL });
                return true;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                Program.Log("Desktop shell launch of '" + file + "' failed: " + inner.Message);
                return false;
            }
            finally
            {
                foreach (object o in new[] { app, background, view, browser, desktop, windows })
                    if (o != null && Marshal.IsComObject(o)) { try { Marshal.ReleaseComObject(o); } catch (Exception) { } }
            }
        }
    }

    /// <summary>Starts apps on a background thread so a slow shell, disk or network path can never freeze the dock.
    /// Each launch gets its own short-lived STA thread: launches are rare, and one that hangs must not hold up the next.</summary>
    internal static class Launcher
    {
        /// <summary>A launch slower than this is written to error.log (helps to find out what was slow).</summary>
        const int SlowMs = 1500;

        /// <summary>A drive or UNC path (not a shell: item, a URI or a bare exe name).</summary>
        static bool OnDisk(string s)
        {
            return s.Length >= 3 && ((s[1] == ':' && (s[2] == '\\' || s[2] == '/')) || s.StartsWith("\\\\"));
        }

        /// <summary><paramref name="done"/> runs on the background thread: null = started, else what went wrong.</summary>
        public static void Start(string file, string args, string dir, Action<Exception> done)
        {
            var t = new Thread(delegate()
            {
                Exception error = null;
                var sw = Stopwatch.StartNew();
                try
                {
                    // Disk checks happen here, not on the UI thread: a pin on a sleeping drive or a dead network share can take seconds.
                    if (OnDisk(file))
                    {
                        bool isFile = File.Exists(file);
                        if (!isFile && !Directory.Exists(file)) throw new FileNotFoundException("It is no longer at " + file);
                        if (string.IsNullOrEmpty(dir) && isFile) dir = Path.GetDirectoryName(file);
                    }
                    if (!Elevation.Start(file, args, dir)) error = new InvalidOperationException("Windows didn't start it.");
                }
                catch (Exception ex) { error = ex; }
                if (sw.ElapsedMilliseconds >= SlowMs) Program.Log("Slow launch (" + sw.ElapsedMilliseconds + " ms): " + file);
                if (done != null)
                {
                    try { done(error); }
                    catch (Exception ex) { Program.Log(ex); }
                }
            });
            t.IsBackground = true;
            t.Name = "Bontot.Launch";
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }
}
