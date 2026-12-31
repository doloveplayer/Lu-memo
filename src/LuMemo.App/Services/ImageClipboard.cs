using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LuMemo.App.Capture;

namespace LuMemo.App.Services;

internal static class ImageClipboard
{
    public static BitmapSource LoadBitmap(string fullPath, int decodeWidth = 0)
    {
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    // All requests originate on the UI thread. A slow decode must not replace a newer copy.
    private static int _lastRequest;

    public static async Task<bool> CopyAsync(Func<BitmapSource> getFrozenBitmap)
    {
        int request = ++_lastRequest;
        var (bitmap, bytes) = await Task.Run(() =>
        {
            var source = getFrozenBitmap();
            return (source, CaptureAnnotationRenderer.EncodePng(source));
        });
        if (request != _lastRequest)
            return false;

        // Publish both formats together. A file path could expose the unannotated image.
        using var png = new MemoryStream(bytes, writable: false);
        var data = new DataObject();
        data.SetImage(bitmap);
        data.SetData("PNG", png, autoConvert: false);
        Clipboard.SetDataObject(data, copy: true);
        return true;
    }
}
