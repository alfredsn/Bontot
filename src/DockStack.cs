using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Bontot
{
    internal sealed class StackEntry
    {
        public string Path, Name;
        public bool IsDir;
        public long Size;
        public DateTime When;   // when it landed in the folder (creation time), UTC
    }

    /// <summary>The user's Downloads folder (follows a moved/redirected folder) and its newest entries.</summary>
    internal static class DownloadsFolder
    {
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
        static readonly Guid FolderDownloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        static readonly HashSet<string> partial = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".crdownload", ".part", ".partial", ".download", ".tmp", ".opdownload", ".!ut", ".aria2" };

        static string path;
        static readonly Dictionary<string, List<StackEntry>> cache = new Dictionary<string, List<StackEntry>>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, DateTime> cacheAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        public static string LastError { get; private set; }

        public static string Path
        {
            get
            {
                if (path != null) return path;
                try
                {
                    Guid id = FolderDownloads;
                    IntPtr p;
                    if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out p) == 0 && p != IntPtr.Zero)
                    {
                        path = Marshal.PtrToStringUni(p);
                        Marshal.FreeCoTaskMem(p);
                    }
                }
                catch (Exception ex) { Program.Log(ex); }
                if (string.IsNullOrEmpty(path)) path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                return path;
            }
        }

        /// <summary>Newest first. fresh = false may reuse a listing up to 3 s old (tooltips).</summary>
        public static List<StackEntry> Newest(int max, bool fresh) { return Newest(Path, max, fresh); }

        /// <summary>The newest entries of any folder (folder stacks), newest first.</summary>
        public static List<StackEntry> Newest(string dir, int max, bool fresh)
        {
            List<StackEntry> hit;
            DateTime at;
            if (!fresh && cache.TryGetValue(dir, out hit) && cacheAt.TryGetValue(dir, out at) && (DateTime.UtcNow - at).TotalSeconds < 3)
                return hit.GetRange(0, Math.Min(max, hit.Count));
            var all = new List<StackEntry>();
            LastError = null;
            try
            {
                foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        bool isDir = (fi.Attributes & FileAttributes.Directory) != 0;
                        if (!isDir && (partial.Contains(fi.Extension) || fi.Name.StartsWith("~$") || fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))) continue;
                        all.Add(new StackEntry { Path = fi.FullName, Name = fi.Name, IsDir = isDir, Size = isDir ? -1 : ((FileInfo)fi).Length, When = fi.CreationTimeUtc });
                    }
                    catch (Exception) { }   // a single unreadable entry must not hide the rest
                }
            }
            catch (Exception ex) { LastError = ex.Message; }
            all.Sort((a, b) => b.When.CompareTo(a.When));
            if (all.Count > 60) all.RemoveRange(60, all.Count - 60);
            if (cache.Count > 16) { cache.Clear(); cacheAt.Clear(); }
            cache[dir] = all;
            cacheAt[dir] = DateTime.UtcNow;
            return all.GetRange(0, Math.Min(max, all.Count));
        }

        public static string Ago(DateTime utc)
        {
            TimeSpan d = DateTime.UtcNow - utc;
            if (d.TotalSeconds < 60) return "just now";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min ago";
            if (d.TotalHours < 24) return DockWindow.Plural((int)d.TotalHours, "hour") + " ago";
            if (d.TotalDays < 7) return DockWindow.Plural((int)d.TotalDays, "day") + " ago";
            return utc.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        }

        public static string Size(long b)
        {
            if (b < 0) return "Folder";
            if (b < 1024) return b + " bytes";
            double v = b;
            string[] u = { "KB", "MB", "GB", "TB" };
            int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
            return v.ToString(v < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " " + u[i];
        }
    }

    /// <summary>Shell thumbnails made on one background STA thread (video and PDF previews can take a while),
    /// delivered to the UI thread. Small LRU-ish cache keyed by path + size + last write.</summary>
    internal static class Thumbs
    {
        static readonly object gate = new object();
        static readonly Queue<KeyValuePair<string, Action<ImageSource>>> work = new Queue<KeyValuePair<string, Action<ImageSource>>>();
        static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        static Thread thread;
        static Dispatcher ui;
        const int Px = 96;

        static string Key(string p)
        {
            long t = 0;
            try { t = File.GetLastWriteTimeUtc(p).Ticks; } catch (Exception) { }
            return p + "|" + t;
        }

        public static void Request(string path, Action<ImageSource> done)
        {
            string key = Key(path);
            lock (gate)
            {
                ImageSource img;
                if (cache.TryGetValue(key, out img)) { done(img); return; }
                ui = Dispatcher.CurrentDispatcher;
                work.Enqueue(new KeyValuePair<string, Action<ImageSource>>(key, done));
                if (thread == null)
                {
                    thread = new Thread(Run) { IsBackground = true, Name = "Bontot.Thumbs", Priority = ThreadPriority.BelowNormal };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                }
                Monitor.Pulse(gate);
            }
        }

        /// <summary>Drops queued requests (the stack closed).</summary>
        public static void Cancel() { lock (gate) work.Clear(); }

        static void Run()
        {
            while (true)
            {
                KeyValuePair<string, Action<ImageSource>> job;
                lock (gate)
                {
                    while (work.Count == 0) Monitor.Wait(gate);
                    job = work.Dequeue();
                }
                ImageSource img = null;
                try { img = ShellInfo.Thumbnail(job.Key.Substring(0, job.Key.LastIndexOf('|')), Px); }
                catch (Exception ex) { Program.Log(ex); }
                lock (gate)
                {
                    if (cache.Count > 240) cache.Clear();
                    cache[job.Key] = img;
                }
                var d = ui;
                var cb = job.Value;
                if (d != null) d.BeginInvoke(new Action(delegate { try { cb(img); } catch (Exception ex) { Program.Log(ex); } }), DispatcherPriority.Background);
            }
        }
    }

    /// <summary>Stacks: a grid of a folder's newest files that opens from the dock, like a macOS stack.
    /// The Downloads item is one; any folder can be added as another (drop it on the dock, or "Add to Bontot" in File Explorer).</summary>
    internal partial class DockWindow
    {
        const int StackMax = 30, StackCols = 4;
        const double CellW = 96, CellH = 114;
        Popup stackPop;
        DateTime stackClosedAt = DateTime.MinValue;

        static Brush Hex(uint argb)
        {
            return Glyphs.Solid(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        }

        void ToggleStack(Tile t, bool keyboard)
        {
            if (stackPop != null && stackPop.IsOpen) { stackPop.IsOpen = false; return; }
            // the click that closed the stack (outside it, on this tile) must not open it again
            if (!keyboard && (DateTime.UtcNow - stackClosedAt).TotalMilliseconds < 350) return;
            ShowStack(t, keyboard);
        }

        void KeyboardStack(Tile t)
        {
            if (fullscreen) return;
            IntPtr fg = Native.GetForegroundWindow();
            Reveal();
            TakeForeground();
            focusReturn = IntPtr.Zero;
            prevFg = fg;
            kbMode = true;
            kbIndex = tiles.IndexOf(t);
            Focus();
            ShowStack(t, true);
        }

        void CloseStack() { if (stackPop != null) stackPop.IsOpen = false; }

        void ShowStack(Tile t, bool keyboard)
        {
            CloseTray();
            IntPtr before = kbMode ? prevFg : Native.GetForegroundWindow();
            string dir = StackDir(t);
            var entries = DownloadsFolder.Newest(dir, StackMax, true);
            var cells = new List<FrameworkElement>();
            Button open;
            var card = StackCard(t.Id == "folder" ? t.Name : "Downloads", dir, entries, DownloadsFolder.LastError, cells, out open);

            stackPop = new Popup
            {
                Child = card, AllowsTransparency = true, StaysOpen = false, PlacementTarget = t.Root, Focusable = false,
                PopupAnimation = PopupAnimation.None
            };
            // toward the middle of the screen, same gaps as the context menus
            switch (side)
            {
                case Side.Right: stackPop.Placement = PlacementMode.Left; stackPop.HorizontalOffset = 0; stackPop.VerticalOffset = -6; break;
                case Side.Top: stackPop.Placement = PlacementMode.Bottom; stackPop.HorizontalOffset = -6; stackPop.VerticalOffset = 12; break;
                case Side.Bottom: stackPop.Placement = PlacementMode.Top; stackPop.HorizontalOffset = -6; stackPop.VerticalOffset = 2; break;
                default: stackPop.Placement = PlacementMode.Right; stackPop.HorizontalOffset = 10; stackPop.VerticalOffset = -6; break;
            }

            menuActed = false;
            menuTile = tiles.IndexOf(t);
            ClosePreview();
            menuOpen = true;
            var pop = stackPop;
            pop.Closed += delegate
            {
                Thumbs.Cancel();
                stackClosedAt = DateTime.UtcNow;
                menuOpen = false;
                menuTile = -1;
                if (!menuActed && !kbMode && before != IntPtr.Zero && before != hwnd && Native.IsWindowVisible(before))
                    Native.SetForegroundWindow(before);
                StartAnim();
            };
            if (!kbMode) { focusReturn = before; Native.SetForegroundWindow(hwnd); }   // keyboard + click-away work in the stack
            pop.IsOpen = true;

            // open with a short scale + fade from the dock side (skipped with reduced motion)
            if (!reducedMotion)
            {
                var sc = new ScaleTransform(0.94, 0.94);
                card.RenderTransform = sc;
                card.RenderTransformOrigin = side == Side.Right ? new Point(1, 0) : side == Side.Bottom ? new Point(0, 1) : new Point(0, 0);
                card.Opacity = 0;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                Animate(sc, ScaleTransform.ScaleXProperty, 1, 170, ease, null);
                Animate(sc, ScaleTransform.ScaleYProperty, 1, 170, ease, null);
                Animate(card, OpacityProperty, 1, 120, null, null);
            }
            // keyboard users start on the newest file; mouse users get no focus ring but Esc and arrows still work
            if (keyboard) { if (cells.Count > 0) cells[0].Focus(); else open.Focus(); }
            else card.Focus();
            StartAnim();
        }

        /// <summary>The folder a stack tile shows.</summary>
        static string StackDir(Tile t) { return t.Id == "folder" ? t.LaunchPath : DownloadsFolder.Path; }

        /// <summary>The stack's card: header, grid of files (or an empty / error state) and the folder link.</summary>
        internal Border StackCard(string title, string dir, List<StackEntry> entries, string error, List<FrameworkElement> cells, out Button open)
        {
            Brush accent = Glyphs.Solid(Glyphs.Accent), ink = Hex(0xFFEEF2FF), dim = Hex(0xFF8A96B8);

            // ---- header ----
            var head = new DockPanel { Margin = new Thickness(6, 2, 6, 10) };
            var count = new TextBlock { Foreground = dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 1) };
            count.Text = entries.Count == 0 ? "" : entries.Count >= StackMax ? "Newest " + StackMax : Plural(entries.Count, "item");
            DockPanel.SetDock(count, System.Windows.Controls.Dock.Right);
            head.Children.Add(count);
            head.Children.Add(new TextBlock { Text = title, Foreground = ink, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 });

            // ---- footer: open the folder ----
            open = new Button { Content = "Open in File Explorer", Focusable = true, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 8, 0, 0) };
            open.Template = LinkTemplate(accent);
            open.Click += delegate { menuActed = true; CloseStack(); ShellOpen(dir, null); };

            // ---- body ----
            FrameworkElement body;
            bool downloads = string.Equals(dir, DownloadsFolder.Path, StringComparison.OrdinalIgnoreCase);
            if (error != null)
                body = EmptyState(Directory.Exists(dir) ? "Can't read " + title : title + " is gone", error, dim, ink);
            else if (entries.Count == 0)
                body = EmptyState(downloads ? "No downloads yet" : title + " is empty",
                    downloads ? "Files you download will show up here." : "Drop files on its icon in the dock to move them here.", dim, ink);
            else
            {
                var wrap = new WrapPanel { Width = StackCols * CellW, ItemWidth = CellW, ItemHeight = CellH };
                KeyboardNavigation.SetDirectionalNavigation(wrap, KeyboardNavigationMode.Contained);
                KeyboardNavigation.SetTabNavigation(wrap, KeyboardNavigationMode.Cycle);
                foreach (var e in entries)
                {
                    var cell = StackCell(e, ink, accent);
                    cells.Add(cell);
                    wrap.Children.Add(cell);
                }
                int rows = (entries.Count + StackCols - 1) / StackCols;
                double screenH = mon.Bottom > mon.Top ? (mon.Bottom - mon.Top) / dpi : SystemParameters.PrimaryScreenHeight;
                double screenRows = Math.Max(2, Math.Floor((screenH - 190) / CellH));
                var sv = new ScrollViewer
                {
                    Content = wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = Math.Min(Math.Min(rows, 4.0), screenRows) * CellH + (rows > 4 ? CellH * 0.35 : 0),   // a peek of the next row says "scroll"
                    Focusable = false, PanningMode = PanningMode.VerticalOnly
                };
                body = sv;
            }

            var panel = new DockPanel();
            DockPanel.SetDock(head, System.Windows.Controls.Dock.Top);
            DockPanel.SetDock(open, System.Windows.Controls.Dock.Bottom);
            panel.Children.Add(head);
            panel.Children.Add(open);
            panel.Children.Add(body);

            var card = new Border
            {
                Child = panel, Padding = new Thickness(10, 12, 10, 10), CornerRadius = new CornerRadius(14),
                Background = Hex(0xF5141A2E), BorderBrush = Hex(0x408FD3FF), BorderThickness = new Thickness(1),
                Margin = new Thickness(4, 2, 14, 16), MinWidth = 300,
                Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.6, Color = Colors.Black, RenderingBias = RenderingBias.Performance }
            };
            TextOptions.SetTextFormattingMode(card, TextFormattingMode.Display);
            card.Focusable = true;
            card.FocusVisualStyle = null;
            card.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; CloseStack(); return; }
                // first arrow press from the card itself (mouse-opened) lands on the newest file
                if (card.IsKeyboardFocused && cells.Count > 0 && (e.Key == Key.Down || e.Key == Key.Right || e.Key == Key.Up || e.Key == Key.Left || e.Key == Key.Tab))
                { e.Handled = true; cells[0].Focus(); }
            };

            return card;
        }

        static FrameworkElement EmptyState(string title, string sub, Brush dim, Brush ink)
        {
            var sp = new StackPanel { Width = 300, Margin = new Thickness(0, 14, 0, 14) };
            sp.Children.Add(new Image { Source = Glyphs.For("downloads", false), Width = 40, Height = 40, Opacity = 0.55, Margin = new Thickness(0, 0, 0, 10) });
            sp.Children.Add(new TextBlock { Text = title, Foreground = ink, FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = sub, Foreground = dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(16, 3, 16, 0) });
            return sp;
        }

        static ControlTemplate LinkTemplate(Brush accent)
        {
            var t = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border), "Bd");
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            bd.SetValue(Border.PaddingProperty, new Thickness(8, 5, 8, 5));
            bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var tx = new FrameworkElementFactory(typeof(TextBlock));
            tx.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
            tx.SetValue(TextBlock.ForegroundProperty, accent);
            tx.SetValue(TextBlock.FontSizeProperty, 12.0);
            bd.AppendChild(tx);
            t.VisualTree = bd;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Hex(0x1F8FD3FF), "Bd"));
            t.Triggers.Add(hover);
            var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BackgroundProperty, Hex(0x2E5CC8FF), "Bd"));
            t.Triggers.Add(focus);
            return t;
        }

        /// <summary>One file: thumbnail (loaded in the background) and a two-line name.
        /// Click opens it, right-click shows it in its folder, drag moves/copies it like a file in Explorer.</summary>
        FrameworkElement StackCell(StackEntry e, Brush ink, Brush accent)
        {
            var img = new Image { Width = 52, Height = 52, Stretch = Stretch.Uniform, Opacity = 0 };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            var name = new TextBlock
            {
                Text = e.Name, Foreground = ink, FontSize = 11, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 31, LineHeight = 15, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Margin = new Thickness(0, 6, 0, 0)
            };
            var sp = new StackPanel();
            sp.Children.Add(img);
            sp.Children.Add(name);
            var cell = new Border
            {
                Child = sp, CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 8, 6, 4), Margin = new Thickness(3),
                Background = Brushes.Transparent, BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent,
                Focusable = true, Cursor = Cursors.Hand, FocusVisualStyle = null,
                ToolTip = e.Name + "\n" + DownloadsFolder.Size(e.Size) + " · " + DownloadsFolder.Ago(e.When) + "\nClick to open · right-click to show in folder · drag to move"
            };
            ToolTipService.SetInitialShowDelay(cell, 650);
            Brush hover = Hex(0x1F8FD3FF);
            cell.MouseEnter += delegate { cell.Background = hover; };
            cell.MouseLeave += delegate { cell.Background = Brushes.Transparent; };
            cell.GotKeyboardFocus += delegate { cell.BorderBrush = accent; };
            cell.LostKeyboardFocus += delegate { cell.BorderBrush = Brushes.Transparent; };

            Thumbs.Request(e.Path, delegate(ImageSource s)
            {
                if (s == null) return;
                img.Source = s;
                if (reducedMotion) img.Opacity = 1;
                else Animate(img, OpacityProperty, 1, 140, null, null);
            });

            Point down = new Point();
            bool pressed = false;
            cell.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs a) { pressed = true; down = a.GetPosition(cell); a.Handled = true; };
            cell.MouseMove += delegate(object o, MouseEventArgs a)
            {
                if (!pressed || a.LeftButton != MouseButtonState.Pressed) return;
                Point p = a.GetPosition(cell);
                if (Math.Abs(p.X - down.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - down.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                pressed = false;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, new[] { e.Path });
                    if (stackPop != null) stackPop.StaysOpen = true;   // keep the stack while dragging over other windows
                    var result = DragDrop.DoDragDrop(cell, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                    if (result != DragDropEffects.None) { menuActed = true; CloseStack(); }
                    else if (stackPop != null) stackPop.StaysOpen = false;
                }
                catch (Exception ex) { Program.Log(ex); if (stackPop != null) stackPop.StaysOpen = false; }
            };
            cell.MouseLeftButtonUp += delegate(object o, MouseButtonEventArgs a)
            {
                if (!pressed) return;
                pressed = false;
                a.Handled = true;
                OpenEntry(e, false);
            };
            cell.MouseRightButtonUp += delegate(object o, MouseButtonEventArgs a) { a.Handled = true; OpenEntry(e, true); };
            cell.KeyDown += delegate(object o, KeyEventArgs a)
            {
                if (a.Key == Key.Enter || a.Key == Key.Space) { a.Handled = true; OpenEntry(e, (Keyboard.Modifiers & ModifierKeys.Shift) != 0); }
            };
            return cell;
        }

        /// <summary>Opens a download (never with admin rights) or shows it selected in Explorer.</summary>
        void OpenEntry(StackEntry e, bool reveal)
        {
            menuActed = true;
            CloseStack();
            string name = Shorten(e.Name, 30);
            if (reveal) Open(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + e.Path + "\"", null, null, null, name);
            else Open(e.Path, null, System.IO.Path.GetDirectoryName(e.Path), null, null, name);   // a file that is gone meanwhile shows up as a hint
        }
    }
}
