using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Smc.Core.Delivery;
using Smc.Core.Events;

namespace Smc.Core.Attempts
{
    /// <summary>
    /// A sealed event's finished files stay encrypted on the station (DESIGN.md 8): a later
    /// participant can't open an earlier part, overlay, shot or video from the data folder with
    /// File > Open. Each file becomes &lt;file&gt;.sealed, bound to its attempt and name. A plain event
    /// (a rehearsal) keeps ordinary files.
    /// </summary>
    public static class AtRest
    {
        public const string Extension = ".sealed";
        private static readonly string[] Protected = { ".sldprt", ".png", ".jpg", ".mp4" };

        public static string Label(string eventId, string attemptId, string relativePath) =>
            EventPackage.Label(eventId, "file/" + attemptId + "/" + relativePath.Replace('\\', '/').ToLowerInvariant());

        /// <summary>
        /// Seals every protected file in an attempt's folder (or, with <paramref name="partsOnly"/>,
        /// just its parts: after each stage, while the shots are still needed for the video).
        /// Returns how many. Does nothing for a plain event.
        /// </summary>
        public static int SealFolder(EventPackage ev, string attemptFolder, string attemptId, bool partsOnly = false)
        {
            if (!ev.IsSealed) return 0;
            var folder = Path.GetFullPath(attemptFolder);
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList())
            {
                var extension = Path.GetExtension(file).ToLowerInvariant();
                if (!Protected.Contains(extension) || (partsOnly && extension != ".sldprt")) continue;
                var rel = file.Substring(folder.Length).TrimStart('\\', '/');
                DeliveryPaths.WriteAtomic(file + Extension, ev.SealBytes(Label(ev.Config.EventId, attemptId, rel), File.ReadAllBytes(file)));
                File.Delete(file);
                count++;
            }
            return count;
        }

        /// <summary>Is there a file for this path, plain or sealed?</summary>
        public static bool Exists(string path) => !string.IsNullOrEmpty(path) && (File.Exists(path) || File.Exists(path + Extension));

        /// <summary>A file's bytes, decrypted to memory if it is sealed. The path is the plain one the record holds.</summary>
        public static byte[] Read(EventPackage ev, string attemptFolder, string attemptId, string path)
        {
            if (File.Exists(path)) return File.ReadAllBytes(path);
            var folder = Path.GetFullPath(attemptFolder);
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)) throw new FileNotFoundException("Not in the attempt's folder: " + path);
            return ev.OpenBytes(Label(ev.Config.EventId, attemptId, full.Substring(folder.Length + 1)), File.ReadAllBytes(full + Extension));
        }

        /// <summary>
        /// Staff export after the event (DESIGN.md 13): every graded part and process video in plain
        /// files named for the v7 macro ("Jane Doe - Expo Part 1.SLDPRT"). Returns how many files.
        /// </summary>
        public static int ExportSubmissions(EventPackage ev, AttemptStore store, string targetFolder)
        {
            var count = 0;
            Directory.CreateDirectory(targetFolder);
            foreach (var a in store.LoadAll().Where(x => x.Status != AttemptStatus.InProgress))
            {
                var folder = store.FolderFor(a.AttemptId);
                foreach (var s in a.Stages)
                {
                    if (!Exists(s.PartFile)) continue;
                    File.WriteAllBytes(store.SubmissionPath(a.Entrant.Name, ev.Config.Name, s.Title, ".SLDPRT", targetFolder), Read(ev, folder, a.AttemptId, s.PartFile));
                    count++;
                }
                if (Exists(a.ProcessVideo))
                {
                    File.WriteAllBytes(store.SubmissionPath(a.Entrant.Name, ev.Config.Name, "process video", ".mp4", targetFolder), Read(ev, folder, a.AttemptId, a.ProcessVideo));
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>
    /// A sealed event's live part sits in a random temp folder while modeling (DESIGN.md 8), so
    /// SolidWorks' Recent Folders never points into the data folder. Removed when the attempt ends.
    /// </summary>
    public static class LivePart
    {
        public const string Prefix = "smc-live-";

        public static string NewPath()
        {
            var name = Guid.NewGuid().ToString("N");
            return Path.Combine(Path.GetTempPath(), Prefix + name.Substring(0, 16), name.Substring(16) + ".SLDPRT");
        }

        /// <summary>Removes a live part's folder if it can (SolidWorks may hold it a moment); the next start sweeps the rest.</summary>
        public static void Delete(string livePath)
        {
            if (string.IsNullOrEmpty(livePath) || !Path.GetFileName(Path.GetDirectoryName(livePath) ?? "").StartsWith(Prefix, StringComparison.Ordinal)) return;
            TryDelete(Path.GetDirectoryName(livePath)!);
        }

        /// <summary>Removes live folders left by crashes, except those an interrupted attempt still needs.</summary>
        public static void Sweep(IEnumerable<string> keep)
        {
            var kept = new HashSet<string>(keep.Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetDirectoryName(p) ?? ""), StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), Prefix + "*"))
                    if (!kept.Contains(dir)) TryDelete(dir);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
