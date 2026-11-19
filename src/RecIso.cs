using System;
using System.IO;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// The camera on its own, as a second file next to the recording ("… (Camera).mp4"): the full camera picture,
    /// uncropped and unmirrored, on the recording's clock. It starts at the same moment as the main video and
    /// skips the same pauses, so an editor can lay the two side by side without lining anything up.
    /// </summary>
    internal sealed unsafe class RecIso : IDisposable
    {
        readonly RecWriter writer;
        readonly RecClock clock;
        readonly Func<RecCamera> camera;
        readonly Action<string> log;
        readonly int w, h;
        readonly long frameHns;
        Thread thread;
        volatile bool stop;
        long seen, lastTime = -1;

        public long Frames { get; private set; }
        public long Mismatched { get; private set; }   // frames from a camera with another size (after a swap)
        public string File { get { return writer.File; } }

        /// <summary>The file name for the camera next to a recording.</summary>
        public static string NameFor(string recording)
        {
            return Path.Combine(Path.GetDirectoryName(recording), Path.GetFileNameWithoutExtension(recording) + " (Camera).mp4");
        }

        RecIso(RecWriter writer, RecClock clock, Func<RecCamera> camera, int w, int h, int fps, Action<string> log)
        {
            this.writer = writer; this.clock = clock; this.camera = camera; this.log = log;
            this.w = w; this.h = h;
            frameHns = 10000000L / Math.Max(1, fps);
        }

        /// <summary>Opens the camera file once the camera is sending pictures; null (and a log line) otherwise.</summary>
        public static RecIso TryStart(RecJob job, string file, Func<RecCamera> camera, RecClock clock, Action<string> log)
        {
            RecCamera cam = camera();
            // a camera that was just opened needs a moment for its first picture (from standby it is already live)
            for (int i = 0; i < 100 && cam != null && cam.Seq == 0 && cam.State != RecCamState.Denied && cam.State != RecCamState.Busy; i++) Thread.Sleep(20);
            if (cam == null || cam.Seq == 0 || cam.Width <= 0 || cam.Height <= 0)
            {
                log("camera file: the camera isn't sending pictures yet, so there is no separate camera file");
                return null;
            }
            int cw = cam.Width & ~1, ch = cam.Height & ~1;
            int fps = (int)Math.Round(Math.Max(1500, Math.Min(6000, cam.Fps100)) / 100.0);
            var j = job.Clone();
            j.Fragmented = false;      // written straight as a regular MP4
            j.Fps = fps;
            j.Quality = 2;             // faces need more bits per pixel than screens do
            j.Bitrate = 0;
            try
            {
                RecWriter wr = RecWriter.Open(j, file, IntPtr.Zero, cw, ch, false, false, log);
                log("camera file: " + cw + "x" + ch + " @" + fps + " fps, " + wr.Bitrate / 1000 + " kbit/s, " + wr.Encoder);
                var iso = new RecIso(wr, clock, camera, cw, ch, fps, log);
                iso.thread = new Thread(iso.Run) { Name = "Bontot.Recorder.Camera", IsBackground = true };
                iso.thread.SetApartmentState(ApartmentState.MTA);
                iso.thread.Start();
                return iso;
            }
            catch (Exception ex)
            {
                log("camera file: couldn't open the encoder: " + ex.Message);
                try { if (System.IO.File.Exists(file)) System.IO.File.Delete(file); } catch (Exception) { }
                return null;
            }
        }

        void Run()
        {
            while (!stop)
            {
                Thread.Sleep(4);
                RecCamera cam = camera();
                if (cam == null) continue;
                long seq = cam.Seq;
                if (seq == 0 || seq == seen) continue;
                seen = seq;
                if (!clock.Running) continue;
                // the frame's place: when it arrived, as the main video places it
                long t = clock.Media(cam.LastAt);
                if (t < 0) continue;
                if (t <= lastTime) t = lastTime + 1;
                try { if (Write(cam, t)) lastTime = t; }
                catch (Exception ex) { log("camera file: " + ex.Message); stop = true; }
            }
        }

        bool Write(RecCamera cam, long t)
        {
            IntPtr buffer = IntPtr.Zero, sample = IntPtr.Zero;
            try
            {
                uint bytes = (uint)(w * h * 4);
                Com.Check(MF.MFCreateMemoryBuffer(bytes, out buffer), "Camera buffer");
                IntPtr data;
                uint max;
                Com.Check(MF.Lock(buffer, out data, out max), "Camera buffer");
                bool fits = false;
                try
                {
                    cam.Use(delegate(IntPtr src, int sw, int sh, int pitch)
                    {
                        if (sw < w || sh < h) return;
                        fits = true;
                        long row = w * 4;
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy((byte*)src + (long)y * pitch, (byte*)data + y * row, row, row);
                    });
                }
                finally { MF.Unlock(buffer); }
                if (!fits) { Mismatched++; return false; }
                MF.SetLength(buffer, bytes);
                Com.Check(MF.MFCreateSample(out sample), "Camera sample");
                Com.Check(MF.AddBuffer(sample, buffer), "Camera sample");
                MF.SetTime(sample, t);
                MF.SetDuration(sample, frameHns);
                Com.Check(writer.WriteVideo(sample), "Encode the camera");
                Frames++;
                return true;
            }
            finally { Com.Release(ref sample); Com.Release(ref buffer); }
        }

        /// <summary>Stops taking frames and completes the file; false (file removed) when nothing was written.</summary>
        public bool Finish()
        {
            stop = true;
            if (thread != null) thread.Join(5000);
            try
            {
                if (Frames == 0) { writer.Dispose(); System.IO.File.Delete(writer.File); return false; }
                writer.Finish();
                return true;
            }
            catch (Exception ex) { log("camera file: " + ex.Message); return false; }
        }

        public void Dispose()
        {
            stop = true;
            if (thread != null) thread.Join(3000);
            writer.Dispose();
        }
    }
}
