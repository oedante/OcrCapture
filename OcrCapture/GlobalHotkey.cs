using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace OcrCapture
{
    /// <summary>
    /// Глобальная (системная) горячая клавиша через WinAPI RegisterHotKey.
    /// Срабатывает в любой программе, даже когда наше окно скрыто в трее.
    /// Использует собственное скрытое окно-приёмник сообщений WM_HOTKEY.
    /// </summary>
    internal sealed class GlobalHotkey : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 0xB001; // произвольный идентификатор горячей клавиши

        /// <summary>Модификаторы для RegisterHotKey (значения WinAPI).</summary>
        [Flags]
        public enum Modifiers : uint
        {
            None = 0x0000,
            Alt = 0x0001,
            Control = 0x0002,
            Shift = 0x0004,
            Win = 0x0008,
            NoRepeat = 0x4000 // не повторять при удержании клавиши (Windows 7+)
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private HwndSource _source;
        private bool _registered;

        /// <summary>Срабатывает при нажатии комбинации (в UI-потоке).</summary>
        public event Action Pressed;

        public GlobalHotkey()
        {
            // Скрытое окно верхнего уровня (никогда не показывается) для приёма WM_HOTKEY.
            _source = new HwndSource(0, 0, 0, 0, 0, "OcrCaptureHotkeyWindow", IntPtr.Zero);
            _source.AddHook(WndProc);
        }

        /// <summary>
        /// Зарегистрировать комбинацию. Возвращает false, если она занята другим приложением.
        /// </summary>
        /// <param name="modifiers">Модификаторы (Ctrl/Alt/Shift/Win).</param>
        /// <param name="virtualKey">Виртуальный код клавиши (VK).</param>
        public bool Register(Modifiers modifiers, uint virtualKey)
        {
            Unregister();
            _registered = RegisterHotKey(
                _source.Handle, HOTKEY_ID,
                (uint)(modifiers | Modifiers.NoRepeat), virtualKey);
            return _registered;
        }

        public void Unregister()
        {
            if (_registered)
            {
                UnregisterHotKey(_source.Handle, HOTKEY_ID);
                _registered = false;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                Pressed?.Invoke();
                handled = true;
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Unregister();
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source.Dispose();
                _source = null;
            }
        }
    }
}
