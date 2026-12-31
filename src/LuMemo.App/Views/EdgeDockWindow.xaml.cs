using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using LuMemo.App.Controls;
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
    private Rect? _anchoredMonitorWorkAreaDip;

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

        // Issue #7 B8: share identical ContextMenu on BOTH ExpandedDock and CollapsedHandle
        var sharedMenu = BuildDockContextMenu();
        ExpandedDock.ContextMenu = sharedMenu;
        CollapsedHandle.ContextMenu = sharedMenu;

        Loaded += (_, _) =>
        {
            RefreshTabs();
            _anchoredMonitorWorkAreaDip = ResolveInitialMonitorWorkAreaDip();
            SnapToConfiguredEdge(_anchoredMonitorWorkAreaDip);
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _anchoredMonitorWorkAreaDip = ResolveInitialMonitorWorkAreaDip();
            SnapToConfiguredEdge(_anchoredMonitorWorkAreaDip);
        });
    }

    public Rect CurrentMonitorWorkAreaDip => _anchoredMonitorWorkAreaDip ?? ResolveCurrentMonitorWorkAreaDip();

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        RefreshTabs();
        if (!CollapsedHandle.IsMouseOver)
            HandleBar.Background = ThemeManager.GetBrush("EdgeHandleIdle", "#B0B0B6");
    }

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

        var now = DateTimeOffset.Now;
        bool anyOverdue = _controller.Notes.Any(n => n.RemindAt.HasValue && n.RemindAt.Value <= now);
        HandleOverdueDot.Visibility = anyOverdue ? Visibility.Visible : Visibility.Collapsed;

        // 1. Overview tab
        TabsPanel.Children.Add(BuildDockButton(
            label: "总览",
            dotColorHex: null,
            isActive: false,
            hasUnread: false,
            overdueCount: 0,
            onClick: () => _controller.ToggleOverview(),
            tooltip: "总览面板 (Ctrl+Alt+O)"));

        // 2. Drafts tab
        var drafts = _controller.GetNotesForGroup(null);
        bool draftsUnread = drafts.Any(n => n.HasExternalUpdate);
        int draftsOverdue = drafts.Count(n => n.RemindAt.HasValue && n.RemindAt.Value <= now);
        var lastNote = _controller.Config.LastActiveNoteId != null
            ? _controller.FindNote(_controller.Config.LastActiveNoteId)
            : null;
        bool draftsActive = lastNote != null && lastNote.IsDraft;

        TabsPanel.Children.Add(BuildDockButton(
            label: "草稿",
            dotColorHex: null,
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
                Margin = new Thickness(6, 5, 6, 5),
                Background = ThemeManager.GetBrush("BorderDefault", "#E5E5EA")
            });
        }

        foreach (var proj in activeProjects)
        {
            var projNotes = _controller.GetNotesForGroup(proj.Id);
            bool unread = projNotes.Any(n => n.HasExternalUpdate);
            int overdue = projNotes.Count(n => n.RemindAt.HasValue && n.RemindAt.Value <= now);
            bool isActive = lastNote != null && string.Equals(lastNote.Project, proj.Id, StringComparison.OrdinalIgnoreCase);

            TabsPanel.Children.Add(BuildDockButton(
                label: proj.Name,
                icon: proj.Icon,
                dotColorHex: proj.Color,
                isActive: isActive,
                hasUnread: unread,
                overdueCount: overdue,
                onClick: () => _controller.OpenGroup(proj.Id),
                tooltip: $"{proj.Name} ({projNotes.Count})"));
        }
    }

    private static string ShortProjectName(string name)
    {
        var elements = StringInfo.GetTextElementEnumerator(name);
        string result = "";
        for (int count = 0; count < 2 && elements.MoveNext();)
        {
            string glyph = elements.GetTextElement();
            if (string.IsNullOrWhiteSpace(glyph)) continue;
            result += glyph;
            count++;
        }
        return result;
    }

    private WpfButton BuildDockButton(
        string label,
        string? dotColorHex,
        bool isActive,
        bool hasUnread,
        int overdueCount,
        Action onClick,
        string? tooltip = null,
        string? icon = null)
    {
        // 48 × 38 button with a 1px border.
        var grid = new Grid { Width = 46, Height = 36 };

        // Left 3px BrandPrimary capsule indicator when active
        if (isActive)
        {
            grid.Children.Add(new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = ThemeManager.GetBrush("BrandPrimary", "#007AFF"),
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                VerticalAlignment = WpfVerticalAlignment.Center,
                Margin = new Thickness(1, 0, 0, 0)
            });
        }

        bool hasIcon = ProjectBadge.HasIcon(icon);
        bool isProject = dotColorHex != null;
        var foreground = isActive
            ? ThemeManager.GetBrush("AccentText", "#0066D6")
            : ThemeManager.GetBrush("TextSecondary", "#636366");

        if (dotColorHex != null)
        {
            SolidColorBrush accent;
            try { accent = RichTextMarkdownConverter.BrushFromHex(dotColorHex); }
            catch (FormatException) { accent = ThemeManager.GetBrush("BrandPrimary", "#007AFF"); }
            grid.Children.Add(new Ellipse
            {
                Width = 6, Height = 6, Fill = accent,
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                VerticalAlignment = WpfVerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            });
        }

        if (hasIcon)
        {
            var symbol = ProjectBadge.CreateIcon(icon!, foreground, ProjectBadge.IsSingleGlyph(icon) ? 24 : 18);
            symbol.HorizontalAlignment = WpfHorizontalAlignment.Center;
            symbol.VerticalAlignment = WpfVerticalAlignment.Center;
            grid.Children.Add(symbol);
        }
        else
        {
            grid.Children.Add(new TextBlock
            {
                Text = isProject ? ShortProjectName(label) : label,
                Width = isProject ? 29 : 46,
                Margin = new Thickness(isProject ? 16 : 0, 0, 0, 0),
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                TextAlignment = isProject ? TextAlignment.Left : TextAlignment.Center,
                FontSize = 11.5,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = foreground,
                VerticalAlignment = WpfVerticalAlignment.Center
            });
        }

        if (overdueCount > 0)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#FF3B30")),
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
                    FontSize = 9,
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
                Width = 6,
                Height = 6,
                Fill = ThemeManager.GetBrush("BrandPrimary", "#007AFF"),
                Stroke = ThemeManager.GetBrush("BgWindow", "#FFFFFF"),
                StrokeThickness = 1.2,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = WpfVerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0)
            };
            grid.Children.Add(dot);
        }

        var btn = new WpfButton
        {
            Style = (Style)FindResource("DockTabButton"),
            Content = grid,
            Tag = isActive ? "Active" : "Inactive",
            Background = isActive ? ThemeManager.GetBrush("AccentBg", "#E8F2FF") : WpfBrushes.Transparent,
            BorderBrush = isActive ? ThemeManager.GetBrush("AccentBorder", "#B3D7FF") : WpfBrushes.Transparent,
            ToolTip = tooltip ?? label
        };

        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetCollapsed(bool collapsed)
    {
        // CRITICAL: capture the current monitor work area BEFORE mutating visibility/width!
        // Otherwise expanding on a right-edge monitor shifts (Left + ActualWidth/2) past workArea.Right
        // into an adjacent monitor (e.g. Display 2 / virtual display), teleporting the dock off-screen.
        var anchorWorkArea = _anchoredMonitorWorkAreaDip ?? ResolveCurrentMonitorWorkAreaDip();
        _anchoredMonitorWorkAreaDip = anchorWorkArea;

        _hoverTimer.Stop();
        _isCollapsed = collapsed;
        ExpandedDock.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapsedHandle.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (collapsed)
        {
            HandleBar.Width = 5;
            HandleBar.Opacity = 0.82;
            HandleBar.Background = ThemeManager.GetBrush("EdgeHandleIdle", "#B0B0B6");
        }

        UpdateLayout();
        SnapToConfiguredEdge(anchorWorkArea);
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e) => SetCollapsed(true);

    private void CollapsedHandle_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        e.Handled = true;
        SetCollapsed(false);
    }

    private void CollapsedHandle_MouseEnter(object sender, WpfMouseEventArgs e)
    {
        HandleBar.Width = 8;
        HandleBar.Opacity = 1.0;
        HandleBar.Background = ThemeManager.GetBrush("BrandPrimary", "#007AFF");
        if (_isCollapsed && _controller.Config.Dock.HoverPreview)
            _hoverTimer.Start();
    }

    private void CollapsedHandle_MouseLeave(object sender, WpfMouseEventArgs e)
    {
        _hoverTimer.Stop();
        HandleBar.Width = 5;
        HandleBar.Opacity = 0.82;
        HandleBar.Background = ThemeManager.GetBrush("EdgeHandleIdle", "#B0B0B6");
    }

    private void QuickDraftButton_Click(object sender, RoutedEventArgs e) =>
        _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);

    private ContextMenu BuildDockContextMenu()
    {
        var menu = new ContextMenu();

        var newDraft = new MenuItem { Header = "新建快速草稿" };
        newDraft.Click += (_, _) => _controller.CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);
        menu.Items.Add(newDraft);

        var openOverview = new MenuItem { Header = "打开总览面板" };
        openOverview.Click += (_, _) => _controller.ToggleOverview();
        menu.Items.Add(openOverview);

        var manageProj = new MenuItem { Header = "新增 / 管理项目分组..." };
        manageProj.Click += (_, _) => _controller.OpenWorkspaceManager(0);
        menu.Items.Add(manageProj);

        menu.Items.Add(new Separator());

        var settings = new MenuItem { Header = "设置（主题 / 快捷键 / 工作区）..." };
        settings.Click += (_, _) => _controller.OpenSettingsWindow();
        menu.Items.Add(settings);

        var openFolder = new MenuItem { Header = "打开本地工作区目录" };
        openFolder.Click += (_, _) => _controller.OpenWorkspaceInExplorer();
        menu.Items.Add(openFolder);

        return menu;
    }

    private void DragGrip_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (!_controller.Config.Dock.Draggable)
            return;

        DragMove();
        SnapAfterManualDrag();
    }

    private void DragGrip_MouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
    }

    private void SnapAfterManualDrag()
    {
        var (scaleX, scaleY) = GetDpiScales();
        NativeMethods.RECT waPx;
        string? deviceName;

        // Prefer cursor position after drag release so docking near a monitor border picks the monitor the user actually dragged onto.
        if (NativeMethods.GetCursorPos(out var cursorPt))
        {
            (waPx, deviceName) = NativeMethods.GetMonitorInfoForPoint(cursorPt.X, cursorPt.Y);
        }
        else
        {
            (waPx, deviceName) = NativeMethods.GetMonitorInfoForWindow(this);
        }

        var workArea = RectFromPx(waPx, scaleX, scaleY);
        _anchoredMonitorWorkAreaDip = workArea;
        _controller.Config.Dock.MonitorDevice = deviceName;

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
        var workArea = explicitWorkArea ?? _anchoredMonitorWorkAreaDip ?? ResolveCurrentMonitorWorkAreaDip();
        _anchoredMonitorWorkAreaDip = workArea;

        double w = ActualWidth > 0 ? ActualWidth : (_isCollapsed ? 36 : 87);
        double h = ActualHeight > 0 ? ActualHeight : (_isCollapsed ? 96 : 320);
        double ratio = Math.Clamp(_controller.Config.Dock.OffsetRatio, 0.12, 0.88);

        var (left, top) = ComputeSnappedPosition(workArea, w, h, _controller.Config.Dock.Edge, ratio);
        Left = left;
        Top = top;
    }

    /// <summary>
    /// Computes deterministic snapped coordinates strictly within the target monitor's work area,
    /// avoiding overhang into adjacent monitors.
    /// </summary>
    public static (double Left, double Top) ComputeSnappedPosition(
        Rect workArea,
        double windowWidth,
        double windowHeight,
        string? edge,
        double offsetRatio)
    {
        double ratio = Math.Clamp(offsetRatio, 0.12, 0.88);
        double minTop = workArea.Top + 12;
        double maxTop = Math.Max(minTop, workArea.Bottom - windowHeight - 12);
        double minLeft = workArea.Left + 12;
        double maxLeft = Math.Max(minLeft, workArea.Right - windowWidth - 12);

        return edge?.ToLowerInvariant() switch
        {
            "left" => (workArea.Left, Math.Clamp(workArea.Top + (workArea.Height * ratio) - (windowHeight / 2.0), minTop, maxTop)),
            "top" => (Math.Clamp(workArea.Left + (workArea.Width * ratio) - (windowWidth / 2.0), minLeft, maxLeft), workArea.Top),
            _ => (workArea.Right - windowWidth, Math.Clamp(workArea.Top + (workArea.Height * ratio) - (windowHeight / 2.0), minTop, maxTop))
        };
    }

    private Rect ResolveInitialMonitorWorkAreaDip()
    {
        var (scaleX, scaleY) = GetDpiScales();
        if (NativeMethods.TryGetMonitorWorkAreaByDevice(_controller.Config.Dock.MonitorDevice, out var savedWa))
            return RectFromPx(savedWa, scaleX, scaleY);

        var (primaryWa, deviceName) = NativeMethods.GetMonitorInfoForPoint(10, 10);
        if (string.IsNullOrWhiteSpace(_controller.Config.Dock.MonitorDevice) && !string.IsNullOrWhiteSpace(deviceName))
            _controller.Config.Dock.MonitorDevice = deviceName;
        return RectFromPx(primaryWa, scaleX, scaleY);
    }

    private Rect ResolveCurrentMonitorWorkAreaDip()
    {
        var (scaleX, scaleY) = GetDpiScales();
        if (NativeMethods.TryGetMonitorWorkAreaByDevice(_controller.Config.Dock.MonitorDevice, out var savedWa))
            return RectFromPx(savedWa, scaleX, scaleY);

        var (waPx, _) = NativeMethods.GetMonitorInfoForWindow(this);
        return RectFromPx(waPx, scaleX, scaleY);
    }

    private (double ScaleX, double ScaleY) GetDpiScales()
    {
        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        return (scaleX > 0 ? scaleX : 1.0, scaleY > 0 ? scaleY : 1.0);
    }

    private static Rect RectFromPx(NativeMethods.RECT wa, double scaleX, double scaleY) =>
        new(wa.Left / scaleX, wa.Top / scaleY, (wa.Right - wa.Left) / scaleX, (wa.Bottom - wa.Top) / scaleY);
}
