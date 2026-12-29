using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Storage;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace LuMemo.App.Views;

public partial class StickyNoteWindow : Window
{
    private sealed record ProjectChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly WorkspaceController _controller;
    private readonly DispatcherTimer _autoSaveTimer;

    private NoteDocument _doc;
    private bool _suppressEvents;
    private bool _isDirty;
    private bool _isPinned;
    private bool _isFolded;
    private bool _isCheckpointExpanded;
    private bool _collapseCompletedTodos;
    private bool _isRawMode;
    private double _expandedHeight = 560;

    public StickyNoteWindow(WorkspaceController controller, NoteDocument doc, bool startPinned = false)
    {
        _controller = controller;
        _doc = doc;
        _isPinned = startPinned;
        // New unassigned draft defaults to collapsed checkpoint bar; project notes default to expanded
        _isCheckpointExpanded = !doc.IsDraft;

        InitializeComponent();

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            CommitSave();
        };

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);

        PopulateProjectCombo();
        ReloadFromDocument(doc);
        UpdatePinVisual();
        UpdateCheckpointVisibility();
    }

    public bool IsPinned => _isPinned;
    public bool IsFolded => _isFolded;

    public void ReloadFromDocument(NoteDocument freshDoc)
    {
        _doc = freshDoc;
        _suppressEvents = true;
        try
        {
            TitleTextBox.Text = _doc.Title;
            NextActionBox.Text = _doc.NextAction ?? "";
            BlockedByBox.Text = _doc.BlockedBy ?? "";
            AssigneeBox.Text = _doc.Assignee ?? "";

            int caret = BodyEditorBox.CaretIndex;
            BodyEditorBox.Text = _doc.Body;
            BodyEditorBox.CaretIndex = Math.Clamp(caret, 0, BodyEditorBox.Text.Length);

            SelectProjectInCombo(_doc.Project);
            UpdateStatusVisual();
            RemindSummaryText.Text = _doc.RemindAt.HasValue
                ? $"⏰ {_doc.RemindAt.Value:MM-dd HH:mm}"
                : "";

            ConflictBanner.Visibility = _doc.IsConflictFrozen ? Visibility.Visible : Visibility.Collapsed;
            SaveStatusText.Text = _doc.IsConflictFrozen
                ? "⏸ 冲突暂停自动保存"
                : $"已同步 · {_doc.UpdatedAt:HH:mm:ss}";

            RebuildTodoChecklist();
            RebuildAttachmentsPanel();
            if (_isRawMode)
                RawSourceBox.Text = FrontMatterCodec.Serialize(_doc);
        }
        finally
        {
            _suppressEvents = false;
            _isDirty = false;
        }
    }

    public void HandleExternalUpdate(NoteDocument diskDoc)
    {
        if (_isDirty)
        {
            // Apply local edits into model and trigger Store's safe merge / conflict freeze
            SyncUiIntoDocument();
            var outcome = _controller.SaveNote(_doc);
            if (outcome.Kind == SaveOutcomeKind.ConflictFrozen)
            {
                ConflictBanner.Visibility = Visibility.Visible;
                SaveStatusText.Text = "⏸ 冲突暂停自动保存";
            }
            else
            {
                ReloadFromDocument(outcome.Document);
                SaveStatusText.Text = "已合并外部更新";
            }
            return;
        }

        // Clean reload without losing cursor
        ReloadFromDocument(diskDoc);
        SaveStatusText.Text = $"外部已刷新 · {DateTime.Now:HH:mm:ss}";
    }

    public void SetFolded(bool folded)
    {
        if (_isFolded == folded)
            return;

        _isFolded = folded;
        if (folded)
        {
            _expandedHeight = ActualHeight > 120 ? ActualHeight : _expandedHeight;
            ConflictBanner.Visibility = Visibility.Collapsed;
            CheckpointContainer.Visibility = Visibility.Collapsed;
            BodyContainer.Visibility = Visibility.Collapsed;
            FooterBar.Visibility = Visibility.Collapsed;
            ResizeMode = ResizeMode.NoResize;
            Height = 56;
            FoldButton.Content = "▾";
            FoldButton.ToolTip = "展开完整便笺";
        }
        else
        {
            ConflictBanner.Visibility = _doc.IsConflictFrozen ? Visibility.Visible : Visibility.Collapsed;
            CheckpointContainer.Visibility = Visibility.Visible;
            BodyContainer.Visibility = Visibility.Visible;
            FooterBar.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            Height = _expandedHeight;
            FoldButton.Content = "—";
            FoldButton.ToolTip = "折叠为极简单行标题栏";
        }
    }

    public void FlushAndClose()
    {
        _autoSaveTimer.Stop();
        if (_isDirty && !_doc.IsConflictFrozen)
            CommitSave();
        Close();
    }

    public void CloseWithoutSaving()
    {
        _autoSaveTimer.Stop();
        _isDirty = false;
        Close();
    }

    private void PopulateProjectCombo()
    {
        ProjectComboBox.Items.Clear();
        ProjectComboBox.Items.Add(new ProjectChoice(null, "草稿"));
        foreach (var p in _controller.Config.Projects.Where(p => !p.Archived).OrderBy(p => p.Order))
            ProjectComboBox.Items.Add(new ProjectChoice(p.Id, p.Name));
    }

    private void SelectProjectInCombo(string? projectId)
    {
        foreach (ProjectChoice choice in ProjectComboBox.Items)
        {
            if (string.Equals(choice.Id, projectId, StringComparison.OrdinalIgnoreCase)
                || (choice.Id == null && string.IsNullOrWhiteSpace(projectId)))
            {
                ProjectComboBox.SelectedItem = choice;
                return;
            }
        }
        ProjectComboBox.SelectedIndex = 0;
    }

    private void UpdateStatusVisual()
    {
        var (fg, bg, border, dot) = _doc.Status.ToBadgePalette();
        TitleStatusDot.Fill = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(dot));
        StatusPillButton.Content = $"{_doc.Status.ToDisplayName()} ▾";
        StatusPillButton.Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(fg));
        StatusPillButton.Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(bg));
        StatusPillButton.BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(border));
    }

    private void UpdatePinVisual()
    {
        PinButton.Background = _isPinned
            ? new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#EFF6FF"))
            : WpfBrushes.Transparent;
        PinButton.Foreground = _isPinned
            ? new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#2563EB"))
            : new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#64748B"));
        Topmost = true;
    }

    private void UpdateCheckpointVisibility()
    {
        CheckpointFieldsPanel.Visibility = _isCheckpointExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleCheckpointButton.Content = _isCheckpointExpanded ? "▴ 收起" : "▾ 展开断点";
    }

    private void RebuildTodoChecklist()
    {
        TodoListPanel.Children.Clear();
        var todos = _doc.ExtractTodos();
        if (todos.Count == 0)
        {
            TodoSectionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        TodoSectionPanel.Visibility = Visibility.Visible;
        int doneCount = todos.Count(t => t.IsCompleted);
        CollapseDoneButton.Visibility = doneCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        CollapseDoneButton.Content = _collapseCompletedTodos
            ? $"▸ 展开已完成 ({doneCount})"
            : $"▾ 折叠已完成 ({doneCount})";

        foreach (var item in todos)
        {
            if (_collapseCompletedTodos && item.IsCompleted)
                continue;

            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

            if (!string.IsNullOrEmpty(item.CompletedDate))
            {
                var dateBadge = new Border
                {
                    Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#F8FAFC")),
                    BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#E2E8F0")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = item.CompletedDate[5..], // MM-dd
                        FontSize = 10.5,
                        Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#94A3B8"))
                    }
                };
                DockPanel.SetDock(dateBadge, Dock.Right);
                row.Children.Add(dateBadge);
            }

            var textBlock = new TextBlock
            {
                Text = item.Text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(item.IsCompleted ? "#94A3B8" : "#1E293B"))
            };
            if (item.IsCompleted)
                textBlock.TextDecorations = TextDecorations.Strikethrough;

            var cb = new WpfCheckBox
            {
                IsChecked = item.IsCompleted,
                Content = textBlock,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand
            };

            int lineIdx = item.LineIndex;
            cb.Click += (_, _) =>
            {
                bool nowChecked = cb.IsChecked == true;
                _doc.Body = TodoMarkdownHelper.ToggleTodoInPlace(BodyEditorBox.Text, lineIdx, nowChecked);
                _suppressEvents = true;
                BodyEditorBox.Text = _doc.Body;
                _suppressEvents = false;
                RebuildTodoChecklist();
                ScheduleAutoSave();
            };

            row.Children.Add(cb);
            TodoListPanel.Children.Add(row);
        }
    }

    private void RebuildAttachmentsPanel()
    {
        ThumbnailsWrap.Children.Clear();
        LinksWrap.Children.Clear();

        var images = _doc.ExtractImageRelativePaths();
        var links = _doc.ExtractLinks();

        if (images.Count == 0 && links.Count == 0)
        {
            AttachmentsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        AttachmentsPanel.Visibility = Visibility.Visible;

        foreach (var relPath in images)
        {
            string fullPath = _controller.Store.ResolveAssetFullPath(relPath);
            if (!File.Exists(fullPath))
                continue;

            try
            {
                // Lazy low-memory thumbnail decode (220px width, OnLoad so file handle is never locked!)
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 220;
                bmp.UriSource = new Uri(fullPath);
                bmp.EndInit();
                bmp.Freeze();

                var thumbBorder = new Border
                {
                    Width = 128,
                    Margin = new Thickness(0, 0, 8, 6),
                    BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#DBE2EC")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#F8FAFC")),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = $"点击用 Windows 默认照片查看器打开：{Path.GetFileName(fullPath)}"
                };

                var sp = new StackPanel();
                sp.Children.Add(new System.Windows.Controls.Image
                {
                    Source = bmp,
                    Height = 68,
                    Stretch = Stretch.UniformToFill
                });
                sp.Children.Add(new TextBlock
                {
                    Text = Path.GetFileName(fullPath),
                    FontSize = 10,
                    Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#64748B")),
                    Padding = new Thickness(5, 3, 5, 3),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                thumbBorder.Child = sp;
                string capturedFullPath = fullPath;
                thumbBorder.MouseLeftButtonUp += (_, _) => OpenWithSystemShell(capturedFullPath);
                ThumbnailsWrap.Children.Add(thumbBorder);
            }
            catch
            {
                // Ignore corrupt image files without crashing note view
            }
        }

        foreach (var link in links)
        {
            var chip = new WpfButton
            {
                Content = $"{(link.IsWebUrl ? "🔗" : "📁")} {link.DisplayLabel}",
                FontSize = 11.5,
                Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#1D4ED8")),
                Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#F8FAFC")),
                BorderBrush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#DBE2EC")),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = link.Target
            };
            string target = link.Target;
            chip.Click += (_, _) => OpenWithSystemShell(target);
            LinksWrap.Children.Add(chip);
        }
    }

    private static void OpenWithSystemShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"无法打开目标：{target}\n{ex.Message}", "Lu-memo", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SyncUiIntoDocument()
    {
        _doc.Title = string.IsNullOrWhiteSpace(TitleTextBox.Text) ? "未命名便笺" : TitleTextBox.Text.Trim();
        _doc.NextAction = string.IsNullOrWhiteSpace(NextActionBox.Text) ? null : NextActionBox.Text.Trim();
        _doc.BlockedBy = string.IsNullOrWhiteSpace(BlockedByBox.Text) ? null : BlockedByBox.Text.Trim();
        _doc.Assignee = string.IsNullOrWhiteSpace(AssigneeBox.Text) ? null : AssigneeBox.Text.Trim();
        _doc.Body = BodyEditorBox.Text;
    }

    private void ScheduleAutoSave()
    {
        if (_suppressEvents)
            return;

        _isDirty = true;
        if (_doc.IsConflictFrozen)
        {
            SaveStatusText.Text = "⏸ 冲突暂停自动保存";
            return;
        }

        SaveStatusText.Text = "编辑中...";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void CommitSave()
    {
        if (!_isDirty || _doc.IsConflictFrozen)
            return;

        SyncUiIntoDocument();
        var outcome = _controller.SaveNote(_doc);
        if (outcome.Kind == SaveOutcomeKind.ConflictFrozen)
        {
            ConflictBanner.Visibility = Visibility.Visible;
            SaveStatusText.Text = "⏸ 冲突暂停自动保存";
        }
        else
        {
            _doc = outcome.Document;
            _isDirty = false;
            SaveStatusText.Text = outcome.Kind == SaveOutcomeKind.MergedAndSaved
                ? $"已合并保存 · {DateTime.Now:HH:mm:ss}"
                : $"已自动保存 · {DateTime.Now:HH:mm:ss}";
            if (_isRawMode)
                RawSourceBox.Text = FrontMatterCodec.Serialize(_doc);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            SetFolded(!_isFolded);
            return;
        }
        if (e.OriginalSource is not System.Windows.Controls.TextBox)
            DragMove();
    }

    private void EditorField_Changed(object sender, TextChangedEventArgs e) => ScheduleAutoSave();

    private void BodyEditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents)
            return;
        _doc.Body = BodyEditorBox.Text;
        RebuildTodoChecklist();
        RebuildAttachmentsPanel();
        ScheduleAutoSave();
    }

    private void BodyEditorBox_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        // Intercept Ctrl+V when clipboard contains a screenshot image
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (WpfClipboard.ContainsImage())
            {
                e.Handled = true;
                var imgSource = WpfClipboard.GetImage();
                if (imgSource != null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(imgSource));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);

                    SyncUiIntoDocument();
                    _controller.SaveClipboardOrDroppedImage(_doc, ms.ToArray());
                    ReloadFromDocument(_doc);
                }
            }
        }
    }

    private void Window_PreviewDragOver(object sender, WpfDragEventArgs e)
    {
        if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, WpfDragEventArgs e)
    {
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop))
            return;

        if (e.Data.GetData(WpfDataFormats.FileDrop) is not string[] droppedPaths)
            return;

        SyncUiIntoDocument();
        string eol = string.IsNullOrEmpty(_doc.LineEnding) ? "\n" : _doc.LineEnding;

        foreach (var path in droppedPaths)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif" && File.Exists(path))
            {
                var bytes = File.ReadAllBytes(path);
                _controller.SaveClipboardOrDroppedImage(_doc, bytes);
            }
            else
            {
                // Non-image file or folder: insert clickable local link without copying large files
                string name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name)) name = path;
                string mdLink = $"[{name}]({path})";
                _doc.Body = string.IsNullOrWhiteSpace(_doc.Body) ? mdLink : $"{_doc.Body.TrimEnd()}{eol}{mdLink}";
                _controller.SaveNote(_doc);
            }
        }

        ReloadFromDocument(_doc);
    }

    private void ProjectComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || ProjectComboBox.SelectedItem is not ProjectChoice choice)
            return;

        bool wasDraft = _doc.IsDraft;
        _doc.Project = choice.Id;

        // Auto-expand checkpoint header when binding a draft to a project
        if (wasDraft && !_doc.IsDraft && !_isCheckpointExpanded)
        {
            _isCheckpointExpanded = true;
            UpdateCheckpointVisibility();
        }

        ScheduleAutoSave();
    }

    private void StatusPillButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new WpfContextMenu();
        foreach (var status in NoteStatusCodec.All)
        {
            var mi = new WpfMenuItem { Header = status.ToDisplayName() };
            var captured = status;
            mi.Click += (_, _) =>
            {
                _doc.Status = captured;
                UpdateStatusVisual();
                ScheduleAutoSave();
            };
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = StatusPillButton;
        menu.IsOpen = true;
    }

    private void GroupSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        var siblings = _controller.GetNotesForGroup(_doc.Project);
        var menu = new WpfContextMenu();
        foreach (var note in siblings)
        {
            var mi = new WpfMenuItem
            {
                Header = $"{note.Title}  [{note.Status.ToDisplayName()}]",
                FontWeight = note.Id == _doc.Id ? FontWeights.Bold : FontWeights.Normal
            };
            string targetId = note.Id;
            mi.Click += (_, _) => _controller.OpenNote(targetId);
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var createItem = new WpfMenuItem { Header = "+ 在当前分组新建便笺" };
        createItem.Click += (_, _) => _controller.CreateAndOpenNote(_doc.Project, withCheckpointSkeleton: !_doc.IsDraft);
        menu.Items.Add(createItem);

        menu.PlacementTarget = GroupSwitchButton;
        menu.IsOpen = true;
    }

    private void ToggleCheckpointButton_Click(object sender, RoutedEventArgs e)
    {
        _isCheckpointExpanded = !_isCheckpointExpanded;
        UpdateCheckpointVisibility();
    }

    private void CollapseDoneButton_Click(object sender, RoutedEventArgs e)
    {
        _collapseCompletedTodos = !_collapseCompletedTodos;
        RebuildTodoChecklist();
    }

    private void FoldButton_Click(object sender, RoutedEventArgs e) => SetFolded(!_isFolded);

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        UpdatePinVisual();
        _controller.OnNotePinChanged(this, _isPinned);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => FlushAndClose();

    private void ContinuousCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        CommitSave();
        _controller.StartContinuousCapture(_doc.Id);
    }

    private void RawToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isRawMode = !_isRawMode;
        if (_isRawMode)
        {
            SyncUiIntoDocument();
            RawSourceBox.Text = FrontMatterCodec.Serialize(_doc);
            RawSourceBox.Visibility = Visibility.Visible;
            WysiwygScroll.Visibility = Visibility.Collapsed;
            RawToggleButton.Content = "返回编辑";
        }
        else
        {
            RawSourceBox.Visibility = Visibility.Collapsed;
            WysiwygScroll.Visibility = Visibility.Visible;
            RawToggleButton.Content = "</> 源码";
        }
    }

    private void OpenExternalButton_Click(object sender, RoutedEventArgs e)
    {
        CommitSave();
        OpenWithSystemShell(_doc.FilePath);
    }

    private void ConflictKeepLocal_Click(object sender, RoutedEventArgs e)
    {
        SyncUiIntoDocument();
        var updated = _controller.Store.ResolveConflictKeepLocal(_doc);
        ReloadFromDocument(updated);
        SaveStatusText.Text = "已保留本地并备份外部至 recovery/";
        _controller.RefreshDockAndOverview();
    }

    private void ConflictUseExternal_Click(object sender, RoutedEventArgs e)
    {
        SyncUiIntoDocument();
        var fresh = _controller.Store.ResolveConflictUseExternal(_doc);
        ReloadFromDocument(fresh);
        SaveStatusText.Text = "已采用外部并备份本地至 recovery/";
        _controller.RefreshDockAndOverview();
    }

    private void ConflictViewDiff_Click(object sender, RoutedEventArgs e)
    {
        var ext = _doc.ConflictExternalContent ?? "(无外部内容)";
        WpfMessageBox.Show(ext, $"外部磁盘版本 — {_doc.Title}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (_isDirty && !_doc.IsConflictFrozen)
        {
            _autoSaveTimer.Stop();
            CommitSave();
        }
    }
}
