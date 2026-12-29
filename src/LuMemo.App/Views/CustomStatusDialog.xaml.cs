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
        ("玫瑰红", "#E11D48"),
        ("橘橙", "#EA580C"),
        ("琥珀", "#CA8A04"),
        ("翠绿", "#16A34A"),
        ("青绿", "#0D9488"),
        ("天蓝", "#0284C7"),
        ("靛蓝", "#4F46E5"),
        ("玫粉", "#DB2777")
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
    }

    public CustomStatusConfig? CreatedStatus { get; private set; }

    private void BuildSwatches()
    {
        SwatchesPanel.Children.Clear();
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
                    Stroke = RichTextMarkdownConverter.BrushFromHex("#CBD5E1"),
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
        foreach (var st in list.ToList())
        {
            var (fg, bg, border, dot) = NoteStatusCodec.PaletteFromAccentHex(st.Color);
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

            var delBtn = new Button
            {
                Content = "删除",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = RichTextMarkdownConverter.BrushFromHex("#DC2626"),
                FontSize = 11,
                Cursor = Cursors.Hand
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
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 2, 8, 2),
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
        var (fg, bg, border, dot) = NoteStatusCodec.PaletteFromAccentHex(HexBox.Text);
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
            : "#2563EB";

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
