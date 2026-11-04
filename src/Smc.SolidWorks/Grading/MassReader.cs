using System;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace Smc.SolidWorks.Grading
{
    /// <summary>Mass properties of one part, in grams and mm.</summary>
    public sealed class PartMeasure
    {
        public double MassG { get; set; }
        public double VolumeMm3 { get; set; }
        public string Material { get; set; } = "";

        /// <summary>Radii of gyration (mm), ascending: size and proportion, independent of material.</summary>
        public double[] GyrationMm { get; set; } = new double[3];
    }

    internal static class MassReader
    {
        /// <summary>Rebuilds and reads mass properties in system units, so the document's units don't matter.</summary>
        public static PartMeasure Read(ModelDoc2 doc)
        {
            doc.ForceRebuild3(false);
            var mp = doc.Extension.CreateMassProperty() ?? throw new GradingException("SolidWorks returned no mass properties.");
            mp.UseSystemUnits = true;
            var measure = new PartMeasure
            {
                MassG = mp.Mass * 1000.0,
                VolumeMm3 = mp.Volume * 1e9,
            };
            if (mp.PrincipleMomentsOfInertia is double[] pm && pm.Length >= 3 && mp.Mass > 0)
            {
                measure.GyrationMm = pm.Take(3).Select(i => Math.Sqrt(Math.Max(0, i / mp.Mass)) * 1000.0).OrderBy(g => g).ToArray();
            }
            if (doc is PartDoc part)
            {
                measure.Material = part.GetMaterialPropertyName2("", out _) ?? "";
            }
            return measure;
        }

        /// <summary>
        /// Uniform part/key size ratio from the radii of gyration, or 0 when the
        /// part is about the right size or not simply a scaled copy (macro ScaleFactor).
        /// </summary>
        public static double ScaleFactor(PartMeasure part, PartMeasure key)
        {
            var r = new double[3];
            for (var j = 0; j < 3; j++)
            {
                if (part.GyrationMm[j] <= 0 || key.GyrationMm[j] <= 0) return 0;
                r[j] = part.GyrationMm[j] / key.GyrationMm[j];
            }
            var avg = r.Average();
            if (avg < 1.5 && avg > 1 / 1.5) return 0;
            return r.All(x => Math.Abs(x - avg) <= 0.1 * avg) ? avg : 0;
        }
    }
}
