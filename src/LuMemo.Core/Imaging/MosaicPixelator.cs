namespace LuMemo.Core.Imaging;

/// <summary>
/// Pure, zero-dependency BGRA32 pixel-block mosaic engine.
/// Computes per-block RGB averages and overwrites all pixels inside each block
/// so sensitive text/data is irreversibly pixelated while surrounding pixels stay untouched.
/// </summary>
public static class MosaicPixelator
{
    public static void ApplyMosaicBgra32(
        byte[] bgraPixels,
        int imageWidth,
        int imageHeight,
        int stride,
        int rectX,
        int rectY,
        int rectWidth,
        int rectHeight,
        int blockSize)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || rectWidth <= 0 || rectHeight <= 0)
            return;

        int bs = Math.Clamp(blockSize, 4, 64);

        int x0 = Math.Clamp(rectX, 0, imageWidth);
        int y0 = Math.Clamp(rectY, 0, imageHeight);
        int x1 = Math.Clamp(rectX + rectWidth, 0, imageWidth);
        int y1 = Math.Clamp(rectY + rectHeight, 0, imageHeight);

        if (x1 <= x0 || y1 <= y0)
            return;

        for (int by = y0; by < y1; by += bs)
        {
            int blockBottom = Math.Min(by + bs, y1);
            for (int bx = x0; bx < x1; bx += bs)
            {
                int blockRight = Math.Min(bx + bs, x1);

                long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                int count = 0;

                for (int y = by; y < blockBottom; y++)
                {
                    int rowOffset = y * stride;
                    for (int x = bx; x < blockRight; x++)
                    {
                        int idx = rowOffset + (x * 4);
                        sumB += bgraPixels[idx];
                        sumG += bgraPixels[idx + 1];
                        sumR += bgraPixels[idx + 2];
                        sumA += bgraPixels[idx + 3];
                        count++;
                    }
                }

                if (count == 0)
                    continue;

                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);
                byte avgA = (byte)(sumA / count);

                for (int y = by; y < blockBottom; y++)
                {
                    int rowOffset = y * stride;
                    for (int x = bx; x < blockRight; x++)
                    {
                        int idx = rowOffset + (x * 4);
                        bgraPixels[idx] = avgB;
                        bgraPixels[idx + 1] = avgG;
                        bgraPixels[idx + 2] = avgR;
                        bgraPixels[idx + 3] = avgA;
                    }
                }
            }
        }
    }
}
