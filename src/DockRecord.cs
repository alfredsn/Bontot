using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>Screen recording from the dock, like macOS's Shift-Cmd-5: the whole screen, one window or a part
    /// of the screen, with the computer's sound and, if wanted, the microphone. The work happens in a separate
    /// recorder process (Bontot.exe --record, see RecEngine); the dock tells it to pause, resume or stop through
    /// named events and reads the outcome from a small report file. While recording, the item shows the time
    /// and a click stops and saves; the video goes to Videos\Screen Recordings.</summary>
    internal partial class DockWindow
    {
        Tile recTile;
        TextBlock recTime;
        Process recProc;
        string recOut, recReport, recLast;
        EventWaitHandle recStop, recPause, recResume;
        DateTime recStarted, recPausedAt;
        TimeSpan recPausedFor;
        bool recPaused, recStopping, recDiscard;
        DispatcherTimer recTimer;

        bool Recording { get { return recProc != null; } }

        static string RecordingsFolder
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Screen Recordings"); }
        }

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
            ShowRecordState();
            recTile = t;
            return t;
        }

        void ShowRecordState()
        {
            if (recTime == null) return;
            var t = recTime.Tag as Tile;
            var pill = recTime.Parent as Border;
            if (pill != null) pill.Visibility = Recording ? Visibility.Visible : Visibility.Collapsed;
            recTime.Text = recStopping ? "…" : Elapsed();
            if (t != null && t.Full != Recording)
            {
                t.Full = Recording;   // the glyph's second look: a stop square
                t.Icon.Source = Glyphs.For("record", Recording);
            }
        }

        string Elapsed()
        {
            if (!Recording) return "";
            TimeSpan d = (recPaused ? recPausedAt : DateTime.UtcNow) - recStarted - recPausedFor;
            if (d < TimeSpan.Zero) d = TimeSpan.Zero;
            string s = d.TotalHours >= 1 ? ((int)d.TotalHours) + ":" + d.Minutes.ToString("00") + ":" + d.Seconds.ToString("00") : ((int)d.TotalMinutes) + ":" + d.Seconds.ToString("00");
            return recPaused ? "❚❚ " + s : s;
        }

        string RecordTip()
        {
            if (!Recording) return "Record the screen, a window or a part of it · click to choose";
            if (recStopping) return "Saving the video…";
            return (recPaused ? "Paused at " : "Recording · ") + Elapsed().Replace("❚❚ ", "") + " · click to stop and save";
        }

        void RecordClick(Tile t)
        {
            if (Recording) { StopRecording(false); return; }
            ShowMenu(t);
        }

        void RecordMenu(ContextMenu m, Tile t)
        {
            if (Recording)
            {
                Item(m, "Stop and save", "Click", recStopping ? null : (Action)delegate { StopRecording(false); });
                Item(m, recPaused ? "Resume" : "Pause", null, recStopping ? null : (Action)PauseRecording);
                Item(m, "Stop and delete", null, recStopping ? null : (Action)delegate { StopRecording(true); });
                return;
            }
            Item(m, "Record entire screen", null, delegate { StartRecordingSoon(IntPtr.Zero, null); });
            var wins = new MenuItem { Header = "Record a window" };
            var seen = new HashSet<IntPtr>();
            foreach (var x in tiles)
                foreach (var w in x.Windows)
                {
                    if (!seen.Add(w.Hwnd) || !Native.IsWindowVisible(w.Hwnd)) continue;
                    IntPtr h = w.Hwnd;
                    var mi = Item(m, wins, Shorten(x.Name + " — " + w.Title, 60), Native.IsIconic(h) ? "minimized" : null, delegate { StartRecordingSoon(h, null); });
                    if (x.Icon != null && x.Icon.Source != null) mi.Icon = new Image { Source = x.Icon.Source, Width = 16, Height = 16 };
                }
            if (wins.Items.Count == 0) wins.IsEnabled = false;
            m.Items.Add(wins);
            Item(m, "Record part of the screen…", null, PickRegion);
            m.Items.Add(new Separator());
            var sound = Item(m, "Record computer sound", null, delegate { Config.RecSound = !Config.RecSound; Config.SaveSettings(); });
            sound.IsChecked = Config.RecSound;
            var mic = Item(m, "Record microphone", null, delegate { Config.RecMic = !Config.RecMic; Config.SaveSettings(); });
            mic.IsChecked = Config.RecMic;
            var ptr = Item(m, "Show the pointer", null, delegate { Config.RecPointer = !Config.RecPointer; Config.SaveSettings(); });
            ptr.IsChecked = Config.RecPointer;
            var rate = new MenuItem { Header = "Frame rate" };
            foreach (int fps in new[] { 30, 60 })
            {
                int f = fps;
                var mi = Item(m, rate, fps + " fps" + (fps == 30 ? " (smaller files)" : " (smoother)"), null, delegate { Config.RecFps = f; Config.SaveSettings(); });
                mi.IsChecked = Config.RecFps == fps;
            }
            m.Items.Add(rate);
            m.Items.Add(new Separator());
            if (recLast != null && File.Exists(recLast))
            {
                string last = recLast;
                Item(m, "Play last recording", null, delegate { Open(last, null, null, null, null, System.IO.Path.GetFileName(last)); });
                Item(m, "Show last recording in folder", null, delegate
                {
                    Open(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + last + "\"", null, null, null, "File Explorer");
                });
            }
            Item(m, "Open Screen Recordings folder", null, delegate
            {
                try { Directory.CreateDirectory(RecordingsFolder); } catch (Exception) { }
                ShellOpen(RecordingsFolder, null);
            });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowRecord = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        /// <summary>After the menu has faded, so it is not in the first frame.</summary>
        void StartRecordingSoon(IntPtr window, Int32Rect? crop)
        {
            var t = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
            t.Tick += delegate { t.Stop(); StartRecording(window, crop); };
            t.Start();
        }

        void StartRecording(IntPtr window, Int32Rect? crop)
        {
            if (Recording) return;
            try
            {
                if (window != IntPtr.Zero && !Native.IsWindow(window)) { ShowHint("Screen recording", "That window has closed", 3000, RecIndex()); return; }
                if (window != IntPtr.Zero && Native.IsIconic(window)) WindowCtl.Activate(window);   // a minimised window has nothing to record
                Directory.CreateDirectory(RecordingsFolder);
                string name = "Screen Recording " + DateTime.Now.ToString("yyyy-MM-dd 'at' HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture);
                recOut = System.IO.Path.Combine(RecordingsFolder, name + ".mp4");
                for (int i = 2; File.Exists(recOut); i++) recOut = System.IO.Path.Combine(RecordingsFolder, name + " (" + i + ").mp4");
                recReport = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bontot-rec-" + Guid.NewGuid().ToString("N") + ".txt");
                string ctl = "Local\\Bontot.Rec." + Guid.NewGuid().ToString("N");
                recStop = new EventWaitHandle(false, EventResetMode.AutoReset, ctl + ".stop");
                recPause = new EventWaitHandle(false, EventResetMode.AutoReset, ctl + ".pause");
                recResume = new EventWaitHandle(false, EventResetMode.AutoReset, ctl + ".resume");

                var args = new List<string> { "--record", "out=" + recOut, "control=" + ctl, "report=" + recReport,
                    "fps=" + Config.RecFps, "audio=" + (Config.RecSound ? "1" : "0"), "mic=" + (Config.RecMic ? "1" : "0"), "cursor=" + (Config.RecPointer ? "1" : "0") };
                if (window != IntPtr.Zero) args.Add("window=" + window.ToInt64());
                else args.Add("point=" + ((mon.Left + mon.Right) / 2) + "," + ((mon.Top + mon.Bottom) / 2));
                if (crop.HasValue) args.Add("crop=" + crop.Value.X + "," + crop.Value.Y + "," + crop.Value.Width + "," + crop.Value.Height);
                var psi = new ProcessStartInfo(Config.ExePath, Quote(args)) { UseShellExecute = false, CreateNoWindow = true };
                recProc = Process.Start(psi);
                recStarted = DateTime.UtcNow;
                recPausedFor = TimeSpan.Zero;
                recPaused = recStopping = recDiscard = false;
                if (recTimer == null)
                {
                    recTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
                    recTimer.Tick += delegate { RecordTick(); };
                }
                recTimer.Start();
                ShowRecordState();
                tipKey = null;
                StartAnim();
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                EndRecording();
                ShowHint("Couldn't start recording", ex.Message, 5000, RecIndex());
            }
        }

        static string Quote(List<string> args)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                string v = a.EndsWith("\\") ? a + "\\" : a;
                sb.Append('"').Append(v.Replace("\"", "\\\"")).Append('"');
            }
            return sb.ToString();
        }

        int RecIndex() { return recTile != null ? tiles.IndexOf(recTile) : -1; }

        void PauseRecording()
        {
            if (!Recording || recStopping) return;
            if (recPaused) { recPausedFor += DateTime.UtcNow - recPausedAt; recPaused = false; recResume.Set(); }
            else { recPausedAt = DateTime.UtcNow; recPaused = true; recPause.Set(); }
            ShowRecordState();
            tipKey = null;
        }

        void StopRecording(bool discard)
        {
            if (!Recording || recStopping) return;
            recDiscard = discard;
            recStopping = true;
            if (recPaused) { recPausedFor += DateTime.UtcNow - recPausedAt; }
            try { recStop.Set(); } catch (Exception ex) { Program.Log(ex); }
            ShowRecordState();
            tipKey = null;
            if (!fullscreen) { Reveal(); ShowHint("Screen recording", discard ? "Stopping…" : "Saving the video…", 1500, RecIndex()); }
        }

        void RecordTick()
        {
            if (!Recording) { recTimer.Stop(); return; }
            if (!recProc.HasExited) { ShowRecordState(); if (hot == RecIndex()) tipKey = null; StartAnim(); return; }
            string report = null;
            try { if (File.Exists(recReport)) report = File.ReadAllText(recReport); } catch (Exception) { }
            string file = recOut;
            bool discard = recDiscard;
            EndRecording();
            if (report != null && report.StartsWith("saved "))
            {
                string body = report.Substring(6);
                string[] lines = body.Split('\n');
                string saved = lines[0].Trim();
                string note = lines.Length > 1 ? lines[1].Trim() : null;
                if (discard)
                {
                    try { File.Delete(saved); } catch (Exception ex) { Program.Log(ex); }
                    ShowHint("Screen recording", "Deleted", 2000, RecIndex());
                    return;
                }
                recLast = saved;
                if (!fullscreen) Reveal();
                ShowHint("Saved to Screen Recordings", System.IO.Path.GetFileName(saved) + (note != null ? "\n" + note : " · right-click the item to play it"), 5500, RecIndex());
            }
            else
            {
                string why = report != null && report.StartsWith("error ") ? report.Substring(6) : "The recorder stopped unexpectedly (details in recorder.log)";
                if (!fullscreen) Reveal();
                ShowHint("Recording failed", why, 7000, RecIndex());
                Program.Log("Recording failed: " + why);
            }
        }

        void EndRecording()
        {
            if (recProc != null) { try { recProc.Dispose(); } catch (Exception) { } }
            recProc = null;
            foreach (var e in new[] { recStop, recPause, recResume }) if (e != null) { try { e.Dispose(); } catch (Exception) { } }
            recStop = recPause = recResume = null;
            try { if (recReport != null && File.Exists(recReport)) File.Delete(recReport); } catch (Exception) { }
            recReport = null;
            recPaused = recStopping = false;
            if (recTimer != null) recTimer.Stop();
            ShowRecordState();
            tipKey = null;
            StartAnim();
        }

        /// <summary>Quitting the dock while recording: the video is saved first (up to a few seconds).</summary>
        void FinishRecordingOnExit()
        {
            if (!Recording) return;
            try
            {
                if (!recStopping) recStop.Set();
                recProc.WaitForExit(10000);
            }
            catch (Exception ex) { Program.Log(ex); }
            EndRecording();
        }

        // ---------- choosing a part of the screen ----------

        void PickRegion()
        {
            try
            {
                var picker = new RegionPicker(mon, dpi);
                picker.Done += delegate(Int32Rect? r) { if (r.HasValue) StartRecordingSoon(IntPtr.Zero, r); };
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
