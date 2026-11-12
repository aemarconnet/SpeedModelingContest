using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Smc.SolidWorks.Grading;

namespace Smc.SolidWorks
{
    /// <summary>
    /// Which part template new parts start from. SolidWorks' "Default Part template" option is
    /// often blank (a clean lab image, a new Windows user, an options reset, Copy Settings), and
    /// then NewDocument makes nothing. The app never changes that option: it falls back to the
    /// part template SolidWorks itself installed (File Locations, then ProgramData, then the
    /// installation folder), "Part.prtdot" first.
    /// </summary>
    public static class PartTemplates
    {
        /// <summary>The template to use, or null if SolidWorks offers none.</summary>
        public static string? Find(ISldWorks app, string? configured = null)
        {
            if (Usable(configured)) return configured;
            var preferred = Read(app, swUserPreferenceStringValue_e.swDefaultTemplatePart);
            if (Usable(preferred)) return preferred;
            // SolidWorks' own answer for a new part, where it has one.
            try
            {
                var asked = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocPART, "", 0, 0, 0);
                if (Usable(asked)) return asked;
            }
            catch (Exception) { }
            return FindInstalled(app);
        }

        /// <summary>The template SolidWorks installed on this PC, whatever its options say; null if none.</summary>
        public static string? FindInstalled(ISldWorks app) => FromFolders(Folders(app));

        /// <summary>
        /// Where a part template may be, likeliest first: SolidWorks' File Locations, then the
        /// folders its installer fills. A clean image (a computer lab, a new Windows user) has
        /// both options blank until someone makes a first document by hand, but the files are
        /// already on the disk (agreed 2026-11-12: such PCs must work as they are).
        /// </summary>
        private static IEnumerable<string> Folders(ISldWorks app)
        {
            foreach (var f in Read(app, swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates)
                         .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()))
                yield return f;

            var year = 0;
            try
            {
                var major = (app.RevisionNumber() ?? "").Split('.')[0];
                if (int.TryParse(major, out var m)) year = m + 1992; // 30 is SOLIDWORKS 2022
            }
            catch (Exception) { }
            string install = "";
            try { install = Path.GetDirectoryName(app.GetExecutablePath() ?? "") ?? ""; } catch (Exception) { }
            foreach (var f in InstalledFolders(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData), year, install))
                yield return f;
        }

        /// <summary>
        /// The folders SolidWorks' installer puts templates in: ProgramData\SolidWorks\SOLIDWORKS
        /// &lt;year&gt;\templates (this version's first, then older ones, newest first: a newer
        /// version's template wouldn't open), then the installation's own folders.
        /// </summary>
        public static List<string> InstalledFolders(string programData, int year, string installFolder)
        {
            var list = new List<string>();
            var years = new List<KeyValuePair<int, string>>();
            try
            {
                var data = Path.Combine(programData, "SolidWorks");
                if (Directory.Exists(data))
                    foreach (var d in Directory.GetDirectories(data, "SOLIDWORKS 20??"))
                        if (int.TryParse(Path.GetFileName(d).Substring("SOLIDWORKS ".Length), out var y)) years.Add(new KeyValuePair<int, string>(y, d));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            foreach (var p in years.Where(p => year == 0 || p.Key <= year).OrderByDescending(p => p.Key == year).ThenByDescending(p => p.Key))
                list.Add(Path.Combine(p.Value, "templates"));

            if (string.IsNullOrWhiteSpace(installFolder)) return list;
            list.Add(Path.Combine(installFolder, "data", "templates"));
            var langs = new string[0];
            try
            {
                var lang = Path.Combine(installFolder, "lang");
                if (Directory.Exists(lang)) langs = Directory.GetDirectories(lang);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            foreach (var l in langs.OrderByDescending(l => Path.GetFileName(l).Equals("english", StringComparison.OrdinalIgnoreCase)).ThenBy(l => l, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(l);
                list.Add(Path.Combine(l, "Tutorial"));
            }
            return list;
        }

        /// <summary>The first part template in these folders: "Part.prtdot" if a folder has it, else its first .prtdot.</summary>
        public static string? FromFolders(IEnumerable<string> folders)
        {
            foreach (var folder in folders)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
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
                "SolidWorks has no part template on this PC: its Default Part template is blank and no .prtdot file was found in its template folders or its installation. " +
                "In SolidWorks, make one new part by hand (File > New > Part, and answer the units question), or set Tools > Options > System Options > Default Templates > Parts. Then try again.");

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
