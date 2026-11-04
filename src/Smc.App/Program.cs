using System;
using Smc.Core;

namespace Smc.App
{
    internal static class Program
    {
        /// <summary>
        /// With arguments the exe runs a command-line verb (Cli); without, it opens the UI.
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0) return Cli.Run(args);

            Log.Info("UI start, version " + AppInfo.Version);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);

            var app = new App();
            app.InitializeComponent();
            var code = app.Run(new MainWindow());
            Log.Info("UI message loop ended, Main returning " + code);
            return code;
        }
    }
}
