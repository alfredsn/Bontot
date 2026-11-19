using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>The System tray tile: the icons apps put in the taskbar's notification area (VPN, chat, sync, drivers),
    /// in a panel that opens from the dock. The dock hides the taskbar, so without this those apps could not be reached.
    /// <see cref="TrayHost"/> receives the icons; this side shows them and passes clicks on.</summary>
    internal partial class DockWindow
    {
        TrayHost tray;
        Tile trayTile;
        Popup trayPop;
        TrayView trayView;
        DateTime trayClosedAt = DateTime.MinValue;
        int trayDirty;

        /// <summary>With the Windows taskbar shown, its own tray is visible and stays in charge.</summary>
        static bool TrayWanted { get { return Config.ShowTray && !Config.ShowNativeTaskbar; } }

        /// <summary>Starts or stops the tray to match the settings. True when that changed something.</summary>
        bool ApplyTray()
        {
            bool want = TrayWanted && !quitting;
            bool changedNow = false;
            if (want && tray == null)
            {
                tray = TrayHost.Start(OnTrayChanged);
                if (tray.Error != null) Program.Log("System tray unavailable: " + tray.Error);
                changedNow = true;
                UpdateTrayAnchor();
            }
            else if (!want && tray != null)
            {
                DisposeTray();
                changedNow = true;
            }
            if (winKeys != null) winKeys.TrayKey = tray != null;
            return changedNow;
        }

        void DisposeTray()
        {
            CloseTray();
            TrayHost t = tray;
            tray = null;
            if (winKeys != null) winKeys.TrayKey = false;
            if (t != null) { try { t.Dispose(); } catch (Exception ex) { Program.Log(ex); } }
        }

        /// <summary>Tray thread: an icon came, went or changed. Coalesced into one UI update (apps animate their icons).</summary>
        void OnTrayChanged()
        {
            if (Interlocked.Exchange(ref trayDirty, 1) == 1) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                Interlocked.Exchange(ref trayDirty, 0);
                try { if (trayView != null) trayView.Sync(); }
                catch (Exception ex) { Program.Log(ex); }
                try { SyncTrayTiles(); }
                catch (Exception ex) { Program.Log(ex); }
            }), DispatcherPriority.Background);
        }

        /// <summary>Where the tray item sits while the dock is out (physical pixels), plus the icons when the panel is open:
        /// apps that place their own flyout next to their icon ask the tray for this.</summary>
        void UpdateTrayAnchor()
        {
            if (tray == null || trayTile == null || !tiles.Contains(trayTile)) return;
            try
            {
                Rect box = WinRect(trayTile.Rest - S / 2, S, EdgeX + 1 + PadX, S);
                var r = new RECT
                {
                    Left = (int)Math.Round((Left + box.X) * dpi), Top = (int)Math.Round((Top + box.Y) * dpi),
                    Right = (int)Math.Round((Left + box.Right) * dpi), Bottom = (int)Math.Round((Top + box.Bottom) * dpi)
                };
                var cellRects = trayView != null ? trayView.CellRects() : new Dictionary<string, RECT>();
                // icons pinned to the dock: their own tile (an app's flyout opens next to it)
                foreach (var t in tiles)
                {
                    if (t.Id != "trayicon" || t.Kind != "builtin") continue;
                    var ic = tray.Find(t.LaunchPath);
                    if (ic == null || cellRects.ContainsKey(ic.Key)) continue;
                    Rect b = WinRect(t.Rest - S / 2, S, EdgeX + 1 + PadX, S);
                    cellRects[ic.Key] = new RECT
                    {
                        Left = (int)Math.Round((Left + b.X) * dpi), Top = (int)Math.Round((Top + b.Y) * dpi),
                        Right = (int)Math.Round((Left + b.Right) * dpi), Bottom = (int)Math.Round((Top + b.Bottom) * dpi)
                    };
                }
                tray.SetAnchors(r, cellRects);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void ToggleTray(Tile t, bool keyboard)
        {
            if (trayPop != null && trayPop.IsOpen) { trayPop.IsOpen = false; return; }
            // the click that closed the panel (outside it, on this tile) must not open it again
            if (!keyboard && (DateTime.UtcNow - trayClosedAt).TotalMilliseconds < 350) return;
            ShowTray(t, keyboard);
        }

        void KeyboardTray(Tile t)
        {
            if (fullscreen) return;
            IntPtr fg = Native.GetForegroundWindow();
            Reveal();
            TakeForeground();
            focusReturn = IntPtr.Zero;
            prevFg = fg;
            kbMode = true;
            kbIndex = tiles.IndexOf(t);
            Focus();
            ShowTray(t, true);
        }

        /// <summary>Win+B (Windows: "focus the notification area").</summary>
        void OnTrayKey()
        {
            try
            {
                if (trayPop != null && trayPop.IsOpen) { CloseTray(); return; }
                if (trayTile != null && tiles.Contains(trayTile)) KeyboardTray(trayTile);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void CloseTray() { if (trayPop != null) trayPop.IsOpen = false; }

        void ShowTray(Tile t, bool keyboard)
        {
            CloseStack();
            CloseQuick();
            IntPtr before = kbMode ? prevFg : Native.GetForegroundWindow();
            TrayView view;
            try { view = new TrayView(this, tray); }
            catch (Exception ex) { Program.Log(ex); ShowHint("System tray", "Couldn't open: " + ex.Message, 3000, tiles.IndexOf(t)); return; }
            var card = view.Card;

            trayPop = new Popup
            {
                Child = card, AllowsTransparency = true, StaysOpen = false, PlacementTarget = t.Root, Focusable = false,
                PopupAnimation = PopupAnimation.None
            };
            switch (side)
            {
                case Side.Right: trayPop.Placement = PlacementMode.Left; trayPop.HorizontalOffset = 0; trayPop.VerticalOffset = -6; break;
                case Side.Top: trayPop.Placement = PlacementMode.Bottom; trayPop.HorizontalOffset = -6; trayPop.VerticalOffset = 12; break;
                case Side.Bottom: trayPop.Placement = PlacementMode.Top; trayPop.HorizontalOffset = -6; trayPop.VerticalOffset = 2; break;
                default: trayPop.Placement = PlacementMode.Right; trayPop.HorizontalOffset = 10; trayPop.VerticalOffset = -6; break;
            }

            menuActed = false;
            menuTile = tiles.IndexOf(t);
            ClosePreview();
            menuOpen = true;
            trayView = view;
            var pop = trayPop;
            pop.Closed += delegate
            {
                view.Dispose();
                if (trayView == view) trayView = null;
                trayClosedAt = DateTime.UtcNow;
                menuOpen = false;
                menuTile = -1;
                UpdateTrayAnchor();
                // nothing clicked: give focus back to the app the user was in (after a click, the app takes it)
                if (!menuActed && !kbMode && before != IntPtr.Zero && before != hwnd && Native.IsWindowVisible(before))
                    Native.SetForegroundWindow(before);
                StartAnim();
            };
            if (!kbMode) { focusReturn = before; Native.SetForegroundWindow(hwnd); }   // keyboard + click-away work in the panel
            pop.IsOpen = true;

            if (!reducedMotion)
            {
                var sc = new ScaleTransform(0.94, 0.94);
                card.RenderTransform = sc;
                card.RenderTransformOrigin = side == Side.Right ? new Point(1, 0) : side == Side.Bottom ? new Point(0, 1) : new Point(0, 0);
                card.Opacity = 0;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                Animate(sc, ScaleTransform.ScaleXProperty, 1, 170, ease, null);
                Animate(sc, ScaleTransform.ScaleYProperty, 1, 170, ease, null);
                Animate(card, OpacityProperty, 1, 120, null, null);
            }
            view.FocusFirst(keyboard);
            // the icons' screen positions are known once the panel is laid out
            Dispatcher.BeginInvoke(new Action(UpdateTrayAnchor), DispatcherPriority.Loaded);
            StartAnim();
        }

        void TrayMenu(ContextMenu m, Tile t)
        {
            Item(m, "Show tray icons", "Win+B", delegate { ToggleTray(t, kbMode); });
            Item(m, "Refresh icons", null, tray != null && tray.Running ? (Action)delegate
            {
                tray.Resync();
                ShowHint("System tray", "Asked background apps to show their icons again", 2600, tiles.IndexOf(t));
            } : null);
            CustomizeTray(m);
            Item(m, "Notification area settings", null, delegate { ShellOpen("ms-settings:taskbar", null); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowTray = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        /// <summary>"Customize icons": per icon, whether the panel shows it and whether it sits right in the dock.
        /// Hidden and pinned icons are remembered by program (see TrayIcon.Ident), so they stay that way after a restart.</summary>
        void CustomizeTray(ContextMenu m)
        {
            var root = new MenuItem { Header = "Customize icons" };
            var list = tray != null && tray.Running ? tray.Icons() : new List<TrayIcon>();
            var seen = new HashSet<string>();
            foreach (var ic in list)
            {
                string id = ic.Ident;
                if (!seen.Add(id)) continue;
                var app = new MenuItem { Header = Shorten(ic.Name, 40) };
                if (ic.Image != null) app.Icon = new Image { Source = ic.Image, Width = 16, Height = 16 };
                var show = Item(m, app, "Show in the tray panel", null, delegate
                {
                    if (!Config.TrayHidden.Remove(id)) Config.TrayHidden.Add(id);
                    TrayConfigChanged();
                });
                show.IsChecked = !Config.TrayHidden.Contains(id);
                var pin = Item(m, app, "Show in the dock", null, delegate
                {
                    if (!Config.TrayPins.Remove(id)) Config.TrayPins.Add(id);
                    TrayConfigChanged();
                });
                pin.IsChecked = Config.TrayPins.Contains(id);
                root.Items.Add(app);
            }
            if (root.Items.Count == 0) root.IsEnabled = false;
            else
            {
                root.Items.Add(new Separator());
                Item(m, root, "Show all icons in the panel", null, Config.TrayHidden.Count == 0 ? null : (Action)delegate
                {
                    Config.TrayHidden.Clear();
                    TrayConfigChanged();
                });
            }
            m.Items.Add(root);
        }

        void TrayConfigChanged()
        {
            Config.SaveSettings();
            if (trayView != null) trayView.Sync();
            SyncTrayTiles();
        }

        // ---------- tray icons pinned to the dock ----------

        string trayTileSig = "";

        /// <summary>The dock shows a pinned tray icon only while its app has it in the tray.</summary>
        List<TrayIcon> PinnedTrayIcons()
        {
            var l = new List<TrayIcon>();
            if (tray == null || !tray.Running) return l;
            var all = tray.Icons();
            foreach (string id in Config.TrayPins)
                foreach (var ic in all)
                    if (ic.Ident == id) { l.Add(ic); break; }
            return l;
        }

        Tile TrayIconTile(TrayIcon ic)
        {
            Tile t;
            string id = ic.Ident;
            if (!tileCache.TryGetValue("t:" + id, out t))
            {
                t = new Tile { Kind = "builtin", Id = "trayicon", LaunchPath = id, H = S };
                Face(t, true, S);
                t.Icon.Width = t.Icon.Height = Math.Round(S * 0.58);
                tileCache["t:" + id] = t;
            }
            FillTrayTile(t, ic);
            return t;
        }

        void FillTrayTile(Tile t, TrayIcon ic)
        {
            t.Name = ic.Name;
            ImageSource img = ic.Image ?? Glyphs.For("tray", false);
            if (!ReferenceEquals(t.Icon.Source, img)) t.Icon.Source = img;
        }

        /// <summary>After a tray change: rebuild the dock when a pinned icon came or went, else only swap pictures
        /// (a VPN that connects changes its icon) and names.</summary>
        void SyncTrayTiles()
        {
            var list = PinnedTrayIcons();
            var sb = new System.Text.StringBuilder();
            foreach (var ic in list) sb.Append(ic.Ident).Append('|');
            string sig = sb.ToString();
            if (sig != trayTileSig)
            {
                trayTileSig = sig;
                tileSig = null;
                Refresh(true);
                return;
            }
            foreach (var t in tiles)
                if (t.Id == "trayicon" && t.Kind == "builtin")
                    foreach (var ic in list)
                        if (ic.Ident == t.LaunchPath) { FillTrayTile(t, ic); break; }
            tipKey = null;
        }

        /// <summary>Screen point (physical pixels) at the middle of a tile at rest: where the app's menu should open.</summary>
        POINT TileCenter(Tile t)
        {
            Rect b = WinRect(t.Rest - S / 2, S, EdgeX + 1 + PadX, S);
            return new POINT { X = (int)Math.Round((Left + b.X + b.Width / 2) * dpi), Y = (int)Math.Round((Top + b.Y + b.Height / 2) * dpi) };
        }

        /// <summary>A click on a pinned tray icon, as the taskbar sends it (keyboard: NIN_KEYSELECT).</summary>
        void TrayTileClick(Tile t, bool keyboard)
        {
            TrayIcon ic = tray != null ? tray.Find(t.LaunchPath) : null;
            if (ic == null) { ShowHint(t.Name, "This app has left the tray", 2400, tiles.IndexOf(t)); return; }
            POINT p;
            if (keyboard) p = TileCenter(t); else Native.GetCursorPos(out p);
            menuActed = true;
            if (keyboard && ic.Version >= 3) { TrayHost.Send(ic, TrayHost.NIN_KEYSELECT, p.X, p.Y); return; }
            TrayHost.Send(ic, TrayHost.WM_LBUTTONDOWN, p.X, p.Y);
            TrayHost.Send(ic, TrayHost.WM_LBUTTONUP, p.X, p.Y);
            if (ic.Version >= 4) TrayHost.Send(ic, TrayHost.NIN_SELECT, p.X, p.Y);
        }

        /// <summary>Right-click on a pinned tray icon: the app's own menu (Connect, Quit…), not the dock's.</summary>
        void TrayTileMenu(Tile t, bool keyboard)
        {
            TrayIcon ic = tray != null ? tray.Find(t.LaunchPath) : null;
            if (ic == null) return;
            POINT p;
            if (keyboard) p = TileCenter(t); else Native.GetCursorPos(out p);
            menuActed = true;
            if (keyboard && ic.Version >= 3) { TrayHost.Send(ic, TrayHost.WM_CONTEXTMENU, p.X, p.Y); return; }
            TrayHost.Send(ic, TrayHost.WM_RBUTTONDOWN, p.X, p.Y);
            TrayHost.Send(ic, TrayHost.WM_RBUTTONUP, p.X, p.Y);
            if (ic.Version >= 4) TrayHost.Send(ic, TrayHost.WM_CONTEXTMENU, p.X, p.Y);
        }

        /// <summary>Dock tooltip for a pinned tray icon: its name and the rest of the app's tooltip.</summary>
        void TrayTileTip(Tile t, out string title, out string sub)
        {
            TrayIcon ic = tray != null ? tray.Find(t.LaunchPath) : null;
            title = t.Name;
            sub = "Click to open · right-click for its menu";
            if (ic == null) return;
            string tip = (ic.Tip ?? "").Trim();
            int nl = tip.IndexOfAny(new[] { '\r', '\n' });
            if (nl > 0) sub = tip.Substring(nl).Trim().Replace("\r", "").Replace("\n", " · ");   // OpenVPN: "Connected to …"
        }

        /// <summary>Tooltip line: the apps in the tray right now.</summary>
        string TrayTip()
        {
            if (tray == null) return "Apps running in the background";
            if (tray.Error != null) return "Not available: " + tray.Error;
            var list = tray.Icons();
            list.RemoveAll(i => Config.TrayHidden.Contains(i.Ident));
            if (list.Count == 0) return "No background apps right now";
            var names = new List<string>();
            foreach (var ic in list)
            {
                string n = Shorten(ic.Name, 24);
                if (!names.Contains(n)) names.Add(n);
            }
            int shown = Math.Min(3, names.Count);
            string s = string.Join(", ", names.GetRange(0, shown).ToArray());
            return names.Count > shown ? s + " +" + (names.Count - shown) + " more" : s;
        }

        // ==================================================================================================
        /// <summary>One open panel: a grid of the icons kept in step with the tray while open (an animated icon only
        /// swaps its picture; the grid is rebuilt only when icons come or go), plus the hovered icon's tooltip.</summary>
        sealed class TrayView : IDisposable
        {
            const double CellSize = 46;
            const int MaxCols = 6, MinCols = 4;
            const string Hint = "Click an icon to open the app · right-click for its menu";

            sealed class Cell
            {
                public TrayIcon Icon;
                public Border Root;
                public Image Img;
                public TextBlock Letters;
                public bool LeftDown, RightDown, MiddleDown, Double;
            }

            readonly DockWindow dock;
            readonly TrayHost host;
            readonly List<Cell> cells = new List<Cell>();
            readonly WrapPanel wrap;
            readonly Border bodyHost;
            readonly TextBlock count, caption;
            readonly Brush ink, dim, accent, hoverBg;
            readonly DispatcherTimer popupTimer, settleTimer;
            Cell hover, popupCell;
            DateTime lastMove = DateTime.MinValue;
            bool disposed, built, showHidden;
            readonly Button hiddenLink;
            public Border Card { get; private set; }

            public TrayView(DockWindow dock, TrayHost host)
            {
                this.dock = dock;
                this.host = host;
                accent = Glyphs.Solid(Glyphs.Accent);
                ink = Hex(0xFFEEF2FF);
                dim = Hex(0xFF8A96B8);
                hoverBg = Hex(0x1F8FD3FF);

                var head = new DockPanel { Margin = new Thickness(6, 2, 6, 10) };
                count = new TextBlock { Foreground = dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 1) };
                DockPanel.SetDock(count, System.Windows.Controls.Dock.Right);
                head.Children.Add(count);
                head.Children.Add(new TextBlock { Text = "System tray", Foreground = ink, FontSize = 14, FontWeight = FontWeights.SemiBold });

                wrap = new WrapPanel { ItemWidth = CellSize, ItemHeight = CellSize };
                KeyboardNavigation.SetDirectionalNavigation(wrap, KeyboardNavigationMode.Contained);
                KeyboardNavigation.SetTabNavigation(wrap, KeyboardNavigationMode.Cycle);
                bodyHost = new Border();

                caption = new TextBlock
                {
                    Text = Hint, Foreground = dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 48, Margin = new Thickness(6, 8, 6, 0), Width = MinCols * CellSize - 12
                };

                var settingsLink = new Button { Content = "Notification area settings", Focusable = true, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 6, 0, 0) };
                settingsLink.Template = LinkTemplate(accent);
                settingsLink.Click += delegate { dock.menuActed = true; dock.CloseTray(); dock.ShellOpen("ms-settings:taskbar", null); };

                // icons hidden from the panel (tray item menu → Customize icons) can be looked at from here
                hiddenLink = new Button { Focusable = true, Cursor = Cursors.Hand, Margin = new Thickness(2, 6, 0, 0), Visibility = Visibility.Collapsed };
                hiddenLink.Template = LinkTemplate(accent);
                hiddenLink.Click += delegate { showHidden = !showHidden; Sync(); };
                var links = new WrapPanel();
                links.Children.Add(settingsLink);
                links.Children.Add(hiddenLink);

                var panel = new StackPanel();
                panel.Children.Add(head);
                panel.Children.Add(bodyHost);
                panel.Children.Add(caption);
                panel.Children.Add(links);

                var card = new Border
                {
                    Child = panel, Padding = new Thickness(10, 12, 10, 10), CornerRadius = new CornerRadius(14),
                    Background = Hex(0xF5141A2E), BorderBrush = Hex(0x408FD3FF), BorderThickness = new Thickness(1),
                    Margin = new Thickness(4, 2, 14, 16),
                    Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.6, Color = Colors.Black, RenderingBias = RenderingBias.Performance }
                };
                TextOptions.SetTextFormattingMode(card, TextFormattingMode.Display);
                card.Focusable = true;
                card.FocusVisualStyle = null;
                card.PreviewKeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key == Key.Escape) { e.Handled = true; dock.CloseTray(); return; }
                    // first arrow press from the card itself (opened with the mouse) lands on the first icon
                    if (card.IsKeyboardFocused && cells.Count > 0 && (e.Key == Key.Down || e.Key == Key.Right || e.Key == Key.Up || e.Key == Key.Left || e.Key == Key.Tab))
                    { e.Handled = true; cells[0].Root.Focus(); }
                };
                Card = card;

                popupTimer = new DispatcherTimer(DispatcherPriority.Normal, dock.Dispatcher) { Interval = TimeSpan.FromMilliseconds(450) };
                popupTimer.Tick += delegate { popupTimer.Stop(); OpenAppPopup(); };
                // after a left click: once the app has taken over (its window or menu is in front), the panel goes
                settleTimer = new DispatcherTimer(DispatcherPriority.Background, dock.Dispatcher) { Interval = TimeSpan.FromMilliseconds(Native.GetDoubleClickTime() + 250) };
                settleTimer.Tick += delegate { settleTimer.Stop(); if (!disposed && !OursInFront()) dock.CloseTray(); };

                Sync();
            }

            public void FocusFirst(bool keyboard)
            {
                if (keyboard && cells.Count > 0) cells[0].Root.Focus();
                else Card.Focus();
            }

            /// <summary>Brings the grid in line with the tray: pictures and tooltips in place, cells only when icons came or went.</summary>
            public void Sync()
            {
                if (disposed) return;
                List<TrayIcon> all = host != null && host.Running ? host.Icons() : new List<TrayIcon>();
                var list = new List<TrayIcon>();
                int hiddenN = 0;
                foreach (var ic in all)
                {
                    if (Config.TrayHidden.Contains(ic.Ident)) { hiddenN++; if (!showHidden) continue; }
                    list.Add(ic);
                }
                if (hiddenN == 0) showHidden = false;
                hiddenLink.Visibility = hiddenN > 0 ? Visibility.Visible : Visibility.Collapsed;
                hiddenLink.Content = showHidden ? "Hide them again" : "Show " + hiddenN + " hidden";
                bool same = built && list.Count == cells.Count;
                for (int i = 0; same && i < list.Count; i++) same = list[i].Key == cells[i].Icon.Key;
                if (same)
                {
                    for (int i = 0; i < list.Count; i++) if (!ReferenceEquals(cells[i].Icon, list[i])) Fill(cells[i], list[i]);
                }
                else Rebuild(list);
                count.Text = list.Count == 0 ? "" : DockWindow.Plural(list.Count, "app");
                foreach (var c in cells) c.Root.Opacity = Config.TrayHidden.Contains(c.Icon.Ident) ? 0.5 : 1;   // the hidden ones, while shown
                if (hover != null) caption.Text = TipOf(hover.Icon);
            }

            void Rebuild(List<TrayIcon> list)
            {
                built = true;
                string focusKey = null;
                foreach (var c in cells) if (c.Root.IsKeyboardFocused) focusKey = c.Icon.Key;
                if (hover != null && !list.Exists(i => i.Key == hover.Icon.Key)) { hover = null; caption.Text = Hint; }
                if (popupCell != null && !list.Exists(i => i.Key == popupCell.Icon.Key)) popupCell = null;   // the app is gone

                var old = new Dictionary<string, Cell>();
                foreach (var c in cells) old[c.Icon.Key] = c;
                cells.Clear();
                wrap.Children.Clear();
                foreach (var ic in list)
                {
                    Cell c;
                    if (old.TryGetValue(ic.Key, out c)) { if (!ReferenceEquals(c.Icon, ic)) Fill(c, ic); }
                    else c = NewCell(ic);
                    cells.Add(c);
                    wrap.Children.Add(c.Root);
                }
                int cols = Math.Max(MinCols, Math.Min(MaxCols, list.Count));
                wrap.Width = cols * CellSize;
                caption.Width = cols * CellSize - 12;

                if (host == null || host.Error != null)
                    bodyHost.Child = Empty("The system tray isn't available", host == null ? "Turn on System tray in Bontot settings." : host.Error + " (details in error.log)");
                else if (list.Count == 0)
                    bodyHost.Child = Empty("No background apps", "Apps that keep running in the background, like a VPN, chat or cloud sync, show their icon here.");
                else bodyHost.Child = wrap;
                caption.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

                if (focusKey != null) foreach (var c in cells) if (c.Icon.Key == focusKey) { c.Root.Focus(); break; }
                dock.Dispatcher.BeginInvoke(new Action(dock.UpdateTrayAnchor), DispatcherPriority.Loaded);
            }

            FrameworkElement Empty(string title, string sub)
            {
                var sp = new StackPanel { Width = MinCols * CellSize + 60, Margin = new Thickness(0, 10, 0, 10) };
                sp.Children.Add(new Image { Source = Glyphs.For("tray", false), Width = 40, Height = 40, Opacity = 0.55, Margin = new Thickness(0, 0, 0, 10) });
                sp.Children.Add(new TextBlock { Text = title, Foreground = ink, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
                sp.Children.Add(new TextBlock { Text = sub, Foreground = dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(12, 3, 12, 0) });
                return sp;
            }

            static string TipOf(TrayIcon ic)
            {
                string t = (ic.Tip ?? "").Trim();
                return t.Length > 0 ? t : ic.Name;
            }

            Cell NewCell(TrayIcon ic)
            {
                var c = new Cell();
                c.Img = new Image { Width = 24, Height = 24, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(c.Img, BitmapScalingMode.HighQuality);
                c.Letters = new TextBlock { Foreground = ink, FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var g = new Grid();
                g.Children.Add(c.Img);
                g.Children.Add(c.Letters);
                c.Root = new Border
                {
                    Child = g, Width = CellSize - 4, Height = CellSize - 4, CornerRadius = new CornerRadius(10),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent,
                    Focusable = true, FocusVisualStyle = null, Cursor = Cursors.Hand
                };
                Fill(c, ic);

                var root = c.Root;
                root.MouseEnter += delegate
                {
                    root.Background = hoverBg;
                    hover = c;
                    caption.Text = TipOf(c.Icon);
                    Notify(c, TrayHost.WM_MOUSEMOVE, false, false);
                    // version 4 icons without a standard tooltip draw their own hover popup when asked
                    popupTimer.Stop();
                    if (c.Icon.Version >= 4 && !c.Icon.ShowTip) popupTimer.Start();
                };
                root.MouseLeave += delegate
                {
                    root.Background = Brushes.Transparent;
                    if (hover == c) { hover = null; caption.Text = Hint; }
                    popupTimer.Stop();
                    ClosePopup();
                    c.LeftDown = c.RightDown = c.MiddleDown = false;
                };
                root.MouseMove += delegate
                {
                    DateTime now = DateTime.UtcNow;
                    if ((now - lastMove).TotalMilliseconds < 120) return;
                    lastMove = now;
                    Notify(c, TrayHost.WM_MOUSEMOVE, false, false);
                };
                root.MouseDown += delegate(object o, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    popupTimer.Stop();
                    ClosePopup();
                    if (e.ChangedButton == MouseButton.Left)
                    {
                        c.Double = e.ClickCount >= 2;
                        c.LeftDown = true;
                        Notify(c, c.Double ? TrayHost.WM_LBUTTONDBLCLK : TrayHost.WM_LBUTTONDOWN, true, false);
                    }
                    else if (e.ChangedButton == MouseButton.Right) { c.RightDown = true; Notify(c, TrayHost.WM_RBUTTONDOWN, true, false); }
                    else if (e.ChangedButton == MouseButton.Middle) { c.MiddleDown = true; Notify(c, TrayHost.WM_MBUTTONDOWN, true, false); }
                };
                root.MouseUp += delegate(object o, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (e.ChangedButton == MouseButton.Left && c.LeftDown)
                    {
                        c.LeftDown = false;
                        Notify(c, TrayHost.WM_LBUTTONUP, true, false);
                        if (c.Icon.Version >= 4 && !c.Double) Notify(c, TrayHost.NIN_SELECT, true, false);
                        // stays open for a double-click (many apps open their window on that); goes once the app takes over
                        settleTimer.Stop();
                        settleTimer.Start();
                    }
                    else if (e.ChangedButton == MouseButton.Right && c.RightDown)
                    {
                        c.RightDown = false;
                        Notify(c, TrayHost.WM_RBUTTONUP, true, false);
                        if (c.Icon.Version >= 4) Notify(c, TrayHost.WM_CONTEXTMENU, true, false);
                        dock.CloseTray();   // the app's menu opens at the pointer; the panel must not cover it
                    }
                    else if (e.ChangedButton == MouseButton.Middle && c.MiddleDown)
                    {
                        c.MiddleDown = false;
                        Notify(c, TrayHost.WM_MBUTTONUP, true, false);
                    }
                };
                root.GotKeyboardFocus += delegate { root.BorderBrush = accent; caption.Text = TipOf(c.Icon); };
                root.LostKeyboardFocus += delegate { root.BorderBrush = Brushes.Transparent; if (hover == null) caption.Text = Hint; };
                root.KeyDown += delegate(object o, KeyEventArgs e)
                {
                    Key k = e.Key == Key.System ? e.SystemKey : e.Key;
                    bool menu = k == Key.Apps || (k == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                    if (k != Key.Enter && k != Key.Space && !menu) return;
                    e.Handled = true;
                    KeyAction(c, menu);
                };
                return c;
            }

            void Fill(Cell c, TrayIcon ic)
            {
                c.Icon = ic;
                c.Img.Source = ic.Image;
                c.Letters.Text = ic.Image == null ? Letters(ic.Name) : "";
                c.Root.ToolTip = null;   // the caption under the grid shows the tooltip (never covers the app's own popup)
                AutomationProperties.SetName(c.Root, TipOf(ic));
                if (hover == c) caption.Text = TipOf(ic);
            }

            static string Letters(string name)
            {
                if (string.IsNullOrEmpty(name)) return "?";
                return name.Substring(0, 1).ToUpperInvariant();
            }

            /// <summary>Keyboard, like the taskbar: Enter/Space selects (NIN_KEYSELECT, older icons get a click),
            /// the menu key or Shift+F10 opens the app's menu.</summary>
            void KeyAction(Cell c, bool menu)
            {
                if (menu)
                {
                    if (c.Icon.Version >= 3) Notify(c, TrayHost.WM_CONTEXTMENU, true, true);
                    else { Notify(c, TrayHost.WM_RBUTTONDOWN, true, true); Notify(c, TrayHost.WM_RBUTTONUP, true, true); }
                    dock.CloseTray();
                    return;
                }
                if (c.Icon.Version >= 3) Notify(c, TrayHost.NIN_KEYSELECT, true, true);
                else { Notify(c, TrayHost.WM_LBUTTONDOWN, true, true); Notify(c, TrayHost.WM_LBUTTONUP, true, true); }
                settleTimer.Stop();
                settleTimer.Start();
            }

            /// <summary>Sends one event to the app with the point it should anchor to (a menu opens there): the pointer,
            /// or the icon's centre when it came from the keyboard. <paramref name="acted"/>: the user did something, so
            /// closing the panel must not pull focus back.</summary>
            void Notify(Cell c, uint evt, bool acted, bool keyboard)
            {
                if (disposed) return;
                if (acted) dock.menuActed = true;
                POINT p;
                if (!keyboard || !Center(c, out p)) Native.GetCursorPos(out p);
                try
                {
                    if (!TrayHost.Send(c.Icon, evt, p.X, p.Y) && acted && !Native.IsWindow(c.Icon.Owner))
                        caption.Text = c.Icon.Name + " has closed";
                }
                catch (Exception ex) { Program.Log(ex); }
            }

            static bool Center(Cell c, out POINT p)
            {
                p = new POINT();
                try
                {
                    if (PresentationSource.FromVisual(c.Root) == null) return false;
                    Point s = c.Root.PointToScreen(new Point(c.Root.ActualWidth / 2, c.Root.ActualHeight / 2));
                    p.X = (int)Math.Round(s.X); p.Y = (int)Math.Round(s.Y);
                    return true;
                }
                catch (Exception) { return false; }
            }

            void OpenAppPopup()
            {
                if (disposed || hover == null || !hover.Root.IsMouseOver) return;
                popupCell = hover;
                Notify(hover, TrayHost.NIN_POPUPOPEN, false, false);
            }

            void ClosePopup()
            {
                if (popupCell == null) return;
                Cell c = popupCell;
                popupCell = null;
                Notify(c, TrayHost.NIN_POPUPCLOSE, false, false);
            }

            /// <summary>Is the dock (or this panel) still the window in front?</summary>
            static bool OursInFront()
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                uint pid;
                Native.GetWindowThreadProcessId(fg, out pid);
                return pid == (uint)Process.GetCurrentProcess().Id;
            }

            /// <summary>Screen rectangles (physical pixels) of the icons on show.</summary>
            public Dictionary<string, RECT> CellRects()
            {
                var d = new Dictionary<string, RECT>();
                if (disposed) return d;
                foreach (var c in cells)
                {
                    try
                    {
                        if (PresentationSource.FromVisual(c.Root) == null || c.Root.ActualWidth <= 0) continue;
                        Point a = c.Root.PointToScreen(new Point(0, 0)), b = c.Root.PointToScreen(new Point(c.Root.ActualWidth, c.Root.ActualHeight));
                        d[c.Icon.Key] = new RECT { Left = (int)Math.Round(a.X), Top = (int)Math.Round(a.Y), Right = (int)Math.Round(b.X), Bottom = (int)Math.Round(b.Y) };
                    }
                    catch (Exception) { }
                }
                return d;
            }

            public void Dispose()
            {
                if (disposed) return;
                popupTimer.Stop();
                settleTimer.Stop();
                ClosePopup();
                disposed = true;
            }
        }
    }
}
