using System;
using System.Collections.Generic;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>
    /// Media island: a black pill at the centre of a screen edge showing what is playing in any app.
    ///   compact  — cover, title and level bars; it stays out of the way and never acts on a single click
    ///   expanded — cover, title, artist, app, a seek bar and previous / play-pause / next
    /// Where: the top, or the bottom when the dock has the top edge (or as chosen in settings).
    /// When (Config.IslandShow): Smart steps aside while the playing app is in front, Always stays, On demand
    /// only comes out from its edge (and for new tracks). Every mode hides for full-screen apps.
    /// It opens when the pointer moves onto it and rests (or on a click), and on its own for a few seconds when a
    /// new track starts. It is click-through except while the pointer is over the pill itself, so title bars and
    /// tabs under its shadow keep working, and something dragged across it (a tab, a window) passes through.
    /// </summary>
    internal sealed class IslandWindow : Window
    {
        const double WinW = 440, WinH = 206, TopGap = 6, CompactH = 32, FullW = 384, MinCompactW = 112;
        const int HoverOpenMs = 220, LeaveCloseMs = 380, PeekMs = 3600, ShowSettleMs = 450, HideSettleMs = 800, PausedHideMs = 30000;
        const int FrontHideMs = 250, BackShowMs = 350, SummonMs = 200, SummonLeaveMs = 700;

        readonly DockWindow dock;
        MediaSource media;
        MediaInfo info = new MediaInfo();       // the real session
        MediaInfo demo;                         // preview from the settings window
        DateTime demoUntil;
        IntPtr hwnd;
        double dpi = 1;
        RECT mon;
        bool haveMon;

        bool fullscreen, dockCovers;
        bool shownNow, expanded, peeking, menuOpen, scrubbing, heldOutside, clickThrough;
        bool peekPending;
        DateTime wantSince = DateTime.MinValue, insideSince = DateTime.MinValue, outsideSince = DateTime.MinValue;
        DateTime peekUntil = DateTime.MinValue, pausedSince = DateTime.MinValue;
        DateTime peekStarted = DateTime.MinValue, movedAt = DateTime.MinValue, peekPendingUntil = DateTime.MinValue;
        DateTime edgeSince = DateTime.MinValue, summonLeftAt = DateTime.MinValue;
        bool sourceFront;                       // the app that plays is the window in front (Smart mode steps aside)
        bool summoned, openOnAppear;            // On demand: brought out by the pointer at the edge
        RECT area;                              // monitor, or its work area when the Windows taskbar shows
        POINT lastCursor;
        string snoozed, lastPeek, lastShownKey, statusText;
        int artVersion = -1;
        bool? optimisticPlaying;
        DateTime optimisticUntil = DateTime.MinValue;
        TimeSpan scrubTo;
        double compactW = MinCompactW, targetW, targetH;
        Color tone;

        public bool Available { get; private set; }
        public event Action StatusChanged;

        // ---- visuals ----
        readonly Grid body = new Grid();                       // shadow + pill; scaled when the island appears
        readonly ScaleTransform bodyScale = new ScaleTransform(1, 1);
        readonly Border shadow = new Border(), pill = new Border();
        readonly Grid face = new Grid();
        readonly RectangleGeometry faceClip = new RectangleGeometry();
        // compact
        readonly StackPanel compact = new StackPanel();
        readonly Border artSmall = new Border();
        readonly TextBlock titleSmall = new TextBlock();
        readonly Bars barsSmall = new Bars(13), barsBig = new Bars(15);
        // expanded
        readonly Grid full = new Grid();
        readonly ScaleTransform fullScale = new ScaleTransform(1, 1);
        readonly Grid head = new Grid();
        readonly Border artBig = new Border();
        readonly TextBlock titleBig = new TextBlock(), artistBig = new TextBlock(), appName = new TextBlock();
        readonly Image appIcon = new Image();
        readonly StackPanel appRow = new StackPanel();
        readonly Grid progress = new Grid(), seek = new Grid();
        readonly Border track = new Border(), fill = new Border();
        readonly Ellipse knob = new Ellipse();
        readonly TextBlock elapsed = new TextBlock(), remaining = new TextBlock();
        readonly Btn prev, play, next;

        readonly DispatcherTimer poll, tick, settle;

        static readonly Brush Ink = Glyphs.Solid(Color.FromRgb(0xF5, 0xF7, 0xFB));
        static readonly Brush Dim = Glyphs.Solid(Color.FromRgb(0xA9, 0xB0, 0xBE));
        static readonly Brush Faint = Glyphs.Solid(Color.FromRgb(0x7A, 0x82, 0x92));
        static readonly Geometry PlayGlyph = Geometry.Parse("M7.5,4.9 C7.5,4.1 8.4,3.6 9.1,4.1 L19.2,10.9 C19.8,11.3 19.8,12.7 19.2,13.1 L9.1,19.9 C8.4,20.4 7.5,19.9 7.5,19.1 Z");
        static readonly Geometry PauseGlyph = Geometry.Parse("M6.5,5.4 C6.5,4.6 7.1,4 7.9,4 H9.1 C9.9,4 10.5,4.6 10.5,5.4 V18.6 C10.5,19.4 9.9,20 9.1,20 H7.9 C7.1,20 6.5,19.4 6.5,18.6 Z M13.5,5.4 C13.5,4.6 14.1,4 14.9,4 H16.1 C16.9,4 17.5,4.6 17.5,5.4 V18.6 C17.5,19.4 16.9,20 16.1,20 H14.9 C14.1,20 13.5,19.4 13.5,18.6 Z");
        static readonly Geometry NextGlyph = Geometry.Parse("M2.5,7.1 C2.5,6.3 3.4,5.8 4.1,6.3 L11,11.2 C11.6,11.6 11.6,12.4 11,12.8 L4.1,17.7 C3.4,18.2 2.5,17.7 2.5,16.9 Z M12,7.1 C12,6.3 12.9,5.8 13.6,6.3 L20.5,11.2 C21.1,11.6 21.1,12.4 20.5,12.8 L13.6,17.7 C12.9,18.2 12,17.7 12,16.9 Z");
        static readonly Geometry PrevGlyph = Geometry.Parse("M21.5,7.1 C21.5,6.3 20.6,5.8 19.9,6.3 L13,11.2 C12.4,11.6 12.4,12.4 13,12.8 L19.9,17.7 C20.6,18.2 21.5,17.7 21.5,16.9 Z M12,7.1 C12,6.3 11.1,5.8 10.4,6.3 L3.5,11.2 C2.9,11.6 2.9,12.4 3.5,12.8 L10.4,17.7 C11.1,18.2 12,17.7 12,16.9 Z");

        static bool ReducedMotion { get { return !SystemParameters.ClientAreaAnimation; } }
        MediaInfo Shown { get { return demo ?? info; } }

        public IslandWindow(DockWindow dock)
        {
            this.dock = dock;
            Title = Program.Title + " media";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            Width = WinW;
            Height = WinH;
            FontFamily = new FontFamily("Segoe UI");
            UseLayoutRounding = true;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

            prev = new Btn(38, 19, "Previous", delegate { Command(0); });
            play = new Btn(44, 25, "Play", delegate { Command(1); });
            next = new Btn(38, 19, "Next", delegate { Command(2); });
            prev.Glyph = PrevGlyph;
            next.Glyph = NextGlyph;
            play.Glyph = PlayGlyph;
            Build();

            poll = Timer(40, DispatcherPriority.Normal, Poll);
            tick = Timer(250, DispatcherPriority.Background, delegate { if (!scrubbing) ShowPosition(Shown.Now()); });
            settle = Timer(100, DispatcherPriority.Normal, delegate { Evaluate(); });

            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                var src = HwndSource.FromHwnd(hwnd);
                src.AddHook(WndProc);
                dpi = src.CompositionTarget.TransformToDevice.M11;
                long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
                ex = (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~Native.WS_EX_APPWINDOW;
                Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
                clickThrough = true;
            };
            Closed += delegate
            {
                poll.Stop(); tick.Stop(); settle.Stop();
                if (media != null) { media.Dispose(); media = null; }
            };
        }

        DispatcherTimer Timer(int ms, DispatcherPriority prio, EventHandler tickFn)
        {
            var t = new DispatcherTimer(prio, Dispatcher) { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += tickFn;
            return t;
        }

        static IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return new IntPtr(Native.MA_NOACTIVATE); }
            return IntPtr.Zero;
        }

        // ---------- starting ----------

        /// <summary>Connects to Windows' media sessions. False (and the island stays off) on Windows older than 10 1809.</summary>
        public bool Start()
        {
            new WindowInteropHelper(this).EnsureHandle();
            try { StartMedia(); Available = true; }
            catch (Exception ex) { Program.Log("Media island unavailable: " + ex.Message); Available = false; }
            UpdateStatus();
            return Available;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void StartMedia()
        {
            media = new MediaSource(Dispatcher);
            media.Changed += OnMedia;
        }

        // ---------- building ----------

        void Build()
        {
            var root = new Grid { Width = WinW, Height = WinH, Background = Brushes.Transparent };
            body.HorizontalAlignment = HorizontalAlignment.Center;
            body.VerticalAlignment = VerticalAlignment.Top;
            body.Margin = new Thickness(0, TopGap, 0, 0);
            body.RenderTransform = bodyScale;
            body.RenderTransformOrigin = new Point(0.5, 0);
            body.Opacity = 0;

            // the shadow is its own layer so the text inside the pill keeps sharp (ClearType-free but unblurred) rendering
            shadow.Background = Brushes.Black;
            shadow.Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 5, Direction = 270, Opacity = 0.42, RenderingBias = RenderingBias.Performance };
            shadow.Margin = new Thickness(2, 2, 2, 0);
            body.Children.Add(shadow);

            pill.Background = Glyphs.Solid(Color.FromRgb(0x05, 0x06, 0x08));
            pill.BorderBrush = Glyphs.Solid(Color.FromArgb(40, 255, 255, 255));   // keeps the edge visible on dark wallpapers
            pill.BorderThickness = new Thickness(1);
            pill.Width = MinCompactW;
            pill.Height = CompactH;
            pill.SizeChanged += delegate { Reshape(); };
            pill.MouseLeftButtonUp += OnPillClick;
            pill.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; ShowMenu(); };
            body.Children.Add(pill);

            face.Clip = faceClip;
            pill.Child = face;

            // compact: cover · title · bars
            compact.Orientation = Orientation.Horizontal;
            compact.Height = CompactH - 2;
            compact.HorizontalAlignment = HorizontalAlignment.Center;
            compact.VerticalAlignment = VerticalAlignment.Top;
            compact.IsHitTestVisible = false;
            artSmall.Width = artSmall.Height = 22;
            artSmall.CornerRadius = new CornerRadius(6);
            artSmall.Margin = new Thickness(4, 0, 0, 0);
            artSmall.VerticalAlignment = VerticalAlignment.Center;
            compact.Children.Add(artSmall);
            titleSmall.FontSize = 12;
            titleSmall.FontWeight = FontWeights.SemiBold;
            titleSmall.Foreground = Ink;
            titleSmall.MaxWidth = 168;
            titleSmall.TextTrimming = TextTrimming.CharacterEllipsis;
            titleSmall.VerticalAlignment = VerticalAlignment.Center;
            titleSmall.Margin = new Thickness(9, 0, 0, 1);
            compact.Children.Add(titleSmall);
            barsSmall.Margin = new Thickness(11, 0, 13, 0);
            barsSmall.VerticalAlignment = VerticalAlignment.Center;
            compact.Children.Add(barsSmall);
            face.Children.Add(compact);

            BuildFull();
            face.Children.Add(full);

            root.Children.Add(body);
            Content = root;
            ApplyTone(Config.Accent);
            SetArt(null);
        }

        void BuildFull()
        {
            full.Width = FullW - 2;
            full.HorizontalAlignment = HorizontalAlignment.Center;
            full.VerticalAlignment = VerticalAlignment.Top;
            full.Margin = new Thickness(0, 14, 0, 10);
            full.Opacity = 0;
            full.IsHitTestVisible = false;
            full.RenderTransform = fullScale;
            full.RenderTransformOrigin = new Point(0.5, 0);
            full.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            full.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            full.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // header: cover, title / artist / app, bars. Clicking it brings the app to the front.
            head.Margin = new Thickness(16, 0, 18, 0);
            head.Background = Brushes.Transparent;
            head.Cursor = Cursors.Hand;
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; if (!Shown.Demo) OpenApp(); };
            AutomationProperties.SetName(head, "Open the app that is playing");
            artBig.Width = artBig.Height = 54;
            artBig.CornerRadius = new CornerRadius(12);
            head.Children.Add(artBig);
            var text = new StackPanel { Margin = new Thickness(13, 1, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(text, 1);
            titleBig.FontSize = 14.5;
            titleBig.FontWeight = FontWeights.SemiBold;
            titleBig.Foreground = Ink;
            titleBig.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(titleBig);
            artistBig.FontSize = 12.5;
            artistBig.Foreground = Dim;
            artistBig.TextTrimming = TextTrimming.CharacterEllipsis;
            artistBig.Margin = new Thickness(0, 1, 0, 0);
            text.Children.Add(artistBig);
            appRow.Orientation = Orientation.Horizontal;
            appRow.Margin = new Thickness(0, 5, 0, 0);
            appIcon.Width = appIcon.Height = 13;
            appIcon.Margin = new Thickness(0, 0, 5, 0);
            appIcon.VerticalAlignment = VerticalAlignment.Center;
            appRow.Children.Add(appIcon);
            appName.FontSize = 11;
            appName.Foreground = Faint;
            appName.TextTrimming = TextTrimming.CharacterEllipsis;
            appName.VerticalAlignment = VerticalAlignment.Center;
            appRow.Children.Add(appName);
            text.Children.Add(appRow);
            head.Children.Add(text);
            barsBig.VerticalAlignment = VerticalAlignment.Top;
            barsBig.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetColumn(barsBig, 2);
            head.Children.Add(barsBig);
            full.Children.Add(head);

            // seek bar with elapsed and remaining time
            progress.Margin = new Thickness(16, 12, 16, 0);
            progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            progress.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetRow(progress, 1);
            foreach (var t in new[] { elapsed, remaining })
            {
                t.FontSize = 10.5;
                t.Foreground = Faint;
                t.MinWidth = 36;
                t.VerticalAlignment = VerticalAlignment.Center;
                System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
            }
            elapsed.TextAlignment = TextAlignment.Left;
            remaining.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(remaining, 2);
            progress.Children.Add(elapsed);
            progress.Children.Add(remaining);
            seek.Height = 18;
            seek.Margin = new Thickness(6, 0, 6, 0);
            seek.Background = Brushes.Transparent;
            Grid.SetColumn(seek, 1);
            track.Height = fill.Height = 4;
            track.CornerRadius = fill.CornerRadius = new CornerRadius(2);
            track.Background = Glyphs.Solid(Color.FromArgb(46, 255, 255, 255));
            track.VerticalAlignment = fill.VerticalAlignment = VerticalAlignment.Center;
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            fill.Width = 0;
            knob.Width = knob.Height = 11;
            knob.Fill = Ink;
            knob.HorizontalAlignment = HorizontalAlignment.Left;
            knob.VerticalAlignment = VerticalAlignment.Center;
            knob.Opacity = 0;
            knob.IsHitTestVisible = false;
            knob.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5, RenderingBias = RenderingBias.Performance };
            seek.Children.Add(track);
            seek.Children.Add(fill);
            seek.Children.Add(knob);
            seek.MouseEnter += delegate { SeekHover(true); };
            seek.MouseLeave += delegate { if (!scrubbing) SeekHover(false); };
            seek.MouseLeftButtonDown += OnSeekDown;
            seek.MouseMove += delegate(object s, MouseEventArgs e) { if (scrubbing) ScrubAt(e.GetPosition(seek).X); };
            seek.MouseLeftButtonUp += OnSeekUp;
            seek.LostMouseCapture += delegate { if (scrubbing) { scrubbing = false; SeekHover(seek.IsMouseOver); ShowPosition(Shown.Now()); } };
            AutomationProperties.SetName(seek, "Playback position");
            progress.Children.Add(seek);
            full.Children.Add(progress);

            var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            Grid.SetRow(controls, 2);
            prev.Margin = new Thickness(0, 0, 22, 0);
            next.Margin = new Thickness(22, 0, 0, 0);
            controls.Children.Add(prev);
            controls.Children.Add(play);
            controls.Children.Add(next);
            full.Children.Add(controls);
        }

        /// <summary>Corner radius follows the height: a capsule when compact, a rounded card when open.</summary>
        void Reshape()
        {
            double w = pill.ActualWidth, h = pill.ActualHeight;
            if (w <= 0 || h <= 0) return;
            double r = Math.Min(h / 2, 26);
            pill.CornerRadius = new CornerRadius(r);
            shadow.CornerRadius = new CornerRadius(r);
            faceClip.Rect = new Rect(0, 0, Math.Max(0, w - 2), Math.Max(0, h - 2));
            faceClip.RadiusX = faceClip.RadiusY = Math.Max(0, r - 1);
        }

        // ---------- media updates ----------

        void OnMedia(MediaInfo m)
        {
            DateTime now = DateTime.UtcNow;
            bool sessionChanged = m.AppId != info.AppId;
            if (sessionChanged) apps.Remove(m.AppId ?? "");   // re-resolve: the app may have opened a window since
            info = m;
            if (snoozed != null && m.TrackKey != snoozed) snoozed = null;
            if (m.State == PlayState.Paused) { if (pausedSince == DateTime.MinValue) pausedSince = now; }
            else pausedSince = DateTime.MinValue;
            if (optimisticPlaying.HasValue && (m.State == PlayState.Playing) == optimisticPlaying.Value) optimisticPlaying = null;
            if (sessionChanged) { frontHwnd = IntPtr.Zero; sourceFront = SourceIsFront(Native.GetForegroundWindow()); }
            // A new track (or playback starting) opens the island briefly; resuming the same track doesn't. Not over
            // a full-screen app, and not in Smart mode while the player is in front (the user is looking at it).
            if (m.State == PlayState.Playing && m.Title.Length > 0 && m.TrackKey != lastPeek)
            {
                lastPeek = m.TrackKey;
                IslandMode mode = Config.IslandShow;
                if (Config.IslandPeek && mode != IslandMode.Off && !fullscreen && !(mode == IslandMode.Smart && sourceFront))
                {
                    peekPending = true;
                    peekPendingUntil = now.AddSeconds(5);
                }
            }
            if (demo == null) Render();
            Evaluate();
            UpdateStatus();
        }

        void Render()
        {
            MediaInfo s = Shown;
            titleSmall.Text = s.Title;
            titleBig.Text = s.Title;
            string sub = s.Artist.Length > 0 ? s.Artist : s.Album;
            artistBig.Text = sub;
            artistBig.Visibility = sub.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (s.Demo) appRow.Visibility = Visibility.Collapsed;
            else
            {
                AppRef a = App(s.AppId);
                appName.Text = a.Name;
                appIcon.Source = a.Icon;
                appIcon.Visibility = a.Icon != null ? Visibility.Visible : Visibility.Collapsed;
                appRow.Visibility = Visibility.Visible;
            }
            if (s.ArtVersion != artVersion || s.Demo)
            {
                artVersion = s.Demo ? -1 : s.ArtVersion;
                SetArt(s.Demo ? null : Decode(s.Art, (int)Math.Ceiling(54 * dpi * 2)));
            }
            bool playing = Playing;
            play.Glyph = playing ? PauseGlyph : PlayGlyph;
            AutomationProperties.SetName(play, playing ? "Pause" : "Play");
            play.On = s.CanPlayPause && !s.Demo;
            prev.On = s.CanPrev && !s.Demo;
            next.On = s.CanNext && !s.Demo;
            progress.Visibility = s.HasTimeline ? Visibility.Visible : Visibility.Collapsed;
            seek.Cursor = s.CanSeek ? Cursors.Hand : null;
            if (!scrubbing) ShowPosition(s.Now());
            barsSmall.Run(playing && shownNow, !ReducedMotion);
            barsBig.Run(playing && shownNow, !ReducedMotion);
            Resize();
        }

        bool Playing
        {
            get
            {
                if (optimisticPlaying.HasValue && DateTime.UtcNow < optimisticUntil) return optimisticPlaying.Value;
                return Shown.State == PlayState.Playing;
            }
        }

        /// <summary>Follows content changes (a longer title, the seek bar appearing) with the pill's size.</summary>
        void Resize()
        {
            compact.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            compactW = Math.Max(MinCompactW, Math.Ceiling(compact.DesiredSize.Width) + 2);
            if (!shownNow) { pill.BeginAnimation(WidthProperty, null); pill.BeginAnimation(HeightProperty, null); pill.Width = compactW; pill.Height = CompactH; return; }
            double w = expanded ? FullW : compactW, h = expanded ? FullHeight() : CompactH;
            if (Math.Abs(w - targetW) > 0.5 || Math.Abs(h - targetH) > 0.5) SizeTo(w, h, 260, new CubicEase { EasingMode = EasingMode.EaseOut });
        }

        double FullHeight()
        {
            full.Measure(new Size(FullW - 2, double.PositiveInfinity));
            return Math.Ceiling(full.DesiredSize.Height) + 2;
        }

        void SizeTo(double w, double h, double ms, IEasingFunction ease)
        {
            targetW = w;
            targetH = h;
            if (ReducedMotion) ms = 0;
            Anim(pill, WidthProperty, w, ms, ease, null);
            Anim(pill, HeightProperty, h, ms, ease, null);
        }

        // ---------- cover art and colour ----------

        void SetArt(BitmapSource img)
        {
            Brush b;
            if (img != null)
            {
                var ib = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
                ib.Freeze();
                b = ib;
                ApplyTone(ToneOf(img, Config.Accent));
            }
            else
            {
                b = Placeholder(Config.Accent);
                ApplyTone(Config.Accent);
            }
            artSmall.Background = b;
            artBig.Background = b;
        }

        void ApplyTone(Color c)
        {
            tone = c;
            var br = Glyphs.Solid(c);
            barsSmall.SetBrush(br);
            barsBig.SetBrush(br);
            fill.Background = br;
        }

        /// <summary>The accent changed in settings: the placeholder cover and the fallback colour follow it.</summary>
        public void Recolor()
        {
            if (Config.Accent == recolored) return;   // the dock calls this for every look change (slider drags too)
            recolored = Config.Accent;
            artVersion = -2;   // force SetArt on the next render
            Render();
        }

        Color recolored = Config.Accent;

        /// <summary>Decodes a cover only when it is a common still image (PNG, JPEG, GIF, BMP, WebP), with the system's own
        /// decoders — the island runs with admin rights in admin mode and the bytes come from another app.</summary>
        static BitmapSource Decode(byte[] b, int px)
        {
            if (b == null || b.Length < 16) return null;
            bool png = b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;
            bool jpg = b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
            bool gif = b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46;
            bool bmp = b[0] == 0x42 && b[1] == 0x4D;
            bool webp = b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50;
            if (!(png || jpg || gif || bmp || webp)) return null;
            try
            {
                using (var ms = new System.IO.MemoryStream(b, false))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    // not IgnoreImageCache: with a stream (no URI) .NET Framework throws "Key cannot be null" for it,
                    // and the image cache only ever holds images loaded from a URI anyway
                    bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bi.DecodePixelWidth = Math.Max(32, Math.Min(512, px));
                    bi.StreamSource = ms;
                    bi.EndInit();
                    bi.Freeze();
                    return bi;
                }
            }
            catch (Exception ex) { Program.Log("Media cover: " + ex.Message); return null; }
        }

        /// <summary>A lively colour from the cover for the bars and the seek bar (like the island tinting its waveform),
        /// lifted so it reads on black. Grey or near-black covers keep the accent.</summary>
        static Color ToneOf(BitmapSource img, Color fallback)
        {
            try
            {
                var small = new TransformedBitmap(img, new ScaleTransform(20.0 / img.PixelWidth, 20.0 / img.PixelHeight));
                var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight;
                var px = new byte[w * h * 4];
                bgra.CopyPixels(px, w * 4, 0);
                double r = 0, g = 0, bl = 0, total = 0;
                for (int i = 0; i < px.Length; i += 4)
                {
                    double B = px[i] / 255.0, G = px[i + 1] / 255.0, R = px[i + 2] / 255.0;
                    double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B)), l = (max + min) / 2;
                    if (l < 0.12 || l > 0.94) continue;
                    double s = max == min ? 0 : (max - min) / (1 - Math.Abs(2 * l - 1));
                    double wgt = s * s * (1 - Math.Abs(l - 0.5));
                    r += R * wgt; g += G * wgt; bl += B * wgt; total += wgt;
                }
                if (total < w * h * 0.02) return fallback;
                double hh, ss, ll;
                ToHsl(r / total, g / total, bl / total, out hh, out ss, out ll);
                if (ss < 0.18) return fallback;
                return FromHsl(hh, Math.Max(ss, 0.55), Math.Max(0.6, Math.Min(0.72, ll)));
            }
            catch (Exception) { return fallback; }
        }

        static void ToHsl(double r, double g, double b, out double h, out double s, out double l)
        {
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            l = (max + min) / 2;
            s = d == 0 ? 0 : d / (1 - Math.Abs(2 * l - 1));
            if (d == 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        static Color FromHsl(double h, double s, double l)
        {
            s = Math.Min(1, s);
            double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = l - c / 2, r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
        }

        static Color placeholderFor;
        static Brush placeholder;

        /// <summary>No cover: a note on an accent-tinted tile.</summary>
        static Brush Placeholder(Color accent)
        {
            if (placeholder != null && placeholderFor == accent) return placeholder;
            var g = new DrawingGroup();
            g.Children.Add(new GeometryDrawing(Glyphs.Linear(Glyphs.Mix(accent, Colors.Black, 0.45), Glyphs.Mix(accent, Colors.Black, 0.78), new Point(0, 0), new Point(1, 1)),
                null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
            var note = Glyphs.Solid(Color.FromArgb(225, 255, 255, 255));
            var pen = new Pen(note, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pen.Freeze();
            g.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse("M10.2,16.6 V7.6 L16.4,6.2 V15.2")));
            g.Children.Add(new GeometryDrawing(note, null, new EllipseGeometry(new Point(8.4, 16.8), 2.2, 1.8)));
            g.Children.Add(new GeometryDrawing(note, null, new EllipseGeometry(new Point(14.6, 15.4), 2.2, 1.8)));
            g.Freeze();
            var b = new DrawingBrush(g) { Stretch = Stretch.Fill };
            b.Freeze();
            placeholderFor = accent;
            placeholder = b;
            return b;
        }

        // ---------- showing and hiding ----------

        /// <summary>The screen edge the island sits on. Auto: the top, or the bottom when the dock has the top edge,
        /// so the two never compete for the same strip of screen.</summary>
        public Side Edge
        {
            get
            {
                if (Config.IslandWhere == IslandPlace.Bottom) return Side.Bottom;
                if (Config.IslandWhere == IslandPlace.Top) return Side.Top;
                return Config.Position == Side.Top ? Side.Bottom : Side.Top;
            }
        }

        bool AtBottom { get { return Edge == Side.Bottom; } }

        /// <summary>A new-track peek is waiting to open or showing.</summary>
        bool PeekActive { get { return (peekPending && DateTime.UtcNow < peekPendingUntil) || (expanded && peeking); } }

        /// <summary>Whether the island should be on screen, and how long a change waits first, so a blip (a browser
        /// preview, the gap between two tracks, a quick Alt+Tab through the player) doesn't make it blink.</summary>
        bool Wanted(DateTime now, out double delay)
        {
            MediaInfo s = Shown;
            delay = 0;
            if (s.Demo) return true;
            IslandMode mode = Config.IslandShow;
            // never over a full-screen video, game or slideshow, whatever the mode
            if (mode == IslandMode.Off || !Available || fullscreen || dockCovers) return false;
            // a summon (the pointer resting on the middle of the edge) is the user asking for it: it beats the
            // snooze, the paused timeout and Smart stepping aside, never full screen or the dock
            if (snoozed != null && snoozed == s.TrackKey && !summoned) return false;
            if (!s.Active) { delay = HideSettleMs; return false; }
            if (Config.IslandHidePaused && s.State == PlayState.Paused && pausedSince != DateTime.MinValue
                && (now - pausedSince).TotalMilliseconds >= PausedHideMs && !expanded && !menuOpen && !summoned) return false;
            // Smart: the app that plays is in front, so its own controls are on screen and the user is looking at it
            if (mode == IslandMode.Smart && sourceFront && !menuOpen && !summoned) { delay = FrontHideMs; return false; }
            if (mode == IslandMode.OnDemand && !summoned && !PeekActive) return false;
            delay = summoned ? 0 : s.TrackKey == lastShownKey ? BackShowMs : ShowSettleMs;
            return true;
        }

        void Evaluate()
        {
            DateTime now = DateTime.UtcNow;
            double delay;
            bool want = Wanted(now, out delay);
            if (want == shownNow)
            {
                wantSince = DateTime.MinValue;
                settle.Stop();
                if (shownNow && peekPending && !expanded) Peek();
            }
            else
            {
                if (wantSince == DateTime.MinValue) wantSince = now;
                if ((now - wantSince).TotalMilliseconds < delay) settle.Start();
                else
                {
                    wantSince = DateTime.MinValue;
                    settle.Stop();
                    if (want) Appear(); else Disappear();
                }
            }
            UpdatePolling();
        }

        /// <summary>The edge can bring the island out: something plays and nothing (full screen, the dock) rules it out.</summary>
        bool CanSummon { get { return Config.IslandShow != IslandMode.Off && Available && info.Active && !fullscreen && !dockCovers; } }

        /// <summary>The pointer is watched while the island is out, and, more slowly, while it's hidden but could be
        /// summoned (to notice the pointer resting on its edge). Nothing runs when there's nothing to show.</summary>
        void UpdatePolling()
        {
            bool need = shownNow || CanSummon;
            var interval = TimeSpan.FromMilliseconds(shownNow ? 40 : 120);
            if (poll.Interval != interval) poll.Interval = interval;
            if (need) { if (!poll.IsEnabled) poll.Start(); }
            else poll.Stop();
        }

        void Appear()
        {
            shownNow = true;
            lastShownKey = Shown.TrackKey;
            expanded = false;
            peeking = false;
            PlaceWindow();
            Render();
            full.BeginAnimation(OpacityProperty, null);
            full.Opacity = 0;
            full.IsHitTestVisible = false;
            compact.BeginAnimation(OpacityProperty, null);
            compact.Opacity = 1;
            pill.BeginAnimation(WidthProperty, null);
            pill.BeginAnimation(HeightProperty, null);
            pill.Width = targetW = compactW;
            pill.Height = targetH = CompactH;
            if (!IsVisible) Show();
            if (hwnd != IntPtr.Zero) Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            if (ReducedMotion)
            {
                Anim(body, OpacityProperty, 1, 120, null, null);
                bodyScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                bodyScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                bodyScale.ScaleX = bodyScale.ScaleY = 1;
            }
            else
            {
                // grows out of its screen edge
                body.Opacity = 0;
                bodyScale.ScaleX = 0.55;
                bodyScale.ScaleY = 0.55;
                var ease = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut };
                Anim(bodyScale, ScaleTransform.ScaleXProperty, 1, 380, ease, null);
                Anim(bodyScale, ScaleTransform.ScaleYProperty, 1, 380, ease, null);
                Anim(body, OpacityProperty, 1, 160, null, null);
            }
            Native.GetCursorPos(out lastCursor);   // a pointer already resting here hasn't "moved onto" the island
            movedAt = DateTime.MinValue;
            Render();
            if (peekPending || openOnAppear)
            {
                // let the pill land before it opens
                var t = Timer(ReducedMotion ? 10 : 260, DispatcherPriority.Normal, null);
                t.Tick += delegate
                {
                    t.Stop();
                    if (!shownNow || expanded) return;
                    if (openOnAppear) { openOnAppear = false; Expand(false); }
                    else Peek();
                };
                t.Start();
            }
        }

        void Disappear()
        {
            shownNow = false;
            expanded = false;
            peeking = false;
            scrubbing = false;
            summoned = false;
            openOnAppear = false;
            tick.Stop();
            SetClickThrough(true);
            insideSince = outsideSince = summonLeftAt = DateTime.MinValue;
            double ms = ReducedMotion ? 100 : 190;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            if (!ReducedMotion)
            {
                Anim(bodyScale, ScaleTransform.ScaleXProperty, 0.7, ms, ease, null);
                Anim(bodyScale, ScaleTransform.ScaleYProperty, 0.7, ms, ease, null);
            }
            Anim(body, OpacityProperty, 0, ms, null, delegate
            {
                if (shownNow) return;
                barsSmall.Run(false, false);
                barsBig.Run(false, false);
                Hide();
            });
        }

        void Peek()
        {
            bool fresh = DateTime.UtcNow < peekPendingUntil;   // a peek that waited too long (hidden meanwhile) is old news
            peekPending = false;
            if (!fresh || !shownNow || expanded || menuOpen || heldOutside) return;
            Expand(true);
        }

        void Expand(bool peek)
        {
            if (!shownNow) return;
            peeking = peek;
            if (peek) peekStarted = DateTime.UtcNow;
            if (peek) peekUntil = DateTime.UtcNow.AddMilliseconds(Shown.Demo ? Math.Max(PeekMs, (demoUntil - DateTime.UtcNow).TotalMilliseconds) : PeekMs);
            if (expanded) return;
            expanded = true;
            outsideSince = DateTime.MinValue;
            Render();
            double h = FullHeight();
            // a soft spring: a little overshoot, then it settles (interruptible: a collapse starts from wherever it is)
            SizeTo(FullW, h, 460, new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut });
            bool rm = ReducedMotion;
            Anim(compact, OpacityProperty, 0, rm ? 80 : 90, null, null);
            full.IsHitTestVisible = true;
            fullScale.ScaleX = fullScale.ScaleY = rm ? 1 : 0.94;
            AnimAfter(full, OpacityProperty, 1, rm ? 0 : 120, rm ? 120 : 220);
            if (!rm)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                Anim(fullScale, ScaleTransform.ScaleXProperty, 1, 380, ease, null);
                Anim(fullScale, ScaleTransform.ScaleYProperty, 1, 380, ease, null);
            }
            ShowPosition(Shown.Now());
            tick.Start();
        }

        void Collapse()
        {
            if (!expanded) return;
            expanded = false;
            peeking = false;
            scrubbing = false;
            tick.Stop();
            SeekHover(false);
            bool rm = ReducedMotion;
            full.IsHitTestVisible = false;
            Anim(full, OpacityProperty, 0, rm ? 80 : 110, null, null);
            AnimAfter(compact, OpacityProperty, 1, rm ? 0 : 150, rm ? 100 : 180);
            SizeTo(compactW, CompactH, 360, new BackEase { Amplitude = 0.12, EasingMode = EasingMode.EaseOut });
            Evaluate();   // a long pause may have been waiting for the island to close
        }

        // ---------- pointer ----------

        Rect PillOnScreen()
        {
            RECT wr;
            if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out wr)) return Rect.Empty;
            double w = pill.ActualWidth, h = pill.ActualHeight;
            double y = AtBottom ? WinH - TopGap - h : TopGap;
            return new Rect(wr.Left + (WinW - w) / 2 * dpi, wr.Top + y * dpi, w * dpi, h * dpi);
        }

        /// <summary>The strip of screen edge (device pixels) that brings a hidden island out.</summary>
        Rect SummonZone()
        {
            if (!haveMon) return Rect.Empty;
            double half = (Math.Max(compactW, 200) / 2 + 30) * dpi, cx = (area.Left + area.Right) / 2.0;
            return new Rect(cx - half, AtBottom ? area.Bottom - 3 : area.Top, half * 2, 3);
        }

        /// <summary>The island owns this point of its edge, so a dock on the same edge leaves it alone.</summary>
        public bool Claims(POINT p)
        {
            var pt = new Point(p.X, p.Y);
            if (shownNow)
            {
                Rect r = PillOnScreen();
                if (!r.IsEmpty) { r.Inflate(8 * dpi, 8 * dpi); if (r.Contains(pt)) return true; }
            }
            return !shownNow && poll.IsEnabled && CanSummon && SummonZone().Contains(pt);
        }

        void Poll(object sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            POINT p;
            if (!Native.GetCursorPos(out p)) return;
            var pt = new Point(p.X, p.Y);
            bool buttons = (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0 || (Native.GetAsyncKeyState(Native.VK_RBUTTON) & 0x8000) != 0;
            if (!shownNow) { WatchEdge(pt, buttons, now); return; }
            if (demo != null && now >= demoUntil && !menuOpen && !(expanded && IsPointerOver()))
            {
                demo = null;
                artVersion = -2;
                Render();
            }
            Rect r = PillOnScreen();
            bool inside = !r.IsEmpty && r.Contains(pt);
            Rect near = r;
            if (!near.IsEmpty) near.Inflate(14 * dpi, 14 * dpi);
            bool nearby = !near.IsEmpty && near.Contains(pt);
            // something dragged in from outside (a tab, a window, a file) passes through the island
            if (!buttons) heldOutside = false;
            else if (!inside && !scrubbing && !menuOpen) heldOutside = true;
            SetClickThrough(!(scrubbing || (inside && !heldOutside)));

            // Only a pointer that moves counts as the user reaching for the island: a mouse parked where the pill
            // appears or opens (someone watching a video) must not open it or hold it open.
            if (p.X != lastCursor.X || p.Y != lastCursor.Y) { lastCursor = p; movedAt = now; }
            bool fresh = (now - movedAt).TotalMilliseconds < 600;
            if (inside && !heldOutside) { if (insideSince == DateTime.MinValue && fresh) insideSince = now; }
            else insideSince = DateTime.MinValue;

            if (!expanded)
            {
                if (Config.IslandHover && insideSince != DateTime.MinValue && (now - insideSince).TotalMilliseconds >= HoverOpenMs) Expand(false);
            }
            else if (peeking)
            {
                if (inside && movedAt > peekStarted) peeking = false;   // the user caught it: now it stays while they're on it
                else if (now >= peekUntil && !menuOpen)
                {
                    // On demand: the peek ends by going away altogether
                    if (Config.IslandShow == IslandMode.OnDemand && !summoned) peeking = false;
                    else Collapse();
                }
            }
            else if (scrubbing || menuOpen || nearby) outsideSince = DateTime.MinValue;
            else if (outsideSince == DateTime.MinValue) outsideSince = now;
            else if ((now - outsideSince).TotalMilliseconds >= LeaveCloseMs) Collapse();

            // Summoned: once the pointer has moved away, the island goes back behind its edge
            if (summoned)
            {
                Rect keep = r;
                if (!keep.IsEmpty) keep.Inflate(40 * dpi, 40 * dpi);
                bool stay = menuOpen || scrubbing || (!keep.IsEmpty && keep.Contains(pt)) || SummonZone().Contains(pt);
                if (stay) summonLeftAt = DateTime.MinValue;
                else if (summonLeftAt == DateTime.MinValue) summonLeftAt = now;
                else if ((now - summonLeftAt).TotalMilliseconds >= SummonLeaveMs) { summoned = false; summonLeftAt = DateTime.MinValue; }
            }

            if (optimisticPlaying.HasValue && now >= optimisticUntil) { optimisticPlaying = null; Render(); }
            Evaluate();   // cheap; catches the paused timeout, the end of a peek or preview, a summon ending
        }

        /// <summary>Island hidden (On demand, Smart stepping aside, paused, snoozed): the pointer resting on the middle
        /// of its edge brings it out, open.</summary>
        void WatchEdge(Point pt, bool buttons, DateTime now)
        {
            if (!CanSummon || buttons || !SummonZone().Contains(pt)) { edgeSince = DateTime.MinValue; return; }
            if (edgeSince == DateTime.MinValue) { edgeSince = now; return; }
            if ((now - edgeSince).TotalMilliseconds < SummonMs) return;
            edgeSince = DateTime.MinValue;
            summoned = true;
            summonLeftAt = DateTime.MinValue;
            openOnAppear = true;
            Evaluate();
        }

        bool IsPointerOver()
        {
            POINT p;
            if (!Native.GetCursorPos(out p)) return false;
            Rect r = PillOnScreen();
            return !r.IsEmpty && r.Contains(new Point(p.X, p.Y));
        }

        // ---------- the window in front ----------

        static readonly uint selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        IntPtr frontHwnd;
        string frontId;
        bool frontResult;

        /// <summary>The window in front changed (the dock's foreground hook and its regular refresh).</summary>
        public void SetForeground(IntPtr fg)
        {
            bool front = SourceIsFront(fg);
            if (front == sourceFront) return;
            sourceFront = front;
            UpdateStatus();
            Evaluate();
        }

        /// <summary>Is the app behind the session the one in front? Matched by program (Spotify.exe; msedge.exe for
        /// "MSEdge") or by the window's AppUserModelID (Store apps, Firefox). Bontot's own windows (menus,
        /// settings) don't change the answer.</summary>
        bool SourceIsFront(IntPtr fg)
        {
            string id = info.AppId;
            if (string.IsNullOrEmpty(id) || fg == IntPtr.Zero) return false;
            IntPtr root = Native.GetAncestor(fg, Native.GA_ROOTOWNER);
            if (root == IntPtr.Zero) root = fg;
            if (root == frontHwnd && id == frontId) return frontResult;
            uint pid;
            Native.GetWindowThreadProcessId(root, out pid);
            if (pid == selfPid) return sourceFront;
            frontHwnd = root;
            frontId = id;
            string path = ShellInfo.ProcessPath(pid);
            string exe = path == null ? "" : System.IO.Path.GetFileName(path);
            string want = id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? id : id + ".exe";
            frontResult = exe.Equals(want, StringComparison.OrdinalIgnoreCase);
            if (!frontResult)
            {
                string a = ShellInfo.WindowAumid(root);
                frontResult = a != null && a.Equals(id, StringComparison.OrdinalIgnoreCase);
            }
            return frontResult;
        }

        void SetClickThrough(bool on)
        {
            if (hwnd == IntPtr.Zero || on == clickThrough) return;
            clickThrough = on;
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex = on ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT;
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        }

        void OnPillClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (!expanded) Expand(false);          // a click on the compact pill only opens it, it never plays or pauses
            else if (peeking) peeking = false;
        }

        // ---------- commands ----------

        void Command(int which)
        {
            MediaInfo s = Shown;
            if (media == null || s.Demo) return;
            peeking = false;
            switch (which)
            {
                case 0: media.Previous(Failed); break;
                case 2: media.Next(Failed); break;
                default:
                    // the button flips at once; the app's own report confirms it (or the change is undone)
                    optimisticPlaying = !Playing;
                    optimisticUntil = DateTime.UtcNow.AddSeconds(3);
                    if (optimisticPlaying.Value) pausedSince = DateTime.MinValue;
                    Render();
                    media.PlayPause(delegate(bool ok) { if (!ok) { optimisticPlaying = null; Render(); } });
                    break;
            }
        }

        void Failed(bool ok) { if (!ok) Program.Log("Media: " + (info.AppId ?? "?") + " refused a command"); }

        void SeekHover(bool on)
        {
            bool can = on && Shown.CanSeek;
            double h = can ? 6 : 4;
            track.Height = fill.Height = h;
            track.CornerRadius = fill.CornerRadius = new CornerRadius(h / 2);
            Anim(knob, OpacityProperty, can ? 1 : 0, 120, null, null);
        }

        void OnSeekDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            MediaInfo s = Shown;
            if (!s.CanSeek || !s.HasTimeline || s.Demo) return;
            scrubbing = true;
            peeking = false;
            seek.CaptureMouse();
            SeekHover(true);
            ScrubAt(e.GetPosition(seek).X);
        }

        void OnSeekUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (!scrubbing) return;
            scrubbing = false;
            TimeSpan to = scrubTo;
            seek.ReleaseMouseCapture();
            SeekHover(seek.IsMouseOver);
            if (media != null) media.Seek(to, Failed);
        }

        void ScrubAt(double x)
        {
            MediaInfo s = Shown;
            double w = seek.ActualWidth;
            if (w <= 0 || !s.HasTimeline) return;
            double f = Math.Max(0, Math.Min(1, x / w));
            scrubTo = s.Start + TimeSpan.FromTicks((long)((s.End - s.Start).Ticks * f));
            ShowPosition(scrubTo);
        }

        void ShowPosition(TimeSpan pos)
        {
            MediaInfo s = Shown;
            if (!s.HasTimeline) return;
            double total = (s.End - s.Start).TotalMilliseconds, at = (pos - s.Start).TotalMilliseconds;
            double f = total <= 0 ? 0 : Math.Max(0, Math.Min(1, at / total));
            double w = seek.ActualWidth;
            if (w <= 0) w = FullW - 2 - 32 - 12 - 72;   // before the first layout pass
            fill.Width = Math.Round(f * w);
            knob.Margin = new Thickness(Math.Max(0, Math.Min(w - knob.Width, f * w - knob.Width / 2)), 0, 0, 0);
            elapsed.Text = Clock(pos - s.Start);
            remaining.Text = "-" + Clock(s.End - pos);
        }

        static string Clock(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                                     : t.Minutes + ":" + t.Seconds.ToString("00");
        }

        // ---------- the app behind the session ----------

        sealed class AppRef { public string Name; public ImageSource Icon; public bool InAppsFolder; }
        readonly Dictionary<string, AppRef> apps = new Dictionary<string, AppRef>(StringComparer.OrdinalIgnoreCase);

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
            void GetAttributes(uint mask, out uint attribs);
            void Compare(IShellItem psi, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        /// <summary>Name and icon for a session's app: its Start menu entry when the id is one (Chrome, Edge, Firefox,
        /// Store apps), otherwise the program behind its window (Spotify.exe).</summary>
        AppRef App(string id)
        {
            id = id ?? "";
            AppRef a;
            if (apps.TryGetValue(id, out a)) return a;
            a = new AppRef();
            if (id.Length > 0)
            {
                string start = AppsFolderName(id);
                if (start != null)
                {
                    a.Name = start;
                    a.InAppsFolder = true;
                    a.Icon = ShellInfo.Icon("shell:AppsFolder\\" + id, 32);
                }
                else
                {
                    WinInfo w = FindWindowFor(id);
                    if (w != null && w.ExePath != null)
                    {
                        a.Name = ShellInfo.FriendlyName(w.ExePath, null);
                        a.Icon = ShellInfo.Icon(w.ExePath, 32);
                    }
                }
            }
            if (string.IsNullOrEmpty(a.Name))
            {
                string n = id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? id.Substring(0, id.Length - 4) : id;
                a.Name = n.Length > 0 ? n : "Media";
            }
            apps[id] = a;
            return a;
        }

        static string AppsFolderName(string id)
        {
            IShellItem item = null;
            try
            {
                Guid iid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                if (SHCreateItemFromParsingName("shell:AppsFolder\\" + id, IntPtr.Zero, ref iid, out item) != 0 || item == null) return null;
                IntPtr p;
                if (item.GetDisplayName(0 /* SIGDN_NORMALDISPLAY */, out p) != 0 || p == IntPtr.Zero) return null;
                string s = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
                return string.IsNullOrWhiteSpace(s) || s == id ? null : s.Trim();
            }
            catch (Exception) { return null; }
            finally { if (item != null) Marshal.ReleaseComObject(item); }
        }

        /// <summary>The top window of the app that owns a session: by AppUserModelID, then by program name.</summary>
        static WinInfo FindWindowFor(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            string exe = id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? id : id + ".exe";
            List<WinInfo> wins = Tracker.Enumerate();
            foreach (var w in wins) if (w.Aumid != null && string.Equals(w.Aumid, id, StringComparison.OrdinalIgnoreCase)) return w;
            foreach (var w in wins)
                if (w.ExePath != null && string.Equals(System.IO.Path.GetFileName(w.ExePath), exe, StringComparison.OrdinalIgnoreCase)) return w;
            foreach (var w in wins)
            {
                string a = ShellInfo.WindowAumid(w.Hwnd);
                if (a != null && string.Equals(a, id, StringComparison.OrdinalIgnoreCase)) return w;
            }
            return null;
        }

        void OpenApp()
        {
            string id = info.AppId;
            if (string.IsNullOrEmpty(id)) return;
            WinInfo w = FindWindowFor(id);
            if (w != null) WindowCtl.Activate(w.Hwnd);
            else if (App(id).InAppsFolder)
                Launcher.Start("shell:AppsFolder\\" + id, null, null, delegate(Exception error) { if (error != null) Program.Log(error); });
            Collapse();
        }

        // ---------- menu ----------

        void ShowMenu()
        {
            if (!shownNow) return;
            MediaInfo s = Shown;
            var m = new ContextMenu();
            bool acted = false;
            IntPtr before = Native.GetForegroundWindow();
            Action<ItemsControl, string, bool, Action> add = delegate(ItemsControl parent, string header, bool check, Action act)
            {
                var mi = new MenuItem { Header = header, IsChecked = check };
                mi.Click += delegate
                {
                    acted = true;
                    m.IsOpen = false;
                    try { act(); }
                    catch (Exception ex) { Program.Log(ex); }
                };
                parent.Items.Add(mi);
            };
            if (!s.Demo)
            {
                add(m, "Open " + App(s.AppId).Name, false, OpenApp);
                var distinct = new List<string>();
                foreach (string id in s.Sessions) if (!distinct.Contains(id)) distinct.Add(id);
                if (distinct.Count > 1)
                {
                    m.Items.Add(new Separator());
                    m.Items.Add(new MenuItem { Header = "Show controls for", IsEnabled = false, FontSize = 11 });
                    foreach (string id in distinct)
                    {
                        string pick = id;
                        add(m, App(id).Name, id == s.AppId, delegate { if (media != null) media.Choose(pick); });
                    }
                }
                m.Items.Add(new Separator());
                add(m, "Hide until the next track", false, delegate { snoozed = s.TrackKey; Evaluate(); });
            }
            add(m, "Media island settings…", false, delegate { dock.OpenSettings("island"); });
            m.PlacementTarget = pill;
            m.Placement = AtBottom ? PlacementMode.Top : PlacementMode.Bottom;   // towards the middle of the screen
            m.HorizontalOffset = -4;
            m.VerticalOffset = AtBottom ? -2 : 4;
            menuOpen = true;
            m.Closed += delegate
            {
                menuOpen = false;
                outsideSince = DateTime.MinValue;
                if (!acted && before != IntPtr.Zero && before != hwnd && Native.IsWindowVisible(before)) Native.SetForegroundWindow(before);
            };
            Native.SetForegroundWindow(hwnd);   // so a click elsewhere or Esc closes the menu
            m.IsOpen = true;
        }

        // ---------- from the dock and the settings window ----------

        /// <summary>Screen the dock is on (device pixels). Also called when the dock moves to another edge: in Auto the
        /// island then changes edge too.</summary>
        public void Place(RECT monitor)
        {
            mon = monitor;
            haveMon = true;
            PlaceWindow();
        }

        /// <summary>Centre of the island's edge. With the Windows taskbar shown, the work area keeps the island off it.</summary>
        void PlaceWindow()
        {
            if (!haveMon) return;
            area = mon;
            if (Config.ShowNativeTaskbar)
            {
                var mi = new MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                POINT c;
                c.X = (mon.Left + mon.Right) / 2;
                c.Y = (mon.Top + mon.Bottom) / 2;
                if (Native.GetMonitorInfo(Native.MonitorFromPoint(c, Native.MONITOR_DEFAULTTONEAREST), ref mi)) area = mi.rcWork;
            }
            bool bottom = AtBottom;
            body.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            body.Margin = bottom ? new Thickness(0, 0, 0, TopGap) : new Thickness(0, TopGap, 0, 0);
            body.RenderTransformOrigin = new Point(0.5, bottom ? 1 : 0);   // grows out of its own edge
            full.RenderTransformOrigin = new Point(0.5, bottom ? 1 : 0);
            double l = area.Left / dpi, w = (area.Right - area.Left) / dpi;
            Left = Math.Round(l + (w - WinW) / 2);
            Top = bottom ? area.Bottom / dpi - WinH : area.Top / dpi;
        }

        public void SetFullscreen(bool on) { if (fullscreen == on) return; fullscreen = on; Evaluate(); }
        public void SetDockCovers(bool on) { if (dockCovers == on) return; dockCovers = on; Evaluate(); }

        /// <summary>Settings changed: show, hide or re-render.</summary>
        public void ApplyConfig()
        {
            if (!Config.IslandPeek) peekPending = false;
            if (Config.IslandShow == IslandMode.Off) summoned = false;
            PlaceWindow();   // the position setting, or the Windows taskbar setting, may have changed
            artVersion = -2;
            Render();
            Evaluate();
            UpdateStatus();
        }

        /// <summary>Settings preview: what is playing opens for a few seconds; with nothing playing, a sample island.</summary>
        public void Preview()
        {
            if (!Available) return;
            if (shownNow && demo == null) { Expand(true); return; }
            if (info.Active && Config.IslandShow != IslandMode.Off && !fullscreen && !(Config.IslandShow == IslandMode.Smart && sourceFront))
            {
                snoozed = null;
                peekPending = true;
                peekPendingUntil = DateTime.UtcNow.AddSeconds(5);
                Evaluate();
                return;
            }
            demo = new MediaInfo { Demo = true, AppId = "", Title = "Nothing is playing", Artist = "Play music or a video in any app", State = PlayState.Paused };
            demoUntil = DateTime.UtcNow.AddSeconds(5);
            artVersion = -2;
            Render();
            peekPending = true;
            peekPendingUntil = demoUntil;
            Evaluate();
        }

        public string StatusText { get { return statusText ?? ""; } }

        void UpdateStatus()
        {
            string text;
            if (!Available) text = "Needs Windows 10 version 1809 or later.";
            else if (info.Active)
            {
                string app = App(info.AppId).Name;
                text = (info.State == PlayState.Paused ? "Paused: " : "Playing: ") + info.Title
                    + (info.Artist.Length > 0 ? " — " + info.Artist : "") + "  ·  " + app;
                if (Config.IslandShow == IslandMode.Smart && sourceFront) text += " (hidden while " + app + " is in front)";
            }
            else text = "Nothing is playing. Play music or a video in any app (Spotify, a browser, Media Player) and it shows up here.";
            if (text == statusText) return;
            statusText = text;
            var h = StatusChanged;
            if (h != null) h();
        }

        // ---------- animation helpers ----------

        static void Anim(IAnimatable target, DependencyProperty dp, double to, double ms, IEasingFunction ease, EventHandler done)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(Math.Max(1, ms))) { EasingFunction = ease };
            if (done != null) a.Completed += done;
            target.BeginAnimation(dp, a);
        }

        static void AnimAfter(IAnimatable target, DependencyProperty dp, double to, double delayMs, double ms)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(Math.Max(1, ms))) { BeginTime = TimeSpan.FromMilliseconds(delayMs) };
            target.BeginAnimation(dp, a, HandoffBehavior.SnapshotAndReplace);
        }

        // ---------- small controls ----------

        /// <summary>Level bars: they dance while something plays and rest low when paused.</summary>
        sealed class Bars : StackPanel
        {
            static readonly double[] Period = { 0.46, 0.63, 0.39, 0.55 };
            static readonly double[] Low = { 0.32, 0.22, 0.4, 0.28 };
            static readonly double[] Rest = { 0.35, 0.6, 0.45, 0.3 };
            readonly Rectangle[] bars = new Rectangle[4];
            readonly ScaleTransform[] scales = new ScaleTransform[4];
            bool running;

            public Bars(double height)
            {
                Orientation = Orientation.Horizontal;
                Height = height;
                IsHitTestVisible = false;
                for (int i = 0; i < 4; i++)
                {
                    scales[i] = new ScaleTransform(1, Rest[i]);
                    bars[i] = new Rectangle
                    {
                        Width = 3, Height = height, RadiusX = 1.5, RadiusY = 1.5, Margin = new Thickness(i == 0 ? 0 : 2.5, 0, 0, 0),
                        RenderTransform = scales[i], RenderTransformOrigin = new Point(0.5, 0.5)
                    };
                    Children.Add(bars[i]);
                }
            }

            public void SetBrush(Brush b) { foreach (var r in bars) r.Fill = b; }

            public void Run(bool playing, bool motion)
            {
                if (playing && motion)
                {
                    if (running) return;
                    running = true;
                    for (int i = 0; i < 4; i++)
                    {
                        var a = new DoubleAnimation(Low[i], 1, TimeSpan.FromSeconds(Period[i]))
                        {
                            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(i * 0.07),
                            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                        };
                        Timeline.SetDesiredFrameRate(a, 24);   // ambient motion: no need to redraw the layered window at 60 fps
                        scales[i].BeginAnimation(ScaleTransform.ScaleYProperty, a);
                    }
                    return;
                }
                running = false;
                for (int i = 0; i < 4; i++)
                {
                    double to = playing ? 0.4 + Rest[i] * 0.6 : 0.2;   // reduced motion: a still "playing" shape
                    scales[i].BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(motion ? 220 : 1)));
                }
            }
        }

        /// <summary>Round glyph button: a soft halo on hover, a press that shrinks, the action on release over it.</summary>
        sealed class Btn : Border
        {
            static readonly Brush Hover = Glyphs.Solid(Color.FromArgb(34, 255, 255, 255));
            static readonly Brush Pressed = Glyphs.Solid(Color.FromArgb(56, 255, 255, 255));
            readonly Path glyph = new Path();
            readonly ScaleTransform press = new ScaleTransform(1, 1);
            readonly Action act;
            bool on = true, down;

            public Btn(double size, double glyphSize, string name, Action act)
            {
                this.act = act;
                Width = Height = size;
                CornerRadius = new CornerRadius(size / 2);
                Background = Brushes.Transparent;
                Cursor = Cursors.Hand;
                RenderTransformOrigin = new Point(0.5, 0.5);
                RenderTransform = press;
                glyph.Fill = Ink;
                glyph.Width = glyph.Height = glyphSize;
                glyph.Stretch = Stretch.Uniform;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                glyph.VerticalAlignment = VerticalAlignment.Center;
                Child = glyph;
                AutomationProperties.SetName(this, name);
                MouseEnter += delegate { if (on) Background = down ? Pressed : Hover; };
                MouseLeave += delegate { Background = Brushes.Transparent; };
                MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (!on) return;
                    down = true;
                    CaptureMouse();
                    Background = Pressed;
                    Squeeze(0.86, 70);
                };
                MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (!down) return;
                    down = false;
                    bool over = IsMouseOver;
                    ReleaseMouseCapture();
                    Background = over ? Hover : Brushes.Transparent;
                    Squeeze(1, 260);
                    if (over && on) act();
                };
                LostMouseCapture += delegate { if (down) { down = false; Background = Brushes.Transparent; Squeeze(1, 200); } };
            }

            void Squeeze(double to, double ms)
            {
                var ease = to < 1 ? (IEasingFunction)new QuadraticEase { EasingMode = EasingMode.EaseOut } : new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut };
                var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ReducedMotion ? 1 : ms)) { EasingFunction = ease };
                press.BeginAnimation(ScaleTransform.ScaleXProperty, a);
                press.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            }

            public Geometry Glyph { set { glyph.Data = value; } }

            /// <summary>Off: the app doesn't offer this (no "previous" on a radio stream); dimmed and inert.</summary>
            public bool On
            {
                set
                {
                    if (on == value) return;
                    on = value;
                    glyph.Opacity = value ? 1 : 0.3;
                    Cursor = value ? Cursors.Hand : null;
                    if (!value) Background = Brushes.Transparent;
                }
            }
        }
    }
}
