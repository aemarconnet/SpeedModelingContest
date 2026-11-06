using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 11: the real host server on a free port, with the real station client.</summary>
    public sealed class HostServerTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-host-tests-" + Guid.NewGuid().ToString("N"));
        private readonly EventPackage ev;
        private readonly HostStore host;
        private readonly HostServer server;

        public HostServerTests()
        {
            Directory.CreateDirectory(dir);
            ev = DeliveryTests.SealedEvent(dir);
            host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            server = new HostServer(0, new HostApi(ev, host).Handle, "127.0.0.1"); // this PC only: no firewall prompt
            server.Start();
        }

        public void Dispose()
        {
            server.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private ServerClient Client(byte[]? key = null, string station = "S1") =>
            new ServerClient("http://127.0.0.1:" + server.Port, key ?? ev.NetworkKey, station);

        private Registration Reg(string contact, string attemptId)
        {
            ContactKey.TryNormalize(contact, out var key, out _);
            return new Registration { ContactHash = ev.ContactHash(key), AttemptId = attemptId, StationId = "S1", Name = "Jane Doe", Company = "Acme" };
        }

        [Fact]
        public async Task HealthNamesTheEvent()
        {
            using (var c = Client()) Assert.Equal(ev.Config.EventId, await c.HealthEventIdAsync());
        }

        [Fact]
        public async Task RegistrationsAreReservedOncePerContact()
        {
            using (var c = Client())
            {
                string a = Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N");
                Assert.Equal(Reservation.Reserved, await c.ReserveAsync(Reg("jane@example.com", a)));
                Assert.Equal(Reservation.Duplicate, await c.ReserveAsync(Reg("jane@example.com", b)));
                await c.ReleaseAsync(a);
                Assert.Equal(Reservation.Reserved, await c.ReserveAsync(Reg("jane@example.com", b)));
                Assert.Contains("S1", host.StationsSeen.Keys);
            }
        }

        [Fact]
        public void ResultsAreDeliveredOnceAndAChangedOneIsRefused()
        {
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var package = AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane);
            using (var c = Client())
            {
                Assert.Equal(DeliveryOutcome.Delivered, c.PutAttempt(jane.AttemptId, package));
                Assert.Equal(DeliveryOutcome.Delivered, c.PutAttempt(jane.AttemptId, package)); // again: no harm
                var changed = (byte[])package.Clone();
                changed[100] ^= 1;
                Assert.Equal(DeliveryOutcome.Rejected, c.PutAttempt(jane.AttemptId, changed));
            }
            Assert.Single(host.Store.LoadAll());
            Assert.True(File.Exists(host.Store.Load(jane.AttemptId)!.Stages[0].PartFile));
        }

        [Fact]
        public async Task TheLeaderboardComesWithAnETag()
        {
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            using (var c = Client())
            {
                c.PutAttempt(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane));
                var (board, etag) = await c.LeaderboardAsync(null);
                Assert.Equal("Jane Doe", board!.Rows.Single().Name);
                Assert.False(board.Frozen);
                Assert.NotNull(etag);
                var (again, sameTag) = await c.LeaderboardAsync(etag);
                Assert.Null(again); // 304: unchanged
                Assert.Equal(etag, sameTag);
            }
        }

        [Fact]
        public void ABusyHostMakesTheStationKeepItsResult()
        {
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            using (var busyServer = new HostServer(0, _ => HttpResponseData.Json(503, new { result = "Busy" }), "127.0.0.1"))
            using (var c = new ServerClient("http://127.0.0.1:" + StartAndPort(busyServer), ev.NetworkKey, "S1"))
                Assert.Equal(DeliveryOutcome.Retry, c.PutAttempt(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane)));
        }

        private static int StartAndPort(HostServer s)
        {
            s.Start();
            return s.Port;
        }

        [Fact]
        public async Task AFrozenHostGivesStationsNoRows()
        {
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            var state = Smc.Core.Admin.AdminState.Load(host.Store.Root);
            state.Frozen = true;
            state.Save(host.Store.Root);
            using (var c = Client())
            {
                c.PutAttempt(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane));
                var (board, _) = await c.LeaderboardAsync(null);
                Assert.True(board!.Frozen);
                Assert.Empty(board.Rows);
            }
        }

        [Fact]
        public async Task AStationForAnotherEventIsRefused()
        {
            var station = new AttemptStore(Path.Combine(dir, "s1"));
            var jane = DeliveryTests.Finished(station, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", DateTime.UtcNow);
            using (var c = Client(Encoding.ASCII.GetBytes("not this event's network key....")))
            {
                Assert.Equal(Reservation.Unreachable, await c.ReserveAsync(Reg("jane@example.com", jane.AttemptId))); // 401: goes by its own records
                Assert.Equal(DeliveryOutcome.Retry, c.PutAttempt(jane.AttemptId, AttemptPackage.Pack(ev, station.FolderFor(jane.AttemptId), jane)));
            }
            Assert.Empty(host.Store.LoadAll());
        }

        [Fact]
        public async Task AHostThatIsntThereMeansGoByOwnRecords()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop(); // nothing listens there now
            using (var c = new ServerClient("http://127.0.0.1:" + port, ev.NetworkKey, "S1"))
            {
                var started = DateTime.UtcNow;
                Assert.Equal(Reservation.Unreachable, await c.ReserveAsync(Reg("jane@example.com", Guid.NewGuid().ToString("N"))));
                Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(6));
                Assert.Equal(DeliveryOutcome.Retry, c.PutAttempt(Guid.NewGuid().ToString("N"), new byte[] { 1 }));
            }
        }
    }
}
