using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace Smc.SolidWorks.Grading
{
    public sealed class FeatureRecord
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string Created { get; set; } = "";
    }

    /// <summary>What the feature tree says about how a part was made (DESIGN.md 8).</summary>
    public sealed class FeatureReport
    {
        public List<FeatureRecord> Features { get; } = new List<FeatureRecord>();
        public List<string> ExternalReferences { get; } = new List<string>();

        /// <summary>Features whose type is on the event's forbidden list.</summary>
        public List<string> Forbidden { get; } = new List<string>();
    }

    internal static class FeatureLog
    {
        /// <summary>
        /// Default forbidden types (DESIGN.md 4.1, 8). M1 probe on SOLIDWORKS 2026:
        /// an imported Parasolid body and a body added through the API both appear
        /// as "BaseBody"; Insert > Part appears as "Stock" (plus an external
        /// reference). "Imported" is the documented name for other import paths.
        /// </summary>
        public static readonly string[] DefaultForbiddenTypes = { "BaseBody", "Stock", "Imported" };

        public static FeatureReport Read(ModelDoc2 doc, IEnumerable<string> forbiddenTypes)
        {
            var forbidden = new HashSet<string>(forbiddenTypes, StringComparer.OrdinalIgnoreCase);
            var report = new FeatureReport();
            var seen = new HashSet<string>();

            var f = doc.FirstFeature() as Feature;
            while (f != null)
            {
                Walk(f, 0, report, seen, forbidden);
                f = f.GetNextFeature() as Feature;
            }

            try
            {
                if (doc.Extension.ListExternalFileReferencesCount() > 0)
                {
                    object models = null!, parents = null!, features = null!, data = null!, status = null!, refEntities = null!, featComps = null!;
                    var configOption = 0;
                    var configName = "";
                    doc.Extension.ListExternalFileReferences(out models, out parents, out features, out data, out status,
                        out refEntities, out featComps, out configOption, out configName);
                    if (models is object[] names) report.ExternalReferences.AddRange(names.Select(n => n?.ToString() ?? "").Where(n => n.Length > 0).Distinct());
                    if (report.ExternalReferences.Count == 0) report.ExternalReferences.Add("(unnamed external reference)");
                }
            }
            catch (Exception ex)
            {
                report.ExternalReferences.Add("(could not list external references: " + ex.Message + ")");
            }
            return report;
        }

        // Sub-features too (e.g. Hole Wizard sketches), as the macro does; each name once.
        private static void Walk(Feature f, int depth, FeatureReport report, HashSet<string> seen, HashSet<string> forbidden)
        {
            var name = f.Name ?? "";
            if (seen.Add(name))
            {
                var type = f.GetTypeName2() ?? "";
                string created;
                try { created = f.DateCreated ?? ""; }
                catch (Exception) { created = ""; }
                report.Features.Add(new FeatureRecord { Name = name, Type = type, Created = created });
                if (forbidden.Contains(type)) report.Forbidden.Add(name + " (" + type + ")");
            }
            if (depth >= 4) return;
            var sub = f.GetFirstSubFeature() as Feature;
            while (sub != null)
            {
                Walk(sub, depth + 1, report, seen, forbidden);
                sub = sub.GetNextSubFeature() as Feature;
            }
        }
    }
}
