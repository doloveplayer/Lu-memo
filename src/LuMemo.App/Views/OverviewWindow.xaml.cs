using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LuMemo.App.Controls;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace LuMemo.App.Views;

public partial class OverviewWindow : Window
{
    private readonly WorkspaceController _controller;
    private string _activeFilter = "all";

    public OverviewWindow(WorkspaceController controller)
    {
        _controller = controller;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);
        Loaded += (_, _) => RefreshList();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (IsVisible)
            RefreshList();
    }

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

    public void RefreshList()
    {
        BuildFilterPills();
        CardsPanel.Children.Clear();

        var matches = _controller.Store.Search(_controller.Notes, SearchBox.Text, _activeFilter);
        if (matches.Count == 0)
        {
            CardsPanel.Children.Add(new TextBlock
            {
                Text = "没有匹配的便笺，可点击右上角「+ 草稿」或「+ 断点」新建。",
                Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#94A3B8")),
                FontSize = 12.5,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0)
            });
            return;
        }

        foreach (var note in matches)
            CardsPanel.Children.Add(BuildNoteCard(note));
    }

    private void BuildFilterPills()
    {
        FilterPanel.Children.Clear();
        var all = _controller.Notes;

        var defs = new (string Key, string Label, int Count)[]
        {
            ("all", "全部", all.Count),
            ("actionable", "现在能推进", all.Count(n => n.Status == NoteStatus.InProgress)),
            ("waiting", "等额度/外部", all.Count(n => n.Status is NoteStatus.WaitingAgent or NoteStatus.WaitingQuota or NoteStatus.Paused)),
            ("review", "待我审核", all.Count(n => n.Status == NoteStatus.WaitingReview)),
            ("drafts", "草稿", all.Count(n => n.IsDraft))
        };

        foreach (var (key, label, count) in defs)
        {
            bool active = _activeFilter == key;
            var btn = new WpfButton
            {
                Content = $"{label} ({count})",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 4),
                Background = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BgWindow", "#FFFFFF"),
                Foreground = active ? ThemeManager.GetBrush("PillActiveFg", "#FFFFFF") : ThemeManager.GetBrush("TextSecondary", "#475569"),
                BorderBrush = active ? ThemeManager.GetBrush("PillActiveBg", "#0F172A") : ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            string captured = key;
            btn.Click += (_, _) =>
            {
                _activeFilter = captured;
                RefreshList();
            };
            FilterPanel.Children.Add(btn);
        }
    }

    private Border BuildNoteCard(NoteDocument note)
    {
        var card = new Border
        {
            Background = note.HasExternalUpdate
                ? ThemeManager.GetBrush("BgUnreadCard", "#FBFDFF")
                : ThemeManager.GetBrush("BgWindow", "#FFFFFF"),
            BorderBrush = note.HasExternalUpdate
                ? ThemeManager.GetBrush("BorderUnread", "#BFDBFE")
                : ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 9),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var stack = new StackPanel();

        // Row 1: Title + Unread/Overdue Badges + Inline Status Switcher Pill
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };

        var stInfo = NoteStatusCodec.Resolve(note.StatusKey, _controller.Config.CustomStatuses);
        var statusBtn = new WpfButton
        {
            Content = $"{stInfo.DisplayName} ▾",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(stInfo.ForegroundHex)),
            Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(stInfo.BackgroundHex)),
            BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(stInfo.BorderHex)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        DockPanel.SetDock(statusBtn, Dock.Right);
        string noteId = note.Id;
        statusBtn.Click += (s, ev) =>
        {
            ev.Handled = true;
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
        };
        topRow.Children.Add(statusBtn);

        var titleGroup = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleGroup.Children.Add(new TextBlock
        {
            Text = note.Title,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = ThemeManager.GetBrush("TextPrimary", "#0F172A"),
            VerticalAlignment = VerticalAlignment.Center
        });

        if (note.HasExternalUpdate)
        {
            titleGroup.Children.Add(new Border
            {
                Background = ThemeManager.GetBrush("AccentBg", "#EFF6FF"),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = "● 外部已更新",
                    Foreground = ThemeManager.GetBrush("AccentText", "#1D4ED8"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold
                }
            });
        }

        if (note.RemindAt.HasValue && note.RemindAt.Value <= DateTimeOffset.Now)
        {
            var overdueBadge = new Border
            {
                Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#FEE2E2")),
                BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#FECACA")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "点击快速推迟或完成此提醒",
                Child = new TextBlock
                {
                    Text = "⏰ 已到期",
                    Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#B91C1C")),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold
                }
            };
            overdueBadge.MouseLeftButtonUp += (_, ev) =>
            {
                ev.Handled = true;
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
                sm.PlacementTarget = overdueBadge;
                sm.IsOpen = true;
            };
            titleGroup.Children.Add(overdueBadge);
        }

        topRow.Children.Add(titleGroup);
        stack.Children.Add(topRow);

        // Row 2: Smart summary (first uncompleted todo, or NextAction, or first clean prose line)
        var parsed = StructuredBodyCodec.Parse(note.Body);
        var openTodo = parsed.Todos.FirstOrDefault(t => !t.IsCompleted && !string.IsNullOrWhiteSpace(t.Text));
        string preview = openTodo != null
            ? $"○ {openTodo.Text}"
            : (!string.IsNullOrWhiteSpace(note.NextAction)
                ? $"下一步：{note.NextAction}"
                : FirstLineSnippet(parsed.ProseMarkdown));

        if (!string.IsNullOrWhiteSpace(preview))
        {
            stack.Children.Add(new TextBlock
            {
                Text = preview,
                FontSize = 12.5,
                Foreground = ThemeManager.GetBrush("TextBody", "#1E293B"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 5)
            });
        }

        // Row 3: Meta footer (Project/Draft + BlockedBy + Remind/Updated)
        var metaRow = new DockPanel();
        string rightMeta = note.RemindAt.HasValue
            ? $"⏰ {note.RemindAt.Value:MM-dd HH:mm}"
            : $"更新于 {note.UpdatedAt:MM-dd HH:mm}";

        var rightTb = new TextBlock
        {
            Text = rightMeta,
            FontSize = 11,
            Foreground = ThemeManager.GetBrush("TextMuted", "#64748B")
        };
        DockPanel.SetDock(rightTb, Dock.Right);
        metaRow.Children.Add(rightTb);

        string projName = note.IsDraft
            ? "草稿"
            : (_controller.Config.Projects.FirstOrDefault(p => p.Id == note.Project)?.Name ?? note.Project!);

        string leftMeta = string.IsNullOrWhiteSpace(note.BlockedBy)
            ? projName
            : $"{projName} · 等待：{note.BlockedBy}";

        metaRow.Children.Add(new TextBlock
        {
            Text = leftMeta,
            FontSize = 11,
            Foreground = ThemeManager.GetBrush("TextMuted", "#64748B"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        stack.Children.Add(metaRow);
        card.Child = stack;

        // Right-click menu on card: Reminder / Archive / Export / Delete
        var cardMenu = new WpfContextMenu();
        var openItem = new WpfMenuItem { Header = "打开便笺" };
        openItem.Click += (_, _) => { Hide(); _controller.OpenNote(noteId); };
        cardMenu.Items.Add(openItem);

        var remindItem = new WpfMenuItem { Header = "⏰ 设置 / 修改提醒..." };
        remindItem.Click += (_, _) =>
        {
            var dlg = new ReminderPickerDialog(note.RemindAt, note.RemindRepeat, note.RemindNote) { Owner = this };
            if (dlg.ShowDialog() == true)
                _controller.SetNoteReminder(note, dlg.ResultRemindAt, dlg.ResultRepeatWire, dlg.ResultRemindNote);
        };
        cardMenu.Items.Add(remindItem);
        cardMenu.Items.Add(new Separator());

        var archiveItem = new WpfMenuItem { Header = "归档此便笺 (archive/)" };
        archiveItem.Click += (_, _) => _controller.ArchiveNote(note);
        cardMenu.Items.Add(archiveItem);

        var exportItem = new WpfMenuItem { Header = "导出单篇便携包 (.zip)..." };
        exportItem.Click += (_, _) => _controller.ExportSingleNoteInteractive(note, this);
        cardMenu.Items.Add(exportItem);

        var deleteItem = new WpfMenuItem { Header = "移入回收站 (recovery/)" };
        deleteItem.Click += (_, _) =>
        {
            if (MessageBox.Show($"确定将「{note.Title}」移入回收站吗？（保留 {_controller.Config.Recovery.RetentionDays} 天，可随时恢复）", "移入回收站", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _controller.DeleteNoteToRecovery(note);
        };
        cardMenu.Items.Add(deleteItem);
        card.ContextMenu = cardMenu;

        card.MouseLeftButtonUp += (_, _) =>
        {
            Hide();
            _controller.OpenNote(noteId);
        };

        return card;
    }

    private static WpfMenuItem BuildStatusMenuItem(string label, string dotHex)
    {
        var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = RichTextMarkdownConverter.BrushFromHex(dotHex),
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
        // Strip basic Markdown/span syntax for clean human preview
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
        if (e.OriginalSource is not System.Windows.Controls.TextBox)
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
