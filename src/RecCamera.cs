using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>A camera Windows knows about: its name and the link that opens it.</summary>
    internal sealed class CamDevice
    {
        public string Name, Link;
        public override string ToString() { return Name; }
    }

    /// <summary>
    /// The camera side of the recorder: one camera through Media Foundation's source reader, which decodes
    /// whatever the camera sends (MJPEG, YUY2, NV12) into BGRA. Runs on its own thread; the video thread takes the
    /// newest picture whenever it draws a frame, and a small copy goes to the dock for the bubble and the editor.
    ///
    /// A camera that is unplugged, taken by another app or blocked is not an error for the recording: the state
    /// says what happened, the layer fades out, and the camera is tried again every couple of seconds.
    /// </summary>
    internal sealed unsafe class RecCamera : IDisposable
    {
        readonly string link;
        readonly int wantHeight;
        readonly Action<string> log;
        readonly RecChannel channel;
        Thread thread;
        volatile bool stop;
        IntPtr source, reader;

        readonly object gate = new object();
        byte[] front = new byte[0], back = new byte[0];
        int frontW, frontH;
        long frontSeq, frontAt;
        long latency = -1;                       // smoothed capture-to-arrival delay, 100 ns
        int fps100;
        long fpsFrames, fpsSince;

        public volatile int State = RecCamState.Starting;
        public string Name { get; private set; }

        public RecCamera(string link, int wantHeight, RecChannel channel, Action<string> log)
        {
            this.link = link;
            this.wantHeight = wantHeight <= 0 ? 1080 : wantHeight;
            this.channel = channel;
            this.log = log;
        }

        public void Start()
        {
            thread = new Thread(Run) { Name = "Bontot.Recorder.Camera", IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        /// <summary>Sequence number of the newest picture (0 = none yet).</summary>
        public long Seq { get { lock (gate) return frontSeq; } }
        /// <summary>When the newest picture arrived (performance counter, 100 ns).</summary>
        public long LastAt { get { lock (gate) return frontAt; } }
        public long Latency { get { return Interlocked.Read(ref latency); } }
        public int Fps100 { get { return fps100; } }
        public int Width { get { lock (gate) return frontW; } }
        public int Height { get { lock (gate) return frontH; } }

        /// <summary>Hands the newest picture to <paramref name="use"/> (data, width, height, pitch) while it can't change.</summary>
        public long Use(Action<IntPtr, int, int, int> use)
        {
            lock (gate)
            {
                if (frontSeq == 0 || frontW <= 0) return 0;
                fixed (byte* p = front) use((IntPtr)p, frontW, frontH, frontW * 4);
                return frontSeq;
            }
        }

        // ------------------------------------------------------------------ the loop

        /// <summary>The camera link of the built-in test picture (tests and demos without a camera).</summary>
        public const string TestLink = "test:pattern";

        void Run()
        {
            if (link == TestLink) { Pattern(); return; }
            DateTime retry = DateTime.MinValue;
            bool everLive = false;
            while (!stop)
            {
                try
                {
                    Open();
                    Read(ref everLive);
                }
                catch (RecException ex)
                {
                    int s = ex.Hr == Com.E_ACCESSDENIED ? RecCamState.Denied
                        : ex.Hr == NotFoundHr ? RecCamState.NotFound
                        : everLive ? RecCamState.Lost : RecCamState.Busy;
                    if (State != s) log("camera: " + ex.Message + " -> " + StateName(s));
                    State = s;
                }
                catch (Exception ex)
                {
                    if (State != RecCamState.Busy) log("camera: " + ex);
                    State = everLive ? RecCamState.Lost : RecCamState.Busy;
                }
                finally { Close(); }
                if (stop) break;
                // try again in a moment (unplugged and plugged back in, or freed by the other app)
                retry = DateTime.UtcNow.AddSeconds(2);
                while (!stop && DateTime.UtcNow < retry) Thread.Sleep(100);
            }
        }

        const int NotFoundHr = unchecked((int)0xC00D36D5);   // MF_E_NOT_FOUND-ish: no such device

        static string StateName(int s)
        {
            switch (s) { case RecCamState.Denied: return "blocked"; case RecCamState.NotFound: return "not connected"; case RecCamState.Lost: return "lost"; default: return "unavailable"; }
        }

        void Open()
        {
            IntPtr attrs = IntPtr.Zero, rattrs = IntPtr.Zero;
            try
            {
                Com.Check(MF.MFCreateAttributes(out attrs, 2), "MFCreateAttributes");
                MF.Set(attrs, MF.DevSourceType, MF.DevSourceVidcap);
                Com.Check(MF.SetString(attrs, MF.DevSourceLink, link), "Choose the camera");
                int hr = MF.MFCreateDeviceSource(attrs, out source);
                if (hr < 0) throw new RecException(hr == unchecked((int)0x80070002) || hr == unchecked((int)0x80070490) ? NotFoundHr : hr, "Open the camera");

                Com.Check(MF.MFCreateAttributes(out rattrs, 3), "MFCreateAttributes");
                MF.Set(rattrs, MF.ReaderAdvancedVideoProcessing, 1);
                MF.Set(rattrs, MF.LowLatency, 1);
                Com.Check(MF.MFCreateSourceReaderFromMediaSource(source, rattrs, out reader), "Start the camera");
                PickMode();
            }
            finally { Com.Release(ref attrs); Com.Release(ref rattrs); }
        }

        /// <summary>The camera's own mode closest to the wanted height at about 30 frames a second, then BGRA out.</summary>
        void PickMode()
        {
            IntPtr best = IntPtr.Zero;
            double bestScore = double.MaxValue;
            uint bw = 0, bh = 0, bn = 0, bd = 1;
            Guid bsub = Guid.Empty;
            try
            {
                for (uint i = 0; i < 400; i++)
                {
                    IntPtr t;
                    if (MF.NativeTypeOf(reader, MF.FirstVideoStream, i, out t) < 0) break;
                    uint w, h, n, d;
                    Guid sub;
                    MF.GetPair(t, MF.FrameSize, out w, out h);
                    MF.GetPair(t, MF.FrameRate, out n, out d);
                    MF.Get(t, MF.Subtype, out sub);
                    double fps = d > 0 ? (double)n / d : 0;
                    double score = Math.Abs((double)h - wantHeight) * 10;
                    if (h > wantHeight) score += 50;                     // bigger than asked costs more than it gives
                    if (fps < 23.5) score += 6000;                       // slideshow
                    else if (fps > 31) score += 150 + (fps - 31);        // 60 fps costs CPU and isn't needed for a face
                    else score += (31 - fps) * 4;
                    if (sub == MF.Mjpg) score += 2;                      // decoding costs a little; raw is free
                    else if (sub != MF.Nv12 && sub != MF.Yuy2) score += 30;
                    if (w == 0 || h == 0) score = double.MaxValue;
                    if (score < bestScore) { Com.Release(ref best); best = t; bestScore = score; bw = w; bh = h; bn = n; bd = d; bsub = sub; }
                    else Com.Release(ref t);
                }
                if (best == IntPtr.Zero) throw new RecException(-1, "The camera has no picture modes");
                Com.Check(MF.SetCurrentType(reader, MF.FirstVideoStream, best), "Choose the camera mode");
                log("camera mode " + bw + "x" + bh + " @" + (bd > 0 ? (double)bn / bd : 0).ToString("0.##") + " fps, " + SubName(bsub));
            }
            finally { Com.Release(ref best); }

            IntPtr outType = IntPtr.Zero;
            try
            {
                Com.Check(MF.MFCreateMediaType(out outType), "MFCreateMediaType");
                MF.Set(outType, MF.MajorType, MF.TypeVideo);
                MF.Set(outType, MF.Subtype, MF.Rgb32);
                MF.SetPair(outType, MF.FrameSize, bw, bh);
                if (bn > 0) MF.SetPair(outType, MF.FrameRate, bn, bd);
                Com.Check(MF.SetCurrentType(reader, MF.FirstVideoStream, outType), "Convert the camera picture");
            }
            finally { Com.Release(ref outType); }
        }

        static string SubName(Guid g)
        {
            if (g == MF.Mjpg) return "MJPEG";
            if (g == MF.Nv12) return "NV12";
            if (g == MF.Yuy2) return "YUY2";
            return g.ToString();
        }

        void Read(ref bool everLive)
        {
            int w, h, stride;
            Format(out w, out h, out stride);

            fpsSince = RecNative.Now();
            fpsFrames = 0;
            int logged = 0;
            while (!stop)
            {
                uint actual, flags;
                long time;
                IntPtr sample;
                int hr = MF.ReadSample(reader, MF.FirstVideoStream, out actual, out flags, out time, out sample);
                if (stop) { Com.Release(ref sample); return; }
                if (hr < 0) throw new RecException(hr, "Read the camera");
                try
                {
                    if ((flags & MF.ReaderError) != 0) throw new RecException(-1, "The camera stopped");
                    if ((flags & MF.ReaderEndOfStream) != 0) throw new RecException(-1, "The camera ended");
                    if ((flags & 0x20 /* current media type changed */) != 0) Format(out w, out h, out stride);
                    if (sample == IntPtr.Zero) continue;
                    long now = RecNative.Now();
                    Take(sample, w, h, stride, now);
                    if (State != RecCamState.Live) { State = RecCamState.Live; log("camera live: " + w + "x" + h); }
                    everLive = true;
                    // capture time stamps are on the performance counter: their age is the camera's delay
                    long age = now - time;
                    if (age > 0 && age < 20000000)
                    {
                        long l = Interlocked.Read(ref latency);
                        Interlocked.Exchange(ref latency, l < 0 ? age : (l * 15 + age) / 16);
                        if (logged < 3) { logged++; log("camera delay " + age / 10000 + " ms"); }
                    }
                    fpsFrames++;
                    if (now - fpsSince >= 20000000)
                    {
                        fps100 = (int)(fpsFrames * 100L * 10000000 / (now - fpsSince));
                        fpsFrames = 0; fpsSince = now;
                    }
                }
                finally { Com.Release(ref sample); }
            }
        }

        /// <summary>A moving test picture at 30 fps: colour bars, a grid and a bar that sweeps across.</summary>
        void Pattern()
        {
            int w = 1280, h = 720;
            Name = "Test pattern";
            long start = RecNative.Now(), n = 0;
            while (!stop)
            {
                if (back.Length != w * h * 4) back = new byte[w * h * 4];
                int sweep = (int)(n * 12 % w);
                fixed (byte* d = back)
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* o = d + (long)y * w * 4;
                        for (int x = 0; x < w; x++, o += 4)
                        {
                            int band = x * 7 / w;
                            byte r = (byte)((band & 1) != 0 ? 230 : 40), g = (byte)((band & 2) != 0 ? 210 : 50), b = (byte)((band & 4) != 0 ? 240 : 60);
                            if (y % 90 < 2 || x % 90 < 2) { r = g = b = 255; }
                            if (Math.Abs(x - sweep) < 18) { r = 255; g = 80; b = 80; }
                            double dx = x - w / 2.0, dy = y - h / 2.0;
                            if (dx * dx + dy * dy < 160 * 160) { r = (byte)(r / 2 + 100); g = (byte)(g / 2 + 100); b = (byte)(b / 2 + 100); }
                            o[0] = b; o[1] = g; o[2] = r; o[3] = 255;
                        }
                    }
                }
                long now = RecNative.Now();
                lock (gate) { byte[] t = front; front = back; back = t; frontW = w; frontH = h; frontSeq++; frontAt = now; }
                Interlocked.Exchange(ref latency, 300000);
                fps100 = 3000;
                State = RecCamState.Live;
                Preview(w, h);
                n++;
                long next = start + n * 10000000L / 30;
                int ms = (int)((next - RecNative.Now()) / 10000);
                if (ms > 0) Thread.Sleep(ms);
            }
        }

        void Format(out int w, out int h, out int stride)
        {
            IntPtr cur;
            Com.Check(MF.CurrentTypeOf(reader, MF.FirstVideoStream, out cur), "Read the camera format");
            try
            {
                uint uw, uh, us;
                MF.GetPair(cur, MF.FrameSize, out uw, out uh);
                w = (int)uw; h = (int)uh;
                stride = MF.Get(cur, MF.DefaultStride, out us) ? unchecked((int)us) : w * 4;
            }
            finally { Com.Release(ref cur); }
            if (w <= 0 || h <= 0) throw new RecException(-1, "The camera sent no picture size");
        }

        void Take(IntPtr sample, int w, int h, int stride, long now)
        {
            IntPtr buffer = IntPtr.Zero, b2d = IntPtr.Zero;
            try
            {
                Com.Check(MF.BufferAt(sample, 0, out buffer), "Camera frame");
                int n = w * h * 4;
                if (back.Length != n) back = new byte[n];
                b2d = Com.Query(buffer, MF.Iid2DBuffer);
                IntPtr scan0; int pitch;
                bool locked2d = false;
                if (b2d != IntPtr.Zero && MF.Lock2D(b2d, out scan0, out pitch) >= 0) locked2d = true;
                else
                {
                    IntPtr data; uint max;
                    Com.Check(MF.Lock(buffer, out data, out max), "Camera frame");
                    pitch = stride;
                    scan0 = pitch < 0 ? data + (h - 1) * -pitch : data;
                }
                try
                {
                    fixed (byte* dst = back)
                    {
                        byte* src = (byte*)scan0;
                        int row = w * 4;
                        for (int y = 0; y < h; y++) Buffer.MemoryCopy(src + (long)y * pitch, dst + (long)y * row, row, row);
                    }
                }
                finally { if (locked2d) MF.Unlock2D(b2d); else MF.Unlock(buffer); }
            }
            finally { Com.Release(ref b2d); Com.Release(ref buffer); }

            lock (gate)
            {
                byte[] t = front; front = back; back = t;
                frontW = w; frontH = h;
                frontSeq++;
                frontAt = now;
            }
            Preview(w, h);
        }

        /// <summary>A smaller copy for the dock (at most 960 wide), averaged so it stays smooth.</summary>
        void Preview(int w, int h)
        {
            if (channel == null) return;
            int f = 1;
            while (w / f > RecChannel.PreviewMaxW || h / f > RecChannel.PreviewMaxH) f++;
            int pw = w / f, ph = h / f;
            byte[] src;
            lock (gate) src = front;   // the camera thread is the only writer: front stays put until the next Take
            fixed (byte* s = src)
            {
                byte* d = channel.BeginPreview(pw, ph);
                try
                {
                    int row = w * 4;
                    if (f == 1) Buffer.MemoryCopy(s, d, (long)pw * ph * 4, (long)pw * ph * 4);
                    else
                    {
                        int div = f * f;
                        for (int y = 0; y < ph; y++)
                        {
                            byte* o = d + (long)y * pw * 4;
                            for (int x = 0; x < pw; x++)
                            {
                                int b = 0, g = 0, r = 0;
                                for (int j = 0; j < f; j++)
                                {
                                    byte* q = s + (long)(y * f + j) * row + x * f * 4;
                                    for (int i = 0; i < f; i++, q += 4) { b += q[0]; g += q[1]; r += q[2]; }
                                }
                                o[0] = (byte)(b / div); o[1] = (byte)(g / div); o[2] = (byte)(r / div); o[3] = 255;
                                o += 4;
                            }
                        }
                    }
                }
                finally { channel.EndPreview(); }
            }
        }

        void Close()
        {
            Com.Release(ref reader);
            if (source != IntPtr.Zero) { try { MF.SourceShutdown(source); } catch (Exception) { } }
            Com.Release(ref source);
        }

        public void Dispose()
        {
            stop = true;
            // a blocked read returns at the next picture; a camera that stalled is shut down under it
            if (thread != null && !thread.Join(800))
            {
                IntPtr s = source;
                if (s != IntPtr.Zero) { try { MF.SourceShutdown(s); } catch (Exception) { } }
                thread.Join(2000);
            }
        }

        // ------------------------------------------------------------------ the list of cameras

        /// <summary>The cameras connected right now (built-in first, the way Windows lists them).</summary>
        public static List<CamDevice> Find()
        {
            var list = new List<CamDevice>();
            bool up = MF.MFStartup(MF.Version, 1 /* lite */) >= 0;
            IntPtr attrs = IntPtr.Zero, arr = IntPtr.Zero;
            uint count = 0;
            try
            {
                Com.Check(MF.MFCreateAttributes(out attrs, 1), "MFCreateAttributes");
                MF.Set(attrs, MF.DevSourceType, MF.DevSourceVidcap);
                if (MF.MFEnumDeviceSources(attrs, out arr, out count) < 0) return list;
                for (uint i = 0; i < count; i++)
                {
                    IntPtr act = Marshal.ReadIntPtr(arr, (int)i * IntPtr.Size);
                    try
                    {
                        string name = MF.GetString(act, MF.DevSourceName), lnk = MF.GetString(act, MF.DevSourceLink);
                        if (!string.IsNullOrEmpty(lnk)) list.Add(new CamDevice { Name = string.IsNullOrEmpty(name) ? "Camera" : name, Link = lnk });
                    }
                    finally { Com.Release(ref act); }
                }
            }
            catch (Exception) { }
            finally
            {
                if (arr != IntPtr.Zero) Marshal.FreeCoTaskMem(arr);
                Com.Release(ref attrs);
                if (up) MF.MFShutdown();
            }
            return list;
        }
    }

    internal static unsafe partial class MF
    {
        public const uint FirstVideoStream = 0xFFFFFFFC;
        public static Guid DevSourceType = new Guid("C60AC5FE-252A-478F-A0EF-BC8FA5F7CAD3");
        public static Guid DevSourceVidcap = new Guid("8AC3587A-4AE7-42D8-99E0-0A6013EEF90F");
        public static Guid DevSourceLink = new Guid("58F0AAD8-22BF-4F8A-BB3D-D2C4978C6E2F");
        public static Guid DevSourceName = new Guid("60D0E559-52F8-4FA2-BBCE-ACDB34A8EC01");
        public static Guid ReaderAdvancedVideoProcessing = new Guid("0F81DA2C-B537-4672-A8B2-A681B17307A3");
        public static Guid LowLatency = new Guid("9C27891A-ED7A-40E1-88E8-B22727A024EE");
        public static Guid DefaultStride = new Guid("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        public static Guid Mjpg = new Guid(0x47504A4D, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
        public static Guid Yuy2 = new Guid(0x32595559, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

        [DllImport("mf.dll")] public static extern int MFEnumDeviceSources(IntPtr attributes, out IntPtr activates, out uint count);
        [DllImport("mf.dll")] public static extern int MFCreateDeviceSource(IntPtr attributes, out IntPtr source);
        [DllImport("mfreadwrite.dll")] public static extern int MFCreateSourceReaderFromMediaSource(IntPtr source, IntPtr attributes, out IntPtr reader);

        // IMFAttributes::SetString
        public static int SetString(IntPtr a, Guid key, string v) { return Vt<Com.FnGS>.At(a, 25)(a, ref key, v); }

        // IMFSourceReader
        public static int NativeTypeOf(IntPtr r, uint stream, uint index, out IntPtr type) { return Vt<Com.FnUUOutP>.At(r, 5)(r, stream, index, out type); }
        public static int CurrentTypeOf(IntPtr r, uint stream, out IntPtr type) { return Vt<Com.FnUOutP>.At(r, 6)(r, stream, out type); }
        public static int SetCurrentType(IntPtr r, uint stream, IntPtr type) { return Vt<Com.FnUPP>.At(r, 7)(r, stream, IntPtr.Zero, type); }

        // IMFMediaSource::Shutdown
        public static int SourceShutdown(IntPtr s) { return Vt<Com.Fn>.At(s, 12)(s); }

        // IMF2DBuffer
        public static int Lock2D(IntPtr b, out IntPtr scan0, out int pitch) { return Vt<Com.FnOutPOutI>.At(b, 3)(b, out scan0, out pitch); }
        public static void Unlock2D(IntPtr b) { Vt<Com.Fn>.At(b, 4)(b); }
    }

    internal static unsafe partial class Com
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnGS(IntPtr self, ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FnOutPOutI(IntPtr self, out IntPtr a, out int b);
    }
}
