using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Smc.Core.Settings
{
    public enum RegKind { String, ExpandString, Binary, DWord, MultiString, QWord }

    /// <summary>One value from a settings file, already checked and pointed at this PC's SolidWorks version.</summary>
    public sealed class RegEntry
    {
        /// <summary>Below HKEY_CURRENT_USER, e.g. "Software\SolidWorks\SOLIDWORKS 2026\User Interface".</summary>
        public string Key { get; set; } = "";

        /// <summary>The value's name; "" is the key's default value.</summary>
        public string Name { get; set; } = "";
        public RegKind Kind { get; set; }

        /// <summary>string, int (DWord), long (QWord), byte[] (Binary) or string[] (MultiString).</summary>
        public object Data { get; set; } = "";
    }

    public sealed class SldRegResult
    {
        public List<RegEntry> Entries { get; } = new List<RegEntry>();

        /// <summary>The SolidWorks version the file was saved from, e.g. 2024.</summary>
        public int FileYear { get; set; }

        /// <summary>Values left out because a contest station must not take them (file locations, recent files, macros...).</summary>
        public int Skipped { get; set; }
    }

    /// <summary>
    /// Reads a SolidWorks Copy Settings Wizard file (.sldreg, the registry-export text format) for
    /// a participant's own settings (DESIGN.md 5.5). It is a stranger's file, so it is only ever
    /// read here, never handed to Windows: only values under SolidWorks' own per-version key are
    /// kept, they are re-pointed at this PC's SolidWorks version, and the parts that could reach
    /// outside the contest (file locations, recent files, macros, add-ins, licences) are left out.
    /// </summary>
    public static class SldRegFile
    {
        public const long MaxBytes = 40L * 1024 * 1024;
        private const string Root = "HKEY_CURRENT_USER\\Software\\SolidWorks\\SOLIDWORKS ";

        /// <summary>Sub-keys of "SOLIDWORKS &lt;year&gt;" that are not taken from a participant's file.</summary>
        public static readonly string[] Excluded =
        {
            "Document Templates", "ExtReferences", "Recent File List", "Recent Folder List", "Recent Macro File List",
            "Pinned File List", "Security", "User Defined Macros", "PDMWorks Workgroup", "Search", "SW Event Log",
            "Collab", "ContentManager", "Licenses", "Setup", "Simulation", "Simulation Pro Premium", "Simulations Results",
            "Routing", "PhotoView", "eDrawings", "FeatureWorks", "DesignCheck", "Export Settings", "ImportSettings", "IgesSettings",
        };

        public static SldRegResult Load(string path, int stationYear)
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new InvalidDataException("The settings file wasn't found.");
            if (info.Length > MaxBytes) throw new InvalidDataException("That file is too large to be a SolidWorks settings file.");
            return Parse(File.ReadAllText(path), stationYear); // detects the UTF-16 mark these files start with
        }

        public static SldRegResult Parse(string text, int stationYear)
        {
            var lines = Join(text);
            if (lines.Count == 0 || !(lines[0].StartsWith("Windows Registry Editor", StringComparison.OrdinalIgnoreCase) || lines[0].StartsWith("REGEDIT", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("That isn't a SolidWorks settings file (.sldreg from the Copy Settings Wizard).");
            var result = new SldRegResult();
            string? key = null; // the current key, re-pointed; null while inside a key that isn't taken
            foreach (var raw in lines.Skip(1))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == ';') continue;
                if (line[0] == '[')
                {
                    key = line.EndsWith("]", StringComparison.Ordinal) ? MapKey(line.Substring(1, line.Length - 2), stationYear, result) : null;
                    continue;
                }
                if (!TryValue(line, out var name, out var kind, out var data))
                {
                    if (key != null) result.Skipped++;
                    continue;
                }
                if (key == null) { result.Skipped++; continue; }
                result.Entries.Add(new RegEntry { Key = key, Name = name, Kind = kind, Data = data! });
            }
            if (result.FileYear == 0) throw new InvalidDataException("That file holds no SolidWorks settings.");
            if (result.FileYear > stationYear)
                throw new InvalidDataException("Those settings are from SOLIDWORKS " + result.FileYear + ", newer than this station's SOLIDWORKS " + stationYear + ", so they can't be loaded here.");
            if (result.Entries.Count == 0) throw new InvalidDataException("That file holds no settings this station can load.");
            return result;
        }

        // "[HKEY_CURRENT_USER\Software\SolidWorks\SOLIDWORKS 2024\Toolbars\x]" -> "Software\SolidWorks\SOLIDWORKS <station>\Toolbars\x", or null.
        private static string? MapKey(string full, int stationYear, SldRegResult result)
        {
            if (full.StartsWith("-", StringComparison.Ordinal)) return null; // a "delete this key" line: never
            if (!full.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) return null;
            var rest = full.Substring(Root.Length);
            var slash = rest.IndexOf('\\');
            var yearText = slash < 0 ? rest : rest.Substring(0, slash);
            if (yearText.Length != 4 || !int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year < 2000 || year > 2100) return null;
            if (year > result.FileYear) result.FileYear = year;
            if (slash < 0) return null; // the version key itself carries nothing a participant needs
            var sub = rest.Substring(slash + 1);
            if (sub.Length == 0 || sub.Contains("..") || sub.IndexOfAny(new[] { '/', '*', '?', '"', '<', '>', '|' }) >= 0) return null;
            var top = sub.Split('\\')[0];
            if (Excluded.Any(x => string.Equals(x, top, StringComparison.OrdinalIgnoreCase))) return null;
            return "Software\\SolidWorks\\SOLIDWORKS " + stationYear.ToString(CultureInfo.InvariantCulture) + "\\" + sub;
        }

        // Lines ending in "\" continue on the next one (long hex values).
        private static List<string> Join(string text)
        {
            var list = new List<string>();
            var pending = new StringBuilder();
            foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var t = line.TrimEnd();
                // Only hex data continues; a string value ending in a backslash is escaped ("\\") and closes with a quote.
                if (t.EndsWith("\\", StringComparison.Ordinal) && !t.EndsWith("\"", StringComparison.Ordinal) && (pending.Length > 0 || t.Contains("=hex")))
                {
                    pending.Append(t, 0, t.Length - 1).Append(' ');
                    continue;
                }
                pending.Append(t);
                list.Add(pending.ToString().TrimStart('﻿'));
                pending.Clear();
            }
            if (pending.Length > 0) list.Add(pending.ToString());
            return list;
        }

        private static bool TryValue(string line, out string name, out RegKind kind, out object? data)
        {
            name = "";
            kind = RegKind.String;
            data = null;
            int eq;
            if (line[0] == '@') eq = 1;
            else if (line[0] == '"')
            {
                var end = ClosingQuote(line, 0);
                if (end < 0) return false;
                name = Unescape(line.Substring(1, end - 1));
                eq = end + 1;
            }
            else return false;
            if (eq >= line.Length || line[eq] != '=') return false;
            var v = line.Substring(eq + 1).Trim();
            if (v == "-") return false; // "delete this value": never
            if (v.Length > 0 && v[0] == '"')
            {
                var end = ClosingQuote(v, 0);
                if (end != v.Length - 1) return false;
                data = Unescape(v.Substring(1, end - 1));
                return true;
            }
            if (v.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
            {
                if (!uint.TryParse(v.Substring(6).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var d)) return false;
                kind = RegKind.DWord;
                data = unchecked((int)d);
                return true;
            }
            if (!v.StartsWith("hex", StringComparison.OrdinalIgnoreCase)) return false;
            var colon = v.IndexOf(':');
            if (colon < 0) return false;
            var type = 3; // plain "hex:" is binary
            if (colon > 3)
            {
                var inner = v.Substring(3, colon - 3).Trim('(', ')');
                if (!int.TryParse(inner, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out type)) return false;
            }
            var parts = v.Substring(colon + 1).Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var bytes = new byte[parts.Length];
            for (var i = 0; i < parts.Length; i++)
                if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i])) return false;
            switch (type)
            {
                case 1: kind = RegKind.String; data = Text(bytes); return true;
                case 2: kind = RegKind.ExpandString; data = Text(bytes); return true;
                case 3: kind = RegKind.Binary; data = bytes; return true;
                case 4:
                    if (bytes.Length != 4) return false;
                    kind = RegKind.DWord; data = BitConverter.ToInt32(bytes, 0); return true;
                case 7: kind = RegKind.MultiString; data = Text(bytes).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries); return true;
                case 0xb:
                    if (bytes.Length != 8) return false;
                    kind = RegKind.QWord; data = BitConverter.ToInt64(bytes, 0); return true;
                default: return false; // links, resource lists: nothing SolidWorks' settings use
            }
        }

        private static string Text(byte[] utf16) => Encoding.Unicode.GetString(utf16).TrimEnd('\0');

        private static int ClosingQuote(string s, int open)
        {
            for (var i = open + 1; i < s.Length; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == '"') return i;
            }
            return -1;
        }

        private static string Unescape(string s) => s.IndexOf('\\') < 0 ? s : s.Replace("\\\\", "\u0001").Replace("\\\"", "\"").Replace("\u0001", "\\");
    }
}
