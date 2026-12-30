using System.Windows;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;

namespace LuMemo.App.Views;

/// <summary>
/// Non-focus-stealing bottom-right desktop reminder notification with one-click Open / Snooze / Done actions.
/// Works 100% offline &amp; portable without requiring MSIX or Start Menu AUMID registration.
/// </summary>
public partial class ReminderToastWindow : Window
{
    private readonly string _noteId;
    private readonly Action<string> _onOpen;
    private readonly Action<string, SnoozePreset> _onSnooze;
    private readonly Action<string> _onAcknowledge;

    public ReminderToastWindow(
        NoteDocument doc,
        int stackIndex,
        Action<string> onOpen,
        Action<string, SnoozePreset> onSnooze,
        Action<string> onAcknowledge)
    {
        _noteId = doc.Id;
        _onOpen = onOpen;
        _onSnooze = onSnooze;
        _onAcknowledge = onAcknowledge;

        InitializeComponent();

        var repeat = ReminderRepeatCodec.Parse(doc.RemindRepeat);
        string timeStr = doc.RemindAt.HasValue ? doc.RemindAt.Value.LocalDateTime.ToString("MM-dd HH:mm") : "";
        HeaderBadgeText.Text = repeat == ReminderRepeat.None
            ? $"提醒到期 · {timeStr}"
            : $"{repeat.ToDisplayName()}提醒 · {timeStr}";

        TitleText.Text = doc.Title;
        SnippetText.Text = ExtractPreview(doc);
        DoneButton.Content = repeat == ReminderRepeat.None ? "完成" : "下一周期";

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: true);
        Loaded += (_, _) => PositionBottomRight(stackIndex);
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    public string NoteId => _noteId;

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        // DynamicResource bindings refresh automatically; force layout repaint for layered border crispness.
        InvalidateVisual();
    }

    public void PositionBottomRight(int stackIndex)
    {
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        double h = ActualHeight > 40 ? ActualHeight : 142;
        Left = wa.Right - Width - 12;
        Top = Math.Max(wa.Top + 12, wa.Bottom - ((stackIndex + 1) * (h + 6)) - 8);
    }

    private static string ExtractPreview(NoteDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.RemindNote))
            return doc.RemindNote.Trim();

        var parsed = StructuredBodyCodec.Parse(doc.Body);
        var openTodo = parsed.Todos.FirstOrDefault(t => !t.IsCompleted && !string.IsNullOrWhiteSpace(t.Text));
        if (openTodo != null)
            return $"待办：{openTodo.Text}";
        if (!string.IsNullOrWhiteSpace(doc.NextAction))
            return $"下一步：{doc.NextAction}";
        var first = parsed.ProseMarkdown.Replace("\r\n", "\n")
            .Split('\n')
            .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        return string.IsNullOrWhiteSpace(first) ? "点击「打开便笺」查看详情。" : first.Trim();
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onOpen(_noteId);
    }

    private void Snooze15m_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onSnooze(_noteId, SnoozePreset.Minutes15);
    }

    private void Snooze1h_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onSnooze(_noteId, SnoozePreset.Hours1);
    }

    private void Snooze24h_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onSnooze(_noteId, SnoozePreset.Hours24);
    }

    private void DoneButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onAcknowledge(_noteId);
    }

    private void DismissButton_Click(object sender, RoutedEventArgs e) => Close();
}
