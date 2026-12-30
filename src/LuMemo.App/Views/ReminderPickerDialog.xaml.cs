using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LuMemo.App.Services;
using LuMemo.Core.Reminders;

namespace LuMemo.App.Views;

public partial class ReminderPickerDialog : Window
{
    private ReminderRepeat _selectedRepeat;

    public ReminderPickerDialog(DateTimeOffset? currentRemindAt, string? currentRepeatWire, string? currentRemindNote = null)
    {
        InitializeComponent();

        _selectedRepeat = ReminderRepeatCodec.Parse(currentRepeatWire);
        ClearButton.Visibility = currentRemindAt.HasValue ? Visibility.Visible : Visibility.Collapsed;

        var initial = currentRemindAt ?? DateTimeOffset.Now.AddHours(1);
        RemindDatePicker.SelectedDate = initial.LocalDateTime.Date;
        RemindTimeBox.Text = initial.LocalDateTime.ToString("HH:mm");
        RemindNoteBox.Text = currentRemindNote ?? "";
        RemindNotePlaceholder.Visibility = string.IsNullOrEmpty(RemindNoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        RemindDatePicker.SelectedDateChanged += (_, _) => UpdatePreview();
        RemindTimeBox.TextChanged += (_, _) => UpdatePreview();

        BuildRepeatButtons();
        UpdatePreview();

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    public DateTimeOffset? ResultRemindAt { get; private set; }
    public string? ResultRepeatWire { get; private set; }
    public string? ResultRemindNote { get; private set; }
    public bool Cleared { get; private set; }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        BuildRepeatButtons();
        UpdatePreview();
    }

    private void RemindNoteBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RemindNotePlaceholder.Visibility = string.IsNullOrEmpty(RemindNoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildRepeatButtons()
    {
        RepeatPanel.Children.Clear();
        var activeBg = ThemeManager.GetBrush("PillActiveBg", "#FFFFFF");
        var activeFg = ThemeManager.GetBrush("PillActiveFg", "#1D1D1F");
        var activeBorder = ThemeManager.GetBrush("PillActiveBorder", "#E5E5EA");
        var idleFg = ThemeManager.GetBrush("TextSecondary", "#636366");

        foreach (var r in ReminderRepeatCodec.All)
        {
            bool active = r == _selectedRepeat;
            var btn = new Button
            {
                Content = r.ToDisplayName(),
                Height = 27,
                FontSize = 11.5,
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

            var captured = r;
            btn.Click += (_, _) =>
            {
                _selectedRepeat = captured;
                BuildRepeatButtons();
                UpdatePreview();
            };
            RepeatPanel.Children.Add(btn);
        }
    }

    private bool TryBuildTargetDateTime(out DateTimeOffset result)
    {
        result = default;
        if (!RemindDatePicker.SelectedDate.HasValue)
            return false;

        string raw = RemindTimeBox.Text.Trim().Replace('：', ':');
        if (!TimeSpan.TryParseExact(raw, ["hh\\:mm", "h\\:mm"], CultureInfo.InvariantCulture, out var tod))
            return false;

        var local = RemindDatePicker.SelectedDate.Value.Date.Add(tod);
        result = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        return true;
    }

    private void UpdatePreview()
    {
        if (!TryBuildTargetDateTime(out var dt))
        {
            SetBannerState(isDanger: true, "请输入有效日期与时间（24 小时制，如 09:30 或 18:00）。");
            SaveButton.IsEnabled = false;
            return;
        }

        // Issue #7 B9: prevent silently saving a past timestamp that triggers an immediate overdue toast
        if (dt <= DateTimeOffset.Now)
        {
            SetBannerState(isDanger: true, $"所选时间（{dt:yyyy-MM-dd HH:mm}）早于当前时间，请调整为未来时间或使用快捷设定。");
            SaveButton.IsEnabled = false;
            return;
        }

        string rep = _selectedRepeat == ReminderRepeat.None ? "单次提醒" : $"重复：{_selectedRepeat.ToDisplayName()}";
        SetBannerState(isDanger: false, $"将在 {dt:yyyy-MM-dd HH:mm} 提醒（{rep}）");
        SaveButton.IsEnabled = true;
    }

    private void SetBannerState(bool isDanger, string message)
    {
        SummaryBanner.Background = isDanger
            ? ThemeManager.GetBrush("DangerBg", "#FFF1F0")
            : ThemeManager.GetBrush("AccentBg", "#E8F2FF");
        SummaryBanner.BorderBrush = isDanger
            ? ThemeManager.GetBrush("DangerBorder", "#FFC9C9")
            : ThemeManager.GetBrush("AccentBorder", "#B3D7FF");
        SummaryHintText.Foreground = isDanger
            ? ThemeManager.GetBrush("DangerText", "#D70015")
            : ThemeManager.GetBrush("AccentText", "#0066D6");
        SummaryHintText.Text = message;
    }

    private void ApplyPreset(DateTime targetLocal)
    {
        RemindDatePicker.SelectedDate = targetLocal.Date;
        RemindTimeBox.Text = targetLocal.ToString("HH:mm");
        UpdatePreview();
    }

    private void Preset15m_Click(object sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.AddMinutes(15));
    private void Preset1h_Click(object sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.AddHours(1));
    private void Preset24h_Click(object sender, RoutedEventArgs e) => ApplyPreset(DateTime.Now.AddHours(24));

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildTargetDateTime(out var dt) || dt <= DateTimeOffset.Now)
        {
            UpdatePreview();
            return;
        }

        ResultRemindAt = dt;
        ResultRepeatWire = _selectedRepeat.ToWireValue();
        string note = RemindNoteBox.Text.Trim();
        ResultRemindNote = string.IsNullOrEmpty(note) ? null : note;
        Cleared = false;
        DialogResult = true;
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        ResultRemindAt = null;
        ResultRepeatWire = null;
        ResultRemindNote = null;
        Cleared = true;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
