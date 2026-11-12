using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Smc.Core.Events;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// A station's heartbeat (DESIGN.md 11.4): every 10 s it tells the host what it is doing, so
    /// staff see every PC from the host. It carries no contact details and no result.
    /// </summary>
    public sealed class StationBeat
    {
        public const string Idle = "idle";
        public const string Registering = "registering";
        public const string Brainstorm = "brainstorm";
        public const string Modeling = "modeling";
        public const string Grading = "grading";
        public const string Paused = "paused";

        /// <summary>A station silent for longer than this is shown as away.</summary>
        public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(35);

        public string StationId { get; set; } = "";
        public string Pc { get; set; } = "";
        public string State { get; set; } = Idle;

        /// <summary>The participant's name while someone is at the station, else "".</summary>
        public string Entrant { get; set; } = "";

        /// <summary>The part being modeled (1-based), 0 when none.</summary>
        public int Part { get; set; }
        public int Parts { get; set; }
        public long ClockMs { get; set; }

        /// <summary>Results this station still holds for the host.</summary>
        public int Waiting { get; set; }
        public string AppVersion { get; set; } = "";

        // Filled in by the host.
        public DateTime SeenUtc { get; set; }
        public string Address { get; set; } = "";

        [JsonIgnore] public bool MidAttempt => State == Brainstorm || State == Modeling || State == Grading || State == Paused;

        public bool IsFresh(DateTime nowUtc) => nowUtc - SeenUtc <= Fresh;

        /// <summary>What the station is doing, for staff: "modeling part 2 of 3 · 4:12 · Jane Doe".</summary>
        public string Describe()
        {
            string what;
            switch (State)
            {
                case Idle: what = "waiting for the next person"; break;
                case Registering: what = "someone is registering"; break;
                case Brainstorm: what = "brainstorm before part " + Part; break;
                case Modeling: what = "modeling part " + Part + (Parts > 1 ? " of " + Parts : ""); break;
                case Grading: what = "grading part " + Part; break;
                case Paused: what = "attempt paused (between parts, or it needs staff)"; break;
                default: what = State; break;
            }
            if (State == Modeling || State == Grading) what += " · " + Timing.ContestClock.Format(TimeSpan.FromMilliseconds(ClockMs));
            if (Entrant.Length > 0) what += " · " + Entrant;
            if (Waiting > 0) what += " · " + Waiting + " result(s) not sent yet";
            return what;
        }
    }

    /// <summary>The host's answer to a heartbeat.</summary>
    public sealed class BeatAnswer
    {
        public string EventId { get; set; } = "";
        public string AppVersion { get; set; } = "";
        public DateTime Utc { get; set; }
    }

    /// <summary>
    /// The host's join code (DESIGN.md 11.3), kept beside its data so a host that crashed can come
    /// back with the same code. One code for the host, whichever exam is active.
    /// </summary>
    public sealed class JoinCodeFile
    {
        public const string FileName = "host-join.json";

        public string Code { get; set; } = "";

        /// <summary>The app restarted itself (settings, another exam): keep the code without asking.</summary>
        public bool KeepOnce { get; set; }

        private static string PathIn(string dataFolder) => Path.Combine(dataFolder, FileName);

        public static JoinCodeFile? Load(string dataFolder)
        {
            try
            {
                var path = PathIn(dataFolder);
                if (!File.Exists(path)) return null;
                var f = JsonConvert.DeserializeObject<JoinCodeFile>(File.ReadAllText(path));
                return f != null && JoinProtocol.Normalize(f.Code).Length >= 8 ? f : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Log.Warn("Couldn't read " + FileName + ": " + ex.Message);
                return null;
            }
        }

        public void Save(string dataFolder)
        {
            Directory.CreateDirectory(dataFolder);
            DeliveryPaths.WriteAtomic(PathIn(dataFolder), System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this, Formatting.Indented)));
        }

        public static string NewCode() => WebPortal.NewCode();
    }

    /// <summary>One exam a host could run: a folder under events\ (DESIGN.md 11.5).</summary>
    public sealed class ExamEntry
    {
        /// <summary>As station.json names it: "events\expo-2026".</summary>
        public string Folder { get; set; } = "";
        public string EventId { get; set; } = "";
        public string Name { get; set; } = "";
        public int Parts { get; set; }
        public bool IsSealed { get; set; }
        public bool OpensWithoutPassword { get; set; }
        public bool IsActive { get; set; }

        public string Describe() =>
            Name + "  ·  " + Parts + (Parts == 1 ? " part" : " parts") + "  ·  " + Folder +
            (!IsSealed ? "  ·  not sealed (rehearsal)" : OpensWithoutPassword ? "" : "  ·  asks for its password") + (IsActive ? "  ·  ACTIVE" : "");
    }

    public static class ExamCatalog
    {
        public const string EventsFolder = "events";

        /// <summary>Every usable exam under the app's events folder, by name. Kept-aside copies are skipped.</summary>
        public static List<ExamEntry> List(string appFolder, string? activeFolder)
        {
            var list = new List<ExamEntry>();
            var root = Path.Combine(appFolder, EventsFolder);
            if (!Directory.Exists(root)) return list;
            var active = string.IsNullOrWhiteSpace(activeFolder) ? "" : Path.GetFullPath(Path.Combine(appFolder, activeFolder)).TrimEnd('\\', '/');
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.IndexOf(EventSealer.ReplacedSuffix, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                try
                {
                    var p = EventPackage.Load(dir);
                    list.Add(new ExamEntry
                    {
                        Folder = EventsFolder + "\\" + name,
                        EventId = p.Config.EventId,
                        Name = p.Config.Name,
                        Parts = p.Config.Stages.Count,
                        IsSealed = p.IsSealed,
                        OpensWithoutPassword = !p.IsSealed || p.HasUnlockFile,
                        IsActive = string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), active, StringComparison.OrdinalIgnoreCase),
                    });
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
                {
                    Log.Warn("Exam list: " + dir + " isn't a usable event: " + ex.Message);
                }
            }
            return list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }
}
