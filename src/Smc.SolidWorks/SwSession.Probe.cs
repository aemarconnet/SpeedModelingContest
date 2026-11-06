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
        /// Field check (the `check-solidworks` CLI verb, DESIGN.md 6.2): every SolidWorks call the
        /// station leans on, on a part it creates in <paramref name="folder"/> and closes again.
        /// One line per call, starting PASS or FAIL. Touches no other document.
        /// </summary>
        public Task<List<string>> ProbeStationCallsAsync(string folder) => worker.Run(() =>
        {
            var c = Connect(allowLaunch: true);
            var app = c.App;
            var lines = new List<string>();
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "check-part.SLDPRT");
            if (File.Exists(path)) File.Delete(path);

            bool Step(string what, Func<string> call)
            {
                try
                {
                    lines.Add("PASS  " + what + Detail(call()));
                    return true;
                }
                catch (Exception ex)
                {
                    lines.Add("FAIL  " + what + ": " + ex.Message);
                    return false;
                }
            }
            string Detail(string s) => s.Length > 0 ? ": " + s : "";

            Step("Version is supported", () =>
            {
                RequireSupported(c);
                return c.Revision?.ToString() ?? c.RevisionText;
            });
            // Right after a launch this call can fault for a moment. The contest never needs it: only this check does.
            List<string>? TryRecent()
            {
                for (var i = 0; i < 4; i++)
                {
                    try { return Recent(app); }
                    catch (System.Runtime.InteropServices.COMException) { System.Threading.Thread.Sleep(2000); }
                }
                return null;
            }
            var recentBefore = TryRecent();
            ModelDoc2? doc = null;
            var made = Step("New part from the default template, saved as a copy", () =>
            {
                var template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
                var blank = app.NewDocument(template, 0, 0, 0) as ModelDoc2 ?? throw new GradingException("NewDocument returned nothing for " + template);
                int e = 0, w = 0;
                blank.Extension.SaveAs(path, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref e, ref w);
                app.CloseDoc(blank.GetTitle());
                if (!File.Exists(path)) throw new IOException("no file written (error " + e + ")");
                return "";
            });
            if (made && Step("Open a part off the Recent list", () => { doc = Documents.Open(app, path, readOnly: false); return ""; }))
            {
                var d = doc!;
                Step("Main window handle", () => app.Frame() is Frame f && f.GetHWndx64() != 0 ? "" : throw new InvalidOperationException("no frame"));
                Step("Open sketch and feature count", () => { d.GetActiveSketch2(); return d.FeatureManager.GetFeatureCount(false) + " features"; });
                Step("Feature list with names, types and dates", () => FeatureLog.Read(d, Array.Empty<string>()).Features.Count + " read");
                Step("Running command and PropertyManager title", () => { app.GetRunningCommandInfo(out var id, out var title, out _); return "command " + id + (string.IsNullOrEmpty(title) ? "" : ", " + title); });
                Step("List of open documents", () => app.GetDocuments() is object[] all && all.OfType<ModelDoc2>().Any() ? "" : throw new InvalidOperationException("the open part isn't listed"));
                Step("Custom property", () =>
                {
                    d.Extension.CustomPropertyManager[""].Add3("SMC_Check", (int)swCustomInfoType_e.swCustomInfoText, "1", (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
                    return "";
                });
                Step("View image (the locked-PC fallback for process shots)", () =>
                {
                    var bmp = Path.Combine(folder, "check-view.bmp");
                    var (w, h) = OverlayPartWriter.ViewSize(d);
                    d.SaveBMP(bmp, w, h);
                    if (!File.Exists(bmp)) throw new IOException("no image written");
                    File.Delete(bmp);
                    return "";
                });
                Step("Working directory restored", () => { RestoreWorkingDirectory(app); return ""; });
                Step("Close the part", () => { app.CloseDoc(d.GetTitle()); return ""; });
            }
            var recentAfter = TryRecent();
            if (recentBefore == null || recentAfter == null)
            {
                lines.Add("SKIP  Nothing added to the Recent Documents list: SolidWorks wouldn't give the list; check it by eye");
            }
            else
            {
                Step("Nothing added to the Recent Documents list", () =>
                {
                    var added = recentAfter.Except(recentBefore, StringComparer.OrdinalIgnoreCase).ToList();
                    return added.Count == 0 ? "" : throw new InvalidOperationException("added: " + string.Join(", ", added.Select(Path.GetFileName)));
                });
            }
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
