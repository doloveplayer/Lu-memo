using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LuMemo.App.Controls;
using LuMemo.App.Services;
using LuMemo.Core.Models;

namespace LuMemo.App.Views;

public partial class CustomStatusDialog : Window
{
    private static readonly (string Name, string Hex)[] Swatches =
    [
        ("玫瑰红", "#FF2D55"),
        ("珊瑚橙", "#FF9500"),
        ("琥珀黄", "#E5A00D"),
        ("翠绿", "#34C759"),
        ("青绿", "#00C7BE"),
        ("天蓝", "#007AFF"),
        ("靛蓝", "#5856D6"),
        ("紫罗兰", "#AF52DE")
    ];

    private readonly WorkspaceController _controller;

    public CustomStatusDialog(WorkspaceController controller)
    {
        _controller = controller;
        InitializeComponent();

        BuildSwatches();
        RebuildExistingList();
        UpdatePreview();

        Loaded += (_, _) => NameBox.Focus();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    public CustomStatusConfig? CreatedStatus { get; private set; }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        BuildSwatches();
        RebuildExistingList();
        UpdatePreview();
    }

    private void BuildSwatches()
    {
        SwatchesPanel.Children.Clear();
        var outline = ThemeManager.GetBrush("BorderOuter", "#D1D1D6");
        foreach (var (name, hex) in Swatches)
        {
            var swatchBtn = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 8, 4),
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = $"{name} ({hex})",
                Content = new Ellipse
                {
                    Width = 20,
                    Height = 20,
                    Fill = RichTextMarkdownConverter.BrushFromHex(hex),
                    Stroke = outline,
                    StrokeThickness = 1
                }
            };
            string capturedHex = hex;
            swatchBtn.Click += (_, _) =>
            {
                HexBox.Text = capturedHex;
                UpdatePreview();
            };
            SwatchesPanel.Children.Add(swatchBtn);
        }
    }

    private void RebuildExistingList()
    {
        ExistingListPanel.Children.Clear();
        var list = _controller.Config.CustomStatuses;
        if (list.Count == 0)
        {
            ExistingSection.Visibility = Visibility.Collapsed;
            return;
        }

        ExistingSection.Visibility = Visibility.Visible;
        bool isDark = ThemeManager.IsDarkActive;
        foreach (var st in list.ToList())
        {
            var (fg, bg, border, dot) = NoteStatusCodec.PaletteFromAccentHex(st.Color, isDark);
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };

            var delBtn = new Button
            {
                Content = "删除",
                Style = (Style)FindResource("GhostButton"),
                Foreground = ThemeManager.GetBrush("DangerText", "#D70015"),
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 11
            };
            string id = st.Id;
            delBtn.Click += (_, _) =>
            {
                _controller.DeleteCustomStatus(id);
                RebuildExistingList();
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            row.Children.Add(delBtn);

            var pill = new Border
            {
                Background = RichTextMarkdownConverter.BrushFromHex(bg),
                BorderBrush = RichTextMarkdownConverter.BrushFromHex(border),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(9, 2, 9, 2),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = RichTextMarkdownConverter.BrushFromHex(dot), Margin = new Thickness(0, 0, 5, 0) });
            sp.Children.Add(new TextBlock { Text = st.Name, Foreground = RichTextMarkdownConverter.BrushFromHex(fg), FontSize = 11.5, FontWeight = FontWeights.SemiBold });
            pill.Child = sp;

            row.Children.Add(pill);
            ExistingListPanel.Children.Add(row);
        }
    }

    private void UpdatePreview()
    {
        if (PreviewPill == null) return;
        string name = string.IsNullOrWhiteSpace(NameBox.Text) ? "状态预览" : NameBox.Text.Trim();
        var (fg, bg, border, dot) = NoteStatusCodec.PaletteFromAccentHex(HexBox.Text, ThemeManager.IsDarkActive);
        PreviewLabel.Text = name;
        PreviewLabel.Foreground = RichTextMarkdownConverter.BrushFromHex(fg);
        PreviewDot.Fill = RichTextMarkdownConverter.BrushFromHex(dot);
        PreviewPill.Background = RichTextMarkdownConverter.BrushFromHex(bg);
        PreviewPill.BorderBrush = RichTextMarkdownConverter.BrushFromHex(border);
    }

    private void PreviewInput_Changed(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            NameBox.Focus();
            return;
        }

        string color = NoteStatusCodec.TryParseHexRgb(HexBox.Text, out byte r, out byte g, out byte b)
            ? $"#{r:X2}{g:X2}{b:X2}"
            : "#007AFF";

        CreatedStatus = _controller.AddCustomStatus(name, color);
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            AddButton_Click(sender, e);
        }
    }
}
