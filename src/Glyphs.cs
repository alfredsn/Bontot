using System;
using System.Windows;
using System.Windows.Media;

namespace Bontot
{
    /// <summary>Custom two-tone vector glyphs (24x24 grid) for the built-in Windows items:
    /// gradient bodies, accent highlight and a soft accent bloom.</summary>
    internal static class Glyphs
    {
        public static Color Accent = Color.FromRgb(0x5C, 0xC8, 0xFF);
        static readonly Color Ink = Color.FromRgb(0xDF, 0xE7, 0xFF);
        static readonly Color Groove = Color.FromRgb(0x24, 0x31, 0x5C);

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t),
                                  (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        public static Color Alpha(Color c, double a)
        {
            c.A = (byte)Math.Round(255 * Math.Max(0, Math.Min(1, a)));
            return c;
        }

        public static SolidColorBrush Solid(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public static Brush Linear(Color a, Color b, Point s, Point e)
        {
            var br = new LinearGradientBrush(a, b, s, e);
            br.Freeze();
            return br;
        }

        static Brush BaseFill() { return Linear(Color.FromRgb(0xF7, 0xF9, 0xFF), Color.FromRgb(0xA3, 0xB3, 0xE3), new Point(0, 0), new Point(0, 1)); }
        static Brush AccentFill() { return Linear(Mix(Accent, Colors.White, 0.55), Accent, new Point(0, 0), new Point(1, 1)); }

        static Pen Stroke(Brush b, double w)
        {
            var p = new Pen(b, w);
            p.StartLineCap = PenLineCap.Round; p.EndLineCap = PenLineCap.Round; p.LineJoin = PenLineJoin.Round;
            p.Freeze();
            return p;
        }

        static Geometry G(string d) { return Geometry.Parse(d); }
        static void Fill(DrawingGroup g, Brush b, Geometry geo) { g.Children.Add(new GeometryDrawing(b, null, geo)); }
        static void Line(DrawingGroup g, Pen p, Geometry geo) { g.Children.Add(new GeometryDrawing(null, p, geo)); }

        static void Bloom(DrawingGroup g, double cx, double cy, double r, double strength)
        {
            var rb = new RadialGradientBrush(Alpha(Accent, strength), Alpha(Accent, 0));
            rb.Freeze();
            Fill(g, rb, new EllipseGeometry(new Point(cx, cy), r, r));
        }

        static DrawingGroup New()
        {
            var g = new DrawingGroup();
            var frame = new RectangleGeometry(new Rect(0, 0, 24, 24));
            g.ClipGeometry = frame;
            Fill(g, Brushes.Transparent, frame);   // fixes the drawing bounds to the 24x24 grid
            return g;
        }

        static ImageSource Done(DrawingGroup g)
        {
            g.Freeze();
            var img = new DrawingImage(g);
            img.Freeze();
            return img;
        }

        /// <summary>id: start | explorer | terminal | settings | recycle. alt = recycle bin has items.</summary>
        public static ImageSource For(string id, bool alt)
        {
            switch (id)
            {
                case "start": return Start();
                case "explorer": return Explorer();
                case "terminal": return Terminal();
                case "settings": return Settings();
                case "recycle": return Recycle(alt);
                case "downloads": return Downloads();
                case "quick": return Quick();
                case "tray": return Tray();
                case "desktops": return Desktops();
                case "record": return Record(alt);
            }
            return null;
        }

        /// <summary>System tray: the taskbar's "show hidden icons" chevron (accent) over a tray holding three small icons.</summary>
        static ImageSource Tray()
        {
            var g = New();
            Bloom(g, 12, 6.8, 7.5, 0.5);
            Line(g, Stroke(AccentFill(), 2.1), G("M7.6 8.6L12 4.4L16.4 8.6"));
            Fill(g, BaseFill(), new RectangleGeometry(new Rect(2.8, 11.2, 18.4, 9.3), 3.2, 3.2));
            var dot = Solid(Alpha(Groove, 0.8));
            Fill(g, dot, new EllipseGeometry(new Point(7.4, 15.85), 1.75, 1.75));
            Fill(g, AccentFill(), new EllipseGeometry(new Point(12, 15.85), 1.75, 1.75));
            Fill(g, dot, new EllipseGeometry(new Point(16.6, 15.85), 1.75, 1.75));
            return Done(g);
        }

        /// <summary>Virtual desktops: a screen behind another (accent), like Task View's icon.</summary>
        static ImageSource Desktops()
        {
            var g = New();
            Bloom(g, 14.5, 14.5, 8, 0.45);
            Fill(g, BaseFill(), new RectangleGeometry(new Rect(2.6, 3.4, 13.6, 10.4), 2.2, 2.2));
            g.Children.Add(new GeometryDrawing(AccentFill(), Stroke(Solid(Alpha(Groove, 0.9)), 1.2), new RectangleGeometry(new Rect(7.8, 9.8, 13.6, 10.4), 2.2, 2.2)));
            return Done(g);
        }

        /// <summary>Screen recording: a ring with a red dot; while recording (<paramref name="stop"/>) a red stop square.</summary>
        static ImageSource Record(bool stop)
        {
            var g = New();
            Bloom(g, 12, 12, 8, stop ? 0.6 : 0.4);
            g.Children.Add(new GeometryDrawing(null, Stroke(BaseFill(), 1.9), new EllipseGeometry(new Point(12, 12), 8.4, 8.4)));
            var red = Linear(Color.FromRgb(0xFF, 0x7A, 0x7F), Color.FromRgb(0xE5, 0x48, 0x4D), new Point(0, 0), new Point(0, 1));
            if (stop) Fill(g, red, new RectangleGeometry(new Rect(8.2, 8.2, 7.6, 7.6), 1.8, 1.8));
            else Fill(g, red, new EllipseGeometry(new Point(12, 12), 4.9, 4.9));
            return Done(g);
        }

        static ImageSource Start()
        {
            var g = New();
            Bloom(g, 16.7, 7.3, 8.5, 0.55);
            var b = BaseFill();
            Fill(g, b, new RectangleGeometry(new Rect(3.5, 3.5, 7.6, 7.6), 1.8, 1.8));
            Fill(g, b, new RectangleGeometry(new Rect(3.5, 12.9, 7.6, 7.6), 1.8, 1.8));
            Fill(g, b, new RectangleGeometry(new Rect(12.9, 12.9, 7.6, 7.6), 1.8, 1.8));
            Fill(g, AccentFill(), new RectangleGeometry(new Rect(12.9, 3.5, 7.6, 7.6), 1.8, 1.8));
            return Done(g);
        }

        static ImageSource Explorer()
        {
            var g = New();
            Bloom(g, 12, 8.5, 10, 0.42);
            Fill(g, AccentFill(), G("M2.8 7.3A1.8 1.8 0 0 1 4.6 5.5H9.1L11.1 7.5H19.4A1.8 1.8 0 0 1 21.2 9.3V15H2.8Z"));
            Fill(g, BaseFill(), G("M2.3 11A1.7 1.7 0 0 1 4 9.5H20A1.7 1.7 0 0 1 21.7 11.2L20.9 18.3A1.8 1.8 0 0 1 19.1 19.9H4.9A1.8 1.8 0 0 1 3.1 18.3Z"));
            Line(g, Stroke(Solid(Alpha(Groove, 0.55)), 1.4), G("M9.6 15.4H14.4"));
            return Done(g);
        }

        static ImageSource Terminal()
        {
            var g = New();
            Bloom(g, 9.5, 14, 7.5, 0.5);
            var body = new RectangleGeometry(new Rect(2.5, 3.8, 19, 16.4), 2.8, 2.8);
            g.Children.Add(new GeometryDrawing(
                Linear(Color.FromRgb(0x2A, 0x35, 0x58), Color.FromRgb(0x10, 0x15, 0x27), new Point(0, 0), new Point(0, 1)),
                Stroke(BaseFill(), 1.3), body));
            Line(g, Stroke(Solid(Alpha(Ink, 0.28)), 1), G("M3.2 8.3H20.8"));
            Fill(g, Solid(Color.FromRgb(0xFF, 0x6B, 0x81)), new EllipseGeometry(new Point(5.4, 6.05), 0.9, 0.9));
            Fill(g, Solid(Color.FromRgb(0xFF, 0xC8, 0x61)), new EllipseGeometry(new Point(7.9, 6.05), 0.9, 0.9));
            Fill(g, Solid(Color.FromRgb(0x5C, 0xE6, 0xA0)), new EllipseGeometry(new Point(10.4, 6.05), 0.9, 0.9));
            Line(g, Stroke(AccentFill(), 1.9), G("M6.6 11.4L9.7 14L6.6 16.6"));
            Line(g, Stroke(Solid(Ink), 1.9), G("M12 16.6H16.8"));
            return Done(g);
        }

        static ImageSource Settings()
        {
            var g = New();
            Bloom(g, 12, 12, 8, 0.5);
            var hole = new EllipseGeometry(new Point(12, 12), 4.3, 4.3);
            Fill(g, BaseFill(), new CombinedGeometry(GeometryCombineMode.Exclude, Gear(12, 12, 9.8, 7.6, 8), hole));
            Line(g, Stroke(Solid(Alpha(Groove, 0.35)), 0.9), new EllipseGeometry(new Point(12, 12), 6.2, 6.2));
            Line(g, Stroke(AccentFill(), 1.9), new EllipseGeometry(new Point(12, 12), 2.6, 2.6));
            return Done(g);
        }

        static Geometry Gear(double cx, double cy, double rOut, double rIn, int teeth)
        {
            double step = 2 * Math.PI / teeth, tOut = step * 0.17, tIn = step * 0.27, a0 = -Math.PI / 2;
            var sg = new StreamGeometry();
            using (var c = sg.Open())
            {
                c.BeginFigure(Polar(cx, cy, rIn, a0 - tIn), true, true);
                for (int i = 0; i < teeth; i++)
                {
                    double a = a0 + i * step;
                    c.LineTo(Polar(cx, cy, rOut, a - tOut), true, true);
                    c.ArcTo(Polar(cx, cy, rOut, a + tOut), new Size(rOut, rOut), 0, false, SweepDirection.Clockwise, true, true);
                    c.LineTo(Polar(cx, cy, rIn, a + tIn), true, true);
                    c.ArcTo(Polar(cx, cy, rIn, a + step - tIn), new Size(rIn, rIn), 0, false, SweepDirection.Clockwise, true, true);
                }
            }
            sg.Freeze();
            return sg;
        }

        static Point Polar(double cx, double cy, double r, double a) { return new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a)); }

        /// <summary>Downloads stack: an inbox tray with an accent arrow dropping into it.</summary>
        static ImageSource Downloads()
        {
            var g = New();
            Bloom(g, 12, 9, 8, 0.45);
            Fill(g, BaseFill(), G("M3 13.6H8.1L9.5 15.8H14.5L15.9 13.6H21V18.1A1.9 1.9 0 0 1 19.1 20H4.9A1.9 1.9 0 0 1 3 18.1Z"));
            Line(g, Stroke(AccentFill(), 2.2), G("M12 3.6V11.6M8.5 8.4L12 11.9L15.5 8.4"));
            return Done(g);
        }

        /// <summary>Quick settings: two switches, the top one on (accent knob), like Control Center.</summary>
        static ImageSource Quick()
        {
            var g = New();
            Bloom(g, 16.5, 7.8, 7.5, 0.5);
            var b = BaseFill();
            Fill(g, b, new RectangleGeometry(new Rect(2.8, 4.3, 18.4, 7), 3.5, 3.5));
            Fill(g, AccentFill(), new EllipseGeometry(new Point(17.6, 7.8), 2.45, 2.45));
            Fill(g, b, new RectangleGeometry(new Rect(2.8, 12.7, 18.4, 7), 3.5, 3.5));
            Fill(g, Solid(Alpha(Groove, 0.75)), new EllipseGeometry(new Point(6.4, 16.2), 2.45, 2.45));
            return Done(g);
        }

        static ImageSource Recycle(bool full)
        {
            var g = New();
            if (full) Bloom(g, 12, 14.5, 8.5, 0.42);
            Line(g, Stroke(Solid(Ink), 1.8), G("M4.4 6.7H19.6"));
            Line(g, Stroke(Solid(Ink), 1.5), G("M9.3 6.5V5.1A1.4 1.4 0 0 1 10.7 3.7H13.3A1.4 1.4 0 0 1 14.7 5.1V6.5"));
            Fill(g, BaseFill(), G("M6.1 8.7H17.9L16.95 19.2A1.8 1.8 0 0 1 15.15 20.8H8.85A1.8 1.8 0 0 1 7.05 19.2Z"));
            if (full)
            {
                Line(g, Stroke(AccentFill(), 1.7), G("M10.2 11.4V17.8M13.8 11.4V17.8"));
                Bloom(g, 18.7, 5.3, 4.6, 0.6);
                Fill(g, AccentFill(), new EllipseGeometry(new Point(18.7, 5.3), 2.3, 2.3));
            }
            else Line(g, Stroke(Solid(Alpha(Groove, 0.5)), 1.5), G("M10.2 11.4V17.8M13.8 11.4V17.8"));
            return Done(g);
        }
    }
}
