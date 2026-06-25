using System;
using System.Drawing;
using System.Globalization;
using System.IO;

namespace OcrCapture
{
    /// <summary>
    /// Хранение настроек в текстовом файле %AppData%\OcrCapture\settings.txt
    /// (формат «ключ=значение», без сторонних библиотек).
    /// </summary>
    internal sealed class AppSettings
    {
        // Область и язык
        public Rectangle? FavoriteRegion { get; set; }
        public string Languages { get; set; } = "rus+eng";
        public string Engine { get; set; } = "neural";              // "tesseract" | "neural" (PP-OCR ONNX)
        public string NeuralLang { get; set; } = "latin";           // "latin" v4 | "cyrillic" v3 | "heavy" v5 (тяжёлая)
        public string NeuralModel { get; set; } = "EN (точный)";    // имя файла модели распознавания (приоритетнее NeuralLang)
        public bool DarkTheme { get; set; } = false;                // тёмная тема интерфейса
        public bool Barcodes { get; set; } = false;                 // искать штрих-коды/QR (выкл. — ради скорости)
        public bool PostProcess { get; set; } = false;              // исправлять коды (O->0, I->1) и пробелы
        public bool AutoUpscale { get; set; } = false;              // авто-увеличение мелкого текста (нейросеть)
        public bool RestrictChars { get; set; } = true;             // только латиница/кириллица/цифры/знаки (без редких символов)

        // Предобработка изображения
        public int Scale { get; set; } = 2;                         // увеличение 1..4
        public int RotateDegrees { get; set; } = 0;                 // ручной поворот 0/90/180/270
        public bool AutoDeskew { get; set; } = true;                // авто-выравнивание наклона
        public bool AutoInvert { get; set; } = true;                // пробовать обе полярности (свет/тёмный)
        public bool Denoise { get; set; } = false;                  // медианный фильтр (грязь/шум/муар)
        public bool Contrast { get; set; } = false;                 // растяжение контраста
        public int BinarizeMode { get; set; } = 0;                  // 0=нет,1=Оцу,2=Sauvola

        // Распознавание
        public int Psm { get; set; } = 3;                           // PageSegMode (3=Auto)
        public bool AutoOrient { get; set; } = false;               // перебор 0/90/180/270 по уверенности

        // Поведение
        public bool AutoCopy { get; set; } = true;                  // копировать результат в буфер
        public bool MinimizeToTray { get; set; } = true;            // сворачивать в трей при минимизации
        public bool HotkeySelectsRegion { get; set; } = true;       // хоткей открывает выделение области

        // Горячая клавиша (по умолчанию Ctrl+R)
        public int HotkeyModifiers { get; set; } = (int)(GlobalHotkey.Modifiers.Control);
        public int HotkeyVk { get; set; } = 0x52;

        private static string Dir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OcrCapture");
        private static string FilePath => Path.Combine(Dir, "settings.txt");

        public static AppSettings Load()
        {
            var s = new AppSettings();
            try
            {
                if (!File.Exists(FilePath)) return s;

                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string key = line.Substring(0, i).Trim();
                    string val = line.Substring(i + 1).Trim();

                    switch (key)
                    {
                        case "lang": if (val.Length > 0) s.Languages = val; break;
                        case "engine": if (val == "neural" || val == "tesseract") s.Engine = val; break;
                        case "neurallang": if (val == "latin" || val == "cyrillic" || val == "heavy") s.NeuralLang = val; break;
                        case "neuralmodel": s.NeuralModel = val; break;
                        case "darktheme": s.DarkTheme = (val == "1" || val.ToLowerInvariant() == "true"); break;
                        case "barcodes": s.Barcodes = !(val == "0" || val.ToLowerInvariant() == "false"); break;
                        case "postprocess": s.PostProcess = !(val == "0" || val.ToLowerInvariant() == "false"); break;
                        case "autoupscale": s.AutoUpscale = !(val == "0" || val.ToLowerInvariant() == "false"); break;
                        case "restrictchars": s.RestrictChars = !(val == "0" || val.ToLowerInvariant() == "false"); break;
                        case "scale": if (int.TryParse(val, out int sc) && sc >= 1 && sc <= 4) s.Scale = sc; break;
                        case "rotate": if (int.TryParse(val, out int rt)) s.RotateDegrees = ((rt % 360) + 360) % 360; break;
                        case "deskew": s.AutoDeskew = IsTrue(val); break;
                        case "autoinvert": s.AutoInvert = IsTrue(val); break;
                        case "denoise": s.Denoise = IsTrue(val); break;
                        case "contrast": s.Contrast = IsTrue(val); break;
                        case "binmode": if (int.TryParse(val, out int bm) && bm >= 0 && bm <= 2) s.BinarizeMode = bm; break;
                        case "binarize": s.BinarizeMode = IsTrue(val) ? 1 : 0; break;
                        case "psm": if (int.TryParse(val, out int ps)) s.Psm = ps; break;
                        case "autoorient": s.AutoOrient = IsTrue(val); break;
                        case "autocopy": s.AutoCopy = IsTrue(val); break;
                        case "mintray": s.MinimizeToTray = IsTrue(val); break;
                        case "hkselect": s.HotkeySelectsRegion = IsTrue(val); break;
                        case "hk_mods": if (int.TryParse(val, out int m)) s.HotkeyModifiers = m; break;
                        case "hk_vk": if (int.TryParse(val, out int vk) && vk > 0) s.HotkeyVk = vk; break;
                        case "region":
                            var p = val.Split(';');
                            if (p.Length == 4 &&
                                int.TryParse(p[0], out int x) && int.TryParse(p[1], out int y) &&
                                int.TryParse(p[2], out int w) && int.TryParse(p[3], out int h) && w > 0 && h > 0)
                                s.FavoriteRegion = new Rectangle(x, y, w, h);
                            break;
                    }
                }
            }
            catch { /* битый файл игнорируем */ }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string region = FavoriteRegion.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0};{1};{2};{3}",
                        FavoriteRegion.Value.X, FavoriteRegion.Value.Y,
                        FavoriteRegion.Value.Width, FavoriteRegion.Value.Height)
                    : string.Empty;

                var text =
                    "lang=" + Languages + Environment.NewLine +
                    "engine=" + Engine + Environment.NewLine +
                    "neurallang=" + NeuralLang + Environment.NewLine +
                    "neuralmodel=" + NeuralModel + Environment.NewLine +
                    "darktheme=" + (DarkTheme ? "1" : "0") + Environment.NewLine +
                    "barcodes=" + (Barcodes ? "1" : "0") + Environment.NewLine +
                    "postprocess=" + (PostProcess ? "1" : "0") + Environment.NewLine +
                    "autoupscale=" + (AutoUpscale ? "1" : "0") + Environment.NewLine +
                    "restrictchars=" + (RestrictChars ? "1" : "0") + Environment.NewLine +
                    "scale=" + Scale.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "rotate=" + RotateDegrees.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "deskew=" + B(AutoDeskew) + Environment.NewLine +
                    "autoinvert=" + B(AutoInvert) + Environment.NewLine +
                    "denoise=" + B(Denoise) + Environment.NewLine +
                    "contrast=" + B(Contrast) + Environment.NewLine +
                    "binmode=" + BinarizeMode.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "psm=" + Psm.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "autoorient=" + B(AutoOrient) + Environment.NewLine +
                    "autocopy=" + B(AutoCopy) + Environment.NewLine +
                    "mintray=" + B(MinimizeToTray) + Environment.NewLine +
                    "hkselect=" + B(HotkeySelectsRegion) + Environment.NewLine +
                    "hk_mods=" + HotkeyModifiers.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "hk_vk=" + HotkeyVk.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "region=" + region + Environment.NewLine;

                File.WriteAllText(FilePath, text);
            }
            catch { /* нет прав на запись — не критично */ }
        }

        private static bool IsTrue(string v) => v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        private static string B(bool v) => v ? "1" : "0";
    }
}
