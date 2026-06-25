using System;
using System.Threading;
using System.Windows;

namespace OcrCapture
{
    /// <summary>
    /// Точка входа. Гарантирует ЕДИНСТВЕННЫЙ экземпляр: если программа уже запущена,
    /// повторный запуск «будит» первый экземпляр (разворачивает окно) и сразу выходит.
    /// Дальше программа управляется из значка в системном трее (см. MainWindow).
    /// </summary>
    public partial class App : Application
    {
        private static Mutex _instanceMutex;
        private EventWaitHandle _showEvent;
        private MainWindow _window;

        // Уникальные имена для машины (Local — на текущую сессию пользователя).
        private const string MutexName = "OcrCapture_SingleInstance_9F1C2A6E";
        private const string ShowEventName = "OcrCapture_ShowRequest_9F1C2A6E";

        private void OnStartup(object sender, StartupEventArgs e)
        {
            bool createdNew;
            _instanceMutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                // Экземпляр уже работает — просим его показать окно и выходим.
                try
                {
                    EventWaitHandle ev;
                    if (EventWaitHandle.TryOpenExisting(ShowEventName, out ev))
                    {
                        ev.Set();
                        ev.Dispose();
                    }
                }
                catch { /* не критично */ }

                Shutdown();
                return;
            }

            // Первый экземпляр: слушаем запросы на показ от последующих запусков.
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var listener = new Thread(ShowEventLoop) { IsBackground = true, Name = "ShowEventLoop" };
            listener.Start();

            // Тема по умолчанию — светлая (брауши должны существовать до показа окна).
            ThemeManager.Apply(false);

            _window = new MainWindow();
            _window.Show();
        }

        private void ShowEventLoop()
        {
            while (true)
            {
                try { if (!_showEvent.WaitOne()) break; }
                catch { break; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_window != null) _window.BringToFront();
                }));
            }
        }
    }
}
