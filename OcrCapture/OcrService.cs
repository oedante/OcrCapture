using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Tesseract;

namespace OcrCapture
{
    /// <summary>Результат распознавания: текст и средняя уверенность 0..1.</summary>
    internal struct OcrResult
    {
        public string Text;
        public float Confidence;

        public OcrResult(string text, float confidence)
        {
            Text = text;
            Confidence = confidence;
        }
    }

    /// <summary>
    /// Локальное распознавание текста через Tesseract OCR. Внешние сервисы и сеть
    /// не используются: модель берётся из папки tessdata рядом с программой.
    /// Движок создаётся лениво и переиспользуется; при смене языка пересоздаётся.
    /// Класс потокобезопасен — распознавание идёт строго последовательно.
    /// </summary>
    internal sealed class OcrService : IDisposable
    {
        private readonly string _tessDataPath;
        private readonly object _gate = new object();

        private TesseractEngine _engine;
        private string _engineLanguages;

        public OcrService(string tessDataPath)
        {
            _tessDataPath = tessDataPath;
        }

        /// <summary>
        /// Распознать текст на изображении.
        /// </summary>
        /// <param name="image">Подготовленная картинка.</param>
        /// <param name="languages">Языки Tesseract, напр. "rus+eng".</param>
        /// <param name="psm">Режим сегментации страницы (PageSegMode).</param>
        public OcrResult Recognize(Bitmap image, string languages, PageSegMode psm)
        {
            lock (_gate)
            {
                EnsureEngine(languages);

                // Грузим картинку в Pix через PNG в памяти — это работает во всех
                // версиях Tesseract (в 5.x конвертер из System.Drawing вынесен отдельно).
                byte[] png;
                using (var ms = new MemoryStream())
                {
                    image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    png = ms.ToArray();
                }

                using (var pix = Pix.LoadFromMemory(png))
                using (var page = _engine.Process(pix, psm))
                {
                    string text = (page.GetText() ?? string.Empty).Trim();
                    float confidence = page.GetMeanConfidence(); // 0..1
                    return new OcrResult(text, confidence);
                }
            }
        }

        /// <summary>Прогрев движка в фоне, чтобы первое распознавание не тормозило.</summary>
        public void Warmup(string languages)
        {
            lock (_gate) { EnsureEngine(languages); }
        }

        private void EnsureEngine(string languages)
        {
            if (_engine != null && _engineLanguages == languages)
                return;

            _engine?.Dispose();

            // LstmOnly — модели tessdata_fast содержат только LSTM-данные.
            _engine = new TesseractEngine(_tessDataPath, languages, EngineMode.LstmOnly);
            _engineLanguages = languages;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _engine?.Dispose();
                _engine = null;
            }
        }
    }
}
