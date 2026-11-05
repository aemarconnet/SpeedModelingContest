using System;
using System.IO;
using System.Linq;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Video;
using Xunit;

namespace Smc.Core.Tests
{
    public sealed class ProcessRecordTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-tests-" + Guid.NewGuid().ToString("N"));

        public ProcessRecordTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        [Fact]
        public void RecordingIsOnUnlessTheEventTurnsItOff()
        {
            Assert.True(new EventConfig().RecordProcess);
            File.WriteAllText(Path.Combine(dir, "part1.pdf"), "%PDF");
            File.WriteAllText(Path.Combine(dir, "key1.SLDPRT"), "x");
            File.WriteAllText(Path.Combine(dir, EventConfig.FileName),
                "{\"eventId\":\"e\",\"name\":\"E\",\"recordProcess\":false,\"stages\":[{\"drawing\":\"part1.pdf\",\"key\":\"key1.SLDPRT\"}]}");
            Assert.False(EventConfig.Load(dir).RecordProcess);
        }

        [Fact]
        public void ShotsAndTheVideoAreKeptInTheAttemptRecord()
        {
            var store = new AttemptStore(Path.Combine(dir, "data"));
            var a = new Attempt { EventId = "e", Entrant = new Entrant { Name = "Jane Doe", ContactKey = "email:jane@x.com" }, ProcessVideo = "process.mp4" };
            var stage = new StageRecord { Index = 1, Tier = 1 };
            stage.Shots.Add(new ProcessShot { ClockMs = 4200, Kind = "feature", Label = "Boss-Extrude1", File = @"process\0001-feature.jpg", Source = "screen" });
            a.Stages.Add(stage);
            store.Save(a);

            var loaded = store.LoadAll().Single();
            var shot = loaded.Stages[0].Shots.Single();
            Assert.Equal(4200, shot.ClockMs);
            Assert.Equal("Boss-Extrude1", shot.Label);
            Assert.Equal(@"process\0001-feature.jpg", shot.File);
            Assert.Equal("process.mp4", loaded.ProcessVideo);
            Assert.Equal("Jane Doe - E process video.mp4", Path.GetFileName(store.SubmissionPath("Jane Doe", "E", "process video", ".mp4")));
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(5, VideoPlan.MaxShotSec)]
        [InlineData(100, 0.4)]
        [InlineData(1000, VideoPlan.MinShotSec)]
        public void ShotsShareTheBudgetWithinLimits(int shots, double seconds) =>
            Assert.Equal(seconds, VideoPlan.SecondsPerShot(shots), 6);

        [Fact]
        public void VideoShowsEachPartsDrawingThenItsShots()
        {
            var plan = VideoPlan.Layout(new[] { 3, 0, 2 }, p => p != 2);
            Assert.Equal(new[] { SegmentKind.Title, SegmentKind.Drawing, SegmentKind.Shot, SegmentKind.Shot, SegmentKind.Shot,
                                 SegmentKind.Shot, SegmentKind.Shot, SegmentKind.End }, plan.Select(s => s.Kind));
            Assert.Equal(0, plan[1].Part);                         // part 2 has no shots: left out
            Assert.Equal(new[] { 2, 2 }, plan.Skip(5).Take(2).Select(s => s.Part));
            var shot = VideoPlan.FramesFor(VideoPlan.SecondsPerShot(5));
            Assert.Equal(shot, plan[2].Frames);
            Assert.Equal(shot + VideoPlan.FramesFor(VideoPlan.LastShotExtraSec), plan[6].Frames); // the finished model lingers
            Assert.InRange(VideoPlan.Seconds(plan), 10, 20);
            Assert.All(plan, s => Assert.True(VideoPlan.FadeFor(s.Frames) <= s.Frames / 2));
        }

        [Fact]
        public void LongBuildsStayShort()
        {
            var plan = VideoPlan.Layout(new[] { 60, 60 }, p => true);
            Assert.InRange(VideoPlan.Seconds(plan), 40, 60);
        }
    }
}
