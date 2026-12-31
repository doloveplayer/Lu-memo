using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LuMemo.App.Capture;
using LuMemo.App.Controls;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using LuMemo.Core.Storage;
using Path = System.IO.Path;

namespace LuMemo.App.Views;

public partial class StickyNoteWindow : Window
{
    private static readonly (string Name, string Hex)[] PaletteColors =
    [
        ("默认色", "#2C2C2E"),
        ("次要灰", "#8E8E93"),
        ("iOS 蓝", "#007AFF"),
        ("警示红", "#D70015"),
        ("完成绿", "#34C759"),
        ("提醒橙", "#D97706"),
        ("标注紫", "#7C3AED")
    ];

    private static readonly SolidColorBrush GalleryDarkBgBrush = CreateFrozenBrush("#141416");
    private static readonly SolidColorBrush GalleryChromeBgBrush = CreateFrozenBrush("#CC1C1C1E");
    private static readonly SolidColorBrush GalleryThumbBgBrush = CreateFrozenBrush("#AA1C1C1E");

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private readonly WorkspaceController _controller;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _layoutCaptureTimer;

    private NoteDocument _doc;
    private StructuredNoteBody _structured = new();
    private bool _suppressEvents;
    private bool _isDirty;
    private const string ImageChipDragFormat = "LuMemoImageChip";

    private sealed class MasonryCardEntry
    {
        public required Grid Card { get; init; }
        public required Border ImageBorder { get; init; }
        public required Image ImageView { get; init; }
        public required TextBlock LabelBlock { get; init; }
        public required string RelativePath { get; init; }
        public required string FullPath { get; init; }
        public string Label { get; set; } = "";
        public double AspectRatio { get; set; } = 1.5;
        public bool IsDecoded { get; set; }
        public double CurrentWidth { get; set; }
        public double CurrentHeight { get; set; }
    }

    private int _galleryLoadVersion;
    private bool _masonryRelayoutQueued;

    private bool _isPinned;
    private bool _isFolded;
    private bool _collapseCompletedTodos;
    private bool _isImagesCollapsed;
    private bool _isRawMode;
    private double _savedGalleryHeight = 215;
    private string? _expandedImagePath;
    private readonly List<MasonryCardEntry> _masonryCards = [];
    private readonly Dictionary<string, double> _perImageWidthOverride = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _singleClickTimer;
    private string? _pendingSingleClickPath;
    private Point? _galleryDragStart;
    private MasonryCardEntry? _galleryDragCandidate;
    private double _expandedWidth = 476;
    private double _expandedHeight = 560;
    private bool _capsulePointerDown;
    private bool _capsuleDragged;
    private Point _capsuleDownPos;
    private double _currentFontSize = RichTextMarkdownConverter.DefaultFontSize;
    private string _currentColorHex = "#007AFF";
    private bool _applyingLayout;
    private bool _pendingStartFolded;
    private RichTextBox? _activeRichBox;

    private RichTextBox ActiveRichBox
    {
        get
        {
            if (_activeRichBox != null && _activeRichBox.Visibility == Visibility.Visible)
                return _activeRichBox;
            if (ProseRichBox.Visibility == Visibility.Visible)
                return ProseRichBox;
            if (TrailingProsePanel.Visibility == Visibility.Visible)
                return TrailingProseRichBox;
            ProseRichBox.Visibility = Visibility.Visible;
            return ProseRichBox;
        }
    }

    public StickyNoteWindow(WorkspaceController controller, NoteDocument doc, bool startPinned = false, NoteWindowLayout? initialLayout = null)
    {
        _controller = controller;
        _doc = doc;
        _isPinned = startPinned;

        InitializeComponent();

        // Pre-apply collapsed/folded flags BEFORE initial ReloadFromDocument so hidden galleries decode zero bitmaps on open
        if (initialLayout != null)
        {
            _isImagesCollapsed = initialLayout.IsImagesCollapsed;
            _pendingStartFolded = initialLayout.IsFolded;
            _savedGalleryHeight = Math.Clamp(initialLayout.GalleryHeight > 80 ? initialLayout.GalleryHeight : 215, 96, 600);
        }

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            CommitSave();
        };

        _layoutCaptureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _layoutCaptureTimer.Tick += (_, _) =>
        {
            _layoutCaptureTimer.Stop();
            if (!_applyingLayout && IsLoaded)
                _controller.SaveNoteWindowLayout(_doc.Id, CaptureLayoutState());
        };

        _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(210) };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            if (_pendingSingleClickPath != null)
            {
                string path = _pendingSingleClickPath;
                _pendingSingleClickPath = null;
                _expandedImagePath = string.Equals(_expandedImagePath, path, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : path;
                ArrangeMasonryGallery();
            }
        };

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);
        Loaded += (_, _) =>
        {
            if (_pendingStartFolded)
            {
                _pendingStartFolded = false;
                SetFolded(true);
            }
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            _layoutCaptureTimer.Stop();
            ThemeManager.ThemeChanged -= OnThemeChanged;
            UnloadGalleryBitmaps(triggerCleanup: _masonryCards.Count > 0);
        };

        ReloadFromDocument(doc);
        UpdatePinVisual();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!_isDirty)
        {
            ReloadFromDocument(_doc);
        }
        else
        {
            RichTextMarkdownConverter.RefreshDocumentThemeBrushes(ProseRichBox.Document);
            RichTextMarkdownConverter.RefreshDocumentThemeBrushes(TrailingProseRichBox.Document);
            UpdateStatusVisual();
            RebuildTodoChecklist();
            RebuildEditableTable();
            UpdateProjectVisual();
            UpdateReminderVisual();
            UpdatePinVisual();
            UpdateGallerySectionVisibility(_masonryCards.Count);
        }
    }

    public void ApplySavedLayout(NoteWindowLayout layout)
    {
        _applyingLayout = true;
        try
        {
            _expandedWidth = Math.Clamp(layout.Width > 200 ? layout.Width : 476, MinWidth, 1400);
            _expandedHeight = Math.Clamp(layout.Height > 140 ? layout.Height : 560, 180, 1100);
            Width = _expandedWidth;
            Height = _expandedHeight;

            if (layout.Left.HasValue && layout.Top.HasValue)
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                double vRight = vLeft + SystemParameters.VirtualScreenWidth;
                double vBottom = vTop + SystemParameters.VirtualScreenHeight;

                Left = Math.Clamp(layout.Left.Value, vLeft + 8, Math.Max(vLeft + 8, vRight - 140));
                Top = Math.Clamp(layout.Top.Value, vTop + 8, Math.Max(vTop + 8, vBottom - 80));
            }

            _savedGalleryHeight = Math.Clamp(layout.GalleryHeight > 80 ? layout.GalleryHeight : 215, 96, 600);
            _isImagesCollapsed = layout.IsImagesCollapsed;
            if (ImageZoomSlider != null)
                ImageZoomSlider.Value = Math.Clamp(layout.ImageZoom > 80 ? layout.ImageZoom : 185, ImageZoomSlider.Minimum, ImageZoomSlider.Maximum);

            UpdateGallerySectionVisibility(_masonryCards.Count);
            if (_isImagesCollapsed || layout.IsFolded)
            {
                UnloadGalleryBitmaps(triggerCleanup: false);
            }
            else if (_masonryCards.Count > 0)
            {
                GallerySectionRow.Height = new GridLength(_savedGalleryHeight);
            }

            _pendingStartFolded = layout.IsFolded;
        }
        finally
        {
            _applyingLayout = false;
        }
    }

    public void ApplyInheritedSize(double width, double height)
    {
        if (_isFolded)
            return;
        _applyingLayout = true;
        try
        {
            _expandedWidth = Math.Clamp(width > 200 ? width : 476, MinWidth, 1400);
            _expandedHeight = Math.Clamp(height > 140 ? height : 560, 180, 1100);
            Width = _expandedWidth;
            Height = _expandedHeight;
        }
        finally
        {
            _applyingLayout = false;
        }
        PersistLayoutState();
    }

    public NoteWindowLayout CaptureLayoutState()
    {
        double curW = ActualWidth > 180 ? ActualWidth : (!double.IsNaN(Width) && Width > 180 ? Width : _expandedWidth);
        double curH = ActualHeight > 120 ? ActualHeight : (!double.IsNaN(Height) && Height > 120 ? Height : _expandedHeight);
        double w = _isFolded ? _expandedWidth : curW;
        double h = _isFolded ? _expandedHeight : curH;
        double galH = (!_isImagesCollapsed && GallerySectionRow.Height.IsAbsolute && GallerySectionRow.Height.Value >= 80)
            ? GallerySectionRow.Height.Value
            : _savedGalleryHeight;

        return new NoteWindowLayout
        {
            Left = double.IsNaN(Left) ? null : Math.Round(Left, 1),
            Top = double.IsNaN(Top) ? null : Math.Round(Top, 1),
            Width = Math.Round(w, 1),
            Height = Math.Round(h, 1),
            IsFolded = _isFolded,
            GalleryHeight = Math.Round(galH, 1),
            ImageZoom = Math.Round(ImageZoomSlider?.Value ?? 185, 1),
            IsImagesCollapsed = _isImagesCollapsed
        };
    }

    private void PersistLayoutState(bool immediate = false)
    {
        if (_applyingLayout || !IsLoaded)
            return;
        if (immediate)
        {
            _layoutCaptureTimer.Stop();
            _controller.SaveNoteWindowLayout(_doc.Id, CaptureLayoutState());
            return;
        }
        _layoutCaptureTimer.Stop();
        _layoutCaptureTimer.Start();
    }

    public bool IsPinned => _isPinned;
    public bool IsFolded => _isFolded;

    public void RevealImagesAfterCapture(NoteDocument freshDoc)
    {
        _isImagesCollapsed = false;
        if (string.Equals(_doc.Id, freshDoc.Id, StringComparison.OrdinalIgnoreCase) && _masonryCards.Count > 0)
        {
            var freshStructured = StructuredBodyCodec.Parse(freshDoc.Body);
            var existingPaths = new HashSet<string>(_masonryCards.Select(c => c.RelativePath), StringComparer.OrdinalIgnoreCase);
            var addedImages = freshStructured.Images.Where(img => !existingPaths.Contains(img.RelativePath)).ToList();

            if (addedImages.Count > 0 && freshStructured.Images.Count == _masonryCards.Count + addedImages.Count)
            {
                _doc = freshDoc;
                _structured.Images = freshStructured.Images;
                foreach (var imgItem in addedImages)
                {
                    string fullPath = _controller.Store.ResolveAssetFullPath(imgItem.RelativePath, _doc.FilePath);
                    if (!File.Exists(fullPath))
                        continue;
                    var entry = CreateMasonryCardEntry(imgItem, fullPath);
                    _masonryCards.Add(entry);
                    MasonryCanvas.Children.Add(entry.Card);
                }
                UpdateGallerySectionVisibility(_masonryCards.Count);
                RestoreGalleryBitmapsIfVisible();
                ScheduleMasonryRelayout();
                SaveStatusText.Text = $"已存入截图 · {_doc.UpdatedAt:HH:mm:ss}";
                return;
            }
        }
        ReloadFromDocument(freshDoc);
    }

    public void ReloadFromDocument(NoteDocument freshDoc)
    {
        _doc = freshDoc;
        _structured = StructuredBodyCodec.Parse(_doc.Body);

        _suppressEvents = true;
        try
        {
            TitleDisplayBlock.Text = _doc.Title;
            TitleEditBox.Text = _doc.Title;
            CapsuleTitleText.Text = _doc.Title;
            UpdateStatusVisual();
            UpdateProjectVisual();
            UpdateReminderVisual();

            ProseRichBox.Document = RichTextMarkdownConverter.MarkdownToFlowDocument(
                _structured.ProseMarkdown,
                OpenRelativeOrAbsoluteTarget);
            TrailingProseRichBox.Document = RichTextMarkdownConverter.MarkdownToFlowDocument(
                _structured.TrailingProseMarkdown,
                OpenRelativeOrAbsoluteTarget);

            RebuildTodoChecklist();
            RebuildEditableTable();
            UpdateTrailingProseVisibility();
            RebuildImageGallery();

            ConflictBanner.Visibility = _doc.IsConflictFrozen ? Visibility.Visible : Visibility.Collapsed;
            SaveStatusText.Text = _doc.IsConflictFrozen
                ? "⏸ 冲突暂停自动保存"
                : $"已同步 · {_doc.UpdatedAt:HH:mm:ss}";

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

        ReloadFromDocument(diskDoc);
        SaveStatusText.Text = $"外部已刷新 · {DateTime.Now:HH:mm:ss}";
    }

    public void SetFolded(bool folded)
    {
        if (_isFolded == folded)
            return;

        if (folded)
        {
            EndTitleRename(commit: true);
            if (ExpandedCardRoot.Visibility == Visibility.Visible)
            {
                if (ActualWidth >= 320) _expandedWidth = ActualWidth;
                if (ActualHeight >= 140) _expandedHeight = ActualHeight;
            }

            _applyingLayout = true;
            try
            {
                _isFolded = true;
                CapsuleTitleText.Text = _doc.Title;
                UpdateStatusVisual();

                ExpandedCardRoot.Visibility = Visibility.Collapsed;
                FoldedCapsuleRoot.Visibility = Visibility.Visible;
                CapsuleCloseButton.Visibility = Visibility.Collapsed;

                ResizeMode = ResizeMode.NoResize;
                MinWidth = 0;
                MinHeight = 0;
                SizeToContent = SizeToContent.WidthAndHeight;
                UpdateLayout();
            }
            finally
            {
                _applyingLayout = false;
            }

            UnloadGalleryBitmaps(triggerCleanup: _masonryCards.Count > 0);
        }
        else
        {
            double targetW = Math.Clamp(_expandedWidth >= 320 ? _expandedWidth : 476, 320, 1400);
            double targetH = Math.Clamp(_expandedHeight >= 180 ? _expandedHeight : 560, 180, 1100);

            _applyingLayout = true;
            try
            {
                _isFolded = false;
                FoldedCapsuleRoot.Visibility = Visibility.Collapsed;
                ExpandedCardRoot.Visibility = Visibility.Visible;

                SizeToContent = SizeToContent.Manual;
                MinWidth = 320;
                MinHeight = 56;
                ResizeMode = ResizeMode.CanResize;
                Width = targetW;
                Height = targetH;
                UpdateLayout();

                _expandedWidth = targetW;
                _expandedHeight = targetH;
            }
            finally
            {
                _applyingLayout = false;
            }

            RestoreGalleryBitmapsIfVisible();
            Dispatcher.BeginInvoke(ArrangeMasonryGallery, DispatcherPriority.Loaded);
        }

        PersistLayoutState(immediate: true);
    }

    public void FlushAndClose()
    {
        PersistLayoutState(immediate: true);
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

    public void RefreshStatusPill() => UpdateStatusVisual();
    public void RefreshProjectPill() => UpdateProjectVisual();

    /// <summary>
    /// Refreshes backing file path, project pill, and masonry gallery FullPaths when the note's
    /// owning project group is renamed or deleted while this note window is open (Issue #7 B1).
    /// </summary>
    public void RefreshAfterFilePathRelocated(string newFilePath, string? newProjectId)
    {
        _doc.FilePath = newFilePath;
        _doc.Project = newProjectId;
        UpdateProjectVisual();
        if (_masonryCards.Count > 0)
            RebuildImageGallery();
    }

    public void RefreshImageAsset(string fullAssetPath)
    {
        var entry = _masonryCards.FirstOrDefault(c => string.Equals(c.FullPath, fullAssetPath, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            return;

        entry.IsDecoded = false;
        if (!_isFolded && !_isImagesCollapsed)
            BeginDecodeCardThumbnailAsync(entry, _galleryLoadVersion);
    }

    private void UpdateReminderVisual()
    {
        bool overdue = _doc.RemindAt.HasValue && _doc.RemindAt.Value <= DateTimeOffset.Now;

        if (!_doc.RemindAt.HasValue)
        {
            ReminderLabelText.Visibility = Visibility.Collapsed;
            ReminderLabelText.Text = "";
            ReminderButton.Foreground = ThemeManager.GetBrush("TextMuted", "#8E8E93");
            ReminderButton.Background = Brushes.Transparent;
            ReminderButton.BorderBrush = Brushes.Transparent;
            ReminderButton.ToolTip = "设置便笺提醒";
        }
        else
        {
            var rep = ReminderRepeatCodec.Parse(_doc.RemindRepeat);
            string repSuffix = rep == ReminderRepeat.None ? "" : $" · {rep.ToDisplayName()}";
            string timeText = _doc.RemindAt.Value.LocalDateTime.ToString("MM-dd HH:mm");

            ReminderLabelText.Visibility = Visibility.Visible;
            ReminderLabelText.Text = overdue ? "已到期" : timeText;
            ReminderButton.Foreground = overdue
                ? ThemeManager.GetBrush("DangerText", "#D70015")
                : ThemeManager.GetBrush("WarningText", "#B45309");
            ReminderButton.Background = overdue
                ? ThemeManager.GetBrush("DangerBg", "#FFF1F0")
                : ThemeManager.GetBrush("WarningBg", "#FFF7E6");
            ReminderButton.BorderBrush = overdue
                ? ThemeManager.GetBrush("DangerBorder", "#FFC9C9")
                : ThemeManager.GetBrush("WarningBorder", "#FFD591");
            string noteLine = string.IsNullOrWhiteSpace(_doc.RemindNote) ? "" : $"\n内容：{_doc.RemindNote}";
            ReminderButton.ToolTip = $"提醒时间：{_doc.RemindAt.Value.LocalDateTime:yyyy-MM-dd HH:mm}{repSuffix}{noteLine}\n（点击修改或清除）";
        }

        UpdateCapsuleOverdueVisual(overdue);
    }

    private void UpdateCapsuleOverdueVisual(bool overdue)
    {
        if (CapsuleOverdueIcon == null || CapsuleSurface == null)
            return;

        CapsuleOverdueIcon.Visibility = overdue ? Visibility.Visible : Visibility.Collapsed;
        if (overdue)
        {
            CapsuleSurface.BorderBrush = ThemeManager.GetBrush("DangerText", "#D70015");
            CapsuleSurface.BorderThickness = new Thickness(1.5);
        }
        else
        {
            var st = NoteStatusCodec.Resolve(_doc.StatusKey, _controller.Config.CustomStatuses, ThemeManager.IsDarkActive);
            CapsuleSurface.BorderBrush = RichTextMarkdownConverter.BrushFromHex(st.BorderHex);
            CapsuleSurface.BorderThickness = new Thickness(1.2);
        }
    }

    private void UpdateStatusVisual()
    {
        var st = NoteStatusCodec.Resolve(_doc.StatusKey, _controller.Config.CustomStatuses, ThemeManager.IsDarkActive);
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = RichTextMarkdownConverter.BrushFromHex(st.DotHex),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(new TextBlock
        {
            Text = st.DisplayName,
            Foreground = RichTextMarkdownConverter.BrushFromHex(st.ForegroundHex),
            VerticalAlignment = VerticalAlignment.Center
        });
        StatusPillButton.Content = sp;
        StatusPillButton.Background = RichTextMarkdownConverter.BrushFromHex(st.BackgroundHex);
        StatusPillButton.BorderBrush = RichTextMarkdownConverter.BrushFromHex(st.BorderHex);

        // Dual-theme status color mapping onto 34px Dynamic-Island-inspired capsule
        var fgBrush = RichTextMarkdownConverter.BrushFromHex(st.ForegroundHex);
        var dotBrush = RichTextMarkdownConverter.BrushFromHex(st.DotHex);
        CapsuleSurface.Background = RichTextMarkdownConverter.BrushFromHex(st.BackgroundHex);
        CapsuleStatusDot.Fill = dotBrush;
        CapsuleStatusHalo.Fill = dotBrush;
        CapsuleTitleText.Foreground = fgBrush;
        CapsuleSepText.Foreground = fgBrush;
        CapsuleStatusText.Foreground = fgBrush;
        CapsuleStatusText.Text = st.DisplayName;

        bool overdue = _doc.RemindAt.HasValue && _doc.RemindAt.Value <= DateTimeOffset.Now;
        UpdateCapsuleOverdueVisual(overdue);
    }

    private void UpdateProjectVisual()
    {
        var projCfg = _doc.IsDraft ? null : _controller.Config.Projects.FirstOrDefault(p => p.Id.Equals(_doc.Project, StringComparison.OrdinalIgnoreCase));
        string projName = _doc.IsDraft ? "草稿" : (projCfg?.Name ?? _doc.Project!);
        string dotHex = projCfg?.Color ?? "#8E8E93";

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new ProjectBadge
        {
            Icon = projCfg?.Icon,
            Accent = RichTextMarkdownConverter.BrushFromHex(dotHex),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = projName,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (TryFindResource("IconChevronDown") is Geometry chev)
        {
            content.Children.Add(new System.Windows.Shapes.Path
            {
                Data = chev,
                Stretch = Stretch.Uniform,
                Width = 8,
                Height = 8,
                Margin = new Thickness(4, 1, 0, 0),
                Stroke = _doc.IsDraft ? ThemeManager.GetBrush("TextMuted", "#8E8E93") : ThemeManager.GetBrush("AccentText", "#0066D6"),
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        ProjectPillButton.Content = content;
        ProjectPillButton.Foreground = _doc.IsDraft
            ? ThemeManager.GetBrush("TextSecondary", "#636366")
            : ThemeManager.GetBrush("AccentText", "#0066D6");
        ProjectPillButton.Background = _doc.IsDraft
            ? ThemeManager.GetBrush("BgSubtle", "#F2F2F7")
            : ThemeManager.GetBrush("AccentBg", "#E8F2FF");
        ProjectPillButton.BorderBrush = _doc.IsDraft
            ? ThemeManager.GetBrush("BorderDefault", "#E5E5EA")
            : ThemeManager.GetBrush("AccentBorder", "#B3D7FF");
    }

    private void UpdatePinVisual()
    {
        PinButton.Background = _isPinned ? ThemeManager.GetBrush("AccentBg", "#E8F2FF") : Brushes.Transparent;
        PinButton.Foreground = _isPinned ? ThemeManager.GetBrush("BrandPrimary", "#007AFF") : ThemeManager.GetBrush("TextMuted", "#8E8E93");
        Topmost = true;
    }

    #region Apple-Notes Circular Todo List

    private void RebuildTodoChecklist(int focusIndex = -1)
    {
        TodoListPanel.Children.Clear();
        if (_structured.Todos.Count == 0)
        {
            TodoSectionPanel.Visibility = Visibility.Collapsed;
            UpdateTrailingProseVisibility();
            return;
        }

        TodoSectionPanel.Visibility = Visibility.Visible;
        UpdateTrailingProseVisibility();
        int doneCount = _structured.Todos.Count(t => t.IsCompleted);
        CollapseDoneButton.Visibility = doneCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        CollapseDoneButton.Content = _collapseCompletedTodos
            ? $"▸ 展开已完成 ({doneCount})"
            : $"▾ 折叠已完成 ({doneCount})";

        TextBox? boxToFocus = null;

        for (int i = 0; i < _structured.Todos.Count; i++)
        {
            var item = _structured.Todos[i];
            if (_collapseCompletedTodos && item.IsCompleted)
                continue;

            int capturedIndex = i;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };

            // Right side: optional completion date + subtle delete button
            var delBtn = new Button
            {
                Content = "×",
                Width = 20,
                Height = 20,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = ThemeManager.GetBrush("TextSubtle", "#AEAEB2"),
                FontSize = 13,
                Cursor = Cursors.Hand,
                ToolTip = "移除此条待办",
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += (_, _) =>
            {
                if (capturedIndex < _structured.Todos.Count)
                {
                    _structured.Todos.RemoveAt(capturedIndex);
                    RebuildTodoChecklist();
                    ScheduleAutoSave();
                }
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            row.Children.Add(delBtn);

            if (item.IsCompleted && !string.IsNullOrEmpty(item.CompletedDate))
            {
                string shortDate = item.CompletedDate.Length >= 10 ? item.CompletedDate[5..10] : item.CompletedDate;
                var dateLabel = new TextBlock
                {
                    Text = shortDate,
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI"),
                    Foreground = ThemeManager.GetBrush("TextMuted", "#8E8E93"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 4, 0)
                };
                DockPanel.SetDock(dateLabel, Dock.Right);
                row.Children.Add(dateLabel);
            }

            // Left side: iOS Circular Check Button (SuccessColor fill + crisp vector checkmark)
            var checkMark = item.IsCompleted && TryFindResource("IconCheck") is Geometry checkGeo
                ? new System.Windows.Shapes.Path
                {
                    Data = checkGeo,
                    Stretch = Stretch.Uniform,
                    Width = 10,
                    Height = 10,
                    Stroke = Brushes.White,
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
                : null;

            var successBrush = ThemeManager.GetBrush("SuccessColor", "#34C759");
            var circleBorder = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.6),
                BorderBrush = item.IsCompleted ? successBrush : ThemeManager.GetBrush("BorderOuter", "#D1D1D6"),
                Background = item.IsCompleted ? successBrush : Brushes.Transparent,
                Margin = new Thickness(0, 1, 9, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand,
                Child = checkMark
            };
            circleBorder.MouseLeftButtonUp += (_, _) =>
            {
                item.IsCompleted = !item.IsCompleted;
                item.CompletedDate = item.IsCompleted ? DateTime.Now.ToString("yyyy-MM-dd") : null;
                RebuildTodoChecklist();
                ScheduleAutoSave();
            };
            DockPanel.SetDock(circleBorder, Dock.Left);
            row.Children.Add(circleBorder);

            // Inline editable todo text
            var textBox = new TextBox
            {
                Text = item.Text,
                FontSize = 13.5,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = item.IsCompleted
                    ? ThemeManager.GetBrush("TextSubtle", "#94A3B8")
                    : ThemeManager.GetBrush("TextBody", "#1E293B"),
                CaretBrush = ThemeManager.GetBrush("TextPrimary", "#0F172A"),
                TextDecorations = item.IsCompleted ? TextDecorations.Strikethrough : null,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            textBox.TextChanged += (_, _) =>
            {
                if (_suppressEvents) return;
                item.Text = textBox.Text;
                ScheduleAutoSave();
            };
            textBox.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    // Pressing Enter on an empty last todo exits the todo list into the trailing text area below!
                    if (string.IsNullOrWhiteSpace(textBox.Text) && capturedIndex == _structured.Todos.Count - 1)
                    {
                        _structured.Todos.RemoveAt(capturedIndex);
                        RebuildTodoChecklist();
                        FocusTrailingProseBox();
                        ScheduleAutoSave();
                        return;
                    }
                    _structured.Todos.Insert(capturedIndex + 1, new EditableTodoItem());
                    RebuildTodoChecklist(focusIndex: capturedIndex + 1);
                    ScheduleAutoSave();
                }
                else if (e.Key == Key.Up && capturedIndex == 0)
                {
                    e.Handled = true;
                    RevealAndFocusLeadingProseBox();
                }
                else if (e.Key == Key.Back && string.IsNullOrEmpty(textBox.Text))
                {
                    e.Handled = true;
                    _structured.Todos.RemoveAt(capturedIndex);
                    RebuildTodoChecklist(focusIndex: Math.Max(0, capturedIndex - 1));
                    ScheduleAutoSave();
                }
            };

            if (capturedIndex == focusIndex)
                boxToFocus = textBox;

            row.Children.Add(textBox);
            TodoListPanel.Children.Add(row);
        }

        if (boxToFocus != null)
        {
            Dispatcher.BeginInvoke(() =>
            {
                boxToFocus.Focus();
                boxToFocus.CaretIndex = boxToFocus.Text.Length;
            }, DispatcherPriority.Input);
        }
    }

    #endregion

    #region Apple-Notes Customizable Table

    private void RebuildEditableTable()
    {
        EditableTableGrid.Children.Clear();
        EditableTableGrid.RowDefinitions.Clear();
        EditableTableGrid.ColumnDefinitions.Clear();

        if (_structured.Table == null || _structured.Table.Rows.Count == 0)
        {
            TableSectionPanel.Visibility = Visibility.Collapsed;
            UpdateTrailingProseVisibility();
            return;
        }

        TableSectionPanel.Visibility = Visibility.Visible;
        UpdateTrailingProseVisibility();
        _structured.Table.NormalizeColumns();
        int rows = _structured.Table.Rows.Count;
        int cols = _structured.Table.ColumnCount;

        for (int c = 0; c < cols; c++)
            EditableTableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int r = 0; r < rows; r++)
            EditableTableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int rowIdx = r;
                int colIdx = c;

                var cellBorder = new Border
                {
                    BorderBrush = ThemeManager.GetBrush("BorderDefault", "#E2E8F0"),
                    BorderThickness = new Thickness(
                        left: c == 0 ? 0 : 1,
                        top: r == 0 ? 0 : 1,
                        right: 0,
                        bottom: 0),
                    Background = r == 0
                        ? ThemeManager.GetBrush("TableHeaderBg", "#F8FAFC")
                        : ThemeManager.GetBrush("TableCellBg", "#FFFFFF"),
                    Padding = new Thickness(7, 5, 7, 5)
                };

                var cellBox = new TextBox
                {
                    Text = _structured.Table.Rows[rowIdx][colIdx],
                    FontSize = 12.5,
                    FontWeight = r == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = r == 0
                        ? ThemeManager.GetBrush("TextSecondary", "#334155")
                        : ThemeManager.GetBrush("TextBody", "#1E293B"),
                    CaretBrush = ThemeManager.GetBrush("TextPrimary", "#0F172A"),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = false,
                    MinHeight = 20
                };

                cellBox.TextChanged += (_, _) =>
                {
                    if (_suppressEvents || _structured.Table == null) return;
                    _structured.Table.Rows[rowIdx][colIdx] = cellBox.Text;
                    ScheduleAutoSave();
                };

                cellBorder.Child = cellBox;
                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                EditableTableGrid.Children.Add(cellBorder);
            }
        }
    }

    #endregion

    #region Masonry Auto-Packing Gallery, Inline Zoom, Pin-to-Screen & Drag-to-Text

    private void UpdateGallerySectionVisibility(int imageCount)
    {
        if (imageCount <= 0)
        {
            ToggleImagesButton.Visibility = Visibility.Collapsed;
            GallerySplitter.Visibility = Visibility.Collapsed;
            ImageGallerySection.Visibility = Visibility.Collapsed;
            GallerySectionRow.MinHeight = 0;
            GallerySectionRow.Height = new GridLength(0);
            return;
        }

        ToggleImagesButton.Visibility = Visibility.Visible;
        ToggleImagesLabel.Text = _isImagesCollapsed ? $"图片({imageCount}) ▸" : $"图片({imageCount}) ▾";
        ToggleImagesButton.Foreground = _isImagesCollapsed
            ? ThemeManager.GetBrush("AccentText", "#0066D6")
            : ThemeManager.GetBrush("TextSecondary", "#636366");

        if (_isImagesCollapsed)
        {
            if (GallerySectionRow.Height.IsAbsolute && GallerySectionRow.Height.Value >= 80)
                _savedGalleryHeight = GallerySectionRow.Height.Value;
            GallerySplitter.Visibility = Visibility.Collapsed;
            ImageGallerySection.Visibility = Visibility.Collapsed;
            GallerySectionRow.MinHeight = 0;
            GallerySectionRow.Height = new GridLength(0);
        }
        else
        {
            GallerySplitter.Visibility = Visibility.Visible;
            ImageGallerySection.Visibility = Visibility.Visible;
            GallerySectionRow.MinHeight = 84;
            if (GallerySectionRow.Height.Value <= 10)
                GallerySectionRow.Height = new GridLength(Math.Clamp(_savedGalleryHeight, 120, Math.Max(160, ActualHeight * 0.55)));
        }
    }

    private static (BitmapSource? Bitmap, double AspectRatio) DecodeThumbnailNoLock(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
                return (null, 1.5);

            var bmp = ImageClipboard.LoadBitmap(fullPath, decodeWidth: 520);

            double aspect = bmp.PixelHeight > 0
                ? Math.Clamp((double)bmp.PixelWidth / bmp.PixelHeight, 0.35, 4.5)
                : 1.5;
            return (bmp, aspect);
        }
        catch
        {
            return (null, 1.5);
        }
    }

    private void BeginDecodeCardThumbnailAsync(MasonryCardEntry entry, int expectedVersion)
    {
        string path = entry.FullPath;
        _ = Task.Run(() => DecodeThumbnailNoLock(path)).ContinueWith(t =>
        {
            var (bmp, aspect) = t.Result;
            if (bmp == null)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (_galleryLoadVersion != expectedVersion || _isFolded || _isImagesCollapsed || !_masonryCards.Contains(entry))
                    return;

                entry.ImageView.Source = bmp;
                entry.AspectRatio = aspect;
                entry.IsDecoded = true;
                ScheduleMasonryRelayout();
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void ScheduleMasonryRelayout()
    {
        if (_masonryRelayoutQueued)
            return;
        _masonryRelayoutQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _masonryRelayoutQueued = false;
            ArrangeMasonryGallery();
        }, DispatcherPriority.Background);
    }

    private void UnloadGalleryBitmaps(bool triggerCleanup)
    {
        _galleryLoadVersion++;
        bool freedAny = false;
        foreach (var entry in _masonryCards)
        {
            if (entry.ImageView.Source != null)
            {
                entry.ImageView.Source = null;
                freedAny = true;
            }
            entry.IsDecoded = false;
        }
        if (triggerCleanup && freedAny)
            CaptureAnnotationRenderer.ScheduleDeferredLohCleanup();
    }

    private void RestoreGalleryBitmapsIfVisible()
    {
        if (_isFolded || _isImagesCollapsed || _masonryCards.Count == 0)
            return;

        int ver = ++_galleryLoadVersion;
        foreach (var entry in _masonryCards)
        {
            if (!entry.IsDecoded || entry.ImageView.Source == null)
                BeginDecodeCardThumbnailAsync(entry, ver);
        }
    }

    private int _copyStatusVersion;

    private async void CopyGalleryImage(string path)
    {
        int version = ++_copyStatusVersion;
        ImageCopyStatus.Text = "正在复制原图…";
        ImageCopyStatus.Visibility = Visibility.Visible;
        try
        {
            bool copied = await ImageClipboard.CopyAsync(() => ImageClipboard.LoadBitmap(path));
            if (version != _copyStatusVersion) return;
            ImageCopyStatus.Text = copied ? "已复制图片到剪贴板" : "";
        }
        catch (Exception ex)
        {
            if (version != _copyStatusVersion) return;
            ImageCopyStatus.Text = ex is FileNotFoundException or DirectoryNotFoundException
                ? "原图已移走或删除" : "复制失败，请重试";
        }

        await Task.Delay(2000);
        if (version == _copyStatusVersion)
            ImageCopyStatus.Visibility = Visibility.Collapsed;
    }

    private Button CreateGalleryAction(string icon, string tooltip, Action action)
    {
        var button = new Button
        {
            Width = 22,
            Height = 20,
            Style = (Style)FindResource("GhostIconButton"),
            ToolTip = tooltip,
            Content = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource(icon),
                Stretch = Stretch.Uniform,
                Width = 12,
                Height = 12,
                Stroke = Brushes.White,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            }
        };
        button.Resources["BgHover"] = GalleryThumbBgBrush;
        button.Resources["BgPressed"] = Brushes.Black;
        button.Click += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return button;
    }

    private MasonryCardEntry CreateMasonryCardEntry(GalleryImageItem imgItem, string fullPath)
    {
        var imgControl = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(imgControl, BitmapScalingMode.HighQuality);

        var card = new Grid();
        var imgBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Background = GalleryDarkBgBrush,
            Cursor = Cursors.Hand,
            ToolTip = $"{imgItem.Label} · 按住拖进正文嵌入标签 · 单击放大 · 双击系统原图",
            Child = imgControl
        };
        imgBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDefault");

        var labelBlock = new TextBlock
        {
            Text = imgItem.Label,
            Foreground = Brushes.White,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold
        };

        var entry = new MasonryCardEntry
        {
            Card = card,
            ImageBorder = imgBorder,
            ImageView = imgControl,
            LabelBlock = labelBlock,
            RelativePath = imgItem.RelativePath,
            FullPath = fullPath,
            Label = imgItem.Label,
            AspectRatio = 1.5
        };

        // Clean zero-conflict gesture handling: Drag > 6px => embed in prose; Single-Click => inline expand; Double-Click => Windows Photos
        imgBorder.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                _singleClickTimer.Stop();
                _pendingSingleClickPath = null;
                _galleryDragStart = null;
                _galleryDragCandidate = null;
                e.Handled = true;
                OpenWithSystemShell(entry.FullPath);
                return;
            }

            _galleryDragStart = e.GetPosition(this);
            _galleryDragCandidate = entry;
        };

        imgBorder.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _galleryDragStart == null || !ReferenceEquals(_galleryDragCandidate, entry))
                return;

            var cur = e.GetPosition(this);
            if (Math.Abs(cur.X - _galleryDragStart.Value.X) > 6 || Math.Abs(cur.Y - _galleryDragStart.Value.Y) > 6)
            {
                _singleClickTimer.Stop();
                _pendingSingleClickPath = null;
                _galleryDragStart = null;
                _galleryDragCandidate = null;
                var data = new DataObject(ImageChipDragFormat, $"{entry.Label}|{entry.RelativePath}");
                DragDrop.DoDragDrop(imgBorder, data, DragDropEffects.Copy);
            }
        };

        imgBorder.MouseLeftButtonUp += (_, _) =>
        {
            if (ReferenceEquals(_galleryDragCandidate, entry))
            {
                _galleryDragStart = null;
                _galleryDragCandidate = null;
                _pendingSingleClickPath = entry.RelativePath;
                _singleClickTimer.Stop();
                _singleClickTimer.Start();
            }
        };

        card.Children.Add(imgBorder);

        // Top-left label badge (图1 / 图2)
        var labelBadge = new Border
        {
            Background = GalleryChromeBgBrush,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(6, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = labelBlock
        };
        card.Children.Add(labelBadge);

        // Top-right action capsule (revealed cleanly ONLY on hover over this card)
        var topRightBar = new Border
        {
            Background = GalleryChromeBgBrush,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Opacity = 0,
            IsHitTestVisible = false
        };
        var topRightPanel = new StackPanel { Orientation = Orientation.Horizontal };

        void PinImage()
        {
            double pinW = entry.CurrentWidth > 40 ? entry.CurrentWidth : imgBorder.ActualWidth;
            double pinH = entry.CurrentHeight > 30 ? entry.CurrentHeight : imgBorder.ActualHeight;
            var spawn = new Point(Math.Max(20, Left - pinW - 14), Top + 40);
            _controller.PinImageToScreen(entry.FullPath, entry.Label, pinW, pinH, spawn);
        }

        void CopyImage() => CopyGalleryImage(entry.FullPath);
        void RemoveImage() => RemoveGalleryImage(entry.RelativePath);

        var menu = new ContextMenu();
        void AddMenuItem(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        AddMenuItem("复制图片", CopyImage);
        AddMenuItem("钉在屏幕上", PinImage);
        AddMenuItem("用系统查看器打开", () => OpenWithSystemShell(entry.FullPath));
        menu.Items.Add(new Separator());
        AddMenuItem("从便笺移除", RemoveImage);
        card.ContextMenu = menu;

        topRightPanel.Children.Add(CreateGalleryAction("IconCopy", "复制图片", CopyImage));
        topRightPanel.Children.Add(CreateGalleryAction("IconPin", "以当前预览尺寸钉在屏幕上", PinImage));
        topRightPanel.Children.Add(CreateGalleryAction("IconClose", "从便笺移除并清除正文标签（保留原图）", RemoveImage));
        topRightBar.Child = topRightPanel;
        card.Children.Add(topRightBar);

        card.MouseEnter += (_, _) =>
        {
            if (card.ActualWidth < 130) labelBadge.Opacity = 0;
            topRightBar.Opacity = 1;
            topRightBar.IsHitTestVisible = true;
        };
        card.MouseLeave += (_, _) =>
        {
            labelBadge.Opacity = 1;
            topRightBar.Opacity = 0;
            topRightBar.IsHitTestVisible = false;
        };

        // Bottom-right individual image resize handle (decoupled from drag-to-text!)
        var resizeThumb = new Thumb
        {
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            ToolTip = "拖动单独调整此图预览大小"
        };
        var thumbTemplate = new ControlTemplate(typeof(Thumb));
        var bgFactory = new FrameworkElementFactory(typeof(Border));
        bgFactory.SetValue(Border.BackgroundProperty, GalleryThumbBgBrush);
        bgFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(4, 0, 6, 0));
        var gripText = new FrameworkElementFactory(typeof(TextBlock));
        gripText.SetValue(TextBlock.TextProperty, "◢");
        gripText.SetValue(TextBlock.FontSizeProperty, 8.5);
        gripText.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        gripText.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        gripText.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        bgFactory.AppendChild(gripText);
        thumbTemplate.VisualTree = bgFactory;
        resizeThumb.Template = thumbTemplate;

        resizeThumb.DragDelta += (_, e) =>
        {
            _expandedImagePath = null;
            double baseW = entry.CurrentWidth > 40 ? entry.CurrentWidth : ImageZoomSlider.Value;
            double maxW = Math.Max(200, GetGalleryAvailableWidth());
            double nextW = Math.Clamp(baseW + e.HorizontalChange, 95, maxW);
            _perImageWidthOverride[entry.RelativePath] = nextW;
            ArrangeMasonryGallery();
        };
        card.Children.Add(resizeThumb);

        return entry;
    }

    private void RebuildImageGallery()
    {
        UnloadGalleryBitmaps(triggerCleanup: false);
        MasonryCanvas.Children.Clear();
        _masonryCards.Clear();

        if (_structured.Images.Count == 0)
        {
            _expandedImagePath = null;
            UpdateGallerySectionVisibility(0);
            return;
        }

        int ver = ++_galleryLoadVersion;
        for (int i = 0; i < _structured.Images.Count; i++)
        {
            var imgItem = _structured.Images[i];
            string fullPath = _controller.Store.ResolveAssetFullPath(imgItem.RelativePath, _doc.FilePath);
            if (!File.Exists(fullPath))
                continue;

            var entry = CreateMasonryCardEntry(imgItem, fullPath);
            _masonryCards.Add(entry);
            MasonryCanvas.Children.Add(entry.Card);

            if (!_isFolded && !_isImagesCollapsed && !_pendingStartFolded)
                BeginDecodeCardThumbnailAsync(entry, ver);
        }

        UpdateGallerySectionVisibility(_masonryCards.Count);
        Dispatcher.BeginInvoke(ArrangeMasonryGallery, DispatcherPriority.Loaded);
    }

    private void RemoveGalleryImage(string relativePath)
    {
        _suppressEvents = true;
        try
        {
            RichTextMarkdownConverter.RemoveInlineImageChips(ProseRichBox.Document, relativePath);
            RichTextMarkdownConverter.RemoveInlineImageChips(TrailingProseRichBox.Document, relativePath);
            _structured.Images.RemoveAll(x => string.Equals(x.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
            _perImageWidthOverride.Remove(relativePath);
            if (string.Equals(_expandedImagePath, relativePath, StringComparison.OrdinalIgnoreCase))
                _expandedImagePath = null;

            var labelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int idx = 0; idx < _structured.Images.Count; idx++)
            {
                string newLabel = $"图{idx + 1}";
                _structured.Images[idx].Label = newLabel;
                labelMap[_structured.Images[idx].RelativePath] = newLabel;
            }
            RichTextMarkdownConverter.RelabelInlineImageChips(ProseRichBox.Document, labelMap);
            RichTextMarkdownConverter.RelabelInlineImageChips(TrailingProseRichBox.Document, labelMap);

            // Incremental removal: drop ONLY the removed card and update labels in-place without re-decoding remaining images
            var removedEntry = _masonryCards.FirstOrDefault(c => string.Equals(c.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
            if (removedEntry != null)
            {
                removedEntry.ImageView.Source = null;
                MasonryCanvas.Children.Remove(removedEntry.Card);
                _masonryCards.Remove(removedEntry);
                CaptureAnnotationRenderer.ScheduleDeferredLohCleanup();
            }

            foreach (var remaining in _masonryCards)
            {
                if (labelMap.TryGetValue(remaining.RelativePath, out var updatedLabel))
                {
                    remaining.Label = updatedLabel;
                    remaining.LabelBlock.Text = updatedLabel;
                    remaining.ImageBorder.ToolTip = $"{updatedLabel} · 按住拖进正文嵌入标签 · 单击放大 · 双击系统原图";
                }
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        UpdateGallerySectionVisibility(_masonryCards.Count);
        ArrangeMasonryGallery();
        ScheduleAutoSave();
    }

    private double GetGalleryAvailableWidth()
    {
        double vp = GalleryScroll.ViewportWidth;
        if (vp > 60)
            return Math.Max(140, vp - 24);
        double winW = ActualWidth > 0 ? ActualWidth : Width;
        return Math.Max(160, winW - 58);
    }

    /// <summary>
    /// Masonry auto-packing layout: fills shortest column first with exact real aspect ratio
    /// (zero text cropping, flush edge-to-edge width, supports single-click full-width inline expand
    /// and individual corner-dragged multi-column span).
    /// </summary>
    private void ArrangeMasonryGallery()
    {
        if (_masonryCards.Count == 0 || ImageGallerySection.Visibility != Visibility.Visible)
            return;

        const double gap = 8.0;
        double availW = GetGalleryAvailableWidth();
        double sliderTarget = ImageZoomSlider?.Value ?? 185.0;

        int colCount = Math.Clamp((int)Math.Floor((availW + gap) / (sliderTarget + gap)), 1, 5);
        double colW = (availW - gap * (colCount - 1)) / colCount;
        var colHeights = new double[colCount];

        foreach (var entry in _masonryCards)
        {
            bool isExpanded = string.Equals(_expandedImagePath, entry.RelativePath, StringComparison.OrdinalIgnoreCase);

            double cardW;
            int span = 1;

            if (isExpanded)
            {
                cardW = availW;
                span = colCount;
            }
            else if (_perImageWidthOverride.TryGetValue(entry.RelativePath, out double customW))
            {
                cardW = Math.Clamp(customW, 95, availW);
                span = Math.Clamp((int)Math.Ceiling((cardW + gap) / (colW + gap)), 1, colCount);
            }
            else
            {
                cardW = colW;
                span = 1;
            }

            // Pick shortest column (or shortest contiguous span if multi-column)
            int bestCol = 0;
            double bestY = double.MaxValue;
            for (int c = 0; c <= colCount - span; c++)
            {
                double spanTop = 0;
                for (int k = 0; k < span; k++)
                    spanTop = Math.Max(spanTop, colHeights[c + k]);

                if (spanTop < bestY)
                {
                    bestY = spanTop;
                    bestCol = c;
                }
            }

            double cardH = Math.Max(52, Math.Round(cardW / entry.AspectRatio));
            // Cap ultra-tall images slightly unless explicitly expanded inline
            if (!isExpanded && cardH > cardW * 2.0)
                cardH = Math.Round(cardW * 2.0);

            double left = bestCol * (colW + gap);
            entry.Card.Width = cardW;
            entry.Card.Height = cardH;
            entry.ImageView.Width = cardW - 2;
            entry.ImageView.Height = cardH - 2;
            entry.CurrentWidth = cardW;
            entry.CurrentHeight = cardH;

            Canvas.SetLeft(entry.Card, left);
            Canvas.SetTop(entry.Card, bestY);

            double newBottom = bestY + cardH + gap;
            for (int k = 0; k < span; k++)
                colHeights[bestCol + k] = newBottom;
        }

        MasonryCanvas.Width = availW;
        MasonryCanvas.Height = Math.Max(40, colHeights.Max());
    }

    private void AddImageToGalleryOnly(string relativeAssetPath)
    {
        string label = $"图{_structured.Images.Count + 1}";
        var item = new GalleryImageItem { Label = label, RelativePath = relativeAssetPath };
        _structured.Images.Add(item);
        _isImagesCollapsed = false;

        // Incremental add: append ONLY the new card and decode it asynchronously without touching existing N-1 cards
        string fullPath = _controller.Store.ResolveAssetFullPath(relativeAssetPath, _doc.FilePath);
        if (File.Exists(fullPath))
        {
            var entry = CreateMasonryCardEntry(item, fullPath);
            _masonryCards.Add(entry);
            MasonryCanvas.Children.Add(entry.Card);
            UpdateGallerySectionVisibility(_masonryCards.Count);
            if (!_isFolded)
                RestoreGalleryBitmapsIfVisible();
            ScheduleMasonryRelayout();
        }
        ScheduleAutoSave();
    }

    #endregion

    private void OpenRelativeOrAbsoluteTarget(string target)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            OpenWithSystemShell(target);
            return;
        }

        string resolved = Path.IsPathRooted(target)
            ? target
            : _controller.Store.ResolveAssetFullPath(target, _doc.FilePath);
        OpenWithSystemShell(resolved);
    }

    private static void OpenWithSystemShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开目标：{target}\n{ex.Message}", "Lu-memo", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SyncUiIntoDocument()
    {
        string title = TitleEditBox.Visibility == Visibility.Visible ? TitleEditBox.Text : TitleDisplayBlock.Text;
        _doc.Title = string.IsNullOrWhiteSpace(title) ? "未命名便笺" : title.Trim();
        _structured.ProseMarkdown = RichTextMarkdownConverter.FlowDocumentToMarkdown(ProseRichBox.Document);
        _structured.TrailingProseMarkdown = RichTextMarkdownConverter.FlowDocumentToMarkdown(TrailingProseRichBox.Document);
        _doc.Body = StructuredBodyCodec.Serialize(_structured, _doc.LineEnding);
    }

    private void UpdateTrailingProseVisibility()
    {
        bool hasStructuredBlocks = _structured.Todos.Count > 0 || (_structured.Table != null && _structured.Table.Rows.Count > 0);
        string trailingText = RichTextMarkdownConverter.FlowDocumentToMarkdown(TrailingProseRichBox.Document);
        bool hasTrailingText = !string.IsNullOrWhiteSpace(trailingText);

        TrailingProsePanel.Visibility = (hasStructuredBlocks || hasTrailingText) ? Visibility.Visible : Visibility.Collapsed;

        // Snap todos / table flush to the top when leading prose is empty (zero un-deletable blank gap!)
        string leadingText = RichTextMarkdownConverter.FlowDocumentToMarkdown(ProseRichBox.Document);
        bool hasLeadingText = !string.IsNullOrWhiteSpace(leadingText);
        bool collapseLeading = hasStructuredBlocks && !hasLeadingText && !ProseRichBox.IsKeyboardFocusWithin;

        ProseRichBox.Visibility = collapseLeading ? Visibility.Collapsed : Visibility.Visible;
        LeadingProseInsertHotspot.Visibility = collapseLeading ? Visibility.Visible : Visibility.Collapsed;
        if (!collapseLeading)
            LeadingProseInsertHint.Opacity = 0;
        TodoSectionPanel.Margin = collapseLeading ? new Thickness(0, 0, 0, 4) : new Thickness(0, 8, 0, 4);
        TableSectionPanel.Margin = (collapseLeading && _structured.Todos.Count == 0)
            ? new Thickness(0, 0, 0, 4)
            : new Thickness(0, 10, 0, 4);
    }

    private void LeadingProseInsertHotspot_MouseEnter(object sender, MouseEventArgs e)
    {
        LeadingProseInsertHint.Opacity = 1;
    }

    private void LeadingProseInsertHotspot_MouseLeave(object sender, MouseEventArgs e)
    {
        LeadingProseInsertHint.Opacity = 0;
    }

    private void LeadingProseInsertHotspot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        RevealAndFocusLeadingProseBox();
    }

    private void RevealAndFocusLeadingProseBox()
    {
        LeadingProseInsertHotspot.Visibility = Visibility.Collapsed;
        LeadingProseInsertHint.Opacity = 0;
        ProseRichBox.Visibility = Visibility.Visible;
        TodoSectionPanel.Margin = new Thickness(0, 8, 0, 4);
        TableSectionPanel.Margin = new Thickness(0, 10, 0, 4);
        _activeRichBox = ProseRichBox;
        Dispatcher.BeginInvoke(() =>
        {
            ProseRichBox.Focus();
            ProseRichBox.CaretPosition = ProseRichBox.Document.ContentEnd;
        }, DispatcherPriority.Input);
    }

    private void ProseRichBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_suppressEvents)
            UpdateTrailingProseVisibility();
    }

    private void FocusTrailingProseBox()
    {
        TrailingProsePanel.Visibility = Visibility.Visible;
        _activeRichBox = TrailingProseRichBox;
        Dispatcher.BeginInvoke(() =>
        {
            TrailingProseRichBox.Focus();
            TrailingProseRichBox.CaretPosition = TrailingProseRichBox.Document.ContentEnd;
        }, DispatcherPriority.Input);
    }

    private void RichBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBox rtb)
            _activeRichBox = rtb;
    }

    private void VisualScroll_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking empty space below todos/table smoothly focuses the trailing text area!
        if (TrailingProsePanel.Visibility == Visibility.Visible && e.OriginalSource is ScrollViewer or StackPanel or Grid)
        {
            FocusTrailingProseBox();
        }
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

        string previousFilePath = _doc.FilePath;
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
            bool relocated = !string.Equals(previousFilePath, _doc.FilePath, StringComparison.OrdinalIgnoreCase);
            if (relocated && _masonryCards.Count > 0)
                RebuildImageGallery();

            SaveStatusText.Text = outcome.Kind == SaveOutcomeKind.MergedAndSaved
                ? $"已合并保存 · {DateTime.Now:HH:mm:ss}"
                : $"已自动保存 · {DateTime.Now:HH:mm:ss}";
            if (_isRawMode)
                RawSourceBox.Text = FrontMatterCodec.Serialize(_doc);
        }
    }

    #region Title Bar Drag & Inline Rename

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is TextBox)
            return;

        if (e.ClickCount == 2)
        {
            SetFolded(!_isFolded);
            return;
        }

        DragMove();
    }

    private void TitleDisplayBlock_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            BeginTitleRename();
            return;
        }
        // Single-click drag on the title itself ALSO moves the window seamlessly!
        e.Handled = true;
        DragMove();
    }

    private void TitleGroupPanel_MouseEnter(object sender, MouseEventArgs e)
    {
        if (TitleEditBox.Visibility != Visibility.Visible)
        {
            RenameTitleButton.Opacity = 1;
            RenameTitleButton.IsHitTestVisible = true;
        }
    }

    private void TitleGroupPanel_MouseLeave(object sender, MouseEventArgs e)
    {
        RenameTitleButton.Opacity = 0;
        RenameTitleButton.IsHitTestVisible = false;
    }

    private void RenameTitleButton_Click(object sender, RoutedEventArgs e) => BeginTitleRename();

    private void BeginTitleRename()
    {
        TitleEditBox.Text = TitleDisplayBlock.Text;
        TitleDisplayBlock.Visibility = Visibility.Collapsed;
        RenameTitleButton.Visibility = Visibility.Collapsed;
        TitleEditBox.Visibility = Visibility.Visible;
        TitleEditBox.Focus();
        TitleEditBox.SelectAll();
    }

    private void EndTitleRename(bool commit)
    {
        if (TitleEditBox.Visibility != Visibility.Visible)
            return;

        if (commit && !string.IsNullOrWhiteSpace(TitleEditBox.Text))
        {
            string updated = TitleEditBox.Text.Trim();
            if (updated != TitleDisplayBlock.Text)
            {
                TitleDisplayBlock.Text = updated;
                CapsuleTitleText.Text = updated;
                _doc.Title = updated;
                ScheduleAutoSave();
            }
        }

        TitleEditBox.Visibility = Visibility.Collapsed;
        TitleDisplayBlock.Visibility = Visibility.Visible;
        RenameTitleButton.Visibility = Visibility.Visible;
        RenameTitleButton.Opacity = 0;
        RenameTitleButton.IsHitTestVisible = false;
    }

    private void TitleEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            EndTitleRename(commit: true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndTitleRename(commit: false);
        }
    }

    private void TitleEditBox_LostFocus(object sender, RoutedEventArgs e) => EndTitleRename(commit: true);

    #endregion

    #region Formatting Toolbar Handlers

    private void FontSizeDown_Click(object sender, RoutedEventArgs e)
    {
        _currentFontSize = Math.Max(10, _currentFontSize - 1.5);
        ApplyFontSize(_currentFontSize);
    }

    private void FontSizeUp_Click(object sender, RoutedEventArgs e)
    {
        _currentFontSize = Math.Min(26, _currentFontSize + 1.5);
        ApplyFontSize(_currentFontSize);
    }

    private void ApplyFontSize(double size)
    {
        var box = ActiveRichBox;
        FontSizeLabel.Text = Math.Round(size).ToString("0");
        box.Selection.ApplyPropertyValue(TextElement.FontSizeProperty, size);
        box.Focus();
        ScheduleAutoSave();
    }

    private void ColorPickerButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (name, hex) in PaletteColors)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Ellipse
            {
                Width = 11,
                Height = 11,
                Fill = RichTextMarkdownConverter.BrushFromHex(hex),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });

            var mi = new MenuItem { Header = sp };
            string capturedHex = hex;
            bool isDefault = hex.Equals("#2C2C2E", StringComparison.OrdinalIgnoreCase);
            mi.Click += (_, _) =>
            {
                var box = ActiveRichBox;
                _currentColorHex = capturedHex;
                var chosenBrush = isDefault
                    ? ThemeManager.GetBrush("TextBody", "#2C2C2E")
                    : RichTextMarkdownConverter.BrushFromHex(capturedHex);
                ActiveColorBar.Background = chosenBrush;
                box.Selection.ApplyPropertyValue(TextElement.ForegroundProperty, chosenBrush);
                box.Focus();
                ScheduleAutoSave();
            };
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = ColorPickerButton;
        menu.IsOpen = true;
    }

    private void BoldButton_Click(object sender, RoutedEventArgs e)
    {
        var box = ActiveRichBox;
        EditingCommands.ToggleBold.Execute(null, box);
        box.Focus();
        ScheduleAutoSave();
    }

    private void ItalicButton_Click(object sender, RoutedEventArgs e)
    {
        var box = ActiveRichBox;
        EditingCommands.ToggleItalic.Execute(null, box);
        box.Focus();
        ScheduleAutoSave();
    }

    private void StrikeButton_Click(object sender, RoutedEventArgs e)
    {
        var box = ActiveRichBox;
        var current = box.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        bool hasStrike = current is TextDecorationCollection col && col.Contains(TextDecorations.Strikethrough[0]);
        box.Selection.ApplyPropertyValue(
            Inline.TextDecorationsProperty,
            hasStrike ? null : TextDecorations.Strikethrough);
        box.Focus();
        ScheduleAutoSave();
    }

    private void ProseRichBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBox rtb)
            _activeRichBox = rtb;
        var sz = ActiveRichBox.Selection.GetPropertyValue(TextElement.FontSizeProperty);
        if (sz is double d)
        {
            _currentFontSize = d;
            FontSizeLabel.Text = Math.Round(d).ToString("0");
        }
    }

    private void AddTodoButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasLeadingFocused = ProseRichBox.IsKeyboardFocusWithin;
        bool leadingEmpty = string.IsNullOrWhiteSpace(RichTextMarkdownConverter.FlowDocumentToMarkdown(ProseRichBox.Document));
        if (wasLeadingFocused && leadingEmpty)
            Keyboard.ClearFocus();

        _structured.Todos.Add(new EditableTodoItem());
        RebuildTodoChecklist(focusIndex: _structured.Todos.Count - 1);
        ScheduleAutoSave();
    }

    private void InsertTableButton_Click(object sender, RoutedEventArgs e)
    {
        bool wasLeadingFocused = ProseRichBox.IsKeyboardFocusWithin;
        bool leadingEmpty = string.IsNullOrWhiteSpace(RichTextMarkdownConverter.FlowDocumentToMarkdown(ProseRichBox.Document));
        if (wasLeadingFocused && leadingEmpty)
            Keyboard.ClearFocus();

        if (_structured.Table == null)
        {
            _structured.Table = EditableTable.CreateDefault();
        }
        else
        {
            int cols = Math.Max(1, _structured.Table.ColumnCount);
            _structured.Table.Rows.Add(Enumerable.Repeat("", cols).ToList());
        }
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    private void TableAddRow_Click(object sender, RoutedEventArgs e)
    {
        if (_structured.Table == null) return;
        int cols = Math.Max(1, _structured.Table.ColumnCount);
        _structured.Table.Rows.Add(Enumerable.Repeat("", cols).ToList());
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    private void TableAddCol_Click(object sender, RoutedEventArgs e)
    {
        if (_structured.Table == null) return;
        foreach (var row in _structured.Table.Rows)
            row.Add("");
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    private void TableRemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if (_structured.Table == null || _structured.Table.Rows.Count <= 1) return;
        _structured.Table.Rows.RemoveAt(_structured.Table.Rows.Count - 1);
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    private void TableRemoveCol_Click(object sender, RoutedEventArgs e)
    {
        if (_structured.Table == null || _structured.Table.ColumnCount <= 1) return;
        foreach (var row in _structured.Table.Rows)
        {
            if (row.Count > 1)
                row.RemoveAt(row.Count - 1);
        }
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    private void TableDelete_Click(object sender, RoutedEventArgs e)
    {
        _structured.Table = null;
        RebuildEditableTable();
        ScheduleAutoSave();
    }

    #endregion

    private void ProseRichBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleAutoSave();

    private void ProseRichBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (Clipboard.ContainsImage())
            {
                e.Handled = true;
                var imgSource = Clipboard.GetImage();
                if (imgSource != null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(imgSource));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);

                    string relPath = _controller.Store.SaveImageBytes(ms.ToArray(), _doc.Project);
                    AddImageToGalleryOnly(relPath);
                    CommitSave();
                }
            }
        }
    }

    private void ProseRichBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (sender is RichTextBox rtb && e.Data.GetDataPresent(ImageChipDragFormat))
        {
            _activeRichBox = rtb;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            var pt = e.GetPosition(rtb);
            var tp = rtb.GetPositionFromPoint(pt, snapToText: true);
            if (tp != null)
            {
                rtb.CaretPosition = tp;
                rtb.Focus();
            }
        }
    }

    private void ProseRichBox_PreviewDrop(object sender, DragEventArgs e)
    {
        if (sender is not RichTextBox rtb || !e.Data.GetDataPresent(ImageChipDragFormat) || e.Data.GetData(ImageChipDragFormat) is not string payload)
            return;

        _activeRichBox = rtb;
        e.Handled = true;
        int sep = payload.IndexOf('|');
        if (sep <= 0) return;

        string label = payload[..sep];
        string relPath = payload[(sep + 1)..];
        var pt = e.GetPosition(rtb);
        var dropPos = rtb.GetPositionFromPoint(pt, snapToText: true) ?? rtb.CaretPosition;
        RichTextMarkdownConverter.InsertChipAt(dropPos, label, relPath, isImageLink: true, OpenRelativeOrAbsoluteTarget);
        ScheduleAutoSave();
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths)
            return;

        foreach (var path in droppedPaths)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif" && File.Exists(path))
            {
                string relPath = _controller.Store.SaveImageBytes(File.ReadAllBytes(path), _doc.Project);
                AddImageToGalleryOnly(relPath);
            }
            else
            {
                var box = ActiveRichBox;
                string name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name)) name = path;
                var chip = RichTextMarkdownConverter.CreateCompactLinkChip(name, path, isImageLink: false, OpenRelativeOrAbsoluteTarget);
                var para = box.CaretPosition.Paragraph ?? new Paragraph { Margin = new Thickness(0, 0, 0, 5), LineHeight = 22 };
                if (para.Parent == null) box.Document.Blocks.Add(para);
                para.Inlines.Add(chip);
                para.Inlines.Add(new Run(" "));
                ScheduleAutoSave();
            }
        }

        CommitSave();
    }

    private void StatusPillButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        foreach (var status in NoteStatusCodec.All)
        {
            var (_, _, _, dotHex) = status.ToBadgePalette(ThemeManager.IsDarkActive);
            var mi = BuildStatusMenuItem(status.ToDisplayName(), dotHex, isSelected: string.Equals(_doc.StatusKey, status.ToWireValue(), StringComparison.OrdinalIgnoreCase));
            string wireKey = status.ToWireValue();
            mi.Click += (_, _) =>
            {
                _doc.StatusKey = wireKey;
                UpdateStatusVisual();
                ScheduleAutoSave();
            };
            menu.Items.Add(mi);
        }

        if (_controller.Config.CustomStatuses.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var custom in _controller.Config.CustomStatuses)
            {
                var mi = BuildStatusMenuItem(custom.Name, custom.Color, isSelected: string.Equals(_doc.StatusKey, custom.Id, StringComparison.OrdinalIgnoreCase));
                string customKey = custom.Id;
                mi.Click += (_, _) =>
                {
                    _doc.StatusKey = customKey;
                    UpdateStatusVisual();
                    ScheduleAutoSave();
                };
                menu.Items.Add(mi);
            }
        }

        menu.Items.Add(new Separator());
        var addCustomItem = new MenuItem { Header = "+ 自定义状态与颜色..." };
        addCustomItem.Click += (_, _) =>
        {
            var dlg = new CustomStatusDialog(_controller) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.CreatedStatus != null)
            {
                _doc.StatusKey = dlg.CreatedStatus.Id;
                UpdateStatusVisual();
                ScheduleAutoSave();
            }
        };
        menu.Items.Add(addCustomItem);

        menu.PlacementTarget = StatusPillButton;
        menu.IsOpen = true;
    }

    private static MenuItem BuildStatusMenuItem(string label, string dotHex, bool isSelected)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = RichTextMarkdownConverter.BrushFromHex(dotHex),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontWeight = isSelected ? FontWeights.Bold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        });
        return new MenuItem { Header = sp };
    }

    private void ProjectPillButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var draftItem = new MenuItem
        {
            Header = "草稿区（不绑定项目）",
            FontWeight = _doc.IsDraft ? FontWeights.Bold : FontWeights.Normal
        };
        draftItem.Click += (_, _) =>
        {
            if (_doc.Project == null) return;
            _doc.Project = null;
            UpdateProjectVisual();
            if (_doc.IsConflictFrozen)
                ScheduleAutoSave();
            else
            {
                _isDirty = true;
                CommitSave();
            }
        };
        menu.Items.Add(draftItem);
        menu.Items.Add(new Separator());

        foreach (var p in _controller.Config.Projects.Where(p => !p.Archived).OrderBy(p => p.Order))
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new ProjectBadge
            {
                Icon = p.Icon, Accent = RichTextMarkdownConverter.BrushFromHex(p.Color),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            });
            header.Children.Add(new TextBlock { Text = p.Name });
            var mi = new MenuItem
            {
                Header = header,
                FontWeight = string.Equals(_doc.Project, p.Id, StringComparison.OrdinalIgnoreCase) ? FontWeights.Bold : FontWeights.Normal
            };
            string pid = p.Id;
            mi.Click += (_, _) =>
            {
                if (string.Equals(_doc.Project, pid, StringComparison.OrdinalIgnoreCase)) return;
                _doc.Project = pid;
                UpdateProjectVisual();
                if (_doc.IsConflictFrozen)
                    ScheduleAutoSave();
                else
                {
                    _isDirty = true;
                    CommitSave();
                }
            };
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var manageProj = new MenuItem { Header = "⚙ 管理项目..." };
        manageProj.Click += (_, _) => _controller.OpenWorkspaceManager(0);
        menu.Items.Add(manageProj);

        menu.PlacementTarget = ProjectPillButton;
        menu.IsOpen = true;
    }

    private void GroupSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        var siblings = _controller.GetNotesForGroup(_doc.Project);
        var menu = new ContextMenu();
        foreach (var note in siblings)
        {
            var stInfo = NoteStatusCodec.Resolve(note.StatusKey, _controller.Config.CustomStatuses);
            var mi = new MenuItem
            {
                Header = $"{note.Title}  [{stInfo.DisplayName}]",
                FontWeight = note.Id == _doc.Id ? FontWeights.Bold : FontWeights.Normal
            };
            string targetId = note.Id;
            mi.Click += (_, _) => _controller.OpenNote(targetId, sourceLayout: CaptureLayoutState());
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var createItem = new MenuItem { Header = "+ 在当前分组新建便笺" };
        createItem.Click += (_, _) => _controller.CreateAndOpenNote(_doc.Project, withCheckpointSkeleton: false);
        menu.Items.Add(createItem);

        menu.PlacementTarget = GroupSwitchButton;
        menu.IsOpen = true;
    }

    private void CollapseDoneButton_Click(object sender, RoutedEventArgs e)
    {
        _collapseCompletedTodos = !_collapseCompletedTodos;
        RebuildTodoChecklist();
    }

    private void ToggleImagesButton_Click(object sender, RoutedEventArgs e)
    {
        _isImagesCollapsed = !_isImagesCollapsed;
        UpdateGallerySectionVisibility(_masonryCards.Count);
        if (_isImagesCollapsed)
        {
            UnloadGalleryBitmaps(triggerCleanup: _masonryCards.Count > 0);
        }
        else
        {
            RestoreGalleryBitmapsIfVisible();
            Dispatcher.BeginInvoke(ArrangeMasonryGallery, DispatcherPriority.Loaded);
        }
        PersistLayoutState(immediate: true);
    }

    private void ImageZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _perImageWidthOverride.Clear();
        ArrangeMasonryGallery();
        PersistLayoutState();
    }

    private void GallerySplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (GallerySectionRow.Height.IsAbsolute && GallerySectionRow.Height.Value >= 80)
            _savedGalleryHeight = GallerySectionRow.Height.Value;
        PersistLayoutState();
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        PersistLayoutState();
    }

    private void GalleryScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ArrangeMasonryGallery();
    }

    private void GalleryScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            double step = e.Delta > 0 ? 22 : -22;
            ImageZoomSlider.Value = Math.Clamp(ImageZoomSlider.Value + step, ImageZoomSlider.Minimum, ImageZoomSlider.Maximum);
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isFolded && !_applyingLayout && ExpandedCardRoot.Visibility == Visibility.Visible)
        {
            if (ActualWidth >= 320) _expandedWidth = ActualWidth;
            if (ActualHeight >= 140) _expandedHeight = ActualHeight;
        }
        // Masonry relayout is driven uniquely by GalleryScroll_SizeChanged (avoids duplicate same-frame relayout)
        PersistLayoutState();
    }

    private void BottomLeftResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isFolded) return;

        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double curH = double.IsNaN(Height) ? ActualHeight : Height;

        double targetWidth = curW - e.HorizontalChange;
        if (targetWidth >= MinWidth)
        {
            Left += e.HorizontalChange;
            Width = targetWidth;
        }
        else
        {
            double delta = curW - MinWidth;
            Left += delta;
            Width = MinWidth;
        }

        Height = Math.Max(180, curH + e.VerticalChange);
    }

    private void BottomRightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isFolded) return;

        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double curH = double.IsNaN(Height) ? ActualHeight : Height;

        Width = Math.Max(MinWidth, curW + e.HorizontalChange);
        Height = Math.Max(180, curH + e.VerticalChange);
    }

    private void CapsuleSurface_MouseEnter(object sender, MouseEventArgs e)
    {
        CapsuleCloseButton.Visibility = Visibility.Visible;
    }

    private void CapsuleSurface_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_capsulePointerDown)
            CapsuleCloseButton.Visibility = Visibility.Collapsed;
    }

    private void CapsuleSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _capsulePointerDown = true;
        _capsuleDragged = false;
        _capsuleDownPos = e.GetPosition(this);
        CapsuleSurface.CaptureMouse();
    }

    private void CapsuleSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_capsulePointerDown || e.LeftButton != MouseButtonState.Pressed)
            return;

        var cur = e.GetPosition(this);
        if (Math.Abs(cur.X - _capsuleDownPos.X) > 5 || Math.Abs(cur.Y - _capsuleDownPos.Y) > 5)
        {
            _capsuleDragged = true;
            _capsulePointerDown = false;
            CapsuleSurface.ReleaseMouseCapture();
            DragMove();
        }
    }

    private void CapsuleSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (CapsuleSurface.IsMouseCaptured)
            CapsuleSurface.ReleaseMouseCapture();

        bool shouldExpand = _capsulePointerDown && !_capsuleDragged;
        _capsulePointerDown = false;
        _capsuleDragged = false;

        if (shouldExpand)
            SetFolded(false);
    }

    private void CapsuleCloseButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _capsulePointerDown = false;
    }

    private void CapsuleSurface_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (CapsuleSurface.ContextMenu == null)
            return;

        var menu = CapsuleSurface.ContextMenu;
        menu.Items.Clear();

        var expandMi = new MenuItem { Header = "展开便笺" };
        expandMi.Click += (_, _) => SetFolded(false);
        menu.Items.Add(expandMi);

        var remindMi = new MenuItem { Header = "设置 / 修改提醒..." };
        remindMi.Click += (_, _) => ReminderButton_Click(sender, e);
        menu.Items.Add(remindMi);

        menu.Items.Add(new Separator());

        foreach (var status in NoteStatusCodec.All)
        {
            var (_, _, _, dotHex) = status.ToBadgePalette(ThemeManager.IsDarkActive);
            var mi = BuildStatusMenuItem(status.ToDisplayName(), dotHex, isSelected: string.Equals(_doc.StatusKey, status.ToWireValue(), StringComparison.OrdinalIgnoreCase));
            string wireKey = status.ToWireValue();
            mi.Click += (_, _) =>
            {
                _doc.StatusKey = wireKey;
                UpdateStatusVisual();
                ScheduleAutoSave();
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new Separator());
        var closeMi = new MenuItem { Header = "收回收纳条" };
        closeMi.Click += (_, _) => FlushAndClose();
        menu.Items.Add(closeMi);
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
            VisualContentGrid.Visibility = Visibility.Collapsed;
            RawToggleLabel.Text = "返回编辑";
        }
        else
        {
            RawSourceBox.Visibility = Visibility.Collapsed;
            VisualContentGrid.Visibility = Visibility.Visible;
            RawToggleLabel.Text = "源码";
        }
    }

    private void OpenExternalButton_Click(object sender, RoutedEventArgs e)
    {
        CommitSave();
        OpenWithSystemShell(_doc.FilePath);
    }

    private void ReminderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ReminderPickerDialog(_doc.RemindAt, _doc.RemindRepeat, _doc.RemindNote) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            CommitSave();
            _controller.SetNoteReminder(_doc, dlg.ResultRemindAt, dlg.ResultRepeatWire, dlg.ResultRemindNote);
        }
    }

    private void MoreActionsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var remindMi = new MenuItem { Header = "⏰ 设置 / 修改提醒..." };
        remindMi.Click += (_, _) => ReminderButton_Click(sender, e);
        menu.Items.Add(remindMi);

        if (_doc.RemindAt.HasValue && _doc.RemindAt.Value <= DateTimeOffset.Now)
        {
            var ackMi = new MenuItem { Header = "✓ 完成 / 推进当前到期提醒" };
            ackMi.Click += (_, _) => _controller.AcknowledgeNoteReminder(_doc.Id);
            menu.Items.Add(ackMi);
        }

        menu.Items.Add(new Separator());

        var saveSnapMi = new MenuItem { Header = "📸 保存当前断点快照" };
        saveSnapMi.Click += (_, _) =>
        {
            CommitSave();
            var snap = _controller.SaveNoteSnapshot(_doc);
            SaveStatusText.Text = $"已保存快照 · {snap.CreatedAt:HH:mm:ss}";
        };
        menu.Items.Add(saveSnapMi);

        var historySnapMi = new MenuItem { Header = "🕒 历史快照回溯与对比..." };
        historySnapMi.Click += (_, _) =>
        {
            CommitSave();
            var dlg = new SnapshotHistoryWindow(_controller, _doc) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.RestoredDocument != null)
            {
                ReloadFromDocument(dlg.RestoredDocument);
                SaveStatusText.Text = "已回滚快照（原版已备至 recovery/）";
            }
        };
        menu.Items.Add(historySnapMi);

        menu.Items.Add(new Separator());

        var archiveMi = new MenuItem { Header = "归档此便笺 (移入 archive/)" };
        archiveMi.Click += (_, _) =>
        {
            CommitSave();
            _controller.ArchiveNote(_doc);
        };
        menu.Items.Add(archiveMi);

        var exportMi = new MenuItem { Header = "导出单篇便携包 (.zip)..." };
        exportMi.Click += (_, _) =>
        {
            CommitSave();
            _controller.ExportSingleNoteInteractive(_doc, this);
        };
        menu.Items.Add(exportMi);

        var deleteMi = new MenuItem { Header = "移入回收站 (recovery/)" };
        deleteMi.Click += (_, _) =>
        {
            if (MessageBox.Show($"确定将「{_doc.Title}」移入回收站吗？（保留 {_controller.Config.Recovery.RetentionDays} 天，可随时恢复）", "移入回收站", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _controller.DeleteNoteToRecovery(_doc);
        };
        menu.Items.Add(deleteMi);

        menu.Items.Add(new Separator());
        var mgrMi = new MenuItem { Header = "🗂 打开工作区管理 / 归档 / 回收站..." };
        mgrMi.Click += (_, _) => _controller.OpenWorkspaceManager(1);
        menu.Items.Add(mgrMi);

        menu.PlacementTarget = MoreActionsButton;
        menu.IsOpen = true;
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
        SyncUiIntoDocument();
        string localSnapshot = FrontMatterCodec.Serialize(_doc);
        string ext = _doc.ConflictExternalContent ?? "(无外部内容)";

        var dlg = new ConflictDiffWindow(_doc.Title, localSnapshot, ext) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            if (dlg.Resolution == ConflictResolutionChoice.KeepLocal)
                ConflictKeepLocal_Click(sender, e);
            else if (dlg.Resolution == ConflictResolutionChoice.UseExternal)
                ConflictUseExternal_Click(sender, e);
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        EndTitleRename(commit: true);
        if (_isDirty && !_doc.IsConflictFrozen)
        {
            _autoSaveTimer.Stop();
            CommitSave();
        }
    }
}
