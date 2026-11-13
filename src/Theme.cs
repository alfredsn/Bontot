using System;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;

namespace Bontot
{
    /// <summary>Dark glass styles for context menus and their submenus (matches the dock tooltip look).</summary>
    internal static class Theme
    {
        const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style TargetType='ContextMenu'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='SnapsToDevicePixels' Value='True'/>
    <Setter Property='Foreground' Value='#EEF2FF'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='12.5'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ContextMenu'>
          <Border Margin='4,2,14,16' Padding='5' CornerRadius='10' Background='#F5141A2E'
                  BorderBrush='#408FD3FF' BorderThickness='1'>
            <Border.Effect>
              <DropShadowEffect BlurRadius='18' ShadowDepth='5' Direction='270' Opacity='0.75' Color='#000000'/>
            </Border.Effect>
            <ScrollViewer CanContentScroll='True'
                          Style='{DynamicResource {ComponentResourceKey ResourceId=MenuScrollViewer, TypeInTargetAssembly={x:Type FrameworkElement}}}'>
              <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
            </ScrollViewer>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- plain command: check mark, label, shortcut -->
  <ControlTemplate x:Key='DockItem' TargetType='MenuItem'>
    <Border x:Name='Bd' CornerRadius='6' Padding='{TemplateBinding Padding}' Background='Transparent'>
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width='22'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
        </Grid.ColumnDefinitions>
        <TextBlock x:Name='Chk' Text='&#x2713;' Foreground='#5CC8FF' FontWeight='Bold'
                   HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Hidden'/>
        <ContentPresenter x:Name='Ico' ContentSource='Icon' Width='16' Height='16' Margin='-3,0,0,0'
                          HorizontalAlignment='Center' VerticalAlignment='Center'/>
        <ContentPresenter Grid.Column='1' ContentSource='Header' RecognizesAccessKey='False'
                          VerticalAlignment='Center'/>
        <TextBlock Grid.Column='2' Text='{TemplateBinding InputGestureText}' Foreground='#8A96B8'
                   FontSize='11.5' Margin='18,0,0,0' VerticalAlignment='Center'/>
      </Grid>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsChecked' Value='True'>
        <Setter TargetName='Chk' Property='Visibility' Value='Visible'/>
      </Trigger>
      <Trigger Property='Icon' Value='{x:Null}'>
        <Setter TargetName='Ico' Property='Visibility' Value='Collapsed'/>
      </Trigger>
      <Trigger Property='IsHighlighted' Value='True'>
        <Setter TargetName='Bd' Property='Background' Value='#2E5CC8FF'/>
      </Trigger>
      <Trigger Property='IsEnabled' Value='False'>
        <Setter Property='Foreground' Value='#7F8BA8'/>
      </Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate>

  <!-- submenu header: label, current value, chevron; the submenu opens beside it -->
  <ControlTemplate x:Key='DockSub' TargetType='MenuItem'>
    <Border x:Name='Bd' CornerRadius='6' Padding='6,6,10,6' Background='Transparent'>
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width='22'/>
          <ColumnDefinition Width='*'/>
          <ColumnDefinition Width='Auto'/>
          <ColumnDefinition Width='Auto'/>
        </Grid.ColumnDefinitions>
        <ContentPresenter Grid.Column='1' ContentSource='Header' RecognizesAccessKey='False'
                          VerticalAlignment='Center'/>
        <TextBlock Grid.Column='2' Text='{TemplateBinding InputGestureText}' Foreground='#8A96B8'
                   FontSize='11.5' Margin='18,0,0,0' VerticalAlignment='Center'/>
        <Path Grid.Column='3' Data='M0,0 L3.5,3.5 L0,7' Stroke='#8A96B8' StrokeThickness='1.4'
              StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round'
              Margin='9,1,0,0' VerticalAlignment='Center'/>
        <Popup x:Name='PART_Popup' Placement='Right' PlacementTarget='{Binding ElementName=Bd}'
               HorizontalOffset='4' VerticalOffset='-8' AllowsTransparency='True' Focusable='False'
               PopupAnimation='None' IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'>
          <Border Margin='4,2,14,16' Padding='5' CornerRadius='10' Background='#F5141A2E'
                  BorderBrush='#408FD3FF' BorderThickness='1'>
            <Border.Effect>
              <DropShadowEffect BlurRadius='18' ShadowDepth='5' Direction='270' Opacity='0.75' Color='#000000'/>
            </Border.Effect>
            <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
          </Border>
        </Popup>
      </Grid>
    </Border>
    <ControlTemplate.Triggers>
      <Trigger Property='IsHighlighted' Value='True'>
        <Setter TargetName='Bd' Property='Background' Value='#2E5CC8FF'/>
      </Trigger>
      <Trigger Property='IsSubmenuOpen' Value='True'>
        <Setter TargetName='Bd' Property='Background' Value='#2E5CC8FF'/>
      </Trigger>
      <Trigger Property='IsEnabled' Value='False'>
        <Setter Property='Foreground' Value='#7F8BA8'/>
      </Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate>

  <Style TargetType='MenuItem'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='#EEF2FF'/>
    <Setter Property='MinWidth' Value='210'/>
    <Setter Property='Padding' Value='6,6,12,6'/>
    <Setter Property='Template' Value='{StaticResource DockItem}'/>
    <Style.Triggers>
      <Trigger Property='Role' Value='SubmenuHeader'>
        <Setter Property='Template' Value='{StaticResource DockSub}'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style TargetType='ToolTip'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='#C9D2F0'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='11.5'/>
    <Setter Property='Placement' Value='Bottom'/>
    <Setter Property='HorizontalOffset' Value='24'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ToolTip'>
          <Border Padding='9,5,10,6' CornerRadius='7' Background='#F2141A2E' BorderBrush='#408FD3FF' BorderThickness='1' MaxWidth='520'>
            <TextBlock Text='{TemplateBinding Content}' TextWrapping='Wrap'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key='{x:Static MenuItem.SeparatorStyleKey}' TargetType='Separator'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Separator'>
          <Border Height='1' Margin='8,5' Background='#268FD3FF'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- slim scroll bar for the Downloads stack and other dock popups (vertical; horizontal ones are never shown) -->
  <Style x:Key='BontotPage' TargetType='RepeatButton'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='IsTabStop' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ScrollBar'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Width' Value='8'/>
    <Setter Property='MinWidth' Value='8'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ScrollBar'>
          <Grid Background='Transparent' Margin='0,2'>
            <Track x:Name='PART_Track' IsDirectionReversed='True'>
              <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource BontotPage}' Command='ScrollBar.PageUpCommand'/></Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource BontotPage}' Command='ScrollBar.PageDownCommand'/></Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb OverridesDefaultStyle='True'>
                  <Thumb.Template>
                    <ControlTemplate TargetType='Thumb'><Border x:Name='T' CornerRadius='3' Background='#3A4466' Margin='1'/>
                      <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='T' Property='Background' Value='#56628A'/></Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='Orientation' Value='Horizontal'>
        <Setter Property='Width' Value='Auto'/>
        <Setter Property='MinWidth' Value='0'/>
        <Setter Property='Height' Value='0'/>
      </Trigger>
    </Style.Triggers>
  </Style>
</ResourceDictionary>";

        public static void Apply(Color accent)
        {
            string hex = accent.R.ToString("X2") + accent.G.ToString("X2") + accent.B.ToString("X2");
            var rd = (ResourceDictionary)XamlReader.Parse(Xaml.Replace("5CC8FF", hex));
            Application.Current.Resources.MergedDictionaries.Clear();
            Application.Current.Resources.MergedDictionaries.Add(rd);
        }
    }
}
