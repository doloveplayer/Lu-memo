using System.Globalization;
using System.IO;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LuMemo.Core.Imaging;

namespace LuMemo.App.Capture;

public enum CaptureAnnotationTool
{
    None,
    Rectangle,
    Arrow,
    Mosaic,
    Text
}

public abstract record CaptureAnnotation;

public sealed record RectAnnotation(Rect BoundsDip, Color StrokeColor, double ThicknessDip) : CaptureAnnotation;

public sealed record ArrowAnnotation(Point StartDip, Point EndDip, Color FillColor, double ThicknessDip) : CaptureAnnotation;

public sealed record MosaicAnnotation(Rect BoundsDip, int BlockSizePx) : CaptureAnnotation;

public sealed record TextAnnotation(Point PositionDip, string Text, Color ForegroundColor, double FontSizeDip) : CaptureAnnotation;

/// <summary>
/// High-DPI vector + real pixel-block mosaic renderer shared between the live capture preview
/// and final PNG / clipboard export (zero external dependencies, sub-pixel exact alignment).
/// </summary>
public static class CaptureAnnotationRenderer
{
    private static readonly Typeface AnnotationTypeface = new(
        new FontFamily("Microsoft YaHei UI, Segoe UI"),
        FontStyles.Normal,
        FontWeights.SemiBold,
        FontStretches.Normal);

    private static int _lohCleanupVersion;

    /// <summary>
    /// Schedules a debounced, non-blocking Gen 2 / LOH compaction after large desktop or pinned
    /// bitmaps are released so working set returns to baseline without blocking the UI thread.
    /// </summary>
    public static void ScheduleDeferredLohCleanup(int delayMs = 600)
    {
        int version = Interlocked.Increment(ref _lohCleanupVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            if (Volatile.Read(ref _lohCleanupVersion) != version)
                return;

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        });
    }

    /// <summary>
    /// Builds a crisp 7-point tapered filled arrow geometry from <paramref name="start"/> to <paramref name="end"/>.
    /// </summary>
    public static StreamGeometry BuildArrowGeometry(Point start, Point end, double thickness)
    {
        var geom = new StreamGeometry();
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 4)
        {
            geom.Freeze();
            return geom;
        }

        double ux = dx / len;
        double uy = dy / len;
        double px = -uy;
        double py = ux;

        double headLen = Math.Min(Math.Max(12.0, thickness * 4.8), Math.Min(30.0, len * 0.62));
        double headHalfW = headLen * 0.46;
        double neckHalfW = Math.Min(Math.Max(1.2, thickness * 0.62), headHalfW * 0.75);
        double tailHalfW = Math.Min(Math.Max(0.6, thickness * 0.24), neckHalfW * 0.8);

        Point neck = new(end.X - ux * headLen, end.Y - uy * headLen);

        Point p1 = new(start.X + px * tailHalfW, start.Y + py * tailHalfW);
        Point p2 = new(neck.X + px * neckHalfW, neck.Y + py * neckHalfW);
        Point p3 = new(neck.X + px * headHalfW, neck.Y + py * headHalfW);
        Point p4 = end;
        Point p5 = new(neck.X - px * headHalfW, neck.Y - py * headHalfW);
        Point p6 = new(neck.X - px * neckHalfW, neck.Y - py * neckHalfW);
        Point p7 = new(start.X - px * tailHalfW, start.Y - py * tailHalfW);

        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(p1, isFilled: true, isClosed: true);
            ctx.PolyLineTo([p2, p3, p4, p5, p6, p7], isStroked: false, isSmoothJoin: false);
        }

        geom.Freeze();
        return geom;
    }

    /// <summary>
    /// Generates a lightweight live pixelated BitmapSource slice for a single MosaicAnnotation
    /// directly from the frozen desktop snapshot.
    /// </summary>
    public static (BitmapSource? Bitmap, Rect SnappedDip) CreateLiveMosaicPreview(
        BitmapSource desktopSnapshot,
        Rect boundsDip,
        double dpiScaleX,
        double dpiScaleY,
        int blockSizePx)
    {
        int x = Math.Clamp((int)Math.Floor(boundsDip.X * dpiScaleX), 0, Math.Max(0, desktopSnapshot.PixelWidth - 1));
        int y = Math.Clamp((int)Math.Floor(boundsDip.Y * dpiScaleY), 0, Math.Max(0, desktopSnapshot.PixelHeight - 1));
        int w = Math.Clamp((int)Math.Ceiling(boundsDip.Width * dpiScaleX), 1, Math.Max(1, desktopSnapshot.PixelWidth - x));
        int h = Math.Clamp((int)Math.Ceiling(boundsDip.Height * dpiScaleY), 1, Math.Max(1, desktopSnapshot.PixelHeight - y));

        if (w <= 0 || h <= 0)
            return (null, Rect.Empty);

        var slice = CopyRegionAsBgra32(desktopSnapshot, new Int32Rect(x, y, w, h), out int stride);
        MosaicPixelator.ApplyMosaicBgra32(slice, w, h, stride, 0, 0, w, h, blockSizePx);

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, slice, stride);
        bmp.Freeze();

        var snappedDip = new Rect(x / dpiScaleX, y / dpiScaleY, w / dpiScaleX, h / dpiScaleY);
        return (bmp, snappedDip);
    }

    /// <summary>
    /// Renders the selected crop with all mosaic + vector annotations baked at native physical pixel resolution.
    /// </summary>
    public static BitmapSource RenderAnnotatedCrop(
        BitmapSource desktopSnapshot,
        Rect selectionDip,
        double dpiScaleX,
        double dpiScaleY,
        IReadOnlyList<CaptureAnnotation> annotations)
    {
        int cropX = Math.Clamp((int)Math.Round(selectionDip.X * dpiScaleX), 0, Math.Max(0, desktopSnapshot.PixelWidth - 1));
        int cropY = Math.Clamp((int)Math.Round(selectionDip.Y * dpiScaleY), 0, Math.Max(0, desktopSnapshot.PixelHeight - 1));
        int cropW = Math.Clamp((int)Math.Round(selectionDip.Width * dpiScaleX), 1, Math.Max(1, desktopSnapshot.PixelWidth - cropX));
        int cropH = Math.Clamp((int)Math.Round(selectionDip.Height * dpiScaleY), 1, Math.Max(1, desktopSnapshot.PixelHeight - cropY));

        var cropRectPx = new Int32Rect(cropX, cropY, cropW, cropH);

        // Fast path: zero annotations -> direct CroppedBitmap (zero extra allocation)
        if (annotations.Count == 0)
        {
            var direct = new CroppedBitmap(desktopSnapshot, cropRectPx);
            direct.Freeze();
            return direct;
        }

        // 1. Copy cropped region into BGRA32 buffer and apply all real pixel-block mosaics first
        byte[] pixels = CopyRegionAsBgra32(desktopSnapshot, cropRectPx, out int stride);
        bool hasVectors = false;

        foreach (var ann in annotations)
        {
            if (ann is MosaicAnnotation mosaic)
            {
                int mx = (int)Math.Floor(mosaic.BoundsDip.X * dpiScaleX) - cropX;
                int my = (int)Math.Floor(mosaic.BoundsDip.Y * dpiScaleY) - cropY;
                int mw = (int)Math.Ceiling(mosaic.BoundsDip.Width * dpiScaleX);
                int mh = (int)Math.Ceiling(mosaic.BoundsDip.Height * dpiScaleY);
                MosaicPixelator.ApplyMosaicBgra32(pixels, cropW, cropH, stride, mx, my, mw, mh, mosaic.BlockSizePx);
            }
            else
            {
                hasVectors = true;
            }
        }

        var mosaicBakedBase = BitmapSource.Create(cropW, cropH, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        mosaicBakedBase.Freeze();

        if (!hasVectors)
            return mosaicBakedBase;

        // 2. Render vector annotations (Rectangle, Arrow, Text) on top at exact native physical pixel scale
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(mosaicBakedBase, new Rect(0, 0, cropW, cropH));

            double originDipX = cropX / dpiScaleX;
            double originDipY = cropY / dpiScaleY;

            var transform = new TransformGroup();
            transform.Children.Add(new TranslateTransform(-originDipX, -originDipY));
            transform.Children.Add(new ScaleTransform(dpiScaleX, dpiScaleY));
            dc.PushTransform(transform);

            foreach (var ann in annotations)
            {
                switch (ann)
                {
                    case RectAnnotation r:
                    {
                        var pen = new Pen(new SolidColorBrush(r.StrokeColor), r.ThicknessDip)
                        {
                            LineJoin = PenLineJoin.Round
                        };
                        pen.Freeze();
                        dc.DrawRoundedRectangle(null, pen, r.BoundsDip, 2, 2);
                        break;
                    }
                    case ArrowAnnotation a:
                    {
                        var brush = new SolidColorBrush(a.FillColor);
                        brush.Freeze();
                        var geom = BuildArrowGeometry(a.StartDip, a.EndDip, a.ThicknessDip);
                        dc.DrawGeometry(brush, null, geom);
                        break;
                    }
                    case TextAnnotation t when !string.IsNullOrWhiteSpace(t.Text):
                    {
                        var brush = new SolidColorBrush(t.ForegroundColor);
                        brush.Freeze();
                        // Subtle shadow outline for legibility on both light and dark screenshots
                        var shadowColor = (t.ForegroundColor.R + t.ForegroundColor.G + t.ForegroundColor.B) > 480
                            ? Color.FromArgb(180, 15, 23, 42)
                            : Color.FromArgb(160, 255, 255, 255);
                        var shadowBrush = new SolidColorBrush(shadowColor);
                        shadowBrush.Freeze();

                        var shadowText = new FormattedText(
                            t.Text,
                            CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight,
                            AnnotationTypeface,
                            t.FontSizeDip,
                            shadowBrush,
                            dpiScaleX);
                        var mainText = new FormattedText(
                            t.Text,
                            CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight,
                            AnnotationTypeface,
                            t.FontSizeDip,
                            brush,
                            dpiScaleX);

                        dc.DrawText(shadowText, new Point(t.PositionDip.X + 1, t.PositionDip.Y + 1));
                        dc.DrawText(mainText, t.PositionDip);
                        break;
                    }
                }
            }

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(cropW, cropH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    public static byte[] EncodePng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] CopyRegionAsBgra32(BitmapSource source, Int32Rect rectPx, out int stride)
    {
        BitmapSource bgraSource = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        stride = rectPx.Width * 4;
        var buffer = new byte[rectPx.Height * stride];
        bgraSource.CopyPixels(rectPx, buffer, stride, 0);
        return buffer;
    }
}
