using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Smc.Core.Admin;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 11.2: the host's browser pages. Read-only; the station API stays signed.</summary>
    public sealed class WebPortalTests : IDisposable
    {
        private const string Code = "ABCDEFGH";
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-portal-tests-" + Guid.NewGuid().ToString("N"));
        private readonly EventPackage ev;
        private readonly HostStore host;
        private readonly HostApi api;
        private DateTime now = new DateTime(2026, 11, 10, 15, 0, 0, DateTimeKind.Utc);

        public WebPortalTests()
        {
            Directory.CreateDirectory(dir);
            ev = DeliveryTests.SealedEvent(dir);
            host = new HostStore(new AttemptStore(Path.Combine(dir, "host")), ev);
            api = new HostApi(ev, host, Code);
        }

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private HttpResponseData Get(string path, string? code = null, string remote = "10.0.0.7", string? etag = null)
        {
            var r = new HttpRequestData { Method = "GET", Path = path, Remote = remote };
            if (code != null) r.Headers[WebPortal.CodeHeader] = code;
            if (etag != null) r.Headers["If-None-Match"] = etag;
            return api.Handle(r);
        }

        private static JObject Json(HttpResponseData r) => JObject.Parse(Encoding.UTF8.GetString(r.Body));

        private Attempt Deliver(string name, string contact, string station)
        {
            var s = new AttemptStore(Path.Combine(dir, station));
            var a = DeliveryTests.Finished(s, ev.Config.EventId, name, contact, station, DateTime.UtcNow);
            Assert.True(host.Ingest(a.AttemptId, AttemptPackage.Pack(ev, s.FolderFor(a.AttemptId), a), "test").Accepted);
            return a;
        }

        [Fact]
        public void ThePagesAreServedWithAStrictPolicy()
        {
            foreach (var (path, type) in new[] { ("/", "text/html"), ("/status", "text/html"), ("/web/site.css", "text/css"), ("/web/board.js", "text/javascript"), ("/web/status.js", "text/javascript") })
            {
                var r = Get(path);
                Assert.Equal(200, r.Status);
                Assert.StartsWith(type, r.ContentType);
                Assert.True(r.Body.Length > 200, path + " is empty");
                Assert.Contains("script-src 'self'", r.Headers["Content-Security-Policy"]);
                Assert.Equal("nosniff", r.Headers["X-Content-Type-Options"]);
            }
            Assert.Contains("/web/board.js", Encoding.UTF8.GetString(Get("/").Body));
            Assert.DoesNotContain("innerHTML", Encoding.UTF8.GetString(Get("/web/board.js").Body));
            Assert.DoesNotContain("innerHTML", Encoding.UTF8.GetString(Get("/web/status.js").Body));
        }

        [Fact]
        public void UnknownAndTraversalPathsAreNotFound()
        {
            Assert.Equal(404, Get("/web/nothing.js").Status);
            Assert.Equal(404, Get("/web/../event.sealed").Status);
            Assert.Equal(404, Get("/web/%2e%2e/station.json").Status);
        }

        [Fact]
        public void ThePublicBoardHasRowsButNoContactsOrIds()
        {
            var jane = Deliver("Jane Doe", "jane@example.com", "S1");
            var r = Get(HostApi.Prefix + "public/board");
            Assert.Equal(200, r.Status);
            var body = Encoding.UTF8.GetString(r.Body);
            var j = JObject.Parse(body);
            Assert.Equal("Expo", (string)j["eventName"]!);
            Assert.False((bool)j["frozen"]!);
            var row = Assert.Single((JArray)j["rows"]!);
            Assert.Equal("Jane Doe", (string)row["name"]!);
            Assert.Equal(1, (int)row["rank"]!);
            Assert.DoesNotContain("jane@example.com", body);
            Assert.DoesNotContain(jane.AttemptId, body);
            Assert.DoesNotContain("hash", body, StringComparison.OrdinalIgnoreCase);

            var again = Get(HostApi.Prefix + "public/board", etag: r.Headers["ETag"]);
            Assert.Equal(304, again.Status);
        }

        [Fact]
        public void AFrozenBoardShowsNothing()
        {
            Deliver("Jane Doe", "jane@example.com", "S1");
            var state = AdminState.Load(host.Store.Root);
            state.Frozen = true;
            state.Save(host.Store.Root);
            var j = Json(Get(HostApi.Prefix + "public/board"));
            Assert.True((bool)j["frozen"]!);
            Assert.Empty((JArray)j["rows"]!);
            Assert.DoesNotContain("Jane", Encoding.UTF8.GetString(Get(HostApi.Prefix + "public/board").Body));
        }

        [Fact]
        public void StatusNeedsTheCode()
        {
            Assert.Equal(401, Get(HostApi.Prefix + "status").Status);
            Assert.Equal(401, Get(HostApi.Prefix + "status", "WRONGCDE").Status);
            Assert.Equal(200, Get(HostApi.Prefix + "status", Code).Status);
            Assert.Equal(200, Get(HostApi.Prefix + "status", "abcd-efgh").Status); // as typed on a phone
            Assert.Equal("no-store", Get(HostApi.Prefix + "status", Code).Headers["Cache-Control"]);
        }

        [Fact]
        public void GuessingTheCodeIsThrottledPerDevice()
        {
            for (var i = 0; i < 10; i++) Assert.Equal(401, Get(HostApi.Prefix + "status", "ZZZZZZZ" + (char)('A' + i), "10.0.0.66").Status);
            Assert.Equal(429, Get(HostApi.Prefix + "status", Code, "10.0.0.66").Status); // even the right one, for a while
            Assert.Equal(200, Get(HostApi.Prefix + "status", Code, "10.0.0.7").Status); // other devices are fine
        }

        [Fact]
        public void TheGuessLimitWearsOff()
        {
            var clockNow = now;
            var portal = new WebPortal(ev, host, Code, () => clockNow);
            HttpResponseData Ask(string c) => portal.Handle(new HttpRequestData { Method = "GET", Path = HostApi.Prefix + "status", Remote = "10.0.0.66", Headers = { [WebPortal.CodeHeader] = c } })!;
            for (var i = 0; i < 10; i++) Ask("WRONGONE");
            Assert.Equal(429, Ask(Code).Status);
            clockNow = clockNow.AddMinutes(6);
            Assert.Equal(200, Ask(Code).Status);
        }

        [Fact]
        public void StatusShowsStationsReviewAndReservationsWithoutContacts()
        {
            Deliver("Jane Doe", "jane@example.com", "S1");
            var again = Deliver("Jane Again", "jane@example.com", "S2"); // the same person at another station: held
            Assert.Equal(AttemptStatus.NeedsReview, host.Store.Load(again.AttemptId)!.Status);
            host.Seen("S4", DateTime.UtcNow.AddMinutes(-10)); // a station gone quiet
            ContactKey.TryNormalize("kim@example.com", out var key, out _);
            host.Reserve(new Registration { ContactHash = ev.ContactHash(key), AttemptId = Guid.NewGuid().ToString("N"), StationId = "S3", Name = "Kim Lee", Company = "Acme", ReservedUtc = DateTime.UtcNow });
            api.Portal.LastResultUtc = DateTime.UtcNow.AddMinutes(-2);

            var r = Get(HostApi.Prefix + "status", Code);
            var body = Encoding.UTF8.GetString(r.Body);
            var j = JObject.Parse(body);
            Assert.Equal(2, (int)j["counts"]!["results"]!);
            Assert.Equal(1, (int)j["counts"]!["ranked"]!);
            Assert.Equal(1, (int)j["counts"]!["review"]!);
            Assert.Equal(new[] { "S1", "S2", "S3", "S4" }, ((JArray)j["stations"]!).Select(s => (string)s["id"]!)); // S3 registered Kim
            Assert.True((int)j["stations"]![3]!["ago"]! >= 590);
            Assert.Equal(1, (int)j["stations"]![0]!["results"]!);
            var held = Assert.Single((JArray)j["review"]!);
            Assert.Equal("Jane Again", (string)held["name"]!);
            Assert.Equal("Held for review", (string)held["status"]!);
            Assert.Contains("Same contact", string.Join(" ", ((JArray)held["notes"]!).Select(n => (string)n!)));
            Assert.Equal("Kim Lee", (string)Assert.Single((JArray)j["reservations"]!)["name"]!);
            Assert.InRange((int)j["lastResultAgo"]!, 110, 200);
            Assert.DoesNotContain("@example.com", body);
            Assert.DoesNotContain("hash", body, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TheStationApiStillNeedsItsSignature()
        {
            Assert.Equal(401, Get(HostApi.Prefix + "leaderboard").Status);
            var put = api.Handle(new HttpRequestData { Method = "PUT", Path = HostApi.Prefix + "attempts/abc", Body = new byte[] { 1 } });
            Assert.Equal(401, put.Status);
            var post = api.Handle(new HttpRequestData { Method = "POST", Path = "/", Body = new byte[] { 1 } });
            Assert.Equal(401, post.Status); // the portal only answers GET
        }

        [Fact]
        public void CodesAreEightUnambiguousCharacters()
        {
            for (var i = 0; i < 50; i++)
            {
                var c = WebPortal.NewCode();
                Assert.Equal(8, c.Length);
                Assert.DoesNotContain(c, ch => "01OI".IndexOf(ch) >= 0);
            }
            Assert.Equal("ABCD-EFGH", api.Portal.ViewCodeShown);
        }

        [Fact]
        public async Task ABrowserGetsThePagesFromTheRealServer()
        {
            using (var server = new HostServer(0, api.Handle, "127.0.0.1"))
            using (var http = new HttpClient())
            {
                server.Start();
                var page = await http.GetAsync("http://127.0.0.1:" + server.Port + "/");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
                Assert.Contains("Leaderboard", await page.Content.ReadAsStringAsync());
                var status = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:" + server.Port + HostApi.Prefix + "status");
                status.Headers.Add(WebPortal.CodeHeader, Code);
                Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(status)).StatusCode);
                Assert.Equal((HttpStatusCode)429, (HttpStatusCode)(int)(await Throttled(http, server.Port)).StatusCode);
            }
        }

        [Fact]
        public async Task AStandAloneStationServesItsOwnResults()
        {
            // As StationController.Web does for delivery mode local: its own data folder, no host.
            var own = new AttemptStore(Path.Combine(dir, "S1"));
            var jane = DeliveryTests.Finished(own, ev.Config.EventId, "Jane Doe", "jane@example.com", "S1", now.AddMinutes(-10));
            var view = new HostStore(own, ev);
            var portal = new WebPortal(ev, view, Code, () => now);
            using (var server = new HostServer(0, r => portal.Handle(r) ?? HttpResponseData.Json(404, new { error = "not found" }), "127.0.0.1"))
            using (var http = new HttpClient())
            {
                server.Start();
                var board = JObject.Parse(await http.GetStringAsync("http://127.0.0.1:" + server.Port + HostApi.Prefix + "public/board"));
                Assert.Equal("Jane Doe", (string)board["rows"]![0]!["name"]!);
                Assert.DoesNotContain("jane@example.com", board.ToString());

                var m = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:" + server.Port + HostApi.Prefix + "status");
                m.Headers.Add(WebPortal.CodeHeader, Code);
                var status = JObject.Parse(await (await http.SendAsync(m)).Content.ReadAsStringAsync());
                Assert.Equal(1, (int)status["counts"]!["ranked"]!);
                Assert.Equal("S1", (string)status["stations"]![0]!["id"]!);
                Assert.Equal((int)(now - jane.FinishedUtc!.Value).TotalSeconds, (int)status["lastResultAgo"]!); // from its own results
                Assert.DoesNotContain("jane@example.com", status.ToString());

                // Nothing else on a station: no signed station API, no health.
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("http://127.0.0.1:" + server.Port + HostApi.Prefix + "health")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("http://127.0.0.1:" + server.Port + HostApi.Prefix + "leaderboard")).StatusCode);
            }
        }

        private static async Task<HttpResponseMessage> Throttled(HttpClient http, int port)
        {
            HttpResponseMessage last = null!;
            for (var i = 0; i < 11; i++)
            {
                var m = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:" + port + HostApi.Prefix + "status");
                m.Headers.Add(WebPortal.CodeHeader, "WRONGONE");
                last = await http.SendAsync(m);
            }
            return last;
        }
    }
}
