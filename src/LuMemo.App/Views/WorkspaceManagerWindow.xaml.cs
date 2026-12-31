using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LuMemo.App.Controls;
using LuMemo.App.Services;
using LuMemo.Core.Models;
using Microsoft.Win32;

namespace LuMemo.App.Views;

public partial class WorkspaceManagerWindow : Window
{
    private static readonly string[] ProjectColors =
    [
        "#007AFF", "#7C3AED", "#34C759", "#FF9F0A",
        "#FF3B30", "#32ADE6", "#FF2D55", "#8E8E93"
    ];

    private readonly WorkspaceController _controller;
    private int _activeTab;
    private string _selectedColor = "#007AFF";

    public WorkspaceManagerWindow(WorkspaceController controller, int initialTab = 0)
    {
        _controller = controller;
        _activeTab = Math.Clamp(initialTab, 0, 3);
        InitializeComponent();

        BuildColorSwatches();
        SwitchTab(_activeTab);

        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        NewProjectIcon.SetIcon(NewProjectIcon.Icon);
        BuildColorSwatches();
        RebuildTabHeaders();
        RefreshCurrentTab();
    }

    private void SwitchTab(int index)
    {
        _activeTab = index;
        ProjectsTab.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ArchiveTab.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        RecoveryTab.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        MaintenanceTab.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;

        RebuildTabHeaders();
        RefreshCurrentTab();
    }

    private void RebuildTabHeaders()
    {
        TabsStrip.Children.Clear();
        string[] labels = ["项目管理", "归档库", "回收站", "备份与清理"];

        var activeBg = ThemeManager.GetBrush("PillActiveBg", "#FFFFFF");
        var activeFg = ThemeManager.GetBrush("PillActiveFg", "#1D1D1F");
        var activeBorder = ThemeManager.GetBrush("PillActiveBorder", "#E5E5EA");
        var idleFg = ThemeManager.GetBrush("TextSecondary", "#636366");

        for (int i = 0; i < labels.Length; i++)
        {
            bool active = i == _activeTab;
            var btn = new Button
            {
                Content = labels[i],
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

            int captured = i;
            btn.Click += (_, _) => SwitchTab(captured);
            TabsStrip.Children.Add(btn);
        }
    }

    private void RefreshCurrentTab()
    {
        switch (_activeTab)
        {
            case 0: RefreshProjects(); break;
            case 1: RefreshArchive(); break;
            case 2: RefreshRecovery(); break;
            case 3: RefreshMaintenance(); break;
        }
    }

    #region Tab 0: Projects

    private void BuildColorSwatches()
    {
        ProjectSwatchesPanel.Children.Clear();
        foreach (var hex in ProjectColors)
        {
            bool sel = string.Equals(_selectedColor, hex, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = RichTextMarkdownConverter.BrushFromHex(hex),
                BorderBrush = sel ? ThemeManager.GetBrush("TextPrimary", "#1D1D1F") : Brushes.Transparent,
                BorderThickness = new Thickness(sel ? 2 : 0),
                Margin = new Thickness(0, 0, 7, 0),
                Cursor = Cursors.Hand,
                ToolTip = hex
            };
            string captured = hex;
            dot.MouseLeftButtonUp += (_, _) =>
            {
                _selectedColor = captured;
                BuildColorSwatches();
            };
            ProjectSwatchesPanel.Children.Add(dot);
        }
    }

    private void RefreshProjects()
    {
        ProjectsListPanel.Children.Clear();
        var ordered = _controller.Config.Projects.OrderBy(p => p.Order).ToList();

        if (ordered.Count == 0)
        {
            ProjectsListPanel.Children.Add(BuildEmptyHint("当前仅启用默认草稿区，可在上方按需新增项目分组。"));
            return;
        }

        for (int i = 0; i < ordered.Count; i++)
        {
            var proj = ordered[i];
            int idx = i;
            int noteCount = _controller.Notes.Count(n => string.Equals(n.Project, proj.Id, StringComparison.OrdinalIgnoreCase));

            var card = new Border
            {
                Background = ThemeManager.GetBrush("BgSubtle", "#F2F2F7"),
                BorderBrush = ThemeManager.GetBrush("BorderDefault", "#E5E5EA"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Opacity = proj.Archived ? 0.6 : 1.0
            };

            var row = new DockPanel();

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(actions, Dock.Right);

            var upBtn = BuildTinyAction("↑", "上移", () => MoveProject(proj, -1));
            upBtn.IsEnabled = idx > 0;
            actions.Children.Add(upBtn);

            var downBtn = BuildTinyAction("↓", "下移", () => MoveProject(proj, +1));
            downBtn.IsEnabled = idx < ordered.Count - 1;
            actions.Children.Add(downBtn);

            var cycleColorBtn = BuildTinyAction("换色", "切换分组颜色", () =>
            {
                int cur = Array.FindIndex(ProjectColors, c => c.Equals(proj.Color, StringComparison.OrdinalIgnoreCase));
                proj.Color = ProjectColors[(cur + 1) % ProjectColors.Length];
                SaveProjectsAndRefresh($"已更新「{proj.Name}」颜色");
            });
            actions.Children.Add(cycleColorBtn);

            var archBtn = BuildTinyAction(proj.Archived ? "恢复" : "归档", proj.Archived ? "恢复显示到收纳条" : "从收纳条隐藏项目（不删便笺）", () =>
            {
                proj.Archived = !proj.Archived;
                SaveProjectsAndRefresh(proj.Archived ? $"已归档项目「{proj.Name}」" : $"已恢复项目「{proj.Name}」");
            });
            actions.Children.Add(archBtn);

            var delBtn = BuildTinyAction("删除", "删除此项目分组（组内已有便笺将安全迁回草稿区）", () =>
            {
                string prompt = noteCount > 0
                    ? $"确定删除项目分组「{proj.Name}」吗？\n\n该分组下的 {noteCount} 篇便笺及截图会安全迁移回「草稿区」，不会丢失数据。"
                    : $"确定删除空项目分组「{proj.Name}」吗？";
                if (MessageBox.Show(prompt, "删除项目分组", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                _controller.DeleteProject(proj);
                StatusFooterText.Text = noteCount > 0
                    ? $"已删除分组「{proj.Name}」，{noteCount} 篇便笺已安全迁回草稿区"
                    : $"已删除分组「{proj.Name}」";
                RefreshProjects();
            }, isDanger: true);
            actions.Children.Add(delBtn);

            row.Children.Add(actions);

            var left = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var picker = new ProjectIconPicker { Margin = new Thickness(0, 0, 8, 0) };
            picker.SetIcon(proj.Icon);
            picker.IconSelected += icon =>
            {
                proj.Icon = icon;
                SaveProjectsAndRefresh($"已更新「{proj.Name}」图案");
            };
            left.Children.Add(picker);
            left.Children.Add(new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = RichTextMarkdownConverter.BrushFromHex(proj.Color),
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            var nameBox = new TextBox
            {
                Text = proj.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Background = Brushes.Transparent,
                Foreground = ThemeManager.GetBrush("TextPrimary", "#1D1D1F"),
                CaretBrush = ThemeManager.GetBrush("TextPrimary", "#1D1D1F"),
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "直接编辑名称，失焦或按回车保存"
            };
            nameBox.LostFocus += (_, _) => CommitProjectRename(proj, nameBox.Text);
            nameBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    CommitProjectRename(proj, nameBox.Text);
                }
            };
            string badgeText = proj.Archived ? $"{noteCount} 篇 · 已归档" : $"{noteCount} 篇";
            var countBadge = new TextBlock
            {
                Text = badgeText,
                FontSize = 11,
                Foreground = ThemeManager.GetBrush("TextMuted", "#8E8E93"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            DockPanel.SetDock(countBadge, Dock.Right);
            left.Children.Add(countBadge);
            left.Children.Add(nameBox);

            row.Children.Add(left);
            card.Child = row;
            ProjectsListPanel.Children.Add(card);
        }
    }

    private void CommitProjectRename(ProjectConfig proj, string newName)
    {
        string trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == proj.Name)
            return;
        _controller.RenameProject(proj, trimmed);
        StatusFooterText.Text = $"已重命名为「{trimmed}」（目录与图片路径已同步迁移）";
        RefreshProjects();
    }

    private void MoveProject(ProjectConfig proj, int delta)
    {
        var ordered = _controller.Config.Projects.OrderBy(p => p.Order).ToList();
        int idx = ordered.IndexOf(proj);
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= ordered.Count)
            return;

        (ordered[idx], ordered[next]) = (ordered[next], ordered[idx]);
        for (int i = 0; i < ordered.Count; i++)
            ordered[i].Order = i + 1;

        SaveProjectsAndRefresh("已更新项目顺序");
    }

    private void AddProjectButton_Click(object sender, RoutedEventArgs e)
    {
        string name = NewProjectNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            NewProjectNameBox.Focus();
            return;
        }

        _controller.AddProject(name, _selectedColor, NewProjectIcon.Icon);
        NewProjectIcon.SetIcon(null);
        NewProjectNameBox.Clear();
        StatusFooterText.Text = $"已新增项目「{name}」";
        RefreshProjects();
    }

    private void SaveProjectsAndRefresh(string message)
    {
        _controller.Store.SaveConfig();
        _controller.RefreshAllVisualsAfterProjectChange();
        StatusFooterText.Text = message;
        RefreshProjects();
    }

    #endregion

    #region Tab 1: Archive

    private void RefreshArchive()
    {
        ArchiveListPanel.Children.Clear();
        var archived = _controller.Store.LoadArchivedNotes();
        if (archived.Count == 0)
        {
            ArchiveListPanel.Children.Add(BuildEmptyHint("归档库为空。可在任意便笺底栏「更多 → 归档此便笺」归档已完结工作。"));
            return;
        }

        foreach (var note in archived)
        {
            var captured = note;
            var card = new Border
            {
                Background = ThemeManager.GetBrush("BgSubtle", "#F2F2F7"),
                BorderBrush = ThemeManager.GetBrush("BorderDefault", "#E5E5EA"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var row = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(actions, Dock.Right);

            actions.Children.Add(BuildTinyAction("恢复到活跃", "移回 notes/ 并打开", () =>
            {
                _controller.UnarchiveNote(captured);
                StatusFooterText.Text = $"已恢复归档便笺「{captured.Title}」";
                RefreshArchive();
            }));
            actions.Children.Add(BuildTinyAction("移入回收站", "移入 recovery/", () =>
            {
                _controller.Store.DeleteNoteToRecovery(captured);
                StatusFooterText.Text = $"已将「{captured.Title}」移入回收站";
                RefreshArchive();
            }, isDanger: true));
            row.Children.Add(actions);

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = captured.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeManager.GetBrush("TextPrimary", "#1D1D1F")
            });
            string proj = captured.IsDraft
                ? "草稿"
                : (_controller.Config.Projects.FirstOrDefault(p => p.Id == captured.Project)?.Name ?? captured.Project!);
            info.Children.Add(new TextBlock
            {
                Text = $"{proj} · 更新于 {captured.UpdatedAt:yyyy-MM-dd HH:mm}",
                FontSize = 11,
                Foreground = ThemeManager.GetBrush("TextMuted", "#8E8E93"),
                Margin = new Thickness(0, 2, 0, 0)
            });
            row.Children.Add(info);

            card.Child = row;
            ArchiveListPanel.Children.Add(card);
        }
    }

    #endregion

    #region Tab 2: Recovery

    private void RefreshRecovery()
    {
        RecoveryHintText.Text = $"已删除便笺、冲突备份与孤儿图片默认保留 {_controller.Config.Recovery.RetentionDays} 天";
        RecoveryListPanel.Children.Clear();

        var items = _controller.Store.ListRecoveryItems();
        if (items.Count == 0)
        {
            RecoveryListPanel.Children.Add(BuildEmptyHint("回收站为空。"));
            return;
        }

        foreach (var item in items)
        {
            var captured = item;
            var card = new Border
            {
                Background = ThemeManager.GetBrush("BgSubtle", "#F2F2F7"),
                BorderBrush = ThemeManager.GetBrush("BorderDefault", "#E5E5EA"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 7)
            };

            var row = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(actions, Dock.Right);

            if (captured.CanRestoreAsNote)
            {
                actions.Children.Add(BuildTinyAction("恢复便笺", "恢复到 notes/ 活跃列表", () =>
                {
                    var restored = _controller.RestoreNoteFromRecovery(captured.FullPath);
                    StatusFooterText.Text = restored != null
                        ? $"已恢复便笺「{restored.Title}」"
                        : "恢复失败";
                    RefreshRecovery();
                }));
            }
            row.Children.Add(actions);

            var info = new StackPanel();
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
            titleLine.Children.Add(new Border
            {
                Background = ThemeManager.GetBrush("AccentBg", "#E8F2FF"),
                BorderBrush = ThemeManager.GetBrush("AccentBorder", "#B3D7FF"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 7, 0),
                Child = new TextBlock
                {
                    Text = captured.Kind,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeManager.GetBrush("AccentText", "#0066D6")
                }
            });
            titleLine.Children.Add(new TextBlock
            {
                Text = captured.FileName,
                FontSize = 12,
                Foreground = ThemeManager.GetBrush("TextPrimary", "#1D1D1F"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(titleLine);

            info.Children.Add(new TextBlock
            {
                Text = $"{FormatSize(captured.SizeBytes)} · {captured.LastWriteTime:yyyy-MM-dd HH:mm}",
                FontSize = 10.5,
                Foreground = ThemeManager.GetBrush("TextMuted", "#8E8E93"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            row.Children.Add(info);

            card.Child = row;
            RecoveryListPanel.Children.Add(card);
        }
    }

    private void PruneRecovery_Click(object sender, RoutedEventArgs e)
    {
        int removed = _controller.Store.PruneExpiredRecoveryFiles();
        StatusFooterText.Text = removed > 0
            ? $"已清理 {removed} 个超过 {_controller.Config.Recovery.RetentionDays} 天的过期项"
            : "没有超过保留期限的文件";
        RefreshRecovery();
    }

    private void EmptyRecovery_Click(object sender, RoutedEventArgs e)
    {
        var items = _controller.Store.ListRecoveryItems();
        if (items.Count == 0)
            return;

        if (MessageBox.Show($"确定永久清空回收站中的 {items.Count} 个文件吗？此操作不可撤销。", "清空回收站", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        int removed = _controller.Store.EmptyRecovery();
        StatusFooterText.Text = $"已清空回收站（共删除 {removed} 项）";
        RefreshRecovery();
    }

    #endregion

    #region Tab 3: Backup & Cleanup

    private void RefreshMaintenance()
    {
        WorkspacePathText.Text = _controller.Store.Paths.RootDirectory;
        int activeCount = _controller.Notes.Count;
        int archivedCount = _controller.Store.LoadArchivedNotes().Count;
        int recoveryCount = _controller.Store.ListRecoveryItems().Count;
        WorkspaceStatsText.Text = $"活跃便笺：{activeCount} 篇 · 归档库：{archivedCount} 篇 · 回收站：{recoveryCount} 项";
    }

    private void CleanupOrphanAssets_Click(object sender, RoutedEventArgs e)
    {
        int moved = _controller.Store.CleanupUnreferencedAssetsToRecovery();
        StatusFooterText.Text = moved > 0
            ? $"已将 {moved} 张未引用图片安全移入 recovery/"
            : "所有图片均被正常引用，无需清理";
        RefreshMaintenance();
    }

    private void ExportWorkspaceZip_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出整工作区便携备份",
            Filter = "Zip 压缩包 (*.zip)|*.zip",
            FileName = $"LuMemo-Backup-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            _controller.Store.ExportWorkspaceZip(dlg.FileName);
            StatusFooterText.Text = $"已成功导出整工作区备份至 {System.IO.Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "Lu-memo", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenWorkspaceDir_Click(object sender, RoutedEventArgs e) => _controller.OpenWorkspaceInExplorer();

    #endregion

    private Button BuildTinyAction(string text, string tooltip, Action onClick, bool isDanger = false)
    {
        var btn = new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(5, 0, 0, 0),
            FontSize = 11,
            Style = (Style)FindResource(isDanger ? "DangerButton" : "SecondaryButton"),
            ToolTip = tooltip
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TextBlock BuildEmptyHint(string text) => new()
    {
        Text = text,
        Foreground = ThemeManager.GetBrush("TextSubtle", "#AEAEB2"),
        FontSize = 12.5,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12, 52, 12, 0)
    };

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F2} MB"
    };

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
