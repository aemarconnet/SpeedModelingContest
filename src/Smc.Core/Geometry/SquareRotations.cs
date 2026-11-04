using System;
using System.Collections.Generic;
using System.Globalization;

namespace Smc.Core.Geometry
{
    /// <summary>
    /// Candidate rotations for squaring a submission onto its key, ported from
    /// the v7 macro's BuildCandidates. Students model square to the planes, so
    /// only the 24 square turns (another sketch plane, flipped end for end)
    /// and each of those turned 45 degrees about a key axis are tried; never
    /// best-fit angles, which tilt a part with mistakes a few degrees.
    /// </summary>
    /// <remarks>
    /// A rotation R is a row-major double[9] in column-vector form, mapping
    /// part coordinates to key coordinates: key = R * part. Row i of R is the
    /// part direction that ends up along key axis i.
    /// </remarks>
    public static class SquareRotations
    {
        public const int SquareCount = 24;

        /// <summary>The 24 square turns first (index 0 = identity), then the unique 45-degree variants.</summary>
        public static List<double[]> Candidates(bool include45 = true)
        {
            var list = new List<double[]>();
            int[][] perm = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
            int[] parity = { 1, -1, -1, 1, 1, -1 };

            // Signed permutation matrices with determinant +1.
            for (var p = 0; p < 6; p++)
            {
                for (var mask = 0; mask < 8; mask++)
                {
                    var s = new[] { (mask & 1) != 0 ? -1 : 1, (mask & 2) != 0 ? -1 : 1, (mask & 4) != 0 ? -1 : 1 };
                    if (parity[p] * s[0] * s[1] * s[2] != 1) continue;
                    var r = new double[9];
                    for (var i = 0; i < 3; i++) r[3 * i + perm[p][i]] = s[i];
                    list.Add(r);
                }
            }
            if (!include45) return list;

            var h = Math.Sqrt(0.5);
            for (var c0 = 0; c0 < SquareCount; c0++)
            {
                for (var ax = 0; ax < 3; ax++)
                {
                    for (var turn = -1; turn <= 1; turn += 2)
                    {
                        var r45 = new double[9];
                        r45[4 * ax] = 1;
                        switch (ax)
                        {
                            case 0: r45[4] = h; r45[5] = -turn * h; r45[7] = turn * h; r45[8] = h; break;
                            case 1: r45[0] = h; r45[2] = turn * h; r45[6] = -turn * h; r45[8] = h; break;
                            default: r45[0] = h; r45[1] = -turn * h; r45[3] = turn * h; r45[4] = h; break;
                        }
                        var m = Multiply(r45, list[c0]);
                        if (!Contains(list, m)) list.Add(m);
                    }
                }
            }
            return list;
        }

        public static double[] Multiply(double[] a, double[] b)
        {
            var m = new double[9];
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                {
                    double acc = 0;
                    for (var l = 0; l < 3; l++) acc += a[3 * i + l] * b[3 * l + j];
                    m[3 * i + j] = acc;
                }
            return m;
        }

        private static bool Contains(List<double[]> list, double[] m)
        {
            foreach (var r in list)
            {
                var same = true;
                for (var i = 0; i < 9 && same; i++) same = Math.Abs(r[i] - m[i]) <= 1e-6;
                if (same) return true;
            }
            return false;
        }

        /// <summary>
        /// "no rotation", "rotated 90 deg about Z", "rotated 45 deg about (0.71, 0.71, 0.00)"...
        /// Ported from the macro's RotationText.
        /// </summary>
        public static string Describe(double[] r)
        {
            var cosA = (r[0] + r[4] + r[8] - 1) / 2;
            var ang = Math.Acos(Math.Max(-1, Math.Min(1, cosA))) * 180.0 / Math.PI;
            if (ang < 0.05) return "no rotation";

            var ax = new double[3];
            if (ang > 179.9)
            {
                // Half turn: axis from the diagonal, signs from the off-diagonal.
                for (var i = 0; i < 3; i++) ax[i] = Math.Sqrt(Math.Max(0, (r[4 * i] + 1) / 2));
                var k = 0;
                for (var i = 1; i < 3; i++) if (ax[i] > ax[k]) k = i;
                for (var i = 0; i < 3; i++) if (i != k && r[3 * k + i] < 0) ax[i] = -ax[i];
            }
            else
            {
                ax[0] = r[7] - r[5];
                ax[1] = r[2] - r[6];
                ax[2] = r[3] - r[1];
            }

            var norm = Math.Sqrt(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2]);
            if (norm > 0) for (var i = 0; i < 3; i++) ax[i] /= norm;

            var name = "";
            for (var i = 0; i < 3; i++)
            {
                if (Math.Abs(ax[i]) > 0.999)
                {
                    name = "XYZ".Substring(i, 1);
                    if (ax[i] < 0) ang = -ang;
                }
            }
            var inv = CultureInfo.InvariantCulture;
            if (name.Length == 0)
                name = string.Format(inv, "({0:0.00}, {1:0.00}, {2:0.00})", ax[0], ax[1], ax[2]);
            return Math.Abs(ang - Math.Round(ang)) < 0.05
                ? string.Format(inv, "rotated {0:0} deg about {1}", Math.Round(ang), name)
                : string.Format(inv, "rotated {0:0.0} deg about {1}", ang, name);
        }
    }
}
