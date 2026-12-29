using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LuMemo.App.Services;
using LuMemo.Core.Models;
using Microsoft.Win32;

namespace LuMemo.App.Views;

public partial class SettingsWindow : Window
{
    private readonly WorkspaceController _controller;
    private readonly string _originalTheme;
    private string _selectedTheme;

    public SettingsWindow(WorkspaceController controller)
    {
        _controller = controller;
        _originalTheme = string.IsNullOrWhiteSpace(controller.Config.Theme) ? "system" : controller.Config.Theme;
        _selectedTheme = _originalTheme;

        InitializeComponent();

        LoadValues();
    }

    private void LoadValues()
    {
        WorkspacePathLabel.Text = _controller.Store.Paths.RootDirectory;
        WorkspacePathLabel.ToolTip = _controller.Store.Paths.RootDirectory;

        BuildThemeButtons();

        AutoStartCheck.IsChecked = StartupRegistration.IsEnabled();
        HoverPreviewCheck.IsChecked = _controller.Config.Dock.HoverPreview;
        HoverDelaySlider.Value = Math.Clamp(_controller.Config.Dock.HoverDelayMs, 150, 800);
        HoverDelayValueText.Text = $"{(int)HoverDelaySlider.Value} ms";
        HoverDelayRow.Opacity = _controller.Config.Dock.HoverPreview ? 1.0 : 0.45;

        NotifyWaitingReviewCheck.IsChecked = _controller.Config.NotifyOnWaitingReview;
        RetentionDaysBox.Text = _controller.Config.Recovery.RetentionDays.ToString();

        HkToggleDockBox.Text = _controller.Config.Hotkeys.ToggleDock;
        HkQuickDraftBox.Text = _controller.Config.Hotkeys.QuickDraft;
        HkOverviewBox.Text = _controller.Config.Hotkeys.ToggleOverview;
        HkCaptureBox.Text = _controller.Config.Hotkeys.CaptureScreenshot;

        UpdateConflictBanner(_controller.CurrentHotkeyConflicts);
    }

    private void BuildThemeButtons()
    {
        ThemeButtonsPanel.Children.Clear();
        var options = new (string Key, string Label)[]
        {
            ("system", "跟随系统"),
            ("light", "浅色模式"),
            ("dark", "深色模式")
        };

        foreach (var (key, label) in options)
        {
            bool active = string.Equals(_selectedTheme, key, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(14, 5, 14, 5),
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Background = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BgSubtle", "#FAFBFD"),
                Foreground = active ? ThemeManager.GetBrush("PillActiveFg", "#FFFFFF") : ThemeManager.GetBrush("TextSecondary", "#475569"),
                BorderBrush = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            string captured = key;
            btn.Click += (_, _) =>
            {
                _selectedTheme = captured;
                ThemeManager.Apply(_selectedTheme);
                BuildThemeButtons();
            };
            ThemeButtonsPanel.Children.Add(btn);
        }
    }

    private void UpdateConflictBanner(IReadOnlyList<string> conflicts)
    {
        if (conflicts.Count == 0)
        {
            HotkeyConflictBanner.Visibility = Visibility.Collapsed;
            return;
        }

        HotkeyConflictBanner.Visibility = Visibility.Visible;
        HotkeyConflictText.Text = $"⚠️ 以下快捷键已被其他程序占用，注册失败：{string.Join("、", conflicts)}。请点击对应输入框重新录制组合键。";
    }

    private void HoverPreviewCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (HoverDelayRow != null)
            HoverDelayRow.Opacity = HoverPreviewCheck.IsChecked == true ? 1.0 : 0.45;
    }

    private void HoverDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HoverDelayValueText != null)
            HoverDelayValueText.Text = $"{(int)e.NewValue} ms";
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box)
            return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        if (key == Key.Escape)
            return;

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
            return; // Global hotkeys must include at least one modifier

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(FormatKeyName(key));

        box.Text = string.Join("+", parts);
    }

    private static string FormatKeyName(Key key)
    {
        if (key >= Key.D0 && key <= Key.D9)
            return key.ToString()[1..];
        return key.ToString();
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var def = new HotkeyConfig();
        HkToggleDockBox.Text = def.ToggleDock;
        HkQuickDraftBox.Text = def.QuickDraft;
        HkOverviewBox.Text = def.ToggleOverview;
        HkCaptureBox.Text = def.CaptureScreenshot;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.Config.Theme = _selectedTheme;
        ThemeManager.Apply(_selectedTheme);

        _controller.Config.Dock.HoverPreview = HoverPreviewCheck.IsChecked == true;
        _controller.Config.Dock.HoverDelayMs = (int)HoverDelaySlider.Value;
        _controller.Config.NotifyOnWaitingReview = NotifyWaitingReviewCheck.IsChecked == true;

        if (int.TryParse(RetentionDaysBox.Text.Trim(), out int days))
            _controller.Config.Recovery.RetentionDays = Math.Clamp(days, 1, 365);

        StartupRegistration.SetEnabled(AutoStartCheck.IsChecked == true, _controller.Store.Paths.RootDirectory);

        var nextHotkeys = new HotkeyConfig
        {
            ToggleDock = HkToggleDockBox.Text.Trim(),
            QuickDraft = HkQuickDraftBox.Text.Trim(),
            ToggleOverview = HkOverviewBox.Text.Trim(),
            CaptureScreenshot = HkCaptureBox.Text.Trim()
        };

        var conflicts = _controller.UpdateHotkeys(nextHotkeys);
        _controller.ApplyDockSettingsChanged();

        if (conflicts.Count > 0)
        {
            UpdateConflictBanner(conflicts);
            return;
        }

        DialogResult = true;
    }

    private void OpenWorkspaceButton_Click(object sender, RoutedEventArgs e) => _controller.OpenWorkspaceInExplorer();

    private void SwitchWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择新的 Lu-memo 工作区目录",
            InitialDirectory = Directory.Exists(_controller.Store.Paths.RootDirectory)
                ? _controller.Store.Paths.RootDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string chosen = Path.GetFullPath(dlg.FolderName);
        if (string.Equals(chosen.TrimEnd('\\'), _controller.Store.Paths.RootDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return;

        if (MessageBox.Show(
            $"即将切换到以下工作区并重启 Lu-memo（原目录中的数据保持不变）：\n\n{chosen}",
            "切换工作区",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        DialogResult = true;
        _controller.SwitchWorkspaceAndRestart(chosen, isPortable: false);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.Apply(_originalTheme);
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.FocusedElement is not TextBox)
        {
            e.Handled = true;
            CancelButton_Click(sender, e);
        }
    }
}
