using System;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Smc.SolidWorks.Grading;

namespace Smc.SolidWorks
{
    /// <summary>
    /// Which part template new parts start from. SolidWorks' "Default Part template" option is
    /// sometimes blank (an options reset, a fresh profile, Copy Settings), and then NewDocument
    /// makes nothing. The app never changes that option: it falls back to the part template in
    /// SolidWorks' own template folders (File Locations, Document Templates), "Part.prtdot" first.
    /// </summary>
    public static class PartTemplates
    {
        /// <summary>The template to use, or null if SolidWorks offers none.</summary>
        public static string? Find(ISldWorks app, string? configured = null)
        {
            if (Usable(configured)) return configured;
            var preferred = Read(app, swUserPreferenceStringValue_e.swDefaultTemplatePart);
            if (Usable(preferred)) return preferred;
            foreach (var folder in Read(app, swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates)
                         .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()))
            {
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    var standard = Path.Combine(folder, "Part.prtdot");
                    if (File.Exists(standard)) return standard;
                    var any = Directory.GetFiles(folder, "*.prtdot").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    if (any != null) return any;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            }
            return null;
        }

        /// <summary>Like <see cref="Find"/>, but says what to fix when there is none.</summary>
        public static string Require(ISldWorks app, string? configured = null) =>
            Find(app, configured) ?? throw new GradingException(
                "SolidWorks has no part template: its Default Part template is blank and no .prtdot file is in its template folders. " +
                "In SolidWorks, set Tools > Options > System Options > Default Templates > Parts, then try again.");

        /// <summary>True if the template came from SolidWorks' option, not the fallback.</summary>
        public static bool IsDefault(ISldWorks app, string template) =>
            string.Equals(Read(app, swUserPreferenceStringValue_e.swDefaultTemplatePart), template, StringComparison.OrdinalIgnoreCase);

        private static bool Usable(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

        private static string Read(ISldWorks app, swUserPreferenceStringValue_e which)
        {
            try { return app.GetUserPreferenceStringValue((int)which) ?? ""; }
            catch (Exception) { return ""; }
        }
    }
}
