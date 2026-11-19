using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// The recorder process: "Bontot.exe --record key=value…". It runs apart from the dock, so a driver or encoder
    /// failure can never take the dock (or the taskbar it replaces) down with it.
    ///
    /// The dock creates three named events before starting it (control=&lt;name&gt;: name.stop, name.pause, name.resume)
    /// and reads the outcome from the report file (report=&lt;file&gt;): "saved &lt;path&gt;", or "error &lt;reason&gt;".
    /// The video is written as fragmented MP4 while recording (a crash or power cut still leaves a playable file),
    /// then rewritten as a regular MP4 without re-encoding (every editor and phone takes that).
    /// </summary>
    internal static class RecEngine
    {
        static string logFile;

        public static int Run(string[] args)
        {
            RecJob job;
            string control, report, error;
            if (!Parse(args, out job, out control, out report, out error))
            {
                Report(report, "error " + error);
                return 2;
            }
            logFile = Path.Combine(Config.Dir, "recorder.log");
            try { if (File.Exists(logFile) && new FileInfo(logFile).Length > 512 * 1024) File.Delete(logFile); } catch (Exception) { }
            Log("---- " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " recording to " + job.Out);

            EventWaitHandle stopEv = null, pauseEv = null, resumeEv = null;
            try
            {
                stopEv = EventWaitHandle.OpenExisting(control + ".stop");
                pauseEv = EventWaitHandle.OpenExisting(control + ".pause");
                resumeEv = EventWaitHandle.OpenExisting(control + ".resume");
            }
            catch (Exception ex)
            {
                Log("control events: " + ex.Message);
                Report(report, "error The dock lost touch with the recorder");
                return 3;
            }

            int code = 0;
            var thread = new Thread(delegate() { code = Record(job, stopEv, pauseEv, resumeEv, report); }) { Name = "Bontot.Recorder" };
            thread.SetApartmentState(ApartmentState.MTA);   // Windows.Graphics.Capture and WASAPI from free-threaded code
            thread.Start();
            thread.Join();
            return code;
        }

        static int Record(RecJob job, WaitHandle stopEv, WaitHandle pauseEv, WaitHandle resumeEv, string report)
        {
            // the fragmented file sits next to the final one while recording (".mp4" kept: Media Foundation goes by it)
            string finalOut = job.Out;
            string fragment = Path.Combine(Path.GetDirectoryName(finalOut), Path.GetFileNameWithoutExtension(finalOut) + ".recording.mp4");
            job.Out = fragment;
            var clock = new RecClock();
            RecVideo video = null;
            RecAudio audio = null;
            Thread vThread = null, aThread = null;
            bool mfUp = false;
            RecNative.timeBeginPeriod(1);
            RecNative.SetThreadExecutionState(RecNative.EsContinuous | RecNative.EsSystemRequired | RecNative.EsDisplayRequired);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(finalOut));
                Com.Check(MF.MFStartup(MF.Version, 0), "Start Media Foundation");
                mfUp = true;
                bool withAudio = job.SystemAudio || job.Mic;
                video = new RecVideo(job, clock, Log);
                video.Init(withAudio);
                if (withAudio && video.Writer.HasAudio)
                {
                    audio = new RecAudio(job, clock, video.Writer, Log);
                    aThread = new Thread(audio.Run) { Name = "Bontot.Recorder.Audio", IsBackground = true, Priority = ThreadPriority.Highest };
                    aThread.SetApartmentState(ApartmentState.MTA);
                    aThread.Start();
                }
                vThread = new Thread(video.Run) { Name = "Bontot.Recorder.Video", IsBackground = true, Priority = ThreadPriority.AboveNormal };
                vThread.SetApartmentState(ApartmentState.MTA);
                clock.Start(RecNative.Now());
                vThread.Start();
                Report(report, "started");
                Log("recording");

                // until the dock says stop, the source goes away, the disk fills up or something fails
                var waits = new[] { stopEv, pauseEv, resumeEv };
                string why = null;
                DateTime diskAt = DateTime.UtcNow;
                while (true)
                {
                    int w = WaitHandle.WaitAny(waits, 250);
                    if (w == 0) break;
                    if (w == 1) { clock.Pause(RecNative.Now()); Log("paused"); }
                    if (w == 2) { clock.Resume(RecNative.Now()); Log("resumed"); }
                    if (video.Failure != null) { why = video.Failure; break; }
                    if (video.SourceGone) { Log("the recorded window closed"); break; }
                    if (!vThread.IsAlive) { why = "The recording stopped unexpectedly"; break; }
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
                if (audio != null) audio.RequestStop();
                vThread.Join(15000);
                if (aThread != null) aThread.Join(15000);
                Log("video: " + video.Frames + " frames (" + video.Repeats + " repeated, " + video.Dropped + " dropped), length " + length / 10000 + " ms"
                    + (audio != null ? "; audio packets " + audio.Packets + ", late samples " + audio.Late : ""));
                video.Writer.Finish();
                video.Dispose();
                video = null;

                string saved = Finish(fragment, finalOut, job.Remux);
                string note = why ?? (audio != null ? audio.Warning : null);
                Report(report, "saved " + saved + (note != null ? "\n" + note : ""));
                Log("saved " + saved);
                return 0;
            }
            catch (RecException ex)
            {
                Log("failed: " + ex.Message + " (0x" + ex.Hr.ToString("X8") + ")");
                Report(report, "error " + Plain(ex));
                return 1;
            }
            catch (Exception ex)
            {
                Log("failed: " + ex);
                Report(report, "error The recording failed: " + ex.Message);
                return 1;
            }
            finally
            {
                if (audio != null) audio.RequestStop();
                if (video != null) { try { video.RequestStop(); if (vThread != null) vThread.Join(3000); video.Dispose(); } catch (Exception) { } }
                if (mfUp) { try { MF.MFShutdown(); } catch (Exception) { } }
                RecNative.SetThreadExecutionState(RecNative.EsContinuous);
                RecNative.timeEndPeriod(1);
                // a recording that never got going leaves nothing behind
                try { if (File.Exists(fragment) && new FileInfo(fragment).Length < 1024) File.Delete(fragment); } catch (Exception) { }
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
            var map = new System.Collections.Generic.List<uint>();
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

        // ------------------------------------------------------------------ command line, report, log

        static bool Parse(string[] args, out RecJob job, out string control, out string report, out string error)
        {
            job = new RecJob();
            control = report = error = null;
            for (int i = 1; i < args.Length; i++)
            {
                int eq = args[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = args[i].Substring(0, eq).ToLowerInvariant(), v = args[i].Substring(eq + 1);
                int n;
                switch (k)
                {
                    case "out": job.Out = v; break;
                    case "control": control = v; break;
                    case "report": report = v; break;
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
                    case "cursor": job.Cursor = v == "1"; break;
                    case "hevc": job.Hevc = v == "1"; break;
                    case "software": job.Software = v == "1"; break;
                    case "warp": job.Warp = v == "1"; break;
                }
            }
            if (string.IsNullOrEmpty(job.Out)) { error = "No file name for the recording"; return false; }
            if (string.IsNullOrEmpty(control)) { error = "No control channel"; return false; }
            if (job.Window == IntPtr.Zero && job.Monitor == IntPtr.Zero)
                job.Monitor = Native.MonitorFromPoint(new POINT(), Native.MONITOR_DEFAULTTOPRIMARY);
            if (job.Window != IntPtr.Zero && !RecNative.IsWindow(job.Window)) { error = "That window has closed"; return false; }
            return true;
        }

        static void Report(string file, string line)
        {
            if (string.IsNullOrEmpty(file)) return;
            try { File.WriteAllText(file, line); } catch (Exception) { }
        }

        static readonly object logGate = new object();

        static void Log(string line)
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
