using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LuMemo.App.Capture;
using LuMemo.App.Win32;

namespace LuMemo.App.Views;

/// <summary>
/// Independent floating pinned-to-screen image window with Phase 2.5 secondary annotation support.
/// Reuses CaptureAnnotationRenderer (Rectangle, Arrow, real pixel-block Mosaic, Chinese-IME Text):
/// saving bakes new marks permanently onto the image file and notifies open notes to refresh thumbnails.
/// </summary>
public partial class PinnedImageWindow : Window
{
    private static readonly (string Name, Color Color)[] Palette =
    [
        ("红", (Color)ColorConverter.ConvertFromString("#EF4444")),
        ("橙", (Color)ColorConverter.ConvertFromString("#F59E0B")),
        ("绿", (Color)ColorConverter.ConvertFromString("#22C55E")),
        ("蓝", (Color)ColorConverter.ConvertFromString("#3B82F6")),
        ("白", (Color)ColorConverter.ConvertFromString("#FFFFFF")),
        ("黑", (Color)ColorConverter.ConvertFromString("#0F172A"))
    ];

    private static readonly (string Label, double StrokeDip, double FontDip, int MosaicDip)[] SizePresets =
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
    private static readonly SolidColorBrush AnnotatingBorderBrush = FreezeBrush(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush IdleBorderBrush = FreezeBrush(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush MosaicGuideFill = FreezeBrush(Color.FromArgb(65, 56, 189, 248));
    private static readonly SolidColorBrush DarkTextInputBg = FreezeBrush(Color.FromArgb(190, 15, 23, 42));
    private static readonly SolidColorBrush LightTextInputBg = FreezeBrush(Color.FromArgb(204, 255, 255, 255));
    private static readonly SolidColorBrush[] PaletteBrushes = Palette.Select(p => FreezeBrush(p.Color)).ToArray();

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private string _imageFullPath;
    private readonly string _label;
    private readonly Action<string>? _onImageSaved;
    private readonly List<CaptureAnnotation> _annotations = [];
    private readonly List<(Canvas Layer, UIElement[] Visuals)> _annotationVisuals = [];
    private readonly List<Border> _swatchBorders = [];
    private readonly List<(Button Btn, Ellipse Dot)> _sizeButtons = [];

    private BitmapSource? _sourceBitmap;
    private double _aspectRatio;

    private bool _isAnnotating;
    private bool _isSaving;
    private CaptureAnnotationTool _activeTool = CaptureAnnotationTool.None;
    private int _activeColorIndex;
    private Color _activeColor = Palette[0].Color;
    private int _activeSizeIndex = 1;

    private bool _isDrawing;
    private Point _dragStartDip;
    private Rectangle? _liveRectShape;
    private System.Windows.Shapes.Path? _liveArrowShape;
    private Rectangle? _liveMosaicGuide;
    private Point _pendingTextPosDip;
    private bool _committingText;

    public PinnedImageWindow(
        string imageFullPath,
        string label,
        double initialWidth,
        double initialHeight,
        Point? spawnTopLeft = null,
        Action<string>? onImageSaved = null)
    {
        _imageFullPath = imageFullPath;
        _label = label;
        _onImageSaved = onImageSaved;
        InitializeComponent();

        _sourceBitmap = LoadBitmapFromDiskNoLock(imageFullPath);
        PinnedImageView.Source = _sourceBitmap;
        LabelText.Text = $"📌 {label} · 滚轮/底角缩放 · 双击原图";

        _aspectRatio = _sourceBitmap.PixelHeight > 0
            ? (double)_sourceBitmap.PixelWidth / _sourceBitmap.PixelHeight
            : Math.Max(0.2, initialWidth / Math.Max(1, initialHeight));

        double w = Math.Max(100, Math.Round(initialWidth + 3));
        double h = Math.Max(64, Math.Round((w - 3) / _aspectRatio + 3));
        Width = w;
        Height = h;

        var wa = SystemParameters.WorkArea;
        if (spawnTopLeft.HasValue)
        {
            Left = Math.Clamp(spawnTopLeft.Value.X, wa.Left + 12, Math.Max(wa.Left + 12, wa.Right - Width - 12));
            Top = Math.Clamp(spawnTopLeft.Value.Y, wa.Top + 12, Math.Max(wa.Top + 12, wa.Bottom - Height - 12));
        }
        else
        {
            Left = wa.Left + (wa.Width - Width) / 2.0;
            Top = wa.Top + (wa.Height - Height) / 2.0;
        }

        BuildToolbarSwatchesAndSizes();
        UpdateToolVisuals();
        UpdateUndoButtonState();

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);
        Closed += (_, _) =>
        {
            AnnotationPopup.IsOpen = false;
            ClearCommittedAnnotationVisuals();
            _annotations.Clear();
            PinnedImageView.Source = null;
            _sourceBitmap = null;
            CaptureAnnotationRenderer.ScheduleDeferredLohCleanup();
        };
    }

    public string ImageFullPath => _imageFullPath;

    /// <summary>
    /// Updates the backing file path when the owning note or project directory is renamed/relocated,
    /// so subsequent secondary annotation saves write directly to the moved asset location.
    /// </summary>
    public void RemapImagePath(string newFullPath)
    {
        if (string.IsNullOrWhiteSpace(newFullPath))
            return;
        _imageFullPath = System.IO.Path.GetFullPath(newFullPath);
    }

    public void ReloadImageFromDisk()
    {
        if (_isAnnotating || !File.Exists(_imageFullPath))
            return;
        try
        {
            _sourceBitmap = LoadBitmapFromDiskNoLock(_imageFullPath);
            PinnedImageView.Source = _sourceBitmap;
        }
        catch { }
    }

    private static BitmapSource LoadBitmapFromDiskNoLock(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = fs;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    #region Annotation Mode Lifecycle & Toolbar

    private void EnterAnnotationMode(CaptureAnnotationTool initialTool = CaptureAnnotationTool.Rectangle)
    {
        _isAnnotating = true;
        _activeTool = initialTool;
        HoverOverlay.Visibility = Visibility.Collapsed;
        ImageBorder.BorderBrush = AnnotatingBorderBrush;
        AnnotationPopup.IsOpen = true;
        UpdateToolVisuals();
        UpdateStageCursor();
        UpdateUndoButtonState();
        Activate();
    }

    private void ExitAnnotationMode(bool discardSessionAnnotations)
    {
        CancelInlineText();
        ClearLivePreviewShapes();
        _isDrawing = false;
        if (StageGrid.IsMouseCaptured)
            StageGrid.ReleaseMouseCapture();

        if (discardSessionAnnotations)
        {
            _annotations.Clear();
            ClearCommittedAnnotationVisuals();
        }

        _isAnnotating = false;
        _activeTool = CaptureAnnotationTool.None;
        AnnotationPopup.IsOpen = false;
        ImageBorder.BorderBrush = IdleBorderBrush;
        UpdateToolVisuals();
        UpdateStageCursor();
        UpdateUndoButtonState();
    }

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
                    Width = 19,
                    Height = 19,
                    CornerRadius = new CornerRadius(9.5),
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
                    Width = 22,
                    Height = 24,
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
        UpdateToolVisuals();
        UpdateStageCursor();
    }

    private void UpdateToolVisuals()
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

    private void UpdateStageCursor()
    {
        if (!_isAnnotating)
        {
            StageGrid.Cursor = Cursors.Arrow;
            return;
        }

        StageGrid.Cursor = _activeTool switch
        {
            CaptureAnnotationTool.Text => Cursors.IBeam,
            CaptureAnnotationTool.Rectangle or CaptureAnnotationTool.Arrow or CaptureAnnotationTool.Mosaic => Cursors.Cross,
            _ => Cursors.SizeAll
        };
    }

    private void NudgePopupPosition()
    {
        if (!AnnotationPopup.IsOpen)
            return;
        double offset = AnnotationPopup.HorizontalOffset;
        AnnotationPopup.HorizontalOffset = offset + 0.1;
        AnnotationPopup.HorizontalOffset = offset;
    }

    private (double StageW, double StageH, double ScaleX, double ScaleY) GetStageToPixelMetrics()
    {
        double sw = Math.Max(1, StageGrid.ActualWidth);
        double sh = Math.Max(1, StageGrid.ActualHeight);
        if (_sourceBitmap == null)
            return (sw, sh, 1.0, 1.0);
        return (sw, sh, _sourceBitmap.PixelWidth / sw, _sourceBitmap.PixelHeight / sh);
    }

    #endregion

    #region Stage Pointer Handling & Drawing

    private void StageGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsDescendantOf(dep, InlineTextBox))
            return;

        if (!_isAnnotating)
        {
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                OpenInDefaultPhotos();
                return;
            }
            DragMove();
            return;
        }

        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineTextIfOpen();
            if (_activeTool != CaptureAnnotationTool.Text)
                return;
        }

        if (_activeTool == CaptureAnnotationTool.None)
        {
            DragMove();
            return;
        }

        var pt = ClampToStage(e.GetPosition(StageGrid));
        if (_activeTool == CaptureAnnotationTool.Text)
        {
            BeginInlineTextAt(pt);
            return;
        }

        BeginAnnotationStroke(pt);
    }

    private void StageGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDrawing)
            return;

        UpdateAnnotationStrokePreview(ClampToStage(e.GetPosition(StageGrid)));
    }

    private void StageGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing)
            return;

        _isDrawing = false;
        if (StageGrid.IsMouseCaptured)
            StageGrid.ReleaseMouseCapture();

        CommitAnnotationStroke(ClampToStage(e.GetPosition(StageGrid)));
    }

    private void StageGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isAnnotating)
        {
            if (InlineTextBox.Visibility == Visibility.Visible)
            {
                CancelInlineText();
                return;
            }
            if (_isDrawing)
            {
                _isDrawing = false;
                if (StageGrid.IsMouseCaptured) StageGrid.ReleaseMouseCapture();
                ClearLivePreviewShapes();
                return;
            }
        }

        var menu = new ContextMenu();
        if (!_isAnnotating)
        {
            var editItem = new MenuItem { Header = "✎ 二次标注（矩形 / 箭头 / 马赛克 / 文字）" };
            editItem.Click += (_, _) => EnterAnnotationMode();
            menu.Items.Add(editItem);
            menu.Items.Add(new Separator());
        }
        else
        {
            var saveItem = new MenuItem { Header = "✓ 保存标注并退出编辑" };
            saveItem.Click += (_, _) => SaveAnnotationsAndExit();
            var cancelItem = new MenuItem { Header = "放弃本次标注" };
            cancelItem.Click += (_, _) => ExitAnnotationMode(discardSessionAnnotations: true);
            menu.Items.Add(saveItem);
            menu.Items.Add(cancelItem);
            menu.Items.Add(new Separator());
        }

        var copyItem = new MenuItem { Header = "复制图片到剪贴板 (Ctrl+C)" };
        copyItem.Click += (_, _) => CopyCurrentImageToClipboard();
        var openItem = new MenuItem { Header = "用 Windows 默认照片查看器打开原图" };
        openItem.Click += (_, _) => OpenInDefaultPhotos();
        var closeItem = new MenuItem { Header = "关闭此贴图 (Esc)" };
        closeItem.Click += (_, _) => Close();

        menu.Items.Add(copyItem);
        menu.Items.Add(openItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeItem);
        menu.IsOpen = true;
    }

    private void BeginAnnotationStroke(Point startDip)
    {
        _isDrawing = true;
        _dragStartDip = startDip;
        StageGrid.CaptureMouse();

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
                    Stroke = AnnotatingBorderBrush,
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
                if ((_dragStartDip - endDip).Length >= 6)
                    added = new ArrowAnnotation(_dragStartDip, endDip, _activeColor, preset.StrokeDip);
                break;
            }
            case CaptureAnnotationTool.Mosaic:
            {
                var r = ExpandThinMosaicRect(MakeRect(_dragStartDip, endDip));
                if (r.Width >= 6 && r.Height >= 6)
                {
                    var (_, _, scaleX, _) = GetStageToPixelMetrics();
                    int blockPx = Math.Clamp((int)Math.Round(preset.MosaicDip * scaleX), 6, 48);
                    added = new MosaicAnnotation(r, blockPx);
                }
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

    private void ClearLivePreviewShapes()
    {
        if (_liveRectShape != null) { AnnotationCanvas.Children.Remove(_liveRectShape); _liveRectShape = null; }
        if (_liveArrowShape != null) { AnnotationCanvas.Children.Remove(_liveArrowShape); _liveArrowShape = null; }
        if (_liveMosaicGuide != null) { AnnotationCanvas.Children.Remove(_liveMosaicGuide); _liveMosaicGuide = null; }
    }

    private void BeginInlineTextAt(Point pt)
    {
        CommitInlineTextIfOpen();
        InlineTextBox.Text = "";
        SyncInlineTextStyle();

        double maxX = Math.Max(2, StageGrid.ActualWidth - 88);
        double maxY = Math.Max(2, StageGrid.ActualHeight - 28);
        double x = Math.Clamp(pt.X, 2, maxX);
        double y = Math.Clamp(pt.Y - 10, 2, maxY);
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
    }

    /// <summary>
    /// Incrementally renders and attaches visuals for a single newly committed annotation
    /// without clearing or recomputing any existing mosaic slices or vector shapes.
    /// </summary>
    private void AppendAnnotationVisual(CaptureAnnotation ann)
    {
        var (_, _, scaleX, scaleY) = GetStageToPixelMetrics();

        switch (ann)
        {
            case MosaicAnnotation m when _sourceBitmap != null:
            {
                var (bmp, snappedDip) = CaptureAnnotationRenderer.CreateLiveMosaicPreview(
                    _sourceBitmap, m.BoundsDip, scaleX, scaleY, m.BlockSizePx);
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

    #region Bake & Save Atomically + Clipboard Copy

    private BitmapSource? RenderCurrentStateBitmap()
    {
        CommitInlineTextIfOpen();
        if (_sourceBitmap == null)
            return null;
        if (_annotations.Count == 0)
            return _sourceBitmap;

        var (sw, sh, scaleX, scaleY) = GetStageToPixelMetrics();
        return CaptureAnnotationRenderer.RenderAnnotatedCrop(
            _sourceBitmap,
            new Rect(0, 0, sw, sh),
            scaleX,
            scaleY,
            _annotations);
    }

    private async void SaveAnnotationsAndExit()
    {
        if (_isSaving)
            return;

        CommitInlineTextIfOpen();
        if (_annotations.Count == 0)
        {
            ExitAnnotationMode(discardSessionAnnotations: true);
            return;
        }

        _isSaving = true;
        SaveAnnotationsBtn.IsEnabled = false;
        SaveAnnotationsBtn.Content = "保存中...";

        try
        {
            var baked = RenderCurrentStateBitmap();
            if (baked == null)
                return;

            string targetPath = _imageFullPath;
            await Task.Run(() =>
            {
                byte[] pngBytes = CaptureAnnotationRenderer.EncodePng(baked);
                string tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tmpPath, pngBytes);
                if (File.Exists(targetPath))
                    File.Replace(tmpPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(tmpPath, targetPath);
            });

            // Treat newly saved marks permanently as normal image pixels (no cross-session undo required)
            _sourceBitmap = baked;
            PinnedImageView.Source = baked;

            ExitAnnotationMode(discardSessionAnnotations: true);
            _onImageSaved?.Invoke(_imageFullPath);
            CaptureAnnotationRenderer.ScheduleDeferredLohCleanup();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存图片标注失败：{ex.Message}", "Lu-memo", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isSaving = false;
            SaveAnnotationsBtn.IsEnabled = true;
            SaveAnnotationsBtn.Content = "✓ 保存";
        }
    }

    private void CopyCurrentImageToClipboard()
    {
        var bmp = RenderCurrentStateBitmap();
        if (bmp != null)
            Clipboard.SetImage(bmp);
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

    #endregion

    #region Hover, Resize, Wheel Zoom & Shortcuts

    private void RootGrid_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isAnnotating)
            HoverOverlay.Visibility = Visibility.Visible;
    }

    private void RootGrid_MouseLeave(object sender, MouseEventArgs e) => HoverOverlay.Visibility = Visibility.Collapsed;

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Keep stage coordinates rock-steady while unsaved annotations are drawn on top
        if (_isAnnotating && _annotations.Count > 0)
            return;

        double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW * factor, 90, SystemParameters.VirtualScreenWidth * 0.85);
        double newH = Math.Clamp((newW - 3) / _aspectRatio + 3, 56, SystemParameters.VirtualScreenHeight * 0.85);
        newW = (newH - 3) * _aspectRatio + 3;

        Left -= (newW - curW) / 2.0;
        Top -= (newH - ActualHeight) / 2.0;
        Width = newW;
        Height = newH;
    }

    private void BottomRightThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isAnnotating) return;
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW + e.HorizontalChange, 90, SystemParameters.VirtualScreenWidth * 0.9);
        double newH = Math.Max(56, (newW - 3) / _aspectRatio + 3);
        Width = newW;
        Height = newH;
    }

    private void BottomLeftThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isAnnotating) return;
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW - e.HorizontalChange, 90, SystemParameters.VirtualScreenWidth * 0.9);
        double deltaW = newW - curW;
        Left -= deltaW;
        Width = newW;
        Height = Math.Max(56, (newW - 3) / _aspectRatio + 3);
    }

    private void Window_LocationChanged(object? sender, EventArgs e) => NudgePopupPosition();
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => NudgePopupPosition();

    private void EditAnnotateButton_Click(object sender, RoutedEventArgs e) => EnterAnnotationMode();
    private void RectToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Rectangle);
    private void ArrowToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Arrow);
    private void MosaicToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Mosaic);
    private void TextToolBtn_Click(object sender, RoutedEventArgs e) => SelectTool(CaptureAnnotationTool.Text);
    private void UndoBtn_Click(object sender, RoutedEventArgs e) => UndoLastAnnotation();
    private void CopyBtn_Click(object sender, RoutedEventArgs e) => CopyCurrentImageToClipboard();
    private void SaveAnnotationsBtn_Click(object sender, RoutedEventArgs e) => SaveAnnotationsAndExit();
    private void CancelAnnotationsBtn_Click(object sender, RoutedEventArgs e) => ExitAnnotationMode(discardSessionAnnotations: true);
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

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
        if (InlineTextBox.Visibility == Visibility.Visible && InlineTextBox.IsKeyboardFocusWithin)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (ctrl && e.Key == Key.C)
        {
            e.Handled = true;
            CopyCurrentImageToClipboard();
            return;
        }

        if (_isAnnotating)
        {
            if (ctrl && e.Key == Key.Z)
            {
                e.Handled = true;
                UndoLastAnnotation();
                return;
            }

            switch (e.Key)
            {
                case Key.Enter:
                    e.Handled = true;
                    SaveAnnotationsAndExit();
                    return;
                case Key.Escape:
                    e.Handled = true;
                    if (InlineTextBox.Visibility == Visibility.Visible)
                        CancelInlineText();
                    else
                        ExitAnnotationMode(discardSessionAnnotations: true);
                    return;
                case Key.R when !ctrl: e.Handled = true; SelectTool(CaptureAnnotationTool.Rectangle); return;
                case Key.A when !ctrl: e.Handled = true; SelectTool(CaptureAnnotationTool.Arrow); return;
                case Key.M when !ctrl: e.Handled = true; SelectTool(CaptureAnnotationTool.Mosaic); return;
                case Key.T when !ctrl: e.Handled = true; SelectTool(CaptureAnnotationTool.Text); return;
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (!ctrl)
        {
            switch (e.Key)
            {
                case Key.R: e.Handled = true; EnterAnnotationMode(CaptureAnnotationTool.Rectangle); break;
                case Key.A: e.Handled = true; EnterAnnotationMode(CaptureAnnotationTool.Arrow); break;
                case Key.M: e.Handled = true; EnterAnnotationMode(CaptureAnnotationTool.Mosaic); break;
                case Key.T: e.Handled = true; EnterAnnotationMode(CaptureAnnotationTool.Text); break;
            }
        }
    }

    private void OpenInDefaultPhotos()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _imageFullPath, UseShellExecute = true });
        }
        catch { }
    }

    private Point ClampToStage(Point p) =>
        new(Math.Clamp(p.X, 0, Math.Max(0, StageGrid.ActualWidth)), Math.Clamp(p.Y, 0, Math.Max(0, StageGrid.ActualHeight)));

    private static Rect ExpandThinMosaicRect(Rect r)
    {
        if (r.Width >= 14 && r.Height < 14)
        {
            double cy = r.Y + (r.Height / 2.0);
            return new Rect(r.X, Math.Max(0, cy - 8), r.Width, 16);
        }
        return r;
    }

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
}
