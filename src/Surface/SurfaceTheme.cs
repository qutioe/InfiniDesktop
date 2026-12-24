using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// The control surface's look: dark, matching the canvas chrome, and touch-first (Phase 6 decision E1: targets of
    /// at least 40 px, nothing that only shows on hover). Styles are XAML parsed at run time (the project has no XAML
    /// build step).
    /// </summary>
    internal static class SurfaceTheme
    {
        public const double Target = 44; // touch target edge, DIPs

        public static readonly Color Window = Color.FromRgb(0x14, 0x17, 0x1D);
        public static readonly Color Panel = Color.FromRgb(0x1C, 0x21, 0x2A);
        public static readonly Color PerDesktop = Color.FromRgb(0x1A, 0x24, 0x33);  // C2: the tinted second row
        public static readonly Color Text = Color.FromRgb(0xE6, 0xE9, 0xEF);
        public static readonly Color Dim = Color.FromRgb(0x8C, 0x96, 0xA8);
        public static readonly Color Accent = Color.FromRgb(0x73, 0xA6, 0xFF);

        public static Brush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <SolidColorBrush x:Key='Fg' Color='#E6E9EF'/>
  <SolidColorBrush x:Key='Hover' Color='#2A3242'/>
  <SolidColorBrush x:Key='Press' Color='#36415A'/>
  <SolidColorBrush x:Key='On' Color='#2E4A7A'/>
  <SolidColorBrush x:Key='Edge' Color='#33FFFFFF'/>
  <CornerRadius x:Key='ButtonCorner'>4</CornerRadius>

  <Style x:Key='SurfaceButton' TargetType='ButtonBase'>
    <Setter Property='Foreground' Value='{StaticResource Fg}'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='MinWidth' Value='44'/>
    <Setter Property='MinHeight' Value='44'/>
    <Setter Property='Padding' Value='10,0'/>
    <Setter Property='HorizontalContentAlignment' Value='Center'/>
    <Setter Property='Margin' Value='2'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ButtonBase'>
          <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='{DynamicResource ButtonCorner}' Padding='{TemplateBinding Padding}'
                  BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}'>
            <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center' RecognizesAccessKey='False'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='Background' Value='{StaticResource Hover}'/></Trigger>
            <Trigger Property='ToggleButton.IsChecked' Value='True'><Setter TargetName='bd' Property='Background' Value='{StaticResource On}'/></Trigger>
            <Trigger Property='IsPressed' Value='True'><Setter TargetName='bd' Property='Background' Value='{StaticResource Press}'/></Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.3'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='Button' BasedOn='{StaticResource SurfaceButton}'/>
  <Style TargetType='ToggleButton' BasedOn='{StaticResource SurfaceButton}'/>
  <Style TargetType='RadioButton' BasedOn='{StaticResource SurfaceButton}'/>

  <Style TargetType='TextBlock'>
    <Setter Property='Foreground' Value='{StaticResource Fg}'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='14'/>
  </Style>

  <Style TargetType='CheckBox'>
    <Setter Property='Foreground' Value='{StaticResource Fg}'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='MinHeight' Value='40'/>
    <Setter Property='VerticalContentAlignment' Value='Center'/>
    <Setter Property='LayoutTransform'><Setter.Value><ScaleTransform ScaleX='1.25' ScaleY='1.25'/></Setter.Value></Setter>
  </Style>

  <Style TargetType='TextBox'>
    <Setter Property='Foreground' Value='{StaticResource Fg}'/>
    <Setter Property='Background' Value='#10151C'/>
    <Setter Property='BorderBrush' Value='{StaticResource Edge}'/>
    <Setter Property='CaretBrush' Value='White'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='MinHeight' Value='36'/>
    <Setter Property='Padding' Value='6,0'/>
    <Setter Property='VerticalContentAlignment' Value='Center'/>
  </Style>

  <Style TargetType='Slider'>
    <Setter Property='MinHeight' Value='40'/>
    <Setter Property='IsMoveToPointEnabled' Value='True'/>
  </Style>

  <Style TargetType='TreeView'>
    <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Disabled'/>
  </Style>
  <Style TargetType='TreeViewItem'>
    <Setter Property='Foreground' Value='{StaticResource Fg}'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='MinHeight' Value='40'/>
    <Setter Property='Padding' Value='4,8'/>
  </Style>
</ResourceDictionary>";

        private static ResourceDictionary _resources;

        public static ResourceDictionary Resources => _resources ?? (_resources = (ResourceDictionary)XamlReader.Parse(Xaml));

        /// <summary>Phase 42: how round the buttons are (Settings tab); every surface button follows at once.</summary>
        public static void SetCornerRadius(double radius) => Resources["ButtonCorner"] = new CornerRadius(radius);

        public static Button Button(object content, string tip, RoutedEventHandler click = null)
        {
            var b = new Button { Content = content, ToolTip = tip };
            if (click != null) b.Click += click;
            return b;
        }

        public static ToggleButton Toggle(object content, string tip)
            => new ToggleButton { Content = content, ToolTip = tip };

        /// <summary>A glyph from Segoe MDL2 Assets (Windows 10+) or Segoe UI Symbol as a fallback.</summary>
        public static TextBlock Glyph(string glyph, double size = 16) => new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets, Segoe UI Symbol"),
            FontSize = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        /// <summary>Glyph + label side by side (wider buttons where a glyph alone would be cryptic).</summary>
        public static StackPanel GlyphText(string glyph, string text)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal };
            p.Children.Add(Glyph(glyph));
            p.Children.Add(new TextBlock { Text = text, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            return p;
        }

        public static TextBlock Heading(string text) => new TextBlock
        {
            Text = text,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = B(Dim),
            Margin = new Thickness(4, 14, 4, 4),
        };

        // Segoe MDL2 Assets code points.
        public const string GHome = "", GBack = "", GForward = "", GUp = "", GChevron = "",
                            GChevronDown = "", GStar = "", GAdd = "", GClose = "", GMap = "",
                            GEdit = "", GPreview = "", GLayout = "", GMore = "", GPlug = "",
                            GSettings = "", GTree = "", GRect = "", GFit = "", GWhole = "",
                            GDrag = "", GDock = "",
                            GMenu = "", // Phase 42: ☰
                            GStarFill = ""; // Phase 21: a global bookmark (#29)
    }
}
