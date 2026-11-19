using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Bontot
{
    internal static class Program
    {
        public const string Title = "Bontot";
        public const string MsgSetSide = "Bontot.SetSide", MsgSettings = "Bontot.OpenSettings", MsgReload = "Bontot.Reload", MsgQuit = "Bontot.Quit";
        /// <summary>pins.txt changed on disk: wParam = index of the pin to point at, lParam = 1 when it is new.</summary>
        public const string MsgPins = "Bontot.Pins";
        /// <summary>File in Config.Dir: the next start opens the settings window (written before a mode-switch restart).</summary>
        public const string ReopenFlag = "reopen-settings";
        static Mutex mutex;

        [STAThread]
        static int Main(string[] args)
        {
            // Safety helpers that never load WPF.
            if (args.Length == 2 && args[0] == "--watchdog") return Watchdog(args[1]);
            if (args.Length == 1 && args[0] == "--restore-taskbar") { TaskbarCtl.Show(); return 0; }
            if (args.Length == 2 && args[0] == "--position") return SetPosition(args[1]);
            if (args.Length == 1 && args[0] == "--reload") return Post(MsgReload) ? 0 : 3;
            if (args.Length == 1 && args[0] == "--quit") return Post(MsgQuit) ? 0 : 3;   // e.g. before replacing Bontot.exe
            if (args.Length == 2 && args[0] == "--pin") return PinFile(args[1]);         // "Pin to Bontot" in File Explorer
            if (args.Length >= 1 && args[0] == "--record") return RecEngine.Run(args);   // the screen recorder (started by the dock)
            // admin mode helpers (see Elevation); 740 = "needs elevation"
            if (args.Length >= 1 && args.Length <= 2 && args[0] == "--install-task")
                return Elevation.IsElevated ? Elevation.InstallTask(args.Length == 2 ? args[1] : null) : 740;
            if (args.Length == 1 && args[0] == "--uninstall-task") return Elevation.IsElevated ? Elevation.UninstallTask() : 740;
            if (args.Length == 3 && args[0] == "--relaunch") return Elevation.RelaunchHelper(args[1], args[2]);

            bool created;
            try { mutex = new Mutex(true, "Local\\Bontot.Singleton", out created); }
            catch (UnauthorizedAccessException) { created = false; }   // the running dock has admin rights
            if (!created)
            {
                // Already running: a second start (Start menu, double-click, --settings) brings up the one settings window.
                return OpenInRunningDock() ? 0 : 1;
            }
            bool wantSettings = args.Length == 1 && args[0] == "--settings";
            // Admin mode is on but this copy was started by hand without admin rights: start the task instead, so
            // the dock keeps working over admin apps. Falls back to a normal start if the task can't run.
            if (!Elevation.IsElevated && Elevation.TaskInstalled)
            {
                if (wantSettings) TryWrite(Path.Combine(Config.Dir, ReopenFlag));
                mutex.ReleaseMutex();
                mutex.Dispose();
                mutex = null;
                if (Elevation.RunTask()) return 0;
                try { mutex = new Mutex(true, "Local\\Bontot.Singleton", out created); }
                catch (UnauthorizedAccessException) { created = false; }
                if (!created) return OpenInRunningDock() ? 0 : 1;
            }
            try { return RunApp(wantSettings); }
            finally { TaskbarCtl.Show(); }
        }

        static void TryWrite(string file)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllText(file, ""); }
            catch (Exception ex) { Log(ex); }
        }

        /// <summary>Restores the Windows taskbar when the dock process ends for any reason (crash, kill, logoff).</summary>
        static int Watchdog(string pidText)
        {
            int pid;
            if (!int.TryParse(pidText, out pid)) return 2;
            bool clean = false;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    p.WaitForExit();
                    clean = p.ExitCode == 0;
                }
            }
            catch (Exception) { }
            TaskbarCtl.Show();
            // The dock ended without closing its system tray (crash, kill): Explorer's tray is the one apps find again
            // and already knows their icons, but ask them to register once more in case one update never reached it.
            if (!clean) Native.PostMessage(new IntPtr(0xFFFF) /* HWND_BROADCAST */, Native.RegisterWindowMessage("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
            return 0;
        }

        /// <summary>Asks the running dock to show its settings window. Windows lets a program the user just started bring
        /// a window to the front, but often not a program that has been running for hours (the dock), so this process
        /// also brings an open settings window forward itself and hands its right to the dock (see Post).</summary>
        static bool OpenInRunningDock()
        {
            try
            {
                IntPtr dock = Native.FindWindow(null, Title), open = Native.FindWindow(null, Title + " settings");
                if (dock != IntPtr.Zero && open != IntPtr.Zero && Native.IsWindowVisible(open))
                {
                    uint dockPid, openPid;
                    Native.GetWindowThreadProcessId(dock, out dockPid);
                    Native.GetWindowThreadProcessId(open, out openPid);
                    if (dockPid == openPid)
                    {
                        if (Native.IsIconic(open)) Native.ShowWindow(open, Native.SW_RESTORE);
                        Native.SetForegroundWindow(open);
                    }
                }
            }
            catch (Exception ex) { Log(ex); }
            return Post(MsgSettings);
        }

        /// <summary>Sends a registered message to the running dock; false when no dock is running.</summary>
        static bool Post(string message, int wParam = 0, int lParam = 0)
        {
            IntPtr h = Native.FindWindow(null, Title);
            if (h == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            Native.AllowSetForegroundWindow(pid);   // the dock may bring its settings window to the front
            Native.PostMessage(h, Native.RegisterWindowMessage(message), new IntPtr(wParam), new IntPtr(lParam));
            return true;
        }

        /// <summary>Bontot.exe --pin &lt;app.exe or shortcut.lnk&gt; : adds a pin and shows it in the running dock.
        /// The pin goes into pins.txt (the same file hand edits use) and the dock is only told to re-read it, so
        /// an admin-mode dock never has to accept data from a normal-rights process.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        /// <summary>"Add to Bontot as a stack" on a folder in File Explorer: written to settings.ini, the running dock re-reads it.</summary>
        static int AddStackFolder(string dir)
        {
            Mutex gate = null;
            bool locked = false;
            try
            {
                try { gate = new Mutex(false, @"Local\Bontot.PinFile"); locked = gate.WaitOne(5000); }
                catch (AbandonedMutexException) { locked = true; }
                catch (Exception ex) { Log(ex); }
                Config.Load();
                if (Config.AddStack(dir)) Config.SaveSettings();
            }
            finally
            {
                if (gate != null)
                {
                    if (locked) { try { gate.ReleaseMutex(); } catch (Exception) { } }
                    gate.Dispose();
                }
            }
            Post(MsgReload);
            return 0;
        }

        static int PinFile(string file)
        {
            if (System.IO.Directory.Exists(file.Trim().Trim('"'))) return AddStackFolder(file);
            string error;
            Pin pin = Pin.FromFile(file, out error);
            if (pin == null)
            {
                Native.MessageBox(IntPtr.Zero, error, Title, Native.MB_ICONINFORMATION | Native.MB_SETFOREGROUND);
                return 2;
            }
            int index;
            bool added;
            Mutex gate = null;      // several files chosen in Explorer = several Bontot.exe at once
            bool locked = false;
            try
            {
                try { gate = new Mutex(false, "Local\\Bontot.PinFile"); locked = gate.WaitOne(5000); }
                catch (AbandonedMutexException) { locked = true; }
                catch (Exception ex) { Log(ex); }
                Config.Load();
                added = Config.AddPin(pin, out index);
                if (added) Config.SavePins();
            }
            finally
            {
                if (gate != null)
                {
                    if (locked) { try { gate.ReleaseMutex(); } catch (Exception) { } }
                    gate.Dispose();
                }
            }
            Post(MsgPins, index, added ? 1 : 0);   // no dock running: it reads pins.txt at its next start
            return 0;
        }

        /// <summary>Bontot.exe --position left|right|top|bottom : moves the running dock (or saves it for next start).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static int SetPosition(string value)
        {
            Side s;
            if (!Config.TryParseSide(value, out s)) return 2;
            if (Post(MsgSetSide, (int)s)) return 0;
            Config.Load();
            Config.Position = s;
            Config.SaveSettings();
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int RunApp(bool openSettings)
        {
            StartWatchdog();
            var app = new System.Windows.Application();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += (s, e) => { Log(e.Exception); e.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => { Log(e.ExceptionObject as Exception); TaskbarCtl.Show(); };
            app.Exit += (s, e) => TaskbarCtl.Show();
            Config.Load();
            Glyphs.Accent = Config.Accent;
            Theme.Apply(Config.Accent);
            if (Config.FirstRun || Config.Migrated) Config.Autostart = true;   // also replaces the old "IslandDock" Run entry
            if (Elevation.IsElevated && Elevation.TaskInstalledCached) Config.SetRunValue(false);   // never two autostarts
            ExplorerMenu.Apply(Config.ExplorerMenu);   // keeps "Pin to Bontot" pointing at this exe
            string flag = Path.Combine(Config.Dir, ReopenFlag);
            if (File.Exists(flag))
            {
                try { File.Delete(flag); } catch (Exception ex) { Log(ex); }
                openSettings = true;
            }
            var dock = new DockWindow();
            dock.Show();
            if (openSettings) dock.OpenSettings();
            return app.Run();
        }

        static void StartWatchdog()
        {
            try
            {
                var me = Process.GetCurrentProcess();
                var psi = new ProcessStartInfo(me.MainModule.FileName, "--watchdog " + me.Id);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch (Exception ex) { Log(ex); }
        }

        internal static void Log(Exception ex) { if (ex != null) Log(ex.ToString()); }

        internal static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Config.Dir);
                string file = Path.Combine(Config.Dir, "error.log");
                if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024) File.Delete(file);
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch (Exception) { }
        }
    }
}
