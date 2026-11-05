using System;
using System.Collections.Generic;
using System.Linq;

namespace Smc.Core.Attempts
{
    /// <summary>Turns graded stages into the attempt's final result (DESIGN.md 7.3).</summary>
    public static class AttemptScoring
    {
        /// <summary>Tier 3 score for an attempt that ran out of time before reaching a later stage.</summary>
        public const double NotReachedScore = 100.0;

        /// <summary>True when the attempt should go on to the next stage.</summary>
        public static bool ShouldContinue(IList<StageRecord> stages, int stageCount) =>
            stages.Count > 0 && stages.Count < stageCount && stages[stages.Count - 1].Passed;

        public static AttemptFinal Finalize(IList<StageRecord> stages, int stageCount)
        {
            if (stages.Count == 0) throw new ArgumentException("No graded stages.", nameof(stages));
            var last = stages[stages.Count - 1];
            var passed = 0;
            foreach (var s in stages)
            {
                if (!s.Passed) break;
                passed++;
            }

            var final = new AttemptFinal
            {
                TotalMs = stages.Sum(s => s.ElapsedMs),
                ErrorPct = last.ErrorPct,
                StagesPassed = passed,
            };

            var complete = stages.Count >= stageCount;
            if (complete && last.Passed)
            {
                final.Tier = last.Tier;
                final.Tier3Score = last.Tier3Score;
            }
            else
            {
                // A failed stage ends the attempt in Tier 3 on that stage's score. Passing the last
                // graded stage but never reaching the next (time ran out) scores as not reached.
                final.Tier = 3;
                final.Tier3Score = last.Passed ? NotReachedScore : last.Tier3Score;
            }
            return final;
        }
    }
}
