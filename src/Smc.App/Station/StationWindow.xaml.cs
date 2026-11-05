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

        /// <summary>Staff shortcuts: Ctrl+Shift+Q quit, Ctrl+Shift+X abort attempt, Ctrl+Shift+D diagnostics, Ctrl+Shift+U USB sync.</summary>
        public event Action<Key>? StaffKey;

        /// <summary>Asked before the window closes; return false to keep it open.</summary>
        public Func<bool>? CanClose { get; set; }

        /// <summary>The screen showing now.</summary>
        public object? Current => Host.Content;

        /// <summary>A small red line in the corner for staff; null hides it. Every new screen hides it.</summary>
        public void SetStaffStatus(string? text)
        {
            StaffStatus.Text = text ?? "";
            StaffStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void Show(UIElement screen)
        {
            Host.Content = screen;
            SetStaffStatus(null);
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
            if (Content is FrameworkElement root) Snapshot(root, Background, Path.Combine(SnapshotDir!, file));
        }

        /// <summary>
        /// Test hook: draws <paramref name="element"/> (its whole size, even the part scrolled out
        /// of view) on <paramref name="background"/> into a PNG. Works while the PC is locked.
        /// </summary>
        public static void Snapshot(FrameworkElement element, Brush? background, string path)
        {
            try
            {
                if (element.ActualWidth < 1 || element.ActualHeight < 1) return;
                var dpi = VisualTreeHelper.GetDpi(element);
                var size = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
                var back = new DrawingVisual();
                using (var dc = back.RenderOpen()) dc.DrawRectangle(background ?? Brushes.White, null, size);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX), (int)Math.Ceiling(size.Height * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(back);
                // An element inside a scroller renders at its offset; a brush of it renders from 0,0.
                var whole = new DrawingVisual();
                using (var dc = whole.RenderOpen()) dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, size);
                bitmap.Render(whole);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(path)) encoder.Save(stream);
            }
            catch (Exception ex)
            {
                Log.Warn("Snapshot " + path + " failed: " + ex.Message);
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

        private TaskCompletionSource<bool>? password;
        private Func<string, Task<bool>>? passwordCheck;

        /// <summary>
        /// Asks for the staff password over the current screen. <paramref name="check"/> runs
        /// for each try (it may take half a second); true once it accepts, false on Cancel.
        /// </summary>
        public Task<bool> AskPasswordAsync(string title, string text, string okText, Func<string, Task<bool>> check)
        {
            password?.TrySetResult(false);
            password = new TaskCompletionSource<bool>();
            passwordCheck = check;
            PasswordTitle.Text = title;
            PasswordText.Text = text;
            PasswordOk.Content = okText;
            PasswordError.Text = "";
            PasswordInput.Clear();
            SetPasswordBusy(false);
            PasswordLayer.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(new Action(() => PasswordInput.Focus()), DispatcherPriority.Input);
            QueueSnapshot("password");
            return password.Task;
        }

        public bool IsAskingPassword => PasswordLayer.Visibility == Visibility.Visible;

        private async Task SubmitPasswordAsync()
        {
            if (passwordCheck == null || !PasswordOk.IsEnabled) return;
            var typed = PasswordInput.Password;
            if (typed.Length == 0) return;
            SetPasswordBusy(true);
            bool ok;
            try { ok = await passwordCheck(typed); }
            catch (Exception ex)
            {
                Log.Warn("Password check failed: " + ex.Message);
                ok = false;
            }
            PasswordInput.Clear();
            SetPasswordBusy(false);
            if (!ok)
            {
                PasswordError.Text = "That isn't the event password.";
                PasswordInput.Focus();
                return;
            }
            ClosePassword(true);
        }

        private void ClosePassword(bool result)
        {
            PasswordLayer.Visibility = Visibility.Collapsed;
            PasswordInput.Clear();
            passwordCheck = null;
            var tcs = password;
            password = null;
            tcs?.TrySetResult(result);
        }

        private void SetPasswordBusy(bool busy)
        {
            PasswordOk.IsEnabled = !busy;
            PasswordInput.IsEnabled = !busy;
            if (busy) PasswordError.Text = "Checking...";
        }

        private void PasswordOk_Click(object sender, RoutedEventArgs e) => _ = SubmitPasswordAsync();
        private void PasswordCancel_Click(object sender, RoutedEventArgs e) => ClosePassword(false);

        private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = SubmitPasswordAsync();
        }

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
                (e.Key == Key.Q || e.Key == Key.X || e.Key == Key.D || e.Key == Key.U || e.Key == Key.A))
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
