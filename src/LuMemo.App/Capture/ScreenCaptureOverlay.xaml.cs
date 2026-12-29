using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LuMemo.App.Win32;

namespace LuMemo.App.Capture;

/// <summary>
/// High-FPS opaque Win32 BitBlt + 4-rectangle dim mask region and continuous multi-screenshot overlay.
/// Avoids AllowsTransparency and CombinedGeometry so dragging stays silky smooth even in SoftwareOnly mode.
/// </summary>
public partial class ScreenCaptureOverlay : Window
{
    private readonly Func<byte[], string> _onRegionCaptured;
    private BitmapSource? _desktopSnapshot;
    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    private bool _isDragging;
    private Point _dragStartDip;
    private int _capturedCount;

    public ScreenCaptureOverlay(Func<byte[], string> onRegionCaptured)
    {
        _onRegionCaptured = onRegionCaptured;
        InitializeComponent();

        CaptureFullVirtualScreenNative();
        Loaded += OnOverlayLoaded;
        Closed += OnOverlayClosed;
    }

    public int CapturedCount => _capturedCount;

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
            FrozenScreenImage.Source = source;
        }
        finally
        {
            NativeMethods.SelectObject(memDc, oldObj);
            NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            _dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            _dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        UpdateFourRectDimMask(Rect.Empty);

        double primaryCenterDip = (SystemParameters.PrimaryScreenWidth / 2.0) - Left;
        TopHud.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(TopHud, Math.Max(20, primaryCenterDip - (TopHud.DesiredSize.Width / 2.0)));
        Canvas.SetTop(TopHud, Math.Max(18, -Top + 20));

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeMethods.SetForegroundWindow(hwnd);
        Activate();
        Focus();
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && IsDescendantOf(fe, TopHud))
            return;

        _isDragging = true;
        _dragStartDip = e.GetPosition(OverlayCanvas);
        RootGrid.CaptureMouse();

        SelectionBorder.Visibility = Visibility.Visible;
        DimensionBadge.Visibility = Visibility.Visible;
        UpdateSelectionVisual(_dragStartDip, _dragStartDip);
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
            return;

        UpdateSelectionVisual(_dragStartDip, e.GetPosition(OverlayCanvas));
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        RootGrid.ReleaseMouseCapture();

        var rectDip = MakeRect(_dragStartDip, e.GetPosition(OverlayCanvas));
        SelectionBorder.Visibility = Visibility.Collapsed;
        DimensionBadge.Visibility = Visibility.Collapsed;
        UpdateFourRectDimMask(Rect.Empty);

        if (rectDip.Width < 8 || rectDip.Height < 8 || _desktopSnapshot == null)
            return;

        int cropX = Math.Clamp((int)Math.Round(rectDip.X * _dpiScaleX), 0, _desktopSnapshot.PixelWidth - 1);
        int cropY = Math.Clamp((int)Math.Round(rectDip.Y * _dpiScaleY), 0, _desktopSnapshot.PixelHeight - 1);
        int cropW = Math.Clamp((int)Math.Round(rectDip.Width * _dpiScaleX), 1, _desktopSnapshot.PixelWidth - cropX);
        int cropH = Math.Clamp((int)Math.Round(rectDip.Height * _dpiScaleY), 1, _desktopSnapshot.PixelHeight - cropY);

        var cropped = new CroppedBitmap(_desktopSnapshot, new Int32Rect(cropX, cropY, cropW, cropH));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(cropped));
        using var ms = new MemoryStream();
        encoder.Save(ms);

        _onRegionCaptured(ms.ToArray());
        _capturedCount++;

        CaptureCountText.Text = $"连续截图模式 · 已存入图片栏 {_capturedCount} 张";
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            RootGrid.ReleaseMouseCapture();
            SelectionBorder.Visibility = Visibility.Collapsed;
            DimensionBadge.Visibility = Visibility.Collapsed;
            UpdateFourRectDimMask(Rect.Empty);
            return;
        }

        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Enter)
        {
            e.Handled = true;
            Close();
        }
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateSelectionVisual(Point start, Point end)
    {
        var rect = MakeRect(start, end);
        Canvas.SetLeft(SelectionBorder, rect.X);
        Canvas.SetTop(SelectionBorder, rect.Y);
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;

        int pxW = (int)Math.Round(rect.Width * _dpiScaleX);
        int pxH = (int)Math.Round(rect.Height * _dpiScaleY);
        DimensionText.Text = $"{pxW} × {pxH}";
        Canvas.SetLeft(DimensionBadge, rect.X);
        Canvas.SetTop(DimensionBadge, Math.Max(4, rect.Y - 28));

        UpdateFourRectDimMask(rect);
    }

    private void UpdateFourRectDimMask(Rect hole)
    {
        double totalW = ActualWidth > 0 ? ActualWidth : Width;
        double totalH = ActualHeight > 0 ? ActualHeight : Height;

        if (hole.IsEmpty || hole.Width <= 0 || hole.Height <= 0)
        {
            SetRect(TopDim, 0, 0, totalW, totalH);
            SetRect(BottomDim, 0, 0, 0, 0);
            SetRect(LeftDim, 0, 0, 0, 0);
            SetRect(RightDim, 0, 0, 0, 0);
            return;
        }

        double x = Math.Clamp(hole.X, 0, totalW);
        double y = Math.Clamp(hole.Y, 0, totalH);
        double right = Math.Clamp(hole.Right, x, totalW);
        double bottom = Math.Clamp(hole.Bottom, y, totalH);
        double h = bottom - y;

        SetRect(TopDim, 0, 0, totalW, y);
        SetRect(BottomDim, 0, bottom, totalW, Math.Max(0, totalH - bottom));
        SetRect(LeftDim, 0, y, x, h);
        SetRect(RightDim, right, y, Math.Max(0, totalW - right), h);
    }

    private static void SetRect(Rectangle r, double left, double top, double width, double height)
    {
        Canvas.SetLeft(r, left);
        Canvas.SetTop(r, top);
        r.Width = Math.Max(0, width);
        r.Height = Math.Max(0, height);
    }

    private static Rect MakeRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        FrozenScreenImage.Source = null;
        _desktopSnapshot = null;
        GC.Collect(0, GCCollectionMode.Optimized);
    }
}
