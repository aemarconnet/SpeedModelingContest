using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.SolidWorks.Grading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks
{
    public sealed partial class SwSession
    {
        /// <summary>
        /// Support probe (the `probe-recent` CLI verb): which of the app's ways of saving and
        /// opening parts add them to SolidWorks' Recent Documents list? Works only in
        /// <paramref name="folder"/>, on parts it creates there, and closes them again.
        /// </summary>
        public Task<List<string>> ProbeRecentListAsync(string folder) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var app = c.App;
            var lines = new List<string>();
            Directory.CreateDirectory(folder);
            var template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);

            void Step(string what, Action action)
            {
                var before = Recent(app);
                try { action(); }
                catch (Exception ex) { lines.Add(what + ": FAILED " + ex.Message); return; }
                var added = Recent(app).Except(before, StringComparer.OrdinalIgnoreCase).ToList();
                var moved = Recent(app).Take(1).FirstOrDefault();
                lines.Add(what + ": " + (added.Count == 0 ? "nothing added" : "ADDED " + string.Join(", ", added.Select(Path.GetFileName)))
                    + " (top: " + Path.GetFileName(moved ?? "") + ")");
            }

            var plain = Path.Combine(folder, "probe-saveas.SLDPRT");
            var copy = Path.Combine(folder, "probe-copy.SLDPRT");
            ModelDoc2? doc = null;
            Step("NewDocument + SaveAs", () =>
            {
                doc = (ModelDoc2)app.NewDocument(template, 0, 0, 0);
                int e = 0, w = 0;
                doc.Extension.SaveAs(plain, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref e, ref w);
            });
            Step("Save3 of that part", () =>
            {
                int e = 0, w = 0;
                doc!.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
            });
            Step("CloseDoc", () => app.CloseDoc(doc!.GetTitle()));

            ModelDoc2? untitled = null;
            Step("NewDocument + SaveAs copy", () =>
            {
                untitled = (ModelDoc2)app.NewDocument(template, 0, 0, 0);
                int e = 0, w = 0;
                untitled.Extension.SaveAs(copy, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref e, ref w);
                if (!File.Exists(copy)) throw new IOException("copy not written (" + e + ")");
            });
            Step("CloseDoc of the untitled part", () => app.CloseDoc(untitled!.GetTitle()));
            ModelDoc2? reopened = null;
            Step("OpenDoc7 without recent list", () => reopened = Documents.Open(app, copy, readOnly: false));
            Step("Save3 of the reopened part", () =>
            {
                int e = 0, w = 0;
                reopened!.SetSaveFlag();
                reopened.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
            });
            Step("CloseDoc of the reopened part", () => app.CloseDoc(reopened!.GetTitle()));
            Step("OpenDoc6 read-only", () =>
            {
                int e = 0, w = 0;
                var d = app.OpenDoc6(copy, (int)swDocumentTypes_e.swDocPART, (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "", ref e, ref w);
                app.CloseDoc(d.GetTitle());
            });
            return lines;
        });

        /// <summary>
        /// The documents SolidWorks has open, as the station's integrity check sees them
        /// (the `open-docs` CLI verb): one line each with visibility and path. Read-only.
        /// </summary>
        public Task<List<string>> OpenDocumentsAsync() => worker.Run(() =>
        {
            var app = Connect(allowLaunch: false).App;
            var lines = new List<string>();
            if (app.GetDocuments() is object[] docs)
                foreach (var d in docs.OfType<ModelDoc2>())
                    lines.Add((d.Visible ? "visible" : "hidden ") + "  " + d.GetTitle() + "  |  " + (d.GetPathName() is string p && p.Length > 0 ? p : "(not saved)"));
            return lines;
        });

        /// <summary>SolidWorks' Recent Documents list, newest first (the `recent-files` CLI verb).</summary>
        public Task<List<string>> RecentFilesAsync() => worker.Run(() => Recent(Connect(allowLaunch: false).App));

        private static List<string> Recent(ISldWorks app) =>
            app.GetRecentFiles() is object[] files ? files.Select(f => f?.ToString() ?? "").Where(f => f.Length > 0).ToList() : new List<string>();
    }
}
