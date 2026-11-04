using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Smc.SolidWorks.Grading
{
    /// <summary>
    /// Boolean operations on temporary bodies, ported from the v7 macro
    /// (BoolOp, IntersectAll, IntersectByCuts, SubtractAll, XformCopies,
    /// DropSlivers). Every operation works on fresh copies: Operations2
    /// invalidates both inputs, and the originals are reused many times.
    /// </summary>
    internal sealed class BodyOps
    {
        // swBodyOperationError_e values the macro treats as "no overlap" / "nothing left"
        private const int ErrDisjoint = 5;
        private const int ErrEmpty = 6;
        private const int ErrNoIntersect = 1067;

        private readonly IMathUtility math;

        public BodyOps(ISldWorks app)
        {
            math = (IMathUtility)app.GetMathUtility();
        }

        /// <summary>Distinct failure codes seen (the macro's gBoolCodes).</summary>
        public HashSet<string> FailureCodes { get; } = new HashSet<string>();

        public enum Outcome { Done, NoOverlap, Failed }

        public List<Body2> Bool(Body2 target, Body2 tool, swBodyOperationType_e op, out Outcome outcome)
        {
            outcome = Outcome.Failed;
            try
            {
                var result = Run(target, tool, op, null, out var error);
                if (error != 0 && error != ErrDisjoint && error != ErrNoIntersect && error != ErrEmpty)
                {
                    // Faces that coincide exactly with the key's can leave a
                    // non-manifold result (code 547). Moving the tool one
                    // micron breaks the tie; DropSlivers removes the slivers.
                    for (var nudge = 1; nudge <= 2; nudge++)
                    {
                        result = Run(target, tool, op, Nudge(nudge), out error);
                        if (error == 0 || error == ErrDisjoint || error == ErrNoIntersect || error == ErrEmpty) break;
                    }
                }

                if (error == 0)
                {
                    outcome = Outcome.Done;
                }
                else if (error == ErrDisjoint || error == ErrNoIntersect)
                {
                    outcome = Outcome.NoOverlap;
                }
                else if (error == ErrEmpty)
                {
                    // Nothing left: an empty intersection, or a cut that removed everything.
                    outcome = op == swBodyOperationType_e.SWBODYCUT ? Outcome.Done : Outcome.NoOverlap;
                }
                else
                {
                    FailureCodes.Add(error.ToString());
                }
                return result;
            }
            catch (Exception ex)
            {
                FailureCodes.Add("exception " + ex.HResult);
                return new List<Body2>();
            }
        }

        private static List<Body2> Run(Body2 target, Body2 tool, swBodyOperationType_e op, MathTransform? toolMove, out int error)
        {
            var t1 = target.Copy() as Body2;
            var t2 = tool.Copy() as Body2;
            if (t1 == null || t2 == null) throw new GradingException("Body copy failed.");
            if (toolMove != null) t2.ApplyTransform(toolMove);
            var res = t1.Operations2((int)op, t2, out error);
            return res is object[] arr ? arr.OfType<Body2>().ToList() : new List<Body2>();
        }

        /// <summary>Fuses bodies that touch or overlap; disjoint bodies stay separate (macro UnionAll).</summary>
        public List<Body2> UnionAll(List<Body2> raw)
        {
            var output = new List<Body2>();
            foreach (var b in raw)
            {
                var merged = b;
                for (var j = 0; j < output.Count; j++)
                {
                    var res = Bool(output[j], merged, swBodyOperationType_e.SWBODYADD, out var outcome);
                    if (outcome == Outcome.Done && res.Count == 1)
                    {
                        merged = res[0];       // fused into one: drop the old piece and rescan
                        output.RemoveAt(j);
                        j = -1;
                    }
                }
                output.Add(merged);
            }
            return output;
        }

        public List<Body2> IntersectAll(IList<Body2> a, IList<Body2> b, ref int failures)
        {
            var output = new List<Body2>();
            foreach (var x in a)
            {
                foreach (var y in b)
                {
                    var res = Bool(x, y, swBodyOperationType_e.SWBODYINTERSECT, out var outcome);
                    if (outcome == Outcome.Done)
                    {
                        output.AddRange(res);
                    }
                    else if (outcome == Outcome.Failed)
                    {
                        // Parasolid sometimes refuses an intersect it will do as two cuts: a - (a - b)
                        if (!IntersectByCuts(x, y, output)) failures++;
                    }
                }
            }
            return output;
        }

        private bool IntersectByCuts(Body2 a, Body2 b, List<Body2> output)
        {
            var fails = 0;
            var rest = SubtractAll(new[] { a }, new[] { b }, ref fails);     // a - b
            if (fails > 0) return false;
            rest = SubtractAll(new[] { a }, rest, ref fails);                // a - (a - b)
            if (fails > 0) return false;
            output.AddRange(rest);
            return true;
        }

        /// <summary>Each body of <paramref name="a"/>, minus every body of <paramref name="b"/> in turn.</summary>
        public List<Body2> SubtractAll(IList<Body2> a, IList<Body2> b, ref int failures)
        {
            var output = new List<Body2>();
            foreach (var x in a)
            {
                var pieces = new List<Body2> { x };
                foreach (var y in b)
                {
                    var next = new List<Body2>();
                    foreach (var p in pieces)
                    {
                        var res = Bool(p, y, swBodyOperationType_e.SWBODYCUT, out var outcome);
                        if (outcome == Outcome.Done) next.AddRange(res);  // empty = cut away completely
                        else if (outcome == Outcome.NoOverlap) next.Add(p); // tool misses it: keep as is
                        else failures++;  // keeping the uncut piece would paint all of it as missing/extra
                    }
                    pieces = next;
                }
                output.AddRange(pieces);
            }
            return output;
        }

        /// <summary>Copies of the bodies moved by xf (rotation row-major [0..8], translation [9..11]).</summary>
        public List<Body2> TransformedCopies(IEnumerable<Body2> source, double[] xf)
        {
            var transform = MakeTransform(xf);
            var output = new List<Body2>();
            foreach (var b in source)
            {
                if (b.Copy() is Body2 copy)
                {
                    copy.ApplyTransform(transform);
                    output.Add(copy);
                }
            }
            return output;
        }

        // SolidWorks stores the rotation transposed: element 3*i+j of the
        // transform array is R(j, i) for a column-vector rotation R. Then the
        // translation, the scale, and three unused entries.
        private MathTransform MakeTransform(double[] xf)
        {
            var a = new double[16];
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                    a[3 * i + j] = xf[3 * j + i];
            a[9] = xf[9];
            a[10] = xf[10];
            a[11] = xf[11];
            a[12] = 1.0;
            return (MathTransform)math.CreateTransform(a);
        }

        // A sub-micron shift in one of two directions.
        private MathTransform Nudge(int which)
        {
            const double s = 0.0000006;
            var xf = new double[12];
            xf[0] = xf[4] = xf[8] = 1;
            if (which == 1) { xf[9] = s; xf[10] = s; xf[11] = s; }
            else { xf[9] = -s; xf[10] = s; xf[11] = -s; }
            return MakeTransform(xf);
        }

        public static double Volume(Body2 b)
        {
            try { return ((double[])b.GetMassProperties(1.0))[3]; }
            catch (Exception) { return 0; }
        }

        public static double VolumeOf(IEnumerable<Body2> bodies) => bodies.Sum(Volume);

        /// <summary>
        /// Booleans along coincident faces leave slivers: next to no volume,
        /// or a few microns thick (2 x volume / area). They only clutter results.
        /// </summary>
        public static List<Body2> DropSlivers(IEnumerable<Body2> bodies, double minVolume)
        {
            var output = new List<Body2>();
            foreach (var b in bodies)
            {
                double[] p;
                try { p = (double[])b.GetMassProperties(1.0); }
                catch (Exception) { continue; }
                if (p[3] < minVolume) continue;
                if (p[4] <= 0 || 2 * p[3] / p[4] >= 0.000005) output.Add(b);
            }
            return output;
        }
    }
}
