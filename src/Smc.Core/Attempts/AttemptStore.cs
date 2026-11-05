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

        public const string RecordFileName = "attempt.json";

        public string Root { get; }
        public string AttemptsFolder => Path.Combine(Root, "attempts");
        public string SubmissionsFolder => Path.Combine(Root, "submissions");

        /// <summary>Attempt packages waiting for delivery (DESIGN.md 10); sent ones move to outbox\sent.</summary>
        public string OutboxFolder => Path.Combine(Root, "outbox");

        public string FolderFor(string attemptId)
        {
            var dir = Path.Combine(AttemptsFolder, attemptId);
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>Saves the record as a new revision (the station's own changes).</summary>
        public void Save(Attempt attempt) => Save(attempt, newRevision: true);

        /// <summary>
        /// Saves the record. <paramref name="newRevision"/> is false for the host's copy of a
        /// delivered attempt, which keeps the station's revision.
        /// </summary>
        public void Save(Attempt attempt, bool newRevision)
        {
            if (newRevision) attempt.Revision++;
            var path = Path.Combine(FolderFor(attempt.AttemptId), RecordFileName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, ToJson(attempt));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        /// <summary>One attempt's record, or null if this store doesn't have it.</summary>
        public Attempt? Load(string attemptId)
        {
            var path = Path.Combine(AttemptsFolder, attemptId, RecordFileName);
            return File.Exists(path) ? FromJson(File.ReadAllText(path)) : null;
        }

        public static string ToJson(Attempt attempt) => JsonConvert.SerializeObject(attempt, Json);

        public static Attempt? FromJson(string json) => JsonConvert.DeserializeObject<Attempt>(json, Json);

        public List<Attempt> LoadAll()
        {
            var list = new List<Attempt>();
            foreach (var file in Directory.EnumerateFiles(AttemptsFolder, RecordFileName, SearchOption.AllDirectories))
            {
                try
                {
                    var a = FromJson(File.ReadAllText(file));
                    if (a != null) list.Add(a);
                }
                catch (Exception ex)
                {
                    Log.Error("Unreadable attempt file " + file, ex);
                }
            }
            return list;
        }

        /// <summary>
        /// Once per person: any attempt not voided by an admin uses up the contact, including one
        /// whose contact was purged and only a hash remains (<paramref name="hashedKey"/>: "hash:...").
        /// </summary>
        public bool ContactUsed(string contactKey, string? hashedKey = null) =>
            LoadAll().Any(a => a.Status != AttemptStatus.Voided
                && (string.Equals(a.Entrant.ContactKey, contactKey, StringComparison.Ordinal)
                    || (hashedKey != null && string.Equals(a.Entrant.ContactKey, hashedKey, StringComparison.Ordinal))));

        /// <summary>"Jane Doe - Expo Challenge Part 1.SLDPRT" (the v7 macro's "First Last - file" pattern).</summary>
        public string SubmissionPath(string name, string eventName, string stageTitle, string extension = ".SLDPRT", string? folder = null)
        {
            var target = folder ?? SubmissionsFolder;
            var stem = Sanitize(name) + " - " + Sanitize(eventName + " " + stageTitle);
            var path = Path.Combine(target, stem + extension);
            for (var n = 2; File.Exists(path); n++) path = Path.Combine(target, stem + " (" + n + ")" + extension);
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
