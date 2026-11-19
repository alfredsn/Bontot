using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>
    /// The dock's side of one recorder process, from the moment the recording bar opens until the video is saved:
    /// starts "Bontot.exe --record" in standby, keeps its job file current (camera, microphone, target…), tells it
    /// to arm, go, pause, resume and stop, and reads back its status and the camera preview from shared memory.
    /// Everything here runs on the dock's UI thread; nothing in it ever waits on the recorder.
    /// </summary>
    internal sealed class RecSession : IDisposable
    {
        public enum Phase { Starting, Ready, Arming, Armed, Recording, Stopping, Done }

        readonly DispatcherTimer timer;
        Process proc;
        string control, reportFile, jobFile;
        EventWaitHandle evStop, evPause, evResume, evStart, evConfig, evGo;
        RecChannel channel;
        int previewSeen, tick;
        byte[] previewBuf;
        bool goWanted, discard;
        Dictionary<string, string> job = new Dictionary<string, string>();

        public Phase State { get; private set; }
        public bool Paused { get; private set; }
        public RecStatus Status { get; private set; }
        public WriteableBitmap Preview { get; private set; }
        /// <summary>When done: "saved &lt;path&gt;[\nnote]", "error &lt;reason&gt;" or "cancelled".</summary>
        public string Result { get; private set; }
        public bool Discard { get { return discard; } }
        public string OutFile { get { string v; return job.TryGetValue("out", out v) ? v : null; } }

        public event Action Changed;          // the phase changed
        public event Action PreviewChanged;   // a new camera picture
        public event Action Tick;             // status read (about 30 times a second)

        public RecSession(Dispatcher ui)
        {
            timer = new DispatcherTimer(DispatcherPriority.Render, ui) { Interval = TimeSpan.FromMilliseconds(33) };
            timer.Tick += delegate { Poll(); };
        }

        /// <summary>Starts the recorder in standby with this job (camera, microphone and the rest).</summary>
        public void Launch(Dictionary<string, string> first)
        {
            string id = Guid.NewGuid().ToString("N");
            control = "Local\\Bontot.Rec." + id;
            string tmp = Path.GetTempPath();
            reportFile = Path.Combine(tmp, "bontot-rec-" + id + ".txt");
            jobFile = Path.Combine(tmp, "bontot-rec-" + id + ".job");
            evStop = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".stop");
            evPause = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".pause");
            evResume = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".resume");
            evStart = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".start");
            evConfig = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".config");
            evGo = new EventWaitHandle(false, EventResetMode.AutoReset, control + ".go");
            channel = RecChannel.Create(control + ".mem");
            job = new Dictionary<string, string>(first);
            WriteJob();
            var args = new[] { "--record", "control=" + control, "report=" + reportFile, "job=" + jobFile, "shared=" + channel.Name,
                "parent=" + Process.GetCurrentProcess().Id };
            var psi = new ProcessStartInfo(Config.ExePath, Quote(args)) { UseShellExecute = false, CreateNoWindow = true };
            proc = Process.Start(psi);
            State = Phase.Starting;
            timer.Start();
        }

        public bool Alive { get { return proc != null && State != Phase.Done; } }

        /// <summary>Changes the job (another camera, the microphone on or off…); the recorder picks it up at once.</summary>
        public void Configure(Dictionary<string, string> next)
        {
            if (!Alive) return;
            bool same = next.Count == job.Count;
            if (same) foreach (var kv in next) { string v; if (!job.TryGetValue(kv.Key, out v) || v != kv.Value) { same = false; break; } }
            if (same) return;
            job = new Dictionary<string, string>(next);
            WriteJob();
            try { evConfig.Set(); } catch (Exception ex) { Program.Log(ex); }
        }

        public void WriteLayout(RecLayout l) { if (channel != null) channel.WriteLayout(l); }

        /// <summary>Prepares the recording (encoder up, file open). It starts on <see cref="Go"/>, or at once with go = true.</summary>
        public void Arm(Dictionary<string, string> final, bool go)
        {
            if (!Alive || State >= Phase.Arming) return;
            job = new Dictionary<string, string>(final);
            WriteJob();
            goWanted = go;
            State = Phase.Arming;
            try { evStart.Set(); } catch (Exception ex) { Program.Log(ex); }
            Raise(Changed);
        }

        public void Go()
        {
            goWanted = true;
            if (State == Phase.Armed) { try { evGo.Set(); } catch (Exception ex) { Program.Log(ex); } }
        }

        public void SetPaused(bool pause)
        {
            if (State != Phase.Recording || pause == Paused) return;
            Paused = pause;
            try { (pause ? evPause : evResume).Set(); } catch (Exception ex) { Program.Log(ex); }
            Raise(Changed);
        }

        /// <summary>Stops: saves the video (or deletes it with discard). Before the start it just ends the session.</summary>
        public void Stop(bool discardIt)
        {
            if (proc == null || State == Phase.Done || State == Phase.Stopping) return;
            discard = discardIt;
            State = Phase.Stopping;
            try { evStop.Set(); } catch (Exception ex) { Program.Log(ex); }
            Raise(Changed);
        }

        /// <summary>Recorded time so far (pauses cut out), from the recorder's own clock.</summary>
        public TimeSpan Elapsed { get { return TimeSpan.FromTicks(Math.Max(0, Status.Media)); } }

        void Poll()
        {
            if (proc == null) return;
            tick++;
            if (channel != null)
            {
                Status = channel.ReadStatus();
                int w, h;
                if (channel.ReadPreview(ref previewSeen, ref previewBuf, out w, out h))
                {
                    if (Preview == null || Preview.PixelWidth != w || Preview.PixelHeight != h)
                        Preview = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    Preview.WritePixels(new Int32Rect(0, 0, w, h), previewBuf, w * 4, 0);
                    Raise(PreviewChanged);
                }
            }
            if (tick % 3 == 0 || State == Phase.Arming) ReadReport();
            Raise(Tick);
        }

        void ReadReport()
        {
            bool exited;
            try { exited = proc.HasExited; } catch (Exception) { exited = true; }
            string r = null;
            try { if (File.Exists(reportFile)) r = File.ReadAllText(reportFile); } catch (Exception) { }
            if (exited)
            {
                Result = r != null && (r.StartsWith("saved ") || r.StartsWith("error ") || r == "cancelled") ? r
                    : "error The recorder stopped unexpectedly (details in recorder.log)";
                Finish();
                return;
            }
            Phase was = State;
            if (r == "ready" && State == Phase.Starting) State = Phase.Ready;
            else if (r == "armed" && State == Phase.Arming)
            {
                State = Phase.Armed;
                if (goWanted) { try { evGo.Set(); } catch (Exception) { } }
            }
            else if (r == "started" && (State == Phase.Arming || State == Phase.Armed)) State = Phase.Recording;
            if (State != was) Raise(Changed);
        }

        void Finish()
        {
            timer.Stop();
            State = Phase.Done;
            Cleanup();
            Raise(Changed);
        }

        void Raise(Action a)
        {
            if (a == null) return;
            try { a(); } catch (Exception ex) { Program.Log(ex); }
        }

        void WriteJob()
        {
            var sb = new StringBuilder();
            foreach (var kv in job) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            // written next to the old one and swapped in, so the recorder never reads half a file
            string tmp = jobFile + ".new";
            try
            {
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(jobFile)) File.Replace(tmp, jobFile, null);
                else File.Move(tmp, jobFile);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                try { File.WriteAllText(jobFile, sb.ToString(), new UTF8Encoding(false)); } catch (Exception) { }
            }
        }

        static string Quote(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                string v = a.EndsWith("\\") ? a + "\\" : a;
                sb.Append('"').Append(v.Replace("\"", "\\\"")).Append('"');
            }
            return sb.ToString();
        }

        void Cleanup()
        {
            foreach (var e in new[] { evStop, evPause, evResume, evStart, evConfig, evGo }) if (e != null) { try { e.Dispose(); } catch (Exception) { } }
            evStop = evPause = evResume = evStart = evConfig = evGo = null;
            if (channel != null) { channel.Dispose(); channel = null; }
            foreach (var f in new[] { reportFile, jobFile }) { try { if (f != null && File.Exists(f)) File.Delete(f); } catch (Exception) { } }
            if (proc != null) { try { proc.Dispose(); } catch (Exception) { } }
            proc = null;
        }

        /// <summary>Quitting the dock: a recording is saved first (up to a few seconds), a standby just ends.</summary>
        public void EndNow(int waitMs)
        {
            if (proc == null) return;
            try
            {
                if (State != Phase.Stopping) evStop.Set();
                proc.WaitForExit(waitMs);
            }
            catch (Exception ex) { Program.Log(ex); }
            timer.Stop();
            State = Phase.Done;
            Cleanup();
        }

        public void Dispose()
        {
            if (proc != null) EndNow(2000);
            timer.Stop();
        }
    }
}
