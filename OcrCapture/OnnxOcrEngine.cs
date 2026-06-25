using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace OcrCapture
{
    /// <summary>
    /// Нейросетевое распознавание (PaddleOCR PP-OCR) через ONNX Runtime, локально.
    /// Детектор текста (DBNet) общий; модель распознавания выбирается и кэшируется.
    /// Боксы строк выделяются как ОРИЕНТИРОВАННЫЕ прямоугольники (выпуклая оболочка →
    /// минимальный повёрнутый прямоугольник → расширение → выпрямление по 4 углам),
    /// что заметно повышает точность на наклонённых и плотных надписях.
    /// </summary>
    internal sealed class OnnxOcrEngine : IDisposable
    {
        private readonly object _gate = new object();

        private readonly Dictionary<string, InferenceSession> _detCache = new Dictionary<string, InferenceSession>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RecModel> _recCache = new Dictionary<string, RecModel>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Ограничивать вывод латиницей/кириллицей/цифрами/знаками (убирает редкие иероглифы/эмодзи).</summary>
        public bool RestrictCommon = true;

        private const int DetLimitSide = 960;
        private const int DetMaxSide = 2000;
        private const float DetThresh = 0.3f;
        private const float BoxThresh = 0.5f;
        private const double UnclipRatio = 1.6;
        private const int RecHeightDefault = 48;

        public OnnxOcrEngine(string modelDir)
        {
            ModelDir = modelDir;
        }

        public string ModelDir { get; }
        public bool DetPresent(string detPath) => File.Exists(detPath);
        public bool RecPresent(string recPath) => File.Exists(recPath);

        /// <summary>Распознать: свой детектор + распознаватель + словарь у каждого варианта.</summary>
        public OcrResult Recognize(Bitmap source, string detPath, string recPath, string dictPath, CancellationToken token, bool autoUpscale = false)
        {
            lock (_gate)
            {
                var det = GetDet(detPath);
                return RecognizeCore(source, det, new[] { GetRec(recPath, dictPath) }, token, autoUpscale, 0);
            }
        }

        private InferenceSession GetDet(string detPath)
        {
            InferenceSession s;
            if (_detCache.TryGetValue(detPath, out s)) return s;
            if (!File.Exists(detPath))
                throw new FileNotFoundException("Не найден детектор: " + detPath);
            try { s = new InferenceSession(detPath, MakeSessionOptions()); }
            catch { s = new InferenceSession(detPath, new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL }); }
            _detCache[detPath] = s;
            return s;
        }

        private OcrResult RecognizeCore(Bitmap source, InferenceSession det, RecModel[] recs, CancellationToken token, bool autoUpscale, int pass)
        {
            token.ThrowIfCancellationRequested();

            int mapW, mapH; double sx, sy;
            float[] prob = RunDetector(det, source, out mapW, out mapH, out sx, out sy);

            var quads = ExtractQuads(prob, mapW, mapH, sx, sy, source.Width, source.Height);
            if (quads.Count == 0) return new OcrResult(string.Empty, 0f);

            // Авто-увеличение мелкого текста: если строки низкие — увеличиваем и
            // перезапускаем ОДИН раз (помогает различать пробелы).
            if (autoUpscale && pass == 0)
            {
                var hs = quads.Select(q => q.Height).OrderBy(v => v).ToList();
                float median = hs[hs.Count / 2];
                if (median > 0 && median < 26f)
                {
                    int factor = (int)Math.Round(30.0 / median);
                    if (factor < 2) factor = 2;
                    if (factor > 3) factor = 3;
                    using (var up = ImagePreprocessor.UpscaleColor(source, factor))
                    {
                        if (up != null) return RecognizeCore(up, det, recs, token, false, 1);
                    }
                }
            }

            var lines = new List<RecLine>();
            foreach (var q in quads)
            {
                token.ThrowIfCancellationRequested();
                using (var crop = CropQuad(source, q.Corners))
                {
                    if (crop == null) continue;
                    float conf;
                    string text = RecognizeLine(recs, crop, out conf);
                    if (string.IsNullOrWhiteSpace(text) || conf < 0.5f) continue;
                    lines.Add(new RecLine { Text = text.Trim(), Confidence = conf, CenterY = q.CenterY, Height = q.Height, Left = q.Left });
                }
            }
            if (lines.Count == 0) return new OcrResult(string.Empty, 0f);

            return new OcrResult(AssembleText(lines), lines.Average(r => r.Confidence));
        }

        // --- Загрузка моделей --------------------------------------------------

        // Уровень оптимизации EXTENDED (а не ALL) отключает layout/NCHWc-преобразования,
        // которые на серверных PP-OCR-моделях дают ошибку "NchwcConv ... shape must match".
        // Фьюзы при этом сохраняются, потеря скорости минимальна.
        private static SessionOptions MakeSessionOptions()
        {
            var so = new SessionOptions();
            so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED;
            return so;
        }

        private RecModel GetRec(string recPath, string dictPath)
        {
            RecModel m;
            if (_recCache.TryGetValue(recPath, out m)) return m;
            if (!File.Exists(recPath))
                throw new FileNotFoundException("Не найдена модель распознавания: " + recPath);

            InferenceSession session;
            try
            {
                session = new InferenceSession(recPath, MakeSessionOptions());
            }
            catch
            {
                // запасной вариант: полностью без оптимизаций (на случай несовместимых моделей)
                var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
                session = new InferenceSession(recPath, so);
            }
            int recH = RecInputHeight(session);
            int classes = GetClassCount(session, recH);
            string[] dict = BuildDictionary(session, dictPath, classes);
            bool[] allowed = new bool[dict.Length];
            for (int i = 0; i < dict.Length; i++)
                allowed[i] = dict[i] == null || dict[i].Length == 0 || IsCommonChar(dict[i][0]);
            m = new RecModel { Session = session, Dict = dict, Allowed = allowed, Height = recH };
            _recCache[recPath] = m;
            return m;
        }

        // Ожидаемая высота входа распознавателя (из метаданных модели), иначе 48.
        // Разные модели (mobile/server/V6) могут требовать разную высоту — иначе ошибка форм.
        private static int RecInputHeight(InferenceSession s)
        {
            try
            {
                var dims = s.InputMetadata.Values.First().Dimensions; // [-1,3,H,W]
                if (dims.Length >= 3 && dims[2] > 0) return dims[2];
            }
            catch { }
            return RecHeightDefault;
        }

        // Ожидаемая фиксированная ширина входа (если задана), иначе -1 (динамическая).
        private static int RecInputWidth(InferenceSession s)
        {
            try
            {
                var dims = s.InputMetadata.Values.First().Dimensions; // [-1,3,H,W]
                if (dims.Length >= 4 && dims[3] > 0) return dims[3];
            }
            catch { }
            return -1;
        }

        private static int GetClassCount(InferenceSession rec, int recH)
        {
            var dims = rec.OutputMetadata.Values.First().Dimensions;
            int c = dims[dims.Length - 1];
            if (c > 1) return c;
            string inName = rec.InputMetadata.Keys.First();
            var dummy = new DenseTensor<float>(new float[3 * recH * 32], new[] { 1, 3, recH, 32 });
            using (var r = rec.Run(new[] { NamedOnnxValue.CreateFromTensor(inName, dummy) }))
            {
                var d = r.First().AsTensor<float>().Dimensions;
                return d[d.Length - 1];
            }
        }

        private string[] BuildDictionary(InferenceSession rec, string dictPath, int classes)
        {
            string[] baseChars = null;
            string embedded;
            if (rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out embedded) && !string.IsNullOrEmpty(embedded))
                baseChars = embedded.Replace("\r\n", "\n").Split('\n');
            else if (!string.IsNullOrEmpty(dictPath) && File.Exists(dictPath))
                baseChars = File.ReadAllLines(dictPath);

            if (baseChars == null)
                throw new InvalidOperationException("Для модели распознавания нет словаря: ни в метаданных, ни файла " + (dictPath ?? "(не задан)") + ".");

            var dict = new string[classes];
            dict[0] = null; // blank
            for (int i = 0; i < baseChars.Length && i + 1 < classes; i++)
                dict[i + 1] = baseChars[i];
            if (classes == baseChars.Length + 2)
                dict[classes - 1] = " ";
            return dict;
        }

        // --- Детектор ----------------------------------------------------------

        private float[] RunDetector(InferenceSession det, Bitmap source, out int mapW, out int mapH, out double sx, out double sy)
        {
            int w = source.Width, h = source.Height;
            double ratio = Math.Max(DetLimitSide / (double)Math.Min(w, h), 1.0);
            if (Math.Max(w, h) * ratio > DetMaxSide) ratio = DetMaxSide / (double)Math.Max(w, h);
            int nw = Math.Max(32, (int)(Math.Round(w * ratio / 32.0) * 32));
            int nh = Math.Max(32, (int)(Math.Round(h * ratio / 32.0) * 32));

            float[] input = ToTensorData(source, nw, nh, 0.5f, 0.5f);
            var tensor = new DenseTensor<float>(input, new[] { 1, 3, nh, nw });
            string inName = det.InputMetadata.Keys.First();
            using (var results = det.Run(new[] { NamedOnnxValue.CreateFromTensor(inName, tensor) }))
            {
                var outT = results.First().AsTensor<float>();
                var dims = outT.Dimensions; // [1,1,H,W]
                mapH = dims[2]; mapW = dims[3];
                float[] prob = new float[mapW * mapH];
                ((DenseTensor<float>)outT).Buffer.Span.Slice(0, prob.Length).CopyTo(prob);
                sx = w / (double)mapW;
                sy = h / (double)mapH;
                return prob;
            }
        }

        // Связные компоненты -> для каждой: оболочка, минимальный повёрнутый прямоугольник,
        // расширение (unclip), 4 угла в координатах изображения.
        private List<Quad> ExtractQuads(float[] prob, int w, int h, double sx, double sy, int origW, int origH)
        {
            bool[] mask = new bool[w * h];
            for (int i = 0; i < mask.Length; i++) mask[i] = prob[i] > DetThresh;

            int[] labels = new int[w * h];
            var parent = new List<int> { 0 };
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    if (!mask[idx]) continue;
                    int best = 0;
                    best = Consider(labels, mask, w, x - 1, y, best, parent);
                    best = Consider(labels, mask, w, x, y - 1, best, parent);
                    best = Consider(labels, mask, w, x - 1, y - 1, best, parent);
                    best = Consider(labels, mask, w, x + 1, y - 1, best, parent);
                    if (best == 0) { best = parent.Count; parent.Add(best); }
                    labels[idx] = best;
                }
            }

            var pixels = new Dictionary<int, List<Point>>();
            var scoreSum = new Dictionary<int, double>();
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    if (!mask[idx]) continue;
                    int root = Find(parent, labels[idx]);
                    List<Point> list;
                    if (!pixels.TryGetValue(root, out list)) { list = new List<Point>(); pixels[root] = list; scoreSum[root] = 0; }
                    list.Add(new Point(x, y));
                    scoreSum[root] += prob[idx];
                }
            }

            var quads = new List<Quad>();
            foreach (var kv in pixels)
            {
                var pts = kv.Value;
                if (pts.Count < 6) continue;
                if (scoreSum[kv.Key] / pts.Count < BoxThresh) continue;

                var hull = ConvexHull(pts);
                if (hull.Count < 3) continue;

                PointF center; double bw, bh, ang;
                MinAreaRect(hull, out center, out bw, out bh, out ang);
                if (bw < 2 || bh < 2) continue;

                double dist = (bw * bh) * UnclipRatio / (2.0 * (bw + bh));
                double ew = bw + 2 * dist, eh = bh + 2 * dist;

                var corners = BoxPoints(center, ew, eh, ang);
                // в координаты изображения + клампинг
                for (int i = 0; i < 4; i++)
                {
                    corners[i].X = (float)Clamp(corners[i].X * sx, 0, origW - 1);
                    corners[i].Y = (float)Clamp(corners[i].Y * sy, 0, origH - 1);
                }
                var ordered = OrderPoints(corners);

                float minY = ordered.Min(p => p.Y), maxY = ordered.Max(p => p.Y), minX = ordered.Min(p => p.X);
                quads.Add(new Quad { Corners = ordered, CenterY = (minY + maxY) / 2f, Height = maxY - minY, Left = minX });
            }
            return quads;
        }

        private static int Consider(int[] labels, bool[] mask, int w, int x, int y, int best, List<int> parent)
        {
            if (x < 0 || y < 0 || x >= w) return best;
            int idx = y * w + x;
            if (idx >= labels.Length || !mask[idx]) return best;
            int lab = labels[idx];
            if (lab == 0) return best;
            if (best == 0) return lab;
            Union(parent, best, lab);
            return Math.Min(Find(parent, best), Find(parent, lab));
        }

        private static int Find(List<int> parent, int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        private static void Union(List<int> parent, int a, int b) { a = Find(parent, a); b = Find(parent, b); if (a == b) return; if (a < b) parent[b] = a; else parent[a] = b; }

        // --- Геометрия (минимальный повёрнутый прямоугольник) ------------------

        private static List<PointF> ConvexHull(List<Point> ptsIn)
        {
            var pts = ptsIn.Select(p => new PointF(p.X, p.Y)).Distinct().ToList();
            if (pts.Count < 3) return pts;
            pts.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var hull = new List<PointF>();
            // нижняя оболочка
            foreach (var p in pts)
            {
                while (hull.Count >= 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            // верхняя оболочка
            int lower = hull.Count + 1;
            for (int i = pts.Count - 2; i >= 0; i--)
            {
                var p = pts[i];
                while (hull.Count >= lower && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
            return hull;
        }

        private static double Cross(PointF o, PointF a, PointF b)
            => (a.X - o.X) * (double)(b.Y - o.Y) - (a.Y - o.Y) * (double)(b.X - o.X);

        // Вращающиеся калиперы: минимальный по площади прямоугольник имеет сторону вдоль ребра оболочки.
        private static void MinAreaRect(List<PointF> hull, out PointF center, out double width, out double height, out double angle)
        {
            double bestArea = double.MaxValue;
            angle = 0; width = 0; height = 0; center = new PointF();
            int n = hull.Count;
            for (int i = 0; i < n; i++)
            {
                PointF p0 = hull[i], p1 = hull[(i + 1) % n];
                double a = Math.Atan2(p1.Y - p0.Y, p1.X - p0.X);
                double ca = Math.Cos(a), sa = Math.Sin(a);
                double minx = double.MaxValue, miny = double.MaxValue, maxx = double.MinValue, maxy = double.MinValue;
                for (int j = 0; j < n; j++)
                {
                    double rx = hull[j].X * ca + hull[j].Y * sa;       // поворот на -a
                    double ry = -hull[j].X * sa + hull[j].Y * ca;
                    if (rx < minx) minx = rx; if (rx > maxx) maxx = rx;
                    if (ry < miny) miny = ry; if (ry > maxy) maxy = ry;
                }
                double area = (maxx - minx) * (maxy - miny);
                if (area < bestArea)
                {
                    bestArea = area;
                    width = maxx - minx; height = maxy - miny; angle = a;
                    double cxr = (minx + maxx) / 2, cyr = (miny + maxy) / 2;
                    center = new PointF((float)(cxr * ca - cyr * sa), (float)(cxr * sa + cyr * ca)); // поворот назад на +a
                }
            }
        }

        private static PointF[] BoxPoints(PointF c, double w, double h, double ang)
        {
            double ca = Math.Cos(ang), sa = Math.Sin(ang), hw = w / 2, hh = h / 2;
            double[,] d = { { -hw, -hh }, { hw, -hh }, { hw, hh }, { -hw, hh } };
            var r = new PointF[4];
            for (int i = 0; i < 4; i++)
                r[i] = new PointF((float)(c.X + d[i, 0] * ca - d[i, 1] * sa), (float)(c.Y + d[i, 0] * sa + d[i, 1] * ca));
            return r;
        }

        private static PointF[] OrderPoints(PointF[] p)
        {
            // tl=min(x+y), br=max(x+y), tr=min(y-x), bl=max(y-x)
            int tl = 0, br = 0, tr = 0, bl = 0;
            double sMin = double.MaxValue, sMax = double.MinValue, dMin = double.MaxValue, dMax = double.MinValue;
            for (int i = 0; i < 4; i++)
            {
                double s = p[i].X + p[i].Y, dd = p[i].Y - p[i].X;
                if (s < sMin) { sMin = s; tl = i; }
                if (s > sMax) { sMax = s; br = i; }
                if (dd < dMin) { dMin = dd; tr = i; }
                if (dd > dMax) { dMax = dd; bl = i; }
            }
            return new[] { p[tl], p[tr], p[br], p[bl] };
        }

        // --- Распознаватель ----------------------------------------------------

        // --- Распознавание строки с восстановлением пробелов ------------------
        // PP-OCR ненадёжно ставит пробелы. Поэтому строку режем на СЛОВА по
        // реальным промежуткам в изображении (вертикальный профиль чернил),
        // распознаём слова отдельно и склеиваем пробелом.

        private string RecognizeLine(RecModel[] recs, Bitmap line, out float confidence)
        {
            int w, h;
            byte[] g = ToGray(line, out w, out h);
            if (w < 6 || h < 6) return RecognizeBestOf(recs, line, out confidence);

            int thr = Otsu(g);
            long dark = 0;
            for (int k = 0; k < g.Length; k++) if (g[k] <= thr) dark++;
            bool inkDark = dark <= (long)g.Length / 2; // чернила = меньшинство (устойчиво к полярности)

            // вертикальная обрезка по строкам с текстом
            int r0 = 0, r1 = h - 1, top = -1, bot = -1;
            int rthr = (int)(0.04 * w);
            for (int y = 0; y < h; y++)
            {
                int row = y * w, cnt = 0;
                for (int x = 0; x < w; x++) { bool ik = (g[row + x] <= thr) == inkDark; if (ik) cnt++; }
                if (cnt > rthr) { if (top < 0) top = y; bot = y; }
            }
            if (top >= 0 && bot > top) { r0 = Math.Max(0, top - 1); r1 = Math.Min(h - 1, bot + 1); }
            int th = r1 - r0 + 1;

            // столбцовый профиль чернил внутри текстовой полосы
            bool[] ink = new bool[w];
            int cthr = (int)(0.05 * th); if (cthr < 1) cthr = 1;
            for (int x = 0; x < w; x++)
            {
                int cnt = 0;
                for (int y = r0; y <= r1; y++) { bool ik = (g[y * w + x] <= thr) == inkDark; if (ik) cnt++; }
                ink[x] = cnt > cthr;
            }

            // медиана внутренних промежутков -> адаптивный порог пробела
            var gaps = new System.Collections.Generic.List<int>();
            int p = 0;
            while (p < w)
            {
                if (ink[p]) { p++; continue; }
                int q = p; while (q < w && !ink[q]) q++;
                if (p > 0 && q < w) gaps.Add(q - p);
                p = q;
            }
            int med = 1;
            if (gaps.Count > 0) { gaps.Sort(); med = gaps[gaps.Count / 2]; }
            int gapThr = Math.Max(Math.Max((int)(0.30 * th), med * 22 / 10), 3);

            // разбиение на слова
            var words = new System.Collections.Generic.List<int[]>();
            int i = 0;
            while (i < w)
            {
                if (!ink[i]) { i++; continue; }
                int j = i;
                while (j < w)
                {
                    if (ink[j]) { j++; continue; }
                    int k = j; while (k < w && !ink[k]) k++;
                    if (k - j >= gapThr || k >= w) break;
                    j = k;
                }
                words.Add(new[] { i, j }); i = j;
            }

            // Гибрид: сперва распознаём всю строку целиком (точнее и обычно сама ставит пробелы),
            // по вертикально обрезанному кропу. Нарезку на слова включаем ТОЛЬКО если модель
            // потеряла пробелы (слов в ответе меньше, чем видно в картинке).
            using (var strip = CropRect(line, 0, r0, w, th))
            {
                float wholeConf;
                string whole = RecognizeBestOf(recs, strip, out wholeConf);

                int wordsInWhole = CountWords(whole);
                if (words.Count <= 1 || wordsInWhole >= words.Count)
                {
                    confidence = wholeConf;
                    return whole;
                }

                // пробелы потеряны -> распознаём по словам (с пер-словным сравнением моделей)
                var sb = new System.Text.StringBuilder();
                double cs = 0; int cn = 0;
                foreach (var wr in words)
                {
                    int x0 = Math.Max(0, wr[0] - 2), x1 = Math.Min(w, wr[1] + 2);
                    if (x1 - x0 < 3) continue;
                    using (var wc = CropRect(strip, x0, 0, x1 - x0, th))
                    {
                        float c;
                        string t = RecognizeBestOf(recs, wc, out c);
                        if (string.IsNullOrEmpty(t)) continue;
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(t); cs += c; cn++;
                    }
                }
                if (cn == 0) { confidence = wholeConf; return whole; } // запас на всякий случай
                confidence = (float)(cs / cn);
                return sb.ToString();
            }
        }

        private static int CountWords(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            int n = 0; bool inWord = false;
            foreach (char c in s)
            {
                if (c == ' ') inWord = false;
                else if (!inWord) { inWord = true; n++; }
            }
            return n;
        }

        // Лучший результат среди моделей (для авто-режима EN+RU) для одного кропа.
        private string RecognizeBestOf(RecModel[] recs, Bitmap crop, out float confidence)
        {
            string best = null; float bestConf = 0f;
            foreach (var rec in recs)
            {
                float c;
                string t = RunRecognizer(rec, crop, out c);
                if (!string.IsNullOrWhiteSpace(t) && c > bestConf) { bestConf = c; best = t.Trim(); }
            }
            confidence = bestConf;
            return best ?? string.Empty;
        }

        private static Bitmap CropRect(Bitmap src, int x, int y, int w, int h)
        {
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var gg = Graphics.FromImage(dst))
                gg.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
            return dst;
        }

        private static byte[] ToGray(Bitmap bmp, out int w, out int h)
        {
            w = bmp.Width; h = bmp.Height;
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int stride = data.Stride;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            bmp.UnlockBits(data);
            byte[] g = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 3;
                    g[y * w + x] = (byte)((buf[idx] * 29 + buf[idx + 1] * 150 + buf[idx + 2] * 77) >> 8);
                }
            }
            return g;
        }

        private static int Otsu(byte[] g)
        {
            int[] hist = new int[256];
            for (int k = 0; k < g.Length; k++) hist[g[k]]++;
            int total = g.Length;
            double sum = 0; for (int t = 0; t < 256; t++) sum += t * (double)hist[t];
            double sumB = 0; int wB = 0; double maxVar = -1; int thr = 127;
            for (int t = 0; t < 256; t++)
            {
                wB += hist[t]; if (wB == 0) continue;
                int wF = total - wB; if (wF == 0) break;
                sumB += t * (double)hist[t];
                double mB = sumB / wB, mF = (sum - sumB) / wF;
                double v = (double)wB * wF * (mB - mF) * (mB - mF);
                if (v > maxVar) { maxVar = v; thr = t; }
            }
            return thr;
        }

        // Разрешённые символы: латиница, кириллица, цифры, типичная пунктуация и знаки.
        // Всё прочее (иероглифы, эмодзи, редкий Юникод) — отсекается маской.
        private static bool IsCommonChar(char c)
        {
            if (c >= 0x20 && c <= 0x7E) return true;          // ASCII печатные (латиница, цифры, знаки)
            if (c >= 0x0400 && c <= 0x04FF) return true;      // кириллица
            switch (c)                                         // частые знаки на этикетках/в тексте
            {
                case '№': case '°': case '×': case '±': case 'µ': case '·':
                case '—': case '–': case '«': case '»': case '“': case '”':
                case '„': case '…': case '€': case '£': case '¥': case '§':
                case '©': case '®': case '™': case '✓': case '≈': case '≤': case '≥':
                    return true;
            }
            return false;
        }

        private string RunRecognizer(RecModel rec, Bitmap crop, out float confidence)
        {
            int recH = rec.Height > 0 ? rec.Height : RecHeightDefault;
            int fixedW = RecInputWidth(rec.Session);
            int targetW;
            if (fixedW > 0)
                targetW = fixedW;                                  // модель требует фиксированную ширину
            else
            {
                targetW = Math.Max(8, (int)Math.Round(crop.Width * recH / (double)crop.Height));
                targetW = ((targetW + 7) / 8) * 8;                 // кратно 8 — избегаем рассогласования форм
            }
            float[] input = ToTensorData(crop, targetW, recH, 0.5f, 0.5f);
            var tensor = new DenseTensor<float>(input, new[] { 1, 3, recH, targetW });
            string inName = rec.Session.InputMetadata.Keys.First();
            using (var results = rec.Session.Run(new[] { NamedOnnxValue.CreateFromTensor(inName, tensor) }))
            {
                var outT = results.First().AsTensor<float>();
                var dims = outT.Dimensions; // [1, T, C]
                int T = dims[1], C = dims[2];
                var span = ((DenseTensor<float>)outT).Buffer.Span;
                string[] dict = rec.Dict;

                var sb = new System.Text.StringBuilder();
                double probSum = 0; int probCnt = 0, prevIdx = 0;

                for (int t = 0; t < T; t++)
                {
                    int baseOff = t * C;
                    int bestIdx = 0; float bestVal = float.MinValue; double rowSum = 0;
                    bool restrict = RestrictCommon && rec.Allowed != null;
                    for (int c = 0; c < C; c++)
                    {
                        float v = span[baseOff + c];
                        rowSum += v;
                        if (restrict && c < rec.Allowed.Length && !rec.Allowed[c]) continue; // пропускаем редкие символы
                        if (v > bestVal) { bestVal = v; bestIdx = c; }
                    }

                    if (bestIdx != 0 && bestIdx != prevIdx && bestIdx < dict.Length && dict[bestIdx] != null)
                    {
                        float conf;
                        if (bestVal <= 1.0001f && Math.Abs(rowSum - 1.0) < 0.05)
                            conf = bestVal;
                        else
                        {
                            double se = 0;
                            for (int c = 0; c < C; c++) se += Math.Exp(span[baseOff + c] - bestVal);
                            conf = (float)(1.0 / se);
                        }
                        sb.Append(dict[bestIdx]);
                        probSum += conf; probCnt++;
                    }
                    prevIdx = bestIdx;
                }

                confidence = probCnt > 0 ? (float)(probSum / probCnt) : 0f;
                return sb.ToString();
            }
        }

        // --- Сборка текста по строкам ------------------------------------------

        private static string AssembleText(List<RecLine> lines)
        {
            double avgH = lines.Average(b => b.Height);
            double tol = Math.Max(8.0, avgH * 0.6);
            var rows = new List<List<RecLine>>();
            foreach (var b in lines.OrderBy(l => l.CenterY))
            {
                List<RecLine> row = null;
                foreach (var r in rows)
                {
                    double ry = r.Average(t => t.CenterY);
                    if (Math.Abs(b.CenterY - ry) <= tol) { row = r; break; }
                }
                if (row == null) { row = new List<RecLine>(); rows.Add(row); }
                row.Add(b);
            }
            var sb = new System.Text.StringBuilder();
            foreach (var r in rows.OrderBy(l => l.Min(t => t.CenterY)))
                sb.AppendLine(string.Join("  ", r.OrderBy(t => t.Left).Select(t => t.Text)));
            return sb.ToString().TrimEnd();
        }

        // --- Кроп с выпрямлением (аффинная карта по 4 углам) -------------------

        private static Bitmap CropQuad(Bitmap src, PointF[] q)
        {
            float W = (float)Math.Round(Math.Max(Dist(q[0], q[1]), Dist(q[2], q[3])));
            float H = (float)Math.Round(Math.Max(Dist(q[0], q[3]), Dist(q[1], q[2])));
            int wi = (int)W, hi = (int)H;
            if (wi < 4 || hi < 4) return null;

            var dst = new Bitmap(wi, hi, PixelFormat.Format24bppRgb);
            var srcPlg = new[] { q[0], q[1], q[3] }; // tl,tr,bl -> (0,0),(W,0),(0,H)
            using (var g = Graphics.FromImage(dst))
            using (var m = new Matrix(new RectangleF(0, 0, wi, hi), srcPlg))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                m.Invert(); // dst->src  =>  src->dst
                g.Transform = m;
                g.DrawImage(src, 0, 0);
            }
            if (hi / (float)wi >= 1.5f) dst.RotateFlip(RotateFlipType.Rotate90FlipNone); // вертикальный текст
            return dst;
        }

        private static double Dist(PointF a, PointF b) { double dx = a.X - b.X, dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy); }

        // --- Тензор из Bitmap --------------------------------------------------

        private static float[] ToTensorData(Bitmap src, int w, int h, float mean, float std)
        {
            using (var resized = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(resized))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(src, new Rectangle(0, 0, w, h));
                }
                var rect = new Rectangle(0, 0, w, h);
                var data = resized.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                int stride = data.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                resized.UnlockBits(data);

                float[] tensor = new float[3 * w * h];
                int plane = w * h;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = row + x * 3; // BGR
                        byte b = buf[idx], gg = buf[idx + 1], r = buf[idx + 2];
                        int p = y * w + x;
                        tensor[p] = ((r / 255f) - mean) / std;
                        tensor[plane + p] = ((gg / 255f) - mean) / std;
                        tensor[2 * plane + p] = ((b / 255f) - mean) / std;
                    }
                }
                return tensor;
            }
        }

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var d in _detCache.Values) d?.Dispose();
                _detCache.Clear();
                foreach (var m in _recCache.Values) m.Session?.Dispose();
                _recCache.Clear();
            }
        }

        private sealed class RecModel { public InferenceSession Session; public string[] Dict; public bool[] Allowed; public int Height; }
        private sealed class Quad { public PointF[] Corners; public float CenterY; public float Height; public float Left; }
        private sealed class RecLine { public string Text; public float Confidence; public float CenterY; public float Height; public float Left; }
    }
}
