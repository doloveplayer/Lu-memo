using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LuMemo.App.Services;
using LuMemo.Core.Models;
using LuMemo.Core.Storage;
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
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => BuildThemeButtons();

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

        var activeBg = ThemeManager.GetBrush("PillActiveBg", "#FFFFFF");
        var activeFg = ThemeManager.GetBrush("PillActiveFg", "#1D1D1F");
        var activeBorder = ThemeManager.GetBrush("PillActiveBorder", "#E5E5EA");
        var idleFg = ThemeManager.GetBrush("TextSecondary", "#636366");

        foreach (var (key, label) in options)
        {
            bool active = string.Equals(_selectedTheme, key, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                Height = 28,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Background = active ? activeBg : Brushes.Transparent,
                Foreground = active ? activeFg : idleFg,
                BorderBrush = active ? activeBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Focusable = false
            };

            var template = new ControlTemplate(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            borderFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            borderFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(cp);
            template.VisualTree = borderFactory;
            btn.Template = template;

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
        HotkeyConflictText.Text = $"以下快捷键已被其他程序占用，注册失败：{string.Join("、", conflicts)}。请点击对应输入框重新录制组合键。";
    }

    private void ShowHotkeyError(string message)
    {
        HotkeyConflictBanner.Visibility = Visibility.Visible;
        HotkeyConflictText.Text = message;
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
            return;

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(FormatKeyName(key));

        box.Text = string.Join("+", parts);
        HotkeyConflictBanner.Visibility = Visibility.Collapsed;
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
        HotkeyConflictBanner.Visibility = Visibility.Collapsed;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var nextHotkeys = new HotkeyConfig
        {
            ToggleDock = HkToggleDockBox.Text.Trim(),
            QuickDraft = HkQuickDraftBox.Text.Trim(),
            ToggleOverview = HkOverviewBox.Text.Trim(),
            CaptureScreenshot = HkCaptureBox.Text.Trim()
        };

        // Issue #7 B9: pre-check local duplicate hotkeys before OS registration
        var namedBindings = new (string Label, string Gesture)[]
        {
            ("显示 / 隐藏边缘收纳条", nextHotkeys.ToggleDock),
            ("新建快速草稿", nextHotkeys.QuickDraft),
            ("打开总览面板", nextHotkeys.ToggleOverview),
            ("内置连续截图", nextHotkeys.CaptureScreenshot)
        };

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, gesture) in namedBindings)
        {
            if (string.IsNullOrWhiteSpace(gesture))
                continue;
            if (seen.TryGetValue(gesture, out var otherLabel))
            {
                ShowHotkeyError($"本地快捷键重复：「{otherLabel}」与「{label}」均设置了 {gesture}，请修改为不同组合键后再保存。");
                return;
            }
            seen[gesture] = label;
        }

        _controller.Config.Theme = _selectedTheme;
        ThemeManager.Apply(_selectedTheme);

        _controller.Config.Dock.HoverPreview = HoverPreviewCheck.IsChecked == true;
        _controller.Config.Dock.HoverDelayMs = (int)HoverDelaySlider.Value;
        _controller.Config.NotifyOnWaitingReview = NotifyWaitingReviewCheck.IsChecked == true;

        if (int.TryParse(RetentionDaysBox.Text.Trim(), out int days))
            _controller.Config.Recovery.RetentionDays = Math.Clamp(days, 1, 365);

        // Issue #7 B8: omit --workspace when running in portable WorkNotes\ mode so moving the folder never breaks auto-start
        string rootDir = _controller.Store.Paths.RootDirectory;
        bool isPortable = WorkspaceBootstrap.IsPortableWorkspacePath(rootDir);
        StartupRegistration.SetEnabled(AutoStartCheck.IsChecked == true, isPortable ? null : rootDir);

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
        bool portable = WorkspaceBootstrap.IsPortableWorkspacePath(chosen);
        _controller.SwitchWorkspaceAndRestart(chosen, isPortable: portable);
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
