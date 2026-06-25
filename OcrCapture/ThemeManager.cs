using System.Windows;
using System.Windows.Media;

namespace OcrCapture
{
    /// <summary>
    /// Светлая/тёмная тема в фирменных цветах (синий/серый/белый).
    /// Цвета хранятся как кисти в подключаемом словаре ресурсов приложения;
    /// переключение темы = замена этого словаря. Разметка ссылается на ключи
    /// через DynamicResource, поэтому цвета меняются «на лету».
    /// </summary>
    internal static class ThemeManager
    {
        private static ResourceDictionary _current;

        public static bool IsDark { get; private set; }

        public static void Apply(bool dark)
        {
            var app = Application.Current;
            if (app == null) return;
            if (_current != null) app.Resources.MergedDictionaries.Remove(_current);
            _current = Build(dark);
            app.Resources.MergedDictionaries.Add(_current);
            IsDark = dark;
        }

        private static ResourceDictionary Build(bool dark)
        {
            var d = new ResourceDictionary();
            if (dark)
            {
                Set(d, "WindowBg",    "#161E29");
                Set(d, "PanelBg",     "#1E2836");
                Set(d, "TextFg",      "#E6EDF3");
                Set(d, "MutedFg",     "#93A1B0");
                Set(d, "Accent",      "#3F8AD4");   // брендовый синий, осветлён для тёмного фона
                Set(d, "Accent2",     "#73CAE8");   // светло-голубой НОВАТЭК — заголовки блоков
                Set(d, "AccentFg",    "#FFFFFF");
                Set(d, "AccentHover", "#539CE3");
                Set(d, "BorderClr",   "#33404F");
                Set(d, "InputBg",     "#232E3D");
                Set(d, "ToggleOnBg",  "#3F8AD4");
                Set(d, "ToggleOnFg",  "#FFFFFF");
                Set(d, "ToggleOffBg", "#2A3645");
                Set(d, "ToggleOffFg", "#E6EDF3");
            }
            else
            {
                Set(d, "WindowBg",    "#F4F6F8");
                Set(d, "PanelBg",     "#FFFFFF");
                Set(d, "TextFg",      "#1F2933");
                Set(d, "MutedFg",     "#656565");   // серый текста НОВАТЭК
                Set(d, "Accent",      "#1251A0");   // фирменный тёмно-синий (заголовок H1)
                Set(d, "Accent2",     "#345BA6");   // синий логотипа — заголовки блоков
                Set(d, "AccentFg",    "#FFFFFF");
                Set(d, "AccentHover", "#0E4488");
                Set(d, "BorderClr",   "#D4DAE0");
                Set(d, "InputBg",     "#FFFFFF");
                Set(d, "ToggleOnBg",  "#1251A0");
                Set(d, "ToggleOnFg",  "#FFFFFF");
                Set(d, "ToggleOffBg", "#E4E8EC");
                Set(d, "ToggleOffFg", "#1F2933");
            }
            return d;
        }

        private static void Set(ResourceDictionary d, string key, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            d[key] = brush;
        }
    }
}
