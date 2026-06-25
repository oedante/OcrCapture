using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace OcrCapture
{
    /// <summary>
    /// Захват прямоугольной области экрана в Bitmap средствами GDI.
    /// Координаты задаются в ФИЗИЧЕСКИХ пикселях экрана (как их возвращает PointToScreen).
    /// </summary>
    internal static class ScreenCapture
    {
        public static Bitmap Capture(Rectangle regionPx)
        {
            if (regionPx.Width <= 0 || regionPx.Height <= 0)
                throw new ArgumentException("Область захвата имеет нулевой размер.");

            // 24-битный формат полностью подходит для OCR и поддерживается Tesseract.
            var bmp = new Bitmap(regionPx.Width, regionPx.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                // Копируем пиксели прямо с экрана в наш Bitmap.
                g.CopyFromScreen(
                    regionPx.Left, regionPx.Top,   // откуда (экран)
                    0, 0,                          // куда (левый верхний угол bitmap)
                    regionPx.Size,
                    CopyPixelOperation.SourceCopy);
            }
            return bmp;
        }
    }
}
