using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>Window previews: resting the pointer on an app that has windows open shows a live picture of each
    /// window (Desktop Window Manager thumbnails, like the taskbar's). Click one to switch to it, middle-click it or
    /// press × to close it. The previews take the place of the tooltip and stay while the pointer moves onto them.</summary>
    internal partial class DockWindow
    {
        const double ThumbMaxW = 208, ThumbMaxH = 128, PrevCardMin = 150, PrevGap = 12;
        const int PrevMax = 8;

        sealed class PrevItem
        {
            public IntPtr Hwnd, Thumb;
            public bool Iconic, Closing;
            public Border Card, Slot;
            public TextBlock Title;
        }

        Popup prevPop;
        Border prevCard;
        Tile prevTile;
        readonly List<PrevItem> prevItems = new List<PrevItem>();
        string prevSig;
        IntPtr prevFront;
        DateTime prevLeaveAt = DateTime.MinValue, prevGone = DateTime.MinValue;
        RECT prevScreen;
        bool prevHasRect;

        [StructLayout(LayoutKind.Sequential)]
        struct DWM_THUMBNAIL_PROPERTIES
        {
            public uint dwFlags;
            public RECT rcDestination, rcSource;
            public byte opacity;
            [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
            [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }
        const uint DWM_TNP_RECTDESTINATION = 0x1, DWM_TNP_OPACITY = 0x4, DWM_TNP_VISIBLE = 0x8, DWM_TNP_SOURCECLIENTAREAONLY = 0x10;
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);

        bool PreviewOpen { get { return prevPop != null && prevPop.IsOpen; } }

        /// <summary>Is the pointer (physical pixels) on the open previews?</summary>
        bool OverPreview(POINT p)
        {
            return PreviewOpen && prevHasRect && p.X >= prevScreen.Left && p.X < prevScreen.Right && p.Y >= prevScreen.Top && p.Y < prevScreen.Bottom;
        }

        bool OverPreviewNow()
        {
            POINT p;
            return PreviewOpen && Native.GetCursorPos(out p) && OverPreview(p);
        }

        /// <summary>Called every frame from the tooltip logic. True while the previews own the hover (open, or just
        /// leaving), so no tooltip is drawn; <paramref name="waiting"/> = still counting the hover delay.</summary>
        bool UpdatePreview(DateTime now, out bool waiting)
        {
            waiting = false;
            Tile t = null;
            if (shown && !menuOpen && !kbMode && pressTile == null && dragTile == null && hot >= 0 && hot < tiles.Count) t = tiles[hot];
            bool eligible = t != null && Config.Previews && !t.IsSep && t.Key != null && t.Windows.Count > 0 && now >= hintUntil && !fullscreen;
            if (!eligible)
            {
                if (!PreviewOpen) return false;
                // a short grace: the pointer crosses the gap between the dock and the previews
                if (prevLeaveAt == DateTime.MinValue) prevLeaveAt = now;
                if ((now - prevLeaveAt).TotalMilliseconds < 260 && shown && !menuOpen && pressTile == null && t == null) return true;
                ClosePreview();
                return false;
            }
            prevLeaveAt = DateTime.MinValue;
            if (PreviewOpen)
            {
                if (prevTile != t) ShowPreview(t);   // moving along the dock: the previews follow at once
                else SyncPreview(t);
                return true;
            }
            bool warm = (now - prevGone).TotalMilliseconds < 500;
            if (warm || (now - hotSince).TotalMilliseconds >= 520)
            {
                ShowPreview(t);
                return PreviewOpen;
            }
            waiting = true;   // the tooltip shows meanwhile; the previews replace it
            return false;
        }

        static string PreviewSig(Tile t)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var w in t.Windows)
            {
                if (n++ >= PrevMax) break;
                sb.Append(w.Hwnd.ToInt64()).Append(Native.IsIconic(w.Hwnd) ? 'i' : 'n').Append('|');
            }
            return sb.ToString();
        }

        void ShowPreview(Tile t)
        {
            try
            {
                ClearThumbs();
                prevTile = t;
                prevSig = PreviewSig(t);
                prevFront = Native.GetForegroundWindow();
                if (prevPop == null)
                {
                    prevPop = new Popup { AllowsTransparency = true, Placement = PlacementMode.Absolute, StaysOpen = true, Focusable = false };
                    prevPop.Opened += delegate
                    {
                        // clicking a preview must not take the foreground from the window the user is in
                        var hs = PresentationSource.FromVisual(prevPop.Child) as HwndSource;
                        if (hs == null) return;
                        long ex = Native.GetWindowLongPtr(hs.Handle, Native.GWL_EXSTYLE).ToInt64();
                        Native.SetWindowLongPtr(hs.Handle, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
                    };
                }
                prevCard = BuildPreviewCard(t);
                prevPop.Child = prevCard;
                PlacePreview(t);
                prevPop.IsOpen = true;
                Dispatcher.BeginInvoke(new Action(RegisterThumbs), DispatcherPriority.Loaded);
            }
            catch (Exception ex) { Program.Log(ex); ClosePreview(); }
        }

        /// <summary>Same windows as on show: only titles and the "in front" mark change in place.</summary>
        void SyncPreview(Tile t)
        {
            if (PreviewSig(t) != prevSig) { ShowPreview(t); return; }
            IntPtr fg = Native.GetForegroundWindow();
            for (int i = 0; i < prevItems.Count && i < t.Windows.Count; i++)
            {
                var it = prevItems[i];
                string title = t.Windows[i].Title;
                if (it.Title.Text != title) it.Title.Text = title;
            }
            if (fg != prevFront)
            {
                prevFront = fg;
                foreach (var it in prevItems) MarkActive(it, it.Hwnd == fg);
            }
        }

        Border BuildPreviewCard(Tile t)
        {
            Brush ink = Hex(0xFFEEF2FF), dim = Hex(0xFF8A96B8);
            var panel = new StackPanel { Orientation = Horizontal ? Orientation.Horizontal : Orientation.Vertical };
            prevItems.Clear();
            int n = 0;
            foreach (var w in t.Windows)
            {
                if (n++ >= PrevMax) break;
                var it = new PrevItem { Hwnd = w.Hwnd, Iconic = Native.IsIconic(w.Hwnd) };
                double tw, th;
                ThumbSize(w.Hwnd, it.Iconic, out tw, out th);

                // header: icon, title, close
                var close = new Button { Content = "✕", Width = 22, Height = 22, Padding = new Thickness(0), Cursor = Cursors.Hand, Focusable = false, ToolTip = "Close window" };
                close.Template = CloseTemplate();
                DockPanel.SetDock(close, System.Windows.Controls.Dock.Right);
                var icon = new Image { Source = t.Icon != null ? t.Icon.Source : null, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
                it.Title = new TextBlock { Text = w.Title, Foreground = ink, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                var head = new DockPanel { Margin = new Thickness(2, 0, 0, 6), LastChildFill = true };
                head.Children.Add(close);
                head.Children.Add(icon);
                head.Children.Add(it.Title);

                // live picture, or the app's icon for a minimised window (Windows keeps no picture of those)
                it.Slot = new Border { Width = tw, Height = th, CornerRadius = new CornerRadius(6), Background = Hex(0x33000000), HorizontalAlignment = HorizontalAlignment.Center };
                if (it.Iconic)
                {
                    var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    sp.Children.Add(new Image { Source = t.Icon != null ? t.Icon.Source : null, Width = 40, Height = 40, Opacity = 0.8 });
                    sp.Children.Add(new TextBlock { Text = "Minimized", Foreground = dim, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) });
                    it.Slot.Child = sp;
                }

                var body = new StackPanel();
                body.Children.Add(head);
                body.Children.Add(it.Slot);
                it.Card = new Border
                {
                    Child = body, Padding = new Thickness(8, 6, 8, 8), Margin = new Thickness(3), CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent,
                    Width = Math.Max(PrevCardMin, tw + 16), Cursor = Cursors.Hand
                };
                AutomationProperties.SetName(it.Card, w.Title);
                MarkActive(it, w.Hwnd == prevFront);

                PrevItem item = it;
                Brush hover = Hex(0x1F8FD3FF);
                it.Card.MouseEnter += delegate { if (!item.Closing) item.Card.Background = hover; };
                it.Card.MouseLeave += delegate { item.Card.Background = Brushes.Transparent; };
                it.Card.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (item.Closing) return;
                    IntPtr h = item.Hwnd;
                    ClosePreview();
                    WindowCtl.Activate(h);
                    fgTimer.Stop(); fgTimer.Start();
                };
                it.Card.MouseUp += delegate(object s, MouseButtonEventArgs e)
                {
                    if (e.ChangedButton != MouseButton.Middle) return;
                    e.Handled = true;
                    ClosePreviewWindow(item);
                };
                close.Click += delegate { ClosePreviewWindow(item); };
                prevItems.Add(it);
                panel.Children.Add(it.Card);
            }

            var card = new Border
            {
                Child = panel, Padding = new Thickness(5), CornerRadius = new CornerRadius(14),
                Background = Hex(0xF5141A2E), BorderBrush = Hex(0x408FD3FF), BorderThickness = new Thickness(1),
                Margin = new Thickness(14),
                Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.55, Color = Colors.Black, RenderingBias = RenderingBias.Performance }
            };
            TextOptions.SetTextFormattingMode(card, TextFormattingMode.Display);
            return card;
        }

        void MarkActive(PrevItem it, bool active)
        {
            it.Card.BorderBrush = active ? (Brush)Glyphs.Solid(Glyphs.Alpha(Glyphs.Accent, 0.85)) : Brushes.Transparent;
        }

        static ControlTemplate CloseTemplate()
        {
            var t = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border), "Bd");
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var tx = new FrameworkElementFactory(typeof(TextBlock));
            tx.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
            tx.SetValue(TextBlock.ForegroundProperty, Hex(0xFFB8C2DE));
            tx.SetValue(TextBlock.FontSizeProperty, 11.0);
            tx.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            tx.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(tx);
            t.VisualTree = bd;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, Hex(0xFFE04F5F), "Bd"));
            t.Triggers.Add(hover);
            return t;
        }

        /// <summary>The window's shape scaled into the preview box (its normal size when minimised).</summary>
        static void ThumbSize(IntPtr h, bool iconic, out double w, out double hgt)
        {
            RECT r;
            bool ok;
            if (iconic)
            {
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
                ok = GetWindowPlacement(h, ref wp);
                r = wp.rcNormalPosition;
            }
            else ok = Native.GetWindowRect(h, out r);
            double sw = ok ? r.Right - r.Left : 16, sh = ok ? r.Bottom - r.Top : 10;
            if (sw < 1 || sh < 1) { sw = 16; sh = 10; }
            double k = Math.Min(ThumbMaxW / sw, ThumbMaxH / sh);
            w = Math.Max(60, Math.Round(sw * k));
            hgt = Math.Max(40, Math.Round(sh * k));
        }

        /// <summary>Beside the item on the open side of the screen, kept on the screen.</summary>
        void PlacePreview(Tile t)
        {
            prevCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size sz = prevCard.DesiredSize;
            Thickness m = prevCard.Margin;
            double boxW = sz.Width - m.Left - m.Right, boxH = sz.Height - m.Top - m.Bottom, bx, by;
            Rect a = t.Box;
            double screenW = (mon.Right - mon.Left) / dpi, screenH = (mon.Bottom - mon.Top) / dpi;
            switch (side)
            {
                case Side.Right:
                    bx = a.Left - PrevGap - boxW;
                    by = Clamp(a.Top + a.Height / 2 - boxH / 2, 6, screenH - boxH - 6);
                    break;
                case Side.Top:
                    bx = Clamp(a.Left + a.Width / 2 - boxW / 2, 6, screenW - boxW - 6);
                    by = a.Bottom + PrevGap;
                    break;
                case Side.Bottom:
                    bx = Clamp(a.Left + a.Width / 2 - boxW / 2, 6, screenW - boxW - 6);
                    by = a.Top - PrevGap - boxH;
                    break;
                default:
                    bx = a.Right + PrevGap;
                    by = Clamp(a.Top + a.Height / 2 - boxH / 2, 6, screenH - boxH - 6);
                    break;
            }
            prevPop.HorizontalOffset = Left + bx - m.Left;
            prevPop.VerticalOffset = Top + by - m.Top;
            // until the layout pass reports the real rectangle (RegisterThumbs), use the planned one
            prevScreen = new RECT
            {
                Left = (int)Math.Round((Left + bx) * dpi), Top = (int)Math.Round((Top + by) * dpi),
                Right = (int)Math.Round((Left + bx + boxW) * dpi), Bottom = (int)Math.Round((Top + by + boxH) * dpi)
            };
            // the gap to the dock counts as "on the previews", so crossing it never closes them
            switch (side)
            {
                case Side.Right: prevScreen.Right += (int)(PrevGap * dpi) + 2; break;
                case Side.Top: prevScreen.Top -= (int)(PrevGap * dpi) + 2; break;
                case Side.Bottom: prevScreen.Bottom += (int)(PrevGap * dpi) + 2; break;
                default: prevScreen.Left -= (int)(PrevGap * dpi) + 2; break;
            }
            prevHasRect = true;
        }

        /// <summary>After layout: put a live thumbnail into each preview box.</summary>
        void RegisterThumbs()
        {
            if (!PreviewOpen || prevCard == null) return;
            var hs = PresentationSource.FromVisual(prevCard) as HwndSource;
            if (hs == null || hs.RootVisual == null) return;
            double d = hs.CompositionTarget.TransformToDevice.M11;
            foreach (var it in prevItems)
            {
                if (it.Iconic || it.Thumb != IntPtr.Zero || !Native.IsWindow(it.Hwnd)) continue;
                try
                {
                    IntPtr th;
                    if (DwmRegisterThumbnail(hs.Handle, it.Hwnd, out th) != 0 || th == IntPtr.Zero) continue;
                    it.Thumb = th;
                    Rect r = it.Slot.TransformToAncestor(hs.RootVisual).TransformBounds(new Rect(0, 0, it.Slot.ActualWidth, it.Slot.ActualHeight));
                    var p = new DWM_THUMBNAIL_PROPERTIES
                    {
                        dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
                        rcDestination = new RECT { Left = (int)Math.Round(r.Left * d), Top = (int)Math.Round(r.Top * d), Right = (int)Math.Round(r.Right * d), Bottom = (int)Math.Round(r.Bottom * d) },
                        opacity = 255, fVisible = true, fSourceClientAreaOnly = false
                    };
                    DwmUpdateThumbnailProperties(th, ref p);
                }
                catch (Exception ex) { Program.Log(ex); }
            }
        }

        void ClearThumbs()
        {
            foreach (var it in prevItems)
                if (it.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(it.Thumb); it.Thumb = IntPtr.Zero; }
        }

        void ClosePreviewWindow(PrevItem it)
        {
            if (it.Closing) return;
            it.Closing = true;
            if (it.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(it.Thumb); it.Thumb = IntPtr.Zero; }
            it.Card.Opacity = 0.4;
            it.Card.IsHitTestVisible = false;
            WindowCtl.Close(it.Hwnd);
            // the window list (and with it the previews) catches up on the next refresh
            fgTimer.Stop(); fgTimer.Start();
        }

        void ClosePreview()
        {
            if (prevPop == null) return;
            ClearThumbs();
            prevItems.Clear();
            bool was = prevPop.IsOpen;
            prevPop.IsOpen = false;
            prevPop.Child = null;
            prevCard = null;
            prevTile = null;
            prevHasRect = false;
            prevLeaveAt = DateTime.MinValue;
            if (was) prevGone = DateTime.UtcNow;
        }
    }
}
