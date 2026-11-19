using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>
    /// Screen recording from the dock. A click on the item opens the recording bar: choose the screen, a window
    /// or a part of it, the camera, the microphone and the computer's sound, and where the camera goes. The
    /// camera shows on the screen exactly where it lands in the video; drag it, resize it, scroll to zoom in.
    /// The recorder runs as its own process (Bontot.exe --record, see RecEngine), already warm while the bar
    /// is open, so the recording starts on the dot. While recording, a small pill at the top shows the time with
    /// pause and stop, and the item shows the time too. None of these controls are ever in the video.
    /// Videos go to Videos\Screen Recordings (or the folder chosen in the settings).
    /// </summary>
    internal partial class DockWindow
    {
        Tile recTile;
        TextBlock recTime;
        string recLast;

        RecSession rec;                 // the recorder process while the bar is open or a recording runs
        RecBar recBar;
        RecPill recPill;
        RecBubble recBubble;
        RecGuides recGuides;
        RecCountdown recCount;
        RecEditor recEditor;
        bool recArmed;                  // the record button was pressed: counting down, recording or saving
        bool recAutoStart;              // quick start from the menu: record as soon as the recorder is ready
        bool recReopen;                 // the countdown was cancelled: back to the bar afterwards
        bool recDockHidden;
        int recMode;                    // 0 the screen, 1 a window, 2 a part of the screen
        IntPtr recWin;
        Int32Rect recCrop;
        RECT recScreen;                 // the monitor being recorded (physical pixels)
        Vector recPillOffset;           // where the pill was moved to (for the next recording too)
        RECT recAreaSeen;
        RecLayout recLayout;            // the layout as the user set it (with the camera even when it's off)
        List<CamDevice> recCams = new List<CamDevice>(), recMics = new List<CamDevice>();
        int recCamSeen = -1;

        const int HkRecord = 20, HkPause = 21, HkCamera = 22, HkPreset = 23;   // HkPreset .. HkPreset + 4

        /// <summary>True from the record button until the video is saved.</summary>
        bool Recording { get { return rec != null && recArmed; } }
        bool RecStopping { get { return rec != null && rec.State == RecSession.Phase.Stopping; } }

        static string RecordingsFolder
        {
            get
            {
                if (!string.IsNullOrEmpty(Config.RecFolder)) return Config.RecFolder;
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Screen Recordings");
            }
        }

        // ================================================================== the dock item

        Tile RecordTile()
        {
            Tile t = Builtin("record", "Screen recording");
            if (recTime == null || !ReferenceEquals(recTime.Tag, t))
            {
                // the running time, in a small red pill along the bottom of the item
                recTime = new TextBlock
                {
                    Foreground = Brushes.White, FontSize = Math.Round(S * 0.27), FontWeight = FontWeights.SemiBold, Tag = t,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                var pill = new Border
                {
                    Child = recTime, Height = Math.Round(S * 0.4), CornerRadius = new CornerRadius(S * 0.2), Padding = new Thickness(4, 0, 4, 0),
                    Background = Hex(0xFFE5484D), BorderBrush = Hex(0xCC10152A), BorderThickness = new Thickness(1.2),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -5),
                    IsHitTestVisible = false
                };
                ((Grid)t.Root).Children.Add(pill);
            }
            recTile = t;
            ShowRecordState();
            return t;
        }

        void ShowRecordState()
        {
            if (recTime == null) return;
            var t = recTime.Tag as Tile;
            var pill = recTime.Parent as Border;
            bool on = Recording && rec.State >= RecSession.Phase.Recording;
            if (pill != null) pill.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            recTime.Text = RecStopping ? "…" : Elapsed();
            if (t != null && t.Full != Recording)
            {
                t.Full = Recording;   // the glyph's second look: a stop square
                t.Icon.Source = Glyphs.For("record", Recording);
            }
        }

        static string Clock(TimeSpan d)
        {
            if (d < TimeSpan.Zero) d = TimeSpan.Zero;
            return d.TotalHours >= 1 ? ((int)d.TotalHours) + ":" + d.Minutes.ToString("00") + ":" + d.Seconds.ToString("00") : ((int)d.TotalMinutes) + ":" + d.Seconds.ToString("00");
        }

        string Elapsed()
        {
            if (!Recording) return "";
            string s = Clock(rec.Elapsed);
            return rec.Paused ? "❚❚ " + s : s;
        }

        string RecordTip()
        {
            if (!Recording) return rec != null ? "The recording bar is open" : "Record the screen, a window or a part of it · with your camera if you like";
            if (RecStopping) return "Saving the video…";
            if (rec.State < RecSession.Phase.Recording) return "Starting…";
            return (rec.Paused ? "Paused at " : "Recording · ") + Clock(rec.Elapsed) + " · click to stop and save";
        }

        void RecordClick(Tile t)
        {
            if (Recording) { RecStop(false); return; }
            OpenRecBar();
        }

        int RecIndex() { return recTile != null ? tiles.IndexOf(recTile) : -1; }

        /// <summary>The quick menu (right-click): start right away, or change the basics.</summary>
        void RecordMenu(ContextMenu m, Tile t)
        {
            if (Recording)
            {
                Item(m, "Stop and save", RecShortcut.Record, RecStopping ? null : (Action)delegate { RecStop(false); });
                Item(m, rec.Paused ? "Resume" : "Pause", RecShortcut.With("P"), RecStopping ? null : (Action)RecPause);
                Item(m, "Stop and delete", null, RecStopping ? null : (Action)delegate { RecStop(true); });
                return;
            }
            Item(m, "Open the recording bar", RecShortcut.Record, OpenRecBar);
            m.Items.Add(new Separator());
            Item(m, "Record entire screen", null, rec != null ? null : (Action)delegate { RecQuick(0, IntPtr.Zero); });
            var wins = new MenuItem { Header = "Record a window" };
            foreach (var w in RecWindowsList())
            {
                IntPtr h = w.Item1;
                var mi = Item(m, wins, Shorten(w.Item2, 60), Native.IsIconic(h) ? "minimized" : null, rec != null ? null : (Action)delegate { RecQuick(1, h); });
                if (w.Item3 != null) mi.Icon = new Image { Source = w.Item3, Width = 16, Height = 16 };
            }
            if (wins.Items.Count == 0 || rec != null) wins.IsEnabled = false;
            m.Items.Add(wins);
            Item(m, "Record part of the screen…", null, rec != null ? null : (Action)delegate { RecQuick(2, IntPtr.Zero); });
            m.Items.Add(new Separator());
            Check(Item(m, "Camera", RecShortcut.With("C"), delegate { Config.RecCam = !Config.RecCam; Config.SaveSettings(); }), Config.RecCam);
            Check(Item(m, "Record computer sound", null, delegate { Config.RecSound = !Config.RecSound; Config.SaveSettings(); }), Config.RecSound);
            Check(Item(m, "Record microphone", null, delegate { Config.RecMic = !Config.RecMic; Config.SaveSettings(); }), Config.RecMic);
            Check(Item(m, "Show the pointer", null, delegate { Config.RecPointer = !Config.RecPointer; Config.SaveSettings(); }), Config.RecPointer);
            m.Items.Add(new Separator());
            if (recLast != null && File.Exists(recLast))
            {
                string last = recLast;
                Item(m, "Play last recording", null, delegate { Open(last, null, null, null, null, System.IO.Path.GetFileName(last)); });
                Item(m, "Show last recording in folder", null, delegate { RecReveal(last); });
            }
            Item(m, "Open Screen Recordings folder", null, delegate
            {
                try { Directory.CreateDirectory(RecordingsFolder); } catch (Exception) { }
                ShellOpen(RecordingsFolder, null);
            });
            Item(m, "Recording settings…", null, delegate { OpenSettings("record"); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowRecord = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        static MenuItem Check(MenuItem mi, bool on) { mi.IsChecked = on; return mi; }

        /// <summary>Visible top-level windows of the apps in the dock: handle, "App — Title", icon.</summary>
        List<Tuple<IntPtr, string, ImageSource>> RecWindowsList()
        {
            var list = new List<Tuple<IntPtr, string, ImageSource>>();
            var seen = new HashSet<IntPtr>();
            foreach (var x in tiles)
                foreach (var w in x.Windows)
                {
                    if (!seen.Add(w.Hwnd) || !Native.IsWindowVisible(w.Hwnd)) continue;
                    list.Add(Tuple.Create(w.Hwnd, x.Name + " — " + w.Title, x.Icon != null ? x.Icon.Source : null));
                }
            return list;
        }

        // ================================================================== the session

        /// <summary>Opens the recording bar (and starts the recorder warm in the background).</summary>
        void OpenRecBar()
        {
            if (rec != null)
            {
                if (Recording) return;
                if (recBar != null) { recBar.Activate(); return; }
            }
            if (!RecBegin(0, IntPtr.Zero)) return;
            recBar = new RecBar();
            recBar.Anchor = BarAnchor;
            recBar.RecordClicked = RecStart;
            recBar.CloseClicked = RecClose;
            recBar.NoticeClicked = delegate { if (rec != null && rec.Status.CamState == RecCamState.Denied) ShellOpen("ms-settings:privacy-webcam", null); };
            recBar.Screen.Click = delegate
            {
                // one display: just that; more: which one (the bar, camera and editor move along)
                if (RecMonitors().Count > 1) ScreenMenu(recBar.Screen);
                else RecSetTarget(0, IntPtr.Zero);
            };
            recBar.Window.Click = delegate { WindowMenu(recBar.Window); };
            recBar.Area.Click = PickRegion;
            recBar.Camera.Click = delegate { CameraMenu(recBar.Camera); };
            recBar.Mic.Click = delegate { MicMenu(recBar.Mic); };
            recBar.Sound.Click = delegate { Config.RecSound = !Config.RecSound; Config.SaveSettings(); RecConfigure(); };
            recBar.Layout.Click = delegate { LayoutMenu(recBar.Layout, false); };
            recBar.More.Click = delegate { MoreMenu(recBar.More); };
            recBar.Closed += delegate { recBar = null; };
            RecBarSync();
            recBar.Appear();
        }

        /// <summary>Quick start from the menu: no bar, the recording starts once the recorder is ready.</summary>
        void RecQuick(int mode, IntPtr window)
        {
            if (rec != null) return;
            if (mode == 2)
            {
                // choose the part first; the recorder starts after
                var picker = new RegionPicker(mon, dpi);
                RECT m = mon;
                picker.Done += delegate(Int32Rect? r)
                {
                    if (!r.HasValue) return;
                    if (!RecBegin(0, IntPtr.Zero)) return;
                    recScreen = m;
                    recMode = 2; recCrop = r.Value;
                    RecTargetChanged();
                    recAutoStart = true;
                };
                picker.Show();
                picker.Activate();
                return;
            }
            if (!RecBegin(mode, window)) return;
            recAutoStart = true;
        }

        bool RecBegin(int mode, IntPtr window)
        {
            try
            {
                recCams = RecCamera.Find();
                recMics = AudioNames.Microphones();
            }
            catch (Exception ex) { Program.Log(ex); }
            // a test picture instead of a camera (settings.ini: recCameraDevice=test:pattern), for trying layouts in the dark
            if (Config.RecCamLink == RecCamera.TestLink) recCams.Insert(0, new CamDevice { Name = "Test pattern", Link = RecCamera.TestLink });
            recMode = 0; recWin = IntPtr.Zero; recScreen = mon; recAreaSeen = new RECT();
            recArmed = recAutoStart = recReopen = false;
            recCamSeen = -1;
            if (mode == 1 && window != IntPtr.Zero) { recMode = 1; recWin = window; recScreen = MonitorOf(window); }
            RecLoadLayout();
            try
            {
                rec = new RecSession(Dispatcher);
                rec.Changed += RecChanged;
                rec.Tick += RecTick;
                rec.PreviewChanged += RecPreview;
                rec.Launch(RecJob(false));
                rec.WriteLayout(RecEffective());
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (rec != null) { try { rec.Dispose(); } catch (Exception) { } rec = null; }
                ShowHint("Couldn't start the recorder", ex.Message, 5000, RecIndex());
                return false;
            }
            RecKeys(true);
            RecSyncBubble();
            tipKey = null;
            return true;
        }

        /// <summary>Everything the recorder needs to know, as the job file's key=value pairs.</summary>
        Dictionary<string, string> RecJob(bool final)
        {
            var j = new Dictionary<string, string>();
            j["out"] = final ? NewRecordingFile() : System.IO.Path.Combine(RecordingsFolder, "standby.mp4");
            j["fps"] = Config.RecFps.ToString(CultureInfo.InvariantCulture);
            j["quality"] = Config.RecQuality.ToString(CultureInfo.InvariantCulture);
            j["maxheight"] = Config.RecMaxHeight.ToString(CultureInfo.InvariantCulture);
            j["hevc"] = Config.RecHevc ? "1" : "0";
            j["audio"] = Config.RecSound ? "1" : "0";
            j["mic"] = Config.RecMic ? "1" : "0";
            j["micid"] = Config.RecMicId ?? "";
            j["tracks"] = Config.RecTracks ? "1" : "0";
            j["cursor"] = Config.RecPointer ? "1" : "0";
            j["clicks"] = Config.RecClicks ? "1" : "0";
            j["clickcolor"] = (AccentArgb & 0xFFFFFF).ToString("X6");
            string cam = RecCameraLink();
            j["camera"] = Config.RecCam && cam != null ? cam : "";
            j["camheight"] = Config.RecCamHeight.ToString(CultureInfo.InvariantCulture);
            j["camiso"] = Config.RecCamIso ? "1" : "0";
            j["syncms"] = Config.RecSyncMs.ToString(CultureInfo.InvariantCulture);
            j["layout"] = RecLayoutText.Write(RecEffective());
            if (recMode == 1 && recWin != IntPtr.Zero) j["window"] = recWin.ToInt64().ToString(CultureInfo.InvariantCulture);
            else
            {
                j["point"] = ((recScreen.Left + recScreen.Right) / 2) + "," + ((recScreen.Top + recScreen.Bottom) / 2);
                if (recMode == 2) j["crop"] = recCrop.X + "," + recCrop.Y + "," + recCrop.Width + "," + recCrop.Height;
            }
            return j;
        }

        string NewRecordingFile()
        {
            Directory.CreateDirectory(RecordingsFolder);
            string name = Config.RecPrefix + " " + DateTime.Now.ToString("yyyy-MM-dd 'at' HH.mm.ss", CultureInfo.InvariantCulture);
            string file = System.IO.Path.Combine(RecordingsFolder, name + ".mp4");
            for (int i = 2; File.Exists(file); i++) file = System.IO.Path.Combine(RecordingsFolder, name + " (" + i + ").mp4");
            return file;
        }

        /// <summary>The chosen camera, else the first one; null when there is none.</summary>
        string RecCameraLink()
        {
            if (recCams.Count == 0) return null;
            foreach (var c in recCams) if (c.Link == Config.RecCamLink) return c.Link;
            return recCams[0].Link;
        }

        bool RecHasCamera { get { return Config.RecCam && RecCameraLink() != null; } }

        void RecConfigure()
        {
            if (rec == null) return;
            rec.Configure(RecJob(false));
            rec.WriteLayout(RecEffective());
            RecBarSync();
            RecSyncBubble();
        }

        void RecChanged()
        {
            if (rec == null) return;
            switch (rec.State)
            {
                case RecSession.Phase.Ready:
                    if (recAutoStart) { recAutoStart = false; RecStart(); }
                    break;
                case RecSession.Phase.Recording:
                    if (recPill != null) recPill.SetPaused(rec.Paused);
                    break;
                case RecSession.Phase.Done:
                    RecFinished();
                    return;
            }
            RecBarSync();
            ShowRecordState();
            tipKey = null;
            StartAnim();
        }

        void RecTick()
        {
            if (rec == null) return;
            RecStatus st = rec.Status;
            if (recBar != null)
            {
                recBar.Mic.Level(st.MicPeak, Config.RecMic);
                recBar.Sound.Level(st.SysPeak, Config.RecSound);
            }
            if (recPill != null) recPill.Update(rec.Elapsed, st.MicPeak, Config.RecMic, RecStopping);
            if (st.CamState != recCamSeen)
            {
                recCamSeen = st.CamState;
                if (recBubble != null) recBubble.Picture(rec.Preview, st.CamState);
                RecBarSync();
            }
            // the chosen window closed before recording: back to the screen, and say so
            if (!Recording && recMode == 1 && (recWin == IntPtr.Zero || !Native.IsWindow(recWin)))
            {
                RecSetTarget(0, IntPtr.Zero);
                if (recBar != null) recBar.Notice("That window closed · recording the screen instead", null);
            }
            // a recorded window may move: the camera follows it
            RECT a = RecArea();
            if (a.Left != recAreaSeen.Left || a.Top != recAreaSeen.Top || a.Right != recAreaSeen.Right || a.Bottom != recAreaSeen.Bottom)
            {
                recAreaSeen = a;
                RecSyncBubble();
            }
            if (Recording && hot == RecIndex()) tipKey = null;
            if (Recording) { ShowRecordState(); StartAnim(); }
        }

        void RecPreview()
        {
            if (recBubble != null && rec != null) recBubble.Picture(rec.Preview, rec.Status.CamState);
            if (recEditor != null && rec != null) recEditor.Picture(rec.Preview);
        }

        // ================================================================== record, pause, stop

        void RecStart()
        {
            if (rec == null || recArmed || rec.State != RecSession.Phase.Ready) return;
            if (recMode == 1 && (recWin == IntPtr.Zero || !Native.IsWindow(recWin)))
            {
                if (recBar != null) recBar.Notice("That window has closed · choose another one", null);
                else { RecClose(); ShowHint("Screen recording", "That window has closed", 3000, RecIndex()); }
                return;
            }
            // a minimized window has no picture to record
            if (recMode == 1 && Native.IsIconic(recWin)) Native.ShowWindowAsync(recWin, Native.SW_RESTORE);
            Dictionary<string, string> job;
            try { job = RecJob(true); }
            catch (Exception ex) { ShowHint("Couldn't start recording", ex.Message, 5000, RecIndex()); return; }
            recArmed = true;
            if (recBar != null) { var b = recBar; recBar = null; b.Close(); }
            if (recEditor != null) { var e = recEditor; recEditor = null; e.Close(); }
            if (recMode == 1)
            {
                if (Native.IsIconic(recWin)) Native.ShowWindowAsync(recWin, Native.SW_RESTORE);
                WindowCtl.Activate(recWin);
            }
            RecHideDock(Config.RecHideDock);
            int count = Config.RecCountdown;
            if (count > 0)
            {
                rec.Arm(job, false);
                recCount = new RecCountdown(RecArea(), count);
                recCount.Done += delegate { recCount = null; if (rec != null) rec.Go(); };
                recCount.Begin();
            }
            else rec.Arm(job, true);
            RecShowPill();
            ShowRecordState();
            tipKey = null;
            StartAnim();
        }

        void RecPause()
        {
            if (!Recording || rec.State != RecSession.Phase.Recording) return;
            rec.SetPaused(!rec.Paused);
            if (recPill != null) recPill.SetPaused(rec.Paused);
            ShowRecordState();
            tipKey = null;
        }

        void RecStop(bool discard)
        {
            if (rec == null || RecStopping) return;
            if (recCount != null)
            {
                // stopped during the countdown: nothing was recorded yet, back to the bar
                var c = recCount;
                recCount = null;
                c.Stop();
                recReopen = true;
                discard = true;
            }
            rec.Stop(discard);
            if (recBubble != null) recBubble.Hide();
            ShowRecordState();
            tipKey = null;
            if (Recording && !fullscreen) { Reveal(); ShowHint("Screen recording", discard ? "Stopping…" : "Saving the video…", 1500, RecIndex()); }
        }

        /// <summary>Closes the bar without recording; the recorder ends.</summary>
        void RecClose()
        {
            if (rec == null || recArmed) return;
            rec.Stop(false);
            RecCloseWindows();
        }

        void RecFinished()
        {
            string result = rec.Result ?? "cancelled";
            bool discard = rec.Discard, armed = recArmed, reopen = recReopen;
            try { rec.Dispose(); } catch (Exception) { }
            rec = null;
            recArmed = recAutoStart = recReopen = false;
            RecCloseWindows();
            RecHideDock(false);
            RecKeys(false);
            ShowRecordState();
            tipKey = null;
            StartAnim();

            if (result.StartsWith("saved "))
            {
                string[] lines = result.Substring(6).Split('\n');
                string saved = lines[0].Trim();
                string note = lines.Length > 1 ? lines[1].Trim() : null;
                if (discard)
                {
                    try { File.Delete(saved); } catch (Exception ex) { Program.Log(ex); }
                    try { string cam = RecIso.NameFor(saved); if (File.Exists(cam)) File.Delete(cam); } catch (Exception ex) { Program.Log(ex); }
                    ShowHint("Screen recording", "Deleted", 2000, RecIndex());
                    return;
                }
                recLast = saved;
                if (Config.RecAfter == 1) RecReveal(saved);
                else if (Config.RecAfter == 2) Open(saved, null, null, null, null, System.IO.Path.GetFileName(saved));
                if (!fullscreen) Reveal();
                ShowHint("Saved to " + System.IO.Path.GetFileName(RecordingsFolder.TrimEnd('\\')), System.IO.Path.GetFileName(saved) + (note != null ? "\n" + note : " · right-click the item to play it"), 5500, RecIndex());
            }
            else if (result.StartsWith("error "))
            {
                string why = result.Substring(6);
                if (!fullscreen) Reveal();
                ShowHint(armed ? "Recording failed" : "The recorder couldn't start", why, 7000, RecIndex());
                Program.Log("Recording: " + why);
            }
            else if (reopen) OpenRecBar();
        }

        void RecCloseWindows()
        {
            if (recCount != null) { var c = recCount; recCount = null; c.Stop(); }
            if (recEditor != null) { var e = recEditor; recEditor = null; try { e.Close(); } catch (Exception) { } }
            if (recBar != null) { var b = recBar; recBar = null; try { b.Close(); } catch (Exception) { } }
            if (recPill != null) { var p = recPill; recPill = null; try { p.Close(); } catch (Exception) { } }
            if (recBubble != null) { var b = recBubble; recBubble = null; try { b.Close(); } catch (Exception) { } }
            if (recGuides != null) { var g = recGuides; recGuides = null; try { g.Close(); } catch (Exception) { } }
        }

        void RecReveal(string file)
        {
            Open(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + file + "\"", null, null, null, "File Explorer");
        }

        /// <summary>Quitting the dock while recording: the video is saved first (up to a few seconds).</summary>
        void FinishRecordingOnExit()
        {
            if (rec == null) return;
            rec.EndNow(Recording ? 10000 : 2000);
            rec = null;
            recArmed = false;
            RecCloseWindows();
            RecHideDock(false);
        }

        /// <summary>The dock (and its blur and media island) out of the video while recording; you still see it.</summary>
        void RecHideDock(bool on)
        {
            if (on == recDockHidden) return;
            recDockHidden = on;
            RecGlass.Exclude(hwnd, on);
            if (backdrop != null) RecGlass.Exclude(backdrop.Handle, on);
            if (island != null) RecGlass.Exclude(new WindowInteropHelper(island).Handle, on);
        }

        // ================================================================== hotkeys

        bool recSessionKeys, recKeyFree;

        /// <summary>Registers the record key from the settings; false when another app holds it.</summary>
        bool RecRegisterKey()
        {
            if (hwnd == IntPtr.Zero) return false;
            Native.UnregisterHotKey(hwnd, HkRecord);
            recKeyFree = Native.RegisterHotKey(hwnd, HkRecord, Config.RecKeyMods | Native.MOD_NOREPEAT, Config.RecKeyVk);
            return recKeyFree;
        }

        /// <summary>Settings: lets go of the record key while a new one is being typed (so it reaches the window).</summary>
        public void RecPauseKey(bool paused)
        {
            if (hwnd == IntPtr.Zero) return;
            if (paused) { Native.UnregisterHotKey(hwnd, HkRecord); if (recSessionKeys) RecKeys(false, true); }
            else { RecRegisterKey(); if (rec != null && !recSessionKeys) RecKeys(true); }
        }

        /// <summary>Settings: a new record key. Null when it is in place; otherwise why not (the old one stays).</summary>
        public string RecSetShortcut(uint mods, uint vk)
        {
            string why = RecShortcut.Problem(mods, vk);
            if (why != null) return why;
            uint oldMods = Config.RecKeyMods, oldVk = Config.RecKeyVk;
            Config.RecKeyMods = mods; Config.RecKeyVk = vk;
            if (hwnd != IntPtr.Zero && !RecRegisterKey())
            {
                Config.RecKeyMods = oldMods; Config.RecKeyVk = oldVk;
                RecRegisterKey();
                return RecShortcut.Text(mods, vk) + " is already used by another app";
            }
            Config.SaveSettings();
            if (rec != null) { RecKeys(false); RecKeys(true); }
            return null;
        }

        void RecKeys(bool session) { RecKeys(session, false); }

        void RecKeys(bool session, bool keepState)
        {
            if (hwnd == IntPtr.Zero) return;
            if (!keepState) recSessionKeys = session;
            uint mods = Config.RecKeyMods | Native.MOD_NOREPEAT;
            if (session)
            {
                Native.RegisterHotKey(hwnd, HkPause, mods, 0x50);    // P
                Native.RegisterHotKey(hwnd, HkCamera, mods, 0x43);   // C
                for (int i = 0; i < RecPresets.Count; i++) Native.RegisterHotKey(hwnd, HkPreset + i, mods, (uint)(0x31 + i));
            }
            else
            {
                Native.UnregisterHotKey(hwnd, HkPause);
                Native.UnregisterHotKey(hwnd, HkCamera);
                for (int i = 0; i < RecPresets.Count; i++) Native.UnregisterHotKey(hwnd, HkPreset + i);
            }
        }

        /// <summary>The record key opens the bar, records, and stops; the others work while the bar or a recording is up.</summary>
        void RecHotkey(int id)
        {
            if (id == HkRecord)
            {
                if (Recording) RecStop(false);
                else if (rec != null && rec.State == RecSession.Phase.Ready) RecStart();
                else if (rec == null) OpenRecBar();
                return;
            }
            if (rec == null) return;
            if (id == HkPause) RecPause();
            else if (id == HkCamera) RecToggleCamera();
            else if (id >= HkPreset && id < HkPreset + RecPresets.Count) RecApplyPreset(id - HkPreset);
        }

        void RecToggleCamera()
        {
            Config.RecCam = !Config.RecCam;
            Config.SaveSettings();
            RecConfigure();
        }

        // ================================================================== the layout

        static uint AccentArgb { get { Color c = Glyphs.Accent; return 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B; } }

        void RecLoadLayout()
        {
            float a = RecAspect();
            RecLayout l;
            if (!RecLayoutText.TryRead(Config.RecLayout, out l))
                l = RecPresets.Make(RecPresets.Bubble, a, true, RecBorder.Subtle, true, AccentArgb, RecPresets.DefaultBackground);
            recLayout = RecLayoutText.Adapt(l, a);
        }

        /// <summary>The layout the video gets: without a camera the screen fills the video and the camera fades
        /// out where it was (so turning it back on brings it back in the same place).</summary>
        RecLayout RecEffective()
        {
            if (RecHasCamera) return recLayout;
            RecLayout l = RecPresets.Make(RecPresets.Screen, recLayout.Aspect, true, RecBorder.Subtle, true, AccentArgb, recLayout.Background);
            l.Camera = recLayout.Camera;
            l.Camera.Opacity = 0;
            l.Preset = recLayout.Preset;
            return l;
        }

        /// <summary>A layout change from anywhere (bubble, menu, hotkey). Saved when the change is finished.</summary>
        void RecSetLayout(RecLayout l, bool dragging)
        {
            recLayout = l;
            if (rec != null) rec.WriteLayout(RecEffective());
            if (recEditor != null) recEditor.Refresh();
            if (!dragging)
            {
                RecLayout keep = l;
                keep.Fast = 0;
                Config.RecLayout = RecLayoutText.Write(keep);
                Config.SaveSettings();
                RecBarSync();
                RecSyncBubble();
            }
        }

        void RecApplyPreset(int preset)
        {
            RecLayer c = recLayout.Camera;
            RecLayout l = RecPresets.Make(preset, RecAspect(), c.Mirror != 0, RecBorder.Of(c), c.Shadow > 0.01f, AccentArgb, recLayout.Background);
            if (preset != RecPresets.Screen && !Config.RecCam && RecCameraLink() != null)
            {
                Config.RecCam = true;   // a layout with a camera turns the camera on
                Config.SaveSettings();
                recLayout = l;
                RecConfigure();
            }
            RecSetLayout(l, false);
        }

        float RecAspect()
        {
            RECT a = RecArea();
            int w = a.Right - a.Left, h = a.Bottom - a.Top;
            return w > 0 && h > 0 ? (float)w / h : 16f / 9f;
        }

        // ================================================================== what is recorded, and where it is

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmRect(IntPtr h, int attr, out RECT r, int size);

        /// <summary>The recorded area on screen, in physical pixels.</summary>
        RECT RecArea()
        {
            RECT r = recScreen;
            if (recMode == 1 && recWin != IntPtr.Zero)
            {
                RECT w;
                if (DwmRect(recWin, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out w, Marshal.SizeOf(typeof(RECT))) == 0 && w.Right > w.Left) return w;
                if (Native.GetWindowRect(recWin, out w)) return w;
            }
            else if (recMode == 2)
            {
                r.Left = recScreen.Left + recCrop.X; r.Top = recScreen.Top + recCrop.Y;
                r.Right = r.Left + recCrop.Width; r.Bottom = r.Top + recCrop.Height;
            }
            return r;
        }

        static RECT MonitorOf(IntPtr window)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            Native.GetMonitorInfo(Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST), ref mi);
            return mi.rcMonitor;
        }

        static RECT WorkAreaOf(RECT screen)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            var p = new POINT { X = (screen.Left + screen.Right) / 2, Y = (screen.Top + screen.Bottom) / 2 };
            if (!Native.GetMonitorInfo(Native.MonitorFromPoint(p, Native.MONITOR_DEFAULTTONEAREST), ref mi)) return screen;
            return mi.rcWork;
        }

        /// <summary>The bar's spot: centred low on the recorded screen, clear of the dock when it sits at the bottom.</summary>
        Rect BarAnchor()
        {
            RECT w = WorkAreaOf(recScreen);
            double lift = (side == Side.Bottom && recScreen.Left == mon.Left && recScreen.Top == mon.Top ? 104 : 28) * dpi;
            return new Rect((w.Left + w.Right) / 2.0, Math.Min(w.Bottom, mon.Bottom) - lift, 0, 0);
        }

        Rect PillAnchor()
        {
            RECT w = WorkAreaOf(recScreen);
            double drop = (side == Side.Top && recScreen.Left == mon.Left && recScreen.Top == mon.Top ? 96 : 6) * dpi;
            return new Rect((w.Left + w.Right) / 2.0, w.Top + drop, 0, 0);
        }

        void RecSetTarget(int mode, IntPtr window)
        {
            recMode = mode;
            recWin = window;
            if (mode == 1 && window != IntPtr.Zero)
            {
                recScreen = MonitorOf(window);
                if (Native.IsIconic(window)) Native.ShowWindowAsync(window, Native.SW_RESTORE);
                WindowCtl.Activate(window);
            }
            else if (mode == 0 && !RecMonitors().Contains(recScreen)) recScreen = mon;
            RecTargetChanged();
            if (recBar != null) { recBar.Notice(null, null); recBar.Place(); recBar.Activate(); }
        }

        /// <summary>A new target has a new shape: the layout is refitted (a circle stays round), the recorder told.</summary>
        void RecTargetChanged()
        {
            recLayout = RecLayoutText.Adapt(recLayout, RecAspect());
            recAreaSeen = new RECT();
            RecConfigure();
        }

        // ================================================================== the camera on screen

        void RecSyncBubble()
        {
            RecLayout eff = RecEffective();
            bool want = rec != null && !RecStopping && RecHasCamera && RecGeometry.OverlayFits(eff);
            RECT a = RecArea();
            if (a.Right - a.Left < 64 || a.Bottom - a.Top < 64) want = false;
            if (!want)
            {
                if (recBubble != null && recBubble.IsVisible) recBubble.Hide();
                return;
            }
            if (recGuides == null) recGuides = new RecGuides();
            if (recBubble == null)
            {
                recBubble = new RecBubble(recGuides);
                recBubble.Area = RecArea;
                recBubble.Get = delegate { return recLayout; };
                recBubble.Set = RecSetLayout;
                recBubble.Show();
                recBubble.Picture(rec.Preview, rec.Status.CamState);
            }
            else if (!recBubble.IsVisible) recBubble.Show();
            recBubble.Refresh();
            if (recBar != null) Native.SetWindowPos(recBar.Hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        // ================================================================== the bar's look and menus

        void RecBarSync()
        {
            if (recBar == null || rec == null) return;
            recBar.Screen.Selected = recMode == 0;
            recBar.Screen.Menu = RecMonitors().Count > 1;
            recBar.Window.Selected = recMode == 1;
            recBar.Area.Selected = recMode == 2;
            bool cam = RecHasCamera;
            recBar.Camera.Text = recCams.Count == 0 ? "No camera" : cam ? "Camera" : "Camera off";
            recBar.Camera.SetIcon(delegate(Brush b) { return RecIcons.Camera(b, !cam); });
            recBar.Camera.Selected = cam;
            recBar.Mic.Text = Config.RecMic ? "Microphone" : "Mic off";
            recBar.Mic.SetIcon(delegate(Brush b) { return RecIcons.Mic(b, !Config.RecMic); });
            recBar.Mic.Selected = Config.RecMic;
            recBar.Sound.Text = Config.RecSound ? "Sound" : "Sound off";
            recBar.Sound.SetIcon(delegate(Brush b) { return RecIcons.Speaker(b, !Config.RecSound); });
            recBar.Sound.Selected = Config.RecSound;
            recBar.Layout.Text = recLayout.Preset >= 0 && recLayout.Preset < RecPresets.Count ? RecPresets.Names[recLayout.Preset] : "Custom";
            recBar.Layout.IsEnabled = cam;
            bool ready = rec.State == RecSession.Phase.Ready;
            recBar.SetReady(ready, ready ? "Record" : "Starting…");
            // the camera's trouble, said plainly
            int cs = rec.Status.CamState;
            string why = cam && cs != RecCamState.Live && cs != RecCamState.Starting && cs != RecCamState.Off ? RecCamState.Describe(cs) : null;
            if (why != null) recBar.Notice(why, cs == RecCamState.Denied ? "Privacy settings" : null);
            else if (recMode != 1 || (recWin != IntPtr.Zero && Native.IsWindow(recWin))) recBar.Notice(null, null);
        }

        /// <summary>A menu for the bar or the pill. While recording it is kept out of the video as well.</summary>
        ContextMenu RecMenu(FrameworkElement anchor)
        {
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Top, VerticalOffset = -6 };
            m.Opened += delegate
            {
                var src = PresentationSource.FromVisual(m) as HwndSource;
                if (src != null) RecGlass.Exclude(src.Handle, true);
            };
            return m;
        }

        MenuItem RecItem(ContextMenu m, ItemsControl parent, string header, string gesture, bool check, Action act)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsChecked = check };
            if (act == null) mi.IsEnabled = false;
            else mi.Click += delegate
            {
                m.IsOpen = false;
                try { act(); }
                catch (Exception ex) { Program.Log(ex); }
            };
            parent.Items.Add(mi);
            return mi;
        }

        static void Open(ContextMenu m) { if (m.Items.Count > 0) m.IsOpen = true; }

        /// <summary>The displays, left to right (physical pixels).</summary>
        internal static Func<List<RECT>> RecMonitorsOverride;   // tests
        static List<RECT> RecMonitors()
        {
            if (RecMonitorsOverride != null) return RecMonitorsOverride();
            var list = new List<RECT>();
            RecNative.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr m, IntPtr dc, ref RECT r, IntPtr d) { list.Add(r); return true; }, IntPtr.Zero);
            list.Sort(delegate(RECT a, RECT b) { return a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Top.CompareTo(b.Top); });
            return list;
        }

        void ScreenMenu(FrameworkElement anchor)
        {
            var m = RecMenu(anchor);
            List<RECT> mons = RecMonitors();
            for (int i = 0; i < mons.Count; i++)
            {
                RECT r = mons[i];
                string note = (r.Right - r.Left) + " × " + (r.Bottom - r.Top) + (r.Left == 0 && r.Top == 0 ? " · main" : "") + (r.Equals(mon) ? " · dock" : "");
                RecItem(m, m, "Display " + (i + 1), note, recMode == 0 && r.Equals(recScreen), delegate
                {
                    recScreen = r;
                    RecSetTarget(0, IntPtr.Zero);
                });
            }
            Open(m);
        }

        void WindowMenu(FrameworkElement anchor)
        {
            var m = RecMenu(anchor);
            List<Tuple<IntPtr, string, ImageSource>> wins = RecWindowsList();
            if (wins.Count > 0)
            {
                RecItem(m, m, "Choose on screen…", null, false, delegate { PickWindow(wins); })
                    .ToolTip = "Point at a window and click it";
                m.Items.Add(new Separator());
            }
            foreach (var w in wins)
            {
                IntPtr h = w.Item1;
                var mi = RecItem(m, m, Shorten(w.Item2, 60), Native.IsIconic(h) ? "minimized" : null, recMode == 1 && recWin == h, delegate { RecSetTarget(1, h); });
                if (w.Item3 != null) mi.Icon = new Image { Source = w.Item3, Width = 16, Height = 16 };
            }
            if (m.Items.Count == 0) RecItem(m, m, "No windows to record", null, false, null);
            Open(m);
        }

        void PickWindow(List<Tuple<IntPtr, string, ImageSource>> wins)
        {
            var pickable = new Dictionary<IntPtr, Tuple<string, ImageSource>>();
            foreach (var w in wins) pickable[w.Item1] = Tuple.Create(w.Item2, w.Item3);
            var picker = new WindowPicker(pickable, recScreen);
            picker.Done += delegate(IntPtr h)
            {
                if (rec == null || Recording) return;
                if (h != IntPtr.Zero) RecSetTarget(1, h);
                else if (recBar != null) recBar.Activate();
            };
            picker.Show();
        }

        void CameraMenu(FrameworkElement anchor)
        {
            var m = RecMenu(anchor);
            RecItem(m, m, "No camera", RecShortcut.With("C"), !Config.RecCam, delegate { if (Config.RecCam) RecToggleCamera(); });
            string current = RecCameraLink();
            foreach (var c in recCams)
            {
                string link = c.Link;
                RecItem(m, m, c.Name, null, Config.RecCam && link == current, delegate
                {
                    Config.RecCamLink = link;
                    Config.RecCam = true;
                    Config.SaveSettings();
                    RecConfigure();
                });
            }
            if (recCams.Count == 0) RecItem(m, m, "No camera is connected", null, false, null);
            if (RecHasCamera)
            {
                m.Items.Add(new Separator());
                RecLayer cam = recLayout.Camera;
                RecItem(m, m, "Mirror", null, cam.Mirror != 0, delegate { RecLayout l = recLayout; l.Camera.Mirror = l.Camera.Mirror != 0 ? 0 : 1; RecSetLayout(l, false); });
                var shape = new MenuItem { Header = "Shape" };
                foreach (int s in new[] { RecShape.Circle, RecShape.Rounded, RecShape.Rect })
                {
                    int sh = s;
                    RecItem(m, shape, RecShape.Name(s), null, cam.Shape == s, delegate
                    {
                        RecLayout l = recLayout;
                        RECT a = RecArea();
                        RecLayerStyle.SetShape(ref l.Camera, sh, Math.Max(1, a.Right - a.Left), Math.Max(1, a.Bottom - a.Top));
                        l.Preset = RecPresets.Custom;
                        RecSetLayout(l, false);
                    });
                }
                m.Items.Add(shape);
                var size = new MenuItem { Header = "Size" };
                string[] names = { "Small", "Medium", "Large" };
                float[] heights = { 0.2f, 0.28f, 0.38f };
                for (int i = 0; i < 3; i++)
                {
                    float hh = heights[i];
                    RecItem(m, size, names[i], null, Math.Abs(cam.H - hh) < 0.02f, delegate { RecResizeCamera(hh); });
                }
                m.Items.Add(size);
                var border = new MenuItem { Header = "Border" };
                string[] bn = { "None", "Subtle", "Accent colour" };
                for (int i = 0; i < 3; i++)
                {
                    int style = i;
                    RecItem(m, border, bn[i], null, RecBorder.Of(cam) == i, delegate
                    {
                        RecLayout l = recLayout;
                        l.Camera.Border = RecBorder.Width(style);
                        l.Camera.BorderColor = RecBorder.Color(style, AccentArgb);
                        RecSetLayout(l, false);
                    });
                }
                m.Items.Add(border);
                RecItem(m, m, "Shadow", null, cam.Shadow > 0.01f, delegate { RecLayout l = recLayout; l.Camera.Shadow = l.Camera.Shadow > 0.01f ? 0 : 1; RecSetLayout(l, false); });
                RecItem(m, m, "Reset framing", null, cam.Zoom > 1.01f || Math.Abs(cam.PanX - 0.5f) > 0.01f || Math.Abs(cam.PanY - 0.5f) > 0.01f, delegate
                {
                    RecLayout l = recLayout;
                    l.Camera.Zoom = 1; l.Camera.PanX = 0.5f; l.Camera.PanY = 0.5f;
                    RecSetLayout(l, false);
                });
            }
            m.Items.Add(new Separator());
            RecItem(m, m, "Camera settings…", null, false, delegate { OpenSettings("record"); });
            Open(m);
        }

        /// <summary>A new camera height (as a part of the video's height), keeping the corner it is nearest to.</summary>
        void RecResizeCamera(float h)
        {
            RecLayout l = recLayout;
            RecLayer c = l.Camera;
            float a = Math.Max(0.2f, l.Aspect);
            float pxW = c.W * a, pxH = c.H;                 // in video heights
            float k = pxH > 0 ? pxW / pxH : 1;
            float nh = h, nw = h * k / a;
            bool right = c.X + c.W / 2 > 0.5f, bottom = c.Y + c.H / 2 > 0.5f;
            float nx = right ? c.X + c.W - nw : c.X, ny = bottom ? c.Y + c.H - nh : c.Y;
            c.X = Math.Max(0, Math.Min(1 - nw, nx)); c.Y = Math.Max(0, Math.Min(1 - nh, ny));
            c.W = nw; c.H = nh;
            l.Camera = c;
            l.Preset = RecPresets.Custom;
            RecSetLayout(l, false);
        }

        void MicMenu(FrameworkElement anchor)
        {
            var m = RecMenu(anchor);
            RecItem(m, m, "No microphone", null, !Config.RecMic, delegate { Config.RecMic = false; Config.SaveSettings(); RecConfigure(); });
            bool known = false;
            foreach (var d in recMics) if (d.Link == Config.RecMicId) known = true;
            for (int i = 0; i < recMics.Count; i++)
            {
                var d = recMics[i];
                string id = d.Link;
                bool chosen = Config.RecMic && (known ? id == Config.RecMicId : i == 0);
                RecItem(m, m, d.Name + (i == 0 ? " (default)" : ""), null, chosen, delegate
                {
                    Config.RecMicId = i0(id);
                    Config.RecMic = true;
                    Config.SaveSettings();
                    RecConfigure();
                });
            }
            if (recMics.Count == 0) RecItem(m, m, "No microphone is connected", null, false, null);
            Open(m);
        }

        string i0(string id) { return recMics.Count > 0 && recMics[0].Link == id ? "" : id; }   // the default stays "default"

        void LayoutMenu(FrameworkElement anchor, bool recording)
        {
            var m = RecMenu(anchor);
            RecItem(m, m, "Edit layout…", null, false, RecHasCamera ? (Action)OpenRecEditor : null);
            m.Items.Add(new Separator());
            for (int i = 0; i < RecPresets.Count; i++)
            {
                int p = i;
                var mi = RecItem(m, m, RecPresets.Names[i], RecShortcut.With((i + 1).ToString()), recLayout.Preset == i, delegate { RecApplyPreset(p); });
                mi.ToolTip = RecPresets.Hints[i];
            }
            m.Items.Add(new Separator());
            for (int i = 0; i < Config.RecCustom.Length; i++)
            {
                int slot = i;
                RecLayout saved;
                bool has = RecLayoutText.TryRead(Config.RecCustom[i], out saved);
                RecItem(m, m, "Custom " + (i + 1), null, false, !has ? null : (Action)delegate
                {
                    RecLayout l;
                    if (!RecLayoutText.TryRead(Config.RecCustom[slot], out l)) return;
                    l = RecLayoutText.Adapt(l, RecAspect());
                    l.Preset = RecPresets.Custom;
                    if (!Config.RecCam && RecCameraLink() != null) { Config.RecCam = true; Config.SaveSettings(); recLayout = l; RecConfigure(); }
                    RecSetLayout(l, false);
                });
            }
            if (!recording)
            {
                var save = new MenuItem { Header = "Save this layout as" };
                for (int i = 0; i < Config.RecCustom.Length; i++)
                {
                    int slot = i;
                    RecItem(m, save, "Custom " + (i + 1), string.IsNullOrEmpty(Config.RecCustom[i]) ? "empty" : "replace", false, delegate
                    {
                        RecLayout keep = recLayout;
                        keep.Fast = 0;
                        Config.RecCustom[slot] = RecLayoutText.Write(keep);
                        Config.SaveSettings();
                    });
                }
                m.Items.Add(save);
                var bg = new MenuItem { Header = "Background" };
                string[] names = { "Midnight", "Black", "Graphite", "Accent", "White" };
                uint[] colors = { RecPresets.DefaultBackground, 0xFF000000, 0xFF2A2D34, 0xFF000000 | (AccentArgb & 0xFFFFFF), 0xFFF4F5F7 };
                for (int i = 0; i < names.Length; i++)
                {
                    uint c = colors[i];
                    RecItem(m, bg, names[i], null, recLayout.Background == c, delegate { RecLayout l = recLayout; l.Background = c; RecSetLayout(l, false); });
                }
                bg.ToolTip = "Shows around the screen in Split, and wherever nothing covers the video";
                m.Items.Add(bg);
            }
            Open(m);
        }

        void MoreMenu(FrameworkElement anchor)
        {
            var m = RecMenu(anchor);
            RecItem(m, m, "Show the pointer", null, Config.RecPointer, delegate { Config.RecPointer = !Config.RecPointer; Config.SaveSettings(); RecConfigure(); });
            RecItem(m, m, "Highlight clicks", null, Config.RecClicks, delegate { Config.RecClicks = !Config.RecClicks; Config.SaveSettings(); RecConfigure(); });
            var rate = new MenuItem { Header = "Frame rate" };
            foreach (int fps in new[] { 30, 60 })
            {
                int f = fps;
                RecItem(m, rate, fps + " fps" + (fps == 30 ? " · smaller files" : " · smoother"), null, Config.RecFps == fps, delegate { Config.RecFps = f; Config.SaveSettings(); RecConfigure(); });
            }
            m.Items.Add(rate);
            var count = new MenuItem { Header = "Countdown" };
            foreach (int s in new[] { 0, 3, 5, 10 })
            {
                int sec = s;
                RecItem(m, count, s == 0 ? "None" : s + " seconds", null, Config.RecCountdown == s, delegate { Config.RecCountdown = sec; Config.SaveSettings(); });
            }
            m.Items.Add(count);
            RecItem(m, m, "Keep the dock out of the video", null, Config.RecHideDock, delegate { Config.RecHideDock = !Config.RecHideDock; Config.SaveSettings(); });
            RecItem(m, m, "Save the camera as its own file too", null, Config.RecCamIso, delegate { Config.RecCamIso = !Config.RecCamIso; Config.SaveSettings(); RecConfigure(); })
                .ToolTip = "The whole camera picture, next to the recording, for editing";
            RecItem(m, m, "Separate sound tracks", null, Config.RecTracks, delegate { Config.RecTracks = !Config.RecTracks; Config.SaveSettings(); RecConfigure(); })
                .ToolTip = "Also puts the computer's sound and the microphone on tracks of their own, for editing";
            m.Items.Add(new Separator());
            RecItem(m, m, "Open Screen Recordings folder", null, false, delegate
            {
                try { Directory.CreateDirectory(RecordingsFolder); } catch (Exception) { }
                ShellOpen(RecordingsFolder, null);
            });
            RecItem(m, m, "Recording settings…", null, false, delegate { OpenSettings("record"); });
            Open(m);
        }

        /// <summary>The layout editor: both layers in a small copy of the video, live.</summary>
        void OpenRecEditor()
        {
            if (rec == null) return;
            if (recEditor != null) { recEditor.Activate(); return; }
            var ed = new RecEditor(RecAspect());
            ed.Get = delegate { return recLayout; };
            ed.Set = RecSetLayout;
            ed.Preset = RecApplyPreset;
            ed.SaveCustom = delegate
            {
                int slot = Array.FindIndex(Config.RecCustom, string.IsNullOrEmpty);
                if (slot < 0) slot = Config.RecCustom.Length - 1;
                RecLayout keep = recLayout;
                keep.Fast = 0;
                Config.RecCustom[slot] = RecLayoutText.Write(keep);
                Config.SaveSettings();
                ShowHint("Layout saved", "As Custom " + (slot + 1) + " · find it in the Layout menu", 2500, RecIndex());
            };
            ed.Closed += delegate { if (ReferenceEquals(recEditor, ed)) recEditor = null; };
            ed.Loaded += delegate { ed.PlaceOn(recScreen); };
            ed.SizeChanged += delegate { ed.PlaceOn(recScreen); };
            recEditor = ed;
            // the screen as it is now (the recorder's own windows don't show in it)
            ed.Screenshot(RecShot.Take(RecArea(), 1600));
            if (rec.Preview != null) ed.Picture(rec.Preview);
            ed.Refresh();
            ed.Show();
            ed.Activate();
        }

        // ================================================================== while recording

        void RecShowPill()
        {
            if (recPill != null) return;
            recPill = new RecPill();
            recPill.Anchor = PillAnchor;
            recPill.Bounds = delegate { return WorkAreaOf(recScreen); };
            recPill.Offset = recPillOffset;
            recPill.Moved = delegate(Vector v) { recPillOffset = v; };
            recPill.PauseClicked = RecPause;
            recPill.StopClicked = delegate { RecStop(false); };
            recPill.LayoutClicked = delegate { if (recPill != null && RecHasCamera) LayoutMenu(recPill, true); };
            recPill.Show();
        }

        /// <summary>The settings page changed something: an open bar or a running recorder picks it up.</summary>
        internal void RecSettingsChanged()
        {
            if (rec == null) return;
            if (!Recording) RecConfigure();
            else RecBarSync();
        }

        // ================================================================== choosing a part of the screen

        void PickRegion()
        {
            try
            {
                RECT screen = recBar != null ? recScreen : mon;
                if (recBar != null) recBar.Hide();
                if (recBubble != null) recBubble.Hide();
                var picker = new RegionPicker(screen, dpi);
                picker.Done += delegate(Int32Rect? r)
                {
                    if (recBar != null) { recBar.Show(); recBar.Activate(); }
                    if (rec == null) return;
                    if (r.HasValue)
                    {
                        recScreen = screen;
                        recCrop = r.Value;
                        RecSetTarget(2, IntPtr.Zero);
                    }
                    else RecSyncBubble();
                };
                picker.Show();
                picker.Activate();
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    /// <summary>A dimmed layer over one screen: drag out the part to record (the rest stays dim, the size shows
    /// beside it). Release to start; Esc or a right-click cancels.</summary>
    internal sealed class RegionPicker : Window
    {
        readonly double dpi;
        readonly Canvas canvas = new Canvas();
        readonly System.Windows.Shapes.Path shade;
        readonly Rectangle frame;
        readonly Border label;
        readonly TextBlock labelText, hint;
        Point from;
        bool dragging, finished;

        public event Action<Int32Rect?> Done;

        public RegionPicker(RECT screen, double dpi)
        {
            this.dpi = dpi;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));   // catches the mouse everywhere
            Left = screen.Left / dpi; Top = screen.Top / dpi;
            Width = (screen.Right - screen.Left) / dpi; Height = (screen.Bottom - screen.Top) / dpi;
            Cursor = Cursors.Cross;
            Title = "Choose the part to record";

            shade = new System.Windows.Shapes.Path { Fill = new SolidColorBrush(Color.FromArgb(0x88, 0, 0, 0)), IsHitTestVisible = false };
            frame = new Rectangle { Stroke = Glyphs.Solid(Glyphs.Accent), StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 5, 3 }, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            labelText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold };
            label = new Border { Child = labelText, Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x14, 0x1A, 0x2E)), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            hint = new TextBlock
            {
                Text = "Drag to choose the part of the screen to record  ·  Esc to cancel", Foreground = Brushes.White, FontSize = 15,
                Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x14, 0x1A, 0x2E)), Padding = new Thickness(16, 9, 16, 9), IsHitTestVisible = false
            };
            canvas.Children.Add(shade);
            canvas.Children.Add(frame);
            canvas.Children.Add(label);
            canvas.Children.Add(hint);
            Content = canvas;
            Loaded += delegate
            {
                Shade(Rect.Empty);
                hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(hint, (Width - hint.DesiredSize.Width) / 2);
                Canvas.SetTop(hint, Height * 0.42);
            };
            MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                from = e.GetPosition(canvas);
                dragging = true;
                hint.Visibility = Visibility.Collapsed;
                CaptureMouse();
                Update(from);
            };
            MouseMove += delegate(object s, MouseEventArgs e) { if (dragging) Update(e.GetPosition(canvas)); };
            MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (!dragging) return;
                dragging = false;
                ReleaseMouseCapture();
                Rect r = Sel(e.GetPosition(canvas));
                if (r.Width * dpi < 64 || r.Height * dpi < 64) { Update(from); hint.Visibility = Visibility.Visible; frame.Visibility = label.Visibility = Visibility.Collapsed; Shade(Rect.Empty); return; }
                Finish(r);
            };
            MouseRightButtonUp += delegate { Finish(null); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Finish(null); };
            Deactivated += delegate { if (!dragging) Finish(null); };
        }

        Rect Sel(Point to)
        {
            double x = Math.Max(0, Math.Min(from.X, to.X)), y = Math.Max(0, Math.Min(from.Y, to.Y));
            double r = Math.Min(Width, Math.Max(from.X, to.X)), b = Math.Min(Height, Math.Max(from.Y, to.Y));
            return new Rect(x, y, Math.Max(0, r - x), Math.Max(0, b - y));
        }

        void Update(Point to)
        {
            Rect r = Sel(to);
            Shade(r);
            frame.Visibility = label.Visibility = Visibility.Visible;
            Canvas.SetLeft(frame, r.X); Canvas.SetTop(frame, r.Y);
            frame.Width = r.Width; frame.Height = r.Height;
            labelText.Text = Even(r.Width * dpi) + " × " + Even(r.Height * dpi);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double ly = r.Bottom + 8 + label.DesiredSize.Height > Height ? r.Y - label.DesiredSize.Height - 8 : r.Bottom + 8;
            Canvas.SetLeft(label, Math.Min(Width - label.DesiredSize.Width - 4, r.X));
            Canvas.SetTop(label, Math.Max(4, ly));
        }

        static int Even(double v) { return ((int)Math.Round(v)) & ~1; }

        void Shade(Rect hole)
        {
            Geometry all = new RectangleGeometry(new Rect(0, 0, Width, Height));
            shade.Data = hole.IsEmpty || hole.Width <= 0 ? all : new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(hole));
        }

        void Finish(Rect? r)
        {
            if (finished) return;
            finished = true;
            Int32Rect? px = null;
            if (r.HasValue)
            {
                Rect v = r.Value;
                int x = (int)Math.Round(v.X * dpi), y = (int)Math.Round(v.Y * dpi);
                px = new Int32Rect(x, y, Even(v.Width * dpi), Even(v.Height * dpi));
            }
            Close();
            if (Done != null) Done(px);
        }
    }
}
