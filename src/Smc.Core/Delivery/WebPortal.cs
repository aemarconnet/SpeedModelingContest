using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Smc.Core.Admin;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Timing;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// Pages a browser can open on the host, or on a station that keeps its results on its own PC
    /// (DESIGN.md 11.2), read-only by design:
    /// <list type="bullet">
    /// <item>"/": the live leaderboard, for anyone on the network (the same rows as the audience
    /// screen; nothing while frozen).</item>
    /// <item>"/status": the staff status page. Its data needs the view code that only the host's
    /// admin panel shows. It changes nothing: decisions stay in the admin panel on the host.</item>
    /// </list>
    /// Plain HTTP, like the rest of the host: the view code can be overheard on the network, which
    /// is why it opens nothing that changes results and isn't the event password.
    /// </summary>
    public sealed class WebPortal
    {
        public const string CodeHeader = "X-SMC-View-Code";
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
        private const int MaxFailures = 10;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);

        private readonly EventPackage ev;
        private readonly HostStore store;
        private readonly Func<DateTime> utcNow;
        private readonly Dictionary<string, List<DateTime>> failures = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
        private readonly object gate = new object();

        public WebPortal(EventPackage ev, HostStore store, string? viewCode = null, Func<DateTime>? utcNow = null)
        {
            this.ev = ev;
            this.store = store;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            ViewCode = Normalize(viewCode ?? NewCode());
        }

        /// <summary>The staff status page's code, "ABCD-EFGH": new each time the host starts.</summary>
        public string ViewCode { get; }

        public string ViewCodeShown => ViewCode.Substring(0, 4) + "-" + ViewCode.Substring(4);

        /// <summary>When the last result came in (the host sets it), for the status page.</summary>
        public DateTime? LastResultUtc { get; set; }

        public static string NewCode()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return new string(bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray()); // 256 % 32 == 0: no bias
        }

        private static string Normalize(string code) =>
            new string((code ?? "").ToUpperInvariant().Where(c => Alphabet.IndexOf(c) >= 0).ToArray());

        /// <summary>The response for a portal route, or null if the request isn't one (the station API takes it).</summary>
        public HttpResponseData? Handle(HttpRequestData r)
        {
            if (r.Method != "GET") return null;
            var path = r.Path.Split('?')[0];
            switch (path)
            {
                case "/":
                case "/index.html":
                    return Page("board.html");
                case "/status":
                case "/status.html":
                    return Page("status.html");
                case "/web/site.css":
                    return Asset("site.css", "text/css; charset=utf-8");
                case "/web/board.js":
                    return Asset("board.js", "text/javascript; charset=utf-8");
                case "/web/status.js":
                    return Asset("status.js", "text/javascript; charset=utf-8");
                case "/favicon.ico":
                    return HttpResponseData.Empty(204);
                case HostApi.Prefix + "public/board":
                    return Board(r);
                case HostApi.Prefix + "status":
                    return Status(r);
            }
            return path.StartsWith("/web/", StringComparison.Ordinal) ? Secure(HttpResponseData.Json(404, new { error = "not found" })) : null;
        }

        // ---------------------------------------------------------------- the public board

        private HttpResponseData Board(HttpRequestData r)
        {
            var snapshot = store.Snapshot();
            var body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
            {
                eventName = ev.Config.Name,
                parts = ev.Config.Stages.Count,
                frozen = snapshot.Frozen,
                rows = snapshot.Rows.Select(x => new
                {
                    rank = x.Rank,
                    tier = x.Tier,
                    tierRank = x.TierRank,
                    name = x.Name,
                    company = x.Company,
                    time = ContestClock.Format(x.TotalMs),
                    errorPct = Math.Round(x.ErrorPct, 4),
                    partsPassed = x.StagesPassed,
                }),
            }));
            string etag;
            using (var sha = SHA256.Create()) etag = "\"" + Convert.ToBase64String(sha.ComputeHash(body)).Substring(0, 22) + "\"";
            var response = r.Header("If-None-Match") == etag ? HttpResponseData.Empty(304) : new HttpResponseData { Status = 200, Body = body };
            response.Headers["ETag"] = etag;
            response.Headers["Cache-Control"] = "no-cache";
            return Secure(response);
        }

        // ---------------------------------------------------------------- the staff status

        private HttpResponseData Status(HttpRequestData r)
        {
            var now = utcNow();
            var who = string.IsNullOrEmpty(r.Remote) ? "?" : r.Remote;
            lock (gate)
            {
                if (failures.TryGetValue(who, out var list))
                {
                    list.RemoveAll(t => now - t > FailureWindow);
                    if (list.Count >= MaxFailures)
                        return NoStore(Secure(HttpResponseData.Json(429, new { error = "Too many wrong codes from this device: wait a few minutes." })));
                }
                var given = Normalize(r.Header(CodeHeader) ?? "");
                if (!FixedTimeEquals(given, ViewCode))
                {
                    if (given.Length > 0)
                    {
                        if (!failures.TryGetValue(who, out list)) failures[who] = list = new List<DateTime>();
                        list.Add(now);
                        Log.Warn("Status page: wrong view code from " + who);
                    }
                    return NoStore(Secure(HttpResponseData.Json(401, new { error = given.Length == 0 ? "The status page needs the code from the admin panel." : "That isn't the code the admin panel shows." })));
                }
            }

            var all = store.Store.LoadAll();
            var frozen = AdminState.Load(store.Store.Root).Frozen;
            int Count(AttemptStatus s) => all.Count(a => a.Status == s);
            object Brief(Attempt a) => new
            {
                name = a.Entrant.Name,
                company = a.Entrant.Company,
                station = a.StationId,
                status = StatusText(a.Status),
                tier = a.Final?.Tier ?? 0,
                time = a.Final != null ? ContestClock.Format(a.Final.TotalMs) : "",
                finishedAgo = Ago(now, a.FinishedUtc ?? a.StartedUtc),
                notes = a.Stages.SelectMany(s => s.IntegrityHard.Concat(s.Notes)).Concat(a.AdminNotes)
                            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(6).Select(n => Clip(n, 300)),
            };
            var beats = store.Stations.ToDictionary(x => x.StationId, StringComparer.OrdinalIgnoreCase);
            var body = new
            {
                eventName = ev.Config.Name,
                appVersion = AppInfo.Version,
                frozen,
                serverTime = now.ToString("o", CultureInfo.InvariantCulture),
                lastResultAgo = LastResult(all) is DateTime last ? Ago(now, last) : (int?)null,
                counts = new
                {
                    results = all.Count(a => a.Status != AttemptStatus.InProgress),
                    ranked = all.Count(Ranking.Leaderboard.IsRanked),
                    review = Count(AttemptStatus.NeedsReview),
                    disqualified = Count(AttemptStatus.DQIntegrity),
                    voided = Count(AttemptStatus.Voided),
                    aborted = Count(AttemptStatus.Aborted),
                },
                stations = store.StationsSeen.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(p => new { id = p.Key, ago = Ago(now, p.Value), now = beats.TryGetValue(p.Key, out var b) ? (b.IsFresh(now) ? b.Describe() : "no heartbeat") : "", results =all.Count(a => string.Equals(a.StationId, p.Key, StringComparison.OrdinalIgnoreCase) && a.Status != AttemptStatus.InProgress) }),
                review = all.Where(a => a.Status == AttemptStatus.NeedsReview || a.Status == AttemptStatus.DQIntegrity)
                    .OrderBy(a => a.FinishedUtc ?? a.StartedUtc).Select(Brief),
                reservations = store.OpenReservations().OrderBy(x => x.ReservedUtc)
                    .Select(x => new { name = x.Name, company = x.Company, station = x.StationId, ago = Ago(now, x.ReservedUtc) }),
                latest = all.Where(a => a.Status != AttemptStatus.InProgress)
                    .OrderByDescending(a => a.FinishedUtc ?? a.StartedUtc).Take(10).Select(Brief),
            };
            return NoStore(Secure(new HttpResponseData { Status = 200, Body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body)) }));
        }

        /// <summary>When a result last came in: the host sets it; a stand-alone station goes by its own attempts.</summary>
        private DateTime? LastResult(IEnumerable<Attempt> all)
        {
            if (LastResultUtc != null) return LastResultUtc;
            var done = all.Where(a => a.Status != AttemptStatus.InProgress).Select(a => a.FinishedUtc ?? a.StartedUtc).ToList();
            return done.Count > 0 ? done.Max() : (DateTime?)null;
        }

        private static string StatusText(AttemptStatus s)
        {
            switch (s)
            {
                case AttemptStatus.Graded: return "Graded";
                case AttemptStatus.NeedsReview: return "Held for review";
                case AttemptStatus.DQIntegrity: return "Disqualified";
                case AttemptStatus.Voided: return "Voided";
                case AttemptStatus.Aborted: return "Aborted";
                default: return "In progress";
            }
        }

        /// <summary>Seconds since, by the host's clock: a phone's wrong clock doesn't matter.</summary>
        private static int Ago(DateTime now, DateTime utc) => Math.Max(0, (int)(now - utc).TotalSeconds);

        private static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";

        private static bool FixedTimeEquals(string a, string b)
        {
            var diff = a.Length ^ b.Length;
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // ---------------------------------------------------------------- files

        private static HttpResponseData Page(string name) => Asset(name, "text/html; charset=utf-8");

        private static HttpResponseData Asset(string name, string type)
        {
            var bytes = Resource(name);
            if (bytes == null) return Secure(HttpResponseData.Json(404, new { error = "not found" }));
            var r = new HttpResponseData { Status = 200, ContentType = type, Body = bytes };
            r.Headers["Cache-Control"] = "no-cache";
            return Secure(r);
        }

        private static readonly Dictionary<string, byte[]?> Cache = new Dictionary<string, byte[]?>(StringComparer.Ordinal);

        private static byte[]? Resource(string name)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(name, out var cached)) return cached;
                using (var s = typeof(WebPortal).Assembly.GetManifestResourceStream("Smc.Web." + name))
                {
                    byte[]? bytes = null;
                    if (s != null)
                        using (var m = new MemoryStream())
                        {
                            s.CopyTo(m);
                            bytes = m.ToArray();
                        }
                    Cache[name] = bytes;
                    return bytes;
                }
            }
        }

        /// <summary>Scripts and styles only from the host itself; no framing, no sniffing, no referrer.</summary>
        private static HttpResponseData Secure(HttpResponseData r)
        {
            r.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            r.Headers["X-Content-Type-Options"] = "nosniff";
            r.Headers["Referrer-Policy"] = "no-referrer";
            r.Headers["X-Frame-Options"] = "DENY";
            return r;
        }

        private static HttpResponseData NoStore(HttpResponseData r)
        {
            r.Headers["Cache-Control"] = "no-store";
            return r;
        }
    }
}
