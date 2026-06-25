using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.Windows.Compatibility;

namespace OcrCapture
{
    /// <summary>
    /// Чтение штрих-кодов и QR с изображения (через ZXing.Net).
    /// На наклейках МТР коды лучше декодировать точно, а не «распознавать как текст».
    ///
    /// Линейные штрих-коды (EAN/Code128/ITF и т.п.) чувствительны к разрешению и
    /// чёткости штрихов, поэтому пробуем декодировать на нескольких масштабах с
    /// увеличением БЕЗ сглаживания (nearest — штрихи остаются резкими), а также
    /// делаем одиночный проход Decode (он ловит 1D лучше, чем DecodeMultiple).
    /// </summary>
    internal static class BarcodeService
    {
        public static List<string> Decode(Bitmap image)
        {
            var found = new List<string>();
            var seen = new HashSet<string>();
            try
            {
                var reader = new BarcodeReader
                {
                    AutoRotate = true,
                    Options = new DecodingOptions
                    {
                        TryHarder = true,
                        TryInverted = true,
                        PureBarcode = false
                    }
                };

                foreach (int factor in new[] { 1, 2, 3 })
                {
                    // ×2 и ×3 пробуем только если линейный код ещё не найден (экономим время).
                    if (factor > 1 && HasLinear(seen)) break;
                    if (factor > 1 && Math.Max(image.Width, image.Height) * factor > 6000) break;

                    Bitmap scaled = factor == 1 ? image : UpscaleSharp(image, factor);
                    try
                    {
                        Add(reader.DecodeMultiple(scaled), found, seen);
                        Add(reader.Decode(scaled), found, seen); // одиночный проход — лучше для 1D
                    }
                    finally { if (factor != 1) scaled.Dispose(); }
                }
            }
            catch
            {
                // Декодирование штрих-кодов не должно ломать распознавание текста.
            }
            return found;
        }

        private static void Add(Result[] results, List<string> found, HashSet<string> seen)
        {
            if (results == null) return;
            foreach (var r in results) Add(r, found, seen);
        }

        private static void Add(Result r, List<string> found, HashSet<string> seen)
        {
            if (r == null || string.IsNullOrEmpty(r.Text)) return;
            string key = r.BarcodeFormat + "|" + r.Text;
            if (seen.Add(key)) found.Add(FormatName(r.BarcodeFormat) + ": " + r.Text.Trim());
        }

        // Найден ли линейный (1D) код среди уже распознанных.
        private static bool HasLinear(HashSet<string> seen)
        {
            foreach (var k in seen)
            {
                int bar = k.IndexOf('|');
                string fmt = bar > 0 ? k.Substring(0, bar) : k;
                if (fmt != BarcodeFormat.QR_CODE.ToString() &&
                    fmt != BarcodeFormat.DATA_MATRIX.ToString() &&
                    fmt != BarcodeFormat.AZTEC.ToString() &&
                    fmt != BarcodeFormat.PDF_417.ToString())
                    return true;
            }
            return false;
        }

        // Увеличение БЕЗ интерполяции: штрихи 1D-кодов остаются резкими (сглаживание их размывает).
        private static Bitmap UpscaleSharp(Bitmap src, int factor)
        {
            var dst = new Bitmap(src.Width * factor, src.Height * factor, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;
                g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height));
            }
            return dst;
        }

        private static string FormatName(BarcodeFormat f)
        {
            switch (f)
            {
                case BarcodeFormat.QR_CODE: return "QR";
                case BarcodeFormat.DATA_MATRIX: return "DataMatrix";
                case BarcodeFormat.EAN_13: return "EAN-13";
                case BarcodeFormat.EAN_8: return "EAN-8";
                case BarcodeFormat.CODE_128: return "Code128";
                case BarcodeFormat.CODE_39: return "Code39";
                case BarcodeFormat.CODE_93: return "Code93";
                case BarcodeFormat.CODABAR: return "Codabar";
                case BarcodeFormat.ITF: return "ITF";
                case BarcodeFormat.UPC_A: return "UPC-A";
                case BarcodeFormat.UPC_E: return "UPC-E";
                case BarcodeFormat.PDF_417: return "PDF417";
                case BarcodeFormat.AZTEC: return "Aztec";
                default: return f.ToString();
            }
        }
    }
}
