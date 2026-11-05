using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Smc.Core.Events;
using Smc.Core.Ranking;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// The USB round trip (DESIGN.md 10). A station copies its packages to
    /// &lt;stick&gt;\SMC\&lt;event&gt;\attempts\ and takes back the host's registry.json (contact hashes) and
    /// leaderboard.json. The host takes in every package on the stick and writes both files back.
    /// Carrying one stick round the stations keeps every station close to current.
    /// </summary>
    public static class UsbSync
    {
        /// <summary>
        /// The stick to use: the configured folder (tests), else a removable drive, one that already
        /// has the SMC folder first. Null if none is plugged in.
        /// </summary>
        public static string? FindRoot(DeliveryConfig d)
        {
            if (!string.IsNullOrWhiteSpace(d.UsbPath)) return Directory.Exists(d.UsbPath) ? d.UsbPath : null;
            var drives = DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Removable && x.IsReady).Select(x => x.RootDirectory.FullName).ToList();
            return drives.FirstOrDefault(r => Directory.Exists(Path.Combine(r, d.UsbFolderName))) ?? drives.FirstOrDefault();
        }

        public sealed class StationResult
        {
            public string Folder { get; set; } = "";
            public int Copied { get; set; }
            public int AlreadyThere { get; set; }
            public int KnownContacts { get; set; }
            public int LeaderboardRows { get; set; }
        }

        /// <summary>
        /// Station side. Every package this station has made (waiting or sent before) goes on the
        /// stick unless the stick already has that exact file, so a lost stick costs nothing. The
        /// host's files are kept in <paramref name="snapshotFolder"/> for use until the next sync.
        /// </summary>
        public static StationResult StationSync(string root, DeliveryConfig d, string eventId, DeliveryService outbox, string snapshotFolder)
        {
            var eventRoot = DeliveryPaths.EventRoot(root, d.UsbFolderName, eventId);
            var target = Path.Combine(eventRoot, DeliveryPaths.UsbAttemptsFolder);
            Directory.CreateDirectory(target);
            var result = new StationResult { Folder = eventRoot };
            var pending = outbox.PendingFiles();
            var sent = Directory.Exists(outbox.SentFolder) ? Directory.GetFiles(outbox.SentFolder, "*" + AttemptPackage.Extension).ToList() : new List<string>();
            foreach (var file in pending.Concat(sent))
            {
                var dest = Path.Combine(target, Path.GetFileName(file));
                if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(file).Length) { result.AlreadyThere++; continue; }
                DeliveryPaths.WriteAtomic(dest, File.ReadAllBytes(file));
                result.Copied++;
            }
            outbox.MarkSent(pending);

            Directory.CreateDirectory(snapshotFolder);
            foreach (var name in new[] { DeliveryPaths.RegistryFile, DeliveryPaths.LeaderboardFile })
            {
                var from = Path.Combine(eventRoot, name);
                if (File.Exists(from)) DeliveryPaths.WriteAtomic(Path.Combine(snapshotFolder, name), File.ReadAllBytes(from));
            }
            var snapshot = Snapshot.Load(snapshotFolder);
            result.KnownContacts = snapshot.ContactHashes.Count;
            result.LeaderboardRows = snapshot.Rows.Count;
            Log.Info(string.Format("USB sync at {0}: {1} result(s) copied, {2} already there; host knows {3} contact(s), {4} ranked",
                eventRoot, result.Copied, result.AlreadyThere, result.KnownContacts, result.LeaderboardRows));
            return result;
        }

        public sealed class HostResult
        {
            public string Folder { get; set; } = "";
            public List<IngestOutcome> Outcomes { get; } = new List<IngestOutcome>();
            public int Count(IngestResult r) => Outcomes.Count(o => o.Result == r);
        }

        /// <summary>Host side: takes in every package on the stick, then writes the registry and leaderboard back.</summary>
        public static HostResult HostSync(string root, DeliveryConfig d, string eventId, HostStore store)
        {
            var eventRoot = DeliveryPaths.EventRoot(root, d.UsbFolderName, eventId);
            var source = Path.Combine(eventRoot, DeliveryPaths.UsbAttemptsFolder);
            var result = new HostResult { Folder = eventRoot };
            if (Directory.Exists(source))
            {
                foreach (var file in Directory.GetFiles(source, "*" + AttemptPackage.Extension))
                {
                    var id = DeliveryPaths.AttemptIdOf(file);
                    if (id == null) continue;
                    result.Outcomes.Add(store.Ingest(id, File.ReadAllBytes(file), "USB " + root));
                }
            }
            Directory.CreateDirectory(eventRoot);
            DeliveryPaths.WriteAtomic(Path.Combine(eventRoot, DeliveryPaths.RegistryFile), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(store.KnownContactHashes(), Formatting.Indented)));
            DeliveryPaths.WriteAtomic(Path.Combine(eventRoot, DeliveryPaths.LeaderboardFile), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(store.Snapshot(), Formatting.Indented)));
            Log.Info(string.Format("USB sync from {0}: {1} new, {2} updated, {3} already here, {4} refused",
                eventRoot, result.Count(IngestResult.New), result.Count(IngestResult.Updated),
                result.Count(IngestResult.Same) + result.Count(IngestResult.Older), result.Count(IngestResult.Rejected)));
            return result;
        }

        /// <summary>What the host last gave a USB station: contact hashes in use and the leaderboard.</summary>
        public sealed class Snapshot
        {
            public HashSet<string> ContactHashes { get; } = new HashSet<string>(StringComparer.Ordinal);
            public List<LeaderboardRow> Rows { get; } = new List<LeaderboardRow>();
            public bool Frozen { get; private set; }

            public static Snapshot Load(string folder)
            {
                var s = new Snapshot();
                try
                {
                    var registry = Path.Combine(folder, DeliveryPaths.RegistryFile);
                    if (File.Exists(registry))
                        s.ContactHashes.UnionWith(JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(registry)) ?? new List<string>());
                    var board = Path.Combine(folder, DeliveryPaths.LeaderboardFile);
                    if (File.Exists(board))
                    {
                        var snapshot = JsonConvert.DeserializeObject<Admin.LeaderboardSnapshot>(File.ReadAllText(board)) ?? new Admin.LeaderboardSnapshot();
                        s.Rows.AddRange(snapshot.Rows);
                        s.Frozen = snapshot.Frozen;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException)
                {
                    Log.Warn("The host's USB snapshot in " + folder + " is unreadable: " + ex.Message);
                }
                return s;
            }
        }
    }
}
