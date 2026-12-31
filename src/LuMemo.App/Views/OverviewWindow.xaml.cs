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
    public required SolidColorBrush StatusDot { get; init; }
    public required SolidColorBrush ProjectAccentBrush { get; init; }
    public string? ProjectIcon { get; init; }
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
            try
            {
                var b = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(h));
                b.Freeze();
                return b;
            }
            catch
            {
                var fallback = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#8E8E93"));
                fallback.Freeze();
                return fallback;
            }
        });

    private void OnThemeChanged(object? sender, EventArgs e) => MarkDirtyOrRefresh();

    public void FocusSearchBox()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    public void PositionNearDock(EdgeDockWindow? dock)
    {
        var wa = dock?.CurrentMonitorWorkAreaDip ?? SystemParameters.WorkArea;
        if (dock != null && _controller.Config.Dock.Edge == "right")
        {
            Left = Math.Max(wa.Left + 20, dock.Left - Width - 10);
            Top = Math.Clamp(wa.Top + 60, wa.Top + 16, Math.Max(wa.Top + 16, wa.Bottom - Height - 16));
        }
        else if (dock != null && _controller.Config.Dock.Edge == "left")
        {
            Left = Math.Min(wa.Right - Width - 20, dock.Left + dock.ActualWidth + 10);
            Top = Math.Clamp(wa.Top + 60, wa.Top + 16, Math.Max(wa.Top + 16, wa.Bottom - Height - 16));
        }
        else
        {
            Left = (wa.Width - Width) / 2.0 + wa.Left;
            Top = wa.Top + 64;
        }
    }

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

        bool isDark = ThemeManager.IsDarkActive;
        var now = DateTimeOffset.Now;
        var cardNormalBg = ThemeManager.GetBrush("BgElevated", "#FFFFFF");
        var cardNormalBorder = ThemeManager.GetBrush("BorderDefault", "#E5E5EA");
        var cardUnreadBg = ThemeManager.GetBrush("BgUnreadCard", "#F5F9FF");
        var cardUnreadBorder = ThemeManager.GetBrush("BorderUnread", "#99C8FF");
        var draftAccent = GetFrozenBrush("#8E8E93");

        var projectLookup = _controller.Config.Projects.ToDictionary(p => p.Id, p => p, StringComparer.OrdinalIgnoreCase);

        var items = new List<OverviewNoteCardVm>(matches.Count);
        foreach (var note in matches)
        {
            var stInfo = NoteStatusCodec.Resolve(note.StatusKey, _controller.Config.CustomStatuses, isDark);
            var parsed = StructuredBodyCodec.Parse(note.Body);
            var openTodo = parsed.Todos.FirstOrDefault(t => !t.IsCompleted && !string.IsNullOrWhiteSpace(t.Text));
            string preview = openTodo != null
                ? $"○ {openTodo.Text}"
                : (!string.IsNullOrWhiteSpace(note.NextAction)
                    ? $"下一步：{note.NextAction}"
                    : FirstLineSnippet(parsed.ProseMarkdown));

            string projName = "草稿";
            string? projectIcon = null;
            SolidColorBrush projBrush = draftAccent;
            if (!note.IsDraft)
            {
                if (projectLookup.TryGetValue(note.Project!, out var pCfg))
                {
                    projName = pCfg.Name;
                    projectIcon = pCfg.Icon;
                    projBrush = GetFrozenBrush(pCfg.Color);
                }
                else
                {
                    projName = note.Project!;
                    projBrush = GetFrozenBrush(isDark ? "#0A84FF" : "#007AFF");
                }
            }

            string leftMeta = string.IsNullOrWhiteSpace(note.BlockedBy)
                ? projName
                : $"{projName} · 等待：{note.BlockedBy}";

            string rightMeta = note.RemindAt.HasValue
                ? $"提醒 {note.RemindAt.Value:MM-dd HH:mm}"
                : $"更新于 {note.UpdatedAt:MM-dd HH:mm}";

            items.Add(new OverviewNoteCardVm
            {
                NoteId = note.Id,
                Title = note.Title,
                StatusPillText = stInfo.DisplayName,
                StatusFg = GetFrozenBrush(stInfo.ForegroundHex),
                StatusBg = GetFrozenBrush(stInfo.BackgroundHex),
                StatusBorder = GetFrozenBrush(stInfo.BorderHex),
                StatusDot = GetFrozenBrush(stInfo.DotHex),
                ProjectAccentBrush = projBrush,
                ProjectIcon = projectIcon,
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
        if (items.Count > 0)
            CardsListBox.SelectedIndex = 0;
    }

    private void BuildFilterButtonsOnce()
    {
        FilterPanel.Children.Clear();
        _filterButtons.Clear();

        var defs = new (string Key, string Label)[]
        {
            ("all", "全部"),
            ("actionable", "可推进"),
            ("waiting", "等待中"),
            ("review", "待审核"),
            ("drafts", "草稿")
        };

        foreach (var (key, label) in defs)
        {
            var btn = new WpfButton
            {
                Content = label,
                Height = 28,
                FontSize = 11.5,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Focusable = false
            };

            var template = new ControlTemplate(typeof(WpfButton));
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

        // Issue #7 B4: use TryParseBuiltIn so custom statuses never pollute actionable/waiting/review counts
        foreach (var n in all)
        {
            if (NoteStatusCodec.TryParseBuiltIn(n.StatusKey, out var st))
            {
                if (st == NoteStatus.InProgress) actionable++;
                else if (st is NoteStatus.WaitingAgent or NoteStatus.WaitingQuota or NoteStatus.Paused) waiting++;
                else if (st == NoteStatus.WaitingReview) review++;
            }
            if (n.IsDraft) drafts++;
        }

        var activeBg = ThemeManager.GetBrush("PillActiveBg", "#FFFFFF");
        var activeFg = ThemeManager.GetBrush("PillActiveFg", "#1D1D1F");
        var activeBorder = ThemeManager.GetBrush("PillActiveBorder", "#E5E5EA");
        var idleFg = ThemeManager.GetBrush("TextSecondary", "#636366");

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
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? activeFg : idleFg;
            btn.BorderBrush = active ? activeBorder : Brushes.Transparent;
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

        var remindItem = new WpfMenuItem { Header = "设置 / 修改提醒..." };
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
            var (_, _, _, dotHex) = st.ToBadgePalette(ThemeManager.IsDarkActive);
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

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        SearchCapsule.BorderBrush = ThemeManager.GetBrush("BrandPrimary", "#007AFF");
        SearchCapsule.BorderThickness = new Thickness(1.5);
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SearchCapsule.BorderBrush = ThemeManager.GetBrush("BorderOuter", "#D1D1D6");
        SearchCapsule.BorderThickness = new Thickness(1);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        RefreshList();
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void NewDraftButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);
    }

    private void NewNoteButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        var defaultProj = _controller.Config.Projects.FirstOrDefault(p => !p.Archived)?.Id;
        _controller.CreateAndOpenNote(projectId: defaultProj, withCheckpointSkeleton: false);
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

    // Spotlight Keyboard Navigation: Up/Down moves highlighted card, Enter opens it, Esc clears or hides
    private void Window_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(SearchBox.Text))
                SearchBox.Clear();
            else
                Hide();
            return;
        }

        int count = CardsListBox.Items.Count;
        if (count == 0)
            return;

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            int next = CardsListBox.SelectedIndex < 0 ? 0 : Math.Min(count - 1, CardsListBox.SelectedIndex + 1);
            CardsListBox.SelectedIndex = next;
            CardsListBox.ScrollIntoView(CardsListBox.SelectedItem);
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            int prev = CardsListBox.SelectedIndex <= 0 ? 0 : CardsListBox.SelectedIndex - 1;
            CardsListBox.SelectedIndex = prev;
            CardsListBox.ScrollIntoView(CardsListBox.SelectedItem);
        }
        else if (e.Key == Key.Enter)
        {
            var selected = CardsListBox.SelectedItem as OverviewNoteCardVm ?? CardsListBox.Items[0] as OverviewNoteCardVm;
            if (selected != null)
            {
                e.Handled = true;
                Hide();
                _controller.OpenNote(selected.NoteId);
            }
        }
    }
}
