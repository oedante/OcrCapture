using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace OcrCapture
{
    /// <summary>Способ бинаризации изображения.</summary>
    internal enum BinarizeMode
    {
        None = 0,     // оставить оттенки серого (Tesseract сам подберёт порог)
        Otsu = 1,     // глобальный порог (метод Оцу) — для ровного освещения
        Sauvola = 2   // адаптивный (локальный) порог — для фото с бликами/тенями
    }

    /// <summary>Параметры предобработки.</summary>
    internal sealed class PreprocessOptions
    {
        public int Scale = 3;                       // увеличение 1..4
        public double RotateDegrees = 0;            // ручной поворот
        public bool Denoise = true;                 // медианный фильтр (грязь, муар)
        public bool Contrast = true;                // растяжение контраста
        public bool AutoDeskew = true;              // авто-выравнивание наклона (±30°)
        public BinarizeMode Binarize = BinarizeMode.Sauvola;
    }

    /// <summary>
    /// Предобработка изображения для повышения точности OCR на трудных фото
    /// (этикетки/гравировка на деталях): серый → шумоподавление → контраст →
    /// увеличение → авто-выравнивание наклона → бинаризация. Полярность (светлый
    /// текст на тёмном фоне) подбирается на уровне распознавания через Invert.
    /// </summary>
    internal static class ImagePreprocessor
    {
        public static Bitmap Prepare(Bitmap src, PreprocessOptions opt)
        {
            int scale = opt.Scale < 1 ? 1 : (opt.Scale > 4 ? 4 : opt.Scale);

            // 1. Ручной поворот.
            Bitmap rotated = (Math.Abs(opt.RotateDegrees) > 0.01)
                ? RotateImage(src, opt.RotateDegrees, Color.White)
                : (Bitmap)src.Clone();

            // 2. Оттенки серого.
            Bitmap gray = ToGrayscale(rotated);
            rotated.Dispose();

            // 3. Шумоподавление (до увеличения — быстрее и эффективнее).
            if (opt.Denoise)
            {
                Bitmap m = Median3(gray);
                gray.Dispose(); gray = m;
            }

            // 4. Растяжение контраста (для слабоконтрастного/гравированного текста).
            if (opt.Contrast)
            {
                Bitmap c = ContrastStretch(gray);
                gray.Dispose(); gray = c;
            }

            // 5. Увеличение.
            Bitmap scaled;
            if (scale > 1) { scaled = Upscale(gray, scale); gray.Dispose(); }
            else { scaled = gray; }

            // 6. Авто-выравнивание наклона (±30°).
            if (opt.AutoDeskew)
            {
                double skew = EstimateSkew(scaled);
                if (Math.Abs(skew) > 0.2)
                {
                    Bitmap d = RotateImage(scaled, skew, Color.White);
                    scaled.Dispose(); scaled = d;
                }
            }

            // 7. Бинаризация.
            Bitmap result;
            switch (opt.Binarize)
            {
                case BinarizeMode.Otsu: result = OtsuBinarize(scaled); scaled.Dispose(); break;
                case BinarizeMode.Sauvola: result = SauvolaBinarize(scaled); scaled.Dispose(); break;
                default: result = scaled; break;
            }

            result.SetResolution(300, 300);
            return result;
        }

        /// <summary>
        /// Оценить наклон по серому варианту и вернуть выровненную ЦВЕТНУЮ копию.
        /// Возвращает null, если заметного наклона нет (можно использовать оригинал).
        /// Применяется для нейросетевого движка, который работает по исходному изображению.
        /// </summary>
        public static Bitmap DeskewColor(Bitmap src)
        {
            using (var gray = ToGrayscale(src))
            {
                double skew = EstimateSkew(gray);
                if (Math.Abs(skew) <= 0.2) return null;
                return RotateImage(src, skew, Color.White);
            }
        }

        /// <summary>
        /// Увеличение БЕЗ перевода в серый/бинаризации — для нейросети (она работает по
        /// цветному изображению). Помогает мелкому шрифту: при увеличении строки PP-OCR
        /// надёжнее распознаёт пробелы между словами. factor: 1..4.
        /// </summary>
        public static Bitmap UpscaleColor(Bitmap src, int factor)
        {
            if (factor < 2) return null; // нечего делать
            if (factor > 4) factor = 4;
            int w = src.Width * factor, h = src.Height * factor;
            // ограничим, чтобы не раздувать гигантские картинки
            const int maxSide = 4000;
            if (Math.Max(w, h) > maxSide)
            {
                double k = maxSide / (double)Math.Max(w, h);
                w = Math.Max(1, (int)(w * k)); h = Math.Max(1, (int)(h * k));
                if (w <= src.Width && h <= src.Height) return null;
            }
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h));
            }
            return dst;
        }

        /// <summary>Цветное шумоподавление (медиана 3×3 по каждому каналу) — для нейросети.</summary>
        public static Bitmap DenoiseColor(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            if (w < 3 || h < 3) return null;
            var sd = src.PixelFormat == PixelFormat.Format24bppRgb ? src : Clone24(src);
            var data = sd.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride; byte[] buf = new byte[stride * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length); sd.UnlockBits(data);
            if (!ReferenceEquals(sd, src)) sd.Dispose();

            byte[] outBuf = (byte[])buf.Clone();
            byte[] nb = new byte[9];
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                    for (int c = 0; c < 3; c++)
                    {
                        int n = 0;
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                                nb[n++] = buf[(y + dy) * stride + (x + dx) * 3 + c];
                        Array.Sort(nb, 0, 9);
                        outBuf[y * stride + x * 3 + c] = nb[4];
                    }
            return FromBuffer(outBuf, w, h, stride);
        }

        /// <summary>Цветное растяжение контраста (1–99 перцентиль каждого канала) — для нейросети.</summary>
        public static Bitmap ContrastStretchColor(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            var sd = src.PixelFormat == PixelFormat.Format24bppRgb ? src : Clone24(src);
            var data = sd.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride; byte[] buf = new byte[stride * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length); sd.UnlockBits(data);
            if (!ReferenceEquals(sd, src)) sd.Dispose();

            for (int c = 0; c < 3; c++)
            {
                int[] hist = new int[256];
                for (int y = 0; y < h; y++) { int row = y * stride; for (int x = 0; x < w; x++) hist[buf[row + x * 3 + c]]++; }
                int total = w * h, lo = 0, hi = 255, acc = 0, p1 = (int)(total * 0.01), p99 = (int)(total * 0.99);
                acc = 0; for (int i = 0; i < 256; i++) { acc += hist[i]; if (acc >= p1) { lo = i; break; } }
                acc = 0; for (int i = 0; i < 256; i++) { acc += hist[i]; if (acc >= p99) { hi = i; break; } }
                if (hi <= lo) continue;
                byte[] lut = new byte[256];
                for (int i = 0; i < 256; i++)
                {
                    int v = (i - lo) * 255 / (hi - lo);
                    lut[i] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                }
                for (int y = 0; y < h; y++) { int row = y * stride; for (int x = 0; x < w; x++) { int idx = row + x * 3 + c; buf[idx] = lut[buf[idx]]; } }
            }
            return FromBuffer(buf, w, h, stride);
        }

        private static Bitmap Clone24(Bitmap src)
        {
            var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst)) g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
            return dst;
        }

        private static Bitmap FromBuffer(byte[] buf, int w, int h, int stride)
        {
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            var d = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            Marshal.Copy(buf, 0, d.Scan0, buf.Length);
            dst.UnlockBits(d);
            return dst;
        }

        /// <summary>
        /// Авто-полярность. Если изображение «светлый текст на тёмном фоне» (фон тёмный),
        /// возвращает инвертированную копию (тёмный текст на светлом — так оба движка точнее).
        /// Иначе возвращает null (инверсия не нужна). Оценка быстрая — по уменьшенной копии.
        /// </summary>
        public static Bitmap AutoPolarity(Bitmap src)
        {
            int sw = Math.Max(1, src.Width / 4), sh = Math.Max(1, src.Height / 4);
            long dark = 0, total = (long)sw * sh; double sum = 0;
            using (var small = new Bitmap(sw, sh, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(src, new Rectangle(0, 0, sw, sh));
                }
                var data = small.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                int stride = data.Stride;
                byte[] buf = new byte[stride * sh];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                small.UnlockBits(data);
                for (int y = 0; y < sh; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < sw; x++)
                    {
                        int i = row + x * 3;
                        int lum = (buf[i] * 29 + buf[i + 1] * 150 + buf[i + 2] * 77) >> 8;
                        sum += lum;
                        if (lum < 110) dark++;
                    }
                }
            }
            double meanLum = sum / total;
            double darkFrac = dark / (double)total;
            // фон считаем тёмным, если средняя яркость низкая И тёмных пикселей большинство
            if (meanLum < 115 && darkFrac > 0.60) return Invert(src);
            return null;
        }

        /// <summary>Инвертировать яркость (для светлого текста на тёмном фоне). Возвращает новый Bitmap.</summary>
        public static Bitmap Invert(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            var rect = new Rectangle(0, 0, w, h);
            var data = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            src.UnlockBits(data);

            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 3;
                    buf[idx] = (byte)(255 - buf[idx]);
                    buf[idx + 1] = (byte)(255 - buf[idx + 1]);
                    buf[idx + 2] = (byte)(255 - buf[idx + 2]);
                }
            }

            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            bmp.SetResolution(src.HorizontalResolution, src.VerticalResolution);
            var od = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            Marshal.Copy(buf, 0, od.Scan0, buf.Length);
            bmp.UnlockBits(od);
            return bmp;
        }

        // --- Геометрия ---------------------------------------------------------

        private static Bitmap RotateImage(Bitmap src, double angleDeg, Color background)
        {
            double norm = ((angleDeg % 360) + 360) % 360;
            if (norm < 0.01) return (Bitmap)src.Clone();

            if (Math.Abs(norm - 90) < 0.01 || Math.Abs(norm - 180) < 0.01 || Math.Abs(norm - 270) < 0.01)
            {
                var clone = (Bitmap)src.Clone();
                if (norm < 91) clone.RotateFlip(RotateFlipType.Rotate90FlipNone);
                else if (norm < 181) clone.RotateFlip(RotateFlipType.Rotate180FlipNone);
                else clone.RotateFlip(RotateFlipType.Rotate270FlipNone);
                return clone;
            }

            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Abs(Math.Cos(rad)), sin = Math.Abs(Math.Sin(rad));
            int w = src.Width, h = src.Height;
            int nw = (int)Math.Ceiling(w * cos + h * sin);
            int nh = (int)Math.Ceiling(w * sin + h * cos);

            var dst = new Bitmap(nw, nh, PixelFormat.Format24bppRgb);
            dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(background);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.TranslateTransform(nw / 2f, nh / 2f);
                g.RotateTransform((float)angleDeg);
                g.TranslateTransform(-w / 2f, -h / 2f);
                g.DrawImage(src, new Point(0, 0));
            }
            return dst;
        }

        private static Bitmap Upscale(Bitmap src, int scale)
        {
            int w = src.Width * scale, h = src.Height * scale;
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            dst.SetResolution(300, 300);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h));
            }
            return dst;
        }

        private static Bitmap ToGrayscale(Bitmap src)
        {
            var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
            var matrix = new ColorMatrix(new[]
            {
                new[] { 0.299f, 0.299f, 0.299f, 0f, 0f },
                new[] { 0.587f, 0.587f, 0.587f, 0f, 0f },
                new[] { 0.114f, 0.114f, 0.114f, 0f, 0f },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { 0f, 0f, 0f, 0f, 1f }
            });
            using (var g = Graphics.FromImage(dst))
            using (var attr = new ImageAttributes())
            {
                attr.SetColorMatrix(matrix);
                g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height),
                    0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attr);
            }
            return dst;
        }

        // --- Шумоподавление и контраст ----------------------------------------

        private static Bitmap Median3(Bitmap gray)
        {
            int w, h;
            byte[] lum = ReadLuminance(gray, out w, out h);
            byte[] outl = new byte[w * h];
            byte[] win = new byte[9];

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = Clamp(y + dy, 0, h - 1);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = Clamp(x + dx, 0, w - 1);
                            win[n++] = lum[yy * w + xx];
                        }
                    }
                    outl[y * w + x] = Median9(win);
                }
            }
            return FromLuminance(outl, w, h, gray);
        }

        private static byte Median9(byte[] a)
        {
            for (int i = 1; i < 9; i++)
            {
                byte k = a[i]; int j = i - 1;
                while (j >= 0 && a[j] > k) { a[j + 1] = a[j]; j--; }
                a[j + 1] = k;
            }
            return a[4];
        }

        private static Bitmap ContrastStretch(Bitmap gray)
        {
            int w, h;
            byte[] lum = ReadLuminance(gray, out w, out h);
            int total = w * h;

            int[] hist = new int[256];
            for (int i = 0; i < total; i++) hist[lum[i]]++;

            int cut = (int)(total * 0.02); // отсекаем по 2% хвостов
            int low = 0, high = 255, acc = 0;
            for (int v = 0; v < 256; v++) { acc += hist[v]; if (acc > cut) { low = v; break; } }
            acc = 0;
            for (int v = 255; v >= 0; v--) { acc += hist[v]; if (acc > cut) { high = v; break; } }

            if (high <= low) return (Bitmap)gray.Clone();

            byte[] lut = new byte[256];
            double scale = 255.0 / (high - low);
            for (int v = 0; v < 256; v++)
            {
                int nv = (int)((v - low) * scale);
                lut[v] = (byte)(nv < 0 ? 0 : (nv > 255 ? 255 : nv));
            }
            for (int i = 0; i < total; i++) lum[i] = lut[lum[i]];

            return FromLuminance(lum, w, h, gray);
        }

        // --- Авто-выравнивание наклона (deskew) --------------------------------

        private static double EstimateSkew(Bitmap gray)
        {
            const int targetW = 600;
            Bitmap small = (gray.Width > targetW) ? DownscaleGray(gray, targetW) : (Bitmap)gray.Clone();
            try
            {
                using (var bw = OtsuBinarize(small))
                {
                    int w = bw.Width, h = bw.Height;
                    byte[] mask = ToInkMask(bw);

                    // Грубый проход ±30°, затем уточнение возле найденного угла.
                    double bestAngle = ScanAngles(mask, w, h, -30, 30, 1.0);
                    bestAngle = ScanAngles(mask, w, h, bestAngle - 1.0, bestAngle + 1.0, 0.2);
                    return bestAngle;
                }
            }
            finally { small.Dispose(); }
        }

        private static double ScanAngles(byte[] mask, int w, int h, double from, double to, double step)
        {
            double bestAngle = 0, bestScore = -1;
            for (double a = from; a <= to + 1e-9; a += step)
            {
                double score = ProjectionScore(mask, w, h, a);
                if (score > bestScore) { bestScore = score; bestAngle = a; }
            }
            return bestAngle;
        }

        private static double ProjectionScore(byte[] mask, int w, int h, double angleDeg)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double sin = Math.Sin(rad), cos = Math.Cos(rad);
            double cx = w / 2.0, cy = h / 2.0;

            int[] rows = new int[h];
            for (int y = 0; y < h; y++)
            {
                int baseIdx = y * w;
                for (int x = 0; x < w; x++)
                {
                    if (mask[baseIdx + x] == 0) continue;
                    double ry = (x - cx) * sin + (y - cy) * cos + cy;
                    int r = (int)ry;
                    if (r >= 0 && r < h) rows[r]++;
                }
            }

            double mean = 0;
            for (int i = 0; i < h; i++) mean += rows[i];
            mean /= h;
            double variance = 0;
            for (int i = 0; i < h; i++) { double d = rows[i] - mean; variance += d * d; }
            return variance / h;
        }

        private static Bitmap DownscaleGray(Bitmap gray, int targetW)
        {
            int w = targetW;
            int h = Math.Max(1, (int)Math.Round(gray.Height * (targetW / (double)gray.Width)));
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(gray, new Rectangle(0, 0, w, h));
            }
            return dst;
        }

        private static byte[] ToInkMask(Bitmap bw)
        {
            int w, h;
            byte[] lum = ReadLuminance(bw, out w, out h);
            byte[] mask = new byte[w * h];
            for (int i = 0; i < mask.Length; i++) mask[i] = (byte)(lum[i] < 128 ? 1 : 0);
            return mask;
        }

        // --- Бинаризация -------------------------------------------------------

        private static Bitmap OtsuBinarize(Bitmap gray)
        {
            int w, h;
            byte[] lum = ReadLuminance(gray, out w, out h);

            int[] hist = new int[256];
            for (int i = 0; i < lum.Length; i++) hist[lum[i]]++;
            int threshold = ComputeOtsuThreshold(hist, w * h);

            for (int i = 0; i < lum.Length; i++) lum[i] = (byte)(lum[i] >= threshold ? 255 : 0);
            return FromLuminance(lum, w, h, gray);
        }

        private static int ComputeOtsuThreshold(int[] hist, int total)
        {
            double sumAll = 0;
            for (int i = 0; i < 256; i++) sumAll += i * (double)hist[i];

            double sumB = 0; int wB = 0; double maxVar = 0; int threshold = 127;
            for (int t = 0; t < 256; t++)
            {
                wB += hist[t]; if (wB == 0) continue;
                int wF = total - wB; if (wF == 0) break;
                sumB += t * (double)hist[t];
                double mB = sumB / wB;
                double mF = (sumAll - sumB) / wF;
                double diff = mB - mF;
                double between = (double)wB * wF * diff * diff;
                if (between > maxVar) { maxVar = between; threshold = t; }
            }
            return threshold;
        }

        private static Bitmap SauvolaBinarize(Bitmap gray)
        {
            int w = gray.Width, h = gray.Height;
            if ((long)w * h > 4000000) return OtsuBinarize(gray); // защита от чрезмерной памяти

            int rw, rh;
            byte[] lum = ReadLuminance(gray, out rw, out rh);

            int iw = w + 1;
            long[] integ = new long[iw * (h + 1)];
            double[] integSq = new double[iw * (h + 1)];
            for (int y = 1; y <= h; y++)
            {
                long rowSum = 0; double rowSqSum = 0;
                for (int x = 1; x <= w; x++)
                {
                    byte v = lum[(y - 1) * w + (x - 1)];
                    rowSum += v; rowSqSum += (double)v * v;
                    integ[y * iw + x] = integ[(y - 1) * iw + x] + rowSum;
                    integSq[y * iw + x] = integSq[(y - 1) * iw + x] + rowSqSum;
                }
            }

            int r = Math.Max(8, Math.Min(w, h) / 40);
            const double k = 0.2, R = 128.0;

            byte[] outl = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - r), y1 = Math.Min(h - 1, y + r);
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - r), x1 = Math.Min(w - 1, x + r);
                    int area = (x1 - x0 + 1) * (y1 - y0 + 1);

                    long sum = integ[(y1 + 1) * iw + (x1 + 1)] - integ[y0 * iw + (x1 + 1)]
                             - integ[(y1 + 1) * iw + x0] + integ[y0 * iw + x0];
                    double sqSum = integSq[(y1 + 1) * iw + (x1 + 1)] - integSq[y0 * iw + (x1 + 1)]
                                 - integSq[(y1 + 1) * iw + x0] + integSq[y0 * iw + x0];

                    double mean = (double)sum / area;
                    double variance = sqSum / area - mean * mean;
                    double std = variance > 0 ? Math.Sqrt(variance) : 0;
                    double threshold = mean * (1.0 + k * ((std / R) - 1.0));

                    outl[y * w + x] = (byte)(lum[y * w + x] > threshold ? 255 : 0);
                }
            }
            return FromLuminance(outl, w, h, gray);
        }

        // --- Низкоуровневые помощники -----------------------------------------

        private static byte[] ReadLuminance(Bitmap bmp, out int w, out int h)
        {
            w = bmp.Width; h = bmp.Height;
            var rect = new Rectangle(0, 0, w, h);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            bmp.UnlockBits(data);

            byte[] lum = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * stride, lr = y * w;
                for (int x = 0; x < w; x++) lum[lr + x] = buf[row + x * 3];
            }
            return lum;
        }

        private static Bitmap FromLuminance(byte[] lum, int w, int h, Bitmap source)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            bmp.SetResolution(source.HorizontalResolution, source.VerticalResolution);
            var rect = new Rectangle(0, 0, w, h);
            var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride;
            byte[] buf = new byte[stride * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * stride, lr = y * w;
                for (int x = 0; x < w; x++)
                {
                    byte v = lum[lr + x];
                    int idx = row + x * 3;
                    buf[idx] = v; buf[idx + 1] = v; buf[idx + 2] = v;
                }
            }
            Marshal.Copy(buf, 0, data.Scan0, buf.Length);
            bmp.UnlockBits(data);
            return bmp;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
