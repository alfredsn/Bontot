using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Bontot
{
    /// <summary>
    /// Free colour choice: a hue/saturation wheel, a brightness bar, a hex field and a row of suggestions.
    /// Works with mouse and keyboard (wheel: arrows = hue/saturation; bar: arrows = brightness; Shift = bigger steps).
    /// Raises Changed continuously while the user drags or types, so the dock can follow live.
    /// </summary>
    internal sealed class ColorPicker : StackPanel
    {
        public event Action<Color> Changed;

        const double D = 184, BarH = 14, ThumbD = 18;
        static BitmapSource wheelBmp;

        double h, s, v;                               // hue 0-360, saturation and brightness 0-1 (kept separately so
                                                      // hue survives grey and black)
        readonly Canvas wheelHost = new Canvas { Width = D, Height = D, Background = Brushes.Transparent, Focusable = true, Cursor = Cursors.Cross };
        readonly Ellipse dim = new Ellipse { Width = D, Height = D, Fill = Brushes.Black, IsHitTestVisible = false };
        readonly Ellipse wheelRing = new Ellipse { Width = D + 6, Height = D + 6, StrokeThickness = 2, IsHitTestVisible = false };
        readonly Ellipse wheelThumb = Thumb();
        readonly Canvas barHost = new Canvas { Width = D, Height = ThumbD + 4, Background = Brushes.Transparent, Focusable = true, Cursor = Cursors.Hand };
        readonly Border bar = new Border { Width = D, Height = BarH, CornerRadius = new CornerRadius(BarH / 2), BorderThickness = new Thickness(1) };
        readonly GradientStop barTop = new GradientStop(Colors.White, 1);
        readonly Ellipse barThumb = Thumb();
        readonly Border preview = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        readonly TextBox hex = new TextBox { Width = 92, MaxLength = 7, FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        readonly TextBlock note = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Width = D, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        readonly Func<Color, string> noteFor;
        readonly Brush accentRing;
        bool typing;

        public Color Color { get { return FromHsv(h, s, v); } }

        /// <param name="noteFor">Returns a short warning for a colour (e.g. low contrast) or null.</param>
        public ColorPicker(Color start, Color[] suggestions, Func<Color, string> noteFor, ResourceDictionary res)
        {
            this.noteFor = noteFor;
            Width = D;
            Brush edge = Glyphs.Solid(Color.FromArgb(64, 255, 255, 255)), dimInk = (Brush)res["Dim"];
            accentRing = (Brush)res["Accent"];
            if (wheelBmp == null) wheelBmp = MakeWheel(368);

            // ---- wheel ----
            var img = new Image { Source = wheelBmp, Width = D, Height = D, IsHitTestVisible = false };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            wheelHost.Children.Add(img);
            wheelHost.Children.Add(dim);
            Canvas.SetLeft(wheelRing, -3); Canvas.SetTop(wheelRing, -3);
            wheelHost.Children.Add(wheelRing);
            wheelHost.Children.Add(wheelThumb);
            wheelHost.FocusVisualStyle = null;
            AutomationLabel(wheelHost, "Hue and saturation");
            wheelHost.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e)
            {
                Point p = e.GetPosition(wheelHost);
                if (Dist(p) > D / 2 + 8) return;
                wheelHost.Focus();
                wheelHost.CaptureMouse();
                PickWheel(p);
                e.Handled = true;
            };
            wheelHost.MouseMove += delegate(object o, MouseEventArgs e) { if (wheelHost.IsMouseCaptured) PickWheel(e.GetPosition(wheelHost)); };
            wheelHost.MouseLeftButtonUp += delegate { wheelHost.ReleaseMouseCapture(); };
            wheelHost.KeyDown += WheelKey;
            wheelHost.GotKeyboardFocus += delegate { wheelRing.Stroke = accentRing; };
            wheelHost.LostKeyboardFocus += delegate { wheelRing.Stroke = null; };
            Children.Add(wheelHost);

            // ---- brightness ----
            var lbl = new TextBlock { Text = "Brightness", Foreground = dimInk, FontSize = 11, Margin = new Thickness(0, 14, 0, 4) };
            Children.Add(lbl);
            bar.Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop(Colors.Black, 0), barTop }, new Point(0, 0), new Point(1, 0));
            bar.BorderBrush = edge;
            Canvas.SetTop(bar, (ThumbD + 4 - BarH) / 2);
            barHost.Children.Add(bar);
            barHost.Children.Add(barThumb);
            barHost.FocusVisualStyle = null;
            AutomationLabel(barHost, "Brightness");
            barHost.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e) { barHost.Focus(); barHost.CaptureMouse(); PickBar(e.GetPosition(barHost)); e.Handled = true; };
            barHost.MouseMove += delegate(object o, MouseEventArgs e) { if (barHost.IsMouseCaptured) PickBar(e.GetPosition(barHost)); };
            barHost.MouseLeftButtonUp += delegate { barHost.ReleaseMouseCapture(); };
            barHost.KeyDown += BarKey;
            barHost.GotKeyboardFocus += delegate { bar.BorderBrush = accentRing; };
            barHost.LostKeyboardFocus += delegate { bar.BorderBrush = edge; };
            Children.Add(barHost);

            // ---- preview + hex ----
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            preview.BorderBrush = edge;
            row.Children.Add(preview);
            var hexLbl = new TextBlock { Text = "Hex", Foreground = dimInk, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
            row.Children.Add(hexLbl);
            if (res.Contains("Field")) hex.Style = (Style)res["Field"];
            hex.HorizontalAlignment = HorizontalAlignment.Right;
            AutomationLabel(hex, "Hex colour");
            hex.TextChanged += delegate
            {
                if (typing) return;
                Color c;
                if (!TryParseHex(hex.Text, out c)) return;
                typing = true;
                try { SetColor(c, true); }
                finally { typing = false; }
            };
            hex.LostKeyboardFocus += delegate { ShowHex(); };
            hex.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; ShowHex(); hex.SelectAll(); } };
            row.Children.Add(hex);
            Children.Add(row);
            Children.Add(note);

            // ---- suggestions ----
            if (suggestions != null && suggestions.Length > 0)
            {
                Children.Add(new TextBlock { Text = "Suggestions", Foreground = dimInk, FontSize = 11, Margin = new Thickness(0, 14, 0, 6) });
                var wrap = new WrapPanel();
                foreach (Color c in suggestions)
                {
                    Color col = c;
                    var chip = new Button { Width = 20, Height = 20, Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand, ToolTip = Config.Hex(col) };
                    chip.Template = ChipTemplate(col, accentRing);
                    chip.Click += delegate { SetColor(col, true); };
                    wrap.Children.Add(chip);
                }
                Children.Add(wrap);
            }

            SetColor(start, false);
        }

        static void AutomationLabel(UIElement e, string name) { System.Windows.Automation.AutomationProperties.SetName(e, name); }

        static Ellipse Thumb()
        {
            return new Ellipse
            {
                Width = ThumbD, Height = ThumbD, Stroke = Brushes.White, StrokeThickness = 2.5, IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.6, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance }
            };
        }

        static ControlTemplate ChipTemplate(Color c, Brush hover)
        {
            var t = new ControlTemplate(typeof(Button));
            var g = new FrameworkElementFactory(typeof(Grid));
            g.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            var ring = new FrameworkElementFactory(typeof(Ellipse), "Ring");
            ring.SetValue(Shape.StrokeProperty, Brushes.Transparent);
            ring.SetValue(Shape.StrokeThicknessProperty, 1.5);
            g.AppendChild(ring);
            var dot = new FrameworkElementFactory(typeof(Ellipse));
            dot.SetValue(FrameworkElement.MarginProperty, new Thickness(3));
            dot.SetValue(Shape.FillProperty, Glyphs.Solid(c));
            dot.SetValue(Shape.StrokeProperty, Glyphs.Solid(Color.FromArgb(64, 255, 255, 255)));
            dot.SetValue(Shape.StrokeThicknessProperty, 1.0);
            g.AppendChild(dot);
            t.VisualTree = g;
            foreach (var p in new[] { UIElement.IsMouseOverProperty, UIElement.IsKeyboardFocusedProperty })
            {
                var tr = new Trigger { Property = p, Value = true };
                tr.Setters.Add(new Setter(Shape.StrokeProperty, hover, "Ring"));
                t.Triggers.Add(tr);
            }
            return t;
        }

        // ---------- input ----------

        static double Dist(Point p) { double dx = p.X - D / 2, dy = p.Y - D / 2; return Math.Sqrt(dx * dx + dy * dy); }

        void PickWheel(Point p)
        {
            double dx = p.X - D / 2, dy = p.Y - D / 2;
            h = Hue(dx, dy);
            s = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / (D / 2));
            if (v < 0.02) v = 1;            // picking a hue on a black wheel would show nothing
            Update(true);
        }

        void PickBar(Point p)
        {
            v = Math.Max(0, Math.Min(1, (p.X - ThumbD / 2) / (D - ThumbD)));
            Update(true);
        }

        void WheelKey(object sender, KeyEventArgs e)
        {
            bool big = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            switch (e.Key)
            {
                case Key.Left: h = (h + 360 - (big ? 15 : 3)) % 360; break;
                case Key.Right: h = (h + (big ? 15 : 3)) % 360; break;
                case Key.Up: s = Math.Min(1, s + (big ? 0.1 : 0.03)); break;
                case Key.Down: s = Math.Max(0, s - (big ? 0.1 : 0.03)); break;
                default: return;
            }
            e.Handled = true;
            Update(true);
        }

        void BarKey(object sender, KeyEventArgs e)
        {
            bool big = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            switch (e.Key)
            {
                case Key.Left: case Key.Down: v = Math.Max(0, v - (big ? 0.1 : 0.02)); break;
                case Key.Right: case Key.Up: v = Math.Min(1, v + (big ? 0.1 : 0.02)); break;
                case Key.Home: v = 0; break;
                case Key.End: v = 1; break;
                default: return;
            }
            e.Handled = true;
            Update(true);
        }

        /// <summary>Focuses the wheel (used when the picker was opened from the keyboard).</summary>
        public void FocusWheel() { wheelHost.Focus(); }

        public void SetColor(Color c, bool raise)
        {
            double nh, ns, nv;
            ToHsv(c, out nh, out ns, out nv);
            if (ns > 0 && nv > 0) h = nh;      // grey and black have no hue: keep the last one
            if (nv > 0) s = ns;
            v = nv;
            Update(raise);
        }

        void Update(bool raise)
        {
            Color c = Color;
            double r = s * D / 2, a = h * Math.PI / 180;
            Canvas.SetLeft(wheelThumb, D / 2 + r * Math.Cos(a) - ThumbD / 2);
            Canvas.SetTop(wheelThumb, D / 2 - r * Math.Sin(a) - ThumbD / 2);
            wheelThumb.Fill = Glyphs.Solid(c);
            dim.Opacity = 1 - v;
            barTop.Color = FromHsv(h, s, 1);
            Canvas.SetLeft(barThumb, v * (D - ThumbD));
            Canvas.SetTop(barThumb, 2);
            barThumb.Fill = Glyphs.Solid(c);
            preview.Background = Glyphs.Solid(c);
            if (!typing) ShowHex();
            string n = noteFor == null ? null : noteFor(c);
            note.Text = n ?? "";
            note.Foreground = Glyphs.Solid(Color.FromRgb(0xFF, 0xB4, 0x6B));
            note.Visibility = string.IsNullOrEmpty(n) ? Visibility.Collapsed : Visibility.Visible;
            if (raise && Changed != null) Changed(c);
        }

        void ShowHex()
        {
            bool was = typing;
            typing = true;
            try { hex.Text = Config.Hex(Color); }
            finally { typing = was; }
        }

        // ---------- colour maths ----------

        /// <summary>Angle of a point around the wheel centre: 0 = red on the right, counter-clockwise like a colour circle.</summary>
        static double Hue(double dx, double dy)
        {
            double a = Math.Atan2(-dy, dx) * 180 / Math.PI;
            return a < 0 ? a + 360 : a;
        }

        public static Color FromHsv(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb(B(r + m), B(g + m), B(b + m));
        }

        static byte B(double d) { return (byte)Math.Max(0, Math.Min(255, Math.Round(d * 255))); }

        public static void ToHsv(Color col, out double h, out double s, out double v)
        {
            double r = col.R / 255.0, g = col.G / 255.0, b = col.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            v = max;
            s = max <= 0 ? 0 : d / max;
            if (d <= 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        /// <summary>#RRGGBB, RRGGBB, #RGB or RGB.</summary>
        public static bool TryParseHex(string text, out Color c)
        {
            c = Colors.Black;
            if (text == null) return false;
            string t = text.Trim().TrimStart('#');
            if (t.Length == 3) t = new string(new[] { t[0], t[0], t[1], t[1], t[2], t[2] });
            int n;
            if (t.Length != 6 || !int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)) return false;
            c = Color.FromRgb((byte)(n >> 16), (byte)(n >> 8), (byte)n);
            return true;
        }

        /// <summary>WCAG contrast ratio (1-21) between two opaque colours.</summary>
        public static double Contrast(Color a, Color b)
        {
            double la = Lum(a), lb = Lum(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        static double Lum(Color c) { return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B); }
        static double Lin(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }

        /// <summary>Hue around, saturation outward, full brightness; drawn once (n x n pixels, anti-aliased rim).</summary>
        static BitmapSource MakeWheel(int n)
        {
            var px = new byte[n * n * 4];
            double r = n / 2.0;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double dx = x + 0.5 - r, dy = y + 0.5 - r, d = Math.Sqrt(dx * dx + dy * dy);
                    double a = Math.Max(0, Math.Min(1, r - d));
                    if (a <= 0) continue;
                    Color c = FromHsv(Hue(dx, dy), Math.Min(1, d / r), 1);
                    int i = (y * n + x) * 4;
                    px[i] = (byte)(c.B * a); px[i + 1] = (byte)(c.G * a); px[i + 2] = (byte)(c.R * a); px[i + 3] = (byte)(255 * a);
                }
            double dpiX = 96.0 * n / D;
            var bmp = BitmapSource.Create(n, n, dpiX, dpiX, PixelFormats.Pbgra32, null, px, n * 4);
            bmp.Freeze();
            return bmp;
        }
    }
}
