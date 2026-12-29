using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace LuMemo.App.Views;

public sealed class OverviewNoteCardVm
{
    public required string NoteId { get; init; }
    public required string Title { get; init; }
    public required string StatusPillText { get; init; }
    public required SolidColorBrush StatusFg { get; init; }
    public required SolidColorBrush StatusBg { get; init; }
    public required SolidColorBrush StatusBorder { get; init; }
    public required bool HasExternalUpdate { get; init; }
    public required bool IsOverdue { get; init; }
    public required string PreviewText { get; init; }
    public bool HasPreview => !string.IsNullOrWhiteSpace(PreviewText);
    public required string LeftMeta { get; init; }
    public required string RightMeta { get; init; }
    public required SolidColorBrush CardBg { get; init; }
    public required SolidColorBrush CardBorder { get; init; }
}

public partial class OverviewWindow : Window
{
    private static readonly ConcurrentDictionary<string, SolidColorBrush> FrozenHexBrushes = new(StringComparer.OrdinalIgnoreCase);

    private readonly WorkspaceController _controller;
    private readonly List<(string Key, string Label, WpfButton Button)> _filterButtons = [];
    private string _activeFilter = "all";
    private bool _needsRefresh = true;

    public OverviewWindow(WorkspaceController controller)
    {
        _controller = controller;
        InitializeComponent();
        BuildFilterButtonsOnce();

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);
        Loaded += (_, _) => EnsureFresh();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private static SolidColorBrush GetFrozenBrush(string hex) =>
        FrozenHexBrushes.GetOrAdd(hex, h =>
        {
            var b = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(h));
            b.Freeze();
            return b;
        });

    private void OnThemeChanged(object? sender, EventArgs e) => MarkDirtyOrRefresh();

    public void FocusSearchBox()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    public void PositionNearDock(EdgeDockWindow? dock)
    {
        var wa = SystemParameters.WorkArea;
        if (dock != null && _controller.Config.Dock.Edge == "right")
        {
            Left = Math.Max(wa.Left + 20, dock.Left - Width - 10);
            Top = Math.Clamp(wa.Top + 60, wa.Top + 16, wa.Bottom - Height - 16);
        }
        else if (dock != null && _controller.Config.Dock.Edge == "left")
        {
            Left = Math.Min(wa.Right - Width - 20, dock.Left + dock.ActualWidth + 10);
            Top = Math.Clamp(wa.Top + 60, wa.Top + 16, wa.Bottom - Height - 16);
        }
        else
        {
            Left = (wa.Width - Width) / 2.0 + wa.Left;
            Top = wa.Top + 64;
        }
    }

    /// <summary>
    /// Lazy refresh: skips all UI work while OverviewWindow is hidden; refreshes immediately if visible.
    /// </summary>
    public void MarkDirtyOrRefresh()
    {
        _needsRefresh = true;
        if (IsVisible)
            RefreshList();
    }

    public void EnsureFresh()
    {
        if (_needsRefresh)
            RefreshList();
    }

    public void RefreshList()
    {
        _needsRefresh = false;
        UpdateFilterButtonLabelsAndStyles();

        var matches = _controller.Store.Search(_controller.Notes, SearchBox.Text, _activeFilter);
        if (matches.Count == 0)
        {
            CardsListBox.ItemsSource = null;
            EmptyStateText.Visibility = Visibility.Visible;
            return;
        }

        EmptyStateText.Visibility = Visibility.Collapsed;

        var now = DateTimeOffset.Now;
        var cardNormalBg = ThemeManager.GetBrush("BgWindow", "#FFFFFF");
        var cardNormalBorder = ThemeManager.GetBrush("BorderDefault", "#E2E8F0");
        var cardUnreadBg = ThemeManager.GetBrush("BgUnreadCard", "#FBFDFF");
        var cardUnreadBorder = ThemeManager.GetBrush("BorderUnread", "#BFDBFE");

        var projectNames = _controller.Config.Projects.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

        var items = new List<OverviewNoteCardVm>(matches.Count);
        foreach (var note in matches)
        {
            var stInfo = NoteStatusCodec.Resolve(note.StatusKey, _controller.Config.CustomStatuses);
            var parsed = StructuredBodyCodec.Parse(note.Body);
            var openTodo = parsed.Todos.FirstOrDefault(t => !t.IsCompleted && !string.IsNullOrWhiteSpace(t.Text));
            string preview = openTodo != null
                ? $"○ {openTodo.Text}"
                : (!string.IsNullOrWhiteSpace(note.NextAction)
                    ? $"下一步：{note.NextAction}"
                    : FirstLineSnippet(parsed.ProseMarkdown));

            string projName = note.IsDraft
                ? "草稿"
                : (projectNames.TryGetValue(note.Project!, out var pName) ? pName : note.Project!);

            string leftMeta = string.IsNullOrWhiteSpace(note.BlockedBy)
                ? projName
                : $"{projName} · 等待：{note.BlockedBy}";

            string rightMeta = note.RemindAt.HasValue
                ? $"⏰ {note.RemindAt.Value:MM-dd HH:mm}"
                : $"更新于 {note.UpdatedAt:MM-dd HH:mm}";

            items.Add(new OverviewNoteCardVm
            {
                NoteId = note.Id,
                Title = note.Title,
                StatusPillText = $"{stInfo.DisplayName} ▾",
                StatusFg = GetFrozenBrush(stInfo.ForegroundHex),
                StatusBg = GetFrozenBrush(stInfo.BackgroundHex),
                StatusBorder = GetFrozenBrush(stInfo.BorderHex),
                HasExternalUpdate = note.HasExternalUpdate,
                IsOverdue = note.RemindAt.HasValue && note.RemindAt.Value <= now,
                PreviewText = preview,
                LeftMeta = leftMeta,
                RightMeta = rightMeta,
                CardBg = note.HasExternalUpdate ? cardUnreadBg : cardNormalBg,
                CardBorder = note.HasExternalUpdate ? cardUnreadBorder : cardNormalBorder
            });
        }

        CardsListBox.ItemsSource = items;
    }

    private void BuildFilterButtonsOnce()
    {
        FilterPanel.Children.Clear();
        _filterButtons.Clear();

        var defs = new (string Key, string Label)[]
        {
            ("all", "全部"),
            ("actionable", "现在能推进"),
            ("waiting", "等额度/外部"),
            ("review", "待我审核"),
            ("drafts", "草稿")
        };

        foreach (var (key, label) in defs)
        {
            var btn = new WpfButton
            {
                Content = label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 4),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            string captured = key;
            btn.Click += (_, _) =>
            {
                _activeFilter = captured;
                RefreshList();
            };
            _filterButtons.Add((key, label, btn));
            FilterPanel.Children.Add(btn);
        }
    }

    private void UpdateFilterButtonLabelsAndStyles()
    {
        var all = _controller.Notes;
        int total = all.Count;
        int actionable = 0, waiting = 0, review = 0, drafts = 0;
        foreach (var n in all)
        {
            if (n.Status == NoteStatus.InProgress) actionable++;
            else if (n.Status is NoteStatus.WaitingAgent or NoteStatus.WaitingQuota or NoteStatus.Paused) waiting++;
            else if (n.Status == NoteStatus.WaitingReview) review++;
            if (n.IsDraft) drafts++;
        }

        var activeBg = ThemeManager.GetBrush("PillActiveBg", "#0F172A");
        var activeFg = ThemeManager.GetBrush("PillActiveFg", "#FFFFFF");
        var idleBg = ThemeManager.GetBrush("BgWindow", "#FFFFFF");
        var idleFg = ThemeManager.GetBrush("TextSecondary", "#475569");
        var idleBorder = ThemeManager.GetBrush("BorderDefault", "#E2E8F0");

        foreach (var (key, label, btn) in _filterButtons)
        {
            int count = key switch
            {
                "actionable" => actionable,
                "waiting" => waiting,
                "review" => review,
                "drafts" => drafts,
                _ => total
            };
            bool active = _activeFilter == key;
            btn.Content = $"{label} ({count})";
            btn.Background = active ? activeBg : idleBg;
            btn.Foreground = active ? activeFg : idleFg;
            btn.BorderBrush = active ? activeBg : idleBorder;
        }
    }

    private void Card_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string noteId)
        {
            Hide();
            _controller.OpenNote(noteId);
        }
    }

    /// <summary>
    /// Lazily populates the right-click context menu only when the user actually right-clicks a card.
    /// </summary>
    private void Card_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string noteId)
            return;

        var note = _controller.FindNote(noteId);
        if (note == null || fe.ContextMenu == null)
        {
            e.Handled = true;
            return;
        }

        var menu = fe.ContextMenu;
        menu.Items.Clear();

        var openItem = new WpfMenuItem { Header = "打开便笺" };
        openItem.Click += (_, _) => { Hide(); _controller.OpenNote(noteId); };
        menu.Items.Add(openItem);

        var remindItem = new WpfMenuItem { Header = "⏰ 设置 / 修改提醒..." };
        remindItem.Click += (_, _) =>
        {
            var dlg = new ReminderPickerDialog(note.RemindAt, note.RemindRepeat, note.RemindNote) { Owner = this };
            if (dlg.ShowDialog() == true)
                _controller.SetNoteReminder(note, dlg.ResultRemindAt, dlg.ResultRepeatWire, dlg.ResultRemindNote);
        };
        menu.Items.Add(remindItem);
        menu.Items.Add(new Separator());

        var archiveItem = new WpfMenuItem { Header = "归档此便笺 (archive/)" };
        archiveItem.Click += (_, _) => _controller.ArchiveNote(note);
        menu.Items.Add(archiveItem);

        var exportItem = new WpfMenuItem { Header = "导出单篇便携包 (.zip)..." };
        exportItem.Click += (_, _) => _controller.ExportSingleNoteInteractive(note, this);
        menu.Items.Add(exportItem);

        var deleteItem = new WpfMenuItem { Header = "移入回收站 (recovery/)" };
        deleteItem.Click += (_, _) =>
        {
            if (MessageBox.Show($"确定将「{note.Title}」移入回收站吗？（保留 {_controller.Config.Recovery.RetentionDays} 天，可随时恢复）", "移入回收站", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _controller.DeleteNoteToRecovery(note);
        };
        menu.Items.Add(deleteItem);
    }

    private void StatusPill_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not WpfButton statusBtn || statusBtn.Tag is not string noteId)
            return;

        var menu = new WpfContextMenu();
        foreach (var st in NoteStatusCodec.All)
        {
            var (_, _, _, dotHex) = st.ToBadgePalette();
            var mi = BuildStatusMenuItem(st.ToDisplayName(), dotHex);
            string wire = st.ToWireValue();
            mi.Click += (_, _) => _controller.UpdateStatusKeyQuick(noteId, wire);
            menu.Items.Add(mi);
        }
        if (_controller.Config.CustomStatuses.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var c in _controller.Config.CustomStatuses)
            {
                var mi = BuildStatusMenuItem(c.Name, c.Color);
                string key = c.Id;
                mi.Click += (_, _) => _controller.UpdateStatusKeyQuick(noteId, key);
                menu.Items.Add(mi);
            }
        }
        menu.Items.Add(new Separator());
        var addCustom = new WpfMenuItem { Header = "+ 自定义状态与颜色..." };
        addCustom.Click += (_, _) =>
        {
            var dlg = new CustomStatusDialog(_controller) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.CreatedStatus != null)
                _controller.UpdateStatusKeyQuick(noteId, dlg.CreatedStatus.Id);
        };
        menu.Items.Add(addCustom);

        menu.PlacementTarget = statusBtn;
        menu.IsOpen = true;
    }

    private void OverdueBadge_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement badge || badge.Tag is not string noteId)
            return;

        var sm = new WpfContextMenu();
        var s15 = new WpfMenuItem { Header = "推迟 15 分钟" };
        s15.Click += (_, _) => _controller.SnoozeNoteReminder(noteId, SnoozePreset.Minutes15);
        var s1h = new WpfMenuItem { Header = "推迟 1 小时" };
        s1h.Click += (_, _) => _controller.SnoozeNoteReminder(noteId, SnoozePreset.Hours1);
        var s24h = new WpfMenuItem { Header = "推迟 24 小时" };
        s24h.Click += (_, _) => _controller.SnoozeNoteReminder(noteId, SnoozePreset.Hours24);
        var ack = new WpfMenuItem { Header = "完成 / 清除提醒" };
        ack.Click += (_, _) => _controller.AcknowledgeNoteReminder(noteId);
        sm.Items.Add(s15);
        sm.Items.Add(s1h);
        sm.Items.Add(s24h);
        sm.Items.Add(new Separator());
        sm.Items.Add(ack);
        sm.PlacementTarget = badge;
        sm.IsOpen = true;
    }

    private static WpfMenuItem BuildStatusMenuItem(string label, string dotHex)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = GetFrozenBrush(dotHex),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return new WpfMenuItem { Header = sp };
    }

    private static string FirstLineSnippet(string prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
            return "(空白便笺)";
        var first = prose.Replace("\r\n", "\n").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
        first = System.Text.RegularExpressions.Regex.Replace(first, @"<[^>]+>", "");
        first = System.Text.RegularExpressions.Regex.Replace(first, @"\[([^\]]+)\]\([^)]+\)", "$1");
        return first.Replace("**", "").Replace("~~", "").Trim().TrimStart('#', '-', '*', ' ');
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshList();

    private void NewDraftButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);
    }

    private void NewCheckpointButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        var defaultProj = _controller.Config.Projects.FirstOrDefault(p => !p.Archived)?.Id;
        _controller.CreateAndOpenNote(projectId: defaultProj, withCheckpointSkeleton: true);
    }

    private void TopBar_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (e.OriginalSource is not TextBox)
            DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();
    private void OpenManagerButton_Click(object sender, RoutedEventArgs e) => _controller.OpenWorkspaceManager(0);
    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e) => _controller.OpenSettingsWindow();
    private void OpenWorkspaceButton_Click(object sender, RoutedEventArgs e) => _controller.OpenWorkspaceInExplorer();

    private void Window_KeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }
}
