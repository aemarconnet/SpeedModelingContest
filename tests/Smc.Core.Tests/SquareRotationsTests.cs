using System;
using System.Linq;
using Smc.Core.Geometry;
using Xunit;

namespace Smc.Core.Tests
{
    public class SquareRotationsTests
    {
        [Fact]
        public void FirstCandidateIsIdentity()
        {
            Assert.Equal(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }, SquareRotations.Candidates()[0]);
        }

        [Fact]
        public void TwentyFourSquareTurnsAreProperRotationsOfZerosAndOnes()
        {
            var squares = SquareRotations.Candidates(include45: false);
            Assert.Equal(SquareRotations.SquareCount, squares.Count);
            foreach (var r in squares)
            {
                Assert.All(r, v => Assert.Contains(v, new double[] { -1, 0, 1 }));
                AssertProperRotation(r);
            }
        }

        [Fact]
        public void AllCandidatesAreUniqueProperRotations()
        {
            var all = SquareRotations.Candidates();
            Assert.True(all.Count > SquareRotations.SquareCount);
            Assert.True(all.Count <= 7 * SquareRotations.SquareCount); // the macro's array bound
            foreach (var r in all) AssertProperRotation(r);
            for (var i = 0; i < all.Count; i++)
                for (var j = i + 1; j < all.Count; j++)
                    Assert.False(all[i].Zip(all[j], (a, b) => Math.Abs(a - b)).All(d => d < 1e-6), $"candidates {i} and {j} are the same");
        }

        [Fact]
        public void Describes()
        {
            Assert.Equal("no rotation", SquareRotations.Describe(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }));
            Assert.Equal("rotated 90 deg about Z", SquareRotations.Describe(new double[] { 0, -1, 0, 1, 0, 0, 0, 0, 1 }));
            Assert.Equal("rotated -90 deg about Z", SquareRotations.Describe(new double[] { 0, 1, 0, -1, 0, 0, 0, 0, 1 }));
            Assert.Equal("rotated 180 deg about X", SquareRotations.Describe(new double[] { 1, 0, 0, 0, -1, 0, 0, 0, -1 }));
            Assert.Equal("rotated 90 deg about X", SquareRotations.Describe(new double[] { 1, 0, 0, 0, 0, -1, 0, 1, 0 }));
            var h = Math.Sqrt(0.5);
            Assert.Equal("rotated 45 deg about Z", SquareRotations.Describe(new[] { h, -h, 0, h, h, 0, 0, 0, 1 }));
        }

        private static void AssertProperRotation(double[] r)
        {
            // R * R^T = I and det(R) = +1
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                {
                    double dot = 0;
                    for (var k = 0; k < 3; k++) dot += r[3 * i + k] * r[3 * j + k];
                    Assert.Equal(i == j ? 1.0 : 0.0, dot, 9);
                }
            var det = r[0] * (r[4] * r[8] - r[5] * r[7]) - r[1] * (r[3] * r[8] - r[5] * r[6]) + r[2] * (r[3] * r[7] - r[4] * r[6]);
            Assert.Equal(1.0, det, 9);
        }
    }
}
