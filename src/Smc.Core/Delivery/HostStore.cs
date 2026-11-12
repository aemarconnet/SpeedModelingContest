using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Smc.Core.Admin;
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

        /// <summary>A good package the host couldn't store just now (a locked file, a full disk): send it again.</summary>
        Busy,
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
        public bool Accepted => Result != IngestResult.Rejected && Result != IngestResult.Busy;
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

        private readonly TimeSpan? moveRetry;

        /// <param name="moveRetry">How long to keep trying when a folder is locked (default 10 s; tests use less).</param>
        public HostStore(AttemptStore store, EventPackage ev, TimeSpan? moveRetry = null)
        {
            Store = store;
            this.ev = ev;
            this.moveRetry = moveRetry;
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

        private readonly Dictionary<string, StationBeat> beats = new Dictionary<string, StationBeat>(StringComparer.OrdinalIgnoreCase);

        /// <summary>A station's heartbeat (DESIGN.md 11.4): kept in memory, the newest per station.</summary>
        public void Beat(StationBeat beat, DateTime nowUtc, string address)
        {
            if (string.IsNullOrWhiteSpace(beat.StationId)) return;
            beat.SeenUtc = nowUtc;
            beat.Address = address;
            bool first;
            lock (gate)
            {
                first = !beats.ContainsKey(beat.StationId);
                beats[beat.StationId] = beat;
            }
            if (first) Log.Info("Host: station " + beat.StationId + " (" + address + ", app " + beat.AppVersion + ") is in touch: " + beat.Describe());
            Seen(beat.StationId, nowUtc);
        }

        /// <summary>Every station that has sent a heartbeat since this host started, by ID.</summary>
        public List<StationBeat> Stations
        {
            get { lock (gate) return beats.Values.OrderBy(b => b.StationId, StringComparer.OrdinalIgnoreCase).ToList(); }
        }

        /// <summary>Stations in the middle of an attempt right now, going by their heartbeats.</summary>
        public List<StationBeat> MidAttempt(DateTime nowUtc) => Stations.Where(b => b.MidAttempt && b.IsFresh(nowUtc)).ToList();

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
                    // Staff decisions made here survive a newer revision from the station (DESIGN.md 13),
                    // and results arriving after a purge are purged as they come in.
                    if (existing != null) AdminActions.MergeInto(record, existing);
                    if (AdminState.Load(Store.Root).ContactsPurged) ContactPurge.Purge(record, ev);
                    record.LivePath = "";
                    File.WriteAllText(Path.Combine(staging, AttemptStore.RecordFileName), AttemptStore.ToJson(record));
                    if (Directory.Exists(final))
                    {
                        var old = Path.Combine(IncomingFolder, attemptId + "-old-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        DeliveryPaths.MoveDirectory(final, old, moveRetry);
                        try
                        {
                            DeliveryPaths.MoveDirectory(staging, final, moveRetry);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            DeliveryPaths.MoveDirectory(old, final, moveRetry); // keep what we had
                            throw;
                        }
                        TryDelete(old);
                    }
                    else
                    {
                        DeliveryPaths.MoveDirectory(staging, final, moveRetry);
                    }
                }
                catch (InvalidDataException ex)
                {
                    TryDelete(staging);
                    Log.Warn("Refused the result for " + attemptId + " from " + source + ": " + ex.Message);
                    return new IngestOutcome(IngestResult.Rejected, attemptId, ex.Message);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A good package, a passing problem here: the sender must try again, not give up on it.
                    TryDelete(staging);
                    Log.Warn("Couldn't store the result for " + attemptId + " from " + source + " yet: " + ex.Message);
                    return new IngestOutcome(IngestResult.Busy, attemptId, ex.Message);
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
        /// revision from the station can't clear it; a staff decision can, and then stands.
        /// </summary>
        private void FlagDuplicates(Attempt incoming)
        {
            var hash = ContactPurge.KeyHash(incoming, ev);
            if (hash.Length == 0) return;
            var group = Store.LoadAll()
                .Where(a => a.Status != AttemptStatus.Voided && ContactPurge.KeyHash(a, ev) == hash)
                .OrderBy(a => a.StartedUtc).ThenBy(a => a.AttemptId, StringComparer.Ordinal).ToList();
            if (group.Count < 2) return;
            var first = group[0];
            foreach (var a in group.Skip(1))
            {
                if (AdminActions.HasDecision(a)) continue;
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
                var all = Store.LoadAll();
                // Voiding the earlier entry frees the person: that is how staff override a duplicate.
                if (registry.TryGetValue(r.ContactHash, out var held) && held.AttemptId != r.AttemptId
                    && all.FirstOrDefault(a => a.AttemptId == held.AttemptId)?.Status != AttemptStatus.Voided)
                    return Reservation.Duplicate;
                if (all.Any(a => a.Status != AttemptStatus.Voided && a.AttemptId != r.AttemptId && ContactPurge.KeyHash(a, ev) == r.ContactHash))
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
                var all = Store.LoadAll();
                var voided = new HashSet<string>(all.Where(a => a.Status == AttemptStatus.Voided).Select(a => a.AttemptId), StringComparer.Ordinal);
                var hashes = new HashSet<string>(registry.Where(p => !voided.Contains(p.Value.AttemptId)).Select(p => p.Key), StringComparer.Ordinal);
                foreach (var a in all)
                    if (a.Status != AttemptStatus.Voided && a.Entrant.ContactKey.Length > 0) hashes.Add(ContactPurge.KeyHash(a, ev));
                return hashes.OrderBy(h => h, StringComparer.Ordinal).ToList();
            }
        }

        public List<LeaderboardRow> Leaderboard() => Ranking.Leaderboard.Rank(Store.LoadAll());

        /// <summary>The leaderboard as stations get it: empty while frozen, so results can't leak before the awards.</summary>
        public LeaderboardSnapshot Snapshot()
        {
            var frozen = AdminState.Load(Store.Root).Frozen;
            return new LeaderboardSnapshot { Frozen = frozen, Rows = frozen ? new List<LeaderboardRow>() : Leaderboard() };
        }

        /// <summary>A staff decision on the host's copy. It stays this revision; a newer one from the station merges it.</summary>
        public AdminAction Decide(string attemptId, string action, string where, string text = "", int stage = -1, long ms = 0)
        {
            lock (gate)
            {
                var a = Store.Load(attemptId) ?? throw new InvalidOperationException("No such attempt.");
                var x = AdminActions.Apply(a, action, where, text, stage, ms);
                Store.Save(a, newRevision: false);
                return x;
            }
        }

        /// <summary>Purges every contact here, and any that arrive later.</summary>
        public int PurgeContacts()
        {
            lock (gate)
            {
                var state = AdminState.Load(Store.Root);
                state.ContactsPurged = true;
                state.Save(Store.Root);
                var n = 0;
                foreach (var a in Store.LoadAll())
                    if (ContactPurge.Purge(a, ev)) { Store.Save(a, newRevision: false); n++; }
                return n;
            }
        }

        /// <summary>Contacts reserved with no result yet (a station died between registering and Start, or is competing now).</summary>
        public List<Registration> OpenReservations()
        {
            lock (gate)
            {
                var ids = new HashSet<string>(Store.LoadAll().Select(a => a.AttemptId), StringComparer.Ordinal);
                return registry.Values.Where(r => !ids.Contains(r.AttemptId)).OrderBy(r => r.ReservedUtc).ToList();
            }
        }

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
