using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Bontot
{
    /// <summary>Settings window: every change applies to the dock at once and is saved shortly after.</summary>
    internal sealed class SettingsWindow : Window
    {
        const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <SolidColorBrush x:Key='Accent' Color='#5CC8FF'/>
  <SolidColorBrush x:Key='Ink' Color='#EEF2FF'/>
  <SolidColorBrush x:Key='Dim' Color='#8A96B8'/>
  <SolidColorBrush x:Key='Card' Color='#1A1F33'/>
  <SolidColorBrush x:Key='CardEdge' Color='#2A3150'/>
  <SolidColorBrush x:Key='Well' Color='#262D48'/>
  <SolidColorBrush x:Key='WellHot' Color='#333C5E'/>

  <Style x:Key='Ghost' TargetType='RepeatButton'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='IsTabStop' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Fill' TargetType='RepeatButton' BasedOn='{StaticResource Ghost}'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='RepeatButton'>
          <Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='{StaticResource Accent}' VerticalAlignment='Center'/></Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Knob' TargetType='Thumb'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Width' Value='18'/>
    <Setter Property='Height' Value='18'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Thumb'>
          <Grid Background='Transparent'>
            <Ellipse x:Name='E' Width='16' Height='16' Fill='#F2F5FF' Stroke='{StaticResource Accent}' StrokeThickness='2'>
              <Ellipse.Effect><DropShadowEffect BlurRadius='8' ShadowDepth='1' Opacity='0.5'/></Ellipse.Effect>
            </Ellipse>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='E' Property='Fill' Value='White'/></Trigger>
            <Trigger Property='IsDragging' Value='True'><Setter TargetName='E' Property='Fill' Value='{StaticResource Accent}'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='Slider'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Height' Value='24'/>
    <Setter Property='IsMoveToPointEnabled' Value='True'/>
    <Setter Property='Focusable' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Slider'>
          <Grid Background='Transparent'>
            <Border Height='4' CornerRadius='2' Background='{StaticResource CardEdge}' VerticalAlignment='Center' Margin='1,0'/>
            <Track x:Name='PART_Track'>
              <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource Fill}'/></Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource Ghost}'/></Track.IncreaseRepeatButton>
              <Track.Thumb><Thumb Style='{StaticResource Knob}'/></Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- toggle switch -->
  <Style TargetType='CheckBox'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='CheckBox'>
          <Border x:Name='Tr' Width='40' Height='22' CornerRadius='11' Background='{StaticResource CardEdge}' BorderBrush='#3A4466' BorderThickness='1'>
            <Ellipse x:Name='Kn' Width='14' Height='14' Fill='#B9C4E4' HorizontalAlignment='Left' Margin='3,0,0,0'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='Tr' Property='Background' Value='{StaticResource Accent}'/>
              <Setter TargetName='Tr' Property='BorderBrush' Value='{StaticResource Accent}'/>
              <Setter TargetName='Kn' Property='HorizontalAlignment' Value='Right'/>
              <Setter TargetName='Kn' Property='Margin' Value='0,0,3,0'/>
              <Setter TargetName='Kn' Property='Fill' Value='#0B1020'/>
            </Trigger>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Tr' Property='BorderBrush' Value='#8A96B8'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Tr' Property='BorderBrush' Value='#EEF2FF'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- segmented control (position) -->
  <Style x:Key='Segment' TargetType='RadioButton'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='{StaticResource Ink}'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='RadioButton'>
          <Border x:Name='Bd' CornerRadius='7' Padding='0,7' Margin='2' Background='Transparent'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' RecognizesAccessKey='False'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{StaticResource WellHot}'/></Trigger>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{StaticResource Accent}'/>
              <Setter Property='Foreground' Value='#0B1020'/>
              <Setter Property='FontWeight' Value='SemiBold'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='Button'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='{StaticResource Ink}'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Padding' Value='12,6'/>
    <Setter Property='FontSize' Value='12.5'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='Bd' CornerRadius='7' Background='{StaticResource Well}' Padding='{TemplateBinding Padding}' BorderThickness='1' BorderBrush='Transparent'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' RecognizesAccessKey='False'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{StaticResource WellHot}'/></Trigger>
            <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Background' Value='{StaticResource CardEdge}'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='{StaticResource Accent}'/></Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
    <Setter Property='Foreground' Value='#0B1020'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='Bd' CornerRadius='7' Background='{StaticResource Accent}' Padding='{TemplateBinding Padding}'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' RecognizesAccessKey='False'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.88'/></Trigger>
            <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.7'/></Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Link' TargetType='Button' BasedOn='{StaticResource {x:Type Button}}'>
    <Setter Property='Foreground' Value='{StaticResource Accent}'/>
    <Setter Property='Padding' Value='4,2'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border Background='Transparent' Padding='{TemplateBinding Padding}'>
            <TextBlock x:Name='T' Text='{TemplateBinding Content}' Foreground='{TemplateBinding Foreground}'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='T' Property='TextDecorations' Value='Underline'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='ListBox'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Background' Value='#0E1222'/>
    <Setter Property='Foreground' Value='{StaticResource Ink}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ListBox'>
          <Border CornerRadius='8' Background='{TemplateBinding Background}' BorderBrush='{StaticResource CardEdge}' BorderThickness='1' Padding='4'>
            <ScrollViewer Focusable='False' HorizontalScrollBarVisibility='Disabled'><ItemsPresenter/></ScrollViewer>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ListBoxItem'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='{StaticResource Ink}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ListBoxItem'>
          <Border x:Name='Bd' CornerRadius='6' Padding='8,6' Background='Transparent' Margin='0,1'>
            <ContentPresenter/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#1F2640'/></Trigger>
            <Trigger Property='IsSelected' Value='True'><Setter TargetName='Bd' Property='Background' Value='#335CC8FF'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key='Field' TargetType='TextBox'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='{StaticResource Ink}'/>
    <Setter Property='CaretBrush' Value='{StaticResource Ink}'/>
    <Setter Property='SelectionBrush' Value='{StaticResource Accent}'/>
    <Setter Property='FontFamily' Value='Consolas, Segoe UI'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TextBox'>
          <Border x:Name='Bd' CornerRadius='7' Background='{StaticResource Well}' BorderBrush='{StaticResource CardEdge}' BorderThickness='1' Padding='8,5'>
            <ScrollViewer x:Name='PART_ContentHost' Focusable='False' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{StaticResource WellHot}'/></Trigger>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='{StaticResource Accent}'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key='Bar' TargetType='Thumb'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value><ControlTemplate TargetType='Thumb'><Border CornerRadius='3' Background='#3A4466' Margin='1'/></ControlTemplate></Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ScrollBar'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Width' Value='8'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ScrollBar'>
          <Grid Background='Transparent' Margin='0,2'>
            <Track x:Name='PART_Track' IsDirectionReversed='True'>
              <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource Ghost}' Command='ScrollBar.PageUpCommand'/></Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource Ghost}' Command='ScrollBar.PageDownCommand'/></Track.IncreaseRepeatButton>
              <Track.Thumb><Thumb Style='{StaticResource Bar}'/></Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

        static readonly Color[] Accents =
        {
            Color.FromRgb(0x5C, 0xC8, 0xFF), Color.FromRgb(0x7C, 0x9C, 0xFF), Color.FromRgb(0xC0, 0x8C, 0xFF), Color.FromRgb(0xFF, 0x7E, 0xB3),
            Color.FromRgb(0xFF, 0x8A, 0x5C), Color.FromRgb(0xFF, 0xC8, 0x5C), Color.FromRgb(0x5C, 0xE6, 0xA0), Color.FromRgb(0x4D, 0xD9, 0xD3),
            Color.FromRgb(0xE6, 0xEA, 0xF5)
        };
        static readonly Color[] Tints =
        {
            Color.FromRgb(0x12, 0x16, 0x26), Color.FromRgb(0x0B, 0x0D, 0x14), Color.FromRgb(0x1C, 0x1C, 0x22), Color.FromRgb(0x0E, 0x1A, 0x33),
            Color.FromRgb(0x1E, 0x14, 0x2A), Color.FromRgb(0x0F, 0x20, 0x1C), Color.FromRgb(0x2A, 0x1A, 0x14), Color.FromRgb(0x2E, 0x33, 0x44)
        };
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        readonly DockWindow dock;
        readonly DispatcherTimer saveTimer;
        readonly Dictionary<string, FrameworkElement> ctl = new Dictionary<string, FrameworkElement>();
        readonly Dictionary<string, Action> readers = new Dictionary<string, Action>();   // config -> control
        ListBox pinList;
        bool syncing, adminBusy;
        IntPtr hwnd;
        TextBlock adminNote;
        ScrollViewer page;
        DispatcherTimer liveColor;                // coalesces colour-wheel drags into one dock update per frame
        Popup colorPop;
        FrameworkElement islandCard, recordCard;
        TextBlock islandStatus;

        public SettingsWindow(DockWindow dock)
        {
            this.dock = dock;
            Title = Program.Title + " settings";
            Width = 790; Height = 660; MinWidth = 440; MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Glyphs.Solid(Color.FromRgb(0x14, 0x18, 0x29));
            Foreground = Glyphs.Solid(Color.FromRgb(0xEE, 0xF2, 0xFF));
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12.5;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            saveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            saveTimer.Interval = TimeSpan.FromMilliseconds(500);
            saveTimer.Tick += delegate { saveTimer.Stop(); Config.SaveSettings(); };
            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Tracker.ShowOwn(hwnd, true);   // in the dock like any app window (the dock's own windows are left out otherwise)
                int one = 1, caption = 0x00291814, edge = 0x00503A2A;   // COLORREF (BGR) of #141829 / #2A3A50
                Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref one, 4);
                Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref caption, 4);
                Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref edge, 4);
            };
            Closed += delegate { if (hwnd != IntPtr.Zero) Tracker.ShowOwn(hwnd, false); };
            PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Close(); };
            Closing += delegate { if (saveTimer.IsEnabled) { saveTimer.Stop(); Config.SaveSettings(); } };
            if (dock != null && dock.Island != null)
            {
                Action status = OnIslandStatus;
                dock.Island.StatusChanged += status;
                Closed += delegate { if (dock.Island != null) dock.Island.StatusChanged -= status; };
            }
            Build();
        }

        // ---------- building ----------

        void Build()
        {
            string hex = Config.Hex(Config.Accent).Substring(1);
            Resources = (ResourceDictionary)XamlReader.Parse(Xaml.Replace("5CC8FF", hex));
            ctl.Clear();
            readers.Clear();

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // header
            var head = new DockPanel { Margin = new Thickness(26, 20, 26, 10) };
            var folder = new Button { Content = "Open settings folder", Style = (Style)Resources["Link"], VerticalAlignment = VerticalAlignment.Center };
            folder.Click += delegate { Open(Config.Dir); };
            DockPanel.SetDock(folder, System.Windows.Controls.Dock.Right);
            head.Children.Add(folder);
            var titles = new StackPanel();
            var tt = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold };
            tt.Inlines.Add(new System.Windows.Documents.Run(Program.Title));
            tt.Inlines.Add(new System.Windows.Documents.Run("  settings") { Foreground = Dim(), FontWeight = FontWeights.Normal, FontSize = 16 });
            titles.Children.Add(tt);
            titles.Children.Add(new TextBlock { Text = "Changes apply to the dock right away and are saved automatically.", Foreground = Dim(), Margin = new Thickness(0, 2, 0, 0) });
            head.Children.Add(titles);
            root.Children.Add(head);

            // cards in two columns
            var cols = new Grid { Margin = new Thickness(20, 0, 8, 0) };
            cols.ColumnDefinitions.Add(new ColumnDefinition());
            cols.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new StackPanel();
            var right = new StackPanel();
            Grid.SetColumn(right, 1);
            cols.Children.Add(left);
            cols.Children.Add(right);
            BuildPosition(Card(left, "Position", "Which screen edge the dock lives on"));
            BuildBehaviour(Card(left, "Behaviour", "Shortcuts, Windows and app menus"));
            BuildItems(Card(left, "Built-in items", "Start and File Explorer are always there"));
            BuildLook(Card(right, "Look", "Size, colours and glass"));
            BuildPins(Card(right, "Pinned apps", "Dock order from top/left to bottom/right"));
            BuildIsland(Card(right, "Media island", "What's playing in any app, at the top of the screen"));
            BuildRecording(Card(left, "Screen recording", "Click the dock item for the recording bar · " + RecShortcut.Record));
            var sv = new ScrollViewer { Content = cols, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0) };
            sv.PanningMode = PanningMode.VerticalOnly;
            page = sv;
            Grid.SetRow(sv, 1);
            root.Children.Add(sv);

            // footer
            var foot = new DockPanel { Margin = new Thickness(26, 10, 26, 18) };
            var reset = new Button { Content = "Reset look & behaviour" };
            reset.Click += delegate
            {
                Config.Defaults();
                ExplorerMenu.Apply(Config.ExplorerMenu);
                dock.ApplyWinKeys();
                dock.ApplyTaskbarNow();
                if (dock.Island != null) dock.Island.ApplyConfig();
                Rebuild();
                dock.RestyleSoon();
                SaveSoon();
            };
            foot.Children.Add(reset);
            var about = new TextBlock { Foreground = Dim(), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right };
            about.Text = Program.Title + "  ·  Ctrl+Alt+D opens the dock with the keyboard  ·  Bontot.exe --restore-taskbar brings the taskbar back";
            about.TextWrapping = TextWrapping.Wrap;
            about.Margin = new Thickness(18, 0, 0, 0);
            foot.Children.Add(about);
            Grid.SetRow(foot, 2);
            root.Children.Add(foot);

            Content = root;
            SyncFromConfig();
        }

        /// <summary>Rebuilds the page (after an accent change the styles carry the new colour).</summary>
        void Rebuild()
        {
            double offset = page != null ? page.VerticalOffset : 0;
            Build();
            // keep the user where they were (the accent lives in the Look card, below the fold on small windows)
            if (offset > 0) Dispatcher.BeginInvoke(new Action(delegate { if (page != null) page.ScrollToVerticalOffset(offset); }), DispatcherPriority.Loaded);
        }

        Brush Dim() { return (Brush)Resources["Dim"]; }

        StackPanel Card(Panel host, string title, string sub)
        {
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold });
            body.Children.Add(new TextBlock { Text = sub, Foreground = Dim(), FontSize = 11.5, Margin = new Thickness(0, 1, 0, 12) });
            var card = new Border
            {
                Background = (Brush)Resources["Card"], BorderBrush = (Brush)Resources["CardEdge"], BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 14, 18, 12), Margin = new Thickness(6, 6, 6, 6), Child = body
            };
            host.Children.Add(card);
            return body;
        }

        Slider SliderRow(Panel card, string key, string label, double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> fmt)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = label });
            var val = new TextBlock { Foreground = (Brush)Resources["Accent"], FontSize = 11.5, VerticalAlignment = VerticalAlignment.Bottom };
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            var s = new Slider { Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true, Margin = new Thickness(-1, 2, -1, 0) };
            Grid.SetRow(s, 1);
            Grid.SetColumnSpan(s, 2);
            g.Children.Add(s);
            s.ValueChanged += delegate
            {
                val.Text = fmt(s.Value);
                if (syncing) return;
                set(s.Value);
            };
            readers[key] = delegate { s.Value = get(); val.Text = fmt(s.Value); };
            ctl[key] = s;
            card.Children.Add(g);
            return s;
        }

        CheckBox ToggleRow(Panel card, string key, string label, string hint, Func<bool> get, Action<bool> set)
        {
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5), LastChildFill = true };
            var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            DockPanel.SetDock(cb, System.Windows.Controls.Dock.Right);
            row.Children.Add(cb);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = label });
            if (hint != null) text.Children.Add(new TextBlock { Text = hint, Foreground = Dim(), FontSize = 11, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(text);
            row.Background = Brushes.Transparent;
            row.Cursor = Cursors.Hand;
            row.MouseLeftButtonUp += delegate(object o, MouseButtonEventArgs e) { if (e.OriginalSource != cb && cb.IsEnabled) cb.IsChecked = !(cb.IsChecked ?? false); };
            RoutedEventHandler h = delegate { if (!syncing) set(cb.IsChecked ?? false); };
            cb.Checked += h;
            cb.Unchecked += h;
            readers[key] = delegate { cb.IsChecked = get(); };
            ctl[key] = cb;
            card.Children.Add(row);
            return cb;
        }

        /// <summary>A colour well (swatch + hex). Clicking it opens a popover with a colour wheel; the dock follows live.
        /// <paramref name="done"/> runs when the popover closes (the accent then re-themes this window and the menus).</summary>
        void ColorRow(Panel card, string key, string label, string hint, Color[] suggestions, Func<Color> get, Action<Color> set, Action done, Func<Color, string> note)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var chip = new Border { Width = 30, Height = 20, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), BorderBrush = Glyphs.Solid(Color.FromArgb(64, 255, 255, 255)) };
            // Consolas, not Cascadia Mono: Windows Terminal supplies Cascadia as a package font, and once Terminal
            // updates, a dock started earlier still points at the removed package folder and text layout throws.
            var code = new TextBlock { FontFamily = new FontFamily("Consolas, Segoe UI"), FontSize = 12, Margin = new Thickness(9, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
            var face = new StackPanel { Orientation = Orientation.Horizontal };
            face.Children.Add(chip);
            face.Children.Add(code);
            var well = new Button { Content = face, Padding = new Thickness(5, 5, 9, 5), ToolTip = "Choose any colour" };
            System.Windows.Automation.AutomationProperties.SetName(well, label);
            DockPanel.SetDock(well, System.Windows.Controls.Dock.Right);
            row.Children.Add(well);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = label });
            if (hint != null) text.Children.Add(new TextBlock { Text = hint, Foreground = Dim(), FontSize = 11 });
            row.Children.Add(text);
            card.Children.Add(row);

            Action show = delegate
            {
                Color c = get();
                chip.Background = Glyphs.Solid(c);
                code.Text = Config.Hex(c);
            };
            readers[key] = show;
            ctl[key] = well;

            well.Click += delegate
            {
                bool fromKeys = Keyboard.IsKeyDown(Key.Enter) || Keyboard.IsKeyDown(Key.Space);
                var picker = new ColorPicker(get(), suggestions, note, Resources);
                picker.Changed += delegate(Color c)
                {
                    set(c);
                    chip.Background = Glyphs.Solid(c);
                    code.Text = Config.Hex(c);
                    LiveColor();
                };
                var box = new Border
                {
                    Child = picker, Padding = new Thickness(16, 16, 16, 14), CornerRadius = new CornerRadius(14),
                    Background = Glyphs.Solid(Color.FromRgb(0x1E, 0x24, 0x3B)), BorderBrush = (Brush)Resources["CardEdge"], BorderThickness = new Thickness(1),
                    Margin = new Thickness(6, 2, 16, 18)
                };
                OpenColorPopup(well, box, picker, fromKeys, done);
            };
        }

        void OpenColorPopup(Button well, Border box, ColorPicker picker, bool fromKeys, Action done)
        {
            if (colorPop != null) colorPop.IsOpen = false;
            TextElement.SetForeground(box, (Brush)Resources["Ink"]);
            TextElement.SetFontFamily(box, FontFamily);
            TextElement.SetFontSize(box, 12.5);
            TextOptions.SetTextFormattingMode(box, TextFormattingMode.Display);
            box.Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.55, RenderingBias = RenderingBias.Performance };
            var pop = new Popup
            {
                Child = box, PlacementTarget = well, Placement = PlacementMode.Custom, AllowsTransparency = true, StaysOpen = false,
                PopupAnimation = PopupAnimation.None
            };
            // under the well, right edges aligned; above it when there is no room below
            pop.CustomPopupPlacementCallback = delegate(Size popup, Size target, Point offset)
            {
                return new[]
                {
                    new CustomPopupPlacement(new Point(target.Width - popup.Width + 16, target.Height - 2), PopupPrimaryAxis.Horizontal),
                    new CustomPopupPlacement(new Point(target.Width - popup.Width + 16, -popup.Height + 4), PopupPrimaryAxis.Horizontal)
                };
            };
            box.PreviewKeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; pop.IsOpen = false; } };
            pop.Closed += delegate
            {
                if (colorPop == pop) colorPop = null;
                if (liveColor != null && liveColor.IsEnabled) liveColor.Stop();
                if (dock != null) dock.Recolor(true);
                SaveSoon();
                if (done != null) done();
                well.Focus();
            };
            colorPop = pop;
            pop.IsOpen = true;
            if (SystemParameters.ClientAreaAnimation)
            {
                var sc = new ScaleTransform(0.96, 0.96);
                box.RenderTransform = sc;
                box.RenderTransformOrigin = new Point(1, 0);
                box.Opacity = 0;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var dur = new Duration(TimeSpan.FromMilliseconds(150));
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
                box.BeginAnimation(OpacityProperty, new DoubleAnimation(1, new Duration(TimeSpan.FromMilliseconds(110))));
            }
            if (fromKeys) picker.FocusWheel();
        }

        /// <summary>At most one dock recolour per frame while the wheel is dragged.</summary>
        void LiveColor()
        {
            SaveSoon();
            if (dock == null) return;
            if (liveColor == null)
            {
                liveColor = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
                liveColor.Tick += delegate { liveColor.Stop(); dock.Recolor(false); };
            }
            if (!liveColor.IsEnabled) liveColor.Start();
        }

        /// <summary>Warns when the accent would be hard to see on the dock (clock minutes, running dots).</summary>
        static string AccentNote(Color c)
        {
            return ColorPicker.Contrast(c, Config.Tint) < 2.2 ? "Hard to see on the dock's background colour." : null;
        }

        /// <summary>Warns when the background is so light that the white clock and labels lose contrast.</summary>
        static string TintNote(Color c)
        {
            return ColorPicker.Contrast(c, Color.FromRgb(0xF2, 0xF5, 0xFF)) < 3 ? "Light backgrounds make the clock and labels hard to read." : null;
        }

        static string Px(double v) { return v.ToString("0", Inv) + " px"; }
        static string Pct(double v) { return Math.Round(v * 100).ToString(Inv) + "%"; }
        static string Ms(double v) { return v.ToString("0", Inv) + " ms"; }

        void BuildPosition(StackPanel card)
        {
            var box = new Border { Background = (Brush)Resources["Well"], CornerRadius = new CornerRadius(9), Padding = new Thickness(2) };
            var grid = new UniformGrid { Rows = 1, Columns = 4 };
            var buttons = new List<RadioButton>();
            foreach (Side s in new[] { Side.Left, Side.Bottom, Side.Right, Side.Top })
            {
                Side to = s;
                var rb = new RadioButton { Content = s.ToString(), Style = (Style)Resources["Segment"], GroupName = "side", Tag = s };
                rb.Checked += delegate
                {
                    if (syncing) return;
                    dock.MoveTo(to);
                    if (readers.ContainsKey("islandstate")) readers["islandstate"]();   // Auto may move the island to the other edge
                };
                grid.Children.Add(rb);
                buttons.Add(rb);
            }
            box.Child = grid;
            card.Children.Add(box);
            readers["side"] = delegate { foreach (var b in buttons) b.IsChecked = (Side)b.Tag == Config.Position; };
            card.Children.Add(new TextBlock
            {
                Text = "Touch that edge to slide the dock out. The top and right edges wait a little longer so tabs and scrollbars don't trigger it.",
                Foreground = Dim(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 14)
            });
            SliderRow(card, "reveal", "Reveal delay", 0, 800, 25, () => Config.RevealDelay, v => { Config.RevealDelay = (int)v; SaveSoon(); }, Ms);
        }

        void BuildLook(StackPanel card)
        {
            SliderRow(card, "icon", "Icon size", 20, 48, 1, () => Config.IconSize, v => { Config.IconSize = v; Restyle(); }, Px);
            SliderRow(card, "grow", "Hover magnification", 0, 1, 0.05, () => Config.Grow, v => { Config.Grow = v; Restyle(); }, Pct);
            SliderRow(card, "gap", "Spacing between icons", 2, 16, 1, () => Config.Gap, v => { Config.Gap = v; Restyle(); }, Px);
            SliderRow(card, "pad", "Dock padding", 3, 14, 1, () => Config.Pad, v => { Config.Pad = v; Restyle(); }, Px);
            SliderRow(card, "glass", "Background opacity", 0.1, 0.95, 0.05, () => Config.Glass, v => { Config.Glass = v; Restyle(); }, Pct);
            ColorRow(card, "tint", "Background colour", "The dock's glass", Tints, () => Config.Tint, c => Config.Tint = c, null, TintNote);
            ColorRow(card, "accent", "Accent colour", "Clock, dots, focus rings and menus", Accents, () => Config.Accent, c => Config.Accent = c,
                delegate { Rebuild(); }, AccentNote);
            ToggleRow(card, "outline", "Light outline", "A thin highlight around the dock", () => Config.Outline, v => { Config.Outline = v; Restyle(); });
            card.Children.Add(new Border { Height = 6 });
            SliderRow(card, "radius", "Corner radius", 0.15, 1, 0.05, () => Config.Radius, v => { Config.Radius = v; Restyle(); },
                v => v >= 0.999 ? "Capsule" : Pct(v));
            var blur = ToggleRow(card, "blur", "Blur behind the dock", null, () => Config.Blur, v => { Config.Blur = v; Restyle(); });
            var blurHint = new TextBlock { Foreground = Dim(), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -3, 34, 4) };
            card.Children.Add(blurHint);
            readers["blur"] = delegate
            {
                bool sysOff = !Backdrop.TransparencyOn || SystemParameters.HighContrast;
                blur.IsChecked = Config.Blur;
                blur.IsEnabled = !sysOff;
                blurHint.Text = sysOff
                    ? "Off because Windows transparency effects are off (Settings › Personalization › Colors)."
                    : "Frosted glass of what's behind the dock. Lower the background opacity to see more of it.";
            };
        }

        void BuildBehaviour(StackPanel card)
        {
            ToggleRow(card, "winkeys", "Win+1…9 open dock items", "Follows the dock order; hold Win to see the numbers", () => Config.WinNumberKeys,
                v => { Config.WinNumberKeys = v; dock.ApplyWinKeys(); SaveSoon(); });
            ToggleRow(card, "previews", "Window previews", "Rest the pointer on a running app to see its windows live; click one to switch to it", () => Config.Previews,
                v => { Config.Previews = v; SaveSoon(); });
            ToggleRow(card, "followscreens", "Follow me to other screens", "With more than one screen, rest the pointer on another screen's dock edge to bring the dock there", () => Config.FollowScreens,
                v => { Config.FollowScreens = v; SaveSoon(); });
            var auto = ToggleRow(card, "autostart", "Start with Windows", null, () => Config.Autostart, v => { Config.Autostart = v; });
            readers["autostart"] = delegate { auto.IsChecked = Config.Autostart; auto.IsEnabled = !Elevation.TaskInstalledCached; };
            BuildAdmin(card);
            ToggleRow(card, "taskbar", "Show the Windows taskbar too", "Off hides it; Start, search and quick settings still open from the dock",
                () => Config.ShowNativeTaskbar, v => { Config.ShowNativeTaskbar = v; dock.ApplyTaskbarNow(); SaveSoon(); });
            ToggleRow(card, "explorermenu", "“Pin to " + Program.Title + "” in File Explorer",
                "Right-click an app or a shortcut (Windows 11: under “Show more options”)",
                () => Config.ExplorerMenu, v => { Config.ExplorerMenu = v; ExplorerMenu.Apply(v); SaveSoon(); });
            card.Children.Add(new Border { Height = 8 });
            SliderRow(card, "jump", "Recent items per app menu", 0, 15, 1, () => Config.JumpItems, v => { Config.JumpItems = (int)v; SaveSoon(); },
                v => v <= 0 ? "off" : v.ToString("0", Inv));
            card.Children.Add(new TextBlock
            {
                Text = "Right-click an app for its recent projects, files and tasks (the taskbar jump list).",
                Foreground = Dim(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -2, 0, 0)
            });
        }

        /// <summary>Admin mode: Bontot starts from a Task Scheduler task with the highest rights, so Win+1…9 and the
        /// dock keep working while an elevated app (Task Manager, an admin terminal) is in front. Apps started from
        /// the dock still run with normal rights.</summary>
        void BuildAdmin(StackPanel card)
        {
            var cb = ToggleRow(card, "admin", "Work above admin apps",
                "Shortcuts keep working while an app that runs as administrator is in front. Windows asks for permission once.",
                () => Elevation.TaskInstalledCached, SetAdminMode);
            adminNote = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -2, 34, 4) };
            card.Children.Add(adminNote);
            bool can = Elevation.CanElevate;
            readers["admin"] = delegate
            {
                cb.IsChecked = Elevation.TaskInstalledCached;
                cb.IsEnabled = !adminBusy && (can || Elevation.TaskInstalledCached);
                if (!adminBusy) AdminStatus(can || Elevation.TaskInstalledCached ? null : "Needs an administrator account.", false);
            };
        }

        /// <summary>The line under the admin toggle: what is true right now, or what just went wrong.</summary>
        void AdminStatus(string text, bool problem)
        {
            if (adminNote == null) return;
            if (text == null)
            {
                bool task = Elevation.TaskInstalledCached, up = Elevation.IsElevated;
                if (task && up) text = "On. Apps you open from the dock still start without admin rights.";
                else if (task) { text = "Set up. It takes effect the next time you sign in."; problem = true; }
                else if (up) text = "Bontot is running as administrator now, but won't start that way at sign-in.";
                else text = "";
            }
            adminNote.Text = text;
            adminNote.Foreground = problem ? Glyphs.Solid(Color.FromRgb(0xFF, 0xB4, 0x6B)) : Dim();
            adminNote.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        void SetAdminMode(bool on)
        {
            if (adminBusy || on == Elevation.TaskInstalledCached) return;
            adminBusy = true;
            var cb = (CheckBox)ctl["admin"];
            cb.IsEnabled = false;
            AdminStatus(on ? (Elevation.IsElevated ? "Turning on…" : "Waiting for your permission…") : "Turning off…", false);
            ThreadPool.QueueUserWorkItem(delegate
            {
                int code;
                bool installed;
                try
                {
                    if (Elevation.IsElevated) code = on ? Elevation.InstallTask() : Elevation.UninstallTask();
                    else code = Elevation.RunElevatedAndWait(on ? "--install-task \"" + System.Security.Principal.WindowsIdentity.GetCurrent().Name + "\"" : "--uninstall-task");
                }
                catch (Exception ex) { Program.Log(ex); code = -1; }
                try { installed = Elevation.TaskInstalled; }   // ask Task Scheduler, the helper ran in another process
                catch (Exception ex) { Program.Log(ex); installed = !on; }
                Dispatcher.BeginInvoke(new Action(delegate { AdminDone(on, code, installed); }));
            });
        }

        void AdminDone(bool on, int code, bool installed)
        {
            adminBusy = false;
            var cb = (CheckBox)ctl["admin"];
            cb.IsEnabled = true;
            syncing = true;
            try { cb.IsChecked = installed; if (readers.ContainsKey("autostart")) readers["autostart"](); }
            finally { syncing = false; }
            if (installed != on)
            {
                if (code == Elevation.Cancelled) AdminStatus("Cancelled. Nothing was changed.", false);
                else if (code == 12) AdminStatus("Permission came from a different account. Admin mode needs your own administrator account.", true);
                else
                {
                    Program.Log("Admin mode " + (on ? "on" : "off") + " failed, code " + code);
                    AdminStatus("Couldn't change admin mode (code " + code + "). Details are in error.log in the settings folder.", true);
                }
                return;
            }
            if (on == Elevation.IsElevated || dock == null) { AdminStatus(null, false); return; }
            // switch the running dock to the new mode: a small helper waits for this process to end, then starts it again
            AdminStatus("Restarting Bontot…", false);
            try
            {
                if (saveTimer.IsEnabled) { saveTimer.Stop(); }
                Config.SaveSettings();
                File.WriteAllText(Path.Combine(Config.Dir, Program.ReopenFlag), "");
                if (Elevation.Relaunch(on)) { dock.ExitApp(); return; }
            }
            catch (Exception ex) { Program.Log(ex); }
            AdminStatus("Saved, but Bontot couldn't restart itself. Quit and start it again to apply.", true);
        }

        void BuildItems(StackPanel card)
        {
            ToggleRow(card, "terminal", "Terminal", null, () => Config.ShowTerminal, v => { Config.ShowTerminal = v; Restyle(); });
            ToggleRow(card, "settings", "Settings", null, () => Config.ShowSettings, v => { Config.ShowSettings = v; Restyle(); });
            ToggleRow(card, "downloads", "Downloads stack", "Click it to see your newest downloads in a grid", () => Config.ShowDownloads, v => { Config.ShowDownloads = v; Restyle(); });
            ToggleRow(card, "recycle", "Recycle Bin", "Shows when it has items; right-click to empty", () => Config.ShowRecycle, v => { Config.ShowRecycle = v; Restyle(); });
            ToggleRow(card, "quick", "Quick settings", "Wi‑Fi, Bluetooth, microphone, sound and brightness in one click", () => Config.ShowQuick, v => { Config.ShowQuick = v; Restyle(); });
            ToggleRow(card, "tray", "System tray", "Apps running in the background (VPN, chat, sync): click for the app, right-click for its menu · Win+B. The Windows taskbar keeps its own while it is shown.",
                () => Config.ShowTray, v => { Config.ShowTray = v; Restyle(); });
            ToggleRow(card, "record", "Screen recording", "The screen, a window or a part of it, with your camera and sound · click it for the recording bar, or " + RecShortcut.Record,
                () => Config.ShowRecord, v => { Config.ShowRecord = v; Restyle(); });
            ToggleRow(card, "desktops", "Virtual desktops", "Shows the desktop you're on while you have two or more · click for Task view, right-click to switch",
                () => Config.ShowDesktops, v => { Config.ShowDesktops = v; Restyle(); });
            ToggleRow(card, "clock", "Clock & battery", null, () => Config.ShowClock, v => { Config.ShowClock = v; Restyle(); });

            // folder stacks: listed here to remove; added from the dock or File Explorer
            card.Children.Add(new TextBlock { Text = "Folder stacks", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) });
            stackList = new StackPanel();
            card.Children.Add(stackList);
            card.Children.Add(new TextBlock
            {
                Text = "Drop a folder on an empty part of the dock, or right-click a folder in File Explorer and choose “Add to " + Program.Title + " as a stack”. "
                    + "Drop files on a stack to move them into its folder.",
                Foreground = Dim(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
            });
            readers["stacks"] = FillStacks;
        }

        StackPanel stackList;

        void FillStacks()
        {
            stackList.Children.Clear();
            if (Config.Stacks.Count == 0)
            {
                stackList.Children.Add(new TextBlock { Text = "None yet", Foreground = Dim(), FontSize = 12 });
                return;
            }
            foreach (string dir in Config.Stacks)
            {
                string d = dir;
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var remove = new Button { Content = "Remove", Padding = new Thickness(10, 3, 10, 3) };
                remove.Click += delegate { dock.RemoveStack(d); };
                DockPanel.SetDock(remove, System.Windows.Controls.Dock.Right);
                row.Children.Add(remove);
                var img = ShellInfo.Icon(d, 32);
                if (img != null) row.Children.Add(new Image { Source = img, Width = 18, Height = 18, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = d, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = d });
                stackList.Children.Add(row);
            }
        }

        void BuildPins(StackPanel card)
        {
            pinList = new ListBox { Height = 196 };
            card.Children.Add(pinList);
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var add = new Button { Content = "Add app…", Style = (Style)Resources["Primary"] };
            add.Click += delegate { AddPin(); };
            DockPanel.SetDock(add, System.Windows.Controls.Dock.Right);
            row.Children.Add(add);
            var up = new Button { Content = "▲", Padding = new Thickness(10, 6, 10, 6), ToolTip = "Move up", Margin = new Thickness(0, 0, 6, 0) };
            var down = new Button { Content = "▼", Padding = new Thickness(10, 6, 10, 6), ToolTip = "Move down", Margin = new Thickness(0, 0, 6, 0) };
            var remove = new Button { Content = "Remove", Margin = new Thickness(0, 0, 6, 0) };
            up.Click += delegate { MovePin(-1); };
            down.Click += delegate { MovePin(1); };
            remove.Click += delegate { RemovePin(); };
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(up); left.Children.Add(down); left.Children.Add(remove);
            row.Children.Add(left);
            card.Children.Add(row);
            pinList.SelectionChanged += delegate
            {
                bool has = pinList.SelectedIndex >= 0;
                up.IsEnabled = has && pinList.SelectedIndex > 0;
                down.IsEnabled = has && pinList.SelectedIndex < Config.Pins.Count - 1;
                remove.IsEnabled = has;
            };
            card.Children.Add(new TextBlock
            {
                Text = "Tip: drag an app along the dock to move it. Right-click a running app in the dock, or an app or shortcut in File Explorer, and choose “Pin to " + Program.Title + "”.",
                Foreground = Dim(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
            });
            readers["pins"] = FillPins;
        }

        void FillPins()
        {
            int sel = pinList.SelectedIndex;
            pinList.Items.Clear();
            foreach (var p in Config.Pins)
            {
                var row = new DockPanel();
                var img = ShellInfo.Icon(p.LaunchTarget, 32);
                if (img != null) row.Children.Add(new Image { Source = img, Width = 18, Height = 18, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                var sub = new TextBlock { Text = p.Match, Foreground = Dim(), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                DockPanel.SetDock(sub, System.Windows.Controls.Dock.Right);
                row.Children.Add(sub);
                row.Children.Add(new TextBlock { Text = p.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                pinList.Items.Add(new ListBoxItem { Content = row, Tag = p });
            }
            if (sel >= 0 && sel < pinList.Items.Count) pinList.SelectedIndex = sel;
            else pinList.SelectedIndex = -1;
        }

        void MovePin(int dir)
        {
            int i = pinList.SelectedIndex, j = i + dir;
            if (i < 0 || j < 0 || j >= Config.Pins.Count) return;
            var p = Config.Pins[i];
            Config.Pins.RemoveAt(i);
            Config.Pins.Insert(j, p);
            dock.PinsChanged();
            FillPins();
            pinList.SelectedIndex = j;
        }

        void RemovePin()
        {
            int i = pinList.SelectedIndex;
            if (i < 0 || i >= Config.Pins.Count) return;
            Config.Pins.RemoveAt(i);
            dock.PinsChanged();
            FillPins();
            pinList.SelectedIndex = Math.Min(i, Config.Pins.Count - 1);
        }

        void AddPin()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Pin an app to " + Program.Title,
                Filter = "Apps and shortcuts|*.exe;*.lnk|All files|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) != true) return;
            string error;
            Pin p = Pin.FromFile(dlg.FileName, out error);
            if (p == null)
            {
                MessageBox.Show(this, error, Program.Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            int index;
            if (Config.AddPin(p, out index))
            {
                dock.PinsChanged();
                FillPins();
            }
            pinList.SelectedIndex = index;
        }

        // ---------- media island ----------

        void BuildIsland(StackPanel card)
        {
            islandCard = (FrameworkElement)card.Parent;
            IslandWindow isl = dock.Island;
            bool avail = isl != null && isl.Available;

            var modeHint = SegmentRow(card, "islandmode", "Show",
                new[] { IslandMode.Off, IslandMode.OnDemand, IslandMode.Smart, IslandMode.Always }, new[] { "Off", "On demand", "Smart", "Always" },
                () => Config.IslandShow, v => { Config.IslandShow = v; IslandChanged(); });
            var placeHint = SegmentRow(card, "islandplace", "Position",
                new[] { IslandPlace.Auto, IslandPlace.Top, IslandPlace.Bottom }, new[] { "Auto", "Top", "Bottom" },
                () => Config.IslandWhere, v => { Config.IslandWhere = v; IslandChanged(); });
            card.Children.Add(new Border { Height = 4 });
            ToggleRow(card, "islandhover", "Open on hover", "Off: click the island to open it", () => Config.IslandHover, v => { Config.IslandHover = v; IslandChanged(); });
            ToggleRow(card, "islandpeek", "Show new tracks", "Opens for a few seconds when a song or video starts (never over full screen)",
                () => Config.IslandPeek, v => { Config.IslandPeek = v; IslandChanged(); });
            ToggleRow(card, "islandpaused", "Hide when paused", "30 seconds after you pause; it comes back when playback resumes",
                () => Config.IslandHidePaused, v => { Config.IslandHidePaused = v; IslandChanged(); });

            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var preview = new Button { Content = "Preview", Style = (Style)Resources["Link"], VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, -4, 0) };
            preview.Click += delegate { if (dock.Island != null) dock.Island.Preview(); };
            DockPanel.SetDock(preview, System.Windows.Controls.Dock.Right);
            row.Children.Add(preview);
            islandStatus = new TextBlock { Foreground = Dim(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            row.Children.Add(islandStatus);
            card.Children.Add(row);

            readers["islandstate"] = delegate
            {
                bool on = avail && Config.IslandShow != IslandMode.Off;
                string edge = isl != null && isl.Edge == Side.Bottom ? "bottom" : "top";
                ctl["islandmode"].IsEnabled = avail;
                foreach (string k in new[] { "islandplace", "islandhover", "islandpeek", "islandpaused" }) ctl[k].IsEnabled = on;
                preview.IsEnabled = on;
                switch (Config.IslandShow)
                {
                    case IslandMode.Off: modeHint.Text = "No island. Media keys and the volume flyout still control playback."; break;
                    case IslandMode.OnDemand:
                        modeHint.Text = "Stays hidden; new tracks still show for a moment.";
                        break;
                    case IslandMode.Smart:
                        modeHint.Text = "Shows while something plays, and steps aside while the app that plays is in front (you're watching it there).";
                        break;
                    default: modeHint.Text = "Shows whenever something plays, whichever app is in front."; break;
                }
                if (Config.IslandShow != IslandMode.Off)
                    modeHint.Text += " Whenever it's hidden, rest the pointer on the middle of the " + edge + " edge of the screen to bring it out."
                        + " Full-screen videos and games always hide it.";
                placeHint.Text = Config.IslandWhere == IslandPlace.Auto
                    ? "Now at the " + edge + ". Auto uses the top of the screen, or the bottom while the dock is on the top edge."
                    : Config.IslandWhere == IslandPlace.Top && Config.Position == Side.Top
                        ? "Shares the top edge with the dock: the middle opens the island, the rest of the edge opens the dock."
                        : Config.IslandWhere == IslandPlace.Bottom && Config.Position == Side.Bottom
                            ? "Shares the bottom edge with the dock: the middle opens the island, the rest of the edge opens the dock."
                            : "Centre of the " + edge + " edge.";
                islandStatus.Text = isl != null ? isl.StatusText : "The media island couldn't start. Details are in error.log in the settings folder.";
            };
        }

        /// <summary>A labelled segmented control (like the dock position) with an explanation line under it that the
        /// caller fills in from a reader.</summary>
        TextBlock SegmentRow<T>(StackPanel card, string key, string label, T[] values, string[] names, Func<T> get, Action<T> set)
        {
            card.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 2, 0, 6) });
            var box = new Border { Background = (Brush)Resources["Well"], CornerRadius = new CornerRadius(9), Padding = new Thickness(2) };
            var grid = new UniformGrid { Rows = 1, Columns = values.Length };
            var buttons = new List<RadioButton>();
            for (int i = 0; i < values.Length; i++)
            {
                T v = values[i];
                var rb = new RadioButton { Content = names[i], Style = (Style)Resources["Segment"], GroupName = key };
                rb.Checked += delegate { if (!syncing) set(v); };
                grid.Children.Add(rb);
                buttons.Add(rb);
            }
            box.Child = grid;
            card.Children.Add(box);
            var hint = new TextBlock { Foreground = Dim(), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10) };
            card.Children.Add(hint);
            readers[key] = delegate
            {
                T cur = get();
                for (int i = 0; i < values.Length; i++) buttons[i].IsChecked = EqualityComparer<T>.Default.Equals(values[i], cur);
            };
            ctl[key] = box;
            return hint;
        }

        void IslandChanged()
        {
            if (dock.Island != null) dock.Island.ApplyConfig();
            readers["islandstate"]();
            SaveSoon();
        }

        void OnIslandStatus()
        {
            if (islandStatus != null && dock.Island != null) islandStatus.Text = dock.Island.StatusText;
        }

        /// <summary>Scrolls a card into view (the island's menu opens its own settings).</summary>
        public void ShowSection(string section)
        {
            FrameworkElement card = section == "island" ? islandCard : section == "record" ? recordCard : null;
            if (card == null) return;
            Dispatcher.BeginInvoke(new Action(delegate { card.BringIntoView(); }), DispatcherPriority.Loaded);
        }

        // ---------- screen recording ----------

        /// <summary>The record key: click, then press the new keys (Esc keeps the old one, Backspace the default).</summary>
        void ShortcutRow(Panel card)
        {
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            var keys = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var box = new Button { Content = keys, Padding = new Thickness(12, 5, 12, 5), MinWidth = 120, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(box, "Recording shortcut");
            DockPanel.SetDock(box, System.Windows.Controls.Dock.Right);
            row.Children.Add(box);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = "Shortcut" });
            var hint = new TextBlock { Foreground = Dim(), FontSize = 11, TextWrapping = TextWrapping.Wrap };
            text.Children.Add(hint);
            row.Children.Add(text);
            card.Children.Add(row);

            bool listening = false;
            string problem = null;
            Action show = delegate
            {
                keys.Text = listening ? "Press keys…" : RecShortcut.Record.Replace("+", " + ");
                keys.Foreground = listening ? (Brush)Resources["Accent"] : (Brush)Resources["Ink"];
                hint.Text = problem ?? (listening
                    ? "Esc keeps the current one · Backspace goes back to Ctrl+Alt+R"
                    : "Opens the bar, records and stops. " + RecShortcut.With("P") + " pauses, " + RecShortcut.With("C") + " turns the camera on or off, " + RecShortcut.With("1…5") + " change the layout.");
                hint.Foreground = problem != null ? Glyphs.Solid(Color.FromRgb(0xFF, 0x7A, 0x6E)) : Dim();
            };
            Action<bool> listen = delegate(bool on)
            {
                if (listening == on) return;
                listening = on;
                dock.RecPauseKey(on);
                show();
            };
            readers["recshortcut"] = delegate { problem = null; show(); };
            ctl["recshortcut"] = box;
            box.Click += delegate { problem = null; listen(!listening); };
            box.LostKeyboardFocus += delegate { listen(false); };
            box.PreviewKeyDown += delegate(object o, KeyEventArgs e)
            {
                if (!listening) return;
                e.Handled = true;
                Key k = e.Key == Key.System ? e.SystemKey : e.Key;
                if (k == Key.LeftCtrl || k == Key.RightCtrl || k == Key.LeftAlt || k == Key.RightAlt || k == Key.LeftShift || k == Key.RightShift || k == Key.LWin || k == Key.RWin)
                    return;   // wait for the key that goes with them
                ModifierKeys mk = Keyboard.Modifiers;
                bool win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
                if (k == Key.Escape && mk == ModifierKeys.None) { problem = null; listen(false); return; }
                uint mods = 0, vk;
                if ((mk & ModifierKeys.Control) != 0) mods |= RecShortcut.Ctrl;
                if ((mk & ModifierKeys.Alt) != 0) mods |= RecShortcut.Alt;
                if ((mk & ModifierKeys.Shift) != 0) mods |= RecShortcut.Shift;
                if (win) mods |= RecShortcut.Win;
                if (k == Key.Back && mods == 0) { mods = RecShortcut.DefaultMods; vk = RecShortcut.DefaultKey; }
                else vk = (uint)KeyInterop.VirtualKeyFromKey(k);
                if (vk == 0) return;
                listening = false;   // the key goes back in RecSetShortcut (or below), not twice
                problem = dock.RecSetShortcut(mods, vk);
                dock.RecPauseKey(false);
                show();
                if (problem != null) { listening = true; dock.RecPauseKey(true); show(); }
            };
            show();
        }

        void BuildRecording(StackPanel card)
        {
            recordCard = (FrameworkElement)card.Parent;
            Action changed = delegate { dock.RecSettingsChanged(); SaveSoon(); };

            Section(card, "Video");
            SegmentRow(card, "recquality", "Quality", new[] { 0, 1, 2 }, new[] { "Standard", "High", "Best" }, () => Config.RecQuality, v => { Config.RecQuality = v; changed(); })
                .Text = "Best keeps fine text sharp even when a lot moves; it makes bigger files.";
            SegmentRow(card, "recres", "Size", new[] { 0, 1440, 1080, 720 }, new[] { "As on screen", "1440p", "1080p", "720p" }, () => Config.RecMaxHeight, v => { Config.RecMaxHeight = v; changed(); })
                .Text = "Larger screens are scaled down to this height; smaller ones stay as they are.";
            SegmentRow(card, "recfps", "Frame rate", new[] { 30, 60 }, new[] { "30 fps", "60 fps" }, () => Config.RecFps, v => { Config.RecFps = v; changed(); })
                .Text = "60 for motion and games, 30 for smaller files.";
            ToggleRow(card, "rechevc", "Smaller files (HEVC)", "About half the size at the same quality. Some older players and websites can't play it.", () => Config.RecHevc, v => { Config.RecHevc = v; changed(); });
            ToggleRow(card, "recpointer", "Show the pointer", null, () => Config.RecPointer, v => { Config.RecPointer = v; changed(); });
            ToggleRow(card, "recclicks", "Highlight clicks", "A ripple in your accent colour wherever you click, so viewers can follow along", () => Config.RecClicks, v => { Config.RecClicks = v; changed(); });

            Section(card, "Camera");
            ToggleRow(card, "reccam", "Camera in the recording", "Choose the camera, where it goes and its shape in the recording bar", () => Config.RecCam, v => { Config.RecCam = v; changed(); });
            SegmentRow(card, "reccamh", "Camera quality", new[] { 720, 1080 }, new[] { "720p", "1080p" }, () => Config.RecCamHeight, v => { Config.RecCamHeight = v; changed(); })
                .Text = "1080p looks better when the camera is large; 720p is lighter on older computers.";
            ToggleRow(card, "reccamiso", "Save the camera as its own file too", "The whole camera picture as “… (Camera).mp4”, starting at the same moment, for editing", () => Config.RecCamIso, v => { Config.RecCamIso = v; changed(); });
            SliderRow(card, "recsync", "Lip sync", -200, 400, 10, () => Config.RecSyncMs, v => { Config.RecSyncMs = (int)v; changed(); },
                v => v == 0 ? "automatic" : (v > 0 ? "voice " + v + " ms later" : "voice " + (-v) + " ms earlier"));

            Section(card, "Sound");
            ToggleRow(card, "recsound", "Computer sound", "What you hear: apps, videos, calls", () => Config.RecSound, v => { Config.RecSound = v; changed(); });
            ToggleRow(card, "recmic", "Microphone", "Choose which one in the recording bar", () => Config.RecMic, v => { Config.RecMic = v; changed(); });
            ToggleRow(card, "rectracks", "Separate sound tracks", "Also puts the computer's sound and the microphone on tracks of their own, for editing", () => Config.RecTracks, v => { Config.RecTracks = v; changed(); });

            Section(card, "While recording");
            ShortcutRow(card);
            SegmentRow(card, "reccount", "Countdown", new[] { 0, 3, 5, 10 }, new[] { "None", "3 s", "5 s", "10 s" }, () => Config.RecCountdown, v => { Config.RecCountdown = v; SaveSoon(); })
                .Text = "Click the countdown to cancel.";
            ToggleRow(card, "rechidedock", "Keep the dock out of the video", "You still see it; the recording doesn't", () => Config.RecHideDock, v => { Config.RecHideDock = v; SaveSoon(); });

            Section(card, "Saving");
            SegmentRow(card, "recafter", "After saving", new[] { 0, 1, 2 }, new[] { "Just a notice", "Show in folder", "Play it" }, () => Config.RecAfter, v => { Config.RecAfter = v; SaveSoon(); });
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var change = new Button { Content = "Change…", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            var reset = new Button { Content = "Default", Style = (Style)Resources["Link"], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, -4, 0) };
            DockPanel.SetDock(reset, System.Windows.Controls.Dock.Right);
            DockPanel.SetDock(change, System.Windows.Controls.Dock.Right);
            row.Children.Add(reset);
            row.Children.Add(change);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = "Save to" });
            var where = new TextBlock { Foreground = Dim(), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
            text.Children.Add(where);
            row.Children.Add(text);
            card.Children.Add(row);
            readers["recfolder"] = delegate
            {
                where.Text = string.IsNullOrEmpty(Config.RecFolder) ? "Videos > Screen Recordings" : Config.RecFolder;
                where.ToolTip = where.Text;
                reset.Visibility = string.IsNullOrEmpty(Config.RecFolder) ? Visibility.Collapsed : Visibility.Visible;
            };
            change.Click += delegate
            {
                string start = string.IsNullOrEmpty(Config.RecFolder) ? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) : Config.RecFolder;
                string picked = FolderPicker.Pick(new System.Windows.Interop.WindowInteropHelper(this).Handle, "Save screen recordings to", start);
                if (picked == null) return;
                Config.RecFolder = picked;
                readers["recfolder"]();
                SaveSoon();
            };
            reset.Click += delegate { Config.RecFolder = ""; readers["recfolder"](); SaveSoon(); };
        }

        void Section(StackPanel card, string title)
        {
            card.Children.Add(new TextBlock
            {
                Text = title.ToUpperInvariant(), Foreground = Dim(), FontSize = 10.5, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, card.Children.Count > 2 ? 12 : 0, 0, 6)
            });
        }

        // ---------- applying ----------

        void Restyle() { dock.RestyleSoon(); SaveSoon(); }
        void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }

        /// <summary>Controls follow the config (after a reload, a menu action or a reset).</summary>
        public void SyncFromConfig()
        {
            syncing = true;
            try { foreach (var r in readers.Values) r(); }
            catch (Exception ex) { Program.Log(ex); }
            finally { syncing = false; }
        }

        static void Open(string target)
        {
            Launcher.Start(target, null, null, delegate(Exception error) { if (error != null) Program.Log(error); });
        }
    }
}
