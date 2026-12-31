using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LuMemo.App.Controls;

public sealed class ProjectBadge : Decorator
{
    internal static readonly Dictionary<string, (string Resource, string Name)> Symbols = new()
    {
        ["icon:folder"] = ("IconFolder", "文件夹"),
        ["icon:code"] = ("IconCode", "代码"),
        ["icon:flask"] = ("IconFlask", "实验"),
        ["icon:layers"] = ("IconLayers", "图层"),
        ["icon:calendar"] = ("IconCalendar", "日历"),
        ["icon:camera"] = ("IconCamera", "相机"),
        ["icon:edit"] = ("IconEdit", "写作"),
        ["icon:check"] = ("IconCheckCircle", "任务")
    };

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(string), typeof(ProjectBadge), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(ProjectBadge), new PropertyMetadata(Brushes.Gray, OnChanged));

    public string? Icon
    {
        get => (string?)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    internal static bool IsSingleGlyph(string? value) =>
        !string.IsNullOrWhiteSpace(value) && StringInfo.GetNextTextElementLength(value) == value.Length;

    internal static bool HasIcon(string? icon) =>
        icon != null && (Symbols.ContainsKey(icon) || IsSingleGlyph(icon));

    internal static FrameworkElement CreateIcon(string icon, Brush brush, double size)
    {
        if (Symbols.TryGetValue(icon, out var symbol))
            return new Path
            {
                Data = (Geometry)Application.Current.FindResource(symbol.Resource),
                Width = size, Height = size, Stretch = Stretch.Uniform,
                Stroke = brush, StrokeThickness = Math.Max(1.35, size / 10),
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };

        return new Viewbox
        {
            Width = size, Height = size,
            Child = new TextBlock
            {
                Text = icon, FontFamily = new FontFamily("Segoe UI Emoji, Microsoft YaHei UI"),
                FontSize = 20, FontWeight = FontWeights.Normal, Foreground = brush
            }
        };
    }

    private static void OnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var badge = (ProjectBadge)sender;
        badge.Child = HasIcon(badge.Icon)
            ? CreateIcon(badge.Icon!, badge.Accent, 14)
            : new Ellipse { Width = 6, Height = 6, Fill = badge.Accent };
    }
}
