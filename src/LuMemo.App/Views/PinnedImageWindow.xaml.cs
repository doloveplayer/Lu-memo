using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using LuMemo.App.Win32;

namespace LuMemo.App.Views;

/// <summary>
/// Independent floating pinned-to-screen image window.
/// Spawns at the exact visual size of the gallery card and remains completely decoupled
/// from subsequent note zoom or window resizes. Supports drag-move, wheel zoom, corner resize,
/// double-click to open Windows default Photos viewer, and independent close.
/// </summary>
public partial class PinnedImageWindow : Window
{
    private readonly string _imageFullPath;
    private readonly double _aspectRatio;

    public PinnedImageWindow(string imageFullPath, string label, double initialWidth, double initialHeight, Point? spawnTopLeft = null)
    {
        _imageFullPath = imageFullPath;
        InitializeComponent();

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(imageFullPath);
        bmp.EndInit();
        bmp.Freeze();

        PinnedImageView.Source = bmp;
        LabelText.Text = $"📌 {label} · 滚轮/底角缩放 · 双击原图";

        _aspectRatio = bmp.PixelHeight > 0 ? (double)bmp.PixelWidth / bmp.PixelHeight : Math.Max(0.2, initialWidth / Math.Max(1, initialHeight));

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

        SourceInitialized += (_, _) => NativeMethods.ApplyToolWindowStyle(this, noActivate: false);
        Closed += (_, _) =>
        {
            PinnedImageView.Source = null;
            GC.Collect(0, GCCollectionMode.Optimized);
        };
    }

    private void RootGrid_MouseEnter(object sender, MouseEventArgs e) => HoverOverlay.Visibility = Visibility.Visible;

    private void RootGrid_MouseLeave(object sender, MouseEventArgs e) => HoverOverlay.Visibility = Visibility.Collapsed;

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Thumb)
            return;

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            OpenInDefaultPhotos();
            return;
        }

        DragMove();
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "用 Windows 默认照片查看器打开原图" };
        openItem.Click += (_, _) => OpenInDefaultPhotos();
        var closeItem = new MenuItem { Header = "关闭此贴图 (Esc)" };
        closeItem.Click += (_, _) => Close();
        menu.Items.Add(openItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeItem);
        menu.IsOpen = true;
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.1 : (1.0 / 1.1);
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW * factor, 90, SystemParameters.VirtualScreenWidth * 0.85);
        double newH = Math.Clamp((newW - 3) / _aspectRatio + 3, 56, SystemParameters.VirtualScreenHeight * 0.85);
        newW = (newH - 3) * _aspectRatio + 3;

        // Keep center roughly stable while wheel-zooming
        Left -= (newW - curW) / 2.0;
        Top -= (newH - ActualHeight) / 2.0;
        Width = newW;
        Height = newH;
    }

    private void BottomRightThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW + e.HorizontalChange, 90, SystemParameters.VirtualScreenWidth * 0.9);
        double newH = Math.Max(56, (newW - 3) / _aspectRatio + 3);
        Width = newW;
        Height = newH;
    }

    private void BottomLeftThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double curW = double.IsNaN(Width) ? ActualWidth : Width;
        double newW = Math.Clamp(curW - e.HorizontalChange, 90, SystemParameters.VirtualScreenWidth * 0.9);
        double deltaW = newW - curW;
        Left -= deltaW;
        Width = newW;
        Height = Math.Max(56, (newW - 3) / _aspectRatio + 3);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Close();
    }

    private void OpenInDefaultPhotos()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _imageFullPath, UseShellExecute = true });
        }
        catch { }
    }
}
