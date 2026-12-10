using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Sealing;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 10: results travel between PCs as packages; registrations keep "once per person".</summary>
    public sealed class DeliveryTests : IDisposable
    {
        internal const string Password = "SOLIDWORKS_ROCKS";
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-delivery-tests-" + Guid.NewGuid().ToString("N"));

        public DeliveryTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ------------------------------------------------------------ helpers

        internal static EventPackage SealedEvent(string folder, string eventId = "expo-2026", int iterations = SealKeys.MinIterations)
        {
            var r = new SealRequest
            {
                Settings = new EventConfig { EventId = eventId, Name = "Expo", Stages = { new StageConfig { Title = "Part 1" } } },
                Drawings = { Encoding.ASCII.GetBytes("%PDF drawing") },
                Keys = { Encoding.ASCII.GetBytes("SLDPRT key") },
                Metrics = { new KeyMetrics { MassG = 100, VolumeMm3 = 37000, Material = "6061 Alloy" } },
                Password = Password,
                Iterations = iterations,
            };
            var ev = EventPackage.Load(EventSealer.Write(folder, r, replace: false));
            Assert.True(ev.Unlock(Password));
            return ev;
        }

        internal static EventPackage PlainEvent(string folder, string eventId = "rehearsal")
        {
            var f = Path.Combine(folder, eventId);
            Directory.CreateDirectory(f);
            File.WriteAllText(Path.Combine(f, "part1.pdf"), "%PDF");
            File.WriteAllText(Path.Combine(f, "key1.SLDPRT"), "x");
            File.WriteAllText(Path.Combine(f, EventConfig.FileName),
                "{\"eventId\":\"" + eventId + "\",\"name\":\"Rehearsal\",\"stages\":[{\"drawing\":\"part1.pdf\",\"key\":\"key1.SLDPRT\"}]}");
            return EventPackage.Load(f);
        }

        /// <summary>A finished attempt on a station, with its files, as the station leaves them.</summary>
        internal static Attempt Finished(AttemptStore store, string eventId, string name, string contact, string station, DateTime started, int tier = 1, long ms = 60000)
        {
            ContactKey.TryNormalize(contact, out var key, out _);
            var a = new Attempt { EventId = eventId, StationId = station, StartedUtc = started, FinishedUtc = started.AddMilliseconds(ms), Status = AttemptStatus.Graded };
            a.Entrant = new Entrant { Name = name, Contact = contact, ContactKey = key, Company = "Acme" };
            var folder = store.FolderFor(a.AttemptId);
            File.WriteAllText(Path.Combine(folder, "stage1.SLDPRT"), "part bytes " + name);
            File.WriteAllText(Path.Combine(folder, "stage1_overlay.png"), "png");
            File.WriteAllText(Path.Combine(folder, "work.SLDPRT"), "live part");
            File.WriteAllText(Path.Combine(folder, "process.mp4"), "video");
            Directory.CreateDirectory(Path.Combine(folder, "process"));
            File.WriteAllText(Path.Combine(folder, "process", "0001-feature.jpg"), "jpg");
            a.Stages.Add(new StageRecord
            {
                Title = "Part 1",
                Tier = tier,
                PartFile = Path.Combine(folder, "stage1.SLDPRT"),
                OverlayImage = Path.Combine(folder, "stage1_overlay.png"),
                Shots = { new ProcessShot { Kind = "feature", Label = "Boss-Extrude1", File = @"process\0001-feature.jpg", Source = "screen" } },
            });
            a.ProcessVideo = Path.Combine(folder, "process.mp4");
            a.Final = new AttemptFinal { Tier = tier, TotalMs = ms, StagesPassed = tier < 3 ? 1 : 0 };
            store.Save(a);
            return a;
        }

        private byte[] Pack(EventPackage ev, AttemptStore store, Attempt a) => AttemptPackage.Pack(ev, store.FolderFor(a.AttemptId), a);

        // ------------------------------------------------------------ packages

        [Fact]
        public void ASealedEventsPackageIsEncryptedAndUnpacksWithItsFiles()
        {
            var ev = SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "station"));
            var a = Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var package = Pack(ev, station, a);
            Assert.Equal("SMCSEAL1", Encoding.ASCII.GetString(package, 0, 8)); // not a zip anyone can browse into

            var target = Path.Combine(dir, "host", a.AttemptId);
            var record = AttemptPackage.Unpack(ev, a.AttemptId, package, target);
            Assert.True(File.Exists(Path.Combine(target, "stage1.SLDPRT")));
            Assert.True(File.Exists(Path.Combine(target, "process", "0001-feature.jpg")));
            Assert.True(File.Exists(Path.Combine(target, "process.mp4")));
            Assert.False(File.Exists(Path.Combine(target, "work.SLDPRT"))); // the live part duplicates stage1
            Assert.Equal(Path.Combine(target, "stage1.SLDPRT"), record.Stages[0].PartFile);
            Assert.Equal(Path.Combine(target, "process.mp4"), record.ProcessVideo);
            Assert.Equal("jane@example.com", record.Entrant.Contact); // the host keeps contacts
        }

        [Fact]
        public void APlainEventsPackageIsAPlainZip()
        {
            var ev = PlainEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "station"));
            var a = Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var package = Pack(ev, station, a);
            Assert.Equal("PK", Encoding.ASCII.GetString(package, 0, 2));
            Assert.Equal("Jane Doe", AttemptPackage.ReadRecord(ev, a.AttemptId, package).Entrant.Name);
        }

        [Fact]
        public void AChangedSwappedOrForeignPackageIsRefused()
        {
            var ev = SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "station"));
            var a = Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var b = Finished(station, ev.Config.EventId, "John Smith", "555-123-4567", "S1", DateTime.UtcNow);
            var package = Pack(ev, station, a);

            var changed = (byte[])package.Clone();
            changed[changed.Length / 2] ^= 1;
            Assert.Throws<SealException>(() => AttemptPackage.ReadRecord(ev, a.AttemptId, changed));
            Assert.Throws<SealException>(() => AttemptPackage.ReadRecord(ev, b.AttemptId, package)); // passed off as John's
            var other = SealedEvent(Path.Combine(dir, "other")); // same event ID, prepared again: other keys
            Assert.Throws<SealException>(() => AttemptPackage.ReadRecord(other, a.AttemptId, package));
            Assert.Throws<InvalidDataException>(() => AttemptPackage.ReadRecord(ev, "../../evil", package));
        }

        // ------------------------------------------------------------ ingest at the host

        [Fact]
        public void IngestIsIdempotentAndNeverGoesBackARevision()
        {
            var ev = SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "station"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var a = Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var first = Pack(ev, station, a);

            Assert.Equal(IngestResult.New, host.Ingest(a.AttemptId, first, "test").Result);
            Assert.Equal(IngestResult.Same, host.Ingest(a.AttemptId, first, "test").Result);
            a.ProcessVideo = Path.Combine(station.FolderFor(a.AttemptId), "process.mp4");
            station.Save(a); // a later revision, e.g. once the video is made
            var second = Pack(ev, station, a);
            Assert.Equal(IngestResult.Updated, host.Ingest(a.AttemptId, second, "test").Result);
            Assert.Equal(IngestResult.Older, host.Ingest(a.AttemptId, first, "test").Result);

            var stored = host.Store.Load(a.AttemptId)!;
            Assert.Equal(a.Revision, stored.Revision);
            Assert.Equal(Path.Combine(host.Store.AttemptsFolder, a.AttemptId, "stage1.SLDPRT"), stored.Stages[0].PartFile);
            Assert.True(File.Exists(stored.Stages[0].PartFile));
            Assert.Single(host.Leaderboard());
            Assert.False(Directory.Exists(Path.Combine(host.Store.Root, "incoming")) && Directory.GetDirectories(Path.Combine(host.Store.Root, "incoming")).Length > 0);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheLaterOfTwoAttemptsByOnePersonIsHeldForReview(bool laterArrivesFirst)
        {
            var ev = SealedEvent(dir);
            var s1 = new AttemptStore(Path.Combine(dir, "s1"));
            var s2 = new AttemptStore(Path.Combine(dir, "s2"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var t = DateTime.UtcNow;
            var early = Finished(s1, ev.Config.EventId, "Jane Doe", "Jane@Example.com", "S1", t);
            var late = Finished(s2, ev.Config.EventId, "Jane D.", "jane@example.com ", "S2", t.AddMinutes(5)); // same contact, typed differently

            var order = laterArrivesFirst ? new[] { (late, s2), (early, s1) } : new[] { (early, s1), (late, s2) };
            foreach (var (a, s) in order) host.Ingest(a.AttemptId, Pack(ev, s, a), "test");

            Assert.Equal(AttemptStatus.Graded, host.Store.Load(early.AttemptId)!.Status);
            var held = host.Store.Load(late.AttemptId)!;
            Assert.Equal(AttemptStatus.NeedsReview, held.Status);
            Assert.Contains(held.AdminNotes, n => n.Contains("Same contact"));
            Assert.Single(host.Leaderboard());

            // A newer revision from the station doesn't clear the hold.
            s2.Save(late);
            host.Ingest(late.AttemptId, Pack(ev, s2, late), "test");
            Assert.Equal(AttemptStatus.NeedsReview, host.Store.Load(late.AttemptId)!.Status);
        }

        [Fact]
        public void ALockedFolderMeansTryAgainNotRefusedAndKeepsWhatTheHostHad()
        {
            var ev = SealedEvent(dir);
            var station = new AttemptStore(Path.Combine(dir, "station"));
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev, TimeSpan.FromMilliseconds(300));
            var a = Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            Assert.Equal(IngestResult.New, host.Ingest(a.AttemptId, Pack(ev, station, a), "test").Result);
            station.Save(a);
            var newer = Pack(ev, station, a);

            // Something (antivirus, an indexer) holds a file in the host's copy.
            var locked = Path.Combine(host.Store.AttemptsFolder, a.AttemptId, "stage1.SLDPRT");
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var outcome = host.Ingest(a.AttemptId, newer, "test");
                Assert.Equal(IngestResult.Busy, outcome.Result);
                Assert.False(outcome.Accepted);
            }
            Assert.True(File.Exists(locked));
            Assert.Equal(IngestResult.Updated, host.Ingest(a.AttemptId, newer, "test").Result); // sent again: fine
        }

        [Fact]
        public void AMoveWaitsOutABriefLock()
        {
            var from = Path.Combine(dir, "fresh");
            Directory.CreateDirectory(from);
            var file = Path.Combine(from, "scanned.txt");
            File.WriteAllText(file, "x");
            var scanner = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            using (var release = new Timer(_ => scanner.Dispose(), null, 400, Timeout.Infinite))
                DeliveryPaths.MoveDirectory(from, Path.Combine(dir, "moved"), TimeSpan.FromSeconds(10));
            Assert.True(File.Exists(Path.Combine(dir, "moved", "scanned.txt")));
            scanner.Dispose();
        }

        [Fact]
        public void ABadPackageIsRejectedWithoutTouchingTheStore()
        {
            var ev = SealedEvent(dir);
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            var outcome = host.Ingest(Guid.NewGuid().ToString("N"), Encoding.ASCII.GetBytes("not a package"), "test");
            Assert.Equal(IngestResult.Rejected, outcome.Result);
            Assert.Empty(host.Store.LoadAll());
        }

        // ------------------------------------------------------------ registrations

        private static Registration Reg(EventPackage ev, string contact, string attemptId, string station = "S1")
        {
            ContactKey.TryNormalize(contact, out var key, out _);
            return new Registration { ContactHash = ev.ContactHash(key), AttemptId = attemptId, StationId = station, Name = "x" };
        }

        [Fact]
        public void TheHostReservesEachContactForOneAttempt()
        {
            var ev = SealedEvent(dir);
            var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            string a = Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N");
            Assert.Equal(Reservation.Reserved, host.Reserve(Reg(ev, "jane@example.com", a)));
            Assert.Equal(Reservation.Duplicate, host.Reserve(Reg(ev, "JANE@example.com", b, "S2")));
            Assert.Equal(Reservation.Reserved, host.Reserve(Reg(ev, "jane@example.com", a))); // asking again is fine
            Assert.True(host.Release(a)); // cancelled before Start
            Assert.Equal(Reservation.Reserved, host.Reserve(Reg(ev, "jane@example.com", b, "S2")));

            // A result that arrived by USB uses up its contact too.
            var station = new AttemptStore(Path.Combine(dir, "s3"));
            var john = Finished(station, ev.Config.EventId, "John Smith", "555-123-4567", "S3", DateTime.UtcNow);
            host.Ingest(john.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(john.AttemptId), john), "USB");
            Assert.Equal(Reservation.Duplicate, host.Reserve(Reg(ev, "(555) 123 4567", Guid.NewGuid().ToString("N"))));
            Assert.False(host.Release(john.AttemptId)); // a result is never released
            Assert.Contains(Reg(ev, "555-123-4567", john.AttemptId).ContactHash, host.KnownContactHashes());

            // The registry survives a host restart.
            var again = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            Assert.Equal(Reservation.Duplicate, again.Reserve(Reg(ev, "jane@example.com", a)));
        }

        [Fact]
        public async Task SharedFolderReservationsHoldUnderARace()
        {
            var ev = SealedEvent(dir);
            var registrations = new SharedFolderRegistrations(Path.Combine(dir, "share", "registrations"));
            var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid().ToString("N")).ToList();
            var results = new Reservation[ids.Count];
            using (var go = new ManualResetEventSlim(false))
            {
                var tasks = ids.Select((id, i) => Task.Run(() => { go.Wait(); results[i] = registrations.Reserve(Reg(ev, "jane@example.com", id, "S" + i)); })).ToArray();
                go.Set();
                await Task.WhenAll(tasks);
            }
            Assert.Equal(1, results.Count(r => r == Reservation.Reserved));
            Assert.Equal(ids.Count - 1, results.Count(r => r == Reservation.Duplicate));

            var winner = ids[Array.IndexOf(results, Reservation.Reserved)];
            var loser = ids.First(id => id != winner);
            var hash = Reg(ev, "jane@example.com", winner).ContactHash;
            await registrations.ReleaseAsync(hash, loser); // not the loser's to release
            Assert.Equal(Reservation.Duplicate, registrations.Reserve(Reg(ev, "jane@example.com", loser)));
            await registrations.ReleaseAsync(hash, winner);
            Assert.Equal(Reservation.Reserved, registrations.Reserve(Reg(ev, "jane@example.com", loser)));
        }

        [Fact]
        public void AnUnreachableShareLetsTheStationGoByItsOwnRecords()
        {
            var ev = SealedEvent(dir);
            var blocker = Path.Combine(dir, "share-not-mounted");
            File.WriteAllText(blocker, "a file where the share's folder should be");
            var registrations = new SharedFolderRegistrations(Path.Combine(blocker, "registrations"));
            Assert.Equal(Reservation.Unreachable, registrations.Reserve(Reg(ev, "jane@example.com", Guid.NewGuid().ToString("N"))));
        }

        [Fact]
        public void ContactHashesAreSaltedWithTheEventsSecret()
        {
            var one = SealedEvent(dir);
            var two = SealedEvent(Path.Combine(dir, "again")); // the same event prepared twice
            Assert.NotEqual(one.ContactHash("email:jane@example.com"), two.ContactHash("email:jane@example.com"));
            Assert.Equal(one.ContactHash("email:jane@example.com"), one.ContactHash("email:jane@example.com"));
            Assert.DoesNotContain("jane", one.ContactHash("email:jane@example.com"));
        }

        // ------------------------------------------------------------ signatures, ranking, backoff

        [Fact]
        public void TheSignatureCoversMethodPathBodyAndKey()
        {
            var key = Encoding.ASCII.GetBytes("network key of 32 bytes........!");
            var body = Encoding.ASCII.GetBytes("{\"x\":1}");
            var sig = RequestSignature.Sign(key, "PUT", "/api/v1/attempts/abc", body);
            Assert.True(RequestSignature.Verify(key, "put", "/api/v1/attempts/abc", body, sig.ToUpperInvariant()));
            Assert.False(RequestSignature.Verify(key, "POST", "/api/v1/attempts/abc", body, sig));
            Assert.False(RequestSignature.Verify(key, "PUT", "/api/v1/attempts/abd", body, sig));
            Assert.False(RequestSignature.Verify(key, "PUT", "/api/v1/attempts/abc", Encoding.ASCII.GetBytes("{\"x\":2}"), sig));
            Assert.False(RequestSignature.Verify(Encoding.ASCII.GetBytes("another key"), "PUT", "/api/v1/attempts/abc", body, sig));
            Assert.False(RequestSignature.Verify(key, "PUT", "/api/v1/attempts/abc", body, null));
        }

        [Fact]
        public void MergingTheHostsSnapshotWithOwnResultsRanksEachAttemptOnce()
        {
            var t = DateTime.UtcNow;
            var host = new List<LeaderboardRow>
            {
                new LeaderboardRow { AttemptId = "a", Tier = 1, TotalMs = 50000, FinishedUtc = t },
                new LeaderboardRow { AttemptId = "b", Tier = 3, StagesPassed = 0, Tier3Score = 5, TotalMs = 20000, FinishedUtc = t },
            };
            var own = new List<LeaderboardRow>
            {
                new LeaderboardRow { AttemptId = "a", Tier = 1, TotalMs = 50000, FinishedUtc = t }, // delivered: in both
                new LeaderboardRow { AttemptId = "c", Tier = 1, TotalMs = 40000, FinishedUtc = t },
            };
            var rows = Leaderboard.Merge(own.Concat(host));
            Assert.Equal(new[] { "c", "a", "b" }, rows.Select(r => r.AttemptId));
            Assert.Equal(new[] { 1, 2, 3 }, rows.Select(r => r.Rank));
            Assert.Equal(new[] { 1, 2, 1 }, rows.Select(r => r.TierRank));
            Assert.Equal(0, host[0].Rank); // inputs untouched
        }

        [Fact]
        public void BackoffDoublesFromTwoSecondsUpToAMinute()
        {
            Assert.Equal(new[] { 2, 4, 8, 16, 32, 60, 60 }, Enumerable.Range(1, 7).Select(n => (int)DeliveryService.Backoff(n).TotalSeconds));
        }

        // ------------------------------------------------------------ the outbox

        private static void WaitFor(Func<bool> condition, int seconds = 10)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition() && DateTime.UtcNow < until) Thread.Sleep(50);
            Assert.True(condition());
        }

        [Fact]
        public void TheOutboxRetriesUntilDeliveredAndSetsAsideARefusedPackage()
        {
            var outbox = Path.Combine(dir, "outbox");
            var tries = 0;
            var delivered = new List<string>();
            using (var d = new DeliveryService(outbox, (id, bytes) =>
            {
                if (id.StartsWith("bad", StringComparison.Ordinal)) return DeliveryOutcome.Rejected;
                if (Interlocked.Increment(ref tries) < 3) return DeliveryOutcome.Retry; // host not there yet
                lock (delivered) delivered.Add(id);
                return DeliveryOutcome.Delivered;
            }, "test", TimeSpan.FromMilliseconds(50)))
            {
                var good = Guid.NewGuid().ToString("N");
                var bad = "bad" + Guid.NewGuid().ToString("N").Substring(3);
                d.Enqueue(good, new byte[] { 1 });
                d.Enqueue(bad, new byte[] { 2 });
                WaitFor(() => d.Pending == 0);
                Assert.Equal(new[] { good }, delivered);
                Assert.True(File.Exists(Path.Combine(d.SentFolder, AttemptPackage.FileName(good))));
                Assert.True(File.Exists(Path.Combine(d.RejectedFolder, AttemptPackage.FileName(bad))));
                Assert.True(tries >= 3);
            }
        }

        [Fact]
        public async Task PackagesOnAUsbStickReachTheHostAndTheBoardComesBack()
        {
            var ev = SealedEvent(dir);
            var cfg = new DeliveryConfig { Mode = DeliveryConfig.Usb };
            var stick = Path.Combine(dir, "stick");
            Directory.CreateDirectory(stick);
            var s1 = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = Finished(s1, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            using (var outbox = new DeliveryService(s1.OutboxFolder, null, "USB"))
            {
                outbox.Enqueue(jane.AttemptId, AttemptPackage.Pack(ev, s1.FolderFor(jane.AttemptId), jane));
                Assert.Equal(1, outbox.Pending);
                var first = UsbSync.StationSync(stick, cfg, ev.Config.EventId, outbox, Path.Combine(s1.Root, "usb"));
                Assert.Equal(1, first.Copied);
                Assert.Equal(0, outbox.Pending);
                Assert.Equal(0, first.LeaderboardRows); // the host hasn't seen the stick yet

                var host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
                var imported = UsbSync.HostSync(stick, cfg, ev.Config.EventId, host);
                Assert.Equal(1, imported.Count(IngestResult.New));
                Assert.Equal(1, UsbSync.HostSync(stick, cfg, ev.Config.EventId, host).Count(IngestResult.Same)); // idempotent

                var back = UsbSync.StationSync(stick, cfg, ev.Config.EventId, outbox, Path.Combine(s1.Root, "usb"));
                Assert.Equal(0, back.Copied);
                Assert.Equal(1, back.AlreadyThere);
                var snapshot = UsbSync.Snapshot.Load(Path.Combine(s1.Root, "usb"));
                Assert.Equal(new[] { jane.AttemptId }, snapshot.Rows.Select(r => r.AttemptId));
                Assert.Contains(ev.ContactHash(jane.Entrant.ContactKey), snapshot.ContactHashes);
                var usbReg = new UsbRegistrations(() => snapshot.ContactHashes);
                Assert.Equal(Reservation.Duplicate, await usbReg.ReserveAsync(Reg(ev, "jane@example.com", Guid.NewGuid().ToString("N"))));
            }
        }

        [Fact]
        public void StationsRankFromTheSharedInboxWithoutAHost()
        {
            var ev = SealedEvent(dir);
            var inbox = new Inbox(Path.Combine(dir, "share", "inbox"), ev);
            var s1 = new AttemptStore(Path.Combine(dir, "s1"));
            var s2 = new AttemptStore(Path.Combine(dir, "s2"));
            var jane = Finished(s1, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow, 1, 50000);
            var john = Finished(s2, ev.Config.EventId, "John Smith", "555-123-4567", "S2", DateTime.UtcNow, 3, 20000);
            Assert.Equal(DeliveryOutcome.Delivered, inbox.Deliver(jane.AttemptId, AttemptPackage.Pack(ev, s1.FolderFor(jane.AttemptId), jane)));
            Assert.Equal(DeliveryOutcome.Delivered, inbox.Deliver(john.AttemptId, AttemptPackage.Pack(ev, s2.FolderFor(john.AttemptId), john)));
            File.WriteAllText(Path.Combine(inbox.Folder, Guid.NewGuid().ToString("N") + AttemptPackage.Extension), "junk"); // skipped

            var board = Leaderboard.Rank(inbox.Records());
            Assert.Equal(new[] { "Jane Doe", "John Smith" }, board.Select(r => r.Name));
            Assert.Equal(3, inbox.Changed().Count); // the host's view: three files, all new
            Assert.Empty(inbox.Changed());
        }

        [Fact]
        public void AnOldStationJsonLoadsAsLocalDelivery()
        {
            File.WriteAllText(Path.Combine(dir, StationConfig.FileName), "{\"StationId\":\"S2\",\"Event\":\"events\\\\x\",\"DrawingWidthPct\":40}");
            var c = StationConfig.Load(dir)!;
            Assert.False(c.IsHost);
            Assert.True(c.Delivery.Is(DeliveryConfig.Local));
            Assert.Equal(8765, c.Host.HttpPort);
        }
    }
}
