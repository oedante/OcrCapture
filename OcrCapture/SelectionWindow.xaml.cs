using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DrawingRectangle = System.Drawing.Rectangle;
using WpfPoint = System.Windows.Point;

namespace OcrCapture
{
    /// <summary>
    /// Окно-оверлей для выделения участка экрана.
    /// Возвращает выбранную область в физических пикселях через свойство SelectedRegionPx.
    /// Перевод DIP → физические пиксели делается через PointToScreen, поэтому масштаб
    /// экрана (DPI) учитывается автоматически.
    /// </summary>
    public partial class SelectionWindow : Window
    {
        private WpfPoint _startDip;   // точка начала протягивания (в DIP, для рисования рамки)
        private bool _dragging;

        /// <summary>Выбранная область в физических пикселях экрана. null — если выбор отменён.</summary>
        public DrawingRectangle? SelectedRegionPx { get; private set; }

        public SelectionWindow()
        {
            InitializeComponent();

            Loaded += OnLoaded;
            KeyDown += OnKeyDown;
            MouseLeftButtonDown += OnMouseDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseUp;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Растягиваем окно на весь виртуальный рабочий стол (все мониторы).
            // VirtualScreen задан в физических пикселях, окно WPF — в DIP,
            // поэтому делим на коэффициент масштабирования DPI.
            var source = PresentationSource.FromVisual(this);
            double scaleX = source != null ? source.CompositionTarget.TransformToDevice.M11 : 1.0;
            double scaleY = source != null ? source.CompositionTarget.TransformToDevice.M22 : 1.0;

            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            Left = vs.Left / scaleX;
            Top = vs.Top / scaleY;
            Width = vs.Width / scaleX;
            Height = vs.Height / scaleY;

            Activate();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SelectedRegionPx = null;
                DialogResult = false; // закрывает окно
            }
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            _startDip = e.GetPosition(RootCanvas);
            _dragging = true;
            CaptureMouse();

            Canvas.SetLeft(SelectionRect, _startDip.X);
            Canvas.SetTop(SelectionRect, _startDip.Y);
            SelectionRect.Width = 0;
            SelectionRect.Height = 0;
            SelectionRect.Visibility = Visibility.Visible;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;

            var p = e.GetPosition(RootCanvas);
            double x = Math.Min(p.X, _startDip.X);
            double y = Math.Min(p.Y, _startDip.Y);

            Canvas.SetLeft(SelectionRect, x);
            Canvas.SetTop(SelectionRect, y);
            SelectionRect.Width = Math.Abs(p.X - _startDip.X);
            SelectionRect.Height = Math.Abs(p.Y - _startDip.Y);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;

            _dragging = false;
            ReleaseMouseCapture();

            var endDip = e.GetPosition(RootCanvas);

            // Углы рамки переводим из DIP в физические пиксели экрана.
            WpfPoint p1 = RootCanvas.PointToScreen(_startDip);
            WpfPoint p2 = RootCanvas.PointToScreen(endDip);

            int x = (int)Math.Round(Math.Min(p1.X, p2.X));
            int y = (int)Math.Round(Math.Min(p1.Y, p2.Y));
            int w = (int)Math.Round(Math.Abs(p2.X - p1.X));
            int h = (int)Math.Round(Math.Abs(p2.Y - p1.Y));

            // Слишком маленькая область — считаем это отменой (случайный клик).
            if (w < 3 || h < 3)
            {
                SelectedRegionPx = null;
                DialogResult = false;
                return;
            }

            SelectedRegionPx = new DrawingRectangle(x, y, w, h);
            DialogResult = true;
        }
    }
}
