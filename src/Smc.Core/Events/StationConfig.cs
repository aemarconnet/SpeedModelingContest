using System.IO;
using Newtonsoft.Json;

namespace Smc.Core.Events
{
    /// <summary>station.json beside the exe: this PC's identity and settings (DESIGN.md 4.3).</summary>
    public sealed class StationConfig
    {
        public const string FileName = "station.json";

        public string StationId { get; set; } = "S1";

        /// <summary>Event folder, absolute or relative to the app folder.</summary>
        public string Event { get; set; } = "";

        /// <summary>Share of the screen width the station panel takes while modeling.</summary>
        public int DrawingWidthPct { get; set; } = 40;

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
}
