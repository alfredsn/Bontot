using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Microsoft.Win32;

namespace Bontot
{
    /// <summary>A pinned app. Match = exe file name (msedge.exe) or aumid:&lt;AppUserModelID&gt;.</summary>
    internal class Pin
    {
        public string Name, Match, Launch;

        public string Key
        {
            get
            {
                string m = Match.Trim().ToLowerInvariant();
                return m.StartsWith("aumid:") ? m : "exe:" + m;
            }
        }

        public string LaunchTarget { get { return Environment.ExpandEnvironmentVariables(Launch ?? ""); } }

        /// <summary>A pin for an app (.exe) or a shortcut to one (.lnk); null and a message for anything else.
        /// A shortcut keeps its own path as the launch target, so its arguments and icon stay.</summary>
        public static Pin FromFile(string file, out string error)
        {
            error = null;
            try
            {
                file = Path.GetFullPath(file.Trim().Trim('"'));
                if (!File.Exists(file)) { error = "Can't find " + file; return null; }
                bool lnk = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
                string exe = file, args = "";
                if (lnk) exe = JumpList.ResolveShortcut(file, out args) ?? "";
                if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    error = lnk
                        ? "“" + Path.GetFileNameWithoutExtension(file) + "” doesn't point to a program (.exe), so it can't be pinned.\n\n"
                            + "Store apps: open the app, right-click its icon in the dock and choose “Pin to " + Config.AppName + "”."
                        : "Only apps (.exe) and shortcuts to apps can be pinned.";
                    return null;
                }
                string match = Path.GetFileName(exe);
                // Squirrel installers (Discord, Slack, GitHub Desktop…): the shortcut runs "Update.exe --processStart App.exe",
                // but the windows belong to App.exe.
                if (match.Equals("update.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var m = Regex.Match(args ?? "", @"--processStart(?:AndWait)?[ =]+""?([^""\s]+\.exe)", RegexOptions.IgnoreCase);
                    if (m.Success) match = Path.GetFileName(m.Groups[1].Value);
                }
                string label = Path.GetFileNameWithoutExtension(file);
                string name = lnk ? label : ShellInfo.FriendlyName(exe, label);
                return new Pin { Name = name.Replace('|', ' ').Trim(), Match = match, Launch = file };
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                error = "Couldn't read " + file + ": " + ex.Message;
                return null;
            }
        }
    }

    /// <summary>Screen edge the dock sits on.</summary>
    internal enum Side { Left, Right, Top, Bottom }

    /// <summary>When the media island shows.</summary>
    ///   Smart    - while something plays, except when the app that plays is in front (you're watching it there)
    ///   Always   - while something plays
    ///   OnDemand - hidden; the middle of its screen edge brings it out, new tracks show for a moment
    /// Full-screen apps hide it in every mode.
    internal enum IslandMode { Off, OnDemand, Smart, Always }

    /// <summary>Where the island sits. Auto: top, or bottom when the dock is on the top edge.</summary>
    internal enum IslandPlace { Auto, Top, Bottom }

    internal static class Config
    {
        public const string AppName = "Bontot";
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
        static readonly string OldDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandDock");
        static string PinsFile { get { return Path.Combine(Dir, "pins.txt"); } }
        static string SettingsFile { get { return Path.Combine(Dir, "settings.ini"); } }
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        // ---- look ----
        public static Color Accent = Color.FromRgb(0x5C, 0xC8, 0xFF);
        public static Color Tint = Color.FromRgb(0x12, 0x16, 0x26);
        public static double Glass = 0.7;
        public static double IconSize = 29;
        public static double Grow = 0.45;        // hover magnification (0 = none, 1 = double size)
        public static double Gap = 7;            // space between items
        public static double Pad = 7;            // capsule padding around the icons
        public static bool Outline = true;
        public static bool Blur = true;          // real acrylic blur behind the capsule
        public static double Radius = 1;         // corner radius as a share of the dock's half-thickness (1 = capsule)
        // ---- behaviour ----
        public static bool ShowNativeTaskbar;
        public static bool WinNumberKeys = true;
        public static Side Position = Side.Left;
        public static int RevealDelay = 150;
        public static int JumpItems = 6;         // recent items per jump-list category (0 = no jump lists)
        public static bool ShowTerminal = true, ShowSettings = true, ShowRecycle = true, ShowClock = true, ShowDownloads = true;
        public static bool ShowQuick = true;    // Quick settings tile: Wi-Fi, Bluetooth, microphone, sound, brightness
        public static bool ShowDesktops = true;
        public static bool ShowRecord = true;    // Screen recording item
        public static bool RecSound = true, RecMic, RecPointer = true;
        public static int RecFps = 60;
        // ---- screen recording: camera, sound, quality, layout, behaviour ----
        public static bool RecCam;               // the camera is in the recording
        public static string RecCamLink = "";    // which camera (kept while the camera is off)
        public static int RecCamHeight = 1080;   // camera mode: 720 or 1080
        public static string RecMicId = "";      // which microphone; empty = the Windows default
        public static bool RecTracks;            // also system sound and microphone on separate tracks
        public static bool RecCamIso;            // also save the camera as a file of its own
        public static bool RecClicks;            // a ripple in the video where the mouse is clicked
        public static int RecQuality = 1;        // 0 standard, 1 high, 2 best
        public static int RecMaxHeight;          // 0 = as on screen; 2160, 1440, 1080 or 720
        public static bool RecHevc;              // HEVC instead of H.264 (smaller files, fewer players)
        public static int RecCountdown = 3;      // seconds before the recording starts (0 = none)
        public static bool RecHideDock = true;   // the dock stays out of recordings (still visible to you)
        public static int RecSyncMs;             // extra microphone delay on top of the camera's own
        public static string RecLayout = "";     // the current layout (see RecLayoutText)
        public static string[] RecCustom = { "", "", "" };   // saved custom layouts
        public static int RecAfter;              // after saving: 0 notice, 1 show in folder, 2 play
        public static string RecFolder = "";     // empty = Videos\Screen Recordings
        public static string RecPrefix = "Screen Recording";
        public static bool ShowTray = true;     // System tray tile: icons of background apps (the taskbar's notification area)
        public static bool Previews = true;
        public static bool FollowScreens = true; // with several screens: the dock moves to the screen whose edge the pointer rests on     // live window pictures when the pointer rests on a running app
        public static bool ExplorerMenu = true;  // "Pin to Bontot" in File Explorer's right-click menu
        // ---- media island ----
        public static IslandMode IslandShow = IslandMode.Smart;
        public static IslandPlace IslandWhere = IslandPlace.Auto;
        public static bool IslandHover = true;   // opens when the pointer rests on it (off: click to open)
        public static bool IslandPeek = true;    // opens for a few seconds when a new track starts
        public static bool IslandHidePaused = true;   // goes away 30 s after playback pauses
        public static bool FirstRun, Migrated;
        public static List<Pin> Pins = new List<Pin>();
        public static List<string> Stacks = new List<string>();
        public static List<string> TrayHidden = new List<string>(), TrayPins = new List<string>();   // tray icons by TrayIcon.Ident   // folders shown as stacks in the dock (like Downloads)

        /// <summary>Adds a folder stack unless it is in the dock already; false = it was.</summary>
        public static bool AddStack(string dir)
        {
            dir = NormalizeDir(dir);
            if (dir == null) return false;
            foreach (var s in Stacks) if (string.Equals(s, dir, StringComparison.OrdinalIgnoreCase)) return false;
            Stacks.Add(dir);
            return true;
        }

        static List<string> IdentList(string v)
        {
            var l = new List<string>();
            foreach (string s in v.Split('|')) { string t = s.Trim(); if (t.Length > 0 && !l.Contains(t)) l.Add(t); }
            return l;
        }

        public static string NormalizeDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try
            {
                dir = Path.GetFullPath(dir.Trim().Trim('"'));
                if (dir.Length > 3) dir = dir.TrimEnd(Path.DirectorySeparatorChar);
                return dir.IndexOf('|') >= 0 ? null : dir;   // '|' separates the folders in settings.ini (and no path can hold one)
            }
            catch (Exception) { return null; }
        }

        static readonly string[] DefaultPins =
        {
            "Microsoft Edge|msedge.exe|shell:AppsFolder\\MSEdge",
            "Visual Studio Code|code.exe|shell:AppsFolder\\Microsoft.VisualStudioCode",
            "Discord|discord.exe|shell:AppsFolder\\com.squirrel.Discord.Discord",
            "Spotify|spotify.exe|%APPDATA%\\Spotify\\Spotify.exe",
            "Telegram|telegram.exe|shell:AppsFolder\\Telegram.TelegramDesktop"
        };

        public static void Load()
        {
            Migrate();
            Directory.CreateDirectory(Dir);
            FirstRun = !File.Exists(SettingsFile);
            if (FirstRun) SaveSettings(); else ReadSettings();
            if (!File.Exists(PinsFile)) { Pins = Parse(DefaultPins); SavePins(); }
            else Pins = Parse(File.ReadAllLines(PinsFile, Encoding.UTF8));
        }

        /// <summary>Re-reads settings.ini and pins.txt (after hand edits).</summary>
        public static void Reload()
        {
            if (File.Exists(SettingsFile)) ReadSettings();
            ReloadPins();
        }

        /// <summary>Re-reads pins.txt only (another Bontot.exe added a pin: "Pin to Bontot" in File Explorer).</summary>
        public static void ReloadPins()
        {
            try { if (File.Exists(PinsFile)) Pins = Parse(File.ReadAllLines(PinsFile, Encoding.UTF8)); }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>Adds a pin unless that app is pinned already. <paramref name="index"/> = where it is in the list,
        /// <paramref name="at"/> = position to insert at (-1 = at the end).</summary>
        public static bool AddPin(Pin p, out int index, int at = -1)
        {
            for (int i = 0; i < Pins.Count; i++)
                if (Pins[i].Key == p.Key) { index = i; return false; }
            index = at < 0 || at > Pins.Count ? Pins.Count : at;
            Pins.Insert(index, p);
            return true;
        }

        /// <summary>Carries the settings over from the app's old name (Island Dock).</summary>
        static void Migrate()
        {
            try
            {
                if (Directory.Exists(Dir) || !Directory.Exists(OldDir)) return;
                Directory.CreateDirectory(Dir);
                foreach (string f in new[] { "settings.ini", "pins.txt" })
                {
                    string o = Path.Combine(OldDir, f);
                    if (File.Exists(o)) File.Copy(o, Path.Combine(Dir, f), true);
                }
                Migrated = true;
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Defaults()
        {
            Accent = Color.FromRgb(0x5C, 0xC8, 0xFF);
            Tint = Color.FromRgb(0x12, 0x16, 0x26);
            Glass = 0.7; IconSize = 29; Grow = 0.45; Gap = 7; Pad = 7; Outline = true; Blur = true; Radius = 1;
            RevealDelay = 150; JumpItems = 6; WinNumberKeys = true; ShowNativeTaskbar = false; ExplorerMenu = true; Previews = true; FollowScreens = true;
            ShowTerminal = ShowSettings = ShowRecycle = ShowClock = ShowDownloads = ShowQuick = ShowTray = ShowDesktops = ShowRecord = true;
            RecSound = RecPointer = true; RecMic = false; RecFps = 60;
            RecCam = false; RecCamHeight = 1080; RecTracks = false; RecCamIso = false; RecClicks = false; RecQuality = 1; RecMaxHeight = 0; RecHevc = false;
            RecCountdown = 3; RecHideDock = true; RecSyncMs = 0; RecAfter = 0;
            IslandShow = IslandMode.Smart; IslandWhere = IslandPlace.Auto;
            IslandHover = IslandPeek = IslandHidePaused = true;
        }

        static void ReadSettings()
        {
            foreach (string raw in File.ReadAllLines(SettingsFile, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                try
                {
                    switch (k)
                    {
                        case "accent": Accent = ParseColor(v); break;
                        case "tint": Tint = ParseColor(v); break;
                        case "glass": Glass = Clamp(Num(v), 0, 0.95); break;
                        case "iconsize": IconSize = Clamp(Num(v), 20, 48); break;
                        case "grow": Grow = Clamp(Num(v), 0, 1); break;
                        case "gap": Gap = Clamp(Num(v), 2, 16); break;
                        case "pad": Pad = Clamp(Num(v), 3, 14); break;
                        case "outline": Outline = IsTrue(v); break;
                        case "blur": Blur = IsTrue(v); break;
                        case "radius": Radius = Clamp(Num(v), 0.15, 1); break;
                        case "showdownloads": ShowDownloads = IsTrue(v); break;
                        case "showquick": ShowQuick = IsTrue(v); break;
                        case "showtray": ShowTray = IsTrue(v); break;
                        case "showdesktops": ShowDesktops = IsTrue(v); break;
                        case "showrecord": ShowRecord = IsTrue(v); break;
                        case "recsound": RecSound = IsTrue(v); break;
                        case "recmic": RecMic = IsTrue(v); break;
                        case "recpointer": RecPointer = IsTrue(v); break;
                        case "recfps": RecFps = Num(v) >= 45 ? 60 : 30; break;
                        case "reccamera": RecCam = IsTrue(v); break;
                        case "reccameradevice": RecCamLink = v; break;
                        case "reccameraheight": RecCamHeight = Num(v) >= 1000 ? 1080 : 720; break;
                        case "recmicdevice": RecMicId = v; break;
                        case "rectracks": RecTracks = IsTrue(v); break;
                        case "reccamerafile": RecCamIso = IsTrue(v); break;
                        case "recclicks": RecClicks = IsTrue(v); break;
                        case "recquality": RecQuality = (int)Clamp(Num(v), 0, 2); break;
                        case "recmaxheight": { int n = (int)Num(v); RecMaxHeight = n >= 2160 ? 2160 : n >= 1440 ? 1440 : n >= 1080 ? 1080 : n >= 720 ? 720 : 0; break; }
                        case "rechevc": RecHevc = IsTrue(v); break;
                        case "reccountdown": RecCountdown = (int)Clamp(Num(v), 0, 10); break;
                        case "rechidedock": RecHideDock = IsTrue(v); break;
                        case "recsyncms": RecSyncMs = (int)Clamp(Num(v), -300, 500); break;
                        case "reclayout": RecLayout = v; break;
                        case "reccustom1": RecCustom[0] = v; break;
                        case "reccustom2": RecCustom[1] = v; break;
                        case "reccustom3": RecCustom[2] = v; break;
                        case "recafter": RecAfter = (int)Clamp(Num(v), 0, 2); break;
                        case "recfolder": RecFolder = v; break;
                        case "recprefix": if (v.Length > 0 && v.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) RecPrefix = v; break;
                        case "revealdelay": RevealDelay = (int)Clamp(Num(v), 0, 2000); break;
                        case "jumpitems": JumpItems = (int)Clamp(Num(v), 0, 15); break;
                        case "shownativetaskbar": ShowNativeTaskbar = IsTrue(v); break;
                        case "winnumberkeys": WinNumberKeys = IsTrue(v); break;
                        case "previews": Previews = IsTrue(v); break;
                        case "followscreens": FollowScreens = IsTrue(v); break;
                        case "trayhidden": TrayHidden = IdentList(v); break;
                        case "traypins": TrayPins = IdentList(v); break;
                        case "stacks":
                            Stacks = new List<string>();
                            foreach (string d in v.Split('|')) { string n = NormalizeDir(d); if (n != null && !Stacks.Exists(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))) Stacks.Add(n); }
                            break;
                        case "showterminal": ShowTerminal = IsTrue(v); break;
                        case "showsettings": ShowSettings = IsTrue(v); break;
                        case "showrecycle": ShowRecycle = IsTrue(v); break;
                        case "showclock": ShowClock = IsTrue(v); break;
                        case "explorermenu": ExplorerMenu = IsTrue(v); break;
                        case "island": if (!IsTrue(v)) IslandShow = IslandMode.Off; break;   // before 1.5: on/off only
                        case "islandmode": { IslandMode m; if (Enum.TryParse(v, true, out m) && Enum.IsDefined(typeof(IslandMode), m)) IslandShow = m; break; }
                        case "islandposition": { IslandPlace w; if (Enum.TryParse(v, true, out w) && Enum.IsDefined(typeof(IslandPlace), w)) IslandWhere = w; break; }
                        case "islandhover": IslandHover = IsTrue(v); break;
                        case "islandpeek": IslandPeek = IsTrue(v); break;
                        case "islandhidepaused": IslandHidePaused = IsTrue(v); break;
                        case "position": { Side s; if (TryParseSide(v, out s)) Position = s; break; }
                    }
                }
                catch (Exception ex) { Program.Log("settings.ini '" + line + "': " + ex.Message); }
            }
        }

        public static void SaveSettings()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# " + AppName + " settings. Edit in the dock: right-click Start > Bontot settings (or Bontot.exe --reload after hand edits).");
            sb.AppendLine("# position = left, right, top or bottom");
            sb.AppendLine("position=" + Position.ToString().ToLowerInvariant());
            sb.AppendLine("# accent = highlight colour, tint = capsule colour, glass = capsule opacity (0 - 0.95), outline = thin light border");
            sb.AppendLine("accent=" + Hex(Accent));
            sb.AppendLine("tint=" + Hex(Tint));
            sb.AppendLine("glass=" + Str(Glass));
            sb.AppendLine("outline=" + Bool(Outline));
            sb.AppendLine("# blur = frosted glass behind the dock (needs Windows transparency effects), radius = corner roundness 0.15 - 1 (1 = capsule)");
            sb.AppendLine("blur=" + Bool(Blur));
            sb.AppendLine("radius=" + Str(Radius));
            sb.AppendLine("# iconSize = px (20 - 48), grow = hover magnification (0 - 1), gap = space between items (2 - 16), pad = capsule padding (3 - 14)");
            sb.AppendLine("iconSize=" + Str(IconSize));
            sb.AppendLine("grow=" + Str(Grow));
            sb.AppendLine("gap=" + Str(Gap));
            sb.AppendLine("pad=" + Str(Pad));
            sb.AppendLine("# revealDelay = ms the pointer must rest on the screen edge before the dock slides in (top and right use at least 350)");
            sb.AppendLine("revealDelay=" + RevealDelay.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("# jumpItems = recent items per category in an app's right-click menu (0 = off)");
            sb.AppendLine("jumpItems=" + JumpItems.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("showNativeTaskbar=" + Bool(ShowNativeTaskbar));
            sb.AppendLine("# winNumberKeys: Win+1..9/0 open the dock items in order (Start and the clock are not counted)");
            sb.AppendLine("winNumberKeys=" + Bool(WinNumberKeys));
            sb.AppendLine("# previews: live pictures of an app's windows when the pointer rests on it");
            sb.AppendLine("previews=" + Bool(Previews));
            sb.AppendLine("# followScreens: with more than one screen, the dock moves to the screen whose dock edge the pointer rests on");
            sb.AppendLine("followScreens=" + Bool(FollowScreens));
            sb.AppendLine("# explorerMenu: \"Pin to Bontot\" when you right-click an app or shortcut in File Explorer");
            sb.AppendLine("explorerMenu=" + Bool(ExplorerMenu));
            sb.AppendLine("# built-in items");
            sb.AppendLine("showTerminal=" + Bool(ShowTerminal));
            sb.AppendLine("showSettings=" + Bool(ShowSettings));
            sb.AppendLine("showRecycle=" + Bool(ShowRecycle));
            sb.AppendLine("showClock=" + Bool(ShowClock));
            sb.AppendLine("showDownloads=" + Bool(ShowDownloads));
            sb.AppendLine("showQuick=" + Bool(ShowQuick));
            sb.AppendLine("# showTray: the system tray (icons of apps running in the background) in the dock; off while showNativeTaskbar is on");
            sb.AppendLine("showTray=" + Bool(ShowTray));
            sb.AppendLine("# showDesktops: the virtual desktops item (shows while there are two or more)");
            sb.AppendLine("showDesktops=" + Bool(ShowDesktops));
            sb.AppendLine("# screen recording item; recordings go to Videos > Screen Recordings. recFps = 30 or 60");
            sb.AppendLine("showRecord=" + Bool(ShowRecord));
            sb.AppendLine("recSound=" + Bool(RecSound));
            sb.AppendLine("recMic=" + Bool(RecMic));
            sb.AppendLine("recPointer=" + Bool(RecPointer));
            sb.AppendLine("recFps=" + RecFps);
            sb.AppendLine("# recCamera: the camera in the recording; recCameraDevice: which one; recCameraHeight = 720 or 1080; recMicDevice: empty = default");
            sb.AppendLine("recCamera=" + Bool(RecCam));
            sb.AppendLine("recCameraDevice=" + RecCamLink);
            sb.AppendLine("recCameraHeight=" + RecCamHeight);
            sb.AppendLine("recMicDevice=" + RecMicId);
            sb.AppendLine("# recCameraFile: also save the camera on its own, next to the recording");
            sb.AppendLine("recCameraFile=" + Bool(RecCamIso));
            sb.AppendLine("# recTracks: system sound and microphone also on tracks of their own; recQuality = 0 standard, 1 high, 2 best;");
            sb.AppendLine("# recMaxHeight = 0 (as on screen), 2160, 1440, 1080 or 720; recHevc = smaller files (HEVC)");
            sb.AppendLine("recTracks=" + Bool(RecTracks));
            sb.AppendLine("recQuality=" + RecQuality);
            sb.AppendLine("recMaxHeight=" + RecMaxHeight);
            sb.AppendLine("recHevc=" + Bool(RecHevc));
            sb.AppendLine("# recCountdown: seconds; recHideDock: keep the dock out of recordings; recSyncMs: extra microphone delay (lip sync)");
            sb.AppendLine("recCountdown=" + RecCountdown);
            sb.AppendLine("recHideDock=" + Bool(RecHideDock));
            sb.AppendLine("recSyncMs=" + RecSyncMs);
            sb.AppendLine("# recLayout: where the screen and camera go (set from the recording bar); recCustom1-3: saved layouts");
            sb.AppendLine("recLayout=" + RecLayout);
            for (int i = 0; i < RecCustom.Length; i++) sb.AppendLine("recCustom" + (i + 1) + "=" + RecCustom[i]);
            sb.AppendLine("# recAfter: after saving 0 = a notice, 1 = show in folder, 2 = play; recFolder: empty = Videos > Screen Recordings");
            sb.AppendLine("recAfter=" + RecAfter);
            sb.AppendLine("recFolder=" + RecFolder);
            sb.AppendLine("recPrefix=" + RecPrefix);
            sb.AppendLine("# recClicks: a ripple in the accent colour where the mouse is clicked");
            sb.AppendLine("recClicks=" + Bool(RecClicks));
            sb.AppendLine("# trayHidden: tray icons kept out of the System tray panel; trayPins: tray icons shown right in the dock (set from the tray item's menu)");
            sb.AppendLine("trayHidden=" + string.Join("|", TrayHidden));
            sb.AppendLine("trayPins=" + string.Join("|", TrayPins));
            sb.AppendLine("# stacks: folders shown as stacks in the dock, separated by |");
            sb.AppendLine("stacks=" + string.Join("|", Stacks));
            sb.AppendLine("# media island: what is playing. islandMode = off, ondemand, smart (steps aside while the playing app is in front) or always;");
            sb.AppendLine("# islandPosition = auto (top, or bottom when the dock is on top), top or bottom; islandHover = opens when the pointer rests on it,");
            sb.AppendLine("# islandPeek = opens briefly for each new track, islandHidePaused = hides 30 s after playback pauses");
            sb.AppendLine("islandMode=" + IslandShow.ToString().ToLowerInvariant());
            sb.AppendLine("islandPosition=" + IslandWhere.ToString().ToLowerInvariant());
            sb.AppendLine("islandHover=" + Bool(IslandHover));
            sb.AppendLine("islandPeek=" + Bool(IslandPeek));
            sb.AppendLine("islandHidePaused=" + Bool(IslandHidePaused));
            WriteAtomic(SettingsFile, sb.ToString());
        }

        static double Num(string v) { return double.Parse(v, CultureInfo.InvariantCulture); }
        static string Str(double v) { return Math.Round(v, 3).ToString(CultureInfo.InvariantCulture); }
        static string Bool(bool b) { return b ? "true" : "false"; }
        static bool IsTrue(string v) { return v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1"; }
        static Color ParseColor(string v) { return (Color)ColorConverter.ConvertFromString(v.StartsWith("#") ? v : "#" + v); }
        public static string Hex(Color c) { return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }

        public static bool TryParseSide(string v, out Side s)
        {
            switch ((v ?? "").Trim().ToLowerInvariant())
            {
                case "left": s = Side.Left; return true;
                case "right": s = Side.Right; return true;
                case "top": s = Side.Top; return true;
                case "bottom": s = Side.Bottom; return true;
            }
            s = Side.Left;
            return false;
        }

        static List<Pin> Parse(IEnumerable<string> lines)
        {
            var list = new List<Pin>();
            var seen = new HashSet<string>();
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                string[] f = line.Split('|');
                if (f.Length < 3 || f[1].Trim().Length == 0) continue;
                var p = new Pin();
                p.Name = f[0].Trim(); p.Match = f[1].Trim(); p.Launch = f[2].Trim();
                if (seen.Add(p.Key)) list.Add(p);   // one tile per app: a second line for the same app is ignored
            }
            return list;
        }

        public static void SavePins()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# " + AppName + " pins, one per line:  Name|exe file name or aumid:<AppID>|launch path, URI or shell:AppsFolder\\<AppID>");
            sb.AppendLine("# Line order = dock order. Run Bontot.exe --reload after editing by hand.");
            foreach (var p in Pins) sb.AppendLine(p.Name + "|" + p.Match + "|" + p.Launch);
            WriteAtomic(PinsFile, sb.ToString());
        }

        static void WriteAtomic(string path, string text)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }

        public static string ExePath { get { return System.Reflection.Assembly.GetEntryAssembly().Location; } }

        /// <summary>Starts with Windows: the Run value, or the admin logon task when admin mode is on.</summary>
        public static bool Autostart
        {
            get
            {
                if (Elevation.TaskInstalledCached) return true;
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    {
                        var v = k == null ? null : k.GetValue(AppName) as string;
                        return v != null && v.IndexOf(ExePath, StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
                catch (Exception ex) { Program.Log(ex); return false; }
            }
            set
            {
                if (Elevation.TaskInstalledCached) return;   // the logon task owns autostart
                SetRunValue(value);
            }
        }

        /// <summary>Writes or removes the HKCU Run value (and the one from the old name).</summary>
        public static void SetRunValue(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k.GetValue("IslandDock") != null) k.DeleteValue("IslandDock");   // old name
                    if (on) k.SetValue(AppName, "\"" + ExePath + "\"");
                    else if (k.GetValue(AppName) != null) k.DeleteValue(AppName);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    /// <summary>"Pin to Bontot" in File Explorer's right-click menu for apps (.exe) and shortcuts (.lnk): the desktop,
    /// folders, and the Start menu's "Open file location". A per-user registry verb that runs "Bontot.exe --pin &lt;file&gt;".
    /// Windows 11 lists classic verbs like this one under "Show more options" (or Shift + right-click); its Start menu
    /// itself takes no third-party entries.</summary>
    internal static class ExplorerMenu
    {
        const string Verb = "Bontot.Pin";
        static readonly string[] Roots =
        {
            @"Software\Classes\SystemFileAssociations\.exe\shell\",
            @"Software\Classes\SystemFileAssociations\.lnk\shell\",
            @"Software\Classes\Directory\shell\"
        };

        /// <summary>Adds the menu entry (pointing at this exe) or removes it.</summary>
        public static void Apply(bool on)
        {
            try
            {
                string command = "\"" + Config.ExePath + "\" --pin \"%1\"";
                foreach (string root in Roots)
                {
                    // folders: "Add to Bontot as a stack" (shows its newest files, like Downloads)
                    string label = root.Contains(@"\Directory\") ? "Add to " + Config.AppName + " as a stack" : "Pin to " + Config.AppName;
                    if (!on) { Registry.CurrentUser.DeleteSubKeyTree(root + Verb, false); continue; }
                    using (var k = Registry.CurrentUser.CreateSubKey(root + Verb))
                    using (var c = k.CreateSubKey("command"))
                    {
                        if (!label.Equals(k.GetValue("") as string)) k.SetValue("", label);
                        if (!command.Equals(c.GetValue("") as string, StringComparison.OrdinalIgnoreCase)) c.SetValue("", command);
                    }
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }
}
