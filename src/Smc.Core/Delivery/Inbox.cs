using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Sealing;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// A shared folder's inbox (DESIGN.md 10): stations deliver packages into it, the host takes
    /// them in, and every station ranks from it directly, so no host is needed. Files are read
    /// again only when their size or time changes.
    /// </summary>
    public sealed class Inbox
    {
        private readonly EventPackage ev;
        private readonly Dictionary<string, (long Length, DateTime Written, Attempt? Record)> seen = new Dictionary<string, (long, DateTime, Attempt?)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long Length, DateTime Written)> taken = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Inbox(string folder, EventPackage ev)
        {
            Folder = folder;
            this.ev = ev;
        }

        public string Folder { get; }

        /// <summary>Shared-folder delivery: the package lands in the inbox whole (temp file, then rename).</summary>
        public DeliveryOutcome Deliver(string attemptId, byte[] package)
        {
            try
            {
                DeliveryPaths.WriteAtomic(Path.Combine(Folder, AttemptPackage.FileName(attemptId)), package);
                return DeliveryOutcome.Delivered;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Shared folder " + Folder + " unreachable for result " + attemptId + ": " + ex.Message);
                return DeliveryOutcome.Retry;
            }
        }

        /// <summary>Packages that are new or changed since the last call (attempt ID, path). Empty if the folder is unreachable.</summary>
        public List<(string AttemptId, string Path)> Changed()
        {
            var changed = new List<(string, string)>();
            foreach (var (id, path, info) in Scan())
            {
                if (taken.TryGetValue(path, out var s) && s.Length == info.Length && s.Written == info.LastWriteTimeUtc) continue;
                taken[path] = (info.Length, info.LastWriteTimeUtc);
                changed.Add((id, path));
            }
            return changed;
        }

        /// <summary>Offers a package again at the next <see cref="Changed"/>: the host couldn't store it just now.</summary>
        public void TryAgain(string path) => taken.Remove(path);

        /// <summary>Every attempt record in the inbox (for a station's leaderboard). Unreadable packages are skipped and logged once.</summary>
        public List<Attempt> Records()
        {
            var list = new List<Attempt>();
            foreach (var (id, path, info) in Scan())
            {
                if (!seen.TryGetValue(path, out var s) || s.Length != info.Length || s.Written != info.LastWriteTimeUtc || s.Record == null)
                {
                    Attempt? record = null;
                    try
                    {
                        record = AttemptPackage.ReadRecord(ev, id, File.ReadAllBytes(path));
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is SealException || ex is UnauthorizedAccessException)
                    {
                        if (warned.Add(path)) Log.Warn("Skipping " + path + " in the shared inbox: " + ex.Message);
                    }
                    s = (info.Length, info.LastWriteTimeUtc, record);
                    seen[path] = s;
                }
                if (s.Record != null) list.Add(s.Record);
            }
            return list;
        }

        private IEnumerable<(string Id, string Path, FileInfo Info)> Scan()
        {
            string[] files;
            try
            {
                files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*" + AttemptPackage.Extension) : Array.Empty<string>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var f in files)
            {
                var id = DeliveryPaths.AttemptIdOf(f);
                if (id == null) continue;
                FileInfo info;
                try { info = new FileInfo(f); _ = info.Length; }
                catch (IOException) { continue; }
                yield return (id, f, info);
            }
        }
    }
}
