using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Smc.Core.Ranking;

namespace Smc.Core.Delivery
{
    /// <summary>What a delivery attempt came to (DESIGN.md 10).</summary>
    public enum DeliveryOutcome
    {
        Delivered,

        /// <summary>Not now (host or share unreachable, busy): try again later.</summary>
        Retry,

        /// <summary>The host refused the package itself (changed, another event's): retrying won't help.</summary>
        Rejected,
    }

    /// <summary>A station talking to the host (DESIGN.md 11). Every request is signed with the event's network key.</summary>
    public sealed class ServerClient : IDisposable
    {
        private static readonly TimeSpan QuickTimeout = TimeSpan.FromSeconds(4);   // registration: a participant is waiting
        private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(120);
        private readonly HttpClient http;
        private readonly byte[] key;
        private readonly string stationId;

        public ServerClient(string serverUrl, byte[] networkKey, string stationId)
        {
            if (!Uri.TryCreate(serverUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("The host address '" + serverUrl + "' isn't an http:// address.");
            BaseUri = baseUri;
            key = networkKey;
            this.stationId = stationId;
            http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.ExpectContinue = false;
        }

        public Uri BaseUri { get; }

        public async Task<Reservation> ReserveAsync(Registration r)
        {
            try
            {
                using (var response = await SendAsync(HttpMethod.Post, "registrations", Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(r)), "application/json", QuickTimeout).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.Created || response.StatusCode == HttpStatusCode.OK) return Reservation.Reserved;
                    if (response.StatusCode == HttpStatusCode.Conflict) return Reservation.Duplicate;
                    Log.Warn("Host answered " + (int)response.StatusCode + " to a registration: going by this station's records");
                    return Reservation.Unreachable;
                }
            }
            catch (Exception ex) when (IsNetwork(ex))
            {
                Log.Warn("Host " + BaseUri + " unreachable for a registration (" + Reason(ex) + "): going by this station's records");
                return Reservation.Unreachable;
            }
        }

        public async Task ReleaseAsync(string attemptId)
        {
            try
            {
                using (await SendAsync(HttpMethod.Delete, "registrations/" + attemptId, null, null, QuickTimeout).ConfigureAwait(false)) { }
            }
            catch (Exception ex) when (IsNetwork(ex))
            {
                Log.Warn("Couldn't release registration " + attemptId + " at the host: " + Reason(ex));
            }
        }

        public DeliveryOutcome PutAttempt(string attemptId, byte[] package)
        {
            try
            {
                using (var response = SendAsync(HttpMethod.Put, "attempts/" + attemptId, package, "application/octet-stream", UploadTimeout).GetAwaiter().GetResult())
                {
                    var code = (int)response.StatusCode;
                    if (code == 200 || code == 201) return DeliveryOutcome.Delivered;
                    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (code == 422) { Log.Error("The host refused result " + attemptId + ": " + text); return DeliveryOutcome.Rejected; }
                    Log.Warn("Host answered " + code + " to result " + attemptId + ": " + text);
                    return DeliveryOutcome.Retry;
                }
            }
            catch (Exception ex) when (IsNetwork(ex))
            {
                Log.Warn("Result " + attemptId + " not delivered yet (" + Reason(ex) + ")");
                return DeliveryOutcome.Retry;
            }
        }

        /// <summary>The host's leaderboard; null if unchanged since <paramref name="etag"/>. Throws if unreachable.</summary>
        public async Task<(Admin.LeaderboardSnapshot? Board, string? ETag)> LeaderboardAsync(string? etag)
        {
            using (var response = await SendAsync(HttpMethod.Get, "leaderboard", null, null, QuickTimeout, etag).ConfigureAwait(false))
            {
                var tag = response.Headers.ETag?.ToString();
                if (response.StatusCode == HttpStatusCode.NotModified) return (null, tag ?? etag);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return (JsonConvert.DeserializeObject<Admin.LeaderboardSnapshot>(json) ?? new Admin.LeaderboardSnapshot(), tag);
            }
        }

        /// <summary>
        /// Sends this station's heartbeat (DESIGN.md 11.4). Null when the host didn't answer, or is
        /// an older version without heartbeats; neither is an error.
        /// </summary>
        public async Task<BeatAnswer?> BeatAsync(StationBeat beat)
        {
            try
            {
                using (var response = await SendAsync(HttpMethod.Post, "heartbeat", Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(beat)), "application/json", QuickTimeout).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK) return null;
                    return JsonConvert.DeserializeObject<BeatAnswer>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                }
            }
            catch (Exception ex) when (IsNetwork(ex) || ex is JsonException)
            {
                return null;
            }
        }

        /// <summary>The host's event ID, to check a station is talking to the right host. Throws if unreachable.</summary>
        public async Task<string> HealthEventIdAsync()
        {
            using (var response = await SendAsync(HttpMethod.Get, "health", null, null, QuickTimeout).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonConvert.DeserializeAnonymousType(json, new { eventId = "" })?.eventId ?? "";
            }
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, byte[]? body, string? contentType, TimeSpan timeout, string? etag = null)
        {
            var uri = new Uri(BaseUri, HostApi.Prefix.TrimStart('/') + route);
            var request = new HttpRequestMessage(method, uri);
            var bytes = body ?? Array.Empty<byte>();
            if (body != null)
            {
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/octet-stream");
            }
            request.Headers.Add(RequestSignature.Header, RequestSignature.Sign(key, method.Method, uri.PathAndQuery, bytes));
            request.Headers.Add(RequestSignature.StationHeader, stationId);
            if (etag != null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using (var cts = new CancellationTokenSource(timeout))
                return await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }

        private static bool IsNetwork(Exception ex) =>
            ex is HttpRequestException || ex is TaskCanceledException || ex is OperationCanceledException || ex is WebException
            || ex is System.IO.IOException || ex is System.Net.Sockets.SocketException;

        private static string Reason(Exception ex) => ex is TaskCanceledException || ex is OperationCanceledException ? "no answer in time" : (ex.InnerException?.Message ?? ex.Message);

        public void Dispose() => http.Dispose();
    }
}
