using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Smc.Core;
using Smc.Core.Settings;

namespace Smc.App.Station
{
    /// <summary>
    /// The only place the app changes SolidWorks' settings (DESIGN.md 5.5, agreed 2026-11-12):
    /// a participant may load their own, and the station puts its own back before the next
    /// person; and while the station runs, SolidWorks starts with every add-in off except
    /// 3Dconnexion's. Both are saved first (data\sw-settings) and put back exactly, also after a
    /// crash. SolidWorks writes its settings when it closes, so it must be closed before any
    /// change here and before putting things back.
    ///
    /// Since 2026-12-10 (asked by Alex) the station's own settings are SolidWorks' factory
    /// settings, the same on every PC: this PC's settings are copied first, SolidWorks' settings
    /// key is emptied before each start by the station, and when the station closes it asks
    /// whether to put the copy back. The copy is never overwritten while it waits.
    /// </summary>
    internal static class SwSettings
    {
        private const string BaselineFile = "station-settings.reg";
        private const string ActiveFile = "participant-settings-active.txt";
        private const string OwnMark = " own";
        private const string PendingFile = "pc-settings-saved.txt";
        private const string LastStartFile = "settings-at-last-start.reg";

        // Kept when the settings key is emptied: the licence agreement this PC's user accepted.
        // Without it SolidWorks asks again at its next start, which nobody is there to answer.
        private static readonly HashSet<string> KeptAtFactory = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Security" };
        private const string AddInsFile = "station-addins.reg";
        private const string AddInsNoneFile = "station-addins-none.txt";
        private const string AddInsKey = "Software\\SolidWorks\\AddInsStartup";

        private static string? mine;

        /// <summary>
        /// Where this PC's saved settings are kept: a folder of its own for each PC and Windows
        /// user (data\sw-settings\PC.user). The app folder is portable: copied to another PC, or
        /// run from a stick, one PC's copy must never pass for another's, or that PC's settings
        /// would be emptied without a copy of their own.
        /// </summary>
        public static string Folder(string appFolder)
        {
            if (mine != null) return mine;
            var root = Path.Combine(appFolder, "data", "sw-settings");
            var name = new string((Environment.MachineName + "." + Environment.UserName).Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_').ToArray());
            var folder = Path.Combine(root, name);
            try
            {
                // Files from before 2026-12-10 lie in data\sw-settings itself; there was one PC to a folder then.
                if (Directory.Exists(root) && !Directory.Exists(folder))
                    foreach (var old in new[] { BaselineFile, ActiveFile, AddInsFile, AddInsNoneFile })
                        if (File.Exists(Path.Combine(root, old)))
                        {
                            Directory.CreateDirectory(folder);
                            File.Move(Path.Combine(root, old), Path.Combine(folder, old));
                        }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Saved SolidWorks settings from an earlier version couldn't be moved to " + folder + ": " + ex.Message);
            }
            return mine = folder;
        }
        private static string YearKey(int year) => "Software\\SolidWorks\\SOLIDWORKS " + year.ToString(CultureInfo.InvariantCulture);

        public static bool SolidWorksRunning => Process.GetProcessesByName("SLDWORKS").Length > 0;

        // ------------------------------------------------------------ factory settings, and this PC's own

        /// <summary>
        /// The SolidWorks the station will start, as a year, without starting it: from the program
        /// registered for "SldWorks.Application". 0 if that can't be told.
        /// </summary>
        public static int InstalledYear()
        {
            try
            {
                string? clsid;
                using (var c = Registry.ClassesRoot.OpenSubKey("SldWorks.Application\\CLSID")) clsid = c?.GetValue("") as string;
                if (string.IsNullOrWhiteSpace(clsid)) return 0;
                string command;
                using (var s = Registry.ClassesRoot.OpenSubKey("CLSID\\" + clsid + "\\LocalServer32")) command = (s?.GetValue("") as string ?? "").Trim();
                var exe = command.StartsWith("\"", StringComparison.Ordinal) && command.IndexOf('"', 1) > 1 ? command.Substring(1, command.IndexOf('"', 1) - 1) : command;
                var end = exe.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (end < 0) return 0;
                exe = exe.Substring(0, end + 4);
                if (!File.Exists(exe)) return 0;
                var major = FileVersionInfo.GetVersionInfo(exe).FileMajorPart; // 30 is SOLIDWORKS 2022
                return major >= 20 && major < 200 ? major + 1992 : 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException)
            {
                return 0;
            }
        }

        /// <summary>True while a copy of this PC's own settings waits to be put back: SolidWorks may be on factory settings.</summary>
        public static bool PersonalPending(string folder) => File.Exists(Path.Combine(folder, PendingFile));

        /// <summary>Where the copy of this PC's own settings is kept.</summary>
        public static string PersonalCopyPath(string folder) => Path.Combine(folder, BaselineFile);

        /// <summary>The SolidWorks year the waiting copy is for; 0 if none waits.</summary>
        public static int PendingYear(string folder)
        {
            var pending = Path.Combine(folder, PendingFile);
            return File.Exists(pending) && int.TryParse(File.ReadAllText(pending).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : 0;
        }

        /// <summary>
        /// Before the station sets SolidWorks to factory settings: copies this PC's own, once.
        /// A copy that still waits to be put back is never overwritten: by then the registry may
        /// hold factory settings, and the copy is the only place the PC's own still are.
        /// SolidWorks must be closed.
        /// </summary>
        public static void SavePersonal(string folder, int year)
        {
            Directory.CreateDirectory(folder);
            using (var key = Registry.CurrentUser.OpenSubKey(YearKey(year)))
            {
                if (key == null)
                {
                    if (!PersonalPending(folder)) Log.Info("SOLIDWORKS " + year + " has no settings of its own for this Windows user yet: nothing to copy");
                    return;
                }
            }
            if (PersonalPending(folder))
            {
                // The first copy stays the one that is offered back. What SolidWorks holds now (factory
                // settings, and whatever was changed since staff answered "No") is emptied next, so
                // that is kept too: nothing is ever emptied without a copy.
                var last = Path.Combine(folder, LastStartFile);
                Reg("export \"HKCU\\" + YearKey(year) + "\" \"" + last + "\" /y");
                Log.Info("A copy of this PC's own SolidWorks settings still waits to be put back; what SolidWorks held just now is kept as well, in " + last);
                return;
            }
            var file = Path.Combine(folder, BaselineFile);
            Reg("export \"HKCU\\" + YearKey(year) + "\" \"" + file + "\" /y");
            if (!File.Exists(file) || new FileInfo(file).Length < 100) throw new IOException("This PC's SolidWorks settings couldn't be copied.");
            File.WriteAllText(Path.Combine(folder, PendingFile), year.ToString(CultureInfo.InvariantCulture));
            Log.Info("This PC's own SolidWorks settings copied to " + file + " (" + new FileInfo(file).Length / 1024 + " KB)");
        }

        /// <summary>True if settings saved by SaveBaseline or SavePersonal are on disk.</summary>
        public static bool HasSavedSettings(string folder)
        {
            var file = Path.Combine(folder, BaselineFile);
            return File.Exists(file) && new FileInfo(file).Length >= 100;
        }

        /// <summary>
        /// An attempt interrupted under an earlier version (or with FactorySettings off) is being
        /// resumed: the settings saved back then are this PC's own, so they are the copy that is
        /// offered when the station closes.
        /// </summary>
        public static void AdoptSavedAsPersonal(string folder, int year)
        {
            if (PersonalPending(folder) || !HasSavedSettings(folder)) return;
            var marker = Path.Combine(folder, ActiveFile);
            if (File.Exists(marker) && int.TryParse(File.ReadAllText(marker).Trim().Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var saved)) year = saved;
            File.WriteAllText(Path.Combine(folder, PendingFile), year.ToString(CultureInfo.InvariantCulture));
            Log.Info("The SolidWorks settings saved before the interrupted attempt are kept as this PC's own");
        }

        /// <summary>
        /// SolidWorks' factory settings: its settings key is emptied, so its next start builds
        /// its defaults (and nothing of a participant's is left). SolidWorks must be closed.
        /// forContest: the station is about to start SolidWorks for participants, so the one
        /// agreed exception is set on top. When the station closes it is not: what stays on the
        /// PC if staff answer "No" is SolidWorks' own factory settings and nothing else.
        /// </summary>
        public static void ResetToFactory(string folder, int year, bool forContest)
        {
            Empty(year);
            File.Delete(Path.Combine(folder, ActiveFile));
            if (!forContest)
            {
                Log.Info("SolidWorks set to its factory settings");
                return;
            }
            // Alex, 2026-12-10, after the first real run: the Education edition starts in its
            // Simplified Interface on factory settings; a contest uses the full one. Versions
            // without that interface ignore the value.
            using (var general = Registry.CurrentUser.CreateSubKey(YearKey(year) + "\\General"))
                general?.SetValue("Use Simplified Interface", 0, RegistryValueKind.DWord);
            Log.Info("SolidWorks set to its factory settings, with the Simplified Interface off");
        }

        /// <summary>Puts this PC's own settings back from the copy. SolidWorks must be closed. False if no copy waits.</summary>
        public static bool RestorePersonal(string folder)
        {
            var year = PendingYear(folder);
            if (year == 0) return false;
            var file = Path.Combine(folder, BaselineFile);
            if (!File.Exists(file) || new FileInfo(file).Length < 100) throw new IOException("The copy of this PC's SolidWorks settings is missing from " + folder + ".");
            Empty(year);
            Reg("import \"" + file + "\"");
            File.Delete(Path.Combine(folder, PendingFile)); // the .reg file stays as a last copy until the next one is made
            File.Delete(Path.Combine(folder, ActiveFile));
            Log.Info("This PC's own SolidWorks settings put back as they were before the station started SolidWorks");
            return true;
        }

        private static void Empty(int year)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(YearKey(year), true))
            {
                if (key == null) return;
                foreach (var name in key.GetValueNames()) key.DeleteValue(name, false);
                foreach (var sub in key.GetSubKeyNames())
                    if (!KeptAtFactory.Contains(sub)) key.DeleteSubKeyTree(sub, false);
            }
        }

        // ------------------------------------------------------------ a participant's settings

        /// <summary>
        /// True from the moment a participant gets SolidWorks (an attempt, their settings file,
        /// hands-on time) until the station's settings are back: they may have changed anything.
        /// </summary>
        public static bool ParticipantActive(string folder) => File.Exists(Path.Combine(folder, ActiveFile));

        /// <summary>
        /// Saves this PC's SolidWorks settings as they are now. Done once, when the station has
        /// started SolidWorks and before any participant touches it: SolidWorks writes its
        /// settings only when it closes, so the registry still holds what the PC had.
        /// </summary>
        public static void SaveBaseline(string folder, int year)
        {
            Directory.CreateDirectory(folder);
            if (ParticipantActive(folder) || PersonalPending(folder)) return; // the saved one is still the station's (or this PC's own): never overwrite it
            var file = Path.Combine(folder, BaselineFile);
            Reg("export \"HKCU\\" + YearKey(year) + "\" \"" + file + "\" /y");
            if (!File.Exists(file) || new FileInfo(file).Length < 100) throw new IOException("SolidWorks' settings couldn't be saved.");
            Log.Info("SolidWorks settings saved as this station's own (" + new FileInfo(file).Length / 1024 + " KB)");
        }

        /// <summary>
        /// A participant is about to get SolidWorks: from now the saved settings must go back,
        /// before the next person if they brought their own, and at the latest when the station
        /// closes (also after a crash). Review 2026-12-10: someone who "continues without" can
        /// still change options while modeling.
        /// </summary>
        public static void MarkParticipant(string folder, int year, bool ownSettings, bool needsSavedSettings)
        {
            if (ParticipantActive(folder) && (!ownSettings || OwnSettingsActive(folder))) return;
            // With factory settings the way back is to empty the key again: no saved file is needed.
            if (needsSavedSettings && !File.Exists(Path.Combine(folder, BaselineFile))) throw new IOException("The station's SolidWorks settings weren't saved first.");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, ActiveFile), year.ToString(CultureInfo.InvariantCulture) + (ownSettings ? OwnMark : ""));
        }

        /// <summary>True if the participant who has SolidWorks loaded a settings file or set it up by hand: the station's go back before the next person.</summary>
        public static bool OwnSettingsActive(string folder)
        {
            var marker = Path.Combine(folder, ActiveFile);
            return File.Exists(marker) && File.ReadAllText(marker).Contains(OwnMark);
        }

        /// <summary>Writes a participant's checked settings. SolidWorks must be closed.</summary>
        public static int Apply(IEnumerable<RegEntry> entries)
        {
            var n = 0;
            foreach (var group in entries.GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                using (var key = Registry.CurrentUser.CreateSubKey(group.Key))
                {
                    if (key == null) continue;
                    foreach (var e in group)
                    {
                        key.SetValue(e.Name, e.Data, Kind(e.Kind));
                        n++;
                    }
                }
            }
            return n;
        }

        private static RegistryValueKind Kind(RegKind k) =>
            k == RegKind.DWord ? RegistryValueKind.DWord : k == RegKind.QWord ? RegistryValueKind.QWord : k == RegKind.Binary ? RegistryValueKind.Binary
            : k == RegKind.MultiString ? RegistryValueKind.MultiString : k == RegKind.ExpandString ? RegistryValueKind.ExpandString : RegistryValueKind.String;

        /// <summary>Puts the station's saved settings back exactly. SolidWorks must be closed. False if there was nothing to put back.</summary>
        public static bool RestoreBaseline(string folder)
        {
            var marker = Path.Combine(folder, ActiveFile);
            if (!File.Exists(marker)) return false;
            var file = Path.Combine(folder, BaselineFile);
            if (!int.TryParse(File.ReadAllText(marker).Trim().Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year) || !File.Exists(file) || new FileInfo(file).Length < 100)
                throw new IOException("The station's saved SolidWorks settings are missing from " + folder + ".");
            Registry.CurrentUser.DeleteSubKeyTree(YearKey(year), false); // a participant's extra values must not stay
            Reg("import \"" + file + "\"");
            File.Delete(marker); // the .reg file stays as a last copy until the next save
            Log.Info("SolidWorks settings put back as they were when the station started");
            return true;
        }

        // ------------------------------------------------------------ add-ins (contest mode)

        /// <summary>
        /// Before the station starts SolidWorks: every add-in is set not to load at start-up,
        /// except 3Dconnexion's (space mouse), which stays as it is. What was there is saved first.
        /// </summary>
        public static void ContestAddIns(string folder)
        {
            Directory.CreateDirectory(folder);
            var saved = Path.Combine(folder, AddInsFile);
            var none = Path.Combine(folder, AddInsNoneFile);
            if (!File.Exists(saved) && !File.Exists(none)) // else: still saved from a run that didn't close cleanly
            {
                using (var existing = Registry.CurrentUser.OpenSubKey(AddInsKey))
                {
                    if (existing == null) File.WriteAllText(none, "This PC had no add-in start-up settings before the contest app.");
                    else Reg("export \"HKCU\\" + AddInsKey + "\" \"" + saved + "\" /y");
                }
            }
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // GUID -> title
            using (var machine = Registry.LocalMachine.OpenSubKey("SOFTWARE\\SolidWorks\\AddIns"))
            {
                if (machine != null)
                    foreach (var id in machine.GetSubKeyNames())
                        using (var k = machine.OpenSubKey(id))
                            ids[id] = (k?.GetValue("Title") as string) ?? (k?.GetValue("Description") as string) ?? "";
            }
            using (var user = Registry.CurrentUser.OpenSubKey(AddInsKey))
            {
                if (user != null)
                    foreach (var id in user.GetSubKeyNames())
                        if (!ids.ContainsKey(id)) ids[id] = "";
            }
            var off = 0;
            var kept = new List<string>();
            foreach (var p in ids)
            {
                if (p.Value.IndexOf("3Dconnexion", StringComparison.OrdinalIgnoreCase) >= 0) { kept.Add(p.Value); continue; }
                using (var k = Registry.CurrentUser.CreateSubKey(AddInsKey + "\\" + p.Key))
                {
                    if (k == null) continue;
                    if (k.GetValue("") is int was && was == 0) continue;
                    k.SetValue("", 0, RegistryValueKind.DWord);
                    off++;
                }
            }
            Log.Info("SolidWorks add-ins for the contest: " + off + " switched off at start-up, " + (ids.Count - off - kept.Count) + " already off" +
                     (kept.Count > 0 ? "; left as it is: " + string.Join(", ", kept) : "; no 3Dconnexion add-in on this PC"));
        }

        /// <summary>True while this PC's own add-in start-up settings are saved and not yet put back.</summary>
        public static bool AddInsSaved(string folder) => File.Exists(Path.Combine(folder, AddInsFile)) || File.Exists(Path.Combine(folder, AddInsNoneFile));

        /// <summary>Puts the add-in start-up settings back as they were, if they are saved. SolidWorks must be closed.</summary>
        public static void RestoreAddIns(string folder)
        {
            var saved = Path.Combine(folder, AddInsFile);
            var none = Path.Combine(folder, AddInsNoneFile);
            if (!File.Exists(saved) && !File.Exists(none)) return;
            Registry.CurrentUser.DeleteSubKeyTree(AddInsKey, false);
            if (File.Exists(saved)) Reg("import \"" + saved + "\"");
            File.Delete(saved);
            File.Delete(none);
            Log.Info("SolidWorks add-in start-up settings put back as they were");
        }

        private static void Reg(string arguments)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using (var p = Process.Start(info) ?? throw new IOException("reg.exe didn't start."))
            {
                var error = p.StandardError.ReadToEnd();
                p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch (Exception) { } throw new IOException("reg.exe didn't finish."); }
                if (p.ExitCode != 0) throw new IOException("reg.exe " + arguments.Split(' ')[0] + " failed: " + error.Trim());
            }
        }
    }
}
