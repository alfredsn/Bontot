using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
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
    }

    /// <summary>Screen edge the dock sits on.</summary>
    internal enum Side { Left, Right, Top, Bottom }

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
        public static bool FirstRun, Migrated;
        public static List<Pin> Pins = new List<Pin>();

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
            if (File.Exists(PinsFile)) Pins = Parse(File.ReadAllLines(PinsFile, Encoding.UTF8));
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
            RevealDelay = 150; JumpItems = 6; WinNumberKeys = true; ShowNativeTaskbar = false;
            ShowTerminal = ShowSettings = ShowRecycle = ShowClock = ShowDownloads = true;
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
                        case "revealdelay": RevealDelay = (int)Clamp(Num(v), 0, 2000); break;
                        case "jumpitems": JumpItems = (int)Clamp(Num(v), 0, 15); break;
                        case "shownativetaskbar": ShowNativeTaskbar = IsTrue(v); break;
                        case "winnumberkeys": WinNumberKeys = IsTrue(v); break;
                        case "showterminal": ShowTerminal = IsTrue(v); break;
                        case "showsettings": ShowSettings = IsTrue(v); break;
                        case "showrecycle": ShowRecycle = IsTrue(v); break;
                        case "showclock": ShowClock = IsTrue(v); break;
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
            sb.AppendLine("# built-in items");
            sb.AppendLine("showTerminal=" + Bool(ShowTerminal));
            sb.AppendLine("showSettings=" + Bool(ShowSettings));
            sb.AppendLine("showRecycle=" + Bool(ShowRecycle));
            sb.AppendLine("showClock=" + Bool(ShowClock));
            sb.AppendLine("showDownloads=" + Bool(ShowDownloads));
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
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                string[] f = line.Split('|');
                if (f.Length < 3 || f[1].Trim().Length == 0) continue;
                var p = new Pin();
                p.Name = f[0].Trim(); p.Match = f[1].Trim(); p.Launch = f[2].Trim();
                list.Add(p);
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
}
