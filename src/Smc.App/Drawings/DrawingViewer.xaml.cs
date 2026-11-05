using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Smc.App.Drawings
{
    /// <summary>
    /// Shows a PDF drawing with page selection, zoom (buttons or Ctrl+wheel,
    /// anchored at the cursor) and drag-to-pan. Zoom 1.0 = the whole sheet fits.
    /// After each zoom the page is re-rendered at screen resolution so lines
    /// stay sharp; the old bitmap is stretched in the meantime.
    /// </summary>
    public partial class DrawingViewer : UserControl
    {
        private const double MinZoom = 0.25;
        private const double MaxZoom = 8.0;
        private const double ZoomStep = 1.25;
        private const int MaxRenderPx = 7000; // memory cap per page bitmap

        private readonly DispatcherTimer renderTimer;
        private PdfDrawing? drawing;
        private int page;
        private double zoom = 1.0;
        private int renderVersion;
        private Point? dragStart;
        private Point dragOffset;

        public DrawingViewer()
        {
            InitializeComponent();
            renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            renderTimer.Tick += async (s, e) =>
            {
                renderTimer.Stop();
                await RenderAsync();
            };
        }

        public async Task ShowAsync(byte[] pdf)
        {
            StatusText.Text = "Loading...";
            var loaded = await PdfDrawing.LoadAsync(pdf);
            drawing?.Dispose();
            drawing = loaded;

            PageBox.Items.Clear();
            for (var i = 0; i < loaded.PageCount; i++) PageBox.Items.Add("Sheet " + (i + 1) + " of " + loaded.PageCount);
            page = 0;
            zoom = 1.0;
            PageBox.SelectedIndex = 0; // triggers a render
        }

        /// <summary>Releases the current drawing. Call when the viewer's owner closes.</summary>
        public void Close()
        {
            renderTimer.Stop();
            renderVersion++; // drop any render still in flight
            drawing?.Dispose();
            drawing = null;
            PageImage.Source = null;
        }

        /// <summary>
        /// Display width at zoom 1.0: the whole sheet fits, width and height. In the narrow
        /// docked panel that is the width; full screen (brainstorm) it is the height, so
        /// the title block isn't cut off.
        /// </summary>
        private double FitWidth
        {
            get
            {
                var areaW = Scroller.ActualWidth > 0 ? Scroller.ActualWidth : Scroller.ViewportWidth;
                var areaH = Scroller.ActualHeight > 0 ? Scroller.ActualHeight : Scroller.ViewportHeight;
                var byWidth = areaW - PageImage.Margin.Left - PageImage.Margin.Right - 2;
                if (drawing == null || areaH <= 0) return Math.Max(100, byWidth);
                var (w, h) = drawing.PageSize(page);
                var byHeight = (areaH - PageImage.Margin.Top - PageImage.Margin.Bottom - 2) * w / h;
                return Math.Max(100, Math.Min(byWidth, byHeight));
            }
        }

        private void ApplyLayout()
        {
            if (drawing == null) return;
            var (w, h) = drawing.PageSize(page);
            var displayWidth = FitWidth * zoom;
            PageImage.Width = displayWidth;
            PageImage.Height = displayWidth * h / w;
            ZoomText.Text = zoom.ToString("P0", CultureInfo.CurrentCulture);
        }

        private async Task RenderAsync()
        {
            if (drawing == null) return;
            ApplyLayout();
            var version = ++renderVersion;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var px = (int)Math.Min(MaxRenderPx, Math.Round(PageImage.Width * dpi));
            var started = DateTime.UtcNow;
            var current = drawing;
            System.Windows.Media.Imaging.BitmapSource bitmap;
            try
            {
                bitmap = await current.RenderAsync(page, px);
            }
            catch (Exception ex)
            {
                // A render dropped by Close() or a newer request may fail; ignore it.
                if (version == renderVersion) StatusText.Text = "Render failed: " + ex.Message;
                return;
            }
            if (version != renderVersion) return; // superseded by a newer zoom/page, or closed
            PageImage.Source = bitmap;
            StatusText.Text = ShowRenderStats
                ? string.Format(CultureInfo.CurrentCulture, "{0} x {1} px in {2:F0} ms",
                    bitmap.PixelWidth, bitmap.PixelHeight, (DateTime.UtcNow - started).TotalMilliseconds)
                : "";
        }

        /// <summary>Shows render size and time beside the zoom (diagnostics); off for participants.</summary>
        public bool ShowRenderStats { get; set; } = true;

        private void ScheduleRender()
        {
            ApplyLayout();
            renderTimer.Stop();
            renderTimer.Start();
        }

        // Zooms so the content point under `anchor` (viewport coordinates) stays put.
        private void ZoomTo(double newZoom, Point anchor)
        {
            newZoom = Math.Max(MinZoom, Math.Min(MaxZoom, newZoom));
            if (drawing == null || Math.Abs(newZoom - zoom) < 1e-9) return;

            var contentX = (Scroller.HorizontalOffset + anchor.X) / zoom;
            var contentY = (Scroller.VerticalOffset + anchor.Y) / zoom;
            zoom = newZoom;
            ScheduleRender();
            Scroller.UpdateLayout();
            Scroller.ScrollToHorizontalOffset(contentX * zoom - anchor.X);
            Scroller.ScrollToVerticalOffset(contentY * zoom - anchor.Y);
        }

        private Point ViewportCenter => new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);

        private async void PageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (drawing == null || PageBox.SelectedIndex < 0) return;
            page = PageBox.SelectedIndex;
            await RenderAsync();
            Scroller.ScrollToHome();
        }

        private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomTo(zoom * ZoomStep, ViewportCenter);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomTo(zoom / ZoomStep, ViewportCenter);

        private void Fit_Click(object sender, RoutedEventArgs e)
        {
            zoom = 1.0;
            ScheduleRender();
            Scroller.ScrollToHome();
        }

        private void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return; // plain wheel scrolls
            e.Handled = true;
            var factor = e.Delta > 0 ? ZoomStep : 1 / ZoomStep;
            ZoomTo(zoom * factor, e.GetPosition(Scroller));
        }

        private void Scroller_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!PageImage.IsMouseOver) return; // leave the scrollbars alone
            dragStart = e.GetPosition(Scroller);
            dragOffset = new Point(Scroller.HorizontalOffset, Scroller.VerticalOffset);
            Scroller.CaptureMouse();
            e.Handled = true;
        }

        private void Scroller_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (dragStart == null) return;
            var p = e.GetPosition(Scroller);
            Scroller.ScrollToHorizontalOffset(dragOffset.X - (p.X - dragStart.Value.X));
            Scroller.ScrollToVerticalOffset(dragOffset.Y - (p.Y - dragStart.Value.Y));
        }

        private void Scroller_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (dragStart == null) return;
            dragStart = null;
            Scroller.ReleaseMouseCapture();
        }

        private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (drawing != null && (e.WidthChanged || e.HeightChanged)) ScheduleRender();
        }
    }
}
