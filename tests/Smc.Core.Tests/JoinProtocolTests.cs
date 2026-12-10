using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Sealing;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 11.3: a PC with only the exe joins a host with its join code and gets the exam.</summary>
    public sealed class JoinProtocolTests : IDisposable
    {
        private const string Code = "ABCD2345";
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-join-tests-" + Guid.NewGuid().ToString("N"));
        private readonly EventPackage ev;
        private readonly JoinService service;
        private readonly HostServer server;
        private DateTime now = new DateTime(2026, 11, 12, 15, 0, 0, DateTimeKind.Utc);

        public JoinProtocolTests()
        {
            Directory.CreateDirectory(dir);
            ev = DeliveryTests.SealedEvent(Path.Combine(dir, "host-events"), iterations: JoinProtocol.MinPasswordIterations); // as a prepared exam has
            service = new JoinService(ev, Code, () => now, SealKeys.MinIterations);
            server = new HostServer(0, r => service.Handle(r) ?? HttpResponseData.Json(404, new { error = "not found" }), "127.0.0.1");
            server.Start();
        }

        public void Dispose()
        {
            server.Dispose();
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string Url => "http://127.0.0.1:" + server.Port;
        private string Events(string pc = "pc1") => Path.Combine(dir, pc, "events");

        /// <summary>Records everything that crosses the network, as a listener on the Wi-Fi would see it.</summary>
        private sealed class Wiretap : DelegatingHandler
        {
            public readonly List<string> Seen = new List<string>();
            public Wiretap() : base(new HttpClientHandler()) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Seen.Add(await request.Content.ReadAsStringAsync());
                var response = await base.SendAsync(request, cancel);
                Seen.Add(await response.Content.ReadAsStringAsync());
                return response;
            }
        }

        [Fact]
        public async Task APcWithTheCodeGetsTheExamAndItOpensByItself()
        {
            var joined = await JoinClient.JoinAsync(Url, "abcd-2345", DeliveryTests.Password, Events()); // as staff type it
            Assert.Equal(ev.Config.EventId, joined.EventId);
            Assert.Equal("Expo", joined.EventName);
            Assert.Equal(Path.Combine(Events(), ev.Config.EventId), joined.EventFolder);

            var mine = EventPackage.Load(joined.EventFolder);
            Assert.True(mine.UnlockWithFile()); // no password on the joined PC
            Assert.Equal(ev.ReadKey(0), mine.ReadKey(0));
            Assert.Equal(ev.ReadDrawing(0), mine.ReadDrawing(0));
            Assert.Equal(ev.NetworkKey, mine.NetworkKey); // so it can sign for this host from now on
            Assert.True(mine.CheckPassword(DeliveryTests.Password));
            Assert.Equal(1, service.Joined);
        }

        [Fact]
        public async Task AWrongCodeGetsNothing()
        {
            var ex = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync(Url, "WRONG234", DeliveryTests.Password, Events()));
            Assert.True(ex.WrongCode);
            Assert.Contains("join code", ex.Message);
            Assert.False(Directory.Exists(Path.Combine(Events(), ev.Config.EventId)));
            Assert.Equal(0, service.Joined);
        }

        [Fact]
        public async Task TheCodeAloneGetsNothingFromASealedExam()
        {
            // The code is on the host's leaderboard for all to see: the event password is needed too.
            var wrong = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync(Url, Code, "not the password", Events()));
            Assert.True(wrong.WrongCode);
            Assert.Contains("event password", wrong.Message);
            var none = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync(Url, Code, "", Events()));
            Assert.Contains("event password", none.Message);
            Assert.False(Directory.Exists(Path.Combine(Events(), ev.Config.EventId)));
            Assert.Equal(0, service.Joined);
        }

        [Fact]
        public async Task APlainRehearsalExamNeedsOnlyTheCode()
        {
            var plain = DeliveryTests.PlainEvent(Path.Combine(dir, "plain-events"));
            var open = new JoinService(plain, Code, () => now, SealKeys.MinIterations);
            using (var s = new HostServer(0, r => open.Handle(r) ?? HttpResponseData.Json(404, new { error = "not found" }), "127.0.0.1"))
            {
                s.Start();
                Assert.Equal(plain.Config.EventId, (await JoinClient.JoinAsync("http://127.0.0.1:" + s.Port, Code, "", Events("pc3"))).EventId);
            }
        }

        [Fact]
        public async Task GuessingIsThrottledAndWearsOff()
        {
            for (var i = 0; i < 10; i++)
                Assert.True((await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync(Url, "WRONG23" + (char)('A' + i), DeliveryTests.Password, Events()))).WrongCode);
            var blocked = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events()));
            Assert.Contains("Too many", blocked.Message);
            now = now.AddMinutes(6);
            Assert.Equal(ev.Config.EventId, (await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events())).EventId);
        }

        [Fact]
        public async Task AListenerSeesNeitherTheCodeNorTheExam()
        {
            using (var tap = new Wiretap())
            {
                await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events(), tap);
                var wire = string.Join("\n", tap.Seen);
                Assert.Equal(4, tap.Seen.Count);
                Assert.DoesNotContain(Code, wire);
                Assert.DoesNotContain(DeliveryTests.Password, wire);
                Assert.DoesNotContain(Convert.ToBase64String(ev.NetworkKey), wire);
                // The package is one sealed blob: none of the exam's own bytes, base64 or not, appear in it.
                var package = Convert.FromBase64String(Newtonsoft.Json.Linq.JObject.Parse(tap.Seen[3]).Value<string>("Package")!);
                Assert.Equal("SMCSEAL1", Encoding.ASCII.GetString(package, 0, 8));
                var unlock = File.ReadAllText(Path.Combine(Events(), ev.Config.EventId, EventPackage.UnlockFileName));
                Assert.DoesNotContain(Newtonsoft.Json.Linq.JObject.Parse(unlock).Value<string>("Keys")!, wire);
            }
        }

        [Fact]
        public async Task AListenerCantTestGuessesAgainstWhatItRecorded()
        {
            // Review 2026-12-10: the proofs used to be keyed by the code and the password alone, so a
            // recording let anyone try passwords at home. Now even the right code and password,
            // with everything that crossed the network, don't reproduce a proof: it needs the
            // exchange's ECDH secret, which never travels.
            using (var tap = new Wiretap())
            {
                await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events(), tap);
                var hello = Newtonsoft.Json.JsonConvert.DeserializeObject<JoinProtocol.Hello>(tap.Seen[0])!;
                var answer = Newtonsoft.Json.JsonConvert.DeserializeObject<JoinProtocol.HelloAnswer>(tap.Seen[1])!;
                var fetch = Newtonsoft.Json.JsonConvert.DeserializeObject<JoinProtocol.Fetch>(tap.Seen[2])!;
                var fetched = Newtonsoft.Json.JsonConvert.DeserializeObject<JoinProtocol.FetchAnswer>(tap.Seen[3])!;
                var guessKey = JoinProtocol.ProofKey(JoinProtocol.CodeKey(Code, Convert.FromBase64String(answer.Salt), answer.Iterations), ev.JoinSecret());
                var transcript = JoinProtocol.Transcript(hello.ClientPub, hello.ClientNonce, answer);
                Assert.NotEqual(JoinProtocol.Proof(guessKey, "client", transcript), fetch.Proof);
                Assert.NotEqual(JoinProtocol.Proof(guessKey, "host", transcript), fetched.Proof);
                Assert.Equal(JoinProtocol.Version, hello.Protocol);
                Assert.Equal(JoinProtocol.Version, answer.Protocol);
            }
        }

        [Fact]
        public async Task AHostThatAsksForAWeakPasswordCheckGetsNoProof()
        {
            // A false host could ask for few key-derivation rounds to make guessing cheap: the joining PC sends it nothing.
            var weakEvent = DeliveryTests.SealedEvent(Path.Combine(dir, "weak-events"), "weak-2026"); // the test helper's fast rounds
            var weak = new JoinService(weakEvent, Code, () => now, SealKeys.MinIterations);
            using (var s = new HostServer(0, r => weak.Handle(r) ?? HttpResponseData.Json(404, new { error = "not found" }), "127.0.0.1"))
            using (var tap = new Wiretap())
            {
                s.Start();
                var ex = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync("http://127.0.0.1:" + s.Port, Code, DeliveryTests.Password, Events("pc4"), tap));
                Assert.Contains("weaker", ex.Message);
                Assert.Equal(2, tap.Seen.Count); // the hello and its answer: no proof went out
                Assert.Equal(0, weak.Joined);
            }
        }

        [Fact]
        public async Task AnotherAppVersionIsToldSoNotThatTheCodeIsWrong()
        {
            // What version 0.5.0 sends: a hello with no protocol number.
            using (var http = new HttpClient())
            {
                var old = "{\"ClientPub\":\"AAAA\",\"ClientNonce\":\"" + Convert.ToBase64String(Seal.Random(16)) + "\"}";
                var response = await http.PostAsync(Url + JoinProtocol.HelloPath, new StringContent(old, Encoding.UTF8, "application/json"));
                Assert.Equal(400, (int)response.StatusCode);
                Assert.Contains("same version", await response.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task TwoJoiningsShareNoKeys()
        {
            using (var a = new Wiretap())
            using (var b = new Wiretap())
            {
                await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events("pc1"), a);
                await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events("pc2"), b);
                Assert.NotEqual(a.Seen[3], b.Seen[3]); // fresh keys each time: one recording opens nothing else
                Assert.Equal(2, service.Joined);
            }
        }

        [Fact]
        public async Task AnEarlierCopyOfTheExamIsKeptAside()
        {
            var first = (await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events())).EventFolder;
            File.WriteAllText(Path.Combine(first, "note.txt"), "mine");
            await JoinClient.JoinAsync(Url, Code, DeliveryTests.Password, Events());
            Assert.False(File.Exists(Path.Combine(first, "note.txt")));
            var aside = Directory.GetDirectories(Events(), ev.Config.EventId + EventSealer.ReplacedSuffix + "*").Single();
            Assert.Equal("mine", File.ReadAllText(Path.Combine(aside, "note.txt")));
        }

        [Fact]
        public async Task AnOlderHostSaysSo()
        {
            using (var old = new HostServer(0, r => HttpResponseData.Json(404, new { error = "not found" }), "127.0.0.1"))
            {
                old.Start();
                var ex = await Assert.ThrowsAsync<JoinException>(() => JoinClient.JoinAsync("http://127.0.0.1:" + old.Port, Code, DeliveryTests.Password, Events()));
                Assert.Contains("older version", ex.Message);
            }
        }

        [Fact]
        public void APackageCantWriteOutsideItsFolder()
        {
            using (var ms = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                    using (var w = new StreamWriter(zip.CreateEntry("../../evil.txt").Open())) w.Write("x");
                Assert.Throws<InvalidDataException>(() => JoinProtocol.UnpackEvent(ms.ToArray(), "expo-2026", Events()));
            }
            Assert.False(File.Exists(Path.Combine(dir, "evil.txt")));
            Assert.Empty(Directory.GetDirectories(Events()));
        }

        [Fact]
        public void CodesReadTheSameHoweverTyped()
        {
            Assert.Equal("ABCD2345", JoinProtocol.Normalize(" abcd-2345 "));
            Assert.Equal("ABCD-2345", JoinProtocol.Shown("abcd2345"));
            Assert.Throws<ArgumentException>(() => new JoinService(ev, "short"));
        }
    }
}
