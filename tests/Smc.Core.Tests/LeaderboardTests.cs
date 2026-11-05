using System;
using System.Linq;
using Smc.Core.Attempts;
using Smc.Core.Ranking;
using Xunit;

namespace Smc.Core.Tests
{
    public class LeaderboardTests
    {
        private static Attempt A(string name, int tier, long ms, double score = 0, int passed = 1,
            AttemptStatus status = AttemptStatus.Graded, int finishedMinute = 0) => new Attempt
        {
            AttemptId = name,
            Entrant = new Entrant { Name = name, Company = name + " Inc", Contact = name + "@x.com" },
            Status = status,
            FinishedUtc = new DateTime(2026, 11, 20, 10, finishedMinute, 0, DateTimeKind.Utc),
            Final = new AttemptFinal { Tier = tier, TotalMs = ms, Tier3Score = score, StagesPassed = passed },
        };

        [Fact]
        public void TiersFirstThenTimeForTiers1And2()
        {
            var rows = Leaderboard.Rank(new[]
            {
                A("slow1", 1, 900), A("fast2", 2, 100), A("fast1", 1, 500), A("mid2", 2, 300),
            });
            Assert.Equal(new[] { "fast1", "slow1", "fast2", "mid2" }, rows.Select(r => r.Name));
            Assert.Equal(new[] { 1, 2, 3, 4 }, rows.Select(r => r.Rank));
            Assert.Equal(new[] { 1, 2, 1, 2 }, rows.Select(r => r.TierRank));
        }

        [Fact]
        public void Tier3SortsByStagesPassedThenAccuracyThenTime()
        {
            var rows = Leaderboard.Rank(new[]
            {
                A("p0-close", 3, 100, score: 1.1, passed: 0),
                A("p1-far", 3, 900, score: 9.0, passed: 1),
                A("p1-near-slow", 3, 800, score: 2.0, passed: 1),
                A("p1-near-fast", 3, 200, score: 2.0, passed: 1),
            });
            Assert.Equal(new[] { "p1-near-fast", "p1-near-slow", "p1-far", "p0-close" }, rows.Select(r => r.Name));
        }

        [Theory]
        [InlineData(AttemptStatus.DQIntegrity)]
        [InlineData(AttemptStatus.Voided)]
        [InlineData(AttemptStatus.Aborted)]
        [InlineData(AttemptStatus.NeedsReview)]
        [InlineData(AttemptStatus.InProgress)]
        public void OnlyGradedAttemptsRank(AttemptStatus status)
        {
            var rows = Leaderboard.Rank(new[] { A("ok", 1, 100), A("hidden", 1, 50, status: status) });
            Assert.Equal(new[] { "ok" }, rows.Select(r => r.Name));
        }

        [Fact]
        public void EqualTimesBreakByWhoFinishedFirst()
        {
            var rows = Leaderboard.Rank(new[] { A("later", 1, 500, finishedMinute: 30), A("earlier", 1, 500, finishedMinute: 5) });
            Assert.Equal("earlier", rows[0].Name);
        }

        [Fact]
        public void RowsCarryNoContactDetails()
        {
            Assert.DoesNotContain(typeof(LeaderboardRow).GetProperties(), p => p.Name.IndexOf("Contact", StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
