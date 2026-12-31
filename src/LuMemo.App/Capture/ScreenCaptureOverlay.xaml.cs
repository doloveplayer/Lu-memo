using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LuMemo.App.Win32;
using LuMemo.Core.Imaging;

namespace LuMemo.App.Capture;

/// <summary>
/// Opaque Win32 BitBlt overlay with a precomposited backdrop, frame-coalesced selection and
/// lightweight built-in annotations (Rectangle, Arrow, real pixel-block Mosaic, Chinese-IME Text),
/// 8-handle selection refinement, Undo (Ctrl+Z), Copy (Ctrl+C), and Continuous / Rapid-Capture modes.
/// </summary>
public partial class ScreenCaptureOverlay : Window
{
    private enum InteractionMode
    {
        None,
        Selecting,
        MovingSelection,
        ResizingSelection,
        DrawingAnnotation
    }

    private static readonly (string Name, Color Color)[] Palette =
    [
        ("红", (Color)ColorConverter.ConvertFromString("#EF4444")),
        ("橙", (Color)ColorConverter.ConvertFromString("#F59E0B")),
        ("绿", (Color)ColorConverter.ConvertFromString("#22C55E")),
        ("蓝", (Color)ColorConverter.ConvertFromString("#3B82F6")),
        ("白", (Color)ColorConverter.ConvertFromString("#FFFFFF")),
        ("黑", (Color)ColorConverter.ConvertFromString("#0F172A"))
    ];

    private static readonly (string Label, double StrokeDip, double FontDip, int MosaicPx)[] SizePresets =
    [
        ("细", 2.0, 14.0, 10),
        ("中", 3.5, 18.0, 15),
        ("粗", 5.5, 24.0, 22)
    ];

    private static readonly SolidColorBrush ToolActiveBg = FreezeBrush(Color.FromRgb(239, 246, 255));
    private static readonly SolidColorBrush ToolActiveBorder = FreezeBrush(Color.FromRgb(147, 197, 253));
    private static readonly SolidColorBrush ToolActiveFg = FreezeBrush(Color.FromRgb(29, 78, 216));
    private static readonly SolidColorBrush ToolInactiveFg = FreezeBrush(Color.FromRgb(51, 65, 85));
    private static readonly SolidColorBrush SwatchSelectedBorder = FreezeBrush(Color.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush WhiteSwatchOutline = FreezeBrush(Color.FromRgb(203, 213, 225));
    private static readonly SolidColorBrush SizeDotInactive = FreezeBrush(Color.FromRgb(100, 116, 139));
    private static readonly SolidColorBrush RapidOnBg = FreezeBrush(Color.FromRgb(254, 243, 199));
    private static readonly SolidColorBrush RapidOnFg = FreezeBrush(Color.FromRgb(180, 83, 9));
    private static readonly SolidColorBrush RapidOnBorder = FreezeBrush(Color.FromRgb(252, 211, 77));
    private static readonly SolidColorBrush RapidOffBg = FreezeBrush(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush RapidOffFg = FreezeBrush(Color.FromRgb(71, 85, 105));
    private static readonly SolidColorBrush MosaicGuideFill = FreezeBrush(Color.FromArgb(65, 56, 189, 248));
    private static readonly SolidColorBrush MosaicGuideStroke = FreezeBrush(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush DarkTextInputBg = FreezeBrush(Color.FromArgb(190, 15, 23, 42));
    private static readonly SolidColorBrush LightTextInputBg = FreezeBrush(Color.FromArgb(204, 255, 255, 255));
    private static readonly SolidColorBrush[] PaletteBrushes = Palette.Select(p => FreezeBrush(p.Color)).ToArray();

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly Func<byte[], string> _onRegionCaptured;
    private readonly List<CaptureAnnotation> _annotations = [];
    private readonly List<(Canvas Layer, UIElement[] Visuals)> _annotationVisuals = [];
    private readonly Rectangle[] _resizeHandles;
    private readonly List<Border> _swatchBorders = [];
    private readonly List<(Button Btn, Ellipse Dot)> _sizeButtons = [];
    private readonly RectangleGeometry _selectionClipGeometry = new();
    private readonly object _saveQueueLock = new();
    private Task _saveQueue = Task.CompletedTask;
    private bool _isClosingAfterSave;

    private BitmapSource? _desktopSnapshot;
    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    private InteractionMode _mode = InteractionMode.None;
    private CaptureAnnotationTool _activeTool = CaptureAnnotationTool.None;
    private int _activeColorIndex;
    private Color _activeColor = Palette[0].Color;
    private int _activeSizeIndex = 1; // Medium default
    private bool _rapidContinuousMode;
    private bool _hasSelection;
    private Rect _selectionDip = Rect.Empty;
    private Rect _selectionBeforeDrag = Rect.Empty;
    private string _activeResizeTag = "";
    private Point _dragStartDip;
    private Point? _pendingDragDip;
    private (int Width, int Height) _lastDimensions = (-1, -1);
    private int _capturedCount;

    // Reusable live-preview elements (zero per-frame allocations while dragging!)
    private Rectangle? _liveRectShape;
    private System.Windows.Shapes.Path? _liveArrowShape;
    private Rectangle? _liveMosaicGuide;
    private Point _pendingTextPosDip;
    private bool _committingText;

    public ScreenCaptureOverlay(Func<byte[], string> onRegionCaptured)
    {
        _onRegionCaptured = onRegionCaptured;
        InitializeComponent();

        _resizeHandles = [HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW];

        BuildToolbarSwatchesAndSizes();
        UpdateToolButtonVisuals();
        UpdateUndoButtonState();

        CaptureFullVirtualScreenNative();
        Loaded += OnOverlayLoaded;
        Closed += OnOverlayClosed;
    }

    public int CapturedCount => _capturedCount;

    #region Native Desktop Capture & Initialization

    private void CaptureFullVirtualScreenNative()
    {
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, vw, vh);
        IntPtr oldObj = NativeMethods.SelectObject(memDc, hBitmap);

        try
        {
            NativeMethods.BitBlt(memDc, 0, 0, vw, vh, screenDc, vx, vy, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            _desktopSnapshot = source;
        }
        finally
        {
            NativeMethods.SelectObject(memDc, oldObj);
            NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }

        FrozenScreenImage.Source = CreateDimmedSnapshot(_desktopSnapshot);
        SelectionImage.Source = _desktopSnapshot;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    private static BitmapSource CreateDimmedSnapshot(BitmapSource source)
    {
        // Blend #7A0F172A in strips to avoid another full-desktop byte[] and a WPF render pass.
        if (source.Format != PixelFormats.Bgr32 && source.Format != PixelFormats.Bgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);

        int width = source.PixelWidth, height = source.PixelHeight;
        int stride = checked(width * 4);
        int rows = Math.Max(1, 65536 / stride);
        var pixels = new byte[rows * stride];
        var dimmed = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        dimmed.Lock();
        try
        {
            for (int y = 0; y < height; y += rows)
            {
                var strip = new Int32Rect(0, y, width, Math.Min(rows, height - y));
                source.CopyPixels(strip, pixels, stride, 0);
                CaptureBackdrop.DimOpaque(pixels.AsSpan(0, strip.Height * stride));
                dimmed.WritePixels(strip, pixels, stride, 0);
            }
        }
        finally
        {
            dimmed.Unlock();
        }
        dimmed.Freeze();
        return dimmed;
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            _dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            _dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        double primaryCenterDip = (SystemParameters.PrimaryScreenWidth / 2.0) - Left;
        TopHud.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(TopHud, Math.Max(20, primaryCenterDip - (TopHud.DesiredSize.Width / 2.0)));
        Canvas.SetTop(TopHud, Math.Max(18, -Top + 18));

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeMethods.SetForegroundWindow(hwnd);
        Activate();
        Focus();
    }

    #endregion

    #region Toolbar Visuals (Tools / Colors / Sizes / Mode)

    private void BuildToolbarSwatchesAndSizes()
    {
        if (_swatchBorders.Count == 0)
        {
            ColorSwatchesPanel.Children.Clear();
            for (int i = 0; i < Palette.Length; i++)
            {
                int idx = i;
                var (name, color) = Palette[idx];
                var outer = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    Margin = new Thickness(1, 0, 1, 0),
                    Padding = new Thickness(2),
                    Cursor = Cursors.Hand,
                    ToolTip = $"颜色：{name}",
                    Child = new Ellipse
                    {
                        Fill = PaletteBrushes[idx],
                        Stroke = color == Colors.White ? WhiteSwatchOutline : null,
                        StrokeThickness = color == Colors.White ? 1 : 0
                    }
                };
                outer.MouseLeftButtonUp += (_, ev) =>
                {
                    ev.Handled = true;
                    _activeColorIndex = idx;
                    _activeColor = Palette[idx].Color;
                    UpdateSwatchAndSizeSelectionVisuals();
                    SyncInlineTextStyle();
                };
                _swatchBorders.Add(outer);
                ColorSwatchesPanel.Children.Add(outer);
            }

            SizeButtonsPanel.Children.Clear();
            for (int i = 0; i < SizePresets.Length; i++)
            {
                int idx = i;
                double dotDiam = idx == 0 ? 5 : (idx == 1 ? 8 : 11);
                var dot = new Ellipse { Width = dotDiam, Height = dotDiam };
                var btn = new Button
                {
                    Width = 24,
                    Height = 26,
                    Margin = new Thickness(1, 0, 1, 0),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = $"粗细 / 字号：{SizePresets[idx].Label}",
                    Focusable = false,
                    Content = dot
                };
                btn.Click += (_, _) =>
                {
                    _activeSizeIndex = idx;
                    UpdateSwatchAndSizeSelectionVisuals();
                    SyncInlineTextStyle();
                };
                _sizeButtons.Add((btn, dot));
                SizeButtonsPanel.Children.Add(btn);
            }
        }

        UpdateSwatchAndSizeSelectionVisuals();
    }

    private void UpdateSwatchAndSizeSelectionVisuals()
    {
        for (int i = 0; i < _swatchBorders.Count; i++)
        {
            bool selected = i == _activeColorIndex;
            _swatchBorders[i].BorderBrush = selected ? SwatchSelectedBorder : Brushes.Transparent;
            _swatchBorders[i].BorderThickness = new Thickness(selected ? 2 : 1);
        }

        for (int i = 0; i < _sizeButtons.Count; i++)
        {
            bool active = i == _activeSizeIndex;
            var (btn, dot) = _sizeButtons[i];
            btn.Background = active ? ToolActiveBg : Brushes.Transparent;
            btn.BorderBrush = active ? ToolActiveBorder : Brushes.Transparent;
            dot.Fill = active ? ToolActiveFg : SizeDotInactive;
        }
    }

    private void SelectTool(CaptureAnnotationTool tool)
    {
        CommitInlineTextIfOpen();
        _activeTool = _activeTool == tool ? CaptureAnnotationTool.None : tool;
        UpdateToolButtonVisuals();
        UpdateCanvasCursor();
    }

    private void UpdateToolButtonVisuals()
    {
        ApplyToolBtnState(RectToolBtn, _activeTool == CaptureAnnotationTool.Rectangle);
        ApplyToolBtnState(ArrowToolBtn, _activeTool == CaptureAnnotationTool.Arrow);
        ApplyToolBtnState(MosaicToolBtn, _activeTool == CaptureAnnotationTool.Mosaic);
        ApplyToolBtnState(TextToolBtn, _activeTool == CaptureAnnotationTool.Text);
    }

    private static void ApplyToolBtnState(Button btn, bool active)
    {
        btn.Background = active ? ToolActiveBg : Brushes.Transparent;
        btn.BorderBrush = active ? ToolActiveBorder : Brushes.Transparent;
        btn.Foreground = active ? ToolActiveFg : ToolInactiveFg;
    }

    private void UpdateUndoButtonState()
    {
        UndoBtn.IsEnabled = _annotations.Count > 0;
        UndoBtn.Opacity = _annotations.Count > 0 ? 1.0 : 0.4;
    }

    private void UpdateCanvasCursor()
    {
        if (!_hasSelection)
        {
            Cursor = Cursors.Cross;
            return;
        }

        Cursor = _activeTool switch
        {
            CaptureAnnotationTool.Text => Cursors.IBeam,
            CaptureAnnotationTool.Rectangle or CaptureAnnotationTool.Arrow or CaptureAnnotationTool.Mosaic => Cursors.Cross,
            _ => Cursors.Arrow
        };
    }

    private void UpdateHudCaption()
    {
        CaptureCountText.Text = _rapidContinuousMode
            ? $"极速连拍模式 · 松手即存入图片栏 (已存 {_capturedCount} 张)"
            : $"截图与标注 · 拖选后可加框/箭头/马赛克/文字 (已存 {_capturedCount} 张)";

        RapidModeToggleBtn.Content = _rapidContinuousMode ? "⚡ 极速连拍: 开" : "⚡ 极速连拍: 关";
        RapidModeToggleBtn.Background = _rapidContinuousMode ? RapidOnBg : RapidOffBg;
        RapidModeToggleBtn.Foreground = _rapidContinuousMode ? RapidOnFg : RapidOffFg;
        RapidModeToggleBtn.BorderBrush = _rapidContinuousMode ? RapidOnBorder : WhiteSwatchOutline;
    }

    #endregion

    #region Pointer Interaction State Machine

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep
            && (IsDescendantOf(dep, TopHud) || IsDescendantOf(dep, AnnotationToolbar) || IsDescendantOf(dep, InlineTextBox)))
        {
            return;
        }

        var pt = e.GetPosition(OverlayCanvas);

        // If inline text editor is active, clicking outside commits the text cleanly first
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineTextIfOpen();
            if (_activeTool != CaptureAnnotationTool.Text)
                return;
        }

        if (!_hasSelection)
        {
            StartNewSelection(pt);
            return;
        }

        // 1. Check 8 resize handles first (when not actively drawing a shape or even to refine border)
        string? hitHandle = HitTestResizeHandle(pt);
        if (hitHandle != null && _activeTool == CaptureAnnotationTool.None)
        {
            _mode = InteractionMode.ResizingSelection;
            _activeResizeTag = hitHandle;
            _dragStartDip = pt;
            _selectionBeforeDrag = _selectionDip;
            AnnotationToolbar.Visibility = Visibility.Collapsed;
            RootGrid.CaptureMouse();
            return;
        }

        // 2. Inside active selection
        if (_selectionDip.Contains(pt))
        {
            if (_activeTool == CaptureAnnotationTool.None)
            {
                if (e.ClickCount == 2)
                {
                    e.Handled = true;
                    SaveCurrentSelection(closeAfterSave: true);
                    return;
                }

                _mode = InteractionMode.MovingSelection;
                _dragStartDip = pt;
                _selectionBeforeDrag = _selectionDip;
                AnnotationToolbar.Visibility = Visibility.Collapsed;
                RootGrid.CaptureMouse();
                return;
            }

            if (_activeTool == CaptureAnnotationTool.Text)
            {
                BeginInlineTextAt(pt);
                return;
            }

            // Start drawing Rectangle / Arrow / Mosaic inside selection
            BeginAnnotationStroke(pt);
            return;
        }

        // 3. Clicked outside existing selection when no annotations drawn -> start fresh selection cleanly
        if (_annotations.Count == 0 && _activeTool == CaptureAnnotationTool.None)
        {
            ClearSelectionAndAnnotations();
            StartNewSelection(pt);
        }
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(OverlayCanvas);

        switch (_mode)
        {
            case InteractionMode.Selecting:
            case InteractionMode.MovingSelection:
            case InteractionMode.ResizingSelection:
                // One callback for the next frame, even if hundreds of samples arrive first.
                if (!_pendingDragDip.HasValue)
                    CompositionTarget.Rendering += OnDragFrame;
                _pendingDragDip = pt;
                break;
            case InteractionMode.DrawingAnnotation:
                UpdateAnnotationStrokePreview(ClampToRect(pt, _selectionDip));
                break;
            case InteractionMode.None:
                UpdateIdleHoverCursor(pt);
                break;
        }
    }

    private void OnDragFrame(object? sender, EventArgs e) => FlushPendingDrag();

    private void CancelPendingDrag()
    {
        if (!_pendingDragDip.HasValue) return;
        CompositionTarget.Rendering -= OnDragFrame;
        _pendingDragDip = null;
    }

    private void FlushPendingDrag()
    {
        if (_pendingDragDip is not Point pt) return;
        CancelPendingDrag();
        var rect = GetDragRect(_mode, pt);
        if (rect != _selectionDip)
            UpdateSelectionVisual(rect);
    }

    private Rect GetDragRect(InteractionMode mode, Point pt)
    {
        Rect rect;
        if (mode == InteractionMode.Selecting)
            rect = MakeRect(_dragStartDip, ClampToCanvas(pt));
        else if (mode == InteractionMode.ResizingSelection)
            rect = ComputeResizedRect(_selectionBeforeDrag, _activeResizeTag, pt);
        else
        {
            // Round the translation, not the two edges independently, to preserve the crop size.
            var delta = pt - _dragStartDip;
            rect = _selectionBeforeDrag;
            double dx = Math.Round(delta.X * _dpiScaleX) / _dpiScaleX;
            double dy = Math.Round(delta.Y * _dpiScaleY) / _dpiScaleY;
            rect.X = Math.Clamp(rect.X + dx, 0, Math.Max(0, GetCanvasWidth() - rect.Width));
            rect.Y = Math.Clamp(rect.Y + dy, 0, Math.Max(0, GetCanvasHeight() - rect.Height));
            return rect;
        }

        // Round both edges in physical pixels so the viewport, badge and exported crop agree.
        double x = Math.Round(rect.Left * _dpiScaleX);
        double y = Math.Round(rect.Top * _dpiScaleY);
        return new Rect(x / _dpiScaleX, y / _dpiScaleY,
            (Math.Round(rect.Right * _dpiScaleX) - x) / _dpiScaleX,
            (Math.Round(rect.Bottom * _dpiScaleY) - y) / _dpiScaleY);
    }

    private void RootGrid_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource != RootGrid || _mode == InteractionMode.None) return;
        CancelPendingDrag();
        var previousMode = _mode;
        _mode = InteractionMode.None;
        if (previousMode == InteractionMode.Selecting)
            ClearSelectionAndAnnotations();
        else if (previousMode == InteractionMode.DrawingAnnotation)
            ClearLivePreviewShapes();
        else
        {
            UpdateSelectionVisual(_selectionBeforeDrag);
            PositionAndShowAnnotationToolbar();
        }
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode == InteractionMode.None)
            return;

        var pt = e.GetPosition(OverlayCanvas);
        // Mouse-up can arrive before Rendering, or at a different position from the last move.
        CancelPendingDrag();
        var finishedMode = _mode;
        _mode = InteractionMode.None;
        if (RootGrid.IsMouseCaptured)
            RootGrid.ReleaseMouseCapture();

        switch (finishedMode)
        {
            case InteractionMode.Selecting:
            {
                var rect = GetDragRect(finishedMode, pt);
                if (rect.Width < 8 || rect.Height < 8 || _desktopSnapshot == null)
                {
                    ClearSelectionAndAnnotations();
                    return;
                }

                _selectionDip = rect;
                _hasSelection = true;

                if (_rapidContinuousMode)
                {
                    SaveCurrentSelection(closeAfterSave: false);
                }
                else
                {
                    SetHandlesVisible(true);
                    UpdateSelectionVisual(_selectionDip);
                    PositionAndShowAnnotationToolbar();
                    UpdateCanvasCursor();
                }
                break;
            }

            case InteractionMode.MovingSelection:
            case InteractionMode.ResizingSelection:
                UpdateSelectionVisual(GetDragRect(finishedMode, pt));
                PositionAndShowAnnotationToolbar();
                break;

            case InteractionMode.DrawingAnnotation:
                CommitAnnotationStroke(ClampToRect(pt, _selectionDip));
                break;
        }
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        HandleStepBackOrClose();
    }

    private void StartNewSelection(Point startDip)
    {
        _mode = InteractionMode.Selecting;
        _dragStartDip = ClampToCanvas(startDip);
        _hasSelection = false;
        AnnotationToolbar.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Visible;
        DimensionBadge.Visibility = Visibility.Visible;
        UpdateSelectionVisual(GetDragRect(_mode, startDip));
        RootGrid.CaptureMouse();
    }

    private void UpdateIdleHoverCursor(Point pt)
    {
        if (!_hasSelection)
        {
            Cursor = Cursors.Cross;
            return;
        }

        if (_activeTool != CaptureAnnotationTool.None)
        {
            Cursor = _selectionDip.Contains(pt)
                ? (_activeTool == CaptureAnnotationTool.Text ? Cursors.IBeam : Cursors.Cross)
                : Cursors.Arrow;
            return;
        }

        string? h = HitTestResizeHandle(pt);
        if (h != null)
        {
            Cursor = h switch
            {
                "NW" or "SE" => Cursors.SizeNWSE,
                "NE" or "SW" => Cursors.SizeNESW,
                "N" or "S" => Cursors.SizeNS,
                "E" or "W" => Cursors.SizeWE,
                _ => Cursors.Arrow
            };
            return;
        }

        Cursor = _selectionDip.Contains(pt) ? Cursors.SizeAll : Cursors.Cross;
    }

    #endregion

    #region Annotation Drawing (Rect, Arrow, Mosaic, Text) & Incremental Layers

    private void BeginAnnotationStroke(Point startDip)
    {
        _mode = InteractionMode.DrawingAnnotation;
        _dragStartDip = startDip;
        RootGrid.CaptureMouse();

        var preset = SizePresets[_activeSizeIndex];
        switch (_activeTool)
        {
            case CaptureAnnotationTool.Rectangle:
                _liveRectShape = new Rectangle
                {
                    Stroke = PaletteBrushes[_activeColorIndex],
                    StrokeThickness = preset.StrokeDip,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(_liveRectShape);
                break;

            case CaptureAnnotationTool.Arrow:
                _liveArrowShape = new System.Windows.Shapes.Path
                {
                    Fill = PaletteBrushes[_activeColorIndex],
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(_liveArrowShape);
                break;

            case CaptureAnnotationTool.Mosaic:
                _liveMosaicGuide = new Rectangle
                {
                    Fill = MosaicGuideFill,
                    Stroke = MosaicGuideStroke,
                    StrokeThickness = 1.2,
                    StrokeDashArray = [3, 2],
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(_liveMosaicGuide);
                break;
        }
    }

    private void UpdateAnnotationStrokePreview(Point currentDip)
    {
        switch (_activeTool)
        {
            case CaptureAnnotationTool.Rectangle when _liveRectShape != null:
            {
                var r = MakeRect(_dragStartDip, currentDip);
                Canvas.SetLeft(_liveRectShape, r.X);
                Canvas.SetTop(_liveRectShape, r.Y);
                _liveRectShape.Width = r.Width;
                _liveRectShape.Height = r.Height;
                break;
            }
            case CaptureAnnotationTool.Arrow when _liveArrowShape != null:
            {
                var preset = SizePresets[_activeSizeIndex];
                _liveArrowShape.Data = CaptureAnnotationRenderer.BuildArrowGeometry(_dragStartDip, currentDip, preset.StrokeDip);
                break;
            }
            case CaptureAnnotationTool.Mosaic when _liveMosaicGuide != null:
            {
                var r = ExpandThinMosaicRect(MakeRect(_dragStartDip, currentDip));
                Canvas.SetLeft(_liveMosaicGuide, r.X);
                Canvas.SetTop(_liveMosaicGuide, r.Y);
                _liveMosaicGuide.Width = r.Width;
                _liveMosaicGuide.Height = r.Height;
                break;
            }
        }
    }

    private void CommitAnnotationStroke(Point endDip)
    {
        ClearLivePreviewShapes();
        var preset = SizePresets[_activeSizeIndex];
        CaptureAnnotation? added = null;

        switch (_activeTool)
        {
            case CaptureAnnotationTool.Rectangle:
            {
                var r = MakeRect(_dragStartDip, endDip);
                if (r.Width >= 4 && r.Height >= 4)
                    added = new RectAnnotation(r, _activeColor, preset.StrokeDip);
                break;
            }
            case CaptureAnnotationTool.Arrow:
            {
                double dist = (_dragStartDip - endDip).Length;
                if (dist >= 8)
                    added = new ArrowAnnotation(_dragStartDip, endDip, _activeColor, preset.StrokeDip);
                break;
            }
            case CaptureAnnotationTool.Mosaic:
            {
                var r = ExpandThinMosaicRect(MakeRect(_dragStartDip, endDip));
                if (r.Width >= 6 && r.Height >= 6)
                    added = new MosaicAnnotation(r, preset.MosaicPx);
                break;
            }
        }

        if (added != null)
        {
            _annotations.Add(added);
            AppendAnnotationVisual(added);
            UpdateUndoButtonState();
        }
    }

    private static Rect ExpandThinMosaicRect(Rect r)
    {
        // If user drags horizontally across a single text line, give a comfortable min 16 DIP height
        if (r.Width >= 14 && r.Height < 14)
        {
            double cy = r.Y + (r.Height / 2.0);
            return new Rect(r.X, Math.Max(0, cy - 8), r.Width, 16);
        }
        return r;
    }

    private void ClearLivePreviewShapes()
    {
        if (_liveRectShape != null) { AnnotationCanvas.Children.Remove(_liveRectShape); _liveRectShape = null; }
        if (_liveArrowShape != null) { AnnotationCanvas.Children.Remove(_liveArrowShape); _liveArrowShape = null; }
        if (_liveMosaicGuide != null) { AnnotationCanvas.Children.Remove(_liveMosaicGuide); _liveMosaicGuide = null; }
    }

    private void BeginInlineTextAt(Point pt)
    {
        CommitInlineTextIfOpen();
        _pendingTextPosDip = pt;
        InlineTextBox.Text = "";
        SyncInlineTextStyle();

        double x = Math.Clamp(pt.X, _selectionDip.Left + 2, Math.Max(_selectionDip.Left + 2, _selectionDip.Right - 96));
        double y = Math.Clamp(pt.Y - 10, _selectionDip.Top + 2, Math.Max(_selectionDip.Top + 2, _selectionDip.Bottom - 28));
        _pendingTextPosDip = new Point(x + 5, y + 3);

        Canvas.SetLeft(InlineTextBox, x);
        Canvas.SetTop(InlineTextBox, y);
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void SyncInlineTextStyle()
    {
        var preset = SizePresets[_activeSizeIndex];
        InlineTextBox.FontSize = preset.FontDip;
        InlineTextBox.Foreground = PaletteBrushes[_activeColorIndex];
        InlineTextBox.Background = (_activeColor.R + _activeColor.G + _activeColor.B) > 540
            ? DarkTextInputBg
            : LightTextInputBg;
    }

    private void CommitInlineTextIfOpen()
    {
        if (_committingText || InlineTextBox.Visibility != Visibility.Visible)
            return;

        _committingText = true;
        try
        {
            string text = InlineTextBox.Text.Trim();
            InlineTextBox.Visibility = Visibility.Collapsed;
            InlineTextBox.Text = "";

            if (!string.IsNullOrEmpty(text))
            {
                var preset = SizePresets[_activeSizeIndex];
                var ann = new TextAnnotation(_pendingTextPosDip, text, _activeColor, preset.FontDip);
                _annotations.Add(ann);
                AppendAnnotationVisual(ann);
                UpdateUndoButtonState();
            }
        }
        finally
        {
            _committingText = false;
        }
    }

    private void CancelInlineText()
    {
        InlineTextBox.Visibility = Visibility.Collapsed;
        InlineTextBox.Text = "";
        Focus();
    }

    /// <summary>
    /// Incrementally renders and attaches visuals for a single newly committed annotation
    /// without clearing or recomputing any existing mosaic slices or vector shapes.
    /// </summary>
    private void AppendAnnotationVisual(CaptureAnnotation ann)
    {
        switch (ann)
        {
            case MosaicAnnotation m when _desktopSnapshot != null:
            {
                var (bmp, snappedDip) = CaptureAnnotationRenderer.CreateLiveMosaicPreview(
                    _desktopSnapshot, m.BoundsDip, _dpiScaleX, _dpiScaleY, m.BlockSizePx);
                if (bmp != null)
                {
                    var img = new Image
                    {
                        Source = bmp,
                        Width = snappedDip.Width,
                        Height = snappedDip.Height,
                        Stretch = Stretch.Fill,
                        IsHitTestVisible = false
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                    Canvas.SetLeft(img, snappedDip.X);
                    Canvas.SetTop(img, snappedDip.Y);
                    MosaicCanvas.Children.Add(img);
                    _annotationVisuals.Add((MosaicCanvas, [img]));
                }
                else
                {
                    _annotationVisuals.Add((MosaicCanvas, []));
                }
                break;
            }
            case RectAnnotation r:
            {
                var strokeBrush = new SolidColorBrush(r.StrokeColor);
                strokeBrush.Freeze();
                var rectShape = new Rectangle
                {
                    Width = r.BoundsDip.Width,
                    Height = r.BoundsDip.Height,
                    Stroke = strokeBrush,
                    StrokeThickness = r.ThicknessDip,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rectShape, r.BoundsDip.X);
                Canvas.SetTop(rectShape, r.BoundsDip.Y);
                AnnotationCanvas.Children.Add(rectShape);
                _annotationVisuals.Add((AnnotationCanvas, [rectShape]));
                break;
            }
            case ArrowAnnotation a:
            {
                var fillBrush = new SolidColorBrush(a.FillColor);
                fillBrush.Freeze();
                var path = new System.Windows.Shapes.Path
                {
                    Fill = fillBrush,
                    Data = CaptureAnnotationRenderer.BuildArrowGeometry(a.StartDip, a.EndDip, a.ThicknessDip),
                    IsHitTestVisible = false
                };
                AnnotationCanvas.Children.Add(path);
                _annotationVisuals.Add((AnnotationCanvas, [path]));
                break;
            }
            case TextAnnotation t:
            {
                var shadowColor = (t.ForegroundColor.R + t.ForegroundColor.G + t.ForegroundColor.B) > 480
                    ? Color.FromArgb(180, 15, 23, 42)
                    : Color.FromArgb(160, 255, 255, 255);
                var shadowBrush = new SolidColorBrush(shadowColor);
                shadowBrush.Freeze();
                var fgBrush = new SolidColorBrush(t.ForegroundColor);
                fgBrush.Freeze();

                var shadowTb = new TextBlock
                {
                    Text = t.Text,
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = t.FontSizeDip,
                    Foreground = shadowBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(shadowTb, t.PositionDip.X + 1);
                Canvas.SetTop(shadowTb, t.PositionDip.Y + 1);
                AnnotationCanvas.Children.Add(shadowTb);

                var tb = new TextBlock
                {
                    Text = t.Text,
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = t.FontSizeDip,
                    Foreground = fgBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(tb, t.PositionDip.X);
                Canvas.SetTop(tb, t.PositionDip.Y);
                AnnotationCanvas.Children.Add(tb);
                _annotationVisuals.Add((AnnotationCanvas, [shadowTb, tb]));
                break;
            }
            default:
                _annotationVisuals.Add((AnnotationCanvas, []));
                break;
        }
    }

    private void ClearCommittedAnnotationVisuals()
    {
        foreach (UIElement child in MosaicCanvas.Children)
        {
            if (child is Image img)
                img.Source = null;
        }
        MosaicCanvas.Children.Clear();
        AnnotationCanvas.Children.Clear();
        _annotationVisuals.Clear();
    }

    #endregion

    #region Save, Copy, Undo & Reset

    private async void SaveCurrentSelection(bool closeAfterSave)
    {
        if (_isClosingAfterSave)
            return;

        FlushPendingDrag();
        CommitInlineTextIfOpen();
        if (!_hasSelection || _desktopSnapshot == null || _selectionDip.Width < 8 || _selectionDip.Height < 8)
        {
            if (closeAfterSave)
                await FinishAndCloseAsync();
            return;
        }

        // RenderAnnotatedCrop produces a frozen BitmapSource so PNG encoding & atomic disk I/O run off the UI thread!
        var finalBitmap = CaptureAnnotationRenderer.RenderAnnotatedCrop(
            _desktopSnapshot,
            _selectionDip,
            _dpiScaleX,
            _dpiScaleY,
            _annotations);

        if (closeAfterSave)
        {
            _isClosingAfterSave = true;
            SaveFinishBtn.IsEnabled = false;
            SaveContinueBtn.IsEnabled = false;
            SaveFinishBtn.Content = "保存中...";
        }
        else
        {
            // Immediately release the canvas for rapid continuous multi-capture with zero UI freeze!
            ClearSelectionAndAnnotations();
        }

        Task queued;
        lock (_saveQueueLock)
        {
            _saveQueue = _saveQueue.ContinueWith(_ =>
            {
                byte[] pngBytes = CaptureAnnotationRenderer.EncodePng(finalBitmap);
                _onRegionCaptured(pngBytes);
            }, TaskScheduler.Default);
            queued = _saveQueue;
        }

        try
        {
            await queued;
            _capturedCount++;
            UpdateHudCaption();
        }
        finally
        {
            if (closeAfterSave)
                Close();
        }
    }

    private async Task FinishAndCloseAsync()
    {
        if (_isClosingAfterSave)
            return;
        _isClosingAfterSave = true;
        FinishButton.IsEnabled = false;
        Task pending;
        lock (_saveQueueLock) { pending = _saveQueue; }
        try { await pending; } catch { }
        Close();
    }

    private void CopyCurrentSelectionToClipboard()
    {
        FlushPendingDrag();
        CommitInlineTextIfOpen();
        if (!_hasSelection || _desktopSnapshot == null || _selectionDip.Width < 8 || _selectionDip.Height < 8)
            return;

        var finalBitmap = CaptureAnnotationRenderer.RenderAnnotatedCrop(
            _desktopSnapshot,
            _selectionDip,
            _dpiScaleX,
            _dpiScaleY,
            _annotations);

        Clipboard.SetImage(finalBitmap);
        CaptureCountText.Text = $"已复制到剪贴板！（已存入图片栏 {_capturedCount} 张）";
    }

    private void UndoLastAnnotation()
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CancelInlineText();
            return;
        }

        if (_annotations.Count == 0)
            return;

        int lastIdx = _annotations.Count - 1;
        _annotations.RemoveAt(lastIdx);
        if (lastIdx < _annotationVisuals.Count)
        {
            var (layer, visuals) = _annotationVisuals[lastIdx];
            foreach (var v in visuals)
            {
                if (v is Image img)
                    img.Source = null;
                layer.Children.Remove(v);
            }
            _annotationVisuals.RemoveAt(lastIdx);
        }
        UpdateUndoButtonState();
    }

    private void ClearSelectionAndAnnotations()
    {
        CancelPendingDrag();
        _mode = InteractionMode.None;
        if (RootGrid.IsMouseCaptured) RootGrid.ReleaseMouseCapture();
        CancelInlineText();
        ClearLivePreviewShapes();
        _annotations.Clear();
        ClearCommittedAnnotationVisuals();
        MosaicCanvas.Clip = null;
        AnnotationCanvas.Clip = null;

        _hasSelection = false;
        _selectionDip = Rect.Empty;
        _activeTool = CaptureAnnotationTool.None;

        SelectionBorder.Visibility = Visibility.Collapsed;
        DimensionBadge.Visibility = Visibility.Collapsed;
        AnnotationToolbar.Visibility = Visibility.Collapsed;
        SetHandlesVisible(false);
        SelectionViewport.Rect = Rect.Empty;
        UpdateToolButtonVisuals();
        UpdateUndoButtonState();
        UpdateCanvasCursor();
    }

    private void HandleStepBackOrClose()
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CancelInlineText();
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation)
        {
            _mode = InteractionMode.None;
            if (RootGrid.IsMouseCaptured) RootGrid.ReleaseMouseCapture();
            ClearLivePreviewShapes();
            return;
        }

        if (_mode == InteractionMode.Selecting || _hasSelection)
        {
            ClearSelectionAndAnnotations();
            return;
        }

        _ = FinishAndCloseAsync();
    }

    #endregion

    #region Selection Geometry, Handles & Toolbar Placement

    private void UpdateSelectionVisual(Rect rect)
    {
        _selectionDip = rect;
        SelectionViewport.Rect = rect;
        Canvas.SetLeft(SelectionBorder, rect.X);
        Canvas.SetTop(SelectionBorder, rect.Y);
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;

        if (_annotations.Count > 0 || (_hasSelection && _mode == InteractionMode.None))
        {
            _selectionClipGeometry.Rect = rect;
            MosaicCanvas.Clip ??= _selectionClipGeometry;
            AnnotationCanvas.Clip ??= _selectionClipGeometry;
        }

        int pxW = (int)Math.Round(rect.Width * _dpiScaleX);
        int pxH = (int)Math.Round(rect.Height * _dpiScaleY);
        if (_lastDimensions != (pxW, pxH))
        {
            _lastDimensions = (pxW, pxH);
            DimensionText.Text = $"{pxW} × {pxH}";
        }
        Canvas.SetLeft(DimensionBadge, Math.Min(rect.X, Math.Max(0, GetCanvasWidth() - DimensionBadge.Width)));
        Canvas.SetTop(DimensionBadge, Math.Max(4, rect.Y - 26));

        if (_hasSelection)
            PositionHandles(rect);
    }

    private void PositionHandles(Rect r)
    {
        double cx = r.X + (r.Width / 2.0);
        double cy = r.Y + (r.Height / 2.0);

        PlaceHandle(HandleNW, r.Left, r.Top);
        PlaceHandle(HandleN, cx, r.Top);
        PlaceHandle(HandleNE, r.Right, r.Top);
        PlaceHandle(HandleE, r.Right, cy);
        PlaceHandle(HandleSE, r.Right, r.Bottom);
        PlaceHandle(HandleS, cx, r.Bottom);
        PlaceHandle(HandleSW, r.Left, r.Bottom);
        PlaceHandle(HandleW, r.Left, cy);
    }

    private static void PlaceHandle(Rectangle h, double centerX, double centerY)
    {
        Canvas.SetLeft(h, centerX - (h.Width / 2.0));
        Canvas.SetTop(h, centerY - (h.Height / 2.0));
    }

    private void SetHandlesVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var h in _resizeHandles)
            h.Visibility = vis;
    }

    private string? HitTestResizeHandle(Point pt)
    {
        const double pad = 6.0;
        foreach (var h in _resizeHandles)
        {
            if (h.Visibility != Visibility.Visible)
                continue;
            double lx = Canvas.GetLeft(h);
            double ty = Canvas.GetTop(h);
            var hitRect = new Rect(lx - pad, ty - pad, h.Width + pad * 2, h.Height + pad * 2);
            if (hitRect.Contains(pt))
                return h.Tag as string;
        }
        return null;
    }

    private Rect ComputeResizedRect(Rect orig, string tag, Point cur)
    {
        // Keep the original grab offset when the pointer lands in a handle's hit padding.
        var delta = cur - _dragStartDip;
        double left = orig.Left;
        double top = orig.Top;
        double right = orig.Right;
        double bottom = orig.Bottom;
        double minW = Math.Min(16, orig.Width);
        double minH = Math.Min(16, orig.Height);

        if (tag.Contains('W')) left = Math.Max(0, Math.Min(left + delta.X, right - minW));
        if (tag.Contains('E')) right = Math.Min(GetCanvasWidth(), Math.Max(right + delta.X, left + minW));
        if (tag.Contains('N')) top = Math.Max(0, Math.Min(top + delta.Y, bottom - minH));
        if (tag.Contains('S')) bottom = Math.Min(GetCanvasHeight(), Math.Max(bottom + delta.Y, top + minH));

        return new Rect(left, top, right - left, bottom - top);
    }

    private void PositionAndShowAnnotationToolbar()
    {
        AnnotationToolbar.Visibility = Visibility.Visible;
        AnnotationToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tbW = AnnotationToolbar.DesiredSize.Width;
        double tbH = AnnotationToolbar.DesiredSize.Height;

        double canvasW = GetCanvasWidth();
        double canvasH = GetCanvasHeight();

        double x = Math.Clamp(_selectionDip.Right - tbW, 8, Math.Max(8, canvasW - tbW - 8));
        double yBelow = _selectionDip.Bottom + 8;
        double yAbove = _selectionDip.Top - tbH - 8;

        double y;
        if (yBelow + tbH <= canvasH - 8)
            y = yBelow;
        else if (yAbove >= 8)
            y = yAbove;
        else
            y = Math.Max(8, _selectionDip.Bottom - tbH - 8);

        Canvas.SetLeft(AnnotationToolbar, x);
        Canvas.SetTop(AnnotationToolbar, y);
    }

    private double GetCanvasWidth() => ActualWidth > 0 ? ActualWidth : Width;
    private double GetCanvasHeight() => ActualHeight > 0 ? ActualHeight : Height;

    private Point ClampToCanvas(Point p) =>
        new(Math.Clamp(p.X, 0, Math.Max(0, GetCanvasWidth())), Math.Clamp(p.Y, 0, Math.Max(0, GetCanvasHeight())));

    private static Point ClampToRect(Point p, Rect r) =>
        new(Math.Clamp(p.X, r.Left, Math.Max(r.Left, r.Right)), Math.Clamp(p.Y, r.Top, Math.Max(r.Top, r.Bottom)));

    private static Rect MakeRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor))
                return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    #endregion

    #region Button & Keyboard Handlers

    private void RectToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Rectangle);
    private void ArrowToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Arrow);
    private void MosaicToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Mosaic);
    private void TextToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Text);
    private void UndoBtn_Click(object sender, RoutedEventArgs e) => UndoLastAnnotation();
    private void CopyBtn_Click(object sender, RoutedEventArgs e) => CopyCurrentSelectionToClipboard();
    private void SaveContinueBtn_Click(object sender, RoutedEventArgs e) => SaveCurrentSelection(closeAfterSave: false);
    private void SaveFinishBtn_Click(object sender, RoutedEventArgs e) => SaveCurrentSelection(closeAfterSave: true);
    private void CancelSelectionBtn_Click(object sender, RoutedEventArgs e) => ClearSelectionAndAnnotations();
    private void FinishButton_Click(object sender, RoutedEventArgs e) => _ = FinishAndCloseAsync();

    private void RapidModeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _rapidContinuousMode = !_rapidContinuousMode;
        UpdateHudCaption();
        if (_rapidContinuousMode && _hasSelection && _annotations.Count == 0)
            SaveCurrentSelection(closeAfterSave: false);
    }

    private void InlineTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineTextIfOpen();
            Focus();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineText();
        }
    }

    private void InlineTextBox_LostFocus(object sender, RoutedEventArgs e) => CommitInlineTextIfOpen();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Let InlineTextBox handle its own typing & IME freely
        if (InlineTextBox.Visibility == Visibility.Visible && InlineTextBox.IsKeyboardFocusWithin)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (ctrl && e.Key == Key.Z)
        {
            e.Handled = true;
            UndoLastAnnotation();
            return;
        }

        if (ctrl && e.Key == Key.C && _hasSelection)
        {
            e.Handled = true;
            CopyCurrentSelectionToClipboard();
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                HandleStepBackOrClose();
                break;

            case Key.Enter:
                e.Handled = true;
                if (_hasSelection)
                    SaveCurrentSelection(closeAfterSave: true);
                else
                    _ = FinishAndCloseAsync();
                break;

            case Key.R when _hasSelection && !ctrl:
            case Key.D1 when _hasSelection && !ctrl:
                e.Handled = true;
                SelectTool(CaptureAnnotationTool.Rectangle);
                break;

            case Key.A when _hasSelection && !ctrl:
            case Key.D2 when _hasSelection && !ctrl:
                e.Handled = true;
                SelectTool(CaptureAnnotationTool.Arrow);
                break;

            case Key.M when _hasSelection && !ctrl:
            case Key.D3 when _hasSelection && !ctrl:
                e.Handled = true;
                SelectTool(CaptureAnnotationTool.Mosaic);
                break;

            case Key.T when _hasSelection && !ctrl:
            case Key.D4 when _hasSelection && !ctrl:
                e.Handled = true;
                SelectTool(CaptureAnnotationTool.Text);
                break;
        }
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        ClearCommittedAnnotationVisuals();
        _annotations.Clear();
        CancelPendingDrag();
        SelectionImage.Source = null;
        FrozenScreenImage.Source = null;
        _desktopSnapshot = null;
        CaptureAnnotationRenderer.ScheduleDeferredLohCleanup();
    }

    #endregion
}
