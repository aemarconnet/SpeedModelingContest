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
    /// </summary>
    internal static class SwSettings
    {
        private const string BaselineFile = "station-settings.reg";
        private const string ActiveFile = "participant-settings-active.txt";
        private const string AddInsFile = "station-addins.reg";
        private const string AddInsNoneFile = "station-addins-none.txt";
        private const string AddInsKey = "Software\\SolidWorks\\AddInsStartup";

        public static string Folder(string appFolder) => Path.Combine(appFolder, "data", "sw-settings");
        private static string YearKey(int year) => "Software\\SolidWorks\\SOLIDWORKS " + year.ToString(CultureInfo.InvariantCulture);

        public static bool SolidWorksRunning => Process.GetProcessesByName("SLDWORKS").Length > 0;

        // ------------------------------------------------------------ a participant's settings

        /// <summary>True while a participant's settings may be in SolidWorks: the station's must go back.</summary>
        public static bool ParticipantActive(string folder) => File.Exists(Path.Combine(folder, ActiveFile));

        /// <summary>
        /// Saves this PC's SolidWorks settings as they are now. Safe while the station's own
        /// SolidWorks runs, as long as nobody changed an option in it since it started (the
        /// station does this before a participant touches it).
        /// </summary>
        public static void SaveBaseline(string folder, int year)
        {
            Directory.CreateDirectory(folder);
            if (ParticipantActive(folder)) return; // the saved one is still the station's: never overwrite it with a participant's
            var file = Path.Combine(folder, BaselineFile);
            Reg("export \"HKCU\\" + YearKey(year) + "\" \"" + file + "\" /y");
            if (!File.Exists(file) || new FileInfo(file).Length < 100) throw new IOException("SolidWorks' settings couldn't be saved.");
            File.WriteAllText(Path.Combine(folder, ActiveFile), year.ToString(CultureInfo.InvariantCulture));
            Log.Info("SolidWorks settings saved before a participant's (" + new FileInfo(file).Length / 1024 + " KB)");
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
            if (!int.TryParse(File.ReadAllText(marker).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var year) || !File.Exists(file))
                throw new IOException("The station's saved SolidWorks settings are missing from " + folder + ".");
            Registry.CurrentUser.DeleteSubKeyTree(YearKey(year), false); // a participant's extra values must not stay
            Reg("import \"" + file + "\"");
            File.Delete(marker); // the .reg file stays as a last copy until the next save
            Log.Info("SolidWorks settings put back as they were before the participant's");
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

        /// <summary>Puts the add-in start-up settings back as they were. SolidWorks must be closed.</summary>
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
