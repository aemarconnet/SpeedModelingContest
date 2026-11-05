using System.Collections.Generic;
using Smc.Core.Attempts;
using Xunit;

namespace Smc.Core.Tests
{
    public class AttemptScoringTests
    {
        private static StageRecord S(int tier, long ms, double score, double err = 0) =>
            new StageRecord { Tier = tier, ElapsedMs = ms, Tier3Score = score, ErrorPct = err };

        [Fact]
        public void SingleStageUsesItsTierAndTime()
        {
            var f = AttemptScoring.Finalize(new List<StageRecord> { S(2, 600000, 0.5, 0.5) }, 1);
            Assert.Equal(2, f.Tier);
            Assert.Equal(600000, f.TotalMs);
            Assert.Equal(1, f.StagesPassed);
            Assert.Equal(0.5, f.ErrorPct);
        }

        [Fact]
        public void TwoStagesPassedTakePart2TierAndTotalTime()
        {
            var f = AttemptScoring.Finalize(new List<StageRecord> { S(2, 600000, 0.4), S(1, 300000, 0.0) }, 2);
            Assert.Equal(1, f.Tier);
            Assert.Equal(900000, f.TotalMs);
            Assert.Equal(2, f.StagesPassed);
        }

        [Fact]
        public void FailingPart1EndsInTier3OnPart1Score()
        {
            var stages = new List<StageRecord> { S(3, 500000, 4.2, 4.2) };
            Assert.False(AttemptScoring.ShouldContinue(stages, 2));
            var f = AttemptScoring.Finalize(stages, 2);
            Assert.Equal(3, f.Tier);
            Assert.Equal(4.2, f.Tier3Score);
            Assert.Equal(0, f.StagesPassed);
        }

        [Fact]
        public void PassingPart1ContinuesToPart2()
        {
            Assert.True(AttemptScoring.ShouldContinue(new List<StageRecord> { S(1, 1, 0) }, 2));
            Assert.False(AttemptScoring.ShouldContinue(new List<StageRecord> { S(1, 1, 0) }, 1));
        }

        [Fact]
        public void FailingPart2IsTier3WithOneStagePassed()
        {
            var f = AttemptScoring.Finalize(new List<StageRecord> { S(1, 600000, 0), S(3, 200000, 7.5) }, 2);
            Assert.Equal(3, f.Tier);
            Assert.Equal(7.5, f.Tier3Score);
            Assert.Equal(1, f.StagesPassed);
        }

        [Fact]
        public void PassingPart1WithNoTimeLeftScoresPart2AsNotReached()
        {
            var f = AttemptScoring.Finalize(new List<StageRecord> { S(1, 1800000, 0) }, 2);
            Assert.Equal(3, f.Tier);
            Assert.Equal(AttemptScoring.NotReachedScore, f.Tier3Score);
            Assert.Equal(1, f.StagesPassed);
        }
    }
}
