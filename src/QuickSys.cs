using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Networking.Connectivity;

namespace Bontot
{
    // ======================================================================================================
    // System state behind the Quick settings panel. Everything here uses documented Windows APIs only:
    // Core Audio (sound, microphone), Windows.Devices.Radios (Wi-Fi, Bluetooth), Windows.Networking
    // (connection name), WMI WmiMonitorBrightness (built-in display) and GetSystemPowerStatus (battery).
    // Settings Windows keeps private (night light, focus, airplane mode) are left to Windows' own panel.
    // ======================================================================================================

    #region Core Audio interop

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float db, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorCo { }

    #endregion

    /// <summary>One audio endpoint (speakers, headset, microphone) and its volume control.</summary>
    internal sealed class AudioEndpoint
    {
        public string Id, Name;
        public IAudioEndpointVolume Volume;

        public void Release()
        {
            if (Volume != null) { try { Marshal.ReleaseComObject(Volume); } catch (Exception) { } Volume = null; }
        }
    }

    /// <summary>The default output (volume, mute) and the default microphones (mute). Single-threaded: use it from the
    /// UI thread only. Device changes (headphones plugged in, a new default) are picked up by <see cref="Refresh"/>.</summary>
    internal sealed class AudioCtl : IDisposable
    {
        const int Render = 0, Capture = 1, RoleConsole = 0, RoleCommunications = 2, ClsctxAll = 23;
        static readonly Guid IidVolume = typeof(IAudioEndpointVolume).GUID;
        static readonly PROPERTYKEY FriendlyName = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
        /// <summary>Marks changes made from Bontot (Windows passes it to volume listeners).</summary>
        static Guid context = new Guid("6C3F4F9B-7D40-4C1E-9D0E-3B6A0D5E2B11");

        IMMDeviceEnumerator en;
        AudioEndpoint output;
        readonly List<AudioEndpoint> mics = new List<AudioEndpoint>();

        public bool HasOutput { get { return output != null; } }
        public string OutputName { get { return output != null ? output.Name : null; } }
        public double Level { get; private set; }      // 0..1
        public bool Muted { get; private set; }
        public bool HasMic { get { return mics.Count > 0; } }
        public bool MicMuted { get; private set; }

        /// <summary>Re-reads levels; with devices = true also looks for a new default device first.</summary>
        public void Refresh(bool devices)
        {
            try
            {
                if (en == null) en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                if (devices || output == null) UpdateDevices();
                ReadLevels();
            }
            catch (Exception ex)
            {
                // a device that just went away (unplugged USB headset): start over at the next refresh
                Program.Log("audio: " + ex.Message);
                ReleaseDevices();
            }
        }

        void UpdateDevices()
        {
            AudioEndpoint o = Swap(output, Default(Render, RoleConsole));
            output = o;
            var want = new List<AudioEndpoint>();
            foreach (int role in new[] { RoleConsole, RoleCommunications })
            {
                AudioEndpoint m = Default(Capture, role);
                if (m == null) continue;
                bool dup = false;
                foreach (var x in want) if (x.Id == m.Id) { dup = true; break; }
                if (dup) { m.Release(); continue; }
                AudioEndpoint same = null;
                foreach (var x in mics) if (x.Id == m.Id) { same = x; break; }
                if (same != null) { m.Release(); want.Add(same); }
                else want.Add(m);
            }
            foreach (var x in mics) if (!want.Contains(x)) x.Release();
            mics.Clear();
            mics.AddRange(want);
        }

        /// <summary>Keeps the endpoint that is already open when the default didn't change.</summary>
        static AudioEndpoint Swap(AudioEndpoint have, AudioEndpoint now)
        {
            if (have != null && now != null && have.Id == now.Id) { now.Release(); return have; }
            if (have != null) have.Release();
            return now;
        }

        AudioEndpoint Default(int flow, int role)
        {
            IMMDevice dev = null;
            try
            {
                if (en.GetDefaultAudioEndpoint(flow, role, out dev) != 0 || dev == null) return null;   // E_NOTFOUND: no device
                var e = new AudioEndpoint();
                if (dev.GetId(out e.Id) != 0) return null;
                e.Name = Name(dev);
                Guid iid = IidVolume;
                object o;
                if (dev.Activate(ref iid, ClsctxAll, IntPtr.Zero, out o) != 0 || o == null) return null;
                e.Volume = (IAudioEndpointVolume)o;
                return e;
            }
            finally { if (dev != null) Marshal.ReleaseComObject(dev); }
        }

        static string Name(IMMDevice dev)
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

        void ReadLevels()
        {
            if (output != null)
            {
                float v; bool m;
                if (output.Volume.GetMasterVolumeLevelScalar(out v) == 0) Level = Math.Max(0, Math.Min(1, v));
                if (output.Volume.GetMute(out m) == 0) Muted = m;
            }
            else { Level = 0; Muted = false; }
            bool all = mics.Count > 0;
            foreach (var x in mics)
            {
                bool m;
                if (x.Volume.GetMute(out m) != 0 || !m) all = false;
            }
            MicMuted = all;
        }

        /// <summary>Like the Windows volume slider: moving it up unmutes.</summary>
        public bool SetLevel(double level)
        {
            if (output == null) return false;
            level = Math.Max(0, Math.Min(1, level));
            Guid c = context;
            if (output.Volume.SetMasterVolumeLevelScalar((float)level, ref c) != 0) return false;
            Level = level;
            if (Muted && level > 0) SetMuted(false);
            return true;
        }

        public bool SetMuted(bool mute)
        {
            if (output == null) return false;
            Guid c = context;
            if (output.Volume.SetMute(mute, ref c) != 0) return false;
            Muted = mute;
            return true;
        }

        /// <summary>Mutes every default microphone (the one for apps and the one for calls, when they differ).</summary>
        public bool SetMicMuted(bool mute)
        {
            if (mics.Count == 0) return false;
            bool ok = true;
            foreach (var x in mics)
            {
                Guid c = context;
                if (x.Volume.SetMute(mute, ref c) != 0) ok = false;
            }
            ReadLevels();
            return ok;
        }

        void ReleaseDevices()
        {
            if (output != null) { output.Release(); output = null; }
            foreach (var x in mics) x.Release();
            mics.Clear();
        }

        public void Dispose()
        {
            ReleaseDevices();
            if (en != null) { try { Marshal.ReleaseComObject(en); } catch (Exception) { } en = null; }
        }
    }

    /// <summary>Completion of a Windows Runtime async call, delivered on the UI thread.</summary>
    internal static class WinRt
    {
        public static void Then<T>(IAsyncOperation<T> op, Dispatcher ui, Action<T> done, Action<Exception> failed)
        {
            AsyncOperationCompletedHandler<T> handler = delegate(IAsyncOperation<T> o, AsyncStatus s)
            {
                T result = default(T);
                Exception error = null;
                try
                {
                    if (s == AsyncStatus.Completed) result = o.GetResults();
                    else error = o.ErrorCode ?? new OperationCanceledException();
                }
                catch (Exception ex) { error = ex; }
                ui.BeginInvoke(new Action(delegate
                {
                    try { if (error == null) done(result); else failed(error); }
                    catch (Exception ex) { Program.Log(ex); }
                }));
            };
            try { op.Completed = handler; }
            catch (Exception ex) { ui.BeginInvoke(new Action(delegate { failed(ex); })); }
        }
    }

    /// <summary>Wi-Fi and Bluetooth radios. Loaded once (asynchronously); state changes from anywhere (Windows' own
    /// quick settings, a hardware key) arrive through <see cref="Changed"/> on the UI thread.</summary>
    internal sealed class RadioCtl
    {
        readonly Dispatcher ui;
        Radio wifi, bt;
        bool loading;
        public bool Loaded { get; private set; }
        /// <summary>Windows lets Bontot turn radios on and off (Privacy &amp; security › Radios).</summary>
        public bool Allowed { get; private set; }
        public event Action Changed;

        public RadioCtl(Dispatcher ui) { this.ui = ui; }

        public Radio WiFi { get { return wifi; } }
        public Radio Bluetooth { get { return bt; } }

        public void Load()
        {
            if (Loaded || loading) return;
            loading = true;
            try
            {
                WinRt.Then(Radio.RequestAccessAsync(), ui, delegate(RadioAccessStatus a)
                {
                    Allowed = a == RadioAccessStatus.Allowed;
                    List();
                }, delegate(Exception ex)
                {
                    Program.Log("radios access: " + ex.Message);
                    List();
                });
            }
            catch (Exception ex) { Program.Log(ex); Done(); }
        }

        void List()
        {
            try
            {
                WinRt.Then(Radio.GetRadiosAsync(), ui, delegate(IReadOnlyList<Radio> all)
                {
                    foreach (var r in all)
                    {
                        if (r.Kind == RadioKind.WiFi && wifi == null) wifi = r;
                        else if (r.Kind == RadioKind.Bluetooth && bt == null) bt = r;
                    }
                    foreach (var r in new[] { wifi, bt })
                        if (r != null) r.StateChanged += delegate { ui.BeginInvoke(new Action(Fire)); };
                    Done();
                }, delegate(Exception ex) { Program.Log("radios: " + ex.Message); Done(); });
            }
            catch (Exception ex) { Program.Log(ex); Done(); }
        }

        void Done()
        {
            loading = false;
            Loaded = true;
            Fire();
        }

        void Fire() { var h = Changed; if (h != null) h(); }

        /// <summary>Turns a radio on or off; done(null) on success, else a message for the user.</summary>
        public void Set(Radio r, bool on, Action<string> done)
        {
            if (r == null) { done("Not available"); return; }
            try
            {
                WinRt.Then(r.SetStateAsync(on ? RadioState.On : RadioState.Off), ui, delegate(RadioAccessStatus a)
                {
                    if (a == RadioAccessStatus.Allowed) done(null);
                    else
                    {
                        if (a == RadioAccessStatus.DeniedByUser || a == RadioAccessStatus.DeniedBySystem) Allowed = false;
                        done(a == RadioAccessStatus.DeniedByUser ? "Windows privacy settings don't let apps change radios"
                            : a == RadioAccessStatus.DeniedBySystem ? "Windows doesn't allow this right now"
                            : "Windows didn't change it");
                    }
                    Fire();
                }, delegate(Exception ex)
                {
                    Program.Log("radio set: " + ex.Message);
                    done("Windows didn't change it");
                    Fire();
                });
            }
            catch (Exception ex) { Program.Log(ex); done("Windows didn't change it"); }
        }
    }

    /// <summary>The connection Windows uses for the internet, read off the UI thread.</summary>
    internal sealed class NetInfo
    {
        public bool Online, Wlan, Wired;
        public string Name;
        public int Bars = -1;   // 0..5 for Wi-Fi, -1 unknown

        public static NetInfo Read()
        {
            var n = new NetInfo();
            try
            {
                ConnectionProfile p = NetworkInformation.GetInternetConnectionProfile();
                if (p == null) return n;
                NetworkConnectivityLevel level = p.GetNetworkConnectivityLevel();
                n.Online = level == NetworkConnectivityLevel.InternetAccess;
                n.Wlan = p.IsWlanConnectionProfile;
                n.Wired = !n.Wlan && !p.IsWwanConnectionProfile && level != NetworkConnectivityLevel.None;
                n.Name = p.ProfileName;
                if (n.Wlan)
                {
                    try { string ssid = p.WlanConnectionProfileDetails.GetConnectedSsid(); if (!string.IsNullOrEmpty(ssid)) n.Name = ssid; }
                    catch (Exception) { }   // newer Windows may hide the SSID without location access: keep the profile name
                    try { byte? b = p.GetSignalBars(); if (b.HasValue) n.Bars = b.Value; }
                    catch (Exception) { }
                }
            }
            catch (Exception ex) { Program.Log("network: " + ex.Message); }
            return n;
        }
    }

    /// <summary>Brightness of the built-in display through WMI. WMI calls can take a while, so they run on one
    /// background thread; while a slider is dragged only the newest value is sent.</summary>
    internal sealed class BrightnessCtl : IDisposable
    {
        readonly Dispatcher ui;
        readonly object gate = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread thread;
        int pendingSet = -1;
        bool pendingRead, disposed;
        DateTime lastSetUtc = DateTime.MinValue;

        /// <summary>null = not known yet, false = this display has no brightness control Windows exposes.</summary>
        public bool? Supported { get; private set; }
        public int Level { get; private set; }
        public event Action Changed;

        public BrightnessCtl(Dispatcher ui) { this.ui = ui; Level = -1; }

        public void RequestRead()
        {
            lock (gate) pendingRead = true;
            Start();
            wake.Set();
        }

        public void Set(int pct)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            lock (gate) { pendingSet = pct; lastSetUtc = DateTime.UtcNow; }
            Level = pct;
            Start();
            wake.Set();
        }

        /// <summary>A read that lands right after the user moved the slider would make the thumb jump back.</summary>
        public bool RecentlySet { get { lock (gate) return (DateTime.UtcNow - lastSetUtc).TotalMilliseconds < 1500; } }

        void Start()
        {
            lock (gate)
            {
                if (thread != null || disposed) return;
                thread = new Thread(Run) { IsBackground = true, Name = "Bontot.Brightness", Priority = ThreadPriority.BelowNormal };
                thread.Start();
            }
        }

        void Run()
        {
            while (true)
            {
                wake.WaitOne();
                int set;
                bool read;
                lock (gate)
                {
                    if (disposed) return;
                    set = pendingSet; pendingSet = -1;
                    read = pendingRead; pendingRead = false;
                }
                if (set >= 0) Write(set);
                if (read) Read();
                lock (gate) if (pendingSet >= 0 || pendingRead) wake.Set();
            }
        }

        void Read()
        {
            bool? supported = false;
            int level = -1;
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness, Active FROM WmiMonitorBrightness"))
                using (var all = s.Get())
                    foreach (ManagementObject o in all)
                        using (o)
                        {
                            object active = o["Active"];
                            if (active is bool && !(bool)active) continue;
                            level = Convert.ToInt32(o["CurrentBrightness"]);
                            supported = true;
                            break;
                        }
            }
            catch (ManagementException) { supported = false; }   // WBEM_E_NOT_SUPPORTED etc.: no built-in panel
            catch (Exception ex) { Program.Log("brightness: " + ex.Message); supported = Supported; }
            Post(supported, level);
        }

        void Write(int pct)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods"))
                using (var all = s.Get())
                    foreach (ManagementObject o in all)
                        using (o)
                        {
                            object active = o["Active"];
                            if (active is bool && !(bool)active) continue;
                            o.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, (byte)pct });
                        }
            }
            catch (Exception ex) { Program.Log("brightness set: " + ex.Message); }
        }

        void Post(bool? supported, int level)
        {
            ui.BeginInvoke(new Action(delegate
            {
                Supported = supported;
                if (level >= 0 && !RecentlySet) Level = level;
                var h = Changed;
                if (h != null) h();
            }));
        }

        public void Dispose()
        {
            lock (gate) disposed = true;
            wake.Set();
        }
    }

    /// <summary>Battery and energy saver, from GetSystemPowerStatus.</summary>
    internal struct PowerInfo
    {
        public bool HasBattery, OnAc, Saver;
        public int Percent;         // 0..100, -1 unknown
        public int SecondsLeft;     // -1 unknown or charging

        public static PowerInfo Read()
        {
            var p = new PowerInfo { Percent = -1, SecondsLeft = -1 };
            SYSTEM_POWER_STATUS s;
            if (!Native.GetSystemPowerStatus(out s)) return p;
            p.HasBattery = (s.BatteryFlag & 128) == 0 && s.BatteryFlag != 255;
            p.OnAc = s.ACLineStatus == 1;
            p.Saver = s.SystemStatusFlag == 1;
            p.Percent = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : -1;
            p.SecondsLeft = !p.OnAc && s.BatteryLifeTime > 0 ? s.BatteryLifeTime : -1;
            return p;
        }
    }
}
