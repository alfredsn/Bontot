using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// Mouse clicks for the click highlight: a small thread looks at the buttons every 8 ms and notes each press
    /// with where the pointer was and when. (Polling instead of a mouse hook: a hook that is slow even once gets
    /// dropped by Windows, and it would sit in the path of every mouse move on the computer.)
    /// </summary>
    internal sealed class RecClicks : IDisposable
    {
        public struct Click { public int X, Y; public long At; }

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);

        public const long Life = 4500000;                // a ripple lasts 0.45 s
        readonly object gate = new object();
        readonly Click[] ring = new Click[8];
        int next, count;
        readonly Thread thread;
        volatile bool stop;

        public RecClicks()
        {
            thread = new Thread(Run) { Name = "Bontot.Recorder.Clicks", IsBackground = true };
            thread.Start();
        }

        void Run()
        {
            bool wasL = true, wasR = true;   // a button already down at the start is not a click
            while (!stop)
            {
                Thread.Sleep(8);
                bool l = (GetAsyncKeyState(0x01) & 0x8000) != 0, r = (GetAsyncKeyState(0x02) & 0x8000) != 0;
                if ((l && !wasL) || (r && !wasR))
                {
                    POINT p;
                    if (GetCursorPos(out p))
                        lock (gate)
                        {
                            ring[next] = new Click { X = p.X, Y = p.Y, At = RecNative.Now() };
                            next = (next + 1) % ring.Length;
                            count = Math.Min(ring.Length, count + 1);
                        }
                }
                wasL = l; wasR = r;
            }
        }

        /// <summary>The clicks of the last <see cref="Life"/>, newest last; returns how many went into <paramref name="into"/>.</summary>
        public int Recent(long now, Click[] into)
        {
            int n = 0;
            lock (gate)
            {
                for (int i = count; i >= 1 && n < into.Length; i--)
                {
                    Click c = ring[(next - i + ring.Length) % ring.Length];
                    if (now - c.At >= 0 && now - c.At < Life) into[n++] = c;
                }
            }
            return n;
        }

        /// <summary>Where the captured picture's top-left corner is on the screen (physical pixels).</summary>
        public static POINT Origin(IntPtr window, IntPtr monitor)
        {
            var o = new POINT();
            if (window != IntPtr.Zero)
            {
                RECT r;
                if (DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out r, Marshal.SizeOf(typeof(RECT))) == 0 || GetWindowRect(window, out r))
                { o.X = r.Left; o.Y = r.Top; }
            }
            else if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (GetMonitorInfo(monitor, ref mi)) { o.X = mi.rcMonitor.Left; o.Y = mi.rcMonitor.Top; }
            }
            return o;
        }

        public void Dispose()
        {
            stop = true;
            thread.Join(500);
        }
    }
}
