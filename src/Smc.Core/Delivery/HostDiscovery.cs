using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Smc.Core.Delivery
{
    /// <summary>One of this PC's network addresses, for the host's set-up screen.</summary>
    public sealed class LocalAddress
    {
        public LocalAddress(IPAddress address, IPAddress mask, string adapter, bool hasGateway)
        {
            Address = address;
            Mask = mask;
            Adapter = adapter;
            HasGateway = hasGateway;
        }

        public IPAddress Address { get; }
        public IPAddress Mask { get; }
        public string Adapter { get; }

        /// <summary>The adapter has a default gateway: most likely the venue's network.</summary>
        public bool HasGateway { get; }

        public IPAddress Broadcast => HostDiscovery.BroadcastOf(Address, Mask);
    }

    /// <summary>A host that answered a search (DESIGN.md 11.1).</summary>
    public sealed class FoundHost
    {
        public string Url { get; set; } = "";
        public string Address { get; set; } = "";
        public string PcName { get; set; } = "";
        public string EventId { get; set; } = "";
        public string EventName { get; set; } = "";
        public string AppVersion { get; set; } = "";

        /// <summary>The host proved it holds this station's event key: the same event, unlocked.</summary>
        public bool SameEvent { get; set; }
    }

    /// <summary>
    /// Finding the host on the local network (DESIGN.md 11.1). A station broadcasts a small UDP
    /// question on the discovery port; each running, unlocked host answers with its event and port,
    /// plus an HMAC of the station's random nonce made with the event's network key. A station can
    /// then tell its own event's host from another event's, or from something pretending to be one.
    /// </summary>
    public static class HostDiscovery
    {
        public const int DefaultPort = 8766;
        internal const string Question = "find-host";
        internal const string Answer = "host";

        /// <summary>Questions are padded to this, so an answer is never much bigger than its question.</summary>
        internal const int MinQuestionBytes = 384;
        internal const int MaxPacketBytes = 2048;

        internal sealed class Packet
        {
            [JsonProperty("smc")] public string Kind { get; set; } = "";
            [JsonProperty("v")] public int Version { get; set; } = 1;
            [JsonProperty("nonce")] public string Nonce { get; set; } = "";
            [JsonProperty("eventId", NullValueHandling = NullValueHandling.Ignore)] public string? EventId { get; set; }
            [JsonProperty("eventName", NullValueHandling = NullValueHandling.Ignore)] public string? EventName { get; set; }
            [JsonProperty("port", NullValueHandling = NullValueHandling.Ignore)] public int? Port { get; set; }
            [JsonProperty("pc", NullValueHandling = NullValueHandling.Ignore)] public string? Pc { get; set; }
            [JsonProperty("app", NullValueHandling = NullValueHandling.Ignore)] public string? App { get; set; }
            [JsonProperty("proof", NullValueHandling = NullValueHandling.Ignore)] public string? Proof { get; set; }
            [JsonProperty("pad", NullValueHandling = NullValueHandling.Ignore)] public string? Pad { get; set; }
        }

        internal static string Proof(byte[] networkKey, string nonce, string eventId, int port)
        {
            using (var h = new HMACSHA256(networkKey))
                return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes("smc host discovery v1\n" + nonce + "\n" + eventId + "\n" + port)));
        }

        /// <summary>This PC's IPv4 addresses on adapters that are up (no loopback, no tunnels), the likeliest first.</summary>
        public static List<LocalAddress> LocalAddresses()
        {
            var list = new List<LocalAddress>();
            NetworkInterface[] adapters;
            try { adapters = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (NetworkInformationException) { return list; }
            foreach (var nic in adapters)
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }
                var gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var u in props.UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                    var b = u.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // no DHCP answer: not a usable network
                    list.Add(new LocalAddress(u.Address, u.IPv4Mask ?? IPAddress.Parse("255.255.255.0"), nic.Name, gateway));
                }
            }
            return list.OrderByDescending(a => a.HasGateway).ThenBy(a => a.Adapter, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The directed broadcast address of a network (192.168.1.23/24 gives 192.168.1.255).</summary>
        public static IPAddress BroadcastOf(IPAddress address, IPAddress mask)
        {
            var a = address.GetAddressBytes();
            var m = mask.GetAddressBytes();
            var b = new byte[4];
            for (var i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
            return new IPAddress(b);
        }

        /// <summary>
        /// Asks the network for hosts and collects the answers for <paramref name="wait"/>.
        /// <paramref name="onlyAt"/> asks one address instead of broadcasting (tests use 127.0.0.1,
        /// so nothing listens beyond this PC). Never throws for network trouble: it finds nothing. <paramref name="quiet"/>
        /// logs nothing when nothing answers (a station that keeps looking).
        /// </summary>
        public static async Task<List<FoundHost>> SearchAsync(byte[] networkKey, int port, TimeSpan wait, string? onlyAt = null, CancellationToken cancel = default, bool quiet = false)
        {
            var found = new Dictionary<string, FoundHost>(StringComparer.OrdinalIgnoreCase);
            var nonce = Convert.ToBase64String(Seal16());
            var question = new Packet { Kind = Question, Nonce = nonce };
            question.Pad = new string('.', Math.Max(0, MinQuestionBytes - JsonConvert.SerializeObject(question).Length)); // the "pad" key itself adds a few more
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(question));

            var targeted = !string.IsNullOrWhiteSpace(onlyAt);
            var targets = targeted
                ? new List<IPAddress> { IPAddress.Parse(onlyAt!.Trim()) }
                : new[] { IPAddress.Broadcast }.Concat(LocalAddresses().Select(a => a.Broadcast)).Distinct().ToList();
            try
            {
                using (var udp = new UdpClient(new IPEndPoint(targeted ? IPAddress.Loopback : IPAddress.Any, 0)) { EnableBroadcast = !targeted })
                {
                    // A PC with nothing listening answers "port unreachable", which would end the wait early.
                    const int SIO_UDP_CONNRESET = -1744830452;
                    try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch (SocketException) { }
                    foreach (var t in targets)
                    {
                        try { await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(t, port)).ConfigureAwait(false); }
                        catch (SocketException ex) { Log.Warn("Host search: couldn't ask " + t + ": " + ex.Message); }
                    }
                    var until = DateTime.UtcNow + wait;
                    while (true)
                    {
                        var left = until - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero || cancel.IsCancellationRequested) break;
                        var receive = udp.ReceiveAsync();
                        if (await Task.WhenAny(receive, Task.Delay(left, cancel)).ConfigureAwait(false) != receive) break;
                        UdpReceiveResult r;
                        try { r = await receive.ConfigureAwait(false); }
                        catch (SocketException) { continue; } // e.g. "port unreachable" from a PC with nothing listening
                        var host = Read(r.Buffer, r.RemoteEndPoint, nonce, networkKey);
                        if (host != null && !found.ContainsKey(host.Url)) found[host.Url] = host;
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is TaskCanceledException)
            {
                Log.Warn("Host search failed: " + ex.Message);
            }
            if (!quiet || found.Count > 0)
                Log.Info("Host search on port " + port + (targeted ? " at " + onlyAt : "") + ": " + found.Count + " found" +
                     (found.Count > 0 ? " (" + string.Join(", ", found.Values.Select(h => h.Url + " " + h.EventId + (h.SameEvent ? "" : " [other]"))) + ")" : ""));
            return found.Values.OrderByDescending(h => h.SameEvent).ThenBy(h => h.Url, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static FoundHost? Read(byte[] buffer, IPEndPoint from, string nonce, byte[] networkKey)
        {
            if (buffer.Length > MaxPacketBytes) return null;
            Packet? p;
            try { p = JsonConvert.DeserializeObject<Packet>(Encoding.UTF8.GetString(buffer)); }
            catch (JsonException) { return null; }
            if (p == null || p.Kind != Answer || p.Nonce != nonce || p.Port == null || p.Port <= 0 || p.Port > 65535 || string.IsNullOrEmpty(p.EventId)) return null;
            var expected = Proof(networkKey, nonce, p.EventId!, p.Port.Value);
            var same = p.Proof != null && FixedTimeEquals(expected, p.Proof);
            var address = from.Address.ToString();
            return new FoundHost
            {
                Url = "http://" + address + ":" + p.Port.Value,
                Address = address,
                PcName = Clip(p.Pc, 64),
                EventId = Clip(p.EventId, 64),
                EventName = Clip(p.EventName, 120),
                AppVersion = Clip(p.App, 32),
                SameEvent = same,
            };
        }

        private static string Clip(string? s, int max) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max);

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static byte[] Seal16()
        {
            var b = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }
    }

    /// <summary>
    /// The host's side of <see cref="HostDiscovery"/>: answers stations' questions on the discovery
    /// port while the host runs. It binds the same address as the host's HTTP server.
    /// </summary>
    public sealed class HostBeacon : IDisposable
    {
        private readonly UdpClient udp;
        private readonly byte[] networkKey;
        private readonly string eventId;
        private readonly string eventName;
        private readonly int httpPort;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        /// <param name="listenAddress">Empty: every network. "127.0.0.1": this PC only (tests).</param>
        public HostBeacon(int port, string listenAddress, byte[] networkKey, string eventId, string eventName, int httpPort)
        {
            var address = string.IsNullOrWhiteSpace(listenAddress) ? IPAddress.Any : IPAddress.Parse(listenAddress.Trim());
            udp = new UdpClient(new IPEndPoint(address, port));
            // Without this, an ICMP "port unreachable" for an earlier answer ends the next receive.
            const int SIO_UDP_CONNRESET = -1744830452;
            try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch (SocketException) { }
            this.networkKey = networkKey;
            this.eventId = eventId;
            this.eventName = eventName;
            this.httpPort = httpPort;
        }

        public int Port => ((IPEndPoint)udp.Client.LocalEndPoint).Port;

        /// <summary>Questions answered so far (for the log and tests).</summary>
        public int Answered { get; private set; }

        public void Start() => _ = Task.Run(LoopAsync);

        private async Task LoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException ex)
                {
                    if (stop.IsCancellationRequested) return;
                    Log.Warn("Host search answers: " + ex.Message);
                    continue;
                }
                try
                {
                    var reply = Reply(r.Buffer);
                    if (reply == null) continue;
                    await udp.SendAsync(reply, reply.Length, r.RemoteEndPoint).ConfigureAwait(false);
                    Answered++;
                }
                catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException)
                {
                    if (stop.IsCancellationRequested) return;
                    Log.Warn("Couldn't answer a host search from " + r.RemoteEndPoint + ": " + ex.Message);
                }
            }
        }

        private byte[]? Reply(byte[] buffer)
        {
            if (buffer.Length < HostDiscovery.MinQuestionBytes || buffer.Length > HostDiscovery.MaxPacketBytes) return null;
            HostDiscovery.Packet? q;
            try { q = JsonConvert.DeserializeObject<HostDiscovery.Packet>(Encoding.UTF8.GetString(buffer)); }
            catch (JsonException) { return null; }
            if (q == null || q.Kind != HostDiscovery.Question || q.Nonce.Length < 16 || q.Nonce.Length > 64) return null;
            var answer = new HostDiscovery.Packet
            {
                Kind = HostDiscovery.Answer,
                Nonce = q.Nonce,
                EventId = eventId,
                EventName = eventName.Length > 120 ? eventName.Substring(0, 120) : eventName,
                Port = httpPort,
                Pc = Smc.Core.Events.StationConfig.ThisPc,
                App = AppInfo.Version,
                Proof = HostDiscovery.Proof(networkKey, q.Nonce, eventId, httpPort),
            };
            return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(answer));
        }

        public void Dispose()
        {
            stop.Cancel();
            udp.Dispose();
        }
    }
}
