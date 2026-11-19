using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Bontot
{
    /// <summary>One control on the recording bar: an icon over a short label, optionally with a level meter or a
    /// small chevron (it opens a menu). Quiet until hovered; a chosen one sits on a soft light plate.</summary>
    internal sealed class RecBarButton : Border
    {
        readonly Image icon = new Image { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center };
        readonly TextBlock label = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        readonly Image chevron;
        readonly Border meterTrack, meterFill;
        bool selected, hover, pressed;
        Func<Brush, ImageSource> iconFor;
        public Action Click;

        /// <summary>Shows the small chevron that says a click opens a menu.</summary>
        public bool Menu { set { chevron.Visibility = value ? Visibility.Visible : Visibility.Collapsed; } }

        static readonly Brush Plate = Glyphs.Solid(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
        static readonly Brush HoverPlate = Glyphs.Solid(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
        static readonly Brush PressPlate = Glyphs.Solid(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        static readonly Brush InkB = Glyphs.Solid(RecGlass.Ink), DimB = Glyphs.Solid(RecGlass.Dim);

        public RecBarButton(string text, Func<Brush, ImageSource> iconFor, bool menu, bool meter, double width)
        {
            this.iconFor = iconFor;
            CornerRadius = new CornerRadius(10);
            Padding = new Thickness(6, 6, 6, 5);
            Width = width;
            Margin = new Thickness(1, 0, 1, 0);
            Background = Brushes.Transparent;
            Cursor = Cursors.Hand;
            Focusable = false;
            var stack = new StackPanel();
            var top = new Grid();
            top.Children.Add(icon);
            chevron = new Image { Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, -2, 0) };
            chevron.Visibility = menu ? Visibility.Visible : Visibility.Collapsed;
            top.Children.Add(chevron);
            stack.Children.Add(top);
            label.Text = text;
            label.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(label);
            if (meter)
            {
                meterFill = new Border { Width = 0, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(1.5), Background = Glyphs.Solid(Color.FromRgb(0x4C, 0xD9, 0x64)) };
                meterTrack = new Border
                {
                    Height = 3, Width = 30, Margin = new Thickness(0, 3, 0, 0), CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Center,
                    Background = Glyphs.Solid(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), Child = meterFill
                };
                stack.Children.Add(meterTrack);
            }
            else stack.Margin = new Thickness(0, 0, 0, 3);
            Child = stack;
            MouseEnter += delegate { hover = true; Paint(); };
            MouseLeave += delegate { hover = pressed = false; Paint(); };
            MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { pressed = true; Paint(); e.Handled = true; };
            MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (!pressed) return;
                pressed = false;
                Paint();
                e.Handled = true;
                if (Click != null && IsEnabled) Click();
            };
            IsEnabledChanged += delegate { Paint(); };
            Paint();
        }

        public bool Selected { get { return selected; } set { if (selected != value) { selected = value; Paint(); } } }

        public string Text { get { return label.Text; } set { label.Text = value; } }

        public void SetIcon(Func<Brush, ImageSource> f) { iconFor = f; Paint(); }

        /// <summary>A 0..1 level for the little meter (peaks are shown on a gentle curve so speech reads well).</summary>
        public void Level(double peak, bool on)
        {
            if (meterFill == null) return;
            double v = on ? Math.Min(1, Math.Sqrt(Math.Max(0, peak)) * 1.15) : 0;
            meterFill.Width = Math.Round(30 * v);
            meterTrack.Opacity = on ? 1 : 0.35;
        }

        void Paint()
        {
            bool lit = selected || hover;
            Background = pressed ? PressPlate : selected ? Plate : hover ? HoverPlate : Brushes.Transparent;
            Brush ink = !IsEnabled ? DimB : lit ? InkB : InkB;
            label.Foreground = selected || hover ? InkB : DimB;
            icon.Source = iconFor != null ? iconFor(ink) : null;
            icon.Opacity = IsEnabled ? 1 : 0.4;
            label.Opacity = IsEnabled ? 1 : 0.5;
            if (chevron != null) chevron.Source = RecIcons.Chevron(DimB);
        }
    }

    /// <summary>
    /// The recording bar: what to record (screen, window, part), the camera, the microphone and the computer's
    /// sound, the layout, a few options, and the record button. It floats near the bottom of the screen and is
    /// never in the video. Enter records, Esc closes.
    /// </summary>
    internal sealed class RecBar : RecGlass
    {
        public readonly RecBarButton Screen, Window, Area, Camera, Mic, Sound, Layout, More;
        readonly Border record, close, notice;
        readonly TextBlock recordText, noticeText, noticeLink;
        readonly Ellipse recordDot;
        public Action RecordClicked, CloseClicked, NoticeClicked;
        public Func<Rect> Anchor;            // where to sit, in physical pixels: x = centre, y = bottom edge
        bool ready;

        public RecBar() : base(false)
        {
            Title = "Screen recording";
            SizeToContent = SizeToContent.WidthAndHeight;
            Screen = new RecBarButton("Screen", RecIcons.Screen, false, false, 62);
            Window = new RecBarButton("Window", RecIcons.Window, true, false, 66);
            Area = new RecBarButton("Area", RecIcons.Area, false, false, 62);
            Camera = new RecBarButton("Camera", delegate(Brush b) { return RecIcons.Camera(b, false); }, true, false, 76);
            Mic = new RecBarButton("Microphone", delegate(Brush b) { return RecIcons.Mic(b, false); }, true, true, 80);
            Sound = new RecBarButton("Sound", delegate(Brush b) { return RecIcons.Speaker(b, false); }, false, true, 62);
            Layout = new RecBarButton("Layout", RecIcons.Layout, true, false, 70);
            More = new RecBarButton("Options", RecIcons.More, true, false, 64);
            Screen.ToolTip = "Record the entire screen";
            Window.ToolTip = "Record one window";
            Area.ToolTip = "Record a part of the screen";
            Sound.ToolTip = "Record the computer's sound";
            Layout.ToolTip = "Where the screen and camera go · " + RecShortcut.With("1…5");

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            close = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(2, 0, 8, 0), Cursor = Cursors.Hand,
                Background = Glyphs.Solid(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center,
                Child = new Image { Source = RecIcons.Close(Glyphs.Solid(Ink)), Width = 14, Height = 14 }, ToolTip = "Close · Esc"
            };
            close.MouseEnter += delegate { close.Background = Glyphs.Solid(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)); };
            close.MouseLeave += delegate { close.Background = Glyphs.Solid(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)); };
            close.MouseLeftButtonUp += delegate { if (CloseClicked != null) CloseClicked(); };
            row.Children.Add(close);
            row.Children.Add(Screen); row.Children.Add(Window); row.Children.Add(Area);
            row.Children.Add(Divider());
            row.Children.Add(Camera); row.Children.Add(Mic); row.Children.Add(Sound);
            row.Children.Add(Divider());
            row.Children.Add(Layout); row.Children.Add(More);

            recordDot = new Ellipse { Width = 10, Height = 10, Fill = Brushes.White, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            recordText = new TextBlock { Text = "Record", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
            var rs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            rs.Children.Add(recordDot); rs.Children.Add(recordText);
            record = new Border
            {
                Child = rs, Height = 38, Padding = new Thickness(16, 0, 18, 0), Margin = new Thickness(10, 0, 2, 0), CornerRadius = new CornerRadius(19),
                Background = Glyphs.Solid(Red), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Start recording · Enter or " + RecShortcut.Record
            };
            record.MouseEnter += delegate { if (ready) record.Background = Glyphs.Solid(Color.FromRgb(0xFF, 0x5E, 0x55)); };
            record.MouseLeave += delegate { record.Background = Glyphs.Solid(ready ? Red : Color.FromRgb(0x6B, 0x3A, 0x3A)); };
            record.MouseLeftButtonUp += delegate { if (ready && RecordClicked != null) RecordClicked(); };
            row.Children.Add(record);

            var capsule = Capsule(row, 20);
            capsule.Padding = new Thickness(8, 6, 8, 6);

            noticeText = new TextBlock { FontSize = 12, Foreground = Glyphs.Solid(Ink), TextWrapping = TextWrapping.Wrap, MaxWidth = 520, VerticalAlignment = VerticalAlignment.Center };
            noticeLink = new TextBlock { FontSize = 12, Foreground = Glyphs.Solid(Glyphs.Accent), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, FontWeight = FontWeights.SemiBold };
            noticeLink.MouseLeftButtonUp += delegate { if (NoticeClicked != null) NoticeClicked(); };
            var ns = new StackPanel { Orientation = Orientation.Horizontal };
            ns.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Glyphs.Solid(Color.FromRgb(0xFF, 0xB0, 0x20)), Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center });
            ns.Children.Add(noticeText); ns.Children.Add(noticeLink);
            notice = Capsule(ns, 14);
            notice.Padding = new Thickness(14, 8, 14, 8);
            notice.Margin = new Thickness(0, 0, 0, 8);
            notice.HorizontalAlignment = HorizontalAlignment.Center;
            notice.Visibility = Visibility.Collapsed;

            var root = new StackPanel { Margin = new Thickness(24, 16, 24, 30) };   // room for the shadows
            root.Children.Add(notice);
            root.Children.Add(capsule);
            Content = root;

            SetReady(false, "Starting…");
            SizeChanged += delegate { Place(); };
            Loaded += delegate { Place(); };
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape && CloseClicked != null) { e.Handled = true; CloseClicked(); }
                else if ((e.Key == Key.Enter || e.Key == Key.Return) && ready && RecordClicked != null) { e.Handled = true; RecordClicked(); }
            };
        }

        static UIElement Divider()
        {
            return new Border { Width = 1, Height = 34, Margin = new Thickness(7, 0, 7, 0), Background = Glyphs.Solid(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center };
        }

        /// <summary>The record button: red and live once the recorder is ready, otherwise dimmed with a note.</summary>
        public void SetReady(bool on, string text)
        {
            ready = on;
            recordText.Text = text ?? "Record";
            recordDot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            record.Background = Glyphs.Solid(on ? Red : Color.FromRgb(0x6B, 0x3A, 0x3A));
            record.Cursor = on ? Cursors.Hand : Cursors.Arrow;
        }

        /// <summary>A short line above the bar (camera blocked, window gone…), with an optional action link.</summary>
        public void Notice(string text, string link)
        {
            notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            noticeText.Text = text ?? "";
            noticeLink.Text = link ?? "";
            noticeLink.Visibility = string.IsNullOrEmpty(link) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Centred on the anchor, its bottom edge on the anchor's bottom (the bar grows upwards).</summary>
        public void Place()
        {
            if (Anchor == null || Hwnd == IntPtr.Zero) return;
            Rect a = Anchor();
            double s = Scale, w = ActualWidth * s, h = ActualHeight * s;
            if (w <= 0 || h <= 0) return;
            PlacePx(a.X - w / 2, a.Y - h, w, h);
        }

        /// <summary>Fades and rises in (or just appears with reduced motion).</summary>
        public void Appear()
        {
            Show();
            Activate();
            if (!SystemParameters.ClientAreaAnimation) return;
            var root = (FrameworkElement)Content;
            var t = new TranslateTransform(0, 14);
            root.RenderTransform = t;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
    }

    /// <summary>
    /// The small control that stays while recording: a pulsing red dot with the time, pause/resume, the layout
    /// menu and stop. It sits at the top of the recorded screen and is never in the video.
    /// </summary>
    internal sealed class RecPill : RecGlass
    {
        readonly TextBlock time = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, MinWidth = 44 };
        readonly Ellipse dot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) };
        readonly Border pause, layout, stop;
        readonly Image pauseIcon = new Image { Width = 16, Height = 16 };
        readonly Border micMeter;
        public Action PauseClicked, StopClicked, LayoutClicked;
        public Func<Rect> Anchor;            // physical pixels: x = centre, y = top edge
        public Func<RECT> Bounds;            // where it may go (the work area)
        public Vector Offset;                // moved by hand, physical pixels from the anchor
        public Action<Vector> Moved;
        bool paused, dragging;
        POINT grab;
        Vector grabOffset;

        public RecPill() : base(true)
        {
            Title = "Recording";
            SizeToContent = SizeToContent.WidthAndHeight;
            dot.Fill = Glyphs.Solid(Red);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(dot);
            row.Children.Add(time);
            micMeter = new Border { Width = 3, Height = 0, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1.5), Background = Glyphs.Solid(Color.FromRgb(0x4C, 0xD9, 0x64)) };
            var meterBox = new Border { Width = 3, Height = 14, Margin = new Thickness(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(1.5), Background = Glyphs.Solid(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), Child = micMeter, ToolTip = "Microphone level" };
            row.Children.Add(meterBox);
            pause = Round(pauseIcon, "Pause · " + RecShortcut.With("P"));
            layout = Round(new Image { Source = RecIcons.Layout(Glyphs.Solid(Ink)), Width = 16, Height = 16 }, "Layout · " + RecShortcut.With("1…5"));
            var stopSq = new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(2.5), Background = Brushes.White };
            stop = Round(stopSq, "Stop and save · " + RecShortcut.Record);
            stop.Background = Glyphs.Solid(Red);
            stop.MouseEnter += delegate { stop.Background = Glyphs.Solid(Color.FromRgb(0xFF, 0x5E, 0x55)); };
            stop.MouseLeave += delegate { stop.Background = Glyphs.Solid(Red); };
            pause.MouseLeftButtonUp += delegate { if (PauseClicked != null) PauseClicked(); };
            layout.MouseLeftButtonUp += delegate { if (LayoutClicked != null) LayoutClicked(); };
            stop.MouseLeftButtonUp += delegate { if (StopClicked != null) StopClicked(); };
            row.Children.Add(pause); row.Children.Add(layout); row.Children.Add(stop);
            var cap = Capsule(row, 19);
            cap.Padding = new Thickness(10, 5, 5, 5);
            cap.ToolTip = "Drag to move · double-click to put it back";
            ToolTipService.SetInitialShowDelay(cap, 1200);
            // drag anywhere but the buttons; the buttons keep their clicks
            cap.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (pause.IsMouseOver || layout.IsMouseOver || stop.IsMouseOver) return;
                e.Handled = true;
                if (e.ClickCount == 2) { Offset = new Vector(); Place(); if (Moved != null) Moved(Offset); return; }
                if (!Native.GetCursorPos(out grab)) return;
                grabOffset = Offset;
                dragging = cap.CaptureMouse();
            };
            cap.MouseMove += delegate
            {
                if (!dragging) return;
                POINT p;
                if (!Native.GetCursorPos(out p)) return;
                Offset = grabOffset + new Vector(p.X - grab.X, p.Y - grab.Y);
                Place();
            };
            MouseLeftButtonUp += delegate
            {
                if (!dragging) return;
                // where it was let go (the last move may not have arrived before the release)
                POINT up;
                if (Native.GetCursorPos(out up)) { Offset = grabOffset + new Vector(up.X - grab.X, up.Y - grab.Y); Place(); }
                dragging = false;
                cap.ReleaseMouseCapture();
                if (Moved != null) Moved(Offset);
            };
            cap.LostMouseCapture += delegate { dragging = false; };
            Content = new Border { Child = cap, Padding = new Thickness(20, 8, 20, 22) };
            SetPaused(false);
            Loaded += delegate { Place(); Pulse(); };
            SizeChanged += delegate { Place(); };
        }

        Border Round(UIElement child, string tip)
        {
            var b = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(3, 0, 0, 0), Cursor = Cursors.Hand, Child = child, ToolTip = tip, Background = Glyphs.Solid(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)) };
            if (child is FrameworkElement) { ((FrameworkElement)child).HorizontalAlignment = HorizontalAlignment.Center; ((FrameworkElement)child).VerticalAlignment = VerticalAlignment.Center; }
            b.MouseEnter += delegate { if (b != stop) b.Background = Glyphs.Solid(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)); };
            b.MouseLeave += delegate { if (b != stop) b.Background = Glyphs.Solid(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)); };
            return b;
        }

        void Pulse()
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            var a = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            dot.BeginAnimation(OpacityProperty, paused ? null : a);
        }

        public void SetPaused(bool p)
        {
            paused = p;
            pauseIcon.Source = p ? RecIcons.Play(Glyphs.Solid(Ink)) : RecIcons.Pause(Glyphs.Solid(Ink));
            pause.ToolTip = (p ? "Resume · " : "Pause · ") + RecShortcut.With("P");
            dot.Fill = Glyphs.Solid(p ? Color.FromRgb(0xFF, 0xB0, 0x20) : Red);
            if (IsLoaded) Pulse();
        }

        public void Update(TimeSpan t, double micPeak, bool micOn, bool stopping)
        {
            string s = t.TotalHours >= 1 ? ((int)t.TotalHours).ToString(CultureInfo.InvariantCulture) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00")
                : ((int)t.TotalMinutes).ToString(CultureInfo.InvariantCulture) + ":" + t.Seconds.ToString("00");
            time.Text = stopping ? "Saving…" : s;
            micMeter.Height = micOn ? Math.Round(14 * Math.Min(1, Math.Sqrt(Math.Max(0, micPeak)) * 1.15)) : 0;
            ((FrameworkElement)micMeter.Parent).Visibility = micOn ? Visibility.Visible : Visibility.Collapsed;
            pause.IsEnabled = layout.IsEnabled = stop.IsEnabled = !stopping;
            Opacity = stopping ? 0.7 : 1;
        }

        public void Place()
        {
            if (Anchor == null || Hwnd == IntPtr.Zero) return;
            Rect a = Anchor();
            double s = Scale, w = ActualWidth * s, h = ActualHeight * s;
            if (w <= 0 || h <= 0) return;
            double x = a.X - w / 2 + Offset.X, y = a.Y + Offset.Y;
            if (Bounds != null)
            {
                // the window is larger than the capsule (room for its shadow): keep the capsule itself on screen
                RECT b = Bounds();
                double l = 20 * s, t = 8 * s, r = 20 * s, btm = 22 * s;
                double nx = Math.Max(b.Left - l, Math.Min(b.Right - w + r, x)), ny = Math.Max(b.Top - t, Math.Min(b.Bottom - h + btm, y));
                Offset += new Vector(nx - x, ny - y);
                x = nx; y = ny;
            }
            PlacePx(x, y, w, h);
        }
    }
}
