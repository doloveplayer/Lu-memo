using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LuMemo.App.Services;

namespace LuMemo.App.Controls;

public partial class ProjectIconPicker : UserControl
{
    private static readonly string[] Emoji =
    [
        "🎓", "🚀", "🔬", "💻", "🎨", "📝", "📚", "📊",
        "💡", "🎯", "🧩", "🛠️", "🌱", "⭐", "❤️", "🏠"
    ];

    public ProjectIconPicker() => InitializeComponent();

    public string? Icon { get; private set; }
    public event Action<string?>? IconSelected;

    public void SetIcon(string? icon)
    {
        Icon = icon;
        Trigger.Content = ProjectBadge.HasIcon(icon)
            ? ProjectBadge.CreateIcon(icon!, ThemeManager.GetBrush("TextPrimary"), 18)
            : "图案 ▾";
    }

    private void OpenPicker(object sender, RoutedEventArgs e)
    {
        SymbolGrid.Children.Clear();
        EmojiGrid.Children.Clear();
        foreach (var (key, symbol) in ProjectBadge.Symbols)
            SymbolGrid.Children.Add(MakeOption(key, symbol.Name));
        foreach (var emoji in Emoji)
            EmojiGrid.Children.Add(MakeOption(emoji, emoji));

        CustomIcon.Text = ProjectBadge.IsSingleGlyph(Icon) ? Icon : "";
        Hint.Text = "输入或粘贴一个 Emoji（Win + .）";
        Picker.IsOpen = true;
    }

    private Button MakeOption(string icon, string label)
    {
        var button = new Button
        {
            Style = (Style)FindResource("GhostIconButton"),
            Width = 30, Height = 30, ToolTip = label,
            Content = ProjectBadge.CreateIcon(icon, ThemeManager.GetBrush("TextPrimary"), 18)
        };
        if (icon == Icon)
            button.SetResourceReference(BackgroundProperty, "AccentBg");
        button.Click += (_, _) => Choose(icon);
        return button;
    }

    private void Choose(string? icon)
    {
        Picker.IsOpen = false;
        SetIcon(icon);
        IconSelected?.Invoke(icon);
    }

    private void ClearIcon(object sender, RoutedEventArgs e) => Choose(null);

    private void ApplyCustom(object sender, RoutedEventArgs e)
    {
        string input = CustomIcon.Text.Trim();
        if (ProjectBadge.IsSingleGlyph(input))
            Choose(input);
        else
        {
            Hint.Text = "请只输入一个 Emoji 或字符";
            CustomIcon.Focus();
            CustomIcon.SelectAll();
        }
    }

    private void Picker_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Picker.IsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && CustomIcon.IsKeyboardFocusWithin)
        {
            ApplyCustom(sender, e);
            e.Handled = true;
        }
    }
}
