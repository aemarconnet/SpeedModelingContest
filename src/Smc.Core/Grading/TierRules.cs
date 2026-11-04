using System;
using System.Globalization;

namespace Smc.Core.Grading
{
    /// <summary>Per-event tier thresholds (DESIGN.md 4.1, 7.2). Defaults agreed 2026-11-04.</summary>
    public sealed class TierThresholds
    {
        /// <summary>Tier 1: worst of mass/volume deviation at or below this (%).</summary>
        public double T1ErrPct { get; set; } = 0.01;

        /// <summary>Tier 1: shape overlap at or above this (%). From v7 OVL_OK_PCT.</summary>
        public double T1OverlapPct { get; set; } = 99.5;

        /// <summary>Tier 2: worst of mass/volume deviation at or below this (%).</summary>
        public double T2ErrPct { get; set; } = 1.0;

        /// <summary>Tier 2: shape overlap at or above this (%). From v7 OVL_CHECK_PCT.</summary>
        public double T2OverlapPct { get; set; } = 97.0;
    }

    /// <summary>The graded outcome of one stage (DESIGN.md 7.1-7.2).</summary>
    public sealed class StageVerdict
    {
        public int Tier { get; set; }

        /// <summary>E = max(mass dev %, volume dev %).</summary>
        public double ErrorPct { get; set; }

        /// <summary>A = max(mass dev %, volume dev %, 100 - overlap %); lower is better. Sorts Tier 3.</summary>
        public double Tier3Score { get; set; }

        /// <summary>True when the overlap couldn't be measured, so Tier 1/2 is provisional.</summary>
        public bool NeedsReview { get; set; }

        /// <summary>Why the stage landed in this tier, in plain words.</summary>
        public string Reason { get; set; } = "";
    }

    public static class TierRules
    {
        /// <summary>|value - reference| / |reference| as a percentage, as in the v7 macro's PctDev.</summary>
        public static double PctDev(double value, double reference)
        {
            if (reference == 0) return value == 0 ? 0 : 100;
            return Math.Abs(value - reference) / Math.Abs(reference) * 100.0;
        }

        /// <param name="overlapPct">Shape overlap %, or null if the overlay couldn't be computed.</param>
        public static StageVerdict Evaluate(double massDevPct, double volDevPct, double? overlapPct, TierThresholds t)
        {
            if (t == null) throw new ArgumentNullException(nameof(t));
            var e = Math.Max(massDevPct, volDevPct);
            var verdict = new StageVerdict
            {
                ErrorPct = e,
                Tier3Score = overlapPct.HasValue ? Math.Max(e, 100.0 - overlapPct.Value) : e,
            };

            var err = Pct(e);
            if (!overlapPct.HasValue)
            {
                verdict.Tier = e <= t.T1ErrPct ? 1 : e <= t.T2ErrPct ? 2 : 3;
                verdict.NeedsReview = verdict.Tier < 3;
                verdict.Reason = "error " + err + "; shape overlap unavailable"
                    + (verdict.NeedsReview ? ", so the tier needs review" : "");
                return verdict;
            }

            var o = overlapPct.Value;
            var ovl = Pct(o);
            if (e <= t.T1ErrPct && o >= t.T1OverlapPct)
            {
                verdict.Tier = 1;
                verdict.Reason = "error " + err + ", overlap " + ovl;
            }
            else if (e <= t.T2ErrPct && o >= t.T2OverlapPct)
            {
                verdict.Tier = 2;
                verdict.Reason = "error " + err + ", overlap " + ovl
                    + (e > t.T1ErrPct ? " (error above " + Pct(t.T1ErrPct) + ")" : " (overlap below " + Pct(t.T1OverlapPct) + ")");
            }
            else
            {
                verdict.Tier = 3;
                verdict.Reason = e > t.T2ErrPct
                    ? "error " + err + " is above " + Pct(t.T2ErrPct)
                    : "shape overlap " + ovl + " is below " + Pct(t.T2OverlapPct) + " (error only " + err + ")";
            }
            return verdict;
        }

        private static string Pct(double v) =>
            (Math.Abs(v) < 0.1 ? v.ToString("0.####", CultureInfo.InvariantCulture)
                               : v.ToString("0.##", CultureInfo.InvariantCulture)) + "%";
    }
}
