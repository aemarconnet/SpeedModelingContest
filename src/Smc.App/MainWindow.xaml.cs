using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Smc.Core;
using Smc.SolidWorks;

namespace Smc.App
{
    /// <summary>
    /// M0 diagnostics window: exercises the SolidWorks worker and the PDF
    /// viewer. It grows into the admin panel's "test SolidWorks" page later.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly SwSession session = new SwSession();

        public MainWindow()
        {
            InitializeComponent();
            ContentRendered += (s, e) => Station.WindowDocking.FitToWorkArea(this);
            FooterText.Text = "Speed Modeling Contest " + AppInfo.Version + "  -  M0 diagnostics build";

            // Test hook: SMC_AUTOTEST=pdf opens the sample, then closes the window after 2 s;
            // =none just closes. Used to check the process exits cleanly (see PdfDrawing remarks).
            var autotest = Environment.GetEnvironmentVariable("SMC_AUTOTEST");
            if (!string.IsNullOrEmpty(autotest))
            {
                Loaded += async (s, e) =>
                {
                    if (autotest == "pdf") OpenSample_Click(this, new RoutedEventArgs());
                    await System.Threading.Tasks.Task.Delay(2000);
                    Log.Info("Autotest '" + autotest + "' closing window");
                    Close();
                };
            }
        }

        private async void Connect_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true);
            AppendLine("Connecting (starts SolidWorks if it isn't running; that can take a minute)...");
            try
            {
                var info = await session.ConnectAsync(allowLaunch: true);
                AppendLine(string.Format("Connected: {0}, pid {1}, {2}.", info.Display, info.ProcessId,
                    info.Launched ? "started by this app" : "attached to running instance"));
                ExitSwButton.IsEnabled = info.Launched;
            }
            catch (Exception ex)
            {
                AppendLine("Connect failed: " + ex.Message);
            }
            SetBusy(false);
        }

        private async void Smoke_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true);
            AppendLine("Running smoke test...");
            var report = await session.RunSmokeTestAsync(allowLaunch: true);
            foreach (var s in report.Steps)
                AppendLine(string.Format("  [{0}] {1} ({2} ms): {3}", s.Ok ? "PASS" : "FAIL", s.Name, s.Ms, s.Detail));
            AppendLine(report.Passed ? "Smoke test PASSED." : "Smoke test FAILED.");
            ExitSwButton.IsEnabled = report.Launched;
            SetBusy(false);
        }

        private async void ExitSw_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true);
            var closed = await session.ExitIfLaunchedAsync();
            AppendLine(closed ? "Closed the SolidWorks this app started." : "Nothing to close.");
            ExitSwButton.IsEnabled = false;
            SetBusy(false);
        }

        private async void OpenSample_Click(object sender, RoutedEventArgs e)
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "samples", "sample-drawing.pdf");
            await ShowPdf(path);
        }

        private async void OpenPdf_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "PDF drawings (*.pdf)|*.pdf" };
            if (dialog.ShowDialog(this) == true) await ShowPdf(dialog.FileName);
        }

        private async System.Threading.Tasks.Task ShowPdf(string path)
        {
            try
            {
                await Viewer.ShowAsync(File.ReadAllBytes(path));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't show the drawing:\n" + ex.Message, "Drawing viewer",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SetBusy(bool busy)
        {
            ConnectButton.IsEnabled = !busy;
            SmokeButton.IsEnabled = !busy;
            if (busy) ExitSwButton.IsEnabled = false;
        }

        private void AppendLine(string line)
        {
            SwLog.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + line + Environment.NewLine);
            SwLog.ScrollToEnd();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            Log.Info("Main window closed: releasing viewer");
            Viewer.Close();
            Log.Info("Viewer released: disposing SolidWorks session");
            session.Dispose();
            Log.Info("SolidWorks session disposed");
        }
    }
}
