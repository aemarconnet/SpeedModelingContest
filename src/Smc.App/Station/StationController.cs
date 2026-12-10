using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Smc.Core;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Timing;
using Smc.SolidWorks;
using Smc.SolidWorks.Grading;

namespace Smc.App.Station
{
    /// <summary>
    /// The station state machine (DESIGN.md 5): Idle, Instructions, Registration,
    /// Ready, Modeling, Grading, (next stage), Result, Leaderboard. Results are kept in the
    /// local store and delivered to other PCs per station.json (StationController.Delivery.cs).
    /// </summary>
    internal sealed partial class StationController
    {
        private static readonly string AppFolder = AppDomain.CurrentDomain.BaseDirectory;
        private const int LeaderboardSeconds = 30;

        private readonly StationWindow window;
        private readonly SwSession sw = new SwSession();
        private readonly ContestClock clock = new ContestClock();
        private readonly DispatcherTimer tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        private readonly DispatcherTimer idleReturn = new DispatcherTimer { Interval = TimeSpan.FromSeconds(LeaderboardSeconds) };
        private readonly HashSet<int> warned = new HashSet<int>();

        private StationConfig station = new StationConfig();
        private EventPackage? package;   // the event; a sealed one holds its keys in memory once unlocked (DESIGN.md 4.2)
        private AttemptStore? store;
        private readonly List<string> openedDocuments = new List<string>(); // opened in SolidWorks during the current part (DESIGN.md 8)
        private Entrant? pending;
        private Attempt? attempt;
        private int stageIndex;
        private TimeSpan stageStart;
        private ModelingScreen? modeling;
        private bool submitting;
        private bool shuttingDown;

        private IntPtr swFrame;
        private bool inBrainstorm;
        private bool swMinimized;
        private bool checkingUse;
        private int brainstormSec;
        private long brainstormMs;
        private string brainstormEndedBy = "";
        private readonly Stopwatch brainstormWatch = new Stopwatch();
        private readonly Stopwatch usePoll = new Stopwatch();

        private const int ModelPollMs = 500;
        private const int ModelPollFastMs = 250;  // while a sketch or PropertyManager is open: its held frame stays fresh
        private ProcessRecorder? recorder;   // silent process shots (DESIGN.md 5.4); null when the event turns them off
        private bool pollingModel;
        private bool fastPoll;
        private int settingsGrace;
        private readonly Stopwatch modelPoll = new Stopwatch();
        private Task videoTask = Task.CompletedTask;

        public StationController(StationWindow window)
        {
            this.window = window;
            tick.Tick += (s, e) => OnTick();
            idleReturn.Tick += (s, e) => ShowIdle();
            boardRefresh.Tick += (s, e) => _ = RefreshBoardAsync();
            window.StaffKey += OnStaffKey;
            window.CanClose = CanClose;
            window.Closed += (s, e) => Shutdown();
        }

        private EventConfig Event => package?.Config ?? throw new InvalidOperationException("No event loaded.");
        private AttemptStore Store => store ?? throw new InvalidOperationException("No event loaded.");
        private string StageTitle(int i) => Event.Stages[i].Title.Length > 0 ? Event.Stages[i].Title : "Part " + (i + 1);
        private static string Countdown(int seconds) => string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", seconds / 60, seconds % 60);

        // ---------------------------------------------------------------- startup

        public async Task StartAsync()
        {
            window.Show(Screens.Message("Preparing the station", "Loading the event..."));
            try
            {
                joinSearch?.Stop();
                joinSearch = null;
                var loaded = StationConfig.Load(AppFolder);
                if (loaded == null || string.IsNullOrWhiteSpace(loaded.Event))
                {
                    // Only the app, no event yet: join a host and get its exam (DESIGN.md 11.3).
                    station = loaded ?? new StationConfig();
                    Log.Info("No event chosen on this PC yet: showing the set-up screen");
                    ShowSetup();
                    return;
                }
                station = loaded;
                var folder = station.EventFolder(AppFolder);
                // Keep an unlocked event across "Try again", unless station.json now names another one.
                if (package == null || !string.Equals(package.Config.Folder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    package = null;
                    package = EventPackage.Load(folder);
                    store = new AttemptStore(Path.Combine(AppFolder, "data", Event.EventId));
                    window.Title = "Speed Modeling Contest · " + Event.Name;
                    Log.Info("Station " + station.StationId + " event " + Event.EventId + " (" + Event.Stages.Count + " stage(s), " + (package.IsSealed ? "sealed" : "NOT sealed") + ")");
                    var swept = TempKeyFiles.SweepLeftovers();
                    if (swept > 0) Log.Warn("Removed " + swept + " decrypted-key folder(s) left by an earlier crash");
                }
                // An event with its unlock file opens without the password; staff actions still ask for it.
                if (!package.IsUnlocked && package.HasUnlockFile)
                {
                    var p = package;
                    if (await Task.Run(() => p.UnlockWithFile())) Log.Info("Event opened with its unlock file: no password at start");
                }
                if (!package.IsUnlocked)
                {
                    ShowUnlock();
                    return;
                }
                await LoadKeysAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Station startup failed", ex);
                window.Show(Screens.Message("The station isn't ready", ex.Message,
                    ("Try again", () => _ = StartAsync(), true), ("Prepare an event", OpenPrepare, false), ("Quit", () => window.Close(), false)));
            }
        }

        // A sealed event: staff type the password once; the derived keys stay in memory only.
        private void ShowUnlock()
        {
            var parts = Event.Stages.Count == 1 ? "1 part" : Event.Stages.Count + " parts";
            window.Show(Screens.Unlock(Event.Name,
                "The drawings and answer keys (" + parts + ") are sealed. The station checks every file and starts SolidWorks once it is unlocked.",
                async typed =>
                {
                    var p = package!;
                    try
                    {
                        if (!await Task.Run(() => p.Unlock(typed))) return "That isn't this event's password.";
                    }
                    catch (Exception ex) when (ex is Smc.Core.Sealing.SealException || ex is IOException || ex is InvalidDataException || ex is Newtonsoft.Json.JsonException)
                    {
                        Log.Error("Unlocking the event failed", ex);
                        return ex.Message;
                    }
                    Log.Info("Event unlocked (prepared " + p.Secrets!.PreparedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + " with " + p.Secrets.PreparedWith + ")");
                    _ = StartAsync();
                    return null;
                },
                () => window.Close()));
        }

        private async Task LoadKeysAsync()
        {
            window.Show(Screens.Message("Preparing the station",
                "Starting SolidWorks and checking the answer key" + (Event.Stages.Count > 1 ? "s" : "") + ". This can take a minute."));
            await PrepareSolidWorksSettingsAsync();
            await LoadKeysCoreAsync(selfTest: true);
            await SaveStationSettingsAsync();
            Log.Info("Attempts start from the part template " + await sw.CheckPartTemplateAsync(Event.TemplatePath));
            SetUpDelivery();
            if (!ShowInterruptedAttempt()) ShowIdle();
        }

        private async Task LoadKeysCoreAsync(bool selfTest)
        {
            EventKeys loaded;
            // A sealed event's keys are decrypted to a temp folder only while SolidWorks loads them.
            var files = TempKeyFiles.Write(package!);
            try
            {
                loaded = await sw.PrepareEventAsync(files.Paths.ToList(), selfTest, Event.Integrity.ForbiddenFeatureTypes);
            }
            finally
            {
                await Task.Run(() => files.Dispose());
            }
            swInfo = loaded.Connection;
            Log.Info("Station ready on " + loaded.Connection.Display);
            var secrets = package!.Secrets;
            for (var i = 0; secrets != null && i < loaded.Keys.Count && i < secrets.Stages.Count; i++)
            {
                var problems = KeyMetrics.Compare(secrets.Stages[i], Prepare.EventPreparer.Metrics(loaded.Keys[i]));
                if (problems.Count > 0)
                    Log.Warn("Key " + (i + 1) + " measures differently on this PC than when the event was prepared (" + secrets.PreparedWith + "): " + string.Join("; ", problems));
            }
        }

        private void OpenPrepare()
        {
            var prepare = new Prepare.PrepareEventWindow { Owner = window };
            prepare.ShowDialog();
            if (prepare.StationChanged) _ = StartAsync();
        }

        // ---------------------------------------------------------------- participant flow

        private void ShowIdle()
        {
            // SolidWorks is restarting with the station's settings: that flow shows the idle screen when it is done.
            if (restoringSettings) return;
            // A participant's SolidWorks settings go before anyone else sits down (DESIGN.md 5.5).
            if (settingsUsed && attempt == null)
            {
                idleReturn.Stop();
                _ = RestoreStationSettingsAsync(ShowIdle);
                return;
            }
            idleReturn.Stop();
            pending = null;
            ReleaseReservation(); // back to idle before Start: the person may register again
            WindowDocking.FillScreen(window);
            idleScreen = ResultScreens.Idle(Event.Name, Rank(), Event.Stages.Count, ShowInstructions, IsFrozen());
            ShowBoardScreen(idleScreen);
        }

        private void ShowInstructions() =>
            window.Show(Screens.Instructions(Event.Name, Event.InstructionsText(AppFolder), ShowRegistration, ShowIdle));

        private void ShowRegistration() => window.Show(Screens.Registration(Event.ConsentText, RegisterAsync, ShowIdle));

        private void ShowReady(string name)
        {
            var parts = Event.Stages.Count == 1 ? "one part" : Event.Stages.Count + " parts (the next unlocks when you pass the one before)";
            var limit = Event.TimeLimitSec > 0 ? " Time limit: " + ContestClock.Format(Event.TimeLimitSec * 1000L).Replace(".0", "") + "; at zero your model is submitted as it is." : "";
            var material = Event.Stages[0].MaterialHint.Length > 0 ? " Apply the material named on the drawing (" + Event.Stages[0].MaterialHint + "): mass is graded." : " Apply the material named on the drawing: mass is graded.";
            var brainstorm = Event.BrainstormFor(0) > 0
                ? " First you get " + Countdown(Event.BrainstormFor(0)) + " to brainstorm: study the drawing before SolidWorks opens. That time isn't counted, " +
                  "but your clock starts the moment you use SolidWorks."
                : "";
            window.Show(Screens.Ready(name, "You will model " + parts + "." + brainstorm + limit + material + " You get one submit per part.",
                () => _ = BeginAttemptAsync(), CancelRegistration));
        }

        private async Task BeginAttemptAsync()
        {
            if (pending == null) return;
            window.Show(Screens.Message("Opening a new part", "One moment while SolidWorks gets ready..."));
            try
            {
                attempt = new Attempt
                {
                    AttemptId = pendingAttemptId ?? Guid.NewGuid().ToString("N"), // the ID the contact was reserved under
                    EventId = Event.EventId,
                    StationId = station.StationId,
                    Entrant = pending,
                    StageCount = Event.Stages.Count,
                    StartedUtc = DateTime.UtcNow,
                };
                if (settingsNote != null) attempt.AdminNotes.Add(settingsNote);
                settingsNote = null;
                pending = null;
                pendingAttemptId = null; // Start pressed: the reservation is permanent (DESIGN.md 10)
                reservedHash = null;
                // A sealed event's live part stays out of the data folder (DESIGN.md 8).
                var work = package!.IsSealed ? LivePart.NewPath() : Path.Combine(Store.FolderFor(attempt.AttemptId), "work.SLDPRT");
                attempt.LivePath = work;
                Store.Save(attempt);
                // From here they can change any SolidWorks option: the station's settings go back at the latest when it closes.
                try { MarkParticipantHasSolidWorks(ownSettings: false); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Couldn't note that a participant has SolidWorks: " + ex.Message); }
                await sw.StartPartAsync(Event.TemplatePath, attempt.AttemptId, work);
                templateFeatures = await sw.GetTemplateFeaturesAsync();
                recorder = Event.RecordProcess ? new ProcessRecorder(Store.FolderFor(attempt.AttemptId)) : null;
                openedDocuments.Clear();
                clock.Reset();
                warned.Clear();
                stageIndex = 0;
                Log.Info("Attempt " + attempt.AttemptId + " started for " + attempt.Entrant.Name);
                await BeginStageAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Couldn't start the attempt", ex);
                if (attempt != null)
                {
                    // They never got to model: void it, so it frees their contact and they can try again.
                    attempt.Status = AttemptStatus.Voided;
                    attempt.AdminNotes.Add("Start failed, so it was voided and they can register again: " + ex.Message);
                    attempt.FinishedUtc = DateTime.UtcNow;
                    Store.Save(attempt);
                    _ = QueueDelivery(attempt); // a host frees their registration too
                    attempt = null;
                }
                window.Show(Screens.Message("Something went wrong", "SolidWorks couldn't open a new part: " + ex.Message + "\n\nThis entry wasn't counted, so they can register again. Please ask a staff member.",
                    ("Back to start", ShowIdle, true)));
            }
        }

        private async Task BeginStageAsync()
        {
            var a = attempt!;
            var stage = Event.Stages[stageIndex];
            var stageText = Event.Stages.Count > 1 ? StageTitle(stageIndex) + " of " + Event.Stages.Count : StageTitle(stageIndex);
            brainstormMs = 0;
            brainstormEndedBy = "";
            modeling = new ModelingScreen(Event.Name, a.Entrant.Name, stageText);
            window.Show(modeling);
            await modeling.Viewer.ShowAsync(package!.ReadDrawing(stageIndex)); // decrypted in memory only

            swFrame = new IntPtr(await sw.GetFrameHandleAsync());
            await sw.ActivateAttemptPartAsync();
            await WatchSolidWorksAsync();

            var seconds = Event.BrainstormFor(stageIndex);
            if (seconds > 0) BeginBrainstorm(seconds);
            else StartModeling();
        }

        // ---------------------------------------------------------------- brainstorm (DESIGN.md 5.1)
        // The drawing fills the screen and SolidWorks is minimized. It ends when the countdown
        // runs out, when the participant presses "Start modeling now", or the moment they use
        // SolidWorks (restore its window, start a sketch, change the part): the clock must be
        // running from their first action in SolidWorks.

        private void BeginBrainstorm(int seconds)
        {
            WindowDocking.FillScreen(window);
            swMinimized = WindowDocking.Minimize(swFrame);
            window.Activate();
            brainstormSec = seconds;
            brainstormWatch.Restart();
            usePoll.Restart();
            inBrainstorm = true;
            modeling!.SetBrainstorm(
                "Study the drawing; the clock isn't running. SolidWorks opens and your clock starts when the countdown ends, " +
                "when you press Start modeling now, or as soon as you use SolidWorks.",
                () => EndBrainstorm("participant", "Start modeling now"));
            Log.Info(string.Format("Stage {0} brainstorm: {1} s{2}", stageIndex + 1, seconds, swMinimized ? "" : " (SolidWorks couldn't be minimized)"));
            tick.Start();
            OnTick();
        }

        private void OnBrainstormTick()
        {
            var left = TimeSpan.FromSeconds(brainstormSec) - brainstormWatch.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                EndBrainstorm("time", "countdown ended");
                return;
            }
            modeling?.UpdateBrainstorm(Countdown((int)Math.Ceiling(left.TotalSeconds)));

            if (swMinimized && !WindowDocking.IsMinimized(swFrame))
            {
                EndBrainstorm("solidworks", "SolidWorks window opened");
                return;
            }
            if (!checkingUse && usePoll.ElapsedMilliseconds >= 500)
            {
                checkingUse = true;
                usePoll.Restart();
                _ = CheckSolidWorksUseAsync();
            }
        }

        private async Task CheckSolidWorksUseAsync()
        {
            try
            {
                var what = await sw.DetectSolidWorksUseAsync();
                if (what != null && inBrainstorm) EndBrainstorm("solidworks", what);
            }
            finally
            {
                checkingUse = false;
            }
        }

        private void EndBrainstorm(string by, string detail)
        {
            if (!inBrainstorm) return;
            inBrainstorm = false;
            brainstormMs = Math.Min((long)brainstormWatch.Elapsed.TotalMilliseconds, brainstormSec * 1000L);
            brainstormEndedBy = by;
            Log.Info(string.Format("Stage {0} brainstorm ended after {1} ms: {2}", stageIndex + 1, brainstormMs, detail));
            StartModeling();
            if (by == "solidworks") window.ShowToast("You started in SolidWorks, so your clock is running.");
        }

        private void StartModeling()
        {
            var stage = Event.Stages[stageIndex];
            var footnote = (stage.MaterialHint.Length > 0 ? "Material: " + stage.MaterialHint + ". " : "")
                + "One submit: finish your feature first. Ctrl+S now and then.";
            modeling!.SetModeling("Submit " + StageTitle(stageIndex), footnote, () => _ = OnSubmitClickedAsync());

            // The clock starts the moment SolidWorks is theirs (DESIGN.md 5.1): first, then the docking.
            stageStart = clock.Elapsed;
            clock.Start();
            tick.Start();
            modelPoll.Restart();
            fastPoll = false;
            settingsGrace = 0;
            SaveHeartbeat();
            WindowDocking.SideBySide(window, swFrame, station.DrawingWidthPct / 100.0);
            OnTick();
        }

        private void OnTick()
        {
            if (SolidWorksGone())
            {
                OnSolidWorksGone();
                return;
            }
            if (inBrainstorm)
            {
                OnBrainstormTick();
                return;
            }
            if (modeling == null || !clock.IsRunning) return;
            var remaining = clock.Remaining(Event.TimeLimitSec);
            var warn = false;
            if (remaining.HasValue)
            {
                foreach (var w in Event.TimeWarningsSec)
                {
                    if (remaining.Value.TotalSeconds <= w && warned.Add(w))
                        window.ShowToast(ContestClock.Format(w * 1000L).Replace(".0", "") + " left. At zero your model is submitted as it is.");
                }
                warn = Event.TimeWarningsSec.Count > 0 && remaining.Value.TotalSeconds <= Event.TimeWarningsSec.Last();
                if (remaining.Value <= TimeSpan.Zero && !submitting)
                {
                    window.CancelConfirm();
                    _ = SubmitAsync(auto: true);
                    return;
                }
            }
            modeling.UpdateClock(ContestClock.Format(clock.Elapsed), remaining.HasValue ? ContestClock.Format(remaining.Value).Split('.')[0] : null, warn);
            if (heartbeat.ElapsedMilliseconds >= HeartbeatMs) SaveHeartbeat();

            if (!pollingModel && !submitting && modelPoll.ElapsedMilliseconds >= (fastPoll ? ModelPollFastMs : ModelPollMs))
            {
                pollingModel = true;
                modelPoll.Restart();
                _ = PollModelAsync();
            }
        }

        // Watches the participant's SolidWorks while the clock runs: other documents opened go in
        // the integrity record (DESIGN.md 8), and the build gets silent process shots (DESIGN.md 5.4):
        // - each sketch as it was just before it was exited, dimensions showing;
        // - each feature's PropertyManager just before OK (its settings), then the feature itself.
        // While a sketch or PropertyManager is open, the newest frame of it is held in memory and
        // polling is faster, so the frame kept is at most a quarter second old. Nothing shows on
        // screen; a failure is logged and the contest goes on.
        private async Task PollModelAsync()
        {
            try
            {
                var part = stageIndex;
                var change = await sw.PollModelChangeAsync();
                if (change == null) return;
                if (change.OpenedDocuments.Count > 0 && attempt != null) openedDocuments.AddRange(change.OpenedDocuments);
                if (recorder == null || submitting || !clock.IsRunning || part != stageIndex) return;
                var now = (long)clock.Elapsed.TotalMilliseconds;
                var names = string.Join(", ", change.Names);
                var steps = ProcessShotRules.Plan(change.Kind, change.Names.ToList(), change.OpenSketch, change.CommandTitle,
                    recorder.HeldKey(ProcessRecorder.SketchSlot), ref settingsGrace);
                foreach (var step in steps)
                {
                    switch (step)
                    {
                        case ShotStep.CommitSketch:
                            await recorder.CommitHeldAsync(ProcessRecorder.SketchSlot, "sketch");
                            break;
                        case ShotStep.CaptureSketch:
                            await recorder.CaptureAsync(swFrame, now, "sketch", names, sw.SaveViewImageAsync);
                            break;
                        case ShotStep.CommitSettings:
                            await recorder.CommitHeldAsync(ProcessRecorder.SettingsSlot, "settings", names + " (settings)");
                            break;
                        case ShotStep.CaptureFeature:
                            await recorder.CaptureAsync(swFrame, now, "feature", names, sw.SaveViewImageAsync);
                            break;
                        case ShotStep.HoldSketch:
                            await recorder.HoldAsync(swFrame, now, ProcessRecorder.SketchSlot, change.OpenSketch!);
                            break;
                        case ShotStep.HoldSettings:
                            await recorder.HoldAsync(swFrame, now, ProcessRecorder.SettingsSlot, change.CommandTitle!);
                            break;
                        case ShotStep.DropSettings:
                            recorder.DropHeld(ProcessRecorder.SettingsSlot);
                            break;
                    }
                }
                fastPoll = change.OpenSketch != null || change.CommandTitle != null;
            }
            catch (Exception ex)
            {
                Log.Warn("Process shot: " + ex.Message);
            }
            finally
            {
                pollingModel = false;
            }
        }

        private async Task OnSubmitClickedAsync()
        {
            if (submitting) return;
            var title = StageTitle(stageIndex);
            var ok = await window.ConfirmAsync("Submit " + title + "?",
                "You get one submit. Your model is saved and checked now, and you can't change it afterwards.",
                "Yes, submit", "Keep modeling");
            if (ok && !submitting) await SubmitAsync(auto: false);
        }

        private async Task SubmitAsync(bool auto)
        {
            if (submitting || attempt == null) return;
            submitting = true;
            modeling?.SetSubmitEnabled(false);
            var stageMs = (long)(clock.Pause() - stageStart).TotalMilliseconds;
            tick.Stop();
            var a = attempt;
            var title = StageTitle(stageIndex);
            Log.Info(string.Format("Stage {0} {1} at {2} ms", stageIndex + 1, auto ? "auto-submitted" : "submitted", stageMs));

            // The model as submitted, while SolidWorks is still on screen (the clock is already stopped).
            if (recorder != null)
            {
                await recorder.IdleAsync();
                await recorder.CommitHeldAsync(ProcessRecorder.SketchSlot, "sketch"); // still open: Submit closes it
                recorder.DropHeld(ProcessRecorder.SettingsSlot);
                await recorder.CaptureAsync(swFrame, (long)clock.Elapsed.TotalMilliseconds, "submit", auto ? "Time's up" : "Submitted", sw.SaveViewImageAsync);
            }

            WindowDocking.FillScreen(window);
            window.Show(Screens.Message(auto ? "Time's up" : "Checking your model",
                "Saving " + title + " and comparing it with the answer. This takes a few seconds."));

            var folder = Store.FolderFor(a.AttemptId);
            var n = stageIndex + 1;
            var options = new GradeOptions
            {
                Thresholds = Event.Tiers,
                ForbiddenFeatureTypes = Event.Integrity.ForbiddenFeatureTypes,
                OverlayPartPath = Path.Combine(folder, "stage" + n + "_overlay.SLDPRT"),
                OverlayImagePath = Path.Combine(folder, "stage" + n + "_overlay.png"),
            };

            StageRecord record;
            try
            {
                var sub = await sw.SubmitStageAsync(stageIndex, Path.Combine(folder, "stage" + n + ".SLDPRT"), options);
                record = ToRecord(sub, title, stageMs, auto);
            }
            catch (Exception ex)
            {
                Log.Error("Grading failed", ex);
                record = new StageRecord
                {
                    Index = n,
                    Title = title,
                    ElapsedMs = stageMs,
                    AutoSubmitted = auto,
                    BrainstormMs = brainstormMs,
                    BrainstormEndedBy = brainstormEndedBy,
                    SubmittedUtc = DateTime.UtcNow,
                    Tier = 3,
                    Tier3Score = 100,
                    NeedsReview = true,
                    Reason = "grading failed: " + ex.Message,
                    Shots = recorder?.TakePart() ?? new List<ProcessShot>(),
                };
            }
            // Other documents opened in SolidWorks during this part (DESIGN.md 8): another
            // entrant's part, an overlay or a key is hard; anything else is for staff to judge.
            var (openedHard, openedSoft) = IntegrityChecks.OpenedDocuments(openedDocuments, AppFolder);
            record.IntegrityHard.AddRange(openedHard);
            record.IntegritySoft.AddRange(openedSoft);
            openedDocuments.Clear();
            a.Stages.Add(record);
            Store.Save(a);
            // This part's copy and overlay can't be opened during the next part (DESIGN.md 8).
            var sealing = package!;
            try { await Task.Run(() => AtRest.SealFolder(sealing, folder, a.AttemptId, partsOnly: true)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Sealing the finished part: " + ex.Message); }

            var timeLeft = clock.Remaining(Event.TimeLimitSec);
            if (AttemptScoring.ShouldContinue(a.Stages, a.StageCount) && !record.NeedsReview && (timeLeft == null || timeLeft > TimeSpan.Zero))
            {
                stageIndex++;
                submitting = false;
                var next = StageTitle(stageIndex);
                var nextBrainstorm = Event.BrainstormFor(stageIndex);
                window.Show(Screens.Message(title + " accepted: " + Ui.TierName(record.Tier),
                    next + " is next. Keep working in the same part; " + (nextBrainstorm > 0
                        ? "you get " + Countdown(nextBrainstorm) + " to study the new drawing first, and the clock resumes when that ends or when you use SolidWorks."
                        : "the clock resumes when the new drawing appears."),
                    ("Show " + next, () => _ = BeginStageAsync(), true)));
                return;
            }

            await FinishAttemptAsync();
            submitting = false;
        }

        private StageRecord ToRecord(StageSubmission sub, string title, long stageMs, bool auto)
        {
            var r = sub.Report;
            var record = new StageRecord
            {
                Index = stageIndex + 1,
                Title = title,
                ElapsedMs = stageMs,
                AutoSubmitted = auto,
                BrainstormMs = brainstormMs,
                BrainstormEndedBy = brainstormEndedBy,
                SubmittedUtc = DateTime.UtcNow,
                MassG = r.Part.MassG,
                VolumeMm3 = r.Part.VolumeMm3,
                Material = r.Part.Material,
                MassDevPct = r.MassDevPct,
                VolumeDevPct = r.VolumeDevPct,
                ErrorPct = r.Verdict.ErrorPct,
                OverlapPct = r.Overlay?.OverlapPct,
                MissingMm3 = r.Overlay?.MissingMm3 ?? 0,
                ExtraMm3 = r.Overlay?.ExtraMm3 ?? 0,
                Alignment = r.Overlay?.Alignment ?? "",
                Tier = r.Verdict.Tier,
                Tier3Score = r.Verdict.Tier3Score,
                Reason = r.Verdict.Reason,
                NeedsReview = r.Verdict.NeedsReview,
                Notes = r.Notes.ToList(),
                Features = r.Features.Features.Select(f => new FeatureEntry
                {
                    Name = f.Name,
                    Type = f.Type,
                    Created = f.Created,
                    Template = sub.TemplateFeatures.Contains(f.Name) || SwSession.IsTreeItem(f.Type),
                }).ToList(),
                Shots = recorder?.TakePart() ?? new List<ProcessShot>(),
                PartFile = r.PartFile,
                OverlayImage = r.OverlayImage ?? "",
                OverlayPart = r.OverlayPart ?? "",
                Grader = AppInfo.Version,
                SolidWorks = "",
            };
            // Hard integrity failures hide the attempt until staff review it (Q2).
            record.IntegrityHard.AddRange(r.Features.Forbidden.Select(f => "forbidden feature " + f));
            record.IntegrityHard.AddRange(r.Features.ExternalReferences.Select(x => "external reference " + x));
            if (!sub.AttemptIdMatches) record.IntegrityHard.Add("not the part the contest app created");

            // Soft: features SolidWorks dates before the attempt started (DESIGN.md 8), e.g. a
            // part built beforehand and given this attempt's ID.
            record.IntegritySoft.AddRange(IntegrityChecks.CreatedBeforeStart(record.Features, attempt!.StartedUtc.ToLocalTime(), CultureInfo.CurrentCulture, out var unreadable));
            if (unreadable > 0)
                Log.Warn(unreadable + " feature date(s) couldn't be read, e.g. '" + record.Features.First(f => !f.Template && f.Created.Length > 0 && !IntegrityChecks.TryParseCreated(f.Created, CultureInfo.CurrentCulture, out _)).Created + "'");
            return record;
        }

        private async Task FinishAttemptAsync()
        {
            var a = attempt!;
            a.Final = AttemptScoring.Finalize(a.Stages, a.StageCount);
            a.FinishedUtc = DateTime.UtcNow;
            var totalSec = a.Final.TotalMs / 1000.0;
            if (totalSec < Event.Integrity.MinPlausibleSeconds)
                a.Stages[a.Stages.Count - 1].IntegritySoft.Add(string.Format(CultureInfo.InvariantCulture,
                    "built in {0:0} s, under the {1} s plausibility limit", totalSec, Event.Integrity.MinPlausibleSeconds));

            a.Status = a.Stages.Any(s => s.IntegrityHard.Count > 0) ? AttemptStatus.DQIntegrity
                : a.Stages.Any(s => s.NeedsReview) ? AttemptStatus.NeedsReview
                : AttemptStatus.Graded;

            // Every stage's part goes to submissions under the person's name: Part 1 as it was
            // submitted, then Part 2 (same document, continued). A sealed event has no plain copies
            // during the event: staff export them afterwards (DESIGN.md 8, 13).
            if (!package!.IsSealed)
            {
                foreach (var stage in a.Stages)
                {
                    if (!File.Exists(stage.PartFile)) continue;
                    try { File.Copy(stage.PartFile, Store.SubmissionPath(a.Entrant.Name, Event.Name, stage.Title)); }
                    catch (Exception ex) { Log.Warn("Copying " + stage.Title + " to submissions: " + ex.Message); }
                }
            }
            var live = a.LivePath;
            a.LivePath = "";
            a.Clock = null;
            Store.Save(a);
            Log.Info(string.Format("Attempt {0} finished: {1}, tier {2}, {3} ms", a.AttemptId, a.Status, a.Final.Tier, a.Final.TotalMs));
            try { await sw.FinishAttemptAsync(); } catch (Exception ex) { Log.Warn("Closing the part: " + ex.Message); }
            LivePart.Delete(live);
            StopWatchingSolidWorks();
            modeling = null;
            var recorded = recorder != null;
            recorder = null;
            ShowResult(a);
            videoTask = DeliverWhenReadyAsync(a, recorded ? MakeVideoAsync(a) : Task.CompletedTask);
        }

        // The process video (DESIGN.md 5.4), made in the background after the result is shown.
        // Kept in the attempt folder and copied to submissions beside the parts.
        private async Task MakeVideoAsync(Attempt a)
        {
            if (a.Stages.All(s => s.Shots.Count == 0)) return;
            var path = Path.Combine(Store.FolderFor(a.AttemptId), Video.ProcessVideo.FileName);
            var eventName = Event.Name;
            try
            {
                await Video.ProcessVideo.MakeAsync(Video.ProcessVideo.Describe(a, Event, package!.ReadDrawing), Store.FolderFor(a.AttemptId), path).ConfigureAwait(false);
                a.ProcessVideo = path;
                Store.Save(a);
                if (!package!.IsSealed) File.Copy(path, Store.SubmissionPath(a.Entrant.Name, eventName, "process video", ".mp4"));
            }
            catch (Exception ex)
            {
                Log.Warn("Process video for attempt " + a.AttemptId + " not made: " + ex.Message);
            }
        }

        private void ShowResult(Attempt a)
        {
            var rows = Rank();
            var row = rows.FirstOrDefault(r => r.AttemptId == a.AttemptId);
            var last = a.Stages[a.Stages.Count - 1];
            var m = new ResultModel { Entrant = a.Entrant.Name };
            m.Headline = Ui.Headline(a, StageTitle);
            if (a.Status == AttemptStatus.DQIntegrity || a.Status == AttemptStatus.NeedsReview)
            {
                m.Facts.Add(("Your time", ContestClock.Format(a.Final!.TotalMs)));
                m.Notes.Add("A staff member will check your result and add it to the leaderboard.");
            }
            else
            {
                var f = a.Final!;
                m.Tier = f.Tier;
                m.Facts.Add(("Your time", ContestClock.Format(f.TotalMs)));
                if (row != null && !IsFrozen())
                    m.Facts.Add(("Rank", "#" + row.Rank + " of " + rows.Count + "   (#" + row.TierRank + " in Tier " + row.Tier + ")"));
                m.Facts.Add(("Mass / volume error", last.ErrorPct.ToString("0.####", CultureInfo.InvariantCulture) + " %"));
                if (last.OverlapPct.HasValue)
                    m.Facts.Add(("Shape match", last.OverlapPct.Value.ToString("0.##", CultureInfo.InvariantCulture) + " %"));
                if (a.StageCount > 1) m.Facts.Add(("Parts passed", f.StagesPassed + " of " + a.StageCount));
                if (Event.RevealMassOnResult) m.Facts.Add(("Your mass", last.MassG.ToString("0.00", CultureInfo.InvariantCulture) + " g"));
                if (last.AutoSubmitted) m.Notes.Add("Time ran out, so your model was submitted as it was.");
                // Participant-safe notes only: no integrity or diagnostic detail.
                foreach (var note in last.Notes.Where(x => !x.StartsWith("INTEGRITY", StringComparison.Ordinal) && !x.StartsWith("overlay", StringComparison.Ordinal)
                                                         && x.IndexOf("boolean", StringComparison.OrdinalIgnoreCase) < 0 && !x.StartsWith("the part had been closed", StringComparison.Ordinal)))
                    m.Notes.Add(Capitalize(note.Replace("the key", "the answer").Replace("key: ", "answer: ")));
                m.OverlayImage = last.OverlayImage;
            }
            window.Show(ResultScreens.Result(m, () => ShowLeaderboard(a.AttemptId)));
            attempt = null;
        }

        private void ShowLeaderboard(string? highlight)
        {
            ShowBoardScreen(ResultScreens.Leaderboard(Event.Name, Rank(), highlight, Event.Stages.Count, ShowIdle, IsFrozen()));
            idleReturn.Stop();
            idleReturn.Start();
        }

        private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        // ---------------------------------------------------------------- staff keys and shutdown

        // On a sealed event, staff actions need the event password (DESIGN.md 13): a participant
        // mustn't be able to quit to the desktop, open diagnostics or abort.
        private Task<bool> StaffAsync(string title, string okText)
        {
            var p = package;
            if (p == null || !p.IsSealed || !p.IsUnlocked) return Task.FromResult(true);
            return window.AskPasswordAsync(title, "Staff only: enter the event password.", okText, typed => Task.Run(() => p.CheckPassword(typed)));
        }

        // Shared by Ctrl+Shift+X and the Recovery screen: the attempt is already marked for staff.
        private async Task EndAbortedAsync()
        {
            var a = attempt!;
            var live = a.LivePath;
            a.Status = AttemptStatus.Aborted;
            a.FinishedUtc = DateTime.UtcNow;
            a.LivePath = "";
            a.Clock = null;
            Store.Save(a);
            videoTask = DeliverWhenReadyAsync(a, Task.CompletedTask); // the host learns the contact was used (DESIGN.md 10)
            attempt = null;
            modeling = null;
            recorder = null; // shots stay in the attempt folder; no video for an aborted attempt
            try { await sw.FinishAttemptAsync(); } catch (Exception ex) { Log.Warn("Closing the part: " + ex.Message); }
            await sw.CloseLivePartAsync(live); // after an app crash this session never held the part
            LivePart.Delete(live);
            StopWatchingSolidWorks();
            if (keysLost)
            {
                // SolidWorks crashed: the next attempt needs the keys back in a new SolidWorks.
                window.Show(Screens.Message("Getting SolidWorks ready", "Starting SolidWorks for the next attempt. This can take a minute."));
                try
                {
                    await LoadKeysCoreAsync(selfTest: false);
                    keysLost = false;
                }
                catch (Exception ex)
                {
                    Log.Error("Reloading the keys after a SolidWorks crash", ex);
                    window.Show(Screens.Message("The station isn't ready", ex.Message,
                        ("Try again", () => _ = StartAsync(), true), ("Quit", () => window.Close(), false)));
                    return;
                }
            }
            ShowIdle();
        }

        private async void OnStaffKey(Key key)
        {
            if (window.IsAskingPassword) return;
            switch (key)
            {
                case Key.Q:
                    window.Close(); // CanClose asks for the password
                    break;
                case Key.D:
                    if (await StaffAsync("Open diagnostics", "Open diagnostics")) new MainWindow().Show();
                    break;
                case Key.A:
                    if (attempt != null || submitting)
                    {
                        window.ShowToast("The admin panel opens between attempts. To stop this one: Ctrl+Shift+X.");
                        return;
                    }
                    if (restoringSettings)
                    {
                        window.ShowToast("The admin panel opens once the station is ready.");
                        return;
                    }
                    if (await StaffAsync("Open the admin panel", "Open") && attempt == null && !restoringSettings) OpenAdmin();
                    break;
                case Key.U:
                    if (attempt != null || submitting)
                    {
                        window.ShowToast("Sync with the USB stick between attempts.");
                        return;
                    }
                    if (restoringSettings)
                    {
                        window.ShowToast("Sync with the USB stick once the station is ready.");
                        return;
                    }
                    if (await StaffAsync("Sync results with a USB stick", "Sync") && attempt == null && !restoringSettings) await SyncUsbAsync();
                    break;
                case Key.X:
                    if (attempt == null || submitting) return;
                    if (!await window.ConfirmAsync("Abort this attempt?", "Staff only. The attempt is recorded as aborted and the part is closed without grading.", "Abort attempt", "Keep going")) return;
                    if (!await StaffAsync("Abort this attempt", "Abort attempt") || attempt == null || submitting) return;
                    clock.Pause();
                    tick.Stop();
                    inBrainstorm = false;
                    attempt.Status = AttemptStatus.Aborted;
                    attempt.FinishedUtc = DateTime.UtcNow;
                    attempt.AdminNotes.Add("Aborted by staff at " + DateTime.Now.ToString("g", CultureInfo.CurrentCulture));
                    await EndAbortedAsync();
                    break;
            }
        }

        private bool CanClose()
        {
            if (shuttingDown) return true;
            if (attempt != null)
            {
                window.ShowToast("An attempt is in progress. Abort it first (Ctrl+Shift+X).");
                return false;
            }
            if (package != null && package.IsSealed && package.IsUnlocked)
            {
                if (!window.IsAskingPassword) _ = QuitWithPasswordAsync();
                return false;
            }
            shuttingDown = true;
            return true;
        }

        private async Task QuitWithPasswordAsync()
        {
            if (!await StaffAsync("Quit the station", "Quit") || attempt != null) return;
            shuttingDown = true;
            window.Close();
        }

        private void Shutdown()
        {
            tick.Stop();
            idleReturn.Stop();
            // A process video still being made: let it finish (it doesn't need this thread).
            if (!videoTask.IsCompleted && !videoTask.Wait(TimeSpan.FromSeconds(60))) Log.Warn("Closed before the process video was finished");
            hostSearch.Stop();
            TearDownDelivery(); // undelivered results stay in the outbox for the next start
            try { sw.ExitIfLaunchedAsync().Wait(TimeSpan.FromSeconds(70)); } catch (Exception ex) { Log.Warn("Closing SolidWorks: " + ex.Message); }
            RestoreSolidWorksSettingsAtShutdown();
            sw.Dispose();
            Log.Info("Station closed");
        }
    }
}
