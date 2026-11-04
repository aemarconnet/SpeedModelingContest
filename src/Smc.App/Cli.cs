using System;
using System.Diagnostics;
using System.IO;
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
