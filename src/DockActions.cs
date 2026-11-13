using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Bontot
{
    /// <summary>Clicks, launching, window switching and context menus.</summary>
    internal partial class DockWindow
    {
        const string TerminalApp = "shell:AppsFolder\\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App";

        int HitTile()
        {
            if (!shown) return -1;
            POINT p;
            Native.GetCursorPos(out p);
            if (!OnMonitor(p)) return -1;
            double u, v;
            ToDock(p, out u, out v);
            if (!InZone(u, v)) return -1;
            int i = Nearest(u);
            return i >= 0 && !tiles[i].IsSep ? i : -1;
        }

        void OnLeftDown(object sender, MouseButtonEventArgs e)
        {
            int i = HitTile();
            if (i < 0) return;
            pressed = i;
            tiles[i].PressTarget = 0.88;
            stage.CaptureMouse();
            StartAnim();
            e.Handled = true;
        }

        void OnLeftUp(object sender, MouseButtonEventArgs e)
        {
            if (pressed < 0) return;
            int i = pressed;
            pressed = -1;
            stage.ReleaseMouseCapture();
            if (i >= tiles.Count) return;
            tiles[i].PressTarget = 1;
            StartAnim();
            e.Handled = true;
            if (HitTile() == i) Primary(tiles[i], true);
        }

        void OnRightUp(object sender, MouseButtonEventArgs e)
        {
            int i = HitTile();
            if (i < 0) return;
            e.Handled = true;
            ShowMenu(tiles[i]);
        }

        void OnMiddleUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            int i = HitTile();
            if (i < 0 || tiles[i].Key == null) return;
            e.Handled = true;
            Launch(tiles[i], null);
        }

        void Primary(Tile t, bool mouse)
        {
            switch (t.Kind == "app" ? "app" : t.Id)
            {
                case "start": Keys.Combo(Native.VK_LWIN); break;
                case "clock": Keys.Combo(Native.VK_LWIN, Native.VK_N); break;
                case "recycle": ShellOpen("shell:RecycleBinFolder", t); break;
                case "downloads": ToggleStack(t, !mouse); break;
                default: AppClick(t); break;
            }
        }

        /// <summary>Open if closed, focus if in background, minimise if already in front,
        /// rotate through windows when the app has several.</summary>
        void AppClick(Tile t)
        {
            if (t.Windows.Count == 0) { Launch(t, null); return; }
            IntPtr fg = Native.GetForegroundWindow();
            IntPtr root = fg == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(fg, Native.GA_ROOTOWNER);
            bool groupActive = false;
            foreach (var w in t.Windows) if (w.Hwnd == fg || w.Hwnd == root) { groupActive = true; break; }
            if (t.Windows.Count == 1)
            {
                IntPtr h = t.Windows[0].Hwnd;
                if (groupActive && !Native.IsIconic(h)) WindowCtl.Minimize(h);
                else WindowCtl.Activate(h);
            }
            else WindowCtl.Activate(groupActive ? t.Windows[t.Windows.Count - 1].Hwnd : t.Windows[0].Hwnd);
            fgTimer.Stop();
            fgTimer.Start();
        }

        // ---------- Win+1…9 / Win+0: same rules as the Windows taskbar, but in dock order ----------

        void OnWinNumber(int digit, bool shift, bool ctrl, bool alt)
        {
            holdTimer.Stop();
            try
            {
                SyncTiles(Tracker.Enumerate(), Native.GetForegroundWindow());   // dock may be hidden: use fresh window lists
                int num = digit == 0 ? 10 : digit;
                Tile t = null;
                foreach (var x in tiles) if (x.Num == num) { t = x; break; }
                if (t == null) return;
                if (alt) { KeyboardMenu(t); return; }                            // Win+Alt+n: item menu (taskbar: jump list)
                if (t.Id == "downloads") { KeyboardStack(t); return; }            // Win+n: the Downloads stack
                if (shift || t.Windows.Count == 0) { KeyLaunch(t); return; }     // Win+Shift+n: new window
                if (ctrl) { WindowCtl.Activate(t.Windows[0].Hwnd); return; }     // Win+Ctrl+n: last active window
                AppClick(t);                                                     // open / switch / minimise / cycle
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void KeyLaunch(Tile t)
        {
            TakeForeground();
            Launch(t, null);
            if (t.Launching && !fullscreen)
            {
                Reveal();   // short peek so slow apps (Discord, Spotify) visibly start: the icon hops until the window shows
                ShowHint(t.Name, "Opening…", 1800, tiles.IndexOf(t));
            }
        }

        void KeyboardMenu(Tile t)
        {
            if (fullscreen) return;
            IntPtr fg = Native.GetForegroundWindow();
            Reveal();
            TakeForeground();
            focusReturn = IntPtr.Zero;   // keyboard mode gives focus back itself (Esc)
            prevFg = fg;
            kbMode = true;
            kbIndex = tiles.IndexOf(t);
            Focus();
            ShowMenu(t);
        }

        string LaunchTargetOf(Tile t)
        {
            if (t.Pin != null) return t.Pin.LaunchTarget;
            switch (t.Id)
            {
                case "explorer": return "explorer.exe";
                case "terminal": return TerminalApp;
                case "settings": return "ms-settings:";
                case "recycle": return "shell:RecycleBinFolder";
                case "downloads": return DownloadsFolder.Path;
            }
            return t.LaunchPath;
        }

        void Launch(Tile t, string target)
        {
            if (target == null) target = LaunchTargetOf(t);
            if (ShellOpen(target, t) && t.Key != null)
            {
                t.Launching = true;
                t.LaunchAt = DateTime.UtcNow;
                t.LaunchCount = t.Windows.Count;
                StartAnim();
            }
        }

        bool ShellOpen(string target, Tile t)
        {
            string name = t != null ? t.Name : target;
            int idx = t != null ? tiles.IndexOf(t) : -1;
            if (string.IsNullOrEmpty(target))
            {
                ShowHint(name, "Don't know how to open this app", 3000, idx);
                return false;
            }
            try
            {
                string dir = File.Exists(target) ? Path.GetDirectoryName(target) : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);   // lets a running app (e.g. Edge) bring its new window to the front
                return Elevation.Start(target, null, dir);           // never with admin rights, even in admin mode
            }
            catch (Exception ex)
            {
                Program.Log("Open '" + target + "': " + ex.Message);
                ShowHint("Couldn't open " + name, ex.Message, 4000, idx);
                return false;
            }
        }

        // ---------- context menus ----------

        MenuItem Item(ContextMenu m, string header, string gesture, Action act)
        {
            return Item(m, m, header, gesture, act);
        }

        /// <summary>Adds a command to <paramref name="parent"/> (the menu itself or a submenu); clicking it closes the whole menu.</summary>
        MenuItem Item(ContextMenu m, ItemsControl parent, string header, string gesture, Action act)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
            if (act == null) mi.IsEnabled = false;
            else mi.Click += delegate
            {
                menuActed = true;
                m.IsOpen = false;
                try { act(); }
                catch (Exception ex) { Program.Log(ex); }
            };
            parent.Items.Add(mi);
            return mi;
        }

        /// <summary>Submenu header; <paramref name="current"/> shows the chosen value next to the arrow.</summary>
        static MenuItem Submenu(ContextMenu m, string header, string current)
        {
            var mi = new MenuItem { Header = header, InputGestureText = current ?? "" };
            m.Items.Add(mi);
            return mi;
        }

        static void Label(ContextMenu m, string text)
        {
            m.Items.Add(new MenuItem { Header = text, IsEnabled = false, FontSize = 11 });
        }

        static string Shorten(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "(untitled)";
            return s.Length > n ? s.Substring(0, n - 1) + "…" : s;
        }

        void ShowMenu(Tile t)
        {
            if (t == null || t.IsSep) return;
            IntPtr before = kbMode ? prevFg : Native.GetForegroundWindow();
            var m = new ContextMenu();
            menuActed = false;
            switch (t.Kind == "app" ? "app" : t.Id)
            {
                case "start": StartMenu(m); break;
                case "recycle": RecycleMenu(m); break;
                case "downloads": DownloadsMenu(m, t); break;
                case "clock": ClockMenu(m); break;
                default: AppMenu(m, t, before); break;
            }
            menuTile = tiles.IndexOf(t);
            menuOpen = true;
            m.PlacementTarget = t.Root;
            m.MaxHeight = Math.Max(200, (mon.Bottom - mon.Top) / dpi - 12);   // long jump lists scroll instead of running off screen
            // open towards the middle of the screen; offsets leave a 14 px gap to the visible menu box
            switch (side)
            {
                case Side.Right: m.Placement = PlacementMode.Left; m.HorizontalOffset = 0; m.VerticalOffset = -6; break;
                case Side.Top: m.Placement = PlacementMode.Bottom; m.HorizontalOffset = -6; m.VerticalOffset = 12; break;
                case Side.Bottom: m.Placement = PlacementMode.Top; m.HorizontalOffset = -6; m.VerticalOffset = 2; break;
                default: m.Placement = PlacementMode.Right; m.HorizontalOffset = 10; m.VerticalOffset = -6; break;
            }
            m.Closed += delegate
            {
                menuOpen = false;
                menuTile = -1;
                // Nothing chosen: give focus back to the app the user was in.
                if (!menuActed && !kbMode && before != IntPtr.Zero && before != hwnd && Native.IsWindowVisible(before))
                    Native.SetForegroundWindow(before);
                StartAnim();
            };
            if (!kbMode) { focusReturn = before; Native.SetForegroundWindow(hwnd); }   // keyboard + click-away dismissal work in the menu
            m.IsOpen = true;
            StartAnim();
        }

        void AppMenu(ContextMenu m, Tile t, IntPtr fg)
        {
            IntPtr root = fg == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(fg, Native.GA_ROOTOWNER);
            int n = t.Windows.Count;
            if (n > 0)
            {
                Label(m, n == 1 ? "Window" : n + " windows");
                foreach (var w in t.Windows)
                {
                    IntPtr h = w.Hwnd;
                    var mi = Item(m, Shorten(w.Title, 56), Native.IsIconic(h) ? "minimized" : null, delegate { WindowCtl.Activate(h); });
                    mi.IsChecked = h == fg || h == root;
                }
                m.Items.Add(new Separator());
            }
            if (Config.JumpItems > 0) AddJumpList(m, t);
            string keyHint = Config.WinNumberKeys && t.Num > 0 ? (n > 0 ? "Shift+Win+" : "Win+") + (t.Num % 10) : (n > 0 ? "Middle-click" : null);
            Item(m, n > 0 ? "New window" : "Open " + t.Name, keyHint, delegate { Launch(t, null); });
            if (t.Kind == "app")
            {
                if (t.Pin != null) Item(m, "Unpin from dock", null, delegate { Unpin(t); });
                else if (!string.IsNullOrEmpty(t.LaunchPath)) Item(m, "Pin to dock", null, delegate { PinTile(t); });
            }
            if (n > 0)
            {
                m.Items.Add(new Separator());
                var wins = t.Windows.ToArray();
                Item(m, n == 1 ? "Close window" : "Close all windows", null, delegate { foreach (var w in wins) WindowCtl.Close(w.Hwnd); });
            }
        }

        // ---------- jump lists (recent projects/files/tasks, like the taskbar) ----------

        /// <summary>Every AppUserModelID the shell may have filed this app's jump list under.</summary>
        List<string> AppIdsOf(Tile t)
        {
            var ids = new List<string>();
            const string prefix = "shell:AppsFolder\\";
            string target = LaunchTargetOf(t);
            if (target != null && target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ids.Add(target.Substring(prefix.Length));
            if (t.Key != null && t.Key.StartsWith("aumid:")) ids.Add(t.Key.Substring(6));
            switch (t.Id)
            {
                case "explorer": ids.Add("Microsoft.Windows.Explorer"); break;
                case "terminal": ids.Add("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"); break;
                case "settings": ids.Add("windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel"); break;
            }
            foreach (var w in t.Windows)
            {
                string a = ShellInfo.WindowAumid(w.Hwnd);          // per-window ids (Edge and Chrome use one per profile)
                if (a != null) ids.Add(a);
                ids.AddRange(JumpList.IdsForExe(w.ExePath));        // no explicit id: the shell uses the exe path
            }
            if (target != null && File.Exists(target)) ids.AddRange(JumpList.IdsForExe(target));
            if (t.LaunchPath != null && t.LaunchPath != target && File.Exists(t.LaunchPath)) ids.AddRange(JumpList.IdsForExe(t.LaunchPath));
            return ids;
        }

        /// <summary>The exe that opens this app's documents: a running window's process, else an exe a jump-list task points to.</summary>
        static string AppExeOf(Tile t, List<JumpCategory> cats)
        {
            foreach (var w in t.Windows) if (!string.IsNullOrEmpty(w.ExePath) && File.Exists(w.ExePath)) return w.ExePath;
            foreach (var c in cats) foreach (var it in c.Items)
                if (!it.IsDocument && !string.IsNullOrEmpty(it.Path) && it.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(it.Path)) return it.Path;
            if (t.Id == "explorer") return "explorer.exe";
            return null;
        }

        void AddJumpList(ContextMenu m, Tile t)
        {
            List<JumpCategory> cats;
            try { cats = JumpList.Read(AppIdsOf(t), Config.JumpItems, 14); }
            catch (Exception ex) { Program.Log(ex); return; }
            if (cats.Count == 0) return;
            string exe = AppExeOf(t, cats);
            foreach (var c in cats)
            {
                Label(m, c.Name);
                foreach (var it in c.Items)
                {
                    JumpItem ji = it;
                    var mi = Item(m, Shorten(ji.Title, 46), ji.Sub == null ? null : ShortenPath(ji.Sub, 26), delegate { RunJump(t, ji, exe); });
                    mi.Padding = new Thickness(6, 4, 12, 4);   // compact rows: these lists are long
                    var img = JumpList.Icon(ji);
                    if (img != null) mi.Icon = new Image { Source = img, Width = 16, Height = 16 };
                    if (ji.Tooltip != null) { mi.ToolTip = ji.Tooltip; ToolTipService.SetInitialShowDelay(mi, 700); }
                }
                m.Items.Add(new Separator());
            }
        }

        /// <summary>Keeps the start of a path and its last folder: "D:\X-Area\…\app".</summary>
        static string ShortenPath(string p, int n)
        {
            if (string.IsNullOrEmpty(p) || p.Length <= n) return p;
            int last = p.LastIndexOf('\\');
            if (last <= 0) return Shorten(p, n);
            string tail = p.Substring(last);
            int head = Math.Max(3, n - tail.Length - 2);
            return p.Substring(0, Math.Min(head, last)) + "\\…" + tail;
        }

        void RunJump(Tile t, JumpItem it, string exe)
        {
            try
            {
                string file, args = null, dir;
                if (it.IsDocument)
                {
                    bool viaApp = exe != null && (File.Exists(it.Path) || Directory.Exists(it.Path));
                    if (viaApp) { file = exe; args = "\"" + it.Path + "\""; }
                    else file = it.Path;                                          // default handler (folders, UWP apps)
                    dir = Directory.Exists(it.Path) ? it.Path : Path.GetDirectoryName(it.Path);
                }
                else
                {
                    file = Environment.ExpandEnvironmentVariables(it.Path);
                    args = Environment.ExpandEnvironmentVariables(it.Args ?? "");
                    dir = Environment.ExpandEnvironmentVariables(it.WorkDir ?? "");
                    if (dir.Length == 0 || !Directory.Exists(dir)) dir = File.Exists(file) ? Path.GetDirectoryName(file) : null;
                }
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                Elevation.Start(file, args, dir);
                if (t.Key != null)
                {
                    t.Launching = true;
                    t.LaunchAt = DateTime.UtcNow;
                    t.LaunchCount = t.Windows.Count;
                    StartAnim();
                }
            }
            catch (Exception ex)
            {
                Program.Log("Jump item '" + it.Title + "': " + ex.Message);
                ShowHint("Couldn't open " + Shorten(it.Title, 30), ex.Message, 4000, tiles.IndexOf(t));
            }
        }

        void StartMenu(ContextMenu m)
        {
            Item(m, "Start menu", "Win", delegate { Keys.Combo(Native.VK_LWIN); });
            Item(m, "Search", "Win+S", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_S); });
            Item(m, "Quick settings (Wi-Fi, sound)", "Win+A", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_A); });
            Item(m, "Notifications & calendar", "Win+N", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_N); });
            Item(m, "Task Manager", "Ctrl+Shift+Esc", delegate { Keys.Combo(Native.VK_CONTROL, Native.VK_SHIFT, Native.VK_ESCAPE); });
            m.Items.Add(new Separator());
            Label(m, Program.Title);
            Item(m, Program.Title + " settings…", null, delegate { OpenSettings(); });
            var pos = Submenu(m, "Position on screen", side.ToString());
            foreach (Side s in new[] { Side.Left, Side.Bottom, Side.Right, Side.Top })
            {
                Side to = s;
                var it = Item(m, pos, s.ToString(), null, delegate { MoveTo(to); });
                it.IsChecked = s == side;
                it.MinWidth = 150;
            }
            var wk = Item(m, "Win+1…9 open dock items", null, delegate
            {
                Config.WinNumberKeys = !Config.WinNumberKeys;
                Config.SaveSettings();
                if (winKeys != null) winKeys.Enabled = Config.WinNumberKeys;
                tipKey = null;
            });
            wk.IsChecked = Config.WinNumberKeys;
            var tb = Item(m, "Show Windows taskbar", null, delegate
            {
                Config.ShowNativeTaskbar = !Config.ShowNativeTaskbar;
                Config.SaveSettings();
                ApplyTaskbar(IntPtr.Zero);
            });
            tb.IsChecked = Config.ShowNativeTaskbar;
            bool auto = Config.Autostart;
            var au = Item(m, "Start with Windows", null, delegate { Config.Autostart = !auto; });
            au.IsChecked = auto;
            m.Items.Add(new Separator());
            Item(m, "Quit " + Program.Title, null, delegate { ExitApp(); });
        }

        void RecycleMenu(ContextMenu m)
        {
            Item(m, "Open Recycle Bin", null, delegate { ShellOpen("shell:RecycleBinFolder", null); });
            Item(m, recycleItems > 0 ? "Empty Recycle Bin (" + Plural(recycleItems, "item") + ")…" : "Recycle Bin is empty", null,
                recycleItems > 0 ? (Action)delegate
                {
                    Native.SHEmptyRecycleBin(hwnd, null, 0);   // Windows asks for confirmation itself
                    UpdateStatus(true);
                } : null);
        }

        void DownloadsMenu(ContextMenu m, Tile t)
        {
            Item(m, "Show newest downloads", Config.WinNumberKeys && t.Num > 0 ? "Win+" + (t.Num % 10) : "Click", delegate { ToggleStack(t, kbMode); });
            Item(m, "Open Downloads folder", null, delegate { ShellOpen(DownloadsFolder.Path, null); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowDownloads = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        void ClockMenu(ContextMenu m)
        {
            Item(m, "Notifications & calendar", "Win+N", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_N); });
            Item(m, "Quick settings (Wi-Fi, sound)", "Win+A", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_A); });
            m.Items.Add(new Separator());
            Item(m, "Date & time settings", null, delegate { ShellOpen("ms-settings:dateandtime", null); });
            Item(m, "Power & battery settings", null, delegate { ShellOpen("ms-settings:powersleep", null); });
        }

        void PinTile(Tile t)
        {
            var p = new Pin { Name = t.Name, Match = t.Key.StartsWith("exe:") ? t.Key.Substring(4) : t.Key, Launch = t.LaunchPath };
            Config.Pins.Add(p);
            PinsChanged();
            if (settings != null) settings.SyncFromConfig();
        }

        void Unpin(Tile t)
        {
            Config.Pins.Remove(t.Pin);
            t.Pin = null;
            PinsChanged();
            if (settings != null) settings.SyncFromConfig();
        }
    }
}
