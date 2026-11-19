using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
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
    /// <summary>Line icons for the recorder's controls (24 x 24 grid, 1.8 px strokes, round caps).</summary>
    internal static class RecIcons
    {
        static Pen P(Brush b, double w)
        {
            var p = new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            p.Freeze();
            return p;
        }

        static ImageSource Make(Brush b, Brush fill, params string[] paths)
        {
            var g = new DrawingGroup();
            g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
            foreach (string d in paths)
            {
                bool filled = d.StartsWith("F:");
                g.Children.Add(new GeometryDrawing(filled ? fill ?? b : null, filled ? null : P(b, 1.8), Geometry.Parse(filled ? d.Substring(2) : d)));
            }
            g.Freeze();
            var i = new DrawingImage(g);
            i.Freeze();
            return i;
        }

        public static ImageSource Screen(Brush b) { return Make(b, null, "M3.5 5.5H20.5V16.5H3.5Z", "M9 20H15M12 16.5V20"); }
        public static ImageSource Window(Brush b) { return Make(b, null, "M4 5H20V19H4Z", "M4 8.6H20", "F:M6.2 6.1A0.75 0.75 0 1 0 6.21 6.1Z"); }
        public static ImageSource Area(Brush b) { return Make(b, null, "M4 8V4H8", "M16 4H20V8", "M20 16V20H16", "M8 20H4V16", "M9 9H15V15H9Z"); }
        public static ImageSource Camera(Brush b, bool off)
        {
            var list = new List<string> { "M3.5 7.5H14.5V16.5H3.5Z", "M14.5 10.6L20.5 7.6V16.4L14.5 13.4" };
            if (off) list.Add("M3 3.5L21 20.5");
            return Make(b, null, list.ToArray());
        }
        public static ImageSource Mic(Brush b, bool off) { return QIcons.Mic(b, off); }
        public static ImageSource Speaker(Brush b, bool off) { return QIcons.Speaker(b, off ? 0 : 1, off); }
        public static ImageSource Layout(Brush b) { return Make(b, null, "M3.5 5H20.5V19H3.5Z", "M12.5 11.5H18V16.5H12.5Z"); }
        public static ImageSource More(Brush b)
        {
            return Make(b, b, "F:M6 10.6A1.4 1.4 0 1 0 6 13.4A1.4 1.4 0 1 0 6 10.6Z", "F:M12 10.6A1.4 1.4 0 1 0 12 13.4A1.4 1.4 0 1 0 12 10.6Z", "F:M18 10.6A1.4 1.4 0 1 0 18 13.4A1.4 1.4 0 1 0 18 10.6Z");
        }
        public static ImageSource Close(Brush b) { return Make(b, null, "M7 7L17 17M17 7L7 17"); }
        public static ImageSource Pause(Brush b) { return Make(b, b, "F:M7 5.5H10.2V18.5H7Z", "F:M13.8 5.5H17V18.5H13.8Z"); }
        public static ImageSource Play(Brush b) { return Make(b, b, "F:M8 5.5L18.5 12L8 18.5Z"); }
        public static ImageSource Stop(Brush b) { return Make(b, b, "F:M7 7H17V17H7Z"); }
        public static ImageSource Chevron(Brush b) { return Make(b, null, "M8 10L12 14L16 10"); }
        public static ImageSource Trash(Brush b) { return Make(b, null, "M5 7H19", "M10 7V5H14V7", "M7 7L8 19H16L17 7"); }
    }

    /// <summary>The recorder's windows: borderless, always on top, out of the Alt+Tab list, and invisible to
    /// screen capture (you see them; the video doesn't).</summary>
    internal class RecGlass : Window
    {
        public IntPtr Hwnd { get; private set; }
        readonly bool noActivate;

        public static readonly Color Ink = Color.FromRgb(0xEE, 0xF2, 0xFF), Dim = Color.FromRgb(0x8A, 0x96, 0xB8);
        public static readonly Color Surface = Color.FromArgb(0xF2, 0x15, 0x1A, 0x2B), Edge = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
        public static readonly Color Red = Color.FromRgb(0xFF, 0x45, 0x3A);

        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        const uint WDA_NONE = 0, WDA_EXCLUDEFROMCAPTURE = 0x11;

        /// <summary>Keeps a window out of screen recordings and screenshots (Windows 10 2004 and later).</summary>
        public static bool Exclude(IntPtr h, bool on)
        {
            if (h == IntPtr.Zero) return false;
            try { return SetWindowDisplayAffinity(h, on ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE); }
            catch (Exception) { return false; }
        }

        public RecGlass(bool noActivate)
        {
            this.noActivate = noActivate;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = !noActivate;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 12.5;
            Foreground = Glyphs.Solid(Ink);
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            UseLayoutRounding = true;
            SourceInitialized += delegate
            {
                Hwnd = new WindowInteropHelper(this).Handle;
                long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64();
                ex |= Native.WS_EX_TOOLWINDOW;
                if (noActivate) ex |= Native.WS_EX_NOACTIVATE;
                Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
                Exclude(Hwnd, true);
                if (noActivate) HwndSource.FromHwnd(Hwnd).AddHook(NoActivateHook);
            };
        }

        IntPtr NoActivateHook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return new IntPtr(Native.MA_NOACTIVATE); }
            return IntPtr.Zero;
        }

        /// <summary>The DIP-to-pixel scale of this window's screen.</summary>
        public double Scale
        {
            get
            {
                var src = PresentationSource.FromVisual(this);
                return src != null && src.CompositionTarget != null ? src.CompositionTarget.TransformToDevice.M11 : 1;
            }
        }

        /// <summary>Places the window in physical pixels (exact on any screen scale).</summary>
        public void PlacePx(double x, double y, double w, double h)
        {
            if (Hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(Hwnd, IntPtr.Zero, (int)Math.Round(x), (int)Math.Round(y), Math.Max(1, (int)Math.Round(w)), Math.Max(1, (int)Math.Round(h)), 0x10 /* no activate */ | 0x4 /* no z-order */);
        }

        public static Border Capsule(UIElement child, double radius)
        {
            return new Border
            {
                Child = child, CornerRadius = new CornerRadius(radius), Background = Glyphs.Solid(Surface),
                BorderBrush = Glyphs.Solid(Edge), BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.45, RenderingBias = RenderingBias.Performance }
            };
        }
    }

    /// <summary>
    /// The camera on the real screen, exactly where it lands in the video. You can drag it (it snaps to the edges,
    /// the margins and the centre lines), resize it from its edges and corners, scroll on it to zoom in on your
    /// face, drag with the right button to choose which part shows, and double-click to change its shape.
    /// Screen capture doesn't see it: the video gets the full-quality camera from the recorder instead.
    /// </summary>
    internal sealed class RecBubble : RecGlass
    {
        public Func<RECT> Area;                       // the recorded area on screen, physical pixels
        public Func<RecLayout> Get;
        public Action<RecLayout, bool> Set;           // layout changed (true = still dragging)
        public Action Interacted;

        const double Pad = 28;                         // room around the camera for its shadow (pixels)
        readonly Grid root = new Grid();
        readonly Border face = new Border(), ring = new Border(), shade = new Border();
        readonly ImageBrush brush = new ImageBrush { Stretch = Stretch.Fill };
        readonly Grid placeholder = new Grid();
        readonly TextBlock placeholderText = new TextBlock();
        readonly Canvas handles = new Canvas();
        readonly RecGuides guides;
        double px, py, pw, ph;                          // the camera's box on screen (pixels)
        double camW = 1280, camH = 720;                 // the camera picture's size (from the preview)
        string mode;                                    // null, "move", "pan", or a resize edge: "n","se",…
        POINT downAt;
        RecLayer downLayer;
        bool hover;

        public RecBubble(RecGuides guides) : base(true)
        {
            this.guides = guides;
            Title = "Camera";
            Content = root;
            shade.Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 7, Direction = 270, Opacity = 0.5, RenderingBias = RenderingBias.Performance };
            shade.Background = Brushes.Black;
            face.Background = brush;
            face.ClipToBounds = true;
            placeholder.Background = Glyphs.Solid(Color.FromRgb(0x1A, 0x20, 0x34));
            placeholderText.Foreground = Glyphs.Solid(Dim);
            placeholderText.TextWrapping = TextWrapping.Wrap;
            placeholderText.TextAlignment = TextAlignment.Center;
            placeholderText.FontSize = 11.5;
            placeholderText.Margin = new Thickness(14);
            placeholderText.VerticalAlignment = VerticalAlignment.Center;
            var ph2 = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            ph2.Children.Add(new Image { Source = RecIcons.Camera(Glyphs.Solid(Dim), false), Width = 26, Height = 26 });
            ph2.Children.Add(placeholderText);
            placeholder.Children.Add(ph2);
            face.Child = placeholder;
            root.Children.Add(shade);
            root.Children.Add(face);
            root.Children.Add(ring);
            root.Children.Add(handles);
            handles.IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.Linear);

            MouseEnter += delegate { hover = true; Refresh(); };
            MouseLeave += delegate { hover = false; if (mode == null) Cursor = null; Refresh(); };
            MouseMove += OnMove;
            MouseLeftButtonDown += OnDown;
            MouseRightButtonDown += OnRightDown;
            MouseLeftButtonUp += OnUp;
            MouseRightButtonUp += OnUp;
            LostMouseCapture += delegate { if (mode != null) End(); };
            MouseWheel += OnWheel;
        }

        // ------------------------------------------------------------------ showing

        /// <summary>Puts the bubble where the layout says and draws it (picture, shape, border, framing).</summary>
        public void Refresh()
        {
            if (Area == null || Get == null) return;
            RECT a = Area();
            RecLayout l = Get();
            double aw = a.Right - a.Left, ah = a.Bottom - a.Top;
            RecLayer c = l.Camera;
            px = a.Left + c.X * aw; py = a.Top + c.Y * ah; pw = c.W * aw; ph = c.H * ah;
            PlacePx(px - Pad, py - Pad, pw + 2 * Pad, ph + 2 * Pad);
            double s = Scale;
            double padDip = Pad / s, wd = pw / s, hd = ph / s;
            var m = new Thickness(padDip);
            face.Margin = shade.Margin = ring.Margin = m;
            handles.Margin = m;
            double r = Math.Max(0, Math.Min(0.5, c.Radius)) * Math.Min(wd, hd);
            face.CornerRadius = shade.CornerRadius = ring.CornerRadius = new CornerRadius(r);
            // the face's own clip keeps the picture inside the rounded shape
            face.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, wd), Math.Max(0, hd)), r, r);
            shade.Opacity = c.Shadow;
            double bw = c.Border * ah / s;
            uint bc = c.BorderColor;
            ring.BorderThickness = new Thickness(bw > 0.3 ? bw : 0);
            ring.BorderBrush = Glyphs.Solid(Color.FromArgb((byte)(bc >> 24), (byte)(bc >> 16), (byte)(bc >> 8), (byte)bc));
            Opacity = Math.Max(0.15, c.Opacity);
            DrawHandles(wd, hd, r);
        }

        /// <summary>The newest camera picture and what state the camera is in.</summary>
        public void Picture(BitmapSource bmp, int camState)
        {
            bool live = bmp != null && camState == RecCamState.Live;
            placeholder.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
            placeholderText.Text = RecCamState.Describe(camState) ?? "Starting the camera…";
            if (!live) { brush.ImageSource = null; return; }
            if (!ReferenceEquals(brush.ImageSource, bmp)) brush.ImageSource = bmp;
            RecLayout l = Get();
            RECT a = Area();
            camW = bmp.PixelWidth; camH = bmp.PixelHeight;
            // the same crop the recorder uses, for the box's real shape on screen
            var p = RecGeometry.Camera(l.Camera, Math.Max(1, a.Right - a.Left), Math.Max(1, a.Bottom - a.Top), camW, camH);
            brush.Viewbox = new Rect(p.U0, p.V0, Math.Max(0.001, p.U1 - p.U0), Math.Max(0.001, p.V1 - p.V0));
            brush.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
            brush.RelativeTransform = l.Camera.Mirror != 0 ? new ScaleTransform(-1, 1, 0.5, 0.5) : Transform.Identity;
        }

        void DrawHandles(double w, double h, double r)
        {
            handles.Children.Clear();
            if (!hover && mode == null) return;
            // four small corner marks on the box (a circle's box too): where to grab to resize
            var b = Glyphs.Solid(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
            foreach (var pt in new[] { new Point(0, 0), new Point(w, 0), new Point(0, h), new Point(w, h) })
            {
                var e = new Ellipse { Width = 9, Height = 9, Fill = b, Stroke = Glyphs.Solid(Color.FromArgb(0x80, 0, 0, 0)), StrokeThickness = 1 };
                Canvas.SetLeft(e, pt.X - 4.5);
                Canvas.SetTop(e, pt.Y - 4.5);
                handles.Children.Add(e);
            }
        }

        // ------------------------------------------------------------------ dragging, resizing, framing

        string HitEdge(POINT p)
        {
            double t = Math.Max(10, 7 * Scale);
            double x = p.X - px, y = p.Y - py;
            bool l = x < t, r = x > pw - t, top = y < t, bot = y > ph - t;
            if (x < -t || y < -t || x > pw + t || y > ph + t) return null;
            if (top && l) return "nw"; if (top && r) return "ne"; if (bot && l) return "sw"; if (bot && r) return "se";
            if (top) return "n"; if (bot) return "s"; if (l) return "w"; if (r) return "e";
            return "move";
        }

        static Cursor CursorFor(string e)
        {
            switch (e)
            {
                case "nw": case "se": return Cursors.SizeNWSE;
                case "ne": case "sw": return Cursors.SizeNESW;
                case "n": case "s": return Cursors.SizeNS;
                case "e": case "w": return Cursors.SizeWE;
                case "move": return Cursors.SizeAll;
                default: return null;
            }
        }

        static POINT Cursor0() { POINT p; Native.GetCursorPos(out p); return p; }

        void OnDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) { CycleShape(); e.Handled = true; return; }
            POINT p = Cursor0();
            string edge = HitEdge(p);
            if (edge == null) return;
            Begin(edge, p);
            e.Handled = true;
        }

        void OnRightDown(object sender, MouseButtonEventArgs e)
        {
            Begin("pan", Cursor0());
            Cursor = Cursors.Hand;
            e.Handled = true;
        }

        void Begin(string m, POINT p)
        {
            mode = m;
            downAt = p;
            downLayer = Get().Camera;
            CaptureMouse();
            if (Interacted != null) Interacted();
        }

        void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (mode == null) return;
            End();
            e.Handled = true;
        }

        void End()
        {
            mode = null;
            if (IsMouseCaptured) ReleaseMouseCapture();
            guides.Hide();
            RecLayout l = Get();
            l.Fast = 0;
            Set(l, false);
            Refresh();
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            POINT p = Cursor0();
            if (mode == null) { Cursor = CursorFor(HitEdge(p)); return; }
            RECT a = Area();
            double aw = a.Right - a.Left, ah = a.Bottom - a.Top;
            double dx = p.X - downAt.X, dy = p.Y - downAt.Y;
            RecLayout l = Get();
            RecLayer c = downLayer;
            bool snap = (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
            if (mode == "pan")
            {
                var pl = RecGeometry.Camera(c, aw, ah, camW, camH);
                double fu = (pl.U1 - pl.U0), fv = (pl.V1 - pl.V0);
                double mx = c.Mirror != 0 ? 1 : -1;
                c.PanX = (float)RecGeometry.Clamp(downLayer.PanX + mx * dx / Math.Max(1, c.W * aw) * fu, 0, 1);
                c.PanY = (float)RecGeometry.Clamp(downLayer.PanY - dy / Math.Max(1, c.H * ah) * fv, 0, 1);
            }
            else
            {
                double x0 = a.Left + c.X * aw, y0 = a.Top + c.Y * ah, w0 = c.W * aw, h0 = c.H * ah;
                double x = x0, y = y0, w = w0, h = h0;
                if (mode == "move") { x += dx; y += dy; }
                else
                {
                    if (mode.Contains("e")) w = w0 + dx;
                    if (mode.Contains("s")) h = h0 + dy;
                    if (mode.Contains("w")) { w = w0 - dx; x = x0 + dx; }
                    if (mode.Contains("n")) { h = h0 - dy; y = y0 + dy; }
                    bool lockAspect = c.Shape == RecShape.Circle || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                    double min = 64;
                    if (lockAspect)
                    {
                        double k = w0 / Math.Max(1, h0);
                        double size = mode == "n" || mode == "s" ? h : mode == "e" || mode == "w" ? w / k : Math.Max(w / k, h);
                        h = Math.Max(min, Math.Min(ah, size)); w = Math.Min(aw, h * k);
                        if (mode.Contains("w")) x = x0 + w0 - w;
                        if (mode.Contains("n")) y = y0 + h0 - h;
                        if (mode == "n" || mode == "s") x = x0 + (w0 - w) / 2;
                        if (mode == "e" || mode == "w") y = y0 + (h0 - h) / 2;
                    }
                    else
                    {
                        if (w < min) { if (mode.Contains("w")) x -= min - w; w = min; }
                        if (h < min) { if (mode.Contains("n")) y -= min - h; h = min; }
                        w = Math.Min(w, aw); h = Math.Min(h, ah);
                    }
                }
                var lines = new List<double[]>();
                if (snap && mode == "move") Snap(a, ref x, ref y, w, h, lines);
                // keep at least a part on the video
                x = RecGeometry.Clamp(x, a.Left - w * 0.5, a.Right - w * 0.5);
                y = RecGeometry.Clamp(y, a.Top - h * 0.5, a.Bottom - h * 0.5);
                c.X = (float)((x - a.Left) / aw); c.Y = (float)((y - a.Top) / ah);
                c.W = (float)(w / aw); c.H = (float)(h / ah);
                if (lines.Count > 0) guides.Show(a, lines); else guides.Hide();
            }
            l.Camera = c;
            l.Preset = RecPresets.Custom;
            l.Fast = 1;
            Set(l, true);
            Refresh();
        }

        /// <summary>Snaps a moving box to the area's edges, the standard margin and the centre lines.</summary>
        static void Snap(RECT a, ref double x, ref double y, double w, double h, List<double[]> lines)
        {
            double aw = a.Right - a.Left, ah = a.Bottom - a.Top, m = ah * 0.045, t = Math.Max(10, ah * 0.012);
            double[] xs = { a.Left, a.Left + m, a.Left + aw / 2 - w / 2, a.Right - m - w, a.Right - w };
            double[] xl = { a.Left, a.Left + m, a.Left + aw / 2, a.Right - m, a.Right };
            double[] ys = { a.Top, a.Top + m, a.Top + ah / 2 - h / 2, a.Bottom - m - h, a.Bottom - h };
            double[] yl = { a.Top, a.Top + m, a.Top + ah / 2, a.Bottom - m, a.Bottom };
            for (int i = 0; i < xs.Length; i++) if (Math.Abs(x - xs[i]) < t) { x = xs[i]; lines.Add(new[] { xl[i], a.Top, xl[i], a.Bottom }); break; }
            for (int i = 0; i < ys.Length; i++) if (Math.Abs(y - ys[i]) < t) { y = ys[i]; lines.Add(new[] { a.Left, yl[i], a.Right, yl[i] }); break; }
        }

        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            RecLayout l = Get();
            l.Camera.Zoom = (float)RecGeometry.Clamp(l.Camera.Zoom + e.Delta / 1200.0, 1, 3);
            l.Preset = RecPresets.Custom;
            Set(l, false);
            e.Handled = true;
        }

        void CycleShape()
        {
            RecLayout l = Get();
            RECT a = Area();
            double aw = a.Right - a.Left, ah = a.Bottom - a.Top;
            RecLayer c = l.Camera;
            int next = c.Shape == RecShape.Circle ? RecShape.Rounded : c.Shape == RecShape.Rounded ? RecShape.Rect : RecShape.Circle;
            RecLayerStyle.SetShape(ref c, next, aw, ah);
            l.Camera = c;
            l.Preset = RecPresets.Custom;
            Set(l, false);
            Refresh();
        }
    }

    /// <summary>Shape changes that keep the box sensible (a circle is made square around the same centre).</summary>
    internal static class RecLayerStyle
    {
        public static void SetShape(ref RecLayer c, int shape, double aw, double ah)
        {
            c.Shape = shape;
            c.Radius = shape == RecShape.Circle ? 0.5f : shape == RecShape.Rounded ? RecShape.RoundedRadius : 0;
            if (shape == RecShape.Circle)
            {
                double w = c.W * aw, h = c.H * ah, cx = c.X + c.W / 2, cy = c.Y + c.H / 2;
                double side = Math.Sqrt(w * h);
                side = Math.Min(side, Math.Min(aw, ah));
                c.W = (float)(side / aw); c.H = (float)(side / ah);
                c.X = (float)(cx - c.W / 2); c.Y = (float)(cy - c.H / 2);
            }
        }
    }

    /// <summary>Thin guide lines over the recorded area while the camera snaps into place (never recorded).</summary>
    internal sealed class RecGuides : RecGlass
    {
        readonly Canvas canvas = new Canvas();
        bool shownOnce;

        public RecGuides() : base(true)
        {
            Title = "Guides";
            Content = canvas;
            IsHitTestVisible = false;
            SourceInitialized += delegate
            {
                long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_TRANSPARENT | 0x80000 /* layered */;
                Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            };
        }

        public void Show(RECT a, List<double[]> lines)
        {
            if (!shownOnce) { shownOnce = true; base.Show(); }
            else if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
            PlacePx(a.Left, a.Top, a.Right - a.Left, a.Bottom - a.Top);
            double s = Scale;
            canvas.Children.Clear();
            var b = Glyphs.Solid(Glyphs.Alpha(Glyphs.Accent, 0.9));
            foreach (var ln in lines)
            {
                canvas.Children.Add(new Line
                {
                    X1 = (ln[0] - a.Left) / s, Y1 = (ln[1] - a.Top) / s, X2 = (ln[2] - a.Left) / s, Y2 = (ln[3] - a.Top) / s,
                    Stroke = b, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }
                });
            }
        }

        public new void Hide() { if (shownOnce && Visibility == Visibility.Visible) { canvas.Children.Clear(); Visibility = Visibility.Hidden; } }
    }

    /// <summary>3 · 2 · 1 in the middle of the recorded screen before the recording starts (never recorded).
    /// Clicks go through it to the app below (people often click into the app they're about to record);
    /// The record key or the pill's stop button cancels.</summary>
    internal sealed class RecCountdown : RecGlass
    {
        readonly TextBlock number = new TextBlock();
        readonly Border disc;
        readonly DispatcherTimer timer;
        int left;
        public event Action Done;

        public RecCountdown(RECT area, int seconds) : base(true)
        {
            Title = "Countdown";
            left = seconds;
            number.FontSize = 64;
            number.FontWeight = FontWeights.SemiBold;
            number.Foreground = Brushes.White;
            number.HorizontalAlignment = HorizontalAlignment.Center;
            number.VerticalAlignment = VerticalAlignment.Center;
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(number);
            stack.Children.Add(new TextBlock { Text = RecShortcut.Record + " to cancel", Foreground = Glyphs.Solid(Dim), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -4, 0, 0) });
            disc = new Border
            {
                Width = 150, Height = 150, CornerRadius = new CornerRadius(75), Background = Glyphs.Solid(Color.FromArgb(0xD8, 0x10, 0x14, 0x22)),
                BorderBrush = Glyphs.Solid(Edge), BorderThickness = new Thickness(1), Child = stack,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1)
            };
            Content = new Grid { Children = { disc } };
            IsHitTestVisible = false;
            SourceInitialized += delegate
            {
                long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_TRANSPARENT | 0x80000 /* layered */;
                Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            };
            Loaded += delegate
            {
                double s = Scale, w = 180 * s, h = 180 * s;
                PlacePx((area.Left + area.Right) / 2.0 - w / 2, (area.Top + area.Bottom) / 2.0 - h / 2, w, h);
            };
            Width = 180; Height = 180;
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += delegate
            {
                left--;
                if (left <= 0) { Stop(); if (Done != null) Done(); return; }
                Pop();
            };
        }

        public void Begin()
        {
            Show();
            Pop();
            timer.Start();
        }

        void Pop()
        {
            number.Text = left.ToString(CultureInfo.InvariantCulture);
            if (!SystemParameters.ClientAreaAnimation) return;
            var sc = (ScaleTransform)disc.RenderTransform;
            var ease = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut };
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            number.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(180)));
        }

        public void Stop()
        {
            timer.Stop();
            try { Close(); } catch (Exception) { }
        }
    }

    /// <summary>A still picture of part of the screen (for the layout editor's background). Windows that are kept
    /// out of capture, like the recorder's own, don't show in it.</summary>
    internal static class RecShot
    {
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

        public static BitmapSource Take(RECT r, int maxW)
        {
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return null;
            IntPtr screen = Native.GetDC(IntPtr.Zero), mem = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                mem = CreateCompatibleDC(screen);
                bmp = CreateCompatibleBitmap(screen, w, h);
                old = SelectObject(mem, bmp);
                BitBlt(mem, 0, 0, w, h, screen, r.Left, r.Top, 0x00CC0020 | 0x40000000 /* SRCCOPY | CAPTUREBLT */);
                SelectObject(mem, old);
                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                if (w > maxW)
                {
                    double k = (double)maxW / w;
                    src = new TransformedBitmap(src, new ScaleTransform(k, k));
                }
                src.Freeze();
                return src;
            }
            catch (Exception ex) { Program.Log(ex); return null; }
            finally
            {
                if (bmp != IntPtr.Zero) Native.DeleteObject(bmp);
                if (mem != IntPtr.Zero) DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    /// <summary>The Windows folder chooser (the modern one, as in File Explorer).</summary>
    internal static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialogCo { }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
            void SetOptions(uint fos);
            uint GetOptions();
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(); void GetCurrentSelection(); void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel();
            IShellItem GetResult();
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(); void GetParent();
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint sigdn);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern IShellItem SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid);

        /// <summary>The chosen folder, or null when cancelled.</summary>
        public static string Pick(IntPtr owner, string title, string start)
        {
            try
            {
                var d = (IFileOpenDialog)new FileOpenDialogCo();
                d.SetOptions(d.GetOptions() | 0x20 /* pick folders */ | 0x40 /* file system only */);
                d.SetTitle(title);
                d.SetOkButtonLabel("Choose");
                if (!string.IsNullOrEmpty(start) && System.IO.Directory.Exists(start))
                {
                    try { d.SetFolder(SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID)); } catch (Exception) { }
                }
                if (d.Show(owner) != 0) return null;
                return d.GetResult().GetDisplayName(0x80058000 /* file system path */);
            }
            catch (Exception ex) { Program.Log(ex); return null; }
        }
    }
}

namespace Bontot
{
    /// <summary>
    /// Choose the window to record by pointing at it: the window under the pointer lights up in the accent colour
    /// with its app's name, everything else dims; a click takes it, Esc or a right-click leaves. Only windows the
    /// recorder can take (the ones it was given) light up. Covers every display.
    /// </summary>
    internal sealed class WindowPicker : RecGlass
    {
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmRect(IntPtr h, int attr, out RECT r, int size);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

        readonly Dictionary<IntPtr, Tuple<string, ImageSource>> pickable;
        readonly Canvas canvas = new Canvas();
        readonly System.Windows.Shapes.Path shade;
        readonly Border frame, label;
        readonly TextBlock labelText;
        readonly Image labelIcon;
        readonly Border hint;
        readonly RECT hintScreen;
        readonly DispatcherTimer timer;
        readonly uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        int vx, vy;
        IntPtr over;
        RECT overRect;
        bool finished;

        public event Action<IntPtr> Done;    // IntPtr.Zero: cancelled

        public WindowPicker(Dictionary<IntPtr, Tuple<string, ImageSource>> pickable, RECT hintOn) : base(false)
        {
            this.pickable = pickable;
            hintScreen = hintOn;
            Title = "Choose the window to record";
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));   // catches the mouse everywhere
            shade = new System.Windows.Shapes.Path { Fill = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), IsHitTestVisible = false };
            Color ac = Glyphs.Accent;
            frame = new Border
            {
                BorderBrush = Glyphs.Solid(ac), BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(0x1C, ac.R, ac.G, ac.B)),
                Visibility = Visibility.Collapsed, IsHitTestVisible = false
            };
            labelIcon = new Image { Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            labelText = new TextBlock { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520, TextTrimming = TextTrimming.CharacterEllipsis };
            var lrow = new StackPanel { Orientation = Orientation.Horizontal };
            lrow.Children.Add(labelIcon);
            lrow.Children.Add(labelText);
            label = Capsule(lrow, 12);
            label.Padding = new Thickness(12, 7, 14, 7);
            label.Visibility = Visibility.Collapsed;
            label.IsHitTestVisible = false;
            var htext = new TextBlock { Text = "Click a window to record it  ·  Esc to cancel", Foreground = Brushes.White, FontSize = 14 };
            hint = Capsule(htext, 18);
            hint.Padding = new Thickness(18, 9, 18, 9);
            hint.IsHitTestVisible = false;
            canvas.Children.Add(shade);
            canvas.Children.Add(frame);
            canvas.Children.Add(label);
            canvas.Children.Add(hint);
            Content = canvas;

            Loaded += delegate
            {
                vx = GetSystemMetrics(76); vy = GetSystemMetrics(77);
                PlacePx(vx, vy, GetSystemMetrics(78), GetSystemMetrics(79));
                Activate();
                Focus();
                Dispatcher.BeginInvoke(new Action(Update), DispatcherPriority.Loaded);
            };
            timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += delegate { Update(); };
            timer.Start();
            MouseLeftButtonUp += delegate { Update(); if (over != IntPtr.Zero) Finish(over); };
            MouseRightButtonUp += delegate { Finish(IntPtr.Zero); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Finish(IntPtr.Zero); };
            Deactivated += delegate { Finish(IntPtr.Zero); };
        }

        /// <summary>The window under the pointer, front to back (this app's own windows skipped): a pickable one,
        /// or nothing when something else is in front there.</summary>
        IntPtr Under(POINT p, out RECT bounds)
        {
            bounds = new RECT();
            for (IntPtr h = Native.GetWindow(Hwnd, 0 /* GW_HWNDFIRST */); h != IntPtr.Zero; h = Native.GetWindow(h, 2 /* GW_HWNDNEXT */))
            {
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) continue;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == me) continue;
                int cloaked;
                if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) continue;
                RECT r;
                if (DwmRect(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out r, Marshal.SizeOf(typeof(RECT))) != 0) continue;
                if (r.Right - r.Left < 2 || r.Bottom - r.Top < 2) continue;
                if (p.X < r.Left || p.X >= r.Right || p.Y < r.Top || p.Y >= r.Bottom) continue;
                if (!pickable.ContainsKey(h)) return IntPtr.Zero;
                bounds = r;
                return h;
            }
            return IntPtr.Zero;
        }

        void Update()
        {
            if (finished || Hwnd == IntPtr.Zero || ActualWidth <= 0) return;
            double s = Scale;
            POINT p;
            Native.GetCursorPos(out p);
            RECT r;
            IntPtr h = Under(p, out r);
            Rect full = new Rect(0, 0, ActualWidth, ActualHeight);
            if (h == IntPtr.Zero)
            {
                if (over != IntPtr.Zero || shade.Data == null)
                {
                    over = IntPtr.Zero;
                    frame.Visibility = label.Visibility = Visibility.Collapsed;
                    shade.Data = new RectangleGeometry(full);
                }
                Cursor = Cursors.Arrow;
            }
            else
            {
                if (h != over || !r.Equals(overRect))
                {
                    over = h; overRect = r;
                    Rect w = new Rect((r.Left - vx) / s, (r.Top - vy) / s, (r.Right - r.Left) / s, (r.Bottom - r.Top) / s);
                    var g = new GeometryGroup { FillRule = FillRule.EvenOdd };
                    g.Children.Add(new RectangleGeometry(full));
                    g.Children.Add(new RectangleGeometry(w, 8, 8));
                    shade.Data = g;
                    Canvas.SetLeft(frame, w.X - 1.5); Canvas.SetTop(frame, w.Y - 1.5);
                    frame.Width = w.Width + 3; frame.Height = w.Height + 3;
                    var info = pickable[h];
                    labelText.Text = info.Item1;
                    labelIcon.Source = info.Item2;
                    labelIcon.Visibility = info.Item2 != null ? Visibility.Visible : Visibility.Collapsed;
                    label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Size ls = label.DesiredSize;
                    Canvas.SetLeft(label, w.X + (w.Width - ls.Width) / 2);
                    Canvas.SetTop(label, Math.Max(8, w.Y + Math.Min(w.Height * 0.5, 72) - ls.Height / 2));
                    frame.Visibility = label.Visibility = Visibility.Visible;
                }
                Cursor = Cursors.Hand;
            }
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(hint, ((hintScreen.Left + hintScreen.Right) / 2.0 - vx) / s - hint.DesiredSize.Width / 2);
            Canvas.SetTop(hint, (hintScreen.Bottom - vy) / s - hint.DesiredSize.Height - 150);
        }

        void Finish(IntPtr h)
        {
            if (finished) return;
            finished = true;
            timer.Stop();
            Close();
            if (Done != null) Done(h);
        }
    }
}
