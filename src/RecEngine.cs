using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// The recorder process: "Bontot.exe --record control=… report=… job=… [shared=…] [parent=pid]". It runs apart
    /// from the dock, so a driver, camera or encoder failure can never take the dock (or the taskbar it replaces)
    /// down with it.
    ///
    /// It starts in standby as soon as the recording bar opens: the camera and microphone come up (the dock shows
    /// the camera picture and the levels from shared memory), so pressing Record starts the video at once. The dock
    /// talks through named events: control.start, .stop, .pause, .resume and .config (re-read the job file: another
    /// camera, the microphone on or off…). The outcome goes to the report file: "ready", "started", "saved &lt;path&gt;",
    /// "cancelled" or "error &lt;reason&gt;". Without a .start event (tests, old docks) it records straight away.
    ///
    /// The video is written as fragmented MP4 while recording (a crash or power cut still leaves a playable file),
    /// then rewritten as a regular MP4 without re-encoding (every editor and phone takes that).
    /// </summary>
    internal static class RecEngine
    {
        static string logFile;

        sealed class Ctl
        {
            public EventWaitHandle Stop, Pause, Resume, Start, Config, Go;
            public WaitHandle Parent;
            public string Report, JobFile;
            public RecChannel Channel;
        }

        public static int Run(string[] args)
        {
            var ctl = new Ctl();
            string control = null, shared = null;
            int parent = 0;
            var cli = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                int eq = args[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = args[i].Substring(0, eq).ToLowerInvariant(), v = args[i].Substring(eq + 1);
                switch (k)
                {
                    case "control": control = v; break;
                    case "report": ctl.Report = v; break;
                    case "job": ctl.JobFile = v; break;
                    case "shared": shared = v; break;
                    case "parent": int.TryParse(v, out parent); break;
                    default: cli.Add(args[i]); break;
                }
            }
            logFile = Path.Combine(Config.Dir, "recorder.log");
            try { if (File.Exists(logFile) && new FileInfo(logFile).Length > 512 * 1024) File.Delete(logFile); } catch (Exception) { }
            Log("---- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " recorder " + typeof(RecEngine).Assembly.GetName().Version);

            RecJob job;
            string error;
            if (!ReadJob(ctl.JobFile, cli, out job, out error)) { Report(ctl.Report, "error " + error); return 2; }
            if (string.IsNullOrEmpty(control)) { Report(ctl.Report, "error No control channel"); return 2; }

            try
            {
                ctl.Stop = EventWaitHandle.OpenExisting(control + ".stop");
                ctl.Pause = EventWaitHandle.OpenExisting(control + ".pause");
                ctl.Resume = EventWaitHandle.OpenExisting(control + ".resume");
            }
            catch (Exception ex)
            {
                Log("control events: " + ex.Message);
                Report(ctl.Report, "error The dock lost touch with the recorder");
                return 3;
            }
            ctl.Start = Optional(control + ".start");
            ctl.Config = Optional(control + ".config");
            ctl.Go = Optional(control + ".go");
            if (!string.IsNullOrEmpty(shared))
            {
                try { ctl.Channel = RecChannel.Open(shared); }
                catch (Exception ex) { Log("shared memory: " + ex.Message); }
            }
            if (parent > 0)
            {
                try
                {
                    var p = Process.GetProcessById(parent);
                    ctl.Parent = new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(p.Handle, false) };
                    GC.KeepAlive(p);
                    parentProc = p;
                }
                catch (Exception ex) { Log("parent " + parent + ": " + ex.Message); }
            }

            int code = 0;
            var thread = new Thread(delegate() { code = Session(job, ctl); }) { Name = "Bontot.Recorder" };
            thread.SetApartmentState(ApartmentState.MTA);   // Windows.Graphics.Capture, WASAPI and the camera from free-threaded code
            thread.Start();
            thread.Join();
            if (ctl.Channel != null) ctl.Channel.Dispose();
            return code;
        }

        static Process parentProc;   // kept so its handle stays valid while it is waited on

        static EventWaitHandle Optional(string name)
        {
            try { return EventWaitHandle.OpenExisting(name); }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------------ one session: standby, then recording

        static int Session(RecJob job, Ctl ctl)
        {
            var clock = new RecClock();
            RecCamera camera = null;
            RecAudio audio = null;
            Thread aThread = null;
            bool mfUp = false;
            try
            {
                Com.Check(MF.MFStartup(MF.Version, 0), "Start Media Foundation");
                mfUp = true;
                camera = StartCamera(job, ctl.Channel);
                audio = new RecAudio(job, clock, Log);
                aThread = new Thread(audio.Run) { Name = "Bontot.Recorder.Audio", IsBackground = true, Priority = ThreadPriority.Highest };
                aThread.SetApartmentState(ApartmentState.MTA);
                aThread.Start();

                if (ctl.Start != null)
                {
                    Report(ctl.Report, "ready");
                    Log("standby" + (camera != null ? " with camera" : ""));
                    var waits = new List<WaitHandle> { ctl.Stop, ctl.Start };
                    if (ctl.Config != null) waits.Add(ctl.Config);
                    if (ctl.Parent != null) waits.Add(ctl.Parent);
                    WaitHandle[] arr = waits.ToArray();
                    while (true)
                    {
                        int w = WaitHandle.WaitAny(arr, 40);
                        Publish(ctl.Channel, camera, audio, clock, null);
                        if (w == WaitHandle.WaitTimeout) continue;
                        WaitHandle hit = arr[w];
                        if (hit == ctl.Stop || hit == ctl.Parent)
                        {
                            Log(hit == ctl.Parent ? "the dock went away: standby ends" : "standby ends");
                            Report(ctl.Report, "cancelled");
                            return 0;
                        }
                        RecJob next;
                        string error;
                        if (!ReadJob(ctl.JobFile, null, out next, out error)) { Log("job: " + error); if (hit == ctl.Start) { Report(ctl.Report, "error " + error); return 2; } continue; }
                        Apply(job, next, ref camera, audio, null, ctl.Channel);
                        job = next;
                        if (hit == ctl.Start) break;
                    }
                }
                return Record(job, clock, ref camera, audio, aThread, ctl);
            }
            catch (RecException ex)
            {
                Log("failed: " + ex.Message + " (0x" + ex.Hr.ToString("X8") + ")");
                Report(ctl.Report, "error " + Plain(ex));
                return 1;
            }
            catch (Exception ex)
            {
                Log("failed: " + ex);
                Report(ctl.Report, "error The recording failed: " + ex.Message);
                return 1;
            }
            finally
            {
                if (audio != null) audio.RequestStop();
                if (aThread != null) aThread.Join(5000);
                if (camera != null) { try { camera.Dispose(); } catch (Exception) { } }
                if (mfUp) { try { MF.MFShutdown(); } catch (Exception) { } }
            }
        }

        static RecCamera StartCamera(RecJob job, RecChannel channel)
        {
            if (string.IsNullOrEmpty(job.CameraLink)) return null;
            var c = new RecCamera(job.CameraLink, job.CameraHeight, channel, Log);
            c.Start();
            return c;
        }

        /// <summary>A changed job, before or during the recording: another camera, sources on or off.</summary>
        static void Apply(RecJob was, RecJob now, ref RecCamera camera, RecAudio audio, RecVideo video, RecChannel channel)
        {
            if ((now.CameraLink ?? "") != (was.CameraLink ?? "") || now.CameraHeight != was.CameraHeight)
            {
                Log("camera: " + (string.IsNullOrEmpty(now.CameraLink) ? "off" : "switching"));
                RecCamera old = camera;
                camera = StartCamera(now, channel);
                if (video != null) video.Camera = camera;
                if (old != null) { try { old.Dispose(); } catch (Exception) { } }
            }
            audio.Configure(now.SystemAudio, now.Mic, now.MicId);
        }

        static void Publish(RecChannel ch, RecCamera camera, RecAudio audio, RecClock clock, RecVideo video)
        {
            if (ch == null) return;
            var st = new RecStatus();
            if (camera != null)
            {
                st.CamState = camera.State;
                st.CamW = camera.Width; st.CamH = camera.Height;
                st.CamFps100 = camera.Fps100;
                long l = camera.Latency;
                st.CamLatencyMs = l < 0 ? -1 : (int)(l / 10000);
            }
            if (audio != null) { st.MicPeak = audio.MicPeak; st.SysPeak = audio.SysPeak; }
            if (clock.Started)
            {
                st.Recording = 1;
                long m = clock.Media(RecNative.Now());
                st.Media = Math.Max(0, m);
            }
            if (video != null) { st.Frames = video.Frames; st.Dropped = video.Dropped; st.OutW = video.Width; st.OutH = video.Height; }
            ch.WriteStatus(st);
        }

        static int Record(RecJob job, RecClock clock, ref RecCamera camera, RecAudio audio, Thread aThread, Ctl ctl)
        {
            // the fragmented file sits next to the final one while recording (".mp4" kept: Media Foundation goes by it)
            string finalOut = job.Out;
            string fragment = Path.Combine(Path.GetDirectoryName(finalOut), Path.GetFileNameWithoutExtension(finalOut) + ".recording.mp4");
            Log("recording to " + finalOut);
            RecVideo video = null;
            RecIso iso = null;
            Thread vThread = null;
            RecJob vjob = job.Clone();
            vjob.Out = fragment;
            RecNative.timeBeginPeriod(1);
            RecNative.SetThreadExecutionState(RecNative.EsContinuous | RecNative.EsSystemRequired | RecNative.EsDisplayRequired);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(finalOut));
                bool withAudio = job.SystemAudio || job.Mic;
                video = new RecVideo(vjob, clock, Log) { Camera = camera, Channel = ctl.Channel };
                video.Init(withAudio);
                if (withAudio && video.Writer.HasAudio)
                {
                    // with the camera in the picture, the voice waits for the face
                    long delay = 0;
                    if (camera != null)
                    {
                        long lat = camera.Latency;
                        int fps = Math.Max(1500, camera.Fps100);
                        delay = (lat > 0 ? lat : 600000) + 10000000L * 100 / fps / 2;
                    }
                    delay = Math.Max(0, delay + job.SyncMs * 10000L);
                    if (delay > 0) Log("microphone placed " + delay / 10000 + " ms later to match the camera");
                    audio.Attach(video.Writer, delay);
                }
                if (job.CameraIso && camera != null)
                {
                    RecVideo v = video;
                    iso = RecIso.TryStart(job, RecIso.NameFor(finalOut), delegate { return v.Camera; }, clock, Log);
                }
                vThread = new Thread(video.Run) { Name = "Bontot.Recorder.Video", IsBackground = true, Priority = ThreadPriority.AboveNormal };
                vThread.SetApartmentState(ApartmentState.MTA);
                if (ctl.Go != null && !WaitForGo(ctl, camera, audio, clock))
                {
                    Log("cancelled before the start");
                    if (iso != null) { string f = iso.File; iso.Dispose(); iso = null; try { File.Delete(f); } catch (Exception) { } }
                    video.Dispose();
                    video = null;
                    try { File.Delete(fragment); } catch (Exception) { }
                    Report(ctl.Report, "cancelled");
                    return 0;
                }
                clock.Start(RecNative.Now());
                vThread.Start();
                Report(ctl.Report, "started");
                Log("recording");

                // until the dock says stop, the source goes away, the disk fills up or something fails
                var waits = new List<WaitHandle> { ctl.Stop, ctl.Pause, ctl.Resume };
                if (ctl.Config != null) waits.Add(ctl.Config);
                if (ctl.Parent != null) waits.Add(ctl.Parent);
                WaitHandle[] arr = waits.ToArray();
                string why = null;
                DateTime diskAt = DateTime.UtcNow;
                long until = job.Seconds > 0 ? RecNative.Now() + job.Seconds * 10000000L : long.MaxValue;
                while (true)
                {
                    int w = WaitHandle.WaitAny(arr, 100);
                    Publish(ctl.Channel, camera, audio, clock, video);
                    if (w != WaitHandle.WaitTimeout)
                    {
                        WaitHandle hit = arr[w];
                        if (hit == ctl.Stop) break;
                        if (hit == ctl.Parent) { why = "The dock closed, so the recording was stopped and saved"; Log("the dock went away"); break; }
                        if (hit == ctl.Pause) { clock.Pause(RecNative.Now()); Log("paused"); }
                        if (hit == ctl.Resume) { clock.Resume(RecNative.Now()); Log("resumed"); }
                        if (hit == ctl.Config)
                        {
                            RecJob next;
                            string error;
                            if (ReadJob(ctl.JobFile, null, out next, out error)) { Apply(job, next, ref camera, audio, video, ctl.Channel); job = next; }
                        }
                    }
                    if (video.Failure != null) { why = video.Failure; break; }
                    // Closed doesn't always come (a window whose app was ended doesn't send it): look for the window too
                    if (video.SourceGone || (job.Window != IntPtr.Zero && !RecNative.IsWindow(job.Window)))
                    {
                        Log("the recorded window or display went away");
                        why = job.Window != IntPtr.Zero ? "The window closed, so the recording was stopped and saved" : "The display was disconnected, so the recording was stopped and saved";
                        break;
                    }
                    if (!vThread.IsAlive) { why = "The recording stopped unexpectedly"; break; }
                    if (RecNative.Now() >= until) { Log("time is up"); break; }
                    if ((DateTime.UtcNow - diskAt).TotalSeconds >= 5)
                    {
                        diskAt = DateTime.UtcNow;
                        ulong free, total, all;
                        if (RecNative.GetDiskFreeSpaceEx(Path.GetDirectoryName(finalOut), out free, out total, out all) && free < 300UL * 1024 * 1024)
                        {
                            why = "The disk is almost full, so the recording was stopped and saved";
                            break;
                        }
                    }
                }

                long length = clock.End(RecNative.Now());
                video.RequestStop();
                audio.RequestStop();
                vThread.Join(15000);
                if (aThread != null) aThread.Join(15000);
                Log("video: " + video.Frames + " frames (" + video.Repeats + " repeated, " + video.Dropped + " dropped), length " + length / 10000 + " ms"
                    + "; audio packets " + audio.Packets + ", late samples " + audio.Late);
                video.Writer.Finish();
                video.Dispose();
                video = null;
                bool camFile = false;
                if (iso != null)
                {
                    camFile = iso.Finish();
                    Log("camera file: " + iso.Frames + " frames" + (iso.Mismatched > 0 ? ", " + iso.Mismatched + " skipped (another camera size)" : "") + (camFile ? ", saved " + iso.File : ", nothing written"));
                    iso.Dispose();
                    iso = null;
                }

                string saved = Finish(fragment, finalOut, job.Remux);
                string note = why ?? audio.Warning ?? (camFile ? "The camera is also saved on its own, next to it" : null);
                Report(ctl.Report, "saved " + saved + (note != null ? "\n" + note : ""));
                Log("saved " + saved);
                return 0;
            }
            finally
            {
                if (iso != null) { try { iso.Finish(); iso.Dispose(); } catch (Exception) { } }
                if (video != null) { try { video.RequestStop(); if (vThread != null) vThread.Join(3000); video.Dispose(); } catch (Exception) { } }
                RecNative.SetThreadExecutionState(RecNative.EsContinuous);
                RecNative.timeEndPeriod(1);
                // a recording that never got going leaves nothing behind
                try { if (File.Exists(fragment) && new FileInfo(fragment).Length < 1024) File.Delete(fragment); } catch (Exception) { }
            }
        }

        /// <summary>Everything is ready (encoder up, devices open): the clock starts on .go, so the video begins
        /// the moment the countdown ends. False when the dock cancelled instead.</summary>
        static bool WaitForGo(Ctl ctl, RecCamera camera, RecAudio audio, RecClock clock)
        {
            Report(ctl.Report, "armed");
            var waits = new List<WaitHandle> { ctl.Go, ctl.Stop };
            if (ctl.Parent != null) waits.Add(ctl.Parent);
            WaitHandle[] arr = waits.ToArray();
            while (true)
            {
                int w = WaitHandle.WaitAny(arr, 40);
                Publish(ctl.Channel, camera, audio, clock, null);
                if (w == WaitHandle.WaitTimeout) continue;
                return arr[w] == ctl.Go;
            }
        }

        static string Plain(RecException ex)
        {
            if (ex.Hr == Com.E_ACCESSDENIED) return "Windows didn't allow the screen to be recorded (" + ex.Message + ")";
            return ex.Message + " didn't work (error 0x" + ex.Hr.ToString("X8") + ")";
        }

        /// <summary>The fragmented file becomes a regular MP4 (same video and sound, no re-encoding). If that
        /// fails, the fragmented file is kept under the final name: it plays everywhere that matters.</summary>
        static string Finish(string fragment, string final, bool remux)
        {
            if (remux)
            {
                try
                {
                    Remux(fragment, final);
                    File.Delete(fragment);
                    return final;
                }
                catch (Exception ex)
                {
                    Log("remux failed, keeping the fragmented file: " + ex.Message);
                    try { if (File.Exists(final)) File.Delete(final); } catch (Exception) { }
                }
            }
            File.Move(fragment, final);
            return final;
        }

        static void Remux(string src, string dst)
        {
            IntPtr reader = IntPtr.Zero, writer = IntPtr.Zero, attrs = IntPtr.Zero;
            var map = new List<uint>();
            try
            {
                Com.Check(MF.MFCreateSourceReaderFromURL(src, IntPtr.Zero, out reader), "Open the recording");
                Com.Check(MF.MFCreateAttributes(out attrs, 1), "MFCreateAttributes");
                MF.Set(attrs, MF.ContainerType, MF.ContainerMp4);
                Com.Check(MF.MFCreateSinkWriterFromURL(dst, IntPtr.Zero, attrs, out writer), "Create the video file");
                for (uint i = 0; i < 8; i++)
                {
                    IntPtr type;
                    if (MF.NativeType(reader, i, out type) < 0) break;
                    try
                    {
                        MF.SelectStream(reader, i, true);
                        uint index;
                        Com.Check(MF.AddStream(writer, type, out index), "Copy a stream");
                        map.Add(index);
                    }
                    finally { Com.Release(ref type); }
                }
                if (map.Count == 0) throw new RecException(-1, "The recording has no streams");
                Com.Check(MF.BeginWriting(writer), "Start writing");
                int ended = 0;
                while (ended < map.Count)
                {
                    uint actual, flags;
                    long time;
                    IntPtr sample;
                    Com.Check(MF.ReadSample(reader, MF.AnyStream, out actual, out flags, out time, out sample), "Read the recording");
                    try
                    {
                        if ((flags & MF.ReaderError) != 0) throw new RecException(-1, "Read the recording");
                        if (sample != IntPtr.Zero && actual < map.Count) Com.Check(MF.WriteSample(writer, map[(int)actual], sample), "Write the video file");
                        if ((flags & MF.ReaderEndOfStream) != 0) ended++;
                    }
                    finally { Com.Release(ref sample); }
                }
                Com.Check(MF.Finalize(writer), "Finish the video file");
            }
            finally { Com.Release(ref writer); Com.Release(ref reader); Com.Release(ref attrs); }
        }

        // ------------------------------------------------------------------ the job, report and log

        /// <summary>The job from the job file (key=value lines), with command-line pairs on top (tests).</summary>
        static bool ReadJob(string file, List<string> cli, out RecJob job, out string error)
        {
            job = new RecJob();
            error = null;
            var pairs = new List<string>();
            if (!string.IsNullOrEmpty(file))
            {
                string[] lines = null;
                for (int tries = 0; tries < 5 && lines == null; tries++)
                {
                    try { lines = File.ReadAllLines(file); }
                    catch (IOException) { Thread.Sleep(20); }   // the dock may be writing it this very moment
                    catch (Exception ex) { error = "Couldn't read the recording settings: " + ex.Message; return false; }
                }
                if (lines == null) { error = "Couldn't read the recording settings"; return false; }
                pairs.AddRange(lines);
            }
            if (cli != null) pairs.AddRange(cli);
            foreach (string line in pairs)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                Set(job, line.Substring(0, eq).Trim().ToLowerInvariant(), line.Substring(eq + 1));
            }
            if (string.IsNullOrEmpty(job.Out)) { error = "No file name for the recording"; return false; }
            if (job.Window == IntPtr.Zero && job.Monitor == IntPtr.Zero)
                job.Monitor = Native.MonitorFromPoint(new POINT(), Native.MONITOR_DEFAULTTOPRIMARY);
            if (job.Window != IntPtr.Zero && !RecNative.IsWindow(job.Window)) { error = "That window has closed"; return false; }
            return true;
        }

        static void Set(RecJob job, string k, string v)
        {
            int n;
            switch (k)
            {
                case "out": job.Out = v; break;
                case "window": long h; if (long.TryParse(v, out h)) job.Window = new IntPtr(h); break;
                case "point":
                    {
                        string[] xy = v.Split(',');
                        int x, y;
                        if (xy.Length == 2 && int.TryParse(xy[0], out x) && int.TryParse(xy[1], out y))
                            job.Monitor = Native.MonitorFromPoint(new POINT { X = x, Y = y }, Native.MONITOR_DEFAULTTOPRIMARY);
                        break;
                    }
                case "crop":
                    {
                        string[] c = v.Split(',');
                        int x, y, w, hh;
                        if (c.Length == 4 && int.TryParse(c[0], out x) && int.TryParse(c[1], out y) && int.TryParse(c[2], out w) && int.TryParse(c[3], out hh))
                        { job.CropX = x; job.CropY = y; job.CropW = w; job.CropH = hh; }
                        break;
                    }
                case "fps": if (int.TryParse(v, out n)) job.Fps = Math.Max(10, Math.Min(120, n)); break;
                case "quality": if (int.TryParse(v, out n)) job.Quality = Math.Max(0, Math.Min(2, n)); break;
                case "maxheight": if (int.TryParse(v, out n)) job.MaxHeight = Math.Max(0, n); break;
                case "audio": job.SystemAudio = v == "1"; break;
                case "mic": job.Mic = v == "1"; break;
                case "micid": job.MicId = v; break;
                case "tracks": job.Tracks = v == "1"; break;
                case "cursor": job.Cursor = v == "1"; break;
                case "hevc": job.Hevc = v == "1"; break;
                case "software": job.Software = v == "1"; break;
                case "warp": job.Warp = v == "1"; break;
                case "nocompose": job.NoCompose = v == "1"; break;
                case "seconds": if (int.TryParse(v, out n)) job.Seconds = Math.Max(0, n); break;
                case "camera": job.CameraLink = v; break;
                case "camheight": if (int.TryParse(v, out n)) job.CameraHeight = n >= 1000 ? 1080 : n >= 700 ? 720 : 480; break;
                case "syncms": if (int.TryParse(v, out n)) job.SyncMs = Math.Max(-300, Math.Min(500, n)); break;
                case "camiso": job.CameraIso = v == "1"; break;
                case "clicks": job.Clicks = v == "1"; break;
                case "clickcolor": { uint c; if (uint.TryParse(v, System.Globalization.NumberStyles.HexNumber, null, out c)) job.ClickColor = 0xFF000000 | (c & 0xFFFFFF); break; }
                case "layout": job.LayoutText = v; break;
            }
        }

        static void Report(string file, string line)
        {
            if (string.IsNullOrEmpty(file)) return;
            try { File.WriteAllText(file, line); } catch (Exception) { }
        }

        static readonly object logGate = new object();

        internal static void Log(string line)
        {
            if (logFile == null) return;
            lock (logGate)
            {
                try { File.AppendAllText(logFile, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine); }
                catch (Exception) { }
            }
        }
    }
}
