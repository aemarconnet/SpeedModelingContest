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
    // station's own settings are SolidWorks' factory settings (2026-12-10; with FactorySettings
    // off, the settings this PC had): they come back before the next person, also after a crash,
    // and when the station closes it asks whether this PC gets its own settings back.
    // Only offered when the station started SolidWorks itself: it has to
    // restart it, and it never closes a SolidWorks someone else opened. While the station runs,
    // SolidWorks' add-ins are off except 3Dconnexion's.
    internal sealed partial class StationController
    {
        private SwConnectionInfo? swInfo;
        private bool settingsUsed;      // a participant's settings may be in SolidWorks: restore before the next person
        private bool baselineSaved;     // the station's own settings are on disk, saved before anyone touched SolidWorks
        private bool restoringSettings; // "Getting the station ready" (or its "Try again") is on screen: nothing else may take it over
        private int factoryYear;        // > 0: this run set that SOLIDWORKS year to factory settings, and goes back to them
        private string? settingsNote;   // goes on the attempt's record
        private DispatcherTimer? setupTimer;

        private static string SettingsFolder => SwSettings.Folder(AppFolder);
        private bool OffersPersonalSettings => Event.PersonalSettings && baselineSaved && swInfo != null && swInfo.Launched && swInfo.Year > 0;

        /// <summary>Before the station first starts SolidWorks.</summary>
        private async Task PrepareSolidWorksSettingsAsync()
        {
            if (swInfo != null) return; // "Try again" after SolidWorks was already started here
            var leftover = SwSettings.ParticipantActive(SettingsFolder);
            var resumed = false;
            if (leftover && (SwSettings.SolidWorksRunning || Store.LoadAll().Any(a => a.Status == Smc.Core.Attempts.AttemptStatus.InProgress && station.IsThisStation(a.StationId))))
            {
                // The station stopped while a participant had SolidWorks. What they loaded stays for
                // that person's attempt, if it is resumed; the station's go back before the next
                // person if those were their own settings, and otherwise when the station closes.
                settingsUsed = SwSettings.OwnSettingsActive(SettingsFolder);
                Log.Warn(settingsUsed
                    ? "A participant's SolidWorks settings are still loaded from before the station stopped; the station's own go back before the next person"
                    : "The station stopped while a participant had SolidWorks; its own settings go back when it closes");
                leftover = false;
                resumed = true;
            }
            if (SwSettings.SolidWorksRunning)
            {
                if (Event.ContestAddIns) Log.Warn("SolidWorks was already running: its add-ins stay as they are, and participants aren't offered their own settings. Close SolidWorks and let the station start it for both.");
                if (SwSettings.AddInsSaved(SettingsFolder)) Log.Warn("This PC's add-ins are still switched off from an earlier run: they are put back when the station closes with SolidWorks closed");
                return;
            }
            // Factory settings for everyone (DESIGN.md 5.5, asked by Alex 2026-12-10): which SolidWorks will start?
            var year = Event.FactorySettings ? SwSettings.InstalledYear() : 0;
            if (Event.FactorySettings && year == 0)
                Log.Warn("Couldn't tell which SOLIDWORKS version starts on this PC, so it runs with this PC's own settings, not factory settings");
            var waiting = SwSettings.PendingYear(SettingsFolder);
            if (year > 0 && waiting > 0 && waiting != year)
            {
                // A copy from another SolidWorks version still waits: put that back first, and never empty a key that has no copy.
                Log.Warn("A copy of this PC's SOLIDWORKS " + waiting + " settings still waits, and SOLIDWORKS " + year + " starts now: the copy is put back, and this run uses this PC's own settings");
                year = 0;
            }
            await Task.Run(() =>
            {
                if (year > 0)
                {
                    // This PC's own settings are copied first (once), then SolidWorks' key is emptied.
                    // An interrupted attempt keeps what its participant had until it ends.
                    if (resumed) SwSettings.AdoptSavedAsPersonal(SettingsFolder, year);
                    else
                    {
                        // A participant's settings left by a run without factory settings: this PC's own
                        // go back first, so that the copy made next is of those and not of the participant's.
                        if (leftover && !SwSettings.PersonalPending(SettingsFolder) && SwSettings.HasSavedSettings(SettingsFolder)) SwSettings.RestoreBaseline(SettingsFolder);
                        SwSettings.SavePersonal(SettingsFolder, year); // if this fails, nothing is emptied
                        SwSettings.ResetToFactory(SettingsFolder, year, forContest: true);
                    }
                    factoryYear = year;
                    baselineSaved = true;
                }
                else if (SwSettings.PersonalPending(SettingsFolder)) SwSettings.RestorePersonal(SettingsFolder); // an earlier run left factory settings; this one runs on the PC's own
                else if (leftover) SwSettings.RestoreBaseline(SettingsFolder);
                if (Event.ContestAddIns) SwSettings.ContestAddIns(SettingsFolder);
                else SwSettings.RestoreAddIns(SettingsFolder); // still off from an earlier run that didn't close cleanly
            });
        }

        /// <summary>
        /// Once the station has started SolidWorks and before anyone sits down: this PC's settings
        /// are saved, so they can go back whatever a participant changes.
        /// </summary>
        private async Task SaveStationSettingsAsync()
        {
            if (factoryYear > 0)
            {
                if (swInfo != null && swInfo.Year > 0 && swInfo.Year != factoryYear)
                {
                    // The station can't go back to factory settings for a version it didn't empty: no own settings for participants.
                    Log.Error("SOLIDWORKS " + swInfo.Year + " started, but SOLIDWORKS " + factoryYear + " was set to factory settings: participants aren't offered their own settings. Check which version is registered on this PC");
                    baselineSaved = false;
                }
                return;
            }
            if (baselineSaved || !Event.PersonalSettings || swInfo == null || !swInfo.Launched || swInfo.Year <= 0) return;
            var year = swInfo.Year;
            try
            {
                await Task.Run(() => SwSettings.SaveBaseline(SettingsFolder, year));
                baselineSaved = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            {
                Log.Error("SolidWorks' settings couldn't be saved, so participants aren't offered their own", ex);
            }
        }

        /// <summary>A participant is about to get SolidWorks: from now on the station's settings must go back (see SwSettings.MarkParticipant).</summary>
        private void MarkParticipantHasSolidWorks(bool ownSettings)
        {
            if (!baselineSaved || swInfo == null) return;
            SwSettings.MarkParticipant(SettingsFolder, swInfo.Year, ownSettings, needsSavedSettings: factoryYear == 0);
        }

        /// <summary>When the station closes, after its SolidWorks has closed.</summary>
        private void RestoreSolidWorksSettingsAtShutdown()
        {
            try
            {
                if (factoryYear == 0 && !SwSettings.ParticipantActive(SettingsFolder) && !SwSettings.PersonalPending(SettingsFolder) && !SwSettings.AddInsSaved(SettingsFolder)) return;
                // SolidWorks writes its settings as it closes: a slow one the station started gets a little longer.
                for (var i = 0; i < 40 && swInfo != null && swInfo.Launched && SwSettings.SolidWorksRunning; i++) System.Threading.Thread.Sleep(500);
                if (SwSettings.SolidWorksRunning)
                {
                    Log.Warn("SolidWorks is still running: its settings and add-ins are put back the next time the station starts or closes with SolidWorks closed");
                    if (SwSettings.PersonalPending(SettingsFolder) && !Program.RestartWhenClosed)
                        MessageBox.Show(
                            "SolidWorks is still running, so this PC's own SolidWorks settings can't be put back now.\n\n" +
                            "Close SolidWorks, then start the contest app and close it once more: it asks then.\n\n" +
                            "The copy: " + SwSettings.PersonalCopyPath(SettingsFolder),
                            SettingsQuestionTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                string? question = null;
                try
                {
                    if (factoryYear > 0)
                    {
                        // Factory settings: nothing a participant changed stays, then staff choose what this PC keeps.
                        question = "SolidWorks' settings on this PC couldn't be set back to factory settings: they may hold what the last participant changed.";
                        SwSettings.ResetToFactory(SettingsFolder, factoryYear, forContest: false);
                        question = "SolidWorks on this PC is now on its factory settings.";
                    }
                    else if (SwSettings.PersonalPending(SettingsFolder))
                        question = "SolidWorks on this PC was left on its factory settings when the contest app last closed."; // this run changed nothing
                    else SwSettings.RestoreBaseline(SettingsFolder);
                }
                catch (Exception ex) { Log.Error("Putting SolidWorks' settings back failed", ex); }
                // Whatever this run did: add-ins saved by an earlier run that didn't close cleanly go back too.
                try { SwSettings.RestoreAddIns(SettingsFolder); }
                catch (Exception ex) { Log.Error("Putting SolidWorks' add-ins back failed", ex); }
                // The question comes last: all that needs no answer is done, whatever happens to the PC while it waits.
                if (question != null) AskToRestoreThisPcsSettings(question);
            }
            catch (Exception ex)
            {
                Log.Error("Putting SolidWorks' settings and add-ins back failed", ex);
            }
        }

        /// <summary>
        /// The station is closed and SolidWorks is on factory settings: does this PC get back the
        /// settings it had before the station started SolidWorks? (Asked by Alex 2026-12-10.)
        /// "No" keeps the copy, and the question comes again the next time the station closes.
        /// </summary>
        private void AskToRestoreThisPcsSettings(string state)
        {
            if (!SwSettings.PersonalPending(SettingsFolder)) return; // this Windows user had no SolidWorks settings before
            var copy = SwSettings.PersonalCopyPath(SettingsFolder);
            if (Program.RestartWhenClosed)
            {
                Log.Info("The app is starting again: it asks about this PC's own SolidWorks settings when the station is closed for good");
                return;
            }
            var answer = MessageBox.Show(
                state + "\n\n" +
                "Put back the SolidWorks settings this PC had before the contest app started SolidWorks?\n\n" +
                "Yes: this PC's own settings come back.\n" +
                "No: SolidWorks stays on factory settings. The copy is kept, and this question comes again the next time the station closes.\n\n" +
                "The copy: " + copy,
                SettingsQuestionTitle, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes)
            {
                Log.Info("Staff left SolidWorks on its factory settings; this PC's own are kept in " + copy + " and the station asks again when it next closes");
                return;
            }
            try
            {
                SwSettings.RestorePersonal(SettingsFolder);
            }
            catch (Exception ex)
            {
                // Staff asked for it: a failure must be seen, not only logged.
                Log.Error("Putting this PC's own SolidWorks settings back failed", ex);
                MessageBox.Show(
                    "This PC's SolidWorks settings couldn't be put back: " + ex.Message + "\n\n" +
                    "The copy is still there: " + copy + "\n\n" +
                    "Start the contest app and close it once more to try again. Or, with SolidWorks closed, double-click that file and answer Yes: Windows then adds the settings back.",
                    SettingsQuestionTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private const string SettingsQuestionTitle = "Speed Modeling Contest: this PC's SolidWorks settings";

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
            // Off the offer screen first: its buttons must not start a second flow while the file is read.
            window.Show(Screens.Message("Reading your settings file", "One moment..."));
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
                MarkParticipantHasSolidWorks(ownSettings: true);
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
                MarkParticipantHasSolidWorks(ownSettings: true);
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
            restoringSettings = true; // until it has worked: ShowIdle and the staff panels wait (review 2026-12-10)
            settingsUsed = false;
            setupTimer?.Stop();
            setupTimer = null;
            WindowDocking.FillScreen(window);
            window.Show(Screens.Message("Getting the station ready", "Putting this station's SolidWorks settings back for the next person. This takes a minute or two."));
            try
            {
                await CloseStationSolidWorksAsync();
                await Task.Run(() =>
                {
                    if (factoryYear > 0) SwSettings.ResetToFactory(SettingsFolder, factoryYear, forContest: true);
                    else SwSettings.RestoreBaseline(SettingsFolder);
                });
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
            restoringSettings = false;
            then();
        }
    }
}
