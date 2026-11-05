using System;
using System.IO;
using System.Linq;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Xunit;

namespace Smc.Core.Tests
{
    public sealed class EventAndStoreTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-tests-" + Guid.NewGuid().ToString("N"));

        public EventAndStoreTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        private EventConfig WriteEvent(bool withFiles = true)
        {
            if (withFiles)
            {
                File.WriteAllText(Path.Combine(dir, "part1.pdf"), "%PDF");
                File.WriteAllText(Path.Combine(dir, "key1.SLDPRT"), "x");
            }
            var e = new EventConfig
            {
                EventId = "expo-2026",
                Name = "Expo",
                TimeWarningsSec = { 0, 60, 300 },
                Stages = { new StageConfig { Title = "Part 1", Drawing = "part1.pdf", Key = "key1.SLDPRT" } },
            };
            e.Save(dir);
            return e;
        }

        [Fact]
        public void EventRoundTripsAndResolvesPaths()
        {
            WriteEvent();
            var e = EventConfig.Load(dir);
            Assert.Equal("expo-2026", e.EventId);
            Assert.Single(e.Stages);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "part1.pdf"), e.Resolve(e.Stages[0].Drawing));
            Assert.Equal(new[] { 300, 60 }, e.TimeWarningsSec);       // sorted, zero dropped
            Assert.Equal(0.01, e.Tiers.T1ErrPct);                        // defaults survive
            Assert.Contains("BaseBody", e.Integrity.ForbiddenFeatureTypes);
        }

        [Fact]
        public void BrainstormAppliesToTheFirstPartUnlessAPartOverridesIt()
        {
            var e = new EventConfig
            {
                BrainstormSec = 120,
                Stages = { new StageConfig(), new StageConfig(), new StageConfig { BrainstormSec = 30 } },
            };
            Assert.Equal(120, e.BrainstormFor(0));
            Assert.Equal(0, e.BrainstormFor(1));    // later parts: none unless set
            Assert.Equal(30, e.BrainstormFor(2));
            e.Stages[0].BrainstormSec = 0;          // a part can switch it off
            Assert.Equal(0, e.BrainstormFor(0));
        }

        [Fact]
        public void NegativeBrainstormIsRejected()
        {
            var written = WriteEvent();
            written.BrainstormSec = -5;
            written.Save(dir);
            Assert.Throws<InvalidDataException>(() => EventConfig.Load(dir));
        }

        [Fact]
        public void WarningsAtOrAboveTheLimitAreDropped()
        {
            var written = WriteEvent();
            written.TimeLimitSec = 300;   // the 5-minute warning would fire at the start
            written.Save(dir);
            Assert.Equal(new[] { 60 }, EventConfig.Load(dir).TimeWarningsSec);
        }

        [Fact]
        public void EventWithMissingFilesIsRejectedWithReasons()
        {
            WriteEvent(withFiles: false);
            var ex = Assert.Throws<InvalidDataException>(() => EventConfig.Load(dir));
            Assert.Contains("drawing not found", ex.Message);
            Assert.Contains("key not found", ex.Message);
        }

        [Fact]
        public void InstructionsPreferTheEventFolder()
        {
            WriteEvent();
            var appDir = Path.Combine(dir, "app");
            Directory.CreateDirectory(appDir);
            File.WriteAllText(Path.Combine(appDir, "README.TXT"), "app text");
            var e = EventConfig.Load(dir);
            Assert.Equal("app text", e.InstructionsText(appDir));
            File.WriteAllText(Path.Combine(dir, "README.TXT"), "event text");
            Assert.Equal("event text", e.InstructionsText(appDir));
        }

        [Fact]
        public void StoreRoundTripsAndEnforcesOncePerPerson()
        {
            var store = new AttemptStore(Path.Combine(dir, "data"));
            var a = new Attempt { EventId = "expo-2026", Entrant = new Entrant { Name = "Jane Doe", ContactKey = "email:jane@x.com" } };
            a.Stages.Add(new StageRecord { Index = 1, Tier = 1, OverlapPct = 99.9 });
            store.Save(a);
            a.Status = AttemptStatus.Graded;
            store.Save(a); // overwrite in place

            var loaded = store.LoadAll().Single();
            Assert.Equal(a.AttemptId, loaded.AttemptId);
            Assert.Equal(AttemptStatus.Graded, loaded.Status);
            Assert.Equal(99.9, loaded.Stages[0].OverlapPct);
            Assert.True(store.ContactUsed("email:jane@x.com"));
            Assert.False(store.ContactUsed("email:john@x.com"));

            loaded.Status = AttemptStatus.Voided;   // an admin void frees the contact
            store.Save(loaded);
            Assert.False(store.ContactUsed("email:jane@x.com"));
        }

        [Fact]
        public void SubmissionNamesFollowTheMacroPatternAndNeverCollide()
        {
            var store = new AttemptStore(Path.Combine(dir, "data"));
            var p1 = store.SubmissionPath("Jane Doe", "Expo", "Part 1");
            Assert.Equal("Jane Doe - Expo Part 1.SLDPRT", Path.GetFileName(p1));
            File.WriteAllText(p1, "x");
            Assert.Equal("Jane Doe - Expo Part 1 (2).SLDPRT", Path.GetFileName(store.SubmissionPath("Jane Doe", "Expo", "Part 1")));
            Assert.Equal("a_b - Expo Part 1.SLDPRT", Path.GetFileName(store.SubmissionPath("a/b", "Expo", "Part 1")));
        }
    }
}
