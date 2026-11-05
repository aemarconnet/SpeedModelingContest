using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Smc.SolidWorks.Grading;

namespace Smc.SolidWorks.Fixtures
{
    public sealed class FixtureResult
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public int ExpectedTier { get; set; }
        public int ActualTier { get; set; }
        public bool Passed { get; set; }
        public string Problem { get; set; } = "";
        public GradeReport? Report { get; set; }
    }

    public sealed class FixtureRunReport
    {
        public string SolidWorks { get; set; } = "";
        public string Folder { get; set; } = "";
        public double KeyMassG { get; set; }
        public double KeyVolumeMm3 { get; set; }
        public double ExpectedKeyVolumeMm3 { get; set; }
        public List<string> BuildNotes { get; } = new List<string>();
        public List<FixtureResult> Results { get; } = new List<FixtureResult>();
        public bool Passed => Results.Count > 0 && Results.All(r => r.Passed) && KeyVolumeOk;
        public bool KeyVolumeOk => Math.Abs(KeyVolumeMm3 - ExpectedKeyVolumeMm3) <= 1e-6 * ExpectedKeyVolumeMm3;
        public long TotalMs { get; set; }
    }

    /// <summary>
    /// M1 regression set (DESIGN.md 16.2). Parts are built through the API on
    /// the running SolidWorks, so they open on any supported version, then
    /// graded against the key with known, analytic expectations.
    /// The key matches samples/sample-drawing.pdf Part 1: a 200 x 100 x 40 mm
    /// 6061 plate with a 50 mm through hole.
    /// </summary>
    internal static class FixtureSuite
    {
        private const double W = 0.200, H = 0.100, T = 0.040, R = 0.025; // metres
        public const string Material = "6061 Alloy";

        private sealed class Spec
        {
            public Spec(string name, int tier, string description, Action<FixtureBuilder, string> build, Func<GradeReport, string?>? check = null)
            {
                Name = name;
                Tier = tier;
                Description = description;
                Build = build;
                Check = check;
            }

            public string Name { get; }
            public int Tier { get; }
            public string Description { get; }
            public Action<FixtureBuilder, string> Build { get; }
            public Func<GradeReport, string?>? Check { get; }
        }

        private static readonly Spec[] Specs =
        {
            new Spec("exact", 1, "Same as the key, modeled separately",
                (b, p) => b.Plate(p, plane: 0),
                r => OverlapAtLeast(r, 99.99) ?? (r.Overlay!.Alignment.StartsWith("as modeled") ? null : "expected 'as modeled', got " + r.Overlay.Alignment)),
            new Spec("rotated-top", 1, "Modeled on the Top plane: needs a square turn",
                (b, p) => b.Plate(p, plane: 1),
                r => OverlapAtLeast(r, 99.99) ?? (r.Overlay!.Alignment.Contains("rotated") ? null : "expected a rotation, got " + r.Overlay.Alignment)),
            new Spec("offset-origin", 1, "Origin at the plate corner: needs a translation",
                (b, p) => b.Plate(p, plane: 0, x0: 0, y0: 0, x1: W, y1: H, cx: W / 2, cy: H / 2),
                r => OverlapAtLeast(r, 99.99) ?? (r.Overlay!.Alignment.Contains("aligned") ? null : "expected an alignment, got " + r.Overlay.Alignment)),
            new Spec("two-bodies", 1, "Two stacked 20 mm bodies (not merged): tests body fusing",
                (b, p) => b.Plate(p, plane: 0, depth: T / 2, secondHalf: true),
                r => OverlapAtLeast(r, 99.99)),
            new Spec("hole-50.01", 1, "Hole 50.01 mm: 0.004% light, inside Tier 1",
                (b, p) => b.Plate(p, plane: 0, r: 0.025005),
                r => Between("error", r.Verdict.ErrorPct, 0.003, 0.006)),
            new Spec("hole-50.2", 2, "Hole 50.2 mm: 0.087% light, Tier 2",
                (b, p) => b.Plate(p, plane: 0, r: 0.0251),
                r => Between("error", r.Verdict.ErrorPct, 0.080, 0.095)),
            new Spec("thick-42", 3, "42 mm thick: 5% heavy",
                (b, p) => b.Plate(p, plane: 0, depth: 0.042),
                r => Between("error", r.Verdict.ErrorPct, 4.9, 5.1)),
            new Spec("hole-shifted", 3, "Hole moved 30 mm: exact mass, wrong shape (overlap 85.6%)",
                (b, p) => b.Plate(p, plane: 0, cx: 0.030),
                r => Between("error", r.Verdict.ErrorPct, 0, 0.001) ?? Between("overlap", r.Overlay?.OverlapPct ?? -1, 84.5, 86.5)),
            new Spec("no-material", 3, "Right geometry, no material: mass 63% low",
                (b, p) => b.Plate(p, plane: 0, material: null),
                r => Between("volume error", r.VolumeDevPct, 0, 0.001) ?? NoteContains(r, "no material")),
            new Spec("inches", 3, "Every dimension in inches instead of mm: 25.4x",
                (b, p) => b.Plate(p, plane: 0, scale: 25.4),
                r => NoteContains(r, "SCALE")),
            new Spec("imported", 1, "Key exported to Parasolid and imported: geometry right, integrity flag",
                (b, p) => b.Imported(p),
                r => r.Features.Forbidden.Count > 0 ? null : "no forbidden feature found; types: " + Types(r)),
            new Spec("body-feature", 1, "Key body pasted in through the API: geometry right, integrity flag",
                (b, p) => b.BodyFeature(p),
                r => r.Features.Forbidden.Count > 0 ? null : "no forbidden feature found; types: " + Types(r)),
            new Spec("derived", 1, "Key inserted with Insert > Part: geometry right, integrity flag",
                (b, p) => b.Derived(p),
                r => r.Features.Forbidden.Count > 0 || r.Features.ExternalReferences.Count > 0 ? null
                    : "no forbidden feature or external reference; types: " + Types(r)),
        };

        public static double ExpectedKeyVolumeMm3 => (W * H * T - Math.PI * R * R * T) * 1e9;

        public static FixtureRunReport Run(ISldWorks app, string folder, bool rebuild, bool writeOverlays, string swDisplay)
        {
            var clock = Stopwatch.StartNew();
            Directory.CreateDirectory(folder);
            var report = new FixtureRunReport { SolidWorks = swDisplay, Folder = folder, ExpectedKeyVolumeMm3 = ExpectedKeyVolumeMm3 };
            var builder = new FixtureBuilder(app, folder);

            var keyPath = Path.Combine(folder, "key.SLDPRT");
            if (rebuild || !File.Exists(keyPath)) builder.Plate(keyPath, plane: 0);
            foreach (var s in Specs)
            {
                var path = Path.Combine(folder, s.Name + ".SLDPRT");
                if (!rebuild && File.Exists(path)) continue;
                try { s.Build(builder, path); }
                catch (Exception ex) { report.BuildNotes.Add(s.Name + ": " + ex.Message); }
            }
            report.BuildNotes.AddRange(builder.Notes);

            var ops = new BodyOps(app);
            var key = GradingKey.Load(app, keyPath, ops);
            report.KeyMassG = key.Measure.MassG;
            report.KeyVolumeMm3 = key.Measure.VolumeMm3;

            var overlayDir = Path.Combine(folder, "overlays");
            if (writeOverlays) Directory.CreateDirectory(overlayDir);

            foreach (var s in Specs)
            {
                var result = new FixtureResult { Name = s.Name, Description = s.Description, ExpectedTier = s.Tier };
                var path = Path.Combine(folder, s.Name + ".SLDPRT");
                try
                {
                    var options = new GradeOptions
                    {
                        OverlayPartPath = writeOverlays ? Path.Combine(overlayDir, "OVERLAY_" + s.Name + ".SLDPRT") : null,
                        OverlayImagePath = writeOverlays ? Path.Combine(overlayDir, "OVERLAY_" + s.Name + ".png") : null,
                    };
                    var r = Grader.GradeFile(app, key, path, options, ops);
                    result.Report = r;
                    result.ActualTier = r.Verdict.Tier;
                    var problem = r.Verdict.Tier != s.Tier ? "expected Tier " + s.Tier + ", got Tier " + r.Verdict.Tier + " (" + r.Verdict.Reason + ")" : s.Check?.Invoke(r);
                    result.Problem = problem ?? "";
                    result.Passed = problem == null;
                }
                catch (Exception ex)
                {
                    result.Problem = ex.GetType().Name + ": " + ex.Message;
                }
                report.Results.Add(result);
            }
            report.TotalMs = clock.ElapsedMilliseconds;
            return report;
        }

        private static string? OverlapAtLeast(GradeReport r, double pct) =>
            r.Overlay == null ? "no overlay result"
            : r.Overlay.OverlapPct >= pct ? null
            : string.Format(CultureInfo.InvariantCulture, "overlap {0:0.000}% below {1}%", r.Overlay.OverlapPct, pct);

        private static string? Between(string what, double v, double lo, double hi) =>
            v >= lo && v <= hi ? null : string.Format(CultureInfo.InvariantCulture, "{0} {1:0.####} not in [{2}, {3}]", what, v, lo, hi);

        private static string? NoteContains(GradeReport r, string text) =>
            r.Notes.Any(n => n.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) ? null : "no note containing '" + text + "'";

        private static string Types(GradeReport r) =>
            string.Join(", ", r.Features.Features.Select(f => f.Type).Distinct());
    }

    /// <summary>Builds fixture parts through the SolidWorks API.</summary>
    internal sealed class FixtureBuilder
    {
        private const double W = 0.200, H = 0.100, T = 0.040, R = 0.025;
        private readonly ISldWorks app;
        private readonly string folder;
        private readonly string template;

        public FixtureBuilder(ISldWorks app, string folder)
        {
            this.app = app;
            this.folder = folder;
            template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart) ?? "";
            if (!File.Exists(template)) throw new GradingException("SolidWorks has no usable default part template: " + template);
        }

        public List<string> Notes { get; } = new List<string>();

        /// <summary>
        /// A rectangle-with-hole sketch on a standard plane (0 Front, 1 Top, 2 Right),
        /// extruded. Defaults give the key. <paramref name="secondHalf"/> adds a second,
        /// unmerged body stacked on the first.
        /// </summary>
        public void Plate(string path, int plane, double x0 = -W / 2, double y0 = -H / 2, double x1 = W / 2, double y1 = H / 2,
            double cx = 0, double cy = 0, double r = R, double depth = T, double scale = 1, string? material = FixtureSuite.Material,
            bool secondHalf = false)
        {
            var doc = NewPart();
            try
            {
                Extrude(doc, plane, x0 * scale, y0 * scale, x1 * scale, y1 * scale, cx * scale, cy * scale, r * scale, depth * scale, true, 0);
                if (secondHalf) Extrude(doc, plane, x0, y0, x1, y1, cx, cy, r, depth, false, depth);
                if (material != null) SetMaterial(doc, material);
                Save(doc, path);
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
            }
        }

        /// <summary>The key exported to Parasolid and imported back (an Imported feature).</summary>
        public void Imported(string path)
        {
            var xt = Path.Combine(folder, "key-export.x_t");
            var source = NewPart();
            try
            {
                Extrude(source, 0, -W / 2, -H / 2, W / 2, H / 2, 0, 0, R, T, true, 0);
                if (File.Exists(xt)) File.Delete(xt);
                int e = 0, w = 0;
                source.Extension.SaveAs(xt, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref e, ref w);
                if (!File.Exists(xt)) throw new GradingException("Parasolid export failed (error " + e + ").");
            }
            finally
            {
                app.CloseDoc(source.GetTitle());
            }

            // Import Diagnostics would prompt and block this thread: off while importing, then restored.
            const int autoDiag = (int)swUserPreferenceToggle_e.swImportAutoRunImportDiagnostics;
            const int neutralDiag = (int)swUserPreferenceToggle_e.swImportNeutralRunDiagnostics;
            var oldAuto = app.GetUserPreferenceToggle(autoDiag);
            var oldNeutral = app.GetUserPreferenceToggle(neutralDiag);
            app.SetUserPreferenceToggle(autoDiag, false);
            app.SetUserPreferenceToggle(neutralDiag, false);
            ModelDoc2? doc;
            try
            {
                var err = 0;
                doc = app.LoadFile4(xt, "r", null, ref err);
                if (doc == null) throw new GradingException("Parasolid import failed (error " + err + ").");
            }
            finally
            {
                app.SetUserPreferenceToggle(autoDiag, oldAuto);
                app.SetUserPreferenceToggle(neutralDiag, oldNeutral);
            }
            try
            {
                SetMaterial(doc, FixtureSuite.Material);
                Save(doc, path);
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
                File.Delete(xt);
            }
        }

        /// <summary>A temporary body of the key turned into a feature with CreateFeatureFromBody3.</summary>
        public void BodyFeature(string path)
        {
            var source = NewPart();
            Body2 copy;
            try
            {
                Extrude(source, 0, -W / 2, -H / 2, W / 2, H / 2, 0, 0, R, T, true, 0);
                var bodies = (object[])((PartDoc)source).GetBodies2((int)swBodyType_e.swSolidBody, false);
                copy = (Body2)((Body2)bodies[0]).Copy();
            }
            finally
            {
                app.CloseDoc(source.GetTitle());
            }
            var doc = NewPart();
            try
            {
                if (((PartDoc)doc).CreateFeatureFromBody3(copy, false, 1) == null) throw new GradingException("CreateFeatureFromBody3 failed.");
                SetMaterial(doc, FixtureSuite.Material);
                Save(doc, path);
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
            }
        }

        /// <summary>The key brought in with Insert > Part (a derived part with an external reference).</summary>
        public void Derived(string path)
        {
            var keyPath = Path.Combine(folder, "key.SLDPRT");
            var doc = NewPart();
            try
            {
                var f = ((PartDoc)doc).InsertPart3(keyPath, (int)swInsertPartOptions_e.swInsertPartImportSolids, "");
                if (f == null) throw new GradingException("InsertPart3 failed.");
                SetMaterial(doc, FixtureSuite.Material);
                Save(doc, path);
            }
            finally
            {
                app.CloseDoc(doc.GetTitle());
            }
        }

        private ModelDoc2 NewPart() =>
            app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new GradingException("NewDocument failed.");

        private static void Extrude(ModelDoc2 doc, int plane, double x0, double y0, double x1, double y1,
            double cx, double cy, double r, double depth, bool merge, double startOffset)
        {
            ExtrudeSketch(doc, plane, sm =>
            {
                sm.CreateCornerRectangle(x0, y0, 0, x1, y1, 0);
                if (r > 0) sm.CreateCircleByRadius(cx, cy, 0, r);
            }, depth, merge, startOffset);
        }

        /// <summary>Sketches on a standard plane (0 Front, 1 Top, 2 Right) and extrudes it blind.</summary>
        internal static void ExtrudeSketch(ModelDoc2 doc, int plane, Action<SketchManager> draw, double depth, bool merge, double startOffset)
        {
            var planes = new List<Feature>();
            for (var f = doc.FirstFeature() as Feature; f != null && planes.Count < 3; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "RefPlane") planes.Add(f);
            if (planes.Count < 3) throw new GradingException("The part template doesn't have the three standard planes.");

            doc.ClearSelection2(true);
            if (!planes[plane].Select2(false, 0)) throw new GradingException("Couldn't select plane " + planes[plane].Name + ".");
            var sm = doc.SketchManager;
            sm.InsertSketch(true);
            sm.AddToDB = true;
            sm.DisplayWhenAdded = false;
            try
            {
                draw(sm);
            }
            finally
            {
                sm.AddToDB = false;
                sm.DisplayWhenAdded = true;
            }
            sm.InsertSketch(true);

            Feature? sketch = null;
            for (var f = doc.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "ProfileFeature") sketch = f;
            doc.ClearSelection2(true);
            if (sketch == null || !sketch.Select2(false, 0)) throw new GradingException("Couldn't select the new sketch.");

            var startCondition = startOffset > 0 ? swStartConditions_e.swStartOffset : swStartConditions_e.swStartSketchPlane;
            var feature = doc.FeatureManager.FeatureExtrusion3(true, false, false,
                (int)swEndConditions_e.swEndCondBlind, 0, depth, 0,
                false, false, false, false, 0, 0,
                false, false, false, false,
                merge, false, true,
                (int)startCondition, startOffset, false);
            if (feature == null) throw new GradingException("Extrusion failed.");
        }

        internal static void SetMaterial(ModelDoc2 doc, string material)
        {
            var part = (PartDoc)doc;
            part.SetMaterialPropertyName2("", "SOLIDWORKS Materials", material);
            if (!string.Equals(part.GetMaterialPropertyName2("", out _), material, StringComparison.OrdinalIgnoreCase))
                throw new GradingException("Couldn't apply material '" + material + "'.");
        }

        private static void Save(ModelDoc2 doc, string path)
        {
            if (File.Exists(path)) File.Delete(path);
            int errors = 0, warnings = 0;
            doc.ForceRebuild3(false);
            doc.Extension.SaveAs(path, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
            if (!File.Exists(path)) throw new GradingException("Save failed (error " + errors + "): " + path);
        }
    }
}
