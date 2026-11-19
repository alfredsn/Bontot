using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Bontot
{
    // ======================================================================================================
    // The recording's layout: what goes where on the video. Shared by the dock (bar, camera bubble, layout
    // editor) and the recorder process (which draws it on the GPU), so both read the same numbers the same way.
    //
    // Everything is in fractions of the video, so one layout works for any size from 720p to 4K. The screen
    // layer shows the whole recorded picture fitted inside its box; the camera layer fills its box and crops
    // the camera picture to match (zoom and pan choose which part).
    // ======================================================================================================

    /// <summary>One layer of the video (the screen or the camera). Blittable: it is copied as-is into shared memory.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RecLayer
    {
        public float X, Y, W, H;        // the box, as fractions of the video's width and height
        public float Radius;            // corner radius as a fraction of the box's shorter side (0.5 = circle or pill)
        public float Zoom, PanX, PanY;  // framing: zoom 1 = as much of the picture as fits; pan = centre of what shows (0..1)
        public float Border;            // border width as a fraction of the video's height
        public float Shadow;            // 0..1
        public float Opacity;           // 0 = hidden
        public int Mirror;              // 1 = flipped left to right (camera: like a mirror, the default)
        public uint BorderColor;        // ARGB
        public int Shape;               // RecShape: what the editor keeps (circle = square box); drawing only uses Radius

        public const int Floats = 11;   // X .. Opacity, animated together

        public float Get(int i)
        {
            switch (i)
            {
                case 0: return X; case 1: return Y; case 2: return W; case 3: return H; case 4: return Radius;
                case 5: return Zoom; case 6: return PanX; case 7: return PanY; case 8: return Border; case 9: return Shadow;
                default: return Opacity;
            }
        }

        public void Set(int i, float v)
        {
            switch (i)
            {
                case 0: X = v; break; case 1: Y = v; break; case 2: W = v; break; case 3: H = v; break; case 4: Radius = v; break;
                case 5: Zoom = v; break; case 6: PanX = v; break; case 7: PanY = v; break; case 8: Border = v; break; case 9: Shadow = v; break;
                default: Opacity = v; break;
            }
        }
    }

    internal static class RecShape
    {
        public const int Rect = 0, Rounded = 1, Circle = 2;
        public const float RoundedRadius = 0.12f;
        public static string Name(int s) { return s == Circle ? "Circle" : s == Rounded ? "Rounded" : "Rectangle"; }
    }

    /// <summary>Border styles the bar and settings offer.</summary>
    internal static class RecBorder
    {
        public const int Off = 0, Subtle = 1, Accent = 2;
        public static float Width(int style) { return style == Off ? 0 : style == Subtle ? 0.0028f : 0.0040f; }
        public static uint Color(int style, uint accent) { return style == Accent ? (0xFF000000u | (accent & 0xFFFFFF)) : 0x59FFFFFFu; }
        public static int Of(RecLayer l) { return l.Border <= 0.0001f ? Off : (l.BorderColor >> 24) >= 0xF0 ? Accent : Subtle; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RecLayout
    {
        public RecLayer Screen, Camera;
        public uint Background;         // ARGB, shows wherever no layer covers the video
        public int Fast;                // 1 while the user drags something: the video follows quickly
        public int Preset;              // RecPresets id the layout came from, -1 after a free edit
        public float Aspect;            // width / height of the video it was made for
    }

    /// <summary>The five starting points. Each is built for the video's shape, so a circle stays round on any screen.</summary>
    internal static class RecPresets
    {
        public const int Bubble = 0, Card = 1, Split = 2, Camera = 3, Screen = 4, Count = 5, Custom = -1;
        public static readonly string[] Names = { "Bubble", "Card", "Split", "Camera", "Screen" };
        public static readonly string[] Hints =
        {
            "A round camera in a corner", "A camera card in a corner", "Screen and camera side by side", "Only the camera", "Only the screen"
        };

        public const uint DefaultBackground = 0xFF0E1220;

        static RecLayer FullScreen()
        {
            return new RecLayer { X = 0, Y = 0, W = 1, H = 1, Radius = 0, Zoom = 1, PanX = 0.5f, PanY = 0.5f, Opacity = 1, Shape = RecShape.Rect, BorderColor = 0x59FFFFFF };
        }

        static RecLayer Cam(bool mirror, int border, bool shadow, uint accent)
        {
            return new RecLayer
            {
                Zoom = 1, PanX = 0.5f, PanY = 0.5f, Opacity = 1, Mirror = mirror ? 1 : 0, Shadow = shadow ? 1 : 0,
                Border = RecBorder.Width(border), BorderColor = RecBorder.Color(border, accent)
            };
        }

        /// <summary>A layout for a video of this shape (width / height). The camera style comes from the settings.</summary>
        public static RecLayout Make(int preset, float aspect, bool mirror, int border, bool shadow, uint accent, uint background)
        {
            if (aspect < 0.2f || aspect > 6f || float.IsNaN(aspect)) aspect = 16f / 9f;
            var l = new RecLayout { Screen = FullScreen(), Camera = Cam(mirror, border, shadow, accent), Background = background, Preset = preset, Aspect = aspect };
            float m = 0.045f;                       // margin, in fractions of the video's height
            switch (preset)
            {
                case Card:
                    {
                        float h = 0.30f, w = h * 4f / 3f;
                        Box(ref l.Camera, aspect, w, h, m, true, true);
                        l.Camera.Shape = RecShape.Rounded;
                        l.Camera.Radius = RecShape.RoundedRadius;
                        break;
                    }
                case Split:
                    {
                        // the screen on the left with room around it, the camera as a tall card on the right
                        float pad = 0.035f;
                        float camW = 0.27f, gap = 0.02f;
                        float sx = pad / aspect, sw = 1 - camW - gap - 2 * sx;
                        l.Screen.X = sx; l.Screen.Y = pad; l.Screen.W = sw; l.Screen.H = 1 - 2 * pad;
                        l.Screen.Radius = 0.025f;
                        l.Screen.Shape = RecShape.Rounded;
                        l.Screen.Shadow = shadow ? 0.8f : 0;
                        l.Camera.X = sx + sw + gap; l.Camera.W = camW; l.Camera.Y = pad; l.Camera.H = 1 - 2 * pad;
                        l.Camera.Shape = RecShape.Rounded;
                        l.Camera.Radius = 0.08f;
                        break;
                    }
                case Camera:
                    l.Camera.X = 0; l.Camera.Y = 0; l.Camera.W = 1; l.Camera.H = 1;
                    l.Camera.Shape = RecShape.Rect;
                    l.Camera.Border = 0; l.Camera.Shadow = 0;
                    l.Screen.Opacity = 0;
                    break;
                case Screen:
                    Box(ref l.Camera, aspect, 0.26f, 0.26f, m, true, true);
                    l.Camera.Shape = RecShape.Circle;
                    l.Camera.Radius = 0.5f;
                    l.Camera.Opacity = 0;
                    break;
                default:   // bubble
                    Box(ref l.Camera, aspect, 0.26f, 0.26f, m, true, true);
                    l.Camera.Shape = RecShape.Circle;
                    l.Camera.Radius = 0.5f;
                    break;
            }
            return l;
        }

        /// <summary>Places a box given in fractions of the video's height into a corner.</summary>
        static void Box(ref RecLayer layer, float aspect, float wInHeights, float h, float margin, bool right, bool bottom)
        {
            float w = wInHeights / aspect, mx = margin / aspect;
            layer.W = w; layer.H = h;
            layer.X = right ? 1 - mx - w : mx;
            layer.Y = bottom ? 1 - margin - h : margin;
        }
    }

    /// <summary>Pixel geometry from a layout: where a layer lands on the video and which part of its source shows.
    /// The recorder's renderer and the dock's previews both use these, so they agree to the pixel.</summary>
    internal static class RecGeometry
    {
        public struct Placed
        {
            public double X, Y, W, H;                 // on the video, in pixels
            public double U0, V0, U1, V1;             // the part of the source, as fractions of it
            public double Radius;                     // in pixels
            public bool Empty { get { return W < 1 || H < 1; } }
        }

        /// <summary>The screen fitted inside its box (never stretched), then zoomed around the pan point.
        /// <paramref name="noUpscale"/>: a window smaller than its box keeps its real size.</summary>
        public static Placed Screen(RecLayer l, double canvasW, double canvasH, double srcW, double srcH, bool noUpscale)
        {
            var p = new Placed();
            double bx = l.X * canvasW, by = l.Y * canvasH, bw = l.W * canvasW, bh = l.H * canvasH;
            if (srcW < 1 || srcH < 1 || bw < 1 || bh < 1) return p;
            double k = Math.Min(bw / srcW, bh / srcH);
            if (noUpscale && k > 1) k = 1;
            p.W = srcW * k; p.H = srcH * k;
            p.X = bx + (bw - p.W) / 2; p.Y = by + (bh - p.H) / 2;
            // 1:1 pixels land on whole pixels, so text stays as sharp as on screen
            if (Math.Abs(k - 1) < 0.0005) { p.X = Math.Round(p.X); p.Y = Math.Round(p.Y); p.W = srcW; p.H = srcH; }
            Frame(l, out p.U0, out p.V0, out p.U1, out p.V1);
            p.Radius = Math.Max(0, Math.Min(0.5, l.Radius)) * Math.Min(p.W, p.H);
            return p;
        }

        /// <summary>The camera filling its box: the picture is cropped to the box's shape (zoom and pan pick the part).</summary>
        public static Placed Camera(RecLayer l, double canvasW, double canvasH, double camW, double camH)
        {
            var p = new Placed();
            p.X = l.X * canvasW; p.Y = l.Y * canvasH; p.W = l.W * canvasW; p.H = l.H * canvasH;
            if (camW < 1 || camH < 1 || p.W < 1 || p.H < 1) { p.W = p.H = 0; return p; }
            double boxAspect = p.W / p.H, camAspect = camW / camH;
            // the visible part's size as fractions of the camera picture at zoom 1 ("cover")
            double fw = 1, fh = 1;
            if (boxAspect > camAspect) fh = camAspect / boxAspect; else fw = boxAspect / camAspect;
            double z = Math.Max(1, Math.Min(4, l.Zoom));
            fw /= z; fh /= z;
            double cx = Clamp(l.PanX, fw / 2, 1 - fw / 2), cy = Clamp(l.PanY, fh / 2, 1 - fh / 2);
            p.U0 = cx - fw / 2; p.U1 = cx + fw / 2; p.V0 = cy - fh / 2; p.V1 = cy + fh / 2;
            p.Radius = Math.Max(0, Math.Min(0.5, l.Radius)) * Math.Min(p.W, p.H);
            return p;
        }

        static void Frame(RecLayer l, out double u0, out double v0, out double u1, out double v1)
        {
            double z = Math.Max(1, Math.Min(4, l.Zoom)), f = 1 / z;
            double cx = Clamp(l.PanX, f / 2, 1 - f / 2), cy = Clamp(l.PanY, f / 2, 1 - f / 2);
            u0 = cx - f / 2; u1 = cx + f / 2; v0 = cy - f / 2; v1 = cy + f / 2;
        }

        public static double Clamp(double v, double lo, double hi) { return lo > hi ? (lo + hi) / 2 : v < lo ? lo : v > hi ? hi : v; }

        /// <summary>True when the screen fills the video and the camera is small: then the camera bubble on the real
        /// screen sits exactly where it shows in the video, and can be dragged there.</summary>
        public static bool OverlayFits(RecLayout l)
        {
            bool screenFull = l.Screen.Opacity > 0.5f && l.Screen.X <= 0.002f && l.Screen.Y <= 0.002f && l.Screen.W >= 0.996f && l.Screen.H >= 0.996f && l.Screen.Zoom <= 1.001f;
            return screenFull && l.Camera.Opacity > 0.01f && l.Camera.W * l.Camera.H < 0.36f;
        }
    }

    /// <summary>Text form of a layout for the settings file: "key=value;…" with invariant numbers.</summary>
    internal static class RecLayoutText
    {
        static string F(float v) { return v.ToString("0.#####", CultureInfo.InvariantCulture); }

        static void Layer(StringBuilder sb, string p, RecLayer l)
        {
            sb.Append(p).Append("x=").Append(F(l.X)).Append(';');
            sb.Append(p).Append("y=").Append(F(l.Y)).Append(';');
            sb.Append(p).Append("w=").Append(F(l.W)).Append(';');
            sb.Append(p).Append("h=").Append(F(l.H)).Append(';');
            sb.Append(p).Append("r=").Append(F(l.Radius)).Append(';');
            sb.Append(p).Append("z=").Append(F(l.Zoom)).Append(';');
            sb.Append(p).Append("px=").Append(F(l.PanX)).Append(';');
            sb.Append(p).Append("py=").Append(F(l.PanY)).Append(';');
            sb.Append(p).Append("b=").Append(F(l.Border)).Append(';');
            sb.Append(p).Append("s=").Append(F(l.Shadow)).Append(';');
            sb.Append(p).Append("o=").Append(F(l.Opacity)).Append(';');
            sb.Append(p).Append("m=").Append(l.Mirror).Append(';');
            sb.Append(p).Append("bc=").Append(l.BorderColor.ToString("X8")).Append(';');
            sb.Append(p).Append("sh=").Append(l.Shape).Append(';');
        }

        public static string Write(RecLayout l)
        {
            var sb = new StringBuilder();
            Layer(sb, "s", l.Screen);
            Layer(sb, "c", l.Camera);
            sb.Append("bg=").Append(l.Background.ToString("X8")).Append(';');
            sb.Append("pr=").Append(l.Preset).Append(';');
            sb.Append("a=").Append(F(l.Aspect));
            return sb.ToString();
        }

        public static bool TryRead(string text, out RecLayout l)
        {
            l = RecPresets.Make(RecPresets.Bubble, 16f / 9f, true, RecBorder.Subtle, true, 0xFF5CC8FF, RecPresets.DefaultBackground);
            if (string.IsNullOrEmpty(text)) return false;
            int seen = 0;
            foreach (string part in text.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = part.Substring(0, eq).Trim(), v = part.Substring(eq + 1).Trim();
                if (k == "bg") { uint c; if (uint.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out c)) l.Background = c; continue; }
                if (k == "pr") { int n; if (int.TryParse(v, out n)) l.Preset = n; continue; }
                if (k == "a") { float f; if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) l.Aspect = f; continue; }
                if (k.Length < 2 || (k[0] != 's' && k[0] != 'c')) continue;
                bool cam = k[0] == 'c';
                RecLayer x = cam ? l.Camera : l.Screen;
                string f2 = k.Substring(1);
                float fv;
                bool num = float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out fv);
                switch (f2)
                {
                    case "x": if (num) x.X = fv; break;
                    case "y": if (num) x.Y = fv; break;
                    case "w": if (num) x.W = fv; break;
                    case "h": if (num) x.H = fv; break;
                    case "r": if (num) x.Radius = fv; break;
                    case "z": if (num) x.Zoom = fv; break;
                    case "px": if (num) x.PanX = fv; break;
                    case "py": if (num) x.PanY = fv; break;
                    case "b": if (num) x.Border = fv; break;
                    case "s": if (num) x.Shadow = fv; break;
                    case "o": if (num) x.Opacity = fv; break;
                    case "m": x.Mirror = v == "1" ? 1 : 0; break;
                    case "bc": { uint c; if (uint.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out c)) x.BorderColor = c; break; }
                    case "sh": { int n; if (int.TryParse(v, out n)) x.Shape = Math.Max(0, Math.Min(2, n)); break; }
                }
                if (cam) l.Camera = x; else l.Screen = x;
                seen++;
            }
            Sanitize(ref l.Screen);
            Sanitize(ref l.Camera);
            if (l.Aspect < 0.2f || l.Aspect > 6f) l.Aspect = 16f / 9f;
            return seen >= 8;
        }

        static void Sanitize(ref RecLayer l)
        {
            l.W = (float)RecGeometry.Clamp(l.W, 0.02, 1); l.H = (float)RecGeometry.Clamp(l.H, 0.02, 1);
            l.X = (float)RecGeometry.Clamp(l.X, -l.W * 0.5, 1 - l.W * 0.5); l.Y = (float)RecGeometry.Clamp(l.Y, -l.H * 0.5, 1 - l.H * 0.5);
            l.Radius = (float)RecGeometry.Clamp(l.Radius, 0, 0.5); l.Zoom = (float)RecGeometry.Clamp(l.Zoom, 1, 4);
            l.PanX = (float)RecGeometry.Clamp(l.PanX, 0, 1); l.PanY = (float)RecGeometry.Clamp(l.PanY, 0, 1);
            l.Border = (float)RecGeometry.Clamp(l.Border, 0, 0.02); l.Shadow = (float)RecGeometry.Clamp(l.Shadow, 0, 1);
            l.Opacity = (float)RecGeometry.Clamp(l.Opacity, 0, 1);
        }

        /// <summary>Moves a layout made for one video shape onto another: boxes keep their place and their
        /// shape in pixels (a circle stays a circle), shrinking only when they would no longer fit.</summary>
        public static RecLayout Adapt(RecLayout l, float aspect)
        {
            if (aspect < 0.2f || aspect > 6f || Math.Abs(aspect - l.Aspect) < 0.002f) { l.Aspect = aspect > 0.2f && aspect < 6f ? aspect : l.Aspect; return l; }
            l.Camera = AdaptLayer(l.Camera, l.Aspect, aspect);
            if (!(l.Screen.X <= 0.002f && l.Screen.Y <= 0.002f && l.Screen.W >= 0.996f && l.Screen.H >= 0.996f))
                l.Screen = AdaptLayer(l.Screen, l.Aspect, aspect);
            l.Aspect = aspect;
            return l;
        }

        static RecLayer AdaptLayer(RecLayer x, float from, float to)
        {
            bool full = x.X <= 0.002f && x.Y <= 0.002f && x.W >= 0.996f && x.H >= 0.996f;
            if (full) return x;
            // in units of the video's height: width scales with the aspect
            double w = x.W * from, h = x.H;
            double cx = x.X + x.W / 2, cy = x.Y + x.H / 2;
            double nw = w / to;
            if (nw > 0.98) { double k = 0.98 / nw; nw *= k; h *= k; }
            x.W = (float)nw; x.H = (float)h;
            x.X = (float)RecGeometry.Clamp(cx - nw / 2, 0, 1 - nw);
            x.Y = (float)RecGeometry.Clamp(cy - h / 2, 0, 1 - h);
            return x;
        }
    }

    /// <summary>Critically damped springs that move a layout towards its target, one video frame at a time.
    /// Interrupting is free: a new target just changes where the springs pull.</summary>
    internal sealed class RecMotion
    {
        const int N = RecLayer.Floats * 2 + 1;   // both layers + "camera alive"
        readonly float[] pos = new float[N], vel = new float[N], target = new float[N];
        bool started;
        public RecLayout Current;

        public void SetTarget(RecLayout l, float cameraAlive)
        {
            for (int i = 0; i < RecLayer.Floats; i++) { target[i] = l.Screen.Get(i); target[RecLayer.Floats + i] = l.Camera.Get(i); }
            target[N - 1] = cameraAlive;
            // the parts that don't animate switch at once
            Current.Background = l.Background;
            Current.Screen.Mirror = l.Screen.Mirror; Current.Camera.Mirror = l.Camera.Mirror;
            Current.Screen.BorderColor = l.Screen.BorderColor; Current.Camera.BorderColor = l.Camera.BorderColor;
            Current.Screen.Shape = l.Screen.Shape; Current.Camera.Shape = l.Camera.Shape;
            Current.Fast = l.Fast;
            if (!started) { Snap(); started = true; }
        }

        public void Snap()
        {
            for (int i = 0; i < N; i++) { pos[i] = target[i]; vel[i] = 0; }
            Write();
        }

        public float CameraAlive { get { return pos[N - 1]; } }

        /// <summary>Advances by <paramref name="dt"/> seconds. Response: about how long a move takes (seconds).</summary>
        public void Step(double dt, double response)
        {
            if (dt <= 0) return;
            dt = Math.Min(dt, 0.25);
            double w = 2 * Math.PI / Math.Max(0.05, response);
            int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.004));
            double h = dt / steps;
            for (int s = 0; s < steps; s++)
                for (int i = 0; i < N; i++)
                {
                    double a = w * w * (target[i] - pos[i]) - 2 * w * vel[i];
                    vel[i] += (float)(a * h);
                    pos[i] += (float)(vel[i] * h);
                }
            Write();
        }

        void Write()
        {
            for (int i = 0; i < RecLayer.Floats; i++) { Current.Screen.Set(i, pos[i]); Current.Camera.Set(i, pos[RecLayer.Floats + i]); }
        }
    }

    /// <summary>What the recorder tells the dock, many times a second.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RecStatus
    {
        public int CamState;            // RecCamState
        public int CamW, CamH, CamFps100;
        public int CamLatencyMs;
        public float MicPeak, SysPeak;  // 0..1, decaying
        public int Recording;           // 1 once frames are being written
        public long Media;              // recorded length so far, 100 ns
        public long Frames, Dropped;
        public int OutW, OutH;
    }

    internal static class RecCamState
    {
        public const int Off = 0, Starting = 1, Live = 2, Busy = 3, Denied = 4, Lost = 5, NotFound = 6;

        public static string Describe(int s)
        {
            switch (s)
            {
                case Starting: return "Starting the camera…";
                case Live: return null;
                case Busy: return "The camera is in use by another app, or Windows couldn't start it";
                case Denied: return "Windows is blocking the camera for desktop apps";
                case Lost: return "The camera was disconnected · it comes back when you plug it in";
                case NotFound: return "That camera isn't connected";
                default: return null;
            }
        }
    }

    /// <summary>
    /// Shared memory between the dock and the recorder process: the layout (dock → recorder), the status
    /// (recorder → dock) and a small copy of the camera picture for the dock's previews (recorder → dock).
    /// Each part is guarded by a sequence number (odd while being written), so neither side ever waits.
    /// </summary>
    internal sealed unsafe class RecChannel : IDisposable
    {
        const int Magic = 0x43455242;            // "BREC"
        public const int PreviewMaxW = 960, PreviewMaxH = 960;
        const int OffLayoutSeq = 8, OffLayout = 64;
        const int OffStatusSeq = 512, OffStatus = 576;
        const int OffPreviewSeq = 1024, OffPreviewW = 1028, OffPreviewH = 1032, OffPreview = 2048;
        const int Size = OffPreview + PreviewMaxW * PreviewMaxH * 4;

        MemoryMappedFile file;
        MemoryMappedViewAccessor view;
        byte* p;

        public string Name { get; private set; }

        RecChannel() { }

        public static RecChannel Create(string name)
        {
            var c = new RecChannel { Name = name };
            c.file = MemoryMappedFile.CreateNew(name, Size);
            c.Map();
            *(int*)c.p = Magic;
            *(int*)(c.p + 4) = 1;
            return c;
        }

        public static RecChannel Open(string name)
        {
            var c = new RecChannel { Name = name };
            c.file = MemoryMappedFile.OpenExisting(name);
            c.Map();
            if (*(int*)c.p != Magic) { c.Dispose(); throw new InvalidOperationException("Not a recorder channel"); }
            return c;
        }

        void Map()
        {
            view = file.CreateViewAccessor(0, Size);
            byte* b = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref b);
            p = b + view.PointerOffset;
        }

        int* Seq(int off) { return (int*)(p + off); }

        static void Begin(int* seq) { Interlocked.Increment(ref *seq); }
        static void End(int* seq) { Interlocked.Increment(ref *seq); }

        // ---- layout ----

        public void WriteLayout(RecLayout l)
        {
            int* s = Seq(OffLayoutSeq);
            Begin(s);
            *(RecLayout*)(p + OffLayout) = l;
            End(s);
        }

        /// <summary>The layout, when it changed since <paramref name="seen"/>.</summary>
        public bool ReadLayout(ref int seen, out RecLayout l)
        {
            l = new RecLayout();
            int* s = Seq(OffLayoutSeq);
            for (int tries = 0; tries < 8; tries++)
            {
                int a = Volatile.Read(ref *s);
                if (a == seen) return false;
                if ((a & 1) != 0) { Thread.SpinWait(20); continue; }
                l = *(RecLayout*)(p + OffLayout);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref *s) == a) { seen = a; return a != 0; }
            }
            return false;
        }

        // ---- status ----

        public void WriteStatus(RecStatus st)
        {
            int* s = Seq(OffStatusSeq);
            Begin(s);
            *(RecStatus*)(p + OffStatus) = st;
            End(s);
        }

        public RecStatus ReadStatus()
        {
            int* s = Seq(OffStatusSeq);
            var st = new RecStatus();
            for (int tries = 0; tries < 8; tries++)
            {
                int a = Volatile.Read(ref *s);
                if ((a & 1) != 0) { Thread.SpinWait(20); continue; }
                st = *(RecStatus*)(p + OffStatus);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref *s) == a) break;
            }
            return st;
        }

        // ---- camera preview (BGRA, top-down, rows of w * 4 bytes) ----

        public byte* BeginPreview(int w, int h)
        {
            int* s = Seq(OffPreviewSeq);
            Begin(s);
            *(int*)(p + OffPreviewW) = w;
            *(int*)(p + OffPreviewH) = h;
            return p + OffPreview;
        }

        public void EndPreview() { End(Seq(OffPreviewSeq)); }

        /// <summary>Copies a new preview frame (if there is one since <paramref name="seen"/>) into <paramref name="into"/>.</summary>
        public bool ReadPreview(ref int seen, ref byte[] into, out int w, out int h)
        {
            w = h = 0;
            int* s = Seq(OffPreviewSeq);
            for (int tries = 0; tries < 4; tries++)
            {
                int a = Volatile.Read(ref *s);
                if (a == seen || a == 0) return false;
                if ((a & 1) != 0) { Thread.Sleep(0); continue; }
                w = *(int*)(p + OffPreviewW);
                h = *(int*)(p + OffPreviewH);
                if (w <= 0 || h <= 0 || w > PreviewMaxW || h > PreviewMaxH) return false;
                int n = w * h * 4;
                if (into == null || into.Length < n) into = new byte[n];
                Marshal.Copy((IntPtr)(p + OffPreview), into, 0, n);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref *s) == a) { seen = a; return true; }
            }
            return false;
        }

        public void Dispose()
        {
            if (view != null)
            {
                if (p != null) { try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch (Exception) { } p = null; }
                view.Dispose();
                view = null;
            }
            if (file != null) { file.Dispose(); file = null; }
        }
    }
}
