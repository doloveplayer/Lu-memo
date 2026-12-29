using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LuMemo.App.Services;
using LuMemo.App.Win32;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;

namespace LuMemo.App.Views;

public partial class EdgeDockWindow : Window
{
    private readonly WorkspaceController _controller;
    private readonly DispatcherTimer _hoverTimer;
    private bool _isCollapsed;

    public EdgeDockWindow(WorkspaceController controller)
    {
        _controller = controller;
        InitializeComponent();

        _hoverTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_controller.Config.Dock.HoverDelayMs, 120, 1500))
        };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            if (_isCollapsed && _controller.Config.Dock.HoverPreview)
                SetCollapsed(false);
        };

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: true);
        ExpandedDock.ContextMenu = BuildDockContextMenu();
        Loaded += (_, _) =>
        {
            RefreshTabs();
            SnapToConfiguredEdge();
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => RefreshTabs();

    public void UpdateHoverConfig()
    {
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_controller.Config.Dock.HoverDelayMs, 120, 1500));
    }

    public void ShowWithoutStealingFocus()
    {
        Show();
        if (_isCollapsed)
            SetCollapsed(false);
    }

    public void RefreshTabs()
    {
        TabsPanel.Children.Clear();

        // 1. Overview tab
        TabsPanel.Children.Add(BuildDockButton(
            label: "总览",
            isActive: false,
            hasUnread: false,
            overdueCount: 0,
            onClick: () => _controller.ToggleOverview()));

        // 2. Drafts tab
        var drafts = _controller.GetNotesForGroup(null);
        bool draftsUnread = drafts.Any(n => n.HasExternalUpdate);
        int draftsOverdue = drafts.Count(n => n.RemindAt.HasValue && n.RemindAt.Value <= DateTimeOffset.Now);
        var lastNote = _controller.Config.LastActiveNoteId != null
            ? _controller.FindNote(_controller.Config.LastActiveNoteId)
            : null;
        bool draftsActive = lastNote != null && lastNote.IsDraft;

        TabsPanel.Children.Add(BuildDockButton(
            label: "草稿",
            isActive: draftsActive,
            hasUnread: draftsUnread,
            overdueCount: draftsOverdue,
            onClick: () => _controller.OpenGroup(null),
            tooltip: $"草稿区 ({drafts.Count})"));

        // 3. Configured project tabs (omit divider when only Drafts is enabled)
        var activeProjects = _controller.Config.Projects
            .Where(p => !p.Archived)
            .OrderBy(p => p.Order)
            .ToList();

        if (activeProjects.Count > 0)
        {
            TabsPanel.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(8, 5, 8, 5),
                Background = ThemeManager.GetBrush("BorderDefault", "#E2E8F0")
            });
        }

        foreach (var proj in activeProjects)
        {
            var projNotes = _controller.GetNotesForGroup(proj.Id);
            bool unread = projNotes.Any(n => n.HasExternalUpdate);
            int overdue = projNotes.Count(n => n.RemindAt.HasValue && n.RemindAt.Value <= DateTimeOffset.Now);
            bool isActive = lastNote != null && string.Equals(lastNote.Project, proj.Id, StringComparison.OrdinalIgnoreCase);

            string shortName = proj.Name.Length > 4 ? proj.Name[..4] : proj.Name;
            TabsPanel.Children.Add(BuildDockButton(
                label: shortName,
                isActive: isActive,
                hasUnread: unread,
                overdueCount: overdue,
                onClick: () => _controller.OpenGroup(proj.Id),
                tooltip: $"{proj.Name} ({projNotes.Count})"));
        }
    }

    private WpfButton BuildDockButton(
        string label,
        bool isActive,
        bool hasUnread,
        int overdueCount,
        Action onClick,
        string? tooltip = null)
    {
        var grid = new Grid { Width = 52, Height = 32 };

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = isActive
                ? ThemeManager.GetBrush("AccentText", "#1D4ED8")
                : ThemeManager.GetBrush("TextSecondary", "#334155"),
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        grid.Children.Add(text);

        if (overdueCount > 0)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#F59E0B")),
                CornerRadius = new CornerRadius(7),
                MinWidth = 14,
                Height = 14,
                Padding = new Thickness(3, 0, 3, 0),
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = WpfVerticalAlignment.Top,
                Margin = new Thickness(0, 1, 1, 0),
                Child = new TextBlock
                {
                    Text = overdueCount.ToString(),
                    Foreground = WpfBrushes.White,
                    FontSize = 9.5,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = WpfHorizontalAlignment.Center,
                    VerticalAlignment = WpfVerticalAlignment.Center
                }
            };
            grid.Children.Add(badge);
        }
        else if (hasUnread)
        {
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#2563EB")),
                Stroke = WpfBrushes.White,
                StrokeThickness = 1.5,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = WpfVerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0)
            };
            grid.Children.Add(dot);
        }

        var btn = new WpfButton
        {
            Content = grid,
            Height = 34,
            Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(0),
            Background = isActive ? ThemeManager.GetBrush("AccentBg", "#EFF6FF") : WpfBrushes.Transparent,
            BorderBrush = isActive ? ThemeManager.GetBrush("AccentBorder", "#BFDBFE") : WpfBrushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip ?? label
        };

        var template = new ControlTemplate(typeof(WpfButton));
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        borderFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        borderFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, WpfHorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, WpfVerticalAlignment.Center);
        borderFactory.AppendChild(cpFactory);
        template.VisualTree = borderFactory;
        btn.Template = template;

        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetCollapsed(bool collapsed)
    {
        _isCollapsed = collapsed;
        ExpandedDock.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapsedHandle.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
        SnapToConfiguredEdge();
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e) => SetCollapsed(true);

    private void CollapsedHandle_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e) => SetCollapsed(false);

    private void CollapsedHandle_MouseEnter(object sender, WpfMouseEventArgs e)
    {
        if (_isCollapsed && _controller.Config.Dock.HoverPreview)
            _hoverTimer.Start();
    }

    private void CollapsedHandle_MouseLeave(object sender, WpfMouseEventArgs e) => _hoverTimer.Stop();

    private void QuickDraftButton_Click(object sender, RoutedEventArgs e) =>
        _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);

    private ContextMenu BuildDockContextMenu()
    {
        var menu = new ContextMenu();

        var newDraft = new MenuItem { Header = "+ 新建快速草稿" };
        newDraft.Click += (_, _) => _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);
        menu.Items.Add(newDraft);

        var manageProj = new MenuItem { Header = "🗂 新增 / 管理项目分组..." };
        manageProj.Click += (_, _) => _controller.OpenWorkspaceManager(0);
        menu.Items.Add(manageProj);

        menu.Items.Add(new Separator());

        var settings = new MenuItem { Header = "⚙ 设置（主题 / 快捷键 / 工作区）..." };
        settings.Click += (_, _) => _controller.OpenSettingsWindow();
        menu.Items.Add(settings);

        var openFolder = new MenuItem { Header = "📁 打开本地工作区目录" };
        openFolder.Click += (_, _) => _controller.OpenWorkspaceInExplorer();
        menu.Items.Add(openFolder);

        return menu;
    }

    private void DragGrip_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (!_controller.Config.Dock.Draggable)
            return;

        // Free drag across monitors, then snap cleanly to nearest screen edge on release
        DragMove();
        SnapAfterManualDrag();
    }

    private void DragGrip_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        // Handled right after DragMove returns
    }

    private void SnapAfterManualDrag()
    {
        var workArea = GetCurrentMonitorWorkAreaDip();
        double centerX = Left + (ActualWidth / 2.0);
        double centerY = Top + (ActualHeight / 2.0);

        double distLeft = Math.Abs(centerX - workArea.Left);
        double distRight = Math.Abs(workArea.Right - centerX);
        double distTop = Math.Abs(centerY - workArea.Top);

        if (distTop < 80 && distTop < distLeft && distTop < distRight)
        {
            _controller.Config.Dock.Edge = "top";
            _controller.Config.Dock.OffsetRatio = Math.Clamp((centerX - workArea.Left) / Math.Max(1, workArea.Width), 0.1, 0.9);
        }
        else if (distLeft < distRight)
        {
            _controller.Config.Dock.Edge = "left";
            _controller.Config.Dock.OffsetRatio = Math.Clamp((centerY - workArea.Top) / Math.Max(1, workArea.Height), 0.12, 0.88);
        }
        else
        {
            _controller.Config.Dock.Edge = "right";
            _controller.Config.Dock.OffsetRatio = Math.Clamp((centerY - workArea.Top) / Math.Max(1, workArea.Height), 0.12, 0.88);
        }

        _controller.Store.SaveConfig();
        SnapToConfiguredEdge(workArea);
    }

    public void SnapToConfiguredEdge(Rect? explicitWorkArea = null)
    {
        UpdateLayout();
        var workArea = explicitWorkArea ?? GetCurrentMonitorWorkAreaDip();
        double w = ActualWidth > 0 ? ActualWidth : 88;
        double h = ActualHeight > 0 ? ActualHeight : 320;
        double ratio = Math.Clamp(_controller.Config.Dock.OffsetRatio, 0.12, 0.88);

        switch (_controller.Config.Dock.Edge?.ToLowerInvariant())
        {
            case "left":
                Left = workArea.Left - 4;
                Top = Math.Clamp(workArea.Top + (workArea.Height * ratio) - (h / 2.0), workArea.Top + 12, workArea.Bottom - h - 12);
                break;
            case "top":
                Top = workArea.Top - 4;
                Left = Math.Clamp(workArea.Left + (workArea.Width * ratio) - (w / 2.0), workArea.Left + 12, workArea.Right - w - 12);
                break;
            default: // right
                Left = workArea.Right - w + 4;
                Top = Math.Clamp(workArea.Top + (workArea.Height * ratio) - (h / 2.0), workArea.Top + 12, workArea.Bottom - h - 12);
                break;
        }
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int pxX = double.IsNaN(Left) ? 10 : (int)Math.Round((Left + (ActualWidth / 2.0)) * scaleX);
        int pxY = double.IsNaN(Top) ? 10 : (int)Math.Round((Top + (ActualHeight / 2.0)) * scaleY);

        var wa = NativeMethods.GetMonitorWorkAreaPx(pxX, pxY);
        return new Rect(wa.Left / scaleX, wa.Top / scaleY, (wa.Right - wa.Left) / scaleX, (wa.Bottom - wa.Top) / scaleY);
    }
}
