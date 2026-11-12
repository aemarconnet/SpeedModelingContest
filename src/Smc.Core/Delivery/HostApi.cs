using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Smc.Core.Events;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// The host's routes (DESIGN.md 11). Everything but /health needs a valid X-SMC-Signature made
    /// with the event's network key, so only stations unlocked for this event can register or post.
    /// </summary>
    public sealed class HostApi
    {
        public const string Prefix = "/api/v1/";
        private readonly EventPackage ev;
        private readonly HostStore store;
        private readonly byte[] key;

        public HostApi(EventPackage ev, HostStore store, string? viewCode = null)
        {
            this.ev = ev;
            this.store = store;
            key = ev.NetworkKey;
            Portal = new WebPortal(ev, store, viewCode);
        }

        /// <summary>The browser pages: the public leaderboard and the staff status page (DESIGN.md 11.2).</summary>
        public WebPortal Portal { get; }

        /// <summary>Set while the host lets PCs join with its join code (DESIGN.md 11.3). Can be swapped for a new code.</summary>
        public JoinService? Join { get; set; }

        /// <summary>Raised after a result was taken in (new or updated), for the host screen.</summary>
        public event Action<IngestOutcome>? Ingested;

        public HttpResponseData Handle(HttpRequestData r)
        {
            var path = r.Path.Split('?')[0];
            if (r.Method == "GET" && path == Prefix + "health")
                return HttpResponseData.Json(200, new { eventId = ev.Config.EventId, eventName = ev.Config.Name, appVersion = AppInfo.Version, attempts = store.Store.LoadAll().Count });

            // Browser pages: read-only, outside the stations' signed API.
            if (Portal.Handle(r) is HttpResponseData page) return page;

            // A PC joining with the join code has no event yet, so it can't sign (DESIGN.md 11.3).
            if (Join?.Handle(r) is HttpResponseData joined) return joined;

            if (!RequestSignature.Verify(key, r.Method, r.Path, r.Body, r.Header(RequestSignature.Header)))
            {
                Log.Warn("Host: refused " + r.Method + " " + path + " from " + r.Remote + " (station " + r.Header(RequestSignature.StationHeader) + "): bad signature (another event, or not unlocked)");
                return HttpResponseData.Json(401, new { error = "This host runs event '" + ev.Config.EventId + "'; the request wasn't signed for it." });
            }
            var station = r.Header(RequestSignature.StationHeader) ?? "";
            store.Seen(station, DateTime.UtcNow);

            if (r.Method == "POST" && path == Prefix + "heartbeat")
            {
                var beat = JsonConvert.DeserializeObject<StationBeat>(Encoding.UTF8.GetString(r.Body));
                if (beat == null) return HttpResponseData.Json(400, new { error = "no heartbeat" });
                beat.StationId = station; // the signed header, not the body
                store.Beat(beat, DateTime.UtcNow, r.Remote);
                return HttpResponseData.Json(200, new BeatAnswer { EventId = ev.Config.EventId, AppVersion = AppInfo.Version, Utc = DateTime.UtcNow });
            }

            if (r.Method == "POST" && path == Prefix + "registrations")
            {
                var reg = JsonConvert.DeserializeObject<Registration>(Encoding.UTF8.GetString(r.Body));
                if (reg == null) return HttpResponseData.Json(400, new { error = "no registration" });
                var result = store.Reserve(reg);
                Log.Info("Host: registration for attempt " + reg.AttemptId + " (" + reg.Name + ", station " + reg.StationId + "): " + result);
                return result == Reservation.Reserved ? HttpResponseData.Json(201, new { reserved = true }) : HttpResponseData.Json(409, new { reserved = false });
            }

            if (r.Method == "DELETE" && path.StartsWith(Prefix + "registrations/", StringComparison.Ordinal))
            {
                store.Release(path.Substring((Prefix + "registrations/").Length));
                return HttpResponseData.Empty(204);
            }

            if (r.Method == "PUT" && path.StartsWith(Prefix + "attempts/", StringComparison.Ordinal))
            {
                var id = path.Substring((Prefix + "attempts/").Length);
                var outcome = store.Ingest(id, r.Body, "station " + station + " (" + r.Remote + ")");
                if (outcome.Result == IngestResult.New || outcome.Result == IngestResult.Updated) Ingested?.Invoke(outcome);
                var status = outcome.Result == IngestResult.New ? 201 : outcome.Result == IngestResult.Rejected ? 422 : outcome.Result == IngestResult.Busy ? 503 : 200;
                return HttpResponseData.Json(status, new { result = outcome.Result.ToString(), message = outcome.Message });
            }

            if (r.Method == "GET" && path == Prefix + "leaderboard")
            {
                var body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(store.Snapshot()));
                string etag;
                using (var sha = SHA256.Create()) etag = "\"" + Convert.ToBase64String(sha.ComputeHash(body)).Substring(0, 22) + "\"";
                if (r.Header("If-None-Match") == etag)
                {
                    var unchanged = HttpResponseData.Empty(304);
                    unchanged.Headers["ETag"] = etag;
                    return unchanged;
                }
                var ok = new HttpResponseData { Status = 200, Body = body };
                ok.Headers["ETag"] = etag;
                return ok;
            }

            return HttpResponseData.Json(404, new { error = "no such route: " + r.Method + " " + path });
        }
    }
}
