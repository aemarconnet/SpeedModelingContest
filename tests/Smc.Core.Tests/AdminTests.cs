using System;
using System.IO;
using System.Linq;
using System.Text;
using Smc.Core.Admin;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Timing;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 13, 15, 8: staff decisions, purge, CSV, freeze, files sealed at rest, clock restore.</summary>
    public sealed class AdminTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-admin-tests-" + Guid.NewGuid().ToString("N"));

        public AdminTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static Attempt Held(AttemptStatus status = AttemptStatus.NeedsReview) => new Attempt
        {
            Status = status,
            Final = new AttemptFinal { Tier = 1, TotalMs = 60000, StagesPassed = 1 },
            StageCount = 1,
            Stages = { new StageRecord { Tier = 1, ElapsedMs = 60000 } },
        };

        [Fact]
        public void ApprovingPutsAHeldResultOnTheBoardAndVoidTakesItOff()
        {
            var a = Held();
            Assert.Empty(Leaderboard.Rank(new[] { a }));
            AdminActions.Apply(a, AdminAction.Approve, "HOST", "checked: same person, first try failed");
            Assert.Equal(AttemptStatus.Graded, a.Status);
            Assert.Single(Leaderboard.Rank(new[] { a }));
            AdminActions.Apply(a, AdminAction.Void, "HOST");
            Assert.Empty(Leaderboard.Rank(new[] { a }));
            AdminActions.Apply(a, AdminAction.Reinstate, "HOST");
            Assert.Equal(AttemptStatus.Graded, a.Status); // back to what it was before the void
            Assert.Equal(new[] { "Approve", "Void", "Reinstate" }, a.AdminHistory.Select(x => x.Action));
            Assert.Equal(AttemptStatus.NeedsReview, a.AdminHistory[0].StatusBefore);
        }

        [Fact]
        public void ADecisionThatDoesntApplyIsRefusedAndNotRecorded()
        {
            var a = Held(AttemptStatus.Graded);
            Assert.Throws<InvalidOperationException>(() => AdminActions.Apply(a, AdminAction.Approve, "S1"));
            Assert.Throws<InvalidOperationException>(() => AdminActions.Apply(a, AdminAction.Reinstate, "S1"));
            Assert.Throws<InvalidOperationException>(() => AdminActions.Apply(a, AdminAction.Note, "S1", "  "));
            var aborted = new Attempt { Status = AttemptStatus.Aborted };
            Assert.Throws<InvalidOperationException>(() => AdminActions.Apply(aborted, AdminAction.Approve, "S1"));
            Assert.Empty(a.AdminHistory);
        }

        [Fact]
        public void CreditingTimeLowersThePartAndTheTotal()
        {
            var a = Held(AttemptStatus.Graded);
            AdminActions.Apply(a, AdminAction.CreditTime, "S1", "SolidWorks crashed", 0, 15000);
            Assert.Equal(45000, a.Stages[0].ElapsedMs);
            Assert.Equal(15000, a.Stages[0].CreditedMs);
            Assert.Equal(45000, a.Final!.TotalMs);
            Assert.Throws<InvalidOperationException>(() => AdminActions.Apply(a, AdminAction.CreditTime, "S1", "", 0, 999999));
        }

        [Fact]
        public void AHostDecisionSurvivesANewerRevisionFromTheStation()
        {
            var ev = DeliveryTests.SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var a = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            host.Ingest(a.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(a.AttemptId), a), "test");
            host.Decide(a.AttemptId, AdminAction.Void, "HOST", "wrong person at the desk");
            host.Decide(a.AttemptId, AdminAction.Note, "HOST", "see Alex");
            Assert.Empty(host.Leaderboard());

            station.Save(a); // the station re-sends a newer revision
            Assert.Equal(IngestResult.Updated, host.Ingest(a.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(a.AttemptId), a), "test").Result);
            var stored = host.Store.Load(a.AttemptId)!;
            Assert.Equal(AttemptStatus.Voided, stored.Status);
            Assert.Equal(2, stored.AdminHistory.Count);

            // A decision made at the station arrives too, and isn't applied twice.
            AdminActions.Apply(a, AdminAction.Note, "S1", "from the station");
            station.Save(a);
            host.Ingest(a.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(a.AttemptId), a), "test");
            Assert.Equal(3, host.Store.Load(a.AttemptId)!.AdminHistory.Count);
        }

        [Fact]
        public void ApprovingAHeldDuplicateStandsAndVoidingFreesThePerson()
        {
            var ev = DeliveryTests.SealedEvent(dir);
            var s1 = new AttemptStore(Path.Combine(dir, "s1"));
            var s2 = new AttemptStore(Path.Combine(dir, "s2"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var t = DateTime.UtcNow;
            var first = DeliveryTests.Finished(s1, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", t);
            var again = DeliveryTests.Finished(s2, ev.Config.EventId, "Jane Doe", "jane@example.com", "S2", t.AddMinutes(5));
            host.Ingest(first.AttemptId, AttemptPackage.Pack(ev, s1.FolderFor(first.AttemptId), first), "test");
            host.Ingest(again.AttemptId, AttemptPackage.Pack(ev, s2.FolderFor(again.AttemptId), again), "test");
            Assert.Equal(AttemptStatus.NeedsReview, host.Store.Load(again.AttemptId)!.Status);

            host.Decide(again.AttemptId, AdminAction.Approve, "HOST", "two different Janes sharing an inbox");
            s2.Save(again);
            host.Ingest(again.AttemptId, AttemptPackage.Pack(ev, s2.FolderFor(again.AttemptId), again), "test");
            Assert.Equal(AttemptStatus.Graded, host.Store.Load(again.AttemptId)!.Status); // not flagged again

            // Override a duplicate: void both entries and the person can register again.
            var reg = new Registration { ContactHash = ev.ContactHash(first.Entrant.ContactKey), AttemptId = Guid.NewGuid().ToString("N"), StationId = "S3" };
            Assert.Equal(Reservation.Duplicate, host.Reserve(reg));
            host.Decide(first.AttemptId, AdminAction.Void, "HOST");
            host.Decide(again.AttemptId, AdminAction.Void, "HOST");
            Assert.Equal(Reservation.Reserved, host.Reserve(reg));
        }

        [Fact]
        public void PurgedContactsAreGoneButThePersonIsStillRefused()
        {
            var ev = DeliveryTests.SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var key = jane.Entrant.ContactKey;
            host.Ingest(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane), "test");
            Assert.Equal(1, host.PurgeContacts());

            var stored = host.Store.Load(jane.AttemptId)!;
            Assert.Equal("", stored.Entrant.Contact);
            Assert.StartsWith(ContactPurge.HashPrefix, stored.Entrant.ContactKey);
            Assert.DoesNotContain("jane@", File.ReadAllText(Path.Combine(host.Store.AttemptsFolder, jane.AttemptId, AttemptStore.RecordFileName)));
            Assert.Single(host.Leaderboard()); // results stay

            var reg = new Registration { ContactHash = ev.ContactHash(key), AttemptId = Guid.NewGuid().ToString("N"), StationId = "S2" };
            Assert.Equal(Reservation.Duplicate, host.Reserve(reg));
            Assert.Contains(ev.ContactHash(key), host.KnownContactHashes());

            // A result arriving after the purge is purged too; a station re-send can't bring one back.
            var john = DeliveryTests.Finished(station, ev.Config.EventId, "John Smith", "555-123-4567", "S1", DateTime.UtcNow);
            host.Ingest(john.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(john.AttemptId), john), "test");
            Assert.Equal("", host.Store.Load(john.AttemptId)!.Entrant.Contact);
            station.Save(jane);
            host.Ingest(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane), "test");
            Assert.Equal("", host.Store.Load(jane.AttemptId)!.Entrant.Contact);

            // The station's own check after its purge.
            ContactPurge.Purge(jane, ev);
            station.Save(jane);
            Assert.True(station.ContactUsed(key, ContactPurge.HashPrefix + ev.ContactHash(key)));
            Assert.False(station.ContactUsed("email:new@example.com", ContactPurge.HashPrefix + ev.ContactHash("email:new@example.com")));
        }

        [Fact]
        public void TheCsvOpensInExcelWithEveryFieldAndNoFormulaInjection()
        {
            var ev = DeliveryTests.SealedEvent(dir);
            var store = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(store, ev.Config.EventId, "Doe, Jane \"JD\"", "jane@example.com", "S1", DateTime.UtcNow);
            var evil = DeliveryTests.Finished(store, ev.Config.EventId, "=HYPERLINK(\"x\")", "evil@example.com", "S1", DateTime.UtcNow, 3);
            AdminActions.Apply(evil, AdminAction.Note, "S1", "checked");
            var path = Path.Combine(dir, "export", "results.csv");
            ResultsCsv.Write(path, new[] { jane, evil }, Leaderboard.Rank(new[] { jane, evil }));

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
            var text = File.ReadAllText(path);
            Assert.Contains("\"Doe, Jane \"\"JD\"\"\"", text); // RFC 4180 quoting
            Assert.Contains("jane@example.com", text);
            Assert.Contains("Part 1 tier", text);
            Assert.Contains("Note (S1): checked", text);
            Assert.DoesNotContain(",=HYPERLINK", text);
            Assert.DoesNotContain(",\"=HYPERLINK", text);
            Assert.Contains("'=HYPERLINK", text);
            Assert.Equal(3, text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Length);
        }

        [Fact]
        public void FreezeStateIsRemembered()
        {
            Assert.False(AdminState.Load(dir).Frozen);
            new AdminState { Frozen = true }.Save(dir);
            Assert.True(AdminState.Load(dir).Frozen);
        }

        [Fact]
        public void FinishedFilesAreSealedAtRestAndStillTravel()
        {
            var ev = DeliveryTests.SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var a = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var folder = station.FolderFor(a.AttemptId);
            Assert.Equal(5, AtRest.SealFolder(ev, folder, a.AttemptId)); // 2 parts (stage1, work), png, mp4, jpg

            Assert.DoesNotContain(Directory.GetFiles(folder, "*", SearchOption.AllDirectories), f => !f.EndsWith(AtRest.Extension) && !f.EndsWith(".json"));
            Assert.Equal("SMCSEAL1", Encoding.ASCII.GetString(File.ReadAllBytes(a.Stages[0].PartFile + AtRest.Extension), 0, 8));
            Assert.True(AtRest.Exists(a.Stages[0].PartFile));
            Assert.Equal("part bytes Jane Doe", Encoding.ASCII.GetString(AtRest.Read(ev, folder, a.AttemptId, a.Stages[0].PartFile)));
            Assert.Equal("jpg", Encoding.ASCII.GetString(AtRest.Read(ev, folder, a.AttemptId, Path.Combine(folder, "process", "0001-feature.jpg"))));

            // Swapped between attempts: refused.
            var b = DeliveryTests.Finished(station, ev.Config.EventId, "John Smith", "555-123-4567", "S1", DateTime.UtcNow);
            AtRest.SealFolder(ev, station.FolderFor(b.AttemptId), b.AttemptId);
            File.Copy(a.Stages[0].PartFile + AtRest.Extension, b.Stages[0].PartFile + AtRest.Extension, true);
            Assert.Throws<Sealing.SealException>(() => AtRest.Read(ev, station.FolderFor(b.AttemptId), b.AttemptId, b.Stages[0].PartFile));

            // The package still holds the plain files, inside its own seal.
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            Assert.Equal(IngestResult.New, host.Ingest(a.AttemptId, AttemptPackage.Pack(ev, folder, a), "test").Result);
            var stored = host.Store.Load(a.AttemptId)!;
            Assert.Equal("part bytes Jane Doe", File.ReadAllText(stored.Stages[0].PartFile));
            Assert.True(File.Exists(Path.Combine(host.Store.AttemptsFolder, a.AttemptId, "process", "0001-feature.jpg")));
        }

        [Fact]
        public void APlainEventsFilesStayOrdinary()
        {
            var ev = DeliveryTests.PlainEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var a = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            Assert.Equal(0, AtRest.SealFolder(ev, station.FolderFor(a.AttemptId), a.AttemptId));
            Assert.True(File.Exists(a.Stages[0].PartFile));
        }

        [Fact]
        public void TheClockResumesFromItsSavedValue()
        {
            var t = TimeSpan.Zero;
            var clock = new ContestClock(() => t);
            clock.Restore(TimeSpan.FromSeconds(90));
            Assert.False(clock.IsRunning);
            Assert.Equal(TimeSpan.FromSeconds(90), clock.Elapsed);
            t = TimeSpan.FromSeconds(1000); // the time the app was down doesn't count
            clock.Start();
            t = TimeSpan.FromSeconds(1010);
            Assert.Equal(TimeSpan.FromSeconds(100), clock.Elapsed);
        }

        [Fact]
        public void AnAttemptsNewFieldsSurviveTheRecord()
        {
            var a = Held();
            a.LivePath = @"C:\temp\x.SLDPRT";
            a.Clock = new AttemptClock { ElapsedMs = 5, StageIndex = 1, StageStartMs = 2 };
            var back = AttemptStore.FromJson(AttemptStore.ToJson(a))!;
            Assert.Equal(1, back.Clock!.StageIndex);
            Assert.Equal(a.LivePath, back.LivePath);
        }
    }
}
