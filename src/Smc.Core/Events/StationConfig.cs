using System.IO;
using Newtonsoft.Json;

namespace Smc.Core.Events
{
    /// <summary>station.json beside the exe: this PC's identity and settings (DESIGN.md 4.3).</summary>
    public sealed class StationConfig
    {
        public const string FileName = "station.json";
        public const string StationRole = "station";
        public const string HostRole = "host";

        /// <summary>"station" (a contest PC) or "host" (receives results and shows the combined leaderboard).</summary>
        public string Role { get; set; } = StationRole;

        /// <summary>Unique per PC at an event (S1, S2...): it names where each result came from.</summary>
        public string StationId { get; set; } = "S1";

        /// <summary>Event folder, absolute or relative to the app folder.</summary>
        public string Event { get; set; } = "";

        /// <summary>Share of the screen width the station panel takes while modeling.</summary>
        public int DrawingWidthPct { get; set; } = 40;

        /// <summary>How results and registrations travel between PCs (DESIGN.md 10).</summary>
        public DeliveryConfig Delivery { get; set; } = new DeliveryConfig();

        /// <summary>The host's own settings (DESIGN.md 11).</summary>
        public HostConfig Host { get; set; } = new HostConfig();

        [JsonIgnore] public bool IsHost => string.Equals(Role, HostRole, System.StringComparison.OrdinalIgnoreCase);

        public static StationConfig? Load(string appFolder)
        {
            var path = Path.Combine(appFolder, FileName);
            if (!File.Exists(path)) return null;
            var settings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
            return JsonConvert.DeserializeObject<StationConfig>(File.ReadAllText(path), settings);
        }

        public void Save(string appFolder) =>
            File.WriteAllText(Path.Combine(appFolder, FileName), JsonConvert.SerializeObject(this, Formatting.Indented));

        public string EventFolder(string appFolder) => Path.GetFullPath(Path.Combine(appFolder, Event));
    }

    /// <summary>station.json "delivery" (DESIGN.md 4.3, 10).</summary>
    public sealed class DeliveryConfig
    {
        public const string Local = "local";
        public const string Server = "server";
        public const string SharedFolderMode = "sharedFolder";
        public const string Usb = "usb";

        /// <summary>local (this PC only), server (a host over the network), sharedFolder or usb.</summary>
        public string Mode { get; set; } = Local;

        /// <summary>The host, for server mode: "http://192.168.1.50:8765".</summary>
        public string ServerUrl { get; set; } = "";

        /// <summary>A folder every PC can reach, for sharedFolder mode (and a host that watches it).</summary>
        public string SharedFolder { get; set; } = "";

        /// <summary>The folder on the USB stick that holds the event's results.</summary>
        public string UsbFolderName { get; set; } = "SMC";

        /// <summary>A fixed folder used instead of looking for a removable drive (tests).</summary>
        public string UsbPath { get; set; } = "";

        /// <summary>
        /// "Search the network" asks only this address instead of broadcasting (tests: "127.0.0.1",
        /// so nothing leaves this PC).
        /// </summary>
        public string SearchAddress { get; set; } = "";

        public bool Is(string mode) => string.Equals(Mode, mode, System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>station.json "host" (DESIGN.md 11).</summary>
    public sealed class HostConfig
    {
        public int HttpPort { get; set; } = 8765;

        /// <summary>
        /// The address to listen on; empty means every network (the usual). "127.0.0.1" keeps the
        /// host to this PC, for tests (no firewall prompt).
        /// </summary>
        public string ListenAddress { get; set; } = "";

        /// <summary>
        /// The UDP port where a running host answers stations' "Search the network" (and where
        /// stations ask). 0 turns the answers off.
        /// </summary>
        public int DiscoveryPort { get; set; } = Smc.Core.Delivery.HostDiscovery.DefaultPort;

        /// <summary>
        /// A station that keeps its results on its own PC (delivery mode local) serves the browser
        /// pages (DESIGN.md 11.2) on <see cref="HttpPort"/>, so a one-PC contest can be followed
        /// from a phone. False turns that off. A host always serves them; other stations never do.
        /// </summary>
        public bool StationWebPages { get; set; } = true;
    }
}
