using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Bontot
{
    /// <summary>One dock item: built-in glyph, app, separator or the clock chip.</summary>
    internal class Tile
    {
        public string Kind, Id, Key, Name, IconSource, LaunchPath, Look;
        public Pin Pin;
        public List<WinInfo> Windows = new List<WinInfo>();
        public bool Active, Launching, Full;
        // A launch the dock is following: when it began, the task windows that existed then, whether the app already
        // had a window, and the window that was in front (see DockWindow.Track / FollowLaunch).
        public DateTime LaunchAt;
        public HashSet<IntPtr> LaunchSeen = new HashSet<IntPtr>();
        public bool LaunchHad;
        public IntPtr LaunchFg;
        public int Num = -1;                     // Win+Num shortcut (10 = Win+0), -1 = none
        public Border Badge;
        public TextBlock BadgeText;
        public FrameworkElement Root;
        public Border Face, Dot, Battery, Track;
        public Image Icon;
        public TextBlock Hours, Minutes;
        public readonly MatrixTransform Xf = new MatrixTransform();
        // H = length along the dock at rest, LH = current (magnified) slot length, Rest/Cu = centre along the dock
        // Lift = how far a dragged tile floats off the dock
        public double H, LH, Rest, Mag, Press = 1, PressV, PressTarget = 1, Appear = 1, Off, Cu, Hop, Lift;
        public Rect Box;                          // where the tile is drawn right now (window coordinates)
        public bool IsSep { get { return Kind == "sep"; } }
    }

    /// <summary>Tiles, magnification loop, tooltips and status (clock, battery, recycle bin).</summary>
    internal partial class DockWindow
    {
        static readonly CultureInfo English = new CultureInfo("en-US");
        readonly List<Tile> tiles = new List<Tile>();
        readonly Dictionary<string, Tile> tileCache = new Dictionary<string, Tile>();
        readonly List<string> runningOrder = new List<string>();
        string tileSig, hintTitle, hintSub, tipKey;
        double restStart, restEnd, capStart, capEnd, lastShadowStart = -1, lastShadowLen = -1, tipW, tipH;
        int hot = -1, menuTile = -1, hintTile = -1, battPct = -1, lastBattery = -99, lastMinute = -1;
        Tile pressTile, dragTile;                 // tile under the held mouse button; tile being dragged along the dock
        bool pressFixed;                          // the pressed tile can't be moved (built-in item, nothing to swap with)
        double pressU, dragGrab, dragU;           // pointer at press (dock space); pointer minus tile centre; dragged tile's centre
        int dragFrom, dragLo, dragHi;             // where the drag started and the range it may move in (indexes in tiles)
        Tile lastClickTile;                       // for ignoring the second click of a double-click
        DateTime lastClickAt = DateTime.MinValue;
        long recycleItems;
        bool animating, tipVisible, charging, menuActed;
        DateTime hotSince = DateTime.MinValue, tipGone = DateTime.MinValue, hintUntil = DateTime.MinValue, lastRecycle = DateTime.MinValue;
        TimeSpan lastFrame;
        Tile clockTile, recycleTile;

        readonly Brush glyphBg = Grad(0xEB, 40, 50, 86, 0xEB, 17, 22, 40);
        readonly Brush glyphEdge = Grad(97, 143, 211, 255, 26, 143, 211, 255);
        readonly Brush appBg = Grad(0xE6, 46, 57, 98, 0xE6, 24, 31, 56);
        readonly Brush appEdge = Grad(90, 170, 186, 230, 26, 170, 186, 230);
        Brush accentBrush;
        Effect glowActive, glowHover, glowStrong;
        readonly Brush sepBrush = Glyphs.Solid(Color.FromArgb(64, 255, 255, 255));
        readonly Brush dotEdge = Glyphs.Solid(Color.FromArgb(90, 0, 0, 0));
        readonly Brush inkBrush = Glyphs.Solid(Color.FromRgb(0xF2, 0xF5, 0xFF));
        readonly Brush colonBrush = Glyphs.Solid(Color.FromArgb(150, 0xF2, 0xF5, 0xFF));
        readonly Brush trackBrush = Glyphs.Solid(Color.FromArgb(36, 255, 255, 255));
        readonly Brush goodBrush = Glyphs.Solid(Color.FromRgb(0x5C, 0xE6, 0xA0));
        readonly Brush lowBrush = Glyphs.Solid(Color.FromRgb(0xFF, 0x6B, 0x81));
        readonly Brush badgeInk = Glyphs.Solid(Color.FromRgb(0x0B, 0x10, 0x20));
        readonly Brush badgeEdge = Glyphs.Solid(Color.FromArgb(150, 11, 16, 32));
        /// <summary>Accent-coloured brushes and glows (rebuilt when the accent changes).</summary>
        void MakeBrushes()
        {
            accentBrush = Glyphs.Solid(Glyphs.Accent);
            glowActive = Glow(12, 0.55);
            glowHover = Glow(16, 0.45);
            glowStrong = Glow(18, 0.75);
        }

        static Brush Grad(byte a1, byte r1, byte g1, byte b1, byte a2, byte r2, byte g2, byte b2)
        {
            return Glyphs.Linear(Color.FromArgb(a1, r1, g1, b1), Color.FromArgb(a2, r2, g2, b2), new Point(0, 0), new Point(0, 1));
        }

        static Effect Glow(double blur, double opacity)
        {
            var e = new DropShadowEffect { Color = Glyphs.Accent, BlurRadius = blur, ShadowDepth = 0, Opacity = opacity, RenderingBias = RenderingBias.Performance };
            e.Freeze();
            return e;
        }

        internal static string Plural(long n, string word) { return n + " " + word + (n == 1 ? "" : "s"); }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }

        // ---------- tile factories (cached so visuals survive rebuilds) ----------

        void Face(Tile t, bool app, double h)
        {
            var g = new Grid { Width = S, Height = h, RenderTransform = t.Xf };
            t.Face = new Border { CornerRadius = new CornerRadius(S * 0.3), Background = app ? appBg : glyphBg, BorderBrush = app ? appEdge : glyphEdge, BorderThickness = new Thickness(1) };
            g.Children.Add(t.Face);
            t.Icon = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(t.Icon, BitmapScalingMode.HighQuality);
            g.Children.Add(t.Icon);
            Panel.SetZIndex(g, 10);
            t.Root = g;
            t.Dot = new Border { Width = 3.5, Height = 3.5, CornerRadius = new CornerRadius(1.75), Background = accentBrush, BorderBrush = dotEdge, BorderThickness = new Thickness(0.5), Visibility = Visibility.Hidden, IsHitTestVisible = false };
            Panel.SetZIndex(t.Dot, 5);
        }

        Tile Builtin(string id, string name)
        {
            Tile t;
            if (tileCache.TryGetValue("b:" + id, out t)) return t;
            t = new Tile { Kind = "builtin", Id = id, Name = name, H = S };
            if (id == "explorer" || id == "terminal" || id == "settings") t.Key = "builtin:" + id;
            Face(t, false, S);
            t.Icon.Source = Glyphs.For(id, false);
            t.Icon.Width = t.Icon.Height = Math.Round(S * 0.62);
            tileCache["b:" + id] = t;
            return t;
        }

        Tile App(string key, Pin pin, string name, string iconSource, string launchPath)
        {
            Tile t;
            if (tileCache.TryGetValue("a:" + key, out t))
            {
                t.Pin = pin;
                if (pin != null) { t.Name = pin.Name; t.LaunchPath = pin.LaunchTarget; }
                return t;
            }
            t = new Tile { Kind = "app", Key = key, Pin = pin, Name = name, IconSource = iconSource, LaunchPath = launchPath, H = S };
            Face(t, true, S);
            ImageSource src = ShellInfo.Icon(iconSource, 96);
            if (src != null)
            {
                t.Icon.Source = src;
                t.Icon.Width = t.Icon.Height = Math.Round(S * 0.74);
            }
            else
            {
                var g = (Grid)t.Root;
                g.Children.Remove(t.Icon);
                g.Children.Add(new TextBlock { Text = Initials(name), Foreground = inkBrush, FontWeight = FontWeights.SemiBold, FontSize = Math.Round(S * 0.34), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            tileCache["a:" + key] = t;
            return t;
        }

        /// <summary>A folder stack: the folder's own icon; click shows its newest files (see DockStack).</summary>
        Tile Folder(string dir)
        {
            Tile t;
            if (tileCache.TryGetValue("f:" + dir, out t)) return t;
            string name = System.IO.Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name)) name = dir;   // a drive root
            t = new Tile { Kind = "builtin", Id = "folder", Name = name, LaunchPath = dir, IconSource = dir, H = S };
            Face(t, true, S);
            ImageSource src = ShellInfo.Icon(dir, 96) ?? Glyphs.For("downloads", false);
            t.Icon.Source = src;
            t.Icon.Width = t.Icon.Height = Math.Round(S * 0.74);
            tileCache["f:" + dir] = t;
            return t;
        }

        static string Initials(string name)
        {
            if (string.IsNullOrEmpty(name)) return "?";
            string[] w = name.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (w.Length >= 2) return (w[0].Substring(0, 1) + w[1].Substring(0, 1)).ToUpperInvariant();
            return name.Length >= 2 ? name.Substring(0, 1).ToUpperInvariant() + name.Substring(1, 1).ToLowerInvariant() : name.ToUpperInvariant();
        }

        /// <summary>Thin line across the dock (horizontal line on a vertical dock and the other way round).</summary>
        Tile Sep(int n)
        {
            string key = "s:" + n + (Horizontal ? "h" : "v");
            Tile t;
            if (tileCache.TryGetValue(key, out t)) return t;
            t = new Tile { Kind = "sep", H = 5 };
            t.Root = new Border { Width = Horizontal ? 1 : S, Height = Horizontal ? S : 1, Background = sepBrush, RenderTransform = t.Xf, IsHitTestVisible = false };
            tileCache[key] = t;
            return t;
        }

        /// <summary>Clock chip: hours over minutes on a vertical dock, one line ("21:35") on a horizontal dock.
        /// A thin bar at the bottom shows the battery level.</summary>
        Tile Clock()
        {
            bool hz = Horizontal;
            string key = hz ? "c:h" : "c:v";
            Tile t;
            if (tileCache.TryGetValue(key, out t)) return t;
            double len = Math.Round(S * (hz ? 1.5 : 1.32));
            t = new Tile { Kind = "clock", Id = "clock", Name = "Clock", H = len };
            var g = new Grid { Width = hz ? len : S, Height = hz ? S : len, RenderTransform = t.Xf };
            t.Face = new Border { CornerRadius = new CornerRadius(S * 0.3), Background = glyphBg, BorderBrush = glyphEdge, BorderThickness = new Thickness(1) };
            g.Children.Add(t.Face);
            double fs = Math.Round(S * 0.4), lh = Math.Round(S * 0.43);
            var sp = new StackPanel
            {
                Orientation = hz ? Orientation.Horizontal : Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -3, 0, 0)
            };
            t.Hours = new TextBlock { FontSize = fs, FontWeight = FontWeights.SemiBold, Foreground = inkBrush, HorizontalAlignment = HorizontalAlignment.Center, LineHeight = lh, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            t.Minutes = new TextBlock { FontSize = fs, FontWeight = FontWeights.Medium, Foreground = accentBrush, HorizontalAlignment = HorizontalAlignment.Center, LineHeight = lh, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            sp.Children.Add(t.Hours);
            if (hz) sp.Children.Add(new TextBlock { Text = ":", FontSize = fs, FontWeight = FontWeights.SemiBold, Foreground = colonBrush, Margin = new Thickness(0.5, 0, 0.5, 0), LineHeight = lh, LineStackingStrategy = LineStackingStrategy.BlockLineHeight });
            sp.Children.Add(t.Minutes);
            g.Children.Add(sp);
            t.Track = new Border { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(6, 0, 6, 4), VerticalAlignment = VerticalAlignment.Bottom, Background = trackBrush };
            t.Battery = new Border { Height = 2, Width = 0, CornerRadius = new CornerRadius(1), Margin = new Thickness(6, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left, Background = accentBrush };
            g.Children.Add(t.Track);
            g.Children.Add(t.Battery);
            Panel.SetZIndex(g, 10);
            t.Root = g;
            tileCache[key] = t;
            return t;
        }

        // ---------- syncing with the open windows ----------

        void SyncTiles(List<WinInfo> wins, IntPtr fg)
        {
            var groups = new Dictionary<string, List<WinInfo>>();
            foreach (var w in wins)
            {
                List<WinInfo> l;
                if (!groups.TryGetValue(w.Key, out l)) { l = new List<WinInfo>(); groups[w.Key] = l; }
                l.Add(w);
            }
            var pinned = new HashSet<string>();
            foreach (var p in Config.Pins) pinned.Add(p.Key);
            runningOrder.RemoveAll(k => !groups.ContainsKey(k) || pinned.Contains(k) || HasFixedTile(k));
            foreach (var k in groups.Keys)
                if (!HasFixedTile(k) && !pinned.Contains(k) && !runningOrder.Contains(k)) runningOrder.Add(k);

            var sb = new StringBuilder();
            foreach (var p in Config.Pins) sb.Append(p.Key).Append('|');
            sb.Append('#');
            foreach (var k in runningOrder) sb.Append(k).Append('|');
            if (sb.ToString() != tileSig) { tileSig = sb.ToString(); Rebuild(groups); }

            IntPtr root = fg == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(fg, Native.GA_ROOTOWNER);
            string fgKey = null;
            foreach (var w in wins) if (w.Hwnd == fg || w.Hwnd == root) { fgKey = w.Key; break; }

            Tile[] now = tiles.ToArray();        // following a launch may activate a window, which can re-enter here
            foreach (var t in now)
            {
                if (t.Key == null) continue;
                List<WinInfo> l;
                t.Windows = groups.TryGetValue(t.Key, out l) ? l : new List<WinInfo>();
                t.Active = t.Key == fgKey;
            }
            foreach (var t in now)
                if (t.Launching) FollowLaunch(t, wins, fg, root);
            StartAnim();
        }

        /// <summary>Windows grouped under a built-in item (File Explorer, Terminal, Settings) belong to that item's tile.
        /// When the user turned the item off, the app is still shown while it runs, among the running apps
        /// (before: an open Terminal or Settings window had no place in the dock at all).</summary>
        static bool HasFixedTile(string key)
        {
            switch (key)
            {
                case "builtin:explorer": return true;
                case "builtin:terminal": return Config.ShowTerminal;
                case "builtin:settings": return Config.ShowSettings;
            }
            return false;
        }

        static string BuiltinName(string id)
        {
            switch (id)
            {
                case "explorer": return "File Explorer";
                case "terminal": return "Terminal";
                case "settings": return "Settings";
            }
            return id;
        }

        Dictionary<Tile, double> SnapshotCu()
        {
            var d = new Dictionary<Tile, double>();
            foreach (var t in tiles) d[t] = t.Cu;
            return d;
        }

        /// <summary>After the order changed: every tile glides from where it was drawn instead of jumping.</summary>
        void Glide(Dictionary<Tile, double> old)
        {
            double[] us = Centers();
            for (int i = 0; i < tiles.Count; i++)
            {
                double u;
                if (old.TryGetValue(tiles[i], out u)) tiles[i].Off = u - us[i];
            }
        }

        void Rebuild(Dictionary<string, List<WinInfo>> groups)
        {
            if (dragTile != null) EndDrag(false);   // a drag works on the tile list that is about to be replaced
            var oldU = SnapshotCu();
            bool initial = tiles.Count == 0;

            var list = new List<Tile>();
            list.Add(Builtin("start", "Start"));
            list.Add(Builtin("explorer", "File Explorer"));
            list.Add(Sep(0));
            foreach (var p in Config.Pins) list.Add(App(p.Key, p, p.Name, p.LaunchTarget, p.LaunchTarget));
            foreach (var k in runningOrder)
            {
                if (k.StartsWith("builtin:")) { list.Add(Builtin(k.Substring(8), BuiltinName(k.Substring(8)))); continue; }   // turned off, but running
                Tile known;
                if (tileCache.TryGetValue("a:" + k, out known)) { known.Pin = null; list.Add(known); continue; }   // no file reads for a tile that exists
                var w = groups[k][0];
                string src = w.Aumid != null ? "shell:AppsFolder\\" + w.Aumid : w.ExePath;
                string name = w.Aumid != null ? w.Title : ShellInfo.FriendlyName(w.ExePath, w.Title);
                list.Add(App(k, null, name, src, src));
            }
            bool any = Config.ShowTerminal || Config.ShowSettings || Config.ShowDownloads || Config.ShowRecycle || Config.ShowQuick || Config.ShowClock || TrayWanted || Config.Stacks.Count > 0 || DesktopsWanted || Config.ShowRecord || Recording;
            if (any) list.Add(Sep(1));
            if (Config.ShowTerminal) list.Add(Builtin("terminal", "Terminal"));
            if (Config.ShowSettings) list.Add(Builtin("settings", "Settings"));
            if (DesktopsWanted) list.Add(DesktopsTile()); else deskTile = null;   // two or more virtual desktops
            if (Config.ShowDownloads) list.Add(Builtin("downloads", "Downloads"));
            foreach (var d in Config.Stacks) list.Add(Folder(d));   // folder stacks sit next to Downloads
            recycleTile = Config.ShowRecycle ? Builtin("recycle", "Recycle Bin") : null;
            if (recycleTile != null) list.Add(recycleTile);
            if (Config.ShowRecord || Recording) list.Add(RecordTile()); else recTile = null;   // stays while a recording runs
            // tray icons the user put right in the dock (System tray menu → Customize icons), while their app runs
            var trayPinned = TrayWanted ? PinnedTrayIcons() : new List<TrayIcon>();
            var tsig = new StringBuilder();
            foreach (var ic in trayPinned) { list.Add(TrayIconTile(ic)); tsig.Append(ic.Ident).Append('|'); }
            trayTileSig = tsig.ToString();
            trayTile = TrayWanted ? Builtin("tray", "System tray") : null;   // where the taskbar has its notification area
            if (trayTile != null) list.Add(trayTile);
            else CloseTray();
            if (Config.ShowQuick) list.Add(Builtin("quick", "Quick settings"));   // next to the clock, like the Windows system tray
            else CloseQuick();
            clockTile = Config.ShowClock ? Clock() : null;
            if (clockTile != null) list.Add(clockTile);
            if (pressTile != null && !list.Contains(pressTile)) CancelPress();   // the pressed tile is going away

            foreach (var t in tiles)
                if (!list.Contains(t))
                {
                    content.Children.Remove(t.Root);
                    if (t.Dot != null) content.Children.Remove(t.Dot);
                    if (t.Badge != null) { content.Children.Remove(t.Badge); t.Badge = null; t.BadgeText = null; }
                    if (t.Kind == "app" && t.Pin == null) tileCache.Remove("a:" + t.Key);
                }
            foreach (var t in list)
                if (!tiles.Contains(t))
                {
                    content.Children.Add(t.Root);
                    if (t.Dot != null) content.Children.Add(t.Dot);
                    if (!initial) { t.Appear = 0; t.Mag = 0; t.Root.Opacity = 0; }
                }
            tiles.Clear();
            tiles.AddRange(list);
            hot = -1;
            Number();
            RestLayout();
            if (!initial) Glide(oldU);           // kept tiles glide from their old place instead of jumping
            StartAnim();
        }

        /// <summary>Win+1…9, Win+0 follow the dock order like the taskbar: Start and the clock are not counted,
        /// so File Explorer = 1 and the first pinned app (Edge) = 2.</summary>
        void Number()
        {
            int num = 0;
            foreach (var t in tiles)
            {
                bool counted = !t.IsSep && t.Id != "start" && t.Kind != "clock" && num < 10;
                t.Num = counted ? ++num : -1;
                if (t.Num < 0) { if (t.Badge != null) t.Badge.Visibility = Visibility.Hidden; continue; }
                if (t.Badge == null)
                {
                    t.BadgeText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = badgeInk, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) };
                    t.Badge = new Border { MinWidth = 14, Height = 14, Padding = new Thickness(3, 0, 3, 0), CornerRadius = new CornerRadius(7), Background = accentBrush, BorderBrush = badgeEdge, BorderThickness = new Thickness(1), Child = t.BadgeText, IsHitTestVisible = false, Visibility = Visibility.Hidden };
                    Panel.SetZIndex(t.Badge, 20);
                    content.Children.Add(t.Badge);
                }
                t.BadgeText.Text = (t.Num % 10).ToString();
            }
        }

        void RestLayout()
        {
            double total = PadY * 2;
            foreach (var t in tiles) total += t.H;
            if (tiles.Count > 1) total += Gap * (tiles.Count - 1);
            double u = mainLen / 2 - total / 2;
            restStart = u;
            restEnd = u + total;
            u += PadY;
            foreach (var t in tiles) { t.Rest = u + t.H / 2; u += t.H + Gap; }
            if (!shown && !animating) { capStart = restStart; capEnd = restEnd; }
            UpdateTrayAnchor();
        }

        double SlotLength(Tile t, double grow)
        {
            if (t.IsSep) return t.H;
            double e = 1 - Math.Pow(1 - t.Appear, 3);   // ease-out appear
            return t.H * (1 + grow * t.Mag) * e;
        }

        /// <summary>Current centre of every tile along the dock (without reflow offsets).</summary>
        double[] Centers()
        {
            double grow = reducedMotion ? 0 : Config.Grow, total = PadY * 2;
            foreach (var t in tiles) total += SlotLength(t, grow);
            if (tiles.Count > 1) total += Gap * (tiles.Count - 1);
            double u = mainLen / 2 - total / 2 + PadY;
            var r = new double[tiles.Count];
            for (int i = 0; i < tiles.Count; i++) { double l = SlotLength(tiles[i], grow); r[i] = u + l / 2; u += l + Gap; }
            return r;
        }

        int Nearest(double u)
        {
            int best = -1;
            double bd = double.MaxValue;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (tiles[i].IsSep) continue;
                double d = Math.Abs(tiles[i].Rest - u);
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        int NextTile(int from, int dir)
        {
            int n = tiles.Count;
            if (n == 0) return -1;
            int i = from;
            for (int step = 0; step < n; step++)
            {
                i = ((i + dir) % n + n) % n;
                if (!tiles[i].IsSep) return i;
            }
            return -1;
        }

        int FirstFocus()
        {
            for (int i = 0; i < tiles.Count; i++) if (tiles[i].Active) return i;
            for (int i = 0; i < tiles.Count; i++) if (tiles[i].Kind == "app") return i;
            return NextTile(-1, 1);
        }

        // ---------- animation loop (runs only while something moves) ----------

        void StartAnim()
        {
            if (animating) return;
            animating = true;
            lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
        }

        void OnFrame(object sender, EventArgs e)
        {
            var re = e as RenderingEventArgs;
            TimeSpan now = re != null ? re.RenderingTime : TimeSpan.Zero;
            if (lastFrame != TimeSpan.Zero && now == lastFrame) return;
            double dt = lastFrame == TimeSpan.Zero ? 1.0 / 60 : Math.Max(0.001, Math.Min(0.05, (now - lastFrame).TotalSeconds));
            lastFrame = now;
            bool busy;
            try { busy = Step(dt); }
            catch (Exception ex) { Program.Log(ex); busy = false; }
            if (!busy) { CompositionTarget.Rendering -= OnFrame; animating = false; }
        }

        bool Step(double dt)
        {
            bool busy = false;
            double a = 1 - Math.Pow(0.7, dt * 60);
            POINT p;
            Native.GetCursorPos(out p);
            double pu, pv;
            ToDock(p, out pu, out pv);
            bool inZone = shown && OnMonitor(p) && InZone(pu, pv);

            // a held button: past a few pixels along the dock the press becomes a drag that reorders the apps
            if (pressTile != null && !stage.IsMouseCaptured) CancelPress();   // the button went up somewhere we never heard of
            if (pressTile != null)
            {
                busy = true;
                if (dragTile == null && !pressFixed && shown && Math.Abs(pu - pressU) > Math.Max(6, S * 0.22)) BeginDrag(pu);
                if (dragTile != null)
                {
                    if (!shown || Down(Native.VK_ESCAPE)) EndDrag(false);
                    else DragMove(pu);
                }
            }
            bool dragging = dragTile != null;

            double focusU = double.NaN, prox = 0;
            int newHot = -1;
            if (dragging) newHot = tiles.IndexOf(dragTile);   // the dock lies flat while an app is carried along it
            else if (menuOpen && menuTile >= 0 && menuTile < tiles.Count) { focusU = tiles[menuTile].Rest; prox = 1; newHot = menuTile; }
            else if (!inZone && prevTile != null && OverPreview(p) && tiles.IndexOf(prevTile) >= 0)
            {
                newHot = tiles.IndexOf(prevTile);   // on its window previews: the app stays raised
                focusU = prevTile.Rest; prox = 1; busy = true;
            }
            else if (inZone)
            {
                double far = EdgeX + CapW;
                focusU = pu;
                prox = pv <= far ? 1 : Math.Max(0, 1 - (pv - far) / (S * 0.9));
                newHot = Nearest(pu);
                if (kbMode && newHot >= 0) kbIndex = newHot;   // the pointer takes over keyboard focus
            }
            else if (kbMode && kbIndex >= 0 && kbIndex < tiles.Count) { focusU = tiles[kbIndex].Rest; prox = 1; newHot = kbIndex; }
            if (!shown) { focusU = double.NaN; newHot = -1; }
            if (newHot != hot)
            {
                hot = newHot;
                hotSince = DateTime.UtcNow;
                if (hot != hintTile) hintUntil = DateTime.MinValue;
            }
            if (inZone) busy = true;

            double sigma = S * 0.85, grow = reducedMotion ? 0 : Config.Grow;
            DateTime nowUtc = DateTime.UtcNow;
            foreach (var t in tiles)
            {
                if (Math.Abs(t.Off) > 0.3) { t.Off *= 1 - a; busy = true; } else t.Off = 0;
                if (t.Appear < 1) { t.Appear = Math.Min(1, t.Appear + dt / 0.22); t.Root.Opacity = t.Appear; busy = true; }
                if (t.IsSep) continue;

                double target = 0;
                if (!double.IsNaN(focusU)) { double d = focusU - t.Rest; target = prox * Math.Exp(-d * d / (2 * sigma * sigma)); }
                if (Math.Abs(target - t.Mag) > 0.001) { t.Mag += (target - t.Mag) * a; busy = true; } else t.Mag = target;

                // springy press feedback (scale 0.88 while held, slight overshoot on release)
                double f = 900 * (t.PressTarget - t.Press) - 30 * t.PressV;
                t.PressV += f * dt;
                t.Press += t.PressV * dt;
                if (Math.Abs(t.PressTarget - t.Press) > 0.001 || Math.Abs(t.PressV) > 0.01) busy = true;
                else { t.Press = t.PressTarget; t.PressV = 0; }

                // launch feedback: hop away from the edge until the app shows a window (LaunchTick ends it)
                if (t.Launching && (nowUtc - t.LaunchAt).TotalSeconds > LaunchWait + 3) t.Launching = false;   // safety net
                if (t.Launching && !reducedMotion)
                {
                    double el = (nowUtc - t.LaunchAt).TotalSeconds;
                    t.Hop = S * 0.32 * Math.Abs(Math.Sin(el * Math.PI / 0.62));
                }
                else if (t.Hop > 0.2) { t.Hop *= 1 - a; busy = true; }
                else t.Hop = 0;
                if (t.Launching && shown) busy = true;   // nothing to draw while the dock is tucked away

                // a dragged tile floats a little off the dock
                double lift = t == dragTile ? S * 0.2 : 0;
                if (Math.Abs(lift - t.Lift) > 0.2) { t.Lift += (lift - t.Lift) * a; busy = true; } else t.Lift = lift;
            }

            double total = PadY * 2;
            foreach (var t in tiles) { t.LH = SlotLength(t, grow); total += t.LH; }
            if (tiles.Count > 1) total += Gap * (tiles.Count - 1);
            double u = mainLen / 2 - total / 2;
            capStart = u;
            capEnd = u + total;
            u += PadY;
            for (int i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                if (t == dragTile) { t.Off = 0; t.Cu = dragU; }   // under the pointer; its slot stays open below it
                else t.Cu = u + t.LH / 2 + t.Off;
                u += t.LH + Gap;
                Place(t, i == hot && shown, nowUtc);
            }
            PlaceRect(capsule, capStart, Math.Max(0, capEnd - capStart), EdgeX, CapW);
            UpdateShadow();
            UpdateBackdrop();
            if (DateTime.UtcNow < slideUntil) busy = true;
            if (UpdateTip()) busy = true;
            return busy;
        }

        void Place(Tile t, bool focus, DateTime nowUtc)
        {
            double v0 = EdgeX + 1 + PadX;
            if (t.IsSep)
            {
                Rect line = WinRect(t.Cu - 0.5, 1, v0, S);
                t.Xf.Matrix = new Matrix(1, 0, 0, 1, line.X, line.Y);
                return;
            }
            // magnified tiles grow along the dock and pop out away from the screen edge
            double kM = t.H > 0 ? t.LH / t.H : 1, pr = t.Press, k = kM * pr;
            double v = v0 + 0.35 * S * t.Mag + t.Hop + t.Lift + S * kM * (1 - pr) / 2;
            Rect box = WinRect(t.Cu - t.H * k / 2, t.H * k, v, S * k);
            t.Box = box;
            t.Xf.Matrix = new Matrix(k, 0, 0, k, box.X, box.Y);
            UpdateLook(t, focus);
            if (t.Badge != null)
            {
                bool show = badges && shown && t.Num > 0;
                t.Badge.Visibility = show ? Visibility.Visible : Visibility.Hidden;
                if (show)
                {
                    // on the tile's outer corner (the side away from the screen edge)
                    double bx, by;
                    switch (side)
                    {
                        case Side.Right: bx = box.Left - 5; by = box.Top - 4; break;
                        case Side.Top: bx = box.Right - 9; by = box.Bottom - 10; break;
                        default: bx = box.Right - 9; by = box.Top - 4; break;
                    }
                    Canvas.SetLeft(t.Badge, bx);
                    Canvas.SetTop(t.Badge, by);
                }
            }
            if (t.Dot == null) return;
            bool running = t.Windows.Count > 0;
            t.Dot.Visibility = running || t.Launching ? Visibility.Visible : Visibility.Hidden;
            double dl = t.Active ? 10 : 3.5;     // the dot stretches along the dock for the app in front
            t.Dot.Opacity = t.Launching && !running ? 0.3 + 0.7 * Math.Abs(Math.Sin((nowUtc - t.LaunchAt).TotalSeconds * Math.PI / 0.62)) : 1;
            PlaceRect(t.Dot, t.Cu - dl / 2, dl, EdgeX + 1 + (PadX - 3.5) / 2, 3.5);
        }

        void UpdateLook(Tile t, bool focus)
        {
            if (t.Face == null) return;
            bool ring = t.Active || (kbMode && focus);
            string look = (t.Active ? "a" : "-") + (focus ? "f" : "-") + (ring ? "r" : "-");
            if (look == t.Look) return;
            t.Look = look;
            bool app = t.Kind == "app" || t.Id == "folder" || t.Id == "trayicon";
            t.Face.BorderBrush = ring ? accentBrush : (app ? appEdge : glyphEdge);
            t.Face.BorderThickness = new Thickness(ring ? 1.5 : 1);
            t.Face.Effect = focus ? (t.Active ? glowStrong : glowHover) : (t.Active ? glowActive : null);
        }

        void UpdateShadow()
        {
            double start = capStart, len = Math.Max(0, capEnd - capStart);
            if (Math.Abs(start - lastShadowStart) < 0.25 && Math.Abs(len - lastShadowLen) < 0.25) return;
            lastShadowStart = start;
            lastShadowLen = len;
            if (shStart.Source == null) return;
            // pre-rendered 3-slice shadow: only the middle slice stretches, nothing is re-blurred per frame
            bool hz = Horizontal;
            double capLen = hz ? shStart.Width : shStart.Height;
            double mid = Math.Max(0, len + ShPad * 2 - capLen * 2);
            double a = start - ShPad;
            if (hz)
            {
                Canvas.SetLeft(shStart, a);
                Canvas.SetLeft(shMid, a + capLen);
                shMid.Width = mid;
                Canvas.SetLeft(shEnd, a + capLen + mid);
            }
            else
            {
                Canvas.SetTop(shStart, a);
                Canvas.SetTop(shMid, a + capLen);
                shMid.Height = mid;
                Canvas.SetTop(shEnd, a + capLen + mid);
            }
        }

        // ---------- tooltip & hints ----------

        internal void ShowHint(string title, string sub, int ms, int tile = -1)
        {
            hintTitle = title;
            hintSub = sub;
            hintTile = tile;
            hintUntil = DateTime.UtcNow.AddMilliseconds(ms);
            StartAnim();
        }

        /// <summary>Returns true while waiting for the hover delay (keeps the loop alive).</summary>
        bool UpdateTip()
        {
            DateTime now = DateTime.UtcNow;
            string title = null, sub = null, cap = null;
            Rect anchor = Rect.Empty;
            bool waiting = false, prevWait;
            bool previewing = UpdatePreview(now, out prevWait);   // window previews replace the tooltip
            if (previewing || prevWait) waiting = true;
            if (!previewing && shown && now < hintUntil)
            {
                title = hintTitle; sub = hintSub;
                anchor = hintTile >= 0 && hintTile < tiles.Count ? tiles[hintTile].Box : WinRect(capStart, capEnd - capStart, EdgeX, CapW);
                waiting = true;   // keep animating so the hint expires on time
            }
            else if (!previewing && shown && !menuOpen && pressTile == null && hot >= 0 && hot < tiles.Count && !tiles[hot].IsSep)
            {
                bool warm = tipVisible || (now - tipGone).TotalMilliseconds < 600;
                if (kbMode || warm || (now - hotSince).TotalMilliseconds >= 220)
                {
                    var t = tiles[hot];
                    TipText(t, out title, out sub, out cap);
                    anchor = t.Box;
                }
                else waiting = true;
            }

            if (title == null)
            {
                if (tipVisible)
                {
                    tipVisible = false;
                    tipGone = now;
                    Animate(tip, OpacityProperty, 0, 90, null, null);
                }
                return waiting;
            }
            string key = title + "\n" + sub + "\n" + cap;
            if (key != tipKey)
            {
                tipKey = key;
                tipTitle.Text = title;
                tipCapText.Text = cap ?? "";
                tipCap.Visibility = cap == null ? Visibility.Collapsed : Visibility.Visible;
                tipSub.Text = sub ?? "";
                tipSub.Visibility = string.IsNullOrEmpty(sub) ? Visibility.Collapsed : Visibility.Visible;
                // Lay out now: Measure() alone returns the cached size because only the TextBlocks were
                // invalidated, and the box is placed from its width/height right below.
                tip.UpdateLayout();
                tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                tipW = tip.DesiredSize.Width;
                tipH = tip.DesiredSize.Height;
            }
            if (!tipVisible)
            {
                tipVisible = true;
                Animate(tip, OpacityProperty, 1, 120, null, null);
            }
            // beside the tile on the open side of the screen; the tooltip lives in its own small popup
            // window, so moving it never re-renders the dock
            Thickness m = tip.Margin;
            double boxW = tipW - m.Left - m.Right, boxH = tipH - m.Top - m.Bottom, gap = 12, bx, by;
            switch (side)
            {
                case Side.Right:
                    bx = anchor.Left - gap - boxW;
                    by = Clamp(anchor.Top + anchor.Height / 2 - boxH / 2, 4, mainLen - boxH - 4);
                    break;
                case Side.Top:
                    bx = Clamp(anchor.Left + anchor.Width / 2 - boxW / 2, 4, mainLen - boxW - 4);
                    by = anchor.Bottom + gap;
                    break;
                case Side.Bottom:
                    bx = Clamp(anchor.Left + anchor.Width / 2 - boxW / 2, 4, mainLen - boxW - 4);
                    by = anchor.Top - gap - boxH;
                    break;
                default:
                    bx = anchor.Right + gap;
                    by = Clamp(anchor.Top + anchor.Height / 2 - boxH / 2, 4, mainLen - boxH - 4);
                    break;
            }
            tipPop.HorizontalOffset = Left + bx - m.Left;
            tipPop.VerticalOffset = Top + by - m.Top;
            return waiting;
        }

        void TipText(Tile t, out string title, out string sub, out string cap)
        {
            cap = Config.WinNumberKeys && t.Num > 0 ? "Win+" + (t.Num % 10) : null;
            title = t.Name;
            sub = null;
            int n = t.Windows.Count;
            switch (t.Kind == "app" ? "app" : t.Id)
            {
                case "start": sub = "Right-click for quick actions"; return;
                case "quick": sub = QuickTip(); return;
                case "tray": sub = TrayTip(); return;
                case "trayicon": TrayTileTip(t, out title, out sub); return;
                case "desktops": sub = DesktopsTip(); return;
                case "record": sub = RecordTip(); return;
                case "recycle": sub = recycleItems > 0 ? Plural(recycleItems, "item") : "Empty"; return;
                case "downloads":
                case "folder":
                    {
                        var newest = DownloadsFolder.Newest(StackDir(t), 1, false);
                        sub = newest.Count == 0 ? "Click to see its newest files" : "Newest: " + newest[0].Name + " · " + DownloadsFolder.Ago(newest[0].When);
                        if (t.Id == "folder") cap = (cap == null ? "" : cap + " · ") + "Stack";
                        return;
                    }
                case "clock":
                    title = DateTime.Now.ToString("dddd, MMMM d, yyyy", English);
                    sub = battPct < 0 ? "Click for notifications & calendar"
                        : "Battery " + battPct + "%" + (charging ? " · charging" : battPct <= 20 ? " · low" : "");
                    return;
            }
            if (t.Launching) sub = "Opening…";
            else if (n == 1) sub = t.Windows[0].Title;
            else if (n > 1) sub = n + " windows · click to switch";
        }

        // ---------- clock, battery, recycle bin ----------

        void UpdateStatus(bool full)
        {
            if (Config.ShowDesktops) UpdateDesktops(full);
            else deskCount = 0;
            if (clockTile != null)
            {
                DateTime now = DateTime.Now;
                if (full || now.Minute != lastMinute)
                {
                    lastMinute = now.Minute;
                    clockTile.Hours.Text = now.ToString("HH");
                    clockTile.Minutes.Text = now.ToString("mm");
                }
                SYSTEM_POWER_STATUS ps;
                if (Native.GetSystemPowerStatus(out ps))
                {
                    int pct = (ps.BatteryFlag & 128) != 0 || ps.BatteryLifePercent > 100 ? -1 : ps.BatteryLifePercent;
                    bool ac = ps.ACLineStatus == 1;
                    int sig = pct * 2 + (ac ? 1 : 0);
                    if (sig != lastBattery)
                    {
                        lastBattery = sig;
                        battPct = pct;
                        charging = ac;
                        clockTile.Track.Visibility = clockTile.Battery.Visibility = pct < 0 ? Visibility.Collapsed : Visibility.Visible;
                        clockTile.Battery.Width = Math.Max(1.5, (clockTile.Root.Width - 12) * Math.Max(0, pct) / 100.0);
                        clockTile.Battery.Background = ac ? goodBrush : pct <= 20 ? lowBrush : accentBrush;
                    }
                }
            }
            if (recycleTile != null && (full || (shown && (DateTime.UtcNow - lastRecycle).TotalSeconds > 3)))
            {
                lastRecycle = DateTime.UtcNow;
                var info = new SHQUERYRBINFO();
                info.cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO));
                if (Native.SHQueryRecycleBin(null, ref info) == 0)
                {
                    recycleItems = info.i64NumItems;
                    bool f = recycleItems > 0;
                    if (f != recycleTile.Full) { recycleTile.Full = f; recycleTile.Icon.Source = Glyphs.For("recycle", f); }
                }
            }
        }
    }
}
