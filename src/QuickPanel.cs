using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Windows.Devices.Radios;

namespace Bontot
{
    /// <summary>The Quick settings tile: Wi-Fi, Bluetooth, microphone, sound and brightness in a panel that opens from
    /// the dock, like Control Center on a Mac. What Windows has no public switch for stays one click away in Windows'
    /// own quick settings (Win+A).</summary>
    internal partial class DockWindow
    {
        Popup quickPop;
        DateTime quickClosedAt = DateTime.MinValue;
        AudioCtl audio;
        RadioCtl radios;
        BrightnessCtl brightness;
        NetInfo lastNet;

        void QuickServices()
        {
            if (audio == null) audio = new AudioCtl();
            if (radios == null) radios = new RadioCtl(Dispatcher);
            if (brightness == null) brightness = new BrightnessCtl(Dispatcher);
        }

        /// <summary>Shortly after start: load radios and brightness in the background, so the first open is complete.</summary>
        void WarmQuick()
        {
            if (!Config.ShowQuick) return;
            try
            {
                QuickServices();
                radios.Load();
                brightness.RequestRead();
                ThreadPool.QueueUserWorkItem(delegate { var n = NetInfo.Read(); Dispatcher.BeginInvoke(new Action(delegate { lastNet = n; })); });
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        void DisposeQuick()
        {
            CloseQuick();
            if (audio != null) { audio.Dispose(); audio = null; }
            if (brightness != null) { brightness.Dispose(); brightness = null; }
        }

        void ToggleQuick(Tile t, bool keyboard)
        {
            if (quickPop != null && quickPop.IsOpen) { quickPop.IsOpen = false; return; }
            // the click that closed the panel (outside it, on this tile) must not open it again
            if (!keyboard && (DateTime.UtcNow - quickClosedAt).TotalMilliseconds < 350) return;
            ShowQuick(t, keyboard);
        }

        void KeyboardQuick(Tile t)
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
            ShowQuick(t, true);
        }

        void CloseQuick() { if (quickPop != null) quickPop.IsOpen = false; }

        void ShowQuick(Tile t, bool keyboard)
        {
            CloseStack();
            CloseTray();
            QuickServices();
            IntPtr before = kbMode ? prevFg : Native.GetForegroundWindow();
            QuickView view;
            try { view = new QuickView(this); }
            catch (Exception ex) { Program.Log(ex); ShowHint("Quick settings", "Couldn't open: " + ex.Message, 3000, tiles.IndexOf(t)); return; }
            var card = view.Card;

            quickPop = new Popup
            {
                Child = card, AllowsTransparency = true, StaysOpen = false, PlacementTarget = t.Root, Focusable = false,
                PopupAnimation = PopupAnimation.None
            };
            switch (side)
            {
                case Side.Right: quickPop.Placement = PlacementMode.Left; quickPop.HorizontalOffset = 0; quickPop.VerticalOffset = -6; break;
                case Side.Top: quickPop.Placement = PlacementMode.Bottom; quickPop.HorizontalOffset = -6; quickPop.VerticalOffset = 12; break;
                case Side.Bottom: quickPop.Placement = PlacementMode.Top; quickPop.HorizontalOffset = -6; quickPop.VerticalOffset = 2; break;
                default: quickPop.Placement = PlacementMode.Right; quickPop.HorizontalOffset = 10; quickPop.VerticalOffset = -6; break;
            }

            menuActed = false;
            menuTile = tiles.IndexOf(t);
            ClosePreview();
            menuOpen = true;
            var pop = quickPop;
            pop.Closed += delegate
            {
                view.Dispose();
                quickClosedAt = DateTime.UtcNow;
                menuOpen = false;
                menuTile = -1;
                if (!menuActed && !kbMode && before != IntPtr.Zero && before != hwnd && Native.IsWindowVisible(before))
                    Native.SetForegroundWindow(before);
                StartAnim();
            };
            if (!kbMode) { focusReturn = before; Native.SetForegroundWindow(hwnd); }   // keyboard + click-away work in the panel
            pop.IsOpen = true;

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
            view.FocusFirst(keyboard);
            StartAnim();
        }

        void QuickMenu(ContextMenu m, Tile t)
        {
            Item(m, "Open quick settings", Config.WinNumberKeys && t.Num > 0 ? "Win+" + (t.Num % 10) : "Click", delegate { ToggleQuick(t, kbMode); });
            Item(m, "Windows quick settings", "Win+A", delegate { Keys.Combo(Native.VK_LWIN, Native.VK_A); });
            m.Items.Add(new Separator());
            Item(m, "Sound settings", null, delegate { ShellOpen("ms-settings:sound", null); });
            Item(m, "Network & internet settings", null, delegate { ShellOpen("ms-settings:network", null); });
            Item(m, "Bluetooth & devices", null, delegate { ShellOpen("ms-settings:bluetooth", null); });
            m.Items.Add(new Separator());
            Item(m, "Remove from dock", null, delegate
            {
                Config.ShowQuick = false;
                Config.SaveSettings();
                Restyle();
                if (settings != null) settings.SyncFromConfig();
            });
        }

        /// <summary>Tooltip line: what the panel would show, from what is already known (no slow calls on hover).</summary>
        string QuickTip()
        {
            var parts = new System.Collections.Generic.List<string>();
            if (audio != null)
            {
                audio.Refresh(false);
                if (audio.HasOutput) parts.Add(audio.Muted ? "Sound muted" : "Sound " + (int)Math.Round(audio.Level * 100) + "%");
            }
            if (lastNet != null) parts.Add(lastNet.Wlan ? "Wi‑Fi: " + lastNet.Name : lastNet.Wired ? "Ethernet" : "Not connected");
            return parts.Count > 0 ? string.Join(" · ", parts) : "Wi‑Fi, Bluetooth, sound and brightness";
        }

        // ==================================================================================================
        /// <summary>One open panel: builds the card, keeps it in step with the system while open (a short poll,
        /// so changes made elsewhere, like the volume keys or Windows' own panel, show up), and applies changes.</summary>
        sealed class QuickView : IDisposable
        {
            const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <SolidColorBrush x:Key='Accent' Color='#5CC8FF'/>
  <SolidColorBrush x:Key='Well' Color='#262D48'/>
  <SolidColorBrush x:Key='WellHot' Color='#333C5E'/>
  <SolidColorBrush x:Key='Track' Color='#323A5A'/>
  <Style x:Key='Ghost' TargetType='RepeatButton'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='IsTabStop' Value='False'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Fill' TargetType='RepeatButton' BasedOn='{StaticResource Ghost}'>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RepeatButton'>
      <Border Background='Transparent'><Border Height='6' CornerRadius='3' Background='{StaticResource Accent}' VerticalAlignment='Center' Margin='1,0,-8,0'/></Border>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Knob' TargetType='Thumb'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Width' Value='18'/>
    <Setter Property='Height' Value='18'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Thumb'>
      <Grid Background='Transparent'>
        <Ellipse x:Name='E' Width='16' Height='16' Fill='#F2F5FF'>
          <Ellipse.Effect><DropShadowEffect BlurRadius='6' ShadowDepth='1' Opacity='0.45'/></Ellipse.Effect>
        </Ellipse>
      </Grid>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='E' Property='Fill' Value='White'/></Trigger>
        <Trigger Property='IsDragging' Value='True'><Setter TargetName='E' Property='Fill' Value='White'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style TargetType='Slider'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Height' Value='26'/>
    <Setter Property='Minimum' Value='0'/>
    <Setter Property='Maximum' Value='100'/>
    <Setter Property='SmallChange' Value='2'/>
    <Setter Property='LargeChange' Value='10'/>
    <Setter Property='IsMoveToPointEnabled' Value='True'/>
    <Setter Property='Focusable' Value='True'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
      <Grid Background='Transparent'>
        <Border x:Name='Ring' CornerRadius='7' BorderThickness='1.5' BorderBrush='Transparent' Margin='-4,1'/>
        <Border Height='6' CornerRadius='3' Background='{StaticResource Track}' VerticalAlignment='Center' Margin='1,0'/>
        <Track x:Name='PART_Track'>
          <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource Fill}'/></Track.DecreaseRepeatButton>
          <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource Ghost}'/></Track.IncreaseRepeatButton>
          <Track.Thumb><Thumb Style='{StaticResource Knob}'/></Track.Thumb>
        </Track>
      </Grid>
      <ControlTemplate.Triggers>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Ring' Property='BorderBrush' Value='{StaticResource Accent}'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='QToggle' TargetType='ToggleButton'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='#EEF2FF'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToggleButton'>
      <Border x:Name='Bd' CornerRadius='12' Background='{StaticResource Well}' BorderThickness='1.5' BorderBrush='Transparent' Padding='10,9,6,9' Margin='3'>
        <ContentPresenter RecognizesAccessKey='False'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{StaticResource WellHot}'/></Trigger>
        <Trigger Property='IsChecked' Value='True'>
          <Setter TargetName='Bd' Property='Background' Value='{StaticResource Accent}'/>
          <Setter Property='Foreground' Value='#0B1020'/>
        </Trigger>
        <MultiTrigger>
          <MultiTrigger.Conditions><Condition Property='IsChecked' Value='True'/><Condition Property='IsMouseOver' Value='True'/></MultiTrigger.Conditions>
          <Setter TargetName='Bd' Property='Opacity' Value='0.88'/>
        </MultiTrigger>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#EEF2FF'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='Bd' Property='Opacity' Value='0.45'/><Setter Property='Cursor' Value='Arrow'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Plain' TargetType='Button'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Foreground' Value='#EEF2FF'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border x:Name='Bd' CornerRadius='8' Background='Transparent' BorderThickness='1.5' BorderBrush='Transparent' Padding='{TemplateBinding Padding}'>
        <ContentPresenter VerticalAlignment='Center' RecognizesAccessKey='False'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#1F8FD3FF'/></Trigger>
        <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Background' Value='#338FD3FF'/></Trigger>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='{StaticResource Accent}'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>";

            static readonly Color InkC = Color.FromRgb(0xEE, 0xF2, 0xFF), DarkC = Color.FromRgb(0x0B, 0x10, 0x20);
            const double CardW = 318;

            readonly DockWindow dock;
            readonly DispatcherTimer poll;
            readonly Brush ink, dim, accent;
            int tick;
            bool syncing, disposed;
            public Border Card { get; private set; }

            Toggle wifiT, btT, micT;
            readonly string[] busy = new string[3];   // "Turning on…" while Windows works on it
            TextBlock note;
            DateTime noteUntil = DateTime.MinValue;
            bool noteIsPrivacy;

            Slider vol, bright;
            Button muteBtn, deviceLink;
            Image muteIcon;
            TextBlock volText, brightText, deviceText;
            FrameworkElement brightRow;
            DateTime volTouched = DateTime.MinValue;

            Button batteryLink;
            Image batteryIcon;
            TextBlock batteryText;

            /// <summary>A switch tile: icon, name, state line and a chevron to the matching Windows settings page.</summary>
            sealed class Toggle
            {
                public ToggleButton Button;
                public Image Icon;
                public TextBlock Label, Sub;
                public string Page;
            }

            public QuickView(DockWindow dock)
            {
                this.dock = dock;
                ink = Glyphs.Solid(InkC);
                dim = Hex(0xFF8A96B8);
                accent = Glyphs.Solid(Glyphs.Accent);
                Build();
                dock.audio.Refresh(true);
                dock.radios.Changed += OnRadios;
                dock.brightness.Changed += OnBrightness;
                dock.radios.Load();
                if (dock.brightness.Supported != false) dock.brightness.RequestRead();
                ReadNet();
                Sync();
                poll = new DispatcherTimer(DispatcherPriority.Background, dock.Dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
                poll.Tick += OnTick;
                poll.Start();
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                poll.Stop();
                dock.radios.Changed -= OnRadios;
                dock.brightness.Changed -= OnBrightness;
            }

            public void FocusFirst(bool keyboard)
            {
                if (keyboard)
                {
                    foreach (var t in new[] { wifiT, btT, micT })
                        if (t != null && t.Button.IsEnabled) { t.Button.Focus(); return; }
                    vol.Focus();
                }
                else Card.Focus();
            }

            // ---------------------------------------------------------------- build

            void Build()
            {
                string hex = Glyphs.Accent.R.ToString("X2") + Glyphs.Accent.G.ToString("X2") + Glyphs.Accent.B.ToString("X2");
                var res = (ResourceDictionary)XamlReader.Parse(Xaml.Replace("5CC8FF", hex));

                var root = new StackPanel { Width = CardW };

                // ---- switches ----
                var grid = new UniformGrid { Rows = 1, Margin = new Thickness(-3, -3, -3, 0) };
                wifiT = MakeToggle(res, "Wi‑Fi", "ms-settings:network-wifi", 0);
                btT = MakeToggle(res, "Bluetooth", "ms-settings:bluetooth", 1);
                micT = MakeToggle(res, "Microphone", "ms-settings:sound", 2);
                grid.Children.Add(wifiT.Button);
                grid.Children.Add(btT.Button);
                grid.Children.Add(micT.Button);
                root.Children.Add(grid);

                note = new TextBlock { Foreground = dim, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0), Visibility = Visibility.Collapsed };
                note.MouseLeftButtonUp += delegate { if (noteIsPrivacy) Open("ms-settings:privacy-radios"); };
                root.Children.Add(note);

                // ---- sound ----
                root.Children.Add(Section("Sound"));
                muteIcon = new Image { Width = 18, Height = 18 };
                muteBtn = new Button { Content = muteIcon, Style = (Style)res["Plain"], Width = 32, Height = 30, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
                muteBtn.Click += delegate
                {
                    if (!dock.audio.HasOutput) return;
                    dock.audio.SetMuted(!dock.audio.Muted);
                    Sync();
                };
                vol = new Slider();
                AutomationProperties.SetName(vol, "Volume");
                vol.ValueChanged += delegate
                {
                    if (syncing) return;
                    volTouched = DateTime.UtcNow;
                    if (dock.audio.SetLevel(vol.Value / 100.0)) SyncSound();
                };
                Wheel(vol);
                volText = ValueText();
                root.Children.Add(Row(muteBtn, vol, volText));

                deviceText = new TextBlock { Foreground = dim, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                var devRow = new DockPanel();
                var chev = new Image { Source = QIcons.Chevron(dim), Width = 12, Height = 12, Margin = new Thickness(4, 0, 0, 0) };
                DockPanel.SetDock(chev, System.Windows.Controls.Dock.Right);
                devRow.Children.Add(chev);
                devRow.Children.Add(deviceText);
                deviceLink = new Button { Content = devRow, Style = (Style)res["Plain"], Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(34, -2, 32, 0), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Sound settings: output devices" };
                deviceLink.Click += delegate { Open("ms-settings:sound"); };
                root.Children.Add(deviceLink);

                // ---- brightness (built-in displays only, like Windows' own slider) ----
                var brightPanel = new StackPanel();
                brightPanel.Children.Add(Section("Display"));
                var sun = new Image { Source = QIcons.Sun(ink), Width = 18, Height = 18 };
                var sunBox = new Border { Width = 32, Height = 30, Child = sun };
                bright = new Slider();
                AutomationProperties.SetName(bright, "Brightness");
                bright.ValueChanged += delegate
                {
                    if (syncing) return;
                    dock.brightness.Set((int)Math.Round(bright.Value));
                    brightText.Text = ((int)Math.Round(bright.Value)).ToString(CultureInfo.InvariantCulture);
                };
                Wheel(bright);
                brightText = ValueText();
                brightPanel.Children.Add(Row(sunBox, bright, brightText));
                brightRow = brightPanel;
                root.Children.Add(brightRow);

                // ---- footer: battery, Windows' quick settings, Settings ----
                root.Children.Add(new Border { Height = 1, Background = Hex(0x262F4F7A), Margin = new Thickness(0, 12, 0, 8) });
                var foot = new DockPanel();
                var more = Link(res, "More", "Windows quick settings (Win+A): night light, focus, cast and more");
                more.Click += delegate { Act(); Keys.Combo(Native.VK_LWIN, Native.VK_A); };
                var all = Link(res, "Settings", "Open Windows Settings");
                all.Click += delegate { Open("ms-settings:"); };
                DockPanel.SetDock(all, System.Windows.Controls.Dock.Right);
                DockPanel.SetDock(more, System.Windows.Controls.Dock.Right);
                foot.Children.Add(all);
                foot.Children.Add(more);
                batteryIcon = new Image { Width = 20, Height = 20, Margin = new Thickness(0, 0, 6, 0) };
                batteryText = new TextBlock { Foreground = ink, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var bp = new StackPanel { Orientation = Orientation.Horizontal };
                bp.Children.Add(batteryIcon);
                bp.Children.Add(batteryText);
                batteryLink = new Button { Content = bp, Style = (Style)res["Plain"], Padding = new Thickness(6, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Power & battery settings" };
                batteryLink.Click += delegate { Open("ms-settings:batterysaver"); };
                foot.Children.Add(batteryLink);
                root.Children.Add(foot);

                Card = new Border
                {
                    Child = root, Padding = new Thickness(12, 12, 12, 8), CornerRadius = new CornerRadius(16),
                    Background = Hex(0xF5141A2E), BorderBrush = Hex(0x408FD3FF), BorderThickness = new Thickness(1),
                    Margin = new Thickness(4, 2, 14, 16), Resources = res,
                    Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.6, Color = Colors.Black, RenderingBias = RenderingBias.Performance }
                };
                TextOptions.SetTextFormattingMode(Card, TextFormattingMode.Display);
                AutomationProperties.SetName(Card, "Quick settings");
                Card.Focusable = true;
                Card.FocusVisualStyle = null;
                KeyboardNavigation.SetTabNavigation(Card, KeyboardNavigationMode.Cycle);
                KeyboardNavigation.SetDirectionalNavigation(Card, KeyboardNavigationMode.Contained);
                Card.PreviewKeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key == Key.Escape) { e.Handled = true; dock.CloseQuick(); return; }
                    // first Tab or arrow from the card itself (opened with the mouse) lands on the first switch
                    if (Card.IsKeyboardFocused && (e.Key == Key.Tab || e.Key == Key.Down || e.Key == Key.Right))
                    { e.Handled = true; FocusFirst(true); }
                };
            }

            Toggle MakeToggle(ResourceDictionary res, string label, string page, int index)
            {
                var t = new Toggle { Page = page };
                t.Icon = new Image { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
                var chevron = new Button
                {
                    Style = (Style)res["Plain"], Padding = new Thickness(4), Focusable = false, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -4, 0, 0), ToolTip = label + " settings"
                };
                var chevImg = new Image { Width = 12, Height = 12 };
                chevron.Content = chevImg;
                chevron.Click += delegate(object s, RoutedEventArgs e) { e.Handled = true; Open(page); };
                var top = new Grid { Height = 22 };
                top.Children.Add(t.Icon);
                top.Children.Add(chevron);
                t.Label = new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 7, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                t.Sub = new TextBlock { FontSize = 11, Opacity = 0.78, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var sp = new StackPanel();
                sp.Children.Add(top);
                sp.Children.Add(t.Label);
                sp.Children.Add(t.Sub);
                t.Button = new ToggleButton { Content = sp, Style = (Style)res["QToggle"], MinHeight = 84 };   // grows with large text settings
                AutomationProperties.SetName(t.Button, label);
                AutomationProperties.SetHelpText(t.Button, "Right-click or press the menu key for " + label + " settings");
                t.Button.Click += delegate { Flip(index); };
                t.Button.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; Open(page); };
                t.Button.KeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)) { e.Handled = true; Open(page); }
                };
                // icons follow the switch's ink (dark on the accent fill)
                t.Button.Checked += delegate { chevImg.Source = QIcons.Chevron(Glyphs.Solid(DarkC)); };
                t.Button.Unchecked += delegate { chevImg.Source = QIcons.Chevron(dim); };
                chevImg.Source = QIcons.Chevron(dim);
                return t;
            }

            TextBlock Section(string text)
            {
                return new TextBlock { Text = text, Foreground = dim, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 14, 0, 2) };
            }

            static TextBlock ValueText()
            {
                var t = new TextBlock { Width = 32, TextAlignment = TextAlignment.Right, FontSize = 12, Foreground = Hex(0xFFB9C4E4), VerticalAlignment = VerticalAlignment.Center };
                Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
                return t;
            }

            static Grid Row(FrameworkElement icon, Slider s, TextBlock value)
            {
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                icon.HorizontalAlignment = HorizontalAlignment.Left;
                Grid.SetColumn(s, 1);
                s.VerticalAlignment = VerticalAlignment.Center;
                s.Margin = new Thickness(4, 0, 4, 0);
                Grid.SetColumn(value, 2);
                g.Children.Add(icon);
                g.Children.Add(s);
                g.Children.Add(value);
                return g;
            }

            Button Link(ResourceDictionary res, string text, string tip)
            {
                return new Button
                {
                    Content = new TextBlock { Text = text, Foreground = accent, FontSize = 12 }, Style = (Style)res["Plain"],
                    Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(2, 0, 0, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center
                };
            }

            /// <summary>Mouse wheel over a slider: 2 per notch, like the Windows volume flyout.</summary>
            static void Wheel(Slider s)
            {
                s.MouseWheel += delegate(object o, MouseWheelEventArgs e)
                {
                    e.Handled = true;
                    if (!s.IsEnabled) return;
                    s.Value = Math.Max(s.Minimum, Math.Min(s.Maximum, Math.Round(s.Value) + (e.Delta > 0 ? 2 : -2)));
                };
            }

            static Brush Hex(uint argb) { return DockWindow.Hex(argb); }

            /// <summary>The user acted through the panel: close it without handing focus back.</summary>
            void Act()
            {
                dock.menuActed = true;
                dock.CloseQuick();
            }

            void Open(string uri)
            {
                Act();
                dock.ShellOpen(uri, null);
            }

            // ---------------------------------------------------------------- switches

            void Flip(int index)
            {
                ToggleButton b = index == 0 ? wifiT.Button : index == 1 ? btT.Button : micT.Button;
                bool on = b.IsChecked == true;   // the button already shows the new state (optimistic)
                if (index == 2)
                {
                    if (!dock.audio.SetMicMuted(!on)) Note("Windows didn't change the microphone", false);
                    Sync();
                    return;
                }
                Radio r = index == 0 ? dock.radios.WiFi : dock.radios.Bluetooth;
                busy[index] = on ? "Turning on…" : "Turning off…";
                Sync();
                dock.radios.Set(r, on, delegate(string error)
                {
                    busy[index] = null;
                    if (disposed) return;
                    if (error != null) Note((index == 0 ? "Wi‑Fi: " : "Bluetooth: ") + error + ".", !dock.radios.Allowed);
                    Sync();
                });
            }

            void Note(string text, bool privacy)
            {
                noteIsPrivacy = privacy;
                note.Text = privacy ? text + " Open Privacy & security › Radios to allow it." : text;
                note.Cursor = privacy ? Cursors.Hand : null;
                note.Foreground = privacy ? accent : Hex(0xFFFFB4A8);
                note.Visibility = Visibility.Visible;
                noteUntil = privacy ? DateTime.MaxValue : DateTime.UtcNow.AddSeconds(5);
            }

            // ---------------------------------------------------------------- live state

            void OnTick(object sender, EventArgs e)
            {
                if (disposed) return;
                tick++;
                try
                {
                    dock.audio.Refresh(tick % 4 == 0);   // a new default device (headphones) within ~1.6 s
                    if (tick % 5 == 0)
                    {
                        ReadNet();
                        if (dock.brightness.Supported != false && !dock.brightness.RecentlySet) dock.brightness.RequestRead();
                    }
                    if (note.Visibility == Visibility.Visible && DateTime.UtcNow > noteUntil) note.Visibility = Visibility.Collapsed;
                    Sync();
                }
                catch (Exception ex) { Program.Log(ex); }
            }

            void ReadNet()
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    NetInfo n = NetInfo.Read();
                    dock.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        dock.lastNet = n;
                        if (!disposed) SyncSwitches();
                    }));
                });
            }

            void OnRadios() { if (!disposed) Sync(); }

            void OnBrightness() { if (!disposed) SyncBrightness(); }

            void Sync()
            {
                syncing = true;
                try
                {
                    SyncSwitches();
                    SyncSound();
                    SyncBrightness();
                    SyncBattery();
                }
                finally { syncing = false; }
            }

            void SyncSwitches()
            {
                bool was = syncing;
                syncing = true;
                try
                {
                    RadioCtl rc = dock.radios;
                    NetInfo net = dock.lastNet;
                    string wifiSub;
                    RadioSwitch(wifiT, rc, rc.WiFi, busy[0], out wifiSub);
                    if (wifiSub == null)   // on: say what it's connected to
                        wifiSub = net == null ? "On" : net.Wlan ? (string.IsNullOrEmpty(net.Name) ? "Connected" : net.Name) + (net.Online ? "" : " · no internet") : "Not connected";
                    wifiT.Sub.Text = wifiSub;
                    int bars = net != null && net.Wlan ? net.Bars : -1;
                    wifiT.Icon.Source = QIcons.WiFi(Ink(wifiT), wifiT.Button.IsChecked == true ? (bars < 0 ? 4 : bars) : 0, wifiT.Button.IsChecked != true);
                    wifiT.Button.ToolTip = net != null && net.Wlan && wifiT.Button.IsChecked == true ? "Connected to " + net.Name + (bars >= 0 ? " · signal " + bars + "/5" : "") : null;

                    string btSub;
                    RadioSwitch(btT, rc, rc.Bluetooth, busy[1], out btSub);
                    btT.Sub.Text = btSub ?? "On";
                    btT.Icon.Source = QIcons.Bluetooth(Ink(btT));

                    AudioCtl a = dock.audio;
                    micT.Button.IsEnabled = a.HasMic;
                    micT.Button.IsChecked = a.HasMic && !a.MicMuted;
                    micT.Sub.Text = !a.HasMic ? "No microphone" : a.MicMuted ? "Muted" : "On";
                    micT.Icon.Source = QIcons.Mic(Ink(micT), a.HasMic && a.MicMuted);
                    AutomationProperties.SetItemStatus(micT.Button, micT.Sub.Text);
                    AutomationProperties.SetItemStatus(wifiT.Button, wifiT.Sub.Text);
                    AutomationProperties.SetItemStatus(btT.Button, btT.Sub.Text);

                    // Windows says no: the switches can't work, so say why once (the note stays until the panel closes)
                    if (rc.Loaded && !rc.Allowed && (rc.WiFi != null || rc.Bluetooth != null) && !noteIsPrivacy)
                        Note("Windows doesn't let apps turn Wi‑Fi and Bluetooth on or off.", true);
                }
                finally { syncing = was; }
            }

            /// <summary>Shared state for Wi-Fi and Bluetooth; sub = null means "on" (the caller words that).</summary>
            static void RadioSwitch(Toggle t, RadioCtl rc, Radio r, string busyText, out string sub)
            {
                sub = null;
                if (!rc.Loaded) { t.Button.IsEnabled = false; t.Button.IsChecked = false; sub = "…"; return; }
                if (r == null) { t.Button.IsEnabled = false; t.Button.IsChecked = false; sub = "Not available"; return; }
                RadioState s;
                try { s = r.State; }
                catch (Exception) { s = RadioState.Unknown; }
                bool on = s == RadioState.On;
                if (busyText != null) { t.Button.IsEnabled = false; sub = busyText; return; }   // keep the optimistic state
                t.Button.IsChecked = on;
                t.Button.IsEnabled = rc.Allowed && s != RadioState.Disabled && s != RadioState.Unknown;
                if (s == RadioState.Disabled) sub = "Unavailable";   // airplane mode or a hardware switch
                else if (!on) sub = "Off";
            }

            Brush Ink(Toggle t) { return t.Button.IsChecked == true ? Glyphs.Solid(DarkC) : ink; }

            void SyncSound()
            {
                AudioCtl a = dock.audio;
                bool was = syncing;
                syncing = true;
                try
                {
                    vol.IsEnabled = a.HasOutput;
                    muteBtn.IsEnabled = a.HasOutput;
                    int pct = (int)Math.Round(a.Level * 100);
                    // while the user drags or scrolls, their value wins over the poll
                    bool userBusy = vol.IsMouseCaptureWithin || (DateTime.UtcNow - volTouched).TotalMilliseconds < 600;
                    if (!userBusy && Math.Abs(vol.Value - pct) >= 1) vol.Value = pct;
                    vol.Opacity = a.Muted ? 0.55 : 1;
                    volText.Text = a.HasOutput ? (a.Muted ? "Off" : pct.ToString(CultureInfo.InvariantCulture)) : "";
                    muteIcon.Source = QIcons.Speaker(ink, a.HasOutput ? a.Level : 0, a.Muted || !a.HasOutput);
                    AutomationProperties.SetName(muteBtn, a.Muted ? "Unmute" : "Mute");
                    muteBtn.ToolTip = a.Muted ? "Unmute" : "Mute";
                    deviceText.Text = a.HasOutput ? (a.OutputName ?? "Speakers") : "No audio output";
                }
                finally { syncing = was; }
            }

            void SyncBrightness()
            {
                BrightnessCtl b = dock.brightness;
                brightRow.Visibility = b.Supported == true ? Visibility.Visible : Visibility.Collapsed;
                if (b.Supported != true || b.Level < 0) return;
                bool userBusy = bright.IsMouseCaptureWithin || b.RecentlySet;
                if (userBusy) return;
                bool was = syncing;
                syncing = true;
                try
                {
                    if (Math.Abs(bright.Value - b.Level) >= 1) bright.Value = b.Level;
                    brightText.Text = b.Level.ToString(CultureInfo.InvariantCulture);
                }
                finally { syncing = was; }
            }

            void SyncBattery()
            {
                PowerInfo p = PowerInfo.Read();
                if (!p.HasBattery || p.Percent < 0)
                {
                    batteryIcon.Visibility = Visibility.Collapsed;
                    batteryText.Text = "Power";
                    batteryLink.ToolTip = "Power settings";
                    return;
                }
                batteryIcon.Visibility = Visibility.Visible;
                Brush level = p.OnAc ? Hex(0xFF5CE6A0) : p.Percent <= 20 ? Hex(0xFFFF6B81) : p.Saver ? Hex(0xFFFFC861) : ink;
                batteryIcon.Source = QIcons.Battery(ink, level, p.Percent, p.OnAc);
                string s = p.Percent + "%";
                if (p.OnAc) s += p.Percent >= 100 ? " · Fully charged" : " · Charging";
                else if (p.SecondsLeft > 0) s += " · " + Duration(p.SecondsLeft) + " left";
                if (p.Saver) s += " · Saver";
                batteryText.Text = s;
                AutomationProperties.SetName(batteryLink, "Battery " + s);
            }

            static string Duration(int seconds)
            {
                int m = seconds / 60;
                return m >= 60 ? (m / 60) + " h " + (m % 60) + " min" : m + " min";
            }
        }
    }

    /// <summary>Small single-colour icons for the Quick settings panel (24x24 grid, drawn with round strokes).</summary>
    internal static class QIcons
    {
        static Pen P(Brush b, double w)
        {
            var p = new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            p.Freeze();
            return p;
        }

        static DrawingGroup New()
        {
            var g = new DrawingGroup();
            var frame = new RectangleGeometry(new Rect(0, 0, 24, 24));
            g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, frame));
            return g;
        }

        static ImageSource Done(DrawingGroup g)
        {
            g.Freeze();
            var i = new DrawingImage(g);
            i.Freeze();
            return i;
        }

        static void Stroke(DrawingGroup g, Brush b, double w, string d) { g.Children.Add(new GeometryDrawing(null, P(b, w), Geometry.Parse(d))); }

        static Brush Faded(Brush b, double o)
        {
            var c = b as SolidColorBrush;
            return c == null ? b : Glyphs.Solid(Glyphs.Alpha(c.Color, o));
        }

        /// <summary>Arcs light up with the signal (bars 0..5); off draws them faint with a slash.</summary>
        public static ImageSource WiFi(Brush b, int bars, bool off)
        {
            var g = New();
            Brush faint = Faded(b, 0.3);
            int lit = off ? 0 : bars >= 4 ? 3 : bars >= 2 ? 2 : bars >= 1 ? 1 : 0;
            double[] r = { 4.6, 8.6, 12.6 };
            for (int i = 0; i < 3; i++)
            {
                double k = r[i] * 0.7071;
                Stroke(g, i < lit ? b : faint, 2, string.Format(CultureInfo.InvariantCulture, "M{0:0.##} {1:0.##}A{2} {2} 0 0 1 {3:0.##} {1:0.##}", 12 - k, 19.5 - k, r[i], 12 + k));
            }
            g.Children.Add(new GeometryDrawing(off ? faint : b, null, new EllipseGeometry(new Point(12, 19.2), 1.6, 1.6)));
            if (off) Stroke(g, b, 2, "M4 4L20 20");
            return Done(g);
        }

        public static ImageSource Bluetooth(Brush b)
        {
            var g = New();
            Stroke(g, b, 2, "M7 7.6L16.8 16.4L12 20.8V3.2L16.8 7.6L7 16.4");
            return Done(g);
        }

        public static ImageSource Mic(Brush b, bool muted)
        {
            var g = New();
            Stroke(g, b, 2, "M9 6.2A3 3 0 0 1 15 6.2V11.6A3 3 0 0 1 9 11.6Z");
            Stroke(g, b, 2, "M5.6 11.2A6.4 6.4 0 0 0 18.4 11.2M12 17.6V20.6");
            if (muted) Stroke(g, b, 2, "M4.5 3.5L19.5 20.5");
            return Done(g);
        }

        /// <summary>Waves follow the level; muted shows a cross.</summary>
        public static ImageSource Speaker(Brush b, double level, bool muted)
        {
            var g = New();
            g.Children.Add(new GeometryDrawing(b, P(b, 1.2), Geometry.Parse("M3.6 9.4H7.2L11.6 5.6V18.4L7.2 14.6H3.6Z")));
            if (muted) Stroke(g, b, 2, "M15.4 9.4L20.6 14.6M20.6 9.4L15.4 14.6");
            else
            {
                if (level > 0.01) Stroke(g, b, 2, "M15 9.2A4 4 0 0 1 15 14.8");
                if (level > 0.33) Stroke(g, b, 2, "M17.8 6.6A7.6 7.6 0 0 1 17.8 17.4");
            }
            return Done(g);
        }

        public static ImageSource Sun(Brush b)
        {
            var g = New();
            g.Children.Add(new GeometryDrawing(null, P(b, 2), new EllipseGeometry(new Point(12, 12), 3.6, 3.6)));
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4, c = Math.Cos(a), s = Math.Sin(a);
                Stroke(g, b, 2, string.Format(CultureInfo.InvariantCulture, "M{0:0.##} {1:0.##}L{2:0.##} {3:0.##}", 12 + c * 6.6, 12 + s * 6.6, 12 + c * 8.6, 12 + s * 8.6));
            }
            return Done(g);
        }

        public static ImageSource Battery(Brush outline, Brush level, int pct, bool charging)
        {
            var g = New();
            g.Children.Add(new GeometryDrawing(null, P(outline, 1.5), new RectangleGeometry(new Rect(2.5, 7, 17, 10), 2.4, 2.4)));
            Stroke(g, outline, 1.8, "M21.6 10.6V13.4");
            double w = 13 * Math.Max(0.06, Math.Min(1, pct / 100.0));
            g.Children.Add(new GeometryDrawing(level, null, new RectangleGeometry(new Rect(4.5, 9, w, 6), 1.2, 1.2)));
            if (charging) g.Children.Add(new GeometryDrawing(Glyphs.Solid(Color.FromRgb(0x0B, 0x10, 0x20)), P(outline, 0.9), Geometry.Parse("M11.8 8.2L8.6 12.4H11.2L10.4 15.8L13.6 11.6H11Z")));
            return Done(g);
        }

        public static ImageSource Chevron(Brush b)
        {
            var g = New();
            Stroke(g, b, 2.4, "M9 5.5L15.5 12L9 18.5");
            return Done(g);
        }
    }
}
