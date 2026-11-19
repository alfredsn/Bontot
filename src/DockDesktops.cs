using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Bontot
{
    /// <summary>The virtual desktops as File Explorer keeps them in the registry: their order, which one is in use,
    /// and the names given in Task View. (Windows has no public API for this; the registry is what Explorer itself
    /// writes and is stable across Windows 10 and 11.)</summary>
    internal static class VirtualDesktops
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

        /// <summary>False when it can't be read (no desktops made yet: Windows writes the key on first use).</summary>
        public static bool Read(out List<Guid> ids, out int current)
        {
            ids = new List<Guid>();
            current = -1;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return false;
                    var all = k.GetValue("VirtualDesktopIDs") as byte[];
                    if (all == null || all.Length < 16) return false;
                    for (int i = 0; i + 16 <= all.Length; i += 16)
                    {
                        var b = new byte[16];
                        Array.Copy(all, i, b, 0, 16);
                        ids.Add(new Guid(b));
                    }
                    var cur = k.GetValue("CurrentVirtualDesktop") as byte[];
                    if (cur != null && cur.Length == 16) current = ids.IndexOf(new Guid(cur));
                    return true;
                }
            }
            catch (Exception ex) { Program.Log(ex); return false; }
        }

        /// <summary>The name from Task View, else "Desktop n" (what Windows shows for an unnamed one).</summary>
        public static string Name(Guid id, int index)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(KeyPath + @"\Desktops\" + id.ToString("B").ToUpperInvariant()))
                {
                    string n = k != null ? k.GetValue("Name") as string : null;
                    if (!string.IsNullOrWhiteSpace(n)) return n.Trim();
                }
            }
            catch (Exception) { }
            return "Desktop " + (index + 1);
        }
    }

    /// <summary>The Desktops item: which virtual desktop is in use (its number), click for Task View,
    /// right-click to jump to another desktop, make a new one or close this one. It shows while there are two or more.</summary>
    internal partial class DockWindow
    {
        const byte VK_TAB = 0x09, VK_LEFT = 0x25, VK_RIGHT = 0x27, VK_D = 0x44, VK_F4 = 0x73;
        Tile deskTile;
        TextBlock deskNum;
        int deskCount, deskIndex = -1;
        DateTime deskReadAt = DateTime.MinValue;

        bool DesktopsWanted { get { return Config.ShowDesktops && deskCount >= 2; } }

        /// <summary>Re-reads the desktops (cheap: two registry values); rebuilds the dock when the item comes or goes.</summary>
        void UpdateDesktops(bool full)
        {
            if (!full && (DateTime.UtcNow - deskReadAt).TotalMilliseconds < 400) return;
            deskReadAt = DateTime.UtcNow;
            List<Guid> ids;
            int cur;
            if (!VirtualDesktops.Read(out ids, out cur)) { ids = new List<Guid>(); cur = -1; }
            bool wasWanted = DesktopsWanted;
            deskCount = ids.Count;
            if (cur != deskIndex) { deskIndex = cur; tipKey = null; }
            if (DesktopsWanted != wasWanted) { tileSig = null; Refresh(true); return; }
            if (deskNum != null) deskNum.Text = deskIndex >= 0 ? (deskIndex + 1).ToString() : "?";
        }

        Tile DesktopsTile()
        {
            Tile t = Builtin("desktops", "Desktops");
            if (deskNum == null || !ReferenceEquals(deskNum.Tag, t))
            {
                // the number of the desktop in use, in a small accent pill at the corner
                deskNum = new TextBlock
                {
                    Foreground = Brushes.White, FontSize = Math.Round(S * 0.3), FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Tag = t
                };
                var pill = new Border
                {
                    Child = deskNum, MinWidth = Math.Round(S * 0.42), Height = Math.Round(S * 0.42), CornerRadius = new CornerRadius(S * 0.21),
                    Background = accentBrush, BorderBrush = Hex(0xCC10152A), BorderThickness = new Thickness(1.2), Padding = new Thickness(2, 0, 2, 0),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -2, -2),
                    IsHitTestVisible = false
                };
                ((Grid)t.Root).Children.Add(pill);
            }
            deskNum.Text = deskIndex >= 0 ? (deskIndex + 1).ToString() : "?";
            deskTile = t;
            return t;
        }

        string DesktopsTip()
        {
            List<Guid> ids;
            int cur;
            if (!VirtualDesktops.Read(out ids, out cur) || cur < 0) return "Click for Task view";
            return VirtualDesktops.Name(ids[cur], cur) + " of " + ids.Count + " · click for Task view";
        }

        void DesktopsMenu(ContextMenu m)
        {
            List<Guid> ids;
            int cur;
            VirtualDesktops.Read(out ids, out cur);
            for (int i = 0; i < ids.Count; i++)
            {
                int target = i;
                var mi = Item(m, VirtualDesktops.Name(ids[i], i), i < 9 && cur >= 0 && Math.Abs(i - cur) == 1 ? (i > cur ? "Ctrl+Win+→" : "Ctrl+Win+←") : null,
                    i == cur ? null : (Action)delegate { SwitchDesktop(target); });
                if (i == cur) { mi.IsEnabled = true; mi.IsChecked = true; mi.StaysOpenOnClick = true; }
            }
            if (ids.Count > 0) m.Items.Add(new Separator());
            Item(m, "New desktop", "Ctrl+Win+D", delegate { Keys.Combo(Native.VK_CONTROL, Native.VK_LWIN, VK_D); });
            Item(m, "Close this desktop", "Ctrl+Win+F4", ids.Count > 1 ? (Action)delegate { Keys.Combo(Native.VK_CONTROL, Native.VK_LWIN, VK_F4); } : null);
            Item(m, "Task view", "Win+Tab", delegate { Keys.Combo(Native.VK_LWIN, VK_TAB); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowDesktops = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        /// <summary>Goes to desktop <paramref name="target"/> the way the keyboard does (Ctrl+Win+arrow, once per step),
        /// so Windows plays its own slide and moves focus as usual.</summary>
        void SwitchDesktop(int target)
        {
            List<Guid> ids;
            int cur;
            if (!VirtualDesktops.Read(out ids, out cur) || cur < 0 || target < 0 || target >= ids.Count || target == cur) return;
            byte arrow = target > cur ? VK_RIGHT : VK_LEFT;
            for (int i = Math.Abs(target - cur); i > 0; i--) Keys.Combo(Native.VK_CONTROL, Native.VK_LWIN, arrow);
            deskReadAt = DateTime.MinValue;
        }
    }
}
