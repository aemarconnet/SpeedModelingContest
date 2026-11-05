using System;
using System.Windows;
using Smc.App.Station;
using Smc.Core;

namespace Smc.App
{
    internal static class Program
    {
        /// <summary>
        /// No arguments: the contest station. "--diagnostics": the M0 diagnostics window.
        /// Anything else: a command-line verb (Cli).
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            var diagnostics = args.Length > 0 && string.Equals(args[0], "--diagnostics", StringComparison.OrdinalIgnoreCase);
            if (args.Length > 0 && !diagnostics) return Cli.Run(args);

            Log.Info("UI start (" + (diagnostics ? "diagnostics" : "station") + "), version " + AppInfo.Version);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);

            var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.InitializeComponent();
            int code;
            if (diagnostics)
            {
                code = app.Run(new MainWindow());
            }
            else
            {
                var window = new StationWindow();
                var controller = new StationController(window);
                window.Loaded += async (s, e) => await controller.StartAsync();
                code = app.Run(window);
            }
            Log.Info("UI message loop ended, Main returning " + code);
            return code;
        }
    }
}
