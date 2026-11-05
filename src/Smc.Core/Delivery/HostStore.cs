using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Sealing;

namespace Smc.Core.Delivery
{
    public enum IngestResult
    {
        /// <summary>A result the host didn't have.</summary>
        New,

        /// <summary>A newer revision of a result it had: replaced.</summary>
        Updated,

        /// <summary>The same revision again: nothing changed (delivery is idempotent).</summary>
        Same,

        /// <summary>An older revision than the host's: ignored.</summary>
        Older,

        /// <summary>Not a valid package for this event (changed, another event's, unreadable).</summary>
        Rejected,
    }

    public sealed class IngestOutcome
    {
        public IngestOutcome(IngestResult result, string attemptId, string message, Attempt? attempt = null)
        {
            Result = result;
            AttemptId = attemptId;
            Message = message;
            Attempt = attempt;
        }

        public IngestResult Result { get; }
        public string AttemptId { get; }
        public string Message { get; }
        public Attempt? Attempt { get; }
        public bool Accepted => Result != IngestResult.Rejected;
    }

    /// <summary>What a station sends to reserve a contact (DESIGN.md 10, 11): no contact details.</summary>
    public sealed class Registration
    {
        public string ContactHash { get; set; } = "";
        public string AttemptId { get; set; } = "";
        public string StationId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Company { get; set; } = "";
        public DateTime ReservedUtc { get; set; }
    }

    public enum Reservation
    {
        /// <summary>The contact is this attempt's now.</summary>
        Reserved,

        /// <summary>Another attempt has it: "already competed".</summary>
        Duplicate,

        /// <summary>The host or share couldn't be asked: the station goes by its own records (agreed 2026-11-05).</summary>
        Unreachable,
    }

    /// <summary>
    /// The host's results (DESIGN.md 10): delivered packages are ingested into
    /// data\&lt;eventId&gt;\attempts\&lt;id&gt;\, idempotently by attempt ID and revision. The host
    /// also keeps the registrations of every station (registry.json) and flags two results from
    /// one person, which stations that couldn't check each other may both have let through.
    /// Thread-safe: the HTTP server, the shared-folder watcher and USB sync all ingest.
    /// </summary>
    public sealed class HostStore
    {
        private readonly object gate = new object();
        private readonly EventPackage ev;
        private readonly Dictionary<string, Registration> registry; // by contact hash
        private readonly Dictionary<string, DateTime> stationsSeen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public HostStore(AttemptStore store, EventPackage ev)
        {
            Store = store;
            this.ev = ev;
            registry = LoadRegistry();
            foreach (var a in store.LoadAll()) Seen(a.StationId, a.FinishedUtc ?? a.StartedUtc);
        }

        public AttemptStore Store { get; }

        /// <summary>When each station was last heard from (a request, a delivery, a result on a stick).</summary>
        public IReadOnlyDictionary<string, DateTime> StationsSeen
        {
            get { lock (gate) return new Dictionary<string, DateTime>(stationsSeen, StringComparer.OrdinalIgnoreCase); }
        }

        private string RegistryPath => Path.Combine(Store.Root, DeliveryPaths.RegistryFile);
        private string IncomingFolder => Path.Combine(Store.Root, "incoming");

        public void Seen(string stationId, DateTime whenUtc)
        {
            if (string.IsNullOrWhiteSpace(stationId)) return;
            lock (gate)
            {
                if (!stationsSeen.TryGetValue(stationId, out var last) || whenUtc > last) stationsSeen[stationId] = whenUtc;
            }
        }

        /// <summary>Takes in one delivered package. Never throws for a bad package: that is <see cref="IngestResult.Rejected"/>.</summary>
        public IngestOutcome Ingest(string attemptId, byte[] package, string source)
        {
            Attempt incoming;
            try
            {
                incoming = AttemptPackage.ReadRecord(ev, attemptId, package);
            }
            catch (Exception ex) when (ex is SealException || ex is InvalidDataException || ex is JsonException)
            {
                Log.Warn("Rejected a result package for " + attemptId + " from " + source + ": " + ex.Message);
                return new IngestOutcome(IngestResult.Rejected, attemptId, ex.Message);
            }

            lock (gate)
            {
                Seen(incoming.StationId, DateTime.UtcNow);
                var existing = Store.Load(attemptId);
                if (existing != null && incoming.Revision < existing.Revision)
                    return new IngestOutcome(IngestResult.Older, attemptId, "already have revision " + existing.Revision, existing);
                if (existing != null && incoming.Revision == existing.Revision)
                    return new IngestOutcome(IngestResult.Same, attemptId, "already have it", existing);

                // Unpack beside the store, then swap the folder in whole.
                var staging = Path.Combine(IncomingFolder, attemptId + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                var final = Path.Combine(Store.AttemptsFolder, attemptId);
                Attempt record;
                try
                {
                    record = AttemptPackage.Unpack(ev, attemptId, package, staging, pathsRootedAt: final);
                    if (Directory.Exists(final))
                    {
                        var old = Path.Combine(IncomingFolder, attemptId + "-old-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        Directory.Move(final, old);
                        Directory.Move(staging, final);
                        TryDelete(old);
                    }
                    else
                    {
                        Directory.Move(staging, final);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    TryDelete(staging);
                    Log.Warn("Couldn't store the result for " + attemptId + " from " + source + ": " + ex.Message);
                    return new IngestOutcome(IngestResult.Rejected, attemptId, ex.Message);
                }

                FlagDuplicates(record);
                var result = existing == null ? IngestResult.New : IngestResult.Updated;
                Log.Info(string.Format("Result {0} {1} from {2} (station {3}, revision {4}, {5})", attemptId, result == IngestResult.New ? "received" : "updated",
                    source, record.StationId, record.Revision, record.Status));
                return new IngestOutcome(result, attemptId, result.ToString(), Store.Load(attemptId) ?? record);
            }
        }

        /// <summary>
        /// One result per person: of the attempts sharing a contact (not voided), all but the
        /// earliest started are held for staff review. Applied again at every ingest, so a newer
        /// revision from the station can't clear it; only an admin can (M5).
        /// </summary>
        private void FlagDuplicates(Attempt incoming)
        {
            var key = incoming.Entrant.ContactKey;
            if (string.IsNullOrEmpty(key)) return;
            var group = Store.LoadAll()
                .Where(a => a.Status != AttemptStatus.Voided && string.Equals(a.Entrant.ContactKey, key, StringComparison.Ordinal))
                .OrderBy(a => a.StartedUtc).ThenBy(a => a.AttemptId, StringComparer.Ordinal).ToList();
            if (group.Count < 2) return;
            var first = group[0];
            foreach (var a in group.Skip(1))
            {
                var note = "Same contact as attempt " + first.AttemptId.Substring(0, 8) + " (" + first.Entrant.Name + ", station " + first.StationId +
                           "): two stations let this person compete, so this result waits for staff review.";
                var changed = false;
                if (a.Status == AttemptStatus.Graded) { a.Status = AttemptStatus.NeedsReview; changed = true; }
                if (!a.AdminNotes.Contains(note)) { a.AdminNotes.Add(note); changed = true; }
                if (!changed) continue;
                Store.Save(a, newRevision: false);
                Log.Warn("Attempt " + a.AttemptId + " (" + a.Entrant.Name + ", station " + a.StationId + ") shares a contact with " + first.AttemptId + ": held for review");
            }
        }

        // ------------------------------------------------------------ registrations (server mode)

        /// <summary>
        /// Reserves a contact for an attempt (DESIGN.md 10). Duplicate if another attempt has
        /// reserved it, or a result from another attempt with it is already here.
        /// </summary>
        public Reservation Reserve(Registration r)
        {
            if (string.IsNullOrWhiteSpace(r.ContactHash) || !DeliveryPaths.IsAttemptId(r.AttemptId)) return Reservation.Duplicate;
            lock (gate)
            {
                Seen(r.StationId, DateTime.UtcNow);
                if (registry.TryGetValue(r.ContactHash, out var held) && held.AttemptId != r.AttemptId) return Reservation.Duplicate;
                if (Store.LoadAll().Any(a => a.Status != AttemptStatus.Voided && a.AttemptId != r.AttemptId
                                             && a.Entrant.ContactKey.Length > 0 && ev.ContactHash(a.Entrant.ContactKey) == r.ContactHash))
                    return Reservation.Duplicate;
                r.ReservedUtc = held?.ReservedUtc ?? DateTime.UtcNow;
                registry[r.ContactHash] = r;
                SaveRegistry();
                return Reservation.Reserved;
            }
        }

        /// <summary>Gives a contact back: the entrant cancelled before Start. Only before a result arrived.</summary>
        public bool Release(string attemptId)
        {
            lock (gate)
            {
                if (Store.Load(attemptId) != null) return false;
                var keys = registry.Where(p => p.Value.AttemptId == attemptId).Select(p => p.Key).ToList();
                foreach (var k in keys) registry.Remove(k);
                if (keys.Count > 0) SaveRegistry();
                return keys.Count > 0;
            }
        }

        /// <summary>Every contact hash in use, for stations that only meet the host by USB stick.</summary>
        public List<string> KnownContactHashes()
        {
            lock (gate)
            {
                var hashes = new HashSet<string>(registry.Keys, StringComparer.Ordinal);
                foreach (var a in Store.LoadAll())
                    if (a.Status != AttemptStatus.Voided && a.Entrant.ContactKey.Length > 0) hashes.Add(ev.ContactHash(a.Entrant.ContactKey));
                return hashes.OrderBy(h => h, StringComparer.Ordinal).ToList();
            }
        }

        public List<LeaderboardRow> Leaderboard() => Ranking.Leaderboard.Rank(Store.LoadAll());

        private Dictionary<string, Registration> LoadRegistry()
        {
            try
            {
                if (File.Exists(RegistryPath))
                {
                    var list = JsonConvert.DeserializeObject<List<Registration>>(File.ReadAllText(RegistryPath)) ?? new List<Registration>();
                    return list.Where(r => r.ContactHash.Length > 0).GroupBy(r => r.ContactHash).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException)
            {
                Log.Error("Couldn't read " + RegistryPath + "; starting with no registrations", ex);
            }
            return new Dictionary<string, Registration>(StringComparer.Ordinal);
        }

        private void SaveRegistry() =>
            DeliveryPaths.WriteAtomic(RegistryPath, System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(registry.Values.ToList(), Formatting.Indented)));

        private static void TryDelete(string folder)
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
