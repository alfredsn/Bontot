using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Bontot
{
    /// <summary>
    /// The recorder's keys. One key combination records and stops (Ctrl+Alt+R unless changed in Settings); while the
    /// bar or a recording is up, the same modifier keys with P pause, with C turn the camera on or off, and with
    /// 1…5 choose a layout. Everything that shows a shortcut asks here, so a changed key reads right everywhere.
    /// </summary>
    internal static class RecShortcut
    {
        public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;
        public const uint DefaultMods = Ctrl | Alt, DefaultKey = 0x52;   // R

        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetKeyNameText(int lParam, StringBuilder name, int size);

        /// <summary>"Ctrl+Alt+" for the modifiers in use.</summary>
        public static string Prefix { get { return ModText(Config.RecKeyMods); } }
        /// <summary>The record key, as "Ctrl+Alt+R".</summary>
        public static string Record { get { return Text(Config.RecKeyMods, Config.RecKeyVk); } }
        /// <summary>One of the session keys with the same modifiers, as "Ctrl+Alt+P".</summary>
        public static string With(string key) { return Prefix + key; }

        public static string ModText(uint mods)
        {
            var sb = new StringBuilder();
            if ((mods & Ctrl) != 0) sb.Append("Ctrl+");
            if ((mods & Alt) != 0) sb.Append("Alt+");
            if ((mods & Shift) != 0) sb.Append("Shift+");
            if ((mods & Win) != 0) sb.Append("Win+");
            return sb.ToString();
        }

        public static string Text(uint mods, uint vk) { return ModText(mods) + KeyName(vk); }

        public static string KeyName(uint vk)
        {
            if ((vk >= 0x41 && vk <= 0x5A) || (vk >= 0x30 && vk <= 0x39)) return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            switch (vk)
            {
                case 0x20: return "Space";
                case 0x13: return "Pause";
                case 0x2C: return "Print Screen";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "Page Up";
                case 0x22: return "Page Down";
            }
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            uint sc = MapVirtualKey(vk, 0);
            var name = new StringBuilder(64);
            if (sc != 0 && GetKeyNameText((int)(sc << 16), name, name.Capacity) > 0) return name.ToString();
            return "Key " + vk;
        }

        /// <summary>Why this combination can't be the record key (null when it can).</summary>
        public static string Problem(uint mods, uint vk)
        {
            if ((mods & (Ctrl | Alt | Win)) == 0) return "Use Ctrl, Alt or Win with it, so the key still types normally";
            if (vk == 0x50 || vk == 0x43 || (vk >= 0x31 && vk <= 0x35))
                return "P, C and 1–5 go with these keys for pause, camera and layouts";
            if (mods == (Ctrl | Alt) && vk == 0x44) return "Ctrl+Alt+D opens the dock with the keyboard";
            if (mods == (Ctrl | Alt) && vk == 0x2E) return "Windows keeps Ctrl+Alt+Delete for itself";
            return null;
        }

        public static string Format(uint mods, uint vk) { return Text(mods, vk); }

        /// <summary>Reads "Ctrl+Alt+R" (as written by <see cref="Text"/>, or by hand: "ctrl + shift + f9").</summary>
        public static bool Parse(string s, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(s)) return false;
            foreach (string raw in s.Split('+'))
            {
                string p = raw.Trim().ToLowerInvariant();
                if (p == "") continue;
                if (p == "ctrl" || p == "control") mods |= Ctrl;
                else if (p == "alt") mods |= Alt;
                else if (p == "shift") mods |= Shift;
                else if (p == "win" || p == "windows") mods |= Win;
                else if (p.Length == 1 && char.IsLetterOrDigit(p[0])) vk = char.ToUpperInvariant(p[0]);
                else if (p.Length >= 2 && p[0] == 'f') { int n; if (int.TryParse(p.Substring(1), out n) && n >= 1 && n <= 24) vk = (uint)(0x6F + n); }
                else
                {
                    switch (p)
                    {
                        case "space": vk = 0x20; break;
                        case "pause": vk = 0x13; break;
                        case "print screen": vk = 0x2C; break;
                        case "insert": vk = 0x2D; break;
                        case "home": vk = 0x24; break;
                        case "end": vk = 0x23; break;
                        case "page up": vk = 0x21; break;
                        case "page down": vk = 0x22; break;
                        default:
                            if (p.StartsWith("num ")) { int n; if (int.TryParse(p.Substring(4), out n) && n >= 0 && n <= 9) vk = (uint)(0x60 + n); }
                            else if (p.StartsWith("key ")) { uint n; if (uint.TryParse(p.Substring(4), out n) && n < 256) vk = n; }
                            break;
                    }
                }
            }
            return vk != 0 && Problem(mods, vk) == null;
        }
    }
}
