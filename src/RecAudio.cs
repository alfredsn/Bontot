using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bontot
{
    /// <summary>
    /// Sound side of the recorder: what the computer plays (WASAPI loopback of the default output) and, if wanted,
    /// the default microphone, mixed into one 48 kHz stereo track.
    ///
    /// The track follows the recording's clock, not the devices: every packet is placed by its own time stamp, and
    /// whatever no device delivered is silence. That keeps sound and picture together across pauses, across the
    /// silence during which loopback sends nothing at all, and across a device that is unplugged or replaced (the
    /// default device is followed: headphones plugged in mid-recording are recorded from then on).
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

        readonly RecJob job;
        readonly RecClock clock;
        readonly RecWriter writer;
        readonly Action<string> log;
        readonly float[] ring = new float[RingFrames * Channels];
        long written;                             // frames handed to the encoder (absolute, from media time 0)
        volatile bool stop;
        Source speakers, mic;
        IMMDeviceEnumerator devices;

        public volatile string Warning;           // shown after the recording (e.g. "no microphone")
        public long Packets, Late;

        sealed class Source
        {
            public string Name;
            public int Flow, Role;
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
        }

        public RecAudio(RecJob job, RecClock clock, RecWriter writer, Action<string> log)
        {
            this.job = job;
            this.clock = clock;
            this.writer = writer;
            this.log = log;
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
                if (job.SystemAudio) speakers = new Source { Name = "system sound", Flow = Render, Role = RoleConsole };
                if (job.Mic) mic = new Source { Name = "microphone", Flow = Capture, Role = RoleCommunications };
                Open(speakers);
                Open(mic);
                if (mic != null && mic.Client == null) Warning = "No microphone was found, so it isn't in the recording";
                while (!stop)
                {
                    Poll(speakers);
                    Poll(mic);
                    if (clock.Running) Mix(clock.Media(RecNative.Now()) * Rate / 10000000 - LatencyFrames);
                    Thread.Sleep(10);
                }
                // the end: the last packets, then the track up to the recording's length
                Poll(speakers);
                Poll(mic);
                if (clock.Ended) Mix(clock.Length * Rate / 10000000);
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
                int hr = devices.GetDefaultAudioEndpoint(s.Flow, s.Role, out dev);
                if (hr != 0 || dev == null)
                {
                    if (!s.Missing) log("audio: no default " + s.Name + " device (0x" + hr.ToString("X8") + ")");
                    s.Missing = true;
                    s.RetryAt = DateTime.UtcNow.AddSeconds(2);
                    return;
                }
                string id;
                dev.GetId(out id);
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
                log("audio: " + s.Name + " " + s.SrcRate + " Hz, " + s.SrcChannels + " ch, " + (s.Float ? "float" : s.Bits + "-bit"));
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

        /// <summary>The default device changed (headphones plugged in): record the new one from now on.</summary>
        bool DefaultChanged(Source s)
        {
            IMMDevice dev = null;
            try
            {
                if (devices.GetDefaultAudioEndpoint(s.Flow, s.Role, out dev) != 0 || dev == null) return s.Client != null;
                string id;
                dev.GetId(out id);
                return id != s.DeviceId;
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
                if (DefaultChanged(s)) { log("audio: default " + s.Name + " changed"); Open(s); return; }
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
            if (!clock.Running) { s.NextIndex = -1; return; }   // paused or not started: this sound is not part of it
            if ((flags & Wasapi.BufferTimestampError) != 0 || qpc <= 0)
                qpc = RecNative.Now() - (long)frames * 10000000 / s.SrcRate;
            long media = clock.Media(qpc);
            if (media < 0) return;

            // to stereo float at the device's rate
            if (conv.Length < (frames + 1) * 2) conv = new float[(frames + 1) * 2 + 256];
            bool silent = (flags & Wasapi.BufferSilent) != 0;
            int stride = s.SrcChannels * (s.Bits / 8);
            byte* p = (byte*)data;
            conv[0] = s.LastL; conv[1] = s.LastR;   // the resampler blends across the packet boundary
            for (int i = 0; i < frames; i++)
            {
                float l = 0, r = 0;
                if (!silent)
                {
                    byte* f = p + i * stride;
                    l = Sample(s, f);
                    r = s.SrcChannels > 1 ? Sample(s, f + s.Bits / 8) : l;
                }
                conv[(i + 1) * 2] = l;
                conv[(i + 1) * 2 + 1] = r;
            }
            s.LastL = conv[frames * 2];
            s.LastR = conv[frames * 2 + 1];

            // to 48 kHz (linear: the device rate is almost always 48 or 44.1 kHz already)
            int outN;
            float[] src;
            if (s.SrcRate == Rate) { src = conv; outN = frames; Place(s, src, 2, outN, media); return; }
            double step = (double)s.SrcRate / Rate, pos = s.Phase;
            int cap = (int)(frames / step) + 4;
            if (res.Length < cap * 2) res = new float[cap * 2 + 256];
            outN = 0;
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
            for (int i = 0; i < n; i++)
            {
                long f = index + i;
                if (f < written) { Late++; continue; }          // arrived after its part was written
                if (f >= written + RingFrames) break;           // never happens unless the clock jumped
                int at = (int)(f % RingFrames) * 2;
                ring[at] += buf[offset + i * 2];
                ring[at + 1] += buf[offset + i * 2 + 1];
            }
        }

        // ------------------------------------------------------------------ the track

        /// <summary>Writes the mix up to frame <paramref name="until"/>; silence where nothing was placed.</summary>
        void Mix(long until)
        {
            while (written < until)
            {
                int n = (int)Math.Min(ChunkFrames, until - written);
                WriteChunk(n);
            }
        }

        void WriteChunk(int n)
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
                    o[i * 2] = ToShort(ring[at]);
                    o[i * 2 + 1] = ToShort(ring[at + 1]);
                    ring[at] = 0;
                    ring[at + 1] = 0;
                }
                MF.Unlock(buffer);
                MF.SetLength(buffer, bytes);
                Com.Check(MF.MFCreateSample(out sample), "Sound sample");
                Com.Check(MF.AddBuffer(sample, buffer), "Sound sample");
                long t = written * 10000000 / Rate, end = (written + n) * 10000000 / Rate;
                MF.SetTime(sample, t);
                MF.SetDuration(sample, end - t);
                Com.Check(writer.WriteAudio(sample), "Encode the sound");
                written += n;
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
}
