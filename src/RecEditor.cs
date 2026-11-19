using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Bontot
{
    /// <summary>
    /// The layout editor: the whole video in small, with the screen (a still picture of it) and the live camera.
    /// Click either one to select it, drag to move, drag its edges or corners to resize (Shift keeps the shape,
    /// Alt turns off snapping), scroll to zoom in, drag with the right button to choose which part shows, and
    /// double-click to change its shape. Every change goes to the video at once, also while recording.
    /// </summary>
    internal sealed class RecEditor : RecGlass
    {
        public Func<RecLayout> Get;
        public Action<RecLayout, bool> Set;
        public Action<int> Preset;
        public Action SaveCustom;

        const double MaxW = 660, MaxH = 372;
        double sw, sh;                                   // the stage in DIPs (the video's shape)
        readonly Canvas stage = new Canvas { ClipToBounds = true };
        readonly Border bg = new Border();
        readonly Border scrShade = new Border(), scrBox = new Border(), camShade = new Border(), camBox = new Border();
        readonly ImageBrush scrBrush = new ImageBrush { Stretch = Stretch.Fill }, camBrush = new ImageBrush { Stretch = Stretch.Fill };
        readonly Canvas adorn = new Canvas { IsHitTestVisible = false };
        readonly TextBlock selName = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), MinWidth = 52 };
        readonly StackPanel presets = new StackPanel { Orientation = Orientation.Horizontal }, layerTools = new StackPanel { Orientation = Orientation.Horizontal };
        readonly StackPanel colors = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        BitmapSource shot, cam;
        int sel = 1;                                     // 0 the screen, 1 the camera
        string mode;
        Point downAt;
        RecLayer downLayer;

        static readonly Brush ChipOn = Glyphs.Solid(Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF)), ChipOff = Glyphs.Solid(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));

        public RecEditor(float aspect) : base(false)
        {
            Title = "Layout";
            SizeToContent = SizeToContent.WidthAndHeight;
            if (aspect < 0.2f || aspect > 6f) aspect = 16f / 9f;
            sw = MaxW; sh = sw / aspect;
            if (sh > MaxH) { sh = MaxH; sw = sh * aspect; }
            sw = Math.Round(sw); sh = Math.Round(sh);

            // title
            var head = new DockPanel { Margin = new Thickness(2, 0, 0, 10) };
            var done = Chip("Done", true, delegate { Close(); });
            done.Padding = new Thickness(16, 5, 16, 5);
            DockPanel.SetDock(done, System.Windows.Controls.Dock.Right);
            head.Children.Add(done);
            var titles = new StackPanel();
            titles.Children.Add(new TextBlock { Text = "Layout", FontSize = 15, FontWeight = FontWeights.SemiBold });
            titles.Children.Add(new TextBlock
            {
                Text = "Drag to move · edges to resize (Shift keeps the shape, Alt no snapping) · scroll to zoom · right-drag to frame · double-click for the shape",
                Foreground = Glyphs.Solid(Dim), FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = sw - 90
            });
            head.Children.Add(titles);

            // the stage
            stage.Width = sw; stage.Height = sh;
            bg.Width = sw; bg.Height = sh;
            stage.Children.Add(bg);
            foreach (var s in new[] { scrShade, camShade })
            {
                s.Background = Brushes.Black;
                s.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = 0.55, RenderingBias = RenderingBias.Performance };
                s.IsHitTestVisible = false;
            }
            scrBox.Background = scrBrush;
            camBox.Background = camBrush;
            scrBox.IsHitTestVisible = camBox.IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(scrBox, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(camBox, BitmapScalingMode.Linear);
            stage.Children.Add(scrShade); stage.Children.Add(scrBox);
            stage.Children.Add(camShade); stage.Children.Add(camBox);
            stage.Children.Add(adorn);
            stage.Background = Brushes.Transparent;
            var frame = new Border
            {
                Child = stage, CornerRadius = new CornerRadius(6), BorderBrush = Glyphs.Solid(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center, ClipToBounds = true
            };
            frame.Clip = null;

            // presets, then the selected layer's look, then the background
            var tools1 = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var save = Chip("Save as custom", false, delegate { if (SaveCustom != null) SaveCustom(); });
            DockPanel.SetDock(save, System.Windows.Controls.Dock.Right);
            tools1.Children.Add(save);
            tools1.Children.Add(presets);
            var tools2 = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(colors, System.Windows.Controls.Dock.Right);
            tools2.Children.Add(colors);
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(selName);
            left.Children.Add(layerTools);
            tools2.Children.Add(left);

            var body = new StackPanel { Width = sw };
            body.Children.Add(head);
            body.Children.Add(frame);
            body.Children.Add(tools1);
            body.Children.Add(tools2);
            var cap = Capsule(body, 18);
            cap.Padding = new Thickness(16, 14, 16, 14);
            Content = new Border { Child = cap, Padding = new Thickness(26, 18, 26, 32) };

            stage.MouseLeftButtonDown += OnDown;
            stage.MouseRightButtonDown += OnRightDown;
            stage.MouseMove += OnMove;
            stage.MouseLeftButtonUp += OnUp;
            stage.MouseRightButtonUp += OnUp;
            stage.LostMouseCapture += delegate { if (mode != null) End(); };
            stage.MouseWheel += OnWheel;
            KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.Key == Key.Escape || e.Key == Key.Enter) { e.Handled = true; Close(); }
                else if (e.Key == Key.Tab) { e.Handled = true; sel = 1 - sel; Refresh(); }
            };
        }

        // ------------------------------------------------------------------ pictures

        /// <summary>A still picture of what is recorded (the screen layer's stand-in).</summary>
        public void Screenshot(BitmapSource b) { shot = b; scrBrush.ImageSource = b; Refresh(); }

        /// <summary>The newest camera picture (the same bitmap keeps updating in place).</summary>
        public void Picture(BitmapSource b)
        {
            bool resized = cam == null || b == null || cam.PixelWidth != b.PixelWidth || cam.PixelHeight != b.PixelHeight;
            if (!ReferenceEquals(cam, b)) { cam = b; camBrush.ImageSource = b; }
            if (resized) Refresh();
        }

        // ------------------------------------------------------------------ drawing

        public void Refresh()
        {
            if (Get == null) return;
            RecLayout l = Get();
            bg.Background = Glyphs.Solid(Argb(l.Background));
            double srcW = shot != null ? shot.PixelWidth : sw, srcH = shot != null ? shot.PixelHeight : sh;
            var ps = RecGeometry.Screen(l.Screen, sw, sh, srcW, srcH, false);
            Place(scrBox, scrShade, ps, l.Screen, scrBrush, false);
            double cw = cam != null ? cam.PixelWidth : 1280, ch = cam != null ? cam.PixelHeight : 720;
            var pc = RecGeometry.Camera(l.Camera, sw, sh, cw, ch);
            Place(camBox, camShade, pc, l.Camera, camBrush, l.Camera.Mirror != 0);
            camBox.Background = cam != null ? (Brush)camBrush : Glyphs.Solid(Color.FromRgb(0x2A, 0x31, 0x48));
            DrawAdorner(l);
            BuildTools(l);
        }

        void Place(Border box, Border shade, RecGeometry.Placed p, RecLayer layer, ImageBrush brush, bool mirror)
        {
            bool show = !p.Empty && layer.Opacity > 0.01f;
            box.Visibility = shade.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            foreach (var b in new[] { box, shade })
            {
                Canvas.SetLeft(b, p.X); Canvas.SetTop(b, p.Y);
                b.Width = p.W; b.Height = p.H;
                b.CornerRadius = new CornerRadius(p.Radius);
            }
            box.Clip = new RectangleGeometry(new Rect(0, 0, p.W, p.H), p.Radius, p.Radius);
            brush.Viewbox = new Rect(p.U0, p.V0, Math.Max(0.001, p.U1 - p.U0), Math.Max(0.001, p.V1 - p.V0));
            brush.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
            brush.RelativeTransform = mirror ? new ScaleTransform(-1, 1, 0.5, 0.5) : Transform.Identity;
            box.Opacity = layer.Opacity;
            shade.Opacity = layer.Shadow * layer.Opacity;
            double bw = layer.Border * sh;
            box.BorderThickness = new Thickness(bw > 0.2 ? Math.Max(1, bw) : 0);
            box.BorderBrush = Glyphs.Solid(Argb(layer.BorderColor));
        }

        static Color Argb(uint c) { return Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c); }

        Rect BoxOf(RecLayer l) { return new Rect(l.X * sw, l.Y * sh, Math.Max(0, l.W * sw), Math.Max(0, l.H * sh)); }

        RecLayer Selected(RecLayout l) { return sel == 0 ? l.Screen : l.Camera; }

        void DrawAdorner(RecLayout l)
        {
            adorn.Children.Clear();
            Rect r = BoxOf(Selected(l));
            var accent = Glyphs.Solid(Glyphs.Accent);
            var line = new Rectangle { Width = r.Width, Height = r.Height, Stroke = accent, StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 4, 3 } };
            Canvas.SetLeft(line, r.X); Canvas.SetTop(line, r.Y);
            adorn.Children.Add(line);
            foreach (var pt in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight, new Point(r.X + r.Width / 2, r.Y), new Point(r.X + r.Width / 2, r.Bottom), new Point(r.X, r.Y + r.Height / 2), new Point(r.Right, r.Y + r.Height / 2) })
            {
                var h = new Rectangle { Width = 7, Height = 7, Fill = Brushes.White, Stroke = accent, StrokeThickness = 1, RadiusX = 1.5, RadiusY = 1.5 };
                Canvas.SetLeft(h, pt.X - 3.5); Canvas.SetTop(h, pt.Y - 3.5);
                adorn.Children.Add(h);
            }
        }

        void Guides(List<double[]> lines)
        {
            var b = Glyphs.Solid(Glyphs.Alpha(Glyphs.Accent, 0.85));
            foreach (var ln in lines)
                adorn.Children.Add(new Line { X1 = ln[0], Y1 = ln[1], X2 = ln[2], Y2 = ln[3], Stroke = b, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 } });
        }

        // ------------------------------------------------------------------ the tool rows

        Border Chip(string text, bool on, Action click)
        {
            var t = new TextBlock { Text = text, FontSize = 11.5, Foreground = Glyphs.Solid(on ? Ink : Dim) };
            var b = new Border { Child = t, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 5, 0), CornerRadius = new CornerRadius(8), Background = on ? ChipOn : ChipOff, Cursor = Cursors.Hand };
            b.MouseEnter += delegate { if (!on) b.Background = Glyphs.Solid(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)); t.Foreground = Glyphs.Solid(Ink); };
            b.MouseLeave += delegate { b.Background = on ? ChipOn : ChipOff; t.Foreground = Glyphs.Solid(on ? Ink : Dim); };
            b.MouseLeftButtonUp += delegate(object o, MouseButtonEventArgs e) { e.Handled = true; if (click != null) click(); };
            return b;
        }

        void BuildTools(RecLayout l)
        {
            presets.Children.Clear();
            for (int i = 0; i < RecPresets.Count; i++)
            {
                int p = i;
                var c = Chip(RecPresets.Names[i], l.Preset == i, delegate { if (Preset != null) Preset(p); });
                c.ToolTip = RecPresets.Hints[i] + " · " + RecShortcut.With((i + 1).ToString());
                presets.Children.Add(c);
            }

            layerTools.Children.Clear();
            RecLayer x = Selected(l);
            selName.Text = sel == 0 ? "Screen" : "Camera";
            int[] shapes = sel == 0 ? new[] { RecShape.Rect, RecShape.Rounded } : new[] { RecShape.Circle, RecShape.Rounded, RecShape.Rect };
            foreach (int s in shapes)
            {
                int shape = s;
                layerTools.Children.Add(Chip(RecShape.Name(s), x.Shape == s, delegate { Change(delegate(ref RecLayer y) { SetShape(ref y, shape); }); }));
            }
            layerTools.Children.Add(Gap());
            int border = RecBorder.Of(x);
            string[] bn = { "No border", "Border", "Accent border" };
            layerTools.Children.Add(Chip(bn[border], border != RecBorder.Off, delegate
            {
                int next = (border + 1) % 3;
                Change(delegate(ref RecLayer y) { y.Border = RecBorder.Width(next); y.BorderColor = RecBorder.Color(next, AccentArgb); });
            }));
            layerTools.Children.Add(Chip("Shadow", x.Shadow > 0.01f, delegate { Change(delegate(ref RecLayer y) { y.Shadow = y.Shadow > 0.01f ? 0 : (sel == 0 ? 0.8f : 1); }); }));
            if (sel == 1) layerTools.Children.Add(Chip("Mirror", x.Mirror != 0, delegate { Change(delegate(ref RecLayer y) { y.Mirror = y.Mirror != 0 ? 0 : 1; }); }));
            if (x.Zoom > 1.01f || Math.Abs(x.PanX - 0.5f) > 0.01f || Math.Abs(x.PanY - 0.5f) > 0.01f)
                layerTools.Children.Add(Chip("Reset zoom", false, delegate { Change(delegate(ref RecLayer y) { y.Zoom = 1; y.PanX = 0.5f; y.PanY = 0.5f; }); }));

            colors.Children.Clear();
            string[] names = { "Midnight", "Black", "Graphite", "Accent", "White" };
            uint[] values = { RecPresets.DefaultBackground, 0xFF000000, 0xFF2A2D34, 0xFF000000 | (AccentArgb & 0xFFFFFF), 0xFFF4F5F7 };
            for (int i = 0; i < values.Length; i++)
            {
                uint v = values[i];
                bool on = l.Background == v;
                var dot = new Border
                {
                    Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(4, 0, 0, 0), Background = Glyphs.Solid(Argb(v)), Cursor = Cursors.Hand,
                    BorderBrush = Glyphs.Solid(on ? Glyphs.Accent : Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(on ? 2 : 1), ToolTip = names[i] + " background"
                };
                dot.MouseLeftButtonUp += delegate { RecLayout m = Get(); m.Background = v; Set(m, false); };
                colors.Children.Add(dot);
            }
        }

        static UIElement Gap() { return new Border { Width = 1, Height = 16, Margin = new Thickness(4, 0, 9, 0), Background = Glyphs.Solid(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)) }; }

        static uint AccentArgb { get { Color c = Glyphs.Accent; return 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B; } }

        delegate void LayerEdit(ref RecLayer y);

        void Change(LayerEdit edit)
        {
            RecLayout l = Get();
            RecLayer y = Selected(l);
            edit(ref y);
            if (sel == 0) l.Screen = y; else l.Camera = y;
            l.Preset = RecPresets.Custom;
            Set(l, false);
        }

        void SetShape(ref RecLayer y, int shape)
        {
            if (sel == 1) { RecLayerStyle.SetShape(ref y, shape, sw, sh); return; }
            y.Shape = shape;
            y.Radius = shape == RecShape.Rounded ? 0.03f : 0;
        }

        // ------------------------------------------------------------------ mouse

        string HitEdge(Rect r, Point p)
        {
            const double t = 7;
            if (p.X < r.X - t || p.Y < r.Y - t || p.X > r.Right + t || p.Y > r.Bottom + t) return null;
            bool l = p.X < r.X + t, rt = p.X > r.Right - t, top = p.Y < r.Y + t, bot = p.Y > r.Bottom - t;
            if (top && l) return "nw"; if (top && rt) return "ne"; if (bot && l) return "sw"; if (bot && rt) return "se";
            if (top) return "n"; if (bot) return "s"; if (l) return "w"; if (rt) return "e";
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

        /// <summary>Which layer is under the point: the selected one's edges first, then the camera (on top), then the screen.</summary>
        int Pick(RecLayout l, Point p, out string edge)
        {
            edge = HitEdge(BoxOf(Selected(l)), p);
            if (edge != null && edge != "move") return sel;
            string e;
            if (l.Camera.Opacity > 0.01f && (e = HitEdge(BoxOf(l.Camera), p)) != null) { edge = e; return 1; }
            if (l.Screen.Opacity > 0.01f && (e = HitEdge(BoxOf(l.Screen), p)) != null) { edge = e; return 0; }
            edge = null;
            return -1;
        }

        /// <summary>The pointer in DIPs from the screen's origin: drags measured this way don't care if the window moves.</summary>
        Point Pointer()
        {
            POINT c;
            Native.GetCursorPos(out c);
            double s = Scale;
            return new Point(c.X / s, c.Y / s);
        }

        void OnDown(object sender, MouseButtonEventArgs e)
        {
            RecLayout l = Get();
            Point p = e.GetPosition(stage);
            string edge;
            int which = Pick(l, p, out edge);
            if (which < 0) return;
            if (which != sel) { sel = which; Refresh(); }
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                RecLayer x = Selected(l);
                int next = sel == 0 ? (x.Shape == RecShape.Rounded ? RecShape.Rect : RecShape.Rounded)
                    : x.Shape == RecShape.Circle ? RecShape.Rounded : x.Shape == RecShape.Rounded ? RecShape.Rect : RecShape.Circle;
                Change(delegate(ref RecLayer y) { SetShape(ref y, next); });
                return;
            }
            Begin(edge, p);
        }

        void OnRightDown(object sender, MouseButtonEventArgs e)
        {
            RecLayout l = Get();
            Point p = e.GetPosition(stage);
            string edge;
            int which = Pick(l, p, out edge);
            if (which < 0) return;
            if (which != sel) { sel = which; Refresh(); }
            Begin("pan", p);
            stage.Cursor = Cursors.Hand;
            e.Handled = true;
        }

        void Begin(string m, Point p)
        {
            mode = m;
            downAt = Pointer();
            downLayer = Selected(Get());
            stage.CaptureMouse();
        }

        void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (mode == null) return;
            e.Handled = true;
            End();
        }

        void End()
        {
            mode = null;
            if (stage.IsMouseCaptured) stage.ReleaseMouseCapture();
            stage.Cursor = null;
            RecLayout l = Get();
            l.Fast = 0;
            Set(l, false);
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            Point p = e.GetPosition(stage);
            if (mode == null)
            {
                RecLayout cur = Get();
                string edge;
                stage.Cursor = Pick(cur, p, out edge) >= 0 ? CursorFor(edge) : null;
                return;
            }
            RecLayout l = Get();
            RecLayer c = downLayer;
            Point now = Pointer();
            double dx = now.X - downAt.X, dy = now.Y - downAt.Y;
            var lines = new List<double[]>();
            if (mode == "pan")
            {
                // dragging the picture: it follows the pointer (the pan point moves the other way)
                double fu, fv;
                if (sel == 1)
                {
                    var pl = RecGeometry.Camera(c, sw, sh, cam != null ? cam.PixelWidth : 1280, cam != null ? cam.PixelHeight : 720);
                    fu = pl.U1 - pl.U0; fv = pl.V1 - pl.V0;
                }
                else { fu = fv = 1 / Math.Max(1, c.Zoom); }
                double mx = sel == 1 && c.Mirror != 0 ? 1 : -1;
                c.PanX = (float)RecGeometry.Clamp(downLayer.PanX + mx * dx / Math.Max(1, c.W * sw) * fu, 0, 1);
                c.PanY = (float)RecGeometry.Clamp(downLayer.PanY - dy / Math.Max(1, c.H * sh) * fv, 0, 1);
            }
            else
            {
                double x0 = c.X * sw, y0 = c.Y * sh, w0 = c.W * sw, h0 = c.H * sh;
                double x = x0, y = y0, w = w0, h = h0;
                bool snap = (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
                if (mode == "move")
                {
                    x += dx; y += dy;
                    if (snap) Snap(ref x, ref y, w, h, lines);
                }
                else
                {
                    if (mode.Contains("e")) w = w0 + dx;
                    if (mode.Contains("s")) h = h0 + dy;
                    if (mode.Contains("w")) { w = w0 - dx; x = x0 + dx; }
                    if (mode.Contains("n")) { h = h0 - dy; y = y0 + dy; }
                    bool lockAspect = (sel == 1 && c.Shape == RecShape.Circle) || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                    double min = 24;
                    if (lockAspect)
                    {
                        double k = w0 / Math.Max(1, h0);
                        double size = mode == "n" || mode == "s" ? h : mode == "e" || mode == "w" ? w / k : Math.Max(w / k, h);
                        h = Math.Max(min, Math.Min(sh, size)); w = Math.Min(sw, h * k);
                        if (mode.Contains("w")) x = x0 + w0 - w;
                        if (mode.Contains("n")) y = y0 + h0 - h;
                        if (mode == "n" || mode == "s") x = x0 + (w0 - w) / 2;
                        if (mode == "e" || mode == "w") y = y0 + (h0 - h) / 2;
                    }
                    else
                    {
                        if (snap) SnapEdges(ref x, ref y, ref w, ref h, lines);
                        if (w < min) { if (mode.Contains("w")) x -= min - w; w = min; }
                        if (h < min) { if (mode.Contains("n")) y -= min - h; h = min; }
                        w = Math.Min(w, sw); h = Math.Min(h, sh);
                    }
                }
                x = RecGeometry.Clamp(x, -w * 0.5, sw - w * 0.5);
                y = RecGeometry.Clamp(y, -h * 0.5, sh - h * 0.5);
                c.X = (float)(x / sw); c.Y = (float)(y / sh); c.W = (float)(w / sw); c.H = (float)(h / sh);
            }
            if (sel == 0) l.Screen = c; else l.Camera = c;
            l.Preset = RecPresets.Custom;
            l.Fast = 1;
            Set(l, true);
            Guides(lines);
        }

        /// <summary>Lines a moving box can snap to: the video's edges, the standard margin, its centre lines, and
        /// the other layer's edges (so the camera lines up with the screen in a split).</summary>
        void Targets(out List<double> xs, out List<double> ys)
        {
            double m = sh * 0.045;
            xs = new List<double> { 0, m, sw / 2, sw - m, sw };
            ys = new List<double> { 0, m, sh / 2, sh - m, sh };
            RecLayout l = Get();
            RecLayer o = sel == 0 ? l.Camera : l.Screen;
            if (o.Opacity > 0.01f && !(o.X <= 0.002f && o.Y <= 0.002f && o.W >= 0.996f && o.H >= 0.996f))
            {
                Rect r = BoxOf(o);
                xs.Add(r.Left); xs.Add(r.Right); ys.Add(r.Top); ys.Add(r.Bottom);
            }
        }

        void Snap(ref double x, ref double y, double w, double h, List<double[]> lines)
        {
            List<double> xs, ys;
            Targets(out xs, out ys);
            const double t = 6;
            double bestX = t, bestY = t, sx = x, sy = y, lx = double.NaN, ly = double.NaN;
            foreach (double v in xs)
                foreach (double edge in new[] { x, x + w / 2, x + w })
                    if (Math.Abs(edge - v) < bestX) { bestX = Math.Abs(edge - v); sx = x + v - edge; lx = v; }
            foreach (double v in ys)
                foreach (double edge in new[] { y, y + h / 2, y + h })
                    if (Math.Abs(edge - v) < bestY) { bestY = Math.Abs(edge - v); sy = y + v - edge; ly = v; }
            x = sx; y = sy;
            if (!double.IsNaN(lx)) lines.Add(new[] { lx, 0, lx, sh });
            if (!double.IsNaN(ly)) lines.Add(new[] { 0, ly, sw, ly });
        }

        void SnapEdges(ref double x, ref double y, ref double w, ref double h, List<double[]> lines)
        {
            List<double> xs, ys;
            Targets(out xs, out ys);
            const double t = 6;
            foreach (double v in xs)
            {
                if (mode.Contains("e") && Math.Abs(x + w - v) < t) { w = v - x; lines.Add(new[] { v, 0, v, sh }); break; }
                if (mode.Contains("w") && Math.Abs(x - v) < t) { w += x - v; x = v; lines.Add(new[] { v, 0, v, sh }); break; }
            }
            foreach (double v in ys)
            {
                if (mode.Contains("s") && Math.Abs(y + h - v) < t) { h = v - y; lines.Add(new[] { 0, v, sw, v }); break; }
                if (mode.Contains("n") && Math.Abs(y - v) < t) { h += y - v; y = v; lines.Add(new[] { 0, v, sw, v }); break; }
            }
        }

        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            RecLayout l = Get();
            string edge;
            int which = Pick(l, e.GetPosition(stage), out edge);
            if (which < 0) return;
            sel = which;
            e.Handled = true;
            Change(delegate(ref RecLayer y) { y.Zoom = (float)RecGeometry.Clamp(y.Zoom + e.Delta / 1200.0, 1, 3); });
        }

        bool placed;

        /// <summary>Centred on the screen being recorded (physical pixels), once: it stays put while you edit.</summary>
        public void PlaceOn(RECT screen)
        {
            double s = Scale, w = ActualWidth * s, h = ActualHeight * s;
            if (w <= 0 || h <= 0 || placed) return;
            placed = true;
            PlacePx((screen.Left + screen.Right) / 2.0 - w / 2, (screen.Top + screen.Bottom) / 2.0 - h / 2 - 40 * s, w, h);
        }
    }
}
