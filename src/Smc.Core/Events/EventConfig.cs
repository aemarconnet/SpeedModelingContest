using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Smc.Core.Grading;

namespace Smc.Core.Events
{
    public sealed class StageConfig
    {
        public string Title { get; set; } = "";

        /// <summary>PDF drawing, relative to the event folder.</summary>
        public string Drawing { get; set; } = "";

        /// <summary>Key part (.SLDPRT), relative to the event folder.</summary>
        public string Key { get; set; } = "";

        public string MaterialHint { get; set; } = "";

        /// <summary>
        /// Brainstorm before this part, in seconds; null = the event's
        /// <see cref="EventConfig.BrainstormSec"/> for the first part, none for later parts.
        /// </summary>
        public int? BrainstormSec { get; set; }
    }

    public sealed class IntegrityConfig
    {
        public List<string> ForbiddenFeatureTypes { get; set; } = new List<string> { "BaseBody", "Stock", "Imported" };
        public int MinPlausibleSeconds { get; set; } = 120;
    }

    /// <summary>
    /// event.json (DESIGN.md 4.1). M2 reads drawings and keys as plain files;
    /// M3 adds the sealed (encrypted) package.
    /// </summary>
    public sealed class EventConfig
    {
        public const string FileName = "event.json";

        public int Schema { get; set; } = 1;
        public string EventId { get; set; } = "";
        public string Name { get; set; } = "";
        public List<StageConfig> Stages { get; set; } = new List<StageConfig>();

        /// <summary>Limit on total modeling time across stages; 0 = none (Q4: total).</summary>
        public int TimeLimitSec { get; set; }

        public List<int> TimeWarningsSec { get; set; } = new List<int> { 300, 60 };

        /// <summary>
        /// Brainstorm (Model Mania style): seconds to study the drawing before SolidWorks
        /// opens and the clock starts; 0 = none. Applies to the first part; a part can
        /// override it with <see cref="StageConfig.BrainstormSec"/>. Not counted in the time.
        /// </summary>
        public int BrainstormSec { get; set; }

        /// <summary>
        /// Silently screenshot SolidWorks each time the participant finishes a sketch or adds
        /// a feature (and at submit), then make a short process video of the attempt
        /// (DESIGN.md 5.4). On unless the event turns it off.
        /// </summary>
        public bool RecordProcess { get; set; } = true;

        public TierThresholds Tiers { get; set; } = new TierThresholds();

        /// <summary>Optional part template, relative to the event folder; empty = SolidWorks default.</summary>
        public string Template { get; set; } = "";

        public bool RevealMassOnResult { get; set; }
        public string? ConsentText { get; set; }
        public IntegrityConfig Integrity { get; set; } = new IntegrityConfig();

        [JsonIgnore] public string Folder { get; private set; } = "";

        public static EventConfig Load(string folder)
        {
            var full = Path.GetFullPath(folder);
            var path = Path.Combine(full, FileName);
            if (!File.Exists(path)) throw new InvalidDataException("No " + FileName + " in " + full + ".");
            EventConfig config;
            try
            {
                // Replace: lists in the file must replace the defaults, not be appended to them.
                var settings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
                config = JsonConvert.DeserializeObject<EventConfig>(File.ReadAllText(path), settings) ?? throw new InvalidDataException("empty");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(FileName + " is not valid: " + ex.Message, ex);
            }
            config.Folder = full;
            config.Validate();
            return config;
        }

        public void Save(string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, FileName), JsonConvert.SerializeObject(this, Formatting.Indented));
            Folder = Path.GetFullPath(folder);
        }

        public string Resolve(string relative) => Path.GetFullPath(Path.Combine(Folder, relative));

        [JsonIgnore] public string? TemplatePath => string.IsNullOrWhiteSpace(Template) ? null : Resolve(Template);

        /// <summary>Brainstorm seconds before part <paramref name="stageIndex"/> (0-based).</summary>
        public int BrainstormFor(int stageIndex) =>
            Math.Max(0, Stages[stageIndex].BrainstormSec ?? (stageIndex == 0 ? BrainstormSec : 0));

        /// <summary>README.TXT from the event folder, else beside the exe (DESIGN.md 4.4).</summary>
        public string InstructionsText(string appFolder)
        {
            foreach (var candidate in new[] { Path.Combine(Folder, "README.TXT"), Path.Combine(appFolder, "README.TXT") })
            {
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
            }
            return "Model the part shown in the drawing. Press SUBMIT when you are done.";
        }

        private void Validate()
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(EventId)) problems.Add("eventId is empty");
            if (EventId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) problems.Add("eventId can't be used as a folder name");
            if (Stages.Count == 0) problems.Add("no stages");
            for (var i = 0; i < Stages.Count; i++)
            {
                var s = Stages[i];
                if (!File.Exists(Resolve(s.Drawing))) problems.Add("stage " + (i + 1) + " drawing not found: " + s.Drawing);
                if (!File.Exists(Resolve(s.Key))) problems.Add("stage " + (i + 1) + " key not found: " + s.Key);
            }
            if (TemplatePath != null && !File.Exists(TemplatePath)) problems.Add("template not found: " + Template);
            if (TimeLimitSec < 0) problems.Add("timeLimitSec is negative");
            if (BrainstormSec < 0 || Stages.Any(s => s.BrainstormSec < 0)) problems.Add("brainstormSec is negative");
            if (problems.Count > 0) throw new InvalidDataException("Event '" + Folder + "': " + string.Join("; ", problems) + ".");
            if (string.IsNullOrWhiteSpace(Name)) Name = EventId;
            // A warning at or above the limit would fire the moment the clock starts.
            TimeWarningsSec = TimeWarningsSec.Where(w => w > 0 && (TimeLimitSec == 0 || w < TimeLimitSec))
                .Distinct().OrderByDescending(w => w).ToList();
        }
    }
}
