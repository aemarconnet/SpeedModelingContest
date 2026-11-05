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
    }

    /// <summary>What the participant just finished in SolidWorks (DESIGN.md 5.4).</summary>
    public sealed class ModelChange
    {
        public ModelChange(string kind, IEnumerable<string> names)
        {
            Kind = kind;
            Names = names.ToList();
        }

        /// <summary>"sketch" (a sketch was closed) or "feature" (new features).</summary>
        public string Kind { get; }

        public IReadOnlyList<string> Names { get; }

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
        private int pollWarnings;

        /// <summary>
        /// Connects (starting SolidWorks if needed), loads every stage's key into
        /// memory and, if asked, grades each key against itself: it must come out
        /// Tier 1 with full overlap (DESIGN.md 6.4).
        /// </summary>
        public Task<SwConnectionInfo> PrepareEventAsync(IList<string> keyPaths, bool selfTest, IList<string> forbiddenTypes) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var ops = new BodyOps(c.App);
            keys.Clear();
            for (var i = 0; i < keyPaths.Count; i++)
            {
                var key = GradingKey.Load(c.App, keyPaths[i], ops);
                keys[i] = key;
                Log.Info(string.Format("Key {0} loaded: {1:F3} g, {2:F3} mm3, {3}", i + 1, key.Measure.MassG, key.Measure.VolumeMm3, key.Measure.Material));
                if (!selfTest) continue;
                var r = Grader.GradeFile(c.App, key, keyPaths[i], new GradeOptions { ForbiddenFeatureTypes = forbiddenTypes }, ops);
                if (r.Verdict.Tier != 1 || (r.Overlay?.OverlapPct ?? 0) < 99.99)
                    throw new GradingException("Self-test failed for stage " + (i + 1) + ": the key graded against itself gave Tier " + r.Verdict.Tier + " (" + r.Verdict.Reason + ").");
                if (r.Features.Forbidden.Count > 0 || r.Features.ExternalReferences.Count > 0)
                    Log.Warn("Key " + (i + 1) + " itself has integrity flags: " + string.Join("; ", r.Notes));
            }
            return Info(c);
        });

        /// <summary>
        /// Start: a new part from the template, stamped with the attempt ID and saved
        /// straight away so it has a real path and SolidWorks auto-recover covers it.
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
            var template = templatePath ?? app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            var doc = app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new GradingException("SolidWorks couldn't create a new part from " + template + ".");

            doc.Extension.CustomPropertyManager[""].Add3(AttemptIdProperty, (int)swCustomInfoType_e.swCustomInfoText, newAttemptId,
                (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
            Directory.CreateDirectory(Path.GetDirectoryName(workPath)!);
            int e = 0, w = 0;
            doc.Extension.SaveAs(workPath, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref e, ref w);
            if (!File.Exists(workPath)) throw new GradingException("Couldn't save the new part (error " + e + ").");

            attemptDoc = doc;
            attemptWorkPath = workPath;
            attemptId = newAttemptId;
            Log.Info("Attempt " + newAttemptId + " part created: " + workPath);
            return doc.GetTitle();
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
            WatchFeatures(doc);
        });

        /// <summary>
        /// While modeling: what has the participant finished since the last call? A sketch they
        /// closed, or new features (the sketches inside them included); null if nothing. When
        /// nothing changed it costs a handful of quick calls into SolidWorks (DESIGN.md 5.4).
        /// </summary>
        public Task<ModelChange?> PollModelChangeAsync() => worker.Run<ModelChange?>(() =>
        {
            var c = connection;
            if (c == null || attemptWorkPath == null) return null;
            try
            {
                // By path, not attemptDoc: the participant may have closed the part and reopened it.
                if (!(c.App.GetOpenDocumentByName(attemptWorkPath) is ModelDoc2 doc)) return null;
                var sketch = SketchName(doc.GetActiveSketch2());
                ModelChange? change = null;
                var total = doc.FeatureManager.GetFeatureCount(false);
                if (total != knownFeatureTotal) change = NewFeatures(doc, total, sketch);
                if (change == null && openSketch != null && sketch != openSketch)
                    change = new ModelChange("sketch", new[] { openSketch });
                openSketch = sketch;
                return change;
            }
            catch (Exception ex)
            {
                if (pollWarnings++ < 3) Log.Warn("Watching the model: " + ex.Message);
                return null;
            }
        });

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

        private void WatchFeatures(ModelDoc2 doc)
        {
            knownFeatures.Clear();
            foreach (var f in AllFeatures(doc)) knownFeatures.Add(f.GetID());
            knownFeatureTotal = doc.FeatureManager.GetFeatureCount(false);
            openSketch = SketchName(doc.GetActiveSketch2());
            pollWarnings = 0;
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

        private static bool IsTreeItem(string type) =>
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
            var ops = new BodyOps(app);
            result.Report = Grader.GradeOpenDocument(app, key, doc, copyPath, options, ops);
            if (!result.AttemptIdMatches)
                result.Report.Notes.Add("INTEGRITY: this is not the part the contest app created (attempt ID missing or different)");
            if (reopened)
                result.Report.Notes.Add("the part had been closed and was reopened from its last save");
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
        public Task<string> RobotModelAsync(string variant, string docPath) => worker.Run(() =>
        {
            var c = Connect(allowLaunch: false);
            var doc = c.App.GetOpenDocumentByName(docPath) as ModelDoc2
                ?? throw new GradingException("That part isn't open in SolidWorks: " + docPath);
            switch (variant)
            {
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
                    throw new ArgumentException("Unknown robot variant '" + variant + "' (part1, part2, wrong, close).");
            }
            int e = 0, w = 0;
            doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
            return doc.GetTitle();
        });

        private ModelDoc2 EnsureAttemptDocument(ISldWorks app, out bool reopened)
        {
            reopened = false;
            if (attemptWorkPath == null) throw new GradingException("No attempt in progress.");
            if (attemptDoc != null && app.GetOpenDocumentByName(attemptWorkPath) != null) return attemptDoc;

            // The participant closed the part: reopen the last save (DESIGN.md 15).
            int e = 0, w = 0;
            var doc = app.OpenDoc6(attemptWorkPath, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref e, ref w)
                ?? throw new GradingException("The participant's part was closed and couldn't be reopened (error " + e + ").");
            Log.Warn("Attempt part was closed; reopened " + attemptWorkPath);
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
