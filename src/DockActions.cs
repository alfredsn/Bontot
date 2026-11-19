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
            CancelPress();
            POINT p;
            Native.GetCursorPos(out p);
            double v;
            ToDock(p, out pressU, out v);
            pressTile = tiles[i];
            pressFixed = false;
            pressTile.PressTarget = 0.88;
            stage.CaptureMouse();
            StartAnim();
            e.Handled = true;
        }

        void OnLeftUp(object sender, MouseButtonEventArgs e)
        {
            Tile t = pressTile;
            if (t == null) return;
            e.Handled = true;
            bool click;
            if (dragTile != null)
            {
                // a drag is not a click, unless the tile never left its place (an unsteady click on a touchpad)
                POINT p;
                Native.GetCursorPos(out p);
                double u, v;
                ToDock(p, out u, out v);
                click = tiles.IndexOf(t) == dragFrom && Math.Abs(u - pressU) <= S * 0.5;
                EndDrag(true);
            }
            else
            {
                pressTile = null;
                stage.ReleaseMouseCapture();
                t.PressTarget = 1;
                StartAnim();
                int i = HitTile();
                click = i >= 0 && tiles[i] == t;
            }
            if (!click) return;
            // Like the taskbar: the second click of a double-click does nothing. Otherwise it would minimise the
            // window the first click just brought up, or start the app twice.
            DateTime now = DateTime.UtcNow;
            if (t == lastClickTile && (now - lastClickAt).TotalMilliseconds < Native.GetDoubleClickTime()) return;
            lastClickTile = t;
            lastClickAt = now;
            Primary(t, true);
        }

        /// <summary>Drops a press or drag without acting on it (capture lost, tiles rebuilt, dock moved).</summary>
        void CancelPress()
        {
            if (dragTile != null) { EndDrag(false); return; }
            Tile t = pressTile;
            if (t == null) return;
            pressTile = null;
            t.PressTarget = 1;
            if (stage.IsMouseCaptured) stage.ReleaseMouseCapture();
            StartAnim();
        }

        void OnRightUp(object sender, MouseButtonEventArgs e)
        {
            if (pressTile != null) return;
            int i = HitTile();
            if (i < 0) return;
            e.Handled = true;
            ShowMenu(tiles[i]);
        }

        void OnMiddleUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle || pressTile != null) return;
            int i = HitTile();
            if (i < 0 || tiles[i].Key == null) return;
            e.Handled = true;
            Launch(tiles[i], null);
        }

        // ---------- drag an app along the dock to reorder it ----------

        static bool CanPin(Tile t)
        {
            return t.Kind == "app" && t.Pin == null && t.Key != null && !t.Key.StartsWith("pid:") && !string.IsNullOrEmpty(t.LaunchPath);
        }

        /// <summary>Where a dragged app may go (indexes in <see cref="tiles"/>). Pinned apps stay among the pins.
        /// A running app that is not pinned may move among the running apps, or in front of a pin, which pins it there.</summary>
        bool DragRange(Tile t, out int lo, out int hi)
        {
            lo = hi = -1;
            if (t.Kind != "app") return false;
            int first = -1, last = -1, pins = 0;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (tiles[i].Kind != "app") continue;
                if (first < 0) first = i;
                last = i;
                if (tiles[i].Pin != null) pins++;
            }
            if (first < 0) return false;
            if (t.Pin != null) { lo = first; hi = first + pins - 1; }
            else { lo = CanPin(t) ? first : first + pins; hi = last; }
            return hi > lo;
        }

        void BeginDrag(double pu)
        {
            Tile t = pressTile;
            int lo, hi;
            if (t == null || !DragRange(t, out lo, out hi)) { pressFixed = true; return; }
            dragTile = t;
            dragFrom = tiles.IndexOf(t);
            dragLo = lo;
            dragHi = hi;
            dragGrab = pu - t.Cu;
            dragU = t.Cu;
            t.Off = 0;
            t.PressTarget = 1.1;             // picked up: a little bigger, lifted off the dock
            Panel.SetZIndex(t.Root, 15);
            hintUntil = DateTime.MinValue;
        }

        /// <summary>Follows the pointer; the other apps make room as the dragged one moves over them.</summary>
        void DragMove(double pu)
        {
            Tile t = dragTile;
            int i = tiles.IndexOf(t);
            if (i < 0) { EndDrag(false); return; }
            double c = pu - dragGrab;
            // A neighbour gives way once the dragged app is a little past the halfway point between the two places.
            // The same margin on the way back keeps them from flipping to and fro at the boundary.
            int j = i;
            while (j > dragLo && c < tiles[j - 1].Rest + (tiles[j].Rest - tiles[j - 1].Rest) * 0.38) j--;
            while (j < dragHi && c > tiles[j].Rest + (tiles[j + 1].Rest - tiles[j].Rest) * 0.62) j++;
            if (j != i)
            {
                var old = SnapshotCu();
                tiles.RemoveAt(i);
                tiles.Insert(j, t);
                RestLayout();
                Glide(old);
            }
            dragU = Clamp(c, tiles[dragLo].Rest - S * 0.4, tiles[dragHi].Rest + S * 0.4);
        }

        /// <summary>Drop (commit) or put the app back where it was (Esc, lost capture).</summary>
        void EndDrag(bool commit)
        {
            Tile t = dragTile;
            if (t == null) return;
            dragTile = null;
            pressTile = null;
            if (stage.IsMouseCaptured) stage.ReleaseMouseCapture();
            t.PressTarget = 1;
            Panel.SetZIndex(t.Root, 10);
            int i = tiles.IndexOf(t);
            if (i < 0) { StartAnim(); return; }
            var old = SnapshotCu();          // the dragged tile glides from where it was dropped into its slot
            if (!commit && i != dragFrom && dragFrom >= 0 && dragFrom < tiles.Count)
            {
                tiles.RemoveAt(i);
                tiles.Insert(dragFrom, t);
                i = dragFrom;
            }
            RestLayout();
            Glide(old);
            StartAnim();
            if (commit && i != dragFrom)
            {
                try { CommitOrder(t); }
                catch (Exception ex) { Program.Log(ex); tileSig = null; Refresh(true); }
            }
        }

        /// <summary>Writes the order shown in the dock back to the pins (saved) or to the running apps.</summary>
        void CommitOrder(Tile t)
        {
            int before = 0, pinsBefore = 0;
            foreach (var x in tiles)
            {
                if (x == t) break;
                if (x.Kind != "app") continue;
                before++;
                if (x.Pin != null) pinsBefore++;
            }
            if (t.Pin != null)
            {
                Pin p = t.Pin;
                Config.Pins.Remove(p);
                Config.Pins.Insert(Math.Min(pinsBefore, Config.Pins.Count), p);
                PinsChanged();
                if (settings != null) settings.SyncFromConfig();
            }
            else if (before < Config.Pins.Count)
            {
                // dropped in front of a pinned app: it stays there, so it becomes a pin
                PinTile(t, pinsBefore);
                ShowHint(t.Name, "Pinned to " + Program.Title, 2400, tiles.IndexOf(t));
            }
            else
            {
                runningOrder.Clear();
                foreach (var x in tiles)
                    if (x.Key != null && x.Pin == null && (x.Kind == "app" || (x.Kind == "builtin" && !HasFixedTile(x.Key)))) runningOrder.Add(x.Key);
                tileSig = null;
                Refresh(true);
            }
        }

        void Primary(Tile t, bool mouse)
        {
            switch (t.Kind == "app" ? "app" : t.Id)
            {
                case "start": Keys.Combo(Native.VK_LWIN); break;
                case "clock": Keys.Combo(Native.VK_LWIN, Native.VK_N); break;
                case "desktops": Keys.Combo(Native.VK_LWIN, VK_TAB); break;   // Task view
                case "record": RecordClick(t); break;
                case "recycle": ShellOpen("shell:RecycleBinFolder", t); break;
                case "downloads":
                case "folder": ToggleStack(t, !mouse); break;
                case "quick": ToggleQuick(t, !mouse); break;
                case "tray": ToggleTray(t, !mouse); break;
                case "trayicon": TrayTileClick(t, !mouse); break;
                default: AppClick(t); break;
            }
        }

        /// <summary>Open if closed, focus if in background, minimise if already in front,
        /// rotate through windows when the app has several.</summary>
        void AppClick(Tile t)
        {
            // never act on a stale window list (a window closed a moment ago would swallow the click)
            t.Windows.RemoveAll(w => !Native.IsWindow(w.Hwnd) || !Native.IsWindowVisible(w.Hwnd));
            if (t.Windows.Count == 0)
            {
                if (!JustLaunched(t)) Launch(t, null);   // it is already on its way: don't start it twice
                return;
            }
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
                if (t.Id == "downloads" || t.Id == "folder") { KeyboardStack(t); return; }   // Win+n: the Downloads (or a folder) stack
                if (t.Id == "quick") { KeyboardQuick(t); return; }               // Win+n: the Quick settings panel
                if (t.Id == "tray") { KeyboardTray(t); return; }                 // Win+n: the System tray panel
                if (t.Id == "record") { if (Recording) StopRecording(false); else KeyboardMenu(t); return; }   // Win+n: options, or stop
                if (t.Id == "trayicon") { if (alt) TrayTileMenu(t, true); else TrayTileClick(t, true); return; }   // a tray icon in the dock
                if (t.Kind == "builtin" && t.Key == null) { Primary(t, false); return; }   // Desktops, Recycle Bin, clock…: same as a click
                if (shift || t.Windows.Count == 0) { KeyLaunch(t); return; }     // Win+Shift+n: new window
                if (ctrl) { WindowCtl.Activate(t.Windows[0].Hwnd); return; }     // Win+Ctrl+n: last active window
                AppClick(t);                                                     // open / switch / minimise / cycle
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>The app was started a moment ago and has not shown its window yet.</summary>
        static bool JustLaunched(Tile t) { return t.Launching && (DateTime.UtcNow - t.LaunchAt).TotalSeconds < 3; }

        void KeyLaunch(Tile t)
        {
            if (JustLaunched(t)) return;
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
                case "folder": return t.LaunchPath;
            }
            return t.LaunchPath;
        }

        void Launch(Tile t, string target)
        {
            if (target == null) target = LaunchTargetOf(t);
            Open(target, null, null, t, t.Key != null ? t : null);
        }

        void ShellOpen(string target, Tile t) { Open(target, null, null, t, null); }

        /// <summary>Opens a file, folder, app, URI or shell: item without blocking the dock: the work happens on a
        /// background thread (see <see cref="Launcher"/>), never with admin rights, even in admin mode.
        /// <paramref name="t"/> names the item in messages; <paramref name="track"/> is the tile that should get a
        /// new window from this (its icon hops until the window is there, and the window is brought to the front).</summary>
        void Open(string file, string args, string dir, Tile t, Tile track, string label = null)
        {
            string name = label ?? (t != null ? t.Name : file);
            if (string.IsNullOrEmpty(file))
            {
                ShowHint(name, "Don't know how to open this app", 3000, t != null ? tiles.IndexOf(t) : -1);
                return;
            }
            // While this click or shortcut still gives the dock the right to: let the app that answers
            // (often one that is already running, like Edge) bring its window to the front.
            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
            if (track != null) Track(track);
            Launcher.Start(file, args, dir, delegate(Exception error)
            {
                if (error == null) return;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Program.Log("Open '" + file + "': " + error.Message);
                    if (track != null) track.Launching = false;
                    SettleFocus();
                    if (!fullscreen) Reveal();
                    ShowHint("Couldn't open " + name, error.Message, 4500, t != null ? tiles.IndexOf(t) : -1);
                }));
            });
        }

        // ---------- following a launch until its window is in front ----------

        const double LaunchWait = 12, RelaunchWait = 4;   // seconds a new app / an already running app gets to show a window

        /// <summary>Remembers what was on screen when the launch began, then polls quickly (also while the dock is
        /// hidden) until the app shows a new window.</summary>
        void Track(Tile t)
        {
            IntPtr fg = Native.GetForegroundWindow();
            t.LaunchSeen = new HashSet<IntPtr>();
            foreach (var w in Tracker.Enumerate()) t.LaunchSeen.Add(w.Hwnd);
            t.LaunchHad = t.Windows.Count > 0;
            t.LaunchFg = fg == hwnd ? focusReturn : fg;
            t.LaunchAt = DateTime.UtcNow;
            t.Launching = true;
            launchTimer.Start();
            StartAnim();
        }

        void LaunchTick()
        {
            try
            {
                if (!AnyLaunching()) { launchTimer.Stop(); SettleFocus(); return; }
                SyncTiles(Tracker.Enumerate(), Native.GetForegroundWindow());
                if (!AnyLaunching()) { launchTimer.Stop(); SettleFocus(); }
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Called from SyncTiles for a tile that is waiting for its app. <paramref name="fg"/>/<paramref name="root"/>:
        /// the foreground window and its owner, <paramref name="wins"/>: every task window right now.</summary>
        void FollowLaunch(Tile t, List<WinInfo> wins, IntPtr fg, IntPtr root)
        {
            WinInfo fresh = null;
            foreach (var w in t.Windows) if (!t.LaunchSeen.Contains(w.Hwnd)) { fresh = w; break; }
            if (fresh != null)
            {
                t.Launching = false;
                bool inFront = false;
                foreach (var w in t.Windows) if (w.Hwnd == fg || w.Hwnd == root) { inFront = true; break; }
                // Windows does not always let a freshly started app take the foreground; with the taskbar hidden it would
                // open unseen behind the current window. Bring it up, unless the user has moved on to something else.
                bool waiting = fg == IntPtr.Zero || fg == hwnd || fg == t.LaunchFg || root == t.LaunchFg;
                if (!inFront && waiting && !menuOpen && !kbMode)
                {
                    focusReturn = IntPtr.Zero;
                    WindowCtl.Activate(fresh.Hwnd);
                }
                return;
            }
            double waited = (DateTime.UtcNow - t.LaunchAt).TotalSeconds;
            // An app that was already open may answer by focusing its old window, or the pin may name another exe than
            // the one that owns the window: a window that came to the front since the launch counts as the answer.
            bool answered = false;
            if (waited > 0.3 && fg != IntPtr.Zero && fg != hwnd && fg != t.LaunchFg && root != t.LaunchFg)
            {
                if (t.Active) answered = true;
                else foreach (var w in wins) if ((w.Hwnd == fg || w.Hwnd == root) && !t.LaunchSeen.Contains(w.Hwnd)) { answered = true; break; }
            }
            if (answered || waited > (t.LaunchHad ? RelaunchWait : LaunchWait)) t.Launching = false;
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
            if (t.Kind == "builtin" && t.Id == "trayicon") { TrayTileMenu(t, kbMode); return; }   // the app's own menu
            IntPtr before = kbMode ? prevFg : Native.GetForegroundWindow();
            var m = new ContextMenu();
            menuActed = false;
            switch (t.Kind == "app" ? "app" : t.Id)
            {
                case "start": StartMenu(m); break;
                case "recycle": RecycleMenu(m); break;
                case "downloads": DownloadsMenu(m, t); break;
                case "folder": FolderMenu(m, t); break;
                case "desktops": DesktopsMenu(m); break;
                case "record": RecordMenu(m, t); break;
                case "quick": QuickMenu(m, t); break;
                case "tray": TrayMenu(m, t); break;
                case "clock": ClockMenu(m); break;
                default: AppMenu(m, t, before); break;
            }
            menuTile = tiles.IndexOf(t);
            ClosePreview();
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
                if (t.Pin != null) Item(m, "Unpin from " + Program.Title, null, delegate { Unpin(t); });
                else if (CanPin(t)) Item(m, "Pin to " + Program.Title, null, delegate { PinTile(t, -1); });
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
                Open(file, args, dir, t, t.Key != null ? t : null, Shorten(it.Title, 30));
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
                ApplyTaskbarNow();   // also hands the system tray back to the taskbar (or takes it)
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

        void FolderMenu(ContextMenu m, Tile t)
        {
            string dir = t.LaunchPath;
            Item(m, "Show newest files", Config.WinNumberKeys && t.Num > 0 ? "Win+" + (t.Num % 10) : "Click", delegate { ToggleStack(t, kbMode); });
            Item(m, "Open " + Shorten(t.Name, 40), null, delegate { ShellOpen(dir, null); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate { RemoveStack(dir); });
        }

        internal void RemoveStack(string dir)
        {
            Config.Stacks.RemoveAll(s => string.Equals(s, dir, StringComparison.OrdinalIgnoreCase));
            Config.SaveSettings();
            Restyle();
            if (settings != null) settings.SyncFromConfig();
        }

        /// <summary>Adds a folder to the dock as a stack (dropped on the dock, or from File Explorer) and points at it.</summary>
        internal void AddStack(string dir)
        {
            string d = Config.NormalizeDir(dir);
            bool added = Config.AddStack(dir);
            if (added) { Config.SaveSettings(); Restyle(); if (settings != null) settings.SyncFromConfig(); }
            int at = -1;
            for (int i = 0; i < tiles.Count; i++)
                if (tiles[i].Id == "folder" && string.Equals(tiles[i].LaunchPath, d, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
            if (!fullscreen) Reveal();
            ShowHint(d == null ? dir : System.IO.Path.GetFileName(d), added ? "Added as a stack · click it to see the newest files" : "Already in the dock", 3200, at);
        }

        void ClockMenu(ContextMenu m)
        {
            Item(m, "Notifications & calendar", "Win+N", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_N); });
            Item(m, "Quick settings (Wi-Fi, sound)", "Win+A", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_A); });
            m.Items.Add(new Separator());
            Item(m, "Date & time settings", null, delegate { ShellOpen("ms-settings:dateandtime", null); });
            Item(m, "Power & battery settings", null, delegate { ShellOpen("ms-settings:powersleep", null); });
        }

        /// <summary>Pins a running app at <paramref name="at"/> in the pin list (-1 = after the last pin).</summary>
        void PinTile(Tile t, int at)
        {
            var p = new Pin { Name = (t.Name ?? "App").Replace('|', ' '), Match = t.Key.StartsWith("exe:") ? t.Key.Substring(4) : t.Key, Launch = t.LaunchPath };
            int index;
            Config.AddPin(p, out index, at);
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
