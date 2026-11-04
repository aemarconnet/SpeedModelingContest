using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks
{
    public sealed class SmokeStep
    {
        public string Name { get; set; } = "";
        public bool Ok { get; set; }
        public long Ms { get; set; }
        public string Detail { get; set; } = "";
    }

    public sealed class SmokeTestReport
    {
        public string SolidWorks { get; set; } = "";
        public bool Launched { get; set; }
        public List<SmokeStep> Steps { get; } = new List<SmokeStep>();
        public bool Passed => Steps.Count > 0 && Steps.All(s => s.Ok);
    }

    /// <summary>
    /// M0 spike: proves the worker-thread COM model and the API calls the
    /// grading engine depends on (DESIGN.md 16.3). Temporary-body booleans on
    /// two offset cubes must give exact, known volumes.
    /// </summary>
    internal static class SmokeTest
    {
        private const double M3ToMm3 = 1e9;

        public static void Run(SwConnection c, SmokeTestReport r)
        {
            r.SolidWorks = c.Revision?.ToString() ?? c.RevisionText;
            r.Launched = c.Launched;

            var template = "";
            ModelDoc2? doc = null;

            Step(r, "Worker thread", () =>
                Thread.CurrentThread.Name + ", apartment " + Thread.CurrentThread.GetApartmentState());

            Step(r, "Default part template", () =>
            {
                template = c.App.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart) ?? "";
                if (template.Length == 0) throw new InvalidOperationException("No default part template is set in SolidWorks.");
                if (!File.Exists(template)) throw new FileNotFoundException("Default part template is missing.", template);
                return template;
            });

            if (template.Length > 0 && File.Exists(template))
            {
                Step(r, "New part document", () =>
                {
                    doc = c.App.NewDocument(template, 0, 0, 0) as ModelDoc2
                        ?? throw new InvalidOperationException("NewDocument returned nothing.");
                    return doc.GetTitle();
                });
            }

            Step(r, "Temporary-body booleans", () => BooleanCheck(c.App));

            if (doc != null)
            {
                var title = doc.GetTitle();
                Step(r, "Close part", () =>
                {
                    c.App.CloseDoc(title);
                    return title + " closed without saving";
                });
            }
        }

        private static void Step(SmokeTestReport r, string name, Func<string> action)
        {
            var clock = Stopwatch.StartNew();
            var step = new SmokeStep { Name = name };
            try
            {
                step.Detail = action();
                step.Ok = true;
            }
            catch (Exception ex)
            {
                step.Detail = ex.GetType().Name + ": " + ex.Message;
            }
            step.Ms = clock.ElapsedMilliseconds;
            r.Steps.Add(step);
        }

        // Two 50 mm cubes, the second shifted 10 mm along X:
        //   cube 125000, intersect 100000, union 150000, cut 25000 mm3.
        private static string BooleanCheck(ISldWorks app)
        {
            var modeler = (IModeler)app.GetModeler();
            const double size = 0.05;
            var a = Box(modeler, 0.0, size);
            var b = Box(modeler, 0.01, size);

            var cube = Volume(a) * M3ToMm3;
            var common = Op(a, b, swBodyOperationType_e.SWBODYINTERSECT);
            var union = Op(a, b, swBodyOperationType_e.SWBODYADD);
            var cut = Op(a, b, swBodyOperationType_e.SWBODYCUT);

            Expect("cube", cube, 125000);
            Expect("intersect", common, 100000);
            Expect("union", union, 150000);
            Expect("cut", cut, 25000);

            return string.Format(CultureInfo.InvariantCulture,
                "cube {0:F3}, intersect {1:F3}, union {2:F3}, cut {3:F3} mm3 (all exact)", cube, common, union, cut);
        }

        private static Body2 Box(IModeler modeler, double x, double size) =>
            modeler.CreateBodyFromBox3(new[] { x, 0, 0, 0, 0, 1, size, size, size })
            ?? throw new InvalidOperationException("CreateBodyFromBox3 returned nothing.");

        // Operations2 invalidates both inputs, so it always works on copies.
        private static double Op(Body2 target, Body2 tool, swBodyOperationType_e op)
        {
            var t = (Body2)target.Copy();
            var u = (Body2)tool.Copy();
            var result = t.Operations2((int)op, u, out var error);
            if (error != 0) throw new InvalidOperationException(op + " failed with SolidWorks error " + error);
            var bodies = result as object[] ?? Array.Empty<object>();
            return bodies.Cast<Body2>().Sum(Volume) * M3ToMm3;
        }

        // GetMassProperties(density) returns [cx cy cz volume area mass ...].
        private static double Volume(Body2 body) => ((double[])body.GetMassProperties(1.0))[3];

        private static void Expect(string what, double actual, double expected)
        {
            if (Math.Abs(actual - expected) > 1e-6 * expected)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "{0} volume {1:F3} mm3, expected {2:F0}", what, actual, expected));
            }
        }
    }
}
