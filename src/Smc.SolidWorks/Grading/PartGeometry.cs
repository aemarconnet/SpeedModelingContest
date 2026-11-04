using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks.Grading
{
    /// <summary>
    /// One part's solid geometry as in-memory temporary body copies, with
    /// volume, centre of mass and second moment of volume at density 1, so
    /// purely geometric (the macro's GeomInfo). SI units: m, m3.
    /// </summary>
    internal sealed class PartGeometry
    {
        private readonly Dictionary<string, double> reachCache = new Dictionary<string, double>();

        public PartGeometry(List<Body2> bodies)
        {
            Bodies = bodies;
            ComputeProperties();
        }

        public List<Body2> Bodies { get; }
        public double Volume { get; private set; }
        public double[] Com { get; } = new double[3];
        public double[,] Cov { get; } = new double[3, 3];

        /// <summary>
        /// How far the part reaches along a unit direction (the support
        /// function): gives the bounding box in any candidate frame without
        /// moving a body. Cached per direction.
        /// </summary>
        public double Reach(double dx, double dy, double dz)
        {
            var key = string.Format(CultureInfo.InvariantCulture, "{0:0.0000},{1:0.0000},{2:0.0000}", dx, dy, dz);
            if (reachCache.TryGetValue(key, out var cached)) return cached;
            var best = double.NegativeInfinity;
            foreach (var b in Bodies)
            {
                try
                {
                    if (b.GetExtremePoint(dx, dy, dz, out var x, out var y, out var z))
                        best = Math.Max(best, x * dx + y * dy + z * dz);
                }
                catch (Exception)
                {
                    // ignore a body that can't answer; others still count
                }
            }
            if (double.IsNegativeInfinity(best)) best = 0;
            reachCache[key] = best;
            return best;
        }

        // Volume, COM and second moments combined over all bodies with the
        // parallel-axis theorem. GetMassProperties returns
        // [cx cy cz vol area mass Ixx Iyy Izz Ixy Izx Iyz] about each body's
        // own centre of mass, products of inertia as +integral(xy).
        private void ComputeProperties()
        {
            var props = Bodies.Select(b => (double[])b.GetMassProperties(1.0)).ToList();
            Volume = props.Sum(p => p[3]);
            if (Volume <= 0) throw new GradingException("The part has no volume.");
            for (var a = 0; a < 3; a++) Com[a] = props.Sum(p => p[3] * p[a]) / Volume;

            foreach (var p in props)
            {
                double v = p[3], ixx = p[6], iyy = p[7], izz = p[8];
                Cov[0, 0] += (iyy + izz - ixx) / 2;
                Cov[1, 1] += (ixx + izz - iyy) / 2;
                Cov[2, 2] += (ixx + iyy - izz) / 2;
                Cov[0, 1] += p[9]; Cov[1, 0] += p[9];
                Cov[0, 2] += p[10]; Cov[2, 0] += p[10];
                Cov[1, 2] += p[11]; Cov[2, 1] += p[11];
                var d = new[] { p[0] - Com[0], p[1] - Com[1], p[2] - Com[2] };
                for (var a = 0; a < 3; a++)
                    for (var c = 0; c < 3; c++)
                        Cov[a, c] += v * d[a] * d[c];
            }
        }
    }

    /// <summary>A grading failure with a message for staff.</summary>
    public sealed class GradingException : Exception
    {
        public GradingException(string message, Exception? inner = null) : base(message, inner) { }
    }

    internal static class GeometryLoader
    {
        /// <summary>Copies an open part's solid bodies and fuses overlapping ones (macro LoadGeom).</summary>
        public static PartGeometry FromDocument(ModelDoc2 doc, BodyOps ops)
        {
            var part = doc as PartDoc ?? throw new GradingException("Not a part document.");
            var raw = new List<Body2>();
            if (part.GetBodies2((int)swBodyType_e.swSolidBody, false) is object[] bodies)
            {
                foreach (Body2 b in bodies)
                {
                    if (b?.Copy() is Body2 copy) raw.Add(copy);
                }
            }
            if (raw.Count == 0) throw new GradingException("The part has no solid body.");
            return new PartGeometry(ops.UnionAll(raw));
        }
    }
}
