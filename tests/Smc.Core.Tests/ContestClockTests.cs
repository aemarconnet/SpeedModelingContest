using System;
using Smc.Core.Timing;
using Xunit;

namespace Smc.Core.Tests
{
    public class ContestClockTests
    {
        private TimeSpan now;
        private ContestClock NewClock() => new ContestClock(() => now);

        [Fact]
        public void CountsOnlyWhileRunning()
        {
            var c = NewClock();
            c.Start();
            now += TimeSpan.FromSeconds(100);
            Assert.Equal(TimeSpan.FromSeconds(100), c.Pause());
            now += TimeSpan.FromSeconds(40); // grading: not counted
            c.Start();
            now += TimeSpan.FromSeconds(20);
            Assert.Equal(TimeSpan.FromSeconds(120), c.Elapsed);
            Assert.True(c.IsRunning);
        }

        [Fact]
        public void RemainingNeverGoesNegativeAndIsNullWithoutLimit()
        {
            var c = NewClock();
            c.Start();
            now += TimeSpan.FromSeconds(70);
            Assert.Equal(TimeSpan.FromSeconds(-10).Duration() - TimeSpan.FromSeconds(10), c.Remaining(60));
            Assert.Equal(TimeSpan.Zero, c.Remaining(60));
            Assert.Equal(TimeSpan.FromSeconds(30), c.Remaining(100));
            Assert.Null(c.Remaining(0));
        }

        [Fact]
        public void StartTwiceDoesNotResetAndResetClears()
        {
            var c = NewClock();
            c.Start();
            now += TimeSpan.FromSeconds(5);
            c.Start();
            now += TimeSpan.FromSeconds(5);
            Assert.Equal(TimeSpan.FromSeconds(10), c.Elapsed);
            c.Reset();
            Assert.Equal(TimeSpan.Zero, c.Elapsed);
            Assert.False(c.IsRunning);
        }

        [Theory]
        [InlineData(0, "00:00.0")]
        [InlineData(61234, "01:01.2")]
        [InlineData(754567, "12:34.5")]
        [InlineData(3723400, "1:02:03.4")]
        public void Formats(long ms, string text)
        {
            Assert.Equal(text, ContestClock.Format(ms));
        }
    }
}
