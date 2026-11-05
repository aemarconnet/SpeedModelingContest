using System;
using System.Collections.Generic;
using System.Linq;
using Smc.Core.Attempts;

namespace Smc.Core.Ranking
{
    /// <summary>One public leaderboard row: no contact details (DESIGN.md 9, 12).</summary>
    public sealed class LeaderboardRow
    {
        public string AttemptId { get; set; } = "";
        public int Rank { get; set; }
        public int Tier { get; set; }
        public int TierRank { get; set; }
        public string Name { get; set; } = "";
        public string Company { get; set; } = "";
        public long TotalMs { get; set; }
        public double ErrorPct { get; set; }
        public double Tier3Score { get; set; }
        public int StagesPassed { get; set; }
        public DateTime FinishedUtc { get; set; }
    }

    /// <summary>The ranking function (DESIGN.md 7.4). Pure: recomputed from all attempts on every change.</summary>
    public static class Leaderboard
    {
        /// <summary>Only graded attempts rank; voided, DQ'd, aborted and pending ones don't.</summary>
        public static bool IsRanked(Attempt a) => a.Status == AttemptStatus.Graded && a.Final != null;

        public static List<LeaderboardRow> Rank(IEnumerable<Attempt> attempts) => Merge(attempts.Where(IsRanked).Select(ToRow));

        /// <summary>A ranked attempt's public row (rank not yet set).</summary>
        public static LeaderboardRow ToRow(Attempt a) => new LeaderboardRow
        {
            AttemptId = a.AttemptId,
            Tier = a.Final!.Tier,
            Name = a.Entrant.Name,
            Company = a.Entrant.Company,
            TotalMs = a.Final.TotalMs,
            ErrorPct = a.Final.ErrorPct,
            Tier3Score = a.Final.Tier3Score,
            StagesPassed = a.Final.StagesPassed,
            FinishedUtc = a.FinishedUtc ?? a.StartedUtc,
        };

        /// <summary>
        /// Ranks rows from several sources (a station's own results and the host's snapshot,
        /// DESIGN.md 10): one row per attempt, the first one given wins, ranks set afresh.
        /// </summary>
        public static List<LeaderboardRow> Merge(IEnumerable<LeaderboardRow> rows)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = rows.Where(r => seen.Add(r.AttemptId)).Select(Copy).ToList();
            list.Sort(Compare);
            var tierRank = new Dictionary<int, int>();
            for (var i = 0; i < list.Count; i++)
            {
                list[i].Rank = i + 1;
                tierRank[list[i].Tier] = tierRank.TryGetValue(list[i].Tier, out var n) ? n + 1 : 1;
                list[i].TierRank = tierRank[list[i].Tier];
            }
            return list;
        }

        private static LeaderboardRow Copy(LeaderboardRow r) => new LeaderboardRow
        {
            AttemptId = r.AttemptId,
            Tier = r.Tier,
            Name = r.Name,
            Company = r.Company,
            TotalMs = r.TotalMs,
            ErrorPct = r.ErrorPct,
            Tier3Score = r.Tier3Score,
            StagesPassed = r.StagesPassed,
            FinishedUtc = r.FinishedUtc,
        };

        // Tier first. Tiers 1-2: time. Tier 3: stages passed (more first, Q1), then
        // accuracy score, then time. Last resort: who finished first.
        private static int Compare(LeaderboardRow a, LeaderboardRow b)
        {
            var c = a.Tier.CompareTo(b.Tier);
            if (c != 0) return c;
            if (a.Tier == 3)
            {
                c = b.StagesPassed.CompareTo(a.StagesPassed);
                if (c != 0) return c;
                c = a.Tier3Score.CompareTo(b.Tier3Score);
                if (c != 0) return c;
            }
            c = a.TotalMs.CompareTo(b.TotalMs);
            if (c != 0) return c;
            c = a.FinishedUtc.CompareTo(b.FinishedUtc);
            return c != 0 ? c : string.CompareOrdinal(a.AttemptId, b.AttemptId);
        }
    }
}
