using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Smc.Core.Attempts;
using Smc.Core.Events;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// One finished attempt as it travels to the host (DESIGN.md 10): a zip of its record, parts,
    /// overlays, process shots and video. A sealed event's packages are encrypted with the event
    /// keys and bound to the attempt ID, so on a share or stick they can't be opened (Windows'
    /// File > Open browses into plain zips), changed, or passed off as another attempt.
    /// </summary>
    public static class AttemptPackage
    {
        public const string Extension = ".smcpkg";

        // The live part duplicates the last stage's copy; temp files are half-written.
        private static readonly string[] Skipped = { "work.SLDPRT" };
        private static readonly string[] Stored = { ".mp4", ".jpg", ".png" }; // already compressed

        public static string Label(string eventId, string attemptId) => EventPackage.Label(eventId, "attempt/" + attemptId);

        public static string FileName(string attemptId) => attemptId + Extension;

        /// <summary>Packs an attempt folder. The record's file paths become relative to the folder.</summary>
        public static byte[] Pack(EventPackage ev, string attemptFolder, Attempt attempt)
        {
            var folder = Path.GetFullPath(attemptFolder);
            var record = AttemptStore.FromJson(AttemptStore.ToJson(attempt))!; // a copy
            RelativePaths(record, folder);
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    var entry = zip.CreateEntry(AttemptStore.RecordFileName, CompressionLevel.Optimal);
                    using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                        w.Write(AttemptStore.ToJson(record));
                    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        var rel = file.Substring(folder.Length).TrimStart('\\', '/');
                        var name = Path.GetFileName(rel);
                        if (rel.Equals(AttemptStore.RecordFileName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Skipped.Any(s => rel.Equals(s, StringComparison.OrdinalIgnoreCase))) continue;
                        if (name.IndexOf(".tmp", StringComparison.OrdinalIgnoreCase) >= 0 || name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) continue;
                        // A file sealed at rest travels inside the sealed package under its plain name.
                        var isSealed = rel.EndsWith(AtRest.Extension, StringComparison.OrdinalIgnoreCase);
                        var plainRel = isSealed ? rel.Substring(0, rel.Length - AtRest.Extension.Length) : rel;
                        var level = Stored.Contains(Path.GetExtension(plainRel).ToLowerInvariant()) ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                        if (isSealed)
                        {
                            var plain = ev.OpenBytes(AtRest.Label(ev.Config.EventId, attempt.AttemptId, plainRel), File.ReadAllBytes(file));
                            using (var s = zip.CreateEntry(plainRel.Replace('\\', '/'), level).Open()) s.Write(plain, 0, plain.Length);
                        }
                        else
                        {
                            zip.CreateEntryFromFile(file, rel.Replace('\\', '/'), level);
                        }
                    }
                }
                return ev.SealBytes(Label(ev.Config.EventId, attempt.AttemptId), ms.ToArray());
            }
        }

        /// <summary>
        /// The record inside a package, checked against the attempt ID it was sent as and the event.
        /// <see cref="InvalidDataException"/> or <see cref="Sealing.SealException"/> if it isn't right.
        /// </summary>
        public static Attempt ReadRecord(EventPackage ev, string attemptId, byte[] package)
        {
            using (var zip = Open(ev, attemptId, package))
                return Record(zip, ev, attemptId);
        }

        /// <summary>
        /// Unpacks into <paramref name="targetFolder"/> (created; must not exist yet) and returns the
        /// record with its paths re-rooted at <paramref name="pathsRootedAt"/> (default: the target
        /// folder; the host unpacks beside its store and then moves the folder in). Nothing outside
        /// the folder can be written.
        /// </summary>
        public static Attempt Unpack(EventPackage ev, string attemptId, byte[] package, string targetFolder, string? pathsRootedAt = null)
        {
            var target = Path.GetFullPath(targetFolder);
            if (Directory.Exists(target)) throw new IOException(target + " already exists.");
            using (var zip = Open(ev, attemptId, package))
            {
                var record = Record(zip, ev, attemptId);
                Directory.CreateDirectory(target);
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    if (entry.FullName.Equals(AttemptStore.RecordFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    var path = Path.GetFullPath(Path.Combine(target, entry.FullName.Replace('/', '\\')));
                    if (!path.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The package has a file outside its folder: " + entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, false);
                }
                RootPaths(record, pathsRootedAt ?? target);
                File.WriteAllText(Path.Combine(target, AttemptStore.RecordFileName), AttemptStore.ToJson(record));
                return record;
            }
        }

        private static ZipArchive Open(EventPackage ev, string attemptId, byte[] package)
        {
            if (!DeliveryPaths.IsAttemptId(attemptId)) throw new InvalidDataException("Not an attempt ID: " + attemptId);
            var zip = ev.OpenBytes(Label(ev.Config.EventId, attemptId), package);
            try
            {
                return new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException("The package for " + attemptId + " isn't a readable attempt package" + (ev.IsSealed ? "." : " (or it is sealed, and this event is plain)."));
            }
        }

        private static Attempt Record(ZipArchive zip, EventPackage ev, string attemptId)
        {
            var entry = zip.GetEntry(AttemptStore.RecordFileName) ?? throw new InvalidDataException("The package for " + attemptId + " has no " + AttemptStore.RecordFileName + ".");
            string json;
            using (var r = new StreamReader(entry.Open(), Encoding.UTF8)) json = r.ReadToEnd();
            var a = AttemptStore.FromJson(json) ?? throw new InvalidDataException("The record in the package for " + attemptId + " is empty.");
            if (a.AttemptId != attemptId) throw new InvalidDataException("The package for " + attemptId + " holds attempt " + a.AttemptId + ".");
            if (!string.Equals(a.EventId, ev.Config.EventId, StringComparison.Ordinal))
                throw new InvalidDataException("The package for " + attemptId + " belongs to event '" + a.EventId + "', not '" + ev.Config.EventId + "'.");
            return a;
        }

        // The station stores absolute paths; a package carries them relative to the attempt folder.
        internal static void RelativePaths(Attempt a, string folder) => MapPaths(a, p => Relative(p, folder));

        // ...and the receiving PC puts them back under its own copy of the folder.
        internal static void RootPaths(Attempt a, string folder) => MapPaths(a, p => p.Length == 0 || Path.IsPathRooted(p) ? p : Path.Combine(folder, p));

        private static string Relative(string path, string folder)
        {
            if (path.Length == 0 || !Path.IsPathRooted(path)) return path;
            var full = Path.GetFullPath(path);
            return full.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) ? full.Substring(folder.Length + 1) : Path.GetFileName(full);
        }

        private static void MapPaths(Attempt a, Func<string, string> map)
        {
            a.ProcessVideo = map(a.ProcessVideo ?? "");
            foreach (var s in a.Stages ?? new List<StageRecord>())
            {
                s.PartFile = map(s.PartFile ?? "");
                s.OverlayImage = map(s.OverlayImage ?? "");
                s.OverlayPart = map(s.OverlayPart ?? "");
            }
        }
    }
}
