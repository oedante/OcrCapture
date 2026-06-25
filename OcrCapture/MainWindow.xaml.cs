using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Tesseract;
using Forms = System.Windows.Forms;

namespace OcrCapture
{
    /// <summary>
    /// Главное окно: действия, настройки предобработки/распознавания, глобальная
    /// горячая клавиша, значок в трее и вывод результата с уверенностью.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly OcrService _ocr;
        private readonly OnnxOcrEngine _onnx;

        private Forms.NotifyIcon _tray;
        private Forms.ToolStripMenuItem _startupItem;
        private GlobalHotkey _hotkey;
        private CancellationTokenSource _cts;

        private Bitmap _lastSource;      // последний исходник (для предпросмотра предобработки)

        private bool _reallyExit;
        private bool _busy;
        private bool _capturingHotkey;
        private bool _loading = true;
        private readonly System.Collections.Generic.List<HistoryItem> _history = new System.Collections.Generic.List<HistoryItem>();

        private sealed class HistoryItem
        {
            public DateTime When;
            public float Confidence;
            public string Text;
        }

        private readonly int[] _psmValues = { 3, 6, 11, 7 }; // Auto, SingleBlock, SparseText, SingleLine

        public MainWindow()
        {
            InitializeComponent();

            _settings = AppSettings.Load();
            ThemeManager.Apply(_settings.DarkTheme);

            string tessData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata");
            _ocr = new OcrService(tessData);
            _onnx = new OnnxOcrEngine(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "onnxmodels"));

            InitControls();
            InitTray();
            InitHotkey();
            UpdateRegionInfo();

            Closing += OnClosing;
            StateChanged += OnStateChanged;

            _loading = false;

            UpdateThemeButton();
            UpdateEngineVisibility();

            Task.Run(() => { try { _ocr.Warmup(_settings.Languages); } catch { } });
        }

        // --- Инициализация UI --------------------------------------------------

        private void InitControls()
        {
            EngineBox.Items.Add("Tesseract (быстрый)");
            EngineBox.Items.Add("Нейросеть PP-OCR (точнее)");
            EngineBox.SelectedIndex = _settings.Engine == "neural" ? 1 : 0;

            BuildModelList();
            foreach (var m in _models) NeuralLangBox.Items.Add(m.Name);
            NeuralLangBox.SelectedIndex = Math.Max(0, _models.FindIndex(m => m == CurrentModel()));

            LangBox.Items.Add("rus+eng");
            LangBox.Items.Add("rus");
            LangBox.Items.Add("eng");
            LangBox.SelectedItem = _settings.Languages;
            if (LangBox.SelectedItem == null) LangBox.SelectedIndex = 0;

            PsmBox.Items.Add("Авто");
            PsmBox.Items.Add("Блок текста");
            PsmBox.Items.Add("Разрежённый текст");
            PsmBox.Items.Add("Одна строка");
            PsmBox.SelectedIndex = Math.Max(0, Array.IndexOf(_psmValues, _settings.Psm));

            ScaleBox.Items.Add("×1");
            ScaleBox.Items.Add("×2");
            ScaleBox.Items.Add("×3");
            ScaleBox.Items.Add("×4");
            ScaleBox.SelectedIndex = Clamp(_settings.Scale - 1, 0, 3);

            RotateBox.Items.Add("0°");
            RotateBox.Items.Add("90°");
            RotateBox.Items.Add("180°");
            RotateBox.Items.Add("270°");
            RotateBox.SelectedIndex = Clamp(_settings.RotateDegrees / 90, 0, 3);

            BinarizeBox.Items.Add("Нет (серый)");
            BinarizeBox.Items.Add("Оцу (глобальная)");
            BinarizeBox.Items.Add("Sauvola (адаптивная)");
            BinarizeBox.SelectedIndex = Clamp(_settings.BinarizeMode, 0, 2);

            AutoOrientChk.IsChecked = _settings.AutoOrient;
            AutoDeskewChk.IsChecked = _settings.AutoDeskew;
            AutoInvertChk.IsChecked = _settings.AutoInvert;
            DenoiseChk.IsChecked = _settings.Denoise;
            ContrastChk.IsChecked = _settings.Contrast;
            AutoCopyChk.IsChecked = _settings.AutoCopy;
            BarcodeChk.IsChecked = _settings.Barcodes;
            PostProcChk.IsChecked = _settings.PostProcess;
            AutoUpscaleChk.IsChecked = _settings.AutoUpscale;
            RestrictCharsChk.IsChecked = _settings.RestrictChars;
            MinTrayChk.IsChecked = _settings.MinimizeToTray;
            HotkeySelChk.IsChecked = _settings.HotkeySelectsRegion;
        }

        private void InitTray()
        {
            _tray = new Forms.NotifyIcon
            {
                Icon = Properties.Resources.AppIcon,
                Visible = true,
                Text = "OCR Capture — локальное распознавание"
            };

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Показать окно", null, (s, e) => ShowWindow());
            menu.Items.Add("Выделить и распознать", null, async (s, e) => await SnipAndRecognizeAsync(true));
            menu.Items.Add("Распознать выбранную область экрана", null, async (s, e) => await RecognizeFavoriteAsync());
            menu.Items.Add(new Forms.ToolStripSeparator());
            _startupItem = new Forms.ToolStripMenuItem();
            _startupItem.Click += (s, e) => ToggleStartup();
            menu.Items.Add(_startupItem);
            UpdateStartupMenuText();
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, (s, e) => ExitApp());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (s, e) => ShowWindow();
        }

        private void UpdateStartupMenuText()
        {
            try { _startupItem.Text = StartupShortcut.Exists ? "Удалить из автозагрузки" : "Добавить в автозагрузку"; }
            catch { _startupItem.Text = "Добавить в автозагрузку"; }
        }

        private void ToggleStartup()
        {
            try
            {
                if (StartupShortcut.Exists)
                {
                    StartupShortcut.Disable();
                    _tray.ShowBalloonTip(1500, "OCR Capture", "Удалено из автозагрузки Windows.", Forms.ToolTipIcon.Info);
                }
                else
                {
                    StartupShortcut.Enable();
                    _tray.ShowBalloonTip(1500, "OCR Capture", "Добавлено в автозагрузку Windows.", Forms.ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                _tray.ShowBalloonTip(2500, "OCR Capture", "Не удалось изменить автозагрузку: " + ex.Message, Forms.ToolTipIcon.Warning);
            }
            finally { UpdateStartupMenuText(); }
        }

        private void InitHotkey()
        {
            _hotkey = new GlobalHotkey();
            _hotkey.Pressed += OnHotkeyPressed;
            RegisterHotkeyFromSettings();
            UpdateHotkeyText();
        }

        // --- Обработчики настроек ---------------------------------------------

        private void OnNeuralLangChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            int i = NeuralLangBox.SelectedIndex;
            if (i < 0 || i >= _models.Count) return;
            _settings.NeuralModel = _models[i].RecFile;
            _settings.Save();

            if (!RecPresent(NeuralRecPath()))
                SetStatus("Файл модели не найден в папке onnxmodels: " + _models[i].RecFile);
            else if (_settings.Engine == "neural")
                SetStatus("Нейро-модель переключена. Загрузится при следующем распознавании.");
        }

        private void OnAddModelClick(object sender, RoutedEventArgs e) => ShowModelManager();

        // --- Окно-менеджер моделей -------------------------------------------

        private void ShowModelManager()
        {
            var list = new System.Windows.Controls.ListBox { Margin = new Thickness(0, 0, 0, 10) };

            Action reload = () =>
            {
                list.Items.Clear();
                foreach (var m in _models)
                {
                    string dict = string.IsNullOrEmpty(m.DictFile) ? "встроенный" : m.DictFile;
                    string tag = IsBuiltIn(m) ? "   (встроенная)" : "";
                    list.Items.Add(new System.Windows.Controls.ListBoxItem
                    {
                        Content = m.Name + "   ·   детектор: " + m.DetFile + "   ·   модель: " + m.RecFile + "   ·   словарь: " + dict + tag,
                        Tag = m
                    });
                }
            };
            reload();

            Func<NeuralModelDef> selected = () =>
                (list.SelectedItem as System.Windows.Controls.ListBoxItem)?.Tag as NeuralModelDef;

            Window win = null;
            var addBtn = new Button { Content = "Добавить…", Margin = new Thickness(0, 0, 8, 0) };
            var editBtn = new Button { Content = "Изменить…", Margin = new Thickness(0, 0, 8, 0) };
            var delBtn = new Button { Content = "Удалить", Margin = new Thickness(0, 0, 8, 0) };
            var closeBtn = new Button { Content = "Закрыть" };

            addBtn.Click += (s, ev) => { if (AddModelFlow(win)) reload(); };
            editBtn.Click += (s, ev) =>
            {
                var m = selected();
                if (m == null) { SetStatus("Выберите модель в списке."); return; }
                if (IsBuiltIn(m)) { MessageBox.Show(win, "Встроенную модель изменить нельзя.", "Модели", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (EditModelFlow(win, m)) reload();
            };
            delBtn.Click += (s, ev) =>
            {
                var m = selected();
                if (m == null) { SetStatus("Выберите модель в списке."); return; }
                if (IsBuiltIn(m)) { MessageBox.Show(win, "Встроенную модель удалить нельзя.", "Модели", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (MessageBox.Show(win, "Удалить модель «" + m.Name + "» из списка?\n(файлы в папке onnxmodels останутся на диске)",
                    "Удаление", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                { DeleteModel(m); reload(); }
            };
            closeBtn.Click += (s, ev) => win.Close();

            var btnRow = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            btnRow.Children.Add(addBtn); btnRow.Children.Add(editBtn); btnRow.Children.Add(delBtn); btnRow.Children.Add(closeBtn);

            var hint = new System.Windows.Controls.TextBlock
            {
                Text = "Свои ONNX-модели PP-OCR и словари. Встроенные изменять/удалять нельзя.",
                Foreground = (System.Windows.Media.Brush)(Application.Current.TryFindResource("ToggleOffFg")),
                Margin = new Thickness(0, 0, 0, 8), 
                TextWrapping = TextWrapping.Wrap
            };

            var root = new System.Windows.Controls.DockPanel { Margin = new Thickness(14) };
            System.Windows.Controls.DockPanel.SetDock(hint, System.Windows.Controls.Dock.Top);
            System.Windows.Controls.DockPanel.SetDock(btnRow, System.Windows.Controls.Dock.Bottom);
            root.Children.Add(hint);
            root.Children.Add(btnRow);
            root.Children.Add(list);

            win = new Window
            {

                Title = "Модели распознавания", Width = 680, Height = 430, Owner = this, Content = root,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Resources = this.Resources,
                Background = (System.Windows.Media.Brush)(Application.Current.TryFindResource("WindowBg") ?? System.Windows.Media.Brushes.White)
            };
            win.ShowDialog();

            // после закрытия обновляем комбобокс на главном окне
            RefreshModelCombo(CurrentModel().RecFile);
        }

        private bool IsBuiltIn(NeuralModelDef m)
            => string.Equals(m.RecFile, EN_rec, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.RecFile, RU_Rec, StringComparison.OrdinalIgnoreCase);

        private bool AddModelFlow(Window owner)
        {
            var ofd = new Microsoft.Win32.OpenFileDialog { Title = "ONNX-модель распознавания (rec)", Filter = "ONNX-модели (*.onnx)|*.onnx" };
            if (ofd.ShowDialog(owner) != true) return false;

            var detfd = new Microsoft.Win32.OpenFileDialog { Title = "ONNX-детектор (det) — «Отмена», чтобы взять детектор по умолчанию", Filter = "ONNX-модели (*.onnx)|*.onnx" };
            string detSrc = detfd.ShowDialog(owner) == true ? detfd.FileName : null;

            var dfd = new Microsoft.Win32.OpenFileDialog { Title = "Файл словаря (.txt) — «Отмена», если словарь встроен в модель", Filter = "Словарь символов (*.txt)|*.txt" };
            string dictSrc = dfd.ShowDialog(owner) == true ? dfd.FileName : null;

            string defName = Path.GetFileNameWithoutExtension(ofd.FileName);
            string name = PromptText(owner, "Название модели", defName);
            if (name == null) return false;                 // отмена
            if (string.IsNullOrWhiteSpace(name)) name = defName;

            try
            {
                Directory.CreateDirectory(ModelsDir);
                string recName = Path.GetFileName(ofd.FileName);
                string recDst = Path.Combine(ModelsDir, recName);
                if (!PathEquals(ofd.FileName, recDst)) File.Copy(ofd.FileName, recDst, true);

                string detName = DefaultDet;
                if (detSrc != null)
                {
                    detName = Path.GetFileName(detSrc);
                    string detDst = Path.Combine(ModelsDir, detName);
                    if (!PathEquals(detSrc, detDst)) File.Copy(detSrc, detDst, true);
                }

                string dictName = null;
                if (dictSrc != null)
                {
                    dictName = Path.GetFileName(dictSrc);
                    string dictDst = Path.Combine(ModelsDir, dictName);
                    if (!PathEquals(dictSrc, dictDst)) File.Copy(dictSrc, dictDst, true);
                }

                var existing = _models.FirstOrDefault(m => string.Equals(m.RecFile, recName, StringComparison.OrdinalIgnoreCase));
                if (existing != null) { existing.Name = name; existing.DetFile = detName; existing.DictFile = dictName; }
                else _models.Add(new NeuralModelDef { Name = name, DetFile = detName, RecFile = recName, DictFile = dictName });

                SaveCustomModels();
                SetStatus("Модель сохранена: " + name + " · детектор: " + detName + " · словарь: " + (dictName ?? "встроенный"));
                return true;
            }
            catch (Exception ex) { SetStatus("Не удалось добавить модель: " + ex.Message); return false; }
        }

        private bool EditModelFlow(Window owner, NeuralModelDef m)
        {
            string name = PromptText(owner, "Название модели", m.Name);
            if (name == null) return false;                 // отмена
            if (string.IsNullOrWhiteSpace(name)) name = m.Name;

            string dictName = m.DictFile;
            var dfd = new Microsoft.Win32.OpenFileDialog { Title = "Новый словарь (.txt) — «Отмена», чтобы оставить текущий", Filter = "Словарь символов (*.txt)|*.txt" };
            if (dfd.ShowDialog(owner) == true)
            {
                try
                {
                    Directory.CreateDirectory(ModelsDir);
                    dictName = Path.GetFileName(dfd.FileName);
                    string dictDst = Path.Combine(ModelsDir, dictName);
                    if (!PathEquals(dfd.FileName, dictDst)) File.Copy(dfd.FileName, dictDst, true);
                }
                catch (Exception ex) { SetStatus("Не удалось скопировать словарь: " + ex.Message); }
            }

            m.Name = name; m.DictFile = dictName;
            SaveCustomModels();
            SetStatus("Модель изменена: " + name);
            return true;
        }

        private void DeleteModel(NeuralModelDef m)
        {
            _models.Remove(m);
            SaveCustomModels();
            if (string.Equals(_settings.NeuralModel, m.RecFile, StringComparison.OrdinalIgnoreCase) && _models.Count > 0)
            { _settings.NeuralModel = _models[0].RecFile; _settings.Save(); }
            SetStatus("Модель удалена: " + m.Name);
        }

        // Перезаписывает models.list только пользовательскими (не встроенными) моделями.
        private void SaveCustomModels()
        {
            try
            {
                Directory.CreateDirectory(ModelsDir);
                var sb = new System.Text.StringBuilder();
                foreach (var m in _models)
                {
                    if (IsBuiltIn(m)) continue;
                    sb.Append(m.Name).Append('|').Append(m.DetFile ?? "").Append('|').Append(m.RecFile).Append('|').Append(m.DictFile ?? "").Append(Environment.NewLine);
                }
                File.WriteAllText(ModelsListPath, sb.ToString());
            }
            catch (Exception ex) { SetStatus("Не удалось сохранить список моделей: " + ex.Message); }
        }

        private void RefreshModelCombo(string selectRecFile)
        {
            BuildModelList();
            _loading = true;
            NeuralLangBox.Items.Clear();
            foreach (var m in _models) NeuralLangBox.Items.Add(m.Name);
            int idx = _models.FindIndex(m => string.Equals(m.RecFile, selectRecFile, StringComparison.OrdinalIgnoreCase));
            NeuralLangBox.SelectedIndex = idx >= 0 ? idx : 0;
            _loading = false;
            if (NeuralLangBox.SelectedIndex >= 0 && NeuralLangBox.SelectedIndex < _models.Count)
            { _settings.NeuralModel = _models[NeuralLangBox.SelectedIndex].RecFile; _settings.Save(); }
        }

        // Простой модальный ввод строки (в WPF нет встроенного InputBox).
        private string PromptText(Window owner, string title, string initial)
        {
            var tb = new TextBox { Text = initial ?? "", Margin = new Thickness(0, 0, 0, 12), MinWidth = 360 };
            var ok = new Button { Content = "OK", Width = 90, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var cancel = new Button { Content = "Отмена", Width = 90, IsCancel = true };

            var row = new System.Windows.Controls.StackPanel
            { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(ok); row.Children.Add(cancel);
            var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(tb); panel.Children.Add(row);

            var dlg = new Window
            {
                Title = title, Width = 430, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                Owner = owner ?? this, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (System.Windows.Media.Brush)(Application.Current.TryFindResource("WindowBg") ?? System.Windows.Media.Brushes.White)
            };
            string result = null;
            ok.Click += (s, e) => { result = tb.Text; dlg.DialogResult = true; };
            tb.Focus(); tb.SelectAll();
            dlg.ShowDialog();
            return result;
        }

        private static bool PathEquals(string a, string b)
            => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        // Путь к модели распознавания и словарю для текущего нейро-режима.
        // --- Реестр нейромоделей (встроенные + добавленные пользователем) ------

        private sealed class NeuralModelDef
        {
            public string Name;      // отображаемое имя
            public string DetFile;   // детектор (onnxmodels)
            public string RecFile;   // распознаватель (onnxmodels)
            public string DictFile;  // словарь или null (встроен в модель)
        }

        private List<NeuralModelDef> _models;
        // Варианты PP-OCRv6: у каждого СВОЙ детектор + распознаватель + словарь.
        private const string EN_rec = "EN_rec.onnx";
        private const string RU_Rec = "RU_rec.onnx";
        private const string DefaultDet = "Det.onnx"; // детектор по умолчанию для своих моделей
        private string ModelsDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "onnxmodels");
        private string ModelsListPath => Path.Combine(ModelsDir, "models.list");

        private void BuildModelList()
        {
            _models = new List<NeuralModelDef>
            {
                new NeuralModelDef { Name = "EN (точный)",  DetFile = "Det.onnx",   RecFile = EN_rec,   DictFile = "EN_dict.txt" },
                new NeuralModelDef { Name = "EN + RU",      DetFile = "Det.onnx",   RecFile = RU_Rec,  DictFile = "RU_dict.txt" },
            };
            // Пользовательские модели: формат строки  имя|детектор|распознаватель|словарь
            try
            {
                if (File.Exists(ModelsListPath))
                {
                    foreach (var line in File.ReadAllLines(ModelsListPath))
                    {
                        var p = line.Split('|');
                        if (p.Length < 3) continue;
                        string nm = p[0].Trim(), det = p[1].Trim(), rec = p[2].Trim();
                        if (nm.Length == 0 || rec.Length == 0) continue;
                        if (_models.Any(m => string.Equals(m.RecFile, rec, StringComparison.OrdinalIgnoreCase))) continue;
                        string dict = (p.Length >= 4 && p[3].Trim().Length > 0) ? p[3].Trim() : null;
                        if (det.Length == 0) det = DefaultDet;
                        _models.Add(new NeuralModelDef { Name = nm, DetFile = det, RecFile = rec, DictFile = dict });
                    }
                }
            }
            catch { /* реестр повреждён — игнорируем */ }
        }

        private NeuralModelDef CurrentModel()
        {
            string key = _settings.NeuralModel;
            var def = string.IsNullOrEmpty(key) ? null
                    : _models.FirstOrDefault(m => string.Equals(m.RecFile, key, StringComparison.OrdinalIgnoreCase));
            // по умолчанию — «Точный (Medium)»
            return def ?? _models.FirstOrDefault(m => m.RecFile == EN_rec) ?? _models[0];
        }

        private string NeuralDetPath() => Path.Combine(ModelsDir, CurrentModel().DetFile ?? DefaultDet);
        private string NeuralRecPath() => Path.Combine(ModelsDir, CurrentModel().RecFile);

        private string NeuralDictPath()
        {
            string d = CurrentModel().DictFile;
            return string.IsNullOrEmpty(d) ? null : Path.Combine(ModelsDir, d);
        }

        private bool RecPresent(string path) => _onnx != null && _onnx.RecPresent(path);

        private void OnThemeToggleClick(object sender, RoutedEventArgs e)
        {
            bool dark = !ThemeManager.IsDark;
            ThemeManager.Apply(dark);
            _settings.DarkTheme = dark;
            _settings.Save();
            UpdateThemeButton();
        }

        private void UpdateThemeButton()
        {
            ThemeBtn.ToolTip = ThemeManager.IsDark ? "Включить светлую тему" : "Включить тёмную тему";
        }

        // Показываем только настройки, влияющие на выбранный движок.
        private void UpdateEngineVisibility()
        {
            bool neural = _settings.Engine == "neural";
            NeuralRecPanel.Visibility = neural ? Visibility.Visible : Visibility.Collapsed;
            TessRecPanel.Visibility = neural ? Visibility.Collapsed : Visibility.Visible;
            ImageGroup1.Visibility = neural ? Visibility.Collapsed : Visibility.Visible;
            ImageGroup2.Visibility = neural ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnEngineChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _settings.Engine = EngineBox.SelectedIndex == 1 ? "neural" : "tesseract";
            _settings.Save();
            UpdateEngineVisibility();

            if (_settings.Engine == "neural")
            {
                if (_onnx.DetPresent(NeuralDetPath()) && _onnx.RecPresent(NeuralRecPath()))
                    SetStatus("Выбрана нейросеть PP-OCR. Первое распознавание включает загрузку модели (несколько секунд).");
                else
                    SetStatus("Нейромодели не найдены: проверьте папку onnxmodels (см. README). Пока работает Tesseract.");
            }
            else
            {
                SetStatus("Выбран движок Tesseract.");
            }
        }

        private void OnLangChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (LangBox.SelectedItem is string lang) { _settings.Languages = lang; _settings.Save(); }
        }

        private void OnPsmChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || PsmBox.SelectedIndex < 0) return;
            _settings.Psm = _psmValues[PsmBox.SelectedIndex];
            _settings.Save();
        }

        private void OnScaleChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _settings.Scale = Math.Max(1, ScaleBox.SelectedIndex + 1);
            _settings.Save();
        }

        private void OnRotateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _settings.RotateDegrees = Math.Max(0, RotateBox.SelectedIndex) * 90;
            _settings.Save();
        }

        private void OnBinarizeModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _settings.BinarizeMode = Clamp(BinarizeBox.SelectedIndex, 0, 2);
            _settings.Save();
        }

        private void OnAutoOrientChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.AutoOrient = AutoOrientChk.IsChecked == true;
            _settings.Save();
        }

        private void OnAutoDeskewChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.AutoDeskew = AutoDeskewChk.IsChecked == true;
            _settings.Save();
        }

        private void OnAutoInvertChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.AutoInvert = AutoInvertChk.IsChecked == true;
            _settings.Save();
        }

        private void OnDenoiseChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.Denoise = DenoiseChk.IsChecked == true;
            _settings.Save();
        }

        private void OnContrastChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.Contrast = ContrastChk.IsChecked == true;
            _settings.Save();
        }

        private void OnAutoCopyChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.AutoCopy = AutoCopyChk.IsChecked == true;
            _settings.Save();
        }

        private void OnBarcodeChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.Barcodes = BarcodeChk.IsChecked == true;
            _settings.Save();
        }

        private void OnPostProcChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.PostProcess = PostProcChk.IsChecked == true;
            _settings.Save();
        }

        private void OnAutoUpscaleChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.AutoUpscale = AutoUpscaleChk.IsChecked == true;
            _settings.Save();
        }

        private void OnRestrictCharsChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.RestrictChars = RestrictCharsChk.IsChecked == true;
            _settings.Save();
        }

        private void OnMinimizeToTrayChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.MinimizeToTray = MinTrayChk.IsChecked == true;
            _settings.Save();
        }

        private void OnHotkeyModeChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _settings.HotkeySelectsRegion = HotkeySelChk.IsChecked == true;
            _settings.Save();
        }

        // --- Кнопки действий ---------------------------------------------------

        private async void OnSelectRegionClick(object sender, RoutedEventArgs e) => await SnipAndRecognizeAsync(true);
        private async void OnRecognizeSavedClick(object sender, RoutedEventArgs e) => await RecognizeFavoriteAsync();
        private async void OnFromFileClick(object sender, RoutedEventArgs e) => await RecognizeFromFileAsync();
        private async void OnFromClipboardClick(object sender, RoutedEventArgs e) => await RecognizeFromClipboardAsync();
        private void OnPreviewClick(object sender, RoutedEventArgs e) => ShowPreprocessPreview();
        private void OnCancelClick(object sender, RoutedEventArgs e) => _cts?.Cancel();

        private void OnCopyClick(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(ResultBox.Text)) return;
            SetStatus(TryCopy(ResultBox.Text) ? "Текст скопирован в буфер обмена." : "Не удалось скопировать (буфер занят).");
        }

        private void OnEmailClick(object sender, RoutedEventArgs e)
        {
            string body = ResultBox.Text;
            if (string.IsNullOrWhiteSpace(body)) { SetStatus("Нет текста для отправки."); return; }
            try
            {
                string url = "mailto:?subject=" + Uri.EscapeDataString("Распознанный текст (OCR Capture)") +
                             "&body=" + Uri.EscapeDataString(body);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                SetStatus("Открываю почтовый клиент…");
            }
            catch (Exception ex)
            {
                SetStatus("Не удалось открыть почтовый клиент: " + ex.Message);
            }
        }

        // Разворачивает цепочку вложенных исключений в одну строку.
        private static string FlattenError(Exception ex)
        {
            var sb = new System.Text.StringBuilder();
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (sb.Length > 0) sb.Append("  ←  ");
                sb.Append(e.Message);
            }
            return sb.ToString();
        }

        // Подбирает понятную подсказку по тексту ошибки.
        private static string BuildErrorMessage(string detail)
        {
            string d = detail.ToLowerInvariant();

            if (d.Contains("onnxruntime") || d.Contains("nativemethods") || (d.Contains("onnx") && d.Contains("dll")))
                return "Не удалось распознать текст нейросетью.\n\n" + detail +
                    "\n\nПричина: не загрузилась нативная библиотека ONNX Runtime. На этом компьютере проверьте:\n\n" +
                    "1) Скопирована ли ВСЯ папка программы целиком — рядом с OcrCapture.exe должен лежать файл onnxruntime.dll " +
                    "(а не только сам .exe).\n\n" +
                    "2) Установлен ли «Microsoft Visual C++ Redistributable (x64)» — ONNX Runtime его требует.\n" +
                    "   Установщик: https://aka.ms/vs/17/release/vc_redist.x64.exe\n\n" +
                    "Либо положите рядом с программой файлы vcruntime140.dll, vcruntime140_1.dll, msvcp140.dll " +
                    "(их можно взять из C:\\Windows\\System32 рабочего ПК).";

            if (d.Contains("tesseract") || d.Contains("leptonica") || d.Contains("tessdata"))
                return "Не удалось распознать текст через Tesseract.\n\n" + detail +
                    "\n\nПроверьте, что рядом с программой есть папка tessdata с файлами языков, " +
                    "и установлен «Microsoft Visual C++ Redistributable (x64)».";

            return "Не удалось распознать текст.\n\n" + detail;
        }

        // Запись результата с учётом режима «Добавлять к предыдущему».
        private void SetResultText(string text)
        {
            bool append = AppendChk.IsChecked == true;
            if (append && !string.IsNullOrWhiteSpace(text))
            {
                if (!string.IsNullOrEmpty(ResultBox.Text))
                    ResultBox.AppendText(Environment.NewLine);
                ResultBox.AppendText(text);
                ResultBox.ScrollToEnd();
            }
            else if (!append)
            {
                ResultBox.Text = text; // обычный режим: заменяем (пустой результат очищает старый текст)
            }
            // append + пустой результат: ничего не дописываем, прежний текст сохраняется
        }

        // --- Горячая клавиша ---------------------------------------------------

        private void OnHotkeyAssignClick(object sender, RoutedEventArgs e)
        {
            _capturingHotkey = true;
            HotkeyBox.Text = "Нажмите комбинацию…";
            HotkeyBox.Focus();
            SetStatus("Нажмите комбинацию с модификатором (Ctrl/Alt/Shift). Esc — отмена.");
        }

        private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
        {
            if (!_capturingHotkey) return;
            e.Handled = true;

            Key key = (e.Key == Key.System) ? e.SystemKey : e.Key;

            if (key == Key.LeftCtrl || key == Key.RightCtrl ||
                key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift ||
                key == Key.LWin || key == Key.RWin || key == Key.System)
                return;

            if (key == Key.Escape)
            {
                _capturingHotkey = false;
                UpdateHotkeyText();
                SetStatus("Изменение горячей клавиши отменено.");
                return;
            }

            ModifierKeys mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.None)
            {
                SetStatus("Нужен модификатор (Ctrl/Alt/Shift), иначе клавиша перехватывалась бы везде.");
                return;
            }

            _capturingHotkey = false;
            ApplyHotkey(mods, KeyInterop.VirtualKeyFromKey(key));
        }

        private void ApplyHotkey(ModifierKeys mods, int vk)
        {
            GlobalHotkey.Modifiers gmods = GlobalHotkey.Modifiers.None;
            if ((mods & ModifierKeys.Control) != 0) gmods |= GlobalHotkey.Modifiers.Control;
            if ((mods & ModifierKeys.Alt) != 0) gmods |= GlobalHotkey.Modifiers.Alt;
            if ((mods & ModifierKeys.Shift) != 0) gmods |= GlobalHotkey.Modifiers.Shift;
            if ((mods & ModifierKeys.Windows) != 0) gmods |= GlobalHotkey.Modifiers.Win;

            if (_hotkey.Register(gmods, (uint)vk))
            {
                _settings.HotkeyModifiers = (int)gmods;
                _settings.HotkeyVk = vk;
                _settings.Save();
                UpdateHotkeyText();
                SetStatus("Горячая клавиша назначена: " + HotkeyToString(gmods, vk));
            }
            else
            {
                SetStatus("Не удалось назначить — комбинация занята. Попробуйте другую.");
                RegisterHotkeyFromSettings();
                UpdateHotkeyText();
            }
        }

        private void RegisterHotkeyFromSettings()
        {
            var mods = (GlobalHotkey.Modifiers)_settings.HotkeyModifiers;
            if (!_hotkey.Register(mods, (uint)_settings.HotkeyVk))
                SetStatus("Внимание: горячая клавиша " + HotkeyToString(mods, _settings.HotkeyVk) +
                          " занята другим приложением. Задайте другую.");
        }

        private void OnHotkeyPressed()
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_settings.HotkeySelectsRegion) await SnipAndRecognizeAsync(false);
                else await RecognizeFavoriteAsync();
            }));
        }

        private void UpdateHotkeyText()
        {
            var mods = (GlobalHotkey.Modifiers)_settings.HotkeyModifiers;
            HotkeyBox.Text = HotkeyToString(mods, _settings.HotkeyVk);
        }

        private static string HotkeyToString(GlobalHotkey.Modifiers mods, int vk)
        {
            var parts = new List<string>();
            if ((mods & GlobalHotkey.Modifiers.Control) != 0) parts.Add("Ctrl");
            if ((mods & GlobalHotkey.Modifiers.Alt) != 0) parts.Add("Alt");
            if ((mods & GlobalHotkey.Modifiers.Shift) != 0) parts.Add("Shift");
            if ((mods & GlobalHotkey.Modifiers.Win) != 0) parts.Add("Win");
            parts.Add(KeyInterop.KeyFromVirtualKey(vk).ToString());
            return string.Join(" + ", parts);
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            ResultBox.Clear();
        }

        // --- Сценарии распознавания -------------------------------------------

        private async Task SnipAndRecognizeAsync(bool updateFavorite)
        {
            if (_busy) return;

            bool wasVisible = IsVisible;
            Hide();
            await Task.Delay(120);

            var overlay = new SelectionWindow();
            bool? ok = overlay.ShowDialog();

            if (ok == true && overlay.SelectedRegionPx.HasValue)
            {
                if (updateFavorite)
                {
                    _settings.FavoriteRegion = overlay.SelectedRegionPx;
                    _settings.Save();
                    UpdateRegionInfo();
                }

                await Task.Delay(120);
                Bitmap raw = ScreenCapture.Capture(overlay.SelectedRegionPx.Value);
                await RecognizeFromBitmapAsync(raw);
            }
            else if (wasVisible)
            {
                ShowWindow();
            }
        }

        private async Task RecognizeFavoriteAsync()
        {
            if (_busy) return;
            if (!_settings.FavoriteRegion.HasValue)
            {
                ShowWindow();
                SetStatus("Сначала выделите область («Выделить область»).");
                return;
            }

            Hide();
            await Task.Delay(150);
            SetStatus("Захватываю выбранную область экрана…");
            Bitmap raw = ScreenCapture.Capture(_settings.FavoriteRegion.Value);
            await RecognizeFromBitmapAsync(raw);
        }

        private async Task RecognizeFromFileAsync()
        {
            if (_busy) return;

            var dlg = new OpenFileDialog
            {
                Title = "Выберите изображение",
                Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|Все файлы|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;

            Bitmap source;
            try
            {
                using (var tmp = (Bitmap)System.Drawing.Image.FromFile(dlg.FileName))
                    source = new Bitmap(tmp);
            }
            catch (Exception ex)
            {
                SetStatus("Не удалось открыть файл: " + ex.Message);
                return;
            }

            await RecognizeFromBitmapAsync(source);
        }

        private async Task RecognizeFromClipboardAsync()
        {
            if (_busy) return;

            System.Drawing.Image img = null;
            try { img = Forms.Clipboard.GetImage(); } catch { }

            if (img == null)
            {
                SetStatus("В буфере обмена нет изображения. Скопируйте картинку (напр. Win+Shift+S).");
                return;
            }

            await RecognizeFromBitmapAsync(new Bitmap(img));
        }

        /// <summary>Единый конвейер: предобработка + OCR. Освобождает переданный Bitmap.</summary>
        private async Task RecognizeFromBitmapAsync(Bitmap source)
        {
            if (_busy) { source.Dispose(); return; }

            _busy = true;
            SetBusyUi(true);
            _cts = new CancellationTokenSource();

            var opt = CurrentPreprocessOptions();
            string lang = _settings.Languages;
            var psm = (PageSegMode)_settings.Psm;
            bool autoOrient = _settings.AutoOrient;
            bool autoInvert = _settings.AutoInvert;
            var token = _cts.Token;
            if (_onnx != null) _onnx.RestrictCommon = _settings.RestrictChars; // фильтр редких символов

            // Авто-полярность: если фон тёмный (светлый текст на тёмном) — инвертируем ОДИН раз,
            // чтобы и нейросеть, и Tesseract видели тёмный текст на светлом (так оба точнее).
            if (autoInvert)
            {
                Bitmap norm = ImagePreprocessor.AutoPolarity(source);
                if (norm != null) { source.Dispose(); source = norm; }
            }

            // Запоминаем копию (уже нормализованного) исходника для предпросмотра предобработки.
            _lastSource?.Dispose();
            try { _lastSource = (Bitmap)source.Clone(); } catch { _lastSource = null; }

            // Нейросеть используем, только если выбрана и нужные модели на месте.
            string detPath = NeuralDetPath();
            string recPath = NeuralRecPath();
            string dictPath = NeuralDictPath();
            bool neuralReady = _onnx.DetPresent(detPath) && _onnx.RecPresent(recPath);
            bool useNeural = _settings.Engine == "neural" && neuralReady;

            if (_settings.Engine == "neural" && !neuralReady)
            {
                if (!_onnx.DetPresent(detPath))
                    SetStatus("Не найден детектор «" + CurrentModel().DetFile + "» в onnxmodels — использую Tesseract.");
                else
                    SetStatus("Не найдена модель «" + CurrentModel().RecFile + "» в onnxmodels — использую Tesseract.");
            }

            if (useNeural)
                SetStatus("Нейросеть PP-OCR: распознавание (первый запуск — загрузка модели)…");
            else
            {
                SetStatus(autoOrient ? "Распознавание (перебор ориентаций 0/90/180/270)…" : "Распознавание…");
            }

            try
            {
                OcrResult best;
                if (useNeural)
                {
                    // Предобработка для нейросети (после авто-полярности на входе):
                    // 1) увеличение (Scale) — помогает мелкому шрифту; 2) авто-выравнивание наклона.
                    // Далее внутри движка: авто-увеличение мелкого → порезка на слова → распознавание.
                    Bitmap ni = source;
                    bool ownsNi = false;
                    if (_settings.Scale > 1)
                    {
                        Bitmap up = ImagePreprocessor.UpscaleColor(source, _settings.Scale);
                        if (up != null) { ni = up; ownsNi = true; }
                    }
                    if (_settings.AutoDeskew)
                    {
                        Bitmap d = ImagePreprocessor.DeskewColor(ni);
                        if (d != null) { if (ownsNi) ni.Dispose(); ni = d; ownsNi = true; }
                    }
                    if (_settings.Denoise)
                    {
                        Bitmap dn = ImagePreprocessor.DenoiseColor(ni);
                        if (dn != null) { if (ownsNi) ni.Dispose(); ni = dn; ownsNi = true; }
                    }
                    if (_settings.Contrast)
                    {
                        Bitmap ct = ImagePreprocessor.ContrastStretchColor(ni);
                        if (ct != null) { if (ownsNi) ni.Dispose(); ni = ct; ownsNi = true; }
                    }
                    try
                    {
                        best = await Task.Run(() => _onnx.Recognize(ni, detPath, recPath, dictPath, token, _settings.AutoUpscale), token);
                    }
                    finally { if (ownsNi) ni.Dispose(); }
                }
                else
                {
                    // полярность уже нормализована выше -> Tesseract без двойного прохода (быстрее)
                    best = await Task.Run(() => RecognizeBest(source, opt, lang, psm, autoOrient, false, token), token);
                }

                ShowWindow();

                string text = best.Text ?? string.Empty;
                if (_settings.PostProcess) text = PostProcess(text);

                // Штрих-коды/QR — по исходному изображению (ZXing сам поворачивает/инвертирует).
                System.Collections.Generic.List<string> codes =
                    _settings.Barcodes ? BarcodeService.Decode(source) : new System.Collections.Generic.List<string>();

                string finalText = text;
                if (codes.Count > 0)
                {
                    string codeBlock = "Штрих-коды/QR:" + Environment.NewLine + string.Join(Environment.NewLine, codes);
                    finalText = string.IsNullOrWhiteSpace(text) ? codeBlock
                              : codeBlock + Environment.NewLine + Environment.NewLine + text;
                }

                SetResultText(finalText);

                if (string.IsNullOrWhiteSpace(finalText))
                {
                    ConfidenceText.Text = string.Empty;
                    SetStatus("Текст не распознан. Откройте «Предобработка…» и подберите настройки (часто помогает увеличение ×3–4 и проверка инверсии).");
                }
                else
                {
                    AddHistory(finalText, best.Confidence);
                    ConfidenceText.Text = string.Format("Уверенность ~{0:0}% · символов: {1}",
                        best.Confidence * 100, finalText.Length);
                    string st = "Готово. " + ConfidenceText.Text;
                    if (codes.Count > 0) st += " · кодов: " + codes.Count;
                    if (_settings.AutoCopy && TryCopy(finalText)) st += " · скопировано в буфер";
                    SetStatus(st);

                    _tray.ShowBalloonTip(1500, "OCR Capture",
                        _settings.AutoCopy ? "Текст распознан и скопирован." : "Текст распознан.",
                        Forms.ToolTipIcon.Info);
                }
            }
            catch (OperationCanceledException)
            {
                ShowWindow();
                SetStatus("Распознавание отменено.");
            }
            catch (Exception ex)
            {
                ShowWindow();
                string detail = FlattenError(ex);
                SetStatus("Ошибка: " + detail);
                MessageBox.Show(this, BuildErrorMessage(detail),
                    "OCR Capture", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                source.Dispose();
                if (_cts != null) { _cts.Dispose(); _cts = null; }
                _busy = false;
                SetBusyUi(false);
            }
        }

        /// <summary>
        /// Предобработка + OCR. Перебирает ориентации (0/90/180/270) и полярности
        /// (обычная/инверсия) при включённых опциях, выбирает лучший результат по
        /// «оценке» (уверенность + объём осмысленного текста).
        /// </summary>
        private OcrResult RecognizeBest(Bitmap source, PreprocessOptions opt, string lang,
                                        PageSegMode psm, bool autoOrient, bool autoInvert, CancellationToken token)
        {
            int[] orientations = autoOrient ? new[] { 0, 90, 180, 270 } : new[] { 0 };
            bool[] polarities = autoInvert ? new[] { false, true } : new[] { false };

            OcrResult best = new OcrResult(string.Empty, -1f);

            foreach (int rot in orientations)
            {
                token.ThrowIfCancellationRequested();

                var localOpt = new PreprocessOptions
                {
                    Scale = opt.Scale,
                    RotateDegrees = opt.RotateDegrees + rot,
                    Denoise = opt.Denoise,
                    Contrast = opt.Contrast,
                    AutoDeskew = opt.AutoDeskew,
                    Binarize = opt.Binarize
                };

                using (var prepared = ImagePreprocessor.Prepare(source, localOpt))
                {
                    foreach (bool inv in polarities)
                    {
                        token.ThrowIfCancellationRequested();

                        Bitmap img = inv ? ImagePreprocessor.Invert(prepared) : prepared;
                        try
                        {
                            OcrResult res = _ocr.Recognize(img, lang, psm);
                            if (Score(res) > Score(best)) best = res;
                        }
                        finally
                        {
                            if (inv) img.Dispose();
                        }
                    }
                }
            }
            return best;
        }

        private static double Score(OcrResult r)
        {
            if (r.Confidence < 0) return -1;
            return r.Confidence * 100.0 + Math.Min(CountAlphaNum(r.Text), 300) * 0.15;
        }

        private static int CountAlphaNum(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 0;
            foreach (char c in s) if (char.IsLetterOrDigit(c)) n++;
            return n;
        }

        private PreprocessOptions CurrentPreprocessOptions()
        {
            return new PreprocessOptions
            {
                Scale = _settings.Scale,
                RotateDegrees = _settings.RotateDegrees,
                Denoise = _settings.Denoise,
                Contrast = _settings.Contrast,
                AutoDeskew = _settings.AutoDeskew,
                Binarize = (BinarizeMode)_settings.BinarizeMode
            };
        }

        // --- Предпросмотр предобработки ---------------------------------------

        private void ShowPreprocessPreview()
        {
            if (_lastSource == null)
            {
                SetStatus("Нет исходного изображения — сначала что-нибудь распознайте или откройте «Из файла…».");
                return;
            }

            try
            {
                string path = Path.Combine(Path.GetTempPath(), "ocr_preview.png");

                bool neural = _settings.Engine == "neural" && _onnx.DetPresent(NeuralDetPath()) && _onnx.RecPresent(NeuralRecPath());
                if (neural)
                {
                    // Что реально видит нейросеть: цвет + увеличение + авто-наклон, БЕЗ бинаризации.
                    Bitmap ni = _lastSource; bool owns = false;
                    if (_settings.Scale > 1)
                    {
                        var up = ImagePreprocessor.UpscaleColor(_lastSource, _settings.Scale);
                        if (up != null) { ni = up; owns = true; }
                    }
                    if (_settings.AutoDeskew)
                    {
                        var d = ImagePreprocessor.DeskewColor(ni);
                        if (d != null) { if (owns) ni.Dispose(); ni = d; owns = true; }
                    }
                    try { ni.Save(path, System.Drawing.Imaging.ImageFormat.Png); }
                    finally { if (owns) ni.Dispose(); }
                }
                else
                {
                    // Что видит Tesseract: общая предобработка (увеличение, наклон, бинаризация и т.д.).
                    using (var prepared = ImagePreprocessor.Prepare(_lastSource, CurrentPreprocessOptions()))
                        prepared.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }

                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;     // не держим файл заблокированным
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bi.UriSource = new Uri(path);
                bi.EndInit();

                var image = new System.Windows.Controls.Image
                {
                    Source = bi,
                    Stretch = System.Windows.Media.Stretch.Uniform,   // вписываем в окно
                    Margin = new Thickness(8)
                };
                // Viewbox масштабирует картинку под размер окна (увеличивает мелкие, ужимает крупные).
                var box = new Viewbox { Child = image, Stretch = System.Windows.Media.Stretch.Uniform };

                // Размер окна — по картинке: маленькие увеличиваем (до ×3), большие вписываем в экран.
                double iw = Math.Max(1, bi.PixelWidth), ih = Math.Max(1, bi.PixelHeight);
                double maxW = SystemParameters.WorkArea.Width * 0.92;
                double maxH = SystemParameters.WorkArea.Height * 0.92;
                double k = Math.Min(maxW / iw, maxH / ih);
                if (k > 3) k = 3;
                double winW = Math.Max(440, Math.Min(maxW, iw * k)) + 16;
                double winH = Math.Max(320, Math.Min(maxH, ih * k)) + 40;

                var win = new Window
                {
                    Title = "Предобработка — что «видит» OCR (текущие настройки)",
                    Width = winW, Height = winH, Owner = this, Content = box,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Background = (System.Windows.Media.Brush)(Application.Current.TryFindResource("WindowBg") ?? System.Windows.Media.Brushes.White)
                };
                win.Show();
                SetStatus("Показана предобработка. Подберите настройки и повторите распознавание.");
            }
            catch (Exception ex)
            {
                SetStatus("Не удалось показать предобработку: " + ex.Message);
            }
        }

        // --- Постобработка результата -----------------------------------------

        // Чистит пробелы и, в «кодовых» токенах (где много цифр), правит похожие
        // символы: O/О→0, I/l/|→1, З→3, B→8, S→5. Обычные слова не трогает.
        private static string PostProcess(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = System.Text.RegularExpressions.Regex.Replace(lines[i], "[ \\t]{2,}", " ").TrimEnd();
                string[] tok = line.Split(' ');
                for (int t = 0; t < tok.Length; t++) tok[t] = FixCodeToken(tok[t]);
                lines[i] = string.Join(" ", tok);
            }
            return string.Join(Environment.NewLine, lines);
        }

        private static string FixCodeToken(string tok)
        {
            if (tok.Length < 2) return tok;
            int digits = 0, letters = 0;
            foreach (char c in tok) { if (char.IsDigit(c)) digits++; else if (char.IsLetter(c)) letters++; }
            if (digits == 0 || digits < letters) return tok; // это слово, а не код — не трогаем
            var sb = new System.Text.StringBuilder(tok.Length);
            foreach (char c in tok)
            {
                switch (c)
                {
                    case 'O': case 'o': case 'О': case 'о': sb.Append('0'); break;
                    case 'I': case 'l': case '|': case 'І': sb.Append('1'); break;
                    case 'З': sb.Append('3'); break;
                    case 'B': sb.Append('8'); break;
                    case 'S': sb.Append('5'); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // --- История сеанса ---------------------------------------------------

        private void AddHistory(string text, float confidence)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            _history.Add(new HistoryItem { When = DateTime.Now, Confidence = confidence, Text = text });
        }

        private void OnHistoryClick(object sender, RoutedEventArgs e) => ShowHistoryWindow();

        private void ShowHistoryWindow()
        {
            if (_history.Count == 0) { SetStatus("История сеанса пока пуста."); return; }

            var list = new System.Windows.Controls.ListBox { Margin = new Thickness(0) };
            for (int i = _history.Count - 1; i >= 0; i--) // новые сверху
            {
                var h = _history[i];
                string preview = h.Text.Replace("\r", " ").Replace("\n", " ");
                if (preview.Length > 80) preview = preview.Substring(0, 80) + "…";
                list.Items.Add(new System.Windows.Controls.ListBoxItem
                {
                    Content = h.When.ToString("HH:mm:ss") + "  ·  " + preview,
                    Tag = h.Text
                });
            }

            var full = new TextBox
            {
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Height = 150, Margin = new Thickness(0, 8, 0, 8)
            };
            list.SelectionChanged += (s, ev) =>
            {
                var it = list.SelectedItem as System.Windows.Controls.ListBoxItem;
                full.Text = it != null ? (string)it.Tag : string.Empty;
            };

            var copyBtn = new Button { Content = "Копировать выбранное", Margin = new Thickness(0, 0, 8, 0) };
            copyBtn.Click += (s, ev) => { if (!string.IsNullOrEmpty(full.Text)) TryCopy(full.Text); };
            var exportBtn = new Button { Content = "Экспорт в .txt", Margin = new Thickness(0, 0, 8, 0) };
            exportBtn.Click += (s, ev) => ExportHistory();
            var clearBtn = new Button { Content = "Очистить" };
            clearBtn.Click += (s, ev) => { _history.Clear(); SetStatus("История очищена."); };

            var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            buttons.Children.Add(copyBtn); buttons.Children.Add(exportBtn); buttons.Children.Add(clearBtn);

            var grid = new System.Windows.Controls.DockPanel { Margin = new Thickness(12) };
            System.Windows.Controls.DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom);
            System.Windows.Controls.DockPanel.SetDock(full, System.Windows.Controls.Dock.Bottom);
            grid.Children.Add(buttons);
            grid.Children.Add(full);
            grid.Children.Add(list); // заполняет остаток

            var win = new Window
            {
                Title = "История сеанса", Width = 620, Height = 560, Owner = this, Content = grid,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (System.Windows.Media.Brush)(Application.Current.TryFindResource("WindowBg") ?? System.Windows.Media.Brushes.White)
            };
            win.Show();
        }

        private void ExportHistory()
        {
            try
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Экспорт истории", Filter = "Текстовый файл (*.txt)|*.txt",
                    FileName = "ocr_history_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".txt"
                };
                if (dlg.ShowDialog(this) != true) return;
                var sb = new System.Text.StringBuilder();
                foreach (var h in _history)
                {
                    sb.AppendLine("=== " + h.When.ToString("yyyy-MM-dd HH:mm:ss") +
                                  string.Format("  (уверенность ~{0:0}%)", h.Confidence * 100));
                    sb.AppendLine(h.Text);
                    sb.AppendLine();
                }
                File.WriteAllText(dlg.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                SetStatus("История сохранена: " + dlg.FileName);
            }
            catch (Exception ex) { SetStatus("Не удалось сохранить историю: " + ex.Message); }
        }

        // --- Справочник / FAQ -------------------------------------------------

        private void OnHelpClick(object sender, RoutedEventArgs e) => ShowHelpWindow();

        private void ShowHelpWindow()
        {
            string guide =
                            "OCR Capture — краткий справочник\r\n" +
                            "================================\r\n\r\n" +
                            "ЧТО ЭТО\r\n" +
                            "Программа распознаёт текст с экрана, из файла или из буфера обмена. Работает\r\n" +
                            "полностью локально — данные никуда не отправляются.\r\n\r\n" +
                            "КАК РАСПОЗНАТЬ\r\n" +
                            "• «Выделить область» — задать область экрана, затем «Распознать область».\r\n" +
                            "• Глобальный хоткей (по умолчанию Ctrl+R) — быстро запустить распознавание.\r\n" +
                            "• «Из файла…» — выбрать картинку. «Из буфера (картинка)» — распознать скриншот из буфера.\r\n\r\n" +
                            "КАКОЙ СПОСОБ ВЫБРАТЬ (поле «Способ»)\r\n" +
                            "• Tesseract — для обычного текста (рус./англ.), быстрый. Для русского ставьте язык rus+eng.\r\n" +
                            "• Нейросеть PP-OCR — для этикеток, кодов, символов, фото с наклоном/бликами. Точнее.\r\n\r\n" +
                            "МОДЕЛИ НЕЙРОСЕТИ (поле «Нейро-модель»)\r\n" +
                            "• EN — латиница, цифры, коды (по умолчанию).\r\n" +
                            "• RU — латиница, кириллица, цифры (мультиязычная).\r\n" +
                            "• «Модели…» — окно управления: добавить свою ONNX-модель PP-OCR и словарь, переименовать, сменить словарь, удалить.\r\n" +
                            "• «Только латиница, кириллица, цифры и знаки» — убирает из результата редкие символы (иероглифы, эмодзи).\r\n\r\n" +
                            "ЕСЛИ РАСПОЗНАЁТ ПЛОХО\r\n" +
                            "• Мелкий шрифт (теряются пробелы) — работает «Авто-увеличение мелкого текста»; можно ещё поднять «Увеличение» ×2–×3.\r\n" +
                            "• Наклонённое фото — включите «Авто-выравнивание наклона».\r\n" +
                            "• Светлый текст на тёмном фоне — исправляется автоматически («Авто-инверсия», для обоих движков).\r\n" +
                            "• Кнопка «Предобработка…» показывает, что именно «видит» движок.\r\n\r\n" +
                            "ШТРИХ-КОДЫ, КОДЫ, ИСТОРИЯ\r\n" +
                            "• «Искать штрих-коды и QR» — коды на наклейке декодируются точно (по умолчанию выкл. — заметно медленнее).\r\n" +
                            "• «Исправлять коды (O→0, I→1)» — чинит частые ошибки в числовых кодах и лишние пробелы.\r\n" +
                            "• «История…» — список распознаваний за сеанс: копирование и экспорт в .txt.\r\n\r\n" +
                            "РЕЗУЛЬТАТ\r\n" +
                            "• «Копировать текст», «Отправить на почту».\r\n" +
                            "• «Сохранять историю» — новые результаты добавляются к предыдущим (сбор текста по частям).\r\n" +
                            "• Рядом показывается уверенность распознавания.\r\n\r\n" +
                            "ИНТЕРФЕЙС\r\n" +
                            "• Кнопка «Тёмная/Светлая тема» — переключение оформления.\r\n" +
                            "• Видны только настройки выбранного способа распознавания.\r\n" +
                            "• Окно сворачивается в трей; повторный запуск разворачивает уже открытое окно.";

            var box = new TextBox
            {
                Text = guide,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(14),
                FontSize = 13
            };
            var br = Application.Current;
            if (br != null)
            {
                box.Background = (System.Windows.Media.Brush)(br.TryFindResource("PanelBg") ?? System.Windows.Media.Brushes.White);
                box.Foreground = (System.Windows.Media.Brush)(br.TryFindResource("TextFg") ?? System.Windows.Media.Brushes.Black);
            }
            var win = new Window
            {
                Title = "Справочник",
                Width = 640, Height = 620, Owner = this, Content = box,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (System.Windows.Media.Brush)(Application.Current.TryFindResource("WindowBg") ?? System.Windows.Media.Brushes.White)
            };
            win.Show();
        }

        // --- Окно / трей -------------------------------------------------------

        public void BringToFront() => ShowWindow();

        private void ShowWindow()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray)
                Hide();
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_reallyExit) return;
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(1500, "OCR Capture",
                "Программа свёрнута в трей. Меню — правым кликом по значку.",
                Forms.ToolTipIcon.Info);
        }

        private void ExitApp()
        {
            _reallyExit = true;
            _cts?.Cancel();
            _settings.Save();
            _tray.Visible = false;
            _tray.Dispose();
            _hotkey?.Dispose();
            _ocr.Dispose();
            _onnx?.Dispose();
            _lastSource?.Dispose();
            Application.Current.Shutdown();
        }

        // --- Вспомогательное ---------------------------------------------------

        private bool TryCopy(string text)
        {
            try { Clipboard.SetText(text); return true; }
            catch { return false; }
        }

        private void UpdateRegionInfo()
        {
            if (_settings.FavoriteRegion.HasValue)
            {
                var r = _settings.FavoriteRegion.Value;
                RegionInfo.Text = string.Format(
                    "Область: X={0}, Y={1}, ширина={2}, высота={3} (пиксели экрана)",
                    r.X, r.Y, r.Width, r.Height);
            }
            else
            {
                RegionInfo.Text = "Область не задана — нажмите «Выделить область».";
            }
        }

        private void SetStatus(string text) => StatusText.Text = text;

        private void SetBusyUi(bool busy)
        {
            SelectBtn.IsEnabled = !busy;
            RecognizeBtn.IsEnabled = !busy;
            FromFileBtn.IsEnabled = !busy;
            FromClipBtn.IsEnabled = !busy;
            PreviewBtn.IsEnabled = !busy;
            CancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
