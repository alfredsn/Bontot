using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// Sound side of the recorder: what the computer plays (WASAPI loopback of the default output) and, if wanted,
    /// a microphone (the one chosen, or the default), mixed into one 48 kHz stereo track; with separate tracks on,
    /// the file also carries the system sound and the microphone each on a track of its own, for editing.
    ///
    /// The tracks follow the recording's clock, not the devices: every packet is placed by its own time stamp, and
    /// whatever no device delivered is silence. That keeps sound and picture together across pauses, across the
    /// silence during which loopback sends nothing at all, and across a device that is unplugged or replaced (the
    /// default device is followed: headphones plugged in mid-recording are recorded from then on).
    ///
    /// The devices open before the recording starts (the bar shows their levels), so the first second is never
    /// lost to a device starting up. With the camera in the picture, the microphone is placed later by the
    /// camera's delay, so lips and voice match.
    /// One thread owns all of it (see <see cref="Run"/>).
    /// </summary>
    internal sealed unsafe class RecAudio : IDisposable
    {
        const int Rate = RecWriter.AudioRate, Channels = RecWriter.AudioChannels;
        const int RingFrames = Rate * 4;          // 4 s of mix room ahead of what is written
        const int LatencyFrames = Rate * 15 / 100; // a packet can arrive this late and still be mixed in
        const int ChunkFrames = Rate / 10;        // written to the encoder in pieces of up to 100 ms
        const int Render = 0, Capture = 1, RoleConsole = 0, RoleCommunications = 2, ClsctxAll = 23;
        const ushort FormatPcm = 1, FormatFloat = 3, FormatExtensible = 0xFFFE;

        readonly RecClock clock;
        readonly Action<string> log;
        volatile RecWriter writer;
        float[] ring = new float[RingFrames * Channels];         // the mix
        float[] ringSys, ringMic;                                // separate tracks (null when off)
        long written;                             // frames handed to the encoder (absolute, from media time 0)
        volatile bool stop;
        Source speakers, mic;
        IMMDeviceEnumerator devices;

        // what the engine asked for; picked up by the audio thread
        readonly object gate = new object();
        bool wantSys, wantMic, changed;
        string wantMicId;

        public volatile string Warning;           // shown after the recording (e.g. "no microphone")
        public long Packets, Late;
        float micPeak, sysPeak;
        long micDelay;                            // 100 ns: the microphone goes this much later (camera delay)

        public float MicPeak { get { return mic != null && mic.Client != null ? micPeak : 0; } }
        public float SysPeak { get { return speakers != null && speakers.Client != null ? sysPeak : 0; } }
        public string MicName { get { var m = mic; return m != null ? m.DeviceName : null; } }
        public bool MicMissing { get { var m = mic; return m != null && m.Missing; } }

        sealed class Source
        {
            public string Name, DeviceName;
            public int Flow, Role;
            public string WantId;                 // a chosen device; null = follow the default
            public IAudioClient Client;
            public IAudioCaptureClient Capture;
            public string DeviceId;
            public int SrcChannels, SrcRate, Bits;
            public bool Float;
            public long NextIndex = -1;           // where the next packet should go if it is on time
            public double Phase;                  // resampler position between packets
            public float LastL, LastR;
            public DateTime CheckAt, RetryAt;
            public bool Missing;
            public bool IsMic;
        }

        public RecAudio(RecJob job, RecClock clock, Action<string> log)
        {
            this.clock = clock;
            this.log = log;
            wantSys = job.SystemAudio;
            wantMic = job.Mic;
            wantMicId = string.IsNullOrEmpty(job.MicId) ? null : job.MicId;
            changed = true;
        }

        /// <summary>The file to write into, once the recording starts. Separate tracks need the writer's streams.</summary>
        public void Attach(RecWriter w, long micDelayHns)
        {
            Interlocked.Exchange(ref micDelay, Math.Max(0, micDelayHns));
            if (w != null && w.AudioTracks > 1)
            {
                ringSys = new float[RingFrames * Channels];
                ringMic = new float[RingFrames * Channels];
            }
            writer = w;
        }

        /// <summary>Turns sources on or off, or picks another microphone; works before and during the recording.</summary>
        public void Configure(bool system, bool micOn, string micId)
        {
            lock (gate)
            {
                if (string.IsNullOrEmpty(micId)) micId = null;
                if (system == wantSys && micOn == wantMic && micId == wantMicId) return;
                wantSys = system; wantMic = micOn; wantMicId = micId;
                changed = true;
            }
        }

        public void RequestStop() { stop = true; }

        // ------------------------------------------------------------------ the loop

        public void Run()
        {
            uint task = 0;
            IntPtr mm = IntPtr.Zero;
            try { mm = RecNative.AvSetMmThreadCharacteristics("Audio", ref task); } catch (Exception) { }
            try
            {
                devices = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                while (!stop)
                {
                    ApplyConfig();
                    Poll(speakers);
                    Poll(mic);
                    micPeak *= 0.90f;
                    sysPeak *= 0.90f;
                    if (clock.Running && writer != null) Mix(clock.Media(RecNative.Now()) * Rate / 10000000 - LatencyFrames);
                    Thread.Sleep(10);
                }
                // the end: the last packets, then the track up to the recording's length
                Poll(speakers);
                Poll(mic);
                if (clock.Ended && writer != null) Mix(clock.Length * Rate / 10000000);
            }
            catch (Exception ex) { log("audio: " + ex); }
            finally
            {
                Close(speakers);
                Close(mic);
                if (devices != null) { try { Marshal.ReleaseComObject(devices); } catch (Exception) { } devices = null; }
                if (mm != IntPtr.Zero) { try { RecNative.AvRevertMmThreadCharacteristics(mm); } catch (Exception) { } }
            }
        }

        void ApplyConfig()
        {
            bool sys, m; string id;
            lock (gate)
            {
                if (!changed) return;
                changed = false;
                sys = wantSys; m = wantMic; id = wantMicId;
            }
            if (sys && speakers == null) { speakers = new Source { Name = "system sound", Flow = Render, Role = RoleConsole }; Open(speakers); }
            if (!sys && speakers != null) { Close(speakers); speakers = null; log("audio: system sound off"); }
            if (m && (mic == null || mic.WantId != id))
            {
                if (mic != null) Close(mic);
                mic = new Source { Name = "microphone", Flow = Capture, Role = RoleCommunications, WantId = id, IsMic = true };
                Open(mic);
                if (mic.Client == null) Warning = "No microphone was found, so it isn't in the recording";
                else Warning = null;
            }
            if (!m && mic != null) { Close(mic); mic = null; log("audio: microphone off"); }
        }

        // ------------------------------------------------------------------ devices

        void Open(Source s)
        {
            if (s == null) return;
            Close(s);
            s.CheckAt = DateTime.UtcNow.AddSeconds(2);
            IMMDevice dev = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                int hr = -1;
                if (s.WantId != null)
                {
                    hr = devices.GetDevice(s.WantId, out dev);
                    int state;
                    if (hr == 0 && dev != null && (dev.GetState(out state) != 0 || state != 1 /* active */))
                    {
                        Marshal.ReleaseComObject(dev); dev = null; hr = -1;
                    }
                    if (hr != 0 && !s.Missing) log("audio: the chosen " + s.Name + " isn't connected; using the default one");
                }
                if (hr != 0 || dev == null) hr = devices.GetDefaultAudioEndpoint(s.Flow, s.Role, out dev);
                if (hr != 0 || dev == null)
                {
                    if (!s.Missing) log("audio: no default " + s.Name + " device (0x" + hr.ToString("X8") + ")");
                    s.Missing = true;
                    s.RetryAt = DateTime.UtcNow.AddSeconds(2);
                    return;
                }
                string id;
                dev.GetId(out id);
                s.DeviceName = AudioNames.Of(dev);
                Guid iid = Wasapi.IidAudioClient;
                object o;
                Com.Check(dev.Activate(ref iid, ClsctxAll, IntPtr.Zero, out o), "Open the " + s.Name);
                var client = (IAudioClient)o;
                Com.Check(client.GetMixFormat(out fmt), "Read the " + s.Name + " format");
                ushort tag = (ushort)Marshal.ReadInt16(fmt, 0);
                s.SrcChannels = Marshal.ReadInt16(fmt, 2);
                s.SrcRate = Marshal.ReadInt32(fmt, 4);
                s.Bits = Marshal.ReadInt16(fmt, 14);
                if (tag == FormatExtensible)
                {
                    var sub = (Guid)Marshal.PtrToStructure(fmt + 24, typeof(Guid));
                    s.Float = sub == Wasapi.SubtypeFloat;
                    if (!s.Float && sub != Wasapi.SubtypePcm) throw new RecException(-1, "The " + s.Name + " uses a sound format the recorder can't read");
                }
                else s.Float = tag == FormatFloat;
                if (s.SrcChannels < 1 || s.SrcRate < 8000 || (s.Float && s.Bits != 32) || (!s.Float && s.Bits != 16 && s.Bits != 24 && s.Bits != 32))
                    throw new RecException(-1, "The " + s.Name + " uses a sound format the recorder can't read");

                uint flags = s.Flow == Render ? Wasapi.Loopback : 0;
                Com.Check(client.Initialize(0 /* shared */, flags | Wasapi.NoPersist, 2000000 /* 200 ms */, 0, fmt, IntPtr.Zero), "Start the " + s.Name);
                Guid cid = Wasapi.IidCaptureClient;
                object c;
                Com.Check(client.GetService(ref cid, out c), "Start the " + s.Name);
                s.Client = client;
                s.Capture = (IAudioCaptureClient)c;
                Com.Check(client.Start(), "Start the " + s.Name);
                s.DeviceId = id;
                s.NextIndex = -1;
                s.Phase = 0;
                s.Missing = false;
                log("audio: " + s.Name + " \"" + s.DeviceName + "\" " + s.SrcRate + " Hz, " + s.SrcChannels + " ch, " + (s.Float ? "float" : s.Bits + "-bit"));
            }
            catch (Exception ex)
            {
                log("audio: " + s.Name + ": " + ex.Message);
                Close(s);
                s.Missing = true;
                s.RetryAt = DateTime.UtcNow.AddSeconds(3);
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (dev != null) Marshal.ReleaseComObject(dev);
            }
        }

        static void Close(Source s)
        {
            if (s == null) return;
            if (s.Client != null) { try { s.Client.Stop(); } catch (Exception) { } }
            if (s.Capture != null) { try { Marshal.ReleaseComObject(s.Capture); } catch (Exception) { } s.Capture = null; }
            if (s.Client != null) { try { Marshal.ReleaseComObject(s.Client); } catch (Exception) { } s.Client = null; }
        }

        /// <summary>The default device changed (headphones plugged in): record the new one from now on.
        /// A chosen microphone is kept; if it was missing, it is looked for again.</summary>
        bool DefaultChanged(Source s)
        {
            IMMDevice dev = null;
            try
            {
                if (s.WantId != null) return s.DeviceId != s.WantId && Exists(s.WantId);
                if (devices.GetDefaultAudioEndpoint(s.Flow, s.Role, out dev) != 0 || dev == null) return s.Client != null;
                string id;
                dev.GetId(out id);
                return id != s.DeviceId;
            }
            catch (Exception) { return false; }
            finally { if (dev != null) Marshal.ReleaseComObject(dev); }
        }

        bool Exists(string id)
        {
            IMMDevice dev = null;
            try
            {
                int state;
                return devices.GetDevice(id, out dev) == 0 && dev != null && dev.GetState(out state) == 0 && state == 1;
            }
            catch (Exception) { return false; }
            finally { if (dev != null) Marshal.ReleaseComObject(dev); }
        }

        // ------------------------------------------------------------------ capture

        void Poll(Source s)
        {
            if (s == null) return;
            DateTime now = DateTime.UtcNow;
            if (s.Client == null)
            {
                if (now >= s.RetryAt) Open(s);
                return;
            }
            if (now >= s.CheckAt)
            {
                s.CheckAt = now.AddSeconds(2);
                if (DefaultChanged(s)) { log("audio: " + s.Name + " device changed"); Open(s); return; }
            }
            try
            {
                for (int guard = 0; guard < 64; guard++)
                {
                    uint next;
                    int hr = s.Capture.GetNextPacketSize(out next);
                    if (hr == Wasapi.DeviceInvalidated) { log("audio: " + s.Name + " went away"); Open(s); return; }
                    Com.Check(hr, "Read the " + s.Name);
                    if (next == 0) return;
                    IntPtr data;
                    uint frames, flags;
                    ulong devPos, qpc;
                    hr = s.Capture.GetBuffer(out data, out frames, out flags, out devPos, out qpc);
                    if (hr == Wasapi.DeviceInvalidated) { Open(s); return; }
                    Com.Check(hr, "Read the " + s.Name);
                    try { Take(s, data, (int)frames, flags, (long)qpc); }
                    finally { s.Capture.ReleaseBuffer(frames); }
                }
            }
            catch (Exception ex)
            {
                log("audio: " + s.Name + ": " + ex.Message);
                Open(s);
            }
        }

        float[] conv = new float[0], res = new float[0];

        void Take(Source s, IntPtr data, int frames, uint flags, long qpc)
        {
            if (frames <= 0) return;
            Packets++;
            bool silent = (flags & Wasapi.BufferSilent) != 0;
            bool rec = clock.Running && writer != null;

            // to stereo float at the device's rate (and the level for the meters)
            if (conv.Length < (frames + 1) * 2) conv = new float[(frames + 1) * 2 + 256];
            int stride = s.SrcChannels * (s.Bits / 8);
            byte* p = (byte*)data;
            conv[0] = s.LastL; conv[1] = s.LastR;   // the resampler blends across the packet boundary
            float peak = 0;
            for (int i = 0; i < frames; i++)
            {
                float l = 0, r = 0;
                if (!silent)
                {
                    byte* f = p + i * stride;
                    l = Sample(s, f);
                    r = s.SrcChannels > 1 ? Sample(s, f + s.Bits / 8) : l;
                    float a = Math.Max(Math.Abs(l), Math.Abs(r));
                    if (a > peak) peak = a;
                }
                conv[(i + 1) * 2] = l;
                conv[(i + 1) * 2 + 1] = r;
            }
            s.LastL = conv[frames * 2];
            s.LastR = conv[frames * 2 + 1];
            if (s.IsMic) { if (peak > micPeak) micPeak = peak; }
            else if (peak > sysPeak) sysPeak = peak;

            if (!rec) { s.NextIndex = -1; return; }   // paused or not started: this sound is not part of it
            if ((flags & Wasapi.BufferTimestampError) != 0 || qpc <= 0)
                qpc = RecNative.Now() - (long)frames * 10000000 / s.SrcRate;
            if (s.IsMic) qpc += Interlocked.Read(ref micDelay);
            long media = clock.Media(qpc);
            if (media < 0) return;

            // to 48 kHz (linear: the device rate is almost always 48 or 44.1 kHz already)
            if (s.SrcRate == Rate) { Place(s, conv, 2, frames, media); return; }
            double step = (double)s.SrcRate / Rate, pos = s.Phase;
            int cap = (int)(frames / step) + 4;
            if (res.Length < cap * 2) res = new float[cap * 2 + 256];
            int outN = 0;
            while (pos < frames && outN < cap)
            {
                int i0 = (int)pos;
                float k = (float)(pos - i0);
                res[outN * 2] = conv[i0 * 2] * (1 - k) + conv[(i0 + 1) * 2] * k;
                res[outN * 2 + 1] = conv[i0 * 2 + 1] * (1 - k) + conv[(i0 + 1) * 2 + 1] * k;
                outN++;
                pos += step;
            }
            s.Phase = pos - frames;
            Place(s, res, 0, outN, media);
        }

        static float Sample(Source s, byte* f)
        {
            if (s.Float) return *(float*)f;
            switch (s.Bits)
            {
                case 16: return *(short*)f / 32768f;
                case 24: return ((f[0] << 8) | (f[1] << 16) | (f[2] << 24)) / 2147483648f;
                default: return *(int*)f / 2147483648f;
            }
        }

        /// <summary>Adds a packet into the mix at its place on the recording's timeline. A packet within 20 ms of
        /// where the previous one ended is joined to it (time stamps jitter; a gap or overlap would click).</summary>
        void Place(Source s, float[] buf, int offset, int n, long media)
        {
            long index = media * Rate / 10000000;
            if (s.NextIndex >= 0 && Math.Abs(index - s.NextIndex) <= Rate / 50) index = s.NextIndex;
            s.NextIndex = index + n;
            float[] own = s.IsMic ? ringMic : ringSys;
            for (int i = 0; i < n; i++)
            {
                long f = index + i;
                if (f < written) { Late++; continue; }          // arrived after its part was written
                if (f >= written + RingFrames) break;           // never happens unless the clock jumped
                int at = (int)(f % RingFrames) * 2;
                float l = buf[offset + i * 2], r = buf[offset + i * 2 + 1];
                ring[at] += l;
                ring[at + 1] += r;
                if (own != null) { own[at] += l; own[at + 1] += r; }
            }
        }

        // ------------------------------------------------------------------ the tracks

        /// <summary>Writes the tracks up to frame <paramref name="until"/>; silence where nothing was placed.</summary>
        void Mix(long until)
        {
            while (written < until)
            {
                int n = (int)Math.Min(ChunkFrames, until - written);
                WriteChunk(0, ring, n);
                if (ringSys != null && writer.AudioTracks > 2)
                {
                    WriteChunk(1, ringSys, n);
                    WriteChunk(2, ringMic, n);
                }
                written += n;
            }
        }

        void WriteChunk(int track, float[] src, int n)
        {
            IntPtr buffer = IntPtr.Zero, sample = IntPtr.Zero;
            try
            {
                uint bytes = (uint)(n * Channels * 2);
                Com.Check(MF.MFCreateMemoryBuffer(bytes, out buffer), "Sound buffer");
                IntPtr data;
                uint max;
                Com.Check(MF.Lock(buffer, out data, out max), "Sound buffer");
                short* o = (short*)data;
                for (int i = 0; i < n; i++)
                {
                    int at = (int)((written + i) % RingFrames) * 2;
                    o[i * 2] = ToShort(src[at]);
                    o[i * 2 + 1] = ToShort(src[at + 1]);
                    src[at] = 0;
                    src[at + 1] = 0;
                }
                MF.Unlock(buffer);
                MF.SetLength(buffer, bytes);
                Com.Check(MF.MFCreateSample(out sample), "Sound sample");
                Com.Check(MF.AddBuffer(sample, buffer), "Sound sample");
                long t = written * 10000000 / Rate, end = (written + n) * 10000000 / Rate;
                MF.SetTime(sample, t);
                MF.SetDuration(sample, end - t);
                Com.Check(writer.WriteAudio(track, sample), "Encode the sound");
            }
            finally { Com.Release(ref sample); Com.Release(ref buffer); }
        }

        static short ToShort(float v)
        {
            // two sources at full level would overflow: soft limit instead of wrapping around
            if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
            return (short)Math.Round(v * 32767f);
        }

        public void Dispose()
        {
            stop = true;
        }
    }

    /// <summary>Friendly names and the list of microphones (for the bar and settings).</summary>
    internal static class AudioNames
    {
        static readonly PROPERTYKEY FriendlyName = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

        public static string Of(IMMDevice dev)
        {
            IPropertyStore ps = null;
            try
            {
                if (dev.OpenPropertyStore(0, out ps) != 0 || ps == null) return null;
                PROPERTYKEY k = FriendlyName;
                PROPVARIANT pv;
                if (ps.GetValue(ref k, out pv) != 0) return null;
                try { return pv.vt == 31 && pv.p != IntPtr.Zero ? Marshal.PtrToStringUni(pv.p) : null; }   // VT_LPWSTR
                finally { Native.PropVariantClear(ref pv); }
            }
            catch (Exception) { return null; }
            finally { if (ps != null) Marshal.ReleaseComObject(ps); }
        }

        /// <summary>Active microphones: (id, name), the default communications one first.</summary>
        public static System.Collections.Generic.List<CamDevice> Microphones()
        {
            var list = new System.Collections.Generic.List<CamDevice>();
            IMMDeviceEnumerator en = null;
            IntPtr coll = IntPtr.Zero;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                string def = null;
                IMMDevice d;
                if (en.GetDefaultAudioEndpoint(1, 2, out d) == 0 && d != null) { d.GetId(out def); Marshal.ReleaseComObject(d); }
                if (en.EnumAudioEndpoints(1 /* capture */, 1 /* active */, out coll) != 0 || coll == IntPtr.Zero) return list;
                uint n;
                if (Vt<Com.FnOutU>.At(coll, 3)(coll, out n) < 0) return list;
                for (uint i = 0; i < n; i++)
                {
                    IntPtr dp;
                    if (Vt<Com.FnUOutP>.At(coll, 4)(coll, i, out dp) < 0 || dp == IntPtr.Zero) continue;
                    try
                    {
                        var dev = (IMMDevice)Marshal.GetObjectForIUnknown(dp);
                        try
                        {
                            string id;
                            dev.GetId(out id);
                            var c = new CamDevice { Link = id, Name = Of(dev) ?? "Microphone" };
                            if (id == def) list.Insert(0, c); else list.Add(c);
                        }
                        finally { Marshal.ReleaseComObject(dev); }
                    }
                    finally { Marshal.Release(dp); }
                }
            }
            catch (Exception) { }
            finally
            {
                if (coll != IntPtr.Zero) Marshal.Release(coll);
                if (en != null) Marshal.ReleaseComObject(en);
            }
            return list;
        }
    }
}
