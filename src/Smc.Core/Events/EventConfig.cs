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
    /// event.json (DESIGN.md 4.1). A plain event (development, rehearsal) names drawings and
    /// keys as ordinary files; a sealed one (made by Prepare Event, DESIGN.md 4.2) names
    /// encrypted files and carries the password check. <see cref="EventPackage"/> reads both.
    /// </summary>
    public sealed class EventConfig
    {
        public const string FileName = "event.json";
        public const string SecretsFileName = "event.sealed";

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

        /// <summary>
        /// After registering, a participant may load their own SolidWorks settings (a Copy
        /// Settings Wizard file) or set SolidWorks up by hand for <see cref="SettingsSetupSec"/>;
        /// the station puts its own settings back before the next person (DESIGN.md 5.5).
        /// </summary>
        public bool PersonalSettings { get; set; } = true;

        /// <summary>Hands-on settings time in seconds; 0 offers only the file. Not counted in the time.</summary>
        public int SettingsSetupSec { get; set; } = 180;

        /// <summary>
        /// While the station runs, SolidWorks starts with every add-in off except 3Dconnexion's
        /// (space mouse); the PC's own choice is put back when the station closes.
        /// </summary>
        public bool ContestAddIns { get; set; } = true;

        /// <summary>
        /// While the station runs, SolidWorks starts from its factory settings, the same for
        /// everyone on every PC (asked by Alex 2026-12-10). This PC's own settings are copied
        /// first; when the station closes it asks whether to put them back (DESIGN.md 5.5).
        /// False: SolidWorks runs with this PC's own settings, which are put back when it closes.
        /// </summary>
        public bool FactorySettings { get; set; } = true;

        /// <summary>
        /// Options for how a station runs, which change no score: staff may edit them in a sealed
        /// exam's event.json (the staff guide says how), so the tamper check leaves them out.
        /// </summary>
        public static readonly ISet<string> StationOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(PersonalSettings), nameof(SettingsSetupSec), nameof(ContestAddIns), nameof(FactorySettings),
        };

        public TierThresholds Tiers { get; set; } = new TierThresholds();

        /// <summary>Optional part template, relative to the event folder; empty = SolidWorks default.</summary>
        public string Template { get; set; } = "";

        public bool RevealMassOnResult { get; set; }
        public string? ConsentText { get; set; }
        public IntegrityConfig Integrity { get; set; } = new IntegrityConfig();

        /// <summary>Sealed events: base64 check of the admin password (<see cref="Sealing.SealKeys.Check"/>); empty for a plain event.</summary>
        public string AdminPasswordCheck { get; set; } = "";

        /// <summary>Sealed events: base64 PBKDF2 salt.</summary>
        public string KdfSalt { get; set; } = "";

        public int KdfIterations { get; set; }

        [JsonIgnore] public bool IsSealed => AdminPasswordCheck.Length > 0;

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

        /// <summary>A deep copy (no folder).</summary>
        public EventConfig Clone() =>
            JsonConvert.DeserializeObject<EventConfig>(JsonConvert.SerializeObject(this),
                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace })!;

        /// <summary>
        /// The rules as one canonical string: every setting except the password fields. Prepare
        /// Event seals a copy in event.sealed, and unlocking compares it with event.json, so the
        /// public file can't be edited (looser tiers, no time limit) after the event is sealed.
        /// </summary>
        public string SettingsText()
        {
            var copy = Clone();
            copy.AdminPasswordCheck = "";
            copy.KdfSalt = "";
            copy.KdfIterations = 0;
            return JsonConvert.SerializeObject(copy, Formatting.None);
        }

        /// <summary>Fills defaults and tidies lists, as loading does; running it twice changes nothing.</summary>
        public void Normalize()
        {
            if (string.IsNullOrWhiteSpace(Name)) Name = EventId;
            // A warning at or above the limit would fire the moment the clock starts.
            TimeWarningsSec = TimeWarningsSec.Where(w => w > 0 && (TimeLimitSec == 0 || w < TimeLimitSec))
                .Distinct().OrderByDescending(w => w).ToList();
        }

        /// <summary>A usable event ID (and folder name) from an event name: "Expo 2026!" gives "expo-2026".</summary>
        public static string IdFrom(string name)
        {
            var chars = (name ?? "").Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
            var id = new string(chars);
            while (id.Contains("--")) id = id.Replace("--", "-");
            return id.Trim('-');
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
            if (IsSealed)
            {
                if (!File.Exists(Resolve(SecretsFileName))) problems.Add(SecretsFileName + " is missing");
                byte[]? salt = null;
                try { salt = Convert.FromBase64String(KdfSalt); } catch (FormatException) { }
                if (salt == null || salt.Length < 16) problems.Add("kdfSalt is not valid");
                if (KdfIterations < Sealing.SealKeys.MinIterations) problems.Add("kdfIterations is too low");
            }
            if (problems.Count > 0) throw new InvalidDataException("Event '" + Folder + "': " + string.Join("; ", problems) + ".");
            Normalize();
        }
    }
}
