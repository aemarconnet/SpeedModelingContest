using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Smc.Core.Grading;

namespace Smc.SolidWorks.Grading
{
    public sealed class GradeOptions
    {
        public TierThresholds Thresholds { get; set; } = new TierThresholds();
        public bool RunOverlay { get; set; } = true;
        public string? OverlayPartPath { get; set; }
        public string? OverlayImagePath { get; set; }
        public IList<string> ForbiddenFeatureTypes { get; set; } = FeatureLog.DefaultForbiddenTypes;
    }

    /// <summary>Everything grading learned about one submission against one key.</summary>
    public sealed class GradeReport
    {
        public string KeyFile { get; set; } = "";
        public string PartFile { get; set; } = "";
        public PartMeasure Key { get; set; } = new PartMeasure();
        public PartMeasure Part { get; set; } = new PartMeasure();
        public double MassDevPct { get; set; }
        public double VolumeDevPct { get; set; }
        public OverlayResult? Overlay { get; set; }
        public StageVerdict Verdict { get; set; } = new StageVerdict();
        public FeatureReport Features { get; set; } = new FeatureReport();
        public List<string> Notes { get; } = new List<string>();
        public string? OverlayPart { get; set; }
        public string? OverlayImage { get; set; }
        public long MeasureMs { get; set; }
        public long OverlayMs { get; set; }
        public long TotalMs { get; set; }
    }

    /// <summary>A key part loaded once and reused for every submission (DESIGN.md 6.4).</summary>
    internal sealed class GradingKey
    {
        private GradingKey(string path, PartMeasure measure, PartGeometry geometry)
        {
            Path = path;
            Measure = measure;
            Geometry = geometry;
        }

        public string Path { get; }
        public PartMeasure Measure { get; }
        public PartGeometry Geometry { get; }

        public static GradingKey Load(ISldWorks app, string path, BodyOps ops)
        {
            var doc = Documents.OpenReadOnly(app, path, out var wasOpen);
            try
            {
                return new GradingKey(path, MassReader.Read(doc), GeometryLoader.FromDocument(doc, ops));
            }
            finally
            {
                Documents.CloseUnlessWasOpen(app, doc, wasOpen);
            }
        }
    }

    internal static class Grader
    {
        public static GradeReport GradeFile(ISldWorks app, GradingKey key, string partPath, GradeOptions options, BodyOps ops)
        {
            var doc = Documents.OpenReadOnly(app, partPath, out var wasOpen);
            try
            {
                return GradeOpenDocument(app, key, doc, partPath, options, ops, closeBeforeOverlay: () => Documents.CloseUnlessWasOpen(app, doc, wasOpen));
            }
            catch
            {
                try { Documents.CloseUnlessWasOpen(app, doc, wasOpen); } catch (Exception) { }
                throw;
            }
        }

        /// <summary>
        /// Grades a document that is already open, e.g. the participant's live part at Submit.
        /// <paramref name="closeBeforeOverlay"/> runs once the document is no longer needed.
        /// </summary>
        public static GradeReport GradeOpenDocument(ISldWorks app, GradingKey key, ModelDoc2 doc, string partPath,
            GradeOptions options, BodyOps ops, Action? closeBeforeOverlay = null)
        {
            var total = Stopwatch.StartNew();
            var report = new GradeReport { KeyFile = key.Path, PartFile = partPath, Key = key.Measure };
            PartGeometry? geometry = null;

            report.Part = MassReader.Read(doc);
            report.Features = FeatureLog.Read(doc, options.ForbiddenFeatureTypes);
            if (options.RunOverlay)
            {
                try { geometry = GeometryLoader.FromDocument(doc, ops); }
                catch (Exception ex) { report.Notes.Add("overlay not done: " + ex.Message); }
            }
            closeBeforeOverlay?.Invoke();
            report.MeasureMs = total.ElapsedMilliseconds;

            report.MassDevPct = TierRules.PctDev(report.Part.MassG, key.Measure.MassG);
            report.VolumeDevPct = TierRules.PctDev(report.Part.VolumeMm3, key.Measure.VolumeMm3);

            if (geometry != null)
            {
                var clock = Stopwatch.StartNew();
                // SolidWorks geometry calls fail now and then for no repeatable reason; a second attempt clears it (macro).
                for (var attempt = 1; attempt <= 2 && report.Overlay == null; attempt++)
                {
                    try { report.Overlay = Overlay.Run(key.Geometry, geometry, ops); }
                    catch (Exception ex) when (attempt == 2) { report.Notes.Add("overlay failed: " + ex.Message); }
                    catch (Exception) { }
                }
                report.OverlayMs = clock.ElapsedMilliseconds;
                if (report.Overlay != null) report.Notes.AddRange(report.Overlay.Notes);
            }

            report.Verdict = TierRules.Evaluate(report.MassDevPct, report.VolumeDevPct, report.Overlay?.OverlapPct, options.Thresholds);
            AddNotes(report, options.Thresholds);

            if (report.Overlay != null && (options.OverlayPartPath != null || options.OverlayImagePath != null))
            {
                report.Notes.AddRange(OverlayPartWriter.Write(app, report.Overlay, key.Geometry.Bodies,
                    options.OverlayPartPath, options.OverlayImagePath));
                if (options.OverlayPartPath != null && File.Exists(options.OverlayPartPath)) report.OverlayPart = options.OverlayPartPath;
                if (options.OverlayImagePath != null && File.Exists(options.OverlayImagePath)) report.OverlayImage = options.OverlayImagePath;
            }

            report.TotalMs = total.ElapsedMilliseconds;
            return report;
        }

        private static void AddNotes(GradeReport r, TierThresholds t)
        {
            var inv = CultureInfo.InvariantCulture;
            if (r.Part.Material.Length == 0)
                r.Notes.Add("no material applied");
            else if (r.Key.Material.Length > 0 && !string.Equals(r.Part.Material, r.Key.Material, StringComparison.OrdinalIgnoreCase))
                r.Notes.Add("material '" + r.Part.Material + "' (key: '" + r.Key.Material + "')");

            // A units slip scales every dimension by the same factor.
            var scale = MassReader.ScaleFactor(r.Part, r.Key);
            if (scale >= 1) r.Notes.Add(string.Format(inv, "SCALE: about {0:0.0}x the key's size (units mix-up?)", scale));
            else if (scale > 0) r.Notes.Add(string.Format(inv, "SCALE: about 1/{0:0.0} of the key's size (units mix-up?)", 1 / scale));

            if (r.Overlay != null)
            {
                var e = r.Verdict.ErrorPct;
                var o = r.Overlay.OverlapPct;
                // Weighing right but shaped wrong is exactly what mass checks miss; and the reverse.
                if (e <= t.T2ErrPct && o < t.T2OverlapPct)
                    r.Notes.Add(string.Format(inv, "mass matches the key but the SHAPE DIFFERS (overlap {0:0.0}%)", o));
                if (e > t.T2ErrPct && o >= t.T1OverlapPct)
                    r.Notes.Add(string.Format(inv, "shape matches the key (overlap {0:0.0}%): the mass/volume gap is material, overlapping bodies or overridden mass", o));
            }

            if (r.Features.Forbidden.Count > 0)
                r.Notes.Add("INTEGRITY: forbidden feature(s): " + string.Join(", ", r.Features.Forbidden));
            if (r.Features.ExternalReferences.Count > 0)
                r.Notes.Add("INTEGRITY: external reference(s): " + string.Join(", ", r.Features.ExternalReferences));
        }
    }

    internal static class Documents
    {
        /// <summary>Opens read-only and invisible. A part already open stays open afterwards (macro ReadPart).</summary>
        public static ModelDoc2 OpenReadOnly(ISldWorks app, string path, out bool wasOpen)
        {
            if (!File.Exists(path)) throw new GradingException("File not found: " + path);
            wasOpen = app.GetOpenDocumentByName(path) != null;
            const int partType = (int)swDocumentTypes_e.swDocPART;
            app.DocumentVisible(false, partType);
            try
            {
                return Open(app, path, readOnly: true);
            }
            finally
            {
                app.DocumentVisible(true, partType);
            }
        }

        /// <summary>
        /// Opens a part silently and keeps it off SolidWorks' Recent Documents list, so the
        /// next participant can't reopen keys, overlays or other people's parts from there
        /// (DESIGN.md 8).
        /// </summary>
        public static ModelDoc2 Open(ISldWorks app, string path, bool readOnly)
        {
            if (app.GetOpenDocSpec(path) is DocumentSpecification spec)
            {
                spec.DocumentType = (int)swDocumentTypes_e.swDocPART;
                spec.Silent = true;
                spec.ReadOnly = readOnly;
                spec.AddToRecentDocumentList = (int)swAddToRecentDocumentList_e.swAddToRecentDocumentList_DontAdd;
                if (app.OpenDoc7(spec) is ModelDoc2 opened) return opened;
                throw new GradingException("Couldn't open " + Path.GetFileName(path) + ": " + OpenErrorText(spec.Error) + ".");
            }
            int errors = 0, warnings = 0;
            var options = swOpenDocOptions_e.swOpenDocOptions_Silent | (readOnly ? swOpenDocOptions_e.swOpenDocOptions_ReadOnly : 0);
            return app.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)options, "", ref errors, ref warnings) as ModelDoc2
                ?? throw new GradingException("Couldn't open " + Path.GetFileName(path) + ": " + OpenErrorText(errors) + ".");
        }

        public static void CloseUnlessWasOpen(ISldWorks app, ModelDoc2 doc, bool wasOpen)
        {
            if (!wasOpen) app.CloseDoc(doc.GetTitle());
        }

        // swFileLoadError_e in words (macro OpenStatusText).
        private static string OpenErrorText(int e)
        {
            if ((e & 65536) != 0) return "another open file has the same name; close it in SolidWorks";
            if ((e & 2) != 0) return "file not found";
            if ((e & 8192) != 0) return "saved in a newer SolidWorks version";
            if ((e & 1024) != 0) return "not a valid part file";
            if ((e & 6291456) != 0) return "the file is damaged";
            return "open status " + e;
        }
    }
}
