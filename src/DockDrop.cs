using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Bontot
{
    /// <summary>Files and folders dropped on the dock, like on the macOS Dock:
    /// on an app = open them with that app; on a stack (Downloads or a folder) = move them there;
    /// on the Recycle Bin = delete them; on File Explorer / Terminal = open the folder there;
    /// anywhere else = add a folder as a stack, pin an app (.exe/.lnk).
    ///
    /// Uses the classic WM_DROPFILES protocol instead of OLE: OLE drag and drop does not cross integrity levels,
    /// and in admin mode the dock runs elevated while File Explorer does not. With WS_EX_ACCEPTFILES and the three
    /// messages let through the UIPI filter, Windows delivers drops from any app.</summary>
    internal partial class DockWindow
    {
        const int WM_DROPFILES = 0x0233, WM_COPYDATA_MSG = 0x004A, WM_COPYGLOBALDATA = 0x0049;
        const int DropMaxOpen = 12;   // never start an app with hundreds of files by accident

        [DllImport("shell32.dll")] static extern void DragAcceptFiles(IntPtr hwnd, bool accept);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint DragQueryFile(IntPtr drop, uint i, StringBuilder file, uint len);
        [DllImport("shell32.dll")] static extern void DragFinish(IntPtr drop);
        [DllImport("ole32.dll")] static extern int RevokeDragDrop(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr info);

        void SetupDrop()
        {
            try
            {
                RevokeDragDrop(hwnd);   // an OLE drop target (if WPF registered one) would hide the WM_DROPFILES path
                DragAcceptFiles(hwnd, true);
                if (Elevation.IsElevated)
                    foreach (uint m in new uint[] { WM_DROPFILES, WM_COPYDATA_MSG, WM_COPYGLOBALDATA })
                        if (!ChangeWindowMessageFilterEx(hwnd, m, 1 /* MSGFLT_ALLOW */, IntPtr.Zero))
                            Program.Log("Drop: ChangeWindowMessageFilterEx(" + m + ") failed, error " + Marshal.GetLastWin32Error());
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        /// <summary>WM_DROPFILES: read the list (the handle is only valid now), act on it after the message.</summary>
        void OnDropFiles(IntPtr drop)
        {
            var files = new List<string>();
            try
            {
                uint n = DragQueryFile(drop, 0xFFFFFFFF, null, 0);
                for (uint i = 0; i < n && i < 500; i++)
                {
                    uint len = DragQueryFile(drop, i, null, 0);
                    var sb = new StringBuilder((int)len + 1);
                    if (DragQueryFile(drop, i, sb, len + 1) > 0) files.Add(sb.ToString());
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            finally { DragFinish(drop); }
            POINT p;
            Native.GetCursorPos(out p);
            bool copy = Down(Native.VK_CONTROL), move = Down(Native.VK_SHIFT);
            if (files.Count > 0)
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    try { Dropped(files, p, copy, move); }
                    catch (Exception ex) { Program.Log(ex); }
                }));
        }

        /// <summary>The tile under a screen point, or null (a gap, the ends of the dock).</summary>
        Tile TileAt(POINT p)
        {
            if (!OnMonitor(p)) return null;
            double u, v;
            ToDock(p, out u, out v);
            if (!InZone(u, v)) return null;
            for (int i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                if (t.IsSep) continue;
                if (Math.Abs(t.Rest - u) <= Math.Max(S * 0.6, (t.Box.Width > 0 ? (Horizontal ? t.Box.Width : t.Box.Height) / 2 : 0))) return t;
            }
            return null;
        }

        void Dropped(List<string> files, POINT p, bool copy, bool move)
        {
            if (fullscreen) return;
            Tile t = TileAt(p);
            int at = t != null ? tiles.IndexOf(t) : -1;
            string what = files.Count == 1 ? Shorten(Path.GetFileName(files[0].TrimEnd('\\')), 34) : Plural(files.Count, "item");
            if (t != null && t.Kind == "app") { DropOnApp(t, files, what); return; }
            if (t != null)
            {
                switch (t.Id)
                {
                    case "downloads":
                    case "folder":
                        DropIntoFolder(StackDir(t), files, copy, move, t, what);
                        return;
                    case "recycle":
                        FileOp(FO_DELETE, files, null, delegate { UpdateStatus(true); });
                        ShowHint(what, "Moving to the Recycle Bin…", 1800, at);
                        return;
                    case "explorer":
                        foreach (var f in Take(files)) ShellOpen(Directory.Exists(f) ? f : Path.GetDirectoryName(f), null);
                        return;
                    case "terminal":
                        {
                            string dir = Directory.Exists(files[0]) ? files[0] : Path.GetDirectoryName(files[0]);
                            Open("wt.exe", "-d \"" + dir.TrimEnd('\\') + (dir.EndsWith("\\") ? "\\\\" : "") + "\"", dir, t, null);
                            ShowHint("Terminal", "Opening in " + Shorten(dir, 40), 1800, at);
                            return;
                        }
                }
            }
            // a gap or a built-in item: folders become stacks, apps become pins
            int added = 0, skipped = 0;
            string last = null;
            foreach (var f in files)
            {
                if (Directory.Exists(f)) { AddStack(f); added++; last = f; continue; }
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext == ".exe" || ext == ".lnk")
                {
                    string error;
                    Pin pin = Pin.FromFile(f, out error);
                    if (pin == null) { ShowHint(Path.GetFileNameWithoutExtension(f), error, 4500, at); return; }
                    int index;
                    bool fresh = Config.AddPin(pin, out index);
                    PinsChanged();
                    if (settings != null) settings.SyncFromConfig();
                    ShowHint(pin.Name, fresh ? "Pinned to " + Program.Title : "Already pinned", 2600, -1);
                    added++;
                    continue;
                }
                skipped++;
            }
            if (added == 0 && skipped > 0)
                ShowHint(what, "Drop files on an app to open them with it, or on a stack to move them there", 4200, at);
        }

        static IEnumerable<string> Take(List<string> files)
        {
            for (int i = 0; i < files.Count && i < DropMaxOpen; i++) yield return files[i];
        }

        /// <summary>Opens the files with the app (never with admin rights; see Launcher).</summary>
        void DropOnApp(Tile t, List<string> files, string what)
        {
            int at = tiles.IndexOf(t);
            string exe = AppExe(t);
            if (exe == null)
            {
                ShowHint(t.Name, "This app can't be given files from the dock. Open them from inside the app.", 4000, at);
                return;
            }
            var args = new StringBuilder();
            foreach (var f in Take(files))
            {
                if (args.Length > 0) args.Append(' ');
                string a = f.EndsWith("\\") ? f + "\\" : f;   // "C:\" would escape its closing quote
                args.Append('"').Append(a).Append('"');
            }
            Open(exe, args.ToString(), Path.GetDirectoryName(files[0].TrimEnd('\\')), t, t.Windows.Count == 0 ? t : null);
            ShowHint(t.Name, "Opening " + what + (files.Count > DropMaxOpen ? " (first " + DropMaxOpen + ")" : ""), 2000, at);
        }

        /// <summary>The program file behind an app tile, for passing files to it. Null for Store apps, which take
        /// no command line.</summary>
        static string AppExe(Tile t)
        {
            foreach (var w in t.Windows)
                if (!string.IsNullOrEmpty(w.ExePath) && w.Aumid == null && File.Exists(w.ExePath)) return w.ExePath;
            string launch = t.Pin != null ? t.Pin.LaunchTarget : t.LaunchPath;
            if (!string.IsNullOrEmpty(launch))
            {
                if (launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(launch)) return launch;
                if (launch.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(launch))
                {
                    string args;
                    string target = JumpList.ResolveShortcut(launch, out args);
                    // a Squirrel shortcut (Update.exe --processStart) would start the updater, not the app
                    if (target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target)
                        && !Path.GetFileName(target).Equals("update.exe", StringComparison.OrdinalIgnoreCase)) return target;
                }
            }
            // "exe:msedge.exe": Windows finds the program by name (App Paths), as Run (Win+R) does
            if (t.Key != null && t.Key.StartsWith("exe:") && t.Key.EndsWith(".exe")) return t.Key.Substring(4);
            return null;
        }

        /// <summary>Into a stack's folder: moved on the same drive, copied to another (as File Explorer does);
        /// Ctrl copies, Shift moves. Windows shows its own progress and "replace or skip" questions.</summary>
        void DropIntoFolder(string dir, List<string> files, bool copy, bool move, Tile t, string what)
        {
            int at = tiles.IndexOf(t);
            if (!Directory.Exists(dir)) { ShowHint(t.Name, "The folder is gone: " + dir, 4000, at); return; }
            var list = new List<string>();
            foreach (var f in files)
            {
                string parent = Path.GetDirectoryName(f.TrimEnd('\\'));
                if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) continue;   // already there
                if (string.Equals(f.TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase)) continue;   // the folder itself
                list.Add(f);
            }
            if (list.Count == 0) { ShowHint(t.Name, "Already in this folder", 2200, at); return; }
            bool sameDrive = string.Equals(Path.GetPathRoot(list[0]), Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase);
            bool doMove = move || (!copy && sameDrive);
            FileOp(doMove ? FO_MOVE : FO_COPY, list, dir, null);
            ShowHint(t.Name, (doMove ? "Moving " : "Copying ") + what + " here", 2000, at);
        }

        // ---------- the Windows file operation (progress, conflicts, undo) on its own thread ----------

        const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
        const ushort FOF_ALLOWUNDO = 0x40;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT64
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom, pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        // 32-bit Windows declares the structure byte-packed
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        struct SHFILEOPSTRUCT32
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom, pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")] static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 op);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")] static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 op);

        void FileOp(uint func, List<string> files, string to, Action done)
        {
            string from = string.Join("\0", files) + "\0";   // double-null-terminated list (the marshaller adds the last null)
            string dest = to == null ? null : to + "\0";
            var th = new Thread(delegate()
            {
                int r;
                try
                {
                    if (IntPtr.Size == 8)
                    {
                        var op = new SHFILEOPSTRUCT64 { wFunc = func, pFrom = from, pTo = dest, fFlags = FOF_ALLOWUNDO };
                        r = SHFileOperation64(ref op);
                    }
                    else
                    {
                        var op = new SHFILEOPSTRUCT32 { wFunc = func, pFrom = from, pTo = dest, fFlags = FOF_ALLOWUNDO };
                        r = SHFileOperation32(ref op);
                    }
                    if (r != 0 && r != 0x4C7 /* cancelled */) Program.Log("Drop: file operation " + func + " failed, code 0x" + r.ToString("X"));
                }
                catch (Exception ex) { Program.Log(ex); }
                if (done != null) Dispatcher.BeginInvoke(done);
            }) { IsBackground = true, Name = "Bontot.FileOp" };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }
    }
}
