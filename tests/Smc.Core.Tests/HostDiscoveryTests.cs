using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 11.1: finding the host. Everything binds 127.0.0.1, so nothing leaves this PC.</summary>
    public sealed class HostDiscoveryTests : IDisposable
    {
        private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(700);
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-discovery-tests-" + Guid.NewGuid().ToString("N"));
        private readonly EventPackage ev;

        public HostDiscoveryTests()
        {
            Directory.CreateDirectory(dir);
            ev = DeliveryTests.SealedEvent(dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static HostBeacon Beacon(EventPackage e, int httpPort = 8765)
        {
            var b = new HostBeacon(0, "127.0.0.1", e.NetworkKey, e.Config.EventId, e.Config.Name, httpPort);
            b.Start();
            return b;
        }

        [Fact]
        public async Task AStationFindsItsEventsHost()
        {
            using (var beacon = Beacon(ev, 18765))
            {
                var found = await HostDiscovery.SearchAsync(ev.NetworkKey, beacon.Port, Wait, "127.0.0.1");
                var h = Assert.Single(found);
                Assert.True(h.SameEvent);
                Assert.Equal("http://127.0.0.1:18765", h.Url);
                Assert.Equal(ev.Config.EventId, h.EventId);
                Assert.Equal("Expo", h.EventName);
                Assert.Equal(Environment.MachineName, h.PcName);
                Assert.Equal(1, beacon.Answered);
            }
        }

        [Fact]
        public async Task AnotherEventsHostIsFoundButNotTrusted()
        {
            var other = DeliveryTests.SealedEvent(Path.Combine(dir, "other"), "other-event");
            using (var beacon = Beacon(other))
            {
                var h = Assert.Single(await HostDiscovery.SearchAsync(ev.NetworkKey, beacon.Port, Wait, "127.0.0.1"));
                Assert.False(h.SameEvent);
                Assert.Equal("other-event", h.EventId);
            }
        }

        [Fact]
        public async Task TheSameEventSealedTwiceIsNotTheSameEvent()
        {
            // Same ID, sealed again with its own keys: a station of one can't deliver to the other.
            var resealed = DeliveryTests.SealedEvent(Path.Combine(dir, "again"));
            Assert.Equal(ev.Config.EventId, resealed.Config.EventId);
            using (var beacon = Beacon(resealed))
                Assert.False(Assert.Single(await HostDiscovery.SearchAsync(ev.NetworkKey, beacon.Port, Wait, "127.0.0.1")).SameEvent);
        }

        [Fact]
        public async Task NoHostMeansAnEmptyListNotAnError()
        {
            var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
            probe.Dispose(); // nothing listens there now
            var started = DateTime.UtcNow;
            Assert.Empty(await HostDiscovery.SearchAsync(ev.NetworkKey, port, Wait, "127.0.0.1"));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task TheBeaconIgnoresJunkAndShortQuestionsAndKeepsAnswering()
        {
            using (var beacon = Beacon(ev))
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var to = new IPEndPoint(IPAddress.Loopback, beacon.Port);
                foreach (var junk in new[]
                {
                    Encoding.UTF8.GetBytes("hello"),
                    Encoding.UTF8.GetBytes("{\"smc\":\"find-host\",\"v\":1,\"nonce\":\"AAAAAAAAAAAAAAAAAAAAAA==\"}"), // unpadded: could amplify
                    Encoding.UTF8.GetBytes("{not json" + new string(' ', 500)),
                    new byte[3000],
                })
                    await udp.SendAsync(junk, junk.Length, to);
                await Task.Delay(200);
                Assert.Equal(0, beacon.Answered);
                Assert.Single(await HostDiscovery.SearchAsync(ev.NetworkKey, beacon.Port, Wait, "127.0.0.1"));
                Assert.Equal(1, beacon.Answered);
            }
        }

        [Fact]
        public async Task TwoHostsAreBothListedOwnEventFirst()
        {
            var other = DeliveryTests.SealedEvent(Path.Combine(dir, "other"), "aaa-other");
            using (var mine = Beacon(ev, 9001))
            using (var theirs = Beacon(other, 9002))
            {
                // A station asks each in turn here; on a network one broadcast reaches both.
                var a = await HostDiscovery.SearchAsync(ev.NetworkKey, theirs.Port, Wait, "127.0.0.1");
                var b = await HostDiscovery.SearchAsync(ev.NetworkKey, mine.Port, Wait, "127.0.0.1");
                Assert.False(a.Single().SameEvent);
                Assert.True(b.Single().SameEvent);
            }
        }

        [Fact]
        public void BroadcastAddressesFollowTheMask()
        {
            Assert.Equal("192.168.1.255", HostDiscovery.BroadcastOf(IPAddress.Parse("192.168.1.23"), IPAddress.Parse("255.255.255.0")).ToString());
            Assert.Equal("10.20.255.255", HostDiscovery.BroadcastOf(IPAddress.Parse("10.20.3.4"), IPAddress.Parse("255.255.0.0")).ToString());
            Assert.Equal("172.16.7.255", HostDiscovery.BroadcastOf(IPAddress.Parse("172.16.4.9"), IPAddress.Parse("255.255.252.0")).ToString());
        }

        [Fact]
        public void LocalAddressesSkipLoopbackAndLinkLocal()
        {
            foreach (var a in HostDiscovery.LocalAddresses())
            {
                Assert.Equal(AddressFamily.InterNetwork, a.Address.AddressFamily);
                Assert.False(IPAddress.IsLoopback(a.Address));
                Assert.False(a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void OldStationFilesGetTheDefaultDiscoveryPort()
        {
            File.WriteAllText(Path.Combine(dir, StationConfig.FileName), "{\"Role\":\"host\",\"Host\":{\"HttpPort\":9000}}");
            var s = StationConfig.Load(dir)!;
            Assert.Equal(9000, s.Host.HttpPort);
            Assert.Equal(HostDiscovery.DefaultPort, s.Host.DiscoveryPort);
            Assert.Equal("", s.Delivery.SearchAddress);
        }
    }
}
