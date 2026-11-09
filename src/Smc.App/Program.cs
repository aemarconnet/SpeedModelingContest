using System;
using System.Windows;
using Smc.App.Station;
using Smc.Core;

namespace Smc.App
{
    internal static class Program
    {
        /// <summary>
        /// No arguments: the contest station, or the host if station.json says role "host".
        /// "host": the host (DESIGN.md 10-12). "--diagnostics": the M0 diagnostics window.
        /// "prepare [plainEventFolder]": the Prepare Event window. Anything else: a
        /// command-line verb (Cli).
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            var verb = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            var diagnostics = verb == "--diagnostics";
            var prepare = verb == "prepare";
            var host = verb == "host" || (verb.Length == 0 && IsHostPc());
            if (args.Length > 0 && !diagnostics && !prepare && !host) return Cli.Run(args);

            Log.Info("UI start (" + (diagnostics ? "diagnostics" : prepare ? "prepare event" : host ? "host" : "station") + "), version " + AppInfo.Version);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Log.Error("Unhandled exception", e.ExceptionObject as Exception);

            var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.InitializeComponent();
            int code;
            if (diagnostics)
            {
                code = app.Run(new MainWindow());
            }
            else if (prepare)
            {
                code = app.Run(new Prepare.PrepareEventWindow(args.Length > 1 ? System.IO.Path.GetFullPath(args[1]) : null));
            }
            else if (host)
            {
                var window = new StationWindow();
                var controller = new Host.HostController(window);
                window.Loaded += async (s, e) => await controller.StartAsync();
                code = app.Run(window);
            }
            else
            {
                var window = new StationWindow();
                var controller = new StationController(window);
                window.Loaded += async (s, e) => await controller.StartAsync();
                code = app.Run(window);
            }
            Log.Info("UI message loop ended, Main returning " + code);
            if (RestartWhenClosed) StartAgain();
            return code;
        }

        /// <summary>Set when staff switched this PC between host and station: start again once closed.</summary>
        internal static bool RestartWhenClosed { get; set; }

        private static void StartAgain()
        {
            try
            {
                var exe = System.Reflection.Assembly.GetEntryAssembly()!.Location;
                // No arguments: station.json's role decides, as on a normal start.
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory, UseShellExecute = false });
                Log.Info("Restarting with the new settings");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Log.Error("Couldn't restart the app", ex);
            }
        }

        private static bool IsHostPc()
        {
            try
            {
                return Smc.Core.Events.StationConfig.Load(AppDomain.CurrentDomain.BaseDirectory)?.IsHost == true;
            }
            catch (Exception)
            {
                return false; // the station reports a broken station.json itself
            }
        }
    }
}
