using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.Core;
using Smc.Core.Attempts;
using Smc.Core.Timing;

namespace Smc.App.Station
{
    // Crashes mid-attempt (DESIGN.md 15). The station saves the clock every few seconds. If
    // SolidWorks goes away the clock pauses; if the app itself dies, the next start finds the
    // attempt still in progress. Either way staff choose: resume, end and grade the last save, or
    // abort. Time while it was down doesn't count (agreed 2026-11-05).
    internal sealed partial class StationController
    {
        private const int HeartbeatMs = 5000;
        private readonly Stopwatch heartbeat = new Stopwatch();
        private List<string> templateFeatures = new List<string>();
        private Process? swProcess;

        private async Task WatchSolidWorksAsync()
        {
            StopWatchingSolidWorks();
            try { swProcess = Process.GetProcessById(await sw.GetProcessIdAsync()); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { Log.Warn("Can't watch SolidWorks' process: " + ex.Message); }
        }

        private void StopWatchingSolidWorks()
        {
            swProcess?.Dispose();
            swProcess = null;
        }

        private bool SolidWorksGone()
        {
            try { return attempt != null && !submitting && swProcess != null && swProcess.HasExited; }
            catch (InvalidOperationException) { return false; }
        }

        private void SaveHeartbeat()
        {
            var a = attempt;
            if (a == null) return;
            heartbeat.Restart();
            a.Clock = new AttemptClock
            {
                ElapsedMs = (long)clock.Elapsed.TotalMilliseconds,
                StageIndex = stageIndex,
                StageStartMs = (long)stageStart.TotalMilliseconds,
                SavedUtc = DateTime.UtcNow,
                TemplateFeatures = templateFeatures,
            };
            try { Store.Save(a, newRevision: false); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Saving the clock: " + ex.Message); }
        }

        private void OnSolidWorksGone()
        {
            tick.Stop();
            clock.Pause();
            inBrainstorm = false;
            StopWatchingSolidWorks();
            SaveHeartbeat();
            Log.Error("SolidWorks closed during attempt " + attempt!.AttemptId + " at " + ContestClock.Format(clock.Elapsed));
            attempt.AdminNotes.Add("SolidWorks closed at " + ContestClock.Format(clock.Elapsed) + " (" + DateTime.Now.ToString("g", CultureInfo.CurrentCulture) + "); the clock was paused until staff resumed.");
            _ = sw.ForgetSolidWorksAsync();
            keysLost = true;
            WindowDocking.FillScreen(window);
            ShowRecovery("SolidWorks closed unexpectedly. The clock is paused at " + ContestClock.Format(clock.Elapsed) + " and this time isn't counted.");
        }

        private bool keysLost;

        // At start-up: an attempt this station didn't finish.
        private bool ShowInterruptedAttempt()
        {
            var interrupted = Store.LoadAll().Where(a => a.Status == AttemptStatus.InProgress && string.Equals(a.StationId, station.StationId, StringComparison.OrdinalIgnoreCase)).ToList();
            LivePart.Sweep(interrupted.Select(a => a.LivePath));
            // From before the clock was saved, or never got as far as modeling: nothing to resume.
            foreach (var old in interrupted.Where(a => a.Clock == null))
            {
                old.Status = AttemptStatus.Aborted;
                old.FinishedUtc = old.FinishedUtc ?? DateTime.UtcNow;
                old.AdminNotes.Add("Interrupted before modeling started; marked aborted when the station restarted.");
                Store.Save(old);
                Log.Warn("Attempt " + old.AttemptId + " (" + old.Entrant.Name + ") had no saved clock: marked aborted");
            }
            var a2 = interrupted.Where(a => a.Clock != null).OrderByDescending(a => a.StartedUtc).FirstOrDefault();
            if (a2 == null) return false;

            attempt = a2;
            templateFeatures = a2.Clock!.TemplateFeatures;
            stageIndex = a2.Stages.Count; // parts already graded stay graded
            clock.Restore(TimeSpan.FromMilliseconds(a2.Clock.ElapsedMs));
            stageStart = stageIndex == a2.Clock.StageIndex ? TimeSpan.FromMilliseconds(a2.Clock.StageStartMs) : clock.Elapsed;
            a2.AdminNotes.Add("The station stopped during this attempt; " + ContestClock.Format(a2.Clock.ElapsedMs) + " counted up to the last save of the clock (" + a2.Clock.SavedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + ").");
            Log.Warn("Attempt " + a2.AttemptId + " (" + a2.Entrant.Name + ") was interrupted at " + ContestClock.Format(a2.Clock.ElapsedMs));
            ShowRecovery(a2.Entrant.Name + "'s attempt was interrupted when the station stopped. The clock is paused at " + ContestClock.Format(a2.Clock.ElapsedMs) + "; the time since then isn't counted.");
            return true;
        }

        private void ShowRecovery(string what, string? problem = null)
        {
            window.Show(Screens.Message("Staff: this attempt is paused",
                what + (problem != null ? "\n\nThat didn't work: " + problem : "") + "\n\nResume reopens the part from its last save.",
                ("Resume the attempt", () => _ = RecoverAsync(what, endNow: false), true),
                ("End and grade the last save", () => _ = RecoverAsync(what, endNow: true), false),
                ("Abort the attempt", () => _ = AbortFromRecoveryAsync(), false)));
        }

        private async Task RecoverAsync(string what, bool endNow)
        {
            if (!await StaffAsync(endNow ? "End and grade this attempt" : "Resume this attempt", endNow ? "End and grade" : "Resume")) return;
            var a = attempt!;
            window.Show(Screens.Message("Getting SolidWorks ready", "Starting SolidWorks and reopening the part. This can take a minute."));
            try
            {
                if (keysLost)
                {
                    await LoadKeysCoreAsync(selfTest: false);
                    keysLost = false;
                }
                await sw.ResumePartAsync(a.AttemptId, a.LivePath.Length > 0 ? a.LivePath : Path.Combine(Store.FolderFor(a.AttemptId), "work.SLDPRT"), templateFeatures);
            }
            catch (Exception ex)
            {
                Log.Error("Recovering attempt " + a.AttemptId, ex);
                ShowRecovery(what, ex.Message);
                return;
            }

            if (a.Stages.Count > 0 && !AttemptScoring.ShouldContinue(a.Stages, a.StageCount))
            {
                await FinishAttemptAsync(); // every part was graded before it stopped
                return;
            }
            if (recorder == null && Event.RecordProcess) recorder = new ProcessRecorder(Store.FolderFor(a.AttemptId));
            submitting = false;
            a.AdminNotes.Add((endNow ? "Ended by staff" : "Resumed by staff") + " at " + DateTime.Now.ToString("g", CultureInfo.CurrentCulture) + ".");
            var stageText = Event.Stages.Count > 1 ? StageTitle(stageIndex) + " of " + Event.Stages.Count : StageTitle(stageIndex);
            modeling = new ModelingScreen(Event.Name, a.Entrant.Name, stageText);
            window.Show(modeling);
            await modeling.Viewer.ShowAsync(package!.ReadDrawing(stageIndex));
            swFrame = new IntPtr(await sw.GetFrameHandleAsync());
            await sw.ActivateAttemptPartAsync();
            await WatchSolidWorksAsync();
            ResumeModeling();
            if (endNow) await SubmitAsync(auto: false);
        }

        // Like StartModeling, but the part's clock carries on from where it stopped.
        private void ResumeModeling()
        {
            var stage = Event.Stages[stageIndex];
            var footnote = (stage.MaterialHint.Length > 0 ? "Material: " + stage.MaterialHint + ". " : "")
                + "One submit: finish your feature first. Ctrl+S now and then.";
            modeling!.SetModeling("Submit " + StageTitle(stageIndex), footnote, () => _ = OnSubmitClickedAsync());
            clock.Start();
            tick.Start();
            modelPoll.Restart();
            fastPoll = false;
            settingsGrace = 0;
            SaveHeartbeat();
            WindowDocking.SideBySide(window, swFrame, station.DrawingWidthPct / 100.0);
            OnTick();
            Log.Info("Attempt " + attempt!.AttemptId + " resumed at " + ContestClock.Format(clock.Elapsed));
        }

        private async Task AbortFromRecoveryAsync()
        {
            if (!await StaffAsync("Abort this attempt", "Abort attempt")) return;
            attempt!.AdminNotes.Add("Aborted by staff after an interruption, at " + DateTime.Now.ToString("g", CultureInfo.CurrentCulture) + ".");
            await EndAbortedAsync();
        }
    }
}
