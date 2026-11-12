using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Smc.Core;
using Smc.Core.Settings;
using Smc.Core.Timing;
using Smc.SolidWorks;

namespace Smc.App.Station
{
    // A participant's own SolidWorks settings (DESIGN.md 5.5, agreed 2026-11-12). After they
    // register and before they see the drawing they may load a Copy Settings Wizard file, set
    // SolidWorks up by hand for a few minutes, or both. None of it is on their clock. The
    // station saves its own settings first and puts them back before the next person, also
    // after a crash. Only offered when the station started SolidWorks itself: it has to
    // restart it, and it never closes a SolidWorks someone else opened. While the station runs,
    // SolidWorks' add-ins are off except 3Dconnexion's.
    internal sealed partial class StationController
    {
        private SwConnectionInfo? swInfo;
        private bool settingsUsed;      // a participant's settings may be in SolidWorks: restore before the next person
        private bool addInsManaged;
        private string? settingsNote;   // goes on the attempt's record
        private DispatcherTimer? setupTimer;

        private static string SettingsFolder => SwSettings.Folder(AppFolder);
        private bool OffersPersonalSettings => Event.PersonalSettings && swInfo != null && swInfo.Launched && swInfo.Year > 0;

        /// <summary>Before the station first starts SolidWorks.</summary>
        private async Task PrepareSolidWorksSettingsAsync()
        {
            if (swInfo != null) return; // "Try again" after SolidWorks was already started here
            var leftover = SwSettings.ParticipantActive(SettingsFolder);
            if (leftover && (SwSettings.SolidWorksRunning || Store.LoadAll().Any(a => a.Status == Smc.Core.Attempts.AttemptStatus.InProgress && station.IsThisStation(a.StationId))))
            {
                // The station stopped while a participant's settings were loaded. They stay for
                // that person's attempt, if it is resumed; the station's go back before the next person.
                Log.Warn("A participant's SolidWorks settings are still loaded from before the station stopped; the station's own go back before the next person");
                settingsUsed = true;
                leftover = false;
            }
            if (SwSettings.SolidWorksRunning)
            {
                if (Event.ContestAddIns) Log.Warn("SolidWorks was already running: its add-ins stay as they are, and participants aren't offered their own settings. Close SolidWorks and let the station start it for both.");
                return;
            }
            await Task.Run(() =>
            {
                if (leftover) SwSettings.RestoreBaseline(SettingsFolder);
                if (Event.ContestAddIns)
                {
                    SwSettings.ContestAddIns(SettingsFolder);
                    addInsManaged = true;
                }
            });
        }

        /// <summary>When the station closes, after its SolidWorks has closed.</summary>
        private void RestoreSolidWorksSettingsAtShutdown()
        {
            try
            {
                if (SwSettings.SolidWorksRunning)
                {
                    if (settingsUsed || addInsManaged) Log.Warn("SolidWorks is still running: its settings and add-ins are put back the next time the station starts");
                    return;
                }
                SwSettings.RestoreBaseline(SettingsFolder);
                if (addInsManaged) SwSettings.RestoreAddIns(SettingsFolder);
            }
            catch (Exception ex)
            {
                Log.Error("Putting SolidWorks' settings back failed", ex);
            }
        }

        // ---------------------------------------------------------------- the offer, after registering

        private void AfterRegistration(string name)
        {
            settingsNote = null;
            if (OffersPersonalSettings) ShowSettingsOffer(name);
            else ShowReady(name);
        }

        private void ShowSettingsOffer(string name)
        {
            var seconds = Event.SettingsSetupSec;
            var col = Ui.Column(
                Ui.Title("Your SolidWorks settings", 30),
                Ui.Subtitle("Optional, and not on your clock."),
                Ui.Body("You can model with your own shortcuts, toolbars, mouse gestures and options. Bring them as a settings file " +
                        "(.sldreg, saved with SolidWorks' Copy Settings Wizard)" + (seconds > 0 ? ", or set SolidWorks up by hand for up to " + Countdown(seconds) + " minutes" : "") +
                        ". SolidWorks restarts to load a file, which takes a minute or two. Add-ins stay off. The station's own settings come back for the next person.", 12));
            var row = Ui.Row(26, Ui.Action("Continue without", () => ShowReady(name)), Ui.Action("Load my settings file", () => _ = LoadSettingsFileAsync(name), false));
            if (seconds > 0) row.Children.Add(Ui.Action("Set up by hand (" + Countdown(seconds) + ")", () => _ = BeginSetupAsync(name), false));
            col.Children.Add(row);
            window.Show(Ui.Page(col, 760));
        }

        private async Task LoadSettingsFileAsync(string name)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose your SolidWorks settings file",
                Filter = "SolidWorks settings (*.sldreg)|*.sldreg",
                CheckFileExists = true,
            };
            if (dialog.ShowDialog(window) != true) return;
            var path = dialog.FileName;
            var year = swInfo!.Year;
            SldRegResult file;
            try
            {
                file = await Task.Run(() => SldRegFile.Load(path, year));
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Settings file " + path + " not loaded: " + ex.Message);
                window.Show(Screens.Message("That file can't be used", ex.Message,
                    ("Choose another file", () => { ShowSettingsOffer(name); _ = LoadSettingsFileAsync(name); }, true), ("Back", () => ShowSettingsOffer(name), false)));
                return;
            }

            window.Show(Screens.Message("Loading your settings", "SolidWorks is restarting with your settings. This takes a minute or two and isn't on your clock."));
            try
            {
                await Task.Run(() => SwSettings.SaveBaseline(SettingsFolder, year));
                settingsUsed = true;
                await CloseStationSolidWorksAsync();
                var n = await Task.Run(() => SwSettings.Apply(file.Entries));
                await LoadKeysCoreAsync(selfTest: false);
                settingsNote = "Used their own SolidWorks settings: " + n + " values from a SOLIDWORKS " + file.FileYear + " settings file (" + file.Skipped + " left out)";
                Log.Info(name + ": " + settingsNote);
            }
            catch (Exception ex)
            {
                Log.Error("Loading a participant's SolidWorks settings failed", ex);
                await RestoreStationSettingsAsync(() => window.Show(Screens.Message("Your settings couldn't be loaded",
                    "SolidWorks didn't start with them, so the station's settings are back. You can carry on with those.", ("Continue", () => ShowReady(name), true))));
                return;
            }
            var seconds = Event.SettingsSetupSec;
            var buttons = new System.Collections.Generic.List<(string, Action, bool)> { ("Continue", () => ShowReady(name), true) };
            if (seconds > 0) buttons.Add(("Adjust by hand (" + Countdown(seconds) + ")", () => _ = BeginSetupAsync(name), false));
            window.Show(Screens.Message("Your settings are loaded", "SolidWorks now has your settings. Continue when you are ready; the drawing and your clock come after the next screen.", buttons.ToArray()));
        }

        // ---------------------------------------------------------------- hands-on settings time

        private async Task BeginSetupAsync(string name)
        {
            window.Show(Screens.Message("Opening SolidWorks", "One moment..."));
            try
            {
                var year = swInfo!.Year;
                await Task.Run(() => SwSettings.SaveBaseline(SettingsFolder, year));
                settingsUsed = true;
                await sw.OpenScratchPartAsync();
                swFrame = new IntPtr(await sw.GetFrameHandleAsync());
            }
            catch (Exception ex)
            {
                Log.Error("Starting the hands-on settings time failed", ex);
                window.Show(Screens.Message("SolidWorks couldn't be opened for set-up", "You can carry on with the settings as they are.", ("Continue", () => ShowReady(name), true)));
                return;
            }
            settingsNote = (settingsNote == null ? "" : settingsNote + "; ") + "set SolidWorks up by hand before starting";
            var left = TimeSpan.FromSeconds(Event.SettingsSetupSec);
            var clockText = new TextBlock { FontSize = 44, FontWeight = FontWeights.SemiBold, FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 14, 0, 0), Text = Countdown((int)left.TotalSeconds) };
            System.Windows.Automation.AutomationProperties.SetName(clockText, "Set-up time left");
            var col = Ui.Column(
                Ui.Title("Set up SolidWorks", 28),
                Ui.Subtitle("Not on your clock."),
                Ui.Body("Change what you like: Tools > Customize for shortcuts, toolbars and mouse gestures; Tools > Options for the rest. " +
                        "The empty part in SolidWorks is only there so those menus work. It isn't your contest part and it will be closed. Don't open other files.", 12),
                clockText);
            var started = DateTime.UtcNow;
            var ending = false;
            async void End(string why)
            {
                if (ending) return;
                ending = true;
                setupTimer?.Stop();
                setupTimer = null;
                Log.Info(name + ": hands-on settings time ended (" + why + ") after " + (int)(DateTime.UtcNow - started).TotalSeconds + " s");
                await EndSetupAsync(name);
            }
            col.Children.Add(Ui.Row(22, Ui.Action("I'm done", () => End("participant"))));
            WindowDocking.SideBySide(window, swFrame, station.DrawingWidthPct / 100.0);
            window.Show(Ui.Page(col, 560));
            setupTimer?.Stop();
            setupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            setupTimer.Tick += (o, e) =>
            {
                var remaining = left - (DateTime.UtcNow - started);
                clockText.Text = Countdown(Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds)));
                if (remaining <= TimeSpan.Zero) End("time up");
            };
            setupTimer.Start();
        }

        private async Task EndSetupAsync(string name)
        {
            WindowDocking.FillScreen(window);
            window.Activate();
            try
            {
                await sw.CloseScratchPartAsync();
                // Nothing may be open when the attempt starts: a part opened now would be a head start.
                var open = await sw.OpenDocumentsAsync();
                if (open.Count > 0)
                {
                    Log.Warn(name + " has " + open.Count + " document(s) open after the settings time: " + string.Join(", ", open));
                    window.Show(Screens.Message("Close the other files in SolidWorks",
                        "SolidWorks has " + open.Count + (open.Count == 1 ? " file" : " files") + " open. Close " + (open.Count == 1 ? "it" : "them") + " (File > Close), then press Check again. Your attempt starts with nothing open.",
                        ("Check again", () => _ = EndSetupAsync(name), true)));
                    return;
                }
            }
            catch (Exception ex)
            {
                // SolidWorks closed or stopped answering during set-up: start it again with the station's settings.
                Log.Error("SolidWorks didn't answer after the settings time", ex);
                await RestoreStationSettingsAsync(() => window.Show(Screens.Message("SolidWorks was restarted",
                    "It stopped during set-up, so it is back with the station's settings. You can carry on with those.", ("Continue", () => ShowReady(name), true))));
                return;
            }
            ShowReady(name);
        }

        // ---------------------------------------------------------------- putting the station's settings back

        private async Task CloseStationSolidWorksAsync()
        {
            await sw.CloseScratchPartAsync();
            var closed = await sw.ExitIfLaunchedAsync();
            await sw.ForgetSolidWorksAsync();
            for (var i = 0; i < 60 && SwSettings.SolidWorksRunning; i++) await Task.Delay(500);
            if (SwSettings.SolidWorksRunning) throw new InvalidOperationException("SolidWorks didn't close" + (closed ? "" : " (it wasn't started by the station)") + ".");
        }

        /// <summary>Before the next person: SolidWorks restarts with the settings this station had. Then <paramref name="then"/>.</summary>
        private async Task RestoreStationSettingsAsync(Action then)
        {
            settingsUsed = false;
            setupTimer?.Stop();
            setupTimer = null;
            WindowDocking.FillScreen(window);
            window.Show(Screens.Message("Getting the station ready", "Putting this station's SolidWorks settings back for the next person. This takes a minute or two."));
            try
            {
                await CloseStationSolidWorksAsync();
                await Task.Run(() => SwSettings.RestoreBaseline(SettingsFolder));
                await LoadKeysCoreAsync(selfTest: false);
            }
            catch (Exception ex)
            {
                Log.Error("Putting the station's SolidWorks settings back failed", ex);
                settingsUsed = SwSettings.ParticipantActive(SettingsFolder);
                window.Show(Screens.Message("The station isn't ready", "The station's SolidWorks settings couldn't be put back: " + ex.Message + " Staff: close SolidWorks if it is open, then press Try again.",
                    ("Try again", () => _ = RestoreStationSettingsAsync(then), true)));
                return;
            }
            then();
        }
    }
}
