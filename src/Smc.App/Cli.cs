using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Smc.App.Drawings;
using Smc.Core;
using Smc.SolidWorks;
using Smc.SolidWorks.Fixtures;
using Smc.SolidWorks.Grading;

namespace Smc.App
{
    /// <summary>
    /// Command-line verbs for development, support and regression runs.
    /// Exit codes: 0 pass, 1 fail, 2 usage.
    /// </summary>
    internal static class Cli
    {
        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        public static int Run(string[] args)
        {
            // A WinExe has no console of its own: borrow the caller's, if any.
            AttachConsole(AttachParentProcess);
            try
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "version":
                        Console.WriteLine("Speed Modeling Contest " + AppInfo.Version);
                        return 0;
                    case "spike-sw":
                        return SpikeSolidWorks(args);
                    case "spike-pdf":
                        return SpikePdf(args);
                    case "grade":
                        return Grade(args);
                    case "test-grading":
                        return TestGrading(args);
                    case "make-sample-event":
                        return MakeSampleEvent(args);
                    case "robot":
                        return Robot(args);
                    case "make-video":
                        return MakeVideo(args);
                    case "probe-recent":
                        return ProbeRecent(args);
                    case "recent-files":
                        using (var session = new SwSession())
                            foreach (var f in session.RecentFilesAsync().GetAwaiter().GetResult()) Console.WriteLine(f);
                        return 0;
                    case "open-docs":
                        using (var session = new SwSession())
                            foreach (var d in session.OpenDocumentsAsync().GetAwaiter().GetResult()) Console.WriteLine(d);
                        return 0;
                    case "prepare-event":
                        return PrepareEvent(args);
                    case "check-solidworks":
                        return CheckSolidWorks(args);
                    default:
                        Usage();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ERROR: " + ex);
                return 1;
            }
        }

        private static void Usage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  SpeedModelingContest.exe version");
            Console.WriteLine("  SpeedModelingContest.exe spike-sw [--keep-open] [--out report.json]");
            Console.WriteLine("  SpeedModelingContest.exe spike-pdf <drawing.pdf> <outputFolder> [--width 1600] [--out report.json]");
            Console.WriteLine("  SpeedModelingContest.exe grade --key <key.SLDPRT> --part <part.SLDPRT> [--overlay-dir <folder>] [--no-overlay] [--out report.json] [--keep-open]");
            Console.WriteLine("  SpeedModelingContest.exe test-grading <fixturesFolder> [--rebuild] [--no-overlay-files] [--out report.json] [--keep-open]");
            Console.WriteLine("  SpeedModelingContest.exe make-sample-event [eventsFolder] [--keep-open]");
            Console.WriteLine("  SpeedModelingContest.exe robot part1|part1-ui|part2|wrong|close|peek --doc <work.SLDPRT> [--open <file>]   (test hook: models into, or closes, that open part; part1-ui uses a real Boss-Extrude PropertyManager; peek opens another file)");
            Console.WriteLine("  SpeedModelingContest.exe recent-files                (SolidWorks' Recent Documents list)");
            Console.WriteLine("  SpeedModelingContest.exe open-docs                   (documents open in SolidWorks, as the integrity check sees them)");
            Console.WriteLine("  SpeedModelingContest.exe check-solidworks [folder]   (run once per SolidWorks version: every call the station uses, plus the grading regression; writes a report)");
            Console.WriteLine("  SpeedModelingContest.exe make-video <attemptFolder> [--event <eventFolder>] [--password-file <file>] [--out video.mp4]   (rebuilds the process video from its shots)");
            Console.WriteLine("  SpeedModelingContest.exe prepare-event <plainEventFolder> --password-file <file> [--out <eventsFolder>] [--id <eventId>] [--name <name>] [--replace] [--use] [--ask-password]   (--ask-password: stations ask for the password at start)");
            Console.WriteLine("                                                    (seals a plain event: drawings, keys and rules, DESIGN.md 13)");
            Console.WriteLine("  SpeedModelingContest.exe prepare [plainEventFolder]  (the Prepare Event window)");
            Console.WriteLine("  SpeedModelingContest.exe probe-recent [folder]      (which saves and opens reach SolidWorks' Recent list)");
            Console.WriteLine("  SpeedModelingContest.exe --diagnostics               (M0 diagnostics window)");
        }

        // Seals a plain event folder (drawings and keys as ordinary files) into events\<id>.
        // The password comes from a file, never the command line (it would show in the process list).
        private static int PrepareEvent(string[] args)
        {
            var passwordFile = Option(args, "--password-file");
            if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal) || passwordFile == null)
            {
                Usage();
                return 2;
            }
            var source = Smc.Core.Events.EventConfig.Load(Path.GetFullPath(args[1]));
            if (source.IsSealed) throw new InvalidOperationException(source.Folder + " is already sealed; prepare from the plain drawings and keys.");
            var request = Prepare.EventPreparer.FromPlainEvent(source);
            request.Password = File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
            request.EventsFolder = Path.GetFullPath(Option(args, "--out") ?? Prepare.EventPreparer.DefaultEventsFolder);
            request.Settings.EventId = Option(args, "--id") ?? request.Settings.EventId;
            request.Settings.Name = Option(args, "--name") ?? request.Settings.Name;
            request.Replace = Has(args, "--replace");
            request.UseOnThisStation = Has(args, "--use");
            request.OpenWithoutPassword = !Has(args, "--ask-password");
            if (string.Equals(Path.Combine(request.EventsFolder, request.Settings.EventId).TrimEnd('\\'), source.Folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The sealed event would replace its own source folder; give it another --id or --out.");

            var watch = Stopwatch.StartNew();
            var problems = Prepare.EventPreparer.Check(request);
            if (problems.Count > 0)
            {
                foreach (var p in problems) Console.Error.WriteLine("  " + p);
                return 1;
            }
            Prepare.EventPreparer.RunAsync(request, Console.WriteLine).GetAwaiter().GetResult();
            Console.WriteLine("Prepared in {0:F0} s.", watch.Elapsed.TotalSeconds);
            return 0;
        }

        // Rebuilds an attempt's process video from the shots in its folder (DESIGN.md 5.4).
        // The event (for part titles and drawings) is --event, else the one in station.json.
        private static int MakeVideo(string[] args)
        {
            if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            {
                Usage();
                return 2;
            }
            var folder = Path.GetFullPath(args[1]);
            var id = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            var store = new Smc.Core.Attempts.AttemptStore(Path.GetFullPath(Path.Combine(folder, "..", "..")));
            var attempt = store.LoadAll().FirstOrDefault(a => a.AttemptId == id)
                ?? throw new FileNotFoundException("No attempt.json for attempt " + id + " in " + folder + ".");

            Smc.Core.Events.EventPackage? ev = null;
            var eventFolder = Option(args, "--event") ?? Smc.Core.Events.StationConfig.Load(AppFolder)?.EventFolder(AppFolder);
            if (eventFolder != null)
            {
                ev = Smc.Core.Events.EventPackage.Load(eventFolder);
                if (ev.Config.EventId != attempt.EventId)
                {
                    Console.WriteLine("Event " + ev.Config.EventId + " isn't this attempt's (" + attempt.EventId + "): no part titles or drawings.");
                    ev = null;
                }
                else if (ev.IsSealed)
                {
                    var passwordFile = Option(args, "--password-file");
                    if (passwordFile == null) Console.WriteLine("The event is sealed: without --password-file the video has no drawings.");
                    else if (!ev.Unlock(File.ReadAllText(passwordFile).TrimEnd('\r', '\n'))) throw new InvalidOperationException("That password doesn't unlock " + ev.Config.EventId + ".");
                }
            }

            var input = Video.ProcessVideo.Describe(attempt, ev?.Config, ev != null && ev.IsUnlocked ? ev.ReadDrawing : (Func<int, byte[]>?)null);
            var shots = input.Parts.SelectMany(p => p.Shots).ToList();
            var sealedShots = shots.Any(s => !File.Exists(Path.Combine(folder, s.File)) && File.Exists(Path.Combine(folder, s.File) + Smc.Core.Attempts.AtRest.Extension));
            if (sealedShots && (ev == null || !ev.IsUnlocked)) throw new InvalidOperationException("This attempt's shots are sealed: give --event and --password-file.");
            if (sealedShots && Option(args, "--out") == null) throw new InvalidOperationException("This attempt's files are sealed at rest: give --out, somewhere outside the data folder.");
            var output = Path.GetFullPath(Option(args, "--out") ?? Path.Combine(folder, Video.ProcessVideo.FileName));
            var watch = Stopwatch.StartNew();
            if (!sealedShots)
            {
                Video.ProcessVideo.MakeAsync(input, folder, output).GetAwaiter().GetResult();
            }
            else
            {
                // Decrypted only for this run, in a random temp folder (DESIGN.md 8).
                var temp = Path.Combine(Path.GetTempPath(), "smc-shots-" + Guid.NewGuid().ToString("N"));
                try
                {
                    foreach (var s in shots)
                    {
                        var plain = Path.Combine(temp, s.File);
                        Directory.CreateDirectory(Path.GetDirectoryName(plain)!);
                        File.WriteAllBytes(plain, Smc.Core.Attempts.AtRest.Read(ev!, folder, attempt.AttemptId, Path.Combine(folder, s.File)));
                    }
                    Video.ProcessVideo.MakeAsync(input, temp, output).GetAwaiter().GetResult();
                }
                finally
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
            }
            Console.WriteLine("Process video: {0} ({1} shots, {2:N0} bytes, {3} ms)", output,
                shots.Count, new FileInfo(output).Length, watch.ElapsedMilliseconds);
            return 0;
        }

        private static readonly string AppFolder = AppDomain.CurrentDomain.BaseDirectory;

        // Support probe: which ways of saving and opening parts reach SolidWorks' Recent Documents list.
        // One run per SolidWorks version (DESIGN.md 6.2, M6): every call the station leans on, then
        // the grading regression. Writes a report to send back. Exit code 0 only if all pass.
        private static int CheckSolidWorks(string[] args)
        {
            var folder = Path.GetFullPath(args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : Path.Combine(AppFolder, "solidworks-check"));
            var lines = new List<string> { "Speed Modeling Contest " + AppInfo.Version + " SOLIDWORKS check, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ", on " + Environment.OSVersion };
            bool ok;
            using (var session = new SwSession())
            {
                try
                {
                    lines.AddRange(session.ProbeStationCallsAsync(Path.Combine(folder, "calls")).GetAwaiter().GetResult());
                    ok = !lines.Any(l => l.StartsWith("FAIL", StringComparison.Ordinal));
                    var report = session.TestGradingAsync(Path.Combine(folder, "grading"), true, false).GetAwaiter().GetResult();
                    lines.Add("");
                    lines.Add("Grading regression on " + report.SolidWorks + ":");
                    lines.AddRange(report.Results.Select(r => (r.Passed ? "PASS  " : "FAIL  ") + r.Name + ": wanted Tier " + r.ExpectedTier + ", got " + (r.Report != null ? r.Report.Verdict.Tier.ToString(CultureInfo.InvariantCulture) : "-") + (r.Passed ? "" : " (" + r.Problem + ")")));
                    ok = ok && report.Passed;
                }
                finally
                {
                    session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
                }
            }
            lines.Add("");
            lines.Add(ok ? "RESULT: PASSED" : "RESULT: FAILED");
            foreach (var l in lines) Console.WriteLine(l);
            Directory.CreateDirectory(folder);
            var reportPath = Path.Combine(folder, "solidworks-check-report.txt");
            File.WriteAllLines(reportPath, lines);
            Console.WriteLine("Report: " + reportPath);
            return ok ? 0 : 1;
        }

        private static int ProbeRecent(string[] args)
        {
            var folder = Path.GetFullPath(args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : Path.Combine(Path.GetTempPath(), "smc-probe-recent"));
            using (var session = new SwSession())
            {
                try
                {
                    foreach (var line in session.ProbeRecentListAsync(folder).GetAwaiter().GetResult()) Console.WriteLine(line);
                }
                finally
                {
                    if (!Has(args, "--keep-open")) session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
                }
            }
            return 0;
        }

        // A ready-to-run two-part event from the sample drawings, with keys built through the API.
        private static int MakeSampleEvent(string[] args)
        {
            var events = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
                ? Path.GetFullPath(args[1]) : Path.Combine(AppFolder, "events");
            var folder = Path.Combine(events, "sample");
            Directory.CreateDirectory(folder);
            foreach (var pdf in new[] { "part1.pdf", "part2.pdf" })
                File.Copy(Path.Combine(AppFolder, "samples", pdf), Path.Combine(folder, pdf), true);

            using (var session = new SwSession())
            {
                try
                {
                    session.BuildSampleKeysAsync(folder).GetAwaiter().GetResult();
                }
                finally
                {
                    if (!Has(args, "--keep-open")) session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
                }
            }

            var ev = new Smc.Core.Events.EventConfig
            {
                EventId = "sample",
                Name = "Sample Speed Modeling Challenge",
                TimeLimitSec = 1800,
                BrainstormSec = 120, // Model Mania: 2 minutes with the drawing before SolidWorks opens
                Stages =
                {
                    new Smc.Core.Events.StageConfig { Title = "Part 1", Drawing = "part1.pdf", Key = "key1.SLDPRT", MaterialHint = "6061 Alloy" },
                    new Smc.Core.Events.StageConfig { Title = "Part 2", Drawing = "part2.pdf", Key = "key2.SLDPRT", MaterialHint = "6061 Alloy" },
                },
            };
            ev.Save(folder);
            Smc.Core.Events.EventConfig.Load(folder); // validates
            Console.WriteLine("Sample event written to " + folder);

            if (Smc.Core.Events.StationConfig.Load(AppFolder) == null)
            {
                var relative = folder.StartsWith(AppFolder, StringComparison.OrdinalIgnoreCase) ? folder.Substring(AppFolder.Length) : folder;
                new Smc.Core.Events.StationConfig { Event = relative }.Save(AppFolder); // ID: this PC's name
                Console.WriteLine("station.json created: this PC runs the sample event.");
            }
            return 0;
        }

        // Test hook: acts as a participant in the running SolidWorks.
        private static int Robot(string[] args)
        {
            var doc = Option(args, "--doc");
            if (args.Length < 2 || doc == null)
            {
                Usage();
                return 2;
            }
            using (var session = new SwSession())
            {
                var open = Option(args, "--open");
                var title = session.RobotModelAsync(args[1], Path.GetFullPath(doc), open != null ? Path.GetFullPath(open) : null).GetAwaiter().GetResult();
                Console.WriteLine("Robot modeled '" + args[1] + "' into " + title);
            }
            return 0;
        }

        // Grades one part against one key, like a station will after Submit.
        private static int Grade(string[] args)
        {
            var key = Option(args, "--key");
            var part = Option(args, "--part");
            if (key == null || part == null)
            {
                Usage();
                return 2;
            }
            key = Path.GetFullPath(key);
            part = Path.GetFullPath(part);
            var overlayDir = Option(args, "--overlay-dir");
            var options = new GradeOptions { RunOverlay = !Has(args, "--no-overlay") };
            if (overlayDir != null)
            {
                Directory.CreateDirectory(overlayDir);
                var stem = Path.Combine(Path.GetFullPath(overlayDir), "OVERLAY_" + Path.GetFileNameWithoutExtension(part));
                options.OverlayPartPath = stem + ".SLDPRT";
                options.OverlayImagePath = stem + ".png";
            }

            GradeReport report;
            using (var session = new SwSession())
            {
                try
                {
                    report = session.GradeFilesAsync(key, part, options).GetAwaiter().GetResult();
                }
                finally
                {
                    if (!Has(args, "--keep-open")) session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
                }
            }

            var v = report.Verdict;
            Console.WriteLine("Tier {0}{1}: {2}", v.Tier, v.NeedsReview ? " (needs review)" : "", v.Reason);
            Console.WriteLine("  mass   {0:F3} g vs key {1:F3} g ({2:0.####}%)", report.Part.MassG, report.Key.MassG, report.MassDevPct);
            Console.WriteLine("  volume {0:F3} mm3 vs key {1:F3} mm3 ({2:0.####}%)", report.Part.VolumeMm3, report.Key.VolumeMm3, report.VolumeDevPct);
            if (report.Overlay != null)
                Console.WriteLine("  overlap {0:0.###}% ({1}), missing {2:F1} mm3, extra {3:F1} mm3",
                    report.Overlay.OverlapPct, report.Overlay.Alignment, report.Overlay.MissingMm3, report.Overlay.ExtraMm3);
            foreach (var n in report.Notes) Console.WriteLine("  note: " + n);
            Console.WriteLine("  {0} ms (measure {1}, overlay {2})", report.TotalMs, report.MeasureMs, report.OverlayMs);
            WriteJson(Option(args, "--out"), report);
            return 0;
        }

        // Builds the M1 fixture parts if needed and grades each against the key.
        private static int TestGrading(string[] args)
        {
            if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            {
                Usage();
                return 2;
            }
            var folder = Path.GetFullPath(args[1]);
            FixtureRunReport report;
            using (var session = new SwSession())
            {
                try
                {
                    report = session.TestGradingAsync(folder, Has(args, "--rebuild"), !Has(args, "--no-overlay-files")).GetAwaiter().GetResult();
                }
                finally
                {
                    if (!Has(args, "--keep-open")) session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
                }
            }

            Console.WriteLine("{0}; fixtures in {1}", report.SolidWorks, report.Folder);
            Console.WriteLine("Key: {0:F3} g, {1:F3} mm3 (analytic {2:F3} mm3) {3}", report.KeyMassG, report.KeyVolumeMm3,
                report.ExpectedKeyVolumeMm3, report.KeyVolumeOk ? "OK" : "MISMATCH");
            foreach (var n in report.BuildNotes) Console.WriteLine("build note: " + n);
            Console.WriteLine("{0,-14} {1,4} {2,4} {3,9} {4,9} {5,8} {6,7}  {7}", "fixture", "want", "got", "error%", "overlap%", "ms", "result", "detail");
            foreach (var r in report.Results)
            {
                var g = r.Report;
                Console.WriteLine("{0,-14} {1,4} {2,4} {3,9} {4,9} {5,8} {6,7}  {7}",
                    r.Name, r.ExpectedTier, g != null ? g.Verdict.Tier.ToString() : "-",
                    g != null ? g.Verdict.ErrorPct.ToString("0.####") : "-",
                    g?.Overlay != null ? g.Overlay.OverlapPct.ToString("0.###") : "-",
                    g != null ? g.TotalMs.ToString() : "-",
                    r.Passed ? "PASS" : "FAIL",
                    r.Passed ? (g?.Overlay?.Alignment ?? "") : r.Problem);
            }
            Console.WriteLine("{0} in {1:F0} s.", report.Passed ? "Grading tests PASSED" : "Grading tests FAILED", report.TotalMs / 1000.0);
            WriteJson(Option(args, "--out"), report);
            return report.Passed ? 0 : 1;
        }

        // Connects (starting SolidWorks if needed), runs the smoke test, and
        // closes SolidWorks again if this run started it, unless --keep-open.
        private static int SpikeSolidWorks(string[] args)
        {
            var keepOpen = Has(args, "--keep-open");
            var outPath = Option(args, "--out");

            SmokeTestReport report;
            var closed = false;
            using (var session = new SwSession())
            {
                report = session.RunSmokeTestAsync(allowLaunch: true).GetAwaiter().GetResult();
                if (!keepOpen) closed = session.ExitIfLaunchedAsync().GetAwaiter().GetResult();
            }

            foreach (var s in report.Steps)
                Console.WriteLine("[{0}] {1} ({2} ms): {3}", s.Ok ? "PASS" : "FAIL", s.Name, s.Ms, s.Detail);
            Console.WriteLine(report.Passed ? "Smoke test PASSED." : "Smoke test FAILED.");
            if (closed) Console.WriteLine("Closed the SolidWorks instance this run started (process exited).");

            WriteJson(outPath, new { report.Passed, report.SolidWorks, report.Launched, ClosedAfter = closed, report.Steps });
            return report.Passed ? 0 : 1;
        }

        // Renders every page of a PDF to PNG through the same code the viewer uses.
        private static int SpikePdf(string[] args)
        {
            if (args.Length < 3)
            {
                Usage();
                return 2;
            }
            var input = args[1];
            var outDir = args[2];
            var width = int.TryParse(Option(args, "--width"), out var w) ? w : 1600;
            var outPath = Option(args, "--out");
            Directory.CreateDirectory(outDir);

            var clock = Stopwatch.StartNew();
            using (var drawing = PdfDrawing.LoadAsync(File.ReadAllBytes(input)).GetAwaiter().GetResult())
            {
                var loadMs = clock.ElapsedMilliseconds;
                var pages = new object[drawing.PageCount];
                for (var i = 0; i < drawing.PageCount; i++)
                {
                    clock.Restart();
                    var png = drawing.RenderPngAsync(i, width).GetAwaiter().GetResult();
                    var file = Path.Combine(outDir, Path.GetFileNameWithoutExtension(input) + "-p" + (i + 1) + ".png");
                    File.WriteAllBytes(file, png);
                    var (pw, ph) = drawing.PageSize(i);
                    var pixelWidth = png.Length >= 24 ? (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19] : 0;
                    if (pixelWidth != width)
                        throw new InvalidOperationException("Page " + (i + 1) + " rendered " + pixelWidth + " px wide, asked for " + width + ".");
                    pages[i] = new { Page = i + 1, WidthDip = pw, HeightDip = ph, PixelWidth = pixelWidth, File = file, Bytes = png.Length, Ms = clock.ElapsedMilliseconds };
                    Console.WriteLine("Page {0}: {1:F0} x {2:F0} DIP -> {3} px wide, {4} ({5} bytes, {6} ms)", i + 1, pw, ph, pixelWidth, file, png.Length, clock.ElapsedMilliseconds);
                }
                Console.WriteLine("Loaded in {0} ms, {1} page(s). PDF spike PASSED.", loadMs, drawing.PageCount);
                WriteJson(outPath, new { Passed = true, LoadMs = loadMs, drawing.PageCount, Pages = pages });
            }
            return 0;
        }

        private static bool Has(string[] args, string flag) =>
            Array.Exists(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        private static string? Option(string[] args, string name)
        {
            var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static void WriteJson(string? path, object value)
        {
            if (string.IsNullOrEmpty(path)) return;
            File.WriteAllText(path, JsonConvert.SerializeObject(value, Formatting.Indented));
        }
    }
}
