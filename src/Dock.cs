using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>Window, screen side, reveal/hide behaviour, taskbar control and keyboard mode.
    /// Layout works in "dock space": u runs along the screen edge, v is the distance from that edge.
    /// WinRect turns dock space into window coordinates for the side the dock sits on.</summary>
    internal partial class DockWindow : Window
    {
        const double EdgeX = 12, HandleIdle = 0.45, ShPad = 44;

        double S, CapW, PanelW;                  // icon size, capsule depth, window depth across the edge (see ApplyMetrics)
        double PadX { get { return Config.Pad; } }
        double PadY { get { return Config.Pad + 3; } }
        double Gap { get { return Config.Gap; } }
        IntPtr hwnd;
        SettingsWindow settings;
        IslandWindow island;                     // media island at the top of the screen (null when it couldn't start)
        readonly DispatcherTimer restyleTimer;   // coalesces slider changes from the settings window
        double dpi = 1, mainLen = 720;           // mainLen = length of the screen edge the dock sits on (DIPs)
        RECT mon;
        Side side;

        readonly Canvas stage = new Canvas();
        readonly Canvas content = new Canvas();
        readonly TranslateTransform slide = new TranslateTransform();
        readonly Border capsule = new Border();
        readonly Canvas shadowHost = new Canvas();
        readonly Image shStart = new Image(), shMid = new Image(), shEnd = new Image();
        readonly Border handle = new Border();
        readonly Popup tipPop = new Popup();
        readonly Border tip = new Border();
        readonly TextBlock tipTitle = new TextBlock(), tipSub = new TextBlock(), tipCapText = new TextBlock();
        readonly Border tipCap = new Border();

        WinKeys winKeys;
        readonly DispatcherTimer holdTimer;      // Win held on its own -> show the number badges
        bool badges, revealedByHold;
        IntPtr focusReturn;                      // where focus goes back after the dock borrowed it
        DateTime strayFocus = DateTime.MinValue; // since when the dock has been the foreground window for no reason

        bool shown, fullscreen, menuOpen, kbMode, reducedMotion;
        int kbIndex = -1, refreshCount;
        double handleTarget = -1;
        IntPtr prevFg;
        DateTime edgeSince = DateTime.MinValue, awaySince = DateTime.MinValue;
        readonly DispatcherTimer edgeTimer, refreshTimer, fgTimer, tbTimer;
        readonly DispatcherTimer launchTimer;    // fast window polling while an app the dock started is still coming up
        uint msgTaskbarCreated, msgSetSide, msgSettings, msgReload, msgQuit, msgPins;
        WinEventProc fgProc;
        IntPtr fgHook;
        Backdrop backdrop;                       // real acrylic blur under the capsule (null when off)
        bool blurOk, sessionNotify;
        DateTime slideUntil = DateTime.MinValue; // keeps the frame loop running while the dock slides, so the blur follows

        const int WM_SETTINGCHANGE = 0x001A, WM_DWMCOMPOSITIONCHANGED = 0x031E, WM_POWERBROADCAST = 0x0218, WM_WTSSESSION_CHANGE = 0x02B1;
        const int PBT_APMRESUMEAUTOMATIC = 0x12, WTS_SESSION_UNLOCK = 0x8;
        [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr h, int flags);
        [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr h);

        bool Horizontal { get { return side == Side.Top || side == Side.Bottom; } }

        /// <summary>Slide offset that tucks the dock behind its screen edge.</summary>
        double HiddenOffset
        {
            get
            {
                double d = EdgeX + CapW + S * 0.6 + 40;
                return side == Side.Left || side == Side.Top ? -d : d;
            }
        }

        DependencyProperty SlideProperty { get { return Horizontal ? TranslateTransform.YProperty : TranslateTransform.XProperty; } }

        /// <summary>The top edge (tabs, title bars) and the right edge (scrollbars) are busy,
        /// so the pointer has to rest there longer before the dock comes out.</summary>
        bool BusyEdge { get { return side == Side.Top || side == Side.Right; } }
        int EdgeDelay { get { return BusyEdge ? Math.Max(Config.RevealDelay, 350) : Config.RevealDelay; } }
        int HandleDelay { get { return BusyEdge ? 300 : 60; } }

        internal static string SideWord(Side s) { return s.ToString().ToLowerInvariant(); }

        public DockWindow()
        {
            ApplyMetrics();
            MakeBrushes();
            side = Config.Position;
            Title = Program.Title;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            FontFamily = new FontFamily("Segoe UI");
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
            reducedMotion = !SystemParameters.ClientAreaAnimation;
            Content = stage;
            BuildChrome();

            edgeTimer = MakeTimer(40, DispatcherPriority.Normal, EdgeTick);
            refreshTimer = MakeTimer(1200, DispatcherPriority.Background, delegate { Refresh(false); });
            fgTimer = MakeTimer(80, DispatcherPriority.Background, delegate { fgTimer.Stop(); Refresh(false); });
            tbTimer = MakeTimer(700, DispatcherPriority.Background, delegate { tbTimer.Stop(); ApplyTaskbar(Native.GetForegroundWindow()); });
            holdTimer = MakeTimer(650, DispatcherPriority.Normal, delegate { holdTimer.Stop(); OnWinHold(); });
            restyleTimer = MakeTimer(30, DispatcherPriority.Normal, delegate { restyleTimer.Stop(); Restyle(); });
            launchTimer = MakeTimer(120, DispatcherPriority.Normal, delegate { LaunchTick(); });

            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
            PreviewKeyDown += OnKey;
            Deactivated += delegate { if (kbMode && !menuOpen) { kbMode = false; kbIndex = -1; StartAnim(); } };
            stage.MouseMove += delegate { if (shown) StartAnim(); };
            stage.MouseLeftButtonDown += OnLeftDown;
            stage.MouseLeftButtonUp += OnLeftUp;
            stage.LostMouseCapture += delegate { CancelPress(); };   // Alt+Tab, a system dialog… while the button is down
            stage.MouseRightButtonUp += OnRightUp;
            stage.MouseUp += OnMiddleUp;
            Closed += delegate { Cleanup(); };
        }

        DispatcherTimer MakeTimer(int ms, DispatcherPriority prio, EventHandler tick)
        {
            var t = new DispatcherTimer(prio, Dispatcher);
            t.Interval = TimeSpan.FromMilliseconds(ms);
            t.Tick += tick;
            return t;
        }

        // ---------- dock space <-> window / screen ----------

        /// <summary>Dock space to window coordinates. u0/len: start and length along the edge,
        /// v0/depth: distance from the edge and size away from it.</summary>
        Rect WinRect(double u0, double len, double v0, double depth)
        {
            switch (side)
            {
                case Side.Right: return new Rect(PanelW - v0 - depth, u0, depth, len);
                case Side.Top: return new Rect(u0, v0, len, depth);
                case Side.Bottom: return new Rect(u0, PanelW - v0 - depth, len, depth);
                default: return new Rect(v0, u0, depth, len);
            }
        }

        void PlaceRect(FrameworkElement e, double u0, double len, double v0, double depth)
        {
            Rect r = WinRect(u0, len, v0, depth);
            Canvas.SetLeft(e, r.X);
            Canvas.SetTop(e, r.Y);
            e.Width = r.Width;
            e.Height = r.Height;
        }

        /// <summary>Screen pixel to dock space (DIPs). v = 0 on the outermost pixel row/column of the edge.</summary>
        void ToDock(POINT p, out double u, out double v)
        {
            switch (side)
            {
                case Side.Right: u = (p.Y - mon.Top) / dpi; v = (mon.Right - 1 - p.X) / dpi; break;
                case Side.Top: u = (p.X - mon.Left) / dpi; v = (p.Y - mon.Top) / dpi; break;
                case Side.Bottom: u = (p.X - mon.Left) / dpi; v = (mon.Bottom - 1 - p.Y) / dpi; break;
                default: u = (p.Y - mon.Top) / dpi; v = (p.X - mon.Left) / dpi; break;
            }
        }

        bool OnMonitor(POINT p) { return p.X >= mon.Left && p.X < mon.Right && p.Y >= mon.Top && p.Y < mon.Bottom; }

        // ---------- chrome ----------

        void BuildChrome()
        {
            stage.Children.Add(content);
            stage.Children.Add(handle);
            content.RenderTransform = slide;
            content.Opacity = 0;
            content.Visibility = Visibility.Hidden;
            content.IsHitTestVisible = false;
            ParkSlide();

            // Drop shadow (outside the capsule only), rendered once in BuildShadow and sliced in 3.
            foreach (var im in new[] { shStart, shMid, shEnd })
            {
                im.Stretch = Stretch.Fill;
                RenderOptions.SetBitmapScalingMode(im, BitmapScalingMode.Linear);
                shadowHost.Children.Add(im);
            }
            shadowHost.IsHitTestVisible = false;
            Panel.SetZIndex(shadowHost, 0);
            content.Children.Add(shadowHost);

            StyleCapsule();
            Panel.SetZIndex(capsule, 1);
            content.Children.Add(capsule);

            tip.CornerRadius = new CornerRadius(8);
            tip.Background = Glyphs.Solid(Color.FromArgb(235, 18, 22, 38));
            tip.BorderBrush = Glyphs.Solid(Color.FromArgb(51, 143, 211, 255));
            tip.BorderThickness = new Thickness(1);
            tip.Padding = new Thickness(10, 5, 11, 6);
            tip.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 6, Direction = 270, Opacity = 0.4, RenderingBias = RenderingBias.Performance };
            tip.IsHitTestVisible = false;
            tip.Opacity = 0;
            TextOptions.SetTextFormattingMode(tip, TextFormattingMode.Display);
            tipTitle.FontSize = 12;
            tipTitle.FontWeight = FontWeights.Medium;
            tipTitle.Foreground = Glyphs.Solid(Color.FromRgb(0xEE, 0xF2, 0xFF));
            tipTitle.MaxWidth = 230;
            tipTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            tipSub.FontSize = 11;
            tipSub.Foreground = Glyphs.Solid(Color.FromRgb(0x9A, 0xA6, 0xC8));
            tipSub.Margin = new Thickness(0, 1, 0, 0);
            tipSub.MaxWidth = 230;
            tipSub.TextTrimming = TextTrimming.CharacterEllipsis;
            // keycap ("Win+2") next to the title: makes the shortcut discoverable
            tipCapText.FontSize = 10.5;
            tipCapText.Foreground = Glyphs.Solid(Color.FromRgb(0xB9, 0xC4, 0xE4));
            tipCap.Child = tipCapText;
            tipCap.CornerRadius = new CornerRadius(4);
            tipCap.Padding = new Thickness(5, 0, 5, 1);
            tipCap.BorderThickness = new Thickness(1);
            tipCap.BorderBrush = Glyphs.Solid(Color.FromArgb(80, 143, 211, 255));
            tipCap.Background = Glyphs.Solid(Color.FromArgb(18, 255, 255, 255));
            tipCap.Margin = new Thickness(10, 1, 0, 0);
            tipCap.VerticalAlignment = VerticalAlignment.Center;
            var head = new DockPanel();
            DockPanel.SetDock(tipCap, System.Windows.Controls.Dock.Right);
            head.Children.Add(tipCap);
            head.Children.Add(tipTitle);
            var sp = new StackPanel();
            sp.Children.Add(head);
            sp.Children.Add(tipSub);
            tip.Child = sp;
            tip.Margin = new Thickness(6, 4, 18, 22);          // room for the tooltip's own shadow
            tipPop.Child = tip;
            tipPop.AllowsTransparency = true;
            tipPop.Placement = PlacementMode.Absolute;
            tipPop.StaysOpen = true;
            tipPop.Focusable = false;
            tipPop.IsHitTestVisible = false;
            tipPop.Opened += delegate { ClickThrough(tip); };

            handle.CornerRadius = new CornerRadius(2);
            handle.Background = Glyphs.Solid(Color.FromArgb(160, 255, 255, 255));
            handle.BorderBrush = Glyphs.Solid(Color.FromArgb(90, 0, 0, 0));
            handle.BorderThickness = new Thickness(0.75);
            handle.Opacity = HandleIdle;
            handle.Cursor = Cursors.Hand;
            handle.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; Reveal(); };
        }

        /// <summary>Sizes that follow the settings: icon size, capsule depth and the window depth (dock + pop-out room;
        /// a small layered window keeps redraws cheap).</summary>
        void ApplyMetrics()
        {
            S = Config.IconSize;
            CapW = S + PadX * 2 + 2;
            PanelW = Math.Ceiling(EdgeX + CapW + S * (0.5 + Config.Grow) + 44);
        }

        /// <summary>Corner radius of the capsule in DIPs. Config.Radius is a share of the half depth: 1 = full capsule.</summary>
        double CapRadius { get { return Math.Max(3, Math.Min(CapW / 2, Config.Radius * CapW / 2)); } }

        void StyleCapsule()
        {
            capsule.CornerRadius = new CornerRadius(CapRadius);
            // "Transparency effects" off in Windows, or High Contrast: an almost solid surface (Reduce Transparency)
            double glass = Backdrop.TransparencyOn && !SystemParameters.HighContrast ? Config.Glass : Math.Max(Config.Glass, 0.95);
            capsule.Background = Glyphs.Solid(Glyphs.Alpha(Config.Tint, glass));
            capsule.BorderBrush = Glyphs.Solid(Color.FromArgb(56, 255, 255, 255));
            capsule.BorderThickness = new Thickness(Config.Outline ? 1 : 0);
        }

        /// <summary>Applies look settings (sizes, colours, built-in items) to the running dock without a restart.</summary>
        internal void Restyle()
        {
            bool keep = shown;
            ApplyTray();
            Glyphs.Accent = Config.Accent;
            Theme.Apply(Config.Accent);
            ApplyMetrics();
            MakeBrushes();
            StyleCapsule();
            SetupBackdrop();
            tileCache.Clear();
            Relayout();
            if (keep) KeepShown();
            if (island != null) island.Recolor();
        }

        /// <summary>Colour-only update (accent and background) without rebuilding the tiles, so it can follow a
        /// colour wheel drag frame by frame. <paramref name="menus"/> also re-themes the context menus (on release).</summary>
        internal void Recolor(bool menus)
        {
            try
            {
                Glyphs.Accent = Config.Accent;
                if (menus) { Theme.Apply(Config.Accent); if (island != null) island.Recolor(); }
                MakeBrushes();
                StyleCapsule();
                if (backdrop != null && blurOk) backdrop.SetTint(Config.Tint);
                var seen = new System.Collections.Generic.HashSet<Tile>(tiles);
                foreach (var t in tileCache.Values) seen.Add(t);
                foreach (var t in seen)
                {
                    if (t.Dot != null) t.Dot.Background = accentBrush;
                    if (t.Badge != null) t.Badge.Background = accentBrush;
                    if (t.Minutes != null) t.Minutes.Foreground = accentBrush;
                    if (deskNum != null && deskNum.Tag == t && deskNum.Parent is Border) ((Border)deskNum.Parent).Background = accentBrush;
                    if (t.Battery != null) t.Battery.Background = charging ? goodBrush : battPct >= 0 && battPct <= 20 ? lowBrush : accentBrush;
                    if (t.Kind == "builtin" && t.Id != "folder" && t.Id != "trayicon" && t.Icon != null) t.Icon.Source = Glyphs.For(t.Id, (t.Id == "recycle" || t.Id == "record") && t.Full);
                    t.Look = null;                // UpdateLook re-applies the accent ring and glow
                }
                StartAnim();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Queues a Restyle (several slider ticks in one frame = one rebuild).</summary>
        internal void RestyleSoon() { restyleTimer.Stop(); restyleTimer.Start(); }

        /// <summary>Shows the dock at once and keeps it out (used while the settings window is open).</summary>
        internal void KeepShown()
        {
            if (fullscreen) return;
            shown = true;
            edgeSince = awaySince = DateTime.MinValue;
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            slide.X = 0; slide.Y = 0;
            content.BeginAnimation(OpacityProperty, null);
            content.Opacity = 1;
            content.Visibility = Visibility.Visible;
            content.IsHitTestVisible = true;
            handleTarget = 0;
            handle.BeginAnimation(OpacityProperty, null);
            handle.Opacity = 0;
            refreshTimer.Interval = TimeSpan.FromMilliseconds(500);
            Refresh(true);
            StartAnim();
            TellIsland();
        }

        internal IslandWindow Island { get { return island; } }

        /// <summary>The island steps aside while the dock is out on the same edge (only when the user put them there).</summary>
        void TellIsland()
        {
            if (island != null) island.SetDockCovers(shown && side == island.Edge);
        }

        /// <summary>Opens the settings window scrolled to a section ("island").</summary>
        internal void OpenSettings(string section)
        {
            OpenSettings();
            if (settings != null) settings.ShowSection(section);
        }

        /// <summary>There is only ever one settings window: opening it again (dock menu, a second Bontot.exe from the
        /// Start menu or a shortcut, --settings) brings the open one forward, restored if it was minimised.</summary>
        internal void OpenSettings()
        {
            try
            {
                if (settings == null)
                {
                    settings = new SettingsWindow(this);
                    settings.Closed += delegate
                    {
                        settings = null;
                        StartAnim();
                        // its dock item goes (not while quitting: a refresh then could hide the taskbar Cleanup just restored)
                        if (!quitting) Dispatcher.BeginInvoke(new Action(delegate { if (!quitting) Refresh(true); }), DispatcherPriority.Background);
                    };
                    settings.Show();
                }
                else
                {
                    if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
                    settings.Show();
                }
                // the same foreground rules as switching to any app from the dock: a plain SetForegroundWindow is often
                // refused (the dock isn't the foreground app), which left the window behind the one in front
                WindowCtl.Activate(new WindowInteropHelper(settings).Handle);
                settings.Activate();
                if (!shown) Reveal();
                Refresh(true);   // its dock item shows right away
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        bool SettingsOpen { get { return settings != null && settings.IsVisible; } }

        /// <summary>After hand edits: re-read settings.ini + pins.txt and apply everything.</summary>
        internal void ReloadConfig()
        {
            Config.Reload();
            if (winKeys != null) winKeys.Enabled = Config.WinNumberKeys;
            if (Config.Position != side) { side = Config.Position; }
            Restyle();
            ApplyTaskbar(IntPtr.Zero);
            if (island != null) island.ApplyConfig();
            if (settings != null) settings.SyncFromConfig();
        }

        internal void ApplyWinKeys()
        {
            if (winKeys != null) winKeys.Enabled = Config.WinNumberKeys;
            tipKey = null;
        }

        /// <summary>After "Show the Windows taskbar" changed: the taskbar, and with it who owns the system tray.</summary>
        internal void ApplyTaskbarNow()
        {
            ApplyTaskbar(IntPtr.Zero);
            if (ApplyTray()) { tileSig = null; Refresh(true); }   // the tray item comes or goes
        }

        /// <summary>Pins changed (settings window or menu): rebuild the tiles.</summary>
        internal void PinsChanged()
        {
            Config.SavePins();
            tileSig = null;
            Refresh(true);
        }

        /// <summary>"Pin to Bontot" in File Explorer (Bontot.exe --pin) wrote pins.txt: show the new pin and point at it.</summary>
        void PinsFromDisk(int index, bool added)
        {
            CancelPress();
            Config.ReloadPins();
            tileSig = null;
            Refresh(true);
            if (settings != null) settings.SyncFromConfig();
            if (fullscreen || index < 0 || index >= Config.Pins.Count) return;
            Pin p = Config.Pins[index];
            int at = -1;
            for (int i = 0; i < tiles.Count; i++) if (tiles[i].Pin == p) { at = i; break; }
            Reveal();
            ShowHint(p.Name, added ? "Pinned to " + Program.Title : "Already in " + Program.Title, 2800, at);
        }

        /// <summary>Puts the dock behind its edge at once (no animation).</summary>
        void ParkSlide()
        {
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            slide.X = Horizontal ? 0 : HiddenOffset;
            slide.Y = Horizontal ? HiddenOffset : 0;
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            var src = HwndSource.FromHwnd(hwnd);
            src.AddHook(WndProc);
            SetupDrop();
            dpi = src.CompositionTarget.TransformToDevice.M11;
            BuildShadow();
            SetupBackdrop();
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex = (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW;
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            msgTaskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
            msgSetSide = Native.RegisterWindowMessage(Program.MsgSetSide);
            msgSettings = Native.RegisterWindowMessage(Program.MsgSettings);
            msgReload = Native.RegisterWindowMessage(Program.MsgReload);
            msgQuit = Native.RegisterWindowMessage(Program.MsgQuit);
            msgPins = Native.RegisterWindowMessage(Program.MsgPins);
            // admin mode: let normal-rights processes (Bontot.exe --position / --reload / --pin, Explorer restarts) reach this window
            Elevation.AllowMessages(hwnd, msgTaskbarCreated, msgSetSide, msgSettings, msgReload, msgQuit, msgPins);
            sessionNotify = WTSRegisterSessionNotification(hwnd, 0);   // unlock -> re-arm the keyboard hook
            if (!Native.RegisterHotKey(hwnd, 1, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x44))
                Program.Log("Hotkey Ctrl+Alt+D is already used by another app");
            if (!Native.RegisterHotKey(hwnd, HkRecord, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x52))
                Program.Log("Hotkey Ctrl+Alt+R is already used by another app");
            fgProc = OnForeground;
            fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            PlaceOnMonitor();
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            Refresh(true);
            tipPop.IsOpen = true;
            winKeys = new WinKeys(Dispatcher, OnWinNumber, OnWinKey, delegate { holdTimer.Stop(); }, OnTrayKey);
            winKeys.Enabled = Config.WinNumberKeys;
            winKeys.Start();
            // system tray: apps register their icons with the dock from now on (see TrayHost)
            try { ApplyTray(); }
            catch (Exception ex) { Program.Log(ex); }
            edgeTimer.Start();
            refreshTimer.Start();
            try
            {
                island = new IslandWindow(this);
                island.Start();
                island.Place(mon);
                island.SetFullscreen(fullscreen);
            }
            catch (Exception ex) { Program.Log(ex); island = null; }
            // Quick settings: radios and brightness load in the background a little after start, off the busy start-up path
            var warm = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(3) };
            warm.Tick += delegate { warm.Stop(); WarmQuick(); };
            warm.Start();
            if (Config.FirstRun)
            {
                Reveal();
                ShowHint(Program.Title + " is on", "Touch the " + SideWord(side) + " edge of the screen to open it · Ctrl+Alt+D", 6000);
            }
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return new IntPtr(Native.MA_NOACTIVATE); }
            if (msg == Native.WM_HOTKEY && w.ToInt64() == 1) { handled = true; ToggleKeyboard(); }
            else if (msg == Native.WM_HOTKEY && w.ToInt64() >= HkRecord && w.ToInt64() < HkPreset + RecPresets.Count)
            {
                handled = true;
                int id = (int)w.ToInt64();
                Dispatcher.BeginInvoke(new Action(delegate { try { RecHotkey(id); } catch (Exception ex) { Program.Log(ex); } }));
            }
            else if (msg == WM_DROPFILES) { handled = true; OnDropFiles(w); }
            else if (msg == Native.WM_DISPLAYCHANGE) Dispatcher.BeginInvoke(new Action(PlaceOnMonitor), DispatcherPriority.Background);
            else if (msg == WM_SETTINGCHANGE || msg == WM_DWMCOMPOSITIONCHANGED)
                Dispatcher.BeginInvoke(new Action(delegate { StyleCapsule(); SetupBackdrop(); StartAnim(); }), DispatcherPriority.Background);
            else if ((msg == WM_POWERBROADCAST && w.ToInt64() == PBT_APMRESUMEAUTOMATIC) || (msg == WM_WTSSESSION_CHANGE && w.ToInt64() == WTS_SESSION_UNLOCK))
            {
                // Windows silently drops a low-level keyboard hook that was slow once (common around sleep and lock)
                Dispatcher.BeginInvoke(new Action(delegate { if (winKeys != null) winKeys.Restart(); }), DispatcherPriority.Background);
            }
            else if (msgSettings != 0 && (uint)msg == msgSettings) { handled = true; Dispatcher.BeginInvoke(new Action(OpenSettings)); }
            else if (msgReload != 0 && (uint)msg == msgReload) { handled = true; Dispatcher.BeginInvoke(new Action(ReloadConfig)); }
            else if (msgQuit != 0 && (uint)msg == msgQuit) { handled = true; Dispatcher.BeginInvoke(new Action(ExitApp)); }
            else if (msgPins != 0 && (uint)msg == msgPins)
            {
                // only two numbers cross the process boundary; the pin itself is read from pins.txt
                handled = true;
                long index = w.ToInt64();
                bool added = l != IntPtr.Zero;
                Dispatcher.BeginInvoke(new Action(delegate { PinsFromDisk(index >= 0 && index < 10000 ? (int)index : -1, added); }));
            }
            else if (msgSetSide != 0 && (uint)msg == msgSetSide)
            {
                // Bontot.exe --position <side> from another process
                handled = true;
                long v = w.ToInt64();
                if (v >= 0 && v <= 3)
                {
                    Side s = (Side)(int)v;
                    Dispatcher.BeginInvoke(new Action(delegate { MoveTo(s); }));
                }
            }
            else if (msgTaskbarCreated != 0 && (uint)msg == msgTaskbarCreated)
            {
                // Explorer restarted: hide its new taskbar once it settles.
                ApplyTaskbar(IntPtr.Zero);
                tbTimer.Stop(); tbTimer.Start();
            }
            return IntPtr.Zero;
        }

        void PlaceOnMonitor()
        {
            var mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            // the screen the dock was led to (follows the pointer), else the main one; a screen that was unplugged falls back
            if (dockMonitor == IntPtr.Zero || !Native.GetMonitorInfo(dockMonitor, ref mi))
            {
                dockMonitor = IntPtr.Zero;
                Native.GetMonitorInfo(Native.MonitorFromPoint(new POINT(), Native.MONITOR_DEFAULTTOPRIMARY), ref mi);
            }
            mon = mi.rcMonitor;
            double l = mon.Left / dpi, t = mon.Top / dpi, w = (mon.Right - mon.Left) / dpi, h = (mon.Bottom - mon.Top) / dpi;
            mainLen = Horizontal ? w : h;
            Width = Horizontal ? w : PanelW;
            Height = Horizontal ? PanelW : h;
            Left = side == Side.Right ? l + w - PanelW : l;
            Top = side == Side.Bottom ? t + h - PanelW : t;
            PlaceRect(handle, mainLen / 2 - 23, 46, 3, 4);
            if (island != null) island.Place(mon);
            RestLayout();
            StartAnim();
        }

        // ---------- moving to another screen edge ----------

        /// <summary>Moves the dock to another screen edge right away and remembers the choice.</summary>
        internal void MoveTo(Side s)
        {
            if (s != Config.Position) { Config.Position = s; Config.SaveSettings(); }
            if (s != side)
            {
                side = s;
                Relayout();
            }
            if (fullscreen) return;
            Reveal();
            ShowHint("Dock moved to the " + SideWord(s) + " edge", "Touch that edge of the screen to open it", 3200);
        }

        /// <summary>The dock jumps behind its new edge; the clock and separators are recreated for the new orientation.</summary>
        void Relayout()
        {
            shown = false;
            kbMode = false;
            kbIndex = -1;
            badges = false;
            revealedByHold = false;
            hintUntil = DateTime.MinValue;
            edgeSince = awaySince = DateTime.MinValue;
            CancelPress();
            content.BeginAnimation(OpacityProperty, null);
            content.Opacity = 0;
            content.Visibility = Visibility.Hidden;
            content.IsHitTestVisible = false;
            ParkSlide();
            if (backdrop != null) backdrop.Hide();
            tip.BeginAnimation(OpacityProperty, null);
            tip.Opacity = 0;
            tipVisible = false;
            tipKey = null;
            foreach (var t in tiles)
            {
                content.Children.Remove(t.Root);
                if (t.Dot != null) content.Children.Remove(t.Dot);
                if (t.Badge != null) { content.Children.Remove(t.Badge); t.Badge = null; t.BadgeText = null; }
                t.Off = 0;
                t.Mag = 0;
                t.Hop = 0;
            }
            tiles.Clear();
            tileSig = null;
            hot = -1;
            lastMinute = -1;
            lastBattery = -99;
            handleTarget = -1;
            refreshTimer.Interval = TimeSpan.FromMilliseconds(1200);
            BuildShadow();
            PlaceOnMonitor();
            Refresh(true);
            TellIsland();
        }

        // ---------- reveal / hide ----------

        static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        void EdgeTick(object sender, EventArgs e)
        {
            POINT p;
            if (!Native.GetCursorPos(out p)) return;
            bool onMon = OnMonitor(p);
            double u, v;
            ToDock(p, out u, out v);
            bool buttons = Down(Native.VK_LBUTTON) || Down(Native.VK_RBUTTON) || Down(Native.VK_MBUTTON);

            if (!shown)
            {
                double mid = mainLen / 2;
                UpdateHandle(onMon && !fullscreen && v < 56 && Math.Abs(u - mid) < 140);
                // a held button: someone selecting text or moving a window along the edge must not get the dock,
                // but someone carrying files to it (left button, no window move) does, after a longer pause
                bool carrying = buttons && Down(Native.VK_LBUTTON) && !Down(Native.VK_RBUTTON) && !InMoveSize();
                if (!onMon && !(buttons && !carrying)) { FollowToScreen(p); return; }   // another screen's dock edge
                otherSince = DateTime.MinValue;
                if (fullscreen || !onMon || (buttons && !carrying)) { edgeSince = DateTime.MinValue; return; }
                // the media island owns the middle of its edge: resting there opens the island, not the dock
                if (island != null && side == island.Edge && island.Claims(p)) { edgeSince = DateTime.MinValue; return; }
                bool onHandle = v <= 10 && Math.Abs(u - mid) <= 34;
                bool atEdge = v <= 1.5 && u >= restStart - 20 && u <= restEnd + 20;
                if (!onHandle && !atEdge) { edgeSince = DateTime.MinValue; return; }
                if (edgeSince == DateTime.MinValue) edgeSince = DateTime.UtcNow;
                int delay = onHandle ? HandleDelay : EdgeDelay;
                if (carrying) delay = Math.Max(delay, 650);
                if ((DateTime.UtcNow - edgeSince).TotalMilliseconds >= delay) Reveal();
                return;
            }

            bool inside = onMon && InZone(u, v);
            if (inside) StartAnim();
            if (inside || menuOpen || kbMode || badges || SettingsOpen || pressTile != null || DateTime.UtcNow < hintUntil || (onMon && OverPreview(p))) { awaySince = DateTime.MinValue; return; }
            if (awaySince == DateTime.MinValue) awaySince = DateTime.UtcNow;
            else if ((DateTime.UtcNow - awaySince).TotalMilliseconds >= 420) Conceal();
        }

        /// <summary>Pointer (dock space) is over the dock: the capsule plus the room popped-out icons use.</summary>
        bool InZone(double u, double v)
        {
            return v <= EdgeX + CapW + S * 0.6 && u >= capStart - 14 && u <= capEnd + 14;
        }

        void UpdateHandle(bool near)
        {
            double target = fullscreen ? 0 : near ? 1 : HandleIdle;
            if (target == handleTarget) return;
            handleTarget = target;
            Animate(handle, OpacityProperty, target, 180, null, null);
        }

        void Reveal()
        {
            if (shown || fullscreen) return;
            shown = true;
            edgeSince = DateTime.MinValue;
            awaySince = DateTime.MinValue;
            Refresh(true);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            content.Visibility = Visibility.Visible;
            content.IsHitTestVisible = true;
            slideUntil = DateTime.UtcNow.AddMilliseconds(reducedMotion ? 40 : 320);
            Animate(slide, SlideProperty, 0, reducedMotion ? 0 : 280, new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut }, null);
            Animate(content, OpacityProperty, 1, reducedMotion ? 0 : 150, null, null);
            handleTarget = 0;
            Animate(handle, OpacityProperty, 0, 120, null, null);
            refreshTimer.Interval = TimeSpan.FromMilliseconds(500);
            StartAnim();
            TellIsland();
        }

        void Conceal()
        {
            if (!shown) return;
            shown = false;
            awaySince = DateTime.MinValue;
            kbMode = false;
            kbIndex = -1;
            hintUntil = DateTime.MinValue;
            badges = false;
            revealedByHold = false;
            ClosePreview();
            content.IsHitTestVisible = false;
            if (backdrop != null) backdrop.Hide();   // a blur can't fade; drop it first, the tint fades on its own
            Animate(slide, SlideProperty, HiddenOffset, reducedMotion ? 0 : 210, new CubicEase { EasingMode = EasingMode.EaseIn },
                delegate { if (!shown) content.Visibility = Visibility.Hidden; });
            Animate(content, OpacityProperty, 0, reducedMotion ? 0 : 200, null, null);
            handleTarget = -1;
            refreshTimer.Interval = TimeSpan.FromMilliseconds(1200);
            StartAnim();
            TellIsland();
        }

        static void Animate(IAnimatable target, DependencyProperty dp, double to, double ms, IEasingFunction ease, EventHandler done)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(Math.Max(1, ms)));
            a.EasingFunction = ease;
            if (done != null) a.Completed += done;
            target.BeginAnimation(dp, a);
        }

        void Refresh(bool full)
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                bool fs = IsFullscreen(fg);
                if (fs != fullscreen) SetFullscreen(fs);
                if (island != null) island.SetForeground(fg);
                ApplyTaskbar(fg);
                if (++refreshCount % 60 == 0) ShellInfo.ClearPathCache();
                if (shown || full) SyncTiles(Tracker.Enumerate(), fg);
                SettleFocus();
                if (shown && backdrop != null) backdrop.Restack(hwnd);   // another topmost window may have slipped in between
                UpdateStatus(full);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>The dock only borrows focus (menus, launches from a shortcut). Once that is over and nothing else
        /// took the foreground, it goes back to the window the user was in.</summary>
        void SettleFocus()
        {
            if (Native.GetForegroundWindow() != hwnd) { focusReturn = IntPtr.Zero; strayFocus = DateTime.MinValue; return; }
            if (kbMode || menuOpen || AnyLaunching()) { strayFocus = DateTime.MinValue; return; }
            IntPtr r = focusReturn;
            focusReturn = IntPtr.Zero;
            if (r != IntPtr.Zero && Native.IsWindowVisible(r)) { Native.SetForegroundWindow(r); return; }
            // The dock is in front with nothing to do there: Windows can hand it the foreground when the window in
            // front closes, and typing would then go nowhere. Seen twice in a row = pass it on to the window on top.
            DateTime now = DateTime.UtcNow;
            if (strayFocus == DateTime.MinValue) { strayFocus = now; return; }
            if ((now - strayFocus).TotalMilliseconds < 400) return;
            strayFocus = DateTime.MinValue;
            foreach (var w in Tracker.Enumerate())
                if (!Native.IsIconic(w.Hwnd)) { Native.SetForegroundWindow(w.Hwnd); break; }
        }

        void ApplyTaskbar(IntPtr fg)
        {
            if (Config.ShowNativeTaskbar) { TaskbarCtl.Show(); return; }
            if (ShellFlyoutOpen(fg)) return;   // Start / Search / Quick Settings need the taskbar while open
            TaskbarCtl.Hide();
            if (tray != null) tray.Recheck();   // a taskbar that was out may have come in front of the dock's tray
        }

        static readonly string[] flyoutHosts = { "startmenuexperiencehost.exe", "searchhost.exe", "searchapp.exe", "shellexperiencehost.exe", "shellhost.exe" };

        static bool ShellFlyoutOpen(IntPtr fg)
        {
            if (fg == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(fg, out pid);
            string path = ShellInfo.ProcessPath(pid);
            return path != null && Array.IndexOf(flyoutHosts, Path.GetFileName(path).ToLowerInvariant()) >= 0;
        }

        bool IsFullscreen(IntPtr fg)
        {
            if (fg == IntPtr.Zero || fg == hwnd) return false;
            // browsers keep their full-screen video window "maximized", so that can't rule it out (see FullScreen)
            return FullScreen.Window(fg, mon) || FullScreen.SystemSays();
        }

        void SetFullscreen(bool fs)
        {
            fullscreen = fs;
            if (island != null) island.SetFullscreen(fs);
            if (fs) { ClosePreview(); Conceal(); if (backdrop != null) backdrop.Hide(); tipPop.IsOpen = false; Visibility = Visibility.Hidden; }
            else { Visibility = Visibility.Visible; tipPop.IsOpen = true; handleTarget = -1; }
        }

        /// <summary>Renders the capsule's soft shadow once and slices it along the dock into
        /// start cap / stretchable middle / end cap. The light comes from above on every side.</summary>
        void BuildShadow()
        {
            bool hz = Horizontal;
            double w = CapW, len = CapW + 100;
            double pillW = hz ? len : w, pillH = hz ? w : len;
            double cw = pillW + ShPad * 2, ch = pillH + ShPad * 2;
            var root = new Canvas { Width = cw, Height = ch };
            var host = new Canvas { Width = cw, Height = ch };
            var pill = new Border
            {
                Width = pillW - 2, Height = pillH - 2, CornerRadius = new CornerRadius(Math.Max(0, CapRadius - 1)), Background = Brushes.Black,
                Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 10, Direction = 270, Opacity = 0.35, Color = Colors.Black }
            };
            Canvas.SetLeft(pill, ShPad + 1);
            Canvas.SetTop(pill, ShPad + 1);
            host.Children.Add(pill);
            host.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, cw, ch)),
                new RectangleGeometry(new Rect(ShPad, ShPad, pillW, pillH), CapRadius, CapRadius));
            root.Children.Add(host);
            root.Measure(new Size(cw, ch));
            root.Arrange(new Rect(0, 0, cw, ch));
            int pw = (int)Math.Ceiling(cw * dpi), ph = (int)Math.Ceiling(ch * dpi);
            var rtb = new RenderTargetBitmap(pw, ph, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            rtb.Render(root);
            rtb.Freeze();
            int capPx = (int)Math.Round((ShPad + w / 2 + 40) * dpi), midPx = 2;
            double capLen = capPx / dpi;
            Rect cap = WinRect(0, 0, EdgeX, CapW);   // where the capsule sits across the edge
            if (hz)
            {
                shStart.Source = Crop(rtb, 0, 0, capPx, ph);
                shMid.Source = Crop(rtb, capPx, 0, midPx, ph);
                shEnd.Source = Crop(rtb, pw - capPx, 0, capPx, ph);
                foreach (var im in new[] { shStart, shMid, shEnd }) { im.Height = ch; Canvas.SetTop(im, 0); }
                shStart.Width = shEnd.Width = capLen;
                Canvas.SetLeft(shadowHost, 0);
                Canvas.SetTop(shadowHost, cap.Y - ShPad);
            }
            else
            {
                shStart.Source = Crop(rtb, 0, 0, pw, capPx);
                shMid.Source = Crop(rtb, 0, capPx, pw, midPx);
                shEnd.Source = Crop(rtb, 0, ph - capPx, pw, capPx);
                foreach (var im in new[] { shStart, shMid, shEnd }) { im.Width = cw; Canvas.SetLeft(im, 0); }
                shStart.Height = shEnd.Height = capLen;
                Canvas.SetTop(shadowHost, 0);
                Canvas.SetLeft(shadowHost, cap.X - ShPad);
            }
            lastShadowStart = -1;
        }

        static BitmapSource Crop(BitmapSource src, int x, int y, int w, int h)
        {
            var c = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
            c.Freeze();
            return c;
        }

        static void ClickThrough(Visual v)
        {
            var hs = PresentationSource.FromVisual(v) as HwndSource;
            if (hs == null) return;
            long ex = Native.GetWindowLongPtr(hs.Handle, Native.GWL_EXSTYLE).ToInt64();
            ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLongPtr(hs.Handle, Native.GWL_EXSTYLE, new IntPtr(ex));
        }

        void OnForeground(IntPtr hook, uint evt, IntPtr h, int idObject, int idChild, uint thread, uint time)
        {
            fgTimer.Stop(); fgTimer.Start();
            tbTimer.Stop(); tbTimer.Start();
        }

        // ---------- keyboard mode (Ctrl+Alt+D) ----------

        void ToggleKeyboard()
        {
            if (kbMode) { ExitKeyboard(true); Conceal(); return; }
            if (fullscreen) return;
            prevFg = Native.GetForegroundWindow();
            Reveal();
            kbMode = true;
            kbIndex = FirstFocus();
            Native.SetForegroundWindow(hwnd);
            Focus();
            StartAnim();
        }

        void ExitKeyboard(bool restoreFocus)
        {
            if (!kbMode) return;
            kbMode = false;
            kbIndex = -1;
            if (restoreFocus && prevFg != IntPtr.Zero && Native.IsWindowVisible(prevFg)) Native.SetForegroundWindow(prevFg);
            prevFg = IntPtr.Zero;
            StartAnim();
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (!kbMode || kbIndex < 0 || kbIndex >= tiles.Count) return;
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            switch (k)
            {
                case Key.Up: case Key.Left: kbIndex = NextTile(kbIndex, -1); break;
                case Key.Down: case Key.Right: case Key.Tab: kbIndex = NextTile(kbIndex, shift && k == Key.Tab ? -1 : 1); break;
                case Key.Home: kbIndex = NextTile(-1, 1); break;
                case Key.End: kbIndex = NextTile(tiles.Count, -1); break;
                case Key.Enter: case Key.Space:
                    {
                        Tile t = tiles[kbIndex];
                        ExitKeyboard(false);
                        Conceal();
                        Primary(t, false);
                        break;
                    }
                case Key.Apps: ShowMenu(tiles[kbIndex]); break;
                case Key.F10: if (shift) ShowMenu(tiles[kbIndex]); else return; break;
                case Key.Escape: ExitKeyboard(true); Conceal(); break;
                default: return;
            }
            e.Handled = true;
            StartAnim();
        }

        // ---------- Win key: hold for number badges ----------

        void OnWinKey(bool pressed)
        {
            holdTimer.Stop();
            if (pressed)
            {
                if (Config.WinNumberKeys && !fullscreen) holdTimer.Start();
                return;
            }
            if (!badges) return;
            badges = false;
            StartAnim();
            if (revealedByHold)
            {
                revealedByHold = false;
                if (!PointerInZone() && DateTime.UtcNow >= hintUntil && !kbMode && !menuOpen) Conceal();
            }
        }

        void OnWinHold()
        {
            if (fullscreen || (!Down(Native.VK_LWIN) && !Down(Native.VK_RWIN))) return;
            badges = true;
            if (!shown) { revealedByHold = true; Reveal(); }
            StartAnim();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

        /// <summary>The front app is moving or sizing a window (title-bar drag, snap).</summary>
        static bool InMoveSize()
        {
            var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            return GetGUIThreadInfo(0, ref gi) && ((gi.flags & 0x2 /* GUI_INMOVESIZE */) != 0 || gi.hwndMoveSize != IntPtr.Zero);
        }

        // ---------- several screens: the dock goes where the pointer asks for it ----------

        IntPtr dockMonitor, otherMonitor;
        DateTime otherSince = DateTime.MinValue;

        /// <summary>The pointer rests on the dock's edge of another screen (an outer edge, not one shared with a
        /// neighbouring screen): after the usual delay the dock moves there and opens, as the macOS Dock does.</summary>
        void FollowToScreen(POINT p)
        {
            edgeSince = DateTime.MinValue;
            IntPtr hm = Native.MonitorFromPoint(p, 0 /* MONITOR_DEFAULTTONULL */);
            if (!Config.FollowScreens || hm == IntPtr.Zero) { otherSince = DateTime.MinValue; return; }
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!Native.GetMonitorInfo(hm, ref mi)) return;
            RECT r = mi.rcMonitor;
            POINT beyond = p;
            bool atEdge;
            switch (side)
            {
                case Side.Right: atEdge = p.X >= r.Right - 2; beyond.X = r.Right + 2; break;
                case Side.Top: atEdge = p.Y <= r.Top + 1; beyond.Y = r.Top - 3; break;
                case Side.Bottom: atEdge = p.Y >= r.Bottom - 2; beyond.Y = r.Bottom + 2; break;
                default: atEdge = p.X <= r.Left + 1; beyond.X = r.Left - 3; break;
            }
            // an edge shared with another screen is a doorway, not a wall: the pointer only passes through it
            if (!atEdge || Native.MonitorFromPoint(beyond, 0) != IntPtr.Zero) { otherSince = DateTime.MinValue; return; }
            if (hm != otherMonitor || otherSince == DateTime.MinValue) { otherMonitor = hm; otherSince = DateTime.UtcNow; return; }
            if ((DateTime.UtcNow - otherSince).TotalMilliseconds < Math.Max(Config.RevealDelay, 250)) return;
            otherSince = DateTime.MinValue;
            MoveToScreen(hm);
        }

        void MoveToScreen(IntPtr hm)
        {
            try
            {
                ClosePreview();
                CloseStack(); CloseQuick(); CloseTray();
                dockMonitor = hm;
                if (fullscreen) SetFullscreen(false);   // full screen was about the other screen; the next check redoes it
                ParkSlide();
                PlaceOnMonitor();
                if (backdrop != null) SetupBackdrop();
                Refresh(true);
                if (!fullscreen) Reveal();
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        bool PointerInZone()
        {
            POINT p;
            if (!Native.GetCursorPos(out p) || !OnMonitor(p)) return false;
            double u, v;
            ToDock(p, out u, out v);
            return InZone(u, v);
        }

        bool AnyLaunching()
        {
            foreach (var t in tiles) if (t.Launching) return true;
            return false;
        }

        /// <summary>A swallowed shortcut gives the dock no right to change the foreground window, so an app
        /// it starts would open behind. Borrow the foreground (input-attach trick) and allow the new app to take it.</summary>
        void TakeForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == hwnd) return;
            focusReturn = fg;
            uint pid;
            uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out pid);
            uint me = Native.GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
            Native.SetForegroundWindow(hwnd);
            if (attached) Native.AttachThreadInput(me, fgThread, false);
            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
        }

        // ---------- acrylic blur behind the capsule ----------

        /// <summary>Creates, retints or removes the blur to match the settings and Windows' transparency and contrast switches.</summary>
        void SetupBackdrop()
        {
            try
            {
                bool want = Config.Blur && Backdrop.TransparencyOn && !SystemParameters.HighContrast && hwnd != IntPtr.Zero;
                if (!want)
                {
                    blurOk = false;
                    if (backdrop != null) backdrop.Hide();
                    return;
                }
                if (backdrop == null) backdrop = new Backdrop();
                blurOk = backdrop.Create() && backdrop.SetTint(Config.Tint);
                if (!blurOk) backdrop.Hide();
            }
            catch (Exception ex) { Program.Log(ex); blurOk = false; }
        }

        /// <summary>Keeps the blur exactly under the capsule (slide included); called every animation frame.
        /// DWM rounds the blur only by its own small radius, so the blur is shortened at the rounded ends.</summary>
        void UpdateBackdrop()
        {
            if (backdrop == null) return;
            if (!blurOk || !shown || fullscreen || content.Opacity < 0.85 || capEnd - capStart < 4) { backdrop.Hide(); return; }
            RECT wr;
            if (!Native.GetWindowRect(hwnd, out wr)) return;
            double inset = Math.Max(0, CapRadius - backdrop.CornerDip);
            Rect r = WinRect(capStart + inset + 1, Math.Max(1, capEnd - capStart - inset * 2 - 2), EdgeX + 1, CapW - 2);
            r.Offset(slide.X, slide.Y);
            int x = wr.Left + (int)Math.Round(r.X * dpi), y = wr.Top + (int)Math.Round(r.Y * dpi);
            int w = (int)Math.Round(r.Width * dpi), h = (int)Math.Round(r.Height * dpi);
            backdrop.Show(x, y, w, h, hwnd);
        }

        void Cleanup()
        {
            quitting = true;
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (island != null) { try { island.Close(); } catch (Exception) { } island = null; }
            try { DisposeQuick(); } catch (Exception ex) { Program.Log(ex); }
            try { FinishRecordingOnExit(); } catch (Exception ex) { Program.Log(ex); }   // a recording in progress is saved
            try { DisposeTray(); } catch (Exception ex) { Program.Log(ex); }
            try { ClosePreview(); } catch (Exception ex) { Program.Log(ex); }   // apps go back to Explorer's tray
            if (sessionNotify) { WTSUnRegisterSessionNotification(hwnd); sessionNotify = false; }
            if (winKeys != null) winKeys.Stop();
            edgeTimer.Stop();
            refreshTimer.Stop();
            launchTimer.Stop();
            if (fgHook != IntPtr.Zero) { Native.UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; }
            if (hwnd != IntPtr.Zero) { Native.UnregisterHotKey(hwnd, 1); Native.UnregisterHotKey(hwnd, HkRecord); RecKeys(false); }
            TaskbarCtl.Show();
        }

        bool quitting;

        internal void ExitApp()
        {
            quitting = true;
            if (settings != null) { try { settings.Close(); } catch (Exception) { } }
            Cleanup();
            Application.Current.Shutdown();
        }
    }
}
