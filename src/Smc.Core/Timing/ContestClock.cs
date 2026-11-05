using System;
using System.Diagnostics;

namespace Smc.Core.Timing
{
    /// <summary>
    /// Modeling time with pause/resume (DESIGN.md 5.1): it runs only while
    /// the participant can see a drawing; saving and grading are not counted.
    /// Monotonic, so wall-clock changes don't matter.
    /// </summary>
    public sealed class ContestClock
    {
        private readonly Func<TimeSpan> now;
        private TimeSpan accumulated;
        private TimeSpan? runningSince;

        public ContestClock(Func<TimeSpan>? monotonicNow = null)
        {
            if (monotonicNow != null)
            {
                now = monotonicNow;
            }
            else
            {
                var sw = Stopwatch.StartNew();
                now = () => sw.Elapsed;
            }
        }

        public bool IsRunning => runningSince.HasValue;

        public TimeSpan Elapsed => accumulated + (runningSince.HasValue ? now() - runningSince.Value : TimeSpan.Zero);

        public void Start()
        {
            if (!runningSince.HasValue) runningSince = now();
        }

        /// <summary>Stops the clock and returns the elapsed time at that instant.</summary>
        public TimeSpan Pause()
        {
            if (runningSince.HasValue)
            {
                accumulated += now() - runningSince.Value;
                runningSince = null;
            }
            return accumulated;
        }

        public void Reset()
        {
            accumulated = TimeSpan.Zero;
            runningSince = null;
        }

        /// <summary>Sets a stopped clock to a saved value, for resuming after a crash (DESIGN.md 15).</summary>
        public void Restore(TimeSpan elapsed)
        {
            accumulated = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
            runningSince = null;
        }

        /// <summary>Time left under a limit (never negative), or null when there is no limit.</summary>
        public TimeSpan? Remaining(int limitSec)
        {
            if (limitSec <= 0) return null;
            var left = TimeSpan.FromSeconds(limitSec) - Elapsed;
            return left < TimeSpan.Zero ? TimeSpan.Zero : left;
        }

        /// <summary>"12:34.5", or "1:02:03.4" past an hour.</summary>
        public static string Format(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            var tenths = t.Milliseconds / 100;
            return t.TotalHours >= 1
                ? string.Format("{0}:{1:00}:{2:00}.{3}", (int)t.TotalHours, t.Minutes, t.Seconds, tenths)
                : string.Format("{0:00}:{1:00}.{2}", (int)t.TotalMinutes, t.Seconds, tenths);
        }

        public static string Format(long ms) => Format(TimeSpan.FromMilliseconds(ms));
    }
}
