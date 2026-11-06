using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// Where results travel outside the station (DESIGN.md 10). A shared folder and a USB stick
    /// use the same layout under &lt;root&gt;\SMC\&lt;eventId&gt;\:
    /// inbox\ (shared folder) or attempts\ (USB) for packages, registrations\ (shared folder),
    /// registry.json and leaderboard.json (USB, written by the host).
    /// </summary>
    public static class DeliveryPaths
    {
        public const string DefaultFolderName = "SMC";
        public const string InboxFolder = "inbox";
        public const string UsbAttemptsFolder = "attempts";
        public const string RegistrationsFolder = "registrations";
        public const string RegistryFile = "registry.json";
        public const string LeaderboardFile = "leaderboard.json";

        /// <summary>In a shared folder's event root: the leaderboard is frozen for every station (DESIGN.md 12).</summary>
        public const string FrozenFlagFile = "frozen";

        private static readonly Regex AttemptIdPattern = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

        public static string EventRoot(string root, string folderName, string eventId) =>
            Path.Combine(root, string.IsNullOrWhiteSpace(folderName) ? DefaultFolderName : folderName, eventId);

        /// <summary>An attempt ID as the app makes them (32 lower-case hex): anything else is refused.</summary>
        public static bool IsAttemptId(string? id) => id != null && AttemptIdPattern.IsMatch(id);

        /// <summary>The attempt ID a package file is named for, or null.</summary>
        public static string? AttemptIdOf(string packagePath)
        {
            var name = Path.GetFileName(packagePath);
            if (!name.EndsWith(AttemptPackage.Extension, StringComparison.OrdinalIgnoreCase)) return null;
            var id = name.Substring(0, name.Length - AttemptPackage.Extension.Length);
            return IsAttemptId(id) ? id : null;
        }

        /// <summary>
        /// Moves a folder, retrying for a while: antivirus or the search indexer can hold freshly
        /// written files for a moment, and Windows then refuses the move. Throws if it never works.
        /// </summary>
        public static void MoveDirectory(string from, string to, TimeSpan? retryFor = null)
        {
            var until = DateTime.UtcNow + (retryFor ?? TimeSpan.FromSeconds(10));
            while (true)
            {
                try
                {
                    Directory.Move(from, to);
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && DateTime.UtcNow < until)
                {
                    System.Threading.Thread.Sleep(250);
                }
            }
        }

        /// <summary>
        /// Writes a file so readers never see half of it: a temp file beside it, then a rename
        /// (replacing an older copy).
        /// </summary>
        public static void WriteAtomic(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllBytes(temp, data);
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
