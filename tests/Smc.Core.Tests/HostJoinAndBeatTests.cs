using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Sealing;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 11.3-11.5 through the real host API: joining, heartbeats, the join code file, the exam list.</summary>
    public sealed class HostJoinAndBeatTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-hostjoin-tests-" + Guid.NewGuid().ToString("N"));
        private readonly EventPackage ev;
        private readonly HostStore store;
        private readonly HostApi api;
        private readonly HostServer server;

        public HostJoinAndBeatTests()
        {
            Directory.CreateDirectory(dir);
            ev = DeliveryTests.SealedEvent(Path.Combine(dir, "app", "events"), iterations: JoinProtocol.MinPasswordIterations); // as a prepared exam has
            store = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            api = new HostApi(ev, store);
            server = new HostServer(0, api.Handle, "127.0.0.1");
            server.Start();
        }

        public void Dispose()
        {
            server.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string Url => "http://127.0.0.1:" + server.Port;

        [Fact]
        public async Task AJoinedPcCanSignForTheHostAndItsHeartbeatShows()
        {
            api.Join = new JoinService(ev, "ABCD2345", null, SealKeys.MinIterations);
            var joined = await JoinClient.JoinHostAsync(Url, "abcd-2345", DeliveryTests.Password, Path.Combine(dir, "pc", "events"));
            var mine = EventPackage.Load(joined.EventFolder);
            Assert.True(mine.UnlockWithFile());

            using (var client = new ServerClient(Url, mine.NetworkKey, "PC-7"))
            {
                Assert.Equal(ev.Config.EventId, await client.HealthEventIdAsync());
                var answer = await client.BeatAsync(new StationBeat { StationId = "someone-else", State = StationBeat.Modeling, Entrant = "Jane Doe", Part = 2, Parts = 3, ClockMs = 252000, Waiting = 1, AppVersion = "0.5.0" });
                Assert.NotNull(answer);
                Assert.Equal(ev.Config.EventId, answer!.EventId);
                Assert.Equal(AppInfo.Version, answer.AppVersion);
            }
            var beat = Assert.Single(store.Stations);
            Assert.Equal("PC-7", beat.StationId); // the signed header names the station, not the body
            Assert.True(beat.IsFresh(DateTime.UtcNow));
            Assert.Equal("modeling part 2 of 3 · 04:12.0 · Jane Doe · 1 result(s) not sent yet", beat.Describe());
            Assert.Single(store.MidAttempt(DateTime.UtcNow));
            Assert.Empty(store.MidAttempt(DateTime.UtcNow + TimeSpan.FromMinutes(1))); // silent for a minute: no longer counted
            Assert.True(store.StationsSeen.ContainsKey("PC-7"));
        }

        [Fact]
        public async Task WithoutAJoinServiceNobodyJoinsAndANewCodeReplacesTheOld()
        {
            var events = Path.Combine(dir, "pc", "events");
            await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinHostAsync(Url, "ABCD2345", DeliveryTests.Password, events));
            api.Join = new JoinService(ev, "ABCD2345", null, SealKeys.MinIterations);
            api.Join = new JoinService(ev, "WXYZ6789", null, SealKeys.MinIterations);
            Assert.True((await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinHostAsync(Url, "ABCD2345", DeliveryTests.Password, events))).WrongCode);
            Assert.Equal(ev.Config.EventId, (await JoinClient.JoinHostAsync(Url, "WXYZ6789", DeliveryTests.Password, events)).EventId);
        }

        [Fact]
        public async Task AHeartbeatNeedsThisEventsKey()
        {
            using (var stranger = new ServerClient(Url, new byte[32], "X"))
                Assert.Null(await stranger.BeatAsync(new StationBeat { State = StationBeat.Idle }));
            Assert.Empty(store.Stations);
        }

        [Fact]
        public void TheJoinCodeSurvivesARestart()
        {
            var data = Path.Combine(dir, "data");
            Assert.Null(JoinCodeFile.Load(data));
            var code = JoinCodeFile.NewCode();
            Assert.Equal(8, JoinProtocol.Normalize(code).Length);
            new JoinCodeFile { Code = code, KeepOnce = true }.Save(data);
            var back = JoinCodeFile.Load(data);
            Assert.Equal(code, back!.Code);
            Assert.True(back.KeepOnce);
            File.WriteAllText(Path.Combine(data, JoinCodeFile.FileName), "{ not json");
            Assert.Null(JoinCodeFile.Load(data)); // a damaged file: the host makes a new code
        }

        [Fact]
        public void TheExamListShowsEveryExamAndWhichIsActive()
        {
            var app = Path.Combine(dir, "app");
            DeliveryTests.PlainEvent(Path.Combine(app, "events"), "rehearsal");
            Directory.CreateDirectory(Path.Combine(app, "events", "expo-2026" + EventSealer.ReplacedSuffix + "20261112-090000")); // kept aside: not listed
            Directory.CreateDirectory(Path.Combine(app, "events", "empty"));                                                       // not an event
            var list = ExamCatalog.List(app, "events\\rehearsal");
            Assert.Equal(new[] { "expo-2026", "rehearsal" }, list.Select(e => e.EventId));
            var expo = list[0];
            Assert.True(expo.IsSealed);
            Assert.False(expo.IsActive);
            Assert.Equal("events\\expo-2026", expo.Folder);
            Assert.True(list[1].IsActive);
            Assert.True(list[1].OpensWithoutPassword);
            Assert.Empty(ExamCatalog.List(Path.Combine(dir, "nowhere"), null));
        }
    }
}
