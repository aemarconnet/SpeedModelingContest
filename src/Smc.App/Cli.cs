using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Smc.App.Drawings;
using Smc.Core;
using Smc.SolidWorks;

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
