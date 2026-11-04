using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using Smc.Core.Geometry;

namespace Smc.SolidWorks.Grading
{
    public sealed class OverlayResult
    {
        public double OverlapPct { get; set; }
        public double CommonMm3 { get; set; }
        public double MissingMm3 { get; set; }
        public double ExtraMm3 { get; set; }
        public string Alignment { get; set; } = "";
        public int BooleanEvaluations { get; set; }
        public List<string> Notes { get; } = new List<string>();

        internal List<Body2> Common { get; set; } = new List<Body2>();
        internal List<Body2> Missing { get; set; } = new List<Body2>();
        internal List<Body2> Extra { get; set; } = new List<Body2>();
        internal List<Body2> AlignedPart { get; set; } = new List<Body2>();
    }

    /// <summary>
    /// The v7 macro's 3D overlay (OverlayOne): square the submission onto
    /// the key, then split the aligned pair into COMMON / MISSING (key only)
    /// / EXTRA (part only). The score for every placement is the key/part
    /// intersection volume, i.e. the most part material inside the key.
    /// </summary>
    internal static class Overlay
    {
        private const int MaxOrientationTries = 8;        // OVL_MAX_TRY
        private const double TensorTolerance = 0.05;       // OVL_TENSOR_TOL
        private const double RefineBelowPct = 97.0;        // OVL_REFINE_BELOW
        private const int RefineEvaluations = 36;          // OVL_REFINE_EVALS
        private const double FortyFivePenalty = 0.02;      // a square turn wins a tie

        private enum Anchor { Origin, CenterOfMass, BoxLow, BoxMid, BoxHigh, Fit }

        public static OverlayResult Run(PartGeometry key, PartGeometry part, BodyOps ops)
        {
            var rotations = SquareRotations.Candidates();
            var distance = rotations.Select((r, i) =>
                TensorDistance(r, part, key) + ExtentDistance(r, part, key) + (i >= SquareRotations.SquareCount ? FortyFivePenalty : 0)).ToArray();
            // Stable sort: on a tie the simpler turn (generated first) stays ahead.
            var order = Enumerable.Range(0, rotations.Count).OrderBy(i => distance[i]).ThenBy(i => i).ToArray();

            double vk = key.Volume, vs = part.Volume;
            var tieTolerance = 0.0001 * Math.Min(vk, vs);
            var evaluations = 0;

            double Score(int c, double[] t)
            {
                evaluations++;
                var fails = 0;
                var moved = ops.TransformedCopies(part.Bodies, Xf(rotations[c], t));
                return BodyOps.VolumeOf(ops.IntersectAll(key.Bodies, moved, ref fails));
            }

            bool NearlyIdentical(double common) =>
                vk + vs - common > 0 && common / (vk + vs - common) >= 0.9999;

            // 1. As modeled: no turn, origin on origin.
            var bestC = 0;
            var bestT = new double[3];
            var bestAnchor = new[] { Anchor.Origin, Anchor.Origin, Anchor.Origin };
            var bestScore = Score(0, bestT);

            // 2. Orientation: the best-ranked turns, centres of mass matched.
            if (!NearlyIdentical(bestScore))
            {
                var minDistance = distance[order[0]];
                var tried = 0;
                foreach (var c in order)
                {
                    if (tried >= MaxOrientationTries) break;
                    if (tried >= 4 && distance[c] > minDistance + TensorTolerance) break;
                    tried++;
                    var t = new double[3];
                    for (var ax = 0; ax < 3; ax++) t[ax] = AnchorShift(rotations[c], ax, Anchor.CenterOfMass, key, part);
                    var score = Score(c, t);
                    if (score > bestScore + tieTolerance)
                    {
                        bestScore = score;
                        bestC = c;
                        bestT = t;
                        bestAnchor = new[] { Anchor.CenterOfMass, Anchor.CenterOfMass, Anchor.CenterOfMass };
                        if (NearlyIdentical(bestScore)) break;
                    }
                }
            }

            // 3. Position, one axis at a time. Centres of mass only coincide
            // when the part is complete, so also try origin and the box ends.
            for (var sweep = 0; sweep < 2 && !NearlyIdentical(bestScore); sweep++)
            {
                var moved = false;
                for (var ax = 0; ax < 3; ax++)
                {
                    for (var a = Anchor.Origin; a <= Anchor.BoxHigh; a++)
                    {
                        if (a == bestAnchor[ax]) continue;
                        var t = (double[])bestT.Clone();
                        t[ax] = AnchorShift(rotations[bestC], ax, a, key, part);
                        if (Math.Abs(t[ax] - bestT[ax]) <= 1e-7) continue;
                        var score = Score(bestC, t);
                        if (score > bestScore + tieTolerance)
                        {
                            bestScore = score;
                            bestT = t;
                            bestAnchor[ax] = a;
                            moved = true;
                        }
                    }
                }
                if (!moved) break;
            }

            // 4. Fine position for parts that still overlap poorly: slide along
            // each axis in shrinking steps. Translation only; the turn stays square.
            if (100.0 * bestScore / (vk + vs - bestScore) < RefineBelowPct)
            {
                double span = 0;
                for (var ax = 0; ax < 3; ax++)
                {
                    var e = Unit(ax);
                    span = Math.Max(span, key.Reach(e[0], e[1], e[2]) + key.Reach(-e[0], -e[1], -e[2]));
                }
                var step = span / 8;
                var refineEvals = 0;
                while (step >= 0.0004 && refineEvals < RefineEvaluations)
                {
                    var moved = false;
                    for (var ax = 0; ax < 3 && refineEvals < RefineEvaluations; ax++)
                    {
                        for (var dir = -1; dir <= 1; dir += 2)
                        {
                            var t = (double[])bestT.Clone();
                            t[ax] += dir * step;
                            var score = Score(bestC, t);
                            refineEvals++;
                            if (score > bestScore + tieTolerance)
                            {
                                bestScore = score;
                                bestT = t;
                                bestAnchor[ax] = Anchor.Fit;
                                moved = true;
                                break;
                            }
                        }
                    }
                    if (!moved) step /= 3;
                }
            }

            // Split the winning placement into common / missing / extra.
            var result = new OverlayResult();
            ops.FailureCodes.Clear();
            var failures = 0;
            var aligned = ops.TransformedCopies(part.Bodies, Xf(rotations[bestC], bestT));
            var common = ops.IntersectAll(key.Bodies, aligned, ref failures);
            var missing = ops.SubtractAll(key.Bodies, aligned, ref failures);
            var extra = ops.SubtractAll(aligned, key.Bodies, ref failures);

            var minVolume = Math.Max(0.000001 * vk, 1e-11); // a millionth of the key, or 0.01 mm3
            common = BodyOps.DropSlivers(common, minVolume);
            missing = BodyOps.DropSlivers(missing, minVolume);
            extra = BodyOps.DropSlivers(extra, minVolume);
            double vc = BodyOps.VolumeOf(common), vm = BodyOps.VolumeOf(missing), ve = BodyOps.VolumeOf(extra);

            if (failures > 0)
            {
                var codes = ops.FailureCodes.Count > 0 ? string.Join(", ", ops.FailureCodes) : "unknown";
                result.Notes.Add(string.Format(CultureInfo.InvariantCulture,
                    "{0} boolean operation(s) failed (SolidWorks code {1}); some missing/extra regions not drawn", failures, codes));
                // The whole parts are known, so the numbers still come out right.
                vm = Math.Max(0, vk - vc);
                ve = Math.Max(0, vs - vc);
            }
            else if (Math.Abs(vc + vm - vk) > 0.005 * vk || Math.Abs(vc + ve - vs) > 0.005 * vs)
            {
                result.Notes.Add("overlay volumes do not reconcile with the part volumes; check the overlay part");
            }

            const double m3ToMm3 = 1e9;
            result.OverlapPct = vc + vm + ve > 0 ? 100.0 * vc / (vc + vm + ve) : 0;
            result.CommonMm3 = vc * m3ToMm3;
            result.MissingMm3 = vm * m3ToMm3;
            result.ExtraMm3 = ve * m3ToMm3;
            result.Alignment = AlignmentText(rotations[bestC], bestC, bestAnchor);
            result.BooleanEvaluations = evaluations;
            result.Common = common;
            result.Missing = missing;
            result.Extra = extra;
            result.AlignedPart = aligned;
            return result;
        }

        private static double[] Xf(double[] r, double[] t)
        {
            var xf = new double[12];
            Array.Copy(r, xf, 9);
            xf[9] = t[0];
            xf[10] = t[1];
            xf[11] = t[2];
            return xf;
        }

        private static double[] Unit(int ax) => new[] { ax == 0 ? 1.0 : 0, ax == 1 ? 1.0 : 0, ax == 2 ? 1.0 : 0 };

        // || R Cs R^T - Ck || / || Ck ||: 0 when the turned part spreads its volume exactly like the key.
        private static double TensorDistance(double[] r, PartGeometry part, PartGeometry key)
        {
            double num = 0, den = 0;
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                {
                    double m = 0;
                    for (var a = 0; a < 3; a++)
                        for (var b = 0; b < 3; b++)
                            m += r[3 * i + a] * part.Cov[a, b] * r[3 * j + b];
                    m -= key.Cov[i, j];
                    num += m * m;
                    den += key.Cov[i, j] * key.Cov[i, j];
                }
            return den <= 0 ? 1e30 : Math.Sqrt(num / den);
        }

        // Bounding-box mismatch in the candidate frame, relative to the key's size.
        // Inertia can't tell 0 from 45 degrees on a near-square part; the box can.
        private static double ExtentDistance(double[] r, PartGeometry part, PartGeometry key)
        {
            double num = 0, den = 0;
            for (var ax = 0; ax < 3; ax++)
            {
                var e = Unit(ax);
                double rx = r[3 * ax], ry = r[3 * ax + 1], rz = r[3 * ax + 2];
                var ke = key.Reach(e[0], e[1], e[2]) + key.Reach(-e[0], -e[1], -e[2]);
                var se = part.Reach(rx, ry, rz) + part.Reach(-rx, -ry, -rz);
                num += Math.Abs(se - ke);
                den += ke;
            }
            return den <= 0 ? 0 : num / den;
        }

        // Translation along key axis ax that lines the turned part up with the key by one reference.
        private static double AnchorShift(double[] r, int ax, Anchor anchor, PartGeometry key, PartGeometry part)
        {
            // Row ax of R: the part direction that ends up along key axis ax.
            double rx = r[3 * ax], ry = r[3 * ax + 1], rz = r[3 * ax + 2];
            switch (anchor)
            {
                case Anchor.Origin:
                    return 0;
                case Anchor.CenterOfMass:
                    return key.Com[ax] - (rx * part.Com[0] + ry * part.Com[1] + rz * part.Com[2]);
            }
            var e = Unit(ax);
            var kHi = key.Reach(e[0], e[1], e[2]);
            var kLo = -key.Reach(-e[0], -e[1], -e[2]);
            var sHi = part.Reach(rx, ry, rz);
            var sLo = -part.Reach(-rx, -ry, -rz);
            switch (anchor)
            {
                case Anchor.BoxLow: return kLo - sLo;
                case Anchor.BoxHigh: return kHi - sHi;
                default: return ((kLo + kHi) - (sLo + sHi)) / 2;
            }
        }

        private static string AlignmentText(double[] r, int c, Anchor[] anchors)
        {
            if (c == 0 && anchors.All(a => a == Anchor.Origin)) return "as modeled (origin to origin)";
            var position = anchors[0] == anchors[1] && anchors[1] == anchors[2]
                ? "aligned by " + Word(anchors[0])
                : "aligned X: " + Word(anchors[0]) + ", Y: " + Word(anchors[1]) + ", Z: " + Word(anchors[2]);
            return SquareRotations.Describe(r) + "; " + position;
        }

        private static string Word(Anchor a)
        {
            switch (a)
            {
                case Anchor.Origin: return "origin";
                case Anchor.CenterOfMass: return "center of mass";
                case Anchor.BoxLow: return "box low end";
                case Anchor.BoxMid: return "box center";
                case Anchor.BoxHigh: return "box high end";
                default: return "best fit";
            }
        }
    }
}
