using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    }

    public DateTimeOffset? ResultRemindAt { get; private set; }
    public string? ResultRepeatWire { get; private set; }
    public string? ResultRemindNote { get; private set; }
    public bool Cleared { get; private set; }

    private void RemindNoteBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RemindNotePlaceholder.Visibility = string.IsNullOrEmpty(RemindNoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildRepeatButtons()
    {
        RepeatPanel.Children.Clear();
        foreach (var r in ReminderRepeatCodec.All)
        {
            bool active = r == _selectedRepeat;
            var btn = new Button
            {
                Content = r.ToDisplayName(),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Background = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BgSubtle", "#FAFBFD"),
                Foreground = active ? ThemeManager.GetBrush("PillActiveFg", "#FFFFFF") : ThemeManager.GetBrush("TextSecondary", "#475569"),
                BorderBrush = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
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
        if (TryBuildTargetDateTime(out var dt))
        {
            string rep = _selectedRepeat == ReminderRepeat.None ? "单次提醒" : $"重复：{_selectedRepeat.ToDisplayName()}";
            SummaryHintText.Foreground = ThemeManager.GetBrush("AccentText", "#1D4ED8");
            SummaryHintText.Text = $"将在 {dt:yyyy-MM-dd HH:mm} 提醒（{rep}）";
        }
        else
        {
            SummaryHintText.Foreground = Controls.RichTextMarkdownConverter.BrushFromHex("#DC2626");
            SummaryHintText.Text = "请输入有效日期与时间（如 09:30 或 18:00）";
        }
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
        if (!TryBuildTargetDateTime(out var dt))
            return;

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
