using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Smc.Core.Attempts
{
    /// <summary>
    /// Attempts on this PC: data\&lt;eventId&gt;\attempts\&lt;attemptId&gt;\attempt.json,
    /// rewritten atomically at every state change (DESIGN.md 9).
    /// </summary>
    public sealed class AttemptStore
    {
        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            Converters = { new StringEnumConverter() },
        };

        public AttemptStore(string eventDataFolder)
        {
            Root = Path.GetFullPath(eventDataFolder);
            Directory.CreateDirectory(AttemptsFolder);
            Directory.CreateDirectory(SubmissionsFolder);
        }

        public string Root { get; }
        public string AttemptsFolder => Path.Combine(Root, "attempts");
        public string SubmissionsFolder => Path.Combine(Root, "submissions");

        public string FolderFor(string attemptId)
        {
            var dir = Path.Combine(AttemptsFolder, attemptId);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Save(Attempt attempt)
        {
            var path = Path.Combine(FolderFor(attempt.AttemptId), "attempt.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(attempt, Json));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        public List<Attempt> LoadAll()
        {
            var list = new List<Attempt>();
            foreach (var file in Directory.EnumerateFiles(AttemptsFolder, "attempt.json", SearchOption.AllDirectories))
            {
                try
                {
                    var a = JsonConvert.DeserializeObject<Attempt>(File.ReadAllText(file), Json);
                    if (a != null) list.Add(a);
                }
                catch (Exception ex)
                {
                    Log.Error("Unreadable attempt file " + file, ex);
                }
            }
            return list;
        }

        /// <summary>Once per person: any attempt not voided by an admin uses up the contact.</summary>
        public bool ContactUsed(string contactKey) =>
            LoadAll().Any(a => a.Status != AttemptStatus.Voided && string.Equals(a.Entrant.ContactKey, contactKey, StringComparison.Ordinal));

        /// <summary>"Jane Doe - Expo Challenge Part 1.SLDPRT" (the v7 macro's "First Last - file" pattern).</summary>
        public string SubmissionPath(string name, string eventName, string stageTitle, string extension = ".SLDPRT")
        {
            var stem = Sanitize(name) + " - " + Sanitize(eventName + " " + stageTitle);
            var path = Path.Combine(SubmissionsFolder, stem + extension);
            for (var n = 2; File.Exists(path); n++) path = Path.Combine(SubmissionsFolder, stem + " (" + n + ")" + extension);
            return path;
        }

        private static string Sanitize(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var chars = s.Trim().Select(c => Array.IndexOf(bad, c) >= 0 ? '_' : c).ToArray();
            var clean = new string(chars).Trim();
            return clean.Length == 0 ? "entrant" : clean;
        }
    }
}
