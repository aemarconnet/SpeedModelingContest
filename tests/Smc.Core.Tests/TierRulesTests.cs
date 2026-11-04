using Smc.Core.Grading;
using Xunit;

namespace Smc.Core.Tests
{
    public class TierRulesTests
    {
        private static readonly TierThresholds Defaults = new TierThresholds();

        [Theory]
        // mass dev, vol dev, overlap -> tier
        [InlineData(0.0, 0.0, 100.0, 1)]
        [InlineData(0.01, 0.005, 99.5, 1)]     // exactly on both Tier 1 limits
        [InlineData(0.0101, 0.0, 100.0, 2)]    // just over the Tier 1 error limit
        [InlineData(0.0, 0.0, 99.49, 2)]       // just under the Tier 1 overlap limit
        [InlineData(1.0, 0.2, 97.0, 2)]        // exactly on both Tier 2 limits
        [InlineData(1.0001, 0.0, 100.0, 3)]    // just over the Tier 2 error limit
        [InlineData(0.0, 0.0, 96.99, 3)]       // right mass, wrong shape
        [InlineData(5.0, 5.0, 80.0, 3)]
        public void AssignsTier(double massDev, double volDev, double overlap, int tier)
        {
            var v = TierRules.Evaluate(massDev, volDev, overlap, Defaults);
            Assert.Equal(tier, v.Tier);
            Assert.False(v.NeedsReview);
            Assert.NotEqual("", v.Reason);
        }

        [Fact]
        public void ErrorIsTheWorseOfMassAndVolume()
        {
            var v = TierRules.Evaluate(0.3, 0.7, 100, Defaults);
            Assert.Equal(0.7, v.ErrorPct, 12);
        }

        [Fact]
        public void Tier3ScoreCountsShapeSoRightMassWrongShapeDoesNotWin()
        {
            var wrongShape = TierRules.Evaluate(0.0, 0.0, 85.0, Defaults);
            var slightlyHeavy = TierRules.Evaluate(1.5, 1.5, 99.0, Defaults);
            Assert.Equal(3, wrongShape.Tier);
            Assert.Equal(3, slightlyHeavy.Tier);
            Assert.Equal(15.0, wrongShape.Tier3Score, 9);
            Assert.Equal(1.5, slightlyHeavy.Tier3Score, 9);
            Assert.True(slightlyHeavy.Tier3Score < wrongShape.Tier3Score);
            Assert.Contains("overlap", wrongShape.Reason);
        }

        [Theory]
        [InlineData(0.005, 1, true)]
        [InlineData(0.5, 2, true)]
        [InlineData(3.0, 3, false)]
        public void MissingOverlapGivesProvisionalTierForReview(double err, int tier, bool review)
        {
            var v = TierRules.Evaluate(err, err, null, Defaults);
            Assert.Equal(tier, v.Tier);
            Assert.Equal(review, v.NeedsReview);
            Assert.Equal(err, v.Tier3Score, 12);
        }

        [Fact]
        public void ThresholdsAreConfigurable()
        {
            var loose = new TierThresholds { T1ErrPct = 0.1, T1OverlapPct = 99, T2ErrPct = 2, T2OverlapPct = 95 };
            Assert.Equal(1, TierRules.Evaluate(0.05, 0.05, 99.2, loose).Tier);
            Assert.Equal(2, TierRules.Evaluate(1.5, 1.5, 96, loose).Tier);
        }

        [Theory]
        [InlineData(101, 100, 1.0)]
        [InlineData(99, 100, 1.0)]
        [InlineData(0, 0, 0.0)]
        [InlineData(5, 0, 100.0)]
        public void PctDevMatchesMacro(double value, double reference, double expected)
        {
            Assert.Equal(expected, TierRules.PctDev(value, reference), 12);
        }
    }
}
