using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Bontot
{
    /// <summary>What to record and how; filled from the recorder process's command line (see RecEngine).</summary>
    internal sealed class RecJob
    {
        public string Out;
        public IntPtr Monitor, Window;
        public int CropX, CropY, CropW, CropH;   // part of the monitor or window, in its pixels; CropW = 0: all of it
        public int Fps = 60;
        public int MaxHeight;                    // 0 = the size on screen; else scaled down to at most this height
        public int Quality = 1;                  // 0 standard, 1 high, 2 best
        public int Bitrate;                      // bits per second; 0 = from Quality
        public bool Hevc, SystemAudio = true, Mic, Cursor = true, Border;
        public bool Fragmented = true, Remux = true;
        public bool Warp, Software;              // tests: no GPU, no hardware encoder
        public int Seconds;                      // tests: stop by itself after this long
        public string MicId;                     // a chosen microphone (endpoint id); empty = the default one
        public bool Tracks;                      // also system sound and microphone on tracks of their own
        public string CameraLink;                // the camera (symbolic link); empty = no camera
        public int CameraHeight = 1080;          // the camera mode asked for
        public int SyncMs;                       // added to the camera's own delay when lining up the microphone
        public bool CameraIso;                   // also save the camera on its own, as a second file
        public bool Clicks;                      // a ripple where the mouse is clicked
        public uint ClickColor = 0xFF5CC8FF;
        public bool NoCompose;                   // tests: the plain screen path, no layers
        public string LayoutText;                // the layout to start with (the dock updates it live)

        public RecJob Clone() { return (RecJob)MemberwiseClone(); }
    }

    /// <summary>The recording's clock. Media time 0 is the moment the recording starts; time spent paused is cut out.
    /// Every video frame and sound packet is placed by its own performance-counter stamp, so picture and sound
    /// stay together however late their threads run.</summary>
    internal sealed class RecClock
    {
        readonly object gate = new object();
        long start = -1, pausedAt = -1, pausedTotal, end = -1;

        public void Start(long now) { lock (gate) if (start < 0) start = now; }

        public bool Started { get { lock (gate) return start >= 0; } }
        public bool Paused { get { lock (gate) return pausedAt >= 0; } }
        public bool Ended { get { lock (gate) return end >= 0; } }
        /// <summary>Frames and sound are being taken right now.</summary>
        public bool Running { get { lock (gate) return start >= 0 && pausedAt < 0 && end < 0; } }

        public void Pause(long now) { lock (gate) if (start >= 0 && pausedAt < 0 && end < 0) pausedAt = now; }

        public void Resume(long now)
        {
            lock (gate)
            {
                if (pausedAt < 0) return;
                pausedTotal += Math.Max(0, now - pausedAt);
                pausedAt = -1;
            }
        }

        /// <summary>Ends the recording at this moment; returns the final length.</summary>
        public long End(long now)
        {
            lock (gate)
            {
                if (start < 0) { start = now; }
                if (end < 0) end = MediaLocked(now);
                return end;
            }
        }

        public long Length { get { lock (gate) return end; } }

        /// <summary>The computer slept or stalled: that stretch is not part of the recording.</summary>
        public void Skip(long gap) { lock (gate) if (start >= 0 && pausedAt < 0 && gap > 0) pausedTotal += gap; }

        /// <summary>Media time (100 ns) of a moment on the performance counter; negative before the start.
        /// A moment inside a pause maps to where the pause began, one after the end to the end.</summary>
        public long Media(long qpc) { lock (gate) return MediaLocked(qpc); }

        long MediaLocked(long qpc)
        {
            if (start < 0) return -1;
            if (pausedAt >= 0 && qpc > pausedAt) qpc = pausedAt;
            long m = qpc - start - pausedTotal;
            if (end >= 0 && m > end) m = end;
            return m;
        }

        /// <summary>Like <see cref="Media"/> but keeps counting through a pause (how long ago the pause point was).</summary>
        public long MediaUnfrozen(long qpc) { lock (gate) return start < 0 ? -1 : qpc - start - pausedTotal; }
    }

    /// <summary>The MP4 file: one H.264 or HEVC video stream and, with sound, one AAC stream, through Media
    /// Foundation's sink writer. Safe to call from the video and audio threads.</summary>
    internal sealed class RecWriter : IDisposable
    {
        public const int AudioRate = 48000, AudioChannels = 2;

        readonly object gate = new object();
        IntPtr writer;
        uint video;
        uint[] audio = new uint[0];
        bool finished;

        public bool HasAudio { get; private set; }
        /// <summary>Sound tracks in the file: 1 (the mix) or 3 (mix, system sound, microphone).</summary>
        public int AudioTracks { get { return audio.Length; } }
        public bool Hardware { get; private set; }
        public string Encoder { get; private set; }
        public int Bitrate { get; private set; }
        public string File { get; private set; }

        /// <summary>Opens the file with the best encoder that accepts the format: the GPU's, then Windows' software
        /// encoder; each first with the recorder's rate settings, then with the encoder's own defaults.</summary>
        public static RecWriter Open(RecJob job, string file, IntPtr manager, int w, int h, bool nv12, bool withAudio, Action<string> log)
        {
            RecException last = null;
            bool[] hardware = job.Software ? new[] { false } : new[] { true, false };
            foreach (bool hw in hardware)
                foreach (bool tuned in new[] { true, false })
                {
                    var wr = new RecWriter();
                    try
                    {
                        wr.Create(job, file, manager, w, h, nv12, withAudio, hw, tuned);
                        return wr;
                    }
                    catch (RecException ex)
                    {
                        last = ex;
                        log("encoder (" + (hw ? "hardware" : "software") + (tuned ? ", tuned" : ", defaults") + ") refused: " + ex.Message);
                        wr.Dispose();
                        try { if (System.IO.File.Exists(file)) System.IO.File.Delete(file); } catch (Exception) { }
                    }
                }
            throw last ?? new RecException(-1, "No video encoder");
        }

        /// <summary>Bits per second for a picture size and frame rate. Screens compress well (large flat areas), so
        /// the budget per pixel is lower than for camera video.</summary>
        public static int PickBitrate(RecJob job, int w, int h)
        {
            if (job.Bitrate > 0) return Math.Max(500000, Math.Min(120000000, job.Bitrate));
            double perPixel = job.Quality <= 0 ? 0.045 : job.Quality == 1 ? 0.085 : 0.16;
            if (job.Hevc) perPixel *= 0.65;
            // doubling the frame rate needs about 1.5 times the bits, not twice
            double rate = 30 * Math.Pow(Math.Max(1, job.Fps) / 30.0, 0.6);
            double bits = (double)w * h * rate * perPixel;
            return (int)Math.Max(1500000, Math.Min(80000000, bits));
        }

        void Create(RecJob job, string file, IntPtr manager, int w, int h, bool nv12, bool withAudio, bool hw, bool tuned)
        {
            File = file;
            Bitrate = PickBitrate(job, w, h);
            IntPtr attrs = IntPtr.Zero, vOut = IntPtr.Zero, vIn = IntPtr.Zero, enc = IntPtr.Zero, aOut = IntPtr.Zero, aIn = IntPtr.Zero;
            try
            {
                Com.Check(MF.MFCreateAttributes(out attrs, 6), "MFCreateAttributes");
                MF.Set(attrs, MF.HardwareTransforms, hw ? 1u : 0u);
                MF.Set(attrs, MF.DisableThrottling, 1);   // never block the capture: a slow encoder shows up as dropped frames
                if (manager != IntPtr.Zero) MF.SetUnknown(attrs, MF.D3DManager, manager);
                MF.Set(attrs, MF.ContainerType, job.Fragmented ? MF.ContainerFragmentedMp4 : MF.ContainerMp4);
                Com.Check(MF.MFCreateSinkWriterFromURL(file, IntPtr.Zero, attrs, out writer), "Create the video file");

                uint fps = (uint)job.Fps;
                Com.Check(MF.MFCreateMediaType(out vOut), "MFCreateMediaType");
                MF.Set(vOut, MF.MajorType, MF.TypeVideo);
                MF.Set(vOut, MF.Subtype, job.Hevc ? MF.Hevc : MF.H264);
                MF.Set(vOut, MF.AvgBitrate, (uint)Bitrate);
                MF.SetPair(vOut, MF.FrameSize, (uint)w, (uint)h);
                MF.SetPair(vOut, MF.FrameRate, fps, 1);
                MF.SetPair(vOut, MF.PixelAspect, 1, 1);
                MF.Set(vOut, MF.InterlaceMode, 2);                       // progressive
                MF.Set(vOut, MF.Mpeg2Profile, job.Hevc ? 1u : 100u);     // HEVC Main, H.264 High
                Colour(vOut, true);
                Com.Check(MF.AddStream(writer, vOut, out video), "Add the video stream");

                Com.Check(MF.MFCreateMediaType(out vIn), "MFCreateMediaType");
                MF.Set(vIn, MF.MajorType, MF.TypeVideo);
                MF.Set(vIn, MF.Subtype, nv12 ? MF.Nv12 : MF.Rgb32);
                MF.SetPair(vIn, MF.FrameSize, (uint)w, (uint)h);
                MF.SetPair(vIn, MF.FrameRate, fps, 1);
                MF.SetPair(vIn, MF.PixelAspect, 1, 1);
                MF.Set(vIn, MF.InterlaceMode, 2);
                MF.Set(vIn, MF.AllSamplesIndependent, 1);
                if (!nv12) MF.Set(vIn, MF.DefaultStride, (uint)(w * 4));   // top-down rows (RGB is bottom-up unless said)
                Colour(vIn, nv12);
                if (tuned)
                {
                    Com.Check(MF.MFCreateAttributes(out enc, 4), "MFCreateAttributes");
                    MF.Set(enc, MF.EncRateControl, 2);                   // unconstrained VBR: a still screen costs almost nothing
                    MF.Set(enc, MF.EncMeanBitrate, (uint)Bitrate);
                    MF.Set(enc, MF.EncGopSize, fps * 2);                 // a key frame every 2 s: quick seeking and editing
                    MF.Set(enc, MF.EncBFrames, 0);
                }
                Com.Check(MF.SetInputType(writer, video, vIn, enc), "Configure the video encoder");

                int tracks = withAudio ? (job.Tracks ? 3 : 1) : 0;
                audio = new uint[tracks];
                for (int t = 0; t < tracks; t++)
                {
                    Com.Release(ref aOut); Com.Release(ref aIn);
                    Com.Check(MF.MFCreateMediaType(out aOut), "MFCreateMediaType");
                    MF.Set(aOut, MF.MajorType, MF.TypeAudio);
                    MF.Set(aOut, MF.Subtype, MF.Aac);
                    MF.Set(aOut, MF.AudioBits, 16);
                    MF.Set(aOut, MF.AudioRate, AudioRate);
                    MF.Set(aOut, MF.AudioChannels, AudioChannels);
                    MF.Set(aOut, MF.AudioBytesPerSecond, 24000);         // 192 kbit/s
                    MF.Set(aOut, MF.AacPayloadType, 0);
                    MF.Set(aOut, MF.AacProfileLevel, 0x29);
                    Com.Check(MF.AddStream(writer, aOut, out audio[t]), "Add the sound stream");
                    Com.Check(MF.MFCreateMediaType(out aIn), "MFCreateMediaType");
                    MF.Set(aIn, MF.MajorType, MF.TypeAudio);
                    MF.Set(aIn, MF.Subtype, MF.Pcm);
                    MF.Set(aIn, MF.AudioBits, 16);
                    MF.Set(aIn, MF.AudioRate, AudioRate);
                    MF.Set(aIn, MF.AudioChannels, AudioChannels);
                    MF.Set(aIn, MF.AudioBlockAlign, AudioChannels * 2);
                    MF.Set(aIn, MF.AudioBytesPerSecond, AudioRate * AudioChannels * 2);
                    MF.Set(aIn, MF.AllSamplesIndependent, 1);
                    Com.Check(MF.SetInputType(writer, audio[t], aIn, IntPtr.Zero), "Configure the sound encoder");
                    HasAudio = true;
                }
                Com.Check(MF.BeginWriting(writer), "Start the encoder");
                Identify();
            }
            finally
            {
                Com.Release(ref attrs); Com.Release(ref vOut); Com.Release(ref vIn); Com.Release(ref enc);
                Com.Release(ref aOut); Com.Release(ref aIn);
            }
        }

        /// <summary>HD colour (BT.709, video range), said out loud so players and editors don't have to guess.</summary>
        static void Colour(IntPtr type, bool yuv)
        {
            MF.Set(type, MF.VideoPrimaries, 2);          // BT.709
            MF.Set(type, MF.TransferFunction, 5);        // BT.709
            if (yuv)
            {
                MF.Set(type, MF.YuvMatrix, 1);           // BT.709
                MF.Set(type, MF.NominalRange, 2);        // 16-235
            }
            else MF.Set(type, MF.NominalRange, 1);       // 0-255
        }

        /// <summary>Which encoder the sink writer picked, for the log and the status line.</summary>
        void Identify()
        {
            Encoder = "unknown";
            IntPtr ex = Com.Query(writer, MF.IidSinkWriterEx);
            if (ex == IntPtr.Zero) return;
            try
            {
                for (uint i = 0; i < 8; i++)
                {
                    Guid category;
                    IntPtr transform;
                    if (MF.TransformFor(ex, video, i, out category, out transform) < 0) break;
                    try
                    {
                        if (category != MF.CategoryVideoEncoder) continue;
                        IntPtr a;
                        if (MF.TransformAttributes(transform, out a) < 0 || a == IntPtr.Zero) continue;
                        try
                        {
                            Encoder = MF.GetString(a, MF.FriendlyName) ?? "video encoder";
                            Hardware = MF.Has(a, MF.HardwareUrl);
                        }
                        finally { Com.Release(ref a); }
                    }
                    finally { Com.Release(ref transform); }
                }
            }
            finally { Com.Release(ref ex); }
        }

        public int WriteVideo(IntPtr sample) { lock (gate) return finished || writer == IntPtr.Zero ? 0 : MF.WriteSample(writer, video, sample); }
        public int WriteAudio(int track, IntPtr sample)
        {
            lock (gate) return finished || writer == IntPtr.Zero || track < 0 || track >= audio.Length ? 0 : MF.WriteSample(writer, audio[track], sample);
        }

        /// <summary>Flushes the encoders and completes the file. Can take a moment.</summary>
        public void Finish()
        {
            lock (gate)
            {
                if (finished || writer == IntPtr.Zero) return;
                finished = true;
                Com.Check(MF.Finalize(writer), "Finish the video file");
            }
        }

        public void Dispose()
        {
            lock (gate) Com.Release(ref writer);
        }
    }

    /// <summary>
    /// Picture side of the recorder: Windows.Graphics.Capture hands over each composed frame as a GPU texture, the
    /// GPU's video processor turns it into NV12 at the output size (scaling, letterboxing a resized window, colour
    /// conversion), and that texture goes straight to the encoder. Pixels never visit main memory.
    /// The output is a steady frame rate: every 1/fps slot gets the newest frame that belongs to it, and the
    /// last picture again while the screen stands still.
    /// One thread owns all of it (see <see cref="Run"/>).
    /// </summary>
    internal sealed unsafe class RecVideo : IDisposable
    {
        const int PoolFrames = 12;               // encoder input textures; all in use = the encoder can't keep up

        readonly RecJob job;
        readonly RecClock clock;
        readonly Action<string> log;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        IntPtr device, context, videoDevice, videoContext, manager;
        IntPtr enumerator, processor, stage, inView, black, allocator;
        readonly Dictionary<long, IntPtr> outViews = new Dictionary<long, IntPtr>();
        uint resetToken;
        bool warp;

        IDirect3DDevice winrtDevice;
        GraphicsCaptureItem item;
        Direct3D11CaptureFramePool pool;
        GraphicsCaptureSession session;

        int contentW, contentH;                  // what the capture delivers right now
        int stageW, stageH;                      // our copy of the last frame
        int outW, outH;                          // the video's size, fixed for the whole file
        RECT srcRect;                            // the part of the stage that is recorded
        long nextSlot;                           // next output frame to write
        bool stageValid, stageFresh;
        long lastLoop;
        volatile bool stop, sourceGone;

        RecCompose comp;                         // the layers (screen, camera); null = the plain screen path
        public volatile RecCamera Camera;        // set and swapped by the engine; may be null
        public RecChannel Channel;               // the layout comes from here, live
        readonly RecMotion motion = new RecMotion();
        RecLayout target;
        int layoutSeen;
        long camUploaded, animSlot = -1;

        public RecWriter Writer { get; private set; }
        public bool Layers { get { return comp != null; } }
        public int Width { get { return outW; } }
        public int Height { get { return outH; } }
        public bool GpuConvert { get { return processor != IntPtr.Zero; } }
        public bool SourceGone { get { return sourceGone; } }
        public long Frames, Repeats, Dropped;
        public volatile string Failure;          // set when the loop gave up

        public RecVideo(RecJob job, RecClock clock, Action<string> log)
        {
            this.job = job;
            this.clock = clock;
            this.log = log;
        }

        // ------------------------------------------------------------------ start-up

        /// <summary>Device, capture, converter and encoder. Throws a RecException with a plain reason.</summary>
        public void Init(bool withAudio)
        {
            CreateDevice();
            StartCapture();
            ChooseSizes();
            if (!job.NoCompose) comp = RecCompose.TryCreate(device, context, outW, outH, log);
            bool gpu;
            if (comp != null)
            {
                comp.SetScreen(stage);
                gpu = !job.Warp && BuildProcessor(comp.Canvas, outW, outH);
                if (!gpu) log("video processor not available: the canvas goes to the encoder pipeline as RGB");
            }
            else
            {
                gpu = !job.Warp && BuildProcessor(stage, stageW, stageH);
                if (!gpu)
                {
                    log("video processor not available: frames are converted by the encoder pipeline, no scaling");
                    // without a scaler the video keeps the source size
                    outW = Even(Math.Max(MinW, srcRect.Right - srcRect.Left));
                    outH = Even(Math.Max(MinH, srcRect.Bottom - srcRect.Top));
                }
            }
            target = StartLayout();
            if (job.Clicks && comp != null) clicks = new RecClicks();
            Writer = RecWriter.Open(job, job.Out, manager, outW, outH, gpu, withAudio, log);
            CreateAllocator(gpu);
            if (gpu) ConfigureProcessor(); else CreateBlack();
            log("video " + outW + "x" + outH + " @" + job.Fps + " fps, " + (Writer.Bitrate / 1000) + " kbit/s, encoder: " + Writer.Encoder
                + (Writer.Hardware ? " (hardware)" : " (software)") + ", convert: " + (gpu ? "GPU" : "pipeline") + (comp != null ? ", layers: GPU" : ", layers: off") + (warp ? ", WARP device" : ""));
        }

        void CreateDevice()
        {
            int[] levels = { 0xb100, 0xb000, 0xa100, 0xa000 };
            int level;
            int hr = -1;
            if (!job.Warp)
            {
                hr = D3D.D3D11CreateDevice(IntPtr.Zero, D3D.DriverHardware, IntPtr.Zero, D3D.CreateBgraSupport | D3D.CreateVideoSupport,
                    levels, (uint)levels.Length, D3D.SdkVersion, out device, out level, out context);
                if (hr < 0)   // an old driver may refuse the video flag
                    hr = D3D.D3D11CreateDevice(IntPtr.Zero, D3D.DriverHardware, IntPtr.Zero, D3D.CreateBgraSupport,
                        levels, (uint)levels.Length, D3D.SdkVersion, out device, out level, out context);
            }
            if (hr < 0)
            {
                // no usable GPU (a virtual machine, a remote session): Windows' software renderer still records
                warp = true;
                hr = D3D.D3D11CreateDevice(IntPtr.Zero, D3D.DriverWarp, IntPtr.Zero, D3D.CreateBgraSupport,
                    levels, (uint)levels.Length, D3D.SdkVersion, out device, out level, out context);
            }
            Com.Check(hr, "Start the graphics device");

            // the capture, the converter and the encoder all use this device from their own threads
            IntPtr mt = Com.Query(device, D3D.IidMultithread);
            if (mt != IntPtr.Zero) { D3D.SetMultithreadProtected(mt); Com.Release(ref mt); }
            IntPtr dxgi = Com.Query(device, D3D.IidDxgiDevice);
            if (dxgi == IntPtr.Zero) throw new RecException(Com.E_NOINTERFACE, "Start the graphics device");
            try
            {
                try { D3D.SetGpuThreadPriority(dxgi, 5); } catch (Exception) { }   // keeps frames coming while a game fills the GPU
                IntPtr inspectable;
                Com.Check(D3D.CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable), "Share the graphics device with the capture");
                try { winrtDevice = (IDirect3DDevice)Marshal.GetObjectForIUnknown(inspectable); }
                finally { Marshal.Release(inspectable); }
            }
            finally { Com.Release(ref dxgi); }

            Com.Check(MF.MFCreateDXGIDeviceManager(out resetToken, out manager), "MFCreateDXGIDeviceManager");
            Com.Check(MF.ResetDevice(manager, device, resetToken), "Give the graphics device to the encoder");
            if (!warp)
            {
                videoDevice = Com.Query(device, D3D.IidVideoDevice);
                videoContext = Com.Query(context, D3D.IidVideoContext);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void StartCapture()
        {
            if (!GraphicsCaptureSession.IsSupported()) throw new RecException(-1, "This version of Windows can't capture the screen");
            var interop = (IGraphicsCaptureItemInterop)System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            Guid iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");   // IGraphicsCaptureItem
            IntPtr raw;
            int hr = job.Window != IntPtr.Zero ? interop.CreateForWindow(job.Window, ref iid, out raw) : interop.CreateForMonitor(job.Monitor, ref iid, out raw);
            Com.Check(hr, job.Window != IntPtr.Zero ? "Capture that window" : "Capture that screen");
            try { item = (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(raw); }
            finally { Marshal.Release(raw); }

            SizeInt32 size = item.Size;
            if (size.Width <= 0 || size.Height <= 0) throw new RecException(-1, "The window has no visible area");
            contentW = size.Width; contentH = size.Height;
            item.Closed += delegate { sourceGone = true; wake.Set(); };
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, size);
            pool.FrameArrived += delegate { wake.Set(); };
            session = pool.CreateCaptureSession(item);
            Option("pointer", delegate { session.IsCursorCaptureEnabled = job.Cursor; });
            if (!job.Border) Option("border", NoBorder);
            Option("frame interval", FrameInterval);
            CreateStage(contentW, contentH);
            session.StartCapture();
        }

        /// <summary>Capture options that newer Windows versions added: missing ones are skipped.</summary>
        void Option(string name, Action set)
        {
            try { set(); }
            catch (Exception ex) { log("capture option '" + name + "' not available: " + ex.GetType().Name); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void NoBorder()
        {
            // Windows 11: no yellow frame around what is recorded (the recorder shows its own indicator)
            try
            {
                var op = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
                var done = new ManualResetEvent(false);
                op.Completed = delegate { done.Set(); };
                done.WaitOne(1500);
            }
            catch (Exception) { }
            session.IsBorderRequired = false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void FrameInterval()
        {
            // Windows 11 24H2: ask for frames up to about twice the recording rate, so every output slot has a fresh
            // one to choose from whatever the display's refresh rate is (the default caps the capture near 60 fps)
            long ticks = Math.Max(10000, 10000000L / job.Fps * 45 / 100);
            session.MinUpdateInterval = TimeSpan.FromTicks(ticks);
        }

        const int MinW = 256, MinH = 144;
        static int Even(int v) { return v & ~1; }

        /// <summary>The recorded part of the source and the video size. The size stays fixed for the whole file:
        /// a window that is resized later is fitted into it.</summary>
        void ChooseSizes()
        {
            int x = 0, y = 0, w = contentW, h = contentH;
            if (job.CropW > 0 && job.CropH > 0)
            {
                x = Math.Max(0, Math.Min(job.CropX, contentW - 2));
                y = Math.Max(0, Math.Min(job.CropY, contentH - 2));
                w = Math.Max(2, Math.Min(job.CropW, contentW - x));
                h = Math.Max(2, Math.Min(job.CropH, contentH - y));
            }
            srcRect.Left = x; srcRect.Top = y; srcRect.Right = x + w; srcRect.Bottom = y + h;
            double scale = 1;
            int cap = job.MaxHeight > 0 ? job.MaxHeight : 0;
            if (cap > 0 && h > cap) scale = (double)cap / h;
            // H.264 hardware encoders stop at 4096 x 2304 (level 5.2); HEVC goes to 8192 x 4320
            int maxW = job.Hevc ? 8192 : 4096, maxH = job.Hevc ? 4320 : 2304;
            if (w * scale > maxW) scale = (double)maxW / w;
            if (h * scale > maxH) scale = (double)maxH / h;
            outW = Even(Math.Max(MinW, (int)Math.Round(w * scale)));
            outH = Even(Math.Max(MinH, (int)Math.Round(h * scale)));
        }

        void CreateStage(int w, int h)
        {
            if (comp == null) Com.Release(ref inView);   // with layers the converter reads the canvas, not the stage
            Com.Release(ref stage);
            var d = new D3D11_TEXTURE2D_DESC();
            d.Width = (uint)w; d.Height = (uint)h; d.MipLevels = 1; d.ArraySize = 1; d.Format = D3D.FormatBgra8;
            d.SampleCount = 1; d.Usage = 0; d.BindFlags = D3D.BindRenderTarget | D3D.BindShaderResource;
            Com.Check(D3D.CreateTexture2D(device, ref d, out stage), "Create the frame buffer");
            stageW = w; stageH = h;
            stageValid = false;
        }

        /// <summary>The GPU's video processor for BGRA in (the canvas, or the stage without layers), NV12 out.
        /// False when this GPU or driver has none.</summary>
        bool BuildProcessor(IntPtr input, int inW, int inH)
        {
            Com.Release(ref inView);
            Com.Release(ref processor);
            Com.Release(ref enumerator);
            if (videoDevice == IntPtr.Zero || videoContext == IntPtr.Zero) return false;
            var cd = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC();
            cd.InputFrameFormat = 0;   // progressive
            cd.InputFrameRate.Numerator = (uint)job.Fps; cd.InputFrameRate.Denominator = 1;
            cd.InputWidth = (uint)inW; cd.InputHeight = (uint)inH;
            cd.OutputFrameRate = cd.InputFrameRate;
            cd.OutputWidth = (uint)outW; cd.OutputHeight = (uint)outH;
            cd.Usage = 1;              // optimal speed
            if (D3D.CreateEnumerator(videoDevice, ref cd, out enumerator) < 0) return false;
            if ((D3D.FormatSupport(enumerator, D3D.FormatBgra8) & 1) == 0 || (D3D.FormatSupport(enumerator, D3D.FormatNv12) & 2) == 0) return false;
            if (D3D.CreateProcessor(videoDevice, enumerator, out processor) < 0) return false;
            if (D3D.CreateInputView(videoDevice, input, enumerator, out inView) < 0) { Com.Release(ref processor); return false; }
            return true;
        }

        /// <summary>Source and destination rectangles and colour spaces; again after the source changed size.</summary>
        void ConfigureProcessor()
        {
            if (comp != null)
            {
                // the canvas is already the video: a straight colour conversion
                RECT all;
                all.Left = 0; all.Top = 0; all.Right = outW; all.Bottom = outH;
                D3D.VpStreamFormat(videoContext, processor, 0);
                D3D.VpStreamRate(videoContext, processor);
                D3D.VpAutoProcessing(videoContext, processor, false);
                D3D.VpSourceRect(videoContext, processor, all);
                D3D.VpDestRect(videoContext, processor, all);
                D3D.VpOutputRect(videoContext, processor, all);
                D3D.VpStreamColorSpace(videoContext, processor, 0);
                D3D.VpOutputColorSpace(videoContext, processor, 0x14);
                return;
            }
            RECT src = srcRect;
            if (job.CropW <= 0) { src.Left = 0; src.Top = 0; src.Right = contentW; src.Bottom = contentH; }
            src.Right = Math.Min(src.Right, stageW); src.Bottom = Math.Min(src.Bottom, stageH);
            if (src.Right - src.Left < 2 || src.Bottom - src.Top < 2) { src.Left = 0; src.Top = 0; src.Right = stageW; src.Bottom = stageH; }
            int sw = src.Right - src.Left, sh = src.Bottom - src.Top;
            // fit inside the video, centred, never stretched; a source smaller than the video is not blown up past 1:1
            double k = Math.Min((double)outW / sw, (double)outH / sh);
            if (sw <= outW && sh <= outH && (sw < outW - 2 || sh < outH - 2) && job.Window != IntPtr.Zero) k = Math.Min(k, 1);
            int dw = Math.Min(outW, Math.Max(2, (int)Math.Round(sw * k))), dh = Math.Min(outH, Math.Max(2, (int)Math.Round(sh * k)));
            RECT dst;
            dst.Left = (outW - dw) / 2; dst.Top = (outH - dh) / 2; dst.Right = dst.Left + dw; dst.Bottom = dst.Top + dh;
            RECT full;
            full.Left = 0; full.Top = 0; full.Right = outW; full.Bottom = outH;
            D3D.VpStreamFormat(videoContext, processor, 0);
            D3D.VpStreamRate(videoContext, processor);
            D3D.VpAutoProcessing(videoContext, processor, false);   // no driver "enhancements": text must stay as drawn
            D3D.VpSourceRect(videoContext, processor, src);
            D3D.VpDestRect(videoContext, processor, dst);
            D3D.VpOutputRect(videoContext, processor, full);
            D3D11_VIDEO_COLOR blackRgb;
            blackRgb.A = 0; blackRgb.B = 0; blackRgb.C = 0; blackRgb.D = 1;
            D3D.VpBackground(videoContext, processor, false, blackRgb);
            D3D.VpStreamColorSpace(videoContext, processor, 0);       // RGB, full range
            D3D.VpOutputColorSpace(videoContext, processor, 0x14);    // YCbCr BT.709, 16-235
        }

        void CreateAllocator(bool nv12)
        {
            IntPtr type = IntPtr.Zero, attrs = IntPtr.Zero;
            try
            {
                Guid iid = MF.IidSampleAllocatorEx;
                Com.Check(MF.MFCreateVideoSampleAllocatorEx(ref iid, out allocator), "MFCreateVideoSampleAllocatorEx");
                Com.Check(MF.AllocatorSetManager(allocator, manager), "Frame pool: device");
                Com.Check(MF.MFCreateMediaType(out type), "MFCreateMediaType");
                MF.Set(type, MF.MajorType, MF.TypeVideo);
                MF.Set(type, MF.Subtype, nv12 ? MF.Nv12 : MF.Rgb32);
                MF.SetPair(type, MF.FrameSize, (uint)outW, (uint)outH);
                MF.SetPair(type, MF.FrameRate, (uint)job.Fps, 1);
                MF.SetPair(type, MF.PixelAspect, 1, 1);
                MF.Set(type, MF.InterlaceMode, 2);
                Com.Check(MF.MFCreateAttributes(out attrs, 2), "MFCreateAttributes");
                MF.Set(attrs, MF.AllocatorBindFlags, D3D.BindRenderTarget | D3D.BindShaderResource);
                MF.Set(attrs, MF.AllocatorUsage, 0);
                Com.Check(MF.AllocatorInit(allocator, 2, PoolFrames, attrs, type), "Create the frame pool");
            }
            finally { Com.Release(ref type); Com.Release(ref attrs); }
        }

        /// <summary>Without the video processor frames are copied as they are; a black texture clears what a smaller
        /// source leaves uncovered.</summary>
        void CreateBlack()
        {
            var d = new D3D11_TEXTURE2D_DESC();
            d.Width = (uint)outW; d.Height = (uint)outH; d.MipLevels = 1; d.ArraySize = 1; d.Format = D3D.FormatBgra8;
            d.SampleCount = 1; d.Usage = 0; d.BindFlags = D3D.BindShaderResource;
            Com.Check(D3D.CreateTexture2D(device, ref d, out black), "Create the frame buffer");
            // a new texture holds zeros (transparent black) on every driver we have seen; the copy below makes it certain
            int bytes = outW * 4;
            IntPtr row = Marshal.AllocHGlobal(bytes);
            try
            {
                byte* p = (byte*)row;
                for (int i = 0; i < bytes; i += 4) { p[i] = 0; p[i + 1] = 0; p[i + 2] = 0; p[i + 3] = 255; }
                D3D11_BOX box;
                box.front = 0; box.back = 1; box.left = 0; box.right = (uint)outW;
                for (int y = 0; y < outH; y++)
                {
                    box.top = (uint)y; box.bottom = (uint)y + 1;
                    Vt<UpdateSub>.At(context, 48)(context, black, 0, &box, row, (uint)bytes, 0);
                }
            }
            finally { Marshal.FreeHGlobal(row); }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void UpdateSub(IntPtr self, IntPtr dst, uint sub, void* box, IntPtr data, uint rowPitch, uint depthPitch);

        // ------------------------------------------------------------------ the loop

        public void RequestStop() { stop = true; wake.Set(); }

        /// <summary>Runs until <see cref="RequestStop"/>, the source going away or a failure, then writes the last
        /// frames up to the recording's end.</summary>
        public void Run()
        {
            lastLoop = RecNative.Now();
            try
            {
                while (!stop && !sourceGone)
                {
                    wake.WaitOne(WaitMs());
                    long now = RecNative.Now();
                    // the computer slept, or the process was frozen: that stretch is not part of the recording
                    if (now - lastLoop > 30000000 && clock.Running) { clock.Skip(now - lastLoop); log("stall of " + (now - lastLoop) / 10000 + " ms cut out"); }
                    lastLoop = now;
                    Drain();
                    Heartbeat(now);
                }
                if (clock.Ended)
                {
                    Drain();
                    Tail();
                }
            }
            catch (RecException ex) { Failure = Explain(ex); log("video: " + ex.Message); }
            catch (Exception ex) { Failure = "The recording stopped: " + ex.Message; log("video: " + ex); }
        }

        string Explain(RecException ex)
        {
            int reason = device != IntPtr.Zero ? D3D.RemovedReason(device) : 0;
            if (ex.Hr == D3D.DeviceRemoved || ex.Hr == D3D.DeviceReset || ex.Hr == D3D.DeviceHung || reason < 0)
                return "The graphics driver restarted, so the recording stopped";
            return "The recording stopped: " + ex.Message;
        }

        long SlotTime(long slot) { return slot * 10000000L / job.Fps; }
        long FrameTime { get { return 10000000L / job.Fps; } }
        /// <summary>How long after a slot's time the loop waits for its frame before repeating the last one.</summary>
        long Grace { get { return FrameTime / 2 + Math.Min(FrameTime / 2, 80000); } }

        int WaitMs()
        {
            if (!clock.Running || !stageValid) return 50;
            long due = SlotTime(nextSlot) + Grace - clock.Media(RecNative.Now());
            return (int)Math.Max(1, Math.Min(50, due / 10000 + 1));
        }

        void Drain()
        {
            while (true)
            {
                Direct3D11CaptureFrame frame = pool.TryGetNextFrame();
                if (frame == null) return;
                try { Take(frame); }
                finally
                {
                    frame.Dispose();   // hands the texture back to the capture
                    Marshal.ReleaseComObject(frame);
                }
            }
        }

        void Take(Direct3D11CaptureFrame frame)
        {
            SizeInt32 size = frame.ContentSize;
            long stamp = frame.SystemRelativeTime.Ticks;   // performance counter, 100 ns
            if (size.Width != contentW || size.Height != contentH) Resized(size);

            long m = clock.Running ? clock.Media(stamp) : -1;
            long slot = m >= 0 ? (m + FrameTime / 2) / FrameTime : -1;
            if (slot >= 0)
            {
                // slots before this frame's show what was on screen until now
                if (!stageValid) nextSlot = Math.Max(nextSlot, slot);
                while (nextSlot < slot) { Emit(nextSlot, !stageFresh); stageFresh = false; nextSlot++; }
            }

            IDirect3DSurface surface = frame.Surface;
            IntPtr tex = IntPtr.Zero;
            try
            {
                Guid iid = D3D.IidTexture2D;
                Com.Check(((IDirect3DDxgiInterfaceAccess)(object)surface).GetInterface(ref iid, out tex), "Read the captured frame");
                D3D11_TEXTURE2D_DESC d = D3D.Describe(tex);
                uint w = (uint)Math.Min(Math.Min(contentW, stageW), (int)d.Width), h = (uint)Math.Min(Math.Min(contentH, stageH), (int)d.Height);
                D3D.CopyRegion(context, stage, 0, tex, 0, w, h);
            }
            finally
            {
                Com.Release(ref tex);
                Marshal.ReleaseComObject(surface);
            }
            stageValid = true;
            stageFresh = true;

            if (slot >= 0 && slot >= nextSlot)
            {
                Emit(slot, false);
                stageFresh = false;
                nextSlot = slot + 1;
            }
            // else: its slot is already written (two frames in one slot, or a late one): it shows in the next slot
        }

        /// <summary>The window was resized or the display changed mode: new buffers, same video size.</summary>
        void Resized(SizeInt32 size)
        {
            if (size.Width <= 0 || size.Height <= 0) return;
            log("source size " + contentW + "x" + contentH + " -> " + size.Width + "x" + size.Height);
            contentW = size.Width; contentH = size.Height;
            pool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, size);
            bool gpu = processor != IntPtr.Zero;
            CreateStage(contentW, contentH);
            if (comp != null) comp.SetScreen(stage);
            else if (gpu)
            {
                if (!BuildProcessor(stage, stageW, stageH)) throw new RecException(-1, "The graphics driver refused the new picture size");
                ConfigureProcessor();
            }
        }

        /// <summary>Slots whose time has passed without a frame: the screen stood still, so the last picture repeats.</summary>
        void Heartbeat(long now)
        {
            if (!clock.Running || !stageValid) return;
            long m = clock.Media(now);
            // far behind (the loop was held up): don't flood the encoder, the gap becomes one long frame
            long behind = (m - SlotTime(nextSlot)) / FrameTime;
            if (behind > job.Fps) { Dropped += behind - 2; nextSlot += behind - 2; }
            while (SlotTime(nextSlot) + Grace <= m)
            {
                Emit(nextSlot, !stageFresh);
                stageFresh = false;
                nextSlot++;
            }
        }

        /// <summary>After the end was set: the frames up to it.</summary>
        void Tail()
        {
            if (!stageValid) return;
            long end = clock.Length;
            long behind = (end - SlotTime(nextSlot)) / FrameTime;
            if (behind > job.Fps) nextSlot += behind - 2;
            while (SlotTime(nextSlot) < end) { Emit(nextSlot, !stageFresh); stageFresh = false; nextSlot++; }
        }

        void Emit(long slot, bool repeat)
        {
            IntPtr sample;
            int hr = MF.AllocatorGet(allocator, out sample);
            if (hr == MF.SampleAllocatorEmpty) { Dropped++; return; }   // the encoder is behind: skip this frame rather than queue without end
            Com.Check(hr, "Get a frame buffer");
            IntPtr buffer = IntPtr.Zero, dxgi = IntPtr.Zero, tex = IntPtr.Zero, b2d = IntPtr.Zero;
            try
            {
                Com.Check(MF.BufferAt(sample, 0, out buffer), "Frame buffer");
                dxgi = Com.Query(buffer, MF.IidDxgiBuffer);
                if (dxgi == IntPtr.Zero) throw new RecException(Com.E_NOINTERFACE, "Frame buffer is not a texture");
                Com.Check(MF.Resource(dxgi, D3D.IidTexture2D, out tex), "Frame texture");
                uint sub = MF.Subresource(dxgi);
                if (comp != null) Compose(slot);
                if (processor != IntPtr.Zero)
                    Com.Check(D3D.VpBlt(videoContext, processor, OutView(tex, sub), inView), "Convert the frame");
                else if (comp != null)
                    D3D.CopyRegion(context, tex, sub, comp.Canvas, 0, (uint)outW, (uint)outH);
                else
                {
                    int sw = Math.Min(srcRect.Right, stageW) - srcRect.Left, sh = Math.Min(srcRect.Bottom, stageH) - srcRect.Top;
                    if (job.CropW <= 0) { sw = Math.Min(contentW, stageW); sh = Math.Min(contentH, stageH); }
                    sw = Math.Min(sw, outW); sh = Math.Min(sh, outH);
                    if (sw < outW || sh < outH) D3D.CopyRegion(context, tex, sub, black, 0, (uint)outW, (uint)outH);
                    CopyFrom(tex, sub, job.CropW > 0 ? srcRect.Left : 0, job.CropW > 0 ? srcRect.Top : 0, sw, sh);
                }
                b2d = Com.Query(buffer, MF.Iid2DBuffer);
                uint length;
                if (b2d != IntPtr.Zero && MF.ContiguousLength(b2d, out length)) MF.SetLength(buffer, length);
                long t = SlotTime(slot);
                MF.SetTime(sample, t);
                MF.SetDuration(sample, SlotTime(slot + 1) - t);
                Com.Check(Writer.WriteVideo(sample), "Encode the frame");
                Frames++;
                if (repeat) Repeats++;
            }
            finally
            {
                Com.Release(ref b2d); Com.Release(ref tex); Com.Release(ref dxgi); Com.Release(ref buffer); Com.Release(ref sample);
            }
        }

        // ------------------------------------------------------------------ layers

        /// <summary>The layout before the dock has said anything: the one on the command line, else the screen
        /// alone (with the camera as a bubble when there is one).</summary>
        RecLayout StartLayout()
        {
            float aspect = (float)outW / outH;
            RecLayout l;
            if (!RecLayoutText.TryRead(job.LayoutText, out l))
                l = RecPresets.Make(string.IsNullOrEmpty(job.CameraLink) ? RecPresets.Screen : RecPresets.Bubble, aspect, true, RecBorder.Subtle, true, 0xFF5CC8FF, RecPresets.DefaultBackground);
            return RecLayoutText.Adapt(l, aspect);
        }

        /// <summary>The layout the video shows right now (it may still be moving towards the target).</summary>
        public RecLayout Shown { get { return motion.Current; } }

        /// <summary>Draws the frame for <paramref name="slot"/>: the layout moves one frame towards its target, the
        /// newest camera picture goes up to the GPU, and the shader puts it all together.</summary>
        void Compose(long slot)
        {
            RecLayout l;
            if (Channel != null && Channel.ReadLayout(ref layoutSeen, out l)) target = RecLayoutText.Adapt(l, (float)outW / outH);

            float alive = 0;
            RecCamera cam = Camera;
            if (cam != null)
            {
                long seq = cam.Seq;
                if (seq != 0 && seq != camUploaded)
                {
                    RecCompose c = comp;
                    camUploaded = cam.Use(delegate(IntPtr data, int cw, int ch, int pitch) { c.UploadCamera(data, cw, ch, pitch); });
                }
                // a camera that stopped sending (unplugged, taken away) fades out instead of freezing
                if (seq != 0 && cam.State == RecCamState.Live && RecNative.Now() - cam.LastAt < 12000000) alive = 1;
            }
            motion.SetTarget(target, alive);
            if (animSlot >= 0 && slot > animSlot) motion.Step((slot - animSlot) / (double)job.Fps, target.Fast != 0 ? 0.14 : 0.45);
            animSlot = slot;
            RecLayout cur = motion.Current;

            // the screen: the recorded part of the stage, fitted into its box
            RECT src = srcRect;
            if (job.CropW <= 0) { src.Left = 0; src.Top = 0; src.Right = contentW; src.Bottom = contentH; }
            src.Right = Math.Min(src.Right, stageW); src.Bottom = Math.Min(src.Bottom, stageH);
            double sw = Math.Max(1, src.Right - src.Left), sh = Math.Max(1, src.Bottom - src.Top);
            var scr = new RecCompose.Layer();
            scr.Place = RecGeometry.Screen(cur.Screen, outW, outH, sw, sh, job.Window != IntPtr.Zero);
            scr.Place.U0 = (src.Left + scr.Place.U0 * sw) / stageW; scr.Place.U1 = (src.Left + scr.Place.U1 * sw) / stageW;
            scr.Place.V0 = (src.Top + scr.Place.V0 * sh) / stageH; scr.Place.V1 = (src.Top + scr.Place.V1 * sh) / stageH;
            scr.SrcW = stageW; scr.SrcH = stageH;
            scr.Border = cur.Screen.Border * outH; scr.BorderColor = cur.Screen.BorderColor;
            scr.Shadow = cur.Screen.Shadow; scr.Opacity = stageValid ? cur.Screen.Opacity : 0;

            var cl = new RecCompose.Layer();
            if (comp.HasCamera)
            {
                cl.Place = RecGeometry.Camera(cur.Camera, outW, outH, comp.CameraWidth, comp.CameraHeight);
                cl.SrcW = comp.CameraWidth; cl.SrcH = comp.CameraHeight;
                cl.Border = cur.Camera.Border * outH; cl.BorderColor = cur.Camera.BorderColor;
                cl.Shadow = cur.Camera.Shadow;
                cl.Opacity = cur.Camera.Opacity * Math.Max(0, Math.Min(1, motion.CameraAlive));
                cl.Mirror = cur.Camera.Mirror != 0;
            }
            if (clicks != null) ClickRipples(scr);
            comp.Render(cur.Background, scr, cl, true);
        }

        RecClicks clicks;
        readonly RecClicks.Click[] clickBuf = new RecClicks.Click[4];
        readonly double[] clickOut = new double[16];

        /// <summary>Recent clicks, placed where they happened inside the screen layer (zoomed, moved or not).</summary>
        void ClickRipples(RecCompose.Layer scr)
        {
            long now = RecNative.Now();
            int n = clicks.Recent(now, clickBuf), m = 0;
            if (n > 0 && scr.Opacity > 0.05 && !scr.Place.Empty)
            {
                POINT o = RecClicks.Origin(job.Window, job.Monitor);
                var p = scr.Place;
                double du = p.U1 - p.U0, dv = p.V1 - p.V0;
                // ripples scale with the screen layer, never below half size
                double size = outH * 0.032 * Math.Max(0.5, Math.Min(1.2, p.H / outH / Math.Max(0.05, dv)));
                for (int i = 0; i < n && du > 0 && dv > 0; i++)
                {
                    double u = (clickBuf[i].X - o.X) / (double)stageW, v = (clickBuf[i].Y - o.Y) / (double)stageH;
                    if (u < p.U0 || u > p.U1 || v < p.V0 || v > p.V1) continue;
                    double age = (now - clickBuf[i].At) / (double)RecClicks.Life;
                    double grow = 1 - Math.Pow(1 - age, 3);
                    clickOut[m * 4] = p.X + (u - p.U0) / du * p.W;
                    clickOut[m * 4 + 1] = p.Y + (v - p.V0) / dv * p.H;
                    clickOut[m * 4 + 2] = size * (0.35 + 0.65 * grow);
                    clickOut[m * 4 + 3] = 0.9 * Math.Pow(1 - age, 1.6);
                    m++;
                }
            }
            comp.SetClicks(clickOut, m, job.ClickColor);
        }


        void CopyFrom(IntPtr dst, uint dstSub, int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            D3D11_BOX box;
            box.left = (uint)x; box.top = (uint)y; box.front = 0; box.right = (uint)(x + w); box.bottom = (uint)(y + h); box.back = 1;
            Vt<Com.VnCopyRegion>.At(context, 46)(context, dst, dstSub, 0, 0, 0, stage, 0, &box);
        }

        /// <summary>The pool hands out the same few textures over and over; each gets its output view once.</summary>
        IntPtr OutView(IntPtr tex, uint sub)
        {
            long key = tex.ToInt64() + sub;
            IntPtr view;
            if (outViews.TryGetValue(key, out view)) return view;
            D3D11_TEXTURE2D_DESC d = D3D.Describe(tex);
            Com.Check(D3D.CreateOutputView(videoDevice, tex, enumerator, sub, d.ArraySize > 1, out view), "Create the converter output");
            outViews[key] = view;
            return view;
        }

        public void Dispose()
        {
            try { if (session != null) session.Dispose(); } catch (Exception) { }
            try { if (pool != null) pool.Dispose(); } catch (Exception) { }
            session = null; pool = null; item = null;
            foreach (var v in outViews.Values) { IntPtr p = v; Com.Release(ref p); }
            outViews.Clear();
            if (allocator != IntPtr.Zero) { try { MF.AllocatorUninit(allocator); } catch (Exception) { } }
            Com.Release(ref allocator);
            if (Writer != null) { Writer.Dispose(); Writer = null; }
            if (comp != null) { comp.Dispose(); comp = null; }
            if (clicks != null) { clicks.Dispose(); clicks = null; }
            Com.Release(ref inView); Com.Release(ref stage); Com.Release(ref black);
            Com.Release(ref processor); Com.Release(ref enumerator);
            Com.Release(ref videoContext); Com.Release(ref videoDevice);
            Com.Release(ref manager);
            if (winrtDevice != null) { try { winrtDevice.Dispose(); } catch (Exception) { } winrtDevice = null; }
            if (context != IntPtr.Zero) { try { D3D.Flush(context); } catch (Exception) { } }
            Com.Release(ref context); Com.Release(ref device);
        }
    }
}
