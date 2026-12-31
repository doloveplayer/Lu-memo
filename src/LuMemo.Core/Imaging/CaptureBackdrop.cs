namespace LuMemo.Core.Imaging;

/// <summary>Composites the screenshot overlay's #7A0F172A tint onto a disposable BGRA strip.</summary>
public static class CaptureBackdrop
{
    public static void DimOpaque(Span<byte> pixels)
    {
        const int alpha = 0x7A;
        const int keep = 255 - alpha;
        if (pixels.Length % 4 != 0)
            throw new ArgumentException("Expected complete 32-bit pixels.", nameof(pixels));

        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)((pixels[i] * keep + 0x2A * alpha + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * keep + 0x17 * alpha + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * keep + 0x0F * alpha + 127) / 255);
            pixels[i + 3] = 255; // GDI screen bitmaps may have an unused high byte.
        }
    }
}
