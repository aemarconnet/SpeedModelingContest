using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Smc.Core;

namespace Smc.App.Station
{
    /// <summary>The station shell: one screen at a time, plus confirm and toast layers.</summary>
    public partial class StationWindow : Window
    {
        private TaskCompletionSource<bool>? confirm;
        private readonly DispatcherTimer toastTimer = new DispatcherTimer();

        public StationWindow()
        {
            InitializeComponent();
            toastTimer.Tick += (s, e) =>
            {
                toastTimer.Stop();
                Toast.Visibility = Visibility.Collapsed;
            };
        }

        /// <summary>Staff shortcuts: Ctrl+Shift+Q quit, Ctrl+Shift+X abort attempt, Ctrl+Shift+D diagnostics.</summary>
        public event Action<Key>? StaffKey;

        /// <summary>Asked before the window closes; return false to keep it open.</summary>
        public Func<bool>? CanClose { get; set; }

        public void Show(UIElement screen)
        {
            Host.Content = screen;
            if (screen is FrameworkElement fe) fe.Loaded += (s, e) => fe.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            QueueSnapshot("screen");
        }

        // Test hook: SMC_SNAPSHOTS=<folder> saves every screen and confirmation as a PNG.
        // RenderTargetBitmap draws the visual tree itself, so this works while the
        // workstation is locked, when screen captures and PrintWindow come out blank.
        private static readonly string? SnapshotDir = Environment.GetEnvironmentVariable("SMC_SNAPSHOTS");
        private int snapshotCount;

        private void QueueSnapshot(string label)
        {
            if (string.IsNullOrEmpty(SnapshotDir)) return;
            var number = ++snapshotCount;
            var shown = Host.Content;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) }; // let drawings and images load
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (label == "screen" && !ReferenceEquals(Host.Content, shown)) return; // already replaced
                SaveSnapshot(string.Format("{0:00}-{1}.png", number, label));
            };
            timer.Start();
        }

        private void SaveSnapshot(string file)
        {
            try
            {
                if (!(Content is FrameworkElement root) || root.ActualWidth < 1 || root.ActualHeight < 1) return;
                var dpi = VisualTreeHelper.GetDpi(this);
                var size = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
                var background = new DrawingVisual();
                using (var dc = background.RenderOpen()) dc.DrawRectangle(Background ?? Brushes.White, null, size);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX), (int)Math.Ceiling(size.Height * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(background);
                bitmap.Render(root);
                Directory.CreateDirectory(SnapshotDir!);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(Path.Combine(SnapshotDir!, file))) encoder.Save(stream);
            }
            catch (Exception ex)
            {
                Log.Warn("Snapshot " + file + " failed: " + ex.Message);
            }
        }

        public Task<bool> ConfirmAsync(string title, string text, string yes, string no)
        {
            confirm?.TrySetResult(false);
            confirm = new TaskCompletionSource<bool>();
            ConfirmTitle.Text = title;
            ConfirmText.Text = text;
            ConfirmYes.Content = yes;
            ConfirmNo.Content = no;
            ConfirmLayer.Visibility = Visibility.Visible;
            ConfirmNo.Focus(); // Enter must not submit by accident
            QueueSnapshot("confirm");
            return confirm.Task;
        }

        public void CancelConfirm() => Answer(false);

        public void ShowToast(string text, int seconds = 6)
        {
            ToastText.Text = text;
            Toast.Visibility = Visibility.Visible;
            toastTimer.Interval = TimeSpan.FromSeconds(seconds);
            toastTimer.Stop();
            toastTimer.Start();
        }

        private void Answer(bool yes)
        {
            ConfirmLayer.Visibility = Visibility.Collapsed;
            var tcs = confirm;
            confirm = null;
            tcs?.TrySetResult(yes);
        }

        private void ConfirmYes_Click(object sender, RoutedEventArgs e) => Answer(true);
        private void ConfirmNo_Click(object sender, RoutedEventArgs e) => Answer(false);

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) &&
                (e.Key == Key.Q || e.Key == Key.X || e.Key == Key.D))
            {
                e.Handled = true;
                StaffKey?.Invoke(e.Key);
            }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (CanClose != null && !CanClose()) e.Cancel = true;
        }
    }
}
