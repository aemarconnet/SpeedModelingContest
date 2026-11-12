using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.Core;
using Smc.SolidWorks.Fixtures;
using Smc.SolidWorks.Grading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks
{
    /// <summary>The result of submitting one stage (DESIGN.md 5.3).</summary>
    public sealed class StageSubmission
    {
        public GradeReport Report { get; set; } = new GradeReport();
        public bool AttemptIdMatches { get; set; }
        public bool Reopened { get; set; }

        /// <summary>Features that came with the part template (their dates say nothing about the attempt).</summary>
        public HashSet<string> TemplateFeatures { get; set; } = new HashSet<string>();
    }

    /// <summary>The keys as loaded for the station (DESIGN.md 6.4).</summary>
    public sealed class EventKeys
    {
        public SwConnectionInfo Connection { get; set; } = new SwConnectionInfo();
        public List<PartMeasure> Keys { get; } = new List<PartMeasure>();

        /// <summary>Integrity flags on the keys themselves (e.g. an imported body): worth a look, not fatal.</summary>
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>What the participant just finished in SolidWorks, and what is open now (DESIGN.md 5.4).</summary>
    public sealed class ModelChange
    {
        public ModelChange(string kind, IEnumerable<string> names)
        {
            Kind = kind;
            Names = names.ToList();
        }

        /// <summary>"sketch" (a sketch was closed), "feature" (new features) or "" (nothing new).</summary>
        public string Kind { get; }

        public IReadOnlyList<string> Names { get; }

        /// <summary>Documents opened in SolidWorks since the part started (full paths), other than the attempt's own.</summary>
        public List<string> OpenedDocuments { get; } = new List<string>();

        /// <summary>The sketch being edited now, or null.</summary>
        public string? OpenSketch { get; set; }

        /// <summary>The title of the PropertyManager open now (a feature's settings, "Boss-Extrude"), or null.</summary>
        public string? CommandTitle { get; set; }

        public bool IsModeling => Kind.Length > 0;

        public override string ToString() => Kind + " " + string.Join(", ", Names);
    }

    /// <summary>Station operations: the participant's live part (DESIGN.md 6.3).</summary>
    public sealed partial class SwSession
    {
        private const int CommandPmCancel = -1;        // swCommands_e.swCommands_PmCancel
        private const string AttemptIdProperty = "SMC_AttemptId";

        private readonly Dictionary<int, GradingKey> keys = new Dictionary<int, GradingKey>(); // worker thread only
        private ModelDoc2? attemptDoc;
        private string? attemptWorkPath;
        private string? attemptId;
        private int watchFeatureCount;   // baseline for DetectSolidWorksUseAsync
        private bool watchDirty;
        private readonly HashSet<int> knownFeatures = new HashSet<int>(); // for PollModelChangeAsync: feature IDs seen
        private int knownFeatureTotal = -1;
        private string? openSketch;      // the sketch being edited at the last poll
        private string? lastCommandTitle; // the PropertyManager open at the last poll (for the log)
        private int pollWarnings;
        private readonly HashSet<string> templateFeatures = new HashSet<string>();
        private readonly HashSet<string> knownDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // open at the part's start

        /// <summary>
        /// Connects (starting SolidWorks if needed), loads every stage's key into
        /// memory and, if asked, grades each key against itself: it must come out
        /// Tier 1 with full overlap (DESIGN.md 6.4). Once this returns, the key files
        /// are no longer needed (a sealed event's decrypted copies can be deleted).
        /// </summary>
        public Task<EventKeys> PrepareEventAsync(IList<string> keyPaths, bool selfTest, IList<string> forbiddenTypes) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var ops = new BodyOps(c.App);
            var result = new EventKeys { Connection = Info(c) };
            keys.Clear();
            try
            {
                LoadKeys(c, keyPaths, selfTest, forbiddenTypes, ops, result);
            }
            finally
            {
                RestoreWorkingDirectory(c.App); // else the key folder stays SolidWorks' current folder, and locked
            }
            return result;
        });

        private void LoadKeys(SwConnection c, IList<string> keyPaths, bool selfTest, IList<string> forbiddenTypes, BodyOps ops, EventKeys result)
        {
            for (var i = 0; i < keyPaths.Count; i++)
            {
                var key = GradingKey.Load(c.App, keyPaths[i], ops);
                keys[i] = key;
                result.Keys.Add(key.Measure);
                Log.Info(string.Format("Key {0} loaded: {1:F3} g, {2:F3} mm3, {3}", i + 1, key.Measure.MassG, key.Measure.VolumeMm3, key.Measure.Material));
                if (!selfTest) continue;
                var r = Grader.GradeFile(c.App, key, keyPaths[i], new GradeOptions { ForbiddenFeatureTypes = forbiddenTypes, RunOverlay = true }, ops);
                if (r.Verdict.Tier != 1 || (r.Overlay?.OverlapPct ?? 0) < 99.99)
                    throw new GradingException("Self-test failed for part " + (i + 1) + ": the key graded against itself gave Tier " + r.Verdict.Tier + " (" + r.Verdict.Reason + ").");
                if (r.Features.Forbidden.Count > 0 || r.Features.ExternalReferences.Count > 0)
                {
                    var warning = "Key " + (i + 1) + " itself has integrity flags: " + string.Join("; ", r.Notes.Where(n => n.StartsWith("INTEGRITY", StringComparison.Ordinal)));
                    result.Warnings.Add(warning);
                    Log.Warn(warning);
                }
                if (key.Measure.Material.Length == 0)
                {
                    result.Warnings.Add("Key " + (i + 1) + " has no material, so mass can't be graded fairly.");
                    Log.Warn(result.Warnings[result.Warnings.Count - 1]);
                }
            }
        }

        /// <summary>
        /// Start: a new part from the template, stamped with the attempt ID and saved
        /// straight away so it has a real path and SolidWorks auto-recover covers it.
        /// It is saved as a copy and reopened, which keeps it off SolidWorks' Recent
        /// Documents list, where the next participant could find it (DESIGN.md 8).
        /// </summary>
        public Task<string> StartPartAsync(string? templatePath, string newAttemptId, string workPath) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var app = c.App;
            // Close only the previous attempt's part, never other documents: discarding
            // someone's unsaved work is not acceptable even on a contest PC.
            if (attemptDoc != null)
            {
                try { app.CloseDoc(attemptDoc.GetTitle()); } catch (Exception) { }
                attemptDoc = null;
            }
            // The event's own template if it names one; else SolidWorks' default, or its template folder.
            var template = !string.IsNullOrWhiteSpace(templatePath) ? templatePath! : PartTemplates.Require(app);
            if (templatePath == null && !PartTemplates.IsDefault(app, template))
                Log.Warn("SolidWorks' Default Part template is blank or missing; using " + template);
            var blank = app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new GradingException("SolidWorks couldn't create a new part from " + template + ".");
            try
            {
                // A template that already holds geometry would be a head start.
                if (blank is PartDoc p && p.GetBodies2((int)swBodyType_e.swAllBodies, false) is object[] bodies && bodies.Length > 0)
                    throw new GradingException("The part template " + Path.GetFileName(template) + " already contains " + bodies.Length + " bod" + (bodies.Length == 1 ? "y" : "ies") + "; contest parts must start empty.");
                blank.Extension.CustomPropertyManager[""].Add3(AttemptIdProperty, (int)swCustomInfoType_e.swCustomInfoText, newAttemptId,
                    (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
                Directory.CreateDirectory(Path.GetDirectoryName(workPath)!);
                int e = 0, w = 0;
                blank.Extension.SaveAs(workPath, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref e, ref w);
                if (!File.Exists(workPath)) throw new GradingException("Couldn't save the new part (error " + e + ").");
            }
            finally
            {
                app.CloseDoc(blank.GetTitle()); // the untitled original
            }

            var doc = Documents.Open(app, workPath, readOnly: false);
            RestoreWorkingDirectory(app); // File > Open shouldn't start among the attempt folders
            templateFeatures.Clear();
            foreach (var f in FeatureLog.Read(doc, Array.Empty<string>()).Features) templateFeatures.Add(f.Name);
            attemptDoc = doc;
            attemptWorkPath = workPath;
            attemptId = newAttemptId;
            Log.Info("Attempt " + newAttemptId + " part created: " + workPath + " (" + templateFeatures.Count + " template features)");
            return doc.GetTitle();
        });

        /// <summary>SolidWorks' process ID, to notice a crash (DESIGN.md 15).</summary>
        public Task<int> GetProcessIdAsync() => worker.Run(() => Connect(allowLaunch: false).ProcessId);

        /// <summary>The features that came with the attempt's template, kept in the record for resuming.</summary>
        public Task<List<string>> GetTemplateFeaturesAsync() => worker.Run(() => templateFeatures.ToList());

        /// <summary>
        /// At start-up, before anyone registers: the part template each attempt will start from.
        /// Throws with what to fix if there is none, so staff see it instead of a participant.
        /// </summary>
        public Task<string> CheckPartTemplateAsync(string? templatePath) => worker.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(templatePath))
                return File.Exists(templatePath) ? templatePath! : throw new GradingException("The event's part template is missing on this PC: " + templatePath);
            var app = RequireSupported(Connect(allowLaunch: true)).App;
            // Logged on every PC, so a rehearsal shows what a clean image would fall back to.
            Log.Info("Part template SolidWorks installed on this PC: " + (PartTemplates.FindInstalled(app) ?? "none found"));
            var template = PartTemplates.Require(app);
            if (!PartTemplates.IsDefault(app, template)) Log.Info("SolidWorks' Default Part template is blank (usual on a clean image): attempts start from " + template);
            return template;
        });

        private ModelDoc2? scratchDoc;

        /// <summary>
        /// An empty part for a participant's hands-on settings time (DESIGN.md 5.5): SolidWorks'
        /// Customize dialog needs a document open. Never saved.
        /// </summary>
        public Task OpenScratchPartAsync() => worker.Run(() =>
        {
            var app = RequireSupported(Connect(allowLaunch: true)).App;
            CloseScratch(app);
            var template = PartTemplates.Require(app);
            scratchDoc = app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new GradingException("SolidWorks couldn't create a new part from " + template + ".");
        });

        /// <summary>Closes the settings-time part without saving. Fine if there is none.</summary>
        public Task CloseScratchPartAsync() => worker.Run(() =>
        {
            if (connection != null) CloseScratch(connection.App);
            scratchDoc = null;
        });

        private void CloseScratch(ISldWorks app)
        {
            if (scratchDoc == null) return;
            try { app.CloseDoc(scratchDoc.GetTitle()); } catch (Exception) { }
            scratchDoc = null;
        }

        /// <summary>SolidWorks is gone: forgets the dead connection, its documents and key bodies.</summary>
        public Task ForgetSolidWorksAsync() => worker.Run(() =>
        {
            attemptDoc = null;
            scratchDoc = null;
            keys.Clear();
            if (connection != null)
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(connection.App); }
                catch (Exception) { /* already dead */ }
                connection = null;
            }
        });

        /// <summary>
        /// Closes an abandoned attempt's live part, if SolidWorks has it open, so the next participant
        /// doesn't find it there. Only ever this one app-made part. Fine if SolidWorks isn't running.
        /// </summary>
        public Task CloseLivePartAsync(string workPath) => worker.Run(() =>
        {
            if (string.IsNullOrEmpty(workPath)) return;
            try
            {
                var c = Connect(allowLaunch: false);
                if (c.App.GetOpenDocumentByName(workPath) is ModelDoc2 doc)
                {
                    c.App.CloseDoc(doc.GetTitle());
                    RestoreWorkingDirectory(c.App);
                    Log.Info("Closed the abandoned part " + workPath);
                }
            }
            catch (Exception ex) when (ex is SwConnectException || ex is System.Runtime.InteropServices.COMException)
            {
                Log.Warn("Closing the abandoned part: " + ex.Message);
            }
        });

        /// <summary>
        /// Picks up an interrupted attempt (DESIGN.md 15): its part if SolidWorks still has it open,
        /// else its last save. <see cref="GradingException"/> if the part can't be opened.
        /// </summary>
        public Task ResumePartAsync(string newAttemptId, string workPath, IEnumerable<string> templateFeatureNames) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            attemptWorkPath = workPath;
            attemptId = newAttemptId;
            templateFeatures.Clear();
            templateFeatures.UnionWith(templateFeatureNames);
            attemptDoc = c.App.GetOpenDocumentByName(workPath) as ModelDoc2 ?? Documents.Open(c.App, workPath, readOnly: false);
            RestoreWorkingDirectory(c.App);
            Log.Info("Attempt " + newAttemptId + " resumed from " + workPath);
        });

        /// <summary>
        /// At the start of each part: makes the attempt's part the active document (grading
        /// may have left another one active) and notes its state, so
        /// <see cref="DetectSolidWorksUseAsync"/> can tell what the participant changes.
        /// </summary>
        public Task ActivateAttemptPartAsync() => worker.Run(() =>
        {
            var c = Connect(allowLaunch: false);
            var doc = EnsureAttemptDocument(c.App, out _);
            var error = 0;
            c.App.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
            watchFeatureCount = doc.GetFeatureCount();
            watchDirty = doc.GetSaveFlag();
            WatchFeatures(c.App, doc);
        });

        /// <summary>
        /// While modeling: what has the participant finished since the last call? A sketch they
        /// closed, or new features (the sketches inside them included), for the process shots
        /// (DESIGN.md 5.4); and any document they opened, for the integrity record (DESIGN.md 8).
        /// Also what is open now (a sketch, a feature's PropertyManager), so the station can keep a
        /// frame of it. Kind is "" if nothing was finished; null only if SolidWorks couldn't be asked.
        /// When nothing changed it costs a handful of quick calls into SolidWorks.
        /// </summary>
        public Task<ModelChange?> PollModelChangeAsync() => worker.Run<ModelChange?>(() =>
        {
            var c = connection;
            if (c == null || attemptWorkPath == null) return null;
            try
            {
                ModelChange? change = null;
                string? sketch = null;
                // By path, not attemptDoc: the participant may have closed the part and reopened it.
                if (c.App.GetOpenDocumentByName(attemptWorkPath) is ModelDoc2 doc)
                {
                    sketch = SketchName(doc.GetActiveSketch2());
                    var total = doc.FeatureManager.GetFeatureCount(false);
                    if (total != knownFeatureTotal) change = NewFeatures(doc, total, sketch);
                    if (change == null && openSketch != null && sketch != openSketch)
                        change = new ModelChange("sketch", new[] { openSketch });
                    openSketch = sketch;
                }
                change ??= new ModelChange("", Array.Empty<string>());
                change.OpenSketch = sketch;
                change.CommandTitle = sketch == null ? RunningCommandTitle(c.App) : null;
                var opened = NewlyOpenedDocuments(c.App);
                if (opened.Count > 0)
                {
                    change.OpenedDocuments.AddRange(opened);
                    foreach (var path in opened) Log.Warn("Attempt part: another document was opened: " + path);
                }
                return change;
            }
            catch (Exception ex)
            {
                if (pollWarnings++ < 3) Log.Warn("Watching the model: " + ex.Message);
                return null;
            }
        });

        // The PropertyManager open now (its title, e.g. "Boss-Extrude"), or null. Read-only: nothing
        // is sent to the dialog, so the participant can't tell.
        private string? RunningCommandTitle(ISldWorks app)
        {
            string? now = null;
            var id = 0;
            try
            {
                app.GetRunningCommandInfo(out id, out var title, out _);
                if (!string.IsNullOrWhiteSpace(title)) now = title.Trim();
            }
            catch (Exception)
            {
                // older or busy SolidWorks: no settings frames, the shots after the fact still come
            }
            if (now != lastCommandTitle)
                Log.Info(now != null ? "Attempt part: PropertyManager open: " + now + " (command " + id + ")" : "Attempt part: PropertyManager closed: " + lastCommandTitle);
            lastCommandTitle = now;
            return now;
        }

        // Saved documents open now that weren't at the part's start (each reported once).
        // New, unsaved documents have no path and aren't a concern.
        private List<string> NewlyOpenedDocuments(ISldWorks app)
        {
            var found = new List<string>();
            foreach (var path in OpenDocumentPaths(app))
            {
                if (string.Equals(path, attemptWorkPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (knownDocuments.Add(path)) found.Add(path);
            }
            return found;
        }

        private static IEnumerable<string> OpenDocumentPaths(ISldWorks app) =>
            app.GetDocuments() is object[] docs
                ? docs.OfType<ModelDoc2>().Select(d => d.GetPathName() ?? "").Where(p => p.Length > 0)
                : Enumerable.Empty<string>();

        /// <summary>
        /// The attempt part's graphics area as a BMP, rendered by SolidWorks: the fallback for a
        /// process shot when the screen can't be read (a locked PC). False if it didn't work.
        /// </summary>
        public Task<bool> SaveViewImageAsync(string bmpPath) => worker.Run(() =>
        {
            var c = connection;
            if (c == null || attemptWorkPath == null || !(c.App.GetOpenDocumentByName(attemptWorkPath) is ModelDoc2 doc)) return false;
            var (w, h) = OverlayPartWriter.ViewSize(doc); // the view's own size: nothing is re-framed
            doc.SaveBMP(bmpPath, w, h);
            return File.Exists(bmpPath);
        });

        private void WatchFeatures(ISldWorks app, ModelDoc2 doc)
        {
            knownFeatures.Clear();
            foreach (var f in AllFeatures(doc)) knownFeatures.Add(f.GetID());
            knownFeatureTotal = doc.FeatureManager.GetFeatureCount(false);
            openSketch = SketchName(doc.GetActiveSketch2());
            pollWarnings = 0;
            knownDocuments.Clear();
            try
            {
                // Documents already open aren't the participant's doing. The attempt part itself is
                // open, so a list without it is incomplete (a busy SolidWorks): look again, or a
                // document missed here would later count as opened during the attempt.
                for (var i = 0; ; i++)
                {
                    var open = OpenDocumentPaths(app).ToList();
                    knownDocuments.UnionWith(open);
                    var complete = attemptWorkPath == null || open.Contains(attemptWorkPath, StringComparer.OrdinalIgnoreCase);
                    if (complete || i == 4)
                    {
                        var others = open.Where(p => !string.Equals(p, attemptWorkPath, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (!complete) Log.Warn("SolidWorks' list of open documents doesn't include the attempt part; integrity flags for opened documents may be wrong");
                        if (others.Count > 0) Log.Info("Already open at the part's start (not flagged): " + string.Join("; ", others));
                        break;
                    }
                    System.Threading.Thread.Sleep(200);
                }
            }
            catch (Exception ex) { Log.Warn("Listing open documents: " + ex.Message); }
        }

        // A sketch counts once it is closed; tree folders, lights and the like aren't modeling.
        private ModelChange? NewFeatures(ModelDoc2 doc, int total, string? openNow)
        {
            var made = new List<string>();
            var sketches = new List<string>();
            var ids = new HashSet<int>();
            foreach (var f in AllFeatures(doc))
            {
                var id = f.GetID();
                if (!ids.Add(id) || knownFeatures.Contains(id)) continue;
                var type = f.GetTypeName2() ?? "";
                var name = f.Name ?? "";
                Log.Info("Attempt part: new " + type + " " + name);
                if (type == "ProfileFeature" || type == "3DProfileFeature")
                {
                    if (name != openNow) sketches.Add(name);
                }
                else if (!IsTreeItem(type))
                {
                    made.Add(name);
                }
            }
            knownFeatures.Clear();
            knownFeatures.UnionWith(ids);
            knownFeatureTotal = total;
            return made.Count > 0 ? new ModelChange("feature", made)
                : sketches.Count > 0 ? new ModelChange("sketch", sketches)
                : null;
        }

        /// <summary>Tree items that aren't modeling: folders (material, history...), lights, the origin and the like.</summary>
        public static bool IsTreeItem(string type) =>
            type.EndsWith("Folder", StringComparison.OrdinalIgnoreCase) || type.EndsWith("Light", StringComparison.OrdinalIgnoreCase)
            || type == "DetailCabinet" || type == "OriginProfileFeature" || type == "Attribute" || type == "CameraFeature";

        private static IEnumerable<Feature> AllFeatures(ModelDoc2 doc) =>
            doc.FeatureManager.GetFeatures(false) is object[] all ? all.OfType<Feature>() : Enumerable.Empty<Feature>();

        private static string? SketchName(object? sketch) => (sketch as Feature)?.Name;

        /// <summary>
        /// During a brainstorm: has the participant started using SolidWorks? Returns
        /// what they did (an open sketch, a change to the part, another document made
        /// active, the part closed), or null if SolidWorks is untouched (DESIGN.md 5.1).
        /// </summary>
        public Task<string?> DetectSolidWorksUseAsync() => worker.Run<string?>(() =>
        {
            var c = connection;
            if (c == null || attemptDoc == null || attemptWorkPath == null) return null;
            try
            {
                if (c.App.GetOpenDocumentByName(attemptWorkPath) == null) return "the part was closed";
                if (attemptDoc.GetActiveSketch2() != null) return "a sketch was started";
                if (attemptDoc.GetFeatureCount() != watchFeatureCount) return "a feature was added";
                if (attemptDoc.GetSaveFlag() && !watchDirty) return "the part was changed";
                var active = c.App.ActiveDoc as ModelDoc2;
                if (active != null && !string.Equals(active.GetPathName(), attemptWorkPath, StringComparison.OrdinalIgnoreCase))
                    return "another document was made active";
            }
            catch (Exception ex)
            {
                Log.Warn("Checking for SolidWorks use: " + ex.Message);
            }
            return null;
        });

        /// <summary>SolidWorks' main window handle, for docking it beside the app (DESIGN.md 5.2).</summary>
        public Task<long> GetFrameHandleAsync() => worker.Run(() =>
        {
            var c = Connect(allowLaunch: false);
            return c.App.Frame() is Frame frame ? frame.GetHWndx64() : 0L;
        });

        /// <summary>
        /// Submit: cancel an unfinished command, leave an open sketch (keeping it), rebuild,
        /// save, keep a copy, check the attempt ID, then grade the live document.
        /// </summary>
        public Task<StageSubmission> SubmitStageAsync(int stageIndex, string copyPath, GradeOptions options) => worker.Run(() =>
        {
            var c = Connect(allowLaunch: false);
            var app = c.App;
            if (!keys.TryGetValue(stageIndex, out var key)) throw new GradingException("No key loaded for stage " + (stageIndex + 1) + ".");
            var result = new StageSubmission();
            var doc = EnsureAttemptDocument(app, out var reopened);
            result.Reopened = reopened;

            try { app.RunCommand(CommandPmCancel, ""); } catch (Exception) { }
            try { if (doc.GetActiveSketch2() != null) doc.SketchManager.InsertSketch(true); } catch (Exception) { }
            doc.ForceRebuild3(false);
            int e = 0, w = 0;
            if (!doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w))
                Log.Warn("Save3 reported failure (error " + e + "); grading the document in memory.");
            File.Copy(attemptWorkPath!, copyPath, true);

            result.AttemptIdMatches = string.Equals(ReadAttemptId(doc), attemptId, StringComparison.Ordinal);
            result.TemplateFeatures = new HashSet<string>(templateFeatures);
            var ops = new BodyOps(app);
            result.Report = Grader.GradeOpenDocument(app, key, doc, copyPath, options, ops);
            if (!result.AttemptIdMatches)
                result.Report.Notes.Add("INTEGRITY: this is not the part the contest app created (attempt ID missing or different)");
            if (reopened)
                result.Report.Notes.Add("the part had been closed and was reopened from its last save");
            RestoreWorkingDirectory(app);
            return result;
        });

        /// <summary>Closes the participant's part without saving again.</summary>
        public Task FinishAttemptAsync() => worker.Run(() =>
        {
            var c = connection;
            if (c != null && attemptDoc != null)
            {
                try { c.App.CloseDoc(attemptDoc.GetTitle()); } catch (Exception ex) { Log.Warn("Closing the attempt part: " + ex.Message); }
            }
            attemptDoc = null;
            attemptWorkPath = null;
            attemptId = null;
            templateFeatures.Clear();
            knownDocuments.Clear();
            if (c != null) RestoreWorkingDirectory(c.App);
        });

        /// <summary>Builds the sample event's key parts (Part 1: 50 mm hole, Part 2: 30 mm hole).</summary>
        public Task BuildSampleKeysAsync(string folder) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var builder = new FixtureBuilder(c.App, folder);
            builder.Plate(Path.Combine(folder, "key1.SLDPRT"), plane: 0);
            builder.Plate(Path.Combine(folder, "key2.SLDPRT"), plane: 0, r: 0.015);
        });

        /// <summary>
        /// Test hook (the `robot` CLI verb): models into a part as a participant would.
        /// "part1" = the plate; "part2" = Part 2's change (hole 50 to 30); "wrong" = 42 mm thick.
        /// <paramref name="docPath"/> names the open part to use (the attempt's work.SLDPRT);
        /// it is required so the robot can never touch some other open document.
        /// </summary>
        public Task<string> RobotModelAsync(string variant, string docPath, string? openPath = null) => worker.Run(() =>
        {
            var c = Connect(allowLaunch: false);
            var doc = c.App.GetOpenDocumentByName(docPath) as ModelDoc2
                ?? throw new GradingException("That part isn't open in SolidWorks: " + docPath);
            switch (variant)
            {
                case "peek":
                    // A participant using File > Open on another file, e.g. someone else's submitted part.
                    if (openPath == null) throw new ArgumentException("peek needs --open <file>.");
                    int oe = 0, ow = 0;
                    var other = c.App.OpenDoc6(openPath, (int)swDocumentTypes_e.swDocPART,
                        (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "", ref oe, ref ow)
                        ?? throw new GradingException("Couldn't open " + openPath + " (error " + oe + ").");
                    var otherTitle = other.GetTitle();
                    System.Threading.Thread.Sleep(2500); // a look around
                    c.App.CloseDoc(otherTitle);
                    if (c.App.GetOpenDocumentByName(openPath) != null)
                        throw new GradingException("peek: " + otherTitle + " is still open after CloseDoc.");
                    return otherTitle;
                case "part1":
                case "wrong":
                    var depth = variant == "wrong" ? 0.042 : 0.040;
                    FixtureBuilder.ExtrudeSketch(doc, 0, sm =>
                    {
                        sm.CreateCornerRectangle(-0.1, -0.05, 0, 0.1, 0.05, 0);
                        sm.CreateCircleByRadius(0, 0, 0, 0.025);
                    }, depth, true, 0);
                    FixtureBuilder.SetMaterial(doc, FixtureSuite.Material);
                    break;
                case "part1-ui":
                    // Part 1 the way a participant builds it, for the before-exit and settings shots
                    // (DESIGN.md 5.4): the sketch stays open a moment, then Boss-Extrude runs through
                    // its PropertyManager.
                    UiSketchAndExtrude(c.App, doc);
                    FixtureBuilder.SetMaterial(doc, FixtureSuite.Material);
                    break;
                case "part2":
                    // Fill the 50 mm hole down to 30 mm with a ring.
                    FixtureBuilder.ExtrudeSketch(doc, 0, sm =>
                    {
                        sm.CreateCircleByRadius(0, 0, 0, 0.025);
                        sm.CreateCircleByRadius(0, 0, 0, 0.015);
                    }, 0.040, true, 0);
                    break;
                case "close":
                    // A participant closing their part: Submit must reopen the last save.
                    var title = doc.GetTitle();
                    c.App.CloseDoc(title);
                    return title;
                default:
                    throw new ArgumentException("Unknown robot variant '" + variant + "' (part1, part1-ui, part2, wrong, close, peek).");
            }
            int e = 0, w = 0;
            doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
            return doc.GetTitle();
        });

        private const int CommandExtrudedBossBase = 8; // swCommands_e.swCommands_ExtrudedBossBase
        private const int CommandPmOk = -2;            // swCommands_e.swCommands_PmOK

        // Robot: Part 1's plate on the Front plane, sketched and left open for a moment, then
        // extruded through the Boss-Extrude PropertyManager (opened, left a moment, OK'd), as a
        // participant would. Dimensions are added only if that doesn't pop up SolidWorks' Modify box
        // (Tools > Options > General > Input dimension value): the robot never changes options.
        private static void UiSketchAndExtrude(ISldWorks app, ModelDoc2 doc)
        {
            Feature? front = null;
            for (var f = doc.FirstFeature() as Feature; f != null && front == null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "RefPlane") front = f;
            doc.ClearSelection2(true);
            if (front == null || !front.Select2(false, 0)) throw new GradingException("Couldn't select the Front plane.");
            var sm = doc.SketchManager;
            sm.InsertSketch(true);
            object[]? rectangle;
            SketchSegment? circle;
            sm.AddToDB = true;
            try
            {
                rectangle = sm.CreateCornerRectangle(-0.1, -0.05, 0, 0.1, 0.05, 0) as object[];
                circle = sm.CreateCircleByRadius(0, 0, 0, 0.025);
            }
            finally
            {
                sm.AddToDB = false;
            }
            if (!app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate))
            {
                Dimension(doc, rectangle?.ElementAtOrDefault(0) as SketchSegment, 0, 0.075);
                Dimension(doc, rectangle?.ElementAtOrDefault(1) as SketchSegment, 0.13, 0);
                Dimension(doc, circle, 0.045, 0.045);
            }
            else
            {
                Log.Info("Robot: no dimensions (Input dimension value is on, so each would pop up the Modify box)");
            }
            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
            System.Threading.Thread.Sleep(1500); // the sketch stays open: the station keeps its newest frame
            sm.InsertSketch(true);
            System.Threading.Thread.Sleep(800);

            Feature? sketch = null;
            for (var f = doc.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "ProfileFeature") sketch = f;
            doc.ClearSelection2(true);
            if (sketch == null || !sketch.Select2(false, 0)) throw new GradingException("Couldn't select the new sketch.");
            if (!app.RunCommand(CommandExtrudedBossBase, "")) throw new GradingException("Boss-Extrude didn't start.");
            System.Threading.Thread.Sleep(1500); // its PropertyManager stays open, showing the settings and preview
            app.RunCommand(CommandPmOk, "");
            System.Threading.Thread.Sleep(500);

            // The dialog used its default depth: set the drawing's 40 mm (an edit, so no new shot).
            Feature? extrusion = null;
            for (var f = doc.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "Extrusion") extrusion = f;
            if (extrusion == null) throw new GradingException("Boss-Extrude made no feature.");
            if (extrusion.GetDefinition() is ExtrudeFeatureData2 data && data.AccessSelections(doc, null))
            {
                data.SetDepth(true, 0.040);
                if (!extrusion.ModifyDefinition(data, doc, null)) data.ReleaseSelectionAccess();
            }
        }

        private static void Dimension(ModelDoc2 doc, SketchSegment? segment, double x, double y)
        {
            if (segment == null) return;
            doc.ClearSelection2(true);
            if (segment.Select4(false, null)) doc.AddDimension2(x, y, 0);
            doc.ClearSelection2(true);
        }

        private ModelDoc2 EnsureAttemptDocument(ISldWorks app, out bool reopened)
        {
            reopened = false;
            if (attemptWorkPath == null) throw new GradingException("No attempt in progress.");
            if (attemptDoc != null && app.GetOpenDocumentByName(attemptWorkPath) != null) return attemptDoc;

            // The participant closed the part: reopen the last save (DESIGN.md 15), off the Recent list.
            ModelDoc2 doc;
            try { doc = Documents.Open(app, attemptWorkPath, readOnly: false); }
            catch (GradingException ex) { throw new GradingException("The participant's part was closed and couldn't be reopened: " + ex.Message); }
            Log.Warn("Attempt part was closed; reopened " + attemptWorkPath);
            RestoreWorkingDirectory(app);
            attemptDoc = doc;
            reopened = true;
            return doc;
        }

        private static string ReadAttemptId(ModelDoc2 doc)
        {
            try
            {
                doc.Extension.CustomPropertyManager[""].Get4(AttemptIdProperty, false, out var value, out var resolved);
                return string.IsNullOrEmpty(resolved) ? value ?? "" : resolved;
            }
            catch (Exception)
            {
                return "";
            }
        }
    }
}
