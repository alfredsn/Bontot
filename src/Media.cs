using System;
using System.Collections.Generic;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Bontot
{
    internal enum PlayState { None, Changing, Stopped, Playing, Paused }

    /// <summary>What is playing, copied out of the WinRT objects so the UI never touches them.</summary>
    internal sealed class MediaInfo
    {
        public string AppId;                     // SourceAppUserModelId: "Spotify.exe", "MSEdge", "Microsoft.ZuneMusic_…!…"
        public string Title = "", Artist = "", Album = "";
        public PlayState State;
        public bool CanPlayPause, CanPrev, CanNext, CanSeek;
        public TimeSpan Start, End, Position;    // Position was true at UpdatedUtc
        public DateTime UpdatedUtc;
        public double Rate = 1;
        public byte[] Art;                       // raw thumbnail bytes, null = none
        public int ArtVersion;                   // changes whenever Art does
        public List<string> Sessions = new List<string>();   // AppIds of every session, the shown one included
        public bool Demo;                        // settings preview, not a real session

        public string TrackKey { get { return (AppId ?? "") + "\n" + Title + "\n" + Artist; } }
        public bool HasTimeline { get { return End - Start >= TimeSpan.FromSeconds(1); } }
        public bool Active { get { return AppId != null && Title.Length > 0 && (State == PlayState.Playing || State == PlayState.Paused || State == PlayState.Changing); } }

        /// <summary>Playback position now: the last report moved forward while playing.</summary>
        public TimeSpan Now()
        {
            TimeSpan p = Position;
            if (State == PlayState.Playing && UpdatedUtc != DateTime.MinValue)
            {
                double ms = (DateTime.UtcNow - UpdatedUtc).TotalMilliseconds * Rate;
                if (ms > 0) p += TimeSpan.FromMilliseconds(ms);
            }
            if (HasTimeline)
            {
                if (p > End) p = End;
                if (p < Start) p = Start;
            }
            return p;
        }

        public MediaInfo Clone()
        {
            var c = (MediaInfo)MemberwiseClone();
            c.Sessions = new List<string>(Sessions);
            return c;
        }
    }

    /// <summary>
    /// Now playing, from Windows' global media controls (the same sessions the volume flyout shows: Spotify,
    /// browsers, Media Player…). All WinRT calls start on the UI thread; results and events come back to it
    /// through the dispatcher, and <see cref="Changed"/> always fires there. Needs Windows 10 1809 or later:
    /// creating this class throws on older systems, so callers wrap the constructor.
    /// </summary>
    internal sealed class MediaSource : IDisposable
    {
        readonly Dispatcher ui;
        GlobalSystemMediaTransportControlsSessionManager mgr;
        GlobalSystemMediaTransportControlsSession session;
        TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs> onCurrent;
        TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs> onSessions;
        TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> onProps;
        TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> onPlayback;
        TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> onTimeline;
        MediaInfo info = new MediaInfo();
        string chosen;                           // AppId the user picked from the island's menu (null = follow Windows)
        int generation, propsSeq;                // drop results that arrive after the session or track moved on
        DateTime timelineStamp = DateTime.MinValue;
        DateTime seekHoldUntil = DateTime.MinValue;
        bool disposed, pickQueued;

        public event Action<MediaInfo> Changed;
        public bool Ready { get; private set; }
        public MediaInfo Current { get { return info; } }

        public MediaSource(Dispatcher ui)
        {
            this.ui = ui;
            // touch a WinRT type here so a missing API fails in the caller's try block, not later on a timer
            onCurrent = delegate { Post(Pick); };
            onSessions = delegate { Post(Pick); };
            onProps = delegate { Post(ReadProps); };
            onPlayback = delegate { Post(ReadPlayback); };
            onTimeline = delegate { Post(ReadTimeline); };
            When(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), false, delegate(GlobalSystemMediaTransportControlsSessionManager m)
            {
                if (disposed || m == null) return;
                mgr = m;
                mgr.CurrentSessionChanged += onCurrent;
                mgr.SessionsChanged += onSessions;
                Ready = true;
                Pick();
            });
        }

        // ---------- plumbing ----------

        void Post(Action a)
        {
            if (disposed) return;
            ui.BeginInvoke(new Action(delegate
            {
                if (disposed) return;
                try { a(); }
                catch (Exception ex) { Program.Log(ex); }
            }));
        }

        /// <summary>Runs <paramref name="done"/> on the UI thread with the result. <paramref name="sameSession"/>: skip it
        /// when another session was picked meanwhile. Failures are logged and dropped (the app may have just closed).</summary>
        void When<T>(IAsyncOperation<T> op, bool sameSession, Action<T> done)
        {
            int gen = generation;
            op.Completed = delegate(IAsyncOperation<T> o, AsyncStatus s)
            {
                T result = default(T);
                if (s != AsyncStatus.Completed) return;
                try { result = o.GetResults(); }
                catch (Exception ex) { Program.Log("Media: " + ex.Message); return; }
                Post(delegate { if (!sameSession || gen == generation) done(result); });
            };
        }

        void Raise()
        {
            var h = Changed;
            if (h != null) h(info.Clone());
        }

        // ---------- choosing the session ----------

        /// <summary>Follows Windows' current session, or the one the user picked while it exists. Several events can
        /// arrive at once (a browser opening tabs); one pass per dispatcher turn is enough.</summary>
        void Pick()
        {
            if (pickQueued) return;
            pickQueued = true;
            ui.BeginInvoke(new Action(delegate
            {
                pickQueued = false;
                if (disposed || mgr == null) return;
                try { PickNow(); }
                catch (Exception ex) { Program.Log(ex); }
            }), DispatcherPriority.Background);
        }

        void PickNow()
        {
            var all = mgr.GetSessions();
            var ids = new List<string>();
            GlobalSystemMediaTransportControlsSession want = null, playing = null;
            foreach (var s in all)
            {
                string id = s.SourceAppUserModelId ?? "";
                ids.Add(id);
                if (chosen != null && want == null && id == chosen) want = s;
                if (playing == null)
                {
                    try { if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) playing = s; }
                    catch (Exception) { }
                }
            }
            if (want == null) { chosen = null; want = mgr.GetCurrentSession(); }
            if (want == null) want = playing;
            if (want == null && all.Count > 0) want = all[0];

            if (!ReferenceEquals(want, session))
            {
                Unhook();
                session = want;
                generation++;
                info = new MediaInfo();
                timelineStamp = DateTime.MinValue;
                if (session != null)
                {
                    info.AppId = session.SourceAppUserModelId ?? "";
                    session.MediaPropertiesChanged += onProps;
                    session.PlaybackInfoChanged += onPlayback;
                    session.TimelinePropertiesChanged += onTimeline;
                    ReadPlayback();
                    ReadTimeline();
                    ReadProps();
                }
            }
            info.Sessions = ids;
            Raise();
        }

        void Unhook()
        {
            if (session == null) return;
            try
            {
                session.MediaPropertiesChanged -= onProps;
                session.PlaybackInfoChanged -= onPlayback;
                session.TimelinePropertiesChanged -= onTimeline;
            }
            catch (Exception) { }   // the app is gone
            session = null;
        }

        /// <summary>Shows a particular app's session (island menu with several players open); null = follow Windows.</summary>
        public void Choose(string appId)
        {
            chosen = appId;
            Pick();
        }

        // ---------- reading ----------

        void ReadProps()
        {
            if (session == null) return;
            int seq = ++propsSeq;
            When(session.TryGetMediaPropertiesAsync(), true, delegate(GlobalSystemMediaTransportControlsSessionMediaProperties mp)
            {
                if (mp == null || seq != propsSeq) return;
                info.Title = Clean(mp.Title);
                info.Artist = Clean(mp.Artist);
                if (info.Artist.Length == 0) info.Artist = Clean(mp.AlbumArtist);
                info.Album = Clean(mp.AlbumTitle);
                IRandomAccessStreamReference thumb = mp.Thumbnail;
                if (thumb == null) { SetArt(null); Raise(); return; }
                Raise();   // text first; the cover follows when it has been read
                ReadArt(thumb, seq);
            });
        }

        const uint MaxArt = 8 * 1024 * 1024;

        void ReadArt(IRandomAccessStreamReference thumb, int seq)
        {
            When(thumb.OpenReadAsync(), true, delegate(IRandomAccessStreamWithContentType st)
            {
                if (st == null) return;
                if (seq != propsSeq || st.Size == 0 || st.Size > MaxArt) { st.Dispose(); if (seq == propsSeq) { SetArt(null); Raise(); } return; }
                var reader = new DataReader(st);
                When(reader.LoadAsync((uint)st.Size), true, delegate(uint n)
                {
                    try
                    {
                        if (seq != propsSeq) return;
                        var buf = new byte[n];
                        reader.ReadBytes(buf);
                        SetArt(buf);
                        Raise();
                    }
                    finally { reader.Dispose(); st.Dispose(); }
                });
            });
        }

        void SetArt(byte[] bytes)
        {
            if (Same(bytes, info.Art)) return;   // apps resend the same cover with every update
            info.Art = bytes;
            info.ArtVersion++;
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        static string Clean(string s) { return s == null ? "" : s.Trim(); }

        void ReadPlayback()
        {
            if (session == null) return;
            GlobalSystemMediaTransportControlsSessionPlaybackInfo pi = session.GetPlaybackInfo();
            if (pi == null) return;
            PlayState was = info.State;
            TimeSpan at = info.Now();
            switch (pi.PlaybackStatus)
            {
                case GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing: info.State = PlayState.Playing; break;
                case GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused: info.State = PlayState.Paused; break;
                case GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing: info.State = PlayState.Changing; break;
                case GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped: info.State = PlayState.Stopped; break;
                default: info.State = PlayState.None; break;   // Closed, Opened
            }
            var c = pi.Controls;
            info.CanPlayPause = c.IsPlayPauseToggleEnabled || c.IsPlayEnabled || c.IsPauseEnabled;
            info.CanPrev = c.IsPreviousEnabled;
            info.CanNext = c.IsNextEnabled;
            info.CanSeek = c.IsPlaybackPositionEnabled;
            double? rate = pi.PlaybackRate;
            info.Rate = rate.HasValue && rate.Value > 0 && rate.Value < 16 ? rate.Value : 1;
            // Many apps don't send a new timeline when they pause or resume: restart the clock from where it is now,
            // so a resumed track doesn't jump ahead by the time it spent paused.
            if ((was == PlayState.Playing) != (info.State == PlayState.Playing) && info.UpdatedUtc != DateTime.MinValue)
            {
                info.Position = at;
                info.UpdatedUtc = DateTime.UtcNow;
            }
            Raise();
        }

        void ReadTimeline()
        {
            if (session == null) return;
            GlobalSystemMediaTransportControlsSessionTimelineProperties tl = session.GetTimelineProperties();
            if (tl == null) return;
            info.Start = tl.StartTime;
            info.End = tl.EndTime;
            DateTime stamp = tl.LastUpdatedTime.UtcDateTime;
            DateTime now = DateTime.UtcNow;
            // a repeat of the last report (same stamp) would undo the pause/resume correction above; right after a
            // seek, the app's old report is out of date until it catches up
            if (stamp != timelineStamp && now >= seekHoldUntil)
            {
                timelineStamp = stamp;
                info.Position = tl.Position;
                // apps that never set the stamp report year 1601; a stamp in the future would freeze the clock
                info.UpdatedUtc = stamp.Year < 2000 || stamp > now ? now : stamp;
            }
            Raise();
        }

        // ---------- commands (true = the app accepted it) ----------

        public void PlayPause(Action<bool> done) { Command(session == null ? null : session.TryTogglePlayPauseAsync(), done); }
        public void Next(Action<bool> done) { Command(session == null ? null : session.TrySkipNextAsync(), done); }
        public void Previous(Action<bool> done) { Command(session == null ? null : session.TrySkipPreviousAsync(), done); }

        public void Seek(TimeSpan to, Action<bool> done)
        {
            if (session == null) { if (done != null) done(false); return; }
            info.Position = to;                  // optimistic: the bar stays where it was dropped
            info.UpdatedUtc = DateTime.UtcNow;
            seekHoldUntil = DateTime.UtcNow.AddMilliseconds(1500);
            Raise();
            Command(session.TryChangePlaybackPositionAsync(to.Ticks), done);
        }

        void Command(IAsyncOperation<bool> op, Action<bool> done)
        {
            if (op == null) { if (done != null) done(false); return; }
            bool answered = false;
            When(op, true, delegate(bool ok) { if (answered) return; answered = true; if (done != null) done(ok); });
            // an app that hangs never answers: report a failure so the UI can undo its optimistic change
            var t = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(4) };
            t.Tick += delegate { t.Stop(); if (!answered && done != null) { answered = true; done(false); } };
            t.Start();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Unhook();
            if (mgr != null)
            {
                try { mgr.CurrentSessionChanged -= onCurrent; mgr.SessionsChanged -= onSessions; }
                catch (Exception) { }
                mgr = null;
            }
            Changed = null;
        }
    }
}
