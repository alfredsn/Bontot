using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bontot
{
    /// <summary>One entry of an app's jump list: a task, a recent document or an app-provided item.</summary>
    internal class JumpItem
    {
        public string Title, Path, Args, WorkDir, IconPath, Sub, Tooltip;
        public int IconIndex;
        public bool IsDocument;      // a file/folder the app opened (launch it with the app)
    }

    internal class JumpCategory
    {
        public string Name;          // "Recent Folders", "Recent", "Frequent" or "Tasks"
        public bool IsTasks;
        public readonly List<JumpItem> Items = new List<JumpItem>();
    }

    /// <summary>
    /// Reads the taskbar jump list of an app from the user's own Recent folder:
    /// %APPDATA%\Microsoft\Windows\Recent\CustomDestinations\&lt;hash&gt;.customDestinations-ms holds the
    /// categories the app built itself (VS Code "Recent Folders", Edge "Top Sites", Tasks) and
    /// the shell's automatic Recent/Frequent lists come through IApplicationDocumentLists.
    /// The file name is the CRC-64 of the upper-cased AppUserModelID (UTF-16).
    /// </summary>
    internal static class JumpList
    {
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder f, int cch, IntPtr pfd, uint flags);
            void GetIDList(out IntPtr pidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetHotkey(out short k);
            void SetHotkey(short k);
            void GetShowCmd(out int c);
            void SetShowCmd(int c);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch, out int i);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int i);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, uint r);
            void Resolve(IntPtr hwnd, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPersistFile
        {
            void GetClassID(out Guid c);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string file, bool remember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
            void GetCurFile(out IntPtr file);
        }

        [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPersistStream
        {
            void GetClassID(out Guid c);
            [PreserveSig] int IsDirty();
            void Load(IStream s);
            void Save(IStream s, bool clear);
            void GetSizeMax(out long size);
        }

        [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IApplicationDocumentLists
        {
            void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int GetList(int type, uint count, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        }

        [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IObjectArray
        {
            void GetCount(out uint c);
            [PreserveSig] int GetAt(uint i, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem p);
            [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
            void GetAttributes(uint mask, out uint attrs);
            void Compare(IShellItem other, uint hint, out int order);
        }

        [DllImport("shlwapi.dll", EntryPoint = "SHCreateMemStream")] static extern IStream SHCreateMemStream(byte[] init, uint size);
        [DllImport("propsys.dll")] static extern int PropVariantToStringAlloc(ref PROPVARIANT pv, out IntPtr s);
        [DllImport("propsys.dll")] static extern int PropVariantToBoolean(ref PROPVARIANT pv, [MarshalAs(UnmanagedType.Bool)] out bool b);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, out IntPtr small, uint size);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static readonly Guid ClsidShellLink = new Guid("00021401-0000-0000-C000-000000000046");
        static readonly Guid ClsidDocLists = new Guid("86bec222-30f2-47e0-9f25-60d11cd75c28");
        static readonly Guid FmtAppUserModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        static readonly Guid FmtSummary = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9");
        static readonly Guid FmtLink = new Guid("436F2667-14E2-4FEB-B30A-146C53B5B674");
        const uint SIGDN_NORMALDISPLAY = 0, SIGDN_FILESYSPATH = 0x80058000, SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;

        static readonly string RecentDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent");
        static readonly Dictionary<string, ImageSource> iconCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        // Known folders the shell substitutes in an exe path when it derives the default AppID (no explicit AppUserModelID).
        static readonly KeyValuePair<string, Environment.SpecialFolder>[] KnownFolders =
        {
            new KeyValuePair<string, Environment.SpecialFolder>("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles),
            new KeyValuePair<string, Environment.SpecialFolder>("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86),
            new KeyValuePair<string, Environment.SpecialFolder>("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", Environment.SpecialFolder.System),
            new KeyValuePair<string, Environment.SpecialFolder>("{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}", Environment.SpecialFolder.SystemX86),
            new KeyValuePair<string, Environment.SpecialFolder>("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", Environment.SpecialFolder.Windows),
            new KeyValuePair<string, Environment.SpecialFolder>("{62AB5D82-FDC1-4DC3-A9DD-070D1D495D97}", Environment.SpecialFolder.CommonApplicationData)
        };

        /// <summary>Jump-list file name for an AppUserModelID: CRC-64 (ECMA, reflected) of the upper-cased UTF-16 id.</summary>
        public static string Hash(string appId)
        {
            ulong c = ulong.MaxValue;
            foreach (byte b in Encoding.Unicode.GetBytes(appId.ToUpperInvariant()))
            {
                c ^= b;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x92C64265D32139A4UL : c >> 1;
            }
            return c.ToString("x");
        }

        /// <summary>The AppIDs the shell may have used for an exe without an explicit AppUserModelID.</summary>
        public static IEnumerable<string> IdsForExe(string exe)
        {
            if (string.IsNullOrEmpty(exe)) yield break;
            yield return exe;
            foreach (var kf in KnownFolders)
            {
                string root;
                try { root = Environment.GetFolderPath(kf.Value); } catch (Exception) { continue; }
                if (string.IsNullOrEmpty(root)) continue;
                if (!root.EndsWith("\\")) root += "\\";
                if (exe.StartsWith(root, StringComparison.OrdinalIgnoreCase)) yield return kf.Key + "\\" + exe.Substring(root.Length);
            }
        }

        /// <summary>Reads the categories for the first AppID that has data. perCategory caps every list,
        /// budget caps the total so the menu stays on screen.</summary>
        public static List<JumpCategory> Read(IEnumerable<string> appIds, int perCategory, int budget)
        {
            var result = new List<JumpCategory>();
            if (perCategory <= 0) return result;
            var ids = new List<string>();
            foreach (var id in appIds)
            {
                if (string.IsNullOrEmpty(id)) continue;
                bool dup = false;
                foreach (var x in ids) if (string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (!dup) ids.Add(id);
            }
            if (ids.Count == 0) return result;

            // newest custom file among the candidates wins (Edge keeps one per profile)
            string best = null, bestId = null;
            DateTime bestTime = DateTime.MinValue;
            string customDir = Path.Combine(RecentDir, "CustomDestinations");
            foreach (var id in ids)
            {
                string f = Path.Combine(customDir, Hash(id) + ".customDestinations-ms");
                if (!File.Exists(f)) continue;
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (t > bestTime) { bestTime = t; best = f; bestId = id; }
            }

            var known = new List<int>();
            JumpCategory tasks = null;
            if (best != null)
            {
                try { ParseCustom(best, result, known, out tasks); }
                catch (Exception ex) { Program.Log("Jump list " + Path.GetFileName(best) + ": " + ex.Message); }
            }
            else known.Add(2);   // nothing custom: the shell's own Recent list

            foreach (int k in known)
            {
                int type = k == 1 ? 1 : 0;   // ADLT_FREQUENT : ADLT_RECENT
                string name = k == 1 ? "Frequent" : "Recent";
                foreach (var id in bestId != null ? new List<string> { bestId } : ids)
                {
                    JumpCategory c = null;
                    try { c = ReadAutomatic(id, type, name, perCategory); }
                    catch (Exception ex) { Program.Log("Automatic list for " + id + ": " + ex.Message); }
                    if (c != null && c.Items.Count > 0) { result.Add(c); break; }
                }
            }
            if (tasks != null && tasks.Items.Count > 0) result.Add(tasks);

            // caps: tasks are short already; recent lists share the budget
            foreach (var c in result)
            {
                int cap = Math.Min(c.IsTasks ? Math.Max(perCategory, 8) : perCategory, Math.Max(2, budget));
                if (c.Items.Count > cap) c.Items.RemoveRange(cap, c.Items.Count - cap);
                budget -= c.Items.Count;
            }
            result.RemoveAll(c => c.Items.Count == 0);
            return result;
        }

        static void ParseCustom(string file, List<JumpCategory> result, List<int> known, out JumpCategory tasks)
        {
            tasks = null;
            byte[] d = File.ReadAllBytes(file);
            if (d.Length < 12) return;
            int cats = BitConverter.ToInt32(d, 4), pos = 12;
            for (int c = 0; c < cats && pos + 4 <= d.Length; c++)
            {
                int type = BitConverter.ToInt32(d, pos); pos += 4;
                int count = 0;
                JumpCategory cat = null;
                if (type == 0)
                {
                    int n = BitConverter.ToUInt16(d, pos); pos += 2;
                    string name = Encoding.Unicode.GetString(d, pos, n * 2); pos += n * 2;
                    count = BitConverter.ToInt32(d, pos); pos += 4;
                    cat = new JumpCategory { Name = name.StartsWith("@") ? "Recent" : name };   // "@{pkg?ms-resource:...}" = unresolved resource
                    result.Add(cat);
                }
                else if (type == 1) { known.Add(BitConverter.ToInt32(d, pos)); pos += 4; }
                else if (type == 2)
                {
                    count = BitConverter.ToInt32(d, pos); pos += 4;
                    cat = tasks = new JumpCategory { Name = "Tasks", IsTasks = true };
                }
                else return;
                for (int i = 0; i < count && pos + 16 <= d.Length; i++)
                {
                    var gb = new byte[16];
                    Buffer.BlockCopy(d, pos, gb, 0, 16);
                    if (new Guid(gb) != ClsidShellLink) return;
                    pos += 16;
                    object link = Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellLink));
                    try
                    {
                        var rest = new byte[d.Length - pos];
                        Buffer.BlockCopy(d, pos, rest, 0, rest.Length);
                        IStream s = SHCreateMemStream(rest, (uint)rest.Length);
                        ((IPersistStream)link).Load(s);
                        IntPtr np = Marshal.AllocHGlobal(8);
                        s.Seek(0, 1, np);
                        pos += (int)Marshal.ReadInt64(np);
                        Marshal.FreeHGlobal(np);
                        Marshal.ReleaseComObject(s);
                        JumpItem it = FromLink(link);
                        if (it != null && cat != null) cat.Items.Add(it);
                    }
                    finally { Marshal.ReleaseComObject(link); }
                }
                pos += 4;   // category footer 0xBABFFBAB
            }
        }

        static JumpCategory ReadAutomatic(string appId, int type, string name, int max)
        {
            var dl = (IApplicationDocumentLists)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidDocLists));
            try
            {
                dl.SetAppID(appId);
                Guid iidArray = typeof(IObjectArray).GUID;
                object arr;
                if (dl.GetList(type, (uint)max, ref iidArray, out arr) != 0 || arr == null) return null;
                var a = (IObjectArray)arr;
                uint n;
                a.GetCount(out n);
                var cat = new JumpCategory { Name = name };
                Guid iidItem = typeof(IShellItem).GUID, iidLink = typeof(IShellLinkW).GUID;
                for (uint i = 0; i < n; i++)
                {
                    object o;
                    if (a.GetAt(i, ref iidItem, out o) == 0 && o != null)
                    {
                        var si = (IShellItem)o;
                        string disp = Name(si, SIGDN_NORMALDISPLAY), path = Name(si, SIGDN_FILESYSPATH) ?? Name(si, SIGDN_DESKTOPABSOLUTEPARSING);
                        Marshal.ReleaseComObject(o);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.IndexOf(":\\") == 1 && !File.Exists(path) && !Directory.Exists(path)) continue;   // deleted or on an unplugged drive
                        var it = new JumpItem { Title = string.IsNullOrEmpty(disp) ? Path.GetFileName(path) : disp, Path = path, IconPath = path, IsDocument = true, Tooltip = path };
                        try { it.Sub = Path.GetDirectoryName(path); } catch (Exception) { }
                        cat.Items.Add(it);
                    }
                    else if (a.GetAt(i, ref iidLink, out o) == 0 && o != null)
                    {
                        try { var it = FromLink(o); if (it != null) cat.Items.Add(it); }
                        finally { Marshal.ReleaseComObject(o); }
                    }
                }
                Marshal.ReleaseComObject(arr);
                return cat;
            }
            finally { Marshal.ReleaseComObject(dl); }
        }

        static string Name(IShellItem si, uint sigdn)
        {
            IntPtr p;
            if (si.GetDisplayName(sigdn, out p) != 0 || p == IntPtr.Zero) return null;
            string s = Marshal.PtrToStringUni(p);
            Marshal.FreeCoTaskMem(p);
            return s;
        }

        static string Prop(object link, Guid fmt, uint pid)
        {
            var ps = link as IPropertyStore;
            if (ps == null) return null;
            var key = new PROPERTYKEY { fmtid = fmt, pid = pid };
            PROPVARIANT pv;
            if (ps.GetValue(ref key, out pv) != 0) return null;
            string s = null;
            try
            {
                if (pv.vt != 0 && pv.vt != 1)   // VT_EMPTY / VT_NULL
                {
                    IntPtr p;
                    if (PropVariantToStringAlloc(ref pv, out p) == 0 && p != IntPtr.Zero) { s = Marshal.PtrToStringUni(p); Marshal.FreeCoTaskMem(p); }
                }
            }
            finally { Native.PropVariantClear(ref pv); }
            return string.IsNullOrEmpty(s) ? null : s;
        }

        static bool IsSeparator(object link)
        {
            var ps = link as IPropertyStore;
            if (ps == null) return false;
            var key = new PROPERTYKEY { fmtid = FmtAppUserModel, pid = 6 };   // System.AppUserModel.IsDestListSeparator
            PROPVARIANT pv;
            if (ps.GetValue(ref key, out pv) != 0) return false;
            bool b;
            bool ok = PropVariantToBoolean(ref pv, out b) == 0 && b;
            Native.PropVariantClear(ref pv);
            return ok;
        }

        static string Str(Action<StringBuilder> f)
        {
            var sb = new StringBuilder(2048);
            f(sb);
            return sb.ToString();
        }

        static JumpItem FromLink(object o)
        {
            if (IsSeparator(o)) return null;
            var l = (IShellLinkW)o;
            var it = new JumpItem();
            it.Path = Str(sb => l.GetPath(sb, sb.Capacity, IntPtr.Zero, 0));
            it.Args = Str(sb => l.GetArguments(sb, sb.Capacity));
            it.WorkDir = Str(sb => l.GetWorkingDirectory(sb, sb.Capacity));
            string desc = Str(sb => l.GetDescription(sb, sb.Capacity));
            int idx = 0;
            it.IconPath = Str(sb => l.GetIconLocation(sb, sb.Capacity, out idx));
            it.IconIndex = idx;
            if (it.Args.Length == 0) it.Args = Prop(o, FmtLink, 100) ?? Prop(o, FmtAppUserModel, 20) ?? "";   // System.Link.Arguments / ActivationContext
            it.Title = Prop(o, FmtSummary, 2) ?? Prop(o, FmtAppUserModel, 27);                                  // System.Title / dest-list title
            if (string.IsNullOrEmpty(it.Title))
            {
                if (desc.Length > 0 && desc.IndexOf(":\\") < 0) it.Title = desc;
                else if (it.Path.Length > 0) it.Title = Path.GetFileNameWithoutExtension(it.Path);
                else it.Title = it.Args;
            }
            if (string.IsNullOrEmpty(it.Title) || (it.Path.Length == 0 && it.Args.Length == 0)) return null;
            if (desc.Length > 0 && desc != it.Title)
            {
                it.Tooltip = desc;
                if (desc.IndexOf(":\\") == 1 || desc.StartsWith("\\\\"))
                {
                    try { it.Sub = Path.GetDirectoryName(desc); } catch (Exception) { }
                }
            }
            if (it.IconPath.Length == 0) it.IconPath = it.Path;
            return it;
        }

        /// <summary>16-DIP icon for a menu row (icons are cached per source).</summary>
        public static ImageSource Icon(JumpItem it)
        {
            string key = (it.IsDocument ? "doc|" : "ico|") + it.IconPath + "|" + it.IconIndex;
            ImageSource img;
            if (iconCache.TryGetValue(key, out img)) return img;
            img = null;
            try
            {
                if (it.IsDocument) img = ShellInfo.Icon(it.IconPath, 32);
                else if (!string.IsNullOrEmpty(it.IconPath))
                {
                    string file = Environment.ExpandEnvironmentVariables(it.IconPath);
                    IntPtr large, small;
                    if (SHDefExtractIcon(file, it.IconIndex, 0, out large, out small, 32) == 0 && large != IntPtr.Zero)
                    {
                        try
                        {
                            var bs = Imaging.CreateBitmapSourceFromHIcon(large, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            bs.Freeze();
                            img = bs;
                        }
                        finally { DestroyIcon(large); if (small != IntPtr.Zero) DestroyIcon(small); }
                    }
                    if (img == null && File.Exists(file)) img = ShellInfo.Icon(file, 32);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            iconCache[key] = img;
            return img;
        }

        /// <summary>Target exe of a .lnk file (for pinning shortcuts).</summary>
        public static string ResolveShortcut(string lnk)
        {
            string args;
            return ResolveShortcut(lnk, out args);
        }

        /// <summary>Target exe and command-line arguments of a .lnk file.</summary>
        public static string ResolveShortcut(string lnk, out string args)
        {
            args = "";
            object link = Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellLink));
            try
            {
                ((IPersistFile)link).Load(lnk, 0);
                var l = (IShellLinkW)link;
                string p = Str(sb => l.GetPath(sb, sb.Capacity, IntPtr.Zero, 0));
                try { args = Str(sb => l.GetArguments(sb, sb.Capacity)); } catch (Exception) { }
                return p.Length > 0 ? Environment.ExpandEnvironmentVariables(p) : null;
            }
            finally { Marshal.ReleaseComObject(link); }
        }
    }
}
